#nullable enable
using System;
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

public sealed record Scene3DShaderFrame(
    int Width,
    int Height,
    byte[] RgbaPixels,
    float[] Depth,
    IReadOnlySet<int> RenderedItemIndices,
    byte[]? TransparentRgbaPixels = null,
    float[]? TransparentDepth = null,
    nint SharedPresentHandle = 0,
    int PresentSlotIndex = -1,
    bool IsUnifiedSceneFrame = false);

internal readonly record struct Scene3DShaderDraw(
    int ItemIndex,
    int MaterialKey,
    int MeshKey,
    NumericsMatrix4x4 WorldUnity,
    float ViewDepth,
    bool IsFallbackPbr = false,
    byte CastShadows = 1,
    byte ReceiveShadows = 1,
    int LightmapIndex = -1,
    NumericsVector4 LightmapScaleOffset = default,
    int ReflectionProbeIndex = -1,
    NumericsVector3 WorldCenterUnity = default,
    NumericsVector3 WorldBoundsExtentUnity = default,
    bool ShadowPassOnly = false,
    uint RenderingLayerMask = 1,
    Scene3DHeightFog? HeightFog = null);

internal readonly record struct Scene3DHdrpDecalProjectorDraw(
    int MaterialKey,
    Scene3DHdrpDecalProjectorInfo Projector);

internal readonly record struct Scene3DShaderRenderOptions(
    bool EnableShadows = true,
    bool EnableSkybox = true,
    bool EnableFog = true,
    bool UseSharedPresent = false,
    bool RequireCpuReadback = true,
    bool UnifiedMode = false)
{
    internal static Scene3DShaderRenderOptions LegacyDefault => new(
        EnableShadows: false,
        EnableSkybox: false,
        EnableFog: false,
        UseSharedPresent: false,
        RequireCpuReadback: true,
        UnifiedMode: false);

    internal static Scene3DShaderRenderOptions UnifiedDefault => new(
        EnableShadows: true,
        EnableSkybox: true,
        EnableFog: true,
        UseSharedPresent: false,
        RequireCpuReadback: true,
        UnifiedMode: true);
}

internal sealed record Scene3DLightmapGpuEntry(
    int Index,
    ShaderPreviewTexture? ColorLightmap,
    TextureFormat ColorFormat = TextureFormat.RGBAHalf,
    ShaderPreviewTexture? DirLightmap = null,
    ShaderPreviewTexture? ShadowMask = null);

internal sealed record Scene3DReflectionProbeGpuEntry(
    NumericsVector3 WorldPositionUnity,
    NumericsVector3 BoxMinUnity,
    NumericsVector3 BoxMaxUnity,
    float Intensity,
    float BlendDistance,
    bool BoxProjection,
    int Importance,
    bool IsHdr,
    ShaderPreviewTexture Cubemap,
    TextureFormat SourceFormat = TextureFormat.BC6H)
{
    public NumericsVector4 WorldToProbeRotationUnity { get; init; } = NumericsVector4.UnitW;
    public uint LightLayerMask { get; init; } = uint.MaxValue;
    public float ProbeWeight { get; init; } = 1f;
    public bool IsSphereInfluence { get; init; }
    public float SphereRadius { get; init; }
    public bool IsHdrpProbe { get; init; }
    public Scene3DReflectionProbeInfo? SourceProbeInfo { get; init; }
}

internal sealed record FallbackPbrMaterialData(
    NumericsVector4 BaseColorLinear,
    NumericsVector4 EmissionColorLinear,
    NumericsVector4 UvScaleOffset,
    float Metallic = 0f,
    float Smoothness = 0.35f,
    float NormalScale = 1f,
    float OcclusionStrength = 1f,
    float AlphaCutoff = 0.5f,
    int AlphaMode = 0,
    FallbackMaskPackingMode MaskMode = FallbackMaskPackingMode.None,
    bool IsDoubleSided = false,
    bool IsUnlit = false,
    bool IsToon = false,
    bool IsWater = false,
    int RenderQueue = 2000,
    ShaderPreviewTexture? BaseMap = null,
    ShaderPreviewTexture? NormalMap = null,
    ShaderPreviewTexture? MaskMap = null,
    ShaderPreviewTexture? EmissionMap = null,
    bool UseVertexColor = false,
    bool AutoAlphaClip = false,
    int WrapU = -1,
    int WrapV = -1,
    int BaseMapTextureIndex = -1,
    int NormalMapTextureIndex = -1,
    int MaskMapTextureIndex = -1,
    int EmissionMapTextureIndex = -1);

internal sealed partial class D3D11ShaderPreviewRenderer
{
    private static readonly IReadOnlySet<string> NoCapturedTextures = new HashSet<string>(StringComparer.Ordinal);
    private static readonly HashSet<string> UnsupportedScenePassKeywords = new(StringComparer.Ordinal)
    {
        "DOTS_INSTANCING_ON",
        "PROCEDURAL_INSTANCING_ON",
        "STEREO_INSTANCING_ON",
        "STEREO_MULTIVIEW_ON",
        "UNITY_SINGLE_PASS_STEREO"
    };

    internal static bool IsSceneCompatiblePass(LegacyShaderPreviewPass pass) =>
        !HasUnsupportedScenePassVariant(pass, out _);

    internal static bool SupportsScenePassVariant(LegacyShaderPreviewPass pass) =>
        pass.Vertex?.Bytecode is { Length: > 0 }
        && pass.Fragment?.Bytecode is { Length: > 0 }
        && IsSceneCompatiblePass(pass)
        && !pass.Keywords.Any(RenderPipelineKeywordMatcher.SevereIncompatibleKeywords.Contains);

    internal static bool SceneRequiresFullMeshAttributes(ShaderPreviewScene? scene)
    {
        if (scene == null)
        {
            return false;
        }

        static bool PassRequiresExtraAttributes(LegacyShaderPreviewPass? pass)
        {
            if (pass?.Vertex?.Bytecode is not { Length: > 0 } bytecode)
            {
                return false;
            }

            try
            {
                var attrs = ShaderPreviewRenderer.ExtractVertexAttributes(bytecode, usesSecondaryUv: true, uiElements: false);
                for (int i = 0; i < attrs.Length; i++)
                {
                    var attr = attrs[i];
                    string name = attr.SemanticName;
                    if (name.Equals("COLOR", StringComparison.OrdinalIgnoreCase)
                        || name.Equals("TANGENT", StringComparison.OrdinalIgnoreCase)
                        || name.Equals("BLENDWEIGHT", StringComparison.OrdinalIgnoreCase)
                        || name.Equals("BLENDWEIGHTS", StringComparison.OrdinalIgnoreCase)
                        || name.Equals("BLENDINDICES", StringComparison.OrdinalIgnoreCase)
                        || (name.Equals("TEXCOORD", StringComparison.OrdinalIgnoreCase) && attr.SemanticIndex >= 2))
                    {
                        return true;
                    }
                }
            }
            catch
            {
                return true;
            }

            return false;
        }

        if (scene.Operations != null)
        {
            for (int i = 0; i < scene.Operations.Count; i++)
            {
                if (scene.Operations[i] is ShaderPreviewDraw draw && PassRequiresExtraAttributes(draw.Pass))
                {
                    return true;
                }
            }
        }

        if (PassRequiresExtraAttributes(scene.ShadowCasterDraw?.Pass)
            || PassRequiresExtraAttributes(scene.ForwardAddDraw?.Pass)
            || PassRequiresExtraAttributes(scene.HdrpDistortionDraw?.Pass))
        {
            return true;
        }

        return false;
    }

    private static bool TryExtractSceneDraws(
        ShaderPreviewScene scene,
        out List<ShaderPreviewDraw> draws,
        out HashSet<string> grabTextures,
        out bool isDeferredGBuffer,
        out string errorReason)
    {
        draws = new List<ShaderPreviewDraw>(scene.Operations.Count);
        grabTextures = new HashSet<string>(StringComparer.Ordinal);
        isDeferredGBuffer = false;
        errorReason = string.Empty;

        // Material previews resolve each GBuffer separately. A scene resolves all its opaque materials together.
        bool hdrp = scene.PipelineKind == RenderPipelineKind.Hdrp;
        string resolveName = hdrp ? HdrpDeferredLighting.PassName : "URP Deferred Resolve";
        string gbufferMode = hdrp ? "GBuffer" : "UniversalGBuffer";
        var allDraws = scene.Operations.OfType<ShaderPreviewDraw>().ToArray();
        bool hasOnlyDrawsAndGrabs = scene.Operations.All(static op => op is ShaderPreviewDraw or ShaderPreviewGrab);
        if (!hasOnlyDrawsAndGrabs)
        {
            errorReason = "the shader uses compute or copy passes";
            return false;
        }

        bool deferredWithResolve = allDraws.Length >= 2
            && allDraws[^1].Pass.PassName.Equals(resolveName, StringComparison.Ordinal)
            && allDraws[^1].Geometry == ShaderPreviewGeometry.ScreenQuad
            && allDraws[..^1].All(d => d.Pass.LightMode.Equals(gbufferMode, StringComparison.OrdinalIgnoreCase));
        bool bareDeferred = !deferredWithResolve
            && allDraws.Length >= 1
            && allDraws.All(d => d.Pass.LightMode.Equals(gbufferMode, StringComparison.OrdinalIgnoreCase));

        if (deferredWithResolve || bareDeferred)
        {
            isDeferredGBuffer = true;
            int drawLimit = deferredWithResolve ? allDraws.Length - 1 : allDraws.Length;
            foreach (var op in scene.Operations)
            {
                if (op is ShaderPreviewGrab grab)
                {
                    grabTextures.Add(grab.TextureName);
                }
            }
            for (int i = 0; i < drawLimit; i++)
            {
                draws.Add(allDraws[i]);
            }
            return true;
        }

        foreach (var operation in scene.Operations)
        {
            if (operation is ShaderPreviewGrab grab)
            {
                grabTextures.Add(grab.TextureName);
                continue;
            }
            if (operation is ShaderPreviewDraw draw)
            {
                draws.Add(draw);
            }
        }

        if (draws.Count == 0)
        {
            errorReason = "the shader has no forward pass";
            return false;
        }

        return true;
    }

    internal static bool SupportsSceneRendering(ShaderPreviewScene scene, out string reason)
    {
        bool isSrp = scene.UniversalPipeline || scene.PipelineKind != RenderPipelineKind.BuiltIn;
        if ((scene.CameraTextures.Count != 0 && !isSrp) || scene.ImageEffect != null || scene.StereoLayout != null || scene.DepthBlitSamples != 0
            || scene.NoiseSettings != null || scene.LightingPass != BuiltInLightingPass.None)
        {
            reason = "the shader needs camera or post-processing inputs";
            return false;
        }

        if (scene.Geometry is not (ShaderPreviewGeometry.Sphere or ShaderPreviewGeometry.Plane
            or ShaderPreviewGeometry.Terrain or ShaderPreviewGeometry.Particles
            or ShaderPreviewGeometry.Skybox))
        {
            reason = $"the shader draws {scene.Geometry} geometry";
            return false;
        }

        if (!TryExtractSceneDraws(scene, out var draws, out var grabTextures, out bool isDeferredGBuffer, out reason))
        {
            return false;
        }

        for (int i = 0; i < draws.Count; i++)
        {
            var draw = draws[i];
            if ((!isDeferredGBuffer && draw.Output != null) || draw.Inputs?.Count > 0 || draw.ComputeBuffers?.Count > 0 || draw.Geometry != null
                || draw.Viewport != null || draw.ProceduralVertexCount != 0 || draw.Billboard != null
                || draw.PointPass != ShaderPreviewPointPass.None || draw.SkyboxSide >= 0)
            {
                reason = $"pass '{draw.Pass.PassName}' needs a special preview setup";
                return false;
            }

            if (HasUnsupportedScenePassVariant(draw.Pass, out string variantReason))
            {
                reason = variantReason;
                return false;
            }

            foreach (var stage in draw.Pass.Stages)
            {
                if (stage.StructuredBuffers.Length != 0 && !isSrp)
                {
                    reason = $"pass '{draw.Pass.PassName}' reads structured buffers";
                    return false;
                }

                foreach (var binding in stage.Textures)
                {
                    string source = draw.TextureSource(binding.Name);
                    if (!scene.Textures.ContainsKey(source)
                        && !grabTextures.Contains(source)
                        && !(isSrp && scene.CameraTextures.Contains(source)))
                    {
                        reason = $"texture '{binding.Name}' is provided by the camera";
                        return false;
                    }
                }
            }
        }

        reason = string.Empty;
        return true;
    }

    private static bool HasUnsupportedScenePassVariant(LegacyShaderPreviewPass pass, out string reason)
    {
        if ((pass.Hull != null) != (pass.Domain != null))
        {
            reason = $"pass '{pass.PassName}' has an incomplete hull/domain tessellation stage pair";
            return true;
        }

        foreach (string keyword in pass.Keywords)
        {
            if (UnsupportedScenePassKeywords.Contains(keyword))
            {
                reason = $"pass '{pass.PassName}' requires unsupported variant keyword '{keyword}'";
                return true;
            }
        }

        reason = string.Empty;
        return false;
    }

    internal static bool HasColorBlending(ShaderPreviewState state) =>
        state.Blend && (state.Source != ShaderPreviewBlend.One
            || state.Destination != ShaderPreviewBlend.Zero
            || state.Operation != ShaderPreviewBlendOp.Add);

    internal static bool IsMirroredTransform(in NumericsMatrix4x4 world)
    {
        float det3 = world.M11 * (world.M22 * world.M33 - world.M23 * world.M32)
            - world.M12 * (world.M21 * world.M33 - world.M23 * world.M31)
            + world.M13 * (world.M21 * world.M32 - world.M22 * world.M31);
        return det3 < 0f;
    }

    internal static bool IsReversedZProjection(in NumericsMatrix4x4 projection) =>
        projection.M33 >= 0f && projection.M43 > 0f;

    internal static (float Near, float Far) ResolveProjectionNearFar(
        in NumericsMatrix4x4 projection,
        float? explicitNear = null,
        float? explicitFar = null)
    {
        bool hasExplicitNear = explicitNear.HasValue && float.IsFinite(explicitNear.Value) && explicitNear.Value > 0f;
        bool hasExplicitFar = explicitFar.HasValue && float.IsFinite(explicitFar.Value) && explicitFar.Value > 0f;
        if (hasExplicitNear && hasExplicitFar && explicitFar!.Value > explicitNear!.Value)
        {
            return (explicitNear.Value, explicitFar.Value);
        }

        if (PipelineUniformContext.IsOrthographic(projection))
        {
            double atZero = (double)projection.M43 / projection.M33;
            double atOne = ((double)projection.M43 - 1.0) / projection.M33;
            return ((float)Math.Min(atZero, atOne), (float)Math.Max(atZero, atOne));
        }

        double extractedNear;
        double extractedFar;
        if (IsReversedZProjection(in projection))
        {
            double m33Plus1 = (double)projection.M33 + 1.0;
            extractedNear = Math.Abs(m33Plus1) > 1e-9
                ? (double)projection.M43 / m33Plus1
                : ShaderPreviewCamera.Near;
            extractedFar = Math.Abs((double)projection.M33) > 1e-9
                ? (double)projection.M43 / projection.M33
                : extractedNear * 10000.0;
        }
        else
        {
            extractedNear = Math.Abs((double)projection.M33) > 1e-9
                ? (double)projection.M43 / projection.M33
                : ShaderPreviewCamera.Near;
            double m33Plus1 = (double)projection.M33 + 1.0;
            extractedFar = Math.Abs(m33Plus1) > 1e-7
                ? (double)projection.M43 / m33Plus1
                : extractedNear * 10000.0;
        }

        float near = hasExplicitNear
            ? explicitNear!.Value
            : (double.IsFinite(extractedNear) && extractedNear > 0.0 ? (float)extractedNear : ShaderPreviewCamera.Near);
        float far = hasExplicitFar
            ? explicitFar!.Value
            : (double.IsFinite(extractedFar) && extractedFar > near ? (float)extractedFar : MathF.Max(near * 1000f, ShaderPreviewCamera.Far));
        if (!float.IsFinite(far) || far <= near)
        {
            far = MathF.Max(near * 1000f, near + 1f);
        }

        return (near, far);
    }

    internal static NumericsMatrix4x4 ConvertProjectionToReversedZ(
        NumericsMatrix4x4 projection,
        float? cameraNear = null,
        float? cameraFar = null)
    {
        if (IsReversedZProjection(in projection))
        {
            return projection;
        }

        // For standard perspective projections with explicit (near, far), construct reversed-Z directly in double
        // precision to eliminate catastrophic cancellation in (-1 - M33) when far/near is very large.
        if (cameraNear.HasValue && cameraFar.HasValue
            && float.IsFinite(cameraNear.Value) && float.IsFinite(cameraFar.Value)
            && cameraNear.Value > 0f && cameraFar.Value > cameraNear.Value
            && MathF.Abs(projection.M34 + 1f) < 1e-5f
            && MathF.Abs(projection.M44) < 1e-5f
            && projection.M13 == 0f
            && projection.M23 == 0f)
        {
            double extractedNear = Math.Abs((double)projection.M33) > 1e-9
                ? (double)projection.M43 / projection.M33
                : cameraNear.Value;
            if (Math.Abs(extractedNear - cameraNear.Value) <= Math.Max(1e-4, cameraNear.Value * 0.05))
            {
                double n = cameraNear.Value;
                double f = cameraFar.Value;
                double range = f - n;
                var exact = projection;
                exact.M33 = (float)(n / range);
                exact.M43 = (float)((n * f) / range);
                return exact;
            }
        }

        // General z_rev = w - z transform (column 3 becomes column 4 - column 3).
        var reversed = projection;
        reversed.M13 = (float)((double)projection.M14 - projection.M13);
        reversed.M23 = (float)((double)projection.M24 - projection.M23);
        reversed.M33 = (float)((double)projection.M34 - projection.M33);
        reversed.M43 = (float)((double)projection.M44 - projection.M43);
        return reversed;
    }

    internal static NumericsVector4 ReversedDepthParameters(float near, float far)
    {
        double n = Math.Max(1e-5, near);
        double f = Math.Max(n + 1e-4, far);
        double x = f / n - 1.0;
        return new NumericsVector4((float)x, 1f, (float)(x / f), (float)(1.0 / f));
    }

    internal static ShaderPreviewDepth InvertDepthTestForReversedZ(ShaderPreviewDepth depth) => depth switch
    {
        ShaderPreviewDepth.Less => ShaderPreviewDepth.Greater,
        ShaderPreviewDepth.LEqual => ShaderPreviewDepth.GEqual,
        ShaderPreviewDepth.Greater => ShaderPreviewDepth.Less,
        ShaderPreviewDepth.GEqual => ShaderPreviewDepth.LEqual,
        _ => depth
    };

    internal static ShaderPreviewState AdaptStateForReversedZ(ShaderPreviewState state)
    {
        var invertedTest = InvertDepthTestForReversedZ(state.ZTest);
        float invertedFactor = state.OffsetFactor == 0f ? 0f : -state.OffsetFactor;
        int invertedUnits = -state.OffsetUnits;
        if (invertedTest == state.ZTest && invertedFactor == state.OffsetFactor && invertedUnits == state.OffsetUnits)
        {
            return state;
        }

        return state with
        {
            ZTest = invertedTest,
            OffsetFactor = invertedFactor,
            OffsetUnits = invertedUnits
        };
    }

    internal static (NumericsMatrix4x4 View, NumericsMatrix4x4 Projection, NumericsVector3 Eye) ConvertSceneCamera(
        NumericsMatrix4x4 viewRightHanded,
        NumericsMatrix4x4 openGlProjection,
        NumericsVector3 eyeRightHanded)
    {
        var mirror = NumericsMatrix4x4.CreateScale(-1f, 1f, 1f);
        var depthRemap = NumericsMatrix4x4.Identity;
        depthRemap.M33 = 0.5f;
        depthRemap.M43 = 0.5f;
        return (mirror * viewRightHanded, openGlProjection * depthRemap, new NumericsVector3(-eyeRightHanded.X, eyeRightHanded.Y, eyeRightHanded.Z));
    }

    internal static (NumericsMatrix4x4 View, NumericsMatrix4x4 Projection, NumericsVector3 Eye) ConvertSceneCameraReversedZ(
        NumericsMatrix4x4 viewRightHanded,
        NumericsMatrix4x4 openGlProjection,
        NumericsVector3 eyeRightHanded,
        float? cameraNear = null,
        float? cameraFar = null)
    {
        var (view, forwardProjection, eye) = ConvertSceneCamera(viewRightHanded, openGlProjection, eyeRightHanded);
        return (view, ConvertProjectionToReversedZ(forwardProjection, cameraNear, cameraFar), eye);
    }

    internal static float AcesToneMap(float x)
    {
        if (!float.IsFinite(x) || x <= 0f)
        {
            return 0f;
        }
        float mapped = (x * (2.51f * x + 0.03f)) / MathF.Max(x * (2.43f * x + 0.59f) + 0.14f, 1e-5f);
        return Math.Clamp(mapped, 0f, 1f);
    }

    internal static float LinearToSrgbChannel(float linear)
    {
        if (!float.IsFinite(linear) || linear <= 0f)
        {
            return 0f;
        }
        if (linear >= 1f)
        {
            return 1f;
        }
        return linear <= 0.0031308f
            ? 12.92f * linear
            : 1.055f * MathF.Pow(linear, 1f / 2.4f) - 0.055f;
    }

    internal static float SrgbToLinearChannel(float srgb)
    {
        if (!float.IsFinite(srgb) || srgb <= 0f)
        {
            return 0f;
        }
        return srgb <= 0.04045f
            ? srgb / 12.92f
            : MathF.Pow((srgb + 0.055f) / 1.055f, 2.4f);
    }

    internal static byte[] ResolveHdrToRgba8(
        ReadOnlySpan<Half> hdrRgba,
        int pixelCount,
        bool transparent,
        ReadOnlySpan<float> unblendedDepth = default)
    {
        var output = new byte[checked(pixelCount * 4)];
        int count = Math.Min(pixelCount, hdrRgba.Length / 4);
        bool hasUnblendedMask = transparent && unblendedDepth.Length >= count;

        for (int i = 0; i < count; i++)
        {
            int o = i * 4;
            float r = (float)hdrRgba[o];
            float g = (float)hdrRgba[o + 1];
            float b = (float)hdrRgba[o + 2];
            float a = (float)hdrRgba[o + 3];
            if (!float.IsFinite(r)) r = 0f;
            if (!float.IsFinite(g)) g = 0f;
            if (!float.IsFinite(b)) b = 0f;
            if (!float.IsFinite(a)) a = 0f;

            if (!transparent)
            {
                output[o] = ToByte(LinearToSrgbChannel(AcesToneMap(r)));
                output[o + 1] = ToByte(LinearToSrgbChannel(AcesToneMap(g)));
                output[o + 2] = ToByte(LinearToSrgbChannel(AcesToneMap(b)));
                output[o + 3] = ToByte(Math.Clamp(a, 0f, 1f));
                continue;
            }

            bool isUnblendedPixel = hasUnblendedMask && unblendedDepth[i] < 1f
                && (r > 1e-6f || g > 1e-6f || b > 1e-6f || a > 1e-6f);
            if (isUnblendedPixel)
            {
                output[o] = ToByte(LinearToSrgbChannel(AcesToneMap(r)));
                output[o + 1] = ToByte(LinearToSrgbChannel(AcesToneMap(g)));
                output[o + 2] = ToByte(LinearToSrgbChannel(AcesToneMap(b)));
                output[o + 3] = 255;
            }
            else if (a > 1e-4f)
            {
                float alphaClamped = Math.Clamp(a, 0f, 1f);
                float invA = 1f / alphaClamped;
                float sr = LinearToSrgbChannel(AcesToneMap(r * invA)) * alphaClamped;
                float sg = LinearToSrgbChannel(AcesToneMap(g * invA)) * alphaClamped;
                float sb = LinearToSrgbChannel(AcesToneMap(b * invA)) * alphaClamped;
                output[o] = ToByte(sr);
                output[o + 1] = ToByte(sg);
                output[o + 2] = ToByte(sb);
                output[o + 3] = ToByte(alphaClamped);
            }
            else if (r > 1e-6f || g > 1e-6f || b > 1e-6f)
            {
                output[o] = ToByte(LinearToSrgbChannel(AcesToneMap(r)));
                output[o + 1] = ToByte(LinearToSrgbChannel(AcesToneMap(g)));
                output[o + 2] = ToByte(LinearToSrgbChannel(AcesToneMap(b)));
                output[o + 3] = 0;
            }
        }

        return output;
    }

    private static byte ToByte(float value) =>
        (byte)Math.Clamp((int)MathF.Round(Math.Clamp(value, 0f, 1f) * 255f), 0, 255);

    internal static Dictionary<string, NumericsMatrix4x4> BuildObjectMatrices(NumericsMatrix4x4 world, NumericsMatrix4x4 view, NumericsMatrix4x4 projection)
    {
        var modelView = world * view;
        var modelViewProjection = modelView * projection;
        if (!NumericsMatrix4x4.Invert(world, out var inverseWorld))
        {
            inverseWorld = NumericsMatrix4x4.Identity;
        }

        if (!NumericsMatrix4x4.Invert(modelView, out var inverseModelView))
        {
            inverseModelView = NumericsMatrix4x4.Identity;
        }

        var inverseTransposeModelView = NumericsMatrix4x4.Transpose(inverseModelView);
        return new Dictionary<string, NumericsMatrix4x4>(StringComparer.Ordinal)
        {
            ["glstate_matrix_mvp"] = modelViewProjection,
            ["unity_MatrixMVP"] = modelViewProjection,
            ["glstate_matrix_modelview0"] = modelView,
            ["unity_MatrixMV"] = modelView,
            ["glstate_matrix_invtrans_modelview0"] = inverseTransposeModelView,
            ["unity_MatrixITMV"] = inverseTransposeModelView,
            ["_Object2World"] = world,
            ["unity_ObjectToWorld"] = world,
            ["_World2Object"] = inverseWorld,
            ["unity_WorldToObject"] = inverseWorld
        };
    }

    internal static uint[] ConvertSceneIndices(int[] indicesRightHanded)
    {
        var indices = new uint[indicesRightHanded.Length / 3 * 3];
        for (int i = 0; i < indices.Length; i++)
        {
            indices[i] = (uint)indicesRightHanded[i];
        }

        return indices;
    }

    internal static PreparedScene3DShaderMesh BuildSceneMeshVertices(
        Mesh mesh,
        int firstSubMesh = 0,
        int subMeshCount = 0,
        float[]? positionOverride = null,
        float[]? normalOverride = null)
    {
        ArgumentNullException.ThrowIfNull(mesh);
        var payload = Scene3DMeshGeometryBuilder.BuildFromMesh(
            mesh,
            firstSubMesh,
            subMeshCount,
            positionOverride,
            normalOverride,
            deformedFrame: positionOverride != null,
            out var sourceVertexIndices);
        if (!payload.IsValid)
        {
            throw new InvalidDataException("The scene mesh has no triangles.");
        }

        var interleaved = payload.InterleavedPosNormUv;
        int vertexCount = interleaved.Length / Scene3DMeshGeometryPayload.VertexFloatStride;
        int meshVertexCount = mesh.m_VertexCount;
        var vertices = new ShaderPreviewRenderer.Vertex[vertexCount];

        var tangents = mesh.m_Tangents;
        bool hasTangents = tangents != null && meshVertexCount > 0 && tangents.Length >= meshVertexCount * 4;
        var colors = mesh.m_Colors;
        bool hasColors = colors != null && meshVertexCount > 0 && colors.Length >= meshVertexCount * 4;
        var channels = new (float[]? Values, int Stride)[8];
        if (meshVertexCount > 0)
        {
            for (int channel = 0; channel < channels.Length; channel++)
            {
                var values = mesh.GetUV(channel);
                if (values == null || values.Length == 0)
                {
                    continue;
                }
                if (values.Length % meshVertexCount != 0)
                {
                    continue;
                }
                int stride = values.Length / meshVertexCount;
                if (stride is < 1 or > 4)
                {
                    continue;
                }
                channels[channel] = (values, stride);
            }
        }

        Span<NumericsVector4> uv = stackalloc NumericsVector4[8];
        bool[]? validAuthoredTangents = hasTangents ? new bool[vertexCount] : null;
        bool anyMissingTangent = !hasTangents;

        for (int v = 0; v < vertexCount; v++)
        {
            int o = v * Scene3DMeshGeometryPayload.VertexFloatStride;
            int srcV = sourceVertexIndices != null && v < sourceVertexIndices.Length ? sourceVertexIndices[v] : v;
            bool validSource = (uint)srcV < (uint)meshVertexCount;
            var position = new NumericsVector4(-interleaved[o], interleaved[o + 1], interleaved[o + 2], 1f);
            var normal = new NumericsVector4(-interleaved[o + 3], interleaved[o + 4], interleaved[o + 5], 0f);

            var tangent = new NumericsVector4(1f, 0f, 0f, 1f);
            if (hasTangents && validSource)
            {
                int to = srcV * 4;
                float tx = tangents![to], ty = tangents[to + 1], tz = tangents[to + 2], tw = tangents[to + 3];
                if (float.IsFinite(tx) && float.IsFinite(ty) && float.IsFinite(tz) && float.IsFinite(tw)
                    && (tx * tx + ty * ty + tz * tz) > 1e-8f)
                {
                    tangent = new NumericsVector4(tx, ty, tz, tw == 0f ? 1f : tw);
                    validAuthoredTangents![v] = true;
                }
                else
                {
                    anyMissingTangent = true;
                }
            }

            var color = NumericsVector4.One;
            if (hasColors && validSource)
            {
                int co = srcV * 4;
                float cr = colors![co], cg = colors[co + 1], cb = colors[co + 2], ca = colors[co + 3];
                if (float.IsFinite(cr) && float.IsFinite(cg) && float.IsFinite(cb) && float.IsFinite(ca))
                {
                    color = new NumericsVector4(cr, cg, cb, ca);
                }
            }

            for (int channel = 0; channel < channels.Length; channel++)
            {
                var (values, stride) = channels[channel];
                NumericsVector4 coordinate = default;
                if (values != null && validSource)
                {
                    int baseIdx = srcV * stride;
                    for (int c = 0; c < stride; c++)
                    {
                        float val = values[baseIdx + c];
                        coordinate[c] = float.IsFinite(val) ? val : 0f;
                    }
                }
                else if (channel == 0)
                {
                    coordinate = new NumericsVector4(interleaved[o + 6], interleaved[o + 7], 0f, 0f);
                }
                uv[channel] = coordinate;
            }

            NumericsVector4 weights = NumericsVector4.UnitX;
            NumericsVector4 indicesAsUint = default;
            NumericsVector4 indicesAsFloat = default;
            if (validSource && mesh.m_Skin is { } skin && srcV < skin.Length && skin[srcV] is { } bones
                && bones.weight != null && bones.boneIndex != null)
            {
                int count = Math.Min(4, Math.Min(bones.weight.Length, bones.boneIndex.Length));
                if (count > 0)
                {
                    weights = default;
                    for (int c = 0; c < count; c++)
                    {
                        float bw = bones.weight[c];
                        weights[c] = float.IsFinite(bw) ? bw : 0f;
                        int bi = bones.boneIndex[c];
                        indicesAsFloat[c] = bi;
                        indicesAsUint[c] = BitConverter.Int32BitsToSingle(bi);
                    }
                }
            }

            vertices[v] = new ShaderPreviewRenderer.Vertex(
                position, normal, tangent, color,
                uv[0], uv[1], uv[2], uv[3], uv[4], uv[5], uv[6], uv[7],
                weights, indicesAsUint, indicesAsFloat);
        }

        var indices = ConvertSceneIndices(payload.Indices);
        if (vertices.Length == 0 || indices.Length < 3)
        {
            throw new InvalidDataException("The scene mesh has no triangles.");
        }

        if (anyMissingTangent)
        {
            SynthesizeUvSpaceTangents(vertices, indices, validAuthoredTangents);
        }

        return new PreparedScene3DShaderMesh(vertices, indices) { Occluder = payload.OccluderMesh };
    }

    internal static void SynthesizeUvSpaceTangents(
        ShaderPreviewRenderer.Vertex[] vertices,
        ReadOnlySpan<uint> indices,
        bool[]? preserveAuthored = null)
    {
        int vertexCount = vertices.Length;
        if (vertexCount == 0)
        {
            return;
        }

        var tan1 = new NumericsVector3[vertexCount];
        var tan2 = new NumericsVector3[vertexCount];

        for (int i = 0; i + 2 < indices.Length; i += 3)
        {
            uint ui0 = indices[i];
            uint ui1 = indices[i + 1];
            uint ui2 = indices[i + 2];
            if (ui0 >= (uint)vertexCount || ui1 >= (uint)vertexCount || ui2 >= (uint)vertexCount)
            {
                continue;
            }

            int i0 = (int)ui0;
            int i1 = (int)ui1;
            int i2 = (int)ui2;

            var p0 = vertices[i0].Position;
            var p1 = vertices[i1].Position;
            var p2 = vertices[i2].Position;
            var w0 = vertices[i0].Uv;
            var w1 = vertices[i1].Uv;
            var w2 = vertices[i2].Uv;

            float x1 = p1.X - p0.X, y1 = p1.Y - p0.Y, z1 = p1.Z - p0.Z;
            float x2 = p2.X - p0.X, y2 = p2.Y - p0.Y, z2 = p2.Z - p0.Z;
            float s1 = w1.X - w0.X, t1 = w1.Y - w0.Y;
            float s2 = w2.X - w0.X, t2 = w2.Y - w0.Y;

            float det = s1 * t2 - s2 * t1;
            if (!float.IsFinite(det) || MathF.Abs(det) <= 1e-12f)
            {
                continue;
            }

            float r = 1f / det;
            var sdir = new NumericsVector3((t2 * x1 - t1 * x2) * r, (t2 * y1 - t1 * y2) * r, (t2 * z1 - t1 * z2) * r);
            var tdir = new NumericsVector3((s1 * x2 - s2 * x1) * r, (s1 * y2 - s2 * y1) * r, (s1 * z2 - s2 * z1) * r);
            if (!float.IsFinite(sdir.X) || !float.IsFinite(sdir.Y) || !float.IsFinite(sdir.Z)
                || !float.IsFinite(tdir.X) || !float.IsFinite(tdir.Y) || !float.IsFinite(tdir.Z))
            {
                continue;
            }

            tan1[i0] += sdir;
            tan1[i1] += sdir;
            tan1[i2] += sdir;
            tan2[i0] += tdir;
            tan2[i1] += tdir;
            tan2[i2] += tdir;
        }

        for (int v = 0; v < vertexCount; v++)
        {
            if (preserveAuthored != null && preserveAuthored[v])
            {
                continue;
            }

            var nv = vertices[v].Normal;
            var n = new NumericsVector3(nv.X, nv.Y, nv.Z);
            float nLenSq = n.LengthSquared();
            n = float.IsFinite(nLenSq) && nLenSq > 1e-12f ? n / MathF.Sqrt(nLenSq) : NumericsVector3.UnitY;

            var t = tan1[v] - n * NumericsVector3.Dot(n, tan1[v]);
            float tLenSq = t.LengthSquared();
            NumericsVector4 synthesized;
            if (float.IsFinite(tLenSq) && tLenSq > 1e-10f)
            {
                t /= MathF.Sqrt(tLenSq);
                float handedness = NumericsVector3.Dot(NumericsVector3.Cross(n, t), tan2[v]) < 0f ? -1f : 1f;
                synthesized = new NumericsVector4(t, handedness);
            }
            else
            {
                var refAxis = MathF.Abs(n.Y) < 0.99f ? NumericsVector3.UnitY : NumericsVector3.UnitX;
                t = NumericsVector3.Normalize(NumericsVector3.Cross(refAxis, n));
                synthesized = new NumericsVector4(t, 1f);
            }

            vertices[v] = vertices[v] with { Tangent = synthesized };
        }
    }

    internal static ShaderPreviewState AdjustTransparentOverlayBlend(ShaderPreviewState state)
    {
        if (!state.Blend || state.Operation != ShaderPreviewBlendOp.Add)
        {
            return state;
        }

        if (state.Source == ShaderPreviewBlend.SrcAlpha && state.Destination == ShaderPreviewBlend.OneMinusSrcAlpha)
        {
            return state with
            {
                SourceAlpha = ShaderPreviewBlend.One,
                DestinationAlpha = ShaderPreviewBlend.OneMinusSrcAlpha,
                AlphaOperation = ShaderPreviewBlendOp.Add
            };
        }

        if (state.Destination == ShaderPreviewBlend.One)
        {
            return state with
            {
                SourceAlpha = ShaderPreviewBlend.Zero,
                DestinationAlpha = ShaderPreviewBlend.One,
                AlphaOperation = ShaderPreviewBlendOp.Add
            };
        }

        return state;
    }

    internal static void PromoteUnblendedTransparentAlpha(byte[] rgbaPixels, float[] transparentDepth) =>
        PromoteUnblendedTransparentAlpha(rgbaPixels, transparentDepth, promotePartialAlpha: false);

    internal static void PromoteUnblendedTransparentAlpha(byte[] rgbaPixels, float[] transparentDepth, bool promotePartialAlpha)
    {
        int pixelCount = Math.Min(rgbaPixels.Length / 4, transparentDepth.Length);
        for (int i = 0; i < pixelCount; i++)
        {
            int o = i * 4;
            if (transparentDepth[i] < 1f
                && (promotePartialAlpha ? rgbaPixels[o + 3] < 255 : rgbaPixels[o + 3] == 0)
                && (rgbaPixels[o] != 0 || rgbaPixels[o + 1] != 0 || rgbaPixels[o + 2] != 0 || (promotePartialAlpha && rgbaPixels[o + 3] != 0)))
            {
                rgbaPixels[o + 3] = 255;
            }
        }
    }

    internal static void CullOccludedTransparentDepth(float[] transparentDepth, float[] opaqueDepth)
    {
        int pixelCount = Math.Min(transparentDepth.Length, opaqueDepth.Length);
        for (int i = 0; i < pixelCount; i++)
        {
            float td = transparentDepth[i];
            if (td < 1f && td > opaqueDepth[i] + 1e-5f)
            {
                transparentDepth[i] = 1f;
            }
        }
    }

    internal sealed partial class SceneRenderer : IDisposable
    {
        private const int ProbeTargetSize = 128;
        private const int MaxBuiltInForwardAddLightsPerDraw = 4;
        private static readonly NumericsMatrix4x4 ProbeProjection = ConvertProjectionToReversedZ(
            NumericsMatrix4x4.CreatePerspectiveFieldOfView(1f, 1f, ShaderPreviewCamera.Near, ShaderPreviewCamera.Far),
            ShaderPreviewCamera.Near,
            ShaderPreviewCamera.Far);
        private static readonly IReadOnlyDictionary<string, NumericsMatrix4x4> IdentityObjectMatrices =
            BuildObjectMatrices(NumericsMatrix4x4.Identity, NumericsMatrix4x4.Identity, NumericsMatrix4x4.Identity);
        private static readonly Lazy<(byte[] Vertex, byte[] Pixel)> SkyBackdropBytecode = new(BuildSkyBackdropDxbc);
        private static readonly Lazy<byte[]> SceneDeferredResolvePsBytecode = new(BuildSceneDeferredResolvePsDxbc);
        private static readonly PreviewTextureFormat[] SceneGBufferFormats =
        [
            PreviewTextureFormat.Rgba8Unorm,
            PreviewTextureFormat.Rgba8Unorm,
            PreviewTextureFormat.Rgba16Float,
            PreviewTextureFormat.Rgba16Float
        ];
        private static readonly PreviewTextureFormat[] HdrpLightLayerFormats = [.. SceneGBufferFormats, PreviewTextureFormat.Rgba8Unorm];
        private static readonly string[] DynamicLightingKeys =
        [
            "_MainLightPosition",
            "_MainLightColor",
            "_MainLightOcclusionProbes",
            "_MainLightOcclusionProbesChannel",
            "_MainLightLayerMask",
            "_WorldSpaceLightPos0",
            "_LightColor0",
            "unity_SHAr",
            "unity_SHAg",
            "unity_SHAb",
            "unity_SHBr",
            "unity_SHBg",
            "unity_SHBb",
            "unity_SHC",
            "unity_AmbientSky",
            "unity_AmbientEquator",
            "unity_AmbientGround",
            "glstate_lightmodel_ambient",
            "UNITY_LIGHTMODEL_AMBIENT",
            "_GlossyEnvironmentColor",
            "glossyEnvironmentColor",
            "unity_IndirectSpecColor",
            "unity_FogParams",
            "unity_FogColor",
            "_MainLightShadowParams",
            "_MainLightShadowmapSize",
            "_MainLightShadowOffset0",
            "_MainLightShadowOffset1",
            "_MainLightShadowOffset2",
            "_MainLightShadowOffset3",
            "_CascadeShadowSplitSpheres0",
            "_CascadeShadowSplitSpheres1",
            "_CascadeShadowSplitSpheres2",
            "_CascadeShadowSplitSpheres3",
            "_CascadeShadowSplitSphereRadii",
            "_AdditionalLightsCount",
            "_FPParams0",
            "_FPParams1",
            "_FPParams2",
            "_LightShadowData",
            "unity_ShadowFadeCenterAndType",
            "_LightSplitsNear",
            "_LightSplitsFar",
            "_SubtractiveShadowColor",
            "unity_SpecCube0_HDR",
            "_GlossyEnvironmentCubeMap_HDR"
        ];

        private readonly IShaderPreviewDevice _device;
        private readonly bool _sharedPresentRequested;
        private readonly Dictionary<int, SceneMaterial> _materials = new();
        private readonly Dictionary<int, SceneMesh> _meshes = new();
        private readonly Dictionary<LegacyShaderPreviewPass, SceneGpuPass> _passes = new();
        private readonly Dictionary<PipelineCacheKey, GpuGraphicsPipelineHandle> _pipelines = new();
        private readonly Dictionary<LegacyShaderPreviewPass, GpuGraphicsPipelineHandle> _mirroredOpaquePipelines = new();
        private readonly Dictionary<LegacyShaderPreviewPass, GpuGraphicsPipelineHandle> _transparentPipelines = new();
        private readonly Dictionary<LegacyShaderPreviewPass, GpuGraphicsPipelineHandle> _mirroredTransparentPipelines = new();
        private readonly Dictionary<LegacyShaderPreviewPass, GpuGraphicsPipelineHandle> _depthOnlyPipelines = new();
        private readonly Dictionary<LegacyShaderPreviewPass, GpuGraphicsPipelineHandle> _mirroredDepthOnlyPipelines = new();
        private readonly Dictionary<(LegacyShaderPreviewPass Pass, bool FrontCcw), GpuGraphicsPipelineHandle> _forwardAddPipelines = new();
        private readonly Dictionary<(int Filter, int Wrap, bool Comparison), GpuSamplerHandle> _inlineSamplers = new();
        private readonly Dictionary<string, GpuBufferHandle> _namedStructuredBuffers = new(StringComparer.Ordinal);
        private readonly Dictionary<int, GpuBufferHandle> _defaultStructuredBuffers = new();
        private readonly Dictionary<SharedPerFrameBufferKey, SharedPerFrameBufferEntry> _sharedPerFrameBuffers = new();
        private readonly Dictionary<SharedPerDrawBucketKey, List<SharedPerDrawBufferEntry>> _sharedPerDrawBuffers = new();
        private readonly Dictionary<SharedPerFrameBufferKey, SharedShadowLayerBufferGroup> _sharedShadowLayerGroups = new();
        private readonly Dictionary<(ShaderPreviewProgramKind Stage, int Slot, int ByteSize), GpuBufferHandle> _sharedDynamicPerDrawBuffers = new();
        private readonly Dictionary<string, SharedFrameValuesEntry> _sharedFrameValues = new(StringComparer.Ordinal);
        private readonly Dictionary<string, NumericsVector4> _probeFrameValuesScratch = new(64, StringComparer.Ordinal);
        private readonly Dictionary<string, NumericsVector4> _sharedShadowCasterFrameValues = new(16, StringComparer.Ordinal);
        private readonly Dictionary<int, CachedPerObjectLightIndices> _perObjectLightIndicesCache = new();
        private Scene3DLightInfo[]? _cachedAdditionalLightsSource;
        private int _cachedAdditionalLightsProbeCount = -1;
        private PackedUrpAdditionalLights? _cachedPackedAdditionalLinear;
        private long _packedAdditionalGeneration;
        private long _drawSeq;
        private readonly Dictionary<(ShaderPreviewTexture Texture, bool GenerateMips), ShaderPreviewRenderer.GpuTexture> _texturesByReference = new(TextureUploadRefComparer.Instance);
        private readonly Dictionary<SharedTextureKey, ShaderPreviewRenderer.GpuTexture> _sharedTextures = new();
        private readonly List<GpuTextureHandle> _targetTextures = new();
        private readonly List<GpuSamplerHandle> _targetSamplers = new();
        private readonly List<Scene3DShaderDraw> _visibleScratch = new();
        private readonly List<Scene3DShaderDraw> _opaqueScratch = new();
        private readonly List<Scene3DShaderDraw> _opaqueLinearScratch = new();
        private readonly List<Scene3DShaderDraw> _opaqueDeferredScratch = new();
        private readonly List<Scene3DShaderDraw> _hdrpDeferredScratch = new();
        private readonly List<Scene3DShaderDraw> _opaqueGammaScratch = new();
        private readonly List<Scene3DShaderDraw> _transparentScratch = new();
        private readonly List<(Scene3DShaderDraw Item, SceneMaterial Material, CompiledPass Pass)> _drawnTransparentsScratch = new();
        private readonly List<(Scene3DShaderDraw Item, SceneMaterial Material, CompiledPass Pass)> _drawnUnblendedTransparentsScratch = new();
        private readonly List<(Scene3DShaderDraw Item, SceneMaterial Material, CompiledPass Pass)> _drawnBlendedTransparentsScratch = new();
        private readonly List<Scene3DLightInfo> _forwardAddLightsScratch = new(MaxBuiltInForwardAddLightsPerDraw);
        private readonly HashSet<(int MaterialKey, string PassName)> _warnedPassErrors = new();
        private readonly Comparison<Scene3DShaderDraw> _opaqueSortComparison;
        private readonly Comparison<Scene3DShaderDraw> _transparentSortComparison;
        private readonly SceneFrameContext _frameContext = new();
        private Half[]? _hdrReadbackScratch;
        private int _targetWidth, _targetHeight;
        private bool _linearTargets, _linearMaterials, _targetsUnified;
        private bool _disposed;
        private long _frameId;
        private float _lastFrameTime;
        private bool _hasLastFrameTime;
        private GpuTextureHandle _target, _depthTexture, _transparentDepthTexture;
        private ShaderPreviewRenderer.GpuTexture _opaqueCopy, _depthCopy;
        private GpuTextureHandle _depthArrayCopy;
        private readonly HashSet<DynamicTextureKind> _decalInputs = new();
        private readonly Dictionary<DynamicTextureKind, GpuTextureHandle> _decalTargets = new();
        private GpuGraphicsPipelineHandle _skyPipeline;
        private GpuGraphicsPipelineHandle _skyDepthPipeline;
        private GpuBufferHandle _skyVertexBuffer, _skyIndexBuffer, _skyConstantBuffer;
        private bool _skyInitialized;

        // Reuse the geometry attachments between pipeline-specific lighting passes.
        private GpuTextureHandle _gbuffer0, _gbuffer1, _gbuffer2, _gbuffer3;
        private int _gbufferWidth, _gbufferHeight;
        private GpuGraphicsPipelineHandle _gbufferResolvePipeline;
        private GpuBufferHandle _gbufferResolveCb;
        private GpuGraphicsPipelineHandle _hdrpResolvePipeline;
        private GpuBufferHandle _hdrpResolveCb;
        private GpuSamplerHandle _gbufferResolveSampler;
        private bool _gbufferResolveInitialized;

        // Dynamic mutable Forward+ structured buffers (lazily allocated per shader-declared LightData stride: 80B / 84B / etc.)
        private sealed class DynamicAdditionalLightsBufferEntry
        {
            public GpuBufferHandle Handle;
            public int ByteLen;
            public long LastUpdatedFrameId;
        }
        private readonly Dictionary<int, DynamicAdditionalLightsBufferEntry> _dynamicAdditionalLightsByStride = new();
        private GpuBufferHandle _dynamicForwardPlusZBinSb;
        private int _dynamicForwardPlusZBinSbByteLen;
        private GpuBufferHandle _dynamicForwardPlusTileSb;
        private int _dynamicForwardPlusTileSbByteLen;

        private sealed class TextureUploadRefComparer : IEqualityComparer<(ShaderPreviewTexture Texture, bool GenerateMips)>
        {
            public static TextureUploadRefComparer Instance { get; } = new();
            public bool Equals((ShaderPreviewTexture Texture, bool GenerateMips) x, (ShaderPreviewTexture Texture, bool GenerateMips) y) =>
                ReferenceEquals(x.Texture, y.Texture) && x.GenerateMips == y.GenerateMips;
            public int GetHashCode((ShaderPreviewTexture Texture, bool GenerateMips) obj) =>
                HashCode.Combine(System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(obj.Texture), obj.GenerateMips);
        }

        private readonly record struct SceneMesh(
            GpuBufferHandle Vertices,
            GpuBufferHandle Indices,
            int Count,
            NumericsVector3 LocalMin,
            NumericsVector3 LocalMax);

        private readonly record struct SceneGpuPass(
            GpuGraphicsPipelineHandle Pipeline,
            PreviewVertexAttribute[] VertexAttributes,
            ShaderPreviewParameter? UnusedVertexParameter,
            (int Slot, int Stride)[] VertexStructuredDecls,
            (int Slot, int Stride)[] FragmentStructuredDecls,
            (int Slot, int Stride)[] GeometryStructuredDecls,
            (int Slot, int Stride)[] HullStructuredDecls,
            (int Slot, int Stride)[] DomainStructuredDecls,
            PreviewTextureFormat[]? ColorTargetFormats = null);

        private enum BufferUpdateFrequency : byte
        {
            Static,
            PerFrame,
            PerDraw
        }

        private enum PerFramePassDomain : byte
        {
            Private = 0,
            MainCamera = 1,
            ShadowCaster = 2
        }

        private readonly record struct SharedBufferParamSpec(
            string Name,
            int Offset,
            int Type,
            int Rows,
            int Columns,
            bool IsMatrix,
            int ArraySize,
            bool IsCameraOrGrabTexParam);

        private sealed class SharedPerFrameBufferKey : IEquatable<SharedPerFrameBufferKey>
        {
            private readonly PerFramePassDomain _passDomain;
            private readonly string _bufferName;
            private readonly int _alignedByteSize;
            private readonly RenderPipelineKind _pipelineKind;
            private readonly Type? _providerType;
            private readonly ShaderPreviewGeometry _sceneGeometry;
            private readonly bool _universalPipeline;
            private readonly bool _isLinear;
            private readonly bool _serializedShader;
            private readonly bool _isForwardBase;
            private readonly bool _isForwardAdd;
            private readonly bool _allowSoft;
            private readonly NumericsVector3 _ambientLinear;
            private readonly ShaderPreviewLight _drawLight;
            private readonly ShaderPreviewLight[] _sceneLights;
            private readonly SharedBufferParamSpec[] _parameters;
            private readonly int _hashCode;

            public SharedPerFrameBufferKey(
                PerFramePassDomain passDomain,
                string bufferName,
                int alignedByteSize,
                RenderPipelineKind pipelineKind,
                Type? providerType,
                ShaderPreviewGeometry sceneGeometry,
                bool universalPipeline,
                bool isLinear,
                bool serializedShader,
                bool isForwardBase,
                bool isForwardAdd,
                bool allowSoft,
                NumericsVector3 ambientLinear,
                ShaderPreviewLight drawLight,
                ShaderPreviewLight[] sceneLights,
                SharedBufferParamSpec[] parameters)
            {
                _passDomain = passDomain;
                _bufferName = bufferName;
                _alignedByteSize = alignedByteSize;
                _pipelineKind = pipelineKind;
                _providerType = providerType;
                _sceneGeometry = sceneGeometry;
                _universalPipeline = universalPipeline;
                _isLinear = isLinear;
                _serializedShader = serializedShader;
                _isForwardBase = isForwardBase;
                _isForwardAdd = isForwardAdd;
                _allowSoft = allowSoft;
                _ambientLinear = ambientLinear;
                _drawLight = drawLight;
                _sceneLights = sceneLights;
                _parameters = parameters;

                var hc = new HashCode();
                hc.Add(_passDomain);
                hc.Add(_bufferName, StringComparer.Ordinal);
                hc.Add(_alignedByteSize);
                hc.Add(_pipelineKind);
                hc.Add(_providerType);
                hc.Add(_sceneGeometry);
                hc.Add(_universalPipeline);
                hc.Add(_isLinear);
                hc.Add(_serializedShader);
                hc.Add(_isForwardBase);
                hc.Add(_isForwardAdd);
                hc.Add(_allowSoft);
                hc.Add(_ambientLinear);
                hc.Add(_drawLight);
                hc.Add(_sceneLights.Length);
                for (int i = 0; i < _sceneLights.Length; i++)
                {
                    hc.Add(_sceneLights[i]);
                }
                hc.Add(_parameters.Length);
                for (int i = 0; i < _parameters.Length; i++)
                {
                    hc.Add(_parameters[i]);
                }
                _hashCode = hc.ToHashCode();
            }

            public bool Equals(SharedPerFrameBufferKey? other)
            {
                if (ReferenceEquals(this, other)) return true;
                if (other is null || _hashCode != other._hashCode) return false;
                if (_passDomain != other._passDomain
                    || _alignedByteSize != other._alignedByteSize
                    || _pipelineKind != other._pipelineKind
                    || _providerType != other._providerType
                    || _sceneGeometry != other._sceneGeometry
                    || _universalPipeline != other._universalPipeline
                    || _isLinear != other._isLinear
                    || _serializedShader != other._serializedShader
                    || _isForwardBase != other._isForwardBase
                    || _isForwardAdd != other._isForwardAdd
                    || _allowSoft != other._allowSoft
                    || _ambientLinear != other._ambientLinear
                    || _drawLight != other._drawLight
                    || _sceneLights.Length != other._sceneLights.Length
                    || _parameters.Length != other._parameters.Length
                    || !string.Equals(_bufferName, other._bufferName, StringComparison.Ordinal))
                {
                    return false;
                }
                for (int i = 0; i < _sceneLights.Length; i++)
                {
                    if (_sceneLights[i] != other._sceneLights[i]) return false;
                }
                for (int i = 0; i < _parameters.Length; i++)
                {
                    if (_parameters[i] != other._parameters[i]) return false;
                }
                return true;
            }

            public override bool Equals(object? obj) => obj is SharedPerFrameBufferKey other && Equals(other);
            public override int GetHashCode() => _hashCode;
        }

        private sealed class SharedPerDrawBucketKey : IEquatable<SharedPerDrawBucketKey>
        {
            private readonly PerFramePassDomain _passDomain;
            private readonly string _bufferName;
            private readonly int _alignedByteSize;
            private readonly RenderPipelineKind _pipelineKind;
            private readonly Type? _providerType;
            private readonly ShaderPreviewGeometry _sceneGeometry;
            private readonly bool _universalPipeline;
            private readonly bool _isLinear;
            private readonly bool _serializedShader;
            private readonly bool _isForwardBase;
            private readonly bool _isForwardAdd;
            private readonly bool _allowSoft;
            private readonly NumericsVector3 _ambientLinear;
            private readonly ShaderPreviewLight _drawLight;
            private readonly ShaderPreviewLight[] _sceneLights;
            private readonly int _hashCode;

            public SharedPerDrawBucketKey(
                PerFramePassDomain passDomain,
                string bufferName,
                int alignedByteSize,
                RenderPipelineKind pipelineKind,
                Type? providerType,
                ShaderPreviewGeometry sceneGeometry,
                bool universalPipeline,
                bool isLinear,
                bool serializedShader,
                bool isForwardBase,
                bool isForwardAdd,
                bool allowSoft,
                NumericsVector3 ambientLinear,
                ShaderPreviewLight drawLight,
                ShaderPreviewLight[] sceneLights)
            {
                _passDomain = passDomain;
                _bufferName = bufferName;
                _alignedByteSize = alignedByteSize;
                _pipelineKind = pipelineKind;
                _providerType = providerType;
                _sceneGeometry = sceneGeometry;
                _universalPipeline = universalPipeline;
                _isLinear = isLinear;
                _serializedShader = serializedShader;
                _isForwardBase = isForwardBase;
                _isForwardAdd = isForwardAdd;
                _allowSoft = allowSoft;
                _ambientLinear = ambientLinear;
                _drawLight = drawLight;
                _sceneLights = sceneLights;

                var hc = new HashCode();
                hc.Add(_passDomain);
                hc.Add(_bufferName, StringComparer.Ordinal);
                hc.Add(_alignedByteSize);
                hc.Add(_pipelineKind);
                hc.Add(_providerType);
                hc.Add(_sceneGeometry);
                hc.Add(_universalPipeline);
                hc.Add(_isLinear);
                hc.Add(_serializedShader);
                hc.Add(_isForwardBase);
                hc.Add(_isForwardAdd);
                hc.Add(_allowSoft);
                hc.Add(_ambientLinear);
                hc.Add(_drawLight);
                hc.Add(_sceneLights.Length);
                for (int i = 0; i < _sceneLights.Length; i++)
                {
                    hc.Add(_sceneLights[i]);
                }
                _hashCode = hc.ToHashCode();
            }

            public bool Equals(SharedPerDrawBucketKey? other)
            {
                if (ReferenceEquals(this, other)) return true;
                if (other is null || _hashCode != other._hashCode) return false;
                if (_passDomain != other._passDomain
                    || _alignedByteSize != other._alignedByteSize
                    || _pipelineKind != other._pipelineKind
                    || _providerType != other._providerType
                    || _sceneGeometry != other._sceneGeometry
                    || _universalPipeline != other._universalPipeline
                    || _isLinear != other._isLinear
                    || _serializedShader != other._serializedShader
                    || _isForwardBase != other._isForwardBase
                    || _isForwardAdd != other._isForwardAdd
                    || _allowSoft != other._allowSoft
                    || _ambientLinear != other._ambientLinear
                    || _drawLight != other._drawLight
                    || _sceneLights.Length != other._sceneLights.Length
                    || !string.Equals(_bufferName, other._bufferName, StringComparison.Ordinal))
                {
                    return false;
                }
                for (int i = 0; i < _sceneLights.Length; i++)
                {
                    if (_sceneLights[i] != other._sceneLights[i]) return false;
                }
                return true;
            }

            public override bool Equals(object? obj) => obj is SharedPerDrawBucketKey other && Equals(other);
            public override int GetHashCode() => _hashCode;
        }

        private sealed class SharedPerFrameBufferEntry(GpuBufferHandle gpuBuffer, byte[] scratchData)
        {
            public GpuBufferHandle GpuBuffer { get; } = gpuBuffer;
            public byte[] ScratchData { get; } = scratchData;
            public long LastUpdatedFrameId;
        }

        private readonly record struct SharedPerDrawParamEntry(
            SharedBufferParamSpec Spec,
            ShaderPreviewParameter Param,
            int Start,
            int End,
            PerDrawMatrixSlot? MatrixSlot,
            PerDrawVectorSlot? VectorSlot,
            FramePatchSlot? FramePatchSlot,
            bool IsFramePatched);

        private sealed class SharedPerDrawBufferEntry
        {
            private readonly string _bufferName;
            private readonly int _bufferSlot;
            private readonly int _alignedSize;
            private readonly List<SharedPerDrawParamEntry> _entries;

            public byte[] BaseData { get; }
            public byte[] ScratchData { get; }
            public GpuBufferHandle GpuBuffer { get; set; }
            public bool CanMerge { get; }
            public bool NeedsFrameRefresh;
            public long BaseLastUpdatedFrameId;
            public long LastUploadedDrawSeq;
            public ShaderPreviewBuffer MergedBuffer = null!;
            public ShaderPreviewBuffer? MergedUnifiedBindBuffer;
            public PerDrawMatrixSlot[]? MergedPerDrawMatrices;
            public PerDrawVectorSlot[]? MergedPerDrawVectors;
            public FramePatchSlot[]? MergedFramePatches;

            public SharedPerDrawBufferEntry(
                string bufferName,
                int bufferSlot,
                int alignedSize,
                byte[] baseData,
                byte[] scratchData,
                GpuBufferHandle gpuBuffer,
                bool canMerge,
                bool needsFrameRefresh,
                List<SharedPerDrawParamEntry> entries)
            {
                _bufferName = bufferName;
                _bufferSlot = bufferSlot;
                _alignedSize = alignedSize;
                BaseData = baseData;
                ScratchData = scratchData;
                GpuBuffer = gpuBuffer;
                CanMerge = canMerge;
                NeedsFrameRefresh = needsFrameRefresh;
                _entries = entries;
                RebuildMergedDescriptors();
            }

            public bool HasExactSpecs(IReadOnlyList<SharedPerDrawParamEntry> incoming)
            {
                if (_entries.Count != incoming.Count) return false;
                for (int i = 0; i < _entries.Count; i++)
                {
                    if (_entries[i].Spec != incoming[i].Spec) return false;
                }
                return true;
            }

            public bool IsCompatibleWith(IReadOnlyList<SharedPerDrawParamEntry> incoming)
            {
                if (!CanMerge) return false;
                for (int i = 0; i < incoming.Count; i++)
                {
                    var inc = incoming[i];
                    for (int j = 0; j < _entries.Count; j++)
                    {
                        var ex = _entries[j];
                        if (inc.Start < ex.End && ex.Start < inc.End)
                        {
                            if (inc.Spec != ex.Spec
                                || inc.MatrixSlot != ex.MatrixSlot
                                || inc.VectorSlot != ex.VectorSlot
                                || inc.FramePatchSlot != ex.FramePatchSlot
                                || inc.IsFramePatched != ex.IsFramePatched)
                            {
                                return false;
                            }
                        }
                    }
                }
                return true;
            }

            public bool MergeFrom(IReadOnlyList<SharedPerDrawParamEntry> incoming, bool incomingNeedsFrameRefresh)
            {
                bool added = false;
                for (int i = 0; i < incoming.Count; i++)
                {
                    var inc = incoming[i];
                    bool exists = false;
                    for (int j = 0; j < _entries.Count; j++)
                    {
                        if (_entries[j].Spec == inc.Spec)
                        {
                            exists = true;
                            break;
                        }
                    }
                    if (!exists)
                    {
                        _entries.Add(inc);
                        added = true;
                    }
                }
                bool refreshChanged = !NeedsFrameRefresh && incomingNeedsFrameRefresh;
                if (refreshChanged)
                {
                    NeedsFrameRefresh = true;
                }
                if (added)
                {
                    RebuildMergedDescriptors();
                }
                return added || refreshChanged;
            }

            private void RebuildMergedDescriptors()
            {
                var allParams = new ShaderPreviewParameter[_entries.Count];
                List<PerDrawMatrixSlot>? matrices = null;
                List<PerDrawVectorSlot>? vectors = null;
                List<FramePatchSlot>? patches = null;
                List<ShaderPreviewParameter>? unpatched = null;
                bool anyPatched = false;

                for (int i = 0; i < _entries.Count; i++)
                {
                    var e = _entries[i];
                    allParams[i] = e.Param;
                    if (e.MatrixSlot is { } ms)
                    {
                        matrices ??= [];
                        matrices.Add(ms);
                    }
                    if (e.VectorSlot is { } vs)
                    {
                        vectors ??= [];
                        vectors.Add(vs);
                    }
                    if (e.FramePatchSlot is { } fp)
                    {
                        patches ??= [];
                        patches.Add(fp);
                    }
                    if (e.IsFramePatched)
                    {
                        if (!anyPatched)
                        {
                            anyPatched = true;
                            unpatched = new List<ShaderPreviewParameter>(_entries.Count);
                            for (int prev = 0; prev < i; prev++)
                            {
                                unpatched.Add(_entries[prev].Param);
                            }
                        }
                    }
                    else if (anyPatched)
                    {
                        unpatched!.Add(e.Param);
                    }
                }

                MergedBuffer = new ShaderPreviewBuffer(_bufferName, _bufferSlot, _alignedSize, allParams);
                MergedUnifiedBindBuffer = anyPatched
                    ? new ShaderPreviewBuffer(_bufferName, _bufferSlot, _alignedSize,
                        unpatched!.Count == 0 ? Array.Empty<ShaderPreviewParameter>() : unpatched.ToArray())
                    : null;
                MergedPerDrawMatrices = matrices?.ToArray();
                MergedPerDrawVectors = vectors?.ToArray();
                MergedFramePatches = patches?.ToArray();
            }
        }

        private readonly record struct CachedPerObjectLightIndices(
            NumericsVector3 WorldCenterLH,
            NumericsVector4 LightData,
            NumericsVector4 LightIndices0,
            NumericsVector4 LightIndices1);

        private sealed class SharedShadowLayerVariant(GpuBufferHandle gpuBuffer)
        {
            public GpuBufferHandle GpuBuffer { get; } = gpuBuffer;
            public long LastUploadedFrameId;
            public bool HasUploadedStaticState;
        }

        private sealed class SharedShadowLayerBufferGroup(byte[] baseData, byte[] scratchData)
        {
            public const int MaxCachedVariants = 16;
            public byte[] BaseData { get; } = baseData;
            public byte[] ScratchData { get; } = scratchData;
            public long BaseLastUpdatedFrameId;
            public Dictionary<(byte ShadowState, uint LayerMask), SharedShadowLayerVariant> Variants { get; } = new();
            public GpuBufferHandle FallbackGpuBuffer;
        }

        private sealed class SharedFrameValuesEntry(
            bool isLinear,
            string[] cameraAndGrabTextures,
            Dictionary<string, NumericsVector4> values)
        {
            public bool IsLinear { get; } = isLinear;
            public string[] CameraAndGrabTextures { get; } = cameraAndGrabTextures;
            public Dictionary<string, NumericsVector4> Values { get; } = values;
            public long LastUpdatedFrameId;
            public bool LastUnifiedMode;
        }

        [InlineArray(16)]
        private struct BoundCbSlots
        {
            private int _element0;
        }

        private enum PerDrawMatrixKind : byte
        {
            ObjectToWorld,
            WorldToObject,
            ModelView,
            ModelViewProjection,
            InverseTransposeModelView,
            WorldToLight,
            HdrpDecalNormalToWorld
        }

        private enum PerDrawVectorKind : byte
        {
            WorldTransformParams,
            MainLightShadowParams,
            RenderingLayer,
            LightmapST,
            LightmapHdr,
            LightData,
            LightIndices,
            SpecCube0Hdr,
            SpecCube0BoxMin,
            SpecCube0BoxMax,
            SpecCube0ProbePosition,
            SpecCube0Rotation,
            BuiltIn4LightPosX0,
            BuiltIn4LightPosY0,
            BuiltIn4LightPosZ0,
            BuiltIn4LightAtten0,
            BuiltInLightColorArray,
            BuiltInLightColor0,
            BuiltInLightColor1,
            BuiltInLightColor2,
            BuiltInLightColor3,
            ForwardAddLightPos,
            ForwardAddLightColor,
            HdrpDecalLayerMask
        }

        private enum FramePatchKind : byte
        {
            MainLightWorldToShadow,
            BuiltInWorldToShadow,
            BuiltInWorld2Shadow0,
            MainLightLayerMask,
            AdditionalLightsPosition,
            AdditionalLightsColor,
            AdditionalLightsAttenuation,
            AdditionalLightsSpotDir,
            AdditionalLightsOcclusionProbes,
            AdditionalLightsLayerMasks,
            ForwardPlusZBins,
            ForwardPlusTiles,
            ProbeBoxMin,
            ProbeBoxMax,
            ProbePosition,
            ProbeMipScaleOffset,
            ProbeRotation,
            ProbeCount,
            FpParams0,
            FpParams1,
            FpParams2,
            HeightFog,
            HdrpDirectionalLightCount,
            HdrpWorldDirectionalLightCount,
            HdrpIndirectDiffuseMultiplier,
            HdrpIndirectDiffuseLayers,
            HdrpReflectionMultiplier,
            HdrpReflectionLayers,
            HdrpEnvLightSkyEnabled,
            HdrpEnableSkyReflection,
            HdrpCascadeShadowAtlasSize,
            HdrpShadowAtlasSize,
            HdrpCascadeShadowCount,
            HdrpDirectionalShadowIndex,
            HdrpEnableDecalLayers,
            HdrpFogEnabled,
            HdrpFogColorMode,
            HdrpFogColor,
            HdrpHeightFogBaseHeight,
            HdrpHeightFogExponents,
            HdrpHeightFogBaseExtinction,
            HdrpHeightFogBaseScattering,
            HdrpMaxFogDistance,
            HdrpMipFogParameters,
            HdrpShapeParamsAndMaxScatterDists,
            HdrpTransmissionTintsAndFresnel0,
            HdrpWorldScalesAndThicknessRemaps,
            HdrpDualLobeAndDiffusePower,
            HdrpDiffusionProfileHashTable,
            HdrpDiffusionProfileCount,
            HdrpTexturingModeFlags,
            HdrpTransmissionFlags,
            HdrpCookieAtlasSize,
            HdrpCookieAtlasData,
            HdrpAmbientOcclusionParam
        }

        private enum DynamicTextureKind : byte
        {
            None = 0,
            CameraOpaque = 1,
            CameraDepth = 2,
            MainLightShadowMap = 3,
            ScreenSpaceShadowMap = 4,
            SpecCube0 = 5,
            Lightmap = 6,
            LightmapDir = 7,
            ShadowMask = 8,
            GlossyEnvironmentCube = 9,
            ReflectionProbeAtlas = 10,
            DecalColor,
            DecalNormal,
            CameraDepthArray,
            HdrpDBuffer0, HdrpDBuffer1, HdrpDBuffer2, HdrpDBuffer3,
            HdrpExposure,
            HdrpSkyCubeArray,
            HdrpSkyCube,
            HdrpCascadeShadowAtlas,
            HdrpPunctualShadowAtlas,
            HdrpDecalPrepass,
            HdrpCookieAtlas,
            HdrpAmbientOcclusion
        }

        [Flags]
        private enum CameraDepthViews : byte { None = 0, Texture2D = 1, Texture2DArray = 2 }

        private enum DynamicStructuredKind : byte
        {
            None = 0,
            AdditionalLights = 1,
            ForwardPlusZBins = 2,
            ForwardPlusTiles = 3,
            HdrpDirectionalLights = 4,
            HdrpDirectionalShadowData = 5,
            HdrpShadowDatas = 6,
            HdrpPunctualLights = 7
        }

        private readonly record struct PerDrawMatrixSlot(int Offset, byte Rows, byte Columns, PerDrawMatrixKind Kind);
        private readonly record struct PerDrawVectorSlot(int Offset, byte Columns, int ArraySize, PerDrawVectorKind Kind);
        private readonly record struct FramePatchSlot(int Offset, byte Rows, byte Columns, int ArraySize, FramePatchKind Kind, int ParamType = 0, string? Name = null)
        {
            internal FramePatchSlot(ShaderPreviewParameter p, FramePatchKind kind) : this(p.Offset, (byte)p.Rows, (byte)p.Columns,
                p.ArraySize, kind, p.Type, kind == FramePatchKind.HeightFog ? p.Name : null) { }
        }

        private readonly record struct CompiledTextureBinding(
            int Slot,
            int SamplerSlot,
            DynamicTextureKind DynamicKind,
            ShaderPreviewRenderer.GpuTexture StaticTexture);

        private readonly record struct CompiledSamplerBinding(int Slot, GpuSamplerHandle Sampler);

        private readonly record struct CompiledStructuredBinding(
            int Slot,
            int DeclaredStride,
            DynamicStructuredKind DynamicKind,
            GpuBufferHandle StaticBuffer);

        private sealed class CompiledConstantBuffer(
            ShaderPreviewBuffer buffer,
            int slot,
            BufferUpdateFrequency frequency,
            bool needsFrameRefresh,
            GpuBufferHandle gpuBuffer,
            byte[]? baseData,
            byte[]? scratchData,
            PerDrawMatrixSlot[]? perDrawMatrices,
            PerDrawVectorSlot[]? perDrawVectors,
            FramePatchSlot[]? framePatches,
            bool needsInverseWorld,
            bool needsModelView,
            bool needsInverseTransposeModelView,
            ShaderPreviewBuffer? unifiedBindBuffer = null,
            SharedPerFrameBufferEntry? sharedPerFrame = null,
            SharedPerDrawBufferEntry? sharedPerDraw = null,
            SharedShadowLayerBufferGroup? sharedShadowLayer = null)
        {
            public ShaderPreviewBuffer Buffer { get; } = buffer;
            public ShaderPreviewBuffer? UnifiedBindBuffer { get; } = unifiedBindBuffer;
            public int Slot { get; } = slot;
            public BufferUpdateFrequency Frequency { get; } = frequency;
            public bool NeedsFrameRefresh { get; } = needsFrameRefresh;
            public GpuBufferHandle GpuBuffer { get; } = gpuBuffer;
            public byte[]? BaseData { get; } = baseData;
            public byte[]? ScratchData { get; } = scratchData;
            public PerDrawMatrixSlot[]? PerDrawMatrices { get; } = perDrawMatrices;
            public PerDrawVectorSlot[]? PerDrawVectors { get; } = perDrawVectors;
            public FramePatchSlot[]? FramePatches { get; } = framePatches;
            public SharedPerFrameBufferEntry? SharedPerFrame { get; } = sharedPerFrame;
            public SharedPerDrawBufferEntry? SharedPerDraw { get; } = sharedPerDraw;
            public SharedShadowLayerBufferGroup? SharedShadowLayer { get; } = sharedShadowLayer;
            public bool NeedsInverseWorld { get; } = needsInverseWorld;
            public bool NeedsModelView { get; } = needsModelView;
            public bool NeedsInverseTransposeModelView { get; } = needsInverseTransposeModelView;
            public bool HasMainLightShadowParams { get; } =
                perDrawVectors != null && perDrawVectors.Any(static v => v.Kind == PerDrawVectorKind.MainLightShadowParams);
            public bool HasRenderingLayer { get; } =
                perDrawVectors != null && perDrawVectors.Any(static v => v.Kind == PerDrawVectorKind.RenderingLayer);
            public bool IsShadowOrLayerOnly { get; } =
                (perDrawMatrices == null || perDrawMatrices.Length == 0)
                && perDrawVectors is { Length: > 0 }
                && perDrawVectors.All(static v => v.Kind is PerDrawVectorKind.MainLightShadowParams or PerDrawVectorKind.RenderingLayer);
            public long LastUpdatedFrameId;
            public long LastUploadedStateFrameId;
            public byte LastUploadedShadowState;
            public uint LastUploadedRenderingLayerMask;
            public bool HasUploadedStaticState;
        }

        private sealed class CompiledStage(
            CompiledConstantBuffer[] buffers,
            CompiledConstantBuffer[] perDrawBuffers,
            CompiledTextureBinding[] textures,
            CompiledSamplerBinding[] inlineSamplers,
            CompiledStructuredBinding[] structuredBuffers,
            bool anyNeedsFrameRefresh,
            bool anyNeedsInverseWorld,
            bool anyNeedsModelView,
            bool anyNeedsInverseTransposeModelView,
            bool usesDynamicPerDrawTextures,
            bool usesForwardPlusBuffers)
        {
            public CompiledConstantBuffer[] Buffers { get; } = buffers;
            public CompiledConstantBuffer[] PerDrawBuffers { get; } = perDrawBuffers;
            public CompiledTextureBinding[] Textures { get; } = textures;
            public CompiledSamplerBinding[] InlineSamplers { get; } = inlineSamplers;
            public CompiledStructuredBinding[] StructuredBuffers { get; } = structuredBuffers;
            public bool AnyNeedsFrameRefresh { get; } = anyNeedsFrameRefresh;
            public bool AnyNeedsInverseWorld { get; } = anyNeedsInverseWorld;
            public bool AnyNeedsModelView { get; } = anyNeedsModelView;
            public bool AnyNeedsInverseTransposeModelView { get; } = anyNeedsInverseTransposeModelView;
            public bool UsesDynamicPerDrawTextures { get; } = usesDynamicPerDrawTextures;
            public bool UsesForwardPlusBuffers { get; } = usesForwardPlusBuffers;
        }

        private sealed class CompiledPass(
            ShaderPreviewDraw operation,
            ShaderPreviewDraw frameDraw,
            Dictionary<string, NumericsVector4>? ownValuesTarget,
            SceneGpuPass gpu,
            CompiledStage vertex,
            CompiledStage fragment,
            CompiledStage? geometry = null,
            CompiledStage? hull = null,
            CompiledStage? domain = null)
        {
            public ShaderPreviewDraw Operation { get; } = operation;
            public ShaderPreviewDraw FrameDraw { get; } = frameDraw;
            public Dictionary<string, NumericsVector4>? OwnValuesTarget { get; } = ownValuesTarget;
            public SceneGpuPass Gpu { get; } = gpu;
            public CompiledStage Vertex { get; } = vertex;
            public CompiledStage Fragment { get; } = fragment;
            public CompiledStage? Geometry { get; } = geometry;
            public CompiledStage? Hull { get; } = hull;
            public CompiledStage? Domain { get; } = domain;
            public bool HasTessellation => Hull != null && Domain != null;
            public GpuGraphicsPipelineHandle DepthPipeline, MirroredDepthPipeline;
            public bool DepthNeedsFragment;
            public bool AnyNeedsFrameRefresh { get; } = vertex.AnyNeedsFrameRefresh || fragment.AnyNeedsFrameRefresh
                || (geometry?.AnyNeedsFrameRefresh ?? false) || (hull?.AnyNeedsFrameRefresh ?? false) || (domain?.AnyNeedsFrameRefresh ?? false);
            public bool AnyNeedsInverseWorld { get; } = vertex.AnyNeedsInverseWorld || fragment.AnyNeedsInverseWorld
                || (geometry?.AnyNeedsInverseWorld ?? false) || (hull?.AnyNeedsInverseWorld ?? false) || (domain?.AnyNeedsInverseWorld ?? false);
            public bool AnyNeedsModelView { get; } = vertex.AnyNeedsModelView || fragment.AnyNeedsModelView
                || (geometry?.AnyNeedsModelView ?? false) || (hull?.AnyNeedsModelView ?? false) || (domain?.AnyNeedsModelView ?? false);
            public bool AnyNeedsInverseTransposeModelView { get; } = vertex.AnyNeedsInverseTransposeModelView || fragment.AnyNeedsInverseTransposeModelView
                || (geometry?.AnyNeedsInverseTransposeModelView ?? false) || (hull?.AnyNeedsInverseTransposeModelView ?? false) || (domain?.AnyNeedsInverseTransposeModelView ?? false);
            public bool UsesDynamicPerDrawTextures { get; } = vertex.UsesDynamicPerDrawTextures || fragment.UsesDynamicPerDrawTextures
                || (geometry?.UsesDynamicPerDrawTextures ?? false) || (hull?.UsesDynamicPerDrawTextures ?? false) || (domain?.UsesDynamicPerDrawTextures ?? false);
            public bool UsesForwardPlusBuffers { get; } = vertex.UsesForwardPlusBuffers || fragment.UsesForwardPlusBuffers
                || (geometry?.UsesForwardPlusBuffers ?? false) || (hull?.UsesForwardPlusBuffers ?? false) || (domain?.UsesForwardPlusBuffers ?? false);

            public bool AnyTextureHasKind(DynamicTextureKind kind) => AnyTextureHasKind(kind, kind);

            public bool AnyTextureHasKind(DynamicTextureKind first, DynamicTextureKind last)
            {
                return HasKind(Vertex) || HasKind(Fragment) || (Geometry != null && HasKind(Geometry)) ||
                    (Hull != null && HasKind(Hull)) || (Domain != null && HasKind(Domain));

                bool HasKind(CompiledStage stage)
                {
                    var textures = stage.Textures;
                    for (int i = 0; i < textures.Length; i++)
                    {
                        if (textures[i].DynamicKind >= first && textures[i].DynamicKind <= last) return true;
                    }
                    return false;
                }
            }
        }

        private struct PassBindState
        {
            public GpuGraphicsPipelineHandle LastPipeline;
            public byte LastStencilRef;
            public GpuBufferHandle LastVertexBuffer;
            public GpuBufferHandle LastIndexBuffer;
            public PreviewPrimitiveTopology LastTopology;
            public CompiledPass? LastMaterialPass;
            public bool HasPipeline;
            public bool IsFallbackBound;
            public int LastFallbackMaterialKey;
            public GpuSamplerHandle LastFallbackSampler;
            public int LastLightmapIndex;
            public GpuTextureHandle LastSpecCubeImage;
            public BoundCbSlots LastVsCbIds;
            public BoundCbSlots LastPsCbIds;

            public void InvalidateConstantBuffers()
            {
                LastVsCbIds = default;
                LastPsCbIds = default;
            }
        }

        private struct DrawMatrixCache
        {
            public NumericsMatrix4x4 World;
            public NumericsMatrix4x4 InverseWorld;
            public NumericsMatrix4x4 ModelView;
            public NumericsMatrix4x4 ModelViewProjection;
            public NumericsMatrix4x4 InverseTransposeModelView;
            public bool IsMirrored;
            public bool HasInverseWorld;
            public bool HasModelView;
            public bool HasModelViewProjection;
            public bool HasInverseTransposeModelView;
        }

        private sealed class SceneFrameContext
        {
            public long FrameId;
            public int Width;
            public int Height;
            public float Near;
            public float Far;
            public float Time;
            public float DeltaTime;
            public NumericsMatrix4x4 View;
            public NumericsMatrix4x4 RenderProjection;
            public NumericsMatrix4x4 ViewProj;
            public NumericsMatrix4x4 InvViewProj;
            public NumericsVector3 Eye;
            public Scene3DEffectiveLighting? SceneLighting;
            public (Scene3DHeightFogVolume? Volume, float Weight) HeightFog;
            public Scene3DShaderRenderOptions Options;

            public NumericsVector3 MainLightDirLH;
            public NumericsVector3 MainLightColorLinear;
            public NumericsVector3 MainLightColorGamma;
            public float MainLightShadowStrength;
            public bool MainLightSoftShadows;
            public float MainLightShadowBias;
            public float MainLightShadowNormalBias;

            public bool ShadowActive;
            public bool ScreenSpaceShadowReady;
            public NumericsMatrix4x4 LightView;
            public NumericsMatrix4x4 LightOrthoRev;
            public NumericsMatrix4x4 LightViewProj;
            public NumericsMatrix4x4 WorldToShadow0;
            public NumericsVector4 ShadowBiasUrp;
            public NumericsVector4 ShadowBiasBuiltIn;
            public PackedMainLightShadowUniforms PackedShadows;

            internal static readonly PackedUrpAdditionalLights EmptyUrpLights = UrpRenderPipelineProvider.PackAdditionalLights(null);
            public PackedUrpAdditionalLights PackedAdditionalLinear = EmptyUrpLights;
            public bool HasDynamicAdditionalLights;
            public uint HdrpDirectionalLightCount;
            public bool IsHdrpScene;
            public bool HasHdrpVolumeState;
            public EvaluatedHdrpVolumeState HdrpVolumeState;
            public float HdrpExposureMultiplier = 1f;
            public float HdrpInverseExposureMultiplier = 1f;
            public bool HasHdrpSky;
            public GpuTextureHandle HdrpSkyCube;
            public GpuTextureHandle HdrpSkyCubeArray;
            public GpuTextureHandle HdrpDeferredIblCube;
            public float HdrpDeferredIblMaxMip;
            public float HdrpDeferredIblIntensity;
            public uint HdrpDeferredIblLayers = 255u;
            public bool HdrpDirectionalShadowActive;
            public bool HdrpPunctualShadowActive;
            public uint HdrpCascadeShadowCount;
            public int HdrpDirectionalShadowIndex = -1;
            public NumericsVector4 HdrpCascadeShadowAtlasSize = NumericsVector4.One;
            public NumericsVector4 HdrpShadowAtlasSize = NumericsVector4.One;
            public NumericsVector3 HdrpDirectionalShadowTintLinear;
            public float HdrpDirectionalShadowDimmer;
            public float HdrpDirectionalShadowPenumbraTint;
            public bool HdrpDecalPrepassActive;
            public uint HdrpActiveProbeCount;
            public HdrpRenderPipelineProvider.HdrpFogShaderParams HdrpFog;
            public NumericsVector4[]? HdrpDpShapeParams;
            public NumericsVector4[]? HdrpDpTransmissionTints;
            public NumericsVector4[]? HdrpDpWorldScales;
            public NumericsVector4[]? HdrpDpDualLobe;
            public uint[]? HdrpDpHashTable;
            public uint HdrpDpCount = 1u;
            public uint HdrpDpTexturingModeFlags;
            public uint HdrpDpTransmissionFlags;
            public NumericsVector4 HdrpCookieAtlasSize = NumericsVector4.One;
            public NumericsVector4 HdrpCookieAtlasData = new(1f, 1f, 0f, 0f);
            public bool HdrpSsaoReady;
            public bool HdrpAutoExposureActive;
            public bool HdrpAutoExposureSnapImmediate;
            public float HdrpAutoExposureDeltaTime;
            public GpuTextureHandle HdrpAutoExposureStateTex;
            public GpuTextureHandle HdrpBloomTexture;

            public NumericsVector4 FogParamsLinear;
            public NumericsVector4 FogColorLinear;
            public NumericsVector4 FogParamsGamma;
            public NumericsVector4 FogColorGamma;
            public int ActiveFogMode;
            public UnityShaderShVectors AmbientSh;
            public NumericsVector3 AmbientSkyLinear;
            public NumericsVector3 AmbientEquatorLinear;
            public NumericsVector3 AmbientGroundLinear;
            public float ReflectionIntensity = 1f;
            public ProbeAtlas? ReflectionAtlas;

            public ShaderPreviewRenderer.GpuTexture DefaultSpecCube;
            public NumericsVector4 DefaultSpecCubeHdrLinear;
            public NumericsVector4 DefaultSpecCubeHdrGamma;
            public NumericsVector4 DefaultSpecCubeHdrFallback;
        }

        private struct DrawContext
        {
            public Scene3DShaderDraw Draw;
            public NumericsVector3 WorldCenterLH;
            public NumericsVector4 LightmapST;
            public CompiledLightmap? Lightmap;
            public ShaderPreviewRenderer.GpuTexture SpecCube;
            public NumericsVector4 SpecCubeHdrLinear;
            public NumericsVector4 SpecCubeHdrGamma;
            public NumericsVector4 SpecCubeHdrFallback;
            public NumericsVector4 SpecCubeBoxMin;
            public NumericsVector4 SpecCubeBoxMax;
            public NumericsVector4 SpecCubeProbePos;
            public NumericsVector4 SpecCubeRotation;
            public bool HasUrpLightIndices;
            public NumericsVector4 UrpLightData;
            public NumericsVector4 UrpLightIndices0;
            public NumericsVector4 UrpLightIndices1;
            public bool HasBuiltInVertexLights;
            public PackedBuiltInVertexLights BuiltInVertexLights;
            public NumericsMatrix4x4 ForwardAddWorldToLight;
            public NumericsVector4 ForwardAddLightPos;
            public NumericsVector4 ForwardAddLightColor;
            public bool IsForwardAddPass;
            public NumericsMatrix4x4 HdrpDecalNormalToWorld;
            public uint HdrpDecalLayerMask;
        }

        private readonly record struct BytecodeDigest(int Length, ulong H0, ulong H1, ulong H2, ulong H3)
        {
            public static BytecodeDigest Compute(byte[]? bytecode)
            {
                if (bytecode == null || bytecode.Length == 0)
                {
                    return default;
                }

                Span<byte> digest = stackalloc byte[32];
                SHA256.TryHashData(bytecode, digest, out _);
                return new BytecodeDigest(
                    bytecode.Length,
                    BinaryPrimitives.ReadUInt64LittleEndian(digest[0..8]),
                    BinaryPrimitives.ReadUInt64LittleEndian(digest[8..16]),
                    BinaryPrimitives.ReadUInt64LittleEndian(digest[16..24]),
                    BinaryPrimitives.ReadUInt64LittleEndian(digest[24..32]));
            }
        }

        private readonly record struct PipelineCacheKey(
            ShaderPreviewState State,
            BytecodeDigest Vertex,
            BytecodeDigest Fragment,
            BytecodeDigest Geometry,
            BytecodeDigest Hull,
            BytecodeDigest Domain,
            bool DepthOnly,
            bool FrontCounterClockwise,
            PreviewTextureFormat[]? ColorTargetFormats);

        private readonly record struct SharedTextureKey(
            string? AssetCacheKey,
            int Width,
            int Height,
            int MipCount,
            PreviewTextureFormat Format,
            int BytesPerBlock,
            bool BlockCompressed,
            int Filter,
            int Wrap,
            int WrapV,
            int WrapW,
            int Anisotropy,
            int MipBiasBits,
            int ArraySize,
            bool Comparison,
            int VolumeDepth,
            ShaderPreviewTextureDimension Dimension,
            bool Srgb,
            bool GenerateMips,
            int PixelByteLength,
            ulong ContentHash0,
            ulong ContentHash1,
            ulong ContentHash2,
            ulong ContentHash3)
        {
            public static SharedTextureKey Create(ShaderPreviewTexture texture, bool generateMips = false)
            {
                string? assetCacheKey = string.IsNullOrEmpty(texture.AssetCacheKey) ? null : texture.AssetCacheKey;
                ulong h0 = 0, h1 = 0, h2 = 0, h3 = 0;
                if (assetCacheKey == null)
                {
                    Span<byte> digest = stackalloc byte[32];
                    SHA256.TryHashData(texture.Pixels, digest, out _);
                    h0 = BinaryPrimitives.ReadUInt64LittleEndian(digest[0..8]);
                    h1 = BinaryPrimitives.ReadUInt64LittleEndian(digest[8..16]);
                    h2 = BinaryPrimitives.ReadUInt64LittleEndian(digest[16..24]);
                    h3 = BinaryPrimitives.ReadUInt64LittleEndian(digest[24..32]);
                }

                return new SharedTextureKey(
                    AssetCacheKey: assetCacheKey,
                    Width: texture.Width,
                    Height: texture.Height,
                    MipCount: texture.MipCount,
                    Format: texture.Format,
                    BytesPerBlock: texture.BytesPerBlock,
                    BlockCompressed: texture.BlockCompressed,
                    Filter: texture.Filter,
                    Wrap: texture.Wrap,
                    WrapV: texture.EffectiveWrapV,
                    WrapW: texture.EffectiveWrapW,
                    Anisotropy: texture.Anisotropy,
                    MipBiasBits: BitConverter.SingleToInt32Bits(texture.MipBias),
                    ArraySize: texture.ArraySize,
                    Comparison: texture.Comparison,
                    VolumeDepth: texture.VolumeDepth,
                    Dimension: texture.Dimension,
                    Srgb: texture.Srgb,
                    GenerateMips: generateMips,
                    PixelByteLength: texture.Pixels.Length,
                    ContentHash0: h0,
                    ContentHash1: h1,
                    ContentHash2: h2,
                    ContentHash3: h3);
            }
        }

        private sealed class SceneMaterial
        {
            public SceneMaterial(
                ShaderPreviewScene scene,
                CompiledPass[] passes,
                CompiledPass? shadowCasterPass,
                Dictionary<string, NumericsVector4>? shadowCasterFrameValues,
                CompiledPass? forwardAddPass,
                bool transparent,
                bool isLinear,
                bool isDeferredGBuffer,
                bool usesScreenSpaceShadow,
                bool hasAlphaTestShadowFallback,
                ShaderPreviewRenderer.GpuTexture alphaTestShadowBaseMap,
                NumericsVector4 alphaTestShadowUvST,
                float alphaTestShadowCutoff,
                float alphaTestShadowAlphaScale,
                IReadOnlySet<string> grabTextures,
                SharedFrameValuesEntry sharedFrameValues,
                List<GpuBufferHandle> ownedConstantBuffers)
            {
                Scene = scene;
                Passes = passes;
                ShadowCasterPass = shadowCasterPass;
                ShadowCasterFrameValues = shadowCasterFrameValues;
                ForwardAddPass = forwardAddPass;
                Transparent = transparent;
                IsLinear = isLinear;
                IsDeferredGBuffer = isDeferredGBuffer;
                IsHdrpMeshDecal = scene.PipelineKind == RenderPipelineKind.Hdrp && passes[0].Operation.Pass.LightMode == "DBufferMesh";
                IsHdrpDecalProjector = scene.PipelineKind == RenderPipelineKind.Hdrp &&
                    passes[0].Operation.Pass.LightMode.Equals("DBufferProjector", StringComparison.OrdinalIgnoreCase);
                IsHdrpDistortionOnly = scene.PipelineKind == RenderPipelineKind.Hdrp && scene.IsHdrpDistortionOnly;
                UsesHdrpAmbientOcclusion = scene.PipelineKind == RenderPipelineKind.Hdrp &&
                    passes.Any(static p => p.AnyTextureHasKind(DynamicTextureKind.HdrpAmbientOcclusion, DynamicTextureKind.HdrpAmbientOcclusion));
                if (scene.HdrpSettings is { Decals: true } settings && (IsHdrpMeshDecal || IsHdrpDecalProjector ||
                    passes.Any(static p => p.AnyTextureHasKind(DynamicTextureKind.HdrpDBuffer0, DynamicTextureKind.HdrpDBuffer3))))
                    HdrpDBufferSettings = settings;
                RequiresHdrpDepthPrepass = scene.PipelineKind == RenderPipelineKind.Hdrp &&
                    passes.Any(static p => p.Operation.Pass.State.ZTest == ShaderPreviewDepth.Equal);
                UsesScreenSpaceShadow = usesScreenSpaceShadow;
                HasAlphaTestShadowFallback = hasAlphaTestShadowFallback;
                AlphaTestShadowBaseMap = alphaTestShadowBaseMap;
                AlphaTestShadowUvST = alphaTestShadowUvST;
                AlphaTestShadowCutoff = alphaTestShadowCutoff;
                AlphaTestShadowAlphaScale = alphaTestShadowAlphaScale;
                GrabTextures = grabTextures;
                SharedFrameValues = sharedFrameValues;
                HasOwnPassValues = passes.Any(static p => p.OwnValuesTarget != null);
                OwnedConstantBuffers = ownedConstantBuffers;
                HasCameraTextures = scene.CameraTextures.Count > 0 || grabTextures.Count > 0;
                if (scene.CameraTextures.Count > 0)
                {
                    if (passes.Any(p => p.AnyTextureHasKind(DynamicTextureKind.CameraDepth))) DepthViews |= CameraDepthViews.Texture2D;
                    if (passes.Any(p => p.AnyTextureHasKind(DynamicTextureKind.CameraDepthArray))) DepthViews |= CameraDepthViews.Texture2DArray;
                }
                UsesDynamicPerDrawTextures = passes.Any(static p => p.UsesDynamicPerDrawTextures);
                UsesForwardPlusBuffers = passes.Any(static p => p.UsesForwardPlusBuffers);
                UsesProbeRotation = passes.Any(static p => p.Operation.Pass.Keywords.Contains("REFLECTION_PROBE_ROTATION", StringComparer.Ordinal));
                UsesProbeAtlas = passes.Any(static p => p.AnyTextureHasKind(DynamicTextureKind.ReflectionProbeAtlas));
            }

            public ShaderPreviewScene Scene { get; }
            public CompiledPass[] Passes { get; }
            public CompiledPass? ShadowCasterPass { get; }
            public Dictionary<string, NumericsVector4>? ShadowCasterFrameValues { get; }
            public CompiledPass? ForwardAddPass { get; }
            public CompiledPass? HdrpDepthPass { get; init; }
            public CompiledPass? HdrpDecalBufferDepthPass { get; init; }
            public CompiledPass? HdrpDecalEmissivePass { get; init; }
            public CompiledPass? HdrpDistortionPass { get; init; }
            public bool Transparent { get; }
            public bool IsLinear { get; }
            public bool IsDeferredGBuffer { get; }
            public bool IsHdrpMeshDecal { get; }
            public bool IsHdrpDecalProjector { get; }
            public bool IsHdrpDistortionOnly { get; }
            public bool UsesHdrpAmbientOcclusion { get; }
            public Scene3DHdrpFrameSettings? HdrpDBufferSettings { get; }
            public bool RequiresHdrpDepthPrepass { get; }
            public bool HasCameraTextures { get; }
            public CameraDepthViews DepthViews { get; }
            public bool UsesScreenSpaceShadow { get; }
            public bool UsesProbeAtlas { get; }
            public bool UsesProbeRotation { get; }
            public bool UsesDynamicPerDrawTextures { get; }
            public bool UsesForwardPlusBuffers { get; }
            public bool HasAlphaTestShadowFallback { get; }
            public ShaderPreviewRenderer.GpuTexture AlphaTestShadowBaseMap { get; }
            public NumericsVector4 AlphaTestShadowUvST { get; }
            public float AlphaTestShadowCutoff { get; }
            public float AlphaTestShadowAlphaScale { get; }
            public IReadOnlySet<string> GrabTextures { get; }
            public SharedFrameValuesEntry SharedFrameValues { get; }
            public Dictionary<string, NumericsVector4> FrameValues => SharedFrameValues.Values;
            public bool HasOwnPassValues { get; }
            public List<GpuBufferHandle> OwnedConstantBuffers { get; }
            public Dictionary<string, ShaderPreviewRenderer.GpuTexture> Textures { get; } = new(StringComparer.Ordinal);
            public long LastFrameValuesId;
            public long LastShadowFrameValuesId;
        }

        public SceneRenderer()
            : this(ShaderPreviewRendererFactory.Default.CreateDevice(), enableSharedPresent: false)
        {
        }

        public SceneRenderer(long? preferredAdapterLuid, bool enableSharedPresent = false)
            : this(ShaderPreviewRendererFactory.Default.CreateDevice(preferredAdapterLuid), enableSharedPresent)
        {
        }

        public SceneRenderer(IShaderPreviewDevice device)
            : this(device, enableSharedPresent: false)
        {
        }

        public SceneRenderer(IShaderPreviewDevice device, bool enableSharedPresent)
        {
            ArgumentNullException.ThrowIfNull(device);
            _device = device;
            _sharedPresentRequested = enableSharedPresent;
            _decalSortComparison = CompareDecals;
            _opaqueSortComparison = static (a, b) =>
            {
                int cmp = a.IsFallbackPbr.CompareTo(b.IsFallbackPbr);
                if (cmp != 0) return cmp;
                cmp = a.MaterialKey.CompareTo(b.MaterialKey);
                if (cmp != 0) return cmp;
                cmp = a.LightmapIndex.CompareTo(b.LightmapIndex);
                if (cmp != 0) return cmp;
                cmp = a.ReflectionProbeIndex.CompareTo(b.ReflectionProbeIndex);
                if (cmp != 0) return cmp;
                cmp = a.MeshKey.CompareTo(b.MeshKey);
                return cmp != 0 ? cmp : a.ViewDepth.CompareTo(b.ViewDepth);
            };
            _transparentSortComparison = (a, b) =>
            {
                int qa = GetDrawRenderQueue(in a);
                int qb = GetDrawRenderQueue(in b);
                int cmp = qa.CompareTo(qb);
                return cmp != 0 ? cmp : b.ViewDepth.CompareTo(a.ViewDepth);
            };
        }

        public string BackendName => _device.BackendName;

        public ShaderPreviewBackendKind BackendKind => _device.BackendKind;

        public bool SupportsSharedPresent => _sharedPresentRequested && _device.BackendKind == ShaderPreviewBackendKind.Direct3D11;

        public long DeviceAdapterLuid => _device is D3D11PreviewDevice d3d11 ? d3d11.AdapterLuid : 0L;

        public int MaterialCount => _materials.Count;

        public int MeshCount => _meshes.Count;

        public int CachedTextureCount => _sharedTextures.Count;

        public int CachedPipelineCount => _pipelines.Count;

        internal int SharedPerFrameBufferCount => _sharedPerFrameBuffers.Count;

        internal int SharedPerDrawBaseCount => _sharedPerDrawBuffers.Values.Sum(static list => list.Count);

        internal int SharedShadowLayerGroupCount => _sharedShadowLayerGroups.Count;

        internal int SharedFrameValuesCacheCount => _sharedFrameValues.Count;

        internal int TotalOwnedMaterialConstantBufferCount => _materials.Values.Sum(static m => m.OwnedConstantBuffers.Count);

        public bool HasMaterial(int key) => _materials.ContainsKey(key);

        public bool HasMesh(int key) => _meshes.ContainsKey(key);

        internal bool UsesProbeRotation(int key) => _materials.TryGetValue(key, out var mat) && mat.UsesProbeRotation;

        private int GetDrawRenderQueue(in Scene3DShaderDraw draw)
        {
            if (draw.HeightFog != null) return draw.HeightFog.RenderQueue;
            if (draw.IsFallbackPbr)
            {
                return _fallbackMaterials.TryGetValue(draw.MaterialKey, out var fb) ? fb.RenderQueue : 3000;
            }
            return _materials.TryGetValue(draw.MaterialKey, out var mat) ? mat.Scene.RenderQueue : 3000;
        }

        public void AddMaterial(int key, ShaderPreviewScene scene)
        {
            ArgumentNullException.ThrowIfNull(scene);
            ObjectDisposedException.ThrowIf(_disposed, this);

            bool isSrp = scene.UniversalPipeline || scene.PipelineKind != RenderPipelineKind.BuiltIn;
            if ((scene.CameraTextures.Count != 0 && !isSrp) || scene.ImageEffect != null || scene.StereoLayout != null
                || scene.DepthBlitSamples != 0 || scene.NoiseSettings != null
                || scene.LightingPass != BuiltInLightingPass.None)
            {
                throw new NotSupportedException("the shader needs camera or post-processing inputs");
            }

            if (scene.Geometry is not (ShaderPreviewGeometry.Sphere or ShaderPreviewGeometry.Plane
                or ShaderPreviewGeometry.Terrain or ShaderPreviewGeometry.Particles
                or ShaderPreviewGeometry.Skybox))
            {
                throw new NotSupportedException($"the shader draws {scene.Geometry} geometry");
            }

            if (!TryExtractSceneDraws(scene, out var draws, out var grabTextures, out bool isDeferredGBuffer, out string extractReason))
            {
                throw new NotSupportedException(extractReason);
            }

            bool isLinear = isSrp || scene.LinearColorSpace;
            // Terrain paints extra layers additively over a surface that already wrote depth.
            bool blendedSurface = draws.Any(static d => !d.IsTerrainLayerAddPass && HasColorBlending(d.Pass.State));
            bool transparent = !isDeferredGBuffer && (blendedSurface || (isSrp ? scene.RenderQueue > 2500 : grabTextures.Count > 0));
            var sharedFrameValues = GetOrCreateSharedFrameValues(isLinear, scene.CameraTextures, grabTextures);
            var frameValues = sharedFrameValues.Values;
            _probeFrameValuesScratch.Clear();
            PopulateLegacyFrameValuesFromNames(_probeFrameValuesScratch, sharedFrameValues.CameraAndGrabTextures, isLinear,
                ProbeTargetSize, ProbeTargetSize, ShaderPreviewCamera.Near, ShaderPreviewCamera.Far, sceneLighting: null);
            var ownedConstantBuffers = new List<GpuBufferHandle>();
            var compiledPasses = new CompiledPass[draws.Count];
            var materialTextures = new Dictionary<string, ShaderPreviewRenderer.GpuTexture>(StringComparer.Ordinal);
            bool usesScreenSpaceShadow = false;
            CompiledPass? hdrpDepthPass = null;
            CompiledPass? hdrpDecalBufferDepthPass = null;
            CompiledPass? hdrpDecalEmissivePass = null;
            CompiledPass? hdrpDistortionPass = null;
            CompiledPass? shadowCasterPass = null;
            Dictionary<string, NumericsVector4>? shadowCasterFrameValues = null;
            CompiledPass? forwardAddPass = null;
            var targetFormats = isDeferredGBuffer
                ? (scene.HdrpSettings is { LightLayers: true } ? HdrpLightLayerFormats : SceneGBufferFormats)
                : scene.IsHdrpDistortionOnly
                    ? HdrpDistortionFormats
                    : draws[0].Pass.LightMode.Equals("DBufferMesh", StringComparison.OrdinalIgnoreCase)
                      || draws[0].Pass.LightMode.Equals("DBufferProjector", StringComparison.OrdinalIgnoreCase)
                        ? (scene.HdrpSettings is { DecalBufferCount: 3 or 4 } hdrp
                            ? DecalFormats(hdrp)
                            : draws[0].Pass.State.ColorTargetBlends?.Count == 3 ? Decal3 : Decal4)
                        : null;

            try
            {
                using (_device.EnterContextScope())
                {
                    for (int drawIndex = 0; drawIndex < draws.Count; drawIndex++)
                        compiledPasses[drawIndex] = CompileCameraPass(draws[drawIndex], depthOnly: false);
                    if (scene.IsHdrpDistortionOnly)
                    {
                        hdrpDistortionPass = compiledPasses[0];
                    }
                    else if (scene.HdrpDistortionDraw is { } distortionDraw)
                    {
                        try
                        {
                            hdrpDistortionPass = CompileCameraPass(distortionDraw, depthOnly: false, targetFormatsOverride: HdrpDistortionFormats);
                        }
                        catch (Exception ex) when (ex is InvalidDataException or NotSupportedException or InvalidOperationException)
                        {
                            hdrpDistortionPass = null;
                        }
                    }
                    if (scene.HdrpDepthDraw is { } depthDraw)
                        hdrpDepthPass = CompileCameraPass(depthDraw, depthOnly: true);
                    if (scene.HdrpDecalBufferDepthDraw is { } decalDepthDraw)
                    {
                        try
                        {
                            hdrpDecalBufferDepthPass = CompileCameraPass(decalDepthDraw, depthOnly: false, targetFormatsOverride: HdrpDecalPrepassFormats, forceColorWriteMask: true);
                        }
                        catch (Exception ex) when (ex is InvalidDataException or NotSupportedException or InvalidOperationException)
                        {
                            hdrpDecalBufferDepthPass = null;
                        }
                    }
                    if (scene.HdrpDecalEmissiveDraw is { } decalEmissiveDraw)
                    {
                        try
                        {
                            hdrpDecalEmissivePass = CompileCameraPass(decalEmissiveDraw, depthOnly: false, targetFormatsOverride: null);
                        }
                        catch (Exception ex) when (ex is InvalidDataException or NotSupportedException or InvalidOperationException)
                        {
                            hdrpDecalEmissivePass = null;
                        }
                    }

                    CompiledPass CompileCameraPass(ShaderPreviewDraw draw, bool depthOnly, PreviewTextureFormat[]? targetFormatsOverride = null, bool forceColorWriteMask = false)
                    {
                        if ((!isDeferredGBuffer && draw.Output != null) || draw.Inputs?.Count > 0 || draw.ComputeBuffers?.Count > 0 || draw.Geometry != null
                            || draw.Viewport != null || draw.ProceduralVertexCount != 0 || draw.Billboard != null
                            || draw.PointPass != ShaderPreviewPointPass.None || draw.SkyboxSide >= 0)
                        {
                            throw new NotSupportedException($"pass '{draw.Pass.PassName}' needs a special preview setup");
                        }

                        if (HasUnsupportedScenePassVariant(draw.Pass, out string variantReason))
                        {
                            throw new NotSupportedException(variantReason);
                        }

                        if (!isSrp && draw.Pass.Keywords.Contains("SHADOWS_SCREEN", StringComparer.Ordinal))
                        {
                            usesScreenSpaceShadow = true;
                        }
                        else if (isSrp && draw.Pass.Keywords.Contains("_MAIN_LIGHT_SHADOWS_SCREEN", StringComparer.Ordinal))
                        {
                            usesScreenSpaceShadow = true;
                        }

                        bool isForwardBase = draw.Pass.LightMode.Equals("ForwardBase", StringComparison.OrdinalIgnoreCase);
                        var effectiveFormats = targetFormatsOverride != null || forceColorWriteMask ? targetFormatsOverride : targetFormats;
                        if (forceColorWriteMask && draw.Pass.State.ColorMask == 0)
                        {
                            draw = draw with { Pass = draw.Pass with { State = draw.Pass.State with { ColorMask = 15, Blend = false } } };
                        }
                        var gpu = depthOnly ? GetDepthPassMeta(draw.Pass) : GetPass(draw.Pass, effectiveFormats);
                        Dictionary<string, NumericsVector4>? ownValuesTarget = null;
                        IReadOnlyDictionary<string, NumericsVector4> effectiveFrameValues = frameValues;
                        IReadOnlyDictionary<string, NumericsVector4> effectiveProbeValues = _probeFrameValuesScratch;
                        if (draw.Values is { Count: > 0 } ownValues)
                        {
                            ownValuesTarget = new Dictionary<string, NumericsVector4>(_probeFrameValuesScratch, StringComparer.Ordinal);
                            foreach (var (vName, vVal) in ownValues)
                            {
                                ownValuesTarget[vName] = vVal;
                            }
                            effectiveFrameValues = ownValuesTarget;
                            effectiveProbeValues = ownValuesTarget;
                        }

                        var frameDraw = draw with { Values = effectiveFrameValues };
                        var probeDraw = draw with { Values = effectiveProbeValues, Matrices = IdentityObjectMatrices };

                        var compiledVertex = CompileStage(
                            scene,
                            draw,
                            probeDraw,
                            draw.Pass.Vertex,
                            gpu.UnusedVertexParameter,
                            gpu.VertexStructuredDecls,
                            isSrp,
                            materialTextures,
                            ownedConstantBuffers,
                            isForwardBase,
                            grabTextures: grabTextures,
                            stageKind: ShaderPreviewProgramKind.Vertex,
                            passDomain: PerFramePassDomain.MainCamera,
                            isLinear: isLinear);
                        var compiledFragment = CompileStage(
                            scene,
                            draw,
                            probeDraw,
                            draw.Pass.Fragment,
                            unusedVertexParameter: null,
                            gpu.FragmentStructuredDecls,
                            isSrp,
                            materialTextures,
                            ownedConstantBuffers,
                            isForwardBase,
                            grabTextures: grabTextures,
                            stageKind: ShaderPreviewProgramKind.Pixel,
                            passDomain: PerFramePassDomain.MainCamera,
                            isLinear: isLinear);
                        var compiledGeometry = draw.Pass.Geometry != null
                            ? CompileStage(scene, draw, probeDraw, draw.Pass.Geometry, null, gpu.GeometryStructuredDecls, isSrp, materialTextures, ownedConstantBuffers, isForwardBase, grabTextures: grabTextures, stageKind: ShaderPreviewProgramKind.Geometry, passDomain: PerFramePassDomain.MainCamera, isLinear: isLinear)
                            : null;
                        var compiledHull = draw.Pass.Hull != null
                            ? CompileStage(scene, draw, probeDraw, draw.Pass.Hull, null, gpu.HullStructuredDecls, isSrp, materialTextures, ownedConstantBuffers, isForwardBase, grabTextures: grabTextures, stageKind: ShaderPreviewProgramKind.Hull, passDomain: PerFramePassDomain.MainCamera, isLinear: isLinear)
                            : null;
                        var compiledDomain = draw.Pass.Domain != null
                            ? CompileStage(scene, draw, probeDraw, draw.Pass.Domain, null, gpu.DomainStructuredDecls, isSrp, materialTextures, ownedConstantBuffers, isForwardBase, grabTextures: grabTextures, stageKind: ShaderPreviewProgramKind.Domain, passDomain: PerFramePassDomain.MainCamera, isLinear: isLinear)
                            : null;

                        return new CompiledPass(
                            draw,
                            frameDraw,
                            ownValuesTarget,
                            gpu,
                            compiledVertex,
                            compiledFragment,
                            compiledGeometry,
                            compiledHull,
                            compiledDomain);
                    }

                    // Optional real ShadowCasterDraw pass compilation (best-effort; falls back to built-in ShadowCaster if unsupported).
                    if (scene.ShadowCasterDraw is { } rawShadowDraw
                        && !HasUnsupportedScenePassVariant(rawShadowDraw.Pass, out _))
                    {
                        var shadowCbs = new List<GpuBufferHandle>();
                        try
                        {
                            _probeFrameValuesScratch.Clear();
                            PopulateLegacyFrameValuesFromNames(_probeFrameValuesScratch, Array.Empty<string>(), isLinear, ShadowMapSize, ShadowMapSize, 0.5f, 1000f, sceneLighting: null);
                            var scFrameValues = scene.PipelineKind == RenderPipelineKind.Hdrp
                                ? _sharedHdrpShadowCasterFrameValues
                                : _sharedShadowCasterFrameValues;
                            var shadowFrameDraw = rawShadowDraw with { Values = scFrameValues };
                            var shadowProbeDraw = rawShadowDraw with { Values = _probeFrameValuesScratch, Matrices = IdentityObjectMatrices };
                            var shadowGpu = GetDepthPassMeta(rawShadowDraw.Pass);
                            var sv = CompileStage(scene, rawShadowDraw, shadowProbeDraw, rawShadowDraw.Pass.Vertex,
                                shadowGpu.UnusedVertexParameter, shadowGpu.VertexStructuredDecls, isSrp, materialTextures, shadowCbs, isForwardBase: false,
                                stageKind: ShaderPreviewProgramKind.Vertex, passDomain: PerFramePassDomain.ShadowCaster, isLinear: isLinear);
                            var sf = CompileStage(scene, rawShadowDraw, shadowProbeDraw, rawShadowDraw.Pass.Fragment,
                                null, shadowGpu.FragmentStructuredDecls, isSrp, materialTextures, shadowCbs, isForwardBase: false,
                                stageKind: ShaderPreviewProgramKind.Pixel, passDomain: PerFramePassDomain.ShadowCaster, isLinear: isLinear);
                            var sg = rawShadowDraw.Pass.Geometry != null
                                ? CompileStage(scene, rawShadowDraw, shadowProbeDraw, rawShadowDraw.Pass.Geometry, null, shadowGpu.GeometryStructuredDecls, isSrp, materialTextures, shadowCbs, isForwardBase: false,
                                    stageKind: ShaderPreviewProgramKind.Geometry, passDomain: PerFramePassDomain.ShadowCaster, isLinear: isLinear)
                                : null;
                            var sh = rawShadowDraw.Pass.Hull != null
                                ? CompileStage(scene, rawShadowDraw, shadowProbeDraw, rawShadowDraw.Pass.Hull, null, shadowGpu.HullStructuredDecls, isSrp, materialTextures, shadowCbs, isForwardBase: false,
                                    stageKind: ShaderPreviewProgramKind.Hull, passDomain: PerFramePassDomain.ShadowCaster, isLinear: isLinear)
                                : null;
                            var sd = rawShadowDraw.Pass.Domain != null
                                ? CompileStage(scene, rawShadowDraw, shadowProbeDraw, rawShadowDraw.Pass.Domain, null, shadowGpu.DomainStructuredDecls, isSrp, materialTextures, shadowCbs, isForwardBase: false,
                                    stageKind: ShaderPreviewProgramKind.Domain, passDomain: PerFramePassDomain.ShadowCaster, isLinear: isLinear)
                                : null;
                            shadowCasterPass = new CompiledPass(rawShadowDraw, shadowFrameDraw, null, shadowGpu, sv, sf, sg, sh, sd);
                            shadowCasterFrameValues = scFrameValues;
                            ownedConstantBuffers.AddRange(shadowCbs);
                        }
                        catch (Exception ex) when (ex is InvalidDataException or NotSupportedException or InvalidOperationException)
                        {
                            foreach (var cb in shadowCbs) ReleaseBuffer(cb);
                            shadowCasterPass = null;
                            shadowCasterFrameValues = null;
                        }
                    }

                    // Optional Built-in ForwardAddDraw pass compilation (best-effort for up to 4 nearest punctual lights).
                    if (!isSrp && scene.ForwardAddDraw is { } rawAddDraw
                        && !HasUnsupportedScenePassVariant(rawAddDraw.Pass, out _))
                    {
                        var addCbs = new List<GpuBufferHandle>();
                        try
                        {
                            _probeFrameValuesScratch.Clear();
                            PopulateLegacyFrameValuesFromNames(_probeFrameValuesScratch, sharedFrameValues.CameraAndGrabTextures, isLinear,
                                ProbeTargetSize, ProbeTargetSize, ShaderPreviewCamera.Near, ShaderPreviewCamera.Far, sceneLighting: null);
                            var addFrameDraw = rawAddDraw with { Values = frameValues };
                            var addProbeDraw = rawAddDraw with { Values = _probeFrameValuesScratch, Matrices = IdentityObjectMatrices };
                            var addGpu = GetPass(rawAddDraw.Pass);
                            var av = CompileStage(scene, rawAddDraw, addProbeDraw, rawAddDraw.Pass.Vertex,
                                addGpu.UnusedVertexParameter, addGpu.VertexStructuredDecls, isSrp: false, materialTextures, addCbs, isForwardBase: false, isForwardAdd: true, grabTextures: grabTextures,
                                stageKind: ShaderPreviewProgramKind.Vertex, passDomain: PerFramePassDomain.MainCamera, isLinear: isLinear);
                            var af = CompileStage(scene, rawAddDraw, addProbeDraw, rawAddDraw.Pass.Fragment,
                                null, addGpu.FragmentStructuredDecls, isSrp: false, materialTextures, addCbs, isForwardBase: false, isForwardAdd: true, grabTextures: grabTextures,
                                stageKind: ShaderPreviewProgramKind.Pixel, passDomain: PerFramePassDomain.MainCamera, isLinear: isLinear);
                            var ag = rawAddDraw.Pass.Geometry != null
                                ? CompileStage(scene, rawAddDraw, addProbeDraw, rawAddDraw.Pass.Geometry, null, addGpu.GeometryStructuredDecls, isSrp: false, materialTextures, addCbs, isForwardBase: false, isForwardAdd: true, grabTextures: grabTextures,
                                    stageKind: ShaderPreviewProgramKind.Geometry, passDomain: PerFramePassDomain.MainCamera, isLinear: isLinear)
                                : null;
                            var ah = rawAddDraw.Pass.Hull != null
                                ? CompileStage(scene, rawAddDraw, addProbeDraw, rawAddDraw.Pass.Hull, null, addGpu.HullStructuredDecls, isSrp: false, materialTextures, addCbs, isForwardBase: false, isForwardAdd: true, grabTextures: grabTextures,
                                    stageKind: ShaderPreviewProgramKind.Hull, passDomain: PerFramePassDomain.MainCamera, isLinear: isLinear)
                                : null;
                            var ad = rawAddDraw.Pass.Domain != null
                                ? CompileStage(scene, rawAddDraw, addProbeDraw, rawAddDraw.Pass.Domain, null, addGpu.DomainStructuredDecls, isSrp: false, materialTextures, addCbs, isForwardBase: false, isForwardAdd: true, grabTextures: grabTextures,
                                    stageKind: ShaderPreviewProgramKind.Domain, passDomain: PerFramePassDomain.MainCamera, isLinear: isLinear)
                                : null;
                            forwardAddPass = new CompiledPass(rawAddDraw, addFrameDraw, null, addGpu, av, af, ag, ah, ad);
                            ownedConstantBuffers.AddRange(addCbs);
                        }
                        catch (Exception ex) when (ex is InvalidDataException or NotSupportedException or InvalidOperationException)
                        {
                            foreach (var cb in addCbs) ReleaseBuffer(cb);
                            forwardAddPass = null;
                        }
                    }

                    if (_materials.TryGetValue(key, out var previousMaterial))
                    {
                        foreach (var oldCb in previousMaterial.OwnedConstantBuffers)
                        {
                            ReleaseBuffer(oldCb);
                        }
                    }
                }
            }
            catch
            {
                using (_device.EnterContextScope())
                {
                    foreach (var cb in ownedConstantBuffers)
                    {
                        ReleaseBuffer(cb);
                    }
                }
                throw;
            }

            // Detect cutout fallback metadata for built-in shadow caster if ShadowCasterPass is unavailable.
            bool hasAlphaTest = draws.Any(static d =>
                d.Pass.Keywords.Contains("_ALPHATEST_ON", StringComparer.Ordinal));
            ShaderPreviewRenderer.GpuTexture alphaTestTex = default;
            var alphaTestUvSt = new NumericsVector4(1f, 1f, 0f, 0f);
            float alphaTestCutoff = 0.5f;
            float alphaTestAlphaScale = 1f;
            if (hasAlphaTest)
            {
                if (materialTextures.TryGetValue("_BaseMap", out var baseMapTex))
                {
                    alphaTestTex = baseMapTex;
                    if (scene.Values.TryGetValue("_BaseMap_ST", out var st)) alphaTestUvSt = st;
                }
                else if (materialTextures.TryGetValue("_MainTex", out var mainTex))
                {
                    alphaTestTex = mainTex;
                    if (scene.Values.TryGetValue("_MainTex_ST", out var st)) alphaTestUvSt = st;
                }
                if (scene.Values.TryGetValue("_Cutoff", out var cut)) alphaTestCutoff = Math.Clamp(cut.X, 0f, 1f);
                if (scene.Values.TryGetValue("_BaseColor", out var bc) && bc.W > 0f) alphaTestAlphaScale = bc.W;
                else if (scene.Values.TryGetValue("_Color", out var c) && c.W > 0f) alphaTestAlphaScale = c.W;
            }

            var material = new SceneMaterial(
                scene,
                compiledPasses,
                shadowCasterPass,
                shadowCasterFrameValues,
                forwardAddPass,
                transparent,
                isLinear,
                isDeferredGBuffer,
                usesScreenSpaceShadow,
                hasAlphaTest,
                alphaTestTex,
                alphaTestUvSt,
                alphaTestCutoff,
                alphaTestAlphaScale,
                grabTextures,
                sharedFrameValues,
                ownedConstantBuffers)
            {
                HdrpDepthPass = hdrpDepthPass,
                HdrpDecalBufferDepthPass = hdrpDecalBufferDepthPass,
                HdrpDecalEmissivePass = hdrpDecalEmissivePass,
                HdrpDistortionPass = hdrpDistortionPass
            };
            foreach (var kv in materialTextures)
            {
                material.Textures.Add(kv.Key, kv.Value);
            }

            _materials[key] = material;
            _linearMaterials |= isLinear;
        }

        public void RemoveMaterial(int key)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_materials.Remove(key, out var previous))
            {
                using (_device.EnterContextScope())
                {
                    foreach (var cb in previous.OwnedConstantBuffers)
                    {
                        ReleaseBuffer(cb);
                    }
                }
            }
        }

        public void AddMesh(int key, float[] interleavedRightHanded, int[] indicesRightHanded)
        {
            ArgumentNullException.ThrowIfNull(interleavedRightHanded);
            ArgumentNullException.ThrowIfNull(indicesRightHanded);
            ObjectDisposedException.ThrowIf(_disposed, this);

            int vertexCount = interleavedRightHanded.Length / 8;
            var vertices = new ShaderPreviewRenderer.Vertex[vertexCount];
            for (int v = 0; v < vertexCount; v++)
            {
                int o = v * 8;
                vertices[v] = new ShaderPreviewRenderer.Vertex(
                    new NumericsVector4(-interleavedRightHanded[o], interleavedRightHanded[o + 1], interleavedRightHanded[o + 2], 1f),
                    new NumericsVector4(-interleavedRightHanded[o + 3], interleavedRightHanded[o + 4], interleavedRightHanded[o + 5], 0f),
                    new NumericsVector4(1f, 0f, 0f, 1f),
                    NumericsVector4.One,
                    new NumericsVector4(interleavedRightHanded[o + 6], interleavedRightHanded[o + 7], 0f, 0f),
                    BlendWeights: NumericsVector4.UnitX);
            }

            var indices = ConvertSceneIndices(indicesRightHanded);
            SynthesizeUvSpaceTangents(vertices, indices);
            AddMesh(key, vertices, indices);
        }

        public void AddMesh(int key, ShaderPreviewRenderer.Vertex[] vertices, uint[] indices)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (vertices.Length == 0 || indices.Length < 3)
            {
                throw new InvalidDataException("The scene mesh has no triangles.");
            }

            var min = new NumericsVector3(float.PositiveInfinity);
            var max = new NumericsVector3(float.NegativeInfinity);
            for (int i = 0; i < vertices.Length; i++)
            {
                var p = vertices[i].Position;
                if (float.IsFinite(p.X) && float.IsFinite(p.Y) && float.IsFinite(p.Z))
                {
                    var v = new NumericsVector3(p.X, p.Y, p.Z);
                    min = NumericsVector3.Min(min, v);
                    max = NumericsVector3.Max(max, v);
                }
            }
            if (!float.IsFinite(min.X) || !float.IsFinite(max.X))
            {
                min = new NumericsVector3(-0.5f);
                max = new NumericsVector3(0.5f);
            }

            using (_device.EnterContextScope())
            {
                if (_meshes.TryGetValue(key, out var previous))
                {
                    ReleaseBuffer(previous.Vertices);
                    ReleaseBuffer(previous.Indices);
                }

                _meshes[key] = new SceneMesh(
                    _device.CreateBuffer<ShaderPreviewRenderer.Vertex>(vertices, PreviewBufferKind.Vertex),
                    _device.CreateBuffer<uint>(indices, PreviewBufferKind.Index),
                    indices.Length,
                    min,
                    max);
            }
        }

        public void RemoveMesh(int key)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_meshes.Remove(key, out var previous))
            {
                using (_device.EnterContextScope())
                {
                    ReleaseBuffer(previous.Vertices);
                    ReleaseBuffer(previous.Indices);
                }
            }
        }

        public Scene3DShaderFrame Render(
            IReadOnlyList<Scene3DShaderDraw> draws,
            NumericsMatrix4x4 view,
            NumericsMatrix4x4 projection,
            NumericsVector3 eye,
            int width,
            int height,
            float time,
            CancellationToken token,
            Scene3DEffectiveLighting? sceneLighting = null,
            float? cameraNear = null,
            float? cameraFar = null) =>
            RenderCore(draws, view, projection, eye, width, height, time, token, sceneLighting, cameraNear, cameraFar,
                Scene3DShaderRenderOptions.LegacyDefault);

        public Scene3DShaderFrame Render(
            IReadOnlyList<Scene3DShaderDraw> draws,
            NumericsMatrix4x4 view,
            NumericsMatrix4x4 projection,
            NumericsVector3 eye,
            int width,
            int height,
            float time,
            CancellationToken token,
            Scene3DShaderRenderOptions options,
            Scene3DEffectiveLighting? sceneLighting = null,
            float? cameraNear = null,
            float? cameraFar = null) =>
            RenderCore(draws, view, projection, eye, width, height, time, token, sceneLighting, cameraNear, cameraFar, options);

        private Scene3DShaderFrame RenderCore(
            IReadOnlyList<Scene3DShaderDraw> draws,
            NumericsMatrix4x4 view,
            NumericsMatrix4x4 projection,
            NumericsVector3 eye,
            int width,
            int height,
            float time,
            CancellationToken token,
            Scene3DEffectiveLighting? sceneLighting,
            float? cameraNear,
            float? cameraFar,
            Scene3DShaderRenderOptions options)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            token.ThrowIfCancellationRequested();

            if (!options.UnifiedMode)
            {
                return RenderLegacyOverlay(draws, view, projection, eye, width, height, time, token, sceneLighting, cameraNear, cameraFar, options);
            }

            return RenderUnifiedScene(draws, view, projection, eye, width, height, time, token, sceneLighting, cameraNear, cameraFar, options);
        }

        private float ComputeFrameDeltaTime(float time)
        {
            if (!_hasLastFrameTime || !float.IsFinite(time))
            {
                _hasLastFrameTime = float.IsFinite(time);
                _lastFrameTime = float.IsFinite(time) ? time : 0f;
                return 1f / 60f;
            }

            float dt = time - _lastFrameTime;
            _lastFrameTime = time;
            return float.IsFinite(dt) && dt > 0f
                ? Math.Clamp(dt, 1e-4f, 0.25f)
                : 1f / 60f;
        }

        private void PopulateSceneFrameContext(
            SceneFrameContext ctx,
            long frameId,
            NumericsMatrix4x4 view,
            NumericsMatrix4x4 renderProjection,
            NumericsVector3 eye,
            int width,
            int height,
            float near,
            float far,
            float time,
            float deltaTime,
            Scene3DEffectiveLighting? sceneLighting,
            Scene3DShaderRenderOptions options,
            bool anyForwardPlusMaterial,
            bool anyHdrpMaterial,
            bool needsProbeAtlas,
            CancellationToken token)
        {
            ctx.FrameId = frameId;
            ctx.Width = width;
            ctx.Height = height;
            ctx.Near = near;
            ctx.Far = far;
            ctx.Time = time;
            ctx.DeltaTime = deltaTime;
            ctx.View = view;
            ctx.RenderProjection = renderProjection;
            ctx.ViewProj = view * renderProjection;
            ctx.InvViewProj = NumericsMatrix4x4.Invert(ctx.ViewProj, out var invVp) ? invVp : NumericsMatrix4x4.Identity;
            ctx.Eye = eye;
            ctx.SceneLighting = sceneLighting;
            ctx.HeightFog = options.EnableFog ? (sceneLighting?.Environment?.HeightFog?.SelectVolume(eye) ?? default) : default;
            ctx.Options = options;
            ctx.ShadowActive = false;
            ctx.ScreenSpaceShadowReady = false;
            ctx.ReflectionAtlas = null;

            // Main directional light resolution (RH -> Unity LH -X)
            var fallbackLightDirLH = NumericsVector3.Normalize(new NumericsVector3(-0.45f, 0.78f, 0.42f));
            if (sceneLighting?.MainLightInfo is { IsEnabled: true } mainInfo)
            {
                var forwardLH = UrpRenderPipelineProvider.ConvertDirectionRhToLh(mainInfo.EffectiveDirectionRH, -fallbackLightDirLH);
                ctx.MainLightDirLH = -forwardLH;
                if (mainInfo.IsRealtimeContributor)
                {
                    float intensity = float.IsFinite(mainInfo.Intensity) ? Math.Clamp(mainInfo.Intensity, 0f, 16f) : 1f;
                    var srgbRgb = mainInfo.EffectiveColorRgb;
                    var linRgb = SrgbVectorToLinear(srgbRgb);
                    ctx.MainLightColorLinear = SanitizeColor(linRgb * intensity, maxChannel: 16f);
                    ctx.MainLightColorGamma = SanitizeColor(srgbRgb * intensity, maxChannel: 16f);
                    ctx.MainLightShadowStrength = mainInfo.ShadowType != 0
                        ? Math.Clamp(float.IsFinite(mainInfo.ShadowStrength) ? mainInfo.ShadowStrength : 1f, 0f, 1f)
                        : 0f;
                    ctx.MainLightSoftShadows = mainInfo.ShadowType >= 2;
                    ctx.MainLightShadowBias = float.IsFinite(mainInfo.ShadowBias) ? mainInfo.ShadowBias : 0.05f;
                    ctx.MainLightShadowNormalBias = float.IsFinite(mainInfo.ShadowNormalBias) ? mainInfo.ShadowNormalBias : 0.4f;
                }
                else
                {
                    // Baked-only or zero-intensity main light contributes zero realtime direct illumination and casts no realtime shadow.
                    ctx.MainLightColorLinear = NumericsVector3.Zero;
                    ctx.MainLightColorGamma = NumericsVector3.Zero;
                    ctx.MainLightShadowStrength = 0f;
                    ctx.MainLightSoftShadows = false;
                    ctx.MainLightShadowBias = 0.05f;
                    ctx.MainLightShadowNormalBias = 0.4f;
                }
            }
            else if (sceneLighting != null)
            {
                ctx.MainLightDirLH = NormalizeDirectionOrDefault(
                    new NumericsVector3(-sceneLighting.KeyLightDirection.X, sceneLighting.KeyLightDirection.Y, sceneLighting.KeyLightDirection.Z),
                    fallbackLightDirLH);
                float keyScale = sceneLighting.UsingSceneLights ? 1f : 0.55f;
                ctx.MainLightColorLinear = SanitizeColor(sceneLighting.KeyLightColor * keyScale, maxChannel: 16f);
                ctx.MainLightColorGamma = ToSrgbVector(SanitizeColor(ctx.MainLightColorLinear, maxChannel: 1f));
                ctx.MainLightShadowStrength = ctx.MainLightColorLinear.LengthSquared() > 1e-6f ? 0.85f : 0f;
                ctx.MainLightSoftShadows = true;
                ctx.MainLightShadowBias = 0.05f;
                ctx.MainLightShadowNormalBias = 0.4f;
            }
            else
            {
                ctx.MainLightDirLH = fallbackLightDirLH;
                ctx.MainLightColorLinear = new NumericsVector3(1.1f, 1.06f, 0.98f);
                ctx.MainLightColorGamma = new NumericsVector3(1f, 0.98f, 0.95f);
                ctx.MainLightShadowStrength = 0.85f;
                ctx.MainLightSoftShadows = true;
                ctx.MainLightShadowBias = 0.05f;
                ctx.MainLightShadowNormalBias = 0.4f;
            }

            if (needsProbeAtlas && options.UnifiedMode)
            {
                ctx.ReflectionAtlas = GetProbeAtlas(token);
            }

            // Pack additional lights (URP Forward + Forward+ with reflection probe cluster count), cached across unchanged frames
            var additionalLights = sceneLighting?.AdditionalLights;
            int probeCount = ctx.ReflectionAtlas?.Position.Length ?? 0;
            ctx.PackedAdditionalLinear = sceneLighting?.Environment?.ActiveRenderPipeline == PlayerRenderPipelineSettings.HighDefinition
                ? SceneFrameContext.EmptyUrpLights : GetOrPackAdditionalLights(additionalLights, probeCount);
            ctx.HasDynamicAdditionalLights = ctx.PackedAdditionalLinear.Count > 0;

            if (anyForwardPlusMaterial && (options.UnifiedMode || ctx.HasDynamicAdditionalLights))
            {
                UploadForwardPlusStructuredBuffers(ctx.PackedAdditionalLinear);
            }

            bool isHdrp = anyHdrpMaterial || sceneLighting?.Environment?.ActiveRenderPipeline == PlayerRenderPipelineSettings.HighDefinition;
            ctx.IsHdrpScene = isHdrp;
            ctx.HdrpDirectionalShadowActive = false;
            ctx.HdrpPunctualShadowActive = false;
            ctx.HdrpCascadeShadowCount = 0;
            ctx.HdrpDirectionalShadowIndex = -1;
            ctx.HdrpCascadeShadowAtlasSize = NumericsVector4.One;
            ctx.HdrpShadowAtlasSize = NumericsVector4.One;
            ctx.HdrpDirectionalShadowTintLinear = default;
            ctx.HdrpDirectionalShadowDimmer = 0f;
            ctx.HdrpDirectionalShadowPenumbraTint = 0f;
            ctx.HdrpDecalPrepassActive = false;
            ctx.HdrpSsaoReady = false;
            ctx.HdrpAutoExposureActive = false;
            ctx.HdrpAutoExposureSnapImmediate = false;
            ctx.HdrpAutoExposureDeltaTime = 0f;
            ctx.HdrpAutoExposureStateTex = default;
            ctx.HdrpBloomTexture = default;
            if (isHdrp)
            {
                if (!options.UnifiedMode)
                {
                    PrepareHdrpDirectionalLights(ctx);
                }
            }
            else
            {
                ctx.HdrpDirectionalLightCount = 0;
                ctx.HasHdrpVolumeState = false;
                ctx.HdrpExposureMultiplier = 1f;
                ctx.HdrpInverseExposureMultiplier = 1f;
                ctx.HasHdrpSky = false;
                ctx.HdrpDeferredIblCube = default;
                ctx.HdrpDeferredIblIntensity = 0f;
            }

            // Resolve Fog, L2 SH, Environment Reflection, and bake Skybox Cubemap IBL if needed.
            ResolveFrameEnvironmentAndBakeIbl(ctx, token);
        }

        private PackedUrpAdditionalLights GetOrPackAdditionalLights(
            IReadOnlyList<Scene3DLightInfo>? additionalLights,
            int reflectionProbeCount)
        {
            int count = additionalLights?.Count ?? 0;
            if (_cachedPackedAdditionalLinear != null
                && _cachedAdditionalLightsProbeCount == reflectionProbeCount
                && AdditionalLightsEqual(_cachedAdditionalLightsSource, additionalLights, count))
            {
                return _cachedPackedAdditionalLinear;
            }

            var packed = UrpRenderPipelineProvider.PackAdditionalLights(
                additionalLights,
                linearColorSpace: true,
                reflectionProbeCount: reflectionProbeCount);

            if (count == 0)
            {
                _cachedAdditionalLightsSource = Array.Empty<Scene3DLightInfo>();
            }
            else
            {
                var snapshot = new Scene3DLightInfo[count];
                for (int i = 0; i < count; i++)
                {
                    snapshot[i] = additionalLights![i];
                }
                _cachedAdditionalLightsSource = snapshot;
            }
            _cachedAdditionalLightsProbeCount = reflectionProbeCount;
            _cachedPackedAdditionalLinear = packed;
            _packedAdditionalGeneration++;
            _perObjectLightIndicesCache.Clear();
            return packed;
        }

        private static bool AdditionalLightsEqual(Scene3DLightInfo[]? cached, IReadOnlyList<Scene3DLightInfo>? current, int currentCount)
        {
            if (cached?.Length != currentCount) return false;
            for (int i = 0; i < currentCount; i++)
            {
                if (!Equals(cached[i], current![i])) return false;
            }
            return true;
        }

        private void UploadForwardPlusStructuredBuffers(PackedUrpAdditionalLights packed)
        {
            UploadOrResizeMutableStructuredBuffer(
                ref _dynamicForwardPlusZBinSb,
                ref _dynamicForwardPlusZBinSbByteLen,
                packed.ZBinBufferBytes,
                stride: 16);
            UploadOrResizeMutableStructuredBuffer(
                ref _dynamicForwardPlusTileSb,
                ref _dynamicForwardPlusTileSbByteLen,
                packed.TileBufferBytes,
                stride: 16);
        }

        private GpuBufferHandle GetOrUpdateDynamicAdditionalLightsBuffer(SceneFrameContext frameCtx, int declaredStride)
        {
            int stride = declaredStride >= UrpRenderPipelineProvider.AdditionalLightBufferStride
                ? declaredStride
                : UrpRenderPipelineProvider.AdditionalLightBufferStride;
            if (!_dynamicAdditionalLightsByStride.TryGetValue(stride, out var entry))
            {
                entry = new DynamicAdditionalLightsBufferEntry();
                _dynamicAdditionalLightsByStride.Add(stride, entry);
            }

            if (entry.LastUpdatedFrameId != frameCtx.FrameId || !entry.Handle.IsValid)
            {
                byte[] data = frameCtx.PackedAdditionalLinear.GetStructuredBufferBytesForStride(stride);
                UploadOrResizeMutableStructuredBuffer(ref entry.Handle, ref entry.ByteLen, data, stride);
                entry.LastUpdatedFrameId = frameCtx.FrameId;
            }

            return entry.Handle;
        }

        private void UploadOrResizeMutableStructuredBuffer(ref GpuBufferHandle handle, ref int currentByteLen, ReadOnlySpan<byte> data, int stride)
        {
            int safeStride = Math.Max(4, stride);
            int targetLen = Math.Max(safeStride, ((data.Length + safeStride - 1) / safeStride) * safeStride);
            if (!handle.IsValid || currentByteLen < targetLen)
            {
                long grown = currentByteLen > 0 ? Math.Max((long)targetLen, (long)currentByteLen * 2L) : targetLen;
                int capacityLen = checked((int)(((grown + safeStride - 1) / safeStride) * safeStride));
                ReadOnlySpan<byte> initial = data;
                if (capacityLen != data.Length)
                {
                    var padded = new byte[capacityLen];
                    data.CopyTo(padded);
                    initial = padded;
                }
                var replacement = _device.CreateBuffer(initial, PreviewBufferKind.StructuredShaderResource, mutable: true, structureStride: safeStride);
                ReleaseBuffer(handle);
                handle = replacement;
                currentByteLen = capacityLen;
                return;
            }
            if (targetLen != data.Length)
            {
                var padded = new byte[targetLen];
                data.CopyTo(padded);
                data = padded;
            }
            _device.UpdateBuffer(handle, data);
        }

        private Scene3DShaderFrame RenderUnifiedScene(
            IReadOnlyList<Scene3DShaderDraw> draws,
            NumericsMatrix4x4 view,
            NumericsMatrix4x4 projection,
            NumericsVector3 eye,
            int width,
            int height,
            float time,
            CancellationToken token,
            Scene3DEffectiveLighting? sceneLighting,
            float? cameraNear,
            float? cameraFar,
            Scene3DShaderRenderOptions options)
        {
            using (_device.EnterContextScope())
            {
                width = Math.Clamp(width, 1, ShaderPreviewService.MaxDrawTargetSize * 2);
                height = Math.Clamp(height, 1, ShaderPreviewService.MaxDrawTargetSize * 2);
                EnsureTargets(width, height, unifiedMode: true);
                long frameId = ++_frameId;

                var (near, far) = ResolveProjectionNearFar(in projection, cameraNear, cameraFar);
                var renderProjection = ConvertProjectionToReversedZ(projection, near, far);

                _visibleScratch.Clear();
                _shadowCastersScratch.Clear();
                _hdrpShadowCastersScratch.Clear();
                _opaqueLinearScratch.Clear();
                _opaqueDeferredScratch.Clear();
                _hdrpDeferredScratch.Clear();
                _hdrpDecals.Clear();
                _hdrpDistortionScratch.Clear();
                _hdrpDecalSettings = null;
                _hasHdrpDepthEqual = false;
                _opaqueGammaScratch.Clear();
                _transparentScratch.Clear();

                bool anyOpaqueSamplesCamera = false;
                bool anyTransparentSamplesCamera = false;
                bool anyBuiltInScreenSpaceShadow = false;
                bool anyHdrpForwardAo = false;
                var depthViews = CameraDepthViews.None;
                bool anyForwardPlusMaterial = false;
                bool anyHdrpMaterial = false;
                bool needsProbeAtlas = false;
                bool anyFallbackDraw = false;

                for (int i = 0; i < draws.Count; i++)
                {
                    var d = draws[i];
                    if (!_meshes.ContainsKey(d.MeshKey))
                    {
                        continue;
                    }

                    if (d.IsFallbackPbr)
                    {
                        if (!_fallbackMaterials.TryGetValue(d.MaterialKey, out var fbMat))
                        {
                            continue;
                        }

                        if (d.CastShadows != 0 && (!fbMat.Transparent || d.CastShadows == Renderer.ShadowCastingModeShadowsOnly))
                        {
                            _shadowCastersScratch.Add(d);
                        }

                        if (d.ShadowPassOnly || d.CastShadows == Renderer.ShadowCastingModeShadowsOnly)
                        {
                            continue;
                        }

                        anyFallbackDraw = true;
                        _visibleScratch.Add(d);
                        if (fbMat.Transparent)
                        {
                            _transparentScratch.Add(d);
                        }
                        else
                        {
                            _opaqueLinearScratch.Add(d);
                        }
                    }
                    else
                    {
                        if (!_materials.TryGetValue(d.MaterialKey, out var mat))
                        {
                            continue;
                        }

                        if (mat.Scene.PipelineKind == RenderPipelineKind.Hdrp)
                        {
                            if (options.EnableShadows
                                && mat.ShadowCasterPass != null
                                && d.CastShadows != 0
                                && (!mat.Transparent || d.CastShadows == Renderer.ShadowCastingModeShadowsOnly))
                            {
                                _hdrpShadowCastersScratch.Add(d);
                            }
                        }
                        else if (d.CastShadows != 0 && (!mat.Transparent || d.CastShadows == Renderer.ShadowCastingModeShadowsOnly))
                        {
                            _shadowCastersScratch.Add(d);
                        }

                        if (d.ShadowPassOnly || d.CastShadows == Renderer.ShadowCastingModeShadowsOnly)
                        {
                            continue;
                        }

                        if (d.HeightFog != null)
                        {
                            if (!options.EnableFog)
                            {
                                continue;
                            }
                            if (d.HeightFog.CameraRelativeBasis is { } fogBasis)
                            {
                                d = PlaceHeightFog(in d, fogBasis, eye, far);
                            }
                        }

                        _visibleScratch.Add(d);
                        anyForwardPlusMaterial |= mat.UsesForwardPlusBuffers;
                        anyHdrpMaterial |= mat.Scene.PipelineKind == RenderPipelineKind.Hdrp;
                        depthViews |= mat.DepthViews;
                        needsProbeAtlas |= mat.UsesProbeAtlas;
                        _hasHdrpDepthEqual |= !mat.IsHdrpDistortionOnly && !mat.Transparent && mat.RequiresHdrpDepthPrepass;
                        _hdrpDecalSettings ??= mat.HdrpDBufferSettings;
                        if (mat.IsHdrpDistortionOnly)
                        {
                            _hdrpDistortionScratch.Add(d);
                        }
                        else
                        {
                            if (mat.HdrpDistortionPass != null)
                            {
                                _hdrpDistortionScratch.Add(d);
                            }
                            if (mat.IsHdrpMeshDecal)
                                _hdrpDecals.Add(d);
                            else if (mat.Transparent)
                            {
                                _transparentScratch.Add(d);
                                if (mat.HasCameraTextures) anyTransparentSamplesCamera = true;
                            }
                            else if (mat.IsDeferredGBuffer)
                            {
                                (mat.Scene.PipelineKind == RenderPipelineKind.Hdrp ? _hdrpDeferredScratch : _opaqueDeferredScratch).Add(d);
                                if (mat.HasCameraTextures) anyOpaqueSamplesCamera = true;
                            }
                            else if (mat.IsLinear)
                            {
                                _opaqueLinearScratch.Add(d);
                                anyHdrpForwardAo |= mat.UsesHdrpAmbientOcclusion;
                                if (mat.HasCameraTextures) anyOpaqueSamplesCamera = true;
                            }
                            else
                            {
                                _opaqueGammaScratch.Add(d);
                                if (mat.HasCameraTextures) anyOpaqueSamplesCamera = true;
                                if (mat.UsesScreenSpaceShadow) anyBuiltInScreenSpaceShadow = true;
                            }
                        }
                    }
                }

                if (_shadowCastersScratch.Count > 1) _shadowCastersScratch.Sort(_opaqueSortComparison);
                if (_hdrpShadowCastersScratch.Count > 1) _hdrpShadowCastersScratch.Sort(_opaqueSortComparison);
                if (_opaqueLinearScratch.Count > 1) _opaqueLinearScratch.Sort(_opaqueSortComparison);
                if (_opaqueGammaScratch.Count > 1) _opaqueGammaScratch.Sort(_opaqueSortComparison);
                if (_transparentScratch.Count > 1) _transparentScratch.Sort(_transparentSortComparison);

                float deltaTime = ComputeFrameDeltaTime(time);
                var frameCtx = _frameContext;
                PopulateSceneFrameContext(frameCtx, frameId, view, renderProjection, eye, width, height, near, far, time, deltaTime,
                    sceneLighting, options, anyForwardPlusMaterial, anyHdrpMaterial, needsProbeAtlas, token);

                var rendered = new HashSet<int>(_visibleScratch.Count + _shadowCastersScratch.Count);

                // 1. Real-Time Shadow Pass (HDRP CSM + Punctual Atlases vs URP/Built-in 2048x2048 D32F)
                if (frameCtx.IsHdrpScene)
                {
                    ExecuteHdrpShadowPass(frameCtx, rendered, token);
                }
                else
                {
                    ExecuteDirectionalShadowPass(frameCtx, rendered, token);
                }

                // 2. Clear Depth (& Color, or draw skybox early only if an opaque material samples _CameraOpaqueTexture)
                _device.ClearBindings();
                _device.ClearDepth(_depthTexture, 0f, clearStencil: true);

                bool drawSkyboxEarly = anyOpaqueSamplesCamera;
                if (drawSkyboxEarly)
                {
                    bool skyRendered = false;
                    if (frameCtx.IsHdrpScene)
                    {
                        skyRendered = DrawHdrpSkyBackdrop(_target, default, frameCtx);
                    }
                    else
                    {
                        if (options.EnableSkybox && _skyboxMaterial != null)
                        {
                            skyRendered = DrawRealSkybox(_target, default, frameCtx, token);
                        }
                        if (!skyRendered)
                        {
                            DrawSkyBackdrop(view, renderProjection, width, height, sceneLighting, linearOutput: true, depthTarget: default);
                            skyRendered = true;
                        }
                    }
                    if (!skyRendered)
                    {
                        _device.ClearColor(_target, new NumericsVector4(0f, 0f, 0f, 1f));
                    }

                    _device.ClearBindings();
                    _device.CopyColor(_target, _opaqueCopy.Image, resolveMultisample: false);
                    CopyCameraDepth(depthViews);
                }
                else
                {
                    _device.ClearColor(_target, new NumericsVector4(0f, 0f, 0f, 1f));
                }

                // 3. Prepare Fallback PBR Frame CB once if any fallback draw exists
                if (anyFallbackDraw)
                {
                    PrepareFallbackSceneFrameCb(frameCtx);
                }

                RenderHdrpPrepass(_opaqueLinearScratch, frameCtx, rendered, token);

                // If SSAO is active and an opaque ForwardOnly material reads _AmbientOcclusionTexture,
                // populate opaque depth first so ForwardOnly opaques receive live SSAO too.
                if (anyHdrpForwardAo && IsHdrpSsaoActive(frameCtx))
                {
                    bool prevFullPrepass = _hdrpDecalFullPrepass;
                    _hdrpDecalFullPrepass = true;
                    DrawGeometryList(_opaqueLinearScratch, frameCtx, rendered, token, default, depthOnly: true);
                    DrawGeometryList(_hdrpDeferredScratch, frameCtx, rendered, token, default, depthOnly: true);
                    _hdrpDecalFullPrepass = prevFullPrepass;
                    RenderHdrpSsao(frameCtx);
                }

                // 4. Unified Opaque Linear Pass (Real URP/SRP + Native Fallback PBR co-rendered into _hdrTarget + _depthTexture)
                if (_opaqueLinearScratch.Count > 0)
                {
                    DrawUnifiedList(_target, _opaqueLinearScratch, frameCtx, rendered, unifiedTransparentPass: false, token);
                }

                // Deferred opaque materials share scene depth with forward opaque materials.
                DrawDeferredOpaques(frameCtx, rendered, token);

                if (IsHdrpSsaoActive(frameCtx) && !frameCtx.HdrpSsaoReady)
                {
                    RenderHdrpSsao(frameCtx);
                }

                // 5. Built-in Gamma Opaque Pass (+ optional Screen-Space Shadow Collector + ForwardAdd + GPU Merge into _hdrTarget)
                if (_opaqueGammaScratch.Count > 0)
                {
                    if (frameCtx.ShadowActive && anyBuiltInScreenSpaceShadow)
                    {
                        DrawDepthPrePassForBuiltIn(_opaqueGammaScratch, frameCtx, token);
                        ExecuteScreenSpaceShadowCollector(frameCtx);
                    }

                    EnsureBuiltinGammaTarget(width, height);
                    _device.ClearBindings();
                    _device.ClearColor(_builtinGammaTarget, NumericsVector4.Zero);
                    DrawUnifiedList(_builtinGammaTarget, _opaqueGammaScratch, frameCtx, rendered, unifiedTransparentPass: false, token);
                    ExecuteBuiltinGammaMergePass(_target, width, height);
                }

                // 5.5 Render Real Scene Skybox (or gradient backdrop) AFTER opaques with Reversed-Z GEqual + ZWrite=false
                // so hardware early-Z rejects every pixel covered by opaque geometry.
                if (!drawSkyboxEarly)
                {
                    if (frameCtx.IsHdrpScene)
                    {
                        DrawHdrpSkyBackdrop(_target, _depthTexture, frameCtx);
                    }
                    else
                    {
                        bool skyRendered = false;
                        if (options.EnableSkybox && _skyboxMaterial != null)
                        {
                            skyRendered = DrawRealSkybox(_target, _depthTexture, frameCtx, token);
                        }
                        if (!skyRendered)
                        {
                            DrawSkyBackdrop(view, renderProjection, width, height, sceneLighting, linearOutput: true, depthTarget: _depthTexture);
                        }
                    }
                }

                // 5.6 HDRP DecalProjector Forward Emissive pass (additive HDR emissive projected onto opaque depth)
                if (frameCtx.IsHdrpScene)
                {
                    DrawHdrpDecalProjectorEmissive(frameCtx, token);
                }

                // 6. Optional single GPU-to-GPU copy for refractive transparents/water (now contains Real Shaders + Fallback PBR + Skybox!)
                if (anyTransparentSamplesCamera)
                {
                    _device.ClearBindings();
                    _device.CopyColor(_target, _opaqueCopy.Image, resolveMultisample: false);
                    CopyCameraDepth(depthViews);
                }

                // 7. Unified Transparent Pass (ALL real transparents + Fallback PBR transparents sorted back-to-front directly into _hdrTarget)
                if (_transparentScratch.Count > 0)
                {
                    DrawUnifiedList(_target, _transparentScratch, frameCtx, rendered, unifiedTransparentPass: true, token);
                }

                // 7.5 HDRP DistortionVectors (AccumulateDistortion + ApplyDistortion)
                if (frameCtx.IsHdrpScene)
                {
                    RenderHdrpDistortion(frameCtx, rendered, token);
                }

                // 7.6 HDRP 4-Pass GPU Auto-Exposure & 5-Level Bloom Pyramid
                if (frameCtx.HasHdrpVolumeState)
                {
                    RenderHdrpAutoExposure(frameCtx);
                    RenderHdrpBloom(frameCtx);
                }

                // Resolve the camera color after transparents into the shared or readback present target.
                byte[] presentPixels = frameCtx.HasHdrpVolumeState
                    ? ExecuteGpuHdrpTonemapAndPresent(
                        _target,
                        width,
                        height,
                        frameId,
                        options,
                        frameCtx,
                        out nint sharedHandle,
                        out int presentSlotIndex)
                    : ExecuteGpuAcesTonemapAndPresent(
                        _target,
                        width,
                        height,
                        frameId,
                        options,
                        sceneLighting?.Environment?.EvaluateCameraColor(eye, sceneLighting.Camera),
                        out sharedHandle,
                        out presentSlotIndex);

                return new Scene3DShaderFrame(
                    Width: width,
                    Height: height,
                    RgbaPixels: presentPixels,
                    Depth: Array.Empty<float>(),
                    RenderedItemIndices: rendered,
                    TransparentRgbaPixels: null,
                    TransparentDepth: null,
                    SharedPresentHandle: sharedHandle,
                    PresentSlotIndex: presentSlotIndex,
                    IsUnifiedSceneFrame: true);
            }
        }

        private void DrawUnifiedList(
            GpuTextureHandle colorTarget,
            List<Scene3DShaderDraw> list,
            SceneFrameContext frameCtx,
            HashSet<int> rendered,
            bool unifiedTransparentPass,
            CancellationToken token)
        {
            var bindState = default(PassBindState);
            bindState.LastLightmapIndex = int.MinValue;
            bindState.LastFallbackMaterialKey = int.MinValue;
            bool rebindPerDrawCbSlot = _device.BackendKind != ShaderPreviewBackendKind.Direct3D11;

            for (int i = 0; i < list.Count; i++)
            {
                token.ThrowIfCancellationRequested();
                var item = list[i];
                var mesh = _meshes[item.MeshKey];
                var drawCtx = default(DrawContext);
                ResolvePerDrawEnvironment(in item, frameCtx, ref drawCtx);

                if (item.IsFallbackPbr)
                {
                    var fbMat = _fallbackMaterials[item.MaterialKey];
                    DrawFallbackPbrObject(colorTarget, in item, fbMat, in mesh, frameCtx, in drawCtx, ref bindState);
                    rendered.Add(item.ItemIndex);
                    continue;
                }

                var material = _materials[item.MaterialKey];

                // Built-in gamma transparent shaders output sRGB; render contiguous non-GrabPass runs into
                // _builtinGammaTarget and merge them via premultiplied sRGB-to-linear alpha blending so they are never
                // double-gamma-encoded. Materials that sample camera/grab textures (_opaqueCopy is linear HDR) render
                // directly into linear colorTarget to avoid double-linearizing refracted backgrounds.
                if (unifiedTransparentPass && !material.IsLinear && !material.HasCameraTextures)
                {
                    EnsureBuiltinGammaTarget(frameCtx.Width, frameCtx.Height);
                    _device.ClearBindings();
                    _device.ClearColor(_builtinGammaTarget, NumericsVector4.Zero);
                    var gammaBindState = default(PassBindState);
                    gammaBindState.LastLightmapIndex = int.MinValue;
                    gammaBindState.LastFallbackMaterialKey = int.MinValue;

                    int runEnd = i;
                    while (runEnd < list.Count)
                    {
                        token.ThrowIfCancellationRequested();
                        var runItem = list[runEnd];
                        if (runItem.IsFallbackPbr)
                        {
                            break;
                        }
                        var runMat = _materials[runItem.MaterialKey];
                        if (runMat.IsLinear || runMat.HasCameraTextures)
                        {
                            break;
                        }

                        var runMesh = _meshes[runItem.MeshKey];
                        var runDrawCtx = default(DrawContext);
                        ResolvePerDrawEnvironment(in runItem, frameCtx, ref runDrawCtx);
                        var runMatrixCache = new DrawMatrixCache
                        {
                            World = runItem.WorldUnity,
                            IsMirrored = IsMirroredTransform(runItem.WorldUnity)
                        };
                        bool runDrawn = false;
                        long runDrawSeq = ++_drawSeq;
                        for (int passIdx = 0; passIdx < runMat.Passes.Length; passIdx++)
                        {
                            var compiledPass = runMat.Passes[passIdx];
                            try
                            {
                                DrawRealObject(
                                    _builtinGammaTarget,
                                    runMat,
                                    compiledPass,
                                    in runMesh,
                                    ref runMatrixCache,
                                    ref gammaBindState,
                                    frameCtx,
                                    ref runDrawCtx,
                                    useOverlayTransparentBlend: true,
                                    rebindPerDrawCbSlot,
                                    drawSeq: runDrawSeq);
                                runDrawn = true;
                            }
                            catch (Exception ex) when (ex is InvalidDataException or NotSupportedException)
                            {
                                gammaBindState = default;
                                gammaBindState.LastLightmapIndex = int.MinValue;
                                gammaBindState.LastFallbackMaterialKey = int.MinValue;
                                if (_warnedPassErrors.Add((runItem.MaterialKey, compiledPass.Operation.Pass.PassName)))
                                {
                                    Logger.Warning($"Scene shader pass '{compiledPass.Operation.Pass.PassName}' was skipped: {ex.Message}");
                                }
                            }
                        }

                        if (runDrawn)
                        {
                            rendered.Add(runItem.ItemIndex);
                        }
                        runEnd++;
                    }

                    ExecuteBuiltinGammaTransparentMergePass(colorTarget, frameCtx.Width, frameCtx.Height);
                    bindState = default;
                    bindState.LastLightmapIndex = int.MinValue;
                    bindState.LastFallbackMaterialKey = int.MinValue;
                    i = runEnd - 1;
                    continue;
                }

                if (bindState.IsFallbackBound)
                {
                    bindState.IsFallbackBound = false;
                    bindState.InvalidateConstantBuffers();
                }
                bool drawn = false;
                var matrixCache = new DrawMatrixCache
                {
                    World = item.WorldUnity,
                    IsMirrored = IsMirroredTransform(item.WorldUnity)
                };

                long itemDrawSeq = ++_drawSeq;
                for (int passIdx = 0; passIdx < material.Passes.Length; passIdx++)
                {
                    var compiledPass = material.Passes[passIdx];
                    try
                    {
                        DrawRealObject(
                            colorTarget,
                            material,
                            compiledPass,
                            in mesh,
                            ref matrixCache,
                            ref bindState,
                            frameCtx,
                            ref drawCtx,
                            useOverlayTransparentBlend: false,
                            rebindPerDrawCbSlot,
                            drawSeq: itemDrawSeq);
                        drawn = true;
                    }
                    catch (Exception ex) when (ex is InvalidDataException or NotSupportedException)
                    {
                        bindState = default;
                        bindState.LastLightmapIndex = int.MinValue;
                        bindState.LastFallbackMaterialKey = int.MinValue;
                        if (_warnedPassErrors.Add((item.MaterialKey, compiledPass.Operation.Pass.PassName)))
                        {
                            Logger.Warning($"Scene shader pass '{compiledPass.Operation.Pass.PassName}' was skipped: {ex.Message}");
                        }
                    }
                }

                // Built-in ForwardAdd additive passes for up to 4 nearest point/spot lights.
                if (drawn && !unifiedTransparentPass && !material.IsLinear && material.ForwardAddPass is { } forwardAddPass
                    && frameCtx.SceneLighting?.AdditionalLights is { Count: > 0 } addLights)
                {
                    DrawBuiltInForwardAddPasses(colorTarget, material, forwardAddPass, in item, in mesh, ref matrixCache, ref bindState, frameCtx, addLights, rebindPerDrawCbSlot);
                }

                if (drawn)
                {
                    rendered.Add(item.ItemIndex);
                }
            }
        }

        private void DrawDepthPrePassForBuiltIn(
            List<Scene3DShaderDraw> builtInOpaques,
            SceneFrameContext frameCtx,
            CancellationToken token)
        {
            var bindState = default(PassBindState);
            bool rebindPerDrawCbSlot = _device.BackendKind != ShaderPreviewBackendKind.Direct3D11;

            for (int i = 0; i < builtInOpaques.Count; i++)
            {
                token.ThrowIfCancellationRequested();
                var item = builtInOpaques[i];
                if (item.IsFallbackPbr) continue;
                var material = _materials[item.MaterialKey];
                if (material.Passes.Length == 0) continue;
                var compiledPass = material.Passes[0];
                var pass = compiledPass.Operation.Pass;
                if (!pass.State.ZWrite) continue;

                var mesh = _meshes[item.MeshKey];
                bool isMirrored = IsMirroredTransform(item.WorldUnity);
                var depthPipe = GetDepthOnlyPipeline(pass, compiledPass.Gpu, frontCounterClockwise: !isMirrored);

                if (!bindState.HasPipeline || bindState.LastPipeline != depthPipe)
                {
                    _device.SetRenderPass(new PreviewRenderPassDesc(
                        ColorTarget: default,
                        DepthTarget: _depthTexture,
                        Pipeline: depthPipe,
                        ViewportX: 0,
                        ViewportY: 0,
                        ViewportWidth: frameCtx.Width,
                        ViewportHeight: frameCtx.Height));
                    bindState.HasPipeline = true;
                    bindState.LastPipeline = depthPipe;
                }

                var topology = compiledPass.HasTessellation ? PreviewPrimitiveTopology.TrianglePatchList : PreviewPrimitiveTopology.TriangleList;
                if (bindState.LastVertexBuffer != mesh.Vertices || bindState.LastIndexBuffer != mesh.Indices || bindState.LastTopology != topology)
                {
                    _device.SetGeometry(mesh.Vertices, mesh.Indices, ShaderPreviewRenderer.VertexStride, topology);
                    bindState.LastVertexBuffer = mesh.Vertices;
                    bindState.LastIndexBuffer = mesh.Indices;
                    bindState.LastTopology = topology;
                }

                var dummyDrawCtx = default(DrawContext);
                if (!ReferenceEquals(bindState.LastMaterialPass, compiledPass))
                {
                    EnsureMaterialFrameValues(material, frameCtx);
                    BindCompiledStageResources(material, compiledPass, compiledPass.Vertex, ShaderPreviewProgramKind.Vertex,
                        compiledPass.Gpu.UnusedVertexParameter, frameCtx.View, frameCtx.RenderProjection, frameCtx.Eye,
                        frameCtx.Width, frameCtx.Height, frameCtx.Time, frameCtx.DeltaTime, frameCtx.FrameId, frameCtx, in dummyDrawCtx, ref bindState);
                    if (compiledPass.Hull != null)
                    {
                        BindCompiledStageResources(material, compiledPass, compiledPass.Hull, ShaderPreviewProgramKind.Hull,
                            null, frameCtx.View, frameCtx.RenderProjection, frameCtx.Eye,
                            frameCtx.Width, frameCtx.Height, frameCtx.Time, frameCtx.DeltaTime, frameCtx.FrameId, frameCtx, in dummyDrawCtx, ref bindState);
                    }
                    if (compiledPass.Domain != null)
                    {
                        BindCompiledStageResources(material, compiledPass, compiledPass.Domain, ShaderPreviewProgramKind.Domain,
                            null, frameCtx.View, frameCtx.RenderProjection, frameCtx.Eye,
                            frameCtx.Width, frameCtx.Height, frameCtx.Time, frameCtx.DeltaTime, frameCtx.FrameId, frameCtx, in dummyDrawCtx, ref bindState);
                    }
                    if (compiledPass.Geometry != null)
                    {
                        BindCompiledStageResources(material, compiledPass, compiledPass.Geometry, ShaderPreviewProgramKind.Geometry,
                            null, frameCtx.View, frameCtx.RenderProjection, frameCtx.Eye,
                            frameCtx.Width, frameCtx.Height, frameCtx.Time, frameCtx.DeltaTime, frameCtx.FrameId, frameCtx, in dummyDrawCtx, ref bindState);
                    }
                    bindState.LastMaterialPass = compiledPass;
                }

                if (compiledPass.Vertex.PerDrawBuffers.Length > 0
                    || (compiledPass.Hull?.PerDrawBuffers.Length > 0)
                    || (compiledPass.Domain?.PerDrawBuffers.Length > 0)
                    || (compiledPass.Geometry?.PerDrawBuffers.Length > 0))
                {
                    var matrixCache = new DrawMatrixCache
                    {
                        World = item.WorldUnity,
                        IsMirrored = isMirrored
                    };
                    long depthDrawSeq = ++_drawSeq;
                    if (compiledPass.Vertex.PerDrawBuffers.Length > 0)
                    {
                        UpdateStagePerDrawBuffers(compiledPass.Vertex, ShaderPreviewProgramKind.Vertex,
                            ref matrixCache, frameCtx.View, frameCtx.RenderProjection, rebindPerDrawCbSlot, frameCtx, ref dummyDrawCtx, material.IsLinear, ref bindState, depthDrawSeq);
                    }
                    if (compiledPass.Hull is { PerDrawBuffers.Length: > 0 } hullStage)
                    {
                        UpdateStagePerDrawBuffers(hullStage, ShaderPreviewProgramKind.Hull,
                            ref matrixCache, frameCtx.View, frameCtx.RenderProjection, rebindPerDrawCbSlot, frameCtx, ref dummyDrawCtx, material.IsLinear, ref bindState, depthDrawSeq);
                    }
                    if (compiledPass.Domain is { PerDrawBuffers.Length: > 0 } domainStage)
                    {
                        UpdateStagePerDrawBuffers(domainStage, ShaderPreviewProgramKind.Domain,
                            ref matrixCache, frameCtx.View, frameCtx.RenderProjection, rebindPerDrawCbSlot, frameCtx, ref dummyDrawCtx, material.IsLinear, ref bindState, depthDrawSeq);
                    }
                    if (compiledPass.Geometry is { PerDrawBuffers.Length: > 0 } geometryStage)
                    {
                        UpdateStagePerDrawBuffers(geometryStage, ShaderPreviewProgramKind.Geometry,
                            ref matrixCache, frameCtx.View, frameCtx.RenderProjection, rebindPerDrawCbSlot, frameCtx, ref dummyDrawCtx, material.IsLinear, ref bindState, depthDrawSeq);
                    }
                }

                _device.DrawIndexed(mesh.Count);
            }
        }

        private void DrawBuiltInForwardAddPasses(
            GpuTextureHandle colorTarget,
            SceneMaterial material,
            CompiledPass forwardAddPass,
            in Scene3DShaderDraw item,
            in SceneMesh mesh,
            ref DrawMatrixCache matrixCache,
            ref PassBindState bindState,
            SceneFrameContext frameCtx,
            IReadOnlyList<Scene3DLightInfo> additionalLights,
            bool rebindPerDrawCbSlot)
        {
            ComputeDrawWorldAabb(in item, out var minW, out var maxW);
            var centerLH = 0.5f * (minW + maxW);
            float drawRadius = 0.5f * NumericsVector3.Distance(minW, maxW);

            _forwardAddLightsScratch.Clear();
            Span<float> bestScores = stackalloc float[MaxBuiltInForwardAddLightsPerDraw];
            for (int i = 0; i < additionalLights.Count; i++)
            {
                var light = additionalLights[i];
                if (light == null || !light.IsRealtimeContributor || light.Kind is not (LightType.Point or LightType.Spot)
                    || !float.IsFinite(light.Intensity) || light.Intensity <= 1e-5f)
                {
                    continue;
                }

                var posLH = UrpRenderPipelineProvider.ConvertPointRhToLh(light.DirectionOrPositionRH);
                float range = float.IsFinite(light.Range) && light.Range > 1e-3f ? light.Range : 10f;
                float dist = NumericsVector3.Distance(centerLH, posLH);
                if (dist > range + drawRadius)
                {
                    continue;
                }

                float score = light.Intensity / (1f + dist * dist);
                if (_forwardAddLightsScratch.Count < MaxBuiltInForwardAddLightsPerDraw)
                {
                    int insertAt = _forwardAddLightsScratch.Count;
                    _forwardAddLightsScratch.Add(light);
                    while (insertAt > 0 && bestScores[insertAt - 1] < score)
                    {
                        bestScores[insertAt] = bestScores[insertAt - 1];
                        _forwardAddLightsScratch[insertAt] = _forwardAddLightsScratch[insertAt - 1];
                        insertAt--;
                    }
                    bestScores[insertAt] = score;
                    _forwardAddLightsScratch[insertAt] = light;
                }
                else if (score > bestScores[MaxBuiltInForwardAddLightsPerDraw - 1])
                {
                    int insertAt = MaxBuiltInForwardAddLightsPerDraw - 1;
                    while (insertAt > 0 && bestScores[insertAt - 1] < score)
                    {
                        bestScores[insertAt] = bestScores[insertAt - 1];
                        _forwardAddLightsScratch[insertAt] = _forwardAddLightsScratch[insertAt - 1];
                        insertAt--;
                    }
                    bestScores[insertAt] = score;
                    _forwardAddLightsScratch[insertAt] = light;
                }
            }

            if (_forwardAddLightsScratch.Count == 0)
            {
                return;
            }

            var addPipe = GetForwardAddPipeline(forwardAddPass.Operation.Pass, forwardAddPass.Gpu, frontCounterClockwise: !matrixCache.IsMirrored);
            if (!bindState.HasPipeline || bindState.LastPipeline != addPipe || bindState.LastStencilRef != 0)
            {
                _device.SetRenderPass(new PreviewRenderPassDesc(
                    ColorTarget: colorTarget,
                    DepthTarget: _depthTexture,
                    Pipeline: addPipe,
                    ViewportX: 0,
                    ViewportY: 0,
                    ViewportWidth: frameCtx.Width,
                    ViewportHeight: frameCtx.Height));
                bindState.HasPipeline = true;
                bindState.LastPipeline = addPipe;
                bindState.LastStencilRef = 0;
            }

            var topology = forwardAddPass.HasTessellation ? PreviewPrimitiveTopology.TrianglePatchList : PreviewPrimitiveTopology.TriangleList;
            if (bindState.LastVertexBuffer != mesh.Vertices || bindState.LastIndexBuffer != mesh.Indices || bindState.LastTopology != topology)
            {
                _device.SetGeometry(mesh.Vertices, mesh.Indices, ShaderPreviewRenderer.VertexStride, topology);
                bindState.LastVertexBuffer = mesh.Vertices;
                bindState.LastIndexBuffer = mesh.Indices;
                bindState.LastTopology = topology;
            }

            var drawCtx = default(DrawContext);
            drawCtx.IsForwardAddPass = true;
            if (!ReferenceEquals(bindState.LastMaterialPass, forwardAddPass))
            {
                EnsureMaterialFrameValues(material, frameCtx);
                BindCompiledStageResources(material, forwardAddPass, forwardAddPass.Vertex, ShaderPreviewProgramKind.Vertex,
                    forwardAddPass.Gpu.UnusedVertexParameter, frameCtx.View, frameCtx.RenderProjection, frameCtx.Eye,
                    frameCtx.Width, frameCtx.Height, frameCtx.Time, frameCtx.DeltaTime, frameCtx.FrameId, frameCtx, in drawCtx, ref bindState);
                BindCompiledStageResources(material, forwardAddPass, forwardAddPass.Fragment, ShaderPreviewProgramKind.Pixel,
                    unusedVertexParameter: null, frameCtx.View, frameCtx.RenderProjection, frameCtx.Eye,
                    frameCtx.Width, frameCtx.Height, frameCtx.Time, frameCtx.DeltaTime, frameCtx.FrameId, frameCtx, in drawCtx, ref bindState);
                if (forwardAddPass.Geometry != null)
                {
                    BindCompiledStageResources(material, forwardAddPass, forwardAddPass.Geometry, ShaderPreviewProgramKind.Geometry,
                        null, frameCtx.View, frameCtx.RenderProjection, frameCtx.Eye,
                        frameCtx.Width, frameCtx.Height, frameCtx.Time, frameCtx.DeltaTime, frameCtx.FrameId, frameCtx, in drawCtx, ref bindState);
                }
                if (forwardAddPass.Hull != null)
                {
                    BindCompiledStageResources(material, forwardAddPass, forwardAddPass.Hull, ShaderPreviewProgramKind.Hull,
                        null, frameCtx.View, frameCtx.RenderProjection, frameCtx.Eye,
                        frameCtx.Width, frameCtx.Height, frameCtx.Time, frameCtx.DeltaTime, frameCtx.FrameId, frameCtx, in drawCtx, ref bindState);
                }
                if (forwardAddPass.Domain != null)
                {
                    BindCompiledStageResources(material, forwardAddPass, forwardAddPass.Domain, ShaderPreviewProgramKind.Domain,
                        null, frameCtx.View, frameCtx.RenderProjection, frameCtx.Eye,
                        frameCtx.Width, frameCtx.Height, frameCtx.Time, frameCtx.DeltaTime, frameCtx.FrameId, frameCtx, in drawCtx, ref bindState);
                }
                bindState.LastMaterialPass = forwardAddPass;
            }

            for (int li = 0; li < _forwardAddLightsScratch.Count; li++)
            {
                var light = _forwardAddLightsScratch[li];
                var posLH = UrpRenderPipelineProvider.ConvertPointRhToLh(light.DirectionOrPositionRH);
                float intensity = Math.Clamp(light.Intensity, 0f, 16f);
                drawCtx.ForwardAddLightPos = new NumericsVector4(posLH, 1f);
                drawCtx.ForwardAddLightColor = new NumericsVector4(light.EffectiveColorRgb * intensity, 1f);
                drawCtx.ForwardAddWorldToLight = BuiltInRenderPipelineProvider.BuildWorldToLightMatrix(light);
                long addDrawSeq = ++_drawSeq;

                if (forwardAddPass.Vertex.PerDrawBuffers.Length > 0)
                {
                    UpdateStagePerDrawBuffers(forwardAddPass.Vertex, ShaderPreviewProgramKind.Vertex,
                        ref matrixCache, frameCtx.View, frameCtx.RenderProjection, rebindPerDrawCbSlot, frameCtx, ref drawCtx, isLinear: false, ref bindState, addDrawSeq);
                }
                if (forwardAddPass.Fragment.PerDrawBuffers.Length > 0)
                {
                    UpdateStagePerDrawBuffers(forwardAddPass.Fragment, ShaderPreviewProgramKind.Pixel,
                        ref matrixCache, frameCtx.View, frameCtx.RenderProjection, rebindPerDrawCbSlot, frameCtx, ref drawCtx, isLinear: false, ref bindState, addDrawSeq);
                }
                if (forwardAddPass.Geometry is { PerDrawBuffers.Length: > 0 } gs)
                {
                    UpdateStagePerDrawBuffers(gs, ShaderPreviewProgramKind.Geometry,
                        ref matrixCache, frameCtx.View, frameCtx.RenderProjection, rebindPerDrawCbSlot, frameCtx, ref drawCtx, isLinear: false, ref bindState, addDrawSeq);
                }
                if (forwardAddPass.Hull is { PerDrawBuffers.Length: > 0 } hs)
                {
                    UpdateStagePerDrawBuffers(hs, ShaderPreviewProgramKind.Hull,
                        ref matrixCache, frameCtx.View, frameCtx.RenderProjection, rebindPerDrawCbSlot, frameCtx, ref drawCtx, isLinear: false, ref bindState, addDrawSeq);
                }
                if (forwardAddPass.Domain is { PerDrawBuffers.Length: > 0 } ds)
                {
                    UpdateStagePerDrawBuffers(ds, ShaderPreviewProgramKind.Domain,
                        ref matrixCache, frameCtx.View, frameCtx.RenderProjection, rebindPerDrawCbSlot, frameCtx, ref drawCtx, isLinear: false, ref bindState, addDrawSeq);
                }

                _device.DrawIndexed(mesh.Count);
            }
        }

        private Scene3DShaderFrame RenderLegacyOverlay(
            IReadOnlyList<Scene3DShaderDraw> draws,
            NumericsMatrix4x4 view,
            NumericsMatrix4x4 projection,
            NumericsVector3 eye,
            int width,
            int height,
            float time,
            CancellationToken token,
            Scene3DEffectiveLighting? sceneLighting,
            float? cameraNear,
            float? cameraFar,
            Scene3DShaderRenderOptions options)
        {
            using (_device.EnterContextScope())
            {
                width = Math.Clamp(width, 1, ShaderPreviewService.MaxDrawTargetSize * 2);
                height = Math.Clamp(height, 1, ShaderPreviewService.MaxDrawTargetSize * 2);
                EnsureTargets(width, height, unifiedMode: false);
                long frameId = ++_frameId;

                var (near, far) = ResolveProjectionNearFar(in projection, cameraNear, cameraFar);
                var renderProjection = ConvertProjectionToReversedZ(projection, near, far);
                bool useHdrTarget = _linearTargets && _device.BackendKind == ShaderPreviewBackendKind.Direct3D11;

                _visibleScratch.Clear();
                _opaqueScratch.Clear();
                _opaqueLinearScratch.Clear();
                _opaqueDeferredScratch.Clear();
                _hdrpDeferredScratch.Clear();
                _hdrpDecals.Clear();
                _hdrpDistortionScratch.Clear();
                _hdrpDecalSettings = null;
                _hasHdrpDepthEqual = false;
                _opaqueGammaScratch.Clear();
                _transparentScratch.Clear();
                _drawnTransparentsScratch.Clear();
                _drawnUnblendedTransparentsScratch.Clear();
                _drawnBlendedTransparentsScratch.Clear();

                bool anyOpaqueSamplesCamera = false;
                bool anyTransparentSamplesCamera = false;
                bool anyBuiltinOpaque = false;
                bool anyHdrpMaterial = false;
                var depthViews = CameraDepthViews.None;

                for (int i = 0; i < draws.Count; i++)
                {
                    var d = draws[i];
                    if (!d.IsFallbackPbr && _materials.TryGetValue(d.MaterialKey, out var mat) && _meshes.ContainsKey(d.MeshKey))
                    {
                        if (d.HeightFog != null)
                        {
                            if (!options.EnableFog)
                            {
                                continue;
                            }
                            if (d.HeightFog.CameraRelativeBasis is { } fogBasis)
                            {
                                d = PlaceHeightFog(in d, fogBasis, eye, far);
                            }
                        }
                        _visibleScratch.Add(d);
                        anyHdrpMaterial |= mat.Scene.PipelineKind == RenderPipelineKind.Hdrp;
                        depthViews |= mat.DepthViews;
                        _hasHdrpDepthEqual |= !mat.Transparent && mat.RequiresHdrpDepthPrepass;
                        _hdrpDecalSettings ??= mat.HdrpDBufferSettings;
                if (mat.IsHdrpDistortionOnly)
                {
                    _hdrpDistortionScratch.Add(d);
                }
                else
                {
                    if (mat.HdrpDistortionPass != null) _hdrpDistortionScratch.Add(d);
                    if (mat.IsHdrpMeshDecal)
                        _hdrpDecals.Add(d);
                    else if (mat.Transparent)
                    {
                        _transparentScratch.Add(d);
                        if (mat.HasCameraTextures) anyTransparentSamplesCamera = true;
                    }
                    else if (mat.IsDeferredGBuffer)
                    {
                        (mat.Scene.PipelineKind == RenderPipelineKind.Hdrp ? _hdrpDeferredScratch : _opaqueDeferredScratch).Add(d);
                        if (mat.HasCameraTextures) anyOpaqueSamplesCamera = true;
                    }
                    else
                    {
                        _opaqueScratch.Add(d);
                        if (mat.HasCameraTextures) anyOpaqueSamplesCamera = true;
                        if (!mat.IsLinear) anyBuiltinOpaque = true;
                    }
                }
                    }
                }

                if (_opaqueScratch.Count > 1) _opaqueScratch.Sort(_opaqueSortComparison);
                if (_transparentScratch.Count > 1) _transparentScratch.Sort(_transparentSortComparison);

                float deltaTime = ComputeFrameDeltaTime(time);
                var frameCtx = _frameContext;
                frameCtx.FrameId = frameId;
                frameCtx.Width = width;
                frameCtx.Height = height;
                frameCtx.Near = near;
                frameCtx.Far = far;
                frameCtx.Time = time;
                frameCtx.DeltaTime = deltaTime;
                frameCtx.View = view;
                frameCtx.RenderProjection = renderProjection;
                frameCtx.ViewProj = view * renderProjection;
                frameCtx.Eye = eye;
                frameCtx.SceneLighting = sceneLighting;
                frameCtx.HeightFog = options.EnableFog ? (sceneLighting?.Environment?.HeightFog?.SelectVolume(eye) ?? default) : default;
                frameCtx.Options = options;
                frameCtx.ShadowActive = false;
                frameCtx.ScreenSpaceShadowReady = false;
                frameCtx.HasDynamicAdditionalLights = false;
                frameCtx.ReflectionAtlas = null;
                frameCtx.PackedAdditionalLinear = SceneFrameContext.EmptyUrpLights;
                frameCtx.MainLightDirLH = sceneLighting != null
                    ? NormalizeDirectionOrDefault(
                        new NumericsVector3(-sceneLighting.KeyLightDirection.X, sceneLighting.KeyLightDirection.Y, sceneLighting.KeyLightDirection.Z),
                        NumericsVector3.Normalize(new NumericsVector3(-0.45f, 0.78f, 0.42f)))
                    : NumericsVector3.Normalize(new NumericsVector3(-0.45f, 0.78f, 0.42f));
                frameCtx.MainLightColorLinear = sceneLighting != null
                    ? SanitizeColor(sceneLighting.KeyLightColor * (sceneLighting.UsingSceneLights ? 1f : 0.55f), maxChannel: 4f)
                    : new NumericsVector3(1.1f, 1.06f, 0.98f);
                frameCtx.AmbientEquatorLinear = sceneLighting != null
                    ? SanitizeColor(sceneLighting.AmbientColor, maxChannel: 2f)
                    : new NumericsVector3(0.28f, 0.30f, 0.34f);

                bool isHdrp = anyHdrpMaterial || sceneLighting?.Environment?.ActiveRenderPipeline == PlayerRenderPipelineSettings.HighDefinition;
                frameCtx.IsHdrpScene = isHdrp;
                if (isHdrp)
                {
                    PrepareHdrpDirectionalLights(frameCtx);
                    ResolveHdrpFrameEnvironment(frameCtx, token);
                }
                else
                {
                    frameCtx.HdrpDirectionalLightCount = 0;
                    frameCtx.HasHdrpVolumeState = false;
                    frameCtx.HdrpExposureMultiplier = 1f;
                    frameCtx.HdrpInverseExposureMultiplier = 1f;
                    frameCtx.HasHdrpSky = false;
                    frameCtx.HdrpDeferredIblCube = default;
                    frameCtx.HdrpDeferredIblIntensity = 0f;
                }

                _device.ClearBindings();
                _device.ClearDepth(_depthTexture, 0f, clearStencil: true);

                bool drawSkyBackdrop = (anyTransparentSamplesCamera || anyOpaqueSamplesCamera)
                    && sceneLighting?.Environment?.ActiveRenderPipeline != PlayerRenderPipelineSettings.HighDefinition;
                if (drawSkyBackdrop)
                {
                    DrawSkyBackdrop(view, renderProjection, width, height, sceneLighting, _linearTargets);
                }
                else
                {
                    _device.ClearColor(_target, new NumericsVector4(0.20f, 0.22f, 0.26f, 0f));
                }
                if (anyOpaqueSamplesCamera)
                {
                    _device.ClearBindings();
                    _device.CopyColor(_target, _opaqueCopy.Image, resolveMultisample: false);
                    CopyCameraDepth(depthViews);
                }

                var rendered = new HashSet<int>(_visibleScratch.Count);
                RenderHdrpPrepass(_opaqueScratch, frameCtx, rendered, token);
                byte[] opaqueColors;
                float[] opaqueDepth;

                if (useHdrTarget && anyBuiltinOpaque)
                {
                    for (int i = 0; i < _opaqueScratch.Count; i++)
                    {
                        var d = _opaqueScratch[i];
                        if (_materials[d.MaterialKey].IsLinear) _opaqueLinearScratch.Add(d);
                        else _opaqueGammaScratch.Add(d);
                    }

                    DrawLegacyList(_opaqueLinearScratch, transparentPass: false);
                    DrawDeferredOpaques(frameCtx, rendered, token);
                    _device.ClearBindings();

                    int pixelCount = checked(width * height);
                    var srpHdr = ReadRawHdrPixelsCopy(_target, width, height);
                    var srpDepth = ReadDepthPixels(_depthTexture, width, height);
                    opaqueColors = ResolveHdrToRgba8(srpHdr, pixelCount, transparent: false);

                    _device.ClearColor(_target, NumericsVector4.Zero);
                    DrawLegacyList(_opaqueGammaScratch, transparentPass: false);
                    _device.ClearBindings();

                    var builtinHdr = ReadRawHdrPixelsView(_target, width, height);
                    opaqueDepth = ReadDepthPixels(_depthTexture, width, height);

                    for (int i = 0; i < pixelCount; i++)
                    {
                        if (opaqueDepth[i] < srpDepth[i] - 1e-6f)
                        {
                            int o = i * 4;
                            float r = Math.Clamp((float)builtinHdr[o], 0f, 1f);
                            float g = Math.Clamp((float)builtinHdr[o + 1], 0f, 1f);
                            float b = Math.Clamp((float)builtinHdr[o + 2], 0f, 1f);
                            float a = Math.Clamp((float)builtinHdr[o + 3], 0f, 1f);
                            opaqueColors[o] = ToByte(r);
                            opaqueColors[o + 1] = ToByte(g);
                            opaqueColors[o + 2] = ToByte(b);
                            opaqueColors[o + 3] = ToByte(a);

                            if (anyTransparentSamplesCamera)
                            {
                                srpHdr[o] = (Half)SrgbToLinearChannel(r);
                                srpHdr[o + 1] = (Half)SrgbToLinearChannel(g);
                                srpHdr[o + 2] = (Half)SrgbToLinearChannel(b);
                                srpHdr[o + 3] = (Half)1f;
                            }
                        }
                    }

                    if (anyTransparentSamplesCamera)
                    {
                        _device.UpdateTexture2D(_opaqueCopy.Image, MemoryMarshal.AsBytes(srpHdr.AsSpan()), checked(width * 8));
                        CopyCameraDepth(depthViews);
                    }

                    if (_transparentScratch.Count == 0)
                    {
                        return new Scene3DShaderFrame(width, height, opaqueColors, opaqueDepth, rendered);
                    }
                }
                else
                {
                    DrawLegacyList(_opaqueScratch, transparentPass: false);
                    DrawDeferredOpaques(frameCtx, rendered, token);
                    _device.ClearBindings();

                    if (_transparentScratch.Count == 0)
                    {
                        var colors = useHdrTarget
                            ? ReadHdrColorPixels(_target, width, height, transparent: false)
                            : _device.ReadPixels(_target, width, height, PreviewTextureFormat.Rgba8Unorm);
                        var depth = ReadDepthPixels(_depthTexture, width, height);
                        return new Scene3DShaderFrame(width, height, colors, depth, rendered);
                    }

                    if (anyTransparentSamplesCamera)
                    {
                        _device.CopyColor(_target, _opaqueCopy.Image, resolveMultisample: false);
                        CopyCameraDepth(depthViews);
                    }

                    opaqueColors = useHdrTarget
                        ? ReadHdrColorPixels(_target, width, height, transparent: false)
                        : _device.ReadPixels(_target, width, height, PreviewTextureFormat.Rgba8Unorm);
                    opaqueDepth = ReadDepthPixels(_depthTexture, width, height);
                }

                _device.ClearBindings();
                _device.ClearColor(_target, NumericsVector4.Zero);
                DrawLegacyList(_transparentScratch, transparentPass: true);

                byte[]? transparentColors = null;
                float[]? transparentDepth = null;
                if (_drawnTransparentsScratch.Count > 0)
                {
                    bool anyLinearTransparent = false;
                    bool anyUnblendedSkipsDepth = false;
                    bool anyTransparentSkipsDepth = false;

                    for (int i = 0; i < _drawnTransparentsScratch.Count; i++)
                    {
                        var entry = _drawnTransparentsScratch[i];
                        var state = entry.Pass.Operation.Pass.State;
                        bool skipsDepth = state.ZTest is ShaderPreviewDepth.Always or ShaderPreviewDepth.Off;
                        anyLinearTransparent |= entry.Material.IsLinear;
                        anyTransparentSkipsDepth |= skipsDepth;

                        if (!HasColorBlending(state))
                        {
                            _drawnUnblendedTransparentsScratch.Add(entry);
                            anyUnblendedSkipsDepth |= skipsDepth;
                        }
                        else
                        {
                            _drawnBlendedTransparentsScratch.Add(entry);
                        }
                    }

                    _device.ClearBindings();
                    _device.ClearDepth(_transparentDepthTexture, 0f);

                    float[]? unblendedDepth = null;
                    if (_drawnUnblendedTransparentsScratch.Count > 0)
                    {
                        DrawTransparentDepthOnly(_drawnUnblendedTransparentsScratch);
                        _device.ClearBindings();
                        unblendedDepth = ReadDepthPixels(_transparentDepthTexture, width, height);
                        if (!anyUnblendedSkipsDepth) CullOccludedTransparentDepth(unblendedDepth, opaqueDepth);

                        if (_drawnBlendedTransparentsScratch.Count > 0)
                        {
                            DrawTransparentDepthOnly(_drawnBlendedTransparentsScratch);
                            _device.ClearBindings();
                            transparentDepth = ReadDepthPixels(_transparentDepthTexture, width, height);
                            if (!anyTransparentSkipsDepth) CullOccludedTransparentDepth(transparentDepth, opaqueDepth);
                        }
                        else
                        {
                            transparentDepth = unblendedDepth;
                        }
                    }
                    else
                    {
                        DrawTransparentDepthOnly(_drawnBlendedTransparentsScratch);
                        _device.ClearBindings();
                        transparentDepth = ReadDepthPixels(_transparentDepthTexture, width, height);
                        if (!anyTransparentSkipsDepth) CullOccludedTransparentDepth(transparentDepth, opaqueDepth);
                    }

                    if (useHdrTarget)
                    {
                        if (anyLinearTransparent)
                        {
                            transparentColors = ReadHdrColorPixels(_target, width, height, transparent: true, unblendedDepth: unblendedDepth);
                        }
                        else
                        {
                            var gammaHdr = ReadRawHdrPixelsView(_target, width, height);
                            int pixelCount = checked(width * height);
                            transparentColors = new byte[checked(pixelCount * 4)];
                            for (int i = 0; i < pixelCount; i++)
                            {
                                int o = i * 4;
                                transparentColors[o] = ToByte((float)gammaHdr[o]);
                                transparentColors[o + 1] = ToByte((float)gammaHdr[o + 1]);
                                transparentColors[o + 2] = ToByte((float)gammaHdr[o + 2]);
                                transparentColors[o + 3] = ToByte((float)gammaHdr[o + 3]);
                            }
                            if (unblendedDepth != null) PromoteUnblendedTransparentAlpha(transparentColors, unblendedDepth, promotePartialAlpha: true);
                        }
                    }
                    else
                    {
                        transparentColors = _device.ReadPixels(_target, width, height, PreviewTextureFormat.Rgba8Unorm);
                        if (unblendedDepth != null) PromoteUnblendedTransparentAlpha(transparentColors, unblendedDepth, promotePartialAlpha: true);
                    }
                }

                return new Scene3DShaderFrame(width, height, opaqueColors, opaqueDepth, rendered, transparentColors, transparentDepth);

                void DrawLegacyList(List<Scene3DShaderDraw> list, bool transparentPass)
                {
                    var bindState = default(PassBindState);
                    bindState.LastLightmapIndex = int.MinValue;
                    bool rebindPerDrawCbSlot = _device.BackendKind != ShaderPreviewBackendKind.Direct3D11;

                    for (int i = 0; i < list.Count; i++)
                    {
                        token.ThrowIfCancellationRequested();
                        var item = list[i];
                        var material = _materials[item.MaterialKey];
                        var mesh = _meshes[item.MeshKey];
                        bool drawn = false;
                        var matrixCache = new DrawMatrixCache
                        {
                            World = item.WorldUnity,
                            IsMirrored = IsMirroredTransform(item.WorldUnity)
                        };
                        var drawCtx = default(DrawContext);
                        drawCtx.Draw = item;
                        drawCtx.LightmapST = new NumericsVector4(1f, 1f, 0f, 0f);

                        long legacyDrawSeq = ++_drawSeq;
                        for (int passIdx = 0; passIdx < material.Passes.Length; passIdx++)
                        {
                            var compiledPass = material.Passes[passIdx];
                            try
                            {
                                DrawRealObject(
                                    _target,
                                    material,
                                    compiledPass,
                                    in mesh,
                                    ref matrixCache,
                                    ref bindState,
                                    frameCtx,
                                    ref drawCtx,
                                    useOverlayTransparentBlend: transparentPass,
                                    rebindPerDrawCbSlot,
                                    drawSeq: legacyDrawSeq);
                                drawn = true;
                                if (transparentPass)
                                {
                                    _drawnTransparentsScratch.Add((item, material, compiledPass));
                                }
                            }
                            catch (Exception ex) when (ex is InvalidDataException or NotSupportedException)
                            {
                                bindState = default;
                                bindState.LastLightmapIndex = int.MinValue;
                                if (_warnedPassErrors.Add((item.MaterialKey, compiledPass.Operation.Pass.PassName)))
                                {
                                    Logger.Warning($"Scene shader pass '{compiledPass.Operation.Pass.PassName}' was skipped: {ex.Message}");
                                }
                            }
                        }

                        if (drawn)
                        {
                            rendered.Add(item.ItemIndex);
                        }
                    }
                }

                void DrawTransparentDepthOnly(List<(Scene3DShaderDraw Item, SceneMaterial Material, CompiledPass Pass)> drawnOperations)
                {
                    var bindState = default(PassBindState);
                    bool rebindPerDrawCbSlot = _device.BackendKind != ShaderPreviewBackendKind.Direct3D11;

                    for (int i = 0; i < drawnOperations.Count; i++)
                    {
                        token.ThrowIfCancellationRequested();
                        var (item, material, compiledPass) = drawnOperations[i];
                        var pass = compiledPass.Operation.Pass;
                        bool isMirrored = IsMirroredTransform(item.WorldUnity);
                        var depthPipeline = GetDepthOnlyPipeline(pass, compiledPass.Gpu, frontCounterClockwise: !isMirrored);
                        var mesh = _meshes[item.MeshKey];

                        if (!bindState.HasPipeline || bindState.LastPipeline != depthPipeline)
                        {
                            _device.SetRenderPass(new PreviewRenderPassDesc(
                                ColorTarget: default,
                                DepthTarget: _transparentDepthTexture,
                                Pipeline: depthPipeline,
                                ViewportX: 0,
                                ViewportY: 0,
                                ViewportWidth: width,
                                ViewportHeight: height));
                            bindState.HasPipeline = true;
                            bindState.LastPipeline = depthPipeline;
                        }

                        var topology = compiledPass.HasTessellation ? PreviewPrimitiveTopology.TrianglePatchList : PreviewPrimitiveTopology.TriangleList;
                        if (bindState.LastVertexBuffer != mesh.Vertices || bindState.LastIndexBuffer != mesh.Indices || bindState.LastTopology != topology)
                        {
                            _device.SetGeometry(mesh.Vertices, mesh.Indices, ShaderPreviewRenderer.VertexStride, topology);
                            bindState.LastVertexBuffer = mesh.Vertices;
                            bindState.LastIndexBuffer = mesh.Indices;
                            bindState.LastTopology = topology;
                        }

                        var drawCtx = default(DrawContext);
                        drawCtx.Draw = item;
                        if (!ReferenceEquals(bindState.LastMaterialPass, compiledPass))
                        {
                            EnsureMaterialFrameValues(material, frameCtx);
                            BindCompiledStageResources(material, compiledPass, compiledPass.Vertex, ShaderPreviewProgramKind.Vertex,
                                compiledPass.Gpu.UnusedVertexParameter, view, renderProjection, eye, width, height, time, deltaTime, frameId, frameCtx, in drawCtx, ref bindState);
                            if (compiledPass.Hull != null)
                            {
                                BindCompiledStageResources(material, compiledPass, compiledPass.Hull, ShaderPreviewProgramKind.Hull,
                                    null, view, renderProjection, eye, width, height, time, deltaTime, frameId, frameCtx, in drawCtx, ref bindState);
                            }
                            if (compiledPass.Domain != null)
                            {
                                BindCompiledStageResources(material, compiledPass, compiledPass.Domain, ShaderPreviewProgramKind.Domain,
                                    null, view, renderProjection, eye, width, height, time, deltaTime, frameId, frameCtx, in drawCtx, ref bindState);
                            }
                            if (compiledPass.Geometry != null)
                            {
                                BindCompiledStageResources(material, compiledPass, compiledPass.Geometry, ShaderPreviewProgramKind.Geometry,
                                    null, view, renderProjection, eye, width, height, time, deltaTime, frameId, frameCtx, in drawCtx, ref bindState);
                            }
                            bindState.LastMaterialPass = compiledPass;
                        }

                        if (compiledPass.Vertex.PerDrawBuffers.Length > 0
                            || (compiledPass.Hull?.PerDrawBuffers.Length > 0)
                            || (compiledPass.Domain?.PerDrawBuffers.Length > 0)
                            || (compiledPass.Geometry?.PerDrawBuffers.Length > 0))
                        {
                            var matrixCache = new DrawMatrixCache
                            {
                                World = item.WorldUnity,
                                IsMirrored = isMirrored
                            };
                            long transDepthDrawSeq = ++_drawSeq;
                            if (compiledPass.Vertex.PerDrawBuffers.Length > 0)
                            {
                                UpdateStagePerDrawBuffers(compiledPass.Vertex, ShaderPreviewProgramKind.Vertex,
                                    ref matrixCache, view, renderProjection, rebindPerDrawCbSlot, frameCtx, ref drawCtx, material.IsLinear, ref bindState, transDepthDrawSeq);
                            }
                            if (compiledPass.Hull is { PerDrawBuffers.Length: > 0 } hs)
                            {
                                UpdateStagePerDrawBuffers(hs, ShaderPreviewProgramKind.Hull,
                                    ref matrixCache, view, renderProjection, rebindPerDrawCbSlot, frameCtx, ref drawCtx, material.IsLinear, ref bindState, transDepthDrawSeq);
                            }
                            if (compiledPass.Domain is { PerDrawBuffers.Length: > 0 } ds)
                            {
                                UpdateStagePerDrawBuffers(ds, ShaderPreviewProgramKind.Domain,
                                    ref matrixCache, view, renderProjection, rebindPerDrawCbSlot, frameCtx, ref drawCtx, material.IsLinear, ref bindState, transDepthDrawSeq);
                            }
                            if (compiledPass.Geometry is { PerDrawBuffers.Length: > 0 } gs)
                            {
                                UpdateStagePerDrawBuffers(gs, ShaderPreviewProgramKind.Geometry,
                                    ref matrixCache, view, renderProjection, rebindPerDrawCbSlot, frameCtx, ref drawCtx, material.IsLinear, ref bindState, transDepthDrawSeq);
                            }
                        }

                        _device.DrawIndexed(mesh.Count);
                    }
                }
            }
        }

        private ReadOnlySpan<Half> ReadRawHdrPixelsView(GpuTextureHandle colorTarget, int width, int height)
        {
            int halfCount = checked(width * height * 4);
            if (_device is D3D11PreviewDevice d3d11)
            {
                if (_hdrReadbackScratch == null || _hdrReadbackScratch.Length < halfCount)
                {
                    _hdrReadbackScratch = new Half[halfCount];
                }
                var span = _hdrReadbackScratch.AsSpan(0, halfCount);
                d3d11.ReadPixelsInto(colorTarget, width, height, PreviewTextureFormat.Rgba16Float, MemoryMarshal.AsBytes(span));
                return span;
            }

            var bytes = _device.ReadPixels(colorTarget, width, height, PreviewTextureFormat.Rgba16Float);
            return MemoryMarshal.Cast<byte, Half>(bytes);
        }

        private Half[] ReadRawHdrPixelsCopy(GpuTextureHandle colorTarget, int width, int height)
        {
            int halfCount = checked(width * height * 4);
            var copy = new Half[halfCount];
            if (_device is D3D11PreviewDevice d3d11)
            {
                d3d11.ReadPixelsInto(colorTarget, width, height, PreviewTextureFormat.Rgba16Float, MemoryMarshal.AsBytes(copy.AsSpan()));
                return copy;
            }

            var bytes = _device.ReadPixels(colorTarget, width, height, PreviewTextureFormat.Rgba16Float);
            MemoryMarshal.Cast<byte, Half>(bytes).CopyTo(copy);
            return copy;
        }

        private byte[] ReadHdrColorPixels(
            GpuTextureHandle colorTarget,
            int width,
            int height,
            bool transparent,
            float[]? unblendedDepth = null)
        {
            var hdr = ReadRawHdrPixelsView(colorTarget, width, height);
            return ResolveHdrToRgba8(hdr, checked(width * height), transparent, unblendedDepth);
        }

        private float[] ReadDepthPixels(GpuTextureHandle depthTarget, int width, int height)
        {
            float[] depth;
            if (_device is D3D11PreviewDevice d3d11)
            {
                depth = new float[checked(width * height)];
                d3d11.ReadPixelsInto(depthTarget, width, height, PreviewTextureFormat.Depth32Float, MemoryMarshal.AsBytes(depth.AsSpan()));
            }
            else
            {
                var depthBytes = _device.ReadPixels(depthTarget, width, height, PreviewTextureFormat.Depth32Float);
                depth = MemoryMarshal.Cast<byte, float>(depthBytes).ToArray();
            }

            for (int i = 0; i < depth.Length; i++)
            {
                float rev = depth[i];
                depth[i] = float.IsFinite(rev) ? Math.Clamp(1f - rev, 0f, 1f) : 1f;
            }

            return depth;
        }

        private SharedFrameValuesEntry GetOrCreateSharedFrameValues(
            bool isLinear,
            IReadOnlySet<string> cameraTextures,
            IReadOnlySet<string>? grabTextures)
        {
            string key;
            string[] names;
            if (cameraTextures.Count == 0 && (grabTextures == null || grabTextures.Count == 0))
            {
                key = isLinear ? "L" : "G";
                names = Array.Empty<string>();
            }
            else
            {
                var set = new HashSet<string>(cameraTextures, StringComparer.Ordinal);
                if (grabTextures != null)
                {
                    set.UnionWith(grabTextures);
                }
                names = set.ToArray();
                Array.Sort(names, StringComparer.Ordinal);
                key = (isLinear ? "L\0" : "G\0") + string.Join('\0', names);
            }

            if (!_sharedFrameValues.TryGetValue(key, out var entry))
            {
                var values = new Dictionary<string, NumericsVector4>(64 + names.Length * 2, StringComparer.Ordinal);
                PopulateLegacyFrameValuesFromNames(values, names, isLinear, ProbeTargetSize, ProbeTargetSize,
                    ShaderPreviewCamera.Near, ShaderPreviewCamera.Far, sceneLighting: null);
                entry = new SharedFrameValuesEntry(isLinear, names, values);
                _sharedFrameValues.Add(key, entry);
            }

            return entry;
        }

        private static void PopulateLegacyFrameValues(
            Dictionary<string, NumericsVector4> values,
            ShaderPreviewScene scene,
            bool isLinear,
            int width,
            int height,
            float near,
            float far,
            Scene3DEffectiveLighting? sceneLighting,
            IReadOnlySet<string>? grabTextures = null)
        {
            var screen = new NumericsVector4(width, height, 1f + 1f / width, 1f + 1f / height);
            values["_ScreenParams"] = screen;
            values["_ScaledScreenParams"] = screen;
            values["_ScreenSize"] = new NumericsVector4(width, height, 1f / width, 1f / height);
            values["_ProjectionParams"] = new NumericsVector4(-1f, near, far, 1f / far);
            values["_ZBufferParams"] = ReversedDepthParameters(near, far);
            foreach (string name in scene.CameraTextures)
            {
                values[name + "_TexelSize"] = new NumericsVector4(1f / width, 1f / height, width, height);
                values[name + "_ST"] = new NumericsVector4(1f, 1f, 0f, 0f);
            }
            if (grabTextures != null)
            {
                foreach (string name in grabTextures)
                {
                    values[name + "_TexelSize"] = new NumericsVector4(1f / width, 1f / height, width, height);
                    values[name + "_ST"] = new NumericsVector4(1f, 1f, 0f, 0f);
                }
            }

            if (sceneLighting != null)
            {
                ApplyLegacyDynamicLightingValues(values, sceneLighting, isLinear);
            }
            else
            {
                for (int i = 0; i < DynamicLightingKeys.Length; i++)
                {
                    values.Remove(DynamicLightingKeys[i]);
                }
            }
        }

        private static void PopulateLegacyFrameValuesFromNames(
            Dictionary<string, NumericsVector4> values,
            string[] cameraAndGrabTextures,
            bool isLinear,
            int width,
            int height,
            float near,
            float far,
            Scene3DEffectiveLighting? sceneLighting)
        {
            var screen = new NumericsVector4(width, height, 1f + 1f / width, 1f + 1f / height);
            values["_ScreenParams"] = screen;
            values["_ScaledScreenParams"] = screen;
            values["_ScreenSize"] = new NumericsVector4(width, height, 1f / width, 1f / height);
            values["_ProjectionParams"] = new NumericsVector4(-1f, near, far, 1f / far);
            values["_ZBufferParams"] = ReversedDepthParameters(near, far);
            for (int i = 0; i < cameraAndGrabTextures.Length; i++)
            {
                string name = cameraAndGrabTextures[i];
                values[name + "_TexelSize"] = new NumericsVector4(1f / width, 1f / height, width, height);
                values[name + "_ST"] = new NumericsVector4(1f, 1f, 0f, 0f);
            }

            if (sceneLighting != null)
            {
                ApplyLegacyDynamicLightingValues(values, sceneLighting, isLinear);
            }
            else
            {
                for (int i = 0; i < DynamicLightingKeys.Length; i++)
                {
                    values.Remove(DynamicLightingKeys[i]);
                }
            }
        }

        private static void PopulateUnifiedFrameValuesFromNames(
            Dictionary<string, NumericsVector4> values,
            string[] cameraAndGrabTextures,
            bool isLinear,
            SceneFrameContext frameCtx)
        {
            int width = frameCtx.Width;
            int height = frameCtx.Height;
            var screen = new NumericsVector4(width, height, 1f + 1f / width, 1f + 1f / height);
            values["_ScreenParams"] = screen;
            values["_ScaledScreenParams"] = screen;
            values["_ScreenSize"] = new NumericsVector4(width, height, 1f / width, 1f / height);
            values["_ProjectionParams"] = new NumericsVector4(-1f, frameCtx.Near, frameCtx.Far, 1f / frameCtx.Far);
            values["_ZBufferParams"] = ReversedDepthParameters(frameCtx.Near, frameCtx.Far);
            for (int i = 0; i < cameraAndGrabTextures.Length; i++)
            {
                string name = cameraAndGrabTextures[i];
                values[name + "_TexelSize"] = new NumericsVector4(1f / width, 1f / height, width, height);
                values[name + "_ST"] = new NumericsVector4(1f, 1f, 0f, 0f);
            }

            var mainColor = isLinear ? frameCtx.MainLightColorLinear : frameCtx.MainLightColorGamma;
            var mainInfo = frameCtx.SceneLighting?.MainLightInfo;
            values["_MainLightPosition"] = new NumericsVector4(frameCtx.MainLightDirLH, 0f);
            values["_MainLightColor"] = new NumericsVector4(mainColor, mainInfo?.IsSubtractive == true ? 0f : 1f);
            var mainOcc = mainInfo != null && mainInfo.OcclusionMaskChannel >= 0 && mainInfo.OcclusionProbeChannels != NumericsVector4.Zero
                ? mainInfo.OcclusionProbeChannels
                : UrpRenderPipelineProvider.DefaultOcclusionProbeChannel;
            values["_MainLightOcclusionProbes"] = mainOcc;
            values["_MainLightOcclusionProbesChannel"] = mainOcc;
            values["_WorldSpaceLightPos0"] = new NumericsVector4(frameCtx.MainLightDirLH, 0f);
            values["_LightColor0"] = new NumericsVector4(mainColor, 1f);

            // Real L2/Trilight/Flat/Studio SH
            var sh = frameCtx.AmbientSh;
            values["unity_SHAr"] = sh.ShAr;
            values["unity_SHAg"] = sh.ShAg;
            values["unity_SHAb"] = sh.ShAb;
            values["unity_SHBr"] = sh.ShBr;
            values["unity_SHBg"] = sh.ShBg;
            values["unity_SHBb"] = sh.ShBb;
            values["unity_SHC"] = sh.ShC;

            var skyUniform = isLinear ? frameCtx.AmbientSkyLinear : ToSrgbVector(frameCtx.AmbientSkyLinear);
            var eqUniform = isLinear ? frameCtx.AmbientEquatorLinear : ToSrgbVector(frameCtx.AmbientEquatorLinear);
            var gndUniform = isLinear ? frameCtx.AmbientGroundLinear : ToSrgbVector(frameCtx.AmbientGroundLinear);
            values["unity_AmbientSky"] = new NumericsVector4(skyUniform, 1f);
            values["unity_AmbientEquator"] = new NumericsVector4(eqUniform, 1f);
            values["unity_AmbientGround"] = new NumericsVector4(gndUniform, 1f);
            values["glstate_lightmodel_ambient"] = new NumericsVector4(eqUniform, 1f);
            values["UNITY_LIGHTMODEL_AMBIENT"] = new NumericsVector4(eqUniform, 1f);
            values["_GlossyEnvironmentColor"] = new NumericsVector4(frameCtx.AmbientEquatorLinear, 1f);
            values["glossyEnvironmentColor"] = new NumericsVector4(frameCtx.AmbientEquatorLinear, 1f);
            values["unity_IndirectSpecColor"] = new NumericsVector4(frameCtx.AmbientEquatorLinear, 1f);

            // Fog
            values["unity_FogParams"] = isLinear ? frameCtx.FogParamsLinear : frameCtx.FogParamsGamma;
            values["unity_FogColor"] = isLinear ? frameCtx.FogColorLinear : frameCtx.FogColorGamma;

            // Main light shadows & single-cascade split sphere
            var ps = frameCtx.PackedShadows;
            values["_MainLightShadowParams"] = frameCtx.ShadowActive ? ps.ShadowParams : NumericsVector4.Zero;
            values["_MainLightShadowmapSize"] = ps.ShadowmapSize;
            values["_MainLightShadowOffset0"] = ps.ShadowOffset0;
            values["_MainLightShadowOffset1"] = ps.ShadowOffset1;
            values["_MainLightShadowOffset2"] = ps.ShadowOffset2;
            values["_MainLightShadowOffset3"] = ps.ShadowOffset3;
            values["_CascadeShadowSplitSpheres0"] = ps.CascadeSplitSphere0;
            values["_CascadeShadowSplitSpheres1"] = ps.CascadeSplitSphere1;
            values["_CascadeShadowSplitSpheres2"] = ps.CascadeSplitSphere2;
            values["_CascadeShadowSplitSpheres3"] = ps.CascadeSplitSphere3;
            values["_CascadeShadowSplitSphereRadii"] = ps.CascadeSplitSphereRadii;

            // Built-in shadow data: _LightShadowData.x = 1 - shadowStrength
            float biShadowUnshadowed = frameCtx.ShadowActive ? Math.Clamp(1f - frameCtx.MainLightShadowStrength, 0f, 1f) : 1f;
            values["_LightShadowData"] = new NumericsVector4(biShadowUnshadowed, 0f, 0f, 0f);
            values["unity_ShadowFadeCenterAndType"] = NumericsVector4.Zero;
            values["_LightSplitsNear"] = new NumericsVector4(frameCtx.Near, frameCtx.Far, frameCtx.Far, frameCtx.Far);
            values["_LightSplitsFar"] = new NumericsVector4(frameCtx.Far, 0f, 0f, 0f);
            if (frameCtx.SceneLighting?.Environment is { HasRenderSettings: true } env)
            {
                var sub = isLinear ? SrgbVectorToLinear(env.SubtractiveShadowColor) : env.SubtractiveShadowColor;
                values["_SubtractiveShadowColor"] = new NumericsVector4(sub, 1f);
            }
            else
            {
                values.Remove("_SubtractiveShadowColor");
            }

            // Additional lights count + Forward+ params
            values["_AdditionalLightsCount"] = new NumericsVector4(
                Math.Min(frameCtx.PackedAdditionalLinear.Count, UrpRenderPipelineProvider.MaxPerObjectAdditionalLights), 0f, 0f, 0f);
            values["_FPParams0"] = frameCtx.PackedAdditionalLinear.FpParams0;
            values["_FPParams1"] = frameCtx.PackedAdditionalLinear.FpParams1;
            values["_FPParams2"] = frameCtx.PackedAdditionalLinear.FpParams2;

            // Default environment SpecCube HDR (per-draw probe overrides via PerDrawVectorKind.SpecCube0Hdr when declared per-draw)
            values["unity_SpecCube0_HDR"] = isLinear ? frameCtx.DefaultSpecCubeHdrLinear : frameCtx.DefaultSpecCubeHdrGamma;
            values["_GlossyEnvironmentCubeMap_HDR"] = isLinear ? frameCtx.DefaultSpecCubeHdrLinear : frameCtx.DefaultSpecCubeHdrGamma;
        }

        private static void ApplyLegacyDynamicLightingValues(
            Dictionary<string, NumericsVector4> values,
            Scene3DEffectiveLighting lighting,
            bool isLinear)
        {
            var keyDirUnity = NormalizeDirectionOrDefault(
                new NumericsVector3(-lighting.KeyLightDirection.X, lighting.KeyLightDirection.Y, lighting.KeyLightDirection.Z),
                NumericsVector3.Normalize(new NumericsVector3(-0.50f, 0.78f, 0.38f)));
            var fillDirUnity = NormalizeDirectionOrDefault(
                new NumericsVector3(-lighting.FillLightDirection.X, lighting.FillLightDirection.Y, lighting.FillLightDirection.Z),
                NumericsVector3.Normalize(new NumericsVector3(0.62f, 0.45f, -0.58f)));

            float keyScale = lighting.UsingSceneLights ? 1f : 0.55f;
            var mainLightColor = SanitizeColor(lighting.KeyLightColor * keyScale, maxChannel: 4f);
            var fillColor = SanitizeColor(lighting.FillLightColor * 0.55f, maxChannel: 2f);
            var ambient = SanitizeColor(lighting.AmbientColor, maxChannel: 2f);

            var skyLinear = ambient * new NumericsVector3(1.05f, 1.15f, 1.32f);
            var groundLinear = ambient * new NumericsVector3(0.55f, 0.52f, 0.48f);
            var equatorLinear = (skyLinear + groundLinear) * 0.5f;
            var shL0 = equatorLinear;
            var shL1Y = (skyLinear - groundLinear) * 0.5f;
            var fillSh = fillColor * 0.18f;

            values["_MainLightPosition"] = new NumericsVector4(keyDirUnity, 0f);
            values["_MainLightColor"] = new NumericsVector4(mainLightColor, 1f);
            values["_WorldSpaceLightPos0"] = new NumericsVector4(keyDirUnity, 0f);
            values["_LightColor0"] = new NumericsVector4(mainLightColor, 1f);

            values["unity_SHAr"] = new NumericsVector4(fillDirUnity.X * fillSh.X, shL1Y.X + fillDirUnity.Y * fillSh.X, fillDirUnity.Z * fillSh.X, shL0.X + fillSh.X);
            values["unity_SHAg"] = new NumericsVector4(fillDirUnity.X * fillSh.Y, shL1Y.Y + fillDirUnity.Y * fillSh.Y, fillDirUnity.Z * fillSh.Y, shL0.Y + fillSh.Y);
            values["unity_SHAb"] = new NumericsVector4(fillDirUnity.X * fillSh.Z, shL1Y.Z + fillDirUnity.Y * fillSh.Z, fillDirUnity.Z * fillSh.Z, shL0.Z + fillSh.Z);
            values["unity_SHBr"] = NumericsVector4.Zero;
            values["unity_SHBg"] = NumericsVector4.Zero;
            values["unity_SHBb"] = NumericsVector4.Zero;
            values["unity_SHC"] = NumericsVector4.Zero;

            var skyUniform = isLinear ? skyLinear : ToSrgbVector(skyLinear);
            var equatorUniform = isLinear ? equatorLinear : ToSrgbVector(equatorLinear);
            var groundUniform = isLinear ? groundLinear : ToSrgbVector(groundLinear);

            values["unity_AmbientSky"] = new NumericsVector4(skyUniform, 1f);
            values["unity_AmbientEquator"] = new NumericsVector4(equatorUniform, 1f);
            values["unity_AmbientGround"] = new NumericsVector4(groundUniform, 1f);
            values["glstate_lightmodel_ambient"] = new NumericsVector4(equatorUniform, 1f);
            values["UNITY_LIGHTMODEL_AMBIENT"] = new NumericsVector4(equatorUniform, 1f);
            values["_GlossyEnvironmentColor"] = new NumericsVector4(equatorLinear, 1f);
            values["glossyEnvironmentColor"] = new NumericsVector4(equatorLinear, 1f);
            values["unity_IndirectSpecColor"] = new NumericsVector4(equatorLinear, 1f);
        }

        private static NumericsVector3 NormalizeDirectionOrDefault(NumericsVector3 dir, NumericsVector3 fallback)
        {
            float lenSq = dir.LengthSquared();
            if (!float.IsFinite(lenSq) || lenSq <= 1e-8f)
            {
                return fallback;
            }
            return dir / MathF.Sqrt(lenSq);
        }

        private static NumericsVector3 SanitizeColor(NumericsVector3 color, float maxChannel) => new(
            float.IsFinite(color.X) ? Math.Clamp(color.X, 0f, maxChannel) : 0f,
            float.IsFinite(color.Y) ? Math.Clamp(color.Y, 0f, maxChannel) : 0f,
            float.IsFinite(color.Z) ? Math.Clamp(color.Z, 0f, maxChannel) : 0f);

        private static NumericsVector3 ToSrgbVector(NumericsVector3 linear) => new(
            LinearToSrgbChannel(linear.X),
            LinearToSrgbChannel(linear.Y),
            LinearToSrgbChannel(linear.Z));

        private static void EnsureMaterialFrameValues(SceneMaterial material, SceneFrameContext frameCtx)
        {
            var shared = material.SharedFrameValues;
            bool unified = frameCtx.Options.UnifiedMode;
            if (shared.LastUpdatedFrameId != frameCtx.FrameId || shared.LastUnifiedMode != unified)
            {
                shared.LastUpdatedFrameId = frameCtx.FrameId;
                shared.LastUnifiedMode = unified;
                if (unified)
                {
                    PopulateUnifiedFrameValuesFromNames(shared.Values, shared.CameraAndGrabTextures, shared.IsLinear, frameCtx);
                }
                else
                {
                    PopulateLegacyFrameValuesFromNames(shared.Values, shared.CameraAndGrabTextures, shared.IsLinear,
                        frameCtx.Width, frameCtx.Height, frameCtx.Near, frameCtx.Far, frameCtx.SceneLighting);
                }
            }

            if (!material.HasOwnPassValues || material.LastFrameValuesId == frameCtx.FrameId)
            {
                return;
            }

            material.LastFrameValuesId = frameCtx.FrameId;
            for (int i = 0; i < material.Passes.Length; i++)
            {
                var compiledPass = material.Passes[i];
                if (compiledPass.OwnValuesTarget is { } ownTarget)
                {
                    ownTarget.Clear();
                    foreach (var (k, v) in shared.Values)
                    {
                        ownTarget[k] = v;
                    }
                    if (compiledPass.Operation.Values is { Count: > 0 } ownValues)
                    {
                        foreach (var (vName, vVal) in ownValues)
                        {
                            ownTarget[vName] = vVal;
                        }
                    }
                }
            }
        }

        private void DrawRealObject(
            GpuTextureHandle colorTarget,
            SceneMaterial material,
            CompiledPass compiledPass,
            in SceneMesh mesh,
            ref DrawMatrixCache matrixCache,
            ref PassBindState bindState,
            SceneFrameContext frameCtx,
            ref DrawContext drawCtx,
            bool useOverlayTransparentBlend,
            bool rebindPerDrawCbSlot,
            GpuTextureHandle secondaryColorTarget = default,
            IReadOnlyList<GpuTextureHandle>? additionalColorTargets = null,
            long drawSeq = 0, bool depthOnly = false)
        {
            var pass = compiledPass.Operation.Pass;
            bool frontCounterClockwise = !matrixCache.IsMirrored;
            var pipeline = depthOnly ? GetHdrpDepthPipeline(compiledPass, frontCounterClockwise) : useOverlayTransparentBlend
                ? GetTransparentPipeline(pass, compiledPass.Gpu, frontCounterClockwise)
                : GetOpaquePipeline(pass, compiledPass.Gpu, frontCounterClockwise);
            bool bindFragment = !depthOnly || compiledPass.DepthNeedsFragment;
            byte stencilRef = pass.State.Stencil?.Reference ?? 0;

            if (!bindState.HasPipeline || bindState.LastPipeline != pipeline || bindState.LastStencilRef != stencilRef)
            {
                _device.SetRenderPass(new PreviewRenderPassDesc(
                    ColorTarget: colorTarget,
                    DepthTarget: _depthTexture,
                    Pipeline: pipeline,
                    ViewportX: 0,
                    ViewportY: 0,
                    ViewportWidth: frameCtx.Width,
                    ViewportHeight: frameCtx.Height,
                    StencilReference: stencilRef,
                    SecondaryColorTarget: secondaryColorTarget,
                    AdditionalColorTargets: additionalColorTargets));
                bindState.HasPipeline = true;
                bindState.LastPipeline = pipeline;
                bindState.LastStencilRef = stencilRef;
            }

            var topology = compiledPass.HasTessellation ? PreviewPrimitiveTopology.TrianglePatchList : PreviewPrimitiveTopology.TriangleList;
            if (bindState.LastVertexBuffer != mesh.Vertices || bindState.LastIndexBuffer != mesh.Indices || bindState.LastTopology != topology)
            {
                _device.SetGeometry(mesh.Vertices, mesh.Indices, ShaderPreviewRenderer.VertexStride, topology);
                bindState.LastVertexBuffer = mesh.Vertices;
                bindState.LastIndexBuffer = mesh.Indices;
                bindState.LastTopology = topology;
            }

            int effectiveLmIdx = drawCtx.Lightmap?.Index ?? -1;
            if (!ReferenceEquals(bindState.LastMaterialPass, compiledPass))
            {
                EnsureMaterialFrameValues(material, frameCtx);

                BindCompiledStageResources(material, compiledPass, compiledPass.Vertex, ShaderPreviewProgramKind.Vertex,
                    compiledPass.Gpu.UnusedVertexParameter, frameCtx.View, frameCtx.RenderProjection, frameCtx.Eye,
                    frameCtx.Width, frameCtx.Height, frameCtx.Time, frameCtx.DeltaTime, frameCtx.FrameId, frameCtx, in drawCtx, ref bindState);
                if (bindFragment)
                    BindCompiledStageResources(material, compiledPass, compiledPass.Fragment, ShaderPreviewProgramKind.Pixel,
                    unusedVertexParameter: null, frameCtx.View, frameCtx.RenderProjection, frameCtx.Eye,
                    frameCtx.Width, frameCtx.Height, frameCtx.Time, frameCtx.DeltaTime, frameCtx.FrameId, frameCtx, in drawCtx, ref bindState);
                if (compiledPass.Geometry != null)
                {
                    BindCompiledStageResources(material, compiledPass, compiledPass.Geometry, ShaderPreviewProgramKind.Geometry,
                        null, frameCtx.View, frameCtx.RenderProjection, frameCtx.Eye,
                        frameCtx.Width, frameCtx.Height, frameCtx.Time, frameCtx.DeltaTime, frameCtx.FrameId, frameCtx, in drawCtx, ref bindState);
                }
                if (compiledPass.Hull != null)
                {
                    BindCompiledStageResources(material, compiledPass, compiledPass.Hull, ShaderPreviewProgramKind.Hull,
                        null, frameCtx.View, frameCtx.RenderProjection, frameCtx.Eye,
                        frameCtx.Width, frameCtx.Height, frameCtx.Time, frameCtx.DeltaTime, frameCtx.FrameId, frameCtx, in drawCtx, ref bindState);
                }
                if (compiledPass.Domain != null)
                {
                    BindCompiledStageResources(material, compiledPass, compiledPass.Domain, ShaderPreviewProgramKind.Domain,
                        null, frameCtx.View, frameCtx.RenderProjection, frameCtx.Eye,
                        frameCtx.Width, frameCtx.Height, frameCtx.Time, frameCtx.DeltaTime, frameCtx.FrameId, frameCtx, in drawCtx, ref bindState);
                }
                bindState.LastMaterialPass = compiledPass;
                bindState.LastLightmapIndex = effectiveLmIdx;
                bindState.LastSpecCubeImage = drawCtx.SpecCube.Image;
            }
            else if (compiledPass.UsesDynamicPerDrawTextures
                && (bindState.LastLightmapIndex != effectiveLmIdx || bindState.LastSpecCubeImage != drawCtx.SpecCube.Image))
            {
                RebindDynamicPerDrawTextures(compiledPass.Vertex, ShaderPreviewProgramKind.Vertex, frameCtx, in drawCtx);
                if (bindFragment)
                    RebindDynamicPerDrawTextures(compiledPass.Fragment, ShaderPreviewProgramKind.Pixel, frameCtx, in drawCtx);
                if (compiledPass.Geometry != null) RebindDynamicPerDrawTextures(compiledPass.Geometry, ShaderPreviewProgramKind.Geometry, frameCtx, in drawCtx);
                if (compiledPass.Hull != null) RebindDynamicPerDrawTextures(compiledPass.Hull, ShaderPreviewProgramKind.Hull, frameCtx, in drawCtx);
                if (compiledPass.Domain != null) RebindDynamicPerDrawTextures(compiledPass.Domain, ShaderPreviewProgramKind.Domain, frameCtx, in drawCtx);
                bindState.LastLightmapIndex = effectiveLmIdx;
                bindState.LastSpecCubeImage = drawCtx.SpecCube.Image;
            }

            if (compiledPass.Vertex.PerDrawBuffers.Length > 0)
            {
                UpdateStagePerDrawBuffers(compiledPass.Vertex, ShaderPreviewProgramKind.Vertex,
                    ref matrixCache, frameCtx.View, frameCtx.RenderProjection, rebindPerDrawCbSlot, frameCtx, ref drawCtx, material.IsLinear, ref bindState, drawSeq);
            }
            if (bindFragment && compiledPass.Fragment.PerDrawBuffers.Length > 0)
            {
                UpdateStagePerDrawBuffers(compiledPass.Fragment, ShaderPreviewProgramKind.Pixel,
                    ref matrixCache, frameCtx.View, frameCtx.RenderProjection, rebindPerDrawCbSlot, frameCtx, ref drawCtx, material.IsLinear, ref bindState, drawSeq);
            }
            if (compiledPass.Geometry is { PerDrawBuffers.Length: > 0 } gs)
            {
                UpdateStagePerDrawBuffers(gs, ShaderPreviewProgramKind.Geometry,
                    ref matrixCache, frameCtx.View, frameCtx.RenderProjection, rebindPerDrawCbSlot, frameCtx, ref drawCtx, material.IsLinear, ref bindState, drawSeq);
            }
            if (compiledPass.Hull is { PerDrawBuffers.Length: > 0 } hs)
            {
                UpdateStagePerDrawBuffers(hs, ShaderPreviewProgramKind.Hull,
                    ref matrixCache, frameCtx.View, frameCtx.RenderProjection, rebindPerDrawCbSlot, frameCtx, ref drawCtx, material.IsLinear, ref bindState, drawSeq);
            }
            if (compiledPass.Domain is { PerDrawBuffers.Length: > 0 } ds)
            {
                UpdateStagePerDrawBuffers(ds, ShaderPreviewProgramKind.Domain,
                    ref matrixCache, frameCtx.View, frameCtx.RenderProjection, rebindPerDrawCbSlot, frameCtx, ref drawCtx, material.IsLinear, ref bindState, drawSeq);
            }

            _device.DrawIndexed(mesh.Count);
        }

        private GpuGraphicsPipelineHandle GetOpaquePipeline(LegacyShaderPreviewPass pass, SceneGpuPass gpu, bool frontCounterClockwise)
        {
            if (frontCounterClockwise)
            {
                return gpu.Pipeline;
            }

            if (_mirroredOpaquePipelines.TryGetValue(pass, out var cached))
            {
                return cached;
            }

            var pipeline = GetOrCreateGraphicsPipeline(pass.Vertex, pass.Fragment, pass.State, gpu.VertexAttributes,
                depthOnly: false, frontCounterClockwise: false,
                geometry: pass.Geometry, hull: pass.Hull, domain: pass.Domain,
                targetFormats: gpu.ColorTargetFormats);
            _mirroredOpaquePipelines.Add(pass, pipeline);
            return pipeline;
        }

        private GpuGraphicsPipelineHandle GetTransparentPipeline(LegacyShaderPreviewPass pass, SceneGpuPass gpu, bool frontCounterClockwise)
        {
            var cache = frontCounterClockwise ? _transparentPipelines : _mirroredTransparentPipelines;
            if (cache.TryGetValue(pass, out var cached))
            {
                return cached;
            }

            var adjusted = AdjustTransparentOverlayBlend(pass.State);
            var pipeline = frontCounterClockwise && adjusted == pass.State
                ? gpu.Pipeline
                : GetOrCreateGraphicsPipeline(pass.Vertex, pass.Fragment, adjusted, gpu.VertexAttributes,
                    depthOnly: false, frontCounterClockwise: frontCounterClockwise,
                    geometry: pass.Geometry, hull: pass.Hull, domain: pass.Domain,
                    targetFormats: gpu.ColorTargetFormats);
            cache.Add(pass, pipeline);
            return pipeline;
        }

        private GpuGraphicsPipelineHandle GetForwardAddPipeline(LegacyShaderPreviewPass pass, SceneGpuPass gpu, bool frontCounterClockwise)
        {
            var key = (pass, frontCounterClockwise);
            if (_forwardAddPipelines.TryGetValue(key, out var cached))
            {
                return cached;
            }

            var state = pass.State with
            {
                ZWrite = false,
                ZTest = ShaderPreviewDepth.LEqual,
                Blend = true,
                Source = HasColorBlending(pass.State) ? pass.State.Source : ShaderPreviewBlend.One,
                Destination = HasColorBlending(pass.State) ? pass.State.Destination : ShaderPreviewBlend.One,
                Operation = ShaderPreviewBlendOp.Add
            };
            var pipeline = GetOrCreateGraphicsPipeline(pass.Vertex, pass.Fragment, state, gpu.VertexAttributes,
                depthOnly: false, frontCounterClockwise: frontCounterClockwise,
                geometry: pass.Geometry, hull: pass.Hull, domain: pass.Domain);
            _forwardAddPipelines.Add(key, pipeline);
            return pipeline;
        }

        private GpuGraphicsPipelineHandle GetDepthOnlyPipeline(LegacyShaderPreviewPass pass, SceneGpuPass gpu, bool frontCounterClockwise)
        {
            var cache = frontCounterClockwise ? _depthOnlyPipelines : _mirroredDepthOnlyPipelines;
            if (cache.TryGetValue(pass, out var cached))
            {
                return cached;
            }

            var depthState = new ShaderPreviewState
            {
                Cull = pass.State.Cull,
                ZWrite = true,
                ZTest = ShaderPreviewDepth.LEqual,
                ZClip = pass.State.ZClip,
                OffsetFactor = pass.State.OffsetFactor,
                OffsetUnits = pass.State.OffsetUnits
            };
            var pipeline = GetOrCreateGraphicsPipeline(pass.Vertex, fragment: null, depthState, gpu.VertexAttributes,
                depthOnly: true, frontCounterClockwise: frontCounterClockwise,
                geometry: pass.Geometry, hull: pass.Hull, domain: pass.Domain);
            cache.Add(pass, pipeline);
            return pipeline;
        }

        private void SetConstantBufferTracked(
            ref PassBindState bindState,
            bool trackBindState,
            ShaderPreviewProgramKind kind,
            int slot,
            GpuBufferHandle handle,
            bool forceRebind = false)
        {
            if (trackBindState && _device.BackendKind == ShaderPreviewBackendKind.Direct3D11)
            {
                int id = handle.Id;
                if (kind == ShaderPreviewProgramKind.Vertex && (uint)slot < 16u)
                {
                    if (!forceRebind && bindState.LastVsCbIds[slot] == id)
                    {
                        return;
                    }
                    bindState.LastVsCbIds[slot] = id;
                }
                else if (kind == ShaderPreviewProgramKind.Pixel && (uint)slot < 16u)
                {
                    if (!forceRebind && bindState.LastPsCbIds[slot] == id)
                    {
                        return;
                    }
                    bindState.LastPsCbIds[slot] = id;
                }
            }
            _device.SetConstantBuffer(kind, slot, handle);
        }

        private static void PackConstantBufferForFrame(
            Span<byte> dest,
            CompiledConstantBuffer cb,
            ShaderPreviewScene scene,
            ShaderPreviewDraw frameDraw,
            NumericsMatrix4x4 view,
            NumericsMatrix4x4 projection,
            NumericsVector3 eye,
            int width,
            int height,
            IReadOnlySet<string> activeCaptures,
            float time,
            float deltaTime,
            SceneFrameContext frameCtx,
            ShaderPreviewParameter? unusedVertexParameter)
        {
            PackConstantBufferForFrameCore(dest, cb.Buffer, cb.UnifiedBindBuffer, cb.FramePatches, scene, frameDraw,
                view, projection, eye, width, height, activeCaptures, time, deltaTime, frameCtx, unusedVertexParameter);
        }

        private static void PackConstantBufferForFrameCore(
            Span<byte> dest,
            ShaderPreviewBuffer buffer,
            ShaderPreviewBuffer? unifiedBindBuffer,
            FramePatchSlot[]? framePatches,
            ShaderPreviewScene scene,
            ShaderPreviewDraw frameDraw,
            NumericsMatrix4x4 view,
            NumericsMatrix4x4 projection,
            NumericsVector3 eye,
            int width,
            int height,
            IReadOnlySet<string> activeCaptures,
            float time,
            float deltaTime,
            SceneFrameContext frameCtx,
            ShaderPreviewParameter? unusedVertexParameter)
        {
            bool unified = frameCtx.Options.UnifiedMode;
            var targetBuffer = unified && unifiedBindBuffer != null ? unifiedBindBuffer : buffer;
            if (targetBuffer.Parameters.Length > 0)
            {
                ShaderPreviewService.BindConstantsInto(
                    dest,
                    scene,
                    frameDraw,
                    targetBuffer,
                    view,
                    projection,
                    eye,
                    width,
                    height,
                    activeCaptures,
                    time,
                    deltaTime,
                    null,
                    null,
                    null,
                    null,
                    unusedVertexParameter);
            }
            else
            {
                dest.Clear();
            }

            if (unified && framePatches is { Length: > 0 })
            {
                ApplyFramePatches(dest, framePatches, frameCtx);
            }
        }

        private void BindCompiledStageResources(
            SceneMaterial material,
            CompiledPass compiledPass,
            CompiledStage stage,
            ShaderPreviewProgramKind kind,
            ShaderPreviewParameter? unusedVertexParameter,
            NumericsMatrix4x4 view,
            NumericsMatrix4x4 projection,
            NumericsVector3 eye,
            int width,
            int height,
            float time,
            float deltaTime,
            long frameId,
            SceneFrameContext frameCtx,
            in DrawContext drawCtx)
        {
            var unusedBindState = default(PassBindState);
            BindCompiledStageResourcesCore(material.Scene, compiledPass, stage, kind, unusedVertexParameter,
                view, projection, eye, width, height, time, deltaTime, frameId, frameCtx, in drawCtx, material.GrabTextures,
                ref unusedBindState, trackBindState: false);
        }

        private void BindCompiledStageResources(
            SceneMaterial material,
            CompiledPass compiledPass,
            CompiledStage stage,
            ShaderPreviewProgramKind kind,
            ShaderPreviewParameter? unusedVertexParameter,
            NumericsMatrix4x4 view,
            NumericsMatrix4x4 projection,
            NumericsVector3 eye,
            int width,
            int height,
            float time,
            float deltaTime,
            long frameId,
            SceneFrameContext frameCtx,
            in DrawContext drawCtx,
            ref PassBindState bindState) =>
            BindCompiledStageResourcesCore(material.Scene, compiledPass, stage, kind, unusedVertexParameter,
                view, projection, eye, width, height, time, deltaTime, frameId, frameCtx, in drawCtx, material.GrabTextures,
                ref bindState, trackBindState: true);

        private void BindCompiledStageResourcesRaw(
            ShaderPreviewScene scene,
            CompiledPass compiledPass,
            CompiledStage stage,
            ShaderPreviewProgramKind kind,
            ShaderPreviewParameter? unusedVertexParameter,
            NumericsMatrix4x4 view,
            NumericsMatrix4x4 projection,
            NumericsVector3 eye,
            int width,
            int height,
            float time,
            float deltaTime,
            long frameId,
            SceneFrameContext frameCtx,
            in DrawContext drawCtx,
            IReadOnlySet<string>? captures = null)
        {
            var unusedBindState = default(PassBindState);
            BindCompiledStageResourcesCore(scene, compiledPass, stage, kind, unusedVertexParameter,
                view, projection, eye, width, height, time, deltaTime, frameId, frameCtx, in drawCtx, captures,
                ref unusedBindState, trackBindState: false);
        }

        private void BindCompiledStageResourcesCore(
            ShaderPreviewScene scene,
            CompiledPass compiledPass,
            CompiledStage stage,
            ShaderPreviewProgramKind kind,
            ShaderPreviewParameter? unusedVertexParameter,
            NumericsMatrix4x4 view,
            NumericsMatrix4x4 projection,
            NumericsVector3 eye,
            int width,
            int height,
            float time,
            float deltaTime,
            long frameId,
            SceneFrameContext frameCtx,
            in DrawContext drawCtx,
            IReadOnlySet<string>? captures,
            ref PassBindState bindState,
            bool trackBindState)
        {
            var activeCaptures = captures ?? NoCapturedTextures;
            var buffers = stage.Buffers;
            for (int i = 0; i < buffers.Length; i++)
            {
                var cb = buffers[i];
                if (cb.Frequency == BufferUpdateFrequency.PerFrame)
                {
                    if (cb.SharedPerFrame is { } shared)
                    {
                        if (shared.LastUpdatedFrameId != frameId)
                        {
                            PackConstantBufferForFrame(shared.ScratchData, cb, scene, compiledPass.FrameDraw,
                                view, projection, eye, width, height, activeCaptures, time, deltaTime, frameCtx, unusedVertexParameter);
                            _device.UpdateBuffer<byte>(shared.GpuBuffer, shared.ScratchData);
                            shared.LastUpdatedFrameId = frameId;
                        }
                        SetConstantBufferTracked(ref bindState, trackBindState, kind, cb.Slot, shared.GpuBuffer);
                        continue;
                    }

                    if (cb.LastUpdatedFrameId != frameId)
                    {
                        PackConstantBufferForFrame(cb.ScratchData!, cb, scene, compiledPass.FrameDraw,
                            view, projection, eye, width, height, activeCaptures, time, deltaTime, frameCtx, unusedVertexParameter);
                        _device.UpdateBuffer<byte>(cb.GpuBuffer, cb.ScratchData!);
                        cb.LastUpdatedFrameId = frameId;
                    }
                }
                else if (cb.Frequency == BufferUpdateFrequency.PerDraw)
                {
                    if (cb.SharedShadowLayer is { } slGroup)
                    {
                        if (cb.NeedsFrameRefresh && slGroup.BaseLastUpdatedFrameId != frameId)
                        {
                            PackConstantBufferForFrame(slGroup.BaseData, cb, scene, compiledPass.FrameDraw,
                                view, projection, eye, width, height, activeCaptures, time, deltaTime, frameCtx, unusedVertexParameter);
                            slGroup.BaseLastUpdatedFrameId = frameId;
                        }
                        // Bound in UpdateStagePerDrawBuffers once the draw's (shadowState, renderingLayerMask) variant is selected.
                        continue;
                    }

                    if (cb.SharedPerDraw is { } sharedPerDraw)
                    {
                        if (sharedPerDraw.NeedsFrameRefresh && sharedPerDraw.BaseLastUpdatedFrameId != frameId)
                        {
                            PackConstantBufferForFrameCore(sharedPerDraw.BaseData,
                                sharedPerDraw.MergedBuffer, sharedPerDraw.MergedUnifiedBindBuffer, sharedPerDraw.MergedFramePatches,
                                scene, compiledPass.FrameDraw,
                                view, projection, eye, width, height, activeCaptures, time, deltaTime, frameCtx, unusedVertexParameter: null);
                            sharedPerDraw.BaseLastUpdatedFrameId = frameId;
                        }
                    }
                    else if (cb.NeedsFrameRefresh && cb.LastUpdatedFrameId != frameId)
                    {
                        PackConstantBufferForFrame(cb.BaseData!, cb, scene, compiledPass.FrameDraw,
                            view, projection, eye, width, height, activeCaptures, time, deltaTime, frameCtx, unusedVertexParameter);
                        cb.LastUpdatedFrameId = frameId;
                    }
                }

                SetConstantBufferTracked(ref bindState, trackBindState, kind, cb.Slot, cb.GpuBuffer);
            }

            var structured = stage.StructuredBuffers;
            for (int i = 0; i < structured.Length; i++)
            {
                var sb = structured[i];
                var handle = ResolveStructuredBuffer(sb, frameCtx);
                _device.SetStructuredBuffer(kind, sb.Slot, handle);
            }

            var textures = stage.Textures;
            for (int i = 0; i < textures.Length; i++)
            {
                var tex = textures[i];
                var gpu = ResolveCompiledTexture(in tex, frameCtx, in drawCtx);
                _device.SetTexture(kind, tex.Slot, gpu.Image);
                if (tex.SamplerSlot >= 0)
                {
                    _device.SetSampler(kind, tex.SamplerSlot, gpu.Sampler);
                }
            }

            var samplers = stage.InlineSamplers;
            for (int i = 0; i < samplers.Length; i++)
            {
                var sampler = samplers[i];
                _device.SetSampler(kind, sampler.Slot, sampler.Sampler);
            }
        }

        private void RebindDynamicPerDrawTextures(
            CompiledStage stage,
            ShaderPreviewProgramKind kind,
            SceneFrameContext frameCtx,
            in DrawContext drawCtx)
        {
            if (!stage.UsesDynamicPerDrawTextures)
            {
                return;
            }

            var textures = stage.Textures;
            for (int i = 0; i < textures.Length; i++)
            {
                var tex = textures[i];
                if (tex.DynamicKind is DynamicTextureKind.SpecCube0 or DynamicTextureKind.Lightmap
                    or DynamicTextureKind.LightmapDir or DynamicTextureKind.ShadowMask)
                {
                    var gpu = ResolveCompiledTexture(in tex, frameCtx, in drawCtx);
                    _device.SetTexture(kind, tex.Slot, gpu.Image);
                    if (tex.SamplerSlot >= 0)
                    {
                        _device.SetSampler(kind, tex.SamplerSlot, gpu.Sampler);
                    }
                }
            }
        }

        private GpuBufferHandle ResolveStructuredBuffer(in CompiledStructuredBinding sb, SceneFrameContext frameCtx)
        {
            if (sb.DynamicKind == DynamicStructuredKind.HdrpDirectionalLights
                && _hdrpDirectionalLightsBuffer.IsValid
                && sb.DeclaredStride is 0 or HdrpRenderPipelineProvider.DirectionalLightDataStride or HdrpRenderPipelineProvider.DirectionalLightDataStrideHdrp17)
            {
                return GetOrUpdateHdrpDirectionalLightsBuffer(sb.DeclaredStride);
            }
            if (sb.DynamicKind == DynamicStructuredKind.HdrpDirectionalShadowData
                && _hdrpDirectionalShadowDataBuffer.IsValid
                && sb.DeclaredStride is 0 or HdrpRenderPipelineProvider.DirectionalShadowDataStride or HdrpRenderPipelineProvider.DirectionalShadowDataStrideHdrp14)
            {
                return GetOrUpdateHdrpDirectionalShadowDataBuffer(sb.DeclaredStride);
            }
            if (sb.DynamicKind == DynamicStructuredKind.HdrpShadowDatas
                && _hdrpShadowDatasBuffer.IsValid
                && sb.DeclaredStride is 0 or HdrpRenderPipelineProvider.HdShadowDataStride or HdrpRenderPipelineProvider.HdShadowDataStrideHdrp17)
            {
                return GetOrUpdateHdrpShadowDatasBuffer(sb.DeclaredStride);
            }
            if (sb.DynamicKind == DynamicStructuredKind.HdrpPunctualLights
                && frameCtx.IsHdrpScene
                && sb.DeclaredStride is 0 or HdrpRenderPipelineProvider.PunctualLightDataStride)
            {
                return GetOrUpdateHdrpForwardLightDatasBuffer(frameCtx);
            }

            if (frameCtx.Options.UnifiedMode || frameCtx.HasDynamicAdditionalLights)
            {
                switch (sb.DynamicKind)
                {
                    case DynamicStructuredKind.AdditionalLights
                        when sb.DeclaredStride == 0 || sb.DeclaredStride >= UrpRenderPipelineProvider.AdditionalLightBufferStride:
                        return GetOrUpdateDynamicAdditionalLightsBuffer(frameCtx, sb.DeclaredStride);
                    case DynamicStructuredKind.ForwardPlusZBins
                        when _dynamicForwardPlusZBinSb.IsValid
                             && (sb.DeclaredStride == 0 || sb.DeclaredStride == 16):
                        return _dynamicForwardPlusZBinSb;
                    case DynamicStructuredKind.ForwardPlusTiles
                        when _dynamicForwardPlusTileSb.IsValid
                             && (sb.DeclaredStride == 0 || sb.DeclaredStride == 16):
                        return _dynamicForwardPlusTileSb;
                }
            }

            return sb.StaticBuffer;
        }

        private ShaderPreviewRenderer.GpuTexture ResolveCompiledTexture(
            in CompiledTextureBinding tex,
            SceneFrameContext frameCtx,
            in DrawContext drawCtx)
        {
            switch (tex.DynamicKind)
            {
                case DynamicTextureKind.CameraOpaque:
                    return _opaqueCopy;
                case DynamicTextureKind.CameraDepth:
                    return _depthCopy;
                case DynamicTextureKind.CameraDepthArray:
                    return new(_depthArrayCopy, _depthCopy.Sampler);
                case >= DynamicTextureKind.HdrpDBuffer0 and <= DynamicTextureKind.HdrpDBuffer3:
                    return new(_hdrpDBuffer[(int)tex.DynamicKind - (int)DynamicTextureKind.HdrpDBuffer0], _depthCopy.Sampler);
                case DynamicTextureKind.DecalColor:
                case DynamicTextureKind.DecalNormal:
                    return new(_decalTargets[tex.DynamicKind], _depthCopy.Sampler);
                case DynamicTextureKind.MainLightShadowMap:
                    return frameCtx.ShadowActive && _shadowMap.IsValid
                        ? ShadowMapTextureWithComparisonSampler
                        : tex.StaticTexture;
                case DynamicTextureKind.ScreenSpaceShadowMap:
                    return frameCtx.ScreenSpaceShadowReady && _screenSpaceShadowTarget.IsValid
                        ? ScreenSpaceShadowTexture
                        : tex.StaticTexture;
                case DynamicTextureKind.ReflectionProbeAtlas:
                    return frameCtx.ReflectionAtlas?.Texture ?? tex.StaticTexture;
                case DynamicTextureKind.GlossyEnvironmentCube:
                    return frameCtx.DefaultSpecCube.Image.IsValid ? frameCtx.DefaultSpecCube : tex.StaticTexture;
                case DynamicTextureKind.SpecCube0:
                    if (drawCtx.SpecCube.Image.IsValid) return drawCtx.SpecCube;
                    if (frameCtx.DefaultSpecCube.Image.IsValid) return frameCtx.DefaultSpecCube;
                    return tex.StaticTexture;
                case DynamicTextureKind.Lightmap:
                    return drawCtx.Lightmap is { Color.Image.IsValid: true } lmColor
                        ? lmColor.Color
                        : tex.StaticTexture;
                case DynamicTextureKind.LightmapDir:
                    return drawCtx.Lightmap is { Dir.Image.IsValid: true } lmDir
                        ? lmDir.Dir
                        : tex.StaticTexture;
                case DynamicTextureKind.ShadowMask:
                    return drawCtx.Lightmap is { ShadowMask.Image.IsValid: true } lmMask
                        ? lmMask.ShadowMask
                        : tex.StaticTexture;
                case DynamicTextureKind.HdrpExposure:
                    return _hdrpExposureTexture.IsValid
                        ? new(_hdrpExposureTexture, _hdrpPointClampSampler)
                        : tex.StaticTexture;
                case DynamicTextureKind.HdrpSkyCubeArray:
                    return frameCtx.HdrpSkyCubeArray.IsValid
                        ? new(frameCtx.HdrpSkyCubeArray, _cubemapLinearClampSampler)
                        : tex.StaticTexture;
                case DynamicTextureKind.HdrpSkyCube:
                    return frameCtx.HdrpSkyCube.IsValid
                        ? new(frameCtx.HdrpSkyCube, _cubemapLinearClampSampler)
                        : tex.StaticTexture;
                case DynamicTextureKind.HdrpCascadeShadowAtlas:
                    return frameCtx.HdrpDirectionalShadowActive && _hdrpCascadeShadowAtlas.IsValid
                        ? new(_hdrpCascadeShadowAtlas, _hdrpShadowComparisonSampler)
                        : tex.StaticTexture;
                case DynamicTextureKind.HdrpPunctualShadowAtlas:
                    return frameCtx.HdrpPunctualShadowActive && _hdrpPunctualShadowAtlas.IsValid
                        ? new(_hdrpPunctualShadowAtlas, _hdrpShadowComparisonSampler)
                        : tex.StaticTexture;
                case DynamicTextureKind.HdrpDecalPrepass:
                    return frameCtx.HdrpDecalPrepassActive && _hdrpDecalPrepassTexture.IsValid
                        ? new(_hdrpDecalPrepassTexture, _depthCopy.Sampler)
                        : tex.StaticTexture;
                case DynamicTextureKind.HdrpCookieAtlas:
                    return _hdrpCookieAtlas.IsValid && _hdrpCookieTiles.Count > 0
                        ? new(_hdrpCookieAtlas, _cubemapLinearClampSampler)
                        : tex.StaticTexture;
                case DynamicTextureKind.HdrpAmbientOcclusion:
                    return frameCtx.HdrpSsaoReady && _hdrpAoTexture.IsValid
                        ? new(_hdrpAoTexture, _cubemapLinearClampSampler)
                        : tex.StaticTexture;
                default:
                    return tex.StaticTexture;
            }
        }

        private static void ApplyFramePatches(Span<byte> dest, FramePatchSlot[] patches, SceneFrameContext frameCtx)
        {
            var packedAdd = frameCtx.PackedAdditionalLinear;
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
                        var m0 = frameCtx.ShadowActive ? frameCtx.WorldToShadow0 : default;
                        int stride = p.Rows * 16;
                        for (int elem = 0; elem < p.ArraySize; elem++)
                        {
                            var mat = elem == 0 ? m0 : default;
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
                        WriteVectorArray(dest, p.Offset, p.Columns, p.ArraySize, packedAdd.Colors, defaultColor);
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
                        uint enabled = frameCtx.HasHdrpSky ? 1u : 0u;
                        if (p.ParamType is 0 or 3) WriteVectorRaw(dest, p.Offset, p.Columns, new NumericsVector4(enabled, 0f, 0f, 0f));
                        else WriteUInt32VectorRaw(dest, p.Offset, p.Columns, enabled);
                        break;
                    }
                    case FramePatchKind.HdrpEnableSkyReflection:
                    {
                        uint enabled = frameCtx.HasHdrpSky ? 1u : 0u;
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
                        float directStrength = frameCtx.HdrpSsaoReady && frameCtx.HasHdrpVolumeState
                            ? Math.Clamp(frameCtx.HdrpVolumeState.AmbientOcclusion.DirectLightingStrength, 0f, 1f)
                            : 0f;
                        WriteVectorRaw(dest, p.Offset, p.Columns, new NumericsVector4(0f, 0f, 0f, directStrength));
                        break;
                    }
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

        private void UpdateStagePerDrawBuffers(
            CompiledStage stage,
            ShaderPreviewProgramKind kind,
            ref DrawMatrixCache cache,
            NumericsMatrix4x4 view,
            NumericsMatrix4x4 projection,
            bool rebindSlot,
            SceneFrameContext frameCtx,
            ref DrawContext drawCtx,
            bool isLinear)
        {
            var unusedBindState = default(PassBindState);
            UpdateStagePerDrawBuffersCore(stage, kind, ref cache, view, projection, rebindSlot, frameCtx, ref drawCtx, isLinear,
                ref unusedBindState, trackBindState: false, drawSeq: 0);
        }

        private void UpdateStagePerDrawBuffers(
            CompiledStage stage,
            ShaderPreviewProgramKind kind,
            ref DrawMatrixCache cache,
            NumericsMatrix4x4 view,
            NumericsMatrix4x4 projection,
            bool rebindSlot,
            SceneFrameContext frameCtx,
            ref DrawContext drawCtx,
            bool isLinear,
            ref PassBindState bindState,
            long drawSeq = 0) =>
            UpdateStagePerDrawBuffersCore(stage, kind, ref cache, view, projection, rebindSlot, frameCtx, ref drawCtx, isLinear,
                ref bindState, trackBindState: true, drawSeq: drawSeq);

        private void UpdateStagePerDrawBuffersCore(
            CompiledStage stage,
            ShaderPreviewProgramKind kind,
            ref DrawMatrixCache cache,
            NumericsMatrix4x4 view,
            NumericsMatrix4x4 projection,
            bool rebindSlot,
            SceneFrameContext frameCtx,
            ref DrawContext drawCtx,
            bool isLinear,
            ref PassBindState bindState,
            bool trackBindState,
            long drawSeq)
        {
            var perDraw = stage.PerDrawBuffers;
            for (int i = 0; i < perDraw.Length; i++)
            {
                var cb = perDraw[i];
                if (cb.SharedShadowLayer is { } slGroup)
                {
                    byte shadowState = cb.HasMainLightShadowParams
                        ? (!frameCtx.Options.UnifiedMode
                            ? (byte)0
                            : (frameCtx.ShadowActive && drawCtx.Draw.ReceiveShadows != 0 ? (byte)2 : (byte)1))
                        : (byte)0;
                    uint layerMask = cb.HasRenderingLayer ? drawCtx.Draw.RenderingLayerMask : 0u;
                    bool requiresPerFrame = cb.NeedsFrameRefresh || cb.HasMainLightShadowParams;
                    var variantKey = (shadowState, layerMask);
                    GpuBufferHandle boundHandle;
                    bool uploaded = false;

                    if (slGroup.Variants.TryGetValue(variantKey, out var variant))
                    {
                        bool valid = requiresPerFrame
                            ? variant.LastUploadedFrameId == frameCtx.FrameId
                            : variant.HasUploadedStaticState;
                        if (!valid)
                        {
                            var slDest = slGroup.ScratchData.AsSpan();
                            slGroup.BaseData.AsSpan().CopyTo(slDest);
                            if (cb.PerDrawVectors is { Length: > 0 } slVectors)
                            {
                                for (int s = 0; s < slVectors.Length; s++)
                                {
                                    PatchPerDrawVector(slDest, in slVectors[s], in cache, frameCtx, ref drawCtx, isLinear);
                                }
                            }
                            _device.UpdateBuffer<byte>(variant.GpuBuffer, slDest);
                            variant.LastUploadedFrameId = frameCtx.FrameId;
                            variant.HasUploadedStaticState = true;
                            uploaded = true;
                        }
                        boundHandle = variant.GpuBuffer;
                    }
                    else if (slGroup.Variants.Count < SharedShadowLayerBufferGroup.MaxCachedVariants)
                    {
                        var slDest = slGroup.ScratchData.AsSpan();
                        slGroup.BaseData.AsSpan().CopyTo(slDest);
                        if (cb.PerDrawVectors is { Length: > 0 } slVectors)
                        {
                            for (int s = 0; s < slVectors.Length; s++)
                            {
                                PatchPerDrawVector(slDest, in slVectors[s], in cache, frameCtx, ref drawCtx, isLinear);
                            }
                        }
                        var gpuBuf = _device.CreateBuffer<byte>(slDest, PreviewBufferKind.Constant, mutable: true);
                        var created = new SharedShadowLayerVariant(gpuBuf)
                        {
                            LastUploadedFrameId = frameCtx.FrameId,
                            HasUploadedStaticState = true
                        };
                        slGroup.Variants.Add(variantKey, created);
                        boundHandle = gpuBuf;
                        uploaded = true;
                    }
                    else
                    {
                        var slDest = slGroup.ScratchData.AsSpan();
                        slGroup.BaseData.AsSpan().CopyTo(slDest);
                        if (cb.PerDrawVectors is { Length: > 0 } slVectors)
                        {
                            for (int s = 0; s < slVectors.Length; s++)
                            {
                                PatchPerDrawVector(slDest, in slVectors[s], in cache, frameCtx, ref drawCtx, isLinear);
                            }
                        }
                        if (!slGroup.FallbackGpuBuffer.IsValid)
                        {
                            slGroup.FallbackGpuBuffer = _device.CreateBuffer<byte>(slDest, PreviewBufferKind.Constant, mutable: true);
                        }
                        else
                        {
                            _device.UpdateBuffer<byte>(slGroup.FallbackGpuBuffer, slDest);
                        }
                        boundHandle = slGroup.FallbackGpuBuffer;
                        uploaded = true;
                    }

                    SetConstantBufferTracked(ref bindState, trackBindState, kind, cb.Slot, boundHandle, forceRebind: rebindSlot && uploaded);
                    continue;
                }

                if (cb.SharedPerDraw is { } sharedPerDraw)
                {
                    if (drawSeq != 0 && sharedPerDraw.LastUploadedDrawSeq == drawSeq)
                    {
                        if (rebindSlot)
                        {
                            SetConstantBufferTracked(ref bindState, trackBindState, kind, cb.Slot, sharedPerDraw.GpuBuffer, forceRebind: true);
                        }
                        continue;
                    }

                    var spDest = sharedPerDraw.ScratchData.AsSpan();
                    sharedPerDraw.BaseData.AsSpan().CopyTo(spDest);

                    if (sharedPerDraw.MergedPerDrawMatrices is { Length: > 0 } spMatrixSlots)
                    {
                        for (int s = 0; s < spMatrixSlots.Length; s++)
                        {
                            var slot = spMatrixSlots[s];
                            NumericsMatrix4x4 matrix = slot.Kind switch
                            {
                                PerDrawMatrixKind.WorldToLight => drawCtx.ForwardAddWorldToLight,
                                PerDrawMatrixKind.HdrpDecalNormalToWorld => drawCtx.HdrpDecalNormalToWorld,
                                _ => ResolvePerDrawMatrix(slot.Kind, ref cache, view, projection)
                            };
                            WriteMatrixInto(spDest, slot.Offset, slot.Rows, slot.Columns, in matrix);
                        }
                    }

                    if (sharedPerDraw.MergedPerDrawVectors is { Length: > 0 } spVectorSlots)
                    {
                        for (int s = 0; s < spVectorSlots.Length; s++)
                        {
                            PatchPerDrawVector(spDest, in spVectorSlots[s], in cache, frameCtx, ref drawCtx, isLinear);
                        }
                    }

                    _device.UpdateBuffer<byte>(sharedPerDraw.GpuBuffer, spDest);
                    sharedPerDraw.LastUploadedDrawSeq = drawSeq;
                    if (rebindSlot)
                    {
                        SetConstantBufferTracked(ref bindState, trackBindState, kind, cb.Slot, sharedPerDraw.GpuBuffer, forceRebind: true);
                    }
                    continue;
                }

                if (cb.IsShadowOrLayerOnly)
                {
                    byte shadowState = (cb.HasMainLightShadowParams && frameCtx.Options.UnifiedMode && frameCtx.ShadowActive && drawCtx.Draw.ReceiveShadows != 0)
                        ? (byte)2
                        : (byte)1;
                    uint layerMask = cb.HasRenderingLayer ? drawCtx.Draw.RenderingLayerMask : 0u;
                    bool frameValid = !(cb.NeedsFrameRefresh || cb.HasMainLightShadowParams)
                        ? cb.HasUploadedStaticState
                        : cb.LastUploadedStateFrameId == frameCtx.FrameId;
                    if (frameValid
                        && (!cb.HasMainLightShadowParams || cb.LastUploadedShadowState == shadowState)
                        && (!cb.HasRenderingLayer || cb.LastUploadedRenderingLayerMask == layerMask))
                    {
                        if (rebindSlot)
                        {
                            SetConstantBufferTracked(ref bindState, trackBindState, kind, cb.Slot, cb.GpuBuffer, forceRebind: true);
                        }
                        continue;
                    }
                    cb.HasUploadedStaticState = true;
                    cb.LastUploadedStateFrameId = frameCtx.FrameId;
                    cb.LastUploadedShadowState = shadowState;
                    cb.LastUploadedRenderingLayerMask = layerMask;
                }

                var dest = cb.ScratchData!.AsSpan();
                cb.BaseData!.AsSpan().CopyTo(dest);

                if (cb.PerDrawMatrices is { Length: > 0 } matrixSlots)
                {
                    for (int s = 0; s < matrixSlots.Length; s++)
                    {
                        var slot = matrixSlots[s];
                        NumericsMatrix4x4 matrix = slot.Kind switch
                        {
                            PerDrawMatrixKind.WorldToLight => drawCtx.ForwardAddWorldToLight,
                            PerDrawMatrixKind.HdrpDecalNormalToWorld => drawCtx.HdrpDecalNormalToWorld,
                            _ => ResolvePerDrawMatrix(slot.Kind, ref cache, view, projection)
                        };
                        WriteMatrixInto(dest, slot.Offset, slot.Rows, slot.Columns, in matrix);
                    }
                }

                if (cb.PerDrawVectors is { Length: > 0 } vectorSlots)
                {
                    for (int s = 0; s < vectorSlots.Length; s++)
                    {
                        var slot = vectorSlots[s];
                        PatchPerDrawVector(dest, in slot, in cache, frameCtx, ref drawCtx, isLinear);
                    }
                }

                _device.UpdateBuffer<byte>(cb.GpuBuffer, dest);
                if (rebindSlot)
                {
                    SetConstantBufferTracked(ref bindState, trackBindState, kind, cb.Slot, cb.GpuBuffer, forceRebind: true);
                }
            }
        }

        private void PatchPerDrawVector(
            Span<byte> dest,
            in PerDrawVectorSlot slot,
            in DrawMatrixCache cache,
            SceneFrameContext frameCtx,
            ref DrawContext drawCtx,
            bool isLinear)
        {
            switch (slot.Kind)
            {
                case PerDrawVectorKind.MainLightShadowParams:
                    if (frameCtx.Options.UnifiedMode)
                    {
                        var shadowParams = frameCtx.ShadowActive && drawCtx.Draw.ReceiveShadows != 0
                            ? frameCtx.PackedShadows.ShadowParams
                            : NumericsVector4.Zero;
                        WriteVectorRaw(dest, slot.Offset, slot.Columns, shadowParams);
                    }
                    break;
                case PerDrawVectorKind.RenderingLayer:
                    WriteUInt32VectorRaw(dest, slot.Offset, slot.Columns, drawCtx.Draw.RenderingLayerMask);
                    break;
                case PerDrawVectorKind.WorldTransformParams:
                    WriteVectorRaw(dest, slot.Offset, slot.Columns, new NumericsVector4(0f, 0f, 0f, cache.IsMirrored ? -1f : 1f));
                    break;
                case PerDrawVectorKind.LightmapST:
                    WriteVectorRaw(dest, slot.Offset, slot.Columns, drawCtx.LightmapST);
                    break;
                case PerDrawVectorKind.LightmapHdr:
                    if (drawCtx.Lightmap != null)
                    {
                        WriteVectorRaw(dest, slot.Offset, slot.Columns, isLinear ? drawCtx.Lightmap.HdrLinear : drawCtx.Lightmap.HdrGamma);
                    }
                    break;
                case PerDrawVectorKind.LightData:
                    EnsureUrpPerObjectLightIndices(frameCtx, ref drawCtx);
                    WriteVectorRaw(dest, slot.Offset, slot.Columns, drawCtx.UrpLightData);
                    break;
                case PerDrawVectorKind.LightIndices:
                    EnsureUrpPerObjectLightIndices(frameCtx, ref drawCtx);
                    if (slot.ArraySize >= 1) WriteVectorRaw(dest, slot.Offset, slot.Columns, drawCtx.UrpLightIndices0);
                    if (slot.ArraySize >= 2) WriteVectorRaw(dest, slot.Offset + 16, slot.Columns, drawCtx.UrpLightIndices1);
                    break;
                case PerDrawVectorKind.SpecCube0Hdr:
                    if (frameCtx.Options.UnifiedMode)
                    {
                        WriteVectorRaw(dest, slot.Offset, slot.Columns, isLinear ? drawCtx.SpecCubeHdrLinear : drawCtx.SpecCubeHdrGamma);
                    }
                    break;
                case PerDrawVectorKind.SpecCube0BoxMin:
                    if (frameCtx.Options.UnifiedMode) WriteVectorRaw(dest, slot.Offset, slot.Columns, drawCtx.SpecCubeBoxMin);
                    break;
                case PerDrawVectorKind.SpecCube0BoxMax:
                    if (frameCtx.Options.UnifiedMode) WriteVectorRaw(dest, slot.Offset, slot.Columns, drawCtx.SpecCubeBoxMax);
                    break;
                case PerDrawVectorKind.SpecCube0ProbePosition:
                    if (frameCtx.Options.UnifiedMode) WriteVectorRaw(dest, slot.Offset, slot.Columns, drawCtx.SpecCubeProbePos);
                    break;
                case PerDrawVectorKind.SpecCube0Rotation:
                    if (frameCtx.Options.UnifiedMode) WriteVectorRaw(dest, slot.Offset, slot.Columns, drawCtx.SpecCubeRotation);
                    break;
                case PerDrawVectorKind.BuiltIn4LightPosX0:
                    if (frameCtx.Options.UnifiedMode)
                    {
                        EnsureBuiltInVertexLights(frameCtx, ref drawCtx, isLinear);
                        WriteVectorRaw(dest, slot.Offset, slot.Columns, drawCtx.BuiltInVertexLights.LightPosX0);
                    }
                    break;
                case PerDrawVectorKind.BuiltIn4LightPosY0:
                    if (frameCtx.Options.UnifiedMode)
                    {
                        EnsureBuiltInVertexLights(frameCtx, ref drawCtx, isLinear);
                        WriteVectorRaw(dest, slot.Offset, slot.Columns, drawCtx.BuiltInVertexLights.LightPosY0);
                    }
                    break;
                case PerDrawVectorKind.BuiltIn4LightPosZ0:
                    if (frameCtx.Options.UnifiedMode)
                    {
                        EnsureBuiltInVertexLights(frameCtx, ref drawCtx, isLinear);
                        WriteVectorRaw(dest, slot.Offset, slot.Columns, drawCtx.BuiltInVertexLights.LightPosZ0);
                    }
                    break;
                case PerDrawVectorKind.BuiltIn4LightAtten0:
                    if (frameCtx.Options.UnifiedMode)
                    {
                        EnsureBuiltInVertexLights(frameCtx, ref drawCtx, isLinear);
                        WriteVectorRaw(dest, slot.Offset, slot.Columns, drawCtx.BuiltInVertexLights.LightAtten0);
                    }
                    break;
                case PerDrawVectorKind.BuiltInLightColorArray:
                    if (frameCtx.Options.UnifiedMode && frameCtx.HasDynamicAdditionalLights)
                    {
                        EnsureBuiltInVertexLights(frameCtx, ref drawCtx, isLinear);
                        var vl = drawCtx.BuiltInVertexLights;
                        if (slot.ArraySize >= 1) WriteVectorRaw(dest, slot.Offset, slot.Columns, vl.LightColor0);
                        if (slot.ArraySize >= 2) WriteVectorRaw(dest, slot.Offset + 16, slot.Columns, vl.LightColor1);
                        if (slot.ArraySize >= 3) WriteVectorRaw(dest, slot.Offset + 32, slot.Columns, vl.LightColor2);
                        if (slot.ArraySize >= 4) WriteVectorRaw(dest, slot.Offset + 48, slot.Columns, vl.LightColor3);
                    }
                    break;
                case PerDrawVectorKind.BuiltInLightColor0:
                    if (frameCtx.Options.UnifiedMode && frameCtx.HasDynamicAdditionalLights)
                    {
                        EnsureBuiltInVertexLights(frameCtx, ref drawCtx, isLinear);
                        WriteVectorRaw(dest, slot.Offset, slot.Columns, drawCtx.BuiltInVertexLights.LightColor0);
                    }
                    break;
                case PerDrawVectorKind.BuiltInLightColor1:
                    if (frameCtx.Options.UnifiedMode && frameCtx.HasDynamicAdditionalLights)
                    {
                        EnsureBuiltInVertexLights(frameCtx, ref drawCtx, isLinear);
                        WriteVectorRaw(dest, slot.Offset, slot.Columns, drawCtx.BuiltInVertexLights.LightColor1);
                    }
                    break;
                case PerDrawVectorKind.BuiltInLightColor2:
                    if (frameCtx.Options.UnifiedMode && frameCtx.HasDynamicAdditionalLights)
                    {
                        EnsureBuiltInVertexLights(frameCtx, ref drawCtx, isLinear);
                        WriteVectorRaw(dest, slot.Offset, slot.Columns, drawCtx.BuiltInVertexLights.LightColor2);
                    }
                    break;
                case PerDrawVectorKind.BuiltInLightColor3:
                    if (frameCtx.Options.UnifiedMode && frameCtx.HasDynamicAdditionalLights)
                    {
                        EnsureBuiltInVertexLights(frameCtx, ref drawCtx, isLinear);
                        WriteVectorRaw(dest, slot.Offset, slot.Columns, drawCtx.BuiltInVertexLights.LightColor3);
                    }
                    break;
                case PerDrawVectorKind.ForwardAddLightPos:
                    if (drawCtx.IsForwardAddPass) WriteVectorRaw(dest, slot.Offset, slot.Columns, drawCtx.ForwardAddLightPos);
                    break;
                case PerDrawVectorKind.ForwardAddLightColor:
                    if (drawCtx.IsForwardAddPass) WriteVectorRaw(dest, slot.Offset, slot.Columns, drawCtx.ForwardAddLightColor);
                    break;
                case PerDrawVectorKind.HdrpDecalLayerMask:
                    WriteUInt32VectorRaw(dest, slot.Offset, slot.Columns, drawCtx.HdrpDecalLayerMask);
                    break;
            }
        }

        private void EnsureUrpPerObjectLightIndices(SceneFrameContext frameCtx, ref DrawContext drawCtx)
        {
            if (drawCtx.HasUrpLightIndices) return;
            if (frameCtx.PackedAdditionalLinear.Count <= 0 || !drawCtx.SpecCube.Image.IsValid)
            {
                drawCtx.UrpLightData = new NumericsVector4(0f, 0f, 1f, 0f);
                drawCtx.UrpLightIndices0 = NumericsVector4.Zero;
                drawCtx.UrpLightIndices1 = NumericsVector4.Zero;
                drawCtx.HasUrpLightIndices = true;
                return;
            }

            int itemIndex = drawCtx.Draw.ItemIndex;
            if (_perObjectLightIndicesCache.TryGetValue(itemIndex, out var cached)
                && cached.WorldCenterLH == drawCtx.WorldCenterLH)
            {
                drawCtx.UrpLightData = cached.LightData;
                drawCtx.UrpLightIndices0 = cached.LightIndices0;
                drawCtx.UrpLightIndices1 = cached.LightIndices1;
                drawCtx.HasUrpLightIndices = true;
                return;
            }

            UrpRenderPipelineProvider.ComputePerObjectLightIndices(
                frameCtx.PackedAdditionalLinear,
                drawCtx.WorldCenterLH,
                out drawCtx.UrpLightData,
                out drawCtx.UrpLightIndices0,
                out drawCtx.UrpLightIndices1);
            _perObjectLightIndicesCache[itemIndex] = new CachedPerObjectLightIndices(
                drawCtx.WorldCenterLH,
                drawCtx.UrpLightData,
                drawCtx.UrpLightIndices0,
                drawCtx.UrpLightIndices1);
            drawCtx.HasUrpLightIndices = true;
        }

        private static void EnsureBuiltInVertexLights(SceneFrameContext frameCtx, ref DrawContext drawCtx, bool isLinear)
        {
            if (drawCtx.HasBuiltInVertexLights) return;
            drawCtx.BuiltInVertexLights = BuiltInRenderPipelineProvider.PackVertexLights(
                frameCtx.SceneLighting?.AdditionalLights,
                drawCtx.WorldCenterLH,
                linearColorSpace: isLinear);
            drawCtx.HasBuiltInVertexLights = true;
        }

        private static NumericsMatrix4x4 ResolvePerDrawMatrix(
            PerDrawMatrixKind kind,
            ref DrawMatrixCache cache,
            NumericsMatrix4x4 view,
            NumericsMatrix4x4 projection)
        {
            switch (kind)
            {
                case PerDrawMatrixKind.ObjectToWorld:
                    return cache.World;
                case PerDrawMatrixKind.WorldToObject:
                    if (!cache.HasInverseWorld)
                    {
                        cache.InverseWorld = NumericsMatrix4x4.Invert(cache.World, out var inv) ? inv : NumericsMatrix4x4.Identity;
                        cache.HasInverseWorld = true;
                    }
                    return cache.InverseWorld;
                case PerDrawMatrixKind.ModelView:
                    if (!cache.HasModelView)
                    {
                        cache.ModelView = cache.World * view;
                        cache.HasModelView = true;
                    }
                    return cache.ModelView;
                case PerDrawMatrixKind.ModelViewProjection:
                    if (!cache.HasModelViewProjection)
                    {
                        if (!cache.HasModelView)
                        {
                            cache.ModelView = cache.World * view;
                            cache.HasModelView = true;
                        }
                        cache.ModelViewProjection = cache.ModelView * projection;
                        cache.HasModelViewProjection = true;
                    }
                    return cache.ModelViewProjection;
                case PerDrawMatrixKind.InverseTransposeModelView:
                    if (!cache.HasInverseTransposeModelView)
                    {
                        if (!cache.HasModelView)
                        {
                            cache.ModelView = cache.World * view;
                            cache.HasModelView = true;
                        }
                        var invMv = NumericsMatrix4x4.Invert(cache.ModelView, out var inv) ? inv : NumericsMatrix4x4.Identity;
                        cache.InverseTransposeModelView = NumericsMatrix4x4.Transpose(invMv);
                        cache.HasInverseTransposeModelView = true;
                    }
                    return cache.InverseTransposeModelView;
                default:
                    return NumericsMatrix4x4.Identity;
            }
        }

        private static bool TryGetParamByteRange(in SharedBufferParamSpec spec, int alignedSize, out int start, out int end)
        {
            start = spec.Offset;
            if (start < 0 || spec.ArraySize < 1 || spec.Columns is < 1 or > 4 || spec.Rows is < 1 or > 4)
            {
                end = start;
                return false;
            }

            if (spec.IsMatrix)
            {
                int strideBytes = spec.Rows * 16;
                long lastByte = (long)start + (long)strideBytes * (spec.ArraySize - 1) + (spec.Rows - 1) * 16L + spec.Columns * 4L;
                if (lastByte > alignedSize)
                {
                    end = alignedSize;
                    return false;
                }
                end = (int)lastByte;
                return true;
            }

            long vecEnd = (long)start + 16L * (spec.ArraySize - 1) + spec.Columns * 4L;
            if (vecEnd > alignedSize)
            {
                end = alignedSize;
                return false;
            }
            end = (int)vecEnd;
            return true;
        }

        private static bool TryExtractPureGlobalSpecs(
            ShaderPreviewBuffer buffer,
            ShaderPreviewScene scene,
            ShaderPreviewDraw draw,
            ShaderPreviewParameter? unusedVertexParameter,
            PerFramePassDomain passDomain,
            IReadOnlySet<string>? grabTextures,
            out SharedBufferParamSpec[] specs,
            out bool hasCameraOrGrabTexParam,
            out bool hasUnusedVertexParam)
        {
            specs = Array.Empty<SharedBufferParamSpec>();
            hasCameraOrGrabTexParam = false;
            hasUnusedVertexParam = false;

            if (passDomain == PerFramePassDomain.Private)
            {
                return false;
            }
            if (draw.Matrices is { Count: > 0 }
                || draw.Values is { Count: > 0 }
                || draw.VectorArrays is { Count: > 0 }
                || draw.Inputs is { Count: > 0 }
                || draw.Output != null
                || draw.Geometry != null
                || scene.NoiseSettings != null
                || scene.ImageEffect != null
                || scene.LightingPass != BuiltInLightingPass.None)
            {
                return false;
            }

            var parameters = buffer.Parameters;
            var specList = new List<SharedBufferParamSpec>(parameters.Length);
            for (int i = 0; i < parameters.Length; i++)
            {
                var param = parameters[i];
                if (ReferenceEquals(param, unusedVertexParameter))
                {
                    hasUnusedVertexParam = true;
                    continue;
                }

                ShaderPreviewService.TryUnwrapInstancedParameterName(param.Name, out string canonicalName, out _);
                if (scene.Values.ContainsKey(param.Name) || scene.Values.ContainsKey(canonicalName))
                {
                    return false;
                }

                if (canonicalName is "_TextureSampleAdd" or "_HalfOverCutoff" or "_WaveScale4" or "_WaveOffset" or "_EnvMatrix")
                {
                    return false;
                }

                bool isCamOrGrabTexParam = false;
                if (canonicalName.EndsWith("_TexelSize", StringComparison.Ordinal))
                {
                    string slot = canonicalName[..^"_TexelSize".Length];
                    string texName = draw.TextureSource(slot);
                    isCamOrGrabTexParam = scene.CameraTextures.Contains(texName)
                        || (grabTextures != null && grabTextures.Contains(texName));
                    if (!isCamOrGrabTexParam)
                    {
                        return false;
                    }
                }
                else if (canonicalName.EndsWith("_ST", StringComparison.Ordinal))
                {
                    string baseName = canonicalName[..^3];
                    isCamOrGrabTexParam = scene.CameraTextures.Contains(baseName)
                        || (grabTextures != null && grabTextures.Contains(baseName));
                    if (!isCamOrGrabTexParam && scene.Textures.ContainsKey(baseName))
                    {
                        return false;
                    }
                }
                else if (canonicalName.EndsWith("_HDR", StringComparison.Ordinal)
                    && canonicalName is not ("unity_SpecCube0_HDR" or "unity_SpecCube1_HDR" or "_GlossyEnvironmentCubeMap_HDR" or "unity_Lightmap_HDR"))
                {
                    string baseName = canonicalName[..^4];
                    if (scene.Textures.ContainsKey(baseName))
                    {
                        return false;
                    }
                }

                hasCameraOrGrabTexParam |= isCamOrGrabTexParam;
                specList.Add(new SharedBufferParamSpec(
                    param.Name,
                    param.Offset,
                    param.Type,
                    param.Rows,
                    param.Columns,
                    param.IsMatrix,
                    param.ArraySize,
                    isCamOrGrabTexParam));
            }

            specs = specList.ToArray();
            return true;
        }

        private static SharedPerFrameBufferKey? TryBuildPureGlobalKey(
            ShaderPreviewBuffer buffer,
            int alignedSize,
            ShaderPreviewScene scene,
            ShaderPreviewDraw draw,
            ShaderPreviewParameter? unusedVertexParameter,
            PerFramePassDomain passDomain,
            bool isLinear,
            bool isForwardBase,
            bool isForwardAdd,
            bool allowSoft,
            IReadOnlySet<string>? grabTextures)
        {
            if (!TryExtractPureGlobalSpecs(buffer, scene, draw, unusedVertexParameter, passDomain, grabTextures,
                out var specs, out _, out _))
            {
                return null;
            }

            var lightsArray = scene.Lights.Count == 0
                ? Array.Empty<ShaderPreviewLight>()
                : scene.Lights as ShaderPreviewLight[] ?? scene.Lights.ToArray();

            return new SharedPerFrameBufferKey(
                passDomain,
                buffer.Name,
                alignedSize,
                scene.PipelineKind,
                scene.PipelineProvider?.GetType(),
                scene.Geometry,
                scene.UniversalPipeline,
                isLinear,
                scene.SerializedShader,
                isForwardBase,
                isForwardAdd,
                allowSoft,
                scene.AmbientLinear,
                draw.Light,
                lightsArray,
                specs);
        }

        private GpuBufferHandle GetOrCreateSharedDynamicPerDrawBuffer(ShaderPreviewProgramKind stageKind, int slot, int alignedSize)
        {
            var key = (stageKind, slot, alignedSize);
            if (!_sharedDynamicPerDrawBuffers.TryGetValue(key, out var handle))
            {
                handle = _device.CreateBuffer<byte>(new byte[alignedSize], PreviewBufferKind.Constant, mutable: true);
                _sharedDynamicPerDrawBuffers.Add(key, handle);
            }
            return handle;
        }

        private CompiledStage CompileStage(
            ShaderPreviewScene scene,
            ShaderPreviewDraw draw,
            ShaderPreviewDraw probeDraw,
            ShaderPreviewStage stage,
            ShaderPreviewParameter? unusedVertexParameter,
            (int Slot, int Stride)[] declaredStructured,
            bool isSrp,
            Dictionary<string, ShaderPreviewRenderer.GpuTexture> materialTextures,
            List<GpuBufferHandle> ownedConstantBuffers,
            bool isForwardBase,
            bool isForwardAdd = false,
            IReadOnlySet<string>? grabTextures = null,
            ShaderPreviewProgramKind stageKind = ShaderPreviewProgramKind.Vertex,
            PerFramePassDomain passDomain = PerFramePassDomain.Private,
            bool? isLinear = null)
        {
            if (stage.StructuredBuffers.Length != 0 && !isSrp)
            {
                throw new NotSupportedException($"pass '{draw.Pass.PassName}' reads structured buffers");
            }

            bool effectiveLinear = isLinear ?? (isSrp || scene.LinearColorSpace);
            var activeCaptures = grabTextures ?? NoCapturedTextures;
            var compiledBuffers = new CompiledConstantBuffer[stage.Buffers.Length];
            var perDrawList = new List<CompiledConstantBuffer>();
            bool anyNeedsFrameRefresh = false;
            bool anyNeedsInverseWorld = false;
            bool anyNeedsModelView = false;
            bool anyNeedsItmv = false;
            bool allowSoft = scene.PipelineProvider?.AllowSoftUniformFallbacks == true || scene.UniversalPipeline;

            for (int i = 0; i < stage.Buffers.Length; i++)
            {
                var buffer = stage.Buffers[i];
                int alignedSize = (buffer.Size + 15) & ~15;
                List<PerDrawMatrixSlot>? matrixSlots = null;
                List<PerDrawVectorSlot>? vectorSlots = null;
                List<FramePatchSlot>? framePatchSlots = null;
                List<ShaderPreviewParameter>? unpatchedParams = null;
                bool anyPatched = false;
                bool needsFrameRefresh = false;
                bool needsInverseWorld = false;
                bool needsModelView = false;
                bool needsItmv = false;

                var bufferParams = buffer.Parameters;
                for (int pIdx = 0; pIdx < bufferParams.Length; pIdx++)
                {
                    var param = bufferParams[pIdx];
                    if (ReferenceEquals(param, unusedVertexParameter))
                    {
                        continue;
                    }

                    bool isFramePatched = false;
                    if (TryClassifyPerDrawMatrix(param, alignedSize, allowSoft, isForwardAdd, out var matrixKind))
                    {
                        matrixSlots ??= [];
                        matrixSlots.Add(new PerDrawMatrixSlot(param.Offset, (byte)param.Rows, (byte)param.Columns, matrixKind));
                        needsInverseWorld |= matrixKind == PerDrawMatrixKind.WorldToObject;
                        needsModelView |= matrixKind is PerDrawMatrixKind.ModelView or PerDrawMatrixKind.ModelViewProjection or PerDrawMatrixKind.InverseTransposeModelView;
                        needsItmv |= matrixKind == PerDrawMatrixKind.InverseTransposeModelView;
                    }
                    else if (TryClassifyPerDrawVector(param, alignedSize, isSrp, isForwardBase, isForwardAdd, out var vectorKind))
                    {
                        vectorSlots ??= [];
                        vectorSlots.Add(new PerDrawVectorSlot(param.Offset, (byte)param.Columns, param.ArraySize, vectorKind));
                    }
                    else
                    {
                        if (TryClassifyFramePatch(param, alignedSize, scene, out var patchKind))
                        {
                            framePatchSlots ??= [];
                            framePatchSlots.Add(new FramePatchSlot(param, patchKind));
                            needsFrameRefresh = true;
                            isFramePatched = true;
                        }
                        else if (IsFrameDependentParameter(param, scene, draw, grabTextures))
                        {
                            needsFrameRefresh = true;
                        }
                    }

                    if (isFramePatched)
                    {
                        if (!anyPatched)
                        {
                            anyPatched = true;
                            unpatchedParams = new List<ShaderPreviewParameter>(bufferParams.Length);
                            for (int prev = 0; prev < pIdx; prev++)
                            {
                                if (!ReferenceEquals(bufferParams[prev], unusedVertexParameter))
                                {
                                    unpatchedParams.Add(bufferParams[prev]);
                                }
                            }
                        }
                    }
                    else if (anyPatched)
                    {
                        unpatchedParams!.Add(param);
                    }
                }

                ShaderPreviewBuffer? unifiedBindBuffer = anyPatched
                    ? buffer with { Parameters = unpatchedParams!.Count == 0 ? Array.Empty<ShaderPreviewParameter>() : unpatchedParams.ToArray() }
                    : null;

                CompiledConstantBuffer compiled;
                if (matrixSlots is { Count: > 0 } || vectorSlots is { Count: > 0 })
                {
                    var matrixSlotArray = matrixSlots?.ToArray();
                    var vectorSlotArray = vectorSlots?.ToArray();
                    var framePatchArray = framePatchSlots?.ToArray();
                    bool isShadowOrLayerOnly = (matrixSlotArray == null || matrixSlotArray.Length == 0)
                        && vectorSlotArray is { Length: > 0 }
                        && vectorSlotArray.All(static v => v.Kind is PerDrawVectorKind.MainLightShadowParams or PerDrawVectorKind.RenderingLayer);
                    var pureGlobalKey = isShadowOrLayerOnly
                        ? TryBuildPureGlobalKey(buffer, alignedSize, scene, draw, unusedVertexParameter,
                            passDomain, effectiveLinear, isForwardBase, isForwardAdd, allowSoft, grabTextures)
                        : null;

                    if (isShadowOrLayerOnly && pureGlobalKey != null)
                    {
                        if (!_sharedShadowLayerGroups.TryGetValue(pureGlobalKey, out var slGroup))
                        {
                            var slBase = new byte[alignedSize];
                            var slScratch = new byte[alignedSize];
                            if (!needsFrameRefresh)
                            {
                                ShaderPreviewService.BindConstantsInto(
                                    slBase,
                                    scene,
                                    probeDraw,
                                    buffer,
                                    NumericsMatrix4x4.Identity,
                                    ProbeProjection,
                                    NumericsVector3.Zero,
                                    ProbeTargetSize,
                                    activeCaptures,
                                    0f,
                                    0f,
                                    null,
                                    null,
                                    null,
                                    null,
                                    unusedVertexParameter);
                            }
                            slGroup = new SharedShadowLayerBufferGroup(slBase, slScratch);
                            _sharedShadowLayerGroups.Add(pureGlobalKey, slGroup);
                        }

                        compiled = new CompiledConstantBuffer(
                            buffer,
                            buffer.Slot,
                            BufferUpdateFrequency.PerDraw,
                            needsFrameRefresh,
                            gpuBuffer: default,
                            slGroup.BaseData,
                            slGroup.ScratchData,
                            matrixSlotArray,
                            vectorSlotArray,
                            framePatchArray,
                            needsInverseWorld,
                            needsModelView,
                            needsItmv,
                            unifiedBindBuffer,
                            sharedShadowLayer: slGroup);
                        perDrawList.Add(compiled);
                    }
                    else if (!isShadowOrLayerOnly && TryExtractPureGlobalSpecs(buffer, scene, draw, unusedVertexParameter, passDomain, grabTextures,
                        out var spSpecs, out bool spHasCamOrGrabTex, out bool spHasUnusedVertex))
                    {
                        var lightsArray = scene.Lights.Count == 0
                            ? Array.Empty<ShaderPreviewLight>()
                            : scene.Lights as ShaderPreviewLight[] ?? scene.Lights.ToArray();
                        var bucketKey = new SharedPerDrawBucketKey(
                            passDomain,
                            buffer.Name,
                            alignedSize,
                            scene.PipelineKind,
                            scene.PipelineProvider?.GetType(),
                            scene.Geometry,
                            scene.UniversalPipeline,
                            effectiveLinear,
                            scene.SerializedShader,
                            isForwardBase,
                            isForwardAdd,
                            allowSoft,
                            scene.AmbientLinear,
                            draw.Light,
                            lightsArray);

                        bool canMergeSubsets = !spHasCamOrGrabTex && !spHasUnusedVertex;
                        var paramEntries = new List<SharedPerDrawParamEntry>(spSpecs.Length);
                        int specIdx = 0;
                        for (int pIdx = 0; pIdx < bufferParams.Length; pIdx++)
                        {
                            var param = bufferParams[pIdx];
                            if (ReferenceEquals(param, unusedVertexParameter))
                            {
                                continue;
                            }
                            var spec = spSpecs[specIdx++];
                            if (!TryGetParamByteRange(in spec, alignedSize, out int pStart, out int pEnd))
                            {
                                canMergeSubsets = false;
                            }
                            PerDrawMatrixSlot? pMatrix = null;
                            PerDrawVectorSlot? pVector = null;
                            FramePatchSlot? pPatch = null;
                            bool pIsPatched = false;
                            if (TryClassifyPerDrawMatrix(param, alignedSize, allowSoft, isForwardAdd, out var mKind))
                            {
                                pMatrix = new PerDrawMatrixSlot(param.Offset, (byte)param.Rows, (byte)param.Columns, mKind);
                            }
                            else if (TryClassifyPerDrawVector(param, alignedSize, isSrp, isForwardBase, isForwardAdd, out var vKind))
                            {
                                pVector = new PerDrawVectorSlot(param.Offset, (byte)param.Columns, param.ArraySize, vKind);
                            }
                            else if (TryClassifyFramePatch(param, alignedSize, scene, out var fpKind))
                            {
                                pPatch = new FramePatchSlot(param, fpKind);
                                pIsPatched = true;
                            }

                            if (canMergeSubsets)
                            {
                                for (int prev = 0; prev < paramEntries.Count; prev++)
                                {
                                    var prevEntry = paramEntries[prev];
                                    if (pStart < prevEntry.End && prevEntry.Start < pEnd && spec != prevEntry.Spec)
                                    {
                                        canMergeSubsets = false;
                                        break;
                                    }
                                }
                            }
                            paramEntries.Add(new SharedPerDrawParamEntry(spec, param, pStart, pEnd, pMatrix, pVector, pPatch, pIsPatched));
                        }

                        if (!_sharedPerDrawBuffers.TryGetValue(bucketKey, out var bucketList))
                        {
                            bucketList = [];
                            _sharedPerDrawBuffers.Add(bucketKey, bucketList);
                        }

                        SharedPerDrawBufferEntry? sharedPerDraw = null;
                        if (canMergeSubsets)
                        {
                            for (int bIdx = 0; bIdx < bucketList.Count; bIdx++)
                            {
                                if (bucketList[bIdx].IsCompatibleWith(paramEntries))
                                {
                                    sharedPerDraw = bucketList[bIdx];
                                    break;
                                }
                            }
                        }
                        else
                        {
                            for (int bIdx = 0; bIdx < bucketList.Count; bIdx++)
                            {
                                if (!bucketList[bIdx].CanMerge && bucketList[bIdx].HasExactSpecs(paramEntries))
                                {
                                    sharedPerDraw = bucketList[bIdx];
                                    break;
                                }
                            }
                        }

                        if (sharedPerDraw != null)
                        {
                            if (canMergeSubsets && sharedPerDraw.MergeFrom(paramEntries, needsFrameRefresh))
                            {
                                sharedPerDraw.LastUploadedDrawSeq = 0;
                                if (sharedPerDraw.NeedsFrameRefresh)
                                {
                                    sharedPerDraw.BaseLastUpdatedFrameId = 0;
                                }
                                else
                                {
                                    ShaderPreviewService.BindConstantsInto(
                                        sharedPerDraw.BaseData,
                                        scene,
                                        probeDraw,
                                        sharedPerDraw.MergedBuffer,
                                        NumericsMatrix4x4.Identity,
                                        ProbeProjection,
                                        NumericsVector3.Zero,
                                        ProbeTargetSize,
                                        activeCaptures,
                                        0f,
                                        0f,
                                        null,
                                        null,
                                        null,
                                        null,
                                        unusedVertexParameter: null);
                                }
                            }
                        }
                        else
                        {
                            var spBase = new byte[alignedSize];
                            var spScratch = new byte[alignedSize];
                            sharedPerDraw = new SharedPerDrawBufferEntry(
                                buffer.Name,
                                buffer.Slot,
                                alignedSize,
                                spBase,
                                spScratch,
                                gpuBuffer: default,
                                canMergeSubsets,
                                needsFrameRefresh,
                                paramEntries);
                            if (!needsFrameRefresh)
                            {
                                ShaderPreviewService.BindConstantsInto(
                                    spBase,
                                    scene,
                                    probeDraw,
                                    sharedPerDraw.MergedBuffer,
                                    NumericsMatrix4x4.Identity,
                                    ProbeProjection,
                                    NumericsVector3.Zero,
                                    ProbeTargetSize,
                                    activeCaptures,
                                    0f,
                                    0f,
                                    null,
                                    null,
                                    null,
                                    null,
                                    unusedVertexParameter: null);
                            }
                            sharedPerDraw.GpuBuffer = _device.CreateBuffer<byte>(spBase, PreviewBufferKind.Constant, mutable: true);
                            bucketList.Add(sharedPerDraw);
                        }

                        compiled = new CompiledConstantBuffer(
                            buffer,
                            buffer.Slot,
                            BufferUpdateFrequency.PerDraw,
                            needsFrameRefresh,
                            sharedPerDraw.GpuBuffer,
                            sharedPerDraw.BaseData,
                            sharedPerDraw.ScratchData,
                            matrixSlotArray,
                            vectorSlotArray,
                            framePatchArray,
                            needsInverseWorld,
                            needsModelView,
                            needsItmv,
                            unifiedBindBuffer,
                            sharedPerDraw: sharedPerDraw);
                        perDrawList.Add(compiled);
                    }
                    else
                    {
                        var baseData = new byte[alignedSize];
                        if (!needsFrameRefresh)
                        {
                            ShaderPreviewService.BindConstantsInto(
                                baseData,
                                scene,
                                probeDraw,
                                buffer,
                                NumericsMatrix4x4.Identity,
                                ProbeProjection,
                                NumericsVector3.Zero,
                                ProbeTargetSize,
                                activeCaptures,
                                0f,
                                0f,
                                null,
                                null,
                                null,
                                null,
                                unusedVertexParameter);
                        }

                        var scratchData = new byte[alignedSize];
                        bool isPureRenderingLayerOnly = !needsFrameRefresh
                            && (matrixSlotArray == null || matrixSlotArray.Length == 0)
                            && vectorSlotArray is { Length: > 0 }
                            && vectorSlotArray.All(static v => v.Kind == PerDrawVectorKind.RenderingLayer);
                        if (isPureRenderingLayerOnly)
                        {
                            for (int s = 0; s < vectorSlotArray!.Length; s++)
                            {
                                WriteUInt32VectorRaw(baseData, vectorSlotArray[s].Offset, vectorSlotArray[s].Columns, 1u);
                            }
                        }

                        GpuBufferHandle gpuBuf;
                        if (!isShadowOrLayerOnly && passDomain != PerFramePassDomain.Private)
                        {
                            gpuBuf = GetOrCreateSharedDynamicPerDrawBuffer(stageKind, buffer.Slot, alignedSize);
                        }
                        else
                        {
                            gpuBuf = _device.CreateBuffer<byte>(baseData, PreviewBufferKind.Constant, mutable: true);
                            ownedConstantBuffers.Add(gpuBuf);
                        }

                        compiled = new CompiledConstantBuffer(
                            buffer,
                            buffer.Slot,
                            BufferUpdateFrequency.PerDraw,
                            needsFrameRefresh,
                            gpuBuf,
                            baseData,
                            scratchData,
                            matrixSlotArray,
                            vectorSlotArray,
                            framePatchArray,
                            needsInverseWorld,
                            needsModelView,
                            needsItmv,
                            unifiedBindBuffer);
                        if (isPureRenderingLayerOnly)
                        {
                            compiled.HasUploadedStaticState = true;
                            compiled.LastUploadedRenderingLayerMask = 1u;
                        }
                        perDrawList.Add(compiled);
                    }
                }
                else if (needsFrameRefresh)
                {
                    var pureGlobalKey = TryBuildPureGlobalKey(buffer, alignedSize, scene, draw, unusedVertexParameter,
                        passDomain, effectiveLinear, isForwardBase, isForwardAdd, allowSoft, grabTextures);
                    if (pureGlobalKey != null)
                    {
                        if (!_sharedPerFrameBuffers.TryGetValue(pureGlobalKey, out var sharedEntry))
                        {
                            var scratchData = new byte[alignedSize];
                            var gpuBuf = _device.CreateBuffer<byte>(scratchData, PreviewBufferKind.Constant, mutable: true);
                            sharedEntry = new SharedPerFrameBufferEntry(gpuBuf, scratchData);
                            _sharedPerFrameBuffers.Add(pureGlobalKey, sharedEntry);
                        }
                        compiled = new CompiledConstantBuffer(
                            buffer,
                            buffer.Slot,
                            BufferUpdateFrequency.PerFrame,
                            needsFrameRefresh: true,
                            sharedEntry.GpuBuffer,
                            baseData: null,
                            sharedEntry.ScratchData,
                            perDrawMatrices: null,
                            perDrawVectors: null,
                            framePatchSlots?.ToArray(),
                            needsInverseWorld: false,
                            needsModelView: false,
                            needsInverseTransposeModelView: false,
                            unifiedBindBuffer,
                            sharedPerFrame: sharedEntry);
                    }
                    else
                    {
                        var scratchData = new byte[alignedSize];
                        var gpuBuf = _device.CreateBuffer<byte>(scratchData, PreviewBufferKind.Constant, mutable: true);
                        ownedConstantBuffers.Add(gpuBuf);
                        compiled = new CompiledConstantBuffer(
                            buffer,
                            buffer.Slot,
                            BufferUpdateFrequency.PerFrame,
                            needsFrameRefresh: true,
                            gpuBuf,
                            baseData: null,
                            scratchData,
                            perDrawMatrices: null,
                            perDrawVectors: null,
                            framePatchSlots?.ToArray(),
                            needsInverseWorld: false,
                            needsModelView: false,
                            needsInverseTransposeModelView: false,
                            unifiedBindBuffer);
                    }
                }
                else
                {
                    var staticData = ShaderPreviewService.BindConstants(
                        scene,
                        probeDraw,
                        buffer,
                        NumericsMatrix4x4.Identity,
                        ProbeProjection,
                        NumericsVector3.Zero,
                        ProbeTargetSize,
                        activeCaptures,
                        0f,
                        0f,
                        null,
                        null,
                        null,
                        null,
                        unusedVertexParameter);
                    var gpuBuf = _device.CreateBuffer<byte>(staticData, PreviewBufferKind.Constant, mutable: false);
                    ownedConstantBuffers.Add(gpuBuf);
                    compiled = new CompiledConstantBuffer(
                        buffer,
                        buffer.Slot,
                        BufferUpdateFrequency.Static,
                        needsFrameRefresh: false,
                        gpuBuf,
                        baseData: null,
                        scratchData: null,
                        perDrawMatrices: null,
                        perDrawVectors: null,
                        framePatches: null,
                        needsInverseWorld: false,
                        needsModelView: false,
                        needsInverseTransposeModelView: false);
                }

                compiledBuffers[i] = compiled;
                anyNeedsFrameRefresh |= needsFrameRefresh;
                anyNeedsInverseWorld |= needsInverseWorld;
                anyNeedsModelView |= needsModelView;
                anyNeedsItmv |= needsItmv;
            }

            bool usesDynamicPerDrawTextures = false;
            var compiledTextures = new CompiledTextureBinding[stage.Textures.Length];
            for (int i = 0; i < stage.Textures.Length; i++)
            {
                var binding = stage.Textures[i];
                string name = draw.TextureSource(binding.Name);
                if (grabTextures != null && grabTextures.Contains(name))
                {
                    compiledTextures[i] = new CompiledTextureBinding(
                        binding.Slot,
                        binding.SamplerSlot,
                        DynamicTextureKind.CameraOpaque,
                        StaticTexture: default);
                }
                else if (scene.CameraTextures.Contains(name))
                {
                    if (!isSrp)
                    {
                        throw new NotSupportedException($"texture '{binding.Name}' is provided by the camera");
                    }
                    var kind = !ShaderPreviewService.IsCameraDepthInput(name) ? DynamicTextureKind.CameraOpaque
                        : binding.Dimension == ShaderPreviewTextureDimension.Texture2DArray ? DynamicTextureKind.CameraDepthArray
                        : DynamicTextureKind.CameraDepth;
                    compiledTextures[i] = new(binding.Slot, binding.SamplerSlot, kind, default);
                }
                else if (scene.HdrpSettings is { Decals: true } && binding.Dimension == ShaderPreviewTextureDimension.Texture2DArray
                    && name is "_DBufferTexture0" or "_DBufferTexture1" or "_DBufferTexture2" or "_DBufferTexture3")
                {
                    var kind = (DynamicTextureKind)((int)DynamicTextureKind.HdrpDBuffer0 + name[^1] - '0');
                    compiledTextures[i] = new(binding.Slot, binding.SamplerSlot, kind, default);
                }
                else if (scene.UniversalPipeline && binding.Dimension == ShaderPreviewTextureDimension.Texture2D
                    && name is "_DBufferTexture0" or "_DBufferTexture1" or "_DBufferTexture2")
                {
                    var kind = name == "_DBufferTexture1" ? DynamicTextureKind.DecalNormal : DynamicTextureKind.DecalColor;
                    _decalInputs.Add(kind);
                    compiledTextures[i] = new(binding.Slot, binding.SamplerSlot, kind, default);
                }
                else
                {
                    if (!materialTextures.TryGetValue(name, out var gpuTex))
                    {
                        if (!scene.Textures.TryGetValue(name, out var texture))
                        {
                            throw new InvalidDataException($"Texture '{binding.Name}' is unavailable in the scene.");
                        }
                        gpuTex = GetOrUploadSharedTexture(texture, name);
                        materialTextures.Add(name, gpuTex);
                    }

                    var dynKind = ClassifyDynamicTexture(name, binding.Dimension, scene.PipelineKind);
                    if (dynKind is DynamicTextureKind.SpecCube0 or DynamicTextureKind.Lightmap
                        or DynamicTextureKind.LightmapDir or DynamicTextureKind.ShadowMask)
                    {
                        usesDynamicPerDrawTextures = true;
                    }

                    compiledTextures[i] = new CompiledTextureBinding(
                        binding.Slot,
                        binding.SamplerSlot,
                        dynKind,
                        StaticTexture: gpuTex);
                }
            }

            var compiledSamplers = new CompiledSamplerBinding[stage.InlineSamplers.Length];
            for (int i = 0; i < stage.InlineSamplers.Length; i++)
            {
                var binding = stage.InlineSamplers[i];
                var settings = (binding.Filter, binding.Wrap, binding.IsComparison);
                if (!_inlineSamplers.TryGetValue(settings, out var sampler))
                {
                    // Reversed-Z scene rendering requires GEqual + BorderZero for shadow comparison samplers.
                    sampler = _device.CreateSampler(new PreviewSamplerDesc(
                        binding.Filter,
                        binding.Wrap,
                        Comparison: binding.IsComparison,
                        ComparisonFunc: binding.IsComparison ? ShaderPreviewDepth.GEqual : ShaderPreviewDepth.LEqual,
                        BorderZero: binding.IsComparison));
                    _inlineSamplers.Add(settings, sampler);
                }
                compiledSamplers[i] = new CompiledSamplerBinding(binding.Slot, sampler);
            }

            bool usesForwardPlusBuffers = false;
            var structuredList = new List<CompiledStructuredBinding>(stage.StructuredBuffers.Length + declaredStructured.Length);
            HashSet<int>? boundSbSlots = null;
            for (int i = 0; i < stage.StructuredBuffers.Length; i++)
            {
                var binding = stage.StructuredBuffers[i];
                boundSbSlots ??= [];
                if (!boundSbSlots.Add(binding.Slot))
                {
                    continue;
                }

                int declaredStride = FindStructuredStride(declaredStructured, binding.Slot);
                GpuBufferHandle sbHandle;
                if ((draw.StructuredBuffers?.TryGetValue(binding.Name, out var sbData) == true ||
                     scene.StructuredBuffers?.TryGetValue(binding.Name, out sbData) == true) &&
                    sbData != null)
                {
                    sbHandle = GetOrCreateNamedStructuredBuffer(binding.Name, sbData, declaredStride);
                }
                else
                {
                    sbHandle = GetOrCreateDefaultStructuredBuffer(declaredStride > 0 ? declaredStride : 16);
                }

                var dynSbKind = ClassifyDynamicStructuredBuffer(binding.Name, scene.PipelineKind, declaredStride);
                if (dynSbKind is DynamicStructuredKind.AdditionalLights
                    or DynamicStructuredKind.ForwardPlusZBins
                    or DynamicStructuredKind.ForwardPlusTiles)
                {
                    usesForwardPlusBuffers = true;
                }

                structuredList.Add(new CompiledStructuredBinding(binding.Slot, declaredStride, dynSbKind, sbHandle));
            }

            if (isSrp && declaredStructured.Length > 0)
            {
                for (int i = 0; i < declaredStructured.Length; i++)
                {
                    var decl = declaredStructured[i];
                    boundSbSlots ??= [];
                    if (boundSbSlots.Add(decl.Slot))
                    {
                        structuredList.Add(new CompiledStructuredBinding(
                            decl.Slot,
                            decl.Stride,
                            DynamicStructuredKind.None,
                            GetOrCreateDefaultStructuredBuffer(decl.Stride > 0 ? decl.Stride : 16)));
                    }
                }
            }

            return new CompiledStage(
                compiledBuffers,
                perDrawList.ToArray(),
                compiledTextures,
                compiledSamplers,
                structuredList.ToArray(),
                anyNeedsFrameRefresh,
                anyNeedsInverseWorld,
                anyNeedsModelView,
                anyNeedsItmv,
                usesDynamicPerDrawTextures,
                usesForwardPlusBuffers);
        }

        private static DynamicTextureKind ClassifyDynamicTexture(
            string name,
            ShaderPreviewTextureDimension dimension,
            RenderPipelineKind pipelineKind)
        {
            if (pipelineKind == RenderPipelineKind.Hdrp)
            {
                if (dimension == ShaderPreviewTextureDimension.Texture2D
                    && name is "_ExposureTexture" or "_PrevExposureTexture")
                {
                    return DynamicTextureKind.HdrpExposure;
                }
                if (dimension == ShaderPreviewTextureDimension.TextureCubeArray
                    && name is "_SkyTexture" or "_EnvCubemapTextures")
                {
                    return DynamicTextureKind.HdrpSkyCubeArray;
                }
                if (dimension == ShaderPreviewTextureDimension.Cube && name == "_SkyTexture")
                {
                    return DynamicTextureKind.HdrpSkyCube;
                }
                if (dimension == ShaderPreviewTextureDimension.Texture2D && name == "_ShadowmapCascadeAtlas")
                {
                    return DynamicTextureKind.HdrpCascadeShadowAtlas;
                }
                if (dimension == ShaderPreviewTextureDimension.Texture2D && name == "_ShadowmapAtlas")
                {
                    return DynamicTextureKind.HdrpPunctualShadowAtlas;
                }
                if (dimension == ShaderPreviewTextureDimension.Texture2DArray && name == HdrpRenderPipelineProvider.DecalPrepassTextureName)
                {
                    return DynamicTextureKind.HdrpDecalPrepass;
                }
                if (dimension == ShaderPreviewTextureDimension.Texture2D && name == "_CookieAtlas")
                {
                    return DynamicTextureKind.HdrpCookieAtlas;
                }
                if (dimension == ShaderPreviewTextureDimension.Texture2DArray && name == "_AmbientOcclusionTexture")
                {
                    return DynamicTextureKind.HdrpAmbientOcclusion;
                }
            }

            if (dimension == ShaderPreviewTextureDimension.Cube)
            {
                return name switch
                {
                    "unity_SpecCube0" => DynamicTextureKind.SpecCube0,
                    "_GlossyEnvironmentCubeMap" => DynamicTextureKind.GlossyEnvironmentCube,
                    _ => DynamicTextureKind.None
                };
            }

            if (dimension == ShaderPreviewTextureDimension.Texture2D)
            {
                return name switch
                {
                    "urp_ReflProbes_Atlas" => DynamicTextureKind.ReflectionProbeAtlas,
                    "_MainLightShadowmapTexture" => DynamicTextureKind.MainLightShadowMap,
                    "_ShadowMapTexture" or "_ScreenSpaceShadowmapTexture" => DynamicTextureKind.ScreenSpaceShadowMap,
                    "unity_Lightmap" => DynamicTextureKind.Lightmap,
                    "unity_LightmapInd" => DynamicTextureKind.LightmapDir,
                    "unity_ShadowMask" => DynamicTextureKind.ShadowMask,
                    _ => DynamicTextureKind.None
                };
            }

            return DynamicTextureKind.None;
        }

        private static DynamicStructuredKind ClassifyDynamicStructuredBuffer(
            string name,
            RenderPipelineKind pipelineKind,
            int declaredStride) => name switch
        {
            "_AdditionalLightsBuffer" => DynamicStructuredKind.AdditionalLights,
            "urp_ZBinBuffer" => DynamicStructuredKind.ForwardPlusZBins,
            "urp_TileBuffer" => DynamicStructuredKind.ForwardPlusTiles,
            "_DirectionalLightDatas" when pipelineKind == RenderPipelineKind.Hdrp
                && declaredStride is 0 or HdrpRenderPipelineProvider.DirectionalLightDataStride or HdrpRenderPipelineProvider.DirectionalLightDataStrideHdrp17
                => DynamicStructuredKind.HdrpDirectionalLights,
            "_HDDirectionalShadowData" when pipelineKind == RenderPipelineKind.Hdrp
                && declaredStride is 0 or HdrpRenderPipelineProvider.DirectionalShadowDataStride or HdrpRenderPipelineProvider.DirectionalShadowDataStrideHdrp14
                => DynamicStructuredKind.HdrpDirectionalShadowData,
            "_HDShadowDatas" when pipelineKind == RenderPipelineKind.Hdrp
                && declaredStride is 0 or HdrpRenderPipelineProvider.HdShadowDataStride or HdrpRenderPipelineProvider.HdShadowDataStrideHdrp17
                => DynamicStructuredKind.HdrpShadowDatas,
            "_LightDatas" when pipelineKind == RenderPipelineKind.Hdrp
                && declaredStride is 0 or HdrpRenderPipelineProvider.PunctualLightDataStride
                => DynamicStructuredKind.HdrpPunctualLights,
            _ => DynamicStructuredKind.None
        };

        private static bool TryClassifyPerDrawMatrix(
            ShaderPreviewParameter param,
            int alignedBufferSize,
            bool allowSoft,
            bool isForwardAdd,
            out PerDrawMatrixKind kind)
        {
            kind = default;
            if (!param.IsMatrix || param.ArraySize < 1 || param.Type is not (0 or 3))
            {
                return false;
            }
            if (param.Rows is < 1 or > 4 || param.Columns is < 1 or > 4 ||
                (!allowSoft && (param.Rows != 4 || param.Columns != 4)))
            {
                return false;
            }
            int strideBytes = param.Rows * 16;
            if (param.Offset < 0 || param.Offset > alignedBufferSize - strideBytes)
            {
                return false;
            }

            // Support both non-instanced per-draw matrices and 1-instance INSTANCING_ON arrays / unfolded structs at element [0].
            ShaderPreviewService.TryUnwrapInstancedParameterName(param.Name, out string canonicalName, out bool isStructElement0);
            if (!isStructElement0)
            {
                return false;
            }

            switch (canonicalName)
            {
                case "_Object2World":
                case "unity_ObjectToWorld":
                case "unity_MatrixPreviousM":
                    kind = PerDrawMatrixKind.ObjectToWorld;
                    return true;
                case "_World2Object":
                case "unity_WorldToObject":
                case "unity_MatrixPreviousMI":
                    kind = PerDrawMatrixKind.WorldToObject;
                    return true;
                case "glstate_matrix_modelview0":
                case "unity_MatrixMV":
                    kind = PerDrawMatrixKind.ModelView;
                    return true;
                case "glstate_matrix_mvp":
                case "unity_MatrixMVP":
                    kind = PerDrawMatrixKind.ModelViewProjection;
                    return true;
                case "glstate_matrix_invtrans_modelview0":
                case "unity_MatrixITMV":
                    kind = PerDrawMatrixKind.InverseTransposeModelView;
                    return true;
                case "unity_WorldToLight" when isForwardAdd && param.ArraySize == 1:
                case "_LightMatrix0" when isForwardAdd && param.ArraySize == 1:
                    kind = PerDrawMatrixKind.WorldToLight;
                    return true;
                case HdrpRenderPipelineProvider.NormalToWorldUniform when param.ArraySize == 1:
                    kind = PerDrawMatrixKind.HdrpDecalNormalToWorld;
                    return true;
                default:
                    return false;
            }
        }

        private static bool TryClassifyPerDrawVector(
            ShaderPreviewParameter param,
            int alignedBufferSize,
            bool isSrp,
            bool isForwardBase,
            bool isForwardAdd,
            out PerDrawVectorKind kind)
        {
            kind = default;
            ShaderPreviewService.TryUnwrapInstancedParameterName(param.Name, out string canonicalName, out bool isStructElement0);
            if (!isStructElement0)
            {
                return false;
            }

            bool isRenderingLayer = canonicalName is "unity_RenderingLayer" or HdrpRenderPipelineProvider.DecalLayerMaskFromDecalUniform;
            if (param.IsMatrix || (param.Type is not (0 or 3) && !(isRenderingLayer && param.Type is 1 or 5))
                || param.Rows != 1 || param.Columns is < 1 or > 4)
            {
                return false;
            }

            int byteLength = param.Columns * sizeof(float);
            if (param.Offset < 0 || param.ArraySize < 1 || param.Offset + byteLength > alignedBufferSize)
            {
                return false;
            }

            if (param.ArraySize > 1)
            {
                if (isSrp && canonicalName == "unity_LightIndices" && param.ArraySize == 2
                    && param.Offset + (param.ArraySize - 1) * 16 + byteLength <= alignedBufferSize)
                {
                    kind = PerDrawVectorKind.LightIndices;
                    return true;
                }
                if (!isSrp && isForwardBase && canonicalName == "unity_LightColor" && param.ArraySize >= 4
                    && param.Offset + 3 * 16 + byteLength <= alignedBufferSize)
                {
                    kind = PerDrawVectorKind.BuiltInLightColorArray;
                    return true;
                }
            }

            // Element [0] per-draw vectors (covers scalar params and INSTANCING_ON arrays at index 0).
            switch (canonicalName)
            {
                case "_MainLightShadowParams" when isSrp && param.ArraySize == 1:
                    kind = PerDrawVectorKind.MainLightShadowParams;
                    return true;
                case "unity_RenderingLayer" when isSrp:
                    kind = PerDrawVectorKind.RenderingLayer;
                    return true;
                case HdrpRenderPipelineProvider.DecalLayerMaskFromDecalUniform when isSrp:
                    kind = PerDrawVectorKind.HdrpDecalLayerMask;
                    return true;
                case "unity_WorldTransformParams":
                    kind = PerDrawVectorKind.WorldTransformParams;
                    return true;
                case "unity_LightmapST":
                    kind = PerDrawVectorKind.LightmapST;
                    return true;
                case "unity_Lightmap_HDR":
                    kind = PerDrawVectorKind.LightmapHdr;
                    return true;
                case "unity_LightData" when isSrp:
                    kind = PerDrawVectorKind.LightData;
                    return true;
                case "unity_SpecCube0_HDR":
                    kind = PerDrawVectorKind.SpecCube0Hdr;
                    return true;
                case "unity_SpecCube0_BoxMin":
                    kind = PerDrawVectorKind.SpecCube0BoxMin;
                    return true;
                case "unity_SpecCube0_BoxMax":
                    kind = PerDrawVectorKind.SpecCube0BoxMax;
                    return true;
                case "unity_SpecCube0_ProbePosition":
                    kind = PerDrawVectorKind.SpecCube0ProbePosition;
                    return true;
                case "unity_SpecCube0_Rotation":
                    kind = PerDrawVectorKind.SpecCube0Rotation;
                    return true;
                case "unity_4LightPosX0" when !isSrp && isForwardBase && param.ArraySize == 1:
                    kind = PerDrawVectorKind.BuiltIn4LightPosX0;
                    return true;
                case "unity_4LightPosY0" when !isSrp && isForwardBase && param.ArraySize == 1:
                    kind = PerDrawVectorKind.BuiltIn4LightPosY0;
                    return true;
                case "unity_4LightPosZ0" when !isSrp && isForwardBase && param.ArraySize == 1:
                    kind = PerDrawVectorKind.BuiltIn4LightPosZ0;
                    return true;
                case "unity_4LightAtten0" when !isSrp && isForwardBase && param.ArraySize == 1:
                    kind = PerDrawVectorKind.BuiltIn4LightAtten0;
                    return true;
                case "unity_LightColor0" when !isSrp && isForwardBase && param.ArraySize == 1:
                    kind = PerDrawVectorKind.BuiltInLightColor0;
                    return true;
                case "unity_LightColor1" when !isSrp && isForwardBase && param.ArraySize == 1:
                    kind = PerDrawVectorKind.BuiltInLightColor1;
                    return true;
                case "unity_LightColor2" when !isSrp && isForwardBase && param.ArraySize == 1:
                    kind = PerDrawVectorKind.BuiltInLightColor2;
                    return true;
                case "unity_LightColor3" when !isSrp && isForwardBase && param.ArraySize == 1:
                    kind = PerDrawVectorKind.BuiltInLightColor3;
                    return true;
                case "_WorldSpaceLightPos0" when isForwardAdd && param.ArraySize == 1:
                    kind = PerDrawVectorKind.ForwardAddLightPos;
                    return true;
                case "_LightColor0" when isForwardAdd && param.ArraySize == 1:
                    kind = PerDrawVectorKind.ForwardAddLightColor;
                    return true;
            }

            return false;
        }

        private static bool TryClassifyFramePatch(
            ShaderPreviewParameter param,
            int alignedBufferSize,
            ShaderPreviewScene scene,
            out FramePatchKind kind)
        {
            kind = default;
            if (param.Offset < 0 || param.ArraySize < 1)
            {
                return false;
            }

            if (param.IsMatrix)
            {
                if (param.Rows is < 1 or > 4 || param.Columns is < 1 or > 4)
                {
                    return false;
                }
                int totalBytes = param.ArraySize * param.Rows * 16;
                if (param.Offset + totalBytes > alignedBufferSize)
                {
                    return false;
                }

                switch (param.Name)
                {
                    case "_MainLightWorldToShadow":
                        kind = FramePatchKind.MainLightWorldToShadow;
                        return true;
                    case "unity_WorldToShadow":
                        kind = FramePatchKind.BuiltInWorldToShadow;
                        return true;
                    case "unity_World2Shadow0" when param.ArraySize == 1:
                        kind = FramePatchKind.BuiltInWorld2Shadow0;
                        return true;
                    default:
                        return false;
                }
            }

            if (param.Rows != 1 || param.Columns is < 1 or > 4)
            {
                return false;
            }

            int vecBytes = (param.ArraySize - 1) * 16 + param.Columns * sizeof(float);
            if (param.Offset + vecBytes > alignedBufferSize)
            {
                return false;
            }

            switch (param.Name)
            {
                case var name when scene.HasHeightFogVolumes && param.ArraySize == 1 && name.StartsWith("AHF_", StringComparison.Ordinal):
                    kind = FramePatchKind.HeightFog;
                    return true;
                case "_MainLightLayerMask" when param.ArraySize == 1:
                    kind = FramePatchKind.MainLightLayerMask;
                    return true;
                case "_AdditionalLightsPosition" when param.ArraySize > 1:
                    kind = FramePatchKind.AdditionalLightsPosition;
                    return true;
                case "_AdditionalLightsColor" when param.ArraySize > 1:
                    kind = FramePatchKind.AdditionalLightsColor;
                    return true;
                case "_AdditionalLightsAttenuation" when param.ArraySize > 1:
                    kind = FramePatchKind.AdditionalLightsAttenuation;
                    return true;
                case "_AdditionalLightsSpotDir" when param.ArraySize > 1:
                    kind = FramePatchKind.AdditionalLightsSpotDir;
                    return true;
                case "_AdditionalLightsOcclusionProbes" when param.ArraySize > 1:
                case "_AdditionalLightsOcclusionProbeChannels" when param.ArraySize > 1:
                    kind = FramePatchKind.AdditionalLightsOcclusionProbes;
                    return true;
                case "_AdditionalLightsLayerMasks" when param.ArraySize > 1:
                    kind = FramePatchKind.AdditionalLightsLayerMasks;
                    return true;
                case "urp_ZBins" when param.ArraySize > 1:
                case "URP_ZBins" when param.ArraySize > 1:
                    kind = FramePatchKind.ForwardPlusZBins;
                    return true;
                case "urp_Tiles" when param.ArraySize > 1:
                    kind = FramePatchKind.ForwardPlusTiles;
                    return true;
                case "urp_ReflProbes_BoxMin":
                    kind = FramePatchKind.ProbeBoxMin;
                    return true;
                case "urp_ReflProbes_BoxMax":
                    kind = FramePatchKind.ProbeBoxMax;
                    return true;
                case "urp_ReflProbes_ProbePosition":
                    kind = FramePatchKind.ProbePosition;
                    return true;
                case "urp_ReflProbes_MipScaleOffset":
                    kind = FramePatchKind.ProbeMipScaleOffset;
                    return true;
                case "urp_ReflProbes_Rotation":
                    kind = FramePatchKind.ProbeRotation;
                    return true;
                case "urp_ReflProbes_Count" when param.ArraySize == 1:
                    kind = FramePatchKind.ProbeCount;
                    return true;
                case "_FPParams0" when param.ArraySize == 1:
                    kind = FramePatchKind.FpParams0;
                    return true;
                case "_FPParams1" when param.ArraySize == 1:
                    kind = FramePatchKind.FpParams1;
                    return true;
                case "_FPParams2" when param.ArraySize == 1:
                    kind = FramePatchKind.FpParams2;
                    return true;
                case "_DirectionalLightCount" when scene.PipelineKind == RenderPipelineKind.Hdrp && param.ArraySize == 1:
                    kind = FramePatchKind.HdrpDirectionalLightCount;
                    return true;
                case "_WorldDirectionalLightCount" when scene.PipelineKind == RenderPipelineKind.Hdrp && param.ArraySize == 1:
                    kind = FramePatchKind.HdrpWorldDirectionalLightCount;
                    return true;
                case "_IndirectDiffuseLightingMultiplier" when scene.PipelineKind == RenderPipelineKind.Hdrp && param.ArraySize == 1:
                    kind = FramePatchKind.HdrpIndirectDiffuseMultiplier;
                    return true;
                case "_IndirectDiffuseLightingLayers" when scene.PipelineKind == RenderPipelineKind.Hdrp && param.ArraySize == 1:
                    kind = FramePatchKind.HdrpIndirectDiffuseLayers;
                    return true;
                case "_ReflectionLightingMultiplier" when scene.PipelineKind == RenderPipelineKind.Hdrp && param.ArraySize == 1:
                    kind = FramePatchKind.HdrpReflectionMultiplier;
                    return true;
                case "_ReflectionLightingLayers" when scene.PipelineKind == RenderPipelineKind.Hdrp && param.ArraySize == 1:
                    kind = FramePatchKind.HdrpReflectionLayers;
                    return true;
                case "_EnvLightSkyEnabled" when scene.PipelineKind == RenderPipelineKind.Hdrp && param.ArraySize == 1:
                    kind = FramePatchKind.HdrpEnvLightSkyEnabled;
                    return true;
                case "_EnableSkyReflection" when scene.PipelineKind == RenderPipelineKind.Hdrp && param.ArraySize == 1:
                    kind = FramePatchKind.HdrpEnableSkyReflection;
                    return true;
                case HdrpRenderPipelineProvider.CascadeShadowAtlasSizeUniform when scene.PipelineKind == RenderPipelineKind.Hdrp && param.ArraySize == 1:
                    kind = FramePatchKind.HdrpCascadeShadowAtlasSize;
                    return true;
                case HdrpRenderPipelineProvider.ShadowAtlasSizeUniform when scene.PipelineKind == RenderPipelineKind.Hdrp && param.ArraySize == 1:
                    kind = FramePatchKind.HdrpShadowAtlasSize;
                    return true;
                case HdrpRenderPipelineProvider.CascadeShadowCountUniform when scene.PipelineKind == RenderPipelineKind.Hdrp && param.ArraySize == 1:
                    kind = FramePatchKind.HdrpCascadeShadowCount;
                    return true;
                case HdrpRenderPipelineProvider.DirectionalShadowIndexUniform when scene.PipelineKind == RenderPipelineKind.Hdrp && param.ArraySize == 1:
                    kind = FramePatchKind.HdrpDirectionalShadowIndex;
                    return true;
                case HdrpRenderPipelineProvider.EnableDecalLayersUniform when scene.PipelineKind == RenderPipelineKind.Hdrp && param.ArraySize == 1:
                    kind = FramePatchKind.HdrpEnableDecalLayers;
                    return true;
                case "_FogEnabled" when scene.PipelineKind == RenderPipelineKind.Hdrp && param.ArraySize == 1:
                    kind = FramePatchKind.HdrpFogEnabled;
                    return true;
                case "_FogColorMode" when scene.PipelineKind == RenderPipelineKind.Hdrp && param.ArraySize == 1:
                    kind = FramePatchKind.HdrpFogColorMode;
                    return true;
                case "_FogColor" when scene.PipelineKind == RenderPipelineKind.Hdrp && param.ArraySize == 1:
                    kind = FramePatchKind.HdrpFogColor;
                    return true;
                case "_HeightFogBaseHeight" when scene.PipelineKind == RenderPipelineKind.Hdrp && param.ArraySize == 1:
                    kind = FramePatchKind.HdrpHeightFogBaseHeight;
                    return true;
                case "_HeightFogExponents" when scene.PipelineKind == RenderPipelineKind.Hdrp && param.ArraySize == 1:
                    kind = FramePatchKind.HdrpHeightFogExponents;
                    return true;
                case "_HeightFogBaseExtinction" when scene.PipelineKind == RenderPipelineKind.Hdrp && param.ArraySize == 1:
                    kind = FramePatchKind.HdrpHeightFogBaseExtinction;
                    return true;
                case "_HeightFogBaseScattering" when scene.PipelineKind == RenderPipelineKind.Hdrp && param.ArraySize == 1:
                    kind = FramePatchKind.HdrpHeightFogBaseScattering;
                    return true;
                case "_MaxFogDistance" when scene.PipelineKind == RenderPipelineKind.Hdrp && param.ArraySize == 1:
                    kind = FramePatchKind.HdrpMaxFogDistance;
                    return true;
                case "_MipFogParameters" when scene.PipelineKind == RenderPipelineKind.Hdrp && param.ArraySize == 1:
                    kind = FramePatchKind.HdrpMipFogParameters;
                    return true;
                case "_ShapeParamsAndMaxScatterDists" when scene.PipelineKind == RenderPipelineKind.Hdrp && param.ArraySize == 16:
                    kind = FramePatchKind.HdrpShapeParamsAndMaxScatterDists;
                    return true;
                case "_TransmissionTintsAndFresnel0" when scene.PipelineKind == RenderPipelineKind.Hdrp && param.ArraySize == 16:
                    kind = FramePatchKind.HdrpTransmissionTintsAndFresnel0;
                    return true;
                case "_WorldScalesAndFilterRadiiAndThicknessRemaps" when scene.PipelineKind == RenderPipelineKind.Hdrp && param.ArraySize == 16:
                    kind = FramePatchKind.HdrpWorldScalesAndThicknessRemaps;
                    return true;
                case "_DualLobeAndDiffusePower" when scene.PipelineKind == RenderPipelineKind.Hdrp && param.ArraySize == 16:
                    kind = FramePatchKind.HdrpDualLobeAndDiffusePower;
                    return true;
                case "_DiffusionProfileHashTable" when scene.PipelineKind == RenderPipelineKind.Hdrp && param.ArraySize == 16:
                    kind = FramePatchKind.HdrpDiffusionProfileHashTable;
                    return true;
                case "_DiffusionProfileCount" when scene.PipelineKind == RenderPipelineKind.Hdrp && param.ArraySize == 1:
                    kind = FramePatchKind.HdrpDiffusionProfileCount;
                    return true;
                case "_TexturingModeFlags" when scene.PipelineKind == RenderPipelineKind.Hdrp && param.ArraySize == 1:
                    kind = FramePatchKind.HdrpTexturingModeFlags;
                    return true;
                case "_TransmissionFlags" when scene.PipelineKind == RenderPipelineKind.Hdrp && param.ArraySize == 1:
                    kind = FramePatchKind.HdrpTransmissionFlags;
                    return true;
                case "_CookieAtlasSize" when scene.PipelineKind == RenderPipelineKind.Hdrp && param.ArraySize == 1:
                    kind = FramePatchKind.HdrpCookieAtlasSize;
                    return true;
                case "_CookieAtlasData" when scene.PipelineKind == RenderPipelineKind.Hdrp && param.ArraySize == 1:
                    kind = FramePatchKind.HdrpCookieAtlasData;
                    return true;
                case "_AmbientOcclusionParam" when scene.PipelineKind == RenderPipelineKind.Hdrp && param.ArraySize == 1:
                    kind = FramePatchKind.HdrpAmbientOcclusionParam;
                    return true;
                default:
                    return false;
            }
        }

        internal static bool IsFrameDependentParameter(
            ShaderPreviewParameter param,
            ShaderPreviewScene scene,
            ShaderPreviewDraw draw,
            IReadOnlySet<string>? grabTextures = null)
        {
            ShaderPreviewService.TryUnwrapInstancedParameterName(param.Name, out string name, out _);
            if (param.IsMatrix)
            {
                return name is not (
                    "unity_ProbeVolumeWorldToObject"
                    or "_MainLightWorldToLight"
                    or "_MainLightCookieMatrix"
                    or "_GUIClipTextureMatrix"
                    or "unity_GUIClipTextureMatrix"
                    or "unity_MatrixPreviousM"
                    or "unity_MatrixPreviousMI");
            }

            if (name is
                "_WorldSpaceCameraPos"
                or "_ScreenParams"
                or "_ScaledScreenParams"
                or "_ScreenSize"
                or "_ProjectionParams"
                or "_ZBufferParams"
                or "unity_OrthoParams"
                or "_MainLightPosition"
                or "_MainLightColor"
                or "_MainLightLayerMask"
                or "_MainLightOcclusionProbes"
                or "_MainLightOcclusionProbesChannel"
                or "_MainLightShadowParams"
                or "_MainLightShadowmapSize"
                or "_MainLightShadowOffset0"
                or "_MainLightShadowOffset1"
                or "_MainLightShadowOffset2"
                or "_MainLightShadowOffset3"
                or "_CascadeShadowSplitSpheres0"
                or "_CascadeShadowSplitSpheres1"
                or "_CascadeShadowSplitSpheres2"
                or "_CascadeShadowSplitSpheres3"
                or "_CascadeShadowSplitSphereRadii"
                or "_ShadowBias"
                or "_LightDirection"
                or "_LightPosition"
                or "unity_LightShadowBias"
                or "_LightShadowData"
                or "unity_ShadowFadeCenterAndType"
                or "_LightSplitsNear"
                or "_LightSplitsFar"
                or "_SubtractiveShadowColor"
                or "_AdditionalLightsCount"
                or "_AdditionalLightsPosition"
                or "_AdditionalLightsColor"
                or "_AdditionalLightsAttenuation"
                or "_AdditionalLightsSpotDir"
                or "_AdditionalLightsOcclusionProbes"
                or "_AdditionalLightsOcclusionProbeChannels"
                or "_AdditionalLightsLayerMasks"
                or "_FPParams0"
                or "_FPParams1"
                or "_FPParams2"
                or "urp_ZBins"
                or "URP_ZBins"
                or "urp_Tiles"
                or "urp_ReflProbes_BoxMin"
                or "urp_ReflProbes_BoxMax"
                or "urp_ReflProbes_ProbePosition"
                or "urp_ReflProbes_MipScaleOffset"
                or "urp_ReflProbes_Rotation"
                or "urp_ReflProbes_Count"
                or "unity_RenderingLayer"
                or "unity_LightData"
                or "unity_LightIndices"
                or "unity_4LightPosX0"
                or "unity_4LightPosY0"
                or "unity_4LightPosZ0"
                or "unity_4LightAtten0"
                or "unity_FogParams"
                or "unity_FogColor"
                or "unity_SpecCube0_HDR"
                or "unity_SpecCube0_BoxMin"
                or "unity_SpecCube0_BoxMax"
                or "unity_SpecCube0_ProbePosition"
                or "unity_SpecCube0_Rotation"
                or "_GlossyEnvironmentCubeMap_HDR"
                or "unity_Lightmap_HDR"
                or "unity_LightmapST"
                or "unity_LightmapFade"
                or "_WorldSpaceLightPos0"
                or "_LightColor0"
                or "unity_SHAr"
                or "unity_SHAg"
                or "unity_SHAb"
                or "unity_SHBr"
                or "unity_SHBg"
                or "unity_SHBb"
                or "unity_SHC"
                or "unity_AmbientSky"
                or "unity_AmbientEquator"
                or "unity_AmbientGround"
                or "glstate_lightmodel_ambient"
                or "UNITY_LIGHTMODEL_AMBIENT"
                or "_GlossyEnvironmentColor"
                or "glossyEnvironmentColor"
                or "unity_IndirectSpecColor"
                or "_Time"
                or "_TimeParameters"
                or "_LastTimeParameters"
                or "_SinTime"
                or "_CosTime"
                or "unity_DeltaTime"
                or "_WaveOffset"
                or "_WaveAndDistance"
                or "_CameraPosition"
                or "_CameraDirection"
                or "_CameraRight"
                or "_CameraUp"
                or "_TreeBillboardCameraRight"
                or "_TreeBillboardCameraUp"
                or "_TreeBillboardCameraFront"
                or "_TreeBillboardCameraPos"
                or "_CameraWS"
                or "_HeightParams"
                or "_SunPosition"
                or "_SunColor"
                or "_CurveParams"
                or "_Screen"
                or "_Phase"
                or "_ProjInfo"
                or "_PixelsPerMeterAtOneMeter"
                or "CameraFoward")
            {
                return true;
            }

            if (name.StartsWith("unity_LightPosition", StringComparison.Ordinal)
                || name.StartsWith("unity_LightColor", StringComparison.Ordinal))
            {
                return true;
            }

            if (scene.PipelineKind == RenderPipelineKind.Hdrp && name is
                "_ViewForward"
                or "_FrustumPlanes"
                or "_ShadowFrustumPlanes"
                or "_DirectionalLightCount"
                or "_WorldDirectionalLightCount"
                or "_IndirectDiffuseLightingMultiplier"
                or "_IndirectDiffuseLightingLayers"
                or "_ReflectionLightingMultiplier"
                or "_ReflectionLightingLayers"
                or "_EnvLightSkyEnabled"
                or "_EnableSkyReflection"
                or HdrpRenderPipelineProvider.CascadeShadowAtlasSizeUniform
                or HdrpRenderPipelineProvider.ShadowAtlasSizeUniform
                or HdrpRenderPipelineProvider.CascadeShadowCountUniform
                or HdrpRenderPipelineProvider.DirectionalShadowIndexUniform
                or HdrpRenderPipelineProvider.EnableDecalLayersUniform
                or "_FogEnabled"
                or "_FogColorMode"
                or "_FogColor"
                or "_HeightFogBaseHeight"
                or "_HeightFogExponents"
                or "_HeightFogBaseExtinction"
                or "_HeightFogBaseScattering"
                or "_MaxFogDistance"
                or "_MipFogParameters"
                or "_ShapeParamsAndMaxScatterDists"
                or "_TransmissionTintsAndFresnel0"
                or "_WorldScalesAndFilterRadiiAndThicknessRemaps"
                or "_DualLobeAndDiffusePower"
                or "_DiffusionProfileHashTable"
                or "_DiffusionProfileCount"
                or "_TexturingModeFlags"
                or "_TransmissionFlags"
                or "_CookieAtlasSize"
                or "_CookieAtlasData"
                or "_NumTileFtplX"
                or "_NumTileFtplY"
                or "_NumTileClusteredX"
                or "_NumTileClusteredY"
                or "_PostProcessScreenSize"
                or "_CoarseStencilBufferSize")
            {
                return true;
            }

            if (name.EndsWith("_TexelSize", StringComparison.Ordinal))
            {
                string slot = name[..^"_TexelSize".Length];
                string textureName = draw.TextureSource(slot);
                if (scene.CameraTextures.Contains(textureName) || (grabTextures != null && grabTextures.Contains(textureName)))
                {
                    return true;
                }
            }

            if (name.EndsWith("_ST", StringComparison.Ordinal))
            {
                string baseName = name[..^3];
                if (scene.CameraTextures.Contains(baseName) || (grabTextures != null && grabTextures.Contains(baseName)))
                {
                    return true;
                }
            }

            if (scene.PipelineKind is RenderPipelineKind.CustomSrp or RenderPipelineKind.Hdrp &&
                !scene.Values.ContainsKey(name) &&
                (name.Contains("Camera", StringComparison.OrdinalIgnoreCase)
                 || name.Contains("EyePos", StringComparison.OrdinalIgnoreCase)
                 || name.Contains("ViewPos", StringComparison.OrdinalIgnoreCase)
                 || name.Contains("Screen", StringComparison.OrdinalIgnoreCase)
                 || name.Contains("Resolution", StringComparison.OrdinalIgnoreCase)
                 || name.Contains("Time", StringComparison.OrdinalIgnoreCase)
                 || name.EndsWith("_TexelSize", StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }

            return false;
        }

        private static (int Slot, int Stride)[] ExtractStructuredBufferStrides(byte[] bytecode)
        {
            ReadOnlySpan<byte> span = bytecode;
            if (span.Length < 32 || !span[..4].SequenceEqual("DXBC"u8))
            {
                return [];
            }

            uint totalSize = BinaryPrimitives.ReadUInt32LittleEndian(span[24..]);
            if (totalSize != (uint)span.Length)
            {
                return [];
            }

            uint count = BinaryPrimitives.ReadUInt32LittleEndian(span[28..]);
            if (count > 64 || count * 4 > (uint)(span.Length - 32))
            {
                return [];
            }

            ReadOnlySpan<byte> program = default;
            for (uint i = 0; i < count; i++)
            {
                uint offset = BinaryPrimitives.ReadUInt32LittleEndian(span[(int)(32 + i * 4)..]);
                if (offset < 32 + count * 4 || offset > (uint)(span.Length - 8))
                {
                    return [];
                }
                var chunk = span[(int)offset..];
                uint len = BinaryPrimitives.ReadUInt32LittleEndian(chunk[4..]);
                if (len > (uint)(chunk.Length - 8))
                {
                    return [];
                }
                if (chunk[..4].SequenceEqual("SHDR"u8) || chunk[..4].SequenceEqual("SHEX"u8))
                {
                    program = chunk.Slice(8, (int)len);
                    break;
                }
            }

            if (program.Length < 8 || (program.Length & 3) != 0)
            {
                return [];
            }

            List<(int Slot, int Stride)>? decls = null;
            int pos = 8;
            while (pos + 4 <= program.Length)
            {
                uint token = BinaryPrimitives.ReadUInt32LittleEndian(program[pos..]);
                uint opcode = token & 0x7FFu;
                uint words = opcode == 53u
                    ? (pos + 8 <= program.Length ? BinaryPrimitives.ReadUInt32LittleEndian(program[(pos + 4)..]) : 0u)
                    : (token >> 24) & 0x7Fu;
                if (words == 0 || words > (uint)((program.Length - pos) / 4))
                {
                    break;
                }

                if (opcode == 162u && words == 4u && (token & 0x80000000u) == 0)
                {
                    uint operand = BinaryPrimitives.ReadUInt32LittleEndian(program[(pos + 4)..]);
                    if (((operand >> 20) & 3u) == 1u && (operand & 0x9FC00000u) == 0)
                    {
                        uint slot = BinaryPrimitives.ReadUInt32LittleEndian(program[(pos + 8)..]);
                        uint stride = BinaryPrimitives.ReadUInt32LittleEndian(program[(pos + 12)..]);
                        if (slot < 128u && stride is >= 4u and <= 4096u && (stride & 3u) == 0)
                        {
                            decls ??= [];
                            decls.Add(((int)slot, (int)stride));
                        }
                    }
                }

                pos += (int)words * 4;
            }

            return decls is { Count: > 0 } ? decls.ToArray() : [];
        }

        private static int FindStructuredStride((int Slot, int Stride)[] decls, int slot)
        {
            for (int i = 0; i < decls.Length; i++)
            {
                if (decls[i].Slot == slot)
                {
                    return decls[i].Stride;
                }
            }
            return 0;
        }

        private ShaderPreviewRenderer.GpuTexture GetOrUploadSharedTexture(
            ShaderPreviewTexture texture,
            string name,
            bool generateMips = false,
            bool retainReferenceCache = true)
        {
            bool effectiveGenMips = generateMips
                && texture.Dimension == ShaderPreviewTextureDimension.Texture2D
                && texture.MipCount == 1
                && !texture.BlockCompressed
                && texture.Width > 1
                && texture.Height > 1;
            var refKey = (texture, effectiveGenMips);
            if (retainReferenceCache && _texturesByReference.TryGetValue(refKey, out var cachedByRef))
            {
                return cachedByRef;
            }

            var key = SharedTextureKey.Create(texture, effectiveGenMips);
            if (!_sharedTextures.TryGetValue(key, out var gpu))
            {
                gpu = ShaderPreviewRenderer.UploadTexture(_device, texture, name, mutable: false, generateMips: effectiveGenMips);
                _sharedTextures.Add(key, gpu);
            }

            if (retainReferenceCache)
            {
                _texturesByReference[refKey] = gpu;
            }
            return gpu;
        }

        private GpuBufferHandle GetOrCreateNamedStructuredBuffer(string name, ShaderPreviewStructuredBufferData data, int declaredStride)
        {
            int stride = declaredStride > 0 ? declaredStride : Math.Max(4, data.Stride);
            string key = $"{name}@{stride}";
            if (!_namedStructuredBuffers.TryGetValue(key, out var handle))
            {
                byte[] payload = data.Data;
                if (payload.Length == 0 || payload.Length % stride != 0)
                {
                    int alignedBytes = Math.Max(stride, ((payload.Length + stride - 1) / stride) * stride);
                    var padded = new byte[alignedBytes];
                    payload.AsSpan(0, Math.Min(payload.Length, alignedBytes)).CopyTo(padded);
                    payload = padded;
                }
                handle = _device.CreateBuffer(payload, PreviewBufferKind.StructuredShaderResource, mutable: false, structureStride: stride);
                _namedStructuredBuffers.Add(key, handle);
            }
            return handle;
        }

        private GpuBufferHandle GetOrCreateDefaultStructuredBuffer(int stride)
        {
            int normalizedStride = Math.Max(4, (stride + 3) & ~3);
            if (!_defaultStructuredBuffers.TryGetValue(normalizedStride, out var handle))
            {
                handle = _device.CreateBuffer(new byte[checked(64 * normalizedStride)], PreviewBufferKind.StructuredShaderResource, mutable: false, structureStride: normalizedStride);
                _defaultStructuredBuffers.Add(normalizedStride, handle);
            }
            return handle;
        }

        private SceneGpuPass GetPass(LegacyShaderPreviewPass pass, PreviewTextureFormat[]? targetFormats = null)
        {
            if (_passes.TryGetValue(pass, out var gpu) && gpu.ColorTargetFormats == targetFormats && gpu.Pipeline.IsValid)
            {
                return gpu;
            }

            var attributes = ShaderPreviewRenderer.ExtractVertexAttributes(pass.Vertex.Bytecode, usesSecondaryUv: true, uiElements: false);
            var pipeline = GetOrCreateGraphicsPipeline(
                pass.Vertex,
                pass.Fragment,
                pass.State,
                attributes,
                depthOnly: false,
                frontCounterClockwise: true,
                geometry: pass.Geometry,
                hull: pass.Hull,
                domain: pass.Domain,
                targetFormats: targetFormats);
            var vertexDecls = ExtractStructuredBufferStrides(pass.Vertex.Bytecode);
            var fragmentDecls = ExtractStructuredBufferStrides(pass.Fragment.Bytecode);
            var geometryDecls = pass.Geometry != null ? ExtractStructuredBufferStrides(pass.Geometry.Bytecode) : [];
            var hullDecls = pass.Hull != null ? ExtractStructuredBufferStrides(pass.Hull.Bytecode) : [];
            var domainDecls = pass.Domain != null ? ExtractStructuredBufferStrides(pass.Domain.Bytecode) : [];
            gpu = new SceneGpuPass(
                pipeline,
                attributes,
                ShaderPreviewRenderer.FindUnusedVertexTransform(pass),
                vertexDecls,
                fragmentDecls,
                geometryDecls,
                hullDecls,
                domainDecls,
                targetFormats);
            _passes[pass] = gpu;
            return gpu;
        }

        private SceneGpuPass GetDepthPassMeta(LegacyShaderPreviewPass pass)
        {
            if (_passes.TryGetValue(pass, out var gpu))
            {
                return gpu;
            }

            var attributes = ShaderPreviewRenderer.ExtractVertexAttributes(pass.Vertex.Bytecode, usesSecondaryUv: true, uiElements: false);
            var vertexDecls = ExtractStructuredBufferStrides(pass.Vertex.Bytecode);
            var fragmentDecls = ExtractStructuredBufferStrides(pass.Fragment.Bytecode);
            var geometryDecls = pass.Geometry != null ? ExtractStructuredBufferStrides(pass.Geometry.Bytecode) : [];
            var hullDecls = pass.Hull != null ? ExtractStructuredBufferStrides(pass.Hull.Bytecode) : [];
            var domainDecls = pass.Domain != null ? ExtractStructuredBufferStrides(pass.Domain.Bytecode) : [];
            gpu = new SceneGpuPass(
                default,
                attributes,
                ShaderPreviewRenderer.FindUnusedVertexTransform(pass),
                vertexDecls,
                fragmentDecls,
                geometryDecls,
                hullDecls,
                domainDecls);
            _passes.Add(pass, gpu);
            return gpu;
        }

        private GpuGraphicsPipelineHandle GetOrCreateGraphicsPipeline(
            ShaderPreviewStage vertex,
            ShaderPreviewStage? fragment,
            ShaderPreviewState state,
            PreviewVertexAttribute[] attributes,
            bool depthOnly,
            bool frontCounterClockwise = true,
            bool keepFragmentForDepthOnly = false,
            ShaderPreviewStage? geometry = null,
            ShaderPreviewStage? hull = null,
            ShaderPreviewStage? domain = null,
            PreviewTextureFormat[]? targetFormats = null)
        {
            var reversedState = AdaptStateForReversedZ(state);
            bool includeFragment = !depthOnly || (keepFragmentForDepthOnly && fragment != null);
            var key = new PipelineCacheKey(
                reversedState,
                BytecodeDigest.Compute(vertex.Bytecode),
                includeFragment ? BytecodeDigest.Compute(fragment?.Bytecode) : default,
                BytecodeDigest.Compute(geometry?.Bytecode),
                BytecodeDigest.Compute(hull?.Bytecode),
                BytecodeDigest.Compute(domain?.Bytecode),
                depthOnly,
                frontCounterClockwise,
                targetFormats);
            if (_pipelines.TryGetValue(key, out var cached))
            {
                return cached;
            }

            var pipeline = _device.CreateGraphicsPipeline(new PreviewGraphicsPipelineDesc(
                Vertex: vertex,
                Fragment: includeFragment ? fragment : null,
                State: reversedState,
                VertexAttributes: attributes,
                VertexStride: ShaderPreviewRenderer.VertexStride,
                Geometry: geometry,
                Hull: hull,
                Domain: domain,
                DepthOnly: depthOnly,
                ColorTargetCount: depthOnly ? 0 : targetFormats?.Length ?? 1,
                ColorTargetFormats: targetFormats,
                ColorTargetBlends: depthOnly ? null : state.ColorTargetBlends,
                FrontCounterClockwise: frontCounterClockwise));
            _pipelines.Add(key, pipeline);
            return pipeline;
        }

        private readonly GpuTextureHandle[] _gbufferExtraTargets = new GpuTextureHandle[2];

        private void EnsureGBufferTargets(int width, int height, bool lightLayers)
        {
            if (_gbuffer0.IsValid && _gbufferWidth == width && _gbufferHeight == height)
            {
                if (lightLayers && !_hdrpLightLayerTarget.IsValid) AllocateLightLayerTarget(width, height);
                return;
            }

            ReleaseGBufferTargets();
            var usage = PreviewTextureUsage.RenderTarget | PreviewTextureUsage.ShaderResource;
            _gbuffer0 = _device.CreateTexture(new PreviewTextureDesc(width, height, SceneGBufferFormats[0], usage));
            _gbuffer1 = _device.CreateTexture(new PreviewTextureDesc(width, height, SceneGBufferFormats[1], usage));
            _gbuffer2 = _device.CreateTexture(new PreviewTextureDesc(width, height, SceneGBufferFormats[2], usage));
            _gbuffer3 = _device.CreateTexture(new PreviewTextureDesc(width, height, SceneGBufferFormats[3], usage));
            _gbufferExtraTargets[0] = _gbuffer2;
            _gbufferExtraTargets[1] = _gbuffer3;
            if (lightLayers) AllocateLightLayerTarget(width, height);
            _gbufferWidth = width;
            _gbufferHeight = height;
        }

        private void ReleaseGBufferTargets()
        {
            ReleaseTexture(_gbuffer0);
            ReleaseTexture(_gbuffer1);
            ReleaseTexture(_gbuffer2);
            ReleaseTexture(_gbuffer3);
            ReleaseTexture(_hdrpLightLayerTarget);
            _hdrpLightLayerTarget = default;
            _gbuffer0 = default;
            _gbuffer1 = default;
            _gbuffer2 = default;
            _gbuffer3 = default;
            _gbufferExtraTargets[0] = default;
            _gbufferExtraTargets[1] = default;
            _gbufferWidth = 0;
            _gbufferHeight = 0;
        }

        private void EnsureSceneDeferredResolveResources()
        {
            if (_gbufferResolveInitialized)
            {
                return;
            }

            _gbufferResolvePipeline = CreateDeferredResolvePipeline(SceneRendererBuiltinShaders.CreateStage(SceneDeferredResolvePsBytecode.Value));
            _gbufferResolveCb = _device.CreateBuffer<NumericsVector4>([default, default, default], PreviewBufferKind.Constant, mutable: true);
            _gbufferResolveSampler = _device.CreateSampler(new PreviewSamplerDesc(FilterMode: 0, WrapMode: 1));
            _gbufferResolveInitialized = true;
        }

        private GpuGraphicsPipelineHandle CreateDeferredResolvePipeline(ShaderPreviewStage fragment) =>
            _device.CreateGraphicsPipeline(new PreviewGraphicsPipelineDesc(
                Vertex: SceneRendererBuiltinShaders.CreateStage(SceneRendererBuiltinShaders.FullscreenVs),
                Fragment: fragment,
                State: new ShaderPreviewState
                {
                    Cull = ShaderPreviewCull.Off,
                    ZTest = ShaderPreviewDepth.Always,
                    ZWrite = false,
                    Blend = false
                },
                VertexAttributes: SceneRendererBuiltinShaders.FullscreenVertexAttributes,
                VertexStride: 0));

        private void DrawDeferredOpaques(SceneFrameContext frame, HashSet<int> rendered, CancellationToken token)
        {
            if (_opaqueDeferredScratch.Count > 0)
            {
                DrawDeferredGBufferList(_opaqueDeferredScratch, frame, rendered, token);
                ResolveUrpGBuffer(frame);
            }
            if (_hdrpDeferredScratch.Count > 0)
            {
                bool prevSsaoReady = frame.HdrpSsaoReady;
                frame.HdrpSsaoReady = false;
                DrawDeferredGBufferList(_hdrpDeferredScratch, frame, rendered, token);
                frame.HdrpSsaoReady = prevSsaoReady;
                if (IsHdrpSsaoActive(frame) && !frame.HdrpSsaoReady)
                {
                    RenderHdrpSsao(frame);
                }
                ResolveHdrpGBuffer(frame);
            }
        }

        private void DrawDeferredGBufferList(
            List<Scene3DShaderDraw> deferredOpaques,
            SceneFrameContext frameCtx,
            HashSet<int> rendered,
            CancellationToken token)
        {
            if (deferredOpaques.Count > 1) deferredOpaques.Sort(_opaqueSortComparison);
            bool layers = ReferenceEquals(deferredOpaques, _hdrpDeferredScratch) &&
                _materials[deferredOpaques[0].MaterialKey].Scene.HdrpSettings is { LightLayers: true };
            EnsureGBufferTargets(frameCtx.Width, frameCtx.Height, layers);
            _device.ClearBindings();
            _device.ClearColor(_gbuffer0, NumericsVector4.Zero);
            _device.ClearColor(_gbuffer1, NumericsVector4.Zero);
            // Both lighting passes discard untouched pixels marked in the floating-point RT2.
            _device.ClearColor(_gbuffer2, new NumericsVector4(-2f, -2f, -2f, -2f));
            _device.ClearColor(_gbuffer3, NumericsVector4.Zero);
            if (layers)
            {
                bool isHdrp17 = ResolveHdrpGeneration(frameCtx) >= 17;
                _device.ClearColor(_hdrpLightLayerTarget, isHdrp17
                    ? new NumericsVector4(0f, 1f / 255f, 0.5f, 0.5f)
                    : new NumericsVector4(0f, 0f, 0f, 1f / 255f));
            }
            DrawGeometryList(deferredOpaques, frameCtx, rendered, token, _gbuffer0, _gbuffer1,
                layers ? _hdrpGBufferExtra : _gbufferExtraTargets);
        }

        private void DrawGeometryList(List<Scene3DShaderDraw> items, SceneFrameContext frameCtx, HashSet<int> rendered,
            CancellationToken token, GpuTextureHandle colorTarget, GpuTextureHandle secondary = default,
            IReadOnlyList<GpuTextureHandle>? extra = null, bool depthOnly = false)
        {
            var bindState = default(PassBindState);
            bindState.LastLightmapIndex = int.MinValue;
            bindState.LastFallbackMaterialKey = int.MinValue;
            bool rebindPerDrawCbSlot = _device.BackendKind != ShaderPreviewBackendKind.Direct3D11;

            for (int i = 0; i < items.Count; i++)
            {
                token.ThrowIfCancellationRequested();
                var item = items[i];
                if (depthOnly && item.IsFallbackPbr) continue;
                var material = _materials[item.MaterialKey];
                if (depthOnly && !ShouldDrawHdrpDepthPrepassItem(in item, material, frameCtx)) continue;
                var mesh = _meshes[item.MeshKey];
                var drawCtx = default(DrawContext);
                ResolvePerDrawEnvironment(in item, frameCtx, ref drawCtx);
                var matrixCache = new DrawMatrixCache
                {
                    World = item.WorldUnity,
                    IsMirrored = IsMirroredTransform(item.WorldUnity)
                };

                bool drawn = false;
                long deferredDrawSeq = ++_drawSeq;
                int passCount = depthOnly ? 1 : material.Passes.Length;
                for (int passIdx = 0; passIdx < passCount; passIdx++)
                {
                    var compiledPass = depthOnly ? material.HdrpDepthPass! : material.Passes[passIdx];
                    try
                    {
                        DrawRealObject(
                            colorTarget,
                            material,
                            compiledPass,
                            in mesh,
                            ref matrixCache,
                            ref bindState,
                            frameCtx,
                            ref drawCtx,
                            useOverlayTransparentBlend: false,
                            rebindPerDrawCbSlot,
                            secondaryColorTarget: secondary,
                            additionalColorTargets: extra,
                            drawSeq: deferredDrawSeq, depthOnly: depthOnly);
                        drawn = true;
                    }
                    catch (Exception ex) when (!depthOnly && !material.IsHdrpMeshDecal &&
                        ex is InvalidDataException or NotSupportedException or InvalidOperationException)
                    {
                        bindState = default;
                        bindState.LastLightmapIndex = int.MinValue;
                        bindState.LastFallbackMaterialKey = int.MinValue;
                        if (_warnedPassErrors.Add((item.MaterialKey, compiledPass.Operation.Pass.PassName)))
                        {
                            Logger.Warning($"Scene deferred pass '{compiledPass.Operation.Pass.PassName}' was skipped: {ex.Message}");
                        }
                    }
                }

                if (drawn && !depthOnly)
                {
                    rendered.Add(item.ItemIndex);
                }
            }
        }

        private void ResolveUrpGBuffer(SceneFrameContext frame)
        {
            EnsureSceneDeferredResolveResources();
            ReadOnlySpan<NumericsVector4> cb =
                [new(frame.MainLightDirLH, 0), new(frame.MainLightColorLinear, 1), new(frame.AmbientEquatorLinear, 1)];
            _device.UpdateBuffer<NumericsVector4>(_gbufferResolveCb, cb);
            DrawDeferredResolve(frame, _gbufferResolvePipeline, _gbufferResolveCb,
                [_gbuffer0, _gbuffer2, _gbuffer3], _gbufferResolveSampler);
        }

        private GpuTextureHandle _hdrpLtcLutImage;
        private GpuTextureHandle _hdrpFgdLutImage;

        private void ResolveHdrpGBuffer(SceneFrameContext frame)
        {
            var lightColor = frame.MainLightColorLinear;
            if (frame.SceneLighting is { UseSceneLights: true } lighting)
            {
                lightColor = lighting.MainLightInfo is { Kind: LightType.Directional, IsRealtimeContributor: true } sun
                    ? SrgbVectorToLinear(sun.EffectiveColorRgb) * sun.Intensity : NumericsVector3.Zero;
            }
            Span<NumericsVector4> cb = stackalloc NumericsVector4[HdrpDeferredLighting.SceneConstantVectorCount];
            cb.Clear();
            cb[0] = new(frame.MainLightDirLH, 0);
            cb[1] = new(lightColor, 1);
            HdrpDeferredLighting.WriteCamera(cb, frame.View, frame.RenderProjection, frame.Width, frame.Height);
            bool layers = _materials[_hdrpDeferredScratch[0].MaterialKey].Scene.HdrpSettings is { LightLayers: true };
            int hdrpGen = ResolveHdrpGeneration(frame);
            if (!_hdrpResolvePipeline.IsValid)
                _hdrpResolvePipeline = CreateDeferredResolvePipeline(HdrpDeferredLighting.SceneFragment.Value);
            uint lightMask = frame.SceneLighting?.MainLightInfo?.RenderingLayerMask ?? 0xFFFFu;
            uint tileWords = PrepareHdrpLightTiles(frame);
            cb[8] = new(Bits(lightMask & 0xFFFFu), Bits(tileWords), Bits(layers ? 1u : 0u), Bits(HdrpLobes(frame.SceneLighting?.MainLightInfo?.Hdrp)));
            bool hasIbl = frame.HdrpDeferredIblCube.IsValid && frame.HdrpDeferredIblIntensity > 0f;
            cb[9] = new(
                frame.HdrpAutoExposureActive ? -1f : frame.HdrpExposureMultiplier,
                hasIbl ? frame.HdrpDeferredIblIntensity : 0f,
                hasIbl ? frame.HdrpDeferredIblMaxMip : 0f,
                Bits(frame.HdrpDeferredIblLayers & 0xFFFFu));
            cb[10] = frame.HdrpCascadeShadowAtlasSize;
            cb[11] = frame.HdrpShadowAtlasSize;
            cb[12] = new(frame.HdrpDirectionalShadowTintLinear, frame.HdrpDirectionalShadowActive ? frame.HdrpDirectionalShadowDimmer : 0f);
            cb[13] = new(
                Bits(unchecked((uint)(frame.HdrpDirectionalShadowActive ? frame.HdrpDirectionalShadowIndex : -1))),
                Bits(frame.HdrpDirectionalShadowActive ? frame.HdrpCascadeShadowCount : 0u),
                frame.HdrpDirectionalShadowPenumbraTint,
                Bits((uint)hdrpGen));
            var camHdrp = frame.SceneLighting?.Camera?.Hdrp;
            FillHdrpFogAndExtraResolveCb(cb, frame, skyOnlyPass: false,
                skySolidColor: camHdrp?.ClearColorMode == Scene3DHdrpClearColorMode.Color,
                skyBackgroundHdr: camHdrp?.BackgroundColorHdr ?? NumericsVector4.Zero);

            if (!_hdrpResolveCb.IsValid)
                _hdrpResolveCb = _device.CreateBuffer<NumericsVector4>(cb, PreviewBufferKind.Constant, mutable: true);
            else
                _device.UpdateBuffer<NumericsVector4>(_hdrpResolveCb, cb);

            EnsureCubemapBakeResources();
            EnsureHdrpShadowBaseResources();
            if (!_hdrpDiffusionProfilesCb.IsValid)
                UpdateHdrpDiffusionProfiles(frame.SceneLighting?.Environment?.HdrpVolumes?.DiffusionProfiles, frame);
            if (!_hdrpLtcLutImage.IsValid)
                _hdrpLtcLutImage = GetOrUploadSharedTexture(HdrpLtcLut.Texture, "__hdrp_ltc_lut").Image;
            if (!_hdrpFgdLutImage.IsValid)
                _hdrpFgdLutImage = GetOrUploadSharedTexture(HdrpDeferredLighting.PreintegratedFgd, "__hdrp_fgd_lut").Image;

            var envCube = hasIbl ? frame.HdrpDeferredIblCube : EnsureHdrpBlackCube();
            var cascadeAtlas = frame.HdrpDirectionalShadowActive && _hdrpCascadeShadowAtlas.IsValid
                ? _hdrpCascadeShadowAtlas : _hdrpShadowDummyDepth;
            var punctualAtlas = frame.HdrpPunctualShadowActive && _hdrpPunctualShadowAtlas.IsValid
                ? _hdrpPunctualShadowAtlas : _hdrpShadowDummyDepth;
            var cookieAtlas = _hdrpCookieAtlas.IsValid && _hdrpCookieTiles.Count > 0
                ? _hdrpCookieAtlas : EnsureHdrpWhite2D();
            var probeCubes = frame.HdrpActiveProbeCount > 0 && _hdrpActiveProbeCubeArray.IsValid
                ? _hdrpActiveProbeCubeArray : EnsureHdrpBlackCubeArray();
            var aoTex = frame.HdrpSsaoReady && _hdrpAoTexture.IsValid
                ? _hdrpAoTexture : EnsureHdrpBlack2DArray();
            var expTex = _hdrpExposureTexture.IsValid
                ? _hdrpExposureTexture : EnsureHdrpNeutralAutoExpTexture();

            ReadOnlySpan<GpuTextureHandle> inputs = [_gbuffer0, _gbuffer1, _gbuffer2, _gbuffer3, _depthTexture, _hdrpLightLayerTarget];
            ReadOnlySpan<(int Slot, GpuBufferHandle Buffer)> structuredAll =
                [(6, _hdrpLightBuffer), (7, _hdrpTileBuffer), (11, _hdrpDirectionalShadowDataBuffer), (12, _hdrpShadowDatasBuffer), (16, _hdrpActiveProbesBuffer)];
            ReadOnlySpan<(int Slot, GpuBufferHandle Buffer)> structured = tileWords == 0 ? structuredAll[2..] : structuredAll;
            ReadOnlySpan<(int Slot, GpuTextureHandle Texture)> extraTextures =
                [(8, envCube), (9, cascadeAtlas), (10, punctualAtlas), (13, _hdrpLtcLutImage), (14, _hdrpFgdLutImage), (15, cookieAtlas), (17, probeCubes), (18, aoTex), (19, expTex)];
            DrawDeferredResolve(frame, _hdrpResolvePipeline, _hdrpResolveCb, layers ? inputs : inputs[..5],
                sampler: _cubemapLinearClampSampler,
                structuredInputs: structured,
                extraTextures: extraTextures,
                secondarySampler: _hdrpShadowComparisonSampler,
                secondaryConstants: _hdrpDiffusionProfilesCb);
        }

        private void DrawDeferredResolve(SceneFrameContext frame, GpuGraphicsPipelineHandle pipeline, GpuBufferHandle constants,
            ReadOnlySpan<GpuTextureHandle> inputs, GpuSamplerHandle sampler = default,
            ReadOnlySpan<(int Slot, GpuBufferHandle Buffer)> structuredInputs = default,
            ReadOnlySpan<(int Slot, GpuTextureHandle Texture)> extraTextures = default,
            GpuSamplerHandle secondarySampler = default,
            GpuBufferHandle secondaryConstants = default)
        {
            _device.ClearBindings();
            _device.SetRenderPass(new PreviewRenderPassDesc(
                ColorTarget: _target,
                DepthTarget: default,
                Pipeline: pipeline,
                ViewportX: 0,
                ViewportY: 0,
                ViewportWidth: frame.Width,
                ViewportHeight: frame.Height));
            _device.SetTopology(PreviewPrimitiveTopology.TriangleList);
            _device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, 0, constants);
            if (secondaryConstants.IsValid)
                _device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, 1, secondaryConstants);
            for (int slot = 0; slot < inputs.Length; slot++)
                _device.SetTexture(ShaderPreviewProgramKind.Pixel, slot, inputs[slot]);
            foreach (var (slot, texture) in extraTextures)
            {
                if (texture.IsValid) _device.SetTexture(ShaderPreviewProgramKind.Pixel, slot, texture);
            }
            foreach (var (slot, buffer) in structuredInputs)
            {
                if (buffer.IsValid) _device.SetStructuredBuffer(ShaderPreviewProgramKind.Pixel, slot, buffer);
            }
            if (sampler.IsValid)
                _device.SetSampler(ShaderPreviewProgramKind.Pixel, 0, sampler);
            if (secondarySampler.IsValid)
                _device.SetSampler(ShaderPreviewProgramKind.Pixel, 1, secondarySampler);
            _device.DrawVertices(3);
            _device.ClearBindings();
        }

        private static byte[] BuildSceneDeferredResolvePsDxbc()
        {
            // Pixel shader matching SceneRendererBuiltinShaders.FullscreenVs output (SV_Position + TEXCOORD0 float2):
            //   r1 = sample(t1, s0, v1.xy)          // GBuffer2 (normal; cleared to -2 sentinel)
            //   r3.x = lt(r1.x, -1.5)
            //   discard_nz r3.x                      // preserve skybox & forward opaques
            //   r0 = sample(t0, s0, v1.xy)          // GBuffer0 (albedo)
            //   r2 = sample(t2, s0, v1.xy)          // GBuffer3 (GI / emission)
            //   r3.x = dp3(r1.xyz, cb0[0].xyz)      // NdotL
            //   r3.x = max(r3.x, 0.0)
            //   r3.xyz = mad(cb0[1].xyz, r3.xxx, cb0[2].xyz) // MainLightColor * NdotL + Ambient
            //   o0.xyz = mad(r0.xyz, r3.xyz, r2.xyz)
            //   o0.w = mov(1.0)
            byte[] psIsgn = BuildSkySignatureChunk([("SV_Position", 0, 1, 3, 0, 15), ("TEXCOORD", 0, 0, 3, 1, 3)]);
            byte[] psOsgn = BuildSkySignatureChunk([("SV_Target", 0, 0, 3, 0, 15)]);
            uint zeroF = 0u;
            uint oneF = BitConverter.SingleToUInt32Bits(1.0f);
            uint neg1p5F = BitConverter.SingleToUInt32Bits(-1.5f);

            uint[] psWords =
            [
                ((uint)ShaderPreviewProgramKind.Pixel << 16) | 0x0040u, 0u,
                // dcl_constantbuffer cb0[3], immediateIndexed
                (4u << 24) | 89u, (2u << 20) | (8u << 12), 0u, 3u,
                // dcl_sampler s0, mode_default
                (3u << 24) | 90u, (1u << 20) | (6u << 12), 0u,
                // dcl_resource_texture2d (float,float,float,float) t0, t1, t2
                (4u << 24) | (3u << 11) | 88u, (1u << 20) | (7u << 12), 0u, 0x5555u,
                (4u << 24) | (3u << 11) | 88u, (1u << 20) | (7u << 12), 1u, 0x5555u,
                (4u << 24) | (3u << 11) | 88u, (1u << 20) | (7u << 12), 2u, 0x5555u,
                // dcl_input_ps linear v1.xy
                (3u << 24) | (2u << 11) | 98u, EncodeDst(1, 0x3), 1u,
                // dcl_output o0.xyzw
                (3u << 24) | 101u, EncodeDst(2, 0xF), 0u,
                // dcl_temps 4
                (2u << 24) | 104u, 4u,
                // sample r1.xyzw, v1.xyxx, t1.xyzw, s0
                (9u << 24) | 69u, EncodeDst(0, 0xF), 1u, EncodeSrc(1, 0x04), 1u, EncodeSrc(7, 0xE4), 1u, (1u << 20) | (6u << 12), 0u,
                // lt r3.x, r1.x, l(-1.5)
                (7u << 24) | 49u, EncodeDst(0, 0x1), 3u, EncodeSrc(0, 0x00), 1u, (1u << 0) | (4u << 12), neg1p5F,
                // discard_nz r3.x
                (3u << 24) | (1u << 18) | 13u, EncodeSelect1(0, 0), 3u,
                // sample r0.xyzw, v1.xyxx, t0.xyzw, s0
                (9u << 24) | 69u, EncodeDst(0, 0xF), 0u, EncodeSrc(1, 0x04), 1u, EncodeSrc(7, 0xE4), 0u, (1u << 20) | (6u << 12), 0u,
                // sample r2.xyzw, v1.xyxx, t2.xyzw, s0
                (9u << 24) | 69u, EncodeDst(0, 0xF), 2u, EncodeSrc(1, 0x04), 1u, EncodeSrc(7, 0xE4), 2u, (1u << 20) | (6u << 12), 0u,
                // dp3 r3.x, r1.xyzx, cb0[0].xyzx
                (8u << 24) | 16u, EncodeDst(0, 0x1), 3u, EncodeSrc(0, 0x24), 1u, EncodeCbSrc(0x24), 0u, 0u,
                // max r3.x, r3.x, l(0.0)
                (7u << 24) | 52u, EncodeDst(0, 0x1), 3u, EncodeSrc(0, 0x00), 3u, (1u << 0) | (4u << 12), zeroF,
                // mad r3.xyz, cb0[1].xyzx, r3.xxxx, cb0[2].xyzx
                (11u << 24) | 50u, EncodeDst(0, 0x7), 3u, EncodeCbSrc(0x24), 0u, 1u, EncodeSrc(0, 0x00), 3u, EncodeCbSrc(0x24), 0u, 2u,
                // mad o0.xyz, r0.xyzx, r3.xyzx, r2.xyzx
                (9u << 24) | 50u, EncodeDst(2, 0x7), 0u, EncodeSrc(0, 0x24), 0u, EncodeSrc(0, 0x24), 3u, EncodeSrc(0, 0x24), 2u,
                // mov o0.w, l(1.0)
                (5u << 24) | 54u, EncodeDst(2, 0x8), 0u, (1u << 0) | (4u << 12), oneF,
                // ret
                (1u << 24) | 62u
            ];
            psWords[1] = (uint)psWords.Length;
            return PackSkyDxbc([("ISGN", psIsgn), ("OSGN", psOsgn), ("SHDR", ToBytes(psWords))]);

            static uint EncodeDst(uint regType, uint writeMask) =>
                (1u << 20) | (regType << 12) | (writeMask << 4) | 2u;

            static uint EncodeSrc(uint regType, uint swizzle) =>
                (1u << 20) | (regType << 12) | (swizzle << 4) | (1u << 2) | 2u;

            static uint EncodeSelect1(uint regType, uint comp) =>
                (1u << 20) | (regType << 12) | (comp << 4) | (2u << 2) | 2u;

            static uint EncodeCbSrc(uint swizzle) =>
                (2u << 20) | (8u << 12) | (swizzle << 4) | (1u << 2) | 2u;

            static byte[] ToBytes(uint[] words)
            {
                var bytes = new byte[words.Length * 4];
                for (int i = 0; i < words.Length; i++)
                {
                    BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(i * 4), words[i]);
                }
                return bytes;
            }
        }

        private void CopyCameraDepth(CameraDepthViews views)
        {
            if ((views & CameraDepthViews.Texture2D) != 0)
                _device.CopyColor(_depthTexture, _depthCopy.Image, resolveMultisample: false);
            if ((views & CameraDepthViews.Texture2DArray) == 0) return;

            if (!_depthArrayCopy.IsValid)
            {
                _depthArrayCopy = _device.CreateTexture(new PreviewTextureDesc(_targetWidth, _targetHeight,
                    PreviewTextureFormat.Depth32Float, PreviewTextureUsage.ShaderResource | PreviewTextureUsage.CopyDestination,
                    Dimension: ShaderPreviewTextureDimension.Texture2DArray, IncludeStencil: _device.BackendKind == ShaderPreviewBackendKind.Direct3D11));
                _targetTextures.Add(_depthArrayCopy);
            }
            _device.CopyColor(_depthTexture, _depthArrayCopy, resolveMultisample: false);
        }

        private void EnsureTargets(int width, int height, bool unifiedMode)
        {
            bool effectiveLinear = unifiedMode || _linearMaterials;
            if (width == _targetWidth && height == _targetHeight && _linearTargets == effectiveLinear
                && _targetsUnified == unifiedMode && _target.IsValid)
            {
                EnsureDecalTargets();
                return;
            }

            foreach (var texture in _targetTextures)
            {
                ReleaseTexture(texture);
            }
            foreach (var sampler in _targetSamplers)
            {
                ReleaseSampler(sampler);
            }

            _targetTextures.Clear();
            _depthArrayCopy = default;
            _decalTargets.Clear();
            _targetSamplers.Clear();
            _targetWidth = width;
            _targetHeight = height;
            _linearTargets = effectiveLinear;
            _targetsUnified = unifiedMode;

            bool isD3D11 = _device.BackendKind == ShaderPreviewBackendKind.Direct3D11;
            bool useHdrTarget = unifiedMode || (_linearTargets && isD3D11);
            var colorFormat = useHdrTarget ? PreviewTextureFormat.Rgba16Float : PreviewTextureFormat.Rgba8Unorm;
            bool colorSrgb = _linearTargets && !useHdrTarget;

            var colorUsage = PreviewTextureUsage.RenderTarget | PreviewTextureUsage.CopySource
                | (unifiedMode ? PreviewTextureUsage.ShaderResource : PreviewTextureUsage.None);

            _target = TrackTexture(_device.CreateTexture(new PreviewTextureDesc(
                Width: width,
                Height: height,
                Format: colorFormat,
                Usage: colorUsage,
                Srgb: colorSrgb)));
            _depthTexture = TrackTexture(_device.CreateTexture(new PreviewTextureDesc(
                Width: width,
                Height: height,
                Format: PreviewTextureFormat.Depth32Float,
                Usage: PreviewTextureUsage.DepthStencil | PreviewTextureUsage.CopySource | PreviewTextureUsage.ShaderResource,
                IncludeStencil: isD3D11)));

            if (!unifiedMode)
            {
                _transparentDepthTexture = TrackTexture(_device.CreateTexture(new PreviewTextureDesc(
                    Width: width,
                    Height: height,
                    Format: PreviewTextureFormat.Depth32Float,
                    Usage: PreviewTextureUsage.DepthStencil | PreviewTextureUsage.CopySource)));
            }
            else
            {
                _transparentDepthTexture = default;
            }

            var opaque = TrackTexture(_device.CreateTexture(new PreviewTextureDesc(
                Width: width,
                Height: height,
                Format: colorFormat,
                Usage: PreviewTextureUsage.ShaderResource | PreviewTextureUsage.CopyDestination,
                Srgb: colorSrgb)));
            _opaqueCopy = new ShaderPreviewRenderer.GpuTexture(opaque, TrackSampler(_device.CreateSampler(new PreviewSamplerDesc(1, 1, 1, 0))));

            var depthCopy = TrackTexture(_device.CreateTexture(new PreviewTextureDesc(
                Width: width,
                Height: height,
                Format: PreviewTextureFormat.Depth32Float,
                Usage: PreviewTextureUsage.ShaderResource | PreviewTextureUsage.CopyDestination,
                IncludeStencil: isD3D11)));
            _depthCopy = new ShaderPreviewRenderer.GpuTexture(depthCopy, TrackSampler(_device.CreateSampler(new PreviewSamplerDesc(0, 1, 1, 0))));
            EnsureDecalTargets();

            GpuTextureHandle TrackTexture(GpuTextureHandle handle)
            {
                _targetTextures.Add(handle);
                return handle;
            }

            GpuSamplerHandle TrackSampler(GpuSamplerHandle handle)
            {
                _targetSamplers.Add(handle);
                return handle;
            }
        }

        private void EnsureDecalTargets()
        {
            // URP loads its DBuffer at integer screen coordinates. Untouched pixels retain
            // the render pass clear values, even when the frame contains no decal draws.
            foreach (var kind in _decalInputs)
            {
                if (_decalTargets.ContainsKey(kind)) continue;
                var image = _device.CreateTexture(new PreviewTextureDesc(_targetWidth, _targetHeight,
                    PreviewTextureFormat.Rgba8Unorm, PreviewTextureUsage.ShaderResource | PreviewTextureUsage.RenderTarget));
                _targetTextures.Add(image);
                _device.ClearColor(image, kind == DynamicTextureKind.DecalNormal
                    ? new NumericsVector4(0.5f, 0.5f, 0.5f, 1) : NumericsVector4.UnitW);
                _decalTargets.Add(kind, image);
            }
        }

        private void EnsureSkyBackdropResources()
        {
            if (_skyInitialized)
            {
                return;
            }

            var (vsBytes, psBytes) = SkyBackdropBytecode.Value;
            var vsStage = new ShaderPreviewStage(vsBytes, [], []);
            var psStage = new ShaderPreviewStage(psBytes, [], []);
            var state = new ShaderPreviewState
            {
                Cull = ShaderPreviewCull.Off,
                ZTest = ShaderPreviewDepth.Always,
                ZWrite = false,
                Blend = false
            };
            PreviewVertexAttribute[] attributes =
            [
                new("POSITION", 0, 0, 4),
                new("TEXCOORD", 0, 64, 4)
            ];

            _skyPipeline = _device.CreateGraphicsPipeline(new PreviewGraphicsPipelineDesc(
                Vertex: vsStage,
                Fragment: psStage,
                State: state,
                VertexAttributes: attributes,
                VertexStride: ShaderPreviewRenderer.VertexStride));
            var depthState = state with { ZTest = ShaderPreviewDepth.GEqual };
            _skyDepthPipeline = _device.CreateGraphicsPipeline(new PreviewGraphicsPipelineDesc(
                Vertex: vsStage,
                Fragment: psStage,
                State: depthState,
                VertexAttributes: attributes,
                VertexStride: ShaderPreviewRenderer.VertexStride));

            ShaderPreviewRenderer.Vertex[] vertices =
            [
                new(new(-1f, -1f, 0f, 1f), NumericsVector4.UnitZ, NumericsVector4.UnitX, NumericsVector4.One, new(-1f, -1f, 0f, 0f), BlendWeights: NumericsVector4.UnitX),
                new(new(3f, -1f, 0f, 1f), NumericsVector4.UnitZ, NumericsVector4.UnitX, NumericsVector4.One, new(3f, -1f, 0f, 0f), BlendWeights: NumericsVector4.UnitX),
                new(new(-1f, 3f, 0f, 1f), NumericsVector4.UnitZ, NumericsVector4.UnitX, NumericsVector4.One, new(-1f, 3f, 0f, 0f), BlendWeights: NumericsVector4.UnitX)
            ];
            uint[] indices = [0, 1, 2];
            _skyVertexBuffer = _device.CreateBuffer<ShaderPreviewRenderer.Vertex>(vertices, PreviewBufferKind.Vertex);
            _skyIndexBuffer = _device.CreateBuffer<uint>(indices, PreviewBufferKind.Index);
            _skyConstantBuffer = _device.CreateBuffer<NumericsVector4>(stackalloc NumericsVector4[5], PreviewBufferKind.Constant, mutable: true);
            _skyInitialized = true;
        }

        private void DrawSkyBackdrop(
            NumericsMatrix4x4 view,
            NumericsMatrix4x4 projection,
            int width,
            int height,
            Scene3DEffectiveLighting? sceneLighting,
            bool linearOutput,
            GpuTextureHandle depthTarget = default)
        {
            EnsureSkyBackdropResources();

            float invM11 = MathF.Abs(projection.M11) > 1e-5f ? 1f / projection.M11 : 1f;
            float invM22 = MathF.Abs(projection.M22) > 1e-5f ? 1f / projection.M22 : 1f;

            var ambientTint = sceneLighting != null
                ? SanitizeColor(sceneLighting.AmbientColor, maxChannel: 1.5f)
                : new NumericsVector3(0.34f, 0.38f, 0.44f);
            float ambientScale = Math.Clamp((ambientTint.X + ambientTint.Y + ambientTint.Z) / 1.16f, 0.55f, 1.45f);
            var zenith = new NumericsVector3(0.14f, 0.30f, 0.62f) * ambientScale;
            var horizon = new NumericsVector3(0.48f, 0.58f, 0.72f) * ambientScale;
            var ground = new NumericsVector3(0.14f, 0.16f, 0.19f) * ambientScale;

            if (!linearOutput)
            {
                zenith = ToSrgbVector(new NumericsVector3(AcesToneMap(zenith.X), AcesToneMap(zenith.Y), AcesToneMap(zenith.Z)));
                horizon = ToSrgbVector(new NumericsVector3(AcesToneMap(horizon.X), AcesToneMap(horizon.Y), AcesToneMap(horizon.Z)));
                ground = ToSrgbVector(new NumericsVector3(AcesToneMap(ground.X), AcesToneMap(ground.Y), AcesToneMap(ground.Z)));
            }

            Span<NumericsVector4> cb = stackalloc NumericsVector4[5];
            cb[0] = new NumericsVector4(invM11, invM22, 0f, 0f);
            cb[1] = new NumericsVector4(view.M21, view.M22, view.M23, 0f);
            cb[2] = new NumericsVector4(horizon, 1f);
            cb[3] = new NumericsVector4(zenith - horizon, 0f);
            cb[4] = new NumericsVector4(ground - horizon, 0f);

            _device.UpdateBuffer<NumericsVector4>(_skyConstantBuffer, cb);
            _device.SetRenderPass(new PreviewRenderPassDesc(
                ColorTarget: _target,
                DepthTarget: depthTarget,
                Pipeline: depthTarget.IsValid ? _skyDepthPipeline : _skyPipeline,
                ViewportX: 0,
                ViewportY: 0,
                ViewportWidth: width,
                ViewportHeight: height));
            _device.SetGeometry(_skyVertexBuffer, _skyIndexBuffer, ShaderPreviewRenderer.VertexStride, PreviewPrimitiveTopology.TriangleList);
            _device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, 0, _skyConstantBuffer);
            _device.DrawVertices(3);
        }

        private static (byte[] Vertex, byte[] Pixel) BuildSkyBackdropDxbc()
        {
            byte[] vsIsgn = BuildSkySignatureChunk([("POSITION", 0, 0, 3, 0, 15), ("TEXCOORD", 0, 0, 3, 1, 15)]);
            byte[] vsOsgn = BuildSkySignatureChunk([("SV_Position", 0, 1, 3, 0, 15), ("TEXCOORD", 0, 0, 3, 1, 15)]);
            uint[] vsWords =
            [
                ((uint)ShaderPreviewProgramKind.Vertex << 16) | 0x0040u, 0u,
                (3u << 24) | 95u, EncodeDst(1, 0xF), 0u,
                (3u << 24) | 95u, EncodeDst(1, 0xF), 1u,
                (4u << 24) | 103u, EncodeDst(2, 0xF), 0u, 1u,
                (3u << 24) | 101u, EncodeDst(2, 0xF), 1u,
                (5u << 24) | 54u, EncodeDst(2, 0xF), 0u, EncodeSrc(1, 0xE4), 0u,
                (5u << 24) | 54u, EncodeDst(2, 0xF), 1u, EncodeSrc(1, 0xE4), 1u,
                (1u << 24) | 62u
            ];
            vsWords[1] = (uint)vsWords.Length;
            byte[] vs = PackSkyDxbc([("ISGN", vsIsgn), ("OSGN", vsOsgn), ("SHDR", ToBytes(vsWords))]);

            byte[] psIsgn = BuildSkySignatureChunk([("SV_Position", 0, 1, 3, 0, 15), ("TEXCOORD", 0, 0, 3, 1, 15)]);
            byte[] psOsgn = BuildSkySignatureChunk([("SV_Target", 0, 0, 3, 0, 15)]);
            uint zeroF = 0u;
            uint oneF = BitConverter.SingleToUInt32Bits(1.0f);
            uint negOneF = BitConverter.SingleToUInt32Bits(-1.0f);
            uint skyScaleF = BitConverter.SingleToUInt32Bits(1.6f);
            uint gndScaleF = BitConverter.SingleToUInt32Bits(-2.2f);
            const uint satBit = 1u << 13;

            uint[] psWords =
            [
                ((uint)ShaderPreviewProgramKind.Pixel << 16) | 0x0040u, 0u,
                (4u << 24) | 89u, (2u << 20) | (8u << 12), 0u, 5u,
                (3u << 24) | (2u << 11) | 98u, EncodeDst(1, 0x3), 1u,
                (3u << 24) | 101u, EncodeDst(2, 0xF), 0u,
                (2u << 24) | 104u, 4u,
                (8u << 24) | 56u, EncodeDst(0, 0x3), 0u, EncodeSrc(1, 0x04), 1u, EncodeCbSrc(0x04), 0u, 0u,
                (5u << 24) | 54u, EncodeDst(0, 0x4), 0u, (1u << 0) | (4u << 12), negOneF,
                (7u << 24) | 16u, EncodeDst(0, 0x1), 1u, EncodeSrc(0, 0x24), 0u, EncodeSrc(0, 0x24), 0u,
                (5u << 24) | 68u, EncodeDst(0, 0x1), 1u, EncodeSrc(0, 0x00), 1u,
                (8u << 24) | 16u, EncodeDst(0, 0x2), 1u, EncodeSrc(0, 0x24), 0u, EncodeCbSrc(0x24), 0u, 1u,
                (7u << 24) | 56u, EncodeDst(0, 0x2), 1u, EncodeSrc(0, 0x55), 1u, EncodeSrc(0, 0x00), 1u,
                (7u << 24) | satBit | 56u, EncodeDst(0, 0x4), 1u, EncodeSrc(0, 0x55), 1u, (1u << 0) | (4u << 12), skyScaleF,
                (7u << 24) | satBit | 56u, EncodeDst(0, 0x8), 1u, EncodeSrc(0, 0x55), 1u, (1u << 0) | (4u << 12), gndScaleF,
                (11u << 24) | 50u, EncodeDst(0, 0x7), 2u, EncodeSrc(0, 0xAA), 1u, EncodeCbSrc(0x24), 0u, 3u, EncodeCbSrc(0x24), 0u, 2u,
                (11u << 24) | 50u, EncodeDst(0, 0x7), 3u, EncodeSrc(0, 0xFF), 1u, EncodeCbSrc(0x24), 0u, 4u, EncodeCbSrc(0x24), 0u, 2u,
                (7u << 24) | 29u, EncodeDst(0, 0x1), 0u, EncodeSrc(0, 0x55), 1u, (1u << 0) | (4u << 12), zeroF,
                (9u << 24) | 55u, EncodeDst(2, 0x7), 0u, EncodeSrc(0, 0x00), 0u, EncodeSrc(0, 0x24), 2u, EncodeSrc(0, 0x24), 3u,
                (5u << 24) | 54u, EncodeDst(2, 0x8), 0u, (1u << 0) | (4u << 12), oneF,
                (1u << 24) | 62u
            ];
            psWords[1] = (uint)psWords.Length;
            byte[] ps = PackSkyDxbc([("ISGN", psIsgn), ("OSGN", psOsgn), ("SHDR", ToBytes(psWords))]);

            return (vs, ps);

            static uint EncodeDst(uint regType, uint writeMask) =>
                (1u << 20) | (regType << 12) | (writeMask << 4) | 2u;

            static uint EncodeSrc(uint regType, uint swizzle) =>
                (1u << 20) | (regType << 12) | (swizzle << 4) | (1u << 2) | 2u;

            static uint EncodeCbSrc(uint swizzle) =>
                (2u << 20) | (8u << 12) | (swizzle << 4) | (1u << 2) | 2u;

            static byte[] ToBytes(uint[] words)
            {
                var bytes = new byte[words.Length * 4];
                for (int i = 0; i < words.Length; i++)
                {
                    BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(i * 4), words[i]);
                }
                return bytes;
            }
        }

        private static byte[] BuildSkySignatureChunk((string Semantic, uint Index, uint SysVal, uint CompType, uint Reg, byte Mask)[] entries)
        {
            using var ms = new MemoryStream();
            using var bw = new BinaryWriter(ms, Encoding.ASCII, leaveOpen: true);
            bw.Write((uint)entries.Length);
            bw.Write(8u);
            int stringBase = 8 + entries.Length * 24;
            var strings = new List<byte>();
            var offsets = new uint[entries.Length];
            for (int i = 0; i < entries.Length; i++)
            {
                offsets[i] = (uint)(stringBase + strings.Count);
                strings.AddRange(Encoding.ASCII.GetBytes(entries[i].Semantic));
                strings.Add(0);
            }
            for (int i = 0; i < entries.Length; i++)
            {
                bw.Write(offsets[i]);
                bw.Write(entries[i].Index);
                bw.Write(entries[i].SysVal);
                bw.Write(entries[i].CompType);
                bw.Write(entries[i].Reg);
                bw.Write(entries[i].Mask);
                bw.Write(entries[i].Mask);
                bw.Write((ushort)0);
            }
            bw.Write(strings.ToArray());
            while (ms.Length % 4 != 0)
            {
                bw.Write((byte)0);
            }
            return ms.ToArray();
        }

        private static byte[] PackSkyDxbc((string FourCc, byte[] Data)[] chunks)
        {
            int headerSize = 32 + chunks.Length * 4;
            int totalSize = headerSize + chunks.Sum(c => 8 + c.Data.Length);
            var bytes = new byte[totalSize];
            Encoding.ASCII.GetBytes("DXBC", bytes.AsSpan(0, 4));
            BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(20), 1u);
            BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(24), (uint)totalSize);
            BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(28), (uint)chunks.Length);
            int offset = headerSize;
            for (int i = 0; i < chunks.Length; i++)
            {
                BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(32 + i * 4), (uint)offset);
                Encoding.ASCII.GetBytes(chunks[i].FourCc, bytes.AsSpan(offset, 4));
                BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(offset + 4), (uint)chunks[i].Data.Length);
                chunks[i].Data.CopyTo(bytes.AsSpan(offset + 8));
                offset += 8 + chunks[i].Data.Length;
            }
            UrpRenderPipelineProvider.ComputeDxbcChecksum(bytes, bytes.AsSpan(4, 16));
            return bytes;
        }

        private void ReleaseBuffer(GpuBufferHandle handle)
        {
            if (handle.IsValid)
            {
                _device.DestroyBuffer(handle);
            }
        }

        private void ReleaseTexture(GpuTextureHandle handle)
        {
            if (handle.IsValid)
            {
                _device.DestroyTexture(handle);
            }
        }

        private void ReleaseSampler(GpuSamplerHandle handle)
        {
            if (handle.IsValid)
            {
                _device.DestroySampler(handle);
            }
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            try
            {
                using (_device.EnterContextScope())
                {
                    DisposeShadowResources();
                    DisposeEnvironmentResources();
                    DisposeFallbackPbrResources();
                    ReleaseGBufferTargets();
                    ReleaseHdrpDBuffer();
                    ReleaseBuffer(_gbufferResolveCb);
                    ReleaseBuffer(_hdrpResolveCb);
                    ReleaseBuffer(_hdrpLightBuffer);
                    ReleaseBuffer(_hdrpTileBuffer);
                    ReleaseHdrpDirectionalLights();
                    DisposeHdrpShadowAndDecalProjectorResources();
                    DisposeHdrpSkyAndPostResources();
                    _hdrpLtcLutImage = default;
                    _hdrpFgdLutImage = default;
                    ReleaseSampler(_gbufferResolveSampler);

                    foreach (var entry in _dynamicAdditionalLightsByStride.Values)
                    {
                        ReleaseBuffer(entry.Handle);
                    }
                    ReleaseBuffer(_dynamicForwardPlusZBinSb);
                    ReleaseBuffer(_dynamicForwardPlusTileSb);
                    ReleaseBuffer(_skyVertexBuffer);
                    ReleaseBuffer(_skyIndexBuffer);
                    ReleaseBuffer(_skyConstantBuffer);

                    foreach (var gpu in _sharedTextures.Values)
                    {
                        ReleaseTexture(gpu.Image);
                        ReleaseSampler(gpu.Sampler);
                    }
                    foreach (var mesh in _meshes.Values)
                    {
                        ReleaseBuffer(mesh.Vertices);
                        ReleaseBuffer(mesh.Indices);
                    }
                    foreach (var material in _materials.Values)
                    {
                        foreach (var cb in material.OwnedConstantBuffers)
                        {
                            ReleaseBuffer(cb);
                        }
                    }
                    foreach (var sharedCb in _sharedPerFrameBuffers.Values)
                    {
                        ReleaseBuffer(sharedCb.GpuBuffer);
                    }
                    foreach (var bucket in _sharedPerDrawBuffers.Values)
                    {
                        for (int i = 0; i < bucket.Count; i++)
                        {
                            ReleaseBuffer(bucket[i].GpuBuffer);
                        }
                    }
                    foreach (var slGroup in _sharedShadowLayerGroups.Values)
                    {
                        foreach (var variant in slGroup.Variants.Values)
                        {
                            ReleaseBuffer(variant.GpuBuffer);
                        }
                        ReleaseBuffer(slGroup.FallbackGpuBuffer);
                    }
                    foreach (var dynCb in _sharedDynamicPerDrawBuffers.Values)
                    {
                        ReleaseBuffer(dynCb);
                    }
                    foreach (var sb in _namedStructuredBuffers.Values)
                    {
                        ReleaseBuffer(sb);
                    }
                    foreach (var sb in _defaultStructuredBuffers.Values)
                    {
                        ReleaseBuffer(sb);
                    }
                    foreach (var sampler in _inlineSamplers.Values)
                    {
                        ReleaseSampler(sampler);
                    }
                    foreach (var texture in _targetTextures)
                    {
                        ReleaseTexture(texture);
                    }
                    foreach (var sampler in _targetSamplers)
                    {
                        ReleaseSampler(sampler);
                    }
                }
            }
            finally
            {
                _sharedTextures.Clear();
                _texturesByReference.Clear();
                _materials.Clear();
                _meshes.Clear();
                _passes.Clear();
                _pipelines.Clear();
                _mirroredOpaquePipelines.Clear();
                _transparentPipelines.Clear();
                _mirroredTransparentPipelines.Clear();
                _depthOnlyPipelines.Clear();
                _mirroredDepthOnlyPipelines.Clear();
                _forwardAddPipelines.Clear();
                _inlineSamplers.Clear();
                _sharedPerFrameBuffers.Clear();
                _sharedPerDrawBuffers.Clear();
                _sharedShadowLayerGroups.Clear();
                _sharedDynamicPerDrawBuffers.Clear();
                _sharedFrameValues.Clear();
                _probeFrameValuesScratch.Clear();
                _sharedShadowCasterFrameValues.Clear();
                _perObjectLightIndicesCache.Clear();
                _cachedAdditionalLightsSource = null;
                _cachedAdditionalLightsProbeCount = -1;
                _cachedPackedAdditionalLinear = null;
                _namedStructuredBuffers.Clear();
                _defaultStructuredBuffers.Clear();
                _targetTextures.Clear();
                _targetSamplers.Clear();
                _visibleScratch.Clear();
                _opaqueScratch.Clear();
                _opaqueLinearScratch.Clear();
                _opaqueDeferredScratch.Clear();
                _hdrpDeferredScratch.Clear();
                _opaqueGammaScratch.Clear();
                _dynamicAdditionalLightsByStride.Clear();
                _gbufferResolveCb = default;
                _gbufferResolveSampler = default;
                _gbufferResolveInitialized = false;
                _transparentScratch.Clear();
                _drawnTransparentsScratch.Clear();
                _drawnUnblendedTransparentsScratch.Clear();
                _drawnBlendedTransparentsScratch.Clear();
                _forwardAddLightsScratch.Clear();
                _warnedPassErrors.Clear();
                _hdrReadbackScratch = null;
                _device.Dispose();
            }
        }
    }
}

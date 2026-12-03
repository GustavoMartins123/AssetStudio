#nullable enable
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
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
    bool ShadowPassOnly = false);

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
    TextureFormat SourceFormat = TextureFormat.BC6H);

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
    ShaderPreviewTexture? EmissionMap = null);

internal sealed partial class D3D11ShaderPreviewRenderer
{
    private static readonly IReadOnlySet<string> NoCapturedTextures = new HashSet<string>(StringComparer.Ordinal);
    private static readonly HashSet<string> UnsupportedScenePassKeywords = new(StringComparer.Ordinal)
    {
        "INSTANCING_ON",
        "DOTS_INSTANCING_ON",
        "PROCEDURAL_INSTANCING_ON",
        "PROBE_VOLUMES_L1",
        "PROBE_VOLUMES_L2"
    };

    internal static bool SupportsSceneRendering(ShaderPreviewScene scene, out string reason)
    {
        bool isSrp = scene.UniversalPipeline || scene.PipelineKind != RenderPipelineKind.BuiltIn;
        if ((scene.CameraTextures.Count != 0 && !isSrp) || scene.ImageEffect != null || scene.StereoLayout != null || scene.DepthBlitSamples != 0
            || scene.TerrainMesh != null || scene.NoiseSettings != null || scene.LightingPass != BuiltInLightingPass.None)
        {
            reason = "the shader needs camera or post-processing inputs";
            return false;
        }

        if (scene.Geometry is not (ShaderPreviewGeometry.Sphere or ShaderPreviewGeometry.Plane))
        {
            reason = $"the shader draws {scene.Geometry} geometry";
            return false;
        }

        int drawCount = 0;
        foreach (var operation in scene.Operations)
        {
            if (operation is not ShaderPreviewDraw draw)
            {
                reason = "the shader uses grab, compute or copy passes";
                return false;
            }

            if (draw.Output != null || draw.Inputs?.Count > 0 || draw.ComputeBuffers?.Count > 0 || draw.Geometry != null
                || draw.Viewport != null || draw.ProceduralVertexCount != 0 || draw.Billboard != null
                || draw.PointPass != ShaderPreviewPointPass.None || draw.SkyboxSide >= 0
                || draw.Pass.Geometry != null || draw.Pass.Hull != null || draw.Pass.Domain != null)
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
                    if (!scene.Textures.ContainsKey(source) && !(isSrp && scene.CameraTextures.Contains(source)))
                    {
                        reason = $"texture '{binding.Name}' is provided by the camera";
                        return false;
                    }
                }
            }

            drawCount++;
        }

        reason = drawCount == 0 ? "the shader has no forward pass" : string.Empty;
        return drawCount > 0;
    }

    private static bool HasUnsupportedScenePassVariant(LegacyShaderPreviewPass pass, out string reason)
    {
        foreach (string keyword in pass.Keywords)
        {
            if (UnsupportedScenePassKeywords.Contains(keyword))
            {
                reason = $"pass '{pass.PassName}' requires unsupported variant keyword '{keyword}'";
                return true;
            }
        }

        foreach (var stage in pass.Stages)
        {
            foreach (var buffer in stage.Buffers)
            {
                foreach (var param in buffer.Parameters)
                {
                    if (param.IsMatrix && param.ArraySize > 1
                        && param.Name is "unity_ObjectToWorld" or "_Object2World")
                    {
                        reason = $"pass '{pass.PassName}' uses instanced transform array '{param.Name}[{param.ArraySize}]'";
                        return true;
                    }
                }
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

    internal static (ShaderPreviewRenderer.Vertex[] Vertices, uint[] Indices) BuildSceneMeshVertices(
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
        var uv1 = mesh.m_UV1;
        int uv1Stride = uv1 != null && meshVertexCount > 0 && uv1.Length >= meshVertexCount * 2 && uv1.Length % meshVertexCount == 0
            ? uv1.Length / meshVertexCount
            : 0;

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

            var uv0Vec = new NumericsVector4(interleaved[o + 6], interleaved[o + 7], 0f, 0f);
            var uv1Vec = NumericsVector4.Zero;
            if (uv1Stride >= 2 && validSource)
            {
                int uo = srcV * uv1Stride;
                float u = uv1![uo], w = uv1[uo + 1];
                if (float.IsFinite(u) && float.IsFinite(w))
                {
                    uv1Vec = new NumericsVector4(u, w, 0f, 0f);
                }
            }

            vertices[v] = new ShaderPreviewRenderer.Vertex(
                position, normal, tangent, color, uv0Vec, uv1Vec, BlendWeights: NumericsVector4.UnitX);
        }

        var indices = ConvertSceneIndices(payload.Indices);
        if (vertices.Length == 0 || indices.Length < 3)
        {
            throw new InvalidDataException("The scene mesh has no triangles.");
        }

        return (vertices, indices);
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
        private static readonly string[] DynamicLightingKeys =
        [
            "_MainLightPosition",
            "_MainLightColor",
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
        private readonly Dictionary<ShaderPreviewTexture, ShaderPreviewRenderer.GpuTexture> _texturesByReference = new(ReferenceEqualityComparer.Instance);
        private readonly Dictionary<SharedTextureKey, ShaderPreviewRenderer.GpuTexture> _sharedTextures = new();
        private readonly List<GpuTextureHandle> _targetTextures = new();
        private readonly List<GpuSamplerHandle> _targetSamplers = new();
        private readonly List<Scene3DShaderDraw> _visibleScratch = new();
        private readonly List<Scene3DShaderDraw> _opaqueScratch = new();
        private readonly List<Scene3DShaderDraw> _opaqueLinearScratch = new();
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
        private GpuTextureHandle _target, _depthTexture, _transparentDepthTexture;
        private ShaderPreviewRenderer.GpuTexture _opaqueCopy, _depthCopy;
        private GpuGraphicsPipelineHandle _skyPipeline;
        private GpuBufferHandle _skyVertexBuffer, _skyIndexBuffer, _skyConstantBuffer;
        private bool _skyInitialized;

        // Dynamic mutable Forward+ structured buffers (lazily allocated when a Forward+ shader runs)
        private GpuBufferHandle _dynamicAdditionalLightsSb;
        private int _dynamicAdditionalLightsSbByteLen;
        private GpuBufferHandle _dynamicForwardPlusZBinSb;
        private int _dynamicForwardPlusZBinSbByteLen;
        private GpuBufferHandle _dynamicForwardPlusTileSb;
        private int _dynamicForwardPlusTileSbByteLen;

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
            (int Slot, int Stride)[] FragmentStructuredDecls);

        private enum BufferUpdateFrequency : byte
        {
            Static,
            PerFrame,
            PerDraw
        }

        private enum PerDrawMatrixKind : byte
        {
            ObjectToWorld,
            WorldToObject,
            ModelView,
            ModelViewProjection,
            InverseTransposeModelView,
            WorldToLight
        }

        private enum PerDrawVectorKind : byte
        {
            WorldTransformParams,
            LightmapST,
            LightmapHdr,
            LightData,
            LightIndices,
            SpecCube0Hdr,
            SpecCube0BoxMin,
            SpecCube0BoxMax,
            SpecCube0ProbePosition,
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
            ForwardAddLightColor
        }

        private enum FramePatchKind : byte
        {
            MainLightWorldToShadow,
            BuiltInWorldToShadow,
            BuiltInWorld2Shadow0,
            AdditionalLightsPosition,
            AdditionalLightsColor,
            AdditionalLightsAttenuation,
            AdditionalLightsSpotDir,
            AdditionalLightsOcclusionProbes,
            AdditionalLightsLayerMasks,
            ForwardPlusZBins,
            ForwardPlusTiles,
            FpParams0,
            FpParams1,
            FpParams2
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
            ShadowMask = 8
        }

        private enum DynamicStructuredKind : byte
        {
            None = 0,
            AdditionalLights = 1,
            ForwardPlusZBins = 2,
            ForwardPlusTiles = 3
        }

        private readonly record struct PerDrawMatrixSlot(int Offset, byte Rows, byte Columns, PerDrawMatrixKind Kind);
        private readonly record struct PerDrawVectorSlot(int Offset, byte Columns, int ArraySize, PerDrawVectorKind Kind);
        private readonly record struct FramePatchSlot(int Offset, byte Rows, byte Columns, int ArraySize, FramePatchKind Kind);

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
            bool needsInverseTransposeModelView)
        {
            public ShaderPreviewBuffer Buffer { get; } = buffer;
            public int Slot { get; } = slot;
            public BufferUpdateFrequency Frequency { get; } = frequency;
            public bool NeedsFrameRefresh { get; } = needsFrameRefresh;
            public GpuBufferHandle GpuBuffer { get; } = gpuBuffer;
            public byte[]? BaseData { get; } = baseData;
            public byte[]? ScratchData { get; } = scratchData;
            public PerDrawMatrixSlot[]? PerDrawMatrices { get; } = perDrawMatrices;
            public PerDrawVectorSlot[]? PerDrawVectors { get; } = perDrawVectors;
            public FramePatchSlot[]? FramePatches { get; } = framePatches;
            public bool NeedsInverseWorld { get; } = needsInverseWorld;
            public bool NeedsModelView { get; } = needsModelView;
            public bool NeedsInverseTransposeModelView { get; } = needsInverseTransposeModelView;
            public long LastUpdatedFrameId;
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
            CompiledStage fragment)
        {
            public ShaderPreviewDraw Operation { get; } = operation;
            public ShaderPreviewDraw FrameDraw { get; } = frameDraw;
            public Dictionary<string, NumericsVector4>? OwnValuesTarget { get; } = ownValuesTarget;
            public SceneGpuPass Gpu { get; } = gpu;
            public CompiledStage Vertex { get; } = vertex;
            public CompiledStage Fragment { get; } = fragment;
            public bool AnyNeedsFrameRefresh { get; } = vertex.AnyNeedsFrameRefresh || fragment.AnyNeedsFrameRefresh;
            public bool AnyNeedsInverseWorld { get; } = vertex.AnyNeedsInverseWorld || fragment.AnyNeedsInverseWorld;
            public bool AnyNeedsModelView { get; } = vertex.AnyNeedsModelView || fragment.AnyNeedsModelView;
            public bool AnyNeedsInverseTransposeModelView { get; } = vertex.AnyNeedsInverseTransposeModelView || fragment.AnyNeedsInverseTransposeModelView;
            public bool UsesDynamicPerDrawTextures { get; } = vertex.UsesDynamicPerDrawTextures || fragment.UsesDynamicPerDrawTextures;
            public bool UsesForwardPlusBuffers { get; } = vertex.UsesForwardPlusBuffers || fragment.UsesForwardPlusBuffers;
        }

        private struct PassBindState
        {
            public GpuGraphicsPipelineHandle LastPipeline;
            public byte LastStencilRef;
            public GpuBufferHandle LastVertexBuffer;
            public GpuBufferHandle LastIndexBuffer;
            public CompiledPass? LastMaterialPass;
            public bool HasPipeline;
            public bool IsFallbackBound;
            public int LastFallbackMaterialKey;
            public int LastLightmapIndex;
            public GpuTextureHandle LastSpecCubeImage;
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
            public NumericsMatrix4x4 View;
            public NumericsMatrix4x4 RenderProjection;
            public NumericsMatrix4x4 ViewProj;
            public NumericsMatrix4x4 InvViewProj;
            public NumericsVector3 Eye;
            public Scene3DEffectiveLighting? SceneLighting;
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

            public PackedUrpAdditionalLights PackedAdditionalLinear = UrpRenderPipelineProvider.PackAdditionalLights(null);
            public bool HasDynamicAdditionalLights;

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
            bool DepthOnly,
            bool FrontCounterClockwise);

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
            int Anisotropy,
            int MipBiasBits,
            int ArraySize,
            bool Comparison,
            int VolumeDepth,
            ShaderPreviewTextureDimension Dimension,
            bool Srgb,
            int PixelByteLength,
            ulong ContentHash0,
            ulong ContentHash1,
            ulong ContentHash2,
            ulong ContentHash3)
        {
            public static SharedTextureKey Create(ShaderPreviewTexture texture)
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
                    Anisotropy: texture.Anisotropy,
                    MipBiasBits: BitConverter.SingleToInt32Bits(texture.MipBias),
                    ArraySize: texture.ArraySize,
                    Comparison: texture.Comparison,
                    VolumeDepth: texture.VolumeDepth,
                    Dimension: texture.Dimension,
                    Srgb: texture.Srgb,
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
                bool usesScreenSpaceShadow,
                bool hasAlphaTestShadowFallback,
                ShaderPreviewRenderer.GpuTexture alphaTestShadowBaseMap,
                NumericsVector4 alphaTestShadowUvST,
                float alphaTestShadowCutoff,
                float alphaTestShadowAlphaScale,
                Dictionary<string, NumericsVector4> frameValues,
                List<GpuBufferHandle> ownedConstantBuffers)
            {
                Scene = scene;
                Passes = passes;
                ShadowCasterPass = shadowCasterPass;
                ShadowCasterFrameValues = shadowCasterFrameValues;
                ForwardAddPass = forwardAddPass;
                Transparent = transparent;
                IsLinear = isLinear;
                UsesScreenSpaceShadow = usesScreenSpaceShadow;
                HasAlphaTestShadowFallback = hasAlphaTestShadowFallback;
                AlphaTestShadowBaseMap = alphaTestShadowBaseMap;
                AlphaTestShadowUvST = alphaTestShadowUvST;
                AlphaTestShadowCutoff = alphaTestShadowCutoff;
                AlphaTestShadowAlphaScale = alphaTestShadowAlphaScale;
                FrameValues = frameValues;
                OwnedConstantBuffers = ownedConstantBuffers;
                HasCameraTextures = scene.CameraTextures.Count > 0;
                UsesDynamicPerDrawTextures = passes.Any(static p => p.UsesDynamicPerDrawTextures);
                UsesForwardPlusBuffers = passes.Any(static p => p.UsesForwardPlusBuffers);
            }

            public ShaderPreviewScene Scene { get; }
            public CompiledPass[] Passes { get; }
            public CompiledPass? ShadowCasterPass { get; }
            public Dictionary<string, NumericsVector4>? ShadowCasterFrameValues { get; }
            public CompiledPass? ForwardAddPass { get; }
            public bool Transparent { get; }
            public bool IsLinear { get; }
            public bool HasCameraTextures { get; }
            public bool UsesScreenSpaceShadow { get; }
            public bool UsesDynamicPerDrawTextures { get; }
            public bool UsesForwardPlusBuffers { get; }
            public bool HasAlphaTestShadowFallback { get; }
            public ShaderPreviewRenderer.GpuTexture AlphaTestShadowBaseMap { get; }
            public NumericsVector4 AlphaTestShadowUvST { get; }
            public float AlphaTestShadowCutoff { get; }
            public float AlphaTestShadowAlphaScale { get; }
            public Dictionary<string, NumericsVector4> FrameValues { get; }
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

        public bool HasMaterial(int key) => _materials.ContainsKey(key);

        public bool HasMesh(int key) => _meshes.ContainsKey(key);

        private int GetDrawRenderQueue(in Scene3DShaderDraw draw)
        {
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
                || scene.DepthBlitSamples != 0 || scene.TerrainMesh != null || scene.NoiseSettings != null
                || scene.LightingPass != BuiltInLightingPass.None)
            {
                throw new NotSupportedException("the shader needs camera or post-processing inputs");
            }

            if (scene.Geometry is not (ShaderPreviewGeometry.Sphere or ShaderPreviewGeometry.Plane))
            {
                throw new NotSupportedException($"the shader draws {scene.Geometry} geometry");
            }

            var draws = scene.Operations.OfType<ShaderPreviewDraw>().ToArray();
            if (draws.Length == 0)
            {
                throw new NotSupportedException("the shader has no forward pass");
            }
            if (draws.Length != scene.Operations.Count)
            {
                throw new NotSupportedException("the shader uses grab, compute or copy passes");
            }

            bool isLinear = isSrp || scene.LinearColorSpace;
            bool transparent = isSrp
                ? (scene.RenderQueue > 2500 || draws.Any(static d => HasColorBlending(d.Pass.State)))
                : draws.Any(static d => HasColorBlending(d.Pass.State));
            var frameValues = new Dictionary<string, NumericsVector4>(32 + scene.CameraTextures.Count * 2, StringComparer.Ordinal);
            PopulateLegacyFrameValues(frameValues, scene, isLinear, ProbeTargetSize, ProbeTargetSize, ShaderPreviewCamera.Near, ShaderPreviewCamera.Far, sceneLighting: null);
            var ownedConstantBuffers = new List<GpuBufferHandle>();
            var compiledPasses = new CompiledPass[draws.Length];
            var materialTextures = new Dictionary<string, ShaderPreviewRenderer.GpuTexture>(StringComparer.Ordinal);
            bool usesScreenSpaceShadow = false;
            CompiledPass? shadowCasterPass = null;
            Dictionary<string, NumericsVector4>? shadowCasterFrameValues = null;
            CompiledPass? forwardAddPass = null;

            try
            {
                using (_device.EnterContextScope())
                {
                    for (int drawIndex = 0; drawIndex < draws.Length; drawIndex++)
                    {
                        var draw = draws[drawIndex];
                        if (draw.Output != null || draw.Inputs?.Count > 0 || draw.ComputeBuffers?.Count > 0 || draw.Geometry != null
                            || draw.Viewport != null || draw.ProceduralVertexCount != 0 || draw.Billboard != null
                            || draw.PointPass != ShaderPreviewPointPass.None || draw.SkyboxSide >= 0
                            || draw.Pass.Geometry != null || draw.Pass.Hull != null || draw.Pass.Domain != null)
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
                        var gpu = GetPass(draw.Pass);
                        Dictionary<string, NumericsVector4>? ownValuesTarget = null;
                        IReadOnlyDictionary<string, NumericsVector4> effectiveFrameValues = frameValues;
                        if (draw.Values is { Count: > 0 } ownValues)
                        {
                            ownValuesTarget = new Dictionary<string, NumericsVector4>(frameValues, StringComparer.Ordinal);
                            foreach (var (vName, vVal) in ownValues)
                            {
                                ownValuesTarget[vName] = vVal;
                            }
                            effectiveFrameValues = ownValuesTarget;
                        }

                        var frameDraw = draw with { Values = effectiveFrameValues };
                        var probeDraw = frameDraw with { Matrices = IdentityObjectMatrices };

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
                            isForwardBase);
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
                            isForwardBase);

                        compiledPasses[drawIndex] = new CompiledPass(
                            draw,
                            frameDraw,
                            ownValuesTarget,
                            gpu,
                            compiledVertex,
                            compiledFragment);
                    }

                    // Optional real ShadowCasterDraw pass compilation (best-effort; falls back to built-in ShadowCaster if unsupported).
                    if (scene.ShadowCasterDraw is { } rawShadowDraw
                        && rawShadowDraw.Pass.Geometry == null
                        && rawShadowDraw.Pass.Hull == null
                        && rawShadowDraw.Pass.Domain == null
                        && !HasUnsupportedScenePassVariant(rawShadowDraw.Pass, out _))
                    {
                        var shadowCbs = new List<GpuBufferHandle>();
                        try
                        {
                            var shadowFv = new Dictionary<string, NumericsVector4>(16, StringComparer.Ordinal);
                            PopulateLegacyFrameValues(shadowFv, scene, isLinear, ShadowMapSize, ShadowMapSize, 0.5f, 1000f, sceneLighting: null);
                            var shadowFrameDraw = rawShadowDraw with { Values = shadowFv };
                            var shadowProbeDraw = shadowFrameDraw with { Matrices = IdentityObjectMatrices };
                            var shadowGpu = GetShadowPassMeta(rawShadowDraw.Pass);
                            var sv = CompileStage(scene, rawShadowDraw, shadowProbeDraw, rawShadowDraw.Pass.Vertex,
                                shadowGpu.UnusedVertexParameter, shadowGpu.VertexStructuredDecls, isSrp, materialTextures, shadowCbs, isForwardBase: false);
                            var sf = CompileStage(scene, rawShadowDraw, shadowProbeDraw, rawShadowDraw.Pass.Fragment,
                                null, shadowGpu.FragmentStructuredDecls, isSrp, materialTextures, shadowCbs, isForwardBase: false);
                            shadowCasterPass = new CompiledPass(rawShadowDraw, shadowFrameDraw, null, shadowGpu, sv, sf);
                            shadowCasterFrameValues = shadowFv;
                            ownedConstantBuffers.AddRange(shadowCbs);
                        }
                        catch (Exception ex) when (ex is InvalidDataException or NotSupportedException)
                        {
                            foreach (var cb in shadowCbs) ReleaseBuffer(cb);
                            shadowCasterPass = null;
                            shadowCasterFrameValues = null;
                        }
                    }

                    // Optional Built-in ForwardAddDraw pass compilation (best-effort for up to 4 nearest punctual lights).
                    if (!isSrp && scene.ForwardAddDraw is { } rawAddDraw
                        && rawAddDraw.Pass.Geometry == null
                        && rawAddDraw.Pass.Hull == null
                        && rawAddDraw.Pass.Domain == null
                        && !HasUnsupportedScenePassVariant(rawAddDraw.Pass, out _))
                    {
                        var addCbs = new List<GpuBufferHandle>();
                        try
                        {
                            var addFrameDraw = rawAddDraw with { Values = frameValues };
                            var addProbeDraw = addFrameDraw with { Matrices = IdentityObjectMatrices };
                            var addGpu = GetPass(rawAddDraw.Pass);
                            var av = CompileStage(scene, rawAddDraw, addProbeDraw, rawAddDraw.Pass.Vertex,
                                addGpu.UnusedVertexParameter, addGpu.VertexStructuredDecls, isSrp: false, materialTextures, addCbs, isForwardBase: false, isForwardAdd: true);
                            var af = CompileStage(scene, rawAddDraw, addProbeDraw, rawAddDraw.Pass.Fragment,
                                null, addGpu.FragmentStructuredDecls, isSrp: false, materialTextures, addCbs, isForwardBase: false, isForwardAdd: true);
                            forwardAddPass = new CompiledPass(rawAddDraw, addFrameDraw, null, addGpu, av, af);
                            ownedConstantBuffers.AddRange(addCbs);
                        }
                        catch (Exception ex) when (ex is InvalidDataException or NotSupportedException)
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
                usesScreenSpaceShadow,
                hasAlphaTest,
                alphaTestTex,
                alphaTestUvSt,
                alphaTestCutoff,
                alphaTestAlphaScale,
                frameValues,
                ownedConstantBuffers);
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
            Scene3DEffectiveLighting? sceneLighting,
            Scene3DShaderRenderOptions options,
            bool anyForwardPlusMaterial,
            CancellationToken token)
        {
            ctx.FrameId = frameId;
            ctx.Width = width;
            ctx.Height = height;
            ctx.Near = near;
            ctx.Far = far;
            ctx.Time = time;
            ctx.View = view;
            ctx.RenderProjection = renderProjection;
            ctx.ViewProj = view * renderProjection;
            ctx.InvViewProj = NumericsMatrix4x4.Invert(ctx.ViewProj, out var invVp) ? invVp : NumericsMatrix4x4.Identity;
            ctx.Eye = eye;
            ctx.SceneLighting = sceneLighting;
            ctx.Options = options;
            ctx.ShadowActive = false;
            ctx.ScreenSpaceShadowReady = false;

            // Main directional light resolution (RH -> Unity LH -X)
            var fallbackLightDirLH = NumericsVector3.Normalize(new NumericsVector3(-0.45f, 0.78f, 0.42f));
            if (sceneLighting?.MainLightInfo is { IsEnabled: true } mainInfo)
            {
                var forwardLH = UrpRenderPipelineProvider.ConvertDirectionRhToLh(mainInfo.EffectiveDirectionRH, -fallbackLightDirLH);
                ctx.MainLightDirLH = -forwardLH;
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

            // Pack additional lights (URP Forward + Forward+)
            var additionalLights = sceneLighting?.AdditionalLights;
            ctx.PackedAdditionalLinear = UrpRenderPipelineProvider.PackAdditionalLights(additionalLights, linearColorSpace: true);
            ctx.HasDynamicAdditionalLights = ctx.PackedAdditionalLinear.Count > 0;

            if (anyForwardPlusMaterial && (options.UnifiedMode || ctx.HasDynamicAdditionalLights))
            {
                UploadForwardPlusStructuredBuffers(ctx.PackedAdditionalLinear);
            }

            // Resolve Fog, L2 SH, Environment Reflection, and bake Skybox Cubemap IBL if needed.
            ResolveFrameEnvironmentAndBakeIbl(ctx, token);
        }

        private void UploadForwardPlusStructuredBuffers(PackedUrpAdditionalLights packed)
        {
            UploadOrResizeMutableStructuredBuffer(
                ref _dynamicAdditionalLightsSb,
                ref _dynamicAdditionalLightsSbByteLen,
                packed.StructuredBufferBytes,
                packed.StructuredBufferStride);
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

        private void UploadOrResizeMutableStructuredBuffer(ref GpuBufferHandle handle, ref int currentByteLen, byte[] data, int stride)
        {
            int safeStride = Math.Max(4, stride);
            int targetLen = Math.Max(safeStride, ((data.Length + safeStride - 1) / safeStride) * safeStride);
            if (!handle.IsValid || currentByteLen != targetLen)
            {
                ReleaseBuffer(handle);
                byte[] initData = data.Length == targetLen ? data : PadBytes(data, targetLen);
                handle = _device.CreateBuffer(initData, PreviewBufferKind.StructuredShaderResource, mutable: true, structureStride: safeStride);
                currentByteLen = targetLen;
                return;
            }

            if (data.Length == targetLen)
            {
                _device.UpdateBuffer<byte>(handle, data);
            }
            else
            {
                _device.UpdateBuffer<byte>(handle, PadBytes(data, targetLen));
            }

            static byte[] PadBytes(byte[] src, int len)
            {
                var buf = new byte[len];
                src.AsSpan(0, Math.Min(src.Length, len)).CopyTo(buf);
                return buf;
            }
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
                _opaqueLinearScratch.Clear();
                _opaqueGammaScratch.Clear();
                _transparentScratch.Clear();

                bool anyOpaqueSamplesCamera = false;
                bool anyTransparentSamplesCamera = false;
                bool anyBuiltInScreenSpaceShadow = false;
                bool anyForwardPlusMaterial = false;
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

                        if (d.CastShadows != 0 && (!mat.Transparent || d.CastShadows == Renderer.ShadowCastingModeShadowsOnly))
                        {
                            _shadowCastersScratch.Add(d);
                        }

                        if (d.ShadowPassOnly || d.CastShadows == Renderer.ShadowCastingModeShadowsOnly)
                        {
                            continue;
                        }

                        _visibleScratch.Add(d);
                        anyForwardPlusMaterial |= mat.UsesForwardPlusBuffers;
                        if (mat.Transparent)
                        {
                            _transparentScratch.Add(d);
                            if (mat.HasCameraTextures) anyTransparentSamplesCamera = true;
                        }
                        else if (mat.IsLinear)
                        {
                            _opaqueLinearScratch.Add(d);
                            if (mat.HasCameraTextures) anyOpaqueSamplesCamera = true;
                        }
                        else
                        {
                            _opaqueGammaScratch.Add(d);
                            if (mat.UsesScreenSpaceShadow) anyBuiltInScreenSpaceShadow = true;
                        }
                    }
                }

                if (_opaqueLinearScratch.Count > 1) _opaqueLinearScratch.Sort(_opaqueSortComparison);
                if (_opaqueGammaScratch.Count > 1) _opaqueGammaScratch.Sort(_opaqueSortComparison);
                if (_transparentScratch.Count > 1) _transparentScratch.Sort(_transparentSortComparison);

                var frameCtx = _frameContext;
                PopulateSceneFrameContext(frameCtx, frameId, view, renderProjection, eye, width, height, near, far, time,
                    sceneLighting, options, anyForwardPlusMaterial, token);

                var rendered = new HashSet<int>(_visibleScratch.Count + _shadowCastersScratch.Count);

                // 1. Real-Time 2048x2048 D32F Directional Shadow Pass
                ExecuteDirectionalShadowPass(frameCtx, rendered, token);

                // 2. Clear Depth & Render Real Scene Skybox (or clean gradient backdrop) into _hdrTarget
                _device.ClearBindings();
                _device.ClearDepth(_depthTexture, 0f, clearStencil: true);

                bool skyRendered = false;
                if (options.EnableSkybox && _skyboxMaterial != null)
                {
                    skyRendered = DrawRealSkybox(_target, frameCtx, token);
                }
                if (!skyRendered)
                {
                    DrawSkyBackdrop(view, renderProjection, width, height, sceneLighting, linearOutput: true);
                }

                if (anyOpaqueSamplesCamera)
                {
                    _device.ClearBindings();
                    _device.CopyColor(_target, _opaqueCopy.Image, resolveMultisample: false);
                    _device.CopyColor(_depthTexture, _depthCopy.Image, resolveMultisample: false);
                }

                // 3. Prepare Fallback PBR Frame CB once if any fallback draw exists
                if (anyFallbackDraw)
                {
                    PrepareFallbackSceneFrameCb(frameCtx);
                }

                // 4. Unified Opaque Linear Pass (Real URP/SRP + Native Fallback PBR co-rendered into _hdrTarget + _depthTexture)
                if (_opaqueLinearScratch.Count > 0)
                {
                    DrawUnifiedList(_target, _opaqueLinearScratch, frameCtx, rendered, unifiedTransparentPass: false, token);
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

                // 6. Optional single GPU-to-GPU copy for refractive transparents/water (now contains Real Shaders + Fallback PBR + Skybox!)
                if (anyTransparentSamplesCamera)
                {
                    _device.ClearBindings();
                    _device.CopyColor(_target, _opaqueCopy.Image, resolveMultisample: false);
                    _device.CopyColor(_depthTexture, _depthCopy.Image, resolveMultisample: false);
                }

                // 7. Unified Transparent Pass (ALL real transparents + Fallback PBR transparents sorted back-to-front directly into _hdrTarget)
                if (_transparentScratch.Count > 0)
                {
                    DrawUnifiedList(_target, _transparentScratch, frameCtx, rendered, unifiedTransparentPass: true, token);
                }

                // 8. GPU ACES Filmic Tonemap + Linear-to-sRGB into shared BGRA8 ping-pong or RGBA8 present target
                byte[] presentPixels = ExecuteGpuAcesTonemapAndPresent(
                    _target,
                    width,
                    height,
                    frameId,
                    options,
                    out nint sharedHandle,
                    out int presentSlotIndex);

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

                // Built-in gamma transparent shaders output sRGB; render contiguous runs into _builtinGammaTarget
                // and merge them via premultiplied sRGB-to-linear alpha blending so they are never double-gamma-encoded
                // while preserving exact back-to-front ordering with linear URP/Fallback PBR transparents.
                if (unifiedTransparentPass && !material.IsLinear)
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
                        if (runMat.IsLinear)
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
                                    rebindPerDrawCbSlot);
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

                bindState.IsFallbackBound = false;
                bool drawn = false;
                var matrixCache = new DrawMatrixCache
                {
                    World = item.WorldUnity,
                    IsMirrored = IsMirroredTransform(item.WorldUnity)
                };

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
                            rebindPerDrawCbSlot);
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

                if (bindState.LastVertexBuffer != mesh.Vertices || bindState.LastIndexBuffer != mesh.Indices)
                {
                    _device.SetGeometry(mesh.Vertices, mesh.Indices, ShaderPreviewRenderer.VertexStride, PreviewPrimitiveTopology.TriangleList);
                    bindState.LastVertexBuffer = mesh.Vertices;
                    bindState.LastIndexBuffer = mesh.Indices;
                }

                var dummyDrawCtx = default(DrawContext);
                if (!ReferenceEquals(bindState.LastMaterialPass, compiledPass))
                {
                    EnsureMaterialFrameValues(material, frameCtx);
                    BindCompiledStageResources(material, compiledPass, compiledPass.Vertex, ShaderPreviewProgramKind.Vertex,
                        compiledPass.Gpu.UnusedVertexParameter, frameCtx.View, frameCtx.RenderProjection, frameCtx.Eye,
                        frameCtx.Width, frameCtx.Time, frameCtx.FrameId, frameCtx, in dummyDrawCtx);
                    bindState.LastMaterialPass = compiledPass;
                }

                if (compiledPass.Vertex.PerDrawBuffers.Length > 0)
                {
                    var matrixCache = new DrawMatrixCache
                    {
                        World = item.WorldUnity,
                        IsMirrored = isMirrored
                    };
                    UpdateStagePerDrawBuffers(compiledPass.Vertex, ShaderPreviewProgramKind.Vertex,
                        ref matrixCache, frameCtx.View, frameCtx.RenderProjection, rebindPerDrawCbSlot, frameCtx, ref dummyDrawCtx, material.IsLinear);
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
                if (light == null || !light.IsEnabled || light.Kind is not (LightType.Point or LightType.Spot)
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

            if (bindState.LastVertexBuffer != mesh.Vertices || bindState.LastIndexBuffer != mesh.Indices)
            {
                _device.SetGeometry(mesh.Vertices, mesh.Indices, ShaderPreviewRenderer.VertexStride, PreviewPrimitiveTopology.TriangleList);
                bindState.LastVertexBuffer = mesh.Vertices;
                bindState.LastIndexBuffer = mesh.Indices;
            }

            var drawCtx = default(DrawContext);
            drawCtx.IsForwardAddPass = true;
            if (!ReferenceEquals(bindState.LastMaterialPass, forwardAddPass))
            {
                EnsureMaterialFrameValues(material, frameCtx);
                BindCompiledStageResources(material, forwardAddPass, forwardAddPass.Vertex, ShaderPreviewProgramKind.Vertex,
                    forwardAddPass.Gpu.UnusedVertexParameter, frameCtx.View, frameCtx.RenderProjection, frameCtx.Eye,
                    frameCtx.Width, frameCtx.Time, frameCtx.FrameId, frameCtx, in drawCtx);
                BindCompiledStageResources(material, forwardAddPass, forwardAddPass.Fragment, ShaderPreviewProgramKind.Pixel,
                    unusedVertexParameter: null, frameCtx.View, frameCtx.RenderProjection, frameCtx.Eye,
                    frameCtx.Width, frameCtx.Time, frameCtx.FrameId, frameCtx, in drawCtx);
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

                if (forwardAddPass.Vertex.PerDrawBuffers.Length > 0)
                {
                    UpdateStagePerDrawBuffers(forwardAddPass.Vertex, ShaderPreviewProgramKind.Vertex,
                        ref matrixCache, frameCtx.View, frameCtx.RenderProjection, rebindPerDrawCbSlot, frameCtx, ref drawCtx, isLinear: false);
                }
                if (forwardAddPass.Fragment.PerDrawBuffers.Length > 0)
                {
                    UpdateStagePerDrawBuffers(forwardAddPass.Fragment, ShaderPreviewProgramKind.Pixel,
                        ref matrixCache, frameCtx.View, frameCtx.RenderProjection, rebindPerDrawCbSlot, frameCtx, ref drawCtx, isLinear: false);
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
                _opaqueGammaScratch.Clear();
                _transparentScratch.Clear();
                _drawnTransparentsScratch.Clear();
                _drawnUnblendedTransparentsScratch.Clear();
                _drawnBlendedTransparentsScratch.Clear();

                bool anyOpaqueSamplesCamera = false;
                bool anyTransparentSamplesCamera = false;
                bool anyBuiltinOpaque = false;

                for (int i = 0; i < draws.Count; i++)
                {
                    var d = draws[i];
                    if (!d.IsFallbackPbr && _materials.TryGetValue(d.MaterialKey, out var mat) && _meshes.ContainsKey(d.MeshKey))
                    {
                        _visibleScratch.Add(d);
                        if (mat.Transparent)
                        {
                            _transparentScratch.Add(d);
                            if (mat.HasCameraTextures) anyTransparentSamplesCamera = true;
                        }
                        else
                        {
                            _opaqueScratch.Add(d);
                            if (mat.HasCameraTextures) anyOpaqueSamplesCamera = true;
                            if (!mat.IsLinear) anyBuiltinOpaque = true;
                        }
                    }
                }

                if (_opaqueScratch.Count > 1) _opaqueScratch.Sort(_opaqueSortComparison);
                if (_transparentScratch.Count > 1) _transparentScratch.Sort(_transparentSortComparison);

                var frameCtx = _frameContext;
                frameCtx.FrameId = frameId;
                frameCtx.Width = width;
                frameCtx.Height = height;
                frameCtx.Near = near;
                frameCtx.Far = far;
                frameCtx.Time = time;
                frameCtx.View = view;
                frameCtx.RenderProjection = renderProjection;
                frameCtx.ViewProj = view * renderProjection;
                frameCtx.Eye = eye;
                frameCtx.SceneLighting = sceneLighting;
                frameCtx.Options = options;
                frameCtx.ShadowActive = false;
                frameCtx.ScreenSpaceShadowReady = false;
                frameCtx.HasDynamicAdditionalLights = false;
                frameCtx.PackedAdditionalLinear = UrpRenderPipelineProvider.PackAdditionalLights(null);

                _device.ClearBindings();
                _device.ClearDepth(_depthTexture, 0f, clearStencil: true);

                bool drawSkyBackdrop = anyTransparentSamplesCamera || anyOpaqueSamplesCamera;
                if (drawSkyBackdrop)
                {
                    DrawSkyBackdrop(view, renderProjection, width, height, sceneLighting, _linearTargets);
                    if (anyOpaqueSamplesCamera)
                    {
                        _device.ClearBindings();
                        _device.CopyColor(_target, _opaqueCopy.Image, resolveMultisample: false);
                        _device.CopyColor(_depthTexture, _depthCopy.Image, resolveMultisample: false);
                    }
                }
                else
                {
                    _device.ClearColor(_target, new NumericsVector4(0.20f, 0.22f, 0.26f, 0f));
                }

                var rendered = new HashSet<int>(_visibleScratch.Count);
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
                        _device.CopyColor(_depthTexture, _depthCopy.Image, resolveMultisample: false);
                    }

                    if (_transparentScratch.Count == 0)
                    {
                        return new Scene3DShaderFrame(width, height, opaqueColors, opaqueDepth, rendered);
                    }
                }
                else
                {
                    DrawLegacyList(_opaqueScratch, transparentPass: false);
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
                        _device.CopyColor(_depthTexture, _depthCopy.Image, resolveMultisample: false);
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
                                    rebindPerDrawCbSlot);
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

                        if (bindState.LastVertexBuffer != mesh.Vertices || bindState.LastIndexBuffer != mesh.Indices)
                        {
                            _device.SetGeometry(mesh.Vertices, mesh.Indices, ShaderPreviewRenderer.VertexStride, PreviewPrimitiveTopology.TriangleList);
                            bindState.LastVertexBuffer = mesh.Vertices;
                            bindState.LastIndexBuffer = mesh.Indices;
                        }

                        var drawCtx = default(DrawContext);
                        drawCtx.Draw = item;
                        if (!ReferenceEquals(bindState.LastMaterialPass, compiledPass))
                        {
                            EnsureMaterialFrameValues(material, frameCtx);
                            BindCompiledStageResources(material, compiledPass, compiledPass.Vertex, ShaderPreviewProgramKind.Vertex,
                                compiledPass.Gpu.UnusedVertexParameter, view, renderProjection, eye, width, time, frameId, frameCtx, in drawCtx);
                            bindState.LastMaterialPass = compiledPass;
                        }

                        if (compiledPass.Vertex.PerDrawBuffers.Length > 0)
                        {
                            var matrixCache = new DrawMatrixCache
                            {
                                World = item.WorldUnity,
                                IsMirrored = isMirrored
                            };
                            UpdateStagePerDrawBuffers(compiledPass.Vertex, ShaderPreviewProgramKind.Vertex,
                                ref matrixCache, view, renderProjection, rebindPerDrawCbSlot, frameCtx, ref drawCtx, material.IsLinear);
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

        private static void PopulateLegacyFrameValues(
            Dictionary<string, NumericsVector4> values,
            ShaderPreviewScene scene,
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
            foreach (string name in scene.CameraTextures)
            {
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

        private static void PopulateUnifiedFrameValues(
            Dictionary<string, NumericsVector4> values,
            ShaderPreviewScene scene,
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
            foreach (string name in scene.CameraTextures)
            {
                values[name + "_TexelSize"] = new NumericsVector4(1f / width, 1f / height, width, height);
                values[name + "_ST"] = new NumericsVector4(1f, 1f, 0f, 0f);
            }

            var mainColor = isLinear ? frameCtx.MainLightColorLinear : frameCtx.MainLightColorGamma;
            values["_MainLightPosition"] = new NumericsVector4(frameCtx.MainLightDirLH, 0f);
            values["_MainLightColor"] = new NumericsVector4(mainColor, 1f);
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

            // Additional lights count + Forward+ params
            values["_AdditionalLightsCount"] = new NumericsVector4(frameCtx.PackedAdditionalLinear.Count, 0f, 0f, 0f);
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
            if (material.LastFrameValuesId == frameCtx.FrameId)
            {
                return;
            }

            material.LastFrameValuesId = frameCtx.FrameId;
            if (frameCtx.Options.UnifiedMode)
            {
                PopulateUnifiedFrameValues(material.FrameValues, material.Scene, material.IsLinear, frameCtx);
            }
            else
            {
                PopulateLegacyFrameValues(material.FrameValues, material.Scene, material.IsLinear,
                    frameCtx.Width, frameCtx.Height, frameCtx.Near, frameCtx.Far, frameCtx.SceneLighting);
            }

            for (int i = 0; i < material.Passes.Length; i++)
            {
                var compiledPass = material.Passes[i];
                if (compiledPass.OwnValuesTarget is { } ownTarget)
                {
                    if (frameCtx.Options.UnifiedMode)
                    {
                        PopulateUnifiedFrameValues(ownTarget, material.Scene, material.IsLinear, frameCtx);
                    }
                    else
                    {
                        PopulateLegacyFrameValues(ownTarget, material.Scene, material.IsLinear,
                            frameCtx.Width, frameCtx.Height, frameCtx.Near, frameCtx.Far, frameCtx.SceneLighting);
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
            bool rebindPerDrawCbSlot)
        {
            var pass = compiledPass.Operation.Pass;
            bool frontCounterClockwise = !matrixCache.IsMirrored;
            var pipeline = useOverlayTransparentBlend
                ? GetTransparentPipeline(pass, compiledPass.Gpu, frontCounterClockwise)
                : GetOpaquePipeline(pass, compiledPass.Gpu, frontCounterClockwise);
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
                    StencilReference: stencilRef));
                bindState.HasPipeline = true;
                bindState.LastPipeline = pipeline;
                bindState.LastStencilRef = stencilRef;
            }

            if (bindState.LastVertexBuffer != mesh.Vertices || bindState.LastIndexBuffer != mesh.Indices)
            {
                _device.SetGeometry(mesh.Vertices, mesh.Indices, ShaderPreviewRenderer.VertexStride, PreviewPrimitiveTopology.TriangleList);
                bindState.LastVertexBuffer = mesh.Vertices;
                bindState.LastIndexBuffer = mesh.Indices;
            }

            int effectiveLmIdx = drawCtx.Lightmap?.Index ?? -1;
            if (!ReferenceEquals(bindState.LastMaterialPass, compiledPass))
            {
                if (compiledPass.AnyNeedsFrameRefresh)
                {
                    EnsureMaterialFrameValues(material, frameCtx);
                }

                BindCompiledStageResources(material, compiledPass, compiledPass.Vertex, ShaderPreviewProgramKind.Vertex,
                    compiledPass.Gpu.UnusedVertexParameter, frameCtx.View, frameCtx.RenderProjection, frameCtx.Eye,
                    frameCtx.Width, frameCtx.Time, frameCtx.FrameId, frameCtx, in drawCtx);
                BindCompiledStageResources(material, compiledPass, compiledPass.Fragment, ShaderPreviewProgramKind.Pixel,
                    unusedVertexParameter: null, frameCtx.View, frameCtx.RenderProjection, frameCtx.Eye,
                    frameCtx.Width, frameCtx.Time, frameCtx.FrameId, frameCtx, in drawCtx);
                bindState.LastMaterialPass = compiledPass;
                bindState.LastLightmapIndex = effectiveLmIdx;
                bindState.LastSpecCubeImage = drawCtx.SpecCube.Image;
            }
            else if (compiledPass.UsesDynamicPerDrawTextures
                && (bindState.LastLightmapIndex != effectiveLmIdx || bindState.LastSpecCubeImage != drawCtx.SpecCube.Image))
            {
                RebindDynamicPerDrawTextures(compiledPass.Vertex, ShaderPreviewProgramKind.Vertex, frameCtx, in drawCtx);
                RebindDynamicPerDrawTextures(compiledPass.Fragment, ShaderPreviewProgramKind.Pixel, frameCtx, in drawCtx);
                bindState.LastLightmapIndex = effectiveLmIdx;
                bindState.LastSpecCubeImage = drawCtx.SpecCube.Image;
            }

            if (compiledPass.Vertex.PerDrawBuffers.Length > 0)
            {
                UpdateStagePerDrawBuffers(compiledPass.Vertex, ShaderPreviewProgramKind.Vertex,
                    ref matrixCache, frameCtx.View, frameCtx.RenderProjection, rebindPerDrawCbSlot, frameCtx, ref drawCtx, material.IsLinear);
            }
            if (compiledPass.Fragment.PerDrawBuffers.Length > 0)
            {
                UpdateStagePerDrawBuffers(compiledPass.Fragment, ShaderPreviewProgramKind.Pixel,
                    ref matrixCache, frameCtx.View, frameCtx.RenderProjection, rebindPerDrawCbSlot, frameCtx, ref drawCtx, material.IsLinear);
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
                depthOnly: false, frontCounterClockwise: false);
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
                    depthOnly: false, frontCounterClockwise: frontCounterClockwise);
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
                depthOnly: false, frontCounterClockwise: frontCounterClockwise);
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
                depthOnly: true, frontCounterClockwise: frontCounterClockwise);
            cache.Add(pass, pipeline);
            return pipeline;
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
            int size,
            float time,
            long frameId,
            SceneFrameContext frameCtx,
            in DrawContext drawCtx) =>
            BindCompiledStageResourcesRaw(material.Scene, compiledPass, stage, kind, unusedVertexParameter,
                view, projection, eye, size, time, frameId, frameCtx, in drawCtx);

        private void BindCompiledStageResourcesRaw(
            ShaderPreviewScene scene,
            CompiledPass compiledPass,
            CompiledStage stage,
            ShaderPreviewProgramKind kind,
            ShaderPreviewParameter? unusedVertexParameter,
            NumericsMatrix4x4 view,
            NumericsMatrix4x4 projection,
            NumericsVector3 eye,
            int size,
            float time,
            long frameId,
            SceneFrameContext frameCtx,
            in DrawContext drawCtx)
        {
            var buffers = stage.Buffers;
            for (int i = 0; i < buffers.Length; i++)
            {
                var cb = buffers[i];
                if (cb.Frequency == BufferUpdateFrequency.PerFrame)
                {
                    if (cb.LastUpdatedFrameId != frameId)
                    {
                        ShaderPreviewService.BindConstantsInto(
                            cb.ScratchData!,
                            scene,
                            compiledPass.FrameDraw,
                            cb.Buffer,
                            view,
                            projection,
                            eye,
                            size,
                            NoCapturedTextures,
                            time,
                            0f,
                            null,
                            null,
                            null,
                            null,
                            unusedVertexParameter);
                        if (cb.FramePatches is { Length: > 0 } && frameCtx.Options.UnifiedMode)
                        {
                            ApplyFramePatches(cb.ScratchData!, cb.FramePatches, frameCtx);
                        }
                        _device.UpdateBuffer<byte>(cb.GpuBuffer, cb.ScratchData!);
                        cb.LastUpdatedFrameId = frameId;
                    }
                }
                else if (cb.Frequency == BufferUpdateFrequency.PerDraw && cb.NeedsFrameRefresh && cb.LastUpdatedFrameId != frameId)
                {
                    ShaderPreviewService.BindConstantsInto(
                        cb.BaseData!,
                        scene,
                        compiledPass.FrameDraw,
                        cb.Buffer,
                        view,
                        projection,
                        eye,
                        size,
                        NoCapturedTextures,
                        time,
                        0f,
                        null,
                        null,
                        null,
                        null,
                        unusedVertexParameter);
                    if (cb.FramePatches is { Length: > 0 } && frameCtx.Options.UnifiedMode)
                    {
                        ApplyFramePatches(cb.BaseData!, cb.FramePatches, frameCtx);
                    }
                    cb.LastUpdatedFrameId = frameId;
                }

                _device.SetConstantBuffer(kind, cb.Slot, cb.GpuBuffer);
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
            if (frameCtx.Options.UnifiedMode || frameCtx.HasDynamicAdditionalLights)
            {
                switch (sb.DynamicKind)
                {
                    case DynamicStructuredKind.AdditionalLights
                        when _dynamicAdditionalLightsSb.IsValid
                             && (sb.DeclaredStride == 0 || sb.DeclaredStride == UrpRenderPipelineProvider.AdditionalLightBufferStride):
                        return _dynamicAdditionalLightsSb;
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
                case DynamicTextureKind.MainLightShadowMap:
                    return frameCtx.ShadowActive && _shadowMap.IsValid
                        ? ShadowMapTextureWithComparisonSampler
                        : tex.StaticTexture;
                case DynamicTextureKind.ScreenSpaceShadowMap:
                    return frameCtx.ScreenSpaceShadowReady && _screenSpaceShadowTarget.IsValid
                        ? ScreenSpaceShadowTexture
                        : tex.StaticTexture;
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
                    case FramePatchKind.FpParams0:
                        WriteVectorRaw(dest, p.Offset, p.Columns, packedAdd.FpParams0);
                        break;
                    case FramePatchKind.FpParams1:
                        WriteVectorRaw(dest, p.Offset, p.Columns, packedAdd.FpParams1);
                        break;
                    case FramePatchKind.FpParams2:
                        WriteVectorRaw(dest, p.Offset, p.Columns, packedAdd.FpParams2);
                        break;
                }
            }
        }

        private static void WriteVectorArray(
            Span<byte> dest,
            int offset,
            byte columns,
            int arraySize,
            NumericsVector4[] source,
            NumericsVector4 fallback)
        {
            int byteLength = columns * sizeof(float);
            for (int elem = 0; elem < arraySize; elem++)
            {
                int pos = offset + elem * 16;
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
            var perDraw = stage.PerDrawBuffers;
            for (int i = 0; i < perDraw.Length; i++)
            {
                var cb = perDraw[i];
                var dest = cb.ScratchData!.AsSpan();
                cb.BaseData!.AsSpan().CopyTo(dest);

                if (cb.PerDrawMatrices is { Length: > 0 } matrixSlots)
                {
                    for (int s = 0; s < matrixSlots.Length; s++)
                    {
                        var slot = matrixSlots[s];
                        NumericsMatrix4x4 matrix = slot.Kind == PerDrawMatrixKind.WorldToLight
                            ? drawCtx.ForwardAddWorldToLight
                            : ResolvePerDrawMatrix(slot.Kind, ref cache, view, projection);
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
                    _device.SetConstantBuffer(kind, cb.Slot, cb.GpuBuffer);
                }
            }
        }

        private static void PatchPerDrawVector(
            Span<byte> dest,
            in PerDrawVectorSlot slot,
            in DrawMatrixCache cache,
            SceneFrameContext frameCtx,
            ref DrawContext drawCtx,
            bool isLinear)
        {
            switch (slot.Kind)
            {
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
            }
        }

        private static void EnsureUrpPerObjectLightIndices(SceneFrameContext frameCtx, ref DrawContext drawCtx)
        {
            if (drawCtx.HasUrpLightIndices) return;
            UrpRenderPipelineProvider.ComputePerObjectLightIndices(
                frameCtx.PackedAdditionalLinear,
                drawCtx.WorldCenterLH,
                out drawCtx.UrpLightData,
                out drawCtx.UrpLightIndices0,
                out drawCtx.UrpLightIndices1);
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
            bool isForwardAdd = false)
        {
            if (stage.StructuredBuffers.Length != 0 && !isSrp)
            {
                throw new NotSupportedException($"pass '{draw.Pass.PassName}' reads structured buffers");
            }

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
                bool needsFrameRefresh = false;
                bool needsInverseWorld = false;
                bool needsModelView = false;
                bool needsItmv = false;

                foreach (var param in buffer.Parameters)
                {
                    if (ReferenceEquals(param, unusedVertexParameter))
                    {
                        continue;
                    }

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
                        if (TryClassifyFramePatch(param, alignedSize, out var patchKind))
                        {
                            framePatchSlots ??= [];
                            framePatchSlots.Add(new FramePatchSlot(param.Offset, (byte)param.Rows, (byte)param.Columns, param.ArraySize, patchKind));
                            needsFrameRefresh = true;
                        }
                        else if (IsFrameDependentParameter(param, scene, draw))
                        {
                            needsFrameRefresh = true;
                        }
                    }
                }

                CompiledConstantBuffer compiled;
                if (matrixSlots is { Count: > 0 } || vectorSlots is { Count: > 0 })
                {
                    var baseData = new byte[alignedSize];
                    var scratchData = new byte[alignedSize];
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
                            NoCapturedTextures,
                            0f,
                            0f,
                            null,
                            null,
                            null,
                            null,
                            unusedVertexParameter);
                    }

                    var gpuBuf = _device.CreateBuffer<byte>(baseData, PreviewBufferKind.Constant, mutable: true);
                    ownedConstantBuffers.Add(gpuBuf);
                    compiled = new CompiledConstantBuffer(
                        buffer,
                        buffer.Slot,
                        BufferUpdateFrequency.PerDraw,
                        needsFrameRefresh,
                        gpuBuf,
                        baseData,
                        scratchData,
                        matrixSlots?.ToArray(),
                        vectorSlots?.ToArray(),
                        framePatchSlots?.ToArray(),
                        needsInverseWorld,
                        needsModelView,
                        needsItmv);
                    perDrawList.Add(compiled);
                }
                else if (needsFrameRefresh)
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
                        needsInverseTransposeModelView: false);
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
                        NoCapturedTextures,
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
                if (scene.CameraTextures.Contains(name))
                {
                    if (!isSrp)
                    {
                        throw new NotSupportedException($"texture '{binding.Name}' is provided by the camera");
                    }
                    compiledTextures[i] = new CompiledTextureBinding(
                        binding.Slot,
                        binding.SamplerSlot,
                        ShaderPreviewService.IsCameraDepthInput(name) ? DynamicTextureKind.CameraDepth : DynamicTextureKind.CameraOpaque,
                        StaticTexture: default);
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

                    var dynKind = ClassifyDynamicTexture(name, binding.Dimension);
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

                var dynSbKind = ClassifyDynamicStructuredBuffer(binding.Name);
                if (dynSbKind != DynamicStructuredKind.None)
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

        private static DynamicTextureKind ClassifyDynamicTexture(string name, ShaderPreviewTextureDimension dimension)
        {
            if (dimension == ShaderPreviewTextureDimension.Cube && name == "unity_SpecCube0")
            {
                return DynamicTextureKind.SpecCube0;
            }

            if (dimension == ShaderPreviewTextureDimension.Texture2D)
            {
                return name switch
                {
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

        private static DynamicStructuredKind ClassifyDynamicStructuredBuffer(string name) => name switch
        {
            "_AdditionalLightsBuffer" => DynamicStructuredKind.AdditionalLights,
            "urp_ZBinBuffer" => DynamicStructuredKind.ForwardPlusZBins,
            "urp_TileBuffer" => DynamicStructuredKind.ForwardPlusTiles,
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
            if (!param.IsMatrix || param.ArraySize != 1 || param.Type is not (0 or 3))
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

            switch (param.Name)
            {
                case "_Object2World":
                case "unity_ObjectToWorld":
                    kind = PerDrawMatrixKind.ObjectToWorld;
                    return true;
                case "_World2Object":
                case "unity_WorldToObject":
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
                case "unity_WorldToLight" when isForwardAdd:
                case "_LightMatrix0" when isForwardAdd:
                    kind = PerDrawMatrixKind.WorldToLight;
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
            if (param.IsMatrix || param.Type is not (0 or 3) || param.Rows != 1 || param.Columns is < 1 or > 4)
            {
                return false;
            }

            int byteLength = param.Columns * sizeof(float);
            if (param.Offset < 0 || param.ArraySize < 1 || param.Offset + (param.ArraySize - 1) * 16 + byteLength > alignedBufferSize)
            {
                return false;
            }

            if (param.ArraySize == 1)
            {
                switch (param.Name)
                {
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
                    case "unity_4LightPosX0" when !isSrp && isForwardBase:
                        kind = PerDrawVectorKind.BuiltIn4LightPosX0;
                        return true;
                    case "unity_4LightPosY0" when !isSrp && isForwardBase:
                        kind = PerDrawVectorKind.BuiltIn4LightPosY0;
                        return true;
                    case "unity_4LightPosZ0" when !isSrp && isForwardBase:
                        kind = PerDrawVectorKind.BuiltIn4LightPosZ0;
                        return true;
                    case "unity_4LightAtten0" when !isSrp && isForwardBase:
                        kind = PerDrawVectorKind.BuiltIn4LightAtten0;
                        return true;
                    case "unity_LightColor0" when !isSrp && isForwardBase:
                        kind = PerDrawVectorKind.BuiltInLightColor0;
                        return true;
                    case "unity_LightColor1" when !isSrp && isForwardBase:
                        kind = PerDrawVectorKind.BuiltInLightColor1;
                        return true;
                    case "unity_LightColor2" when !isSrp && isForwardBase:
                        kind = PerDrawVectorKind.BuiltInLightColor2;
                        return true;
                    case "unity_LightColor3" when !isSrp && isForwardBase:
                        kind = PerDrawVectorKind.BuiltInLightColor3;
                        return true;
                    case "_WorldSpaceLightPos0" when isForwardAdd:
                        kind = PerDrawVectorKind.ForwardAddLightPos;
                        return true;
                    case "_LightColor0" when isForwardAdd:
                        kind = PerDrawVectorKind.ForwardAddLightColor;
                        return true;
                }
            }
            else
            {
                if (isSrp && param.Name == "unity_LightIndices" && param.ArraySize == 2)
                {
                    kind = PerDrawVectorKind.LightIndices;
                    return true;
                }
                if (!isSrp && isForwardBase && param.Name == "unity_LightColor" && param.ArraySize >= 4)
                {
                    kind = PerDrawVectorKind.BuiltInLightColorArray;
                    return true;
                }
            }

            return false;
        }

        private static bool TryClassifyFramePatch(
            ShaderPreviewParameter param,
            int alignedBufferSize,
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
                    kind = FramePatchKind.ForwardPlusZBins;
                    return true;
                case "urp_Tiles" when param.ArraySize > 1:
                    kind = FramePatchKind.ForwardPlusTiles;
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
                default:
                    return false;
            }
        }

        internal static bool IsFrameDependentParameter(ShaderPreviewParameter param, ShaderPreviewScene scene, ShaderPreviewDraw draw)
        {
            string name = param.Name;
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
                or "_MainLightPosition"
                or "_MainLightColor"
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
                or "urp_Tiles"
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

            if (name.EndsWith("_TexelSize", StringComparison.Ordinal))
            {
                string slot = name[..^"_TexelSize".Length];
                string textureName = draw.TextureSource(slot);
                if (scene.CameraTextures.Contains(textureName))
                {
                    return true;
                }
            }

            if (name.EndsWith("_ST", StringComparison.Ordinal) && scene.CameraTextures.Contains(name[..^3]))
            {
                return true;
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

        private ShaderPreviewRenderer.GpuTexture GetOrUploadSharedTexture(ShaderPreviewTexture texture, string name)
        {
            if (_texturesByReference.TryGetValue(texture, out var cachedByRef))
            {
                return cachedByRef;
            }

            var key = SharedTextureKey.Create(texture);
            if (!_sharedTextures.TryGetValue(key, out var gpu))
            {
                gpu = ShaderPreviewRenderer.UploadTexture(_device, texture, name);
                _sharedTextures.Add(key, gpu);
            }

            _texturesByReference[texture] = gpu;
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

        private SceneGpuPass GetPass(LegacyShaderPreviewPass pass)
        {
            if (_passes.TryGetValue(pass, out var gpu))
            {
                return gpu;
            }

            var attributes = ShaderPreviewRenderer.ExtractVertexAttributes(pass.Vertex.Bytecode, usesSecondaryUv: true, uiElements: false);
            var pipeline = GetOrCreateGraphicsPipeline(pass.Vertex, pass.Fragment, pass.State, attributes, depthOnly: false, frontCounterClockwise: true);
            var vertexDecls = ExtractStructuredBufferStrides(pass.Vertex.Bytecode);
            var fragmentDecls = ExtractStructuredBufferStrides(pass.Fragment.Bytecode);
            gpu = new SceneGpuPass(pipeline, attributes, ShaderPreviewRenderer.FindUnusedVertexTransform(pass), vertexDecls, fragmentDecls);
            _passes.Add(pass, gpu);
            return gpu;
        }

        private SceneGpuPass GetShadowPassMeta(LegacyShaderPreviewPass pass)
        {
            if (_passes.TryGetValue(pass, out var gpu))
            {
                return gpu;
            }

            var attributes = ShaderPreviewRenderer.ExtractVertexAttributes(pass.Vertex.Bytecode, usesSecondaryUv: true, uiElements: false);
            var vertexDecls = ExtractStructuredBufferStrides(pass.Vertex.Bytecode);
            var fragmentDecls = ExtractStructuredBufferStrides(pass.Fragment.Bytecode);
            gpu = new SceneGpuPass(default, attributes, ShaderPreviewRenderer.FindUnusedVertexTransform(pass), vertexDecls, fragmentDecls);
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
            bool keepFragmentForDepthOnly = false)
        {
            var reversedState = AdaptStateForReversedZ(state);
            bool includeFragment = !depthOnly || (keepFragmentForDepthOnly && fragment != null);
            var key = new PipelineCacheKey(
                reversedState,
                BytecodeDigest.Compute(vertex.Bytecode),
                includeFragment ? BytecodeDigest.Compute(fragment?.Bytecode) : default,
                depthOnly,
                frontCounterClockwise);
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
                DepthOnly: depthOnly,
                FrontCounterClockwise: frontCounterClockwise));
            _pipelines.Add(key, pipeline);
            return pipeline;
        }

        private void EnsureTargets(int width, int height, bool unifiedMode)
        {
            bool effectiveLinear = unifiedMode || _linearMaterials;
            if (width == _targetWidth && height == _targetHeight && _linearTargets == effectiveLinear
                && _targetsUnified == unifiedMode && _target.IsValid)
            {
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
                Usage: PreviewTextureUsage.DepthStencil | PreviewTextureUsage.CopySource,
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
            bool linearOutput)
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
                DepthTarget: default,
                Pipeline: _skyPipeline,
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

                    ReleaseBuffer(_dynamicAdditionalLightsSb);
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
                _namedStructuredBuffers.Clear();
                _defaultStructuredBuffers.Clear();
                _targetTextures.Clear();
                _targetSamplers.Clear();
                _visibleScratch.Clear();
                _opaqueScratch.Clear();
                _opaqueLinearScratch.Clear();
                _opaqueGammaScratch.Clear();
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

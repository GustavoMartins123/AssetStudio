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
    float[]? TransparentDepth = null);

internal readonly record struct Scene3DShaderDraw(int ItemIndex, int MaterialKey, int MeshKey, NumericsMatrix4x4 WorldUnity, float ViewDepth);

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
        if (srgb >= 1f)
        {
            return 1f;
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
                // Unblended refractive shaders (e.g. Blend Off URP water) write direct linear radiance,
                // not premultiplied RGB; promote alpha to 1.0 so OpenGL composites without additive blowout.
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
                // Pure additive glow (alpha == 0): tonemap HDR radiance while keeping alpha 0.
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

    internal sealed class SceneRenderer : IDisposable
    {
        private const int ProbeTargetSize = 128;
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
            "unity_IndirectSpecColor"
        ];

        private readonly IShaderPreviewDevice _device;
        private readonly Dictionary<int, SceneMaterial> _materials = new();
        private readonly Dictionary<int, (GpuBufferHandle Vertices, GpuBufferHandle Indices, int Count)> _meshes = new();
        private readonly Dictionary<LegacyShaderPreviewPass, SceneGpuPass> _passes = new();
        private readonly Dictionary<PipelineCacheKey, GpuGraphicsPipelineHandle> _pipelines = new();
        private readonly Dictionary<LegacyShaderPreviewPass, GpuGraphicsPipelineHandle> _mirroredOpaquePipelines = new();
        private readonly Dictionary<LegacyShaderPreviewPass, GpuGraphicsPipelineHandle> _transparentPipelines = new();
        private readonly Dictionary<LegacyShaderPreviewPass, GpuGraphicsPipelineHandle> _mirroredTransparentPipelines = new();
        private readonly Dictionary<LegacyShaderPreviewPass, GpuGraphicsPipelineHandle> _depthOnlyPipelines = new();
        private readonly Dictionary<LegacyShaderPreviewPass, GpuGraphicsPipelineHandle> _mirroredDepthOnlyPipelines = new();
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
        private readonly HashSet<(int MaterialKey, string PassName)> _warnedPassErrors = new();
        private readonly Comparison<Scene3DShaderDraw> _opaqueSortComparison;
        private readonly Comparison<Scene3DShaderDraw> _transparentSortComparison;
        private Half[]? _hdrReadbackScratch;
        private int _targetWidth, _targetHeight;
        private bool _linearTargets, _linearMaterials;
        private bool _disposed;
        private long _frameId;
        private GpuTextureHandle _target, _depthTexture, _transparentDepthTexture;
        private ShaderPreviewRenderer.GpuTexture _opaqueCopy, _depthCopy;
        private GpuGraphicsPipelineHandle _skyPipeline;
        private GpuBufferHandle _skyVertexBuffer, _skyIndexBuffer, _skyConstantBuffer;
        private bool _skyInitialized;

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
            InverseTransposeModelView
        }

        private enum PerDrawVectorKind : byte
        {
            WorldTransformParams
        }

        private readonly record struct PerDrawMatrixSlot(int Offset, byte Rows, byte Columns, PerDrawMatrixKind Kind);
        private readonly record struct PerDrawVectorSlot(int Offset, byte Columns, PerDrawVectorKind Kind);

        private readonly record struct CompiledTextureBinding(
            int Slot,
            int SamplerSlot,
            bool IsCameraTexture,
            bool IsCameraDepth,
            ShaderPreviewRenderer.GpuTexture StaticTexture);

        private readonly record struct CompiledSamplerBinding(int Slot, GpuSamplerHandle Sampler);

        private readonly record struct CompiledStructuredBinding(int Slot, GpuBufferHandle Buffer);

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
            bool anyNeedsInverseTransposeModelView)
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
        }

        private struct PassBindState
        {
            public GpuGraphicsPipelineHandle LastPipeline;
            public byte LastStencilRef;
            public GpuBufferHandle LastVertexBuffer;
            public GpuBufferHandle LastIndexBuffer;
            public CompiledPass? LastMaterialPass;
            public bool HasPipeline;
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
                bool transparent,
                bool isLinear,
                Dictionary<string, NumericsVector4> frameValues,
                List<GpuBufferHandle> ownedConstantBuffers)
            {
                Scene = scene;
                Passes = passes;
                Transparent = transparent;
                IsLinear = isLinear;
                FrameValues = frameValues;
                OwnedConstantBuffers = ownedConstantBuffers;
                HasCameraTextures = scene.CameraTextures.Count > 0;
            }

            public ShaderPreviewScene Scene { get; }
            public CompiledPass[] Passes { get; }
            public bool Transparent { get; }
            public bool IsLinear { get; }
            public bool HasCameraTextures { get; }
            public Dictionary<string, NumericsVector4> FrameValues { get; }
            public List<GpuBufferHandle> OwnedConstantBuffers { get; }
            public Dictionary<string, ShaderPreviewRenderer.GpuTexture> Textures { get; } = new(StringComparer.Ordinal);
            public long LastFrameValuesId;
        }

        public SceneRenderer()
            : this(ShaderPreviewRendererFactory.Default.CreateDevice())
        {
        }

        public SceneRenderer(IShaderPreviewDevice device)
        {
            ArgumentNullException.ThrowIfNull(device);
            _device = device;
            _opaqueSortComparison = static (a, b) =>
            {
                int cmp = a.MaterialKey.CompareTo(b.MaterialKey);
                if (cmp != 0)
                {
                    return cmp;
                }
                cmp = a.MeshKey.CompareTo(b.MeshKey);
                return cmp != 0 ? cmp : a.ViewDepth.CompareTo(b.ViewDepth);
            };
            _transparentSortComparison = (a, b) =>
            {
                int cmp = _materials[a.MaterialKey].Scene.RenderQueue.CompareTo(_materials[b.MaterialKey].Scene.RenderQueue);
                return cmp != 0 ? cmp : b.ViewDepth.CompareTo(a.ViewDepth);
            };
        }

        public string BackendName => _device.BackendName;

        public ShaderPreviewBackendKind BackendKind => _device.BackendKind;

        public int MaterialCount => _materials.Count;

        public int MeshCount => _meshes.Count;

        public int CachedTextureCount => _sharedTextures.Count;

        public int CachedPipelineCount => _pipelines.Count;

        public bool HasMaterial(int key) => _materials.ContainsKey(key);

        public bool HasMesh(int key) => _meshes.ContainsKey(key);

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

            bool transparent = isSrp
                ? (scene.RenderQueue > 2500 || draws.Any(static d => HasColorBlending(d.Pass.State)))
                : draws.Any(static d => HasColorBlending(d.Pass.State));
            var frameValues = new Dictionary<string, NumericsVector4>(24 + scene.CameraTextures.Count * 2, StringComparer.Ordinal);
            PopulateFrameValues(frameValues, scene, isSrp, ProbeTargetSize, ProbeTargetSize, ShaderPreviewCamera.Near, ShaderPreviewCamera.Far, sceneLighting: null);
            var ownedConstantBuffers = new List<GpuBufferHandle>();
            var compiledPasses = new CompiledPass[draws.Length];
            var materialTextures = new Dictionary<string, ShaderPreviewRenderer.GpuTexture>(StringComparer.Ordinal);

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
                            ownedConstantBuffers);
                        var compiledFragment = CompileStage(
                            scene,
                            draw,
                            probeDraw,
                            draw.Pass.Fragment,
                            unusedVertexParameter: null,
                            gpu.FragmentStructuredDecls,
                            isSrp,
                            materialTextures,
                            ownedConstantBuffers);

                        compiledPasses[drawIndex] = new CompiledPass(
                            draw,
                            frameDraw,
                            ownValuesTarget,
                            gpu,
                            compiledVertex,
                            compiledFragment);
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

            var material = new SceneMaterial(scene, compiledPasses, transparent, isSrp, frameValues, ownedConstantBuffers);
            foreach (var kv in materialTextures)
            {
                material.Textures.Add(kv.Key, kv.Value);
            }

            _materials[key] = material;
            _linearMaterials |= isSrp;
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

            using (_device.EnterContextScope())
            {
                if (_meshes.TryGetValue(key, out var previous))
                {
                    ReleaseBuffer(previous.Vertices);
                    ReleaseBuffer(previous.Indices);
                }

                _meshes[key] = (
                    _device.CreateBuffer<ShaderPreviewRenderer.Vertex>(vertices, PreviewBufferKind.Vertex),
                    _device.CreateBuffer<uint>(indices, PreviewBufferKind.Index),
                    indices.Length);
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
            float? cameraFar = null)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            token.ThrowIfCancellationRequested();

            using (_device.EnterContextScope())
            {
                width = Math.Clamp(width, 1, ShaderPreviewService.MaxDrawTargetSize * 2);
                height = Math.Clamp(height, 1, ShaderPreviewService.MaxDrawTargetSize * 2);
                EnsureTargets(width, height);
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
                    if (_materials.TryGetValue(d.MaterialKey, out var mat) && _meshes.ContainsKey(d.MeshKey))
                    {
                        _visibleScratch.Add(d);
                        if (mat.Transparent)
                        {
                            _transparentScratch.Add(d);
                            if (mat.HasCameraTextures)
                            {
                                anyTransparentSamplesCamera = true;
                            }
                        }
                        else
                        {
                            _opaqueScratch.Add(d);
                            if (mat.HasCameraTextures)
                            {
                                anyOpaqueSamplesCamera = true;
                            }
                            if (!mat.IsLinear)
                            {
                                anyBuiltinOpaque = true;
                            }
                        }
                    }
                }

                if (_opaqueScratch.Count > 1)
                {
                    _opaqueScratch.Sort(_opaqueSortComparison);
                }
                if (_transparentScratch.Count > 1)
                {
                    _transparentScratch.Sort(_transparentSortComparison);
                }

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
                        if (_materials[d.MaterialKey].IsLinear)
                        {
                            _opaqueLinearScratch.Add(d);
                        }
                        else
                        {
                            _opaqueGammaScratch.Add(d);
                        }
                    }

                    DrawList(_opaqueLinearScratch, transparentPass: false);
                    _device.ClearBindings();

                    int pixelCount = checked(width * height);
                    var srpHdr = ReadRawHdrPixelsCopy(_target, width, height);
                    var srpDepth = ReadDepthPixels(_depthTexture, width, height);
                    opaqueColors = ResolveHdrToRgba8(srpHdr, pixelCount, transparent: false);

                    // Draw Built-in (UNITY_COLORSPACE_GAMMA) opaque passes into cleared target against the
                    // same reversed-Z depth buffer so they depth-occlude with SRP opaques without double-gamma.
                    _device.ClearColor(_target, NumericsVector4.Zero);
                    DrawList(_opaqueGammaScratch, transparentPass: false);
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
                    DrawList(_opaqueScratch, transparentPass: false);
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

                // Render transparent materials into a separate premultiplied overlay so OpenGL can composite
                // them after approximate opaque geometry with exact depth testing and alpha/additive blending.
                _device.ClearBindings();
                _device.ClearColor(_target, NumericsVector4.Zero);
                DrawList(_transparentScratch, transparentPass: true);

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
                        if (!anyUnblendedSkipsDepth)
                        {
                            CullOccludedTransparentDepth(unblendedDepth, opaqueDepth);
                        }

                        if (_drawnBlendedTransparentsScratch.Count > 0)
                        {
                            DrawTransparentDepthOnly(_drawnBlendedTransparentsScratch);
                            _device.ClearBindings();
                            transparentDepth = ReadDepthPixels(_transparentDepthTexture, width, height);
                            if (!anyTransparentSkipsDepth)
                            {
                                CullOccludedTransparentDepth(transparentDepth, opaqueDepth);
                            }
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
                        if (!anyTransparentSkipsDepth)
                        {
                            CullOccludedTransparentDepth(transparentDepth, opaqueDepth);
                        }
                    }

                    if (useHdrTarget)
                    {
                        if (anyLinearTransparent)
                        {
                            transparentColors = ReadHdrColorPixels(_target, width, height, transparent: true, unblendedDepth: unblendedDepth);
                        }
                        else
                        {
                            // All drawn transparents are Built-in gamma shaders inside an HDR target: clamp without double-gamma.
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
                            if (unblendedDepth != null)
                            {
                                PromoteUnblendedTransparentAlpha(transparentColors, unblendedDepth, promotePartialAlpha: true);
                            }
                        }
                    }
                    else
                    {
                        transparentColors = _device.ReadPixels(_target, width, height, PreviewTextureFormat.Rgba8Unorm);
                        if (unblendedDepth != null)
                        {
                            PromoteUnblendedTransparentAlpha(transparentColors, unblendedDepth, promotePartialAlpha: true);
                        }
                    }
                }

                return new Scene3DShaderFrame(width, height, opaqueColors, opaqueDepth, rendered, transparentColors, transparentDepth);

                void DrawList(
                    List<Scene3DShaderDraw> list,
                    bool transparentPass)
                {
                    var bindState = default(PassBindState);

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

                        for (int passIdx = 0; passIdx < material.Passes.Length; passIdx++)
                        {
                            var compiledPass = material.Passes[passIdx];
                            try
                            {
                                DrawObject(material, compiledPass, mesh, ref matrixCache, ref bindState,
                                    view, renderProjection, eye, width, height, near, far, time, frameId, transparentPass, sceneLighting);
                                drawn = true;
                                if (transparentPass)
                                {
                                    _drawnTransparentsScratch.Add((item, material, compiledPass));
                                }
                            }
                            catch (Exception ex) when (ex is InvalidDataException or NotSupportedException)
                            {
                                // Reset cached bind state after a failed pass so subsequent draws rebind cleanly.
                                bindState = default;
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

                        if (!ReferenceEquals(bindState.LastMaterialPass, compiledPass))
                        {
                            EnsureMaterialFrameValues(material, width, height, near, far, frameId, sceneLighting);
                            BindCompiledStageResources(material, compiledPass, compiledPass.Vertex, ShaderPreviewProgramKind.Vertex,
                                compiledPass.Gpu.UnusedVertexParameter, view, renderProjection, eye, width, time, frameId);
                            bindState.LastMaterialPass = compiledPass;
                        }

                        if (compiledPass.Vertex.PerDrawBuffers.Length > 0)
                        {
                            var matrixCache = new DrawMatrixCache
                            {
                                World = item.WorldUnity,
                                IsMirrored = isMirrored
                            };
                            UpdateStagePerDrawBuffers(compiledPass.Vertex, ShaderPreviewProgramKind.Vertex, ref matrixCache, view, renderProjection, rebindPerDrawCbSlot);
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

            // Convert reversed-Z GPU depth (near=1, far=0) back to standard [0..1] OpenGL depth (near=0, far=1)
            // so OpenGL GL_LEQUAL compositing and existing depth consumers stay 100% compatible.
            for (int i = 0; i < depth.Length; i++)
            {
                float rev = depth[i];
                depth[i] = float.IsFinite(rev) ? Math.Clamp(1f - rev, 0f, 1f) : 1f;
            }

            return depth;
        }

        private static void PopulateFrameValues(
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
                ApplyDynamicLightingValues(values, sceneLighting, isLinear);
            }
            else
            {
                for (int i = 0; i < DynamicLightingKeys.Length; i++)
                {
                    values.Remove(DynamicLightingKeys[i]);
                }
            }
        }

        private static void ApplyDynamicLightingValues(
            Dictionary<string, NumericsVector4> values,
            Scene3DEffectiveLighting lighting,
            bool isLinear)
        {
            // Mirror X from right-handed OpenGL light directions into Unity left-handed world space.
            var keyDirUnity = NormalizeDirectionOrDefault(
                new NumericsVector3(-lighting.KeyLightDirection.X, lighting.KeyLightDirection.Y, lighting.KeyLightDirection.Z),
                NumericsVector3.Normalize(new NumericsVector3(-0.50f, 0.78f, 0.38f)));
            var fillDirUnity = NormalizeDirectionOrDefault(
                new NumericsVector3(-lighting.FillLightDirection.X, lighting.FillLightDirection.Y, lighting.FillLightDirection.Z),
                NumericsVector3.Normalize(new NumericsVector3(0.62f, 0.45f, -0.58f)));

            // Studio key light (2.25) is calibrated for OpenGL PBR's 1/PI Lambert term; scale to match Unity's
            // direct radiance convention while preserving Scene Lights' native Unity intensity 1:1.
            float keyScale = lighting.UsingSceneLights ? 1f : 0.55f;
            var mainLightColor = SanitizeColor(lighting.KeyLightColor * keyScale, maxChannel: 4f);
            var fillColor = SanitizeColor(lighting.FillLightColor * 0.55f, maxChannel: 2f);
            var ambient = SanitizeColor(lighting.AmbientColor, maxChannel: 2f);

            // Build non-negative hemisphere L1 SH (sky top vs warm ground bounce + directional fill wrap).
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

        private static void EnsureMaterialFrameValues(
            SceneMaterial material,
            int width,
            int height,
            float near,
            float far,
            long frameId,
            Scene3DEffectiveLighting? sceneLighting)
        {
            if (material.LastFrameValuesId == frameId)
            {
                return;
            }

            material.LastFrameValuesId = frameId;
            PopulateFrameValues(material.FrameValues, material.Scene, material.IsLinear, width, height, near, far, sceneLighting);
            for (int i = 0; i < material.Passes.Length; i++)
            {
                var compiledPass = material.Passes[i];
                if (compiledPass.OwnValuesTarget is { } ownTarget)
                {
                    PopulateFrameValues(ownTarget, material.Scene, material.IsLinear, width, height, near, far, sceneLighting);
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

        private void DrawObject(
            SceneMaterial material,
            CompiledPass compiledPass,
            (GpuBufferHandle Vertices, GpuBufferHandle Indices, int Count) mesh,
            ref DrawMatrixCache matrixCache,
            ref PassBindState bindState,
            NumericsMatrix4x4 view,
            NumericsMatrix4x4 projection,
            NumericsVector3 eye,
            int width,
            int height,
            float near,
            float far,
            float time,
            long frameId,
            bool transparentPass,
            Scene3DEffectiveLighting? sceneLighting)
        {
            var pass = compiledPass.Operation.Pass;
            bool frontCounterClockwise = !matrixCache.IsMirrored;
            var pipeline = transparentPass
                ? GetTransparentPipeline(pass, compiledPass.Gpu, frontCounterClockwise)
                : GetOpaquePipeline(pass, compiledPass.Gpu, frontCounterClockwise);
            byte stencilRef = pass.State.Stencil?.Reference ?? 0;

            if (!bindState.HasPipeline || bindState.LastPipeline != pipeline || bindState.LastStencilRef != stencilRef)
            {
                _device.SetRenderPass(new PreviewRenderPassDesc(
                    ColorTarget: _target,
                    DepthTarget: _depthTexture,
                    Pipeline: pipeline,
                    ViewportX: 0,
                    ViewportY: 0,
                    ViewportWidth: width,
                    ViewportHeight: height,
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

            if (!ReferenceEquals(bindState.LastMaterialPass, compiledPass))
            {
                if (compiledPass.AnyNeedsFrameRefresh)
                {
                    EnsureMaterialFrameValues(material, width, height, near, far, frameId, sceneLighting);
                }

                BindCompiledStageResources(material, compiledPass, compiledPass.Vertex, ShaderPreviewProgramKind.Vertex,
                    compiledPass.Gpu.UnusedVertexParameter, view, projection, eye, width, time, frameId);
                BindCompiledStageResources(material, compiledPass, compiledPass.Fragment, ShaderPreviewProgramKind.Pixel,
                    unusedVertexParameter: null, view, projection, eye, width, time, frameId);
                bindState.LastMaterialPass = compiledPass;
            }

            bool rebindPerDrawCbSlot = _device.BackendKind != ShaderPreviewBackendKind.Direct3D11;
            if (compiledPass.Vertex.PerDrawBuffers.Length > 0)
            {
                UpdateStagePerDrawBuffers(compiledPass.Vertex, ShaderPreviewProgramKind.Vertex, ref matrixCache, view, projection, rebindPerDrawCbSlot);
            }
            if (compiledPass.Fragment.PerDrawBuffers.Length > 0)
            {
                UpdateStagePerDrawBuffers(compiledPass.Fragment, ShaderPreviewProgramKind.Pixel, ref matrixCache, view, projection, rebindPerDrawCbSlot);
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
            long frameId)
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
                            material.Scene,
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
                        _device.UpdateBuffer<byte>(cb.GpuBuffer, cb.ScratchData!);
                        cb.LastUpdatedFrameId = frameId;
                    }
                }
                else if (cb.Frequency == BufferUpdateFrequency.PerDraw && cb.NeedsFrameRefresh && cb.LastUpdatedFrameId != frameId)
                {
                    ShaderPreviewService.BindConstantsInto(
                        cb.BaseData!,
                        material.Scene,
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
                    cb.LastUpdatedFrameId = frameId;
                }

                _device.SetConstantBuffer(kind, cb.Slot, cb.GpuBuffer);
            }

            var structured = stage.StructuredBuffers;
            for (int i = 0; i < structured.Length; i++)
            {
                var sb = structured[i];
                _device.SetStructuredBuffer(kind, sb.Slot, sb.Buffer);
            }

            var textures = stage.Textures;
            for (int i = 0; i < textures.Length; i++)
            {
                var tex = textures[i];
                var gpu = tex.IsCameraTexture
                    ? (tex.IsCameraDepth ? _depthCopy : _opaqueCopy)
                    : tex.StaticTexture;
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

        private void UpdateStagePerDrawBuffers(
            CompiledStage stage,
            ShaderPreviewProgramKind kind,
            ref DrawMatrixCache cache,
            NumericsMatrix4x4 view,
            NumericsMatrix4x4 projection,
            bool rebindSlot)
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
                        NumericsMatrix4x4 matrix = ResolvePerDrawMatrix(slot.Kind, ref cache, view, projection);
                        if (slot.Rows == 4 && slot.Columns == 4)
                        {
                            MemoryMarshal.Write(dest[slot.Offset..], in matrix);
                        }
                        else
                        {
                            var matrixBytes = MemoryMarshal.AsBytes(MemoryMarshal.CreateReadOnlySpan(in matrix, 1));
                            int rowBytes = slot.Columns * sizeof(float);
                            for (int r = 0; r < slot.Rows; r++)
                            {
                                matrixBytes.Slice(r * 16, rowBytes).CopyTo(dest.Slice(slot.Offset + r * 16, rowBytes));
                            }
                        }
                    }
                }

                if (cb.PerDrawVectors is { Length: > 0 } vectorSlots)
                {
                    for (int s = 0; s < vectorSlots.Length; s++)
                    {
                        var slot = vectorSlots[s];
                        var vec = slot.Kind switch
                        {
                            PerDrawVectorKind.WorldTransformParams => new NumericsVector4(0f, 0f, 0f, cache.IsMirrored ? -1f : 1f),
                            _ => NumericsVector4.Zero
                        };
                        int byteLength = slot.Columns * sizeof(float);
                        var vecBytes = MemoryMarshal.AsBytes(MemoryMarshal.CreateReadOnlySpan(in vec, 1));
                        vecBytes[..byteLength].CopyTo(dest.Slice(slot.Offset, byteLength));
                    }
                }

                _device.UpdateBuffer<byte>(cb.GpuBuffer, dest);
                if (rebindSlot)
                {
                    _device.SetConstantBuffer(kind, cb.Slot, cb.GpuBuffer);
                }
            }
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
            List<GpuBufferHandle> ownedConstantBuffers)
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

                    if (TryClassifyPerDrawMatrix(param, alignedSize, allowSoft, out var matrixKind))
                    {
                        matrixSlots ??= [];
                        matrixSlots.Add(new PerDrawMatrixSlot(param.Offset, (byte)param.Rows, (byte)param.Columns, matrixKind));
                        needsInverseWorld |= matrixKind == PerDrawMatrixKind.WorldToObject;
                        needsModelView |= matrixKind is PerDrawMatrixKind.ModelView or PerDrawMatrixKind.ModelViewProjection or PerDrawMatrixKind.InverseTransposeModelView;
                        needsItmv |= matrixKind == PerDrawMatrixKind.InverseTransposeModelView;
                    }
                    else if (TryClassifyPerDrawVector(param, alignedSize, out var vectorKind))
                    {
                        vectorSlots ??= [];
                        vectorSlots.Add(new PerDrawVectorSlot(param.Offset, (byte)param.Columns, vectorKind));
                    }
                    else if (IsFrameDependentParameter(param, scene, draw))
                    {
                        needsFrameRefresh = true;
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
                        IsCameraTexture: true,
                        IsCameraDepth: ShaderPreviewService.IsCameraDepthInput(name),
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

                    compiledTextures[i] = new CompiledTextureBinding(
                        binding.Slot,
                        binding.SamplerSlot,
                        IsCameraTexture: false,
                        IsCameraDepth: false,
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
                    sampler = _device.CreateSampler(new PreviewSamplerDesc(binding.Filter, binding.Wrap, Comparison: binding.IsComparison));
                    _inlineSamplers.Add(settings, sampler);
                }
                compiledSamplers[i] = new CompiledSamplerBinding(binding.Slot, sampler);
            }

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

                structuredList.Add(new CompiledStructuredBinding(binding.Slot, sbHandle));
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
                anyNeedsItmv);
        }

        private static bool TryClassifyPerDrawMatrix(
            ShaderPreviewParameter param,
            int alignedBufferSize,
            bool allowSoft,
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
                default:
                    return false;
            }
        }

        private static bool TryClassifyPerDrawVector(
            ShaderPreviewParameter param,
            int alignedBufferSize,
            out PerDrawVectorKind kind)
        {
            kind = default;
            if (param.IsMatrix || param.ArraySize != 1 || param.Type is not (0 or 3) || param.Rows != 1 || param.Columns is < 1 or > 4)
            {
                return false;
            }

            int byteLength = param.Columns * sizeof(float);
            if (param.Offset < 0 || param.Offset > alignedBufferSize - byteLength)
            {
                return false;
            }

            if (param.Name == "unity_WorldTransformParams")
            {
                kind = PerDrawVectorKind.WorldTransformParams;
                return true;
            }

            return false;
        }

        private static bool IsFrameDependentParameter(ShaderPreviewParameter param, ShaderPreviewScene scene, ShaderPreviewDraw draw)
        {
            string name = param.Name;
            if (param.IsMatrix)
            {
                return name is not (
                    "unity_ProbeVolumeWorldToObject"
                    or "_MainLightWorldToLight"
                    or "_MainLightCookieMatrix"
                    or "_MainLightWorldToShadow"
                    or "_AdditionalLightsWorldToShadow"
                    or "_AdditionalLightsWorldToLight"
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

            if (name.StartsWith("unity_LightPosition", StringComparison.Ordinal))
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

                // D3D11_SB_OPCODE_DCL_RESOURCE_STRUCTURED = 162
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

        private GpuGraphicsPipelineHandle GetOrCreateGraphicsPipeline(
            ShaderPreviewStage vertex,
            ShaderPreviewStage? fragment,
            ShaderPreviewState state,
            PreviewVertexAttribute[] attributes,
            bool depthOnly,
            bool frontCounterClockwise = true)
        {
            var reversedState = AdaptStateForReversedZ(state);
            var key = new PipelineCacheKey(
                reversedState,
                BytecodeDigest.Compute(vertex.Bytecode),
                depthOnly ? default : BytecodeDigest.Compute(fragment?.Bytecode),
                depthOnly,
                frontCounterClockwise);
            if (_pipelines.TryGetValue(key, out var cached))
            {
                return cached;
            }

            var pipeline = _device.CreateGraphicsPipeline(new PreviewGraphicsPipelineDesc(
                Vertex: vertex,
                Fragment: depthOnly ? null : fragment,
                State: reversedState,
                VertexAttributes: attributes,
                VertexStride: ShaderPreviewRenderer.VertexStride,
                DepthOnly: depthOnly,
                FrontCounterClockwise: frontCounterClockwise));
            _pipelines.Add(key, pipeline);
            return pipeline;
        }

        private void EnsureTargets(int width, int height)
        {
            if (width == _targetWidth && height == _targetHeight && _linearTargets == _linearMaterials && _target.IsValid)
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
            _linearTargets = _linearMaterials;

            bool isD3D11 = _device.BackendKind == ShaderPreviewBackendKind.Direct3D11;
            bool useHdrTarget = _linearTargets && isD3D11;
            var colorFormat = useHdrTarget ? PreviewTextureFormat.Rgba16Float : PreviewTextureFormat.Rgba8Unorm;
            bool colorSrgb = _linearTargets && !useHdrTarget;

            _target = TrackTexture(_device.CreateTexture(new PreviewTextureDesc(
                Width: width,
                Height: height,
                Format: colorFormat,
                Usage: PreviewTextureUsage.RenderTarget | PreviewTextureUsage.CopySource,
                Srgb: colorSrgb)));
            _depthTexture = TrackTexture(_device.CreateTexture(new PreviewTextureDesc(
                Width: width,
                Height: height,
                Format: PreviewTextureFormat.Depth32Float,
                Usage: PreviewTextureUsage.DepthStencil | PreviewTextureUsage.CopySource,
                IncludeStencil: isD3D11)));
            _transparentDepthTexture = TrackTexture(_device.CreateTexture(new PreviewTextureDesc(
                Width: width,
                Height: height,
                Format: PreviewTextureFormat.Depth32Float,
                Usage: PreviewTextureUsage.DepthStencil | PreviewTextureUsage.CopySource)));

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

            // Calibrate sky-horizon-ground backdrop radiance to match scene/studio lighting cohesively.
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
                // dcl_constantbuffer cb0[5], immediateIndexed
                (4u << 24) | 89u, (2u << 20) | (8u << 12), 0u, 5u,
                // dcl_input_ps linear v1.xy
                (3u << 24) | (2u << 11) | 98u, EncodeDst(1, 0x3), 1u,
                // dcl_output o0.xyzw
                (3u << 24) | 101u, EncodeDst(2, 0xF), 0u,
                // dcl_temps 4
                (2u << 24) | 104u, 4u,
                // mul r0.xy, v1.xyxx, cb0[0].xyxx
                (8u << 24) | 56u, EncodeDst(0, 0x3), 0u, EncodeSrc(1, 0x04), 1u, EncodeCbSrc(0x04), 0u, 0u,
                // mov r0.z, l(-1.0)
                (5u << 24) | 54u, EncodeDst(0, 0x4), 0u, (1u << 0) | (4u << 12), negOneF,
                // dp3 r1.x, r0.xyzx, r0.xyzx
                (7u << 24) | 16u, EncodeDst(0, 0x1), 1u, EncodeSrc(0, 0x24), 0u, EncodeSrc(0, 0x24), 0u,
                // rsq r1.x, r1.xxxx
                (5u << 24) | 68u, EncodeDst(0, 0x1), 1u, EncodeSrc(0, 0x00), 1u,
                // dp3 r1.y, r0.xyzx, cb0[1].xyzx
                (8u << 24) | 16u, EncodeDst(0, 0x2), 1u, EncodeSrc(0, 0x24), 0u, EncodeCbSrc(0x24), 0u, 1u,
                // mul r1.y, r1.yyyy, r1.xxxx
                (7u << 24) | 56u, EncodeDst(0, 0x2), 1u, EncodeSrc(0, 0x55), 1u, EncodeSrc(0, 0x00), 1u,
                // mul_sat r1.z, r1.yyyy, l(1.6)
                (7u << 24) | satBit | 56u, EncodeDst(0, 0x4), 1u, EncodeSrc(0, 0x55), 1u, (1u << 0) | (4u << 12), skyScaleF,
                // mul_sat r1.w, r1.yyyy, l(-2.2)
                (7u << 24) | satBit | 56u, EncodeDst(0, 0x8), 1u, EncodeSrc(0, 0x55), 1u, (1u << 0) | (4u << 12), gndScaleF,
                // mad r2.xyz, r1.zzzz, cb0[3].xyzx, cb0[2].xyzx
                (11u << 24) | 50u, EncodeDst(0, 0x7), 2u, EncodeSrc(0, 0xAA), 1u, EncodeCbSrc(0x24), 0u, 3u, EncodeCbSrc(0x24), 0u, 2u,
                // mad r3.xyz, r1.wwww, cb0[4].xyzx, cb0[2].xyzx
                (11u << 24) | 50u, EncodeDst(0, 0x7), 3u, EncodeSrc(0, 0xFF), 1u, EncodeCbSrc(0x24), 0u, 4u, EncodeCbSrc(0x24), 0u, 2u,
                // ge r0.x, r1.yyyy, l(0.0)
                (7u << 24) | 29u, EncodeDst(0, 0x1), 0u, EncodeSrc(0, 0x55), 1u, (1u << 0) | (4u << 12), zeroF,
                // movc o0.xyz, r0.xxxx, r2.xyzx, r3.xyzx
                (9u << 24) | 55u, EncodeDst(2, 0x7), 0u, EncodeSrc(0, 0x00), 0u, EncodeSrc(0, 0x24), 2u, EncodeSrc(0, 0x24), 3u,
                // mov o0.w, l(1.0)
                (5u << 24) | 54u, EncodeDst(2, 0x8), 0u, (1u << 0) | (4u << 12), oneF,
                // ret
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
                _warnedPassErrors.Clear();
                _hdrReadbackScratch = null;
                _skyInitialized = false;
                _device.Dispose();
            }
        }
    }
}

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using NumericsMatrix = System.Numerics.Matrix4x4;
using NumericsVector3 = System.Numerics.Vector3;
using NumericsVector4 = System.Numerics.Vector4;

namespace AssetStudio.Avalonia.Services.Pipelines;

internal static class HdrpDeferredLighting
{
    internal const string PassName = "HDRP Deferred Lighting";
    internal const int ConstantVectorCount = 9;
    internal const int SceneConstantVectorCount = 14;
    internal static readonly Lazy<ShaderPreviewStage> SceneFragment = new(() =>
        SceneRendererBuiltinShaders.CreateStage(ReadBytecode("HdrpDeferredSceneLighting.dxbc")));
    private static readonly Lazy<ShaderPreviewStage> Pixel = new(() => LoadFragment(false));
    private static readonly Lazy<ShaderPreviewStage> LayeredPixel = new(() => LoadFragment(true));
    private static readonly Lazy<ShaderPreviewTexture> Fgd = new(BuildPreintegratedFgd);
    internal static ShaderPreviewStage Fragment(bool lightLayers) => lightLayers ? LayeredPixel.Value : Pixel.Value;
    internal static ShaderPreviewTexture PreintegratedFgd => Fgd.Value;

    internal static NumericsMatrix RelativeView(NumericsMatrix view)
    {
        view.Translation = NumericsVector3.Zero;
        return view;
    }

    internal static NumericsVector4 ViewForward(NumericsMatrix view, NumericsMatrix projection) =>
        new(view.M13, view.M23, view.M33, PipelineUniformContext.IsOrthographic(projection) ? 1 : 0);

    internal static void WriteCamera(Span<NumericsVector4> cb, NumericsMatrix view, NumericsMatrix projection, int width, int height)
    {
        if (!NumericsMatrix.Invert(RelativeView(view) * projection, out var inverse))
            throw new InvalidDataException("The HDRP camera has a singular view-projection matrix.");
        cb[2] = new(width, height, 1f / width, 1f / height);
        MemoryMarshal.Write(MemoryMarshal.AsBytes(cb[3..7]), in inverse);
        cb[7] = ViewForward(view, projection);
    }

    private static byte[] ReadBytecode(string resource)
    {
        using var stream = typeof(HdrpDeferredLighting).Assembly.GetManifestResourceStream(resource)
            ?? throw new InvalidDataException("The HDRP deferred lighting shader is missing.");
        byte[] bytes = new byte[checked((int)stream.Length)];
        stream.ReadExactly(bytes);
        return bytes;
    }

    private static ShaderPreviewStage LoadFragment(bool lightLayers)
    {
        byte[] bytes = ReadBytecode(lightLayers ? "HdrpDeferredLightingLayers.dxbc" : "HdrpDeferredLighting.dxbc");
        ShaderPreviewParameter[] parameters =
        [
            new("_WorldSpaceLightPos0", 0, 1, 4, false, 1, 0), new("_LightColor0", 0, 1, 4, false, 1, 16),
            new("_ScreenSize", 0, 1, 4, false, 1, 32), new("_InvViewProjMatrix", 0, 4, 4, true, 1, 48),
            new("_ViewForward", 0, 1, 4, false, 1, 112)
        ];
        ShaderPreviewTextureBinding[] inputs = new ShaderPreviewTextureBinding[lightLayers ? 5 : 4];
        for (int i = 0; i < 4; i++)
            inputs[i] = new($"_GBufferTexture{i}", i, -1, ShaderPreviewTextureDimension.Texture2D);
        if (lightLayers)
        {
            inputs[4] = new("_LightLayersTexture", 4, -1, ShaderPreviewTextureDimension.Texture2D);
            parameters = [.. parameters, new("_DirectionalLightLayerMask", 1, 1, 1, false, 1, 128)];
        }
        return new(bytes, [new("DeferredLighting", 0, ConstantVectorCount * 16, parameters)], inputs);
    }

    internal static IReadOnlyList<ShaderPreviewOperation> AddResolve(IReadOnlyList<ShaderPreviewOperation> operations,
        ShaderPreviewLight light, int size)
    {
        if (operations is not [ShaderPreviewDraw draw] || !draw.Pass.LightMode.Equals("GBuffer", StringComparison.OrdinalIgnoreCase))
            return operations;

        var inputs = new Dictionary<string, ShaderPreviewRenderTarget>(StringComparer.Ordinal);
        var fragment = Fragment(draw.Pass.Keywords.Contains("LIGHT_LAYERS"));
        var targets = new ShaderPreviewRenderTarget[fragment.Textures.Length];
        for (int i = 0; i < targets.Length; i++)
        {
            var binding = fragment.Textures[i];
            targets[i] = new(binding.Name, size)
            {
                Format = i is 2 or 3 ? PreviewTextureFormat.Rgba16Float : PreviewTextureFormat.Rgba8Unorm,
                ClearColor = i == 2 ? new NumericsVector4(-2f) : NumericsVector4.Zero
            };
            inputs.Add(binding.Name, targets[i]);
        }
        var state = new ShaderPreviewState { Cull = ShaderPreviewCull.Off, ZTest = ShaderPreviewDepth.Always, ZWrite = false };
        var resolve = new LegacyShaderPreviewPass(draw.Pass.ShaderName, PassName, "Always", [], state,
            SceneRendererBuiltinShaders.CreateStage(SceneRendererBuiltinShaders.FullscreenVs), fragment);
        return
        [
            draw with { Output = targets[0], AdditionalOutputs = targets[1..], UseSceneDepthForOutput = true },
            new ShaderPreviewDraw(resolve, light) { Geometry = ShaderPreviewGeometry.ScreenQuad, ProceduralVertexCount = 3, Inputs = inputs }
        ];
    }

    // HDRP indexes its GGX/Disney integral by sqrt(NdotV) and perceptual roughness.
    // Compute the immutable 64x64 table once on the shader preparation worker.
    private static ShaderPreviewTexture BuildPreintegratedFgd()
    {
        const int size = 64, samples = 256;
        var pixels = new Half[size * size * 4];
        var hemisphere = new NumericsVector3[samples];
        var directions = new System.Numerics.Vector2[samples];
        for (int i = 0; i < samples; i++)
        {
            float u = (float)i / samples;
            float v = 0;
            for (int bits = i, bit = 1; bits != 0; bits >>= 1, bit++)
                v += (bits & 1) * MathF.ScaleB(1f, -bit);
            var (sin, cos) = MathF.SinCos(MathF.Tau * v);
            directions[i] = new(cos, sin);
            hemisphere[i] = new(MathF.Sqrt(u) * cos, MathF.Sqrt(u) * sin, MathF.Sqrt(1 - u));
        }
        var halfVectors = new NumericsVector3[samples];
        for (int y = 0; y < size; y++)
        {
            float perceptual = (float)y / (size - 1);
            float alpha = perceptual * perceptual, a2 = alpha * alpha;
            for (int i = 0; i < samples; i++)
            {
                float u = (float)i / samples;
                float hz = MathF.Sqrt((1 - u) / (1 + (a2 - 1) * u));
                float radius = MathF.Sqrt(MathF.Max(0, 1 - hz * hz));
                halfVectors[i] = new(directions[i] * radius, hz);
            }
            for (int x = 0; x < size; x++)
            {
                float nv = MathF.Max(1e-5f, MathF.Pow((float)x / (size - 1), 2));
                var view = new NumericsVector3(MathF.Sqrt(1 - nv * nv), 0, nv);
                var sum = NumericsVector3.Zero;
                for (int i = 0; i < samples; i++)
                {
                    var h = halfVectors[i];
                    float vh = MathF.Max(0, NumericsVector3.Dot(view, h)), nl = 2 * vh * h.Z - nv;
                    if (nl > 0)
                    {
                        float smith = nl * MathF.Sqrt(nv * nv * (1 - a2) + a2) + nv * MathF.Sqrt(nl * nl * (1 - a2) + a2);
                        float weight = 2 * nl * vh / (h.Z * smith);
                        sum.X += weight * Pow5(1 - vh);
                        sum.Y += weight;
                    }
                    var l = hemisphere[i];
                    float fd90MinusOne = -0.5f + perceptual * (1 + NumericsVector3.Dot(l, view));
                    sum.Z += (1 + fd90MinusOne * Pow5(1 - l.Z)) * (1 + fd90MinusOne * Pow5(1 - nv)) / 1.03571f;
                }
                int o = (y * size + x) * 4;
                pixels[o] = (Half)(sum.X / samples);
                pixels[o + 1] = (Half)(sum.Y / samples);
                pixels[o + 2] = (Half)(sum.Z / samples - 0.5f);
                pixels[o + 3] = (Half)1;
            }
        }
        return new(size, size, 1, PreviewTextureFormat.Rgba16Float, 8, false,
            MemoryMarshal.AsBytes(pixels.AsSpan()).ToArray(), 1, 1, 1, 0);
    }

    private static float Pow5(float value) => value * value * value * value * value;
}

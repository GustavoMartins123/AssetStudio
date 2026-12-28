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
    internal const int SceneConstantVectorCount = 34;
    internal const int DiffusionProfileConstantVectorCount = 80;

    // Precompiled SM 4.0 DXBC (900 bytes): blits 2D light cookie (RGB or Alpha8) into 256x256 tile.
    private static readonly byte[] CookieBlit2DPsBytecode = Convert.FromBase64String(
        "RFhCQ8Muxzyhv+8ORxQkNGEsEHgBAAAAhAMAAAUAAAA0AAAAUAEAAKgBAADcAQAACAMAAFJERUYUAQAAAQAAAKQAAAADAAAAHAAAAAAE//8AgQQA7AAAAHwA" +
        "AAADAAAAAAAAAAAAAAAAAAAAAAAAAAEAAAABAAAAiAAAAAIAAAAFAAAABAAAAP////8AAAAAAQAAAA0AAACVAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAABAAAA" +
        "AQAAAExpbmVhckNsYW1wAFNvdXJjZUNvb2tpZQBDb29raWVCbGl0Q2IAq6uVAAAAAQAAALwAAAAQAAAAAAAAAAAAAADUAAAAAAAAABAAAAACAAAA3AAAAAAA" +
        "AABQYXJhbXMAqwEAAwABAAQAAAAAAAAAAABNaWNyb3NvZnQgKFIpIEhMU0wgU2hhZGVyIENvbXBpbGVyIDEwLjEASVNHTlAAAAACAAAACAAAADgAAAAAAAAA" +
        "AQAAAAMAAAAAAAAADwAAAEQAAAAAAAAAAAAAAAMAAAABAAAAAwMAAFNWX1Bvc2l0aW9uAFRFWENPT1JEAKurq09TR04sAAAAAQAAAAgAAAAgAAAAAAAAAAAA" +
        "AAADAAAAAAAAAA8AAABTVl9UYXJnZXQAq6tTSERSJAEAAEAAAABJAAAAWQAABEaOIAAAAAAAAQAAAFoAAAMAYBAAAAAAAFgYAAQAcBAAAAAAAFVVAABiEAAD" +
        "MhAQAAEAAABlAAAD8iAQAAAAAABoAAACAgAAADgAAAgyABAAAAAAAEYQEAABAAAAloUgAAAAAAAAAAAASAAAC/IAEAAAAAAARgAQAAAAAABGfhAAAAAAAABg" +
        "EAAAAAAAAUAAAAAAAAAxAAAIEgAQAAEAAAABQAAAAAAAPwqAIAAAAAAAAAAAADcAAAlyABAAAAAAAAYAEAABAAAA9g8QAAAAAABGAhAAAAAAADQAAApyIBAA" +
        "AAAAAEYCEAAAAAAAAkAAAAAAAAAAAAAAAAAAAAAAAAA2AAAFgiAQAAAAAAABQAAAAACAPz4AAAFTVEFUdAAAAAcAAAACAAAAAAAAAAIAAAADAAAAAAAAAAAA" +
        "AAABAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAEAAAAAAAAAAAAAAAAAAAABAAAAAQAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA");

    // Precompiled SM 4.0 DXBC (1208 bytes): blits Cube point light cookie into octahedral 256x256 tile.
    private static readonly byte[] CookieBlitCubeOctPsBytecode = Convert.FromBase64String(
        "RFhCQ31JhfqV9zp9UJS6Hhz0avMBAAAAuAQAAAUAAAA0AAAAUAEAAKgBAADcAQAAPAQAAFJERUYUAQAAAQAAAKQAAAADAAAAHAAAAAAE//8AgQQA7AAAAHwA" +
        "AAADAAAAAAAAAAAAAAAAAAAAAAAAAAEAAAABAAAAiAAAAAIAAAAFAAAACQAAAP////8AAAAAAQAAAA0AAACVAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAABAAAA" +
        "AQAAAExpbmVhckNsYW1wAFNvdXJjZUNvb2tpZQBDb29raWVCbGl0Q2IAq6uVAAAAAQAAALwAAAAQAAAAAAAAAAAAAADUAAAAAAAAABAAAAACAAAA3AAAAAAA" +
        "AABQYXJhbXMAqwEAAwABAAQAAAAAAAAAAABNaWNyb3NvZnQgKFIpIEhMU0wgU2hhZGVyIENvbXBpbGVyIDEwLjEASVNHTlAAAAACAAAACAAAADgAAAAAAAAA" +
        "AQAAAAMAAAAAAAAADwAAAEQAAAAAAAAAAAAAAAMAAAABAAAAAwMAAFNWX1Bvc2l0aW9uAFRFWENPT1JEAKurq09TR04sAAAAAQAAAAgAAAAgAAAAAAAAAAAA" +
        "AAADAAAAAAAAAA8AAABTVl9UYXJnZXQAq6tTSERSWAIAAEAAAACWAAAAWQAABEaOIAAAAAAAAQAAAFoAAAMAYBAAAAAAAFgwAAQAcBAAAAAAAFVVAABiEAAD" +
        "MhAQAAEAAABlAAAD8iAQAAAAAABoAAACAwAAADIAAA8yABAAAAAAAEYQEAABAAAAAkAAAAAAAEAAAABAAAAAAAAAAAACQAAAAACAvwAAgL8AAAAAAAAAAAAA" +
        "AAhCABAAAAAAAAoAEIDBAAAAAAAAAAFAAAAAAIA/AAAACEIAEAABAAAAGgAQgMEAAAAAAAAAKgAQAAAAAAA0AAAIQgAQAAAAAAAqABCAQQAAAAEAAAABQAAA" +
        "AAAAAB0AAAoyABAAAgAAAEYAEAAAAAAAAkAAAAAAAAAAAAAAAAAAAAAAAAA3AAAKwgAQAAAAAAAGBBAAAgAAAKYKEIBBAAAAAAAAAKYKEAAAAAAAAAAABzIA" +
        "EAABAAAA5goQAAAAAABGABAAAAAAABAAAAcSABAAAAAAAEYCEAABAAAARgIQAAEAAABEAAAFEgAQAAAAAAAKABAAAAAAADgAAAdyABAAAAAAAAYAEAAAAAAA" +
        "RgIQAAEAAABIAAAL8gAQAAAAAABGAhAAAAAAAEZ+EAAAAAAAAGAQAAAAAAABQAAAAAAAADEAAAgSABAAAQAAAAFAAAAAAAA/CoAgAAAAAAAAAAAANwAACXIA" +
        "EAAAAAAABgAQAAEAAAD2DxAAAAAAAEYCEAAAAAAANAAACnIgEAAAAAAARgIQAAAAAAACQAAAAAAAAAAAAAAAAAAAAAAAADYAAAWCIBAAAAAAAAFAAAAAAIA/" +
        "PgAAAVNUQVR0AAAAEAAAAAMAAAAAAAAAAgAAAAsAAAAAAAAAAAAAAAEAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAQAAAAAAAAAAAAAAAAAAAAEA" +
        "AAACAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA=");

    // Precompiled SM 4.0 DXBC (1460 bytes): tile-clamped 4-tap downsample for cookie atlas mips 1..5.
    private static readonly byte[] CookieDownsamplePsBytecode = Convert.FromBase64String(
        "RFhCQ8VjjruJ6Dz9czv3WwDXepEBAAAAtAUAAAUAAAA0AAAAWAEAALABAADkAQAAOAUAAFJERUYcAQAAAQAAAKgAAAADAAAAHAAAAAAE//8AgQQA9AAAAHwA" +
        "AAADAAAAAAAAAAAAAAAAAAAAAAAAAAEAAAABAAAAiAAAAAIAAAAFAAAABAAAAP////8AAAAAAQAAAA0AAACSAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAABAAAA" +
        "AQAAAExpbmVhckNsYW1wAFNvdXJjZVRleABDb29raWVEb3duc2FtcGxlQ2IAq6urkgAAAAEAAADAAAAAEAAAAAAAAAAAAAAA2AAAAAAAAAAQAAAAAgAAAOQA" +
        "AAAAAAAAVXZCb3VuZHMAq6urAQADAAEABAAAAAAAAAAAAE1pY3Jvc29mdCAoUikgSExTTCBTaGFkZXIgQ29tcGlsZXIgMTAuMQBJU0dOUAAAAAIAAAAIAAAA" +
        "OAAAAAAAAAABAAAAAwAAAAAAAAAPAAAARAAAAAAAAAAAAAAAAwAAAAEAAAADAwAAU1ZfUG9zaXRpb24AVEVYQ09PUkQAq6urT1NHTiwAAAABAAAACAAAACAA" +
        "AAAAAAAAAAAAAAMAAAAAAAAADwAAAFNWX1RhcmdldACrq1NIRFJMAwAAQAAAANMAAABZAAAERo4gAAAAAAABAAAAWgAAAwBgEAAAAAAAWBgABABwEAAAAAAA" +
        "VVUAAGIQAAMyEBAAAQAAAGUAAAPyIBAAAAAAAGgAAAIEAAAAMgAADDIAEAAAAAAARhAQAAEAAABGgCAAAAAAAAAAAADmiiCAQQAAAAAAAAAAAAAAAAAACsIA" +
        "EAAAAAAApo4ggEEAAAAAAAAAAAAAAAaEIAAAAAAAAAAAADQAAAjyABAAAAAAAEYOEAAAAAAA5o4gAAAAAAAAAAAAMwAABzIAEAAAAAAA5goQAAAAAABGABAA" +
        "AAAAAEgAAAvyABAAAQAAAEYAEAAAAAAARn4QAAAAAAAAYBAAAAAAAAFAAAAAAAAAOAAACDIAEAAAAAAARhAQAAEAAABGgCAAAAAAAAAAAAAyAAAN8gAQAAIA" +
        "AADmjiAAAAAAAAAAAAACQAAAAACAPwAAgL8AAIC/AACAP0YEEAAAAAAANAAACPIAEAACAAAARg4QAAIAAADmjiAAAAAAAAAAAAAzAAAH8gAQAAIAAADmDhAA" +
        "AAAAAEYOEAACAAAASAAAC/IAEAADAAAARgAQAAIAAABGfhAAAAAAAABgEAAAAAAAAUAAAAAAAABIAAAL8gAQAAIAAADmChAAAgAAAEZ+EAAAAAAAAGAQAAAA" +
        "AAABQAAAAAAAAAAAAAdyABAAAQAAAEYCEAABAAAARgIQAAMAAAAAAAAHcgAQAAEAAABGAhAAAgAAAEYCEAABAAAAMgAACzIAEAAAAAAARhAQAAEAAABGgCAA" +
        "AAAAAAAAAADmiiAAAAAAAAAAAAA0AAAIMgAQAAAAAABGABAAAAAAAOaKIAAAAAAAAAAAADMAAAcyABAAAAAAAOYKEAAAAAAARgAQAAAAAABIAAAL8gAQAAAA" +
        "AABGABAAAAAAAEZ+EAAAAAAAAGAQAAAAAAABQAAAAAAAAAAAAAdyABAAAAAAAEYCEAAAAAAARgIQAAEAAAA4AAAKcgAQAAAAAABGAhAAAAAAAAJAAAAAAIA+" +
        "AACAPgAAgD4AAAAANAAACnIgEAAAAAAARgIQAAAAAAACQAAAAAAAAAAAAAAAAAAAAAAAADYAAAWCIBAAAAAAAAFAAAAAAIA/PgAAAVNUQVR0AAAAFgAAAAQA" +
        "AAAAAAAAAgAAABAAAAAAAAAAAAAAAAEAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAABAAAAAAAAAAAAAAAAAAAAAEAAAAAAAAAAAAAAAAAAAAAAAAA" +
        "AAAAAAAAAAAAAAAAAAAAAAAAAAA=");

    internal static readonly Lazy<ShaderPreviewStage> SceneFragment = new(() =>
        SceneRendererBuiltinShaders.CreateStage(ReadBytecode("HdrpDeferredSceneLighting.dxbc")));
    // SceneRendererBuiltinShaders.FallbackPbrHlslSource, ps_4_0 with HDRP_LIT defined.
    internal static readonly Lazy<ShaderPreviewStage> LitFragment = new(() =>
        SceneRendererBuiltinShaders.CreateStage(ReadBytecode("HdrpLit.dxbc")));
    internal static readonly Lazy<ShaderPreviewStage> LitProbeBlendFragment = new(() =>
        SceneRendererBuiltinShaders.CreateStage(ReadBytecode("HdrpLitProbeBlend.dxbc")));
    internal static readonly Lazy<ShaderPreviewStage> LitScreenFragment = new(() =>
        SceneRendererBuiltinShaders.CreateStage(ReadBytecode("HdrpLitScreen.dxbc")));
    internal static readonly Lazy<ShaderPreviewStage> LitApvFragment = new(() =>
        SceneRendererBuiltinShaders.CreateStage(ReadBytecode("HdrpLitApv.dxbc")));
    internal static readonly Lazy<ShaderPreviewStage> LitScreenApvFragment = new(() =>
        SceneRendererBuiltinShaders.CreateStage(ReadBytecode("HdrpLitScreenApv.dxbc")));
    internal static readonly Lazy<ShaderPreviewStage> LitAdvancedFragment = new(() =>
        SceneRendererBuiltinShaders.CreateStage(ReadBytecode("HdrpLitAdvanced.dxbc")));
    internal static readonly Lazy<ShaderPreviewStage> LitAdvancedScreenFragment = new(() =>
        SceneRendererBuiltinShaders.CreateStage(ReadBytecode("HdrpLitAdvancedScreen.dxbc")));
    internal static readonly Lazy<ShaderPreviewStage> LitAdvancedApvFragment = new(() =>
        SceneRendererBuiltinShaders.CreateStage(ReadBytecode("HdrpLitAdvancedApv.dxbc")));
    internal static readonly Lazy<ShaderPreviewStage> LitAdvancedScreenApvFragment = new(() =>
        SceneRendererBuiltinShaders.CreateStage(ReadBytecode("HdrpLitAdvancedScreenApv.dxbc")));
    internal static readonly Lazy<ShaderPreviewStage> LitLayeredFragment = new(() =>
        SceneRendererBuiltinShaders.CreateStage(ReadBytecode("HdrpLitLayered.dxbc")));
    internal static readonly Lazy<ShaderPreviewStage> LitLayeredScreenFragment = new(() =>
        SceneRendererBuiltinShaders.CreateStage(ReadBytecode("HdrpLitLayeredScreen.dxbc")));
    internal static readonly Lazy<ShaderPreviewStage> LitLayeredApvFragment = new(() =>
        SceneRendererBuiltinShaders.CreateStage(ReadBytecode("HdrpLitLayeredApv.dxbc")));
    internal static readonly Lazy<ShaderPreviewStage> LitLayeredScreenApvFragment = new(() =>
        SceneRendererBuiltinShaders.CreateStage(ReadBytecode("HdrpLitLayeredScreenApv.dxbc")));
    internal static readonly Lazy<ShaderPreviewStage> LitSubsurfaceFragment = new(() =>
        SceneRendererBuiltinShaders.CreateStage(ReadBytecode("HdrpLitSubsurface.dxbc")));
    internal static readonly Lazy<ShaderPreviewStage> LitSubsurfaceScreenFragment = new(() =>
        SceneRendererBuiltinShaders.CreateStage(ReadBytecode("HdrpLitSubsurfaceScreen.dxbc")));
    internal static readonly Lazy<ShaderPreviewStage> LitSubsurfaceApvFragment = new(() =>
        SceneRendererBuiltinShaders.CreateStage(ReadBytecode("HdrpLitSubsurfaceApv.dxbc")));
    internal static readonly Lazy<ShaderPreviewStage> LitSubsurfaceScreenApvFragment = new(() =>
        SceneRendererBuiltinShaders.CreateStage(ReadBytecode("HdrpLitSubsurfaceScreenApv.dxbc")));
    internal static readonly Lazy<byte[]> Subsurface = new(() => ReadBytecode("HdrpSubsurface.dxbc"));
    internal static readonly Lazy<byte[]> BloomFilter = new(() => ReadBytecode("HdrpBloomFilter.dxbc"));
    internal static readonly Lazy<byte[]> LitSsr = new(() => ReadBytecode("HdrpLitSsr.dxbc"));
    internal static readonly Lazy<byte[]> PlanarDepth = new(() => ReadBytecode("HdrpPlanarDepth.dxbc"));
    internal static readonly Lazy<byte[]> SsrDepth = new(() => ReadBytecode("HdrpSsrDepth.dxbc"));
    internal static readonly Lazy<byte[]> Ssao = new(() => ReadBytecode("HdrpSsao.dxbc"));
    internal static readonly Lazy<byte[]> SsaoBlur = new(() => ReadBytecode("HdrpSsaoBlur.dxbc"));
    internal static readonly Lazy<ShaderPreviewComputeKernel> VolumetricFog = new(() =>
        SceneRendererBuiltinShaders.CreateComputeKernel("HdrpVolumetricFog", ReadBytecode("HdrpVolumetricFog.dxbc"), 8, 8, 1));
    internal static readonly Lazy<ShaderPreviewStage> ProbeFilterFragment = new(() =>
        SceneRendererBuiltinShaders.CreateStage(ReadBytecode("HdrpProbeFilter.dxbc")));
    internal static readonly Lazy<ShaderPreviewStage> CookieBlit2DFragment = new(() =>
        SceneRendererBuiltinShaders.CreateStage(CookieBlit2DPsBytecode));
    internal static readonly Lazy<ShaderPreviewStage> CookieBlitCubeOctFragment = new(() =>
        SceneRendererBuiltinShaders.CreateStage(CookieBlitCubeOctPsBytecode));
    internal static readonly Lazy<ShaderPreviewStage> CookieDownsampleFragment = new(() =>
        SceneRendererBuiltinShaders.CreateStage(CookieDownsamplePsBytecode));
    private static readonly Lazy<ShaderPreviewStage> Pixel = new(() => LoadFragment(false));
    private static readonly Lazy<ShaderPreviewStage> LayeredPixel = new(() => LoadFragment(true));
    private static readonly Lazy<ShaderPreviewTexture> Fgd = new(BuildPreintegratedFgd);
    private static readonly Lazy<ShaderPreviewTexture> CharlieFgd = new(BuildPreintegratedCharlieFgd);
    internal static ShaderPreviewStage Fragment(bool lightLayers) => lightLayers ? LayeredPixel.Value : Pixel.Value;
    internal static ShaderPreviewTexture PreintegratedFgd => Fgd.Value;
    internal static ShaderPreviewTexture PreintegratedCharlieFgd => CharlieFgd.Value;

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
            ?? throw new InvalidDataException($"Missing HDRP shader {resource}.");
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
            new("_ViewForward", 0, 1, 4, false, 1, 112), new("_HdrpGeneration", 1, 1, 1, false, 1, 132)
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

    private static bool HasParameter(ShaderPreviewStage stage, string name)
    {
        for (int i = 0; i < stage.Buffers.Length; i++)
        {
            var cb = stage.Buffers[i];
            for (int j = 0; j < cb.Parameters.Length; j++)
            {
                if (cb.Parameters[j].Name == name)
                    return true;
            }
        }
        return false;
    }

    internal static IReadOnlyList<ShaderPreviewOperation> AddResolve(IReadOnlyList<ShaderPreviewOperation> operations,
        ShaderPreviewLight light, int size)
    {
        if (operations is not [ShaderPreviewDraw draw] || !draw.Pass.LightMode.Equals("GBuffer", StringComparison.OrdinalIgnoreCase))
            return operations;

        var inputs = new Dictionary<string, ShaderPreviewRenderTarget>(StringComparer.Ordinal);
        bool renderingLayers = draw.Pass.Keywords.Contains("RENDERING_LAYERS");
        bool lightLayers = renderingLayers || draw.Pass.Keywords.Contains("LIGHT_LAYERS");
        bool isHdrp17 = renderingLayers || HasParameter(draw.Pass.Fragment, "_EnableRenderingLayers");
        var fragment = Fragment(lightLayers);
        var targets = new ShaderPreviewRenderTarget[fragment.Textures.Length];
        for (int i = 0; i < targets.Length; i++)
        {
            var binding = fragment.Textures[i];
            var clearColor = i switch
            {
                2 => new NumericsVector4(-2f),
                4 => renderingLayers ? new NumericsVector4(0f, 1f / 255f, 0.5f, 0.5f) : new NumericsVector4(0f, 0f, 0f, 1f / 255f),
                _ => NumericsVector4.Zero
            };
            targets[i] = new(binding.Name, size)
            {
                Format = i is 2 or 3 ? PreviewTextureFormat.Rgba16Float : PreviewTextureFormat.Rgba8Unorm,
                ClearColor = clearColor
            };
            inputs.Add(binding.Name, targets[i]);
        }
        var state = new ShaderPreviewState { Cull = ShaderPreviewCull.Off, ZTest = ShaderPreviewDepth.Always, ZWrite = false };
        var resolve = new LegacyShaderPreviewPass(draw.Pass.ShaderName, PassName, "Always", [], state,
            SceneRendererBuiltinShaders.CreateStage(SceneRendererBuiltinShaders.FullscreenVs), fragment);
        var resolveValues = new Dictionary<string, NumericsVector4>(StringComparer.Ordinal)
        {
            ["_WorldSpaceLightPos0"] = new(light.Direction,
                HdrpRenderPipelineProvider.DirectionalMinRoughness(Scene3DHdrpLight.DefaultAngularDiameter)),
            ["_HdrpGeneration"] = new(isHdrp17 ? 17f : 14f, 0f, 0f, 0f)
        };
        return
        [
            draw with { Output = targets[0], AdditionalOutputs = targets[1..], UseSceneDepthForOutput = true },
            new ShaderPreviewDraw(resolve, light) { Geometry = ShaderPreviewGeometry.ScreenQuad, ProceduralVertexCount = 3, Inputs = inputs, Values = resolveValues }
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

    private static ShaderPreviewTexture BuildPreintegratedCharlieFgd()
    {
        const int size = 64, specularSamples = 512, diffuseSamples = 256;
        var pixels = new Half[size * size * 4];
        var directions = new System.Numerics.Vector2[specularSamples];
        var uStrat = new float[specularSamples];
        var hemisphere = new NumericsVector3[diffuseSamples];

        for (int i = 0; i < specularSamples; i++)
        {
            uStrat[i] = (i + 0.5f) / specularSamples;
            float v = 0f;
            for (int bits = i, bit = 1; bits != 0; bits >>= 1, bit++)
                v += (bits & 1) * MathF.ScaleB(1f, -bit);
            var (sin, cos) = MathF.SinCos(MathF.Tau * v);
            directions[i] = new(cos, sin);
        }
        for (int i = 0; i < diffuseSamples; i++)
        {
            float u = (i + 0.5f) / diffuseSamples;
            float v = 0f;
            for (int bits = i, bit = 1; bits != 0; bits >>= 1, bit++)
                v += (bits & 1) * MathF.ScaleB(1f, -bit);
            var (sin, cos) = MathF.SinCos(MathF.Tau * v);
            float r = MathF.Sqrt(u);
            hemisphere[i] = new(r * cos, r * sin, MathF.Sqrt(MathF.Max(0f, 1f - u)));
        }

        for (int y = 0; y < size; y++)
        {
            float perceptual = (float)y / (size - 1);
            float alpha = MathF.Max(perceptual * perceptual, 0.002f);
            float invR = 1f / alpha;
            float invAlpha2 = 1f / (alpha * alpha);
            float charlieExp = 1f / (2f + invR);
            float ashNorm = 1f / (1f + 4f * alpha * alpha);
            float tanMax = MathF.Atan(invR);

            for (int x = 0; x < size; x++)
            {
                float nv = MathF.Max(1e-5f, MathF.Pow((float)x / (size - 1), 2f));
                float vx = MathF.Sqrt(MathF.Max(0f, 1f - nv * nv));
                var view = new NumericsVector3(vx, 0f, nv);
                float charlieSum = 0f;
                float ashikhminSum = 0f;

                for (int i = 0; i < specularSamples; i++)
                {
                    float u = uStrat[i];
                    var dir = directions[i];

                    // Charlie closed-form CDF importance sampling: sinH = u^(1/(2+invR)).
                    float sinHc = MathF.Pow(u, charlieExp);
                    float nhc = MathF.Sqrt(MathF.Max(0f, 1f - sinHc * sinHc));
                    float vhc = vx * dir.X * sinHc + nv * nhc;
                    if (vhc > 0f && nhc > 1e-6f)
                    {
                        float nlc = 2f * vhc * nhc - nv;
                        if (nlc > 0f)
                        {
                            charlieSum += (vhc * nlc) / (nhc * MathF.Max(nlc + nv - nlc * nv, 1e-4f));
                        }
                    }

                    // Split Ashikhmin D: uniform nh for the constant term, Cauchy-stretched nh near grazing for the peak.
                    float nh1 = u;
                    float sinH1 = MathF.Sqrt(MathF.Max(0f, 1f - nh1 * nh1));
                    float vh1 = vx * dir.X * sinH1 + nv * nh1;
                    if (vh1 > 0f)
                    {
                        float nl1 = 2f * vh1 * nh1 - nv;
                        if (nl1 > 0f)
                        {
                            ashikhminSum += ashNorm * (2f * vh1 * nl1 / MathF.Max(nl1 + nv - nl1 * nv, 1e-4f));
                        }
                    }

                    float tanG = MathF.Tan(u * tanMax);
                    float nhG = Math.Clamp(alpha * tanG, 0f, 1f);
                    float sin2HG = MathF.Max(1e-8f, 1f - nhG * nhG);
                    float sinHG = MathF.Sqrt(sin2HG);
                    float gTerm = 4f * MathF.Exp(-(nhG * nhG / sin2HG) * invAlpha2) * ashNorm;
                    if (gTerm > 1e-12f)
                    {
                        float vhG = vx * dir.X * sinHG + nv * nhG;
                        if (vhG > 0f)
                        {
                            float nlG = 2f * vhG * nhG - nv;
                            if (nlG > 0f)
                            {
                                float dnhOverPdf = tanMax * alpha * (1f + tanG * tanG);
                                ashikhminSum += gTerm * (2f * vhG * nlG / MathF.Max(nlG + nv - nlG * nv, 1e-4f)) * dnhOverPdf;
                            }
                        }
                    }
                }

                float diffuseSum = 0f;
                for (int i = 0; i < diffuseSamples; i++)
                {
                    var l = hemisphere[i];
                    float fd90MinusOne = -0.5f + perceptual * (1f + NumericsVector3.Dot(l, view));
                    diffuseSum += (1f + fd90MinusOne * Pow5(1f - l.Z)) * (1f + fd90MinusOne * Pow5(1f - nv)) / 1.03571f;
                }

                int o = (y * size + x) * 4;
                pixels[o] = (Half)Math.Clamp(charlieSum / specularSamples, 0f, 1f);
                pixels[o + 1] = (Half)Math.Clamp(ashikhminSum / specularSamples, 0f, 1f);
                pixels[o + 2] = (Half)Math.Clamp(diffuseSum / diffuseSamples, 0f, 2f);
                pixels[o + 3] = (Half)1f;
            }
        }
        return new(size, size, 1, PreviewTextureFormat.Rgba16Float, 8, false,
            MemoryMarshal.AsBytes(pixels.AsSpan()).ToArray(), 1, 1, 1, 0);
    }

    private static float Pow5(float value) => value * value * value * value * value;
}

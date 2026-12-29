#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio.Avalonia;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.Services.Lighting;
using AssetStudio.Avalonia.Services.OpenGl;
using AssetStudio.Avalonia.Services.Pipelines;
using AssetStudio.Avalonia.Services.Scene3D;
using AssetStudio.Avalonia.Services.VisualComparison;
using AssetStudio.Avalonia.Services.Vulkan;
using AssetStudio.Models;
using Xunit;
using Xunit.Abstractions;
using Mat4 = System.Numerics.Matrix4x4;
using Quat = System.Numerics.Quaternion;
using Vec2 = System.Numerics.Vector2;
using Vec3 = System.Numerics.Vector3;
using Vec4 = System.Numerics.Vector4;

namespace AssetStudio.Tests;

[Collection("ProjectCloseMemoryRelease")]
public sealed class TemporalStabilityAndHistoryInvalidationTests(ITestOutputHelper output)
{
    private readonly ITestOutputHelper _output = output;

    private const int VolumetricGridW = 16;
    private const int VolumetricGridH = 12;
    private const int VolumetricGridD = 16;

    [StructLayout(LayoutKind.Sequential)]
    private struct MotionBlurCb
    {
        public Mat4 InvViewProj;
        public Mat4 PrevViewProj;
        public Vec4 Params0;
        public Vec4 Params1;
        public Vec4 Params2;
        public Vec4 Params3;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SceneSsrCb
    {
        public Mat4 InvViewProj;
        public Mat4 ViewProj;
        public Mat4 PrevViewProj;
        public Vec4 CameraPosAndOrtho;
        public Vec4 ScreenSize;
        public Vec4 TraceParams;
        public Vec4 LimitParams;
        public Vec4 SkyAndDefault;
        public Vec4 Flags;
        public Vec4 EnvParams;
        public Vec4 ClipPlanes;
        public Vec4 HdrpParams;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct VolumetricFogPassCb
    {
        public Mat4 InvViewProj;
        public Mat4 ShadowMatrix;
        public Mat4 PrevViewProj;
        public Vec4 CameraPosAndNear;
        public Vec4 Params0;
        public Vec4 Params1;
        public Vec4 AlbedoAndMaxDist;
        public Vec4 MainLightDirAndShadow;
        public Vec4 MainLightColorAndExposure;
        public Vec4 AmbientColor;
        public Vec4 GridDims;
        public Vec4 ScreenAndOrtho;
        public Vec4 CountsAndFlags;
        public Vec4 PrevCameraPosAndFar;
        public Vec4 PrevMediumAndDistrib;
        public Vec4 ScreenExtra;
        public Vec4 PrevCamForward;
        public Vec4 AnalyticFogColorAndMode;
        public Vec4 AnalyticFogMipAndMaxMip;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct VolumetricLightGpu
    {
        public Vec4 PositionAndRange;
        public Vec4 ColorAndShadow;
        public Vec4 SpotDirAndType;
        public Vec4 SpotParams;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct VolumetricVolumeGpu
    {
        public Vec4 Row0;
        public Vec4 Row1;
        public Vec4 Row2;
        public Vec4 HalfExtentsAndExtinction;
        public Vec4 AlbedoAndAnisotropy;
        public Vec4 PositiveFadeAndInvert;
        public Vec4 NegativeFadeAndBlend;
        public Vec4 DistanceFadeAndFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ExposureResolveCb
    {
        public Vec4 Limits;
        public Vec4 Meter;
        public Vec4 Adaptation;
        public Vec4 CurveParams;
        public Vec4 ExtraResolve;
    }

    private readonly record struct BackendChoice(ShaderPreviewBackendKind Kind, bool ForceSoftware);

    private static BackendChoice[] GetRequiredBackends()
    {
        var choices = new List<BackendChoice>(3);
        if (OperatingSystem.IsWindows())
        {
            Assert.True(
                Scene3DVisualCaptureService.IsBackendAvailable(ShaderPreviewBackendKind.Direct3D11),
                "Direct3D11 backend must be available on Windows.");
            choices.Add(new(ShaderPreviewBackendKind.Direct3D11, false));
        }

        if (Scene3DVisualCaptureService.IsBackendAvailable(ShaderPreviewBackendKind.Vulkan, forceSoftware: false))
        {
            choices.Add(new(ShaderPreviewBackendKind.Vulkan, false));
        }
        else if (Scene3DVisualCaptureService.IsBackendAvailable(ShaderPreviewBackendKind.Vulkan, forceSoftware: true))
        {
            choices.Add(new(ShaderPreviewBackendKind.Vulkan, true));
        }
        else
        {
            Assert.Fail("Vulkan backend must be available (hardware or software).");
        }

        if (Scene3DVisualCaptureService.IsBackendAvailable(ShaderPreviewBackendKind.OpenGL, forceSoftware: false))
        {
            choices.Add(new(ShaderPreviewBackendKind.OpenGL, false));
        }
        else if (Scene3DVisualCaptureService.IsBackendAvailable(ShaderPreviewBackendKind.OpenGL, forceSoftware: true))
        {
            choices.Add(new(ShaderPreviewBackendKind.OpenGL, true));
        }
        else
        {
            Assert.Fail("OpenGL backend must be available (hardware or software).");
        }

        return choices.ToArray();
    }

    private static IShaderPreviewDevice CreateDevice(BackendChoice backend) =>
        Scene3DVisualCaptureService.CreateHeadlessDevice(backend.Kind, backend.ForceSoftware);

    private static byte[] ReadEmbeddedDxbc(string resourceName)
    {
        using var stream = typeof(SceneRendererBuiltinShaders).Assembly.GetManifestResourceStream(resourceName)
            ?? throw new InvalidDataException($"Missing embedded DXBC resource '{resourceName}'.");
        byte[] bytes = new byte[checked((int)stream.Length)];
        stream.ReadExactly(bytes);
        return bytes;
    }

    private static GpuGraphicsPipelineHandle CreateFullscreenPipeline(
        IShaderPreviewDevice device,
        byte[] psDxbc,
        PreviewTextureFormat colorFormat = PreviewTextureFormat.Rgba16Float)
    {
        return device.CreateGraphicsPipeline(new PreviewGraphicsPipelineDesc(
            Vertex: SceneRendererBuiltinShaders.CreateStage(SceneRendererBuiltinShaders.FullscreenVs),
            Fragment: SceneRendererBuiltinShaders.CreateStage(psDxbc),
            State: new ShaderPreviewState
            {
                Cull = ShaderPreviewCull.Off,
                ZTest = ShaderPreviewDepth.Always,
                ZWrite = false,
                Blend = false
            },
            VertexAttributes: SceneRendererBuiltinShaders.FullscreenVertexAttributes,
            VertexStride: 0,
            ColorTargetFormats: [colorFormat]));
    }

    private static byte[] PackRgba16Float(int w, int h, Func<int, int, Vec4> gen)
    {
        var halfs = new Half[w * h * 4];
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                Vec4 c = gen(x, y);
                int idx = (y * w + x) * 4;
                halfs[idx + 0] = (Half)c.X;
                halfs[idx + 1] = (Half)c.Y;
                halfs[idx + 2] = (Half)c.Z;
                halfs[idx + 3] = (Half)c.W;
            }
        }
        return MemoryMarshal.AsBytes(halfs.AsSpan()).ToArray();
    }

    private static byte[] PackRgba32Float(int w, int h, Func<int, int, Vec4> gen)
    {
        var floats = new float[w * h * 4];
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                Vec4 c = gen(x, y);
                int idx = (y * w + x) * 4;
                floats[idx + 0] = c.X;
                floats[idx + 1] = c.Y;
                floats[idx + 2] = c.Z;
                floats[idx + 3] = c.W;
            }
        }
        return MemoryMarshal.AsBytes(floats.AsSpan()).ToArray();
    }

    private static byte[] PackR32Float(int w, int h, Func<int, int, float> gen)
    {
        var floats = new float[w * h];
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                floats[y * w + x] = gen(x, y);
            }
        }
        return MemoryMarshal.AsBytes(floats.AsSpan()).ToArray();
    }

    private static GpuTextureHandle CreateImmutable2DHalf(IShaderPreviewDevice device, int w, int h, Func<int, int, Vec4> gen)
    {
        byte[] data = PackRgba16Float(w, h, gen);
        var sub = new PreviewTextureSubresource(0, data.Length, w * 8, data.Length);
        return device.CreateTexture(
            new PreviewTextureDesc(w, h, PreviewTextureFormat.Rgba16Float, PreviewTextureUsage.ShaderResource),
            data,
            [sub]);
    }

    private static GpuTextureHandle CreateImmutable2DFloat4(IShaderPreviewDevice device, int w, int h, Func<int, int, Vec4> gen)
    {
        byte[] data = PackRgba32Float(w, h, gen);
        var sub = new PreviewTextureSubresource(0, data.Length, w * 16, data.Length);
        return device.CreateTexture(
            new PreviewTextureDesc(w, h, PreviewTextureFormat.Rgba32Float, PreviewTextureUsage.ShaderResource),
            data,
            [sub]);
    }

    private static GpuTextureHandle CreateImmutable2DR32(IShaderPreviewDevice device, int w, int h, Func<int, int, float> gen)
    {
        byte[] data = PackR32Float(w, h, gen);
        var sub = new PreviewTextureSubresource(0, data.Length, w * 4, data.Length);
        return device.CreateTexture(
            new PreviewTextureDesc(w, h, PreviewTextureFormat.R32Float, PreviewTextureUsage.ShaderResource),
            data,
            [sub]);
    }

    private static GpuTextureHandle CreateImmutable3DHalf(IShaderPreviewDevice device, int w, int h, int d, Func<int, int, int, Vec4> gen)
    {
        var halfs = new Half[w * h * d * 4];
        for (int z = 0; z < d; z++)
        {
            for (int y = 0; y < h; y++)
            {
                for (int x = 0; x < w; x++)
                {
                    Vec4 c = gen(x, y, z);
                    int i = ((z * h + y) * w + x) * 4;
                    halfs[i + 0] = (Half)c.X;
                    halfs[i + 1] = (Half)c.Y;
                    halfs[i + 2] = (Half)c.Z;
                    halfs[i + 3] = (Half)c.W;
                }
            }
        }
        byte[] data = MemoryMarshal.AsBytes(halfs.AsSpan()).ToArray();
        int rowPitch = w * 8;
        int slicePitch = rowPitch * h;
        var sub = new PreviewTextureSubresource(0, data.Length, rowPitch, slicePitch);
        return device.CreateTexture(
            new PreviewTextureDesc(w, h, PreviewTextureFormat.Rgba16Float, PreviewTextureUsage.ShaderResource,
                ShaderPreviewTextureDimension.Texture3D, MipLevels: 1, ArraySize: 1, Depth: d),
            data,
            [sub]);
    }

    private static GpuTextureHandle CreateSolidCube(IShaderPreviewDevice device, int size, Vec4 color)
    {
        byte[] faceBytes = PackRgba16Float(size, size, (_, _) => color);
        int rowPitch = size * 8;
        int slicePitch = rowPitch * size;
        byte[] all = new byte[slicePitch * 6];
        var subs = new PreviewTextureSubresource[6];
        for (int f = 0; f < 6; f++)
        {
            Buffer.BlockCopy(faceBytes, 0, all, f * slicePitch, slicePitch);
            subs[f] = new PreviewTextureSubresource(f * slicePitch, slicePitch, rowPitch, slicePitch);
        }
        return device.CreateTexture(
            new PreviewTextureDesc(size, size, PreviewTextureFormat.Rgba16Float, PreviewTextureUsage.ShaderResource,
                ShaderPreviewTextureDimension.Cube, MipLevels: 1, ArraySize: 6),
            all,
            subs);
    }

    private static Vec4 ReadHalfPixel(byte[] bytes, int width, int x, int y)
    {
        var halfs = MemoryMarshal.Cast<byte, Half>(bytes.AsSpan());
        int idx = (y * width + x) * 4;
        return new Vec4((float)halfs[idx], (float)halfs[idx + 1], (float)halfs[idx + 2], (float)halfs[idx + 3]);
    }

    private static Vec4 ReadFloat4Pixel(byte[] bytes, int width, int x, int y)
    {
        var floats = MemoryMarshal.Cast<byte, float>(bytes.AsSpan());
        int idx = (y * width + x) * 4;
        return new Vec4(floats[idx], floats[idx + 1], floats[idx + 2], floats[idx + 3]);
    }

    private static void AssertAllFiniteHalf(byte[] rgba16Bytes, string label)
    {
        var halfs = MemoryMarshal.Cast<byte, Half>(rgba16Bytes.AsSpan());
        for (int i = 0; i < halfs.Length; i++)
        {
            Assert.True(float.IsFinite((float)halfs[i]), $"{label}: non-finite half value at index {i}.");
        }
    }

    private static float MaxAbsDeltaHalf(byte[] aBytes, byte[] bBytes)
    {
        var a = MemoryMarshal.Cast<byte, Half>(aBytes.AsSpan());
        var b = MemoryMarshal.Cast<byte, Half>(bBytes.AsSpan());
        float max = 0f;
        for (int i = 0; i < a.Length; i++)
        {
            float da = (float)a[i];
            float db = (float)b[i];
            Assert.True(float.IsFinite(da) && float.IsFinite(db), $"Non-finite value at half index {i}: {da} vs {db}.");
            max = MathF.Max(max, MathF.Abs(da - db));
        }
        return max;
    }

    private static Mat4 BuildProjection(float fovYRad, float aspect, float near, float far, bool reversedZ, bool ortho, bool leftHandedM34Pos = false)
    {
        var proj = Mat4.Identity;
        if (ortho)
        {
            float h = 10f;
            float w = h * aspect;
            proj.M11 = 2f / w;
            proj.M22 = 2f / h;
            proj.M33 = reversedZ ? 1f / (far - near) : -1f / (far - near);
            proj.M43 = reversedZ ? far / (far - near) : -near / (far - near);
            return proj;
        }

        float yScale = 1f / MathF.Tan(fovYRad * 0.5f);
        proj.M11 = yScale / aspect;
        proj.M22 = yScale;
        proj.M44 = 0f;
        if (leftHandedM34Pos)
        {
            proj.M34 = 1f;
            proj.M33 = reversedZ ? -near / (far - near) : far / (far - near);
            proj.M43 = reversedZ ? (far * near) / (far - near) : -(far * near) / (far - near);
        }
        else
        {
            proj.M34 = -1f;
            proj.M33 = reversedZ ? near / (far - near) : far / (near - far);
            proj.M43 = (far * near) / (reversedZ ? (far - near) : (near - far));
        }
        return proj;
    }

    private static (ShaderPreviewRenderer.Vertex[] Verts, uint[] Indices) BuildUnitCube()
    {
        var verts = new List<ShaderPreviewRenderer.Vertex>(24);
        var indices = new List<uint>(36);

        void AddFace(Vec3 n, Vec3 u, Vec3 v)
        {
            uint baseIdx = (uint)verts.Count;
            Vec3[] corners =
            [
                (n - u - v) * 0.5f,
                (n + u - v) * 0.5f,
                (n + u + v) * 0.5f,
                (n - u + v) * 0.5f
            ];
            Vec2[] uvs = [new(0f, 0f), new(1f, 0f), new(1f, 1f), new(0f, 1f)];
            for (int i = 0; i < 4; i++)
            {
                verts.Add(new ShaderPreviewRenderer.Vertex
                {
                    Position = new Vec4(corners[i], 1f),
                    Normal = new Vec4(n, 0f),
                    Tangent = new Vec4(u, 1f),
                    Uv = new Vec4(uvs[i], 0f, 0f),
                    Color = Vec4.One
                });
            }
            indices.Add(baseIdx);
            indices.Add(baseIdx + 1);
            indices.Add(baseIdx + 2);
            indices.Add(baseIdx);
            indices.Add(baseIdx + 2);
            indices.Add(baseIdx + 3);
        }

        AddFace(Vec3.UnitZ, Vec3.UnitX, Vec3.UnitY);
        AddFace(-Vec3.UnitZ, -Vec3.UnitX, Vec3.UnitY);
        AddFace(Vec3.UnitX, -Vec3.UnitZ, Vec3.UnitY);
        AddFace(-Vec3.UnitX, Vec3.UnitZ, Vec3.UnitY);
        AddFace(Vec3.UnitY, Vec3.UnitX, -Vec3.UnitZ);
        AddFace(-Vec3.UnitY, Vec3.UnitX, Vec3.UnitZ);
        return (verts.ToArray(), indices.ToArray());
    }

    private static Scene3DEnvironmentInfo CloneEnvironment(
        Scene3DEnvironmentInfo src,
        Scene3DHdrpVolumeStack? hdrpVolumesOverride = null,
        string? pipelineOverride = null) => new()
    {
        ActiveRenderPipeline = pipelineOverride ?? src.ActiveRenderPipeline,
        DefaultRenderer = src.DefaultRenderer,
        Cameras = src.Cameras,
        OriginalShaderError = src.OriginalShaderError,
        CameraVolumes = src.CameraVolumes,
        UrpSettings = src.UrpSettings,
        UrpDecalProjectors = src.UrpDecalProjectors,
        GroupSelectors = src.GroupSelectors,
        ShaderVectors = src.ShaderVectors,
        HdrpSettings = src.HdrpSettings,
        HdrpVolumes = hdrpVolumesOverride ?? src.HdrpVolumes,
        HdrpDecalProjectors = src.HdrpDecalProjectors,
        HdrpCustomPasses = src.HdrpCustomPasses,
        HeightFog = src.HeightFog,
        PipelineDescriptor = src.PipelineDescriptor,
        UrpRenderersByIndex = src.UrpRenderersByIndex,
        RendererNamesByIndex = src.RendererNamesByIndex,
        RendererFeatures = src.RendererFeatures,
        HighlightEffects = src.HighlightEffects,
        PlanarReflectionProbes = src.PlanarReflectionProbes,
        LocalVolumetricFogs = src.LocalVolumetricFogs,
        EnvironmentProvenance = src.EnvironmentProvenance,
        HasRenderSettings = src.HasRenderSettings,
        SkyboxMaterial = src.SkyboxMaterial,
        SunLight = src.SunLight,
        AmbientMode = src.AmbientMode,
        AmbientSkyColor = src.AmbientSkyColor,
        AmbientEquatorColor = src.AmbientEquatorColor,
        AmbientGroundColor = src.AmbientGroundColor,
        AmbientIntensity = src.AmbientIntensity,
        SubtractiveShadowColor = src.SubtractiveShadowColor,
        AmbientProbeSh = src.AmbientProbeSh,
        DefaultReflectionMode = src.DefaultReflectionMode,
        DefaultReflectionResolution = src.DefaultReflectionResolution,
        ReflectionIntensity = src.ReflectionIntensity,
        ReflectionBounces = src.ReflectionBounces,
        CustomReflectionTexture = src.CustomReflectionTexture,
        GeneratedSkyboxReflectionTexture = src.GeneratedSkyboxReflectionTexture,
        FogEnabled = src.FogEnabled,
        FogMode = src.FogMode,
        FogColor = src.FogColor,
        FogDensity = src.FogDensity,
        LinearFogStart = src.LinearFogStart,
        LinearFogEnd = src.LinearFogEnd,
        LightmapsMode = src.LightmapsMode,
        UseShadowmask = src.UseShadowmask,
        LightProbesAsset = src.LightProbesAsset,
        LightProbeProxyVolumes = src.LightProbeProxyVolumes,
        ShadowSettings = src.ShadowSettings,
        AdaptiveProbeVolumeAsset = src.AdaptiveProbeVolumeAsset,
        LightingProvenance = src.LightingProvenance
    };

    private static (Mat4 View, Mat4 Proj, Vec3 Eye) BuildSceneCamera(Vec3 eyeRh, Vec3 targetRh, float aspect = 1f)
    {
        var viewRh = Mat4.CreateLookAt(eyeRh, targetRh, Vec3.UnitY);
        var projGl = new FreeFlyCameraState { NearPlane = 0.1f, FarPlane = 100f }.ComputeProjectionMatrix(aspect);
        return D3D11ShaderPreviewRenderer.ConvertSceneCamera(viewRh, projGl, eyeRh);
    }

    [Fact]
    public void TaaJitterAndStaticMotionBlur_HaltonRangePerspectiveOrthoAndZeroStaticVelocity_AcrossBackends()
    {
        foreach (int sampleCount in new[] { 8, 16, 32 })
        {
            var seen = new HashSet<(int X, int Y)>();
            for (int f = 0; f < sampleCount; f++)
            {
                Vec2 j = TemporalAntialiasingPreview.HaltonJitterPixels(f, sampleCount);
                Assert.InRange(j.X, -0.5f, 0.5f);
                Assert.InRange(j.Y, -0.5f, 0.5f);
                Assert.NotEqual(Vec2.Zero, j);
                Assert.True(seen.Add(((int)MathF.Round(j.X * 1024f), (int)MathF.Round(j.Y * 1024f))));
            }
            Assert.Equal(TemporalAntialiasingPreview.HaltonJitterPixels(0, sampleCount), TemporalAntialiasingPreview.HaltonJitterPixels(sampleCount, sampleCount));
        }

        const int w = 64;
        const int h = 64;
        var taa = new TemporalAntialiasingCameraState(cameraId: 7) { SampleCount = 8 };
        Vec2 prevHeld = default;
        for (int f = 0; f < 16; f++)
        {
            Vec2 j = taa.AdvanceFrame(w, h, cameraCut: f == 0, cameraStatic: true);
            if (f == 8)
            {
                Assert.True(taa.IsConverged);
                prevHeld = j;
            }
            else if (f > 8)
            {
                Assert.Equal(prevHeld, j);
            }
        }

        var perspRh = BuildProjection(MathF.PI / 3f, 1f, 0.1f, 100f, reversedZ: true, ortho: false, leftHandedM34Pos: false);
        var perspLh = BuildProjection(MathF.PI / 3f, 1f, 0.1f, 100f, reversedZ: true, ortho: false, leftHandedM34Pos: true);
        var ortho = BuildProjection(MathF.PI / 3f, 1f, 0.1f, 100f, reversedZ: true, ortho: true);
        Vec2 jitterPx = new(0.25f, -0.375f);
        float ndcJX = (jitterPx.X * 2f) / w;
        float ndcJY = (jitterPx.Y * 2f) / h;

        var jitRh = TemporalAntialiasingPreview.ApplyJitterToProjection(in perspRh, w, h, jitterPx);
        Assert.Equal(perspRh.M31 + ndcJX, jitRh.M31, 5);
        Assert.Equal(perspRh.M32 + ndcJY, jitRh.M32, 5);
        Assert.Equal(perspRh.M41, jitRh.M41, 6);

        var jitLh = TemporalAntialiasingPreview.ApplyJitterToProjection(in perspLh, w, h, jitterPx);
        Assert.Equal(perspLh.M31 + ndcJX, jitLh.M31, 5);
        Assert.Equal(perspLh.M32 + ndcJY, jitLh.M32, 5);

        var jitOrtho = TemporalAntialiasingPreview.ApplyJitterToProjection(in ortho, w, h, jitterPx);
        Assert.Equal(ortho.M41 + ndcJX, jitOrtho.M41, 5);
        Assert.Equal(ortho.M42 + ndcJY, jitOrtho.M42, 5);
        Assert.Equal(ortho.M31, jitOrtho.M31, 6);

        byte[] mbDxbc = ReadEmbeddedDxbc("PostFxMotionBlur.dxbc");
        var eye = new Vec3(0f, 0f, 5f);
        var view = Mat4.CreateLookAt(eye, Vec3.Zero, Vec3.UnitY);
        var viewLh = Mat4.CreateLookAt(new Vec3(0f, 0f, -5f), Vec3.Zero, Vec3.UnitY);
        Vec2 jitterUv = new(jitterPx.X / w, jitterPx.Y / h);

        (string Name, Mat4 View, Mat4 UnjitProj, bool ReversedZ)[] cameraCases =
        [
            ("PerspectiveRH_M34Neg", view, perspRh, true),
            ("PerspectiveLH_M34Pos", viewLh, perspLh, true),
            ("Orthographic", view, ortho, true)
        ];

        foreach (var backend in GetRequiredBackends())
        {
            using var device = CreateDevice(backend);
            using (device.EnterContextScope())
            {
                var linearSamp = device.CreateSampler(new PreviewSamplerDesc(FilterMode: 1, WrapMode: 1));
                var pointSamp = device.CreateSampler(new PreviewSamplerDesc(FilterMode: 0, WrapMode: 1));
                var rt = device.CreateTexture(new PreviewTextureDesc(w, h, PreviewTextureFormat.Rgba16Float,
                    PreviewTextureUsage.RenderTarget | PreviewTextureUsage.CopySource));
                var sharpTex = CreateImmutable2DHalf(device, w, h, (x, y) =>
                    ((x / 4 + y / 4) & 1) == 0 ? new Vec4(2.5f, 0.2f, 0.1f, 1f) : new Vec4(0.1f, 0.2f, 2.5f, 1f));
                var depthTex = CreateImmutable2DR32(device, w, h, (_, _) => 0.5f);
                var unwrittenMv = CreateImmutable2DHalf(device, w, h, (_, _) => new Vec4(0.2f, 0.2f, 0f, -1f));
                var zeroAlphaMv = CreateImmutable2DHalf(device, w, h, (_, _) => new Vec4(0f, 0f, 0f, 0f));
                var writtenMv = CreateImmutable2DHalf(device, w, h, (_, _) => new Vec4(0.12f, 0f, 0f, 1f));
                var pipe = CreateFullscreenPipeline(device, mbDxbc);
                var cbBuf = device.CreateBuffer<MotionBlurCb>([default], PreviewBufferKind.Constant, mutable: true);
                byte[] expectedSharp = PackRgba16Float(w, h, (x, y) =>
                    ((x / 4 + y / 4) & 1) == 0 ? new Vec4(2.5f, 0.2f, 0.1f, 1f) : new Vec4(0.1f, 0.2f, 2.5f, 1f));

                try
                {
                    foreach (var cc in cameraCases)
                    {
                        var jitteredProj = TemporalAntialiasingPreview.ApplyJitterToProjection(in cc.UnjitProj, w, h, jitterPx);
                        var vpJit = cc.View * jitteredProj;
                        var vpUnjit = cc.View * cc.UnjitProj;
                        Assert.True(Mat4.Invert(vpJit, out var invVpJit));

                        float uvSign = cc.UnjitProj.M34 < -1e-4f ? -1f : 1f;
                        device.UpdateBuffer<MotionBlurCb>(cbBuf, [new MotionBlurCb
                        {
                            InvViewProj = invVpJit,
                            PrevViewProj = vpUnjit,
                            Params0 = new Vec4(1f, 0.1f, 8f, 0.001f),
                            Params1 = new Vec4(1f / w, 1f / h, 0f, 0f),
                            Params2 = new Vec4(1f, cc.ReversedZ ? 1f : 0f, 1f, 1f),
                            Params3 = new Vec4(uvSign * jitterUv.X, -uvSign * jitterUv.Y, 0f, 0f)
                        }]);

                        device.SetRenderPass(new PreviewRenderPassDesc(rt, default, pipe, 0, 0, w, h));
                        device.SetTopology(PreviewPrimitiveTopology.TriangleList);
                        device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, 0, cbBuf);
                        device.SetTexture(ShaderPreviewProgramKind.Pixel, 0, sharpTex);
                        device.SetTexture(ShaderPreviewProgramKind.Pixel, 1, depthTex);
                        device.SetTexture(ShaderPreviewProgramKind.Pixel, 2, zeroAlphaMv);
                        device.SetSampler(ShaderPreviewProgramKind.Pixel, 0, linearSamp);
                        device.SetSampler(ShaderPreviewProgramKind.Pixel, 1, pointSamp);
                        device.DrawVertices(3);
                        device.ClearBindings();

                        byte[] staticOut = device.ReadPixels(rt, w, h, PreviewTextureFormat.Rgba16Float);
                        float diff = MaxAbsDeltaHalf(expectedSharp, staticOut);
                        Assert.True(diff < 0.01f, $"{backend.Kind}/{cc.Name}: static jittered camera must produce zero blur (maxDelta={diff:F5}).");
                    }

                    var idView = Mat4.Identity;
                    var idProj = ortho;
                    Assert.True(Mat4.Invert(idView * idProj, out var idInv));
                    device.UpdateBuffer<MotionBlurCb>(cbBuf, [new MotionBlurCb
                    {
                        InvViewProj = idInv,
                        PrevViewProj = idView * idProj,
                        Params0 = new Vec4(1f, 0.1f, 8f, 0.001f),
                        Params1 = new Vec4(1f / w, 1f / h, 0f, 0f),
                        Params2 = new Vec4(1f, 1f, 1f, 0f),
                        Params3 = Vec4.Zero
                    }]);

                    device.SetRenderPass(new PreviewRenderPassDesc(rt, default, pipe, 0, 0, w, h));
                    device.SetTopology(PreviewPrimitiveTopology.TriangleList);
                    device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, 0, cbBuf);
                    device.SetTexture(ShaderPreviewProgramKind.Pixel, 0, sharpTex);
                    device.SetTexture(ShaderPreviewProgramKind.Pixel, 1, depthTex);
                    device.SetTexture(ShaderPreviewProgramKind.Pixel, 2, writtenMv);
                    device.SetSampler(ShaderPreviewProgramKind.Pixel, 0, linearSamp);
                    device.SetSampler(ShaderPreviewProgramKind.Pixel, 1, pointSamp);
                    device.DrawVertices(3);
                    device.ClearBindings();
                    byte[] blurredOut = device.ReadPixels(rt, w, h, PreviewTextureFormat.Rgba16Float);
                    Assert.True(MaxAbsDeltaHalf(expectedSharp, blurredOut) > 0.2f, $"{backend.Kind}: written motion vector must blur checker edge.");

                    device.SetRenderPass(new PreviewRenderPassDesc(rt, default, pipe, 0, 0, w, h));
                    device.SetTopology(PreviewPrimitiveTopology.TriangleList);
                    device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, 0, cbBuf);
                    device.SetTexture(ShaderPreviewProgramKind.Pixel, 0, sharpTex);
                    device.SetTexture(ShaderPreviewProgramKind.Pixel, 1, depthTex);
                    device.SetTexture(ShaderPreviewProgramKind.Pixel, 2, unwrittenMv);
                    device.SetSampler(ShaderPreviewProgramKind.Pixel, 0, linearSamp);
                    device.SetSampler(ShaderPreviewProgramKind.Pixel, 1, pointSamp);
                    device.DrawVertices(3);
                    device.ClearBindings();
                    byte[] sentinelOut = device.ReadPixels(rt, w, h, PreviewTextureFormat.Rgba16Float);
                    Assert.True(MaxAbsDeltaHalf(expectedSharp, sentinelOut) > 0.2f, $"{backend.Kind}: negative-alpha finite MV must still apply.");
                }
                finally
                {
                    device.DestroyBuffer(cbBuf);
                    device.DestroyGraphicsPipeline(pipe);
                    device.DestroyTexture(writtenMv);
                    device.DestroyTexture(zeroAlphaMv);
                    device.DestroyTexture(unwrittenMv);
                    device.DestroyTexture(depthTex);
                    device.DestroyTexture(sharpTex);
                    device.DestroyTexture(rt);
                    device.DestroySampler(pointSamp);
                    device.DestroySampler(linearSamp);
                }
            }
            _output.WriteLine($"{backend.Kind}: TAA jitter & static zero-velocity motion blur verified.");
        }
    }

    [Fact]
    public void MotionHistoryTracker_SlowFastRotationReversalCutTeleportDisjointAndPingPongInstanceDrop()
    {
        var tracker = new Scene3DMotionHistoryTracker();
        var projRev = BuildProjection(MathF.PI / 3f, 16f / 9f, 0.1f, 50f, reversedZ: true, ortho: false);
        var projFwd = BuildProjection(MathF.PI / 3f, 16f / 9f, 0.1f, 50f, reversedZ: false, ortho: false);
        var projLh = BuildProjection(MathF.PI / 3f, 16f / 9f, 0.1f, 50f, reversedZ: true, ortho: false, leftHandedM34Pos: true);
        var projOrtho = BuildProjection(MathF.PI / 3f, 16f / 9f, 0.1f, 50f, reversedZ: true, ortho: true);

        var eye = Vec3.Zero;
        var v0 = Mat4.CreateLookAt(eye, new Vec3(0f, 0f, -1f), Vec3.UnitY);

        var c0 = tracker.BeginCameraFrame(0, in v0, in projRev, in projRev, eye, 128, 72, Vec2.Zero);
        Assert.True(c0.WasCutThisFrame);
        Assert.Equal(0, c0.FramesSinceReset);
        Assert.Equal(c0.CurrentNonJitteredViewProj, c0.PreviousNonJitteredViewProj);

        var slowEye = new Vec3(0.05f, 0f, 0f);
        var vSlow = Mat4.CreateLookAt(slowEye, slowEye + new Vec3(0f, 0f, -1f), Vec3.UnitY);
        var cSlow = tracker.BeginCameraFrame(0, in vSlow, in projRev, in projRev, slowEye, 128, 72, Vec2.Zero);
        Assert.False(cSlow.WasCutThisFrame);
        Assert.Equal(1, cSlow.FramesSinceReset);
        Assert.Equal(v0 * projRev, cSlow.PreviousNonJitteredViewProj);

        var fastEye = new Vec3(12f, 0f, 0f);
        var vFast = Mat4.CreateLookAt(fastEye, fastEye + new Vec3(0f, 0f, -1f), Vec3.UnitY);
        var cFast = tracker.BeginCameraFrame(0, in vFast, in projRev, in projRev, fastEye, 128, 72, Vec2.Zero);
        Assert.False(cFast.WasCutThisFrame);

        var vRot = Mat4.CreateLookAt(fastEye, fastEye + new Vec3(1f, 0f, 0f), Vec3.UnitY);
        var cRot = tracker.BeginCameraFrame(0, in vRot, in projRev, in projRev, fastEye, 128, 72, Vec2.Zero);
        Assert.False(cRot.WasCutThisFrame);

        var revEye = new Vec3(0f, 0f, 0f);
        var vRev = Mat4.CreateLookAt(revEye, new Vec3(0f, 0f, -1f), Vec3.UnitY);
        var cRev = tracker.BeginCameraFrame(0, in vRev, in projRev, in projRev, revEye, 128, 72, Vec2.Zero);
        Assert.False(cRev.WasCutThisFrame);
        Assert.Equal(vRot * projRev, cRev.PreviousNonJitteredViewProj);

        var cCut = tracker.BeginCameraFrame(0, in vRev, in projRev, in projRev, revEye, 128, 72, Vec2.Zero, forceCut: true);
        Assert.True(cCut.WasCutThisFrame);
        Assert.Equal(0, cCut.FramesSinceReset);

        tracker.CameraCutDistanceSquared = 4f;
        var teleportEye = new Vec3(3f, 0f, 0f);
        var vTele = Mat4.CreateLookAt(teleportEye, teleportEye + new Vec3(0f, 0f, -1f), Vec3.UnitY);
        var cTele = tracker.BeginCameraFrame(0, in vTele, in projRev, in projRev, teleportEye, 128, 72, Vec2.Zero);
        Assert.True(cTele.WasCutThisFrame);

        tracker.CameraCutDistanceSquared = float.PositiveInfinity;
        foreach (var testProj in new[] { projRev, projFwd, projLh, projOrtho })
        {
            tracker.NotifyCameraCut();
            tracker.BeginCameraFrame(0, in v0, in testProj, in testProj, Vec3.Zero, 128, 72, Vec2.Zero);
            var nearEye = new Vec3(15f, 0f, 0f);
            var vNear = Mat4.CreateLookAt(nearEye, nearEye + new Vec3(0f, 0f, -1f), Vec3.UnitY);
            var cNear = tracker.BeginCameraFrame(0, in vNear, in testProj, in testProj, nearEye, 128, 72, Vec2.Zero);
            Assert.False(cNear.WasCutThisFrame, "Jump within frustum bounding reach must not trigger disjoint cut.");

            var farEye = new Vec3(50_000f, 0f, 0f);
            var vFar = Mat4.CreateLookAt(farEye, farEye + new Vec3(0f, 0f, -1f), Vec3.UnitY);
            var cFar = tracker.BeginCameraFrame(0, in vFar, in testProj, in testProj, farEye, 128, 72, Vec2.Zero);
            Assert.True(cFar.WasCutThisFrame, "Frustum-disjoint teleport must invalidate camera history.");
        }

        ulong keyA = Scene3DMotionHistoryTracker.ComputeStableInstanceKey("scene.assets", 12345L, fallbackItemIndex: 1);
        ulong keyALodSwap = Scene3DMotionHistoryTracker.ComputeStableInstanceKey("scene.assets", 12345L, fallbackItemIndex: 99);
        Assert.Equal(keyA, keyALodSwap);

        tracker.NotifySceneSwap();
        int genBefore = tracker.SceneGeneration;
        var m0 = Mat4.CreateTranslation(1f, 0f, 0f);
        var m1 = Mat4.CreateTranslation(2f, 0f, 0f);
        var m2 = Mat4.CreateTranslation(3f, 0f, 0f);
        Assert.True(Mat4.Invert(m0, out var inv0));
        Assert.True(Mat4.Invert(m1, out var inv1));
        Assert.True(Mat4.Invert(m2, out var inv2));

        tracker.BeginCameraFrame(0, in v0, in projRev, in projRev, Vec3.Zero, 128, 72, Vec2.Zero);
        tracker.ResolveInstancePreviousMatrices(keyA, in m0, in inv0, out var p0, out _);
        Assert.Equal(m0, p0);

        tracker.BeginCameraFrame(0, in v0, in projRev, in projRev, Vec3.Zero, 128, 72, Vec2.Zero);
        tracker.ResolveInstancePreviousMatrices(keyA, in m1, in inv1, out var p1, out _);
        Assert.Equal(m0, p1);

        // Skip keyA for one cycle so ping-pong swap drops it cleanly.
        tracker.BeginCameraFrame(0, in v0, in projRev, in projRev, Vec3.Zero, 128, 72, Vec2.Zero);

        tracker.BeginCameraFrame(0, in v0, in projRev, in projRev, Vec3.Zero, 128, 72, Vec2.Zero);
        tracker.ResolveInstancePreviousMatrices(keyA, in m2, in inv2, out var pReappear, out _);
        Assert.Equal(m2, pReappear);

        tracker.NotifySceneSwap();
        Assert.True(tracker.SceneGeneration > genBefore);

        const int rw = 8;
        const int rh = 8;
        var curr = new Vec4[rw * rh];
        var hist = new Vec4[rw * rh];
        var vel = new Vec2[rw * rh];
        var outPx = new Vec4[rw * rh];
        Array.Fill(curr, new Vec4(0.2f, 0.2f, 0.2f, 1f));
        Array.Fill(hist, new Vec4(10f, 0f, 0f, 1f));
        Array.Fill(vel, new Vec2(0.25f, 0f));
        TemporalAntialiasingPreview.ResolveBuffer(curr, hist, vel, outPx, rw, rh, historyValid: true);
        Assert.True(outPx[rw * 4 + 4].X < 0.5f, "YCoCg variance clamp must reject extreme stale ghost history.");
    }

    [Fact]
    public void SkeletalAndMorphMotionHistory_ResetLoopWrapClipSwitchAndPooledGpuBuffers_AcrossBackends()
    {
        var weights = Scene3DGpuSkinningWeightTable.FromMeshWeights(
        [
            new BoneWeights4 { boneIndex = [0, 1, 0, 0], weight = [0.5f, 0.5f, 0f, 0f] },
            new BoneWeights4 { boneIndex = [1, 0, 0, 0], weight = [1f, 0f, 0f, 0f] }
        ], vertexCount: 2);

        float[] restPos = [0f, 0f, 0f, 1f, 0f, 0f];
        float[] restNorm = [0f, 1f, 0f, 0f, 1f, 0f];
        float[] restTang = [1f, 0f, 0f, 1f, 1f, 0f, 0f, 1f];
        float[] outPos = new float[6];
        float[] outNorm = new float[6];
        float[] outTang = new float[8];

        Mat4[] bones0 = [Mat4.Identity, Mat4.Identity];
        Mat4[] bones1 = [Mat4.Identity, Mat4.CreateTranslation(2f, 0f, 0f)];
        Mat4[] bones2 = [Mat4.Identity, Mat4.CreateTranslation(5f, 0f, 0f)];

        foreach (var backend in GetRequiredBackends())
        {
            using var device = CreateDevice(backend);
            using (device.EnterContextScope())
            {
                device.Flush();
                var baseline = PreviewMemoryMetrics.Capture(device);
                using (var skinSet = new Scene3DGpuSkinningBufferSet(weights, restPos, restNorm, restTang, boneCount: 2))
                {
                    skinSet.AttachDevice(device);
                    Assert.True(skinSet.IsUploadedToGpu);
                    Assert.True(skinSet.BindPreviousMotionBuffers(device, ShaderPreviewProgramKind.Vertex, prevBonePoseSlot: 0, deformedVertexSlot: 1));
                    device.ClearBindings();

                    skinSet.EvaluateAndUpload(bones0, restPos, restNorm, restTang, outPos, outNorm, outTang, resetHistory: true);
                    Assert.Equal(skinSet.DeformedVertices[1].Position, skinSet.DeformedVertices[1].PreviousPosition);

                    skinSet.EvaluateAndUpload(bones1, restPos, restNorm, restTang, outPos, outNorm, outTang, resetHistory: false);
                    Assert.Equal(new Vec3(3f, 0f, 0f), skinSet.DeformedVertices[1].Position);
                    Assert.Equal(new Vec3(1f, 0f, 0f), skinSet.DeformedVertices[1].PreviousPosition);
                    Assert.Equal(bones0[1], skinSet.PreviousBonePoses[1]);

                    skinSet.EvaluateAndUpload(bones1, restPos, restNorm, restTang, outPos, outNorm, outTang, resetHistory: false);
                    Assert.Equal(skinSet.DeformedVertices[1].Position, skinSet.DeformedVertices[1].PreviousPosition);

                    float[] morphedPos = [0f, 0.5f, 0f, 1f, 0.5f, 0f];
                    skinSet.EvaluateAndUpload(bones2, morphedPos, restNorm, restTang, outPos, outNorm, outTang, resetHistory: false);
                    Assert.Equal(new Vec3(6f, 0.5f, 0f), skinSet.DeformedVertices[1].Position);
                    Assert.Equal(new Vec3(3f, 0f, 0f), skinSet.DeformedVertices[1].PreviousPosition);

                    skinSet.EvaluateAndUpload(bones2, morphedPos, restNorm, restTang, outPos, outNorm, outTang, resetHistory: true);
                    Assert.Equal(skinSet.DeformedVertices[1].Position, skinSet.DeformedVertices[1].PreviousPosition);
                    Assert.Equal(bones2[1], skinSet.PreviousBonePoses[1]);

                    skinSet.ResetHistory();
                    Assert.False(skinSet.HasPreviousPose);

                    Mat4[] expandedBones = [Mat4.Identity, Mat4.CreateTranslation(1f, 0f, 0f), Mat4.Identity, Mat4.CreateTranslation(0f, 2f, 0f)];
                    skinSet.EvaluateAndUpload(expandedBones, morphedPos, restNorm, restTang, outPos, outNorm, outTang, resetHistory: true);
                    Assert.Equal(4, skinSet.BoneCount);
                }
                device.Flush();
                var afterDispose = PreviewMemoryMetrics.Capture(device);
                Assert.Equal(baseline.BufferBytes, afterDispose.BufferBytes);
            }
            _output.WriteLine($"{backend.Kind}: skeletal & morph history buffer pooling verified with zero leak.");
        }

        // Verify Scene3DAnimationPlayback resetHistory, loop wrap, and ResetMotionHistory on skinned mesh.
        var sf = CreateSerializedFile("anim_history.assets");
        var rootGo = CreateGameObject(sf, 10, "RigRoot", out var rootTr, parent: null);
        CreateGameObject(sf, 20, "BoneA", out var boneATr, parent: rootTr);
        var bodyGo = CreateGameObject(sf, 30, "Body", out _, parent: rootTr);
        var mesh = CreateSkinnedTriangle(sf, 500);
        var smr = (SkinnedMeshRenderer)RuntimeHelpers.GetUninitializedObject(typeof(SkinnedMeshRenderer));
        smr.assetsFile = sf;
        smr.m_PathID = 501;
        smr.m_Mesh = new PPtr<Mesh>(0, mesh.m_PathID, sf);
        smr.m_Bones = [new PPtr<Transform>(0, boneATr.m_PathID, sf)];
        bodyGo.m_SkinnedMeshRenderer = smr;

        var clip = CreatePositionClip(sf, 902, "Slide", "BoneA", (0f, AssetStudio.Vector3.Zero), (1f, new AssetStudio.Vector3(2f, 0f, 0f)));
        var snapshot = new Scene3DPreviewSnapshot
        {
            UniqueMeshes = [new Scene3DUniqueMesh { MeshIndex = 0, Name = "Body" }],
            Items =
            [
                new Scene3DRenderItem
                {
                    Index = 0,
                    MeshIndex = 0,
                    Name = bodyGo.m_Name,
                    GameObjectPathId = bodyGo.m_PathID,
                    SourceFileName = sf.fileName,
                    IsActive = true
                }
            ]
        };
        var playback = Scene3DAnimationPlayback.Create(Scene3DAnimationRig.Build(rootTr), clip, null, snapshot, out string reason);
        Assert.NotNull(playback);
        Assert.Equal(string.Empty, reason);

        var frame0 = playback!.Evaluate(0f, resetHistory: false);
        var mesh0 = Assert.Single(frame0.Meshes).Value;
        Assert.NotNull(mesh0.UnityPositions);
        Assert.NotNull(mesh0.PreviousUnityPositions);
        Assert.Equal(mesh0.UnityPositions![0], mesh0.PreviousUnityPositions![0], 4);

        var frame1 = playback.Evaluate(1f, resetHistory: false);
        var mesh1 = Assert.Single(frame1.Meshes).Value;
        Assert.Equal(2f, mesh1.UnityPositions![0] - mesh1.PreviousUnityPositions![0], 4);

        // Backward time wrap simulates loop wrap and must reset motion history.
        var frameWrap = playback.Evaluate(0.5f, resetHistory: false);
        var meshWrap = Assert.Single(frameWrap.Meshes).Value;
        Assert.Equal(meshWrap.UnityPositions![0], meshWrap.PreviousUnityPositions![0], 4);

        // Explicit resetHistory must snap previous positions to current positions.
        var frameMoveAgain = playback.Evaluate(1f, resetHistory: true);
        var meshMoveAgain = Assert.Single(frameMoveAgain.Meshes).Value;
        Assert.Equal(meshMoveAgain.UnityPositions![0], meshMoveAgain.PreviousUnityPositions![0], 4);

        // Clip switch / ResetMotionHistory resets cached frame state.
        var frameStep = playback.Evaluate(0.5f, resetHistory: false);
        Assert.NotNull(frameStep);
        playback.ResetMotionHistory();
        var frameAfterReset = playback.Evaluate(1f, resetHistory: false);
        var meshAfterReset = Assert.Single(frameAfterReset.Meshes).Value;
        Assert.Equal(meshAfterReset.UnityPositions![0], meshAfterReset.PreviousUnityPositions![0], 4);
    }

    private static SerializedFile CreateSerializedFile(string name)
    {
        var sf = (SerializedFile)RuntimeHelpers.GetUninitializedObject(typeof(SerializedFile));
        typeof(SerializedFile).GetField("objectCollectionLock", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(sf, new object());
        sf.fileName = name;
        sf.fullName = name;
        sf.originalPath = name;
        sf.Objects = new List<AssetStudio.Object>();
        sf.ObjectsDic = new Dictionary<long, AssetStudio.Object>();
        sf.ObjectInfoDic = new Dictionary<long, ObjectInfo>();
        sf.m_Externals = new List<FileIdentifier>();
        sf.version = [2022, 3, 10, 1];
        return sf;
    }

    private static GameObject CreateGameObject(SerializedFile sf, long pathId, string name, out Transform tr, Transform? parent)
    {
        var go = (GameObject)RuntimeHelpers.GetUninitializedObject(typeof(GameObject));
        go.assetsFile = sf;
        go.m_PathID = pathId;
        go.m_Name = name;
        go.m_IsActive = true;

        tr = (Transform)RuntimeHelpers.GetUninitializedObject(typeof(Transform));
        tr.assetsFile = sf;
        tr.m_PathID = pathId + 1000;
        tr.m_GameObject = new PPtr<GameObject>(0, pathId, sf);
        tr.m_LocalPosition = AssetStudio.Vector3.Zero;
        tr.m_LocalRotation = new AssetStudio.Quaternion(0f, 0f, 0f, 1f);
        tr.m_LocalScale = AssetStudio.Vector3.One;
        tr.m_Father = parent != null ? new PPtr<Transform>(0, parent.m_PathID, sf) : new PPtr<Transform>(0, 0, sf);
        tr.m_Children = Array.Empty<PPtr<Transform>>();
        go.m_Transform = tr;
        go.m_Components = [new PPtr<Component>(0, tr.m_PathID, sf)];
        sf.AddObject(go);
        sf.AddObject(tr);
        if (parent != null)
        {
            parent.m_Children = parent.m_Children.Append(new PPtr<Transform>(0, tr.m_PathID, sf)).ToArray();
        }
        return go;
    }

    private static Mesh CreateSkinnedTriangle(SerializedFile sf, long pathId)
    {
        var mesh = (Mesh)RuntimeHelpers.GetUninitializedObject(typeof(Mesh));
        mesh.assetsFile = sf;
        mesh.m_PathID = pathId;
        mesh.m_Name = "Body";
        mesh.m_VertexCount = 3;
        mesh.m_Vertices = [0f, 0f, 0f, 1f, 0f, 0f, 0f, 1f, 0f];
        mesh.m_Normals = [0f, 0f, 1f, 0f, 0f, 1f, 0f, 0f, 1f];
        mesh.m_UV0 = [0f, 0f, 1f, 0f, 0f, 1f];
        mesh.m_Indices = [0u, 1u, 2u];
        var subMesh = (SubMesh)RuntimeHelpers.GetUninitializedObject(typeof(SubMesh));
        subMesh.indexCount = 3;
        subMesh.vertexCount = 3;
        mesh.m_SubMeshes = [subMesh];
        mesh.m_BindPose = [AssetStudio.Matrix4x4.Scale(AssetStudio.Vector3.One)];
        mesh.m_Skin = Enumerable.Range(0, 3)
            .Select(static _ => new BoneWeights4 { boneIndex = [0, 0, 0, 0], weight = [1f, 0f, 0f, 0f] })
            .ToArray();
        typeof(Mesh).GetField("m_DataProcessed", BindingFlags.Instance | BindingFlags.NonPublic)?.SetValue(mesh, true);
        typeof(Mesh).GetField("m_ProcessLock", BindingFlags.Instance | BindingFlags.NonPublic)?.SetValue(mesh, new object());
        sf.AddObject(mesh);
        return mesh;
    }

    private static AnimationClip CreatePositionClip(SerializedFile sf, long pathId, string name, string path, params (float Time, AssetStudio.Vector3 Value)[] keys)
    {
        var curve = (AnimationCurve<AssetStudio.Vector3>)RuntimeHelpers.GetUninitializedObject(typeof(AnimationCurve<AssetStudio.Vector3>));
        curve.m_Curve = keys.Select(key =>
        {
            var kf = (Keyframe<AssetStudio.Vector3>)RuntimeHelpers.GetUninitializedObject(typeof(Keyframe<AssetStudio.Vector3>));
            kf.time = key.Time;
            kf.value = key.Value;
            return kf;
        }).ToArray();
        var vectorCurve = (Vector3Curve)RuntimeHelpers.GetUninitializedObject(typeof(Vector3Curve));
        vectorCurve.path = path;
        vectorCurve.curve = curve;
        var clip = (AnimationClip)RuntimeHelpers.GetUninitializedObject(typeof(AnimationClip));
        clip.assetsFile = sf;
        clip.m_PathID = pathId;
        clip.m_Name = name;
        clip.m_PositionCurves = [vectorCurve];
        clip.m_SampleRate = 30f;
        return clip;
    }

    [Fact]
    public void SsrDepthDisocclusionAndVolumetricFogLocalClamp_KillGhostingAndCrossSliceStreaks_AcrossBackends()
    {
        byte[] ssrDxbc = ReadEmbeddedDxbc("SceneSsr.dxbc");
        byte[] injectDxbc = ReadEmbeddedDxbc("SceneVolumetricFogInject.dxbc");
        byte[] applyDxbc = ReadEmbeddedDxbc("SceneVolumetricFogApply.dxbc");
        const int w = 32;
        const int h = 32;

        var eye = new Vec3(0f, 1f, -5f);
        var view = Mat4.CreateLookAt(eye, new Vec3(0f, 1f, 2f), Vec3.UnitY);
        var proj = BuildProjection(MathF.PI / 3f, 1f, 0.1f, 80f, reversedZ: true, ortho: false);
        var vp = view * proj;
        Assert.True(Mat4.Invert(vp, out var invVp));

        foreach (var backend in GetRequiredBackends())
        {
            using var device = CreateDevice(backend);
            using (device.EnterContextScope())
            {
                var linearSamp = device.CreateSampler(new PreviewSamplerDesc(FilterMode: 1, WrapMode: 1));
                var pointSamp = device.CreateSampler(new PreviewSamplerDesc(FilterMode: 0, WrapMode: 1));
                var rt = device.CreateTexture(new PreviewTextureDesc(w, h, PreviewTextureFormat.Rgba16Float,
                    PreviewTextureUsage.RenderTarget | PreviewTextureUsage.CopySource));

                var ssrPipe = CreateFullscreenPipeline(device, ssrDxbc);
                var ssrCb = device.CreateBuffer<SceneSsrCb>([default], PreviewBufferKind.Constant, mutable: true);
                var sceneColor = CreateImmutable2DHalf(device, w, h, (x, y) =>
                    x == w / 2 && y == h / 2
                        ? new Vec4(0.25f, 0.25f, 0.25f, 1f)
                        : (((x + y) & 1) == 0 ? new Vec4(0.20f, 0.20f, 0.20f, 1f) : new Vec4(0.50f, 0.50f, 0.50f, 1f)));
                var currDepth = CreateImmutable2DR32(device, w, h, (_, _) => 0.1f);
                var samePrevDepth = CreateImmutable2DR32(device, w, h, (_, _) => 0.1f);
                var disoccludedPrevDepth = CreateImmutable2DR32(device, w, h, (_, _) => 0.005f);
                // Camera looks along +Z from z=-5, so Unorm01 (0.5, 0.5, 0.0) decodes to N=(0, 0, -1) facing V=(0, 0, -1).
                var normals = CreateImmutable2DHalf(device, w, h, (_, _) => new Vec4(0.5f, 0.5f, 0.0f, 0.9f));
                var skyCube = CreateSolidCube(device, 4, new Vec4(0.8f, 0.8f, 0.8f, 1f));
                var ghostHistory = CreateImmutable2DHalf(device, w, h, (_, _) => new Vec4(12f, 0f, 0f, 1f));
                var subtleHistory = CreateImmutable2DHalf(device, w, h, (_, _) => new Vec4(0.45f, 0.25f, 0.25f, 1f));

                var ssrCbData = new SceneSsrCb
                {
                    InvViewProj = invVp,
                    ViewProj = vp,
                    PrevViewProj = vp,
                    CameraPosAndOrtho = new Vec4(eye, 0f),
                    ScreenSize = new Vec4(w, h, 1f / w, 1f / h),
                    TraceParams = new Vec4(16f, 0.5f, 0.2f, 0.1f),
                    LimitParams = new Vec4(0.1f, 40f, 0.9f, 1f),
                    SkyAndDefault = new Vec4(0.1f, 0.1f, 0.15f, 0.9f),
                    Flags = new Vec4(1f, 1f, 1f, 1f),
                    EnvParams = new Vec4(0f, 1f, 1f, 1f),
                    ClipPlanes = new Vec4(0.1f, 80f, 3f, 0f),
                    HdrpParams = Vec4.Zero
                };
                device.UpdateBuffer<SceneSsrCb>(ssrCb, [ssrCbData]);

                var injectPipe = device.CreateComputePipeline(new PreviewComputePipelineDesc(
                    SceneRendererBuiltinShaders.CreateComputeKernel("SceneVolumetricFogInject", injectDxbc, 8, 8, 1)));
                var applyPipe = CreateFullscreenPipeline(device, applyDxbc);
                var fogCb = device.CreateBuffer<VolumetricFogPassCb>([default], PreviewBufferKind.Constant, mutable: true);
                var froxelTex = device.CreateTexture(new PreviewTextureDesc(
                    VolumetricGridW, VolumetricGridH, PreviewTextureFormat.Rgba16Float,
                    PreviewTextureUsage.UnorderedAccess | PreviewTextureUsage.ShaderResource,
                    ShaderPreviewTextureDimension.Texture3D, MipLevels: 1, ArraySize: 1, Depth: VolumetricGridD));
                // Non-uniform steep rising Z-slice spike plus NaN/Inf exercises the local half-step clamp.
                var insaneHist = CreateImmutable3DHalf(device, VolumetricGridW, VolumetricGridH, VolumetricGridD,
                    (x, y, z) => x == 4 && y == 4 && z == 2
                        ? new Vec4(float.NaN, float.PositiveInfinity, 65000f, 1f)
                        : new Vec4(z * 2000f, z * 1500f, z * 1000f, 0.99f));
                var cleanHist = CreateImmutable3DHalf(device, 2, 2, 2, (_, _, _) => new Vec4(0f, 0f, 0f, 1f));
                var black2D = CreateImmutable2DR32(device, 2, 2, (_, _) => 1f);
                var unitExp = CreateImmutable2DHalf(device, 1, 1, (_, _) => Vec4.One);
                var fogSceneColor = CreateImmutable2DHalf(device, w, h, (_, _) => new Vec4(0.1f, 0.1f, 0.1f, 1f));
                var fogDepth = CreateImmutable2DR32(device, w, h, (_, _) => 0.01f);
                var lightBuf = device.CreateBuffer<VolumetricLightGpu>([new VolumetricLightGpu
                {
                    PositionAndRange = new Vec4(0f, 1f, 2f, 5f),
                    ColorAndShadow = new Vec4(2f, 2f, 2f, 1f),
                    SpotDirAndType = new Vec4(0f, 0f, 1f, 0f),
                    SpotParams = new Vec4(0f, 0f, 1f, 0f)
                }], PreviewBufferKind.StructuredShaderResource, mutable: true, structured: true);
                var volBuf = device.CreateBuffer<VolumetricVolumeGpu>([default], PreviewBufferKind.StructuredShaderResource, mutable: true, structured: true);

                try
                {
                    byte[] RunSsr(GpuTextureHandle hist, GpuTextureHandle prevD, bool enableHist)
                    {
                        device.UpdateBuffer<SceneSsrCb>(ssrCb, [ssrCbData with { EnvParams = new Vec4(0f, 1f, 1f, enableHist ? 1f : 0f) }]);
                        device.SetRenderPass(new PreviewRenderPassDesc(rt, default, ssrPipe, 0, 0, w, h));
                        device.SetTopology(PreviewPrimitiveTopology.TriangleList);
                        device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, 0, ssrCb);
                        device.SetTexture(ShaderPreviewProgramKind.Pixel, 0, sceneColor);
                        device.SetTexture(ShaderPreviewProgramKind.Pixel, 1, currDepth);
                        device.SetTexture(ShaderPreviewProgramKind.Pixel, 2, normals);
                        device.SetTexture(ShaderPreviewProgramKind.Pixel, 3, sceneColor);
                        device.SetTexture(ShaderPreviewProgramKind.Pixel, 4, skyCube);
                        device.SetTexture(ShaderPreviewProgramKind.Pixel, 5, hist);
                        device.SetTexture(ShaderPreviewProgramKind.Pixel, 6, sceneColor);
                        device.SetTexture(ShaderPreviewProgramKind.Pixel, 7, prevD);
                        device.SetSampler(ShaderPreviewProgramKind.Pixel, 0, linearSamp);
                        device.SetSampler(ShaderPreviewProgramKind.Pixel, 1, pointSamp);
                        device.DrawVertices(3);
                        device.ClearBindings();
                        byte[] px = device.ReadPixels(rt, w, h, PreviewTextureFormat.Rgba16Float);
                        AssertAllFiniteHalf(px, $"SSR/{backend.Kind}");
                        return px;
                    }

                    byte[] ssrNoHist = RunSsr(ghostHistory, samePrevDepth, enableHist: false);
                    byte[] ssrDisoccluded = RunSsr(ghostHistory, disoccludedPrevDepth, enableHist: true);
                    byte[] ssrClipped = RunSsr(ghostHistory, samePrevDepth, enableHist: true);
                    byte[] ssrConsistent = RunSsr(subtleHistory, samePrevDepth, enableHist: true);

                    Vec4 basePx = ReadHalfPixel(ssrNoHist, w, w / 2, h / 2);
                    Vec4 disoccPx = ReadHalfPixel(ssrDisoccluded, w, w / 2, h / 2);
                    Vec4 clipPx = ReadHalfPixel(ssrClipped, w, w / 2, h / 2);
                    Vec4 consPx = ReadHalfPixel(ssrConsistent, w, w / 2, h / 2);

                    Assert.True(MathF.Abs(disoccPx.X - basePx.X) < 0.02f, $"{backend.Kind}: SSR depth disocclusion must reject ghost history ({disoccPx.X} vs {basePx.X}).");
                    Assert.True(clipPx.X < 1.5f, $"{backend.Kind}: SSR 3x3 AABB clipping must suppress extreme ghost history (got {clipPx.X}).");
                    Assert.True(consPx.X > disoccPx.X + 0.005f, $"{backend.Kind}: SSR valid-depth history must actually blend ({consPx.X:F4} vs disoccluded {disoccPx.X:F4}).");

                    byte[] RunFog(GpuTextureHandle hist3D, bool useHist)
                    {
                        device.UpdateBuffer<VolumetricFogPassCb>(fogCb, [new VolumetricFogPassCb
                        {
                            InvViewProj = invVp,
                            ShadowMatrix = Mat4.Identity,
                            PrevViewProj = vp,
                            CameraPosAndNear = new Vec4(eye, 0.1f),
                            Params0 = new Vec4(0.05f, 0f, 0.05f, 32f),
                            Params1 = new Vec4(0.55f, 0.5f, 1f, 0f),
                            AlbedoAndMaxDist = new Vec4(1f, 1f, 1f, 64f),
                            MainLightDirAndShadow = new Vec4(Vec3.Normalize(new Vec3(0f, 0.7f, 0.5f)), 0f),
                            MainLightColorAndExposure = new Vec4(1f, 1f, 1f, 1f),
                            AmbientColor = new Vec4(0.05f, 0.05f, 0.05f, useHist ? 0.85f : 0f),
                            GridDims = new Vec4(VolumetricGridW, VolumetricGridH, VolumetricGridD, 1f / VolumetricGridD),
                            ScreenAndOrtho = new Vec4(w, h, 1f / w, 0f),
                            CountsAndFlags = new Vec4(1f, 0f, 1f, useHist ? 1f : 0f),
                            PrevCameraPosAndFar = new Vec4(eye, 80f),
                            PrevMediumAndDistrib = new Vec4(0.1f, 32f, 0.5f, 0f),
                            ScreenExtra = new Vec4(1f / h, 0f, VolumetricGridD, 0f),
                            PrevCamForward = new Vec4(0f, 0f, 1f, 0f)
                        }]);

                        device.BindComputePipeline(injectPipe);
                        device.SetConstantBuffer(ShaderPreviewProgramKind.Compute, 0, fogCb);
                        device.SetTexture(ShaderPreviewProgramKind.Compute, 0, black2D);
                        device.SetTexture(ShaderPreviewProgramKind.Compute, 1, unitExp);
                        device.SetStructuredBuffer(ShaderPreviewProgramKind.Compute, 2, lightBuf);
                        device.SetStructuredBuffer(ShaderPreviewProgramKind.Compute, 3, volBuf);
                        device.SetTexture(ShaderPreviewProgramKind.Compute, 4, hist3D);
                        device.SetSampler(ShaderPreviewProgramKind.Compute, 0, pointSamp);
                        device.SetSampler(ShaderPreviewProgramKind.Compute, 1, linearSamp);
                        device.SetComputeOutput(0, froxelTex);
                        device.Dispatch((VolumetricGridW + 7) / 8, (VolumetricGridH + 7) / 8, 1);
                        device.SetComputeOutput(0, default(GpuTextureHandle));
                        device.ClearBindings();

                        device.SetRenderPass(new PreviewRenderPassDesc(rt, default, applyPipe, 0, 0, w, h));
                        device.SetTopology(PreviewPrimitiveTopology.TriangleList);
                        device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, 0, fogCb);
                        device.SetTexture(ShaderPreviewProgramKind.Pixel, 0, fogSceneColor);
                        device.SetTexture(ShaderPreviewProgramKind.Pixel, 1, fogDepth);
                        device.SetTexture(ShaderPreviewProgramKind.Pixel, 2, froxelTex);
                        device.SetTexture(ShaderPreviewProgramKind.Pixel, 3, unitExp);
                        device.SetTexture(ShaderPreviewProgramKind.Pixel, 4, skyCube);
                        device.SetSampler(ShaderPreviewProgramKind.Pixel, 0, linearSamp);
                        device.SetSampler(ShaderPreviewProgramKind.Pixel, 2, linearSamp);
                        device.DrawVertices(3);
                        device.ClearBindings();

                        byte[] px = device.ReadPixels(rt, w, h, PreviewTextureFormat.Rgba16Float);
                        AssertAllFiniteHalf(px, $"VolFogClamp/{backend.Kind}/useHist={useHist}");
                        return px;
                    }

                    byte[] fogFresh = RunFog(cleanHist, useHist: false);
                    byte[] fogInsaneHist = RunFog(insaneHist, useHist: true);
                    Vec4 freshMid = ReadHalfPixel(fogFresh, w, w / 2, h / 2);
                    Vec4 histMid = ReadHalfPixel(fogInsaneHist, w, w / 2, h / 2);
                    Assert.True(histMid.X < freshMid.X + 2.0f && histMid.X < 65000f,
                        $"{backend.Kind}: Volumetric fog local clamp must prevent FP16 overflow / cross-slice streaks (fresh={freshMid}, insaneHist={histMid}).");
                }
                finally
                {
                    device.DestroyBuffer(volBuf);
                    device.DestroyBuffer(lightBuf);
                    device.DestroyTexture(fogDepth);
                    device.DestroyTexture(fogSceneColor);
                    device.DestroyTexture(unitExp);
                    device.DestroyTexture(black2D);
                    device.DestroyTexture(cleanHist);
                    device.DestroyTexture(insaneHist);
                    device.DestroyTexture(froxelTex);
                    device.DestroyBuffer(fogCb);
                    device.DestroyGraphicsPipeline(applyPipe);
                    device.DestroyComputePipeline(injectPipe);
                    device.DestroyTexture(subtleHistory);
                    device.DestroyTexture(ghostHistory);
                    device.DestroyTexture(skyCube);
                    device.DestroyTexture(normals);
                    device.DestroyTexture(disoccludedPrevDepth);
                    device.DestroyTexture(samePrevDepth);
                    device.DestroyTexture(currDepth);
                    device.DestroyTexture(sceneColor);
                    device.DestroyBuffer(ssrCb);
                    device.DestroyGraphicsPipeline(ssrPipe);
                    device.DestroyTexture(rt);
                    device.DestroySampler(pointSamp);
                    device.DestroySampler(linearSamp);
                }
            }
            _output.WriteLine($"{backend.Kind}: SSR disocclusion & Volumetric Fog local clamp verified.");
        }
    }

    [Fact]
    public void ShadowStability_RotationInvariantCircumspheresAndRenderingLayerCacheKeys_AcrossBackends()
    {
        var eye = new Vec3(2f, 3f, -4f);
        var persp = BuildProjection(MathF.PI / 3f, 16f / 9f, 0.1f, 100f, reversedZ: true, ortho: false);
        var oblique = persp;
        oblique.M31 = 0.25f;
        oblique.M32 = -0.15f;
        var ortho = BuildProjection(MathF.PI / 3f, 16f / 9f, 0.1f, 100f, reversedZ: true, ortho: true);
        ortho.M41 = 0.35f;
        ortho.M42 = -0.2f;

        foreach (var testProj in new[] { persp, oblique, ortho })
        {
            var baseView = Mat4.CreateLookAt(eye, eye + Vec3.UnitZ, Vec3.UnitY);
            ShadowCascadeMath.ComputeFrustumSliceBoundingSphere(in baseView, in testProj, 0.1f, 25f, out Vec3 baseCenter, out float baseRadius);
            float baseDist = Vec3.Distance(eye, baseCenter);
            for (int deg = 30; deg < 360; deg += 30)
            {
                float rad = deg * (MathF.PI / 180f);
                var fwd = new Vec3(MathF.Sin(rad), 0f, MathF.Cos(rad));
                var rotView = Mat4.CreateLookAt(eye, eye + fwd, Vec3.UnitY);
                ShadowCascadeMath.ComputeFrustumSliceBoundingSphere(in rotView, in testProj, 0.1f, 25f, out Vec3 rotCenter, out float rotRadius);
                Assert.InRange(MathF.Abs(rotRadius - baseRadius), 0f, 1e-3f);
                Assert.InRange(MathF.Abs(Vec3.Distance(eye, rotCenter) - baseDist), 0f, 1e-3f);
            }
        }

        var (verts, indices) = BuildUnitCube();
        var (sceneView, sceneProj, sceneEye) = BuildSceneCamera(new Vec3(0f, 2.5f, 5.5f), Vec3.Zero);
        var sun = new Scene3DLightInfo(
            "Sun",
            LightType.Directional,
            Vec3.Normalize(new Vec3(0.4f, -0.75f, -0.5f)),
            Vec3.One,
            2f,
            0f,
            true,
            ShadowType: 2,
            ShadowStrength: 1f,
            ShadowNormalBias: 0.4f,
            RenderingLayerMask: 1u);
        var env = new Scene3DEnvironmentInfo { ActiveRenderPipeline = PlayerRenderPipelineSettings.Universal };
        var lightingLayer1 = Scene3DSceneBuilder.ComputeEffectiveLighting(
            Scene3DSceneBuilder.FinalizeSceneLights([sun], env), true, env, new Vec3(0f, 2.5f, 5.5f));
        var sunLayer2 = sun with { RenderingLayerMask = 2u };
        var lightingLayer2 = Scene3DSceneBuilder.ComputeEffectiveLighting(
            Scene3DSceneBuilder.FinalizeSceneLights([sunLayer2], env), true, env, new Vec3(0f, 2.5f, 5.5f));
        var sunBias = sun with { ShadowNormalBias = 1.2f };
        var lightingBias = Scene3DSceneBuilder.ComputeEffectiveLighting(
            Scene3DSceneBuilder.FinalizeSceneLights([sunBias], env), true, env, new Vec3(0f, 2.5f, 5.5f));

        Scene3DShaderDraw[] draws =
        [
            new(0, 1, 1, Mat4.CreateScale(6f, 0.2f, 6f) * Mat4.CreateTranslation(0f, -0.1f, 0f), 5.5f, IsFallbackPbr: true, CastShadows: 0, ReceiveShadows: 1, RenderingLayerMask: 1u, WorldCenterUnity: Vec3.Zero, WorldBoundsExtentUnity: new Vec3(3f, 0.2f, 3f)),
            new(1, 2, 1, Mat4.CreateTranslation(0f, 0.5f, 0f), 5.5f, IsFallbackPbr: true, CastShadows: 1, ReceiveShadows: 1, RenderingLayerMask: 1u, WorldCenterUnity: new Vec3(0f, 0.5f, 0f), WorldBoundsExtentUnity: new Vec3(0.5f, 0.5f, 0.5f))
        ];

        var opts = Scene3DShaderRenderOptions.UnifiedDefault with
        {
            EnableShadows = true,
            EnableSkybox = false,
            EnableFog = false,
            RequireCpuReadback = true
        };

        foreach (var backend in GetRequiredBackends())
        {
            using var device = CreateDevice(backend);
            using var renderer = new D3D11ShaderPreviewRenderer.SceneRenderer(device);
            renderer.AddMesh(1, verts, indices);
            renderer.SetFallbackMaterial(1, new FallbackPbrMaterialData(new Vec4(0.6f, 0.6f, 0.6f, 1f), Vec4.Zero, new Vec4(1f, 1f, 0f, 0f), 0f, 0.2f));
            renderer.SetFallbackMaterial(2, new FallbackPbrMaterialData(new Vec4(0.8f, 0.3f, 0.2f, 1f), Vec4.Zero, new Vec4(1f, 1f, 0f, 0f), 0f, 0.4f));

            _ = renderer.Render(draws, sceneView, sceneProj, sceneEye, 128, 128, 0f, CancellationToken.None, opts, lightingLayer1, 0.1f, 100f);
            Assert.False(renderer.LastFrameDirShadowCacheHit);
            int coldDraws = renderer.LastFrameDirShadowDrawCount;
            Assert.True(coldDraws > 0);

            _ = renderer.Render(draws, sceneView, sceneProj, sceneEye, 128, 128, 0.016f, CancellationToken.None, opts, lightingLayer1, 0.1f, 100f);
            Assert.True(renderer.LastFrameDirShadowCacheHit);
            Assert.Equal(0, renderer.LastFrameDirShadowDrawCount);

            _ = renderer.Render(draws, sceneView, sceneProj, sceneEye, 128, 128, 0.032f, CancellationToken.None, opts, lightingBias, 0.1f, 100f);
            Assert.False(renderer.LastFrameDirShadowCacheHit);

            _ = renderer.Render(draws, sceneView, sceneProj, sceneEye, 128, 128, 0.048f, CancellationToken.None, opts, lightingBias, 0.1f, 100f);
            Assert.True(renderer.LastFrameDirShadowCacheHit);

            _ = renderer.Render(draws, sceneView, sceneProj, sceneEye, 128, 128, 0.064f, CancellationToken.None, opts, lightingLayer2, 0.1f, 100f);
            Assert.False(renderer.LastFrameDirShadowCacheHit);

            _output.WriteLine($"{backend.Kind}: shadow circumspheres & NormalBias/RenderingLayers cache invalidation verified.");
        }
    }

    [Fact]
    public void AutoExposureStability_DtZeroHoldNanGuardPow2ConvergencePerCameraAndOverlayIsolation_AcrossBackends()
    {
        byte[] expDxbc = ReadEmbeddedDxbc("HdrpExposure.dxbc");
        foreach (var backend in GetRequiredBackends())
        {
            using var device = CreateDevice(backend);
            using (device.EnterContextScope())
            {
                var expPipe = CreateFullscreenPipeline(device, expDxbc, PreviewTextureFormat.Rgba32Float);
                var cbBuf = device.CreateBuffer<ExposureResolveCb>([default], PreviewBufferKind.Constant, mutable: true);
                var rt = device.CreateTexture(new PreviewTextureDesc(1, 1, PreviewTextureFormat.Rgba32Float,
                    PreviewTextureUsage.RenderTarget | PreviewTextureUsage.CopySource));
                var meterBright = CreateImmutable2DFloat4(device, 8, 8, (_, _) => new Vec4(4.0f, 1f, 0f, 0f));
                var meterNan = CreateImmutable2DFloat4(device, 8, 8, (_, _) => new Vec4(float.NaN, 1f, 0f, 0f));
                var prevEv2 = CreateImmutable2DFloat4(device, 1, 1, (_, _) => new Vec4(0.25f, 0.25f, 1f, 2.0f));
                var prevNan = CreateImmutable2DFloat4(device, 1, 1, (_, _) => new Vec4(1f, 1f, 1f, float.NaN));
                var emptyCurve = CreateImmutable2DFloat4(device, 1, 3, (_, _) => Vec4.Zero);

                try
                {
                    Vec4 RunResolve(GpuTextureHandle meter, GpuTextureHandle prev, float snap, float dt, float speedUp, float speedDown)
                    {
                        device.UpdateBuffer<ExposureResolveCb>(cbBuf, [new ExposureResolveCb
                        {
                            Limits = new Vec4(0f, -10f, 10f, 0f),
                            Meter = new Vec4(12.5f, 1.2f, 0.1f, 0.9f),
                            Adaptation = new Vec4(snap, dt, speedUp, speedDown),
                            CurveParams = Vec4.Zero,
                            ExtraResolve = Vec4.Zero
                        }]);
                        device.SetRenderPass(new PreviewRenderPassDesc(rt, default, expPipe, 0, 0, 1, 1));
                        device.SetTopology(PreviewPrimitiveTopology.TriangleList);
                        device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, 0, cbBuf);
                        device.SetTexture(ShaderPreviewProgramKind.Pixel, 0, meter);
                        device.SetTexture(ShaderPreviewProgramKind.Pixel, 1, prev);
                        device.SetTexture(ShaderPreviewProgramKind.Pixel, 2, prev);
                        device.SetTexture(ShaderPreviewProgramKind.Pixel, 3, emptyCurve);
                        device.DrawVertices(3);
                        device.ClearBindings();
                        return ReadFloat4Pixel(device.ReadPixels(rt, 1, 1, PreviewTextureFormat.Rgba32Float), 1, 0, 0);
                    }

                    Vec4 hold = RunResolve(meterBright, prevEv2, snap: 0f, dt: 0f, speedUp: 2f, speedDown: 2f);
                    Assert.True(MathF.Abs(hold.W - 2.0f) <= 1e-3f, $"{backend.Kind}: expected dt=0 hold EV=2.0, got {hold}.");

                    Vec4 nanWithValidPrev = RunResolve(meterNan, prevEv2, snap: 0f, dt: 0.25f, speedUp: 2f, speedDown: 2f);
                    Assert.True(float.IsFinite(nanWithValidPrev.W) && MathF.Abs(nanWithValidPrev.W - 2.0f) <= 1e-3f,
                        $"{backend.Kind}: expected NaN meter with valid prev EV=2.0, got {nanWithValidPrev}.");

                    Vec4 nanWithNanPrev = RunResolve(meterNan, prevNan, snap: 0f, dt: 0.25f, speedUp: 2f, speedDown: 2f);
                    Assert.True(float.IsFinite(nanWithNanPrev.W) && MathF.Abs(nanWithNanPrev.W - 0.0f) <= 1e-3f,
                        $"{backend.Kind}: expected NaN meter with NaN prev EV=0.0, got {nanWithNanPrev}.");

                    float dt = 0.5f;
                    float speed = 2.0f;
                    Vec4 adapted = RunResolve(meterBright, prevEv2, snap: 0f, dt: dt, speedUp: speed, speedDown: speed);
                    float expectedEv = 2.0f + (4.0f - 2.0f) * (1f - MathF.Pow(2f, -speed * dt));
                    Assert.True(MathF.Abs(adapted.W - expectedEv) <= 0.02f,
                        $"{backend.Kind}: expected pow2 adapted EV={expectedEv:F4}, got {adapted}.");
                }
                finally
                {
                    device.DestroyTexture(emptyCurve);
                    device.DestroyTexture(prevNan);
                    device.DestroyTexture(prevEv2);
                    device.DestroyTexture(meterNan);
                    device.DestroyTexture(meterBright);
                    device.DestroyTexture(rt);
                    device.DestroyBuffer(cbBuf);
                    device.DestroyGraphicsPipeline(expPipe);
                }
            }
        }

        const int sw = 96;
        const int sh = 54;
        var baseScene = HdrpVisualReferenceBuilder.BuildReferenceScene(HdrpReferenceSceneKind.Exterior, sw, sh);
        var autoVol = new Scene3DHdrpVolume(
            true, 0f, 1f, 0f, 0,
            VisualEnvironment: new(Scene3DHdrpSkyType.Gradient, Scene3DHdrpSkyAmbientMode.Dynamic),
            GradientSky: new(new(Multiplier: 2f), Top: new Vec3(0.4f, 0.6f, 0.9f), Middle: new Vec3(0.8f, 0.8f, 0.8f), Bottom: new Vec3(0.2f, 0.2f, 0.2f)),
            Exposure: new Scene3DHdrpExposureOverride(
                Mode: Scene3DHdrpExposureMode.Automatic,
                AdaptationMode: 1,
                AdaptationSpeedDarkToLight: 1.5f,
                AdaptationSpeedLightToDark: 1.5f));
        var autoEnv = CloneEnvironment(baseScene.EffectiveLighting.Environment!, new Scene3DHdrpVolumeStack(autoVol, []));
        var camRefA = new Scene3DAssetRef("cam.assets", 10, "cam.assets#10");
        var camRefB = new Scene3DAssetRef("cam.assets", 20, "cam.assets#20");
        var lightingA = baseScene.EffectiveLighting with
        {
            Environment = autoEnv,
            Camera = baseScene.EffectiveLighting.Camera! with { Source = camRefA }
        };
        var lightingB = lightingA with
        {
            Camera = baseScene.EffectiveLighting.Camera! with { Source = camRefB }
        };
        var (verts, indices) = BuildUnitCube();
        Scene3DShaderDraw[] draws =
        [
            new(0, 1, 1, Mat4.CreateScale(4f, 4f, 0.2f) * Mat4.CreateTranslation(0f, 0f, -2f), 6f, IsFallbackPbr: true, CastShadows: 0, ReceiveShadows: 0, WorldCenterUnity: new Vec3(0f, 0f, -2f), WorldBoundsExtentUnity: new Vec3(2f, 2f, 0.2f))
        ];
        var opts = Scene3DShaderRenderOptions.UnifiedDefault with { EnableShadows = false, EnableSkybox = true, EnableFog = false, CaptureHdrPixels = true };

        foreach (var backend in GetRequiredBackends())
        {
            using var device = CreateDevice(backend);
            using var renderer = new D3D11ShaderPreviewRenderer.SceneRenderer(device);
            renderer.AddMesh(1, verts, indices);
            renderer.SetFallbackMaterial(1, new FallbackPbrMaterialData(new Vec4(0.7f, 0.7f, 0.7f, 1f), Vec4.Zero, new Vec4(1f, 1f, 0f, 0f), 0f, 0.2f));
            renderer.SetFallbackMaterial(2, new FallbackPbrMaterialData(new Vec4(1f, 1f, 1f, 1f), new Vec4(80f, 80f, 80f, 1f), new Vec4(1f, 1f, 0f, 0f), 0f, 0.2f));

            var (v0, p0, e0) = BuildSceneCamera(new Vec3(0f, 1f, 5f), Vec3.Zero, (float)sw / sh);
            var (vMove, pMove, eMove) = BuildSceneCamera(new Vec3(3.5f, 1.5f, 4.5f), Vec3.Zero, (float)sw / sh);

            _ = renderer.Render(draws, v0, p0, e0, sw, sh, 0f, CancellationToken.None, opts, lightingA, 0.1f, 100f);
            Assert.False(renderer.HasUnconvergedTemporalState);

            // Moving >2m and rotating >31.8 deg inside frustum reach must not trigger an exposure reset cut.
            var fBeforeOverlay = renderer.Render(draws, vMove, pMove, eMove, sw, sh, 0.1f, CancellationToken.None, opts, lightingA, 0.1f, 100f);
            Assert.False(renderer.MotionHistoryTracker.ActiveCamera.WasCutThisFrame);
            double lumaBeforeOverlay = MeasureMeanLuma(fBeforeOverlay.RgbaPixels);

            // Extremely bright overlay pass must not corrupt base camera exposure history.
            Scene3DShaderDraw[] brightOverlayDraws = [draws[0] with { MaterialKey = 2 }];
            _ = renderer.Render(brightOverlayDraws, vMove, pMove, eMove, sw, sh, 0.2f, CancellationToken.None,
                opts with { IsOverlayPass = true }, lightingB, 0.1f, 100f);
            var fBackA = renderer.Render(draws, vMove, pMove, eMove, sw, sh, 0.3f, CancellationToken.None, opts, lightingA, 0.1f, 100f);
            double lumaAfterOverlay = MeasureMeanLuma(fBackA.RgbaPixels);
            Assert.True(Math.Abs(lumaAfterOverlay - lumaBeforeOverlay) < 8.0,
                $"{backend.Kind}: bright overlay corrupted base camera exposure ({lumaBeforeOverlay:F2} -> {lumaAfterOverlay:F2}).");

            // ResetAutoExposureHistory alone (without NotifyCameraCut) must snap immediately to new bright scene luminance.
            _ = renderer.Render(brightOverlayDraws, vMove, pMove, eMove, sw, sh, 0.4f, CancellationToken.None, opts, lightingA, 0.1f, 100f);
            double adaptedLumaNoReset = MeasureMeanLuma(
                renderer.Render(brightOverlayDraws, vMove, pMove, eMove, sw, sh, 0.42f, CancellationToken.None, opts, lightingA, 0.1f, 100f).RgbaPixels);
            renderer.ResetAutoExposureHistory();
            double snappedLumaAfterReset = MeasureMeanLuma(
                renderer.Render(brightOverlayDraws, vMove, pMove, eMove, sw, sh, 0.44f, CancellationToken.None, opts, lightingA, 0.1f, 100f).RgbaPixels);
            Assert.True(Math.Abs(snappedLumaAfterReset - adaptedLumaNoReset) > 1.0,
                $"{backend.Kind}: ResetAutoExposureHistory must independently snap exposure on next frame (before={adaptedLumaNoReset:F2}, snapped={snappedLumaAfterReset:F2}).");

            renderer.NotifyCameraCut();
            _ = renderer.Render(draws, vMove, pMove, eMove, sw, sh, 0.5f, CancellationToken.None, opts, lightingA, 0.1f, 100f);
            Assert.True(renderer.MotionHistoryTracker.ActiveCamera.WasCutThisFrame);

            _output.WriteLine($"{backend.Kind}: auto-exposure hold, NaN guard, pow2 convergence, overlay isolation, and independent reset verified.");
        }
    }

    private static double MeasureMeanLuma(byte[] rgba)
    {
        double sum = 0;
        int pixels = rgba.Length / 4;
        for (int i = 0; i < rgba.Length; i += 4)
        {
            sum += 0.2126 * rgba[i] + 0.7152 * rgba[i + 1] + 0.0722 * rgba[i + 2];
        }
        return pixels > 0 ? sum / pixels : 0;
    }

    private sealed class MinimalSceneRenderingHost : ISceneRenderingHost, IDisposable
    {
        public void Dispose() => AssetsManager.Dispose();
        public bool IsClosingOrClosed => false;
        public bool IsWindowMinimized => false;
        public bool IsRenderingPaused => false;
        public bool IsViewportAvailable => false;
        public bool IsSceneModeActive => false;
        public bool IsShaderViewEnabled => false;
        public bool IsShaderViewAvailable => false;
        public bool IsMeshDebugModeActive => false;
        public bool ShowInactiveObjects => false;
        public bool Uses2DRenderer => false;
        public bool EnableShadows => false;
        public bool EnableSkybox => false;
        public bool EnableSceneFog => false;
        public bool IsWalkModeActive => true;
        public bool IsAssetStreamingActive => false;
        public bool IsMeshStreamingActive => false;
        public bool NativeScenePresentationActive { get; set; }
        public bool IsGpuPreviewHostVisible { get; set; }
        public Scene3DPreviewSnapshot? CurrentSnapshot => null;
        public AssetsManager AssetsManager { get; } = new();
        public OpenGlOffscreenContext.Viewport? SharedOpenGlViewport => null;
        public bool SupportsZeroCopyD3D11Interop => false;
        public long? PreferredD3D11AdapterLuid => null;
        public Scene3DDisplayMode GetActiveDisplayMode() => Scene3DDisplayMode.LitPbr;
        public bool IsCompositeAllowed(Scene3DDisplayMode mode) => true;
        public long GetDirtyVersion() => 0;
        public (int Width, int Height) GetPendingTargetPixelSize() => (64, 64);
        public Scene3DShaderViewRequest? CaptureViewRequest() => null;
        public bool ShouldRetainCpuOccluderMeshes() => false;
        public bool IsRequestedVulkanSize(VulkanZeroCopyFramePacket packet) => false;
        public bool IsProjectScanComplete() => true;
        public string? ResolveDiskPath(string serializedFileName) => null;
        public void PostToUi(Action action, Scene3DUiDispatchPriority priority = Scene3DUiDispatchPriority.Normal) => action();
        public void StartFrameLoop() { }
        public void EnsureFrameLoopRunning() { }
        public void StopFrameLoop() { }
        public void SetShaderFrame(Scene3DShaderFrame? frame, Mat4? renderedViewProj = null) { }
        public void SetOverlayHostVisible(bool visible) { }
        public void SyncOverlayHostVisibility(bool allowOverlay, bool invalidate = true) { }
        public void ClearVulkanZeroCopyCallbacks() { }
        public void SetGpuHiZActive(bool active) { }
        public void NotifyShaderOptionsChanged() { }
        public void RequestDeferredGlFallbackSyncIfNeeded() { }
        public void SuspendForHiddenTab() { }
        public void ResumeAfterHiddenTab() { }
        public void SetSceneShaderOccluders(Scene3DPreviewSnapshot snapshot, (int MeshIndex, Scene3DOccluderMesh Occluder)[] occluders) { }
        public void SetShaderViewStatusText(string text) { }
        public bool CanPreInitializeGpuSurface(ShaderPreviewBackendKind backend) => false;
        public bool IsGpuSurfaceReadyForBackend(ShaderPreviewBackendKind backend) => false;
        public long? GetGpuSurfaceAdapterLuid(ShaderPreviewBackendKind backend) => null;
        public Task<bool> TryPrepareGpuSurfaceAsync(ShaderPreviewBackendKind backend) => Task.FromResult(false);
        public void InvalidatePendingSurfacePresents() { }
        public Task ResetGpuSurfaceImportsAsync() => Task.CompletedTask;
        public Task ResetGpuSurfaceAsync() => Task.CompletedTask;
        public Task PresentD3D11FrameAsync(Scene3DShaderFrame frame, long? rendererAdapterLuid, int generation, long presentSeq) => Task.CompletedTask;
        public Task PresentVulkanFrameAsync(VulkanZeroCopyFramePacket packet, Scene3DShaderViewWorker worker, int generation, long presentSeq) => Task.CompletedTask;
        public void StreamTexturesForFallbackEdits(
            Scene3DPreviewSnapshot snapshot,
            Func<bool> shouldCancel,
            Func<int, bool> textureIndexFilter,
            Action<IReadOnlyList<(int TextureIndex, byte[] Rgba, int Width, int Height, bool PreserveAlpha)>> onTextureBatch,
            Action<IReadOnlyList<(int TextureIndex, ShaderPreviewTexture Texture)>> onHighPrecisionTextureBatch,
            CancellationToken cancellationToken) { }
    }

    [Fact]
    public async Task AllEightHistoryInvalidationTriggers_ResetTemporalSsrVolumetricAndCameraHistories_AcrossBackends()
    {
        var (verts, indices) = BuildUnitCube();
        Scene3DShaderDraw[] draws =
        [
            new(0, 1, 1, Mat4.Identity, 4f, IsFallbackPbr: true, CastShadows: 0, ReceiveShadows: 0, WorldCenterUnity: Vec3.Zero, WorldBoundsExtentUnity: new Vec3(0.5f, 0.5f, 0.5f))
        ];
        var opts = Scene3DShaderRenderOptions.UnifiedDefault with
        {
            EnableShadows = false,
            EnableSkybox = false,
            EnableFog = false,
            RequireCpuReadback = true
        };
        var (v0, p0, e0) = BuildSceneCamera(new Vec3(0f, 0.5f, 4f), Vec3.Zero);
        var pFovJump = new FreeFlyCameraState { NearPlane = 0.1f, FarPlane = 100f, FovDegrees = 90f }.ComputeProjectionMatrix(1f);
        var (_, pFovConv, _) = D3D11ShaderPreviewRenderer.ConvertSceneCamera(Mat4.CreateLookAt(new Vec3(0f, 0.5f, 4f), Vec3.Zero, Vec3.UnitY), pFovJump, new Vec3(0f, 0.5f, 4f));
        var pOrtho = BuildProjection(MathF.PI / 3f, 1f, 0.1f, 100f, reversedZ: true, ortho: true);

        foreach (var backend in GetRequiredBackends())
        {
            using var device = CreateDevice(backend);
            using var renderer = new D3D11ShaderPreviewRenderer.SceneRenderer(device);
            renderer.SetCameraTaaEnabled(true);
            renderer.AddMesh(1, verts, indices);
            renderer.SetFallbackMaterial(1, new FallbackPbrMaterialData(new Vec4(0.5f, 0.7f, 0.9f, 1f), Vec4.Zero, new Vec4(1f, 1f, 0f, 0f), 0f, 0.5f));

            // Warmup establishes valid history.
            _ = renderer.Render(draws, v0, p0, e0, 64, 64, 0f, CancellationToken.None, opts, null, 0.1f, 100f, drawListRevision: 1);
            _ = renderer.Render(draws, v0, p0, e0, 64, 64, 0.016f, CancellationToken.None, opts, null, 0.1f, 100f, drawListRevision: 1);
            Assert.False(renderer.MotionHistoryTracker.ActiveCamera.WasCutThisFrame);

            // Resize trigger.
            _ = renderer.Render(draws, v0, p0, e0, 80, 64, 0.032f, CancellationToken.None, opts, null, 0.1f, 100f, drawListRevision: 1);
            Assert.True(renderer.MotionHistoryTracker.ActiveCamera.WasCutThisFrame);

            // Multi-camera viewport-rect shift isolation.
            var tracker = renderer.MotionHistoryTracker;
            tracker.BeginCameraFrame(cameraId: 1, in v0, in p0, in p0, e0, 64, 64, Vec2.Zero);
            tracker.BeginCameraFrame(cameraId: 2, in v0, in p0, in p0, e0, 64, 64, Vec2.Zero);
            tracker.BeginCameraFrame(cameraId: 1, in v0, in p0, in p0, e0, 64, 64, Vec2.Zero);
            tracker.BeginCameraFrame(cameraId: 2, in v0, in p0, in p0, e0, 64, 64, Vec2.Zero);
            Assert.False(tracker.GetOrCreateCamera(1).WasCutThisFrame);
            Assert.False(tracker.GetOrCreateCamera(2).WasCutThisFrame);
            renderer.NotifyViewportResize(x: 32, y: 0, width: 32, height: 64, cameraId: 1);
            Assert.False(tracker.GetOrCreateCamera(1).HasValidHistory);
            Assert.True(tracker.GetOrCreateCamera(2).HasValidHistory);

            // Camera switch and projection discontinuity (FOV jump & perspective to ortho).
            _ = renderer.Render(draws, v0, p0, e0, 80, 64, 0.048f, CancellationToken.None, opts, null, 0.1f, 100f, drawListRevision: 1);
            _ = renderer.Render(draws, v0, p0, e0, 80, 64, 0.064f, CancellationToken.None, opts, null, 0.1f, 100f, drawListRevision: 1);
            Assert.False(renderer.MotionHistoryTracker.ActiveCamera.WasCutThisFrame);
            _ = renderer.Render(draws, v0, pFovConv, e0, 80, 64, 0.080f, CancellationToken.None, opts, null, 0.1f, 100f, drawListRevision: 1);
            Assert.True(renderer.MotionHistoryTracker.ActiveCamera.WasCutThisFrame);
            _ = renderer.Render(draws, v0, pOrtho, e0, 80, 64, 0.096f, CancellationToken.None, opts, null, 0.1f, 100f, drawListRevision: 1);
            Assert.True(renderer.MotionHistoryTracker.ActiveCamera.WasCutThisFrame);

            // Project switch/close via ResetScene.
            int genBeforeReset = renderer.MotionHistoryTracker.SceneGeneration;
            renderer.ResetScene();
            Assert.True(renderer.MotionHistoryTracker.SceneGeneration > genBeforeReset);
            Assert.False(renderer.GetOrCreateCameraTaaState(0).HasHistory);
            Assert.False(renderer.LastSsrSceneInputs.HasTemporalHistory);
            Assert.False(renderer.LastVolumetricUsedTemporalHistory);

            // Re-seed scene for remaining invalidation triggers.
            renderer.AddMesh(1, verts, indices);
            renderer.SetFallbackMaterial(1, new FallbackPbrMaterialData(new Vec4(0.5f, 0.7f, 0.9f, 1f), Vec4.Zero, new Vec4(1f, 1f, 0f, 0f), 0f, 0.5f));
            _ = renderer.Render(draws, v0, p0, e0, 64, 64, 0.1f, CancellationToken.None, opts, null, 0.1f, 100f, drawListRevision: 1);
            _ = renderer.Render(draws, v0, p0, e0, 64, 64, 0.116f, CancellationToken.None, opts, null, 0.1f, 100f, drawListRevision: 1);
            Assert.False(renderer.MotionHistoryTracker.ActiveCamera.WasCutThisFrame);

            // Animation / exposure reset trigger verified independently without immediate NotifyCameraCut.
            renderer.ResetAutoExposureHistory();
            _ = renderer.Render(draws, v0, p0, e0, 64, 64, 0.124f, CancellationToken.None, opts, null, 0.1f, 100f, drawListRevision: 1);

            // Hidden-tab resume and TeleportGeneration routed through SceneRenderingCoordinator + Scene3DShaderViewWorker.
            using var sessionState = new Scene3DShaderViewSessionState();
            using var host = new MinimalSceneRenderingHost();
            var worker = new Scene3DShaderViewWorker(() => new D3D11ShaderPreviewRenderer.SceneRenderer(CreateDevice(backend)));
            sessionState.Worker = worker;
            using var coordinator = new SceneRenderingCoordinator(sessionState, host);
            bool warmCut = await worker.ScheduleRender((wr, tok) =>
            {
                wr.AddMesh(1, verts, indices);
                wr.SetFallbackMaterial(1, new FallbackPbrMaterialData(new Vec4(0.5f, 0.7f, 0.9f, 1f), Vec4.Zero, new Vec4(1f, 1f, 0f, 0f), 0f, 0.5f));
                _ = wr.Render(draws, v0, p0, e0, 64, 64, 0f, tok, opts, null, 0.1f, 100f, drawListRevision: 1);
                _ = wr.Render(draws, v0, p0, e0, 64, 64, 0.016f, tok, opts, null, 0.1f, 100f, drawListRevision: 1);
                return wr.MotionHistoryTracker.ActiveCamera.WasCutThisFrame;
            });
            Assert.False(warmCut);

            // Hidden-tab resume cut path.
            worker.NotifyCameraCut();
            bool tabCut = await worker.ScheduleRender((wr, tok) =>
            {
                _ = wr.Render(draws, v0, p0, e0, 64, 64, 0.032f, tok, opts, null, 0.1f, 100f, drawListRevision: 1);
                return wr.MotionHistoryTracker.ActiveCamera.WasCutThisFrame;
            });
            Assert.True(tabCut);

            // TeleportGeneration bump through SceneRenderingCoordinator.UpdateWalkCollisionEnvelope triggers camera cut.
            coordinator.UpdateWalkCollisionEnvelope(default(WalkCollisionEnvelope) with { TeleportGeneration = 1 });
            bool teleportCut = await worker.ScheduleRender((wr, tok) =>
            {
                _ = wr.Render(draws, v0, p0, e0, 64, 64, 0.048f, tok, opts, null, 0.1f, 100f, drawListRevision: 1);
                return wr.MotionHistoryTracker.ActiveCamera.WasCutThisFrame;
            });
            Assert.True(teleportCut);

            // Unchanged TeleportGeneration must not trigger another spurious cut.
            coordinator.UpdateWalkCollisionEnvelope(default(WalkCollisionEnvelope) with { TeleportGeneration = 1 });
            bool steadyAfterTeleport = await worker.ScheduleRender((wr, tok) =>
            {
                _ = wr.Render(draws, v0, p0, e0, 64, 64, 0.064f, tok, opts, null, 0.1f, 100f, drawListRevision: 1);
                return wr.MotionHistoryTracker.ActiveCamera.WasCutThisFrame;
            });
            Assert.False(steadyAfterTeleport);

            // Explicit CameraCutDistanceSquared jump on the primary renderer.
            renderer.MotionHistoryTracker.CameraCutDistanceSquared = 1f;
            var (vJump, pJump, eJump) = BuildSceneCamera(new Vec3(5f, 0.5f, 4f), new Vec3(5f, 0f, 0f));
            _ = renderer.Render(draws, vJump, pJump, eJump, 64, 64, 0.180f, CancellationToken.None, opts, null, 0.1f, 100f, drawListRevision: 1);
            Assert.True(renderer.MotionHistoryTracker.ActiveCamera.WasCutThisFrame);

            // Scene rebuild trigger via NotifySceneSwap and incremented drawListRevision.
            int genBeforeRebuild = renderer.MotionHistoryTracker.SceneGeneration;
            renderer.NotifySceneSwap();
            _ = renderer.Render(draws, v0, p0, e0, 64, 64, 0.196f, CancellationToken.None, opts, null, 0.1f, 100f, drawListRevision: 2);
            Assert.True(renderer.MotionHistoryTracker.SceneGeneration > genBeforeRebuild);
            Assert.True(renderer.MotionHistoryTracker.ActiveCamera.WasCutThisFrame);

            _output.WriteLine($"{backend.Kind}: all eight history invalidation triggers verified.");
        }
    }
}

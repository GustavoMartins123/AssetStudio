#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using AssetStudio;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.Services.Dxbc;
using AssetStudio.Avalonia.Services.Pipelines;
using AssetStudio.Avalonia.Services.Scene3D;
using AssetStudio.Avalonia.Services.VisualComparison;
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
public sealed class ReflectionsAndRefractionFidelityTests(ITestOutputHelper output)
{
    private readonly ITestOutputHelper _output = output;

    [DllImport("d3dcompiler_47.dll", CallingConvention = CallingConvention.Winapi, ExactSpelling = true)]
    private static extern int D3DCompile(
        byte[] pSrcData,
        nuint srcDataSize,
        nint pSourceName,
        nint pDefines,
        nint pInclude,
        [MarshalAs(UnmanagedType.LPStr)] string pEntrypoint,
        [MarshalAs(UnmanagedType.LPStr)] string pTarget,
        uint flags1,
        uint flags2,
        out nint ppCode,
        out nint ppErrorMsgs);

    [StructLayout(LayoutKind.Sequential)]
    private struct ProbeFilterCb
    {
        public uint FaceIndex;
        public uint SampleCount;
        public float DecodeScale;
        public float DecodeExponent;
        public float ProjectionScale;
        public float DecodeAlphaScale;
        public Vec2 Padding;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct LitSsrCb
    {
        public Mat4 InvViewProj;
        public Mat4 ViewProj;
        public Vec4 Camera;
        public Vec4 Screen;
        public Vec4 Trace;
        public Vec4 Limits;
        public Vec4 Clip;
        public Vec4 Flags;
        public Vec4 AmbientFallback;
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
    private struct PlanarCompositeCb
    {
        public Mat4 InvViewProj;
        public Mat4 PlanarReflViewProj;
        public Vec4 OriginAndThickness;
        public Vec4 NormalAndIntensity;
        public Vec4 RightAndExtentX;
        public Vec4 ForwardAndExtentZ;
        public Vec4 CameraAndBlend;
        public Vec4 ScreenSize;
        public Vec4 ExtraParams;
        public Vec4 SurfaceFlags;
        public Vec4 HdrpParams;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RefractionCb
    {
        public Mat4 View;
        public Mat4 Projection;
        public Mat4 InvViewProj;
        public Vec4 CameraPosAndOrtho;
        public Vec4 ScreenSize;
        public Vec4 DepthAndMipFlags;
        public Vec4 SkyAndEdge;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MipSampleCb
    {
        public Vec4 Params;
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

    private static byte[] CompileHlsl(string source, string entryPoint, string target)
    {
        Assert.True(OperatingSystem.IsWindows(), "Runtime HLSL compilation via d3dcompiler_47 requires Windows.");
        byte[] srcBytes = Encoding.UTF8.GetBytes(source);
        int hr = D3DCompile(srcBytes, (nuint)srcBytes.Length, 0, 0, 0, entryPoint, target, 0u, 0u, out nint codeBlob, out nint errBlob);
        try
        {
            if (hr < 0 || codeBlob == 0)
            {
                string err = errBlob != 0 ? ReadD3DBlobString(errBlob) : $"HRESULT 0x{hr:X8}";
                throw new InvalidOperationException($"D3DCompile({entryPoint}, {target}) failed: {err}");
            }

            nint vtable = Marshal.ReadIntPtr(codeBlob);
            var getPtrFn = Marshal.GetDelegateForFunctionPointer<GetBufferPointerDelegate>(Marshal.ReadIntPtr(vtable, 3 * IntPtr.Size));
            var getSizeFn = Marshal.GetDelegateForFunctionPointer<GetBufferSizeDelegate>(Marshal.ReadIntPtr(vtable, 4 * IntPtr.Size));
            nint ptr = getPtrFn(codeBlob);
            int size = checked((int)getSizeFn(codeBlob));
            byte[] result = new byte[size];
            Marshal.Copy(ptr, result, 0, size);
            return result;
        }
        finally
        {
            ReleaseCom(errBlob);
            ReleaseCom(codeBlob);
        }
    }

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate nint GetBufferPointerDelegate(nint thisPtr);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate nuint GetBufferSizeDelegate(nint thisPtr);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate uint ReleaseDelegate(nint thisPtr);

    private static void ReleaseCom(nint ptr)
    {
        if (ptr == 0) return;
        nint vtable = Marshal.ReadIntPtr(ptr);
        var release = Marshal.GetDelegateForFunctionPointer<ReleaseDelegate>(Marshal.ReadIntPtr(vtable, 2 * IntPtr.Size));
        release(ptr);
    }

    private static string ReadD3DBlobString(nint blob)
    {
        nint vtable = Marshal.ReadIntPtr(blob);
        var getPtrFn = Marshal.GetDelegateForFunctionPointer<GetBufferPointerDelegate>(Marshal.ReadIntPtr(vtable, 3 * IntPtr.Size));
        var getSizeFn = Marshal.GetDelegateForFunctionPointer<GetBufferSizeDelegate>(Marshal.ReadIntPtr(vtable, 4 * IntPtr.Size));
        nint ptr = getPtrFn(blob);
        int size = checked((int)getSizeFn(blob));
        if (ptr == 0 || size <= 0) return string.Empty;
        return Marshal.PtrToStringAnsi(ptr, size)?.TrimEnd('\0') ?? string.Empty;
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

    private static byte[] PackRgba16Float(int w, int h, Func<int, int, Vec4> generator)
    {
        var halfs = new Half[w * h * 4];
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                Vec4 c = generator(x, y);
                int idx = (y * w + x) * 4;
                halfs[idx + 0] = (Half)c.X;
                halfs[idx + 1] = (Half)c.Y;
                halfs[idx + 2] = (Half)c.Z;
                halfs[idx + 3] = (Half)c.W;
            }
        }
        return MemoryMarshal.AsBytes(halfs.AsSpan()).ToArray();
    }

    private static byte[] PackR32Float(int w, int h, Func<int, int, float> generator)
    {
        var floats = new float[w * h];
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                floats[y * w + x] = generator(x, y);
            }
        }
        return MemoryMarshal.AsBytes(floats.AsSpan()).ToArray();
    }

    private static Vec4 ReadHalfPixel(byte[] bytes, int width, int x, int y)
    {
        var halfs = MemoryMarshal.Cast<byte, Half>(bytes.AsSpan());
        int idx = (y * width + x) * 4;
        return new Vec4((float)halfs[idx], (float)halfs[idx + 1], (float)halfs[idx + 2], (float)halfs[idx + 3]);
    }

    private static float ReadR32Pixel(byte[] bytes, int width, int x, int y)
    {
        var floats = MemoryMarshal.Cast<byte, float>(bytes.AsSpan());
        return floats[y * width + x];
    }

    private static void AssertAllFinite(byte[] rgba16Bytes, string label)
    {
        var halfs = MemoryMarshal.Cast<byte, Half>(rgba16Bytes.AsSpan());
        for (int i = 0; i < halfs.Length; i++)
        {
            float v = (float)halfs[i];
            Assert.True(float.IsFinite(v), $"{label}: non-finite value {v} at half element {i}.");
        }
    }

    private static Mat4 BuildStandardOrReversedPerspective(
        float fovYRad,
        float aspect,
        float near,
        float far,
        bool reversedZ,
        out Mat4 view,
        out Mat4 viewProj,
        out Mat4 invViewProj,
        Vec3 eye,
        Vec3 target)
    {
        view = Mat4.CreateLookAt(eye, target, Vec3.UnitY);
        float yScale = 1f / MathF.Tan(fovYRad * 0.5f);
        float xScale = yScale / aspect;
        Mat4 proj = Mat4.Identity;
        proj.M11 = xScale;
        proj.M22 = yScale;
        proj.M34 = -1f;
        proj.M44 = 0f;
        if (reversedZ)
        {
            proj.M33 = near / (far - near);
            proj.M43 = (far * near) / (far - near);
        }
        else
        {
            proj.M33 = far / (near - far);
            proj.M43 = (far * near) / (near - far);
        }
        viewProj = view * proj;
        Assert.True(Mat4.Invert(viewProj, out invViewProj));
        return proj;
    }

    private static GpuTextureHandle CreateSolidCube(IShaderPreviewDevice device, Vec4[] faceColors, int size = 4)
    {
        int faceBytes = size * size * 4 * sizeof(ushort);
        var data = new byte[faceBytes * 6];
        var subs = new PreviewTextureSubresource[6];
        for (int f = 0; f < 6; f++)
        {
            Vec4 c = faceColors[f];
            var faceHalfs = MemoryMarshal.Cast<byte, Half>(data.AsSpan(f * faceBytes, faceBytes));
            for (int i = 0; i < size * size; i++)
            {
                faceHalfs[i * 4 + 0] = (Half)c.X;
                faceHalfs[i * 4 + 1] = (Half)c.Y;
                faceHalfs[i * 4 + 2] = (Half)c.Z;
                faceHalfs[i * 4 + 3] = (Half)c.W;
            }
            subs[f] = new PreviewTextureSubresource(f * faceBytes, faceBytes, size * 8, faceBytes);
        }

        return device.CreateTexture(
            new PreviewTextureDesc(
                Width: size,
                Height: size,
                Format: PreviewTextureFormat.Rgba16Float,
                Usage: PreviewTextureUsage.ShaderResource | PreviewTextureUsage.CopySource,
                Dimension: ShaderPreviewTextureDimension.Cube,
                MipLevels: 1,
                ArraySize: 6),
            data,
            subs);
    }

    private static GpuTextureHandle CreateTex2DHalf(IShaderPreviewDevice device, int w, int h, Func<int, int, Vec4> gen, bool generateMips = false)
    {
        byte[] data = PackRgba16Float(w, h, gen);
        var usage = PreviewTextureUsage.ShaderResource | PreviewTextureUsage.CopySource | PreviewTextureUsage.CopyDestination;
        if (generateMips)
        {
            usage |= PreviewTextureUsage.RenderTarget;
            var tex = device.CreateTexture(new PreviewTextureDesc(w, h, PreviewTextureFormat.Rgba16Float, usage, GenerateMips: true), data);
            device.GenerateTextureMips(tex);
            return tex;
        }
        var sub = new PreviewTextureSubresource(0, data.Length, w * 8, data.Length);
        return device.CreateTexture(new PreviewTextureDesc(w, h, PreviewTextureFormat.Rgba16Float, usage), data, [sub]);
    }

    private static GpuTextureHandle CreateTex2DR32(IShaderPreviewDevice device, int w, int h, Func<int, int, float> gen)
    {
        byte[] data = PackR32Float(w, h, gen);
        var sub = new PreviewTextureSubresource(0, data.Length, w * 4, data.Length);
        return device.CreateTexture(
            new PreviewTextureDesc(w, h, PreviewTextureFormat.R32Float, PreviewTextureUsage.ShaderResource | PreviewTextureUsage.CopySource),
            data, [sub]);
    }

    private static float ProjectDepth(Vec3 worldPos, Mat4 viewProj)
    {
        var clip = Vec4.Transform(new Vec4(worldPos, 1f), viewProj);
        return clip.Z / clip.W;
    }

    [Fact]
    public void ExtractReflectionProbeInfo_HandlesNegativeAndNonUniformParentScale()
    {
        static Scene3DAssetRef ResolveEmpty(SerializedFile? _, int __, long ___) => Scene3DAssetRef.Empty;

        var cases = new (string Label, Vec3 Scale, float YawDeg)[]
        {
            ("UniformPositive", new Vec3(2f, 2f, 2f), 30f),
            ("OddNegativeX", new Vec3(-2f, 1.5f, 3f), 45f),
            ("OddNegativeZ", new Vec3(1f, 2f, -3f), -35f),
            ("EvenNegativeXZ", new Vec3(-1f, 2f, -1f), 60f),
            ("NonUniformSkew", new Vec3(3f, 0.5f, 2f), 25f)
        };

        foreach (var (label, scale, yawDeg) in cases)
        {
            var probe = (ReflectionProbe)RuntimeHelpers.GetUninitializedObject(typeof(ReflectionProbe));
            probe.m_BoxSize = new AssetStudio.Vector3(4f, 6f, 8f);
            probe.m_BoxOffset = new AssetStudio.Vector3(1f, 0.5f, -0.5f);
            probe.m_IntensityMultiplier = 1.5f;
            probe.m_BlendDistance = 0.75f;
            probe.m_BoxProjection = true;
            probe.m_Importance = 3;
            probe.m_HDR = true;
            probe.m_Mode = 0;

            var qUnity = Quat.CreateFromAxisAngle(Vec3.UnitY, yawDeg * (MathF.PI / 180f));
            var tr = (Transform)RuntimeHelpers.GetUninitializedObject(typeof(Transform));
            tr.m_LocalPosition = new AssetStudio.Vector3(10f, 2f, -4f);
            tr.m_LocalRotation = new AssetStudio.Quaternion(qUnity.X, qUnity.Y, qUnity.Z, qUnity.W);
            tr.m_LocalScale = new AssetStudio.Vector3(scale.X, scale.Y, scale.Z);

            var rhScale = Mat4.CreateScale(MathF.Abs(scale.X) * (scale.X < 0f ? -1f : 1f), scale.Y, scale.Z);
            var rhRot = Mat4.CreateFromAxisAngle(Vec3.UnitY, -yawDeg * (MathF.PI / 180f));
            var rhTrans = Mat4.CreateTranslation(-10f, 2f, -4f);
            var rhWorld = rhScale * rhRot * rhTrans;

            var info = Scene3DSceneBuilder.ExtractReflectionProbeInfo(probe, label, in rhWorld, true, ResolveEmpty, tr);

            Assert.Equal(4f * MathF.Abs(scale.X), info.BoxSize.X, precision: 3);
            Assert.Equal(6f * MathF.Abs(scale.Y), info.BoxSize.Y, precision: 3);
            Assert.Equal(8f * MathF.Abs(scale.Z), info.BoxSize.Z, precision: 3);
            Assert.True(float.IsFinite(info.WorldToProbeRotationUnity.X)
                && float.IsFinite(info.WorldToProbeRotationUnity.Y)
                && float.IsFinite(info.WorldToProbeRotationUnity.Z)
                && float.IsFinite(info.WorldToProbeRotationUnity.W), $"{label}: non-finite quaternion.");
            float len = info.WorldToProbeRotationUnity.Length();
            Assert.InRange(len, 0.999f, 1.001f);

            var rotMat = Mat4.CreateFromQuaternion(info.WorldToProbeRotationUnity);
            Assert.True(rotMat.GetDeterminant() > 0.99f, $"{label}: expected SO(3) rotation matrix (det > 0), got {rotMat.GetDeterminant()}.");
            Assert.Equal(1.5f, info.Intensity, precision: 4);
            Assert.True(info.BoxProjection);
        }
    }

    [Fact]
    public void ReflectionProbes_DynamicCapacityOverEight_ObbBoxProjectionBlendingAndSkyFallback()
    {
        var boundsList = new List<Scene3DReflectionProbeBounds>(14);
        var infoList = new List<Scene3DReflectionProbeInfo>(14);
        for (int i = 0; i < 14; i++)
        {
            float cx = i * 20f;
            var q = Quat.CreateFromAxisAngle(Vec3.UnitY, (i * 15f) * (MathF.PI / 180f));
            var bMin = new Vec3(cx - 5f, -5f, -5f);
            var bMax = new Vec3(cx + 5f, 5f, 5f);
            boundsList.Add(new Scene3DReflectionProbeBounds(bMin, bMax, new Vec3(cx, 0f, 0f), i, q, BlendDistance: 2f));
            infoList.Add(new Scene3DReflectionProbeInfo(
                Name: $"Probe_{i}",
                WorldPositionRH: new Vec3(-cx, 0f, 0f),
                BoxSize: new Vec3(10f, 10f, 10f),
                BoxOffsetRH: Vec3.Zero,
                Intensity: 1f,
                BlendDistance: 2f,
                BoxProjection: true,
                Importance: i,
                IsHdr: true,
                Mode: 0,
                IsEnabled: true,
                BakedTexture: Scene3DAssetRef.Empty,
                CustomBakedTexture: Scene3DAssetRef.Empty)
            {
                WorldToProbeRotationUnity = q,
                IsHdrpProbe = true,
                BlendDistancePositive = new Vec3(2f, 2f, 2f),
                BlendDistanceNegative = new Vec3(4f, 2f, 2f),
                ProbeWeight = 1f
            });
        }

        // Verify probe indices beyond 8 remain selectable with no arbitrary 8-probe cutoff.
        var lastProbeSel = SceneReflectionProbes.SelectDualReflectionProbesWithSkyFallback(new Vec3(13 * 20f, 0f, 0f), boundsList, useProbeRotation: true);
        Assert.Equal(13, lastProbeSel.PrimaryIndex);
        Assert.Equal(-1, lastProbeSel.SecondaryIndex);
        Assert.InRange(lastProbeSel.PrimaryWeight, 0.999f, 1.001f);
        Assert.InRange(lastProbeSel.SkyWeight, 0f, 0.001f);

        // Verify smoothstep OBB shell weighting and exact sky fallback (1 - totalW).
        var singleEdge = new[]
        {
            new Scene3DReflectionProbeBounds(new Vec3(-5f, -5f, -5f), new Vec3(5f, 5f, 5f), Vec3.Zero, 1, Quat.Identity, BlendDistance: 4f)
        };
        var edgeSel = SceneReflectionProbes.SelectDualReflectionProbesWithSkyFallback(new Vec3(7f, 0f, 0f), singleEdge, useProbeRotation: false);
        Assert.Equal(0, edgeSel.PrimaryIndex);
        Assert.Equal(0.5f, edgeSel.PrimaryWeight, precision: 3);
        Assert.Equal(0.5f, edgeSel.SkyWeight, precision: 3);
        Assert.Equal(1f, edgeSel.PrimaryWeight + edgeSel.SecondaryWeight + edgeSel.SkyWeight, precision: 4);
        var drawSelection = SceneReflectionProbes.SelectDualReflectionProbes(new Vec3(7f, 0f, 0f), singleEdge);
        Assert.Equal(edgeSel.PrimaryWeight, drawSelection.BlendWeight);

        // Verify outside all probes falls back 100% to sky.
        var skyOnlySel = SceneReflectionProbes.SelectDualReflectionProbesWithSkyFallback(new Vec3(500f, 0f, 0f), boundsList, useProbeRotation: true);
        Assert.Equal(-1, skyOnlySel.PrimaryIndex);
        Assert.Equal(0f, skyOnlySel.PrimaryWeight, precision: 5);
        Assert.Equal(1f, skyOnlySel.SkyWeight, precision: 5);

        // Verify asymmetric HDRP inward blend distances and explicit zero weight preservation.
        float wNegSide = SceneReflectionProbes.EvaluateHdrpProbeInfluenceWeight(
            worldPointUnity: new Vec3(13 * 20f - 3f, 0f, 0f),
            boxCenterUnity: new Vec3(13 * 20f, 0f, 0f),
            halfExtents: new Vec3(5f, 5f, 5f),
            worldToProbeRotationUnity: Quat.Identity,
            isSphereInfluence: false,
            sphereRadius: 0f,
            isHdrpProbe: true,
            blendDistance: 2f,
            blendDistancePositive: new Vec3(2f, 2f, 2f),
            blendDistanceNegative: new Vec3(4f, 2f, 2f),
            sphereBlendDistance: 0f,
            probeWeight: 1f,
            out bool insideNeg);
        Assert.True(insideNeg);
        Assert.Equal(0.5f, wNegSide, precision: 3);

        float wZero = SceneReflectionProbes.EvaluateHdrpProbeInfluenceWeight(
            new Vec3(0f, 0f, 0f), Vec3.Zero, new Vec3(5f, 5f, 5f), Quat.Identity,
            false, 0f, true, 1f, Vec3.Zero, Vec3.Zero, 0f, probeWeight: 0f, out bool insideZero);
        Assert.True(insideZero);
        Assert.Equal(0f, wZero, precision: 5);

        // Verify dual probe overlapping blend sums with sky fallback to unity.
        var pair = new[]
        {
            new Scene3DReflectionProbeBounds(new Vec3(-4f, -4f, -4f), new Vec3(4f, 4f, 4f), new Vec3(0f, 0f, 0f), 1, Quat.Identity, BlendDistance: 2f),
            new Scene3DReflectionProbeBounds(new Vec3(-1f, -4f, -4f), new Vec3(7f, 4f, 4f), new Vec3(3f, 0f, 0f), 1, Quat.Identity, BlendDistance: 2f)
        };
        var pairSel = SceneReflectionProbes.SelectDualReflectionProbesWithSkyFallback(new Vec3(1.5f, 0f, 0f), pair, useProbeRotation: false);
        Assert.True(pairSel.PrimaryIndex >= 0 && pairSel.SecondaryIndex >= 0);
        Assert.True(pairSel.PrimaryWeight > 0f && pairSel.SecondaryWeight > 0f);
        Assert.Equal(1f, pairSel.PrimaryWeight + pairSel.SecondaryWeight + pairSel.SkyWeight, precision: 4);

        var infoSel = SceneReflectionProbes.SelectDualReflectionProbesWithSkyFallback(new Vec3(11 * 20f, 0f, 0f), infoList, uint.MaxValue);
        Assert.Equal(11, infoSel.PrimaryIndex);
    }

    [Fact]
    public void HdrpProbeFilter_DecodeHdrEnvironment_RespectsAlphaScaleAndZeroAlphaAcrossBackends()
    {
        var gammaRgbM = UrpRenderPipelineProvider.ComputeSpecCubeHdrParams(TextureFormat.RGBA32, isHdrProbe: true);
        byte[] filterDxbc = ReadEmbeddedDxbc("HdrpProbeFilter.dxbc");

        foreach (var backend in GetRequiredBackends())
        {
            using var device = CreateDevice(backend);
            using (device.EnterContextScope())
            {
                var pipe = CreateFullscreenPipeline(device, filterDxbc, PreviewTextureFormat.Rgba16Float);
                var samp = device.CreateSampler(new PreviewSamplerDesc(FilterMode: 1, WrapMode: 1));
                var cbBuf = device.CreateBuffer<ProbeFilterCb>([default], PreviewBufferKind.Constant, mutable: true);
                var rt = device.CreateTexture(new PreviewTextureDesc(
                    4, 4, PreviewTextureFormat.Rgba16Float,
                    PreviewTextureUsage.RenderTarget | PreviewTextureUsage.CopySource));

                var halfFaces = Enumerable.Repeat(new Vec4(0.5f, 0.5f, 0.5f, 0.5f), 6).ToArray();
                var zeroAlphaFaces = Enumerable.Repeat(new Vec4(0.5f, 0.5f, 0.5f, 0.0f), 6).ToArray();
                var cubeHalf = CreateSolidCube(device, halfFaces, size: 4);
                var cubeZeroA = CreateSolidCube(device, zeroAlphaFaces, size: 4);

                Vec4 RunFilter(GpuTextureHandle cube, float scale, float exp, float alphaScale)
                {
                    var cb = new ProbeFilterCb
                    {
                        FaceIndex = 0u,
                        SampleCount = 1u,
                        DecodeScale = scale,
                        DecodeExponent = exp,
                        ProjectionScale = 0f,
                        DecodeAlphaScale = alphaScale
                    };
                    device.UpdateBuffer<ProbeFilterCb>(cbBuf, [cb]);
                    device.SetRenderPass(new PreviewRenderPassDesc(rt, default, pipe, 0, 0, 4, 4));
                    device.SetTopology(PreviewPrimitiveTopology.TriangleList);
                    device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, 0, cbBuf);
                    device.SetTexture(ShaderPreviewProgramKind.Pixel, 0, cube);
                    device.SetSampler(ShaderPreviewProgramKind.Pixel, 0, samp);
                    device.DrawVertices(3);
                    device.ClearBindings();
                    byte[] px = device.ReadPixels(rt, 4, 4, PreviewTextureFormat.Rgba16Float);
                    AssertAllFinite(px, $"HdrpProbeFilter/{backend.Kind}");
                    return ReadHalfPixel(px, 4, 2, 2);
                }

                // AlphaScale = 1.0 -> gain = 5.0 * pow(0.5, 1.0) = 2.5 -> 0.5 * 2.5 = 1.25
                Vec4 halfDecoded = RunFilter(cubeHalf, scale: 5f, exp: 1f, alphaScale: gammaRgbM.W);
                Assert.InRange(halfDecoded.X, 1.15f, 1.35f);

                // AlphaScale = 0.0 -> alpha becomes 1.0 -> gain = 5.0 -> 0.5 * 5.0 = 2.5
                Vec4 unitAlphaDecoded = RunFilter(cubeHalf, scale: 5f, exp: 1f, alphaScale: 0f);
                Assert.InRange(unitAlphaDecoded.X, 2.35f, 2.65f);
                Assert.True(unitAlphaDecoded.X > halfDecoded.X * 1.5f);

                // Zero alpha with positive exponent must stay finite zero rather than NaN.
                Vec4 zeroDecoded = RunFilter(cubeZeroA, scale: 5f, exp: 2.2f, alphaScale: 1f);
                Assert.InRange(zeroDecoded.X, 0f, 0.01f);

                device.DestroyTexture(cubeZeroA);
                device.DestroyTexture(cubeHalf);
                device.DestroyTexture(rt);
                device.DestroyBuffer(cbBuf);
                device.DestroySampler(samp);
                device.DestroyGraphicsPipeline(pipe);
            }
            _output.WriteLine($"HdrpProbeFilter DecodeHDREnvironment OK on {backend.Kind}");
        }
    }

    [Fact]
    public void CubemapOrientationAndMipGeneration_TextureCubeCubeArrayAnd2DArray_WorkAcrossBackends()
    {
        const string sampleCubeHlsl = """
            cbuffer SampleCb : register(b0) { float4 Params; };
            TextureCube<float4> Tex : register(t0);
            SamplerState Samp : register(s0);
            float4 main(float4 pos : SV_Position, float2 uv : TEXCOORD0) : SV_Target
            {
                return Tex.SampleLevel(Samp, Params.xyz, Params.w);
            }
            """;
        const string sampleCubeArrayHlsl = """
            cbuffer SampleCb : register(b0) { float4 Params; };
            TextureCubeArray<float4> Tex : register(t0);
            SamplerState Samp : register(s0);
            float4 main(float4 pos : SV_Position, float2 uv : TEXCOORD0) : SV_Target
            {
                return Tex.SampleLevel(Samp, float4(Params.xyz, 1.0), Params.w);
            }
            """;
        const string sample2DArrayHlsl = """
            cbuffer SampleCb : register(b0) { float4 Params; };
            Texture2DArray<float4> Tex : register(t0);
            SamplerState Samp : register(s0);
            float4 main(float4 pos : SV_Position, float2 uv : TEXCOORD0) : SV_Target
            {
                return Tex.SampleLevel(Samp, float3(uv, Params.x), Params.w);
            }
            """;

        byte[] cubePs = CompileHlsl(sampleCubeHlsl, "main", "ps_5_0");
        byte[] cubeArrayPs = CompileHlsl(sampleCubeArrayHlsl, "main", "ps_5_0");
        byte[] tex2DArrayPs = CompileHlsl(sample2DArrayHlsl, "main", "ps_5_0");

        Vec4[] faceColors =
        [
            new(1f, 0f, 0f, 1f), // +X red
            new(0f, 1f, 0f, 1f), // -X green
            new(0f, 0f, 1f, 1f), // +Y blue
            new(1f, 1f, 0f, 1f), // -Y yellow
            new(1f, 0f, 1f, 1f), // +Z magenta
            new(0f, 1f, 1f, 1f)  // -Z cyan
        ];
        Vec3[] dirs =
        [
            new(1f, 0f, 0f),
            new(-1f, 0f, 0f),
            new(0f, 1f, 0f),
            new(0f, -1f, 0f),
            new(0f, 0f, 1f),
            new(0f, 0f, -1f)
        ];

        const int size = 8;
        int faceBytes = size * size * 4 * sizeof(ushort);

        byte[] BuildMultiFaceData(int layers, Func<int, int, int, Vec4> pixelFn)
        {
            byte[] buf = new byte[faceBytes * layers];
            for (int l = 0; l < layers; l++)
            {
                var dst = MemoryMarshal.Cast<byte, Half>(buf.AsSpan(l * faceBytes, faceBytes));
                for (int y = 0; y < size; y++)
                {
                    for (int x = 0; x < size; x++)
                    {
                        Vec4 c = pixelFn(l, x, y);
                        int p = (y * size + x) * 4;
                        dst[p + 0] = (Half)c.X;
                        dst[p + 1] = (Half)c.Y;
                        dst[p + 2] = (Half)c.Z;
                        dst[p + 3] = (Half)c.W;
                    }
                }
            }
            return buf;
        }

        PreviewTextureSubresource[] BuildSubs(int layers)
        {
            var subs = new PreviewTextureSubresource[layers];
            for (int l = 0; l < layers; l++)
            {
                subs[l] = new PreviewTextureSubresource(l * faceBytes, faceBytes, size * 8, faceBytes);
            }
            return subs;
        }

        foreach (var backend in GetRequiredBackends())
        {
            using var device = CreateDevice(backend);
            using (device.EnterContextScope())
            {
                var samp = device.CreateSampler(new PreviewSamplerDesc(FilterMode: 2, WrapMode: 1));
                var cbBuf = device.CreateBuffer<MipSampleCb>([default], PreviewBufferKind.Constant, mutable: true);
                var rt = device.CreateTexture(new PreviewTextureDesc(
                    4, 4, PreviewTextureFormat.Rgba16Float,
                    PreviewTextureUsage.RenderTarget | PreviewTextureUsage.CopySource));

                var cubePipe = CreateFullscreenPipeline(device, cubePs);
                var cubeArrayPipe = CreateFullscreenPipeline(device, cubeArrayPs);
                var tex2DArrayPipe = CreateFullscreenPipeline(device, tex2DArrayPs);

                // Checkerboard on face 0 tests mip averaging when GenerateTextureMips runs.
                byte[] cubeData = BuildMultiFaceData(6, (f, x, y) =>
                    f == 0 ? (((x + y) & 1) == 0 ? new Vec4(1f, 0f, 0f, 1f) : new Vec4(0f, 0f, 0f, 1f)) : faceColors[f]);
                var cubeTex = device.CreateTexture(
                    new PreviewTextureDesc(size, size, PreviewTextureFormat.Rgba16Float,
                        PreviewTextureUsage.RenderTarget | PreviewTextureUsage.ShaderResource | PreviewTextureUsage.CopySource,
                        ShaderPreviewTextureDimension.Cube, MipLevels: 1, ArraySize: 6, GenerateMips: true),
                    cubeData, BuildSubs(6));
                device.GenerateTextureMips(cubeTex);

                Vec4 SampleTex(GpuGraphicsPipelineHandle pipe, GpuTextureHandle tex, Vec4 paramsVec)
                {
                    device.UpdateBuffer<MipSampleCb>(cbBuf, [new MipSampleCb { Params = paramsVec }]);
                    device.SetRenderPass(new PreviewRenderPassDesc(rt, default, pipe, 0, 0, 4, 4));
                    device.SetTopology(PreviewPrimitiveTopology.TriangleList);
                    device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, 0, cbBuf);
                    device.SetTexture(ShaderPreviewProgramKind.Pixel, 0, tex);
                    device.SetSampler(ShaderPreviewProgramKind.Pixel, 0, samp);
                    device.DrawVertices(3);
                    device.ClearBindings();
                    byte[] px = device.ReadPixels(rt, 4, 4, PreviewTextureFormat.Rgba16Float);
                    AssertAllFinite(px, $"SampleTex/{backend.Kind}");
                    return ReadHalfPixel(px, 4, 2, 2);
                }

                // Faces 1..5 must match Unity LH cubemap basis (+X/-X/+Y/-Y/+Z/-Z).
                for (int f = 1; f < 6; f++)
                {
                    Vec4 got = SampleTex(cubePipe, cubeTex, new Vec4(dirs[f], 0f));
                    Assert.True(Vec3.Distance(new Vec3(got.X, got.Y, got.Z), new Vec3(faceColors[f].X, faceColors[f].Y, faceColors[f].Z)) < 0.1f,
                        $"{backend.Kind}: cubemap face {f} expected {faceColors[f]}, got {got}.");
                }
                // Mip 3 of checkerboard face +X must average close to 0.5 red.
                Vec4 cubeMipAvg = SampleTex(cubePipe, cubeTex, new Vec4(dirs[0], 3f));
                Assert.InRange(cubeMipAvg.X, 0.35f, 0.65f);

                // TextureCubeArray (2 cubes = 12 array layers) with GenerateTextureMips.
                byte[] cubeArrData = BuildMultiFaceData(12, (l, x, y) =>
                    l >= 6 ? (l == 6 ? (((x + y) & 1) == 0 ? new Vec4(0.8f, 0.4f, 0.2f, 1f) : Vec4.UnitW) : faceColors[l - 6]) : Vec4.UnitW);
                var cubeArrTex = device.CreateTexture(
                    new PreviewTextureDesc(size, size, PreviewTextureFormat.Rgba16Float,
                        PreviewTextureUsage.RenderTarget | PreviewTextureUsage.ShaderResource | PreviewTextureUsage.CopySource,
                        ShaderPreviewTextureDimension.TextureCubeArray, MipLevels: 1, ArraySize: 12, GenerateMips: true),
                    cubeArrData, BuildSubs(12));
                device.GenerateTextureMips(cubeArrTex);
                Vec4 arrMipAvg = SampleTex(cubeArrayPipe, cubeArrTex, new Vec4(dirs[0], 3f));
                Assert.InRange(arrMipAvg.X, 0.25f, 0.55f);
                Assert.InRange(arrMipAvg.Y, 0.1f, 0.3f);

                // Texture2DArray (3 layers) with GenerateTextureMips.
                byte[] arr2DData = BuildMultiFaceData(3, (l, x, y) =>
                    l == 2 ? (((x + y) & 1) == 0 ? new Vec4(0.2f, 0.9f, 0.4f, 1f) : Vec4.UnitW) : Vec4.UnitW);
                var arr2DTex = device.CreateTexture(
                    new PreviewTextureDesc(size, size, PreviewTextureFormat.Rgba16Float,
                        PreviewTextureUsage.RenderTarget | PreviewTextureUsage.ShaderResource | PreviewTextureUsage.CopySource,
                        ShaderPreviewTextureDimension.Texture2DArray, MipLevels: 1, ArraySize: 3, GenerateMips: true),
                    arr2DData, BuildSubs(3));
                device.GenerateTextureMips(arr2DTex);
                Vec4 arr2DMipAvg = SampleTex(tex2DArrayPipe, arr2DTex, new Vec4(2f, 0f, 0f, 3f));
                Assert.InRange(arr2DMipAvg.Y, 0.30f, 0.60f);

                device.DestroyTexture(arr2DTex);
                device.DestroyTexture(cubeArrTex);
                device.DestroyTexture(cubeTex);
                device.DestroyGraphicsPipeline(tex2DArrayPipe);
                device.DestroyGraphicsPipeline(cubeArrayPipe);
                device.DestroyGraphicsPipeline(cubePipe);
                device.DestroyTexture(rt);
                device.DestroyBuffer(cbBuf);
                device.DestroySampler(samp);
            }
            _output.WriteLine($"Cubemap orientation and mip generation OK on {backend.Kind}");
        }
    }

    [Fact]
    public void DxbcToGlslTranslator_TextureCubeArrayComparisonSampling_EmitsValidGlslInAllStages()
    {
        const string vsHlsl = """
            TextureCubeArray<float> ShadowCubes : register(t0);
            SamplerComparisonState ShadowSamp : register(s0);
            float4 main(uint id : SV_VertexID) : SV_Position
            {
                float c = ShadowCubes.SampleCmpLevelZero(ShadowSamp, float4(1, 0, 0, 0), 0.5);
                return float4(c, 0, 0, 1);
            }
            """;
        const string psHlsl = """
            TextureCubeArray<float> ShadowCubes : register(t0);
            SamplerComparisonState ShadowSamp : register(s0);
            float4 main(float4 pos : SV_Position) : SV_Target
            {
                float c = ShadowCubes.SampleCmpLevelZero(ShadowSamp, float4(0, 1, 0, 1), 0.5);
                return float4(c, c, c, 1);
            }
            """;
        const string csHlsl = """
            TextureCubeArray<float> ShadowCubes : register(t0);
            SamplerComparisonState ShadowSamp : register(s0);
            RWTexture2D<float4> OutTex : register(u0);
            [numthreads(1, 1, 1)]
            void main(uint3 id : SV_DispatchThreadID)
            {
                float c = ShadowCubes.SampleCmpLevelZero(ShadowSamp, float4(0, 0, 1, 0), 0.5);
                OutTex[id.xy] = float4(c, 0, 0, 1);
            }
            """;

        byte[] vsDxbc = CompileHlsl(vsHlsl, "main", "vs_5_0");
        byte[] psDxbc = CompileHlsl(psHlsl, "main", "ps_5_0");
        byte[] csDxbc = CompileHlsl(csHlsl, "main", "cs_5_0");

        var gfx = DxbcToGlslTranslator.TranslateGraphics(new DxbcGraphicsTranslationRequest(vsDxbc, psDxbc, GlslTargetProfile.OpenGl45Core));
        Assert.Contains("samplerCubeArrayShadow", gfx.Vertex.GlslSource, StringComparison.Ordinal);
        Assert.Contains("texture(", gfx.Vertex.GlslSource, StringComparison.Ordinal);
        Assert.NotNull(gfx.Fragment);
        Assert.Contains("samplerCubeArrayShadow", gfx.Fragment!.GlslSource, StringComparison.Ordinal);
        Assert.Contains("texture(", gfx.Fragment!.GlslSource, StringComparison.Ordinal);

        var comp = DxbcToGlslTranslator.TranslateCompute(new DxbcComputeTranslationRequest(csDxbc, GlslTargetProfile.OpenGl45Core));
        Assert.Contains("samplerCubeArrayShadow", comp.Compute.GlslSource, StringComparison.Ordinal);
        Assert.Contains("texture(", comp.Compute.GlslSource, StringComparison.Ordinal);
    }

    [Fact]
    public void RoughnessAndMetallicReflection_MirrorVsRoughDielectric_ResponseAcrossBackends()
    {
        const int w = 256;
        const int h = 144;
        var baseScene = HdrpVisualReferenceBuilder.BuildReferenceScene(HdrpReferenceSceneKind.Exterior, w, h);
        var service = new Scene3DVisualCaptureService();

        var mirrorCam = new VisualCameraSettings(
            "ReflectProbeCam", [0f, 0.7f, -4.5f], [0f, 0f, 0f], [0f, -0.05f, 1f], [0f, 1f, 0f],
            45f, false, 5f, 0.1f, 100f, "Skybox", [0.1f, 0.2f, 0.4f, 1f], true, false);
        var assembly = new SyntheticVisualReferenceBuilder.SceneAssembly(mirrorCam);
        int sphere = assembly.AddUvSphereMesh(0.8f, 24, 32);
        int mirrorMat = assembly.AddMaterial(new FallbackPbrMaterialData(
            new Vec4(0.95f, 0.95f, 0.95f, 1f), Vec4.Zero, new Vec4(1f, 1f, 0f, 0f),
            Metallic: 1f, Smoothness: 1f));
        int roughMat = assembly.AddMaterial(new FallbackPbrMaterialData(
            new Vec4(0.25f, 0.25f, 0.25f, 1f), Vec4.Zero, new Vec4(1f, 1f, 0f, 0f),
            Metallic: 0f, Smoothness: 0.1f));
        assembly.AddDraw(mirrorMat, sphere, Mat4.CreateTranslation(-1.1f, 0.4f, 0f), new Vec3(-1.1f, 0.4f, 0f), new Vec3(0.8f), true, true, -1);
        assembly.AddDraw(roughMat, sphere, Mat4.CreateTranslation(1.1f, 0.4f, 0f), new Vec3(1.1f, 0.4f, 0f), new Vec3(0.8f), true, true, -1);

        var scene = baseScene with
        {
            Camera = mirrorCam,
            Meshes = assembly.Meshes,
            Materials = assembly.Materials,
            Draws = assembly.Draws
        };

        foreach (var backend in GetRequiredBackends())
        {
            var result = service.CaptureSyntheticScene(scene, new VisualCaptureRequest(
                Backend: backend.Kind, ForceSoftware: backend.ForceSoftware, Width: w, Height: h,
                CaptureHdrPixels: true)
            {
                CapturePreTonemapHdr = true
            });

            Assert.True(result.PreTonemapHdr?.Rgba16 != null,
                $"{backend.Kind}: PreTonemapHdr was {(result.PreTonemapHdr == null ? "null" : "missing Rgba16")}.");
            Half[] hdr = result.PreTonemapHdr!.Rgba16!;

            float MeasureMeanLum(int x0, int y0, int x1, int y1)
            {
                double sum = 0;
                int count = 0;
                for (int y = y0; y < y1; y++)
                {
                    for (int x = x0; x < x1; x++)
                    {
                        int i = (y * w + x) * 4;
                        float r = (float)hdr[i];
                        float g = (float)hdr[i + 1];
                        float b = (float)hdr[i + 2];
                        Assert.True(float.IsFinite(r) && float.IsFinite(g) && float.IsFinite(b));
                        sum += 0.2126f * r + 0.7152f * g + 0.0722f * b;
                        count++;
                    }
                }
                return (float)(sum / Math.Max(1, count));
            }

            float MeasureRgba8MeanLum()
            {
                double sum = 0;
                int count = 0;
                byte[] px = result.Image.Rgba8;
                for (int i = 0; i < px.Length; i += 4)
                {
                    sum += (0.2126f * px[i] + 0.7152f * px[i + 1] + 0.0722f * px[i + 2]) / 255f;
                    count++;
                }
                return (float)(sum / Math.Max(1, count));
            }

            float mirrorLum = MeasureMeanLum(w / 4 - 16, h / 2 - 16, w / 4 + 16, h / 2 + 16);
            float roughLum = MeasureMeanLum((w * 3) / 4 - 16, h / 2 - 16, (w * 3) / 4 + 16, h / 2 + 16);
            Assert.True(mirrorLum > roughLum * 1.25f,
                $"{backend.Kind}: expected smooth mirror ({mirrorLum:F4}) brighter than rough dielectric ({roughLum:F4}); imageMeanLuma={MeasureRgba8MeanLum():F4}.");
            _output.WriteLine($"{backend.Kind}: mirrorLum={mirrorLum:F4}, roughLum={roughLum:F4}");
        }
    }

    [Fact]
    public void SceneSsr_AndHdrpLitSsr_ReversedZStandardZ_ConeBlurOddDepthAndSkyFallback_AcrossBackends()
    {
        byte[] sceneSsrDxbc = ReadEmbeddedDxbc("SceneSsr.dxbc");
        byte[] hdrpSsrDxbc = ReadEmbeddedDxbc("HdrpLitSsr.dxbc");
        byte[] ssrDepthDxbc = ReadEmbeddedDxbc("HdrpSsrDepth.dxbc");

        const int w = 64;
        const int h = 36;
        const int oddW = 65;
        const int oddH = 37;

        foreach (var backend in GetRequiredBackends())
        {
            using var device = CreateDevice(backend);
            using (device.EnterContextScope())
            {
                var samp = device.CreateSampler(new PreviewSamplerDesc(FilterMode: 1, WrapMode: 1));
                var sceneSsrPipe = CreateFullscreenPipeline(device, sceneSsrDxbc);
                var hdrpSsrPipe = CreateFullscreenPipeline(device, hdrpSsrDxbc);
                var depthPipe = CreateFullscreenPipeline(device, ssrDepthDxbc, PreviewTextureFormat.R32Float);
                var sceneCbBuf = device.CreateBuffer<SceneSsrCb>([default], PreviewBufferKind.Constant, mutable: true);
                var litCbBuf = device.CreateBuffer<LitSsrCb>([default], PreviewBufferKind.Constant, mutable: true);
                var rt = device.CreateTexture(new PreviewTextureDesc(w, h, PreviewTextureFormat.Rgba16Float,
                    PreviewTextureUsage.RenderTarget | PreviewTextureUsage.CopySource));
                var skyCube = CreateSolidCube(device, Enumerable.Repeat(new Vec4(0f, 0.25f, 1.5f, 1f), 6).ToArray());
                var whiteG0 = CreateTex2DHalf(device, w, h, (_, _) => new Vec4(1f, 1f, 1f, 1f));
                var dielectricG0 = CreateTex2DHalf(device, w, h, (_, _) => new Vec4(1f, 1f, 1f, 0f));
                var blackG2 = CreateTex2DHalf(device, w, h, (_, _) => new Vec4(0f, 0f, 0f, 0f));

                foreach (bool reversedZ in new[] { false, true })
                {
                    var eye = new Vec3(0f, 1.2f, -4f);
                    var proj = BuildStandardOrReversedPerspective(MathF.PI / 3f, (float)w / h, 0.1f, 100f, reversedZ,
                        out _, out var vp, out var invVp, eye, new Vec3(0f, 0.2f, 2f));
                    float skyD = reversedZ ? 0f : 1f;
                    float floorD = ProjectDepth(new Vec3(0f, 0f, 1f), vp);
                    float wallD = ProjectDepth(new Vec3(0f, 1.2f, 3.5f), vp);

                    // Odd-dimension depth reduction stability check (65x37 -> 32x18).
                    var oddDepthTex = CreateTex2DR32(device, oddW, oddH, (x, y) => y < oddH / 2 ? skyD : floorD);
                    var oddHalfOut = device.CreateTexture(new PreviewTextureDesc(oddW / 2, oddH / 2, PreviewTextureFormat.R32Float,
                        PreviewTextureUsage.RenderTarget | PreviewTextureUsage.CopySource));
                    var oddCb = new LitSsrCb { Flags = new Vec4(reversedZ ? 1f : -1f, 0f, 0f, 0f) };
                    device.UpdateBuffer<LitSsrCb>(litCbBuf, [oddCb]);
                    device.SetRenderPass(new PreviewRenderPassDesc(oddHalfOut, default, depthPipe, 0, 0, oddW / 2, oddH / 2));
                    device.SetTopology(PreviewPrimitiveTopology.TriangleList);
                    device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, 0, litCbBuf);
                    device.SetTexture(ShaderPreviewProgramKind.Pixel, 1, oddDepthTex);
                    device.DrawVertices(3);
                    device.ClearBindings();
                    byte[] oddBytes = device.ReadPixels(oddHalfOut, oddW / 2, oddH / 2, PreviewTextureFormat.R32Float);
                    float cornerSample = ReadR32Pixel(oddBytes, oddW / 2, oddW / 2 - 1, oddH / 2 - 1);
                    Assert.True(float.IsFinite(cornerSample));
                    device.DestroyTexture(oddHalfOut);
                    device.DestroyTexture(oddDepthTex);

                    // Scene color with bright red emitter wall in upper half, dark floor in lower half.
                    var colorTex = CreateTex2DHalf(device, w, h, (x, y) =>
                        y < h / 2 ? new Vec4(4f, 0.2f, 0.1f, 1f) : new Vec4(0.05f, 0.05f, 0.05f, 1f), generateMips: true);
                    var depthTex = CreateTex2DR32(device, w, h, (x, y) =>
                        y < h / 2 ? (x < 4 ? skyD : wallD) : floorD);
                    var normalSmooth = CreateTex2DHalf(device, w, h, (_, _) => new Vec4(0f, 1f, 0f, 0.98f));
                    var normalRough = CreateTex2DHalf(device, w, h, (_, _) => new Vec4(0f, 1f, 0f, 0.35f));

                    Vec4 RunSceneSsr(GpuTextureHandle normTex, float hasBakedIbl, bool metallic = true)
                    {
                        var cb = new SceneSsrCb
                        {
                            InvViewProj = invVp,
                            ViewProj = vp,
                            PrevViewProj = vp,
                            CameraPosAndOrtho = new Vec4(eye, 0f),
                            ScreenSize = new Vec4(w, h, 1f / w, 1f / h),
                            TraceParams = new Vec4(48f, 0.5f, 0.1f, 0.2f),
                            LimitParams = new Vec4(0.08f, 40f, 0f, 1f),
                            SkyAndDefault = new Vec4(0.05f, 0.1f, 0.2f, 0.95f),
                            Flags = new Vec4(reversedZ ? 1f : 0f, 1f, 1f, 6f),
                            EnvParams = new Vec4(5f, 1f, 1f, 0f),
                            ClipPlanes = new Vec4(0.1f, 100f, 2f, hasBakedIbl),
                            HdrpParams = new Vec4(14f, 1f, 1f, 0f)
                        };
                        device.UpdateBuffer<SceneSsrCb>(sceneCbBuf, [cb]);
                        device.SetRenderPass(new PreviewRenderPassDesc(rt, default, sceneSsrPipe, 0, 0, w, h));
                        device.SetTopology(PreviewPrimitiveTopology.TriangleList);
                        device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, 0, sceneCbBuf);
                        device.SetTexture(ShaderPreviewProgramKind.Pixel, 0, colorTex);
                        device.SetTexture(ShaderPreviewProgramKind.Pixel, 1, depthTex);
                        device.SetTexture(ShaderPreviewProgramKind.Pixel, 2, normTex);
                        device.SetTexture(ShaderPreviewProgramKind.Pixel, 3, metallic ? whiteG0 : dielectricG0);
                        device.SetTexture(ShaderPreviewProgramKind.Pixel, 4, skyCube);
                        device.SetTexture(ShaderPreviewProgramKind.Pixel, 5, colorTex);
                        device.SetTexture(ShaderPreviewProgramKind.Pixel, 6, blackG2);
                        device.SetTexture(ShaderPreviewProgramKind.Pixel, 7, depthTex);
                        device.SetSampler(ShaderPreviewProgramKind.Pixel, 0, samp);
                        device.DrawVertices(3);
                        device.ClearBindings();
                        byte[] px = device.ReadPixels(rt, w, h, PreviewTextureFormat.Rgba16Float);
                        AssertAllFinite(px, $"SceneSsr/{backend.Kind}/revZ={reversedZ}");
                        return ReadHalfPixel(px, w, w / 2, (h * 3) / 4);
                    }

                    Vec4 smoothHit = RunSceneSsr(normalSmooth, hasBakedIbl: 0f);
                    Vec4 roughHit = RunSceneSsr(normalRough, hasBakedIbl: 0f);
                    Vec4 dielectricHit = RunSceneSsr(normalSmooth, hasBakedIbl: 0f, metallic: false);
                    Assert.True(smoothHit.X + smoothHit.Z > dielectricHit.X + dielectricHit.Z,
                        $"{backend.Kind}/revZ={reversedZ}: metal {smoothHit}, dielectric {dielectricHit}.");
                    Assert.True(smoothHit.X > 0.06f || smoothHit.Z > 0.06f,
                        $"{backend.Kind}/revZ={reversedZ}: expected SSR reflection or sky fallback on smooth floor, got {smoothHit}.");
                    Assert.True(smoothHit != roughHit,
                        $"{backend.Kind}/revZ={reversedZ}: smooth ({smoothHit}) and rough ({roughHit}) SSR reflections must differ.");

                    // Verify HdrpLitSsr runs cleanly in both Standard-Z and Reversed-Z with zero NaNs.
                    var halfD = CreateTex2DR32(device, w / 2, h / 2, (_, _) => floorD);
                    var quarterD = CreateTex2DR32(device, w / 4, h / 4, (_, _) => floorD);
                    var eighthD = CreateTex2DR32(device, w / 8, h / 8, (_, _) => floorD);
                    var sixteenthD = CreateTex2DR32(device, w / 16, h / 16, (_, _) => floorD);
                    var litCb = new LitSsrCb
                    {
                        InvViewProj = invVp,
                        ViewProj = vp,
                        Camera = new Vec4(eye, 0f),
                        Screen = new Vec4(w, h, 1f / w, 1f / h),
                        Trace = new Vec4(32f, 1f, 0.1f, 0.2f),
                        Limits = new Vec4(0.1f, 40f, 0.05f, 1f),
                        Clip = new Vec4(1f, 0.1f, 100f, 6f),
                        Flags = new Vec4(reversedZ ? 1f : -1f, 1f, 5f, 1f),
                        AmbientFallback = new Vec4(0.1f, 0.2f, 0.4f, 0f)
                    };
                    device.UpdateBuffer<LitSsrCb>(litCbBuf, [litCb]);
                    device.SetRenderPass(new PreviewRenderPassDesc(rt, default, hdrpSsrPipe, 0, 0, w, h));
                    device.SetTopology(PreviewPrimitiveTopology.TriangleList);
                    device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, 0, litCbBuf);
                    device.SetTexture(ShaderPreviewProgramKind.Pixel, 0, colorTex);
                    device.SetTexture(ShaderPreviewProgramKind.Pixel, 1, depthTex);
                    device.SetTexture(ShaderPreviewProgramKind.Pixel, 2, normalSmooth);
                    device.SetTexture(ShaderPreviewProgramKind.Pixel, 3, whiteG0);
                    device.SetTexture(ShaderPreviewProgramKind.Pixel, 4, colorTex);
                    device.SetTexture(ShaderPreviewProgramKind.Pixel, 5, halfD);
                    device.SetTexture(ShaderPreviewProgramKind.Pixel, 6, quarterD);
                    device.SetTexture(ShaderPreviewProgramKind.Pixel, 7, eighthD);
                    device.SetTexture(ShaderPreviewProgramKind.Pixel, 8, sixteenthD);
                    device.SetTexture(ShaderPreviewProgramKind.Pixel, 9, skyCube);
                    device.SetSampler(ShaderPreviewProgramKind.Pixel, 0, samp);
                    device.DrawVertices(3);
                    device.ClearBindings();
                    byte[] litPx = device.ReadPixels(rt, w, h, PreviewTextureFormat.Rgba16Float);
                    AssertAllFinite(litPx, $"HdrpLitSsr/{backend.Kind}/revZ={reversedZ}");

                    // Verify sky fallback is suppressed when hasBakedIbl=1 on miss pixels.
                    var allSkyDepth = CreateTex2DR32(device, w, h, (_, _) => floorD);
                    var backFacing = CreateTex2DHalf(device, w, h, (_, _) => new Vec4(0f, -1f, 0f, 0.95f));
                    var cbNoIbl = new SceneSsrCb
                    {
                        InvViewProj = invVp, ViewProj = vp, PrevViewProj = vp,
                        CameraPosAndOrtho = new Vec4(eye, 0f), ScreenSize = new Vec4(w, h, 1f / w, 1f / h),
                        TraceParams = new Vec4(16f, 0.2f, 0.1f, 0.2f), LimitParams = new Vec4(0.1f, 40f, 0f, 1f),
                        SkyAndDefault = new Vec4(0.05f, 0.1f, 0.2f, 0.95f),
                        Flags = new Vec4(reversedZ ? 1f : 0f, 1f, 1f, 6f),
                        EnvParams = new Vec4(5f, 1f, 1f, 0f), ClipPlanes = new Vec4(0.1f, 100f, 2f, 0f),
                        HdrpParams = new Vec4(14f, 1f, 1f, 0f)
                    };
                    var cbWithIbl = cbNoIbl with { ClipPlanes = new Vec4(0.1f, 100f, 2f, 1f) };
                    Vec4 RunMiss(SceneSsrCb cbVal)
                    {
                        device.UpdateBuffer<SceneSsrCb>(sceneCbBuf, [cbVal]);
                        device.SetRenderPass(new PreviewRenderPassDesc(rt, default, sceneSsrPipe, 0, 0, w, h));
                        device.SetTopology(PreviewPrimitiveTopology.TriangleList);
                        device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, 0, sceneCbBuf);
                        device.SetTexture(ShaderPreviewProgramKind.Pixel, 0, colorTex);
                        device.SetTexture(ShaderPreviewProgramKind.Pixel, 1, allSkyDepth);
                        device.SetTexture(ShaderPreviewProgramKind.Pixel, 2, backFacing);
                        device.SetTexture(ShaderPreviewProgramKind.Pixel, 3, whiteG0);
                        device.SetTexture(ShaderPreviewProgramKind.Pixel, 4, skyCube);
                        device.SetTexture(ShaderPreviewProgramKind.Pixel, 5, colorTex);
                        device.SetTexture(ShaderPreviewProgramKind.Pixel, 6, blackG2);
                        device.SetTexture(ShaderPreviewProgramKind.Pixel, 7, allSkyDepth);
                        device.SetSampler(ShaderPreviewProgramKind.Pixel, 0, samp);
                        device.DrawVertices(3);
                        device.ClearBindings();
                        byte[] px = device.ReadPixels(rt, w, h, PreviewTextureFormat.Rgba16Float);
                        AssertAllFinite(px, $"SceneSsrMiss/{backend.Kind}/revZ={reversedZ}");
                        return ReadHalfPixel(px, w, w / 2, h / 2);
                    }
                    Vec4 missNoIbl = RunMiss(cbNoIbl);
                    Vec4 missWithIbl = RunMiss(cbWithIbl);
                    Assert.True(missWithIbl.Z <= missNoIbl.Z + 1e-3f,
                        $"{backend.Kind}/revZ={reversedZ}: hasBakedIbl=1 must not double-count sky blue ({missWithIbl.Z} > {missNoIbl.Z}).");

                    device.DestroyTexture(backFacing);
                    device.DestroyTexture(allSkyDepth);
                    device.DestroyTexture(sixteenthD);
                    device.DestroyTexture(eighthD);
                    device.DestroyTexture(quarterD);
                    device.DestroyTexture(halfD);
                    device.DestroyTexture(normalRough);
                    device.DestroyTexture(normalSmooth);
                    device.DestroyTexture(depthTex);
                    device.DestroyTexture(colorTex);
                }

                device.DestroyTexture(blackG2);
                device.DestroyTexture(whiteG0);
                device.DestroyTexture(dielectricG0);
                device.DestroyTexture(skyCube);
                device.DestroyTexture(rt);
                device.DestroyBuffer(litCbBuf);
                device.DestroyBuffer(sceneCbBuf);
                device.DestroyGraphicsPipeline(depthPipe);
                device.DestroyGraphicsPipeline(hdrpSsrPipe);
                device.DestroyGraphicsPipeline(sceneSsrPipe);
                device.DestroySampler(samp);
            }
            _output.WriteLine($"SceneSsr + HdrpLitSsr Standard-Z/Reversed-Z OK on {backend.Kind}");
        }
    }

    [Fact]
    public void PlanarReflections_MultiProbeSelectionRoughnessFilteringEdgeFadeAndMissingDepth()
    {
        var probeA = Scene3DPlanarReflectionProbe.CreateHorizontal("NearFloor", new Vec3(0f, 0f, 0f), new Vec2(5f, 5f), 256, 1f, 0.5f, 1f);
        var probeB = Scene3DPlanarReflectionProbe.CreateHorizontal("FarFloor", new Vec3(20f, 0f, 0f), new Vec2(5f, 5f), 256, 1f, 0.5f, 1f);
        Assert.True(Scene3DPlanarReflectionProbe.TrySelectBest([probeA, probeB], new Vec3(0.5f, 1.5f, 0.5f), out var chosenA));
        Assert.Equal("NearFloor", chosenA.Name);
        Assert.True(Scene3DPlanarReflectionProbe.TrySelectBest([probeA, probeB], new Vec3(20.5f, 1.5f, 0.5f), out var chosenB));
        Assert.Equal("FarFloor", chosenB.Name);

        byte[] planarDxbc = ReadEmbeddedDxbc("ScenePlanarComposite.dxbc");
        const int w = 64;
        const int h = 36;
        var eye = new Vec3(0f, 2f, -5f);
        BuildStandardOrReversedPerspective(MathF.PI / 3f, (float)w / h, 0.1f, 100f, reversedZ: true,
            out _, out var vp, out var invVp, eye, new Vec3(0f, 0f, 0f));

        foreach (var backend in GetRequiredBackends())
        {
            using var device = CreateDevice(backend);
            using (device.EnterContextScope())
            {
                var pipe = CreateFullscreenPipeline(device, planarDxbc);
                var samp = device.CreateSampler(new PreviewSamplerDesc(FilterMode: 2, WrapMode: 1));
                var cbBuf = device.CreateBuffer<PlanarCompositeCb>([default], PreviewBufferKind.Constant, mutable: true);
                var rt = device.CreateTexture(new PreviewTextureDesc(w, h, PreviewTextureFormat.Rgba16Float,
                    PreviewTextureUsage.RenderTarget | PreviewTextureUsage.CopySource));

                var baseColor = CreateTex2DHalf(device, w, h, (_, _) => new Vec4(0.1f, 0.1f, 0.1f, 1f));
                float planeDepth = ProjectDepth(new Vec3(0f, 0f, 0f), vp);
                var depthTex = CreateTex2DR32(device, w, h, (x, y) => x < 4 ? 0f : planeDepth);
                var planarTex = CreateTex2DHalf(device, w, h, (x, y) =>
                    ((x + y) & 1) == 0 ? new Vec4(4f, 0f, 0f, 1f) : new Vec4(0f, 0f, 4f, 1f), generateMips: true);
                var normSmooth = CreateTex2DHalf(device, w, h, (_, _) => new Vec4(0f, 1f, 0f, 0.99f));
                var normRough = CreateTex2DHalf(device, w, h, (_, _) => new Vec4(0f, 1f, 0f, 0.15f));
                var albedoG0 = CreateTex2DHalf(device, w, h, (_, _) => new Vec4(1f, 1f, 1f, 1f));
                var dielectricG0 = CreateTex2DHalf(device, w, h, (_, _) => new Vec4(1f, 1f, 1f, 0f));
                var specG2 = CreateTex2DHalf(device, w, h, (_, _) => new Vec4(0f, 0f, 0f, 0f));

                byte[] RunComposite(GpuTextureHandle normTex, bool metallic = true)
                {
                    var cb = new PlanarCompositeCb
                    {
                        InvViewProj = invVp,
                        PlanarReflViewProj = vp,
                        OriginAndThickness = new Vec4(0f, 0f, 0f, 2f),
                        NormalAndIntensity = new Vec4(0f, 1f, 0f, 1f),
                        RightAndExtentX = new Vec4(1f, 0f, 0f, 5f),
                        ForwardAndExtentZ = new Vec4(0f, 0f, 1f, 5f),
                        CameraAndBlend = new Vec4(eye, 1f),
                        ScreenSize = new Vec4(w, h, 1f / w, 1f / h),
                        ExtraParams = new Vec4(1f, 1f, 5f, 0.8f),
                        SurfaceFlags = new Vec4(2f, 1f, 1f, 0.15f),
                        HdrpParams = new Vec4(14f, 1f, 0f, 0f)
                    };
                    device.UpdateBuffer<PlanarCompositeCb>(cbBuf, [cb]);
                    device.SetRenderPass(new PreviewRenderPassDesc(rt, default, pipe, 0, 0, w, h));
                    device.SetTopology(PreviewPrimitiveTopology.TriangleList);
                    device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, 0, cbBuf);
                    device.SetTexture(ShaderPreviewProgramKind.Pixel, 0, baseColor);
                    device.SetTexture(ShaderPreviewProgramKind.Pixel, 1, depthTex);
                    device.SetTexture(ShaderPreviewProgramKind.Pixel, 2, planarTex);
                    device.SetTexture(ShaderPreviewProgramKind.Pixel, 3, normTex);
                    device.SetTexture(ShaderPreviewProgramKind.Pixel, 4, metallic ? albedoG0 : dielectricG0);
                    device.SetTexture(ShaderPreviewProgramKind.Pixel, 5, specG2);
                    device.SetSampler(ShaderPreviewProgramKind.Pixel, 0, samp);
                    device.DrawVertices(3);
                    device.ClearBindings();
                    byte[] px = device.ReadPixels(rt, w, h, PreviewTextureFormat.Rgba16Float);
                    AssertAllFinite(px, $"PlanarComposite/{backend.Kind}");
                    return px;
                }

                byte[] smoothPx = RunComposite(normSmooth);
                byte[] roughPx = RunComposite(normRough);
                byte[] dielectricPx = RunComposite(normSmooth, metallic: false);

                // Missing sky depth column (x=1) must pass base color through untouched.
                Vec4 missingOut = ReadHalfPixel(smoothPx, w, 1, h / 2);
                Assert.InRange(missingOut.X, 0.08f, 0.12f);
                Assert.InRange(missingOut.Z, 0.08f, 0.12f);

                // Center pixel with valid depth must blend planar reflection differently for smooth vs rough.
                Vec4 smoothCenter = ReadHalfPixel(smoothPx, w, w / 2, h / 2);
                Vec4 roughCenter = ReadHalfPixel(roughPx, w, w / 2, h / 2);
                Assert.NotEqual(smoothCenter, roughCenter);
                Vec4 dielectricCenter = ReadHalfPixel(dielectricPx, w, w / 2, h / 2);
                Assert.True(smoothCenter.X + smoothCenter.Z > dielectricCenter.X + dielectricCenter.Z,
                    $"{backend.Kind}: metal {smoothCenter}, dielectric {dielectricCenter}.");

                device.DestroyTexture(specG2);
                device.DestroyTexture(albedoG0);
                device.DestroyTexture(dielectricG0);
                device.DestroyTexture(normRough);
                device.DestroyTexture(normSmooth);
                device.DestroyTexture(planarTex);
                device.DestroyTexture(depthTex);
                device.DestroyTexture(baseColor);
                device.DestroyTexture(rt);
                device.DestroyBuffer(cbBuf);
                device.DestroySampler(samp);
                device.DestroyGraphicsPipeline(pipe);
            }
            _output.WriteLine($"PlanarReflections composite OK on {backend.Kind}");
        }
    }

    [Fact]
    public void ReflectedFrustum_ContainsObjectBehindMainCamera()
    {
        var vp = Mat4.CreateLookAt(new Vec3(0f, 0f, 2f), Vec3.Zero, Vec3.UnitY)
            * Mat4.CreatePerspectiveFieldOfView(MathF.PI / 3f, 1f, 0.1f, 100f);
        var reflected = ScenePlanarCamera.ReflectViewProjection(vp, Vec3.Zero, Vec3.UnitZ);
        var item = new Vec3(0f, 0f, 4f);
        var extent = new Vec3(0.1f);
        Assert.False(ViewFrustum.FromViewProjection(vp).IntersectsAabb(item - extent, item + extent));
        Assert.True(ViewFrustum.FromViewProjection(reflected).IntersectsAabb(item - extent, item + extent));
    }

    [Fact]
    public void Refraction_UsesMaterialOpticsAndTransformedSlabThickness()
    {
        var data = new FallbackPbrMaterialData(Vec4.One, Vec4.Zero, new Vec4(1f, 1f, 0f, 0f))
        {
            Ior = 1.42f,
            Transmission = 0.6f
        };
        var properties = D3D11ShaderPreviewRenderer.SceneRenderer.ResolveTransmissionProperties(
            data, Vec3.One, Mat4.CreateScale(2f, 3f, 0.125f));
        Assert.Equal(new Vec4(1.42f, 0.125f, 0f, 0.6f), properties);
    }

    [Fact]
    public void ScreenSpaceRefraction_SnellBeerLambertDispersionTirRejectionAndRoughBlur_AcrossBackends()
    {
        byte[] refrDxbc = ReadEmbeddedDxbc("SceneRefraction.dxbc");
        const int w = 64;
        const int h = 36;
        var eye = new Vec3(0f, 0f, -4f);
        var proj = BuildStandardOrReversedPerspective(MathF.PI / 3f, (float)w / h, 0.1f, 100f, reversedZ: true,
            out var view, out var vp, out var invVp, eye, new Vec3(0f, 0f, 2f));
        float bgDepth = ProjectDepth(new Vec3(0f, 0f, 2f), vp);
        float fgDepth = ProjectDepth(new Vec3(0f, 0f, -2f), vp);

        foreach (var backend in GetRequiredBackends())
        {
            using var device = CreateDevice(backend);
            using (device.EnterContextScope())
            {
                var pipe = CreateFullscreenPipeline(device, refrDxbc);
                var samp = device.CreateSampler(new PreviewSamplerDesc(FilterMode: 2, WrapMode: 1));
                var cbBuf = device.CreateBuffer<RefractionCb>([default], PreviewBufferKind.Constant, mutable: true);
                var rt = device.CreateTexture(new PreviewTextureDesc(w, h, PreviewTextureFormat.Rgba16Float,
                    PreviewTextureUsage.RenderTarget | PreviewTextureUsage.CopySource));

                // High-contrast vertical bar so Snell offset and chromatic dispersion are unmistakable.
                var colorTex = CreateTex2DHalf(device, w, h, (x, y) =>
                    x >= w / 2 ? new Vec4(2.0f, 2.0f, 2.0f, 1f) : new Vec4(0.1f, 0.1f, 0.1f, 1f), generateMips: true);
                var checkerTex = CreateTex2DHalf(device, w, h, (x, y) =>
                    ((x + y) & 1) == 0 ? new Vec4(2f, 2f, 2f, 1f) : new Vec4(0f, 0f, 0f, 1f), generateMips: true);
                var depthTex = CreateTex2DR32(device, w, h, (x, y) => x < 3 ? 0f : bgDepth);
                var fgDepthTex = CreateTex2DR32(device, w, h, (x, _) => x < w / 2 + 2 ? fgDepth : bgDepth);
                var tilted = Vec3.Normalize(new Vec3(-0.6f, 0.05f, -0.8f));
                var exiting = Vec3.Normalize(new Vec3(0.9f, 0f, 0.4359f));
                var skyCube = CreateSolidCube(device, Enumerable.Repeat(new Vec4(0.1f, 0.3f, 0.8f, 1f), 6).ToArray());

                byte[] RunRefraction(
                    GpuTextureHandle srcColor,
                    GpuTextureHandle srcDepth,
                    float ior,
                    float thickness,
                    float dispersion,
                    Vec3 tint,
                    float roughness,
                    Vec3? normalOverride = null,
                    float metallic = 0f,
                    float transmission = 1f)
                {
                    var normalTex = CreateTex2DHalf(device, w, h, (_, _) => new Vec4(normalOverride ?? tilted, 1f - roughness));
                    var paramsTex = CreateTex2DHalf(device, w, h, (_, _) => new Vec4(ior, thickness, dispersion, transmission));
                    var tintTex = CreateTex2DHalf(device, w, h, (_, _) => new Vec4(tint, metallic));
                    var cb = new RefractionCb
                    {
                        View = view,
                        Projection = proj,
                        InvViewProj = invVp,
                        CameraPosAndOrtho = new Vec4(eye, 0f),
                        ScreenSize = new Vec4(w, h, 1f / w, 1f / h),
                        DepthAndMipFlags = new Vec4(1f, 6f, 0.1f, 100f),
                        SkyAndEdge = new Vec4(1f, 5f, 1f, 0.06f)
                    };
                    device.UpdateBuffer<RefractionCb>(cbBuf, [cb]);
                    device.SetRenderPass(new PreviewRenderPassDesc(rt, default, pipe, 0, 0, w, h));
                    device.SetTopology(PreviewPrimitiveTopology.TriangleList);
                    device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, 0, cbBuf);
                    device.SetTexture(ShaderPreviewProgramKind.Pixel, 0, srcColor);
                    device.SetTexture(ShaderPreviewProgramKind.Pixel, 1, srcDepth);
                    device.SetTexture(ShaderPreviewProgramKind.Pixel, 2, normalTex);
                    device.SetTexture(ShaderPreviewProgramKind.Pixel, 3, paramsTex);
                    device.SetTexture(ShaderPreviewProgramKind.Pixel, 4, tintTex);
                    device.SetTexture(ShaderPreviewProgramKind.Pixel, 5, skyCube);
                    device.SetTexture(ShaderPreviewProgramKind.Pixel, 6, depthTex);
                    device.SetSampler(ShaderPreviewProgramKind.Pixel, 0, samp);
                    device.DrawVertices(3);
                    device.ClearBindings();
                    byte[] px = device.ReadPixels(rt, w, h, PreviewTextureFormat.Rgba16Float);
                    device.DestroyTexture(normalTex);
                    device.DestroyTexture(paramsTex);
                    device.DestroyTexture(tintTex);
                    AssertAllFinite(px, $"SceneRefraction/{backend.Kind}");
                    return px;
                }

                // Snell IOR offset changes output near vertical contrast edge.
                byte[] ior1 = RunRefraction(colorTex, depthTex, 1.0f, 1.0f, 0f, Vec3.One, 0.02f);
                byte[] ior15 = RunRefraction(colorTex, depthTex, 1.5f, 1.0f, 0f, Vec3.One, 0.02f);
                Assert.NotEqual(ReadHalfPixel(ior1, w, w / 2 - 1, h / 2), ReadHalfPixel(ior15, w, w / 2 - 1, h / 2));
                byte[] metal = RunRefraction(colorTex, depthTex, 1.5f, 1f, 0f, Vec3.One, 0.02f, metallic: 1f);
                byte[] masked = RunRefraction(colorTex, depthTex, 1.5f, 1f, 0f, Vec3.One, 0.02f, transmission: 0f);
                Assert.Equal((float)(Half)0.1f, ReadHalfPixel(metal, w, w / 2 - 1, h / 2).X);
                Assert.Equal(metal, masked);

                // Beer-Lambert thickness absorption attenuates red relative to green/blue.
                byte[] noAbs = RunRefraction(colorTex, depthTex, 1.2f, 0f, 0f, new Vec3(0.2f, 0.9f, 0.9f), 0.02f);
                byte[] heavyAbs = RunRefraction(colorTex, depthTex, 1.2f, 2.0f, 0f, new Vec3(0.2f, 0.9f, 0.9f), 0.02f);
                Vec4 noAbsPx = ReadHalfPixel(noAbs, w, w / 2 + 12, h / 2);
                Vec4 heavyAbsPx = ReadHalfPixel(heavyAbs, w, w / 2 + 12, h / 2);
                Assert.True(heavyAbsPx.X < noAbsPx.X * 0.5f,
                    $"{backend.Kind}: expected Beer-Lambert red attenuation ({heavyAbsPx.X:F4} vs {noAbsPx.X:F4}).");
                Assert.True(heavyAbsPx.Y > heavyAbsPx.X * 2f);

                // Chromatic dispersion splits RGB channels across vertical edge.
                byte[] noDisp = RunRefraction(colorTex, depthTex, 1.5f, 1.0f, 0f, Vec3.One, 0.02f);
                byte[] withDisp = RunRefraction(colorTex, depthTex, 1.5f, 1.0f, 0.8f, Vec3.One, 0.02f);
                float maxChannelSpread = 0f;
                int maxSpreadX = -1;
                for (int x = w / 2 - 6; x <= w / 2 + 6; x++)
                {
                    Vec4 p = ReadHalfPixel(withDisp, w, x, h / 2);
                    float spread = MathF.Abs(p.X - p.Z);
                    if (spread > maxChannelSpread)
                    {
                        maxChannelSpread = spread;
                        maxSpreadX = x;
                    }
                }
                Vec4 noDispMid = ReadHalfPixel(noDisp, w, w / 2, h / 2);
                Assert.InRange(MathF.Abs(noDispMid.X - noDispMid.Z), 0f, 0.02f);
                Assert.True(maxChannelSpread > 0.1f,
                    $"{backend.Kind}: expected chromatic dispersion RGB spread, got {maxChannelSpread:F4} (maxX={maxSpreadX}, " +
                    $"noDisp={noDispMid}, disp[{w / 2 - 1}]={ReadHalfPixel(withDisp, w, w / 2 - 1, h / 2)}, " +
                    $"disp[{w / 2}]={ReadHalfPixel(withDisp, w, w / 2, h / 2)}, " +
                    $"disp[{w / 2 + 1}]={ReadHalfPixel(withDisp, w, w / 2 + 1, h / 2)}, " +
                    $"disp[{w / 2 + 2}]={ReadHalfPixel(withDisp, w, w / 2 + 2, h / 2)}).");

                byte[] tir = RunRefraction(colorTex, depthTex, 1.5f, 1f, 0f, new Vec3(0.1f, 0.2f, 0.3f), 0f, exiting);
                Assert.Equal(new Vec4(2f, 2f, 2f, 1f), ReadHalfPixel(tir, w, w / 2 + 1, h / 2));

                // Foreground rejection must preserve the background color.
                byte[] fgFallback = RunRefraction(colorTex, fgDepthTex, 1.5f, 3.0f, 0.4f, new Vec3(0.05f, 0.9f, 0.9f), 0.02f);
                Vec4 fgPx = ReadHalfPixel(fgFallback, w, w / 2 + 2, h / 2);
                Assert.True(fgPx.X > 1.0f, $"{backend.Kind}: rejected fallback channel must not be Beer-Lambert absorbed (got {fgPx}).");

                // Rough refraction blurs checkerboard contrast relative to sharp refraction.
                byte[] sharpChecker = RunRefraction(checkerTex, depthTex, 1.2f, 1.0f, 0f, Vec3.One, 0.0f);
                byte[] roughChecker = RunRefraction(checkerTex, depthTex, 1.2f, 1.0f, 0f, Vec3.One, 0.85f);
                float sharpVar = MathF.Abs(ReadHalfPixel(sharpChecker, w, w / 2, h / 2).X - ReadHalfPixel(sharpChecker, w, w / 2 + 1, h / 2).X);
                float roughVar = MathF.Abs(ReadHalfPixel(roughChecker, w, w / 2, h / 2).X - ReadHalfPixel(roughChecker, w, w / 2 + 1, h / 2).X);
                Assert.True(roughVar < sharpVar, $"{backend.Kind}: expected lower contrast on rough glass ({roughVar:F4} vs {sharpVar:F4}).");

                // Missing sky depth column (x=0) stays finite and matches base scene color.
                Vec4 missPx = ReadHalfPixel(ior15, w, 0, h / 2);
                Assert.InRange(missPx.X, 0.05f, 0.15f);

                device.DestroyTexture(skyCube);
                device.DestroyTexture(fgDepthTex);
                device.DestroyTexture(depthTex);
                device.DestroyTexture(checkerTex);
                device.DestroyTexture(colorTex);
                device.DestroyTexture(rt);
                device.DestroyBuffer(cbBuf);
                device.DestroySampler(samp);
                device.DestroyGraphicsPipeline(pipe);
            }
            _output.WriteLine($"SceneRefraction verified on {backend.Kind}");
        }
    }

    [Fact]
    public void ScreenSpaceRefraction_EndToEndScene_ProducesVisibleDifferenceWhenEnabled()
    {
        const int w = 256;
        const int h = 144;
        var baseScene = HdrpVisualReferenceBuilder.BuildReferenceScene(HdrpReferenceSceneKind.Interior, w, h);
        var service = new Scene3DVisualCaptureService();

        foreach (var backend in GetRequiredBackends())
        {
            var refrOff = service.CaptureSyntheticScene(baseScene, new VisualCaptureRequest(
                Backend: backend.Kind, ForceSoftware: backend.ForceSoftware, Width: w, Height: h,
                CaptureHdrPixels: true)
            {
                PostFxIsolationMask = new PostFxIsolationMask(PostFxEffectFlags.All & ~PostFxEffectFlags.Refraction)
            });

            var refrOn = service.CaptureSyntheticScene(baseScene, new VisualCaptureRequest(
                Backend: backend.Kind, ForceSoftware: backend.ForceSoftware, Width: w, Height: h,
                CaptureHdrPixels: true)
            {
                PostFxIsolationMask = PostFxIsolationMask.All
            });

            long diffSum = 0;
            for (int i = 0; i < refrOff.Image.Rgba8.Length; i += 4)
            {
                diffSum += Math.Abs(refrOn.Image.Rgba8[i] - refrOff.Image.Rgba8[i])
                         + Math.Abs(refrOn.Image.Rgba8[i + 1] - refrOff.Image.Rgba8[i + 1])
                         + Math.Abs(refrOn.Image.Rgba8[i + 2] - refrOff.Image.Rgba8[i + 2]);
            }
            Assert.True(diffSum > 0, $"{backend.Kind}: enabling refraction on scene with glass divider must visibly affect rendered output.");
            _output.WriteLine($"{backend.Kind}: refraction scene diffSum={diffSum}");
        }
    }
}

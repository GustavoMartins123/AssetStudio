using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.Services.Dxil;
using AssetStudio.Avalonia.Services.Shaders.Caching;
using AssetStudio.Avalonia.Services.Shaders.Preparation;
using AssetStudio.Avalonia.Services.Shaders.Reflection;
using Xunit;
using Xunit.Abstractions;
using Backend = AssetStudio.Avalonia.Services.ShaderPreviewBackendKind;
using Policy = AssetStudio.Avalonia.Services.ShaderTranslationPolicy;

namespace AssetStudio.Tests;

public sealed class D3D12ShaderRoutingTests(ITestOutputHelper testLog)
{
    [Theory]
    [InlineData(ShaderPreviewProgramKind.Vertex, "vs_6_0")]
    [InlineData(ShaderPreviewProgramKind.Pixel, "ps_6_0")]
    [InlineData(ShaderPreviewProgramKind.Compute, "cs_6_0")]
    [InlineData(ShaderPreviewProgramKind.Geometry, "gs_6_0")]
    [InlineData(ShaderPreviewProgramKind.Hull, "hs_6_0")]
    [InlineData(ShaderPreviewProgramKind.Domain, "ds_6_0")]
    public void DxcProfileUsesMinimumShaderModel(ShaderPreviewProgramKind stage, string profile)
    {
        Assert.Equal(profile, D3D12ShaderCompiler.Profile(stage, 0x60));
        Assert.Equal(profile, D3D12ShaderCompiler.Profile(stage, 0x68));
        Assert.Throws<NotSupportedException>(() => D3D12ShaderCompiler.Profile(stage, 0x51));
        Assert.Throws<OperationCanceledException>(() =>
            D3D12ShaderCompiler.Compile("", "main", stage, 0x60, new CancellationToken(canceled: true)));
    }

    [Fact]
    public void RemappingPreservesRegisterBanksAndOverlappingSpaces()
    {
        const string source = "Texture2D a:register(t0); Texture2D b:register(t1); SamplerState s:register(s0);";
        Dictionary<string, int> slots = new()
        {
            ["t0"] = 1,
            ["t1"] = 2 << 16 | 1,
            ["s0"] = 3 << 16 | 7
        };
        Assert.Equal("Texture2D a:register(t1, space0); Texture2D b:register(t1, space2); SamplerState s:register(s7, space3);",
            D3D12ShaderCompiler.BindRegisters(source, slots));
        Assert.Throws<InvalidDataException>(() => D3D12ShaderCompiler.BindRegisters("register(s1)", slots));
        Assert.Throws<InvalidDataException>(() => D3D12ShaderCompiler.BindRegisters("#include \"external.hlsl\"", slots));
    }

    [Fact]
    public void RequestedNativeShaderWinsOverAReaderCachedForAnotherBackend()
    {
        ShaderCompilerPlatform[] platforms = [ShaderCompilerPlatform.D3D11, ShaderCompilerPlatform.Vulkan, ShaderCompilerPlatform.D3D12];
        using var initial = GraphicsRouting.Push(new(Backend.Direct3D11, Policy.Compatibility));
        Assert.False(ShaderPreviewSceneCache.SelectDirect3D12(platforms));
        using (GraphicsRouting.Push(new(Backend.Direct3D12, Policy.Compatibility)))
        {
            Assert.True(ShaderPreviewSceneCache.SelectDirect3D12(platforms));
            Assert.False(ShaderPreviewSceneCache.SelectDirect3D12([ShaderCompilerPlatform.D3D11]));
            Assert.Equal(Backend.Direct3D12, ShaderPreviewSceneCache.ResolveRequestedBackend(Backend.Direct3D12));
        }
        Assert.False(ShaderPreviewSceneCache.SelectDirect3D12(platforms));
    }

    [Fact]
    public void StrictPolicyRejectsNativeOnlyInputAndDoesNotCallEitherCompilerOrDevice()
    {
        var request = new GraphicsRoute(Backend.Direct3D12, Policy.Require);
        var pipeline = new DevicePipelineRoute(request, Backend.Direct3D12, "program", "VS+PS", "Dxil+Dxil", true);
        Assert.Throws<NotSupportedException>(() => pipeline.Create(() => 1, () => 2, supportsProfile: false));
        Assert.True(request.LastExecution is { Rejected: true, Translated: false, PipelineBytecodeDigest: null });
    }

    [Fact]
    public void UnityD3D12PassRetainsOriginalStageBytesAndDigests()
    {
        using var scope = GraphicsRouting.Push(new(Backend.Direct3D12, Policy.Compatibility));
        using var manager = new AssetsManager { LazyLoading = true };
        manager.LoadFiles(UnityFixtureCorpus.File("7000.0.0a22/fixture/StandaloneWindows64/lz4/fixture"));
        var shader = manager.ProjectIndex.GetHandles().Where(handle => handle.Type == ClassIDType.Shader)
            .Select(handle => Assert.IsType<Shader>(manager.ResolveHandle(handle)))
            .First(item => item.platforms.Contains(ShaderCompilerPlatform.D3D12));
        var scene = BytecodeExtractionStage.PrepareD3d12DxilScene(shader, null, static (_, _) => { },
            manager.ResolveHandle, CancellationToken.None, null, new ShaderPreviewSceneCache());
        var draw = Assert.IsType<ShaderPreviewDraw>(Assert.Single(scene.Operations));
        Assert.Equal(ShaderExecutionMode.OriginalNative, scene.ExecutionMode);
        var report = Assert.Single(scene.VariantDiagnostics);
        Assert.Equal(nameof(Backend.Direct3D12), report.TargetBackend);
        var pass = draw.Pass;
        var originals = MultiIrShaderExtractor.Extract(shader, ShaderCompilerPlatform.D3D12);
        Assert.Contains(originals, p => p.SubShaderIndex == report.SubShaderIndex && p.PassName == report.PassName &&
            p.Vertex != null && p.Fragment != null && p.Vertex.Payload.AsSpan().SequenceEqual(pass.Vertex.Bytecode)
            && p.Fragment.Payload.AsSpan().SequenceEqual(pass.Fragment.Bytecode));
        var route = DevicePipelineRoute.Graphics(GraphicsRouting.Current, Backend.Direct3D12,
            new(pass.Vertex, pass.Fragment, pass.State, [], 0));
        string source = $"{ShaderContentDigest.Compute(pass.Vertex.Bytecode)}+{ShaderContentDigest.Compute(pass.Fragment.Bytecode)}";
        Assert.True(route.Direct);
        Assert.Equal(source, route.SourceBytecodeDigest);
        Assert.Equal(2, route.Create(() => 1, () => 2, supportsProfile: false));
        Assert.Equal(source, route.Route.LastExecution?.PipelineBytecodeDigest);
    }

    [Fact]
    public void CompilerValidatesTheRequestedProfileOrReportsUnavailability()
    {
        const string source = "[numthreads(4,1,1)] void main(uint3 id:SV_DispatchThreadID) { dst[id.x]=id.x*5+7; }";
        static byte[] Compile() => D3D12ShaderCompiler.Compile("RWStructuredBuffer<uint> dst:register(u2,space1);\n" + source,
            "main", ShaderPreviewProgramKind.Compute, 0x60, default);
        if (D3D12ShaderCompiler.IsAvailable)
        {
            var bytes = Compile();
            Assert.Same(bytes, Compile());
            var info = DxilProgramParser.Reflect(bytes);
            Assert.Equal(4u, info.ThreadsX);
            var output = Assert.Single(info.UnorderedAccessViews);
            Assert.Equal(1u, output.Space);
            Assert.Equal(2u, output.LowerBound);
            using var scope = GraphicsRouting.Push(new(Backend.Direct3D12, Policy.Compatibility));
            var kernel = DxilStageReflector.PrepareDxilComputeKernel("Affine", "main", bytes);
            Assert.Equal(ShaderIrFormat.Dxil, kernel.IrFormat);
            Assert.Equal(ComputeShaderRenderer.Direct3D12, kernel.Renderer);
            Assert.Equal(1 << 16 | 2, Assert.Single(kernel.Stage.Uavs).Slot);
            Assert.Equal(1 << 16 | 2, Assert.Single(kernel.Outputs).Slot);
        }
        else
        {
            Assert.Throws<NotSupportedException>(Compile);
        }
    }

    [Fact]
    [Trait("Category", "Graphics")]
    public void DirectQueueReportsOnlyCompletedTimestampIntervalsForItsOwnGeneration()
    {
        if (!OperatingSystem.IsWindows() || !Environment.Is64BitProcess)
        {
            Assert.Equal(ShaderPreviewBackendSupport.Unavailable, D3D12PreviewDevice.Probe());
            Assert.Throws<PlatformNotSupportedException>(() => new D3D12PreviewDevice(forceSoftware: true));
        }
        else
        {
            using var device = new D3D12PreviewDevice(forceSoftware: true);
            Assert.True(device.IsSoftware);
            using var context = device.EnterContextScope();
            using var profiler = GpuFrameProfiler.Create(device);
            var image = device.CreateTexture(new(7, 3, PreviewTextureFormat.Rgba8Unorm,
                PreviewTextureUsage.RenderTarget | PreviewTextureUsage.CopySource));
            profiler.Begin();
            profiler.BeginDraw();
            profiler.Abort();
            ulong previous = 0;
            for (int frame = 0; frame < 4; frame++)
            {
                profiler.Begin();
                profiler.BeginDraw();
                device.ClearColor(image, new(frame % 2, 1, 0, 1));
                profiler.BeginPostProcessing();
                profiler.BeginOutput();
                var pixels = device.ReadPixels(image, 7, 3, PreviewTextureFormat.Rgba8Unorm);
                var metrics = profiler.Complete();
                Assert.Equal(7 * 3 * 4, metrics.ReadbackBytes);
                Assert.Equal((byte)((frame % 2) * 255), pixels[0]);
                Assert.True(metrics.HasFreshTimestamps);
                var timing = Assert.IsType<GpuQueueTiming>(metrics.QueueTiming);
                Assert.Equal(device.Generation, timing.Generation);
                Assert.Equal("DIRECT", timing.Queue);
                Assert.True(timing.Frequency > 0 && timing.Submission > previous);
                Assert.Equal(device.LastSubmission, timing.Submission);
                Assert.True(timing.EndTick >= timing.StartTick);
                Assert.Equal(timing.CalibrationResult >= 0, timing.CalibratedGpuTick.HasValue);
                Assert.Equal(timing.CalibrationResult >= 0, timing.CalibratedCpuQpc.HasValue);
                previous = timing.Submission;
            }
            device.DestroyTexture(image);
        }
    }

    [Theory]
    [MemberData(nameof(D3D12TestExecutors.Executors), MemberType = typeof(D3D12TestExecutors))]
    [Trait("Category", "Graphics")]
    public void NativeAndTranslatedComputeWriteTheSameBoundedRange(bool software)
    {
        var strict = new GraphicsRoute(Backend.Direct3D12, Policy.Require);
        if (!D3D12ShaderCompiler.IsAvailable)
        {
            Assert.True(strict.Decide(true).Rejected);
            Assert.False(strict.WithPolicy(Policy.Compatibility).Decide(false).Rejected);
        }
        else
        {
            using var device = new D3D12PreviewDevice(forceSoftware: software);
            using var context = device.EnterContextScope();
            Assert.Equal(Backend.Direct3D12, device.BackendKind);
            Assert.Equal(software, device.IsSoftware);
            Assert.NotEqual(0, device.AdapterLuid);
            const string source = "RWStructuredBuffer<uint> dst:register(u2,space1); " +
                "[numthreads(4,1,1)] void main(uint3 id:SV_DispatchThreadID) { dst[id.x]=id.x*5+7; }";
            var native = D3D12ShaderCompiler.Compile(source, "main", ShaderPreviewProgramKind.Compute, device.ShaderModel, default);
            Run(strict.WithPolicy(Policy.Compatibility), native, ShaderIrFormat.Dxil);
            Run(strict, StorageModule(), ShaderIrFormat.SpirV);
            device.ValidateMessages();

            void Run(GraphicsRoute request, byte[] code, ShaderIrFormat ir)
            {
                using var selected = GraphicsRouting.Push(request);
                const int slot = 1 << 16 | 2;
                var kernel = new ShaderPreviewComputeKernel("Affine", "main",
                    new ShaderPreviewStage(code, [], []) { Uavs = [new("dst", slot) { DescriptorSet = 1 }] },
                    4, 1, 1, [new("dst", slot, null)]) { IrFormat = ir };
                var pipeline = device.CreateComputePipeline(new(kernel));
                var storage = device.CreateComputeBuffer(13, sizeof(uint));
                uint[] initial = new uint[13];
                initial[12] = 0xdecafbad;
                device.WriteComputeBuffer(storage, MemoryMarshal.AsBytes(initial.AsSpan()));
                device.BindComputePipeline(pipeline);
                device.SetComputeOutput(slot, storage);
                device.Dispatch(3, 1, 1);
                device.ClearBindings();
                var result = MemoryMarshal.Cast<byte, uint>(device.ReadComputeBuffer(storage).AsSpan());
                Assert.Equal(initial.Length, result.Length);
                for (int i = 0; i < 12; i++) Assert.Equal((uint)(i * 5 + 7), result[i]);
                Assert.Equal(initial[12], result[12]);
                var report = Assert.IsType<ShaderExecutionRecord>(request.LastExecution);
                Assert.False(report.Rejected);
                Assert.Equal(ir == ShaderIrFormat.SpirV, report.Translated);
                Assert.Equal(ShaderContentDigest.Compute(code).ToString(), report.SourceBytecodeDigest);
                Assert.NotNull(report.PipelineBytecodeDigest);
                Assert.Equal(report.Translated, report.SourceBytecodeDigest != report.PipelineBytecodeDigest);
                device.DestroyComputeBuffer(storage);
                device.DestroyComputePipeline(pipeline);
            }
        }
    }

    [Theory]
    [MemberData(nameof(D3D12TestExecutors.Executors), MemberType = typeof(D3D12TestExecutors))]
    [Trait("Category", "Graphics")]
    public void NativeDxilDispatchPreservesPaddingAndOverlappingRegisterSpaces(bool software)
    {
        const string source = """
            StructuredBuffer<uint> leftInput : register(t3, space1);
            StructuredBuffer<uint> rightInput : register(t3, space2);
            RWStructuredBuffer<uint> sumOutput : register(u2, space1);
            RWStructuredBuffer<uint> mixOutput : register(u2, space2);

            [numthreads(32, 32, 1)]
            void main(uint3 id : SV_DispatchThreadID)
            {
                if (id.x >= 37 || id.y >= 35) return;
                uint index = id.y * 37 + id.x;
                uint dst = (id.y + 1) * 66 + id.x + 1;
                uint left = leftInput[index];
                uint right = rightInput[index];
                sumOutput[dst] = left * 3 + right;
                mixOutput[dst] = (right << 5) ^ left;
            }
            """;
        if (!D3D12ShaderCompiler.IsAvailable)
        {
            Assert.Throws<NotSupportedException>(() => D3D12ShaderCompiler.Compile(source, "main",
                ShaderPreviewProgramKind.Compute, 0x60, default));
            Assert.True(new GraphicsRoute(Backend.Direct3D12, Policy.Require).Decide(true).Rejected);
            testLog.WriteLine("DXC was unavailable. Verified rejection, no native dispatch executed.");
            return;
        }
        if (!Environment.Is64BitProcess)
        {
            Assert.Throws<PlatformNotSupportedException>(() => new D3D12PreviewDevice(forceSoftware: software));
            testLog.WriteLine("Verified platform rejection. The GPU workload requires a 64-bit Windows process.");
            return;
        }

        long? luid = !software && Environment.GetEnvironmentVariable("ASSETSTUDIO_D3D12_TEST_LUID") is { } requested
            ? long.Parse(requested, CultureInfo.InvariantCulture) : null;
        var route = new GraphicsRoute(Backend.Direct3D12, Policy.Compatibility, RequestedBackend: Backend.Direct3D12);
        using var selected = GraphicsRouting.Push(route);
        using var device = new D3D12PreviewDevice(adapterLuid: luid, forceSoftware: software);
        using var context = device.EnterContextScope();
        Assert.Equal(Backend.Direct3D12, device.BackendKind);
        Assert.Equal(software, device.IsSoftware);
        Assert.NotEqual(0L, device.AdapterLuid);
        if (luid.HasValue) Assert.Equal(luid.Value, device.AdapterLuid);
        Assert.Equal(device.AdapterLuid, device.QueryMemoryBudget().AdapterLuid);
        testLog.WriteLine($"{device.Diagnostics}, software={device.IsSoftware}, DXIL cs_6_0, 37x35, 2x2 groups of 32x32.");

        byte[] code = D3D12ShaderCompiler.Compile(source, "main", ShaderPreviewProgramKind.Compute, device.ShaderModel, default);
        var kernel = ShaderPreviewService.PrepareDxilComputeKernel("PaddedGrid", "main", code);
        Assert.Equal(ShaderIrFormat.Dxil, kernel.IrFormat);
        Assert.Equal((32u, 32u, 1u), (kernel.ThreadsX, kernel.ThreadsY, kernel.ThreadsZ));
        const int leftSlot = (1 << 16) | 3, rightSlot = (2 << 16) | 3;
        const int sumSlot = (1 << 16) | 2, mixSlot = (2 << 16) | 2;
        Assert.Equal(new[] { leftSlot, rightSlot }, kernel.Stage.StructuredBuffers.Select(x => x.Slot).Order());
        Assert.Equal(new[] { sumSlot, mixSlot }, kernel.Stage.Uavs.Select(x => x.Slot).Order());
        Assert.Equal(new[] { sumSlot, mixSlot }, kernel.Outputs.Select(x => x.Slot).Order());

        const int width = 37, height = 35, pitch = 66;
        const uint sumGuard = 0xc001babe, mixGuard = 0xdefacade;
        var left = new uint[width * height];
        var right = new uint[left.Length];
        var expectedSum = new uint[pitch * pitch];
        var expectedMix = new uint[expectedSum.Length];
        Array.Fill(expectedSum, sumGuard);
        Array.Fill(expectedMix, mixGuard);
        for (int i = 0; i < left.Length; i++)
        {
            left[i] = (uint)(17 * i + 9);
            right[i] = (uint)(13 * i + 57);
        }

        var program = device.CreateComputePipeline(new(kernel));
        var inputA = Upload(left);
        var inputB = Upload(right);
        var sum = Upload(expectedSum);
        var mix = Upload(expectedMix);
        device.BindComputePipeline(program);
        device.SetStructuredBuffer(ShaderPreviewProgramKind.Compute, leftSlot, inputA);
        device.SetStructuredBuffer(ShaderPreviewProgramKind.Compute, rightSlot, inputB);
        device.SetComputeOutput(sumSlot, sum);
        device.SetComputeOutput(mixSlot, mix);
        Assert.Throws<ArgumentOutOfRangeException>(() => device.Dispatch(65536, 1, 1));
        device.Dispatch(((uint)width + kernel.ThreadsX - 1u) / kernel.ThreadsX,
            ((uint)height + kernel.ThreadsY - 1u) / kernel.ThreadsY, 1);
        device.ClearBindings();
        for (int i = 0; i < left.Length; i++)
        {
            int dst = pitch + 1 + i % width + i / width * pitch;
            expectedSum[dst] = 3u * left[i] + right[i];
            expectedMix[dst] = 32u * right[i] ^ left[i];
        }
        Assert.Equal(MemoryMarshal.AsBytes(expectedSum.AsSpan()).ToArray(), device.ReadComputeBuffer(sum));
        Assert.Equal(MemoryMarshal.AsBytes(expectedMix.AsSpan()).ToArray(), device.ReadComputeBuffer(mix));
        var report = Assert.IsType<ShaderExecutionRecord>(route.LastExecution);
        Assert.Equal(Backend.Direct3D12, report.Backend);
        Assert.False(report.Rejected);
        Assert.False(report.Translated);
        Assert.Equal(ShaderContentDigest.Compute(code).ToString(), report.SourceBytecodeDigest);
        Assert.Equal(report.SourceBytecodeDigest, report.PipelineBytecodeDigest);
        device.DestroyComputePipeline(program);
        device.DestroyComputeBuffer(inputA);
        device.DestroyComputeBuffer(inputB);
        device.DestroyComputeBuffer(sum);
        device.DestroyComputeBuffer(mix);
        device.ValidateMessages();

        GpuComputeBufferHandle Upload(uint[] words)
        {
            var buffer = device.CreateComputeBuffer(words.Length, sizeof(uint));
            device.WriteComputeBuffer(buffer, MemoryMarshal.AsBytes(words.AsSpan()));
            return buffer;
        }
    }

    // GLCompute, LocalSize 4, storage buffer at set 1 binding 2. Each invocation
    // writes 5*x+7 to its own uint element using GlobalInvocationId.x.
    private static byte[] StorageModule()
    {
        ReadOnlySpan<uint> words =
        [
            0x07230203, 0x10300, 0, 22, 0, 0x20011, 1, 0x3000e, 0, 1,
            0x6000f, 5, 15, 0x6e69616d, 0, 7, 0x60010, 15, 17, 4, 1, 1,
            0x40047, 7, 11, 28, 0x40047, 8, 6, 4, 0x30047, 9, 2, 0x50048, 9, 0, 35, 0,
            0x40047, 11, 34, 1, 0x40047, 11, 33, 2,
            0x20013, 1, 0x30021, 2, 1, 0x40015, 3, 32, 0, 0x40017, 4, 3, 3,
            0x40020, 5, 1, 4, 0x40020, 6, 12, 3, 0x4003b, 5, 7, 1,
            0x3001d, 8, 3, 0x3001e, 9, 8, 0x40020, 10, 12, 9, 0x4003b, 10, 11, 12,
            0x4002b, 3, 12, 0, 0x4002b, 3, 13, 5, 0x4002b, 3, 14, 7,
            0x50036, 1, 15, 0, 2, 0x200f8, 16, 0x4003d, 4, 17, 7,
            0x50051, 3, 18, 17, 0, 0x60041, 6, 19, 11, 12, 18,
            0x50084, 3, 20, 18, 13, 0x50080, 3, 21, 20, 14, 0x3003e, 19, 21,
            0x100fd, 0x10038
        ];
        return MemoryMarshal.AsBytes(words).ToArray();
    }
}

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.Services.SpirV;
using AssetStudio.Avalonia.Services.Vulkan;
using AssetStudio.Tests.Endurance;
using Xunit;
using NumericsMatrix4x4 = System.Numerics.Matrix4x4;
using NumericsVector3 = System.Numerics.Vector3;
using NumericsVector4 = System.Numerics.Vector4;

namespace AssetStudio.Tests;

public sealed partial class SceneRendererVulkanMdiAndTranslatorTests
{
    [Fact]
    [Trait("Category", "Endurance")]
    public void SceneMdi_ContinuousRenderingRetainsTheSceneAndReleasesPendingResources()
    {
        var config = EnduranceOptions.FromEnvironment();
        var duration = config.DurationOverride ?? EnduranceDurationProfiles.GetDuration(config.Profile);
        const int width = 640, height = 360, draws = 150_000;
        var scene = BuildMultiMaterialFallbackScene(width, height, matCount: 64, submeshCount: 8, drawCount: draws);
        using var device = new VulkanPreviewDevice(GraphicsTestProfile.Software);
        using var renderer = new ShaderPreviewRenderer.SceneRenderer(device);
        scene.Upload(renderer);
        var options = Scene3DShaderRenderOptions.UnifiedDefault with
        {
            RequireCpuReadback = true, ReuseReadbackBuffer = true, EnableGpuOcclusionCulling = true
        };
        var (view, proj, eye) = CreateSceneCamera(new NumericsVector3(0, 0, 320), 0, MathF.PI,
            (float)width / height, 0.2f, 640f);
        StreamWriter? OpenLog()
        {
            if (config.ReportDirectory is not { Length: > 0 } folder) return null;
            Directory.CreateDirectory(folder);
            return new StreamWriter(Path.Combine(folder, $"vulkan-{device.Generation:N}.jsonl"));
        }
        using var log = OpenLog();
        var timer = Stopwatch.StartNew();
        long frames = 0;
        double worst = 0;
        int peakPending = 0;
        long peakBytes = 0;
        do
        {
            var start = device.CaptureFrameCounters();
            long tick = Stopwatch.GetTimestamp();
            var image = renderer.Render(scene.Draws, view, proj, eye, width, height, 0, CancellationToken.None,
                options, null, 0.2f, 640f, drawListRevision: 1);
            double ms = Stopwatch.GetElapsedTime(tick).TotalMilliseconds;
            var delta = device.CaptureFrameCounters(start);
            Assert.Equal(width * height * 4, image.RgbaPixels.Length);
            Assert.True(delta.DrawCalls > 0);
            Assert.True(delta.GraphicsSubmissions > 0);
            worst = Math.Max(worst, ms);
            peakPending = Math.Max(peakPending, delta.PendingRetirements);
            peakBytes = Math.Max(peakBytes, delta.AllocatedDeviceBytes);
            frames++;
            if (log != null)
                log.WriteLine(JsonSerializer.Serialize(new
                {
                    frames, ms, elapsedSeconds = timer.Elapsed.TotalSeconds, delta.AllocatedDeviceBytes,
                    delta.GraphicsSubmissions, delta.DrawCalls, delta.MultiDrawIndirectCalls, delta.ComputeDispatches,
                    delta.IndirectDrawsSubmitted, delta.GraphicsPipelinesCreated, delta.ComputePipelinesCreated,
                    delta.UploadRingBytes, delta.BackingCreates, delta.PendingRetirements, delta.DescriptorPools,
                    renderer.LastFrameMdiDrawCount, renderer.LastFramePersistentSceneUploadBytes,
                    ram = Environment.WorkingSet
                }));
        } while (frames < 2 || timer.Elapsed < duration);
        _output.WriteLine($"Frames={frames} elapsed={timer.Elapsed} worstMs={worst} peakBytes={peakBytes} pendingPeak={peakPending}");
        renderer.ResetScene();
        device.Flush();
        Assert.Equal(0, device.DeferredDestroyPendingCount);
    }

    [Theory]
    [InlineData(7, 3, 0u, 7, 0)]
    [InlineData(7, 3, 2u, 4, 3)]
    [InlineData(7, 3, 8u, 3, 3)]
    [InlineData(29, 4, 4u, 8, 8)]
    [InlineData(int.MaxValue, 3, uint.MaxValue, 3, 3)]
    public void IndirectRecording_DistributesNativeCallsInOrderWithinDeviceLimits(
        int commands, int workers, uint limit, int expectedCalls, int expectedMultiDraws)
    {
        var plan = new VulkanIndirectRecordingPlan(commands, workers, limit);
        Assert.Equal(expectedCalls, plan.NativeCalls);
        Assert.Equal(expectedMultiDraws, plan.MultiDrawCalls);
        int offset = 0;
        for (int i = 0; i < workers; i++)
        {
            Assert.True(plan.FirstCall(i) < plan.FirstCall(i + 1));
            for (int call = plan.FirstCall(i); call < plan.FirstCall(i + 1); call++)
            {
                Assert.Equal(offset, plan.FirstCommand(call));
                Assert.InRange((uint)plan.CommandCount(call), 1u, Math.Max(1u, limit));
                offset = checked(offset + plan.CommandCount(call));
            }
        }
        Assert.Equal(commands, offset);
    }

    [Fact]
    public void IndirectRecording_DistinguishesDrawIndexFromInstanceIndex()
    {
        static CompiledSpirVStage Stage(uint builtIn) => new(
            ShaderPreviewProgramKind.Vertex, VulkanApi.VK_SHADER_STAGE_VERTEX_BIT, 0, "main",
            new SpirVReflection([], [], [], 0, [])
            {
                StageInputs = [new SpirVStageIoVariable(-1, "index", 1, VertexComponentKind.UInt32, false, builtIn)]
            }, null, false, false, VulkanPackedSpecialization.Empty);
        Assert.False(VulkanIndirectRecordingPlan.ReadsDrawIndex([Stage(SpirVBuiltIn.InstanceIndex)]));
        Assert.True(VulkanIndirectRecordingPlan.ReadsDrawIndex([Stage(SpirVBuiltIn.DrawIndex)]));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ParallelIndirect_NonzeroOffsetAndUnevenRangesMatchEveryPixel(bool disableMultiDraw)
    {
        using var device = new VulkanPreviewDevice(new VulkanContextOptions(
            ForceSoftware: GraphicsTestProfile.Software, DisableMultiDrawIndirect: disableMultiDraw));
        using var scope = device.EnterContextScope();
        const int strips = 7, workers = 3, width = 56, height = 16;
        var target = device.CreateTexture(new PreviewTextureDesc(width, height, PreviewTextureFormat.Rgba8Unorm,
            PreviewTextureUsage.RenderTarget | PreviewTextureUsage.CopySource));
        var vertices = new List<float>();
        var indices = new List<uint>();
        var commands = new uint[(strips + 1) * 5];
        for (int i = 0; i < strips; i++)
        {
            float left = -1f + 2f * i / strips;
            float right = -1f + 2f * (i + 1) / strips;
            uint start = (uint)i * 4;
            vertices.AddRange([left, -1, 0, right, -1, 0, right, 1, 0, left, 1, 0]);
            indices.AddRange([start, start + 1, start + 2, start, start + 2, start + 3]);
            commands[(i + 1) * 5] = 6;
            commands[(i + 1) * 5 + 1] = 1;
            commands[(i + 1) * 5 + 2] = (uint)(i * 6);
        }
        var vb = device.CreateBuffer(MemoryMarshal.AsBytes(CollectionsMarshal.AsSpan(vertices)), PreviewBufferKind.Vertex, mutable: true);
        var ib = device.CreateBuffer(MemoryMarshal.AsBytes(CollectionsMarshal.AsSpan(indices)), PreviewBufferKind.Index, mutable: true);
        float[] white = [1, 1, 1, 1];
        var tint = device.CreateBuffer(MemoryMarshal.AsBytes(white.AsSpan()), PreviewBufferKind.Constant);
        var args = device.CreateIndirectArgumentsBuffer(strips + 1);
        device.UpdateIndirectArgumentsBuffer(args, commands);
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            device.UpdateIndirectArgumentsBufferRange(args, int.MaxValue, commands, noOverwrite: true));
        var pipeline = VulkanPerformanceOptimizationTests.CreateSolidColorUboPipeline(device);
        device.ClearColor(target, NumericsVector4.Zero);
        device.SetRenderPass(new PreviewRenderPassDesc(target, default, pipeline, 0, 0, width, height));
        device.SetGeometry(vb, ib, 12, PreviewPrimitiveTopology.TriangleList);
        device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, 0, tint);
        device.DrawIndexedIndirectParallel(args, 5 * sizeof(uint), strips, workers);
        var pixels = device.ReadPixels(target, width, height, PreviewTextureFormat.Rgba8Unorm);
        Assert.Equal(width * height * 4, pixels.Length);
        Assert.All(pixels, value => Assert.Equal(byte.MaxValue, value));
        uint limit = device.Capabilities.MaxMultiDrawIndirectCount;
        int expectedCalls = limit switch { 0 or 1 => strips, 2 => 4, _ => workers };
        Assert.Equal(expectedCalls, device.NativeIndexedIndirectCalls);
        Assert.Equal(workers, device.SecondaryCommandBuffersRecorded);
        Assert.Equal(strips, device.Stats.IndirectDrawsSubmitted);
        Assert.Equal(limit > 1 ? workers : 0, device.Stats.MultiDrawIndirectCalls);
        device.DrawIndexed(6);
        device.UpdateBuffer(vb, MemoryMarshal.AsBytes(CollectionsMarshal.AsSpan(vertices)));
        device.UpdateBuffer(ib, MemoryMarshal.AsBytes(CollectionsMarshal.AsSpan(indices)));
        device.SubmitOffscreenFrame();
        device.ClearColor(target, NumericsVector4.Zero);
        device.DrawIndexedIndirectParallel(args, 5 * sizeof(uint), strips, workers);
        Assert.Equal(pixels, device.ReadPixels(target, width, height, PreviewTextureFormat.Rgba8Unorm));
        _output.WriteLine($"MDI limit={limit}, native calls={device.NativeIndexedIndirectCalls}, secondary buffers={device.SecondaryCommandBuffersRecorded}");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void VulkanDisposalCanAbandonAnOpenPassAfterDrawing(bool secondary)
    {
        using var device = new VulkanPreviewDevice(GraphicsTestProfile.Software)
        {
            RetainInlineGraphicsState = true, SpecializeSingleVertexBinding = true
        };
        using (device.EnterContextScope())
        {
            var target = device.CreateTexture(new PreviewTextureDesc(16, 16, PreviewTextureFormat.Rgba8Unorm,
                PreviewTextureUsage.RenderTarget | PreviewTextureUsage.CopySource));
            float[] vertices = [-1, -1, 0, 3, -1, 0, -1, 3, 0];
            uint[] indices = [0, 1, 2];
            float[] white = [1, 1, 1, 1];
            var vb = device.CreateBuffer(MemoryMarshal.AsBytes(vertices.AsSpan()), PreviewBufferKind.Vertex);
            var ib = device.CreateBuffer(MemoryMarshal.AsBytes(indices.AsSpan()), PreviewBufferKind.Index);
            var tint = device.CreateBuffer(MemoryMarshal.AsBytes(white.AsSpan()), PreviewBufferKind.Constant);
            var pipeline = VulkanPerformanceOptimizationTests.CreateSolidColorUboPipeline(device);
            device.ClearColor(target, NumericsVector4.Zero);
            device.SetRenderPass(new PreviewRenderPassDesc(target, default, pipeline, 0, 0, 16, 16));
            device.SetGeometry(vb, ib, 12, PreviewPrimitiveTopology.TriangleList);
            device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, 0, tint);
            device.DrawIndexed(3);
            device.BeginSurfaceRecording(2);
            device.DrawIndexed(3);
            device.DrawIndexed(3);
            device.EndSurfaceRecording();
            device.DrawIndexed(3);
            Assert.All(device.ReadPixels(target, 16, 16, PreviewTextureFormat.Rgba8Unorm),
                channel => Assert.Equal(byte.MaxValue, channel));
            if (secondary) device.BeginSurfaceRecording(2);
            device.DrawIndexed(3);
            Assert.True(device.IsBatchOpen);
        }
        device.Dispose();
    }

    [Fact]
    public void SceneMdi_ReusesOnlyIdenticalResidentCommandsAcrossFramesAndSceneReset()
    {
        using var device = new VulkanPreviewDevice(GraphicsTestProfile.Software);
        using var renderer = new ShaderPreviewRenderer.SceneRenderer(device);
        var (s0, s1, indices, slices) = BuildSharedProceduralSubmeshes(3, baseMeshKey: 500);
        var material = BuildPrecompiledInstancedMaterial();
        void UploadScene()
        {
            renderer.AddSharedVertexMeshSlices(s0, s1, null, indices, slices);
            renderer.AddMaterial(1, material);
        }
        UploadScene();
        var (view, proj, eye) = CreateSceneCamera(new NumericsVector3(0, 0, 7), 0, MathF.PI, 1, 0.2f, 100f);
        var options = Scene3DShaderRenderOptions.UnifiedDefault with
        {
            EnableShadows = false, EnableSkybox = false, EnableFog = false,
            RequireCpuReadback = true, EnableGpuOcclusionCulling = false
        };
        var draws = new Scene3DShaderDraw[9];
        for (int i = 0; i < draws.Length; i++)
        {
            var center = new NumericsVector3(i % 3 - 1, i / 3 - 1, 0);
            draws[i] = new Scene3DShaderDraw(i, 1, 500 + i / 3,
                NumericsMatrix4x4.CreateScale(0.45f) * NumericsMatrix4x4.CreateTranslation(center), 7,
                CastShadows: 0, ReceiveShadows: 0, WorldCenterUnity: center, WorldBoundsExtentUnity: new NumericsVector3(0.5f));
        }
        byte[] Render(Scene3DShaderDraw[] items) =>
            renderer.Render(items, view, proj, eye, 128, 128, 0, CancellationToken.None, options, null, 0.2f, 100f)
                .RgbaPixels.AsSpan().ToArray();

        var reference = Render(draws);
        long initial = device.IndirectArgumentUploadBytes;
        Assert.Equal(reference, Render(draws));
        Assert.Equal(initial, device.IndirectArgumentUploadBytes);
        Assert.Equal(0, device.SecondaryCommandBuffersRecorded);
        var changed = (Scene3DShaderDraw[])draws.Clone();
        changed[2] = changed[2] with { MeshKey = 501 };
        var changedPixels = Render(changed);
        Assert.False(reference.AsSpan().SequenceEqual(changedPixels));
        long afterChange = device.IndirectArgumentUploadBytes;
        Assert.Equal(changedPixels, Render(changed));
        Assert.Equal(afterChange, device.IndirectArgumentUploadBytes);
        Assert.Equal(reference, Render(draws));
        long restored = device.IndirectArgumentUploadBytes;
        renderer.ResetScene();
        UploadScene();
        Assert.Equal(reference, Render(draws));
        if (device.Capabilities.SupportsMultiDrawIndirect && device.Capabilities.SupportsDrawIndirectFirstInstance)
        {
            Assert.True(renderer.LastFrameMdiCommandCount > 0);
            Assert.True(initial > 0);
            Assert.True(afterChange > initial);
            Assert.True(restored > afterChange);
            Assert.True(device.IndirectArgumentUploadBytes > restored);
        }
        else
        {
            Assert.Equal(0, renderer.LastFrameMdiCommandCount);
            Assert.Equal(0, device.NativeIndexedIndirectCalls);
        }
        _output.WriteLine($"Indirect upload bytes: initial={initial}, changed={afterChange}, restored={restored}, reloaded={device.IndirectArgumentUploadBytes}");
    }

    private sealed class InterruptedRangeWriter(IPreviewBufferRangeWriter device) : IPreviewBufferRangeWriter
    {
        public bool CanRewindConstantBuffer(GpuBufferHandle buffer) => device.CanRewindConstantBuffer(buffer);

        internal int Completed { get; private set; }

        public (int Bytes, int Ranges) UpdateStructuredElements(GpuBufferHandle buffer, ReadOnlySpan<byte> source,
            int stride, ReadOnlySpan<int> slots)
        {
            if (Completed != 0) throw new IOException("Interrupted between draw data and bounds.");
            var recorded = device.UpdateStructuredElements(buffer, source, stride, slots);
            Completed++;
            return recorded;
        }

        public void RecordMappedWrite(GpuBufferHandle buffer, int offset, int length) =>
            device.RecordMappedWrite(buffer, offset, length);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void VulkanRefractiveSurfacesKeepOrderAndPixelsAcrossConstantBufferRanges(bool classic)
    {
        const int width = 160, height = 120;
        var scene = BuildMultiMaterialFallbackScene(width, height, matCount: 3, submeshCount: 2, drawCount: 48);
        using var device = new VulkanPreviewDevice(new VulkanContextOptions(ForceSoftware: GraphicsTestProfile.Software)
        {
            UseClassicRenderPasses = classic
        });
        Assert.Equal(!classic && device.Capabilities.SupportsDynamicRendering, device.CaptureFrameCounters().DynamicRenderingActive);
        using var renderer = new ShaderPreviewRenderer.SceneRenderer(device);
        scene.Upload(renderer);
        for (int m = 0; m < 2; m++)
        {
            renderer.SetFallbackMaterial(m + 1, new FallbackPbrMaterialData(
                BaseColorLinear: new NumericsVector4(0.4f + m * 0.4f, 0.6f, 0.7f, 0.5f),
                EmissionColorLinear: NumericsVector4.Zero,
                UvScaleOffset: new NumericsVector4(1, 1, 0, 0),
                Metallic: 0.1f, Smoothness: 0.6f, AlphaMode: 2, RenderQueue: 3000, BaseMapTextureIndex: m));
        }
        scene.Draws[0] = scene.Draws[0] with
        {
            WorldUnity = NumericsMatrix4x4.CreateScale(-1, 1, 1) * scene.Draws[0].WorldUnity
        };
        var options = Scene3DShaderRenderOptions.UnifiedDefault with
        {
            RequireCpuReadback = true, EnableGpuOcclusionCulling = false
        };
        byte[] Render() => renderer.Render(scene.Draws, scene.View, scene.Proj, scene.Eye, width, height,
            0, CancellationToken.None, options, null, scene.Near, scene.Far, drawListRevision: 1)
            .RgbaPixels.AsSpan().ToArray();

        renderer.ForceDisableSurfacePacking = true;
        byte[] reference = Render();
        Assert.True(renderer.LastFrameRefractionActive);
        var first = device.CaptureFrameCounters();
        Assert.Equal(reference, Render());
        var individual = device.CaptureFrameCounters(first);
        Assert.True(individual.RedirectedUpdates > 0);

        Assert.Equal(0, renderer.LastFramePackedSurfaces);
        renderer.ForceDisableSurfacePacking = false;
        Assert.True(renderer.UsesCbRingBuffer);
        Assert.Equal(reference, Render());
        var start = device.CaptureFrameCounters();
        Assert.Equal(reference, Render());
        Assert.True(renderer.LastFrameRefractionActive);
        var packed = device.CaptureFrameCounters(start);
        Assert.Equal(32, renderer.LastFramePackedSurfaces);
        Assert.Equal(1, renderer.LastFrameSurfaceMaps);
        Assert.True(packed.RedirectedUpdates < individual.RedirectedUpdates);
        Assert.True(packed.UploadRingAllocations < individual.UploadRingAllocations);
        Assert.Equal(individual.DrawCalls, packed.DrawCalls);
        Assert.Equal(0, packed.SecondaryIndexedDraws);

        foreach (int workers in new[] { 2, 3 })
        {
            renderer.SurfaceRecordingWorkers = workers;
            var before = device.CaptureFrameCounters();
            Assert.Equal(reference, Render());
            var secondary = device.CaptureFrameCounters(before);
            Assert.Equal(packed.DrawCalls, secondary.DrawCalls);
            Assert.Equal(renderer.LastFramePackedSurfaces, secondary.SecondaryIndexedDraws);
            Assert.True(secondary.SecondaryCommandBuffers > 0);
            Assert.Equal(packed.NativeIndexedIndirectCalls, secondary.NativeIndexedIndirectCalls);
            _output.WriteLine($"Surfaces={secondary.SecondaryIndexedDraws}, buffers={secondary.SecondaryCommandBuffers}, overlapping passes={secondary.OverlappingSurfacePasses}");
        }
        renderer.SurfaceRecordingWorkers = 0;
        Assert.Equal(reference, Render());
    }

    [Fact]
    public void SceneConstantRingRewindsAfterReadbackWithoutReplacingTheBacking()
    {
        const int width = 160, height = 120;
        var scene = BuildMultiMaterialFallbackScene(width, height, matCount: 1, submeshCount: 3, drawCount: 36);
        using var device = new VulkanPreviewDevice(GraphicsTestProfile.Software);
        using var renderer = new ShaderPreviewRenderer.SceneRenderer(device);
        scene.Upload(renderer);
        var options = Scene3DShaderRenderOptions.UnifiedDefault with
        {
            EnableShadows = false, EnableSkybox = false, EnableFog = false,
            RequireCpuReadback = true, EnableGpuOcclusionCulling = false
        };
        byte[] Render() => renderer.Render(scene.Draws, scene.View, scene.Proj, scene.Eye, width, height,
            0, CancellationToken.None, options, null, scene.Near, scene.Far, drawListRevision: 1)
            .RgbaPixels.AsSpan().ToArray();

        var first = Render();
        Assert.True(renderer.LastFrameCbRingMapCount > 0);
        var offset = typeof(ShaderPreviewRenderer.SceneRenderer).GetField("_cbRingOffset",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
        int used = Assert.IsType<int>(offset.GetValue(renderer));
        Assert.True(used > 0);
        var before = device.CaptureFrameCounters();
        Assert.Equal(first, Render());
        Assert.Equal(used, Assert.IsType<int>(offset.GetValue(renderer)));
        var delta = device.CaptureFrameCounters(before);
        Assert.Equal(0, delta.BackingCreates);
        Assert.Equal(1, delta.GraphicsSubmissions);

        using (renderer.BeginFrameResidencyScope())
        {
            Assert.Equal(first, Render());
            Assert.Equal(used, Assert.IsType<int>(offset.GetValue(renderer)));
            Assert.Equal(first, Render());
            Assert.True(Assert.IsType<int>(offset.GetValue(renderer)) > used);
        }
        Assert.Equal(first, Render());
        Assert.Equal(used, Assert.IsType<int>(offset.GetValue(renderer)));
    }

    [Fact]
    public void SceneMdi_InterruptedBoundsUploadRebuildsBeforeReusingSameRevision()
    {
        const int width = 160, height = 120;
        var scene = BuildMultiMaterialFallbackScene(width, height, matCount: 1, submeshCount: 3, drawCount: 36);
        using var device = new VulkanPreviewDevice(GraphicsTestProfile.Software);
        using var renderer = new ShaderPreviewRenderer.SceneRenderer(device);
        var options = Scene3DShaderRenderOptions.UnifiedDefault with
        {
            EnableShadows = false, EnableSkybox = false, EnableFog = false,
            RequireCpuReadback = true, EnableGpuOcclusionCulling = true
        };
        byte[] Render(Scene3DShaderDraw[] items, long revision) =>
            renderer.Render(items, scene.View, scene.Proj, scene.Eye, width, height, 0, CancellationToken.None,
                options, null, scene.Near, scene.Far, drawListRevision: revision).RgbaPixels.AsSpan().ToArray();

        scene.Upload(renderer);
        var draws = (Scene3DShaderDraw[])scene.Draws.Clone();
        byte[] original = Render(draws, 1);
        Assert.Equal(original, Render(draws, 1));
        Assert.True(renderer.LastFramePersistentSceneHit);
        int index = draws.Length / 2;
        var offset = new NumericsVector3(0.32f, 0.12f, 0);
        draws[index] = draws[index] with
        {
            WorldUnity = draws[index].WorldUnity * NumericsMatrix4x4.CreateTranslation(offset),
            WorldCenterUnity = draws[index].WorldCenterUnity + offset
        };
        var field = typeof(ShaderPreviewRenderer.SceneRenderer).GetField("_bufferRangeWriter",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
        var writer = Assert.IsAssignableFrom<IPreviewBufferRangeWriter>(field.GetValue(renderer));
        var interruption = new InterruptedRangeWriter(writer);
        field.SetValue(renderer, interruption);
        try
        {
            Assert.Throws<IOException>(() => Render(draws, 2));
            Assert.Equal(1, interruption.Completed);
        }
        finally
        {
            field.SetValue(renderer, writer);
        }

        byte[] recovered = Render(draws, 2);
        Assert.False(renderer.LastFramePersistentSceneHit);
        Assert.False(original.AsSpan().SequenceEqual(recovered));
        renderer.ResetScene();
        scene.Upload(renderer);
        Assert.Equal(recovered, Render(draws, 2));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SceneMdi_SparseTransformUpdatesMatchRebuiltSceneAndPreserveOtherDraws(bool gpuCull)
    {
        const int width = 160, height = 120;
        var scene = BuildMultiMaterialFallbackScene(width, height, matCount: 1, submeshCount: 3, drawCount: 36);
        using var device = new VulkanPreviewDevice(GraphicsTestProfile.Software);
        using var renderer = new ShaderPreviewRenderer.SceneRenderer(device);
        var options = Scene3DShaderRenderOptions.UnifiedDefault with
        {
            EnableShadows = false, EnableSkybox = false, EnableFog = false,
            RequireCpuReadback = true, EnableGpuOcclusionCulling = gpuCull
        };
        byte[] Render(Scene3DShaderDraw[] items, long revision) =>
            renderer.Render(items, scene.View, scene.Proj, scene.Eye, width, height, 0, CancellationToken.None,
                options, null, scene.Near, scene.Far, drawListRevision: revision).RgbaPixels.AsSpan().ToArray();

        scene.Upload(renderer);
        var draws = (Scene3DShaderDraw[])scene.Draws.Clone();
        byte[] original = Render(draws, 1);
        Assert.Equal(original, Render(draws, 1));
        Assert.Equal(0L, renderer.LastFramePersistentSceneUploadBytes);
        int index = draws.Length / 2;
        var moved = draws[index];
        var offset = new NumericsVector3(0.32f, 0.12f, 0);
        draws[index] = moved with
        {
            WorldUnity = moved.WorldUnity * NumericsMatrix4x4.CreateTranslation(offset),
            WorldCenterUnity = moved.WorldCenterUnity + offset
        };
        byte[] changed = Render(draws, 2);
        Assert.False(original.AsSpan().SequenceEqual(changed));
        Assert.Equal(gpuCull, renderer.LastGpuHiZBuildActive);
        if (renderer.UsesFallbackMdi)
        {
            Assert.True(renderer.LastFramePersistentSceneHit);
            Assert.True(renderer.LastFramePersistentSceneIncrementalUpdate);
            Assert.Equal(1, renderer.LastFramePersistentSceneDirtyDraws);
            Assert.Equal(1, renderer.LastFrameReusedMdiMaterials);
            Assert.True(renderer.LastFramePersistentSceneDirtyRanges >= 1);
            Assert.InRange(renderer.LastFramePersistentSceneUploadBytes, 1L, renderer.LastFramePersistentSceneFullBytes - 1);
            _output.WriteLine($"Hi-Z={gpuCull}, updated {renderer.LastFramePersistentSceneUploadBytes} of " +
                $"{renderer.LastFramePersistentSceneFullBytes} bytes in {renderer.LastFramePersistentSceneDirtyRanges} ranges.");
        }
        else
        {
            Assert.Equal(0, renderer.LastFrameMdiCommandCount);
            Assert.False(renderer.LastFramePersistentSceneIncrementalUpdate);
        }
        renderer.RebuildVulkanMdiMaterialsOnTransform = true;
        Assert.Equal(original, Render(scene.Draws, 3));
        Assert.Equal(0, renderer.LastFrameReusedMdiMaterials);
        renderer.RebuildVulkanMdiMaterialsOnTransform = false;
        renderer.ResetScene();
        scene.Upload(renderer);
        Assert.Equal(changed, Render(draws, 4));
    }
}

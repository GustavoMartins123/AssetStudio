using System;
using System.IO;
using NumericsVector4 = System.Numerics.Vector4;
using System.Text.Json;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.Services.Preview.Pipeline;
using AssetStudio.Avalonia.Services.VisualComparison;
using AssetStudio.Avalonia.Services.Vulkan;
using Xunit;

namespace AssetStudio.Tests;

[Collection("ProjectCloseMemoryRelease")]
public sealed class VulkanFrameTelemetryTests
{
    [Fact]
    [Trait("Category", "Endurance")]
    public void RendererChangesPreservePixelDataAcrossDeviceLifetimes()
    {
        foreach (var backend in GraphicsTestProfile.RequiredBackends())
        {
            if (backend == ShaderPreviewBackendKind.Vulkan) continue;
            ExerciseSwitches(backend);
        }

        static void ExerciseSwitches(ShaderPreviewBackendKind other)
        {
            for (int cycle = 0; cycle < 20; cycle++)
            {
                Render(other);
                Render(ShaderPreviewBackendKind.Vulkan);
            }
        }

        static void Render(ShaderPreviewBackendKind backend)
        {
            using var device = GraphicsTestProfile.CreateDevice(backend);
            using var scope = device.EnterContextScope();
            var target = device.CreateTexture(new PreviewTextureDesc(64, 64, PreviewTextureFormat.Rgba8Unorm,
                PreviewTextureUsage.RenderTarget | PreviewTextureUsage.CopySource));
            device.ClearColor(target, NumericsVector4.One);
            var pixels = device.ReadPixels(target, 64, 64, PreviewTextureFormat.Rgba8Unorm);
            Assert.Equal(64 * 64 * 4, pixels.Length);
            Assert.True(pixels.AsSpan().IndexOfAnyExcept(byte.MaxValue) < 0);
            device.DestroyTexture(target);
        }
    }

    [Fact]
    public void SharedVulkanPreviewForwardsHotBindingsWithoutAllocatingOrBypassingTheLease()
    {
        using var pool = new SharedPreviewDevicePool(() => new VulkanPreviewDevice(GraphicsTestProfile.Software));
        using var lease = pool.AcquireLease(new SharedPreviewDeviceKey(ShaderPreviewBackendKind.Vulkan) { IsResolved = true });
        var proxy = lease.Device;
        Assert.Equal(ShaderPreviewBackendKind.Vulkan, proxy.BackendKind);
        using (proxy.EnterContextScope())
        {
            var buffer = proxy.CreateBuffer(new byte[512], PreviewBufferKind.Constant, mutable: true);
            void BindPair()
            {
                proxy.SetConstantBufferRange(ShaderPreviewProgramKind.Vertex, 0, buffer, 0, 256);
                proxy.SetConstantBufferRange(ShaderPreviewProgramKind.Vertex, 0, buffer, 256, 256);
                proxy.SetTopology(PreviewPrimitiveTopology.TriangleList);
            }

            BindPair();
            long before = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 1000; i++) BindPair();
            long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            Assert.Equal(0, allocated);
            Assert.Throws<ArgumentOutOfRangeException>(() =>
                proxy.SetConstantBufferRange(ShaderPreviewProgramKind.Vertex, 0, buffer, -1, 256));
            Assert.False(lease.IsFaulted);
            var target = proxy.CreateTexture(new PreviewTextureDesc(16, 16, PreviewTextureFormat.Rgba8Unorm,
                PreviewTextureUsage.RenderTarget | PreviewTextureUsage.CopySource));
            proxy.ClearColor(target, NumericsVector4.One);
            var pixels = proxy.ReadPixels(target, 16, 16, PreviewTextureFormat.Rgba8Unorm);
            Assert.Equal(16 * 16 * 4, pixels.Length);
            Assert.True(pixels.AsSpan().IndexOfAnyExcept(byte.MaxValue) < 0);
        }
        lease.Dispose();
        Assert.Throws<ObjectDisposedException>(() => proxy.DrawIndexed(3));
        Assert.Throws<ObjectDisposedException>(() => proxy.ClearBindings());
    }

    [Fact]
    public void SynchronousReadbackSubmitsTheProducerAndCopyTogetherOnGrowth()
    {
        using var device = new VulkanPreviewDevice(GraphicsTestProfile.Software);
        using var scope = device.EnterContextScope();
        var journal = new VulkanSubmissionJournal(1);
        device.ProfilingContext.SubmissionJournal = journal;
        foreach (int side in new[] { 16, 128 })
        {
            int firstWait = journal.HostWaitCount;
            var target = device.CreateTexture(new PreviewTextureDesc(side, side, PreviewTextureFormat.Rgba8Unorm,
                PreviewTextureUsage.RenderTarget | PreviewTextureUsage.CopySource));
            var start = device.CaptureFrameCounters();
            device.ClearColor(target, NumericsVector4.One);
            var pixels = device.ReadPixels(target, side, side, PreviewTextureFormat.Rgba8Unorm);
            var frame = device.CaptureFrameCounters(in start);
            Assert.Equal(1, frame.GraphicsSubmissions);
            Assert.Equal(1, frame.GraphicsPrimaries);
            Assert.Equal(1, frame.GpuWaits);
            Assert.Equal(firstWait + 1, journal.HostWaitCount);
            var wait = journal.HostWaits(firstWait, 1).Span[0];
            Assert.Equal("image-readback", wait.Reason);
            Assert.Equal(frame.GraphicsTimeline == 0 ? "fence" : "timeline", wait.Primitive);
            Assert.Equal(frame.ImmediateSubmitCompletions == 1 ? "immediate" :
                frame.SubmitSpinCompletions == 1 ? "spin" : "wait", wait.Completion);
            Assert.True(wait.ElapsedMs >= 0);
            if (frame.GraphicsTimeline != 0) Assert.Equal(frame.GraphicsTimeline, wait.Target);
            Assert.InRange(frame.ImmediateSubmitCompletions, 0L, 1L);
            Assert.Equal(frame.GraphicsTimeline == 0 ? 0L : 1L, frame.SubmitProbes);
            Assert.True(frame.SubmitProbeMs >= 0);
            Assert.InRange(frame.SubmitSpinCompletions, 0, frame.SubmitProbes - frame.ImmediateSubmitCompletions);
            Assert.Equal(frame.SubmitProbes - frame.ImmediateSubmitCompletions - frame.SubmitSpinCompletions,
                frame.PendingAfterSpin);
            if (frame.ImmediateSubmitCompletions == 1)
                Assert.Equal(0, frame.WaitMs);
            Assert.Equal(1, frame.BufferBarriers);
            Assert.Equal(0, frame.ComputeSubmissions);
            Assert.Equal(side * side * 4, pixels.Length);
            Assert.True(pixels.AsSpan().IndexOfAnyExcept(byte.MaxValue) < 0);
            device.DestroyTexture(target);
        }
    }

    [Fact]
    public void CountersRejectDifferentDevicesAndResetsAndPreserveInstantaneousValues()
    {
        using var device = new VulkanPreviewDevice(GraphicsTestProfile.Software);
        using var scope = device.EnterContextScope();
        var buffer = device.CreateBuffer(new byte[1024], PreviewBufferKind.Constant, mutable: true);
        var before = device.CaptureFrameCounters();
        var foreign = before with { Generation = Guid.NewGuid() };
        Assert.Throws<InvalidOperationException>(() => device.CaptureFrameCounters(foreign));
        Assert.NotEqual(nint.Zero, device.MapDynamicBuffer(buffer));
        device.UnmapDynamicBuffer(buffer);
        device.RecordMappedWrite(buffer, 0, 16);
        Assert.Throws<ArgumentOutOfRangeException>(() => device.RecordMappedWrite(buffer, int.MaxValue, 1));
        var delta = device.CaptureFrameCounters(before);
        Assert.Equal(1, delta.DiscardMaps);
        Assert.Equal(16, delta.MappedBytesWritten);
        Assert.Equal(before.AllocatedDeviceBytes, delta.AllocatedDeviceBytes);
        device.ResetStats();
        Assert.Throws<InvalidOperationException>(() => device.CaptureFrameCounters(before));
    }

    [Theory]
    [InlineData(VulkanApi.VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL)]
    [InlineData(VulkanApi.VK_IMAGE_LAYOUT_DEPTH_STENCIL_READ_ONLY_OPTIMAL)]
    public void SampledLayoutCoversSubsequentGraphicsAndComputeReads(uint layout)
    {
        ulong stages = VulkanApi.VK_PIPELINE_STAGE_2_PRE_RASTERIZATION_SHADERS_BIT |
            VulkanApi.VK_PIPELINE_STAGE_2_FRAGMENT_SHADER_BIT | VulkanApi.VK_PIPELINE_STAGE_2_COMPUTE_SHADER_BIT;
        if (layout == VulkanApi.VK_IMAGE_LAYOUT_DEPTH_STENCIL_READ_ONLY_OPTIMAL)
            stages |= VulkanApi.VK_PIPELINE_STAGE_2_EARLY_FRAGMENT_TESTS_BIT | VulkanApi.VK_PIPELINE_STAGE_2_LATE_FRAGMENT_TESTS_BIT;

        foreach (bool source in new[] { false, true })
        {
            var sync = VulkanContext.LayoutToStageAccess2(layout, source);
            var legacy = VulkanContext.LayoutToStageAccess(layout, source);
            Assert.Equal(stages, sync.Stage & stages);
            Assert.Equal(VulkanApi.VK_PIPELINE_STAGE_ALL_GRAPHICS_BIT | VulkanApi.VK_PIPELINE_STAGE_COMPUTE_SHADER_BIT, legacy.Stage);
            Assert.Equal(legacy.Stage, VulkanContext.MapSync2StageToLegacy(sync.Stage, source) & legacy.Stage);
            Assert.Equal(source ? 0UL : VulkanApi.VK_ACCESS_2_SHADER_SAMPLED_READ_BIT,
                sync.Access & VulkanApi.VK_ACCESS_2_SHADER_SAMPLED_READ_BIT);
        }
    }

    [Fact]
    public void LegacyComputeOwnershipOmitsUnsupportedGraphicsStages()
    {
        foreach (uint layout in new[] { VulkanApi.VK_IMAGE_LAYOUT_GENERAL, VulkanApi.VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL,
            VulkanApi.VK_IMAGE_LAYOUT_DEPTH_STENCIL_READ_ONLY_OPTIMAL })
        {
            var release = VulkanContext.LegacyComputeOwnershipScopes(false, layout);
            var acquire = VulkanContext.LegacyComputeOwnershipScopes(true, layout);
            uint writes = layout == VulkanApi.VK_IMAGE_LAYOUT_GENERAL ? VulkanApi.VK_ACCESS_SHADER_WRITE_BIT : 0u;
            Assert.Equal((VulkanApi.VK_PIPELINE_STAGE_COMPUTE_SHADER_BIT, writes,
                VulkanApi.VK_PIPELINE_STAGE_BOTTOM_OF_PIPE_BIT, 0u), release);
            Assert.Equal((VulkanApi.VK_PIPELINE_STAGE_TOP_OF_PIPE_BIT, 0u,
                VulkanApi.VK_PIPELINE_STAGE_COMPUTE_SHADER_BIT, VulkanApi.VK_ACCESS_SHADER_READ_BIT | writes), acquire);
        }
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            VulkanContext.LegacyComputeOwnershipScopes(true, VulkanApi.VK_IMAGE_LAYOUT_COLOR_ATTACHMENT_OPTIMAL));
    }

    [Fact]
    public void ComputeSignalUsesTheConsumerStagesAndCoversOwnershipTransfers()
    {
        var plan = new VulkanAsyncComputeSubmissionPlan();
        var topology = new VulkanComputeQueueTopology(0, 1, true, 2, 2);
        var batch = new VulkanPlannedQueueBatch(1, true, 1, 1, 1, 1, 6,
            VulkanApi.VK_PIPELINE_STAGE_COMPUTE_SHADER_BIT, 7, SignalSemaphoreCount: 1);
        foreach (bool transfer in new[] { false, true })
        {
            plan.Reset(topology, true, transfer, false);
            plan.AppendUniqueBatchSignalSemaphore(0, 7);
            plan.AddSemaphoreHandoff(new VulkanPlannedSemaphoreHandoff(1, 2, default, 1, 0,
                VulkanApi.VK_PIPELINE_STAGE_DRAW_INDIRECT_BIT, 7));
            Assert.Equal(transfer ? VulkanApi.VK_PIPELINE_STAGE_2_ALL_COMMANDS_BIT :
                VulkanApi.VK_PIPELINE_STAGE_DRAW_INDIRECT_BIT, VulkanComputeSubmission.GraphicsConsumerStages(plan, batch));
            plan.AddSemaphoreHandoff(new VulkanPlannedSemaphoreHandoff(1, 3, default, 1, 0,
                VulkanApi.VK_PIPELINE_STAGE_VERTEX_SHADER_BIT, 8));
            Assert.Throws<InvalidOperationException>(() => VulkanComputeSubmission.GraphicsConsumerStages(plan, batch));
        }
    }

    [Fact]
    public void ComputePlanNeedsARecorderBeforeFlushingOrSubmitting()
    {
        using var device = new VulkanPreviewDevice(GraphicsTestProfile.Software);
        using var scope = device.EnterContextScope();
        var plan = new VulkanAsyncComputeSubmissionPlan();
        plan.AddQueueBatch(new VulkanPlannedQueueBatch(0, true, 1, 0, 0, 1, 0, 0, 0));
        var start = device.CaptureFrameCounters();
        Assert.Throws<ArgumentNullException>(() => device.SubmitComputePlan(plan, null!));
        var rejected = device.CaptureFrameCounters(start);
        Assert.Equal(0, rejected.GraphicsSubmissions);
        Assert.Equal(0, rejected.ComputeSubmissions);
        Assert.Equal(0, rejected.ComputeDispatches);
        // Drain initialization uploads before isolating the raw command recorder.
        device.Flush();
        start = device.CaptureFrameCounters();
        var graphics = new VulkanAsyncComputeSubmissionPlan();
        graphics.AddQueueBatch(new VulkanPlannedQueueBatch(0, false, 0, 0, 0, 1, 0, 0, 0));
        Assert.Throws<InvalidOperationException>(() => device.SubmitComputePlan(graphics, static (_, _) => 0));
        var frame = device.CaptureFrameCounters(start);
        Assert.Equal(0, frame.GraphicsSubmissions);
        Assert.Equal(0, frame.ComputeSubmissions);
        Assert.Equal(0, frame.ComputeDispatches);
        var target = device.CreateTexture(new PreviewTextureDesc(8, 8, PreviewTextureFormat.Rgba8Unorm,
            PreviewTextureUsage.RenderTarget | PreviewTextureUsage.CopySource));
        device.ClearColor(target, NumericsVector4.One);
        Assert.All(device.ReadPixels(target, 8, 8, PreviewTextureFormat.Rgba8Unorm), b => Assert.Equal(byte.MaxValue, b));
    }

    [Fact]
    public void FrameContextConfigurationRejectsInvalidOrUnrelatedRequests()
    {
        var request = new OffscreenScenario("test", "output", ShaderPreviewBackendKind.Vulkan, 128, 96, 1, 2);
        Assert.Throws<InvalidDataException>(() => (request with { VulkanFrameContexts = 0 }).Validate());
        Assert.Throws<InvalidDataException>(() => (request with { VulkanFrameContexts = -1 }).Validate());
        Assert.Throws<InvalidDataException>(() => (request with { VulkanAsyncCulling = true, ForceSoftware = true }).Validate());
        Assert.Throws<InvalidDataException>(() => (request with
            { VulkanAsyncCulling = true, Backend = ShaderPreviewBackendKind.Direct3D12 }).Validate());
        Assert.Throws<InvalidDataException>(() => (request with
            { Backend = ShaderPreviewBackendKind.OpenGL, VulkanFrameContexts = 2 }).Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => VulkanContext.Create(
            new VulkanContextOptions { FrameContexts = 0 }));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public void FrameContextsRecycleUploadsDescriptorsAndQueriesByCompletion(int slots)
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var request = new OffscreenScenario("test", directory.FullName, ShaderPreviewBackendKind.Vulkan,
                160, 120, slots, slots * 3, DrawCount: 96, MaterialVariants: 4, GeometryVariants: 3,
                Capture: false, GpuTiming: true, ForceSoftware: GraphicsTestProfile.Software,
                EnableGpuOcclusionCulling: true, CameraPattern: OffscreenCameraPattern.StreamingUpdates,
                DynamicUpdates: true) { VulkanFrameContexts = slots };
            VisualPerformanceBenchmark.RunOffscreen(request);
            using var report = JsonDocument.Parse(File.ReadAllText(Path.Combine(directory.FullName, "report.json")));
            var root = report.RootElement;
            Assert.Equal(slots, root.GetProperty("device").GetProperty("vulkanFrameContexts").GetInt32());
            Assert.Equal("content-accounted", root.GetProperty("status").GetString());
            Assert.Equal(0, root.GetProperty("incompleteFrames").GetInt32());
            var timings = root.GetProperty("timings");
            Assert.Equal(0, timings.GetProperty("gpuDuplicateFrameIds").GetInt32());
            Assert.Equal(0, timings.GetProperty("missingGpuSamples").GetInt32());
            Assert.Equal(request.Frames, timings.GetProperty("gpuMatchedSamples").GetInt32());
            int count = 0;
            long lastSequence = 0;
            foreach (string line in File.ReadLines(Path.Combine(directory.FullName, "frames.jsonl")))
            {
                using var json = JsonDocument.Parse(line);
                var row = json.RootElement;
                if (row.GetProperty("phase").GetString() != "sample") continue;
                var vk = row.GetProperty("vulkan");
                Assert.True(vk.GetProperty("drawCalls").GetInt64() > 0);
                Assert.True(vk.GetProperty("graphicsSubmissions").GetInt64() > 0);
                Assert.Equal(0, row.GetProperty("readbackBytes").GetInt32());
                long sequence = vk.GetProperty("batchSequence").GetInt64();
                Assert.True(sequence > lastSequence);
                lastSequence = sequence;
                count++;
            }
            Assert.Equal(request.Frames, count);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public void AsynchronousSceneCullingSubmitsRealWorkAndPreservesOpaquePixels()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            bool available;
            using (var device = new VulkanPreviewDevice(GraphicsTestProfile.Software))
                available = !device.Capabilities.IsSoftwareRenderer && device.Capabilities.SupportsAsyncCompute &&
                    device.ProfilingContext.UsesTimelineSync;
            var request = new OffscreenScenario("test", directory.CreateSubdirectory("serial").FullName,
                ShaderPreviewBackendKind.Vulkan, 320, 180, 2, 4, DrawCount: 10000, MaterialVariants: 32,
                GeometryVariants: 8, Capture: true, ForceSoftware: GraphicsTestProfile.Software,
                EnableGpuOcclusionCulling: true, OcclusionFraction: .6f, WorkloadPreset: OffscreenWorkloadPreset.CpuDrawBound,
                CameraPattern: OffscreenCameraPattern.StreamingUpdates, DynamicUpdates: true);
            var queued = request with { OutputDirectory = directory.CreateSubdirectory("queued").FullName, VulkanAsyncCulling = true };
            if (GraphicsTestProfile.Software)
                Assert.Throws<InvalidDataException>(() => VisualPerformanceBenchmark.RunOffscreen(queued));
            else if (!available)
                Assert.Throws<NotSupportedException>(() => VisualPerformanceBenchmark.RunOffscreen(queued));
            else
            {
                VisualPerformanceBenchmark.RunOffscreen(request);
                VisualPerformanceBenchmark.RunOffscreen(queued);
                foreach (string file in new[] { "initial.png", "final.png" })
                    Assert.Equal(File.ReadAllBytes(Path.Combine(request.OutputDirectory, file)),
                        File.ReadAllBytes(Path.Combine(queued.OutputDirectory, file)));
                int samples = 0;
                foreach (string line in File.ReadLines(Path.Combine(queued.OutputDirectory, "frames.jsonl")))
                {
                    using var json = JsonDocument.Parse(line);
                    var row = json.RootElement;
                    if (row.GetProperty("phase").GetString() != "sample") continue;
                    var vk = row.GetProperty("vulkan");
                    Assert.Equal(0, row.GetProperty("missing").GetInt32());
                    Assert.True(vk.GetProperty("asyncCullDispatches").GetInt32() > 0);
                    Assert.Equal(vk.GetProperty("asyncCullDispatches").GetInt32(), vk.GetProperty("computeSubmissions").GetInt32());
                    ulong signal = 0;
                    bool waited = false;
                    foreach (var submission in row.GetProperty("vulkanSubmissions").EnumerateArray())
                    {
                        if (submission.GetProperty("queue").GetString() == "compute")
                        {
                            Assert.True(submission.GetProperty("dispatches").GetInt32() > 0);
                            signal = submission.GetProperty("signal").GetUInt64();
                        }
                        else if (signal != 0 && submission.GetProperty("computeDependency").GetUInt64() == signal)
                            waited = true;
                    }
                    Assert.True(waited);
                    samples++;
                }
                Assert.Equal(queued.Frames, samples);
            }
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public void StreamingMixedTransparencyRetainsOpaqueGpuRanges()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var request = new OffscreenScenario("test", directory.FullName, ShaderPreviewBackendKind.Vulkan,
                320, 180, 3, 5, DrawCount: 10000, MaterialVariants: 32, Capture: true,
                ForceSoftware: GraphicsTestProfile.Software, EnableGpuOcclusionCulling: true,
                GeometryVariants: 8, TransparentFraction: .15f, OcclusionFraction: .6f,
                WorkloadPreset: OffscreenWorkloadPreset.Balanced,
                CameraPattern: OffscreenCameraPattern.StreamingUpdates, DynamicUpdates: true);
            VisualPerformanceBenchmark.RunOffscreen(request);
            int updated = 0;
            foreach (string line in File.ReadLines(Path.Combine(directory.FullName, "frames.jsonl")))
            {
                using var json = JsonDocument.Parse(line);
                var row = json.RootElement;
                if (row.GetProperty("phase").GetString() != "sample") continue;
                Assert.Equal(0, row.GetProperty("missing").GetInt32());
                var vk = row.GetProperty("vulkan");
                Assert.True(vk.GetProperty("persistentSceneHit").GetBoolean());
                Assert.True(vk.GetProperty("incrementalUpdate").GetBoolean());
                Assert.True(vk.GetProperty("dirtyDraws").GetInt32() > 0);
                Assert.InRange(vk.GetProperty("persistentSceneUploadBytes").GetInt64(), 1L,
                    vk.GetProperty("persistentSceneFullBytes").GetInt64() - 1);
                updated++;
            }
            Assert.Equal(request.Frames, updated);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData(OffscreenInstrumentationMode.Minimal)]
    [InlineData(OffscreenInstrumentationMode.Reduced)]
    [InlineData(OffscreenInstrumentationMode.Full)]
    public void OffscreenFramesMatchTheDeviceGenerationAndDoNotReportCumulativeDraws(OffscreenInstrumentationMode mode)
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var request = new OffscreenScenario("test", directory.FullName, ShaderPreviewBackendKind.Vulkan,
                128, 96, 1, 3, DrawCount: 16, MaterialVariants: 2, Capture: true, GpuTiming: true,
                InstrumentationMode: mode, ForceSoftware: GraphicsTestProfile.Software);
            VisualPerformanceBenchmark.RunOffscreen(request);
            int samples = 0;
            Guid? generation = null;
            foreach (string line in File.ReadLines(Path.Combine(directory.FullName, "frames.jsonl")))
            {
                using var json = JsonDocument.Parse(line);
                var row = json.RootElement;
                if (row.GetProperty("phase").GetString() != "sample") continue;
                samples++;
                if (mode == OffscreenInstrumentationMode.Minimal)
                {
                    Assert.True(!row.TryGetProperty("vulkan", out var value) || value.ValueKind == JsonValueKind.Null);
                    continue;
                }
                var vk = row.GetProperty("vulkan");
                if (mode == OffscreenInstrumentationMode.Full)
                {
                    var submission = Assert.Single(row.GetProperty("vulkanSubmissions").EnumerateArray());
                    Assert.Equal("graphics", submission.GetProperty("queue").GetString());
                    Assert.Equal("image-readback", submission.GetProperty("reason").GetString());
                    Assert.Equal(128 * 96 * 4, submission.GetProperty("readbackBytes").GetInt32());
                    Assert.Equal(vk.GetProperty("drawCalls").GetInt64(), submission.GetProperty("draws").GetInt64());
                    Assert.Equal(vk.GetProperty("renderPasses").GetInt64(), submission.GetProperty("passes").GetInt64());
                }
                else
                {
                    Assert.True(!row.TryGetProperty("vulkanSubmissions", out var events) || events.ValueKind == JsonValueKind.Null);
                }
                generation ??= vk.GetProperty("generation").GetGuid();
                Assert.Equal(generation, vk.GetProperty("generation").GetGuid());
                Assert.Equal(1, vk.GetProperty("graphicsSubmissions").GetInt64());
                Assert.True(vk.GetProperty("drawCalls").GetInt64() > 0);
                Assert.True(vk.GetProperty("allocatedDeviceBytes").GetInt64() > 0);
                if (row.TryGetProperty("gpu", out var gpu) && gpu.ValueKind == JsonValueKind.Object &&
                    gpu.TryGetProperty("queueTiming", out var timing) && timing.ValueKind == JsonValueKind.Object)
                {
                    Assert.Equal(generation, timing.GetProperty("generation").GetGuid());
                    Assert.Equal(row.GetProperty("frameId").GetInt64(), gpu.GetProperty("sourceFrameId").GetInt64());
                }
            }
            Assert.Equal(request.Frames, samples);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }
}

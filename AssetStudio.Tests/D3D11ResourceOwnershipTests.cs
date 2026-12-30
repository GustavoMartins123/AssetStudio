#nullable enable
using System;
using System.Collections.Generic;
using System.Buffers.Binary;
using AssetStudio.Avalonia.Services;
using Xunit;
using NMatrix = System.Numerics.Matrix4x4;
using NVector3 = System.Numerics.Vector3;
using NVector4 = System.Numerics.Vector4;

namespace AssetStudio.Tests;

public sealed class D3D11ResourceOwnershipTests
{
    [Fact]
    public void AppendBuffer_DestructionUnbindsReadViewAndInvalidatesOnlyItsGeneration()
    {
        if (!OperatingSystem.IsWindows() || !D3D11PreviewDevice.IsSupportedOnCurrentHost())
            return;

        using var device = new D3D11PreviewDevice();
        var before = device.TrackedGpuMemoryBytes;
        var buffer = device.CreateAppendBuffer(64, 16);
        Assert.Equal(before + 64 * 16 + 16, device.TrackedGpuMemoryBytes);
        device.SetStructuredBuffer(ShaderPreviewProgramKind.Vertex, 0, buffer);
        device.DestroyAppendBuffer(buffer);
        device.DestroyAppendBuffer(buffer);
        Assert.Equal(before, device.TrackedGpuMemoryBytes);
        var next = device.CreateAppendBuffer(64, 16);
        Assert.NotEqual(buffer.Id, next.Id);
        Assert.Throws<InvalidOperationException>(() =>
            device.SetStructuredBuffer(ShaderPreviewProgramKind.Vertex, 0, buffer));
        device.SetStructuredBuffer(ShaderPreviewProgramKind.Vertex, 0, next);
        device.DestroyAppendBuffer(next);
        Assert.Equal(before, device.TrackedGpuMemoryBytes);
    }

    [Fact]
    public void CameraTargets_PartialAllocationRollsBackAndDepthCopyIsLazy()
    {
        using var device = new TestDevice(ShaderPreviewBackendKind.Direct3D11) { FailCreation = 4 };
        using var targets = new SceneFrameTargets(device);
        Assert.Throws<InvalidOperationException>(() => targets.Recreate(16, 16, true, true, true));
        Assert.Empty(device.Active);
        Assert.Empty(device.Samplers);
        Assert.False(targets.Matches(16, 16, true, true, true));

        targets.Recreate(16, 16, true, true, true);
        Assert.True(targets.Matches(16, 16, true, true, true));
        Assert.False(targets.Matches(16, 16, true, true, false));
        Assert.False(targets.TransparentDepth.IsValid);
        Assert.Equal(4, device.Active.Count);
        Assert.Equal(2, device.Samplers.Count);
        targets.CopyArrayDepth(targets.Depth);
        var copy = targets.DepthArrayCopy;
        targets.CopyArrayDepth(targets.Depth);
        Assert.Equal(copy, targets.DepthArrayCopy);
        Assert.Equal(5, device.Active.Count);

        targets.Recreate(32, 16, false, false, false);
        Assert.True(targets.TransparentDepth.IsValid);
        Assert.False(targets.DepthArrayCopy.IsValid);
        Assert.Equal(5, device.Active.Count);
        targets.Dispose();
        Assert.Empty(device.Active);
        Assert.Empty(device.Samplers);
    }

    [Fact]
    public void StructuredBufferReflection_ValidatesChunkAndReadsDeclaredStride()
    {
        byte[] bytecode = new byte[68];
        "DXBC"u8.CopyTo(bytecode);
        BinaryPrimitives.WriteUInt32LittleEndian(bytecode.AsSpan(24), 68);
        BinaryPrimitives.WriteUInt32LittleEndian(bytecode.AsSpan(28), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(bytecode.AsSpan(32), 36);
        "SHEX"u8.CopyTo(bytecode.AsSpan(36));
        BinaryPrimitives.WriteUInt32LittleEndian(bytecode.AsSpan(40), 24);
        BinaryPrimitives.WriteUInt32LittleEndian(bytecode.AsSpan(48), 6);
        BinaryPrimitives.WriteUInt32LittleEndian(bytecode.AsSpan(52), (4u << 24) | 162u);
        BinaryPrimitives.WriteUInt32LittleEndian(bytecode.AsSpan(56), 1u << 20);
        BinaryPrimitives.WriteUInt32LittleEndian(bytecode.AsSpan(60), 7);
        BinaryPrimitives.WriteUInt32LittleEndian(bytecode.AsSpan(64), 48);
        var declarations = SceneStructuredBufferReflection.ExtractStructuredBufferStrides(bytecode);
        Assert.Single(declarations);
        Assert.Equal(48, SceneStructuredBufferReflection.FindStructuredStride(declarations, 7));
        Assert.Equal(0, SceneStructuredBufferReflection.FindStructuredStride(declarations, 8));
        BinaryPrimitives.WriteUInt32LittleEndian(bytecode.AsSpan(40), 25);
        Assert.Empty(SceneStructuredBufferReflection.ExtractStructuredBufferStrides(bytecode));
    }

    [Fact]
    public void DeviceSlots_RejectStaleHandlesAfterReuseAndGrowth()
    {
        var table = new D3D11SlotTable<int>(1);
        int previous = table.Add(77);
        Assert.True(table.Remove(previous, out var removed));
        Assert.Equal(77, removed);
        int current = table.Add(99);
        Assert.NotEqual(previous, current);
        for (int i = 0; i < 128; i++)
            table.Add(i);
        Assert.False(table.TryGet(previous, out _));
        Assert.False(table.Remove(previous, out _));
        Assert.True(table.TryGet(current, out int value));
        Assert.Equal(99, value);
        table.Clear();
        Assert.False(table.TryGet(current, out _));
    }

    [Fact]
    public void InternedNativeObject_HasOneFinalReleaseAcrossEquivalentDescriptions()
    {
        var cache = new D3D11ObjectCache<int>();
        Assert.True(cache.Register(1, 42));
        Assert.True(cache.TryAcquire(1, out nint first));
        Assert.Equal((nint)42, first);
        // The COM runtime can intern the same shader or input layout under another key.
        Assert.False(cache.Register(2, 42));
        Assert.True(cache.TryAcquire(2, out nint second));
        Assert.Equal(first, second);
        Assert.False(cache.Release(first));
        Assert.False(cache.Release(second));
        Assert.False(cache.IsLastReference(first));
        Assert.False(cache.Release(second));
        Assert.True(cache.IsLastReference(first));
        Assert.True(cache.Release(first));
        Assert.False(cache.Release(first));
        Assert.False(cache.TryAcquire(1, out _));
        Assert.False(cache.TryAcquire(2, out _));
        Assert.Equal(0, cache.Count);
    }

    [Fact]
    public void MemoryPressure_TracksBuffersTexturesAndStagingUntilTeardown()
    {
        var owner = new D3D11ResourceLifetime();
        try
        {
            owner.TrackGpuMemory(128);
            owner.TrackTexture(128 * 1024);
            owner.TrackStaging(64 * 1024);
            Assert.Equal(new PreviewMemoryMetrics(128, 128 * 1024, 64 * 1024, 0, 0), owner.Metrics);
            owner.ClearStaging();
            owner.ClearStaging();
            Assert.Equal(128 * 1024 + 128L, owner.TrackedBytes);
            owner.UntrackTexture(128 * 1024);
            Assert.Equal(128L, owner.Metrics.BufferBytes);
        }
        finally
        {
            owner.ReleaseAll();
        }
        Assert.Equal(0L, owner.TrackedBytes);
        Assert.Equal(0L, owner.ReportedBytes);
    }

    [Fact]
    public void SharedPresent_RotatesNonblockingAndReleasesOnPassFailure()
    {
        using var device = new TestDevice(ShaderPreviewBackendKind.Direct3D11);
        using var ring = new ScenePresentTargets(device);
        Assert.Throws<InvalidOperationException>(() => SimulateFailedPass(ring));
        Assert.Equal(1, device.Releases);
        Assert.Empty(device.Held);
        using (var frame = ring.Acquire(16, 16, true, 2))
        {
            Assert.Equal(1, frame.Slot);
            Assert.Equal((nint)frame.Texture.Id, frame.SharedHandle);
        }
        Assert.Equal(2, device.Releases);
        device.Busy = true;
        device.Timeouts.Clear();
        Assert.Throws<D3D11SharedPresentBusyException>(() => Submit(ring, 3));
        Assert.Equal(new uint[] { 0, 0, 0, 1 }, device.Timeouts);
        Assert.Equal(2, device.Releases);
        Assert.Equal(3, device.Active.Count);
        Assert.Equal(0, device.Readbacks);
    }

    [Fact]
    public void SharedPresent_PartialRingRollsBackAndRetiredSlotsSurviveThreeFrames()
    {
        using var device = new TestDevice(ShaderPreviewBackendKind.Direct3D11) { FailCreation = 2 };
        using var ring = new ScenePresentTargets(device);
        Assert.Throws<InvalidOperationException>(() => Submit(ring, 1));
        Assert.Empty(device.Active);
        Submit(ring, 2);
        Assert.Equal(3, device.Active.Count);
        Submit(ring, 3, width: 32);
        Assert.Equal(6, device.Active.Count);
        Submit(ring, 5, width: 32);
        Assert.Equal(6, device.Active.Count);
        Submit(ring, 6, width: 32);
        Assert.Equal(3, device.Active.Count);
        ring.Dispose();
        ring.Dispose();
        Assert.Empty(device.Active);
        Assert.Throws<ObjectDisposedException>(() => Submit(ring, 7));
    }

    [Fact]
    public void RapidDeviceChanges_KeepBorrowedTargetsSeparateFromOwnedTextures()
    {
        for (int i = 0; i < 24; i++)
        {
            bool direct = (i & 1) == 0;
            using var device = new TestDevice(direct ? ShaderPreviewBackendKind.Direct3D11 : ShaderPreviewBackendKind.Vulkan);
            using (var targets = new ScenePresentTargets(device))
            {
                if (direct)
                {
                    Submit(targets, i);
                    Assert.Equal(3, device.Active.Count);
                }
                else
                {
                    using (var owned = targets.Acquire(16, 16, false, i))
                        Assert.Equal(-1, owned.Slot);
                    Assert.Single(device.Active);
                    var borrowed = new GpuTextureHandle(8000 + i);
                    targets.SetExternalPresentTarget(borrowed);
                    using var external = targets.Acquire(16, 16, true, i + 1);
                    Assert.Equal(borrowed, external.Texture);
                    Assert.Equal(-1, external.Slot);
                    Assert.Equal((nint)0, external.SharedHandle);
                    Assert.Empty(device.Active);
                }
            }
            Assert.Empty(device.Active);
            Assert.Empty(device.Held);
            Assert.Equal(direct ? 1 : 0, device.Releases);
            Assert.Equal(0, device.Readbacks);
        }
    }

    [Fact]
    public void ReadbackSkipsPublishedPixelsUntilTheViewportFinishesReading()
    {
        using var device = new TestDevice(ShaderPreviewBackendKind.Vulkan);
        var readback = new SceneFrameReadback(device);
        var pixels = readback.AcquireReadbackBuffer(2, 2);
        var buffer = Assert.IsType<SceneFrameReadback.ViewportBuffer>(readback.FindViewportBuffer(pixels));
        var frame = new Scene3DShaderFrame(2, 2, pixels, [], new System.Collections.Generic.HashSet<int>())
        {
            ViewportBuffer = buffer
        };
        pixels.AsSpan().Fill(211);
        Assert.True(buffer.BeginRead(frame));
        buffer.Release(frame);
        for (int i = 0; i < 12; i++)
            readback.AcquireReadbackBuffer(2, 2).AsSpan().Clear();
        Assert.All(pixels, value => Assert.Equal((byte)211, value));
        buffer.EndRead();
        Assert.Same(pixels, readback.AcquireReadbackBuffer(2, 2));
        Assert.Equal(64, readback.ManagedBytes);
    }

    [Fact]
    public void Readback_UsesFourSlotsAndDropsCpuMirrorsOnZeroCopySwitch()
    {
        using var device = new TestDevice(ShaderPreviewBackendKind.Vulkan);
        var readback = new SceneFrameReadback(device);
        var options = Scene3DShaderRenderOptions.UnifiedDefault;
        readback.UpdateReadbackStorage(4, 4, options);
        var source = new GpuTextureHandle(99);
        var first = readback.ReadPresentPixels(source, 4, 4, true);
        for (int i = 0; i < 3; i++)
            Assert.NotSame(first, readback.ReadPresentPixels(source, 4, 4, true));
        Assert.Same(first, readback.ReadPresentPixels(source, 4, 4, true));
        Assert.Equal(256L, readback.ManagedBytes);
        readback.UpdateReadbackStorage(4, 4, options with { RequireCpuReadback = false });
        Assert.Equal(0L, readback.ManagedBytes);
        Assert.Equal(5, device.Readbacks);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Visibility_PreservesZeroToOneFrustumForBothDepthConventions(bool reversed)
    {
        Span<NVector4> planes = stackalloc NVector4[6];
        SceneVisibility.ExtractFrustumPlanes6(NMatrix.Identity, reversed, planes);
        Assert.True(SceneVisibility.AabbIntersectsFrustum(new(-0.5f, -0.5f, 0.25f), new(0.5f, 0.5f, 0.75f), planes));
        Assert.False(SceneVisibility.AabbIntersectsFrustum(new(0, 0, -2), new(1, 1, -1), planes));
        Assert.False(SceneVisibility.AabbIntersectsFrustum(new(0, 0, 2), new(1, 1, 3), planes));
        Assert.True(SceneVisibility.AabbIntersectsSphereSq(NVector3.Zero, NVector3.One, new(2, 1, 1), 1));
    }

    private static void SimulateFailedPass(ScenePresentTargets targets)
    {
        using var frame = targets.Acquire(16, 16, true, 1);
        Assert.Equal(0, frame.Slot);
        throw new InvalidOperationException("Pass failed after acquisition.");
    }

    private static void Submit(ScenePresentTargets targets, long frameId, int width = 16)
    {
        using var frame = targets.Acquire(width, 16, true, frameId);
    }

    private sealed class TestDevice(ShaderPreviewBackendKind kind) : IShaderPreviewDevice
    {
        private int _created;
        public string BackendName => "Presentation test device";
        public ShaderPreviewBackendKind BackendKind => kind;
        public PreviewDeviceCapabilities Capabilities { get; } = new(true, true, true, true, true, true, true, 4, true);
        internal readonly HashSet<int> Active = new();
        internal readonly HashSet<int> Held = new();
        internal readonly HashSet<int> Samplers = new();
        private int _createdSamplers;
        internal readonly List<uint> Timeouts = new();
        internal int FailCreation { get; init; }
        internal bool Busy { get; set; }
        internal int Releases { get; private set; }
        internal int Readbacks { get; private set; }

        public GpuTextureHandle CreateTexture(PreviewTextureDesc desc, ReadOnlySpan<byte> initialData = default,
            ReadOnlySpan<PreviewTextureSubresource> subresources = default)
        {
            if (++_created == FailCreation)
                throw new InvalidOperationException("Simulated allocation failure.");
            Assert.True(Active.Add(_created));
            return new GpuTextureHandle(_created);
        }

        public void DestroyTexture(GpuTextureHandle handle)
        {
            Assert.DoesNotContain(handle.Id, Held);
            Assert.True(Active.Remove(handle.Id));
        }

        public nint GetTextureSharedHandle(GpuTextureHandle handle) => handle.Id;

        public bool AcquireSharedTexture(GpuTextureHandle handle, uint timeoutMs = 100)
        {
            Timeouts.Add(timeoutMs);
            Assert.Contains(handle.Id, Active);
            return !Busy && Held.Add(handle.Id);
        }

        public void ReleaseSharedTexture(GpuTextureHandle handle)
        {
            Assert.True(Held.Remove(handle.Id));
            Releases++;
        }

        public byte[] ReadPixels(GpuTextureHandle source, int width, int height, PreviewTextureFormat format)
        {
            Readbacks++;
            return new byte[width * height * PreviewTextureFormatInfo.GetBytesPerBlock(format)];
        }

        public void ReadPixelsInto(GpuTextureHandle source, int width, int height, PreviewTextureFormat format, Span<byte> destination)
        {
            Readbacks++;
            destination.Clear();
        }

        public void Dispose() { }
        public IDisposable EnterContextScope() => throw new NotSupportedException();
        public GpuBufferHandle CreateBuffer(ReadOnlySpan<byte> initialData, PreviewBufferKind kind, bool mutable = false, int structureStride = 0) => throw new NotSupportedException();
        public void UpdateBuffer(GpuBufferHandle buffer, ReadOnlySpan<byte> data) => throw new NotSupportedException();
        public GpuComputeBufferHandle CreateComputeBuffer(int elementCount, int elementStride) => throw new NotSupportedException();
        public GpuAppendBufferHandle CreateAppendBuffer(int capacity, int elementStride) => throw new NotSupportedException();
        public void UpdateTexture2D(GpuTextureHandle texture, ReadOnlySpan<byte> pixels, int rowPitch, int arraySlice = 0, int mipLevel = 0) => throw new NotSupportedException();
        public GpuSamplerHandle CreateSampler(PreviewSamplerDesc desc)
        {
            Assert.True(Samplers.Add(++_createdSamplers));
            return new GpuSamplerHandle(_createdSamplers);
        }

        public void DestroySampler(GpuSamplerHandle sampler) => Assert.True(Samplers.Remove(sampler.Id));
        public GpuGraphicsPipelineHandle CreateGraphicsPipeline(PreviewGraphicsPipelineDesc desc) => throw new NotSupportedException();
        public GpuComputePipelineHandle CreateComputePipeline(PreviewComputePipelineDesc desc) => throw new NotSupportedException();
        public void ClearBindings() => throw new NotSupportedException();
        public void ClearFrame(GpuTextureHandle colorTarget, GpuTextureHandle depthTarget, int size, bool showBackgroundPattern, float background = 0.18f, float depthValue = 1f) => throw new NotSupportedException();
        public void ClearColor(GpuTextureHandle colorTarget, NVector4 color) => throw new NotSupportedException();
        public void ClearDepth(GpuTextureHandle depthTarget, float value, bool clearStencil = false) => throw new NotSupportedException();
        public void ClearComputeOutput(GpuComputeBufferHandle buffer) => throw new NotSupportedException();
        public void ClearComputeOutput(GpuTextureHandle texture) => throw new NotSupportedException();
        public void SetRenderPass(PreviewRenderPassDesc pass) => throw new NotSupportedException();
        public void SetGeometry(GpuBufferHandle vertexBuffer, GpuBufferHandle indexBuffer, int vertexStride, PreviewPrimitiveTopology topology) => throw new NotSupportedException();
        public void SetTopology(PreviewPrimitiveTopology topology) => throw new NotSupportedException();
        public void BindComputePipeline(GpuComputePipelineHandle pipeline) => throw new NotSupportedException();
        public void SetConstantBuffer(ShaderPreviewProgramKind stage, int slot, GpuBufferHandle buffer) => throw new NotSupportedException();
        public void SetTexture(ShaderPreviewProgramKind stage, int slot, GpuTextureHandle texture) => throw new NotSupportedException();
        public void SetSampler(ShaderPreviewProgramKind stage, int slot, GpuSamplerHandle sampler) => throw new NotSupportedException();
        public void SetStructuredBuffer(ShaderPreviewProgramKind stage, int slot, GpuBufferHandle buffer) => throw new NotSupportedException();
        public void SetStructuredBuffer(ShaderPreviewProgramKind stage, int slot, GpuComputeBufferHandle buffer) => throw new NotSupportedException();
        public void SetStructuredBuffer(ShaderPreviewProgramKind stage, int slot, GpuAppendBufferHandle buffer) => throw new NotSupportedException();
        public void SetComputeOutput(int slot, GpuComputeBufferHandle buffer) => throw new NotSupportedException();
        public void SetComputeOutput(int slot, GpuTextureHandle texture) => throw new NotSupportedException();
        public void DrawIndexed(int indexCount, int startIndex = 0) => throw new NotSupportedException();
        public void DrawVertices(int vertexCount) => throw new NotSupportedException();
        public void DrawAppendPoints(GpuAppendBufferHandle appendBuffer) => throw new NotSupportedException();
        public void Dispatch(uint groupsX, uint groupsY, uint groupsZ) => throw new NotSupportedException();
        public void CopyColor(GpuTextureHandle source, GpuTextureHandle destination, bool resolveMultisample)
        {
            Assert.Contains(source.Id, Active);
            Assert.Contains(destination.Id, Active);
        }
        public void CopySubresource(GpuTextureHandle source, int sourceMip, int sourceSlice, GpuTextureHandle destination, int destinationMip, int destinationSlice) => throw new NotSupportedException();
        public void RequireMultisampling(PreviewTextureFormat format, int sampleCount) => throw new NotSupportedException();
        public void RequireVertexRenderTargetArrayIndex() => throw new NotSupportedException();
    }
}

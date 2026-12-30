using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.Services.Scene3D;
using AssetStudio.Avalonia.Services.Vulkan;
using AssetStudio.Avalonia.ViewModels;
using AssetStudio.ProjectStorage;
using Xunit;
using Backend = AssetStudio.Avalonia.Services.ShaderPreviewBackendKind;

namespace AssetStudio.Tests;

public sealed class SceneGraphicsTransitionTests
{
    [Fact]
    public async Task BackgroundCannotConfirmAChangeBeforeItsGeometryFails()
    {
        var candidate = new ScenePresentationChange(Backend.Vulkan, expectGeometry: true);
        Assert.False(candidate.CanPresentContent(0, preparing: true));
        Assert.False(candidate.Completion.IsCompleted);
        Assert.False(candidate.CanPresentContent(0, preparing: false));
        candidate.Confirm(Backend.Vulkan);
        await Assert.ThrowsAsync<InvalidOperationException>(() => candidate.Completion);
        Assert.True(new ScenePresentationChange(Backend.Vulkan).CanPresentContent(0, preparing: false));
    }

    private static Scene3DShaderFrame Frame(byte[] pixels) =>
        new(2, 2, pixels, [], new HashSet<int>(), IsUnifiedSceneFrame: true);

    [Fact]
    public void NullViewportsAndEmptyReadbackDoNotMakeAnImage()
    {
        var empty = Frame([]);
        Assert.False(ScenePresentationChange.HasPayload(null, Backend.OpenGL, true, false));
        Assert.False(ScenePresentationChange.HasPayload(empty, Backend.OpenGL, true, false));
        Assert.False(ScenePresentationChange.HasPayload(empty, Backend.OpenGL, true, true));
        Assert.False(ScenePresentationChange.HasPayload(Frame(new byte[15]), Backend.OpenGL, true, false));
        Assert.False(ScenePresentationChange.HasPayload(Frame(new byte[16]), Backend.OpenGL, false, false));
        Assert.False(ScenePresentationChange.HasPayload(empty with { Width = int.MaxValue, Height = int.MaxValue },
            Backend.OpenGL, true, true));
        foreach (var api in new[] { Backend.OpenGL, Backend.Direct3D11, Backend.Vulkan })
            Assert.True(ScenePresentationChange.HasPayload(Frame(new byte[16]), api, true, false));
    }

    [Fact]
    public async Task TransportCountersSeparateReadbackFromUploadAndNativeConfirmation()
    {
        using var worker = new Scene3DShaderViewWorker(preferredAdapterLuid: null, enableSharedPresent: false);
        var frame = Frame(new byte[16]);
        worker.RecordViewportReadback(frame);
        frame.CompleteViewportDraw(false);
        var pending = worker.CapturePresentationStats();
        Assert.Equal(Scene3DShaderPresentationPath.Direct3D11Readback, pending.Path);
        Assert.Equal(16, pending.GpuToCpuBytesCopied);
        Assert.Equal(0, pending.CpuToGpuBytesCopied);
        Assert.Equal(0, pending.ReadbackFramesPresented);
        frame.CompleteViewportDraw(true);
        frame.CompleteViewportDraw(true);
        var drawn = worker.CapturePresentationStats();
        Assert.Equal(16, drawn.CpuToGpuBytesCopied);
        Assert.Equal(1, drawn.ReadbackFramesPresented);
        Assert.Equal(0, drawn.ZeroCopyFrames);
        worker.ConfirmD3D11SurfaceUpdate();
        var shared = worker.CapturePresentationStats();
        Assert.Equal(Scene3DShaderPresentationPath.D3D11CompositionSharedHandle, shared.Path);
        Assert.Equal(1, shared.ZeroCopyFrames);
        Assert.Equal(16, shared.GpuToCpuBytesCopied);
        worker.Dispose();
        await worker.Completion;
    }

    [Fact]
    public void ReadbackCannotBeReusedDuringGlUploadOrReleasedByAnOldFrame()
    {
        var storage = new SceneFrameReadback.ViewportBuffer(16);
        var first = Frame(storage.Pixels) with { ViewportBuffer = storage };
        Assert.True(storage.BeginRead(first));
        storage.Release(first);
        Assert.True(storage.InUse);
        Assert.False(storage.BeginRead(first));
        storage.EndRead();
        Assert.False(storage.InUse);
        var next = Frame(storage.Pixels) with { ViewportBuffer = storage };
        storage.Release(first);
        Assert.False(storage.BeginRead(first));
        Assert.True(storage.BeginRead(next));
        storage.EndRead();
        storage.Release(next);
        Assert.False(storage.InUse);
    }

    [Fact]
    public void NativePacketsRequireMatchingSizeAndBackendAndAValidSlot()
    {
        var packet = new VulkanZeroCopyFramePacket(5, 0, 2, 2, PreviewTextureFormat.Rgba8Unorm, true, true,
            new GpuTextureHandle(1), null, null, 0, 17);
        var frame = Frame([]) with { VulkanPresentPacket = packet };
        Assert.True(ScenePresentationChange.HasPayload(frame, Backend.Vulkan, false, false));
        Assert.False(ScenePresentationChange.HasPayload(frame, Backend.Direct3D11, true, true));
        foreach (var stale in new[] { packet with { GenerationId = 0 }, packet with { FrameSequence = 0 },
                     packet with { SlotIndex = -1 }, packet with { Width = 1 }, packet with { VulkanTexture = default } })
            Assert.False(ScenePresentationChange.HasPayload(frame with { VulkanPresentPacket = stale }, Backend.Vulkan, true, true));
        var d3d = Frame([]) with { SharedPresentHandle = 1, PresentSlotIndex = 0 };
        Assert.True(ScenePresentationChange.HasPayload(d3d, Backend.Direct3D11, false, false));
        Assert.False(ScenePresentationChange.HasPayload(d3d, Backend.OpenGL, true, true));
        Assert.False(ScenePresentationChange.HasPayload(d3d with { PresentSlotIndex = -1 }, Backend.Direct3D11, true, false));
    }

    [Fact]
    public void OldProducerSupersededFrameOrResizeCannotAcknowledgeNewSession()
    {
        Assert.False(ScenePresentationChange.IsCurrent(3, 4, 8, 8, 8, 8, (8, 8)));
        Assert.False(ScenePresentationChange.IsCurrent(4, 4, 7, 8, 8, 8, (8, 8)));
        Assert.False(ScenePresentationChange.IsCurrent(4, 4, 8, 8, 8, 8, (4, 8)));
        Assert.False(ScenePresentationChange.IsCurrent(4, 4, 8, 8, 8, 8, (8, 4)));
        Assert.True(ScenePresentationChange.IsCurrent(4, 4, 8, 8, 8, 8, (8, 8)));
    }

    [Fact]
    public async Task ViewportMustDrawBeforeApprovalAndRepaintsDoNotAcknowledgeTwice()
    {
        var change = new ScenePresentationChange(Backend.OpenGL);
        var frame = Frame(new byte[16]);
        int calls = 0;
        frame.ObserveViewportDraw(ok =>
        {
            ++calls;
            if (ok) change.Confirm(Backend.OpenGL);
        });
        change.Submitted();
        Assert.False(change.Completion.IsCompleted);
        frame.CompleteViewportDraw(true);
        await change.Completion;
        frame.CompleteViewportDraw(true);
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task OccupiedTransportStartsTheDeadlineBeforeAFirstSubmission()
    {
        var change = new ScenePresentationChange(Backend.OpenGL);
        var waiting = change.WaitAsync(TimeSpan.Zero, CancellationToken.None);
        change.TransportBusy();
        change.TransportBusy();
        await Assert.ThrowsAsync<TimeoutException>(() => waiting);
    }

    [Fact]
    public void RollbackPixelsSurviveProducerReuse()
    {
        var bytes = new byte[16];
        bytes[15] = 234;
        var copy = AssetStudio.Avalonia.MeshPreviewControl.CopyViewportPixels(Frame(bytes));
        bytes[15] = 0;
        Assert.Equal(234, copy.RgbaPixels[15]);
        Assert.Null(copy.ViewportBuffer);
    }

    [Fact]
    public async Task CompositorDeadlineStartsAtSubmissionAndCannotBeResurrectedByOldWorker()
    {
        var change = new ScenePresentationChange(Backend.Vulkan);
        var waiting = change.WaitAsync(TimeSpan.Zero, CancellationToken.None);
        Assert.False(waiting.IsCompleted);
        change.Submitted();
        await Assert.ThrowsAsync<TimeoutException>(() => waiting);
        change.Cancel();
        change.Confirm(Backend.Vulkan);
        Assert.True(change.Completion.IsCanceled);
        var wrongRenderer = new ScenePresentationChange(Backend.Vulkan);
        wrongRenderer.Confirm(Backend.Direct3D11);
        await Assert.ThrowsAsync<InvalidOperationException>(() => wrongRenderer.Completion);
    }

    [Theory]
    [InlineData("draw")]
    [InlineData("cancel")]
    [InlineData("accept")]
    public async Task ProbeAloneCannotPersistASceneRenderer(string result)
    {
        var selected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var change = new ScenePresentationChange(Backend.OpenGL);
        var session = new GraphicsSession(_ => null);
        var settings = new AppSettings();
        new GraphicsPreferences(Backend.Vulkan, ShaderTranslationPolicy.Compatibility).Write(settings);
        int saves = 0, restores = 0;
        using var model = new GraphicsSettingsViewModel(new LocalizationService(), session, Probe);
        model.Configure(settings, choice => { ++saves; choice.Write(settings); }, () => { });
        model.ApplySceneAsync = (_, token) =>
        {
            selected.SetResult();
            return change.Completion.WaitAsync(token);
        };
        model.RestoreScene = () => ++restores;
        model.RendererIndex = Array.IndexOf(model.Renderers, "OpenGL");
        var pending = model.ApplyCommand.ExecuteAsync();
        await selected.Task;
        Assert.Equal(Backend.OpenGL, session.Preferences.Renderer);
        Assert.Equal(Backend.Vulkan, GraphicsPreferences.Read(settings, out _).Renderer);
        Assert.Equal(0, saves);
        if (result == "draw") change.Fail(new InvalidOperationException("draw failed"));
        else if (result == "cancel") model.CancelCommand.Execute(null);
        else change.Confirm(Backend.OpenGL);
        await pending;
        change.Confirm(Backend.OpenGL);
        var expected = result == "accept" ? Backend.OpenGL : Backend.Vulkan;
        Assert.Equal(expected, GraphicsPreferences.Read(settings, out _).Renderer);
        Assert.Equal(expected, session.Preferences.Renderer);
        Assert.Equal(result == "accept" ? 1 : 0, saves);
        Assert.Equal(result == "accept" ? 0 : 1, restores);
        if (result == "draw") Assert.Contains("draw failed", model.Status);
    }

    [Fact]
    public async Task BlockedPresentationRejectsBeforeSessionMutationAndWorkerTeardown()
    {
        var session = new GraphicsSession(_ => null);
        var settings = new AppSettings();
        new GraphicsPreferences(Backend.Vulkan, ShaderTranslationPolicy.Compatibility).Write(settings);
        int saves = 0, refreshes = 0, switches = 0, restores = 0;
        using var model = new GraphicsSettingsViewModel(new LocalizationService(), session, Probe);
        model.Configure(settings, _ => ++saves, () => ++refreshes);
        model.RendererIndex = Array.IndexOf(model.Renderers, "OpenGL");
        model.PrepareSceneChangeAsync = _ => Task.FromException(new TimeoutException("pending presentation"));
        model.ApplySceneAsync = (_, _) => { ++switches; return Task.CompletedTask; };
        model.RestoreScene = () => ++restores;
        var generation = session.Generation;
        await model.ApplyCommand.ExecuteAsync();
        Assert.Contains("pending presentation", model.Status);
        Assert.Equal(generation, session.Generation);
        Assert.Equal(Backend.Vulkan, session.Preferences.Renderer);
        Assert.Equal((0, 0, 0, 0), (saves, refreshes, switches, restores));
    }

    private static GraphicsProbeResult Probe(GraphicsRoute route, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var pixels = new byte[8 * 8 * 4];
        for (int i = 0; i < pixels.Length; i += 4) pixels[i] = pixels[i + 3] = byte.MaxValue;
        return new(route.Backend!.Value, "adapter", "API", "profile",
            new(false, false, false, false, false, false, false, 1, true), pixels, 8);
    }
}

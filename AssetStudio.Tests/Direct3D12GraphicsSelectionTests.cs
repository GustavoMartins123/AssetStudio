using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.Services.Scene3D;
using AssetStudio.Avalonia.ViewModels;
using AssetStudio.ProjectStorage;
using Xunit;
using Backend = AssetStudio.Avalonia.Services.ShaderPreviewBackendKind;
using Policy = AssetStudio.Avalonia.Services.ShaderTranslationPolicy;
using Support = AssetStudio.Avalonia.Services.ShaderPreviewBackendSupport;

namespace AssetStudio.Tests;

public sealed class Direct3D12GraphicsSelectionTests
{
    [Theory]
    [InlineData("d3d12")]
    [InlineData("DX12")]
    [InlineData("Direct3D12")]
    public void RealRegistrationRequiresExplicitSelectionEvenWithHardwarePresentation(string setting)
    {
        var registration = Assert.Single(ShaderPreviewRendererFactory.GetRegisteredBackends(),
            backend => backend.Kind == Backend.Direct3D12);
        Assert.False(registration.AutomaticSelection);
        int probes = 0, attempts = 0;
        var test = registration with
        {
            Probe = () => { ++probes; return Support.HardwarePresentation; },
            CreateDevice = () => { ++attempts; throw new InvalidOperationException("adapter removed"); }
        };
        string? requested = null;
        var factory = new ShaderPreviewRendererFactory(() => [test], () => requested, () => true);
        Assert.Null(factory.PreferredBackend);
        Assert.Throws<PlatformNotSupportedException>(() => factory.CreateDevice());
        Assert.Equal((0, 0), (probes, attempts));
        requested = setting;
        Assert.Equal(Backend.Direct3D12, factory.PreferredBackend);
        Assert.Equal("adapter removed", Assert.Throws<InvalidOperationException>(() => factory.CreateDevice()).Message);
        Assert.Equal((1, 1), (probes, attempts));
    }

    [Fact]
    public void NonWindowsPreferencesRemainReadableWithoutLoadingADevice()
    {
        var settings = new AppSettings { GraphicsRenderer = "dx12" };
        var session = new GraphicsSession(_ => null);
        using var model = new GraphicsSettingsViewModel(new LocalizationService(), session,
            (_, _) => throw new InvalidOperationException("Unexpected probe"), windows: false);
        model.Configure(settings, _ => throw new InvalidOperationException("Unexpected save"), () => { });
        Assert.DoesNotContain("Direct3D 12", model.Renderers);
        Assert.Equal(Backend.Direct3D12, session.Capture().Backend);
        Assert.False(session.CanShareSurface(Backend.Direct3D12));
        Assert.Equal("dx12", settings.GraphicsRenderer);
    }

    [Fact]
    public async Task EveryDirectedSwitchRequiresANewViewportConfirmationBeforeSaving()
    {
        Backend[] path =
        [
            Backend.Direct3D12, Backend.Direct3D11, Backend.Vulkan, Backend.OpenGL, Backend.Direct3D12,
            Backend.Vulkan, Backend.Direct3D11, Backend.OpenGL, Backend.Vulkan, Backend.Direct3D12,
            Backend.OpenGL, Backend.Direct3D11, Backend.Direct3D12
        ];
        var seen = new HashSet<(Backend, Backend)>();
        var session = new GraphicsSession(_ => null) { WindowsSurfaceBackend = Backend.Direct3D11 };
        var settings = new AppSettings { GraphicsRenderer = "d3d12" };
        int confirmed = 0, saves = 0;
        using var model = new GraphicsSettingsViewModel(new LocalizationService(), session, Probe, windows: true);
        model.Configure(settings, choice => { ++saves; choice.Write(settings); }, () => { });
        for (int i = 1; i < path.Length; ++i)
        {
            var previous = path[i - 1];
            var next = path[i];
            Assert.True(seen.Add((previous, next)));
            var change = new ScenePresentationChange(next, expectGeometry: true);
            var frame = new Scene3DShaderFrame(2, 2, new byte[16], [], new HashSet<int> { 1 }, IsUnifiedSceneFrame: true);
            long old = session.Generation;
            model.ApplySceneAsync = (actual, token) =>
            {
                Assert.Equal(next, actual);
                Assert.Equal(previous, GraphicsPreferences.Read(settings, out _).Renderer);
                Assert.Equal(next, session.Preferences.Renderer);
                Assert.Equal(old + 1, session.Generation);
                Assert.True(change.CanPresentContent(1, false));
                Assert.False(ScenePresentationChange.HasPayload(frame, next, false, false));
                Assert.True(ScenePresentationChange.HasPayload(frame, next, true, false));
                Assert.False(ScenePresentationChange.IsCurrent((int)old, (int)session.Generation, 1, 1, 2, 2, (2, 2)));
                frame.ObserveViewportDraw(drawn =>
                {
                    Assert.True(drawn);
                    ++confirmed;
                    change.Confirm(actual);
                });
                change.Submitted();
                Assert.False(change.Completion.IsCompleted);
                frame.CompleteViewportDraw(true);
                frame.CompleteViewportDraw(true);
                return change.Completion.WaitAsync(token);
            };
            await model.OpenCommand.ExecuteAsync();
            Assert.Equal(previous, model.Selected.Renderer);
            model.RendererIndex = Index(model, next);
            await model.ApplyCommand.ExecuteAsync();
            Assert.Equal(i, saves);
            Assert.Equal(i, confirmed);
            Assert.Equal(next, GraphicsPreferences.Read(settings, out _).Renderer);
            Assert.Equal(Backend.Direct3D11, session.WindowsSurfaceBackend);
            Assert.Equal(next == Backend.Direct3D11, session.CanShareSurface(next));
        }
        Assert.Equal(12, seen.Count);
    }

    [Theory]
    [InlineData("cancel")]
    [InlineData("old worker")]
    [InlineData("wrong backend")]
    [InlineData("software")]
    [InlineData("override")]
    public async Task UnconfirmedDirect3D12SwitchPreservesPreviousPreference(string failure)
    {
        var session = new GraphicsSession(name => failure == "override" && name == ShaderPreviewRendererFactory.BackendOverrideEnvVar
            ? "vulkan" : null);
        var settings = new AppSettings { GraphicsRenderer = "Vulkan" };
        int saves = 0, restores = 0;
        using var model = new GraphicsSettingsViewModel(new LocalizationService(), session, (route, token) =>
        {
            var result = Probe(route, token);
            return failure switch
            {
                "software" => result with { Capabilities = result.Capabilities with { IsSoftwareRenderer = true } },
                "wrong backend" => result with { Backend = Backend.Direct3D11 },
                _ => result
            };
        }, windows: true);
        model.Configure(settings, _ => ++saves, () => { });
        model.RestoreScene = () => ++restores;
        model.ApplySceneAsync = (backend, token) =>
        {
            var change = new ScenePresentationChange(backend);
            change.Submitted();
            if (failure == "cancel") model.CancelCommand.Execute(null);
            else change.Confirm(Backend.Vulkan);
            return change.Completion.WaitAsync(token);
        };
        model.RendererIndex = Index(model, Backend.Direct3D12);
        await model.ApplyCommand.ExecuteAsync();
        Assert.Equal(0, saves);
        Assert.Equal(failure is "cancel" or "old worker" ? 1 : 0, restores);
        Assert.Equal(Backend.Vulkan, session.Preferences.Renderer);
        await model.OpenCommand.ExecuteAsync();
        Assert.Equal(Backend.Vulkan, model.Selected.Renderer);
        Assert.Equal("Vulkan", settings.GraphicsRenderer);
    }

    private static int Index(GraphicsSettingsViewModel model, Backend backend)
    {
        string label = backend switch
        {
            Backend.Direct3D11 => "Direct3D 11",
            Backend.Direct3D12 => "Direct3D 12",
            _ => backend.ToString()
        };
        int index = Array.IndexOf(model.Renderers, label);
        Assert.True(index >= 0, label);
        return index;
    }

    private static GraphicsProbeResult Probe(GraphicsRoute route, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var pixels = new byte[8 * 8 * 4];
        for (int n = 0; n < pixels.Length; n += 4) pixels[n] = pixels[n + 3] = 255;
        return new(route.Backend!.Value, "adapter", "api", "profile",
            new(false, false, false, false, false, false, false, 1, false), pixels, 8);
    }
}

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.Services.Preview.Pipeline;
using AssetStudio.Avalonia.Services.Scene3D;
using AssetStudio.Avalonia.Services.Shaders.Preparation;
using AssetStudio.Avalonia.ViewModels;
using AssetStudio.ProjectStorage;
using Xunit;
using Xunit.Abstractions;
using Backend = AssetStudio.Avalonia.Services.ShaderPreviewBackendKind;
using Policy = AssetStudio.Avalonia.Services.ShaderTranslationPolicy;

namespace AssetStudio.Tests.Shaders.SpirV;

public sealed class GraphicsRoutingTests
{
    [Fact]
    public void PreviewSelectionCannotReconfigureTheWindowsCompositor()
    {
        var session = new GraphicsSession(_ => null) { WindowsSurfaceBackend = Backend.Direct3D11 };
        foreach (var backend in new[] { Backend.OpenGL, Backend.Vulkan, Backend.Direct3D11 })
        {
            session.Set(new(backend, Policy.Compatibility));
            Assert.Equal(backend, session.Capture().Backend);
            Assert.Equal(backend == Backend.Direct3D11, session.CanShareSurface(backend));
            Assert.Equal(Backend.Direct3D11, session.WindowsSurfaceBackend);
        }
    }

    [Fact]
    public void ExplicitSessionSettingsHavePriorityWithoutBeingSaved()
    {
        var values = new Dictionary<string, string?>
        {
            ["ASSETSTUDIO_SHADER_BACKEND"] = "gl",
            ["ASSETSTUDIO_OPENGL_SPIRV_SOURCE"] = "1"
        };
        var session = new GraphicsSession(name => values[name]);
        session.Set(new(Backend.Direct3D11, Policy.Automatic));
        var temporary = new GraphicsPreferences(Backend.Vulkan, Policy.Prefer);
        var legacy = session.Capture(temporary);
        Assert.True(legacy.UsesOpenGlSpirvSource);
        Assert.Equal(Backend.OpenGL, legacy.Decide(true).Backend);
        Assert.True(legacy.Decide(true).Translate);
        values["ASSETSTUDIO_OPENGL_SPIRV_SOURCE"] = "0";
        Assert.False(session.Capture(temporary).WithPolicy(Policy.Require).Decide(false).Translate);
        values["ASSETSTUDIO_OPENGL_SPIRV_SOURCE"] = "1";
        values["ASSETSTUDIO_SHADER_BACKEND"] = null;
        Assert.False(session.Capture(temporary).UsesOpenGlSpirvSource);
        Assert.Equal(Backend.Vulkan, session.Capture(temporary).Backend);
        Assert.Equal(Backend.Direct3D11, session.Capture().Backend);
        Assert.Equal(Policy.Automatic, session.Preferences.Policy);
        values["ASSETSTUDIO_SHADER_BACKEND"] = "bad";
        Assert.Throws<NotSupportedException>(() => session.Capture().Decide(false).EnsureSupported());
        values["ASSETSTUDIO_SHADER_BACKEND"] = null;
        values["ASSETSTUDIO_OPENGL_SPIRV_SOURCE"] = "bad";
        Assert.True(session.Capture().Decide(false).Rejected);
        values["ASSETSTUDIO_OPENGL_SPIRV_SOURCE"] = null;
        Assert.False(session.Capture().Decide(false).Rejected);
    }

    [Fact]
    public void DirectProgramsAndExperimentalProfilesHaveDifferentEligibility()
    {
        var old = new GraphicsRoute(null, Policy.Compatibility);
        Assert.Equal(Backend.Direct3D11, old.Decide(false, available: Backend.Direct3D11).Backend);
        Assert.Equal(Backend.Vulkan, old.Decide(true, available: Backend.Direct3D11).Backend);
        Assert.False(old.Decide(true).Translate);
        var auto = new GraphicsRoute(Backend.OpenGL, Policy.Automatic);
        Assert.False(auto.Decide(false, validatedTranslation: true).Translate);
        Assert.True(auto.Decide(true).Rejected);
        Assert.True(auto.Decide(true, validatedTranslation: true).Translate);
        Assert.True(auto.Decide(true, supportsProfile: false, validatedTranslation: true).Rejected);
        Assert.True(auto.WithPolicy(Policy.Require).Decide(false).Translate);
        Assert.True(auto.WithPolicy(Policy.Require).Decide(false, supportsProfile: false).Rejected);
        Assert.True(auto.Decide(false, Backend.Vulkan).Rejected);
        Assert.True(new GraphicsRoute(Backend.Vulkan, Policy.Require).Decide(true).Rejected);
        Assert.NotNull(new GraphicsRoute(Backend.Vulkan, Policy.Prefer).Decide(true).Reason);
        Assert.True(new GraphicsRoute(null, Policy.Require).Decide(false).Rejected);
    }

    [Fact]
    public void SceneSummariesArePublishedAsACompleteFrameAndCountRepeatedDraws()
    {
        var frame = new SceneShaderRoutes();
        var shader = new ShaderExecutionRecord(Backend.OpenGL, "same", "VS+PS", "SpirV", "GLSL 450", true, null, false);
        frame.Begin();
        foreach (var path in Enum.GetValues<SceneShaderPath>())
            frame.Add((int)path, 3, path, path == SceneShaderPath.Translated ? shader : null);
        frame.Add(15, 4, SceneShaderPath.Translated, shader);
        Assert.Equal(default, frame.Counts);
        frame.Publish();
        Assert.Equal(new SceneShaderCounts(1, 2, 1, 1, 1, 1), frame.Counts);
        var previous = frame.Filter(SceneShaderPath.Translated);
        frame.Begin();
        Assert.Equal(2, frame.Counts.Translated);
        frame.Publish();
        Assert.Equal(default, frame.Counts);
        Assert.Empty(frame.Filter(SceneShaderPath.Translated));
        Assert.Equal(2, previous.Length);
        Assert.All(previous, item => Assert.Same(shader, item.Program));
    }

    [Fact]
    public void PoolUsesTheDecisionAndSeparatesPolicyAndGeneration()
    {
        var key = SharedPreviewDeviceKey.Default;
        var session = new GraphicsSession(_ => null);
        session.Set(new(Backend.OpenGL, Policy.Prefer));
        var route = session.Capture();
        var first = key.ForPreview(route, true, Backend.Direct3D11);
        Assert.Equal(route.Decide(true).Backend, first.PreferredBackend);
        Assert.True(first.TranslateSpirv);
        Assert.Equal(first, key.ForPreview(route, false, null));
        Assert.NotEqual(first, key.ForPreview(route.WithPolicy(Policy.Require), true, null));
        session.Set(default);
        Assert.Equal(Backend.Vulkan, key.ForPreview(session.Capture(), true, null).PreferredBackend);
        session.Set(new(Backend.OpenGL, Policy.Prefer));
        Assert.NotEqual(first, key.ForPreview(session.Capture(), true, Backend.Direct3D11));
    }

    [Fact]
    public async Task ScopedDecisionsAndDiagnosticsDoNotLeakBetweenConcurrentRequests()
    {
        var session = new GraphicsSession(_ => null);
        var outer = session.Capture();
        using var scope = GraphicsRouting.Push(outer);
        var tasks = new[] { Backend.OpenGL, Backend.Direct3D11 }.Select(async backend =>
        {
            var request = session.Capture(new(backend, Policy.Require));
            using var inner = GraphicsRouting.Push(request);
            await Task.Yield();
            Assert.Same(request, GraphicsRouting.Current);
            request.Report(backend, "same", "VS+PS", "SpirV", backend.ToString(), true);
            Assert.Equal(backend, request.Executions.Find("same", "VS+PS")!.Backend);
            Assert.Null(request.Executions.Find("same", "CS"));
        });
        await Task.WhenAll(tasks);
        Assert.Same(outer, GraphicsRouting.Current);
        Assert.Null(outer.LastExecution);
    }

    [Fact]
    public void PreferredTranslationTriesTheCompatibleProgramExactlyOnce()
    {
        var route = new GraphicsRoute(Backend.Direct3D11, Policy.Prefer);
        var request = new DevicePipelineRoute(route, Backend.Direct3D11, "p", "VS+PS", "Dxbc", true);
        int generated = 0, original = 0;
        int Fail() { ++generated; throw new NotSupportedException("layout"); }
        int Direct() => ++original;
        Assert.Equal(1, request.Create(Fail, Direct));
        Assert.Equal("layout", route.LastExecution!.Reason);
        Assert.False(route.LastExecution.Translated);
        var strict = request with { Route = route.WithPolicy(Policy.Require) };
        Assert.Throws<NotSupportedException>(() => strict.Create(Fail, Direct));
        Assert.True(strict.Route.LastExecution!.Rejected);
        Assert.Equal(1, original);
        Assert.Equal(2, generated);
        Assert.Throws<OperationCanceledException>(() => request.Create(() => throw new OperationCanceledException(), Direct));
        Assert.Equal(1, original);
    }

    [Fact]
    public async Task OldSettingsCancelTestApplyReopenAndRestoreDefaults()
    {
        var settings = JsonSerializer.Deserialize<AppSettings>("""{"SelectedTheme":"Dark"}""")!;
        Assert.Equal(default, GraphicsPreferences.Read(settings, out _));
        var session = new GraphicsSession(_ => null);
        int saves = 0, changes = 0;
        using var model = new GraphicsSettingsViewModel(new LocalizationService("pt-BR"), session, PixelProbe);
        model.Configure(settings, p => { p.Write(settings); ++saves; }, () => ++changes);
        model.RendererIndex = Array.IndexOf(model.Renderers, "OpenGL");
        model.PolicyIndex = (int)Policy.Require;
        await model.TestCommand.ExecuteAsync();
        Assert.Contains("8 × 8", model.Status);
        Assert.Equal(0, saves);
        model.CancelCommand.Execute(null);
        Assert.Equal(default, model.Selected);
        model.RendererIndex = Array.IndexOf(model.Renderers, "OpenGL");
        model.PolicyIndex = (int)Policy.Prefer;
        await model.ApplyCommand.ExecuteAsync();
        Assert.Equal(1, saves);
        Assert.Equal(1, changes);
        var saved = JsonSerializer.Deserialize<AppSettings>(JsonSerializer.Serialize(settings))!;
        Assert.Equal("Dark", saved.SelectedTheme);
        Assert.Equal(new GraphicsPreferences(Backend.OpenGL, Policy.Prefer), GraphicsPreferences.Read(saved, out _));
        model.DefaultsCommand.Execute(null);
        await model.ApplyCommand.ExecuteAsync();
        Assert.Equal(default, session.Preferences);
        saved.ShaderTranslation = "999";
        saved.GraphicsRenderer = "removed";
        Assert.Equal(default, GraphicsPreferences.Read(saved, out var warning));
        Assert.NotNull(warning);
    }

    [Fact]
    public async Task FailedProbeInvalidPixelsAndSupersededRequestsPreserveSettings()
    {
        var session = new GraphicsSession(_ => null);
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int saves = 0;
        using var model = new GraphicsSettingsViewModel(new LocalizationService(), session, PixelProbe);
        model.Configure(new AppSettings(), _ => ++saves, () => { });
        model.PolicyIndex = (int)Policy.Require;
        model.ValidatePreviewAsync = (_, _) => Task.FromException(new InvalidOperationException("first frame"));
        await model.ApplyCommand.ExecuteAsync();
        Assert.Contains("first frame", model.Status);
        model.ValidatePreviewAsync = async (_, _) => { start.SetResult(); await finish.Task; };
        var pending = model.ApplyCommand.ExecuteAsync();
        await start.Task;
        model.CancelCommand.Execute(null);
        finish.SetResult();
        await pending;
        Assert.Equal(0, saves);
        Assert.Equal(default, session.Preferences);
        var invalid = PixelProbe(session.Capture(), default).Pixels;
        invalid[^1] = 0;
        Assert.Throws<InvalidOperationException>(() => GraphicsConfigurationProbe.Verify(invalid));
        using var absent = new GraphicsSettingsViewModel(new LocalizationService(), session,
            (_, _) => throw new PlatformNotSupportedException("removed GPU"));
        absent.Configure(new AppSettings(), _ => ++saves, () => { });
        await absent.ApplyCommand.ExecuteAsync();
        Assert.Contains("removed GPU", absent.Status);
        Assert.Equal(0, saves);
    }

    private static GraphicsProbeResult PixelProbe(GraphicsRoute route, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var pixels = new byte[8 * 8 * 4];
        for (int i = 0; i < pixels.Length; i += 4) pixels[i] = pixels[i + 3] = 255;
        return new(route.Backend ?? Backend.OpenGL, "adapter", "api", "profile",
            new(false, false, false, false, false, false, false, 1, true), pixels, 8);
    }
}

public sealed class GraphicsConfigurationDeviceTests(ITestOutputHelper output)
{
    [Theory]
    [InlineData("OpenGL")]
    [InlineData("Vulkan")]
    [Trait("Category", "Graphics")]
    public async Task DesktopDeviceCanPresentToAnIndependentCompositor(string name)
    {
        var backend = Enum.Parse<Backend>(name);
        using var scope = GraphicsRouting.Push(new GraphicsRoute(backend, Policy.Prefer));
        using var worker = backend == Backend.OpenGL
            ? new Scene3DShaderViewWorker(viewport: null)
            : Scene3DShaderViewWorker.CreateForVulkanViewport(new());
        var frame = await worker.ScheduleRender((renderer, token) =>
        {
            Assert.Equal(backend, renderer.BackendKind);
            Assert.False(renderer.SupportsSharedPresent);
            var identity = System.Numerics.Matrix4x4.Identity;
            return renderer.Render([], identity, identity, System.Numerics.Vector3.Zero, 8, 8, 0, token,
                Scene3DShaderRenderOptions.UnifiedDefault with
                {
                    UseSharedPresent = false, RequireCpuReadback = true, ReuseReadbackBuffer = true,
                    EnableShadows = false, EnableSkybox = false
                });
        });
        Assert.Equal(backend, worker.ActiveBackendKind);
        if (backend == Backend.OpenGL) Assert.NotNull(worker.OpenGlTargetProfile);
        else Assert.NotNull(worker.VulkanTargetProfile);
        Assert.Null(frame.OpenGlPresentPacket);
        Assert.Equal(8 * 8 * 4, frame.RgbaPixels.Length);
        worker.RecordViewportReadback(frame);
        var stats = worker.CapturePresentationStats();
        Assert.Equal(backend == Backend.OpenGL
            ? Scene3DShaderPresentationPath.OpenGlReadback : Scene3DShaderPresentationPath.VulkanReadback, stats.Path);
        Assert.Equal(256, stats.GpuToCpuBytesCopied);
        Assert.Equal(0, stats.ZeroCopyFrames);
    }

    [Fact]
    [Trait("Category", "Graphics")]
    public void VerifyRequiredDeviceAndProfile()
    {
        var setting = Environment.GetEnvironmentVariable("ASSETSTUDIO_TEST_GRAPHICS_ROUTE");
        var route = GraphicsRouting.Current;
        if (!string.IsNullOrWhiteSpace(setting))
        {
            string[] parts = setting.Split('/');
            route = new GraphicsRoute(Enum.Parse<Backend>(parts[0]), Enum.Parse<Policy>(parts[1]));
        }
        var result = GraphicsConfigurationProbe.Test(route, default);
        if (route.Backend.HasValue) Assert.Equal(route.Backend, result.Backend);
        Assert.Equal(256, result.Pixels.Length);
        GraphicsConfigurationProbe.Verify(result.Pixels);
        if (route.Policy == Policy.Require)
            Assert.True(route.LastExecution is { Translated: true, Rejected: false });
        output.WriteLine($"{result.Adapter} · {result.Api} · {result.Profile} · RGBA {Convert.ToHexString(result.Pixels.AsSpan(0, 4))}");
    }
}

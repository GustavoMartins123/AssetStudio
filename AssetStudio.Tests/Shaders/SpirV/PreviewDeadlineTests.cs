using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.Services.Preview.Pipeline;
using AssetStudio.Avalonia.ViewModels;
using Xunit;
using NumericsVector3 = System.Numerics.Vector3;
using NumericsVector4 = System.Numerics.Vector4;

namespace AssetStudio.Tests.Shaders.SpirV;

public sealed class PreviewDeadlineTests
{
    [Fact]
    public void DeviceReuseRequiresTheSameBackendAndSourceMode()
    {
        var key = new SharedPreviewDeviceKey(AdapterLuid: 17, SingleThreaded: true);
        var first = key.ForPreview("Direct3D11", false, false);
        var direct = key.ForPreview("OpenGL", false, false);
        var translated = key.ForPreview("OpenGL", true, true);
        var native = key.ForPreview(null, true, false);
        Assert.Equal(4, new HashSet<SharedPreviewDeviceKey> { first, direct, translated, native }.Count);
        Assert.Equal(first, key.ForPreview("Direct3D11", false, false));
        Assert.Contains(ShaderPreviewRendererFactory.GetAllBuiltInBackends(), item => item.Kind == first.PreferredBackend);
        Assert.Equal(ShaderPreviewBackendKind.Vulkan, native.PreferredBackend);
        Assert.Equal(ShaderPreviewBackendKind.OpenGL, translated.PreferredBackend);
        Assert.True(translated.TranslateSpirv);
        Assert.Equal(key.AdapterLuid, translated.AdapterLuid);
        Assert.True(translated.SingleThreaded);
        Assert.Throws<NotSupportedException>(() => key.ForPreview("OpenGL", true, false));
        Assert.Throws<NotSupportedException>(() => first.ForPreview("OpenGL", true, true));
        Assert.Throws<NotSupportedException>(() => key.ForPreview("invalid", false, false));
    }

    [Fact]
    public async Task ExpiredRequestCannotReplaceARecoveredPreview()
    {
        var reported = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var recovered = new TaskCompletionSource<ShaderPreviewFrame>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var gate = new ManualResetEventSlim();
        using var preview = new ShaderPreviewViewModel(action => action(), new Factory());
        preview.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(preview.Error) && preview.Error is { } error)
                reported.TrySetResult(error);
            if (e.PropertyName == nameof(preview.Frame) && preview.Frame is { } frame)
                recovered.TrySetResult(frame);
        };
        var scene = new ShaderPreviewScene("bounded", ShaderPreviewGeometry.ScreenQuad, false, [], NumericsVector3.Zero,
            [new ShaderPreviewLight(NumericsVector3.UnitY, NumericsVector3.One)], new Dictionary<string, NumericsVector4>(),
            new Dictionary<string, ShaderPreviewTexture>(), [], BuiltInLightingPass.None, null, new HashSet<string>());
        preview.FirstFrameTimeout = TimeSpan.FromMilliseconds(25);
        try
        {
            preview.Open(token => { gate.Wait(token); return scene; });
            string message = await reported.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Contains("25 ms", message, StringComparison.Ordinal);
            Assert.Null(preview.Frame);
            preview.FirstFrameTimeout = null;
            preview.Open(_ => scene);
            var frame = await recovered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Same(frame, preview.Frame);
            Assert.Null(preview.Error);
        }
        finally { gate.Set(); }
    }

    private sealed class Factory : IShaderPreviewRendererFactory
    {
        public bool IsAvailable => true;
        public ShaderPreviewBackendKind? PreferredBackend => ShaderPreviewBackendKind.OpenGL;
        public string? PreferredBackendName => "OpenGL";
        public IShaderPreviewRenderer Create(ShaderPreviewScene scene) => new Renderer();
    }

    private sealed class Renderer : IShaderPreviewRenderer
    {
        public string BackendName => "OpenGL";
        public ShaderPreviewBackendKind BackendKind => ShaderPreviewBackendKind.OpenGL;
        public ShaderPreviewFrame Render(ShaderPreviewCamera camera, CancellationToken token, float time = 0,
            float deltaTime = 0, bool resetMotionHistory = false) => new(1, 1, [255, 0, 0, 255]);
        public void Dispose() { }
    }
}

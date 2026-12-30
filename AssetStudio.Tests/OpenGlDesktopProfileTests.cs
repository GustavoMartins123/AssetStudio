using System;
using System.Text.Json;
using System.Threading;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.Services.Dxbc;
using AssetStudio.Avalonia.Services.OpenGl;
using AssetStudio.Avalonia.Services.Scene3D;
using AssetStudio.Avalonia.ViewModels;
using Xunit;
using Xunit.Abstractions;

namespace AssetStudio.Tests;

public sealed class OpenGlDesktopProfileTests(ITestOutputHelper output)
{
    private static OpenGlDesktopProfile Profile => new()
    {
        Vendor = "Test", Api = "WGL", Renderer = "Test device", Version = "4.5",
        ShadingLanguage = "4.50", Major = 4, Minor = 5, ProfileMask = 1, ClipControl = true,
        NativeCompute = true, Combined = new(80, 60, 12, 8), Vertex = new(16, 12, 1, 0),
        Compute = new(16, 12, 8, 8)
    };

    [Fact]
    public void DesktopGraphicsAndComputeHaveIndependentRequirements()
    {
        Assert.True(Profile.GeneratedGraphics);
        Assert.True(Profile.GeneratedCompute);
        var gl41 = Profile with { Minor = 1, ShadingLanguage = "4.10", NativeCompute = false };
        Assert.False(gl41.GeneratedGraphics);
        Assert.False(gl41.GeneratedCompute);
        var gl43 = Profile with { Minor = 3, ShadingLanguage = "4.30" };
        Assert.True(gl43.NativeCompute);
        Assert.False(gl43.GeneratedGraphics);
        Assert.False(gl43.GeneratedCompute);
        var noClip = Profile with { ClipControl = false };
        Assert.False(noClip.GeneratedGraphics);
        Assert.True(noClip.GeneratedCompute);
        Assert.True((Profile with { ShadingLanguage = "4.60 vendor details", NativeCompute = false }).GeneratedGraphics);
        Assert.False((Profile with { ShadingLanguage = "4.40" }).GeneratedGraphics);
        Assert.False((Profile with { Version = "OpenGL ES 3.2" }).GeneratedGraphics);
    }

    [Fact]
    public void StageResourcesAndCombinedBudgetsAreCheckedIndependently()
    {
        Profile.ValidateResources(null, "storage", 2);
        var error = Assert.Throws<NotSupportedException>(() => Profile.ValidateResources(DxbcShaderStage.Vertex, "storage", 2));
        Assert.Contains("Vertex", error.Message);
        Assert.Throws<NotSupportedException>(() => Profile.ValidateResources(DxbcShaderStage.Vertex, "image", 1));
        Assert.Throws<NotSupportedException>(() => Profile.ValidateResources(DxbcShaderStage.Vertex, "uniform", 13));
        Assert.Throws<NotSupportedException>(() => Profile.ValidateResources(DxbcShaderStage.Vertex, "texture", 17));
        Assert.Throws<NotSupportedException>(() => Profile.ValidateResources(null, "storage", 13));
        Profile.ValidateResources(DxbcShaderStage.Compute, "image", 8);
        Profile.ValidateResources(DxbcShaderStage.Vertex, "storage", 1);
    }

    [Fact]
    public void WorkgroupLimitsRejectCountAndProductOverflowBeforeDispatch()
    {
        OpenGlComputeLimits limits = new(65535, 42, 24, 1024, 1024, 64, 1024, 32768);
        limits.ValidateDispatch(65535, 42, 24);
        limits.ValidateGroup(32, 16, 2);
        Assert.Throws<NotSupportedException>(() => limits.ValidateDispatch(1, 43, 1));
        Assert.Throws<NotSupportedException>(() => limits.ValidateDispatch(uint.MaxValue, 2, 1));
        Assert.Throws<NotSupportedException>(() => limits.ValidateGroup(1, 1, 65));
        Assert.Throws<NotSupportedException>(() => limits.ValidateGroup(32, 16, 3));
        Assert.Throws<NotSupportedException>(() => limits.ValidateGroup(1, 1, 0));
        var large = limits with { SizeX = int.MaxValue, SizeY = int.MaxValue, SizeZ = int.MaxValue };
        Assert.Throws<NotSupportedException>(() => large.ValidateGroup(1u << 30, 1u << 30, 16));
    }

    [Fact]
    public void SceneDiagnosisReportsActualTransportAndContextInsteadOfExportProfile()
    {
        var routes = new SceneShaderRoutes();
        using var model = new GraphicsSettingsViewModel(new LocalizationService(), new GraphicsSession(_ => null));
        model.GetSceneRoutes = () => routes;
        model.GetSceneOpenGl = () => (Profile, Scene3DShaderPresentationPath.OpenGlReadback, 3);
        Assert.Contains("OpenGlReadback", model.SceneSummary);
        Assert.Contains("GLSL 4.50", model.SceneSummary);
        Assert.Contains("WGL", model.SceneSummary);
        model.GetSceneOpenGl = () => (Profile with { NativeCompute = false }, Scene3DShaderPresentationPath.OpenGlSharedTexture, 4);
        Assert.Contains("OpenGlSharedTexture", model.SceneSummary);
        Assert.DoesNotContain("OpenGlReadback", model.SceneSummary);
    }

    [Fact]
    [Trait("Category", "Graphics")]
    public unsafe void NestedPreviewRestoresEachPreviousContextAfterCancellation()
    {
        using var a = OpenGlOffscreenContext.Create();
        using var outer = a.EnterScope();
        a.Gl.PixelStorei(GlDispatchTable.GL_PACK_ALIGNMENT, 1);
        using (var b = OpenGlOffscreenContext.Create())
        {
            Assert.Equal(1, a.Gl.GetInteger(GlDispatchTable.GL_PACK_ALIGNMENT));
            using var middle = b.EnterScope();
            b.Gl.PixelStorei(GlDispatchTable.GL_PACK_ALIGNMENT, 2);
            void CancelInnerPreview()
            {
                using var nested = a.EnterScope();
                Assert.Equal(1, a.Gl.GetInteger(GlDispatchTable.GL_PACK_ALIGNMENT));
                throw new OperationCanceledException();
            }
            Assert.Throws<OperationCanceledException>(CancelInnerPreview);
            Assert.Throws<InvalidOperationException>(outer.Dispose);
            Assert.Equal(2, b.Gl.GetInteger(GlDispatchTable.GL_PACK_ALIGNMENT));
        }
        Assert.Equal(1, a.Gl.GetInteger(GlDispatchTable.GL_PACK_ALIGNMENT));
        using var inner = a.EnterScope();
        Assert.Throws<InvalidOperationException>(outer.Dispose);
        inner.Dispose();
        a.Dispose();
        Assert.Throws<ObjectDisposedException>(() => a.EnterScope());
        outer.Dispose();
    }

    [Fact]
    [Trait("Category", "Graphics")]
    public void MissingEntryPointsCannotBeInferredFromContextVersionOrExtensions()
    {
        using var context = OpenGlOffscreenContext.Create();
        using var scope = context.EnterScope();
        nint Resolve(string symbol) => symbol switch
        {
            "glClipControl" or "glDispatchCompute" or "glQueryCounter" or "glShaderStorageBlockBinding" or
            "glMultiDrawElementsIndirect" or "glBufferStorage" or "glGetUnsignedBytevEXT" => 0,
            _ => context.GetProcAddress(symbol)
        };
        var functions = new GlDispatchTable(Resolve);
        var caps = OpenGlOffscreenContext.ProbeCapabilities(functions, context.Capabilities.ContextApi, Resolve);
        Assert.True(caps.SupportsGl41);
        Assert.False(caps.SupportsCompute);
        Assert.False(caps.SupportsShaderStorageBuffer);
        var profile = Assert.IsType<OpenGlDesktopProfile>(caps.Profile);
        Assert.False(profile.GeneratedGraphics);
        Assert.False(profile.GeneratedCompute);
        Assert.False(profile.TimestampQueries);
        Assert.False(profile.MultiDrawIndirect);
        Assert.False(profile.PersistentMapping);
        Assert.Equal(0, profile.AdapterLuid);
        Assert.Throws<PlatformNotSupportedException>(() =>
            new GlDispatchTable(symbol => symbol == "glWaitSync" ? 0 : context.GetProcAddress(symbol)));
        Assert.Equal(context.Capabilities.Renderer, context.Gl.GetAnsiString(GlDispatchTable.GL_RENDERER));
    }

    [Fact]
    [Trait("Category", "Graphics")]
    public void ProfileMatchesCurrentProducerAndForcedLegacyCannotAdvertiseGeneratedGraphics()
    {
        using var forced = new OpenGlPreviewDevice(forceSoftware: null, forceGl41Profile: true) { TranslateSpirv = true };
        using var scope = forced.EnterContextScope();
        var device = (IShaderPreviewDevice)forced;
        Assert.False(device.TranslatesSpirvGraphics);
        Assert.False(device.TranslatesSpirvCompute);
        var profile = Assert.IsType<OpenGlDesktopProfile>(forced.ContextCapabilities.Profile);
        Assert.True(profile.Desktop);
        Assert.Equal(forced.ContextCapabilities.Renderer, profile.Renderer);
        Assert.False(string.IsNullOrWhiteSpace(profile.ShadingLanguage));
        Assert.True(profile.Vertex.UniformBlocks > 0);
        Assert.True(profile.Fragment.Textures > 0);
        Assert.True(profile.Sync);
        Assert.True(profile.MaxColorAttachments > 0);
        if (profile.NativeCompute)
        {
            Assert.True(profile.ComputeLimits.Invocations > 0);
            Assert.True(profile.Compute.StorageBlocks > 0);
        }

        var probe = GraphicsConfigurationProbe.Test(
            new GraphicsRoute(ShaderPreviewBackendKind.OpenGL, ShaderTranslationPolicy.Compatibility), CancellationToken.None);
        GraphicsConfigurationProbe.Verify(probe.Pixels);
        Assert.Equal(ShaderPreviewBackendKind.OpenGL, probe.Backend);
        var actual = Assert.IsType<OpenGlDesktopProfile>(probe.OpenGl);
        Assert.Equal(profile.Renderer, actual.Renderer);
        Assert.Equal(profile.AdapterLuid, actual.AdapterLuid);
        output.WriteLine(JsonSerializer.Serialize(actual));
    }
}

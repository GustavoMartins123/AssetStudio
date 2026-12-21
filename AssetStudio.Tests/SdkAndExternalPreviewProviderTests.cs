#nullable enable
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio;
using AssetStudio.Avalonia.Composition;
using AssetStudio.Avalonia.Presentation;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.Services.Lifecycle;
using AssetStudio.Avalonia.Services.Preview;
using AssetStudio.Avalonia.Services.Preview.Pipeline;
using AssetStudio.Avalonia.Services.Preview.Providers;
using AssetStudio.Avalonia.ViewModels;
using AssetStudio.Extensions;
using AssetStudio.ExternalMiddleware;
using SkiaSharp;
using Xunit;
using NumericsVector4 = System.Numerics.Vector4;

namespace AssetStudio.Tests;

public sealed class SdkAndExternalPreviewProviderTests
{
    [Fact]
    public async Task CustomPreviewProvider_RegistersDynamicallyIntoRegistryWithoutModifyingMainWindow()
    {
        var registry = BuiltInPreviewProviderRegistration.CreateDefaultRegistry();
        var customProvider = new CustomDynamicPreviewProvider();
        registry.Register(customProvider);

        using var lifecycle = new PreviewLifecycleCoordinator();
        var runner = new PreviewPipelineRunner(registry, lifecycle);
        var host = new RecordingSurfaceHost();

        var identity = CreateIdentity("custom#1", ClassIDType.TextAsset, "banner.myfmt", "assets/banner.myfmt");
        var request = new PreviewResolutionRequest(identity);
        var capCtx = new PreviewCapabilityContext
        {
            Identity = identity,
            ClassId = ClassIDType.TextAsset,
            FileExtension = ".myfmt",
            HeaderBytes = Encoding.UTF8.GetBytes("MYFMT_PAYLOAD")
        };

        var result = await runner.ExecuteAsync(request, capCtx, host);

        Assert.Equal(PreviewExecutionStatus.Succeeded, result.Status);
        Assert.Equal(CustomDynamicPreviewProvider.CustomId, result.ProviderId);
        Assert.Equal(PreviewSurfaceKind.Text, result.SurfaceKind);
        Assert.Equal("CUSTOM_RENDERED:MYFMT_PAYLOAD", host.LastPresentation?.TextContent);

        Assert.True(registry.Unregister(CustomDynamicPreviewProvider.CustomId));
        var fallbackCandidates = registry.ResolveCandidates(request, capCtx);
        Assert.DoesNotContain(fallbackCandidates, c => c.Provider.Descriptor.ProviderId == CustomDynamicPreviewProvider.CustomId);
    }

    [Theory]
    [InlineData("rgba8", PreviewSurfaceKind.Texture)]
    [InlineData("png", PreviewSurfaceKind.Texture)]
    [InlineData("text", PreviewSurfaceKind.Text)]
    [InlineData("json", PreviewSurfaceKind.Text)]
    public async Task SdkInProcessPreviewer_RendersFramesPropagatesDiagnosticsAndDisposesBufferLease(
        string modeToken,
        PreviewSurfaceKind expectedSurface)
    {
        using var sandbox = new TempSandbox();
        string pluginsRoot = Path.Combine(sandbox.RootPath, "Plugins");
        string configPath = Path.Combine(sandbox.RootPath, "plugins-config.json");

        CreatePluginPackage(
            pluginsRoot,
            "sdk-inproc-previewer",
            CreateManifest(
                id: MultiModeTestPreviewerExtension.ExtensionId,
                name: "Multi-Mode SDK Previewer",
                entryAssembly: "MultiModePreviewerPlugin.dll",
                entryType: typeof(MultiModeTestPreviewerExtension).FullName!,
                isolationMode: ExtensionIsolationMode.TrustedInProcess,
                formatIds: new[] { "rgba8", "png", "text", "json" },
                extensions: new[] { ".rgba8", ".pngfmt", ".txtfmt", ".jsonfmt" }),
            typeof(MultiModeTestPreviewerExtension).Assembly.Location);

        using var manager = new PluginRuntimeManager(
            configurationPath: configPath,
            middlewareRegistry: ExternalMiddlewareRegistry.CreateEmpty(),
            includeDefaultDirectories: false,
            includeLegacyDecryptionDirectories: false,
            transientPluginDirectories: new[] { pluginsRoot });

        manager.DiscoverAndLoadAll(requireIntegrityCheck: true);
        var enabled = manager.EnablePlugin(MultiModeTestPreviewerExtension.ExtensionId, grantInProcessConsent: true);
        Assert.True(enabled.Success, enabled.Message);
        Assert.Equal(PluginRuntimeStatus.Loaded, enabled.Status);

        var registry = BuiltInPreviewProviderRegistration.CreateDefaultRegistry();
        var synced = SdkExtensionPreviewRegistrySynchronizer.Sync(manager, registry);
        Assert.Single(synced);
        Assert.True(registry.TryGetProvider(SdkExtensionPreviewProviderAdapter.BuildProviderId(MultiModeTestPreviewerExtension.ExtensionId), out _));

        using var lifecycle = new PreviewLifecycleCoordinator();
        var runner = new PreviewPipelineRunner(registry, lifecycle);
        var host = new RecordingSurfaceHost();

        var textAsset = CreateTextAsset($"sample.{modeToken}", Encoding.UTF8.GetBytes($"input-{modeToken}"));
        var identity = CreateIdentity($"sdk-{modeToken}", ClassIDType.TextAsset, $"sample.{modeToken}");
        var request = new PreviewResolutionRequest(identity, AssetObject: textAsset);
        var capCtx = new PreviewCapabilityContext
        {
            Identity = identity,
            AssetObject = textAsset,
            ClassId = ClassIDType.TextAsset,
            Properties = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                [SdkExtensionPreviewProviderAdapter.FormatIdPropertyKey] = modeToken
            }
        };

        var result = await runner.ExecuteAsync(request, capCtx, host);

        Assert.Equal(PreviewExecutionStatus.Succeeded, result.Status);
        Assert.Equal(SdkExtensionPreviewProviderAdapter.BuildProviderId(MultiModeTestPreviewerExtension.ExtensionId), result.ProviderId);
        Assert.Equal(expectedSurface, result.SurfaceKind);
        Assert.Contains(result.Diagnostics, d => d.Code == "TEST_PREVIEW_DIAG");

        var payload = Assert.IsType<SdkExtensionPreviewPayload>(host.LastPresentation?.Payload);
        Assert.False(payload.IsOutOfProcess);
        Assert.False(payload.IsFrameLeaseDisposed);

        if (expectedSurface == PreviewSurfaceKind.Texture)
        {
            Assert.NotNull(payload.DecodedImage);
            Assert.Equal(2, payload.ImageWidth);
            Assert.Equal(2, payload.ImageHeight);
            if (modeToken == "rgba8")
            {
                var px = payload.DecodedImage!.GetPixel(0, 0);
                Assert.Equal(255, px.Red);
                Assert.Equal(64, px.Green);
                Assert.Equal(32, px.Blue);
                Assert.Equal(255, px.Alpha);
            }
        }
        else if (modeToken == "text")
        {
            Assert.NotNull(payload.TextContent);
            Assert.True(payload.TextContent!.Length > 100_000, "Large text output must not be arbitrarily truncated.");
            Assert.EndsWith("END_MARKER", payload.TextContent, StringComparison.Ordinal);
        }
        else if (modeToken == "json")
        {
            Assert.Contains("\"mode\": \"json\"", payload.TextContent, StringComparison.Ordinal);
        }

        // Disposing the session must deterministically dispose OwnedBufferLease and SKBitmap.
        lifecycle.ReleaseActiveSession();
        Assert.True(payload.IsFrameLeaseDisposed);
        Assert.True(payload.IsDisposed);
    }

    [Fact]
    public async Task SdkOutOfProcessPreviewer_MatchesManifestWithoutSpawningAndRendersIsolatedFrame()
    {
        using var sandbox = new TempSandbox();
        string pluginsRoot = Path.Combine(sandbox.RootPath, "Plugins");
        string configPath = Path.Combine(sandbox.RootPath, "plugins-config.json");

        const string oopPluginId = "test.plugin.oop-previewer";
        CreatePluginPackage(
            pluginsRoot,
            "sdk-oop-previewer",
            CreateManifest(
                id: oopPluginId,
                name: "OOP Isolated Previewer",
                entryAssembly: "OopPreviewerPlugin.dll",
                entryType: typeof(MultiModeTestPreviewerExtension).FullName!,
                isolationMode: ExtensionIsolationMode.IsolatedOutOfProcess,
                formatIds: new[] { "oop-custom" },
                extensions: new[] { ".oopx" }),
            typeof(MultiModeTestPreviewerExtension).Assembly.Location);

        var oopRunner = new StubPreviewerOutOfProcessRunner(
            mediaType: "text/plain",
            outputBytes: Encoding.UTF8.GetBytes("OOP_PREVIEW_TEXT_CONTENT"),
            diagnostics: new[]
            {
                new ExtensionDiagnostic("OOP_DIAG", ExtensionDiagnosticSeverity.Info, "Rendered in isolated worker", oopPluginId)
            });

        using var manager = new PluginRuntimeManager(
            configurationPath: configPath,
            middlewareRegistry: ExternalMiddlewareRegistry.CreateEmpty(),
            includeDefaultDirectories: false,
            includeLegacyDecryptionDirectories: false,
            outOfProcessRunner: oopRunner,
            transientPluginDirectories: new[] { pluginsRoot });

        manager.DiscoverAndLoadAll(requireIntegrityCheck: true);

        using var opCoordinator = new OperationCoordinator();
        var activePreviewers = opCoordinator.GetActivePreviewerPlugins(manager);
        var oopEntry = Assert.Single(activePreviewers);
        Assert.Equal(PluginRuntimeStatus.OutOfProcessReady, oopEntry.Status);

        var registry = BuiltInPreviewProviderRegistration.CreateDefaultRegistry();
        int syncedCount = opCoordinator.SyncPreviewerPluginsWithRegistry(registry, manager);
        Assert.Equal(1, syncedCount);

        var textAsset = CreateTextAsset("isolated.oopx", Encoding.UTF8.GetBytes("raw-oop-bytes"));
        var identity = CreateIdentity("oop#1", ClassIDType.TextAsset, "isolated.oopx", "assets/isolated.oopx");
        var request = new PreviewResolutionRequest(identity, AssetObject: textAsset);
        var capCtx = new PreviewCapabilityContext
        {
            Identity = identity,
            AssetObject = textAsset,
            ClassId = ClassIDType.TextAsset,
            FileExtension = ".oopx"
        };

        // Capability evaluation MUST NOT spawn or invoke the out-of-process worker.
        var candidates = registry.ResolveCandidates(request, capCtx);
        Assert.Equal(0, oopRunner.InvocationCount);
        Assert.Equal(SdkExtensionPreviewProviderAdapter.BuildProviderId(oopPluginId), candidates[0].Provider.Descriptor.ProviderId);

        using var lifecycle = new PreviewLifecycleCoordinator();
        var runner = new PreviewPipelineRunner(registry, lifecycle);
        var host = new RecordingSurfaceHost();

        var result = await runner.ExecuteAsync(request, capCtx, host);

        Assert.Equal(PreviewExecutionStatus.Succeeded, result.Status);
        Assert.Equal(1, oopRunner.InvocationCount);
        Assert.Equal("previewer.render", oopRunner.LastRequest?.Method);
        Assert.Equal(PreviewSurfaceKind.Text, result.SurfaceKind);
        Assert.Equal("OOP_PREVIEW_TEXT_CONTENT", host.LastPresentation?.TextContent);
        Assert.Contains(result.Diagnostics, d => d.Code == "OOP_DIAG");

        var payload = Assert.IsType<SdkExtensionPreviewPayload>(host.LastPresentation?.Payload);
        Assert.True(payload.IsOutOfProcess);

        lifecycle.ReleaseActiveSession();
        Assert.True(payload.IsFrameLeaseDisposed);
    }

    [Theory]
    [InlineData("unsupported")]
    [InlineData("fault")]
    [InlineData("timeout")]
    public async Task SdkPreviewer_FaultsTimeoutsAndUnsupported_AreIsolatedAndFallBackToBuiltInProvider(string failureMode)
    {
        using var sandbox = new TempSandbox();
        string pluginsRoot = Path.Combine(sandbox.RootPath, "Plugins");
        string configPath = Path.Combine(sandbox.RootPath, "plugins-config.json");

        CreatePluginPackage(
            pluginsRoot,
            "sdk-failure-previewer",
            CreateManifest(
                id: FailingTestPreviewerExtension.ExtensionId,
                name: "Failing Test Previewer",
                entryAssembly: "FailingPreviewerPlugin.dll",
                entryType: typeof(FailingTestPreviewerExtension).FullName!,
                isolationMode: ExtensionIsolationMode.TrustedInProcess,
                formatIds: new[] { "unsupported", "fault", "timeout" },
                extensions: new[] { ".failfmt" }),
            typeof(FailingTestPreviewerExtension).Assembly.Location);

        using var manager = new PluginRuntimeManager(
            configurationPath: configPath,
            middlewareRegistry: ExternalMiddlewareRegistry.CreateEmpty(),
            includeDefaultDirectories: false,
            includeLegacyDecryptionDirectories: false,
            transientPluginDirectories: new[] { pluginsRoot });

        manager.DiscoverAndLoadAll(requireIntegrityCheck: true);
        var enabled = manager.EnablePlugin(FailingTestPreviewerExtension.ExtensionId, grantInProcessConsent: true);
        Assert.True(enabled.Success, enabled.Message);

        var registry = BuiltInPreviewProviderRegistration.CreateDefaultRegistry();
        var tightBudget = new ExtensionResourceBudget { Timeout = TimeSpan.FromMilliseconds(120) };
        SdkExtensionPreviewRegistrySynchronizer.Sync(manager, registry, tightBudget);

        using var lifecycle = new PreviewLifecycleCoordinator();
        var runner = new PreviewPipelineRunner(registry, lifecycle);
        var host = new RecordingSurfaceHost();

        var textAsset = CreateTextAsset($"doc.{failureMode}", Encoding.UTF8.GetBytes("Fallback plain text payload"));
        var identity = CreateIdentity($"fail-{failureMode}", ClassIDType.TextAsset, $"doc.{failureMode}");
        var request = new PreviewResolutionRequest(identity, AssetObject: textAsset, AllowFallback: true);
        var capCtx = new PreviewCapabilityContext
        {
            Identity = identity,
            AssetObject = textAsset,
            ClassId = ClassIDType.TextAsset,
            Properties = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                [SdkExtensionPreviewProviderAdapter.FormatIdPropertyKey] = failureMode
            }
        };

        var result = await runner.ExecuteAsync(request, capCtx, host);

        Assert.Equal(PreviewExecutionStatus.SucceededWithFallback, result.Status);
        Assert.NotEqual(SdkExtensionPreviewProviderAdapter.BuildProviderId(FailingTestPreviewerExtension.ExtensionId), result.ProviderId);
        Assert.Equal(PreviewSessionState.DegradedFallback, lifecycle.ActiveSession?.State);
        Assert.Contains(result.Diagnostics, d => d.Code == "PREVIEW_FALLBACK");
        Assert.False(host.IsLoading);
    }

    [Fact]
    public async Task SdkPreviewer_EnableDisableReload_DynamicallySynchronizesRegistry()
    {
        using var sandbox = new TempSandbox();
        string pluginsRoot = Path.Combine(sandbox.RootPath, "Plugins");
        string configPath = Path.Combine(sandbox.RootPath, "plugins-config.json");

        CreatePluginPackage(
            pluginsRoot,
            "sdk-lifecycle-previewer",
            CreateManifest(
                id: MultiModeTestPreviewerExtension.ExtensionId,
                name: "Lifecycle SDK Previewer",
                entryAssembly: "LifecyclePreviewerPlugin.dll",
                entryType: typeof(MultiModeTestPreviewerExtension).FullName!,
                isolationMode: ExtensionIsolationMode.TrustedInProcess,
                formatIds: new[] { "json" },
                extensions: new[] { ".jsonfmt" }),
            typeof(MultiModeTestPreviewerExtension).Assembly.Location);

        using var manager = new PluginRuntimeManager(
            configurationPath: configPath,
            middlewareRegistry: ExternalMiddlewareRegistry.CreateEmpty(),
            includeDefaultDirectories: false,
            includeLegacyDecryptionDirectories: false,
            transientPluginDirectories: new[] { pluginsRoot });

        manager.DiscoverAndLoadAll(requireIntegrityCheck: true);

        using var opCoordinator = new OperationCoordinator();
        var registry = BuiltInPreviewProviderRegistration.CreateDefaultRegistry();
        string sdkProviderId = SdkExtensionPreviewProviderAdapter.BuildProviderId(MultiModeTestPreviewerExtension.ExtensionId);

        // Before consent/enable: 0 active previewers.
        Assert.Equal(0, opCoordinator.SyncPreviewerPluginsWithRegistry(registry, manager));
        Assert.False(registry.TryGetProvider(sdkProviderId, out _));

        // Enable -> dynamically registered.
        var enableResult = opCoordinator.EnablePluginAndSyncPreviewers(
            MultiModeTestPreviewerExtension.ExtensionId,
            grantInProcessConsent: true,
            manager: manager);
        Assert.True(enableResult.Success);
        Assert.True(registry.TryGetProvider(sdkProviderId, out _));

        // Disable -> dynamically removed.
        var disableResult = opCoordinator.DisablePluginAndSyncPreviewers(
            MultiModeTestPreviewerExtension.ExtensionId,
            manager: manager);
        Assert.True(disableResult.Success);
        Assert.False(registry.TryGetProvider(sdkProviderId, out _));

        // Re-enable and reload -> remains registered cleanly.
        Assert.True(opCoordinator.EnablePluginAndSyncPreviewers(
            MultiModeTestPreviewerExtension.ExtensionId,
            grantInProcessConsent: true,
            manager: manager).Success);
        opCoordinator.ReloadPluginsAndSyncPreviewers(requireIntegrityCheck: true, manager: manager);
        Assert.True(registry.TryGetProvider(sdkProviderId, out _));

        var textAsset = CreateTextAsset("reload.jsonfmt", Encoding.UTF8.GetBytes("{}"));
        var identity = CreateIdentity("reload#1", ClassIDType.TextAsset, "reload.jsonfmt");
        var capCtx = new PreviewCapabilityContext
        {
            Identity = identity,
            AssetObject = textAsset,
            ClassId = ClassIDType.TextAsset,
            Properties = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                [SdkExtensionPreviewProviderAdapter.FormatIdPropertyKey] = "json"
            }
        };

        using var lifecycle = new PreviewLifecycleCoordinator();
        var runner = new PreviewPipelineRunner(registry, lifecycle);
        var host = new RecordingSurfaceHost();
        var result = await runner.ExecuteAsync(new PreviewResolutionRequest(identity, AssetObject: textAsset), capCtx, host);
        Assert.Equal(PreviewExecutionStatus.Succeeded, result.Status);
        Assert.Equal(sdkProviderId, result.ProviderId);
    }

    [Fact]
    public async Task ExternalMiddlewarePreviewProvider_RoutesCriWareWwiseFmodSpineAndBinkWithStructuredInspection()
    {
        var registry = BuiltInPreviewProviderRegistration.CreateDefaultRegistry();
        using var lifecycle = new PreviewLifecycleCoordinator();
        var runner = new PreviewPipelineRunner(registry, lifecycle);

        var cases = new (string Name, string Container, byte[] Payload, string ExpectedFormatToken)[]
        {
            ("cutscene.usm", "assets/video/cutscene.usm.bytes", BuildMagicHeader("CRID", 64), "criware.usm"),
            ("voice.awb", "assets/audio/voice.awb.bytes", BuildMagicHeader("AFS2", 64), "criware.awb"),
            ("bgm.hca", "assets/audio/bgm.hca.bytes", BuildHcaHeader(), "criware.hca"),
            ("archive.cpk", "assets/data/archive.cpk.bytes", BuildMagicHeader("CPK ", 64), "criware.cpk"),
            ("sfx.bnk", "assets/wwise/sfx.bnk.bytes", BuildWwiseBkhdBytes(), "wwise-bnk"),
            ("pack.pck", "assets/wwise/pack.pck.bytes", BuildMagicHeader("AKPK", 64), "wwise-pck"),
            ("master.fsb", "assets/fmod/master.fsb.bytes", BuildMagicHeader("FSB5", 64), "fmod-fsb5"),
            ("hero.skel", "assets/spine/hero.skel.bytes", BuildSpine4BinaryHeader("4.1.24"), "auxiliary.2d.spine-binary"),
            ("hero.json", "assets/spine/hero.json", Encoding.UTF8.GetBytes("{\"skeleton\":{\"spine\":\"4.1.0\",\"width\":256,\"height\":512},\"bones\":[{\"name\":\"root\"},{\"name\":\"hip\"}],\"slots\":[{\"name\":\"body\",\"bone\":\"root\"}],\"skins\":[{\"name\":\"default\"}],\"animations\":{\"idle\":{},\"run\":{}}}"), "auxiliary.2d.spine-json"),
            ("intro.bik", "assets/video/intro.bik.bytes", BuildMagicHeader("BIKi", 64), "bink.bik"),
            ("ending.bk2", "assets/video/ending.bk2.bytes", BuildMagicHeader("KB2j", 64), "bink.bk2")
        };

        foreach (var (name, container, bytes, expectedFormatToken) in cases)
        {
            var host = new RecordingSurfaceHost();
            var ta = CreateTextAsset(name, bytes);
            var identity = CreateIdentity($"mw-{name}", ClassIDType.TextAsset, name, container);
            var request = new PreviewResolutionRequest(identity, AssetObject: ta);
            var capCtx = new PreviewCapabilityContext
            {
                Identity = identity,
                AssetObject = ta,
                ClassId = ClassIDType.TextAsset,
                HeaderBytes = bytes
            };

            var result = await runner.ExecuteAsync(request, capCtx, host);

            Assert.Equal(PreviewExecutionStatus.Succeeded, result.Status);
            Assert.Equal(ExternalMiddlewarePreviewProvider.DefaultProviderId, result.ProviderId);
            Assert.Equal(PreviewSurfaceKind.ExternalMiddleware, result.SurfaceKind);
            var payload = Assert.IsType<ExternalMiddlewarePreviewPayload>(host.LastPresentation?.Payload);
            Assert.Equal(expectedFormatToken, payload.FormatId);
            Assert.False(string.IsNullOrWhiteSpace(payload.FormattedInspectionText));

            if (expectedFormatToken == "auxiliary.2d.spine-json")
            {
                Assert.NotNull(payload.Format2DSummary);
                Assert.Equal(2, payload.Format2DSummary!.BoneCount);
                Assert.Equal(1, payload.Format2DSummary.SlotCount);
                Assert.Equal(2, payload.Format2DSummary.AnimationCount);
            }
            else if (expectedFormatToken is "bink.bik" or "bink.bk2")
            {
                Assert.True(payload.HasPlayableVideo);
            }

            lifecycle.ReleaseActiveSession();
            Assert.True(payload.IsDisposed);
        }
    }

    [Fact]
    public async Task Live2DPreviewProvider_RoutesMoc3Model3JsonAndCubismMonoBehaviour()
    {
        var registry = BuiltInPreviewProviderRegistration.CreateDefaultRegistry();
        using var lifecycle = new PreviewLifecycleCoordinator();
        var runner = new PreviewPipelineRunner(registry, lifecycle);

        // Binary .moc3 TextAsset
        byte[] moc3Bytes = new byte[64];
        moc3Bytes[0] = (byte)'M';
        moc3Bytes[1] = (byte)'O';
        moc3Bytes[2] = (byte)'C';
        moc3Bytes[3] = (byte)'3';
        moc3Bytes[4] = 4; // Cubism 4.2 (moc3 v4)
        moc3Bytes[5] = 0; // little-endian
        var mocAsset = CreateTextAsset("haru.moc3", moc3Bytes);
        var mocId = CreateIdentity("l2d-moc", ClassIDType.TextAsset, "haru.moc3", "assets/live2d/haru.moc3.bytes");
        var mocHost = new RecordingSurfaceHost();
        var mocResult = await runner.ExecuteAsync(
            new PreviewResolutionRequest(mocId, AssetObject: mocAsset),
            new PreviewCapabilityContext { Identity = mocId, AssetObject = mocAsset, ClassId = ClassIDType.TextAsset, HeaderBytes = moc3Bytes },
            mocHost);

        Assert.Equal(PreviewExecutionStatus.Succeeded, mocResult.Status);
        Assert.Equal(Live2DPreviewProvider.DefaultProviderId, mocResult.ProviderId);
        Assert.Equal(PreviewSurfaceKind.Live2D, mocResult.SurfaceKind);
        var mocPayload = Assert.IsType<Live2DPreviewPresentationPayload>(mocHost.LastPresentation?.Payload);
        Assert.Contains("Cubism 4.2", mocPayload.RuntimeVersion ?? string.Empty, StringComparison.Ordinal);
        Assert.True(mocPayload.IsMetadataOnlyFallback);

        // .model3.json TextAsset
        byte[] model3Json = Encoding.UTF8.GetBytes(
            "{\"Version\":3,\"FileReferences\":{\"Moc\":\"haru.moc3\",\"Textures\":[\"haru.2048/texture_00.png\"],\"Expressions\":[{\"Name\":\"smile\",\"File\":\"exp/smile.exp3.json\"}],\"Motions\":{\"Idle\":[{\"File\":\"motions/idle_01.motion3.json\"}]}}}");
        var model3Asset = CreateTextAsset("haru.model3.json", model3Json);
        var model3Id = CreateIdentity("l2d-json", ClassIDType.TextAsset, "haru.model3.json", "assets/live2d/haru.model3.json");
        var model3Host = new RecordingSurfaceHost();
        var model3Result = await runner.ExecuteAsync(
            new PreviewResolutionRequest(model3Id, AssetObject: model3Asset),
            new PreviewCapabilityContext { Identity = model3Id, AssetObject = model3Asset, ClassId = ClassIDType.TextAsset, HeaderBytes = model3Json },
            model3Host);

        Assert.Equal(PreviewExecutionStatus.Succeeded, model3Result.Status);
        Assert.Equal(Live2DPreviewProvider.DefaultProviderId, model3Result.ProviderId);
        Assert.Equal(PreviewSurfaceKind.Live2D, model3Result.SurfaceKind);
        var model3Payload = Assert.IsType<Live2DPreviewPresentationPayload>(model3Host.LastPresentation?.Payload);
        Assert.Equal(1, model3Payload.TextureCount);
        Assert.Equal(1, model3Payload.MotionCount);

        // CubismMoc MonoBehaviour
        var cubismId = CreateIdentity("l2d-mb", ClassIDType.MonoBehaviour, "HaruMoc");
        var cubismHost = new RecordingSurfaceHost();
        var cubismResult = await runner.ExecuteAsync(
            new PreviewResolutionRequest(cubismId),
            new PreviewCapabilityContext
            {
                Identity = cubismId,
                ClassId = ClassIDType.MonoBehaviour,
                ScriptClassName = "CubismMoc",
                ScriptNamespace = "Live2D.Cubism.Core"
            },
            cubismHost);

        Assert.Equal(PreviewExecutionStatus.Succeeded, cubismResult.Status);
        Assert.Equal(Live2DPreviewProvider.DefaultProviderId, cubismResult.ProviderId);
        Assert.Equal(PreviewSurfaceKind.Live2D, cubismResult.SurfaceKind);

        lifecycle.ReleaseActiveSession();
    }

    [Fact]
    public void Live2DPreviewPayload_DetachModelBundle_TransfersSingleOwnershipWithoutDoubleDispose()
    {
        var tex = new SKBitmap(2, 2, SKColorType.Bgra8888, SKAlphaType.Premul);
        tex.Erase(SKColors.CornflowerBlue);
        var model = (AssetStudio.Live2D.CubismMoc3ModelData)RuntimeHelpers.GetUninitializedObject(typeof(AssetStudio.Live2D.CubismMoc3ModelData));
        var bundle = new Live2DLoadedModelBundle
        {
            ModelName = "TestModel",
            SourceFile = "live2d.assets",
            MocPathId = 1234,
            Model = model,
            Textures = new[] { tex }
        };

        var payload = new Live2DPreviewPresentationPayload(
            modelName: "TestModel",
            formatLabel: "Live2D Cubism MOC3",
            runtimeVersion: "Cubism 4.2",
            hasInteractiveModelBundle: true,
            isMetadataOnlyFallback: false,
            modelBundle: bundle,
            parsedMocModel: model,
            inspectedSummary: null,
            textureCount: 1,
            expressionCount: 0,
            motionCount: 0,
            summaryText: "summary");

        var detached = payload.DetachModelBundle();
        Assert.Same(bundle, detached);
        Assert.True(payload.IsModelBundleDetached);
        Assert.Null(payload.DetachModelBundle());

        payload.Dispose();
        Assert.True(payload.IsDisposed);
        // Detached bundle and its native SKBitmap must remain intact after payload/session disposal.
        Assert.Equal(SKColors.CornflowerBlue, detached!.Textures[0].GetPixel(0, 0));

        detached.Dispose();
    }

    [Fact]
    public async Task ExternalMiddlewarePreviewProvider_StreamsDiskBinkWithoutFullFileReadAndSupportsMultiStreamSwitch()
    {
        using var sandbox = new TempSandbox();
        string binkPath = Path.Combine(sandbox.RootPath, "cutscene.bik");
        byte[] binkHeader = BuildMagicHeader("BIKi", 64);
        File.WriteAllBytes(binkPath, binkHeader);

        var registry = BuiltInPreviewProviderRegistration.CreateDefaultRegistry();
        using var lifecycle = new PreviewLifecycleCoordinator();
        var runner = new PreviewPipelineRunner(registry, lifecycle);
        var host = new RecordingSurfaceHost();

        var identity = CreateIdentity("disk-bink", ClassIDType.UnknownType, "cutscene.bik");
        var capCtx = new PreviewCapabilityContext
        {
            Identity = identity,
            ClassId = ClassIDType.UnknownType,
            ExternalSourcePath = binkPath,
            FileExtension = ".bik"
        };

        var result = await runner.ExecuteAsync(new PreviewResolutionRequest(identity), capCtx, host);
        Assert.Equal(PreviewExecutionStatus.Succeeded, result.Status);
        var payload = Assert.IsType<ExternalMiddlewarePreviewPayload>(host.LastPresentation?.Payload);
        Assert.Equal(Path.GetFullPath(binkPath), payload.ExternalFilePath);
        Assert.Equal(Path.GetFullPath(binkPath), payload.PlayableVideoFilePath);
        Assert.Null(payload.PlayableVideoLease);
        Assert.True(payload.HasPlayableVideo);
        Assert.Equal("bink.bik", payload.FormatId);

        lifecycle.ReleaseActiveSession();
    }

    [Fact]
    public async Task SdkPreviewer_StaticSyncPrunesRemovedCapabilityPinsAndDiagnosticsUsePluginIdFallback()
    {
        using var sandbox = new TempSandbox();
        string pluginsRoot = Path.Combine(sandbox.RootPath, "Plugins");
        string configPath = Path.Combine(sandbox.RootPath, "plugins-config.json");

        CreatePluginPackage(
            pluginsRoot,
            "sdk-multimode-pin",
            CreateManifest(
                id: MultiModeTestPreviewerExtension.ExtensionId,
                name: "Multi-Mode SDK Previewer",
                entryAssembly: "MultiModePinPlugin.dll",
                entryType: typeof(MultiModeTestPreviewerExtension).FullName!,
                isolationMode: ExtensionIsolationMode.TrustedInProcess,
                formatIds: new[] { "rgba8", "png", "text", "json" },
                extensions: new[] { ".txtfmt" }),
            typeof(MultiModeTestPreviewerExtension).Assembly.Location);

        using var manager = new PluginRuntimeManager(
            configurationPath: configPath,
            middlewareRegistry: ExternalMiddlewareRegistry.CreateEmpty(),
            includeDefaultDirectories: false,
            includeLegacyDecryptionDirectories: false,
            transientPluginDirectories: new[] { pluginsRoot });

        manager.DiscoverAndLoadAll(requireIntegrityCheck: true);
        Assert.True(manager.EnablePlugin(MultiModeTestPreviewerExtension.ExtensionId, grantInProcessConsent: true).Success);
        manager.PinCapability(ExtensionCapabilityKind.AssetPreviewer, "txtfmt", MultiModeTestPreviewerExtension.ExtensionId);

        var registry = BuiltInPreviewProviderRegistration.CreateDefaultRegistry();
        SdkExtensionPreviewRegistrySynchronizer.Sync(manager, registry);
        Assert.Equal(
            SdkExtensionPreviewProviderAdapter.BuildProviderId(MultiModeTestPreviewerExtension.ExtensionId),
            registry.GetPinnedProvider("txtfmt"));

        // Removing the capability pin must immediately clear the stale pin even via the static Sync overload.
        Assert.True(manager.ClearCapabilityPin(ExtensionCapabilityKind.AssetPreviewer, "txtfmt"));
        SdkExtensionPreviewRegistrySynchronizer.Sync(manager, registry);
        Assert.Null(registry.GetPinnedProvider("txtfmt"));

        // Diagnostics with null SourceExtensionId must fall back to the adapter's plugin ID, never bare "sdk.previewer.".
        using var oopSandbox = new TempSandbox();
        string oopPluginsRoot = Path.Combine(oopSandbox.RootPath, "Plugins");
        string oopConfigPath = Path.Combine(oopSandbox.RootPath, "plugins-config.json");
        CreatePluginPackage(
            oopPluginsRoot,
            "sdk-null-source-diag",
            CreateManifest(
                id: "test.plugin.oop-null-src",
                name: "OOP Null Source Diag",
                entryAssembly: "OopNullSrc.dll",
                entryType: typeof(MultiModeTestPreviewerExtension).FullName!,
                isolationMode: ExtensionIsolationMode.IsolatedOutOfProcess,
                formatIds: new[] { "nullsrcfmt" },
                extensions: new[] { ".nullsrc" }),
            typeof(MultiModeTestPreviewerExtension).Assembly.Location);

        var oopRunner = new StubPreviewerOutOfProcessRunner(
            mediaType: "text/plain",
            outputBytes: Encoding.UTF8.GetBytes("ok"),
            diagnostics: new[]
            {
                new ExtensionDiagnostic("NULL_SRC_DIAG", ExtensionDiagnosticSeverity.Info, "Diag without explicit source id", SourceExtensionId: null)
            });
        using var oopManager = new PluginRuntimeManager(
            configurationPath: oopConfigPath,
            middlewareRegistry: ExternalMiddlewareRegistry.CreateEmpty(),
            outOfProcessRunner: oopRunner,
            includeDefaultDirectories: false,
            includeLegacyDecryptionDirectories: false,
            transientPluginDirectories: new[] { oopPluginsRoot });
        oopManager.DiscoverAndLoadAll(requireIntegrityCheck: true);

        var oopRegistry = BuiltInPreviewProviderRegistration.CreateDefaultRegistry();
        SdkExtensionPreviewRegistrySynchronizer.Sync(oopManager, oopRegistry);
        using var lifecycle = new PreviewLifecycleCoordinator();
        var runner = new PreviewPipelineRunner(oopRegistry, lifecycle);
        var host = new RecordingSurfaceHost();
        var id = CreateIdentity("oop-nullsrc", ClassIDType.TextAsset, "sample.nullsrc");
        var res = await runner.ExecuteAsync(
            new PreviewResolutionRequest(id),
            new PreviewCapabilityContext { Identity = id, ClassId = ClassIDType.TextAsset, FileExtension = ".nullsrc" },
            host);

        Assert.Equal(PreviewExecutionStatus.Succeeded, res.Status);
        var diag = Assert.Single(res.Diagnostics, d => d.Code == "NULL_SRC_DIAG");
        Assert.Equal("sdk.previewer.test.plugin.oop-null-src", diag.ProviderId);
        lifecycle.ReleaseActiveSession();
    }

    [Fact]
    public async Task BuiltInProvidersPart2_VerifyIncrementalStagesDeviceReuseFallbackAndLifecycleHandles()
    {
        var registry = BuiltInPreviewProviderRegistration.CreateDefaultRegistry();
        using var devicePool = new SharedPreviewDevicePool(
            deviceFactory: _ => new StubShaderPreviewDevice(),
            isAvailableProbe: static () => true,
            preferredBackendProbe: static () => ShaderPreviewBackendKind.Direct3D11,
            preferredBackendNameProbe: static () => "StubD3D11");
        using var lifecycle = new PreviewLifecycleCoordinator();
        var runner = new PreviewPipelineRunner(registry, lifecycle, sharedDevicePool: devicePool);
        var host = new RecordingSurfaceHost();

        // Mesh incremental stages (Geometry -> Materials -> Textures) + interactive update
        var meshId = CreateIdentity("mesh#1", ClassIDType.Mesh, "KnightMesh");
        var meshRes = await runner.ExecuteAsync(
            new PreviewResolutionRequest(meshId),
            new PreviewCapabilityContext { Identity = meshId, ClassId = ClassIDType.Mesh },
            host);
        Assert.Equal(PreviewExecutionStatus.Succeeded, meshRes.Status);
        Assert.Equal(MeshPreviewProvider.DefaultProviderId, meshRes.ProviderId);
        var meshHandle = Assert.IsType<MeshPreviewActiveHandle>(lifecycle.ActiveSession?.ActiveHandle);
        Assert.Equal(MeshPreviewIncrementalStage.Textures, meshHandle.CompletedStage);
        Assert.True(await runner.TryApplyInteractiveUpdateAsync(new PreviewInteractiveUpdate(
            PreviewInteractiveUpdate.BlendShapeWeight,
            new Dictionary<string, object?> { ["Name"] = "Smile", ["Weight"] = 75f })));
        Assert.Equal(75f, meshHandle.GetBlendShapeWeightsSnapshot()["Smile"]);

        // Material + Shader reuse a SINGLE pooled GPU device across sequential selections
        for (int i = 0; i < 4; i++)
        {
            var matId = CreateIdentity($"mat#{i}", ClassIDType.Material, $"ArmorMat_{i}");
            var matRes = await runner.ExecuteAsync(
                new PreviewResolutionRequest(matId),
                new PreviewCapabilityContext { Identity = matId, ClassId = ClassIDType.Material },
                host);
            Assert.Equal(PreviewExecutionStatus.Succeeded, matRes.Status);
            Assert.Equal(MaterialPreviewProvider.DefaultProviderId, matRes.ProviderId);
            Assert.Equal(PreviewSurfaceKind.Shader, matRes.SurfaceKind);

            var shdId = CreateIdentity($"shd#{i}", ClassIDType.Shader, $"LitShader_{i}");
            var shdRes = await runner.ExecuteAsync(
                new PreviewResolutionRequest(shdId),
                new PreviewCapabilityContext { Identity = shdId, ClassId = ClassIDType.Shader },
                host);
            Assert.Equal(PreviewExecutionStatus.Succeeded, shdRes.Status);
            Assert.Equal(ShaderPreviewProvider.DefaultProviderId, shdRes.ProviderId);
            Assert.Equal(PreviewSurfaceKind.Shader, shdRes.SurfaceKind);
        }

        Assert.Equal(1L, devicePool.DeviceCreationCount);
        Assert.True(devicePool.LeaseReuseCount >= 7L);

        // Animator produces graph launch metadata
        var animId = CreateIdentity("anim#1", ClassIDType.AnimatorController, "HeroController");
        var animRes = await runner.ExecuteAsync(
            new PreviewResolutionRequest(animId),
            new PreviewCapabilityContext { Identity = animId, ClassId = ClassIDType.AnimatorController },
            host);
        Assert.Equal(PreviewExecutionStatus.Succeeded, animRes.Status);
        Assert.Equal(PreviewSurfaceKind.AnimatorGraph, animRes.SurfaceKind);
        Assert.Equal(true, host.LastPresentation?.Properties["CanLaunchAnimatorGraph"]);

        // UiCanvas matches UGUI MonoBehaviour directly via EvaluateCapability
        var uguiId = CreateIdentity("ugui#1", ClassIDType.MonoBehaviour, "PlayButtonImage");
        var uguiRes = await runner.ExecuteAsync(
            new PreviewResolutionRequest(uguiId),
            new PreviewCapabilityContext { Identity = uguiId, ClassId = ClassIDType.MonoBehaviour, ScriptClassName = "Image", ScriptNamespace = "UnityEngine.UI" },
            host);
        Assert.Equal(PreviewExecutionStatus.Succeeded, uguiRes.Status);
        Assert.Equal(UiCanvasPreviewProvider.DefaultProviderId, uguiRes.ProviderId);
        Assert.Equal(PreviewSurfaceKind.UiCanvas, uguiRes.SurfaceKind);

        // ParticleSystem suspension/resumption/disposal
        var psId = CreateIdentity("ps#1", ClassIDType.ParticleSystem, "FireSparks");
        var psRes = await runner.ExecuteAsync(
            new PreviewResolutionRequest(psId),
            new PreviewCapabilityContext { Identity = psId, ClassId = ClassIDType.ParticleSystem },
            host);
        Assert.Equal(PreviewExecutionStatus.Succeeded, psRes.Status);
        var psHandle = Assert.IsType<ParticleSystemActiveHandle>(lifecycle.ActiveSession?.ActiveHandle);
        Assert.True(psHandle.IsPlaying);
        Assert.True(lifecycle.SuspendActiveSession());
        Assert.False(psHandle.IsPlaying);
        Assert.True(lifecycle.ResumeActiveSession());
        Assert.True(psHandle.IsPlaying);

        // Scene3D streaming cancellation & disposal integration
        var sceneId = CreateIdentity("scene#1", ClassIDType.SceneAsset, "Level01");
        var sceneRes = await runner.ExecuteAsync(
            new PreviewResolutionRequest(sceneId),
            new PreviewCapabilityContext
            {
                Identity = sceneId,
                ClassId = ClassIDType.SceneAsset,
                Properties = new Dictionary<string, object?> { ["SceneMeshNodeCount"] = 12, ["SceneTextureCount"] = 4 }
            },
            host);
        Assert.Equal(PreviewExecutionStatus.Succeeded, sceneRes.Status);
        var sceneHandle = Assert.IsType<Scene3DPreviewActiveHandle>(lifecycle.ActiveSession?.ActiveHandle);
        Assert.True(sceneHandle.StreamingCompleted);
        Assert.True(lifecycle.ActiveSession!.MemoryMetrics.TotalGpuBytes > 0);
        lifecycle.ReleaseActiveSession();
        Assert.True(sceneHandle.IsDisposed);
    }

    [Fact]
    public void BuiltInRegistryAndCompositionRoot_CoverAll28AssetFamiliesEndToEnd()
    {
        using var root = new ApplicationCompositionRoot(new ApplicationCompositionOptions
        {
            UiDispatcher = ImmediateUiDispatcher.Instance
        });

        Assert.NotNull(root.PreviewProviderRegistry);
        Assert.NotNull(root.SharedPreviewDevicePool);
        Assert.Equal(30, root.PreviewProviderRegistry.Count);

        var registry = root.PreviewProviderRegistry;
        var cases = BuildAll28AssetFamilyResolutionCases();
        Assert.Equal(28, cases.Count);

        foreach (var testCase in cases)
        {
            var candidates = registry.ResolveCandidates(testCase.Request, testCase.CapabilityContext);
            Assert.True(candidates.Count > 0, $"No provider matched family '{testCase.FamilyName}'.");
            Assert.Equal(testCase.ExpectedProviderId, candidates[0].Provider.Descriptor.ProviderId);
        }

        Assert.False(root.SharedPreviewDevicePool.IsDisposed);
        root.Dispose();
        Assert.True(root.SharedPreviewDevicePool.IsDisposed);
    }

    private static List<(string FamilyName, PreviewResolutionRequest Request, PreviewCapabilityContext CapabilityContext, string ExpectedProviderId)>
        BuildAll28AssetFamilyResolutionCases()
    {
        var list = new List<(string, PreviewResolutionRequest, PreviewCapabilityContext, string)>();

        void AddSimple(string family, ClassIDType classId, string name, string expectedProviderId, Dictionary<string, object?>? props = null, string? scriptClass = null, string? scriptNs = null, string? ext = null, byte[]? header = null, AssetStudio.Object? obj = null)
        {
            var id = CreateIdentity($"fam-{family}", classId, name, ext != null ? $"assets/{name}{ext}" : null);
            var req = new PreviewResolutionRequest(id, AssetObject: obj);
            var ctx = new PreviewCapabilityContext
            {
                Identity = id,
                AssetObject = obj,
                ClassId = classId,
                ScriptClassName = scriptClass,
                ScriptNamespace = scriptNs,
                FileExtension = ext,
                HeaderBytes = header ?? ReadOnlyMemory<byte>.Empty,
                Properties = props ?? new Dictionary<string, object?>(StringComparer.Ordinal)
            };
            list.Add((family, req, ctx, expectedProviderId));
        }

        // 1-28 covering every Unity + external asset family
        AddSimple("1.Texture2D", ClassIDType.Texture2D, "Albedo", typeof(Texture2DPreviewProvider).Name is not null ? new Texture2DPreviewProvider().Descriptor.ProviderId : string.Empty);
        AddSimple("2.Texture2DArray", ClassIDType.Texture2DArray, "TerrainArray", new Texture2DArrayPreviewProvider().Descriptor.ProviderId);
        AddSimple("3.Cubemap", ClassIDType.Cubemap, "Skybox", new CubemapPreviewProvider().Descriptor.ProviderId);
        AddSimple("4.Sprite", ClassIDType.Sprite, "IconSprite", new SpritePreviewProvider().Descriptor.ProviderId);
        AddSimple("5.SpriteAtlas", ClassIDType.SpriteAtlas, "UiAtlas", new SpriteAtlasPreviewProvider().Descriptor.ProviderId);
        AddSimple("6.Mesh", ClassIDType.Mesh, "SwordMesh", MeshPreviewProvider.DefaultProviderId);
        AddSimple("7.SkinnedMeshRenderer", ClassIDType.SkinnedMeshRenderer, "HeroSkinned", new SkinnedMeshPreviewProvider().Descriptor.ProviderId);
        AddSimple("8.GameObject", ClassIDType.GameObject, "HeroPrefab", GameObjectAndPrefabPreviewProvider.DefaultProviderId);
        AddSimple("9.Animator", ClassIDType.AnimatorController, "HeroAnim", AnimatorPreviewProvider.DefaultProviderId);
        AddSimple("10.AnimationClip", ClassIDType.AnimationClip, "WalkClip", AnimationClipPreviewProvider.DefaultProviderId);
        AddSimple("11.Avatar", ClassIDType.Avatar, "HeroAvatar", AvatarPreviewProvider.DefaultProviderId);
        AddSimple("12.Material", ClassIDType.Material, "HeroMat", MaterialPreviewProvider.DefaultProviderId);
        AddSimple("13.Shader", ClassIDType.Shader, "StandardShader", ShaderPreviewProvider.DefaultProviderId);
        AddSimple("14.ComputeShader", ClassIDType.ComputeShader, "SkinningCompute", ComputeShaderPreviewProvider.DefaultProviderId);
        AddSimple("15.AudioClip", ClassIDType.AudioClip, "BgmClip", new AudioClipPreviewProvider().Descriptor.ProviderId);
        AddSimple("16.VideoClip", ClassIDType.VideoClip, "IntroVideo", new VideoPreviewProvider().Descriptor.ProviderId);
        AddSimple("17.Font", ClassIDType.Font, "MainFont", new FontPreviewProvider().Descriptor.ProviderId);
        AddSimple("18.TextAsset", ClassIDType.TextAsset, "readme.txt", new TextAssetPreviewProvider().Descriptor.ProviderId, header: Encoding.UTF8.GetBytes("Hello World"));

        // MonoBehaviour attached to a GameObject vs standalone ScriptableObject
        var attachedMb = CreateMonoBehaviourWithGameObject(hasGameObject: true);
        AddSimple("19.MonoBehaviour", ClassIDType.MonoBehaviour, "PlayerController", new MonoBehaviourPreviewProvider().Descriptor.ProviderId, scriptClass: "PlayerController", obj: attachedMb);

        var standaloneSo = CreateMonoBehaviourWithGameObject(hasGameObject: false);
        AddSimple("20.ScriptableObject", ClassIDType.MonoBehaviour, "ItemDatabase", new ScriptableObjectPreviewProvider().Descriptor.ProviderId, scriptClass: "ItemDatabase", obj: standaloneSo);

        AddSimple("21.TerrainData", ClassIDType.TerrainData, "WorldTerrain", new TerrainDataPreviewProvider().Descriptor.ProviderId);
        AddSimple("22.ParticleSystem", ClassIDType.ParticleSystem, "ExplosionVfx", ParticleSystemPreviewProvider.DefaultProviderId);
        AddSimple("23.UiCanvas", ClassIDType.RectTransform, "HudCanvas", UiCanvasPreviewProvider.DefaultProviderId);
        AddSimple("24.TextMeshPro", ClassIDType.MonoBehaviour, "LiberationSans SDF", new TextMeshProPreviewProvider().Descriptor.ProviderId, scriptClass: "TMP_FontAsset", scriptNs: "TMPro", obj: standaloneSo);
        AddSimple("25.UiToolkit", ClassIDType.TextAsset, "Menu.uxml", new UiToolkitPreviewProvider().Descriptor.ProviderId, ext: ".uxml", header: Encoding.UTF8.GetBytes("<ui:UXML xmlns:ui=\"UnityEngine.UIElements\"/>"));

        byte[] moc3 = { (byte)'M', (byte)'O', (byte)'C', (byte)'3', 4, 0, 0, 0 };
        AddSimple("26.Live2D", ClassIDType.TextAsset, "haru.moc3", Live2DPreviewProvider.DefaultProviderId, ext: ".moc3", header: moc3);
        AddSimple("27.Scene3D", ClassIDType.SceneAsset, "MainScene", Scene3DPreviewProvider.DefaultProviderId);
        AddSimple("28.ExternalMiddleware", ClassIDType.TextAsset, "sfx.bnk", ExternalMiddlewarePreviewProvider.DefaultProviderId, ext: ".bnk", header: BuildWwiseBkhdBytes());

        return list;
    }

    private static PreviewAssetIdentity CreateIdentity(
        string assetId,
        ClassIDType classId,
        string displayName,
        string? containerPath = null) =>
        new(
            ProjectSessionId: "proj-test",
            TabId: "tab-1",
            AssetUniqueId: assetId,
            PathId: 1001,
            SerializedFileName: "test.assets",
            ClassId: classId,
            DisplayName: displayName,
            ContainerPath: containerPath);

    private static TextAsset CreateTextAsset(string name, byte[] bytes)
    {
        var ta = (TextAsset)RuntimeHelpers.GetUninitializedObject(typeof(TextAsset));
        ta.type = ClassIDType.TextAsset;
        ta.m_Name = name;
        ta.m_Script = bytes;
        ta.version = [2022, 3, 10, 1];
        return ta;
    }

    private static MonoBehaviour CreateMonoBehaviourWithGameObject(bool hasGameObject)
    {
        var mb = (MonoBehaviour)RuntimeHelpers.GetUninitializedObject(typeof(MonoBehaviour));
        mb.type = ClassIDType.MonoBehaviour;
        mb.m_GameObject = new PPtr<GameObject>(fileID: 0, pathID: hasGameObject ? 42 : 0, assetsFile: null!);
        mb.m_Script = new PPtr<MonoScript>(fileID: 0, pathID: 0, assetsFile: null!);
        mb.version = [2022, 3, 10, 1];
        return mb;
    }

    private static byte[] BuildMagicHeader(string fourCc, int totalLength)
    {
        var bytes = new byte[Math.Max(fourCc.Length, totalLength)];
        Encoding.ASCII.GetBytes(fourCc, bytes);
        return bytes;
    }

    private static byte[] BuildHcaHeader()
    {
        var bytes = new byte[32];
        bytes[0] = (byte)'H';
        bytes[1] = (byte)'C';
        bytes[2] = (byte)'A';
        bytes[3] = 0;
        BinaryPrimitives.WriteUInt16BigEndian(bytes.AsSpan(4, 2), 0x0200);
        BinaryPrimitives.WriteUInt16BigEndian(bytes.AsSpan(6, 2), 32);
        return bytes;
    }

    private static byte[] BuildWwiseBkhdBytes()
    {
        var bytes = new byte[28];
        Encoding.ASCII.GetBytes("BKHD", bytes);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(4, 4), 20u);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(8, 4), 140u);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(12, 4), 12345u);
        return bytes;
    }

    private static byte[] BuildSpine4BinaryHeader(string version)
    {
        byte[] verBytes = Encoding.UTF8.GetBytes(version);
        var bytes = new byte[8 + 1 + verBytes.Length + 16];
        bytes[8] = (byte)(verBytes.Length + 1);
        Buffer.BlockCopy(verBytes, 0, bytes, 9, verBytes.Length);
        return bytes;
    }

    private static ExtensionManifest CreateManifest(
        string id,
        string name,
        string entryAssembly,
        string entryType,
        ExtensionIsolationMode isolationMode,
        string[] formatIds,
        string[] extensions)
    {
        return new ExtensionManifest
        {
            SchemaVersion = ExtensionManifest.CurrentSchemaVersion,
            Id = id,
            Name = name,
            Version = "1.0.0",
            MinApiVersion = ExtensionApiVersion.CurrentApiVersion.ToString(),
            MaxApiVersion = "1.99.99",
            EntryAssembly = entryAssembly,
            EntryType = entryType,
            IsolationMode = isolationMode,
            Capabilities = new[]
            {
                new ExtensionManifestCapability
                {
                    CapabilityKind = ExtensionCapabilityKind.AssetPreviewer,
                    FormatIds = formatIds,
                    SupportedExtensions = extensions,
                    Priority = 25,
                    ApiVersion = ExtensionApiVersion.CurrentApiVersion.ToString(),
                    IsReadOnly = true
                }
            },
            RequiredPermissions = Array.Empty<string>(),
            Publisher = "Test Suite",
            LicenseSpdx = "MIT"
        };
    }

    private static string CreatePluginPackage(
        string pluginsRoot,
        string folderName,
        ExtensionManifest manifestTemplate,
        string sourceAssemblyPath)
    {
        string packageDir = Path.Combine(pluginsRoot, folderName);
        Directory.CreateDirectory(packageDir);

        string entryTarget = Path.Combine(packageDir, manifestTemplate.EntryAssembly);
        File.Copy(sourceAssemblyPath, entryTarget, overwrite: true);
        string sha256 = ExtensionPackageVerifier.ComputeFileSha256Hex(entryTarget);

        var finalized = new ExtensionManifest
        {
            SchemaVersion = manifestTemplate.SchemaVersion,
            Id = manifestTemplate.Id,
            Name = manifestTemplate.Name,
            Version = manifestTemplate.Version,
            MinApiVersion = manifestTemplate.MinApiVersion,
            MaxApiVersion = manifestTemplate.MaxApiVersion,
            EntryAssembly = manifestTemplate.EntryAssembly,
            EntryType = manifestTemplate.EntryType,
            IsolationMode = manifestTemplate.IsolationMode,
            Dependencies = manifestTemplate.Dependencies,
            Capabilities = manifestTemplate.Capabilities,
            RequiredPermissions = manifestTemplate.RequiredPermissions,
            Sha256 = sha256,
            Publisher = manifestTemplate.Publisher,
            LicenseSpdx = manifestTemplate.LicenseSpdx
        };

        File.WriteAllText(
            Path.Combine(packageDir, ExtensionRegistry.ManifestFileName),
            finalized.ToJson(),
            new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        return packageDir;
    }

    private sealed class RecordingSurfaceHost : IPreviewSurfaceHost
    {
        public bool IsClosingOrClosed { get; set; }
        public PreviewSurfaceKind ActiveSurfaceKind { get; private set; }
        public bool IsLoading { get; private set; }
        public PreviewPresentationModel? LastPresentation { get; private set; }

        public bool PostIfCurrent(PreviewSession session, Action action)
        {
            if (IsClosingOrClosed || !session.IsCurrentAndUsable)
            {
                return false;
            }

            action();
            return true;
        }

        public ValueTask<bool> InvokeIfCurrentAsync(PreviewSession session, Action action, CancellationToken cancellationToken = default)
        {
            if (IsClosingOrClosed || !session.IsCurrentAndUsable || cancellationToken.IsCancellationRequested)
            {
                return ValueTask.FromResult(false);
            }

            action();
            return ValueTask.FromResult(true);
        }

        public ValueTask<bool> PresentAsync(PreviewSession session, PreviewPresentationModel presentation, CancellationToken cancellationToken = default)
        {
            if (IsClosingOrClosed || !session.IsCurrentAndUsable || cancellationToken.IsCancellationRequested)
            {
                return ValueTask.FromResult(false);
            }

            LastPresentation = presentation;
            ActiveSurfaceKind = presentation.SurfaceKind;
            return ValueTask.FromResult(true);
        }

        public void ClearSurface(PreviewSession? session = null, string? placeholderTitle = null)
        {
            LastPresentation = null;
            ActiveSurfaceKind = PreviewSurfaceKind.None;
        }

        public void SuspendActiveSurface() { }
        public void ResumeActiveSurface() { }

        public void UpdateLoadingState(PreviewSession session, bool isLoading, string? statusText = null)
        {
            IsLoading = isLoading;
        }
    }

    private sealed class CustomDynamicPreviewProvider : IPreviewProvider
    {
        public const string CustomId = "custom.dynamic.myfmt";

        public PreviewProviderDescriptor Descriptor { get; } = new(
            ProviderId: CustomId,
            DisplayName: "Custom Dynamic Format Preview",
            Priority: 250,
            SupportedClassIds: new HashSet<ClassIDType>(),
            PrimarySurface: PreviewSurfaceKind.Text,
            IsExternalPlugin: false,
            SupportsIncrementalUpdates: false,
            SupportsSuspension: true,
            FallbackAllowed: true);

        public PreviewCapabilityVerdict EvaluateCapability(PreviewCapabilityContext context)
        {
            if (string.Equals(context.FileExtension, ".myfmt", StringComparison.OrdinalIgnoreCase))
            {
                return PreviewCapabilityVerdict.Supported(specificity: 200);
            }

            return PreviewCapabilityVerdict.Unsupported();
        }

        public ValueTask<PreviewDependencyBundle> LoadDependenciesAsync(PreviewPipelineContext context, CancellationToken cancellationToken) =>
            ValueTask.FromResult(PreviewDependencyBundle.Empty);

        public ValueTask<PreviewDecodedPayload> DecodeAsync(PreviewPipelineContext context, PreviewDependencyBundle dependencies, CancellationToken cancellationToken) =>
            ValueTask.FromResult(new PreviewDecodedPayload(CustomId, Encoding.UTF8.GetString(context.CapabilityContext.HeaderBytes.Span)));

        public ValueTask<PreviewPreparedData> PrepareDataAsync(PreviewPipelineContext context, PreviewDecodedPayload decoded, CancellationToken cancellationToken) =>
            ValueTask.FromResult(new PreviewPreparedData(CustomId, PreviewSurfaceKind.Text, "CUSTOM_RENDERED:" + decoded.Data));

        public PreviewPresentationModel BuildPresentationModel(PreviewPipelineContext context, PreviewPreparedData prepared) =>
            new()
            {
                SurfaceKind = PreviewSurfaceKind.Text,
                ProviderId = CustomId,
                Title = context.Request.Identity.DisplayName,
                TextContent = prepared.Data as string
            };

        public async ValueTask<IPreviewActiveHandle> InitializeAndRenderAsync(
            PreviewPipelineContext context,
            PreviewPresentationModel presentation,
            IPreviewSurfaceHost surfaceHost,
            CancellationToken cancellationToken)
        {
            await surfaceHost.PresentAsync(context.Session, presentation, cancellationToken).ConfigureAwait(false);
            return new DelegatePreviewActiveHandle(CustomId, PreviewSurfaceKind.Text);
        }
    }

    private sealed class StubPreviewerOutOfProcessRunner : IOutOfProcessExtensionRunner
    {
        private readonly string _mediaType;
        private readonly byte[] _outputBytes;
        private readonly IReadOnlyList<ExtensionDiagnostic> _diagnostics;

        public StubPreviewerOutOfProcessRunner(
            string mediaType,
            byte[] outputBytes,
            IReadOnlyList<ExtensionDiagnostic> diagnostics)
        {
            _mediaType = mediaType;
            _outputBytes = outputBytes;
            _diagnostics = diagnostics;
        }

        public int InvocationCount { get; private set; }
        public OutOfProcessInvocationRequest? LastRequest { get; private set; }

        public Task<OutOfProcessInvocationResponse> InvokeAsync(
            OutOfProcessInvocationRequest request,
            CancellationToken cancellationToken)
        {
            InvocationCount++;
            LastRequest = request;

            if (!string.IsNullOrWhiteSpace(request.OutputPayloadFilePath))
            {
                File.WriteAllBytes(request.OutputPayloadFilePath, _outputBytes);
            }

            string payloadJson = JsonSerializer.Serialize(new
            {
                data = new
                {
                    mediaType = _mediaType,
                    width = 0,
                    height = 0
                },
                warnings = Array.Empty<string>()
            });

            return Task.FromResult(new OutOfProcessInvocationResponse(
                ExtensionOperationStatus.Succeeded,
                PayloadJson: payloadJson,
                ErrorMessage: null,
                ExitCode: 0,
                WasTerminatedForTimeout: false,
                Diagnostics: _diagnostics)
            {
                OutputPayloadFilePath = request.OutputPayloadFilePath,
                OutputPayloadLength = _outputBytes.Length
            });
        }
    }

    private sealed class StubShaderPreviewDevice : IShaderPreviewDevice
    {
        public string BackendName => "StubD3D11";
        public ShaderPreviewBackendKind BackendKind => ShaderPreviewBackendKind.Direct3D11;
        public PreviewDeviceCapabilities Capabilities => new(
            SupportsCompute: true,
            SupportsAppendBuffer: true,
            SupportsVertexRenderTargetArrayIndex: true,
            SupportsClipControlZeroToOne: true,
            SupportsS3tc: true,
            SupportsRgtc: true,
            SupportsBptc: true,
            MaxMsaaSamples: 4,
            IsSoftwareRenderer: false);

        public IDisposable EnterContextScope() => new NoOpDisposable();
        public GpuBufferHandle CreateBuffer(ReadOnlySpan<byte> initialData, PreviewBufferKind kind, bool mutable = false, int structureStride = 0) => default;
        public void UpdateBuffer(GpuBufferHandle buffer, ReadOnlySpan<byte> data) { }
        public void DestroyBuffer(GpuBufferHandle buffer) { }
        public GpuComputeBufferHandle CreateComputeBuffer(int elementCount, int elementStride) => default;
        public GpuAppendBufferHandle CreateAppendBuffer(int capacity, int elementStride) => default;
        public GpuTextureHandle CreateTexture(PreviewTextureDesc desc, ReadOnlySpan<byte> initialData = default, ReadOnlySpan<PreviewTextureSubresource> subresources = default) => default;
        public void UpdateTexture2D(GpuTextureHandle texture, ReadOnlySpan<byte> pixels, int rowPitch, int arraySlice = 0, int mipLevel = 0) { }
        public void DestroyTexture(GpuTextureHandle texture) { }
        public GpuSamplerHandle CreateSampler(PreviewSamplerDesc desc) => default;
        public void DestroySampler(GpuSamplerHandle sampler) { }
        public GpuGraphicsPipelineHandle CreateGraphicsPipeline(PreviewGraphicsPipelineDesc desc) => default;
        public void DestroyGraphicsPipeline(GpuGraphicsPipelineHandle pipeline) { }
        public GpuComputePipelineHandle CreateComputePipeline(PreviewComputePipelineDesc desc) => default;
        public void ClearBindings() { }
        public void ClearFrame(GpuTextureHandle colorTarget, GpuTextureHandle depthTarget, int size, bool showBackgroundPattern, float background = 0.18f, float depthValue = 1f) { }
        public void ClearColor(GpuTextureHandle colorTarget, NumericsVector4 color) { }
        public void ClearDepth(GpuTextureHandle depthTarget, float value, bool clearStencil = false) { }
        public void ClearComputeOutput(GpuComputeBufferHandle buffer) { }
        public void ClearComputeOutput(GpuTextureHandle texture) { }
        public void SetRenderPass(PreviewRenderPassDesc pass) { }
        public void SetGeometry(GpuBufferHandle vertexBuffer, GpuBufferHandle indexBuffer, int vertexStride, PreviewPrimitiveTopology topology) { }
        public void SetTopology(PreviewPrimitiveTopology topology) { }
        public void BindComputePipeline(GpuComputePipelineHandle pipeline) { }
        public void SetConstantBuffer(ShaderPreviewProgramKind stage, int slot, GpuBufferHandle buffer) { }
        public void SetTexture(ShaderPreviewProgramKind stage, int slot, GpuTextureHandle texture) { }
        public void SetSampler(ShaderPreviewProgramKind stage, int slot, GpuSamplerHandle sampler) { }
        public void SetStructuredBuffer(ShaderPreviewProgramKind stage, int slot, GpuBufferHandle buffer) { }
        public void SetStructuredBuffer(ShaderPreviewProgramKind stage, int slot, GpuComputeBufferHandle buffer) { }
        public void SetStructuredBuffer(ShaderPreviewProgramKind stage, int slot, GpuAppendBufferHandle buffer) { }
        public void SetComputeOutput(int slot, GpuComputeBufferHandle buffer) { }
        public void SetComputeOutput(int slot, GpuTextureHandle texture) { }
        public void DrawIndexed(int indexCount, int startIndex = 0) { }
        public void DrawVertices(int vertexCount) { }
        public void DrawAppendPoints(GpuAppendBufferHandle appendBuffer) { }
        public void Dispatch(uint groupsX, uint groupsY, uint groupsZ) { }
        public void CopyColor(GpuTextureHandle source, GpuTextureHandle destination, bool resolveMultisample) { }
        public void CopySubresource(GpuTextureHandle source, int sourceMip, int sourceSlice, GpuTextureHandle destination, int destinationMip, int destinationSlice) { }
        public void RequireMultisampling(PreviewTextureFormat format, int sampleCount) { }
        public void RequireVertexRenderTargetArrayIndex() { }
        public byte[] ReadPixels(GpuTextureHandle source, int width, int height, PreviewTextureFormat format) => new byte[width * height * 4];
        public void Dispose() { }

        private sealed class NoOpDisposable : IDisposable
        {
            public void Dispose() { }
        }
    }

    private sealed class TempSandbox : IDisposable
    {
        public string RootPath { get; }

        public TempSandbox()
        {
            RootPath = Path.Combine(Path.GetTempPath(), $"AssetStudioSdkPreviewTests_{Guid.NewGuid():N}");
            Directory.CreateDirectory(RootPath);
        }

        public void Dispose()
        {
            try
            {
                if (Directory.Exists(RootPath))
                {
                    Directory.Delete(RootPath, recursive: true);
                }
            }
            catch
            {
            }
        }
    }

    [Fact]
    public async Task PreviewSurfaceHost_LargePluginTextTextAssetAndMonoBehaviour_RendersFullContentWithoutTruncation()
    {
        using var sandbox = new TempSandbox();
        string pluginsRoot = Path.Combine(sandbox.RootPath, "Plugins");
        string configPath = Path.Combine(sandbox.RootPath, "plugins-config.json");

        CreatePluginPackage(
            pluginsRoot,
            "sdk-large-text",
            CreateManifest(
                id: MultiModeTestPreviewerExtension.ExtensionId,
                name: "Multi-Mode SDK Previewer",
                entryAssembly: "LargeTextPlugin.dll",
                entryType: typeof(MultiModeTestPreviewerExtension).FullName!,
                isolationMode: ExtensionIsolationMode.TrustedInProcess,
                formatIds: new[] { "text" },
                extensions: new[] { ".txtfmt" }),
            typeof(MultiModeTestPreviewerExtension).Assembly.Location);

        using var manager = new PluginRuntimeManager(
            configurationPath: configPath,
            middlewareRegistry: ExternalMiddlewareRegistry.CreateEmpty(),
            includeDefaultDirectories: false,
            includeLegacyDecryptionDirectories: false,
            transientPluginDirectories: new[] { pluginsRoot });
        manager.DiscoverAndLoadAll(requireIntegrityCheck: true);
        var enabled = manager.EnablePlugin(MultiModeTestPreviewerExtension.ExtensionId, grantInProcessConsent: true);
        Assert.True(enabled.Success, enabled.Message);

        var registry = BuiltInPreviewProviderRegistration.CreateDefaultRegistry();
        SdkExtensionPreviewRegistrySynchronizer.Sync(manager, registry);

        using var lifecycle = new PreviewLifecycleCoordinator();
        using var previewVm = new PreviewSessionViewModel(static a => a());
        using var surfaceHost = new PreviewSurfaceHost(new PreviewSurfaceHostAdapters
        {
            UiDispatcher = ImmediateUiDispatcher.Instance,
            IsWindowClosingOrClosed = static () => false,
            GetPreviewSession = () => previewVm
        });
        var runner = new PreviewPipelineRunner(registry, lifecycle);

        // 1. SDK plugin output >100,000 chars (120,010 chars ending with END_MARKER) must NOT be truncated by PreviewSurfaceHost.
        var pluginAsset = CreateTextAsset("large_plugin.txtfmt", Encoding.UTF8.GetBytes("input-text"));
        var pluginIdentity = CreateIdentity("sdk-large-text#1", ClassIDType.TextAsset, "large_plugin.txtfmt");
        var pluginCap = new PreviewCapabilityContext
        {
            Identity = pluginIdentity,
            AssetObject = pluginAsset,
            ClassId = ClassIDType.TextAsset,
            Properties = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                [SdkExtensionPreviewProviderAdapter.FormatIdPropertyKey] = "text"
            }
        };

        var pluginResult = await runner.ExecuteAsync(new PreviewResolutionRequest(pluginIdentity, AssetObject: pluginAsset), pluginCap, surfaceHost);
        Assert.Equal(PreviewExecutionStatus.Succeeded, pluginResult.Status);
        Assert.Equal(120_010, previewVm.TextContent.Length);
        Assert.EndsWith("END_MARKER", previewVm.TextContent, StringComparison.Ordinal);
        Assert.DoesNotContain("[Truncated", previewVm.TextContent, StringComparison.OrdinalIgnoreCase);

        // 2. Standard TextAsset >100,000 chars through built-in TextAssetPreviewProvider must render in full without truncation.
        var builtInRegistry = BuiltInPreviewProviderRegistration.CreateDefaultRegistry();
        var builtInRunner = new PreviewPipelineRunner(builtInRegistry, lifecycle);
        string rawLargeText = new string('T', 125_000) + "TEXT_TAIL_OK";
        var textAsset = CreateTextAsset("large_doc.txt", Encoding.UTF8.GetBytes(rawLargeText));
        var textIdentity = CreateIdentity("text-large#2", ClassIDType.TextAsset, "large_doc.txt");
        var textCap = new PreviewCapabilityContext
        {
            Identity = textIdentity,
            AssetObject = textAsset,
            ClassId = ClassIDType.TextAsset,
            FileExtension = ".txt"
        };

        var textResult = await builtInRunner.ExecuteAsync(new PreviewResolutionRequest(textIdentity, AssetObject: textAsset), textCap, surfaceHost);
        Assert.Equal(PreviewExecutionStatus.Succeeded, textResult.Status);
        Assert.Equal(TextAssetPreviewProvider.DefaultProviderId, textResult.ProviderId);
        Assert.True(
            previewVm.TextContent.Length >= rawLargeText.Length,
            $"Expected TextContent.Length >= {rawLargeText.Length} but got {previewVm.TextContent.Length} (Provider={textResult.ProviderId}, Surface={textResult.SurfaceKind}, PreviewHead='{previewVm.TextContent[..Math.Min(160, previewVm.TextContent.Length)]}').");
        Assert.Contains("TEXT_TAIL_OK", previewVm.TextContent, StringComparison.Ordinal);
        Assert.DoesNotContain("[Truncated", previewVm.TextContent, StringComparison.OrdinalIgnoreCase);

        // 3. StructuredMonoBehaviourPreviewPayload >100,000-char JSON must NOT be truncated in PreviewSurfaceHost.
        string largeJson = "{\"blob\":\"" + new string('M', 120_000) + "MONO_TAIL_OK\"}";
        var mbHandle = new AssetHandle { Name = "LargeMono", PathID = 3, Type = ClassIDType.MonoBehaviour, SerializedFileName = "test.assets" };
        var mbItem = new AssetItem(mbHandle) { TypeString = "MonoBehaviour" };
        var treeResult = new MonoBehaviourTreeBuildResult
        {
            Roots = new[]
            {
                new AssetPropertyNode
                {
                    Name = "blob",
                    TypeHint = "string",
                    ValueText = largeJson,
                    Path = "blob"
                }
            },
            TotalNodeCount = 1,
            PPtrCount = 0,
            WasTruncated = false,
            SummaryText = "1 node"
        };
        var mbPayload = new StructuredMonoBehaviourPreviewPayload
        {
            TreeResult = treeResult,
            JsonText = largeJson,
            SummaryText = "1 node"
        };
        var mbIdentity = CreateIdentity("mono-large#3", ClassIDType.MonoBehaviour, "LargeMono");
        using var mbSession = new PreviewSession(mbIdentity, sessionGeneration: 99);
        var mbPresentation = new PreviewPresentationModel
        {
            SurfaceKind = PreviewSurfaceKind.MonoBehaviour,
            ProviderId = MonoBehaviourPreviewProvider.DefaultProviderId,
            Title = "LargeMono",
            Payload = mbPayload,
            Properties = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                [PreviewSurfaceHost.HostPropertyKeys.AssetItem] = mbItem
            }
        };

        Assert.True(await surfaceHost.PresentAsync(mbSession, mbPresentation));
        Assert.Equal(largeJson.Length, previewVm.MonoBehaviourJsonText.Length);
        Assert.EndsWith("MONO_TAIL_OK\"}", previewVm.MonoBehaviourJsonText, StringComparison.Ordinal);
        Assert.DoesNotContain("[Truncated", previewVm.MonoBehaviourJsonText, StringComparison.OrdinalIgnoreCase);

        lifecycle.ReleaseActiveSession();
    }

    [Fact]
    public void LeasedShaderPreviewDeviceProxy_DestroysAppendBuffersAndComputePipelines_AndNativeSpirVRejectsExplicitNonVulkanBackend()
    {
        var trackingDevice = new TrackingAppendAndComputeDevice();
        using var pool = new SharedPreviewDevicePool(
            deviceFactory: _ => trackingDevice,
            isAvailableProbe: static () => true,
            preferredBackendProbe: static () => ShaderPreviewBackendKind.Direct3D11,
            preferredBackendNameProbe: static () => "Tracking D3D11");

        // 1. Leased proxy must track and destroy AppendBuffers and ComputePipelines upon lease disposal.
        using (var lease = pool.AcquireLease())
        {
            var appendHandle = lease.Device.CreateAppendBuffer(capacity: 256, elementStride: 16);
            var dummyStage = new ShaderPreviewStage(
                new byte[] { 1, 2, 3, 4 },
                Array.Empty<ShaderPreviewBuffer>(),
                Array.Empty<ShaderPreviewTextureBinding>());
            var dummyKernel = new ShaderPreviewComputeKernel(
                "TrackShader",
                "CSMain",
                dummyStage,
                1u,
                1u,
                1u,
                Array.Empty<ShaderPreviewComputeOutput>());
            var computeHandle = lease.Device.CreateComputePipeline(new PreviewComputePipelineDesc(dummyKernel));
            Assert.True(appendHandle.IsValid);
            Assert.True(computeHandle.IsValid);
            Assert.Equal(1, trackingDevice.LiveAppendBuffers);
            Assert.Equal(1, trackingDevice.LiveComputePipelines);
        }

        Assert.Equal(1, trackingDevice.DestroyedAppendBuffers);
        Assert.Equal(1, trackingDevice.DestroyedComputePipelines);
        Assert.Equal(0, trackingDevice.LiveAppendBuffers);
        Assert.Equal(0, trackingDevice.LiveComputePipelines);

        // 2. Native SPIR-V bytecode must throw NotSupportedException when a non-Vulkan backend is explicitly configured.
        var nonVulkanFactory = pool.CreateRendererFactory(
            new SharedPreviewDeviceKey(PreferredBackend: ShaderPreviewBackendKind.Direct3D11));
        byte[] spirvBytes = { 0x03, 0x02, 0x23, 0x07, 0x00, 0x00, 0x01, 0x00 };
        var spirvStage = new ShaderPreviewStage(
            spirvBytes,
            Array.Empty<ShaderPreviewBuffer>(),
            Array.Empty<ShaderPreviewTextureBinding>());
        var spirvKernel = new ShaderPreviewComputeKernel(
            "SpirvTest",
            "CSMain",
            spirvStage,
            1u,
            1u,
            1u,
            Array.Empty<ShaderPreviewComputeOutput>());
        var spirvScene = new ShaderPreviewScene(
            ShaderName: "SpirvTest",
            Geometry: ShaderPreviewGeometry.Sphere,
            IsAnimated: false,
            Operations: new ShaderPreviewOperation[] { new ShaderPreviewDispatch(spirvKernel, 1u, 1u, 1u) },
            AmbientLinear: new System.Numerics.Vector3(0.1f, 0.1f, 0.1f),
            Lights: new[] { new ShaderPreviewLight(System.Numerics.Vector3.UnitY, System.Numerics.Vector3.One) },
            Values: new Dictionary<string, NumericsVector4>(StringComparer.Ordinal),
            Textures: new Dictionary<string, ShaderPreviewTexture>(StringComparer.Ordinal),
            UnusedMaterialKeywords: Array.Empty<string>(),
            LightingPass: BuiltInLightingPass.None,
            ImageEffect: null,
            CameraTextures: new HashSet<string>(StringComparer.Ordinal));

        var ex = Assert.Throws<NotSupportedException>(() => nonVulkanFactory.Create(spirvScene));
        Assert.Contains("SPIR-V", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    private sealed class TrackingAppendAndComputeDevice : IShaderPreviewDevice
    {
        private int _nextId = 1;
        private int _liveAppendBuffers;
        private int _destroyedAppendBuffers;
        private int _liveComputePipelines;
        private int _destroyedComputePipelines;

        public int LiveAppendBuffers => Volatile.Read(ref _liveAppendBuffers);
        public int DestroyedAppendBuffers => Volatile.Read(ref _destroyedAppendBuffers);
        public int LiveComputePipelines => Volatile.Read(ref _liveComputePipelines);
        public int DestroyedComputePipelines => Volatile.Read(ref _destroyedComputePipelines);

        public string BackendName => "TrackingD3D11";
        public ShaderPreviewBackendKind BackendKind => ShaderPreviewBackendKind.Direct3D11;
        public PreviewDeviceCapabilities Capabilities => new(
            SupportsCompute: true,
            SupportsAppendBuffer: true,
            SupportsVertexRenderTargetArrayIndex: true,
            SupportsClipControlZeroToOne: true,
            SupportsS3tc: true,
            SupportsRgtc: true,
            SupportsBptc: true,
            MaxMsaaSamples: 4,
            IsSoftwareRenderer: false);

        public IDisposable EnterContextScope() => NoOpDisposable.Instance;
        public GpuBufferHandle CreateBuffer(ReadOnlySpan<byte> initialData, PreviewBufferKind kind, bool mutable = false, int structureStride = 0) => new(Interlocked.Increment(ref _nextId));
        public void UpdateBuffer(GpuBufferHandle buffer, ReadOnlySpan<byte> data) { }
        public void DestroyBuffer(GpuBufferHandle buffer) { }
        public GpuComputeBufferHandle CreateComputeBuffer(int elementCount, int elementStride) => new(Interlocked.Increment(ref _nextId));
        public GpuAppendBufferHandle CreateAppendBuffer(int capacity, int elementStride)
        {
            Interlocked.Increment(ref _liveAppendBuffers);
            return new GpuAppendBufferHandle(Interlocked.Increment(ref _nextId));
        }
        public void DestroyAppendBuffer(GpuAppendBufferHandle buffer)
        {
            if (buffer.IsValid)
            {
                Interlocked.Decrement(ref _liveAppendBuffers);
                Interlocked.Increment(ref _destroyedAppendBuffers);
            }
        }
        public GpuTextureHandle CreateTexture(PreviewTextureDesc desc, ReadOnlySpan<byte> initialData = default, ReadOnlySpan<PreviewTextureSubresource> subresources = default) => new(Interlocked.Increment(ref _nextId));
        public void UpdateTexture2D(GpuTextureHandle texture, ReadOnlySpan<byte> pixels, int rowPitch, int arraySlice = 0, int mipLevel = 0) { }
        public void DestroyTexture(GpuTextureHandle texture) { }
        public GpuSamplerHandle CreateSampler(PreviewSamplerDesc desc) => new(Interlocked.Increment(ref _nextId));
        public void DestroySampler(GpuSamplerHandle sampler) { }
        public GpuGraphicsPipelineHandle CreateGraphicsPipeline(PreviewGraphicsPipelineDesc desc) => new(Interlocked.Increment(ref _nextId));
        public void DestroyGraphicsPipeline(GpuGraphicsPipelineHandle pipeline) { }
        public GpuComputePipelineHandle CreateComputePipeline(PreviewComputePipelineDesc desc)
        {
            Interlocked.Increment(ref _liveComputePipelines);
            return new GpuComputePipelineHandle(Interlocked.Increment(ref _nextId));
        }
        public void DestroyComputePipeline(GpuComputePipelineHandle pipeline)
        {
            if (pipeline.IsValid)
            {
                Interlocked.Decrement(ref _liveComputePipelines);
                Interlocked.Increment(ref _destroyedComputePipelines);
            }
        }
        public void ClearBindings() { }
        public void ClearFrame(GpuTextureHandle colorTarget, GpuTextureHandle depthTarget, int size, bool showBackgroundPattern, float background = 0.18f, float depthValue = 1f) { }
        public void ClearColor(GpuTextureHandle colorTarget, NumericsVector4 color) { }
        public void ClearDepth(GpuTextureHandle depthTarget, float value, bool clearStencil = false) { }
        public void ClearComputeOutput(GpuComputeBufferHandle buffer) { }
        public void ClearComputeOutput(GpuTextureHandle texture) { }
        public void SetRenderPass(PreviewRenderPassDesc pass) { }
        public void SetGeometry(GpuBufferHandle vertexBuffer, GpuBufferHandle indexBuffer, int vertexStride, PreviewPrimitiveTopology topology) { }
        public void SetTopology(PreviewPrimitiveTopology topology) { }
        public void BindComputePipeline(GpuComputePipelineHandle pipeline) { }
        public void SetConstantBuffer(ShaderPreviewProgramKind stage, int slot, GpuBufferHandle buffer) { }
        public void SetTexture(ShaderPreviewProgramKind stage, int slot, GpuTextureHandle texture) { }
        public void SetSampler(ShaderPreviewProgramKind stage, int slot, GpuSamplerHandle sampler) { }
        public void SetStructuredBuffer(ShaderPreviewProgramKind stage, int slot, GpuBufferHandle buffer) { }
        public void SetStructuredBuffer(ShaderPreviewProgramKind stage, int slot, GpuComputeBufferHandle buffer) { }
        public void SetStructuredBuffer(ShaderPreviewProgramKind stage, int slot, GpuAppendBufferHandle buffer) { }
        public void SetComputeOutput(int slot, GpuComputeBufferHandle buffer) { }
        public void SetComputeOutput(int slot, GpuTextureHandle texture) { }
        public void DrawIndexed(int indexCount, int startIndex = 0) { }
        public void DrawVertices(int vertexCount) { }
        public void DrawAppendPoints(GpuAppendBufferHandle appendBuffer) { }
        public void Dispatch(uint groupsX, uint groupsY, uint groupsZ) { }
        public void CopyColor(GpuTextureHandle source, GpuTextureHandle destination, bool resolveMultisample) { }
        public void CopySubresource(GpuTextureHandle source, int sourceMip, int sourceSlice, GpuTextureHandle destination, int destinationMip, int destinationSlice) { }
        public void RequireMultisampling(PreviewTextureFormat format, int sampleCount) { }
        public void RequireVertexRenderTargetArrayIndex() { }
        public byte[] ReadPixels(GpuTextureHandle source, int width, int height, PreviewTextureFormat format) => new byte[width * height * 4];
        public void Dispose() { }

        private sealed class NoOpDisposable : IDisposable
        {
            public static readonly NoOpDisposable Instance = new();
            public void Dispose() { }
        }
    }
}

public sealed class MultiModeTestPreviewerExtension : IExtensionAssetPreviewer
{
    public const string ExtensionId = "test.plugin.multimode-previewer";

    private static readonly IReadOnlyList<ExtensionCapabilityDescriptor> DeclaredCaps = new[]
    {
        new ExtensionCapabilityDescriptor(
            ExtensionCapabilityKind.AssetPreviewer,
            new[] { "rgba8", "png", "text", "json" },
            new[] { ".rgba8", ".pngfmt", ".txtfmt", ".jsonfmt" },
            25,
            ExtensionApiVersion.CurrentApiVersion,
            true)
    };

    public string Id => ExtensionId;
    public string Name => "Multi-Mode SDK Previewer";
    public ExtensionApiVersion Version => new(1, 0, 0);
    public ExtensionApiVersion TargetApiVersion => ExtensionApiVersion.CurrentApiVersion;
    public IReadOnlyList<ExtensionCapabilityDescriptor> Capabilities => DeclaredCaps;

    public ValueTask InitializeAsync(ExtensionOperationContext context) => ValueTask.CompletedTask;

    public bool CanPreview(ExtensionAssetDescriptor asset) =>
        asset != null && asset.FormatId is "rgba8" or "png" or "text" or "json";

    public ValueTask<ExtensionResult<ExtensionPreviewFrame>> RenderPreviewAsync(
        ExtensionAssetDescriptor asset,
        OwnedBufferLease payload,
        ExtensionOperationContext context)
    {
        context.ThrowIfCancellationRequested();
        context.ReportProgress(1, 2, "Decoding", asset.Name);
        context.Diagnostics.Info("TEST_PREVIEW_DIAG", $"Previewed '{asset.Name}' as {asset.FormatId}", ExtensionId);

        if (string.Equals(asset.FormatId, "rgba8", StringComparison.OrdinalIgnoreCase))
        {
            byte[] rgba =
            {
                255, 64, 32, 255,   0, 255, 0, 255,
                0, 0, 255, 255,     255, 255, 255, 255
            };
            var frame = new ExtensionPreviewFrame("image/rgba8", 2, 2, OwnedBufferLease.CopyFrom(rgba));
            return ValueTask.FromResult(ExtensionResult<ExtensionPreviewFrame>.Success(frame, context.Diagnostics.Snapshot()));
        }

        if (string.Equals(asset.FormatId, "png", StringComparison.OrdinalIgnoreCase))
        {
            using var bmp = new SKBitmap(2, 2, SKColorType.Bgra8888, SKAlphaType.Unpremul);
            bmp.Erase(new SKColor(10, 20, 30, 255));
            using var image = SKImage.FromBitmap(bmp);
            using var encoded = image.Encode(SKEncodedImageFormat.Png, 100);
            var frame = new ExtensionPreviewFrame("image/png", 2, 2, OwnedBufferLease.CopyFrom(encoded.ToArray()));
            return ValueTask.FromResult(ExtensionResult<ExtensionPreviewFrame>.Success(frame, context.Diagnostics.Snapshot()));
        }

        if (string.Equals(asset.FormatId, "text", StringComparison.OrdinalIgnoreCase))
        {
            string largeText = new string('A', 120_000) + "END_MARKER";
            var frame = new ExtensionPreviewFrame("text/plain", 0, 0, OwnedBufferLease.CopyFrom(Encoding.UTF8.GetBytes(largeText)));
            return ValueTask.FromResult(ExtensionResult<ExtensionPreviewFrame>.Success(frame, context.Diagnostics.Snapshot()));
        }

        if (string.Equals(asset.FormatId, "json", StringComparison.OrdinalIgnoreCase))
        {
            string json = "{\"mode\":\"json\",\"ok\":true}";
            var frame = new ExtensionPreviewFrame("application/json", 0, 0, OwnedBufferLease.CopyFrom(Encoding.UTF8.GetBytes(json)));
            return ValueTask.FromResult(ExtensionResult<ExtensionPreviewFrame>.Success(frame, context.Diagnostics.Snapshot()));
        }

        return ValueTask.FromResult(ExtensionResult<ExtensionPreviewFrame>.Unsupported($"Unsupported mode '{asset.FormatId}'."));
    }

    public void Dispose() { }
}

public sealed class FailingTestPreviewerExtension : IExtensionAssetPreviewer
{
    public const string ExtensionId = "test.plugin.failing-previewer";

    private static readonly IReadOnlyList<ExtensionCapabilityDescriptor> DeclaredCaps = new[]
    {
        new ExtensionCapabilityDescriptor(
            ExtensionCapabilityKind.AssetPreviewer,
            new[] { "unsupported", "fault", "timeout" },
            new[] { ".failfmt" },
            25,
            ExtensionApiVersion.CurrentApiVersion,
            true)
    };

    public string Id => ExtensionId;
    public string Name => "Failing Test Previewer";
    public ExtensionApiVersion Version => new(1, 0, 0);
    public ExtensionApiVersion TargetApiVersion => ExtensionApiVersion.CurrentApiVersion;
    public IReadOnlyList<ExtensionCapabilityDescriptor> Capabilities => DeclaredCaps;

    public ValueTask InitializeAsync(ExtensionOperationContext context) => ValueTask.CompletedTask;

    public bool CanPreview(ExtensionAssetDescriptor asset) =>
        asset != null && asset.FormatId is "unsupported" or "fault" or "timeout";

    public async ValueTask<ExtensionResult<ExtensionPreviewFrame>> RenderPreviewAsync(
        ExtensionAssetDescriptor asset,
        OwnedBufferLease payload,
        ExtensionOperationContext context)
    {
        if (string.Equals(asset.FormatId, "unsupported", StringComparison.OrdinalIgnoreCase))
        {
            return ExtensionResult<ExtensionPreviewFrame>.Unsupported("Plugin explicitly declined asset.");
        }

        if (string.Equals(asset.FormatId, "fault", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("Simulated unhandled plugin previewer crash.");
        }

        if (string.Equals(asset.FormatId, "timeout", StringComparison.OrdinalIgnoreCase))
        {
            await Task.Delay(TimeSpan.FromSeconds(10), context.CancellationToken).ConfigureAwait(false);
        }

        return ExtensionResult<ExtensionPreviewFrame>.Unsupported("Unexpected mode.");
    }

    public void Dispose() { }
}

#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio.Avalonia.ViewModels;
using AssetStudio.Extensions;
using AssetStudio.ExternalMiddleware;
using Xunit;

namespace AssetStudio.Tests;

[Collection("ResourceReaderXorHeuristic")]
public sealed class PluginManagerUiViewModelTests
{
    [Fact]
    public void Discovery_RealPackagedPlugin_PopulatesMetadataCapabilitiesAndRiskReport()
    {
        using var sandbox = new TempSandbox();
        string pluginsRoot = Path.Combine(sandbox.RootPath, "Plugins");
        string configPath = Path.Combine(sandbox.RootPath, "plugins-config.json");

        CreatePluginPackage(
            pluginsRoot,
            "ui-sample",
            CreateSampleManifest(),
            typeof(UiTestSamplePluginExtension).Assembly.Location);

        using var manager = CreateIsolatedManager(configPath, pluginsRoot);
        using var vm = new PluginManagerViewModel(manager);

        PluginItemViewModel item = Assert.Single(vm.FilteredPlugins);
        Assert.Same(item, vm.SelectedPlugin);
        Assert.Equal(UiTestSamplePluginExtension.ExtensionId, item.Id);
        Assert.Equal("UI Sample Test Plugin", item.Name);
        Assert.Equal("1.2.0", item.Version);
        Assert.Equal(PluginOrigin.ExtensionPackage, item.Origin);
        Assert.Equal(PluginRuntimeStatus.AwaitingConsent, item.Status);
        Assert.Equal("AWAITING CONSENT", item.StatusBadge);
        Assert.Equal("In-Process", item.IsolationLabel);
        Assert.Equal(ExtensionRiskLevel.Medium, item.RiskLevel);
        Assert.True(item.RequiresConsent);
        Assert.False(item.IsEnabled);
        Assert.True(item.IsToggleable);
        Assert.Equal("Test Publisher", item.Publisher);
        Assert.Equal("MIT", item.LicenseSpdx);
        Assert.Equal(64, item.Sha256.Length);
        Assert.False(string.IsNullOrWhiteSpace(item.PackageRootDirectory));
        Assert.Contains("Analyzer", item.CapabilitiesSummary, StringComparison.Ordinal);
        Assert.NotEmpty(item.Capabilities);
        Assert.NotEmpty(item.PermissionRisks);
        Assert.NotNull(item.UnderlyingEntry);
        Assert.Equal(PluginRuntimeManager.GetUserPluginsDirectory(), vm.OpenPluginsDirectoryPath);
    }

    [Fact]
    public void ExplicitConsentAndDisableFlow_TransitionsAwaitingConsentToLoadedThenDisabled()
    {
        using var sandbox = new TempSandbox();
        string pluginsRoot = Path.Combine(sandbox.RootPath, "Plugins");
        string configPath = Path.Combine(sandbox.RootPath, "plugins-config.json");

        CreatePluginPackage(
            pluginsRoot,
            "ui-consent",
            CreateSampleManifest(entryAssembly: "UiConsentPlugin.dll"),
            typeof(UiTestSamplePluginExtension).Assembly.Location);

        var middlewareRegistry = ExternalMiddlewareRegistry.CreateEmpty();
        using var manager = CreateIsolatedManager(configPath, pluginsRoot, middlewareRegistry);
        using var vm = new PluginManagerViewModel(manager);

        PluginItemViewModel initial = Assert.Single(vm.FilteredPlugins);
        Assert.Equal(PluginRuntimeStatus.AwaitingConsent, initial.Status);
        Assert.True(vm.HasPendingConsent);
        Assert.NotNull(vm.PendingConsentPlugin);
        Assert.Equal(initial.Id, vm.PendingConsentPlugin!.Id);

        // Cancelling consent clears the pending prompt without loading the plugin.
        Assert.True(vm.CancelTrustInProcessConsentCommand.CanExecute(null));
        vm.CancelTrustInProcessConsentCommand.Execute(null);
        Assert.False(vm.HasPendingConsent);
        Assert.Equal(PluginRuntimeStatus.AwaitingConsent, vm.SelectedPlugin!.Status);
        Assert.Null(middlewareRegistry.GetModule(UiTestMiddlewareModule.TestModuleId));

        // Requesting enable WITHOUT explicit consent re-surfaces consent requirement and does NOT load.
        PluginOperationResult? unconfirmed = vm.EnableSelectedPlugin(confirmedInProcessConsent: false);
        Assert.NotNull(unconfirmed);
        Assert.False(unconfirmed!.Success);
        Assert.Equal(PluginRuntimeStatus.AwaitingConsent, vm.SelectedPlugin!.Status);
        Assert.True(vm.HasPendingConsent);
        Assert.NotNull(vm.PendingConsentPlugin);
        Assert.Null(middlewareRegistry.GetModule(UiTestMiddlewareModule.TestModuleId));

        // Explicitly confirming in-process consent loads the plugin and wires host contributions.
        Assert.True(vm.ConfirmTrustInProcessConsentCommand.CanExecute(null));
        vm.ConfirmTrustInProcessConsentCommand.Execute(null);

        Assert.False(vm.HasPendingConsent);
        Assert.NotNull(vm.SelectedPlugin);
        Assert.Equal(PluginRuntimeStatus.Loaded, vm.SelectedPlugin!.Status);
        Assert.True(vm.SelectedPlugin.IsEnabled);
        Assert.False(vm.SelectedPlugin.RequiresConsent);
        Assert.Contains(UiTestStreamTransformProvider.ProviderId, vm.SelectedPlugin.RegisteredProvidersSummary, StringComparison.Ordinal);
        Assert.Contains(UiTestMiddlewareModule.TestModuleId, vm.SelectedPlugin.RegisteredProvidersSummary, StringComparison.Ordinal);
        Assert.NotNull(middlewareRegistry.GetModule(UiTestMiddlewareModule.TestModuleId));
        Assert.True(vm.HasDecryptionPluginsChanged);

        // Disabling unloads and transitions cleanly to Disabled.
        Assert.True(vm.DisableSelectedPluginCommand.CanExecute(null));
        PluginOperationResult? disabled = vm.DisableSelectedPlugin();
        Assert.NotNull(disabled);
        Assert.True(disabled!.Success);
        Assert.Equal(PluginRuntimeStatus.Disabled, vm.SelectedPlugin!.Status);
        Assert.False(vm.SelectedPlugin.IsEnabled);
        Assert.Null(middlewareRegistry.GetModule(UiTestMiddlewareModule.TestModuleId));
    }

    [Fact]
    public void Filtering_BySearchTextAndStatusFilter_FiltersPluginsAccurately()
    {
        using var sandbox = new TempSandbox();
        string pluginsRoot = Path.Combine(sandbox.RootPath, "Plugins");
        string configPath = Path.Combine(sandbox.RootPath, "plugins-config.json");

        string assemblyLoc = typeof(UiTestSamplePluginExtension).Assembly.Location;
        CreatePluginPackage(pluginsRoot, "01-inproc", CreateSampleManifest(), assemblyLoc);
        CreatePluginPackage(pluginsRoot, "02-oop", CreateOutOfProcessManifest(), assemblyLoc);

        string tamperedDir = CreatePluginPackage(
            pluginsRoot,
            "03-tampered",
            CreateSampleManifest(id: "ui.test.tampered", name: "Tampered Plugin", entryAssembly: "TamperedUi.dll"),
            assemblyLoc);
        File.AppendAllBytes(Path.Combine(tamperedDir, "TamperedUi.dll"), new byte[] { 0x01, 0x02, 0x03 });

        using var manager = CreateIsolatedManager(configPath, pluginsRoot);
        using var vm = new PluginManagerViewModel(manager);

        Assert.Equal(3, vm.FilteredPlugins.Count);

        // Filter by status: Out-of-Process
        vm.SelectedStatusFilter = PluginManagerViewModel.FilterOutOfProcess;
        PluginItemViewModel oopOnly = Assert.Single(vm.FilteredPlugins);
        Assert.Equal("ui.test.oop-worker", oopOnly.Id);
        Assert.Equal("Out-of-Process", oopOnly.IsolationLabel);

        // Filter by status: Verification Failed
        vm.SelectedStatusFilter = PluginManagerViewModel.FilterVerificationFailed;
        PluginItemViewModel failedOnly = Assert.Single(vm.FilteredPlugins);
        Assert.Equal("ui.test.tampered", failedOnly.Id);
        Assert.False(failedOnly.IsToggleable);
        Assert.NotEmpty(failedOnly.VerificationDiagnostics);

        // Filter by status: Awaiting Consent
        vm.SelectedStatusFilter = PluginManagerViewModel.FilterAwaitingConsent;
        PluginItemViewModel awaitingOnly = Assert.Single(vm.FilteredPlugins);
        Assert.Equal(UiTestSamplePluginExtension.ExtensionId, awaitingOnly.Id);

        // Trust & enable it, then verify Loaded filter
        vm.ConfirmTrustInProcessConsent();
        vm.SelectedStatusFilter = PluginManagerViewModel.FilterLoaded;
        PluginItemViewModel loadedOnly = Assert.Single(vm.FilteredPlugins);
        Assert.Equal(UiTestSamplePluginExtension.ExtensionId, loadedOnly.Id);

        // Reset status filter to All and search by text
        vm.SelectedStatusFilter = PluginManagerViewModel.FilterAll;
        Assert.Equal(3, vm.FilteredPlugins.Count);

        vm.SearchText = "Out-of-Process";
        PluginItemViewModel searchMatch = Assert.Single(vm.FilteredPlugins);
        Assert.Equal("ui.test.oop-worker", searchMatch.Id);

        vm.SearchText = "nonexistent-plugin-token";
        Assert.Empty(vm.FilteredPlugins);
        Assert.True(vm.HasNoPlugins);
        Assert.Null(vm.SelectedPlugin);
    }

    [Fact]
    public void DirectoryManagement_AddAndRemovePluginDirectory_RediscoversCleanly()
    {
        using var sandbox = new TempSandbox();
        string extraPluginsDir = Path.Combine(sandbox.RootPath, "ExtraPlugins");
        string configPath = Path.Combine(sandbox.RootPath, "plugins-config.json");

        CreatePluginPackage(
            extraPluginsDir,
            "extra-oop",
            CreateOutOfProcessManifest(),
            typeof(UiTestSamplePluginExtension).Assembly.Location);

        using var manager = new PluginRuntimeManager(
            configurationPath: configPath,
            middlewareRegistry: ExternalMiddlewareRegistry.CreateEmpty(),
            includeDefaultDirectories: false,
            includeLegacyDecryptionDirectories: false);
        using var vm = new PluginManagerViewModel(manager);

        Assert.Empty(vm.FilteredPlugins);
        Assert.Empty(vm.PluginDirectories);

        bool added = vm.AddPluginDirectory(extraPluginsDir);
        Assert.True(added);
        Assert.Single(vm.PluginDirectories);
        Assert.Single(vm.FilteredPlugins);
        Assert.Equal("ui.test.oop-worker", vm.FilteredPlugins[0].Id);
        Assert.True(vm.CanRemoveSelectedPluginDirectory);

        // Adding the same folder again returns false without duplicating.
        Assert.False(vm.AddPluginDirectory(extraPluginsDir));
        Assert.Single(vm.PluginDirectories);

        // Removing the configured folder clears discovery on reload.
        bool removed = vm.RemoveSelectedPluginDirectory();
        Assert.True(removed);
        Assert.Empty(vm.PluginDirectories);
        Assert.Empty(vm.FilteredPlugins);
    }

    [Fact]
    public async Task VerifySelectedPluginAsync_ReportsConformanceAndTamperDiagnosticsWithoutCrashing()
    {
        using var sandbox = new TempSandbox();
        string pluginsRoot = Path.Combine(sandbox.RootPath, "Plugins");
        string configPath = Path.Combine(sandbox.RootPath, "plugins-config.json");

        // Package the built-in MetadataSummaryAnalyzerExtension for full conformance check coverage.
        ExtensionManifest sampleManifest = MetadataSummaryAnalyzerExtension.CreateManifest();
        CreatePluginPackage(
            pluginsRoot,
            "01-reference",
            sampleManifest,
            typeof(MetadataSummaryAnalyzerExtension).Assembly.Location);

        string brokenDir = CreatePluginPackage(
            pluginsRoot,
            "02-broken",
            CreateSampleManifest(id: "ui.test.broken-verify", name: "Broken Verify Plugin", entryAssembly: "BrokenVerify.dll"),
            typeof(UiTestSamplePluginExtension).Assembly.Location);
        File.AppendAllBytes(Path.Combine(brokenDir, "BrokenVerify.dll"), new byte[] { 0xFF, 0xEE });

        using var manager = CreateIsolatedManager(configPath, pluginsRoot);
        using var vm = new PluginManagerViewModel(manager);

        // 1. Select reference extension, grant consent, and run full verification + conformance.
        PluginItemViewModel refItem = vm.FilteredPlugins.Single(p => p.Id == MetadataSummaryAnalyzerExtension.ExtensionId);
        vm.SelectedPlugin = refItem;
        vm.ConfirmTrustInProcessConsent();

        PluginPackageVerificationReport? validReport = await vm.VerifySelectedPluginAsync(CancellationToken.None);
        Assert.NotNull(validReport);
        Assert.True(validReport!.IsValid);
        Assert.NotNull(validReport.ConformanceReport);
        Assert.True(validReport.ConformanceReport!.AllPassed);
        Assert.Equal(6, validReport.ConformanceReport.PassedCount);
        Assert.True(vm.SelectedPlugin!.HasConformanceChecks);
        Assert.Equal(6, vm.SelectedPlugin.ConformanceChecks.Count);
        Assert.Contains("conformance", vm.StatusText, StringComparison.OrdinalIgnoreCase);

        // 2. Select tampered package and verify: reports integrity mismatch cleanly without throwing.
        PluginItemViewModel brokenItem = vm.FilteredPlugins.Single(p => p.Id == "ui.test.broken-verify");
        vm.SelectedPlugin = brokenItem;

        PluginPackageVerificationReport? failedReport = await vm.VerifySelectedPluginAsync(CancellationToken.None);
        Assert.NotNull(failedReport);
        Assert.False(failedReport!.IsValid);
        Assert.Contains(failedReport.Diagnostics, d => d.Code == "EXT_INTEGRITY_MISMATCH");
        Assert.Contains(vm.SelectedPlugin!.VerificationDiagnostics, d => d.Code == "EXT_INTEGRITY_MISMATCH");
        Assert.Contains(vm.HostDiagnostics, d => d.Code == "EXT_INTEGRITY_MISMATCH");
        Assert.False(vm.IsBusy);
    }

    [Fact]
    public async Task FaultedPlugins_AreVisibleWithDiagnosticsWithoutCrashingViewModelOrHealthySiblings()
    {
        using var sandbox = new TempSandbox();
        string pluginsRoot = Path.Combine(sandbox.RootPath, "Plugins");
        string configPath = Path.Combine(sandbox.RootPath, "plugins-config.json");

        string assemblyLoc = typeof(UiTestSamplePluginExtension).Assembly.Location;
        CreatePluginPackage(pluginsRoot, "01-ctor-fault", CreateCtorFaultManifest(), assemblyLoc);
        CreatePluginPackage(pluginsRoot, "02-runtime-fault", CreateRuntimeFaultManifest(), assemblyLoc);
        CreatePluginPackage(pluginsRoot, "03-healthy", CreateSampleManifest(), assemblyLoc);

        using var manager = CreateIsolatedManager(configPath, pluginsRoot);
        using var vm = new PluginManagerViewModel(manager);

        Assert.Equal(3, vm.FilteredPlugins.Count);

        // 1. Trigger constructor fault through ViewModel consent confirmation.
        vm.SelectedPlugin = vm.FilteredPlugins.Single(p => p.Id == UiTestCtorFaultPluginExtension.ExtensionId);
        PluginOperationResult? ctorResult = vm.ConfirmTrustInProcessConsent();
        Assert.NotNull(ctorResult);
        Assert.False(ctorResult!.Success);
        Assert.Equal(PluginRuntimeStatus.Faulted, vm.SelectedPlugin!.Status);
        Assert.True(vm.SelectedPlugin.HasLastFault);
        Assert.Contains("Simulated UI ctor fault", vm.SelectedPlugin.LastFaultSummary, StringComparison.Ordinal);

        // 2. Enable runtime-faulting plugin, invoke analyzer to trigger isolated runtime fault, and refresh ViewModel.
        vm.SelectedPlugin = vm.FilteredPlugins.Single(p => p.Id == UiTestRuntimeFaultPluginExtension.ExtensionId);
        PluginOperationResult? runtimeEnable = vm.ConfirmTrustInProcessConsent();
        Assert.NotNull(runtimeEnable);
        Assert.True(runtimeEnable!.Success);

        using (OwnedBufferLease lease = OwnedBufferLease.CopyFrom(Encoding.UTF8.GetBytes("test")))
        {
            var descriptor = new ExtensionAssetDescriptor("a-1", "test.bin", "TextAsset", "ui-test-fmt", 4);
            ExtensionResult<ExtensionAnalysisReport> faultedAnalysis = await manager.InvokeAnalyzerAsync(
                UiTestRuntimeFaultPluginExtension.ExtensionId,
                descriptor,
                lease);
            Assert.Equal(ExtensionOperationStatus.Faulted, faultedAnalysis.Status);
        }

        vm.RefreshFromManager(UiTestRuntimeFaultPluginExtension.ExtensionId);
        Assert.Equal(PluginRuntimeStatus.Faulted, vm.SelectedPlugin!.Status);
        Assert.Contains("Simulated UI analyzer fault", vm.SelectedPlugin.LastFaultSummary, StringComparison.Ordinal);

        // 3. Filter to Faulted shows both faulted plugins cleanly.
        vm.SelectedStatusFilter = PluginManagerViewModel.FilterFaulted;
        Assert.Equal(2, vm.FilteredPlugins.Count);
        Assert.NotEmpty(vm.HostDiagnostics);

        // 4. Healthy sibling still loads cleanly via ViewModel despite faulted siblings.
        vm.SelectedStatusFilter = PluginManagerViewModel.FilterAll;
        vm.SelectedPlugin = vm.FilteredPlugins.Single(p => p.Id == UiTestSamplePluginExtension.ExtensionId);
        PluginOperationResult? healthyResult = vm.ConfirmTrustInProcessConsent();
        Assert.NotNull(healthyResult);
        Assert.True(healthyResult!.Success);
        Assert.Equal(PluginRuntimeStatus.Loaded, vm.SelectedPlugin!.Status);

        // 5. ReloadPlugins keeps host healthy without throwing.
        vm.ReloadPlugins();
        Assert.Equal(3, vm.FilteredPlugins.Count);
    }

    private static PluginRuntimeManager CreateIsolatedManager(
        string configPath,
        string pluginsRoot,
        ExternalMiddlewareRegistry? middlewareRegistry = null)
    {
        return new PluginRuntimeManager(
            configurationPath: configPath,
            middlewareRegistry: middlewareRegistry ?? ExternalMiddlewareRegistry.CreateEmpty(),
            includeDefaultDirectories: false,
            includeLegacyDecryptionDirectories: false,
            transientPluginDirectories: new[] { pluginsRoot });
    }

    private static string CreatePluginPackage(
        string pluginsRoot,
        string folderName,
        ExtensionManifest manifestTemplate,
        string sourceAssemblyPath)
    {
        string packageDir = Path.Combine(pluginsRoot, folderName);
        Directory.CreateDirectory(packageDir);

        string entryFileName = Path.GetFileName(manifestTemplate.EntryAssembly);
        string destAssemblyPath = Path.Combine(packageDir, entryFileName);
        File.Copy(sourceAssemblyPath, destAssemblyPath, overwrite: true);

        string sha256 = string.IsNullOrWhiteSpace(manifestTemplate.Sha256)
            ? ExtensionPackageVerifier.ComputeFileSha256Hex(destAssemblyPath)
            : manifestTemplate.Sha256;

        var finalized = new ExtensionManifest
        {
            SchemaVersion = manifestTemplate.SchemaVersion,
            Id = manifestTemplate.Id,
            Name = manifestTemplate.Name,
            Version = manifestTemplate.Version,
            MinApiVersion = manifestTemplate.MinApiVersion,
            MaxApiVersion = manifestTemplate.MaxApiVersion,
            EntryAssembly = entryFileName,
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

    private static ExtensionManifest CreateSampleManifest(
        string? id = null,
        string name = "UI Sample Test Plugin",
        string entryAssembly = "UiSamplePlugin.dll")
    {
        return new ExtensionManifest
        {
            SchemaVersion = ExtensionManifest.CurrentSchemaVersion,
            Id = id ?? UiTestSamplePluginExtension.ExtensionId,
            Name = name,
            Version = "1.2.0",
            MinApiVersion = ExtensionApiVersion.CurrentApiVersion.ToString(),
            MaxApiVersion = "1.99.99",
            EntryAssembly = entryAssembly,
            EntryType = typeof(UiTestSamplePluginExtension).FullName!,
            IsolationMode = ExtensionIsolationMode.TrustedInProcess,
            Capabilities = new[]
            {
                new ExtensionManifestCapability
                {
                    CapabilityKind = ExtensionCapabilityKind.Analyzer,
                    FormatIds = new[] { "ui-test-fmt", "generic-asset" },
                    SupportedExtensions = new[] { ".bin", ".txt" },
                    Priority = 15,
                    ApiVersion = ExtensionApiVersion.CurrentApiVersion.ToString(),
                    IsReadOnly = true,
                    Description = "Sample UI test analyzer capability."
                }
            },
            RequiredPermissions = new[] { nameof(ExtensionPermissions.ReadFiles) },
            Publisher = "Test Publisher",
            LicenseSpdx = "MIT"
        };
    }

    private static ExtensionManifest CreateOutOfProcessManifest()
    {
        return new ExtensionManifest
        {
            SchemaVersion = ExtensionManifest.CurrentSchemaVersion,
            Id = "ui.test.oop-worker",
            Name = "Out-of-Process Worker Plugin",
            Version = "1.0.0",
            MinApiVersion = ExtensionApiVersion.CurrentApiVersion.ToString(),
            MaxApiVersion = "1.99.99",
            EntryAssembly = "OopWorker.dll",
            EntryType = "Test.OopWorkerEntry",
            IsolationMode = ExtensionIsolationMode.IsolatedOutOfProcess,
            Capabilities = new[]
            {
                new ExtensionManifestCapability
                {
                    CapabilityKind = ExtensionCapabilityKind.Analyzer,
                    FormatIds = new[] { "oop-fmt" },
                    SupportedExtensions = new[] { ".dat" },
                    Priority = 10,
                    ApiVersion = ExtensionApiVersion.CurrentApiVersion.ToString(),
                    IsReadOnly = true,
                    Description = "Isolated out-of-process worker."
                }
            },
            RequiredPermissions = new[] { nameof(ExtensionPermissions.ReadFiles) },
            Publisher = "Test Publisher",
            LicenseSpdx = "Apache-2.0"
        };
    }

    private static ExtensionManifest CreateCtorFaultManifest()
    {
        return new ExtensionManifest
        {
            SchemaVersion = ExtensionManifest.CurrentSchemaVersion,
            Id = UiTestCtorFaultPluginExtension.ExtensionId,
            Name = "UI Ctor Faulting Plugin",
            Version = "1.0.0",
            MinApiVersion = ExtensionApiVersion.CurrentApiVersion.ToString(),
            MaxApiVersion = "1.99.99",
            EntryAssembly = "UiCtorFault.dll",
            EntryType = typeof(UiTestCtorFaultPluginExtension).FullName!,
            IsolationMode = ExtensionIsolationMode.TrustedInProcess,
            Capabilities = new[]
            {
                new ExtensionManifestCapability
                {
                    CapabilityKind = ExtensionCapabilityKind.Analyzer,
                    FormatIds = new[] { "ui-test-fmt" },
                    SupportedExtensions = new[] { ".bin" },
                    Priority = 5,
                    ApiVersion = ExtensionApiVersion.CurrentApiVersion.ToString(),
                    IsReadOnly = true
                }
            },
            RequiredPermissions = new[] { nameof(ExtensionPermissions.ReadFiles) },
            Publisher = "Test Publisher",
            LicenseSpdx = "MIT"
        };
    }

    private static ExtensionManifest CreateRuntimeFaultManifest()
    {
        return new ExtensionManifest
        {
            SchemaVersion = ExtensionManifest.CurrentSchemaVersion,
            Id = UiTestRuntimeFaultPluginExtension.ExtensionId,
            Name = "UI Runtime Faulting Plugin",
            Version = "1.0.0",
            MinApiVersion = ExtensionApiVersion.CurrentApiVersion.ToString(),
            MaxApiVersion = "1.99.99",
            EntryAssembly = "UiRuntimeFault.dll",
            EntryType = typeof(UiTestRuntimeFaultPluginExtension).FullName!,
            IsolationMode = ExtensionIsolationMode.TrustedInProcess,
            Capabilities = new[]
            {
                new ExtensionManifestCapability
                {
                    CapabilityKind = ExtensionCapabilityKind.Analyzer,
                    FormatIds = new[] { "ui-test-fmt" },
                    SupportedExtensions = new[] { ".bin" },
                    Priority = 5,
                    ApiVersion = ExtensionApiVersion.CurrentApiVersion.ToString(),
                    IsReadOnly = true
                }
            },
            RequiredPermissions = new[] { nameof(ExtensionPermissions.ReadFiles) },
            Publisher = "Test Publisher",
            LicenseSpdx = "MIT"
        };
    }

    private sealed class TempSandbox : IDisposable
    {
        public string RootPath { get; }

        public TempSandbox()
        {
            RootPath = Path.Combine(Path.GetTempPath(), $"AssetStudioPluginUiTests_{Guid.NewGuid():N}");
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
}

public sealed class UiTestStreamTransformProvider : IStreamTransformProvider
{
    public const string ProviderId = "ui.test.stream-provider";

    public string Id => ProviderId;
    public int Priority => 50;

    public Stream? TryTransform(Stream stream, string filePath, ReadOnlySpan<byte> initialHeader)
        => null;
}

public sealed class UiTestMiddlewareModule : IExternalMiddlewareModule
{
    public const string TestModuleId = "ui.test.middleware-module";

    public string ModuleId => TestModuleId;
    public string DisplayName => "UI Test Middleware Module";
    public ExternalModuleLicenseInfo LicenseInfo { get; } = new(
        "UI Test Middleware Module",
        "MIT",
        Redistributable: true,
        RequiresExternalSdk: false,
        Notes: "Headless UI test fixture.");
    public ExternalModuleCapability Capabilities => ExternalModuleCapability.None;
    public IExternalResourceDetector? Detector => null;
    public IExternalContainerReader? ContainerReader => null;
    public IExternalAudioDecoder? AudioDecoder => null;
    public IExternalResourcePreviewer? Previewer => null;
    public IExternalResourceExporter? Exporter => null;
}

public sealed class UiTestSamplePluginExtension : IExtensionAnalyzer, IExtensionPluginContributions
{
    public const string ExtensionId = "ui.test.sample-plugin";

    private static readonly IReadOnlyList<ExtensionCapabilityDescriptor> DeclaredCapabilities = new[]
    {
        new ExtensionCapabilityDescriptor(
            ExtensionCapabilityKind.Analyzer,
            new[] { "ui-test-fmt", "generic-asset" },
            new[] { ".bin", ".txt" },
            15,
            ExtensionApiVersion.CurrentApiVersion,
            true,
            "Sample UI test analyzer capability.")
    };

    public string Id => ExtensionId;
    public string Name => "UI Sample Test Plugin";
    public ExtensionApiVersion Version => new(1, 2, 0);
    public ExtensionApiVersion TargetApiVersion => ExtensionApiVersion.CurrentApiVersion;
    public IReadOnlyList<ExtensionCapabilityDescriptor> Capabilities => DeclaredCapabilities;

    public IReadOnlyList<IStreamTransformProvider> StreamTransformProviders { get; } =
        new IStreamTransformProvider[] { new UiTestStreamTransformProvider() };

    public IReadOnlyList<IExternalMiddlewareModule> MiddlewareModules { get; } =
        new IExternalMiddlewareModule[] { new UiTestMiddlewareModule() };

    public ValueTask InitializeAsync(ExtensionOperationContext context)
    {
        context.ThrowIfCancellationRequested();
        return ValueTask.CompletedTask;
    }

    public bool CanAnalyze(ExtensionAssetDescriptor asset)
        => asset is not null
            && (string.Equals(asset.FormatId, "ui-test-fmt", StringComparison.OrdinalIgnoreCase)
                || string.Equals(asset.FormatId, "generic-asset", StringComparison.OrdinalIgnoreCase));

    public ValueTask<ExtensionResult<ExtensionAnalysisReport>> AnalyzeAsync(
        ExtensionAssetDescriptor asset,
        OwnedBufferLease payload,
        ExtensionOperationContext context)
    {
        if (context.CancellationToken.IsCancellationRequested)
        {
            return ValueTask.FromResult(ExtensionResult<ExtensionAnalysisReport>.Cancelled());
        }

        if (!CanAnalyze(asset))
        {
            return ValueTask.FromResult(ExtensionResult<ExtensionAnalysisReport>.Unsupported($"Unsupported format '{asset.FormatId}'."));
        }

        var finding = new ExtensionAnalysisFinding(
            "UI_TEST_SIZE",
            ExtensionDiagnosticSeverity.Info,
            $"Inspected {payload.Length} byte(s) for '{asset.Name}'.");
        var report = new ExtensionAnalysisReport(asset.AssetId, $"Analyzed {asset.Name}", new[] { finding });
        return ValueTask.FromResult(ExtensionResult<ExtensionAnalysisReport>.Success(report));
    }

    public void Dispose()
    {
    }
}

public sealed class UiTestCtorFaultPluginExtension : IAssetStudioExtension
{
    public const string ExtensionId = "ui.test.ctor-fault";

    public UiTestCtorFaultPluginExtension()
    {
        throw new InvalidOperationException("Simulated UI ctor fault.");
    }

    public string Id => ExtensionId;
    public string Name => "UI Ctor Faulting Plugin";
    public ExtensionApiVersion Version => new(1, 0, 0);
    public ExtensionApiVersion TargetApiVersion => ExtensionApiVersion.CurrentApiVersion;
    public IReadOnlyList<ExtensionCapabilityDescriptor> Capabilities => Array.Empty<ExtensionCapabilityDescriptor>();

    public ValueTask InitializeAsync(ExtensionOperationContext context) => ValueTask.CompletedTask;
    public void Dispose() { }
}

public sealed class UiTestRuntimeFaultPluginExtension : IExtensionAnalyzer
{
    public const string ExtensionId = "ui.test.runtime-fault";

    private static readonly IReadOnlyList<ExtensionCapabilityDescriptor> DeclaredCapabilities = new[]
    {
        new ExtensionCapabilityDescriptor(
            ExtensionCapabilityKind.Analyzer,
            new[] { "ui-test-fmt" },
            new[] { ".bin" },
            5,
            ExtensionApiVersion.CurrentApiVersion,
            true)
    };

    public string Id => ExtensionId;
    public string Name => "UI Runtime Faulting Plugin";
    public ExtensionApiVersion Version => new(1, 0, 0);
    public ExtensionApiVersion TargetApiVersion => ExtensionApiVersion.CurrentApiVersion;
    public IReadOnlyList<ExtensionCapabilityDescriptor> Capabilities => DeclaredCapabilities;

    public ValueTask InitializeAsync(ExtensionOperationContext context) => ValueTask.CompletedTask;
    public bool CanAnalyze(ExtensionAssetDescriptor asset) => true;

    public ValueTask<ExtensionResult<ExtensionAnalysisReport>> AnalyzeAsync(
        ExtensionAssetDescriptor asset,
        OwnedBufferLease payload,
        ExtensionOperationContext context)
    {
        throw new InvalidOperationException("Simulated UI analyzer fault.");
    }

    public void Dispose() { }
}

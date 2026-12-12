#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio.Adapters;
using AssetStudio.CLI;
using AssetStudio.Extensions;
using AssetStudio.ExternalMiddleware;
using Xunit;

namespace AssetStudio.Tests;

[Collection("ResourceReaderXorHeuristic")]
public sealed class PluginRuntimeAndCliTests
{
    [Fact]
    public void ManifestAndSha256Verification_CatchesTamperedBinaryAndUnsafePathBeforeLoading()
    {
        using var sandbox = new TempSandbox();
        string pluginsRoot = Path.Combine(sandbox.RootPath, "Plugins");
        string configPath = Path.Combine(sandbox.RootPath, "plugins-config.json");

        ExtensionManifest manifest = CreateCompositeManifest(entryAssembly: "TamperTarget.dll");
        string packageDir = CreatePluginPackage(pluginsRoot, "tamper-target", manifest, typeof(CompositeTestPluginExtension).Assembly.Location);

        // Tamper with the compiled plugin DLL AFTER computing the manifest SHA-256.
        string dllPath = Path.Combine(packageDir, "TamperTarget.dll");
        using (var fs = new FileStream(dllPath, FileMode.Append, FileAccess.Write, FileShare.None))
        {
            fs.Write(new byte[] { 0xDE, 0xAD, 0xBE, 0xEF });
        }

        // Direct loader check: rejected BEFORE loading even if consent matched the original hash.
        ExtensionManifest onDiskManifest = ExtensionManifest.FromJson(File.ReadAllText(Path.Combine(packageDir, ExtensionRegistry.ManifestFileName)));
        var fakeConsent = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            [onDiskManifest.Id] = onDiskManifest.Sha256
        };

        bool loaded = PluginAssemblyLoader.TryLoadExtensionPackage(
            onDiskManifest,
            packageDir,
            fakeConsent,
            out PluginLoadResult loadResult,
            requireIntegrityCheck: true);

        Assert.False(loaded);
        Assert.Equal(PluginRuntimeStatus.VerificationFailed, loadResult.Status);
        Assert.Null(loadResult.Handle);
        Assert.Contains(loadResult.Diagnostics, d => d.Code == "EXT_INTEGRITY_MISMATCH");

        // Runtime manager check: surfaced as VerificationFailed and never loaded.
        using var manager = new PluginRuntimeManager(
            configurationPath: configPath,
            middlewareRegistry: ExternalMiddlewareRegistry.CreateEmpty(),
            includeDefaultDirectories: false,
            includeLegacyDecryptionDirectories: false,
            transientPluginDirectories: new[] { pluginsRoot });

        IReadOnlyList<PluginRuntimeEntry> entries = manager.DiscoverAndLoadAll(requireIntegrityCheck: true);
        PluginRuntimeEntry entry = Assert.Single(entries);
        Assert.Equal(CompositeTestPluginExtension.ExtensionId, entry.PluginId);
        Assert.Equal(PluginRuntimeStatus.VerificationFailed, entry.Status);
        Assert.False(entry.IsEnabled);
        Assert.NotNull(entry.VerificationResult);
        Assert.False(entry.VerificationResult!.IsIntegrityValid);

        // Path traversal in EntryAssembly is also rejected before loading.
        ExtensionManifest unsafeManifest = CreateCompositeManifest(id: "test.plugin.unsafe", entryAssembly: "../escape.dll");
        bool unsafeLoaded = PluginAssemblyLoader.TryLoadExtensionPackage(
            unsafeManifest,
            packageDir,
            trustedInProcessConsents: null,
            out PluginLoadResult unsafeResult,
            requireIntegrityCheck: false);

        Assert.False(unsafeLoaded);
        Assert.Equal(PluginRuntimeStatus.VerificationFailed, unsafeResult.Status);
        Assert.Contains(unsafeResult.Diagnostics, d => d.Code == "EXT_MANIFEST_ENTRY_ASSEMBLY");
    }

    [Fact]
    public void TrustedInProcess_AwaitsConsent_AndModifyingDllInvalidatesPriorSha256Consent()
    {
        using var sandbox = new TempSandbox();
        string pluginsRoot = Path.Combine(sandbox.RootPath, "Plugins");
        string configPath = Path.Combine(sandbox.RootPath, "plugins-config.json");

        ExtensionManifest manifest = CreateCompositeManifest(entryAssembly: "ConsentPlugin.dll");
        string packageDir = CreatePluginPackage(pluginsRoot, "consent-plugin", manifest, typeof(CompositeTestPluginExtension).Assembly.Location);
        string dllPath = Path.Combine(packageDir, "ConsentPlugin.dll");
        string originalSha = ExtensionPackageVerifier.ComputeFileSha256Hex(dllPath);

        using var middlewareRegistry = new DisposableMiddlewareScope();
        using var manager = new PluginRuntimeManager(
            configurationPath: configPath,
            middlewareRegistry: middlewareRegistry.Registry,
            includeDefaultDirectories: false,
            includeLegacyDecryptionDirectories: false);
        manager.AddPluginDirectory(pluginsRoot);

        // Step 1: Initial discovery leaves TrustedInProcess plugin in AwaitingConsent without loading it.
        IReadOnlyList<PluginRuntimeEntry> initial = manager.DiscoverAndLoadAll(requireIntegrityCheck: true);
        PluginRuntimeEntry pending = Assert.Single(initial);
        Assert.Equal(PluginRuntimeStatus.AwaitingConsent, pending.Status);
        Assert.False(pending.IsEnabled);
        Assert.False(pending.HasInProcessConsent);
        Assert.NotNull(pending.RiskReport);
        Assert.Equal(ExtensionIsolationMode.TrustedInProcess, pending.RiskReport!.IsolationMode);
        Assert.NotEmpty(pending.RiskReport.Items);
        Assert.Null(middlewareRegistry.Registry.GetModule(TestPluginMiddlewareModule.TestModuleId));

        // Step 2: Enabling without explicit consent stays AwaitingConsent.
        PluginOperationResult denied = manager.EnablePlugin(CompositeTestPluginExtension.ExtensionId, grantInProcessConsent: false);
        Assert.False(denied.Success);
        Assert.Equal(PluginRuntimeStatus.AwaitingConsent, denied.Status);

        // Step 3: Enabling WITH explicit consent loads and persists (id -> originalSha).
        PluginOperationResult granted = manager.EnablePlugin(CompositeTestPluginExtension.ExtensionId, grantInProcessConsent: true);
        Assert.True(granted.Success);
        Assert.Equal(PluginRuntimeStatus.Loaded, granted.Status);
        Assert.NotNull(granted.Entry);
        Assert.True(granted.Entry!.HasInProcessConsent);
        Assert.Equal(originalSha, granted.Entry.EffectiveSha256);

        PluginHostConfiguration savedConfig = manager.GetConfigurationSnapshot();
        Assert.Equal(originalSha, savedConfig.TrustedInProcessConsents[CompositeTestPluginExtension.ExtensionId]);

        // Step 4: Modify the DLL on disk AND update extension.json with the new SHA-256 (simulating a binary swap).
        // Even though manifest integrity passes, the stored consent for originalSha MUST be invalidated!
        using (var fs = new FileStream(dllPath, FileMode.Append, FileAccess.Write, FileShare.None))
        {
            fs.Write(new byte[16]);
        }

        string modifiedSha = ExtensionPackageVerifier.ComputeFileSha256Hex(dllPath);
        Assert.NotEqual(originalSha, modifiedSha);

        ExtensionManifest updatedManifest = CreateCompositeManifest(entryAssembly: "ConsentPlugin.dll", sha256: modifiedSha);
        File.WriteAllText(Path.Combine(packageDir, ExtensionRegistry.ManifestFileName), updatedManifest.ToJson(), new UTF8Encoding(false));

        IReadOnlyList<PluginRuntimeEntry> afterModify = manager.ReloadAll(requireIntegrityCheck: true);
        PluginRuntimeEntry recheck = Assert.Single(afterModify);
        Assert.Equal(PluginRuntimeStatus.AwaitingConsent, recheck.Status);
        Assert.False(recheck.HasInProcessConsent);
        Assert.Equal(modifiedSha, recheck.EffectiveSha256);
        Assert.NotNull(recheck.VerificationResult);
        Assert.True(recheck.VerificationResult!.IsValid);
        Assert.Null(middlewareRegistry.Registry.GetModule(TestPluginMiddlewareModule.TestModuleId));

        // Step 5: Re-granting consent approves the new SHA-256 and loads cleanly.
        PluginOperationResult regranted = manager.EnablePlugin(CompositeTestPluginExtension.ExtensionId, grantInProcessConsent: true);
        Assert.True(regranted.Success);
        Assert.Equal(PluginRuntimeStatus.Loaded, regranted.Status);
        Assert.Equal(modifiedSha, manager.GetConfigurationSnapshot().TrustedInProcessConsents[CompositeTestPluginExtension.ExtensionId]);
    }

    [Fact]
    public void EnableAndDisable_BridgesDecryptionVariantAndMiddlewareRegistries_AndUnloadsCollectibleAlc()
    {
        using var sandbox = new TempSandbox();
        string pluginsRoot = Path.Combine(sandbox.RootPath, "Plugins");
        string configPath = Path.Combine(sandbox.RootPath, "plugins-config.json");

        ExtensionManifest manifest = CreateCompositeManifest(entryAssembly: "BridgePlugin.dll");
        CreatePluginPackage(pluginsRoot, "bridge-plugin", manifest, typeof(CompositeTestPluginExtension).Assembly.Location);

        var middlewareRegistry = ExternalMiddlewareRegistry.CreateEmpty();
        using var manager = new PluginRuntimeManager(
            configurationPath: configPath,
            middlewareRegistry: middlewareRegistry,
            includeDefaultDirectories: false,
            includeLegacyDecryptionDirectories: false);
        manager.AddPluginDirectory(pluginsRoot);
        manager.DiscoverAndLoadAll(requireIntegrityCheck: true);

        byte[] plaintext = Encoding.ASCII.GetBytes("UnityFS_TEST_PAYLOAD_0123456789_PAYLOAD_DATA");
        byte[] encryptedPayload = TestXorStreamTransformProvider.EncryptWithMagic(plaintext);

        // Before enabling, provider is not registered and stream is untouched.
        using (var probeMs = new MemoryStream(encryptedPayload, writable: false))
        {
            Stream? unchanged = DecryptionHelper.CheckAndDecryptStream(probeMs, "sample.bundle", out string? appliedBefore, out _);
            Assert.Null(appliedBefore);
            Assert.Same(probeMs, unchanged);
        }

        // Enable with explicit consent: bridges DecryptionHelper, VariantAdapters, and ExternalMiddlewareRegistry.
        PluginOperationResult enabled = manager.EnablePlugin(CompositeTestPluginExtension.ExtensionId, grantInProcessConsent: true);
        Assert.True(enabled.Success);
        Assert.Equal(PluginRuntimeStatus.Loaded, enabled.Status);
        Assert.NotNull(enabled.Entry);
        Assert.Contains(TestXorStreamTransformProvider.ProviderId, enabled.Entry!.RegisteredProviderIds);
        Assert.Contains(TestPluginVariantAdapter.AdapterId, enabled.Entry.RegisteredVariantAdapterIds);
        Assert.Contains(TestPluginMiddlewareModule.TestModuleId, enabled.Entry.RegisteredMiddlewareModuleIds);

        WeakReference? alcRef = manager.GetLoadContextWeakReference(CompositeTestPluginExtension.ExtensionId);
        Assert.NotNull(alcRef);
        Assert.True(alcRef!.IsAlive);

        // Verify DecryptionHelper actually transforms our synthetic stream using the plugin's IStreamTransformProvider.
        using (var encStream = new MemoryStream(encryptedPayload, writable: false))
        {
            Stream? decrypted = DecryptionHelper.CheckAndDecryptStream(encStream, "sample.bundle", out string? appliedProviderId, out _);
            Assert.Equal(TestXorStreamTransformProvider.ProviderId, appliedProviderId);
            Assert.NotNull(decrypted);
            Assert.NotSame(encStream, decrypted);
            using (decrypted!)
            {
                using var copy = new MemoryStream();
                decrypted.CopyTo(copy);
                Assert.Equal(plaintext, copy.ToArray());
            }
        }

        // Verify IGameVariantAdapter is registered in DecryptionHelper.VariantAdapters.
        Assert.True(DecryptionHelper.VariantAdapters.TryGetById(TestPluginVariantAdapter.AdapterId, out IGameVariantAdapter? registeredAdapter));
        Assert.NotNull(registeredAdapter);

        // Verify IExternalMiddlewareModule is registered in ExternalMiddlewareRegistry and detects .tplug files.
        Assert.NotNull(middlewareRegistry.GetModule(TestPluginMiddlewareModule.TestModuleId));
        var probeInput = new ExternalDiscoveryInput
        {
            FilePath = "sample.tplug",
            Extension = ".tplug",
            FileSizeBytes = 16,
            HeaderSignatureBytes = Encoding.ASCII.GetBytes("TPLG0001")
        };
        ExternalDetectionResult? detection = middlewareRegistry.Detect(probeInput, out _);
        Assert.NotNull(detection);
        Assert.True(detection!.IsMatch);
        Assert.Equal(TestPluginMiddlewareModule.TestModuleId, detection.ModuleId);

        // Disable plugin: unregisters all contributions and unloads the collectible ALC.
        PluginOperationResult disabled = manager.DisablePlugin(CompositeTestPluginExtension.ExtensionId);
        Assert.True(disabled.Success);
        Assert.Equal(PluginRuntimeStatus.Disabled, disabled.Status);
        Assert.Empty(disabled.Entry!.RegisteredProviderIds);
        Assert.Empty(disabled.Entry.RegisteredVariantAdapterIds);
        Assert.Empty(disabled.Entry.RegisteredMiddlewareModuleIds);
        Assert.Null(manager.GetLoadContextWeakReference(CompositeTestPluginExtension.ExtensionId));

        // Verify DecryptionHelper no longer transforms the stream and adapters/modules are gone.
        using (var postDisableMs = new MemoryStream(encryptedPayload, writable: false))
        {
            Stream? postStream = DecryptionHelper.CheckAndDecryptStream(postDisableMs, "sample.bundle", out string? appliedAfter, out _);
            Assert.Null(appliedAfter);
            Assert.Same(postDisableMs, postStream);
        }

        Assert.False(DecryptionHelper.VariantAdapters.TryGetById(TestPluginVariantAdapter.AdapterId, out _));
        Assert.Null(middlewareRegistry.GetModule(TestPluginMiddlewareModule.TestModuleId));

        // Verify disabled state persisted to disk across a fresh manager instance.
        using (var secondManager = new PluginRuntimeManager(
                   configurationPath: configPath,
                   middlewareRegistry: ExternalMiddlewareRegistry.CreateEmpty(),
                   includeDefaultDirectories: false,
                   includeLegacyDecryptionDirectories: false))
        {
            IReadOnlyList<PluginRuntimeEntry> reloaded = secondManager.DiscoverAndLoadAll(requireIntegrityCheck: true);
            PluginRuntimeEntry persistedDisabled = Assert.Single(reloaded);
            Assert.Equal(PluginRuntimeStatus.Disabled, persistedDisabled.Status);
        }

        // Verify disable -> re-enable on the SAME manager cleanly reloads without duplicate-ID errors.
        PluginOperationResult reenabled = manager.EnablePlugin(CompositeTestPluginExtension.ExtensionId, grantInProcessConsent: false);
        Assert.True(reenabled.Success);
        Assert.Equal(PluginRuntimeStatus.Loaded, reenabled.Status);
        Assert.NotNull(middlewareRegistry.GetModule(TestPluginMiddlewareModule.TestModuleId));
    }

    [Fact]
    public async Task FaultingPlugins_RecordLastFault_WithoutCrashingHostOrAffectingSiblingPlugins()
    {
        using var sandbox = new TempSandbox();
        string pluginsRoot = Path.Combine(sandbox.RootPath, "Plugins");
        string configPath = Path.Combine(sandbox.RootPath, "plugins-config.json");
        string exportRoot = Path.Combine(sandbox.RootPath, "ExportOut");
        Directory.CreateDirectory(exportRoot);

        string testAssemblyPath = typeof(CompositeTestPluginExtension).Assembly.Location;
        CreatePluginPackage(pluginsRoot, "01-ctor-fault", CreateCtorFaultManifest(), testAssemblyPath);
        CreatePluginPackage(pluginsRoot, "02-runtime-fault", CreateRuntimeFaultManifest(), testAssemblyPath);
        CreatePluginPackage(pluginsRoot, "03-healthy", CreateCompositeManifest(entryAssembly: "HealthyPlugin.dll"), testAssemblyPath);

        using var manager = new PluginRuntimeManager(
            configurationPath: configPath,
            middlewareRegistry: ExternalMiddlewareRegistry.CreateEmpty(),
            includeDefaultDirectories: false,
            includeLegacyDecryptionDirectories: false,
            transientPluginDirectories: new[] { pluginsRoot });

        IReadOnlyList<PluginRuntimeEntry> discovered = manager.DiscoverAndLoadAll(requireIntegrityCheck: true);
        Assert.Equal(3, discovered.Count);

        // 1. Constructor-faulting plugin fails cleanly with LastFault recorded.
        PluginOperationResult ctorRes = manager.EnablePlugin(ConstructorFaultingTestPluginExtension.ExtensionId, grantInProcessConsent: true);
        Assert.False(ctorRes.Success);
        Assert.Equal(PluginRuntimeStatus.Faulted, ctorRes.Status);
        Assert.NotNull(ctorRes.Entry?.LastFault);
        Assert.Contains("Simulated constructor fault", ctorRes.Entry!.LastFault!.Message, StringComparison.Ordinal);

        // 2. Runtime-faulting plugin and healthy sibling both load cleanly.
        PluginOperationResult runtimeFaultEnable = manager.EnablePlugin(FaultingTestPluginExtension.ExtensionId, grantInProcessConsent: true);
        Assert.True(runtimeFaultEnable.Success);

        PluginOperationResult healthyEnable = manager.EnablePlugin(CompositeTestPluginExtension.ExtensionId, grantInProcessConsent: true);
        Assert.True(healthyEnable.Success);

        // 3. Invoking analyzer on faulting plugin returns Faulted and records LastFault.
        byte[] sampleBytes = Encoding.UTF8.GetBytes("sample-asset-bytes");
        using OwnedBufferLease payloadLease = OwnedBufferLease.CopyFrom(sampleBytes);
        var asset = new ExtensionAssetDescriptor("asset-1", "sample.bin", "File", "test-fmt", sampleBytes.Length);

        ExtensionResult<ExtensionAnalysisReport> faultAnalysis = await manager.InvokeAnalyzerAsync(
            FaultingTestPluginExtension.ExtensionId,
            asset,
            payloadLease);
        Assert.Equal(ExtensionOperationStatus.Faulted, faultAnalysis.Status);
        Assert.True(manager.TryGetEntry(FaultingTestPluginExtension.ExtensionId, out PluginRuntimeEntry? faultedEntry));
        Assert.Equal(PluginRuntimeStatus.Faulted, faultedEntry!.Status);
        Assert.NotNull(faultedEntry.LastFault);
        Assert.Contains("Simulated analyzer fault", faultedEntry.LastFault!.Message, StringComparison.Ordinal);

        // 4. Invoking faulting exporter does NOT corrupt or overwrite an existing destination file.
        string sentinelPath = Path.Combine(exportRoot, "existing.json");
        File.WriteAllText(sentinelPath, "ORIGINAL_SENTINEL", Encoding.UTF8);

        var badExportReq = new ExtensionExportRequest(asset, "test-export", payloadLease, "existing");
        ExtensionResult<PluginExportWriteResult> faultExport = await manager.InvokeExporterAsync(
            FaultingTestPluginExtension.ExtensionId,
            badExportReq,
            exportRoot,
            relativeDestinationPath: "existing.json");
        Assert.Equal(ExtensionOperationStatus.Faulted, faultExport.Status);
        Assert.Equal("ORIGINAL_SENTINEL", File.ReadAllText(sentinelPath, Encoding.UTF8));

        // 5. Healthy sibling plugin remains completely unaffected and executes all capabilities cleanly.
        ExtensionResult<ExtensionDecodedAsset> decoded = await manager.InvokeDecoderAsync(
            CompositeTestPluginExtension.ExtensionId,
            asset,
            payloadLease);
        Assert.True(decoded.IsSuccess);
        using (decoded.Value)
        {
            Assert.NotNull(decoded.Value);
            Assert.Equal("decoded:sample-asset-bytes", Encoding.UTF8.GetString(decoded.Value!.DecodedPayload.Span));
        }

        ExtensionResult<ExtensionAnalysisReport> healthyAnalysis = await manager.InvokeAnalyzerAsync(
            CompositeTestPluginExtension.ExtensionId,
            asset,
            payloadLease);
        Assert.True(healthyAnalysis.IsSuccess);
        Assert.NotNull(healthyAnalysis.Value);
        Assert.Single(healthyAnalysis.Value!.Findings);

        ExtensionResult<ExtensionPreviewFrame> preview = await manager.InvokePreviewerAsync(
            CompositeTestPluginExtension.ExtensionId,
            asset,
            payloadLease);
        Assert.True(preview.IsSuccess);
        using (preview.Value)
        {
            Assert.Equal("image/rgba8", preview.Value!.MediaType);
            Assert.Equal(2, preview.Value.Width);
            Assert.Equal(2, preview.Value.Height);
        }

        var goodExportReq = new ExtensionExportRequest(asset, "test-export", payloadLease, "healthy-out");
        ExtensionResult<PluginExportWriteResult> goodExport = await manager.InvokeExporterAsync(
            CompositeTestPluginExtension.ExtensionId,
            goodExportReq,
            exportRoot);
        Assert.True(goodExport.IsSuccess);
        Assert.NotNull(goodExport.Value);
        Assert.True(File.Exists(goodExport.Value!.OutputPath));
        Assert.Contains("sample.bin", File.ReadAllText(goodExport.Value.OutputPath, Encoding.UTF8), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ReferenceSampleExtension_PackagedFromUtilityAssembly_VerifiesConformanceAndRuns()
    {
        using var sandbox = new TempSandbox();
        string pluginsRoot = Path.Combine(sandbox.RootPath, "Plugins");
        string configPath = Path.Combine(sandbox.RootPath, "plugins-config.json");

        ExtensionManifest sampleManifest = MetadataSummaryAnalyzerExtension.CreateManifest();
        string packageDir = CreatePluginPackage(
            pluginsRoot,
            "sample-analyzer",
            sampleManifest,
            typeof(MetadataSummaryAnalyzerExtension).Assembly.Location);

        using var manager = new PluginRuntimeManager(
            configurationPath: configPath,
            middlewareRegistry: ExternalMiddlewareRegistry.CreateEmpty(),
            includeDefaultDirectories: false,
            includeLegacyDecryptionDirectories: false,
            transientPluginDirectories: new[] { pluginsRoot });

        PluginPackageVerificationReport report = await manager.VerifyPackageAsync(
            packageDir,
            requireIntegrityCheck: true,
            runConformanceCheck: true);
        Assert.True(report.IsValid);
        Assert.NotNull(report.ConformanceReport);
        Assert.True(report.ConformanceReport!.AllPassed);
        Assert.Equal(6, report.ConformanceReport.PassedCount);

        manager.DiscoverAndLoadAll(requireIntegrityCheck: true);
        PluginOperationResult enabled = manager.EnablePlugin(MetadataSummaryAnalyzerExtension.ExtensionId, grantInProcessConsent: true);
        Assert.True(enabled.Success);

        using OwnedBufferLease lease = OwnedBufferLease.CopyFrom(Encoding.UTF8.GetBytes("hello-sample"));
        var asset = new ExtensionAssetDescriptor("id-1", "hello.txt", "TextAsset", MetadataSummaryAnalyzerExtension.FormatIdGeneric, 12);
        ExtensionResult<ExtensionAnalysisReport> res = await manager.InvokeAnalyzerAsync(
            MetadataSummaryAnalyzerExtension.ExtensionId,
            asset,
            lease);
        Assert.True(res.IsSuccess);
        Assert.NotNull(res.Value);
        Assert.Contains(res.Value!.Findings, f => f.RuleId == "SAMPLE_PAYLOAD_DIGEST");
    }

    [Fact]
    public void CliPluginCommands_ListInspectVerifyEnableDisableRun_SupportTextAndJson()
    {
        using var sandbox = new TempSandbox();
        string pluginsRoot = Path.Combine(sandbox.RootPath, "Plugins");
        string configPath = Path.Combine(sandbox.RootPath, "plugins-config.json");
        string inputFile = Path.Combine(sandbox.RootPath, "input.dat");
        string outputDir = Path.Combine(sandbox.RootPath, "cli-out");
        File.WriteAllText(inputFile, "cli-test-payload", new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

        string packageDir = CreatePluginPackage(
            pluginsRoot,
            "cli-composite",
            CreateCompositeManifest(entryAssembly: "CliPlugin.dll"),
            typeof(CompositeTestPluginExtension).Assembly.Location);

        // Help & non-matching command checks
        var helpOut = new StringWriter();
        Assert.True(CliPluginCommands.TryPrintCommandHelp("plugins", helpOut));
        Assert.Contains("plugins list", helpOut.ToString(), StringComparison.Ordinal);
        Assert.Contains("plugins run", helpOut.ToString(), StringComparison.Ordinal);
        Assert.False(CliPluginCommands.TryPrintCommandHelp("scan", new StringWriter()));
        Assert.False(CliPluginCommands.TryDispatch("scan", Array.Empty<string>(), new StringWriter(), new StringWriter(), CancellationToken.None, out _));

        // 1. plugins list (text + json)
        (int code, string stdout, string stderr) = RunCli("list", "--dir", pluginsRoot, "--config", configPath, "--format", "text");
        Assert.Equal(CliRunner.ExitSuccess, code);
        Assert.Contains(CompositeTestPluginExtension.ExtensionId, stdout, StringComparison.Ordinal);
        Assert.Contains("AwaitingConsent", stdout, StringComparison.Ordinal);

        (code, stdout, stderr) = RunCli("list", "--dir", pluginsRoot, "--config", configPath, "--format", "json");
        Assert.Equal(CliRunner.ExitSuccess, code);
        using (JsonDocument doc = JsonDocument.Parse(stdout))
        {
            Assert.Equal(1, doc.RootElement.GetProperty("count").GetInt32());
            Assert.Equal("AwaitingConsent", doc.RootElement.GetProperty("plugins")[0].GetProperty("status").GetString());
        }

        // 2. plugins inspect (by ID and by directory, text + json)
        (code, stdout, stderr) = RunCli("inspect", CompositeTestPluginExtension.ExtensionId, "--dir", pluginsRoot, "--config", configPath, "--format", "text");
        Assert.Equal(CliRunner.ExitSuccess, code);
        Assert.Contains("Composite Test Plugin", stdout, StringComparison.Ordinal);
        Assert.Contains("Risk Level:", stdout, StringComparison.Ordinal);

        (code, stdout, stderr) = RunCli("inspect", packageDir, "--config", configPath, "--format", "json");
        Assert.Equal(CliRunner.ExitSuccess, code);
        using (JsonDocument doc = JsonDocument.Parse(stdout))
        {
            Assert.Equal(CompositeTestPluginExtension.ExtensionId, doc.RootElement.GetProperty("pluginId").GetString());
            Assert.Equal("TrustedInProcess", doc.RootElement.GetProperty("riskReport").GetProperty("isolationMode").GetString());
        }

        // 3. plugins verify (valid text + json, and tampered json)
        (code, stdout, stderr) = RunCli("verify", packageDir, "--format", "text");
        Assert.Equal(CliRunner.ExitSuccess, code);
        Assert.Contains("Valid: True", stdout, StringComparison.Ordinal);

        (code, stdout, stderr) = RunCli("verify", packageDir, "--format", "json");
        Assert.Equal(CliRunner.ExitSuccess, code);
        using (JsonDocument doc = JsonDocument.Parse(stdout))
        {
            Assert.True(doc.RootElement.GetProperty("isValid").GetBoolean());
            Assert.True(doc.RootElement.GetProperty("isIntegrityValid").GetBoolean());
        }

        string tamperedDir = CreatePluginPackage(
            Path.Combine(sandbox.RootPath, "TamperedOnly"),
            "bad",
            CreateCompositeManifest(id: "test.plugin.tampered", entryAssembly: "Bad.dll"),
            typeof(CompositeTestPluginExtension).Assembly.Location);
        File.AppendAllText(Path.Combine(tamperedDir, "Bad.dll"), "TAMPER");

        (code, stdout, stderr) = RunCli("verify", tamperedDir, "--format", "json");
        Assert.Equal(CliRunner.ExitRuntimeError, code);
        using (JsonDocument doc = JsonDocument.Parse(stdout))
        {
            Assert.False(doc.RootElement.GetProperty("isValid").GetBoolean());
            Assert.False(doc.RootElement.GetProperty("isIntegrityValid").GetBoolean());
        }

        // 4. plugins enable: without --trust-in-process fails with AwaitingConsent; with --trust-in-process succeeds!
        (code, stdout, stderr) = RunCli("enable", CompositeTestPluginExtension.ExtensionId, "--dir", pluginsRoot, "--config", configPath, "--format", "json");
        Assert.Equal(CliRunner.ExitRuntimeError, code);
        using (JsonDocument doc = JsonDocument.Parse(stdout))
        {
            Assert.False(doc.RootElement.GetProperty("success").GetBoolean());
            Assert.Equal("AwaitingConsent", doc.RootElement.GetProperty("status").GetString());
        }

        (code, stdout, stderr) = RunCli("enable", CompositeTestPluginExtension.ExtensionId, "--dir", pluginsRoot, "--config", configPath, "--trust-in-process", "--format", "text");
        Assert.Equal(CliRunner.ExitSuccess, code);
        Assert.Contains("Loaded", stdout, StringComparison.Ordinal);

        (code, stdout, stderr) = RunCli("enable", CompositeTestPluginExtension.ExtensionId, "--dir", pluginsRoot, "--config", configPath, "--trust-in-process", "--format", "json");
        Assert.Equal(CliRunner.ExitSuccess, code);
        using (JsonDocument doc = JsonDocument.Parse(stdout))
        {
            Assert.True(doc.RootElement.GetProperty("success").GetBoolean());
            Assert.Equal("Loaded", doc.RootElement.GetProperty("status").GetString());
        }

        // 5. plugins run: decoder (text + json), analyzer (text + json), previewer (json), transactional exporter (text + json)
        (code, stdout, stderr) = RunCli("run", CompositeTestPluginExtension.ExtensionId,
            "--capability", "decoder", "--input", inputFile, "--format-id", "test-fmt",
            "-o", outputDir, "--dir", pluginsRoot, "--config", configPath, "--format", "text");
        Assert.Equal(CliRunner.ExitSuccess, code);
        Assert.Contains("Decoded Format: test-decoded", stdout, StringComparison.Ordinal);
        string decodedFile = Path.Combine(outputDir, "input.decoded.bin");
        Assert.True(File.Exists(decodedFile));
        Assert.Equal("decoded:cli-test-payload", File.ReadAllText(decodedFile, Encoding.UTF8));

        (code, stdout, stderr) = RunCli("run", CompositeTestPluginExtension.ExtensionId,
            "--capability", "decoder", "--input", inputFile, "--format-id", "test-fmt",
            "--dir", pluginsRoot, "--config", configPath, "--format", "json");
        Assert.Equal(CliRunner.ExitSuccess, code);
        using (JsonDocument doc = JsonDocument.Parse(stdout))
        {
            Assert.True(doc.RootElement.GetProperty("isSuccess").GetBoolean());
            Assert.Equal("test-decoded", doc.RootElement.GetProperty("decodedFormatId").GetString());
        }

        (code, stdout, stderr) = RunCli("run", CompositeTestPluginExtension.ExtensionId,
            "--capability", "analyzer", "--input", inputFile, "--format-id", "test-fmt",
            "--dir", pluginsRoot, "--config", configPath, "--format", "text");
        Assert.Equal(CliRunner.ExitSuccess, code);
        Assert.Contains("TEST_RULE_SIZE", stdout, StringComparison.Ordinal);

        (code, stdout, stderr) = RunCli("run", CompositeTestPluginExtension.ExtensionId,
            "--capability", "analyzer", "--input", inputFile, "--format-id", "test-fmt",
            "--dir", pluginsRoot, "--config", configPath, "--format", "json");
        Assert.Equal(CliRunner.ExitSuccess, code);
        using (JsonDocument doc = JsonDocument.Parse(stdout))
        {
            Assert.True(doc.RootElement.GetProperty("isSuccess").GetBoolean());
            Assert.Equal(1, doc.RootElement.GetProperty("report").GetProperty("findings").GetArrayLength());
        }

        (code, stdout, stderr) = RunCli("run", CompositeTestPluginExtension.ExtensionId,
            "--capability", "previewer", "--input", inputFile, "--format-id", "test-fmt",
            "--dir", pluginsRoot, "--config", configPath, "--format", "json");
        Assert.Equal(CliRunner.ExitSuccess, code);
        using (JsonDocument doc = JsonDocument.Parse(stdout))
        {
            Assert.True(doc.RootElement.GetProperty("isSuccess").GetBoolean());
            Assert.Equal("image/rgba8", doc.RootElement.GetProperty("mediaType").GetString());
            Assert.Equal(2, doc.RootElement.GetProperty("width").GetInt32());
        }

        (code, stdout, stderr) = RunCli("run", CompositeTestPluginExtension.ExtensionId,
            "--capability", "exporter", "--input", inputFile, "--format-id", "test-export",
            "-o", outputDir, "--dir", pluginsRoot, "--config", configPath, "--format", "text");
        Assert.Equal(CliRunner.ExitSuccess, code);
        Assert.Contains("Output File:", stdout, StringComparison.Ordinal);

        (code, stdout, stderr) = RunCli("run", CompositeTestPluginExtension.ExtensionId,
            "--capability", "exporter", "--input", inputFile, "--format-id", "test-export",
            "-o", outputDir, "--dir", pluginsRoot, "--config", configPath, "--format", "json");
        Assert.Equal(CliRunner.ExitSuccess, code);
        using (JsonDocument doc = JsonDocument.Parse(stdout))
        {
            Assert.True(doc.RootElement.GetProperty("isSuccess").GetBoolean());
            string? exportedPath = doc.RootElement.GetProperty("outputPath").GetString();
            Assert.False(string.IsNullOrWhiteSpace(exportedPath));
            Assert.True(File.Exists(exportedPath));
            Assert.Contains("cli-test-payload", File.ReadAllText(exportedPath!, Encoding.UTF8), StringComparison.Ordinal);
        }

        // 6. plugins disable (text + json) and verify disabled status persists.
        (code, stdout, stderr) = RunCli("disable", CompositeTestPluginExtension.ExtensionId, "--dir", pluginsRoot, "--config", configPath, "--format", "text");
        Assert.Equal(CliRunner.ExitSuccess, code);
        Assert.Contains("Disabled", stdout, StringComparison.Ordinal);

        (code, stdout, stderr) = RunCli("disable", CompositeTestPluginExtension.ExtensionId, "--dir", pluginsRoot, "--config", configPath, "--format", "json");
        Assert.Equal(CliRunner.ExitSuccess, code);
        using (JsonDocument doc = JsonDocument.Parse(stdout))
        {
            Assert.True(doc.RootElement.GetProperty("success").GetBoolean());
            Assert.Equal("Disabled", doc.RootElement.GetProperty("status").GetString());
        }

        (code, stdout, stderr) = RunCli("list", "--dir", pluginsRoot, "--config", configPath, "--format", "json");
        Assert.Equal(CliRunner.ExitSuccess, code);
        using (JsonDocument doc = JsonDocument.Parse(stdout))
        {
            Assert.Equal("Disabled", doc.RootElement.GetProperty("plugins")[0].GetProperty("status").GetString());
        }
    }

    [Fact]
    public async Task OutOfProcessPlugin_DiscoversAsOutOfProcessReady_AndExecutesWithoutLoadingAssemblyInProcess()
    {
        using var sandbox = new TempSandbox();
        string pluginsRoot = Path.Combine(sandbox.RootPath, "Plugins");
        string configPath = Path.Combine(sandbox.RootPath, "plugins-config.json");

        string oopDir = Path.Combine(pluginsRoot, "oop-worker");
        Directory.CreateDirectory(oopDir);
        string workerStubPath = Path.Combine(oopDir, "OopWorker.dll");
        File.WriteAllBytes(workerStubPath, Encoding.UTF8.GetBytes("not-even-a-managed-assembly-never-loaded-in-process"));
        string stubSha = ExtensionPackageVerifier.ComputeFileSha256Hex(workerStubPath);

        var oopManifest = new ExtensionManifest
        {
            SchemaVersion = ExtensionManifest.CurrentSchemaVersion,
            Id = "test.plugin.oop-worker",
            Name = "Out Of Process Worker",
            Version = "1.0.0",
            MinApiVersion = ExtensionApiVersion.CurrentApiVersion.ToString(),
            EntryAssembly = "OopWorker.dll",
            EntryType = "Test.OopWorkerEntry",
            IsolationMode = ExtensionIsolationMode.IsolatedOutOfProcess,
            Capabilities = new[]
            {
                new ExtensionManifestCapability
                {
                    CapabilityKind = ExtensionCapabilityKind.Analyzer,
                    FormatIds = new[] { "oop-fmt" },
                    SupportedExtensions = new[] { ".oop" },
                    Priority = 15,
                    ApiVersion = ExtensionApiVersion.CurrentApiVersion.ToString(),
                    IsReadOnly = true
                }
            },
            RequiredPermissions = new[] { nameof(ExtensionPermissions.ReadFiles) },
            Sha256 = stubSha,
            Publisher = "Test Suite",
            LicenseSpdx = "MIT"
        };
        File.WriteAllText(
            Path.Combine(oopDir, ExtensionRegistry.ManifestFileName),
            oopManifest.ToJson(),
            new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

        var mockRunner = new StubOutOfProcessRunner();
        using var manager = new PluginRuntimeManager(
            configurationPath: configPath,
            middlewareRegistry: ExternalMiddlewareRegistry.CreateEmpty(),
            outOfProcessRunner: mockRunner,
            includeDefaultDirectories: false,
            includeLegacyDecryptionDirectories: false,
            transientPluginDirectories: new[] { pluginsRoot });

        IReadOnlyList<PluginRuntimeEntry> entries = manager.DiscoverAndLoadAll(requireIntegrityCheck: true);
        PluginRuntimeEntry entry = Assert.Single(entries);
        Assert.Equal(PluginRuntimeStatus.OutOfProcessReady, entry.Status);
        Assert.True(entry.IsEnabled);
        Assert.Null(manager.GetLoadContextWeakReference("test.plugin.oop-worker"));

        manager.PinCapability(ExtensionCapabilityKind.Analyzer, "oop-fmt", "test.plugin.oop-worker");
        Assert.Equal("test.plugin.oop-worker", manager.GetConfigurationSnapshot().CapabilityPins["Analyzer:oop-fmt"]);

        OutOfProcessInvocationResponse response = await manager.InvokeOutOfProcessAsync(
            "test.plugin.oop-worker",
            "analyze",
            "{\"asset\":\"demo\"}");
        Assert.Equal(ExtensionOperationStatus.Succeeded, response.Status);
        Assert.Equal("{\"ok\":true}", response.PayloadJson);
        Assert.Equal(1, mockRunner.InvocationCount);
        Assert.Equal("test.plugin.oop-worker", mockRunner.LastRequest?.ExtensionId);

        Assert.True(manager.ClearCapabilityPin(ExtensionCapabilityKind.Analyzer, "oop-fmt"));
    }

    private sealed class StubOutOfProcessRunner : IOutOfProcessExtensionRunner
    {
        public int InvocationCount { get; private set; }
        public OutOfProcessInvocationRequest? LastRequest { get; private set; }

        public Task<OutOfProcessInvocationResponse> InvokeAsync(
            OutOfProcessInvocationRequest request,
            CancellationToken cancellationToken)
        {
            InvocationCount++;
            LastRequest = request;
            return Task.FromResult(new OutOfProcessInvocationResponse(
                ExtensionOperationStatus.Succeeded,
                PayloadJson: "{\"ok\":true}",
                ErrorMessage: null,
                ExitCode: 0,
                WasTerminatedForTimeout: false,
                Diagnostics: Array.Empty<ExtensionDiagnostic>()));
        }
    }

    private static (int ExitCode, string StdOut, string StdErr) RunCli(params string[] subArgs)
    {
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        bool dispatched = CliPluginCommands.TryDispatch("plugins", subArgs, stdout, stderr, CancellationToken.None, out int exitCode);
        Assert.True(dispatched);
        return (exitCode, stdout.ToString(), stderr.ToString());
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
        string? entryDir = Path.GetDirectoryName(entryTarget);
        if (!string.IsNullOrEmpty(entryDir))
        {
            Directory.CreateDirectory(entryDir);
        }

        File.Copy(sourceAssemblyPath, entryTarget, overwrite: true);
        string sha256 = string.IsNullOrWhiteSpace(manifestTemplate.Sha256)
            ? ExtensionPackageVerifier.ComputeFileSha256Hex(entryTarget)
            : manifestTemplate.Sha256;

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

    private static ExtensionManifest CreateCompositeManifest(
        string? id = null,
        string entryAssembly = "CompositePlugin.dll",
        string? sha256 = null)
    {
        return new ExtensionManifest
        {
            SchemaVersion = ExtensionManifest.CurrentSchemaVersion,
            Id = id ?? CompositeTestPluginExtension.ExtensionId,
            Name = "Composite Test Plugin",
            Version = "1.0.0",
            MinApiVersion = ExtensionApiVersion.CurrentApiVersion.ToString(),
            MaxApiVersion = "1.99.99",
            EntryAssembly = entryAssembly,
            EntryType = typeof(CompositeTestPluginExtension).FullName!,
            IsolationMode = ExtensionIsolationMode.TrustedInProcess,
            Capabilities = new[]
            {
                new ExtensionManifestCapability
                {
                    CapabilityKind = ExtensionCapabilityKind.AssetDecoder,
                    FormatIds = new[] { "test-fmt" },
                    SupportedExtensions = new[] { ".dat", ".bin" },
                    Priority = 20,
                    ApiVersion = ExtensionApiVersion.CurrentApiVersion.ToString(),
                    IsReadOnly = true
                },
                new ExtensionManifestCapability
                {
                    CapabilityKind = ExtensionCapabilityKind.AssetExporter,
                    FormatIds = new[] { "test-export" },
                    SupportedExtensions = new[] { ".json" },
                    Priority = 20,
                    ApiVersion = ExtensionApiVersion.CurrentApiVersion.ToString(),
                    IsReadOnly = false
                },
                new ExtensionManifestCapability
                {
                    CapabilityKind = ExtensionCapabilityKind.Analyzer,
                    FormatIds = new[] { "test-fmt", "generic-asset" },
                    SupportedExtensions = new[] { ".dat", ".bin" },
                    Priority = 20,
                    ApiVersion = ExtensionApiVersion.CurrentApiVersion.ToString(),
                    IsReadOnly = true
                },
                new ExtensionManifestCapability
                {
                    CapabilityKind = ExtensionCapabilityKind.AssetPreviewer,
                    FormatIds = new[] { "test-fmt" },
                    SupportedExtensions = new[] { ".dat", ".bin" },
                    Priority = 20,
                    ApiVersion = ExtensionApiVersion.CurrentApiVersion.ToString(),
                    IsReadOnly = true
                }
            },
            RequiredPermissions = new[]
            {
                nameof(ExtensionPermissions.ReadFiles),
                nameof(ExtensionPermissions.WriteOutputFiles)
            },
            Sha256 = sha256 ?? string.Empty,
            Publisher = "Test Suite",
            LicenseSpdx = "MIT"
        };
    }

    private static ExtensionManifest CreateRuntimeFaultManifest()
    {
        return new ExtensionManifest
        {
            SchemaVersion = ExtensionManifest.CurrentSchemaVersion,
            Id = FaultingTestPluginExtension.ExtensionId,
            Name = "Faulting Test Plugin",
            Version = "1.0.0",
            MinApiVersion = ExtensionApiVersion.CurrentApiVersion.ToString(),
            MaxApiVersion = "1.99.99",
            EntryAssembly = "FaultingPlugin.dll",
            EntryType = typeof(FaultingTestPluginExtension).FullName!,
            IsolationMode = ExtensionIsolationMode.TrustedInProcess,
            Capabilities = new[]
            {
                new ExtensionManifestCapability
                {
                    CapabilityKind = ExtensionCapabilityKind.Analyzer,
                    FormatIds = new[] { "test-fmt" },
                    SupportedExtensions = new[] { ".bin" },
                    Priority = 10,
                    ApiVersion = ExtensionApiVersion.CurrentApiVersion.ToString(),
                    IsReadOnly = true
                },
                new ExtensionManifestCapability
                {
                    CapabilityKind = ExtensionCapabilityKind.AssetExporter,
                    FormatIds = new[] { "test-export" },
                    SupportedExtensions = new[] { ".json" },
                    Priority = 10,
                    ApiVersion = ExtensionApiVersion.CurrentApiVersion.ToString(),
                    IsReadOnly = false
                }
            },
            RequiredPermissions = new[] { nameof(ExtensionPermissions.ReadFiles), nameof(ExtensionPermissions.WriteOutputFiles) },
            Publisher = "Test Suite",
            LicenseSpdx = "MIT"
        };
    }

    private static ExtensionManifest CreateCtorFaultManifest()
    {
        return new ExtensionManifest
        {
            SchemaVersion = ExtensionManifest.CurrentSchemaVersion,
            Id = ConstructorFaultingTestPluginExtension.ExtensionId,
            Name = "Constructor Faulting Plugin",
            Version = "1.0.0",
            MinApiVersion = ExtensionApiVersion.CurrentApiVersion.ToString(),
            MaxApiVersion = "1.99.99",
            EntryAssembly = "CtorFaultPlugin.dll",
            EntryType = typeof(ConstructorFaultingTestPluginExtension).FullName!,
            IsolationMode = ExtensionIsolationMode.TrustedInProcess,
            Capabilities = new[]
            {
                new ExtensionManifestCapability
                {
                    CapabilityKind = ExtensionCapabilityKind.Analyzer,
                    FormatIds = new[] { "test-fmt" },
                    SupportedExtensions = new[] { ".bin" },
                    Priority = 5,
                    ApiVersion = ExtensionApiVersion.CurrentApiVersion.ToString(),
                    IsReadOnly = true
                }
            },
            RequiredPermissions = new[] { nameof(ExtensionPermissions.ReadFiles) },
            Publisher = "Test Suite",
            LicenseSpdx = "MIT"
        };
    }

    private sealed class TempSandbox : IDisposable
    {
        public string RootPath { get; }

        public TempSandbox()
        {
            RootPath = Path.Combine(Path.GetTempPath(), $"AssetStudioPluginTests_{Guid.NewGuid():N}");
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
                // Best-effort cleanup of temp directory.
            }
        }
    }

    private sealed class DisposableMiddlewareScope : IDisposable
    {
        public ExternalMiddlewareRegistry Registry { get; } = ExternalMiddlewareRegistry.CreateEmpty();
        public void Dispose() { }
    }
}

public sealed class TestXorStreamTransformProvider : IStreamTransformProvider
{
    public const string ProviderId = "test.plugin.xor-magic-provider";
    private static readonly byte[] Magic = Encoding.ASCII.GetBytes("TSTX");
    private const byte XorKey = 0x5A;

    public string Id => ProviderId;
    public int Priority => 10;

    public static byte[] EncryptWithMagic(ReadOnlySpan<byte> plaintext)
    {
        byte[] result = new byte[Magic.Length + plaintext.Length];
        Magic.CopyTo(result, 0);
        for (int i = 0; i < plaintext.Length; i++)
        {
            result[Magic.Length + i] = (byte)(plaintext[i] ^ XorKey);
        }

        return result;
    }

    public Stream? TryTransform(Stream stream, string filePath, ReadOnlySpan<byte> initialHeader)
    {
        if (initialHeader.Length < Magic.Length || !initialHeader.Slice(0, Magic.Length).SequenceEqual(Magic))
        {
            return null;
        }

        stream.Position = Magic.Length;
        byte[] encrypted = new byte[stream.Length - Magic.Length];
        int offset = 0;
        while (offset < encrypted.Length)
        {
            int read = stream.Read(encrypted, offset, encrypted.Length - offset);
            if (read <= 0)
            {
                break;
            }

            offset += read;
        }

        for (int i = 0; i < offset; i++)
        {
            encrypted[i] ^= XorKey;
        }

        return new MemoryStream(encrypted, 0, offset, writable: false);
    }
}

public sealed class TestPluginVariantAdapter : IGameVariantAdapter
{
    public const string AdapterId = "test.plugin.variant-adapter";

    public string Id => AdapterId;
    public string DisplayName => "Test Plugin Variant Adapter";
    public string AdapterVersion => "1.0.0";
    public AdapterVersionRange SupportedVersions => AdapterVersionRange.Any;
    public int Priority => 50;

    public GameVariantMatch Probe(in GameVariantProbeContext context)
        => GameVariantMatch.NoMatch("Probe test stub.");

    public Stream OpenTransformedStream(GameVariantOpenContext context)
        => context.Stream;
}

public sealed class TestPluginMiddlewareModule : IExternalMiddlewareModule
{
    public const string TestModuleId = "test.plugin.middleware-module";

    private sealed class TestDetector : IExternalResourceDetector
    {
        public IReadOnlyCollection<string> SupportedExtensions { get; } = new[] { ".tplug" };

        public ExternalDetectionResult Detect(ExternalDiscoveryInput input)
        {
            bool match = string.Equals(input.Extension, ".tplug", StringComparison.OrdinalIgnoreCase);
            return new ExternalDetectionResult
            {
                IsMatch = match,
                ModuleId = TestModuleId,
                FormatId = "test-plugin-container",
                DisplayName = "Test Plugin Container",
                Kind = ExternalResourceKind.Container,
                Confidence = match ? 0.95 : 0.0,
                MatchedByExtension = match
            };
        }
    }

    public string ModuleId => TestModuleId;
    public string DisplayName => "Test Plugin Middleware Module";
    public ExternalModuleLicenseInfo LicenseInfo { get; } = new(
        "Test Plugin Middleware Module",
        "MIT",
        Redistributable: true,
        RequiresExternalSdk: false,
        Notes: "Synthetic test fixture module.");
    public ExternalModuleCapability Capabilities => ExternalModuleCapability.Detection;
    public IExternalResourceDetector? Detector { get; } = new TestDetector();
    public IExternalContainerReader? ContainerReader => null;
    public IExternalAudioDecoder? AudioDecoder => null;
    public IExternalResourcePreviewer? Previewer => null;
    public IExternalResourceExporter? Exporter => null;
}

public sealed class CompositeTestPluginExtension
    : IExtensionAssetDecoder,
      IExtensionAssetExporter,
      IExtensionAnalyzer,
      IExtensionAssetPreviewer,
      IExtensionPluginContributions
{
    public const string ExtensionId = "test.plugin.composite";

    private static readonly IReadOnlyList<ExtensionCapabilityDescriptor> DeclaredCapabilities = new[]
    {
        new ExtensionCapabilityDescriptor(
            ExtensionCapabilityKind.AssetDecoder,
            new[] { "test-fmt" },
            new[] { ".dat", ".bin" },
            20,
            ExtensionApiVersion.CurrentApiVersion,
            true),
        new ExtensionCapabilityDescriptor(
            ExtensionCapabilityKind.AssetExporter,
            new[] { "test-export" },
            new[] { ".json" },
            20,
            ExtensionApiVersion.CurrentApiVersion,
            false),
        new ExtensionCapabilityDescriptor(
            ExtensionCapabilityKind.Analyzer,
            new[] { "test-fmt", "generic-asset" },
            new[] { ".dat", ".bin" },
            20,
            ExtensionApiVersion.CurrentApiVersion,
            true),
        new ExtensionCapabilityDescriptor(
            ExtensionCapabilityKind.AssetPreviewer,
            new[] { "test-fmt" },
            new[] { ".dat", ".bin" },
            20,
            ExtensionApiVersion.CurrentApiVersion,
            true)
    };

    private bool _disposed;

    public string Id => ExtensionId;
    public string Name => "Composite Test Plugin";
    public ExtensionApiVersion Version => new(1, 0, 0);
    public ExtensionApiVersion TargetApiVersion => ExtensionApiVersion.CurrentApiVersion;
    public IReadOnlyList<ExtensionCapabilityDescriptor> Capabilities => DeclaredCapabilities;

    public IReadOnlyList<IStreamTransformProvider> StreamTransformProviders { get; } =
        new IStreamTransformProvider[] { new TestXorStreamTransformProvider() };

    public IReadOnlyList<IGameVariantAdapter> VariantAdapters { get; } =
        new IGameVariantAdapter[] { new TestPluginVariantAdapter() };

    public IReadOnlyList<IExternalMiddlewareModule> MiddlewareModules { get; } =
        new IExternalMiddlewareModule[] { new TestPluginMiddlewareModule() };

    public ValueTask InitializeAsync(ExtensionOperationContext context)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        context.ThrowIfCancellationRequested();
        return ValueTask.CompletedTask;
    }

    public bool CanDecode(ExtensionAssetDescriptor asset)
        => asset is not null && string.Equals(asset.FormatId, "test-fmt", StringComparison.OrdinalIgnoreCase);

    public ValueTask<ExtensionResult<ExtensionDecodedAsset>> DecodeAsync(
        ExtensionAssetDescriptor asset,
        OwnedBufferLease encodedData,
        ExtensionOperationContext context)
    {
        if (context.CancellationToken.IsCancellationRequested)
        {
            return ValueTask.FromResult(ExtensionResult<ExtensionDecodedAsset>.Cancelled());
        }

        if (!CanDecode(asset))
        {
            return ValueTask.FromResult(ExtensionResult<ExtensionDecodedAsset>.Unsupported($"Unsupported format '{asset.FormatId}'."));
        }

        string text = "decoded:" + Encoding.UTF8.GetString(encodedData.Span);
        OwnedBufferLease outLease = OwnedBufferLease.CopyFrom(Encoding.UTF8.GetBytes(text));
        var decoded = new ExtensionDecodedAsset(
            "test-decoded",
            outLease,
            new Dictionary<string, string>(StringComparer.Ordinal) { ["sourceName"] = asset.Name });
        return ValueTask.FromResult(ExtensionResult<ExtensionDecodedAsset>.Success(decoded));
    }

    public bool CanExport(ExtensionAssetDescriptor asset, string targetFormatId)
        => asset is not null && string.Equals(targetFormatId, "test-export", StringComparison.OrdinalIgnoreCase);

    public ValueTask<ExtensionResult<ExtensionExportArtifact>> ExportAsync(
        ExtensionExportRequest request,
        ExtensionOperationContext context)
    {
        if (context.CancellationToken.IsCancellationRequested)
        {
            return ValueTask.FromResult(ExtensionResult<ExtensionExportArtifact>.Cancelled());
        }

        if (!CanExport(request.Asset, request.TargetFormatId))
        {
            return ValueTask.FromResult(ExtensionResult<ExtensionExportArtifact>.Unsupported($"Unsupported target '{request.TargetFormatId}'."));
        }

        string json = JsonSerializer.Serialize(new
        {
            asset = request.Asset.Name,
            payloadText = Encoding.UTF8.GetString(request.SourcePayload.Span),
            byteLength = request.SourcePayload.Length
        });
        string fileName = request.SuggestedFileName.EndsWith(".json", StringComparison.OrdinalIgnoreCase)
            ? request.SuggestedFileName
            : $"{request.SuggestedFileName}.json";
        var artifact = new ExtensionExportArtifact(
            fileName,
            "application/json",
            OwnedBufferLease.CopyFrom(Encoding.UTF8.GetBytes(json)));
        return ValueTask.FromResult(ExtensionResult<ExtensionExportArtifact>.Success(artifact));
    }

    public bool CanAnalyze(ExtensionAssetDescriptor asset)
        => asset is not null
            && (string.Equals(asset.FormatId, "test-fmt", StringComparison.OrdinalIgnoreCase)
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
            "TEST_RULE_SIZE",
            ExtensionDiagnosticSeverity.Info,
            $"Observed {payload.Length} byte(s) in '{asset.Name}'.");
        var report = new ExtensionAnalysisReport(asset.AssetId, $"Analyzed {asset.Name}", new[] { finding });
        return ValueTask.FromResult(ExtensionResult<ExtensionAnalysisReport>.Success(report));
    }

    public bool CanPreview(ExtensionAssetDescriptor asset)
        => asset is not null && string.Equals(asset.FormatId, "test-fmt", StringComparison.OrdinalIgnoreCase);

    public ValueTask<ExtensionResult<ExtensionPreviewFrame>> RenderPreviewAsync(
        ExtensionAssetDescriptor asset,
        OwnedBufferLease payload,
        ExtensionOperationContext context)
    {
        if (context.CancellationToken.IsCancellationRequested)
        {
            return ValueTask.FromResult(ExtensionResult<ExtensionPreviewFrame>.Cancelled());
        }

        if (!CanPreview(asset))
        {
            return ValueTask.FromResult(ExtensionResult<ExtensionPreviewFrame>.Unsupported($"Unsupported preview format '{asset.FormatId}'."));
        }

        byte[] rgba = new byte[2 * 2 * 4];
        Array.Fill(rgba, (byte)0xFF);
        var frame = new ExtensionPreviewFrame("image/rgba8", 2, 2, OwnedBufferLease.CopyFrom(rgba));
        return ValueTask.FromResult(ExtensionResult<ExtensionPreviewFrame>.Success(frame));
    }

    public void Dispose()
    {
        _disposed = true;
    }
}

public sealed class FaultingTestPluginExtension : IExtensionAnalyzer, IExtensionAssetExporter
{
    public const string ExtensionId = "test.plugin.faulting";

    private static readonly IReadOnlyList<ExtensionCapabilityDescriptor> DeclaredCapabilities = new[]
    {
        new ExtensionCapabilityDescriptor(
            ExtensionCapabilityKind.Analyzer,
            new[] { "test-fmt" },
            new[] { ".bin" },
            10,
            ExtensionApiVersion.CurrentApiVersion,
            true),
        new ExtensionCapabilityDescriptor(
            ExtensionCapabilityKind.AssetExporter,
            new[] { "test-export" },
            new[] { ".json" },
            10,
            ExtensionApiVersion.CurrentApiVersion,
            false)
    };

    public string Id => ExtensionId;
    public string Name => "Faulting Test Plugin";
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
        throw new InvalidOperationException("Simulated analyzer fault.");
    }

    public bool CanExport(ExtensionAssetDescriptor asset, string targetFormatId) => true;

    public ValueTask<ExtensionResult<ExtensionExportArtifact>> ExportAsync(
        ExtensionExportRequest request,
        ExtensionOperationContext context)
    {
        throw new InvalidOperationException("Simulated exporter fault.");
    }

    public void Dispose() { }
}

public sealed class ConstructorFaultingTestPluginExtension : IAssetStudioExtension
{
    public const string ExtensionId = "test.plugin.ctor-fault";

    public ConstructorFaultingTestPluginExtension()
    {
        throw new InvalidOperationException("Simulated constructor fault.");
    }

    public string Id => ExtensionId;
    public string Name => "Constructor Faulting Plugin";
    public ExtensionApiVersion Version => new(1, 0, 0);
    public ExtensionApiVersion TargetApiVersion => ExtensionApiVersion.CurrentApiVersion;
    public IReadOnlyList<ExtensionCapabilityDescriptor> Capabilities => Array.Empty<ExtensionCapabilityDescriptor>();

    public ValueTask InitializeAsync(ExtensionOperationContext context) => ValueTask.CompletedTask;
    public void Dispose() { }
}

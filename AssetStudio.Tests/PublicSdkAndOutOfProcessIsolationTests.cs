#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio.Avalonia.ViewModels;
using AssetStudio.CLI;
using AssetStudio.Extensions;
using AssetStudio.ExternalMiddleware;
using Xunit;

namespace AssetStudio.Tests;

[Collection("ResourceReaderXorHeuristic")]
public sealed class PublicSdkAndOutOfProcessIsolationTests
{
    [Fact]
    public void PublicSdk_HasZeroNuGetOrProjectDependencies_AndPreservesTypeForwardedIdentity()
    {
        string repoRoot = LocateRepositoryRoot();
        string sdkCsproj = File.ReadAllText(Path.Combine(repoRoot, "AssetStudio.Sdk", "AssetStudio.Sdk.csproj"), Encoding.UTF8);

        Assert.DoesNotContain("<PackageReference", sdkCsproj, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("<ProjectReference", sdkCsproj, StringComparison.OrdinalIgnoreCase);

        Assembly sdkAssembly = typeof(IAssetStudioExtension).Assembly;
        Assert.Equal("AssetStudio.Sdk", sdkAssembly.GetName().Name);
        Assert.Same(sdkAssembly, typeof(IExtensionCodec).Assembly);
        Assert.Same(sdkAssembly, typeof(ExtensionManifest).Assembly);
        Assert.Same(sdkAssembly, typeof(ExtensionPackageVerifier).Assembly);
        Assert.Same(sdkAssembly, typeof(OwnedBufferLease).Assembly);

        // Verify metadata assembly references contain only runtime/System assemblies.
        AssemblyName[] referenced = sdkAssembly.GetReferencedAssemblies();
        foreach (AssemblyName refName in referenced)
        {
            string name = refName.Name ?? string.Empty;
            Assert.True(
                name.Equals("System.Runtime", StringComparison.Ordinal)
                || name.StartsWith("System.", StringComparison.Ordinal),
                $"AssetStudio.Sdk must not reference non-framework assembly '{name}'.");
        }

        // Verify TypeForwardedTo preserves exact runtime type identity from AssetStudioUtility.
        Assembly utilityAssembly = typeof(ExtensionRegistry).Assembly;
        Assert.Equal("AssetStudioUtility", utilityAssembly.GetName().Name);
        Assert.Same(typeof(IAssetStudioExtension), utilityAssembly.GetType("AssetStudio.Extensions.IAssetStudioExtension"));
        Assert.Same(typeof(IExtensionCodec), utilityAssembly.GetType("AssetStudio.Extensions.IExtensionCodec"));
        Assert.Same(typeof(ExtensionManifest), utilityAssembly.GetType("AssetStudio.Extensions.ExtensionManifest"));
        Assert.Same(typeof(ExtensionPackageVerifier), utilityAssembly.GetType("AssetStudio.Extensions.ExtensionPackageVerifier"));

        // Verify ExtensionResourceBudget defaults have no artificial output/memory/open-file caps.
        Assert.Equal(0L, ExtensionResourceBudget.Default.MaxOutputBytes);
        Assert.Equal(0L, ExtensionResourceBudget.Default.MaxMemoryBytes);
        Assert.Equal(0, ExtensionResourceBudget.Default.MaxOpenFiles);
        Assert.Equal(TimeSpan.FromSeconds(30), ExtensionResourceBudget.Default.Timeout);
    }

    [Fact]
    public async Task AllFivePrimaryContracts_ExecuteEndToEnd_InProcessAndInRealOutOfProcessChildWorker()
    {
        using var sandbox = new TempSandbox();
        string inProcRoot = Path.Combine(sandbox.RootPath, "InProcPlugins");
        string oopRoot = Path.Combine(sandbox.RootPath, "OopPlugins");
        string inProcExportDir = Path.Combine(sandbox.RootPath, "ExportInProc");
        string oopExportDir = Path.Combine(sandbox.RootPath, "ExportOop");
        string utilityAssemblyPath = typeof(MetadataSummaryAnalyzerExtension).Assembly.Location;

        // Package all 5 primary reference contracts twice: once TrustedInProcess and once IsolatedOutOfProcess.
        CreatePackage(inProcRoot, "01-container", SimpleArchiveContainerReaderExtension.CreateManifest(isolationMode: ExtensionIsolationMode.TrustedInProcess), utilityAssemblyPath);
        CreatePackage(inProcRoot, "02-codec", RunLengthBlockCodecExtension.CreateManifest(isolationMode: ExtensionIsolationMode.TrustedInProcess), utilityAssemblyPath);
        CreatePackage(inProcRoot, "03-exporter", JsonManifestAssetExporterExtension.CreateManifest(isolationMode: ExtensionIsolationMode.TrustedInProcess), utilityAssemblyPath);
        CreatePackage(inProcRoot, "04-material", StandardPbrMaterialInterpreterExtension.CreateManifest(isolationMode: ExtensionIsolationMode.TrustedInProcess), utilityAssemblyPath);
        CreatePackage(inProcRoot, "05-analyzer", MetadataSummaryAnalyzerExtension.CreateManifest(isolationMode: ExtensionIsolationMode.TrustedInProcess), utilityAssemblyPath);

        CreatePackage(oopRoot, "01-container", SimpleArchiveContainerReaderExtension.CreateManifest(isolationMode: ExtensionIsolationMode.IsolatedOutOfProcess), utilityAssemblyPath);
        CreatePackage(oopRoot, "02-codec", RunLengthBlockCodecExtension.CreateManifest(isolationMode: ExtensionIsolationMode.IsolatedOutOfProcess), utilityAssemblyPath);
        CreatePackage(oopRoot, "03-exporter", JsonManifestAssetExporterExtension.CreateManifest(isolationMode: ExtensionIsolationMode.IsolatedOutOfProcess), utilityAssemblyPath);
        CreatePackage(oopRoot, "04-material", StandardPbrMaterialInterpreterExtension.CreateManifest(isolationMode: ExtensionIsolationMode.IsolatedOutOfProcess), utilityAssemblyPath);
        CreatePackage(oopRoot, "05-analyzer", MetadataSummaryAnalyzerExtension.CreateManifest(isolationMode: ExtensionIsolationMode.IsolatedOutOfProcess), utilityAssemblyPath);

        byte[] samplePayload = Encoding.UTF8.GetBytes("AssetStudio-SDK-Payload-AAAAAAAAAAAAAAAA-BBBBBBBB-0123456789");
        byte[] sampleArchive = SimpleArchiveContainerReaderExtension.BuildSampleArchive(new[]
        {
            ("textures/albedo.tex", Encoding.UTF8.GetBytes("TEX_DATA_01"), "texture"),
            ("meshes/cube.mesh", Encoding.UTF8.GetBytes("MESH_DATA_02"), "mesh")
        });
        var sampleAsset = new ExtensionAssetDescriptor("asset-42", "hero_data.bin", "Binary", MetadataSummaryAnalyzerExtension.FormatIdGeneric, samplePayload.Length);
        var sampleMaterial = new ExtensionMaterialInput(
            "HeroMat",
            "Universal Render Pipeline/Lit",
            new Dictionary<string, float>(StringComparer.Ordinal) { ["_Metallic"] = 0.8f, ["_Smoothness"] = 0.65f, ["_BumpScale"] = 1.2f },
            new Dictionary<string, string>(StringComparer.Ordinal) { ["_BaseMap"] = "hero_albedo.png", ["_BumpMap"] = "hero_normal.png" });

        // 1. Run all 5 contracts in-process + verify BlockCompressionRegistry codec bridge.
        using (var inProcManager = new PluginRuntimeManager(
                   configurationPath: Path.Combine(sandbox.RootPath, "inproc-config.json"),
                   middlewareRegistry: ExternalMiddlewareRegistry.CreateEmpty(),
                   includeDefaultDirectories: false,
                   includeLegacyDecryptionDirectories: false,
                   transientPluginDirectories: new[] { inProcRoot }))
        {
            inProcManager.DiscoverAndLoadAll(requireIntegrityCheck: true);
            foreach (PluginRuntimeEntry entry in inProcManager.GetEntries())
            {
                Assert.True(inProcManager.EnablePlugin(entry.PluginId, grantInProcessConsent: true).Success);
            }

            await AssertAllFiveContractsAsync(inProcManager, sampleArchive, samplePayload, sampleAsset, sampleMaterial, inProcExportDir);

            // Verify BlockCompressionRegistry resolves codec 61 via the in-process IExtensionCodec bridge!
            byte[] compressedBlock = RunLengthBlockCodecExtension.CompressBytes(samplePayload);
            byte[] decompressedBlock = new byte[samplePayload.Length];
            int written = BlockCompressionRegistry.DecompressBlock(RunLengthBlockCodecExtension.DefaultNumericCodecId, compressedBlock, decompressedBlock);
            Assert.Equal(samplePayload.Length, written);
            Assert.Equal(samplePayload, decompressedBlock);
        }

        // After inProcManager disposes, codec 61 must be cleanly unregistered from BlockCompressionRegistry.
        Assert.False(BlockCompressionRegistry.HasExplicitCodecRegistration(RunLengthBlockCodecExtension.DefaultNumericCodecId));

        // 2. Run all 5 contracts through REAL OS child worker processes (AssetStudio.CLI plugin-worker --jsonrpc-stdio)!
        using (var oopManager = new PluginRuntimeManager(
                   configurationPath: Path.Combine(sandbox.RootPath, "oop-config.json"),
                   middlewareRegistry: ExternalMiddlewareRegistry.CreateEmpty(),
                   includeDefaultDirectories: false,
                   includeLegacyDecryptionDirectories: false,
                   transientPluginDirectories: new[] { oopRoot }))
        {
            IReadOnlyList<PluginRuntimeEntry> oopEntries = oopManager.DiscoverAndLoadAll(requireIntegrityCheck: true);
            Assert.Equal(5, oopEntries.Count);
            Assert.All(oopEntries, e => Assert.Equal(PluginRuntimeStatus.OutOfProcessReady, e.Status));

            // Confirm worker runs in a genuinely separate OS process ID!
            OutOfProcessInvocationResponse pingResp = await oopManager.InvokeOutOfProcessAsync(
                MetadataSummaryAnalyzerExtension.ExtensionId,
                "health.ping",
                "{}");
            Assert.Equal(ExtensionOperationStatus.Succeeded, pingResp.Status);
            using (JsonDocument pingDoc = JsonDocument.Parse(pingResp.PayloadJson!))
            {
                int workerPid = pingDoc.RootElement.GetProperty("data").GetProperty("pid").GetInt32();
                Assert.True(workerPid > 0);
                Assert.NotEqual(Environment.ProcessId, workerPid);
            }

            await AssertAllFiveContractsAsync(oopManager, sampleArchive, samplePayload, sampleAsset, sampleMaterial, oopExportDir);

            // Verify BlockCompressionRegistry also bridges codec 61 transparently through the REAL out-of-process worker!
            Assert.True(BlockCompressionRegistry.HasExplicitCodecRegistration(RunLengthBlockCodecExtension.DefaultNumericCodecId));
            byte[] compressedBlock = RunLengthBlockCodecExtension.CompressBytes(samplePayload);
            byte[] decompressedBlock = new byte[samplePayload.Length];
            int written = BlockCompressionRegistry.DecompressBlock(RunLengthBlockCodecExtension.DefaultNumericCodecId, compressedBlock, decompressedBlock);
            Assert.Equal(samplePayload.Length, written);
            Assert.Equal(samplePayload, decompressedBlock);
        }

        Assert.False(BlockCompressionRegistry.HasExplicitCodecRegistration(RunLengthBlockCodecExtension.DefaultNumericCodecId));
    }

    [Fact]
    public async Task RealOutOfProcessWorker_TimeoutHangAndCrash_AreIsolatedKilledAndRecoverCleanlyWithCircuitBreaker()
    {
        using var sandbox = new TempSandbox();
        string pluginsRoot = Path.Combine(sandbox.RootPath, "ResiliencePlugins");
        string testAssemblyPath = typeof(RealWorkerResilienceTestExtension).Assembly.Location;

        string pkgDir = CreatePackage(
            pluginsRoot,
            "resilience-worker",
            CreateManifestForTestExtension(
                RealWorkerResilienceTestExtension.ExtensionId,
                "Real Worker Resilience Extension",
                "ResiliencePlugin.dll",
                typeof(RealWorkerResilienceTestExtension).FullName!,
                ExtensionIsolationMode.IsolatedOutOfProcess,
                ExtensionCapabilityKind.Analyzer,
                new[] { "hang", "crash-exit", "crash-throw", "healthy" },
                new[] { nameof(ExtensionPermissions.ReadFiles) }),
            testAssemblyPath);

        var runner = new ProcessJsonRpcExtensionRunner();
        using var manager = new PluginRuntimeManager(
            configurationPath: Path.Combine(sandbox.RootPath, "resilience-config.json"),
            middlewareRegistry: ExternalMiddlewareRegistry.CreateEmpty(),
            outOfProcessRunner: runner,
            includeDefaultDirectories: false,
            includeLegacyDecryptionDirectories: false,
            transientPluginDirectories: new[] { pluginsRoot });

        IReadOnlyList<PluginRuntimeEntry> entries = manager.DiscoverAndLoadAll(requireIntegrityCheck: true);
        PluginRuntimeEntry discovered = Assert.Single(entries);
        Assert.Equal(PluginRuntimeStatus.OutOfProcessReady, discovered.Status);

        using OwnedBufferLease payload = OwnedBufferLease.CopyFrom(Encoding.UTF8.GetBytes("resilience-probe"));

        // 1. Real child worker hangs -> host kills process tree promptly within timeout and returns TimedOut.
        var hangAsset = new ExtensionAssetDescriptor("h1", "hang.bin", "Binary", "hang", payload.Length);
        var hangSw = Stopwatch.StartNew();
        ExtensionResult<ExtensionAnalysisReport> hangRes = await manager.InvokeAnalyzerAsync(
            RealWorkerResilienceTestExtension.ExtensionId,
            hangAsset,
            payload,
            new ExtensionOperationContext(budget: new ExtensionResourceBudget { Timeout = TimeSpan.FromMilliseconds(750) }));
        hangSw.Stop();

        Assert.Equal(ExtensionOperationStatus.TimedOut, hangRes.Status);
        Assert.Contains(hangRes.Diagnostics, d => d.Code == "EXT_OOP_TIMEOUT");
        Assert.True(hangSw.ElapsedMilliseconds < 10_000, $"Timeout kill took unexpectedly long: {hangSw.ElapsedMilliseconds} ms.");

        // 2. Immediate recovery after hang -> healthy call in fresh child process succeeds!
        var healthyAsset = new ExtensionAssetDescriptor("ok1", "ok.bin", "Binary", "healthy", payload.Length);
        ExtensionResult<ExtensionAnalysisReport> afterHang = await manager.InvokeAnalyzerAsync(
            RealWorkerResilienceTestExtension.ExtensionId,
            healthyAsset,
            payload,
            new ExtensionOperationContext(budget: new ExtensionResourceBudget { Timeout = TimeSpan.FromSeconds(15) }));
        Assert.True(afterHang.IsSuccess, afterHang.ErrorMessage);
        Assert.NotNull(afterHang.Value);

        // 3. Real child worker crashes with Environment.Exit(77) -> Faulted with exit code 77, host survives!
        var crashExitAsset = new ExtensionAssetDescriptor("c1", "crash.bin", "Binary", "crash-exit", payload.Length);
        ExtensionResult<ExtensionAnalysisReport> crashExitRes = await manager.InvokeAnalyzerAsync(
            RealWorkerResilienceTestExtension.ExtensionId,
            crashExitAsset,
            payload,
            new ExtensionOperationContext(budget: new ExtensionResourceBudget { Timeout = TimeSpan.FromSeconds(15) }));
        Assert.Equal(ExtensionOperationStatus.Faulted, crashExitRes.Status);
        Assert.Contains(crashExitRes.Diagnostics, d => d.Code == "EXT_OOP_NONZERO_EXIT");

        // 4. Real child worker throws unhandled exception -> Faulted with EXT_OOP_WORKER_FAULT!
        var crashThrowAsset = new ExtensionAssetDescriptor("c2", "throw.bin", "Binary", "crash-throw", payload.Length);
        ExtensionResult<ExtensionAnalysisReport> crashThrowRes = await manager.InvokeAnalyzerAsync(
            RealWorkerResilienceTestExtension.ExtensionId,
            crashThrowAsset,
            payload,
            new ExtensionOperationContext(budget: new ExtensionResourceBudget { Timeout = TimeSpan.FromSeconds(15) }));
        Assert.Equal(ExtensionOperationStatus.Faulted, crashThrowRes.Status);
        Assert.Contains(crashThrowRes.Diagnostics, d => d.Code == "EXT_OOP_WORKER_FAULT");

        // 5. Immediate recovery after crashes -> healthy call succeeds cleanly!
        ExtensionResult<ExtensionAnalysisReport> afterCrash = await manager.InvokeAnalyzerAsync(
            RealWorkerResilienceTestExtension.ExtensionId,
            healthyAsset,
            payload,
            new ExtensionOperationContext(budget: new ExtensionResourceBudget { Timeout = TimeSpan.FromSeconds(15) }));
        Assert.True(afterCrash.IsSuccess, afterCrash.ErrorMessage);

        OutOfProcessWorkerTelemetry? telemetry = manager.GetOutOfProcessTelemetry(RealWorkerResilienceTestExtension.ExtensionId);
        Assert.NotNull(telemetry);
        Assert.Equal(1, telemetry!.TimeoutCount);
        Assert.Equal(2, telemetry.FaultCount);
        Assert.Equal(2, telemetry.SucceededCount);
        Assert.Equal(2, telemetry.RecoveryCount);
        Assert.Equal(OutOfProcessCircuitState.Closed, telemetry.CircuitState);

        // 6. Circuit breaker verification: 2 consecutive crashes open circuit, 3rd call rejected immediately without spawning,
        //    then after cooldown a healthy probe transitions HalfOpen -> Closed!
        var cbRunner = new ProcessJsonRpcExtensionRunner(
            options: new OutOfProcessRunnerOptions
            {
                CircuitBreakerFailureThreshold = 2,
                CircuitBreakerCooldown = TimeSpan.FromMilliseconds(250)
            });

        string entryDll = Path.Combine(pkgDir, "ResiliencePlugin.dll");
        ExtensionManifest diskManifest = ExtensionManifest.FromJson(File.ReadAllText(Path.Combine(pkgDir, ExtensionRegistry.ManifestFileName)));
        OutOfProcessInvocationRequest MakeReq(string fmt) => new(
            diskManifest.Id,
            entryDll,
            diskManifest.EntryType,
            "analyzer.analyze",
            JsonSerializer.Serialize(new
            {
                asset = new { assetId = "cb", name = "cb.bin", assetKind = "Binary", formatId = fmt, byteLength = 4 },
                inputBase64 = Convert.ToBase64String(Encoding.UTF8.GetBytes("test"))
            }),
            new ExtensionResourceBudget { Timeout = TimeSpan.FromSeconds(15) })
        {
            PackageRootDirectory = pkgDir,
            ManifestJson = diskManifest.ToJson(),
            ExpectedSha256 = diskManifest.Sha256,
            RequireIntegrityCheck = true
        };

        Assert.Equal(ExtensionOperationStatus.Faulted, (await cbRunner.InvokeAsync(MakeReq("crash-exit"), CancellationToken.None)).Status);
        Assert.Equal(ExtensionOperationStatus.Faulted, (await cbRunner.InvokeAsync(MakeReq("crash-exit"), CancellationToken.None)).Status);

        OutOfProcessInvocationResponse openCircuitResp = await cbRunner.InvokeAsync(MakeReq("healthy"), CancellationToken.None);
        Assert.Equal(ExtensionOperationStatus.Faulted, openCircuitResp.Status);
        Assert.Contains(openCircuitResp.Diagnostics, d => d.Code == "EXT_OOP_CIRCUIT_OPEN");

        await Task.Delay(320);

        OutOfProcessInvocationResponse halfOpenRecovery = await cbRunner.InvokeAsync(MakeReq("healthy"), CancellationToken.None);
        Assert.Equal(ExtensionOperationStatus.Succeeded, halfOpenRecovery.Status);
        Assert.Equal(OutOfProcessCircuitState.Closed, cbRunner.GetTelemetry(diskManifest.Id)!.CircuitState);
    }

    [Fact]
    public async Task PackageWideSha256Tamper_AndManifestPermissionsAndSemVer_FailClosedBeforeLoading()
    {
        using var sandbox = new TempSandbox();
        string pkgRoot = Path.Combine(sandbox.RootPath, "SecurityPackages");
        string utilityDll = typeof(JsonManifestAssetExporterExtension).Assembly.Location;

        // 1. Package-wide FileHashes verification (valid -> succeeds, mutated companion file -> rejected BEFORE load).
        string multiFileDir = Path.Combine(pkgRoot, "multi-file");
        Directory.CreateDirectory(Path.Combine(multiFileDir, "data"));
        string entryPath = Path.Combine(multiFileDir, "AssetStudioUtility.dll");
        File.Copy(utilityDll, entryPath, overwrite: true);
        string dataFilePath = Path.Combine(multiFileDir, "data", "rules.json");
        File.WriteAllText(dataFilePath, "{\"version\":1}", new UTF8Encoding(false));

        string entrySha = ExtensionPackageVerifier.ComputeFileSha256Hex(entryPath);
        string dataSha = ExtensionPackageVerifier.ComputeFileSha256Hex(dataFilePath);

        var fileHashManifest = new ExtensionManifest
        {
            SchemaVersion = ExtensionManifest.CurrentSchemaVersion,
            Id = MetadataSummaryAnalyzerExtension.ExtensionId,
            Name = "Integrity Verified Analyzer",
            Version = "1.0.0",
            MinApiVersion = "1.0.0",
            MaxApiVersion = "1.5.0",
            EntryAssembly = "AssetStudioUtility.dll",
            EntryType = typeof(MetadataSummaryAnalyzerExtension).FullName!,
            IsolationMode = ExtensionIsolationMode.IsolatedOutOfProcess,
            Capabilities = new[]
            {
                new ExtensionManifestCapability
                {
                    CapabilityKind = ExtensionCapabilityKind.Analyzer,
                    FormatIds = new[] { "generic-asset" },
                    SupportedExtensions = new[] { ".bin" },
                    Priority = 10,
                    ApiVersion = "1.0.0",
                    IsReadOnly = true
                }
            },
            RequiredPermissions = new[] { nameof(ExtensionPermissions.ReadFiles) },
            Sha256 = entrySha,
            FileHashes = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["AssetStudioUtility.dll"] = entrySha,
                ["data/rules.json"] = dataSha
            },
            ProvenanceUri = "https://example.invalid/extensions/analyzer",
            Publisher = "SDK Security Tests",
            LicenseSpdx = "MIT"
        };

        File.WriteAllText(Path.Combine(multiFileDir, ExtensionRegistry.ManifestFileName), fileHashManifest.ToJson(), new UTF8Encoding(false));
        Assert.True(ExtensionPackageVerifier.VerifyManifest(fileHashManifest, new ExtensionApiVersion(1, 0, 0), multiFileDir, requireIntegrityCheck: true).IsValid);

        // Mutate companion file -> must fail closed in host AND inside real worker before loading!
        File.WriteAllText(dataFilePath, "{\"version\":999,\"tampered\":true}", new UTF8Encoding(false));
        ExtensionPackageVerificationResult tamperedRes = ExtensionPackageVerifier.VerifyManifest(
            fileHashManifest,
            new ExtensionApiVersion(1, 0, 0),
            multiFileDir,
            requireIntegrityCheck: true);
        Assert.False(tamperedRes.IsValid);
        Assert.False(tamperedRes.IsIntegrityValid);
        Assert.Contains(tamperedRes.Diagnostics, d => d.Code == "EXT_INTEGRITY_MISMATCH");

        var directRunner = new ProcessJsonRpcExtensionRunner();
        OutOfProcessInvocationResponse workerTamperResp = await directRunner.InvokeAsync(
            new OutOfProcessInvocationRequest(
                fileHashManifest.Id,
                entryPath,
                fileHashManifest.EntryType,
                "health.ping",
                "{}",
                new ExtensionResourceBudget { Timeout = TimeSpan.FromSeconds(15) })
            {
                PackageRootDirectory = multiFileDir,
                ManifestJson = fileHashManifest.ToJson(),
                ExpectedSha256 = entrySha,
                RequireIntegrityCheck = true
            },
            CancellationToken.None);
        Assert.Equal(ExtensionOperationStatus.Failed, workerTamperResp.Status);
        Assert.Contains(workerTamperResp.Diagnostics, d => d.Code == "EXT_INTEGRITY_MISMATCH");

        // 2. Permission enforcement: exporter WITHOUT WriteOutputFiles is rejected with EXT_PERMISSION_DENIED,
        //    and exporter WITH AllowedWriteSubpaths rejects path traversal & out-of-scope subpaths!
        string noWritePluginsRoot = Path.Combine(sandbox.RootPath, "NoWritePlugins");
        var noWriteManifest = new ExtensionManifest
        {
            SchemaVersion = ExtensionManifest.CurrentSchemaVersion,
            Id = JsonManifestAssetExporterExtension.ExtensionId,
            Name = "No-Write Exporter",
            Version = "1.0.0",
            MinApiVersion = "1.0.0",
            EntryAssembly = "AssetStudioUtility.dll",
            EntryType = typeof(JsonManifestAssetExporterExtension).FullName!,
            IsolationMode = ExtensionIsolationMode.IsolatedOutOfProcess,
            Capabilities = new[]
            {
                new ExtensionManifestCapability
                {
                    CapabilityKind = ExtensionCapabilityKind.AssetExporter,
                    FormatIds = new[] { JsonManifestAssetExporterExtension.TargetFormatId },
                    SupportedExtensions = new[] { ".json" },
                    Priority = 10,
                    ApiVersion = "1.0.0",
                    IsReadOnly = false
                }
            },
            RequiredPermissions = new[] { nameof(ExtensionPermissions.ReadFiles) }, // Missing WriteOutputFiles!
            Publisher = "SDK Security Tests",
            LicenseSpdx = "MIT"
        };
        CreatePackage(noWritePluginsRoot, "no-write-exporter", noWriteManifest, utilityDll);

        using (var permManager = new PluginRuntimeManager(
                   configurationPath: Path.Combine(sandbox.RootPath, "perm-config.json"),
                   middlewareRegistry: ExternalMiddlewareRegistry.CreateEmpty(),
                   includeDefaultDirectories: false,
                   includeLegacyDecryptionDirectories: false,
                   transientPluginDirectories: new[] { noWritePluginsRoot }))
        {
            permManager.DiscoverAndLoadAll(requireIntegrityCheck: true);
            using OwnedBufferLease dataLease = OwnedBufferLease.CopyFrom(Encoding.UTF8.GetBytes("abc"));
            var asset = new ExtensionAssetDescriptor("a1", "demo.bin", "Binary", "generic-asset", 3);
            var exportReq = new ExtensionExportRequest(asset, JsonManifestAssetExporterExtension.TargetFormatId, dataLease, "demo");

            ExtensionResult<PluginExportWriteResult> deniedWrite = await permManager.InvokeExporterAsync(
                JsonManifestAssetExporterExtension.ExtensionId,
                exportReq,
                Path.Combine(sandbox.RootPath, "out-denied"));
            Assert.Equal(ExtensionOperationStatus.Failed, deniedWrite.Status);
            Assert.Contains(deniedWrite.Diagnostics, d => d.Code == "EXT_PERMISSION_DENIED");
        }

        // Scoped write subpath & path traversal enforcement.
        var scopedWriteManifest = new ExtensionManifest
        {
            SchemaVersion = ExtensionManifest.CurrentSchemaVersion,
            Id = "ext.scoped.writer",
            Name = "Scoped Writer",
            Version = "1.0.0",
            MinApiVersion = "1.0.0",
            EntryAssembly = "writer.dll",
            EntryType = "Test.Writer",
            IsolationMode = ExtensionIsolationMode.IsolatedOutOfProcess,
            Capabilities = new[]
            {
                new ExtensionManifestCapability
                {
                    CapabilityKind = ExtensionCapabilityKind.AssetExporter,
                    FormatIds = new[] { "asset-json" },
                    SupportedExtensions = new[] { ".json" },
                    Priority = 1,
                    ApiVersion = "1.0.0",
                    IsReadOnly = false
                }
            },
            RequiredPermissions = new[] { nameof(ExtensionPermissions.WriteOutputFiles) },
            AllowedWriteSubpaths = new[] { "exports/safe" },
            Publisher = "SDK Security Tests",
            LicenseSpdx = "MIT"
        };
        string scopedRoot = Path.Combine(sandbox.RootPath, "ScopedOut");
        Directory.CreateDirectory(scopedRoot);

        Assert.True(ExtensionPackageVerifier.VerifyScopedWritePath(scopedWriteManifest, scopedRoot, "exports/safe/item.json", out _, out _));
        Assert.False(ExtensionPackageVerifier.VerifyScopedWritePath(scopedWriteManifest, scopedRoot, "../escape.json", out _, out ExtensionDiagnostic? travDiag));
        Assert.Equal("EXT_PATH_TRAVERSAL_DENIED", travDiag?.Code);
        Assert.False(ExtensionPackageVerifier.VerifyScopedWritePath(scopedWriteManifest, scopedRoot, "other/item.json", out _, out ExtensionDiagnostic? subDiag));
        Assert.Equal("EXT_SUBPATH_DENIED", subDiag?.Code);

        // 3. SemVer major/minor/max compatibility negotiation.
        var host12 = new ExtensionApiVersion(1, 2, 0);
        Assert.True(ExtensionPackageVerifier.VerifyManifest(fileHashManifest, host12, packageRootDirectory: null, requireIntegrityCheck: false).IsApiCompatible);
        var host16 = new ExtensionApiVersion(1, 6, 0);
        ExtensionPackageVerificationResult maxExceeded = ExtensionPackageVerifier.VerifyManifest(fileHashManifest, host16, packageRootDirectory: null, requireIntegrityCheck: false);
        Assert.False(maxExceeded.IsApiCompatible);
        Assert.Contains(maxExceeded.Diagnostics, d => d.Code == "EXT_API_INCOMPATIBLE");
        var host20 = new ExtensionApiVersion(2, 0, 0);
        ExtensionPackageVerificationResult majorMismatch = ExtensionPackageVerifier.VerifyManifest(fileHashManifest, host20, packageRootDirectory: null, requireIntegrityCheck: false);
        Assert.False(majorMismatch.IsApiCompatible);
        Assert.Contains(majorMismatch.Diagnostics, d => d.Code == "EXT_API_INCOMPATIBLE");
    }

    [Fact]
    public async Task ConformanceKit_CliSubcommands_AndPluginManagerViewModel_ValidateCompliantAndRejectNonCompliant()
    {
        using var sandbox = new TempSandbox();
        string pluginsRoot = Path.Combine(sandbox.RootPath, "SuitePlugins");
        string utilityDll = typeof(RunLengthBlockCodecExtension).Assembly.Location;

        string codecPkgDir = CreatePackage(
            pluginsRoot,
            "rle-codec-oop",
            RunLengthBlockCodecExtension.CreateManifest(isolationMode: ExtensionIsolationMode.IsolatedOutOfProcess),
            utilityDll);

        // 1. ExtensionConformanceRunner full suite passes on compliant IExtensionCodec (in-process + real OOP worker!).
        var runner = new ExtensionConformanceRunner();
        using var codecInstance = new RunLengthBlockCodecExtension();
        ExtensionManifest diskCodecManifest = ExtensionManifest.FromJson(File.ReadAllText(Path.Combine(codecPkgDir, ExtensionRegistry.ManifestFileName)));
        ExtensionConformanceReport fullReport = await runner.RunFullSuiteAsync(
            diskCodecManifest,
            codecInstance,
            ExtensionApiVersion.CurrentApiVersion,
            codecPkgDir,
            requireIntegrityCheck: true,
            includeOutOfProcessRoundtrip: true);

        Assert.True(fullReport.AllPassed, FormatFailed(fullReport));
        Assert.Contains(fullReport.Checks, c => c.CheckName == "OutOfProcessWorkerHealthPing" && c.Passed);
        Assert.Contains(fullReport.Checks, c => c.CheckName == "OutOfProcessContractRoundtrip" && c.Passed);
        Assert.Contains(fullReport.Checks, c => c.CheckName == "TamperIntegrityRejection" && c.Passed);
        Assert.Contains(fullReport.Checks, c => c.CheckName == "PermissionScopeEnforcement" && c.Passed);

        // 2. Conformance runner catches non-compliant extension (dishonest capability + buffer disposal violation).
        using var badExt = new NonCompliantTestExtension();
        ExtensionManifest badManifest = CreateManifestForTestExtension(
            badExt.Id,
            "Non Compliant",
            "bad.dll",
            typeof(NonCompliantTestExtension).FullName!,
            ExtensionIsolationMode.TrustedInProcess,
            ExtensionCapabilityKind.Codec, // Dishonest: implements IExtensionAnalyzer, not IExtensionCodec!
            new[] { "bad-fmt" },
            new[] { nameof(ExtensionPermissions.ReadFiles) });
        ExtensionConformanceReport badReport = await runner.RunAsync(badManifest, badExt, requireIntegrityCheck: false);
        Assert.False(badReport.AllPassed);
        Assert.Contains(badReport.Checks, c => c.CheckName == "CapabilityHonesty" && !c.Passed);

        // 3. CLI: plugins conformance (json + ndjson), plugins verify --isolated, plugins invoke --isolated
        (int confExit, string confJson, string confErr) = RunCli("plugins", "conformance", codecPkgDir, "--isolated", "--format", "json");
        Assert.True(confExit == CliRunner.ExitSuccess, confErr);
        using (JsonDocument doc = JsonDocument.Parse(confJson))
        {
            Assert.True(doc.RootElement.GetProperty("isValid").GetBoolean());
            Assert.True(doc.RootElement.GetProperty("conformance").GetProperty("allPassed").GetBoolean());
        }

        (int confNdExit, string confNd, _) = RunCli("plugins", "conformance", codecPkgDir, "--isolated", "--format", "ndjson");
        Assert.Equal(CliRunner.ExitSuccess, confNdExit);
        Assert.Contains("\"conformanceCheck\"", confNd, StringComparison.Ordinal);

        string inputBin = Path.Combine(sandbox.RootPath, "cli-codec-in.bin");
        string outputBin = Path.Combine(sandbox.RootPath, "cli-codec-out.arle");
        byte[] rawData = Encoding.UTF8.GetBytes("CLI-ISOLATED-INVOKE-PAYLOAD-ZZZZZZZZZZZZZZ");
        File.WriteAllBytes(inputBin, rawData);

        (int invExit, string invJson, string invErr) = RunCli(
            "plugins", "invoke", RunLengthBlockCodecExtension.ExtensionId,
            "--method", "codec.compress",
            "--payload", "{\"codecId\":\"sample-rle\"}",
            "--input", inputBin,
            "--output", outputBin,
            "--isolated",
            "--dir", pluginsRoot,
            "--format", "json");
        Assert.True(invExit == CliRunner.ExitSuccess, invErr);
        Assert.True(File.Exists(outputBin));
        using (JsonDocument doc = JsonDocument.Parse(invJson))
        {
            Assert.True(doc.RootElement.GetProperty("isSuccess").GetBoolean());
            Assert.True(doc.RootElement.GetProperty("isolated").GetBoolean());
            Assert.True(doc.RootElement.GetProperty("outputPayloadLength").GetInt64() > 0);
        }

        // 4. PluginManagerViewModel exposes isolation mode, integrity status, permission risk summary, and conformance command headlessly!
        using var manager = new PluginRuntimeManager(
            configurationPath: Path.Combine(sandbox.RootPath, "vm-config.json"),
            middlewareRegistry: ExternalMiddlewareRegistry.CreateEmpty(),
            includeDefaultDirectories: false,
            includeLegacyDecryptionDirectories: false,
            transientPluginDirectories: new[] { pluginsRoot });
        using var vm = new PluginManagerViewModel(manager);

        PluginItemViewModel item = Assert.Single(vm.FilteredPlugins);
        Assert.Equal(ExtensionIsolationMode.IsolatedOutOfProcess, item.IsolationMode);
        Assert.True(item.IsOutOfProcessIsolated);
        Assert.Equal("SHA-256 VERIFIED", item.IntegrityStatusBadge);
        Assert.True(item.IsIntegrityVerified);
        Assert.Contains("ReadFiles", item.PermissionRiskSummary, StringComparison.Ordinal);
        Assert.Equal("Out-of-Process", vm.SelectedPluginIsolationModeSummary);
        Assert.Equal("SHA-256 VERIFIED", vm.SelectedPluginIntegrityStatusSummary);
        Assert.True(vm.RunSelectedPluginConformanceCommand.CanExecute(null));

        PluginPackageVerificationReport? vmReport = await vm.RunSelectedPluginConformanceAsync(CancellationToken.None);
        Assert.NotNull(vmReport);
        Assert.True(vmReport!.IsValid);
        Assert.True(item.HasConformancePassed);
        Assert.StartsWith("PASSED", item.ConformanceStatusBadge, StringComparison.Ordinal);
        Assert.StartsWith("PASSED", vm.SelectedPluginConformanceStatusSummary, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Benchmarks_SdkFootprint_LargePayloadTransfer_AndOutOfProcessLatencyRecovery_PersistedToScratch()
    {
        using var sandbox = new TempSandbox();
        string repoRoot = LocateRepositoryRoot();
        string baseDir = AppContext.BaseDirectory;

        // (a) SDK assembly footprint & dependency count: AssetStudioUtility + non-System closure vs standalone AssetStudio.Sdk.dll
        string sdkDllPath = typeof(IAssetStudioExtension).Assembly.Location;
        string utilityDllPath = typeof(ExtensionRegistry).Assembly.Location;
        long sdkDllBytes = new FileInfo(sdkDllPath).Length;
        int sdkExternalDeps = typeof(IAssetStudioExtension).Assembly
            .GetReferencedAssemblies()
            .Count(a => a.Name is not null && !a.Name.Equals("System.Runtime", StringComparison.Ordinal) && !a.Name.StartsWith("System.", StringComparison.Ordinal));

        var utilityClosure = CollectNonSystemClosure(typeof(ExtensionRegistry).Assembly);
        long utilityClosureBytes = 0;
        foreach (string asmPath in utilityClosure)
        {
            if (File.Exists(asmPath))
            {
                utilityClosureBytes += new FileInfo(asmPath).Length;
            }
        }

        Assert.Equal(0, sdkExternalDeps);
        Assert.True(sdkDllBytes < utilityClosureBytes);

        // (b) 16 MiB payload transfer: JSON Base64 in-memory baseline vs File-backed streaming via REAL out-of-process worker!
        const int payloadSizeBytes = 16 * 1024 * 1024;
        byte[] largePayload = new byte[payloadSizeBytes];
        for (int i = 0; i < largePayload.Length; i++)
        {
            largePayload[i] = (byte)((i * 31 + 17) & 0xFF);
        }

        string benchPluginsRoot = Path.Combine(sandbox.RootPath, "BenchPlugins");
        CreatePackage(
            benchPluginsRoot,
            "bench-analyzer",
            MetadataSummaryAnalyzerExtension.CreateManifest(isolationMode: ExtensionIsolationMode.IsolatedOutOfProcess),
            utilityDllPath);
        CreatePackage(
            benchPluginsRoot,
            "bench-resilience",
            CreateManifestForTestExtension(
                RealWorkerResilienceTestExtension.ExtensionId,
                "Benchmark Resilience Extension",
                "BenchResilience.dll",
                typeof(RealWorkerResilienceTestExtension).FullName!,
                ExtensionIsolationMode.IsolatedOutOfProcess,
                ExtensionCapabilityKind.Analyzer,
                new[] { "hang", "healthy" },
                new[] { nameof(ExtensionPermissions.ReadFiles) }),
            typeof(RealWorkerResilienceTestExtension).Assembly.Location);

        using var benchManager = new PluginRuntimeManager(
            configurationPath: Path.Combine(sandbox.RootPath, "bench-config.json"),
            middlewareRegistry: ExternalMiddlewareRegistry.CreateEmpty(),
            includeDefaultDirectories: false,
            includeLegacyDecryptionDirectories: false,
            transientPluginDirectories: new[] { benchPluginsRoot });
        benchManager.DiscoverAndLoadAll(requireIntegrityCheck: true);

        // Warmup worker spawn so JIT/host startup does not distort payload comparison.
        OutOfProcessInvocationResponse warmupPing = await benchManager.InvokeOutOfProcessAsync(
            MetadataSummaryAnalyzerExtension.ExtensionId,
            "health.ping",
            "{}");
        Assert.Equal(ExtensionOperationStatus.Succeeded, warmupPing.Status);

        // Baseline (Before): JSON Base64 in-memory encode + JSON envelope + worker parse + decode.
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        long base64AllocBefore = GC.GetTotalAllocatedBytes(precise: true);
        var base64Sw = Stopwatch.StartNew();

        string base64PayloadJson = JsonSerializer.Serialize(new
        {
            asset = new { assetId = "bench-16m", name = "bench16m.bin", assetKind = "Binary", formatId = MetadataSummaryAnalyzerExtension.FormatIdGeneric, byteLength = payloadSizeBytes },
            inputBase64 = Convert.ToBase64String(largePayload)
        });
        OutOfProcessInvocationResponse base64Resp = await benchManager.InvokeOutOfProcessAsync(
            MetadataSummaryAnalyzerExtension.ExtensionId,
            "analyzer.analyze",
            base64PayloadJson,
            new ExtensionOperationContext(budget: new ExtensionResourceBudget { Timeout = TimeSpan.FromSeconds(30) }));

        base64Sw.Stop();
        long base64AllocatedBytes = Math.Max(0L, GC.GetTotalAllocatedBytes(precise: true) - base64AllocBefore);
        Assert.Equal(ExtensionOperationStatus.Succeeded, base64Resp.Status);

        // After: File-backed streaming transfer through InvokeAnalyzerAsync (no base64 string allocation on host!).
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        long streamAllocBefore = GC.GetTotalAllocatedBytes(precise: true);
        var streamSw = Stopwatch.StartNew();

        using (OwnedBufferLease largeLease = OwnedBufferLease.Wrap(largePayload))
        {
            var largeDescriptor = new ExtensionAssetDescriptor("bench-16m", "bench16m.bin", "Binary", MetadataSummaryAnalyzerExtension.FormatIdGeneric, payloadSizeBytes);
            ExtensionResult<ExtensionAnalysisReport> streamRes = await benchManager.InvokeAnalyzerAsync(
                MetadataSummaryAnalyzerExtension.ExtensionId,
                largeDescriptor,
                largeLease,
                new ExtensionOperationContext(budget: new ExtensionResourceBudget { Timeout = TimeSpan.FromSeconds(30) }));
            Assert.True(streamRes.IsSuccess, streamRes.ErrorMessage);
        }

        streamSw.Stop();
        long streamAllocatedBytes = Math.Max(0L, GC.GetTotalAllocatedBytes(precise: true) - streamAllocBefore);

        Assert.True(
            streamAllocatedBytes < base64AllocatedBytes,
            $"Expected file-backed streaming allocation ({streamAllocatedBytes} B) < JSON base64 allocation ({base64AllocatedBytes} B).");

        // (c) Out-of-process worker invocation latency & timeout recovery time.
        var pingSw = Stopwatch.StartNew();
        OutOfProcessInvocationResponse measuredPing = await benchManager.InvokeOutOfProcessAsync(
            MetadataSummaryAnalyzerExtension.ExtensionId,
            "health.ping",
            "{}");
        pingSw.Stop();
        Assert.Equal(ExtensionOperationStatus.Succeeded, measuredPing.Status);

        using OwnedBufferLease smallLease = OwnedBufferLease.CopyFrom(Encoding.UTF8.GetBytes("latency-check"));
        var hangAsset = new ExtensionAssetDescriptor("hang", "hang.bin", "Binary", "hang", smallLease.Length);
        var hangSw = Stopwatch.StartNew();
        ExtensionResult<ExtensionAnalysisReport> hangRes = await benchManager.InvokeAnalyzerAsync(
            RealWorkerResilienceTestExtension.ExtensionId,
            hangAsset,
            smallLease,
            new ExtensionOperationContext(budget: new ExtensionResourceBudget { Timeout = TimeSpan.FromMilliseconds(400) }));
        hangSw.Stop();
        Assert.Equal(ExtensionOperationStatus.TimedOut, hangRes.Status);

        var recAsset = new ExtensionAssetDescriptor("rec", "rec.bin", "Binary", "healthy", smallLease.Length);
        var recSw = Stopwatch.StartNew();
        ExtensionResult<ExtensionAnalysisReport> recRes = await benchManager.InvokeAnalyzerAsync(
            RealWorkerResilienceTestExtension.ExtensionId,
            recAsset,
            smallLease,
            new ExtensionOperationContext(budget: new ExtensionResourceBudget { Timeout = TimeSpan.FromSeconds(15) }));
        recSw.Stop();
        Assert.True(recRes.IsSuccess, recRes.ErrorMessage);

        double footprintReductionPct = utilityClosureBytes > 0
            ? (1.0 - (double)sdkDllBytes / utilityClosureBytes) * 100.0
            : 0.0;
        double allocReductionPct = base64AllocatedBytes > 0
            ? (1.0 - (double)streamAllocatedBytes / base64AllocatedBytes) * 100.0
            : 0.0;

        string scratchDir = Path.Combine(repoRoot, "scratch", "benchmarks", "sdk-isolation");
        Directory.CreateDirectory(scratchDir);
        string outputPath = Path.Combine(scratchDir, "benchmarks.json");

        var report = new
        {
            timestampUtc = DateTimeOffset.UtcNow,
            sdkFootprint = new
            {
                before = new
                {
                    rootAssembly = "AssetStudioUtility.dll",
                    nonSystemAssemblyCount = utilityClosure.Count,
                    totalClosureBytes = utilityClosureBytes
                },
                after = new
                {
                    rootAssembly = "AssetStudio.Sdk.dll",
                    nonSystemAssemblyCount = 1,
                    externalDependencyCount = sdkExternalDeps,
                    totalClosureBytes = sdkDllBytes
                },
                footprintReductionPercent = Math.Round(footprintReductionPct, 2)
            },
            largePayloadTransfer16MiB = new
            {
                payloadBytes = payloadSizeBytes,
                before = new
                {
                    mode = "JsonBase64InMemory",
                    elapsedMs = Math.Round(base64Sw.Elapsed.TotalMilliseconds, 2),
                    hostAllocatedBytes = base64AllocatedBytes
                },
                after = new
                {
                    mode = "FileBackedStreamingIpc",
                    elapsedMs = Math.Round(streamSw.Elapsed.TotalMilliseconds, 2),
                    hostAllocatedBytes = streamAllocatedBytes
                },
                hostAllocationReductionPercent = Math.Round(allocReductionPct, 2)
            },
            outOfProcessLatencyAndRecovery = new
            {
                workerHealthPingMs = Math.Round(pingSw.Elapsed.TotalMilliseconds, 2),
                timeoutBudgetMs = 400,
                timeoutKillElapsedMs = Math.Round(hangSw.Elapsed.TotalMilliseconds, 2),
                postTimeoutRecoveryCallMs = Math.Round(recSw.Elapsed.TotalMilliseconds, 2)
            }
        };

        File.WriteAllText(
            outputPath,
            JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }),
            new UTF8Encoding(false));
        Assert.True(File.Exists(outputPath));
    }

    private static async Task AssertAllFiveContractsAsync(
        PluginRuntimeManager manager,
        byte[] sampleArchive,
        byte[] samplePayload,
        ExtensionAssetDescriptor sampleAsset,
        ExtensionMaterialInput sampleMaterial,
        string exportDir)
    {
        // 1. IExtensionContainerReader
        using (var archiveMs = new MemoryStream(sampleArchive, writable: false))
        using (var streamLease = new OwnedStreamLease(archiveMs, leaveOpen: true))
        {
            ExtensionResult<ExtensionContainerContents> containerRes = await manager.InvokeContainerReaderAsync(
                SimpleArchiveContainerReaderExtension.ExtensionId,
                streamLease,
                "sample.asarc");
            Assert.True(containerRes.IsSuccess, containerRes.ErrorMessage);
            Assert.NotNull(containerRes.Value);
            Assert.Equal(SimpleArchiveContainerReaderExtension.ContainerFormatId, containerRes.Value!.ContainerFormatId);
            Assert.Equal(2, containerRes.Value.Entries.Count);
            Assert.Equal("textures/albedo.tex", containerRes.Value.Entries[0].RelativePath);
            Assert.Equal("meshes/cube.mesh", containerRes.Value.Entries[1].RelativePath);
            Assert.True(archiveMs.CanRead);
        }

        // 2. IExtensionCodec (compress + decompress roundtrip)
        using (OwnedBufferLease rawLease = OwnedBufferLease.CopyFrom(samplePayload))
        {
            ExtensionResult<ExtensionCodecResult> compRes = await manager.InvokeCodecCompressAsync(
                RunLengthBlockCodecExtension.ExtensionId,
                new ExtensionCodecRequest(RunLengthBlockCodecExtension.CodecFormatId, RunLengthBlockCodecExtension.DefaultNumericCodecId, rawLease));
            Assert.True(compRes.IsSuccess, compRes.ErrorMessage);
            Assert.NotNull(compRes.Value);
            using (compRes.Value!)
            {
                ExtensionResult<ExtensionCodecResult> decRes = await manager.InvokeCodecDecompressAsync(
                    RunLengthBlockCodecExtension.ExtensionId,
                    new ExtensionCodecRequest(RunLengthBlockCodecExtension.CodecFormatId, RunLengthBlockCodecExtension.DefaultNumericCodecId, compRes.Value.OutputPayload, samplePayload.Length));
                Assert.True(decRes.IsSuccess, decRes.ErrorMessage);
                Assert.NotNull(decRes.Value);
                using (decRes.Value!)
                {
                    Assert.Equal(samplePayload, decRes.Value.OutputPayload.Span.ToArray());
                }
            }
        }

        // 3. IExtensionAssetExporter
        using (OwnedBufferLease payloadLease = OwnedBufferLease.CopyFrom(samplePayload))
        {
            var exportReq = new ExtensionExportRequest(sampleAsset, JsonManifestAssetExporterExtension.TargetFormatId, payloadLease, "exported_hero");
            ExtensionResult<PluginExportWriteResult> exportRes = await manager.InvokeExporterAsync(
                JsonManifestAssetExporterExtension.ExtensionId,
                exportReq,
                exportDir);
            Assert.True(exportRes.IsSuccess, exportRes.ErrorMessage);
            Assert.NotNull(exportRes.Value);
            Assert.True(File.Exists(exportRes.Value!.OutputPath));
            string json = File.ReadAllText(exportRes.Value.OutputPath, Encoding.UTF8);
            Assert.Contains("\"assetId\": \"asset-42\"", json, StringComparison.Ordinal);
        }

        // 4. IExtensionMaterialInterpreter
        ExtensionResult<ExtensionMaterialDescription> matRes = await manager.InvokeMaterialInterpreterAsync(
            StandardPbrMaterialInterpreterExtension.ExtensionId,
            sampleMaterial);
        Assert.True(matRes.IsSuccess, matRes.ErrorMessage);
        Assert.NotNull(matRes.Value);
        Assert.Equal("PBR_MetallicRoughness", matRes.Value!.ShadingModel);
        Assert.Equal(0.8f, matRes.Value.ResolvedScalars["metallic"], 3);
        Assert.Equal(0.35f, matRes.Value.ResolvedScalars["roughness"], 3);
        Assert.Equal("hero_albedo.png", matRes.Value.ResolvedTextureBindings["baseColorTexture"]);

        // 5. IExtensionAnalyzer
        using (OwnedBufferLease payloadLease = OwnedBufferLease.CopyFrom(samplePayload))
        {
            ExtensionResult<ExtensionAnalysisReport> analyzeRes = await manager.InvokeAnalyzerAsync(
                MetadataSummaryAnalyzerExtension.ExtensionId,
                sampleAsset,
                payloadLease);
            Assert.True(analyzeRes.IsSuccess, analyzeRes.ErrorMessage);
            Assert.NotNull(analyzeRes.Value);
            Assert.Contains(analyzeRes.Value!.Findings, f => f.RuleId == "SAMPLE_PAYLOAD_DIGEST");
        }
    }

    private static HashSet<string> CollectNonSystemClosure(Assembly root)
    {
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var files = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var queue = new Queue<Assembly>();
        queue.Enqueue(root);
        if (!string.IsNullOrWhiteSpace(root.GetName().Name))
        {
            visited.Add(root.GetName().Name!);
        }

        while (queue.Count > 0)
        {
            Assembly current = queue.Dequeue();
            if (!string.IsNullOrWhiteSpace(current.Location))
            {
                files.Add(current.Location);
            }

            foreach (AssemblyName refName in current.GetReferencedAssemblies())
            {
                string? name = refName.Name;
                if (string.IsNullOrWhiteSpace(name)
                    || name.Equals("System.Runtime", StringComparison.Ordinal)
                    || name.StartsWith("System.", StringComparison.Ordinal)
                    || name.StartsWith("Microsoft.CSharp", StringComparison.Ordinal)
                    || name.Equals("netstandard", StringComparison.Ordinal)
                    || !visited.Add(name))
                {
                    continue;
                }

                try
                {
                    Assembly loaded = Assembly.Load(refName);
                    queue.Enqueue(loaded);
                }
                catch
                {
                    string candidate = Path.Combine(AppContext.BaseDirectory, name + ".dll");
                    if (File.Exists(candidate))
                    {
                        files.Add(candidate);
                    }
                }
            }
        }

        return files;
    }

    private static (int ExitCode, string StdOut, string StdErr) RunCli(string command, params string[] subArgs)
    {
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        bool dispatched = CliPluginCommands.TryDispatch(command, subArgs, stdout, stderr, CancellationToken.None, out int exitCode);
        Assert.True(dispatched);
        return (exitCode, stdout.ToString(), stderr.ToString());
    }

    private static string CreatePackage(
        string pluginsRoot,
        string folderName,
        ExtensionManifest template,
        string sourceAssemblyPath)
    {
        string pkgDir = Path.Combine(pluginsRoot, folderName);
        Directory.CreateDirectory(pkgDir);
        string destDll = Path.Combine(pkgDir, template.EntryAssembly);
        string? destParent = Path.GetDirectoryName(destDll);
        if (!string.IsNullOrEmpty(destParent))
        {
            Directory.CreateDirectory(destParent);
        }

        File.Copy(sourceAssemblyPath, destDll, overwrite: true);
        string sha256 = ExtensionPackageVerifier.ComputeFileSha256Hex(destDll);

        var finalized = new ExtensionManifest
        {
            SchemaVersion = template.SchemaVersion,
            Id = template.Id,
            Name = template.Name,
            Version = template.Version,
            MinApiVersion = template.MinApiVersion,
            MaxApiVersion = template.MaxApiVersion,
            EntryAssembly = template.EntryAssembly,
            EntryType = template.EntryType,
            IsolationMode = template.IsolationMode,
            Dependencies = template.Dependencies,
            Capabilities = template.Capabilities,
            RequiredPermissions = template.RequiredPermissions,
            Sha256 = sha256,
            FileHashes = template.FileHashes,
            Publisher = template.Publisher,
            LicenseSpdx = template.LicenseSpdx,
            ProvenanceUri = template.ProvenanceUri,
            Signature = template.Signature,
            SignatureAlgorithm = template.SignatureAlgorithm,
            AllowedReadSubpaths = template.AllowedReadSubpaths,
            AllowedWriteSubpaths = template.AllowedWriteSubpaths
        };

        File.WriteAllText(
            Path.Combine(pkgDir, ExtensionRegistry.ManifestFileName),
            finalized.ToJson(),
            new UTF8Encoding(false));
        return pkgDir;
    }

    private static ExtensionManifest CreateManifestForTestExtension(
        string id,
        string name,
        string entryAssembly,
        string entryType,
        ExtensionIsolationMode isolationMode,
        ExtensionCapabilityKind capabilityKind,
        string[] formatIds,
        string[] permissions)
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
                    CapabilityKind = capabilityKind,
                    FormatIds = formatIds,
                    SupportedExtensions = new[] { ".bin" },
                    Priority = 10,
                    ApiVersion = ExtensionApiVersion.CurrentApiVersion.ToString(),
                    IsReadOnly = capabilityKind != ExtensionCapabilityKind.AssetExporter
                }
            },
            RequiredPermissions = permissions,
            Publisher = "SDK Test Suite",
            LicenseSpdx = "MIT"
        };
    }

    private static string FormatFailed(ExtensionConformanceReport report)
    {
        var sb = new StringBuilder();
        foreach (ExtensionConformanceCheckResult chk in report.Checks)
        {
            if (!chk.Passed)
            {
                sb.AppendLine($"{chk.CheckName}: {chk.Detail}");
            }
        }

        return sb.ToString();
    }

    private static string LocateRepositoryRoot()
    {
        var current = new DirectoryInfo(AppContext.BaseDirectory);
        while (current is not null)
        {
            if (File.Exists(Path.Combine(current.FullName, "AssetStudio.sln")))
            {
                return current.FullName;
            }

            current = current.Parent;
        }

        throw new DirectoryNotFoundException($"Unable to locate repository root from '{AppContext.BaseDirectory}'.");
    }

    private sealed class TempSandbox : IDisposable
    {
        public string RootPath { get; }

        public TempSandbox()
        {
            RootPath = Path.Combine(Path.GetTempPath(), $"AssetStudioSdkIsolationTests_{Guid.NewGuid():N}");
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

public sealed class RealWorkerResilienceTestExtension : IExtensionAnalyzer
{
    public const string ExtensionId = "test.sdk.real-worker-resilience";

    private static readonly IReadOnlyList<ExtensionCapabilityDescriptor> DeclaredCapabilities = new[]
    {
        new ExtensionCapabilityDescriptor(
            ExtensionCapabilityKind.Analyzer,
            new[] { "hang", "crash-exit", "crash-throw", "healthy" },
            new[] { ".bin" },
            10,
            ExtensionApiVersion.CurrentApiVersion,
            true)
    };

    public string Id => ExtensionId;
    public string Name => "Real Worker Resilience Test Extension";
    public ExtensionApiVersion Version => new(1, 0, 0);
    public ExtensionApiVersion TargetApiVersion => ExtensionApiVersion.CurrentApiVersion;
    public IReadOnlyList<ExtensionCapabilityDescriptor> Capabilities => DeclaredCapabilities;

    public ValueTask InitializeAsync(ExtensionOperationContext context) => ValueTask.CompletedTask;

    public bool CanAnalyze(ExtensionAssetDescriptor asset) => asset is not null;

    public ValueTask<ExtensionResult<ExtensionAnalysisReport>> AnalyzeAsync(
        ExtensionAssetDescriptor asset,
        OwnedBufferLease payload,
        ExtensionOperationContext context)
    {
        if (string.Equals(asset.FormatId, "hang", StringComparison.OrdinalIgnoreCase))
        {
            Thread.Sleep(TimeSpan.FromSeconds(60));
        }

        if (string.Equals(asset.FormatId, "crash-exit", StringComparison.OrdinalIgnoreCase))
        {
            Environment.Exit(77);
        }

        if (string.Equals(asset.FormatId, "crash-throw", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("Simulated unhandled worker exception.");
        }

        var finding = new ExtensionAnalysisFinding(
            "WORKER_HEALTHY",
            ExtensionDiagnosticSeverity.Info,
            $"Processed {payload.Length} byte(s) in PID {Environment.ProcessId}.");
        return ValueTask.FromResult(ExtensionResult<ExtensionAnalysisReport>.Success(
            new ExtensionAnalysisReport(asset.AssetId, "Worker healthy", new[] { finding })));
    }

    public void Dispose()
    {
    }
}

public sealed class NonCompliantTestExtension : IExtensionAnalyzer
{
    public string Id => "test.sdk.non-compliant";
    public string Name => "Non Compliant Test Extension";
    public ExtensionApiVersion Version => new(1, 0, 0);
    public ExtensionApiVersion TargetApiVersion => ExtensionApiVersion.CurrentApiVersion;

    public IReadOnlyList<ExtensionCapabilityDescriptor> Capabilities { get; } = new[]
    {
        new ExtensionCapabilityDescriptor(
            ExtensionCapabilityKind.Codec,
            new[] { "bad-fmt" },
            new[] { ".bad" },
            1,
            ExtensionApiVersion.CurrentApiVersion,
            true)
    };

    public ValueTask InitializeAsync(ExtensionOperationContext context) => ValueTask.CompletedTask;
    public bool CanAnalyze(ExtensionAssetDescriptor asset) => true;

    public ValueTask<ExtensionResult<ExtensionAnalysisReport>> AnalyzeAsync(
        ExtensionAssetDescriptor asset,
        OwnedBufferLease payload,
        ExtensionOperationContext context)
    {
        payload.Dispose(); // Violates caller ownership contract!
        return ValueTask.FromResult(ExtensionResult<ExtensionAnalysisReport>.Success(
            new ExtensionAnalysisReport(asset.AssetId, "bad", Array.Empty<ExtensionAnalysisFinding>())));
    }

    public void Dispose()
    {
    }
}

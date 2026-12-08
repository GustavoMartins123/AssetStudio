#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio.Extensions;
using Xunit;

namespace AssetStudio.Tests;

public sealed class ExtensionSdkConformanceTests
{
    [Fact]
    public void ApiVersionCompatibility_RejectsIncompatibleMinAndMaxVersionsBeforeExecution()
    {
        var hostApi = new ExtensionApiVersion(1, 0, 0);
        Assert.Equal(hostApi, ExtensionApiVersion.CurrentApiVersion);
        Assert.True(hostApi.IsCompatible(new ExtensionApiVersion(1, 0, 0)));
        Assert.True(hostApi.IsCompatible(new ExtensionApiVersion(1, 0, 0), new ExtensionApiVersion(1, 5, 0)));
        Assert.False(hostApi.IsCompatible(new ExtensionApiVersion(1, 1, 0)));
        Assert.False(hostApi.IsCompatible(new ExtensionApiVersion(2, 0, 0)));
        Assert.False(hostApi.IsCompatible(new ExtensionApiVersion(0, 9, 0), new ExtensionApiVersion(1, 0, 0)));

        using var registry = new ExtensionRegistry(hostApi);
        var probeExtension = new ProbeTrackingAnalyzerExtension("ext.future.api", new ExtensionApiVersion(2, 0, 0));
        ExtensionManifest futureManifest = CreateAnalyzerManifest(
            id: "ext.future.api",
            minApiVersion: "2.0.0",
            priority: 100);

        ExtensionPackageVerificationResult result = registry.RegisterInProcess(
            futureManifest,
            probeExtension,
            requireIntegrityCheck: false);

        Assert.False(result.IsValid);
        Assert.False(result.IsApiCompatible);
        Assert.Contains(result.Diagnostics, d => d.Code == "EXT_API_INCOMPATIBLE");
        Assert.False(registry.TryGetEntry("ext.future.api", out _));
        Assert.Equal(0, probeExtension.InitializeCalls);
        Assert.Equal(0, probeExtension.AnalyzeCalls);
    }

    [Fact]
    public void CapabilityResolution_ResolvesByPriorityThenUserPinThenLexicalIdWithConflictDiagnostics()
    {
        using var registry = new ExtensionRegistry();

        var lowPriority = new ProbeTrackingAnalyzerExtension("ext.alpha", ExtensionApiVersion.CurrentApiVersion);
        var highPriority = new ProbeTrackingAnalyzerExtension("ext.zeta", ExtensionApiVersion.CurrentApiVersion);
        var tieB = new ProbeTrackingAnalyzerExtension("ext.beta", ExtensionApiVersion.CurrentApiVersion);

        Assert.True(registry.RegisterInProcess(CreateAnalyzerManifest("ext.alpha", "1.0.0", priority: 10), lowPriority).IsValid);
        Assert.True(registry.RegisterInProcess(CreateAnalyzerManifest("ext.zeta", "1.0.0", priority: 50), highPriority).IsValid);
        Assert.True(registry.RegisterInProcess(CreateAnalyzerManifest("ext.beta", "1.0.0", priority: 10), tieB).IsValid);

        // 1. Highest priority wins over lexical ID and lower-priority extensions.
        RegisteredExtensionEntry? winner1 = registry.ResolveCapability(
            ExtensionCapabilityKind.Analyzer,
            "custom-fmt",
            out ExtensionConflictResolution? conflict1);

        Assert.NotNull(winner1);
        Assert.Equal("ext.zeta", winner1!.Manifest.Id);
        Assert.NotNull(conflict1);
        Assert.Equal("ext.zeta", conflict1!.SelectedExtensionId);
        Assert.Equal(3, conflict1.CompetingExtensionIds.Count);
        Assert.Equal("EXT_CAPABILITY_CONFLICT", conflict1.Diagnostic.Code);
        Assert.Contains("highest priority", conflict1.ResolutionRule, StringComparison.OrdinalIgnoreCase);

        // 2. Disable highest priority -> tie between ext.alpha (10) and ext.beta (10) -> lexical ID wins (ext.alpha).
        Assert.True(registry.Disable("ext.zeta"));
        RegisteredExtensionEntry? winner2 = registry.ResolveCapability(
            ExtensionCapabilityKind.Analyzer,
            "custom-fmt",
            out ExtensionConflictResolution? conflict2);

        Assert.NotNull(winner2);
        Assert.Equal("ext.alpha", winner2!.Manifest.Id);
        Assert.NotNull(conflict2);
        Assert.Contains("lexical", conflict2!.ResolutionRule, StringComparison.OrdinalIgnoreCase);

        // 3. Explicit user pin breaks priority tie in favor of ext.beta.
        registry.PinExtension(ExtensionCapabilityKind.Analyzer, "custom-fmt", "ext.beta");
        RegisteredExtensionEntry? winner3 = registry.ResolveCapability(
            ExtensionCapabilityKind.Analyzer,
            "custom-fmt",
            out ExtensionConflictResolution? conflict3);

        Assert.NotNull(winner3);
        Assert.Equal("ext.beta", winner3!.Manifest.Id);
        Assert.NotNull(conflict3);
        Assert.Contains("explicit user pin", conflict3!.ResolutionRule, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void OwnedBufferLease_And_OwnedStreamLease_PreventLeaksAndPrematureDisposal()
    {
        // Ref-counted buffer lease: release callback fires exactly once when all handles dispose.
        int releaseCalls = 0;
        byte[] raw = Encoding.UTF8.GetBytes("buffer-ownership-test");
        OwnedBufferLease rootLease = OwnedBufferLease.Wrap(raw, 0, raw.Length, () => Interlocked.Increment(ref releaseCalls));
        OwnedBufferLease childLease = rootLease.AcquireReference();

        Assert.Equal(2, rootLease.ReferenceCount);
        Assert.Equal(raw.Length, childLease.Length);

        // Disposing root handle twice must only decrement once; child handle stays readable.
        rootLease.Dispose();
        rootLease.Dispose();
        Assert.True(rootLease.IsDisposed);
        Assert.Equal(0, releaseCalls);
        Assert.Equal(1, childLease.ReferenceCount);
        Assert.Throws<ObjectDisposedException>(() => _ = rootLease.Memory);
        Assert.Equal("buffer-ownership-test", Encoding.UTF8.GetString(childLease.Span));

        childLease.Dispose();
        Assert.Equal(1, releaseCalls);
        Assert.Equal(0, childLease.ReferenceCount);
        Assert.Throws<ObjectDisposedException>(() => _ = childLease.Span);

        // OwnedStreamLease with LeaveOpen = true does not dispose caller-owned stream.
        using var callerStream = new MemoryStream(raw, writable: false);
        var borrowLease = new OwnedStreamLease(callerStream, leaveOpen: true);
        Assert.Same(callerStream, borrowLease.Stream);
        borrowLease.Dispose();
        Assert.True(borrowLease.IsDisposed);
        Assert.Throws<ObjectDisposedException>(() => _ = borrowLease.Stream);
        Assert.True(callerStream.CanRead);

        // OwnedStreamLease with LeaveOpen = false disposes owned stream exactly once.
        var ownedStream = new MemoryStream(raw, writable: false);
        var ownerLease = new OwnedStreamLease(ownedStream, leaveOpen: false);
        ownerLease.Dispose();
        ownerLease.Dispose();
        Assert.False(ownedStream.CanRead);
    }

    [Fact]
    public void IntegritySha256Verification_RejectsTamperedPackageAndReportsPermissionRisks()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), $"as-ext-integrity-{Guid.NewGuid():N}");
        string pkgDir = Path.Combine(tempRoot, "sample-pkg");
        Directory.CreateDirectory(pkgDir);

        try
        {
            string entryPath = Path.Combine(pkgDir, "plugin.dll");
            byte[] originalBytes = Encoding.UTF8.GetBytes("valid-extension-binary-payload-v1");
            File.WriteAllBytes(entryPath, originalBytes);
            string validSha = ExtensionPackageVerifier.ComputeBytesSha256Hex(originalBytes);

            ExtensionManifest manifest = new()
            {
                SchemaVersion = ExtensionManifest.CurrentSchemaVersion,
                Id = "ext.integrity.sample",
                Name = "Integrity Sample",
                Version = "1.0.0",
                MinApiVersion = "1.0.0",
                EntryAssembly = "plugin.dll",
                EntryType = "Sample.Plugin",
                IsolationMode = ExtensionIsolationMode.TrustedInProcess,
                Capabilities = new[]
                {
                    new ExtensionManifestCapability
                    {
                        CapabilityKind = ExtensionCapabilityKind.Analyzer,
                        FormatIds = new[] { "custom-fmt" },
                        SupportedExtensions = new[] { ".bin" },
                        Priority = 1,
                        ApiVersion = "1.0.0",
                        IsReadOnly = true
                    }
                },
                RequiredPermissions = new[]
                {
                    nameof(ExtensionPermissions.ReadFiles),
                    nameof(ExtensionPermissions.Network),
                    nameof(ExtensionPermissions.NativeInterop)
                },
                Sha256 = validSha,
                Publisher = "Test Publisher",
                LicenseSpdx = "MIT"
            };

            File.WriteAllText(Path.Combine(pkgDir, ExtensionRegistry.ManifestFileName), manifest.ToJson(), Encoding.UTF8);

            // Valid package passes discovery and produces accurate critical risk report.
            using (var validRegistry = new ExtensionRegistry())
            {
                IReadOnlyList<RegisteredExtensionEntry> discovered = validRegistry.DiscoverFromDirectory(tempRoot, requireIntegrityCheck: true);
                Assert.Single(discovered);
                Assert.True(discovered[0].Verification.IsIntegrityValid);

                ExtensionPermissionRiskReport risk = discovered[0].Verification.RiskReport;
                Assert.Equal(ExtensionRiskLevel.Critical, risk.OverallRiskLevel);
                Assert.True(risk.RequiresExplicitUserConsent);
                Assert.Contains(risk.Items, item => item.Permission == nameof(ExtensionPermissions.Network));
                Assert.Contains(risk.Items, item => item.Permission == nameof(ExtensionPermissions.NativeInterop));
            }

            // Tamper with the binary after manifest creation -> SHA-256 verification rejects it before loading.
            File.WriteAllBytes(entryPath, Encoding.UTF8.GetBytes("tampered-extension-binary-payload"));

            using (var tamperedRegistry = new ExtensionRegistry())
            {
                IReadOnlyList<RegisteredExtensionEntry> discovered = tamperedRegistry.DiscoverFromDirectory(tempRoot, requireIntegrityCheck: true);
                Assert.Empty(discovered);
                Assert.Contains(tamperedRegistry.Diagnostics.Snapshot(), d => d.Code == "EXT_INTEGRITY_MISMATCH");
            }
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    [Fact]
    public async Task TrustedInProcess_IsolatesThrowingExtensionAndProtectsExistingWrites()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), $"as-ext-inproc-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);

        try
        {
            string existingFile = Path.Combine(tempRoot, "existing.json");
            File.WriteAllText(existingFile, "ORIGINAL_SAFE_CONTENT", Encoding.UTF8);

            using var registry = new ExtensionRegistry();
            var throwingExt = new ThrowingAnalyzerExtension("ext.faulty");
            var healthyExt = new MetadataSummaryAnalyzerExtension();

            Assert.True(registry.RegisterInProcess(CreateAnalyzerManifest("ext.faulty", "1.0.0", priority: 10), throwingExt).IsValid);
            Assert.True(registry.RegisterInProcess(MetadataSummaryAnalyzerExtension.CreateManifest(), healthyExt).IsValid);

            var context = new ExtensionOperationContext();
            using OwnedBufferLease payload = OwnedBufferLease.CopyFrom(Encoding.UTF8.GetBytes("hello-world"));
            var asset = new ExtensionAssetDescriptor("a1", "demo.bin", "Binary", MetadataSummaryAnalyzerExtension.FormatIdGeneric, payload.Length);

            // Throwing extension is caught and isolated as Faulted.
            ExtensionResult<ExtensionAnalysisReport> faultResult = await registry.ExecuteInProcessAsync<IExtensionAnalyzer, ExtensionAnalysisReport>(
                "ext.faulty",
                (ext, ctx) => ext.AnalyzeAsync(asset, payload, ctx),
                context);

            Assert.Equal(ExtensionOperationStatus.Faulted, faultResult.Status);
            Assert.Contains(faultResult.Diagnostics, d => d.Code == "EXT_INPROCESS_FAULT");

            // Transactional write guard rolls back temp file and preserves existing destination file on exception.
            ExtensionResult<string> writeResult = await registry.ExecuteTransactionalWriteAsync<IExtensionAnalyzer>(
                "ext.faulty",
                tempRoot,
                "existing.json",
                (_, stream, _) =>
                {
                    byte[] partial = Encoding.UTF8.GetBytes("CORRUPT_PARTIAL");
                    stream.Write(partial, 0, partial.Length);
                    throw new InvalidOperationException("Simulated crash mid-write.");
                },
                new ExtensionOperationContext());

            Assert.Equal(ExtensionOperationStatus.Faulted, writeResult.Status);
            Assert.Equal("ORIGINAL_SAFE_CONTENT", File.ReadAllText(existingFile, Encoding.UTF8));
            Assert.Single(Directory.GetFiles(tempRoot)); // No leaked temp files.

            // Healthy extension in the same registry continues working unaffected.
            ExtensionResult<ExtensionAnalysisReport> healthyResult = await registry.ExecuteInProcessAsync<IExtensionAnalyzer, ExtensionAnalysisReport>(
                MetadataSummaryAnalyzerExtension.ExtensionId,
                (ext, ctx) => ext.AnalyzeAsync(asset, payload, ctx),
                new ExtensionOperationContext());

            Assert.True(healthyResult.IsSuccess);
            Assert.NotNull(healthyResult.Value);
            Assert.Equal("a1", healthyResult.Value!.AssetId);
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    [Fact]
    public async Task IsolatedOutOfProcess_EnforcesTimeoutKillsHungChildProcessAndRecoversCleanly()
    {
        var runner = new ProcessJsonRpcExtensionRunner(CreateTestWorkerStartInfo);
        using var registry = new ExtensionRegistry(outOfProcessRunner: runner);

        ExtensionManifest oopManifest = new()
        {
            SchemaVersion = ExtensionManifest.CurrentSchemaVersion,
            Id = "ext.oop.worker",
            Name = "Isolated Worker Test",
            Version = "1.0.0",
            MinApiVersion = "1.0.0",
            EntryAssembly = "worker.dll",
            EntryType = "Worker.Entry",
            IsolationMode = ExtensionIsolationMode.IsolatedOutOfProcess,
            Capabilities = new[]
            {
                new ExtensionManifestCapability
                {
                    CapabilityKind = ExtensionCapabilityKind.Analyzer,
                    FormatIds = new[] { "oop-fmt" },
                    SupportedExtensions = new[] { ".oop" },
                    Priority = 10,
                    ApiVersion = "1.0.0",
                    IsReadOnly = true
                }
            },
            RequiredPermissions = new[] { nameof(ExtensionPermissions.ReadFiles) },
            Publisher = "Test Publisher",
            LicenseSpdx = "MIT"
        };

        Assert.True(registry.RegisterManifest(oopManifest, requireIntegrityCheck: false).IsValid);

        // 1. Hung child process exceeds short timeout -> killed and returns TimedOut cleanly.
        var hangBudget = new ExtensionResourceBudget { Timeout = TimeSpan.FromMilliseconds(300) };
        var hangContext = new ExtensionOperationContext(budget: hangBudget);

        OutOfProcessInvocationResponse hangResponse = await registry.ExecuteOutOfProcessAsync(
            "ext.oop.worker",
            method: "hang",
            payloadJson: "{}",
            hangContext);

        Assert.Equal(ExtensionOperationStatus.TimedOut, hangResponse.Status);
        Assert.True(hangResponse.WasTerminatedForTimeout);
        Assert.Contains(hangResponse.Diagnostics, d => d.Code == "EXT_OOP_TIMEOUT");

        // 2. Crashing child process (non-zero exit) -> Faulted with exit code.
        var crashBudget = new ExtensionResourceBudget { Timeout = TimeSpan.FromSeconds(5) };
        OutOfProcessInvocationResponse crashResponse = await registry.ExecuteOutOfProcessAsync(
            "ext.oop.worker",
            method: "crash",
            payloadJson: "{}",
            new ExtensionOperationContext(budget: crashBudget));

        Assert.Equal(ExtensionOperationStatus.Faulted, crashResponse.Status);
        Assert.Equal(42, crashResponse.ExitCode);

        // 3. Clean recovery: subsequent healthy invocation succeeds in a fresh worker process.
        var okBudget = new ExtensionResourceBudget { Timeout = TimeSpan.FromSeconds(5) };
        OutOfProcessInvocationResponse okResponse = await registry.ExecuteOutOfProcessAsync(
            "ext.oop.worker",
            method: "ok",
            payloadJson: "{\"asset\":\"demo\"}",
            new ExtensionOperationContext(budget: okBudget));

        Assert.Equal(ExtensionOperationStatus.Succeeded, okResponse.Status);
        Assert.Equal(0, okResponse.ExitCode);
        Assert.NotNull(okResponse.PayloadJson);
        Assert.Contains("\"recovered\":true", okResponse.PayloadJson!, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ReferenceSampleExtensions_PassConformanceRunnerAndExecuteViaRegistry()
    {
        var conformance = new ExtensionConformanceRunner();

        using var analyzer = new MetadataSummaryAnalyzerExtension();
        ExtensionManifest analyzerManifest = MetadataSummaryAnalyzerExtension.CreateManifest();
        ExtensionConformanceReport analyzerReport = await conformance.RunAsync(analyzerManifest, analyzer);

        Assert.True(analyzerReport.AllPassed, FormatFailedChecks(analyzerReport));
        Assert.Equal(0, analyzerReport.FailedCount);
        Assert.True(analyzerReport.PassedCount >= 6);

        using var exporter = new JsonManifestAssetExporterExtension();
        ExtensionManifest exporterManifest = JsonManifestAssetExporterExtension.CreateManifest();
        ExtensionConformanceReport exporterReport = await conformance.RunAsync(exporterManifest, exporter);

        Assert.True(exporterReport.AllPassed, FormatFailedChecks(exporterReport));
        Assert.Equal(0, exporterReport.FailedCount);
        Assert.True(exporterReport.PassedCount >= 6);

        // Register both reference extensions into ExtensionRegistry and run end-to-end.
        using var registry = new ExtensionRegistry();
        Assert.True(registry.RegisterInProcess(analyzerManifest, analyzer).IsValid);
        Assert.True(registry.RegisterInProcess(exporterManifest, exporter).IsValid);

        byte[] sampleBytes = Encoding.UTF8.GetBytes("reference-sdk-sample-bytes");
        using OwnedBufferLease lease = OwnedBufferLease.CopyFrom(sampleBytes);
        var descriptor = new ExtensionAssetDescriptor("ref-1", "sample_asset", "Binary", MetadataSummaryAnalyzerExtension.FormatIdGeneric, sampleBytes.Length);

        ExtensionResult<ExtensionAnalysisReport> analyzeRes = await registry.ExecuteInProcessAsync<IExtensionAnalyzer, ExtensionAnalysisReport>(
            MetadataSummaryAnalyzerExtension.ExtensionId,
            (ext, ctx) => ext.AnalyzeAsync(descriptor, lease, ctx),
            new ExtensionOperationContext());

        Assert.True(analyzeRes.IsSuccess);
        Assert.NotNull(analyzeRes.Value);
        Assert.NotEmpty(analyzeRes.Value!.Findings);
        Assert.False(lease.IsDisposed);

        ExtensionResult<ExtensionExportArtifact> exportRes = await registry.ExecuteInProcessAsync<IExtensionAssetExporter, ExtensionExportArtifact>(
            JsonManifestAssetExporterExtension.ExtensionId,
            (ext, ctx) => ext.ExportAsync(
                new ExtensionExportRequest(descriptor, JsonManifestAssetExporterExtension.TargetFormatId, lease, "sample_asset"),
                ctx),
            new ExtensionOperationContext());

        Assert.True(exportRes.IsSuccess);
        Assert.NotNull(exportRes.Value);
        using (exportRes.Value!)
        {
            string jsonText = Encoding.UTF8.GetString(exportRes.Value.Content.Span);
            Assert.Contains("\"assetId\": \"ref-1\"", jsonText, StringComparison.Ordinal);
            Assert.Equal("sample_asset.json", exportRes.Value.RelativeFileName);
        }
    }

    private static ProcessStartInfo CreateTestWorkerStartInfo(OutOfProcessInvocationRequest request)
    {
        if (OperatingSystem.IsWindows())
        {
            string cmdArgs = request.Method switch
            {
                "hang" => "/c ping -n 30 127.0.0.1 >nul",
                "crash" => "/c exit /b 42",
                _ => "/c echo {\"jsonrpc\":\"2.0\",\"id\":1,\"result\":{\"recovered\":true}}"
            };
            return new ProcessStartInfo("cmd.exe", cmdArgs);
        }

        var psi = new ProcessStartInfo("/bin/sh");
        psi.ArgumentList.Add("-c");
        psi.ArgumentList.Add(request.Method switch
        {
            "hang" => "sleep 30",
            "crash" => "exit 42",
            _ => "printf '%s\\n' '{\"jsonrpc\":\"2.0\",\"id\":1,\"result\":{\"recovered\":true}}'"
        });
        return psi;
    }

    private static ExtensionManifest CreateAnalyzerManifest(string id, string minApiVersion, int priority)
    {
        return new ExtensionManifest
        {
            SchemaVersion = ExtensionManifest.CurrentSchemaVersion,
            Id = id,
            Name = $"Test Extension {id}",
            Version = "1.0.0",
            MinApiVersion = minApiVersion,
            EntryAssembly = "test.dll",
            EntryType = "Test.Analyzer",
            IsolationMode = ExtensionIsolationMode.TrustedInProcess,
            Capabilities = new[]
            {
                new ExtensionManifestCapability
                {
                    CapabilityKind = ExtensionCapabilityKind.Analyzer,
                    FormatIds = new[] { "custom-fmt" },
                    SupportedExtensions = new[] { ".bin" },
                    Priority = priority,
                    ApiVersion = minApiVersion,
                    IsReadOnly = true
                }
            },
            RequiredPermissions = new[] { nameof(ExtensionPermissions.ReadFiles) },
            Publisher = "Test Publisher",
            LicenseSpdx = "MIT"
        };
    }

    private static string FormatFailedChecks(ExtensionConformanceReport report)
    {
        var sb = new StringBuilder();
        foreach (ExtensionConformanceCheckResult check in report.Checks)
        {
            if (!check.Passed)
            {
                sb.AppendLine($"{check.CheckName}: {check.Detail}");
            }
        }

        return sb.ToString();
    }

    private sealed class ProbeTrackingAnalyzerExtension : IExtensionAnalyzer
    {
        public int InitializeCalls { get; private set; }
        public int AnalyzeCalls { get; private set; }

        public ProbeTrackingAnalyzerExtension(string id, ExtensionApiVersion targetApiVersion)
        {
            Id = id;
            TargetApiVersion = targetApiVersion;
            Capabilities = new[]
            {
                new ExtensionCapabilityDescriptor(
                    ExtensionCapabilityKind.Analyzer,
                    new[] { "custom-fmt" },
                    new[] { ".bin" },
                    Priority: 0,
                    ApiVersion: targetApiVersion,
                    IsReadOnly: true)
            };
        }

        public string Id { get; }
        public string Name => Id;
        public ExtensionApiVersion Version => new(1, 0, 0);
        public ExtensionApiVersion TargetApiVersion { get; }
        public IReadOnlyList<ExtensionCapabilityDescriptor> Capabilities { get; }

        public ValueTask InitializeAsync(ExtensionOperationContext context)
        {
            InitializeCalls++;
            return ValueTask.CompletedTask;
        }

        public bool CanAnalyze(ExtensionAssetDescriptor asset) => true;

        public ValueTask<ExtensionResult<ExtensionAnalysisReport>> AnalyzeAsync(
            ExtensionAssetDescriptor asset,
            OwnedBufferLease payload,
            ExtensionOperationContext context)
        {
            AnalyzeCalls++;
            return ValueTask.FromResult(ExtensionResult<ExtensionAnalysisReport>.Success(
                new ExtensionAnalysisReport(asset.AssetId, "ok", Array.Empty<ExtensionAnalysisFinding>())));
        }

        public void Dispose()
        {
        }
    }

    private sealed class ThrowingAnalyzerExtension : IExtensionAnalyzer
    {
        public ThrowingAnalyzerExtension(string id)
        {
            Id = id;
            Capabilities = new[]
            {
                new ExtensionCapabilityDescriptor(
                    ExtensionCapabilityKind.Analyzer,
                    new[] { "custom-fmt" },
                    new[] { ".bin" },
                    Priority: 10,
                    ApiVersion: ExtensionApiVersion.CurrentApiVersion,
                    IsReadOnly: true)
            };
        }

        public string Id { get; }
        public string Name => Id;
        public ExtensionApiVersion Version => new(1, 0, 0);
        public ExtensionApiVersion TargetApiVersion => ExtensionApiVersion.CurrentApiVersion;
        public IReadOnlyList<ExtensionCapabilityDescriptor> Capabilities { get; }

        public ValueTask InitializeAsync(ExtensionOperationContext context) => ValueTask.CompletedTask;

        public bool CanAnalyze(ExtensionAssetDescriptor asset) => true;

        public ValueTask<ExtensionResult<ExtensionAnalysisReport>> AnalyzeAsync(
            ExtensionAssetDescriptor asset,
            OwnedBufferLease payload,
            ExtensionOperationContext context)
        {
            throw new InvalidOperationException("Simulated unhandled extension failure.");
        }

        public void Dispose()
        {
        }
    }
}

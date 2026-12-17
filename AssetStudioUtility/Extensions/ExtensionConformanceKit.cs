#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace AssetStudio.Extensions;

/// <summary>
/// Single verification check result produced by <see cref="ExtensionConformanceRunner"/>.
/// </summary>
public sealed record ExtensionConformanceCheckResult(
    string CheckName,
    bool Passed,
    string Detail);

/// <summary>
/// Aggregate conformance report for an <see cref="IAssetStudioExtension"/> implementation.
/// </summary>
public sealed class ExtensionConformanceReport
{
    public ExtensionConformanceReport(string extensionId, IReadOnlyList<ExtensionConformanceCheckResult> checks)
    {
        ExtensionId = extensionId ?? string.Empty;
        Checks = checks ?? Array.Empty<ExtensionConformanceCheckResult>();

        int passed = 0;
        for (int i = 0; i < Checks.Count; i++)
        {
            if (Checks[i].Passed)
            {
                passed++;
            }
        }

        PassedCount = passed;
        FailedCount = Checks.Count - passed;
        AllPassed = FailedCount == 0 && Checks.Count > 0;
    }

    public string ExtensionId { get; }
    public bool AllPassed { get; }
    public int PassedCount { get; }
    public int FailedCount { get; }
    public IReadOnlyList<ExtensionConformanceCheckResult> Checks { get; }
}

/// <summary>
/// Reusable conformance test runner that verifies manifest validity, SemVer API negotiation,
/// capability honesty across all public SDK contracts (including <see cref="IExtensionCodec"/>),
/// cancellation handling, zero buffer/stream leaks, tamper rejection, permission scope enforcement,
/// and out-of-process worker roundtrip &amp; fault/timeout recovery.
/// </summary>
public sealed class ExtensionConformanceRunner
{
    public async Task<ExtensionConformanceReport> RunAsync(
        ExtensionManifest manifest,
        IAssetStudioExtension extension,
        ExtensionApiVersion? hostApiVersion = null,
        string? packageRootDirectory = null,
        bool requireIntegrityCheck = false,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        ArgumentNullException.ThrowIfNull(extension);

        ExtensionApiVersion effectiveHostApi = hostApiVersion ?? ExtensionApiVersion.CurrentApiVersion;
        var checks = new List<ExtensionConformanceCheckResult>(6);

        // 1. Manifest validity & permission risk report
        ExtensionPackageVerificationResult verification = ExtensionPackageVerifier.VerifyManifest(
            manifest,
            effectiveHostApi,
            packageRootDirectory,
            requireIntegrityCheck);

        checks.Add(new ExtensionConformanceCheckResult(
            "ManifestValidity",
            verification.IsValid,
            verification.IsValid
                ? $"Manifest valid; risk={verification.RiskReport.OverallRiskLevel}."
                : $"Manifest invalid: {FormatDiagnostics(verification.Diagnostics)}"));

        // 2. API version declaration & identity consistency
        bool idMatches = string.Equals(manifest.Id, extension.Id, StringComparison.Ordinal);
        bool targetCompatible = verification.ParsedMinApiVersion.HasValue
            && extension.TargetApiVersion.IsCompatible(
                verification.ParsedMinApiVersion.Value,
                verification.ParsedMaxApiVersion)
            && effectiveHostApi.IsCompatible(
                verification.ParsedMinApiVersion.Value,
                verification.ParsedMaxApiVersion);

        checks.Add(new ExtensionConformanceCheckResult(
            "ApiVersionDeclaration",
            idMatches && targetCompatible,
            idMatches && targetCompatible
                ? $"Id '{extension.Id}' and TargetApiVersion {extension.TargetApiVersion} match manifest and host API {effectiveHostApi}."
                : $"IdMatches={idMatches}, TargetApiVersion={extension.TargetApiVersion}, HostApi={effectiveHostApi}."));

        // 3. Capability honesty: declared manifest capabilities must match runtime Capabilities and implemented interfaces
        checks.Add(CheckCapabilityHonesty(manifest, extension));

        // 4. Initialization & cancellation handling
        checks.Add(await CheckInitializationAndCancellationAsync(extension, cancellationToken).ConfigureAwait(false));

        // 5. Stream & buffer ownership (no premature disposal / leaks)
        checks.Add(await CheckBufferAndStreamOwnershipAsync(extension, cancellationToken).ConfigureAwait(false));

        // 6. Exception safety (unsupported / boundary inputs must not corrupt state or throw unhandled exceptions)
        checks.Add(await CheckExceptionSafetyAsync(extension, cancellationToken).ConfigureAwait(false));

        return new ExtensionConformanceReport(extension.Id, checks);
    }

    /// <summary>
    /// Runs an extended conformance suite covering in-process contracts (when provided), SemVer major/minor
    /// negotiation, SHA-256 tamper rejection, manifest permission &amp; path-scope enforcement,
    /// buffer/stream lease leak verification, and optional real out-of-process worker roundtrip.
    /// </summary>
    public async Task<ExtensionConformanceReport> RunFullSuiteAsync(
        ExtensionManifest manifest,
        IAssetStudioExtension? extension = null,
        ExtensionApiVersion? hostApiVersion = null,
        string? packageRootDirectory = null,
        bool requireIntegrityCheck = false,
        IOutOfProcessExtensionRunner? outOfProcessRunner = null,
        bool includeOutOfProcessRoundtrip = true,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        ExtensionApiVersion effectiveHostApi = hostApiVersion ?? ExtensionApiVersion.CurrentApiVersion;
        var checks = new List<ExtensionConformanceCheckResult>(12);

        if (extension is not null)
        {
            ExtensionConformanceReport core = await RunAsync(
                manifest,
                extension,
                effectiveHostApi,
                packageRootDirectory,
                requireIntegrityCheck,
                cancellationToken).ConfigureAwait(false);
            checks.AddRange(core.Checks);
        }
        else
        {
            ExtensionPackageVerificationResult verification = ExtensionPackageVerifier.VerifyManifest(
                manifest,
                effectiveHostApi,
                packageRootDirectory,
                requireIntegrityCheck);
            checks.Add(new ExtensionConformanceCheckResult(
                "ManifestValidity",
                verification.IsValid,
                verification.IsValid
                    ? $"Manifest valid; risk={verification.RiskReport.OverallRiskLevel}."
                    : $"Manifest invalid: {FormatDiagnostics(verification.Diagnostics)}"));
        }

        checks.Add(CheckApiSemVerNegotiation(manifest, effectiveHostApi));
        checks.Add(CheckTamperIntegrityRejection(manifest, packageRootDirectory, effectiveHostApi));
        checks.Add(CheckPermissionScopeEnforcement(manifest));
        checks.Add(CheckLeaseRefCountingIntegrity());

        if (includeOutOfProcessRoundtrip && !string.IsNullOrWhiteSpace(packageRootDirectory))
        {
            IOutOfProcessExtensionRunner effectiveRunner = outOfProcessRunner ?? new ProcessJsonRpcExtensionRunner();
            checks.Add(await CheckOutOfProcessWorkerPingAsync(
                manifest,
                packageRootDirectory,
                effectiveRunner,
                requireIntegrityCheck,
                cancellationToken).ConfigureAwait(false));
            checks.Add(await CheckOutOfProcessContractRoundtripAsync(
                manifest,
                packageRootDirectory,
                effectiveRunner,
                requireIntegrityCheck,
                cancellationToken).ConfigureAwait(false));
        }

        return new ExtensionConformanceReport(extension?.Id ?? manifest.Id, checks);
    }

    /// <summary>
    /// Verifies an <see cref="ExtensionIsolationMode.IsolatedOutOfProcess"/> package without loading
    /// the plugin assembly inside the host process.
    /// </summary>
    public Task<ExtensionConformanceReport> RunOutOfProcessPackageAsync(
        ExtensionManifest manifest,
        string packageRootDirectory,
        IOutOfProcessExtensionRunner? outOfProcessRunner = null,
        ExtensionApiVersion? hostApiVersion = null,
        bool requireIntegrityCheck = true,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        if (string.IsNullOrWhiteSpace(packageRootDirectory))
        {
            throw new ArgumentException("Package root directory is required for out-of-process conformance verification.", nameof(packageRootDirectory));
        }

        return RunFullSuiteAsync(
            manifest,
            extension: null,
            hostApiVersion: hostApiVersion,
            packageRootDirectory: packageRootDirectory,
            requireIntegrityCheck: requireIntegrityCheck,
            outOfProcessRunner: outOfProcessRunner,
            includeOutOfProcessRoundtrip: true,
            cancellationToken: cancellationToken);
    }

    /// <summary>
    /// Verifies that an out-of-process worker runner isolates hung processes via timeout process-tree kill,
    /// isolates crashing worker processes, and recovers immediately on the subsequent healthy invocation.
    /// </summary>
    public async Task<ExtensionConformanceReport> VerifyOutOfProcessResilienceAsync(
        OutOfProcessInvocationRequest hangRequest,
        OutOfProcessInvocationRequest crashRequest,
        OutOfProcessInvocationRequest healthyRequest,
        IOutOfProcessExtensionRunner? runner = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(hangRequest);
        ArgumentNullException.ThrowIfNull(crashRequest);
        ArgumentNullException.ThrowIfNull(healthyRequest);

        IOutOfProcessExtensionRunner effectiveRunner = runner ?? new ProcessJsonRpcExtensionRunner();
        var checks = new List<ExtensionConformanceCheckResult>(3);

        OutOfProcessInvocationResponse hangResp = await effectiveRunner.InvokeAsync(hangRequest, cancellationToken).ConfigureAwait(false);
        bool timeoutOk = hangResp.Status == ExtensionOperationStatus.TimedOut && hangResp.WasTerminatedForTimeout;
        checks.Add(new ExtensionConformanceCheckResult(
            "OutOfProcessTimeoutTermination",
            timeoutOk,
            timeoutOk
                ? "Hung worker process was terminated on timeout with TimedOut status."
                : $"Expected TimedOut + WasTerminatedForTimeout, got Status={hangResp.Status}, Terminated={hangResp.WasTerminatedForTimeout}, Error={hangResp.ErrorMessage}."));

        OutOfProcessInvocationResponse crashResp = await effectiveRunner.InvokeAsync(crashRequest, cancellationToken).ConfigureAwait(false);
        bool crashOk = crashResp.Status == ExtensionOperationStatus.Faulted;
        checks.Add(new ExtensionConformanceCheckResult(
            "OutOfProcessCrashIsolation",
            crashOk,
            crashOk
                ? $"Crashing worker isolated cleanly as Faulted (exitCode={crashResp.ExitCode?.ToString() ?? "n/a"})."
                : $"Expected Faulted status for crashing worker, got {crashResp.Status}."));

        OutOfProcessInvocationResponse healthyResp = await effectiveRunner.InvokeAsync(healthyRequest, cancellationToken).ConfigureAwait(false);
        bool recoveredOk = healthyResp.Status is ExtensionOperationStatus.Succeeded or ExtensionOperationStatus.SucceededWithWarnings;
        checks.Add(new ExtensionConformanceCheckResult(
            "OutOfProcessHostRecovery",
            recoveredOk,
            recoveredOk
                ? "Host recovered cleanly and completed subsequent healthy worker invocation."
                : $"Post-fault healthy invocation failed: Status={healthyResp.Status}, Error={healthyResp.ErrorMessage}."));

        return new ExtensionConformanceReport(healthyRequest.ExtensionId, checks);
    }

    private static ExtensionConformanceCheckResult CheckCapabilityHonesty(
        ExtensionManifest manifest,
        IAssetStudioExtension extension)
    {
        if (extension.Capabilities is null || extension.Capabilities.Count == 0)
        {
            return new ExtensionConformanceCheckResult(
                "CapabilityHonesty",
                false,
                "Extension exposed no runtime Capabilities.");
        }

        var runtimeKinds = new HashSet<ExtensionCapabilityKind>();
        for (int i = 0; i < extension.Capabilities.Count; i++)
        {
            ExtensionCapabilityKind kind = extension.Capabilities[i].CapabilityKind;
            runtimeKinds.Add(kind);
            if (!ImplementsCapabilityInterface(extension, kind))
            {
                return new ExtensionConformanceCheckResult(
                    "CapabilityHonesty",
                    false,
                    $"Extension declares runtime capability '{kind}' but does not implement the corresponding public interface.");
            }
        }

        for (int i = 0; i < manifest.Capabilities.Count; i++)
        {
            ExtensionCapabilityKind declaredKind = manifest.Capabilities[i].CapabilityKind;
            if (!runtimeKinds.Contains(declaredKind))
            {
                return new ExtensionConformanceCheckResult(
                    "CapabilityHonesty",
                    false,
                    $"Manifest declares capability '{declaredKind}' missing from runtime Capabilities.");
            }

            if (!ImplementsCapabilityInterface(extension, declaredKind))
            {
                return new ExtensionConformanceCheckResult(
                    "CapabilityHonesty",
                    false,
                    $"Manifest declares capability '{declaredKind}' without implementing the corresponding public interface.");
            }
        }

        return new ExtensionConformanceCheckResult(
            "CapabilityHonesty",
            true,
            $"All {manifest.Capabilities.Count} declared capability(ies) match implemented public contracts.");
    }

    private static bool ImplementsCapabilityInterface(IAssetStudioExtension extension, ExtensionCapabilityKind kind)
    {
        return kind switch
        {
            ExtensionCapabilityKind.ContainerReader => extension is IExtensionContainerReader,
            ExtensionCapabilityKind.VariantAdapter => extension is IExtensionVariantAdapter,
            ExtensionCapabilityKind.AssetDecoder => extension is IExtensionAssetDecoder,
            ExtensionCapabilityKind.AssetExporter => extension is IExtensionAssetExporter,
            ExtensionCapabilityKind.AssetPreviewer => extension is IExtensionAssetPreviewer,
            ExtensionCapabilityKind.MaterialInterpreter => extension is IExtensionMaterialInterpreter,
            ExtensionCapabilityKind.AssetEditor => extension is IExtensionAssetEditor,
            ExtensionCapabilityKind.Analyzer => extension is IExtensionAnalyzer,
            ExtensionCapabilityKind.Codec => extension is IExtensionCodec,
            _ => false
        };
    }

    private static async Task<ExtensionConformanceCheckResult> CheckInitializationAndCancellationAsync(
        IAssetStudioExtension extension,
        CancellationToken cancellationToken)
    {
        try
        {
            var initContext = new ExtensionOperationContext(cancellationToken);
            await extension.InitializeAsync(initContext).ConfigureAwait(false);

            using var cancelledCts = new CancellationTokenSource();
            cancelledCts.Cancel();
            var cancelledContext = new ExtensionOperationContext(cancelledCts.Token);

            (bool handled, string detail) = await ProbeCancellationAsync(extension, cancelledContext).ConfigureAwait(false);
            return new ExtensionConformanceCheckResult("CancellationHandling", handled, detail);
        }
        catch (Exception ex)
        {
            return new ExtensionConformanceCheckResult(
                "CancellationHandling",
                false,
                $"Unexpected exception during initialization/cancellation probe: {ex.GetType().Name}: {ex.Message}");
        }
    }

    private static async Task<(bool Handled, string Detail)> ProbeCancellationAsync(
        IAssetStudioExtension extension,
        ExtensionOperationContext cancelledContext)
    {
        byte[] sampleBytes = Encoding.UTF8.GetBytes("conformance-probe");
        using OwnedBufferLease bufferLease = OwnedBufferLease.CopyFrom(sampleBytes);
        string formatId = GetPrimaryFormatId(extension);
        var asset = new ExtensionAssetDescriptor("probe-1", "probe.bin", "Binary", formatId, sampleBytes.Length);

        try
        {
            if (extension is IExtensionAnalyzer analyzer)
            {
                ExtensionResult<ExtensionAnalysisReport> res = await analyzer.AnalyzeAsync(asset, bufferLease, cancelledContext).ConfigureAwait(false);
                return res.Status == ExtensionOperationStatus.Cancelled
                    ? (true, "Analyzer returned Cancelled status for cancelled token.")
                    : (false, $"Analyzer returned {res.Status} instead of Cancelled.");
            }

            if (extension is IExtensionAssetExporter exporter)
            {
                var req = new ExtensionExportRequest(asset, formatId, bufferLease, "probe");
                ExtensionResult<ExtensionExportArtifact> res = await exporter.ExportAsync(req, cancelledContext).ConfigureAwait(false);
                res.Value?.Dispose();
                return res.Status == ExtensionOperationStatus.Cancelled
                    ? (true, "Exporter returned Cancelled status for cancelled token.")
                    : (false, $"Exporter returned {res.Status} instead of Cancelled.");
            }

            if (extension is IExtensionContainerReader reader)
            {
                using var ms = new MemoryStream(sampleBytes, writable: false);
                using var streamLease = new OwnedStreamLease(ms, leaveOpen: true);
                ExtensionResult<ExtensionContainerContents> res = await reader.ReadContainerAsync(streamLease, "probe.pkg", cancelledContext).ConfigureAwait(false);
                return res.Status == ExtensionOperationStatus.Cancelled
                    ? (true, "ContainerReader returned Cancelled status for cancelled token.")
                    : (false, $"ContainerReader returned {res.Status} instead of Cancelled.");
            }

            if (extension is IExtensionCodec codec)
            {
                var req = new ExtensionCodecRequest(formatId, null, bufferLease);
                ExtensionResult<ExtensionCodecResult> res = await codec.DecompressAsync(req, cancelledContext).ConfigureAwait(false);
                res.Value?.Dispose();
                return res.Status == ExtensionOperationStatus.Cancelled
                    ? (true, "Codec returned Cancelled status for cancelled token.")
                    : (false, $"Codec returned {res.Status} instead of Cancelled.");
            }

            if (extension is IExtensionAssetDecoder decoder)
            {
                ExtensionResult<ExtensionDecodedAsset> res = await decoder.DecodeAsync(asset, bufferLease, cancelledContext).ConfigureAwait(false);
                res.Value?.Dispose();
                return res.Status == ExtensionOperationStatus.Cancelled
                    ? (true, "AssetDecoder returned Cancelled status for cancelled token.")
                    : (false, $"AssetDecoder returned {res.Status} instead of Cancelled.");
            }

            if (extension is IExtensionVariantAdapter adapter)
            {
                ExtensionResult<ExtensionVariantAdaptation> res = await adapter.AdaptAsync(asset, bufferLease, cancelledContext).ConfigureAwait(false);
                res.Value?.Dispose();
                return res.Status == ExtensionOperationStatus.Cancelled
                    ? (true, "VariantAdapter returned Cancelled status for cancelled token.")
                    : (false, $"VariantAdapter returned {res.Status} instead of Cancelled.");
            }

            if (extension is IExtensionAssetPreviewer previewer)
            {
                ExtensionResult<ExtensionPreviewFrame> res = await previewer.RenderPreviewAsync(asset, bufferLease, cancelledContext).ConfigureAwait(false);
                res.Value?.Dispose();
                return res.Status == ExtensionOperationStatus.Cancelled
                    ? (true, "AssetPreviewer returned Cancelled status for cancelled token.")
                    : (false, $"AssetPreviewer returned {res.Status} instead of Cancelled.");
            }

            if (extension is IExtensionMaterialInterpreter interpreter)
            {
                var mat = new ExtensionMaterialInput(
                    "ProbeMat",
                    "Standard",
                    new Dictionary<string, float>(StringComparer.Ordinal),
                    new Dictionary<string, string>(StringComparer.Ordinal));
                ExtensionResult<ExtensionMaterialDescription> res = await interpreter.InterpretMaterialAsync(mat, cancelledContext).ConfigureAwait(false);
                return res.Status == ExtensionOperationStatus.Cancelled
                    ? (true, "MaterialInterpreter returned Cancelled status for cancelled token.")
                    : (false, $"MaterialInterpreter returned {res.Status} instead of Cancelled.");
            }

            if (extension is IExtensionAssetEditor editor)
            {
                var req = new ExtensionEditRequest(asset, "probe", bufferLease);
                ExtensionResult<ExtensionEditResult> res = await editor.EditAsync(req, cancelledContext).ConfigureAwait(false);
                res.Value?.Dispose();
                return res.Status == ExtensionOperationStatus.Cancelled
                    ? (true, "AssetEditor returned Cancelled status for cancelled token.")
                    : (false, $"AssetEditor returned {res.Status} instead of Cancelled.");
            }

            return (false, "Extension implements no recognized capability contract.");
        }
        catch (OperationCanceledException)
        {
            return (true, "Extension promptly threw OperationCanceledException for cancelled token.");
        }
    }

    private static async Task<ExtensionConformanceCheckResult> CheckBufferAndStreamOwnershipAsync(
        IAssetStudioExtension extension,
        CancellationToken cancellationToken)
    {
        byte[] sampleBytes = Encoding.UTF8.GetBytes("ownership-verification-payload-AAAAAAABBBBBBB");
        int releaseCount = 0;
        using OwnedBufferLease callerLease = OwnedBufferLease.Wrap(sampleBytes, 0, sampleBytes.Length, () => Interlocked.Increment(ref releaseCount));
        string formatId = GetPrimaryFormatId(extension);
        var asset = new ExtensionAssetDescriptor("own-1", "own.bin", "Binary", formatId, sampleBytes.Length);
        var context = new ExtensionOperationContext(cancellationToken);

        try
        {
            if (extension is IExtensionAnalyzer analyzer)
            {
                ExtensionResult<ExtensionAnalysisReport> res = await analyzer.AnalyzeAsync(asset, callerLease, context).ConfigureAwait(false);
                if (!res.IsSuccess)
                {
                    return new ExtensionConformanceCheckResult("BufferAndStreamOwnership", false, $"Analyzer failed on valid input: {res.ErrorMessage}");
                }
            }
            else if (extension is IExtensionAssetExporter exporter)
            {
                var req = new ExtensionExportRequest(asset, formatId, callerLease, "own");
                ExtensionResult<ExtensionExportArtifact> res = await exporter.ExportAsync(req, context).ConfigureAwait(false);
                if (!res.IsSuccess || res.Value is null)
                {
                    return new ExtensionConformanceCheckResult("BufferAndStreamOwnership", false, $"Exporter failed on valid input: {res.ErrorMessage}");
                }

                int outputLen = res.Value.Content.Length;
                res.Value.Dispose();
                if (outputLen <= 0 || !res.Value.Content.IsDisposed || res.Value.Content.ReferenceCount != 0)
                {
                    return new ExtensionConformanceCheckResult("BufferAndStreamOwnership", false, "Exporter returned invalid or leaked OwnedBufferLease.");
                }
            }
            else if (extension is IExtensionContainerReader reader)
            {
                using var ms = new MemoryStream(sampleBytes, writable: false);
                using var streamLease = new OwnedStreamLease(ms, leaveOpen: true);
                _ = await reader.ReadContainerAsync(streamLease, "own.pkg", context).ConfigureAwait(false);
                if (streamLease.IsDisposed || !ms.CanRead)
                {
                    return new ExtensionConformanceCheckResult("BufferAndStreamOwnership", false, "ContainerReader prematurely disposed caller-owned stream.");
                }
            }
            else if (extension is IExtensionCodec codec)
            {
                if (codec.SupportsCompression)
                {
                    var compReq = new ExtensionCodecRequest(formatId, null, callerLease);
                    ExtensionResult<ExtensionCodecResult> compRes = await codec.CompressAsync(compReq, context).ConfigureAwait(false);
                    if (!compRes.IsSuccess || compRes.Value is null)
                    {
                        return new ExtensionConformanceCheckResult("BufferAndStreamOwnership", false, $"Codec CompressAsync failed: {compRes.ErrorMessage}");
                    }

                    using (compRes.Value)
                    {
                        var decReq = new ExtensionCodecRequest(formatId, null, compRes.Value.OutputPayload, sampleBytes.Length);
                        ExtensionResult<ExtensionCodecResult> decRes = await codec.DecompressAsync(decReq, context).ConfigureAwait(false);
                        if (!decRes.IsSuccess || decRes.Value is null)
                        {
                            return new ExtensionConformanceCheckResult("BufferAndStreamOwnership", false, $"Codec DecompressAsync roundtrip failed: {decRes.ErrorMessage}");
                        }

                        bool exactMatch = decRes.Value.OutputPayload.Span.SequenceEqual(sampleBytes);
                        decRes.Value.Dispose();
                        if (!exactMatch || !decRes.Value.OutputPayload.IsDisposed || decRes.Value.OutputPayload.ReferenceCount != 0)
                        {
                            return new ExtensionConformanceCheckResult("BufferAndStreamOwnership", false, "Codec roundtrip bytes mismatched or leaked OwnedBufferLease.");
                        }
                    }

                    if (!compRes.Value.OutputPayload.IsDisposed || compRes.Value.OutputPayload.ReferenceCount != 0)
                    {
                        return new ExtensionConformanceCheckResult("BufferAndStreamOwnership", false, "Codec compressed OwnedBufferLease leaked reference count.");
                    }
                }
            }
            else if (extension is IExtensionMaterialInterpreter interpreter)
            {
                var mat = new ExtensionMaterialInput(
                    "ProbeMat",
                    "Standard",
                    new Dictionary<string, float>(StringComparer.Ordinal) { ["_Metallic"] = 0.5f, ["_Glossiness"] = 0.7f },
                    new Dictionary<string, string>(StringComparer.Ordinal) { ["_MainTex"] = "albedo.png" });
                ExtensionResult<ExtensionMaterialDescription> res = await interpreter.InterpretMaterialAsync(mat, context).ConfigureAwait(false);
                if (!res.IsSuccess || res.Value is null)
                {
                    return new ExtensionConformanceCheckResult("BufferAndStreamOwnership", false, $"MaterialInterpreter failed on Standard material: {res.ErrorMessage}");
                }
            }

            if (callerLease.IsDisposed || Volatile.Read(ref releaseCount) != 0)
            {
                return new ExtensionConformanceCheckResult(
                    "BufferAndStreamOwnership",
                    false,
                    "Extension prematurely disposed caller-owned OwnedBufferLease.");
            }

            return new ExtensionConformanceCheckResult(
                "BufferAndStreamOwnership",
                true,
                "Caller-owned buffer/stream leases remained intact and returned leases disposed cleanly.");
        }
        catch (Exception ex)
        {
            return new ExtensionConformanceCheckResult(
                "BufferAndStreamOwnership",
                false,
                $"Ownership check threw {ex.GetType().Name}: {ex.Message}");
        }
    }

    private static async Task<ExtensionConformanceCheckResult> CheckExceptionSafetyAsync(
        IAssetStudioExtension extension,
        CancellationToken cancellationToken)
    {
        var context = new ExtensionOperationContext(cancellationToken);
        using OwnedBufferLease emptyLease = OwnedBufferLease.Empty();
        var unsupportedAsset = new ExtensionAssetDescriptor("unsupported-1", "unknown.xyz", "Unknown", "__unsupported_format__", 0);

        try
        {
            if (extension is IExtensionAnalyzer analyzer)
            {
                ExtensionResult<ExtensionAnalysisReport> res = await analyzer.AnalyzeAsync(unsupportedAsset, emptyLease, context).ConfigureAwait(false);
                if (res.Status != ExtensionOperationStatus.Unsupported && !res.IsSuccess)
                {
                    return new ExtensionConformanceCheckResult("ExceptionSafety", false, $"Unexpected status {res.Status} on unsupported format.");
                }
            }
            else if (extension is IExtensionAssetExporter exporter)
            {
                var req = new ExtensionExportRequest(unsupportedAsset, "__unsupported_target__", emptyLease, "x");
                ExtensionResult<ExtensionExportArtifact> res = await exporter.ExportAsync(req, context).ConfigureAwait(false);
                res.Value?.Dispose();
                if (res.Status != ExtensionOperationStatus.Unsupported)
                {
                    return new ExtensionConformanceCheckResult("ExceptionSafety", false, $"Exporter returned {res.Status} instead of Unsupported.");
                }
            }
            else if (extension is IExtensionCodec codec)
            {
                var req = new ExtensionCodecRequest("__unsupported_codec__", -1, emptyLease);
                ExtensionResult<ExtensionCodecResult> res = await codec.DecompressAsync(req, context).ConfigureAwait(false);
                res.Value?.Dispose();
                if (res.Status != ExtensionOperationStatus.Unsupported && res.Status != ExtensionOperationStatus.Failed)
                {
                    return new ExtensionConformanceCheckResult("ExceptionSafety", false, $"Codec returned {res.Status} on unsupported codec.");
                }
            }
            else if (extension is IExtensionContainerReader reader)
            {
                using var ms = new MemoryStream(Encoding.ASCII.GetBytes("NOPE"), writable: false);
                using var lease = new OwnedStreamLease(ms, leaveOpen: true);
                ExtensionResult<ExtensionContainerContents> res = await reader.ReadContainerAsync(lease, "unknown.bin", context).ConfigureAwait(false);
                if (res.Status != ExtensionOperationStatus.Unsupported && res.Status != ExtensionOperationStatus.Failed)
                {
                    return new ExtensionConformanceCheckResult("ExceptionSafety", false, $"ContainerReader returned {res.Status} on invalid magic.");
                }
            }
            else if (extension is IExtensionMaterialInterpreter interpreter)
            {
                var unsupportedMat = new ExtensionMaterialInput(
                    "Unknown",
                    "__Unsupported_Shader__",
                    new Dictionary<string, float>(StringComparer.Ordinal),
                    new Dictionary<string, string>(StringComparer.Ordinal));
                ExtensionResult<ExtensionMaterialDescription> res = await interpreter.InterpretMaterialAsync(unsupportedMat, context).ConfigureAwait(false);
                if (res.Status != ExtensionOperationStatus.Unsupported && !res.IsSuccess)
                {
                    return new ExtensionConformanceCheckResult("ExceptionSafety", false, $"MaterialInterpreter returned {res.Status} on unsupported shader.");
                }
            }

            return new ExtensionConformanceCheckResult(
                "ExceptionSafety",
                true,
                "Extension handled boundary/unsupported inputs cleanly without unhandled exceptions.");
        }
        catch (Exception ex)
        {
            return new ExtensionConformanceCheckResult(
                "ExceptionSafety",
                false,
                $"Extension leaked unhandled {ex.GetType().Name}: {ex.Message}");
        }
    }

    private static ExtensionConformanceCheckResult CheckApiSemVerNegotiation(
        ExtensionManifest manifest,
        ExtensionApiVersion hostApi)
    {
        if (!ExtensionApiVersion.TryParse(manifest.MinApiVersion, out ExtensionApiVersion minApi))
        {
            return new ExtensionConformanceCheckResult("ApiSemVerNegotiation", false, $"Invalid MinApiVersion '{manifest.MinApiVersion}'.");
        }

        ExtensionApiVersion? maxApi = null;
        if (!string.IsNullOrWhiteSpace(manifest.MaxApiVersion))
        {
            if (!ExtensionApiVersion.TryParse(manifest.MaxApiVersion, out ExtensionApiVersion parsedMax))
            {
                return new ExtensionConformanceCheckResult("ApiSemVerNegotiation", false, $"Invalid MaxApiVersion '{manifest.MaxApiVersion}'.");
            }

            maxApi = parsedMax;
        }

        bool hostAccepted = hostApi.IsCompatible(minApi, maxApi);
        var nextMajorHost = new ExtensionApiVersion(minApi.Major + 1, 0, 0);
        bool majorRejected = !nextMajorHost.IsCompatible(minApi, maxApi);
        var minorBumpHost = new ExtensionApiVersion(minApi.Major, minApi.Minor + 1, 0);
        bool minorHandled = maxApi.HasValue
            ? minorBumpHost.IsCompatible(minApi, maxApi) == (minorBumpHost <= maxApi.Value)
            : minorBumpHost.IsCompatible(minApi, null);

        bool passed = hostAccepted && majorRejected && minorHandled;
        return new ExtensionConformanceCheckResult(
            "ApiSemVerNegotiation",
            passed,
            passed
                ? $"SemVer negotiation verified (host={hostApi}, min={minApi}, max={maxApi?.ToString() ?? "unbounded"}, major {nextMajorHost.Major} rejected)."
                : $"SemVer negotiation failed (hostAccepted={hostAccepted}, majorRejected={majorRejected}, minorHandled={minorHandled}).");
    }

    private static ExtensionConformanceCheckResult CheckTamperIntegrityRejection(
        ExtensionManifest manifest,
        string? packageRootDirectory,
        ExtensionApiVersion hostApi)
    {
        if (string.IsNullOrWhiteSpace(manifest.Sha256) || string.IsNullOrWhiteSpace(packageRootDirectory))
        {
            // Verify synthetic tamper detection on an isolated temp copy even when no package dir was passed.
            string tempDir = Path.Combine(Path.GetTempPath(), $"as-conf-tamper-{Guid.NewGuid():N}");
            try
            {
                Directory.CreateDirectory(tempDir);
                string dummyFile = Path.Combine(tempDir, "entry.dll");
                byte[] original = Encoding.UTF8.GetBytes("original-bytes");
                string sha = ExtensionPackageVerifier.ComputeBytesSha256Hex(original);
                File.WriteAllBytes(dummyFile, Encoding.UTF8.GetBytes("tampered-bytes"));

                var synthetic = new ExtensionManifest
                {
                    SchemaVersion = ExtensionManifest.CurrentSchemaVersion,
                    Id = manifest.Id,
                    Name = manifest.Name,
                    Version = manifest.Version,
                    MinApiVersion = manifest.MinApiVersion,
                    MaxApiVersion = manifest.MaxApiVersion,
                    EntryAssembly = "entry.dll",
                    EntryType = manifest.EntryType,
                    IsolationMode = manifest.IsolationMode,
                    Capabilities = manifest.Capabilities,
                    RequiredPermissions = manifest.RequiredPermissions,
                    Sha256 = sha,
                    Publisher = manifest.Publisher,
                    LicenseSpdx = manifest.LicenseSpdx
                };

                ExtensionPackageVerificationResult res = ExtensionPackageVerifier.VerifyManifest(synthetic, hostApi, tempDir, requireIntegrityCheck: true);
                bool rejected = !res.IsValid && !res.IsIntegrityValid;
                return new ExtensionConformanceCheckResult(
                    "TamperIntegrityRejection",
                    rejected,
                    rejected
                        ? "SHA-256 tamper verification rejected mutated assembly before load."
                        : "SHA-256 verifier failed to reject mutated assembly.");
            }
            finally
            {
                try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true); } catch { }
            }
        }

        string tempStage = Path.Combine(Path.GetTempPath(), $"as-conf-tamper-{Guid.NewGuid():N}");
        try
        {
            Directory.CreateDirectory(tempStage);
            if (!SafePathValidator.TryResolveSafeOutputPath(tempStage, manifest.EntryAssembly, out string stagedEntry, out _))
            {
                return new ExtensionConformanceCheckResult("TamperIntegrityRejection", false, "EntryAssembly path is invalid.");
            }

            string? stagedParent = Path.GetDirectoryName(stagedEntry);
            if (!string.IsNullOrEmpty(stagedParent))
            {
                Directory.CreateDirectory(stagedParent);
            }

            File.WriteAllBytes(stagedEntry, Encoding.UTF8.GetBytes("tampered-conformance-probe-payload"));
            ExtensionPackageVerificationResult res = ExtensionPackageVerifier.VerifyManifest(manifest, hostApi, tempStage, requireIntegrityCheck: true);
            bool rejected = !res.IsValid && !res.IsIntegrityValid;
            return new ExtensionConformanceCheckResult(
                "TamperIntegrityRejection",
                rejected,
                rejected
                    ? "Mutated package entry binary rejected with SHA-256 mismatch before load."
                    : "Tampered entry binary was unexpectedly accepted.");
        }
        finally
        {
            try { if (Directory.Exists(tempStage)) Directory.Delete(tempStage, recursive: true); } catch { }
        }
    }

    private static ExtensionConformanceCheckResult CheckPermissionScopeEnforcement(ExtensionManifest manifest)
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), $"as-conf-scope-{Guid.NewGuid():N}");
        bool traversalDenied = !ExtensionPackageVerifier.VerifyScopedWritePath(manifest, tempRoot, "../escape.txt", out _, out ExtensionDiagnostic? travDiag);
        bool missingPermDenied = true;
        if (!manifest.HasPermission(ExtensionPermissions.WriteOutputFiles))
        {
            missingPermDenied = !ExtensionPackageVerifier.VerifyScopedWritePath(manifest, tempRoot, "ok.txt", out _, out ExtensionDiagnostic? permDiag)
                && string.Equals(permDiag?.Code, "EXT_PERMISSION_DENIED", StringComparison.Ordinal);
        }

        bool passed = traversalDenied && missingPermDenied;
        return new ExtensionConformanceCheckResult(
            "PermissionScopeEnforcement",
            passed,
            passed
                ? $"Manifest permission & traversal guard active (traversalCode={travDiag?.Code ?? "denied"})."
                : $"Permission enforcement check failed (traversalDenied={traversalDenied}, missingPermDenied={missingPermDenied}).");
    }

    private static ExtensionConformanceCheckResult CheckLeaseRefCountingIntegrity()
    {
        int released = 0;
        byte[] data = Encoding.UTF8.GetBytes("lease-leak-check");
        OwnedBufferLease root = OwnedBufferLease.Wrap(data, 0, data.Length, () => Interlocked.Increment(ref released));
        OwnedBufferLease clone = root.AcquireReference();
        root.Dispose();
        bool stillAlive = released == 0 && clone.ReferenceCount == 1;
        clone.Dispose();
        bool fullyReleased = released == 1 && clone.ReferenceCount == 0 && root.IsDisposed && clone.IsDisposed;

        using var backingStream = new MemoryStream(data, writable: false);
        var streamLease = new OwnedStreamLease(backingStream, leaveOpen: true);
        streamLease.Dispose();
        bool leaveOpenOk = streamLease.IsDisposed && backingStream.CanRead;

        bool passed = stillAlive && fullyReleased && leaveOpenOk;
        return new ExtensionConformanceCheckResult(
            "BufferAndStreamLeakVerification",
            passed,
            passed
                ? "Zero buffer/stream leaks verified (refcount lifecycle and LeaveOpen guard passed)."
                : $"Lease verification failed (stillAlive={stillAlive}, fullyReleased={fullyReleased}, leaveOpenOk={leaveOpenOk}).");
    }

    private static async Task<ExtensionConformanceCheckResult> CheckOutOfProcessWorkerPingAsync(
        ExtensionManifest manifest,
        string packageRootDirectory,
        IOutOfProcessExtensionRunner runner,
        bool requireIntegrityCheck,
        CancellationToken cancellationToken)
    {
        if (!SafePathValidator.TryResolveSafeOutputPath(packageRootDirectory, manifest.EntryAssembly, out string resolvedEntry, out string? pathErr))
        {
            return new ExtensionConformanceCheckResult("OutOfProcessWorkerHealthPing", false, $"Invalid EntryAssembly path: {pathErr}");
        }

        var request = new OutOfProcessInvocationRequest(
            manifest.Id,
            resolvedEntry,
            manifest.EntryType,
            "health.ping",
            "{}",
            new ExtensionResourceBudget { Timeout = TimeSpan.FromSeconds(15) })
        {
            PackageRootDirectory = packageRootDirectory,
            ManifestJson = manifest.ToJson(),
            ExpectedSha256 = string.IsNullOrWhiteSpace(manifest.Sha256) ? null : manifest.Sha256,
            RequireIntegrityCheck = requireIntegrityCheck
        };

        OutOfProcessInvocationResponse resp = await runner.InvokeAsync(request, cancellationToken).ConfigureAwait(false);
        bool ok = resp.Status is ExtensionOperationStatus.Succeeded or ExtensionOperationStatus.SucceededWithWarnings;
        return new ExtensionConformanceCheckResult(
            "OutOfProcessWorkerHealthPing",
            ok,
            ok
                ? "Out-of-process worker loaded verified package and responded cleanly to health.ping."
                : $"Out-of-process health.ping failed: Status={resp.Status}, Error={resp.ErrorMessage}.");
    }

    private static async Task<ExtensionConformanceCheckResult> CheckOutOfProcessContractRoundtripAsync(
        ExtensionManifest manifest,
        string packageRootDirectory,
        IOutOfProcessExtensionRunner runner,
        bool requireIntegrityCheck,
        CancellationToken cancellationToken)
    {
        if (manifest.Capabilities is null || manifest.Capabilities.Count == 0)
        {
            return new ExtensionConformanceCheckResult("OutOfProcessContractRoundtrip", false, "Manifest declares no capabilities.");
        }

        if (!SafePathValidator.TryResolveSafeOutputPath(packageRootDirectory, manifest.EntryAssembly, out string resolvedEntry, out string? pathErr))
        {
            return new ExtensionConformanceCheckResult("OutOfProcessContractRoundtrip", false, $"Invalid EntryAssembly path: {pathErr}");
        }

        ExtensionManifestCapability cap = manifest.Capabilities[0];
        string primaryFormat = cap.FormatIds is { Count: > 0 } ? cap.FormatIds[0] : "generic-asset";
        (string method, string payloadJson) = BuildRoundtripProbePayload(cap.CapabilityKind, primaryFormat);

        var request = new OutOfProcessInvocationRequest(
            manifest.Id,
            resolvedEntry,
            manifest.EntryType,
            method,
            payloadJson,
            new ExtensionResourceBudget { Timeout = TimeSpan.FromSeconds(15) })
        {
            PackageRootDirectory = packageRootDirectory,
            ManifestJson = manifest.ToJson(),
            ExpectedSha256 = string.IsNullOrWhiteSpace(manifest.Sha256) ? null : manifest.Sha256,
            RequireIntegrityCheck = requireIntegrityCheck
        };

        OutOfProcessInvocationResponse resp = await runner.InvokeAsync(request, cancellationToken).ConfigureAwait(false);
        bool ok = resp.Status is ExtensionOperationStatus.Succeeded or ExtensionOperationStatus.SucceededWithWarnings or ExtensionOperationStatus.Unsupported;
        return new ExtensionConformanceCheckResult(
            "OutOfProcessContractRoundtrip",
            ok,
            ok
                ? $"Out-of-process '{method}' roundtrip completed cleanly with status {resp.Status}."
                : $"Out-of-process '{method}' roundtrip failed: Status={resp.Status}, Error={resp.ErrorMessage}.");
    }

    private static (string Method, string PayloadJson) BuildRoundtripProbePayload(ExtensionCapabilityKind kind, string primaryFormat)
    {
        byte[] sampleBytes = Encoding.UTF8.GetBytes("conformance-roundtrip-payload");
        string sampleBase64 = Convert.ToBase64String(sampleBytes);

        return kind switch
        {
            ExtensionCapabilityKind.ContainerReader => (
                "container.read",
                JsonSerializer.Serialize(new
                {
                    sourceName = "conformance.asarc",
                    inputBase64 = Convert.ToBase64String(SimpleArchiveContainerReaderExtension.BuildSampleArchive(
                        new[] { ("probe.txt", sampleBytes, "text") }))
                })),
            ExtensionCapabilityKind.Codec => (
                "codec.compress",
                JsonSerializer.Serialize(new
                {
                    codecId = primaryFormat,
                    inputBase64 = sampleBase64
                })),
            ExtensionCapabilityKind.AssetExporter => (
                "exporter.export",
                JsonSerializer.Serialize(new
                {
                    asset = new { assetId = "conf-1", name = "conf.bin", assetKind = "Binary", formatId = primaryFormat, byteLength = sampleBytes.Length },
                    targetFormatId = primaryFormat,
                    suggestedFileName = "conf",
                    inputBase64 = sampleBase64
                })),
            ExtensionCapabilityKind.MaterialInterpreter => (
                "material.interpret",
                JsonSerializer.Serialize(new
                {
                    materialName = "ConformanceMat",
                    shaderName = "Standard",
                    floatProperties = new Dictionary<string, float> { ["_Metallic"] = 0.25f, ["_Glossiness"] = 0.75f },
                    textureSlots = new Dictionary<string, string> { ["_MainTex"] = "albedo.png" }
                })),
            ExtensionCapabilityKind.AssetDecoder => (
                "decoder.decode",
                JsonSerializer.Serialize(new
                {
                    asset = new { assetId = "conf-1", name = "conf.bin", assetKind = "Binary", formatId = primaryFormat, byteLength = sampleBytes.Length },
                    inputBase64 = sampleBase64
                })),
            ExtensionCapabilityKind.AssetPreviewer => (
                "previewer.render",
                JsonSerializer.Serialize(new
                {
                    asset = new { assetId = "conf-1", name = "conf.bin", assetKind = "Binary", formatId = primaryFormat, byteLength = sampleBytes.Length },
                    inputBase64 = sampleBase64
                })),
            ExtensionCapabilityKind.VariantAdapter => (
                "variant.adapt",
                JsonSerializer.Serialize(new
                {
                    asset = new { assetId = "conf-1", name = "conf.bin", assetKind = "Binary", formatId = primaryFormat, byteLength = sampleBytes.Length },
                    inputBase64 = sampleBase64
                })),
            ExtensionCapabilityKind.AssetEditor => (
                "editor.edit",
                JsonSerializer.Serialize(new
                {
                    asset = new { assetId = "conf-1", name = "conf.bin", assetKind = "Binary", formatId = primaryFormat, byteLength = sampleBytes.Length },
                    operationKind = "noop",
                    inputBase64 = sampleBase64
                })),
            _ => (
                "analyzer.analyze",
                JsonSerializer.Serialize(new
                {
                    asset = new { assetId = "conf-1", name = "conf.bin", assetKind = "Binary", formatId = primaryFormat, byteLength = sampleBytes.Length },
                    inputBase64 = sampleBase64
                }))
        };
    }

    private static string GetPrimaryFormatId(IAssetStudioExtension extension)
    {
        for (int i = 0; i < extension.Capabilities.Count; i++)
        {
            IReadOnlyList<string> formats = extension.Capabilities[i].FormatIds;
            if (formats.Count > 0 && !string.IsNullOrWhiteSpace(formats[0]))
            {
                return formats[0];
            }
        }

        return "generic-asset";
    }

    private static string FormatDiagnostics(IReadOnlyList<ExtensionDiagnostic> diagnostics)
    {
        if (diagnostics.Count == 0)
        {
            return "no details";
        }

        var parts = new string[diagnostics.Count];
        for (int i = 0; i < diagnostics.Count; i++)
        {
            parts[i] = $"{diagnostics[i].Code}: {diagnostics[i].Message}";
        }

        return string.Join("; ", parts);
    }
}

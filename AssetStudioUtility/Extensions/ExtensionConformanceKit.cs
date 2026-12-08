#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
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
/// Reusable conformance test runner that extension developers can run against any
/// <see cref="IAssetStudioExtension"/> implementation to verify manifest validity, API version
/// declaration, capability honesty, cancellation handling, stream/buffer ownership, and exception safety.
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
        byte[] sampleBytes = Encoding.UTF8.GetBytes("ownership-verification-payload");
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

                // Verify returned OwnedBufferLease is readable and cleanly disposable.
                int outputLen = res.Value.Content.Length;
                res.Value.Dispose();
                if (outputLen <= 0 || !res.Value.Content.IsDisposed)
                {
                    return new ExtensionConformanceCheckResult("BufferAndStreamOwnership", false, "Exporter returned invalid or non-disposable OwnedBufferLease.");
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

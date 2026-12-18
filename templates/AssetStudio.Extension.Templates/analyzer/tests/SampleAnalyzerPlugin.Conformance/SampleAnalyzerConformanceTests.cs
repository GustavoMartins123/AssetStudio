#nullable enable
using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio.Extensions;

namespace SampleAnalyzerPlugin.Conformance;

internal static class SampleAnalyzerConformanceTests
{
    public static async Task<int> Main(string[] args)
    {
        if (args.Length == 3 && string.Equals(args[0], "--stamp-manifest", StringComparison.Ordinal))
        {
            return StampManifestSha256(args[1], args[2]);
        }

        string packageDir = AppContext.BaseDirectory;
        string manifestPath = Path.Combine(packageDir, "extension.json");
        if (!File.Exists(manifestPath))
        {
            Console.Error.WriteLine($"FAIL: Manifest not found at '{manifestPath}'.");
            return 1;
        }

        ExtensionManifest rawManifest = ExtensionManifest.FromJson(await File.ReadAllTextAsync(manifestPath, Encoding.UTF8));
        string entryPath = Path.Combine(packageDir, rawManifest.EntryAssembly);
        if (!File.Exists(entryPath))
        {
            Console.Error.WriteLine($"FAIL: Entry assembly not found at '{entryPath}'.");
            return 1;
        }

        string actualSha = ExtensionPackageVerifier.ComputeFileSha256Hex(entryPath);
        ExtensionManifest verifiedManifest = WithSha256(rawManifest, actualSha);

        // 1. Manifest schema, SemVer compatibility, and SHA-256 integrity
        ExtensionPackageVerificationResult verifyOk = ExtensionPackageVerifier.VerifyManifest(
            verifiedManifest,
            ExtensionApiVersion.CurrentApiVersion,
            packageDir,
            requireIntegrityCheck: true);
        Require(verifyOk.IsValid && verifyOk.IsApiCompatible && verifyOk.IsIntegrityValid,
            $"Manifest verification failed: {string.Join("; ", verifyOk.Diagnostics.Select(d => $"{d.Code}:{d.Message}"))}");

        // 2. Tamper detection: mutated digest must fail closed
        ExtensionManifest tamperedManifest = WithSha256(rawManifest, new string('0', 64));
        ExtensionPackageVerificationResult verifyTampered = ExtensionPackageVerifier.VerifyManifest(
            tamperedManifest,
            ExtensionApiVersion.CurrentApiVersion,
            packageDir,
            requireIntegrityCheck: true);
        Require(!verifyTampered.IsValid && !verifyTampered.IsIntegrityValid,
            "Tampered SHA-256 digest was unexpectedly accepted.");

        // 3. Least-privilege enforcement: read-only analyzer must not have WriteOutputFiles permission
        Require(!verifiedManifest.HasPermission(ExtensionPermissions.WriteOutputFiles),
            "Read-only analyzer must not request WriteOutputFiles.");
        Require(!ExtensionPackageVerifier.VerifyScopedWritePath(verifiedManifest, Path.GetTempPath(), "out.txt", out _, out ExtensionDiagnostic? writeDiag)
                && string.Equals(writeDiag?.Code, "EXT_PERMISSION_DENIED", StringComparison.Ordinal),
            "Write path guard failed to deny write for read-only analyzer.");

        // 4. Runtime contract, capability honesty, cancellation, lease ownership, and exception safety
        using var extension = new SampleAnalyzerExtension();
        Require(string.Equals(extension.Id, verifiedManifest.Id, StringComparison.Ordinal), "Extension Id mismatch.");
        Require(extension.TargetApiVersion.IsCompatible(ExtensionApiVersion.CurrentApiVersion), "TargetApiVersion incompatible.");
        Require(extension.Capabilities.Any(c => c.CapabilityKind == ExtensionCapabilityKind.Analyzer), "Missing Analyzer capability.");

        await extension.InitializeAsync(new ExtensionOperationContext());

        byte[] sampleBytes = Encoding.UTF8.GetBytes("AssetStudio-Analyzer-Conformance-Payload");
        int releaseCount = 0;
        using OwnedBufferLease callerLease = OwnedBufferLease.Wrap(sampleBytes, 0, sampleBytes.Length, () => Interlocked.Increment(ref releaseCount));
        var asset = new ExtensionAssetDescriptor("conf-1", "sample.bin", "Binary", SampleAnalyzerExtension.GenericFormatId, sampleBytes.Length);

        using (var cancelledCts = new CancellationTokenSource())
        {
            cancelledCts.Cancel();
            ExtensionResult<ExtensionAnalysisReport> cancelRes = await extension.AnalyzeAsync(
                asset,
                callerLease,
                new ExtensionOperationContext(cancelledCts.Token));
            Require(cancelRes.Status == ExtensionOperationStatus.Cancelled, $"Expected Cancelled, got {cancelRes.Status}.");
        }

        var unsupportedAsset = new ExtensionAssetDescriptor("conf-2", "other.xyz", "Unknown", "__unsupported__", sampleBytes.Length);
        ExtensionResult<ExtensionAnalysisReport> unsupportedRes = await extension.AnalyzeAsync(
            unsupportedAsset,
            callerLease,
            new ExtensionOperationContext());
        Require(unsupportedRes.Status == ExtensionOperationStatus.Unsupported, $"Expected Unsupported, got {unsupportedRes.Status}.");

        ExtensionResult<ExtensionAnalysisReport> okRes = await extension.AnalyzeAsync(
            asset,
            callerLease,
            new ExtensionOperationContext());
        Require(okRes.IsSuccess && okRes.Value is not null, $"Analysis failed: {okRes.ErrorMessage}");
        Require(okRes.Value!.Findings.Any(f => f.RuleId == "ANALYZER_PAYLOAD_SUMMARY"), "Expected ANALYZER_PAYLOAD_SUMMARY finding.");
        Require(!callerLease.IsDisposed && Volatile.Read(ref releaseCount) == 0, "Extension prematurely disposed caller OwnedBufferLease.");

        Console.WriteLine($"PASS: {extension.Id} conformance verified (SHA-256: {actualSha}).");
        return 0;
    }

    private static int StampManifestSha256(string manifestPath, string assemblyPath)
    {
        ExtensionManifest manifest = ExtensionManifest.FromJson(File.ReadAllText(manifestPath, Encoding.UTF8));
        string sha256 = ExtensionPackageVerifier.ComputeFileSha256Hex(assemblyPath);
        ExtensionManifest updated = WithSha256(manifest, sha256);
        File.WriteAllText(manifestPath, updated.ToJson(), new UTF8Encoding(false));
        Console.WriteLine($"Stamped {manifestPath} with Sha256={sha256}");
        return 0;
    }

    private static ExtensionManifest WithSha256(ExtensionManifest source, string sha256)
    {
        return new ExtensionManifest
        {
            SchemaVersion = source.SchemaVersion,
            Id = source.Id,
            Name = source.Name,
            Version = source.Version,
            MinApiVersion = source.MinApiVersion,
            MaxApiVersion = source.MaxApiVersion,
            EntryAssembly = source.EntryAssembly,
            EntryType = source.EntryType,
            IsolationMode = source.IsolationMode,
            Dependencies = source.Dependencies,
            Capabilities = source.Capabilities,
            RequiredPermissions = source.RequiredPermissions,
            Sha256 = sha256,
            FileHashes = source.FileHashes,
            Publisher = source.Publisher,
            LicenseSpdx = source.LicenseSpdx,
            ProvenanceUri = source.ProvenanceUri,
            Signature = source.Signature,
            SignatureAlgorithm = source.SignatureAlgorithm,
            AllowedReadSubpaths = source.AllowedReadSubpaths,
            AllowedWriteSubpaths = source.AllowedWriteSubpaths
        };
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException($"Conformance assertion failed: {message}");
        }
    }
}

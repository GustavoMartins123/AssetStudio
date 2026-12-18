#nullable enable
using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio.Extensions;

namespace SampleExporterPlugin.Conformance;

internal static class SampleExporterConformanceTests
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

        // 1. Manifest validity, SemVer negotiation, SHA-256 verification, and tamper rejection
        ExtensionPackageVerificationResult verifyOk = ExtensionPackageVerifier.VerifyManifest(
            verifiedManifest,
            ExtensionApiVersion.CurrentApiVersion,
            packageDir,
            requireIntegrityCheck: true);
        Require(verifyOk.IsValid && verifyOk.IsApiCompatible && verifyOk.IsIntegrityValid,
            $"Manifest verification failed: {string.Join("; ", verifyOk.Diagnostics.Select(d => $"{d.Code}:{d.Message}"))}");

        ExtensionPackageVerificationResult verifyTampered = ExtensionPackageVerifier.VerifyManifest(
            WithSha256(rawManifest, new string('f', 64)),
            ExtensionApiVersion.CurrentApiVersion,
            packageDir,
            requireIntegrityCheck: true);
        Require(!verifyTampered.IsValid && !verifyTampered.IsIntegrityValid,
            "Tampered SHA-256 digest was unexpectedly accepted.");

        // 2. Least-privilege permissions & path traversal guard
        Require(verifiedManifest.HasPermission(ExtensionPermissions.ReadFiles), "Expected ReadFiles permission.");
        Require(verifiedManifest.HasPermission(ExtensionPermissions.WriteOutputFiles), "Expected WriteOutputFiles permission.");
        Require(!verifiedManifest.HasPermission(ExtensionPermissions.Network), "Exporter must not request Network.");
        Require(!verifiedManifest.HasPermission(ExtensionPermissions.NativeInterop), "Exporter must not request NativeInterop.");
        Require(!ExtensionPackageVerifier.VerifyScopedWritePath(verifiedManifest, Path.GetTempPath(), "../escape.json", out _, out ExtensionDiagnostic? travDiag)
                && string.Equals(travDiag?.Code, "EXT_PATH_TRAVERSAL_DENIED", StringComparison.Ordinal),
            "Scoped write guard failed to block path traversal.");

        // 3. Dual contract runtime verification (IExtensionAssetExporter + IExtensionContainerReader)
        using var extension = new SampleExporterExtension();
        Require(string.Equals(extension.Id, verifiedManifest.Id, StringComparison.Ordinal), "Extension Id mismatch.");
        Require(extension.Capabilities.Any(c => c.CapabilityKind == ExtensionCapabilityKind.AssetExporter), "Missing AssetExporter capability.");
        Require(extension.Capabilities.Any(c => c.CapabilityKind == ExtensionCapabilityKind.ContainerReader), "Missing ContainerReader capability.");

        await extension.InitializeAsync(new ExtensionOperationContext());

        byte[] sampleBytes = Encoding.UTF8.GetBytes("AssetStudio-Exporter-Conformance-Payload");
        int releaseCount = 0;
        using OwnedBufferLease callerLease = OwnedBufferLease.Wrap(sampleBytes, 0, sampleBytes.Length, () => Interlocked.Increment(ref releaseCount));
        var asset = new ExtensionAssetDescriptor("exp-1", "hero.bin", "Binary", "generic-asset", sampleBytes.Length);

        // Exporter cancellation, unsupported target, happy path, and returned lease disposal
        using (var cancelledCts = new CancellationTokenSource())
        {
            cancelledCts.Cancel();
            ExtensionResult<ExtensionExportArtifact> cancelExport = await extension.ExportAsync(
                new ExtensionExportRequest(asset, SampleExporterExtension.TargetFormatId, callerLease, "hero"),
                new ExtensionOperationContext(cancelledCts.Token));
            Require(cancelExport.Status == ExtensionOperationStatus.Cancelled, $"Expected Cancelled export, got {cancelExport.Status}.");
        }

        ExtensionResult<ExtensionExportArtifact> unsupportedExport = await extension.ExportAsync(
            new ExtensionExportRequest(asset, "__unsupported__", callerLease, "hero"),
            new ExtensionOperationContext());
        Require(unsupportedExport.Status == ExtensionOperationStatus.Unsupported, $"Expected Unsupported export, got {unsupportedExport.Status}.");

        ExtensionResult<ExtensionExportArtifact> okExport = await extension.ExportAsync(
            new ExtensionExportRequest(asset, SampleExporterExtension.TargetFormatId, callerLease, "hero"),
            new ExtensionOperationContext());
        Require(okExport.IsSuccess && okExport.Value is not null, $"Export failed: {okExport.ErrorMessage}");
        using (ExtensionExportArtifact artifact = okExport.Value!)
        {
            string json = Encoding.UTF8.GetString(artifact.Content.Span);
            Require(json.Contains("\"assetId\": \"exp-1\"", StringComparison.Ordinal), "Export JSON missing assetId.");
            Require(string.Equals(artifact.RelativeFileName, "hero.json", StringComparison.Ordinal), $"Unexpected file name '{artifact.RelativeFileName}'.");
        }
        Require(okExport.Value!.Content.IsDisposed && okExport.Value.Content.ReferenceCount == 0, "Export artifact lease leaked.");
        Require(!callerLease.IsDisposed && Volatile.Read(ref releaseCount) == 0, "Exporter prematurely disposed caller OwnedBufferLease.");

        // Container reader cancellation, invalid magic, happy path, and caller stream LeaveOpen preservation
        byte[] archiveBytes = SampleExporterExtension.BuildSampleContainer(new[]
        {
            ("textures/albedo.tex", Encoding.UTF8.GetBytes("TEX_BYTES"), "texture"),
            ("data/manifest.txt", Encoding.UTF8.GetBytes("TXT_BYTES"), "text")
        });

        Require(extension.CanRead(archiveBytes.AsSpan(0, 4), "sample.spak"), "CanRead rejected valid SPAK header.");
        Require(!extension.CanRead(Encoding.ASCII.GetBytes("NOPE"), "bad.bin"), "CanRead accepted invalid header.");

        using (var invalidMs = new MemoryStream(Encoding.ASCII.GetBytes("NOPE_INVALID_CONTAINER"), writable: false))
        using (var invalidLease = new OwnedStreamLease(invalidMs, leaveOpen: true))
        {
            ExtensionResult<ExtensionContainerContents> badContainer = await extension.ReadContainerAsync(
                invalidLease,
                "invalid.bin",
                new ExtensionOperationContext());
            Require(badContainer.Status == ExtensionOperationStatus.Unsupported, $"Expected Unsupported for invalid magic, got {badContainer.Status}.");
            Require(invalidMs.CanRead && !invalidLease.IsDisposed, "ContainerReader prematurely disposed caller stream.");
        }

        using (var archiveMs = new MemoryStream(archiveBytes, writable: false))
        using (var archiveLease = new OwnedStreamLease(archiveMs, leaveOpen: true))
        {
            using (var cancelledCts = new CancellationTokenSource())
            {
                cancelledCts.Cancel();
                ExtensionResult<ExtensionContainerContents> cancelRead = await extension.ReadContainerAsync(
                    archiveLease,
                    "sample.spak",
                    new ExtensionOperationContext(cancelledCts.Token));
                Require(cancelRead.Status == ExtensionOperationStatus.Cancelled, $"Expected Cancelled container read, got {cancelRead.Status}.");
            }

            ExtensionResult<ExtensionContainerContents> okRead = await extension.ReadContainerAsync(
                archiveLease,
                "sample.spak",
                new ExtensionOperationContext());
            Require(okRead.IsSuccess && okRead.Value is not null, $"Container read failed: {okRead.ErrorMessage}");
            Require(okRead.Value!.Entries.Count == 2, $"Expected 2 container entries, got {okRead.Value.Entries.Count}.");
            Require(okRead.Value.Entries[0].RelativePath == "textures/albedo.tex", "Unexpected first container entry.");
            Require(okRead.Value.Entries[1].RelativePath == "data/manifest.txt", "Unexpected second container entry.");
            Require(archiveMs.CanRead && !archiveLease.IsDisposed, "ContainerReader prematurely disposed caller stream.");
        }

        Console.WriteLine($"PASS: {extension.Id} exporter + container conformance verified (SHA-256: {actualSha}).");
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

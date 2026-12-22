# AssetStudio.Sdk

Zero-dependency public .NET 11 contracts and manifest verification APIs for building external AssetStudio extensions.

## What Is Included

- **Versioned API Negotiation**: `ExtensionApiVersion` (`CurrentApiVersion = 1.0.0`) and `ExtensionApiCompatibility` for semantic-version compatibility checks before plugin code is loaded.
- **Extension Contracts** (`AssetStudio.Extensions`):
  - `IAssetStudioExtension` (root lifecycle contract)
  - `IExtensionAnalyzer` (read-only asset inspection and diagnostics)
  - `IExtensionAssetExporter` (custom export artifacts)
  - `IExtensionContainerReader` (custom container/archive readers)
  - `IExtensionCodec` (block/stream compression and decompression codecs)
  - `IExtensionMaterialInterpreter` (shader/material normalization)
  - `IExtensionAssetDecoder`, `IExtensionVariantAdapter`, `IExtensionAssetPreviewer`, `IExtensionAssetEditor`
- **Explicit Ownership Leases**: Reference-counted `OwnedBufferLease` and `OwnedStreamLease` (`LeaveOpen` guard) to prevent premature disposal and buffer leaks across host/plugin boundaries.
- **Manifest & Integrity Verification**: `ExtensionManifest`, `ExtensionPermissions`, `ExtensionIsolationMode`, and `ExtensionPackageVerifier` (schema validation, package-wide SHA-256 verification, scoped filesystem path validation, and user risk reports).

## Referencing AssetStudio.Sdk

Build a local package from the repository root:

```bash
dotnet pack AssetStudio.Sdk/AssetStudio.Sdk.csproj -c Release -o ./nupkgs
```

Reference `AssetStudio.Sdk` from an external extension project with `ExcludeAssets="runtime"` so the plugin binds to the host's shared `AssetStudio.Sdk` assembly at runtime:

```xml
<ItemGroup>
  <PackageReference Include="AssetStudio.Sdk" Version="0.26.0" ExcludeAssets="runtime" />
</ItemGroup>
```

## Minimal Extension Example

```csharp
using System.Collections.Generic;
using System.Threading.Tasks;
using AssetStudio.Extensions;

public sealed class SampleAnalyzerExtension : IExtensionAnalyzer
{
    public string Id => "example.assetstudio.analyzer";
    public string Name => "Sample Analyzer";
    public ExtensionApiVersion Version => new(1, 0, 0);
    public ExtensionApiVersion TargetApiVersion => ExtensionApiVersion.CurrentApiVersion;
    public IReadOnlyList<ExtensionCapabilityDescriptor> Capabilities { get; } = new[]
    {
        new ExtensionCapabilityDescriptor(
            ExtensionCapabilityKind.Analyzer,
            new[] { "generic-asset" },
            new[] { ".bin" },
            Priority: 10,
            ApiVersion: ExtensionApiVersion.CurrentApiVersion,
            IsReadOnly: true)
    };

    public ValueTask InitializeAsync(ExtensionOperationContext context) => ValueTask.CompletedTask;
    public bool CanAnalyze(ExtensionAssetDescriptor asset) => asset is not null;

    public ValueTask<ExtensionResult<ExtensionAnalysisReport>> AnalyzeAsync(
        ExtensionAssetDescriptor asset,
        OwnedBufferLease payload,
        ExtensionOperationContext context)
    {
        if (context.CancellationToken.IsCancellationRequested)
        {
            return ValueTask.FromResult(ExtensionResult<ExtensionAnalysisReport>.Cancelled());
        }

        var finding = new ExtensionAnalysisFinding(
            "PAYLOAD_SIZE",
            ExtensionDiagnosticSeverity.Info,
            $"Asset '{asset.Name}' contains {payload.Length} byte(s).");
        var report = new ExtensionAnalysisReport(asset.AssetId, "Analysis complete.", new[] { finding });
        return ValueTask.FromResult(ExtensionResult<ExtensionAnalysisReport>.Success(report));
    }

    public void Dispose() { }
}
```

## Manifest & Security Model

Every extension package ships an `extension.json` manifest next to its entry assembly declaring:

- `MinApiVersion` / optional `MaxApiVersion`
- `IsolationMode`: `IsolatedOutOfProcess` (recommended; runs inside an isolated child OS worker process) or `TrustedInProcess` (requires explicit user consent bound to assembly SHA-256)
- `RequiredPermissions`: least-privilege subset of `ReadFiles`, `WriteOutputFiles`, `Network`, `NativeInterop`
- `Sha256` (and optional `FileHashes`): 64-character lowercase hexadecimal SHA-256 digests verified prior to assembly load

## Starter Templates & Full Guide

- Extension templates (`assetstudio-analyzer` and `assetstudio-exporter`): `templates/AssetStudio.Extension.Templates/`
- Full developer documentation: `docs/SDK.md`

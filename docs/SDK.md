# AssetStudio Extension SDK Guide

This guide describes how to build, verify, package, and run external extensions against the public `AssetStudio.Sdk` contracts on .NET 11.

## Overview and Versioned Public Contracts

`AssetStudio.Sdk` (`AssetStudio.Sdk/AssetStudio.Sdk.csproj`) is a standalone, zero-dependency .NET 11 library defining the public contracts in the `AssetStudio.Extensions` namespace. It carries no NuGet or project dependencies and ships complete XML documentation (`AssetStudio.Sdk.xml`) inside its NuGet package.

### Semantic Version Negotiation

Host-to-extension compatibility is negotiated before any plugin assembly is loaded using `ExtensionApiVersion` and `ExtensionApiCompatibility.IsCompatible`:

- Current host SDK API version: `ExtensionApiVersion.CurrentApiVersion` (`1.0.0`).
- Major versions must match exactly (`host.Major == minApi.Major`).
- The host version must satisfy `host >= minApi`.
- When `MaxApiVersion` is declared in `extension.json`, the host version must also satisfy `host <= maxApi`.
- Incompatible extensions are rejected with diagnostic `EXT_API_INCOMPATIBLE` before `AssemblyLoadContext` creation or type activation.

### Public Capability Contracts

Every extension implements `IAssetStudioExtension` (providing `Id`, `Name`, `Version`, `TargetApiVersion`, `Capabilities`, `InitializeAsync`, and `Dispose`) plus one or more capability interfaces:

| Capability Kind | Interface | Primary Purpose |
| --- | --- | --- |
| `Analyzer` | `IExtensionAnalyzer` | Read-only inspection emitting `ExtensionAnalysisReport` findings. |
| `AssetExporter` | `IExtensionAssetExporter` | Export assets into owned `ExtensionExportArtifact` payloads. |
| `ContainerReader` | `IExtensionContainerReader` | Enumerate entries from custom binary archives via `OwnedStreamLease`. |
| `Codec` | `IExtensionCodec` | Compress and decompress block or stream payloads (bridged into `BlockCompressionRegistry`). |
| `MaterialInterpreter` | `IExtensionMaterialInterpreter` | Normalize custom shader properties into `ExtensionMaterialDescription`. |
| `AssetDecoder` | `IExtensionAssetDecoder` | Decode specialized asset payloads into `ExtensionDecodedAsset`. |
| `VariantAdapter` | `IExtensionVariantAdapter` | Normalize format variants before decoding. |
| `AssetPreviewer` | `IExtensionAssetPreviewer` | Render preview frames (`ExtensionPreviewFrame`). |
| `AssetEditor` | `IExtensionAssetEditor` | Produce controlled payload edits (`ExtensionEditResult`). |

### Resource Ownership and Operation Context

- **`OwnedBufferLease`**: Reference-counted byte buffer lease (`Wrap`, `CopyFrom`, `Empty`, `AcquireReference`). Extensions must never dispose caller-owned input leases; callers own and dispose returned output leases.
- **`OwnedStreamLease`**: Stream wrapper with a `LeaveOpen` guard. Container readers must never dispose caller-owned streams.
- **`ExtensionOperationContext`**: Supplies `CancellationToken`, `IProgress<ExtensionProgress>`, `ExtensionDiagnosticSink`, `Parameters`, and `ExtensionResourceBudget` (default 30-second timeout; `MaxMemoryBytes`, `MaxOutputBytes`, and `MaxOpenFiles` default to `0` = unbounded unless configured by the caller; `ScopedOutputRoot` bounds write targets).
- **`ExtensionResult<T>`**: Uniform envelope capturing `Succeeded`, `SucceededWithWarnings`, `Unsupported`, `Cancelled`, `TimedOut`, `Failed`, or `Faulted`.

## Packing and Referencing `AssetStudio.Sdk` Locally

Create a local NuGet package from the repository root:

```bash
dotnet pack AssetStudio.Sdk/AssetStudio.Sdk.csproj -c Release -o ./local-feed
```

The package version automatically synchronizes with the repository release version (for example, `AssetStudio.Sdk.0.26.1.nupkg`) while keeping locked-mode restores clean.

Configure a local feed in your extension repository (`nuget.config`):

```xml
<?xml version="1.0" encoding="utf-8"?>
<configuration>
  <packageSources>
    <add key="assetstudio-local" value="./local-feed" />
  </packageSources>
</configuration>
```

Reference `AssetStudio.Sdk` from your extension `.csproj` with `ExcludeAssets="runtime"` so the plugin binds to the host's shared `AssetStudio.Sdk` assembly at runtime (preserving exact interface type identity in both in-process and out-of-process hosts):

```xml
<ItemGroup>
  <PackageReference Include="AssetStudio.Sdk" Version="0.26.1" ExcludeAssets="runtime" />
</ItemGroup>
```

Standalone test executables that instantiate the plugin outside the AssetStudio host should reference `AssetStudio.Sdk` normally (without `ExcludeAssets="runtime"`) so `AssetStudio.Sdk.dll` is available in their runtime output directory.

## Using the Extension Project Templates

Two starter templates are provided under `templates/AssetStudio.Extension.Templates/`:

- **`assetstudio-analyzer`**: Read-only `IExtensionAnalyzer` plugin requesting only `ReadFiles`, with `SampleAnalyzerExtension.cs`, `extension.json`, and a self-contained conformance runner.
- **`assetstudio-exporter`**: Dual-capability `IExtensionAssetExporter` and `IExtensionContainerReader` plugin requesting `ReadFiles` and `WriteOutputFiles`, with `SampleExporterExtension.cs`, `extension.json`, and a self-contained conformance runner.

Pack and install the template pack locally:

```bash
dotnet pack templates/AssetStudio.Extension.Templates/AssetStudio.Extension.Templates.csproj -c Release -o ./local-feed
dotnet new install ./local-feed/AssetStudio.Extension.Templates.0.26.1.nupkg
```

Create a new extension project:

```bash
dotnet new assetstudio-analyzer -n Acme.AssetAudit --PluginId acme.asset.audit --Publisher "Acme Tools"
dotnet new assetstudio-exporter -n Acme.PackExport --PluginId acme.pack.export --Publisher "Acme Tools"
```

Supported template options:

- `-n <Name>`: Project, assembly, and namespace name.
- `--PluginId <id>`: Lowercase extension identifier (ASCII letters, digits, `.`, `-`, `_`).
- `--Publisher <name>`: Publisher string written to `extension.json`.
- `--SdkVersion <version>`: `AssetStudio.Sdk` package version (default `0.26.1`).
- `--IsolationMode <IsolatedOutOfProcess|TrustedInProcess>`: Isolation mode in `extension.json` (default `IsolatedOutOfProcess`).

To uninstall the template pack later:

```bash
dotnet new uninstall AssetStudio.Extension.Templates
```

## Manifest Format, Permissions, and SHA-256 Integrity

Every extension package directory must contain an `extension.json` file (`ExtensionRegistry.ManifestFileName`) alongside its entry assembly:

```json
{
  "SchemaVersion": 1,
  "Id": "example.assetstudio.analyzer",
  "Name": "SampleAnalyzerPlugin",
  "Version": "1.0.0",
  "MinApiVersion": "1.0.0",
  "MaxApiVersion": "1.99.99",
  "EntryAssembly": "SampleAnalyzerPlugin.dll",
  "EntryType": "SampleAnalyzerPlugin.SampleAnalyzerExtension",
  "IsolationMode": "IsolatedOutOfProcess",
  "Dependencies": [],
  "Capabilities": [
    {
      "CapabilityKind": "Analyzer",
      "FormatIds": ["generic-asset", "binary", "text"],
      "SupportedExtensions": [".bin", ".dat", ".txt", ".json"],
      "Priority": 10,
      "ApiVersion": "1.0.0",
      "IsReadOnly": true,
      "Description": "Computes payload SHA-256 digest and byte statistics."
    }
  ],
  "RequiredPermissions": ["ReadFiles"],
  "Sha256": "<64-char-lowercase-hex-sha256-of-EntryAssembly>",
  "Publisher": "Example Publisher",
  "LicenseSpdx": "MIT"
}
```

### Least-Privilege Permissions and Scoped Paths

Request only the `ExtensionPermissions` flags required by your capabilities:

| Permission | Purpose | Risk Classification |
| --- | --- | --- |
| `ReadFiles` | Read host-provided asset or package inputs. | `Low` |
| `WriteOutputFiles` | Write exported/edited files inside `ScopedOutputRoot`. | `Medium` |
| `Network` | Network access (requires explicit user consent). | `High` (out-of-process) / `Critical` (in-process) |
| `NativeInterop` | Load unmanaged native libraries (requires explicit user consent). | `High` (out-of-process) / `Critical` (in-process) |

`ExtensionPackageVerifier.VerifyScopedWritePath` and `VerifyScopedReadPath` enforce canonical root containment, block path traversal (`..`, rooted paths, control characters, Windows reserved device names, symlink escapes), and optionally restrict paths further via `AllowedWriteSubpaths` and `AllowedReadSubpaths`. Violations fail closed with `EXT_PERMISSION_DENIED`, `EXT_PATH_TRAVERSAL_DENIED`, or `EXT_SUBPATH_DENIED`.

### Computing and Verifying SHA-256 Digests

Before distributing or loading a package with integrity checking enabled (`requireIntegrityCheck: true`), compute the lowercase 64-character SHA-256 hex digest of `EntryAssembly` and record it in `Sha256` (and optionally any companion files in `FileHashes`):

- Using the template conformance executable:
  ```bash
  dotnet run --project tests/MyPlugin.Conformance -- --stamp-manifest bin/Release/net11.0/extension.json bin/Release/net11.0/MyPlugin.dll
  ```
- Using PowerShell:
  ```powershell
  (Get-FileHash -Algorithm SHA256 .\bin\Release\net11.0\MyPlugin.dll).Hash.ToLowerInvariant()
  ```
- Using Linux/macOS:
  ```bash
  sha256sum bin/Release/net11.0/MyPlugin.dll
  ```

Both the host (`ExtensionPackageVerifier.VerifyManifest`) and the out-of-process worker (`CliPluginWorkerHost`) verify SHA-256 digests in constant time before loading any plugin bytes. Mutated binaries or companion files in `FileHashes` are rejected with `EXT_INTEGRITY_MISMATCH`.

## Out-of-Process Worker Isolation and Security Boundaries

### Security Model

- **`IsolatedOutOfProcess` (Recommended)**: Executes the extension inside a separate child OS process via `ProcessJsonRpcExtensionRunner` (`AssetStudio.CLI plugin-worker --jsonrpc-stdio`). Plugin crashes, hangs, or unhandled exceptions are contained to the child process.
- **`TrustedInProcess`**: Loads the plugin into a collectible `PluginAssemblyLoadContext` inside the host address space. **Managed `AssemblyLoadContext` is a dependency and unloading mechanism only, not a security sandbox.** `PluginRuntimeManager` refuses to load in-process plugins until explicit user consent is granted, and consent is bound to `(pluginId, entryAssemblySha256)` so modifying a DLL invalidates prior consent.

### Execution Lifecycle, Timeouts, and Recovery

When `PluginRuntimeManager` or `ExtensionRegistry` invokes an `IsolatedOutOfProcess` plugin through `ProcessJsonRpcExtensionRunner`:

1. The runner spawns `AssetStudio.CLI plugin-worker --jsonrpc-stdio` and transmits a versioned JSON-RPC 2.0 envelope defined by `ExtensionWorkerProtocol` (`CurrentProtocolVersion = 1`; the optional `protocolVersion` field is omitted-compatible for legacy envelopes and values `< 1` or `> CurrentProtocolVersion` are rejected via `ExtensionWorkerProtocol.TryValidateProtocolVersion`). Large binary payloads are transferred via temporary file-backed streaming paths rather than large in-memory Base64 strings, and temporary staging files are deleted automatically.
2. Inside the worker, `CliPluginWorkerHost` re-reads `extension.json`, verifies schema, SemVer compatibility, package-wide SHA-256 digests, and manifest capability/permission allowlists before reading assembly bytes into a collectible `AssemblyLoadContext`.
3. `ExtensionResourceBudget.Timeout` enforces a wall-clock deadline; hung workers are terminated via process-tree kill and return `ExtensionOperationStatus.TimedOut` (`EXT_OOP_TIMEOUT`).
4. Non-zero worker exits (`EXT_OOP_NONZERO_EXIT`) and unhandled plugin exceptions (`EXT_OOP_WORKER_FAULT`) return `ExtensionOperationStatus.Faulted` while keeping the host process healthy.
5. Subsequent invocations launch a fresh worker process and recover immediately. Per-extension circuit breaking (`OutOfProcessRunnerOptions.CircuitBreakerFailureThreshold`, default `5`, and `CircuitBreakerCooldown`, default `10s`) contains repeated crash loops (`EXT_OOP_CIRCUIT_OPEN`) and tracks health via `OutOfProcessWorkerTelemetry`.

## Running Conformance Tests and CLI Verification

### 1. Standalone Template Conformance Runner

Each template includes a zero-extra-dependency conformance runner exercising manifest verification, tamper rejection, capability honesty, cancellation, lease ownership, unsupported-input safety, and happy-path contract execution:

```bash
dotnet build -c Release
dotnet run --project tests/MyPlugin.Conformance -c Release
```

### 2. Host Conformance Suite (`ExtensionConformanceRunner`)

From a .NET host or test project referencing `AssetStudioUtility`, run the full in-process and out-of-process conformance suite:

```csharp
var runner = new ExtensionConformanceRunner();
ExtensionManifest manifest = ExtensionManifest.FromJson(File.ReadAllText(Path.Combine(packageDir, "extension.json")));
ExtensionConformanceReport report = await runner.RunOutOfProcessPackageAsync(
    manifest,
    packageDir,
    requireIntegrityCheck: true);
```

`RunFullSuiteAsync` validates manifest schema, SemVer negotiation, SHA-256 tamper rejection, permission scope and path traversal guards, reference-counted lease disposal, out-of-process worker `health.ping`, and contract roundtrips. `VerifyOutOfProcessResilienceAsync` validates hang timeout termination, crash isolation, and post-fault recovery.

### 3. CLI Plugin Verification and Invocation

Use `AssetStudio.CLI plugins` to inspect, verify, test conformance, and invoke packaged extensions directly:

```bash
AssetStudio.CLI plugins list --dir ./my-plugins --format json
AssetStudio.CLI plugins verify ./my-plugins/my-analyzer --conformance --isolated --format json
AssetStudio.CLI plugins conformance ./my-plugins/my-analyzer --isolated --format json
AssetStudio.CLI plugins invoke example.assetstudio.analyzer --method analyzer.analyze --input sample.bin --isolated --dir ./my-plugins --format json
```

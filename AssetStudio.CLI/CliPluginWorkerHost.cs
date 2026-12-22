#nullable enable
using System;
using System.Buffers;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio.Editing;
using AssetStudio.Extensions;

namespace AssetStudio.CLI;

/// <summary>
/// Out-of-process JSON-RPC 2.0 over stdio worker host for executing <see cref="IAssetStudioExtension"/>
/// packages inside an isolated child OS process (<c>AssetStudio.CLI plugin-worker --jsonrpc-stdio</c>).
/// </summary>
public static class CliPluginWorkerHost
{
    public static void PrintHelp(TextWriter writer)
    {
        writer.WriteLine("AssetStudio.CLI plugin-worker - Isolated out-of-process extension worker host");
        writer.WriteLine("Usage:");
        writer.WriteLine("  AssetStudio.CLI plugin-worker --jsonrpc-stdio");
        writer.WriteLine();
        writer.WriteLine("Reads a JSON-RPC 2.0 invocation envelope from stdin, verifies manifest/SHA-256");
        writer.WriteLine("integrity and permissions before loading the plugin in a collectible AssemblyLoadContext,");
        writer.WriteLine("executes the requested SDK contract, and writes a JSON-RPC 2.0 response to stdout.");
    }

    public static int Run(
        string[] args,
        TextReader stdin,
        TextWriter stdout,
        TextWriter stderr,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(stdin);
        ArgumentNullException.ThrowIfNull(stdout);
        ArgumentNullException.ThrowIfNull(stderr);
        args ??= Array.Empty<string>();

        bool jsonRpcStdio = false;
        for (int i = 0; i < args.Length; i++)
        {
            string arg = args[i];
            if (string.Equals(arg, "--jsonrpc-stdio", StringComparison.Ordinal))
            {
                jsonRpcStdio = true;
            }
            else if (string.Equals(arg, "--help", StringComparison.OrdinalIgnoreCase)
                     || string.Equals(arg, "-h", StringComparison.OrdinalIgnoreCase))
            {
                PrintHelp(stdout);
                return CliRunner.ExitSuccess;
            }
            else
            {
                stderr.WriteLine($"Error: unknown option '{arg}' for 'plugin-worker'.");
                return CliRunner.ExitInvalidArguments;
            }
        }

        if (!jsonRpcStdio)
        {
            stderr.WriteLine("Error: 'plugin-worker' requires --jsonrpc-stdio.");
            return CliRunner.ExitInvalidArguments;
        }

        // Isolate stdout framing from any accidental Console.WriteLine emitted by plugin code.
        TextWriter originalConsoleOut = Console.Out;
        bool redirectedConsole = ReferenceEquals(stdout, originalConsoleOut);
        if (redirectedConsole)
        {
            Console.SetOut(stderr);
        }

        try
        {
            return RunAsync(stdin, stdout, cancellationToken).GetAwaiter().GetResult();
        }
        finally
        {
            if (redirectedConsole)
            {
                Console.SetOut(originalConsoleOut);
            }
        }
    }

    private static async Task<int> RunAsync(TextReader stdin, TextWriter rpcStdout, CancellationToken cancellationToken)
    {
        string? rawLine = await stdin.ReadLineAsync(cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(rawLine))
        {
            await WriteRpcErrorAsync(rpcStdout, null, null, -32600, "Empty JSON-RPC request.", "EXT_OOP_EMPTY_REQUEST", ExtensionOperationStatus.Failed, null, null).ConfigureAwait(false);
            return CliRunner.ExitSuccess;
        }

        JsonElement requestId = default;
        bool hasId = false;
        string? responseJsonFile = null;

        try
        {
            ExtensionWorkerRequestEnvelope? requestEnvelope = JsonSerializer.Deserialize<ExtensionWorkerRequestEnvelope>(
                rawLine,
                ExtensionWorkerProtocol.SerializerOptions);
            if (requestEnvelope is null)
            {
                await WriteRpcErrorAsync(rpcStdout, null, null, -32600, "Empty JSON-RPC request.", "EXT_OOP_EMPTY_REQUEST", ExtensionOperationStatus.Failed, null, null).ConfigureAwait(false);
                return CliRunner.ExitSuccess;
            }

            if (requestEnvelope.Id.HasValue)
            {
                requestId = requestEnvelope.Id.Value;
                hasId = true;
            }

            if (!string.Equals(requestEnvelope.JsonRpc, ExtensionWorkerProtocol.JsonRpcVersion, StringComparison.Ordinal))
            {
                await WriteRpcErrorAsync(rpcStdout, null, hasId ? requestId : null, -32600, $"Invalid JSON-RPC version; expected '{ExtensionWorkerProtocol.JsonRpcVersion}'.", "EXT_OOP_PROTOCOL", ExtensionOperationStatus.Failed, null, null).ConfigureAwait(false);
                return CliRunner.ExitSuccess;
            }

            if (!ExtensionWorkerProtocol.TryValidateProtocolVersion(requestEnvelope.ProtocolVersion, out string? versionError))
            {
                await WriteRpcErrorAsync(rpcStdout, null, hasId ? requestId : null, -32600, versionError!, "EXT_OOP_UNSUPPORTED_PROTOCOL_VERSION", ExtensionOperationStatus.Failed, null, null).ConfigureAwait(false);
                return CliRunner.ExitSuccess;
            }

            string method = requestEnvelope.Method;
            if (string.IsNullOrWhiteSpace(method))
            {
                await WriteRpcErrorAsync(rpcStdout, null, hasId ? requestId : null, -32600, "Missing JSON-RPC method.", "EXT_OOP_METHOD_MISSING", ExtensionOperationStatus.Failed, null, null).ConfigureAwait(false);
                return CliRunner.ExitSuccess;
            }

            ExtensionWorkerRequestParams? rpcParams = requestEnvelope.Params;
            if (rpcParams is null)
            {
                await WriteRpcErrorAsync(rpcStdout, null, hasId ? requestId : null, -32602, "Missing JSON-RPC params object.", "EXT_OOP_PARAMS_MISSING", ExtensionOperationStatus.Failed, null, null).ConfigureAwait(false);
                return CliRunner.ExitSuccess;
            }

            string extensionId = rpcParams.ExtensionId ?? string.Empty;
            string entryAssembly = rpcParams.EntryAssembly ?? string.Empty;
            string entryType = rpcParams.EntryType ?? string.Empty;
            string? packageRootDirectory = rpcParams.PackageRootDirectory;
            string? manifestJson = rpcParams.ManifestJson;
            string? expectedSha256 = rpcParams.ExpectedSha256;
            bool requireIntegrityCheck = rpcParams.RequireIntegrityCheck;
            string? scopedOutputRoot = rpcParams.ScopedOutputRoot;
            long maxOutputBytes = rpcParams.MaxOutputBytes;
            long maxMemoryBytes = rpcParams.MaxMemoryBytes;
            long timeoutMs = rpcParams.TimeoutMs;
            string? inputPayloadFile = rpcParams.InputPayloadFile;
            string? outputPayloadFile = rpcParams.OutputPayloadFile;
            string? payloadJsonFile = rpcParams.PayloadJsonFile;
            responseJsonFile = rpcParams.ResponseJsonFile;
            string payloadJson = rpcParams.PayloadJson ?? string.Empty;

            if (!string.IsNullOrWhiteSpace(payloadJsonFile) && File.Exists(payloadJsonFile))
            {
                payloadJson = await File.ReadAllTextAsync(payloadJsonFile, Encoding.UTF8, cancellationToken).ConfigureAwait(false);
            }

            string normalizedMethod = method.Trim().ToLowerInvariant();
            if (normalizedMethod == "health.ping" && string.IsNullOrWhiteSpace(entryAssembly) && string.IsNullOrWhiteSpace(manifestJson))
            {
                ExtensionWorkerResultEnvelope<ExtensionWorkerBareHealthPingData> barePing = BuildEnvelope(
                    ExtensionOperationStatus.Succeeded,
                    new ExtensionWorkerBareHealthPingData(
                        Environment.ProcessId,
                        ExtensionApiVersion.CurrentApiVersion.ToString(),
                        extensionId),
                    errorMessage: null,
                    diagnostics: null,
                    warnings: null);
                await WriteRpcResultAsync(rpcStdout, responseJsonFile, hasId ? requestId : null, barePing).ConfigureAwait(false);
                return CliRunner.ExitSuccess;
            }

            // Step 1: Load and verify manifest + package-wide SHA-256 BEFORE loading any plugin assembly.
            if (!TryLoadAndVerifyManifest(
                    extensionId,
                    entryAssembly,
                    entryType,
                    packageRootDirectory,
                    manifestJson,
                    expectedSha256,
                    requireIntegrityCheck,
                    out ExtensionManifest? manifest,
                    out string resolvedEntryPath,
                    out byte[]? assemblyBytes,
                    out string errorCode,
                    out string errorMessage,
                    out IReadOnlyList<ExtensionDiagnostic> verifyDiagnostics))
            {
                await WriteRpcErrorAsync(
                    rpcStdout,
                    responseJsonFile,
                    hasId ? requestId : null,
                    -32001,
                    errorMessage,
                    errorCode,
                    ExtensionOperationStatus.Failed,
                    verifyDiagnostics,
                    null).ConfigureAwait(false);
                return CliRunner.ExitSuccess;
            }

            // Step 2: Enforce manifest capability allowlist & permission boundaries BEFORE loading plugin code.
            if (normalizedMethod != "health.ping")
            {
                if (!TryValidateCapabilityAndPermissions(
                        manifest!,
                        normalizedMethod,
                        scopedOutputRoot,
                        payloadJson,
                        out ExtensionDiagnostic? policyDiag))
                {
                    await WriteRpcErrorAsync(
                        rpcStdout,
                        responseJsonFile,
                        hasId ? requestId : null,
                        -32003,
                        policyDiag!.Message,
                        policyDiag.Code,
                        ExtensionOperationStatus.Failed,
                        new[] { policyDiag },
                        null).ConfigureAwait(false);
                    return CliRunner.ExitSuccess;
                }
            }

            var budget = new ExtensionResourceBudget
            {
                Timeout = timeoutMs > 0 ? TimeSpan.FromMilliseconds(timeoutMs) : ExtensionResourceBudget.Default.Timeout,
                MaxOutputBytes = Math.Max(0L, maxOutputBytes),
                MaxMemoryBytes = Math.Max(0L, maxMemoryBytes),
                ScopedOutputRoot = scopedOutputRoot
            };
            var diagnosticSink = new ExtensionDiagnosticSink();
            var opContext = new ExtensionOperationContext(
                cancellationToken: cancellationToken,
                budget: budget,
                diagnostics: diagnosticSink);

            // Step 3: Load in collectible ALC, instantiate, invoke, and dispose cleanly.
            ExtensionWorkerResultEnvelope<object?> responsePayload = await ExecuteInCollectibleContextAsync(
                manifest!,
                resolvedEntryPath,
                assemblyBytes!,
                normalizedMethod,
                payloadJson,
                inputPayloadFile,
                outputPayloadFile,
                scopedOutputRoot,
                opContext).ConfigureAwait(false);

            await WriteRpcResultAsync(rpcStdout, responseJsonFile, hasId ? requestId : null, responsePayload).ConfigureAwait(false);
            return CliRunner.ExitSuccess;
        }
        catch (JsonException jex)
        {
            await WriteRpcErrorAsync(rpcStdout, responseJsonFile, hasId ? requestId : null, -32700, $"Invalid JSON-RPC request: {jex.Message}", "EXT_OOP_PARSE_ERROR", ExtensionOperationStatus.Failed, null, null).ConfigureAwait(false);
            return CliRunner.ExitSuccess;
        }
        catch (OperationCanceledException)
        {
            await WriteRpcErrorAsync(rpcStdout, responseJsonFile, hasId ? requestId : null, -32004, "Worker operation cancelled.", "EXT_OOP_CANCELLED", ExtensionOperationStatus.Cancelled, null, null).ConfigureAwait(false);
            return CliRunner.ExitSuccess;
        }
        catch (Exception ex)
        {
            string detail = DiagnosticExceptionClassifier.FormatExceptionDetails(ex);
            var diag = new ExtensionDiagnostic("EXT_OOP_WORKER_FAULT", ExtensionDiagnosticSeverity.Error, $"{ex.GetType().Name}: {ex.Message}", Detail: detail);
            await WriteRpcErrorAsync(rpcStdout, responseJsonFile, hasId ? requestId : null, -32000, diag.Message, diag.Code, ExtensionOperationStatus.Faulted, new[] { diag }, detail).ConfigureAwait(false);
            return CliRunner.ExitSuccess;
        }
    }

    private static bool TryLoadAndVerifyManifest(
        string extensionId,
        string entryAssembly,
        string entryType,
        string? packageRootDirectory,
        string? manifestJson,
        string? expectedSha256,
        bool requireIntegrityCheck,
        out ExtensionManifest? manifest,
        out string resolvedEntryPath,
        out byte[]? assemblyBytes,
        out string errorCode,
        out string errorMessage,
        out IReadOnlyList<ExtensionDiagnostic> diagnostics)
    {
        manifest = null;
        resolvedEntryPath = string.Empty;
        assemblyBytes = null;
        errorCode = string.Empty;
        errorMessage = string.Empty;
        diagnostics = Array.Empty<ExtensionDiagnostic>();

        // Prefer on-disk extension.json when packageRootDirectory is provided so any tampering is caught.
        if (!string.IsNullOrWhiteSpace(packageRootDirectory))
        {
            string fullRoot = Path.GetFullPath(packageRootDirectory);
            if (SafePathValidator.TryResolveSafeOutputPath(fullRoot, ExtensionRegistry.ManifestFileName, out string onDiskManifestPath, out _)
                && File.Exists(onDiskManifestPath))
            {
                try
                {
                    manifest = ExtensionManifest.FromJson(File.ReadAllText(onDiskManifestPath, Encoding.UTF8));
                }
                catch (Exception ex)
                {
                    errorCode = "EXT_MANIFEST_PARSE";
                    errorMessage = $"Failed to parse on-disk manifest '{onDiskManifestPath}': {ex.Message}";
                    diagnostics = new[] { new ExtensionDiagnostic(errorCode, ExtensionDiagnosticSeverity.Error, errorMessage, extensionId) };
                    return false;
                }
            }
        }

        if (manifest is null && !string.IsNullOrWhiteSpace(manifestJson))
        {
            try
            {
                manifest = ExtensionManifest.FromJson(manifestJson);
            }
            catch (Exception ex)
            {
                errorCode = "EXT_MANIFEST_PARSE";
                errorMessage = $"Failed to parse manifest JSON: {ex.Message}";
                diagnostics = new[] { new ExtensionDiagnostic(errorCode, ExtensionDiagnosticSeverity.Error, errorMessage, extensionId) };
                return false;
            }
        }

        if (manifest is null)
        {
            errorCode = "EXT_MANIFEST_MISSING";
            errorMessage = "Worker requires a valid extension manifest (packageRootDirectory/extension.json or manifestJson).";
            diagnostics = new[] { new ExtensionDiagnostic(errorCode, ExtensionDiagnosticSeverity.Error, errorMessage, extensionId) };
            return false;
        }

        if (!string.IsNullOrWhiteSpace(extensionId) && !string.Equals(manifest.Id, extensionId, StringComparison.Ordinal))
        {
            errorCode = "EXT_MANIFEST_ID_MISMATCH";
            errorMessage = $"Requested extensionId '{extensionId}' does not match manifest Id '{manifest.Id}'.";
            diagnostics = new[] { new ExtensionDiagnostic(errorCode, ExtensionDiagnosticSeverity.Error, errorMessage, manifest.Id) };
            return false;
        }

        ExtensionPackageVerificationResult verification = ExtensionPackageVerifier.VerifyManifest(
            manifest,
            ExtensionApiVersion.CurrentApiVersion,
            packageRootDirectory,
            requireIntegrityCheck);

        if (!verification.IsValid)
        {
            diagnostics = verification.Diagnostics;
            ExtensionDiagnostic? firstErr = FindFirstError(verification.Diagnostics);
            errorCode = firstErr?.Code ?? "EXT_VERIFICATION_FAILED";
            errorMessage = firstErr?.Message ?? $"Manifest verification failed for '{manifest.Id}'.";
            return false;
        }

        if (!string.IsNullOrWhiteSpace(packageRootDirectory)
            && SafePathValidator.TryResolveSafeOutputPath(packageRootDirectory, manifest.EntryAssembly, out string containedEntry, out _))
        {
            resolvedEntryPath = containedEntry;
        }
        else if (!string.IsNullOrWhiteSpace(entryAssembly))
        {
            resolvedEntryPath = Path.GetFullPath(entryAssembly);
        }
        else
        {
            errorCode = "EXT_ENTRY_ASSEMBLY_MISSING";
            errorMessage = "EntryAssembly path could not be resolved.";
            diagnostics = new[] { new ExtensionDiagnostic(errorCode, ExtensionDiagnosticSeverity.Error, errorMessage, manifest.Id) };
            return false;
        }

        if (!File.Exists(resolvedEntryPath))
        {
            errorCode = "EXT_INTEGRITY_FILE_MISSING";
            errorMessage = $"EntryAssembly file '{resolvedEntryPath}' does not exist.";
            diagnostics = new[] { new ExtensionDiagnostic(errorCode, ExtensionDiagnosticSeverity.Error, errorMessage, manifest.Id) };
            return false;
        }

        // Read bytes once to prevent TOCTOU tampering between SHA-256 check and LoadFromStream.
        assemblyBytes = File.ReadAllBytes(resolvedEntryPath);
        string actualSha = ExtensionPackageVerifier.ComputeBytesSha256Hex(assemblyBytes);

        if (requireIntegrityCheck)
        {
            if (!string.IsNullOrWhiteSpace(manifest.Sha256) && !FixedTimeEqualsHex(manifest.Sha256, actualSha))
            {
                errorCode = "EXT_INTEGRITY_MISMATCH";
                errorMessage = $"SHA-256 integrity mismatch for '{manifest.EntryAssembly}' immediately prior to worker load.";
                diagnostics = new[] { new ExtensionDiagnostic(errorCode, ExtensionDiagnosticSeverity.Error, errorMessage, manifest.Id) };
                return false;
            }

            if (!string.IsNullOrWhiteSpace(expectedSha256) && !FixedTimeEqualsHex(expectedSha256, actualSha))
            {
                errorCode = "EXT_INTEGRITY_MISMATCH";
                errorMessage = $"EntryAssembly SHA-256 '{actualSha}' does not match host-expected digest '{expectedSha256}'.";
                diagnostics = new[] { new ExtensionDiagnostic(errorCode, ExtensionDiagnosticSeverity.Error, errorMessage, manifest.Id) };
                return false;
            }
        }

        if (!string.IsNullOrWhiteSpace(entryType) && !string.Equals(manifest.EntryType, entryType, StringComparison.Ordinal))
        {
            errorCode = "EXT_ENTRY_TYPE_MISMATCH";
            errorMessage = $"Requested EntryType '{entryType}' does not match manifest EntryType '{manifest.EntryType}'.";
            diagnostics = new[] { new ExtensionDiagnostic(errorCode, ExtensionDiagnosticSeverity.Error, errorMessage, manifest.Id) };
            return false;
        }

        return true;
    }

    private static bool TryValidateCapabilityAndPermissions(
        ExtensionManifest manifest,
        string normalizedMethod,
        string? scopedOutputRoot,
        string payloadJson,
        out ExtensionDiagnostic? diagnostic)
    {
        diagnostic = null;

        if (ExtensionRegistry.TryMapMethodToCapability(normalizedMethod, out ExtensionCapabilityKind requiredCap)
            && !manifest.HasDeclaredCapability(requiredCap))
        {
            diagnostic = new ExtensionDiagnostic(
                "EXT_CAPABILITY_DENIED",
                ExtensionDiagnosticSeverity.Error,
                $"Extension '{manifest.Id}' does not declare capability '{requiredCap}' in its manifest allowlist.",
                manifest.Id);
            return false;
        }

        if (normalizedMethod is "container.read" or "container")
        {
            if (!ExtensionPackageVerifier.VerifyPermission(manifest, ExtensionPermissions.ReadFiles, out diagnostic))
            {
                return false;
            }
        }

        if (string.IsNullOrWhiteSpace(payloadJson))
        {
            return true;
        }

        try
        {
            using JsonDocument doc = JsonDocument.Parse(payloadJson);
            JsonElement root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return true;
            }

            string? sourceFilePath = GetOptionalString(root, "sourceFilePath");
            string? allowedReadRoot = GetOptionalString(root, "allowedReadRoot");
            if (!string.IsNullOrWhiteSpace(sourceFilePath))
            {
                if (!ExtensionPackageVerifier.VerifyScopedReadPath(manifest, allowedReadRoot, sourceFilePath, out _, out diagnostic))
                {
                    return false;
                }
            }

            bool writeToScoped = GetOptionalBool(root, "writeToScopedOutput", defaultValue: false);
            string? outputRelPath = GetOptionalString(root, "outputRelativePath");
            if (writeToScoped || !string.IsNullOrWhiteSpace(outputRelPath))
            {
                string effectiveRel = !string.IsNullOrWhiteSpace(outputRelPath)
                    ? outputRelPath!
                    : (GetOptionalString(root, "suggestedFileName") ?? "output.bin");
                if (!ExtensionPackageVerifier.VerifyScopedWritePath(manifest, scopedOutputRoot, effectiveRel, out _, out diagnostic))
                {
                    return false;
                }
            }

            bool requiresNetwork = GetOptionalBool(root, "requiresNetwork", defaultValue: false);
            if (requiresNetwork && !ExtensionPackageVerifier.VerifyPermission(manifest, ExtensionPermissions.Network, out diagnostic))
            {
                return false;
            }

            bool requiresNative = GetOptionalBool(root, "requiresNativeInterop", defaultValue: false);
            if (requiresNative && !ExtensionPackageVerifier.VerifyPermission(manifest, ExtensionPermissions.NativeInterop, out diagnostic))
            {
                return false;
            }
        }
        catch (JsonException)
        {
            // Non-object or custom payloads are handled by individual method dispatchers.
        }

        return true;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task<ExtensionWorkerResultEnvelope<object?>> ExecuteInCollectibleContextAsync(
        ExtensionManifest manifest,
        string resolvedEntryPath,
        byte[] assemblyBytes,
        string normalizedMethod,
        string payloadJson,
        string? inputPayloadFile,
        string? outputPayloadFile,
        string? scopedOutputRoot,
        ExtensionOperationContext opContext)
    {
        PluginAssemblyLoadContext? loadContext = null;
        IAssetStudioExtension? extension = null;

        try
        {
            Assembly assembly;
            string? simpleName = TryReadAssemblySimpleName(resolvedEntryPath);
            if (PluginAssemblyLoadContext.IsSharedHostAssemblyName(simpleName)
                && PluginAssemblyLoadContext.TryGetSharedHostAssembly(simpleName, out Assembly? hostAsm)
                && hostAsm is not null
                && hostAsm.GetType(manifest.EntryType, throwOnError: false, ignoreCase: false) is not null)
            {
                assembly = hostAsm;
            }
            else
            {
                loadContext = new PluginAssemblyLoadContext(resolvedEntryPath, $"WorkerPlugin:{manifest.Id}");
                using var peStream = new ReadOnlyMemoryStream(assemblyBytes);
                assembly = loadContext.LoadFromStream(peStream);
            }

            Type? entryType = assembly.GetType(manifest.EntryType, throwOnError: false, ignoreCase: false);
            if (entryType is null || entryType.IsAbstract || entryType.IsInterface || !typeof(IAssetStudioExtension).IsAssignableFrom(entryType))
            {
                var diag = new ExtensionDiagnostic("EXT_LOAD_INVALID_TYPE", ExtensionDiagnosticSeverity.Error, $"EntryType '{manifest.EntryType}' is not a concrete {nameof(IAssetStudioExtension)} type.", manifest.Id);
                return BuildObjectEnvelope(ExtensionOperationStatus.Faulted, null, diag.Message, new[] { diag }, null);
            }

            ConstructorInfo? ctor = entryType.GetConstructor(BindingFlags.Instance | BindingFlags.Public, binder: null, Type.EmptyTypes, modifiers: null);
            if (ctor is null)
            {
                var diag = new ExtensionDiagnostic("EXT_LOAD_NO_DEFAULT_CTOR", ExtensionDiagnosticSeverity.Error, $"EntryType '{manifest.EntryType}' has no public parameterless constructor.", manifest.Id);
                return BuildObjectEnvelope(ExtensionOperationStatus.Faulted, null, diag.Message, new[] { diag }, null);
            }

            try
            {
                extension = ctor.Invoke(null) as IAssetStudioExtension;
            }
            catch (TargetInvocationException tie) when (tie.InnerException is not null)
            {
                Exception inner = tie.InnerException;
                var diag = new ExtensionDiagnostic("EXT_OOP_WORKER_FAULT", ExtensionDiagnosticSeverity.Error, $"Plugin '{manifest.Id}' threw {inner.GetType().Name} in constructor: {inner.Message}", manifest.Id, DiagnosticExceptionClassifier.FormatExceptionDetails(inner));
                return BuildObjectEnvelope(ExtensionOperationStatus.Faulted, null, diag.Message, new[] { diag }, null);
            }

            if (extension is null)
            {
                var diag = new ExtensionDiagnostic("EXT_LOAD_INVALID_INSTANCE", ExtensionDiagnosticSeverity.Error, $"Failed to instantiate '{manifest.EntryType}'.", manifest.Id);
                return BuildObjectEnvelope(ExtensionOperationStatus.Faulted, null, diag.Message, new[] { diag }, null);
            }

            if (!string.Equals(extension.Id, manifest.Id, StringComparison.Ordinal))
            {
                var diag = new ExtensionDiagnostic("EXT_LOAD_ID_MISMATCH", ExtensionDiagnosticSeverity.Error, $"Instance Id '{extension.Id}' does not match manifest Id '{manifest.Id}'.", manifest.Id);
                return BuildObjectEnvelope(ExtensionOperationStatus.Faulted, null, diag.Message, new[] { diag }, null);
            }

            await extension.InitializeAsync(opContext).ConfigureAwait(false);

            if (normalizedMethod == "health.ping")
            {
                return BuildObjectEnvelope(
                    ExtensionOperationStatus.Succeeded,
                    new ExtensionWorkerHealthPingData(
                        Environment.ProcessId,
                        extension.Id,
                        extension.Name,
                        extension.Version.ToString(),
                        extension.TargetApiVersion.ToString(),
                        extension.Capabilities),
                    errorMessage: null,
                    opContext.Diagnostics.Snapshot(),
                    warnings: null);
            }

            return await DispatchContractMethodAsync(
                manifest,
                extension,
                normalizedMethod,
                payloadJson,
                inputPayloadFile,
                outputPayloadFile,
                scopedOutputRoot,
                opContext).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return BuildObjectEnvelope(ExtensionOperationStatus.Cancelled, null, "Operation was cancelled.", opContext.Diagnostics.Snapshot(), null);
        }
        catch (Exception ex)
        {
            var diag = new ExtensionDiagnostic(
                "EXT_OOP_WORKER_FAULT",
                ExtensionDiagnosticSeverity.Error,
                $"Isolated plugin '{manifest.Id}' threw {ex.GetType().Name}: {ex.Message}",
                manifest.Id,
                DiagnosticExceptionClassifier.FormatExceptionDetails(ex));
            opContext.Diagnostics.Add(diag);
            return BuildObjectEnvelope(ExtensionOperationStatus.Faulted, null, diag.Message, opContext.Diagnostics.Snapshot(), null);
        }
        finally
        {
            if (extension is not null)
            {
                try
                {
                    extension.Dispose();
                }
                catch
                {
                }
            }

            if (loadContext is not null)
            {
                try
                {
                    loadContext.Unload();
                }
                catch
                {
                }
            }
        }
    }

    private static async Task<ExtensionWorkerResultEnvelope<object?>> DispatchContractMethodAsync(
        ExtensionManifest manifest,
        IAssetStudioExtension extension,
        string normalizedMethod,
        string payloadJson,
        string? inputPayloadFile,
        string? outputPayloadFile,
        string? scopedOutputRoot,
        ExtensionOperationContext opContext)
    {
        using JsonDocument payloadDoc = string.IsNullOrWhiteSpace(payloadJson)
            ? JsonDocument.Parse("{}")
            : JsonDocument.Parse(payloadJson);
        JsonElement p = payloadDoc.RootElement;

        switch (normalizedMethod)
        {
            case "container.read":
            case "container":
            {
                if (extension is not IExtensionContainerReader reader)
                {
                    return UnsupportedContract(manifest.Id, nameof(IExtensionContainerReader));
                }

                string sourceName = GetOptionalString(p, "sourceName") ?? "input.bin";
                using OwnedStreamLease streamLease = OpenInputStreamLease(p, inputPayloadFile);
                ExtensionResult<ExtensionContainerContents> res = await reader.ReadContainerAsync(streamLease, sourceName, opContext).ConfigureAwait(false);
                ExtensionWorkerContainerContentsWire? wireData = res.Value is null
                    ? null
                    : new ExtensionWorkerContainerContentsWire(
                        res.Value.ContainerFormatId,
                        res.Value.Entries.Select(static e => new ExtensionWorkerContainerEntryWire(e.RelativePath, e.Offset, e.Length, e.FormatId)).ToArray());
                return BuildObjectEnvelope(res.Status, wireData, res.ErrorMessage, MergeDiags(opContext.Diagnostics.Snapshot(), res.Diagnostics), res.Warnings);
            }

            case "codec.decompress":
            case "codec.compress":
            case "codec":
            {
                if (extension is not IExtensionCodec codec)
                {
                    return UnsupportedContract(manifest.Id, nameof(IExtensionCodec));
                }

                string codecId = GetOptionalString(p, "codecId") ?? string.Empty;
                int? numericCodecId = GetOptionalNullableInt32(p, "numericCodecId");
                long expectedOutputLength = GetOptionalInt64(p, "expectedOutputLength", -1L);
                IReadOnlyDictionary<string, string>? codecParams = ReadStringDictionary(p, "parameters");

                using OwnedBufferLease inputLease = await LoadInputBufferLeaseAsync(p, inputPayloadFile, opContext.CancellationToken).ConfigureAwait(false);
                var req = new ExtensionCodecRequest(codecId, numericCodecId, inputLease, expectedOutputLength, codecParams);

                ExtensionResult<ExtensionCodecResult> res = normalizedMethod == "codec.compress"
                    ? await codec.CompressAsync(req, opContext).ConfigureAwait(false)
                    : await codec.DecompressAsync(req, opContext).ConfigureAwait(false);

                using ExtensionCodecResult? value = res.Value;
                if (!res.IsSuccess || value is null)
                {
                    return BuildObjectEnvelope(res.Status, null, res.ErrorMessage, MergeDiags(opContext.Diagnostics.Snapshot(), res.Diagnostics), res.Warnings);
                }

                (string? writtenFile, long outLen, string? outBase64) = await EmitBinaryOutputAsync(value.OutputPayload, outputPayloadFile, opContext.CancellationToken).ConfigureAwait(false);
                return BuildObjectEnvelope(
                    res.Status,
                    new ExtensionWorkerCodecResultWire(value.CodecId, value.Metadata, outLen, outBase64),
                    res.ErrorMessage,
                    MergeDiags(opContext.Diagnostics.Snapshot(), res.Diagnostics),
                    res.Warnings,
                    writtenFile,
                    outLen);
            }

            case "variant.adapt":
            case "variant":
            {
                if (extension is not IExtensionVariantAdapter adapter)
                {
                    return UnsupportedContract(manifest.Id, nameof(IExtensionVariantAdapter));
                }

                ExtensionAssetDescriptor asset = ParseAssetDescriptor(p);
                using OwnedBufferLease inputLease = await LoadInputBufferLeaseAsync(p, inputPayloadFile, opContext.CancellationToken).ConfigureAwait(false);
                ExtensionResult<ExtensionVariantAdaptation> res = await adapter.AdaptAsync(asset, inputLease, opContext).ConfigureAwait(false);
                using ExtensionVariantAdaptation? value = res.Value;
                if (!res.IsSuccess || value is null)
                {
                    return BuildObjectEnvelope(res.Status, null, res.ErrorMessage, MergeDiags(opContext.Diagnostics.Snapshot(), res.Diagnostics), res.Warnings);
                }

                (string? writtenFile, long outLen, string? outBase64) = await EmitBinaryOutputAsync(value.AdaptedPayload, outputPayloadFile, opContext.CancellationToken).ConfigureAwait(false);
                return BuildObjectEnvelope(
                    res.Status,
                    new ExtensionWorkerVariantResultWire(value.NormalizedFormatId, outLen, outBase64),
                    res.ErrorMessage,
                    MergeDiags(opContext.Diagnostics.Snapshot(), res.Diagnostics),
                    res.Warnings,
                    writtenFile,
                    outLen);
            }

            case "decoder.decode":
            case "decode":
            case "decoder":
            {
                if (extension is not IExtensionAssetDecoder decoder)
                {
                    return UnsupportedContract(manifest.Id, nameof(IExtensionAssetDecoder));
                }

                ExtensionAssetDescriptor asset = ParseAssetDescriptor(p);
                using OwnedBufferLease inputLease = await LoadInputBufferLeaseAsync(p, inputPayloadFile, opContext.CancellationToken).ConfigureAwait(false);
                ExtensionResult<ExtensionDecodedAsset> res = await decoder.DecodeAsync(asset, inputLease, opContext).ConfigureAwait(false);
                using ExtensionDecodedAsset? value = res.Value;
                if (!res.IsSuccess || value is null)
                {
                    return BuildObjectEnvelope(res.Status, null, res.ErrorMessage, MergeDiags(opContext.Diagnostics.Snapshot(), res.Diagnostics), res.Warnings);
                }

                (string? writtenFile, long outLen, string? outBase64) = await EmitBinaryOutputAsync(value.DecodedPayload, outputPayloadFile, opContext.CancellationToken).ConfigureAwait(false);
                return BuildObjectEnvelope(
                    res.Status,
                    new ExtensionWorkerDecodedAssetWire(value.DecodedFormatId, value.Attributes, outLen, outBase64),
                    res.ErrorMessage,
                    MergeDiags(opContext.Diagnostics.Snapshot(), res.Diagnostics),
                    res.Warnings,
                    writtenFile,
                    outLen);
            }

            case "exporter.export":
            case "export":
            case "exporter":
            {
                if (extension is not IExtensionAssetExporter exporter)
                {
                    return UnsupportedContract(manifest.Id, nameof(IExtensionAssetExporter));
                }

                ExtensionAssetDescriptor asset = ParseAssetDescriptor(p);
                string targetFormatId = GetOptionalString(p, "targetFormatId") ?? asset.FormatId;
                string suggestedFileName = GetOptionalString(p, "suggestedFileName") ?? asset.Name;
                bool writeToScoped = GetOptionalBool(p, "writeToScopedOutput", defaultValue: false);
                string? outputRelativePath = GetOptionalString(p, "outputRelativePath");

                using OwnedBufferLease inputLease = await LoadInputBufferLeaseAsync(p, inputPayloadFile, opContext.CancellationToken).ConfigureAwait(false);
                var req = new ExtensionExportRequest(asset, targetFormatId, inputLease, suggestedFileName);
                ExtensionResult<ExtensionExportArtifact> res = await exporter.ExportAsync(req, opContext).ConfigureAwait(false);
                using ExtensionExportArtifact? artifact = res.Value;
                if (!res.IsSuccess || artifact is null)
                {
                    return BuildObjectEnvelope(res.Status, null, res.ErrorMessage, MergeDiags(opContext.Diagnostics.Snapshot(), res.Diagnostics), res.Warnings);
                }

                string? writtenScopedPath = null;
                if (writeToScoped)
                {
                    string relTarget = !string.IsNullOrWhiteSpace(outputRelativePath) ? outputRelativePath! : artifact.RelativeFileName;
                    if (!ExtensionPackageVerifier.VerifyScopedWritePath(manifest, scopedOutputRoot, relTarget, out string resolvedDest, out ExtensionDiagnostic? writeDiag))
                    {
                        return BuildObjectEnvelope(ExtensionOperationStatus.Failed, null, writeDiag!.Message, new[] { writeDiag }, null);
                    }

                    string? parent = Path.GetDirectoryName(resolvedDest);
                    if (!string.IsNullOrEmpty(parent))
                    {
                        Directory.CreateDirectory(parent);
                    }

                    string staged = $"{resolvedDest}.exttmp.{Guid.NewGuid():N}";
                    try
                    {
                        await using (var fs = new FileStream(staged, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, useAsync: true))
                        {
                            await fs.WriteAsync(artifact.Content.Memory, opContext.CancellationToken).ConfigureAwait(false);
                            await fs.FlushAsync(opContext.CancellationToken).ConfigureAwait(false);
                        }

                        File.Move(staged, resolvedDest, overwrite: true);
                        writtenScopedPath = resolvedDest;
                    }
                    catch
                    {
                        try { if (File.Exists(staged)) File.Delete(staged); } catch { }
                        throw;
                    }
                }

                (string? writtenFile, long outLen, string? outBase64) = await EmitBinaryOutputAsync(artifact.Content, outputPayloadFile, opContext.CancellationToken).ConfigureAwait(false);
                return BuildObjectEnvelope(
                    res.Status,
                    new ExtensionWorkerExportResultWire(artifact.RelativeFileName, artifact.MimeType, writtenScopedPath, outLen, outBase64),
                    res.ErrorMessage,
                    MergeDiags(opContext.Diagnostics.Snapshot(), res.Diagnostics),
                    res.Warnings,
                    writtenFile,
                    outLen);
            }

            case "previewer.render":
            case "preview":
            case "previewer":
            {
                if (extension is not IExtensionAssetPreviewer previewer)
                {
                    return UnsupportedContract(manifest.Id, nameof(IExtensionAssetPreviewer));
                }

                ExtensionAssetDescriptor asset = ParseAssetDescriptor(p);
                using OwnedBufferLease inputLease = await LoadInputBufferLeaseAsync(p, inputPayloadFile, opContext.CancellationToken).ConfigureAwait(false);
                ExtensionResult<ExtensionPreviewFrame> res = await previewer.RenderPreviewAsync(asset, inputLease, opContext).ConfigureAwait(false);
                using ExtensionPreviewFrame? frame = res.Value;
                if (!res.IsSuccess || frame is null)
                {
                    return BuildObjectEnvelope(res.Status, null, res.ErrorMessage, MergeDiags(opContext.Diagnostics.Snapshot(), res.Diagnostics), res.Warnings);
                }

                (string? writtenFile, long outLen, string? outBase64) = await EmitBinaryOutputAsync(frame.Payload, outputPayloadFile, opContext.CancellationToken).ConfigureAwait(false);
                return BuildObjectEnvelope(
                    res.Status,
                    new ExtensionWorkerPreviewResultWire(frame.MediaType, frame.Width, frame.Height, outLen, outBase64),
                    res.ErrorMessage,
                    MergeDiags(opContext.Diagnostics.Snapshot(), res.Diagnostics),
                    res.Warnings,
                    writtenFile,
                    outLen);
            }

            case "material.interpret":
            case "material":
            {
                if (extension is not IExtensionMaterialInterpreter interpreter)
                {
                    return UnsupportedContract(manifest.Id, nameof(IExtensionMaterialInterpreter));
                }

                string materialName = GetOptionalString(p, "materialName") ?? "Material";
                string shaderName = GetOptionalString(p, "shaderName") ?? string.Empty;
                IReadOnlyDictionary<string, float> floatProps = ReadFloatDictionary(p, "floatProperties");
                IReadOnlyDictionary<string, string> texSlots = ReadStringDictionary(p, "textureSlots") ?? new Dictionary<string, string>(StringComparer.Ordinal);
                var input = new ExtensionMaterialInput(materialName, shaderName, floatProps, texSlots);

                ExtensionResult<ExtensionMaterialDescription> res = await interpreter.InterpretMaterialAsync(input, opContext).ConfigureAwait(false);
                ExtensionWorkerMaterialResultWire? wireData = res.Value is null
                    ? null
                    : new ExtensionWorkerMaterialResultWire(
                        res.Value.ShadingModel,
                        res.Value.ResolvedScalars,
                        res.Value.ResolvedTextureBindings);
                return BuildObjectEnvelope(res.Status, wireData, res.ErrorMessage, MergeDiags(opContext.Diagnostics.Snapshot(), res.Diagnostics), res.Warnings);
            }

            case "editor.edit":
            case "edit":
            case "editor":
            {
                if (extension is not IExtensionAssetEditor editor)
                {
                    return UnsupportedContract(manifest.Id, nameof(IExtensionAssetEditor));
                }

                ExtensionAssetDescriptor asset = EnrichEditorAssetMetadata(ParseAssetDescriptor(p), p, inputPayloadFile, opContext.Diagnostics);
                string operationKind = GetOptionalString(p, "operationKind") ?? string.Empty;
                IReadOnlyDictionary<string, string>? arguments = ReadStringDictionary(p, "arguments");
                using OwnedBufferLease inputLease = await LoadInputBufferLeaseAsync(p, inputPayloadFile, opContext.CancellationToken).ConfigureAwait(false);
                var req = new ExtensionEditRequest(asset, operationKind, inputLease, arguments);

                ExtensionResult<ExtensionEditResult> res = await editor.EditAsync(req, opContext).ConfigureAwait(false);
                using ExtensionEditResult? value = res.Value;
                if (!res.IsSuccess || value is null)
                {
                    return BuildObjectEnvelope(res.Status, null, res.ErrorMessage, MergeDiags(opContext.Diagnostics.Snapshot(), res.Diagnostics), res.Warnings);
                }

                (string? writtenFile, long outLen, string? outBase64) = await EmitBinaryOutputAsync(value.ModifiedPayload, outputPayloadFile, opContext.CancellationToken).ConfigureAwait(false);
                return BuildObjectEnvelope(
                    res.Status,
                    new ExtensionWorkerEditResultWire(value.Summary, outLen, outBase64),
                    res.ErrorMessage,
                    MergeDiags(opContext.Diagnostics.Snapshot(), res.Diagnostics),
                    res.Warnings,
                    writtenFile,
                    outLen);
            }

            case "analyzer.analyze":
            case "analyze":
            case "analyzer":
            {
                if (extension is not IExtensionAnalyzer analyzer)
                {
                    return UnsupportedContract(manifest.Id, nameof(IExtensionAnalyzer));
                }

                ExtensionAssetDescriptor asset = ParseAssetDescriptor(p);
                using OwnedBufferLease inputLease = await LoadInputBufferLeaseAsync(p, inputPayloadFile, opContext.CancellationToken).ConfigureAwait(false);
                ExtensionResult<ExtensionAnalysisReport> res = await analyzer.AnalyzeAsync(asset, inputLease, opContext).ConfigureAwait(false);
                ExtensionWorkerAnalysisReportWire? wireData = res.Value is null
                    ? null
                    : new ExtensionWorkerAnalysisReportWire(
                        res.Value.AssetId,
                        res.Value.Summary,
                        res.Value.Findings.Select(static f => new ExtensionWorkerAnalysisFindingWire(f.RuleId, f.Severity, f.Message, f.Properties)).ToArray());
                return BuildObjectEnvelope(res.Status, wireData, res.ErrorMessage, MergeDiags(opContext.Diagnostics.Snapshot(), res.Diagnostics), res.Warnings);
            }

            default:
            {
                var diag = new ExtensionDiagnostic("EXT_OOP_UNKNOWN_METHOD", ExtensionDiagnosticSeverity.Error, $"Unsupported worker RPC method '{normalizedMethod}'.", manifest.Id);
                return BuildObjectEnvelope(ExtensionOperationStatus.Unsupported, null, diag.Message, new[] { diag }, null);
            }
        }
    }

    private static ExtensionWorkerResultEnvelope<object?> UnsupportedContract(string extensionId, string contractName)
    {
        var diag = new ExtensionDiagnostic(
            "EXT_CAPABILITY_UNSUPPORTED",
            ExtensionDiagnosticSeverity.Error,
            $"Extension '{extensionId}' does not implement {contractName}.",
            extensionId);
        return BuildObjectEnvelope(ExtensionOperationStatus.Unsupported, null, diag.Message, new[] { diag }, null);
    }

    private static OwnedStreamLease OpenInputStreamLease(JsonElement payload, string? inputPayloadFile)
    {
        string? filePath = !string.IsNullOrWhiteSpace(inputPayloadFile)
            ? inputPayloadFile
            : GetOptionalString(payload, "sourceFilePath");
        if (!string.IsNullOrWhiteSpace(filePath))
        {
            var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, useAsync: true);
            return new OwnedStreamLease(fs, leaveOpen: false);
        }

        string? b64 = GetOptionalString(payload, "inputBase64");
        byte[] bytes = string.IsNullOrEmpty(b64) ? Array.Empty<byte>() : Convert.FromBase64String(b64);
        return new OwnedStreamLease(new ReadOnlyMemoryStream(bytes), leaveOpen: false);
    }

    private static async ValueTask<OwnedBufferLease> LoadInputBufferLeaseAsync(
        JsonElement payload,
        string? inputPayloadFile,
        CancellationToken cancellationToken)
    {
        string? filePath = !string.IsNullOrWhiteSpace(inputPayloadFile)
            ? inputPayloadFile
            : GetOptionalString(payload, "sourceFilePath");

        if (!string.IsNullOrWhiteSpace(filePath))
        {
            await using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, useAsync: true);
            long len = fs.Length;
            if (len == 0)
            {
                return OwnedBufferLease.Empty();
            }

            int exactLen = checked((int)len);
            byte[] rented = ArrayPool<byte>.Shared.Rent(exactLen);
            int offset = 0;
            try
            {
                while (offset < exactLen)
                {
                    int read = await fs.ReadAsync(rented.AsMemory(offset, exactLen - offset), cancellationToken).ConfigureAwait(false);
                    if (read <= 0)
                    {
                        break;
                    }

                    offset += read;
                }

                return OwnedBufferLease.Wrap(rented, 0, offset, () => ArrayPool<byte>.Shared.Return(rented, clearArray: false));
            }
            catch
            {
                ArrayPool<byte>.Shared.Return(rented, clearArray: false);
                throw;
            }
        }

        string? b64 = GetOptionalString(payload, "inputBase64");
        if (string.IsNullOrEmpty(b64))
        {
            return OwnedBufferLease.Empty();
        }

        byte[] raw = Convert.FromBase64String(b64);
        return OwnedBufferLease.Wrap(raw);
    }

    private static async ValueTask<(string? OutputFile, long OutputLength, string? OutputBase64)> EmitBinaryOutputAsync(
        OwnedBufferLease outputLease,
        string? outputPayloadFile,
        CancellationToken cancellationToken)
    {
        int len = outputLease.Length;
        if (!string.IsNullOrWhiteSpace(outputPayloadFile))
        {
            string? dir = Path.GetDirectoryName(outputPayloadFile);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            await using var fs = new FileStream(outputPayloadFile, FileMode.Create, FileAccess.Write, FileShare.None, 65536, useAsync: true);
            if (len > 0)
            {
                await fs.WriteAsync(outputLease.Memory, cancellationToken).ConfigureAwait(false);
            }

            await fs.FlushAsync(cancellationToken).ConfigureAwait(false);
            return (outputPayloadFile, len, null);
        }

        string b64 = len == 0 ? string.Empty : Convert.ToBase64String(outputLease.Span);
        return (null, len, b64);
    }

    private static ExtensionAssetDescriptor ParseAssetDescriptor(JsonElement p)
    {
        JsonElement assetEl = p.TryGetProperty("asset", out JsonElement nested) && nested.ValueKind == JsonValueKind.Object
            ? nested
            : p;

        string assetId = GetOptionalString(assetEl, "assetId") ?? "asset-0";
        string name = GetOptionalString(assetEl, "name") ?? "asset.bin";
        string assetKind = GetOptionalString(assetEl, "assetKind") ?? "Binary";
        string formatId = GetOptionalString(assetEl, "formatId") ?? "generic-asset";
        long byteLength = GetOptionalInt64(assetEl, "byteLength", 0L);
        IReadOnlyDictionary<string, string>? metadata = ReadStringDictionary(assetEl, "metadata");

        return new ExtensionAssetDescriptor(assetId, name, assetKind, formatId, byteLength, metadata);
    }

    private static ExtensionAssetDescriptor EnrichEditorAssetMetadata(
        ExtensionAssetDescriptor asset,
        JsonElement payload,
        string? inputPayloadFile,
        ExtensionDiagnosticSink? diagnostics = null)
    {
        var metadata = asset.Metadata != null
            ? new Dictionary<string, string>(asset.Metadata, StringComparer.Ordinal)
            : new Dictionary<string, string>(StringComparer.Ordinal);
        bool modified = false;

        void SetIfMissing(string key, string? value)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                return;
            }

            if (!metadata.TryGetValue(key, out string? existing) || string.IsNullOrWhiteSpace(existing))
            {
                metadata[key] = value.Trim();
                modified = true;
            }
        }

        SetIfMissing(ExtensionAssetMetadataKeys.UnityVersion, GetOptionalString(payload, ExtensionAssetMetadataKeys.UnityVersion));
        if (payload.TryGetProperty(ExtensionAssetMetadataKeys.SerializedFormatVersion, out JsonElement fmtEl))
        {
            string? fmtText = fmtEl.ValueKind == JsonValueKind.String
                ? fmtEl.GetString()
                : (fmtEl.ValueKind == JsonValueKind.Number ? fmtEl.GetRawText() : null);
            SetIfMissing(ExtensionAssetMetadataKeys.SerializedFormatVersion, fmtText);
        }
        SetIfMissing(ExtensionAssetMetadataKeys.ContainerSignature, GetOptionalString(payload, ExtensionAssetMetadataKeys.ContainerSignature));
        SetIfMissing(ExtensionAssetMetadataKeys.Endianness, GetOptionalString(payload, ExtensionAssetMetadataKeys.Endianness));
        SetIfMissing(ExtensionAssetMetadataKeys.EditSupportLevel, GetOptionalString(payload, ExtensionAssetMetadataKeys.EditSupportLevel));

        string? containerPath = GetOptionalString(payload, "containerFilePath")
            ?? GetOptionalString(payload, "sourceFilePath")
            ?? inputPayloadFile;

        if (!string.IsNullOrWhiteSpace(containerPath) && File.Exists(containerPath))
        {
            try
            {
                ContainerCapabilityProbe probe = TransactionalEditUseCases.ProbeContainer(containerPath);
                if (probe.StorageKind != ContainerStorageKind.Unknown)
                {
                    string containerSig = !string.IsNullOrWhiteSpace(probe.BundleSignature)
                        ? probe.BundleSignature!
                        : (probe.StorageKind == ContainerStorageKind.StandaloneSerializedFile
                            ? "Standalone"
                            : probe.StorageKind.ToString());
                    SetIfMissing(ExtensionAssetMetadataKeys.ContainerSignature, containerSig);

                    string? requestedSf = GetOptionalString(payload, "serializedFileName")
                        ?? (metadata.TryGetValue("serializedFileName", out string? metaSf) ? metaSf : null);

                    SerializedFileCapabilitySummary? summary = null;
                    if (!string.IsNullOrWhiteSpace(requestedSf))
                    {
                        summary = probe.SerializedFiles.FirstOrDefault(sf =>
                            string.Equals(sf.FileName, requestedSf, StringComparison.OrdinalIgnoreCase)
                            || string.Equals(Path.GetFileName(sf.FileName), requestedSf, StringComparison.OrdinalIgnoreCase));
                    }
                    summary ??= probe.SerializedFiles.FirstOrDefault();

                    if (summary != null)
                    {
                        SetIfMissing(ExtensionAssetMetadataKeys.UnityVersion, summary.UnityVersion);
                        SetIfMissing(
                            ExtensionAssetMetadataKeys.SerializedFormatVersion,
                            summary.FormatVersion.ToString(CultureInfo.InvariantCulture));
                        SetIfMissing(ExtensionAssetMetadataKeys.Endianness, summary.Endianness);

                        AssetClassCapabilityEntry? classCap = summary.ClassCapabilities.FirstOrDefault(c =>
                            string.Equals(c.DisplayName, asset.AssetKind, StringComparison.OrdinalIgnoreCase)
                            || string.Equals(c.ClassId.ToString(), asset.AssetKind, StringComparison.OrdinalIgnoreCase));
                        EditSupportLevel resolvedLevel = classCap?.SupportLevel
                            ?? (probe.IsWritableContainer ? EditSupportLevel.Supported : EditSupportLevel.ReadOnly);
                        SetIfMissing(ExtensionAssetMetadataKeys.EditSupportLevel, resolvedLevel.ToString());
                    }
                    else
                    {
                        SetIfMissing(ExtensionAssetMetadataKeys.UnityVersion, probe.BundleUnityRevision ?? probe.BundleUnityVersion);
                        SetIfMissing(
                            ExtensionAssetMetadataKeys.EditSupportLevel,
                            (probe.IsWritableContainer ? EditSupportLevel.Supported : EditSupportLevel.ReadOnly).ToString());
                    }
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                ClassifiedExceptionDiagnostic classified = DiagnosticExceptionClassifier.Classify(ex, AssetOperationStage.Read);
                diagnostics?.Add(new ExtensionDiagnostic(
                    classified.Code,
                    ExtensionDiagnosticSeverity.Warning,
                    CliDiagnosticFormatting.FormatError(
                        ex,
                        AssetOperationStage.Read,
                        $"Warning: failed to enrich editor asset metadata for '{containerPath}'"),
                    containerPath,
                    DiagnosticExceptionClassifier.FormatExceptionDetails(ex)));
            }
        }

        return modified ? asset with { Metadata = metadata } : asset;
    }

    private static IReadOnlyDictionary<string, string>? ReadStringDictionary(JsonElement parent, string propertyName)
    {
        if (!parent.TryGetProperty(propertyName, out JsonElement el) || el.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var dict = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (JsonProperty prop in el.EnumerateObject())
        {
            dict[prop.Name] = prop.Value.ValueKind == JsonValueKind.String
                ? (prop.Value.GetString() ?? string.Empty)
                : prop.Value.GetRawText();
        }

        return dict;
    }

    private static IReadOnlyDictionary<string, float> ReadFloatDictionary(JsonElement parent, string propertyName)
    {
        var dict = new Dictionary<string, float>(StringComparer.Ordinal);
        if (!parent.TryGetProperty(propertyName, out JsonElement el) || el.ValueKind != JsonValueKind.Object)
        {
            return dict;
        }

        foreach (JsonProperty prop in el.EnumerateObject())
        {
            if (prop.Value.ValueKind == JsonValueKind.Number && prop.Value.TryGetSingle(out float val))
            {
                dict[prop.Name] = val;
            }
        }

        return dict;
    }

    private static ExtensionWorkerResultEnvelope<TData> BuildEnvelope<TData>(
        ExtensionOperationStatus status,
        TData? data,
        string? errorMessage,
        IReadOnlyList<ExtensionDiagnostic>? diagnostics,
        IReadOnlyList<string>? warnings,
        string? outputPayloadFile = null,
        long outputPayloadLength = 0)
    {
        return new ExtensionWorkerResultEnvelope<TData>
        {
            Status = status,
            Data = data,
            ErrorMessage = errorMessage,
            OutputPayloadFile = outputPayloadFile,
            OutputPayloadLength = outputPayloadLength,
            Diagnostics = ExtensionWorkerProtocol.ToWireDiagnostics(diagnostics),
            Warnings = warnings ?? Array.Empty<string>()
        };
    }

    private static ExtensionWorkerResultEnvelope<object?> BuildObjectEnvelope(
        ExtensionOperationStatus status,
        object? data,
        string? errorMessage,
        IReadOnlyList<ExtensionDiagnostic>? diagnostics,
        IReadOnlyList<string>? warnings,
        string? outputPayloadFile = null,
        long outputPayloadLength = 0)
        => BuildEnvelope<object?>(status, data, errorMessage, diagnostics, warnings, outputPayloadFile, outputPayloadLength);

    private static IReadOnlyList<ExtensionDiagnostic> MergeDiags(
        IReadOnlyList<ExtensionDiagnostic> a,
        IReadOnlyList<ExtensionDiagnostic> b)
    {
        if (a.Count == 0) return b;
        if (b.Count == 0) return a;
        var merged = new List<ExtensionDiagnostic>(a.Count + b.Count);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < a.Count; i++)
        {
            string k = $"{a[i].Code}|{a[i].Severity}|{a[i].Message}";
            if (seen.Add(k)) merged.Add(a[i]);
        }

        for (int i = 0; i < b.Count; i++)
        {
            string k = $"{b[i].Code}|{b[i].Severity}|{b[i].Message}";
            if (seen.Add(k)) merged.Add(b[i]);
        }

        return merged;
    }

    private static async Task WriteRpcResultAsync<TResult>(TextWriter stdout, string? responseJsonFile, JsonElement? id, TResult result)
    {
        var envelope = new ExtensionWorkerResponseEnvelope<TResult>
        {
            JsonRpc = ExtensionWorkerProtocol.JsonRpcVersion,
            ProtocolVersion = ExtensionWorkerProtocol.CurrentProtocolVersion,
            Id = id ?? ExtensionWorkerProtocol.DefaultRequestId,
            Result = result
        };
        string json = JsonSerializer.Serialize(envelope, ExtensionWorkerProtocol.SerializerOptions);
        if (!string.IsNullOrWhiteSpace(responseJsonFile))
        {
            await File.WriteAllTextAsync(responseJsonFile, json, new UTF8Encoding(false)).ConfigureAwait(false);
        }

        await stdout.WriteLineAsync(json).ConfigureAwait(false);
        await stdout.FlushAsync().ConfigureAwait(false);
    }

    private static async Task WriteRpcErrorAsync(
        TextWriter stdout,
        string? responseJsonFile,
        JsonElement? id,
        int code,
        string message,
        string diagnosticCode,
        ExtensionOperationStatus status,
        IReadOnlyList<ExtensionDiagnostic>? diagnostics,
        string? detail)
    {
        var envelope = new ExtensionWorkerResponseEnvelope<object?>
        {
            JsonRpc = ExtensionWorkerProtocol.JsonRpcVersion,
            ProtocolVersion = ExtensionWorkerProtocol.CurrentProtocolVersion,
            Id = id ?? ExtensionWorkerProtocol.DefaultRequestId,
            Error = new ExtensionWorkerErrorObject(
                code,
                message,
                new ExtensionWorkerErrorData(
                    diagnosticCode,
                    status.ToString(),
                    detail,
                    ExtensionWorkerProtocol.ToWireDiagnostics(diagnostics)))
        };
        string json = JsonSerializer.Serialize(envelope, ExtensionWorkerProtocol.SerializerOptions);
        if (!string.IsNullOrWhiteSpace(responseJsonFile))
        {
            await File.WriteAllTextAsync(responseJsonFile, json, new UTF8Encoding(false)).ConfigureAwait(false);
        }

        await stdout.WriteLineAsync(json).ConfigureAwait(false);
        await stdout.FlushAsync().ConfigureAwait(false);
    }

    private static ExtensionDiagnostic? FindFirstError(IReadOnlyList<ExtensionDiagnostic> diagnostics)
    {
        for (int i = 0; i < diagnostics.Count; i++)
        {
            if (diagnostics[i].Severity == ExtensionDiagnosticSeverity.Error)
            {
                return diagnostics[i];
            }
        }

        return null;
    }

    private static string? TryReadAssemblySimpleName(string assemblyPath)
    {
        try
        {
            return AssemblyName.GetAssemblyName(assemblyPath).Name;
        }
        catch
        {
            return null;
        }
    }

    private static bool FixedTimeEqualsHex(string expectedHex, string actualHex)
    {
        byte[] a = Encoding.ASCII.GetBytes(expectedHex.Trim().ToLowerInvariant());
        byte[] b = Encoding.ASCII.GetBytes(actualHex.Trim().ToLowerInvariant());
        return a.Length == b.Length && CryptographicOperations.FixedTimeEquals(a, b);
    }

    private static string? GetOptionalString(JsonElement obj, string name)
        => obj.TryGetProperty(name, out JsonElement el) && el.ValueKind == JsonValueKind.String ? el.GetString() : null;

    private static bool GetOptionalBool(JsonElement obj, string name, bool defaultValue)
    {
        if (!obj.TryGetProperty(name, out JsonElement el))
        {
            return defaultValue;
        }

        return el.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            _ => defaultValue
        };
    }

    private static long GetOptionalInt64(JsonElement obj, string name, long defaultValue)
        => obj.TryGetProperty(name, out JsonElement el) && el.ValueKind == JsonValueKind.Number && el.TryGetInt64(out long v) ? v : defaultValue;

    private static int? GetOptionalNullableInt32(JsonElement obj, string name)
        => obj.TryGetProperty(name, out JsonElement el) && el.ValueKind == JsonValueKind.Number && el.TryGetInt32(out int v) ? v : null;
}

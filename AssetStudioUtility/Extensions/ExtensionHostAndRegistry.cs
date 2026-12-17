#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace AssetStudio.Extensions;

/// <summary>
/// Deterministic conflict resolution record produced when multiple enabled extensions
/// declare support for the same capability kind and format identifier.
/// </summary>
public sealed record ExtensionConflictResolution(
    ExtensionCapabilityKind CapabilityKind,
    string FormatId,
    string SelectedExtensionId,
    IReadOnlyList<string> CompetingExtensionIds,
    string ResolutionRule,
    ExtensionDiagnostic Diagnostic);

/// <summary>
/// Immutable snapshot of a registered extension entry in <see cref="ExtensionRegistry"/>.
/// </summary>
public sealed class RegisteredExtensionEntry
{
    public RegisteredExtensionEntry(
        ExtensionManifest manifest,
        string? packageRootDirectory,
        ExtensionPackageVerificationResult verification,
        IAssetStudioExtension? instance,
        bool isEnabled)
    {
        Manifest = manifest ?? throw new ArgumentNullException(nameof(manifest));
        PackageRootDirectory = packageRootDirectory;
        Verification = verification ?? throw new ArgumentNullException(nameof(verification));
        Instance = instance;
        IsEnabled = isEnabled;
    }

    public ExtensionManifest Manifest { get; }
    public string? PackageRootDirectory { get; }
    public ExtensionPackageVerificationResult Verification { get; }
    public IAssetStudioExtension? Instance { get; }
    public bool IsEnabled { get; internal set; }
    public bool IsInitialized { get; internal set; }
    public ExtensionDiagnostic? LastFault { get; internal set; }
}

/// <summary>
/// Request payload sent to an out-of-process extension worker via <see cref="IOutOfProcessExtensionRunner"/>.
/// </summary>
public sealed record OutOfProcessInvocationRequest(
    string ExtensionId,
    string EntryAssemblyPath,
    string EntryType,
    string Method,
    string PayloadJson,
    ExtensionResourceBudget Budget);

/// <summary>
/// Response returned by an out-of-process extension worker via <see cref="IOutOfProcessExtensionRunner"/>.
/// </summary>
public sealed record OutOfProcessInvocationResponse(
    ExtensionOperationStatus Status,
    string? PayloadJson,
    string? ErrorMessage,
    int? ExitCode,
    bool WasTerminatedForTimeout,
    IReadOnlyList<ExtensionDiagnostic> Diagnostics);

/// <summary>
/// Executes <see cref="ExtensionIsolationMode.IsolatedOutOfProcess"/> extensions in a separate
/// OS process boundary with timeout, output/memory budget enforcement, forced termination, and clean host recovery.
/// </summary>
/// <remarks>
/// SECURITY BOUNDARY: Managed <see cref="System.Runtime.Loader.AssemblyLoadContext"/> instances
/// are a dependency and unloading mechanism only and are NEVER treated as a security sandbox.
/// Untrusted or high-risk extensions must run through <see cref="IOutOfProcessExtensionRunner"/>
/// so crashes, hangs, or resource exhaustion are contained to the child OS process.
/// </remarks>
public interface IOutOfProcessExtensionRunner
{
    Task<OutOfProcessInvocationResponse> InvokeAsync(
        OutOfProcessInvocationRequest request,
        CancellationToken cancellationToken);
}

/// <summary>
/// Default process-based JSON-RPC 2.0 over stdio runner for <see cref="ExtensionIsolationMode.IsolatedOutOfProcess"/>.
/// Enforces wall-clock timeout, maximum stdout byte budget, scoped working directory, forced process-tree
/// termination on hang/timeout, and clean host recovery.
/// </summary>
public sealed class ProcessJsonRpcExtensionRunner : IOutOfProcessExtensionRunner
{
    private readonly Func<OutOfProcessInvocationRequest, ProcessStartInfo> _startInfoFactory;

    /// <summary>
    /// Creates a runner using the default <c>dotnet</c> worker launch configuration, or a custom
    /// <paramref name="startInfoFactory"/> for specialized worker hosts and deterministic testing.
    /// </summary>
    public ProcessJsonRpcExtensionRunner(Func<OutOfProcessInvocationRequest, ProcessStartInfo>? startInfoFactory = null)
    {
        _startInfoFactory = startInfoFactory ?? CreateDefaultStartInfo;
    }

    public async Task<OutOfProcessInvocationResponse> InvokeAsync(
        OutOfProcessInvocationRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        var diagnostics = new List<ExtensionDiagnostic>();
        ExtensionResourceBudget budget = request.Budget ?? ExtensionResourceBudget.Default;
        TimeSpan timeout = budget.Timeout > TimeSpan.Zero ? budget.Timeout : TimeSpan.FromSeconds(30);
        long maxOutputBytes = budget.MaxOutputBytes > 0 ? budget.MaxOutputBytes : 16L * 1024 * 1024;

        ProcessStartInfo psi = _startInfoFactory(request);
        psi.RedirectStandardInput = true;
        psi.RedirectStandardOutput = true;
        psi.RedirectStandardError = true;
        psi.UseShellExecute = false;
        psi.CreateNoWindow = true;

        // Propagate explicit resource budgets to the isolated worker process via environment variables.
        psi.Environment["ASSETSTUDIO_EXT_ID"] = request.ExtensionId;
        psi.Environment["ASSETSTUDIO_EXT_MAX_MEMORY_BYTES"] = budget.MaxMemoryBytes.ToString();
        psi.Environment["ASSETSTUDIO_EXT_MAX_OUTPUT_BYTES"] = maxOutputBytes.ToString();
        psi.Environment["ASSETSTUDIO_EXT_MAX_OPEN_FILES"] = budget.MaxOpenFiles.ToString();
        if (!string.IsNullOrWhiteSpace(budget.ScopedOutputRoot))
        {
            psi.Environment["ASSETSTUDIO_EXT_OUTPUT_ROOT"] = budget.ScopedOutputRoot;
        }

        using var process = new Process { StartInfo = psi };
        try
        {
            if (!process.Start())
            {
                diagnostics.Add(new ExtensionDiagnostic(
                    "EXT_OOP_START_FAILED",
                    ExtensionDiagnosticSeverity.Error,
                    $"Failed to start isolated worker process for extension '{request.ExtensionId}'.",
                    request.ExtensionId));
                return new OutOfProcessInvocationResponse(
                    ExtensionOperationStatus.Faulted,
                    PayloadJson: null,
                    ErrorMessage: "Failed to start isolated worker process.",
                    ExitCode: null,
                    WasTerminatedForTimeout: false,
                    Diagnostics: diagnostics);
            }
        }
        catch (Exception ex)
        {
            diagnostics.Add(new ExtensionDiagnostic(
                "EXT_OOP_START_EXCEPTION",
                ExtensionDiagnosticSeverity.Error,
                $"Exception starting isolated worker for '{request.ExtensionId}': {ex.Message}",
                request.ExtensionId));
            return new OutOfProcessInvocationResponse(
                ExtensionOperationStatus.Faulted,
                PayloadJson: null,
                ErrorMessage: ex.Message,
                ExitCode: null,
                WasTerminatedForTimeout: false,
                Diagnostics: diagnostics);
        }

        using var timeoutCts = new CancellationTokenSource(timeout);
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token);

        try
        {
            string rpcEnvelope = JsonSerializer.Serialize(new
            {
                jsonrpc = "2.0",
                id = 1,
                method = request.Method,
                @params = new
                {
                    extensionId = request.ExtensionId,
                    entryAssembly = request.EntryAssemblyPath,
                    entryType = request.EntryType,
                    payloadJson = request.PayloadJson
                }
            });

            Task<string> stdoutTask = ReadStreamBoundedAsync(process.StandardOutput, maxOutputBytes, linkedCts.Token);
            Task<string> stderrTask = ReadStreamBoundedAsync(process.StandardError, 256 * 1024, linkedCts.Token);

            try
            {
                await process.StandardInput.WriteLineAsync(rpcEnvelope.AsMemory(), linkedCts.Token).ConfigureAwait(false);
                await process.StandardInput.FlushAsync(linkedCts.Token).ConfigureAwait(false);
            }
            catch (IOException)
            {
                // Child may exit before reading stdin; handle exit code and stderr below.
            }
            finally
            {
                try
                {
                    process.StandardInput.Close();
                }
                catch
                {
                    // Ignore already-closed stdin.
                }
            }

            await process.WaitForExitAsync(linkedCts.Token).ConfigureAwait(false);
            string stdout = await stdoutTask.ConfigureAwait(false);
            string stderr = await stderrTask.ConfigureAwait(false);

            if (process.ExitCode != 0)
            {
                string detail = string.IsNullOrWhiteSpace(stderr) ? $"Exit code {process.ExitCode}" : stderr.Trim();
                diagnostics.Add(new ExtensionDiagnostic(
                    "EXT_OOP_NONZERO_EXIT",
                    ExtensionDiagnosticSeverity.Error,
                    $"Isolated worker for '{request.ExtensionId}' exited with code {process.ExitCode}.",
                    request.ExtensionId,
                    detail));
                return new OutOfProcessInvocationResponse(
                    ExtensionOperationStatus.Faulted,
                    PayloadJson: null,
                    ErrorMessage: detail,
                    ExitCode: process.ExitCode,
                    WasTerminatedForTimeout: false,
                    Diagnostics: diagnostics);
            }

            return ParseRpcResponse(request.ExtensionId, stdout, process.ExitCode, diagnostics);
        }
        catch (OperationCanceledException)
        {
            TryKillProcessTree(process);

            bool timedOut = timeoutCts.IsCancellationRequested && !cancellationToken.IsCancellationRequested;
            if (timedOut)
            {
                diagnostics.Add(new ExtensionDiagnostic(
                    "EXT_OOP_TIMEOUT",
                    ExtensionDiagnosticSeverity.Error,
                    $"Isolated worker for '{request.ExtensionId}' exceeded timeout ({timeout.TotalMilliseconds:F0} ms) and was terminated.",
                    request.ExtensionId));
                return new OutOfProcessInvocationResponse(
                    ExtensionOperationStatus.TimedOut,
                    PayloadJson: null,
                    ErrorMessage: $"Isolated worker timed out after {timeout.TotalMilliseconds:F0} ms.",
                    ExitCode: null,
                    WasTerminatedForTimeout: true,
                    Diagnostics: diagnostics);
            }

            diagnostics.Add(new ExtensionDiagnostic(
                "EXT_OOP_CANCELLED",
                ExtensionDiagnosticSeverity.Warning,
                $"Isolated worker for '{request.ExtensionId}' was cancelled and terminated.",
                request.ExtensionId));
            return new OutOfProcessInvocationResponse(
                ExtensionOperationStatus.Cancelled,
                PayloadJson: null,
                ErrorMessage: "Isolated worker execution was cancelled.",
                ExitCode: null,
                WasTerminatedForTimeout: false,
                Diagnostics: diagnostics);
        }
        catch (InvalidOperationException budgetEx)
        {
            TryKillProcessTree(process);
            diagnostics.Add(new ExtensionDiagnostic(
                "EXT_OOP_BUDGET_EXCEEDED",
                ExtensionDiagnosticSeverity.Error,
                budgetEx.Message,
                request.ExtensionId));
            return new OutOfProcessInvocationResponse(
                ExtensionOperationStatus.Faulted,
                PayloadJson: null,
                ErrorMessage: budgetEx.Message,
                ExitCode: null,
                WasTerminatedForTimeout: false,
                Diagnostics: diagnostics);
        }
        catch (Exception ex)
        {
            TryKillProcessTree(process);
            diagnostics.Add(new ExtensionDiagnostic(
                "EXT_OOP_UNHANDLED",
                ExtensionDiagnosticSeverity.Error,
                $"Isolated worker for '{request.ExtensionId}' failed: {ex.Message}",
                request.ExtensionId));
            return new OutOfProcessInvocationResponse(
                ExtensionOperationStatus.Faulted,
                PayloadJson: null,
                ErrorMessage: ex.Message,
                ExitCode: null,
                WasTerminatedForTimeout: false,
                Diagnostics: diagnostics);
        }
    }

    private static OutOfProcessInvocationResponse ParseRpcResponse(
        string extensionId,
        string stdout,
        int exitCode,
        List<ExtensionDiagnostic> diagnostics)
    {
        string trimmed = stdout.Trim();
        if (string.IsNullOrEmpty(trimmed))
        {
            diagnostics.Add(new ExtensionDiagnostic(
                "EXT_OOP_EMPTY_RESPONSE",
                ExtensionDiagnosticSeverity.Error,
                $"Isolated worker for '{extensionId}' produced an empty JSON-RPC response.",
                extensionId));
            return new OutOfProcessInvocationResponse(
                ExtensionOperationStatus.Faulted,
                PayloadJson: null,
                ErrorMessage: "Empty JSON-RPC response from isolated worker.",
                ExitCode: exitCode,
                WasTerminatedForTimeout: false,
                Diagnostics: diagnostics);
        }

        try
        {
            using JsonDocument doc = JsonDocument.Parse(trimmed);
            JsonElement root = doc.RootElement;

            if (root.TryGetProperty("error", out JsonElement errorElem) && errorElem.ValueKind != JsonValueKind.Null)
            {
                string errMsg = errorElem.TryGetProperty("message", out JsonElement msgElem)
                    ? (msgElem.GetString() ?? "Remote worker error")
                    : errorElem.GetRawText();
                diagnostics.Add(new ExtensionDiagnostic(
                    "EXT_OOP_RPC_ERROR",
                    ExtensionDiagnosticSeverity.Error,
                    errMsg,
                    extensionId));
                return new OutOfProcessInvocationResponse(
                    ExtensionOperationStatus.Failed,
                    PayloadJson: null,
                    ErrorMessage: errMsg,
                    ExitCode: exitCode,
                    WasTerminatedForTimeout: false,
                    Diagnostics: diagnostics);
            }

            if (root.TryGetProperty("result", out JsonElement resultElem))
            {
                return new OutOfProcessInvocationResponse(
                    ExtensionOperationStatus.Succeeded,
                    PayloadJson: resultElem.GetRawText(),
                    ErrorMessage: null,
                    ExitCode: exitCode,
                    WasTerminatedForTimeout: false,
                    Diagnostics: diagnostics);
            }

            return new OutOfProcessInvocationResponse(
                ExtensionOperationStatus.Succeeded,
                PayloadJson: trimmed,
                ErrorMessage: null,
                ExitCode: exitCode,
                WasTerminatedForTimeout: false,
                Diagnostics: diagnostics);
        }
        catch (JsonException jex)
        {
            diagnostics.Add(new ExtensionDiagnostic(
                "EXT_OOP_INVALID_JSON",
                ExtensionDiagnosticSeverity.Error,
                $"Isolated worker for '{extensionId}' returned malformed JSON: {jex.Message}",
                extensionId));
            return new OutOfProcessInvocationResponse(
                ExtensionOperationStatus.Faulted,
                PayloadJson: null,
                ErrorMessage: $"Malformed JSON-RPC response: {jex.Message}",
                ExitCode: exitCode,
                WasTerminatedForTimeout: false,
                Diagnostics: diagnostics);
        }
    }

    private static async Task<string> ReadStreamBoundedAsync(
        StreamReader reader,
        long maxBytes,
        CancellationToken cancellationToken)
    {
        var sb = new StringBuilder();
        char[] buffer = new char[4096];
        long totalChars = 0;
        long maxChars = Math.Max(1024L, maxBytes);

        while (true)
        {
            int read = await reader.ReadAsync(buffer.AsMemory(0, buffer.Length), cancellationToken).ConfigureAwait(false);
            if (read <= 0)
            {
                break;
            }

            totalChars += read;
            if (totalChars > maxChars)
            {
                throw new InvalidOperationException($"Isolated worker stdout exceeded output budget of {maxBytes} bytes.");
            }

            sb.Append(buffer, 0, read);
        }

        return sb.ToString();
    }

    private static void TryKillProcessTree(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                process.WaitForExit(2000);
            }
        }
        catch
        {
            // Process may have exited concurrently.
        }
    }

    private static ProcessStartInfo CreateDefaultStartInfo(OutOfProcessInvocationRequest request)
    {
        var psi = new ProcessStartInfo("dotnet");
        psi.ArgumentList.Add(request.EntryAssemblyPath);
        psi.ArgumentList.Add("--jsonrpc-stdio");
        return psi;
    }
}

/// <summary>
/// Central registry and host lifecycle manager for AssetStudio extensions.
/// Handles safe directory discovery, pre-load API compatibility &amp; SHA-256 verification,
/// enable/disable state, deterministic capability conflict resolution, in-process exception
/// isolation, and out-of-process worker delegation.
/// </summary>
/// <remarks>
/// SECURITY BOUNDARY:
/// <list type="bullet">
///   <item>
///     <description>
///       Managed <see cref="System.Runtime.Loader.AssemblyLoadContext"/> is NOT a security sandbox
///       and must never be relied upon to isolate untrusted code from host memory or OS APIs.
///     </description>
///   </item>
///   <item>
///     <description>
///       <see cref="ExtensionIsolationMode.TrustedInProcess"/> executes inside the host process with
///       structured exception isolation and transactional write staging so a throwing extension cannot
///       corrupt loaded project state or destination files.
///     </description>
///   </item>
///   <item>
///     <description>
///       <see cref="ExtensionIsolationMode.IsolatedOutOfProcess"/> executes via
///       <see cref="IOutOfProcessExtensionRunner"/> in a separate OS process with enforced timeouts,
///       output budgets, forced process-tree termination on hang, and clean host recovery.
///     </description>
///   </item>
/// </list>
/// </remarks>
public sealed class ExtensionRegistry : IDisposable
{
    public const string ManifestFileName = "extension.json";

    private readonly record struct CapabilityKey(ExtensionCapabilityKind Kind, string NormalizedFormatId);

    private readonly record struct IndexedCandidate(
        string ExtensionId,
        int Priority,
        ExtensionCapabilityDescriptor Descriptor);

    private readonly object _sync = new();
    private readonly ExtensionApiVersion _hostApiVersion;
    private readonly IOutOfProcessExtensionRunner _outOfProcessRunner;
    private readonly Dictionary<string, RegisteredExtensionEntry> _entries = new(StringComparer.Ordinal);
    private readonly Dictionary<CapabilityKey, string> _userPins = new();
    private Dictionary<CapabilityKey, List<IndexedCandidate>>? _capabilityIndex;
    private bool _disposed;

    public ExtensionRegistry(
        ExtensionApiVersion? hostApiVersion = null,
        IOutOfProcessExtensionRunner? outOfProcessRunner = null)
    {
        _hostApiVersion = hostApiVersion ?? ExtensionApiVersion.CurrentApiVersion;
        _outOfProcessRunner = outOfProcessRunner ?? new ProcessJsonRpcExtensionRunner();
        Diagnostics = new ExtensionDiagnosticSink();
    }

    public ExtensionApiVersion HostApiVersion => _hostApiVersion;
    public ExtensionDiagnosticSink Diagnostics { get; }

    /// <summary>
    /// Safely scans <paramref name="extensionsRootDirectory"/> for extension subdirectories containing
    /// <c>extension.json</c> manifests, validating paths via <see cref="SafePathValidator"/> and verifying
    /// API compatibility and SHA-256 integrity BEFORE loading or executing any extension code.
    /// </summary>
    public IReadOnlyList<RegisteredExtensionEntry> DiscoverFromDirectory(
        string extensionsRootDirectory,
        bool requireIntegrityCheck = true)
    {
        ThrowIfDisposed();

        if (string.IsNullOrWhiteSpace(extensionsRootDirectory))
        {
            throw new ArgumentException("Extensions root directory is required.", nameof(extensionsRootDirectory));
        }

        if (!Directory.Exists(extensionsRootDirectory))
        {
            Diagnostics.Warn(
                "EXT_DISCOVERY_ROOT_MISSING",
                $"Extensions directory '{extensionsRootDirectory}' does not exist.");
            return Array.Empty<RegisteredExtensionEntry>();
        }

        string normalizedRoot = Path.GetFullPath(extensionsRootDirectory);
        var discovered = new List<RegisteredExtensionEntry>();

        string[] candidateDirs = Directory.GetDirectories(normalizedRoot);
        Array.Sort(candidateDirs, StringComparer.Ordinal);

        for (int i = 0; i < candidateDirs.Length; i++)
        {
            string packageDir = candidateDirs[i];
            if (!SafePathValidator.TryValidateTargetWithinRoot(
                    normalizedRoot,
                    packageDir,
                    out string? dirError,
                    allowEqualToRoot: false))
            {
                Diagnostics.Error(
                    "EXT_DISCOVERY_UNSAFE_DIR",
                    $"Skipped unsafe extension directory '{packageDir}': {dirError}");
                continue;
            }

            if (!SafePathValidator.TryResolveSafeOutputPath(
                    packageDir,
                    ManifestFileName,
                    out string manifestPath,
                    out string? manifestPathError))
            {
                Diagnostics.Error(
                    "EXT_DISCOVERY_UNSAFE_MANIFEST",
                    $"Skipped unsafe manifest path in '{packageDir}': {manifestPathError}");
                continue;
            }

            if (!File.Exists(manifestPath))
            {
                continue;
            }

            try
            {
                string json = File.ReadAllText(manifestPath, Encoding.UTF8);
                ExtensionManifest manifest = ExtensionManifest.FromJson(json);
                ExtensionPackageVerificationResult verification = RegisterManifestInternal(
                    manifest,
                    instance: null,
                    packageRootDirectory: packageDir,
                    requireIntegrityCheck: requireIntegrityCheck,
                    out RegisteredExtensionEntry? entry);

                if (verification.IsValid && entry is not null)
                {
                    discovered.Add(entry);
                }
            }
            catch (Exception ex)
            {
                Diagnostics.Error(
                    "EXT_DISCOVERY_MANIFEST_PARSE",
                    $"Failed to parse manifest '{manifestPath}': {ex.Message}");
            }
        }

        return discovered;
    }

    /// <summary>
    /// Verifies and registers an in-process <see cref="IAssetStudioExtension"/> instance.
    /// Rejects incompatible API versions or invalid manifests BEFORE initialization or execution.
    /// </summary>
    public ExtensionPackageVerificationResult RegisterInProcess(
        ExtensionManifest manifest,
        IAssetStudioExtension instance,
        string? packageRootDirectory = null,
        bool requireIntegrityCheck = false)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(manifest);
        ArgumentNullException.ThrowIfNull(instance);

        return RegisterManifestInternal(
            manifest,
            instance,
            packageRootDirectory,
            requireIntegrityCheck,
            out _);
    }

    /// <summary>
    /// Verifies and registers an extension manifest (for example, an <see cref="ExtensionIsolationMode.IsolatedOutOfProcess"/>
    /// package) without loading any assembly in-process.
    /// </summary>
    public ExtensionPackageVerificationResult RegisterManifest(
        ExtensionManifest manifest,
        string? packageRootDirectory = null,
        bool requireIntegrityCheck = true)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(manifest);

        return RegisterManifestInternal(
            manifest,
            instance: null,
            packageRootDirectory,
            requireIntegrityCheck,
            out _);
    }

    public bool Enable(string extensionId)
    {
        ThrowIfDisposed();
        lock (_sync)
        {
            if (!_entries.TryGetValue(extensionId, out RegisteredExtensionEntry? entry))
            {
                return false;
            }

            if (!entry.Verification.IsValid)
            {
                Diagnostics.Error(
                    "EXT_ENABLE_UNVERIFIED",
                    $"Cannot enable extension '{extensionId}' because manifest verification failed.",
                    extensionId);
                return false;
            }

            entry.IsEnabled = true;
            _capabilityIndex = null;
            return true;
        }
    }

    public bool Disable(string extensionId)
    {
        ThrowIfDisposed();
        lock (_sync)
        {
            if (!_entries.TryGetValue(extensionId, out RegisteredExtensionEntry? entry))
            {
                return false;
            }

            entry.IsEnabled = false;
            _capabilityIndex = null;
            return true;
        }
    }

    public bool Unregister(string extensionId, bool disposeInstance = false)
    {
        ThrowIfDisposed();
        if (string.IsNullOrWhiteSpace(extensionId))
        {
            return false;
        }

        RegisteredExtensionEntry? removed;
        lock (_sync)
        {
            if (!_entries.Remove(extensionId, out removed))
            {
                return false;
            }

            _capabilityIndex = null;
        }

        if (disposeInstance && removed?.Instance is not null)
        {
            try
            {
                removed.Instance.Dispose();
            }
            catch
            {
            }
        }

        return true;
    }

    public bool IsEnabled(string extensionId)
    {
        lock (_sync)
        {
            return _entries.TryGetValue(extensionId, out RegisteredExtensionEntry? entry) && entry.IsEnabled;
        }
    }

    public bool TryGetEntry(string extensionId, out RegisteredExtensionEntry? entry)
    {
        lock (_sync)
        {
            return _entries.TryGetValue(extensionId, out entry);
        }
    }

    public IReadOnlyList<RegisteredExtensionEntry> GetAllEntries()
    {
        lock (_sync)
        {
            var result = new List<RegisteredExtensionEntry>(_entries.Count);
            foreach (RegisteredExtensionEntry entry in _entries.Values)
            {
                result.Add(entry);
            }

            result.Sort((a, b) => string.CompareOrdinal(a.Manifest.Id, b.Manifest.Id));
            return result;
        }
    }

    /// <summary>
    /// Pins a specific extension ID for a capability kind and format identifier as a tie-breaker
    /// when multiple extensions share the same priority.
    /// </summary>
    public void PinExtension(ExtensionCapabilityKind capabilityKind, string formatId, string extensionId)
    {
        ThrowIfDisposed();
        if (string.IsNullOrWhiteSpace(formatId))
        {
            throw new ArgumentException("Format ID is required.", nameof(formatId));
        }

        if (string.IsNullOrWhiteSpace(extensionId))
        {
            throw new ArgumentException("Extension ID is required.", nameof(extensionId));
        }

        lock (_sync)
        {
            _userPins[new CapabilityKey(capabilityKind, NormalizeFormatId(formatId))] = extensionId;
            _capabilityIndex = null;
        }
    }

    public void ClearPin(ExtensionCapabilityKind capabilityKind, string formatId)
    {
        ThrowIfDisposed();
        lock (_sync)
        {
            _userPins.Remove(new CapabilityKey(capabilityKind, NormalizeFormatId(formatId)));
            _capabilityIndex = null;
        }
    }

    /// <summary>
    /// Resolves the active extension for <paramref name="capabilityKind"/> and <paramref name="formatId"/>
    /// in O(1) amortized time using deterministic conflict resolution:
    /// <c>highest priority -&gt; explicit user pin -&gt; lexical ID</c>.
    /// Emits an <see cref="ExtensionConflictResolution"/> diagnostic whenever multiple enabled extensions match.
    /// </summary>
    public RegisteredExtensionEntry? ResolveCapability(
        ExtensionCapabilityKind capabilityKind,
        string formatId,
        out ExtensionConflictResolution? conflictResolution)
    {
        ThrowIfDisposed();
        conflictResolution = null;

        if (string.IsNullOrWhiteSpace(formatId))
        {
            return null;
        }

        string normalizedFormat = NormalizeFormatId(formatId);
        var key = new CapabilityKey(capabilityKind, normalizedFormat);

        lock (_sync)
        {
            Dictionary<CapabilityKey, List<IndexedCandidate>> index = EnsureCapabilityIndexLocked();
            if (!index.TryGetValue(key, out List<IndexedCandidate>? candidates) || candidates.Count == 0)
            {
                return null;
            }

            IndexedCandidate winner = candidates[0];
            if (candidates.Count > 1)
            {
                string[] competing = new string[candidates.Count];
                for (int i = 0; i < candidates.Count; i++)
                {
                    competing[i] = candidates[i].ExtensionId;
                }

                string rule = DetermineResolutionRuleLocked(key, candidates[0], candidates[1]);
                var diag = new ExtensionDiagnostic(
                    "EXT_CAPABILITY_CONFLICT",
                    ExtensionDiagnosticSeverity.Warning,
                    $"Multiple extensions declare {capabilityKind} for '{normalizedFormat}' ({string.Join(", ", competing)}). Selected '{winner.ExtensionId}' by {rule}.",
                    winner.ExtensionId);
                Diagnostics.Add(diag);

                conflictResolution = new ExtensionConflictResolution(
                    capabilityKind,
                    normalizedFormat,
                    winner.ExtensionId,
                    competing,
                    rule,
                    diag);
            }

            return _entries.TryGetValue(winner.ExtensionId, out RegisteredExtensionEntry? entry) ? entry : null;
        }
    }

    /// <summary>
    /// Executes a <see cref="ExtensionIsolationMode.TrustedInProcess"/> extension action with
    /// structured exception isolation so a throwing extension cannot crash the host or corrupt other extensions.
    /// </summary>
    public async ValueTask<ExtensionResult<TResult>> ExecuteInProcessAsync<TExtension, TResult>(
        string extensionId,
        Func<TExtension, ExtensionOperationContext, ValueTask<ExtensionResult<TResult>>> action,
        ExtensionOperationContext context)
        where TExtension : class, IAssetStudioExtension
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(action);
        ArgumentNullException.ThrowIfNull(context);

        RegisteredExtensionEntry? entry;
        lock (_sync)
        {
            _entries.TryGetValue(extensionId, out entry);
        }

        if (entry is null)
        {
            return ExtensionResult<TResult>.Failure($"Extension '{extensionId}' is not registered.");
        }

        if (!entry.IsEnabled)
        {
            return ExtensionResult<TResult>.Failure($"Extension '{extensionId}' is disabled.");
        }

        if (!entry.Verification.IsValid)
        {
            return ExtensionResult<TResult>.Failure(
                $"Extension '{extensionId}' failed verification and cannot execute.",
                entry.Verification.Diagnostics);
        }

        if (entry.Manifest.IsolationMode != ExtensionIsolationMode.TrustedInProcess)
        {
            return ExtensionResult<TResult>.Failure(
                $"Extension '{extensionId}' is configured for {entry.Manifest.IsolationMode} and cannot execute in-process.");
        }

        if (TryMapRequiredCapability(typeof(TExtension), out ExtensionCapabilityKind requiredCapability)
            && !entry.Manifest.HasDeclaredCapability(requiredCapability))
        {
            var deniedDiag = new ExtensionDiagnostic(
                "EXT_CAPABILITY_DENIED",
                ExtensionDiagnosticSeverity.Error,
                $"Extension '{extensionId}' does not declare capability '{requiredCapability}' in its manifest allowlist.",
                extensionId);
            context.Diagnostics.Add(deniedDiag);
            Diagnostics.Add(deniedDiag);
            return ExtensionResult<TResult>.Failure(deniedDiag.Message, context.Diagnostics.Snapshot());
        }

        if (entry.Instance is not TExtension typedExtension)
        {
            var unsupportedDiag = new ExtensionDiagnostic(
                "EXT_CAPABILITY_UNSUPPORTED",
                ExtensionDiagnosticSeverity.Error,
                $"Extension '{extensionId}' does not implement {typeof(TExtension).Name}.",
                extensionId);
            context.Diagnostics.Add(unsupportedDiag);
            return ExtensionResult<TResult>.Unsupported(
                unsupportedDiag.Message,
                context.Diagnostics.Snapshot());
        }

        TimeSpan timeout = context.Budget.Timeout;
        bool enforceTimeout = timeout > TimeSpan.Zero && timeout != Timeout.InfiniteTimeSpan;
        using CancellationTokenSource? timeoutCts = enforceTimeout ? new CancellationTokenSource(timeout) : null;
        using CancellationTokenSource? linkedCts = timeoutCts is not null
            ? CancellationTokenSource.CreateLinkedTokenSource(context.CancellationToken, timeoutCts.Token)
            : null;

        ExtensionOperationContext executionContext = linkedCts is not null
            ? new ExtensionOperationContext(
                cancellationToken: linkedCts.Token,
                progress: context.Progress,
                budget: context.Budget,
                diagnostics: context.Diagnostics,
                parameters: context.Parameters)
            : context;

        try
        {
            context.ThrowIfCancellationRequested();

            Task<ExtensionResult<TResult>> invocationTask = enforceTimeout
                ? Task.Run(async () =>
                {
                    if (!entry.IsInitialized)
                    {
                        await typedExtension.InitializeAsync(executionContext).ConfigureAwait(false);
                        entry.IsInitialized = true;
                    }

                    return await action(typedExtension, executionContext).ConfigureAwait(false);
                })
                : ExecuteDirectAsync(entry, typedExtension, action, executionContext);

            if (enforceTimeout)
            {
                using var waitCts = CancellationTokenSource.CreateLinkedTokenSource(linkedCts!.Token);
                Task waitTask = Task.Delay(Timeout.InfiniteTimeSpan, waitCts.Token);
                Task completed;
                try
                {
                    completed = await Task.WhenAny(invocationTask, waitTask).ConfigureAwait(false);
                }
                finally
                {
                    try
                    {
                        waitCts.Cancel();
                    }
                    catch
                    {
                    }
                }

                if (!ReferenceEquals(completed, invocationTask))
                {
                    if (context.CancellationToken.IsCancellationRequested)
                    {
                        ObserveAbandonedTask(invocationTask);
                        return ExtensionResult<TResult>.Cancelled(context.Diagnostics.Snapshot());
                    }

                    try
                    {
                        timeoutCts!.Cancel();
                    }
                    catch
                    {
                    }

                    ObserveAbandonedTask(invocationTask);
                    var timeoutDiag = new ExtensionDiagnostic(
                        "EXT_INPROCESS_TIMEOUT",
                        ExtensionDiagnosticSeverity.Error,
                        $"In-process extension '{extensionId}' exceeded timeout ({timeout.TotalMilliseconds:F0} ms).",
                        extensionId);
                    entry.LastFault = timeoutDiag;
                    context.Diagnostics.Add(timeoutDiag);
                    Diagnostics.Add(timeoutDiag);
                    return ExtensionResult<TResult>.TimedOut(timeoutDiag.Message, context.Diagnostics.Snapshot());
                }
            }

            return await invocationTask.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            if (timeoutCts is not null && timeoutCts.IsCancellationRequested && !context.CancellationToken.IsCancellationRequested)
            {
                var timeoutDiag = new ExtensionDiagnostic(
                    "EXT_INPROCESS_TIMEOUT",
                    ExtensionDiagnosticSeverity.Error,
                    $"In-process extension '{extensionId}' exceeded timeout ({timeout.TotalMilliseconds:F0} ms).",
                    extensionId);
                entry.LastFault = timeoutDiag;
                context.Diagnostics.Add(timeoutDiag);
                Diagnostics.Add(timeoutDiag);
                return ExtensionResult<TResult>.TimedOut(timeoutDiag.Message, context.Diagnostics.Snapshot());
            }

            return ExtensionResult<TResult>.Cancelled(context.Diagnostics.Snapshot());
        }
        catch (Exception ex)
        {
            var fault = new ExtensionDiagnostic(
                "EXT_INPROCESS_FAULT",
                ExtensionDiagnosticSeverity.Error,
                $"In-process extension '{extensionId}' threw {ex.GetType().Name}: {ex.Message}",
                extensionId,
                ex.StackTrace);
            entry.LastFault = fault;
            context.Diagnostics.Add(fault);
            Diagnostics.Add(fault);
            return ExtensionResult<TResult>.Faulted(fault.Message, context.Diagnostics.Snapshot());
        }
    }

    private static async Task<ExtensionResult<TResult>> ExecuteDirectAsync<TExtension, TResult>(
        RegisteredExtensionEntry entry,
        TExtension typedExtension,
        Func<TExtension, ExtensionOperationContext, ValueTask<ExtensionResult<TResult>>> action,
        ExtensionOperationContext executionContext)
        where TExtension : class, IAssetStudioExtension
    {
        if (!entry.IsInitialized)
        {
            await typedExtension.InitializeAsync(executionContext).ConfigureAwait(false);
            entry.IsInitialized = true;
        }

        return await action(typedExtension, executionContext).ConfigureAwait(false);
    }

    private static void ObserveAbandonedTask(Task task)
    {
        _ = task.ContinueWith(
            static t => { _ = t.Exception; },
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    internal static bool TryMapRequiredCapability(Type extensionType, out ExtensionCapabilityKind capabilityKind)
    {
        if (extensionType == typeof(IExtensionAssetDecoder))
        {
            capabilityKind = ExtensionCapabilityKind.AssetDecoder;
            return true;
        }

        if (extensionType == typeof(IExtensionAssetExporter))
        {
            capabilityKind = ExtensionCapabilityKind.AssetExporter;
            return true;
        }

        if (extensionType == typeof(IExtensionAnalyzer))
        {
            capabilityKind = ExtensionCapabilityKind.Analyzer;
            return true;
        }

        if (extensionType == typeof(IExtensionAssetPreviewer))
        {
            capabilityKind = ExtensionCapabilityKind.AssetPreviewer;
            return true;
        }

        if (extensionType == typeof(IExtensionContainerReader))
        {
            capabilityKind = ExtensionCapabilityKind.ContainerReader;
            return true;
        }

        if (extensionType == typeof(IExtensionMaterialInterpreter))
        {
            capabilityKind = ExtensionCapabilityKind.MaterialInterpreter;
            return true;
        }

        if (extensionType == typeof(IExtensionAssetEditor))
        {
            capabilityKind = ExtensionCapabilityKind.AssetEditor;
            return true;
        }

        capabilityKind = default;
        return false;
    }

    private static bool TryMapMethodToCapability(string? method, out ExtensionCapabilityKind capabilityKind)
    {
        switch ((method ?? string.Empty).Trim().ToLowerInvariant())
        {
            case "decode":
            case "decoder":
                capabilityKind = ExtensionCapabilityKind.AssetDecoder;
                return true;
            case "export":
            case "exporter":
                capabilityKind = ExtensionCapabilityKind.AssetExporter;
                return true;
            case "analyze":
            case "analyzer":
                capabilityKind = ExtensionCapabilityKind.Analyzer;
                return true;
            case "preview":
            case "previewer":
                capabilityKind = ExtensionCapabilityKind.AssetPreviewer;
                return true;
            default:
                capabilityKind = default;
                return false;
        }
    }

    /// <summary>
    /// Executes an in-process extension write/export operation using transactional temp-file staging
    /// validated by <see cref="SafePathValidator"/> so a throwing extension NEVER corrupts or truncates
    /// existing destination files.
    /// </summary>
    public async ValueTask<ExtensionResult<string>> ExecuteTransactionalWriteAsync<TExtension>(
        string extensionId,
        string outputRootDirectory,
        string relativeDestinationPath,
        Func<TExtension, Stream, ExtensionOperationContext, ValueTask<ExtensionResult<bool>>> writeAction,
        ExtensionOperationContext context)
        where TExtension : class, IAssetStudioExtension
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(writeAction);
        ArgumentNullException.ThrowIfNull(context);

        if (!SafePathValidator.TryResolveSafeOutputPath(
                outputRootDirectory,
                relativeDestinationPath,
                out string resolvedDestPath,
                out string? pathError))
        {
            return ExtensionResult<string>.Failure($"Unsafe destination path '{relativeDestinationPath}': {pathError}");
        }

        string? destDir = Path.GetDirectoryName(resolvedDestPath);
        if (!string.IsNullOrEmpty(destDir))
        {
            Directory.CreateDirectory(destDir);
        }

        string tempPath = $"{resolvedDestPath}.exttmp.{Guid.NewGuid():N}";
        try
        {
            ExtensionResult<bool> writeResult;
            using (var tempStream = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                writeResult = await ExecuteInProcessAsync<TExtension, bool>(
                    extensionId,
                    (ext, ctx) => writeAction(ext, tempStream, ctx),
                    context).ConfigureAwait(false);
                await tempStream.FlushAsync(context.CancellationToken).ConfigureAwait(false);
            }

            if (!writeResult.IsSuccess || !writeResult.Value)
            {
                TryDeleteFileQuietly(tempPath);
                return writeResult.Status == ExtensionOperationStatus.Faulted
                    ? ExtensionResult<string>.Faulted(writeResult.ErrorMessage ?? "Extension write faulted.", writeResult.Diagnostics)
                    : writeResult.Status == ExtensionOperationStatus.TimedOut
                        ? ExtensionResult<string>.TimedOut(writeResult.ErrorMessage ?? "Extension write timed out.", writeResult.Diagnostics)
                        : writeResult.Status == ExtensionOperationStatus.Cancelled
                            ? ExtensionResult<string>.Cancelled(writeResult.Diagnostics)
                            : ExtensionResult<string>.Failure(writeResult.ErrorMessage ?? "Extension write failed.", writeResult.Diagnostics);
            }

            File.Move(tempPath, resolvedDestPath, overwrite: true);
            return ExtensionResult<string>.Success(resolvedDestPath, writeResult.Diagnostics, writeResult.Warnings);
        }
        catch (OperationCanceledException)
        {
            TryDeleteFileQuietly(tempPath);
            return ExtensionResult<string>.Cancelled(context.Diagnostics.Snapshot());
        }
        catch (Exception ex)
        {
            TryDeleteFileQuietly(tempPath);
            var fault = new ExtensionDiagnostic(
                "EXT_WRITE_ROLLBACK",
                ExtensionDiagnosticSeverity.Error,
                $"Rolled back staged write for extension '{extensionId}': {ex.Message}",
                extensionId);
            context.Diagnostics.Add(fault);
            Diagnostics.Add(fault);
            return ExtensionResult<string>.Faulted(fault.Message, context.Diagnostics.Snapshot());
        }
    }

    /// <summary>
    /// Executes an <see cref="ExtensionIsolationMode.IsolatedOutOfProcess"/> extension via the
    /// configured <see cref="IOutOfProcessExtensionRunner"/>, enforcing timeout and resource budgets
    /// and recovering cleanly on hang or crash.
    /// </summary>
    public async Task<OutOfProcessInvocationResponse> ExecuteOutOfProcessAsync(
        string extensionId,
        string method,
        string payloadJson,
        ExtensionOperationContext context)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(context);

        RegisteredExtensionEntry? entry;
        lock (_sync)
        {
            _entries.TryGetValue(extensionId, out entry);
        }

        if (entry is null)
        {
            var diag = new ExtensionDiagnostic("EXT_NOT_FOUND", ExtensionDiagnosticSeverity.Error, $"Extension '{extensionId}' is not registered.", extensionId);
            return new OutOfProcessInvocationResponse(ExtensionOperationStatus.Failed, null, diag.Message, null, false, new[] { diag });
        }

        if (!entry.IsEnabled)
        {
            var diag = new ExtensionDiagnostic("EXT_DISABLED", ExtensionDiagnosticSeverity.Error, $"Extension '{extensionId}' is disabled.", extensionId);
            return new OutOfProcessInvocationResponse(ExtensionOperationStatus.Failed, null, diag.Message, null, false, new[] { diag });
        }

        if (!entry.Verification.IsValid)
        {
            return new OutOfProcessInvocationResponse(
                ExtensionOperationStatus.Failed,
                null,
                $"Extension '{extensionId}' failed verification.",
                null,
                false,
                entry.Verification.Diagnostics);
        }

        if (entry.Manifest.IsolationMode != ExtensionIsolationMode.IsolatedOutOfProcess)
        {
            var diag = new ExtensionDiagnostic(
                "EXT_WRONG_ISOLATION",
                ExtensionDiagnosticSeverity.Error,
                $"Extension '{extensionId}' is configured as {entry.Manifest.IsolationMode}, not {ExtensionIsolationMode.IsolatedOutOfProcess}.",
                extensionId);
            return new OutOfProcessInvocationResponse(ExtensionOperationStatus.Failed, null, diag.Message, null, false, new[] { diag });
        }

        if (TryMapMethodToCapability(method, out ExtensionCapabilityKind requiredCap)
            && !entry.Manifest.HasDeclaredCapability(requiredCap))
        {
            var deniedDiag = new ExtensionDiagnostic(
                "EXT_CAPABILITY_DENIED",
                ExtensionDiagnosticSeverity.Error,
                $"Out-of-process extension '{extensionId}' does not declare capability '{requiredCap}' in its manifest allowlist.",
                extensionId);
            context.Diagnostics.Add(deniedDiag);
            Diagnostics.Add(deniedDiag);
            return new OutOfProcessInvocationResponse(ExtensionOperationStatus.Failed, null, deniedDiag.Message, null, false, new[] { deniedDiag });
        }

        string entryAssemblyPath = entry.Manifest.EntryAssembly;
        if (!string.IsNullOrWhiteSpace(entry.PackageRootDirectory)
            && SafePathValidator.TryResolveSafeOutputPath(
                entry.PackageRootDirectory,
                entry.Manifest.EntryAssembly,
                out string resolvedPath,
                out _))
        {
            entryAssemblyPath = resolvedPath;
        }

        var request = new OutOfProcessInvocationRequest(
            entry.Manifest.Id,
            entryAssemblyPath,
            entry.Manifest.EntryType,
            method,
            payloadJson,
            context.Budget);

        OutOfProcessInvocationResponse response = await _outOfProcessRunner
            .InvokeAsync(request, context.CancellationToken)
            .ConfigureAwait(false);

        for (int i = 0; i < response.Diagnostics.Count; i++)
        {
            context.Diagnostics.Add(response.Diagnostics[i]);
            Diagnostics.Add(response.Diagnostics[i]);
        }

        if (response.Status is ExtensionOperationStatus.Faulted or ExtensionOperationStatus.TimedOut)
        {
            entry.LastFault = response.Diagnostics.Count > 0
                ? response.Diagnostics[0]
                : new ExtensionDiagnostic("EXT_OOP_FAULT", ExtensionDiagnosticSeverity.Error, response.ErrorMessage ?? "Out-of-process failure.", extensionId);
        }

        return response;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        lock (_sync)
        {
            foreach (RegisteredExtensionEntry entry in _entries.Values)
            {
                try
                {
                    entry.Instance?.Dispose();
                }
                catch
                {
                    // Never allow a faulty extension's Dispose to disrupt host shutdown.
                }
            }

            _entries.Clear();
            _userPins.Clear();
            _capabilityIndex = null;
        }
    }

    private ExtensionPackageVerificationResult RegisterManifestInternal(
        ExtensionManifest manifest,
        IAssetStudioExtension? instance,
        string? packageRootDirectory,
        bool requireIntegrityCheck,
        out RegisteredExtensionEntry? createdEntry)
    {
        createdEntry = null;

        ExtensionPackageVerificationResult verification = ExtensionPackageVerifier.VerifyManifest(
            manifest,
            _hostApiVersion,
            packageRootDirectory,
            requireIntegrityCheck);

        for (int i = 0; i < verification.Diagnostics.Count; i++)
        {
            Diagnostics.Add(verification.Diagnostics[i]);
        }

        if (!verification.IsValid)
        {
            return verification;
        }

        lock (_sync)
        {
            if (_entries.ContainsKey(manifest.Id))
            {
                var dupDiag = new ExtensionDiagnostic(
                    "EXT_DUPLICATE_ID",
                    ExtensionDiagnosticSeverity.Error,
                    $"An extension with Id '{manifest.Id}' is already registered.",
                    manifest.Id);
                Diagnostics.Add(dupDiag);
                return verification with
                {
                    IsValid = false,
                    Diagnostics = new List<ExtensionDiagnostic>(verification.Diagnostics) { dupDiag }
                };
            }

            createdEntry = new RegisteredExtensionEntry(
                manifest,
                packageRootDirectory,
                verification,
                instance,
                isEnabled: true);
            _entries[manifest.Id] = createdEntry;
            _capabilityIndex = null;
        }

        return verification;
    }

    private Dictionary<CapabilityKey, List<IndexedCandidate>> EnsureCapabilityIndexLocked()
    {
        if (_capabilityIndex is not null)
        {
            return _capabilityIndex;
        }

        var index = new Dictionary<CapabilityKey, List<IndexedCandidate>>();
        foreach (RegisteredExtensionEntry entry in _entries.Values)
        {
            if (!entry.IsEnabled || !entry.Verification.IsValid)
            {
                continue;
            }

            for (int c = 0; c < entry.Manifest.Capabilities.Count; c++)
            {
                if (!entry.Manifest.Capabilities[c].TryToDescriptor(out ExtensionCapabilityDescriptor? desc, out _)
                    || desc is null)
                {
                    continue;
                }

                for (int f = 0; f < desc.FormatIds.Count; f++)
                {
                    string formatId = desc.FormatIds[f];
                    if (string.IsNullOrWhiteSpace(formatId))
                    {
                        continue;
                    }

                    var key = new CapabilityKey(desc.CapabilityKind, NormalizeFormatId(formatId));
                    if (!index.TryGetValue(key, out List<IndexedCandidate>? list))
                    {
                        list = new List<IndexedCandidate>();
                        index[key] = list;
                    }

                    list.Add(new IndexedCandidate(entry.Manifest.Id, desc.Priority, desc));
                }
            }
        }

        foreach (KeyValuePair<CapabilityKey, List<IndexedCandidate>> kvp in index)
        {
            _userPins.TryGetValue(kvp.Key, out string? pinnedId);
            kvp.Value.Sort((a, b) => CompareCandidates(a, b, pinnedId));
        }

        _capabilityIndex = index;
        return index;
    }

    private static int CompareCandidates(IndexedCandidate a, IndexedCandidate b, string? pinnedExtensionId)
    {
        // 1. Highest priority wins.
        int priorityCmp = b.Priority.CompareTo(a.Priority);
        if (priorityCmp != 0)
        {
            return priorityCmp;
        }

        // 2. Explicit user pin wins on priority tie.
        if (!string.IsNullOrEmpty(pinnedExtensionId))
        {
            bool aPinned = string.Equals(a.ExtensionId, pinnedExtensionId, StringComparison.Ordinal);
            bool bPinned = string.Equals(b.ExtensionId, pinnedExtensionId, StringComparison.Ordinal);
            if (aPinned != bPinned)
            {
                return aPinned ? -1 : 1;
            }
        }

        // 3. Deterministic lexical ID tie-breaker.
        return string.CompareOrdinal(a.ExtensionId, b.ExtensionId);
    }

    private string DetermineResolutionRuleLocked(CapabilityKey key, IndexedCandidate winner, IndexedCandidate runnerUp)
    {
        if (winner.Priority != runnerUp.Priority)
        {
            return $"highest priority ({winner.Priority} > {runnerUp.Priority})";
        }

        if (_userPins.TryGetValue(key, out string? pinnedId)
            && string.Equals(winner.ExtensionId, pinnedId, StringComparison.Ordinal))
        {
            return "explicit user pin";
        }

        return "lexical ID tie-breaker";
    }

    private static string NormalizeFormatId(string formatId) => formatId.Trim().ToLowerInvariant();

    private static void TryDeleteFileQuietly(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
            // Best-effort cleanup of staged temp file.
        }
    }

    private void ThrowIfDisposed()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
    }
}

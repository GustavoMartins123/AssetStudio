#nullable enable
using System;
using System.Buffers;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio.Adapters;
using AssetStudio.ExternalMiddleware;

namespace AssetStudio.Extensions;

/// <summary>
/// Persisted configuration for <see cref="PluginRuntimeManager"/> stored in <c>plugins-config.json</c>.
/// </summary>
public sealed class PluginHostConfiguration
{
    public const int CurrentSchemaVersion = 1;

    public int SchemaVersion { get; set; } = CurrentSchemaVersion;
    public List<string> AdditionalPluginDirectories { get; set; } = new();
    public HashSet<string> DisabledPluginIds { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, string> TrustedInProcessConsents { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, string> CapabilityPins { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public PluginHostConfiguration Clone()
    {
        return new PluginHostConfiguration
        {
            SchemaVersion = SchemaVersion,
            AdditionalPluginDirectories = new List<string>(AdditionalPluginDirectories),
            DisabledPluginIds = new HashSet<string>(DisabledPluginIds, StringComparer.OrdinalIgnoreCase),
            TrustedInProcessConsents = new Dictionary<string, string>(TrustedInProcessConsents, StringComparer.OrdinalIgnoreCase),
            CapabilityPins = new Dictionary<string, string>(CapabilityPins, StringComparer.OrdinalIgnoreCase)
        };
    }
}

/// <summary>
/// Immutable snapshot describing a discovered plugin or legacy decryption plugin managed by
/// <see cref="PluginRuntimeManager"/>.
/// </summary>
public sealed class PluginRuntimeEntry
{
    public string PluginId { get; init; } = string.Empty;
    public string Name { get; init; } = string.Empty;
    public string Version { get; init; } = string.Empty;
    public PluginOrigin Origin { get; init; } = PluginOrigin.ExtensionPackage;
    public PluginRuntimeStatus Status { get; init; }
    public bool IsEnabled { get; init; }
    public bool HasInProcessConsent { get; init; }
    public ExtensionManifest? Manifest { get; init; }
    public ExtensionPermissionRiskReport? RiskReport { get; init; }
    public ExtensionPackageVerificationResult? VerificationResult { get; init; }
    public IReadOnlyList<ExtensionCapabilityDescriptor> Capabilities { get; init; } = Array.Empty<ExtensionCapabilityDescriptor>();
    public IReadOnlyList<string> RegisteredProviderIds { get; init; } = Array.Empty<string>();
    public IReadOnlyList<string> RegisteredVariantAdapterIds { get; init; } = Array.Empty<string>();
    public IReadOnlyList<string> RegisteredMiddlewareModuleIds { get; init; } = Array.Empty<string>();
    public IReadOnlyList<string> RegisteredCodecIds { get; init; } = Array.Empty<string>();
    public long OutOfProcessFaultCount { get; init; }
    public long OutOfProcessTimeoutCount { get; init; }
    public long OutOfProcessRecoveryCount { get; init; }
    public ExtensionDiagnostic? LastFault { get; init; }
    public string? PackageRootDirectory { get; init; }
    public string? EntryAssemblyPath { get; init; }
    public string? EffectiveSha256 { get; init; }
}

/// <summary>
/// Result of an enable/disable lifecycle action performed by <see cref="PluginRuntimeManager"/>.
/// </summary>
public sealed record PluginOperationResult(
    bool Success,
    string PluginId,
    PluginRuntimeStatus? Status,
    string Message,
    PluginRuntimeEntry? Entry = null,
    IReadOnlyList<ExtensionDiagnostic>? Diagnostics = null);

/// <summary>
/// Result of verifying a standalone plugin package directory via <see cref="PluginRuntimeManager.VerifyPackage"/>.
/// </summary>
public sealed record PluginPackageVerificationReport(
    string PackageRootDirectory,
    bool IsValid,
    ExtensionManifest? Manifest,
    ExtensionPackageVerificationResult? VerificationResult,
    ExtensionConformanceReport? ConformanceReport,
    string? EffectiveSha256,
    IReadOnlyList<ExtensionDiagnostic> Diagnostics);

/// <summary>
/// Metadata returned after a transactional staged plugin export completes.
/// </summary>
public sealed record PluginExportWriteResult(
    string OutputPath,
    string RelativeFileName,
    string MimeType,
    long BytesWritten);

public sealed record PluginInvocationTelemetry(
    string PluginId,
    string Capability,
    string IsolationMode,
    long ElapsedMs,
    ExtensionOperationStatus Status,
    string? ErrorCode,
    DateTimeOffset TimestampUtc);

/// <summary>
/// Thread-safe host coordinator bridging <see cref="ExtensionRegistry"/>, <see cref="PluginAssemblyLoader"/>,
/// <see cref="DecryptionHelper"/>, and <see cref="ExternalMiddlewareRegistry"/> with persistent user consent,
/// enable/disable state, collectible ALC unloading, and fault-isolated capability invocation.
/// </summary>
public sealed class PluginRuntimeManager : IDisposable
{
    private sealed class PluginSlot
    {
        public string PluginId { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        public string Version { get; set; } = string.Empty;
        public PluginOrigin Origin { get; set; } = PluginOrigin.ExtensionPackage;
        public PluginRuntimeStatus Status { get; set; }
        public bool HasInProcessConsent { get; set; }
        public ExtensionManifest? Manifest { get; set; }
        public ExtensionPermissionRiskReport? RiskReport { get; set; }
        public ExtensionPackageVerificationResult? VerificationResult { get; set; }
        public IReadOnlyList<ExtensionCapabilityDescriptor> Capabilities { get; set; } = Array.Empty<ExtensionCapabilityDescriptor>();
        public List<string> RegisteredProviderIds { get; } = new();
        public List<string> RegisteredVariantAdapterIds { get; } = new();
        public List<string> RegisteredMiddlewareModuleIds { get; } = new();
        public List<string> RegisteredCodecIds { get; } = new();
        public List<IDisposable> BlockCompressionRegistrations { get; } = new();
        public long OutOfProcessFaultCount { get; set; }
        public long OutOfProcessTimeoutCount { get; set; }
        public long OutOfProcessRecoveryCount { get; set; }
        public bool HadOutOfProcessFailure { get; set; }
        public ExtensionDiagnostic? LastFault { get; set; }
        public string? PackageRootDirectory { get; set; }
        public string? EntryAssemblyPath { get; set; }
        public string? EffectiveSha256 { get; set; }
        public bool IntegrityRequired { get; set; } = true;
        public LoadedPluginHandle? Handle { get; set; }

        public PluginRuntimeEntry ToSnapshot()
        {
            bool isEnabled = Status is PluginRuntimeStatus.Loaded
                or PluginRuntimeStatus.OutOfProcessReady
                or PluginRuntimeStatus.LegacyDecryptionLoaded;

            return new PluginRuntimeEntry
            {
                PluginId = PluginId,
                Name = Name,
                Version = Version,
                Origin = Origin,
                Status = Status,
                IsEnabled = isEnabled,
                HasInProcessConsent = HasInProcessConsent,
                Manifest = Manifest,
                RiskReport = RiskReport,
                VerificationResult = VerificationResult,
                Capabilities = Capabilities,
                RegisteredProviderIds = RegisteredProviderIds.Count == 0 ? Array.Empty<string>() : RegisteredProviderIds.ToArray(),
                RegisteredVariantAdapterIds = RegisteredVariantAdapterIds.Count == 0 ? Array.Empty<string>() : RegisteredVariantAdapterIds.ToArray(),
                RegisteredMiddlewareModuleIds = RegisteredMiddlewareModuleIds.Count == 0 ? Array.Empty<string>() : RegisteredMiddlewareModuleIds.ToArray(),
                RegisteredCodecIds = RegisteredCodecIds.Count == 0 ? Array.Empty<string>() : RegisteredCodecIds.ToArray(),
                OutOfProcessFaultCount = OutOfProcessFaultCount,
                OutOfProcessTimeoutCount = OutOfProcessTimeoutCount,
                OutOfProcessRecoveryCount = OutOfProcessRecoveryCount,
                LastFault = LastFault,
                PackageRootDirectory = PackageRootDirectory,
                EntryAssemblyPath = EntryAssemblyPath,
                EffectiveSha256 = EffectiveSha256
            };
        }
    }

    private static readonly JsonSerializerOptions ConfigJsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly object _sync = new();
    private readonly string _configurationPath;
    private readonly ExternalMiddlewareRegistry? _suppliedMiddlewareRegistry;
    private ExternalMiddlewareRegistry? _middlewareRegistry;
    private readonly ExtensionApiVersion _hostApiVersion;
    private readonly IOutOfProcessExtensionRunner? _outOfProcessRunner;
    private readonly bool _includeDefaultDirectories;
    private readonly bool _includeLegacyDecryptionDirectories;
    private readonly List<string> _transientPluginDirectories = new();
    private readonly Dictionary<string, PluginSlot> _slots = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<PluginInvocationTelemetry> _telemetry = new();
    private PluginInvocationTelemetry? _lastTelemetry;

    private ExtensionRegistry? _registry;
    private PluginHostConfiguration? _configuration;
    private bool _initialized;
    private bool _lastRequireIntegrityCheck = true;
    private bool _disposed;

    public PluginRuntimeManager(
        string? configurationPath = null,
        ExternalMiddlewareRegistry? middlewareRegistry = null,
        ExtensionApiVersion? hostApiVersion = null,
        IOutOfProcessExtensionRunner? outOfProcessRunner = null,
        bool includeDefaultDirectories = true,
        bool includeLegacyDecryptionDirectories = true,
        IEnumerable<string>? transientPluginDirectories = null)
    {
        _configurationPath = string.IsNullOrWhiteSpace(configurationPath)
            ? GetDefaultConfigurationPath()
            : Path.GetFullPath(configurationPath);
        _suppliedMiddlewareRegistry = middlewareRegistry;
        _middlewareRegistry = middlewareRegistry;
        _hostApiVersion = hostApiVersion ?? ExtensionApiVersion.CurrentApiVersion;
        _outOfProcessRunner = outOfProcessRunner;
        _includeDefaultDirectories = includeDefaultDirectories;
        _includeLegacyDecryptionDirectories = includeLegacyDecryptionDirectories;

        if (transientPluginDirectories is not null)
        {
            foreach (string dir in transientPluginDirectories)
            {
                if (!string.IsNullOrWhiteSpace(dir))
                {
                    _transientPluginDirectories.Add(Path.GetFullPath(dir.Trim()));
                }
            }
        }

        Diagnostics = new ExtensionDiagnosticSink();
    }

    public static string GetAppPluginsDirectory()
        => Path.Combine(AppContext.BaseDirectory, "Plugins");

    public static string GetUserPluginsDirectory()
        => Path.Combine(DecryptionHelper.GetUserDataDirectory(), "Plugins");

    public static string GetDefaultConfigurationPath()
        => Path.Combine(DecryptionHelper.GetUserDataDirectory(), "plugins-config.json");

    public string ConfigurationPath => _configurationPath;
    public ExtensionApiVersion HostApiVersion => _hostApiVersion;
    public ExternalMiddlewareRegistry MiddlewareRegistry
    {
        get
        {
            lock (_sync)
            {
                return EnsureMiddlewareRegistryLocked();
            }
        }
    }

    private ExternalMiddlewareRegistry EnsureMiddlewareRegistryLocked()
        => _middlewareRegistry ??= _suppliedMiddlewareRegistry ?? ExternalMiddlewareRegistry.CreateDefault();

    private void EnsureInitializedLocked()
    {
        ThrowIfDisposed();
        if (_initialized)
        {
            return;
        }

        _configuration = LoadConfigurationFromDisk(_configurationPath, Diagnostics);
        _registry = CreateRegistry();
        ApplyPinsLocked(_registry, _configuration);
        _initialized = true;
    }
    public ExtensionDiagnosticSink Diagnostics { get; }

    public PluginInvocationTelemetry? LastInvocationTelemetry
    {
        get
        {
            lock (_sync)
            {
                return _lastTelemetry;
            }
        }
    }

    public IReadOnlyList<PluginInvocationTelemetry> GetInvocationTelemetrySnapshot()
    {
        lock (_sync)
        {
            return _telemetry.Count == 0 ? Array.Empty<PluginInvocationTelemetry>() : _telemetry.ToArray();
        }
    }

    public OutOfProcessWorkerTelemetry? GetOutOfProcessTelemetry(string pluginId)
    {
        ExtensionRegistry registry = CaptureRegistry();
        return registry.OutOfProcessRunner is ProcessJsonRpcExtensionRunner processRunner
            ? processRunner.GetTelemetry(pluginId)
            : null;
    }

    public ExtensionRegistry Registry
    {
        get
        {
            lock (_sync)
            {
                EnsureInitializedLocked();
                return _registry!;
            }
        }
    }

    public PluginHostConfiguration GetConfigurationSnapshot()
    {
        lock (_sync)
        {
            EnsureInitializedLocked();
            return _configuration!.Clone();
        }
    }

    public IReadOnlyList<string> GetDiscoveryDirectories()
    {
        lock (_sync)
        {
            EnsureInitializedLocked();
            return CollectDiscoveryRootsLocked();
        }
    }

    public bool AddPluginDirectory(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            throw new ArgumentException("Plugin directory path is required.", nameof(path));
        }

        string normalized = Path.GetFullPath(path.Trim());
        lock (_sync)
        {
            EnsureInitializedLocked();
            for (int i = 0; i < _configuration!.AdditionalPluginDirectories.Count; i++)
            {
                if (string.Equals(
                    Path.GetFullPath(_configuration!.AdditionalPluginDirectories[i]),
                    normalized,
                    SafePathValidator.PathComparison))
                {
                    return false;
                }
            }

            _configuration!.AdditionalPluginDirectories.Add(normalized);
            SaveConfigurationLocked();
            return true;
        }
    }

    public bool RemovePluginDirectory(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        string normalized = Path.GetFullPath(path.Trim());
        lock (_sync)
        {
            EnsureInitializedLocked();
            int removed = _configuration!.AdditionalPluginDirectories.RemoveAll(
                existing => string.Equals(
                    Path.GetFullPath(existing),
                    normalized,
                    SafePathValidator.PathComparison));
            if (removed > 0)
            {
                SaveConfigurationLocked();
                return true;
            }

            return false;
        }
    }

    public void PinCapability(ExtensionCapabilityKind capabilityKind, string formatId, string extensionId)
    {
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
            EnsureInitializedLocked();
            string key = FormatPinKey(capabilityKind, formatId);
            _configuration!.CapabilityPins[key] = extensionId.Trim();
            _registry!.PinExtension(capabilityKind, formatId, extensionId.Trim());
            SaveConfigurationLocked();
        }
    }

    public bool ClearCapabilityPin(ExtensionCapabilityKind capabilityKind, string formatId)
    {
        if (string.IsNullOrWhiteSpace(formatId))
        {
            return false;
        }

        lock (_sync)
        {
            EnsureInitializedLocked();
            string key = FormatPinKey(capabilityKind, formatId);
            bool removed = _configuration!.CapabilityPins.Remove(key);
            _registry!.ClearPin(capabilityKind, formatId);
            if (removed)
            {
                SaveConfigurationLocked();
            }

            return removed;
        }
    }

    /// <summary>
    /// Discovers extension packages across all configured roots (plus legacy decryption plugin DLLs
    /// when enabled), enforces pre-load verification and explicit <c>(Id, Sha256)</c> consent,
    /// and loads authorized plugins.
    /// </summary>
    public IReadOnlyList<PluginRuntimeEntry> DiscoverAndLoadAll(bool requireIntegrityCheck = true)
    {
        lock (_sync)
        {
            ThrowIfDisposed();
            _lastRequireIntegrityCheck = requireIntegrityCheck;
            return ReloadInternalLocked(requireIntegrityCheck, reloadConfigFromDisk: false);
        }
    }

    /// <summary>
    /// Unregisters all previously contributed plugin providers, variant adapters, and middleware modules,
    /// unloads all collectible assembly load contexts, reloads persisted configuration when present on disk,
    /// and rediscovers all plugins cleanly.
    /// </summary>
    public IReadOnlyList<PluginRuntimeEntry> ReloadAll(bool requireIntegrityCheck = true)
    {
        lock (_sync)
        {
            ThrowIfDisposed();
            _lastRequireIntegrityCheck = requireIntegrityCheck;
            return ReloadInternalLocked(requireIntegrityCheck, reloadConfigFromDisk: true);
        }
    }

    public PluginOperationResult EnablePlugin(
        string pluginId,
        bool grantInProcessConsent = false,
        bool? requireIntegrityCheck = null)
    {
        if (string.IsNullOrWhiteSpace(pluginId))
        {
            return new PluginOperationResult(false, string.Empty, null, "Plugin ID is required.");
        }

        lock (_sync)
        {
            EnsureInitializedLocked();
            if (!_slots.TryGetValue(pluginId.Trim(), out PluginSlot? slot))
            {
                return new PluginOperationResult(
                    false,
                    pluginId,
                    null,
                    $"Plugin '{pluginId}' was not found.");
            }

            if (slot.Origin == PluginOrigin.LegacyDecryptionPlugin)
            {
                return new PluginOperationResult(
                    true,
                    slot.PluginId,
                    slot.Status,
                    $"Legacy decryption plugin '{slot.PluginId}' is already managed via the decryption plugins directory.",
                    slot.ToSnapshot());
            }

            if (string.IsNullOrWhiteSpace(slot.PackageRootDirectory))
            {
                return new PluginOperationResult(
                    false,
                    slot.PluginId,
                    slot.Status,
                    $"Plugin '{slot.PluginId}' has no package directory on disk.",
                    slot.ToSnapshot());
            }

            bool effectiveIntegrityCheck = requireIntegrityCheck ?? _lastRequireIntegrityCheck;

            // Re-read manifest from disk so edits or tampering since discovery are always caught.
            if (!TryReadManifestFromPackageDirectory(
                    slot.PackageRootDirectory,
                    out ExtensionManifest? manifest,
                    out ExtensionDiagnostic? parseFault)
                || manifest is null)
            {
                UnloadSlotLocked(slot);
                slot.Status = PluginRuntimeStatus.VerificationFailed;
                slot.LastFault = parseFault;
                return new PluginOperationResult(
                    false,
                    slot.PluginId,
                    slot.Status,
                    parseFault?.Message ?? $"Failed to read manifest for '{slot.PluginId}'.",
                    slot.ToSnapshot(),
                    parseFault is not null ? new[] { parseFault } : Array.Empty<ExtensionDiagnostic>());
            }

            slot.Manifest = manifest;
            slot.Name = string.IsNullOrWhiteSpace(manifest.Name) ? slot.PluginId : manifest.Name;
            slot.Version = manifest.Version;
            slot.Capabilities = ExtractCapabilities(manifest);

            ExtensionPackageVerificationResult verification = ExtensionPackageVerifier.VerifyManifest(
                manifest,
                _hostApiVersion,
                slot.PackageRootDirectory,
                effectiveIntegrityCheck);

            slot.VerificationResult = verification;
            slot.RiskReport = verification.RiskReport;
            AddDiagnostics(verification.Diagnostics);

            if (!verification.IsValid)
            {
                UnloadSlotLocked(slot);
                slot.Status = PluginRuntimeStatus.VerificationFailed;
                return new PluginOperationResult(
                    false,
                    slot.PluginId,
                    slot.Status,
                    $"Verification failed for plugin '{slot.PluginId}'.",
                    slot.ToSnapshot(),
                    verification.Diagnostics);
            }

            string? resolvedEntryPath = TryResolveExistingEntryAssembly(slot.PackageRootDirectory, manifest.EntryAssembly);
            string? effectiveSha256 = resolvedEntryPath is not null ? TryComputeFileSha256(resolvedEntryPath) : null;
            slot.EntryAssemblyPath = resolvedEntryPath;
            slot.EffectiveSha256 = effectiveSha256;
            slot.IntegrityRequired = effectiveIntegrityCheck;

            _configuration!.DisabledPluginIds.Remove(slot.PluginId);

            if (manifest.IsolationMode == ExtensionIsolationMode.IsolatedOutOfProcess)
            {
                UnloadSlotLocked(slot);
                slot.Status = PluginRuntimeStatus.OutOfProcessReady;
                slot.LastFault = null;
                slot.HasInProcessConsent = false;
                RegisterActiveSlotInRegistryLocked(slot);
                RegisterOutOfProcessCodecsLocked(slot);
                SaveConfigurationLocked();

                return new PluginOperationResult(
                    true,
                    slot.PluginId,
                    slot.Status,
                    $"Enabled out-of-process plugin '{slot.PluginId}'.",
                    slot.ToSnapshot(),
                    verification.Diagnostics);
            }

            if (grantInProcessConsent && !string.IsNullOrWhiteSpace(effectiveSha256))
            {
                _configuration!.TrustedInProcessConsents[manifest.Id] = effectiveSha256;
            }

            bool hasConsent = PluginAssemblyLoader.HasMatchingInProcessConsent(
                _configuration!.TrustedInProcessConsents,
                manifest.Id,
                effectiveSha256);
            slot.HasInProcessConsent = hasConsent;

            if (!hasConsent)
            {
                UnloadSlotLocked(slot);
                slot.Status = PluginRuntimeStatus.AwaitingConsent;
                SaveConfigurationLocked();

                return new PluginOperationResult(
                    false,
                    slot.PluginId,
                    slot.Status,
                    $"Plugin '{slot.PluginId}' requires explicit in-process user consent for SHA-256 '{effectiveSha256}'.",
                    slot.ToSnapshot(),
                    verification.Diagnostics);
            }

            // Unload any previous handle before loading a fresh instance.
            UnloadSlotLocked(slot);

            bool loaded = PluginAssemblyLoader.TryLoadExtensionPackage(
                manifest,
                slot.PackageRootDirectory,
                _configuration!.TrustedInProcessConsents,
                out PluginLoadResult loadResult,
                _hostApiVersion,
                effectiveIntegrityCheck);

            slot.VerificationResult = loadResult.Verification;
            slot.RiskReport = loadResult.RiskReport;
            slot.EffectiveSha256 = loadResult.EffectiveSha256 ?? effectiveSha256;
            slot.EntryAssemblyPath = loadResult.ResolvedEntryAssemblyPath ?? resolvedEntryPath;
            AddDiagnostics(loadResult.Diagnostics);

            if (!loaded || loadResult.Handle is null)
            {
                slot.Status = loadResult.Status;
                slot.LastFault = loadResult.LastFault;
                SaveConfigurationLocked();
                return new PluginOperationResult(
                    false,
                    slot.PluginId,
                    slot.Status,
                    loadResult.LastFault?.Message ?? $"Plugin '{slot.PluginId}' could not be loaded (status: {loadResult.Status}).",
                    slot.ToSnapshot(),
                    loadResult.Diagnostics);
            }

            if (!ActivateLoadedHandleLocked(slot, loadResult.Handle, out ExtensionDiagnostic? activationFault))
            {
                SaveConfigurationLocked();
                return new PluginOperationResult(
                    false,
                    slot.PluginId,
                    slot.Status,
                    activationFault?.Message ?? $"Failed to activate plugin '{slot.PluginId}'.",
                    slot.ToSnapshot(),
                    activationFault is not null ? new[] { activationFault } : loadResult.Diagnostics);
            }

            SaveConfigurationLocked();
            return new PluginOperationResult(
                true,
                slot.PluginId,
                slot.Status,
                $"Enabled and loaded plugin '{slot.PluginId}'.",
                slot.ToSnapshot(),
                loadResult.Diagnostics);
        }
    }

    public PluginOperationResult DisablePlugin(string pluginId)
    {
        if (string.IsNullOrWhiteSpace(pluginId))
        {
            return new PluginOperationResult(false, string.Empty, null, "Plugin ID is required.");
        }

        lock (_sync)
        {
            EnsureInitializedLocked();
            if (!_slots.TryGetValue(pluginId.Trim(), out PluginSlot? slot))
            {
                return new PluginOperationResult(
                    false,
                    pluginId,
                    null,
                    $"Plugin '{pluginId}' was not found.");
            }

            if (slot.Origin == PluginOrigin.LegacyDecryptionPlugin)
            {
                var diag = new ExtensionDiagnostic(
                    "EXT_LEGACY_READONLY",
                    ExtensionDiagnosticSeverity.Warning,
                    $"Legacy decryption plugin '{slot.PluginId}' is managed via the Plugins/Decryption folder and cannot be disabled through the extension manifest toggle.",
                    slot.PluginId);
                Diagnostics.Add(diag);
                return new PluginOperationResult(
                    false,
                    slot.PluginId,
                    slot.Status,
                    diag.Message,
                    slot.ToSnapshot(),
                    new[] { diag });
            }

            UnloadSlotLocked(slot);
            _registry!.Unregister(slot.PluginId);
            slot.Status = PluginRuntimeStatus.Disabled;
            _configuration!.DisabledPluginIds.Add(slot.PluginId);
            SaveConfigurationLocked();

            return new PluginOperationResult(
                true,
                slot.PluginId,
                slot.Status,
                $"Disabled plugin '{slot.PluginId}'.",
                slot.ToSnapshot());
        }
    }

    public IReadOnlyList<PluginRuntimeEntry> GetEntries()
    {
        lock (_sync)
        {
            ThrowIfDisposed();
            var entries = new List<PluginRuntimeEntry>(_slots.Count);
            foreach (PluginSlot slot in _slots.Values)
            {
                entries.Add(slot.ToSnapshot());
            }

            entries.Sort(static (a, b) => string.Compare(a.PluginId, b.PluginId, StringComparison.OrdinalIgnoreCase));
            return entries;
        }
    }

    public bool TryGetEntry(string pluginId, out PluginRuntimeEntry? entry)
    {
        entry = null;
        if (string.IsNullOrWhiteSpace(pluginId))
        {
            return false;
        }

        lock (_sync)
        {
            ThrowIfDisposed();
            if (_slots.TryGetValue(pluginId.Trim(), out PluginSlot? slot))
            {
                entry = slot.ToSnapshot();
                return true;
            }

            return false;
        }
    }

    public WeakReference? GetLoadContextWeakReference(string pluginId)
    {
        if (string.IsNullOrWhiteSpace(pluginId))
        {
            return null;
        }

        lock (_sync)
        {
            ThrowIfDisposed();
            return _slots.TryGetValue(pluginId.Trim(), out PluginSlot? slot)
                ? slot.Handle?.LoadContextWeakReference
                : null;
        }
    }

    public PluginPackageVerificationReport VerifyPackage(
        string packageDir,
        bool requireIntegrityCheck = true,
        bool runConformanceCheck = false)
    {
        return VerifyPackageAsync(packageDir, requireIntegrityCheck, runConformanceCheck, CancellationToken.None)
            .GetAwaiter()
            .GetResult();
    }

    public async Task<PluginPackageVerificationReport> VerifyPackageAsync(
        string packageDir,
        bool requireIntegrityCheck = true,
        bool runConformanceCheck = false,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();

        if (string.IsNullOrWhiteSpace(packageDir))
        {
            var diag = new ExtensionDiagnostic("EXT_VERIFY_DIR_MISSING", ExtensionDiagnosticSeverity.Error, "Package directory path is required.");
            return new PluginPackageVerificationReport(string.Empty, false, null, null, null, null, new[] { diag });
        }

        string fullDir = Path.GetFullPath(packageDir);
        if (!Directory.Exists(fullDir))
        {
            var diag = new ExtensionDiagnostic("EXT_VERIFY_DIR_NOT_FOUND", ExtensionDiagnosticSeverity.Error, $"Package directory '{fullDir}' does not exist.");
            return new PluginPackageVerificationReport(fullDir, false, null, null, null, null, new[] { diag });
        }

        if (!TryReadManifestFromPackageDirectory(fullDir, out ExtensionManifest? manifest, out ExtensionDiagnostic? parseFault)
            || manifest is null)
        {
            var diags = parseFault is not null ? new[] { parseFault } : Array.Empty<ExtensionDiagnostic>();
            return new PluginPackageVerificationReport(fullDir, false, null, null, null, null, diags);
        }

        ExtensionPackageVerificationResult verification = ExtensionPackageVerifier.VerifyManifest(
            manifest,
            _hostApiVersion,
            fullDir,
            requireIntegrityCheck);

        string? resolvedEntryPath = TryResolveExistingEntryAssembly(fullDir, manifest.EntryAssembly);
        string? effectiveSha = resolvedEntryPath is not null ? TryComputeFileSha256(resolvedEntryPath) : null;

        var allDiagnostics = new List<ExtensionDiagnostic>(verification.Diagnostics);
        ExtensionConformanceReport? conformanceReport = null;
        bool overallValid = verification.IsValid;

        if (runConformanceCheck && verification.IsValid)
        {
            if (manifest.IsolationMode == ExtensionIsolationMode.TrustedInProcess
                && !string.IsNullOrWhiteSpace(effectiveSha))
            {
                var tempConsent = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    [manifest.Id] = effectiveSha
                };

                bool loaded = PluginAssemblyLoader.TryLoadExtensionPackage(
                    manifest,
                    fullDir,
                    tempConsent,
                    out PluginLoadResult loadResult,
                    _hostApiVersion,
                    requireIntegrityCheck);

                using LoadedPluginHandle? tempHandle = loadResult.Handle;
                if (!loaded || tempHandle?.Extension is null)
                {
                    overallValid = false;
                    if (loadResult.LastFault is not null)
                    {
                        allDiagnostics.Add(loadResult.LastFault);
                    }
                }
                else
                {
                    var runner = new ExtensionConformanceRunner();
                    conformanceReport = await runner.RunAsync(
                        manifest,
                        tempHandle.Extension,
                        _hostApiVersion,
                        fullDir,
                        requireIntegrityCheck,
                        cancellationToken).ConfigureAwait(false);
                    if (!conformanceReport.AllPassed)
                    {
                        overallValid = false;
                    }
                }
            }
            else if (manifest.IsolationMode == ExtensionIsolationMode.IsolatedOutOfProcess)
            {
                var runner = new ExtensionConformanceRunner();
                conformanceReport = await runner.RunOutOfProcessPackageAsync(
                    manifest,
                    fullDir,
                    _outOfProcessRunner,
                    _hostApiVersion,
                    requireIntegrityCheck,
                    cancellationToken).ConfigureAwait(false);
                if (!conformanceReport.AllPassed)
                {
                    overallValid = false;
                }
            }
        }

        return new PluginPackageVerificationReport(
            fullDir,
            overallValid,
            manifest,
            verification,
            conformanceReport,
            effectiveSha,
            allDiagnostics);
    }

    /// <summary>
    /// Verifies a standalone plugin package and executes the full conformance suite (including SemVer
    /// negotiation, SHA-256 tamper rejection, permission scope enforcement, leak verification, and
    /// optional out-of-process worker roundtrip).
    /// </summary>
    public async Task<PluginPackageVerificationReport> VerifyPackageFullConformanceAsync(
        string packageDir,
        bool requireIntegrityCheck = true,
        bool includeOutOfProcessRoundtrip = true,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();

        if (string.IsNullOrWhiteSpace(packageDir))
        {
            var diag = new ExtensionDiagnostic("EXT_VERIFY_DIR_MISSING", ExtensionDiagnosticSeverity.Error, "Package directory path is required.");
            return new PluginPackageVerificationReport(string.Empty, false, null, null, null, null, new[] { diag });
        }

        string fullDir = Path.GetFullPath(packageDir);
        if (!Directory.Exists(fullDir))
        {
            var diag = new ExtensionDiagnostic("EXT_VERIFY_DIR_NOT_FOUND", ExtensionDiagnosticSeverity.Error, $"Package directory '{fullDir}' does not exist.");
            return new PluginPackageVerificationReport(fullDir, false, null, null, null, null, new[] { diag });
        }

        if (!TryReadManifestFromPackageDirectory(fullDir, out ExtensionManifest? manifest, out ExtensionDiagnostic? parseFault)
            || manifest is null)
        {
            var diags = parseFault is not null ? new[] { parseFault } : Array.Empty<ExtensionDiagnostic>();
            return new PluginPackageVerificationReport(fullDir, false, null, null, null, null, diags);
        }

        ExtensionPackageVerificationResult verification = ExtensionPackageVerifier.VerifyManifest(
            manifest,
            _hostApiVersion,
            fullDir,
            requireIntegrityCheck);

        string? resolvedEntryPath = TryResolveExistingEntryAssembly(fullDir, manifest.EntryAssembly);
        string? effectiveSha = resolvedEntryPath is not null ? TryComputeFileSha256(resolvedEntryPath) : null;
        var allDiagnostics = new List<ExtensionDiagnostic>(verification.Diagnostics);
        ExtensionConformanceReport? conformanceReport = null;
        bool overallValid = verification.IsValid;

        if (verification.IsValid)
        {
            var runner = new ExtensionConformanceRunner();
            if (manifest.IsolationMode == ExtensionIsolationMode.TrustedInProcess && !string.IsNullOrWhiteSpace(effectiveSha))
            {
                var tempConsent = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    [manifest.Id] = effectiveSha
                };

                bool loaded = PluginAssemblyLoader.TryLoadExtensionPackage(
                    manifest,
                    fullDir,
                    tempConsent,
                    out PluginLoadResult loadResult,
                    _hostApiVersion,
                    requireIntegrityCheck);

                using LoadedPluginHandle? tempHandle = loadResult.Handle;
                if (!loaded || tempHandle?.Extension is null)
                {
                    overallValid = false;
                    if (loadResult.LastFault is not null)
                    {
                        allDiagnostics.Add(loadResult.LastFault);
                    }
                }
                else
                {
                    conformanceReport = await runner.RunFullSuiteAsync(
                        manifest,
                        tempHandle.Extension,
                        _hostApiVersion,
                        fullDir,
                        requireIntegrityCheck,
                        _outOfProcessRunner,
                        includeOutOfProcessRoundtrip,
                        cancellationToken).ConfigureAwait(false);
                    if (!conformanceReport.AllPassed)
                    {
                        overallValid = false;
                    }
                }
            }
            else
            {
                conformanceReport = await runner.RunFullSuiteAsync(
                    manifest,
                    extension: null,
                    _hostApiVersion,
                    fullDir,
                    requireIntegrityCheck,
                    _outOfProcessRunner,
                    includeOutOfProcessRoundtrip,
                    cancellationToken).ConfigureAwait(false);
                if (!conformanceReport.AllPassed)
                {
                    overallValid = false;
                }
            }
        }

        return new PluginPackageVerificationReport(
            fullDir,
            overallValid,
            manifest,
            verification,
            conformanceReport,
            effectiveSha,
            allDiagnostics);
    }

    public ValueTask<ExtensionResult<ExtensionDecodedAsset>> InvokeDecoderAsync(
        string pluginId,
        ExtensionAssetDescriptor asset,
        OwnedBufferLease encodedData,
        ExtensionOperationContext? context = null)
        => InvokeDecoderAsync(pluginId, asset, encodedData, context, forceIsolatedOutOfProcess: false);

    public async ValueTask<ExtensionResult<ExtensionDecodedAsset>> InvokeDecoderAsync(
        string pluginId,
        ExtensionAssetDescriptor asset,
        OwnedBufferLease encodedData,
        ExtensionOperationContext? context,
        bool forceIsolatedOutOfProcess)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(asset);
        ArgumentNullException.ThrowIfNull(encodedData);

        var sw = Stopwatch.StartNew();
        ExtensionOperationContext effectiveContext = context ?? new ExtensionOperationContext();
        bool useOutOfProcess = ShouldDispatchOutOfProcess(pluginId, forceIsolatedOutOfProcess);
        string isolationMode = useOutOfProcess ? nameof(ExtensionIsolationMode.IsolatedOutOfProcess) : ResolveIsolationModeLabel(pluginId);

        if (!TryPreValidateCapabilityInvocation(pluginId, ExtensionCapabilityKind.AssetDecoder, ExtensionPermissions.None, effectiveContext, useOutOfProcess, out ExtensionDiagnostic? guardDiag))
        {
            sw.Stop();
            RecordTelemetry(pluginId, "decoder", isolationMode, sw.ElapsedMilliseconds, ExtensionOperationStatus.Failed, guardDiag?.Code);
            return ExtensionResult<ExtensionDecodedAsset>.Failure(guardDiag?.Message ?? "Plugin invocation blocked.", effectiveContext.Diagnostics.Snapshot());
        }

        ExtensionRegistry registry = CaptureRegistry();
        ExtensionResult<ExtensionDecodedAsset> result;

        if (useOutOfProcess)
        {
            result = await InvokeDecoderOutOfProcessAsync(registry, pluginId, asset, encodedData, effectiveContext, forceIsolatedOutOfProcess).ConfigureAwait(false);
        }
        else
        {
            result = await registry
                .ExecuteInProcessAsync<IExtensionAssetDecoder, ExtensionDecodedAsset>(
                    pluginId,
                    (decoder, ctx) => decoder.DecodeAsync(asset, encodedData, ctx),
                    effectiveContext)
                .ConfigureAwait(false);
        }

        sw.Stop();
        SyncInvocationOutcome(pluginId, registry, useOutOfProcess, result.Status, result.ErrorMessage, result.Diagnostics);
        RecordTelemetry(pluginId, "decoder", isolationMode, sw.ElapsedMilliseconds, result.Status, ResolveErrorCode(result.Status, result.Diagnostics));
        return result;
    }

    public ValueTask<ExtensionResult<PluginExportWriteResult>> InvokeExporterAsync(
        string pluginId,
        ExtensionExportRequest request,
        string outputRootDirectory,
        ExtensionOperationContext? context = null,
        string? relativeDestinationPath = null)
        => InvokeExporterAsync(pluginId, request, outputRootDirectory, context, relativeDestinationPath, forceIsolatedOutOfProcess: false);

    public async ValueTask<ExtensionResult<PluginExportWriteResult>> InvokeExporterAsync(
        string pluginId,
        ExtensionExportRequest request,
        string outputRootDirectory,
        ExtensionOperationContext? context,
        string? relativeDestinationPath,
        bool forceIsolatedOutOfProcess)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(request);

        var sw = Stopwatch.StartNew();
        bool useOutOfProcess = ShouldDispatchOutOfProcess(pluginId, forceIsolatedOutOfProcess);
        string isolationMode = useOutOfProcess ? nameof(ExtensionIsolationMode.IsolatedOutOfProcess) : ResolveIsolationModeLabel(pluginId);

        if (string.IsNullOrWhiteSpace(outputRootDirectory))
        {
            sw.Stop();
            RecordTelemetry(pluginId, "exporter", isolationMode, sw.ElapsedMilliseconds, ExtensionOperationStatus.Failed, "EXT_OUTPUT_DIR_MISSING");
            return ExtensionResult<PluginExportWriteResult>.Failure("Output root directory is required.");
        }

        ExtensionOperationContext effectiveContext = context ?? new ExtensionOperationContext();
        if (!TryPreValidateCapabilityInvocation(pluginId, ExtensionCapabilityKind.AssetExporter, ExtensionPermissions.WriteOutputFiles, effectiveContext, useOutOfProcess, out ExtensionDiagnostic? guardDiag))
        {
            sw.Stop();
            RecordTelemetry(pluginId, "exporter", isolationMode, sw.ElapsedMilliseconds, ExtensionOperationStatus.Failed, guardDiag?.Code);
            return ExtensionResult<PluginExportWriteResult>.Failure(guardDiag?.Message ?? "Plugin invocation blocked.", effectiveContext.Diagnostics.Snapshot());
        }

        if (!string.IsNullOrWhiteSpace(relativeDestinationPath)
            && !TryValidateScopedWriteForSlot(pluginId, outputRootDirectory, relativeDestinationPath, effectiveContext, out ExtensionDiagnostic? pathDiag))
        {
            sw.Stop();
            RecordTelemetry(pluginId, "exporter", isolationMode, sw.ElapsedMilliseconds, ExtensionOperationStatus.Failed, pathDiag?.Code);
            return ExtensionResult<PluginExportWriteResult>.Failure(pathDiag?.Message ?? "Unsafe export destination path.", effectiveContext.Diagnostics.Snapshot());
        }

        ExtensionRegistry registry = CaptureRegistry();
        ExtensionResult<ExtensionExportArtifact> exportResult;

        if (useOutOfProcess)
        {
            exportResult = await InvokeExporterOutOfProcessAsync(registry, pluginId, request, effectiveContext, forceIsolatedOutOfProcess).ConfigureAwait(false);
        }
        else
        {
            exportResult = await registry
                .ExecuteInProcessAsync<IExtensionAssetExporter, ExtensionExportArtifact>(
                    pluginId,
                    (exporter, ctx) => exporter.ExportAsync(request, ctx),
                    effectiveContext)
                .ConfigureAwait(false);
        }

        SyncInvocationOutcome(pluginId, registry, useOutOfProcess, exportResult.Status, exportResult.ErrorMessage, exportResult.Diagnostics);

        if (!exportResult.IsSuccess || exportResult.Value is null)
        {
            sw.Stop();
            RecordTelemetry(pluginId, "exporter", isolationMode, sw.ElapsedMilliseconds, exportResult.Status, ResolveErrorCode(exportResult.Status, exportResult.Diagnostics));
            return exportResult.Status switch
            {
                ExtensionOperationStatus.Faulted => ExtensionResult<PluginExportWriteResult>.Faulted(
                    exportResult.ErrorMessage ?? "Exporter faulted.",
                    exportResult.Diagnostics),
                ExtensionOperationStatus.TimedOut => ExtensionResult<PluginExportWriteResult>.TimedOut(
                    exportResult.ErrorMessage ?? "Exporter timed out.",
                    exportResult.Diagnostics),
                ExtensionOperationStatus.Cancelled => ExtensionResult<PluginExportWriteResult>.Cancelled(exportResult.Diagnostics),
                ExtensionOperationStatus.Unsupported => ExtensionResult<PluginExportWriteResult>.Unsupported(
                    exportResult.ErrorMessage ?? "Unsupported export format.",
                    exportResult.Diagnostics),
                _ => ExtensionResult<PluginExportWriteResult>.Failure(
                    exportResult.ErrorMessage ?? "Export failed.",
                    exportResult.Diagnostics)
            };
        }

        using ExtensionExportArtifact artifact = exportResult.Value;
        string targetRelativePath = string.IsNullOrWhiteSpace(relativeDestinationPath)
            ? artifact.RelativeFileName
            : relativeDestinationPath;

        if (!TryValidateScopedWriteForSlot(pluginId, outputRootDirectory, targetRelativePath, effectiveContext, out ExtensionDiagnostic? artifactPathDiag))
        {
            sw.Stop();
            RecordTelemetry(pluginId, "exporter", isolationMode, sw.ElapsedMilliseconds, ExtensionOperationStatus.Failed, artifactPathDiag?.Code);
            return ExtensionResult<PluginExportWriteResult>.Failure(artifactPathDiag?.Message ?? "Unsafe export artifact path.", effectiveContext.Diagnostics.Snapshot());
        }

        long bytesWritten = artifact.Content.Length;
        ExtensionResult<string> writeResult;

        if (useOutOfProcess)
        {
            writeResult = await WriteArtifactTransactionallyAsync(
                pluginId,
                outputRootDirectory,
                targetRelativePath,
                artifact.Content,
                exportResult.Diagnostics,
                exportResult.Warnings,
                effectiveContext).ConfigureAwait(false);
        }
        else
        {
            writeResult = await registry
                .ExecuteTransactionalWriteAsync<IExtensionAssetExporter>(
                    pluginId,
                    outputRootDirectory,
                    targetRelativePath,
                    async (_, stream, ctx) =>
                    {
                        await stream.WriteAsync(artifact.Content.Memory, ctx.CancellationToken).ConfigureAwait(false);
                        return ExtensionResult<bool>.Success(true, exportResult.Diagnostics, exportResult.Warnings);
                    },
                    effectiveContext)
                .ConfigureAwait(false);
        }

        sw.Stop();
        SyncInvocationOutcome(pluginId, registry, useOutOfProcess, writeResult.Status, writeResult.ErrorMessage, writeResult.Diagnostics);

        if (!writeResult.IsSuccess || string.IsNullOrWhiteSpace(writeResult.Value))
        {
            RecordTelemetry(pluginId, "exporter", isolationMode, sw.ElapsedMilliseconds, writeResult.Status, ResolveErrorCode(writeResult.Status, writeResult.Diagnostics));
            return writeResult.Status switch
            {
                ExtensionOperationStatus.Faulted => ExtensionResult<PluginExportWriteResult>.Faulted(
                    writeResult.ErrorMessage ?? "Transactional export write faulted.",
                    writeResult.Diagnostics),
                ExtensionOperationStatus.TimedOut => ExtensionResult<PluginExportWriteResult>.TimedOut(
                    writeResult.ErrorMessage ?? "Transactional export write timed out.",
                    writeResult.Diagnostics),
                ExtensionOperationStatus.Cancelled => ExtensionResult<PluginExportWriteResult>.Cancelled(writeResult.Diagnostics),
                _ => ExtensionResult<PluginExportWriteResult>.Failure(
                    writeResult.ErrorMessage ?? "Transactional export write failed.",
                    writeResult.Diagnostics)
            };
        }

        var output = new PluginExportWriteResult(
            writeResult.Value,
            targetRelativePath,
            artifact.MimeType,
            bytesWritten);
        var success = ExtensionResult<PluginExportWriteResult>.Success(output, writeResult.Diagnostics, writeResult.Warnings);
        RecordTelemetry(pluginId, "exporter", isolationMode, sw.ElapsedMilliseconds, success.Status, errorCode: null);
        return success;
    }

    public ValueTask<ExtensionResult<ExtensionAnalysisReport>> InvokeAnalyzerAsync(
        string pluginId,
        ExtensionAssetDescriptor asset,
        OwnedBufferLease payload,
        ExtensionOperationContext? context = null)
        => InvokeAnalyzerAsync(pluginId, asset, payload, context, forceIsolatedOutOfProcess: false);

    public async ValueTask<ExtensionResult<ExtensionAnalysisReport>> InvokeAnalyzerAsync(
        string pluginId,
        ExtensionAssetDescriptor asset,
        OwnedBufferLease payload,
        ExtensionOperationContext? context,
        bool forceIsolatedOutOfProcess)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(asset);
        ArgumentNullException.ThrowIfNull(payload);

        var sw = Stopwatch.StartNew();
        ExtensionOperationContext effectiveContext = context ?? new ExtensionOperationContext();
        bool useOutOfProcess = ShouldDispatchOutOfProcess(pluginId, forceIsolatedOutOfProcess);
        string isolationMode = useOutOfProcess ? nameof(ExtensionIsolationMode.IsolatedOutOfProcess) : ResolveIsolationModeLabel(pluginId);

        if (!TryPreValidateCapabilityInvocation(pluginId, ExtensionCapabilityKind.Analyzer, ExtensionPermissions.None, effectiveContext, useOutOfProcess, out ExtensionDiagnostic? guardDiag))
        {
            sw.Stop();
            RecordTelemetry(pluginId, "analyzer", isolationMode, sw.ElapsedMilliseconds, ExtensionOperationStatus.Failed, guardDiag?.Code);
            return ExtensionResult<ExtensionAnalysisReport>.Failure(guardDiag?.Message ?? "Plugin invocation blocked.", effectiveContext.Diagnostics.Snapshot());
        }

        ExtensionRegistry registry = CaptureRegistry();
        ExtensionResult<ExtensionAnalysisReport> result;

        if (useOutOfProcess)
        {
            result = await InvokeAnalyzerOutOfProcessAsync(registry, pluginId, asset, payload, effectiveContext, forceIsolatedOutOfProcess).ConfigureAwait(false);
        }
        else
        {
            result = await registry
                .ExecuteInProcessAsync<IExtensionAnalyzer, ExtensionAnalysisReport>(
                    pluginId,
                    (analyzer, ctx) => analyzer.AnalyzeAsync(asset, payload, ctx),
                    effectiveContext)
                .ConfigureAwait(false);
        }

        sw.Stop();
        SyncInvocationOutcome(pluginId, registry, useOutOfProcess, result.Status, result.ErrorMessage, result.Diagnostics);
        RecordTelemetry(pluginId, "analyzer", isolationMode, sw.ElapsedMilliseconds, result.Status, ResolveErrorCode(result.Status, result.Diagnostics));
        return result;
    }

    public ValueTask<ExtensionResult<ExtensionPreviewFrame>> InvokePreviewerAsync(
        string pluginId,
        ExtensionAssetDescriptor asset,
        OwnedBufferLease payload,
        ExtensionOperationContext? context = null)
        => InvokePreviewerAsync(pluginId, asset, payload, context, forceIsolatedOutOfProcess: false);

    public async ValueTask<ExtensionResult<ExtensionPreviewFrame>> InvokePreviewerAsync(
        string pluginId,
        ExtensionAssetDescriptor asset,
        OwnedBufferLease payload,
        ExtensionOperationContext? context,
        bool forceIsolatedOutOfProcess)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(asset);
        ArgumentNullException.ThrowIfNull(payload);

        var sw = Stopwatch.StartNew();
        ExtensionOperationContext effectiveContext = context ?? new ExtensionOperationContext();
        bool useOutOfProcess = ShouldDispatchOutOfProcess(pluginId, forceIsolatedOutOfProcess);
        string isolationMode = useOutOfProcess ? nameof(ExtensionIsolationMode.IsolatedOutOfProcess) : ResolveIsolationModeLabel(pluginId);

        if (!TryPreValidateCapabilityInvocation(pluginId, ExtensionCapabilityKind.AssetPreviewer, ExtensionPermissions.None, effectiveContext, useOutOfProcess, out ExtensionDiagnostic? guardDiag))
        {
            sw.Stop();
            RecordTelemetry(pluginId, "previewer", isolationMode, sw.ElapsedMilliseconds, ExtensionOperationStatus.Failed, guardDiag?.Code);
            return ExtensionResult<ExtensionPreviewFrame>.Failure(guardDiag?.Message ?? "Plugin invocation blocked.", effectiveContext.Diagnostics.Snapshot());
        }

        ExtensionRegistry registry = CaptureRegistry();
        ExtensionResult<ExtensionPreviewFrame> result;

        if (useOutOfProcess)
        {
            result = await InvokePreviewerOutOfProcessAsync(registry, pluginId, asset, payload, effectiveContext, forceIsolatedOutOfProcess).ConfigureAwait(false);
        }
        else
        {
            result = await registry
                .ExecuteInProcessAsync<IExtensionAssetPreviewer, ExtensionPreviewFrame>(
                    pluginId,
                    (previewer, ctx) => previewer.RenderPreviewAsync(asset, payload, ctx),
                    effectiveContext)
                .ConfigureAwait(false);
        }

        sw.Stop();
        SyncInvocationOutcome(pluginId, registry, useOutOfProcess, result.Status, result.ErrorMessage, result.Diagnostics);
        RecordTelemetry(pluginId, "previewer", isolationMode, sw.ElapsedMilliseconds, result.Status, ResolveErrorCode(result.Status, result.Diagnostics));
        return result;
    }

    public async ValueTask<ExtensionResult<ExtensionContainerContents>> InvokeContainerReaderAsync(
        string pluginId,
        OwnedStreamLease streamLease,
        string sourceName,
        ExtensionOperationContext? context = null,
        bool forceIsolatedOutOfProcess = false)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(streamLease);

        var sw = Stopwatch.StartNew();
        ExtensionOperationContext effectiveContext = context ?? new ExtensionOperationContext();
        bool useOutOfProcess = ShouldDispatchOutOfProcess(pluginId, forceIsolatedOutOfProcess);
        string isolationMode = useOutOfProcess ? nameof(ExtensionIsolationMode.IsolatedOutOfProcess) : ResolveIsolationModeLabel(pluginId);

        if (!TryPreValidateCapabilityInvocation(pluginId, ExtensionCapabilityKind.ContainerReader, ExtensionPermissions.ReadFiles, effectiveContext, useOutOfProcess, out ExtensionDiagnostic? guardDiag))
        {
            sw.Stop();
            RecordTelemetry(pluginId, "container", isolationMode, sw.ElapsedMilliseconds, ExtensionOperationStatus.Failed, guardDiag?.Code);
            return ExtensionResult<ExtensionContainerContents>.Failure(guardDiag?.Message ?? "Plugin invocation blocked.", effectiveContext.Diagnostics.Snapshot());
        }

        ExtensionRegistry registry = CaptureRegistry();
        ExtensionResult<ExtensionContainerContents> result;

        if (useOutOfProcess)
        {
            result = await InvokeContainerReaderOutOfProcessAsync(registry, pluginId, streamLease, sourceName, effectiveContext, forceIsolatedOutOfProcess).ConfigureAwait(false);
        }
        else
        {
            result = await registry
                .ExecuteInProcessAsync<IExtensionContainerReader, ExtensionContainerContents>(
                    pluginId,
                    (reader, ctx) => reader.ReadContainerAsync(streamLease, sourceName, ctx),
                    effectiveContext)
                .ConfigureAwait(false);
        }

        sw.Stop();
        SyncInvocationOutcome(pluginId, registry, useOutOfProcess, result.Status, result.ErrorMessage, result.Diagnostics);
        RecordTelemetry(pluginId, "container", isolationMode, sw.ElapsedMilliseconds, result.Status, ResolveErrorCode(result.Status, result.Diagnostics));
        return result;
    }

    public async ValueTask<ExtensionResult<ExtensionCodecResult>> InvokeCodecDecompressAsync(
        string pluginId,
        ExtensionCodecRequest request,
        ExtensionOperationContext? context = null,
        bool forceIsolatedOutOfProcess = false)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(request);

        var sw = Stopwatch.StartNew();
        ExtensionOperationContext effectiveContext = context ?? new ExtensionOperationContext();
        bool useOutOfProcess = ShouldDispatchOutOfProcess(pluginId, forceIsolatedOutOfProcess);
        string isolationMode = useOutOfProcess ? nameof(ExtensionIsolationMode.IsolatedOutOfProcess) : ResolveIsolationModeLabel(pluginId);

        if (!TryPreValidateCapabilityInvocation(pluginId, ExtensionCapabilityKind.Codec, ExtensionPermissions.None, effectiveContext, useOutOfProcess, out ExtensionDiagnostic? guardDiag))
        {
            sw.Stop();
            RecordTelemetry(pluginId, "codec.decompress", isolationMode, sw.ElapsedMilliseconds, ExtensionOperationStatus.Failed, guardDiag?.Code);
            return ExtensionResult<ExtensionCodecResult>.Failure(guardDiag?.Message ?? "Plugin invocation blocked.", effectiveContext.Diagnostics.Snapshot());
        }

        ExtensionRegistry registry = CaptureRegistry();
        ExtensionResult<ExtensionCodecResult> result;

        if (useOutOfProcess)
        {
            result = await InvokeCodecOutOfProcessAsync(registry, pluginId, "codec.decompress", request, effectiveContext, forceIsolatedOutOfProcess).ConfigureAwait(false);
        }
        else
        {
            result = await registry
                .ExecuteInProcessAsync<IExtensionCodec, ExtensionCodecResult>(
                    pluginId,
                    (codec, ctx) => codec.DecompressAsync(request, ctx),
                    effectiveContext)
                .ConfigureAwait(false);
        }

        sw.Stop();
        SyncInvocationOutcome(pluginId, registry, useOutOfProcess, result.Status, result.ErrorMessage, result.Diagnostics);
        RecordTelemetry(pluginId, "codec.decompress", isolationMode, sw.ElapsedMilliseconds, result.Status, ResolveErrorCode(result.Status, result.Diagnostics));
        return result;
    }

    public async ValueTask<ExtensionResult<ExtensionCodecResult>> InvokeCodecCompressAsync(
        string pluginId,
        ExtensionCodecRequest request,
        ExtensionOperationContext? context = null,
        bool forceIsolatedOutOfProcess = false)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(request);

        var sw = Stopwatch.StartNew();
        ExtensionOperationContext effectiveContext = context ?? new ExtensionOperationContext();
        bool useOutOfProcess = ShouldDispatchOutOfProcess(pluginId, forceIsolatedOutOfProcess);
        string isolationMode = useOutOfProcess ? nameof(ExtensionIsolationMode.IsolatedOutOfProcess) : ResolveIsolationModeLabel(pluginId);

        if (!TryPreValidateCapabilityInvocation(pluginId, ExtensionCapabilityKind.Codec, ExtensionPermissions.None, effectiveContext, useOutOfProcess, out ExtensionDiagnostic? guardDiag))
        {
            sw.Stop();
            RecordTelemetry(pluginId, "codec.compress", isolationMode, sw.ElapsedMilliseconds, ExtensionOperationStatus.Failed, guardDiag?.Code);
            return ExtensionResult<ExtensionCodecResult>.Failure(guardDiag?.Message ?? "Plugin invocation blocked.", effectiveContext.Diagnostics.Snapshot());
        }

        ExtensionRegistry registry = CaptureRegistry();
        ExtensionResult<ExtensionCodecResult> result;

        if (useOutOfProcess)
        {
            result = await InvokeCodecOutOfProcessAsync(registry, pluginId, "codec.compress", request, effectiveContext, forceIsolatedOutOfProcess).ConfigureAwait(false);
        }
        else
        {
            result = await registry
                .ExecuteInProcessAsync<IExtensionCodec, ExtensionCodecResult>(
                    pluginId,
                    (codec, ctx) => codec.CompressAsync(request, ctx),
                    effectiveContext)
                .ConfigureAwait(false);
        }

        sw.Stop();
        SyncInvocationOutcome(pluginId, registry, useOutOfProcess, result.Status, result.ErrorMessage, result.Diagnostics);
        RecordTelemetry(pluginId, "codec.compress", isolationMode, sw.ElapsedMilliseconds, result.Status, ResolveErrorCode(result.Status, result.Diagnostics));
        return result;
    }

    public async ValueTask<ExtensionResult<ExtensionMaterialDescription>> InvokeMaterialInterpreterAsync(
        string pluginId,
        ExtensionMaterialInput material,
        ExtensionOperationContext? context = null,
        bool forceIsolatedOutOfProcess = false)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(material);

        var sw = Stopwatch.StartNew();
        ExtensionOperationContext effectiveContext = context ?? new ExtensionOperationContext();
        bool useOutOfProcess = ShouldDispatchOutOfProcess(pluginId, forceIsolatedOutOfProcess);
        string isolationMode = useOutOfProcess ? nameof(ExtensionIsolationMode.IsolatedOutOfProcess) : ResolveIsolationModeLabel(pluginId);

        if (!TryPreValidateCapabilityInvocation(pluginId, ExtensionCapabilityKind.MaterialInterpreter, ExtensionPermissions.None, effectiveContext, useOutOfProcess, out ExtensionDiagnostic? guardDiag))
        {
            sw.Stop();
            RecordTelemetry(pluginId, "material", isolationMode, sw.ElapsedMilliseconds, ExtensionOperationStatus.Failed, guardDiag?.Code);
            return ExtensionResult<ExtensionMaterialDescription>.Failure(guardDiag?.Message ?? "Plugin invocation blocked.", effectiveContext.Diagnostics.Snapshot());
        }

        ExtensionRegistry registry = CaptureRegistry();
        ExtensionResult<ExtensionMaterialDescription> result;

        if (useOutOfProcess)
        {
            result = await InvokeMaterialInterpreterOutOfProcessAsync(registry, pluginId, material, effectiveContext, forceIsolatedOutOfProcess).ConfigureAwait(false);
        }
        else
        {
            result = await registry
                .ExecuteInProcessAsync<IExtensionMaterialInterpreter, ExtensionMaterialDescription>(
                    pluginId,
                    (interpreter, ctx) => interpreter.InterpretMaterialAsync(material, ctx),
                    effectiveContext)
                .ConfigureAwait(false);
        }

        sw.Stop();
        SyncInvocationOutcome(pluginId, registry, useOutOfProcess, result.Status, result.ErrorMessage, result.Diagnostics);
        RecordTelemetry(pluginId, "material", isolationMode, sw.ElapsedMilliseconds, result.Status, ResolveErrorCode(result.Status, result.Diagnostics));
        return result;
    }

    public async ValueTask<ExtensionResult<ExtensionVariantAdaptation>> InvokeVariantAdapterAsync(
        string pluginId,
        ExtensionAssetDescriptor asset,
        OwnedBufferLease rawPayload,
        ExtensionOperationContext? context = null,
        bool forceIsolatedOutOfProcess = false)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(asset);
        ArgumentNullException.ThrowIfNull(rawPayload);

        var sw = Stopwatch.StartNew();
        ExtensionOperationContext effectiveContext = context ?? new ExtensionOperationContext();
        bool useOutOfProcess = ShouldDispatchOutOfProcess(pluginId, forceIsolatedOutOfProcess);
        string isolationMode = useOutOfProcess ? nameof(ExtensionIsolationMode.IsolatedOutOfProcess) : ResolveIsolationModeLabel(pluginId);

        if (!TryPreValidateCapabilityInvocation(pluginId, ExtensionCapabilityKind.VariantAdapter, ExtensionPermissions.None, effectiveContext, useOutOfProcess, out ExtensionDiagnostic? guardDiag))
        {
            sw.Stop();
            RecordTelemetry(pluginId, "variant", isolationMode, sw.ElapsedMilliseconds, ExtensionOperationStatus.Failed, guardDiag?.Code);
            return ExtensionResult<ExtensionVariantAdaptation>.Failure(guardDiag?.Message ?? "Plugin invocation blocked.", effectiveContext.Diagnostics.Snapshot());
        }

        ExtensionRegistry registry = CaptureRegistry();
        ExtensionResult<ExtensionVariantAdaptation> result;

        if (useOutOfProcess)
        {
            result = await InvokeVariantAdapterOutOfProcessAsync(registry, pluginId, asset, rawPayload, effectiveContext, forceIsolatedOutOfProcess).ConfigureAwait(false);
        }
        else
        {
            result = await registry
                .ExecuteInProcessAsync<IExtensionVariantAdapter, ExtensionVariantAdaptation>(
                    pluginId,
                    (adapter, ctx) => adapter.AdaptAsync(asset, rawPayload, ctx),
                    effectiveContext)
                .ConfigureAwait(false);
        }

        sw.Stop();
        SyncInvocationOutcome(pluginId, registry, useOutOfProcess, result.Status, result.ErrorMessage, result.Diagnostics);
        RecordTelemetry(pluginId, "variant", isolationMode, sw.ElapsedMilliseconds, result.Status, ResolveErrorCode(result.Status, result.Diagnostics));
        return result;
    }

    public async ValueTask<ExtensionResult<ExtensionEditResult>> InvokeEditorAsync(
        string pluginId,
        ExtensionEditRequest request,
        ExtensionOperationContext? context = null,
        bool forceIsolatedOutOfProcess = false)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(request);

        var sw = Stopwatch.StartNew();
        ExtensionOperationContext effectiveContext = context ?? new ExtensionOperationContext();
        bool useOutOfProcess = ShouldDispatchOutOfProcess(pluginId, forceIsolatedOutOfProcess);
        string isolationMode = useOutOfProcess ? nameof(ExtensionIsolationMode.IsolatedOutOfProcess) : ResolveIsolationModeLabel(pluginId);

        if (!TryPreValidateCapabilityInvocation(pluginId, ExtensionCapabilityKind.AssetEditor, ExtensionPermissions.None, effectiveContext, useOutOfProcess, out ExtensionDiagnostic? guardDiag))
        {
            sw.Stop();
            RecordTelemetry(pluginId, "editor", isolationMode, sw.ElapsedMilliseconds, ExtensionOperationStatus.Failed, guardDiag?.Code);
            return ExtensionResult<ExtensionEditResult>.Failure(guardDiag?.Message ?? "Plugin invocation blocked.", effectiveContext.Diagnostics.Snapshot());
        }

        ExtensionRegistry registry = CaptureRegistry();
        ExtensionResult<ExtensionEditResult> result;

        if (useOutOfProcess)
        {
            result = await InvokeEditorOutOfProcessAsync(registry, pluginId, request, effectiveContext, forceIsolatedOutOfProcess).ConfigureAwait(false);
        }
        else
        {
            result = await registry
                .ExecuteInProcessAsync<IExtensionAssetEditor, ExtensionEditResult>(
                    pluginId,
                    (editor, ctx) => editor.EditAsync(request, ctx),
                    effectiveContext)
                .ConfigureAwait(false);
        }

        sw.Stop();
        SyncInvocationOutcome(pluginId, registry, useOutOfProcess, result.Status, result.ErrorMessage, result.Diagnostics);
        RecordTelemetry(pluginId, "editor", isolationMode, sw.ElapsedMilliseconds, result.Status, ResolveErrorCode(result.Status, result.Diagnostics));
        return result;
    }

    public Task<OutOfProcessInvocationResponse> InvokeOutOfProcessAsync(
        string pluginId,
        string method,
        string payloadJson,
        ExtensionOperationContext? context = null)
        => InvokeOutOfProcessAsync(pluginId, method, payloadJson, context, inputPayloadFilePath: null, outputPayloadFilePath: null, allowInProcessManifestInIsolatedWorker: false);

    public async Task<OutOfProcessInvocationResponse> InvokeOutOfProcessAsync(
        string pluginId,
        string method,
        string payloadJson,
        ExtensionOperationContext? context,
        string? inputPayloadFilePath,
        string? outputPayloadFilePath,
        bool allowInProcessManifestInIsolatedWorker = false)
    {
        ThrowIfDisposed();
        var sw = Stopwatch.StartNew();
        ExtensionOperationContext effectiveContext = context ?? new ExtensionOperationContext();
        string isolationMode = allowInProcessManifestInIsolatedWorker
            ? nameof(ExtensionIsolationMode.IsolatedOutOfProcess)
            : ResolveIsolationModeLabel(pluginId);

        if (!TryPreValidateOutOfProcessInvocation(pluginId, effectiveContext, out ExtensionDiagnostic? guardDiag))
        {
            sw.Stop();
            RecordTelemetry(
                pluginId,
                string.IsNullOrWhiteSpace(method) ? "out-of-process" : method,
                isolationMode,
                sw.ElapsedMilliseconds,
                ExtensionOperationStatus.Failed,
                guardDiag?.Code);
            return new OutOfProcessInvocationResponse(
                ExtensionOperationStatus.Failed,
                PayloadJson: null,
                ErrorMessage: guardDiag?.Message ?? "Out-of-process plugin invocation blocked.",
                ExitCode: null,
                WasTerminatedForTimeout: false,
                Diagnostics: effectiveContext.Diagnostics.Snapshot());
        }

        ExtensionRegistry registry = CaptureRegistry();
        bool requireIntegrity = ResolveSlotIntegrityRequired(pluginId);

        OutOfProcessInvocationResponse response = await registry
            .ExecuteOutOfProcessAsync(
                pluginId,
                method,
                payloadJson,
                effectiveContext,
                inputPayloadFilePath,
                outputPayloadFilePath,
                allowInProcessManifestInIsolatedWorker,
                requireIntegrity)
            .ConfigureAwait(false);

        sw.Stop();
        SyncInvocationOutcome(pluginId, registry, isOutOfProcess: true, response.Status, response.ErrorMessage, response.Diagnostics);
        RecordTelemetry(pluginId, string.IsNullOrWhiteSpace(method) ? "out-of-process" : method, isolationMode, sw.ElapsedMilliseconds, response.Status, ResolveErrorCode(response.Status, response.Diagnostics));
        return response;
    }

    private bool ShouldDispatchOutOfProcess(string pluginId, bool forceIsolatedOutOfProcess)
    {
        if (forceIsolatedOutOfProcess)
        {
            return true;
        }

        if (string.IsNullOrWhiteSpace(pluginId))
        {
            return false;
        }

        lock (_sync)
        {
            if (_slots.TryGetValue(pluginId.Trim(), out PluginSlot? slot)
                && slot.Manifest?.IsolationMode == ExtensionIsolationMode.IsolatedOutOfProcess)
            {
                return true;
            }
        }

        return false;
    }

    private bool ResolveSlotIntegrityRequired(string pluginId)
    {
        if (string.IsNullOrWhiteSpace(pluginId))
        {
            return _lastRequireIntegrityCheck;
        }

        lock (_sync)
        {
            return _slots.TryGetValue(pluginId.Trim(), out PluginSlot? slot)
                ? slot.IntegrityRequired
                : _lastRequireIntegrityCheck;
        }
    }

    private bool TryPreValidateCapabilityInvocation(
        string pluginId,
        ExtensionCapabilityKind requiredCapability,
        ExtensionPermissions requiredPermission,
        ExtensionOperationContext context,
        bool isOutOfProcess,
        out ExtensionDiagnostic? diagnostic)
    {
        diagnostic = null;
        if (string.IsNullOrWhiteSpace(pluginId))
        {
            diagnostic = new ExtensionDiagnostic("EXT_NOT_FOUND", ExtensionDiagnosticSeverity.Error, "Plugin ID is required.");
            context.Diagnostics.Add(diagnostic);
            return false;
        }

        lock (_sync)
        {
            if (!_slots.TryGetValue(pluginId.Trim(), out PluginSlot? slot))
            {
                return true;
            }

            // 1. Strict capability allowlist check first.
            if (slot.Manifest is not null && !slot.Manifest.HasDeclaredCapability(requiredCapability))
            {
                diagnostic = new ExtensionDiagnostic(
                    "EXT_CAPABILITY_DENIED",
                    ExtensionDiagnosticSeverity.Error,
                    $"Plugin '{slot.PluginId}' does not declare capability '{requiredCapability}' in its manifest allowlist.",
                    slot.PluginId);
                context.Diagnostics.Add(diagnostic);
                Diagnostics.Add(diagnostic);
                return false;
            }

            // 2. Fine-grained manifest permission check.
            if (slot.Manifest is not null
                && requiredPermission != ExtensionPermissions.None
                && !ExtensionPackageVerifier.VerifyPermission(slot.Manifest, requiredPermission, out diagnostic))
            {
                context.Diagnostics.Add(diagnostic!);
                Diagnostics.Add(diagnostic!);
                return false;
            }

            // 3. Package-wide integrity verification prior to invocation.
            if (slot.IntegrityRequired)
            {
                bool shouldVerify = isOutOfProcess
                    || (slot.Handle is not null && !slot.Handle.UsesSharedHostAssembly);
                if (shouldVerify)
                {
                    return TryVerifySlotAssemblyIntegrityLocked(slot, context, out diagnostic);
                }
            }
        }

        return true;
    }

    private bool TryValidateScopedWriteForSlot(
        string pluginId,
        string outputRootDirectory,
        string relativeTargetPath,
        ExtensionOperationContext context,
        out ExtensionDiagnostic? diagnostic)
    {
        diagnostic = null;
        ExtensionManifest? manifest = null;
        lock (_sync)
        {
            if (!string.IsNullOrWhiteSpace(pluginId) && _slots.TryGetValue(pluginId.Trim(), out PluginSlot? slot))
            {
                manifest = slot.Manifest;
            }
        }

        if (manifest is null)
        {
            return true;
        }

        if (!ExtensionPackageVerifier.VerifyScopedWritePath(manifest, outputRootDirectory, relativeTargetPath, out _, out diagnostic))
        {
            context.Diagnostics.Add(diagnostic!);
            Diagnostics.Add(diagnostic!);
            return false;
        }

        return true;
    }

    private bool TryPreValidateOutOfProcessInvocation(
        string pluginId,
        ExtensionOperationContext context,
        out ExtensionDiagnostic? diagnostic)
    {
        diagnostic = null;
        if (string.IsNullOrWhiteSpace(pluginId))
        {
            return true;
        }

        lock (_sync)
        {
            if (!_slots.TryGetValue(pluginId.Trim(), out PluginSlot? slot))
            {
                return true;
            }

            if (slot.IntegrityRequired
                && slot.Status is PluginRuntimeStatus.OutOfProcessReady or PluginRuntimeStatus.Loaded or PluginRuntimeStatus.Faulted)
            {
                return TryVerifySlotAssemblyIntegrityLocked(slot, context, out diagnostic);
            }
        }

        return true;
    }

    private bool TryVerifySlotAssemblyIntegrityLocked(
        PluginSlot slot,
        ExtensionOperationContext context,
        out ExtensionDiagnostic? diagnostic)
    {
        diagnostic = null;
        string? expectedSha256 = !string.IsNullOrWhiteSpace(slot.EffectiveSha256)
            ? slot.EffectiveSha256
            : slot.Manifest?.Sha256;

        if (!string.IsNullOrWhiteSpace(expectedSha256))
        {
            if (string.IsNullOrWhiteSpace(slot.EntryAssemblyPath) || !File.Exists(slot.EntryAssemblyPath))
            {
                UnloadSlotLocked(slot);
                _registry!.Unregister(slot.PluginId);
                slot.Status = PluginRuntimeStatus.VerificationFailed;
                diagnostic = new ExtensionDiagnostic(
                    "EXT_INTEGRITY_FILE_MISSING",
                    ExtensionDiagnosticSeverity.Error,
                    $"Entry assembly '{slot.EntryAssemblyPath ?? slot.Manifest?.EntryAssembly ?? string.Empty}' for plugin '{slot.PluginId}' is missing on disk.",
                    slot.PluginId);
                slot.LastFault = diagnostic;
                context.Diagnostics.Add(diagnostic);
                Diagnostics.Add(diagnostic);
                return false;
            }

            string? currentSha = TryComputeFileSha256(slot.EntryAssemblyPath);
            if (string.IsNullOrWhiteSpace(currentSha) || !FixedTimeEqualsHex(expectedSha256, currentSha))
            {
                UnloadSlotLocked(slot);
                _registry!.Unregister(slot.PluginId);
                slot.Status = PluginRuntimeStatus.VerificationFailed;
                diagnostic = new ExtensionDiagnostic(
                    "EXT_INTEGRITY_MISMATCH",
                    ExtensionDiagnosticSeverity.Error,
                    $"Detected post-load SHA-256 tampering on entry assembly '{slot.EntryAssemblyPath}' for plugin '{slot.PluginId}'.",
                    slot.PluginId);
                slot.LastFault = diagnostic;
                context.Diagnostics.Add(diagnostic);
                Diagnostics.Add(diagnostic);
                return false;
            }
        }

        // Verify all declared FileHashes across the package directory.
        if (slot.Manifest?.FileHashes is { Count: > 0 } && !string.IsNullOrWhiteSpace(slot.PackageRootDirectory))
        {
            ExtensionPackageVerificationResult pkgCheck = ExtensionPackageVerifier.VerifyManifest(
                slot.Manifest,
                _hostApiVersion,
                slot.PackageRootDirectory,
                requireIntegrityCheck: true);
            if (!pkgCheck.IsIntegrityValid)
            {
                UnloadSlotLocked(slot);
                _registry!.Unregister(slot.PluginId);
                slot.Status = PluginRuntimeStatus.VerificationFailed;
                diagnostic = pkgCheck.Diagnostics.FirstOrDefault(static d => d.Severity == ExtensionDiagnosticSeverity.Error)
                    ?? new ExtensionDiagnostic(
                        "EXT_INTEGRITY_MISMATCH",
                        ExtensionDiagnosticSeverity.Error,
                        $"Detected package file SHA-256 tampering for plugin '{slot.PluginId}'.",
                        slot.PluginId);
                slot.LastFault = diagnostic;
                context.Diagnostics.Add(diagnostic);
                Diagnostics.Add(diagnostic);
                return false;
            }
        }

        return true;
    }

    private string ResolveIsolationModeLabel(string pluginId)
    {
        if (string.IsNullOrWhiteSpace(pluginId))
        {
            return "Unknown";
        }

        lock (_sync)
        {
            if (!_disposed && _slots.TryGetValue(pluginId.Trim(), out PluginSlot? slot))
            {
                return slot.Manifest?.IsolationMode.ToString() ?? "Legacy";
            }
        }

        return "Unknown";
    }

    private void RecordTelemetry(
        string pluginId,
        string capability,
        string isolationMode,
        long elapsedMs,
        ExtensionOperationStatus status,
        string? errorCode)
    {
        var entry = new PluginInvocationTelemetry(
            pluginId ?? string.Empty,
            capability,
            isolationMode,
            Math.Max(0L, elapsedMs),
            status,
            status is ExtensionOperationStatus.Succeeded or ExtensionOperationStatus.SucceededWithWarnings ? null : errorCode,
            DateTimeOffset.UtcNow);

        lock (_sync)
        {
            _lastTelemetry = entry;
            if (_telemetry.Count >= 1024)
            {
                _telemetry.RemoveAt(0);
            }
            _telemetry.Add(entry);
        }
    }

    public static string? ResolveErrorCode(
        ExtensionOperationStatus status,
        IReadOnlyList<ExtensionDiagnostic>? diagnostics)
    {
        if (status is ExtensionOperationStatus.Succeeded or ExtensionOperationStatus.SucceededWithWarnings)
        {
            return null;
        }

        if (diagnostics is not null)
        {
            for (int i = diagnostics.Count - 1; i >= 0; i--)
            {
                if (diagnostics[i].Severity == ExtensionDiagnosticSeverity.Error && !string.IsNullOrWhiteSpace(diagnostics[i].Code))
                {
                    return diagnostics[i].Code;
                }
            }
        }

        return status switch
        {
            ExtensionOperationStatus.TimedOut => "EXT_TIMEOUT",
            ExtensionOperationStatus.Cancelled => "EXT_CANCELLED",
            ExtensionOperationStatus.Unsupported => "EXT_UNSUPPORTED",
            ExtensionOperationStatus.Faulted => "EXT_FAULT",
            _ => "EXT_FAILED"
        };
    }

    private static bool FixedTimeEqualsHex(string a, string b)
    {
        byte[] left = Encoding.ASCII.GetBytes(a.Trim().ToLowerInvariant());
        byte[] right = Encoding.ASCII.GetBytes(b.Trim().ToLowerInvariant());
        return left.Length == right.Length && CryptographicOperations.FixedTimeEquals(left, right);
    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            UnloadAllSlotsLocked();
            _slots.Clear();
            _registry?.Dispose();
        }
    }

    private IReadOnlyList<PluginRuntimeEntry> ReloadInternalLocked(
        bool requireIntegrityCheck,
        bool reloadConfigFromDisk)
    {
        UnloadAllSlotsLocked();
        _slots.Clear();

        if (!_initialized || (reloadConfigFromDisk && File.Exists(_configurationPath)))
        {
            _configuration = LoadConfigurationFromDisk(_configurationPath, Diagnostics);
        }

        _registry = CreateRegistry();
        ApplyPinsLocked(_registry, _configuration!);
        _initialized = true;

        List<string> discoveryRoots = CollectDiscoveryRootsLocked();
        for (int r = 0; r < discoveryRoots.Count; r++)
        {
            DiscoverExtensionPackagesInRootLocked(discoveryRoots[r], requireIntegrityCheck);
        }

        if (_includeLegacyDecryptionDirectories)
        {
            DiscoverLegacyDecryptionDirectoryLocked(DecryptionHelper.GetAppDecryptionPluginsDirectory());
            DiscoverLegacyDecryptionDirectoryLocked(DecryptionHelper.GetUserDecryptionPluginsDirectory());
        }

        return GetEntriesSnapshotLocked();
    }

    private void DiscoverExtensionPackagesInRootLocked(string rootDir, bool requireIntegrityCheck)
    {
        if (string.IsNullOrWhiteSpace(rootDir) || !Directory.Exists(rootDir))
        {
            return;
        }

        string normalizedRoot;
        try
        {
            normalizedRoot = Path.GetFullPath(rootDir);
        }
        catch (Exception ex)
        {
            Diagnostics.Warn("EXT_DISCOVERY_ROOT_INVALID", $"Skipped invalid plugin root '{rootDir}': {ex.Message}");
            return;
        }

        if (SafePathValidator.TryResolveSafeOutputPath(
                normalizedRoot,
                ExtensionRegistry.ManifestFileName,
                out string directManifestPath,
                out _)
            && File.Exists(directManifestPath))
        {
            ProcessPackageDirectoryLocked(normalizedRoot, requireIntegrityCheck);
            return;
        }

        string[] candidateDirs;
        try
        {
            candidateDirs = Directory.GetDirectories(normalizedRoot);
            Array.Sort(candidateDirs, StringComparer.Ordinal);
        }
        catch (Exception ex)
        {
            Diagnostics.Warn("EXT_DISCOVERY_IO", $"Unable to enumerate plugin directory '{normalizedRoot}': {ex.Message}");
            return;
        }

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
                    $"Skipped unsafe plugin directory '{packageDir}': {dirError}");
                continue;
            }

            if (!SafePathValidator.TryResolveSafeOutputPath(
                    packageDir,
                    ExtensionRegistry.ManifestFileName,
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

            ProcessPackageDirectoryLocked(packageDir, requireIntegrityCheck);
        }
    }

    private void ProcessPackageDirectoryLocked(string packageDir, bool requireIntegrityCheck)
    {
        if (!TryReadManifestFromPackageDirectory(packageDir, out ExtensionManifest? manifest, out ExtensionDiagnostic? parseFault)
            || manifest is null)
        {
            string fallbackId = $"invalid.{SanitizePluginIdSegment(Path.GetFileName(packageDir))}";
            string uniqueFallbackId = EnsureUniqueSlotIdLocked(fallbackId);
            if (parseFault is not null)
            {
                Diagnostics.Add(parseFault);
            }

            _slots[uniqueFallbackId] = new PluginSlot
            {
                PluginId = uniqueFallbackId,
                Name = Path.GetFileName(packageDir),
                Version = "0.0.0",
                Origin = PluginOrigin.ExtensionPackage,
                Status = PluginRuntimeStatus.VerificationFailed,
                LastFault = parseFault,
                PackageRootDirectory = packageDir
            };
            return;
        }

        string slotId = string.IsNullOrWhiteSpace(manifest.Id)
            ? EnsureUniqueSlotIdLocked($"invalid.{SanitizePluginIdSegment(Path.GetFileName(packageDir))}")
            : manifest.Id;

        if (_slots.ContainsKey(slotId))
        {
            Diagnostics.Warn(
                "EXT_DUPLICATE_ID",
                $"Skipped duplicate plugin '{slotId}' in '{packageDir}' because it was already discovered.",
                slotId);
            return;
        }

        ExtensionPackageVerificationResult verification = ExtensionPackageVerifier.VerifyManifest(
            manifest,
            _hostApiVersion,
            packageDir,
            requireIntegrityCheck);
        AddDiagnostics(verification.Diagnostics);

        string? resolvedEntryPath = TryResolveExistingEntryAssembly(packageDir, manifest.EntryAssembly);
        string? effectiveSha256 = resolvedEntryPath is not null ? TryComputeFileSha256(resolvedEntryPath) : null;
        bool hasConsent = manifest.IsolationMode == ExtensionIsolationMode.TrustedInProcess
            && PluginAssemblyLoader.HasMatchingInProcessConsent(
                _configuration!.TrustedInProcessConsents,
                manifest.Id,
                effectiveSha256);

        var slot = new PluginSlot
        {
            PluginId = slotId,
            Name = string.IsNullOrWhiteSpace(manifest.Name) ? slotId : manifest.Name,
            Version = manifest.Version,
            Origin = PluginOrigin.ExtensionPackage,
            Manifest = manifest,
            RiskReport = verification.RiskReport,
            VerificationResult = verification,
            Capabilities = ExtractCapabilities(manifest),
            PackageRootDirectory = packageDir,
            EntryAssemblyPath = resolvedEntryPath,
            EffectiveSha256 = effectiveSha256,
            IntegrityRequired = requireIntegrityCheck,
            HasInProcessConsent = hasConsent
        };

        _slots[slotId] = slot;

        if (!verification.IsValid)
        {
            slot.Status = PluginRuntimeStatus.VerificationFailed;
            return;
        }

        if (_configuration!.DisabledPluginIds.Contains(slotId))
        {
            slot.Status = PluginRuntimeStatus.Disabled;
            return;
        }

        if (manifest.IsolationMode == ExtensionIsolationMode.IsolatedOutOfProcess)
        {
            slot.Status = PluginRuntimeStatus.OutOfProcessReady;
            RegisterActiveSlotInRegistryLocked(slot);
            RegisterOutOfProcessCodecsLocked(slot);
            return;
        }

        if (!hasConsent)
        {
            slot.Status = PluginRuntimeStatus.AwaitingConsent;
            return;
        }

        bool loaded = PluginAssemblyLoader.TryLoadExtensionPackage(
            manifest,
            packageDir,
            _configuration!.TrustedInProcessConsents,
            out PluginLoadResult loadResult,
            _hostApiVersion,
            requireIntegrityCheck);

        slot.VerificationResult = loadResult.Verification;
        slot.RiskReport = loadResult.RiskReport;
        slot.EffectiveSha256 = loadResult.EffectiveSha256 ?? effectiveSha256;
        slot.EntryAssemblyPath = loadResult.ResolvedEntryAssemblyPath ?? resolvedEntryPath;
        AddDiagnostics(loadResult.Diagnostics);

        if (!loaded || loadResult.Handle is null)
        {
            slot.Status = loadResult.Status;
            slot.LastFault = loadResult.LastFault;
            return;
        }

        ActivateLoadedHandleLocked(slot, loadResult.Handle, out _);
    }

    private void DiscoverLegacyDecryptionDirectoryLocked(string directoryPath)
    {
        if (string.IsNullOrWhiteSpace(directoryPath) || !Directory.Exists(directoryPath))
        {
            return;
        }

        string fullRoot;
        try
        {
            fullRoot = Path.GetFullPath(directoryPath);
        }
        catch
        {
            return;
        }

        string[] dllFiles;
        try
        {
            dllFiles = Directory.GetFiles(fullRoot, "*.dll", SearchOption.TopDirectoryOnly);
            Array.Sort(dllFiles, StringComparer.OrdinalIgnoreCase);
        }
        catch
        {
            return;
        }

        if (dllFiles.Length == 0)
        {
            return;
        }

        for (int i = 0; i < dllFiles.Length; i++)
        {
            string dllPath = Path.GetFullPath(dllFiles[i]);
            if (!SafePathValidator.TryValidateTargetWithinRoot(fullRoot, dllPath, out _, allowEqualToRoot: false))
            {
                continue;
            }

            DecryptionHelper.LoadDecryptionPlugin(dllPath);

            string stem = Path.GetFileNameWithoutExtension(dllPath);
            string baseId = $"legacy.decryption.{SanitizePluginIdSegment(stem)}";
            string slotId = EnsureUniqueSlotIdLocked(baseId);
            string? sha256 = TryComputeFileSha256(dllPath);

            _slots[slotId] = new PluginSlot
            {
                PluginId = slotId,
                Name = stem,
                Version = "legacy",
                Origin = PluginOrigin.LegacyDecryptionPlugin,
                Status = PluginRuntimeStatus.LegacyDecryptionLoaded,
                PackageRootDirectory = fullRoot,
                EntryAssemblyPath = dllPath,
                EffectiveSha256 = sha256
            };
        }
    }

    private bool ActivateLoadedHandleLocked(
        PluginSlot slot,
        LoadedPluginHandle handle,
        out ExtensionDiagnostic? fault)
    {
        fault = null;
        var registeredProviders = new List<string>();
        var registeredAdapters = new List<string>();
        var registeredModules = new List<string>();

        try
        {
            for (int i = 0; i < handle.StreamTransformProviders.Count; i++)
            {
                IStreamTransformProvider provider = handle.StreamTransformProviders[i];
                DecryptionHelper.RegisterProvider(provider);
                registeredProviders.Add(provider.Id);
            }

            for (int i = 0; i < handle.VariantAdapters.Count; i++)
            {
                IGameVariantAdapter adapter = handle.VariantAdapters[i];
                DecryptionHelper.RegisterVariantAdapter(adapter);
                registeredAdapters.Add(adapter.Id);
            }

            for (int i = 0; i < handle.MiddlewareModules.Count; i++)
            {
                IExternalMiddlewareModule module = handle.MiddlewareModules[i];
                EnsureMiddlewareRegistryLocked().Register(module);
                registeredModules.Add(module.ModuleId);
            }

            slot.Handle = handle;
            slot.Status = PluginRuntimeStatus.Loaded;
            slot.LastFault = null;
            slot.HasInProcessConsent = true;
            slot.RegisteredProviderIds.Clear();
            slot.RegisteredProviderIds.AddRange(registeredProviders);
            slot.RegisteredVariantAdapterIds.Clear();
            slot.RegisteredVariantAdapterIds.AddRange(registeredAdapters);
            slot.RegisteredMiddlewareModuleIds.Clear();
            slot.RegisteredMiddlewareModuleIds.AddRange(registeredModules);

            RegisterActiveSlotInRegistryLocked(slot);
            RegisterInProcessCodecsLocked(slot, handle);
            return true;
        }
        catch (Exception ex)
        {
            for (int i = 0; i < registeredProviders.Count; i++)
            {
                DecryptionHelper.UnregisterProvider(registeredProviders[i]);
            }

            for (int i = 0; i < registeredAdapters.Count; i++)
            {
                DecryptionHelper.UnregisterVariantAdapter(registeredAdapters[i]);
            }

            for (int i = 0; i < registeredModules.Count; i++)
            {
                EnsureMiddlewareRegistryLocked().Unregister(registeredModules[i]);
            }

            handle.Unload();
            fault = new ExtensionDiagnostic(
                "EXT_ACTIVATE_FAULT",
                ExtensionDiagnosticSeverity.Error,
                $"Plugin '{slot.PluginId}' faulted during host registration: {ex.GetType().Name}: {ex.Message}",
                slot.PluginId,
                ex.StackTrace);
            Diagnostics.Add(fault);

            slot.Handle = null;
            slot.Status = PluginRuntimeStatus.Faulted;
            slot.LastFault = fault;
            slot.RegisteredProviderIds.Clear();
            slot.RegisteredVariantAdapterIds.Clear();
            slot.RegisteredMiddlewareModuleIds.Clear();
            return false;
        }
    }

    private void RegisterActiveSlotInRegistryLocked(PluginSlot slot)
    {
        if (slot.Manifest is null)
        {
            return;
        }

        // If this ID was already registered earlier in the current registry (e.g. disable -> re-enable),
        // rebuild a clean registry snapshot containing all currently active slots without disposing active instances.
        if (_registry!.TryGetEntry(slot.PluginId, out _))
        {
            RebuildRegistryFromActiveSlotsLocked();
            return;
        }

        if (slot.Status == PluginRuntimeStatus.Loaded && slot.Handle?.Extension is not null)
        {
            _registry.RegisterInProcess(
                slot.Manifest,
                slot.Handle.Extension,
                slot.PackageRootDirectory,
                requireIntegrityCheck: false);
        }
        else if (slot.Status == PluginRuntimeStatus.OutOfProcessReady)
        {
            _registry.RegisterManifest(
                slot.Manifest,
                slot.PackageRootDirectory,
                requireIntegrityCheck: false);
        }
    }

    private void RebuildRegistryFromActiveSlotsLocked()
    {
        ExtensionRegistry rebuilt = CreateRegistry();
        ApplyPinsLocked(rebuilt, _configuration!);

        foreach (PluginSlot slot in _slots.Values)
        {
            if (slot.Manifest is null)
            {
                continue;
            }

            if (slot.Status == PluginRuntimeStatus.Loaded && slot.Handle?.Extension is not null)
            {
                rebuilt.RegisterInProcess(
                    slot.Manifest,
                    slot.Handle.Extension,
                    slot.PackageRootDirectory,
                    requireIntegrityCheck: false);
            }
            else if (slot.Status == PluginRuntimeStatus.OutOfProcessReady)
            {
                rebuilt.RegisterManifest(
                    slot.Manifest,
                    slot.PackageRootDirectory,
                    requireIntegrityCheck: false);
            }
        }

        _registry = rebuilt;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void UnloadSlotLocked(PluginSlot slot)
    {
        for (int i = 0; i < slot.RegisteredProviderIds.Count; i++)
        {
            DecryptionHelper.UnregisterProvider(slot.RegisteredProviderIds[i]);
        }

        for (int i = 0; i < slot.RegisteredVariantAdapterIds.Count; i++)
        {
            DecryptionHelper.UnregisterVariantAdapter(slot.RegisteredVariantAdapterIds[i]);
        }

        for (int i = 0; i < slot.RegisteredMiddlewareModuleIds.Count; i++)
        {
            EnsureMiddlewareRegistryLocked().Unregister(slot.RegisteredMiddlewareModuleIds[i]);
        }

        for (int i = 0; i < slot.BlockCompressionRegistrations.Count; i++)
        {
            try
            {
                slot.BlockCompressionRegistrations[i].Dispose();
            }
            catch
            {
            }
        }

        slot.BlockCompressionRegistrations.Clear();
        slot.RegisteredCodecIds.Clear();
        slot.RegisteredProviderIds.Clear();
        slot.RegisteredVariantAdapterIds.Clear();
        slot.RegisteredMiddlewareModuleIds.Clear();

        _registry?.Unregister(slot.PluginId);

        if (slot.Origin == PluginOrigin.LegacyDecryptionPlugin && !string.IsNullOrWhiteSpace(slot.EntryAssemblyPath))
        {
            DecryptionHelper.UnloadDecryptionPlugin(slot.EntryAssemblyPath);
        }

        if (slot.Handle is not null)
        {
            slot.Handle.Unload();
            slot.Handle = null;
        }
    }

    private void UnloadAllSlotsLocked()
    {
        foreach (PluginSlot slot in _slots.Values)
        {
            UnloadSlotLocked(slot);
        }
    }

    private void SyncInvocationOutcome(
        string pluginId,
        ExtensionRegistry registry,
        bool isOutOfProcess,
        ExtensionOperationStatus status,
        string? errorMessage,
        IReadOnlyList<ExtensionDiagnostic> diagnostics)
    {
        if (status is ExtensionOperationStatus.Succeeded or ExtensionOperationStatus.SucceededWithWarnings)
        {
            if (isOutOfProcess)
            {
                lock (_sync)
                {
                    if (!_disposed && _slots.TryGetValue(pluginId, out PluginSlot? slot)
                        && slot.Manifest?.IsolationMode == ExtensionIsolationMode.IsolatedOutOfProcess)
                    {
                        if (slot.HadOutOfProcessFailure)
                        {
                            slot.OutOfProcessRecoveryCount++;
                            slot.HadOutOfProcessFailure = false;
                        }

                        if (slot.Status == PluginRuntimeStatus.Faulted)
                        {
                            slot.Status = PluginRuntimeStatus.OutOfProcessReady;
                        }
                    }
                }
            }

            return;
        }

        if (status is not (ExtensionOperationStatus.Faulted or ExtensionOperationStatus.TimedOut))
        {
            return;
        }

        ExtensionDiagnostic? fault = null;
        if (registry.TryGetEntry(pluginId, out RegisteredExtensionEntry? regEntry) && regEntry?.LastFault is not null)
        {
            fault = regEntry.LastFault;
        }
        else if (diagnostics.Count > 0)
        {
            for (int i = diagnostics.Count - 1; i >= 0; i--)
            {
                if (diagnostics[i].Severity == ExtensionDiagnosticSeverity.Error)
                {
                    fault = diagnostics[i];
                    break;
                }
            }
        }

        fault ??= new ExtensionDiagnostic(
            "EXT_RUNTIME_FAULT",
            ExtensionDiagnosticSeverity.Error,
            errorMessage ?? $"Extension '{pluginId}' faulted during execution.",
            pluginId);

        lock (_sync)
        {
            if (!_disposed && _slots.TryGetValue(pluginId, out PluginSlot? slot))
            {
                slot.LastFault = fault;
                if (isOutOfProcess && slot.Manifest?.IsolationMode == ExtensionIsolationMode.IsolatedOutOfProcess)
                {
                    slot.HadOutOfProcessFailure = true;
                    if (status == ExtensionOperationStatus.TimedOut)
                    {
                        slot.OutOfProcessTimeoutCount++;
                    }
                    else
                    {
                        slot.OutOfProcessFaultCount++;
                    }
                    // Keep IsolatedOutOfProcess slots recoverable on subsequent invocations without requiring manual reload.
                    slot.Status = PluginRuntimeStatus.OutOfProcessReady;
                }
                else
                {
                    slot.Status = PluginRuntimeStatus.Faulted;
                }
            }
        }

        Diagnostics.Add(fault);
    }

    private void RegisterInProcessCodecsLocked(PluginSlot slot, LoadedPluginHandle handle)
    {
        if (slot.Manifest is null
            || !slot.Manifest.HasDeclaredCapability(ExtensionCapabilityKind.Codec)
            || handle.Extension is not IExtensionCodec codec)
        {
            return;
        }

        List<int> numericIds = ExtractDeclaredNumericCodecIds(slot.Manifest);
        var bridge = new ExtensionCodecBlockCompressionBridge(slot.PluginId, codec, numericIds);
        if (numericIds.Count > 0)
        {
            for (int i = 0; i < numericIds.Count; i++)
            {
                slot.BlockCompressionRegistrations.Add(BlockCompressionRegistry.Register(numericIds[i], bridge));
                slot.RegisteredCodecIds.Add($"codec:{numericIds[i]}");
            }
        }
        else
        {
            slot.BlockCompressionRegistrations.Add(BlockCompressionRegistry.Register(bridge));
            slot.RegisteredCodecIds.Add(slot.PluginId);
        }
    }

    private void RegisterOutOfProcessCodecsLocked(PluginSlot slot)
    {
        if (slot.Manifest is null || !slot.Manifest.HasDeclaredCapability(ExtensionCapabilityKind.Codec))
        {
            return;
        }

        List<int> numericIds = ExtractDeclaredNumericCodecIds(slot.Manifest);
        string primaryFormat = ExtractPrimaryFormatIdForCapability(slot.Manifest, ExtensionCapabilityKind.Codec) ?? slot.PluginId;
        var bridge = new OutOfProcessCodecBlockCompressionBridge(this, slot.PluginId, primaryFormat, numericIds);
        if (numericIds.Count > 0)
        {
            for (int i = 0; i < numericIds.Count; i++)
            {
                slot.BlockCompressionRegistrations.Add(BlockCompressionRegistry.Register(numericIds[i], bridge));
                slot.RegisteredCodecIds.Add($"codec:{numericIds[i]}");
            }
        }
    }

    private static List<int> ExtractDeclaredNumericCodecIds(ExtensionManifest manifest)
    {
        var ids = new List<int>();
        var seen = new HashSet<int>();
        if (manifest.Capabilities is null)
        {
            return ids;
        }

        for (int c = 0; c < manifest.Capabilities.Count; c++)
        {
            ExtensionManifestCapability cap = manifest.Capabilities[c];
            if (cap.CapabilityKind != ExtensionCapabilityKind.Codec || cap.FormatIds is null)
            {
                continue;
            }

            for (int f = 0; f < cap.FormatIds.Count; f++)
            {
                if (TryParseNumericCodecId(cap.FormatIds[f], out int parsedId) && seen.Add(parsedId))
                {
                    ids.Add(parsedId);
                }
            }
        }

        return ids;
    }

    private static bool TryParseNumericCodecId(string? formatId, out int codecId)
    {
        codecId = 0;
        if (string.IsNullOrWhiteSpace(formatId))
        {
            return false;
        }

        string token = formatId.Trim();
        if (token.StartsWith("codec:", StringComparison.OrdinalIgnoreCase))
        {
            token = token.Substring(6);
        }
        else if (token.StartsWith("unityfs:", StringComparison.OrdinalIgnoreCase))
        {
            token = token.Substring(8);
        }
        else if (token.StartsWith("block:", StringComparison.OrdinalIgnoreCase))
        {
            token = token.Substring(6);
        }

        return int.TryParse(token, NumberStyles.None, CultureInfo.InvariantCulture, out codecId)
            && codecId >= 0
            && codecId <= (int)StorageBlockFlags.CompressionTypeMask;
    }

    private static string? ExtractPrimaryFormatIdForCapability(ExtensionManifest manifest, ExtensionCapabilityKind kind)
    {
        if (manifest.Capabilities is null)
        {
            return null;
        }

        for (int i = 0; i < manifest.Capabilities.Count; i++)
        {
            ExtensionManifestCapability cap = manifest.Capabilities[i];
            if (cap.CapabilityKind == kind && cap.FormatIds is { Count: > 0 } && !string.IsNullOrWhiteSpace(cap.FormatIds[0]))
            {
                return cap.FormatIds[0];
            }
        }

        return null;
    }

    private sealed class ExtensionCodecBlockCompressionBridge : IBlockCompressionProvider
    {
        private readonly string _pluginId;
        private readonly IExtensionCodec _codec;
        private readonly HashSet<int> _numericCodecIds;

        public ExtensionCodecBlockCompressionBridge(string pluginId, IExtensionCodec codec, IReadOnlyList<int> numericCodecIds)
        {
            _pluginId = pluginId;
            _codec = codec;
            _numericCodecIds = new HashSet<int>(numericCodecIds);
        }

        public string Name => $"ExtensionCodec:{_pluginId}";
        public bool IsAvailable => true;
        public string? UnavailableDiagnostic => null;

        public bool CanHandle(int codecId, ReadOnlySpan<byte> compressedHeader)
        {
            if (_numericCodecIds.Count > 0 && !_numericCodecIds.Contains(codecId))
            {
                return false;
            }

            return _codec.CanHandleCodec($"codec:{codecId}", codecId, compressedHeader);
        }

        public int Decompress(ReadOnlySpan<byte> compressed, Span<byte> destination, int codecId)
        {
            using OwnedBufferLease inputLease = OwnedBufferLease.CopyFrom(compressed);
            var req = new ExtensionCodecRequest($"codec:{codecId}", codecId, inputLease, destination.Length);
            ExtensionResult<ExtensionCodecResult> res = _codec
                .DecompressAsync(req, new ExtensionOperationContext())
                .AsTask()
                .GetAwaiter()
                .GetResult();
            using ExtensionCodecResult? value = res.Value;
            if (!res.IsSuccess || value is null)
            {
                throw new IOException($"Extension codec '{_pluginId}' failed to decompress codec {codecId}: {res.ErrorMessage ?? res.Status.ToString()}");
            }

            if (value.OutputPayload.Length != destination.Length)
            {
                throw new IOException($"Extension codec '{_pluginId}' wrote {value.OutputPayload.Length} byte(s), expected {destination.Length} byte(s).");
            }

            value.OutputPayload.Span.CopyTo(destination);
            return value.OutputPayload.Length;
        }
    }

    private sealed class OutOfProcessCodecBlockCompressionBridge : IBlockCompressionProvider
    {
        private readonly PluginRuntimeManager _manager;
        private readonly string _pluginId;
        private readonly string _codecFormatId;
        private readonly HashSet<int> _numericCodecIds;

        public OutOfProcessCodecBlockCompressionBridge(
            PluginRuntimeManager manager,
            string pluginId,
            string codecFormatId,
            IReadOnlyList<int> numericCodecIds)
        {
            _manager = manager;
            _pluginId = pluginId;
            _codecFormatId = codecFormatId;
            _numericCodecIds = new HashSet<int>(numericCodecIds);
        }

        public string Name => $"IsolatedExtensionCodec:{_pluginId}";
        public bool IsAvailable => true;
        public string? UnavailableDiagnostic => null;

        public bool CanHandle(int codecId, ReadOnlySpan<byte> compressedHeader)
            => _numericCodecIds.Contains(codecId);

        public int Decompress(ReadOnlySpan<byte> compressed, Span<byte> destination, int codecId)
        {
            using OwnedBufferLease inputLease = OwnedBufferLease.CopyFrom(compressed);
            var req = new ExtensionCodecRequest(_codecFormatId, codecId, inputLease, destination.Length);
            ExtensionResult<ExtensionCodecResult> res = _manager
                .InvokeCodecDecompressAsync(_pluginId, req, new ExtensionOperationContext())
                .AsTask()
                .GetAwaiter()
                .GetResult();
            using ExtensionCodecResult? value = res.Value;
            if (!res.IsSuccess || value is null)
            {
                throw new IOException($"Isolated extension codec '{_pluginId}' failed to decompress codec {codecId}: {res.ErrorMessage ?? res.Status.ToString()}");
            }

            if (value.OutputPayload.Length != destination.Length)
            {
                throw new IOException($"Isolated extension codec '{_pluginId}' wrote {value.OutputPayload.Length} byte(s), expected {destination.Length} byte(s).");
            }

            value.OutputPayload.Span.CopyTo(destination);
            return value.OutputPayload.Length;
        }
    }

    private static async Task<ExtensionResult<string>> WriteArtifactTransactionallyAsync(
        string pluginId,
        string outputRootDirectory,
        string relativeDestinationPath,
        OwnedBufferLease content,
        IReadOnlyList<ExtensionDiagnostic> diagnostics,
        IReadOnlyList<string> warnings,
        ExtensionOperationContext context)
    {
        if (!SafePathValidator.TryResolveSafeOutputPath(outputRootDirectory, relativeDestinationPath, out string resolvedDestPath, out string? pathError))
        {
            return ExtensionResult<string>.Failure($"Unsafe destination path '{relativeDestinationPath}': {pathError}", diagnostics);
        }

        string? destDir = Path.GetDirectoryName(resolvedDestPath);
        if (!string.IsNullOrEmpty(destDir))
        {
            Directory.CreateDirectory(destDir);
        }

        string tempPath = $"{resolvedDestPath}.exttmp.{Guid.NewGuid():N}";
        try
        {
            await using (var fs = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, useAsync: true))
            {
                await fs.WriteAsync(content.Memory, context.CancellationToken).ConfigureAwait(false);
                await fs.FlushAsync(context.CancellationToken).ConfigureAwait(false);
            }

            File.Move(tempPath, resolvedDestPath, overwrite: true);
            return ExtensionResult<string>.Success(resolvedDestPath, diagnostics, warnings);
        }
        catch (OperationCanceledException)
        {
            TryDeleteFileQuietly(tempPath);
            return ExtensionResult<string>.Cancelled(diagnostics);
        }
        catch (Exception ex)
        {
            TryDeleteFileQuietly(tempPath);
            var fault = new ExtensionDiagnostic("EXT_WRITE_ROLLBACK", ExtensionDiagnosticSeverity.Error, $"Rolled back staged write for extension '{pluginId}': {ex.Message}", pluginId);
            context.Diagnostics.Add(fault);
            return ExtensionResult<string>.Faulted(fault.Message, context.Diagnostics.Snapshot());
        }
    }

    private async Task<ExtensionResult<ExtensionContainerContents>> InvokeContainerReaderOutOfProcessAsync(
        ExtensionRegistry registry,
        string pluginId,
        OwnedStreamLease streamLease,
        string sourceName,
        ExtensionOperationContext context,
        bool allowInProcessManifest)
    {
        string tempDir = CreateTempIpcDir();
        try
        {
            string inputFile = Path.Combine(tempDir, "input.bin");
            Stream src = streamLease.Stream;
            if (src.CanSeek)
            {
                src.Position = 0;
            }

            await using (var fs = new FileStream(inputFile, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, useAsync: true))
            {
                await src.CopyToAsync(fs, 65536, context.CancellationToken).ConfigureAwait(false);
                await fs.FlushAsync(context.CancellationToken).ConfigureAwait(false);
            }

            string payloadJson = JsonSerializer.Serialize(
                new ExtensionWorkerContainerReadRequest(sourceName),
                ExtensionWorkerProtocol.SerializerOptions);
            OutOfProcessInvocationResponse resp = await registry.ExecuteOutOfProcessAsync(
                pluginId,
                "container.read",
                payloadJson,
                context,
                inputPayloadFilePath: inputFile,
                outputPayloadFilePath: null,
                allowInProcessManifestInIsolatedWorker: allowInProcessManifest,
                requireIntegrityCheck: ResolveSlotIntegrityRequired(pluginId)).ConfigureAwait(false);

            if (resp.Status is not (ExtensionOperationStatus.Succeeded or ExtensionOperationStatus.SucceededWithWarnings))
            {
                return MapFailureResult<ExtensionContainerContents>(resp);
            }

            if (!TryExtractEnvelopeData<ExtensionWorkerContainerContentsWire>(
                    resp.PayloadJson,
                    out ExtensionWorkerContainerContentsWire? data,
                    out IReadOnlyList<string> warnings)
                || data is null)
            {
                return ExtensionResult<ExtensionContainerContents>.Faulted("Worker returned empty container payload.", resp.Diagnostics);
            }

            string formatId = data.ContainerFormatId ?? string.Empty;
            var entries = new List<ExtensionContainerEntry>(data.Entries?.Count ?? 0);
            if (data.Entries is not null)
            {
                for (int i = 0; i < data.Entries.Count; i++)
                {
                    ExtensionWorkerContainerEntryWire item = data.Entries[i];
                    entries.Add(new ExtensionContainerEntry(item.RelativePath ?? string.Empty, item.Offset, item.Length, item.FormatId));
                }
            }

            return ExtensionResult<ExtensionContainerContents>.Success(new ExtensionContainerContents(formatId, entries), resp.Diagnostics, warnings);
        }
        finally
        {
            TryDeleteDirectoryQuietly(tempDir);
        }
    }

    private async Task<ExtensionResult<ExtensionCodecResult>> InvokeCodecOutOfProcessAsync(
        ExtensionRegistry registry,
        string pluginId,
        string method,
        ExtensionCodecRequest request,
        ExtensionOperationContext context,
        bool allowInProcessManifest)
    {
        string tempDir = CreateTempIpcDir();
        try
        {
            string inputFile = Path.Combine(tempDir, "input.bin");
            string outputFile = Path.Combine(tempDir, "output.bin");
            await WriteLeaseToFileAsync(request.InputPayload, inputFile, context.CancellationToken).ConfigureAwait(false);

            string payloadJson = JsonSerializer.Serialize(
                new ExtensionWorkerCodecInvokeRequest(
                    request.CodecId,
                    request.NumericCodecId,
                    request.ExpectedOutputLength,
                    request.Parameters),
                ExtensionWorkerProtocol.SerializerOptions);

            OutOfProcessInvocationResponse resp = await registry.ExecuteOutOfProcessAsync(
                pluginId,
                method,
                payloadJson,
                context,
                inputPayloadFilePath: inputFile,
                outputPayloadFilePath: outputFile,
                allowInProcessManifestInIsolatedWorker: allowInProcessManifest,
                requireIntegrityCheck: ResolveSlotIntegrityRequired(pluginId)).ConfigureAwait(false);

            if (resp.Status is not (ExtensionOperationStatus.Succeeded or ExtensionOperationStatus.SucceededWithWarnings))
            {
                return MapFailureResult<ExtensionCodecResult>(resp);
            }

            if (!TryExtractEnvelopeData<ExtensionWorkerCodecResultWire>(
                    resp.PayloadJson,
                    out ExtensionWorkerCodecResultWire? data,
                    out IReadOnlyList<string> warnings)
                || data is null)
            {
                return ExtensionResult<ExtensionCodecResult>.Faulted("Worker returned empty codec payload.", resp.Diagnostics);
            }

            string codecId = data.CodecId ?? request.CodecId;
            OwnedBufferLease outputLease = await ReadBinaryOutputLeaseAsync(data.OutputBase64, resp.OutputPayloadFilePath ?? outputFile, context.CancellationToken).ConfigureAwait(false);
            return ExtensionResult<ExtensionCodecResult>.Success(new ExtensionCodecResult(codecId, outputLease, data.Metadata), resp.Diagnostics, warnings);
        }
        finally
        {
            TryDeleteDirectoryQuietly(tempDir);
        }
    }

    private async Task<ExtensionResult<ExtensionDecodedAsset>> InvokeDecoderOutOfProcessAsync(
        ExtensionRegistry registry,
        string pluginId,
        ExtensionAssetDescriptor asset,
        OwnedBufferLease encodedData,
        ExtensionOperationContext context,
        bool allowInProcessManifest)
    {
        string tempDir = CreateTempIpcDir();
        try
        {
            string inputFile = Path.Combine(tempDir, "input.bin");
            string outputFile = Path.Combine(tempDir, "output.bin");
            await WriteLeaseToFileAsync(encodedData, inputFile, context.CancellationToken).ConfigureAwait(false);

            string payloadJson = JsonSerializer.Serialize(
                new ExtensionWorkerAssetRequest(ExtensionWorkerAssetWire.FromDescriptor(asset)),
                ExtensionWorkerProtocol.SerializerOptions);
            OutOfProcessInvocationResponse resp = await registry.ExecuteOutOfProcessAsync(
                pluginId,
                "decoder.decode",
                payloadJson,
                context,
                inputPayloadFilePath: inputFile,
                outputPayloadFilePath: outputFile,
                allowInProcessManifestInIsolatedWorker: allowInProcessManifest,
                requireIntegrityCheck: ResolveSlotIntegrityRequired(pluginId)).ConfigureAwait(false);

            if (resp.Status is not (ExtensionOperationStatus.Succeeded or ExtensionOperationStatus.SucceededWithWarnings))
            {
                return MapFailureResult<ExtensionDecodedAsset>(resp);
            }

            if (!TryExtractEnvelopeData<ExtensionWorkerDecodedAssetWire>(
                    resp.PayloadJson,
                    out ExtensionWorkerDecodedAssetWire? data,
                    out IReadOnlyList<string> warnings)
                || data is null)
            {
                return ExtensionResult<ExtensionDecodedAsset>.Faulted("Worker returned empty decoder payload.", resp.Diagnostics);
            }

            string decodedFormatId = data.DecodedFormatId ?? string.Empty;
            OwnedBufferLease outputLease = await ReadBinaryOutputLeaseAsync(data.OutputBase64, resp.OutputPayloadFilePath ?? outputFile, context.CancellationToken).ConfigureAwait(false);
            return ExtensionResult<ExtensionDecodedAsset>.Success(new ExtensionDecodedAsset(decodedFormatId, outputLease, data.Attributes), resp.Diagnostics, warnings);
        }
        finally
        {
            TryDeleteDirectoryQuietly(tempDir);
        }
    }

    private async Task<ExtensionResult<ExtensionExportArtifact>> InvokeExporterOutOfProcessAsync(
        ExtensionRegistry registry,
        string pluginId,
        ExtensionExportRequest request,
        ExtensionOperationContext context,
        bool allowInProcessManifest)
    {
        string tempDir = CreateTempIpcDir();
        try
        {
            string inputFile = Path.Combine(tempDir, "input.bin");
            string outputFile = Path.Combine(tempDir, "output.bin");
            await WriteLeaseToFileAsync(request.SourcePayload, inputFile, context.CancellationToken).ConfigureAwait(false);

            string payloadJson = JsonSerializer.Serialize(
                new ExtensionWorkerExportInvokeRequest(
                    ExtensionWorkerAssetWire.FromDescriptor(request.Asset),
                    request.TargetFormatId,
                    request.SuggestedFileName),
                ExtensionWorkerProtocol.SerializerOptions);

            OutOfProcessInvocationResponse resp = await registry.ExecuteOutOfProcessAsync(
                pluginId,
                "exporter.export",
                payloadJson,
                context,
                inputPayloadFilePath: inputFile,
                outputPayloadFilePath: outputFile,
                allowInProcessManifestInIsolatedWorker: allowInProcessManifest,
                requireIntegrityCheck: ResolveSlotIntegrityRequired(pluginId)).ConfigureAwait(false);

            if (resp.Status is not (ExtensionOperationStatus.Succeeded or ExtensionOperationStatus.SucceededWithWarnings))
            {
                return MapFailureResult<ExtensionExportArtifact>(resp);
            }

            if (!TryExtractEnvelopeData<ExtensionWorkerExportResultWire>(
                    resp.PayloadJson,
                    out ExtensionWorkerExportResultWire? data,
                    out IReadOnlyList<string> warnings)
                || data is null)
            {
                return ExtensionResult<ExtensionExportArtifact>.Faulted("Worker returned empty exporter payload.", resp.Diagnostics);
            }

            string relFile = data.RelativeFileName ?? request.SuggestedFileName;
            string mime = data.MimeType ?? "application/octet-stream";
            OwnedBufferLease contentLease = await ReadBinaryOutputLeaseAsync(data.OutputBase64, resp.OutputPayloadFilePath ?? outputFile, context.CancellationToken).ConfigureAwait(false);
            return ExtensionResult<ExtensionExportArtifact>.Success(new ExtensionExportArtifact(relFile, mime, contentLease), resp.Diagnostics, warnings);
        }
        finally
        {
            TryDeleteDirectoryQuietly(tempDir);
        }
    }

    private async Task<ExtensionResult<ExtensionPreviewFrame>> InvokePreviewerOutOfProcessAsync(
        ExtensionRegistry registry,
        string pluginId,
        ExtensionAssetDescriptor asset,
        OwnedBufferLease payload,
        ExtensionOperationContext context,
        bool allowInProcessManifest)
    {
        string tempDir = CreateTempIpcDir();
        try
        {
            string inputFile = Path.Combine(tempDir, "input.bin");
            string outputFile = Path.Combine(tempDir, "output.bin");
            await WriteLeaseToFileAsync(payload, inputFile, context.CancellationToken).ConfigureAwait(false);

            string payloadJson = JsonSerializer.Serialize(
                new ExtensionWorkerAssetRequest(ExtensionWorkerAssetWire.FromDescriptor(asset)),
                ExtensionWorkerProtocol.SerializerOptions);
            OutOfProcessInvocationResponse resp = await registry.ExecuteOutOfProcessAsync(
                pluginId,
                "previewer.render",
                payloadJson,
                context,
                inputPayloadFilePath: inputFile,
                outputPayloadFilePath: outputFile,
                allowInProcessManifestInIsolatedWorker: allowInProcessManifest,
                requireIntegrityCheck: ResolveSlotIntegrityRequired(pluginId)).ConfigureAwait(false);

            if (resp.Status is not (ExtensionOperationStatus.Succeeded or ExtensionOperationStatus.SucceededWithWarnings))
            {
                return MapFailureResult<ExtensionPreviewFrame>(resp);
            }

            if (!TryExtractEnvelopeData<ExtensionWorkerPreviewResultWire>(
                    resp.PayloadJson,
                    out ExtensionWorkerPreviewResultWire? data,
                    out IReadOnlyList<string> warnings)
                || data is null)
            {
                return ExtensionResult<ExtensionPreviewFrame>.Faulted("Worker returned empty preview payload.", resp.Diagnostics);
            }

            string mediaType = data.MediaType ?? "application/octet-stream";
            OwnedBufferLease frameLease = await ReadBinaryOutputLeaseAsync(data.OutputBase64, resp.OutputPayloadFilePath ?? outputFile, context.CancellationToken).ConfigureAwait(false);
            return ExtensionResult<ExtensionPreviewFrame>.Success(new ExtensionPreviewFrame(mediaType, data.Width, data.Height, frameLease), resp.Diagnostics, warnings);
        }
        finally
        {
            TryDeleteDirectoryQuietly(tempDir);
        }
    }

    private async Task<ExtensionResult<ExtensionMaterialDescription>> InvokeMaterialInterpreterOutOfProcessAsync(
        ExtensionRegistry registry,
        string pluginId,
        ExtensionMaterialInput material,
        ExtensionOperationContext context,
        bool allowInProcessManifest)
    {
        string payloadJson = JsonSerializer.Serialize(
            new ExtensionWorkerMaterialInvokeRequest(
                material.MaterialName,
                material.ShaderName,
                material.FloatProperties,
                material.TextureSlots),
            ExtensionWorkerProtocol.SerializerOptions);

        OutOfProcessInvocationResponse resp = await registry.ExecuteOutOfProcessAsync(
            pluginId,
            "material.interpret",
            payloadJson,
            context,
            inputPayloadFilePath: null,
            outputPayloadFilePath: null,
            allowInProcessManifestInIsolatedWorker: allowInProcessManifest,
            requireIntegrityCheck: ResolveSlotIntegrityRequired(pluginId)).ConfigureAwait(false);

        if (resp.Status is not (ExtensionOperationStatus.Succeeded or ExtensionOperationStatus.SucceededWithWarnings))
        {
            return MapFailureResult<ExtensionMaterialDescription>(resp);
        }

        if (!TryExtractEnvelopeData<ExtensionWorkerMaterialResultWire>(
                resp.PayloadJson,
                out ExtensionWorkerMaterialResultWire? data,
                out IReadOnlyList<string> warnings)
            || data is null)
        {
            return ExtensionResult<ExtensionMaterialDescription>.Faulted("Worker returned empty material payload.", resp.Diagnostics);
        }

        string shadingModel = data.ShadingModel ?? string.Empty;
        IReadOnlyDictionary<string, float> scalars = data.ResolvedScalars ?? new Dictionary<string, float>(StringComparer.Ordinal);
        IReadOnlyDictionary<string, string> bindings = data.ResolvedTextureBindings ?? new Dictionary<string, string>(StringComparer.Ordinal);
        return ExtensionResult<ExtensionMaterialDescription>.Success(
            new ExtensionMaterialDescription(shadingModel, scalars, bindings),
            resp.Diagnostics,
            warnings);
    }

    private async Task<ExtensionResult<ExtensionVariantAdaptation>> InvokeVariantAdapterOutOfProcessAsync(
        ExtensionRegistry registry,
        string pluginId,
        ExtensionAssetDescriptor asset,
        OwnedBufferLease rawPayload,
        ExtensionOperationContext context,
        bool allowInProcessManifest)
    {
        string tempDir = CreateTempIpcDir();
        try
        {
            string inputFile = Path.Combine(tempDir, "input.bin");
            string outputFile = Path.Combine(tempDir, "output.bin");
            await WriteLeaseToFileAsync(rawPayload, inputFile, context.CancellationToken).ConfigureAwait(false);

            string payloadJson = JsonSerializer.Serialize(
                new ExtensionWorkerAssetRequest(ExtensionWorkerAssetWire.FromDescriptor(asset)),
                ExtensionWorkerProtocol.SerializerOptions);
            OutOfProcessInvocationResponse resp = await registry.ExecuteOutOfProcessAsync(
                pluginId,
                "variant.adapt",
                payloadJson,
                context,
                inputPayloadFilePath: inputFile,
                outputPayloadFilePath: outputFile,
                allowInProcessManifestInIsolatedWorker: allowInProcessManifest,
                requireIntegrityCheck: ResolveSlotIntegrityRequired(pluginId)).ConfigureAwait(false);

            if (resp.Status is not (ExtensionOperationStatus.Succeeded or ExtensionOperationStatus.SucceededWithWarnings))
            {
                return MapFailureResult<ExtensionVariantAdaptation>(resp);
            }

            if (!TryExtractEnvelopeData<ExtensionWorkerVariantResultWire>(
                    resp.PayloadJson,
                    out ExtensionWorkerVariantResultWire? data,
                    out IReadOnlyList<string> warnings)
                || data is null)
            {
                return ExtensionResult<ExtensionVariantAdaptation>.Faulted("Worker returned empty variant payload.", resp.Diagnostics);
            }

            string normFmt = data.NormalizedFormatId ?? asset.FormatId;
            OwnedBufferLease outputLease = await ReadBinaryOutputLeaseAsync(data.OutputBase64, resp.OutputPayloadFilePath ?? outputFile, context.CancellationToken).ConfigureAwait(false);
            return ExtensionResult<ExtensionVariantAdaptation>.Success(new ExtensionVariantAdaptation(normFmt, outputLease), resp.Diagnostics, warnings);
        }
        finally
        {
            TryDeleteDirectoryQuietly(tempDir);
        }
    }

    private async Task<ExtensionResult<ExtensionEditResult>> InvokeEditorOutOfProcessAsync(
        ExtensionRegistry registry,
        string pluginId,
        ExtensionEditRequest request,
        ExtensionOperationContext context,
        bool allowInProcessManifest)
    {
        string tempDir = CreateTempIpcDir();
        try
        {
            string inputFile = Path.Combine(tempDir, "input.bin");
            string outputFile = Path.Combine(tempDir, "output.bin");
            await WriteLeaseToFileAsync(request.SourcePayload, inputFile, context.CancellationToken).ConfigureAwait(false);

            string payloadJson = JsonSerializer.Serialize(
                new ExtensionWorkerEditInvokeRequest(
                    ExtensionWorkerAssetWire.FromDescriptor(request.Asset),
                    request.OperationKind,
                    request.Arguments),
                ExtensionWorkerProtocol.SerializerOptions);

            OutOfProcessInvocationResponse resp = await registry.ExecuteOutOfProcessAsync(
                pluginId,
                "editor.edit",
                payloadJson,
                context,
                inputPayloadFilePath: inputFile,
                outputPayloadFilePath: outputFile,
                allowInProcessManifestInIsolatedWorker: allowInProcessManifest,
                requireIntegrityCheck: ResolveSlotIntegrityRequired(pluginId)).ConfigureAwait(false);

            if (resp.Status is not (ExtensionOperationStatus.Succeeded or ExtensionOperationStatus.SucceededWithWarnings))
            {
                return MapFailureResult<ExtensionEditResult>(resp);
            }

            if (!TryExtractEnvelopeData<ExtensionWorkerEditResultWire>(
                    resp.PayloadJson,
                    out ExtensionWorkerEditResultWire? data,
                    out IReadOnlyList<string> warnings)
                || data is null)
            {
                return ExtensionResult<ExtensionEditResult>.Faulted("Worker returned empty edit payload.", resp.Diagnostics);
            }

            string summary = data.Summary ?? string.Empty;
            OwnedBufferLease outputLease = await ReadBinaryOutputLeaseAsync(data.OutputBase64, resp.OutputPayloadFilePath ?? outputFile, context.CancellationToken).ConfigureAwait(false);
            return ExtensionResult<ExtensionEditResult>.Success(new ExtensionEditResult(outputLease, summary), resp.Diagnostics, warnings);
        }
        finally
        {
            TryDeleteDirectoryQuietly(tempDir);
        }
    }

    private async Task<ExtensionResult<ExtensionAnalysisReport>> InvokeAnalyzerOutOfProcessAsync(
        ExtensionRegistry registry,
        string pluginId,
        ExtensionAssetDescriptor asset,
        OwnedBufferLease payload,
        ExtensionOperationContext context,
        bool allowInProcessManifest)
    {
        string tempDir = CreateTempIpcDir();
        try
        {
            string inputFile = Path.Combine(tempDir, "input.bin");
            await WriteLeaseToFileAsync(payload, inputFile, context.CancellationToken).ConfigureAwait(false);

            string payloadJson = JsonSerializer.Serialize(
                new ExtensionWorkerAssetRequest(ExtensionWorkerAssetWire.FromDescriptor(asset)),
                ExtensionWorkerProtocol.SerializerOptions);
            OutOfProcessInvocationResponse resp = await registry.ExecuteOutOfProcessAsync(
                pluginId,
                "analyzer.analyze",
                payloadJson,
                context,
                inputPayloadFilePath: inputFile,
                outputPayloadFilePath: null,
                allowInProcessManifestInIsolatedWorker: allowInProcessManifest,
                requireIntegrityCheck: ResolveSlotIntegrityRequired(pluginId)).ConfigureAwait(false);

            if (resp.Status is not (ExtensionOperationStatus.Succeeded or ExtensionOperationStatus.SucceededWithWarnings))
            {
                return MapFailureResult<ExtensionAnalysisReport>(resp);
            }

            if (!TryExtractEnvelopeData<ExtensionWorkerAnalysisReportWire>(
                    resp.PayloadJson,
                    out ExtensionWorkerAnalysisReportWire? data,
                    out IReadOnlyList<string> warnings)
                || data is null)
            {
                return ExtensionResult<ExtensionAnalysisReport>.Faulted("Worker returned empty analysis payload.", resp.Diagnostics);
            }

            string assetId = data.AssetId ?? asset.AssetId;
            string summary = data.Summary ?? string.Empty;
            var findings = new List<ExtensionAnalysisFinding>(data.Findings?.Count ?? 0);
            if (data.Findings is not null)
            {
                for (int i = 0; i < data.Findings.Count; i++)
                {
                    ExtensionWorkerAnalysisFindingWire item = data.Findings[i];
                    findings.Add(new ExtensionAnalysisFinding(item.RuleId ?? string.Empty, item.Severity, item.Message ?? string.Empty, item.Properties));
                }
            }

            return ExtensionResult<ExtensionAnalysisReport>.Success(
                new ExtensionAnalysisReport(assetId, summary, findings),
                resp.Diagnostics,
                warnings);
        }
        finally
        {
            TryDeleteDirectoryQuietly(tempDir);
        }
    }

    private static ExtensionResult<T> MapFailureResult<T>(OutOfProcessInvocationResponse resp)
    {
        return resp.Status switch
        {
            ExtensionOperationStatus.Faulted => ExtensionResult<T>.Faulted(resp.ErrorMessage ?? "Out-of-process worker faulted.", resp.Diagnostics),
            ExtensionOperationStatus.TimedOut => ExtensionResult<T>.TimedOut(resp.ErrorMessage ?? "Out-of-process worker timed out.", resp.Diagnostics),
            ExtensionOperationStatus.Cancelled => ExtensionResult<T>.Cancelled(resp.Diagnostics),
            ExtensionOperationStatus.Unsupported => ExtensionResult<T>.Unsupported(resp.ErrorMessage ?? "Unsupported operation.", resp.Diagnostics),
            _ => ExtensionResult<T>.Failure(resp.ErrorMessage ?? "Out-of-process operation failed.", resp.Diagnostics)
        };
    }

    private static bool TryExtractEnvelopeData<TData>(
        string? payloadJson,
        out TData? data,
        out IReadOnlyList<string> warnings)
        where TData : class
    {
        data = null;
        warnings = Array.Empty<string>();
        if (string.IsNullOrWhiteSpace(payloadJson))
        {
            return false;
        }

        ExtensionWorkerResultEnvelope<TData>? envelope = JsonSerializer.Deserialize<ExtensionWorkerResultEnvelope<TData>>(
            payloadJson,
            ExtensionWorkerProtocol.SerializerOptions);
        if (envelope is null)
        {
            return false;
        }

        warnings = envelope.Warnings ?? Array.Empty<string>();
        data = envelope.Data;
        return data is not null;
    }

    private static async Task WriteLeaseToFileAsync(OwnedBufferLease lease, string filePath, CancellationToken cancellationToken)
    {
        await using var fs = new FileStream(filePath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, useAsync: true);
        if (lease.Length > 0)
        {
            await fs.WriteAsync(lease.Memory, cancellationToken).ConfigureAwait(false);
        }

        await fs.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async ValueTask<OwnedBufferLease> ReadBinaryOutputLeaseAsync(
        string? outputBase64,
        string? outputPayloadFile,
        CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(outputPayloadFile) && File.Exists(outputPayloadFile))
        {
            await using var fs = new FileStream(outputPayloadFile, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, useAsync: true);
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

        if (!string.IsNullOrEmpty(outputBase64))
        {
            byte[] bytes = Convert.FromBase64String(outputBase64);
            return OwnedBufferLease.Wrap(bytes);
        }

        return OwnedBufferLease.Empty();
    }

    private static string CreateTempIpcDir()
    {
        string dir = Path.Combine(Path.GetTempPath(), "assetstudio-ext-ipc", $"io-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        return dir;
    }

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
        }
    }

    private static void TryDeleteDirectoryQuietly(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch
        {
        }
    }

    private ExtensionRegistry CaptureRegistry()
    {
        lock (_sync)
        {
            EnsureInitializedLocked();
            return _registry!;
        }
    }

    private ExtensionRegistry CreateRegistry()
        => new(_hostApiVersion, _outOfProcessRunner);

    private List<string> CollectDiscoveryRootsLocked()
    {
        var roots = new List<string>();
        var seen = new HashSet<string>(SafePathValidator.PathComparer);

        if (_includeDefaultDirectories)
        {
            AddDistinctRoot(roots, seen, GetAppPluginsDirectory());
            AddDistinctRoot(roots, seen, GetUserPluginsDirectory());
        }

        if (_configuration != null)
        {
            for (int i = 0; i < _configuration.AdditionalPluginDirectories.Count; i++)
            {
                AddDistinctRoot(roots, seen, _configuration.AdditionalPluginDirectories[i]);
            }
        }

        for (int i = 0; i < _transientPluginDirectories.Count; i++)
        {
            AddDistinctRoot(roots, seen, _transientPluginDirectories[i]);
        }

        return roots;
    }

    private static void AddDistinctRoot(List<string> roots, HashSet<string> seen, string? candidate)
    {
        if (string.IsNullOrWhiteSpace(candidate))
        {
            return;
        }

        try
        {
            string full = Path.GetFullPath(candidate.Trim());
            if (seen.Add(full))
            {
                roots.Add(full);
            }
        }
        catch
        {
            // Ignore malformed directory paths.
        }
    }

    private IReadOnlyList<PluginRuntimeEntry> GetEntriesSnapshotLocked()
    {
        var entries = new List<PluginRuntimeEntry>(_slots.Count);
        foreach (PluginSlot slot in _slots.Values)
        {
            entries.Add(slot.ToSnapshot());
        }

        entries.Sort(static (a, b) => string.Compare(a.PluginId, b.PluginId, StringComparison.OrdinalIgnoreCase));
        return entries;
    }

    private string EnsureUniqueSlotIdLocked(string baseId)
    {
        if (!_slots.ContainsKey(baseId))
        {
            return baseId;
        }

        for (int i = 2; i < int.MaxValue; i++)
        {
            string candidate = $"{baseId}.{i}";
            if (!_slots.ContainsKey(candidate))
            {
                return candidate;
            }
        }

        return $"{baseId}.{Guid.NewGuid():N}";
    }

    private void AddDiagnostics(IReadOnlyList<ExtensionDiagnostic> items)
    {
        for (int i = 0; i < items.Count; i++)
        {
            Diagnostics.Add(items[i]);
        }
    }

    private void SaveConfigurationLocked()
    {
        try
        {
            string? parentDir = Path.GetDirectoryName(_configurationPath);
            if (!string.IsNullOrEmpty(parentDir))
            {
                Directory.CreateDirectory(parentDir);
            }

            string json = JsonSerializer.Serialize(_configuration, ConfigJsonOptions);
            string tempPath = $"{_configurationPath}.{Guid.NewGuid():N}.tmp";
            File.WriteAllText(tempPath, json, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            File.Move(tempPath, _configurationPath, overwrite: true);
        }
        catch (Exception ex)
        {
            Diagnostics.Warn(
                "EXT_CONFIG_SAVE_FAILED",
                $"Failed to persist plugin configuration to '{_configurationPath}': {ex.Message}");
        }
    }

    private static PluginHostConfiguration LoadConfigurationFromDisk(
        string configurationPath,
        ExtensionDiagnosticSink diagnostics)
    {
        if (string.IsNullOrWhiteSpace(configurationPath) || !File.Exists(configurationPath))
        {
            return new PluginHostConfiguration();
        }

        string json;
        try
        {
            json = File.ReadAllText(configurationPath, Encoding.UTF8);
        }
        catch (Exception ex)
        {
            diagnostics.Warn(
                "EXT_CONFIG_LOAD_FAILED",
                $"Failed to read plugin configuration '{configurationPath}'; using defaults: {ex.Message}");
            return new PluginHostConfiguration();
        }

        if (string.IsNullOrWhiteSpace(json))
        {
            return new PluginHostConfiguration();
        }

        try
        {
            PluginHostConfiguration? loaded = JsonSerializer.Deserialize<PluginHostConfiguration>(json, ConfigJsonOptions);
            if (loaded is null)
            {
                string? backupPath = PreserveConfigurationBackup(configurationPath, diagnostics);
                string backupNote = backupPath is not null ? $" Backup preserved at '{backupPath}'." : string.Empty;
                diagnostics.Warn(
                    "EXT_CONFIG_LOAD_FAILED",
                    $"Plugin configuration '{configurationPath}' deserialized to null; using defaults.{backupNote}");
                return new PluginHostConfiguration();
            }

            if (loaded.SchemaVersion > PluginHostConfiguration.CurrentSchemaVersion)
            {
                string? backupPath = PreserveConfigurationBackup(configurationPath, diagnostics);
                string backupNote = backupPath is not null ? $" Backup preserved at '{backupPath}'." : string.Empty;
                diagnostics.Warn(
                    "EXT_CONFIG_FUTURE_VERSION",
                    $"Plugin configuration '{configurationPath}' uses schema version {loaded.SchemaVersion}, newer than supported version {PluginHostConfiguration.CurrentSchemaVersion}; using defaults.{backupNote}");
                return new PluginHostConfiguration();
            }

            int normalizedSchemaVersion = loaded.SchemaVersion <= 0
                ? PluginHostConfiguration.CurrentSchemaVersion
                : loaded.SchemaVersion;

            return new PluginHostConfiguration
            {
                SchemaVersion = normalizedSchemaVersion,
                AdditionalPluginDirectories = loaded.AdditionalPluginDirectories is null
                    ? new List<string>()
                    : loaded.AdditionalPluginDirectories.Where(static d => !string.IsNullOrWhiteSpace(d)).ToList(),
                DisabledPluginIds = loaded.DisabledPluginIds is null
                    ? new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                    : new HashSet<string>(loaded.DisabledPluginIds.Where(static id => !string.IsNullOrWhiteSpace(id)), StringComparer.OrdinalIgnoreCase),
                TrustedInProcessConsents = loaded.TrustedInProcessConsents is null
                    ? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                    : new Dictionary<string, string>(loaded.TrustedInProcessConsents, StringComparer.OrdinalIgnoreCase),
                CapabilityPins = loaded.CapabilityPins is null
                    ? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                    : new Dictionary<string, string>(loaded.CapabilityPins, StringComparer.OrdinalIgnoreCase)
            };
        }
        catch (Exception ex)
        {
            string? backupPath = PreserveConfigurationBackup(configurationPath, diagnostics);
            string backupNote = backupPath is not null ? $" Backup preserved at '{backupPath}'." : string.Empty;
            diagnostics.Warn(
                "EXT_CONFIG_LOAD_FAILED",
                $"Failed to load plugin configuration '{configurationPath}'; using defaults.{backupNote} Error: {ex.Message}");
            return new PluginHostConfiguration();
        }
    }

    private static string? PreserveConfigurationBackup(string configurationPath, ExtensionDiagnosticSink diagnostics)
    {
        try
        {
            string backupPath = $"{configurationPath}.bak";
            if (File.Exists(backupPath))
            {
                backupPath = $"{configurationPath}.{DateTime.UtcNow:yyyyMMddHHmmssfff}.bak";
            }

            File.Copy(configurationPath, backupPath, overwrite: false);
            return backupPath;
        }
        catch (Exception ex)
        {
            diagnostics.Warn(
                "EXT_CONFIG_BACKUP_FAILED",
                $"Failed to create backup for plugin configuration '{configurationPath}': {ex.Message}");
            return null;
        }
    }

    private static void ApplyPinsLocked(ExtensionRegistry registry, PluginHostConfiguration config)
    {
        foreach (KeyValuePair<string, string> kvp in config.CapabilityPins)
        {
            if (TryParsePinKey(kvp.Key, out ExtensionCapabilityKind kind, out string formatId)
                && !string.IsNullOrWhiteSpace(kvp.Value))
            {
                registry.PinExtension(kind, formatId, kvp.Value);
            }
        }
    }

    private static string FormatPinKey(ExtensionCapabilityKind kind, string formatId)
        => $"{kind}:{formatId.Trim().ToLowerInvariant()}";

    private static bool TryParsePinKey(string key, out ExtensionCapabilityKind kind, out string formatId)
    {
        kind = default;
        formatId = string.Empty;
        if (string.IsNullOrWhiteSpace(key))
        {
            return false;
        }

        int sep = key.IndexOf(':');
        if (sep <= 0 || sep >= key.Length - 1)
        {
            return false;
        }

        string kindPart = key.Substring(0, sep).Trim();
        string fmtPart = key.Substring(sep + 1).Trim();
        if (!Enum.TryParse<ExtensionCapabilityKind>(kindPart, ignoreCase: true, out kind)
            || string.IsNullOrWhiteSpace(fmtPart))
        {
            return false;
        }

        formatId = fmtPart;
        return true;
    }

    private static bool TryReadManifestFromPackageDirectory(
        string packageDir,
        out ExtensionManifest? manifest,
        out ExtensionDiagnostic? fault)
    {
        manifest = null;
        fault = null;

        if (!SafePathValidator.TryResolveSafeOutputPath(
                packageDir,
                ExtensionRegistry.ManifestFileName,
                out string manifestPath,
                out string? pathError))
        {
            fault = new ExtensionDiagnostic(
                "EXT_MANIFEST_PATH_UNSAFE",
                ExtensionDiagnosticSeverity.Error,
                $"Unsafe manifest path in '{packageDir}': {pathError}");
            return false;
        }

        if (!File.Exists(manifestPath))
        {
            fault = new ExtensionDiagnostic(
                "EXT_MANIFEST_MISSING",
                ExtensionDiagnosticSeverity.Error,
                $"Manifest file '{ExtensionRegistry.ManifestFileName}' was not found in '{packageDir}'.");
            return false;
        }

        try
        {
            string json = File.ReadAllText(manifestPath, Encoding.UTF8);
            manifest = ExtensionManifest.FromJson(json);
            return true;
        }
        catch (Exception ex)
        {
            fault = new ExtensionDiagnostic(
                "EXT_MANIFEST_PARSE",
                ExtensionDiagnosticSeverity.Error,
                $"Failed to parse manifest '{manifestPath}': {ex.Message}");
            return false;
        }
    }

    private static IReadOnlyList<ExtensionCapabilityDescriptor> ExtractCapabilities(ExtensionManifest manifest)
    {
        if (manifest.Capabilities is null || manifest.Capabilities.Count == 0)
        {
            return Array.Empty<ExtensionCapabilityDescriptor>();
        }

        var list = new List<ExtensionCapabilityDescriptor>(manifest.Capabilities.Count);
        for (int i = 0; i < manifest.Capabilities.Count; i++)
        {
            if (manifest.Capabilities[i].TryToDescriptor(out ExtensionCapabilityDescriptor? desc, out _)
                && desc is not null)
            {
                list.Add(desc);
            }
        }

        return list;
    }

    private static string? TryResolveExistingEntryAssembly(string packageDir, string? entryAssembly)
    {
        if (string.IsNullOrWhiteSpace(packageDir) || string.IsNullOrWhiteSpace(entryAssembly))
        {
            return null;
        }

        if (!SafePathValidator.TryResolveSafeOutputPath(packageDir, entryAssembly, out string resolved, out _))
        {
            return null;
        }

        return File.Exists(resolved) ? resolved : null;
    }

    private static string? TryComputeFileSha256(string filePath)
    {
        try
        {
            return ExtensionPackageVerifier.ComputeFileSha256Hex(filePath);
        }
        catch
        {
            return null;
        }
    }

    private static string SanitizePluginIdSegment(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return "unknown";
        }

        var sb = new StringBuilder(raw.Length);
        foreach (char ch in raw.Trim().ToLowerInvariant())
        {
            if ((ch >= 'a' && ch <= 'z') || (ch >= '0' && ch <= '9') || ch is '-' or '_')
            {
                sb.Append(ch);
            }
            else
            {
                sb.Append('_');
            }
        }

        return sb.Length == 0 ? "unknown" : sb.ToString();
    }

    private void ThrowIfDisposed()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
    }
}

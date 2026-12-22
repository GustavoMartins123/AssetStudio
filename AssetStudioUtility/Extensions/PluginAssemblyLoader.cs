#nullable enable
using System;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using AssetStudio.Adapters;
using AssetStudio.ExternalMiddleware;

namespace AssetStudio.Extensions;

/// <summary>
/// Runtime lifecycle state of a discovered plugin or legacy decryption plugin.
/// </summary>
public enum PluginRuntimeStatus
{
    Loaded = 0,
    Disabled = 1,
    AwaitingConsent = 2,
    VerificationFailed = 3,
    Faulted = 4,
    OutOfProcessReady = 5,
    LegacyDecryptionLoaded = 6
}

/// <summary>
/// Discovery origin of a runtime plugin entry.
/// </summary>
public enum PluginOrigin
{
    ExtensionPackage = 0,
    LegacyDecryptionPlugin = 1
}

/// <summary>
/// Optional interface an <see cref="IAssetStudioExtension"/> may implement to contribute
/// stream transform (decryption) providers, game variant adapters, or external middleware modules
/// into the host registries when enabled.
/// </summary>
public interface IExtensionPluginContributions
{
    IReadOnlyList<IStreamTransformProvider> StreamTransformProviders => Array.Empty<IStreamTransformProvider>();
    IReadOnlyList<IGameVariantAdapter> VariantAdapters => Array.Empty<IGameVariantAdapter>();
    IReadOnlyList<IExternalMiddlewareModule> MiddlewareModules => Array.Empty<IExternalMiddlewareModule>();
}

/// <summary>
/// Collectible <see cref="AssemblyLoadContext"/> backed by <see cref="AssemblyDependencyResolver"/>
/// for loading local plugin assemblies and their private dependencies while sharing host contract
/// assemblies from <see cref="AssemblyLoadContext.Default"/>.
/// </summary>
/// <remarks>
/// SECURITY BOUNDARY: <see cref="AssemblyLoadContext"/> is a dependency resolution and assembly
/// unloading boundary ONLY and is NEVER a security sandbox. Code loaded into this context executes
/// in the host address space with full host privileges and structured exception isolation only,
/// per the <see cref="ExtensionRegistry"/> security contract. Untrusted extensions must use
/// <see cref="ExtensionIsolationMode.IsolatedOutOfProcess"/>.
/// </remarks>
public sealed class PluginAssemblyLoadContext : AssemblyLoadContext
{
    private static readonly FrozenSet<string> SharedHostAssemblyNameSet = new[]
    {
        "AssetStudio.Sdk",
        "AssetStudio",
        "AssetStudioUtility",
        "AssetStudio.Models"
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Host contract assembly simple names always resolved from <see cref="AssemblyLoadContext.Default"/>
    /// so plugin types keep runtime identity with host interfaces across collectible load contexts.
    /// </summary>
    public static IReadOnlySet<string> SharedHostAssemblyNames => SharedHostAssemblyNameSet;

    private readonly AssemblyDependencyResolver _resolver;

    public PluginAssemblyLoadContext(string pluginEntryAssemblyPath, string? contextName = null)
        : base(name: contextName ?? Path.GetFileNameWithoutExtension(pluginEntryAssemblyPath), isCollectible: true)
    {
        if (string.IsNullOrWhiteSpace(pluginEntryAssemblyPath))
        {
            throw new ArgumentException("Plugin entry assembly path is required.", nameof(pluginEntryAssemblyPath));
        }

        PluginEntryAssemblyPath = Path.GetFullPath(pluginEntryAssemblyPath);
        _resolver = new AssemblyDependencyResolver(PluginEntryAssemblyPath);
    }

    public string PluginEntryAssemblyPath { get; }

    public static bool IsSharedHostAssemblyName(string? assemblySimpleName)
    {
        return !string.IsNullOrWhiteSpace(assemblySimpleName)
            && SharedHostAssemblyNameSet.Contains(assemblySimpleName);
    }

    public static bool TryGetSharedHostAssembly(string? assemblySimpleName, out Assembly? assembly)
    {
        assembly = null;
        if (!IsSharedHostAssemblyName(assemblySimpleName))
        {
            return false;
        }

        foreach (Assembly loaded in Default.Assemblies)
        {
            if (string.Equals(loaded.GetName().Name, assemblySimpleName, StringComparison.OrdinalIgnoreCase))
            {
                assembly = loaded;
                return true;
            }
        }

        try
        {
            assembly = Default.LoadFromAssemblyName(new AssemblyName(assemblySimpleName!));
            return assembly is not null;
        }
        catch
        {
            assembly = null;
            return false;
        }
    }

    protected override Assembly? Load(AssemblyName assemblyName)
    {
        if (assemblyName is null)
        {
            return null;
        }

        // Always share host contract assemblies from the default load context so plugin types
        // implementing IAssetStudioExtension, IStreamTransformProvider, IGameVariantAdapter,
        // and IExternalMiddlewareModule remain assignable to host interfaces.
        if (TryGetSharedHostAssembly(assemblyName.Name, out Assembly? hostAssembly))
        {
            return hostAssembly;
        }

        string? resolvedPath = _resolver.ResolveAssemblyToPath(assemblyName);
        if (!string.IsNullOrWhiteSpace(resolvedPath) && File.Exists(resolvedPath))
        {
            byte[] bytes = File.ReadAllBytes(resolvedPath);
            using var stream = new ReadOnlyMemoryStream(bytes);
            return LoadFromStream(stream);
        }

        // Returning null delegates framework and shared runtime dependencies to AssemblyLoadContext.Default.
        return null;
    }

    protected override IntPtr LoadUnmanagedDll(string unmanagedDllName)
    {
        if (string.IsNullOrWhiteSpace(unmanagedDllName))
        {
            return IntPtr.Zero;
        }

        string? resolvedPath = _resolver.ResolveUnmanagedDllToPath(unmanagedDllName);
        return !string.IsNullOrWhiteSpace(resolvedPath)
            ? LoadUnmanagedDllFromPath(resolvedPath)
            : IntPtr.Zero;
    }
}

/// <summary>
/// Owns a loaded in-process plugin instance, its discovered host contributions, and its
/// collectible <see cref="PluginAssemblyLoadContext"/> so unloading cleanly disposes and releases references.
/// </summary>
public sealed class LoadedPluginHandle : IDisposable
{
    private readonly object _sync = new();
    private PluginAssemblyLoadContext? _loadContext;
    private IAssetStudioExtension? _extension;
    private IReadOnlyList<IStreamTransformProvider> _streamTransformProviders;
    private IReadOnlyList<IGameVariantAdapter> _variantAdapters;
    private IReadOnlyList<IExternalMiddlewareModule> _middlewareModules;
    private int _unloaded;

    internal LoadedPluginHandle(
        ExtensionManifest manifest,
        string packageRootDirectory,
        string resolvedEntryAssemblyPath,
        string effectiveSha256,
        PluginAssemblyLoadContext? loadContext,
        bool usesSharedHostAssembly,
        IAssetStudioExtension extension,
        IReadOnlyList<IStreamTransformProvider> streamTransformProviders,
        IReadOnlyList<IGameVariantAdapter> variantAdapters,
        IReadOnlyList<IExternalMiddlewareModule> middlewareModules)
    {
        Manifest = manifest ?? throw new ArgumentNullException(nameof(manifest));
        PackageRootDirectory = packageRootDirectory ?? throw new ArgumentNullException(nameof(packageRootDirectory));
        ResolvedEntryAssemblyPath = resolvedEntryAssemblyPath ?? throw new ArgumentNullException(nameof(resolvedEntryAssemblyPath));
        EffectiveSha256 = effectiveSha256 ?? string.Empty;
        _loadContext = loadContext;
        UsesSharedHostAssembly = usesSharedHostAssembly;
        LoadContextWeakReference = loadContext is not null ? new WeakReference(loadContext, trackResurrection: true) : null;
        _extension = extension ?? throw new ArgumentNullException(nameof(extension));
        _streamTransformProviders = streamTransformProviders ?? Array.Empty<IStreamTransformProvider>();
        _variantAdapters = variantAdapters ?? Array.Empty<IGameVariantAdapter>();
        _middlewareModules = middlewareModules ?? Array.Empty<IExternalMiddlewareModule>();
    }

    public string ExtensionId => Manifest.Id;
    public ExtensionManifest Manifest { get; }
    public string PackageRootDirectory { get; }
    public string ResolvedEntryAssemblyPath { get; }
    public string EffectiveSha256 { get; }
    public bool UsesSharedHostAssembly { get; }
    public WeakReference? LoadContextWeakReference { get; }
    public bool IsUnloaded => Volatile.Read(ref _unloaded) != 0;

    public IAssetStudioExtension? Extension
    {
        get
        {
            lock (_sync)
            {
                return _extension;
            }
        }
    }

    public IReadOnlyList<IStreamTransformProvider> StreamTransformProviders
    {
        get
        {
            lock (_sync)
            {
                return _streamTransformProviders;
            }
        }
    }

    public IReadOnlyList<IGameVariantAdapter> VariantAdapters
    {
        get
        {
            lock (_sync)
            {
                return _variantAdapters;
            }
        }
    }

    public IReadOnlyList<IExternalMiddlewareModule> MiddlewareModules
    {
        get
        {
            lock (_sync)
            {
                return _middlewareModules;
            }
        }
    }

    /// <summary>
    /// Disposes the loaded extension instance and any disposable contributions, releases strong
    /// references, and unloads the collectible <see cref="PluginAssemblyLoadContext"/>.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    public void Unload()
    {
        if (Interlocked.Exchange(ref _unloaded, 1) != 0)
        {
            return;
        }

        IAssetStudioExtension? ext;
        IReadOnlyList<IStreamTransformProvider> providers;
        IReadOnlyList<IGameVariantAdapter> adapters;
        IReadOnlyList<IExternalMiddlewareModule> middlewares;
        PluginAssemblyLoadContext? loadContext;

        lock (_sync)
        {
            ext = _extension;
            providers = _streamTransformProviders;
            adapters = _variantAdapters;
            middlewares = _middlewareModules;
            loadContext = _loadContext;

            _extension = null;
            _streamTransformProviders = Array.Empty<IStreamTransformProvider>();
            _variantAdapters = Array.Empty<IGameVariantAdapter>();
            _middlewareModules = Array.Empty<IExternalMiddlewareModule>();
            _loadContext = null;
        }

        var disposed = new HashSet<object>(ReferenceEqualityComparer.Instance);
        TryDisposeQuietly(ext, disposed);

        for (int i = 0; i < providers.Count; i++)
        {
            TryDisposeQuietly(providers[i], disposed);
        }

        for (int i = 0; i < adapters.Count; i++)
        {
            TryDisposeQuietly(adapters[i], disposed);
        }

        for (int i = 0; i < middlewares.Count; i++)
        {
            TryDisposeQuietly(middlewares[i], disposed);
        }

        if (loadContext is not null)
        {
            try
            {
                loadContext.Unload();
            }
            catch
            {
                // Never allow collectible ALC unload issues to disrupt host teardown.
            }
        }
    }

    public void Dispose() => Unload();

    private static void TryDisposeQuietly(object? instance, HashSet<object> disposed)
    {
        if (instance is IDisposable disposable && disposed.Add(instance))
        {
            try
            {
                disposable.Dispose();
            }
            catch
            {
                // Fault-isolated disposal.
            }
        }
    }
}

/// <summary>
/// Outcome returned by <see cref="PluginAssemblyLoader.TryLoadExtensionPackage"/>.
/// </summary>
public sealed class PluginLoadResult
{
    public PluginLoadResult(
        PluginRuntimeStatus status,
        ExtensionManifest manifest,
        ExtensionPackageVerificationResult verification,
        string? effectiveSha256 = null,
        string? resolvedEntryAssemblyPath = null,
        LoadedPluginHandle? handle = null,
        ExtensionDiagnostic? lastFault = null,
        IReadOnlyList<ExtensionDiagnostic>? diagnostics = null)
    {
        Status = status;
        Manifest = manifest ?? throw new ArgumentNullException(nameof(manifest));
        Verification = verification ?? throw new ArgumentNullException(nameof(verification));
        EffectiveSha256 = effectiveSha256;
        ResolvedEntryAssemblyPath = resolvedEntryAssemblyPath;
        Handle = handle;
        LastFault = lastFault;
        Diagnostics = diagnostics ?? verification.Diagnostics;
    }

    public PluginRuntimeStatus Status { get; }
    public bool IsLoaded => Status == PluginRuntimeStatus.Loaded && Handle is not null;
    public ExtensionManifest Manifest { get; }
    public ExtensionPackageVerificationResult Verification { get; }
    public ExtensionPermissionRiskReport RiskReport => Verification.RiskReport;
    public string? EffectiveSha256 { get; }
    public string? ResolvedEntryAssemblyPath { get; }
    public LoadedPluginHandle? Handle { get; }
    public ExtensionDiagnostic? LastFault { get; }
    public IReadOnlyList<ExtensionDiagnostic> Diagnostics { get; }
}

/// <summary>
/// Verifies, enforces consent for, and safely instantiates local plugin assemblies inside a
/// collectible <see cref="PluginAssemblyLoadContext"/> with structured fault isolation.
/// </summary>
/// <remarks>
/// SECURITY BOUNDARY: <see cref="AssemblyLoadContext"/> is a dependency and unloading boundary ONLY
/// and is NEVER a security sandbox (per the <see cref="ExtensionRegistry"/> security contract).
/// <see cref="ExtensionIsolationMode.TrustedInProcess"/> plugins require explicit user consent
/// bound to <c>(Id, Sha256)</c> before any assembly bytes are loaded into the host process.
/// </remarks>
public static class PluginAssemblyLoader
{
    /// <summary>
    /// Verifies manifest, API compatibility, path containment, SHA-256 integrity, and explicit
    /// user consent BEFORE loading any plugin assembly into memory.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static bool TryLoadExtensionPackage(
        ExtensionManifest manifest,
        string packageRootDirectory,
        IReadOnlyDictionary<string, string>? trustedInProcessConsents,
        out PluginLoadResult result,
        ExtensionApiVersion? hostApiVersion = null,
        bool requireIntegrityCheck = true)
    {
        ArgumentNullException.ThrowIfNull(manifest);

        string normalizedRoot = string.Empty;
        var preDiagnostics = new List<ExtensionDiagnostic>();

        if (string.IsNullOrWhiteSpace(packageRootDirectory))
        {
            preDiagnostics.Add(new ExtensionDiagnostic(
                "EXT_LOAD_ROOT_MISSING",
                ExtensionDiagnosticSeverity.Error,
                "Plugin package root directory is required.",
                string.IsNullOrWhiteSpace(manifest.Id) ? null : manifest.Id));

            ExtensionPackageVerificationResult emptyVerification = ExtensionPackageVerifier.VerifyManifest(
                manifest,
                hostApiVersion,
                packageRootDirectory: null,
                requireIntegrityCheck: requireIntegrityCheck);

            var combined = MergeDiagnostics(emptyVerification.Diagnostics, preDiagnostics);
            result = new PluginLoadResult(
                PluginRuntimeStatus.VerificationFailed,
                manifest,
                emptyVerification with { IsValid = false, Diagnostics = combined },
                diagnostics: combined);
            return false;
        }

        try
        {
            normalizedRoot = Path.GetFullPath(packageRootDirectory);
        }
        catch (Exception ex)
        {
            preDiagnostics.Add(new ExtensionDiagnostic(
                "EXT_LOAD_ROOT_INVALID",
                ExtensionDiagnosticSeverity.Error,
                $"Invalid plugin package root directory '{packageRootDirectory}': {ex.Message}",
                string.IsNullOrWhiteSpace(manifest.Id) ? null : manifest.Id));

            ExtensionPackageVerificationResult invalidRootVerification = ExtensionPackageVerifier.VerifyManifest(
                manifest,
                hostApiVersion,
                packageRootDirectory: null,
                requireIntegrityCheck: requireIntegrityCheck);

            var combined = MergeDiagnostics(invalidRootVerification.Diagnostics, preDiagnostics);
            result = new PluginLoadResult(
                PluginRuntimeStatus.VerificationFailed,
                manifest,
                invalidRootVerification with { IsValid = false, Diagnostics = combined },
                diagnostics: combined);
            return false;
        }

        // Step 1: Verify manifest schema, API compatibility, path safety, and SHA-256 integrity
        // BEFORE loading or executing any assembly code.
        ExtensionPackageVerificationResult verification = ExtensionPackageVerifier.VerifyManifest(
            manifest,
            hostApiVersion,
            normalizedRoot,
            requireIntegrityCheck);

        if (!verification.IsValid)
        {
            result = new PluginLoadResult(
                PluginRuntimeStatus.VerificationFailed,
                manifest,
                verification,
                diagnostics: verification.Diagnostics);
            return false;
        }

        // Step 2: Validate EntryAssembly containment via SafePathValidator and verify file existence.
        if (!SafePathValidator.TryResolveSafeOutputPath(
                normalizedRoot,
                manifest.EntryAssembly,
                out string resolvedEntryPath,
                out string? pathError))
        {
            var diag = new ExtensionDiagnostic(
                "EXT_LOAD_UNSAFE_ENTRY",
                ExtensionDiagnosticSeverity.Error,
                $"EntryAssembly '{manifest.EntryAssembly}' failed path containment validation: {pathError}",
                manifest.Id);
            var combined = MergeDiagnostics(verification.Diagnostics, diag);
            result = new PluginLoadResult(
                PluginRuntimeStatus.VerificationFailed,
                manifest,
                verification with { IsValid = false, Diagnostics = combined },
                diagnostics: combined);
            return false;
        }

        if (!File.Exists(resolvedEntryPath))
        {
            var diag = new ExtensionDiagnostic(
                "EXT_LOAD_FILE_MISSING",
                ExtensionDiagnosticSeverity.Error,
                $"EntryAssembly file '{resolvedEntryPath}' does not exist.",
                manifest.Id);
            var combined = MergeDiagnostics(verification.Diagnostics, diag);
            result = new PluginLoadResult(
                PluginRuntimeStatus.VerificationFailed,
                manifest,
                verification with { IsValid = false, IsIntegrityValid = false, Diagnostics = combined },
                resolvedEntryAssemblyPath: resolvedEntryPath,
                diagnostics: combined);
            return false;
        }

        // Step 3: Read exact bytes once to compute effective SHA-256 and avoid TOCTOU drift
        // between integrity verification and loading into memory.
        byte[] assemblyBytes;
        string effectiveSha256;
        try
        {
            assemblyBytes = File.ReadAllBytes(resolvedEntryPath);
            effectiveSha256 = ExtensionPackageVerifier.ComputeBytesSha256Hex(assemblyBytes);
        }
        catch (Exception ex)
        {
            var fault = new ExtensionDiagnostic(
                "EXT_LOAD_READ_ERROR",
                ExtensionDiagnosticSeverity.Error,
                $"Failed to read EntryAssembly '{resolvedEntryPath}': {ex.Message}",
                manifest.Id);
            var combined = MergeDiagnostics(verification.Diagnostics, fault);
            result = new PluginLoadResult(
                PluginRuntimeStatus.Faulted,
                manifest,
                verification,
                resolvedEntryAssemblyPath: resolvedEntryPath,
                lastFault: fault,
                diagnostics: combined);
            return false;
        }

        if (requireIntegrityCheck
            && !string.IsNullOrWhiteSpace(manifest.Sha256)
            && !FixedTimeEqualsHex(manifest.Sha256, effectiveSha256))
        {
            var diag = new ExtensionDiagnostic(
                "EXT_INTEGRITY_MISMATCH",
                ExtensionDiagnosticSeverity.Error,
                $"SHA-256 integrity mismatch for '{manifest.EntryAssembly}' immediately prior to load.",
                manifest.Id);
            var combined = MergeDiagnostics(verification.Diagnostics, diag);
            result = new PluginLoadResult(
                PluginRuntimeStatus.VerificationFailed,
                manifest,
                verification with { IsValid = false, IsIntegrityValid = false, Diagnostics = combined },
                effectiveSha256: effectiveSha256,
                resolvedEntryAssemblyPath: resolvedEntryPath,
                diagnostics: combined);
            return false;
        }

        // Step 4: Out-of-process extensions are never loaded into an in-process ALC.
        if (manifest.IsolationMode == ExtensionIsolationMode.IsolatedOutOfProcess)
        {
            result = new PluginLoadResult(
                PluginRuntimeStatus.OutOfProcessReady,
                manifest,
                verification,
                effectiveSha256: effectiveSha256,
                resolvedEntryAssemblyPath: resolvedEntryPath,
                diagnostics: verification.Diagnostics);
            return false;
        }

        // Step 5: Enforce explicit user consent bound to (Id, Sha256) for TrustedInProcess plugins
        // BEFORE loading any assembly into memory.
        if (!HasMatchingInProcessConsent(trustedInProcessConsents, manifest.Id, effectiveSha256))
        {
            var consentDiag = new ExtensionDiagnostic(
                "EXT_CONSENT_REQUIRED",
                ExtensionDiagnosticSeverity.Warning,
                $"TrustedInProcess extension '{manifest.Id}' (SHA-256: {effectiveSha256}) requires explicit user consent before loading into the host process.",
                manifest.Id);
            var combined = MergeDiagnostics(verification.Diagnostics, consentDiag);
            result = new PluginLoadResult(
                PluginRuntimeStatus.AwaitingConsent,
                manifest,
                verification,
                effectiveSha256: effectiveSha256,
                resolvedEntryAssemblyPath: resolvedEntryPath,
                diagnostics: combined);
            return false;
        }

        // Step 6: Load assembly in collectible ALC and instantiate entry type inside fault isolation.
        return InstantiateInCollectibleContext(
            manifest,
            normalizedRoot,
            resolvedEntryPath,
            assemblyBytes,
            effectiveSha256,
            verification,
            out result);
    }

    public static bool HasMatchingInProcessConsent(
        IReadOnlyDictionary<string, string>? trustedInProcessConsents,
        string extensionId,
        string? effectiveSha256)
    {
        if (trustedInProcessConsents is null
            || string.IsNullOrWhiteSpace(extensionId)
            || string.IsNullOrWhiteSpace(effectiveSha256))
        {
            return false;
        }

        if (trustedInProcessConsents.TryGetValue(extensionId, out string? consentedSha)
            && !string.IsNullOrWhiteSpace(consentedSha))
        {
            return FixedTimeEqualsHex(consentedSha, effectiveSha256);
        }

        foreach (KeyValuePair<string, string> kvp in trustedInProcessConsents)
        {
            if (string.Equals(kvp.Key, extensionId, StringComparison.OrdinalIgnoreCase)
                && !string.IsNullOrWhiteSpace(kvp.Value))
            {
                return FixedTimeEqualsHex(kvp.Value, effectiveSha256);
            }
        }

        return false;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool InstantiateInCollectibleContext(
        ExtensionManifest manifest,
        string normalizedRoot,
        string resolvedEntryPath,
        byte[] assemblyBytes,
        string effectiveSha256,
        ExtensionPackageVerificationResult verification,
        out PluginLoadResult result)
    {
        PluginAssemblyLoadContext? loadContext = null;
        IAssetStudioExtension? extensionInstance = null;

        try
        {
            Assembly assembly;
            bool usesSharedHostAssembly = false;

            string? simpleName = TryReadAssemblySimpleName(resolvedEntryPath);
            if (PluginAssemblyLoadContext.IsSharedHostAssemblyName(simpleName)
                && PluginAssemblyLoadContext.TryGetSharedHostAssembly(simpleName, out Assembly? hostAssembly)
                && hostAssembly is not null
                && hostAssembly.GetType(manifest.EntryType, throwOnError: false, ignoreCase: false) is not null)
            {
                assembly = hostAssembly;
                usesSharedHostAssembly = true;
            }
            else
            {
                loadContext = new PluginAssemblyLoadContext(resolvedEntryPath, $"Plugin:{manifest.Id}");
                using var peStream = new ReadOnlyMemoryStream(assemblyBytes);
                assembly = loadContext.LoadFromStream(peStream);
            }

            Type? entryType = assembly.GetType(manifest.EntryType, throwOnError: false, ignoreCase: false);
            if (entryType is null)
            {
                return FailLoad(
                    loadContext,
                    extensionInstance,
                    manifest,
                    verification,
                    effectiveSha256,
                    resolvedEntryPath,
                    "EXT_LOAD_TYPE_NOT_FOUND",
                    $"EntryType '{manifest.EntryType}' was not found in assembly '{manifest.EntryAssembly}'.",
                    detail: null,
                    out result);
            }

            if (entryType.IsAbstract || entryType.IsInterface || !typeof(IAssetStudioExtension).IsAssignableFrom(entryType))
            {
                return FailLoad(
                    loadContext,
                    extensionInstance,
                    manifest,
                    verification,
                    effectiveSha256,
                    resolvedEntryPath,
                    "EXT_LOAD_INVALID_TYPE",
                    $"EntryType '{manifest.EntryType}' must be a concrete type implementing {nameof(IAssetStudioExtension)}.",
                    detail: null,
                    out result);
            }

            ConstructorInfo? ctor = entryType.GetConstructor(
                BindingFlags.Instance | BindingFlags.Public,
                binder: null,
                Type.EmptyTypes,
                modifiers: null);
            if (ctor is null)
            {
                return FailLoad(
                    loadContext,
                    extensionInstance,
                    manifest,
                    verification,
                    effectiveSha256,
                    resolvedEntryPath,
                    "EXT_LOAD_NO_DEFAULT_CTOR",
                    $"EntryType '{manifest.EntryType}' does not define a public parameterless constructor.",
                    detail: null,
                    out result);
            }

            object? rawInstance = ctor.Invoke(null);
            if (rawInstance is not IAssetStudioExtension ext)
            {
                return FailLoad(
                    loadContext,
                    extensionInstance,
                    manifest,
                    verification,
                    effectiveSha256,
                    resolvedEntryPath,
                    "EXT_LOAD_INVALID_INSTANCE",
                    $"Instantiated type '{manifest.EntryType}' is not an {nameof(IAssetStudioExtension)}.",
                    detail: null,
                    out result);
            }

            extensionInstance = ext;

            if (!string.Equals(extensionInstance.Id, manifest.Id, StringComparison.Ordinal))
            {
                return FailLoad(
                    loadContext,
                    extensionInstance,
                    manifest,
                    verification,
                    effectiveSha256,
                    resolvedEntryPath,
                    "EXT_LOAD_ID_MISMATCH",
                    $"Extension instance Id '{extensionInstance.Id}' does not match manifest Id '{manifest.Id}'.",
                    detail: null,
                    out result);
            }

            DiscoverContributions(
                extensionInstance,
                out IReadOnlyList<IStreamTransformProvider> providers,
                out IReadOnlyList<IGameVariantAdapter> variantAdapters,
                out IReadOnlyList<IExternalMiddlewareModule> middlewareModules);

            var handle = new LoadedPluginHandle(
                manifest,
                normalizedRoot,
                resolvedEntryPath,
                effectiveSha256,
                loadContext,
                usesSharedHostAssembly,
                extensionInstance,
                providers,
                variantAdapters,
                middlewareModules);

            result = new PluginLoadResult(
                PluginRuntimeStatus.Loaded,
                manifest,
                verification,
                effectiveSha256: effectiveSha256,
                resolvedEntryAssemblyPath: resolvedEntryPath,
                handle: handle,
                diagnostics: verification.Diagnostics);
            return true;
        }
        catch (TargetInvocationException tie) when (tie.InnerException is not null)
        {
            Exception inner = tie.InnerException;
            return FailLoad(
                loadContext,
                extensionInstance,
                manifest,
                verification,
                effectiveSha256,
                resolvedEntryPath,
                "EXT_LOAD_FAULT",
                $"Plugin '{manifest.Id}' threw {inner.GetType().Name} during instantiation: {inner.Message}",
                inner.StackTrace,
                out result);
        }
        catch (Exception ex)
        {
            return FailLoad(
                loadContext,
                extensionInstance,
                manifest,
                verification,
                effectiveSha256,
                resolvedEntryPath,
                "EXT_LOAD_FAULT",
                $"Failed to load plugin '{manifest.Id}': {ex.GetType().Name}: {ex.Message}",
                ex.StackTrace,
                out result);
        }
    }

    private static void DiscoverContributions(
        IAssetStudioExtension extensionInstance,
        out IReadOnlyList<IStreamTransformProvider> providers,
        out IReadOnlyList<IGameVariantAdapter> variantAdapters,
        out IReadOnlyList<IExternalMiddlewareModule> middlewareModules)
    {
        var providerList = new List<IStreamTransformProvider>();
        var providerIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var adapterList = new List<IGameVariantAdapter>();
        var adapterIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var middlewareList = new List<IExternalMiddlewareModule>();
        var middlewareIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (extensionInstance is IStreamTransformProvider directProvider
            && !string.IsNullOrWhiteSpace(directProvider.Id)
            && providerIds.Add(directProvider.Id))
        {
            providerList.Add(directProvider);
        }

        if (extensionInstance is IGameVariantAdapter directAdapter
            && !string.IsNullOrWhiteSpace(directAdapter.Id)
            && adapterIds.Add(directAdapter.Id))
        {
            adapterList.Add(directAdapter);
        }

        if (extensionInstance is IExternalMiddlewareModule directMiddleware
            && !string.IsNullOrWhiteSpace(directMiddleware.ModuleId)
            && middlewareIds.Add(directMiddleware.ModuleId))
        {
            middlewareList.Add(directMiddleware);
        }

        if (extensionInstance is IExtensionPluginContributions contributions)
        {
            IReadOnlyList<IStreamTransformProvider>? contribProviders = contributions.StreamTransformProviders;
            if (contribProviders is not null)
            {
                for (int i = 0; i < contribProviders.Count; i++)
                {
                    IStreamTransformProvider? provider = contribProviders[i];
                    if (provider is not null
                        && !string.IsNullOrWhiteSpace(provider.Id)
                        && providerIds.Add(provider.Id))
                    {
                        providerList.Add(provider);
                    }
                }
            }

            IReadOnlyList<IGameVariantAdapter>? contribAdapters = contributions.VariantAdapters;
            if (contribAdapters is not null)
            {
                for (int i = 0; i < contribAdapters.Count; i++)
                {
                    IGameVariantAdapter? adapter = contribAdapters[i];
                    if (adapter is not null
                        && !string.IsNullOrWhiteSpace(adapter.Id)
                        && adapterIds.Add(adapter.Id))
                    {
                        adapterList.Add(adapter);
                    }
                }
            }

            IReadOnlyList<IExternalMiddlewareModule>? contribMiddlewares = contributions.MiddlewareModules;
            if (contribMiddlewares is not null)
            {
                for (int i = 0; i < contribMiddlewares.Count; i++)
                {
                    IExternalMiddlewareModule? module = contribMiddlewares[i];
                    if (module is not null
                        && !string.IsNullOrWhiteSpace(module.ModuleId)
                        && middlewareIds.Add(module.ModuleId))
                    {
                        middlewareList.Add(module);
                    }
                }
            }
        }

        providers = providerList.Count == 0 ? Array.Empty<IStreamTransformProvider>() : providerList;
        variantAdapters = adapterList.Count == 0 ? Array.Empty<IGameVariantAdapter>() : adapterList;
        middlewareModules = middlewareList.Count == 0 ? Array.Empty<IExternalMiddlewareModule>() : middlewareList;
    }

    private static bool FailLoad(
        PluginAssemblyLoadContext? loadContext,
        IAssetStudioExtension? extensionInstance,
        ExtensionManifest manifest,
        ExtensionPackageVerificationResult verification,
        string? effectiveSha256,
        string? resolvedEntryPath,
        string code,
        string message,
        string? detail,
        out PluginLoadResult result)
    {
        if (extensionInstance is not null)
        {
            try
            {
                extensionInstance.Dispose();
            }
            catch
            {
                // Fault-isolated cleanup.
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
                // Fault-isolated cleanup.
            }
        }

        var fault = new ExtensionDiagnostic(code, ExtensionDiagnosticSeverity.Error, message, manifest.Id, detail);
        var combined = MergeDiagnostics(verification.Diagnostics, fault);
        result = new PluginLoadResult(
            PluginRuntimeStatus.Faulted,
            manifest,
            verification,
            effectiveSha256: effectiveSha256,
            resolvedEntryAssemblyPath: resolvedEntryPath,
            handle: null,
            lastFault: fault,
            diagnostics: combined);
        return false;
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
        string normalizedExpected = expectedHex.Trim().ToLowerInvariant();
        string normalizedActual = actualHex.Trim().ToLowerInvariant();
        byte[] a = Encoding.ASCII.GetBytes(normalizedExpected);
        byte[] b = Encoding.ASCII.GetBytes(normalizedActual);
        return a.Length == b.Length && CryptographicOperations.FixedTimeEquals(a, b);
    }

    private static IReadOnlyList<ExtensionDiagnostic> MergeDiagnostics(
        IReadOnlyList<ExtensionDiagnostic> existing,
        ExtensionDiagnostic additional)
    {
        var merged = new List<ExtensionDiagnostic>(existing.Count + 1);
        for (int i = 0; i < existing.Count; i++)
        {
            merged.Add(existing[i]);
        }

        merged.Add(additional);
        return merged;
    }

    private static IReadOnlyList<ExtensionDiagnostic> MergeDiagnostics(
        IReadOnlyList<ExtensionDiagnostic> existing,
        IReadOnlyList<ExtensionDiagnostic> additional)
    {
        var merged = new List<ExtensionDiagnostic>(existing.Count + additional.Count);
        for (int i = 0; i < existing.Count; i++)
        {
            merged.Add(existing[i]);
        }

        for (int i = 0; i < additional.Count; i++)
        {
            merged.Add(additional[i]);
        }

        return merged;
    }
}

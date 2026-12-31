using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace AssetStudio.Avalonia.Services;

internal sealed partial class ShaderPreviewRendererFactory : IShaderPreviewRendererFactory
{
    internal const string BackendOverrideEnvVar = "ASSETSTUDIO_SHADER_BACKEND";

    private static readonly ShaderPreviewBackendRegistration Direct3D11Registration = new(
        ShaderPreviewBackendKind.Direct3D11,
        "Direct3D 11",
        static () => ProbeDirect3D11LibraryAvailable()
            ? ShaderPreviewBackendSupport.HardwarePresentation
            : ShaderPreviewBackendSupport.Unavailable,
        static () => new D3D11PreviewDevice());

    private static readonly ShaderPreviewBackendRegistration Direct3D12Registration = new(
        ShaderPreviewBackendKind.Direct3D12, "Direct3D 12",
        static () => OperatingSystem.IsWindows() ? D3D12PreviewDevice.Probe() : ShaderPreviewBackendSupport.Unavailable,
        static () => new D3D12PreviewDevice())
    {
        AutomaticSelection = false
    };

    static partial void RegisterDirect3D12Backend() => RegisterBackend(Direct3D12Registration);

    private readonly Func<IReadOnlyList<ShaderPreviewBackendRegistration>> _getBackends;
    private readonly Func<string?> _getOverrideSetting;
    private readonly Func<bool> _isWindows;
    private readonly bool _usesBuiltInBackends;
    private readonly ConcurrentDictionary<ShaderPreviewBackendKind, ShaderPreviewBackendSupport> _availabilityCache = new();
    private readonly ConditionalWeakTable<GraphicsRoute, Lazy<ShaderPreviewBackendSupport>> _direct3D12Probes = new();

    internal static ShaderPreviewRendererFactory Default { get; } = new();
    internal GraphicsSession Session { get; } = new();

    internal ShaderPreviewRendererFactory(
        Func<IReadOnlyList<ShaderPreviewBackendRegistration>>? getBackends = null,
        Func<string?>? getOverrideSetting = null,
        Func<bool>? isWindows = null)
    {
        _usesBuiltInBackends = getBackends == null;
        _getBackends = getBackends ?? GetAllBuiltInBackends;
        _getOverrideSetting = getOverrideSetting ?? (static () => GraphicsRouting.Current.Setting);
        _isWindows = isWindows ?? OperatingSystem.IsWindows;
    }

    public bool IsAvailable => TrySelectBackend(out _);

    public ShaderPreviewBackendKind? PreferredBackend =>
        TrySelectBackend(out var selected) ? selected.Kind : null;

    public string? PreferredBackendName =>
        TrySelectBackend(out var selected) ? selected.DisplayName : null;

    internal static bool IsExplicitVulkanRequested =>
        GraphicsRouting.Current.Backend == ShaderPreviewBackendKind.Vulkan;

    internal bool UsesOpenGlSpirvSource =>
        OpenGl.OpenGlSpirvSource.Requested && ParseBackendOverride(_getOverrideSetting()?.Trim() ?? string.Empty)
            == ShaderPreviewBackendKind.OpenGL;

    internal ShaderPreviewBackendKind? ResolveStartupPreferredBackend()
    {
        string? rawOverride = _getOverrideSetting()?.Trim();
        if (!string.IsNullOrEmpty(rawOverride))
        {
            return ParseBackendOverride(rawOverride);
        }

        if (_isWindows())
        {
            if (ProbeDirect3D11LibraryAvailable())
            {
                return ShaderPreviewBackendKind.Direct3D11;
            }

            if (ProbeNativeLibrary("vulkan-1.dll"))
            {
                return ShaderPreviewBackendKind.Vulkan;
            }

            if (ProbeNativeLibrary("opengl32.dll"))
            {
                return ShaderPreviewBackendKind.OpenGL;
            }

            return null;
        }

        if (OperatingSystem.IsMacOS())
        {
            if (ProbeNativeLibrary("libMoltenVK.dylib"))
            {
                return ShaderPreviewBackendKind.Vulkan;
            }

            if (ProbeNativeLibrary("/System/Library/Frameworks/OpenGL.framework/OpenGL"))
            {
                return ShaderPreviewBackendKind.OpenGL;
            }

            return null;
        }

        if (ProbeNativeLibrary("libvulkan.so.1"))
        {
            return ShaderPreviewBackendKind.Vulkan;
        }

        if (ProbeNativeLibrary("libGL.so.1") || ProbeNativeLibrary("libEGL.so.1"))
        {
            return ShaderPreviewBackendKind.OpenGL;
        }

        return null;
    }

    internal string? ResolveStartupPreferredBackendName() => ResolveStartupPreferredBackend() switch
    {
        ShaderPreviewBackendKind.Direct3D11 => "Direct3D 11",
        ShaderPreviewBackendKind.Vulkan => "Vulkan",
        ShaderPreviewBackendKind.Direct3D12 => "Direct3D 12",
        ShaderPreviewBackendKind.Metal => "Metal",
        ShaderPreviewBackendKind.OpenGL => "OpenGL Core",
        _ => null
    };

    internal void EnsureHardwareBackendVerified()
    {
        _ = TrySelectBackend(out _);
    }

    private static bool ProbeDirect3D11LibraryAvailable()
        => OperatingSystem.IsWindows() && ProbeNativeLibrary("d3d11.dll");

    private static bool ProbeNativeLibrary(string libraryName)
    {
        if (NativeLibrary.TryLoad(libraryName, out var handle))
        {
            NativeLibrary.Free(handle);
            return true;
        }

        return false;
    }

    public IShaderPreviewRenderer Create(ShaderPreviewScene scene)
    {
        ArgumentNullException.ThrowIfNull(scene);
        var route = GraphicsRouting.Current;
        using var scope = GraphicsRouting.Push(route);
        if (_usesBuiltInBackends)
        {
            bool native = scene.Operations.OfType<ShaderPreviewProgramOperation>().SelectMany(operation => operation.Stages)
                .Any(stage => PreviewSpirv.IsModule(stage.Bytecode));
            var decision = route.Decide(native, available: route.Backend ?? PreferredBackend).EnsureSupported();
            if (decision.Backend == null) throw new PlatformNotSupportedException("No compatible preview device is available.");
            if (native && decision.Backend == ShaderPreviewBackendKind.Vulkan && !route.Backend.HasValue)
            {
                var vulkan = _getBackends().SingleOrDefault(b => b.Kind == ShaderPreviewBackendKind.Vulkan);
                if (vulkan == null || GetSupport(vulkan) != ShaderPreviewBackendSupport.HardwarePresentation)
                    throw new PlatformNotSupportedException("Native SPIR-V requires a Vulkan GPU or an explicit Vulkan selection for software rendering.");
            }
            using var selected = GraphicsRouting.Push(route with { Backend = decision.Backend });
            if (scene.HdrpLitPreview is { } lit)
            {
                if (route.Policy == ShaderTranslationPolicy.Require)
                    throw new NotSupportedException("An approximate material cannot satisfy the required shader translation.");
                return new HdrpLitPreviewRenderer(lit, CreateDevice());
            }
            return new ShaderPreviewRenderer(scene, CreateDevice());
        }
        if (scene.HdrpLitPreview is { } preview)
            return new HdrpLitPreviewRenderer(preview, CreateDevice());
        if (scene.Operations.OfType<ShaderPreviewProgramOperation>().SelectMany(operation => operation.Stages)
            .Any(stage => PreviewSpirv.IsModule(stage.Bytecode)))
        {
            if (UsesOpenGlSpirvSource)
                return new ShaderPreviewRenderer(scene, CreateDevice());
            var requested = _getOverrideSetting()?.Trim();
            if (!string.IsNullOrEmpty(requested) && ParseBackendOverride(requested) != ShaderPreviewBackendKind.Vulkan)
                throw new NotSupportedException($"Native SPIR-V conflicts with {BackendOverrideEnvVar}={requested}.");
            var backend = _getBackends().SingleOrDefault(b => b.Kind == ShaderPreviewBackendKind.Vulkan);
            if (backend == null || GetSupport(backend) == ShaderPreviewBackendSupport.Unavailable)
                throw new PlatformNotSupportedException("Native SPIR-V requires an available Vulkan device.");
            if (string.IsNullOrEmpty(requested) && GetSupport(backend) == ShaderPreviewBackendSupport.Software)
                throw new PlatformNotSupportedException("Native SPIR-V requires a Vulkan GPU or an explicit Vulkan selection for software rendering.");
            return new ShaderPreviewRenderer(scene, backend.CreateDevice());
        }
        return new ShaderPreviewRenderer(scene, CreateDevice());
    }

    internal IShaderPreviewDevice CreateDevice(long? preferredAdapterLuid = null, bool singleThreaded = false)
    {
        if (TryCreateDeviceCore(
            allowFallbackForInjectedBackends: true,
            out var device,
            out string? failureReason,
            out Exception? singleFailure,
            out Exception? firstFailure,
            preferredAdapterLuid,
            singleThreaded))
        {
            return device!;
        }

        if (singleFailure != null)
        {
            throw singleFailure;
        }

        if (firstFailure != null)
        {
            throw new PlatformNotSupportedException(
                $"All available shader preview backends failed to initialize. First error: {firstFailure.Message}",
                firstFailure);
        }

        throw new PlatformNotSupportedException(failureReason ??
            "No supported native shader preview backend is available on this host.");
    }

    internal IShaderPreviewDevice? TryCreateDevice(long? preferredAdapterLuid = null, bool singleThreaded = false) =>
        TryCreateDevice(out var device, out _, preferredAdapterLuid, singleThreaded) ? device : null;

    internal bool TryCreateDevice(out IShaderPreviewDevice? device, out string? failureReason, long? preferredAdapterLuid = null, bool singleThreaded = false)
        => TryCreateDeviceCore(
            allowFallbackForInjectedBackends: false,
            out device,
            out failureReason,
            out _,
            out _,
            preferredAdapterLuid,
            singleThreaded);

    private bool TryCreateDeviceCore(
        bool allowFallbackForInjectedBackends,
        out IShaderPreviewDevice? device,
        out string? failureReason,
        out Exception? singleFailure,
        out Exception? firstFailure,
        long? preferredAdapterLuid,
        bool singleThreaded)
    {
        string? rawOverride = _getOverrideSetting()?.Trim();
        bool allowFallback = string.IsNullOrEmpty(rawOverride) && (_usesBuiltInBackends || allowFallbackForInjectedBackends)
            && (!_usesBuiltInBackends || GraphicsRouting.Current.Policy != ShaderTranslationPolicy.Require);
        bool canInvalidateAvailability = _usesBuiltInBackends
            && !preferredAdapterLuid.HasValue
            && !singleThreaded
            && string.IsNullOrEmpty(rawOverride);

        if (!allowFallback)
        {
            if (!TrySelectBackend(out var selected, out failureReason))
            {
                device = null;
                singleFailure = null;
                firstFailure = null;
                return false;
            }

            try
            {
                device = CreateSelectedDevice(selected, preferredAdapterLuid, singleThreaded);
                failureReason = null;
                singleFailure = null;
                firstFailure = null;
                return true;
            }
            catch (Exception ex) when (IsBackendCreationFailure(ex))
            {
                if (ReferenceEquals(selected, Direct3D12Registration))
                    _direct3D12Probes.Remove(GraphicsRouting.Current);
                LogBackendFailure("create", selected, ex);
                device = null;
                failureReason = ex.Message;
                singleFailure = ex;
                firstFailure = ex;
                return false;
            }
        }

        var candidates = GetOrderedAvailableBackends(_getBackends());
        if (candidates.Count == 0)
        {
            TrySelectBackend(out _, out failureReason);
            device = null;
            singleFailure = null;
            firstFailure = null;
            return false;
        }

        firstFailure = null;
        for (int i = 0; i < candidates.Count; i++)
        {
            var candidate = candidates[i];
            try
            {
                device = CreateSelectedDevice(candidate, preferredAdapterLuid, singleThreaded);
                failureReason = null;
                singleFailure = null;
                return true;
            }
            catch (Exception ex) when (IsBackendCreationFailure(ex))
            {
                if (canInvalidateAvailability)
                {
                    _availabilityCache[candidate.Kind] = ShaderPreviewBackendSupport.Unavailable;
                }

                LogBackendFailure("create", candidate, ex);
                firstFailure ??= ex;
            }
        }

        device = null;
        singleFailure = candidates.Count == 1 ? firstFailure : null;
        failureReason = candidates.Count == 1
            ? firstFailure?.Message
            : $"All available shader preview backends failed to initialize. First error: {firstFailure?.Message}";
        return false;
    }

    private static bool IsBackendCreationFailure(Exception ex) =>
        ex is PlatformNotSupportedException or NotSupportedException or InvalidOperationException or DllNotFoundException
            or BadImageFormatException or COMException;

    private static string ClassifyBackendFailureCode(Exception ex)
    {
        var classified = DiagnosticExceptionClassifier.Classify(ex, AssetOperationStage.Rendering);
        if (classified.OutcomeKind == AssetOutcomeKind.MissingDependency)
        {
            return AssetDiagnosticCode.DependencyMissing;
        }

        return classified.OutcomeKind == AssetOutcomeKind.DeviceFailed
            ? classified.Code
            : AssetDiagnosticCode.DeviceFailed;
    }

    private static void LogBackendFailure(string operation, ShaderPreviewBackendRegistration backend, Exception ex)
    {
        var code = ClassifyBackendFailureCode(ex);
        Logger.Warning(
            $"Shader preview backend '{backend.Kind}' ({backend.DisplayName}) failed during {operation} [{code}] ({ex.GetType().Name}): {DiagnosticExceptionClassifier.FormatCompactSummary(ex)}");
    }

    private List<ShaderPreviewBackendRegistration> GetOrderedAvailableBackends(IReadOnlyList<ShaderPreviewBackendRegistration> backends)
    {
        var ordered = new List<ShaderPreviewBackendRegistration>(backends.Count);
        bool windows = _isWindows();
        ReadOnlySpan<ShaderPreviewBackendKind> order = windows
            ? [ShaderPreviewBackendKind.Direct3D11, ShaderPreviewBackendKind.Vulkan, ShaderPreviewBackendKind.Direct3D12, ShaderPreviewBackendKind.OpenGL]
            : [ShaderPreviewBackendKind.Vulkan, ShaderPreviewBackendKind.Metal, ShaderPreviewBackendKind.OpenGL];

        foreach (var kind in order)
        {
            for (int i = 0; i < backends.Count; i++)
            {
                var candidate = backends[i];
                if (candidate.Kind == kind && candidate.AutomaticSelection
                    && GetSupport(candidate) == ShaderPreviewBackendSupport.HardwarePresentation)
                {
                    ordered.Add(candidate);
                }
            }
        }

        for (int i = 0; i < backends.Count; i++)
        {
            var candidate = backends[i];
            if (candidate.Kind == ShaderPreviewBackendKind.OpenGL && candidate.AutomaticSelection
                && GetSupport(candidate) == ShaderPreviewBackendSupport.Software)
            {
                ordered.Add(candidate);
            }
        }

        return ordered;
    }

    internal static IShaderPreviewDevice CreateSelectedDevice(ShaderPreviewBackendRegistration selected, long? preferredAdapterLuid, bool singleThreaded)
    {
        if ((preferredAdapterLuid.HasValue || singleThreaded)
            && selected.Kind == ShaderPreviewBackendKind.Direct3D11
            && ReferenceEquals(selected, Direct3D11Registration))
        {
            return new D3D11PreviewDevice(preferredAdapterLuid, singleThreaded);
        }

        if (preferredAdapterLuid.HasValue && ReferenceEquals(selected, Direct3D12Registration))
            return new D3D12PreviewDevice(preferredAdapterLuid);
        return selected.CreateDevice();
    }

    private bool TrySelectBackend(out ShaderPreviewBackendRegistration selected) =>
        TrySelectBackend(out selected, out _);

    private bool TrySelectBackend(out ShaderPreviewBackendRegistration selected, out string? failureReason)
    {
        var backends = _getBackends();
        string? rawOverride = _getOverrideSetting()?.Trim();
        if (!string.IsNullOrEmpty(rawOverride))
        {
            ShaderPreviewBackendKind? requested = ParseBackendOverride(rawOverride);
            if (!requested.HasValue)
            {
                selected = null!;
                failureReason = $"Unknown {BackendOverrideEnvVar} value '{rawOverride}'. Expected 'vulkan', 'd3d11', 'opengl', 'd3d12', or 'metal'.";
                return false;
            }

            var match = backends.FirstOrDefault(item => item.Kind == requested.Value);
            if (match == null)
            {
                selected = null!;
                failureReason = $"Requested shader preview backend '{requested.Value}' ({BackendOverrideEnvVar}={rawOverride}) is not registered.";
                return false;
            }
            if (GetSupport(match) == ShaderPreviewBackendSupport.Unavailable)
            {
                selected = null!;
                failureReason = $"Requested shader preview backend '{match.DisplayName}' ({BackendOverrideEnvVar}={rawOverride}) is unavailable on this host.";
                return false;
            }

            selected = match;
            failureReason = null;
            return true;
        }

        bool windows = _isWindows();
        ReadOnlySpan<ShaderPreviewBackendKind> order = windows
            ? [ShaderPreviewBackendKind.Direct3D11, ShaderPreviewBackendKind.Vulkan, ShaderPreviewBackendKind.Direct3D12, ShaderPreviewBackendKind.OpenGL]
            : [ShaderPreviewBackendKind.Vulkan, ShaderPreviewBackendKind.Metal, ShaderPreviewBackendKind.OpenGL];

        foreach (var kind in order)
        {
            for (int i = 0; i < backends.Count; i++)
            {
                var candidate = backends[i];
                if (candidate.Kind != kind || !candidate.AutomaticSelection
                    || GetSupport(candidate) != ShaderPreviewBackendSupport.HardwarePresentation)
                    continue;
                selected = candidate;
                failureReason = null;
                return true;
            }
        }

        for (int i = 0; i < backends.Count; i++)
        {
            var candidate = backends[i];
            if (candidate.Kind == ShaderPreviewBackendKind.OpenGL && candidate.AutomaticSelection
                && GetSupport(candidate) == ShaderPreviewBackendSupport.Software)
            {
                selected = candidate;
                failureReason = null;
                return true;
            }
        }

        selected = null!;
        failureReason = windows
            ? "No Direct3D 11, Vulkan or OpenGL GPU can present the shader preview automatically on this Windows host."
            : "No Vulkan, Metal or OpenGL GPU can present the shader preview on this host.";
        return false;
    }

    private ShaderPreviewBackendSupport GetSupport(ShaderPreviewBackendRegistration registration)
    {
        if (ReferenceEquals(registration, Direct3D12Registration))
        {
            // A new selection or a new settings probe must not inherit a previous device generation.
            var route = GraphicsRouting.Current;
            try
            {
                return _direct3D12Probes.GetValue(route, static _ => new(Direct3D12Registration.Probe)).Value;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _direct3D12Probes.Remove(route);
                LogBackendFailure("probe", registration, ex);
                return ShaderPreviewBackendSupport.Unavailable;
            }
        }
        if (_availabilityCache.TryGetValue(registration.Kind, out var cached))
        {
            return cached;
        }

        try
        {
            var support = registration.Probe();
            _availabilityCache.TryAdd(registration.Kind, support);
            return support;
        }
        catch (Exception ex) when (ex is PlatformNotSupportedException or NotSupportedException or DllNotFoundException or BadImageFormatException)
        {
            LogBackendFailure("probe", registration, ex);
            _availabilityCache.TryAdd(registration.Kind, ShaderPreviewBackendSupport.Unavailable);
            return ShaderPreviewBackendSupport.Unavailable;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            LogBackendFailure("probe (transient)", registration, ex);
            return ShaderPreviewBackendSupport.Unavailable;
        }
    }

    internal static ShaderPreviewBackendKind? ParseBackendOverride(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }
        if (value.Equals("d3d11", StringComparison.OrdinalIgnoreCase) ||
            value.Equals("direct3d11", StringComparison.OrdinalIgnoreCase) ||
            value.Equals("dx11", StringComparison.OrdinalIgnoreCase))
        {
            return ShaderPreviewBackendKind.Direct3D11;
        }

        if (value.Equals("opengl", StringComparison.OrdinalIgnoreCase) ||
            value.Equals("gl", StringComparison.OrdinalIgnoreCase))
        {
            return ShaderPreviewBackendKind.OpenGL;
        }

        if (value.Equals("vulkan", StringComparison.OrdinalIgnoreCase) ||
            value.Equals("vk", StringComparison.OrdinalIgnoreCase))
        {
            return ShaderPreviewBackendKind.Vulkan;
        }

        if (value.Equals("d3d12", StringComparison.OrdinalIgnoreCase) ||
            value.Equals("direct3d12", StringComparison.OrdinalIgnoreCase) ||
            value.Equals("dx12", StringComparison.OrdinalIgnoreCase))
        {
            return ShaderPreviewBackendKind.Direct3D12;
        }

        if (value.Equals("metal", StringComparison.OrdinalIgnoreCase) ||
            value.Equals("mtl", StringComparison.OrdinalIgnoreCase))
        {
            return ShaderPreviewBackendKind.Metal;
        }

        return null;
    }

    internal static IReadOnlyList<ShaderPreviewBackendRegistration> GetAllBuiltInBackends()
    {
        var registered = GetRegisteredBackends();
        if (registered.Any(item => item.Kind == ShaderPreviewBackendKind.Direct3D11))
        {
            return registered;
        }

        var combined = new List<ShaderPreviewBackendRegistration>(registered.Count + 1)
        {
            Direct3D11Registration
        };
        combined.AddRange(registered);
        return combined;
    }
}

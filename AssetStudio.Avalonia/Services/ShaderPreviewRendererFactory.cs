using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;

namespace AssetStudio.Avalonia.Services;

internal sealed partial class ShaderPreviewRendererFactory : IShaderPreviewRendererFactory
{
    internal const string BackendOverrideEnvVar = "ASSETSTUDIO_SHADER_BACKEND";

    private static readonly ShaderPreviewBackendRegistration Direct3D11Registration = new(
        ShaderPreviewBackendKind.Direct3D11,
        "Direct3D 11",
        D3D11PreviewDevice.IsSupportedOnCurrentHost,
        static () => new D3D11PreviewDevice());

    private readonly Func<IReadOnlyList<ShaderPreviewBackendRegistration>> _getBackends;
    private readonly Func<string?> _getOverrideSetting;
    private readonly Func<bool> _isWindows;
    private readonly ConcurrentDictionary<ShaderPreviewBackendKind, bool> _availabilityCache = new();

    internal static ShaderPreviewRendererFactory Default { get; } = new();

    internal ShaderPreviewRendererFactory(
        Func<IReadOnlyList<ShaderPreviewBackendRegistration>>? getBackends = null,
        Func<string?>? getOverrideSetting = null,
        Func<bool>? isWindows = null)
    {
        _getBackends = getBackends ?? GetAllBuiltInBackends;
        _getOverrideSetting = getOverrideSetting ?? (static () => Environment.GetEnvironmentVariable(BackendOverrideEnvVar));
        _isWindows = isWindows ?? OperatingSystem.IsWindows;
    }

    public bool IsAvailable => TrySelectBackend(out _);

    public ShaderPreviewBackendKind? PreferredBackend =>
        TrySelectBackend(out var selected) ? selected.Kind : null;

    public string? PreferredBackendName =>
        TrySelectBackend(out var selected) ? selected.DisplayName : null;

    internal static bool IsExplicitVulkanRequested =>
        ParseBackendOverride(Environment.GetEnvironmentVariable(BackendOverrideEnvVar)?.Trim() ?? string.Empty)
        == ShaderPreviewBackendKind.Vulkan;

    public IShaderPreviewRenderer Create(ShaderPreviewScene scene)
    {
        ArgumentNullException.ThrowIfNull(scene);
        if (scene.HdrpLitPreview is { } preview)
            return new HdrpLitPreviewRenderer(preview, CreateDevice());
        if (scene.Operations.OfType<ShaderPreviewProgramOperation>().SelectMany(operation => operation.Stages)
            .Any(stage => stage.Bytecode.AsSpan().StartsWith("\x03\x02#\x07"u8)))
        {
            var requested = _getOverrideSetting()?.Trim();
            if (!string.IsNullOrEmpty(requested) && ParseBackendOverride(requested) != ShaderPreviewBackendKind.Vulkan)
                throw new NotSupportedException($"Native SPIR-V conflicts with {BackendOverrideEnvVar}={requested}.");
            var backend = _getBackends().SingleOrDefault(b => b.Kind == ShaderPreviewBackendKind.Vulkan);
            if (backend == null || !IsBackendAvailable(backend))
                throw new PlatformNotSupportedException("Native SPIR-V requires an available Vulkan device.");
            return new ShaderPreviewRenderer(scene, backend.CreateDevice());
        }
        return new ShaderPreviewRenderer(scene, CreateDevice());
    }

    internal IShaderPreviewDevice CreateDevice(long? preferredAdapterLuid = null)
    {
        if (!TrySelectBackend(out var selected, out string? failureReason))
        {
            throw new PlatformNotSupportedException(failureReason ??
                "No supported native shader preview backend is available on this host.");
        }

        return CreateSelectedDevice(selected, preferredAdapterLuid);
    }

    internal IShaderPreviewDevice? TryCreateDevice(long? preferredAdapterLuid = null) =>
        TryCreateDevice(out var device, out _, preferredAdapterLuid) ? device : null;

    internal bool TryCreateDevice(out IShaderPreviewDevice? device, out string? failureReason, long? preferredAdapterLuid = null)
    {
        if (!TrySelectBackend(out var selected, out failureReason))
        {
            device = null;
            return false;
        }

        try
        {
            device = CreateSelectedDevice(selected, preferredAdapterLuid);
            failureReason = null;
            return true;
        }
        catch (Exception ex) when (ex is PlatformNotSupportedException or NotSupportedException or InvalidOperationException or DllNotFoundException)
        {
            device = null;
            failureReason = ex.Message;
            return false;
        }
    }

    private static IShaderPreviewDevice CreateSelectedDevice(ShaderPreviewBackendRegistration selected, long? preferredAdapterLuid)
    {
        if (preferredAdapterLuid.HasValue
            && selected.Kind == ShaderPreviewBackendKind.Direct3D11
            && ReferenceEquals(selected, Direct3D11Registration))
        {
            return new D3D11PreviewDevice(preferredAdapterLuid);
        }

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
            if (!IsBackendAvailable(match))
            {
                selected = null!;
                failureReason = $"Requested shader preview backend '{match.DisplayName}' ({BackendOverrideEnvVar}={rawOverride}) is unavailable on this host.";
                return false;
            }

            selected = match;
            failureReason = null;
            return true;
        }

        ShaderPreviewBackendKind[] order = _isWindows()
            ? [ShaderPreviewBackendKind.Direct3D11, ShaderPreviewBackendKind.OpenGL, ShaderPreviewBackendKind.Vulkan, ShaderPreviewBackendKind.Direct3D12]
            : [ShaderPreviewBackendKind.OpenGL, ShaderPreviewBackendKind.Vulkan, ShaderPreviewBackendKind.Metal];

        foreach (var kind in order)
        {
            var candidate = backends.FirstOrDefault(item => item.Kind == kind);
            if (candidate != null && IsBackendAvailable(candidate))
            {
                selected = candidate;
                failureReason = null;
                return true;
            }
        }

        selected = null!;
        failureReason = _isWindows()
            ? "No supported Direct3D 11, OpenGL, Vulkan, or Direct3D 12 shader preview backend is available on this Windows host."
            : "No supported OpenGL, Vulkan, or Metal shader preview backend is available on this host.";
        return false;
    }

    private bool IsBackendAvailable(ShaderPreviewBackendRegistration registration) =>
        _availabilityCache.GetOrAdd(registration.Kind, _ =>
        {
            try
            {
                return registration.IsAvailable();
            }
            catch
            {
                return false;
            }
        });

    private static ShaderPreviewBackendKind? ParseBackendOverride(string value)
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

    private static IReadOnlyList<ShaderPreviewBackendRegistration> GetAllBuiltInBackends()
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

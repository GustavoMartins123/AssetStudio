using System.Collections.Generic;
using System.IO;
using AssetStudio.Avalonia.Services.OpenGl;
using AssetStudio.Avalonia.Services.Shaders.Caching;

namespace AssetStudio.Avalonia.Services.Shaders.Preparation;

// Owned by one inspector. Its single-flight gate serializes dispatches. Keep digests of the
// selected experiment, never the asset or the caller's buffers. Every submission is explicit.
internal sealed class ComputeValidation
{
    internal readonly record struct Experiment(string Program, string Kernel, uint Groups,
        uint Threads, int Slot, ShaderContentDigest Input);
    internal readonly record struct Device(ShaderPreviewBackendKind Backend, string Adapter,
        PreviewDeviceCapabilities Capabilities, string Generator);

    private Experiment? _experiment;
    private ShaderContentDigest? _reference;
    private readonly Dictionary<ShaderPreviewBackendKind, Device> _verified = new();

    internal static Device Identify(IShaderPreviewDevice device)
    {
        string adapter = device switch
        {
            OpenGlPreviewDevice gl => $"{gl.ContextCapabilities.Vendor}/{gl.ContextCapabilities.Renderer}/{gl.ContextCapabilities.VersionString}",
            D3D11PreviewDevice d3d => d3d.QueryDriverVersion() is { } driver
                ? $"{d3d.AdapterLuid:X}/{d3d.AdapterName}/{driver:X}" : string.Empty,
            D3D12PreviewDevice d3d12 => $"{d3d12.AdapterLuid:X}/{d3d12.AdapterName}/{d3d12.DriverVersion}/{d3d12.ShaderModel:X}",
            _ => device.BackendName
        };
        return new(device.BackendKind, adapter, device.Capabilities, ShaderInspectionService.GeneratorId);
    }

    internal Device? Allowed(Experiment request, ShaderPreviewBackendKind? backend) =>
        _experiment == request && backend is { } key && _verified.TryGetValue(key, out var device) ? device : null;

    internal void Invalidate(ShaderPreviewBackendKind backend) => _verified.Remove(backend);

    // A cancelled submission or incomplete readback cannot preserve a previous match.
    internal void BeginSubmission(Experiment request, Device device)
    {
        if (_experiment != request) return;
        if (device.Backend == ShaderPreviewBackendKind.Vulkan)
        {
            _reference = null;
            _verified.Clear();
        }
        else Invalidate(device.Backend);
    }

    internal void Observe(Experiment request, Device device, bool translated, ShaderContentDigest output)
    {
        if (device.Backend == ShaderPreviewBackendKind.Vulkan && !translated)
        {
            _experiment = request;
            _reference = output;
            _verified.Clear();
            return;
        }
        if (_experiment != request || _reference is not { } reference || !translated) return;
        if (!reference.Equals(output))
        {
            Invalidate(device.Backend);
            throw new InvalidDataException("Compute readback differs from the native Vulkan result for the same input.");
        }
        if (device.Adapter.Length != 0 && device.Backend is ShaderPreviewBackendKind.OpenGL or ShaderPreviewBackendKind.Direct3D11
            or ShaderPreviewBackendKind.Direct3D12)
            _verified[device.Backend] = device;
    }
}

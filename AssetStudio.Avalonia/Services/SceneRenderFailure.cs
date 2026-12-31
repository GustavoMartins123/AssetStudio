using System;
using System.IO;

namespace AssetStudio.Avalonia.Services;

internal static class SceneRenderFailure
{
    public static Exception? FindDeviceError(Exception error)
    {
        for (Exception? item = error; item != null; item = item.InnerException)
        {
            if (item is GpuMemoryAllocationException or OutOfMemoryException ||
                item.Data.Contains("Vulkan.Submission") || item.Data.Contains("D3D12.Submission"))
                return item;
            if (item is AggregateException { InnerExceptions.Count: > 1 } group)
            {
                foreach (var cause in group.InnerExceptions)
                    if (FindDeviceError(cause) is { } fatal) return fatal;
                return null;
            }
        }
        return null;
    }

    public static bool IsPassError(Exception error) =>
        error is InvalidDataException or NotSupportedException or InvalidOperationException
        && FindDeviceError(error) == null;

    public static string Describe(Exception error)
    {
        string operation = error.Data["RenderPass"] as string ?? "Scene";
        if (error.Data["Target.Format"] != null)
            operation += $" ({error.Data["Target.Format"]} {error.Data["Target.Width"]}x{error.Data["Target.Height"]})";
        if (error.Data["DepthNormals.Material"] is int material)
            operation += $" (material {material}, mesh {error.Data["DepthNormals.Mesh"]}, instances {error.Data["DepthNormals.Instances"]})";
        if (error.Data["DepthNormals.Target"] != null)
            operation += $" ({error.Data["DepthNormals.Target"]} {error.Data["DepthNormals.Width"]}x{error.Data["DepthNormals.Height"]})";
        if (error.Data["Upload.Required"] != null)
            operation += $" (upload {error.Data["Upload.Required"]} bytes, slot {error.Data["Upload.Slot"]})";
        if (error is GpuMemoryAllocationException allocation)
            return $"{operation} — {allocation.BackendName} {allocation.FailureKind}, {allocation.RequestedBytes} bytes. {error.Message}";
        return $"{operation} — {error.Message}";
    }
}

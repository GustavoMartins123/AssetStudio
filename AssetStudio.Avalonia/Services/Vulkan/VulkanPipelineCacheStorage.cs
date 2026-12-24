using System;
using System.IO;
using System.Threading;

namespace AssetStudio.Avalonia.Services.Vulkan;

internal static class VulkanPipelineCacheStorage
{
    private static readonly object WriteLock = new();

    // Only detached byte snapshots cross the worker boundary. Do not capture a disposed
    // context, GPU handles, compositor callbacks, or the caller's execution context.
    internal static void QueueWrite(byte[] snapshot, string path) =>
        ThreadPool.UnsafeQueueUserWorkItem(static state => WriteAtomically(state.Snapshot, state.Path),
            (Snapshot: snapshot, Path: path), preferLocal: false);

    internal static bool WriteAtomically(byte[] data, string targetPath)
    {
        string? tempPath = null;
        try
        {
            lock (WriteLock)
            {
                string? dir = Path.GetDirectoryName(targetPath);
                if (!string.IsNullOrWhiteSpace(dir))
                {
                    Directory.CreateDirectory(dir);
                }
                tempPath = $"{targetPath}.{Environment.ProcessId}.{Guid.NewGuid():N}.tmp";
                using (var stream = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    if (data.Length > 0)
                    {
                        stream.Write(data);
                    }
                    stream.Flush(flushToDisk: false);
                }
                File.Move(tempPath, targetPath, overwrite: true);
                tempPath = null;
                return true;
            }
        }
        catch (Exception ex)
        {
            Logger.Warning($"Failed to persist Vulkan pipeline cache to '{targetPath}': {DiagnosticExceptionClassifier.FormatCompactSummary(ex)}");
            if (!string.IsNullOrEmpty(tempPath))
            {
                try
                {
                    if (File.Exists(tempPath))
                    {
                        File.Delete(tempPath);
                    }
                }
                catch (Exception deleteEx)
                {
                    Logger.Warning($"Failed to clean up temporary Vulkan pipeline cache file '{tempPath}': {DiagnosticExceptionClassifier.FormatCompactSummary(deleteEx)}");
                }
            }
            return false;
        }
    }
}

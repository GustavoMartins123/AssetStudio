using System;
using System.Collections.Concurrent;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace AssetStudio.Avalonia.Services.Vulkan;

internal static class VulkanPipelineCacheStorage
{
    private static readonly object WriteLock = new();
    private static readonly ConcurrentDictionary<long, Task> InFlightWrites = new();
    private static long s_nextWriteId;

    // Only detached byte snapshots cross the worker boundary. Do not capture a disposed
    // context, GPU handles, compositor callbacks, or the caller's execution context.
    internal static void QueueWrite(byte[] snapshot, string path)
    {
        long id = Interlocked.Increment(ref s_nextWriteId);
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        InFlightWrites[id] = completion.Task;
        ThreadPool.UnsafeQueueUserWorkItem(
            static state =>
            {
                try
                {
                    WriteAtomically(state.Snapshot, state.Path);
                }
                finally
                {
                    InFlightWrites.TryRemove(state.Id, out _);
                    state.Completion.TrySetResult();
                }
            },
            (Id: id, Snapshot: snapshot, Path: path, Completion: completion),
            preferLocal: false);
    }

    internal static void FlushPendingWrites()
    {
        while (!InFlightWrites.IsEmpty)
        {
            Task[] pending = [.. InFlightWrites.Values];
            if (pending.Length == 0)
            {
                return;
            }

            try
            {
                Task.WhenAll(pending).GetAwaiter().GetResult();
            }
            catch (Exception ex)
            {
                Logger.Warning($"Failed awaiting pending Vulkan pipeline cache write(s): {DiagnosticExceptionClassifier.FormatCompactSummary(ex)}");
            }
        }
    }

    internal static async Task FlushPendingWritesAsync(CancellationToken cancellationToken = default)
    {
        while (!InFlightWrites.IsEmpty)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Task[] pending = [.. InFlightWrites.Values];
            if (pending.Length == 0)
            {
                return;
            }

            try
            {
                await Task.WhenAll(pending).WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                Logger.Warning($"Failed awaiting pending Vulkan pipeline cache write(s): {DiagnosticExceptionClassifier.FormatCompactSummary(ex)}");
            }
        }
    }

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
                    stream.Flush(flushToDisk: true);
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

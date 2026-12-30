using System;
using System.Collections.Concurrent;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio.Avalonia.Services.Shaders.Caching;

namespace AssetStudio.Avalonia.Services.Vulkan;

internal static class VulkanPipelineCacheStorage
{
    private static readonly object WriteLock = new();
    private static readonly ConcurrentDictionary<long, Task> InFlightWrites = new();
    private static long s_nextWriteId;

    // Only detached byte snapshots cross the worker boundary. Do not capture a disposed
    // context, GPU handles, compositor callbacks, or the caller's execution context.
    internal static void QueueWrite(byte[] snapshot, string path, Action<bool>? onCompleted = null)
    {
        QueueDetachedAction(
            (Snapshot: snapshot, Path: path, OnCompleted: onCompleted),
            static state =>
            {
                bool succeeded = false;
                try
                {
                    succeeded = WriteAtomically(state.Snapshot, state.Path);
                }
                finally
                {
                    state.OnCompleted?.Invoke(succeeded);
                }
            });
    }

    internal static void QueueDiskCacheWrite(
        byte[] snapshot,
        PersistentShaderDiskCache diskCache,
        string blobName,
        ShaderContentDigest stampDigest,
        Action<bool>? onCompleted = null)
    {
        QueueDetachedAction(
            (Snapshot: snapshot, DiskCache: diskCache, BlobName: blobName, StampDigest: stampDigest, OnCompleted: onCompleted),
            static state =>
            {
                bool succeeded = false;
                try
                {
                    succeeded = state.DiskCache.WriteNamedBlobSynchronous(
                        state.BlobName,
                        state.StampDigest,
                        state.Snapshot,
                        ShaderDiskArtifactKind.VulkanPipelineCache);
                }
                catch (ObjectDisposedException)
                {
                }
                catch (Exception ex)
                {
                    Logger.Warning($"Failed to persist Vulkan pipeline cache blob '{state.BlobName}': {DiagnosticExceptionClassifier.FormatCompactSummary(ex)}");
                }
                finally
                {
                    state.OnCompleted?.Invoke(succeeded);
                }
            });
    }

    internal static void QueueDiskHubWrite(
        byte[] snapshot,
        IShaderArtifactShareHub diskHub,
        string blobName,
        ShaderContentDigest stampDigest,
        Action<bool>? onCompleted = null)
    {
        QueueDetachedAction(
            (Snapshot: snapshot, DiskHub: diskHub, BlobName: blobName, StampDigest: stampDigest, OnCompleted: onCompleted),
            static state =>
            {
                bool succeeded = false;
                try
                {
                    state.DiskHub.WriteNamedDiskBlobSynchronous(
                        state.BlobName,
                        state.StampDigest,
                        state.Snapshot);
                    succeeded = true;
                }
                catch (ObjectDisposedException)
                {
                }
                catch (Exception ex)
                {
                    Logger.Warning($"Failed to persist Vulkan pipeline cache hub blob '{state.BlobName}': {DiagnosticExceptionClassifier.FormatCompactSummary(ex)}");
                }
                finally
                {
                    state.OnCompleted?.Invoke(succeeded);
                }
            });
    }

    private static void QueueDetachedAction<TState>(TState state, Action<TState> work)
    {
        long id = Interlocked.Increment(ref s_nextWriteId);
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        InFlightWrites[id] = completion.Task;
        ThreadPool.UnsafeQueueUserWorkItem(
            static payload =>
            {
                try
                {
                    payload.Work(payload.State);
                }
                finally
                {
                    InFlightWrites.TryRemove(payload.Id, out _);
                    payload.Completion.TrySetResult();
                }
            },
            (Id: id, State: state, Work: work, Completion: completion),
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

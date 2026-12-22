#nullable enable
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;

namespace AssetStudio.Tests.LargeScaleBenchmarks
{
    public sealed class ScopedBenchmarkWorkspace : IDisposable, IAsyncDisposable
    {
        private static readonly ConcurrentDictionary<string, byte> ActiveDirectories =
            new(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

        private static readonly int[] DeleteBackoffMs = { 50, 100, 200, 400, 800, 1600 };
        private static int s_hooksState;
        private static bool s_processExitHooked;
        private static bool s_cancelKeyPressHooked;

        private readonly object _resourceLock = new();
        private readonly List<IDisposable> _trackedResources = new();
        private int _disposed;

        public string Root { get; }

        public ScopedBenchmarkWorkspace(string? baseDirectory = null, string prefix = "assetstudio-ls-bench")
        {
            EnsureEmergencyHooksRegistered();

            string safePrefix = string.IsNullOrWhiteSpace(prefix) ? "assetstudio-ls-bench" : prefix.Trim();
            string resolvedBase = string.IsNullOrWhiteSpace(baseDirectory)
                ? Path.GetTempPath()
                : Path.GetFullPath(baseDirectory);

            Directory.CreateDirectory(resolvedBase);
            Root = Path.GetFullPath(Path.Combine(resolvedBase, $"{safePrefix}-{Guid.NewGuid():N}"));
            Directory.CreateDirectory(Root);
            RegisterDirectoryForEmergencyCleanup(Root);
        }

        public string CreateSubdirectory(params string[] relativeSegments)
        {
            ThrowIfDisposed();
            string path = GetPath(relativeSegments);
            Directory.CreateDirectory(path);
            return path;
        }

        public string GetPath(params string[] relativeSegments)
        {
            ArgumentNullException.ThrowIfNull(relativeSegments);
            string combined = Root;
            foreach (string segment in relativeSegments)
            {
                if (string.IsNullOrWhiteSpace(segment))
                {
                    continue;
                }

                combined = Path.Combine(combined, segment);
            }

            string fullPath = Path.GetFullPath(combined);
            EnsureWithinRoot(fullPath);
            return fullPath;
        }

        public void Track(IDisposable resource)
        {
            ArgumentNullException.ThrowIfNull(resource);
            bool alreadyDisposed;
            lock (_resourceLock)
            {
                alreadyDisposed = Volatile.Read(ref _disposed) != 0;
                if (!alreadyDisposed)
                {
                    _trackedResources.Add(resource);
                }
            }

            if (alreadyDisposed)
            {
                resource.Dispose();
                throw new ObjectDisposedException(nameof(ScopedBenchmarkWorkspace));
            }
        }

        public void ThrowIfCancellationRequested(CancellationToken cancellationToken)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                Dispose();
                cancellationToken.ThrowIfCancellationRequested();
            }
        }

        public static void RegisterDirectoryForEmergencyCleanup(string path)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                return;
            }

            EnsureEmergencyHooksRegistered();
            ActiveDirectories[Path.GetFullPath(path)] = 0;
        }

        public static void UnregisterDirectory(string path)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                return;
            }

            ActiveDirectories.TryRemove(Path.GetFullPath(path), out _);
        }

        public static void ThrowIfCancellationRequestedAndCleanup(CancellationToken cancellationToken)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                CleanupAllRegisteredDirectories();
                cancellationToken.ThrowIfCancellationRequested();
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            IDisposable[] snapshot;
            lock (_resourceLock)
            {
                snapshot = _trackedResources.ToArray();
                _trackedResources.Clear();
            }

            for (int i = snapshot.Length - 1; i >= 0; i--)
            {
                try
                {
                    snapshot[i].Dispose();
                }
                catch
                {
                }
            }

            ClearSqlitePoolsSafely();

            if (TryDeleteDirectoryWithRetries(Root))
            {
                UnregisterDirectory(Root);
            }
        }

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }

        private void ThrowIfDisposed()
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                throw new ObjectDisposedException(nameof(ScopedBenchmarkWorkspace));
            }
        }

        private void EnsureWithinRoot(string fullPath)
        {
            StringComparison comparison = OperatingSystem.IsWindows()
                ? StringComparison.OrdinalIgnoreCase
                : StringComparison.Ordinal;

            string rootWithSeparator = Root.EndsWith(Path.DirectorySeparatorChar)
                ? Root
                : Root + Path.DirectorySeparatorChar;

            if (!string.Equals(fullPath, Root, comparison) &&
                !fullPath.StartsWith(rootWithSeparator, comparison))
            {
                throw new InvalidOperationException($"Path '{fullPath}' escapes workspace root '{Root}'.");
            }
        }

        private static void EnsureEmergencyHooksRegistered()
        {
            if (Volatile.Read(ref s_hooksState) == 2)
            {
                return;
            }

            var spinner = new SpinWait();
            while (true)
            {
                int state = Interlocked.CompareExchange(ref s_hooksState, 1, 0);
                if (state == 2)
                {
                    return;
                }

                if (state == 0)
                {
                    try
                    {
                        if (!s_processExitHooked)
                        {
                            AppDomain.CurrentDomain.ProcessExit += OnProcessExit;
                            s_processExitHooked = true;
                        }

                        if (!s_cancelKeyPressHooked)
                        {
                            Console.CancelKeyPress += OnCancelKeyPress;
                            s_cancelKeyPressHooked = true;
                        }

                        Volatile.Write(ref s_hooksState, 2);
                        return;
                    }
                    catch
                    {
                        Volatile.Write(ref s_hooksState, 0);
                        throw;
                    }
                }

                spinner.SpinOnce();
            }
        }

        private static void OnProcessExit(object? sender, EventArgs e)
        {
            CleanupAllRegisteredDirectories(maxRetries: 1);
        }

        private static void OnCancelKeyPress(object? sender, ConsoleCancelEventArgs e)
        {
            CleanupAllRegisteredDirectories();
        }

        private static void CleanupAllRegisteredDirectories(int maxRetries = -1)
        {
            ClearSqlitePoolsSafely();

            foreach (string path in ActiveDirectories.Keys)
            {
                if (TryDeleteDirectoryWithRetries(path, maxRetries))
                {
                    ActiveDirectories.TryRemove(path, out _);
                }
            }
        }

        private static void ClearSqlitePoolsSafely()
        {
            try
            {
                SqliteConnection.ClearAllPools();
            }
            catch
            {
            }
        }

        private static bool TryDeleteDirectoryWithRetries(string path, int maxRetries = -1)
        {
            if (string.IsNullOrWhiteSpace(path) || !Directory.Exists(path))
            {
                return true;
            }

            int retryLimit = maxRetries >= 0
                ? Math.Min(maxRetries, DeleteBackoffMs.Length)
                : DeleteBackoffMs.Length;

            for (int attempt = 0; attempt <= retryLimit; attempt++)
            {
                try
                {
                    ClearReadOnlyAttributes(path);
                    Directory.Delete(path, recursive: true);
                    return true;
                }
                catch (DirectoryNotFoundException)
                {
                    return true;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    if (attempt >= retryLimit)
                    {
                        return false;
                    }

                    Thread.Sleep(DeleteBackoffMs[attempt]);
                }
            }

            return !Directory.Exists(path);
        }

        private static void ClearReadOnlyAttributes(string rootDir)
        {
            try
            {
                var options = new EnumerationOptions
                {
                    RecurseSubdirectories = true,
                    IgnoreInaccessible = true,
                    AttributesToSkip = 0
                };

                foreach (string entry in Directory.EnumerateFileSystemEntries(rootDir, "*", options))
                {
                    try
                    {
                        var attrs = File.GetAttributes(entry);
                        if ((attrs & FileAttributes.ReadOnly) != 0)
                        {
                            File.SetAttributes(entry, attrs & ~FileAttributes.ReadOnly);
                        }
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }
    }
}

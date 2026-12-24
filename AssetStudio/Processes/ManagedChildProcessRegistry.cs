#nullable enable
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Threading;

namespace AssetStudio.Processes
{
    public static class ManagedChildProcessRegistry
    {
        private static readonly object s_gate = new();
        private static readonly List<TrackedEntry> s_entries = new();
        private static int s_exitHooked;

        public static int ActiveCount
        {
            get
            {
                lock (s_gate)
                {
                    PruneExitedLocked();
                    return s_entries.Count;
                }
            }
        }

        public static IDisposable Register(Process process)
        {
            ArgumentNullException.ThrowIfNull(process);
            EnsureProcessExitHook();

            var entry = new TrackedEntry(process);
            lock (s_gate)
            {
                PruneExitedLocked();
                s_entries.Add(entry);
            }

            return entry;
        }

        public static void KillAll()
        {
            TrackedEntry[] snapshot;
            lock (s_gate)
            {
                if (s_entries.Count == 0)
                {
                    return;
                }

                snapshot = s_entries.ToArray();
                s_entries.Clear();
            }

            for (int i = 0; i < snapshot.Length; i++)
            {
                Process? process = snapshot[i].DetachProcess();
                if (process == null)
                {
                    continue;
                }

                try
                {
                    if (!process.HasExited)
                    {
                        process.Kill(entireProcessTree: true);
                    }
                }
                catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or ObjectDisposedException or NotSupportedException)
                {
                }
            }
        }

        private static void EnsureProcessExitHook()
        {
            if (Interlocked.CompareExchange(ref s_exitHooked, 1, 0) == 0)
            {
                AppDomain.CurrentDomain.ProcessExit += OnProcessExit;
            }
        }

        private static void OnProcessExit(object? sender, EventArgs e)
        {
            KillAll();
        }

        private static void PruneExitedLocked()
        {
            for (int i = s_entries.Count - 1; i >= 0; i--)
            {
                if (!s_entries[i].IsRunning())
                {
                    s_entries[i].DetachProcess();
                    s_entries.RemoveAt(i);
                }
            }
        }

        private static void Unregister(TrackedEntry entry)
        {
            lock (s_gate)
            {
                s_entries.Remove(entry);
            }
        }

        private sealed class TrackedEntry : IDisposable
        {
            private Process? _process;

            public TrackedEntry(Process process)
            {
                _process = process;
            }

            public bool IsRunning()
            {
                Process? process = Volatile.Read(ref _process);
                if (process == null)
                {
                    return false;
                }

                try
                {
                    return !process.HasExited;
                }
                catch (Win32Exception)
                {
                    return true;
                }
                catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException)
                {
                    return false;
                }
            }

            public Process? DetachProcess()
            {
                return Interlocked.Exchange(ref _process, null);
            }

            public void Dispose()
            {
                if (DetachProcess() != null)
                {
                    Unregister(this);
                }
            }
        }
    }
}

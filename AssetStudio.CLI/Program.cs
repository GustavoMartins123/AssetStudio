using System;
using System.Runtime.InteropServices;
using System.Threading;

namespace AssetStudio.CLI
{
    internal static class Program
    {
        private static int Main(string[] args)
        {
            using var cts = new CancellationTokenSource();
            int cancelPressCount = 0;

            void RequestCancel()
            {
                if (!cts.IsCancellationRequested)
                {
                    try
                    {
                        cts.Cancel();
                    }
                    catch (ObjectDisposedException)
                    {
                    }
                }
            }

            void OnCancelKeyPress(object? sender, ConsoleCancelEventArgs e)
            {
                int pressCount = Interlocked.Increment(ref cancelPressCount);
                if (pressCount == 1)
                {
                    e.Cancel = true;
                    RequestCancel();
                }
                else
                {
                    e.Cancel = false;
                    AssetStudio.Processes.ManagedChildProcessRegistry.KillAll();
                }
            }

            void OnProcessExit(object? sender, EventArgs e)
            {
                RequestCancel();
                AssetStudio.Processes.ManagedChildProcessRegistry.KillAll();
            }

            PosixSignalRegistration? sigTermRegistration = null;
            try
            {
                sigTermRegistration = PosixSignalRegistration.Create(PosixSignal.SIGTERM, context =>
                {
                    context.Cancel = true;
                    RequestCancel();
                });
            }
            catch (PlatformNotSupportedException)
            {
                // Platforms without POSIX signal support still cancel via Console.CancelKeyPress.
            }

            Console.CancelKeyPress += OnCancelKeyPress;
            AppDomain.CurrentDomain.ProcessExit += OnProcessExit;
            try
            {
                return CliRunner.Run(args, Console.Out, Console.Error, cts.Token);
            }
            catch (OperationCanceledException)
            {
                Console.Error.WriteLine("Operation cancelled.");
                return (int)CliExitCode.Cancelled;
            }
            finally
            {
                AppDomain.CurrentDomain.ProcessExit -= OnProcessExit;
                Console.CancelKeyPress -= OnCancelKeyPress;
                sigTermRegistration?.Dispose();
            }
        }
    }
}

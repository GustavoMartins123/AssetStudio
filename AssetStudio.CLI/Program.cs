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
                if (!cts.IsCancellationRequested)
                {
                    e.Cancel = true;
                    RequestCancel();
                }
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
                Console.CancelKeyPress -= OnCancelKeyPress;
                sigTermRegistration?.Dispose();
            }
        }
    }
}

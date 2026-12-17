using System;
using System.Diagnostics;
using System.Threading;
using AssetStudio.Fuzzing.Targets;

namespace AssetStudio.Fuzzing.Engine
{
    /// <summary>
    /// Runs one input against one target on the calling thread with allocation tracking and a cooperative watchdog.
    /// A hung iteration cannot be aborted in .NET, so the watchdog persists the in-flight input and terminates the
    /// worker process (the supervisor records the hang and restarts a fresh worker).
    /// </summary>
    public sealed class Executor : IDisposable
    {
        private readonly FuzzContext context;
        private readonly long allocationBudgetBytes;
        private readonly int allocationBudgetPerInputByte;
        private readonly Thread? watchdog;
        private readonly Action<string, byte[], double>? onHang;
        private readonly int timeoutMs;
        private volatile bool disposed;
        private long iterationStartTicks;
        private string? inflightTarget;
        private byte[]? inflightInput;

        public Executor(FuzzContext context, int timeoutMs, long allocationBudgetBytes, int allocationBudgetPerInputByte, Action<string, byte[], double>? onHang)
        {
            this.context = context;
            this.timeoutMs = timeoutMs;
            this.allocationBudgetBytes = allocationBudgetBytes;
            this.allocationBudgetPerInputByte = allocationBudgetPerInputByte;
            this.onHang = onHang;
            if (onHang != null && timeoutMs > 0)
            {
                watchdog = new Thread(WatchdogLoop) { IsBackground = true, Name = "fuzz-watchdog" };
                watchdog.Start();
            }
        }

        public ExecutionResult Run(IFuzzTarget target, byte[] input)
        {
            inflightTarget = target.Name;
            inflightInput = input;
            long allocBefore = GC.GetTotalAllocatedBytes(precise: false);
            var sw = Stopwatch.StartNew();
            Interlocked.Exchange(ref iterationStartTicks, Stopwatch.GetTimestamp());
            OutcomeKind kind;
            Exception? exception = null;
            string feedback;
            try
            {
                feedback = target.Execute(input, context);
                kind = OutcomeKind.Ok;
            }
            catch (Exception ex) when (ExceptionPolicy.IsOutOfMemory(ex))
            {
                kind = OutcomeKind.OutOfMemory;
                exception = ex;
                feedback = "oom";
            }
            catch (Exception ex) when (ExceptionPolicy.IsControlled(ex))
            {
                kind = OutcomeKind.Rejected;
                exception = ex;
                feedback = "rejected:" + ExceptionPolicy.Unwrap(ex).GetType().Name + ":" + TopFrame(ex);
            }
            catch (Exception ex)
            {
                kind = OutcomeKind.Crash;
                exception = ex;
                feedback = "crash:" + ExceptionPolicy.Unwrap(ex).GetType().Name;
            }
            finally
            {
                Interlocked.Exchange(ref iterationStartTicks, 0);
            }
            sw.Stop();
            long allocated = GC.GetTotalAllocatedBytes(precise: false) - allocBefore;

            long budget = Math.Max(allocationBudgetBytes, (long)input.Length * allocationBudgetPerInputByte);
            string? detail = null;
            if (kind is OutcomeKind.Ok or OutcomeKind.Rejected && allocationBudgetBytes > 0 && allocated > budget)
            {
                detail = $"allocated {allocated:N0} bytes for a {input.Length:N0}-byte input (budget {budget:N0})";
                kind = OutcomeKind.AllocationSpike;
            }
            else if (kind is OutcomeKind.Ok or OutcomeKind.Rejected && timeoutMs > 0 && sw.Elapsed.TotalMilliseconds > timeoutMs)
            {
                // Slow but finished (watchdog disabled, e.g. replay/minimize): still a hang-class finding.
                detail = $"iteration took {sw.Elapsed.TotalMilliseconds:N0} ms (timeout {timeoutMs} ms)";
                kind = OutcomeKind.Hang;
            }

            return new ExecutionResult
            {
                Kind = kind,
                Exception = exception,
                ElapsedMs = sw.Elapsed.TotalMilliseconds,
                AllocatedBytes = allocated,
                Feedback = target.Name + ":" + feedback,
                Detail = detail
            };
        }

        private static string TopFrame(Exception ex)
        {
            var frames = new StackTrace(ExceptionPolicy.Unwrap(ex), false).GetFrames();
            foreach (var frame in frames ?? Array.Empty<StackFrame>())
            {
                var method = frame.GetMethod();
                if (method?.DeclaringType?.FullName is { } name && name.StartsWith("AssetStudio", StringComparison.Ordinal) && !name.StartsWith("AssetStudio.Fuzzing", StringComparison.Ordinal))
                {
                    return method.DeclaringType.Name + "." + method.Name;
                }
            }
            return "?";
        }

        private void WatchdogLoop()
        {
            while (!disposed)
            {
                Thread.Sleep(Math.Clamp(timeoutMs / 10, 20, 500));
                long start = Interlocked.Read(ref iterationStartTicks);
                if (start == 0)
                {
                    continue;
                }
                double elapsedMs = (Stopwatch.GetTimestamp() - start) * 1000.0 / Stopwatch.Frequency;
                if (elapsedMs > timeoutMs * 3 && inflightInput != null && inflightTarget != null)
                {
                    onHang!(inflightTarget, inflightInput, elapsedMs);
                    return;
                }
            }
        }

        public void Dispose()
        {
            disposed = true;
        }
    }
}

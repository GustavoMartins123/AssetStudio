using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace AssetStudio.Fuzzing.Engine
{
    public enum OutcomeKind
    {
        /// <summary>The input was parsed (fully or partially) without any exception.</summary>
        Ok,
        /// <summary>The parser rejected malformed input with a documented, controlled exception type.</summary>
        Rejected,
        /// <summary>An unexpected exception escaped the parser (NullReference, IndexOutOfRange, Overflow, ...).</summary>
        Crash,
        /// <summary>The managed heap hit the configured hard limit or the parser threw OutOfMemoryException.</summary>
        OutOfMemory,
        /// <summary>A single iteration allocated far more than its input can justify (DoS / amplification).</summary>
        AllocationSpike,
        /// <summary>A single iteration exceeded the per-iteration timeout (infinite loop / quadratic blowup).</summary>
        Hang,
        /// <summary>The worker process died (stack overflow, native fault, fail-fast).</summary>
        ProcessCrash
    }

    public static class OutcomeKindExtensions
    {
        public static bool IsFinding(this OutcomeKind kind) =>
            kind is OutcomeKind.Crash or OutcomeKind.OutOfMemory or OutcomeKind.AllocationSpike or OutcomeKind.Hang or OutcomeKind.ProcessCrash;

        public static string ArtifactPrefix(this OutcomeKind kind) => kind switch
        {
            OutcomeKind.Crash => "crash",
            OutcomeKind.OutOfMemory => "oom",
            OutcomeKind.AllocationSpike => "alloc",
            OutcomeKind.Hang => "timeout",
            OutcomeKind.ProcessCrash => "fatal",
            _ => "input"
        };
    }

    /// <summary>
    /// Classifies exceptions escaping a fuzz target. Malformed input must surface as one of the documented
    /// controlled exception types; anything else is a robustness bug worth a reproducer.
    /// </summary>
    public static class ExceptionPolicy
    {
        public static bool IsControlled(Exception ex)
        {
            ex = Unwrap(ex);
            return ex switch
            {
                // IOException covers EndOfStreamException, ExternalResourceLimitException and adapter errors.
                InvalidDataException or IOException or FormatException or NotSupportedException => true,
                // Cryptographic and filesystem access denials are expected fail-closed rejections on tampered/protected inputs.
                CryptographicException or UnauthorizedAccessException => true,
                // Exact ArgumentException (never ArgumentOutOfRangeException or ArgumentNullException) covers fail-closed validation guards.
                ArgumentException ae when ae.GetType() == typeof(ArgumentException) => true,
                // System.Text.Json input errors are the documented failure mode of the JSON schema / catalog loaders.
                JsonException => true,
                // Explicit memory-budget refusals are a controlled rejection, not an OOM.
                MemoryPressureException => true,
                // The BinaryReaderExtensions/EndianSpanReader array-length guards deliberately throw OverflowException for
                // negative or oversized counts (asserted by AssetLoadingSafeguardsTests). Arithmetic overflows anywhere
                // else (checked math, new T[negative]) remain findings.
                OverflowException oe when IsArrayLengthGuard(oe) => true,
                // Callers that pass a bad path/arg into a harness helper are harness bugs, not parser bugs: handled separately.
                OperationCanceledException => true,
                _ => false
            };
        }

        private static bool IsArrayLengthGuard(OverflowException ex)
        {
            var declaring = ex.TargetSite?.DeclaringType?.FullName;
            return declaring is "AssetStudio.BinaryReaderExtensions" or "AssetStudio.EndianSpanReader"
                && ex.Message.StartsWith("Invalid array length", StringComparison.Ordinal);
        }

        public static bool IsOutOfMemory(Exception ex)
        {
            ex = Unwrap(ex);
            return ex is OutOfMemoryException or InsufficientMemoryException;
        }

        public static Exception Unwrap(Exception ex)
        {
            while (true)
            {
                switch (ex)
                {
                    case AggregateException { InnerExceptions.Count: 1 } agg:
                        ex = agg.InnerExceptions[0];
                        continue;
                    case System.Reflection.TargetInvocationException { InnerException: not null } tie:
                        ex = tie.InnerException!;
                        continue;
                    case TypeInitializationException { InnerException: not null } tie2 when tie2.TypeName.StartsWith("AssetStudio", StringComparison.Ordinal):
                        ex = tie2.InnerException!;
                        continue;
                    default:
                        return ex;
                }
            }
        }

        /// <summary>
        /// Stable bucket signature: exception type + the first few AssetStudio frames (method names only, no line
        /// numbers) so the same bug found through different inputs deduplicates into one artifact.
        /// </summary>
        public static string Signature(string target, OutcomeKind kind, Exception? ex)
        {
            if (ex == null)
            {
                return $"{target}|{kind}";
            }

            ex = Unwrap(ex);
            var frames = new StackTrace(ex, fNeedFileInfo: false).GetFrames() ?? Array.Empty<StackFrame>();
            var interesting = frames
                .Select(f => f.GetMethod())
                .Where(m => m?.DeclaringType != null)
                .Select(m => m!.DeclaringType!.FullName + "." + m.Name)
                .Where(n => !n.StartsWith("AssetStudio.Fuzzing.", StringComparison.Ordinal))
                .Where(n => n.StartsWith("AssetStudio", StringComparison.Ordinal) || n.StartsWith("Smolv", StringComparison.Ordinal) ||
                            n.StartsWith("SevenZip", StringComparison.Ordinal) || n.StartsWith("Texture2DDecoder", StringComparison.Ordinal))
                .Take(3)
                .ToArray();
            if (interesting.Length == 0)
            {
                interesting = frames.Select(f => f.GetMethod()).Where(m => m?.DeclaringType != null)
                    .Select(m => m!.DeclaringType!.FullName + "." + m.Name).Take(2).ToArray();
            }

            return $"{target}|{kind}|{ex.GetType().FullName}|{string.Join(">", interesting)}";
        }

        public static string ShortHash(string text)
        {
            var hash = SHA256.HashData(Encoding.UTF8.GetBytes(text));
            return Convert.ToHexString(hash, 0, 6).ToLowerInvariant();
        }
    }

    /// <summary>Result of executing one input against one target.</summary>
    public sealed class ExecutionResult
    {
        public OutcomeKind Kind { get; init; }
        public Exception? Exception { get; init; }
        public double ElapsedMs { get; init; }
        public long AllocatedBytes { get; init; }
        /// <summary>Short behavioural fingerprint used as cheap feedback when no coverage instrumentation is present.</summary>
        public string Feedback { get; init; } = string.Empty;
        public string? Detail { get; init; }
    }
}

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using AssetStudio.Fuzzing.Targets;

namespace AssetStudio.Fuzzing.Engine
{
    /// <summary>In-memory corpus per target, seeded from Corpus/&lt;target&gt;/ and grown by behavioural novelty.</summary>
    public sealed class CorpusStore
    {
        private readonly Dictionary<string, List<byte[]>> entries = new(StringComparer.Ordinal);
        private readonly HashSet<string> seenFeedback = new(StringComparer.Ordinal);
        private readonly int maxEntriesPerTarget;
        private readonly string? growDirectory;

        public CorpusStore(int maxEntriesPerTarget, string? growDirectory)
        {
            this.maxEntriesPerTarget = maxEntriesPerTarget;
            this.growDirectory = growDirectory;
        }

        public int Count(string target) => entries.TryGetValue(target, out var list) ? list.Count : 0;

        public int UniqueBehaviours => seenFeedback.Count;

        public void Add(string target, byte[] data)
        {
            if (!entries.TryGetValue(target, out var list))
            {
                entries[target] = list = new List<byte[]>();
            }
            list.Add(data);
        }

        public void LoadDirectory(IFuzzTarget target, string corpusRoot)
        {
            string dir = Path.Combine(corpusRoot, target.Name);
            if (!Directory.Exists(dir))
            {
                return;
            }
            foreach (var file in Directory.EnumerateFiles(dir).OrderBy(f => f, StringComparer.Ordinal))
            {
                var info = new FileInfo(file);
                if (info.Length > 0 && info.Length <= target.Hints.MaxInputBytes && !info.Name.StartsWith('.'))
                {
                    Add(target.Name, File.ReadAllBytes(file));
                }
            }
        }

        public byte[] PickAt(string target, int index) => entries[target][index];

        public byte[] Pick(string target, FuzzRng rng)
        {
            var list = entries[target];
            // Bias towards recently discovered (novel) entries, AFL-style.
            if (list.Count > 8 && rng.Chance(40))
            {
                return list[list.Count - 1 - rng.Next(Math.Min(16, list.Count))];
            }
            return list[rng.Next(list.Count)];
        }

        /// <summary>FNV-1a: process-independent (string.GetHashCode is randomized and would break seed replay).</summary>
        private static uint StableHash(string s)
        {
            uint h = 2166136261;
            foreach (char c in s)
            {
                h = (h ^ c) * 16777619;
            }
            return h;
        }

        /// <summary>Records feedback; returns true (and keeps the input) when this behaviour has not been seen before.</summary>
        public bool ObserveNovelty(string target, string feedback, byte[] input)
        {
            if (!seenFeedback.Add(feedback))
            {
                return false;
            }
            var list = entries[target];
            if (list.Count < maxEntriesPerTarget)
            {
                list.Add(input);
            }
            else if (list.Count >= 2)
            {
                // Replace a non-seed slot in the second half so original seeds are never evicted.
                int half = list.Count / 2;
                list[half + (int)(StableHash(feedback) % (uint)(list.Count - half))] = input;
            }
            if (growDirectory != null)
            {
                string dir = Path.Combine(growDirectory, target);
                Directory.CreateDirectory(dir);
                File.WriteAllBytes(Path.Combine(dir, "novel-" + ExceptionPolicy.ShortHash(feedback) + ".bin"), input);
            }
            return true;
        }
    }

    public sealed class FindingRecord
    {
        public string Target { get; init; } = string.Empty;
        public string Kind { get; init; } = string.Empty;
        public string Signature { get; init; } = string.Empty;
        public string Bucket { get; init; } = string.Empty;
        public string ExceptionType { get; init; } = string.Empty;
        public string Message { get; init; } = string.Empty;
        public string? StackTrace { get; init; }
        public string? Detail { get; init; }
        public string ReproducerPath { get; init; } = string.Empty;
        public string? MinimizedPath { get; set; }
        public int InputLength { get; init; }
        public ulong CampaignSeed { get; init; }
        public long Iteration { get; init; }
        public string Mutation { get; init; } = string.Empty;
        public int Hits { get; set; } = 1;
    }

    /// <summary>Deduplicated crash/hang/OOM reproducers: artifacts/&lt;target&gt;/&lt;kind&gt;-&lt;bucket&gt;.bin + .json.</summary>
    public sealed class ArtifactStore
    {
        private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
        private readonly Dictionary<string, FindingRecord> bySignature = new(StringComparer.Ordinal);

        public ArtifactStore(string root)
        {
            Root = Path.GetFullPath(root);
            Directory.CreateDirectory(Root);
        }

        public string Root { get; }

        public IReadOnlyCollection<FindingRecord> Findings => bySignature.Values;

        public bool IsKnown(string signature) => bySignature.ContainsKey(signature);

        public FindingRecord? Record(string target, OutcomeKind kind, Exception? ex, string? detail, byte[] input, ulong seed, long iteration, string mutation)
        {
            string signature = ExceptionPolicy.Signature(target, kind, ex);
            if (bySignature.TryGetValue(signature, out var existing))
            {
                existing.Hits++;
                // Keep the smallest reproducer per bucket.
                if (input.Length < existing.InputLength)
                {
                    File.WriteAllBytes(existing.ReproducerPath, input);
                }
                return null;
            }

            string bucket = ExceptionPolicy.ShortHash(signature);
            string dir = Path.Combine(Root, target);
            Directory.CreateDirectory(dir);
            string path = Path.Combine(dir, $"{kind.ArtifactPrefix()}-{bucket}.bin");
            File.WriteAllBytes(path, input);
            var unwrapped = ex == null ? null : ExceptionPolicy.Unwrap(ex);
            var record = new FindingRecord
            {
                Target = target,
                Kind = kind.ToString(),
                Signature = signature,
                Bucket = bucket,
                ExceptionType = unwrapped?.GetType().FullName ?? kind.ToString(),
                Message = unwrapped?.Message ?? detail ?? string.Empty,
                StackTrace = unwrapped?.ToString(),
                Detail = detail,
                ReproducerPath = path,
                InputLength = input.Length,
                CampaignSeed = seed,
                Iteration = iteration,
                Mutation = mutation
            };
            bySignature[signature] = record;
            WriteSidecar(record);
            return record;
        }

        /// <summary>Imports a finding persisted by a worker process (process-level crash recovery / aggregation).</summary>
        public void Import(FindingRecord record)
        {
            if (bySignature.TryGetValue(record.Signature, out var existing))
            {
                existing.Hits += record.Hits;
                return;
            }
            bySignature[record.Signature] = record;
        }

        public void WriteSidecar(FindingRecord record)
        {
            File.WriteAllText(Path.ChangeExtension(record.ReproducerPath, ".json"), JsonSerializer.Serialize(record, JsonOptions));
        }

        public static FindingRecord? ReadSidecar(string jsonPath)
        {
            try
            {
                return JsonSerializer.Deserialize<FindingRecord>(File.ReadAllText(jsonPath));
            }
            catch (Exception ex) when (ex is IOException or JsonException)
            {
                return null;
            }
        }

        public static string Describe(FindingRecord r)
        {
            string line = $"[{r.Kind}] {r.Target} {r.ExceptionType}: {Truncate(r.Message, 160)} (hits={r.Hits}, bucket={r.Bucket}, input={r.InputLength}B)\n    reproducer: {r.MinimizedPath ?? r.ReproducerPath}";
            string frames = FormatTopStackFrames(r.StackTrace, 4);
            return frames.Length > 0 ? line + "\n" + frames : line;
        }

        public static string FormatTopStackFrames(string? stackTrace, int maxFrames)
        {
            if (string.IsNullOrWhiteSpace(stackTrace) || maxFrames <= 0)
            {
                return string.Empty;
            }

            var sb = new System.Text.StringBuilder();
            int count = 0;
            foreach (var rawLine in stackTrace.Split('\n'))
            {
                string trimmed = rawLine.Trim();
                if (!trimmed.StartsWith("at ", StringComparison.Ordinal))
                {
                    continue;
                }
                if (count > 0)
                {
                    sb.Append('\n');
                }
                sb.Append("    ").Append(Truncate(trimmed, 200));
                if (++count >= maxFrames)
                {
                    break;
                }
            }
            return sb.ToString();
        }

        private static string Truncate(string s, int max) => s.Length <= max ? s : s.Substring(0, max) + "…";
    }

    /// <summary>
    /// Delta-debugging minimizer: removes chunks (halving granularity) and zeroes bytes while the input still
    /// produces the same bucket signature.
    /// </summary>
    public static class Minimizer
    {
        public static byte[] Minimize(IFuzzTarget target, byte[] input, Executor executor, string expectedSignature, int maxExecutions, TimeSpan budget)
        {
            var deadline = DateTime.UtcNow + budget;
            int executions = 0;
            byte[] best = input;

            bool StillFails(byte[] candidate)
            {
                if (executions++ >= maxExecutions || DateTime.UtcNow > deadline)
                {
                    return false;
                }
                var result = executor.Run(target, candidate);
                return result.Kind.IsFinding() && ExceptionPolicy.Signature(target.Name, result.Kind, result.Exception) == expectedSignature;
            }

            for (int chunk = Math.Max(1, best.Length / 2); chunk >= 1 && executions < maxExecutions && DateTime.UtcNow < deadline; chunk /= 2)
            {
                bool progress = true;
                while (progress && executions < maxExecutions)
                {
                    progress = false;
                    for (int start = 0; start + chunk <= best.Length && executions < maxExecutions; start += chunk)
                    {
                        var candidate = new byte[best.Length - chunk];
                        Buffer.BlockCopy(best, 0, candidate, 0, start);
                        Buffer.BlockCopy(best, start + chunk, candidate, start, best.Length - start - chunk);
                        if (candidate.Length > 0 && StillFails(candidate))
                        {
                            best = candidate;
                            progress = true;
                            break;
                        }
                    }
                }
            }

            // Byte simplification pass: zero non-zero bytes where possible (makes reproducers easier to read).
            for (int i = 0; i < best.Length && executions < maxExecutions && DateTime.UtcNow < deadline; i++)
            {
                if (best[i] == 0)
                {
                    continue;
                }
                var candidate = (byte[])best.Clone();
                candidate[i] = 0;
                if (StillFails(candidate))
                {
                    best = candidate;
                }
            }
            return best;
        }

        public static string HexDump(byte[] data, int maxBytes = 512)
        {
            var sb = new StringBuilder();
            int len = Math.Min(data.Length, maxBytes);
            for (int i = 0; i < len; i += 16)
            {
                sb.Append(i.ToString("X6")).Append("  ");
                for (int j = 0; j < 16; j++)
                {
                    sb.Append(i + j < len ? data[i + j].ToString("X2") + " " : "   ");
                }
                sb.Append(' ');
                for (int j = 0; j < 16 && i + j < len; j++)
                {
                    char c = (char)data[i + j];
                    sb.Append(c >= 0x20 && c < 0x7F ? c : '.');
                }
                sb.AppendLine();
            }
            if (data.Length > maxBytes)
            {
                sb.AppendLine($"... ({data.Length - maxBytes} more bytes)");
            }
            return sb.ToString();
        }
    }
}

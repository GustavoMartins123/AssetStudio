using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using AssetStudio.Fuzzing.Targets;

namespace AssetStudio.Fuzzing.Engine
{
    public sealed class TargetStats
    {
        public long Iterations { get; set; }
        public long Ok { get; set; }
        public long Rejected { get; set; }
        public long Findings { get; set; }
        public long Generated { get; set; }
        public long Novel { get; set; }
        public double TotalMs { get; set; }
        public double MaxMs { get; set; }
        public long MaxAllocatedBytes { get; set; }

        public void Merge(TargetStats other)
        {
            Iterations += other.Iterations;
            Ok += other.Ok;
            Rejected += other.Rejected;
            Findings += other.Findings;
            Generated += other.Generated;
            Novel += other.Novel;
            TotalMs += other.TotalMs;
            MaxMs = Math.Max(MaxMs, other.MaxMs);
            MaxAllocatedBytes = Math.Max(MaxAllocatedBytes, other.MaxAllocatedBytes);
        }
    }

    /// <summary>JSON-lines event exchanged between worker and supervisor.</summary>
    public sealed class WorkerEvent
    {
        public string Event { get; set; } = "progress";
        public double ElapsedSeconds { get; set; }
        public Dictionary<string, TargetStats> PerTarget { get; set; } = new();
        public int UniqueBehaviours { get; set; }
        public string? Sidecar { get; set; }
        public string? Message { get; set; }

        public static readonly JsonSerializerOptions Json = new() { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };
    }

    /// <summary>The in-process fuzzing loop (used directly with --in-process and by supervised worker processes).</summary>
    public sealed class Campaign
    {
        public const string EventPrefix = "@@FUZZ ";

        private readonly FuzzOptions options;
        private readonly IReadOnlyList<IFuzzTarget> targets;
        private readonly Action<string> log;
        private readonly bool emitEvents;
        private readonly Dictionary<string, TargetStats> stats = new(StringComparer.Ordinal);
        private FileStream? inflight;

        public Campaign(FuzzOptions options, IReadOnlyList<IFuzzTarget> targets, Action<string> log, bool emitEvents)
        {
            this.options = options;
            this.targets = targets;
            this.log = log;
            this.emitEvents = emitEvents;
            Artifacts = new ArtifactStore(options.Artifacts);
            foreach (var t in targets) stats[t.Name] = new TargetStats();
        }

        public ArtifactStore Artifacts { get; }
        public IReadOnlyDictionary<string, TargetStats> Stats => stats;
        public int UniqueBehaviours { get; private set; }

        public static string InflightPath(string artifactsRoot, int workerId) =>
            Path.Combine(Path.GetFullPath(artifactsRoot), ".inflight", $"worker-{workerId}.bin");

        public int Run()
        {
            var rng = new FuzzRng(options.Seed);
            var mutator = new Mutator(rng);
            var corpus = new CorpusStore(maxEntriesPerTarget: 512, options.GrowCorpus);
            string? corpusRoot = options.Corpus ?? CorpusLocator.DefaultCorpusRoot();
            foreach (var t in targets)
            {
                if (corpusRoot != null) corpus.LoadDirectory(t, corpusRoot);
                foreach (var seed in t.BuiltinSeeds()) corpus.Add(t.Name, seed.Data);
            }

            if (options.Worker)
            {
                string path = InflightPath(options.Artifacts, options.WorkerId);
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                inflight = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete, 4096);
            }

            using var context = new FuzzContext();
            using var executor = new Executor(context, options.TimeoutMs, (long)options.AllocBudgetMb * 1024 * 1024, allocationBudgetPerInputByte: 4096, OnHang);
            using var minimizerExecutor = new Executor(context, options.TimeoutMs, (long)options.AllocBudgetMb * 1024 * 1024, 4096, onHang: null);

            var clock = Stopwatch.StartNew();
            var lastProgress = clock.Elapsed;
            long iteration = 0;
            int findingsThisRun = 0;
            string lastMutation = "seed";

            // Calibration: every corpus entry once, so seed regressions surface immediately.
            var queue = new Queue<(IFuzzTarget Target, byte[] Input)>();
            foreach (var t in targets)
            {
                for (int i = 0; i < corpus.Count(t.Name); i++) queue.Enqueue((t, corpus.PickAt(t.Name, i)));
            }

            while (true)
            {
                if (options.Iterations > 0 && iteration >= options.Iterations) break;
                if (options.Seconds > 0 && clock.Elapsed.TotalSeconds >= options.Seconds && queue.Count == 0) break;
                if (options.Seconds == 0 && options.Iterations == 0 && queue.Count == 0) break;

                IFuzzTarget target;
                byte[] input;
                bool generated = false;
                if (queue.Count > 0)
                {
                    (target, input) = queue.Dequeue();
                    lastMutation = "calibration";
                }
                else
                {
                    target = targets[(int)(iteration % targets.Count)];
                    byte[]? candidate = null;
                    if (rng.Chance(12))
                    {
                        try
                        {
                            // Generators reuse AssetStudio writers (TPK/JSON), which legitimately refuse some hostile trees.
                            candidate = target.Generate(rng);
                            generated = true;
                            lastMutation = "generate";
                        }
                        catch (Exception ex) when (ex is InvalidDataException or ArgumentException or NotSupportedException or FormatException)
                        {
                            candidate = null;
                        }
                    }
                    if (candidate == null)
                    {
                        var parent = corpus.Pick(target.Name, rng);
                        string tname = target.Name;
                        candidate = mutator.Mutate(parent, target.Hints, () => corpus.Pick(tname, rng), out lastMutation);
                    }
                    input = candidate;
                }

                RecordInflight(target.Name, input);
                var result = executor.Run(target, input);
                iteration++;

                var s = stats[target.Name];
                s.Iterations++;
                if (generated) s.Generated++;
                s.TotalMs += result.ElapsedMs;
                s.MaxMs = Math.Max(s.MaxMs, result.ElapsedMs);
                s.MaxAllocatedBytes = Math.Max(s.MaxAllocatedBytes, result.AllocatedBytes);

                if (result.Kind.IsFinding())
                {
                    s.Findings++;
                    var record = Artifacts.Record(target.Name, result.Kind, result.Exception, result.Detail, input, options.Seed, iteration, lastMutation);
                    if (record != null)
                    {
                        findingsThisRun++;
                        if (!options.NoMinimize && result.Kind is OutcomeKind.Crash or OutcomeKind.OutOfMemory)
                        {
                            var minimized = Minimizer.Minimize(target, input, minimizerExecutor, record.Signature, maxExecutions: 3000, TimeSpan.FromSeconds(20));
                            if (minimized.Length < input.Length)
                            {
                                record.MinimizedPath = Path.ChangeExtension(record.ReproducerPath, ".min.bin");
                                File.WriteAllBytes(record.MinimizedPath, minimized);
                                Artifacts.WriteSidecar(record);
                            }
                        }
                        log("NEW " + ArtifactStore.Describe(record));
                        Emit(new WorkerEvent { Event = "finding", Sidecar = Path.ChangeExtension(record.ReproducerPath, ".json"), ElapsedSeconds = clock.Elapsed.TotalSeconds });
                        if (options.StopOnFinding) break;
                    }
                }
                else
                {
                    if (result.Kind == OutcomeKind.Ok) s.Ok++; else s.Rejected++;
                    if (corpus.ObserveNovelty(target.Name, result.Feedback, input))
                    {
                        s.Novel++;
                    }
                }

                if ((clock.Elapsed - lastProgress).TotalSeconds >= (emitEvents ? 1.0 : 5.0))
                {
                    lastProgress = clock.Elapsed;
                    UniqueBehaviours = corpus.UniqueBehaviours;
                    ReportProgress(clock.Elapsed.TotalSeconds, "progress");
                }
            }

            UniqueBehaviours = corpus.UniqueBehaviours;
            ReportProgress(clock.Elapsed.TotalSeconds, "stats");
            inflight?.Dispose();
            if (options.Worker)
            {
                TryDelete(InflightPath(options.Artifacts, options.WorkerId));
            }
            return findingsThisRun > 0 ? 1 : 0;
        }

        private void RecordInflight(string target, byte[] input)
        {
            if (inflight == null)
            {
                return;
            }
            var header = Encoding.ASCII.GetBytes(target + "\n");
            inflight.Position = 0;
            inflight.Write(header);
            inflight.Write(input);
            inflight.SetLength(header.Length + input.Length);
            inflight.Flush(flushToDisk: false);
        }

        private void OnHang(string target, byte[] input, double elapsedMs)
        {
            var record = Artifacts.Record(target, OutcomeKind.Hang, null,
                $"iteration still running after {elapsedMs:N0} ms (timeout {options.TimeoutMs} ms)", input, options.Seed, -1, "hang");
            if (record != null)
            {
                log("NEW " + ArtifactStore.Describe(record));
                Emit(new WorkerEvent { Event = "finding", Sidecar = Path.ChangeExtension(record.ReproducerPath, ".json") });
            }
            stats[target].Findings++;
            ReportProgress(0, "stats");
            Console.Out.Flush();
            Environment.Exit(Program.ExitHang);
        }

        private void ReportProgress(double elapsedSeconds, string kind)
        {
            if (emitEvents)
            {
                Emit(new WorkerEvent
                {
                    Event = kind,
                    ElapsedSeconds = elapsedSeconds,
                    PerTarget = stats.ToDictionary(k => k.Key, v => v.Value),
                    UniqueBehaviours = UniqueBehaviours
                });
            }
            else if (!options.Quiet)
            {
                long total = stats.Values.Sum(v => v.Iterations);
                log($"[{elapsedSeconds,6:F1}s] execs={total:N0} ({(elapsedSeconds > 0 ? total / elapsedSeconds : 0):N0}/s) behaviours={UniqueBehaviours} findings={Artifacts.Findings.Count} " +
                    string.Join(" ", stats.Select(kv => $"{kv.Key}={kv.Value.Iterations:N0}")));
            }
        }

        private void Emit(WorkerEvent e)
        {
            if (!emitEvents)
            {
                return;
            }
            Console.Out.WriteLine(EventPrefix + JsonSerializer.Serialize(e, WorkerEvent.Json));
            Console.Out.Flush();
        }

        private static void TryDelete(string path)
        {
            try { File.Delete(path); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    public static class CorpusLocator
    {
        /// <summary>Finds tools/AssetStudio.Fuzzing/Corpus by walking up from the binary and the working directory.</summary>
        public static string? DefaultCorpusRoot()
        {
            foreach (var start in new[] { AppContext.BaseDirectory, Directory.GetCurrentDirectory() })
            {
                var dir = new DirectoryInfo(start);
                while (dir != null)
                {
                    string candidate = Path.Combine(dir.FullName, "tools", "AssetStudio.Fuzzing", "Corpus");
                    if (Directory.Exists(candidate)) return candidate;
                    candidate = Path.Combine(dir.FullName, "Corpus");
                    if (Directory.Exists(candidate) && File.Exists(Path.Combine(dir.FullName, "AssetStudio.Fuzzing.csproj"))) return candidate;
                    dir = dir.Parent;
                }
            }
            return null;
        }

        public static string? RepositoryRoot()
        {
            foreach (var start in new[] { AppContext.BaseDirectory, Directory.GetCurrentDirectory() })
            {
                var dir = new DirectoryInfo(start);
                while (dir != null)
                {
                    if (File.Exists(Path.Combine(dir.FullName, "AssetStudio.sln"))) return dir.FullName;
                    dir = dir.Parent;
                }
            }
            return null;
        }
    }
}

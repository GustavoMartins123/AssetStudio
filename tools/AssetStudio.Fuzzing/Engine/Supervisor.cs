using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using AssetStudio.Fuzzing.Targets;

namespace AssetStudio.Fuzzing.Engine
{
    /// <summary>
    /// Runs the campaign in child worker processes with a managed heap hard limit, watches them for hangs and RSS
    /// blowups, recovers the in-flight input when a worker dies (stack overflow, fail-fast, native crash, OOM kill)
    /// and restarts with a derived seed until the time / iteration budget is spent.
    /// </summary>
    public sealed class Supervisor
    {
        private readonly FuzzOptions options;
        private readonly IReadOnlyList<IFuzzTarget> targets;
        private readonly ArtifactStore artifacts;
        private readonly Dictionary<string, TargetStats> totals = new(StringComparer.Ordinal);
        private int uniqueBehaviours;

        public Supervisor(FuzzOptions options, IReadOnlyList<IFuzzTarget> targets)
        {
            this.options = options;
            this.targets = targets;
            artifacts = new ArtifactStore(options.Artifacts);
            foreach (var t in targets) totals[t.Name] = new TargetStats();
        }

        public int Run()
        {
            var clock = Stopwatch.StartNew();
            int restarts = 0;
            long iterationsDone = 0;
            bool stop = false;
            Log($"supervisor: targets={string.Join(",", targets.Select(t => t.Name))} seed=0x{options.Seed:X16} seconds={options.Seconds} iterations={options.Iterations} max-memory={options.MaxMemoryMb}MB timeout={options.TimeoutMs}ms artifacts={artifacts.Root}");

            while (!stop)
            {
                int remainingSeconds = options.Seconds > 0 ? Math.Max(0, options.Seconds - (int)clock.Elapsed.TotalSeconds) : 0;
                long remainingIterations = options.Iterations > 0 ? Math.Max(0, options.Iterations - iterationsDone) : 0;
                if ((options.Seconds > 0 && remainingSeconds == 0 && restarts > 0) || (options.Iterations > 0 && remainingIterations == 0))
                {
                    break;
                }

                ulong seed = restarts == 0 ? options.Seed : options.Seed ^ (0x9E3779B97F4A7C15UL * (ulong)restarts);
                var outcome = RunWorker(seed, Math.Max(remainingSeconds, options.Seconds > 0 ? 1 : 0), remainingIterations, restarts);
                iterationsDone += outcome.Iterations;
                foreach (var (name, s) in outcome.Stats)
                {
                    if (totals.TryGetValue(name, out var total)) total.Merge(s);
                }
                uniqueBehaviours += outcome.UniqueBehaviours;

                if (outcome.Completed)
                {
                    break;
                }
                restarts++;
                if (options.StopOnFinding && artifacts.Findings.Count > 0)
                {
                    stop = true;
                }
                if (restarts > 200)
                {
                    Log("supervisor: too many worker restarts, giving up");
                    break;
                }
            }

            var summary = new CampaignSummary(options, targets.Select(t => t.Name).ToArray(), totals, artifacts.Findings.ToList(), clock.Elapsed, restarts, uniqueBehaviours);
            summary.Write(options.SummaryPath ?? Path.Combine(artifacts.Root, "summary.json"));
            Console.WriteLine(summary.ToConsoleText());
            return artifacts.Findings.Count > 0 ? Program.ExitFindings : Program.ExitOk;
        }

        private sealed class WorkerOutcome
        {
            public bool Completed { get; set; }
            public long Iterations { get; set; }
            public int UniqueBehaviours { get; set; }
            public Dictionary<string, TargetStats> Stats { get; set; } = new();
        }

        private WorkerOutcome RunWorker(ulong seed, int seconds, long iterations, int workerId)
        {
            var psi = new ProcessStartInfo
            {
                FileName = Environment.ProcessPath ?? "dotnet",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            string? entryAssembly = typeof(Program).Assembly.Location;
            if (psi.FileName.EndsWith("dotnet", StringComparison.OrdinalIgnoreCase) || psi.FileName.EndsWith("dotnet.exe", StringComparison.OrdinalIgnoreCase))
            {
                psi.ArgumentList.Add(entryAssembly);
            }
            foreach (var arg in options.WorkerArguments(seed, seconds, iterations, workerId)) psi.ArgumentList.Add(arg);
            psi.Environment["DOTNET_GCHeapHardLimit"] = "0x" + ((long)options.MaxMemoryMb * 1024 * 1024).ToString("X");
            psi.Environment["DOTNET_gcServer"] = "0";
            psi.Environment["DOTNET_DbgEnableMiniDump"] = "0";

            var outcome = new WorkerOutcome();
            var stderrTail = new Queue<string>();
            var lastActivity = Stopwatch.StartNew();
            var gate = new object();

            using var process = new Process { StartInfo = psi };
            process.OutputDataReceived += (_, e) =>
            {
                if (e.Data == null) return;
                lock (gate)
                {
                    lastActivity.Restart();
                    HandleWorkerLine(e.Data, outcome);
                }
            };
            process.ErrorDataReceived += (_, e) =>
            {
                if (e.Data == null) return;
                lock (gate)
                {
                    lastActivity.Restart();
                    stderrTail.Enqueue(e.Data);
                    while (stderrTail.Count > 40) stderrTail.Dequeue();
                }
            };

            process.Start();
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();

            long rssLimit = (long)options.MaxMemoryMb * 1024 * 1024 * 3 / 2 + 256L * 1024 * 1024;
            int silenceLimitMs = Math.Max(options.TimeoutMs * 6, 30_000);
            string? killReason = null;
            while (!process.WaitForExit(200))
            {
                try
                {
                    process.Refresh();
                    if (process.WorkingSet64 > rssLimit)
                    {
                        killReason = $"worker RSS {process.WorkingSet64 / (1024 * 1024)} MB exceeded {rssLimit / (1024 * 1024)} MB";
                    }
                }
                catch (InvalidOperationException)
                {
                    break;
                }
                lock (gate)
                {
                    if (killReason == null && lastActivity.ElapsedMilliseconds > silenceLimitMs)
                    {
                        killReason = $"worker silent for {lastActivity.ElapsedMilliseconds} ms (watchdog did not fire)";
                    }
                }
                if (killReason != null)
                {
                    try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
                    process.WaitForExit(5000);
                    break;
                }
            }
            process.WaitForExit();
            int exitCode = process.ExitCode;

            if (killReason == null && exitCode is Program.ExitOk or Program.ExitFindings)
            {
                outcome.Completed = true;
                return outcome;
            }
            if (killReason == null && exitCode == Program.ExitHang)
            {
                Log($"supervisor: worker {workerId} reported a hang; restarting");
                return outcome;
            }

            // Abnormal termination: recover the in-flight input.
            string inflightPath = Campaign.InflightPath(options.Artifacts, workerId);
            string tail;
            lock (gate) tail = string.Join("\n", stderrTail);
            var kind = killReason != null && killReason.Contains("RSS", StringComparison.Ordinal) ? OutcomeKind.OutOfMemory
                : killReason != null ? OutcomeKind.Hang
                : OutcomeKind.ProcessCrash;
            string detail = killReason ?? $"worker exited with code {exitCode}{DescribeExit(exitCode, tail)}";
            if (File.Exists(inflightPath))
            {
                var raw = File.ReadAllBytes(inflightPath);
                int nl = Array.IndexOf(raw, (byte)'\n');
                string target = nl > 0 ? Encoding.ASCII.GetString(raw, 0, nl) : "unknown";
                var input = nl >= 0 ? raw.AsSpan(nl + 1).ToArray() : raw;
                var synthetic = new InvalidOperationException(detail + (tail.Length > 0 ? "\n--- worker stderr ---\n" + tail : string.Empty));
                var record = artifacts.Record(target, kind, null, detail + (tail.Length > 0 ? "\n" + tail : string.Empty), input, seed, -1, "process-crash");
                if (record != null)
                {
                    Log("NEW " + ArtifactStore.Describe(record));
                }
                GC.KeepAlive(synthetic);
            }
            else
            {
                Log($"supervisor: worker {workerId} died ({detail}) without an in-flight input");
            }
            return outcome;
        }

        private static string DescribeExit(int code, string stderr)
        {
            if (stderr.Contains("Stack overflow", StringComparison.OrdinalIgnoreCase)) return " (stack overflow)";
            if (stderr.Contains("OutOfMemory", StringComparison.OrdinalIgnoreCase)) return " (out of memory)";
            return code switch
            {
                134 => " (SIGABRT / fail-fast)",
                137 => " (SIGKILL)",
                139 => " (SIGSEGV)",
                -1073741571 => " (stack overflow)",
                -1073741819 => " (access violation)",
                _ => string.Empty
            };
        }

        private void HandleWorkerLine(string line, WorkerOutcome outcome)
        {
            if (!line.StartsWith(Campaign.EventPrefix, StringComparison.Ordinal))
            {
                if (!options.Quiet) Console.WriteLine("  " + line);
                return;
            }
            WorkerEvent? e;
            try
            {
                e = JsonSerializer.Deserialize<WorkerEvent>(line.AsSpan(Campaign.EventPrefix.Length), WorkerEvent.Json);
            }
            catch (JsonException)
            {
                return;
            }
            if (e == null) return;

            switch (e.Event)
            {
                case "finding" when e.Sidecar != null:
                    var record = ArtifactStore.ReadSidecar(e.Sidecar);
                    if (record != null) artifacts.Import(record);
                    break;
                case "progress":
                case "stats":
                    outcome.Stats = e.PerTarget;
                    outcome.Iterations = e.PerTarget.Values.Sum(v => v.Iterations);
                    outcome.UniqueBehaviours = e.UniqueBehaviours;
                    if (!options.Quiet && e.Event == "progress")
                    {
                        long total = outcome.Iterations + totals.Values.Sum(v => v.Iterations);
                        Console.WriteLine($"[{e.ElapsedSeconds,6:F1}s] execs={total:N0} behaviours={e.UniqueBehaviours} findings={artifacts.Findings.Count} " +
                            string.Join(" ", e.PerTarget.Select(kv => $"{kv.Key}={kv.Value.Iterations:N0}")));
                    }
                    break;
            }
        }

        private void Log(string message)
        {
            Console.WriteLine(message);
        }
    }

    public sealed class CampaignSummary
    {
        public CampaignSummary(FuzzOptions options, string[] targets, Dictionary<string, TargetStats> perTarget, List<FindingRecord> findings, TimeSpan elapsed, int restarts, int uniqueBehaviours)
        {
            Seed = "0x" + options.Seed.ToString("X16");
            Targets = targets;
            PerTarget = perTarget;
            Findings = findings;
            ElapsedSeconds = Math.Round(elapsed.TotalSeconds, 2);
            WorkerRestarts = restarts;
            UniqueBehaviours = uniqueBehaviours;
            TotalIterations = perTarget.Values.Sum(v => v.Iterations);
            ExecsPerSecond = ElapsedSeconds > 0 ? Math.Round(TotalIterations / ElapsedSeconds, 1) : 0;
            MaxMemoryMb = options.MaxMemoryMb;
            TimeoutMs = options.TimeoutMs;
        }

        public string Seed { get; }
        public string[] Targets { get; }
        public double ElapsedSeconds { get; }
        public long TotalIterations { get; }
        public double ExecsPerSecond { get; }
        public int UniqueBehaviours { get; }
        public int WorkerRestarts { get; }
        public int MaxMemoryMb { get; }
        public int TimeoutMs { get; }
        public Dictionary<string, TargetStats> PerTarget { get; }
        public List<FindingRecord> Findings { get; }

        public void Write(string jsonPath)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(jsonPath))!);
            File.WriteAllText(jsonPath, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
            File.WriteAllText(Path.ChangeExtension(jsonPath, ".md"), ToMarkdown());
        }

        public string ToMarkdown()
        {
            var sb = new StringBuilder();
            sb.AppendLine("## AssetStudio fuzzing campaign");
            sb.AppendLine();
            sb.AppendLine($"- Seed: `{Seed}` · Duration: {ElapsedSeconds:F1}s · Executions: {TotalIterations:N0} ({ExecsPerSecond:N0}/s) · Behaviours: {UniqueBehaviours} · Worker restarts: {WorkerRestarts}");
            sb.AppendLine($"- Limits: heap {MaxMemoryMb} MB, per-iteration timeout {TimeoutMs} ms");
            sb.AppendLine();
            sb.AppendLine("| Target | Executions | Parsed | Rejected | Findings | Novel | Avg ms | Max ms | Max alloc MB |");
            sb.AppendLine("|---|---:|---:|---:|---:|---:|---:|---:|---:|");
            foreach (var (name, s) in PerTarget)
            {
                double avg = s.Iterations > 0 ? s.TotalMs / s.Iterations : 0;
                sb.AppendLine($"| {name} | {s.Iterations:N0} | {s.Ok:N0} | {s.Rejected:N0} | {s.Findings:N0} | {s.Novel:N0} | {avg:F2} | {s.MaxMs:F0} | {s.MaxAllocatedBytes / (1024.0 * 1024):F1} |");
            }
            sb.AppendLine();
            if (Findings.Count == 0)
            {
                sb.AppendLine("**No crashes, hangs, OOMs or allocation spikes found.**");
            }
            else
            {
                sb.AppendLine($"### {Findings.Count} unique finding(s)");
                sb.AppendLine();
                foreach (var f in Findings)
                {
                    sb.AppendLine($"- **{f.Kind}** `{f.Target}` `{f.ExceptionType}` — {f.Message.Split('\n')[0]} (hits {f.Hits}, bucket `{f.Bucket}`, input {f.InputLength}B, reproducer `{Path.GetFileName(f.MinimizedPath ?? f.ReproducerPath)}`)");
                    string frames = ArtifactStore.FormatTopStackFrames(f.StackTrace, 4);
                    if (frames.Length > 0)
                    {
                        foreach (var frame in frames.Split('\n'))
                        {
                            sb.AppendLine($"  - `{frame.Trim()}`");
                        }
                    }
                }
                sb.AppendLine();
                sb.AppendLine("Replay locally: `dotnet run --project tools/AssetStudio.Fuzzing -c Release -- --replay <artifact.bin> --target <target>`");
            }
            return sb.ToString();
        }

        public string ToConsoleText()
        {
            var sb = new StringBuilder();
            sb.AppendLine($"=== campaign finished: {TotalIterations:N0} execs in {ElapsedSeconds:F1}s ({ExecsPerSecond:N0}/s), {UniqueBehaviours} behaviours, {Findings.Count} finding(s), seed {Seed}");
            foreach (var (name, s) in PerTarget)
            {
                sb.AppendLine($"    {name,-16} execs={s.Iterations,10:N0} parsed={s.Ok,9:N0} rejected={s.Rejected,9:N0} findings={s.Findings,4} maxMs={s.MaxMs,7:F0} maxAllocMB={s.MaxAllocatedBytes / (1024.0 * 1024),7:F1}");
            }
            foreach (var f in Findings)
            {
                sb.AppendLine("  " + ArtifactStore.Describe(f));
            }
            return sb.ToString();
        }
    }
}

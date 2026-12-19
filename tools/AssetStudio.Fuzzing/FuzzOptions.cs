using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;

namespace AssetStudio.Fuzzing
{
    public sealed class FuzzOptions
    {
        public string Target { get; set; } = "all";
        public int Seconds { get; set; } = 60;
        public long Iterations { get; set; }
        public ulong Seed { get; set; }
        public bool SeedSpecified { get; set; }
        public string? Corpus { get; set; }
        public string Artifacts { get; set; } = "fuzz-artifacts";
        public int MaxMemoryMb { get; set; } = 2048;
        public int TimeoutMs { get; set; } = 5000;
        public int AllocBudgetMb { get; set; } = 768;
        public string? Replay { get; set; }
        public string? Minimize { get; set; }
        public string? ExecTarget { get; set; }
        public string? ExecInput { get; set; }
        public string? GenerateCorpus { get; set; }
        public string? FixturesRoot { get; set; }
        public string? GrowCorpus { get; set; }
        public string? SummaryPath { get; set; }
        public bool ListTargets { get; set; }
        public bool InProcess { get; set; }
        public bool StopOnFinding { get; set; }
        public bool Worker { get; set; }
        public int WorkerId { get; set; }
        public bool Quiet { get; set; }
        public bool NoMinimize { get; set; }
        public bool Help { get; set; }
        public string? SharpFuzzTarget { get; set; }
        public List<string> PassThrough { get; } = new();

        public static FuzzOptions Parse(string[] args)
        {
            var o = new FuzzOptions();
            for (int i = 0; i < args.Length; i++)
            {
                string a = args[i];
                string Next()
                {
                    if (i + 1 >= args.Length)
                    {
                        throw new ArgumentException($"Option '{a}' requires a value.");
                    }
                    return args[++i];
                }

                switch (a)
                {
                    case "--target": case "-t": o.Target = Next(); break;
                    case "--seconds": case "-s": o.Seconds = ParseInt(Next(), a); break;
                    case "--iterations": case "-n": o.Iterations = ParseLong(Next(), a); break;
                    case "--seed": o.Seed = ParseSeed(Next()); o.SeedSpecified = true; break;
                    case "--corpus": o.Corpus = Next(); break;
                    case "--artifacts": o.Artifacts = Next(); break;
                    case "--max-memory-mb": o.MaxMemoryMb = ParseInt(Next(), a); break;
                    case "--timeout-ms": o.TimeoutMs = ParseInt(Next(), a); break;
                    case "--alloc-budget-mb": o.AllocBudgetMb = ParseInt(Next(), a); break;
                    case "--replay": o.Replay = Next(); break;
                    case "--minimize": o.Minimize = Next(); break;
                    case "--exec":
                        o.ExecTarget = Next();
                        if (i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal)) o.ExecInput = args[++i];
                        break;
                    case "--sharpfuzz": o.SharpFuzzTarget = Next(); break;
                    case "--generate-corpus": o.GenerateCorpus = Next(); break;
                    case "--fixtures": o.FixturesRoot = Next(); break;
                    case "--grow-corpus": o.GrowCorpus = Next(); break;
                    case "--summary": o.SummaryPath = Next(); break;
                    case "--list-targets": o.ListTargets = true; break;
                    case "--in-process": o.InProcess = true; break;
                    case "--stop-on-finding": o.StopOnFinding = true; break;
                    case "--no-minimize": o.NoMinimize = true; break;
                    case "--quiet": case "-q": o.Quiet = true; break;
                    case "--worker": o.Worker = true; break;
                    case "--worker-id": o.WorkerId = ParseInt(Next(), a); break;
                    case "--help": case "-h": case "-?": o.Help = true; break;
                    default:
                        throw new ArgumentException($"Unknown option '{a}'. Use --help.");
                }
            }

            if (o.Seconds < 0 || o.Iterations < 0 || o.MaxMemoryMb < 128 || o.TimeoutMs < 50 || o.AllocBudgetMb < 0)
            {
                throw new ArgumentException("Invalid numeric option (seconds/iterations >= 0, max-memory-mb >= 128, timeout-ms >= 50).");
            }
            if (!o.SeedSpecified)
            {
                o.Seed = (ulong)DateTime.UtcNow.Ticks ^ (ulong)Environment.ProcessId;
            }
            return o;
        }

        /// <summary>Arguments forwarded to worker processes (everything that shapes the campaign).</summary>
        public List<string> WorkerArguments(ulong seed, int seconds, long iterations, int workerId)
        {
            var list = new List<string>
            {
                "--worker", "--worker-id", workerId.ToString(CultureInfo.InvariantCulture),
                "--target", Target,
                "--seconds", seconds.ToString(CultureInfo.InvariantCulture),
                "--seed", "0x" + seed.ToString("X16", CultureInfo.InvariantCulture),
                "--artifacts", Path.GetFullPath(Artifacts),
                "--max-memory-mb", MaxMemoryMb.ToString(CultureInfo.InvariantCulture),
                "--timeout-ms", TimeoutMs.ToString(CultureInfo.InvariantCulture),
                "--alloc-budget-mb", AllocBudgetMb.ToString(CultureInfo.InvariantCulture)
            };
            if (iterations > 0) { list.Add("--iterations"); list.Add(iterations.ToString(CultureInfo.InvariantCulture)); }
            if (Corpus != null) { list.Add("--corpus"); list.Add(Path.GetFullPath(Corpus)); }
            if (GrowCorpus != null) { list.Add("--grow-corpus"); list.Add(Path.GetFullPath(GrowCorpus)); }
            if (StopOnFinding) list.Add("--stop-on-finding");
            if (NoMinimize) list.Add("--no-minimize");
            return list;
        }

        private static int ParseInt(string s, string name) =>
            int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out int v) ? v : throw new ArgumentException($"Invalid integer for {name}: '{s}'.");

        private static long ParseLong(string s, string name) =>
            long.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out long v) ? v : throw new ArgumentException($"Invalid integer for {name}: '{s}'.");

        public static ulong ParseSeed(string s)
        {
            if (s.StartsWith("0x", StringComparison.OrdinalIgnoreCase) &&
                ulong.TryParse(s.AsSpan(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out ulong hex))
            {
                return hex;
            }
            return ulong.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out ulong dec)
                ? dec
                : throw new ArgumentException($"Invalid seed '{s}' (decimal or 0x-prefixed hex).");
        }

        public const string Usage = """
AssetStudio continuous fuzzing harness

USAGE
  AssetStudio.Fuzzing [--target all|<name>[,<name>]] [--seconds N] [--iterations N] [--seed S]
                      [--corpus DIR] [--artifacts DIR] [--max-memory-mb M] [--timeout-ms T]
                      [--alloc-budget-mb A] [--grow-corpus DIR] [--stop-on-finding] [--in-process]
  AssetStudio.Fuzzing --replay <file|dir> [--target <name>]      replay reproducers / a corpus deterministically
  AssetStudio.Fuzzing --minimize <file> --target <name>          delta-debug a reproducer (writes <file>.min)
  AssetStudio.Fuzzing --exec <name> [file|-]                     run one input (AFL/libFuzzer-style; crash = exit != 0)
  AssetStudio.Fuzzing --generate-corpus <dir> [--fixtures DIR]   (re)build seed corpus + dictionaries
  AssetStudio.Fuzzing --list-targets

TARGETS
  containers, serialized-file, typetrees, assets, compute-shader, dxil-sm6, external-middleware, archive-security   (or "all")

CAMPAIGNS
  By default a supervisor process runs the campaign in a child worker with DOTNET_GCHeapHardLimit set to
  --max-memory-mb, so stack overflows / fail-fast / OOM kills are captured and the worker restarted.
  Per-iteration timeout (--timeout-ms) and allocation budget (--alloc-budget-mb) flag hangs and
  allocation amplification. Same --seed + --iterations reproduces the exact same campaign.

EXIT CODES
  0 no findings   1 findings (crash/hang/oom/alloc)   2 usage error   70 internal error
""";
    }
}

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using AssetStudio.Fuzzing.Engine;
using AssetStudio.Fuzzing.Targets;

namespace AssetStudio.Fuzzing
{
    public static class Program
    {
        public const int ExitOk = 0;
        public const int ExitFindings = 1;
        public const int ExitUsage = 2;
        public const int ExitHang = 3;
        public const int ExitInternal = 70;

        public static int Main(string[] args)
        {
            FuzzOptions options;
            try
            {
                options = FuzzOptions.Parse(args);
            }
            catch (ArgumentException ex)
            {
                Console.Error.WriteLine(ex.Message);
                Console.Error.WriteLine(FuzzOptions.Usage);
                return ExitUsage;
            }

            if (options.Help)
            {
                Console.WriteLine(FuzzOptions.Usage);
                return ExitOk;
            }

            // Keep library logging quiet: parsers log every rejected input.
            Logger.Default = new DummyLogger();

            try
            {
                if (options.ListTargets)
                {
                    foreach (var t in FuzzTargetRegistry.All)
                    {
                        Console.WriteLine($"{t.Name,-16} {t.Description}");
                    }
                    return ExitOk;
                }
                if (options.ExecTarget != null)
                {
                    return Exec(options.ExecTarget, options.ExecInput);
                }
                if (options.SharpFuzzTarget != null)
                {
                    return SharpFuzzEntry.Run(options.SharpFuzzTarget);
                }
                if (options.GenerateCorpus != null)
                {
                    return CorpusGenerator.Generate(options.GenerateCorpus, options.FixturesRoot);
                }
                if (options.Replay != null)
                {
                    return Replay(options);
                }
                if (options.Minimize != null)
                {
                    return MinimizeFile(options);
                }

                var targets = FuzzTargetRegistry.Resolve(options.Target);
                if (options.Worker)
                {
                    var campaign = new Campaign(options, targets, Console.Error.WriteLine, emitEvents: true);
                    return campaign.Run();
                }
                if (options.InProcess)
                {
                    var clock = System.Diagnostics.Stopwatch.StartNew();
                    Console.WriteLine($"in-process campaign: targets={string.Join(",", targets.Select(t => t.Name))} seed=0x{options.Seed:X16} seconds={options.Seconds} iterations={options.Iterations}");
                    var campaign = new Campaign(options, targets, Console.WriteLine, emitEvents: false);
                    int code = campaign.Run();
                    var summary = new CampaignSummary(options, targets.Select(t => t.Name).ToArray(),
                        campaign.Stats.ToDictionary(k => k.Key, v => v.Value), campaign.Artifacts.Findings.ToList(), clock.Elapsed, 0, campaign.UniqueBehaviours);
                    summary.Write(options.SummaryPath ?? Path.Combine(campaign.Artifacts.Root, "summary.json"));
                    Console.WriteLine(summary.ToConsoleText());
                    return code;
                }
                return new Supervisor(options, targets).Run();
            }
            catch (ArgumentException ex)
            {
                Console.Error.WriteLine(ex.Message);
                return ExitUsage;
            }
        }

        /// <summary>
        /// Single-input execution for AFL/libFuzzer/SharpFuzz-style drivers: controlled rejections exit 0, unexpected
        /// exceptions propagate as an unhandled crash (non-zero exit), exactly what external fuzzers detect.
        /// </summary>
        private static int Exec(string targetName, string? inputPath)
        {
            var target = FuzzTargetRegistry.Get(targetName);
            byte[] data;
            if (inputPath == null || inputPath == "-")
            {
                using var stdin = Console.OpenStandardInput();
                using var ms = new MemoryStream();
                stdin.CopyTo(ms);
                data = ms.ToArray();
            }
            else
            {
                data = File.ReadAllBytes(inputPath);
            }
            FuzzEntryPoints.Run(target.Name, data);
            return ExitOk;
        }

        private static int Replay(FuzzOptions options)
        {
            string path = options.Replay!;
            var files = Directory.Exists(path)
                ? Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories)
                    .Where(f => !f.EndsWith(".json", StringComparison.OrdinalIgnoreCase) && !f.EndsWith(".md", StringComparison.OrdinalIgnoreCase)
                                && !f.EndsWith(".dict", StringComparison.OrdinalIgnoreCase) && !Path.GetFileName(f).StartsWith('.'))
                    .Where(f => !f.Contains(Path.DirectorySeparatorChar + ".inflight" + Path.DirectorySeparatorChar, StringComparison.Ordinal))
                    .OrderBy(f => f, StringComparer.Ordinal).ToList()
                : new List<string> { path };
            if (files.Count == 0 || (files.Count == 1 && !File.Exists(files[0])))
            {
                Console.Error.WriteLine($"Nothing to replay at '{path}'.");
                return ExitUsage;
            }

            IFuzzTarget? fixedTarget = null;
            if (!string.IsNullOrEmpty(options.Target) && !options.Target.Equals("all", StringComparison.OrdinalIgnoreCase))
            {
                fixedTarget = FuzzTargetRegistry.Get(options.Target);
            }

            using var context = new FuzzContext();
            using var executor = new Executor(context, options.TimeoutMs, (long)options.AllocBudgetMb * 1024 * 1024, 4096, onHang: null);
            int findings = 0, ok = 0, rejected = 0, skipped = 0;
            foreach (var file in files)
            {
                var target = fixedTarget ?? InferTarget(file);
                if (target == null)
                {
                    skipped++;
                    if (!options.Quiet) Console.WriteLine($"SKIP  {file} (cannot infer target; pass --target)");
                    continue;
                }
                var data = File.ReadAllBytes(file);
                var result = executor.Run(target, data);
                string label = result.Kind switch
                {
                    OutcomeKind.Ok => "OK   ",
                    OutcomeKind.Rejected => "REJ  ",
                    _ => "FAIL "
                };
                if (result.Kind.IsFinding())
                {
                    findings++;
                    Console.WriteLine($"{label} [{target.Name}] {file} -> {result.Kind}: {result.Detail ?? (result.Exception == null ? "" : ExceptionPolicy.Unwrap(result.Exception).ToString())}");
                }
                else
                {
                    if (result.Kind == OutcomeKind.Ok) ok++; else rejected++;
                    if (!options.Quiet)
                    {
                        string why = result.Exception == null ? string.Empty : " (" + ExceptionPolicy.Unwrap(result.Exception).GetType().Name + ")";
                        Console.WriteLine($"{label} [{target.Name}] {file} {result.ElapsedMs:F1}ms{why}");
                    }
                }
            }
            Console.WriteLine($"replay: {files.Count} input(s): {ok} parsed, {rejected} rejected (controlled), {findings} finding(s), {skipped} skipped");
            return findings > 0 ? ExitFindings : ExitOk;
        }

        private static IFuzzTarget? InferTarget(string file)
        {
            var sidecar = Path.ChangeExtension(file.EndsWith(".min.bin", StringComparison.Ordinal) ? file[..^8] + ".bin" : file, ".json");
            if (File.Exists(sidecar) && ArtifactStore.ReadSidecar(sidecar) is { } record)
            {
                var byRecord = FuzzTargetRegistry.All.FirstOrDefault(t => t.Name == record.Target);
                if (byRecord != null) return byRecord;
            }
            var dir = new DirectoryInfo(Path.GetDirectoryName(Path.GetFullPath(file))!);
            while (dir != null)
            {
                var match = FuzzTargetRegistry.All.FirstOrDefault(t => string.Equals(t.Name, dir.Name, StringComparison.OrdinalIgnoreCase));
                if (match != null) return match;
                dir = dir.Parent;
            }
            return null;
        }

        private static int MinimizeFile(FuzzOptions options)
        {
            var target = options.Target.Equals("all", StringComparison.OrdinalIgnoreCase)
                ? InferTarget(options.Minimize!) ?? throw new ArgumentException("--minimize needs --target <name> (could not infer it).")
                : FuzzTargetRegistry.Get(options.Target);
            var data = File.ReadAllBytes(options.Minimize!);
            using var context = new FuzzContext();
            using var executor = new Executor(context, options.TimeoutMs, (long)options.AllocBudgetMb * 1024 * 1024, 4096, onHang: null);
            var first = executor.Run(target, data);
            if (!first.Kind.IsFinding())
            {
                Console.WriteLine($"Input does not reproduce a finding ({first.Kind}); nothing to minimize.");
                return ExitOk;
            }
            string signature = ExceptionPolicy.Signature(target.Name, first.Kind, first.Exception);
            var minimized = Minimizer.Minimize(target, data, executor, signature, maxExecutions: 50_000, TimeSpan.FromMinutes(2));
            string output = options.Minimize + ".min";
            File.WriteAllBytes(output, minimized);
            Console.WriteLine($"minimized {data.Length} -> {minimized.Length} bytes: {output}");
            Console.WriteLine(Minimizer.HexDump(minimized));
            return ExitFindings;
        }

    }

    /// <summary>
    /// In-process entrypoints with the libFuzzer contract (<c>void(ReadOnlySpan&lt;byte&gt;)</c>): rejections return,
    /// bugs throw. Plug into SharpFuzz (<c>Fuzzer.LibFuzzer.Run(FuzzEntryPoints.Containers)</c>), AFL.NET, or tests.
    /// </summary>
    public static class FuzzEntryPoints
    {
        [ThreadStatic] private static FuzzContext? context;

        public static void Containers(ReadOnlySpan<byte> data) => Run("containers", data);
        public static void SerializedFile(ReadOnlySpan<byte> data) => Run("serialized-file", data);
        public static void TypeTrees(ReadOnlySpan<byte> data) => Run("typetrees", data);
        public static void Assets(ReadOnlySpan<byte> data) => Run("assets", data);
        public static void ComputeShader(ReadOnlySpan<byte> data) => Run("compute-shader", data);
        public static void DxilSm6(ReadOnlySpan<byte> data) => Run("dxil-sm6", data);
        public static void ExternalMiddleware(ReadOnlySpan<byte> data) => Run("external-middleware", data);
        public static void ArchiveSecurity(ReadOnlySpan<byte> data) => Run("archive-security", data);

        public static void Run(string targetName, ReadOnlySpan<byte> data)
        {
            var target = FuzzTargetRegistry.Get(targetName);
            context ??= new FuzzContext();
            try
            {
                target.Execute(data.ToArray(), context);
            }
            catch (Exception ex) when (ExceptionPolicy.IsControlled(ex))
            {
                // Malformed input rejected cleanly.
            }
        }
    }
}

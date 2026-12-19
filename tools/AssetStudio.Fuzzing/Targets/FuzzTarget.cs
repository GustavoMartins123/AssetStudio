using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using AssetStudio.Fuzzing.Engine;

namespace AssetStudio.Fuzzing.Targets
{
    public sealed record NamedSeed(string Name, byte[] Data);

    /// <summary>A fuzz target: a deterministic function from bytes to "parsed / rejected / bug".</summary>
    public interface IFuzzTarget
    {
        string Name { get; }
        string Description { get; }
        MutationHints Hints { get; }

        /// <summary>Small valid and edge-case seeds produced by the structure-aware builders.</summary>
        IEnumerable<NamedSeed> BuiltinSeeds();

        /// <summary>Structure-aware generator producing a fresh, mostly-valid input with randomized structure.</summary>
        byte[] Generate(FuzzRng rng);

        /// <summary>Runs the input through the parsers. Returns a behavioural feedback string; throws on rejection/bug.</summary>
        string Execute(byte[] data, FuzzContext context);
    }

    /// <summary>Per-worker shared state: scratch directory, recycled AssetsManager, conservative reader limits.</summary>
    public sealed class FuzzContext : IDisposable
    {
        private AssetsManager? manager;
        private int managerUses;
        private int scratchCounter;

        public FuzzContext(string? scratchDirectory = null)
        {
            ScratchDirectory = scratchDirectory ?? Path.Combine(Path.GetTempPath(), "assetstudio-fuzz-" + Environment.ProcessId);
            Directory.CreateDirectory(ScratchDirectory);
        }

        public string ScratchDirectory { get; }

        /// <summary>
        /// Bounded decompression so legitimate-but-huge declared sizes are rejected quickly; parser bugs (not
        /// configured size limits) are what the campaign is after.
        /// </summary>
        public AssetReaderLimits Limits { get; } = new AssetReaderLimits
        {
            MaxBlockDecompressedBytes = 64L * 1024 * 1024,
            MaxBundleTotalDecompressedBytes = 128L * 1024 * 1024,
            MaxCollectionElements = 4_000_000,
            MaxObjectCount = 1_000_000
        };

        /// <summary>Largest texture (in pixels) the assets target will fully decode.</summary>
        public long MaxDecodePixels { get; init; } = 2048L * 2048L;

        /// <summary>Recycled periodically so interned TypeTree strings from random inputs do not accumulate.</summary>
        public AssetsManager Manager
        {
            get
            {
                if (manager == null || ++managerUses > 512)
                {
                    manager?.Dispose();
                    manager = new AssetsManager { LazyLoading = true };
                    managerUses = 0;
                }
                return manager;
            }
        }

        public string WriteScratch(string fileName, ReadOnlySpan<byte> data)
        {
            string dir = Path.Combine(ScratchDirectory, (scratchCounter++ % 4).ToString());
            Directory.CreateDirectory(dir);
            string path = Path.Combine(dir, fileName);
            File.WriteAllBytes(path, data.ToArray());
            return path;
        }

        public string NewScratchDirectory(string name)
        {
            string dir = Path.Combine(ScratchDirectory, name + "-" + (scratchCounter++ % 4));
            if (Directory.Exists(dir))
            {
                Directory.Delete(dir, recursive: true);
            }
            Directory.CreateDirectory(dir);
            return dir;
        }

        public void Dispose()
        {
            manager?.Dispose();
            manager = null;
            try
            {
                Directory.Delete(ScratchDirectory, recursive: true);
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }

    /// <summary>
    /// Helpers shared by targets. <see cref="Controlled"/> swallows only documented malformed-input exceptions so a
    /// single input can exercise several sub-parsers; anything unexpected propagates and becomes a finding.
    /// </summary>
    public static class Fz
    {
        public static bool Controlled(Action action, Feedback? fb = null, string? label = null)
        {
            try
            {
                action();
                fb?.Add(label ?? "ok");
                return true;
            }
            catch (Exception ex) when (ExceptionPolicy.IsControlled(ex))
            {
                fb?.Add((label ?? "op") + "!" + ExceptionPolicy.Unwrap(ex).GetType().Name);
                return false;
            }
        }

        public static T? Controlled<T>(Func<T> func, Feedback? fb = null, string? label = null) where T : class
        {
            try
            {
                var value = func();
                fb?.Add(label ?? "ok");
                return value;
            }
            catch (Exception ex) when (ExceptionPolicy.IsControlled(ex))
            {
                fb?.Add((label ?? "op") + "!" + ExceptionPolicy.Unwrap(ex).GetType().Name);
                return null;
            }
        }

        public static string Bucket(long n) => n switch
        {
            < 0 => "neg",
            0 => "0",
            1 => "1",
            < 4 => "2-3",
            < 16 => "4-15",
            < 256 => "16-255",
            _ => "256+"
        };

        public static byte[] ReadAll(Stream stream, int maxBytes)
        {
            if (stream.CanSeek)
            {
                stream.Position = 0;
            }
            using var ms = new MemoryStream();
            var buffer = new byte[81920];
            int total = 0;
            int read;
            while (total < maxBytes && (read = stream.Read(buffer, 0, Math.Min(buffer.Length, maxBytes - total))) > 0)
            {
                ms.Write(buffer, 0, read);
                total += read;
            }
            return ms.ToArray();
        }
    }

    /// <summary>Accumulates a short behavioural trace ("which branches did this input reach").</summary>
    public sealed class Feedback
    {
        private readonly StringBuilder sb = new();
        private int parts;

        public void Add(string token)
        {
            if (parts++ > 64)
            {
                return;
            }
            if (sb.Length > 0) sb.Append('>');
            sb.Append(token);
        }

        public override string ToString() => sb.ToString();
    }

    public static class FuzzTargetRegistry
    {
        private static readonly Lazy<IReadOnlyList<IFuzzTarget>> all = new(() => new IFuzzTarget[]
        {
            new ContainersTarget(),
            new SerializedFileTarget(),
            new TypeTreesTarget(),
            new AssetsTarget(),
            new ComputeShaderTarget(),
            new DxilSm6Target(),
            new ExternalMiddlewareTarget(),
            new ArchiveSecurityTarget()
        });

        public static IReadOnlyList<IFuzzTarget> All => all.Value;

        public static IFuzzTarget Get(string name) =>
            All.FirstOrDefault(t => string.Equals(t.Name, name, StringComparison.OrdinalIgnoreCase))
            ?? throw new ArgumentException($"Unknown fuzz target '{name}'. Known targets: {string.Join(", ", All.Select(t => t.Name))}.");

        public static IReadOnlyList<IFuzzTarget> Resolve(string spec)
        {
            if (string.IsNullOrWhiteSpace(spec) || spec.Equals("all", StringComparison.OrdinalIgnoreCase))
            {
                return All;
            }
            return spec.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(Get).ToArray();
        }
    }
}

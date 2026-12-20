using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using AssetStudio.Analysis;
using AssetStudio.Containers;

namespace AssetStudio.Avalonia.Services;

internal static class CatalogDecryptionHints
{
    private const string ChunkedCatalogVfsGuidance =
        "Encrypted chunked binary catalog VFS container detected (.blc catalog + .chk content-addressed chunks). " +
        "Provide an external JSON decryption profile with a 'chunkedCatalogVfs' section (32-byte ChaCha20 key, 12-byte prefix nonce, initialCounter: 1) " +
        "and, if inner bundles are obfuscated, an 'obfuscatedBundleContainers' section in your user DecryptionProfiles directory or via --profiles.";

    public static IReadOnlyList<DecryptionHintEntry> FindForFiles(string? projectRoot, IEnumerable<string>? filePaths)
    {
        var files = filePaths?
            .Where(static p => !string.IsNullOrWhiteSpace(p))
            .ToArray()
            ?? Array.Empty<string>();

        if (string.IsNullOrWhiteSpace(projectRoot) && files.Length == 0)
        {
            return Array.Empty<DecryptionHintEntry>();
        }

        var results = new List<DecryptionHintEntry>();

        try
        {
            AppendChunkedCatalogVfsHints(projectRoot, files, results);

            var catalogPaths = AddressablesCatalogDependencyResolver.FindCatalogPathsForFiles(files, projectRoot);
            if (catalogPaths.Count == 0 && !string.IsNullOrWhiteSpace(projectRoot) && Directory.Exists(projectRoot))
            {
                catalogPaths = FindCatalogsNearRoot(projectRoot);
            }

            if (catalogPaths.Count == 0)
            {
                return results;
            }

            var analysisRoot = projectRoot ?? Path.GetDirectoryName(catalogPaths[0]) ?? string.Empty;
            var hintsPerCatalog = new List<DecryptionHintEntry>[catalogPaths.Count];
            Parallel.For(
                0,
                catalogPaths.Count,
                new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, Environment.ProcessorCount / 2) },
                i =>
                {
                    var (_, report) = new AddressablesCatalogAnalyzer().AnalyzeCatalogs(
                        analysisRoot,
                        new[] { catalogPaths[i] },
                        new List<string>());
                    hintsPerCatalog[i] = report.Hints;
                });

            foreach (var list in hintsPerCatalog)
            {
                if (list != null && list.Count > 0)
                {
                    results.AddRange(list);
                }
            }

            return results;
        }
        catch
        {
            return results;
        }
    }

    public static DecryptionHintEntry? TryCreateHintForBarrier(StreamEncryptionBarrier barrier)
    {
        if (!string.Equals(
                barrier.ProviderId,
                ChunkedCatalogVfsRegistry.MissingProfileBarrierProviderId,
                StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        return new DecryptionHintEntry
        {
            Provider = ChunkedCatalogVfsRegistry.MissingProfileBarrierProviderId,
            CatalogPath = barrier.FilePath,
            Bundle = Path.GetFileName(barrier.FilePath),
            Reason = ChunkedCatalogVfsGuidance,
            Confidence = barrier.Confidence > 0 ? barrier.Confidence : 0.96,
            MetadataSummary = barrier.HeaderPrefixHex
        };
    }

    private static void AppendChunkedCatalogVfsHints(
        string? projectRoot,
        string[] files,
        List<DecryptionHintEntry> results)
    {
        try
        {
            string? effectiveRoot = !string.IsNullOrWhiteSpace(projectRoot) && Directory.Exists(projectRoot)
                ? Path.GetFullPath(projectRoot)
                : null;

            string[] candidateFiles = files;
            if (candidateFiles.Length == 0 && !string.IsNullOrEmpty(effectiveRoot))
            {
                candidateFiles = ImportHelper.GetFilesSafe(effectiveRoot, "*.blc", true);
            }

            if (candidateFiles.Length == 0)
            {
                return;
            }

            string probeRoot = effectiveRoot ?? Path.GetDirectoryName(candidateFiles[0]) ?? string.Empty;
            if (string.IsNullOrEmpty(probeRoot))
            {
                return;
            }

            if (ChunkedCatalogVfsRegistry.TryOpenRoot(probeRoot, out var unlockedReader) && unlockedReader != null)
            {
                unlockedReader.Dispose();
                return;
            }

            if (!ChunkedCatalogVfsRegistry.HasChunkedCatalogFilesWithoutProfile(probeRoot, candidateFiles, out var barrierInfo)
                || barrierInfo == null)
            {
                return;
            }

            const int maxHints = 8;
            int added = 0;
            foreach (string catalogPath in barrierInfo.CatalogPaths)
            {
                if (added >= maxHints)
                {
                    break;
                }

                barrierInfo.BarriersByCatalogPath.TryGetValue(catalogPath, out var barrier);
                results.Add(new DecryptionHintEntry
                {
                    Provider = ChunkedCatalogVfsRegistry.MissingProfileBarrierProviderId,
                    CatalogPath = catalogPath,
                    Bundle = Path.GetFileName(catalogPath),
                    Reason = ChunkedCatalogVfsGuidance,
                    Confidence = barrier.Confidence > 0 ? barrier.Confidence : 0.96,
                    MetadataSummary = barrier.HeaderPrefixHex
                });
                added++;
            }
        }
        catch
        {
        }
    }

    private static List<string> FindCatalogsNearRoot(string projectRoot)
    {
        var catalogPaths = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var probeDirs = new[]
        {
            projectRoot,
            Path.Combine(projectRoot, "aa"),
            Path.Combine(projectRoot, "StreamingAssets", "aa")
        };

        foreach (var dir in probeDirs)
        {
            if (!Directory.Exists(dir))
            {
                continue;
            }

            foreach (var pattern in new[] { "catalog*.json", "catalog*.bin" })
            {
                foreach (var file in Directory.EnumerateFiles(dir, pattern, SearchOption.TopDirectoryOnly))
                {
                    if (seen.Add(file))
                    {
                        catalogPaths.Add(file);
                    }
                }
            }
        }

        return catalogPaths;
    }
}

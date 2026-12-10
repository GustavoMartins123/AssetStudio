using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using AssetStudio.Analysis;

namespace AssetStudio.Avalonia.Services;

internal static class CatalogDecryptionHints
{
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

        try
        {
            var catalogPaths = AddressablesCatalogDependencyResolver.FindCatalogPathsForFiles(files, projectRoot);
            if (catalogPaths.Count == 0 && !string.IsNullOrWhiteSpace(projectRoot) && Directory.Exists(projectRoot))
            {
                catalogPaths = FindCatalogsNearRoot(projectRoot);
            }

            if (catalogPaths.Count == 0)
            {
                return Array.Empty<DecryptionHintEntry>();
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

            return hintsPerCatalog.SelectMany(static hints => hints).ToList();
        }
        catch
        {
            return Array.Empty<DecryptionHintEntry>();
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

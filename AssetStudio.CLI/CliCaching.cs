using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using AssetStudio.Storage;

namespace AssetStudio.CLI
{
    internal static class CliCaching
    {
        public const string DisableOption = "--no-decompression-cache";
        public const string CacheDirectoryVariable = "ASSETSTUDIO_DECOMPRESSION_CACHE_DIR";
        private const string DiskCacheBudgetMbVariable = "ASSETSTUDIO_DISK_CACHE_BUDGET_MB";

        public static string[] RemoveOption(string[] args, out bool enabled)
        {
            enabled = true;
            var kept = new List<string>(args.Length);
            foreach (string arg in args)
            {
                if (string.Equals(arg, DisableOption, StringComparison.Ordinal))
                {
                    enabled = false;
                }
                else
                {
                    kept.Add(arg);
                }
            }

            return kept.ToArray();
        }

        public static AssetsManager Attach(AssetsManager assetsManager, string targetPath, TextWriter stderr)
        {
            try
            {
                string? scope = Directory.Exists(targetPath)
                    ? targetPath
                    : Path.GetDirectoryName(Path.GetFullPath(targetPath));
                string? explicitCacheDir = Environment.GetEnvironmentVariable(CacheDirectoryVariable);
                StorageBudgetOptions storageOptions = TempStorageRouter.Default.GetCurrentOptions();
                string cacheRoot = !string.IsNullOrWhiteSpace(explicitCacheDir)
                    ? explicitCacheDir
                    : TempStorageRouter.Default.ResolveCacheRoot("DecompressedCache");
                long maxTotalBytes = ResolveDecompressionCacheBudgetBytes(storageOptions);
                Directory.CreateDirectory(cacheRoot);
                assetsManager.DecompressionCache = new DecompressedBundleCache(
                    cacheRoot,
                    maxTotalBytes: maxTotalBytes,
                    gameScopePath: scope);
                assetsManager.OwnsDecompressionCache = true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            {
                stderr.WriteLine($"Warning: decompression cache unavailable ({ex.GetType().Name}); continuing without it.");
            }

            return assetsManager;
        }

        private static long ResolveDecompressionCacheBudgetBytes(StorageBudgetOptions options)
        {
            StorageBudgetOptions defaults = StorageBudgetOptions.Default;
            if (options.DecompressedCacheBytes > 0
                && options.DecompressedCacheBytes != defaults.DecompressedCacheBytes)
            {
                return options.DecompressedCacheBytes;
            }

            if (options.MaxTotalDiskCacheBytes > 0
                && options.MaxTotalDiskCacheBytes != defaults.MaxTotalDiskCacheBytes)
            {
                return Math.Max(1L, (long)((decimal)options.MaxTotalDiskCacheBytes * 3m / 8m));
            }

            string? envBudgetMb = Environment.GetEnvironmentVariable(DiskCacheBudgetMbVariable);
            if (!string.IsNullOrWhiteSpace(envBudgetMb)
                && long.TryParse(envBudgetMb.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out long megabytes)
                && megabytes > 0)
            {
                long envBytes = megabytes <= long.MaxValue / (1024L * 1024L)
                    ? megabytes * 1024L * 1024L
                    : long.MaxValue;
                return Math.Max(1L, (long)((decimal)envBytes * 3m / 8m));
            }

            return DecompressedBundleCache.DefaultMaxTotalBytes;
        }
    }
}

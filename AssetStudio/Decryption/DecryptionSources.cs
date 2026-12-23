#nullable enable
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace AssetStudio
{
    internal static class DecryptionSources
    {
        private static readonly string[] BundleExtensions = { ".bundle", ".enc", ".unity3d", ".ab", "" };
        private static readonly ConcurrentDictionary<string, string?> SourceKeys = new(StringComparer.OrdinalIgnoreCase);
        private static readonly ConcurrentDictionary<string, string?> DirectoryMarkers = new(StringComparer.OrdinalIgnoreCase);
        private const int MaxCachedDirectoryEntries = 16384;

        public static void ClearCache()
        {
            SourceKeys.Clear();
            DirectoryMarkers.Clear();
        }

        public static string? GetSourceKey(string directory)
            => GetSourceKey(directory, perScanCache: null);

        public static string? GetSourceKey(string directory, IDictionary<string, string?>? perScanCache)
        {
            if (string.IsNullOrEmpty(directory))
            {
                return null;
            }

            if (perScanCache != null && perScanCache.TryGetValue(directory, out var cachedLocal))
            {
                return cachedLocal;
            }

            if (SourceKeys.TryGetValue(directory, out var cachedGlobal))
            {
                if (perScanCache != null)
                {
                    perScanCache[directory] = cachedGlobal;
                }
                return cachedGlobal;
            }

            string? current = directory;
            List<string>? visited = null;
            string? found = null;
            for (int depth = 0; depth < 6 && !string.IsNullOrEmpty(current); depth++)
            {
                if (!DirectoryMarkers.TryGetValue(current, out string? marker))
                {
                    marker = ProbeDirectoryMarker(current);
                    if (DirectoryMarkers.Count >= MaxCachedDirectoryEntries)
                    {
                        DirectoryMarkers.Clear();
                    }
                    DirectoryMarkers[current] = marker;
                }

                if (marker != null)
                {
                    found = marker;
                    if (SourceKeys.Count >= MaxCachedDirectoryEntries)
                    {
                        SourceKeys.Clear();
                    }
                    if (visited != null)
                    {
                        for (int i = 0; i < visited.Count; i++)
                        {
                            SourceKeys[visited[i]] = found;
                            if (perScanCache != null)
                            {
                                perScanCache[visited[i]] = found;
                            }
                        }
                    }
                    SourceKeys[current] = found;
                    if (perScanCache != null)
                    {
                        perScanCache[current] = found;
                    }
                    return found;
                }

                visited ??= new List<string>(5);
                visited.Add(current);
                current = Path.GetDirectoryName(current);
            }

            if (SourceKeys.Count >= MaxCachedDirectoryEntries)
            {
                SourceKeys.Clear();
            }
            SourceKeys[directory] = null;
            if (perScanCache != null)
            {
                perScanCache[directory] = null;
            }
            return null;
        }

        public static string? FindSourceKey(string directory)
        {
            string? current = directory;
            for (int depth = 0; depth < 6 && !string.IsNullOrEmpty(current); depth++)
            {
                string? marker = ProbeDirectoryMarker(current);
                if (marker != null)
                {
                    return marker;
                }

                current = Path.GetDirectoryName(current);
            }

            return null;
        }

        private static string? ProbeDirectoryMarker(string directory)
        {
            string managed = Path.Combine(directory, "Managed");
            string metadata = Path.Combine(directory, "il2cpp_data", "Metadata", "global-metadata.dat");
            bool hasManaged = Directory.Exists(managed);
            bool hasMetadata = File.Exists(metadata);
            if (hasManaged || hasMetadata)
            {
                return (hasManaged ? "M:" + managed : string.Empty) + (hasMetadata ? "|I:" + metadata : string.Empty);
            }

            return null;
        }

        public static bool HasMetadata(string sourceKey)
            => sourceKey.Contains("|I:", StringComparison.Ordinal) || sourceKey.StartsWith("I:", StringComparison.Ordinal);

        public static string? GetMetadataPath(string sourceKey)
            => GetPart(sourceKey, 'I');

        public static string? GetManagedDirectory(string sourceKey)
            => GetPart(sourceKey, 'M');

        public static string? GetDataDirectory(string sourceKey)
        {
            string? managed = GetManagedDirectory(sourceKey);
            if (managed != null)
            {
                return Path.GetDirectoryName(managed);
            }

            string? metadata = GetMetadataPath(sourceKey);
            return metadata == null ? null : Path.GetDirectoryName(Path.GetDirectoryName(Path.GetDirectoryName(metadata)));
        }

        private static string? GetPart(string sourceKey, char kind)
        {
            string prefix = kind + ":";
            foreach (string part in sourceKey.Split('|', StringSplitOptions.RemoveEmptyEntries))
            {
                if (part.StartsWith(prefix, StringComparison.Ordinal))
                {
                    return part[2..];
                }
            }

            return null;
        }

        public static bool IsBundleLikeFile(string? filePath)
            => !string.IsNullOrEmpty(filePath) && IsBundleLikeFile(filePath.AsSpan());

        public static bool IsBundleLikeFile(ReadOnlySpan<char> filePath)
        {
            if (filePath.IsEmpty)
            {
                return false;
            }

            ReadOnlySpan<char> extension = Path.GetExtension(filePath);
            foreach (string candidate in BundleExtensions)
            {
                if (extension.Equals(candidate.AsSpan(), StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            return false;
        }

        public static bool LooksLikePlainText(ReadOnlySpan<byte> sample)
        {
            if (sample.IsEmpty)
            {
                return false;
            }

            for (int i = 0; i < sample.Length; i++)
            {
                byte b = sample[i];
                if (b is not ((>= 0x20 and <= 0x7E) or (byte)'\t' or (byte)'\r' or (byte)'\n'))
                {
                    return false;
                }
            }

            return true;
        }

        public static IEnumerable<string> OrderAssemblyPaths(IEnumerable<string> paths)
        {
            return paths.OrderBy(static p => IsFrameworkAssembly(p) ? 1 : 0)
                .ThenBy(static p => p, StringComparer.OrdinalIgnoreCase);
        }

        private static bool IsFrameworkAssembly(string path)
        {
            string name = Path.GetFileName(path);
            return name.StartsWith("System", StringComparison.OrdinalIgnoreCase)
                || name.StartsWith("Microsoft", StringComparison.OrdinalIgnoreCase)
                || name.StartsWith("Mono", StringComparison.OrdinalIgnoreCase)
                || name.Equals("mscorlib.dll", StringComparison.OrdinalIgnoreCase)
                || name.Equals("netstandard.dll", StringComparison.OrdinalIgnoreCase);
        }
    }
}

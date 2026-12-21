using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using static AssetStudio.UnityBinaryVersionReader;

namespace AssetStudio;

internal static class UnityVersionSearch
{
    private static readonly string[] IgnoredExecutablePrefixes =
    {
        "UnityCrashHandler",
        "crashpad_handler",
        "unins",
        "KernelDumpAnalyzer",
        "ZFGameBrowser",
        "createdump"
    };

    // Keep source and configured project searches inside the existing ancestor scope.
    private const int AncestorSearchScope = 8;

    private static IEnumerable<string> SearchRoots(string? projectRoot, string sourcePath)
    {
        if (!string.IsNullOrWhiteSpace(projectRoot))
            yield return projectRoot;
        if (!string.IsNullOrWhiteSpace(sourcePath))
            yield return sourcePath;
    }

    internal static IEnumerable<string> PlayerDirectories(string? projectRoot, string sourcePath, CancellationToken token)
    {
        HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase);
        foreach (var root in SearchRoots(projectRoot, sourcePath))
        {
            foreach (var directory in Ancestors(root, token))
            {
                if (seen.Add(directory))
                    yield return directory;
            }
        }
    }

    private static IEnumerable<string> Ancestors(string root, CancellationToken token)
    {
        string directory = NormalizeUnityVersionSearchRoot(root);
        for (var depth = 0; directory.Length != 0; depth++)
        {
            token.ThrowIfCancellationRequested();
            // Deep StreamingAssets layouts can still identify their owning Data directory by name.
            // Never enumerate unrelated siblings beyond the normal ancestor search scope.
            if (depth < AncestorSearchScope)
                yield return directory;
            else if (IsDataDirectory(directory))
            {
                yield return directory;
                yield break;
            }
            try
            {
                directory = Directory.GetParent(directory)?.FullName ?? string.Empty;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            {
                yield break;
            }
        }
    }

    internal static IEnumerable<string> DataDirectories(string? projectRoot, string sourcePath, CancellationToken token)
    {
        HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase);
        HashSet<string> visited = new(StringComparer.OrdinalIgnoreCase);
        HashSet<string> expanded = new(StringComparer.OrdinalIgnoreCase);
        foreach (var root in SearchRoots(projectRoot, sourcePath))
        {
            bool first = true;
            foreach (var directory in Ancestors(root, token))
            {
                if (visited.Add(directory))
                {
                    if (TryAddUnityDataDirectoryCandidate(directory, seen, out var candidate))
                        yield return candidate;
                    foreach (var child in DataChildren(directory, token))
                    {
                        if (TryAddUnityDataDirectoryCandidate(child, seen, out candidate))
                            yield return candidate;
                    }
                }

                // Game builds may sit in a single platform-specific subfolder of the input root.
                if (first && expanded.Add(directory))
                {
                    foreach (var subDir in EnumerateDirectoriesSafe(directory, "*", token))
                    {
                        foreach (var child in DataChildren(subDir, token))
                        {
                            if (TryAddUnityDataDirectoryCandidate(child, seen, out var candidate))
                                yield return candidate;
                        }
                    }
                }
                first = false;
            }
        }
    }

    private static IEnumerable<string> DataChildren(string directory, CancellationToken token)
    {
        foreach (var child in EnumerateDirectoriesSafe(directory, "*_Data", token))
            yield return child;

        var data = Path.Combine(directory, "Data");
        if (Directory.Exists(data))
            yield return data;
    }

    private static string NormalizeUnityVersionSearchRoot(string path)
    {
        if (ArchiveContainerReader.TrySplitVirtualPath(path, out string containerPath, out _))
        {
            path = containerPath;
        }

        try
        {
            path = Path.GetFullPath(path);
        }
        catch
        {
            return "";
        }

        if (Directory.Exists(path))
        {
            return path;
        }

        var parent = Path.GetDirectoryName(path);
        return string.IsNullOrEmpty(parent) ? "" : parent;
    }

    private static IEnumerable<string> EnumerateDirectoriesSafe(string directory, string searchPattern, CancellationToken token)
    {
        if (string.IsNullOrEmpty(directory) || !Directory.Exists(directory))
        {
            yield break;
        }

        token.ThrowIfCancellationRequested();
        IEnumerator<string> children;
        try
        {
            children = Directory.EnumerateDirectories(directory, searchPattern, SearchOption.TopDirectoryOnly).GetEnumerator();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            yield break;
        }

        using (children)
        {
            while (true)
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    if (!children.MoveNext())
                        yield break;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    yield break;
                }
                yield return children.Current;
            }
        }
    }

    private static bool TryAddUnityDataDirectoryCandidate(string directory, HashSet<string> seen, out string candidate)
    {
        candidate = "";
        if (string.IsNullOrEmpty(directory))
        {
            return false;
        }

        try
        {
            directory = Path.GetFullPath(directory);
        }
        catch
        {
            return false;
        }

        if (!File.Exists(Path.Combine(directory, "globalgamemanagers"))
            && !File.Exists(Path.Combine(directory, "data.unity3d")))
        {
            return false;
        }

        if (!seen.Add(directory))
        {
            return false;
        }

        candidate = directory;
        return true;
    }

    internal static string ReadPlayerForDataDirectory(string dataDirectory, CancellationToken token)
    {
        if (string.IsNullOrEmpty(dataDirectory))
        {
            return "";
        }

        string? parentDir = null;
        try
        {
            parentDir = Directory.GetParent(dataDirectory)?.FullName;
        }
        catch
        {
        }

        if (!string.IsNullOrEmpty(parentDir))
        {
            var version = TryReadUnityVersionFromFileVersionInfo(Path.Combine(parentDir, "UnityPlayer.dll"));
            if (!string.IsNullOrEmpty(version))
            {
                return version;
            }
        }

        var dataDirDllVersion = TryReadUnityVersionFromFileVersionInfo(Path.Combine(dataDirectory, "UnityPlayer.dll"));
        if (!string.IsNullOrEmpty(dataDirDllVersion))
        {
            return dataDirDllVersion;
        }

        if (!string.IsNullOrEmpty(parentDir))
        {
            var folderName = Path.GetFileName(dataDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            if (!string.IsNullOrEmpty(folderName) && folderName.EndsWith("_Data", StringComparison.OrdinalIgnoreCase) && folderName.Length > 5)
            {
                var matchingExe = Path.Combine(parentDir, folderName.Substring(0, folderName.Length - 5) + ".exe");
                var exeVersion = TryReadUnityVersionFromFileVersionInfo(matchingExe);
                if (!string.IsNullOrEmpty(exeVersion))
                {
                    return exeVersion;
                }
            }

            try
            {
                foreach (var exePath in Directory.EnumerateFiles(parentDir, "*.exe", SearchOption.TopDirectoryOnly)
                    .OrderBy(static p => p, StringComparer.OrdinalIgnoreCase))
                {
                    token.ThrowIfCancellationRequested();
                    if (IsIgnoredExecutable(Path.GetFileName(exePath)))
                    {
                        continue;
                    }

                    var exeVersion = TryReadUnityVersionFromFileVersionInfo(exePath);
                    if (!string.IsNullOrEmpty(exeVersion))
                    {
                        return exeVersion;
                    }
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
            }
        }

        return "";
    }

    private static bool IsDataDirectory(string directory)
    {
        string name = Path.GetFileName(Path.TrimEndingDirectorySeparator(directory));
        return name.EndsWith("_Data", StringComparison.OrdinalIgnoreCase)
            || name.Equals("Data", StringComparison.OrdinalIgnoreCase);
    }

    internal static string ReadPlayerForDirectory(string directory, CancellationToken token)
    {
        if (string.IsNullOrEmpty(directory) || !Directory.Exists(directory))
        {
            return "";
        }

        var directDllVersion = TryReadUnityVersionFromFileVersionInfo(Path.Combine(directory, "UnityPlayer.dll"));
        if (!string.IsNullOrEmpty(directDllVersion))
        {
            return directDllVersion;
        }

        if (IsDataDirectory(directory))
        {
            var fallback = ReadPlayerForDataDirectory(directory, token);
            if (!string.IsNullOrEmpty(fallback))
            {
                return fallback;
            }
        }

        foreach (var childDataDir in DataChildren(directory, token))
        {
            var fallback = ReadPlayerForDataDirectory(childDataDir, token);
            if (!string.IsNullOrEmpty(fallback))
            {
                return fallback;
            }
        }

        foreach (var subDir in EnumerateDirectoriesSafe(directory, "*", token))
        {
            var nestedDllVersion = TryReadUnityVersionFromFileVersionInfo(Path.Combine(subDir, "UnityPlayer.dll"));
            if (!string.IsNullOrEmpty(nestedDllVersion))
            {
                return nestedDllVersion;
            }
        }

        return "";
    }

    private static bool IsIgnoredExecutable(string? fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName))
        {
            return true;
        }

        foreach (var prefix in IgnoredExecutablePrefixes)
        {
            if (fileName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }
}

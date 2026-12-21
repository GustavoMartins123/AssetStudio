using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using AssetStudio.Containers;

namespace AssetStudio;

internal sealed class ExternalFileResolver(AssetsManager manager)
{
    private static bool IsPathWithinDirectory(string? candidatePath, string? directoryPath)
    {
        if (string.IsNullOrEmpty(candidatePath) || string.IsNullOrEmpty(directoryPath))
        {
            return false;
        }

        try
        {
            var fullCandidate = Path.GetFullPath(candidatePath);
            var fullDirectory = Path.GetFullPath(directoryPath)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                + Path.DirectorySeparatorChar;
            var comparison = OperatingSystem.IsWindows()
                ? StringComparison.OrdinalIgnoreCase
                : StringComparison.Ordinal;
            return fullCandidate.StartsWith(fullDirectory, comparison);
        }
        catch
        {
            return false;
        }
    }

    internal void Enqueue(SerializedFile assetsFile, string path, LoadContext context)
    {
        var isVirtualArchivePath = ArchiveContainerReader.TrySplitVirtualPath(path, out _, out _);
        var readerDir = isVirtualArchivePath ? null : Path.GetDirectoryName(path);
        foreach (var sharedFile in assetsFile.m_Externals)
        {
            if (manager.IsCanceledOrSuperseded(context))
            {
                break;
            }

            var sharedFileName = sharedFile.fileName;
            if (string.IsNullOrEmpty(sharedFileName)
                || sharedFileName == "."
                || sharedFileName == ".."
                || sharedFileName.IndexOfAny(new[] { '/', '\\', ':' }) >= 0
                || string.IsNullOrEmpty(readerDir))
            {
                continue;
            }

            var sibling = assetsFile.GetStandaloneExternalPath(sharedFile);
            var dependencyKey = sibling ?? sharedFileName;
            bool containsShared = context.ImportFilesHash.ContainsKey(dependencyKey);

            if (!containsShared)
            {
                var sharedFilePath = Path.Combine(readerDir, sharedFileName);
                if (!IsPathWithinDirectory(sharedFilePath, readerDir))
                {
                    continue;
                }

                if (!manager.AutoLoadExternalDependencies)
                {
                    if (File.Exists(sharedFilePath))
                    {
                        context.SkippedExternalFiles.TryAdd(sharedFileName, 0);
                    }
                    continue;
                }

                bool containsNoExist = context.NoExistFiles.ContainsKey(sharedFilePath);

                if (!containsNoExist)
                {
                    if (sibling == null && !File.Exists(sharedFilePath))
                    {
                        var findFiles = ImportHelper.GetFilesSafe(readerDir, sharedFileName, true);
                        if (findFiles.Length > 0 && IsPathWithinDirectory(findFiles[0], readerDir))
                        {
                            sharedFilePath = findFiles[0];
                        }
                    }
                    if (File.Exists(sharedFilePath) && IsPathWithinDirectory(sharedFilePath, readerDir))
                    {
                        if (TryReserveExternalDependencySlot(context, dependencyKey, sharedFileName, assetsFile.m_Externals.Count))
                        {
                            context.ImportFiles.Add(sharedFilePath);
                            context.Queue.Enqueue(sharedFilePath);
                            Interlocked.Increment(ref context.TotalCount);
                            context.SignalQueueChanged();
                        }
                    }
                    else
                    {
                        context.NoExistFiles.TryAdd(sharedFilePath, 0);
                    }
                }
            }
        }
    }

    private bool TryReserveExternalDependencySlot(LoadContext context, string dependencyKey, string sharedFileName, int currentFileExternalsCount)
    {
        if (!manager.AutoLoadExternalDependencies)
        {
            context.SkippedExternalFiles.TryAdd(sharedFileName, 0);
            return false;
        }

        lock (context.CascadePromptLock)
        {
            if (context.ImportFilesHash.ContainsKey(dependencyKey))
            {
                return false;
            }

            if (manager.MaxAutoLoadExternalDependencies > 0 && context.EnqueuedExternalCount >= manager.MaxAutoLoadExternalDependencies)
            {
                context.SkippedExternalFiles.TryAdd(sharedFileName, 0);
                return false;
            }

            var callback = manager.ConfirmExternalCascadeCallback;
            if (context.AllowExternalCascadeGuard
                && callback != null
                && manager.ExternalCascadePromptThreshold > 0
                && context.EnqueuedExternalCount >= manager.ExternalCascadePromptThreshold)
            {
                if (context.CascadeDecision == 0)
                {
                    bool allow;
                    try
                    {
                        allow = callback(context.EnqueuedExternalCount, currentFileExternalsCount);
                    }
                    catch
                    {
                        allow = false;
                    }

                    context.CascadeDecision = allow ? 1 : -1;
                }

                if (context.CascadeDecision < 0)
                {
                    context.SkippedExternalFiles.TryAdd(sharedFileName, 0);
                    return false;
                }
            }

            if (!context.ImportFilesHash.TryAdd(dependencyKey, 0))
            {
                return false;
            }

            context.EnqueuedExternalCount++;
            return true;
        }
    }
}

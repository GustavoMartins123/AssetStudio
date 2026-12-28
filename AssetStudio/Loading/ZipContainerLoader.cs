using System;
using System.IO;
using System.IO.Compression;

namespace AssetStudio;

internal static class ZipContainerLoader
{
    internal static void Load(AssetContainerLoader traversal, FileReader reader, int containerDepth)
    {
        var manager = traversal.Manager;
        var context = traversal.Context;
        using var ownedReader = reader;
        manager.LogInfo("Loading " + reader.FileName, context);
        try
        {
            ContainerStreamExtraction.EnsureContainerNestingDepth(containerDepth, reader.FullPath, context);
            traversal.ThrowIfCanceled();
            SharedFileHandle? archiveSharedHandle = reader.BaseStream is FileStream { Name.Length: > 0 } archiveFileStream
                ? SharedFileHandle.Acquire(archiveFileStream.Name)
                : reader.BaseStream is SubStream { SharedHandle: { } parentSharedHandle }
                    ? parentSharedHandle.AddRef()
                    : null;
            long archiveBaseOffset = reader.BaseStream is SubStream parentSubStream ? parentSubStream.Offset : 0L;

            try
            {
                using var archive = new ZipArchive(reader.BaseStream, ZipArchiveMode.Read);
                var plan = new ZipEntryPlan(archive, reader, traversal);
                var storedEntries = archiveSharedHandle != null ? ZipStoredEntryIndex.TryCreate(reader.BaseStream) : null;
                if (!LoadSplitFiles(traversal, reader.FullPath, plan, containerDepth, archiveSharedHandle, archiveBaseOffset, storedEntries))
                {
                    return;
                }
                LoadEntries(traversal, reader, plan, containerDepth, archiveSharedHandle, archiveBaseOffset, storedEntries);
            }
            finally
            {
                archiveSharedHandle?.Release();
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception e)
        {
            long? byteOffset = AssetsManager.TryGetReaderPosition(reader);
            context.ReportLoadError($"Error while reading zip file {reader.FileName}", e, filePath: reader.FullPath, defaultStage: AssetOperationStage.Read, byteOffset: byteOffset);
        }
    }

    private static bool LoadSplitFiles(
        AssetContainerLoader traversal,
        string archiveVirtualRoot,
        ZipEntryPlan plan,
        int containerDepth,
        SharedFileHandle? archiveSharedHandle,
        long archiveBaseOffset,
        ZipStoredEntryIndex? storedEntries)
    {
        var context = traversal.Context;
        foreach (var (basePath, parts) in plan.SplitFiles)
        {
            traversal.ThrowIfCanceled();
            if (traversal.Budget?.IsExhausted == true)
            {
                break;
            }
            try
            {
                string virtualSplitPath = ArchiveContainerReader.FormatVirtualPath(archiveVirtualRoot, basePath);
                var entryReader = ZipSplitReader.Open(
                    traversal,
                    basePath,
                    virtualSplitPath,
                    parts,
                    archiveSharedHandle,
                    archiveBaseOffset,
                    storedEntries);
                LoadZipEntry(traversal, entryReader, entryReader.FileName, basePath, archiveVirtualRoot, containerDepth);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (InvalidDataException limitEx) when (AssetLimitViolation.TryExtract(limitEx,
                out var limitCode, out var limitStage, out var limitPath, out _))
            {
                context.ReportLoadError($"Error while reading zip split file {basePath}", limitEx,
                    filePath: limitPath ?? archiveVirtualRoot, defaultStage: limitStage);
                if (limitCode == AssetDiagnosticCode.NestedVolumeExceeded)
                {
                    return false;
                }
            }
            catch (Exception e)
            {
                context.ReportLoadError($"Error while reading zip split file {basePath}", e,
                    filePath: archiveVirtualRoot, defaultStage: AssetOperationStage.Decompression);
            }
        }
        return true;
    }

    private static void LoadEntries(AssetContainerLoader traversal, FileReader reader, ZipEntryPlan plan,
        int containerDepth, SharedFileHandle? archiveSharedHandle, long archiveBaseOffset, ZipStoredEntryIndex? storedEntries)
    {
        var context = traversal.Context;
        var archiveVirtualRoot = reader.FullPath;
        var validatedEntries = plan.Entries;

        // Pre-register sibling .resS/.resource files before loading .assets/.bundle entries so
        // sibling resource lookup inside the archive succeeds regardless of entry order.
        bool ProcessEntry(ZipArchiveEntry entry, string normalizedEntryPath, string entryName)
        {
            Stream? streamReader = null;
            string virtualEntryPath = ArchiveContainerReader.FormatVirtualPath(archiveVirtualRoot, normalizedEntryPath);
            try
            {
                if (archiveSharedHandle != null && storedEntries != null
                    && storedEntries.TryGetStoredData(entry.FullName, out var dataOffset, out var dataSize))
                {
                    context.AddNestedExtractedBytesOrThrow(dataSize, virtualEntryPath, AssetOperationStage.Read);
                    streamReader = new SubStream(archiveSharedHandle, checked(archiveBaseOffset + dataOffset), dataSize);
                }
                else
                {
                    using (Stream entryStream = entry.Open())
                    {
                        long entryLength = Math.Max(0L, entry.Length);
                        streamReader = ContainerStreamExtraction.CopyContainerEntryWithLimits(entryStream, virtualEntryPath, "zipentry", entryLength,
                            traversal.Budget, traversal.InMemoryLimit, context,
                            traversal.ThrowIfCanceled, declaredLength: entryLength,
                            compressedLength: entry.CompressedLength,
                            enforceDeclaredLength: true,
                            maxCompressionRatio: traversal.Manager.MaxZipCompressionRatio);
                    }
                }

                FileReader entryReader = new FileReader(virtualEntryPath, streamReader);
                streamReader = null; // ownership transferred to entryReader
                LoadZipEntry(traversal, entryReader, entryName, normalizedEntryPath, archiveVirtualRoot, containerDepth);
                return true;
            }
            catch (OperationCanceledException)
            {
                streamReader?.Dispose();
                throw;
            }
            catch (InvalidDataException limitEx) when (AssetLimitViolation.TryExtract(limitEx, out var limitCode, out var limitStage, out var limitPath, out _))
            {
                streamReader?.Dispose();
                context.ReportLoadError($"Error while reading zip entry {entry.FullName}", limitEx, filePath: limitPath ?? virtualEntryPath, defaultStage: limitStage);
                if (limitCode == AssetDiagnosticCode.NestedVolumeExceeded)
                {
                    return false;
                }
                return true;
            }
            catch (Exception e)
            {
                streamReader?.Dispose();
                context.ReportLoadError($"Error while reading zip entry {entry.FullName}", e, filePath: virtualEntryPath, defaultStage: AssetOperationStage.Decompression);
                return true;
            }
        }

        for (int pass = 0; pass < 2; pass++)
        {
            bool resourcePass = pass == 0;
            for (int i = 0; i < validatedEntries.Count; i++)
            {
                traversal.ThrowIfCanceled();
                if (traversal.Budget?.IsExhausted == true)
                {
                    break;
                }

                var (entry, normalizedEntryPath, entryName) = validatedEntries[i];
                bool isResource = AssetsManager.IsKnownResourceFileName(entryName);
                if (isResource != resourcePass)
                {
                    continue;
                }

                if (!ProcessEntry(entry, normalizedEntryPath, entryName))
                {
                    return;
                }
            }
        }
    }

    private static void LoadZipEntry(AssetContainerLoader traversal, FileReader reader, string entryName,
        string entryPath, string archiveVirtualRoot, int containerDepth)
    {
        var context = traversal.Context;
        var manager = traversal.Manager;
        if (reader.FileType == FileType.ResourceFile)
        {
            reader.Position = 0;
            int lastSlash = entryPath.LastIndexOf('/');
            if (lastSlash > 0)
            {
                string siblingDirOwner = ArchiveContainerReader.FormatVirtualPath(archiveVirtualRoot, entryPath.Substring(0, lastSlash));
                manager.RegisterResourceFileReader(reader, context, bundleOwnerPath: siblingDirOwner, entryName, entryPath, reader.FullPath);
            }
            manager.RegisterResourceFileReader(reader, context, bundleOwnerPath: archiveVirtualRoot, entryName, entryPath, reader.FullPath);
        }
        else if (reader.FileType == FileType.AssetsFile)
        {
            int lastSlash = entryPath.LastIndexOf('/');
            string scopeOwner = lastSlash > 0
                ? ArchiveContainerReader.FormatVirtualPath(archiveVirtualRoot, entryPath.Substring(0, lastSlash))
                : archiveVirtualRoot;
            manager.LoadAssetsFromMemory(reader, context, originalPath: scopeOwner);
        }
        else
        {
            traversal.Dispatch(reader, containerDepth);
        }
    }
}

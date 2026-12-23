using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;

namespace AssetStudio;

internal static class ZipSplitReader
{
    internal static long GetCombinedLength(string basePath, List<(int Index, ZipArchiveEntry Entry)> parts)
    {
        parts.Sort(static (left, right) => left.Index.CompareTo(right.Index));
        long totalSize = 0;
        for (int i = 0; i < parts.Count; i++)
        {
            var (index, part) = parts[i];
            if (index != i)
            {
                throw new InvalidDataException($"ZIP split file '{basePath}' has missing or duplicate parts.");
            }
            totalSize = checked(totalSize + part.Length);
        }
        return totalSize;
    }

    internal static FileReader Open(
        AssetContainerLoader traversal,
        string basePath,
        string virtualSplitPath,
        List<(int Index, ZipArchiveEntry Entry)> parts,
        SharedFileHandle? archiveSharedHandle = null,
        long archiveBaseOffset = 0L,
        ZipStoredEntryIndex? storedEntries = null)
    {
        var context = traversal.Context;
        long totalSize = GetCombinedLength(basePath, parts);
        long remainingBudget = context.Limits.MaxNestedContainerExtractedBytes - context.NestedExtractedBytes;
        if (remainingBudget <= 0 || totalSize > remainingBudget)
        {
            throw AssetLimitViolation.Create(
                AssetDiagnosticCode.NestedVolumeExceeded,
                AssetOperationStage.Decompression,
                $"Extracting '{virtualSplitPath}' would exceed the configured nested container limit of {context.Limits.MaxNestedContainerExtractedBytes} bytes.",
                virtualSplitPath);
        }

        var extractionBudget = traversal.Budget;
        extractionBudget?.EnsureRoomFor(totalSize, virtualSplitPath);

        if (archiveSharedHandle != null && storedEntries != null && parts.Count > 0)
        {
            var partSlices = new (long Offset, long Length)[parts.Count];
            bool allStored = true;
            long storedTotal = 0;
            for (int i = 0; i < parts.Count; i++)
            {
                var (_, part) = parts[i];
                if (!storedEntries.TryGetStoredData(part.FullName, out long dataOffset, out long dataSize)
                    || dataSize != part.Length)
                {
                    allStored = false;
                    break;
                }

                partSlices[i] = (checked(archiveBaseOffset + dataOffset), dataSize);
                storedTotal = checked(storedTotal + dataSize);
            }

            if (allStored)
            {
                context.AddNestedExtractedBytesOrThrow(storedTotal, virtualSplitPath, AssetOperationStage.Read);
                var compositeStream = new CompositeSplitStream(archiveSharedHandle, partSlices);
                try
                {
                    return new FileReader(virtualSplitPath, compositeStream);
                }
                catch
                {
                    compositeStream.Dispose();
                    throw;
                }
            }
        }

        long inMemoryLimit = traversal.InMemoryLimit;
        Stream splitStream = ContainerStreamExtraction.ShouldExtractToTemporaryFile(totalSize, context, inMemoryLimit)
            ? BundleFile.CreateTemporaryStream(virtualSplitPath, "split", totalSize)
            : new SegmentedBufferStream();

        try
        {
            long totalWritten = 0;
            var copyBuffer = System.Buffers.ArrayPool<byte>.Shared.Rent(128 * 1024);
            try
            {
                foreach (var (_, part) in parts)
                {
                    traversal.ThrowIfCanceled();
                    using Stream entryStream = part.Open();
                    long declaredPartLength = part.Length;
                    long partBytesWritten = 0;
                    int bytesRead;
                    while ((bytesRead = entryStream.Read(copyBuffer, 0, copyBuffer.Length)) > 0)
                    {
                        traversal.ThrowIfCanceled();
                        partBytesWritten += bytesRead;
                        totalWritten = checked(totalWritten + bytesRead);
                        extractionBudget?.Add(bytesRead, virtualSplitPath);
                        context.AddNestedExtractedBytesOrThrow(bytesRead, virtualSplitPath, AssetOperationStage.Decompression);
                        if (partBytesWritten > declaredPartLength)
                        {
                            throw new InvalidDataException($"ZIP split part '{part.FullName}' exceeds its declared length.");
                        }
                        if (splitStream is SegmentedBufferStream && ContainerStreamExtraction.ShouldExtractToTemporaryFile(totalWritten, context, inMemoryLimit))
                        {
                            splitStream = ContainerStreamExtraction.SpillToDisk(splitStream, virtualSplitPath, "split", Math.Max(totalSize, totalWritten));
                        }
                        splitStream.Write(copyBuffer, 0, bytesRead);
                    }
                    if (partBytesWritten != declaredPartLength)
                    {
                        throw new EndOfStreamException($"ZIP split part '{part.FullName}' ended before its declared length.");
                    }
                }
            }
            finally
            {
                System.Buffers.ArrayPool<byte>.Shared.Return(copyBuffer);
            }
            if (splitStream is SegmentedBufferStream)
            {
                context.AddInMemoryExtractedBytes(totalWritten);
            }

            splitStream.Seek(0, SeekOrigin.Begin);
            return new FileReader(virtualSplitPath, splitStream);
        }
        catch
        {
            splitStream.Dispose();
            throw;
        }
    }
}

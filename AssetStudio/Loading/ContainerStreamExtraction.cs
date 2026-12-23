using System;
using System.IO;
using System.IO.Compression;
using AssetStudio.Security;

namespace AssetStudio;

internal static class ContainerStreamExtraction
{
    internal static bool ShouldExtractToTemporaryFile(long size, LoadContext? context, long inMemoryLimit)
    {
        return BundleFile.ShouldUseTemporaryStream(size) || size > inMemoryLimit - (context?.InMemoryExtractedBytes ?? 0);
    }

    internal static void EnsureContainerNestingDepth(int containerDepth, string sourcePath, LoadContext context)
    {
        if (containerDepth > context.Limits.MaxContainerNestingDepth)
        {
            throw AssetLimitViolation.Create(
                AssetDiagnosticCode.NestingDepthExceeded,
                AssetOperationStage.Read,
                $"Container nesting depth {containerDepth} exceeds configured limit ({context.Limits.MaxContainerNestingDepth}) while opening '{sourcePath}'.",
                sourcePath);
        }
    }

    internal static FileReader DecompressContainerStream(FileReader reader, bool isBrotli, long maxDecompressedBytes)
    {
        using var input = reader;
        return DecompressContainerStream(reader, isBrotli,
            ContainerExtractionBudget.For(reader), MemoryBudgetPolicy.DefaultMaxDecompressionMemoryBytes,
            maxDecompressedBytes: maxDecompressedBytes);
    }

    internal static Stream SpillToDisk(Stream output, string sourcePath, string kind, long expectedLength)
    {
        var tempStream = BundleFile.CreateTemporaryStream(sourcePath, kind, expectedLength);
        try
        {
            if (output is SegmentedBufferStream segmented)
            {
                segmented.SpillToStream(tempStream);
            }
            else
            {
                output.Position = 0;
                output.CopyTo(tempStream);
            }
        }
        catch
        {
            tempStream.Dispose();
            throw;
        }
        output.Dispose();
        return tempStream;
    }

    internal static FileReader DecompressContainerStream(
        FileReader reader,
        bool isBrotli,
        ContainerExtractionBudget? extractionBudget,
        long inMemoryLimit,
        LoadContext? context = null,
        Action? checkCancellation = null,
        long maxDecompressedBytes = long.MaxValue)
    {
        using Stream decompressor = isBrotli
            ? new BrotliStream(reader.BaseStream, CompressionMode.Decompress, leaveOpen: true)
            : new GZipStream(reader.BaseStream, CompressionMode.Decompress, leaveOpen: true);
        Stream stream;
        try
        {
            stream = CopyContainerEntryWithLimits(
                decompressor,
                reader.FullPath,
                isBrotli ? "brotli" : "gzip",
                reader.BaseStream.CanSeek ? reader.BaseStream.Length : 4096L,
                extractionBudget,
                inMemoryLimit,
                context,
                checkCancellation,
                maxDecompressedBytes: maxDecompressedBytes);
        }
        catch (InvalidOperationException ex) when (isBrotli && ex is not MemoryPressureException)
        {
            // BrotliStream reports corrupt input as InvalidOperationException ("Decoder ran into invalid data"),
            // unlike GZipStream which uses InvalidDataException. Normalize so callers see a malformed-input error.
            throw new InvalidDataException($"Corrupt brotli stream '{Path.GetFileName(reader.FullPath)}': {ex.Message}", ex);
        }
        return AssetInputReader.OpenOwned(reader.FullPath, stream);
    }

    internal static Stream CopyContainerEntryWithLimits(
        Stream source,
        string sourcePath,
        string kind,
        long sizeHintBytes,
        ContainerExtractionBudget? extractionBudget,
        long inMemoryLimit,
        LoadContext? context,
        Action? checkCancellation,
        long declaredLength = 0,
        long maxDecompressedBytes = long.MaxValue,
        long compressedLength = -1,
        bool enforceDeclaredLength = false,
        double maxCompressionRatio = 0.0)
    {
        extractionBudget?.EnsureRoomFor(declaredLength, sourcePath);
        if (enforceDeclaredLength && declaredLength >= 0 && maxCompressionRatio >= 1.0 && compressedLength >= 0)
        {
            SafePathGuard.ValidateDecompressionBudget(
                compressedLength,
                declaredLength,
                maxDecompressedBytes,
                maxCompressionRatio,
                declaredUncompressedBytes: declaredLength,
                minBytesForRatioCheck: 256 * 1024);
        }
        long remainingNestedBudget = context == null
            ? long.MaxValue
            : context.Limits.MaxNestedContainerExtractedBytes - context.NestedExtractedBytes;
        if (context != null && remainingNestedBudget <= 0)
        {
            throw AssetLimitViolation.Create(
                AssetDiagnosticCode.NestedVolumeExceeded,
                AssetOperationStage.Decompression,
                $"Cumulative extracted volume from nested containers ({context.NestedExtractedBytes} bytes) exceeds configured limit ({context.Limits.MaxNestedContainerExtractedBytes} bytes) while reading '{sourcePath}'.",
                sourcePath);
        }

        Stream output = declaredLength > 0 && ShouldExtractToTemporaryFile(declaredLength, context, inMemoryLimit)
            ? BundleFile.CreateTemporaryStream(sourcePath, kind, declaredLength)
            : new SegmentedBufferStream();
        var buffer = System.Buffers.ArrayPool<byte>.Shared.Rent(128 * 1024);
        try
        {
            long totalWritten = 0;
            int bytesRead;
            while ((bytesRead = source.Read(buffer, 0, buffer.Length)) > 0)
            {
                checkCancellation?.Invoke();
                extractionBudget?.Add(bytesRead, sourcePath);
                context?.AddNestedExtractedBytesOrThrow(bytesRead, sourcePath, AssetOperationStage.Decompression);
                if (bytesRead > maxDecompressedBytes - totalWritten)
                {
                    throw AssetLimitViolation.Create(
                        AssetDiagnosticCode.NestedVolumeExceeded,
                        AssetOperationStage.Decompression,
                        $"Decompressed {kind} stream '{Path.GetFileName(sourcePath)}' exceeds its configured limit of {maxDecompressedBytes} bytes.",
                        sourcePath);
                }
                totalWritten += bytesRead;

                if (enforceDeclaredLength || (maxCompressionRatio >= 1.0 && compressedLength >= 0))
                {
                    SafePathGuard.ValidateDecompressionBudget(
                        compressedLength >= 0 ? compressedLength : 1L,
                        totalWritten,
                        maxDecompressedBytes,
                        maxCompressionRatio,
                        declaredUncompressedBytes: enforceDeclaredLength ? declaredLength : -1L,
                        minBytesForRatioCheck: 256 * 1024);
                }

                if (output is SegmentedBufferStream && ShouldExtractToTemporaryFile(totalWritten, context, inMemoryLimit))
                {
                    output = SpillToDisk(output, sourcePath, kind, Math.Max(declaredLength, totalWritten));
                }

                output.Write(buffer, 0, bytesRead);
            }

            output.Position = 0;
            if (output is SegmentedBufferStream)
            {
                context?.AddInMemoryExtractedBytes(totalWritten);
            }

            return output;
        }
        catch
        {
            output.Dispose();
            throw;
        }
        finally
        {
            System.Buffers.ArrayPool<byte>.Shared.Return(buffer);
        }
    }
}

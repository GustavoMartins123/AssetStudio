#nullable enable
using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Threading;

namespace AssetStudio.Editing;

public enum ExternalResourceAssetKind
{
    Generic = 0,
    Texture2D = 1,
    AudioClip = 2,
    Mesh = 3
}

public enum ExternalResourceWriteMode
{
    AppendAligned = 0,
    ReplaceInPlaceOrAppend = 1,
    ReplaceRangeAndShift = 2
}

public sealed record ExternalResourceDescriptor(
    long Offset,
    long Size,
    string Path,
    ExternalResourceAssetKind AssetKind)
{
    public StreamingInfo ToStreamingInfo(bool use64BitOffset = true)
    {
        if (Offset < 0)
        {
            throw new InvalidDataException($"Streamed resource offset cannot be negative: {Offset}.");
        }
        if (!use64BitOffset && Offset > uint.MaxValue)
        {
            throw new OverflowException(
                $"StreamingInfo.offset ({Offset}) exceeds 32-bit UInt32 limit ({uint.MaxValue}) required for Unity < 2020.");
        }
        if (Size < 0 || Size > uint.MaxValue)
        {
            throw new NotSupportedException($"StreamingInfo.size must fit in UInt32 (got {Size} bytes).");
        }
        if (string.IsNullOrWhiteSpace(Path))
        {
            throw new InvalidDataException("Streamed resource path cannot be empty.");
        }

        return new StreamingInfo
        {
            offset = Offset,
            size = checked((uint)Size),
            path = Path
        };
    }

    public static string FormatArchivePath(string bundleEntryName, string resourceFileName)
    {
        if (string.IsNullOrWhiteSpace(bundleEntryName))
        {
            throw new ArgumentException("Bundle entry name is required.", nameof(bundleEntryName));
        }
        if (string.IsNullOrWhiteSpace(resourceFileName))
        {
            throw new ArgumentException("Resource file name is required.", nameof(resourceFileName));
        }

        string entry = bundleEntryName.Trim().Trim('/');
        string file = System.IO.Path.GetFileName(resourceFileName.Trim());
        return $"archive:/{entry}/{file}";
    }
}

public sealed record ExternalResourceUntouchedRangeDigest(
    long SourceOffset,
    long OutputOffset,
    long Length,
    string SourceSha256,
    string OutputSha256)
{
    public bool Matches => string.Equals(SourceSha256, OutputSha256, StringComparison.Ordinal);
}

public sealed record ExternalResourcePatchRequest
{
    public string? SourceResourcePath { get; init; }
    public required string OutputResourcePath { get; init; }
    public string? PayloadFilePath { get; init; }
    public Func<Stream>? PayloadStreamFactory { get; init; }
    public Stream? PayloadStream { get; init; }
    public bool LeavePayloadStreamOpen { get; init; } = true;
    public long? ExpectedPayloadLength { get; init; }
    public ExternalResourceAssetKind AssetKind { get; init; } = ExternalResourceAssetKind.Generic;
    public ExternalResourceWriteMode WriteMode { get; init; } = ExternalResourceWriteMode.AppendAligned;
    public int Alignment { get; init; } = ExternalResourceStreamPatcher.DefaultAlignment;
    public long? ExistingOffset { get; init; }
    public long? ExistingSize { get; init; }
    public string? DescriptorPath { get; init; }
    public string? BundleEntryName { get; init; }
    public bool OverwriteOutput { get; init; }
    public long MaxOffset { get; init; } = long.MaxValue;

    public static ExternalResourcePatchRequest FromFile(
        string? sourceResourcePath,
        string outputResourcePath,
        string payloadFilePath,
        ExternalResourceAssetKind assetKind,
        ExternalResourceWriteMode writeMode = ExternalResourceWriteMode.AppendAligned,
        int alignment = ExternalResourceStreamPatcher.DefaultAlignment,
        long? existingOffset = null,
        long? existingSize = null,
        string? descriptorPath = null,
        string? bundleEntryName = null,
        bool overwriteOutput = false,
        long maxOffset = long.MaxValue)
    {
        if (string.IsNullOrWhiteSpace(payloadFilePath))
        {
            throw new ArgumentException("Payload file path is required.", nameof(payloadFilePath));
        }

        return new ExternalResourcePatchRequest
        {
            SourceResourcePath = sourceResourcePath,
            OutputResourcePath = outputResourcePath,
            PayloadFilePath = Path.GetFullPath(payloadFilePath),
            AssetKind = assetKind,
            WriteMode = writeMode,
            Alignment = alignment,
            ExistingOffset = existingOffset,
            ExistingSize = existingSize,
            DescriptorPath = descriptorPath,
            BundleEntryName = bundleEntryName,
            OverwriteOutput = overwriteOutput,
            MaxOffset = maxOffset
        };
    }

    public static ExternalResourcePatchRequest FromStream(
        string? sourceResourcePath,
        string outputResourcePath,
        Stream payloadStream,
        ExternalResourceAssetKind assetKind,
        bool leaveOpen = true,
        long? expectedPayloadLength = null,
        ExternalResourceWriteMode writeMode = ExternalResourceWriteMode.AppendAligned,
        int alignment = ExternalResourceStreamPatcher.DefaultAlignment,
        long? existingOffset = null,
        long? existingSize = null,
        string? descriptorPath = null,
        string? bundleEntryName = null,
        bool overwriteOutput = false,
        long maxOffset = long.MaxValue)
    {
        ArgumentNullException.ThrowIfNull(payloadStream);
        return new ExternalResourcePatchRequest
        {
            SourceResourcePath = sourceResourcePath,
            OutputResourcePath = outputResourcePath,
            PayloadStream = payloadStream,
            LeavePayloadStreamOpen = leaveOpen,
            ExpectedPayloadLength = expectedPayloadLength,
            AssetKind = assetKind,
            WriteMode = writeMode,
            Alignment = alignment,
            ExistingOffset = existingOffset,
            ExistingSize = existingSize,
            DescriptorPath = descriptorPath,
            BundleEntryName = bundleEntryName,
            OverwriteOutput = overwriteOutput,
            MaxOffset = maxOffset
        };
    }

    public static ExternalResourcePatchRequest FromStreamFactory(
        string? sourceResourcePath,
        string outputResourcePath,
        Func<Stream> payloadStreamFactory,
        ExternalResourceAssetKind assetKind,
        long? expectedPayloadLength = null,
        ExternalResourceWriteMode writeMode = ExternalResourceWriteMode.AppendAligned,
        int alignment = ExternalResourceStreamPatcher.DefaultAlignment,
        long? existingOffset = null,
        long? existingSize = null,
        string? descriptorPath = null,
        string? bundleEntryName = null,
        bool overwriteOutput = false,
        long maxOffset = long.MaxValue)
    {
        ArgumentNullException.ThrowIfNull(payloadStreamFactory);
        return new ExternalResourcePatchRequest
        {
            SourceResourcePath = sourceResourcePath,
            OutputResourcePath = outputResourcePath,
            PayloadStreamFactory = payloadStreamFactory,
            ExpectedPayloadLength = expectedPayloadLength,
            AssetKind = assetKind,
            WriteMode = writeMode,
            Alignment = alignment,
            ExistingOffset = existingOffset,
            ExistingSize = existingSize,
            DescriptorPath = descriptorPath,
            BundleEntryName = bundleEntryName,
            OverwriteOutput = overwriteOutput,
            MaxOffset = maxOffset
        };
    }

    public static ExternalResourcePatchRequest FromBytes(
        string? sourceResourcePath,
        string outputResourcePath,
        byte[] payloadBytes,
        ExternalResourceAssetKind assetKind,
        ExternalResourceWriteMode writeMode = ExternalResourceWriteMode.AppendAligned,
        int alignment = ExternalResourceStreamPatcher.DefaultAlignment,
        long? existingOffset = null,
        long? existingSize = null,
        string? descriptorPath = null,
        string? bundleEntryName = null,
        bool overwriteOutput = false,
        long maxOffset = long.MaxValue)
    {
        ArgumentNullException.ThrowIfNull(payloadBytes);
        return new ExternalResourcePatchRequest
        {
            SourceResourcePath = sourceResourcePath,
            OutputResourcePath = outputResourcePath,
            PayloadStreamFactory = () => new ReadOnlyMemoryStream(payloadBytes),
            ExpectedPayloadLength = payloadBytes.LongLength,
            AssetKind = assetKind,
            WriteMode = writeMode,
            Alignment = alignment,
            ExistingOffset = existingOffset,
            ExistingSize = existingSize,
            DescriptorPath = descriptorPath,
            BundleEntryName = bundleEntryName,
            OverwriteOutput = overwriteOutput,
            MaxOffset = maxOffset
        };
    }
}

public sealed record ExternalResourcePatchResult(
    string OutputResourcePath,
    long SourceLength,
    long OutputLength,
    long ByteDelta,
    ExternalResourceDescriptor Descriptor,
    StreamingInfo? StreamingInfo,
    ExternalResourceWriteMode EffectiveWriteMode,
    int Alignment,
    string WrittenPayloadSha256,
    string OutputFileSha256,
    IReadOnlyList<ExternalResourceUntouchedRangeDigest> UntouchedRangeVerifications)
{
    public bool AllUntouchedRangesVerified
    {
        get
        {
            for (int i = 0; i < UntouchedRangeVerifications.Count; i++)
            {
                if (!UntouchedRangeVerifications[i].Matches)
                {
                    return false;
                }
            }
            return true;
        }
    }
}

public sealed record ExternalResourceBatchOperation
{
    public string? Key { get; init; }
    public string? PayloadFilePath { get; init; }
    public Func<Stream>? PayloadStreamFactory { get; init; }
    public long? ExpectedPayloadLength { get; init; }
    public ExternalResourceAssetKind AssetKind { get; init; } = ExternalResourceAssetKind.Generic;
    public ExternalResourceWriteMode WriteMode { get; init; } = ExternalResourceWriteMode.AppendAligned;
    public int Alignment { get; init; } = ExternalResourceStreamPatcher.DefaultAlignment;
    public long? ExistingOffset { get; init; }
    public long? ExistingSize { get; init; }
    public string? DescriptorPath { get; init; }
    public string? BundleEntryName { get; init; }
    public long MaxOffset { get; init; } = long.MaxValue;
}

public sealed record ExternalResourceBatchPatchResult(
    string OutputResourcePath,
    long SourceLength,
    long OutputLength,
    string OutputFileSha256,
    IReadOnlyList<ExternalResourceDescriptor> Descriptors,
    IReadOnlyList<string> WrittenPayloadSha256s,
    IReadOnlyList<ExternalResourceUntouchedRangeDigest> UntouchedRangeVerifications);

/// <summary>
/// Streaming sidecar writer for Unity .resS and .resource payload files.
/// Supports append and in-place/shifted replacement for Texture2D, AudioClip, and Mesh payloads
/// using pooled fixed-size buffers, alignment preservation, descriptor emission, atomic temp replacement,
/// and untouched-range SHA-256 verification without buffering full files in memory.
/// </summary>
public static class ExternalResourceStreamPatcher
{
    public const int DefaultBufferSize = 128 * 1024;
    public const int DefaultAlignment = 16;

    public static ExternalResourcePatchResult PatchResource(
        ExternalResourcePatchRequest request,
        long maxOffset = long.MaxValue)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (maxOffset < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxOffset), "MaxOffset cannot be negative.");
        }
        ValidateRequest(request, out string? fullSourcePath, out string fullOutputPath, out bool sourceExists, out long sourceLength);

        long effectiveMaxOffset = Math.Min(request.MaxOffset, maxOffset);
        string descriptorPath = ResolveDescriptorPath(request.DescriptorPath, request.BundleEntryName, fullOutputPath);
        long? knownPayloadLength = ResolveKnownPayloadLength(request);

        ExternalResourceWriteMode effectiveMode = DetermineEffectiveWriteMode(
            request.WriteMode,
            sourceExists,
            sourceLength,
            request.ExistingOffset,
            request.ExistingSize,
            request.Alignment,
            knownPayloadLength);

        long plannedOffset = effectiveMode switch
        {
            ExternalResourceWriteMode.AppendAligned => AlignUp(sourceLength, request.Alignment),
            ExternalResourceWriteMode.ReplaceInPlaceOrAppend => request.ExistingOffset!.Value,
            ExternalResourceWriteMode.ReplaceRangeAndShift => AlignUp(request.ExistingOffset!.Value, request.Alignment),
            _ => AlignUp(sourceLength, request.Alignment)
        };
        if (plannedOffset > effectiveMaxOffset)
        {
            throw new OverflowException(
                $"Planned external resource offset ({plannedOffset}) exceeds configured maximum representable offset ({effectiveMaxOffset}).");
        }

        string parentDir = Path.GetDirectoryName(fullOutputPath)
            ?? throw new ArgumentException($"Invalid output path: '{fullOutputPath}'.", nameof(request));
        Directory.CreateDirectory(parentDir);

        string tempOutputPath = $"{fullOutputPath}.{Guid.NewGuid():N}.tmp";
        try
        {
            long writtenOffset;
            long writtenSize;
            long outputLength;
            string writtenPayloadSha;
            string outputFileSha;
            var plannedUntouchedRanges = new List<(long SourceOffset, long OutputOffset, long Length)>(2);
            long zeroPadStart = -1;
            long zeroPadLength = 0;

            using (var tempFs = new FileStream(
                tempOutputPath,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                DefaultBufferSize,
                FileOptions.SequentialScan))
            using (var outputHasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
            {
                if (effectiveMode == ExternalResourceWriteMode.AppendAligned)
                {
                    if (sourceExists && sourceLength > 0)
                    {
                        using var srcFs = OpenSequentialRead(fullSourcePath!);
                        StreamCopyRange(srcFs, 0, sourceLength, tempFs, outputHasher, null);
                        plannedUntouchedRanges.Add((0, 0, sourceLength));
                    }

                    writtenOffset = AlignUp(sourceLength, request.Alignment);
                    long padBytes = writtenOffset - sourceLength;
                    if (padBytes > 0)
                    {
                        zeroPadStart = sourceLength;
                        zeroPadLength = padBytes;
                        WriteZeroBytes(tempFs, padBytes, outputHasher);
                    }

                    (writtenSize, writtenPayloadSha) = WritePayloadStream(request, tempFs, outputHasher);
                    outputLength = writtenOffset + writtenSize;
                }
                else if (effectiveMode == ExternalResourceWriteMode.ReplaceInPlaceOrAppend)
                {
                    long existingOffset = request.ExistingOffset!.Value;
                    long existingSize = request.ExistingSize!.Value;
                    long existingEnd = checked(existingOffset + existingSize);

                    using var srcFs = OpenSequentialRead(fullSourcePath!);
                    if (existingOffset > 0)
                    {
                        StreamCopyRange(srcFs, 0, existingOffset, tempFs, outputHasher, null);
                        plannedUntouchedRanges.Add((0, 0, existingOffset));
                    }

                    writtenOffset = existingOffset;
                    (writtenSize, writtenPayloadSha) = WritePayloadStream(request, tempFs, outputHasher);
                    if (writtenSize > existingSize)
                    {
                        throw new InvalidDataException(
                            $"Streamed payload length ({writtenSize} bytes) exceeded in-place slot ({existingSize} bytes).");
                    }

                    long slack = existingSize - writtenSize;
                    if (slack > 0)
                    {
                        zeroPadStart = writtenOffset + writtenSize;
                        zeroPadLength = slack;
                        WriteZeroBytes(tempFs, slack, outputHasher);
                    }

                    long suffixLen = sourceLength - existingEnd;
                    if (suffixLen > 0)
                    {
                        StreamCopyRange(srcFs, existingEnd, suffixLen, tempFs, outputHasher, null);
                        plannedUntouchedRanges.Add((existingEnd, existingEnd, suffixLen));
                    }

                    outputLength = sourceLength;
                }
                else // ReplaceRangeAndShift
                {
                    long existingOffset = request.ExistingOffset!.Value;
                    long existingSize = request.ExistingSize!.Value;
                    long existingEnd = checked(existingOffset + existingSize);

                    using var srcFs = OpenSequentialRead(fullSourcePath!);
                    if (existingOffset > 0)
                    {
                        StreamCopyRange(srcFs, 0, existingOffset, tempFs, outputHasher, null);
                        plannedUntouchedRanges.Add((0, 0, existingOffset));
                    }

                    writtenOffset = AlignUp(existingOffset, request.Alignment);
                    long prePad = writtenOffset - existingOffset;
                    if (prePad > 0)
                    {
                        WriteZeroBytes(tempFs, prePad, outputHasher);
                    }

                    (writtenSize, writtenPayloadSha) = WritePayloadStream(request, tempFs, outputHasher);
                    long afterPayload = writtenOffset + writtenSize;

                    long suffixLen = sourceLength - existingEnd;
                    if (suffixLen > 0)
                    {
                        long suffixOutputOffset = (existingEnd % request.Alignment == 0)
                            ? AlignUp(afterPayload, request.Alignment)
                            : afterPayload;
                        long postPad = suffixOutputOffset - afterPayload;
                        if (postPad > 0)
                        {
                            zeroPadStart = afterPayload;
                            zeroPadLength = postPad;
                            WriteZeroBytes(tempFs, postPad, outputHasher);
                        }

                        StreamCopyRange(srcFs, existingEnd, suffixLen, tempFs, outputHasher, null);
                        plannedUntouchedRanges.Add((existingEnd, suffixOutputOffset, suffixLen));
                        outputLength = suffixOutputOffset + suffixLen;
                    }
                    else
                    {
                        outputLength = afterPayload;
                    }
                }

                tempFs.Flush(flushToDisk: true);
                outputFileSha = Convert.ToHexStringLower(outputHasher.GetHashAndReset());
            }

            // Independent streaming read-back verification before atomic replacement.
            VerifyWrittenTempFile(
                fullSourcePath,
                sourceExists,
                tempOutputPath,
                outputLength,
                outputFileSha,
                writtenOffset,
                writtenSize,
                writtenPayloadSha,
                request.Alignment,
                zeroPadStart,
                zeroPadLength,
                plannedUntouchedRanges,
                out var verifiedUntouchedDigests);

            File.Move(tempOutputPath, fullOutputPath, overwrite: request.OverwriteOutput);

            var descriptor = new ExternalResourceDescriptor(
                Offset: writtenOffset,
                Size: writtenSize,
                Path: descriptorPath,
                AssetKind: request.AssetKind);

            StreamingInfo? streamingInfo = request.AssetKind is ExternalResourceAssetKind.Texture2D or ExternalResourceAssetKind.Mesh
                && writtenSize <= uint.MaxValue
                    ? descriptor.ToStreamingInfo(use64BitOffset: effectiveMaxOffset > uint.MaxValue)
                    : null;

            return new ExternalResourcePatchResult(
                OutputResourcePath: fullOutputPath,
                SourceLength: sourceLength,
                OutputLength: outputLength,
                ByteDelta: outputLength - sourceLength,
                Descriptor: descriptor,
                StreamingInfo: streamingInfo,
                EffectiveWriteMode: effectiveMode,
                Alignment: request.Alignment,
                WrittenPayloadSha256: writtenPayloadSha,
                OutputFileSha256: outputFileSha,
                UntouchedRangeVerifications: verifiedUntouchedDigests);
        }
        finally
        {
            TryDeleteQuietly(tempOutputPath);
        }
    }

    public static ExternalResourceBatchPatchResult PatchResourceBatch(
        string? sourceResourcePath,
        string outputResourcePath,
        IReadOnlyList<ExternalResourceBatchOperation> operations,
        bool overwriteOutput = false,
        long maxOffset = long.MaxValue)
    {
        ArgumentNullException.ThrowIfNull(operations);
        if (operations.Count == 0)
        {
            throw new ArgumentException("At least one external resource patch operation is required.", nameof(operations));
        }
        if (string.IsNullOrWhiteSpace(outputResourcePath))
        {
            throw new ArgumentException("Output resource path is required.", nameof(outputResourcePath));
        }
        if (maxOffset < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxOffset), "MaxOffset cannot be negative.");
        }

        string fullOutputPath = Path.GetFullPath(outputResourcePath);
        if (!overwriteOutput && File.Exists(fullOutputPath))
        {
            throw new IOException($"Output resource file already exists: '{fullOutputPath}'.");
        }

        string? fullSourcePath = string.IsNullOrWhiteSpace(sourceResourcePath) ? null : Path.GetFullPath(sourceResourcePath);
        bool sourceExists = fullSourcePath != null && File.Exists(fullSourcePath);
        long sourceLength = sourceExists ? new FileInfo(fullSourcePath!).Length : 0L;

        var inPlaceReplacements = new List<(int OpIndex, long Offset, long ExistingSize, long PayloadLength, ExternalResourceBatchOperation Op)>();
        var appendedOps = new List<(int OpIndex, ExternalResourceBatchOperation Op)>();

        for (int i = 0; i < operations.Count; i++)
        {
            var op = operations[i] ?? throw new ArgumentException($"Operation at index {i} is null.", nameof(operations));
            ValidateAlignment(op.Alignment);
            ValidateBatchOperationSource(op, i);
            if (op.MaxOffset < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(operations), $"Batch operation {i} MaxOffset cannot be negative.");
            }

            if (op.WriteMode == ExternalResourceWriteMode.ReplaceRangeAndShift)
            {
                throw new NotSupportedException("Batch patching supports AppendAligned and ReplaceInPlaceOrAppend modes.");
            }

            long? knownLen = ResolveKnownBatchPayloadLength(op);
            bool canInPlace = op.WriteMode == ExternalResourceWriteMode.ReplaceInPlaceOrAppend
                && sourceExists
                && op.ExistingOffset.HasValue
                && op.ExistingSize.HasValue
                && op.ExistingOffset.Value >= 0
                && op.ExistingSize.Value > 0
                && op.ExistingOffset.Value <= sourceLength - op.ExistingSize.Value
                && op.ExistingOffset.Value % op.Alignment == 0
                && knownLen.HasValue
                && knownLen.Value > 0
                && knownLen.Value <= op.ExistingSize.Value;

            if (canInPlace)
            {
                inPlaceReplacements.Add((i, op.ExistingOffset!.Value, op.ExistingSize!.Value, knownLen!.Value, op));
            }
            else
            {
                appendedOps.Add((i, op));
            }
        }

        inPlaceReplacements.Sort(static (a, b) => a.Offset.CompareTo(b.Offset));
        for (int i = 1; i < inPlaceReplacements.Count; i++)
        {
            long prevEnd = checked(inPlaceReplacements[i - 1].Offset + inPlaceReplacements[i - 1].ExistingSize);
            if (inPlaceReplacements[i].Offset < prevEnd)
            {
                throw new InvalidDataException("Overlapping in-place external resource replacement ranges detected.");
            }
        }

        foreach (var rep in inPlaceReplacements)
        {
            long opMaxOffset = Math.Min(rep.Op.MaxOffset, maxOffset);
            if (rep.Offset > opMaxOffset)
            {
                throw new OverflowException(
                    $"Batch operation {rep.OpIndex} in-place offset ({rep.Offset}) exceeds configured maximum representable offset ({opMaxOffset}).");
            }
        }

        long plannedAppendPos = sourceLength;
        foreach (var (opIndex, op) in appendedOps)
        {
            long opMaxOffset = Math.Min(op.MaxOffset, maxOffset);
            long plannedOffset = AlignUp(plannedAppendPos, op.Alignment);
            if (plannedOffset > opMaxOffset)
            {
                throw new OverflowException(
                    $"Batch operation {opIndex} planned append offset ({plannedOffset}) exceeds configured maximum representable offset ({opMaxOffset}).");
            }
            long? knownLen = ResolveKnownBatchPayloadLength(op);
            if (knownLen.HasValue && knownLen.Value > 0)
            {
                plannedAppendPos = checked(plannedOffset + knownLen.Value);
            }
            else
            {
                plannedAppendPos = plannedOffset;
            }
        }

        string parentDir = Path.GetDirectoryName(fullOutputPath)
            ?? throw new ArgumentException($"Invalid output path: '{fullOutputPath}'.", nameof(outputResourcePath));
        Directory.CreateDirectory(parentDir);

        string tempOutputPath = $"{fullOutputPath}.{Guid.NewGuid():N}.tmp";
        var descriptors = new ExternalResourceDescriptor[operations.Count];
        var payloadHashes = new string[operations.Count];
        var untouchedRanges = new List<(long SourceOffset, long OutputOffset, long Length)>();

        try
        {
            long outputLength;
            string outputFileSha;

            using (var tempFs = new FileStream(
                tempOutputPath,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                DefaultBufferSize,
                FileOptions.SequentialScan))
            using (var outputHasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
            {
                if (sourceExists && sourceLength > 0)
                {
                    using var srcFs = OpenSequentialRead(fullSourcePath!);
                    long cursor = 0;
                    foreach (var rep in inPlaceReplacements)
                    {
                        if (rep.Offset > cursor)
                        {
                            long gapLen = rep.Offset - cursor;
                            StreamCopyRange(srcFs, cursor, gapLen, tempFs, outputHasher, null);
                            untouchedRanges.Add((cursor, cursor, gapLen));
                        }

                        var (writtenSize, payloadSha) = WriteBatchOperationPayload(rep.Op, tempFs, outputHasher);
                        if (writtenSize != rep.PayloadLength || writtenSize > rep.ExistingSize)
                        {
                            throw new InvalidDataException(
                                $"In-place payload at operation {rep.OpIndex} length mismatch ({writtenSize} vs expected {rep.PayloadLength}).");
                        }

                        long slack = rep.ExistingSize - writtenSize;
                        if (slack > 0)
                        {
                            WriteZeroBytes(tempFs, slack, outputHasher);
                        }

                        string descPath = ResolveDescriptorPath(rep.Op.DescriptorPath, rep.Op.BundleEntryName, fullOutputPath);
                        descriptors[rep.OpIndex] = new ExternalResourceDescriptor(rep.Offset, writtenSize, descPath, rep.Op.AssetKind);
                        payloadHashes[rep.OpIndex] = payloadSha;
                        cursor = rep.Offset + rep.ExistingSize;
                    }

                    if (cursor < sourceLength)
                    {
                        long tailLen = sourceLength - cursor;
                        StreamCopyRange(srcFs, cursor, tailLen, tempFs, outputHasher, null);
                        untouchedRanges.Add((cursor, cursor, tailLen));
                    }
                }

                long currentPos = sourceLength;
                foreach (var (opIndex, op) in appendedOps)
                {
                    long opMaxOffset = Math.Min(op.MaxOffset, maxOffset);
                    long alignedOffset = AlignUp(currentPos, op.Alignment);
                    if (alignedOffset > opMaxOffset)
                    {
                        throw new OverflowException(
                            $"Batch operation {opIndex} append offset ({alignedOffset}) exceeds configured maximum representable offset ({opMaxOffset}).");
                    }
                    long pad = alignedOffset - currentPos;
                    if (pad > 0)
                    {
                        WriteZeroBytes(tempFs, pad, outputHasher);
                        currentPos = alignedOffset;
                    }

                    var (writtenSize, payloadSha) = WriteBatchOperationPayload(op, tempFs, outputHasher);
                    string descPath = ResolveDescriptorPath(op.DescriptorPath, op.BundleEntryName, fullOutputPath);
                    descriptors[opIndex] = new ExternalResourceDescriptor(currentPos, writtenSize, descPath, op.AssetKind);
                    payloadHashes[opIndex] = payloadSha;
                    currentPos = checked(currentPos + writtenSize);
                }

                outputLength = currentPos;
                tempFs.Flush(flushToDisk: true);
                outputFileSha = Convert.ToHexStringLower(outputHasher.GetHashAndReset());
            }

            // Independently verify untouched ranges + every written payload slice + overall file hash.
            var untouchedVerifications = sourceExists && untouchedRanges.Count > 0
                ? VerifyUntouchedRanges(fullSourcePath!, tempOutputPath, untouchedRanges)
                : Array.Empty<ExternalResourceUntouchedRangeDigest>();

            for (int i = 0; i < untouchedVerifications.Count; i++)
            {
                if (!untouchedVerifications[i].Matches)
                {
                    throw new InvalidDataException(
                        $"Untouched .resS/.resource range verification failed at source offset {untouchedVerifications[i].SourceOffset}.");
                }
            }

            using (var verifyFs = OpenSequentialRead(tempOutputPath))
            {
                if (verifyFs.Length != outputLength)
                {
                    throw new InvalidDataException($"Written resource length mismatch: expected {outputLength}, found {verifyFs.Length}.");
                }

                string diskSha = ComputeRangeSha256(verifyFs, 0, outputLength);
                if (!string.Equals(diskSha, outputFileSha, StringComparison.Ordinal))
                {
                    throw new InvalidDataException("Written resource file failed full SHA-256 read-back verification.");
                }

                for (int i = 0; i < descriptors.Length; i++)
                {
                    var desc = descriptors[i];
                    if (desc.Offset % operations[i].Alignment != 0)
                    {
                        throw new InvalidDataException($"Operation {i} offset {desc.Offset} violates {operations[i].Alignment}-byte alignment.");
                    }

                    string sliceSha = ComputeRangeSha256(verifyFs, desc.Offset, desc.Size);
                    if (!string.Equals(sliceSha, payloadHashes[i], StringComparison.Ordinal))
                    {
                        throw new InvalidDataException($"Operation {i} payload failed SHA-256 read-back verification.");
                    }
                }
            }

            File.Move(tempOutputPath, fullOutputPath, overwrite: overwriteOutput);

            return new ExternalResourceBatchPatchResult(
                OutputResourcePath: fullOutputPath,
                SourceLength: sourceLength,
                OutputLength: outputLength,
                OutputFileSha256: outputFileSha,
                Descriptors: descriptors,
                WrittenPayloadSha256s: payloadHashes,
                UntouchedRangeVerifications: untouchedVerifications);
        }
        finally
        {
            TryDeleteQuietly(tempOutputPath);
        }
    }

    public static IReadOnlyList<ExternalResourceUntouchedRangeDigest> VerifyUntouchedRanges(
        string sourceResourcePath,
        string outputResourcePath,
        IReadOnlyList<(long SourceOffset, long OutputOffset, long Length)> ranges)
    {
        ArgumentNullException.ThrowIfNull(ranges);
        if (ranges.Count == 0)
        {
            return Array.Empty<ExternalResourceUntouchedRangeDigest>();
        }

        string fullSrc = Path.GetFullPath(sourceResourcePath);
        string fullOut = Path.GetFullPath(outputResourcePath);
        var results = new List<ExternalResourceUntouchedRangeDigest>(ranges.Count);

        using var srcFs = OpenSequentialRead(fullSrc);
        using var outFs = OpenSequentialRead(fullOut);

        foreach (var (srcOff, outOff, len) in ranges)
        {
            if (len < 0 || srcOff < 0 || outOff < 0 || srcOff > srcFs.Length - len || outOff > outFs.Length - len)
            {
                throw new InvalidDataException(
                    $"Untouched range (src={srcOff}, out={outOff}, len={len}) exceeds file bounds (srcLen={srcFs.Length}, outLen={outFs.Length}).");
            }

            string srcSha = ComputeRangeSha256(srcFs, srcOff, len);
            string outSha = ComputeRangeSha256(outFs, outOff, len);
            results.Add(new ExternalResourceUntouchedRangeDigest(srcOff, outOff, len, srcSha, outSha));
        }

        return results.AsReadOnly();
    }

    public static string ComputeRangeSha256(string filePath, long offset, long length)
    {
        using var fs = OpenSequentialRead(Path.GetFullPath(filePath));
        return ComputeRangeSha256(fs, offset, length);
    }

    internal static string ComputeRangeSha256(Stream stream, long offset, long length, CancellationToken cancellationToken = default)
    {
        if (offset < 0 || length < 0 || offset > stream.Length - length)
        {
            throw new ArgumentOutOfRangeException(nameof(length), "Requested hash range exceeds stream bounds.");
        }

        stream.Position = offset;
        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] buffer = ArrayPool<byte>.Shared.Rent(DefaultBufferSize);
        try
        {
            long remaining = length;
            while (remaining > 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                int toRead = (int)Math.Min(buffer.Length, remaining);
                int read = stream.Read(buffer, 0, toRead);
                if (read <= 0)
                {
                    throw new EndOfStreamException("Unexpected end of stream while hashing resource range.");
                }
                hasher.AppendData(buffer, 0, read);
                remaining -= read;
            }
            return Convert.ToHexStringLower(hasher.GetHashAndReset());
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    public static long AlignUp(long value, int alignment)
    {
        ValidateAlignment(alignment);
        if (value < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(value), "Offset cannot be negative.");
        }
        long mask = alignment - 1L;
        return checked((value + mask) & ~mask);
    }

    private static void ValidateRequest(
        ExternalResourcePatchRequest request,
        out string? fullSourcePath,
        out string fullOutputPath,
        out bool sourceExists,
        out long sourceLength)
    {
        if (string.IsNullOrWhiteSpace(request.OutputResourcePath))
        {
            throw new ArgumentException("Output resource path is required.", nameof(request));
        }

        ValidateAlignment(request.Alignment);

        int providerCount = (request.PayloadFilePath != null ? 1 : 0)
            + (request.PayloadStreamFactory != null ? 1 : 0)
            + (request.PayloadStream != null ? 1 : 0);
        if (providerCount != 1)
        {
            throw new ArgumentException("Exactly one payload source (PayloadFilePath, PayloadStreamFactory, or PayloadStream) must be provided.", nameof(request));
        }

        if (request.PayloadFilePath != null && !File.Exists(request.PayloadFilePath))
        {
            throw new FileNotFoundException($"Payload file not found: '{request.PayloadFilePath}'.", request.PayloadFilePath);
        }

        if (request.PayloadStream != null && !request.PayloadStream.CanRead)
        {
            throw new ArgumentException("Payload stream must be readable.", nameof(request));
        }

        if (request.ExpectedPayloadLength.HasValue && request.ExpectedPayloadLength.Value <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(request), "ExpectedPayloadLength must be positive.");
        }
        if (request.MaxOffset < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(request), "MaxOffset cannot be negative.");
        }

        fullOutputPath = Path.GetFullPath(request.OutputResourcePath);
        if (!request.OverwriteOutput && File.Exists(fullOutputPath))
        {
            throw new IOException($"Output resource file already exists: '{fullOutputPath}'.");
        }

        fullSourcePath = string.IsNullOrWhiteSpace(request.SourceResourcePath)
            ? null
            : Path.GetFullPath(request.SourceResourcePath);
        sourceExists = fullSourcePath != null && File.Exists(fullSourcePath);
        sourceLength = sourceExists ? new FileInfo(fullSourcePath!).Length : 0L;

        if (request.ExistingOffset.HasValue || request.ExistingSize.HasValue)
        {
            if (!request.ExistingOffset.HasValue || !request.ExistingSize.HasValue)
            {
                throw new ArgumentException("ExistingOffset and ExistingSize must both be specified when replacing a range.", nameof(request));
            }
            if (request.ExistingOffset.Value < 0 || request.ExistingSize.Value < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(request), "ExistingOffset and ExistingSize cannot be negative.");
            }
            if (!sourceExists || request.ExistingOffset.Value > sourceLength - request.ExistingSize.Value)
            {
                throw new InvalidDataException("Existing resource range exceeds source file bounds.");
            }
        }
        else if (request.WriteMode == ExternalResourceWriteMode.ReplaceRangeAndShift)
        {
            throw new ArgumentException("ReplaceRangeAndShift requires ExistingOffset and ExistingSize.", nameof(request));
        }
    }

    private static void ValidateBatchOperationSource(ExternalResourceBatchOperation op, int index)
    {
        int providerCount = (op.PayloadFilePath != null ? 1 : 0) + (op.PayloadStreamFactory != null ? 1 : 0);
        if (providerCount != 1)
        {
            throw new ArgumentException($"Batch operation {index} must specify exactly one of PayloadFilePath or PayloadStreamFactory.");
        }
        if (op.PayloadFilePath != null && !File.Exists(op.PayloadFilePath))
        {
            throw new FileNotFoundException($"Batch operation {index} payload file not found: '{op.PayloadFilePath}'.", op.PayloadFilePath);
        }
    }

    private static void ValidateAlignment(int alignment)
    {
        if (alignment <= 0 || (alignment & (alignment - 1)) != 0)
        {
            throw new ArgumentOutOfRangeException(nameof(alignment), $"Alignment must be a positive power of two (got {alignment}).");
        }
    }

    private static long? ResolveKnownPayloadLength(ExternalResourcePatchRequest request)
    {
        if (request.ExpectedPayloadLength.HasValue)
        {
            return request.ExpectedPayloadLength.Value;
        }
        if (request.PayloadFilePath != null)
        {
            return new FileInfo(request.PayloadFilePath).Length;
        }
        if (request.PayloadStream != null && request.PayloadStream.CanSeek)
        {
            return request.PayloadStream.Length - request.PayloadStream.Position;
        }
        return null;
    }

    private static long? ResolveKnownBatchPayloadLength(ExternalResourceBatchOperation op)
    {
        if (op.ExpectedPayloadLength.HasValue)
        {
            return op.ExpectedPayloadLength.Value;
        }
        if (op.PayloadFilePath != null)
        {
            return new FileInfo(op.PayloadFilePath).Length;
        }
        return null;
    }

    private static ExternalResourceWriteMode DetermineEffectiveWriteMode(
        ExternalResourceWriteMode requested,
        bool sourceExists,
        long sourceLength,
        long? existingOffset,
        long? existingSize,
        int alignment,
        long? knownPayloadLength)
    {
        if (requested == ExternalResourceWriteMode.AppendAligned)
        {
            return ExternalResourceWriteMode.AppendAligned;
        }

        if (requested == ExternalResourceWriteMode.ReplaceRangeAndShift)
        {
            return ExternalResourceWriteMode.ReplaceRangeAndShift;
        }

        if (sourceExists
            && existingOffset.HasValue
            && existingSize.HasValue
            && existingSize.Value > 0
            && existingOffset.Value <= sourceLength - existingSize.Value
            && existingOffset.Value % alignment == 0
            && knownPayloadLength.HasValue
            && knownPayloadLength.Value > 0
            && knownPayloadLength.Value <= existingSize.Value)
        {
            return ExternalResourceWriteMode.ReplaceInPlaceOrAppend;
        }

        return ExternalResourceWriteMode.AppendAligned;
    }

    private static string ResolveDescriptorPath(string? explicitDescriptorPath, string? bundleEntryName, string fullOutputPath)
    {
        if (!string.IsNullOrWhiteSpace(explicitDescriptorPath))
        {
            return explicitDescriptorPath.Trim();
        }

        string fileName = Path.GetFileName(fullOutputPath);
        if (!string.IsNullOrWhiteSpace(bundleEntryName))
        {
            return ExternalResourceDescriptor.FormatArchivePath(bundleEntryName, fileName);
        }

        return fileName;
    }

    private static (long WrittenSize, string PayloadSha256) WritePayloadStream(
        ExternalResourcePatchRequest request,
        Stream destination,
        IncrementalHash outputHasher)
    {
        if (request.PayloadFilePath != null)
        {
            using var fs = OpenSequentialRead(request.PayloadFilePath);
            return CopyPayloadAndHash(fs, destination, outputHasher, request.ExpectedPayloadLength);
        }

        if (request.PayloadStreamFactory != null)
        {
            using var stream = request.PayloadStreamFactory()
                ?? throw new InvalidOperationException("PayloadStreamFactory returned null.");
            if (stream.CanSeek)
            {
                stream.Position = 0;
            }
            return CopyPayloadAndHash(stream, destination, outputHasher, request.ExpectedPayloadLength);
        }

        var provided = request.PayloadStream!;
        try
        {
            return CopyPayloadAndHash(provided, destination, outputHasher, request.ExpectedPayloadLength);
        }
        finally
        {
            if (!request.LeavePayloadStreamOpen)
            {
                provided.Dispose();
            }
        }
    }

    private static (long WrittenSize, string PayloadSha256) WriteBatchOperationPayload(
        ExternalResourceBatchOperation op,
        Stream destination,
        IncrementalHash outputHasher)
    {
        if (op.PayloadFilePath != null)
        {
            using var fs = OpenSequentialRead(op.PayloadFilePath);
            return CopyPayloadAndHash(fs, destination, outputHasher, op.ExpectedPayloadLength);
        }

        using var stream = op.PayloadStreamFactory!()
            ?? throw new InvalidOperationException("Batch operation PayloadStreamFactory returned null.");
        if (stream.CanSeek)
        {
            stream.Position = 0;
        }
        return CopyPayloadAndHash(stream, destination, outputHasher, op.ExpectedPayloadLength);
    }

    private static (long WrittenSize, string PayloadSha256) CopyPayloadAndHash(
        Stream source,
        Stream destination,
        IncrementalHash outputHasher,
        long? expectedLength)
    {
        using var payloadHasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] buffer = ArrayPool<byte>.Shared.Rent(DefaultBufferSize);
        long total = 0;
        try
        {
            int read;
            while ((read = source.Read(buffer, 0, buffer.Length)) > 0)
            {
                destination.Write(buffer, 0, read);
                outputHasher.AppendData(buffer, 0, read);
                payloadHasher.AppendData(buffer, 0, read);
                total += read;
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }

        if (total <= 0)
        {
            throw new InvalidDataException("External resource replacement payload cannot be empty.");
        }
        if (expectedLength.HasValue && total != expectedLength.Value)
        {
            throw new InvalidDataException($"Streamed payload length mismatch: expected {expectedLength.Value} bytes, read {total} bytes.");
        }

        return (total, Convert.ToHexStringLower(payloadHasher.GetHashAndReset()));
    }

    private static void StreamCopyRange(
        Stream source,
        long sourceOffset,
        long length,
        Stream destination,
        IncrementalHash? destinationHasher,
        IncrementalHash? rangeHasher)
    {
        source.Position = sourceOffset;
        if (rangeHasher == null)
        {
            StreamCopyHelper.CopyExactPooled(source, destination, length, destinationHasher, bufferSize: DefaultBufferSize);
            return;
        }

        byte[] buffer = ArrayPool<byte>.Shared.Rent(DefaultBufferSize);
        try
        {
            long remaining = length;
            while (remaining > 0)
            {
                int toRead = (int)Math.Min(buffer.Length, remaining);
                int read = source.Read(buffer, 0, toRead);
                if (read <= 0)
                {
                    throw new EndOfStreamException("Unexpected end of stream while copying external resource range.");
                }

                destination.Write(buffer, 0, read);
                destinationHasher?.AppendData(buffer, 0, read);
                rangeHasher.AppendData(buffer, 0, read);
                remaining -= read;
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static void WriteZeroBytes(Stream destination, long count, IncrementalHash? hasher)
    {
        if (count <= 0)
        {
            return;
        }

        int bufSize = (int)Math.Min(DefaultBufferSize, count);
        byte[] zeros = ArrayPool<byte>.Shared.Rent(bufSize);
        try
        {
            Array.Clear(zeros, 0, bufSize);
            long remaining = count;
            while (remaining > 0)
            {
                int chunk = (int)Math.Min(bufSize, remaining);
                destination.Write(zeros, 0, chunk);
                hasher?.AppendData(zeros, 0, chunk);
                remaining -= chunk;
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(zeros);
        }
    }

    private static void VerifyWrittenTempFile(
        string? fullSourcePath,
        bool sourceExists,
        string tempOutputPath,
        long expectedOutputLength,
        string expectedOutputSha256,
        long writtenOffset,
        long writtenSize,
        string expectedPayloadSha256,
        int alignment,
        long zeroPadStart,
        long zeroPadLength,
        List<(long SourceOffset, long OutputOffset, long Length)> untouchedRanges,
        out IReadOnlyList<ExternalResourceUntouchedRangeDigest> untouchedVerifications)
    {
        if (writtenOffset % alignment != 0)
        {
            throw new InvalidDataException($"Written payload offset {writtenOffset} is not aligned to {alignment} bytes.");
        }

        untouchedVerifications = sourceExists && untouchedRanges.Count > 0
            ? VerifyUntouchedRanges(fullSourcePath!, tempOutputPath, untouchedRanges)
            : Array.Empty<ExternalResourceUntouchedRangeDigest>();

        for (int i = 0; i < untouchedVerifications.Count; i++)
        {
            var range = untouchedVerifications[i];
            if (!range.Matches)
            {
                throw new InvalidDataException(
                    $"Untouched resource range at source offset {range.SourceOffset} (len={range.Length}) failed SHA-256 verification: expected {range.SourceSha256}, found {range.OutputSha256}.");
            }
        }

        using var outFs = OpenSequentialRead(tempOutputPath);
        if (outFs.Length != expectedOutputLength)
        {
            throw new InvalidDataException($"Written resource length mismatch: expected {expectedOutputLength}, found {outFs.Length}.");
        }

        string actualOutputSha = ComputeRangeSha256(outFs, 0, expectedOutputLength);
        if (!string.Equals(actualOutputSha, expectedOutputSha256, StringComparison.Ordinal))
        {
            throw new InvalidDataException(
                $"Written resource file failed full SHA-256 verification: expected {expectedOutputSha256}, found {actualOutputSha}.");
        }

        string actualPayloadSha = ComputeRangeSha256(outFs, writtenOffset, writtenSize);
        if (!string.Equals(actualPayloadSha, expectedPayloadSha256, StringComparison.Ordinal))
        {
            throw new InvalidDataException(
                $"Written payload slice [{writtenOffset}..{writtenOffset + writtenSize}) failed SHA-256 verification: expected {expectedPayloadSha256}, found {actualPayloadSha}.");
        }

        if (zeroPadStart >= 0 && zeroPadLength > 0)
        {
            VerifyZeroRange(outFs, zeroPadStart, zeroPadLength);
        }
    }

    private static void VerifyZeroRange(Stream stream, long offset, long length)
    {
        stream.Position = offset;
        byte[] buffer = ArrayPool<byte>.Shared.Rent((int)Math.Min(DefaultBufferSize, length));
        try
        {
            long remaining = length;
            while (remaining > 0)
            {
                int toRead = (int)Math.Min(buffer.Length, remaining);
                int read = stream.Read(buffer, 0, toRead);
                if (read <= 0)
                {
                    throw new EndOfStreamException("Unexpected end of stream while verifying alignment padding.");
                }
                if (buffer.AsSpan(0, read).ContainsAnyExcept((byte)0))
                {
                    throw new InvalidDataException($"Non-zero byte detected in alignment/slack padding range [{offset}..{offset + length}).");
                }
                remaining -= read;
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static FileStream OpenSequentialRead(string path) =>
        new(path, FileMode.Open, FileAccess.Read, FileShare.Read, DefaultBufferSize, FileOptions.SequentialScan);

    private static void TryDeleteQuietly(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
        }
    }
}

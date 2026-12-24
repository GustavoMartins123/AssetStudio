#nullable enable
using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;

namespace AssetStudio.Editing;

internal sealed record SerializedObjectContext(
    byte[] FileBytes,
    SerializedFile SerializedFile,
    ObjectInfo TargetInfo,
    long DataOffset,
    IReadOnlyList<ObjectInfo> Objects,
    Dictionary<long, long> OffsetFields);

public sealed class SerializedFileStreamObjectContext
{
    internal SerializedFileStreamObjectContext(
        string sourcePath,
        Stream fileStream,
        SerializedFile serializedFile,
        ObjectInfo targetInfo,
        long dataOffset,
        IReadOnlyList<ObjectInfo> objects,
        Dictionary<long, long> offsetFields)
    {
        SourcePath = sourcePath;
        FileStream = fileStream;
        SerializedFile = serializedFile;
        TargetInfo = targetInfo;
        DataOffset = dataOffset;
        Objects = objects;
        OffsetFields = offsetFields;
    }

    public string SourcePath { get; }
    public Stream FileStream { get; }
    public SerializedFile SerializedFile { get; }
    public ObjectInfo TargetInfo { get; }
    public long DataOffset { get; }
    public IReadOnlyList<ObjectInfo> Objects { get; }
    internal Dictionary<long, long> OffsetFields { get; }

    public byte[] ReadTargetObjectBytes()
    {
        int size = checked((int)TargetInfo.byteSize);
        byte[] bytes = new byte[size];
        FileStream.Position = TargetInfo.byteStart;
        FileStream.ReadExactly(bytes);
        return bytes;
    }
}

public sealed record SerializedFilePatchResult(
    string OutputPath,
    long PathId,
    ClassIDType ClassId,
    long OriginalFileSize,
    long PatchedFileSize,
    uint OriginalObjectSize,
    uint PatchedObjectSize,
    int VerifiedObjectCount,
    int VerifiedUnaffectedObjectCount,
    string EditedObjectSha256,
    string OutputFileSha256);

public sealed record SerializedFileMultiObjectPatchItem(
    long PathId,
    ClassIDType ExpectedClassId,
    Func<Stream> OpenReplacementStream);

public readonly struct SerializedFileMultiObjectContext
{
    internal SerializedFileMultiObjectContext(
        string sourcePath,
        Stream fileStream,
        SerializedFile serializedFile,
        long dataOffset,
        IReadOnlyList<ObjectInfo> objects,
        Dictionary<long, long> offsetFields)
    {
        SourcePath = sourcePath;
        FileStream = fileStream;
        SerializedFile = serializedFile;
        DataOffset = dataOffset;
        Objects = objects;
        OffsetFields = offsetFields;
    }

    public string SourcePath { get; }
    public Stream FileStream { get; }
    public SerializedFile SerializedFile { get; }
    public long DataOffset { get; }
    public IReadOnlyList<ObjectInfo> Objects { get; }
    internal Dictionary<long, long> OffsetFields { get; }

    public byte[] ReadObjectBytes(long pathId)
    {
        if (!SerializedFile.ObjectInfoDic.TryGetValue(pathId, out var info))
        {
            throw new InvalidDataException($"PathID {pathId} was not found in the serialized file.");
        }
        return ReadObjectBytes(info);
    }

    public byte[] ReadObjectBytes(ObjectInfo info)
    {
        ArgumentNullException.ThrowIfNull(info);
        int size = checked((int)info.byteSize);
        byte[] bytes = new byte[size];
        FileStream.Position = info.byteStart;
        FileStream.ReadExactly(bytes);
        return bytes;
    }
}

public sealed record SerializedFileMultiObjectPatchResult(
    string OutputPath,
    long OriginalFileSize,
    long PatchedFileSize,
    int VerifiedObjectCount,
    int VerifiedUnaffectedObjectCount,
    int EditedObjectCount,
    string OutputFileSha256,
    IReadOnlyDictionary<long, string> EditedObjectSha256s);

public sealed record UnaffectedObjectsVerificationResult(
    bool Passed,
    int TotalObjectCount,
    int UnaffectedObjectCount,
    int EditedObjectCount,
    string? FailureReason = null);

/// <summary>
/// Verified object splicing for legacy and modern Unity SerializedFiles (formats 2, 3, 5..23, 26, 28, LE/BE).
/// Supports both in-memory splicing and file-backed streaming splicing/verification that preserves
/// alignment, trailing or leading metadata, updates m_FileSize and object offsets, and verifies
/// byte-for-byte identity of every unaffected object without duplicating entire files into RAM.
/// </summary>
public static partial class SerializedFileObjectPatcher
{
    public const int DefaultSizeLimit = int.MaxValue;
    private const int StreamingBufferSize = 128 * 1024;

    public static SerializedFilePatchResult PatchSingleObjectFile(
        string sourcePath,
        string outputPath,
        long pathId,
        ClassIDType expectedClassId,
        Func<SerializedFileStreamObjectContext, byte[]> buildReplacementObjectBytes,
        Action<SerializedFileStreamObjectContext>? verifyEditedObject = null,
        bool overwriteOutput = false,
        CancellationToken cancellationToken = default,
        bool allowBigEndian = false)
    {
        ArgumentNullException.ThrowIfNull(buildReplacementObjectBytes);
        return PatchSingleObjectFile(
            sourcePath,
            outputPath,
            pathId,
            expectedClassId,
            ctx =>
            {
                byte[] bytes = buildReplacementObjectBytes(ctx);
                if (bytes == null || bytes.Length == 0)
                {
                    throw new InvalidDataException("Replacement object payload cannot be empty.");
                }
                return new ReadOnlyMemoryStream(bytes);
            },
            verifyEditedObject,
            overwriteOutput,
            cancellationToken,
            allowBigEndian);
    }

    public static SerializedFilePatchResult PatchSingleObjectFile(
        string sourcePath,
        string outputPath,
        long pathId,
        ClassIDType expectedClassId,
        Func<SerializedFileStreamObjectContext, Stream> buildReplacementObjectStream,
        Action<SerializedFileStreamObjectContext>? verifyEditedObject = null,
        bool overwriteOutput = false,
        CancellationToken cancellationToken = default,
        bool allowBigEndian = false)
    {
        if (string.IsNullOrWhiteSpace(sourcePath))
        {
            throw new ArgumentException("Source path is required.", nameof(sourcePath));
        }
        if (string.IsNullOrWhiteSpace(outputPath))
        {
            throw new ArgumentException("Output path is required.", nameof(outputPath));
        }
        ArgumentNullException.ThrowIfNull(buildReplacementObjectStream);
        cancellationToken.ThrowIfCancellationRequested();

        string fullSource = Path.GetFullPath(sourcePath);
        string fullOutput = Path.GetFullPath(outputPath);
        if (!File.Exists(fullSource))
        {
            throw new FileNotFoundException($"Serialized file not found: '{fullSource}'.", fullSource);
        }
        if (string.Equals(fullSource, fullOutput, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
        {
            throw new IOException("The edited copy must have a different path from its source.");
        }
        if (!overwriteOutput && File.Exists(fullOutput))
        {
            throw new IOException($"Output file already exists: '{fullOutput}'.");
        }

        string parentDir = Path.GetDirectoryName(fullOutput)
            ?? throw new ArgumentException($"Invalid output path: '{fullOutput}'.", nameof(outputPath));
        Directory.CreateDirectory(parentDir);

        string runId = Guid.NewGuid().ToString("N");
        string tempOutputPath = $"{fullOutput}.{runId}.tmp";
        string? tempReplacementPath = null;

        try
        {
            long originalFileSize;
            long patchedFileSize;
            uint originalObjectSize;
            uint patchedObjectSize;
            ClassIDType resolvedClassId;
            string editedObjectSha;
            string outputFileSha;
            int verifiedObjectCount;
            int verifiedUnaffectedCount;

            IReadOnlyList<ObjectInfo> beforeObjects;
            long replacementLen;

            using (var initial = OpenAndValidateFile(fullSource, pathId, expectedClassId, allowBigEndian))
            {
                beforeObjects = initial.Context.Objects;
                var target = initial.Context.TargetInfo;
                originalFileSize = initial.Stream.Length;
                originalObjectSize = target.byteSize;
                resolvedClassId = (ClassIDType)target.classID;

                long start = target.byteStart;
                cancellationToken.ThrowIfCancellationRequested();
                using Stream replacementStream = buildReplacementObjectStream(initial.Context)
                    ?? throw new InvalidDataException("Replacement object stream cannot be null.");
                if (!replacementStream.CanRead)
                {
                    throw new InvalidDataException("Replacement object stream must be readable.");
                }

                // Stage replacement bytes into a temp file if the stream is non-seekable so we never buffer unbounded objects in RAM.
                Stream effectiveReplacement;
                if (replacementStream.CanSeek)
                {
                    replacementStream.Position = 0;
                    replacementLen = replacementStream.Length;
                    effectiveReplacement = replacementStream;
                }
                else
                {
                    tempReplacementPath = $"{fullOutput}.{runId}.obj.tmp";
                    using (var repFs = new FileStream(tempReplacementPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, StreamingBufferSize, FileOptions.SequentialScan))
                    {
                        replacementLen = StreamCopyHelper.CopyPooled(replacementStream, repFs, cancellationToken);
                    }
                    effectiveReplacement = new FileStream(tempReplacementPath, FileMode.Open, FileAccess.Read, FileShare.Read, StreamingBufferSize, FileOptions.SequentialScan);
                }

                try
                {
                    if (replacementLen <= 0)
                    {
                        throw new InvalidDataException("Replacement object payload cannot be empty.");
                    }
                    if (replacementLen > uint.MaxValue)
                    {
                        throw new NotSupportedException($"Replacement object payload ({replacementLen} bytes) exceeds Unity 32-bit object byteSize limit.");
                    }

                    patchedObjectSize = checked((uint)replacementLen);
                    var profile = UnityFormatProfile.FromSerializedFile(initial.Context.SerializedFile);
                    var splice = PlanSplice(initial.Stream, profile, initial.Context.SerializedFile, target, patchedObjectSize);
                    ValidateSpliceBounds(profile, beforeObjects, target, initial.Context.DataOffset, splice);
                    patchedFileSize = splice.FileSize;

                    using (var tempFs = new FileStream(
                        tempOutputPath,
                        FileMode.CreateNew,
                        FileAccess.ReadWrite,
                        FileShare.None,
                        StreamingBufferSize,
                        FileOptions.SequentialScan))
                    {
                        initial.Stream.Position = 0;
                        StreamCopyHelper.CopyExactPooled(initial.Stream, tempFs, start, cancellationToken);

                        using (var objHasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
                        {
                            long writtenObjBytes = StreamCopyHelper.CopyPooled(effectiveReplacement, tempFs, objHasher, cancellationToken);
                            if (writtenObjBytes != replacementLen)
                            {
                                throw new InvalidDataException($"Replacement object length mismatch: expected {replacementLen}, wrote {writtenObjBytes}.");
                            }
                            editedObjectSha = Convert.ToHexStringLower(objHasher.GetHashAndReset());
                        }

                        if (splice.Padding != 0)
                        {
                            Span<byte> zeros = stackalloc byte[8];
                            zeros.Clear();
                            tempFs.Write(zeros[..splice.Padding]);
                        }

                        initial.Stream.Position = splice.Tail;
                        StreamCopyHelper.CopyExactPooled(initial.Stream, tempFs, originalFileSize - splice.Tail, cancellationToken);
                        PatchMetadata(tempFs, profile, beforeObjects, initial.Context.OffsetFields, target, patchedObjectSize,
                            initial.Context.DataOffset, splice, cancellationToken);
                        tempFs.Flush(flushToDisk: true);
                    }
                }
                finally
                {
                    if (!ReferenceEquals(effectiveReplacement, replacementStream))
                    {
                        effectiveReplacement.Dispose();
                    }
                }
            }

            cancellationToken.ThrowIfCancellationRequested();
            using (var verified = OpenAndValidateFile(tempOutputPath, pathId, expectedClassId, allowBigEndian))
            {
                if (verified.Stream.Length != patchedFileSize)
                {
                    throw new InvalidDataException($"Patched serialized file size mismatch: expected {patchedFileSize}, found {verified.Stream.Length}.");
                }

                if (verified.Context.Objects.Count != beforeObjects.Count)
                {
                    throw new InvalidDataException("Object count changed during verification.");
                }

                string actualEditedSha = ExternalResourceStreamPatcher.ComputeRangeSha256(
                    verified.Stream,
                    verified.Context.TargetInfo.byteStart,
                    verified.Context.TargetInfo.byteSize, cancellationToken);
                if (!string.Equals(actualEditedSha, editedObjectSha, StringComparison.Ordinal)
                    || verified.Context.TargetInfo.byteSize != patchedObjectSize)
                {
                    throw new InvalidDataException("Edited object bytes failed exact streaming verification.");
                }

                using (var origFs = new FileStream(fullSource, FileMode.Open, FileAccess.Read, FileShare.Read, StreamingBufferSize, FileOptions.SequentialScan))
                {
                    VerifyUnaffectedObjectsStreamCore(origFs, beforeObjects, verified.Stream, verified.Context.Objects, new HashSet<long> { pathId }, cancellationToken);
                }

                verifyEditedObject?.Invoke(verified.Context);
                verifiedObjectCount = verified.Context.Objects.Count;
                verifiedUnaffectedCount = verifiedObjectCount - 1;
                outputFileSha = ExternalResourceStreamPatcher.ComputeRangeSha256(verified.Stream, 0, verified.Stream.Length, cancellationToken);
            }

            cancellationToken.ThrowIfCancellationRequested();
            File.Move(tempOutputPath, fullOutput, overwrite: overwriteOutput);

            return new SerializedFilePatchResult(
                OutputPath: fullOutput,
                PathId: pathId,
                ClassId: resolvedClassId,
                OriginalFileSize: originalFileSize,
                PatchedFileSize: patchedFileSize,
                OriginalObjectSize: originalObjectSize,
                PatchedObjectSize: patchedObjectSize,
                VerifiedObjectCount: verifiedObjectCount,
                VerifiedUnaffectedObjectCount: verifiedUnaffectedCount,
                EditedObjectSha256: editedObjectSha,
                OutputFileSha256: outputFileSha);
        }
        finally
        {
            TryDeleteQuietly(tempOutputPath);
            if (tempReplacementPath != null)
            {
                TryDeleteQuietly(tempReplacementPath);
            }
        }
    }

    public static SerializedFileMultiObjectPatchResult PatchMultipleObjectsFile(
        string sourcePath,
        string outputPath,
        IReadOnlyList<SerializedFileMultiObjectPatchItem> patches,
        Action<SerializedFileMultiObjectContext>? verifyEditedObjects = null,
        bool overwriteOutput = false,
        CancellationToken cancellationToken = default,
        bool allowBigEndian = false)
    {
        if (string.IsNullOrWhiteSpace(sourcePath))
        {
            throw new ArgumentException("Source path is required.", nameof(sourcePath));
        }
        if (string.IsNullOrWhiteSpace(outputPath))
        {
            throw new ArgumentException("Output path is required.", nameof(outputPath));
        }
        ArgumentNullException.ThrowIfNull(patches);
        if (patches.Count == 0)
        {
            throw new ArgumentException("At least one object patch is required.", nameof(patches));
        }
        cancellationToken.ThrowIfCancellationRequested();

        string fullSource = Path.GetFullPath(sourcePath);
        string fullOutput = Path.GetFullPath(outputPath);
        if (!File.Exists(fullSource))
        {
            throw new FileNotFoundException($"Serialized file not found: '{fullSource}'.", fullSource);
        }
        if (string.Equals(fullSource, fullOutput, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
        {
            throw new IOException("The edited copy must have a different path from its source.");
        }
        if (!overwriteOutput && File.Exists(fullOutput))
        {
            throw new IOException($"Output file already exists: '{fullOutput}'.");
        }

        string parentDir = Path.GetDirectoryName(fullOutput)
            ?? throw new ArgumentException($"Invalid output path: '{fullOutput}'.", nameof(outputPath));
        Directory.CreateDirectory(parentDir);

        string runId = Guid.NewGuid().ToString("N");
        string tempOutputPath = $"{fullOutput}.{runId}.tmp";
        List<string>? tempReplacementPaths = null;

        try
        {
            long originalFileSize;
            long patchedFileSize;
            IReadOnlyList<ObjectInfo> beforeObjects;
            var editedPathIds = new HashSet<long>(patches.Count);
            var editedObjectShas = new Dictionary<long, string>(patches.Count);
            var expectedSpans = new Dictionary<long, (long Start, uint Size)>(patches.Count);
            string? inlineOutputFileSha = null;

            var stagedInputs = new List<(SerializedFileMultiObjectPatchItem Item, ObjectInfo Target, Stream Stream, long Length, bool OwnsTemp, Splice Plan)>(patches.Count);
            try
            {
                using (var initial = OpenAndValidateFileMulti(fullSource, allowBigEndian))
                {
                    var file = initial.SerializedFile;
                    var profile = UnityFormatProfile.FromSerializedFile(file);
                    beforeObjects = file.m_Objects;
                    originalFileSize = initial.Stream.Length;

                    long dataRegionEnd = profile.MetadataAtEnd ? file.OriginalMetadataStartOffset : originalFileSize;
                    int alignment = ResolveObjectAlignment(profile, file.header.m_DataOffset, beforeObjects);

                    var seenIds = new HashSet<long>(patches.Count);
                    var resolvedItems = new List<(SerializedFileMultiObjectPatchItem Item, ObjectInfo Target)>(patches.Count);
                    for (int i = 0; i < patches.Count; i++)
                    {
                        var item = patches[i] ?? throw new ArgumentException($"Patch at index {i} cannot be null.", nameof(patches));
                        if (item.OpenReplacementStream == null)
                        {
                            throw new ArgumentException($"Patch at index {i} has a null stream factory.", nameof(patches));
                        }
                        if (!seenIds.Add(item.PathId))
                        {
                            throw new ArgumentException($"Duplicate patch targeting PathID {item.PathId}.", nameof(patches));
                        }
                        if (!file.ObjectInfoDic.TryGetValue(item.PathId, out var target))
                        {
                            throw new InvalidDataException($"PathID {item.PathId} was not found in the serialized file.");
                        }
                        if (item.ExpectedClassId != ClassIDType.UnknownType && target.classID != (int)item.ExpectedClassId)
                        {
                            throw new InvalidDataException($"PathID {item.PathId} has class {(ClassIDType)target.classID}, expected {item.ExpectedClassId}.");
                        }
                        resolvedItems.Add((item, target));
                        editedPathIds.Add(item.PathId);
                    }

                    resolvedItems.Sort(static (a, b) => a.Target.byteStart.CompareTo(b.Target.byteStart));

                    for (int i = 0; i < resolvedItems.Count; i++)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        var (item, target) = resolvedItems[i];
                        Stream repStream = item.OpenReplacementStream()
                            ?? throw new InvalidDataException($"Replacement object stream for PathID {item.PathId} cannot be null.");
                        if (!repStream.CanRead)
                        {
                            repStream.Dispose();
                            throw new InvalidDataException($"Replacement object stream for PathID {item.PathId} must be readable.");
                        }

                        long repLen;
                        bool ownsTemp = false;
                        Stream effectiveStream;
                        if (repStream.CanSeek)
                        {
                            repStream.Position = 0;
                            repLen = repStream.Length;
                            effectiveStream = repStream;
                        }
                        else
                        {
                            tempReplacementPaths ??= new List<string>();
                            string stagedPath = $"{fullOutput}.{runId}.{i}.obj.tmp";
                            tempReplacementPaths.Add(stagedPath);
                            using (repStream)
                            using (var repFs = new FileStream(stagedPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, StreamingBufferSize, FileOptions.SequentialScan))
                            {
                                repLen = StreamCopyHelper.CopyPooled(repStream, repFs, cancellationToken);
                            }
                            effectiveStream = new FileStream(stagedPath, FileMode.Open, FileAccess.Read, FileShare.Read, StreamingBufferSize, FileOptions.SequentialScan);
                            ownsTemp = true;
                        }

                        if (repLen <= 0)
                        {
                            effectiveStream.Dispose();
                            throw new InvalidDataException($"Replacement object payload for PathID {item.PathId} cannot be empty.");
                        }
                        if (repLen > uint.MaxValue)
                        {
                            effectiveStream.Dispose();
                            throw new NotSupportedException($"Replacement object payload ({repLen} bytes) exceeds Unity 32-bit object byteSize limit.");
                        }

                        uint patchedSize = checked((uint)repLen);
                        var splice = PlanSpliceForAlignment(initial.Stream, dataRegionEnd, alignment, originalFileSize, target, patchedSize);
                        stagedInputs.Add((item, target, effectiveStream, repLen, ownsTemp, splice));
                    }

                    long totalShift = 0;
                    var prefixShifts = new (long Tail, long CumulativeShift)[stagedInputs.Count];
                    for (int i = 0; i < stagedInputs.Count; i++)
                    {
                        totalShift = checked(totalShift + stagedInputs[i].Plan.Shift);
                        prefixShifts[i] = (stagedInputs[i].Plan.Tail, totalShift);
                    }

                    patchedFileSize = checked(originalFileSize + totalShift);
                    if (patchedFileSize < 0 || patchedFileSize > profile.MaxRepresentableFileSize)
                    {
                        throw new OverflowException(
                            $"Patched serialized file size ({patchedFileSize} bytes) exceeds maximum representable m_FileSize ({profile.MaxRepresentableFileSize} bytes) for format {(uint)profile.Format}.");
                    }

                    var patchedByPathId = new Dictionary<long, (long ShiftBefore, uint NewSize)>(stagedInputs.Count);
                    long runningShift = 0;
                    for (int i = 0; i < stagedInputs.Count; i++)
                    {
                        var entry = stagedInputs[i];
                        long newStart = checked(entry.Target.byteStart + runningShift);
                        long relStart = checked(newStart - file.header.m_DataOffset);
                        if (relStart < 0 || relStart > profile.MaxRepresentableObjectOffset)
                        {
                            throw new OverflowException(
                                $"Patched object offset ({relStart}) for PathID {entry.Target.m_PathID} exceeds maximum representable byteStart ({profile.MaxRepresentableObjectOffset}) for format {(uint)profile.Format}.");
                        }
                        patchedByPathId[entry.Target.m_PathID] = (runningShift, checked((uint)entry.Length));
                        expectedSpans[entry.Target.m_PathID] = (newStart, checked((uint)entry.Length));
                        runningShift = checked(runningShift + entry.Plan.Shift);
                    }

                    long dataOffset = file.header.m_DataOffset;
                    var shifts = new long[beforeObjects.Count];
                    for (int i = 0; i < beforeObjects.Count; i++)
                    {
                        var info = beforeObjects[i];
                        long objShift = patchedByPathId.TryGetValue(info.m_PathID, out var patchedEntry)
                            ? patchedEntry.ShiftBefore
                            : LookupShift(prefixShifts, info.byteStart);
                        shifts[i] = objShift;
                        if (objShift != 0)
                        {
                            long relOffset = checked(info.byteStart - dataOffset + objShift);
                            if (relOffset < 0 || relOffset > profile.MaxRepresentableObjectOffset)
                            {
                                throw new OverflowException(
                                    $"Shifted object offset ({relOffset}) for PathID {info.m_PathID} exceeds maximum representable byteStart ({profile.MaxRepresentableObjectOffset}) for format {(uint)profile.Format}.");
                            }
                        }
                    }

                    const long MaxInMemoryMetadataBufferBytes = 32L * 1024 * 1024;
                    bool canPatchHeaderMetaInline = !profile.MetadataAtEnd
                        && dataOffset > 0
                        && dataOffset <= MaxInMemoryMetadataBufferBytes
                        && dataOffset <= stagedInputs[0].Target.byteStart;

                    using (var tempFs = new FileStream(
                        tempOutputPath,
                        FileMode.CreateNew,
                        FileAccess.ReadWrite,
                        FileShare.None,
                        StreamingBufferSize,
                        FileOptions.SequentialScan))
                    using (var outputHasher = canPatchHeaderMetaInline ? IncrementalHash.CreateHash(HashAlgorithmName.SHA256) : null)
                    using (var objHasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
                    {
                        Span<byte> zeroPad = stackalloc byte[8];
                        zeroPad.Clear();

                        long readCursor;
                        if (canPatchHeaderMetaInline)
                        {
                            byte[] metaBytes = new byte[checked((int)dataOffset)];
                            initial.Stream.Position = 0;
                            initial.Stream.ReadExactly(metaBytes);
                            using (var metaStream = new WritableMemoryStream(metaBytes))
                            {
                                PatchMetadataMultiple(
                                    metaStream,
                                    profile,
                                    beforeObjects,
                                    initial.OffsetFields,
                                    patchedByPathId,
                                    shifts,
                                    dataOffset,
                                    patchedFileSize,
                                    totalShift,
                                    cancellationToken);
                            }

                            tempFs.Write(metaBytes, 0, metaBytes.Length);
                            outputHasher!.AppendData(metaBytes, 0, metaBytes.Length);
                            readCursor = dataOffset;
                        }
                        else
                        {
                            readCursor = 0;
                        }

                        for (int i = 0; i < stagedInputs.Count; i++)
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            var entry = stagedInputs[i];
                            long gapLen = entry.Target.byteStart - readCursor;
                            if (gapLen > 0)
                            {
                                initial.Stream.Position = readCursor;
                                StreamCopyHelper.CopyExactPooled(initial.Stream, tempFs, gapLen, outputHasher, cancellationToken);
                            }

                            entry.Stream.Position = 0;
                            long writtenBytes = CopyWithDualHash(entry.Stream, tempFs, entry.Length, objHasher, outputHasher, cancellationToken);
                            if (writtenBytes != entry.Length)
                            {
                                throw new InvalidDataException($"Replacement object length mismatch for PathID {entry.Target.m_PathID}: expected {entry.Length}, wrote {writtenBytes}.");
                            }
                            editedObjectShas[entry.Target.m_PathID] = Convert.ToHexStringLower(objHasher.GetHashAndReset());

                            if (entry.Plan.Padding != 0)
                            {
                                ReadOnlySpan<byte> padSpan = zeroPad[..entry.Plan.Padding];
                                tempFs.Write(padSpan);
                                outputHasher?.AppendData(padSpan);
                            }

                            readCursor = entry.Plan.Tail;
                        }

                        long tailLen = originalFileSize - readCursor;
                        if (tailLen > 0)
                        {
                            initial.Stream.Position = readCursor;
                            StreamCopyHelper.CopyExactPooled(initial.Stream, tempFs, tailLen, outputHasher, cancellationToken);
                        }

                        if (!canPatchHeaderMetaInline)
                        {
                            PatchMetadataMultiple(
                                tempFs,
                                profile,
                                beforeObjects,
                                initial.OffsetFields,
                                patchedByPathId,
                                shifts,
                                dataOffset,
                                patchedFileSize,
                                totalShift,
                                cancellationToken);
                        }
                        else
                        {
                            inlineOutputFileSha = Convert.ToHexStringLower(outputHasher!.GetHashAndReset());
                        }

                        tempFs.Flush(flushToDisk: true);
                    }
                }
            }
            finally
            {
                for (int i = 0; i < stagedInputs.Count; i++)
                {
                    stagedInputs[i].Stream.Dispose();
                }
            }

            cancellationToken.ThrowIfCancellationRequested();
            string outputFileSha;
            int verifiedObjectCount;
            int verifiedUnaffectedCount;
            using (var verified = OpenAndValidateFileMulti(tempOutputPath, allowBigEndian))
            {
                if (verified.Stream.Length != patchedFileSize)
                {
                    throw new InvalidDataException($"Patched serialized file size mismatch: expected {patchedFileSize}, found {verified.Stream.Length}.");
                }
                if (verified.SerializedFile.m_Objects.Count != beforeObjects.Count)
                {
                    throw new InvalidDataException("Object count changed during verification.");
                }

                var afterByPathId = verified.SerializedFile.ObjectInfoDic;
                foreach (var (pid, expectedSpan) in expectedSpans)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (!afterByPathId.TryGetValue(pid, out var afterInfo)
                        || afterInfo.byteStart != expectedSpan.Start
                        || afterInfo.byteSize != expectedSpan.Size)
                    {
                        throw new InvalidDataException($"Edited object PathID {pid} bounds failed verification.");
                    }

                    string actualSha = ExternalResourceStreamPatcher.ComputeRangeSha256(
                        verified.Stream,
                        afterInfo.byteStart,
                        afterInfo.byteSize,
                        cancellationToken);
                    if (!string.Equals(actualSha, editedObjectShas[pid], StringComparison.Ordinal))
                    {
                        throw new InvalidDataException($"Edited object PathID {pid} bytes failed exact streaming verification.");
                    }
                }

                using (var origFs = new FileStream(fullSource, FileMode.Open, FileAccess.Read, FileShare.Read, StreamingBufferSize, FileOptions.SequentialScan))
                {
                    VerifyUnaffectedObjectsStreamCore(origFs, beforeObjects, verified.Stream, verified.SerializedFile.m_Objects, editedPathIds, cancellationToken);
                }

                if (verifyEditedObjects != null)
                {
                    var verifyCtx = new SerializedFileMultiObjectContext(
                        tempOutputPath,
                        verified.Stream,
                        verified.SerializedFile,
                        verified.SerializedFile.header.m_DataOffset,
                        verified.SerializedFile.m_Objects,
                        verified.OffsetFields);
                    verifyEditedObjects(verifyCtx);
                }

                verifiedObjectCount = verified.SerializedFile.m_Objects.Count;
                verifiedUnaffectedCount = verifiedObjectCount - editedPathIds.Count;
                outputFileSha = inlineOutputFileSha
                    ?? ExternalResourceStreamPatcher.ComputeRangeSha256(verified.Stream, 0, verified.Stream.Length, cancellationToken);
            }

            cancellationToken.ThrowIfCancellationRequested();
            File.Move(tempOutputPath, fullOutput, overwrite: overwriteOutput);

            return new SerializedFileMultiObjectPatchResult(
                OutputPath: fullOutput,
                OriginalFileSize: originalFileSize,
                PatchedFileSize: patchedFileSize,
                VerifiedObjectCount: verifiedObjectCount,
                VerifiedUnaffectedObjectCount: verifiedUnaffectedCount,
                EditedObjectCount: editedPathIds.Count,
                OutputFileSha256: outputFileSha,
                EditedObjectSha256s: editedObjectShas);
        }
        finally
        {
            TryDeleteQuietly(tempOutputPath);
            if (tempReplacementPaths != null)
            {
                for (int i = 0; i < tempReplacementPaths.Count; i++)
                {
                    TryDeleteQuietly(tempReplacementPaths[i]);
                }
            }
        }
    }

    public static UnaffectedObjectsVerificationResult VerifyUnaffectedObjectsIdentical(
        string originalFilePath,
        string patchedFilePath,
        IReadOnlySet<long>? editedPathIds = null)
    {
        string fullOrig = Path.GetFullPath(originalFilePath);
        string fullPatched = Path.GetFullPath(patchedFilePath);
        if (!File.Exists(fullOrig))
        {
            return new UnaffectedObjectsVerificationResult(false, 0, 0, 0, $"Original file not found: '{fullOrig}'.");
        }
        if (!File.Exists(fullPatched))
        {
            return new UnaffectedObjectsVerificationResult(false, 0, 0, 0, $"Patched file not found: '{fullPatched}'.");
        }

        var editedSet = editedPathIds ?? new HashSet<long>();
        try
        {
            using var origScope = OpenAndValidateFileHeaderOnly(fullOrig);
            using var patchedScope = OpenAndValidateFileHeaderOnly(fullPatched);

            if (origScope.Objects.Count != patchedScope.Objects.Count)
            {
                return new UnaffectedObjectsVerificationResult(
                    false,
                    patchedScope.Objects.Count,
                    0,
                    editedSet.Count,
                    $"Object count changed: original={origScope.Objects.Count}, patched={patchedScope.Objects.Count}.");
            }

            VerifyUnaffectedObjectsStreamCore(origScope.Stream, origScope.Objects, patchedScope.Stream, patchedScope.Objects, editedSet);

            int matchedEdited = origScope.Objects.Count(o => editedSet.Contains(o.m_PathID));
            int unaffected = origScope.Objects.Count - matchedEdited;
            return new UnaffectedObjectsVerificationResult(
                Passed: true,
                TotalObjectCount: origScope.Objects.Count,
                UnaffectedObjectCount: unaffected,
                EditedObjectCount: matchedEdited,
                FailureReason: null);
        }
        catch (Exception ex)
        {
            return new UnaffectedObjectsVerificationResult(false, 0, 0, editedSet.Count, ex.Message);
        }
    }

    internal static byte[] PatchSingleObject(
        byte[] original,
        long pathId,
        ClassIDType expectedClassId,
        Func<SerializedObjectContext, byte[]> buildReplacementObjectBytes,
        Action<SerializedObjectContext, byte[]>? verifyEditedObject = null,
        int sizeLimit = DefaultSizeLimit,
        bool allowBigEndian = false)
    {
        ArgumentNullException.ThrowIfNull(original);
        ArgumentNullException.ThrowIfNull(buildReplacementObjectBytes);
        if (original.Length > sizeLimit)
        {
            throw new NotSupportedException($"Serialized file exceeds the {sizeLimit / (1024 * 1024)} MiB editing limit.");
        }

        sizeLimit = Math.Min(sizeLimit, Array.MaxLength);
        byte[] newObjectBytes;
        UnityFormatProfile profile;
        IReadOnlyList<ObjectInfo> beforeObjects;
        Dictionary<long, long> beforeFields;
        ObjectInfo target;
        long dataOffset;
        Splice splice;

        using (var initial = OpenAndValidate(original, pathId, expectedClassId, allowBigEndian))
        {
            newObjectBytes = buildReplacementObjectBytes(initial.Context);
            if (newObjectBytes == null || newObjectBytes.Length == 0)
            {
                throw new InvalidDataException("Replacement object payload cannot be empty.");
            }
            if (newObjectBytes.Length > sizeLimit)
            {
                throw new NotSupportedException($"Replacement object payload exceeds the {sizeLimit / (1024 * 1024)} MiB editing limit.");
            }

            profile = UnityFormatProfile.FromSerializedFile(initial.Context.SerializedFile);
            beforeObjects = initial.Context.Objects;
            beforeFields = initial.Context.OffsetFields;
            target = initial.Context.TargetInfo;
            dataOffset = initial.Context.DataOffset;
            splice = PlanSplice(initial.Context.SerializedFile.reader.BaseStream, profile, initial.Context.SerializedFile, target, (uint)newObjectBytes.Length);
            ValidateSpliceBounds(profile, beforeObjects, target, dataOffset, splice);
        }

        int start = checked((int)target.byteStart);
        long newSize = splice.FileSize;
        if (newSize > sizeLimit)
        {
            throw new NotSupportedException($"Edited serialized file exceeds the {sizeLimit / (1024 * 1024)} MiB editing limit.");
        }

        var edited = new byte[(int)newSize];
        original.AsSpan(0, start).CopyTo(edited);
        newObjectBytes.CopyTo(edited.AsSpan(start));
        original.AsSpan(checked((int)splice.Tail)).CopyTo(edited.AsSpan(checked((int)splice.NewTail)));
        using (var output = new WritableMemoryStream(edited))
        {
            PatchMetadata(output, profile, beforeObjects, beforeFields, target, (uint)newObjectBytes.Length,
                dataOffset, splice);
        }

        using (var verified = OpenAndValidate(edited, pathId, expectedClassId, allowBigEndian))
        {
            if (verified.Context.Objects.Count != beforeObjects.Count)
            {
                throw new InvalidDataException("Object count changed during verification.");
            }

            for (int i = 0; i < beforeObjects.Count; i++)
            {
                var before = beforeObjects[i];
                var after = verified.Context.Objects[i];
                if (before.m_PathID != after.m_PathID || before.typeID != after.typeID || before.classID != after.classID)
                {
                    throw new InvalidDataException("Object table identity changed during verification.");
                }

                if (before == target)
                {
                    if (!edited.AsSpan((int)after.byteStart, (int)after.byteSize).SequenceEqual(newObjectBytes))
                    {
                        throw new InvalidDataException("Edited object bytes failed exact verification.");
                    }
                }
                else
                {
                    if (!original.AsSpan((int)before.byteStart, (int)before.byteSize)
                        .SequenceEqual(edited.AsSpan((int)after.byteStart, (int)after.byteSize)))
                    {
                        throw new InvalidDataException($"Unaffected object PathID {before.m_PathID} changed during verification.");
                    }
                }
            }

            verifyEditedObject?.Invoke(verified.Context, newObjectBytes);
        }

        return edited;
    }

    internal static OpenedSerializedScope OpenAndValidate(
        byte[] bytes, long pathId, ClassIDType expectedClassId, bool allowBigEndian = false)
    {
        ValidateHeader(bytes, bytes.Length, allowBigEndian);

        var manager = new AssetsManager();
        var stream = new MemoryStream(bytes, 0, bytes.Length, writable: false, publiclyVisible: true);
        var reader = FileReader.OpenPlain("input.assets", stream);
        try
        {
            var fields = new Dictionary<long, long>();
            var file = new SerializedFile(reader, manager, requireKnownFormat: true, fields);
            ValidateSerializedFileStructure(file, reader, bytes.Length);

            if (!file.ObjectInfoDic.TryGetValue(pathId, out var target))
            {
                throw new InvalidDataException($"PathID {pathId} was not found in the serialized file.");
            }

            if (expectedClassId != ClassIDType.UnknownType && target.classID != (int)expectedClassId)
            {
                throw new InvalidDataException($"PathID {pathId} has class {(ClassIDType)target.classID}, expected {expectedClassId}.");
            }

            var ctx = new SerializedObjectContext(bytes, file, target, file.header.m_DataOffset, file.m_Objects, fields);
            return new OpenedSerializedScope(manager, stream, reader, ctx);
        }
        catch
        {
            reader.Dispose();
            stream.Dispose();
            manager.Clear(resetSharedState: false);
            throw;
        }
    }

    private static OpenedFileSerializedScope OpenAndValidateFile(string fullPath, long pathId, ClassIDType expectedClassId, bool allowBigEndian)
    {
        var fs = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.Read, StreamingBufferSize, FileOptions.SequentialScan);
        var manager = new AssetsManager();
        FileReader? reader = null;
        try
        {
            ValidateStreamSerializedHeader(fs, allowBigEndian);
            reader = FileReader.OpenPlain(fullPath, fs);
            var fields = new Dictionary<long, long>();
            var file = new SerializedFile(reader, manager, requireKnownFormat: true, fields);
            ValidateSerializedFileStructure(file, reader, fs.Length);

            if (!file.ObjectInfoDic.TryGetValue(pathId, out var target))
            {
                throw new InvalidDataException($"PathID {pathId} was not found in the serialized file.");
            }

            if (expectedClassId != ClassIDType.UnknownType && target.classID != (int)expectedClassId)
            {
                throw new InvalidDataException($"PathID {pathId} has class {(ClassIDType)target.classID}, expected {expectedClassId}.");
            }

            var ctx = new SerializedFileStreamObjectContext(fullPath, fs, file, target, file.header.m_DataOffset, file.m_Objects, fields);
            return new OpenedFileSerializedScope(manager, fs, reader, ctx);
        }
        catch
        {
            reader?.Dispose();
            fs.Dispose();
            manager.Clear(resetSharedState: false);
            throw;
        }
    }

    private static OpenedFileMultiScope OpenAndValidateFileMulti(string fullPath, bool allowBigEndian)
    {
        var fs = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.Read, StreamingBufferSize, FileOptions.SequentialScan);
        var manager = new AssetsManager();
        FileReader? reader = null;
        try
        {
            ValidateStreamSerializedHeader(fs, allowBigEndian);
            reader = FileReader.OpenPlain(fullPath, fs);
            var fields = new Dictionary<long, long>();
            var file = new SerializedFile(reader, manager, requireKnownFormat: true, fields);
            ValidateSerializedFileStructure(file, reader, fs.Length);
            return new OpenedFileMultiScope(manager, fs, reader, file, fields);
        }
        catch
        {
            reader?.Dispose();
            fs.Dispose();
            manager.Clear(resetSharedState: false);
            throw;
        }
    }

    private static Splice PlanSpliceForAlignment(
        Stream original,
        long dataRegionEnd,
        int alignment,
        long originalFileSize,
        ObjectInfo target,
        uint replacementLength)
    {
        long end = checked(target.byteStart + target.byteSize);
        long newEnd = checked(target.byteStart + replacementLength);
        if (end == dataRegionEnd || alignment <= 1)
        {
            long shift = checked(newEnd - end);
            return new Splice(end, newEnd, checked(originalFileSize + shift), 0);
        }

        long tail = Align64(end, alignment);
        long newTail = Align64(newEnd, alignment);
        int gapLen = (int)Math.Min(tail - end, dataRegionEnd - end);
        Span<byte> gap = stackalloc byte[gapLen];
        original.Position = end;
        original.ReadExactly(gap);
        if (tail > dataRegionEnd || gap.ContainsAnyExcept((byte)0))
        {
            tail = end;
            long mask = alignment - 1L;
            newTail = checked(newEnd + ((end - newEnd) & mask));
        }

        return new Splice(tail, newTail, checked(originalFileSize + (newTail - tail)), checked((int)(newTail - newEnd)));
    }

    private static long LookupShift((long Tail, long CumulativeShift)[] prefixShifts, long byteStart)
    {
        int lo = 0;
        int hi = prefixShifts.Length - 1;
        int matched = -1;
        while (lo <= hi)
        {
            int mid = lo + ((hi - lo) >> 1);
            if (prefixShifts[mid].Tail <= byteStart)
            {
                matched = mid;
                lo = mid + 1;
            }
            else
            {
                hi = mid - 1;
            }
        }
        return matched >= 0 ? prefixShifts[matched].CumulativeShift : 0L;
    }

    private static long CopyWithDualHash(
        Stream source,
        Stream destination,
        long expectedLength,
        IncrementalHash objectHasher,
        IncrementalHash? outputHasher,
        CancellationToken cancellationToken)
    {
        byte[] buffer = ArrayPool<byte>.Shared.Rent(StreamingBufferSize);
        try
        {
            long totalWritten = 0;
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                int read = source.Read(buffer, 0, buffer.Length);
                if (read <= 0)
                {
                    return totalWritten;
                }
                ReadOnlySpan<byte> span = buffer.AsSpan(0, read);
                destination.Write(span);
                objectHasher.AppendData(span);
                outputHasher?.AppendData(span);
                totalWritten += read;
                if (totalWritten > expectedLength)
                {
                    throw new InvalidDataException($"Replacement object stream exceeded expected length {expectedLength}.");
                }
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static void PatchMetadataMultiple(
        Stream output,
        UnityFormatProfile profile,
        IReadOnlyList<ObjectInfo> objects,
        Dictionary<long, long> offsetFields,
        Dictionary<long, (long ShiftBefore, uint NewSize)> patchedByPathId,
        long[] shifts,
        long dataOffset,
        long patchedFileSize,
        long totalShift,
        CancellationToken cancellationToken)
    {
        Span<byte> field = stackalloc byte[sizeof(long)];
        output.Position = profile.FileSizeHeaderOffset;
        if (profile.Uses64BitHeaderSizes)
        {
            BinaryPrimitives.WriteInt64BigEndian(field, patchedFileSize);
            output.Write(field);
        }
        else
        {
            BinaryPrimitives.WriteUInt32BigEndian(field, checked((uint)patchedFileSize));
            output.Write(field[..sizeof(uint)]);
        }

        long metadataFieldShift = profile.MetadataAtEnd ? totalShift : 0L;
        bool bigEndian = profile.IsBigEndian;

        for (int i = 0; i < objects.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var info = objects[i];
            long shift = shifts[i];
            bool isPatched = patchedByPathId.TryGetValue(info.m_PathID, out var patchedEntry);
            if (shift == 0 && !isPatched)
            {
                continue;
            }

            long fieldPos = checked(offsetFields[info.m_PathID] + metadataFieldShift);
            if (shift != 0)
            {
                long offset = checked(info.byteStart - dataOffset + shift);
                output.Position = fieldPos;
                if (profile.Uses64BitObjectOffsets)
                {
                    if (bigEndian) BinaryPrimitives.WriteInt64BigEndian(field, offset);
                    else BinaryPrimitives.WriteInt64LittleEndian(field, offset);
                    output.Write(field);
                }
                else
                {
                    uint offset32 = checked((uint)offset);
                    if (bigEndian) BinaryPrimitives.WriteUInt32BigEndian(field, offset32);
                    else BinaryPrimitives.WriteUInt32LittleEndian(field, offset32);
                    output.Write(field[..sizeof(uint)]);
                }
            }

            if (isPatched)
            {
                output.Position = checked(fieldPos + profile.ObjectOffsetFieldSize);
                if (bigEndian) BinaryPrimitives.WriteUInt32BigEndian(field, patchedEntry.NewSize);
                else BinaryPrimitives.WriteUInt32LittleEndian(field, patchedEntry.NewSize);
                output.Write(field[..sizeof(uint)]);
            }
        }
    }

    private static OpenedFileHeaderScope OpenAndValidateFileHeaderOnly(string fullPath)
    {
        var fs = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.Read, StreamingBufferSize, FileOptions.SequentialScan);
        var manager = new AssetsManager();
        FileReader? reader = null;
        try
        {
            ValidateStreamSerializedHeader(fs, allowBigEndian: true);
            reader = FileReader.OpenPlain(fullPath, fs);
            var file = new SerializedFile(reader, manager, requireKnownFormat: true);
            ValidateSerializedFileStructure(file, reader, fs.Length);
            return new OpenedFileHeaderScope(manager, fs, reader, file.m_Objects);
        }
        catch
        {
            reader?.Dispose();
            fs.Dispose();
            manager.Clear(resetSharedState: false);
            throw;
        }
    }

    private static void ValidateStreamSerializedHeader(Stream stream, bool allowBigEndian)
        => ValidateStreamHeader(stream, allowBigEndian);

    private static void ValidateSerializedFileStructure(SerializedFile file, FileReader reader, long streamLength)
    {
        if (file.HasMismatchedSharedTreeVersion)
            throw new InvalidDataException($"Incompatible tthm encoding for serialized file format {(uint)file.header.m_Version}.");

        var profile = UnityFormatProfile.FromSerializedFile(file);

        bool hasSupportedVersion = EditFormatCapabilities.SupportsEngine(file.unityVersion, file.header.m_Version, out _);
        if (!hasSupportedVersion
            || (profile.HasTargetPlatform && file.m_TargetPlatform is BuildTarget.NoTarget or BuildTarget.UnknownPlatform))
        {
            throw new NotSupportedException($"Unsupported engine version '{file.unityVersion}' or target platform '{file.m_TargetPlatform}' for editing.");
        }

        long dataFloor;
        long dataRegionEnd;
        if (profile.MetadataAtEnd)
        {
            long metadataStart = file.OriginalMetadataStartOffset;
            if (metadataStart < profile.HeaderSize
                || metadataStart > streamLength
                || file.OriginalMetadataLength == 0
                || metadataStart + file.OriginalMetadataLength != streamLength
                || reader.Position > streamLength)
            {
                throw new InvalidDataException("Inconsistent legacy serialized metadata bounds.");
            }

            if (file.header.m_DataOffset != 0
                && (file.header.m_DataOffset < profile.HeaderSize || file.header.m_DataOffset > metadataStart))
            {
                throw new InvalidDataException("Inconsistent legacy serialized dataOffset bounds.");
            }

            dataFloor = Math.Max(profile.HeaderSize, file.header.m_DataOffset);
            dataRegionEnd = metadataStart;
        }
        else
        {
            if (reader.Position > file.header.m_DataOffset
                || file.header.m_DataOffset < profile.HeaderSize
                || (profile.Uses64BitHeaderSizes && file.header.m_DataOffset % 8 != 0)
                || reader.Position > (long)profile.HeaderSize + file.header.m_MetadataSize
                || (long)profile.HeaderSize + file.header.m_MetadataSize > file.header.m_DataOffset)
            {
                throw new InvalidDataException("Inconsistent serialized metadata bounds.");
            }

            dataFloor = file.header.m_DataOffset;
            dataRegionEnd = streamLength;
        }

        // Table order is independent of file order. Keep only the ranges for
        // overlap detection instead of materializing a sorted ObjectInfo graph.
        var ranges = new (long Start, uint Size)[file.m_Objects.Count];
        int index = 0;
        foreach (var info in file.m_Objects)
        {
            if (info.byteSize == 0
                || info.byteStart < dataFloor
                || (profile.Uses64BitObjectOffsets && info.byteStart % 8 != 0)
                || info.byteStart > dataRegionEnd - (long)info.byteSize)
            {
                throw new InvalidDataException($"Invalid object range for PathID {info.m_PathID}.");
            }
            ranges[index++] = (info.byteStart, info.byteSize);
        }
        Array.Sort(ranges);
        for (int i = 1; i < ranges.Length; i++)
        {
            if (ranges[i].Start < ranges[i - 1].Start + ranges[i - 1].Size)
                throw new InvalidDataException($"Overlapping serialized object ranges at {ranges[i].Start}.");
        }
    }

    private static void VerifyUnaffectedObjectsStreamCore(
        Stream originalStream,
        IReadOnlyList<ObjectInfo> beforeObjects,
        Stream patchedStream,
        IReadOnlyList<ObjectInfo> afterObjects,
        IReadOnlySet<long> editedPathIds,
        CancellationToken cancellationToken = default)
    {
        int unaffectedCount = 0;
        for (int i = 0; i < beforeObjects.Count; i++)
        {
            var before = beforeObjects[i];
            var after = afterObjects[i];
            if (before.m_PathID != after.m_PathID || before.typeID != after.typeID || before.classID != after.classID)
            {
                throw new InvalidDataException("Object table identity changed during verification.");
            }
            if (!editedPathIds.Contains(before.m_PathID))
            {
                if (before.byteSize != after.byteSize)
                {
                    throw new InvalidDataException($"Unaffected object PathID {before.m_PathID} size changed during verification ({before.byteSize} -> {after.byteSize}).");
                }
                unaffectedCount++;
            }
        }

        if (unaffectedCount == 0)
        {
            return;
        }

        var checkRanges = new (long OrigStart, long PatchedStart, uint Size, long PathId)[unaffectedCount];
        int writeIdx = 0;
        for (int i = 0; i < beforeObjects.Count; i++)
        {
            var before = beforeObjects[i];
            if (editedPathIds.Contains(before.m_PathID))
            {
                continue;
            }
            var after = afterObjects[i];
            checkRanges[writeIdx++] = (before.byteStart, after.byteStart, before.byteSize, before.m_PathID);
        }

        Array.Sort(checkRanges, static (a, b) => a.OrigStart.CompareTo(b.OrigStart));

        byte[] origBuf = ArrayPool<byte>.Shared.Rent(StreamingBufferSize);
        byte[] patchBuf = ArrayPool<byte>.Shared.Rent(StreamingBufferSize);
        try
        {
            for (int i = 0; i < checkRanges.Length; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var range = checkRanges[i];
                if (originalStream.Position != range.OrigStart)
                {
                    originalStream.Position = range.OrigStart;
                }
                if (patchedStream.Position != range.PatchedStart)
                {
                    patchedStream.Position = range.PatchedStart;
                }

                long remaining = range.Size;
                while (remaining > 0)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    int toRead = (int)Math.Min(StreamingBufferSize, remaining);
                    originalStream.ReadExactly(origBuf, 0, toRead);
                    patchedStream.ReadExactly(patchBuf, 0, toRead);
                    if (!origBuf.AsSpan(0, toRead).SequenceEqual(patchBuf.AsSpan(0, toRead)))
                    {
                        throw new InvalidDataException($"Unaffected object PathID {range.PathId} changed during verification.");
                    }
                    remaining -= toRead;
                }
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(origBuf);
            ArrayPool<byte>.Shared.Return(patchBuf);
        }
    }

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

    internal static int Align(int value, int alignment) => checked(value + alignment - 1) & -alignment;

    internal static long Align64(long value, long alignment) => checked(value + alignment - 1) & -alignment;

    internal sealed class OpenedSerializedScope : IDisposable
    {
        private readonly AssetsManager _manager;
        private readonly MemoryStream _stream;
        private readonly FileReader _reader;

        public OpenedSerializedScope(AssetsManager manager, MemoryStream stream, FileReader reader, SerializedObjectContext context)
        {
            _manager = manager;
            _stream = stream;
            _reader = reader;
            Context = context;
        }

        public SerializedObjectContext Context { get; }

        public void Dispose()
        {
            _reader.Dispose();
            _stream.Dispose();
            _manager.Clear(resetSharedState: false);
        }
    }

    private sealed class OpenedFileSerializedScope : IDisposable
    {
        private readonly AssetsManager _manager;
        private readonly FileReader _reader;

        public OpenedFileSerializedScope(AssetsManager manager, FileStream stream, FileReader reader, SerializedFileStreamObjectContext context)
        {
            _manager = manager;
            Stream = stream;
            _reader = reader;
            Context = context;
        }

        public FileStream Stream { get; }
        public SerializedFileStreamObjectContext Context { get; }

        public void Dispose()
        {
            _reader.Dispose();
            Stream.Dispose();
            _manager.Clear(resetSharedState: false);
        }
    }

    private sealed class OpenedFileMultiScope : IDisposable
    {
        private readonly AssetsManager _manager;
        private readonly FileReader _reader;

        public OpenedFileMultiScope(
            AssetsManager manager,
            FileStream stream,
            FileReader reader,
            SerializedFile serializedFile,
            Dictionary<long, long> offsetFields)
        {
            _manager = manager;
            Stream = stream;
            _reader = reader;
            SerializedFile = serializedFile;
            OffsetFields = offsetFields;
        }

        public FileStream Stream { get; }
        public SerializedFile SerializedFile { get; }
        public Dictionary<long, long> OffsetFields { get; }

        public void Dispose()
        {
            _reader.Dispose();
            Stream.Dispose();
            _manager.Clear(resetSharedState: false);
        }
    }

    private sealed class OpenedFileHeaderScope : IDisposable
    {
        private readonly AssetsManager _manager;
        private readonly FileReader _reader;

        public OpenedFileHeaderScope(AssetsManager manager, FileStream stream, FileReader reader, IReadOnlyList<ObjectInfo> objects)
        {
            _manager = manager;
            Stream = stream;
            _reader = reader;
            Objects = objects;
        }

        public FileStream Stream { get; }
        public IReadOnlyList<ObjectInfo> Objects { get; }

        public void Dispose()
        {
            _reader.Dispose();
            Stream.Dispose();
            _manager.Clear(resetSharedState: false);
        }
    }
}

#nullable enable
using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;

namespace AssetStudio.Editing;

internal sealed record SerializedObjectContext(
    byte[] FileBytes,
    SerializedFile SerializedFile,
    ObjectInfo TargetInfo,
    long DataOffset,
    List<ObjectInfo> Objects,
    Dictionary<long, long> OffsetFields);

public sealed class SerializedFileStreamObjectContext
{
    internal SerializedFileStreamObjectContext(
        string sourcePath,
        Stream fileStream,
        SerializedFile serializedFile,
        ObjectInfo targetInfo,
        long dataOffset,
        List<ObjectInfo> objects,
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

public sealed record UnaffectedObjectsVerificationResult(
    bool Passed,
    int TotalObjectCount,
    int UnaffectedObjectCount,
    int EditedObjectCount,
    string? FailureReason = null);

/// <summary>
/// Verified object-splicing engine for little-endian Unity SerializedFiles (formats 22 and 23).
/// Supports both in-memory splicing and file-backed streaming splicing/verification that preserves
/// alignment, updates m_FileSize and object offsets, and verifies byte-for-byte identity of every
/// unaffected object without duplicating entire files into RAM.
/// </summary>
public static class SerializedFileObjectPatcher
{
    public const int DefaultSizeLimit = 128 * 1024 * 1024;
    private const int StreamingBufferSize = 128 * 1024;

    public static SerializedFilePatchResult PatchSingleObjectFile(
        string sourcePath,
        string outputPath,
        long pathId,
        ClassIDType expectedClassId,
        Func<SerializedFileStreamObjectContext, byte[]> buildReplacementObjectBytes,
        Action<SerializedFileStreamObjectContext>? verifyEditedObject = null,
        bool overwriteOutput = false)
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
                return new MemoryStream(bytes, writable: false);
            },
            verifyEditedObject,
            overwriteOutput);
    }

    public static SerializedFilePatchResult PatchSingleObjectFile(
        string sourcePath,
        string outputPath,
        long pathId,
        ClassIDType expectedClassId,
        Func<SerializedFileStreamObjectContext, Stream> buildReplacementObjectStream,
        Action<SerializedFileStreamObjectContext>? verifyEditedObject = null,
        bool overwriteOutput = false)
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

        string fullSource = Path.GetFullPath(sourcePath);
        string fullOutput = Path.GetFullPath(outputPath);
        if (!File.Exists(fullSource))
        {
            throw new FileNotFoundException($"Serialized file not found: '{fullSource}'.", fullSource);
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

            List<ObjectInfo> beforeObjects;
            Dictionary<long, long> beforeFields;
            ObjectInfo target;
            long dataOffset;
            long replacementLen;

            using (var initial = OpenAndValidateFile(fullSource, pathId, expectedClassId))
            {
                beforeObjects = initial.Context.Objects.ToList();
                beforeFields = new Dictionary<long, long>(initial.Context.OffsetFields);
                target = initial.Context.TargetInfo;
                dataOffset = initial.Context.DataOffset;
                originalFileSize = initial.Stream.Length;
                originalObjectSize = target.byteSize;
                resolvedClassId = (ClassIDType)target.classID;

                long start = target.byteStart;
                long end = checked(start + target.byteSize);
                long tail = end == originalFileSize ? end : Align64(end, 8);
                if (tail > originalFileSize)
                {
                    throw new InvalidDataException("Unsupported padding after target object.");
                }
                VerifyZeroPadding(initial.Stream, end, tail - end);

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
                    using var repFs = new FileStream(tempReplacementPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, StreamingBufferSize, FileOptions.SequentialScan);
                    replacementLen = CopyStreamPooled(replacementStream, repFs, null);
                    repFs.Flush();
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
                    long newEnd = checked(start + replacementLen);
                    long newTail = (tail == end && end == originalFileSize) ? newEnd : Align64(newEnd, 8);
                    long shift = newTail - tail;
                    patchedFileSize = checked(originalFileSize + shift);

                    using (var tempFs = new FileStream(
                        tempOutputPath,
                        FileMode.CreateNew,
                        FileAccess.ReadWrite,
                        FileShare.None,
                        StreamingBufferSize,
                        FileOptions.SequentialScan))
                    {
                        // 1. Copy header + metadata + pre-target objects [0..start).
                        CopyStreamRangePooled(initial.Stream, 0, start, tempFs);

                        // 2. Stream replacement object bytes at start while computing edited object SHA-256.
                        using (var objHasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
                        {
                            long writtenObjBytes = CopyStreamPooled(effectiveReplacement, tempFs, objHasher);
                            if (writtenObjBytes != replacementLen)
                            {
                                throw new InvalidDataException($"Replacement object length mismatch: expected {replacementLen}, wrote {writtenObjBytes}.");
                            }
                            editedObjectSha = Convert.ToHexStringLower(objHasher.GetHashAndReset());
                        }

                        // 3. Write 8-byte alignment zero padding after edited object.
                        long padLen = newTail - newEnd;
                        if (padLen > 0)
                        {
                            Span<byte> zeros = stackalloc byte[8];
                            zeros.Clear();
                            tempFs.Write(zeros[..(int)padLen]);
                        }

                        // 4. Copy post-target objects [tail..originalFileSize).
                        long suffixLen = originalFileSize - tail;
                        if (suffixLen > 0)
                        {
                            CopyStreamRangePooled(initial.Stream, tail, suffixLen, tempFs);
                        }

                        // 5. Patch 64-bit BE m_FileSize at offset 24 and updated object table offset/size fields in-place.
                        Span<byte> buf8 = stackalloc byte[8];
                        Span<byte> buf4 = stackalloc byte[4];
                        tempFs.Position = 24;
                        BinaryPrimitives.WriteInt64BigEndian(buf8, patchedFileSize);
                        tempFs.Write(buf8);

                        foreach (var info in beforeObjects)
                        {
                            long fieldPos = beforeFields[info.m_PathID];
                            if (info == target)
                            {
                                tempFs.Position = fieldPos + 8;
                                BinaryPrimitives.WriteUInt32LittleEndian(buf4, patchedObjectSize);
                                tempFs.Write(buf4);
                            }
                            else if (info.byteStart >= tail)
                            {
                                tempFs.Position = fieldPos;
                                BinaryPrimitives.WriteInt64LittleEndian(buf8, info.byteStart - dataOffset + shift);
                                tempFs.Write(buf8);
                            }
                        }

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

            // 6. Mandatory file-backed streaming verification of edited object + EVERY unaffected object.
            using (var verified = OpenAndValidateFile(tempOutputPath, pathId, expectedClassId))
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
                    verified.Context.TargetInfo.byteSize);
                if (!string.Equals(actualEditedSha, editedObjectSha, StringComparison.Ordinal)
                    || verified.Context.TargetInfo.byteSize != patchedObjectSize)
                {
                    throw new InvalidDataException("Edited object bytes failed exact streaming verification.");
                }

                using (var origFs = new FileStream(fullSource, FileMode.Open, FileAccess.Read, FileShare.Read, StreamingBufferSize, FileOptions.SequentialScan))
                {
                    VerifyUnaffectedObjectsStreamCore(origFs, beforeObjects, verified.Stream, verified.Context.Objects, new HashSet<long> { pathId });
                }

                verifyEditedObject?.Invoke(verified.Context);
                verifiedObjectCount = verified.Context.Objects.Count;
                verifiedUnaffectedCount = verifiedObjectCount - 1;
                outputFileSha = ExternalResourceStreamPatcher.ComputeRangeSha256(verified.Stream, 0, verified.Stream.Length);
            }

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
        int sizeLimit = DefaultSizeLimit)
    {
        ArgumentNullException.ThrowIfNull(original);
        ArgumentNullException.ThrowIfNull(buildReplacementObjectBytes);
        if (original.Length > sizeLimit)
        {
            throw new NotSupportedException($"Serialized file exceeds the {sizeLimit / (1024 * 1024)} MiB editing limit.");
        }

        byte[] newObjectBytes;
        List<ObjectInfo> beforeObjects;
        Dictionary<long, long> beforeFields;
        ObjectInfo target;
        long dataOffset;

        using (var initial = OpenAndValidate(original, pathId, expectedClassId))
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

            beforeObjects = initial.Context.Objects;
            beforeFields = initial.Context.OffsetFields;
            target = initial.Context.TargetInfo;
            dataOffset = initial.Context.DataOffset;
        }

        int start = checked((int)target.byteStart);
        int end = checked(start + (int)target.byteSize);
        int tail = end == original.Length ? end : Align(end, 8);
        if (tail > original.Length || original.AsSpan(end, tail - end).ContainsAnyExcept((byte)0))
        {
            throw new InvalidDataException("Unsupported non-zero padding after target object.");
        }

        int newEnd = checked(start + newObjectBytes.Length);
        int newTail = tail == end && end == original.Length ? newEnd : Align(newEnd, 8);
        int shift = newTail - tail;
        int newSize = checked(original.Length + shift);
        if (newSize > sizeLimit)
        {
            throw new NotSupportedException($"Edited serialized file exceeds the {sizeLimit / (1024 * 1024)} MiB editing limit.");
        }

        var edited = new byte[newSize];
        original.AsSpan(0, start).CopyTo(edited);
        newObjectBytes.CopyTo(edited.AsSpan(start));
        original.AsSpan(tail).CopyTo(edited.AsSpan(newTail));

        // Format 22 & 23: 64-bit big-endian m_FileSize sits at offset 24.
        BinaryPrimitives.WriteInt64BigEndian(edited.AsSpan(24), newSize);

        foreach (var info in beforeObjects)
        {
            int field = checked((int)beforeFields[info.m_PathID]);
            if (info == target)
            {
                BinaryPrimitives.WriteUInt32LittleEndian(edited.AsSpan(field + 8), checked((uint)newObjectBytes.Length));
            }
            else if (info.byteStart >= tail)
            {
                BinaryPrimitives.WriteInt64LittleEndian(edited.AsSpan(field), info.byteStart - dataOffset + shift);
            }
        }

        using (var verified = OpenAndValidate(edited, pathId, expectedClassId))
        {
            if (verified.Context.Objects.Count != beforeObjects.Count)
            {
                throw new InvalidDataException("Object count changed during verification.");
            }

            for (int i = 0; i < beforeObjects.Count; i++)
            {
                var before = beforeObjects[i];
                var after = verified.Context.Objects[i];
                if (before.m_PathID != after.m_PathID || before.typeID != after.typeID)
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

    internal static OpenedSerializedScope OpenAndValidate(byte[] bytes, long pathId, ClassIDType expectedClassId)
    {
        if (!UnityHeaderProbe.IsSerializedFileHeader(bytes, bytes.Length))
        {
            throw new NotSupportedException("Input is not a valid Unity SerializedFile.");
        }

        uint formatVersion = BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(8));
        if (formatVersion is not (22 or 23) || bytes[16] != 0)
        {
            throw new NotSupportedException($"Editing requires a little-endian serialized file of format 22 or 23 (found format {formatVersion}, endian {bytes[16]}).");
        }

        var manager = new AssetsManager();
        var stream = new MemoryStream(bytes, writable: false);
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

    private static OpenedFileSerializedScope OpenAndValidateFile(string fullPath, long pathId, ClassIDType expectedClassId)
    {
        var fs = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.Read, StreamingBufferSize, FileOptions.SequentialScan);
        var manager = new AssetsManager();
        FileReader? reader = null;
        try
        {
            ValidateStreamSerializedHeader(fs);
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

    private static OpenedFileHeaderScope OpenAndValidateFileHeaderOnly(string fullPath)
    {
        var fs = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.Read, StreamingBufferSize, FileOptions.SequentialScan);
        var manager = new AssetsManager();
        FileReader? reader = null;
        try
        {
            ValidateStreamSerializedHeader(fs);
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

    private static void ValidateStreamSerializedHeader(Stream stream)
    {
        if (stream.Length < 48)
        {
            throw new NotSupportedException("Input is not a valid Unity SerializedFile.");
        }

        byte[] headerProbe = new byte[Math.Min(512, (int)stream.Length)];
        stream.Position = 0;
        stream.ReadExactly(headerProbe);
        stream.Position = 0;

        if (!UnityHeaderProbe.IsSerializedFileHeader(headerProbe, stream.Length))
        {
            throw new NotSupportedException("Input is not a valid Unity SerializedFile.");
        }

        uint formatVersion = BinaryPrimitives.ReadUInt32BigEndian(headerProbe.AsSpan(8, 4));
        if (formatVersion is not (22 or 23) || headerProbe[16] != 0)
        {
            throw new NotSupportedException($"Editing requires a little-endian serialized file of format 22 or 23 (found format {formatVersion}, endian {headerProbe[16]}).");
        }
    }

    private static void ValidateSerializedFileStructure(SerializedFile file, FileReader reader, long streamLength)
    {
        bool hasSupportedVersion = file.HasStandardReleaseVersion
            || file.HasTuanjieReleaseVersion
            || (file.version.Length >= 2 && (file.version[0] is >= 2020 and <= 2023 || file.version[0] == 6000));
        if (!hasSupportedVersion
            || file.m_TargetPlatform is BuildTarget.NoTarget or BuildTarget.UnknownPlatform)
        {
            throw new NotSupportedException($"Unsupported engine version '{file.unityVersion}' or target platform '{file.m_TargetPlatform}' for editing.");
        }

        if (reader.Position > file.header.m_DataOffset || file.header.m_DataOffset % 8 != 0
            || reader.Position > 48L + file.header.m_MetadataSize
            || 48L + file.header.m_MetadataSize > file.header.m_DataOffset)
        {
            throw new InvalidDataException("Inconsistent serialized metadata bounds.");
        }

        long previousEnd = file.header.m_DataOffset;
        foreach (var info in file.m_Objects.OrderBy(static info => info.byteStart))
        {
            if (info.byteSize == 0 || info.byteStart < previousEnd || info.byteStart % 8 != 0
                || info.byteStart > streamLength - (long)info.byteSize)
            {
                throw new InvalidDataException($"Invalid or overlapping object range for PathID {info.m_PathID}.");
            }
            previousEnd = info.byteStart + info.byteSize;
        }
    }

    private static void VerifyUnaffectedObjectsStreamCore(
        Stream originalStream,
        IReadOnlyList<ObjectInfo> beforeObjects,
        Stream patchedStream,
        IReadOnlyList<ObjectInfo> afterObjects,
        IReadOnlySet<long> editedPathIds)
    {
        byte[] origBuf = ArrayPool<byte>.Shared.Rent(StreamingBufferSize);
        byte[] patchBuf = ArrayPool<byte>.Shared.Rent(StreamingBufferSize);
        try
        {
            for (int i = 0; i < beforeObjects.Count; i++)
            {
                var before = beforeObjects[i];
                var after = afterObjects[i];
                if (before.m_PathID != after.m_PathID || before.typeID != after.typeID || before.classID != after.classID)
                {
                    throw new InvalidDataException("Object table identity changed during verification.");
                }

                if (editedPathIds.Contains(before.m_PathID))
                {
                    continue;
                }

                if (before.byteSize != after.byteSize)
                {
                    throw new InvalidDataException($"Unaffected object PathID {before.m_PathID} size changed during verification ({before.byteSize} -> {after.byteSize}).");
                }

                originalStream.Position = before.byteStart;
                patchedStream.Position = after.byteStart;
                long remaining = before.byteSize;
                while (remaining > 0)
                {
                    int toRead = (int)Math.Min(StreamingBufferSize, remaining);
                    originalStream.ReadExactly(origBuf, 0, toRead);
                    patchedStream.ReadExactly(patchBuf, 0, toRead);
                    if (!origBuf.AsSpan(0, toRead).SequenceEqual(patchBuf.AsSpan(0, toRead)))
                    {
                        throw new InvalidDataException($"Unaffected object PathID {before.m_PathID} changed during verification.");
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

    private static void VerifyZeroPadding(Stream stream, long offset, long length)
    {
        if (length <= 0)
        {
            return;
        }

        Span<byte> buf = stackalloc byte[8];
        stream.Position = offset;
        long remaining = length;
        while (remaining > 0)
        {
            int chunk = (int)Math.Min(buf.Length, remaining);
            stream.ReadExactly(buf[..chunk]);
            if (buf[..chunk].ContainsAnyExcept((byte)0))
            {
                throw new InvalidDataException("Unsupported non-zero padding after target object.");
            }
            remaining -= chunk;
        }
    }

    private static void CopyStreamRangePooled(Stream source, long offset, long length, Stream destination)
    {
        source.Position = offset;
        byte[] buffer = ArrayPool<byte>.Shared.Rent(StreamingBufferSize);
        try
        {
            long remaining = length;
            while (remaining > 0)
            {
                int toRead = (int)Math.Min(buffer.Length, remaining);
                int read = source.Read(buffer, 0, toRead);
                if (read <= 0)
                {
                    throw new EndOfStreamException("Unexpected end of stream while splicing serialized file.");
                }
                destination.Write(buffer, 0, read);
                remaining -= read;
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static long CopyStreamPooled(Stream source, Stream destination, IncrementalHash? hasher)
    {
        byte[] buffer = ArrayPool<byte>.Shared.Rent(StreamingBufferSize);
        long total = 0;
        try
        {
            int read;
            while ((read = source.Read(buffer, 0, buffer.Length)) > 0)
            {
                destination.Write(buffer, 0, read);
                hasher?.AppendData(buffer, 0, read);
                total += read;
            }
            return total;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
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

    private sealed class OpenedFileHeaderScope : IDisposable
    {
        private readonly AssetsManager _manager;
        private readonly FileReader _reader;

        public OpenedFileHeaderScope(AssetsManager manager, FileStream stream, FileReader reader, List<ObjectInfo> objects)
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

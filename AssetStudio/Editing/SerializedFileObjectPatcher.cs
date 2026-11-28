#nullable enable
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace AssetStudio.Editing;

internal sealed record SerializedObjectContext(
    byte[] FileBytes,
    SerializedFile SerializedFile,
    ObjectInfo TargetInfo,
    long DataOffset,
    List<ObjectInfo> Objects,
    Dictionary<long, long> OffsetFields);

/// <summary>
/// Shared verified object-splicing engine for little-endian Unity SerializedFiles (formats 22 and 23).
/// Splices a single object's bytes while preserving alignment, updating m_FileSize and subsequent
/// object offsets, and re-parsing the output to verify every unaffected object is byte-identical.
/// </summary>
public static class SerializedFileObjectPatcher
{
    public const int DefaultSizeLimit = 128 * 1024 * 1024;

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
                    || info.byteStart > bytes.Length - (long)info.byteSize)
                {
                    throw new InvalidDataException($"Invalid or overlapping object range for PathID {info.m_PathID}.");
                }
                previousEnd = info.byteStart + info.byteSize;
            }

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
}

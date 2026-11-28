using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace AssetStudio.Editing;

/// <summary>Creates a verified standalone format-22 player file with one changed TextAsset.</summary>
public static class TextAssetEditor
{
    internal const int SizeLimit = 128 * 1024 * 1024;

    public static void WriteEditedCopy(string sourcePath, long pathId, ReadOnlySpan<byte> content, string outputPath)
    {
        sourcePath = Path.GetFullPath(sourcePath);
        outputPath = Path.GetFullPath(outputPath);
        if (File.Exists(outputPath)) throw new IOException($"Output already exists: '{outputPath}'.");
        using var source = File.Open(sourcePath, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (source.Length > SizeLimit || content.Length > SizeLimit)
            throw new NotSupportedException("The standalone editor supports files and replacements up to 128 MiB.");
        var original = new byte[(int)source.Length];
        source.ReadExactly(original);
        byte[] edited = ReplacePayload(original, pathId, content);
        WriteNewFile(outputPath, edited);
    }

    internal static byte[] ReplacePayload(byte[] original, long pathId, ReadOnlySpan<byte> content)
    {
        if (original.Length > SizeLimit || content.Length > SizeLimit)
            throw new NotSupportedException("The standalone editor supports files and replacements up to 128 MiB.");
        var layout = ReadLayout(original, pathId);
        var target = layout.Target;
        int start = checked((int)target.byteStart);
        int end = checked(start + (int)target.byteSize);
        int lengthField = layout.LengthField;
        int newEnd = Align(checked(lengthField + 4 + content.Length), 4);
        int tail = end == original.Length ? end : Align(end, 8);
        if (tail > original.Length || original.AsSpan(end, tail - end).ContainsAnyExcept((byte)0))
            throw new InvalidDataException("Unsupported padding after TextAsset.");
        int newTail = tail == end && end == original.Length ? newEnd : Align(newEnd, 8);
        int shift = newTail - tail;
        int size = checked(original.Length + shift);
        if (size > SizeLimit) throw new NotSupportedException("Edited file exceeds 128 MiB.");

        var edited = new byte[size];
        original.AsSpan(0, lengthField).CopyTo(edited);
        BinaryPrimitives.WriteInt32LittleEndian(edited.AsSpan(lengthField), content.Length);
        content.CopyTo(edited.AsSpan(lengthField + 4));
        original.AsSpan(tail).CopyTo(edited.AsSpan(newTail));
        BinaryPrimitives.WriteInt64BigEndian(edited.AsSpan(24), size);
        foreach (var info in layout.Objects)
        {
            int field = checked((int)layout.Fields[info.m_PathID]);
            if (info == target)
                BinaryPrimitives.WriteInt32LittleEndian(edited.AsSpan(field + 8), newEnd - start);
            else if (info.byteStart >= tail)
                BinaryPrimitives.WriteInt64LittleEndian(edited.AsSpan(field), info.byteStart - layout.DataOffset + shift);
        }

        var verified = ReadLayout(edited, pathId);
        if (!content.SequenceEqual(edited.AsSpan(verified.LengthField + 4, verified.ContentLength)))
            throw new InvalidDataException("Edited TextAsset failed verification.");
        for (int i = 0; i < layout.Objects.Count; i++)
        {
            var before = layout.Objects[i];
            var after = verified.Objects[i];
            if (before.m_PathID != after.m_PathID || before.typeID != after.typeID ||
                (before != target && !original.AsSpan((int)before.byteStart, (int)before.byteSize)
                    .SequenceEqual(edited.AsSpan((int)after.byteStart, (int)after.byteSize))))
                throw new InvalidDataException("An unaffected object changed during verification.");
        }

        return edited;
    }

    internal static void WriteNewFile(string outputPath, byte[] edited)
    {
        var temporary = Path.Combine(Path.GetDirectoryName(outputPath)!, Path.GetRandomFileName());
        var staging = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        try
        {
            using (staging)
            {
                staging.Write(edited);
                staging.Flush(flushToDisk: true);
            }
            File.Move(temporary, outputPath, overwrite: false);
        }
        finally { File.Delete(temporary); }
    }

    private sealed record Layout(List<ObjectInfo> Objects, Dictionary<long, long> Fields, ObjectInfo Target,
        long DataOffset, int LengthField, int ContentLength);

    private static Layout ReadLayout(byte[] bytes, long pathId)
    {
        uint format = bytes.Length >= 12 ? BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(8)) : 0;
        if (!UnityHeaderProbe.IsSerializedFileHeader(bytes, bytes.Length) ||
            format is not (22 or 23) || bytes[16] != 0)
            throw new NotSupportedException("Editing requires a little-endian standalone serialized file of format 22 or 23.");
        var manager = new AssetsManager();
        using var stream = new MemoryStream(bytes, writable: false);
        using var reader = FileReader.OpenPlain("input.assets", stream);
        try
        {
            var fields = new Dictionary<long, long>();
            var file = new SerializedFile(reader, manager, requireKnownFormat: true, fields);
            if (!file.HasStandardReleaseVersion || file.version[0] is < 2020 or > 2023 && file.version[0] != 6000 ||
                file.version[0] == 6000 && file.version[1] > 9 ||
                file.m_TargetPlatform is BuildTarget.NoTarget or BuildTarget.UnknownPlatform)
                throw new NotSupportedException("Unsupported engine version or target platform for editing.");
            if (reader.Position > file.header.m_DataOffset || file.header.m_DataOffset % 8 != 0 ||
                reader.Position > 48L + file.header.m_MetadataSize || 48L + file.header.m_MetadataSize > file.header.m_DataOffset)
                throw new InvalidDataException("Inconsistent serialized metadata bounds.");
            long previousEnd = file.header.m_DataOffset;
            foreach (var info in file.m_Objects.OrderBy(info => info.byteStart))
            {
                if (info.byteSize == 0 || info.byteStart < previousEnd || info.byteStart % 8 != 0 ||
                    info.byteStart > bytes.Length - (long)info.byteSize)
                    throw new InvalidDataException("Invalid or overlapping object range.");
                previousEnd = info.byteStart + info.byteSize;
            }
            if (!file.ObjectInfoDic.TryGetValue(pathId, out var target) || target.classID != (int)ClassIDType.TextAsset)
                throw new InvalidDataException($"PathID {pathId} does not identify a TextAsset.");
            var obj = new ObjectReader(reader, file, target);
            var text = new TextAsset(obj);
            int start = checked((int)target.byteStart);
            int nameLength = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(start));
            if (nameLength < 0 || nameLength > (long)target.byteSize - 8)
                throw new InvalidDataException("Invalid TextAsset name length.");
            int field = Align(checked(start + 4 + nameLength), 4);
            int dataLength = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(field));
            if (dataLength != text.m_Script.Length || Align(checked(field + 4 + dataLength), 4) != start + target.byteSize ||
                obj.Position != start + target.byteSize)
                throw new InvalidDataException("Unsupported TextAsset layout.");
            return new Layout(file.m_Objects, fields, target, file.header.m_DataOffset, field, dataLength);
        }
        finally { manager.Clear(resetSharedState: false); }
    }

    private static int Align(int value, int alignment) => checked(value + alignment - 1) & -alignment;
}

using System;
using System.Collections.Generic;
using System.IO;

namespace AssetStudio.Editing;

public static partial class ManagedReferenceEditor
{
    private static Dictionary<long, RawPayloadSlice> CaptureFramePayloads(
        byte[] source, TypeTreeHelper.RegistryFrameDirectory frame)
    {
        Dictionary<long, RawPayloadSlice> result = [with(capacity: frame.Entries.Length)];
        long start = frame.PayloadStart;
        foreach (var (rid, _, size) in frame.Entries)
        {
            long end = checked(start + size);
            if (end > frame.End || !result.TryAdd(rid, new RawPayloadSlice(CopySlice(source, start, end), start)))
                throw new InvalidDataException($"Invalid or duplicate managed reference RID {rid}.");
            start = end;
        }
        if (start != frame.End)
            throw new InvalidDataException("Managed payloads do not fill their declared frame.");
        return result;
    }

    private static byte[] WriteFrame(
        SerializedFile file,
        TypeTree host,
        byte[] source,
        TypeTreeHelper.RegistryFrameDirectory frame,
        IReadOnlyList<RegistryRecord> records,
        long start,
        bool bigEndian)
    {
        const int entrySize = sizeof(long) + 2 * sizeof(int);
        long tableEnd = frame.PayloadStart - (long)entrySize * frame.Entries.Length - sizeof(int);
        using var output = new MemoryStream();
        output.Write(source, checked((int)start), checked((int)(tableEnd - start)));

        // Keep the original type table, including unused entries and string padding.
        // A newly selected type must already have a verified schema in the file.
        Dictionary<(string, string, string), int> indices = [with(capacity: frame.Types.Length)];
        for (int i = 0; i < frame.Types.Length; i++)
            if (!indices.TryAdd(frame.Types[i], i))
                throw new InvalidDataException("Ambiguous duplicate type in the managed-reference directory.");

        foreach (var record in records)
        {
            var type = (record.ClassName, record.NamespaceName, record.AssemblyName);
            if (record.Rid == -2 || !indices.TryAdd(type, indices.Count)) continue;
            WriteAlignedString(output, record.ClassName, bigEndian, start);
            WriteAlignedString(output, record.NamespaceName, bigEndian, start);
            WriteAlignedString(output, record.AssemblyName, bigEndian, start);
        }
        EndianWriteHelper.WriteInt32(output.GetBuffer().AsSpan(8), indices.Count, bigEndian);
        WriteInt32(output, records.Count, bigEndian);
        int directory = checked((int)output.Position);
        foreach (var record in records)
        {
            WriteInt64(output, record.Rid, bigEndian);
            WriteInt32(output, record.Rid == -2 ? -1 : indices[(record.ClassName, record.NamespaceName, record.AssemblyName)], bigEndian);
            WriteInt32(output, 0, bigEndian);
        }
        foreach (var record in records)
        {
            long before = output.Position;
            WritePayload(file, host, output, record, start, bigEndian);
            directory += entrySize;
            EndianWriteHelper.WriteUInt32(output.GetBuffer().AsSpan(directory - sizeof(uint)),
                checked((uint)(output.Position - before)), bigEndian);
        }
        EndianWriteHelper.WriteUInt32(output.GetBuffer().AsSpan(4), checked((uint)(output.Length - 8)), bigEndian);
        return output.ToArray();
    }
}

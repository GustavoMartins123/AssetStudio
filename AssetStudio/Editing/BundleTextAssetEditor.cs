using System;
using System.Buffers.Binary;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

namespace AssetStudio.Editing;

public static class BundleTextAssetEditor
{
    /// <summary>Repackages a standalone UnityFS bundle into a new uncompressed bundle. All entry names are exact.</summary>
    public static void WriteUncompressedCopy(string sourcePath, string serializedFile, long pathId,
        ReadOnlySpan<byte> content, string outputPath)
    {
        outputPath = Path.GetFullPath(outputPath);
        if (File.Exists(outputPath)) throw new IOException($"Output already exists: '{outputPath}'.");
        using var source = File.Open(sourcePath, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (source.Length > TextAssetEditor.SizeLimit) throw new NotSupportedException("Bundle exceeds 128 MiB.");
        using var reader = FileReader.OpenPlain(sourcePath, source);
        if (reader.FileType != FileType.BundleFile)
            throw new NotSupportedException("An unencrypted UnityFS bundle is required.");
        using var bundle = new BundleFile(reader, TextAssetEditor.SizeLimit);
        var original = Payload(bundle);
        var nodes = bundle.DirectoryNodes;
        if (nodes.Select(n => n.path).Distinct(StringComparer.Ordinal).Count() != nodes.Count)
            throw new InvalidDataException("Duplicate UnityFS directory entry.");
        long previousEnd = 0;
        foreach (var node in nodes.OrderBy(n => n.offset))
        {
            if (string.IsNullOrEmpty(node.path) || node.path.Contains('\uFFFD') || node.path.Length >= 32767)
                throw new InvalidDataException("Invalid UnityFS entry name.");
            if (node.size <= 0 || node.offset < previousEnd || node.offset > original.Length - node.size)
                throw new InvalidDataException("Empty, overlapping or invalid UnityFS node.");
            previousEnd = node.offset + node.size;
        }
        var target = nodes.SingleOrDefault(n => n.path == serializedFile)
            ?? throw new InvalidDataException($"No UnityFS entry named '{serializedFile}'.");
        if ((target.flags & 4) == 0) throw new InvalidDataException("The selected entry is not marked as serialized.");

        bool hashed = bundle.UncompressedDataHash.AsSpan().ContainsAnyExcept((byte)0);
        if (hashed && !MD5.HashData(original).AsSpan().SequenceEqual(bundle.UncompressedDataHash))
            throw new NotSupportedException("Unrecognized UnityFS block hash.");
        int start = checked((int)target.offset);
        int end = checked((int)(target.offset + target.size));
        byte[] replacement = TextAssetEditor.ReplacePayload(original[start..end].ToArray(), pathId, content);
        // Keep all following entries at the same alignment, including gaps unrelated to the edit.
        int padding = end == original.Length ? 0 : ((int)target.size - replacement.Length) & 15;
        int shift = replacement.Length + padding - (int)target.size;
        int length = checked(original.Length + shift);
        if (length > TextAssetEditor.SizeLimit) throw new NotSupportedException("Repacked bundle exceeds 128 MiB.");
        byte[] data = new byte[length];
        original[..start].CopyTo(data);
        replacement.CopyTo(data, start);
        original[end..].CopyTo(data.AsSpan(end + shift));

        using var table = new MemoryStream();
        table.Write(hashed ? MD5.HashData(data) : new byte[16]);
        WriteInt32(table, 1);
        WriteInt32(table, length);
        WriteInt32(table, length);
        table.Write([0, 0]); // One uncompressed storage block.
        WriteInt32(table, nodes.Count);
        foreach (var node in nodes)
        {
            WriteInt64(table, node.offset >= end ? node.offset + shift : node.offset);
            WriteInt64(table, node == target ? replacement.Length : node.size);
            WriteInt32(table, unchecked((int)node.flags));
            WriteString(table, node.path);
        }

        using var result = new MemoryStream();
        result.Write("UnityFS\0"u8);
        WriteInt32(result, (int)bundle.m_Header.version);
        WriteString(result, bundle.m_Header.unityVersion);
        WriteString(result, bundle.m_Header.unityRevision);
        long sizeField = result.Position;
        WriteInt64(result, 0);
        WriteInt32(result, checked((int)table.Length));
        WriteInt32(result, (int)table.Length);
        WriteInt32(result, (int)ArchiveFlags.BlocksAndDirectoryInfoCombined);
        if (bundle.m_Header.version >= 7)
            while (result.Position % 16 != 0) result.WriteByte(0);
        if (result.Position + table.Length + data.Length > TextAssetEditor.SizeLimit)
            throw new NotSupportedException("Repacked container exceeds 128 MiB.");
        table.WriteTo(result);
        result.Write(data);
        result.Position = sizeField;
        WriteInt64(result, result.Length);
        var bytes = result.ToArray();

        using var checkReader = FileReader.OpenPlain("repacked.bundle", new MemoryStream(bytes, writable: false));
        using var check = new BundleFile(checkReader, TextAssetEditor.SizeLimit);
        if (check.DirectoryNodes.Count != nodes.Count || !Payload(check).SequenceEqual(data))
            throw new InvalidDataException("Repacked UnityFS payload failed verification.");
        for (int i = 0; i < nodes.Count; i++)
        {
            var before = nodes[i];
            var after = check.DirectoryNodes[i];
            var expected = before == target ? replacement.AsSpan() : original.Slice((int)before.offset, (int)before.size);
            if (before.path != after.path || before.flags != after.flags ||
                !Payload(check).Slice((int)after.offset, (int)after.size).SequenceEqual(expected))
                throw new InvalidDataException($"Repacked UnityFS entry '{before.path}' failed verification.");
        }
        TextAssetEditor.WriteNewFile(outputPath, bytes);
    }

    private static ReadOnlySpan<byte> Payload(BundleFile bundle)
    {
        var stream = (MemoryStream)bundle.BlocksStream!;
        return stream.GetBuffer().AsSpan(0, checked((int)stream.Length));
    }

    private static void WriteString(Stream stream, string value)
    {
        stream.Write(Encoding.UTF8.GetBytes(value));
        stream.WriteByte(0);
    }

    private static void WriteInt32(Stream stream, int value)
    {
        Span<byte> bytes = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(bytes, value);
        stream.Write(bytes);
    }

    private static void WriteInt64(Stream stream, long value)
    {
        Span<byte> bytes = stackalloc byte[8];
        BinaryPrimitives.WriteInt64BigEndian(bytes, value);
        stream.Write(bytes);
    }
}

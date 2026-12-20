#nullable enable
using System;
using System.Buffers.Binary;
using System.IO;
using System.Threading;

namespace AssetStudio.Editing;

/// <summary>Rewrites the script field only. The shared patcher owns the serialized file layout.</summary>
public static class TextAssetEditor
{
    public static void WriteEditedCopy(string sourcePath, long pathId, ReadOnlySpan<byte> content, string outputPath)
    {
        WriteEditedCopy(sourcePath, pathId, (ReadOnlyMemory<byte>)content.ToArray(), outputPath);
    }

    public static void WriteEditedCopy(string sourcePath, long pathId, ReadOnlyMemory<byte> content, string outputPath,
        CancellationToken cancellationToken = default)
    {
        using var input = new ReadOnlyMemoryStream(content);
        WriteEditedCopy(sourcePath, pathId, input, outputPath, cancellationToken);
    }

    public static void WriteEditedCopy(string sourcePath, long pathId, Stream content, string outputPath,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(content);
        if (content.CanSeek)
        {
            _ = checked((int)content.Length);
        }

        int writtenLength = 0;
        bool allowBigEndian = AllowBigEndianForFile(sourcePath);
        SerializedFileObjectPatcher.PatchSingleObjectFile(sourcePath, outputPath, pathId, ClassIDType.TextAsset,
            ctx =>
            {
                var staged = new FileStream(Path.Combine(Path.GetTempPath(), Path.GetRandomFileName()),
                    FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, UnityFsBundleRepacker.DefaultChunkSize,
                    FileOptions.DeleteOnClose | FileOptions.SequentialScan);
                try
                {
                    writtenLength = Rewrite(ctx.FileStream, ctx.TargetInfo, ctx.SerializedFile, content, staged, cancellationToken);
                    return staged;
                }
                catch
                {
                    staged.Dispose();
                    throw;
                }
            },
            ctx =>
            {
                var layout = ReadLayout(ctx.FileStream, ctx.TargetInfo, ctx.SerializedFile);
                if (layout.Length != writtenLength)
                    throw new InvalidDataException("Reopened TextAsset has an unexpected script length.");
            },
            cancellationToken: cancellationToken,
            allowBigEndian: allowBigEndian);
    }

    internal static byte[] ReplacePayload(byte[] original, long pathId, byte[] content)
    {
        bool allowBigEndian = AllowBigEndianForHeader(original);
        return SerializedFileObjectPatcher.PatchSingleObject(original, pathId, ClassIDType.TextAsset,
            ctx =>
            {
                using var source = new ReadOnlyMemoryStream(ctx.FileBytes);
                using var input = new ReadOnlyMemoryStream(content);
                using var output = new MemoryStream();
                _ = Rewrite(source, ctx.TargetInfo, ctx.SerializedFile, input, output, default);
                return output.ToArray();
            },
            (ctx, _) =>
            {
                using var stream = new ReadOnlyMemoryStream(ctx.FileBytes);
                var layout = ReadLayout(stream, ctx.TargetInfo, ctx.SerializedFile);
                if (layout.Length != content.Length ||
                    !content.AsSpan().SequenceEqual(ctx.FileBytes.AsSpan(checked((int)layout.Field + 4), layout.Length)))
                    throw new InvalidDataException("Edited TextAsset failed verification.");
            }, allowBigEndian: allowBigEndian);
    }

    private static bool AllowBigEndianForHeader(ReadOnlySpan<byte> header)
    {
        if (header.Length < 12)
            return false;
        var format = (SerializedFileFormatVersion)BinaryPrimitives.ReadUInt32BigEndian(header[8..]);
        return EditFormatCapabilities.SupportsBigEndianText(format);
    }

    private static bool AllowBigEndianForFile(string sourcePath)
    {
        if (string.IsNullOrWhiteSpace(sourcePath))
            return false;
        string fullPath = Path.GetFullPath(sourcePath);
        if (!File.Exists(fullPath))
            return false;
        using var fs = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        if (fs.Length < 12)
            return false;
        Span<byte> header = stackalloc byte[12];
        fs.ReadExactly(header);
        return AllowBigEndianForHeader(header);
    }

    private static (long Field, int Length) ReadLayout(Stream source, ObjectInfo target, SerializedFile file)
    {
        bool bigEndian = file.header.m_Endianess != 0;
        if (bigEndian && !EditFormatCapabilities.SupportsBigEndianText(file.header.m_Version))
            throw new NotSupportedException("Unsupported big-endian TextAsset layout.");
        long end = checked(target.byteStart + target.byteSize);
        if (target.byteSize < 8) throw new InvalidDataException("Truncated TextAsset.");
        source.Position = target.byteStart;
        int nameLength = ReadLength(source, bigEndian);
        if (nameLength < 0 || nameLength > end - source.Position - 4)
            throw new InvalidDataException("Invalid TextAsset name length.");
        long field = SerializedFileObjectPatcher.Align64(source.Position + nameLength, 4);
        if (field > end - 4) throw new InvalidDataException("Invalid TextAsset name length.");
        source.Position = field;
        int length = ReadLength(source, bigEndian);
        if (length < 0 || SerializedFileObjectPatcher.Align64(source.Position + length, 4) != end)
            throw new InvalidDataException("Unsupported TextAsset layout.");
        return (field, length);
    }

    private static int ReadLength(Stream source, bool bigEndian)
    {
        Span<byte> field = stackalloc byte[4];
        source.ReadExactly(field);
        return bigEndian ? BinaryPrimitives.ReadInt32BigEndian(field) : BinaryPrimitives.ReadInt32LittleEndian(field);
    }

    private static int Rewrite(Stream source, ObjectInfo target, SerializedFile file, Stream content, Stream output,
        CancellationToken cancellationToken)
    {
        var (field, oldLength) = ReadLayout(source, target, file);
        bool bigEndian = file.header.m_Endianess != 0;
        long prefixLength = field - target.byteStart;
        source.Position = target.byteStart;
        StreamCopyHelper.CopyExactPooled(source, output, prefixLength, cancellationToken);

        int length;
        if (content.CanSeek)
        {
            length = checked((int)content.Length);
            EndianWriteHelper.WriteInt32(output, length, bigEndian);
            content.Position = 0;
            long copied = StreamCopyHelper.CopyPooled(content, output, cancellationToken);
            if (copied != length || output.Position != prefixLength + 4L + length)
                throw new InvalidDataException("TextAsset replacement length changed during writing.");
        }
        else
        {
            long lengthFieldPos = output.Position;
            EndianWriteHelper.WriteInt32(output, 0, bigEndian);
            long copied = StreamCopyHelper.CopyPooled(content, output, cancellationToken);
            length = checked((int)copied);
            long endPos = output.Position;
            if (endPos != lengthFieldPos + 4L + length)
                throw new InvalidDataException("TextAsset replacement length changed during writing.");
            output.Position = lengthFieldPos;
            EndianWriteHelper.WriteInt32(output, length, bigEndian);
            output.Position = endPos;
        }

        int padding = -length & 3;
        if (padding != 0)
        {
            Span<byte> buffer = stackalloc byte[4];
            buffer.Clear();
            source.Position = field + 4 + oldLength;
            source.ReadExactly(buffer[..Math.Min(padding, -oldLength & 3)]);
            output.Write(buffer[..padding]);
        }

        return length;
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
}

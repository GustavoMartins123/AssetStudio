#nullable enable
using System;
using System.Buffers.Binary;
using System.IO;
using System.Threading;
using AssetStudio.Storage;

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
        long originalTrailingLength = 0;
        bool allowBigEndian = AllowBigEndianForFile(sourcePath);
        SerializedFileObjectPatcher.PatchSingleObjectFile(sourcePath, outputPath, pathId, ClassIDType.TextAsset,
            ctx =>
            {
                var staged = new FileStream(
                    TempStorageRouter.Default.ResolveTempFilePath("assetstudio_text_edit", ".tmp", content.CanSeek ? Math.Max(0L, content.Length) : 0L),
                    FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, UnityFsBundleRepacker.DefaultChunkSize,
                    FileOptions.DeleteOnClose | FileOptions.SequentialScan);
                try
                {
                    writtenLength = Rewrite(ctx.FileStream, ctx.TargetInfo, ctx.SerializedFile, content, staged, out originalTrailingLength, cancellationToken);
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
                if (layout.ScriptLength != writtenLength || layout.TrailingLength != originalTrailingLength)
                    throw new InvalidDataException("Reopened TextAsset has an unexpected script or trailing layout.");
            },
            cancellationToken: cancellationToken,
            allowBigEndian: allowBigEndian);
    }

    internal static byte[] ReplacePayload(byte[] original, long pathId, byte[] content)
    {
        bool allowBigEndian = AllowBigEndianForHeader(original);
        byte[] expectedTrailing = Array.Empty<byte>();
        return SerializedFileObjectPatcher.PatchSingleObject(original, pathId, ClassIDType.TextAsset,
            ctx =>
            {
                using var source = new ReadOnlyMemoryStream(ctx.FileBytes);
                var originalLayout = ReadLayout(source, ctx.TargetInfo, ctx.SerializedFile);
                expectedTrailing = originalLayout.TrailingLength > 0
                    ? ctx.FileBytes.AsSpan(checked((int)originalLayout.TrailingOffset), checked((int)originalLayout.TrailingLength)).ToArray()
                    : Array.Empty<byte>();
                using var input = new ReadOnlyMemoryStream(content);
                using var output = new MemoryStream();
                _ = Rewrite(source, ctx.TargetInfo, ctx.SerializedFile, input, output, out _, default);
                return output.ToArray();
            },
            (ctx, _) =>
            {
                using var stream = new ReadOnlyMemoryStream(ctx.FileBytes);
                var layout = ReadLayout(stream, ctx.TargetInfo, ctx.SerializedFile);
                if (layout.ScriptLength != content.Length
                    || !content.AsSpan().SequenceEqual(ctx.FileBytes.AsSpan(checked((int)layout.FieldOffset + 4), layout.ScriptLength))
                    || layout.TrailingLength != expectedTrailing.Length
                    || (expectedTrailing.Length > 0
                        && !expectedTrailing.AsSpan().SequenceEqual(ctx.FileBytes.AsSpan(checked((int)layout.TrailingOffset), expectedTrailing.Length))))
                    throw new InvalidDataException("Edited TextAsset failed verification.");
            }, allowBigEndian: allowBigEndian);
    }

    private readonly record struct TextAssetLayout(
        long FieldOffset,
        int ScriptLength,
        long TrailingOffset,
        long TrailingLength);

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

    private static TextAssetLayout ReadLayout(Stream source, ObjectInfo target, SerializedFile file)
    {
        var profile = UnityFormatProfile.FromSerializedFile(file);
        bool bigEndian = profile.IsBigEndian;
        if (bigEndian && !EditFormatCapabilities.SupportsBigEndianText(profile.Format))
            throw new NotSupportedException("Unsupported big-endian TextAsset layout.");
        long end = checked(target.byteStart + target.byteSize);
        int editorPrefixSize = profile.GetEditorExtensionPrefixByteSize();
        if (target.byteSize < editorPrefixSize + 8) throw new InvalidDataException("Truncated TextAsset.");
        source.Position = checked(target.byteStart + editorPrefixSize);
        int nameLength = ReadLength(source, bigEndian);
        if (nameLength < 0 || nameLength > end - source.Position - 4)
            throw new InvalidDataException("Invalid TextAsset name length.");
        long nameEnd = checked(source.Position + nameLength);
        long field = nameLength > 0 ? SerializedFileObjectPatcher.Align64(nameEnd, 4) : nameEnd;
        if (field > end - 4) throw new InvalidDataException("Invalid TextAsset name length.");
        source.Position = field;
        int length = ReadLength(source, bigEndian);
        if (length < 0 || length > end - source.Position)
            throw new InvalidDataException("Unsupported TextAsset layout.");
        long scriptEnd = checked(source.Position + length);
        long alignedScriptEnd = SerializedFileObjectPatcher.Align64(scriptEnd, 4);
        if (alignedScriptEnd > end)
            throw new InvalidDataException("Unsupported TextAsset layout.");

        long trailingLength = end - alignedScriptEnd;
        if (trailingLength >= 4 && profile.HasTextAssetPathName)
        {
            source.Position = alignedScriptEnd;
            int pathNameLength = ReadLength(source, bigEndian);
            if (pathNameLength < 0 || pathNameLength > end - source.Position)
                throw new InvalidDataException($"Invalid TextAsset m_PathName length ({pathNameLength}).");
            long pathNameEnd = checked(source.Position + pathNameLength);
            long alignedPathNameEnd = pathNameLength > 0 ? SerializedFileObjectPatcher.Align64(pathNameEnd, 4) : pathNameEnd;
            if (alignedPathNameEnd > end)
                throw new InvalidDataException("Truncated TextAsset m_PathName alignment padding.");
        }

        return new TextAssetLayout(field, length, alignedScriptEnd, trailingLength);
    }

    private static int ReadLength(Stream source, bool bigEndian)
    {
        Span<byte> field = stackalloc byte[4];
        source.ReadExactly(field);
        return bigEndian ? BinaryPrimitives.ReadInt32BigEndian(field) : BinaryPrimitives.ReadInt32LittleEndian(field);
    }

    private static int Rewrite(Stream source, ObjectInfo target, SerializedFile file, Stream content, Stream output,
        out long trailingLength, CancellationToken cancellationToken)
    {
        var layout = ReadLayout(source, target, file);
        var profile = UnityFormatProfile.FromSerializedFile(file);
        bool bigEndian = profile.IsBigEndian;
        trailingLength = layout.TrailingLength;
        long prefixLength = layout.FieldOffset - target.byteStart;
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

        int padding = (int)((4L - ((target.byteStart + output.Position) & 3L)) & 3L);
        if (padding != 0)
        {
            Span<byte> buffer = stackalloc byte[4];
            buffer.Clear();
            long oldScriptEnd = layout.FieldOffset + 4L + layout.ScriptLength;
            int oldPadding = checked((int)(layout.TrailingOffset - oldScriptEnd));
            int copyPad = Math.Min(padding, Math.Max(0, oldPadding));
            if (copyPad > 0)
            {
                source.Position = oldScriptEnd;
                source.ReadExactly(buffer[..copyPad]);
            }
            output.Write(buffer[..padding]);
        }

        if (layout.TrailingLength > 0)
        {
            source.Position = layout.TrailingOffset;
            StreamCopyHelper.CopyExactPooled(source, output, layout.TrailingLength, cancellationToken);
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

using System;
using System.Buffers.Binary;
using System.IO;
using System.Linq;
using System.Threading;
using AssetStudio.Editing;
using Xunit;

namespace AssetStudio.Tests;

public sealed class SerializedSharedTreePatchTests
{
    [Theory]
    [InlineData("6000.7", 26, 33, 279)]
    [InlineData("7000.0.0a22", 28, 35, 253)]
    public void RealMetadata_OnlyFileSizeAndAffectedObjectTableFieldsCanChange(
        string version, int format, int encoding, int definitionCount)
    {
        using var manager = new AssetsManager { AutoLoadExternalDependencies = false };
        manager.LoadFiles(UnityFixtureCorpus.File($"{version}/fixture/StandaloneWindows64/lz4/fixture"));
        var file = Assert.Single(manager.assetsFileList);
        var notes = Assert.Single(file.Objects.OfType<TextAsset>(), t => t.m_Name == "notes");
        byte[] source = new byte[checked((int)file.header.m_FileSize)];
        file.reader.Position = 0;
        file.reader.BaseStream.ReadExactly(source);
        int magic = source.AsSpan(48, checked((int)file.header.m_MetadataSize)).IndexOf("mhtt"u8);
        Assert.True(magic >= 0);
        int versionOffset = magic + 48 + 4;
        Assert.Equal(encoding, BinaryPrimitives.ReadInt32LittleEndian(source.AsSpan(versionOffset)));
        byte[] patched = TextAssetEditor.ReplacePayload(source, notes.m_PathID, "a"u8.ToArray());
        using var original = SerializedFileObjectPatcher.OpenAndValidate(source, notes.m_PathID, ClassIDType.TextAsset);
        using var after = SerializedFileObjectPatcher.OpenAndValidate(patched, notes.m_PathID, ClassIDType.TextAsset);
        var ctx = after.Context;
        Assert.Equal(format, (int)ctx.SerializedFile.header.m_Version);
        Assert.Equal(definitionCount, ctx.SerializedFile.SharedTypeTreeDefinitionCount);
        Assert.Equal(2, ctx.SerializedFile.m_Externals.Count);
        Assert.Equal(2, ctx.SerializedFile.m_RefTypes!.Count);
        Assert.Equal(file.header.m_DataOffset, ctx.DataOffset);
        byte[] expected = source.AsSpan(0, (int)ctx.DataOffset).ToArray();
        BinaryPrimitives.WriteInt64BigEndian(expected.AsSpan(24), patched.Length);
        long shift = patched.Length - source.Length;
        Assert.True(shift < 0 && shift % 8 == 0);
        foreach (var info in original.Context.Objects)
        {
            int field = checked((int)original.Context.OffsetFields[info.m_PathID]);
            if (info.m_PathID == notes.m_PathID)
                BinaryPrimitives.WriteUInt32LittleEndian(expected.AsSpan(field + 8), ctx.TargetInfo.byteSize);
            else if (info.byteStart > ctx.TargetInfo.byteStart)
                BinaryPrimitives.WriteInt64LittleEndian(expected.AsSpan(field), info.byteStart - ctx.DataOffset + shift);
        }
        Assert.True(expected.AsSpan().SequenceEqual(patched.AsSpan(0, expected.Length)));

        byte[] incompatible = (byte[])source.Clone();
        BinaryPrimitives.WriteInt32LittleEndian(incompatible.AsSpan(versionOffset), encoding == 33 ? 35 : 33);
        Assert.Throws<InvalidDataException>(() => TextAssetEditor.ReplacePayload(incompatible, notes.m_PathID, "x"u8.ToArray()));
    }

    [Theory]
    [InlineData(22)]
    [InlineData(23)]
    [InlineData(26)]
    [InlineData(28)]
    public void SyntheticBigEndian_NonSeekableStreamingPreservesOpaqueGapsAndHeader(int format)
    {
        var temp = Directory.CreateTempSubdirectory();
        try
        {
            string input = Path.Combine(temp.FullName, "input.assets");
            string output = Path.Combine(temp.FullName, "output.assets");
            byte[] source = BuildBigEndian(format);
            File.WriteAllBytes(input, source);
            byte[] replacement = new byte[20];
            BinaryPrimitives.WriteInt32BigEndian(replacement.AsSpan(4), 12);
            "abcde0123456"u8.CopyTo(replacement.AsSpan(8));
            var result = SerializedFileObjectPatcher.PatchSingleObjectFile(input, output, long.MinValue + 7,
                ClassIDType.TextAsset, _ => new NonSeekable(replacement), allowBigEndian: true);
            Assert.Equal(1, result.VerifiedUnaffectedObjectCount);
            byte[] patched = File.ReadAllBytes(output);
            var memory = SerializedFileObjectPatcher.PatchSingleObject(source, long.MinValue + 7,
                ClassIDType.TextAsset, _ => replacement, allowBigEndian: true);
            Assert.Equal(memory, patched);
            Assert.Equal(memory, TextAssetEditor.ReplacePayload(source, long.MinValue + 7, replacement[8..]));
            Assert.Equal(source, File.ReadAllBytes(input));
            Assert.Equal(source.Length + 8, patched.Length);
            Assert.Equal(source[..24], patched[..24]);
            Assert.Equal(source[32..48], patched[32..48]);
            Assert.Equal(source[268..], patched[276..]);
            Assert.Equal(replacement, patched[256..276]);
            Assert.Equal(1, patched[16]);
            Assert.Equal(24L, BinaryPrimitives.ReadInt64BigEndian(patched.AsSpan(104)));
            Assert.Equal(20u, BinaryPrimitives.ReadUInt32BigEndian(patched.AsSpan(136)));
        }
        finally { temp.Delete(recursive: true); }
    }

    [Theory]
    [InlineData(22)]
    [InlineData(23)]
    [InlineData(26)]
    [InlineData(28)]
    public void PatchSingleObjectFile_DefaultsToRejectingBigEndian(int format)
    {
        var temp = Directory.CreateTempSubdirectory();
        try
        {
            string input = Path.Combine(temp.FullName, "input.assets");
            string output = Path.Combine(temp.FullName, "output.assets");
            File.WriteAllBytes(input, BuildBigEndian(format));
            byte[] replacement = new byte[12];
            BinaryPrimitives.WriteInt32BigEndian(replacement.AsSpan(4), 4);
            "test"u8.CopyTo(replacement.AsSpan(8));

            Assert.Throws<NotSupportedException>(() => SerializedFileObjectPatcher.PatchSingleObjectFile(
                input, output, long.MinValue + 7, ClassIDType.TextAsset, _ => replacement));
            Assert.False(File.Exists(output));
        }
        finally { temp.Delete(recursive: true); }
    }

    [Theory]
    [InlineData(22)]
    [InlineData(23)]
    [InlineData(26)]
    [InlineData(28)]
    public void TextAssetEditor_BigEndian_SupportsReadOnlyMemoryAndNonSeekableStream(int format)
    {
        var temp = Directory.CreateTempSubdirectory();
        try
        {
            string input = Path.Combine(temp.FullName, "input.assets");
            string outMem = Path.Combine(temp.FullName, "out-mem.assets");
            string outStream = Path.Combine(temp.FullName, "out-stream.assets");
            byte[] source = BuildBigEndian(format);
            File.WriteAllBytes(input, source);

            byte[] payload = "non-seekable-big-endian-payload!"u8.ToArray();
            TextAssetEditor.WriteEditedCopy(input, long.MinValue + 7, (ReadOnlyMemory<byte>)payload, outMem);
            using (var nonSeekable = new NonSeekable(payload))
            {
                TextAssetEditor.WriteEditedCopy(input, long.MinValue + 7, nonSeekable, outStream);
            }

            byte[] memBytes = File.ReadAllBytes(outMem);
            byte[] streamBytes = File.ReadAllBytes(outStream);
            Assert.Equal(memBytes, streamBytes);
            Assert.Equal(TextAssetEditor.ReplacePayload(source, long.MinValue + 7, payload), streamBytes);

            using var manager = new AssetsManager { AutoLoadExternalDependencies = false };
            manager.LoadFiles(outStream);
            var sf = Assert.Single(manager.assetsFileList);
            Assert.True(sf.TryGetObject(long.MinValue + 7, out var obj));
            var textAsset = Assert.IsType<TextAsset>(obj);
            Assert.Equal(payload, textAsset.m_Script);
        }
        finally { temp.Delete(recursive: true); }
    }

    [Fact]
    public void TextAssetEditor_NegativeNameLength_ThrowsInvalidDataException()
    {
        byte[] corrupted = BuildBigEndian(28);
        BinaryPrimitives.WriteInt32BigEndian(corrupted.AsSpan(256), -4);
        Assert.Throws<InvalidDataException>(() =>
            TextAssetEditor.ReplacePayload(corrupted, long.MinValue + 7, "ok"u8.ToArray()));
    }

    [Fact]
    public void SyntheticLargeStream_CanInspectOffsetsBeyondFourGiBAndCancelBeforePublishing()
    {
        var temp = Directory.CreateTempSubdirectory();
        try
        {
            string input = Path.Combine(temp.FullName, "input.assets");
            string output = Path.Combine(temp.FullName, "output.assets");
            const long offset = 1L << 32;
            var source = BuildBigEndian(28);
            BinaryPrimitives.WriteInt64BigEndian(source.AsSpan(104), offset);
            BinaryPrimitives.WriteInt64BigEndian(source.AsSpan(24), offset + 256 + 12);
            using (var stream = File.Create(input))
            {
                stream.Write(source);
                stream.SetLength(offset + 256 + 12);
            }
            using var cts = new CancellationTokenSource();
            Assert.Throws<OperationCanceledException>(() => SerializedFileObjectPatcher.PatchSingleObjectFile(
                input, output, long.MinValue + 7, ClassIDType.TextAsset, ctx =>
                {
                    Assert.Equal(offset + 256, ctx.Objects[0].byteStart);
                    cts.Cancel();
                    return ctx.ReadTargetObjectBytes();
                }, cancellationToken: cts.Token, allowBigEndian: true));
            Assert.False(File.Exists(output));
            Assert.Single(temp.GetFiles());
        }
        finally { temp.Delete(recursive: true); }
    }

    private sealed class NonSeekable(byte[] data) : MemoryStream(data, writable: false)
    {
        public override bool CanSeek => false;
    }

    private static byte[] BuildBigEndian(int format)
    {
        var bytes = new byte[284];
        void Int(int offset, int value) => BinaryPrimitives.WriteInt32BigEndian(bytes.AsSpan(offset), value);
        void Long(int offset, long value) => BinaryPrimitives.WriteInt64BigEndian(bytes.AsSpan(offset), value);
        Int(8, format);
        bytes[16] = 1;
        bytes[18] = 0x9f;
        Int(20, 128);
        Long(24, bytes.Length);
        Long(32, 256);
        Long(40, 441);
        ReadOnlySpan<byte> engineVersion = format switch
        {
            22 => "2022.3.1f1"u8,
            23 => "6000.3.1f1"u8,
            26 => "6000.7.1f1"u8,
            _ => "7000.0.0a2"u8
        };
        engineVersion.CopyTo(bytes.AsSpan(48));
        Int(59, (int)BuildTarget.StandaloneWindows64);
        Int(64, 1);
        Int(68, (int)ClassIDType.TextAsset);
        bytes[73] = bytes[74] = 0xff;
        Int(91, 2);
        Long(96, long.MaxValue);
        Long(104, 16);
        Int(112, 12);
        Long(120, long.MinValue + 7);
        Int(136, 12);
        bytes[172] = 0xde;
        bytes[218] = 0xfa;
        Int(260, 4);
        "textGAP!"u8.CopyTo(bytes.AsSpan(264));
        Int(276, 4);
        "next"u8.CopyTo(bytes.AsSpan(280));
        return bytes;
    }
}

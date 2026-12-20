using System;
using System.Buffers.Binary;
using System.IO;
using System.Linq;
using System.Text;
using AssetStudio.Editing;
using Xunit;

namespace AssetStudio.Tests;

public sealed class UnityFsV9DependencyTests
{
    private const string Owner = "CAB-00000000000000000000000000000001";
    private const string Dependency = "CAB-00000000000000000000000000000002";
    private const long ExternalPathId = -0x1_0000_0007;

    [Theory]
    [InlineData("6000.7.1f1", 26)]
    [InlineData("7000.0.0a22", 28)]
    public void SyntheticTwoCabBundle_PreloadedPointerStillResolvesAfterResizingBothFiles(string version, int format)
    {
        var temp = Directory.CreateTempSubdirectory("two-cab-");
        try
        {
            string source = Path.Combine(temp.FullName, "original");
            string first = Path.Combine(temp.FullName, "owner");
            string second = Path.Combine(temp.FullName, "dependency");
            byte[] input = BuildBundle(version, format);
            File.WriteAllBytes(source, input);
            byte[] pointer = Verify(source, "text", "text");
            const string title = "resize the object preceding the preload table";
            BundleTextAssetEditor.WriteRepackedCopy(source, Owner, 1, Encoding.UTF8.GetBytes(title), first, UnityFsCompressionMode.Lz4);
            Assert.Equal(pointer, Verify(first, title, "text"));
            const string content = "external content reached through FileID 1";
            BundleTextAssetEditor.WriteRepackedCopy(first, Dependency, ExternalPathId, Encoding.UTF8.GetBytes(content),
                second, UnityFsCompressionMode.Lz4HC);
            Assert.Equal(pointer, Verify(second, title, content));
            Assert.Equal(input, File.ReadAllBytes(source));
        }
        finally { temp.Delete(recursive: true); }

        byte[] Verify(string path, string title, string content)
        {
            using var manager = new AssetsManager { AutoLoadExternalDependencies = false };
            manager.LoadFiles(path);
            Assert.Equal(2, manager.assetsFileList.Count);
            var owner = Assert.Single(manager.assetsFileList, file => file.fileName == Owner);
            var dependency = Assert.Single(manager.assetsFileList, file => file.fileName == Dependency);
            Assert.Equal(format, (int)owner.header.m_Version);
            Assert.Equal(format, (int)dependency.header.m_Version);
            Assert.Equal(title, Encoding.UTF8.GetString(Assert.Single(owner.Objects.OfType<TextAsset>()).m_Script));
            Assert.Equal(Dependency, Assert.Single(owner.m_Externals).fileName);
            var bundle = Assert.Single(owner.Objects.OfType<AssetBundle>());
            var pointer = Assert.Single(bundle.m_PreloadTable);
            Assert.Equal(1, pointer.m_FileID);
            Assert.Equal(ExternalPathId, pointer.m_PathID);
            Assert.True(pointer.TryGetAssetsFile(out var resolved));
            Assert.Same(dependency, resolved);
            Assert.True(pointer.TryGet<TextAsset>(out var text));
            Assert.Same(dependency, text.assetsFile);
            Assert.Equal(content, Encoding.UTF8.GetString(text.m_Script));
            return bundle.GetRawData();
        }
    }

    private static byte[] BuildCab(string version, int format, bool owner)
    {
        using var input = new MemoryStream();
        using var writer = new BinaryWriter(input);
        writer.Write(new byte[48]);
        writer.Write(Encoding.ASCII.GetBytes(version + "\0"));
        writer.Write((int)BuildTarget.StandaloneWindows64);
        writer.Write(false);
        writer.Write(owner ? 2 : 1);
        WriteType(ClassIDType.TextAsset);
        if (owner) WriteType(ClassIDType.AssetBundle);
        writer.Write(owner ? 2 : 1);
        while ((input.Position & 3) != 0) writer.Write((byte)0);
        WriteInfo(owner ? 1 : ExternalPathId, 0, 12, 0);
        if (owner) WriteInfo(2, 16, 72, 1);
        writer.Write(0); // Script types
        writer.Write(owner ? 1 : 0);
        if (owner)
        {
            writer.Write((byte)0);
            writer.Write(new byte[16]);
            writer.Write(0);
            writer.Write(Encoding.ASCII.GetBytes("archive:/" + Dependency + "/" + Dependency + "\0"));
        }
        writer.Write(0); // Reference types
        writer.Write(0); // Shared trees
        writer.Write((byte)0);
        if (format == 28) writer.Write(0L);
        int metadata = (int)input.Length - 48;
        while ((input.Position & 15) != 0) writer.Write((byte)0);
        long data = input.Position;
        writer.Write(0);
        writer.Write(4);
        writer.Write("text"u8);
        if (owner)
        {
            writer.Write(0); // Object alignment
            writer.Write(0); // AssetBundle name
            writer.Write(1); // Preload count
            writer.Write(1); // FileID
            writer.Write(ExternalPathId);
            writer.Write(new byte[52]); // Empty container, main asset and remaining bundle fields
        }
        byte[] bytes = input.ToArray();
        BinaryPrimitives.WriteInt32BigEndian(bytes.AsSpan(8), format);
        BinaryPrimitives.WriteInt32BigEndian(bytes.AsSpan(20), metadata);
        BinaryPrimitives.WriteInt64BigEndian(bytes.AsSpan(24), bytes.Length);
        BinaryPrimitives.WriteInt64BigEndian(bytes.AsSpan(32), data);
        return bytes;

        void WriteType(ClassIDType type)
        {
            writer.Write((int)type);
            writer.Write(false);
            writer.Write((short)-1);
            writer.Write(new byte[16]);
        }

        void WriteInfo(long id, long offset, int size, int type)
        {
            writer.Write(id);
            writer.Write(offset);
            writer.Write(size);
            writer.Write(type);
        }
    }

    private static byte[] BuildBundle(string version, int format)
    {
        byte[] a = BuildCab(version, format, true);
        byte[] b = BuildCab(version, format, false);
        int length = a.Length + b.Length;
        using var table = new MemoryStream();
        using var writer = new BinaryWriter(table);
        writer.Write(new byte[16]);
        writer.Write(BinaryPrimitives.ReverseEndianness(1));
        writer.Write(BinaryPrimitives.ReverseEndianness(length));
        writer.Write(BinaryPrimitives.ReverseEndianness(length));
        writer.Write((ushort)0);
        writer.Write(0L);
        writer.Write(BinaryPrimitives.ReverseEndianness(2));
        Entry(Owner, 0, a.Length);
        Entry(Dependency, a.Length, b.Length);
        int tableSize = (int)table.Length;
        int data = (64 + tableSize + 15) & ~15;
        byte[] raw = new byte[data + ((length + 15) & ~15)];
        byte[] prefix = Encoding.ASCII.GetBytes("UnityFS\0\0\0\0\t5.x.x\0" + version + "\0");
        prefix.CopyTo(raw, 0);
        var header = raw.AsSpan(prefix.Length);
        BinaryPrimitives.WriteInt64BigEndian(header, raw.Length);
        BinaryPrimitives.WriteInt32BigEndian(header[8..], tableSize);
        BinaryPrimitives.WriteInt32BigEndian(header[12..], tableSize);
        BinaryPrimitives.WriteUInt32BigEndian(header[16..],
            (uint)(ArchiveFlags.BlocksAndDirectoryInfoCombined | ArchiveFlags.BlockInfoNeedPaddingAtStart));
        table.ToArray().CopyTo(raw, 64);
        a.CopyTo(raw, data);
        b.CopyTo(raw, data + a.Length);
        return raw;

        void Entry(string name, long offset, long size)
        {
            writer.Write(BinaryPrimitives.ReverseEndianness(offset));
            writer.Write(BinaryPrimitives.ReverseEndianness(size));
            writer.Write(BinaryPrimitives.ReverseEndianness(4));
            writer.Write(Encoding.ASCII.GetBytes(name + "\0"));
        }
    }
}

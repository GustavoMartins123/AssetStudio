#nullable enable
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using AssetStudio.CLI;
using AssetStudio.Editing;
using Xunit;

namespace AssetStudio.Tests;

public sealed partial class MeshResourceRepackerTests
{
    private const string Destination = "migrated.resS";
    private static string MigrationGlb => Path.Combine(SyntheticSerializedFile.LocateRepositoryRoot(), "AssetStudio.Tests",
        "Fixtures", "Blender", "real-roundtrip", "blender_roundtrip_sparse.glb");

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(true, false)]
    public void Migration_CliAndBatchPublishRequestedResourceAndKeepOriginalBackup(bool batch, bool streamed)
    {
        var dir = Directory.CreateTempSubdirectory("mesh-ress-cli-");
        try
        {
            string output = Path.Combine(dir.FullName, "out");
            string source = Path.Combine(dir.FullName, Assets);
            File.Copy(Fixture(Assets), source);
            File.Copy(Fixture(Assets + ".resS"), source + ".resS");
            string manifest = Path.Combine(dir.FullName, "batch.json");
            using var stdout = new StringWriter();
            using var stderr = new StringWriter();
            string[] args;
            if (batch)
            {
                var operation = new { type = "mesh", pathId = 4, file = MigrationGlb, streamed, resSFile = Destination };
                File.WriteAllText(manifest, JsonSerializer.Serialize(new { operations = new[] { operation } }));
                args = ["edit-batch", source, manifest, output];
            }
            else
            {
                args = ["edit-mesh", source, "4", MigrationGlb, output, streamed ? "--streamed" : "--inline", "--ress-file", Destination];
            }
            int exit = CliRunner.Run(args, stdout, stderr);
            if (!streamed)
            {
                Assert.NotEqual(0, exit);
                Assert.False(Directory.Exists(output));
                return;
            }
            Assert.True(exit == 0, stderr.ToString());
            string edited = Path.Combine(output, Assets);
            Assert.Equal(File.ReadAllBytes(source), File.ReadAllBytes(edited + ".bak"));
            Assert.Equal(File.ReadAllBytes(source + ".resS").AsSpan(26160, 524280).ToArray(), File.ReadAllBytes(edited + ".resS"));
            Assert.True(File.Exists(Path.Combine(output, Destination)));
            using var manager = new AssetsManager();
            manager.LoadFiles(edited);
            var mesh = Assert.Single(Assert.Single(manager.assetsFileList).Objects.OfType<Mesh>(), m => m.m_PathID == 4);
            Assert.Equal(Destination, mesh.m_StreamData!.path);
            mesh.EnsureProcessed();
            Assert.Equal(100, mesh.m_VertexCount);
        }
        finally { dir.Delete(true); }
    }

    [Theory]
    [InlineData(UnityFsCompressionMode.None)]
    [InlineData(UnityFsCompressionMode.Lz4)]
    [InlineData(UnityFsCompressionMode.Lz4HC)]
    public void Migration_BlenderMeshMovesToNewUnityFsNode(UnityFsCompressionMode compression)
    {
        var dir = Directory.CreateTempSubdirectory("mesh-ress-migrate-");
        try
        {
            string output = Path.Combine(dir.FullName, "stream.bundle");
            var spec = GltfMeshImporter.LoadFromFile(MigrationGlb, writeToStreamedResS: true, resSFileName: Destination);
            var result = MeshEditor.WriteBundleEditedCopy(Fixture("stream.bundle"), Cab, Wave, spec, output, compression);
            Assert.Equal(Destination, result.SidecarResSPath);
            using var reader = new FileReader(output);
            using var bundle = new BundleFile(reader, UnityFsBundleRepacker.SizeLimit);
            Assert.DoesNotContain(bundle.DirectoryNodes, node => node.path == Resource);
            var payload = UnityFsBundleRepacker.GetBundlePayload(bundle);
            var cab = GetEntry(bundle, payload, Cab);
            int field = cab.IndexOf(Encoding.UTF8.GetBytes($"archive:/{Cab}/{Destination}")) - 16;
            Assert.True(field >= 0);
            Assert.Equal(0, BinaryPrimitives.ReadInt64LittleEndian(cab[field..]));
            Assert.Equal(GetEntry(bundle, payload, Destination).Length, BinaryPrimitives.ReadInt32LittleEndian(cab[(field + 8)..]));
        }
        finally { dir.Delete(true); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Migration_StrippedPlayerRetainsCubemapAndPublishesBothSidecars(bool batch)
    {
        var dir = Directory.CreateTempSubdirectory("mesh-ress-player-");
        try
        {
            string target = Path.Combine(dir.FullName, Assets);
            var spec = Triangle(true, Destination);
            if (batch)
            {
                var result = BatchAssetEditor.WriteStandaloneBatchEditedCopy(Fixture(Assets),
                    [new BatchMeshEdit(null, 4, spec)], target);
                Assert.Equal(2, result.SidecarPaths.Count);
            }
            else
            {
                var result = MeshEditor.WriteStandaloneEditedCopy(Fixture(Assets), 4, spec, target);
                Assert.Equal(Path.Combine(dir.FullName, Destination), result.SidecarResSPath);
            }
            using var manager = new AssetsManager();
            manager.LoadFiles(target);
            var file = Assert.Single(manager.assetsFileList);
            Assert.All(file.m_Types, t => Assert.False(t.HasEmbeddedTypeTree));
            var cube = Assert.Single(file.Objects.OfType<Cubemap>()).Image;
            var mesh = Assert.Single(file.Objects.OfType<Mesh>(), m => m.m_PathID == 4);
            Assert.Equal(Assets + ".resS", cube.m_StreamData!.path);
            Assert.Equal(0, cube.m_StreamData.offset);
            byte[] pixels = File.ReadAllBytes(Fixture(Assets + ".resS")).AsSpan(26160, 524280).ToArray();
            Assert.Equal(pixels, cube.image_data.GetData());
            Assert.Equal(pixels, File.ReadAllBytes(target + ".resS"));
            Assert.Equal(Destination, mesh.m_StreamData!.path);
            Assert.Equal(0, mesh.m_StreamData.offset);
            mesh.EnsureProcessed();
            Assert.Equal(spec.Positions, mesh.m_Vertices);
            Assert.Equal(mesh.m_VertexData!.m_DataSize, File.ReadAllBytes(Path.Combine(dir.FullName, Destination)));
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public void Migration_SecondSidecarCollisionAndVerificationFailureLeaveNoPartialOutputs()
    {
        var dir = Directory.CreateTempSubdirectory("mesh-ress-rollback-");
        try
        {
            string output = Path.Combine(dir.FullName, Assets);
            string destination = Path.Combine(dir.FullName, Destination);
            File.WriteAllBytes(destination, [17, 18]);
            Assert.Throws<IOException>(() => MeshEditor.WriteStandaloneEditedCopy(Fixture(Assets), 4,
                Triangle(true, Destination), output));
            Assert.Equal(new byte[] { 17, 18 }, File.ReadAllBytes(destination));
            Assert.Single(dir.GetFiles());
            File.Delete(destination);
            Assert.Throws<InvalidDataException>(() => BatchAssetEditor.WriteVerifiedStandaloneCopy(output, [1],
                [(Assets + ".resS", new byte[] { 2 }), (Destination, new byte[] { 3 })], () =>
                {
                    Assert.Equal(3, dir.GetFiles().Length);
                    throw new InvalidDataException("Injected verification failure");
                }));
            Assert.Empty(dir.GetFiles());
        }
        finally { dir.Delete(true); }
    }

    [Theory]
    [InlineData("matching")]
    [InlineData("missing")]
    [InlineData("wrongHash")]
    [InlineData("badRange")]
    public void Migration_NestedAliasesInStrippedSiblingUseExactSchemaAndBothRelocations(string scenario)
    {
        const string other = "CAB-0f99854a950d1b101c1d0e1168faa2bb";
        var dir = Directory.CreateTempSubdirectory("mesh-ress-nested-");
        try
        {
            string source = Path.Combine(dir.FullName, "source.bundle");
            string output = Path.Combine(dir.FullName, "output.bundle");
            byte[] owner = StrippedOwner(26160, scenario == "badRange" ? 120u : 32u);
            UnityFsBundleRepacker.RepackBundle(Fixture("stream.bundle"), source, (bundle, payload) =>
            {
                var before = new byte[26163];
                GetEntry(bundle, payload, Resource)[..26148].CopyTo(before);
                before[^3] = 37;
                var after = new byte[39];
                after[32] = 42;
                return [new(other, owner, 4u), new(Resource, before), new(Destination, after, 0u)];
            });
            var schemas = new TypeTreeStore();
            byte[] hash = OwnerHash.ToArray();
            if (scenario == "wrongHash") hash[0]++;
            if (scenario != "missing")
                schemas.AddExternalSchemas([new ExternalTypeTreeEntry(OwnerClass, OwnerSchema(), typeHash: hash)]);
            var spec = Triangle(true, Destination, schemas);
            BatchEditResult Edit() => BatchAssetEditor.WriteBundleBatchEditedCopy(source, [new BatchMeshEdit(Cab, Wave, spec)], output);
            if (scenario != "matching")
            {
                Assert.Throws<InvalidDataException>(() => Edit());
                Assert.False(File.Exists(output));
                return;
            }
            var result = Edit();
            Assert.Equal(4, result.ModifiedEntryCount);
            using var reader = new FileReader(output);
            using var archive = new BundleFile(reader, UnityFsBundleRepacker.SizeLimit);
            var bytes = UnityFsBundleRepacker.GetBundlePayload(archive);
            Assert.Equal(StrippedOwner(0, 0), GetEntry(archive, bytes, other).ToArray());
            Assert.Equal(new byte[] { 37, 0, 0 }, GetEntry(archive, bytes, Resource).ToArray());
            var migrated = GetEntry(archive, bytes, Destination);
            Assert.Equal(42, migrated[0]);
            Assert.False(migrated[1..16].ContainsAnyExcept((byte)0));
            var cab = GetEntry(archive, bytes, Cab);
            int field = cab.IndexOf(Encoding.UTF8.GetBytes($"archive:/{Cab}/{Destination}")) - 16;
            Assert.Equal(16, BinaryPrimitives.ReadInt64LittleEndian(cab[field..]));
            Assert.Equal(migrated.Length - 16, BinaryPrimitives.ReadInt32LittleEndian(cab[(field + 8)..]));
        }
        finally { dir.Delete(true); }
    }

    // Deliberately synthetic custom class in a second CAB. Its array contains
    // two identical aliases per file, with different offset widths per field.
    private const int OwnerClass = 1730000001;
    private static readonly byte[] OwnerHash = Convert.FromHexString("233B84A9BB2BDA2CF352FF2416171EF5");

    private static TypeTree OwnerSchema() => new()
    {
        m_Nodes =
        [
            new("CustomOwner", "Base", 0, false),
            new("vector", "items", 1, false),
            new("Array", "Array", 2, true),
            new("int", "size", 3, false),
            new("Pair", "data", 3, false),
            new("StreamingInfo", "first", 4, false),
            new("UInt64", "offset", 5, false),
            new("UInt32", "size", 5, false),
            new("string", "path", 5, false),
            new("StreamingInfo", "second", 4, false),
            new("UInt32", "offset", 5, false),
            new("UInt32", "size", 5, false),
            new("string", "path", 5, false)
        ]
    };

    private static byte[] StrippedOwner(long first, uint second)
    {
        using var body = new MemoryStream();
        using var writer = new BinaryWriter(body, Encoding.UTF8, leaveOpen: true);
        writer.Write(2);
        for (int i = 0; i < 2; i++)
        {
            writer.Write(first);
            WriteRange(Uri);
            writer.Write(second);
            WriteRange($"archive:/{Cab}/{Destination}");
        }
        void WriteRange(string name)
        {
            writer.Write(3u);
            byte[] path = Encoding.UTF8.GetBytes(name);
            writer.Write(path.Length);
            writer.Write(path);
            while ((body.Position & 3) != 0) writer.Write((byte)0);
        }

        return SyntheticSerializedFile.BuildStrippedNativeObjects(OwnerClass, OwnerHash, [(1, body.ToArray())], out _);
    }

    [Theory]
    [InlineData(26u)]
    [InlineData(28u)]
    public void SharedTypeTreesV3RegistryFrame_VisitFieldsVisitsStreamingInfoAndFailsClosedOnUnknownType(uint formatVersion)
    {
        string targetUri = $"archive:/{Cab}/{Destination}";
        byte[] validFile = BuildV3RegistryOwnerFile(formatVersion, 32L, 3u, targetUri, includeRefType: true, out int expectedOffsetField);
        using (var manager = new AssetsManager())
        using (var ms = new MemoryStream(validFile, writable: false))
        using (var fr = FileReader.OpenPlain("v3-valid.assets", ms))
        {
            var sf = new SerializedFile(fr, manager, requireKnownFormat: true);
            var info = Assert.Single(sf.m_Objects);
            var tree = info.serializedType!.m_Type!;
            Assert.DoesNotContain(tree.m_Nodes, n => n.m_Type is "StreamingInfo" or "ManagedReferencesRegistry");
            Assert.Contains(tree.m_Nodes, n => (n.m_TypeFlags & 0x10) != 0);

            var reader = new ObjectReader(fr, sf, info);
            reader.Reset();
            Assert.True(reader.HasSharedTypeTrees);

            var visited = new List<(int FieldOffset, long Offset, uint Size, string Path)>();
            TypeTreeHelper.VisitFields(tree, reader, (fields, _, input, index) =>
            {
                if (fields[index].m_Type != "StreamingInfo") return false;
                int fieldOffset = checked((int)(input.Position - input.byteStart));
                long offset = input.ReadInt64();
                uint size = input.ReadUInt32();
                string path = input.ReadAlignedString();
                visited.Add((fieldOffset, offset, size, path));
                return true;
            });

            var found = Assert.Single(visited);
            Assert.Equal(expectedOffsetField, found.FieldOffset);
            Assert.Equal(32L, found.Offset);
            Assert.Equal(3u, found.Size);
            Assert.Equal(targetUri, found.Path);
            Assert.Equal(info.byteStart + info.byteSize, reader.Position);
        }

        byte[] unknownRefFile = BuildV3RegistryOwnerFile(formatVersion, 32L, 3u, targetUri, includeRefType: false, out _);
        using (var manager = new AssetsManager())
        using (var ms = new MemoryStream(unknownRefFile, writable: false))
        using (var fr = FileReader.OpenPlain("v3-unknown.assets", ms))
        {
            var sf = new SerializedFile(fr, manager, requireKnownFormat: true);
            var info = Assert.Single(sf.m_Objects);
            var tree = info.serializedType!.m_Type!;
            var reader = new ObjectReader(fr, sf, info);
            reader.Reset();

            Assert.Throws<InvalidDataException>(() => TypeTreeHelper.VisitFields(tree, reader, static (_, _, _, _) => false));
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Migration_Format28V3RegistryFrameSiblingPreservesReferencedRangeAndFailsClosedOnUnknownType(bool includeRefType)
    {
        const string other = "CAB-0f99854a950d1b101c1d0e1168faa2be";
        var dir = Directory.CreateTempSubdirectory("mesh-ress-v3-");
        try
        {
            string source = Path.Combine(dir.FullName, "source.bundle");
            string output = Path.Combine(dir.FullName, "output.bundle");
            string targetUri = $"archive:/{Cab}/{Destination}";
            byte[] siblingFile = BuildV3RegistryOwnerFile(28u, 0L, 3u, targetUri, includeRefType, out _);
            UnityFsBundleRepacker.RepackBundle(Fixture("stream.bundle"), source, (_, _) =>
                [new(other, siblingFile, 4u), new(Destination, [42, 7, 9], 0u)]);

            BatchEditResult Edit() => BatchAssetEditor.WriteBundleBatchEditedCopy(
                source, [new BatchMeshEdit(Cab, Wave, Triangle(true, Destination))], output);

            if (!includeRefType)
            {
                Assert.Throws<InvalidDataException>(() => Edit());
                Assert.False(File.Exists(output));
                return;
            }

            Edit();
            using var reader = new FileReader(output);
            using var archive = new BundleFile(reader, UnityFsBundleRepacker.SizeLimit);
            var bytes = UnityFsBundleRepacker.GetBundlePayload(archive);
            var migrated = GetEntry(archive, bytes, Destination);
            Assert.Equal(new byte[] { 42, 7, 9 }, migrated[..3].ToArray());
            Assert.False(migrated[3..16].ContainsAnyExcept((byte)0));
            var cab = GetEntry(archive, bytes, Cab);
            int field = cab.IndexOf(Encoding.UTF8.GetBytes(targetUri)) - 16;
            Assert.True(field >= 0);
            Assert.Equal(16, BinaryPrimitives.ReadInt64LittleEndian(cab[field..]));
        }
        finally { dir.Delete(true); }
    }

    private static byte[] BuildV3RegistryOwnerFile(
        uint formatVersion,
        long streamOffset,
        uint streamSize,
        string streamPath,
        bool includeRefType,
        out int expectedOffsetField)
    {
        uint dataVersion = formatVersion == 26u ? 33u : 35u;
        byte[] ownerBlock = BuildSharedTthmBlock(dataVersion,
        [
            (0, 0, "V3RegistryOwner", "Base", -1, 0),
            (1, 0x10, "int", "m_Marker", 4, 0)
        ]);
        byte[] refBlock = BuildSharedTthmBlock(dataVersion,
        [
            (0, 0, "StreamHolder", "Base", -1, 0),
            (1, 0, "int", "m_Tag", 4, 0),
            (1, 0, "StreamingInfo", "m_StreamData", -1, 0),
            (2, 0, "UInt64", "offset", 8, 0),
            (2, 0, "UInt32", "size", 4, 0),
            (2, 0, "string", "path", -1, 0),
            (3, 1, "Array", "Array", -1, 0x4000),
            (4, 0, "int", "size", 4, 0),
            (4, 0, "char", "data", 1, 0)
        ]);

        byte[] entryPayload;
        using (var eMs = new MemoryStream())
        using (var eBw = new BinaryWriter(eMs, Encoding.UTF8, leaveOpen: true))
        {
            eBw.Write(99);
            eBw.Write(streamOffset);
            eBw.Write(streamSize);
            WriteAlignedString(eBw, eMs, streamPath);
            eBw.Flush();
            entryPayload = eMs.ToArray();
        }

        byte[] frameBody;
        int entryStartInObject;
        using (var fMs = new MemoryStream())
        using (var fBw = new BinaryWriter(fMs, Encoding.UTF8, leaveOpen: true))
        {
            fBw.Write(1);
            WriteAlignedString(fBw, fMs, "StreamHolder");
            WriteAlignedString(fBw, fMs, "Synthetic.Test");
            WriteAlignedString(fBw, fMs, "SyntheticAsm");
            fBw.Write(2);
            fBw.Write(-2L); fBw.Write(-1); fBw.Write(0u);
            fBw.Write(501L); fBw.Write(0); fBw.Write((uint)entryPayload.Length);
            fBw.Flush();
            entryStartInObject = 8 + checked((int)fMs.Position);
            fMs.Write(entryPayload);
            frameBody = fMs.ToArray();
        }

        expectedOffsetField = entryStartInObject + 4;
        byte[] objData;
        using (var oMs = new MemoryStream())
        using (var oBw = new BinaryWriter(oMs, Encoding.UTF8, leaveOpen: true))
        {
            oBw.Write(3);
            oBw.Write((uint)frameBody.Length);
            oBw.Write(frameBody);
            oBw.Write(4242);
            oBw.Flush();
            objData = oMs.ToArray();
        }

        const int headerSize = 48;
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
        bw.Write(new byte[headerSize]);
        bw.Write(Encoding.ASCII.GetBytes(formatVersion == 26u ? "6000.7.0a1\0" : "7000.0.0a22\0"));
        bw.Write((int)BuildTarget.StandaloneWindows64);
        bw.Write(true);
        bw.Write(1);
        bw.Write(OwnerClass);
        bw.Write(false);
        bw.Write((short)-1);
        bw.Write(OwnerHash);
        bw.Write(OwnerHash);
        bw.Write((uint)ownerBlock.Length);
        bw.Write(ownerBlock);
        bw.Write(0);

        bw.Write(1);
        while ((ms.Position & 3) != 0) bw.Write((byte)0);
        bw.Write(1L);
        bw.Write(0L);
        bw.Write((uint)objData.Length);
        bw.Write(0);

        bw.Write(0);
        bw.Write(0);
        bw.Write(includeRefType ? 1 : 0);
        if (includeRefType)
        {
            bw.Write(-1);
            bw.Write(false);
            bw.Write((short)-1);
            bw.Write(new byte[16]);
            bw.Write(new byte[16]);
            bw.Write((uint)refBlock.Length);
            bw.Write(refBlock);
            bw.Write(Encoding.ASCII.GetBytes("StreamHolder\0"));
            bw.Write(Encoding.ASCII.GetBytes("Synthetic.Test\0"));
            bw.Write(Encoding.ASCII.GetBytes("SyntheticAsm\0"));
        }

        bw.Write(0);
        bw.Write((byte)0);
        uint metadataSize = checked((uint)(ms.Position - headerSize));
        while ((ms.Position & 15) != 0) bw.Write((byte)0);
        long dataOffset = ms.Position;
        bw.Write(objData);
        bw.Flush();

        byte[] bytes = ms.ToArray();
        BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(8, 4), formatVersion);
        BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(20, 4), metadataSize);
        BinaryPrimitives.WriteInt64BigEndian(bytes.AsSpan(24, 8), bytes.Length);
        BinaryPrimitives.WriteInt64BigEndian(bytes.AsSpan(32, 8), dataOffset);
        return bytes;

        static void WriteAlignedString(BinaryWriter writer, MemoryStream stream, string value)
        {
            byte[] utf8 = Encoding.UTF8.GetBytes(value);
            writer.Write(utf8.Length);
            writer.Write(utf8);
            while ((stream.Position & 3) != 0) writer.Write((byte)0);
        }
    }

    private static byte[] BuildSharedTthmBlock(
        uint dataVersion,
        (int Level, byte Flags, string Type, string Name, int ByteSize, int Meta)[] nodes)
    {
        var strings = new List<string>();
        var offsets = new Dictionary<string, int>(StringComparer.Ordinal);
        int OffsetOf(string s)
        {
            if (!offsets.TryGetValue(s, out int offset))
            {
                offset = strings.Sum(x => x.Length + 1);
                offsets[s] = offset;
                strings.Add(s);
            }
            return offset;
        }

        using var nodeMs = new MemoryStream();
        using (var bw = new BinaryWriter(nodeMs, Encoding.UTF8, leaveOpen: true))
        {
            for (int i = 0; i < nodes.Length; i++)
            {
                var n = nodes[i];
                bw.Write((ushort)1);
                bw.Write((byte)n.Level);
                bw.Write(n.Flags);
                bw.Write((uint)OffsetOf(n.Type));
                bw.Write((uint)OffsetOf(n.Name));
                bw.Write(n.ByteSize);
                bw.Write(i);
                bw.Write(n.Meta);
                bw.Write(0UL);
            }
        }

        byte[] stringBuf = Encoding.ASCII.GetBytes(string.Concat(strings.Select(s => s + "\0")));
        using var ms = new MemoryStream();
        using (var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true))
        {
            bw.Write(0x7474686Du);
            bw.Write(dataVersion);
            bw.Write(nodes.Length);
            bw.Write(stringBuf.Length);
            bw.Write(nodeMs.ToArray());
            bw.Write(stringBuf);
            bw.Write(0);
        }
        return ms.ToArray();
    }
}

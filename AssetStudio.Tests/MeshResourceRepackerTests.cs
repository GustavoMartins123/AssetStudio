#nullable enable
using System;
using System.Buffers.Binary;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using AssetStudio.Editing;
using Xunit;

namespace AssetStudio.Tests;

[Collection("ResourceReaderXorHeuristic")]
public sealed partial class MeshResourceRepackerTests
{
    private const string Cab = "CAB-0f99854a950d1b101c1d0e1168faa2ba";
    private const string Resource = Cab + ".resS";
    private const string Uri = "archive:/" + Cab + "/" + Resource;
    private const long Wave = 2411503459358046244L;
    private const string Assets = "sharedassets0.assets";
    private static string Fixture(string name) => Path.Combine(SyntheticSerializedFile.LocateRepositoryRoot(),
        "AssetStudio.Tests", "Fixtures", "Unity", "6000.5", "mesh-streaming", name);

    private static MeshReplacementSpec Triangle(bool streamed, string? resource = null, TypeTreeStore? schemas = null) => new()
    {
        VertexCount = 3,
        Positions = [0, 0, 0, 1, 0, 0, 0, 1, 0],
        Normals = [0, 0, 1, 0, 0, 1, 0, 0, 1],
        Indices = [0, 1, 2],
        SubMeshes = [new(0, 3, 0, 3, new(.5f, .5f, 0), new(.5f, .5f, 0))],
        LocalAabbCenter = new(.5f, .5f, 0),
        LocalAabbExtent = new(.5f, .5f, 0),
        WriteToStreamedResS = streamed,
        ResSFileName = resource,
        ResourceOwnerSchemas = schemas
    };

    [Fact]
    public void OfficialUnityFixture_RecordsStreamedAndVariableWeightLayouts()
    {
        using var manager = new AssetsManager();
        manager.LoadFiles(Fixture("stream.bundle"));
        var file = Assert.Single(manager.assetsFileList);
        var wave = Assert.Single(file.Objects.OfType<Mesh>(), m => m.m_PathID == Wave);
        Assert.Equal(Uri, wave.m_StreamData!.path);
        Assert.Equal(0L, wave.m_StreamData.offset);
        Assert.Equal<uint>(26148u, wave.m_StreamData.size);
        Assert.Equal<uint>(1089u, wave.m_VertexData!.m_VertexCount);
        Assert.Equal(14, wave.m_VertexData.m_Channels.Length);
        Assert.Equal(3, wave.m_VertexData.m_Streams.Length);

        var weighted = Assert.Single(file.Objects.OfType<Mesh>(), m => m.m_Name == "weighted");
        weighted.EnsureProcessed();
        Assert.Equal(1089, weighted.m_VertexCount);
        Assert.Equal(6535, weighted.m_VariableBoneCountWeights!.Length);
        Assert.Equal(1090u, weighted.m_VariableBoneCountWeights[0]);
        Assert.Equal(1095u, weighted.m_VariableBoneCountWeights[1]);
        Assert.Equal(6535u, weighted.m_VariableBoneCountWeights[1089]);
        Assert.Equal(0x55550000u, weighted.m_VariableBoneCountWeights[1090]);
        Assert.Equal(0x44440001u, weighted.m_VariableBoneCountWeights[1091]);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void NativePlayer_RelocatesCubemapAndEliminatesSupersededMesh(bool streamed)
    {
        var dir = Directory.CreateTempSubdirectory("mesh-ress-");
        try
        {
            string target = Path.Combine(dir.FullName, Assets);
            var result = MeshEditor.WriteStandaloneEditedCopy(Fixture(Assets), 4, Triangle(streamed), target);
            Assert.Equal(streamed, result.IsStreamed);
            byte[] before = File.ReadAllBytes(Fixture(Assets + ".resS"));
            byte[] after = File.ReadAllBytes(target + ".resS");
            using var manager = new AssetsManager();
            manager.LoadFiles(target);
            var file = Assert.Single(manager.assetsFileList);
            var cubemap = Assert.Single(file.Objects.OfType<Cubemap>());
            Assert.False(cubemap.IsTruncated);
            Assert.Equal(0, cubemap.Image.m_StreamData!.offset);
            Assert.Equal(before.AsSpan(26160, 524280).ToArray(), cubemap.Image.image_data.GetData());
            var mesh = file.Objects.OfType<Mesh>().Single(m => m.m_PathID == 4);
            Assert.Equal(streamed ? 524288 : 0, mesh.m_StreamData!.offset);
            Assert.Equal(streamed ? 524288 + mesh.m_StreamData.size : 524280, after.LongLength);
            if (streamed) Assert.False(after.AsSpan(524280, 8).ContainsAnyExcept((byte)0));
            mesh.EnsureProcessed();
            Assert.Equal(Triangle(streamed).Positions, mesh.m_Vertices);
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public void NativeBundle_AllBindPoseFieldsMatchTheGlbAndUnitySerializationOrder()
    {
        string glb = Path.Combine(SyntheticSerializedFile.LocateRepositoryRoot(), "AssetStudio.Tests", "Fixtures",
            "Blender", "real-roundtrip", "blender_roundtrip_sparse.glb");
        byte[] source = File.ReadAllBytes(glb);
        int jsonSize = BinaryPrimitives.ReadInt32LittleEndian(source.AsSpan(12));
        using var doc = JsonDocument.Parse(source.AsMemory(20, jsonSize));
        var root = doc.RootElement;
        var accessor = root.GetProperty("accessors")[root.GetProperty("skins")[0].GetProperty("inverseBindMatrices").GetInt32()];
        Assert.Equal("MAT4", accessor.GetProperty("type").GetString());
        Assert.Equal(5126, accessor.GetProperty("componentType").GetInt32());
        Assert.Equal(5, accessor.GetProperty("count").GetInt32());
        var view = root.GetProperty("bufferViews")[accessor.GetProperty("bufferView").GetInt32()];
        Assert.Equal(320, view.GetProperty("byteLength").GetInt32());
        int start = 28 + jsonSize + view.GetProperty("byteOffset").GetInt32();

        var dir = Directory.CreateTempSubdirectory("mesh-poses-");
        try
        {
            string output = Path.Combine(dir.FullName, "poses.bundle");
            MeshEditor.WriteBundleEditedCopy(Fixture("stream.bundle"), Cab, Wave,
                GltfMeshImporter.LoadFromFile(glb, writeToStreamedResS: true), output);
            using var manager = new AssetsManager();
            manager.LoadFiles(output);
            var mesh = Assert.Single(Assert.Single(manager.assetsFileList).Objects.OfType<Mesh>(), m => m.m_PathID == Wave);
            Assert.Equal(5, mesh.m_BindPose!.Length);
            // Build expected disk bytes independently. glTF stores columns, Unity
            // serializes e00,e01,... in row order, and the X axis changes sign.
            byte[] serialized = new byte[4 + 5 * 64];
            BinaryPrimitives.WriteInt32LittleEndian(serialized, 5);
            for (int pose = 0; pose < 5; pose++)
            for (int row = 0; row < 4; row++)
            for (int column = 0; column < 4; column++)
            {
                int component = start + 64 * pose + 4 * (4 * column + row);
                float value = BinaryPrimitives.ReadSingleLittleEndian(source.AsSpan(component));
                if ((row == 0) != (column == 0)) value = -value;
                Assert.Equal(value, mesh.m_BindPose[pose][row, column]);
                BinaryPrimitives.WriteSingleLittleEndian(serialized.AsSpan(4 + 64 * pose + 4 * (4 * row + column)), value);
            }
            using var reader = new FileReader(output);
            using var bundle = new BundleFile(reader, UnityFsBundleRepacker.SizeLimit);
            var cab = GetEntry(bundle, UnityFsBundleRepacker.GetBundlePayload(bundle), Cab);
            Assert.True(cab.IndexOf(serialized) >= 0, "Unity's row-ordered bind pose bytes were not found.");
        }
        finally { dir.Delete(true); }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void InvalidArchiveMountOrNodeCannotBeResolvedByBasename(bool damageMount)
    {
        var dir = Directory.CreateTempSubdirectory("mesh-ress-");
        try
        {
            string input = Path.Combine(dir.FullName, "corrupt.bundle");
            string output = Path.Combine(dir.FullName, "edited.bundle");
            UnityFsBundleRepacker.RepackBundle(Fixture("stream.bundle"), input, (bundle, payload) =>
            {
                byte[] data = GetEntry(bundle, payload, Cab).ToArray();
                int offset = data.AsSpan().IndexOf(Encoding.UTF8.GetBytes(Uri));
                Assert.True(offset >= 0);
                // Lowercase a single byte of the mount or entry, retaining length and basename spelling.
                data[offset + (damageMount ? "archive:/".Length : Uri.Length - Resource.Length)] = (byte)'c';
                return [new(Cab, data)];
            });
            Assert.Throws<InvalidDataException>(() => MeshEditor.WriteBundleEditedCopy(input, Cab, Wave, Triangle(true), output));
            Assert.False(File.Exists(output));
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public void SharedSiblingCabs_RelocateOnlyOnceAndPreserveEveryAlias()
    {
        const string other = "CAB-0f99854a950d1b101c1d0e1168faa2bb";
        const string alias = "CAB-0f99854a950d1b101c1d0e1168faa2bc";
        var dir = Directory.CreateTempSubdirectory("mesh-ress-");
        try
        {
            string input = Path.Combine(dir.FullName, "shared.bundle");
            string output = Path.Combine(dir.FullName, "edited.bundle");
            byte[] original = [];
            UnityFsBundleRepacker.RepackBundle(Fixture("stream.bundle"), input, (bundle, payload) =>
            {
                byte[] sibling = GetEntry(bundle, payload, Cab).ToArray();
                int field = sibling.AsSpan().IndexOf(Encoding.UTF8.GetBytes(Uri)) - 16;
                Assert.Equal(0, BinaryPrimitives.ReadInt64LittleEndian(sibling.AsSpan(field)));
                int size = BinaryPrimitives.ReadInt32LittleEndian(sibling.AsSpan(field + 8));
                original = GetEntry(bundle, payload, Resource)[..size].ToArray();
                int padded = (size + 15) & ~15;
                byte[] sidecar = new byte[padded + size];
                original.CopyTo(sidecar, 0);
                original.CopyTo(sidecar, padded);
                BinaryPrimitives.WriteInt64LittleEndian(sibling.AsSpan(field), padded);
                return [new(other, sibling, 4u), new(alias, sibling, 4u), new(Resource, sidecar)];
            });
            BatchAssetEditor.WriteBundleBatchEditedCopy(input, [new BatchMeshEdit(Cab, Wave, Triangle(false))], output);
            using var reader = new FileReader(output);
            using var bundle = new BundleFile(reader, UnityFsBundleRepacker.SizeLimit);
            var payload = UnityFsBundleRepacker.GetBundlePayload(bundle);
            Assert.Equal(original, GetEntry(bundle, payload, Resource).ToArray());
            foreach (string name in new[] { other, alias })
            {
                var data = GetEntry(bundle, payload, name);
                int field = data.IndexOf(Encoding.UTF8.GetBytes(Uri)) - 16;
                Assert.Equal(0, BinaryPrimitives.ReadInt64LittleEndian(data[field..]));
                Assert.Equal(original.Length, BinaryPrimitives.ReadInt32LittleEndian(data[(field + 8)..]));
            }
        }
        finally { dir.Delete(true); }
    }

    private static ReadOnlySpan<byte> GetEntry(BundleFile bundle, ReadOnlySpan<byte> payload, string name)
    {
        var node = Assert.Single(bundle.DirectoryNodes, n => n.path == name);
        return payload.Slice(checked((int)node.offset), checked((int)node.size));
    }

    [Theory]
    [InlineData(UnityFsCompressionMode.None)]
    [InlineData(UnityFsCompressionMode.Lz4)]
    [InlineData(UnityFsCompressionMode.Lz4HC)]
    public void NativeBundle_SecondEditIsStableAndLastInlineConversionRemovesNode(UnityFsCompressionMode mode)
    {
        var dir = Directory.CreateTempSubdirectory("mesh-ress-");
        try
        {
            string first = Path.Combine(dir.FullName, "first.bundle");
            string second = Path.Combine(dir.FullName, "second.bundle");
            string inline = Path.Combine(dir.FullName, "inline.bundle");
            MeshEditor.WriteBundleEditedCopy(Fixture("stream.bundle"), Cab, Wave, Triangle(true), first, mode);
            MeshEditor.WriteBundleEditedCopy(first, Cab, Wave, Triangle(true), second, mode);
            Assert.Equal(File.ReadAllBytes(first), File.ReadAllBytes(second));
            using (var reader = new FileReader(second))
            using (var bundle = new BundleFile(reader))
            {
                var node = Assert.Single(bundle.DirectoryNodes, n => n.path == Cab + ".resS");
                Assert.Equal(72, node.size);
            }
            BatchAssetEditor.WriteBundleBatchEditedCopy(second, [new BatchMeshEdit(Cab, Wave, Triangle(false))], inline, mode);
            using var inlineReader = new FileReader(inline);
            using var inlineBundle = new BundleFile(inlineReader);
            Assert.DoesNotContain(inlineBundle.DirectoryNodes, n => n.path.EndsWith(".resS", StringComparison.OrdinalIgnoreCase));
        }
        finally { dir.Delete(true); }
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("truncated")]
    [InlineData("overlap")]
    [InlineData("overflow")]
    public void InvalidResource_PreventsWritingEitherFile(string corruption)
    {
        var dir = Directory.CreateTempSubdirectory("mesh-ress-");
        try
        {
            string source = Path.Combine(dir.FullName, Assets);
            string target = Path.Combine(dir.CreateSubdirectory("out").FullName, Assets);
            byte[] data = File.ReadAllBytes(Fixture(Assets));
            int field = data.AsSpan().LastIndexOf(Encoding.UTF8.GetBytes(Assets + ".resS")) - 16;
            Assert.Equal(26160, BinaryPrimitives.ReadInt64LittleEndian(data.AsSpan(field)));
            if (corruption is "overlap" or "overflow")
                BinaryPrimitives.WriteInt64LittleEndian(data.AsSpan(field), corruption == "overlap" ? 16 : long.MaxValue);
            File.WriteAllBytes(source, data);
            if (corruption != "missing")
            {
                byte[] resource = File.ReadAllBytes(Fixture(Assets + ".resS"));
                File.WriteAllBytes(source + ".resS", corruption == "truncated" ? resource[..^16] : resource);
            }
            Assert.Throws<InvalidDataException>(() => MeshEditor.WriteStandaloneEditedCopy(source, 4, Triangle(true), target));
            Assert.False(File.Exists(target));
            Assert.False(File.Exists(target + ".resS"));
        }
        finally { dir.Delete(true); }
    }

    [Theory]
    [InlineData(ClassIDType.AssetBundle, false)]
    [InlineData(ClassIDType.GameObject, false)]
    [InlineData(ClassIDType.MonoBehaviour, true)]
    public void StrippedNonStreamingBuiltInClassesAreSkippedWhileMonoBehaviourFailsClosed(ClassIDType classId, bool shouldThrow)
    {
        const string sibling = "CAB-0f99854a950d1b101c1d0e1168faa2bd";
        var dir = Directory.CreateTempSubdirectory("mesh-ress-cls-");
        try
        {
            string source = Path.Combine(dir.FullName, "source.bundle");
            string output = Path.Combine(dir.FullName, "output.bundle");
            byte[] siblingFile = BuildStrippedLiteralMentionFile(classId, Resource);
            UnityFsBundleRepacker.RepackBundle(Fixture("stream.bundle"), source, (_, _) =>
                [new(sibling, siblingFile, 4u)]);

            if (shouldThrow)
            {
                Assert.Throws<InvalidDataException>(() =>
                    MeshEditor.WriteBundleEditedCopy(source, Cab, Wave, Triangle(true), output));
                Assert.False(File.Exists(output));
                return;
            }

            MeshEditor.WriteBundleEditedCopy(source, Cab, Wave, Triangle(true), output);
            Assert.True(File.Exists(output));
            using var reader = new FileReader(output);
            using var bundle = new BundleFile(reader, UnityFsBundleRepacker.SizeLimit);
            Assert.Equal(siblingFile, GetEntry(bundle, UnityFsBundleRepacker.GetBundlePayload(bundle), sibling).ToArray());
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public void RemoveUnusedResource_DropsPreAndPostNodeGapsAndPreservesAlignment()
    {
        var dir = Directory.CreateTempSubdirectory("mesh-ress-gap-");
        try
        {
            byte[] unalignedCab = Enumerable.Range(0, 101).Select(i => (byte)(i + 1)).ToArray();
            byte[] alignedCab = Enumerable.Range(0, 112).Select(i => (byte)(i + 1)).ToArray();
            byte[] midResS = Enumerable.Range(0, 25).Select(i => (byte)(0x80 + i)).ToArray();
            byte[] tailBin = Enumerable.Range(0, 32).Select(i => (byte)(0xC0 + i)).ToArray();

            // 1. Tail removal: unaligned CAB (101B) + 11B alignment gap + trailing.resS (25B) -> removing trailing.resS must leave exact 101B payload.
            string tailInput = Path.Combine(dir.FullName, "tail-in.bundle");
            string tailOutput = Path.Combine(dir.FullName, "tail-out.bundle");
            UnityFsBundleRepacker.RepackBundle(Fixture("stream.bundle"), tailInput, (_, _) =>
            [
                new(Cab, unalignedCab),
                UnityFsEntryMutation.RemoveUnusedResource(Resource),
                new("trailing.resS", midResS, 0u)
            ]);
            var tailRepack = UnityFsBundleRepacker.RepackBundle(tailInput, tailOutput, (_, _) =>
                [UnityFsEntryMutation.RemoveUnusedResource("trailing.resS")]);
            Assert.Equal(unalignedCab.Length, tailRepack.UncompressedPayloadSize);
            using (var reader = new FileReader(tailOutput))
            using (var bundle = new BundleFile(reader, UnityFsBundleRepacker.SizeLimit))
            {
                var node = Assert.Single(bundle.DirectoryNodes);
                Assert.Equal(Cab, node.path);
                Assert.Equal(0, node.offset);
                Assert.Equal(unalignedCab.Length, node.size);
                Assert.Equal(unalignedCab, UnityFsBundleRepacker.GetBundlePayload(bundle).ToArray());
            }

            // 2. Middle removal: aligned CAB (112B) + middle.resS (25B) + 7B gap + tail.bin (32B at 144) -> removing middle.resS must place tail.bin at 112 with zero orphan gap bytes.
            string midInput = Path.Combine(dir.FullName, "mid-in.bundle");
            string midOutput = Path.Combine(dir.FullName, "mid-out.bundle");
            UnityFsBundleRepacker.RepackBundle(Fixture("stream.bundle"), midInput, (_, _) =>
            [
                new(Cab, alignedCab),
                UnityFsEntryMutation.RemoveUnusedResource(Resource),
                new("middle.resS", midResS, 0u),
                new("tail.bin", tailBin, 0u)
            ]);
            var midRepack = UnityFsBundleRepacker.RepackBundle(midInput, midOutput, (_, _) =>
                [UnityFsEntryMutation.RemoveUnusedResource("middle.resS")]);
            Assert.Equal(alignedCab.Length + tailBin.Length, midRepack.UncompressedPayloadSize);
            using (var reader = new FileReader(midOutput))
            using (var bundle = new BundleFile(reader, UnityFsBundleRepacker.SizeLimit))
            {
                Assert.Equal(2, bundle.DirectoryNodes.Count);
                var payload = UnityFsBundleRepacker.GetBundlePayload(bundle);
                var cabNode = Assert.Single(bundle.DirectoryNodes, n => n.path == Cab);
                var tailNode = Assert.Single(bundle.DirectoryNodes, n => n.path == "tail.bin");
                Assert.Equal(0, cabNode.offset);
                Assert.Equal(alignedCab.Length, tailNode.offset);
                Assert.Equal(0, tailNode.offset % 16);
                Assert.Equal(alignedCab, GetEntry(bundle, payload, Cab).ToArray());
                Assert.Equal(tailBin, GetEntry(bundle, payload, "tail.bin").ToArray());
            }
        }
        finally { dir.Delete(true); }
    }

    private static byte[] BuildStrippedLiteralMentionFile(ClassIDType classId, string resourceName)
    {
        byte[] payload;
        using (var body = new MemoryStream())
        using (var bw = new BinaryWriter(body, Encoding.UTF8, leaveOpen: true))
        {
            byte[] utf8 = Encoding.UTF8.GetBytes(resourceName);
            void WriteAlignedString()
            {
                bw.Write(utf8.Length);
                bw.Write(utf8);
                while ((body.Position & 3) != 0) bw.Write((byte)0);
            }

            switch (classId)
            {
                case ClassIDType.AssetBundle:
                    WriteAlignedString(); // m_Name
                    bw.Write(0); // m_PreloadTable
                    bw.Write(0); // m_Container
                    break;
                case ClassIDType.GameObject:
                    bw.Write(0); // m_Component
                    bw.Write(0); // m_Layer
                    WriteAlignedString(); // m_Name
                    bw.Write((ushort)0); // m_Tag
                    bw.Write(true); // m_IsActive
                    break;
                default:
                    WriteAlignedString();
                    break;
            }
            bw.Flush();
            payload = body.ToArray();
        }

        const int headerSize = 48;
        using var ms = new MemoryStream();
        using var writer = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
        writer.Write(new byte[headerSize]);
        writer.Write(Encoding.ASCII.GetBytes("2022.3.20f1\0"));
        writer.Write((int)BuildTarget.StandaloneWindows64);
        writer.Write(false); // no TypeTrees
        writer.Write(1); // type count
        writer.Write((int)classId);
        writer.Write(false); // stripped
        writer.Write((short)-1); // script type index
        if (classId == ClassIDType.MonoBehaviour)
            writer.Write(new byte[16]); // m_ScriptID (required for MonoBehaviour)
        writer.Write(new byte[16]); // m_OldTypeHash

        writer.Write(1); // object count
        while (ms.Position % 4 != 0) writer.Write((byte)0);
        writer.Write(1L); // m_PathID
        writer.Write(0L); // byteStart
        writer.Write((uint)payload.Length);
        writer.Write(0); // type index

        writer.Write(0); // script types
        writer.Write(0); // externals
        writer.Write(0); // ref types
        writer.Write((byte)0); // user information
        uint metadataSize = (uint)(ms.Position - headerSize);
        while (ms.Position % 16 != 0) writer.Write((byte)0);
        long dataOffset = ms.Position;
        writer.Write(payload);
        while ((ms.Position - dataOffset) % 8 != 0) writer.Write((byte)0);
        writer.Flush();

        var bytes = ms.ToArray();
        BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(8), 22);
        BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(20), metadataSize);
        BinaryPrimitives.WriteInt64BigEndian(bytes.AsSpan(24), bytes.Length);
        BinaryPrimitives.WriteInt64BigEndian(bytes.AsSpan(32), dataOffset);
        return bytes;
    }
}

#nullable enable
using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using AssetStudio.Editing;
using Xunit;

namespace AssetStudio.Tests;

public sealed partial class MeshResourceRepackerTests
{
    private static MeshReplacementSpec Quad(bool extras = false) => new()
    {
        VertexCount = 4,
        Positions = [0,0,0, 1,0,0, 0,1,0, 1,1,0],
        Normals = [0,0,1, 0,0,1, 0,0,1, .6f,0,.8f],
        Tangents = extras ? [1,0,0,1, 1,0,0,1, 1,0,0,1, .8f,0,-.6f,-1] : null,
        Colors = extras ? [1,0,0,1, 0,1,0,1, 0,0,1,1, 1,1,1,.7f] : null,
        UV0 = [0,0, 1,0, 0,1, .731f,1],
        Indices = [0,1,2, 2,1,3],
        SubMeshes = [new(0,3,0,3,new(.5f,.5f,0),new(.5f,.5f,0)),
                     new(3,3,1,3,new(.5f,.5f,0),new(.5f,.5f,0))],
        LocalAabbCenter = new(.5f,.5f,0),
        LocalAabbExtent = new(.5f,.5f,0)
    };

    [Theory]
    [InlineData(UnityFsCompressionMode.None)]
    [InlineData(UnityFsCompressionMode.Lz4)]
    [InlineData(UnityFsCompressionMode.Lz4HC)]
    public void VertexLayout_KeepsOriginalChannelBytesAndRealignsStreams(UnityFsCompressionMode mode)
    {
        var dir = Directory.CreateTempSubdirectory("layout-proof-");
        try
        {
            var spec = Quad();
            var output = Path.Combine(dir.FullName, "edited.bundle");
            MeshEditor.WriteBundleEditedCopy(Fixture("stream.bundle"), Cab, Wave, spec, output, mode);
            using var manager = new AssetsManager();
            manager.LoadFiles(output);
            var mesh = Assert.Single(Assert.Single(manager.assetsFileList).Objects.OfType<Mesh>(), m => m.m_PathID == Wave);
            var data = mesh.m_VertexData!;
            Assert.Equal(new uint[] { 12, 8, 4 }, data.m_Streams.Select(s => s.stride));
            Assert.Equal(new uint[] { 0, 48, 80 }, data.m_Streams.Select(s => s.offset));
            Assert.Equal(96u, mesh.m_StreamData!.size);
            // Compare the original serialized descriptor bytes independently of the parser.
            byte[] descriptor = new byte[56];
            descriptor[3] = 3;
            descriptor[4] = 1; descriptor[6] = 1; descriptor[7] = 0x34;
            descriptor[16] = 2; descriptor[18] = 1; descriptor[19] = 2;
            foreach (var path in new[] { Fixture("stream.bundle"), output })
            {
                using var reader = new FileReader(path);
                using var bundle = new BundleFile(reader, UnityFsBundleRepacker.SizeLimit);
                var payload = UnityFsBundleRepacker.GetBundlePayload(bundle);
                Assert.True(GetEntry(bundle, payload, Cab).IndexOf(descriptor) >= 0);
                if (path == output)
                {
                    var bytes = GetEntry(bundle, payload, Resource);
                    Assert.Equal(96, bytes.Length);
                    Assert.Equal((Half).6f, BitConverter.ToHalf(bytes[(48 + 3 * 8)..]));
                    Assert.Equal((Half)0, BitConverter.ToHalf(bytes[(48 + 3 * 8 + 6)..]));
                    Assert.Equal((Half).731f, BitConverter.ToHalf(bytes[(80 + 3 * 4)..]));
                }
            }
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public void VertexLayout_ReadBackRejectsAnyAttributeOrSubmeshCorruption()
    {
        var dir = Directory.CreateTempSubdirectory("vertex-verify-");
        try
        {
            var output = Path.Combine(dir.FullName, "edited.bundle");
            var spec = Quad(extras: true);
            MeshEditor.WriteBundleEditedCopy(Fixture("stream.bundle"), Cab, Wave, spec, output);
            using var manager = new AssetsManager();
            manager.LoadFiles(output);
            var mesh = Assert.Single(Assert.Single(manager.assetsFileList).Objects.OfType<Mesh>(), m => m.m_PathID == Wave);
            var layout = MeshVertexLayout.From(mesh);
            mesh.EnsureProcessed();
            var proof = new MeshEditor.VertexWriteProof(layout with { InlineDataSize = checked((int)layout.StreamSize) },
                layout.StreamPath, SHA256.HashData(mesh.m_VertexData!.m_DataSize));
            void Verify() => MeshEditor.VerifyReadBack(mesh, spec, proof);
            Verify();
            foreach (var channel in new[] { mesh.m_Vertices!, mesh.m_Normals!, mesh.m_Tangents!, mesh.m_Colors!, mesh.GetUV(0)! })
            {
                float last = channel[^1];
                channel[^1] = float.NaN;
                Assert.Throws<InvalidDataException>(Verify);
                channel[^1] = last;
            }
            var sub = mesh.m_SubMeshes[1];
            sub.firstByte++;
            Assert.Throws<InvalidDataException>(Verify);
            sub.firstByte--;
            sub.firstVertex--;
            Assert.Throws<InvalidDataException>(Verify);
            sub.firstVertex++;
            sub.baseVertex++;
            Assert.Throws<InvalidDataException>(Verify);
            sub.baseVertex--;
            Verify();
            mesh.m_VertexData.m_DataSize[^1] ^= 1;
            Assert.Throws<InvalidDataException>(Verify);
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public void VertexLayout_SelectsOneOfTwoCabsWithTheSamePathId()
    {
        var dir = Directory.CreateTempSubdirectory("cab-identity-");
        try
        {
            const string other = "CAB-0f99854a950d1b101c1d0e1168faa2bc";
            string input = Path.Combine(dir.FullName, "two.bundle");
            string output = Path.Combine(dir.FullName, "edited.bundle");
            UnityFsBundleRepacker.RepackBundle(Fixture("stream.bundle"), input, (bundle, payload) =>
                [new(other, GetEntry(bundle, payload, Cab).ToArray(), 4u)]);
            MeshEditor.WriteBundleEditedCopy(input, Cab, Wave, Quad(), output);
            using var manager = new AssetsManager();
            manager.LoadFiles(output);
            Mesh Find(string entry) => MeshEditor.ResolveVerificationFile(manager, output, entry)
                .Objects.OfType<Mesh>().Single(m => m.m_PathID == Wave);
            Assert.Equal(4u, Find(Cab).m_VertexData!.m_VertexCount);
            Assert.Equal(1089u, Find(other).m_VertexData!.m_VertexCount);
            Assert.Throws<InvalidDataException>(() => MeshEditor.ResolveVerificationFile(manager, output, "wrong/" + Cab));
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public void VertexLayout_RejectsStrideOverflowAndOverlappingChannels()
    {
        var channels = new MeshVertexChannelLayout[] { new(0,0,0,0,3), new(1,0,8,0,3) };
        var bad = new MeshVertexLayout(1, channels, [new(0,0,24,3,24)], 24, "", 0, 0);
        Assert.Throws<InvalidDataException>(() => MeshEditor.PlanVertices(bad, Quad(), [6000,5]));
        var oversized = bad with { Channels = [channels[0]], Streams = [new(0,0,256,1,256)], InlineDataSize = 256 };
        Assert.Throws<InvalidDataException>(() => MeshEditor.PlanVertices(oversized, Quad(), [6000,5]));
    }

    [Fact]
    public void VertexLayout_UNorm16UvOutsideUnitRangeFallsBackToFloatAndRoundtrips()
    {
        var dir = Directory.CreateTempSubdirectory("uv-fallback-");
        try
        {
            string sourceBundle = Path.Combine(dir.FullName, "unorm16-uv.bundle");
            string outputBundle = Path.Combine(dir.FullName, "edited.bundle");
            byte[] descriptor = new byte[56];
            descriptor[3] = 3;
            descriptor[4] = 1; descriptor[6] = 1; descriptor[7] = 0x34;
            descriptor[16] = 2; descriptor[18] = 1; descriptor[19] = 2;

            UnityFsBundleRepacker.RepackBundle(Fixture("stream.bundle"), sourceBundle, (bundle, payload) =>
            {
                byte[] cab = GetEntry(bundle, payload, Cab).ToArray();
                using var inspectManager = new AssetsManager();
                using var ms = new MemoryStream(cab, writable: false);
                using var fr = FileReader.OpenPlain(Cab, ms);
                var sf = new SerializedFile(fr, inspectManager, requireKnownFormat: true);
                var waveInfo = sf.ObjectInfoDic[Wave];
                int localOffset = cab.AsSpan(checked((int)waveInfo.byteStart), checked((int)waveInfo.byteSize)).IndexOf(descriptor);
                Assert.True(localOffset >= 0);
                // Replace UV0 Float16 (1) with UNorm16 (4); both are 2 bytes per component.
                cab[checked((int)waveInfo.byteStart) + localOffset + 18] = (byte)MeshHelper.VertexFormat.UNorm16;
                return [new(Cab, cab)];
            });

            using (var sourceManager = new AssetsManager())
            {
                sourceManager.LoadFiles(sourceBundle);
                var sourceMesh = Assert.Single(Assert.Single(sourceManager.assetsFileList).Objects.OfType<Mesh>(), m => m.m_PathID == Wave);
                var sourceLayout = MeshVertexLayout.From(sourceMesh);
                Assert.Equal((byte)MeshHelper.VertexFormat.UNorm16, sourceLayout.Channels[4].Format);

                // In-range UVs preserve UNorm16 cleanly.
                var inRangePlan = MeshEditor.PlanVertices(sourceLayout, Quad(), sourceMesh.version);
                Assert.Equal((byte)MeshHelper.VertexFormat.UNorm16, inRangePlan.Channels[4].Format);
            }

            var tiledSpec = new MeshReplacementSpec
            {
                VertexCount = 4,
                Positions = [0, 0, 0, 1, 0, 0, 0, 1, 0, 1, 1, 0],
                Normals = [0, 0, 1, 0, 0, 1, 0, 0, 1, .6f, 0, .8f],
                UV0 = [0, 0, 1, 0, 0, 1, 1.75f, -0.25f],
                Indices = [0, 1, 2, 2, 1, 3],
                SubMeshes = [new(0, 3, 0, 3, new(.5f, .5f, 0), new(.5f, .5f, 0)),
                             new(3, 3, 1, 3, new(.5f, .5f, 0), new(.5f, .5f, 0))],
                LocalAabbCenter = new(.5f, .5f, 0),
                LocalAabbExtent = new(.5f, .5f, 0)
            };

            MeshEditor.WriteBundleEditedCopy(sourceBundle, Cab, Wave, tiledSpec, outputBundle);
            using var editedManager = new AssetsManager();
            editedManager.LoadFiles(outputBundle);
            var editedMesh = Assert.Single(Assert.Single(editedManager.assetsFileList).Objects.OfType<Mesh>(), m => m.m_PathID == Wave);
            Assert.Equal((byte)MeshHelper.VertexFormat.Float, editedMesh.m_VertexData!.m_Channels[4].format);
            Assert.Equal((byte)MeshHelper.VertexFormat.Float16, editedMesh.m_VertexData.m_Channels[1].format);
            Assert.Equal(new uint[] { 12, 8, 8 }, editedMesh.m_VertexData.m_Streams.Select(s => s.stride));
            editedMesh.EnsureProcessed();
            Assert.Equal(tiledSpec.UV0, editedMesh.GetUV(0));
        }
        finally { dir.Delete(true); }
    }

    [Theory]
    [InlineData(MeshHelper.VertexFormat.SInt32)]
    [InlineData(MeshHelper.VertexFormat.SInt16)]
    [InlineData(MeshHelper.VertexFormat.SInt8)]
    public void VertexLayout_SignedJointFormatsFallBackToWritableUnsignedInt(MeshHelper.VertexFormat sourceJointFormat)
    {
        uint jointBytes = 4u * MeshHelper.GetFormatSize(sourceJointFormat);
        uint stride = 12u + 12u + 16u + jointBytes;
        var channels = Enumerable.Range(0, 14).Select(i => i switch
        {
            0 => new MeshVertexChannelLayout(0, 0, 0, (byte)MeshHelper.VertexFormat.Float, 3),
            1 => new MeshVertexChannelLayout(1, 0, 12, (byte)MeshHelper.VertexFormat.Float, 3),
            12 => new MeshVertexChannelLayout(12, 0, 24, (byte)MeshHelper.VertexFormat.Float, 4),
            13 => new MeshVertexChannelLayout(13, 0, 40, (byte)sourceJointFormat, 4),
            _ => new MeshVertexChannelLayout(i, 0, 0, 0, 0)
        }).ToArray();
        uint mask = (1u << 0) | (1u << 1) | (1u << 12) | (1u << 13);
        var source = new MeshVertexLayout(4, channels, [new(0, 0, stride, mask, stride * 4UL)], checked((int)(stride * 4u)), "", 0, 0);
        var identity = Matrix4x4.Scale(Vector3.One);
        var spec = new MeshReplacementSpec
        {
            VertexCount = 4,
            Positions = [0, 0, 0, 1, 0, 0, 0, 1, 0, 1, 1, 0],
            Normals = [0, 0, 1, 0, 0, 1, 0, 0, 1, 0, 0, 1],
            BindPoses = [identity, identity],
            BonePaths = ["Root", "Root/Tip"],
            InfluencesPerVertex = 4,
            BoneWeights = [1, 0, 0, 0, 0.5f, 0.5f, 0, 0, 0, 1, 0, 0, 0.25f, 0.75f, 0, 0],
            BoneIndices = [0, 0, 0, 0, 0, 1, 0, 0, 1, 1, 0, 0, 0, 1, 0, 0],
            Indices = [0, 1, 2, 2, 1, 3],
            SubMeshes = [new(0, 6, 0, 4, new(.5f, .5f, 0), new(.5f, .5f, 0))],
            LocalAabbCenter = new(.5f, .5f, 0),
            LocalAabbExtent = new(.5f, .5f, 0)
        };

        var plan = MeshEditor.PlanVertices(source, spec, [6000, 5]);
        Assert.Equal((byte)MeshHelper.VertexFormat.UInt32, plan.Channels[13].Format);
        Assert.Equal(40, plan.Channels[13].Offset);
        Assert.Equal(56u, plan.Streams[0].Stride);
    }

    [Fact]
    public void VertexLayout_PaddedOrEmptyLowerStreamFallsBackToCleanRelayout()
    {
        uint mask = (1u << 0) | (1u << 1) | (1u << 4);
        var paddedChannels = Enumerable.Range(0, 14).Select(i => i switch
        {
            0 => new MeshVertexChannelLayout(0, 0, 0, (byte)MeshHelper.VertexFormat.Float, 3),
            1 => new MeshVertexChannelLayout(1, 0, 16, (byte)MeshHelper.VertexFormat.Float, 3),
            4 => new MeshVertexChannelLayout(4, 0, 32, (byte)MeshHelper.VertexFormat.Float, 2),
            _ => new MeshVertexChannelLayout(i, 0, 0, 0, 0)
        }).ToArray();
        var paddedSource = new MeshVertexLayout(4, paddedChannels, [new(0, 0, 40, mask, 160UL)], 160, "", 0, 0);

        var paddedPlan = MeshEditor.PlanVertices(paddedSource, Quad(), [6000, 5]);
        var paddedStream = Assert.Single(paddedPlan.Streams);
        Assert.Equal(32u, paddedStream.Stride);
        Assert.Equal(0, paddedPlan.Channels[0].Offset);
        Assert.Equal(12, paddedPlan.Channels[1].Offset);
        Assert.Equal(24, paddedPlan.Channels[4].Offset);

        var emptyLowerChannels = Enumerable.Range(0, 14).Select(i => i switch
        {
            0 => new MeshVertexChannelLayout(0, 1, 0, (byte)MeshHelper.VertexFormat.Float, 3),
            1 => new MeshVertexChannelLayout(1, 1, 12, (byte)MeshHelper.VertexFormat.Float, 3),
            4 => new MeshVertexChannelLayout(4, 1, 24, (byte)MeshHelper.VertexFormat.Float, 2),
            _ => new MeshVertexChannelLayout(i, 0, 0, 0, 0)
        }).ToArray();
        var emptyLowerSource = new MeshVertexLayout(
            4,
            emptyLowerChannels,
            [new(0, 0, 0, 0, 0UL), new(1, 0, 32, mask, 128UL)],
            128,
            "",
            0,
            0);

        var compactedPlan = MeshEditor.PlanVertices(emptyLowerSource, Quad(), [6000, 5]);
        var compactedStream = Assert.Single(compactedPlan.Streams);
        Assert.Equal(0, compactedStream.Index);
        Assert.Equal(32u, compactedStream.Stride);
        Assert.Equal(0, compactedPlan.Channels[0].Stream);
        Assert.Equal(0, compactedPlan.Channels[0].Offset);
        Assert.Equal(0, compactedPlan.Channels[1].Stream);
        Assert.Equal(12, compactedPlan.Channels[1].Offset);
        Assert.Equal(0, compactedPlan.Channels[4].Stream);
        Assert.Equal(24, compactedPlan.Channels[4].Offset);
    }
}

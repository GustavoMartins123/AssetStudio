#nullable enable
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio.Avalonia;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.ViewModels;
using AssetStudio.CLI;
using AssetStudio.Editing;
using AssetStudio.Live2D;
using SkiaSharp;
using Xunit;

namespace AssetStudio.Tests;

using NumMat4 = System.Numerics.Matrix4x4;
using NumQuat = System.Numerics.Quaternion;
using NumVec3 = System.Numerics.Vector3;

public sealed class MajorExpansionsTests
{
    private const string Fixture60003Entry = "CAB-5976fa93cd5840156543c9067460ab4e";
    private const long Fixture60003GridMeshPathId = -8175826241949637452L;
    private const long Fixture60005RawGridMeshPathId = 363333855190804248L;
    private const long Fixture60005PlayerGridMeshPathId = 7L;

    private static string Fixture60003Bundle => Path.Combine(
        SyntheticSerializedFile.LocateRepositoryRoot(),
        "AssetStudio.Tests", "Fixtures", "Unity", "6000.3", "fixture", "StandaloneWindows64", "lz4", "fixture");

    private static string Fixture60005RawBundle => Path.Combine(
        SyntheticSerializedFile.LocateRepositoryRoot(),
        "AssetStudio.Tests", "Fixtures", "Unity", "6000.5", "fixture", "StandaloneWindows64", "raw-notypetree", "fixture");

    private static string Fixture60005PlayerAssets => Path.Combine(
        SyntheticSerializedFile.LocateRepositoryRoot(),
        "AssetStudio.Tests", "Fixtures", "Unity", "6000.5", "player-mono", "sharedassets0.assets");

    private static string FixtureTuanjieLz4Bundle => Path.Combine(
        SyntheticSerializedFile.LocateRepositoryRoot(),
        "AssetStudio.Tests", "Fixtures", "Tuanjie", "2022.3.62t19", "lz4", "fixture");

    private static string FixtureTuanjieRawBundle => Path.Combine(
        SyntheticSerializedFile.LocateRepositoryRoot(),
        "AssetStudio.Tests", "Fixtures", "Tuanjie", "2022.3.62t19", "raw-notypetree", "fixture");

    // =========================================================================
    // 1. Tuanjie ACL Animation & Virtual Geometry Decoders
    // =========================================================================

    [Fact]
    public void TuanjieAclClipDecoder_DecodesQvvfQuantizedAndConstantTracksAndRemapsToDenseClip()
    {
        // Build a synthetic ACL v2.1 QVVF compressed_tracks payload with 2 tracks, 3 frames, scale enabled:
        //  Track 0: rot = animated DropWVariable (12-bit), trans = animated Variable (12-bit), scale = constant (2, 3, 4)
        //  Track 1: rot = constant DropWFull96 (90deg around Y), trans = default (0,0,0), scale = default (1,1,1)
        const int numTracks = 2;
        const int numSamples = 3;
        const int bitWidth = 12;
        float maxQ = (1u << bitWidth) - 1u;

        var expectedRot0 = new[]
        {
            NumQuat.CreateFromAxisAngle(NumVec3.UnitY, 0.1f),
            NumQuat.CreateFromAxisAngle(NumVec3.UnitY, 0.5f),
            NumQuat.CreateFromAxisAngle(NumVec3.UnitY, 1.0f),
        };
        var expectedTrans0 = new[]
        {
            new NumVec3(1.0f, 2.0f, -1.0f),
            new NumVec3(2.5f, 3.0f, 0.0f),
            new NumVec3(4.0f, 5.0f, 2.0f),
        };
        var constScale0 = new NumVec3(2f, 3f, 4f);
        var constRot1 = NumQuat.CreateFromAxisAngle(NumVec3.UnitY, MathF.PI / 2f);
        if (constRot1.W < 0) constRot1 = -constRot1;

        var rotMin = new NumVec3(-1f, -1f, -1f);
        var rotExt = new NumVec3(2f, 2f, 2f);
        var transMin = new NumVec3(0f, 0f, -2f);
        var transExt = new NumVec3(5f, 6f, 5f);

        // Sub-track indices (3 per track: 0=R0, 1=T0, 2=S0, 3=R1, 4=T1, 5=S1)
        // Default bitset: bits 4 (T1) and 5 (S1) set => 0b00110000 = 0x30
        byte[] defaultBits = [0b0011_0000];
        // Constant bitset: bits 2 (S0) and 3 (R1) set => 0b00001100 = 0x0C
        byte[] constantBits = [0b0000_1100];

        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms);

        // 32-byte compressed_tracks header + 28-byte QVVF sub-header = 60 bytes placeholder
        bw.Write(new byte[60]);

        int defaultBitsetOffset = (int)ms.Position;
        bw.Write(defaultBits);
        AlignStream4(ms);

        int constantBitsetOffset = (int)ms.Position;
        bw.Write(constantBits);
        AlignStream4(ms);

        int constantDataOffset = (int)ms.Position;
        // Order matches track loop: S0 (vec3), then R1 (drop-W vec3)
        WriteVec3(bw, constScale0);
        WriteVec3(bw, new NumVec3(constRot1.X, constRot1.Y, constRot1.Z));

        int rangeDataOffset = (int)ms.Position;
        // Animated sub-tracks in order: R0 then T0
        WriteVec3(bw, rotMin);
        WriteVec3(bw, rotExt);
        WriteVec3(bw, transMin);
        WriteVec3(bw, transExt);

        int animatedDataOffset = (int)ms.Position;
        var bitWriter = new TestBitWriter();
        for (int f = 0; f < numSamples; f++)
        {
            var q = expectedRot0[f];
            if (q.W < 0f) q = -q;
            WriteQuantizedVec3(bitWriter, new NumVec3(q.X, q.Y, q.Z), rotMin, rotExt, bitWidth, maxQ);
            WriteQuantizedVec3(bitWriter, expectedTrans0[f], transMin, transExt, bitWidth, maxQ);
        }
        bw.Write(bitWriter.ToArray());
        AlignStream4(ms);

        byte[] payload = ms.ToArray();
        // Patch 32-byte header
        BinaryPrimitives.WriteUInt32LittleEndian(payload.AsSpan(0, 4), (uint)payload.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(payload.AsSpan(8, 4), TuanjieAclClipDecoder.AclCompressedTracksTag);
        BinaryPrimitives.WriteUInt16LittleEndian(payload.AsSpan(12, 2), 21); // v2.1
        payload[14] = 0; // UniformlySampled
        payload[15] = TuanjieAclClipDecoder.TrackTypeQvvf;
        BinaryPrimitives.WriteUInt32LittleEndian(payload.AsSpan(16, 4), numTracks);
        BinaryPrimitives.WriteUInt32LittleEndian(payload.AsSpan(20, 4), numSamples);
        BinaryPrimitives.WriteSingleLittleEndian(payload.AsSpan(24, 4), 60f);
        BinaryPrimitives.WriteUInt32LittleEndian(payload.AsSpan(28, 4), 1u); // hasScale = true

        // Patch 28-byte QVVF sub-header at offset 32
        BinaryPrimitives.WriteUInt32LittleEndian(payload.AsSpan(32, 4), 1u);
        payload[36] = TuanjieAclClipDecoder.RotationFormatQuatDropWVariable;
        payload[37] = TuanjieAclClipDecoder.VectorFormatVariable;
        payload[38] = TuanjieAclClipDecoder.VectorFormatFull96;
        payload[39] = bitWidth;
        BinaryPrimitives.WriteUInt32LittleEndian(payload.AsSpan(40, 4), (uint)defaultBitsetOffset);
        BinaryPrimitives.WriteUInt32LittleEndian(payload.AsSpan(44, 4), (uint)constantBitsetOffset);
        BinaryPrimitives.WriteUInt32LittleEndian(payload.AsSpan(48, 4), (uint)constantDataOffset);
        BinaryPrimitives.WriteUInt32LittleEndian(payload.AsSpan(52, 4), (uint)rangeDataOffset);
        BinaryPrimitives.WriteUInt32LittleEndian(payload.AsSpan(56, 4), (uint)animatedDataOffset);

        Assert.True(TuanjieAclClipDecoder.IsSupportedAclHeader(payload));

        // Remap only 4 curves via m_ACLDecoderMap: [T0.x(0), T0.y(1), S0.z(9), R1.y(14)]
        var aclData = new TuanjieAclClipData
        {
            FrameCount = numSamples,
            BoneCount = numTracks,
            SampleRate = 60f,
            CurveCount = 4,
            BeginTime = 0.25f,
            Tracks = payload,
            DecoderMap = [0u, 1u, 9u, 14u]
        };

        Assert.True(TuanjieAclClipDecoder.TryDecodeToDenseClip(aclData, out var denseClip, out var decoded, out var diag), diag);
        Assert.NotNull(decoded);
        Assert.NotNull(denseClip);
        Assert.Equal(numSamples, decoded!.FrameCount);
        Assert.Equal(numTracks, decoded.TrackCount);
        Assert.Equal(60f, decoded.SampleRate);
        Assert.True(decoded.HasScale);
        Assert.NotNull(decoded.TransformFrames);

        for (int f = 0; f < numSamples; f++)
        {
            var s0 = decoded.TransformFrames![f][0];
            Assert.InRange(MathF.Abs(s0.Translation.X - expectedTrans0[f].X), 0f, 0.005f);
            Assert.InRange(MathF.Abs(s0.Translation.Y - expectedTrans0[f].Y), 0f, 0.005f);
            Assert.InRange(MathF.Abs(s0.Translation.Z - expectedTrans0[f].Z), 0f, 0.005f);
            Assert.InRange(MathF.Abs(s0.Rotation.Y - expectedRot0[f].Y), 0f, 0.005f);
            Assert.InRange(MathF.Abs(s0.Rotation.W - expectedRot0[f].W), 0f, 0.005f);
            Assert.Equal(constScale0.X, s0.Scale.X, 4);
            Assert.Equal(constScale0.Y, s0.Scale.Y, 4);
            Assert.Equal(constScale0.Z, s0.Scale.Z, 4);

            var s1 = decoded.TransformFrames[f][1];
            Assert.InRange(MathF.Abs(s1.Rotation.Y - constRot1.Y), 0f, 0.001f);
            Assert.InRange(MathF.Abs(s1.Rotation.W - constRot1.W), 0f, 0.001f);
            Assert.Equal(0f, s1.Translation.X, 4);
            Assert.Equal(1f, s1.Scale.X, 4);
        }

        // Verify DenseClip remapping via m_ACLDecoderMap
        Assert.Equal(numSamples, denseClip!.m_FrameCount);
        Assert.Equal(4u, denseClip.m_CurveCount);
        Assert.Equal(0.25f, denseClip.m_BeginTime);
        Assert.Equal(numSamples * 4, denseClip.m_SampleArray.Length);
        // Frame 2: T0.x ~ 4.0, T0.y ~ 5.0, S0.z == 4.0, R1.y ~ sin(pi/4) = 0.7071
        Assert.InRange(MathF.Abs(denseClip.m_SampleArray[2 * 4 + 0] - 4.0f), 0f, 0.005f);
        Assert.InRange(MathF.Abs(denseClip.m_SampleArray[2 * 4 + 1] - 5.0f), 0f, 0.005f);
        Assert.Equal(4.0f, denseClip.m_SampleArray[2 * 4 + 2], 4);
        Assert.InRange(MathF.Abs(denseClip.m_SampleArray[2 * 4 + 3] - constRot1.Y), 0f, 0.002f);

        // Verify Clip.TryEnsureAclDecoded wires directly into Clip.m_DenseClip
        var clip = (Clip)RuntimeHelpers.GetUninitializedObject(typeof(Clip));
        clip.m_ACLClip = aclData;
        Assert.True(clip.TryEnsureAclDecoded());
        Assert.NotNull(clip.DecodedAclClip);
        Assert.NotNull(clip.m_DenseClip);
        Assert.Equal(numSamples, clip.m_DenseClip.m_FrameCount);
    }

    [Fact]
    public void TuanjieAclClipDecoder_DecodesScalarFloat3TracksAndRejectsInvalidTagCleanly()
    {
        // 2 float3f tracks, 2 samples: track 0 constant (10,20,30), track 1 quantized 16-bit
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms);
        bw.Write(new byte[56]); // 32B header + 24B scalar sub-header

        int constBitsetOff = (int)ms.Position;
        bw.Write((byte)0b0000_0001); // track 0 is constant
        AlignStream4(ms);

        int constDataOff = (int)ms.Position;
        WriteVec3(bw, new NumVec3(10f, 20f, 30f));

        int rangeDataOff = (int)ms.Position;
        WriteVec3(bw, new NumVec3(0f, -10f, 5f));  // min
        WriteVec3(bw, new NumVec3(10f, 20f, 15f)); // extent

        int animDataOff = (int)ms.Position;
        var bitWriter = new TestBitWriter();
        WriteQuantizedVec3(bitWriter, new NumVec3(2.5f, 0f, 12.5f), new NumVec3(0f, -10f, 5f), new NumVec3(10f, 20f, 15f), 16, 65535f);
        WriteQuantizedVec3(bitWriter, new NumVec3(7.5f, 10f, 20f), new NumVec3(0f, -10f, 5f), new NumVec3(10f, 20f, 15f), 16, 65535f);
        bw.Write(bitWriter.ToArray());
        AlignStream4(ms);

        byte[] payload = ms.ToArray();
        BinaryPrimitives.WriteUInt32LittleEndian(payload.AsSpan(0, 4), (uint)payload.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(payload.AsSpan(8, 4), TuanjieAclClipDecoder.TuanjieAclTracksTagV2);
        BinaryPrimitives.WriteUInt16LittleEndian(payload.AsSpan(12, 2), 20);
        payload[14] = 0;
        payload[15] = TuanjieAclClipDecoder.TrackTypeFloat3f;
        BinaryPrimitives.WriteUInt32LittleEndian(payload.AsSpan(16, 4), 2u);
        BinaryPrimitives.WriteUInt32LittleEndian(payload.AsSpan(20, 4), 2u);
        BinaryPrimitives.WriteSingleLittleEndian(payload.AsSpan(24, 4), 30f);

        BinaryPrimitives.WriteUInt32LittleEndian(payload.AsSpan(32, 4), 1u);
        payload[36] = 1; // VariableQuantized
        payload[37] = 16;
        BinaryPrimitives.WriteUInt32LittleEndian(payload.AsSpan(40, 4), (uint)constBitsetOff);
        BinaryPrimitives.WriteUInt32LittleEndian(payload.AsSpan(44, 4), (uint)constDataOff);
        BinaryPrimitives.WriteUInt32LittleEndian(payload.AsSpan(48, 4), (uint)rangeDataOff);
        BinaryPrimitives.WriteUInt32LittleEndian(payload.AsSpan(52, 4), (uint)animDataOff);

        var acl = new TuanjieAclClipData { Tracks = payload };
        Assert.True(TuanjieAclClipDecoder.TryDecode(acl, out var decoded, out var diag), diag);
        Assert.Equal(6, decoded!.CurveCount);
        Assert.Equal(10f, decoded.SampledFloatValues[0], 4);
        Assert.InRange(MathF.Abs(decoded.SampledFloatValues[3] - 2.5f), 0f, 0.002f);
        Assert.InRange(MathF.Abs(decoded.SampledFloatValues[9] - 7.5f), 0f, 0.002f);

        // Bad tag -> structured diagnostic, no throw
        byte[] bad = new byte[48];
        BinaryPrimitives.WriteUInt32LittleEndian(bad.AsSpan(0, 4), 48u);
        BinaryPrimitives.WriteUInt32LittleEndian(bad.AsSpan(8, 4), 0xDEADBEEFu);
        Assert.False(TuanjieAclClipDecoder.IsSupportedAclHeader(bad));
        Assert.False(TuanjieAclClipDecoder.TryDecode(new TuanjieAclClipData { Tracks = bad }, out _, out var errDiag));
        Assert.Contains("0xDEADBEEF", errDiag, StringComparison.OrdinalIgnoreCase);

        // Capability matrix reports both Tuanjie features supported
        Assert.True(TuanjieDetector.CurrentCapabilities.AclClipDecodingSupported);
        Assert.True(TuanjieDetector.CurrentCapabilities.VirtualGeometryDecodingSupported);
    }

    [Fact]
    public void TuanjieVirtualGeometryDecoder_DecodesClusterPagesAndPopulatesMeshFallbackAutomatically()
    {
        // Build 416B hierarchy node + 24B page streaming info
        byte[] nodeBytes = new byte[TuanjieVirtualGeometryDecoder.HierarchyNodeByteSize];
        BinaryPrimitives.WriteSingleLittleEndian(nodeBytes.AsSpan(0, 4), 1.5f);
        BinaryPrimitives.WriteSingleLittleEndian(nodeBytes.AsSpan(12, 4), 2.5f);
        BinaryPrimitives.WriteSingleLittleEndian(nodeBytes.AsSpan(36, 4), 4.0f);
        BinaryPrimitives.WriteUInt32LittleEndian(nodeBytes.AsSpan(48, 4), 0u);
        BinaryPrimitives.WriteUInt32LittleEndian(nodeBytes.AsSpan(52, 4), 2u);
        var node = TuanjieVirtualGeometryDecoder.ParseHierarchyNode(nodeBytes);
        Assert.Equal(1.5f, node.BoxBoundsCenter.X, 4);
        Assert.Equal(2.5f, node.BoxBoundsExtent.X, 4);
        Assert.Equal(4.0f, node.LodBoundsRadius, 4);
        Assert.Equal(2u, node.ChildCount);

        // Root page: LOD 1 coarse triangle (Float32 positions + Float32 normals + Float32 UVs + UInt8 indices)
        byte[] rootPage = BuildSyntheticVgClusterPage(
            new SyntheticVgCluster(
                LodLevel: 1,
                MaterialIndex: 0,
                PosEncoding: TuanjieVirtualGeometryDecoder.PositionEncodingFloat32,
                NormEncoding: TuanjieVirtualGeometryDecoder.NormalEncodingFloat32,
                UvEncoding: TuanjieVirtualGeometryDecoder.UvEncodingFloat32,
                IdxEncoding: TuanjieVirtualGeometryDecoder.IndexEncodingUInt8,
                Positions: [0f, 0f, 0f, 2f, 0f, 0f, 0f, 2f, 0f],
                Normals: [0f, 0f, 1f, 0f, 0f, 1f, 0f, 0f, 1f],
                Uvs: [0f, 0f, 1f, 0f, 0f, 1f],
                Indices: [0, 1, 2]));

        // Streamable page: LOD 0 detailed 2-material clusters (Quantized16 positions, Octahedral SNorm16 normals, Float16 UVs, UInt16 indices)
        byte[] streamPage = BuildSyntheticVgClusterPage(
            new SyntheticVgCluster(
                LodLevel: 0,
                MaterialIndex: 0,
                PosEncoding: TuanjieVirtualGeometryDecoder.PositionEncodingQuantized16,
                NormEncoding: TuanjieVirtualGeometryDecoder.NormalEncodingOctahedralSNorm16,
                UvEncoding: TuanjieVirtualGeometryDecoder.UvEncodingFloat16,
                IdxEncoding: TuanjieVirtualGeometryDecoder.IndexEncodingUInt16,
                Positions: [0f, 0f, 0f, 1f, 0f, 0f, 1f, 1f, 0f, 0f, 1f, 0f],
                Normals: [0f, 0f, 1f, 0f, 0f, 1f, 0f, 0f, 1f, 0f, 0f, 1f],
                Uvs: [0f, 0f, 1f, 0f, 1f, 1f, 0f, 1f],
                Indices: [0, 1, 2, 0, 2, 3]),
            new SyntheticVgCluster(
                LodLevel: 0,
                MaterialIndex: 1,
                PosEncoding: TuanjieVirtualGeometryDecoder.PositionEncodingQuantized16,
                NormEncoding: TuanjieVirtualGeometryDecoder.NormalEncodingOctahedralSNorm16,
                UvEncoding: TuanjieVirtualGeometryDecoder.UvEncodingFloat16,
                IdxEncoding: TuanjieVirtualGeometryDecoder.IndexEncodingUInt8,
                Positions: [0f, 0f, 2f, 1f, 0f, 2f, 0f, 1f, 2f],
                Normals: [0f, 1f, 0f, 0f, 1f, 0f, 0f, 1f, 0f],
                Uvs: [0f, 0f, 0.5f, 0f, 0f, 0.5f],
                Indices: [0, 1, 2]));

        byte[] pageInfoBytes = new byte[TuanjieVirtualGeometryDecoder.PageStreamingInfoByteSize];
        BinaryPrimitives.WriteUInt32LittleEndian(pageInfoBytes.AsSpan(0, 4), 0u);
        BinaryPrimitives.WriteUInt32LittleEndian(pageInfoBytes.AsSpan(4, 4), (uint)streamPage.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(pageInfoBytes.AsSpan(8, 4), (uint)streamPage.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(pageInfoBytes.AsSpan(20, 4), 2u);
        var pageInfo = TuanjieVirtualGeometryDecoder.ParsePageStreamingInfo(pageInfoBytes);

        var vgData = new TuanjieVirtualGeometryData
        {
            RootClusterPage = rootPage,
            HierarchyNodes = [node],
            PageStreamingInfos = [pageInfo],
            StreamableClusterPageData = streamPage
        };

        // Finest LOD (LOD 0) selected by default: 4 + 3 = 7 vertices, 9 indices, 2 submeshes
        Assert.True(TuanjieVirtualGeometryDecoder.TryDecode(vgData, null, out var decodedLod0, out var err), err);
        Assert.Equal(0, decodedLod0!.SelectedLodLevel);
        Assert.Equal(2, decodedLod0.LodLevelCount);
        Assert.Equal(7, decodedLod0.VertexCount);
        Assert.Equal(9, decodedLod0.Indices.Length);
        Assert.Equal(2, decodedLod0.SubMeshes.Length);
        Assert.InRange(MathF.Abs(decodedLod0.Vertices[6] - 1f), 0f, 0.001f); // v2.x
        Assert.InRange(MathF.Abs(decodedLod0.Normals[2] - 1f), 0f, 0.002f);  // (0,0,1)
        Assert.InRange(MathF.Abs(decodedLod0.UV0[4] - 1f), 0f, 0.005f);      // v2.u

        // Explicit coarse LOD 1 selection: 3 vertices, 3 indices, 1 submesh
        Assert.True(TuanjieVirtualGeometryDecoder.TryDecode(vgData, null, out var decodedLod1, out err, preferredLodLevel: 1), err);
        Assert.Equal(1, decodedLod1!.SelectedLodLevel);
        Assert.Equal(3, decodedLod1.VertexCount);
        Assert.Single(decodedLod1.SubMeshes);

        // Automatic Mesh.EnsureProcessed() fallback when classic m_VertexData is empty
        var mesh = (Mesh)RuntimeHelpers.GetUninitializedObject(typeof(Mesh));
        mesh.m_Name = "TuanjieVgSample";
        mesh.version = [2022, 3, 62, 19];
        mesh.m_SubMeshes = Array.Empty<SubMesh>();
        mesh.m_Indices = new List<uint>();
        mesh.m_VertexData = new VertexData { m_VertexCount = 0, m_Channels = Array.Empty<ChannelInfo>(), m_DataSize = Array.Empty<byte>() };
        mesh.m_CompressedMesh = null;
        mesh.TuanjieVirtualGeometry = vgData;

        Assert.True(mesh.HasDeclaredVertexData);
        mesh.EnsureProcessed();
        Assert.NotNull(mesh.DecodedVirtualGeometry);
        Assert.Equal(7, mesh.m_VertexCount);
        Assert.NotNull(mesh.m_Vertices);
        Assert.NotNull(mesh.m_Normals);
        Assert.Equal(21, mesh.m_Vertices!.Length);
        Assert.Equal(21, mesh.m_Normals!.Length);
        Assert.Equal(14, mesh.m_UV0.Length);
        Assert.Equal(9, mesh.m_Indices.Count);
        Assert.Equal(2, mesh.m_SubMeshes.Length);

        // Invalid page magic fails cleanly with diagnostic
        var badVg = new TuanjieVirtualGeometryData { RootClusterPage = new byte[32] };
        Assert.False(TuanjieVirtualGeometryDecoder.TryDecode(badVg, null, out _, out var badDiag));
        Assert.Contains("magic", badDiag, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void TuanjieRealFixtures_LoadCleanlyAfterAclAndVirtualGeometryIntegration()
    {
        foreach (var path in new[] { FixtureTuanjieLz4Bundle, FixtureTuanjieRawBundle })
        {
            Assert.True(File.Exists(path), $"Missing fixture: {path}");
            using var am = new AssetsManager();
            am.LoadFiles(path);
            var sf = Assert.Single(am.assetsFileList);
            Assert.True(sf.IsTuanjie);
            Assert.NotEmpty(sf.Objects);
            foreach (var mesh in sf.Objects.OfType<Mesh>())
            {
                mesh.EnsureProcessed();
                Assert.True(mesh.m_VertexCount > 0);
            }
        }
    }

    // =========================================================================
    // 2. Verified .glb / .gltf -> Mesh Reimport & Editing (Modding Phase 2)
    // =========================================================================

    [Fact]
    public void GltfMeshImporter_ReimportsGlbAndGltfWithExactInverseUnityCoordinatesAndSubMeshes()
    {
        var temp = Directory.CreateTempSubdirectory("as-gltf-import-");
        try
        {
            // Build a 2-primitive GLB in right-handed glTF coordinates
            byte[] glbBytes = BuildTwoPrimitiveTestGlb();
            string glbPath = Path.Combine(temp.FullName, "edited_prop.glb");
            File.WriteAllBytes(glbPath, glbBytes);

            var spec = GltfMeshImporter.LoadFromFile(glbPath);
            Assert.Equal(7, spec.VertexCount);
            Assert.Equal(9, spec.Indices.Length);
            Assert.Equal(2, spec.SubMeshes.Length);

            // Inverse X: glTF vertex 1 was (2, 0, 0) -> Unity (-2, 0, 0)
            Assert.Equal(-2f, spec.Positions[3], 4);
            Assert.Equal(0f, spec.Positions[4], 4);
            Assert.Equal(0f, spec.Positions[5], 4);

            // Inverse UV V: glTF UV 0 was (0.25, 0.20) -> Unity (0.25, 0.80)
            Assert.NotNull(spec.UV0);
            Assert.Equal(0.25f, spec.UV0![0], 4);
            Assert.Equal(0.80f, spec.UV0[1], 4);

            // Reversed triangle winding: glTF (0, 1, 2) -> Unity (0, 2, 1)
            Assert.Equal(0u, spec.Indices[0]);
            Assert.Equal(2u, spec.Indices[1]);
            Assert.Equal(1u, spec.Indices[2]);

            // Auto-computed smooth normals present and unit length
            Assert.NotNull(spec.Normals);
            Assert.Equal(spec.VertexCount * 3, spec.Normals!.Length);
            for (int v = 0; v < spec.VertexCount; v++)
            {
                float nx = spec.Normals[v * 3 + 0];
                float ny = spec.Normals[v * 3 + 1];
                float nz = spec.Normals[v * 3 + 2];
                float len = MathF.Sqrt(nx * nx + ny * ny + nz * nz);
                Assert.InRange(len, 0.99f, 1.01f);
            }

            // Also verify round-trip from real Unity fixture -> ModelExporter.ExportGltf -> GltfMeshImporter
            using var am = new AssetsManager();
            am.LoadFiles(Fixture60003Bundle);
            var sf = Assert.Single(am.assetsFileList);
            var origMesh = sf.Objects.OfType<Mesh>().Single(m => m.m_PathID == Fixture60003GridMeshPathId);
            origMesh.EnsureProcessed();
            var hostGo = sf.Objects.OfType<GameObject>()
                .First(go => go.m_MeshFilter != null && go.m_MeshFilter.m_Mesh.TryGet(out var mm) && mm == origMesh);

            string exportedGlb = Path.Combine(temp.FullName, "exported_fixture_grid.glb");
            var converter = new ModelConverter(hostGo, ImageFormat.Png);
            ModelExporter.ExportGltf(exportedGlb, converter, binary: true);
            Assert.True(File.Exists(exportedGlb));

            var reimported = GltfMeshImporter.LoadFromFile(exportedGlb);
            Assert.True(reimported.VertexCount >= origMesh.m_VertexCount,
                $"Expected reimported vertex count ({reimported.VertexCount}) >= original ({origMesh.m_VertexCount}).");
            Assert.Equal(origMesh.m_Indices.Count, reimported.Indices.Length);
            Assert.Equal(origMesh.m_SubMeshes.Length, reimported.SubMeshes.Length);
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }

    [Fact]
    public void MeshEditor_ReplacesMeshAcrossUnityFsInlineStreamedStrippedAndStandaloneFiles()
    {
        var temp = Directory.CreateTempSubdirectory("as-mesh-edit-");
        try
        {
            byte[] glbBytes = BuildTwoPrimitiveTestGlb();
            string glbPath = Path.Combine(temp.FullName, "mod_mesh.glb");
            File.WriteAllBytes(glbPath, glbBytes);

            // 1) Unity 6000.3 UnityFS bundle — inline VertexData + Lz4HC compression
            var inlineSpec = GltfMeshImporter.LoadFromFile(glbPath, writeToStreamedResS: false);
            string outBundleInline = Path.Combine(temp.FullName, "edited_60003_inline.bundle");
            var resInline = MeshEditor.WriteBundleEditedCopy(
                Fixture60003Bundle, Fixture60003Entry, Fixture60003GridMeshPathId,
                inlineSpec, outBundleInline, UnityFsCompressionMode.Lz4HC);
            Assert.False(resInline.IsStreamed);
            Assert.Equal(7, resInline.VertexCount);
            Assert.Equal(3, resInline.TriangleCount);
            Assert.Equal(2, resInline.SubMeshCount);

            using (var am = new AssetsManager())
            {
                am.LoadFiles(outBundleInline);
                var sf = Assert.Single(am.assetsFileList);
                Assert.Equal(43, sf.Objects.Count);
                var editedMesh = sf.Objects.OfType<Mesh>().Single(m => m.m_PathID == Fixture60003GridMeshPathId);
                editedMesh.EnsureProcessed();
                Assert.Equal(7, editedMesh.m_VertexCount);
                Assert.Equal(9, editedMesh.m_Indices.Count);
                Assert.Equal(2, editedMesh.m_SubMeshes.Length);
                Assert.Equal(-2f, editedMesh.m_Vertices![3], 4);
                Assert.Equal(0.80f, editedMesh.m_UV0[1], 4);
                // Neighbor skinned mesh remains intact
                var neighbor = sf.Objects.OfType<Mesh>().Single(m => m.m_PathID != Fixture60003GridMeshPathId);
                neighbor.EnsureProcessed();
                Assert.True(neighbor.m_VertexCount > 0);
            }

            // 2) Unity 6000.3 UnityFS bundle — streamed .resS + Lz4HC compression
            var streamedSpec = GltfMeshImporter.LoadFromFile(glbPath, writeToStreamedResS: true);
            string outBundleStreamed = Path.Combine(temp.FullName, "edited_60003_streamed.bundle");
            var resStreamed = MeshEditor.WriteBundleEditedCopy(
                Fixture60003Bundle, Fixture60003Entry, Fixture60003GridMeshPathId,
                streamedSpec, outBundleStreamed, UnityFsCompressionMode.Lz4HC);
            Assert.True(resStreamed.IsStreamed);

            using (var am = new AssetsManager())
            {
                am.LoadFiles(outBundleStreamed);
                var sf = Assert.Single(am.assetsFileList);
                var editedMesh = sf.Objects.OfType<Mesh>().Single(m => m.m_PathID == Fixture60003GridMeshPathId);
                editedMesh.EnsureProcessed();
                Assert.Equal(7, editedMesh.m_VertexCount);
                Assert.Equal(-2f, editedMesh.m_Vertices![3], 4);
                Assert.True(editedMesh.m_StreamData != null && editedMesh.m_StreamData.size > 0);
            }

            // 3) Unity 6000.5 raw-notypetree stripped bundle (no TypeTree!)
            string outBundleStripped = Path.Combine(temp.FullName, "edited_60005_stripped.bundle");
            var resStripped = MeshEditor.WriteBundleEditedCopy(
                Fixture60005RawBundle, Fixture60003Entry, Fixture60005RawGridMeshPathId,
                inlineSpec, outBundleStripped, UnityFsCompressionMode.Lz4);
            Assert.Equal(7, resStripped.VertexCount);
            using (var am = new AssetsManager())
            {
                am.LoadFiles(outBundleStripped);
                var sf = Assert.Single(am.assetsFileList);
                var editedMesh = sf.Objects.OfType<Mesh>().Single(m => m.m_PathID == Fixture60005RawGridMeshPathId);
                editedMesh.EnsureProcessed();
                Assert.Equal(7, editedMesh.m_VertexCount);
                Assert.Equal(2, editedMesh.m_SubMeshes.Length);
                Assert.Equal(-2f, editedMesh.m_Vertices![3], 4);
            }

            // 4) Unity 6000.5 standalone player-mono sharedassets0.assets (format 23, with .resS sidecar)
            string outStandaloneDir = Path.Combine(temp.FullName, "standalone_out");
            Directory.CreateDirectory(outStandaloneDir);
            string outStandalone = Path.Combine(outStandaloneDir, "sharedassets0.assets");
            var resStandalone = MeshEditor.WriteStandaloneEditedCopy(
                Fixture60005PlayerAssets, Fixture60005PlayerGridMeshPathId,
                streamedSpec, outStandalone);
            Assert.True(resStandalone.IsStreamed);
            Assert.NotNull(resStandalone.SidecarResSPath);
            Assert.True(File.Exists(resStandalone.SidecarResSPath));

            using (var am = new AssetsManager())
            {
                am.LoadFiles(outStandalone);
                var sf = Assert.Single(am.assetsFileList);
                var editedMesh = sf.Objects.OfType<Mesh>().Single(m => m.m_PathID == Fixture60005PlayerGridMeshPathId);
                editedMesh.EnsureProcessed();
                Assert.Equal(7, editedMesh.m_VertexCount);
                Assert.Equal(-2f, editedMesh.m_Vertices![3], 4);
            }
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }

    [Fact]
    public void CliEditMesh_AndGuiBridge_UpdateMeshAndAddressablesCatalogEndToEnd()
    {
        var temp = Directory.CreateTempSubdirectory("as-cli-mesh-");
        try
        {
            string glbPath = Path.Combine(temp.FullName, "mod.glb");
            File.WriteAllBytes(glbPath, BuildTwoPrimitiveTestGlb());

            string sourceBundleCopy = Path.Combine(temp.FullName, "prop_pack.bundle");
            File.Copy(Fixture60003Bundle, sourceBundleCopy);

            // Valid Addressables v1 catalog.json referencing prop_pack.bundle
            string catalogPath = Path.Combine(temp.FullName, "catalog.json");
            File.WriteAllText(catalogPath, BuildValidCatalogJson("prop_pack.bundle", "prop_pack.bundle", 12345u, 100L), Encoding.UTF8);

            // 1) CLI edit-mesh
            string cliOutDir = Path.Combine(temp.FullName, "cli_out");
            using var stdout = new StringWriter();
            using var stderr = new StringWriter();
            int exit = CliRunner.Run(
                [
                    "edit-mesh",
                    sourceBundleCopy,
                    Fixture60003GridMeshPathId.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    glbPath,
                    cliOutDir,
                    "--entry", Fixture60003Entry,
                    "--compression", "lz4hc",
                    "--catalog", catalogPath
                ],
                stdout,
                stderr);
            Assert.Equal(0, exit);
            Assert.Contains("Edited Mesh", stdout.ToString(), StringComparison.Ordinal);
            Assert.Contains("Updated Addressables catalog", stdout.ToString(), StringComparison.Ordinal);
            Assert.True(File.Exists(Path.Combine(cliOutDir, "prop_pack.bundle")));
            Assert.True(File.Exists(Path.Combine(cliOutDir, "prop_pack.bundle.bak")));
            Assert.True(File.Exists(Path.Combine(cliOutDir, "catalog.json")));

            // 2) GUI Feature Bridge service
            string guiOutRoot = Path.Combine(temp.FullName, "gui_out");
            var guiResult = GuiFeatureBridgeService.CreateVerifiedMeshEditedCopy(
                sourceBundleCopy,
                Fixture60003Entry,
                Fixture60003GridMeshPathId,
                glbPath,
                guiOutRoot,
                compression: UnityFsCompressionMode.Lz4HC,
                catalogPath: catalogPath);

            Assert.True(File.Exists(guiResult.EditedFilePath));
            Assert.True(File.Exists(guiResult.BackupFilePath));
            Assert.Equal(7, guiResult.VertexCount);
            Assert.Equal(3, guiResult.TriangleCount);
            Assert.Equal(2, guiResult.SubMeshCount);
            Assert.NotNull(guiResult.CatalogUpdate);
            Assert.True(guiResult.CatalogUpdate!.UpdatedEntryCount >= 1);
            Assert.Equal(new FileInfo(guiResult.EditedFilePath).Length, guiResult.CatalogUpdate.NewBundleSize);
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }

    // =========================================================================
    // 3. Full-Scene 3D Preview (Free Camera + Frustum Culling + Layer/Collider Filters)
    // =========================================================================

    [Fact]
    public void FreeFlyCamera_AndViewFrustum_MoveClampAndCullAabbsAccurately()
    {
        var cam = new FreeFlyCameraState
        {
            Position = new NumVec3(0f, 0f, 0f),
            YawRadians = 0f, // looking along +Z
            PitchRadians = 0f,
            FovDegrees = 60f,
            NearPlane = 0.5f,
            FarPlane = 100f,
            MoveSpeed = 10f
        };

        // Forward movement with Shift boost (2x)
        cam.Move(forwardInput: 1f, rightInput: 0f, upInput: 0f, deltaSeconds: 0.5f, speedMultiplier: 2f);
        Assert.Equal(10f, cam.Position.Z, 3);

        // Pitch clamp
        cam.RotateLook(0f, 10f);
        Assert.Equal(FreeFlyCameraState.MaxPitchRadians, cam.PitchRadians, 4);
        cam.RotateLook(0f, -20f);
        Assert.Equal(-FreeFlyCameraState.MaxPitchRadians, cam.PitchRadians, 4);

        // Reset facing +Z from origin and verify 6-plane ViewFrustum culling
        cam.Position = NumVec3.Zero;
        cam.YawRadians = 0f;
        cam.PitchRadians = 0f;
        var frustum = ViewFrustum.FromViewProjection(cam.ComputeViewProjectionMatrix(16f / 9f));

        // Directly in front at z=10 -> visible
        Assert.True(frustum.IntersectsAabb(new NumVec3(-1f, -1f, 9f), new NumVec3(1f, 1f, 11f)));
        // Behind camera at z=-10 -> culled
        Assert.False(frustum.IntersectsAabb(new NumVec3(-1f, -1f, -11f), new NumVec3(1f, 1f, -9f)));
        // Far to the right outside FOV -> culled
        Assert.False(frustum.IntersectsAabb(new NumVec3(50f, -1f, 9f), new NumVec3(52f, 1f, 11f)));
        // Beyond far plane (z > 100) -> culled
        Assert.False(frustum.IntersectsAabb(new NumVec3(-1f, -1f, 150f), new NumVec3(1f, 1f, 152f)));

        // FocusBounds positions camera so bounds center is in front
        cam.FocusBounds(new NumVec3(-5f, -5f, -5f), new NumVec3(5f, 5f, 5f));
        var focusedFrustum = ViewFrustum.FromViewProjection(cam.ComputeViewProjectionMatrix(16f / 9f));
        Assert.True(focusedFrustum.IntersectsAabb(new NumVec3(-5f, -5f, -5f), new NumVec3(5f, 5f, 5f)));

        // Verify OpenGL [-1, +1] NDC depth projection math at near and far planes
        cam.NearPlane = 0.5f;
        cam.FarPlane = 200f;
        var proj = cam.ComputeProjectionMatrix(16f / 9f);
        var nearClip = System.Numerics.Vector4.Transform(new System.Numerics.Vector4(0f, 0f, -0.5f, 1f), proj);
        var farClip = System.Numerics.Vector4.Transform(new System.Numerics.Vector4(0f, 0f, -200f, 1f), proj);
        Assert.Equal(-1f, nearClip.Z / nearClip.W, 4);
        Assert.Equal(1f, farClip.Z / farClip.W, 4);
    }

    [Fact]
    public void Scene3DSceneBuilder_AndViewModel_BuildRealSceneAndApplyLayerColliderAndFrustumFilters()
    {
        // 1) Real Unity 6000.3 fixture scene
        using var am = new AssetsManager();
        am.LoadFiles(Fixture60003Bundle);
        var realSnapshot = Scene3DSceneBuilder.BuildFromSerializedFiles(am.assetsFileList, "Fixture60003");
        Assert.True(realSnapshot.RendererItemCount >= 2);
        Assert.NotEmpty(realSnapshot.Layers);

        // 2) Synthetic multi-item snapshot testing renderer, solid collider, trigger collider, inactive object, layers, and frustum culling
        var items = new[]
        {
            new Scene3DRenderItem
            {
                Index = 0, Name = "HeroMesh", Layer = 0, LayerName = "Default", IsActive = true, IsCollider = false,
                WorldMin = new NumVec3(-1f, -1f, 8f), WorldMax = new NumVec3(1f, 1f, 10f)
            },
            new Scene3DRenderItem
            {
                Index = 1, Name = "BehindMesh", Layer = 0, LayerName = "Default", IsActive = true, IsCollider = false,
                WorldMin = new NumVec3(-1f, -1f, -20f), WorldMax = new NumVec3(1f, 1f, -18f)
            },
            new Scene3DRenderItem
            {
                Index = 2, Name = "HiddenEnemy", Layer = 8, LayerName = "Layer 8", IsActive = false, IsCollider = false,
                WorldMin = new NumVec3(-1f, -1f, 12f), WorldMax = new NumVec3(1f, 1f, 14f)
            },
            new Scene3DRenderItem
            {
                Index = 3, Name = "SolidWall [BoxCollider]", Layer = 0, LayerName = "Default", IsActive = true,
                IsCollider = true, ColliderKind = AssetStudio.Avalonia.Services.ColliderKind.Box, IsTrigger = false,
                WorldMin = new NumVec3(-2f, -1f, 15f), WorldMax = new NumVec3(2f, 2f, 17f)
            },
            new Scene3DRenderItem
            {
                Index = 4, Name = "WaterZone [SphereCollider]", Layer = 4, LayerName = "Water", IsActive = true,
                IsCollider = true, ColliderKind = AssetStudio.Avalonia.Services.ColliderKind.Sphere, IsTrigger = true,
                WorldMin = new NumVec3(-1f, -1f, 18f), WorldMax = new NumVec3(1f, 1f, 20f)
            }
        };

        var snapshot = new Scene3DPreviewSnapshot
        {
            SceneTitle = "TestScene",
            Items = items,
            Layers =
            [
                new SceneLayerSummary(0, "Default", 3),
                new SceneLayerSummary(4, "Water", 1),
                new SceneLayerSummary(8, "Layer 8", 1)
            ],
            BoundsMin = new NumVec3(-2f, -1f, -20f),
            BoundsMax = new NumVec3(2f, 2f, 20f),
            RendererItemCount = 3,
            ColliderItemCount = 2
        };

        var vm = new Scene3DPreviewViewModel();
        vm.LoadSnapshot(snapshot);
        Assert.True(vm.IsSceneModeActive);
        Assert.Equal(3, vm.LayerFilters.Count);

        var cam = new FreeFlyCameraState { Position = NumVec3.Zero, YawRadians = 0f, PitchRadians = 0f };
        var frustum = ViewFrustum.FromViewProjection(cam.ComputeViewProjectionMatrix(16f / 9f));

        // Default filters: Renderers=ON, Colliders=OFF, Inactive=OFF, Frustum=ON
        // => HeroMesh visible; BehindMesh frustum-culled; HiddenEnemy + 2 colliders filter-culled
        var r1 = vm.EvaluateCurrentScene(frustum);
        Assert.Single(r1.VisibleItems);
        Assert.Equal("HeroMesh", r1.VisibleItems[0].Name);
        Assert.Equal(1, vm.VisibleItemCount);
        Assert.Equal(1, vm.CulledByFrustumCount);
        Assert.Equal(3, vm.CulledByFilterCount);

        // Enable Colliders + Inactive, disable Triggers => HeroMesh + HiddenEnemy + SolidWall visible (3), WaterZone filtered
        vm.ShowColliders = true;
        vm.ShowInactiveObjects = true;
        vm.ShowTriggers = false;
        var r2 = vm.EvaluateCurrentScene(frustum);
        Assert.Equal(3, r2.VisibleItems.Count);
        Assert.DoesNotContain(r2.VisibleItems, i => i.IsTrigger);

        // Re-enable Triggers and hide Layer 8 => HeroMesh + SolidWall + WaterZone visible (3)
        vm.ShowTriggers = true;
        vm.LayerFilters.Single(l => l.Layer == 8).IsVisible = false;
        var r3 = vm.EvaluateCurrentScene(frustum);
        Assert.Equal(3, r3.VisibleItems.Count);
        Assert.DoesNotContain(r3.VisibleItems, i => i.Layer == 8);

        // Disable frustum culling => BehindMesh also becomes visible (4)
        vm.EnableFrustumCulling = false;
        var r4 = vm.EvaluateCurrentScene(frustum);
        Assert.Equal(4, r4.VisibleItems.Count);
        Assert.Equal(0, vm.CulledByFrustumCount);
    }

    [Fact]
    public void SceneHierarchyViewModel_FlattensVisibleNodesForSmoothScrollingAndDispatchesPreview3DCommands()
    {
        var scene1 = new GameObjectNode { Name = "SceneA" };
        var childA = new GameObjectNode { Name = "ChildA" };
        var grandChildA = new GameObjectNode { Name = "GrandChildA" };
        childA.AddChild(grandChildA);
        scene1.AddChild(childA);

        var scene2 = new GameObjectNode { Name = "SceneB" };
        var childB = new GameObjectNode { Name = "ChildB" };
        scene2.AddChild(childB);

        var vm = new SceneHierarchyViewModel();
        int rebuildStarts = 0;
        int rebuildEnds = 0;
        vm.VisibleNodesRebuilding += () => rebuildStarts++;
        vm.VisibleNodesRebuilt += () => rebuildEnds++;

        vm.SetEagerSceneRoots([scene1, scene2]);
        Assert.Equal(2, vm.VisibleNodes.Count);
        Assert.Equal(0, scene1.Depth);
        Assert.Equal(0.0, scene1.IndentWidth);
        Assert.True(scene1.HasExpandableChildren);
        Assert.Equal("▸", scene1.ExpandGlyph);

        // Expanding SceneA inserts ONLY ChildA (not collapsed GrandChildA) while keeping SceneB intact
        scene1.IsExpanded = true;
        Assert.Equal(3, vm.VisibleNodes.Count);
        Assert.Same(scene1, vm.VisibleNodes[0]);
        Assert.Same(childA, vm.VisibleNodes[1]);
        Assert.Same(scene2, vm.VisibleNodes[2]);
        Assert.Equal(1, childA.Depth);
        Assert.Equal(16.0, childA.IndentWidth);
        Assert.Equal("▾", scene1.ExpandGlyph);

        // Expanding ChildA inserts GrandChildA at depth 2
        childA.IsExpanded = true;
        Assert.Equal(4, vm.VisibleNodes.Count);
        Assert.Same(grandChildA, vm.VisibleNodes[2]);
        Assert.Equal(2, grandChildA.Depth);
        Assert.Equal(32.0, grandChildA.IndentWidth);

        // Collapsing SceneA restores 2 visible rows cleanly
        scene1.IsExpanded = false;
        Assert.Equal(2, vm.VisibleNodes.Count);
        Assert.True(rebuildStarts >= 4);
        Assert.Equal(rebuildStarts, rebuildEnds);

        // Preview 3D commands dispatch with selected node and entireScene flag
        GameObjectNode? dispatchedNode = null;
        bool? dispatchedEntire = null;
        vm.PreviewSelectedScene3DHandlerAsync = (node, entire) =>
        {
            dispatchedNode = node;
            dispatchedEntire = entire;
            return Task.CompletedTask;
        };
        vm.SelectedNode = scene2;
        vm.PreviewSelectedScene3DCommand.Execute(null);
        Assert.Same(scene2, dispatchedNode);
        Assert.True(dispatchedEntire);

        vm.PreviewSelectedSubtree3DCommand.Execute(null);
        Assert.Same(scene2, dispatchedNode);
        Assert.False(dispatchedEntire);

        // Verify Scene3DSceneBuilder.BuildFromRootGameObjects resolves meshes via custom lazy meshResolver
        using var am = new AssetsManager();
        am.LoadFiles(Fixture60003Bundle);
        var sf = Assert.Single(am.assetsFileList);
        var rootGos = sf.Objects.OfType<GameObject>()
            .Where(g => g.m_Transform != null && g.m_Transform.m_Father.IsNull)
            .ToList();
        int resolverCalls = 0;
        var built = Scene3DSceneBuilder.BuildFromRootGameObjects(
            rootGos,
            "LazyResolvedScene",
            meshResolver: r =>
            {
                resolverCalls++;
                if (r is SkinnedMeshRenderer smr && smr.m_Mesh.TryGet(out var sm)) return sm;
                if (r.m_GameObject.TryGet(out var go) && go?.m_MeshFilter != null && go.m_MeshFilter.m_Mesh.TryGet(out var mm)) return mm;
                return null;
            });
        Assert.True(resolverCalls > 0);
        Assert.True(built.RendererItemCount >= 2);
        Assert.True(built.UniqueMeshCount > 0 && built.UniqueMeshCount <= built.RendererItemCount);

        // Verify MainWindow.axaml prevents scroll jump (AutoScrollToSelectedItem=False), uses fixed-height virtualized ListBox,
        // and hides Model Controls panel while Scene3D overlay is active
        var axamlPath = Path.Combine(SyntheticSerializedFile.LocateRepositoryRoot(), "AssetStudio.Avalonia", "MainWindow.axaml");
        var axaml = File.ReadAllText(axamlPath);
        Assert.Contains("<ListBox x:Name=\"SceneTreeView\"", axaml, StringComparison.Ordinal);
        Assert.DoesNotContain("AutoScrollToSelectedItem=\"True\"", axaml, StringComparison.Ordinal);
        Assert.Contains("!Scene3DPreview.IsSceneModeActive", axaml, StringComparison.Ordinal);
    }

    // =========================================================================
    // 4. Interactive Live2D Preview in GUI
    // =========================================================================

    [Fact]
    public void CubismMoc3ModelReader_AndInteractiveEvaluator_ParseEvaluateAndRenderTexturedFrame()
    {
        byte[] fullMoc = BuildSyntheticFullMoc3();
        Assert.True(CubismMoc3ModelReader.TryReadModel(fullMoc, out var model, out var err), err);
        Assert.NotNull(model);
        Assert.True(model!.HasDecodedGeometry);
        Assert.Equal(4, model.Header.FormatVersion);
        Assert.Equal(200f, model.Canvas.PixelsPerUnit, 4);
        Assert.Equal(4, model.Parameters.Count);
        Assert.Equal("ParamAngleX", model.Parameters[0].Id);
        Assert.Equal(-30f, model.Parameters[0].MinValue, 4);
        Assert.Equal(30f, model.Parameters[0].MaxValue, 4);
        Assert.Equal(2, model.Parts.Count);
        Assert.Equal(2, model.Drawables.Count);
        Assert.Equal(CubismBlendMode.Normal, model.Drawables[0].BlendMode);
        Assert.Equal(CubismBlendMode.Additive, model.Drawables[1].BlendMode);

        // Header-only 64-byte .moc3 degrades cleanly to texture fallback
        byte[] headerOnly = new byte[64];
        Encoding.ASCII.GetBytes("MOC3").CopyTo(headerOnly, 0);
        headerOnly[4] = 4;
        Assert.True(CubismMoc3ModelReader.TryReadModel(headerOnly, out var fallbackModel, out var fbErr), fbErr);
        Assert.False(fallbackModel!.HasDecodedGeometry);
        Assert.NotEmpty(fallbackModel.Diagnostics);

        // Motion with Linear (0), Bezier (1), and Stepped (2) segments
        string motionJson = """
        {
          "Version": 3,
          "Meta": { "Duration": 3.0, "Fps": 30.0, "Loop": true },
          "Curves": [
            {
              "Target": "Parameter",
              "Id": "ParamAngleX",
              "Segments": [0.0, 0.0, 0, 1.0, 20.0, 1, 1.3333333333333333, 20.0, 1.6666666666666667, 0.0, 2.0, 0.0, 2, 3.0, -10.0]
            },
            {
              "Target": "PartOpacity",
              "Id": "PartGlow",
              "Segments": [0.0, 0.5, 0, 1.0, 1.0]
            }
          ]
        }
        """;
        Assert.True(Live2DInteractiveEvaluator.TryParseMotionJson("wave", motionJson, out var motion));
        Assert.Equal(10.0, Live2DInteractiveEvaluator.EvaluateMotionCurve(motion!.Curves[0].Segments, 0.5), 3); // Linear midpoint
        Assert.Equal(10.0, Live2DInteractiveEvaluator.EvaluateMotionCurve(motion.Curves[0].Segments, 1.5), 2); // Bezier midpoint
        Assert.Equal(0.0, Live2DInteractiveEvaluator.EvaluateMotionCurve(motion.Curves[0].Segments, 2.5), 3);  // Stepped holds 0 until 3.0

        // Expression blending (Add + Overwrite)
        string expJson = """
        {
          "Type": "Live2D Expression",
          "FadeInTime": 0.25,
          "FadeOutTime": 0.25,
          "Parameters": [
            { "Id": "ParamAngleX", "Value": 5.0, "Blend": "Add" },
            { "Id": "ParamMouthOpenY", "Value": 0.9, "Blend": "Overwrite" }
          ]
        }
        """;
        Assert.True(Live2DInteractiveEvaluator.TryParseExpressionJson("happy", expJson, out var exp));

        // Evaluate pose at t=0.5s + expression + gaze + manual override
        var pose = Live2DInteractiveEvaluator.EvaluatePose(
            model,
            motion,
            timeSeconds: 0.5,
            expression: exp,
            manualOverrides: new Dictionary<string, float> { ["ParamAngleY"] = 12f },
            enableGaze: true,
            gazeX: 0.4f,
            gazeY: -0.25f);

        // ParamAngleX = 10 (motion) + 5 (exp Add) + 0.4*30 (gaze=12) = 27 (within [-30, 30])
        Assert.Equal(27f, pose.ParameterValues["ParamAngleX"], 2);
        Assert.Equal(0.4f, pose.ParameterValues["ParamEyeBallX"], 3);
        Assert.Equal(0.9f, pose.ParameterValues["ParamMouthOpenY"], 3);
        Assert.Equal(12f, pose.ParameterValues["ParamAngleY"], 3);
        Assert.Equal(0.75f, pose.PartOpacities["PartGlow"], 3);

        // Render full ArtMesh textured frame with SkiaSharp
        using var atlas = CreateTestAtlasBitmap(64, 64);
        using var rendered = Live2DInteractiveEvaluator.RenderFrame(model, [atlas], pose, 256, 256, zoom: 1.0f, panX: 0f, panY: 0f);
        Assert.Equal(256, rendered.Width);
        Assert.Equal(256, rendered.Height);
        Assert.True(CountColoredPixels(rendered) > 500, "Expected textured Live2D ArtMesh triangles to draw visible colored pixels.");

        // Render fallback header-only frame with texture atlas
        using var fallbackFrame = Live2DInteractiveEvaluator.RenderFrame(fallbackModel, [atlas], pose, 128, 128);
        Assert.True(CountColoredPixels(fallbackFrame) > 200, "Expected texture fallback mode to render the atlas.");
    }

    [Fact]
    public void Live2DPreviewViewModel_AndMainWindowCommands_WorkHeadlessly()
    {
        byte[] fullMoc = BuildSyntheticFullMoc3();
        Assert.True(CubismMoc3ModelReader.TryReadModel(fullMoc, out var model, out _));
        Assert.True(Live2DInteractiveEvaluator.TryParseExpressionJson(
            "smile",
            """{"Type":"Live2D Expression","Parameters":[{"Id":"ParamMouthOpenY","Value":1.0,"Blend":"Overwrite"}]}""",
            out var exp));
        Assert.True(Live2DInteractiveEvaluator.TryParseMotionJson(
            "idle",
            """{"Version":3,"Meta":{"Duration":2.0,"Fps":30,"Loop":true},"Curves":[{"Target":"Parameter","Id":"ParamAngleX","Segments":[0,0,0,2,20]}]}""",
            out var motion));

        var bundle = new Live2DLoadedModelBundle
        {
            ModelName = "TestAvatar",
            SourceFile = "live2d.bundle",
            MocPathId = 42,
            Model = model!,
            Textures = [CreateTestAtlasBitmap(32, 32)],
            Expressions = [exp!],
            Motions = [motion!]
        };

        using var l2dVm = new Live2DPreviewViewModel();
        int invalidations = 0;
        l2dVm.FrameInvalidated += () => invalidations++;

        l2dVm.LoadModels([bundle]);
        Assert.True(l2dVm.IsActive);
        Assert.True(l2dVm.IsPlaying);
        Assert.Equal(2.0, l2dVm.DurationSeconds, 3);
        Assert.Equal(4, l2dVm.Parameters.Count);

        // Step playback + wrap around loop
        l2dVm.StepFrame(1.5);
        Assert.Equal(1.5, l2dVm.CurrentTimeSeconds, 3);
        l2dVm.StepFrame(1.0);
        Assert.Equal(0.5, l2dVm.CurrentTimeSeconds, 3);

        // Gaze + parameter slider + render
        l2dVm.SetGazeNormalized(0.8f, -0.4f);
        l2dVm.Parameters[0].Value = 15.0;
        using var bmp = l2dVm.RenderCurrentFrame(192, 192);
        Assert.NotNull(bmp);
        Assert.True(CountColoredPixels(bmp!) > 200);

        // Reset pose clears overrides and time
        l2dVm.ResetPose();
        Assert.Equal(0.0, l2dVm.CurrentTimeSeconds, 3);
        Assert.True(invalidations >= 4);

        // MainWindowViewModel exposes Scene3DPreview, Live2DPreview, and all 3 new commands
        using var mainVm = new MainWindowViewModel();
        bool sceneInvoked = false;
        bool l2dInvoked = false;
        bool meshEditInvoked = false;
        mainVm.CommandHandlers.OpenFullScene3DPreviewAsync = () => { sceneInvoked = true; return Task.CompletedTask; };
        mainVm.CommandHandlers.OpenLive2DInteractivePreviewAsync = () => { l2dInvoked = true; return Task.CompletedTask; };
        mainVm.CommandHandlers.EditSelectedMeshCopyAsync = () => { meshEditInvoked = true; return Task.CompletedTask; };

        mainVm.OpenFullScene3DPreviewCommand.Execute(null);
        mainVm.OpenLive2DInteractivePreviewCommand.Execute(null);
        mainVm.EditSelectedMeshCopyCommand.Execute(null);

        Assert.True(sceneInvoked);
        Assert.True(l2dInvoked);
        Assert.True(meshEditInvoked);
        Assert.NotNull(mainVm.Scene3DPreview);
        Assert.NotNull(mainVm.Live2DPreview);
    }

    // =========================================================================
    // Test Data Builders
    // =========================================================================

    private sealed record SyntheticVgCluster(
        int LodLevel,
        int MaterialIndex,
        byte PosEncoding,
        byte NormEncoding,
        byte UvEncoding,
        byte IdxEncoding,
        float[] Positions,
        float[] Normals,
        float[] Uvs,
        uint[] Indices);

    private static byte[] BuildSyntheticVgClusterPage(params SyntheticVgCluster[] clusters)
    {
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms);
        bw.Write(TuanjieVirtualGeometryDecoder.ClusterPageMagic);
        bw.Write(1u); // version
        bw.Write((uint)clusters.Length);
        bw.Write(0u); // reserved

        foreach (var c in clusters)
        {
            int vCount = c.Positions.Length / 3;
            int triCount = c.Indices.Length / 3;

            var min = new NumVec3(float.PositiveInfinity, float.PositiveInfinity, float.PositiveInfinity);
            var max = new NumVec3(float.NegativeInfinity, float.NegativeInfinity, float.NegativeInfinity);
            for (int v = 0; v < vCount; v++)
            {
                var p = new NumVec3(c.Positions[v * 3], c.Positions[v * 3 + 1], c.Positions[v * 3 + 2]);
                min = NumVec3.Min(min, p);
                max = NumVec3.Max(max, p);
            }
            var scale = new NumVec3(
                MathF.Max(1e-4f, max.X - min.X),
                MathF.Max(1e-4f, max.Y - min.Y),
                MathF.Max(1e-4f, max.Z - min.Z));

            bw.Write((uint)vCount);
            bw.Write((uint)triCount);
            bw.Write((ushort)c.MaterialIndex);
            bw.Write((ushort)c.LodLevel);
            bw.Write(c.PosEncoding);
            bw.Write(c.NormEncoding);
            bw.Write(c.UvEncoding);
            bw.Write(c.IdxEncoding);
            WriteVec3(bw, min);
            WriteVec3(bw, scale);
            bw.Write(0u);

            // Positions
            if (c.PosEncoding == TuanjieVirtualGeometryDecoder.PositionEncodingFloat32)
            {
                foreach (float f in c.Positions) bw.Write(f);
            }
            else
            {
                for (int v = 0; v < vCount; v++)
                {
                    bw.Write((ushort)Math.Clamp((int)MathF.Round((c.Positions[v * 3 + 0] - min.X) / scale.X * 65535f), 0, 65535));
                    bw.Write((ushort)Math.Clamp((int)MathF.Round((c.Positions[v * 3 + 1] - min.Y) / scale.Y * 65535f), 0, 65535));
                    bw.Write((ushort)Math.Clamp((int)MathF.Round((c.Positions[v * 3 + 2] - min.Z) / scale.Z * 65535f), 0, 65535));
                }
                AlignStream4(ms);
            }

            // Normals
            if (c.NormEncoding == TuanjieVirtualGeometryDecoder.NormalEncodingFloat32)
            {
                foreach (float f in c.Normals) bw.Write(f);
            }
            else if (c.NormEncoding == TuanjieVirtualGeometryDecoder.NormalEncodingOctahedralSNorm16)
            {
                for (int v = 0; v < vCount; v++)
                {
                    var n = NumVec3.Normalize(new NumVec3(c.Normals[v * 3], c.Normals[v * 3 + 1], c.Normals[v * 3 + 2]));
                    float sum = MathF.Abs(n.X) + MathF.Abs(n.Y) + MathF.Abs(n.Z);
                    float ox = n.X / sum;
                    float oy = n.Y / sum;
                    if (n.Z < 0f)
                    {
                        float tx = (1f - MathF.Abs(oy)) * (ox >= 0f ? 1f : -1f);
                        float ty = (1f - MathF.Abs(ox)) * (oy >= 0f ? 1f : -1f);
                        ox = tx;
                        oy = ty;
                    }
                    bw.Write((short)Math.Clamp((int)MathF.Round(ox * 32767f), -32767, 32767));
                    bw.Write((short)Math.Clamp((int)MathF.Round(oy * 32767f), -32767, 32767));
                }
            }

            // UVs
            if (c.UvEncoding == TuanjieVirtualGeometryDecoder.UvEncodingFloat32)
            {
                foreach (float f in c.Uvs) bw.Write(f);
            }
            else if (c.UvEncoding == TuanjieVirtualGeometryDecoder.UvEncodingFloat16)
            {
                foreach (float f in c.Uvs) bw.Write(BitConverter.HalfToUInt16Bits((Half)f));
            }

            // Indices
            if (c.IdxEncoding == TuanjieVirtualGeometryDecoder.IndexEncodingUInt8)
            {
                foreach (uint idx in c.Indices) bw.Write((byte)idx);
                AlignStream4(ms);
            }
            else
            {
                foreach (uint idx in c.Indices) bw.Write((ushort)idx);
                AlignStream4(ms);
            }
        }

        return ms.ToArray();
    }

    private static byte[] BuildTwoPrimitiveTestGlb()
    {
        // Primitive 0: quad (4 verts, 2 tris = 6 indices), positions + UV0 (no normals -> forces smooth normal calculation)
        float[] pos0 = [0f, 0f, 0f, 2f, 0f, 0f, 2f, 2f, 0f, 0f, 2f, 0f];
        float[] uv0 = [0.25f, 0.20f, 0.75f, 0.20f, 0.75f, 0.80f, 0.25f, 0.80f];
        ushort[] idx0 = [0, 1, 2, 0, 2, 3];

        // Primitive 1: triangle (3 verts, 1 tri = 3 indices)
        float[] pos1 = [0f, 0f, 1f, 1f, 0f, 1f, 0f, 1f, 1f];
        float[] uv1 = [0f, 0f, 1f, 0f, 0f, 1f];
        ushort[] idx1 = [0, 1, 2];

        using var binMs = new MemoryStream();
        using var binW = new BinaryWriter(binMs);

        int p0Off = (int)binMs.Position; foreach (float f in pos0) binW.Write(f); int p0Len = (int)binMs.Position - p0Off;
        int u0Off = (int)binMs.Position; foreach (float f in uv0) binW.Write(f); int u0Len = (int)binMs.Position - u0Off;
        int i0Off = (int)binMs.Position; foreach (ushort u in idx0) binW.Write(u); int i0Len = (int)binMs.Position - i0Off;
        AlignStream4(binMs);

        int p1Off = (int)binMs.Position; foreach (float f in pos1) binW.Write(f); int p1Len = (int)binMs.Position - p1Off;
        int u1Off = (int)binMs.Position; foreach (float f in uv1) binW.Write(f); int u1Len = (int)binMs.Position - u1Off;
        int i1Off = (int)binMs.Position; foreach (ushort u in idx1) binW.Write(u); int i1Len = (int)binMs.Position - i1Off;
        AlignStream4(binMs);

        byte[] binBytes = binMs.ToArray();

        string json = JsonSerializer.Serialize(new
        {
            asset = new { version = "2.0" },
            buffers = new[] { new { byteLength = binBytes.Length } },
            bufferViews = new object[]
            {
                new { buffer = 0, byteOffset = p0Off, byteLength = p0Len },
                new { buffer = 0, byteOffset = u0Off, byteLength = u0Len },
                new { buffer = 0, byteOffset = i0Off, byteLength = i0Len },
                new { buffer = 0, byteOffset = p1Off, byteLength = p1Len },
                new { buffer = 0, byteOffset = u1Off, byteLength = u1Len },
                new { buffer = 0, byteOffset = i1Off, byteLength = i1Len }
            },
            accessors = new object[]
            {
                new { bufferView = 0, componentType = 5126, count = 4, type = "VEC3" },
                new { bufferView = 1, componentType = 5126, count = 4, type = "VEC2" },
                new { bufferView = 2, componentType = 5123, count = 6, type = "SCALAR" },
                new { bufferView = 3, componentType = 5126, count = 3, type = "VEC3" },
                new { bufferView = 4, componentType = 5126, count = 3, type = "VEC2" },
                new { bufferView = 5, componentType = 5123, count = 3, type = "SCALAR" }
            },
            meshes = new[]
            {
                new
                {
                    name = "ModdedMesh",
                    primitives = new object[]
                    {
                        new { attributes = new { POSITION = 0, TEXCOORD_0 = 1 }, indices = 2 },
                        new { attributes = new { POSITION = 3, TEXCOORD_0 = 4 }, indices = 5 }
                    }
                }
            }
        });

        byte[] jsonBytes = Encoding.UTF8.GetBytes(json);
        int jsonPad = (4 - (jsonBytes.Length % 4)) % 4;
        byte[] paddedJson = new byte[jsonBytes.Length + jsonPad];
        Array.Copy(jsonBytes, paddedJson, jsonBytes.Length);
        for (int i = 0; i < jsonPad; i++) paddedJson[jsonBytes.Length + i] = 0x20;

        int totalLen = 12 + 8 + paddedJson.Length + 8 + binBytes.Length;
        using var glbMs = new MemoryStream(totalLen);
        using var w = new BinaryWriter(glbMs);
        w.Write(0x46546C67u); // "glTF"
        w.Write(2u);
        w.Write((uint)totalLen);
        w.Write((uint)paddedJson.Length);
        w.Write(0x4E4F534Au); // "JSON"
        w.Write(paddedJson);
        w.Write((uint)binBytes.Length);
        w.Write(0x004E4942u); // "BIN\0"
        w.Write(binBytes);
        return glbMs.ToArray();
    }

    private static byte[] BuildSyntheticFullMoc3()
    {
        // Build a Cubism v4 .moc3 binary with valid CountInfo, CanvasInfo, 4 Parameters, 2 Parts, 2 ArtMesh Drawables
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms);

        // 64B header + 84B (21 uint32) section offset table = 148B
        bw.Write(new byte[148]);

        // Helper to write 64-byte fixed ASCII IDs
        void WriteFixedId(string id)
        {
            byte[] buf = new byte[64];
            Encoding.ASCII.GetBytes(id).CopyTo(buf, 0);
            bw.Write(buf);
        }

        // Section 0: CountInfoTable (21 uint32s)
        int countInfoOff = (int)ms.Position;
        uint[] counts = new uint[21];
        counts[0] = 2;  // Parts
        counts[4] = 2;  // ArtMeshes
        counts[5] = 4;  // Parameters
        counts[6] = 2;  // PartKeyforms
        counts[9] = 2;  // ArtMeshKeyforms
        counts[10] = 16; // KeyformPositions floats (8 vertices * 2)
        counts[15] = 16; // UVs floats (8 vertices * 2)
        counts[16] = 12; // VertexIndices uint16 (2 quads = 12 indices)
        foreach (uint c in counts) bw.Write(c);

        // Section 1: CanvasInfo (ppu, originX, originY, width, height)
        int canvasInfoOff = (int)ms.Position;
        bw.Write(200f); bw.Write(0.5f); bw.Write(0.5f); bw.Write(4f); bw.Write(4f);

        // Parameters data
        int paramIdsOff = (int)ms.Position;
        WriteFixedId("ParamAngleX"); WriteFixedId("ParamAngleY"); WriteFixedId("ParamEyeBallX"); WriteFixedId("ParamMouthOpenY");
        int paramMaxOff = (int)ms.Position;
        bw.Write(30f); bw.Write(30f); bw.Write(1f); bw.Write(1f);
        int paramMinOff = (int)ms.Position;
        bw.Write(-30f); bw.Write(-30f); bw.Write(-1f); bw.Write(0f);
        int paramDefOff = (int)ms.Position;
        bw.Write(0f); bw.Write(0f); bw.Write(0f); bw.Write(0f);

        int parametersOff = (int)ms.Position;
        bw.Write(0u); bw.Write((uint)paramIdsOff); bw.Write((uint)paramMaxOff); bw.Write((uint)paramMinOff); bw.Write((uint)paramDefOff);

        // PartKeyforms data
        int pkOpDataOff = (int)ms.Position;
        bw.Write(1f); bw.Write(0.8f);
        int partKeyformsOff = (int)ms.Position;
        bw.Write((uint)pkOpDataOff);

        // Parts data
        int partIdsOff = (int)ms.Position;
        WriteFixedId("PartHead"); WriteFixedId("PartGlow");
        int partKfBeginOff = (int)ms.Position;
        bw.Write(0); bw.Write(1);
        int partParentOff = (int)ms.Position;
        bw.Write(-1); bw.Write(0);

        int partsOff = (int)ms.Position;
        bw.Write(0u); bw.Write((uint)partIdsOff); bw.Write(0u); bw.Write((uint)partKfBeginOff);
        bw.Write(0u); bw.Write(0u); bw.Write(0u); bw.Write((uint)partParentOff);

        // Geometry arrays (2 quads centered on canvas)
        int posDataOff = (int)ms.Position;
        float[] allPos =
        [
            -1.0f, -1.0f,  1.0f, -1.0f,  1.0f,  1.0f, -1.0f,  1.0f,
            -0.5f, -0.5f,  0.5f, -0.5f,  0.5f,  0.5f, -0.5f,  0.5f
        ];
        foreach (float f in allPos) bw.Write(f);
        int keyformPositionsSecOff = (int)ms.Position;
        bw.Write((uint)posDataOff);

        int uvDataOff = (int)ms.Position;
        float[] allUv =
        [
            0f, 0f, 1f, 0f, 1f, 1f, 0f, 1f,
            0f, 0f, 1f, 0f, 1f, 1f, 0f, 1f
        ];
        foreach (float f in allUv) bw.Write(f);
        int uvsSecOff = (int)ms.Position;
        bw.Write((uint)uvDataOff);

        int idxDataOff = (int)ms.Position;
        ushort[] allIdx = [0, 1, 2, 0, 2, 3, 0, 1, 2, 0, 2, 3];
        foreach (ushort u in allIdx) bw.Write(u);
        AlignStream4(ms);
        int vertexIndicesSecOff = (int)ms.Position;
        bw.Write((uint)idxDataOff);

        // ArtMeshKeyforms data
        int amKfOpOff = (int)ms.Position; bw.Write(1f); bw.Write(0.75f);
        int amKfDoOff = (int)ms.Position; bw.Write(100f); bw.Write(200f);
        int amKfPbOff = (int)ms.Position; bw.Write(0); bw.Write(4);
        int artMeshKeyformsOff = (int)ms.Position;
        bw.Write((uint)amKfOpOff); bw.Write((uint)amKfDoOff); bw.Write((uint)amKfPbOff);

        // ArtMeshes data
        int amIdsOff = (int)ms.Position; WriteFixedId("ArtMeshFace"); WriteFixedId("ArtMeshHighlight");
        int amKfBeginOff = (int)ms.Position; bw.Write(0); bw.Write(1);
        int amParentPartOff = (int)ms.Position; bw.Write(0); bw.Write(1);
        int amTexNoOff = (int)ms.Position; bw.Write(0); bw.Write(0);
        int amFlagsOff = (int)ms.Position; bw.Write((byte)0x04); bw.Write((byte)0x05); AlignStream4(ms); // Normal+DoubleSided, Additive+DoubleSided
        int amVCountOff = (int)ms.Position; bw.Write(4); bw.Write(4);
        int amUvBeginOff = (int)ms.Position; bw.Write(0); bw.Write(4);
        int amIdxBeginOff = (int)ms.Position; bw.Write(0); bw.Write(6);
        int amIdxCountOff = (int)ms.Position; bw.Write(6); bw.Write(6);

        int artMeshesOff = (int)ms.Position;
        bw.Write(0u);                    // [0] runtime
        bw.Write((uint)amIdsOff);        // [1] Ids
        bw.Write(0u);                    // [2]
        bw.Write((uint)amKfBeginOff);    // [3] KeyformSourcesBegin
        bw.Write(0u);                    // [4]
        bw.Write(0u);                    // [5]
        bw.Write(0u);                    // [6]
        bw.Write((uint)amParentPartOff); // [7] ParentPartIndices
        bw.Write(0u);                    // [8]
        bw.Write((uint)amTexNoOff);      // [9] TextureNos
        bw.Write((uint)amFlagsOff);      // [10] DrawableFlags
        bw.Write((uint)amVCountOff);     // [11] VertexCounts
        bw.Write((uint)amUvBeginOff);    // [12] UvSourcesBeginIndices
        bw.Write((uint)amIdxBeginOff);   // [13] PositionIndexSourcesBeginIndices
        bw.Write((uint)amIdxCountOff);   // [14] PositionIndexSourcesCounts

        byte[] data = ms.ToArray();
        Encoding.ASCII.GetBytes("MOC3").CopyTo(data, 0);
        data[4] = 4; // Cubism 4.2
        data[5] = 0; // little-endian

        // Patch 21-entry section offset table at offset 64
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(64 + 0 * 4, 4), (uint)countInfoOff);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(64 + 1 * 4, 4), (uint)canvasInfoOff);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(64 + 2 * 4, 4), (uint)partsOff);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(64 + 8 * 4, 4), (uint)artMeshesOff);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(64 + 9 * 4, 4), (uint)parametersOff);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(64 + 10 * 4, 4), (uint)partKeyformsOff);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(64 + 13 * 4, 4), (uint)artMeshKeyformsOff);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(64 + 14 * 4, 4), (uint)keyformPositionsSecOff);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(64 + 19 * 4, 4), (uint)uvsSecOff);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(64 + 20 * 4, 4), (uint)vertexIndicesSecOff);
        return data;
    }

    private static SKBitmap CreateTestAtlasBitmap(int width, int height)
    {
        var bmp = new SKBitmap(width, height, SKColorType.Rgba8888, SKAlphaType.Premul);
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                bmp.SetPixel(x, y, new SKColor((byte)(180 + (x % 60)), (byte)(70 + (y % 80)), 210, 255));
            }
        }
        return bmp;
    }

    private static int CountColoredPixels(SKBitmap bmp)
    {
        int count = 0;
        for (int y = 0; y < bmp.Height; y++)
        {
            for (int x = 0; x < bmp.Width; x++)
            {
                var px = bmp.GetPixel(x, y);
                // Checkerboard background is neutral gray (R==G==B < 55); colored pixels stand out cleanly
                if (px.Red > 90 || px.Blue > 90)
                {
                    count++;
                }
            }
        }
        return count;
    }

    private static string BuildValidCatalogJson(string fileName, string bundleName, uint crc, long size)
    {
        using var entryMs = new MemoryStream();
        using var extraMs = new MemoryStream();
        using (var ebw = new BinaryWriter(entryMs, Encoding.UTF8, leaveOpen: true))
        using (var xbw = new BinaryWriter(extraMs, Encoding.UTF8, leaveOpen: true))
        {
            ebw.Write(1); // 1 entry
            int dataIdx = checked((int)extraMs.Position);
            string optionsJson = JsonSerializer.Serialize(new
            {
                m_Hash = "deadbeef",
                m_Crc = crc,
                m_Timeout = 0,
                m_ChunkedTransfer = false,
                m_RedirectLimit = -1,
                m_RetryCount = 0,
                m_BundleName = bundleName,
                m_AssetLoadMode = 0,
                m_BundleSize = size,
                m_UseCrcForCachedBundles = true,
                m_UseUWRForLocalBundles = false,
                m_ClearOtherCachedVersionsWhenLoaded = false
            });
            xbw.Write((byte)7); // JsonObject
            byte[] asm = Encoding.ASCII.GetBytes("Unity.ResourceManager");
            xbw.Write((byte)asm.Length);
            xbw.Write(asm);
            byte[] cls = Encoding.ASCII.GetBytes("UnityEngine.ResourceManagement.ResourceProviders.AssetBundleRequestOptions");
            xbw.Write((byte)cls.Length);
            xbw.Write(cls);
            byte[] jsonBytes = Encoding.Unicode.GetBytes(optionsJson);
            xbw.Write(jsonBytes.Length);
            xbw.Write(jsonBytes);
            xbw.Flush();

            ebw.Write(0);  // internalIdIdx
            ebw.Write(0);  // providerIdx
            ebw.Write(-1); // depBucketIdx
            ebw.Write(0);  // depHash
            ebw.Write(dataIdx);
            ebw.Write(0);  // primaryKey
            ebw.Write(0);  // resourceType
        }

        return JsonSerializer.Serialize(new
        {
            m_LocatorId = "AddressablesMainContentCatalog",
            m_ProviderIds = new[] { "UnityEngine.ResourceManagement.ResourceProviders.AssetBundleProvider" },
            m_InternalIdPrefixes = Array.Empty<string>(),
            m_InternalIds = new[] { $"{{UnityEngine.AddressableAssets.Addressables.RuntimePath}}/StandaloneWindows64/{fileName}" },
            m_KeyDataString = Convert.ToBase64String(new byte[] { 1, 0, 0, 0, 0, 0, 0, 0, 0 }),
            m_BucketDataString = Convert.ToBase64String(new byte[] { 0, 0, 0, 0 }),
            m_EntryDataString = Convert.ToBase64String(entryMs.ToArray()),
            m_ExtraDataString = Convert.ToBase64String(extraMs.ToArray())
        });
    }

    private static void WriteVec3(BinaryWriter bw, NumVec3 v)
    {
        bw.Write(v.X);
        bw.Write(v.Y);
        bw.Write(v.Z);
    }

    private static void WriteQuantizedVec3(TestBitWriter w, NumVec3 v, NumVec3 min, NumVec3 ext, int bits, float maxQ)
    {
        uint qx = (uint)Math.Clamp((int)MathF.Round((v.X - min.X) / ext.X * maxQ), 0, (int)maxQ);
        uint qy = (uint)Math.Clamp((int)MathF.Round((v.Y - min.Y) / ext.Y * maxQ), 0, (int)maxQ);
        uint qz = (uint)Math.Clamp((int)MathF.Round((v.Z - min.Z) / ext.Z * maxQ), 0, (int)maxQ);
        w.WriteBits(qx, bits);
        w.WriteBits(qy, bits);
        w.WriteBits(qz, bits);
    }

    private static void AlignStream4(MemoryStream ms)
    {
        while ((ms.Position & 3) != 0) ms.WriteByte(0);
    }

    private sealed class TestBitWriter
    {
        private readonly List<byte> _bytes = new();
        private int _bitOffset;

        public void WriteBits(uint value, int bitCount)
        {
            for (int i = 0; i < bitCount; i++)
            {
                int byteIdx = _bitOffset >> 3;
                int bitInByte = _bitOffset & 7;
                while (_bytes.Count <= byteIdx) _bytes.Add(0);
                if (((value >> i) & 1u) != 0)
                {
                    _bytes[byteIdx] |= (byte)(1 << bitInByte);
                }
                _bitOffset++;
            }
        }

        public byte[] ToArray() => _bytes.ToArray();
    }
}

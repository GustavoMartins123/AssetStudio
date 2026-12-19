#nullable enable
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text;
using AssetStudio.Scripting.V1;
using Xunit;
using NumQuat = System.Numerics.Quaternion;
using NumVec3 = System.Numerics.Vector3;

namespace AssetStudio.Tests
{
    public sealed class TuanjieAndUnityNextSerializationTests
    {
        private static string TuanjieFixturePath(string relativePath)
        {
            string fullPath = Path.Combine(
                SyntheticSerializedFile.LocateRepositoryRoot(),
                "AssetStudio.Tests",
                "Fixtures",
                "Tuanjie",
                relativePath.Replace('/', Path.DirectorySeparatorChar));
            Assert.True(File.Exists(fullPath), $"Missing Tuanjie repository fixture: {relativePath}");
            return fullPath;
        }

        // =========================================================================
        // 1. Variant Detection, Format Classification & Structured Capability Matrix
        // =========================================================================

        [Theory]
        [InlineData("2022.3.62f3", 22u, EngineVariant.Unity, EngineGeneration.Unity2017To2023, AssetReadClassification.Supported, FeatureSupportStatus.Supported)]
        [InlineData("6000.0.85f2", 22u, EngineVariant.Unity, EngineGeneration.Unity6000, AssetReadClassification.Supported, FeatureSupportStatus.Supported)]
        [InlineData("6000.3.18f1", 22u, EngineVariant.Unity, EngineGeneration.Unity6000, AssetReadClassification.Supported, FeatureSupportStatus.Supported)]
        [InlineData("6000.5.10f1", 23u, EngineVariant.Unity, EngineGeneration.Unity6000_5, AssetReadClassification.Supported, FeatureSupportStatus.Supported)]
        [InlineData("6000.7.1f1", 26u, EngineVariant.Unity, EngineGeneration.Unity6000_7, AssetReadClassification.Supported, FeatureSupportStatus.Supported)]
        [InlineData("7000.0.0a22", 28u, EngineVariant.Unity, EngineGeneration.Unity7000Alpha, AssetReadClassification.Supported, FeatureSupportStatus.Partial)]
        [InlineData("2022.3.62t19", 22u, EngineVariant.Tuanjie, EngineGeneration.Tuanjie1x, AssetReadClassification.Supported, FeatureSupportStatus.Supported)]
        [InlineData("Tuanjie 1.11.2", 22u, EngineVariant.Tuanjie, EngineGeneration.Tuanjie1x, AssetReadClassification.Supported, FeatureSupportStatus.Supported)]
        [InlineData("6000.0.10t1", 22u, EngineVariant.Tuanjie, EngineGeneration.Tuanjie6000, AssetReadClassification.Supported, FeatureSupportStatus.Partial)]
        [InlineData("Tuanjie 2.0.0", 22u, EngineVariant.Tuanjie, EngineGeneration.UnsupportedFuture, AssetReadClassification.VersionIncompatible, FeatureSupportStatus.Unsupported)]
        [InlineData("6000.6.0f1", 23u, EngineVariant.Unknown, EngineGeneration.UnsupportedFuture, AssetReadClassification.VersionIncompatible, FeatureSupportStatus.Unsupported)]
        [InlineData("7000.0.1f1", 28u, EngineVariant.Unknown, EngineGeneration.UnsupportedFuture, AssetReadClassification.VersionIncompatible, FeatureSupportStatus.Unsupported)]
        [InlineData("7000.1.0a1", 28u, EngineVariant.Unknown, EngineGeneration.UnsupportedFuture, AssetReadClassification.VersionIncompatible, FeatureSupportStatus.Unsupported)]
        [InlineData("6000.5.10f1", 24u, EngineVariant.Unity, EngineGeneration.UnsupportedFuture, AssetReadClassification.VersionIncompatible, FeatureSupportStatus.Unsupported)]
        [InlineData("7000.0.0a22", 29u, EngineVariant.Unity, EngineGeneration.UnsupportedFuture, AssetReadClassification.VersionIncompatible, FeatureSupportStatus.Unsupported)]
        [InlineData("6000.5.10f1", 0u, EngineVariant.Unity, EngineGeneration.Unknown, AssetReadClassification.CorruptData, FeatureSupportStatus.Unsupported)]
        [InlineData("6000.5.10f1", 100u, EngineVariant.Unity, EngineGeneration.Unknown, AssetReadClassification.CorruptData, FeatureSupportStatus.Unsupported)]
        public void CapabilityAssessment_DistinguishesSupportedPartialFutureAndCorruptVariants(
            string version,
            uint rawFormat,
            EngineVariant expectedVariant,
            EngineGeneration expectedGeneration,
            AssetReadClassification expectedClassification,
            FeatureSupportStatus expectedOverall)
        {
            var report = TuanjieDetector.AssessVersionAndFormat(version, rawFormat);

            Assert.Equal(expectedVariant, report.Variant);
            Assert.Equal(expectedGeneration, report.Generation);
            Assert.Equal(expectedClassification, report.Classification);
            Assert.Equal(expectedOverall, report.OverallStatus);

            if (expectedOverall == FeatureSupportStatus.Unsupported)
            {
                Assert.NotEmpty(report.Diagnostics);
            }
        }

        [Fact]
        public void CapabilityAssessment_ExplicitlyMarksPartialTuanjieAndExperimentalUnity7000SubFeatures()
        {
            var tjReport = TuanjieDetector.AssessVersionAndFormat("2022.3.62t19", 22u);
            Assert.Contains(tjReport.Capabilities, c => c.FeatureId == "AclClipDecoding" && c.Status == FeatureSupportStatus.Partial);
            Assert.Contains(tjReport.Capabilities, c => c.FeatureId == "VirtualGeometryDecoding" && c.Status == FeatureSupportStatus.Partial);
            Assert.Contains(tjReport.Capabilities, c => c.FeatureId == "UnityCnEncryptedBlocks" && c.Status == FeatureSupportStatus.Unsupported);
            Assert.Equal(FeatureSupportStatus.Partial, TuanjieDetector.CurrentCapabilities.AclClipDecodingStatus);
            Assert.Equal(FeatureSupportStatus.Partial, TuanjieDetector.CurrentCapabilities.VirtualGeometryDecodingStatus);

            var u7Report = TuanjieDetector.AssessVersionAndFormat("7000.0.0a22", 28u, hasEmbeddedTypeTrees: false);
            Assert.Contains(u7Report.Capabilities, c => c.FeatureId == "SharedTypeTreesFormat28" && c.Status == FeatureSupportStatus.Supported);
            Assert.Contains(u7Report.Capabilities, c => c.FeatureId == "Experimental7000ClassLayouts" && c.Status == FeatureSupportStatus.Experimental);
            Assert.Contains(u7Report.Diagnostics, d => d.Contains("without embedded TypeTrees", StringComparison.OrdinalIgnoreCase));

            // UnityCN archive/block encryption & unrecognized archive/block flags surface structured diagnostics
            var encReport = TuanjieDetector.AssessVersionAndFormat("2022.3.62t19", 22u, archiveFlags: (ArchiveFlags)0x400);
            Assert.Equal(FeatureSupportStatus.Unsupported, encReport.OverallStatus);
            Assert.Contains(encReport.Diagnostics, d => d.Contains("UnityCN", StringComparison.Ordinal));

            var unknownFlagReport = TuanjieDetector.AssessVersionAndFormat("6000.5.10f1", 23u, archiveFlags: (ArchiveFlags)0x8000, blockFlags: (StorageBlockFlags)0x800);
            Assert.Equal(FeatureSupportStatus.Partial, unknownFlagReport.OverallStatus);
            Assert.True(TuanjieDetector.HasUnrecognizedArchiveFlags((ArchiveFlags)0x8000));
            Assert.True(TuanjieDetector.HasUnrecognizedBlockFlags((StorageBlockFlags)0x800));
            Assert.Contains(unknownFlagReport.Diagnostics, d => d.Contains("0x8000", StringComparison.OrdinalIgnoreCase));
            Assert.Contains(unknownFlagReport.Diagnostics, d => d.Contains("0x800", StringComparison.OrdinalIgnoreCase));
        }

        [Fact]
        public void SerializedFile_HeaderValidation_RejectsInvalidEndiannessFutureFormatAndOverlapAndFlagsReservedBytes()
        {
            byte[] textPayload = BuildTextAssetPayload("diag", "ok");

            // 1) Invalid endianness flag (2) throws InvalidDataException instead of silently reading as BigEndian
            byte[] badEndian = BuildSerializedFile("6000.5.10f1", 23u, [(1L, (int)ClassIDType.TextAsset, textPayload)], endianness: 2);
            var endianEx = Assert.Throws<InvalidDataException>(() => OpenSerializedFile(badEndian, "bad_endian.assets"));
            Assert.Contains("endianness", endianEx.Message, StringComparison.OrdinalIgnoreCase);

            // 2) Transitional format 25 and future format 29 throw NotSupportedException with distinct messages
            byte[] fmt25 = BuildSerializedFile("6000.5.10f1", 23u, [(1L, (int)ClassIDType.TextAsset, textPayload)]);
            BinaryPrimitives.WriteUInt32BigEndian(fmt25.AsSpan(8, 4), 25u);
            var ex25 = Assert.Throws<NotSupportedException>(() => OpenSerializedFile(fmt25, "fmt25.assets"));
            Assert.Contains("transitional", ex25.Message, StringComparison.OrdinalIgnoreCase);

            byte[] fmt29 = BuildSerializedFile("7000.0.0a22", 28u, [(1L, (int)ClassIDType.TextAsset, textPayload)]);
            BinaryPrimitives.WriteUInt32BigEndian(fmt29.AsSpan(8, 4), 29u);
            var ex29 = Assert.Throws<NotSupportedException>(() => OpenSerializedFile(fmt29, "fmt29.assets"));
            Assert.Contains("future", ex29.Message, StringComparison.OrdinalIgnoreCase);

            // 3) Format 23 metadata overlapping object dataOffset throws InvalidDataException
            byte[] overlap23 = BuildSerializedFile("6000.5.10f1", 23u, [(1L, (int)ClassIDType.TextAsset, textPayload)]);
            uint origMeta23 = BinaryPrimitives.ReadUInt32BigEndian(overlap23.AsSpan(20, 4));
            BinaryPrimitives.WriteUInt32BigEndian(overlap23.AsSpan(20, 4), origMeta23 + 64u);
            var overlapEx = Assert.Throws<InvalidDataException>(() => OpenSerializedFile(overlap23, "overlap23.assets"));
            Assert.Contains("overlaps", overlapEx.Message, StringComparison.OrdinalIgnoreCase);

            // 4) Non-zero reserved/unknown header bytes are recorded and surfaced in GetCapabilityReport()
            byte[] reservedSet = BuildSerializedFile("6000.5.10f1", 23u, [(1L, (int)ClassIDType.TextAsset, textPayload)], headerUnknown: 0x0102030405060708L);
            var sfReserved = OpenSerializedFile(reservedSet, "reserved_set.assets");
            Assert.True(sfReserved.HasUnrecognizedHeaderReservedFlags);
            Assert.Equal(0x0102030405060708L, sfReserved.header.m_Unknown);
            var capReport = sfReserved.GetCapabilityReport();
            Assert.True(capReport.HasNonZeroHeaderReservedFlags);
            Assert.Equal(FeatureSupportStatus.Partial, capReport.OverallStatus);
            Assert.Contains(capReport.Diagnostics, d => d.Contains("non-zero reserved/unknown", StringComparison.OrdinalIgnoreCase));

            // 5) TuanjieAssetAdapter rejects unsupported format version cleanly
            byte[] badTuanjieFmt = BuildSerializedFile("2022.3.62t19", 22u, [(1L, (int)ClassIDType.TextAsset, textPayload)]);
            BinaryPrimitives.WriteUInt32BigEndian(badTuanjieFmt.AsSpan(8, 4), 29u);
            Assert.False(TuanjieAssetAdapter.Instance.Matches(badTuanjieFmt, badTuanjieFmt.Length));
        }

        [Fact]
        public void SerializedFile_StrippedTuanjieProductVersion_MapsEffectiveVersionForExternalSchemaLookup()
        {
            byte[] textPayload = BuildTextAssetPayload("schema_doc", "resolved");
            byte[] sfBytes = BuildSerializedFile("Tuanjie 1.11.2", 22u, [(10L, (int)ClassIDType.TextAsset, textPayload)]);
            var sf = OpenSerializedFile(sfBytes, "tuanjie_product.assets");

            Assert.True(sf.IsTuanjie);
            Assert.Equal(new[] { 1, 11, 2, 0 }, sf.version.Take(4).ToArray());
            Assert.Equal(new[] { 2022, 3, 62, 2 }, sf.EffectiveVersion.Take(4).ToArray());

            var store = new TypeTreeStore();
            var schemaEntry = new ExternalTypeTreeEntry(
                classId: (int)ClassIDType.TextAsset,
                tree: BuildSimpleTextAssetTypeTree(),
                unityVersion: UnityVersionKey.Parse("2022.3.62f1"),
                minVersion: UnityVersionKey.Parse("2022.3.0f1"),
                maxVersion: UnityVersionKey.Parse("2022.3.99f1"));
            store.AddExternalSchemas([schemaEntry]);

            sf.ResolveExternalTypeTrees(store);
            Assert.Equal(1, sf.ExternalSchemaAttachedCount);
            Assert.NotNull(sf.m_Types[0].m_Type);
        }

        [Fact]
        public void SharedTypeTrees_Format28_ExpandsNestedSubtreesAndDetectsCircularDefinitions()
        {
            var innerHash = new Guid("aaaaaaaa-bbbb-cccc-dddd-eeeeeeee0001");
            var outerHash = new Guid("aaaaaaaa-bbbb-cccc-dddd-eeeeeeee0002");

            // Valid 2-level nested SharedTypeTrees: TextAsset -> outer(string) -> inner(Array<char>)
            byte[] innerDef = BuildFormat28TthmBlock(
            [
                (0, 0x01, "Array", "Array", -1, 0x4000, 0UL),
                (1, 0x00, "int", "size", 4, 0, 0UL),
                (1, 0x00, "char", "data", 1, 0, 0UL),
            ], []);
            byte[] outerDef = BuildFormat28TthmBlock(
            [
                (0, 0x00, "string", "Base", -1, 0x8000, 0UL),
                (1, 0x21, "Array", "Array", -1, 0x4000, 0UL), // 0x20 SharedSubtreeFlag + 0x01 Array
            ], [innerHash]);
            byte[] rootTree = BuildFormat28TthmBlock(
            [
                (0, 0x00, "TextAsset", "Base", -1, 0x8000, 0UL),
                (1, 0x20, "string", "m_Name", -1, 0x8000, 0UL),
                (1, 0x20, "string", "m_Script", -1, 0x8000, 0UL),
            ], [outerHash]);

            byte[] objBlob = BuildTextAssetPayload("nested_shared", "hello u7");
            byte[] validBytes = BuildFormat28WithSharedTrees(rootTree, [(innerHash, innerDef), (outerHash, outerDef)], (77L, (int)ClassIDType.TextAsset, objBlob));
            var sf = OpenSerializedFile(validBytes, "nested_v28.assets");

            Assert.Equal(SerializedFileFormatVersion.SharedTypeTrees, sf.header.m_Version);
            Assert.Equal(2, sf.SharedTypeTreeDefinitionCount);
            Assert.Equal(0L, sf.UnreadMetadataByteCount);
            Assert.False(sf.HasNonZeroUnreadMetadataTrailer);
            var nodes = sf.m_Types[0].m_Type!.m_Nodes;
            Assert.Equal(new[] { "Base", "m_Name", "Array", "size", "data", "m_Script", "Array", "size", "data" }, nodes.Select(n => n.m_Name));
            Assert.Equal(new[] { 0, 1, 2, 3, 3, 1, 2, 3, 3 }, nodes.Select(n => n.m_Level));

            var reader = new ObjectReader(sf.reader, sf, sf.m_Objects[0]);
            reader.Reset();
            var parsed = TypeTreeHelper.ReadType(sf.m_Types[0].m_Type!, reader);
            Assert.Equal(0L, reader.RemainingBytes);
            Assert.Equal("nested_shared", parsed["m_Name"]);
            Assert.Equal("hello u7", parsed["m_Script"]);

            // Circular shared TypeTree (defA -> defB -> defA) fails immediately with explicit cycle diagnostic
            var cycA = new Guid("cccccccc-0000-0000-0000-000000000001");
            var cycB = new Guid("cccccccc-0000-0000-0000-000000000002");
            byte[] defA = BuildFormat28TthmBlock([(0, 0x00, "A", "A", -1, 0, 0UL), (1, 0x20, "B", "b", -1, 0, 0UL)], [cycB]);
            byte[] defB = BuildFormat28TthmBlock([(0, 0x00, "B", "B", -1, 0, 0UL), (1, 0x20, "A", "a", -1, 0, 0UL)], [cycA]);
            byte[] cycRoot = BuildFormat28TthmBlock([(0, 0x00, "Root", "Base", -1, 0, 0UL), (1, 0x20, "A", "field", -1, 0, 0UL)], [cycA]);
            byte[] cyclicBytes = BuildFormat28WithSharedTrees(cycRoot, [(cycA, defA), (cycB, defB)], (78L, (int)ClassIDType.TextAsset, objBlob));

            var cycEx = Assert.Throws<InvalidDataException>(() => OpenSerializedFile(cyclicBytes, "cyclic_v28.assets"));
            Assert.Contains("Circular shared TypeTree", cycEx.Message, StringComparison.Ordinal);
        }

        // =========================================================================
        // 2. Exact Byte Consumption (RemainingBytes == 0) Across Target Versions
        // =========================================================================

        [Theory]
        [InlineData("2022.3.62t19", 22u)]
        [InlineData("Tuanjie 1.11.2", 22u)]
        [InlineData("6000.3.18f1", 22u)]
        [InlineData("6000.5.10f1", 23u)]
        [InlineData("7000.0.0a22", 28u)]
        public void MeshRenderer_BinaryDeserialization_ConsumesExactBytesAcrossTuanjieAndUnityNext(string versionString, uint formatVersion)
        {
            bool isTuanjie = TuanjieDetector.DetectVariant(versionString) == EngineVariant.Tuanjie;
            bool is6000Plus = !isTuanjie;
            bool isSharedTrees = formatVersion == (uint)SerializedFileFormatVersion.SharedTypeTrees;

            byte[] payload = BuildSyntheticMeshRendererPayload(
                isTuanjie: isTuanjie,
                is6000Plus: is6000Plus,
                isSharedTrees: isSharedTrees,
                smallMeshCulling: 1,
                forceMeshLod: 3,
                lodBias: 0.75f,
                giMeshLod: 2,
                maskInteraction: 2,
                tuanjieVirtualGeometry: 1,
                tuanjieShadingRate: 4,
                tuanjieForceDisableGrd: 1,
                tuanjieForceDisableSmallMeshCull: 1);

            byte[] sfBytes = BuildSerializedFile(versionString, formatVersion, [(200L, (int)ClassIDType.MeshRenderer, payload)]);
            var sf = OpenSerializedFile(sfBytes, "renderer_exact.assets");
            var info = Assert.Single(sf.m_Objects);

            var reader = new ObjectReader(sf.reader, sf, info);
            reader.Reset();
            var mr = new MeshRenderer(reader);

            Assert.False(mr.IsTruncated);
            Assert.False(mr.UsedTypeTreeFallback);
            Assert.Equal((long)info.byteSize, reader.Position - info.byteStart);
            Assert.Equal(0L, reader.RemainingBytes);
            Assert.Single(mr.m_Materials);
            Assert.Equal(2, mr.m_MaskInteraction);
            if (isTuanjie)
            {
                Assert.Equal((byte)1, mr.m_VirtualGeometry);
                Assert.Equal((byte)4, mr.m_ShadingRate);
                Assert.Equal((byte)1, mr.m_ForceDisableGRD);
                Assert.Equal((byte)1, mr.m_ForceDisableSmallMeshCull);
            }
            if (is6000Plus)
            {
                Assert.Equal((byte)1, mr.m_SmallMeshCulling);
                Assert.Equal((short)3, mr.m_ForceMeshLod);
                Assert.Equal(0.75f, mr.m_MeshLodSelectionBias, 4);
            }
            if (isSharedTrees)
            {
                Assert.Equal((ushort)2, mr.m_GlobalIlluminationMeshLod);
            }
        }

        [Theory]
        [InlineData("2022.3.62t19", 22u)]
        [InlineData("6000.3.18f1", 22u)]
        [InlineData("6000.5.10f1", 23u)]
        [InlineData("7000.0.0a22", 28u)]
        public void Mesh_BinaryDeserialization_ConsumesExactBytesAcrossTuanjieAndUnityNext(string versionString, uint formatVersion)
        {
            bool isTuanjie = TuanjieDetector.DetectVariant(versionString) == EngineVariant.Tuanjie;
            bool is6000Plus = !isTuanjie;
            bool isSharedTrees = formatVersion == (uint)SerializedFileFormatVersion.SharedTypeTrees;

            byte[] payload = BuildSyntheticMeshPayload(
                name: "exact_tri",
                isTuanjie: isTuanjie,
                is6000Plus: is6000Plus,
                isSharedTrees: isSharedTrees,
                includeTuanjieExtraStructs: isTuanjie);

            byte[] sfBytes = BuildSerializedFile(versionString, formatVersion, [(300L, (int)ClassIDType.Mesh, payload)]);
            var sf = OpenSerializedFile(sfBytes, "mesh_exact.assets");
            var info = Assert.Single(sf.m_Objects);

            var reader = new ObjectReader(sf.reader, sf, info);
            reader.Reset();
            var mesh = new Mesh(reader);

            Assert.Equal((long)info.byteSize, reader.Position - info.byteStart);
            Assert.Equal(0L, reader.RemainingBytes);
            Assert.Equal("exact_tri", mesh.m_Name);
            mesh.EnsureProcessed();
            Assert.Equal(3, mesh.m_VertexCount);
            Assert.Equal(3, mesh.m_Indices.Count);
            Assert.Equal(new[] { 0u, 1u, 2u }, mesh.m_Indices);

            if (isTuanjie)
            {
                Assert.True(mesh.m_GenerateGeometryBuffer);
                Assert.True(mesh.m_HasVirtualGeometryMesh);
                Assert.NotNull(mesh.TuanjieVirtualGeometry);
                Assert.Equal(1, mesh.TuanjieVirtualGeometry!.FacetCount);
                Assert.Equal(1, mesh.TuanjieVirtualGeometry.SdfLodCount);
                Assert.Single(mesh.TuanjieVirtualGeometry.HierarchyNodes);
                Assert.Single(mesh.TuanjieVirtualGeometry.PageStreamingInfos);
            }
            if (is6000Plus)
            {
                Assert.Equal(1.5f, mesh.m_MeshLodSlope, 4);
                Assert.Equal(-0.25f, mesh.m_MeshLodBias, 4);
                Assert.Equal(2, mesh.m_MeshLodNumLevels);
            }
            if (isSharedTrees)
            {
                Assert.True(mesh.m_PreBakeConvexCollisionMesh);
                Assert.True(mesh.m_PreBakeTriangleCollisionMesh);
            }
        }

        [Theory]
        [InlineData("2022.3.62t19", 22u)]
        [InlineData("6000.3.18f1", 22u)]
        [InlineData("6000.5.10f1", 23u)]
        [InlineData("7000.0.0a22", 28u)]
        public void Texture2D_BinaryDeserialization_ConsumesExactBytesAcrossTuanjieAndUnityNext(string versionString, uint formatVersion)
        {
            bool isTuanjie = TuanjieDetector.DetectVariant(versionString) == EngineVariant.Tuanjie;
            byte[] rgba = [255, 0, 0, 255, 0, 255, 0, 255, 0, 0, 255, 255, 255, 255, 255, 255];
            byte[] origGuid = Enumerable.Range(1, 16).Select(i => (byte)i).ToArray();

            byte[] payload = BuildSyntheticTexture2DPayload(
                name: "exact_tex",
                width: 2,
                height: 2,
                rgbaBytes: rgba,
                isTuanjie: isTuanjie,
                tuanjieStreamingFormats: isTuanjie ? [4, 25] : null,
                tuanjieOrigWidth: 128,
                tuanjieOrigHeight: 64,
                tuanjieOrigGuid: origGuid);

            byte[] sfBytes = BuildSerializedFile(versionString, formatVersion, [(400L, (int)ClassIDType.Texture2D, payload)]);
            var sf = OpenSerializedFile(sfBytes, "tex_exact.assets");
            var info = Assert.Single(sf.m_Objects);

            var reader = new ObjectReader(sf.reader, sf, info);
            reader.Reset();
            var tex = new Texture2D(reader);

            Assert.Equal((long)info.byteSize, reader.Position - info.byteStart);
            Assert.Equal(0L, reader.RemainingBytes);
            Assert.Equal("exact_tex", tex.m_Name);
            Assert.Equal((2, 2, TextureFormat.RGBA32), (tex.m_Width, tex.m_Height, tex.m_TextureFormat));
            Assert.Equal(rgba, tex.image_data.GetData());
            if (isTuanjie)
            {
                Assert.Equal(128, tex.m_OriginalWidth);
                Assert.Equal(64, tex.m_OriginalHeight);
                Assert.Equal(origGuid, tex.m_OriginalAssetGuid);
            }
        }

        [Theory]
        [InlineData("2022.3.62t19", 22u)]
        [InlineData("6000.3.18f1", 22u)]
        [InlineData("6000.5.10f1", 23u)]
        [InlineData("7000.0.0a22", 28u)]
        public void AnimationClip_BinaryDeserialization_ConsumesExactBytesIncludingTuanjieAclIntervalsAndUnity7000Blob(
            string versionString,
            uint formatVersion)
        {
            bool isTuanjie = TuanjieDetector.DetectVariant(versionString) == EngineVariant.Tuanjie;
            bool has60005MetaData = versionString.StartsWith("6000.5", StringComparison.Ordinal) || versionString.StartsWith("7000.", StringComparison.Ordinal);
            bool isSharedTrees = formatVersion == (uint)SerializedFileFormatVersion.SharedTypeTrees;

            byte[] aclTracks = isTuanjie ? BuildValidSingleSegmentScalarAclPayload(numTracks: 1, numSamples: 2, [1.25f, 2.75f]) : Array.Empty<byte>();
            byte[] payload = BuildSyntheticAnimationClipPayload(
                name: "exact_clip",
                isTuanjie: isTuanjie,
                has60005BindingMetaData: has60005MetaData,
                isSharedTrees: isSharedTrees,
                tuanjieAclTracks: aclTracks);

            byte[] sfBytes = BuildSerializedFile(versionString, formatVersion, [(500L, (int)ClassIDType.AnimationClip, payload)]);
            var sf = OpenSerializedFile(sfBytes, "anim_exact.assets");
            var info = Assert.Single(sf.m_Objects);

            var reader = new ObjectReader(sf.reader, sf, info);
            reader.Reset();
            var clip = new AnimationClip(reader);

            Assert.Equal((long)info.byteSize, reader.Position - info.byteStart);
            Assert.Equal(0L, reader.RemainingBytes);
            Assert.Equal("exact_clip", clip.m_Name);
            Assert.Equal(60f, clip.m_SampleRate);
            Assert.NotNull(clip.m_ClipBindingConstant);
            var binding = Assert.Single(clip.m_ClipBindingConstant!.genericBindings);

            if (has60005MetaData)
            {
                Assert.Equal((ushort)0x0321, binding.metaData);
            }

            if (isSharedTrees)
            {
                var disc = Assert.Single(clip.m_DiscreteCurves);
                Assert.Equal("m_Mode", disc.Attribute);
                Assert.Single(disc.Keys);
                Assert.Equal((0.5f, 7), disc.Keys[0]);
                Assert.NotNull(clip.m_MuscleClip);
                Assert.Equal(1.5f, clip.m_MuscleClip!.m_StopTime, 4);
            }

            if (isTuanjie)
            {
                Assert.Equal((ushort)3, clip.m_MuscleClip!.m_Clip.m_StreamedClip.discreteCurveCount);
                Assert.True(clip.m_MuscleClip.m_LockToRoot);
                Assert.Equal(2, clip.m_MuscleClip.m_AdditiveType);
                Assert.Equal(1, clip.m_MuscleClip.m_BasePoseType);
                Assert.NotNull(clip.m_MuscleClip.m_Clip.DecodedAclClip);
                Assert.Equal(2, clip.m_MuscleClip.m_Clip.m_DenseClip.m_FrameCount);
                Assert.Equal(1.25f, clip.m_MuscleClip.m_Clip.m_DenseClip.m_SampleArray[0], 4);
                Assert.Equal(2.75f, clip.m_MuscleClip.m_Clip.m_DenseClip.m_SampleArray[1], 4);
                var interval = Assert.Single(clip.m_Intervals);
                Assert.Equal("warp_window", interval.name);
                Assert.Equal(0.25f, interval.startTime, 4);
                Assert.Equal(0.75f, interval.endTime, 4);
                Assert.True(interval.warpPosition);
                Assert.True(interval.warpRotationZAxis);
            }
        }

        // =========================================================================
        // 3. Tuanjie ACL & VirtualGeometry Decoder Verification & Hardening
        // =========================================================================

        [Fact]
        public void TuanjieAclClipDecoder_Hardening_HandlesMalformedOffsetsMultiSegmentOverflowAndStreamedErrorsCleanly()
        {
            // 1) Multi-segment QVVF clip (num_segments = 2) returns clear diagnostic instead of silent misdecode
            byte[] multiSegQvvf = new byte[64];
            BinaryPrimitives.WriteUInt32LittleEndian(multiSegQvvf.AsSpan(0, 4), 64u);
            BinaryPrimitives.WriteUInt32LittleEndian(multiSegQvvf.AsSpan(8, 4), TuanjieAclClipDecoder.AclCompressedTracksTag);
            BinaryPrimitives.WriteUInt16LittleEndian(multiSegQvvf.AsSpan(12, 2), 21);
            multiSegQvvf[15] = TuanjieAclClipDecoder.TrackTypeQvvf;
            BinaryPrimitives.WriteUInt32LittleEndian(multiSegQvvf.AsSpan(16, 4), 1u);
            BinaryPrimitives.WriteUInt32LittleEndian(multiSegQvvf.AsSpan(20, 4), 2u);
            BinaryPrimitives.WriteSingleLittleEndian(multiSegQvvf.AsSpan(24, 4), 30f);
            BinaryPrimitives.WriteUInt32LittleEndian(multiSegQvvf.AsSpan(32, 4), 2u); // num_segments = 2
            Assert.False(TuanjieAclClipDecoder.TryDecode(new TuanjieAclClipData { Tracks = multiSegQvvf }, out _, out var multiSegDiag));
            Assert.Contains("Multi-segment", multiSegDiag, StringComparison.OrdinalIgnoreCase);

            // 2) Overflowing section offset (0xFFFFFFFFu) returns graceful false instead of throwing OverflowException
            byte[] overflowOff = (byte[])multiSegQvvf.Clone();
            BinaryPrimitives.WriteUInt32LittleEndian(overflowOff.AsSpan(32, 4), 1u);
            BinaryPrimitives.WriteUInt32LittleEndian(overflowOff.AsSpan(40, 4), 0xFFFFFFFFu);
            Assert.False(TuanjieAclClipDecoder.TryDecode(new TuanjieAclClipData { Tracks = overflowOff }, out _, out var overflowDiag));
            Assert.False(string.IsNullOrWhiteSpace(overflowDiag));

            // 3) Animated section offset overlapping header (0) is rejected cleanly instead of reading header bytes
            byte[] overlapHeader = (byte[])multiSegQvvf.Clone();
            BinaryPrimitives.WriteUInt32LittleEndian(overlapHeader.AsSpan(32, 4), 1u);
            BinaryPrimitives.WriteUInt32LittleEndian(overlapHeader.AsSpan(56, 4), 0u);
            Assert.False(TuanjieAclClipDecoder.TryDecode(new TuanjieAclClipData { Tracks = overlapHeader }, out _, out var overlapDiag));
            Assert.Contains("overlaps header", overlapDiag, StringComparison.OrdinalIgnoreCase);

            // 4) Amplification guard (huge samples * curves) returns diagnostic without OOM
            byte[] hugeFootprint = (byte[])multiSegQvvf.Clone();
            BinaryPrimitives.WriteUInt32LittleEndian(hugeFootprint.AsSpan(32, 4), 1u);
            BinaryPrimitives.WriteUInt32LittleEndian(hugeFootprint.AsSpan(16, 4), 10_000u);
            BinaryPrimitives.WriteUInt32LittleEndian(hugeFootprint.AsSpan(20, 4), 10_000u);
            Assert.False(TuanjieAclClipDecoder.TryDecode(new TuanjieAclClipData { Tracks = hugeFootprint }, out _, out var capDiag));
            Assert.Contains("safety cap", capDiag, StringComparison.OrdinalIgnoreCase);

            // 5) Streamed ACL without sourceFile returns explicit diagnostic naming the stream path
            var streamedWithoutSource = new TuanjieAclClipData
            {
                StreamingInfo = new StreamingInfo { path = "archive:/CAB-test/CAB-test.resS", offset = 0, size = 128 }
            };
            Assert.False(TuanjieAclClipDecoder.TryDecode(streamedWithoutSource, out _, out var streamDiag, sourceFile: null));
            Assert.Contains("CAB-test.resS", streamDiag, StringComparison.Ordinal);

            // 6) Non-finite sampleRate (Infinity) falls back safely to acl.SampleRate
            byte[] validInfRate = BuildValidSingleSegmentScalarAclPayload(numTracks: 1, numSamples: 2, [3f, 6f]);
            BinaryPrimitives.WriteSingleLittleEndian(validInfRate.AsSpan(24, 4), float.PositiveInfinity);
            Assert.True(TuanjieAclClipDecoder.TryDecode(new TuanjieAclClipData { Tracks = validInfRate, SampleRate = 45f }, out var decoded, out var okDiag), okDiag);
            Assert.Equal(45f, decoded!.SampleRate);
            Assert.Equal(new[] { 3f, 6f }, decoded.SampledFloatValues);
        }

        [Fact]
        public void TuanjieVirtualGeometryDecoder_ParsesPacked8SlotHierarchyAndGuardsCorruptClusterPayloads()
        {
            // 1) Real Tuanjie 416-byte VGPackedHierarchyNode: 8 slots of 52 bytes each
            byte[] node416 = new byte[TuanjieVirtualGeometryDecoder.HierarchyNodeByteSize];
            for (int s = 0; s < TuanjieVirtualGeometryDecoder.PackedHierarchySlotCount; s++)
            {
                int o = s * TuanjieVirtualGeometryDecoder.PackedHierarchySlotByteSize;
                BinaryPrimitives.WriteSingleLittleEndian(node416.AsSpan(o + 0, 4), s + 1f);     // LODBounds.x
                BinaryPrimitives.WriteSingleLittleEndian(node416.AsSpan(o + 12, 4), 10f + s);   // LODBounds.w (radius)
                BinaryPrimitives.WriteSingleLittleEndian(node416.AsSpan(o + 16, 4), s * 2f);    // AABBCenter.x
                BinaryPrimitives.WriteUInt32LittleEndian(node416.AsSpan(o + 28, 4), (uint)(0x100 + s));
                BinaryPrimitives.WriteSingleLittleEndian(node416.AsSpan(o + 32, 4), 0.5f + s);  // AABBExtent.x
                BinaryPrimitives.WriteUInt32LittleEndian(node416.AsSpan(o + 44, 4), (uint)(s * 4));
                BinaryPrimitives.WriteUInt32LittleEndian(node416.AsSpan(o + 48, 4), (uint)(s * 8 + 1));
            }

            var slots = TuanjieVirtualGeometryDecoder.ParsePackedHierarchySlots(node416);
            Assert.Equal(8, slots.Length);
            Assert.Equal(8f, slots[7].LodBounds.X, 4);
            Assert.Equal(17f, slots[7].LodBounds.W, 4);
            Assert.Equal(14f, slots[7].AabbCenter.X, 4);
            Assert.Equal(7.5f, slots[7].AabbExtent.X, 4);
            Assert.Equal(28u, slots[7].ChildStartIndex);
            Assert.Equal(57u, slots[7].PageIndexPageCountPageBlockCount);

            // 2) Vertex count = 0xFFFFFFFFu returns false with diagnostic (no OverflowException)
            byte[] badCountPage = new byte[64];
            BinaryPrimitives.WriteUInt32LittleEndian(badCountPage.AsSpan(0, 4), TuanjieVirtualGeometryDecoder.ClusterPageMagic);
            BinaryPrimitives.WriteUInt32LittleEndian(badCountPage.AsSpan(4, 4), 1u);
            BinaryPrimitives.WriteUInt32LittleEndian(badCountPage.AsSpan(8, 4), 1u);
            BinaryPrimitives.WriteUInt32LittleEndian(badCountPage.AsSpan(16, 4), 0xFFFFFFFFu); // vertexCount
            BinaryPrimitives.WriteUInt32LittleEndian(badCountPage.AsSpan(20, 4), 1u);
            Assert.False(TuanjieVirtualGeometryDecoder.TryDecode(new TuanjieVirtualGeometryData { RootClusterPage = badCountPage }, null, out _, out var badCountDiag));
            Assert.Contains("invalid counts", badCountDiag, StringComparison.OrdinalIgnoreCase);

            // 3) Out-of-range triangle index skips the WHOLE triangle (preserves Indices.Count % 3 == 0 + diagnostic)
            byte[] mixedTriPage = BuildSyntheticVgPageSingleCluster(
                positions: [0f, 0f, 0f, 1f, 0f, 0f, 0f, 1f, 0f],
                indices: [0, 1, 2, 0, 1, 99]); // 1 valid triangle + 1 corrupt triangle
            Assert.True(TuanjieVirtualGeometryDecoder.TryDecode(new TuanjieVirtualGeometryData { RootClusterPage = mixedTriPage }, null, out var decoded, out var err), err);
            Assert.Equal(new[] { 0u, 1u, 2u }, decoded!.Indices);
            Assert.Equal(0, decoded.Indices.Length % 3);
            Assert.Contains(decoded.Diagnostics, d => d.Contains("skipped 1 triangle", StringComparison.OrdinalIgnoreCase));
        }

        // =========================================================================
        // 4. Real Committed Repository Fixtures: Exact Bytes + Content Parity
        // =========================================================================

        [Theory]
        [InlineData("2022.3.62t19/lz4/fixture", true)]
        [InlineData("2022.3.62t19/raw-notypetree/fixture", false)]
        public void RealTuanjieFixture_ExactBinaryConsumptionAndDataExtraction_ZeroDriftOnAllCoreClasses(
            string relativeFixturePath,
            bool hasEmbeddedTypeTrees)
        {
            string fixturePath = TuanjieFixturePath(relativeFixturePath);
            using var am = new AssetsManager { ReportInputFailures = true };
            am.LoadFiles(fixturePath);
            var sf = Assert.Single(am.assetsFileList);

            Assert.Equal(EngineVariant.Tuanjie, sf.EngineVariant);
            Assert.True(sf.IsTuanjie);
            Assert.Equal(0L, sf.UnreadMetadataByteCount);
            Assert.False(sf.HasUnrecognizedHeaderReservedFlags);

            var report = sf.GetCapabilityReport();
            Assert.Equal(EngineVariant.Tuanjie, report.Variant);
            Assert.Equal(EngineGeneration.Tuanjie1x, report.Generation);
            Assert.Equal(FeatureSupportStatus.Supported, report.OverallStatus);

            var coreClasses = new HashSet<ClassIDType>
            {
                ClassIDType.MeshRenderer,
                ClassIDType.SkinnedMeshRenderer,
                ClassIDType.Mesh,
                ClassIDType.Texture2D,
                ClassIDType.AnimationClip
            };

            // Verify BOTH normal read AND forced direct-binary read (stripping TypeTrees in memory) consume exact bytes (RemainingBytes == 0)
            var savedTrees = new Dictionary<SerializedType, TypeTree?>();
            foreach (var t in sf.m_Types) savedTrees[t] = t.m_Type;

            try
            {
                foreach (bool forceBinary in hasEmbeddedTypeTrees ? new[] { false, true } : new[] { false })
                {
                    if (forceBinary)
                    {
                        foreach (var t in sf.m_Types) t.m_Type = null;
                    }

                    int verifiedCount = 0;
                    foreach (var info in sf.m_Objects)
                    {
                        var cls = ClassIDTypeHelper.FromClassId(info.classID);
                        if (!coreClasses.Contains(cls)) continue;

                        var reader = new ObjectReader(sf.reader, sf, info);
                        reader.Reset();
                        var obj = AssetsManager.CreateObjectFromReader(reader);

                        Assert.True(
                            reader.RemainingBytes == 0,
                            $"[forceBinary={forceBinary}] Tuanjie {cls} (PathID {info.m_PathID}) consumed {reader.Position - info.byteStart}/{info.byteSize} bytes (remaining={reader.RemainingBytes}).");
                        verifiedCount++;

                        if (obj is MeshRenderer mr)
                        {
                            Assert.False(mr.IsTruncated);
                            Assert.False(mr.UsedTypeTreeFallback);
                            Assert.Equal(2, mr.m_Materials.Length);
                        }
                        else if (obj is SkinnedMeshRenderer smr)
                        {
                            Assert.False(smr.IsTruncated);
                            Assert.False(smr.UsedTypeTreeFallback);
                            Assert.Equal(2, smr.m_Bones.Length);
                        }
                        else if (obj is Mesh mesh)
                        {
                            mesh.EnsureProcessed();
                            Assert.True(mesh.m_VertexCount > 0);
                            Assert.NotEmpty(mesh.m_Indices);
                            Assert.False(mesh.m_HasVirtualGeometryMesh);
                        }
                        else if (obj is Texture2D tex && tex.m_Width > 0)
                        {
                            Assert.True(tex.image_data.Size > 0);
                            Assert.NotNull(tex.m_OriginalAssetGuid);
                            Assert.Equal(16, tex.m_OriginalAssetGuid!.Length);
                        }
                        else if (obj is AnimationClip clip)
                        {
                            Assert.Equal("fixture_move", clip.m_Name);
                            Assert.Equal(60f, clip.m_SampleRate);
                            Assert.Empty(clip.m_Intervals);
                            Assert.NotNull(clip.m_StreamingInfo);
                        }
                    }

                    Assert.Equal(12, verifiedCount); // 7 Texture2D + 2 Mesh + 1 MeshRenderer + 1 SkinnedMeshRenderer + 1 AnimationClip
                }
            }
            finally
            {
                foreach (var kv in savedTrees) kv.Key.m_Type = kv.Value;
            }
        }

        [Theory]
        [InlineData("6000.3/fixture/StandaloneWindows64/lz4/fixture", null, EngineGeneration.Unity6000, SerializedFileFormatVersion.LargeFilesSupport, FeatureSupportStatus.Supported)]
        [InlineData("6000.5/fixture/StandaloneWindows64/lz4/fixture", null, EngineGeneration.Unity6000_5, SerializedFileFormatVersion.ExtractableTypeTree, FeatureSupportStatus.Supported)]
        [InlineData("6000.5/fixture/StandaloneWindows64/extracted/fixture", "6000.5/fixture/StandaloneWindows64/extracted/typetrees.bin", EngineGeneration.Unity6000_5, SerializedFileFormatVersion.ExtractableTypeTree, FeatureSupportStatus.Supported)]
        [InlineData("6000.5/fixture/StandaloneWindows64/raw-notypetree/fixture", null, EngineGeneration.Unity6000_5, SerializedFileFormatVersion.ExtractableTypeTree, FeatureSupportStatus.Supported)]
        [InlineData("6000.7/fixture/StandaloneWindows64/lz4/fixture", null, EngineGeneration.Unity6000_7, SerializedFileFormatVersion.SharedTypeTreesFormat26, FeatureSupportStatus.Supported)]
        [InlineData("7000.0.0a22/fixture/StandaloneWindows64/lz4/fixture", null, EngineGeneration.Unity7000Alpha, SerializedFileFormatVersion.SharedTypeTrees, FeatureSupportStatus.Partial)]
        public void RealUnityNextFixtures_ExactBytesCapabilitiesAndAssetExtraction_MatchExpectedContract(
            string bundleRelativePath,
            string? typeTreeArchiveRelativePath,
            EngineGeneration expectedGeneration,
            SerializedFileFormatVersion expectedFormat,
            FeatureSupportStatus expectedOverallStatus)
        {
            string[] files = typeTreeArchiveRelativePath == null
                ? [UnityFixtureCorpus.File(bundleRelativePath)]
                : [UnityFixtureCorpus.File(bundleRelativePath), UnityFixtureCorpus.File(typeTreeArchiveRelativePath)];

            using var am = new AssetsManager { ReportInputFailures = true };
            am.LoadFiles(files);
            var sf = Assert.Single(am.assetsFileList);

            Assert.Equal(EngineVariant.Unity, sf.EngineVariant);
            Assert.Equal(expectedFormat, sf.header.m_Version);
            Assert.Equal(0, sf.ExternalTypeTreeCount);
            Assert.False(sf.HasUnrecognizedHeaderReservedFlags);
            Assert.False(sf.HasNonZeroUnreadMetadataTrailer);

            var report = sf.GetCapabilityReport();
            Assert.Equal(expectedGeneration, report.Generation);
            Assert.Equal(expectedOverallStatus, report.OverallStatus);

            if (expectedFormat is SerializedFileFormatVersion.SharedTypeTrees or SerializedFileFormatVersion.SharedTypeTreesFormat26)
            {
                Assert.True(sf.SharedTypeTreeDefinitionCount > 0);
            }
            else
            {
                Assert.Equal(0L, sf.UnreadMetadataByteCount);
            }

            // Verify exact data extraction (not just open-without-crash)
            var grid = Assert.Single(sf.Objects.OfType<Mesh>(), m => m.m_Name == "fixture_grid");
            grid.EnsureProcessed();
            Assert.Equal(25, grid.m_VertexCount);
            Assert.Equal(96, grid.m_Indices.Count);
            Assert.Equal(2, grid.m_SubMeshes.Length);

            var rgba = Assert.Single(sf.Objects.OfType<Texture2D>(), t => t.m_Name == "tex_rgba32");
            Assert.Equal((64, 64, TextureFormat.RGBA32), (rgba.m_Width, rgba.m_Height, rgba.m_TextureFormat));
            Assert.Equal(16384, rgba.image_data.Size);

            var clip = Assert.Single(sf.Objects.OfType<AnimationClip>(), c => c.m_Name == "fixture_move");
            Assert.Equal(60f, clip.m_SampleRate);
            Assert.NotNull(clip.m_MuscleClip);
            Assert.Equal(1f, clip.m_MuscleClip!.m_StopTime, 4);
            Assert.Equal(2, clip.m_ClipBindingConstant!.genericBindings.Length);

            // Verify forced direct-binary exact byte consumption on Mesh, Texture2D, AnimationClip, and MeshRenderer
            var directBinaryClasses = new HashSet<ClassIDType>
            {
                ClassIDType.Mesh,
                ClassIDType.Texture2D,
                ClassIDType.AnimationClip,
                ClassIDType.MeshRenderer
            };
            if (expectedFormat != SerializedFileFormatVersion.SharedTypeTrees)
            {
                directBinaryClasses.Add(ClassIDType.SkinnedMeshRenderer);
            }

            var savedTrees = sf.m_Types.ToDictionary(t => t, t => t.m_Type);
            try
            {
                foreach (var t in sf.m_Types) t.m_Type = null;
                foreach (var info in sf.m_Objects)
                {
                    var cls = ClassIDTypeHelper.FromClassId(info.classID);
                    if (!directBinaryClasses.Contains(cls)) continue;
                    var r = new ObjectReader(sf.reader, sf, info);
                    r.Reset();
                    var obj = AssetsManager.CreateObjectFromReader(r);
                    Assert.True(
                        r.RemainingBytes == 0,
                        $"{sf.unityVersion} direct-binary {cls} (PathID {info.m_PathID}) left {r.RemainingBytes} unread bytes.");
                    if (obj is MeshRenderer mr)
                    {
                        Assert.False(mr.IsTruncated);
                        Assert.Equal(2, mr.m_Materials.Length);
                    }
                }
            }
            finally
            {
                foreach (var kv in savedTrees) kv.Key.m_Type = kv.Value;
            }
        }

        // =========================================================================
        // Synthetic Binary Builders
        // =========================================================================

        private static SerializedFile OpenSerializedFile(byte[] bytes, string name)
        {
            var ms = new MemoryStream(bytes);
            var reader = new FileReader(name, ms);
            return new SerializedFile(reader, new AssetsManager());
        }

        private static byte[] BuildTextAssetPayload(string name, string script)
        {
            using var ms = new MemoryStream();
            using var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
            WriteAlignedString(bw, name);
            WriteAlignedString(bw, script);
            bw.Flush();
            return ms.ToArray();
        }

        private static byte[] BuildSerializedFile(
            string versionString,
            uint formatVersion,
            (long PathId, int ClassId, byte[] Payload)[] objects,
            byte endianness = 0,
            long headerUnknown = 0)
        {
            const int headerSize = 48;
            var distinctTypes = objects.Select(o => o.ClassId).Distinct().ToArray();

            using var fileMs = new MemoryStream();
            using var w = new BinaryWriter(fileMs, Encoding.UTF8);
            w.Write(new byte[headerSize]);
            w.Write(Encoding.ASCII.GetBytes(versionString + "\0"));
            w.Write((int)BuildTarget.StandaloneWindows64);
            w.Write(false); // m_EnableTypeTree = false
            w.Write(distinctTypes.Length);
            foreach (int classId in distinctTypes)
            {
                w.Write(classId);
                w.Write(false);
                w.Write((short)-1);
                w.Write(new byte[16]); // m_OldTypeHash
            }

            w.Write(objects.Length);
            long start = 0;
            for (int i = 0; i < objects.Length; i++)
            {
                while (fileMs.Position % 4 != 0) w.Write((byte)0);
                w.Write(objects[i].PathId);
                w.Write(start);
                w.Write((uint)objects[i].Payload.Length);
                w.Write(Array.IndexOf(distinctTypes, objects[i].ClassId));
                start += (objects[i].Payload.Length + 7) & ~7;
            }
            w.Write(0); // scriptTypes
            w.Write(0); // externals
            w.Write(0); // refTypes
            if (formatVersion == (uint)SerializedFileFormatVersion.SharedTypeTrees)
            {
                w.Write(0); // sharedTypeTrees count
            }
            w.Write((byte)0); // userInformation

            uint metadataSize = (uint)(fileMs.Position - headerSize);
            while (fileMs.Position % 16 != 0) w.Write((byte)0);
            long dataOffset = fileMs.Position;

            foreach (var obj in objects)
            {
                w.Write(obj.Payload);
                while ((fileMs.Position - dataOffset) % 8 != 0) w.Write((byte)0);
            }
            w.Flush();

            var bytes = fileMs.ToArray();
            BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(8, 4), formatVersion);
            bytes[16] = endianness;
            BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(20, 4), metadataSize);
            BinaryPrimitives.WriteInt64BigEndian(bytes.AsSpan(24, 8), bytes.Length);
            BinaryPrimitives.WriteInt64BigEndian(bytes.AsSpan(32, 8), dataOffset);
            BinaryPrimitives.WriteInt64BigEndian(bytes.AsSpan(40, 8), headerUnknown);
            return bytes;
        }

        private static byte[] BuildFormat28WithSharedTrees(
            byte[] rootTypeBlock,
            (Guid Hash, byte[] DefBlock)[] sharedDefs,
            (long PathId, int ClassId, byte[] Payload) obj)
        {
            const int headerSize = 48;
            using var ms = new MemoryStream();
            using var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
            bw.Write(new byte[headerSize]);
            bw.Write(Encoding.ASCII.GetBytes("7000.0.0a22\0"));
            bw.Write((int)BuildTarget.StandaloneWindows64);
            bw.Write(true); // m_EnableTypeTree
            bw.Write(1); // typeCount
            bw.Write(obj.ClassId);
            bw.Write(false);
            bw.Write((short)-1);
            bw.Write(new byte[16]); // oldTypeHash
            bw.Write(Enumerable.Range(0x30, 16).Select(i => (byte)i).ToArray()); // typeTreeHash
            bw.Write((uint)rootTypeBlock.Length);
            bw.Write(rootTypeBlock);
            bw.Write(0); // type dependencies

            bw.Write(1); // objectCount
            Align4(ms, bw);
            bw.Write(obj.PathId);
            bw.Write(0L);
            bw.Write((uint)obj.Payload.Length);
            bw.Write(0); // type index
            bw.Write(0); // scriptTypes
            bw.Write(0); // externals
            bw.Write(0); // refTypes

            // SharedTypeTrees table
            bw.Write(sharedDefs.Length);
            foreach (var (hash, block) in sharedDefs)
            {
                bw.Write(hash.ToByteArray());
                bw.Write((uint)block.Length);
                bw.Write(block);
            }

            bw.Write((byte)0); // userInformation
            uint metadataSize = (uint)(ms.Position - headerSize);
            while (ms.Position % 16 != 0) bw.Write((byte)0);
            long dataOffset = ms.Position;
            bw.Write(obj.Payload);
            bw.Flush();

            var bytes = ms.ToArray();
            BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(8, 4), (uint)SerializedFileFormatVersion.SharedTypeTrees);
            BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(20, 4), metadataSize);
            BinaryPrimitives.WriteInt64BigEndian(bytes.AsSpan(24, 8), bytes.Length);
            BinaryPrimitives.WriteInt64BigEndian(bytes.AsSpan(32, 8), dataOffset);
            return bytes;
        }

        private static byte[] BuildFormat28TthmBlock(
            (int Level, byte Flags, string Type, string Name, int ByteSize, int Meta, ulong RefHash)[] nodes,
            Guid[] sharedHashes)
        {
            var strings = new List<string>();
            var offsets = new Dictionary<string, int>(StringComparer.Ordinal);
            int OffsetOf(string s)
            {
                if (!offsets.TryGetValue(s, out int o))
                {
                    o = strings.Sum(x => x.Length + 1);
                    offsets[s] = o;
                    strings.Add(s);
                }
                return o;
            }

            using var nodeMs = new MemoryStream();
            using (var nbw = new BinaryWriter(nodeMs, Encoding.UTF8, leaveOpen: true))
            {
                for (int i = 0; i < nodes.Length; i++)
                {
                    var n = nodes[i];
                    nbw.Write((ushort)1);
                    nbw.Write((byte)n.Level);
                    nbw.Write(n.Flags);
                    nbw.Write((uint)OffsetOf(n.Type));
                    nbw.Write((uint)OffsetOf(n.Name));
                    nbw.Write(n.ByteSize);
                    nbw.Write(i);
                    nbw.Write(n.Meta);
                    nbw.Write(n.RefHash);
                }
            }
            byte[] strBuf = Encoding.ASCII.GetBytes(string.Concat(strings.Select(s => s + "\0")));

            using var ms = new MemoryStream();
            using (var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true))
            {
                bw.Write(0x7474686Du); // 'tthm'
                bw.Write(35u); // format 28 tthm data version
                bw.Write(nodes.Length);
                bw.Write(strBuf.Length);
                bw.Write(nodeMs.ToArray());
                bw.Write(strBuf);
                bw.Write(sharedHashes.Length);
                foreach (var g in sharedHashes) bw.Write(g.ToByteArray());
            }
            return ms.ToArray();
        }

        private static TypeTree BuildSimpleTextAssetTypeTree() => new()
        {
            m_Nodes =
            [
                new TypeTreeNode("TextAsset", "Base", 0, false) { m_ByteSize = -1 },
                new TypeTreeNode("string", "m_Name", 1, false) { m_ByteSize = -1 },
                new TypeTreeNode("Array", "Array", 2, true) { m_ByteSize = -1, m_MetaFlag = 0x4000 },
                new TypeTreeNode("int", "size", 3, false) { m_ByteSize = 4 },
                new TypeTreeNode("char", "data", 3, false) { m_ByteSize = 1 },
                new TypeTreeNode("string", "m_Script", 1, false) { m_ByteSize = -1 },
                new TypeTreeNode("Array", "Array", 2, true) { m_ByteSize = -1, m_MetaFlag = 0x4000 },
                new TypeTreeNode("int", "size", 3, false) { m_ByteSize = 4 },
                new TypeTreeNode("char", "data", 3, false) { m_ByteSize = 1 },
            ]
        };

        private static byte[] BuildSyntheticMeshRendererPayload(
            bool isTuanjie,
            bool is6000Plus,
            bool isSharedTrees,
            byte smallMeshCulling,
            short forceMeshLod,
            float lodBias,
            ushort giMeshLod,
            int maskInteraction,
            byte tuanjieVirtualGeometry,
            byte tuanjieShadingRate,
            byte tuanjieForceDisableGrd,
            byte tuanjieForceDisableSmallMeshCull)
        {
            using var ms = new MemoryStream();
            using var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);

            // Component.m_GameObject (PPtr: int fileId + long pathId)
            WritePPtr(bw, 0, 10L);

            // Renderer 5.4+ flags
            bw.Write(true);     // m_Enabled
            bw.Write((byte)1);  // m_CastShadows
            bw.Write((byte)1);  // m_ReceiveShadows
            bw.Write((byte)1);  // m_DynamicOccludee (2017.2+)
            bw.Write((byte)0);  // m_StaticShadowCaster (2021+)
            bw.Write((byte)1);  // m_MotionVectors
            bw.Write((byte)1);  // m_LightProbeUsage
            bw.Write((byte)1);  // m_ReflectionProbeUsage
            bw.Write((byte)0);  // m_RayTracingMode (2019.3+)
            bw.Write((byte)0);  // m_RayTraceProcedural (2020+)

            if (isTuanjie)
            {
                bw.Write(tuanjieVirtualGeometry);
                Align4(ms, bw);
                bw.Write(tuanjieShadingRate);
                bw.Write(tuanjieForceDisableGrd);
                bw.Write(tuanjieForceDisableSmallMeshCull);
                Align4(ms, bw);
            }

            if (is6000Plus)
            {
                bw.Write((byte)0); // m_RayTracingAccelStructBuildFlagsOverride
                bw.Write((byte)0); // m_RayTracingAccelStructBuildFlags
                bw.Write(smallMeshCulling);
            }
            Align4(ms, bw);

            if (is6000Plus)
            {
                bw.Write(forceMeshLod);
                Align4(ms, bw);
                bw.Write(lodBias);
            }

            bw.Write(1u); // m_RenderingLayerMask
            bw.Write(0);  // m_RendererPriority
            bw.Write((ushort)0xFFFF); // m_LightmapIndex
            bw.Write((ushort)0xFFFF); // m_LightmapIndexDynamic
            WriteVec4(bw, 1f, 1f, 0f, 0f); // m_LightmapTilingOffset
            WriteVec4(bw, 1f, 1f, 0f, 0f); // m_LightmapTilingOffsetDynamic

            bw.Write(1); // m_Materials count
            WritePPtr(bw, 0, 99L);

            bw.Write((ushort)0); // m_StaticBatchInfo.firstSubMesh
            bw.Write((ushort)0); // m_StaticBatchInfo.subMeshCount
            WritePPtr(bw, 0, 0L); // m_StaticBatchRoot
            WritePPtr(bw, 0, 0L); // m_ProbeAnchor
            WritePPtr(bw, 0, 0L); // m_LightProbeVolumeOverride

            if (isSharedTrees)
            {
                bw.Write(giMeshLod);
                Align4(ms, bw);
            }

            bw.Write(0u);       // m_SortingLayerID
            bw.Write((short)0); // m_SortingLayer
            bw.Write((short)0); // m_SortingOrder
            Align4(ms, bw);

            if (is6000Plus)
            {
                bw.Write(maskInteraction);
            }

            // MeshRenderer fields
            WritePPtr(bw, 0, 0L); // m_AdditionalVertexStreams
            WritePPtr(bw, 0, 0L); // m_EnlightenVertexStream
            if (isTuanjie)
            {
                bw.Write(maskInteraction);
            }

            bw.Flush();
            return ms.ToArray();
        }

        private static byte[] BuildSyntheticMeshPayload(
            string name,
            bool isTuanjie,
            bool is6000Plus,
            bool isSharedTrees,
            bool includeTuanjieExtraStructs)
        {
            using var ms = new MemoryStream();
            using var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);

            WriteAlignedString(bw, name);

            // 1 SubMesh (2017.3+: firstByte, indexCount, topology, baseVertex, firstVertex, vertexCount, AABB)
            bw.Write(1);
            bw.Write(0u);
            bw.Write(3u);
            bw.Write(0); // Triangles
            bw.Write(0u);
            bw.Write(0u);
            bw.Write(3u);
            WriteAABB(bw, 0.5f, 0.5f, 0f, 0.5f, 0.5f, 0f);

            // BlendShapeData (empty)
            bw.Write(0); // vertices
            bw.Write(0); // shapes
            bw.Write(0); // channels
            bw.Write(0); // fullWeights

            bw.Write(0);  // m_BindPose
            bw.Write(0);  // m_BoneNameHashes
            bw.Write(0u); // m_RootBoneNameHash
            bw.Write(0);  // m_BonesAABB
            bw.Write(0);  // m_VariableBoneCountWeights

            bw.Write((byte)0); // m_MeshCompression
            bw.Write(true);    // m_IsReadable
            bw.Write(true);    // m_KeepVertices
            bw.Write(true);    // m_KeepIndices
            Align4(ms, bw);

            if (isTuanjie)
            {
                // 1) GIFacetMesh
                WriteAABB(bw, 0f, 0f, 0f, 1f, 1f, 1f);
                bw.Write(false);
                Align4(ms, bw);
                if (includeTuanjieExtraStructs)
                {
                    bw.Write(1); // 1 facet
                    bw.Write(new byte[48]); // Matrix3x4f
                    bw.Write((byte)1);      // orientation
                    Align4(ms, bw);
                }
                else
                {
                    bw.Write(0);
                }

                // 2) GISDFMesh
                WriteAABB(bw, 0f, 0f, 0f, 1f, 1f, 1f);
                bw.Write(0.01f); // sdfGenBias
                bw.Write(false); // is2Sided
                Align4(ms, bw);
                if (includeTuanjieExtraStructs)
                {
                    bw.Write(1); // 1 LOD
                    bw.Write(new byte[44]);
                    bw.Write(1); bw.Write(7u); // activeBrickIDs
                    bw.Write(2); bw.Write(new byte[] { 0xAA, 0xBB }); // activeBrickData
                    Align4(ms, bw);
                }
                else
                {
                    bw.Write(0);
                }
                Align4(ms, bw);

                // 3) SharedClusterData
                bw.Write(0); // m_LightmapUseUV1
                bw.Write(0); // rootClusterPage
                Align4(ms, bw);
                if (includeTuanjieExtraStructs)
                {
                    bw.Write(1);
                    bw.Write(new byte[TuanjieVirtualGeometryDecoder.HierarchyNodeByteSize]);
                    bw.Write(1);
                    bw.Write(new byte[TuanjieVirtualGeometryDecoder.PageStreamingInfoByteSize]);
                    bw.Write(1); bw.Write(0u); // depIndices
                    bw.Write(0); // streamableClusterPageSize
                    Align4(ms, bw);
                }
                else
                {
                    bw.Write(0);
                    bw.Write(0);
                    bw.Write(0);
                    bw.Write(0);
                    Align4(ms, bw);
                }
            }

            // m_IndexFormat = 0 (16-bit) + 3 indices (6 bytes + 2B align)
            bw.Write(0);
            bw.Write(6);
            bw.Write((ushort)0);
            bw.Write((ushort)1);
            bw.Write((ushort)2);
            Align4(ms, bw);

            // VertexData (2018+: m_VertexCount, m_Channels[14], m_DataSize)
            bw.Write(3u);
            bw.Write(14);
            // Channel 0: Position float3 at stream 0 offset 0
            bw.Write((byte)0); bw.Write((byte)0); bw.Write((byte)0); bw.Write((byte)3);
            for (int c = 1; c < 14; c++)
            {
                bw.Write((byte)0); bw.Write((byte)0); bw.Write((byte)0); bw.Write((byte)0);
            }
            bw.Write(36); // 3 vertices * 12 bytes
            bw.Write(0f); bw.Write(0f); bw.Write(0f);
            bw.Write(1f); bw.Write(0f); bw.Write(0f);
            bw.Write(0f); bw.Write(1f); bw.Write(0f);
            Align4(ms, bw);

            // CompressedMesh (5.0+: 10 packed vectors + m_UVInfo)
            WriteEmptyPackedFloat(bw); // m_Vertices
            WriteEmptyPackedFloat(bw); // m_UV
            WriteEmptyPackedFloat(bw); // m_Normals
            WriteEmptyPackedFloat(bw); // m_Tangents
            WriteEmptyPackedInt(bw);   // m_Weights
            WriteEmptyPackedInt(bw);   // m_NormalSigns
            WriteEmptyPackedInt(bw);   // m_TangentSigns
            WriteEmptyPackedFloat(bw); // m_FloatColors
            WriteEmptyPackedInt(bw);   // m_BoneIndices
            WriteEmptyPackedInt(bw);   // m_Triangles
            bw.Write(0u);              // m_UVInfo

            WriteAABB(bw, 0.5f, 0.5f, 0f, 0.5f, 0.5f, 0f); // m_LocalAABB

            if (!isSharedTrees)
            {
                bw.Write(0); // m_MeshUsageFlags
            }

            bw.Write(30); // m_CookingOptions (2022.1+)
            if (isSharedTrees)
            {
                bw.Write(true); // m_PreBakeConvexCollisionMesh
                bw.Write(true); // m_PreBakeTriangleCollisionMesh
                Align4(ms, bw);
            }

            bw.Write(0); Align4(ms, bw); // m_BakedConvexCollisionMesh
            bw.Write(0); Align4(ms, bw); // m_BakedTriangleCollisionMesh
            bw.Write(1f); bw.Write(1f);  // m_MeshMetrics[0..1]
            Align4(ms, bw);

            // m_StreamData (2020+)
            bw.Write(0L);
            bw.Write(0u);
            WriteAlignedString(bw, string.Empty);

            if (isTuanjie)
            {
                bw.Write(true); // m_GenerateGeometryBuffer
                bw.Write(true); // m_HasVirtualGeometryMesh
                Align4(ms, bw);
            }

            if (is6000Plus)
            {
                bw.Write(1.5f);   // m_LodSlope
                bw.Write(-0.25f); // m_LodBias
                Align4(ms, bw);
                bw.Write(2);      // m_NumLevels
                Align4(ms, bw);
                bw.Write(1);      // 1 submesh
                bw.Write(1);      // 1 level
                bw.Write(0u);     // m_IndexStart
                bw.Write(3u);     // m_IndexCount
                Align4(ms, bw);
                Align4(ms, bw);
            }

            bw.Flush();
            return ms.ToArray();
        }

        private static byte[] BuildSyntheticTexture2DPayload(
            string name,
            int width,
            int height,
            byte[] rgbaBytes,
            bool isTuanjie,
            int[]? tuanjieStreamingFormats,
            int tuanjieOrigWidth,
            int tuanjieOrigHeight,
            byte[] tuanjieOrigGuid)
        {
            using var ms = new MemoryStream();
            using var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);

            WriteAlignedString(bw, name);
            if (isTuanjie)
            {
                bw.Write(0);     // m_ForcedFallbackFormat (2022.3)
                bw.Write(false); // m_DownscaleFallback
            }
            bw.Write(false); // m_IsAlphaChannelOptional
            Align4(ms, bw);

            bw.Write(width);
            bw.Write(height);
            bw.Write(rgbaBytes.Length); // m_CompleteImageSize
            bw.Write(0);                // m_MipsStripped

            if (isTuanjie)
            {
                bw.Write(new byte[32]); // GUID + Hash128
                int[] formats = tuanjieStreamingFormats ?? Array.Empty<int>();
                bw.Write(formats.Length);
                foreach (int f in formats) bw.Write(f);
            }

            bw.Write((int)TextureFormat.RGBA32);
            bw.Write(1);     // m_MipCount
            bw.Write(true);  // m_IsReadable
            bw.Write(false); // m_IsPreProcessed
            bw.Write(false); // m_IgnoreMipmapLimit
            Align4(ms, bw);
            WriteAlignedString(bw, "DefaultGroup"); // m_MipmapLimitGroupName
            bw.Write(false); // m_StreamingMipmaps
            Align4(ms, bw);
            bw.Write(0); // m_StreamingMipmapsPriority
            bw.Write(1); // m_ImageCount
            bw.Write(2); // m_TextureDimension
            // GLTextureSettings
            bw.Write(1); bw.Write(1); bw.Write(0f); bw.Write(0); bw.Write(0); bw.Write(0);
            bw.Write(0); // m_LightmapFormat
            bw.Write(1); // m_ColorSpace
            bw.Write(0); Align4(ms, bw); // m_PlatformBlob
            bw.Write(rgbaBytes.Length);
            bw.Write(rgbaBytes);
            Align4(ms, bw);
            // m_StreamData
            bw.Write(0L);
            bw.Write(0u);
            WriteAlignedString(bw, string.Empty);

            if (isTuanjie)
            {
                bw.Write(tuanjieOrigWidth);
                bw.Write(tuanjieOrigHeight);
                bw.Write(tuanjieOrigGuid);
            }

            bw.Flush();
            return ms.ToArray();
        }

        private static byte[] BuildSyntheticAnimationClipPayload(
            string name,
            bool isTuanjie,
            bool has60005BindingMetaData,
            bool isSharedTrees,
            byte[] tuanjieAclTracks)
        {
            using var ms = new MemoryStream();
            using var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);

            WriteAlignedString(bw, name);
            bw.Write(false); // m_Legacy
            bw.Write(false); // m_Compressed
            bw.Write(true);  // m_UseHighQualityCurve
            Align4(ms, bw);

            bw.Write(0); // m_RotationCurves
            bw.Write(0); // m_CompressedRotationCurves

            if (isTuanjie)
            {
                bw.Write(0); // m_FloatCurves
                bw.Write(0); // m_PPtrCurves
                bw.Write(60f); // m_SampleRate
                bw.Write(0);   // m_WrapMode
                WriteAABB(bw, 0f, 0f, 0f, 1f, 1f, 1f);
                bw.Write(0); // m_EulerCurves
                bw.Write(0); // m_PositionCurves
                bw.Write(0); // m_ScaleCurves
            }
            else
            {
                bw.Write(0); // m_EulerCurves
                bw.Write(0); // m_PositionCurves
                bw.Write(0); // m_ScaleCurves
                bw.Write(0); // m_FloatCurves
                bw.Write(0); // m_PPtrCurves
                if (isSharedTrees)
                {
                    bw.Write(1); // 1 DiscreteCurve
                    bw.Write(1); bw.Write(0.5f); bw.Write(7); // 1 key
                    WriteAlignedString(bw, "m_Mode");
                    WriteAlignedString(bw, "Root");
                    bw.Write((int)ClassIDType.Transform);
                    WritePPtr(bw, 0, 0L);
                    bw.Write(0); // flags
                }
                bw.Write(60f); // m_SampleRate
                bw.Write(0);   // m_WrapMode
                WriteAABB(bw, 0f, 0f, 0f, 1f, 1f, 1f);
            }

            if (isSharedTrees)
            {
                byte[] blobPayload = BuildMinimalUnity7MuscleClipBlob(stopTime: 1.5f);
                bw.Write((uint)blobPayload.Length); // m_MuscleClipSize
                bw.Write(32 + blobPayload.Length);  // m_MuscleClipBlob byte length
                bw.Write(0L);
                bw.Write((uint)blobPayload.Length);
                bw.Write(new byte[20]);
                bw.Write(blobPayload);
                Align4(ms, bw);
            }
            else
            {
                bw.Write(0u); // m_MuscleClipSize
                WriteClipMuscleConstant(ms, bw, isTuanjie, tuanjieAclTracks);
            }

            if (isTuanjie)
            {
                bw.Write(0L);
                bw.Write(0u);
                WriteAlignedString(bw, string.Empty);
            }

            // m_ClipBindingConstant (1 GenericBinding)
            bw.Write(1);
            bw.Write(12345u); // path
            bw.Write(1u);     // attribute
            WritePPtr(bw, 0, 0L);
            bw.Write((int)ClassIDType.Transform);
            bw.Write((byte)0); // customType
            bw.Write((byte)0); // isPPtrCurve
            bw.Write((byte)0); // isIntCurve
            bw.Write((byte)0); // isSerializeReferenceCurve
            if (has60005BindingMetaData)
            {
                bw.Write((ushort)0x0321); // metaData
            }
            Align4(ms, bw);
            bw.Write(0); // pptrCurveMapping

            bw.Write(false); // m_HasGenericRootTransform
            bw.Write(false); // m_HasMotionFloatCurves
            Align4(ms, bw);
            bw.Write(0); // m_Events
            Align4(ms, bw);

            if (isTuanjie)
            {
                bw.Write(1); // 1 TuanjieAnimationInterval
                WriteAlignedString(bw, "warp_window");
                bw.Write(0.25f); // startTime
                bw.Write(0.75f); // endTime
                bw.Write(1);     // motionWarpModifierType
                WriteVec3(bw, 1f, 2f, 3f); // positionOffset
                WriteVec3(bw, 0f, 90f, 0f); // rotationOffset
                bw.Write(1f); // scale
                bw.Write(2f); bw.Write(0.1f); bw.Write(180f); // speedRatio, softStopRadius, maxWarpRotSpeed
                bw.Write(0); bw.Write(0); // rotationType, rotationStepType
                bw.Write(true); bw.Write(true); bw.Write(false); bw.Write(false); // warpPosition + XYZ
                bw.Write(true); bw.Write(false); bw.Write(false); bw.Write(true); // warpRotation + XYZ
                Align4(ms, bw);
            }

            bw.Flush();
            return ms.ToArray();
        }

        private static void WriteClipMuscleConstant(MemoryStream ms, BinaryWriter bw, bool isTuanjie, byte[] tuanjieAclTracks)
        {
            // HumanPose m_DeltaPose
            WriteXForm(bw);             // m_RootX
            WriteVec3(bw, 0f, 0f, 0f);  // m_LookAtPosition
            WriteVec4(bw, 0f, 0f, 0f, 0f); // m_LookAtWeight
            bw.Write(0);                // m_GoalArray
            WriteHandPose(bw);          // m_LeftHandPose
            WriteHandPose(bw);          // m_RightHandPose
            bw.Write(0);                // m_DoFArray
            bw.Write(0);                // m_TDoFArray

            WriteXForm(bw); // m_StartX
            WriteXForm(bw); // m_StopX
            WriteXForm(bw); // m_LeftFootStartX
            WriteXForm(bw); // m_RightFootStartX
            WriteVec3(bw, 0f, 0f, 0f); // m_AverageSpeed

            // Clip m_Clip
            bw.Write(0); // StreamedClip.data
            if (isTuanjie)
            {
                bw.Write((ushort)0); // curveCount
                bw.Write((ushort)3); // discreteCurveCount
            }
            else
            {
                bw.Write(0u);
            }
            // DenseClip
            bw.Write(0); bw.Write(0u); bw.Write(60f); bw.Write(0f); bw.Write(0);
            // ConstantClip
            bw.Write(0);
            if (isTuanjie)
            {
                // Tuanjie ACLClip
                bw.Write(2u);   // m_FrameCount
                bw.Write(1u);   // m_BoneCount
                bw.Write(60f);  // m_SampleRate
                bw.Write(1u);   // m_CurveCount
                bw.Write(0f);   // m_BeginTime
                bw.Write(tuanjieAclTracks.Length);
                bw.Write(tuanjieAclTracks);
                Align4(ms, bw);
                bw.Write(0);    // m_ACLDecoderMap
                bw.Write(false); // m_UseACLFastSampleMode
                Align4(ms, bw);
            }

            bw.Write(0f);   // m_StartTime
            bw.Write(1f);   // m_StopTime
            bw.Write(0f);   // m_OrientationOffsetY
            bw.Write(0f);   // m_Level
            bw.Write(0f);   // m_CycleOffset
            bw.Write(0f);   // m_AverageAngularSpeed
            bw.Write(0);    // m_IndexArray
            bw.Write(0);    // m_ValueArrayDelta
            bw.Write(0);    // m_ValueArrayReferencePose

            bw.Write(false); // m_Mirror
            if (isTuanjie) bw.Write(true); // m_LockToRoot
            bw.Write(false); // m_LoopTime
            bw.Write(false); // m_LoopBlend
            bw.Write(false); // m_LoopBlendOrientation
            bw.Write(false); // m_LoopBlendPositionY
            bw.Write(false); // m_LoopBlendPositionXZ
            bw.Write(false); // m_StartAtOrigin
            bw.Write(false); // m_KeepOriginalOrientation
            bw.Write(false); // m_KeepOriginalPositionY
            bw.Write(false); // m_KeepOriginalPositionXZ
            bw.Write(false); // m_HeightFromFeet
            if (isTuanjie)
            {
                bw.Write(2); // m_AdditiveType
                bw.Write(1); // m_BasePoseType
            }
            Align4(ms, bw);
        }

        private static byte[] BuildMinimalUnity7MuscleClipBlob(float stopTime)
        {
            using var ms = new MemoryStream();
            using var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);

            // HumanPose (MuscleClipBlobReader layout: XForm=48B, LookAtPos=16B, LookAtWeight=16B, 4x HumanGoal=4*80B=320B,
            // LeftHandPose=48+80+16=144B, RightHandPose=144B, 55 floats=220B + align16 -> 224B, 21x Vec4=336B)
            void WriteBlobXForm() => bw.Write(new byte[48]);
            void WriteBlobHumanGoal()
            {
                WriteBlobXForm();
                bw.Write(0f); bw.Write(0f);
                AlignN(ms, bw, 16);
                bw.Write(new byte[16]); // HintT
                bw.Write(0f);           // HintWeightT
                AlignN(ms, bw, 16);
            }
            void WriteBlobHandPose()
            {
                WriteBlobXForm();
                bw.Write(new byte[20 * 4]); // 20 floats
                bw.Write(new byte[16]);     // 4 floats
            }

            WriteBlobXForm();
            bw.Write(new byte[16]); // LookAtPos
            bw.Write(new byte[16]); // LookAtWeight
            for (int i = 0; i < 4; i++) WriteBlobHumanGoal();
            WriteBlobHandPose();
            WriteBlobHandPose();
            bw.Write(new byte[55 * 4]);
            AlignN(ms, bw, 16);
            bw.Write(new byte[21 * 16]);

            WriteBlobXForm(); // m_StartX
            WriteBlobXForm(); // m_StopX
            WriteBlobXForm(); // m_LeftFootStartX
            WriteBlobXForm(); // m_RightFootStartX
            bw.Write(new byte[16]); // m_AverageSpeed

            long clipOffsetPos = ms.Position;
            bw.Write(0L); // relative offset to Clip (patched below)
            bw.Write(0f);       // m_StartTime
            bw.Write(stopTime); // m_StopTime
            bw.Write(0f); bw.Write(0f); bw.Write(0f); bw.Write(0f);
            bw.Write(new byte[200 * 4]); // m_IndexArray[200]
            // m_ValueArrayDelta (empty relative array: count=0, align8, offset=0)
            bw.Write(0); AlignN(ms, bw, 8); bw.Write(0L);
            // m_ValueArrayReferencePose (empty relative array)
            bw.Write(0); AlignN(ms, bw, 8); bw.Write(0L);
            bw.Write(new byte[11]); // 11 bools
            AlignN(ms, bw, 16);

            // Write Clip at current position (72+ bytes)
            long clipPos = ms.Position;
            // StreamedClip: empty relative array + curveCount(u16) + discreteCurveCount(u16) + align8
            bw.Write(0); AlignN(ms, bw, 8); bw.Write(0L);
            bw.Write((ushort)0); bw.Write((ushort)0);
            AlignN(ms, bw, 8);
            // DenseClip: frameCount, curveCount, sampleRate, beginTime, empty relative array
            bw.Write(0); bw.Write(0u); bw.Write(60f); bw.Write(0f);
            bw.Write(0); AlignN(ms, bw, 8); bw.Write(0L);
            // ConstantClip: empty relative array
            bw.Write(0); AlignN(ms, bw, 8); bw.Write(0L);
            // Pad to ensure >= 72 bytes from clipPos
            while (ms.Position - clipPos < 72) bw.Write((byte)0);

            bw.Flush();
            byte[] bytes = ms.ToArray();
            BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan((int)clipOffsetPos, 8), clipPos - clipOffsetPos);
            return bytes;
        }

        private static byte[] BuildValidSingleSegmentScalarAclPayload(int numTracks, int numSamples, float[] samples)
        {
            using var ms = new MemoryStream();
            using var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
            bw.Write(new byte[56]); // 32B header + 24B scalar sub-header
            int animOffset = (int)ms.Position;
            foreach (float s in samples) bw.Write(s);
            Align4(ms, bw);
            bw.Flush();

            byte[] payload = ms.ToArray();
            BinaryPrimitives.WriteUInt32LittleEndian(payload.AsSpan(0, 4), (uint)payload.Length);
            BinaryPrimitives.WriteUInt32LittleEndian(payload.AsSpan(8, 4), TuanjieAclClipDecoder.TuanjieAclTracksTagV2);
            BinaryPrimitives.WriteUInt16LittleEndian(payload.AsSpan(12, 2), 21);
            payload[14] = 0; // UniformlySampled
            payload[15] = TuanjieAclClipDecoder.TrackTypeFloat1f;
            BinaryPrimitives.WriteUInt32LittleEndian(payload.AsSpan(16, 4), (uint)numTracks);
            BinaryPrimitives.WriteUInt32LittleEndian(payload.AsSpan(20, 4), (uint)numSamples);
            BinaryPrimitives.WriteSingleLittleEndian(payload.AsSpan(24, 4), 60f);
            BinaryPrimitives.WriteUInt32LittleEndian(payload.AsSpan(32, 4), 1u); // num_segments
            payload[36] = 0; // Full32
            BinaryPrimitives.WriteUInt32LittleEndian(payload.AsSpan(52, 4), (uint)animOffset);
            return payload;
        }

        private static byte[] BuildSyntheticVgPageSingleCluster(float[] positions, byte[] indices)
        {
            using var ms = new MemoryStream();
            using var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
            bw.Write(TuanjieVirtualGeometryDecoder.ClusterPageMagic);
            bw.Write(1u); // version
            bw.Write(1u); // clusterCount
            bw.Write(0u); // reserved

            bw.Write((uint)(positions.Length / 3));
            bw.Write((uint)(indices.Length / 3));
            bw.Write((ushort)0); // materialIndex
            bw.Write((ushort)0); // lodLevel
            bw.Write(TuanjieVirtualGeometryDecoder.PositionEncodingFloat32);
            bw.Write(TuanjieVirtualGeometryDecoder.NormalEncodingNone);
            bw.Write(TuanjieVirtualGeometryDecoder.UvEncodingNone);
            bw.Write(TuanjieVirtualGeometryDecoder.IndexEncodingUInt8);
            WriteVec3(bw, 0f, 0f, 0f);
            WriteVec3(bw, 1f, 1f, 1f);
            bw.Write(0u);

            foreach (float p in positions) bw.Write(p);
            bw.Write(indices);
            Align4(ms, bw);
            bw.Flush();
            return ms.ToArray();
        }

        private static void WritePPtr(BinaryWriter bw, int fileId, long pathId)
        {
            bw.Write(fileId);
            bw.Write(pathId);
        }

        private static void WriteVec3(BinaryWriter bw, float x, float y, float z)
        {
            bw.Write(x); bw.Write(y); bw.Write(z);
        }

        private static void WriteVec4(BinaryWriter bw, float x, float y, float z, float w)
        {
            bw.Write(x); bw.Write(y); bw.Write(z); bw.Write(w);
        }

        private static void WriteAABB(BinaryWriter bw, float cx, float cy, float cz, float ex, float ey, float ez)
        {
            WriteVec3(bw, cx, cy, cz);
            WriteVec3(bw, ex, ey, ez);
        }

        private static void WriteXForm(BinaryWriter bw)
        {
            WriteVec3(bw, 0f, 0f, 0f);
            WriteVec4(bw, 0f, 0f, 0f, 1f);
            WriteVec3(bw, 1f, 1f, 1f);
        }

        private static void WriteHandPose(BinaryWriter bw)
        {
            WriteXForm(bw);
            bw.Write(0); // m_DoFArray
            bw.Write(0f); bw.Write(0f); bw.Write(0f); bw.Write(0f);
        }

        private static void WriteEmptyPackedFloat(BinaryWriter bw)
        {
            bw.Write(0u); // m_NumItems
            bw.Write(0f); // m_Range
            bw.Write(0f); // m_Start
            bw.Write(0);  // m_Data len
            bw.Write((byte)0); bw.Write((byte)0); bw.Write((byte)0); bw.Write((byte)0); // m_BitSize + align
        }

        private static void WriteEmptyPackedInt(BinaryWriter bw)
        {
            bw.Write(0u); // m_NumItems
            bw.Write(0);  // m_Data len
            bw.Write((byte)0); bw.Write((byte)0); bw.Write((byte)0); bw.Write((byte)0); // m_BitSize + align
        }

        private static void WriteAlignedString(BinaryWriter bw, string value)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(value);
            bw.Write(bytes.Length);
            bw.Write(bytes);
            int pad = (4 - bytes.Length % 4) % 4;
            for (int i = 0; i < pad; i++) bw.Write((byte)0);
        }

        private static void Align4(MemoryStream ms, BinaryWriter bw) => AlignN(ms, bw, 4);

        private static void AlignN(MemoryStream ms, BinaryWriter bw, int align)
        {
            while (ms.Position % align != 0) bw.Write((byte)0);
        }
    }
}

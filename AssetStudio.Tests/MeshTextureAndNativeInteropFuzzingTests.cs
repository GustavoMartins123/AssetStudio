#nullable enable
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using Texture2DDecoder;
using Xunit;

namespace AssetStudio.Tests
{
    public sealed class MeshTextureAndNativeInteropFuzzingTests
    {
        private const long MaxFuzzIterationAllocationBytes = 16L * 1024 * 1024;
        private const long MaxStrictBombAllocationBytes = 4L * 1024 * 1024;

        // =========================================================================
        // 1. Mesh / VertexData / CompressedMesh / SubMesh / BlendShapes Fuzzing
        // =========================================================================

        [Fact]
        public void Mesh_SeededMutationAndTruncationSweep_RealFixturesAndSyntheticVersions_NeverCrashesOrOverAllocates()
        {
            var seeds = new List<MeshSeed>();

            // Extract real Mesh binary payloads from committed Unity fixture bundles
            string[] fixtureRelPaths =
            {
                "2019.4/fixture/StandaloneWindows64/lz4/fixture",
                "2022.3/fixture/StandaloneWindows64/lz4/fixture",
                "6000.5/fixture/StandaloneWindows64/lz4/fixture",
                "7000.0.0a22/fixture/StandaloneWindows64/lz4/fixture",
            };

            foreach (string relPath in fixtureRelPaths)
            {
                seeds.AddRange(ExtractRealFixtureObjects(relPath, ClassIDType.Mesh, maxCount: 2));
            }

            Assert.NotEmpty(seeds);

            // Add clean synthetic binary Mesh payloads covering legacy, modern, compressed, blendshape, LOD, and Tuanjie paths
            seeds.Add(new MeshSeed("synth_u25_legacy", "2.5.0f1", BuildTarget.StandaloneWindows64, SerializedFileFormatVersion.RefactorTypeData, BuildSyntheticMeshUnity25()));
            seeds.Add(new MeshSeed("synth_u34_compressed", "3.4.2f1", BuildTarget.StandaloneWindows64, SerializedFileFormatVersion.RefactorTypeData, BuildSyntheticMeshUnity34()));
            seeds.Add(new MeshSeed("synth_u45_blend_compressed", "4.5.5f1", BuildTarget.StandaloneWindows64, SerializedFileFormatVersion.RefactorTypeData, BuildSyntheticMeshUnity45()));
            seeds.Add(new MeshSeed("synth_u56_streams", "5.6.7f1", BuildTarget.StandaloneWindows64, SerializedFileFormatVersion.RefactorTypeData, BuildSyntheticMeshUnity56()));
            seeds.Add(new MeshSeed("synth_u2019_varweights_topologies", "2019.4.40f1", BuildTarget.StandaloneWindows64, SerializedFileFormatVersion.RefactorTypeData, BuildSyntheticMeshUnity2019(includeVariableWeights: true)));
            seeds.Add(new MeshSeed("synth_u6000_2_lod", "6000.2.0f1", BuildTarget.StandaloneWindows64, SerializedFileFormatVersion.RefactorTypeData, BuildSyntheticMeshUnity6000_2()));
            seeds.Add(new MeshSeed("synth_tuanjie_extra", "2022.3.62t19", BuildTarget.StandaloneWindows64, SerializedFileFormatVersion.RefactorTypeData, BuildSyntheticMeshTuanjie()));

            // Verify every unmutated seed parses cleanly before mutating
            foreach (var seed in seeds)
            {
                var sf = CreateMinimalSerializedFile(seed.UnityVersion, seed.Platform, seed.FileFormatVersion);
                using var ms = new MemoryStream(seed.Payload, writable: false);
                using var endian = new EndianBinaryReader(ms, EndianType.LittleEndian);
                var objInfo = CreateObjectInfo(1L, seed.Payload.Length, ClassIDType.Mesh);
                using var objReader = new ObjectReader(endian, sf, objInfo);
                var mesh = new Mesh(objReader);
                mesh.EnsureProcessed();
                Assert.True(mesh.m_VertexCount >= 0, $"Seed '{seed.Label}' produced negative vertex count {mesh.m_VertexCount}.");
            }

            var rng = new SeededRng(0x51A7_E501UL);
            int totalIterations = 0;

            foreach (var seed in seeds)
            {
                var sf = CreateMinimalSerializedFile(seed.UnityVersion, seed.Platform, seed.FileFormatVersion);

                // Truncation sweep
                for (int t = 0; t < 16; t++)
                {
                    int cutLen = t < 8
                        ? Math.Min(seed.Payload.Length - 1, 1 + t * Math.Max(1, seed.Payload.Length / 16))
                        : rng.NextInt(0, seed.Payload.Length);
                    byte[] truncated = seed.Payload.AsSpan(0, cutLen).ToArray();
                    ExerciseMeshPayload(sf, truncated, $"{seed.Label}:trunc#{t}(len={cutLen})");
                    totalIterations++;
                }

                // Seeded byte/bit/int32 mutation sweep
                for (int m = 0; m < 44; m++)
                {
                    byte[] mutated = MutateBuffer(seed.Payload, rng);
                    ExerciseMeshPayload(sf, mutated, $"{seed.Label}:mut#{m}");
                    totalIterations++;
                }
            }

            Assert.True(totalIterations >= 600, $"Expected >= 600 mesh fuzz iterations, ran {totalIterations}.");
        }

        [Fact]
        public void Mesh_TargetedOomOverflowAndOobBombs_RejectBeforeAllocatingLargeBuffers()
        {
            var bombs = new List<(string Name, string Version, byte[] Payload)>
            {
                ("u25_index_buffer_2gb_bomb", "2.5.0f1", BuildSyntheticMeshUnity25(overrideIndexBufferSize: 0x7FFFFFFE)),
                ("u25_index_buffer_negative", "2.5.0f1", BuildSyntheticMeshUnity25(overrideIndexBufferSize: -128)),
                ("u25_tangent_space_overflow", "2.5.0f1", BuildSyntheticMeshUnity25(overrideTangentSpaceSize: 0x40000000)),
                ("u25_colors_overflow", "2.5.0f1", BuildSyntheticMeshUnity25(overrideColorsSize: 0x40000000)),
                ("u25_collision_triangles_overflow", "2.5.0f1", BuildSyntheticMeshUnity25(overrideCollisionTrianglesSize: 0x40000000)),
                ("u34_vertex_count_overflow", "3.4.2f1", BuildSyntheticMeshUnity34(overrideVertexCount: 0x40000000)),
                ("u34_uv0_count_overflow", "3.4.2f1", BuildSyntheticMeshUnity34(overrideUv0Count: 0x50000000)),
                ("u2019_index_buffer_2gb_bomb", "2019.4.40f1", BuildSyntheticMeshUnity2019(overrideIndexBufferSize: 0x7FFFFFFE)),
                ("u2019_index_buffer_negative", "2019.4.40f1", BuildSyntheticMeshUnity2019(overrideIndexBufferSize: -64)),
                ("u2019_vertex_count_500m_tiny_data", "2019.4.40f1", BuildSyntheticMeshUnity2019(overrideVertexCount: 500_000_000u)),
                ("u2019_vertex_count_uint_highbit", "2019.4.40f1", BuildSyntheticMeshUnity2019(overrideVertexCount: 0x90000000u)),
                ("u2019_invalid_channel_format_255", "2019.4.40f1", BuildSyntheticMeshUnity2019(overrideChannel0Format: 255)),
                ("u2019_varweights_500m_oom_bomb", "2019.4.40f1", BuildSyntheticMeshUnity2019(includeVariableWeights: true, overrideVarWeightStart: 0u, overrideVarWeightCount: 500_000_000)),
                ("u2019_varweights_uint32_wraparound", "2019.4.40f1", BuildSyntheticMeshUnity2019(includeVariableWeights: true, overrideVarWeightStart: uint.MaxValue - 1u, overrideVarWeightCount: 4)),
                ("u2019_submesh_uintmax_indexcount", "2019.4.40f1", BuildSyntheticMeshUnity2019(overrideSubMeshIndexCount: uint.MaxValue)),
                ("u2019_submesh_oob_firstbyte", "2019.4.40f1", BuildSyntheticMeshUnity2019(overrideSubMeshFirstByte: 0xFFFFFF00u, overrideSubMeshIndexCount: 3u)),
                ("u2019_submesh_strip_oob", "2019.4.40f1", BuildSyntheticMeshUnity2019(overrideSubMeshTopology: GfxPrimitiveType.TriangleStrip, overrideSubMeshIndexCount: 5000u)),
                ("u2019_submesh_quad_oob", "2019.4.40f1", BuildSyntheticMeshUnity2019(overrideSubMeshTopology: GfxPrimitiveType.Quads, overrideSubMeshIndexCount: 5000u)),
                ("u45_zero_stride_500m_vertices", "4.5.5f1", BuildSyntheticMeshUnity45(overrideVertexCount: 500_000_000u, overrideStreamStride: 0u)),
                ("u45_oob_channel_stream_index", "4.5.5f1", BuildSyntheticMeshUnity45(overrideChannelStream: 200)),
                ("u45_compressed_bindposes_oom_bomb", "4.5.5f1", BuildSyntheticMeshUnity45(overrideCompressedBindPosesNumItems: 0x7FFFFFF0u)),
                ("u45_compressed_normals_short_signs", "4.5.5f1", BuildSyntheticMeshUnity45(triggerShortNormalSigns: true)),
                ("u45_compressed_tangents_short_signs", "4.5.5f1", BuildSyntheticMeshUnity45(triggerShortTangentSigns: true)),
                ("u45_compressed_weights_short_boneindices", "4.5.5f1", BuildSyntheticMeshUnity45(triggerShortBoneIndices: true)),
                ("u45_compressed_colors_numitems_overflow", "4.5.5f1", BuildSyntheticMeshUnity45(overrideCompressedColorsNumItems: 0x50000000u)),
                ("u45_compressed_weights_unbacked_500m_skin", "4.5.5f1", BuildSyntheticMeshUnity45(triggerUnbackedSkinBomb: true)),
                ("tuanjie_truncated_extra_data", "2022.3.62t19", BuildSyntheticMeshTuanjie(truncateInExtraData: true)),
                ("tuanjie_huge_facet_count", "2022.3.62t19", BuildSyntheticMeshTuanjie(overrideFacetCount: 100_000_000)),
            };

            // Warm up Mesh / SerializedFile types before measuring strict allocation deltas
            {
                var warmSf = CreateMinimalSerializedFile("2019.4.40f1", BuildTarget.StandaloneWindows64, SerializedFileFormatVersion.RefactorTypeData);
                byte[] warmBytes = BuildSyntheticMeshUnity2019();
                ExerciseMeshPayload(warmSf, warmBytes, "warmup");
            }

            foreach (var (name, version, payload) in bombs)
            {
                var sf = CreateMinimalSerializedFile(version, BuildTarget.StandaloneWindows64, SerializedFileFormatVersion.RefactorTypeData);
                long allocBefore = GC.GetTotalAllocatedBytes(precise: true);
                Exception? caught = null;
                try
                {
                    using var ms = new MemoryStream(payload, writable: false);
                    using var endian = new EndianBinaryReader(ms, EndianType.LittleEndian);
                    var objInfo = CreateObjectInfo(10L, payload.Length, ClassIDType.Mesh);
                    using var objReader = new ObjectReader(endian, sf, objInfo);
                    var mesh = new Mesh(objReader);
                    mesh.EnsureProcessed();
                }
                catch (Exception ex)
                {
                    caught = ex;
                }
                long allocDelta = GC.GetTotalAllocatedBytes(precise: true) - allocBefore;

                Assert.NotNull(caught);
                AssertControlledParserException(caught!, name);
                Assert.True(
                    allocDelta < MaxStrictBombAllocationBytes,
                    $"Mesh bomb '{name}' allocated {allocDelta:N0} bytes (budget {MaxStrictBombAllocationBytes:N0}).");
            }

            // Also test >32 channels in VertexData (must NOT throw ArgumentOutOfRangeException from BitArray.Get(32+))
            {
                var sf = CreateMinimalSerializedFile("2019.4.40f1", BuildTarget.StandaloneWindows64, SerializedFileFormatVersion.RefactorTypeData);
                byte[] payload = BuildSyntheticMeshUnity2019(extraChannelCount: 40);
                using var ms = new MemoryStream(payload, writable: false);
                using var endian = new EndianBinaryReader(ms, EndianType.LittleEndian);
                var objInfo = CreateObjectInfo(11L, payload.Length, ClassIDType.Mesh);
                using var objReader = new ObjectReader(endian, sf, objInfo);
                var mesh = new Mesh(objReader);
                mesh.EnsureProcessed();
                Assert.Equal(3, mesh.m_VertexCount);
            }

            // Also test non-multiple-of-3 triangle SubMesh indexCount (must NOT throw IndexOutOfRangeException)
            {
                var sf = CreateMinimalSerializedFile("2019.4.40f1", BuildTarget.StandaloneWindows64, SerializedFileFormatVersion.RefactorTypeData);
                byte[] payload = BuildSyntheticMeshUnity2019(overrideIndexCountExact: 5, overrideSubMeshIndexCount: 5u);
                using var ms = new MemoryStream(payload, writable: false);
                using var endian = new EndianBinaryReader(ms, EndianType.LittleEndian);
                var objInfo = CreateObjectInfo(12L, payload.Length, ClassIDType.Mesh);
                using var objReader = new ObjectReader(endian, sf, objInfo);
                var mesh = new Mesh(objReader);
                mesh.EnsureProcessed();
                Assert.Equal(3, mesh.m_Indices.Count);
            }
        }

        [Fact]
        public void MeshHelper_StridedAndFormatConversionEdgeCases_ValidateBoundsBeforeAllocation()
        {
            byte[] smallBuf = new byte[32];
            for (int i = 0; i < smallBuf.Length; i++) smallBuf[i] = (byte)(i * 13 + 5);

            // Invalid parameters & OOM bombs must fail with InvalidDataException without large allocations
            var invalidFloatCalls = new (string Label, Action Call)[]
            {
                ("null_data", () => MeshHelper.ReadStridedFloatArray(null!, 1, 0, 12, 3, MeshHelper.VertexFormat.Float, false)),
                ("neg_vertices", () => MeshHelper.ReadStridedFloatArray(smallBuf, -1, 0, 12, 3, MeshHelper.VertexFormat.Float, false)),
                ("neg_offset", () => MeshHelper.ReadStridedFloatArray(smallBuf, 1, -4, 12, 3, MeshHelper.VertexFormat.Float, false)),
                ("neg_stride", () => MeshHelper.ReadStridedFloatArray(smallBuf, 2, 0, -12, 3, MeshHelper.VertexFormat.Float, false)),
                ("neg_dim", () => MeshHelper.ReadStridedFloatArray(smallBuf, 1, 0, 12, -1, MeshHelper.VertexFormat.Float, false)),
                ("zero_stride_oom", () => MeshHelper.ReadStridedFloatArray(smallBuf, 500_000_000, 0, 0, 3, MeshHelper.VertexFormat.Float, false)),
                ("huge_vertices_oom", () => MeshHelper.ReadStridedFloatArray(smallBuf, 500_000_000, 0, 12, 3, MeshHelper.VertexFormat.Float, false)),
                ("offset_overflow", () => MeshHelper.ReadStridedFloatArray(smallBuf, 2, int.MaxValue - 4, 12, 3, MeshHelper.VertexFormat.Float, false)),
                ("short_buffer", () => MeshHelper.ReadStridedFloatArray(smallBuf, 3, 0, 12, 3, MeshHelper.VertexFormat.Float, false)),
            };

            foreach (var (label, call) in invalidFloatCalls)
            {
                long allocBefore = GC.GetTotalAllocatedBytes(precise: true);
                Assert.Throws<InvalidDataException>(call);
                long allocDelta = GC.GetTotalAllocatedBytes(precise: true) - allocBefore;
                Assert.True(allocDelta < MaxStrictBombAllocationBytes, $"MeshHelper float '{label}' allocated {allocDelta:N0} bytes.");
            }

            var invalidIntCalls = new (string Label, Action Call)[]
            {
                ("null_data", () => MeshHelper.ReadStridedIntArray(null!, 1, 0, 8, 2, MeshHelper.VertexFormat.UInt32, false)),
                ("zero_stride_oom", () => MeshHelper.ReadStridedIntArray(smallBuf, 500_000_000, 0, 0, 4, MeshHelper.VertexFormat.UInt32, false)),
                ("huge_vertices_oom", () => MeshHelper.ReadStridedIntArray(smallBuf, 500_000_000, 0, 16, 4, MeshHelper.VertexFormat.UInt32, false)),
                ("short_buffer", () => MeshHelper.ReadStridedIntArray(smallBuf, 3, 0, 16, 4, MeshHelper.VertexFormat.UInt32, false)),
            };

            foreach (var (label, call) in invalidIntCalls)
            {
                long allocBefore = GC.GetTotalAllocatedBytes(precise: true);
                Assert.Throws<InvalidDataException>(call);
                long allocDelta = GC.GetTotalAllocatedBytes(precise: true) - allocBefore;
                Assert.True(allocDelta < MaxStrictBombAllocationBytes, $"MeshHelper int '{label}' allocated {allocDelta:N0} bytes.");
            }

            // Zero vertices / zero dimension returns empty cleanly
            Assert.Empty(MeshHelper.ReadStridedFloatArray(smallBuf, 0, 0, 12, 3, MeshHelper.VertexFormat.Float, false));
            Assert.Empty(MeshHelper.ReadStridedIntArray(smallBuf, 1, 0, 12, 0, MeshHelper.VertexFormat.UInt32, false));

            // Null guards on BytesToFloatArray / BytesToIntArray
            Assert.Throws<ArgumentNullException>(() => MeshHelper.BytesToFloatArray(null!, MeshHelper.VertexFormat.Float));
            Assert.Throws<ArgumentNullException>(() => MeshHelper.BytesToIntArray(null!, MeshHelper.VertexFormat.UInt32));

            // Format conversion validation across all Unity version eras
            Assert.Throws<ArgumentOutOfRangeException>(() => MeshHelper.ToVertexFormat(99, new[] { 5, 6, 0, 1 }));
            Assert.Throws<ArgumentOutOfRangeException>(() => MeshHelper.ToVertexFormat(99, new[] { 2018, 4, 0, 1 }));
            Assert.Throws<ArgumentOutOfRangeException>(() => MeshHelper.ToVertexFormat(99, new[] { 2022, 3, 0, 1 }));
            Assert.Throws<ArgumentOutOfRangeException>(() => MeshHelper.ToVertexFormat(-1, new[] { 2022, 3, 0, 1 }));
            Assert.Throws<ArgumentOutOfRangeException>(() => MeshHelper.GetFormatSize((MeshHelper.VertexFormat)99));

            // Valid round-trip across every float & int VertexFormat in both endiannesses
            MeshHelper.VertexFormat[] floatFormats =
            {
                MeshHelper.VertexFormat.Float, MeshHelper.VertexFormat.Float16,
                MeshHelper.VertexFormat.UNorm8, MeshHelper.VertexFormat.SNorm8,
                MeshHelper.VertexFormat.UNorm16, MeshHelper.VertexFormat.SNorm16
            };
            MeshHelper.VertexFormat[] intFormats =
            {
                MeshHelper.VertexFormat.UInt8, MeshHelper.VertexFormat.SInt8,
                MeshHelper.VertexFormat.UInt16, MeshHelper.VertexFormat.SInt16,
                MeshHelper.VertexFormat.UInt32, MeshHelper.VertexFormat.SInt32
            };

            foreach (bool bigEndian in new[] { false, true })
            {
                foreach (var fmt in floatFormats)
                {
                    int stride = (int)MeshHelper.GetFormatSize(fmt) * 2;
                    float[] vals = MeshHelper.ReadStridedFloatArray(smallBuf, 2, 0, stride, 2, fmt, bigEndian);
                    Assert.Equal(4, vals.Length);
                }
                foreach (var fmt in intFormats)
                {
                    int stride = (int)MeshHelper.GetFormatSize(fmt) * 2;
                    int[] vals = MeshHelper.ReadStridedIntArray(smallBuf, 2, 0, stride, 2, fmt, bigEndian);
                    Assert.Equal(4, vals.Length);
                }
            }
        }

        // =========================================================================
        // 2. Texture2D, ObjectReader, ResourceReader, Texture2DConverter & Mipmaps
        // =========================================================================

        [Fact]
        public void Texture2D_SeededMutationTruncationAndReaderBombs_NeverCrashOrOverAllocate()
        {
            var seeds = new List<MeshSeed>();

            string[] fixtureRelPaths =
            {
                "2019.4/fixture/StandaloneWindows64/lz4/fixture",
                "2022.3/fixture/StandaloneWindows64/lz4/fixture",
                "6000.5/fixture/StandaloneWindows64/lz4/fixture",
                "7000.0.0a22/fixture/StandaloneWindows64/lz4/fixture",
            };

            foreach (string relPath in fixtureRelPaths)
            {
                seeds.AddRange(ExtractRealFixtureObjects(relPath, ClassIDType.Texture2D, maxCount: 2));
            }

            Assert.NotEmpty(seeds);

            seeds.Add(new MeshSeed("synth_tex_u56_rgba32", "5.6.7f1", BuildTarget.StandaloneWindows64, SerializedFileFormatVersion.RefactorTypeData, BuildSyntheticTexture2DBytes("5.6.7f1", 4, 4, TextureFormat.RGBA32, new byte[64])));
            seeds.Add(new MeshSeed("synth_tex_u2022_dxt5", "2022.3.40f1", BuildTarget.StandaloneWindows64, SerializedFileFormatVersion.RefactorTypeData, BuildSyntheticTexture2DBytes("2022.3.40f1", 4, 4, TextureFormat.DXT5, new byte[16])));
            seeds.Add(new MeshSeed("synth_tex_tuanjie", "2022.3.62t19", BuildTarget.StandaloneWindows64, SerializedFileFormatVersion.RefactorTypeData, BuildSyntheticTexture2DBytes("2022.3.62t19", 4, 4, TextureFormat.RGBA32, new byte[64], isTuanjie: true)));

            var rng = new SeededRng(0x7E27_002DUL);
            int totalIterations = 0;

            foreach (var seed in seeds)
            {
                var sf = CreateMinimalSerializedFile(seed.UnityVersion, seed.Platform, seed.FileFormatVersion);

                for (int t = 0; t < 14; t++)
                {
                    int cutLen = t < 7
                        ? Math.Min(seed.Payload.Length - 1, 1 + t * Math.Max(1, seed.Payload.Length / 14))
                        : rng.NextInt(0, seed.Payload.Length);
                    ExerciseTexture2DPayload(sf, seed.Payload.AsSpan(0, cutLen).ToArray(), $"{seed.Label}:trunc#{t}");
                    totalIterations++;
                }

                for (int m = 0; m < 36; m++)
                {
                    byte[] mutated = MutateBuffer(seed.Payload, rng);
                    ExerciseTexture2DPayload(sf, mutated, $"{seed.Label}:mut#{m}");
                    totalIterations++;
                }
            }

            Assert.True(totalIterations >= 450, $"Expected >= 450 Texture2D binary fuzz iterations, ran {totalIterations}.");

            // Targeted inline image_data_size = 0x7FFFFFFF bomb on a tiny 160-byte Texture2D object
            {
                var sf = CreateMinimalSerializedFile("2022.3.40f1", BuildTarget.StandaloneWindows64, SerializedFileFormatVersion.RefactorTypeData);
                byte[] bombBytes = BuildSyntheticTexture2DBytes("2022.3.40f1", 8, 8, TextureFormat.DXT5Crunched, new byte[16], overrideImageDataSize: 0x7FFFFFFF);

                long allocBefore = GC.GetTotalAllocatedBytes(precise: true);
                using var ms = new MemoryStream(bombBytes, writable: false);
                using var endian = new EndianBinaryReader(ms, EndianType.LittleEndian);
                var objInfo = CreateObjectInfo(20L, bombBytes.Length, ClassIDType.Texture2D);
                using var objReader = new ObjectReader(endian, sf, objInfo);
                var tex = new Texture2D(objReader);

                Assert.True(tex.image_data.LongSize <= bombBytes.Length, $"Inline image_data_size should be clamped to physically available bytes (got {tex.image_data.LongSize}).");
                var conv = new Texture2DConverter(tex);
                Assert.False(conv.DecodeTexture2D(new byte[8 * 8 * 4]));
                long allocDelta = GC.GetTotalAllocatedBytes(precise: true) - allocBefore;
                Assert.True(allocDelta < MaxStrictBombAllocationBytes, $"Inline Texture2D bomb allocated {allocDelta:N0} bytes.");
            }

            // Targeted external ResourceReader 500 MiB bomb on a 100-byte backing stream
            using (var tinyBacking = new MemoryStream(new byte[100], writable: false))
            using (var tinyReader = new BinaryReader(tinyBacking))
            {
                var hugeClaimReader = new ResourceReader(tinyReader, offset: 0L, size: 500_000_000L);
                Assert.False(hugeClaimReader.TryValidateAvailableRange());

                // 1) ResourceReader.GetDataPooled must reject BEFORE renting 500 MiB
                long allocBefore = GC.GetTotalAllocatedBytes(precise: true);
                Assert.Throws<EndOfStreamException>(() =>
                {
                    using var _ = hugeClaimReader.GetDataPooled();
                });
                long allocDelta = GC.GetTotalAllocatedBytes(precise: true) - allocBefore;
                Assert.True(allocDelta < MaxStrictBombAllocationBytes, $"GetDataPooled bomb allocated {allocDelta:N0} bytes.");

                // 2) Texture2DConverter must reject BEFORE renting 500 MiB from BigArrayPool
                var tex = CreateSyntheticTexture2DObject(16, 16, TextureFormat.DXT5Crunched, hugeClaimReader, new[] { 2022, 3, 40, 1 }, BuildTarget.StandaloneWindows64);
                var conv = new Texture2DConverter(tex);
                allocBefore = GC.GetTotalAllocatedBytes(precise: true);
                Assert.False(conv.DecodeTexture2D(new byte[16 * 16 * 4]));
                allocDelta = GC.GetTotalAllocatedBytes(precise: true) - allocBefore;
                Assert.True(allocDelta < MaxStrictBombAllocationBytes, $"Texture2DConverter external bomb allocated {allocDelta:N0} bytes.");

                // 3) TextureMipmapService.ReadMipRawBytes must reject BEFORE allocating
                var rgbaTex = CreateSyntheticTexture2DObject(1024, 1024, TextureFormat.RGBA32, hugeClaimReader, new[] { 2022, 3, 40, 1 }, BuildTarget.StandaloneWindows64, mipCount: 4);
                allocBefore = GC.GetTotalAllocatedBytes(precise: true);
                Assert.Null(TextureMipmapService.ReadMipRawBytes(rgbaTex, 0, out _));
                allocDelta = GC.GetTotalAllocatedBytes(precise: true) - allocBefore;
                Assert.True(allocDelta < MaxStrictBombAllocationBytes, $"TextureMipmapService bomb allocated {allocDelta:N0} bytes.");

                // 4) ResourceReader offset + size signed overflow & > int.MaxValue size
                var overflowReader = new ResourceReader(tinyReader, offset: long.MaxValue - 10L, size: 100L);
                Assert.False(overflowReader.TryValidateAvailableRange());
                Assert.Throws<EndOfStreamException>(() => overflowReader.GetData());

                var negativeReader = new ResourceReader(tinyReader, offset: -8L, size: 16L);
                Assert.False(negativeReader.TryValidateAvailableRange());
                Assert.Throws<InvalidDataException>(() => negativeReader.GetData());

                var over2GbReader = new ResourceReader(tinyReader, offset: 0L, size: (long)int.MaxValue + 1024L);
                Assert.False(over2GbReader.TryValidateAvailableRange());
                var over2GbTex = CreateSyntheticTexture2DObject(16, 16, TextureFormat.RGBA32, over2GbReader, new[] { 2022, 3, 40, 1 }, BuildTarget.StandaloneWindows64);
                var over2GbConv = new Texture2DConverter(over2GbTex);
                Assert.False(over2GbConv.CanDecode());
                Assert.False(over2GbConv.DecodeTexture2D(new byte[16 * 16 * 4]));
            }

            // Targeted Tuanjie Texture2D bombs (truncated StreamingResourceEntry & huge formatCount)
            {
                var sf = CreateMinimalSerializedFile("2022.3.62t19", BuildTarget.StandaloneWindows64, SerializedFileFormatVersion.RefactorTypeData);
                byte[] truncTuanjie = BuildSyntheticTexture2DBytes("2022.3.62t19", 4, 4, TextureFormat.RGBA32, new byte[64], isTuanjie: true, truncateTuanjieHeader: true);
                Assert.Throws<EndOfStreamException>(() => ParseTexture2D(sf, truncTuanjie));

                byte[] hugeFormatCount = BuildSyntheticTexture2DBytes("2022.3.62t19", 4, 4, TextureFormat.RGBA32, new byte[64], isTuanjie: true, overrideTuanjieFormatCount: 100_000_000);
                var ex = Record.Exception(() => ParseTexture2D(sf, hugeFormatCount));
                Assert.NotNull(ex);
                AssertControlledParserException(ex!, "tuanjie_huge_format_count");
            }

            // ObjectReader negative byteStart & Position < byteStart guards
            {
                var sf = CreateMinimalSerializedFile("2022.3.40f1", BuildTarget.StandaloneWindows64, SerializedFileFormatVersion.RefactorTypeData);
                byte[] buf = new byte[64];
                BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(0, 4), 16);

                using var ms = new MemoryStream(buf, writable: false);
                using var endian = new EndianBinaryReader(ms, EndianType.LittleEndian);
                var badStartInfo = new ObjectInfo
                {
                    m_PathID = 99,
                    byteStart = long.MinValue,
                    byteSize = 32,
                    classID = (int)ClassIDType.Texture2D,
                    typeID = (int)ClassIDType.Texture2D
                };
                using var badReader = new ObjectReader(endian, sf, badStartInfo);
                Assert.Equal(0L, badReader.RemainingBytes);
                Assert.Throws<EndOfStreamException>(() => badReader.Reset());
                Assert.Throws<EndOfStreamException>(() => badReader.ReadBytes(4));
                Assert.Throws<EndOfStreamException>(() => badReader.CheckArrayLength(4, 4));
                Assert.Throws<EndOfStreamException>(() => badReader.ReadAlignedString());

                // Position < byteStart must not wrap RemainingBytes positive
                ms.Position = 0;
                var aheadInfo = new ObjectInfo
                {
                    m_PathID = 100,
                    byteStart = 32,
                    byteSize = 16,
                    classID = (int)ClassIDType.Texture2D,
                    typeID = (int)ClassIDType.Texture2D
                };
                using var aheadReader = new ObjectReader(endian, sf, aheadInfo);
                aheadReader.Position = 0;
                Assert.Equal(0L, aheadReader.RemainingBytes);
                Assert.Throws<EndOfStreamException>(() => aheadReader.ReadBytes(4));
                Assert.Throws<EndOfStreamException>(() => aheadReader.CheckArrayLength(4, 4));
                Assert.Throws<EndOfStreamException>(() => aheadReader.ReadAlignedString());
            }
        }

        [Fact]
        public void Texture2DConverter_AllFormatFamilies_TruncatedAbsurdOverflowCrunchAndSwitch_NeverCrashesOrOverAllocates()
        {
            Assert.True(IsNativeDecoderAvailable(), "Native texture decoder library must be present for converter fuzzing.");

            TextureFormat[] allFormatFamilies =
            {
                // Uncompressed
                TextureFormat.Alpha8, TextureFormat.R8, TextureFormat.RGB24, TextureFormat.BGR24,
                TextureFormat.RGBA32, TextureFormat.ARGB32, TextureFormat.BGRA32, TextureFormat.RGB565,
                TextureFormat.ARGB4444, TextureFormat.RGBA4444, TextureFormat.R16, TextureFormat.RG16,
                TextureFormat.RG32, TextureFormat.RGB48, TextureFormat.RGBA64, TextureFormat.RHalf,
                TextureFormat.RGHalf, TextureFormat.RGBAHalf, TextureFormat.RFloat, TextureFormat.RGFloat,
                TextureFormat.RGBFloat, TextureFormat.RGBAFloat, TextureFormat.ARGBFloat, TextureFormat.YUY2,
                TextureFormat.RGB9e5Float,
                // DXT / BCn
                TextureFormat.DXT1, TextureFormat.DXT3, TextureFormat.DXT5,
                TextureFormat.BC4, TextureFormat.BC5, TextureFormat.BC6H, TextureFormat.BC7,
                // ETC / EAC / ATC
                TextureFormat.ETC_RGB4, TextureFormat.ETC2_RGB, TextureFormat.ETC2_RGBA1, TextureFormat.ETC2_RGBA8,
                TextureFormat.EAC_R, TextureFormat.EAC_R_SIGNED, TextureFormat.EAC_RG, TextureFormat.EAC_RG_SIGNED,
                TextureFormat.ATC_RGB4, TextureFormat.ATC_RGBA8,
                // ASTC
                TextureFormat.ASTC_RGBA_4x4, TextureFormat.ASTC_RGBA_5x5, TextureFormat.ASTC_RGBA_6x6,
                TextureFormat.ASTC_RGBA_8x8, TextureFormat.ASTC_RGBA_10x10, TextureFormat.ASTC_RGBA_12x12,
                TextureFormat.ASTC_HDR_4x4,
                // PVRTC
                TextureFormat.PVRTC_RGB2, TextureFormat.PVRTC_RGBA2, TextureFormat.PVRTC_RGB4, TextureFormat.PVRTC_RGBA4,
                // Crunch & UnityCrunch
                TextureFormat.DXT1Crunched, TextureFormat.DXT5Crunched,
                TextureFormat.ETC_RGB4Crunched, TextureFormat.ETC2_RGBA8Crunched,
            };

            var rng = new SeededRng(0xC047_E572UL);
            (int W, int H)[] edgeDims = { (1, 1), (3, 5), (7, 9), (8, 8), (13, 17), (16, 16) };
            (int W, int H)[] absurdDims =
            {
                (0, 16), (16, 0), (-8, 8), (8, -8), (int.MinValue, 4),
                (int.MaxValue, 2), (2, int.MaxValue), (65536, 65536), (100_000, 100_000)
            };

            int[] unity2022 = { 2022, 3, 40, 1 };
            int[] unity56 = { 5, 6, 7, 1 };
            byte[] tinyNoise = new byte[128];
            rng.NextBytes(tinyNoise);
            int checks = 0;

            foreach (var fmt in allFormatFamilies)
            {
                // 1) Absurd / overflow dimensions must reject cleanly with minimal allocation
                foreach (var (w, h) in absurdDims)
                {
                    long allocBefore = GC.GetTotalAllocatedBytes(precise: true);
                    var tex = CreateSyntheticTexture2DObject(w, h, fmt, new ResourceReader(tinyNoise), unity2022, BuildTarget.StandaloneWindows64);
                    var conv = new Texture2DConverter(tex);
                    Assert.False(conv.CanDecode(), $"Absurd dims {w}x{h} for {fmt} must not report CanDecode=true.");
                    Assert.False(conv.DecodeTexture2D(new byte[64]), $"Absurd dims {w}x{h} for {fmt} must fail DecodeTexture2D.");
                    long allocDelta = GC.GetTotalAllocatedBytes(precise: true) - allocBefore;
                    Assert.True(allocDelta < MaxStrictBombAllocationBytes, $"Absurd {fmt} {w}x{h} allocated {allocDelta:N0} bytes.");
                    checks++;
                }

                // 2) Full, truncated, and non-aligned edge dimensions
                foreach (var (w, h) in edgeDims)
                {
                    long minSize = Texture2DConverter.GetMinimumDataSize(fmt, w, h);
                    int fullLen = minSize > 0 ? (int)minSize : 256;
                    byte[] fullBuf = new byte[fullLen];
                    rng.NextBytes(fullBuf);
                    byte[] outBgra = new byte[w * h * 4];

                    int[] versionsToTest = TextureMipmapService.IsCrunchedFormat(fmt) ? new[] { 5, 2022 } : new[] { 2022 };
                    foreach (int major in versionsToTest)
                    {
                        int[] ver = major == 5 ? unity56 : unity2022;

                        // Full buffer (including Span & byte[] overloads)
                        var fullTex = CreateSyntheticTexture2DObject(w, h, fmt, new ResourceReader(fullBuf), ver, BuildTarget.StandaloneWindows64, mipCount: 3);
                        var fullConv = new Texture2DConverter(fullTex);
                        _ = fullConv.DecodeTexture2D(outBgra);
                        _ = fullConv.DecodeTexture2D(outBgra.AsSpan());
                        _ = TextureMipmapService.ComputeMipChain(fullTex);

                        // Truncated buffers: 1 byte, 15%, 50%, full-1
                        int[] truncLengths = { 1, Math.Max(1, fullLen / 6), Math.Max(1, fullLen / 2), Math.Max(1, fullLen - 1) };
                        foreach (int tLen in truncLengths)
                        {
                            byte[] truncBuf = fullBuf.AsSpan(0, Math.Min(tLen, fullBuf.Length)).ToArray();
                            var truncTex = CreateSyntheticTexture2DObject(w, h, fmt, new ResourceReader(truncBuf), ver, BuildTarget.StandaloneWindows64);
                            var truncConv = new Texture2DConverter(truncTex);
                            _ = truncConv.DecodeTexture2D(outBgra);
                            checks++;
                        }
                    }
                }
            }

            // 3) Switch swizzled + mipmap decode fuzz sweep
            TextureFormat[] switchFormats =
            {
                TextureFormat.RGBA32, TextureFormat.DXT1, TextureFormat.DXT5, TextureFormat.BC7,
                TextureFormat.ETC2_RGB, TextureFormat.ETC2_RGBA8, TextureFormat.ASTC_RGBA_4x4, TextureFormat.ASTC_RGBA_8x8
            };
            byte[] validSwitchBlob = SwitchTextureDeswizzler.CreatePlatformBlob(2);
            for (int i = 0; i < 64; i++)
            {
                var fmt = switchFormats[i % switchFormats.Length];
                int w = 1 << rng.NextInt(2, 6);
                int h = 1 << rng.NextInt(2, 6);
                int dataLen = rng.NextInt(1, 2048);
                byte[] swizzled = new byte[dataLen];
                rng.NextBytes(swizzled);
                byte[]? blob = (i & 3) == 0 ? swizzled.AsSpan(0, Math.Min(12, swizzled.Length)).ToArray() : validSwitchBlob;

                var swTex = CreateSyntheticTexture2DObject(w, h, fmt, new ResourceReader(swizzled), unity2022, BuildTarget.Switch, mipCount: 4, platformBlob: blob);
                var chain = TextureMipmapService.ComputeMipChain(swTex);
                for (int mip = 0; mip < Math.Min(chain.Count, 3); mip++)
                {
                    using var bmp = TextureMipmapService.DecodeMipLevel(swTex, mip);
                }
                var conv = new Texture2DConverter(swTex);
                _ = conv.DecodeTexture2D(new byte[w * h * 4]);
                checks++;
            }

            Assert.True(checks >= 1200, $"Expected >= 1200 Texture2DConverter checks, ran {checks}.");
        }

        // =========================================================================
        // 3. Direct Native P/Invoke Fuzzing (TextureDecoder)
        // =========================================================================

        [Fact]
        public void TextureDecoder_AllDirectPInvokeEntryPoints_InvalidTruncatedAndMutatedInputs_NeverCrashNativeCode()
        {
            Assert.True(IsNativeDecoderAvailable(), "Native texture decoder library must be present for P/Invoke fuzzing.");

            var rng = new SeededRng(0xD3C0_DE55UL);
            byte[] empty = Array.Empty<byte>();
            byte[] tiny = new byte[7];
            byte[] validOut = new byte[16 * 16 * 4];
            byte[] noiseIn = new byte[4096];
            rng.NextBytes(noiseIn);

            // All 4x4 block decoders (both byte[] and Span overloads)
            var block4x4Decoders = new (string Name, int Bpb, Func<byte[]?, int, int, byte[]?, bool> ArrFn, Func<ReadOnlySpan<byte>, int, int, Span<byte>, bool> SpanFn)[]
            {
                ("DXT1", 8, (d, w, h, o) => TextureDecoder.DecodeDXT1(d!, w, h, o!), (d, w, h, o) => TextureDecoder.DecodeDXT1(d, w, h, o)),
                ("DXT3", 16, (d, w, h, o) => TextureDecoder.DecodeDXT3(d!, w, h, o!), (d, w, h, o) => TextureDecoder.DecodeDXT3(d, w, h, o)),
                ("DXT5", 16, (d, w, h, o) => TextureDecoder.DecodeDXT5(d!, w, h, o!), (d, w, h, o) => TextureDecoder.DecodeDXT5(d, w, h, o)),
                ("ETC1", 8, (d, w, h, o) => TextureDecoder.DecodeETC1(d!, w, h, o!), (d, w, h, o) => TextureDecoder.DecodeETC1(d, w, h, o)),
                ("ETC2", 8, (d, w, h, o) => TextureDecoder.DecodeETC2(d!, w, h, o!), (d, w, h, o) => TextureDecoder.DecodeETC2(d, w, h, o)),
                ("ETC2A1", 8, (d, w, h, o) => TextureDecoder.DecodeETC2A1(d!, w, h, o!), (d, w, h, o) => TextureDecoder.DecodeETC2A1(d, w, h, o)),
                ("ETC2A8", 16, (d, w, h, o) => TextureDecoder.DecodeETC2A8(d!, w, h, o!), (d, w, h, o) => TextureDecoder.DecodeETC2A8(d, w, h, o)),
                ("EACR", 8, (d, w, h, o) => TextureDecoder.DecodeEACR(d!, w, h, o!), (d, w, h, o) => TextureDecoder.DecodeEACR(d, w, h, o)),
                ("EACRSigned", 8, (d, w, h, o) => TextureDecoder.DecodeEACRSigned(d!, w, h, o!), (d, w, h, o) => TextureDecoder.DecodeEACRSigned(d, w, h, o)),
                ("EACRG", 16, (d, w, h, o) => TextureDecoder.DecodeEACRG(d!, w, h, o!), (d, w, h, o) => TextureDecoder.DecodeEACRG(d, w, h, o)),
                ("EACRGSigned", 16, (d, w, h, o) => TextureDecoder.DecodeEACRGSigned(d!, w, h, o!), (d, w, h, o) => TextureDecoder.DecodeEACRGSigned(d, w, h, o)),
                ("BC4", 8, (d, w, h, o) => TextureDecoder.DecodeBC4(d!, w, h, o!), (d, w, h, o) => TextureDecoder.DecodeBC4(d, w, h, o)),
                ("BC5", 16, (d, w, h, o) => TextureDecoder.DecodeBC5(d!, w, h, o!), (d, w, h, o) => TextureDecoder.DecodeBC5(d, w, h, o)),
                ("BC6", 16, (d, w, h, o) => TextureDecoder.DecodeBC6(d!, w, h, o!), (d, w, h, o) => TextureDecoder.DecodeBC6(d, w, h, o)),
                ("BC7", 16, (d, w, h, o) => TextureDecoder.DecodeBC7(d!, w, h, o!), (d, w, h, o) => TextureDecoder.DecodeBC7(d, w, h, o)),
                ("ATCRGB4", 8, (d, w, h, o) => TextureDecoder.DecodeATCRGB4(d!, w, h, o!), (d, w, h, o) => TextureDecoder.DecodeATCRGB4(d, w, h, o)),
                ("ATCRGBA8", 16, (d, w, h, o) => TextureDecoder.DecodeATCRGBA8(d!, w, h, o!), (d, w, h, o) => TextureDecoder.DecodeATCRGBA8(d, w, h, o)),
            };

            (int W, int H)[] invalidDims =
            {
                (0, 4), (4, 0), (-4, 4), (4, -4), (TextureDecoder.MaxDimension + 1, 4),
                (4, TextureDecoder.MaxDimension + 1), (32768, 32768), (int.MaxValue, 2)
            };

            int calls = 0;

            foreach (var (name, bpb, arrFn, spanFn) in block4x4Decoders)
            {
                // Null / empty / undersized / invalid dims must return false cleanly
                Assert.False(arrFn(null, 4, 4, validOut), $"{name}: null data");
                Assert.False(arrFn(noiseIn, 4, 4, null), $"{name}: null output");
                Assert.False(spanFn(empty, 4, 4, validOut), $"{name}: empty data");
                Assert.False(spanFn(tiny, 4, 4, validOut), $"{name}: undersized data");
                Assert.False(spanFn(noiseIn, 4, 4, validOut.AsSpan(0, 4 * 4 * 4 - 1)), $"{name}: undersized output");

                foreach (var (w, h) in invalidDims)
                {
                    Assert.False(spanFn(noiseIn, w, h, validOut), $"{name}: invalid dims {w}x{h}");
                    calls++;
                }

                // Valid-sized noise, all-0x00, all-0xFF, and odd non-4-aligned dimensions
                foreach (var (w, h) in new (int, int)[] { (1, 1), (3, 5), (7, 9), (16, 16) })
                {
                    int reqIn = ((w + 3) / 4) * ((h + 3) / 4) * bpb;
                    int reqOut = w * h * 4;
                    var outBuf = new byte[reqOut];

                    // Undersized by 1 byte must be rejected before native P/Invoke
                    Assert.False(spanFn(noiseIn.AsSpan(0, reqIn - 1), w, h, outBuf), $"{name}: reqIn-1 {w}x{h}");

                    // Zero, 0xFF, and 4 seeded random payloads must decode without native crash
                    Assert.True(spanFn(new byte[reqIn], w, h, outBuf), $"{name}: all-zero {w}x{h}");
                    byte[] ff = new byte[reqIn];
                    Array.Fill(ff, (byte)0xFF);
                    Assert.True(spanFn(ff, w, h, outBuf), $"{name}: all-FF {w}x{h}");

                    for (int r = 0; r < 4; r++)
                    {
                        byte[] randIn = new byte[reqIn];
                        rng.NextBytes(randIn);
                        Assert.True(arrFn(randIn, w, h, outBuf), $"{name}: random#{r} {w}x{h}");
                        calls++;
                    }
                }
            }

            // PVRTC (2bpp and 4bpp)
            foreach (bool is2bpp in new[] { false, true })
            {
                Assert.False(TextureDecoder.DecodePVRTC(null!, 8, 8, validOut, is2bpp));
                Assert.False(TextureDecoder.DecodePVRTC(noiseIn, 8, 8, null!, is2bpp));
                Assert.False(TextureDecoder.DecodePVRTC(tiny, 8, 8, validOut, is2bpp));
                // Non-power-of-two block count must be rejected safely
                Assert.False(TextureDecoder.DecodePVRTC(noiseIn, 12, 12, new byte[12 * 12 * 4], is2bpp));
                Assert.False(TextureDecoder.DecodePVRTC(noiseIn, 24, 12, new byte[24 * 12 * 4], is2bpp));
                foreach (var (w, h) in invalidDims)
                {
                    Assert.False(TextureDecoder.DecodePVRTC(noiseIn, w, h, validOut, is2bpp));
                }

                // Valid power-of-two PVRTC dimensions with seeded mutations
                foreach (var (w, h) in new (int, int)[] { (8, 8), (16, 8), (16, 16) })
                {
                    int reqIn = (is2bpp ? ((w + 7) / 8) : ((w + 3) / 4)) * ((h + 3) / 4) * 8;
                    var outBuf = new byte[w * h * 4];
                    Assert.False(TextureDecoder.DecodePVRTC(noiseIn.AsSpan(0, reqIn - 1), w, h, outBuf, is2bpp));
                    for (int r = 0; r < 6; r++)
                    {
                        byte[] randIn = new byte[reqIn];
                        rng.NextBytes(randIn);
                        Assert.True(TextureDecoder.DecodePVRTC(randIn, w, h, outBuf, is2bpp));
                        calls++;
                    }
                }
            }

            // ASTC across all valid block sizes and invalid block sizes
            int[] astcBlocks = { 4, 5, 6, 8, 10, 12 };
            foreach (int badBlock in new[] { -1, 0, 1, 13, 16, 255 })
            {
                Assert.False(TextureDecoder.DecodeASTC(noiseIn, 8, 8, badBlock, 4, validOut));
                Assert.False(TextureDecoder.DecodeASTC(noiseIn, 8, 8, 4, badBlock, validOut));
            }
            Assert.False(TextureDecoder.DecodeASTC(null!, 8, 8, 4, 4, validOut));
            Assert.False(TextureDecoder.DecodeASTC(noiseIn, 8, 8, 4, 4, null!));

            foreach (int bw in astcBlocks)
            {
                foreach (var (w, h) in new (int, int)[] { (1, 1), (7, 5), (bw * 2, bw * 2) })
                {
                    int reqIn = ((w + bw - 1) / bw) * ((h + bw - 1) / bw) * 16;
                    var outBuf = new byte[w * h * 4];
                    Assert.False(TextureDecoder.DecodeASTC(noiseIn.AsSpan(0, reqIn - 1), w, h, bw, bw, outBuf));
                    for (int r = 0; r < 4; r++)
                    {
                        byte[] randIn = new byte[reqIn];
                        rng.NextBytes(randIn);
                        Assert.True(TextureDecoder.DecodeASTC(randIn, w, h, bw, bw, outBuf));
                        calls++;
                    }
                }
            }

            Assert.True(calls >= 500, $"Expected >= 500 direct P/Invoke calls, ran {calls}.");
        }

        [Fact]
        public void TextureDecoder_CrunchAndUnityCrunch_AdversarialHeadersAndValidCrcFuzzing_NeverCrashNativeCode()
        {
            Assert.True(IsNativeDecoderAvailable(), "Native texture decoder library must be present for Crunch fuzzing.");

            var rng = new SeededRng(0xC20C_4F02UL);
            int checks = 0;

            // 1) Null, empty, short, and random buffers
            Assert.Null(TextureDecoder.UnpackCrunch((byte[]?)null));
            Assert.Null(TextureDecoder.UnpackCrunch(ReadOnlySpan<byte>.Empty));
            Assert.Null(TextureDecoder.UnpackCrunchMip((byte[]?)null, 0));
            Assert.Null(TextureDecoder.UnpackCrunchMip(ReadOnlySpan<byte>.Empty, 0));
            Assert.Null(TextureDecoder.UnpackUnityCrunch((byte[]?)null));
            Assert.Null(TextureDecoder.UnpackUnityCrunch(ReadOnlySpan<byte>.Empty));

            for (int len = 1; len <= 128; len++)
            {
                byte[] buf = new byte[len];
                rng.NextBytes(buf);
                if (len >= 2 && (len & 1) == 0)
                {
                    buf[0] = (byte)'H';
                    buf[1] = (byte)'x';
                }
                Assert.Null(TextureDecoder.UnpackCrunch(buf));
                Assert.Null(TextureDecoder.UnpackCrunchMip(buf, 0));
                Assert.Null(TextureDecoder.UnpackUnityCrunch(buf));
                checks += 3;
            }

            // 2) Targeted crn_header corruption cases (with recomputed valid CRCs so structural guards are directly exercised)
            byte[] validBase = BuildCraftedCrunchContainer(
                width: 8, height: 8, levels: 2, faces: 1, format: 0, flags: 0,
                tablesPayload: new byte[16],
                colorEndpointsPayload: new byte[16], colorEndpointsCount: 2,
                colorSelectorsPayload: new byte[16], colorSelectorsCount: 2,
                alphaEndpointsPayload: Array.Empty<byte>(), alphaEndpointsCount: 0,
                alphaSelectorsPayload: Array.Empty<byte>(), alphaSelectorsCount: 0,
                levelPayloads: new[] { new byte[16], new byte[8] });

            var headerCorruptionCases = new (string Label, Action<byte[]> Corrupt, bool RecomputeCrc)[]
            {
                ("bad_sig", b => { b[0] = 0x00; b[1] = 0x00; }, false),
                ("header_size_too_small", b => BinaryPrimitives.WriteUInt16BigEndian(b.AsSpan(2, 2), 62), false),
                ("header_size_exceeds_len", b => BinaryPrimitives.WriteUInt16BigEndian(b.AsSpan(2, 2), 4096), false),
                ("data_size_lt_header", b => BinaryPrimitives.WriteUInt32BigEndian(b.AsSpan(6, 4), 16u), false),
                ("data_size_exceeds_len", b => BinaryPrimitives.WriteUInt32BigEndian(b.AsSpan(6, 4), (uint)b.Length + 100u), false),
                ("width_zero", b => BinaryPrimitives.WriteUInt16BigEndian(b.AsSpan(12, 2), 0), true),
                ("height_zero", b => BinaryPrimitives.WriteUInt16BigEndian(b.AsSpan(14, 2), 0), true),
                ("levels_zero", b => b[16] = 0, true),
                ("levels_exceeds_max_mips", b => b[16] = 10, true),
                ("levels_exceeds_32", b => b[16] = 40, false),
                ("faces_zero", b => b[17] = 0, true),
                ("faces_cubemap_6", b => b[17] = 6, true),
                ("faces_255", b => b[17] = 255, true),
                ("format_dxt3_unsupported", b => b[18] = 1, true),
                ("format_invalid_255", b => b[18] = 255, true),
                ("segmented_flag_set", b => BinaryPrimitives.WriteUInt16BigEndian(b.AsSpan(19, 2), 1), true),
                ("color_ep_ofs_oob", b => WriteUInt24BE(b.AsSpan(33, 3), 0x00FFFFu), true),
                ("color_ep_count_zero", b => BinaryPrimitives.WriteUInt16BigEndian(b.AsSpan(39, 2), 0), true),
                ("color_sel_size_oob", b => WriteUInt24BE(b.AsSpan(44, 3), 0x00FFFFu), true),
                ("tables_size_zero", b => BinaryPrimitives.WriteUInt16BigEndian(b.AsSpan(65, 2), 0), true),
                ("tables_ofs_oob", b => WriteUInt24BE(b.AsSpan(67, 3), 0x00FFFFu), true),
                ("level0_ofs_in_header", b => BinaryPrimitives.WriteUInt32BigEndian(b.AsSpan(70, 4), 12u), true),
                ("level1_ofs_non_monotonic", b => BinaryPrimitives.WriteUInt32BigEndian(b.AsSpan(74, 4), BinaryPrimitives.ReadUInt32BigEndian(b.AsSpan(70, 4))), true),
                ("level1_ofs_oob", b => BinaryPrimitives.WriteUInt32BigEndian(b.AsSpan(74, 4), (uint)b.Length + 4u), true),
                ("bad_header_crc", b => b[4] ^= 0xFF, false),
                ("bad_data_crc", b => b[10] ^= 0xFF, false),
            };

            foreach (var (label, corrupt, recomputeCrc) in headerCorruptionCases)
            {
                byte[] mutated = (byte[])validBase.Clone();
                corrupt(mutated);
                if (recomputeCrc)
                {
                    RecomputeCrunchCrcs(mutated);
                }

                Assert.Null(TextureDecoder.UnpackCrunch(mutated));
                Assert.Null(TextureDecoder.UnpackCrunchMip(mutated, 0));
                Assert.Null(TextureDecoder.UnpackCrunchMip(mutated, 1));
                Assert.Null(TextureDecoder.UnpackUnityCrunch(mutated));
                checks += 4;
            }

            // Out-of-range mip levels must return null cleanly
            Assert.Null(TextureDecoder.UnpackCrunchMip(validBase, 2));
            Assert.Null(TextureDecoder.UnpackCrunchMip(validBase, 32));
            Assert.Null(TextureDecoder.UnpackCrunchMip(validBase, uint.MaxValue));

            // UnityCrunch-only formats (ETC1=10..ETC2AS=14) must be rejected by classic UnpackCrunch
            foreach (byte etcFmt in new byte[] { 10, 11, 12, 13, 14 })
            {
                bool hasAlpha = etcFmt == 12 || etcFmt == 14;
                byte[] etcCrn = BuildCraftedCrunchContainer(
                    width: 8, height: 8, levels: 1, faces: 1, format: etcFmt, flags: 0,
                    tablesPayload: new byte[16],
                    colorEndpointsPayload: new byte[16], colorEndpointsCount: 2,
                    colorSelectorsPayload: new byte[16], colorSelectorsCount: 2,
                    alphaEndpointsPayload: hasAlpha ? new byte[16] : Array.Empty<byte>(), alphaEndpointsCount: (ushort)(hasAlpha ? 2 : 0),
                    alphaSelectorsPayload: hasAlpha ? new byte[16] : Array.Empty<byte>(), alphaSelectorsCount: (ushort)(hasAlpha ? 2 : 0),
                    levelPayloads: new[] { new byte[16] });
                Assert.Null(TextureDecoder.UnpackCrunch(etcCrn));
                checks++;
            }

            // 3) Adversarial valid-CRC16 Crunch & UnityCrunch payloads exercising deep native C++ Huffman/palette/level decoders
            byte[] classicFormats = { 0, 2, 3, 4, 5, 6, 7, 8, 9 };
            byte[] unityCrunchFormats = { 0, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14 };
            (ushort W, ushort H)[] testDims = { (1, 1), (4, 4), (7, 5), (16, 16), (32, 12) };

            foreach (byte fmt in unityCrunchFormats)
            {
                bool needsColor = fmt is 0 or 2 or 3 or 4 or 5 or 6 or 10 or 11 or 12 or 13 or 14;
                bool needsAlpha = fmt is 2 or 3 or 4 or 5 or 6 or 7 or 8 or 9 or 12 or 14;
                bool isClassic = Array.IndexOf(classicFormats, fmt) >= 0;

                for (int iter = 0; iter < 16; iter++)
                {
                    var (w, h) = testDims[iter % testDims.Length];
                    byte levels = (w >= 4 && h >= 4 && (iter & 1) == 0) ? (byte)2 : (byte)1;

                    byte[] tables = CreateAdversarialBitstream(rng, iter, rng.NextInt(4, 96));
                    byte[] cEp = needsColor ? CreateAdversarialBitstream(rng, iter + 1, rng.NextInt(4, 96)) : Array.Empty<byte>();
                    byte[] cSel = needsColor ? CreateAdversarialBitstream(rng, iter + 2, rng.NextInt(4, 96)) : Array.Empty<byte>();
                    byte[] aEp = needsAlpha ? CreateAdversarialBitstream(rng, iter + 3, rng.NextInt(4, 96)) : Array.Empty<byte>();
                    byte[] aSel = needsAlpha ? CreateAdversarialBitstream(rng, iter + 4, rng.NextInt(4, 96)) : Array.Empty<byte>();

                    ushort cEpNum = needsColor ? (ushort)rng.NextInt(1, 33) : (ushort)0;
                    ushort cSelNum = needsColor ? (ushort)rng.NextInt(1, 33) : (ushort)0;
                    ushort aEpNum = needsAlpha ? (ushort)rng.NextInt(1, 33) : (ushort)0;
                    ushort aSelNum = needsAlpha ? (ushort)rng.NextInt(1, 33) : (ushort)0;

                    var levelStreams = new byte[levels][];
                    for (int lv = 0; lv < levels; lv++)
                    {
                        levelStreams[lv] = CreateAdversarialBitstream(rng, iter + 5 + lv, rng.NextInt(4, 128));
                    }

                    byte[] crafted = BuildCraftedCrunchContainer(
                        w, h, levels, faces: 1, fmt, flags: 0,
                        tables, cEp, cEpNum, cSel, cSelNum, aEp, aEpNum, aSel, aSelNum, levelStreams);

                    // Execute native UnityCrunch unpacker (must either return null or exact expected byte count, NEVER crash)
                    byte[]? unityResult = TextureDecoder.UnpackUnityCrunch(crafted);
                    if (unityResult != null)
                    {
                        int bpb = fmt is 0 or 9 or 10 or 11 or 13 ? 8 : 16;
                        int expectedBytes = ((w + 3) / 4) * ((h + 3) / 4) * bpb;
                        Assert.Equal(expectedBytes, unityResult.Length);
                    }
                    checks++;

                    // Execute native classic Crunch unpacker (both full and per-mip entry points)
                    if (isClassic)
                    {
                        byte[]? classicResult = TextureDecoder.UnpackCrunch(crafted);
                        if (classicResult != null)
                        {
                            int bpb = fmt is 0 or 9 ? 8 : 16;
                            int expectedBytes = ((w + 3) / 4) * ((h + 3) / 4) * bpb;
                            Assert.Equal(expectedBytes, classicResult.Length);
                        }
                        for (uint lv = 0; lv < levels; lv++)
                        {
                            _ = TextureDecoder.UnpackCrunchMip(crafted, lv);
                            checks++;
                        }
                    }
                }
            }

            Assert.True(checks >= 800, $"Expected >= 800 Crunch/UnityCrunch fuzz checks, ran {checks}.");
        }

        // =========================================================================
        // 4. Non-Regression Large-Asset Property Test
        // =========================================================================

        [Fact]
        public void LargeAssetLimits_NonRegression_HugeLegitimateAssetsAndDimensionsAreNotArtificiallyRestricted()
        {
            // 1) AssetReaderLimits defaults must remain unrestricted for large legitimate Unity games
            Assert.Equal(long.MaxValue, AssetReaderLimits.DefaultMaxBundleTotalDecompressedBytes);
            Assert.Equal(long.MaxValue, AssetReaderLimits.DefaultMaxBlockDecompressedBytes);
            Assert.Equal(long.MaxValue, AssetReaderLimits.DefaultMaxNestedContainerExtractedBytes);
            Assert.True(AssetReaderLimits.DefaultMaxObjectCount >= 10_000_000);

            var defaults = AssetReaderLimits.Default;
            Assert.Equal(long.MaxValue, defaults.MaxBundleTotalDecompressedBytes);
            Assert.Equal(long.MaxValue, defaults.MaxBlockDecompressedBytes);
            Assert.Equal(long.MaxValue, defaults.MaxNestedContainerExtractedBytes);
            Assert.True(defaults.MaxObjectCount >= 10_000_000);

            // 2) TextureDecoder dimension limit supports up to 65536
            Assert.True(TextureDecoder.MaxDimension >= 65536);

            // 3) Valid 8K (8192x8192) and 16K (16384x16384) textures & mip chains are NOT artificially restricted
            (int W, int H, int ExpectedMips)[] largeDims =
            {
                (8192, 8192, 14),
                (16384, 16384, 15),
            };
            TextureFormat[] largeFormats =
            {
                TextureFormat.DXT1,
                TextureFormat.DXT5,
                TextureFormat.BC7,
                TextureFormat.ASTC_RGBA_4x4,
                TextureFormat.RGBA32,
            };

            int[] unity6 = { 6000, 0, 28, 1 };
            foreach (var (w, h, expectedMips) in largeDims)
            {
                foreach (var fmt in largeFormats)
                {
                    long mip0Size = Texture2DConverter.GetMinimumDataSize(fmt, w, h);
                    Assert.True(mip0Size > 0 && mip0Size <= int.MaxValue, $"Expected valid mip0 size for {fmt} {w}x{h}, got {mip0Size}.");

                    // Compute full mip chain byte length without allocating gigabytes (metadata + VirtualStream)
                    long fullChainBytes = 0;
                    for (int lv = 0; lv < expectedMips; lv++)
                    {
                        fullChainBytes += Texture2DConverter.GetMinimumDataSize(fmt, Math.Max(1, w >> lv), Math.Max(1, h >> lv));
                    }
                    Assert.True(fullChainBytes <= int.MaxValue, $"Full mip chain for {fmt} {w}x{h} should fit in int32.");

                    using var vStream = new VirtualZeroStream(fullChainBytes);
                    using var vReader = new BinaryReader(vStream);
                    var resReader = new ResourceReader(vReader, 0L, fullChainBytes);

                    Assert.True(resReader.TryValidateAvailableRange(mip0Size), $"Virtual stream should satisfy mip0 for {fmt} {w}x{h}.");
                    Assert.True(resReader.TryValidateAvailableRange(fullChainBytes), $"Virtual stream should satisfy full chain for {fmt} {w}x{h}.");

                    var tex = CreateSyntheticTexture2DObject(w, h, fmt, resReader, unity6, BuildTarget.StandaloneWindows64, mipCount: expectedMips);
                    var converter = new Texture2DConverter(tex);
                    Assert.True(converter.CanDecode(), $"Valid large {fmt} {w}x{h} texture must report CanDecode=true.");

                    var chain = TextureMipmapService.ComputeMipChain(tex);
                    Assert.Equal(expectedMips, chain.Count);
                    Assert.Equal(w, chain[0].Width);
                    Assert.Equal(h, chain[0].Height);
                    Assert.Equal(1, chain[^1].Width);
                    Assert.Equal(1, chain[^1].Height);
                    Assert.All(chain, level => Assert.True(level.IsAvailable));
                }
            }

            // 4) ObjectReader allows legitimate >512 MiB vertex/index arrays when stream actually contains those bytes,
            //    while rejecting the exact same count on a tiny truncated stream!
            const int validLargeByteCount = 700_000_000;
            const uint largeObjectByteSize = 750_000_000u;
            var sf = CreateMinimalSerializedFile("6000.0.28f1", BuildTarget.StandaloneWindows64, SerializedFileFormatVersion.RefactorTypeData);
            var largeObjInfo = new ObjectInfo
            {
                m_PathID = 500,
                byteStart = 64,
                byteSize = largeObjectByteSize,
                classID = (int)ClassIDType.Mesh,
                typeID = (int)ClassIDType.Mesh
            };

            using (var bigStream = new VirtualZeroStream(800_000_000L))
            using (var endian = new EndianBinaryReader(bigStream, EndianType.LittleEndian))
            using (var objReader = new ObjectReader(endian, sf, largeObjInfo))
            {
                objReader.Reset();
                objReader.CheckArrayLength(validLargeByteCount, 1);
                objReader.CheckArrayLength(175_000_000, 4);
            }

            using (var tinyStream = new VirtualZeroStream(256L))
            using (var endian = new EndianBinaryReader(tinyStream, EndianType.LittleEndian))
            using (var objReader = new ObjectReader(endian, sf, largeObjInfo))
            {
                objReader.Reset();
                Assert.Throws<EndOfStreamException>(() => objReader.CheckArrayLength(validLargeByteCount, 1));
            }
        }

        // =========================================================================
        // Execution & Assertion Helpers
        // =========================================================================

        private static void ExerciseMeshPayload(SerializedFile sf, byte[] payload, string label)
        {
            long allocBefore = GC.GetTotalAllocatedBytes(precise: true);
            try
            {
                using var ms = new MemoryStream(payload, writable: false);
                using var endian = new EndianBinaryReader(ms, EndianType.LittleEndian);
                var objInfo = CreateObjectInfo(1L, payload.Length, ClassIDType.Mesh);
                using var objReader = new ObjectReader(endian, sf, objInfo);
                var mesh = new Mesh(objReader);
                mesh.EnsureProcessed();
                _ = mesh.EstimateProcessedByteSize();
                _ = mesh.Uv0Stride;
            }
            catch (Exception ex)
            {
                AssertControlledParserException(ex, label);
            }
            finally
            {
                long allocDelta = GC.GetTotalAllocatedBytes(precise: true) - allocBefore;
                Assert.True(
                    allocDelta < MaxFuzzIterationAllocationBytes,
                    $"Mesh fuzz case '{label}' allocated {allocDelta:N0} bytes (budget {MaxFuzzIterationAllocationBytes:N0}).");
            }
        }

        private static void ExerciseTexture2DPayload(SerializedFile sf, byte[] payload, string label)
        {
            long allocBefore = GC.GetTotalAllocatedBytes(precise: true);
            try
            {
                var tex = ParseTexture2D(sf, payload);
                _ = TextureMipmapService.ComputeMipChain(tex);
                var conv = new Texture2DConverter(tex);
                bool canDecode = conv.CanDecode();
                if (canDecode && tex.m_Width > 0 && tex.m_Height > 0 && (long)tex.m_Width * tex.m_Height <= 256L * 256L)
                {
                    _ = conv.DecodeTexture2D(new byte[tex.m_Width * tex.m_Height * 4]);
                }
            }
            catch (Exception ex)
            {
                AssertControlledParserException(ex, label);
            }
            finally
            {
                long allocDelta = GC.GetTotalAllocatedBytes(precise: true) - allocBefore;
                Assert.True(
                    allocDelta < MaxFuzzIterationAllocationBytes,
                    $"Texture2D fuzz case '{label}' allocated {allocDelta:N0} bytes (budget {MaxFuzzIterationAllocationBytes:N0}).");
            }
        }

        private static Texture2D ParseTexture2D(SerializedFile sf, byte[] payload)
        {
            using var ms = new MemoryStream(payload, writable: false);
            using var endian = new EndianBinaryReader(ms, EndianType.LittleEndian);
            var objInfo = CreateObjectInfo(2L, payload.Length, ClassIDType.Texture2D);
            using var objReader = new ObjectReader(endian, sf, objInfo);
            return new Texture2D(objReader);
        }

        private static void AssertControlledParserException(Exception ex, string context)
        {
            bool controlled = ex is InvalidDataException
                or EndOfStreamException
                or IOException
                or NotSupportedException
                or OverflowException;
            Assert.True(
                controlled,
                $"Unexpected uncontrolled exception in '{context}': {ex.GetType().FullName}: {ex.Message}");
        }

        private static bool IsNativeDecoderAvailable()
        {
            string baseDir = AppContext.BaseDirectory;
            string archDir = RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant();
            string fileName = OperatingSystem.IsWindows()
                ? "Texture2DDecoderNative.dll"
                : OperatingSystem.IsLinux()
                    ? "libTexture2DDecoderNative.so"
                    : "libTexture2DDecoderNative.dylib";
            return File.Exists(Path.Combine(baseDir, archDir, fileName));
        }

        // =========================================================================
        // Fixture Extraction & Synthetic Binary Builders
        // =========================================================================

        private sealed record MeshSeed(
            string Label,
            string UnityVersion,
            BuildTarget Platform,
            SerializedFileFormatVersion FileFormatVersion,
            byte[] Payload);

        private static List<MeshSeed> ExtractRealFixtureObjects(string relativePath, ClassIDType targetClass, int maxCount)
        {
            var results = new List<MeshSeed>();
            string fullPath = UnityFixtureCorpus.File(relativePath);
            using var am = new AssetsManager { AutoLoadExternalDependencies = false };
            am.LoadFiles(fullPath);

            foreach (var sf in am.assetsFileList)
            {
                foreach (var objInfo in sf.m_Objects)
                {
                    if (ClassIDTypeHelper.FromClassId(objInfo.classID) != targetClass)
                    {
                        continue;
                    }
                    if (objInfo.byteSize == 0 || objInfo.byteSize > 4 * 1024 * 1024)
                    {
                        continue;
                    }
                    if (sf.reader == null || !sf.reader.BaseStream.CanSeek)
                    {
                        continue;
                    }

                    byte[] slice = new byte[objInfo.byteSize];
                    sf.reader.BaseStream.Position = objInfo.byteStart;
                    sf.reader.BaseStream.ReadExactly(slice);

                    string shortName = relativePath.Replace('/', '_');
                    results.Add(new MeshSeed(
                        $"{shortName}_{targetClass}_{objInfo.m_PathID}",
                        sf.unityVersion,
                        sf.m_TargetPlatform,
                        sf.header.m_Version,
                        slice));

                    if (results.Count >= maxCount)
                    {
                        return results;
                    }
                }
            }

            return results;
        }

        private static ObjectInfo CreateObjectInfo(long pathId, int byteSize, ClassIDType classId)
        {
            return new ObjectInfo
            {
                m_PathID = pathId,
                byteStart = 0,
                byteSize = (uint)byteSize,
                classID = (int)classId,
                typeID = (int)classId
            };
        }

        private static SerializedFile CreateMinimalSerializedFile(
            string unityVersion,
            BuildTarget platform,
            SerializedFileFormatVersion formatVersion)
        {
            byte[] metadata;
            using (var metaMs = new MemoryStream())
            using (var metaBw = new BinaryWriter(metaMs, Encoding.UTF8, leaveOpen: true))
            {
                metaBw.Write(Encoding.UTF8.GetBytes(unityVersion));
                metaBw.Write((byte)0);
                metaBw.Write((int)platform);
                metaBw.Write(false); // m_EnableTypeTree
                metaBw.Write(0); // typeCount
                metaBw.Write(0); // objectCount
                metaBw.Write(0); // scriptCount
                metaBw.Write(0); // externalsCount
                metaBw.Write((byte)0); // userInformation
                metaBw.Flush();
                metadata = metaMs.ToArray();
            }

            const int headerSize = 20;
            uint totalSize = (uint)(headerSize + metadata.Length);
            var fullBytes = new byte[totalSize];
            BinaryPrimitives.WriteUInt32BigEndian(fullBytes.AsSpan(0, 4), (uint)metadata.Length);
            BinaryPrimitives.WriteUInt32BigEndian(fullBytes.AsSpan(4, 4), totalSize);
            BinaryPrimitives.WriteUInt32BigEndian(fullBytes.AsSpan(8, 4), (uint)SerializedFileFormatVersion.RefactorTypeData);
            BinaryPrimitives.WriteUInt32BigEndian(fullBytes.AsSpan(12, 4), totalSize);
            fullBytes[16] = 0; // little endian
            Buffer.BlockCopy(metadata, 0, fullBytes, headerSize, metadata.Length);

            var ms = new MemoryStream(fullBytes);
            var reader = new FileReader("synthetic.assets", ms);
            var sf = new SerializedFile(reader, new AssetsManager());
            sf.header.m_Version = formatVersion;
            return sf;
        }

        private static Texture2D CreateSyntheticTexture2DObject(
            int width,
            int height,
            TextureFormat format,
            ResourceReader imageData,
            int[] version,
            BuildTarget platform,
            int mipCount = 1,
            byte[]? platformBlob = null)
        {
            var tex = (Texture2D)RuntimeHelpers.GetUninitializedObject(typeof(Texture2D));
            tex.m_Name = $"Synth_{format}_{width}x{height}";
            tex.m_Width = width;
            tex.m_Height = height;
            tex.m_TextureFormat = format;
            tex.m_MipCount = mipCount;
            tex.m_MipMap = mipCount > 1;
            tex.m_ImageCount = 1;
            tex.m_TextureDimension = 2;
            tex.version = version;
            tex.platform = platform;
            tex.m_PlatformBlob = platformBlob;
            tex.image_data = imageData;
            return tex;
        }

        private static byte[] BuildSyntheticMeshUnity25(
            int? overrideIndexBufferSize = null,
            int? overrideTangentSpaceSize = null,
            int? overrideColorsSize = null,
            int? overrideCollisionTrianglesSize = null)
        {
            using var ms = new MemoryStream();
            using var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);

            WriteAlignedString(bw, "LegacyMesh25");
            bw.Write(1); // m_Use16BitIndices = true

            // m_IndexBuffer (3 ushort indices = 6 bytes)
            bw.Write(overrideIndexBufferSize ?? 6);
            bw.Write((ushort)0);
            bw.Write((ushort)1);
            bw.Write((ushort)2);
            Align4(bw);

            // m_SubMeshes (1 SubMesh, Unity < 3: firstByte, indexCount, topology, triangleCount)
            bw.Write(1);
            bw.Write(0u);
            bw.Write(3u);
            bw.Write((int)GfxPrimitiveType.Triangles);
            bw.Write(1u);

            // m_Vertices (3 vertices)
            bw.Write(3);
            for (int i = 0; i < 9; i++) bw.Write((float)i);

            // m_Skin (0)
            bw.Write(0);
            // m_BindPose (0)
            bw.Write(0);
            // m_UV0 (3 Vector2)
            bw.Write(3);
            for (int i = 0; i < 6; i++) bw.Write(0.5f);
            // m_UV1 (0)
            bw.Write(0);

            // m_TangentSpace (3 entries * 7 floats)
            bw.Write(overrideTangentSpaceSize ?? 3);
            for (int i = 0; i < 3 * 7; i++) bw.Write(1.0f);

            // m_LocalAABB (24B)
            WriteZeros(bw, 24);

            // m_Colors (3 RGBA32)
            bw.Write(overrideColorsSize ?? 3);
            for (int i = 0; i < 12; i++) bw.Write((byte)255);

            // m_CollisionTriangles (3 uints)
            bw.Write(overrideCollisionTrianglesSize ?? 3);
            bw.Write(0u);
            bw.Write(1u);
            bw.Write(2u);
            bw.Write(3); // m_CollisionVertexCount

            // m_MeshUsageFlags
            bw.Write(0);

            bw.Flush();
            return ms.ToArray();
        }

        private static byte[] BuildSyntheticMeshUnity34(
            int? overrideVertexCount = null,
            int? overrideUv0Count = null)
        {
            using var ms = new MemoryStream();
            using var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);

            WriteAlignedString(bw, "LegacyMesh34");
            bw.Write(1); // m_Use16BitIndices = true

            // m_SubMeshes (1 SubMesh, Unity 3.x: firstByte, indexCount, topology, triangleCount, firstVertex, vertexCount, AABB)
            bw.Write(1);
            bw.Write(0u);
            bw.Write(3u);
            bw.Write((int)GfxPrimitiveType.Triangles);
            bw.Write(1u);
            bw.Write(0u);
            bw.Write(3u);
            WriteZeros(bw, 24);

            // m_MeshCompression
            bw.Write((byte)0);
            Align4(bw);

            // m_IndexBuffer
            bw.Write(6);
            bw.Write((ushort)0);
            bw.Write((ushort)1);
            bw.Write((ushort)2);
            Align4(bw);

            // m_Vertices
            bw.Write(overrideVertexCount ?? 3);
            for (int i = 0; i < 9; i++) bw.Write((float)i);

            // m_Skin (0), m_BindPose (0)
            bw.Write(0);
            bw.Write(0);

            // m_UV0, m_UV1
            bw.Write(overrideUv0Count ?? 3);
            for (int i = 0; i < 6; i++) bw.Write(0.25f);
            bw.Write(0);

            // m_Tangents, m_Normals
            bw.Write(0);
            bw.Write(3);
            for (int i = 0; i < 9; i++) bw.Write(0.0f);

            // m_CompressedMesh (Unity 3.4: Vertices, UV, BindPoses, Normals, Tangents, Weights, NormalSigns, TangentSigns, BoneIndices, Triangles)
            for (int i = 0; i < 5; i++) WriteEmptyPackedFloatVector(bw);
            for (int i = 0; i < 5; i++) WriteEmptyPackedIntVector(bw);

            // m_LocalAABB (24B)
            WriteZeros(bw, 24);

            // m_Colors (0), m_CollisionTriangles (0), m_CollisionVertexCount (0)
            bw.Write(0);
            bw.Write(0);
            bw.Write(0);

            // m_MeshUsageFlags
            bw.Write(0);

            bw.Flush();
            return ms.ToArray();
        }

        private static byte[] BuildSyntheticMeshUnity45(
            uint? overrideVertexCount = null,
            uint? overrideStreamStride = null,
            byte? overrideChannelStream = null,
            uint? overrideCompressedBindPosesNumItems = null,
            bool triggerShortNormalSigns = false,
            bool triggerShortTangentSigns = false,
            bool triggerShortBoneIndices = false,
            uint? overrideCompressedColorsNumItems = null,
            bool triggerUnbackedSkinBomb = false)
        {
            using var ms = new MemoryStream();
            using var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);

            WriteAlignedString(bw, "Mesh45");

            // m_SubMeshes (1 SubMesh, Unity 4.5: firstByte, indexCount, topology, firstVertex, vertexCount, AABB)
            bw.Write(1);
            bw.Write(0u);
            bw.Write(3u);
            bw.Write((int)GfxPrimitiveType.Triangles);
            bw.Write(0u);
            bw.Write(3u);
            WriteZeros(bw, 24);

            // BlendShapeData (4.3+: 1 vertex, 1 shape, 1 channel, 1 fullWeight)
            bw.Write(1);
            WriteZeros(bw, 36);
            bw.Write(0u);
            bw.Write(1);
            bw.Write(0u);
            bw.Write(1u);
            bw.Write(true);
            bw.Write(false);
            Align4(bw);
            bw.Write(1);
            WriteAlignedString(bw, "Smile");
            bw.Write(0x12345678u);
            bw.Write(0);
            bw.Write(1);
            bw.Write(1);
            bw.Write(100.0f);

            // m_BindPose (0), m_BoneNameHashes (0), m_RootBoneNameHash (0)
            bw.Write(0);
            bw.Write(0);
            bw.Write(0u);

            // m_MeshCompression, m_StreamCompression, m_IsReadable, m_KeepVertices, m_KeepIndices
            bw.Write((byte)0);
            bw.Write((byte)0);
            bw.Write(true);
            bw.Write(true);
            bw.Write(true);
            Align4(bw);

            // m_IndexBuffer (3 ushort indices)
            bw.Write(6);
            bw.Write((ushort)0);
            bw.Write((ushort)1);
            bw.Write((ushort)2);
            Align4(bw);

            // m_Skin (0)
            bw.Write(0);

            // VertexData (Unity 4.5: m_CurrentChannels, m_VertexCount, m_Channels, m_Streams, m_DataSize)
            bw.Write(1u); // m_CurrentChannels
            uint vCount = triggerUnbackedSkinBomb ? 500_000_000u : (overrideVertexCount ?? 3u);
            bw.Write(vCount);
            if (triggerUnbackedSkinBomb)
            {
                bw.Write(0); // 0 channels so ReadVertexData doesn't fail before DecompressCompressedMesh
                bw.Write(0); // 0 streams
                bw.Write(0); // 0 data bytes
                Align4(bw);
            }
            else
            {
                bw.Write(1); // 1 channel (position)
                bw.Write(overrideChannelStream ?? (byte)0);
                bw.Write((byte)0); // offset
                bw.Write((byte)0); // format Float
                bw.Write((byte)3); // dimension 3

                bw.Write(1); // 1 stream
                bw.Write(1u); // channelMask bit 0
                bw.Write(0u); // offset
                bw.Write((byte)(overrideStreamStride ?? 12u)); // stride (byte in 4.x)
                bw.Write((byte)0); // dividerOp
                bw.Write((ushort)0); // frequency

                // 3 vertices * 12 bytes = 36 bytes
                bw.Write(36);
                for (int i = 0; i < 9; i++) bw.Write((float)i);
                Align4(bw);
            }

            // CompressedMesh (Unity 4.5):
            // m_Vertices, m_UV, m_BindPoses, m_Normals, m_Tangents, m_Weights, m_NormalSigns, m_TangentSigns, m_BoneIndices, m_Triangles, m_Colors
            WriteEmptyPackedFloatVector(bw); // m_Vertices
            WriteEmptyPackedFloatVector(bw); // m_UV

            if (overrideCompressedBindPosesNumItems.HasValue)
            {
                WritePackedFloatVector(bw, overrideCompressedBindPosesNumItems.Value, 1.0f, 0.0f, Array.Empty<byte>(), 8);
            }
            else
            {
                WriteEmptyPackedFloatVector(bw);
            }

            if (triggerShortNormalSigns)
            {
                WritePackedFloatVector(bw, 4u, 1.0f, 0.0f, new byte[4], 8); // 2 normals
            }
            else
            {
                WriteEmptyPackedFloatVector(bw);
            }

            if (triggerShortTangentSigns)
            {
                WritePackedFloatVector(bw, 4u, 1.0f, 0.0f, new byte[4], 8); // 2 tangents
            }
            else
            {
                WriteEmptyPackedFloatVector(bw);
            }

            if (triggerShortBoneIndices || triggerUnbackedSkinBomb)
            {
                WritePackedIntVector(bw, 2u, new byte[] { 31, 31 }, 8); // 2 weights
            }
            else
            {
                WriteEmptyPackedIntVector(bw);
            }

            if (triggerShortNormalSigns)
            {
                WritePackedIntVector(bw, 1u, new byte[] { 1 }, 8); // only 1 sign for 2 normals
            }
            else
            {
                WriteEmptyPackedIntVector(bw);
            }

            if (triggerShortTangentSigns)
            {
                WritePackedIntVector(bw, 2u, new byte[] { 1, 1 }, 8); // only 2 signs for 2 tangents (needs 4)
            }
            else
            {
                WriteEmptyPackedIntVector(bw);
            }

            if (triggerShortBoneIndices)
            {
                WritePackedIntVector(bw, 1u, new byte[] { 0 }, 8); // only 1 bone index for 2 weights
            }
            else if (triggerUnbackedSkinBomb)
            {
                WritePackedIntVector(bw, 2u, new byte[] { 0, 1 }, 8);
            }
            else
            {
                WriteEmptyPackedIntVector(bw);
            }

            WriteEmptyPackedIntVector(bw); // m_Triangles

            if (overrideCompressedColorsNumItems.HasValue)
            {
                WritePackedIntVector(bw, overrideCompressedColorsNumItems.Value, Array.Empty<byte>(), 32);
            }
            else
            {
                WriteEmptyPackedIntVector(bw);
            }

            // m_LocalAABB (24B) + m_MeshUsageFlags
            WriteZeros(bw, 24);
            bw.Write(0);

            bw.Flush();
            return ms.ToArray();
        }

        private static byte[] BuildSyntheticMeshUnity56()
        {
            using var ms = new MemoryStream();
            using var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);

            WriteAlignedString(bw, "Mesh56");

            // 1 SubMesh
            bw.Write(1);
            bw.Write(0u);
            bw.Write(3u);
            bw.Write((int)GfxPrimitiveType.Triangles);
            bw.Write(0u);
            bw.Write(3u);
            WriteZeros(bw, 24);

            // Empty BlendShapeData
            bw.Write(0);
            bw.Write(0);
            bw.Write(0);
            bw.Write(0);

            // m_BindPose, m_BoneNameHashes, m_RootBoneNameHash
            bw.Write(0);
            bw.Write(0);
            bw.Write(0u);

            // m_MeshCompression, m_IsReadable, m_KeepVertices, m_KeepIndices
            bw.Write((byte)0);
            bw.Write(true);
            bw.Write(true);
            bw.Write(true);
            Align4(bw);

            // m_IndexBuffer
            bw.Write(6);
            bw.Write((ushort)0);
            bw.Write((ushort)1);
            bw.Write((ushort)2);
            Align4(bw);

            // m_Skin (0)
            bw.Write(0);

            // VertexData (Unity 5.6: m_CurrentChannels, m_VertexCount, m_Channels, m_DataSize)
            bw.Write(1u);
            bw.Write(3u);
            bw.Write(1);
            bw.Write((byte)0); // stream
            bw.Write((byte)0); // offset
            bw.Write((byte)0); // Float
            bw.Write((byte)3); // dim 3
            bw.Write(36);
            for (int i = 0; i < 9; i++) bw.Write((float)i);
            Align4(bw);

            // CompressedMesh (5.x: Vertices, UV, Normals, Tangents, Weights, NormalSigns, TangentSigns, FloatColors, BoneIndices, Triangles, m_UVInfo)
            WriteEmptyPackedFloatVector(bw);
            WriteEmptyPackedFloatVector(bw);
            WriteEmptyPackedFloatVector(bw);
            WriteEmptyPackedFloatVector(bw);
            WriteEmptyPackedIntVector(bw);
            WriteEmptyPackedIntVector(bw);
            WriteEmptyPackedIntVector(bw);
            WriteEmptyPackedFloatVector(bw);
            WriteEmptyPackedIntVector(bw);
            WriteEmptyPackedIntVector(bw);
            bw.Write(0u); // m_UVInfo

            WriteZeros(bw, 24); // m_LocalAABB
            bw.Write(0); // m_MeshUsageFlags
            bw.Write(0); // m_BakedConvexCollisionMesh
            bw.Write(0); // m_BakedTriangleCollisionMesh

            bw.Flush();
            return ms.ToArray();
        }

        private static byte[] BuildSyntheticMeshUnity2019(
            bool includeVariableWeights = false,
            int? overrideIndexBufferSize = null,
            int? overrideIndexCountExact = null,
            uint? overrideVertexCount = null,
            byte? overrideChannel0Format = null,
            uint? overrideVarWeightStart = null,
            int? overrideVarWeightCount = null,
            uint? overrideSubMeshFirstByte = null,
            uint? overrideSubMeshIndexCount = null,
            GfxPrimitiveType? overrideSubMeshTopology = null,
            int extraChannelCount = 0)
        {
            using var ms = new MemoryStream();
            using var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);

            WriteAlignedString(bw, "Mesh2019");

            int idxCount = overrideIndexCountExact ?? 4;
            bool multiSubMesh = !overrideSubMeshTopology.HasValue && !overrideSubMeshIndexCount.HasValue && !overrideSubMeshFirstByte.HasValue && !overrideIndexCountExact.HasValue;

            if (multiSubMesh)
            {
                // 4 SubMeshes exercising Triangles, TriangleStrip, Quads, and Lines
                bw.Write(4);
                WriteSubMesh2018(bw, 0u, 3u, GfxPrimitiveType.Triangles, 3u);
                WriteSubMesh2018(bw, 0u, 4u, GfxPrimitiveType.TriangleStrip, 3u);
                WriteSubMesh2018(bw, 0u, 4u, GfxPrimitiveType.Quads, 3u);
                WriteSubMesh2018(bw, 0u, 2u, GfxPrimitiveType.Lines, 3u);
            }
            else
            {
                bw.Write(1);
                WriteSubMesh2018(
                    bw,
                    overrideSubMeshFirstByte ?? 0u,
                    overrideSubMeshIndexCount ?? (uint)idxCount,
                    overrideSubMeshTopology ?? GfxPrimitiveType.Triangles,
                    3u);
            }

            // Empty BlendShapeData
            bw.Write(0);
            bw.Write(0);
            bw.Write(0);
            bw.Write(0);

            // m_BindPose (0), m_BoneNameHashes (0), m_RootBoneNameHash (0)
            bw.Write(0);
            bw.Write(0);
            bw.Write(0u);

            // m_BonesAABB (0)
            bw.Write(0);

            // m_VariableBoneCountWeights
            if (includeVariableWeights)
            {
                bw.Write(8);
                for (uint k = 0; k < 8; k++)
                {
                    bw.Write(k % 2 == 0 ? 0u : BitConverter.SingleToUInt32Bits(0.5f));
                }
            }
            else
            {
                bw.Write(0);
            }

            // m_MeshCompression, m_IsReadable, m_KeepVertices, m_KeepIndices
            bw.Write((byte)0);
            bw.Write(true);
            bw.Write(true);
            bw.Write(true);
            Align4(bw);

            // m_IndexFormat (0 = 16-bit)
            bw.Write(0);

            // m_IndexBuffer
            bw.Write(overrideIndexBufferSize ?? (idxCount * 2));
            for (int i = 0; i < idxCount; i++)
            {
                bw.Write((ushort)(i % 3));
            }
            Align4(bw);

            // VertexData (2018+: m_VertexCount, m_Channels, m_DataSize)
            bw.Write(overrideVertexCount ?? 3u);

            int channelCount = Math.Max(extraChannelCount, includeVariableWeights ? 14 : 1);
            bw.Write(channelCount);

            // Channel 0: Position (Float x 3, offset 0, stream 0)
            bw.Write((byte)0);
            bw.Write((byte)0);
            bw.Write(overrideChannel0Format ?? (byte)MeshHelper.VertexFormat.Float);
            bw.Write((byte)3);

            for (int c = 1; c < channelCount; c++)
            {
                if (includeVariableWeights && c == 13)
                {
                    // Channel 13: BlendIndices (SInt32 x 2 at offset 12, stream 0)
                    bw.Write((byte)0);
                    bw.Write((byte)12);
                    bw.Write((byte)MeshHelper.VertexFormat.SInt32);
                    bw.Write((byte)2);
                }
                else
                {
                    bw.Write((byte)0);
                    bw.Write((byte)0);
                    bw.Write((byte)0);
                    bw.Write((byte)0); // inactive channel
                }
            }

            int stride = includeVariableWeights ? 20 : 12;
            bw.Write(3 * stride);
            for (int v = 0; v < 3; v++)
            {
                bw.Write((float)v);
                bw.Write((float)(v + 1));
                bw.Write(0.0f);
                if (includeVariableWeights)
                {
                    bw.Write((int)(overrideVarWeightStart ?? 0u));
                    bw.Write(overrideVarWeightCount ?? 2);
                }
            }
            Align4(bw);

            // CompressedMesh (5.x+)
            WriteEmptyCompressedMesh5x(bw);

            WriteZeros(bw, 24); // m_LocalAABB
            bw.Write(0); // m_MeshUsageFlags
            bw.Write(0); // m_BakedConvexCollisionMesh
            bw.Write(0); // m_BakedTriangleCollisionMesh
            bw.Write(1.0f); // m_MeshMetrics[0]
            bw.Write(1.0f); // m_MeshMetrics[1]
            Align4(bw);

            // StreamingInfo (2019: uint offset, uint size, string path)
            bw.Write(0u);
            bw.Write(0u);
            WriteAlignedString(bw, string.Empty);

            bw.Flush();
            return ms.ToArray();
        }

        private static byte[] BuildSyntheticMeshUnity6000_2()
        {
            using var ms = new MemoryStream();
            using var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);

            WriteAlignedString(bw, "Mesh6000_2");
            bw.Write(1);
            WriteSubMesh2018(bw, 0u, 3u, GfxPrimitiveType.Triangles, 3u);
            bw.Write(0); bw.Write(0); bw.Write(0); bw.Write(0); // BlendShapes
            bw.Write(0); bw.Write(0); bw.Write(0u); // BindPose/Bones
            bw.Write(0); // BonesAABB
            bw.Write(0); // VariableBoneCountWeights
            bw.Write((byte)0); bw.Write(true); bw.Write(true); bw.Write(true);
            Align4(bw);
            bw.Write(0); // IndexFormat 16-bit
            bw.Write(6); bw.Write((ushort)0); bw.Write((ushort)1); bw.Write((ushort)2);
            Align4(bw);
            bw.Write(3u); // VertexCount
            bw.Write(1);
            bw.Write((byte)0); bw.Write((byte)0); bw.Write((byte)0); bw.Write((byte)3);
            bw.Write(36);
            for (int i = 0; i < 9; i++) bw.Write((float)i);
            Align4(bw);
            WriteEmptyCompressedMesh5x(bw);
            WriteZeros(bw, 24);
            bw.Write(0); // m_MeshUsageFlags
            bw.Write(0); // m_CookingOptions (2022.1+)
            bw.Write(0); // convex
            bw.Write(0); // triangle
            bw.Write(1.0f); bw.Write(1.0f);
            Align4(bw);
            bw.Write(0UL); // StreamingInfo 2020.1+ uses ulong offset
            bw.Write(0u);
            WriteAlignedString(bw, string.Empty);

            // m_MeshLodInfo (6000.2+)
            bw.Write(1.0f); // m_LodSlope
            bw.Write(0.0f); // m_LodBias
            bw.Write(1); // m_NumLevels
            bw.Write(1); // m_LodSubMeshesSize
            bw.Write(1); // m_LevelsSize
            bw.Write(0u); // m_IndexStart
            bw.Write(3u); // m_IndexCount

            bw.Flush();
            return ms.ToArray();
        }

        private static byte[] BuildSyntheticMeshTuanjie(bool truncateInExtraData = false, int? overrideFacetCount = null)
        {
            using var ms = new MemoryStream();
            using var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);

            WriteAlignedString(bw, "TuanjieMesh");
            bw.Write(1);
            WriteSubMesh2018(bw, 0u, 3u, GfxPrimitiveType.Triangles, 3u);
            bw.Write(0); bw.Write(0); bw.Write(0); bw.Write(0);
            bw.Write(0); bw.Write(0); bw.Write(0u);
            bw.Write(0); // BonesAABB
            bw.Write(0); // VariableBoneCountWeights
            bw.Write((byte)0); bw.Write(true); bw.Write(true); bw.Write(true);
            Align4(bw);

            if (truncateInExtraData)
            {
                WriteZeros(bw, 8);
                bw.Flush();
                return ms.ToArray();
            }

            // ReadTuanjieMeshExtraData
            WriteZeros(bw, 24); // GIFacetMesh AABB
            bw.Write(false);
            Align4(bw);
            bw.Write(overrideFacetCount ?? 0); // facetCount
            WriteZeros(bw, 28); // GISDFMesh AABB + bias
            bw.Write(false);
            Align4(bw);
            bw.Write(0); // lodCount
            Align4(bw);
            bw.Write(0); // lightmapUseUV1
            bw.Write(0); // rootPageSize
            bw.Write(0); // hierarchyNodeCount
            bw.Write(0); // pageStreamingInfoCount
            bw.Write(0); // depIndicesCount
            bw.Write(0); // streamableClusterSize

            bw.Write(0); // IndexFormat
            bw.Write(6); bw.Write((ushort)0); bw.Write((ushort)1); bw.Write((ushort)2);
            Align4(bw);
            bw.Write(3u);
            bw.Write(1);
            bw.Write((byte)0); bw.Write((byte)0); bw.Write((byte)0); bw.Write((byte)3);
            bw.Write(36);
            for (int i = 0; i < 9; i++) bw.Write((float)i);
            Align4(bw);
            WriteEmptyCompressedMesh5x(bw);
            WriteZeros(bw, 24);
            bw.Write(0); // m_MeshUsageFlags
            bw.Write(0); // m_CookingOptions
            bw.Write(0); // convex
            bw.Write(0); // triangle
            bw.Write(1.0f); bw.Write(1.0f);
            Align4(bw);
            bw.Write(0UL);
            bw.Write(0u);
            WriteAlignedString(bw, string.Empty);

            bw.Flush();
            return ms.ToArray();
        }

        private static byte[] BuildSyntheticTexture2DBytes(
            string unityVersion,
            int width,
            int height,
            TextureFormat format,
            byte[] imageBytes,
            bool isTuanjie = false,
            bool truncateTuanjieHeader = false,
            int? overrideTuanjieFormatCount = null,
            int? overrideImageDataSize = null)
        {
            int major = int.Parse(unityVersion.Split('.')[0]);
            int minor = int.Parse(unityVersion.Split('.')[1]);

            using var ms = new MemoryStream();
            using var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);

            WriteAlignedString(bw, $"Tex_{major}_{minor}");
            if (major > 2017 || (major == 2017 && minor >= 3))
            {
                bw.Write(0); // m_ForcedFallbackFormat
                bw.Write(false); // m_DownscaleFallback
                if (major > 2020 || (major == 2020 && minor >= 2))
                {
                    bw.Write(false); // m_IsAlphaChannelOptional
                }
                Align4(bw);
            }

            bw.Write(width);
            bw.Write(height);
            bw.Write(imageBytes.Length); // m_CompleteImageSize
            if (major >= 2020)
            {
                bw.Write(0); // m_MipsStripped
            }
            if (isTuanjie)
            {
                if (truncateTuanjieHeader)
                {
                    WriteZeros(bw, 12);
                    bw.Flush();
                    return ms.ToArray();
                }
                WriteZeros(bw, 32);
                bw.Write(overrideTuanjieFormatCount ?? 0);
            }

            bw.Write((int)format);
            bw.Write(1); // m_MipCount (5.2+)
            bw.Write(true); // m_IsReadable
            if (major >= 2020)
            {
                bw.Write(false); // m_IsPreProcessed
            }
            if (major > 2022 || (major == 2022 && minor >= 2))
            {
                bw.Write(false); // m_IgnoreMipmapLimit
                Align4(bw);
                WriteAlignedString(bw, string.Empty);
            }
            else if (major > 2019 || (major == 2019 && minor >= 3))
            {
                bw.Write(false);
            }
            if (major > 2018 || (major == 2018 && minor >= 2))
            {
                bw.Write(false); // m_StreamingMipmaps
            }
            Align4(bw);
            if (major > 2018 || (major == 2018 && minor >= 2))
            {
                bw.Write(0); // m_StreamingMipmapsPriority
            }
            bw.Write(1); // m_ImageCount
            bw.Write(2); // m_TextureDimension

            // GLTextureSettings (5.x+: filter, aniso, mipBias, wrapU, [wrapV, wrapW for 2017+])
            bw.Write(1);
            bw.Write(1);
            bw.Write(0.0f);
            bw.Write(0);
            if (major >= 2017)
            {
                bw.Write(0);
                bw.Write(0);
            }

            bw.Write(0); // m_LightmapFormat
            bw.Write(1); // m_ColorSpace
            if (major > 2020 || (major == 2020 && minor >= 2))
            {
                bw.Write(0); // m_PlatformBlob
                Align4(bw);
            }

            bw.Write(overrideImageDataSize ?? imageBytes.Length);
            bw.Write(imageBytes);
            Align4(bw);

            // Trailing StreamingInfo
            if (major >= 2020) bw.Write(0UL); else bw.Write(0u);
            bw.Write(0u);
            WriteAlignedString(bw, string.Empty);

            bw.Flush();
            return ms.ToArray();
        }

        private static void WriteSubMesh2018(BinaryWriter bw, uint firstByte, uint indexCount, GfxPrimitiveType topology, uint vertexCount)
        {
            bw.Write(firstByte);
            bw.Write(indexCount);
            bw.Write((int)topology);
            bw.Write(0u); // baseVertex
            bw.Write(0u); // firstVertex
            bw.Write(vertexCount);
            WriteZeros(bw, 24); // AABB
        }

        private static void WriteEmptyCompressedMesh5x(BinaryWriter bw)
        {
            WriteEmptyPackedFloatVector(bw);
            WriteEmptyPackedFloatVector(bw);
            WriteEmptyPackedFloatVector(bw);
            WriteEmptyPackedFloatVector(bw);
            WriteEmptyPackedIntVector(bw);
            WriteEmptyPackedIntVector(bw);
            WriteEmptyPackedIntVector(bw);
            WriteEmptyPackedFloatVector(bw);
            WriteEmptyPackedIntVector(bw);
            WriteEmptyPackedIntVector(bw);
            bw.Write(0u);
        }

        private static void WriteEmptyPackedFloatVector(BinaryWriter bw)
        {
            WritePackedFloatVector(bw, 0u, 0.0f, 0.0f, Array.Empty<byte>(), 0);
        }

        private static void WritePackedFloatVector(BinaryWriter bw, uint numItems, float range, float start, byte[] data, byte bitSize)
        {
            bw.Write(numItems);
            bw.Write(range);
            bw.Write(start);
            bw.Write(data.Length);
            bw.Write(data);
            Align4(bw);
            bw.Write(bitSize);
            Align4(bw);
        }

        private static void WriteEmptyPackedIntVector(BinaryWriter bw)
        {
            WritePackedIntVector(bw, 0u, Array.Empty<byte>(), 0);
        }

        private static void WritePackedIntVector(BinaryWriter bw, uint numItems, byte[] data, byte bitSize)
        {
            bw.Write(numItems);
            bw.Write(data.Length);
            bw.Write(data);
            Align4(bw);
            bw.Write(bitSize);
            Align4(bw);
        }

        private static void WriteAlignedString(BinaryWriter bw, string value)
        {
            byte[] utf8 = Encoding.UTF8.GetBytes(value);
            bw.Write(utf8.Length);
            bw.Write(utf8);
            Align4(bw);
        }

        private static void Align4(BinaryWriter bw)
        {
            long mod = bw.BaseStream.Position % 4;
            if (mod != 0)
            {
                for (int i = 0; i < 4 - mod; i++) bw.Write((byte)0);
            }
        }

        private static void WriteZeros(BinaryWriter bw, int count)
        {
            for (int i = 0; i < count; i++) bw.Write((byte)0);
        }

        // =========================================================================
        // Crunch Container Builder & Deterministic Mutation Helpers
        // =========================================================================

        private static byte[] BuildCraftedCrunchContainer(
            ushort width,
            ushort height,
            byte levels,
            byte faces,
            byte format,
            ushort flags,
            byte[] tablesPayload,
            byte[] colorEndpointsPayload,
            ushort colorEndpointsCount,
            byte[] colorSelectorsPayload,
            ushort colorSelectorsCount,
            byte[] alphaEndpointsPayload,
            ushort alphaEndpointsCount,
            byte[] alphaSelectorsPayload,
            ushort alphaSelectorsCount,
            byte[][] levelPayloads)
        {
            ushort headerSize = (ushort)(70 + Math.Max(1, (int)levels) * 4);
            int totalDataPayload = tablesPayload.Length
                + colorEndpointsPayload.Length
                + colorSelectorsPayload.Length
                + alphaEndpointsPayload.Length
                + alphaSelectorsPayload.Length
                + levelPayloads.Sum(l => l.Length);

            int totalSize = headerSize + totalDataPayload;
            byte[] buf = new byte[totalSize];

            buf[0] = (byte)'H';
            buf[1] = (byte)'x';
            BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(2, 2), headerSize);
            BinaryPrimitives.WriteUInt32BigEndian(buf.AsSpan(6, 4), (uint)totalSize);
            BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(12, 2), width);
            BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(14, 2), height);
            buf[16] = levels;
            buf[17] = faces;
            buf[18] = format;
            BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(19, 2), flags);

            int cursor = headerSize;

            // Tables
            BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(65, 2), (ushort)tablesPayload.Length);
            WriteUInt24BE(buf.AsSpan(67, 3), (uint)cursor);
            Buffer.BlockCopy(tablesPayload, 0, buf, cursor, tablesPayload.Length);
            cursor += tablesPayload.Length;

            // Palettes
            cursor = WriteCrunchPalette(buf, 33, cursor, colorEndpointsPayload, colorEndpointsCount);
            cursor = WriteCrunchPalette(buf, 41, cursor, colorSelectorsPayload, colorSelectorsCount);
            cursor = WriteCrunchPalette(buf, 49, cursor, alphaEndpointsPayload, alphaEndpointsCount);
            cursor = WriteCrunchPalette(buf, 57, cursor, alphaSelectorsPayload, alphaSelectorsCount);

            // Levels
            for (int lv = 0; lv < levels; lv++)
            {
                BinaryPrimitives.WriteUInt32BigEndian(buf.AsSpan(70 + lv * 4, 4), (uint)cursor);
                byte[] lvBytes = levelPayloads[lv];
                Buffer.BlockCopy(lvBytes, 0, buf, cursor, lvBytes.Length);
                cursor += lvBytes.Length;
            }

            RecomputeCrunchCrcs(buf);
            return buf;
        }

        private static int WriteCrunchPalette(byte[] buf, int headerOffset, int dataCursor, byte[] payload, ushort count)
        {
            if (payload.Length == 0 || count == 0)
            {
                WriteUInt24BE(buf.AsSpan(headerOffset, 3), 0u);
                WriteUInt24BE(buf.AsSpan(headerOffset + 3, 3), 0u);
                BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(headerOffset + 6, 2), 0);
                return dataCursor;
            }

            WriteUInt24BE(buf.AsSpan(headerOffset, 3), (uint)dataCursor);
            WriteUInt24BE(buf.AsSpan(headerOffset + 3, 3), (uint)payload.Length);
            BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(headerOffset + 6, 2), count);
            Buffer.BlockCopy(payload, 0, buf, dataCursor, payload.Length);
            return dataCursor + payload.Length;
        }

        private static void RecomputeCrunchCrcs(byte[] buf)
        {
            ushort headerSize = BinaryPrimitives.ReadUInt16BigEndian(buf.AsSpan(2, 2));
            uint dataSize = BinaryPrimitives.ReadUInt32BigEndian(buf.AsSpan(6, 4));
            if (headerSize < 6 || headerSize > buf.Length || dataSize < headerSize || dataSize > buf.Length)
            {
                return;
            }

            ushort dataCrc = ComputeCrunchCrc16(buf.AsSpan(headerSize, (int)(dataSize - headerSize)));
            BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(10, 2), dataCrc);
            ushort headerCrc = ComputeCrunchCrc16(buf.AsSpan(6, headerSize - 6));
            BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(4, 2), headerCrc);
        }

        private static ushort ComputeCrunchCrc16(ReadOnlySpan<byte> data)
        {
            ushort crc = 0xFFFF;
            for (int i = 0; i < data.Length; i++)
            {
                ushort q = (ushort)(data[i] ^ (crc >> 8));
                crc = (ushort)(crc << 8);
                ushort r = (ushort)((q >> 4) ^ q);
                crc ^= r;
                r = (ushort)(r << 5);
                crc ^= r;
                r = (ushort)(r << 7);
                crc ^= r;
            }
            return (ushort)~crc;
        }

        private static void WriteUInt24BE(Span<byte> dest, uint val)
        {
            dest[0] = (byte)((val >> 16) & 0xFF);
            dest[1] = (byte)((val >> 8) & 0xFF);
            dest[2] = (byte)(val & 0xFF);
        }

        private static byte[] CreateAdversarialBitstream(SeededRng rng, int pattern, int length)
        {
            byte[] buf = new byte[length];
            switch (pattern % 5)
            {
                case 0:
                    // All zeros (triggers total_used_syms == 0 / empty Huffman models)
                    break;
                case 1:
                    Array.Fill(buf, (byte)0xFF);
                    break;
                case 2:
                    // Valid small Huffman header prefix + random tail to dive past initial model checks
                    buf[0] = 0x00;
                    buf[1] = 0x84;
                    buf[2] = 0x92;
                    for (int i = 3; i < buf.Length; i++) buf[i] = (byte)rng.NextInt(0, 256);
                    break;
                case 3:
                    for (int i = 0; i < buf.Length; i++) buf[i] = (byte)((i & 1) == 0 ? 0xAA : 0x55);
                    break;
                default:
                    rng.NextBytes(buf);
                    break;
            }
            return buf;
        }

        private static byte[] MutateBuffer(byte[] seed, SeededRng rng)
        {
            byte[] buf = (byte[])seed.Clone();
            if (buf.Length == 0)
            {
                return buf;
            }

            int strategy = rng.NextInt(0, 5);
            switch (strategy)
            {
                case 0:
                    // Single or multi-bit flips
                    int flips = rng.NextInt(1, 6);
                    for (int i = 0; i < flips; i++)
                    {
                        int pos = rng.NextInt(0, buf.Length);
                        buf[pos] ^= (byte)(1 << rng.NextInt(0, 8));
                    }
                    break;
                case 1:
                    // Adversarial 32-bit integer injection at aligned or unaligned offsets
                    if (buf.Length >= 4)
                    {
                        uint[] interesting =
                        {
                            0u, 1u, 0x7FFFFFFFu, 0x7FFFFFFEu, 0x80000000u,
                            0xFFFFFFFFu, 0x40000000u, 0x10000000u, 0x0000FFFFu
                        };
                        int count = rng.NextInt(1, 4);
                        for (int i = 0; i < count; i++)
                        {
                            int pos = rng.NextInt(0, buf.Length - 3);
                            if ((rng.NextUInt32() & 1u) == 0u) pos &= ~3;
                            BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(pos, 4), interesting[rng.NextInt(0, interesting.Length)]);
                        }
                    }
                    break;
                case 2:
                    // Zero or 0xFF range fill
                    int start = rng.NextInt(0, buf.Length);
                    int len = Math.Min(buf.Length - start, rng.NextInt(1, Math.Max(2, Math.Min(32, buf.Length))));
                    byte fill = (rng.NextUInt32() & 1u) == 0u ? (byte)0x00 : (byte)0xFF;
                    buf.AsSpan(start, len).Fill(fill);
                    break;
                case 3:
                    // Random byte overwrites
                    int overwrites = rng.NextInt(1, 10);
                    for (int i = 0; i < overwrites; i++)
                    {
                        buf[rng.NextInt(0, buf.Length)] = (byte)rng.NextInt(0, 256);
                    }
                    break;
                default:
                    // Truncate tail after mutating a 32-bit length
                    if (buf.Length >= 8)
                    {
                        int pos = rng.NextInt(0, buf.Length - 4);
                        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(pos, 4), 0x7FFFFFF0u);
                        int cut = rng.NextInt(4, buf.Length);
                        return buf.AsSpan(0, cut).ToArray();
                    }
                    break;
            }
            return buf;
        }

        private sealed class SeededRng
        {
            private ulong _state;

            public SeededRng(ulong seed)
            {
                _state = seed == 0 ? 0x9E3779B97F4A7C15UL : seed;
            }

            public uint NextUInt32()
            {
                ulong x = _state;
                x ^= x >> 12;
                x ^= x << 25;
                x ^= x >> 27;
                _state = x;
                return (uint)((x * 0x2545F4914F6CDD1DUL) >> 32);
            }

            public int NextInt(int minInclusive, int maxExclusive)
            {
                if (maxExclusive <= minInclusive) return minInclusive;
                ulong span = (ulong)(maxExclusive - minInclusive);
                return minInclusive + (int)(NextUInt32() % span);
            }

            public void NextBytes(byte[] dest)
            {
                int i = 0;
                while (i < dest.Length)
                {
                    uint v = NextUInt32();
                    int take = Math.Min(4, dest.Length - i);
                    for (int b = 0; b < take; b++)
                    {
                        dest[i++] = (byte)(v >> (b * 8));
                    }
                }
            }
        }

        private sealed class VirtualZeroStream : Stream
        {
            private readonly long _length;
            private long _position;

            public VirtualZeroStream(long length) => _length = length;

            public override bool CanRead => true;
            public override bool CanSeek => true;
            public override bool CanWrite => false;
            public override long Length => _length;
            public override long Position
            {
                get => _position;
                set => _position = value;
            }

            public override void Flush() { }

            public override int Read(byte[] buffer, int offset, int count)
            {
                long rem = _length - _position;
                if (rem <= 0) return 0;
                int toRead = (int)Math.Min(count, rem);
                Array.Clear(buffer, offset, toRead);
                _position += toRead;
                return toRead;
            }

            public override long Seek(long offset, SeekOrigin origin)
            {
                _position = origin switch
                {
                    SeekOrigin.Begin => offset,
                    SeekOrigin.Current => _position + offset,
                    SeekOrigin.End => _length + offset,
                    _ => throw new ArgumentOutOfRangeException(nameof(origin))
                };
                return _position;
            }

            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        }
    }
}

#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.ViewModels;
using Xunit;

namespace AssetStudio.Tests
{
    public sealed class TerrainDetailPatchTests
    {
        private sealed class CapturingLogger : ILogger
        {
            public List<string> Messages { get; } = new();

            public void Log(LoggerEvent loggerEvent, string message)
            {
                lock (Messages)
                {
                    Messages.Add($"[{loggerEvent}] {message}");
                }
            }
        }

        [Fact]
        public void TerrainData_Unity2022_3_DetailPatchWithoutBoundsAndThreeShaders_ReadsSequentiallyWithoutFallback()
        {
            var prevLogger = Logger.Default;
            var capture = new CapturingLogger();
            Logger.Default = capture;
            try
            {
                using var am = new AssetsManager();
                var sf = CreateSyntheticSerializedFile(am, "CAB-td-detail-2022", "2022.3.62f2");

                const int res = 9;
                var heights = new short[res * res];
                for (int i = 0; i < heights.Length; i++) heights[i] = (short)(i * 100);
                var holes = new byte[(res - 1) * (res - 1)];
                Array.Fill(holes, (byte)1);

                byte[] payload = BuildTerrainDataBinary(
                    name: "ModernDetailTerrain",
                    is2020_2OrUp: true,
                    is2022_2OrUp: true,
                    patchCount: 1024,
                    populateNonEmptyPatch: true,
                    detailPrototypeCount: 0,
                    includeThreeDetailShaders: true,
                    heights: heights,
                    holes: holes,
                    resolution: res,
                    scale: new Vector3(1f, 500f, 1f));

                var td = Assert.IsType<TerrainData>(CreateObject(sf, ClassIDType.TerrainData, 2531, payload));
                Assert.False(td.IsTruncated);
                Assert.True(td.HasValidHeightmap);
                Assert.Equal("ModernDetailTerrain", td.m_Name);
                Assert.Equal(res, td.m_Heightmap.m_Resolution);
                Assert.Equal(heights.Length, td.m_Heightmap.m_Heights.Length);
                Assert.Equal(heights[^1], td.m_Heightmap.m_Heights[^1]);
                Assert.Equal(500f, td.m_Heightmap.m_Scale.Y);
                Assert.DoesNotContain(capture.Messages, m => m.Contains("fallback triggered", StringComparison.OrdinalIgnoreCase));
            }
            finally
            {
                Logger.Default = prevLogger;
            }
        }

        [Fact]
        public void TerrainData_Unity2022_3_WithDetailPrototypesAndNonEmptyPatches_ReadsSequentiallyWithoutFallback()
        {
            var prevLogger = Logger.Default;
            var capture = new CapturingLogger();
            Logger.Default = capture;
            try
            {
                using var am = new AssetsManager();
                var sf = CreateSyntheticSerializedFile(am, "CAB-td-protos-2022", "2022.3.62f2");

                const int res = 5;
                var heights = new short[res * res];
                for (int i = 0; i < heights.Length; i++) heights[i] = (short)(i * 250);
                var holes = new byte[(res - 1) * (res - 1)];
                Array.Fill(holes, (byte)1);

                byte[] payload = BuildTerrainDataBinary(
                    name: "PrototypeTerrain",
                    is2020_2OrUp: true,
                    is2022_2OrUp: true,
                    patchCount: 64,
                    populateNonEmptyPatch: true,
                    detailPrototypeCount: 5,
                    includeThreeDetailShaders: true,
                    heights: heights,
                    holes: holes,
                    resolution: res,
                    scale: new Vector3(2f, 200f, 2f));

                var td = Assert.IsType<TerrainData>(CreateObject(sf, ClassIDType.TerrainData, 5099, payload));
                Assert.False(td.IsTruncated);
                Assert.True(td.HasValidHeightmap);
                Assert.Equal(res, td.m_Heightmap.m_Resolution);
                Assert.Equal(heights[^1], td.m_Heightmap.m_Heights[^1]);
                Assert.DoesNotContain(capture.Messages, m => m.Contains("fallback triggered", StringComparison.OrdinalIgnoreCase));
            }
            finally
            {
                Logger.Default = prevLogger;
            }
        }

        [Fact]
        public void TerrainData_Unity2019_4_DetailPatchWithBoundsAndRandomRotations_ReadsSequentiallyWithoutFallback()
        {
            var prevLogger = Logger.Default;
            var capture = new CapturingLogger();
            Logger.Default = capture;
            try
            {
                using var am = new AssetsManager();
                var sf = CreateSyntheticSerializedFile(am, "CAB-td-detail-2019", "2019.4.40f1");

                const int res = 5;
                var heights = new short[res * res];
                for (int i = 0; i < heights.Length; i++) heights[i] = (short)(i * 300);
                var holes = new byte[(res - 1) * (res - 1)];
                Array.Fill(holes, (byte)1);

                byte[] payload = BuildTerrainDataBinary(
                    name: "LegacyDetailTerrain",
                    is2020_2OrUp: false,
                    is2022_2OrUp: false,
                    patchCount: 16,
                    populateNonEmptyPatch: true,
                    detailPrototypeCount: 0,
                    includeThreeDetailShaders: false,
                    heights: heights,
                    holes: holes,
                    resolution: res,
                    scale: new Vector3(4f, 100f, 4f));

                var td = Assert.IsType<TerrainData>(CreateObject(sf, ClassIDType.TerrainData, 1001, payload));
                Assert.False(td.IsTruncated);
                Assert.True(td.HasValidHeightmap);
                Assert.Equal(res, td.m_Heightmap.m_Resolution);
                Assert.Equal(heights[^1], td.m_Heightmap.m_Heights[^1]);
                Assert.DoesNotContain(capture.Messages, m => m.Contains("fallback triggered", StringComparison.OrdinalIgnoreCase));
            }
            finally
            {
                Logger.Default = prevLogger;
            }
        }

        [Fact]
        public void TerrainData_Unity6000_5_DetailPatchWithoutBounds_ReadsSequentiallyWithoutFallback()
        {
            var prevLogger = Logger.Default;
            var capture = new CapturingLogger();
            Logger.Default = capture;
            try
            {
                using var am = new AssetsManager();
                var sf = CreateSyntheticSerializedFile(am, "CAB-td-detail-6000", "6000.5.0f1");

                const int res = 5;
                var heights = new short[res * res];
                for (int i = 0; i < heights.Length; i++) heights[i] = (short)(i * 400);
                var holes = new byte[(res - 1) * (res - 1)];
                Array.Fill(holes, (byte)1);

                byte[] payload = BuildTerrainDataBinary(
                    name: "Unity6DetailTerrain",
                    is2020_2OrUp: true,
                    is2022_2OrUp: true,
                    patchCount: 32,
                    populateNonEmptyPatch: false,
                    detailPrototypeCount: 0,
                    includeThreeDetailShaders: true,
                    heights: heights,
                    holes: holes,
                    resolution: res,
                    scale: new Vector3(3f, 300f, 3f));

                var td = Assert.IsType<TerrainData>(CreateObject(sf, ClassIDType.TerrainData, 6005, payload));
                Assert.False(td.IsTruncated);
                Assert.True(td.HasValidHeightmap);
                Assert.Equal(res, td.m_Heightmap.m_Resolution);
                Assert.Equal(heights[^1], td.m_Heightmap.m_Heights[^1]);
                Assert.DoesNotContain(capture.Messages, m => m.Contains("fallback triggered", StringComparison.OrdinalIgnoreCase));
            }
            finally
            {
                Logger.Default = prevLogger;
            }
        }

        [Fact]
        public void AllInactiveScene_AutoEnablesShowInactiveAndPassesFilterAndShadowFilter()
        {
            var item = new Scene3DRenderItem
            {
                Index = 0,
                Name = "InactiveProp",
                HierarchyPath = "Root/Group/InactiveProp",
                IsActive = false,
                IsCollider = false,
                Layer = 0,
                MeshIndex = 0,
                CastShadows = 1,
                WorldMatrix = System.Numerics.Matrix4x4.Identity,
                WorldMin = new System.Numerics.Vector3(-1f, 0f, -1f),
                WorldMax = new System.Numerics.Vector3(1f, 2f, 1f)
            };

            var snapshot = new Scene3DPreviewSnapshot
            {
                SceneTitle = "AllInactiveScene",
                Items = new List<Scene3DRenderItem> { item },
                Layers = new List<SceneLayerSummary> { new(0, "Default", 1) },
                BoundsMin = item.WorldMin,
                BoundsMax = item.WorldMax,
                FocusBoundsMin = item.WorldMin,
                FocusBoundsMax = item.WorldMax
            };

            var vm = new Scene3DPreviewViewModel();
            vm.LoadSnapshot(snapshot);

            Assert.True(vm.ShowInactiveObjects);
            var filters = vm.CreateFilterOptions();
            Assert.True(filters.ShowInactiveObjects);
            Assert.True(Scene3DSceneBuilder.PassesFilter(item, filters));
            Assert.True(Scene3DSceneBuilder.PassesShadowCasterFilter(item, filters));

            var vis = vm.EvaluateCurrentScene(null);
            Assert.Single(vis.VisibleItems);
        }

        private static byte[] BuildTerrainDataBinary(
            string name,
            bool is2020_2OrUp,
            bool is2022_2OrUp,
            int patchCount,
            bool populateNonEmptyPatch,
            int detailPrototypeCount,
            bool includeThreeDetailShaders,
            short[] heights,
            byte[] holes,
            int resolution,
            Vector3 scale)
        {
            using var ms = new MemoryStream();
            using var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);

            var nameBytes = Encoding.UTF8.GetBytes(name);
            bw.Write(nameBytes.Length);
            bw.Write(nameBytes);
            Align(bw);

            // SplatDatabase (2018.3+)
            bw.Write(1); // m_TerrainLayers
            bw.Write(0); bw.Write(10L);
            bw.Write(1); // m_AlphaTextures
            bw.Write(0); bw.Write(20L);
            bw.Write(512); // m_AlphamapResolution
            bw.Write(1024); // m_BaseMapResolution

            // DetailDatabase.m_Patches
            bw.Write(patchCount);
            for (int i = 0; i < patchCount; i++)
            {
                if (!is2020_2OrUp)
                {
                    // Legacy 24-byte AABB bounds
                    bw.Write(0f); bw.Write(0f); bw.Write(0f);
                    bw.Write(1f); bw.Write(1f); bw.Write(1f);
                }

                if (populateNonEmptyPatch && i == 0)
                {
                    bw.Write(2); // layerIndices count
                    bw.Write((byte)0);
                    bw.Write((byte)1);
                    Align(bw);

                    bw.Write(3); // numberOfObjects count
                    bw.Write((byte)4);
                    bw.Write((byte)5);
                    bw.Write((byte)6);
                    Align(bw);
                }
                else
                {
                    bw.Write(0); // layerIndices
                    bw.Write(0); // numberOfObjects
                }
            }

            // m_DetailPrototypes
            bw.Write(detailPrototypeCount);
            for (int p = 0; p < detailPrototypeCount; p++)
            {
                // Fixed 116-byte Unity 2022.2–2022.3 DetailPrototype (2 PPtrs + 92 bytes)
                bw.Write(new byte[116]);
            }

            // m_PatchCount + m_PatchSamples
            bw.Write(32);
            bw.Write(32);

            // m_RandomRotations (Unity < 2020.2 only)
            if (!is2020_2OrUp)
            {
                bw.Write(1);
                bw.Write(0f); bw.Write(1f); bw.Write(0f);
            }

            // WavingGrassTint (16) + Strength/Amount/Speed (12)
            bw.Write(0.7f); bw.Write(0.6f); bw.Write(0.5f); bw.Write(0f);
            bw.Write(0.5f); bw.Write(0.5f); bw.Write(0.5f);

            if (is2022_2OrUp)
            {
                bw.Write(0); // m_DetailScatterMode (serialized before m_TreeInstances on Unity 2022.2+)
            }

            bw.Write(0); // m_TreeInstances
            bw.Write(0); // m_TreePrototypes
            bw.Write(0); // m_PreloadTextureAtlasData

            if (includeThreeDetailShaders)
            {
                bw.Write(1); bw.Write(656L); // m_DetailBillboardShader
                bw.Write(1); bw.Write(714L); // m_DetailMeshLitShader
                bw.Write(1); bw.Write(705L); // m_DetailMeshGrassShader
            }

            // Heightmap (2019.3+)
            bw.Write(heights.Length);
            foreach (var h in heights) bw.Write(h);
            Align(bw);

            bw.Write(holes.Length);
            bw.Write(holes);
            Align(bw);

            bw.Write(0); // m_HolesLOD
            bw.Write(true); bw.Write(new byte[3]); // m_EnableHolesTextureCompression + align
            bw.Write(0); // m_PrecomputedError
            bw.Write(0); // m_MinMaxPatchHeights
            bw.Write(resolution);
            bw.Write(1); // m_Levels
            bw.Write(scale.X); bw.Write(scale.Y); bw.Write(scale.Z);
            bw.Write(0); // m_PreloadShaders

            return ms.ToArray();
        }

        private static void Align(BinaryWriter bw)
        {
            var mod = bw.BaseStream.Position % 4;
            if (mod != 0)
            {
                for (int i = 0; i < 4 - mod; i++) bw.Write((byte)0);
            }
        }

        private static SerializedFile CreateSyntheticSerializedFile(AssetsManager am, string fileName, string unityVersion)
        {
            var sf = (SerializedFile)RuntimeHelpers.GetUninitializedObject(typeof(SerializedFile));
            sf.assetsManager = am;
            sf.fileName = fileName;
            sf.fullName = fileName;
            sf.originalPath = fileName;
            sf.header = new SerializedFileHeader { m_Version = SerializedFileFormatVersion.LargeFilesSupport };
            sf.m_TargetPlatform = BuildTarget.StandaloneWindows64;
            sf.m_Externals = new List<FileIdentifier>();
            sf.m_Types = new List<SerializedType>();
            sf.m_Objects = new List<ObjectInfo>();
            sf.Objects = new List<Object>();
            sf.ObjectsDic = new Dictionary<long, Object>();
            sf.ObjectInfoDic = new Dictionary<long, ObjectInfo>();
            sf.SetVersion(unityVersion);
            am.assetsFileList.Add(sf);
            return sf;
        }

        private static Object CreateObject(SerializedFile sf, ClassIDType type, long pathId, byte[] payload)
        {
            var ms = new MemoryStream(payload);
            var br = new EndianBinaryReader(ms, EndianType.LittleEndian);
            var info = new ObjectInfo
            {
                m_PathID = pathId,
                byteStart = 0,
                byteSize = (uint)payload.Length,
                classID = (int)type,
                serializedType = new SerializedType { classID = (int)type }
            };
            var reader = new ObjectReader(br, sf, info);
            var obj = new TerrainData(reader);
            sf.Objects.Add(obj);
            sf.ObjectsDic[pathId] = obj;
            return obj;
        }
    }
}

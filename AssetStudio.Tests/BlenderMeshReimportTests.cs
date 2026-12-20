#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using AssetStudio.Editing;
using Xunit;

namespace AssetStudio.Tests;

public sealed class BlenderMeshReimportTests
{
    [Fact]
    public void RealBlenderSparseFixture_ImportsEightUvsSparseMorphsAndFiveInfluences()
    {
        string fixture = Path.Combine(
            SyntheticSerializedFile.LocateRepositoryRoot(),
            "AssetStudio.Tests", "Fixtures", "Blender", "real-roundtrip",
            "blender_roundtrip_sparse.glb");

        Assert.True(File.Exists(fixture), $"Missing Blender fixture: {fixture}");
        var spec = GltfMeshImporter.LoadFromFile(fixture);

        Assert.Equal(100, spec.VertexCount);
        Assert.Equal(486, spec.Indices.Length);
        Assert.Single(spec.SubMeshes);
        // glTF stores four entries per JOINTS_n/WEIGHTS_n set. Blender emits
        // two sets, so the fixed payload width is eight while only three or
        // five entries carry positive weights on each vertex.
        Assert.Equal(8, spec.InfluencesPerVertex);
        Assert.Equal(5, spec.BindPoses.Length);
        Assert.Equal(5, spec.BonePaths.Length);
        Assert.Equal(100 * 8, spec.BoneIndices!.Length);
        Assert.Equal(100 * 8, spec.BoneWeights!.Length);

        for (int channel = 0; channel < 8; channel++)
        {
            var uv = spec.GetUV(channel);
            Assert.NotNull(uv);
            Assert.Equal(100 * 2, uv!.Length);
            Assert.Contains(uv, value => MathF.Abs(value) > 1e-5f);
        }

        Assert.Equal(new[] { "Lift", "Curl" }, spec.BlendShapes.Select(shape => shape.Name).ToArray());
        foreach (var shape in spec.BlendShapes)
        {
            Assert.NotNull(shape.Positions);
            Assert.Equal(100 * 3, shape.Positions!.Length);
            Assert.Contains(shape.Positions, value => MathF.Abs(value) > 1e-5f);
        }

        for (int vertex = 0; vertex < spec.VertexCount; vertex++)
        {
            float sum = 0f;
            int positiveInfluences = 0;
            int offset = vertex * spec.InfluencesPerVertex;
            for (int influence = 0; influence < spec.InfluencesPerVertex; influence++)
            {
                Assert.InRange(spec.BoneIndices[offset + influence], 0u, (uint)spec.BindPoses.Length - 1u);
                float weight = spec.BoneWeights[offset + influence];
                Assert.True(float.IsFinite(weight) && weight >= 0f, $"Invalid weight at vertex {vertex}");
                if (weight > 0f) positiveInfluences++;
                sum += weight;
            }
            Assert.Contains(positiveInfluences, new[] { 3, 5 });
            Assert.Equal(1f, sum, 5);
        }
    }

    [Theory]
    [InlineData("6000.3", "lz4", -8175826241949637452L, true)]
    [InlineData("6000.5", "raw-notypetree", 363333855190804248L, false)]
    public void RebuildsTopologyMorphsBonesAndEightUVs(string version, string variant, long pathId, bool variable)
    {
        var directory = Directory.CreateTempSubdirectory("mesh-deformation-");
        try
        {
            string input = Path.Combine(SyntheticSerializedFile.LocateRepositoryRoot(), "AssetStudio.Tests", "Fixtures",
                "Unity", version, "fixture", "StandaloneWindows64", variant, "fixture");
            var gltf = WriteGltf(directory.FullName, variable);
            var spec = GltfMeshImporter.LoadFromFile(gltf, writeToStreamedResS: variable);
            Assert.Equal(6, spec.VertexCount);
            Assert.Equal(2, spec.SubMeshes.Length);
            Assert.Equal(variable ? 8 : 4, spec.InfluencesPerVertex);
            Assert.Equal("Root/Finger4", spec.BonePaths[4]);
            Assert.Equal(-1.5f, spec.BindPoses[0].M03);
            Assert.Equal(-0.75f, spec.BlendShapes[0].Positions![3]);
            Assert.Equal(-0.75f, spec.BlendShapes[0].Positions![12]);
            string output = Path.Combine(directory.FullName, "changed.bundle");
            MeshEditor.WriteBundleEditedCopy(input, "CAB-5976fa93cd5840156543c9067460ab4e", pathId, spec, output);
            using var manager = new AssetsManager();
            manager.LoadFiles(output);
            var mesh = Assert.Single(manager.assetsFileList).Objects.OfType<Mesh>().Single(m => m.m_PathID == pathId);
            mesh.EnsureProcessed();
            Assert.Equal(new uint[] { 0, 2, 1, 3, 5, 4 }, mesh.m_Indices);
            for (int uv = 0; uv < 8; uv++)
            {
                Assert.Equal(uv / 8f, mesh.GetUV(uv)![0]);
                Assert.Equal(.75f, mesh.GetUV(uv)![1]);
            }
            Assert.Equal(5, mesh.m_BindPose!.Length);
            Assert.Equal(-1.5f, mesh.m_BindPose[0].M03);
            Assert.Equal("Smile", Assert.Single(mesh.m_Shapes!.channels).name);
            Assert.Equal(new uint[] { 1, 4 }, mesh.m_Shapes.vertices.Select(v => v.index));
            Assert.Equal(-.75f, mesh.m_Shapes.vertices[1].vertex.X);
            Assert.Equal(-.5f, mesh.m_Shapes.vertices[1].normal.X);
            Assert.Equal(.25f, mesh.m_Shapes.vertices[1].tangent.Z);
            Assert.Equal(variable ? 5 : 4, mesh.m_Skin![0].boneIndex.Length);
            Assert.Equal(variable ? 4 : 3, mesh.m_Skin[0].boneIndex[^1]);
            Assert.Equal(variable ? .2f : .25f, mesh.m_Skin[0].weight[^1], 5);
            if (variable)
            {
                // Six vertices, seven absolute offsets, then five packed UNorm16/UInt16 pairs per vertex.
                var words = mesh.m_VariableBoneCountWeights;
                Assert.Equal(new uint[] { 7, 12, 17, 22, 27, 32, 37 }, words[..7]);
                Assert.Equal(37, words.Length);
                for (int i = 7; i < words.Length; i++)
                    Assert.Equal((0x3333u << 16) | (uint)((i - 7) % 5), words[i]);
            }
            else Assert.Empty(mesh.m_VariableBoneCountWeights);

            // Reorder the imported joint table without changing the target renderer's slots.
            var reordered = GltfMeshImporter.LoadFromFile(WriteGltf(directory.FullName, variable, reverse: true));
            string second = Path.Combine(directory.FullName, "reordered.bundle");
            MeshEditor.WriteBundleEditedCopy(output, "CAB-5976fa93cd5840156543c9067460ab4e", pathId, reordered, second);
            using var secondManager = new AssetsManager();
            secondManager.LoadFiles(second);
            var result = Assert.Single(secondManager.assetsFileList).Objects.OfType<Mesh>().Single(m => m.m_PathID == pathId);
            result.EnsureProcessed();
            Assert.Equal(mesh.m_BoneNameHashes, result.m_BoneNameHashes);
            Assert.Equal(4, result.m_Skin![0].boneIndex[0]);
            Assert.Equal(-1.5f, result.m_BindPose![4].M03);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData("missingWeights")]
    [InlineData("badJoint")]
    [InlineData("badSparse")]
    [InlineData("wrongCount")]
    [InlineData("uvOverflow")]
    public void RejectsIncompleteOrUnrepresentableBlenderData(string defect)
    {
        var directory = Directory.CreateTempSubdirectory("mesh-invalid-");
        try
        {
            string gltf = WriteGltf(directory.FullName, true, defect);
            Assert.Throws<InvalidDataException>(() => GltfMeshImporter.LoadFromFile(gltf));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    private static string WriteGltf(string directory, bool variable, string? defect = null, bool reverse = false)
    {
        using var bytes = new MemoryStream();
        using var writer = new BinaryWriter(bytes);
        var views = new List<object>();
        var accessors = new List<object>();
        int View(byte[] data)
        {
            while (bytes.Position % 4 != 0) writer.Write((byte)0);
            views.Add(new { buffer = 0, byteOffset = bytes.Position, byteLength = data.Length });
            writer.Write(data);
            return views.Count - 1;
        }
        static byte[] Floats(params float[] values) => values.SelectMany(BitConverter.GetBytes).ToArray();
        int Attribute(string type, byte[] data, int componentType = 5126, int count = 3)
        {
            accessors.Add(new { bufferView = View(data), componentType, count, type });
            return accessors.Count - 1;
        }
        var attrs = new Dictionary<string, int>
        {
            ["POSITION"] = Attribute("VEC3", Floats(0,0,0, 1,0,0, 0,1,0)),
            ["NORMAL"] = Attribute("VEC3", Floats(0,0,1, 0,0,1, 0,0,1)),
            ["TANGENT"] = Attribute("VEC4", Floats(1,0,0,1, 1,0,0,1, 1,0,0,1)),
            ["JOINTS_0"] = Attribute("VEC4", [(byte)(defect == "badJoint" ? 5 : 0),1,2,3, 0,1,2,3, 0,1,2,3], 5121),
            ["WEIGHTS_0"] = Attribute("VEC4", Floats(Enumerable.Repeat(variable ? .2f : .25f, 12).ToArray()))
        };
        if (variable)
        {
            attrs["JOINTS_1"] = Attribute("VEC4", [4,0,0,0, 4,0,0,0, 4,0,0,0], 5121);
            if (defect != "missingWeights")
                attrs["WEIGHTS_1"] = Attribute("VEC4", Floats(.2f,0,0,0, .2f,0,0,0, .2f,0,0,0));
        }
        for (int i = 0; i < (defect == "uvOverflow" ? 9 : 8); i++)
            attrs[$"TEXCOORD_{i}"] = Attribute("VEC2", Floats(i/8f,.25f, 1,0, 0,1), count: defect == "wrongCount" ? 2 : 3);
        int sparse = accessors.Count;
        accessors.Add(new
        {
            componentType = 5126, count = 3, type = "VEC3",
            sparse = new
            {
                count = 1,
                indices = new { bufferView = View([(byte)(defect == "badSparse" ? 3 : 1)]), componentType = 5121 },
                values = new { bufferView = View(Floats(.75f, 0, 0)) }
            }
        });
        var primitive = new
        {
            attributes = attrs,
            targets = new[] { new
            {
                POSITION = sparse,
                NORMAL = Attribute("VEC3", Floats(0,0,0, .5f,0,0, 0,0,0)),
                TANGENT = Attribute("VEC3", Floats(0,0,0, 0,0,.25f, 0,0,0))
            } }
        };
        float[] matrices = new float[5 * 16];
        for (int i = 0; i < matrices.Length; i += 16)
            matrices[i] = matrices[i+5] = matrices[i+10] = matrices[i+15] = 1;
        matrices[12] = 1.5f;
        int poses = Attribute("MAT4", Floats(matrices), count: 5);
        var data = new
        {
            asset = new { version = "2.0" },
            buffers = new[] { new { byteLength = bytes.Length, uri = "data:application/octet-stream;base64," + Convert.ToBase64String(bytes.ToArray()) } },
            bufferViews = views,
            accessors,
            meshes = new[] { new { name = "Edited", extras = new { targetNames = new[] { "Smile" } }, primitives = new[] { primitive, primitive } } },
            nodes = new object[]
            {
                new { mesh = 0, skin = 0 }, new { name = "Root", children = new[] { 2, 3, 4, 5 } },
                new { name = "Finger1" }, new { name = "Finger2" }, new { name = "Finger3" }, new { name = "Finger4" }
            },
            skins = new[] { new { inverseBindMatrices = poses, skeleton = 1, joints = reverse ? new[] { 5, 4, 3, 2, 1 } : new[] { 1, 2, 3, 4, 5 } } }
        };
        string file = Path.Combine(directory, "model.gltf");
        File.WriteAllText(file, JsonSerializer.Serialize(data));
        return file;
    }
}

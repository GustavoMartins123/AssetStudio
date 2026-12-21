using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using Xunit;

namespace AssetStudio.Tests;

public sealed class MeshExportPipelineTests
{
    [Theory]
    [InlineData(0, 1, 2, 3, 6, 3, 4, 5)]
    [InlineData(0, 1, 5, 3, 6, 0, 1, 5)]
    [InlineData(3, 4, 5, -3, 6, 0, 1, 2)]
    [InlineData(65534, 65535, 65536, 0, 65537, 65534, 65535, 65536)]
    public void BothRepresentationsResolveWholeTriangles(int a, int b, int c, int baseVertex, int vertexCount,
        int expectedA, int expectedB, int expectedC)
    {
        var face = new ImportedFace { VertexIndices = [a, b, c] };
        Assert.True(ImportedMeshTriangles.TryResolve(face, baseVertex, vertexCount, out int x, out int y, out int z));
        Assert.Equal((expectedA, expectedB, expectedC), (x, y, z));
        Assert.True(ImportedMeshTriangles.TryResolve(a, b, c, baseVertex, vertexCount, out x, out y, out z));
        Assert.Equal((expectedA, expectedB, expectedC), (x, y, z));
    }

    [Fact]
    public void FlatIndicesAreBorrowedUntilMirroredWithoutChangingTheSource()
    {
        var source = new ImportedFlatMeshData
        {
            VertexCount = 5,
            Indices = [99, 0, 2, 1, 2, 3, 4, 99],
            Submeshes = [new ImportedFlatSubmesh { IndexOffset = 1, IndexCount = 15, Material = "Blue" }]
        };
        var mesh = new ImportedMesh { FlatData = source };
        var primitives = GltfMeshPrimitives.Collect(mesh, source, source.VertexCount,
            new Dictionary<string, int> { ["Blue"] = 7 });
        var primitive = Assert.Single(primitives);
        Assert.Null(primitive.Indices);
        Assert.Equal(new ReadOnlyMemory<int>(source.Indices, 1, 6), primitive.FlatIndices);
        Assert.Equal(4, primitive.MaxIndex);
        Assert.Equal(7, primitive.MaterialIndex);
        var mirrored = primitive.ReverseWinding();
        Assert.Equal(new[] { 0, 1, 2, 2, 4, 3 }, mirrored.Indices);
        Assert.True(mirrored.FlatIndices.IsEmpty);
        Assert.Equal(new[] { 99, 0, 2, 1, 2, 3, 4, 99 }, source.Indices);
        Assert.Same(source, mesh.FlatData);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void InvalidFacesAreExcludedFromEveryLayerAndDoNotShiftMaterialSlots(bool flat)
    {
        var mesh = new ImportedMesh { hasUV = [true] };
        if (flat)
        {
            mesh.FlatData = new ImportedFlatMeshData
            {
                VertexCount = 5,
                Positions = new float[15],
                Indices = [0, 1, 2, 3, 4, 12, 4, 2, 0],
                Submeshes =
                [
                    new ImportedFlatSubmesh { IndexCount = 6, BaseVertex = 2, Material = "A" },
                    new ImportedFlatSubmesh { IndexOffset = 6, IndexCount = 3, Material = "B" }
                ]
            };
        }
        else
        {
            mesh.VertexList = [new(), new(), new(), new(), new()];
            mesh.SubmeshList =
            [
                new ImportedSubmesh
                {
                    Material = "A", BaseVertex = 2,
                    FaceList = [new() { VertexIndices = [0, 1, 2] }, new() { VertexIndices = [3, 4, 12] }, new() { VertexIndices = [1] }]
                },
                new ImportedSubmesh { Material = "B", FaceList = [new() { VertexIndices = [4, 2, 0] }] }
            ];
        }

        var prim = GltfMeshPrimitives.Collect(mesh, mesh.FlatData, 5, new Dictionary<string, int> { ["A"] = 6 });
        Assert.Equal(2, prim.Count);
        Assert.Equal(new[] { 2, 3, 4 }, prim[0].Indices);
        Assert.Equal(6, prim[0].MaterialIndex);
        Assert.Null(prim[1].MaterialIndex);
        Assert.Equal(4, prim[1].MaxIndex);

        var geometry = new FbxGeometryWriter(mesh, mesh.FlatData, flat ? null : mesh.VertexList, 5);
        Assert.Equal(flat ? 2 : 3, geometry.Triangles(0).RawFaceCount);
        using var bytes = new MemoryStream();
        using (var writer = FbxStreamWriter.CreateAscii(bytes, 7400, baseIndent: 0, leaveOpen: true))
        {
            var slots = geometry.WriteLayers(writer, [1, 1], 2);
            Assert.Equal(new[] { "A", "B" }, slots);
        }
        var document = Encoding.UTF8.GetString(bytes.ToArray()).Replace("\t", "");
        Assert.Contains("PolygonVertexIndex: *6 {\na: 2,3,-5,4,2,-1\n", document);
        Assert.Contains("UVIndex: *6 {\na: 2,3,4,4,2,0\n", document);
        Assert.Contains("Materials: *2 {\na: 0,1\n", document);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void OutputOwnershipDistinguishesStagedAndStandaloneFiles(bool staged, bool complete)
    {
        var root = Directory.CreateTempSubdirectory("fbx-ownership-");
        try
        {
            string final = Path.Combine(root.FullName, "object.fbx");
            string partial = Path.Combine(root.FullName, "object.tmp");
            using (var output = new FbxDocumentOutput(final, staged ? _ => partial : null))
            {
                output.OpenBinary(7500, true).WriteFileHeader();
                if (complete)
                    output.Complete();
            }

            Assert.Equal(!staged && complete, File.Exists(final));
            Assert.Equal(staged, File.Exists(partial));
            if (staged || complete)
            {
                using var file = File.Open(staged ? partial : final, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
                Assert.True(file.Length > 0);
            }
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AsciiObjectSpoolIsReleasedEvenBeforeFinalization(bool finish)
    {
        string? temporary;
        using (var output = new FbxDocumentOutput("model.fbx", null))
        {
            var writer = output.OpenAsciiObjects(7400);
            temporary = output.TempObjectsPath;
            Assert.NotNull(temporary);
            writer.WriteEmptyNode("Objects");
            if (finish)
                Assert.True(output.FinishAsciiObjects().Length > 0);
        }
        Assert.False(File.Exists(temporary));
    }

    [Fact]
    public void NegativeIndexOffsetAndNullSubmeshSafelyYieldZeroTriangles()
    {
        int[] indices = [0, 1, 2, 3, 4, 5];
        var negativeOffset = new ImportedFlatSubmesh { IndexOffset = -1, IndexCount = 6, Material = "Neg" };
        var minOffset = new ImportedFlatSubmesh { IndexOffset = int.MinValue, IndexCount = 6, Material = "Min" };
        var pastEndOffset = new ImportedFlatSubmesh { IndexOffset = indices.Length, IndexCount = 6, Material = "End" };

        foreach (var sub in new[] { negativeOffset, minOffset, pastEndOffset })
        {
            var triangles = new ImportedMeshTriangles(sub, indices, vertexCount: 6);
            Assert.Equal(0, triangles.RawFaceCount);
            Assert.False(triangles.TryBorrowIndices(out _, out _));
            int count = 0;
            foreach (var _ in triangles)
            {
                count++;
            }
            Assert.Equal(0, count);
        }

        var mesh = new ImportedMesh
        {
            FlatData = new ImportedFlatMeshData
            {
                VertexCount = 6,
                Positions = new float[18],
                Indices = indices,
                Submeshes = [null!, negativeOffset, minOffset]
            }
        };

        Assert.Empty(GltfMeshPrimitives.Collect(mesh, mesh.FlatData, 6, new Dictionary<string, int>()));

        var geometry = new FbxGeometryWriter(mesh, mesh.FlatData, null, 6);
        Assert.Equal(3, geometry.SubmeshCount);
        Assert.Equal(string.Empty, geometry.Material(0));
        Assert.Equal(0, geometry.Triangles(0).RawFaceCount);
        Assert.Equal(0, geometry.Triangles(1).RawFaceCount);
        Assert.Equal(0, geometry.Triangles(2).RawFaceCount);

        using var bytes = new MemoryStream();
        using var writer = FbxStreamWriter.CreateAscii(bytes, 7400, baseIndent: 0, leaveOpen: true);
        var slots = geometry.WriteLayers(writer, [0, 0, 0], 0);
        Assert.NotNull(slots);
    }
}

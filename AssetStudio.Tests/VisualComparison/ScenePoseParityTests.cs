#nullable enable
using System;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using AssetStudio.Avalonia;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.Services.VisualComparison;
using AssetStudio.Models;
using Xunit;
using Xunit.Abstractions;
using BoneTransform = OpenTK.Mathematics.Matrix4;
using PreviewPoint = OpenTK.Mathematics.Vector3;
using Mat4 = System.Numerics.Matrix4x4;
using Vec3 = System.Numerics.Vector3;
using Vec4 = System.Numerics.Vector4;

namespace AssetStudio.Tests.VisualComparison;

[Collection("ProjectCloseMemoryRelease")]
public sealed class ScenePoseParityTests(ITestOutputHelper output)
{
    private const int Width = 288;
    private const int Height = 96;

    [Fact]
    public void MeshPreviewAndSceneKeepSubmeshAttributesAndWinding()
    {
        var mesh = CreateQuad();
        var packed = Scene3DMeshGeometryBuilder.BuildFromMesh(mesh);
        var prepared = ShaderPreviewRenderer.BuildSceneMeshVertices(mesh);
        Assert.Equal(new uint[] { 0, 1, 2, 0, 2, 3 }, prepared.Indices);
        Assert.Equal(4, prepared.Vertices.Length);
        for (int i = 0; i < 4; i++)
        {
            float x = i is 1 or 2 ? .5f : -.5f;
            float y = i >= 2 ? .5f : -.5f;
            int offset = i * Scene3DMeshGeometryBuilder.VertexFloatStride;
            Assert.Equal(-x, packed.InterleavedPosNormUv[offset]);
            Assert.Equal(y, packed.InterleavedPosNormUv[offset + 1]);
            var v = prepared.Vertices[i];
            Assert.Equal(new Vec4(x, y, 0, 1), v.Position);
            Assert.Equal(new Vec4(0, 0, -1, 0), v.Normal);
            Assert.Equal(new Vec4(1, 0, 0, -1), v.Tangent);
            Assert.Equal(new Vec4(x + .5f, y + .5f, 0, 0), v.Uv);
            Assert.Equal(new Vec4(i * .25f, .5f, .75f, 1), v.Color);
        }

        var slice = ShaderPreviewRenderer.BuildSceneMeshVertices(mesh, firstSubMesh: 1, subMeshCount: 1);
        Assert.Equal(3, slice.Indices.Length);
        Assert.Equal(new[] { prepared.Vertices[0], prepared.Vertices[2], prepared.Vertices[3] },
            slice.Indices.Select(index => slice.Vertices[index]));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void BoneAndMorphPoseSurvivesPauseSeekAndHistoryReset(bool scalar)
    {
        var mesh = CreateQuad();
        ConfigureBones(mesh);
        var initial = (float[])mesh.m_Vertices!.Clone();
        var weights = Scene3DGpuSkinningWeightTable.FromMeshWeights(mesh.m_Skin, 4);
        using var session = new Scene3DGpuSkinningBufferSet(weights, initial, mesh.m_Normals, mesh.m_Tangents, 2);
        float[] previous = initial;
        foreach (var (offset, shape, reset) in new[]
        {
            (0f, 0f, true), (.5f, 0f, false), (.5f, .5f, false),
            (.5f, .5f, false), (0f, 1f, true), (0f, 0f, false)
        })
        {
            var morph = CreateMorph(mesh, shape);
            float[] source = (float[])initial.Clone();
            morph.Apply(0, source, null);
            float[] positions = new float[12], normals = new float[12], tangents = new float[16];
            session.EvaluateAndUpload([Mat4.Identity, Mat4.CreateTranslation(offset, 0, 0)],
                source, [], [], positions, normals, tangents, resetHistory: reset, forceScalar: scalar);
            var preview = PreviewPose(mesh, offset, morph);
            for (int i = 0; i < 4; i++)
            {
                // The second bone moves the left and right edges by a quarter and three quarters.
                float x = i is 1 or 2 ? .5f + .75f * offset : -.5f + .25f * offset;
                float y = i >= 2 ? .5f + .5f * shape : -.5f;
                var expected = new Vec3(x, y, 0);
                var deformed = session.DeformedVertices[i];
                Assert.Equal(expected, deformed.Position);
                Assert.Equal(expected, new Vec3(positions.AsSpan(i * 3, 3)));
                Assert.Equal(new PreviewPoint(x, y, 0), preview[i]);
                Assert.Equal(reset ? expected : new Vec3(previous.AsSpan(i * 3, 3)), deformed.PreviousPosition);
                Assert.Equal(-Vec3.UnitZ, deformed.Normal);
                Assert.Equal(new Vec4(1, 0, 0, -1), deformed.Tangent);
            }
            Assert.Equal(mesh.m_Normals, normals);
            Assert.Equal(mesh.m_Tangents, tangents);
            Assert.Equal(initial, mesh.m_Vertices);
            previous = positions;
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void NegativeScalePreservesTheFifthInfluenceAndFlipsTangentHandedness(bool scalar)
    {
        var mesh = CreateQuad();
        var table = Scene3DGpuSkinningWeightTable.FromVariableInfluences(
        [
            new (int, float)[] { (0, 1) },
            new (int, float)[] { (0, .5f), (1, .5f) },
            new (int, float)[] { (3, .25f), (1, .25f), (0, .25f), (2, .25f) },
            new (int, float)[] { (0, .125f), (1, .125f), (2, .25f), (3, .25f), (4, .25f) }
        ]);
        Assert.Equal(5, table.MaxInfluencesPerVertex);
        using var skin = new Scene3DGpuSkinningBufferSet(table, mesh.m_Vertices, mesh.m_Normals, mesh.m_Tangents, 5);
        var transforms = Enumerable.Range(0, 5).Select(i => Mat4.CreateScale(-1, 1, 1) *
            Mat4.CreateTranslation(i, 0, 0)).ToArray();
        skin.EvaluateAndUpload(transforms, [], [], [], [], [], [], forceScalar: scalar);
        float[] expectedX = [.5f, 0, 1, 2.875f];
        for (int i = 0; i < skin.VertexCount; i++)
        {
            var v = skin.DeformedVertices[i];
            Assert.Equal(new Vec3(expectedX[i], i < 2 ? -.5f : .5f, 0), v.Position);
            Assert.Equal(new Vec4(-1, 0, 0, 1), v.Tangent);
            Assert.Equal(-Vec3.UnitZ, v.Normal);
        }
    }

    public static TheoryData<ShaderPreviewBackendKind> DesktopBackends
    {
        get
        {
            var cases = new TheoryData<ShaderPreviewBackendKind>();
            if (OperatingSystem.IsWindows())
            {
                cases.Add(ShaderPreviewBackendKind.Direct3D11);
                cases.Add(ShaderPreviewBackendKind.Direct3D12);
            }
            cases.Add(ShaderPreviewBackendKind.Vulkan);
            cases.Add(ShaderPreviewBackendKind.OpenGL);
            return cases;
        }
    }

    [Theory]
    [MemberData(nameof(DesktopBackends))]
    public void FixedPosesCoverTheExpectedPixelsOnEachDesktopBackend(ShaderPreviewBackendKind api)
    {
        var scene = CreatePoseScene();
        var service = new Scene3DVisualCaptureService();
        bool software = GraphicsTestProfile.Software;
        var capture = service.CaptureSyntheticScene(scene,
            new VisualCaptureRequest(api, Width: Width, Height: Height, CaptureIdBuffers: true, ForceSoftware: software,
                DiagnosticMode: Scene3DDiagnosticBufferMode.ObjectId, AnimationTimeSeconds: .5f));
        output.WriteLine($"{api} {capture.Conditions.BackendDeviceName} software={capture.Conditions.IsSoftwareBackend}, " +
            $"synthetic material draws={capture.FallbackPbrDrawCount}, original shader draws={capture.RealShaderDrawCount}");
        Assert.Equal(api, capture.Conditions.BackendKind);
        if (software)
            Assert.True(capture.Conditions.IsSoftwareBackend);
        if (Environment.GetEnvironmentVariable("ASSETSTUDIO_REQUIRE_POSE_HARDWARE") == "1")
            Assert.False(capture.Conditions.IsSoftwareBackend);
        Assert.Equal(3, capture.RenderedDrawCount);
        Assert.Equal(3, capture.FallbackPbrDrawCount);
        var ids = Assert.IsType<int[]>(capture.ObjectIdBuffer);
        var materials = Assert.IsType<int[]>(capture.MaterialIdBuffer);
        Assert.Equal(Width * Height, ids.Length);
        Assert.Equal(Width * Height, materials.Length);
        // Orthographic projection covers six by two units. Coordinates are in pixel edges.
        for (int p = 0; p < ids.Length; p++)
        {
            int x = p % Width, y = p / Width;
            int id = (x, y) switch
            {
                (>= 24 and < 72, >= 24 and < 72) => 1,
                (>= 126 and < 186, >= 24 and < 72) => 2,
                (>= 216 and < 264, >= 12 and < 72) => 3,
                _ => 0
            };
            if (ids[p] != id || materials[p] != (id == 0 ? 0 : id + 10))
                Assert.Fail($"{api} at ({x},{y}) expected object {id}, got {ids[p]}, material {materials[p]}.");
        }
    }

    private static SyntheticVisualReferenceScene CreatePoseScene()
    {
        var mesh = CreateQuad();
        var rest = ShaderPreviewRenderer.BuildSceneMeshVertices(mesh);
        ConfigureBones(mesh);
        var table = Scene3DGpuSkinningWeightTable.FromMeshWeights(mesh.m_Skin, 4);
        using var skin = new Scene3DGpuSkinningBufferSet(table, mesh.m_Vertices, mesh.m_Normals, mesh.m_Tangents, 2);
        float[] positions = new float[12];
        skin.EvaluateAndUpload([Mat4.Identity, Mat4.CreateTranslation(.5f, 0, 0)], [], [], [], positions, [], []);
        var animated = ShaderPreviewRenderer.BuildSceneMeshVertices(mesh, positionOverride: positions);
        float[] lifted = (float[])mesh.m_Vertices!.Clone();
        CreateMorph(mesh, .5f).Apply(0, lifted, null);
        var morphed = ShaderPreviewRenderer.BuildSceneMeshVertices(mesh, positionOverride: lifted);
        var poses = new[] { rest, animated, morphed };
        var reference = SyntheticVisualReferenceBuilder.BuildSingleProbeCalibrationScene(
            VisualReferenceProbeKind.AnimatedCharacters, Width, Height, .5f);
        return reference with
        {
            Camera = reference.Camera with { Orthographic = true, OrthographicSize = 1f },
            Meshes = poses.Select((pose, i) => new SyntheticMeshAsset(i + 1, pose.Vertices, pose.Indices)).ToArray(),
            Materials = poses.Select((_, i) => new SyntheticMaterialAsset(i + 10,
                new FallbackPbrMaterialData(Vec4.One, Vec4.Zero, new Vec4(1, 1, 0, 0), IsUnlit: true))).ToArray(),
            Draws = poses.Select((_, i) => new SyntheticSceneDraw(i, i + 10, i + 1,
                Mat4.CreateTranslation(2 * (i - 1), 0, 0), -reference.Camera.Position[2],
                WorldCenterUnity: new Vec3(2 * (i - 1), 0, 0), WorldBoundsExtentUnity: Vec3.One)).ToArray()
        };
    }

    private static PreviewPoint[] PreviewPose(Mesh mesh, float offset, Scene3DBlendShapes morph)
    {
        var vertices = new PreviewPoint[4];
        var normals = new PreviewPoint[4];
        var min = new PreviewPoint(float.PositiveInfinity, float.PositiveInfinity, float.PositiveInfinity);
        var max = new PreviewPoint(float.NegativeInfinity, float.NegativeInfinity, float.NegativeInfinity);
        Assert.True(MeshPreviewControl.SkinSingleFrameVerticesAndNormals(
            mesh, [new(-.5f, -.5f, 0), new(.5f, -.5f, 0), new(.5f, .5f, 0), new(-.5f, .5f, 0)],
            [-PreviewPoint.UnitZ, -PreviewPoint.UnitZ, -PreviewPoint.UnitZ, -PreviewPoint.UnitZ],
            [0, 1, 2, 3], [BoneTransform.Identity, BoneTransform.CreateTranslation(.25f + offset, 0, 0)],
            [-1, 0], morph, .5f, vertices, normals, null, null, ref min, ref max, expandBounds: true));
        Assert.All(normals, n => Assert.Equal(-PreviewPoint.UnitZ, n));
        Assert.Equal(vertices[0], min);
        Assert.Equal(vertices[2], max);
        return vertices;
    }

    private static Mesh CreateQuad()
    {
        var mesh = Allocate<Mesh>();
        mesh.m_VertexCount = 4;
        mesh.m_Vertices = [-.5f, -.5f, 0, .5f, -.5f, 0, .5f, .5f, 0, -.5f, .5f, 0];
        mesh.m_Normals = [0, 0, -1, 0, 0, -1, 0, 0, -1, 0, 0, -1];
        mesh.m_Tangents = [1, 0, 0, -1, 1, 0, 0, -1, 1, 0, 0, -1, 1, 0, 0, -1];
        mesh.m_Colors = [0, .5f, .75f, 1, .25f, .5f, .75f, 1, .5f, .5f, .75f, 1, .75f, .5f, .75f, 1];
        mesh.m_UV0 = [0, 0, 1, 0, 1, 1, 0, 1];
        mesh.m_Indices = [0, 2, 1, 0, 3, 2];
        mesh.m_SubMeshes = [Allocate<SubMesh>(), Allocate<SubMesh>()];
        foreach (var subMesh in mesh.m_SubMeshes)
        {
            subMesh.vertexCount = 4;
            subMesh.indexCount = 3;
            subMesh.topology = GfxPrimitiveType.Triangles;
        }
        mesh.m_SubMeshes[1].firstByte = 6;
        typeof(Mesh).GetField("m_DataProcessed", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(mesh, true);
        return mesh;
    }

    private static void ConfigureBones(Mesh mesh)
    {
        var rest = new Matrix4x4 { M00 = 1, M11 = 1, M22 = 1, M33 = 1 };
        var inverseBind = rest;
        inverseBind.M03 = -.25f;
        mesh.m_BindPose = [rest, inverseBind];
        mesh.m_Skin = new BoneWeights4[4];
        for (int i = 0; i < 4; i++)
        {
            mesh.m_Skin[i] = new BoneWeights4
            {
                boneIndex = i is 1 or 2 ? [1, 0, 0, 0] : [0, 1, 0, 0],
                weight = [.75f, .25f, 0, 0]
            };
        }
    }

    private static Scene3DBlendShapes CreateMorph(Mesh mesh, float fraction)
    {
        var shape = Allocate<MeshBlendShape>();
        shape.vertexCount = 2;
        var channel = Allocate<MeshBlendShapeChannel>();
        channel.frameCount = 1;
        channel.name = "Lift";
        var data = Allocate<BlendShapeData>();
        data.channels = [channel];
        data.shapes = [shape];
        data.fullWeights = [100];
        data.vertices = [Allocate<BlendShapeVertex>(), Allocate<BlendShapeVertex>()];
        for (int i = 0; i < 2; i++)
        {
            data.vertices[i].index = (uint)(2 + i);
            data.vertices[i].vertex = new Vector3(0, .5f, 0);
        }
        mesh.m_Shapes = data;
        return Assert.IsType<Scene3DBlendShapes>(Scene3DBlendShapes.Create(mesh, [fraction * 100]));
    }

    private static T Allocate<T>() where T : class => (T)RuntimeHelpers.GetUninitializedObject(typeof(T));
}

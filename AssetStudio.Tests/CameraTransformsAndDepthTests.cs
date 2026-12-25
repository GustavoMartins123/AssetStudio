#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Reflection;
using System.Runtime.CompilerServices;
using AssetStudio;
using AssetStudio.Avalonia;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.Services.OpenGl;
using AssetStudio.Avalonia.Services.Scene3D;
using AssetStudio.Avalonia.Services.Viewport;
using AssetStudio.Avalonia.Services.VisualComparison;
using AssetStudio.Avalonia.Services.Vulkan;
using AssetStudio.Avalonia.ViewModels;
using AssetStudio.Models;
using Xunit;
namespace AssetStudio.Tests;

using Matrix4x4 = System.Numerics.Matrix4x4;
using OtkVec2 = OpenTK.Mathematics.Vector2;
using OtkVec3 = OpenTK.Mathematics.Vector3;
using OtkVec4 = OpenTK.Mathematics.Vector4;
using Quaternion = System.Numerics.Quaternion;
using Vec2 = System.Numerics.Vector2;
using Vec3 = System.Numerics.Vector3;
using Vec4 = System.Numerics.Vector4;

public sealed class CameraTransformsAndDepthTests
{
    private static Vec3 MirrorX(Vec3 v) => new(-v.X, v.Y, v.Z);

    private static void AssertVec3Near(Vec3 expected, Vec3 actual, float tolerance, string? label = null)
    {
        float dx = MathF.Abs(expected.X - actual.X);
        float dy = MathF.Abs(expected.Y - actual.Y);
        float dz = MathF.Abs(expected.Z - actual.Z);
        Assert.True(
            dx <= tolerance && dy <= tolerance && dz <= tolerance,
            $"{label ?? "Vector3"} mismatch: expected {expected}, actual {actual}, tol {tolerance}.");
    }

    private static void AssertVec4Near(Vec4 expected, Vec4 actual, float tolerance, string? label = null)
    {
        float dx = MathF.Abs(expected.X - actual.X);
        float dy = MathF.Abs(expected.Y - actual.Y);
        float dz = MathF.Abs(expected.Z - actual.Z);
        float dw = MathF.Abs(expected.W - actual.W);
        Assert.True(
            dx <= tolerance && dy <= tolerance && dz <= tolerance && dw <= tolerance,
            $"{label ?? "Vector4"} mismatch: expected {expected}, actual {actual}, tol {tolerance}.");
    }

    private static void AssertMatrixNear(Matrix4x4 expected, Matrix4x4 actual, float tolerance)
    {
        Assert.True(MathF.Abs(expected.M11 - actual.M11) <= tolerance && MathF.Abs(expected.M12 - actual.M12) <= tolerance
            && MathF.Abs(expected.M13 - actual.M13) <= tolerance && MathF.Abs(expected.M14 - actual.M14) <= tolerance
            && MathF.Abs(expected.M21 - actual.M21) <= tolerance && MathF.Abs(expected.M22 - actual.M22) <= tolerance
            && MathF.Abs(expected.M23 - actual.M23) <= tolerance && MathF.Abs(expected.M24 - actual.M24) <= tolerance
            && MathF.Abs(expected.M31 - actual.M31) <= tolerance && MathF.Abs(expected.M32 - actual.M32) <= tolerance
            && MathF.Abs(expected.M33 - actual.M33) <= tolerance && MathF.Abs(expected.M34 - actual.M34) <= tolerance
            && MathF.Abs(expected.M41 - actual.M41) <= tolerance && MathF.Abs(expected.M42 - actual.M42) <= tolerance
            && MathF.Abs(expected.M43 - actual.M43) <= tolerance && MathF.Abs(expected.M44 - actual.M44) <= tolerance,
            $"Matrix mismatch:\nExpected: {expected}\nActual:   {actual}");
    }

    private static void AssertMatrixFinite(Matrix4x4 m)
    {
        float[] values =
        [
            m.M11, m.M12, m.M13, m.M14,
            m.M21, m.M22, m.M23, m.M24,
            m.M31, m.M32, m.M33, m.M34,
            m.M41, m.M42, m.M43, m.M44
        ];
        Assert.All(values, static v => Assert.True(float.IsFinite(v), $"Non-finite matrix element: {v}"));
    }

    private static Matrix4x4 ComputeInverseTranspose(Matrix4x4 m)
    {
        Assert.True(Matrix4x4.Invert(m, out var inv));
        return Matrix4x4.Transpose(inv);
    }

    private static Matrix4x4 BuildUnityTrsLeftHanded(Vec3 position, Quaternion rotation, Vec3 scale)
    {
        var q = Quaternion.Normalize(rotation);
        return Matrix4x4.CreateScale(scale)
            * Matrix4x4.CreateFromQuaternion(q)
            * Matrix4x4.CreateTranslation(position);
    }

    private static float[] ToUnityColumnVectorRowMajor16(Matrix4x4 rowVectorMatrix) =>
    [
        rowVectorMatrix.M11, rowVectorMatrix.M21, rowVectorMatrix.M31, rowVectorMatrix.M41,
        rowVectorMatrix.M12, rowVectorMatrix.M22, rowVectorMatrix.M32, rowVectorMatrix.M42,
        rowVectorMatrix.M13, rowVectorMatrix.M23, rowVectorMatrix.M33, rowVectorMatrix.M43,
        rowVectorMatrix.M14, rowVectorMatrix.M24, rowVectorMatrix.M34, rowVectorMatrix.M44
    ];

    private static float Upper3x3Determinant(Matrix4x4 m) =>
        m.M11 * (m.M22 * m.M33 - m.M23 * m.M32)
        - m.M12 * (m.M21 * m.M33 - m.M23 * m.M31)
        + m.M13 * (m.M21 * m.M32 - m.M22 * m.M31);

    private static Matrix4x4 BuildOrthographicZeroToOneForward(float width, float height, float near, float far)
    {
        float invRange = 1f / (near - far);
        return new Matrix4x4(
            2f / width, 0f, 0f, 0f,
            0f, 2f / height, 0f, 0f,
            0f, 0f, invRange, 0f,
            0f, 0f, near * invRange, 1f);
    }

    private static VulkanContextCapabilities CreateVulkanCaps(bool supportsD32S8, bool supportsD24S8) =>
        new(
            ApiMajor: 1,
            ApiMinor: 2,
            ApiPatch: 0,
            DeviceName: "SyntheticVulkan",
            VendorId: 0,
            DeviceId: 0,
            DeviceType: VulkanApi.VK_PHYSICAL_DEVICE_TYPE_DISCRETE_GPU,
            IsSoftwareRenderer: false,
            SupportsCompute: true,
            SupportsGeometryShader: true,
            SupportsTessellationShader: true,
            SupportsDepthClamp: true,
            SupportsAnisotropy: true,
            MaxAnisotropy: 16f,
            SupportsTextureCompressionBc: true,
            DrawIndirectCount: false,
            AsyncCompute: false,
            BindlessTextures: false,
            MultiDrawIndirect: false,
            DrawIndirectFirstInstance: false,
            SupportsIndependentBlend: true,
            SupportsFragmentStoresAndAtomics: true,
            SupportsMirrorClampToEdge: true,
            MaxColorAttachments: 8,
            MaxMsaaSamples: 4,
            SupportsD24UnormS8Uint: supportsD24S8,
            SupportsD32SfloatS8Uint: supportsD32S8,
            SupportsD32Sfloat: true,
            SupportsR5G6B5: true,
            SupportsB4G4R4A4: true,
            SupportsR4G4B4A4: true);

    private static OpenGlContextCapabilities CreateOpenGlCaps() =>
        new(
            MajorVersion: 4,
            MinorVersion: 5,
            Vendor: "SyntheticVendor",
            Renderer: "SyntheticRenderer",
            VersionString: "4.5 Core",
            ContextApi: "Synthetic",
            IsSoftwareRenderer: false,
            SupportsClipControl: true,
            SupportsVertexLayerSelect: true,
            SupportsCompute: true,
            SupportsImageLoadStore: true,
            SupportsShaderStorageBuffer: true,
            SupportsTessellation: true,
            SupportsCopyImage: true,
            SupportsClearTexture: true,
            SupportsS3tc: true,
            SupportsRgtc: true,
            SupportsBptc: true,
            SupportsAnisotropy: true,
            SupportsMirrorClampToEdge: true,
            MaxMsaaSamples: 4,
            MaxAnisotropy: 16f,
            MaxFragmentShaderStorageBlocks: 8);

    private static Scene3DCameraInfo CreateCamera(
        Vec3? positionRh = null,
        Vec3? forwardRh = null,
        Vec3? upRh = null,
        float nearClip = 0.2f,
        float farClip = 120f,
        float fov = 55f,
        float? orthoSize = null,
        uint cullingMask = uint.MaxValue,
        Scene3DPhysicalLens? lens = null,
        uint clearFlags = Scene3DCameraInfo.ClearFlagsSkybox,
        Vec4? backgroundColor = null,
        Vec4? viewportRect = null) =>
        new(
            Source: Scene3DAssetRef.Empty,
            Name: "TestCamera",
            PositionRH: positionRh ?? new Vec3(1f, 2f, 8f),
            ForwardRH: forwardRh ?? Vec3.Normalize(new Vec3(-0.1f, -0.2f, -1f)),
            UpRH: upRh ?? Vec3.UnitY,
            NearClip: nearClip,
            FarClip: farClip,
            FieldOfView: fov,
            OrthographicSize: orthoSize,
            CullingMask: cullingMask,
            IsActive: true,
            IsMain: true,
            IsOverlay: false,
            Lens: lens,
            Grading: null)
        {
            ClearFlags = clearFlags,
            BackgroundColor = backgroundColor ?? new Vec4(0.19215687f, 0.3019608f, 0.4745098f, 1f),
            ViewportRect = viewportRect ?? new Vec4(0f, 0f, 1f, 1f)
        };

    private static SerializedFile CreateSyntheticSerializedFile(AssetsManager manager, string fileName)
    {
        var sf = (SerializedFile)RuntimeHelpers.GetUninitializedObject(typeof(SerializedFile));
        sf.assetsManager = manager;
        sf.fileName = fileName;
        sf.fullName = fileName;
        sf.originalPath = string.Empty;
        sf.Objects = new List<AssetStudio.Object>();
        sf.ObjectsDic = new Dictionary<long, AssetStudio.Object>();
        sf.m_Externals = new List<FileIdentifier>();
        sf.m_Objects = new List<ObjectInfo>();
        sf.version = [2022, 3, 62, 1];
        typeof(SerializedFile)
            .GetField("objectCollectionLock", BindingFlags.Instance | BindingFlags.NonPublic)
            ?.SetValue(sf, new object());
        manager.assetsFileList.Add(sf);
        return sf;
    }

    private static Mesh CreateAsymmetricTetrahedronMesh(SerializedFile sf, long pathId, string name)
    {
        var v0 = new Vec3(-0.4f, -0.3f, -0.2f);
        var v1 = new Vec3(1.1f, -0.2f, -0.1f);
        var v2 = new Vec3(-0.1f, 1.3f, 0.0f);
        var v3 = new Vec3(0.2f, 0.1f, 1.5f);
        var center = (v0 + v1 + v2 + v3) * 0.25f;

        Vec3[] verts = [v0, v1, v2, v3];
        Vec3[] norms = verts.Select(v => Vec3.Normalize(v - center)).ToArray();

        int[] faces = [0, 2, 1, 0, 1, 3, 1, 2, 3, 2, 0, 3];
        for (int i = 0; i < faces.Length; i += 3)
        {
            var a = verts[faces[i]];
            var b = verts[faces[i + 1]];
            var c = verts[faces[i + 2]];
            var avgNorm = norms[faces[i]] + norms[faces[i + 1]] + norms[faces[i + 2]];
            if (Vec3.Dot(Vec3.Cross(b - a, c - a), avgNorm) < 0f)
            {
                (faces[i + 1], faces[i + 2]) = (faces[i + 2], faces[i + 1]);
            }
        }

        var mesh = (Mesh)RuntimeHelpers.GetUninitializedObject(typeof(Mesh));
        mesh.assetsFile = sf;
        mesh.version = sf.version;
        mesh.m_PathID = pathId;
        mesh.type = ClassIDType.Mesh;
        mesh.m_Name = name;
        typeof(Mesh).GetField("m_DataProcessed", BindingFlags.Instance | BindingFlags.NonPublic)?.SetValue(mesh, true);
        typeof(Mesh).GetField("m_ProcessLock", BindingFlags.Instance | BindingFlags.NonPublic)?.SetValue(mesh, new object());
        mesh.m_VertexCount = 4;
        mesh.m_Vertices = verts.SelectMany(static v => new[] { v.X, v.Y, v.Z }).ToArray();
        mesh.m_Normals = norms.SelectMany(static n => new[] { n.X, n.Y, n.Z }).ToArray();
        mesh.m_UV0 = [0f, 0f, 1f, 0f, 0f, 1f, 0.5f, 0.5f];
        mesh.m_Indices = faces.Select(static idx => (uint)idx).ToList();
        mesh.m_SubMeshes =
        [
            new SubMesh
            {
                firstByte = 0,
                indexCount = (uint)faces.Length,
                vertexCount = 4,
                topology = GfxPrimitiveType.Triangles,
                localAABB = new AABB
                {
                    m_Center = new AssetStudio.Vector3(0.2f, 0.225f, 0.3f),
                    m_Extent = new AssetStudio.Vector3(0.9f, 1.075f, 1.2f)
                }
            }
        ];
        sf.AddObject(mesh);
        return mesh;
    }

    private static (GameObject GameObject, Transform Transform) AddMeshObject(
        SerializedFile sf,
        ref long nextPathId,
        string name,
        Mesh mesh,
        Vec3 localPosition,
        Quaternion localRotation,
        Vec3 localScale,
        Transform? parent = null)
    {
        var go = (GameObject)RuntimeHelpers.GetUninitializedObject(typeof(GameObject));
        go.assetsFile = sf;
        go.m_PathID = nextPathId++;
        go.type = ClassIDType.GameObject;
        go.m_Name = name;
        go.m_IsActive = true;
        go.m_Layer = 0;
        sf.AddObject(go);

        var tr = (Transform)RuntimeHelpers.GetUninitializedObject(typeof(Transform));
        tr.assetsFile = sf;
        tr.m_PathID = nextPathId++;
        tr.type = ClassIDType.Transform;
        tr.m_GameObject = new PPtr<GameObject>(0, go.m_PathID, sf);
        tr.m_LocalPosition = new AssetStudio.Vector3(localPosition.X, localPosition.Y, localPosition.Z);
        var q = Quaternion.Normalize(localRotation);
        tr.m_LocalRotation = new AssetStudio.Quaternion(q.X, q.Y, q.Z, q.W);
        tr.m_LocalScale = new AssetStudio.Vector3(localScale.X, localScale.Y, localScale.Z);
        tr.m_Father = parent != null ? new PPtr<Transform>(0, parent.m_PathID, sf) : new PPtr<Transform>(0, 0, sf);
        tr.m_Children = Array.Empty<PPtr<Transform>>();
        sf.AddObject(tr);

        if (parent != null)
        {
            parent.m_Children = [.. parent.m_Children, new PPtr<Transform>(0, tr.m_PathID, sf)];
        }

        var mf = (MeshFilter)RuntimeHelpers.GetUninitializedObject(typeof(MeshFilter));
        mf.assetsFile = sf;
        mf.m_PathID = nextPathId++;
        mf.type = ClassIDType.MeshFilter;
        mf.m_GameObject = new PPtr<GameObject>(0, go.m_PathID, sf);
        mf.m_Mesh = new PPtr<Mesh>(0, mesh.m_PathID, sf);
        sf.AddObject(mf);

        var mr = (MeshRenderer)RuntimeHelpers.GetUninitializedObject(typeof(MeshRenderer));
        mr.assetsFile = sf;
        mr.m_PathID = nextPathId++;
        mr.type = ClassIDType.MeshRenderer;
        mr.m_GameObject = new PPtr<GameObject>(0, go.m_PathID, sf);
        mr.m_Enabled = true;
        mr.m_Materials = Array.Empty<PPtr<Material>>();
        sf.AddObject(mr);

        go.m_Transform = tr;
        go.m_MeshFilter = mf;
        go.m_MeshRenderer = mr;
        go.m_Components =
        [
            new PPtr<Component>(0, tr.m_PathID, sf),
            new PPtr<Component>(0, mf.m_PathID, sf),
            new PPtr<Component>(0, mr.m_PathID, sf)
        ];
        return (go, tr);
    }

    private static string GetVisualReferenceBundlePath(string folderName)
    {
        string path = Path.Combine(
            SyntheticSerializedFile.LocateRepositoryRoot(),
            "AssetStudio.Tests",
            "Fixtures",
            "VisualReference",
            folderName,
            "visual_reference_scene.bundle");
        Assert.True(File.Exists(path), $"Missing visual reference bundle: {path}");
        return path;
    }

    [Fact]
    public void ConvertLeftHandedMatrixToRightHanded_IsSelfInverseAndMatchesPointNormalAndTangentParity()
    {
        var rotation = Quaternion.CreateFromYawPitchRoll(0.73f, -0.41f, 0.29f);
        var lhMatrix = BuildUnityTrsLeftHanded(
            new Vec3(3.5f, -1.25f, 7.75f),
            rotation,
            new Vec3(2.3f, 0.7f, 1.8f));

        var rhMatrix = Scene3DSceneBuilder.ConvertLeftHandedMatrixToRightHanded(lhMatrix);
        var roundTrip = Scene3DSceneBuilder.ConvertLeftHandedMatrixToRightHanded(rhMatrix);
        AssertMatrixNear(lhMatrix, roundTrip, 1e-6f);
        Assert.Equal(Upper3x3Determinant(lhMatrix), Upper3x3Determinant(rhMatrix), 4);

        var pointLh = new Vec3(-1.4f, 2.1f, 0.8f);
        var worldPointLh = Vec3.Transform(pointLh, lhMatrix);
        var worldPointRh = Vec3.Transform(MirrorX(pointLh), rhMatrix);
        AssertVec3Near(MirrorX(worldPointLh), worldPointRh, 1e-5f, "Transformed point");

        var invTransposeLh = ComputeInverseTranspose(lhMatrix);
        var invTransposeRh = ComputeInverseTranspose(rhMatrix);
        var normalLh = Vec3.Normalize(new Vec3(0.45f, -0.6f, 0.66f));
        var worldNormalLh = Vec3.Normalize(Vec3.TransformNormal(normalLh, invTransposeLh));
        var worldNormalRh = Vec3.Normalize(Vec3.TransformNormal(MirrorX(normalLh), invTransposeRh));
        AssertVec3Near(MirrorX(worldNormalLh), worldNormalRh, 1e-5f, "Inverse-transpose normal");

        var tangentLh = Vec3.Normalize(Vec3.Cross(normalLh, Vec3.UnitY));
        var worldTangentLh = Vec3.Normalize(Vec3.TransformNormal(tangentLh, lhMatrix));
        var worldTangentRh = Vec3.Normalize(Vec3.TransformNormal(MirrorX(tangentLh), rhMatrix));
        AssertVec3Near(MirrorX(worldTangentLh), worldTangentRh, 1e-5f, "Transformed tangent");
    }

    [Fact]
    public void BuildObjectMatrices_MatchesModelViewInverseWorldAndInverseTransposeModelView()
    {
        var world = BuildUnityTrsLeftHanded(
            new Vec3(2f, -3f, 4f),
            Quaternion.CreateFromYawPitchRoll(0.4f, 0.2f, -0.3f),
            new Vec3(2f, 0.5f, 3f));
        var view = Matrix4x4.CreateLookAt(new Vec3(1f, 4f, 12f), new Vec3(0f, 1f, 0f), Vec3.UnitY);
        var projection = Matrix4x4.CreatePerspectiveFieldOfView(MathF.PI / 3f, 16f / 9f, 0.1f, 200f);

        var matrices = D3D11ShaderPreviewRenderer.BuildObjectMatrices(world, view, projection);
        var expectedMv = world * view;
        var expectedMvp = expectedMv * projection;
        Assert.True(Matrix4x4.Invert(world, out var expectedInvWorld));
        var expectedItmv = ComputeInverseTranspose(expectedMv);

        AssertMatrixNear(world, matrices["unity_ObjectToWorld"], 1e-5f);
        AssertMatrixNear(world, matrices["_Object2World"], 1e-5f);
        AssertMatrixNear(expectedInvWorld, matrices["unity_WorldToObject"], 1e-5f);
        AssertMatrixNear(expectedInvWorld, matrices["_World2Object"], 1e-5f);
        AssertMatrixNear(expectedMv, matrices["unity_MatrixMV"], 1e-5f);
        AssertMatrixNear(expectedMv, matrices["glstate_matrix_modelview0"], 1e-5f);
        AssertMatrixNear(expectedMvp, matrices["unity_MatrixMVP"], 1e-5f);
        AssertMatrixNear(expectedMvp, matrices["glstate_matrix_mvp"], 1e-5f);
        AssertMatrixNear(expectedItmv, matrices["unity_MatrixITMV"], 1e-5f);
        AssertMatrixNear(expectedItmv, matrices["glstate_matrix_invtrans_modelview0"], 1e-5f);
    }

    [Theory]
    [InlineData("unity_MatrixT_MV")]
    [InlineData("glstate_matrix_transpose_modelview0")]
    public void PerDrawMatrixClassificationAndResolution_ResolvesTransposeModelViewExactly(string uniformName)
    {
        var sceneRendererType = typeof(D3D11ShaderPreviewRenderer.SceneRenderer);
        var tryClassify = sceneRendererType.GetMethod("TryClassifyPerDrawMatrix", BindingFlags.NonPublic | BindingFlags.Static);
        var resolveMatrix = sceneRendererType.GetMethod("ResolvePerDrawMatrix", BindingFlags.NonPublic | BindingFlags.Static);
        var cacheType = sceneRendererType.GetNestedType("DrawMatrixCache", BindingFlags.NonPublic);
        Assert.NotNull(tryClassify);
        Assert.NotNull(resolveMatrix);
        Assert.NotNull(cacheType);

        var param = new ShaderPreviewParameter(uniformName, Type: 0, Rows: 4, Columns: 4, IsMatrix: true, ArraySize: 1, Offset: 0);
        object?[] classifyArgs = [param, 256, false, false, null];
        bool classified = (bool)tryClassify!.Invoke(null, classifyArgs)!;
        Assert.True(classified, $"Failed to classify '{uniformName}'.");
        Assert.Equal("TransposeModelView", classifyArgs[4]!.ToString());

        var world = BuildUnityTrsLeftHanded(
            new Vec3(-2.5f, 1.2f, 4.8f),
            Quaternion.CreateFromYawPitchRoll(-0.55f, 0.35f, 0.15f),
            new Vec3(2.2f, 0.6f, 1.4f));
        var view = Matrix4x4.CreateLookAt(new Vec3(3f, 5f, -9f), new Vec3(0.5f, 0.2f, 1f), Vec3.UnitY);
        var proj = Matrix4x4.CreatePerspectiveFieldOfView(1.0f, 1.6f, 0.2f, 150f);

        var cache = Activator.CreateInstance(cacheType!)!;
        cacheType!.GetField("World")!.SetValue(cache, world);

        object?[] resolveArgs = [classifyArgs[4], cache, view, proj];
        var actual = (Matrix4x4)resolveMatrix!.Invoke(null, resolveArgs)!;
        var expected = Matrix4x4.Transpose(world * view);
        AssertMatrixNear(expected, actual, 1e-5f);
    }

    [Fact]
    public void BuiltInLightingPreviewDepthProjection_PreservesReversedZWithoutDoubleFlip()
    {
        var cam = CreateCamera(nearClip: 0.25f, farClip: 100f, fov: 60f);
        var viewGl = cam.View;
        var projGl = cam.Projection(16f / 9f);
        var (_, forwardPersp, _) = D3D11ShaderPreviewRenderer.ConvertSceneCamera(viewGl, projGl, cam.PositionRH);
        var reversedPersp = D3D11ShaderPreviewRenderer.ConvertProjectionToReversedZ(forwardPersp, 0.25f, 100f);

        Assert.False(D3D11ShaderPreviewRenderer.IsReversedZProjection(in forwardPersp));
        Assert.True(D3D11ShaderPreviewRenderer.IsReversedZProjection(in reversedPersp));

        AssertMatrixNear(forwardPersp, BuiltInLightingPreview.DepthProjection(forwardPersp, reversedDepth: false), 1e-6f);
        var flippedOnce = BuiltInLightingPreview.DepthProjection(forwardPersp, reversedDepth: true);
        Assert.True(D3D11ShaderPreviewRenderer.IsReversedZProjection(in flippedOnce));

        var preservedReversed = BuiltInLightingPreview.DepthProjection(reversedPersp, reversedDepth: true);
        Assert.True(D3D11ShaderPreviewRenderer.IsReversedZProjection(in preservedReversed));
        AssertMatrixNear(reversedPersp, preservedReversed, 1e-6f);

        var forwardOrtho = BuildOrthographicZeroToOneForward(20f, 10f, 0.5f, 50f);
        var reversedOrtho = D3D11ShaderPreviewRenderer.ConvertProjectionToReversedZ(forwardOrtho);
        Assert.True(D3D11ShaderPreviewRenderer.IsReversedZProjection(in reversedOrtho));
        AssertMatrixNear(reversedOrtho, BuiltInLightingPreview.DepthProjection(reversedOrtho, reversedDepth: true), 1e-6f);
    }

    [Theory]
    [InlineData(17)]
    [InlineData(65540)]
    public void GpuSkinning_NonUniformAndNegativeBoneScales_ExactInverseTransposeNormalsAndTangentHandedness(int vertexCount)
    {
        var bonePos = BuildUnityTrsLeftHanded(
            new Vec3(1f, -2f, 3f),
            Quaternion.CreateFromYawPitchRoll(0.35f, -0.25f, 0.4f),
            new Vec3(2f, 0.5f, 3f));
        var boneNegNonUniform = BuildUnityTrsLeftHanded(
            new Vec3(-2f, 1.5f, -0.5f),
            Quaternion.CreateFromYawPitchRoll(-0.4f, 0.5f, -0.1f),
            new Vec3(-2f, 1f, 0.5f));
        var boneNegUniform = BuildUnityTrsLeftHanded(
            new Vec3(0.5f, 0.25f, -1.5f),
            Quaternion.CreateFromYawPitchRoll(0.2f, 0.1f, -0.35f),
            new Vec3(-1f, -1f, -1f));
        Matrix4x4[] bones = [bonePos, boneNegNonUniform, boneNegUniform];

        var influences = new ReadOnlyMemory<(int BoneIndex, float Weight)>[vertexCount];
        var restPos = new float[vertexCount * 3];
        var restNorm = new float[vertexCount * 3];
        var restTang = new float[vertexCount * 4];
        for (int v = 0; v < vertexCount; v++)
        {
            var p = new Vec3((v % 7) * 0.3f - 0.9f, (v % 5) * 0.25f - 0.5f, (v % 3) * 0.4f - 0.4f);
            var n = Vec3.Normalize(new Vec3(0.35f + (v % 3) * 0.2f, 0.6f, -0.45f + (v % 2) * 0.3f));
            var t = Vec3.Normalize(Vec3.Cross(n, Vec3.UnitX));
            float wSign = (v % 2 == 0) ? 1f : -1f;
            restPos[v * 3 + 0] = p.X;
            restPos[v * 3 + 1] = p.Y;
            restPos[v * 3 + 2] = p.Z;
            restNorm[v * 3 + 0] = n.X;
            restNorm[v * 3 + 1] = n.Y;
            restNorm[v * 3 + 2] = n.Z;
            restTang[v * 4 + 0] = t.X;
            restTang[v * 4 + 1] = t.Y;
            restTang[v * 4 + 2] = t.Z;
            restTang[v * 4 + 3] = wSign;

            influences[v] = (v % 4) switch
            {
                0 => new[] { (0, 1f) },
                1 => new[] { (1, 1f) },
                2 => new[] { (2, 1f) },
                _ => new[] { (0, 0.4f), (1, 0.6f) }
            };
        }

        var table = Scene3DGpuSkinningWeightTable.FromVariableInfluences(influences);
        using var simdSet = new Scene3DGpuSkinningBufferSet(table, restPos, restNorm, restTang, bones.Length);
        using var scalarSet = new Scene3DGpuSkinningBufferSet(table, restPos, restNorm, restTang, bones.Length);

        var simdPos = new float[vertexCount * 3];
        var simdNorm = new float[vertexCount * 3];
        var simdTang = new float[vertexCount * 4];
        var scalarPos = new float[vertexCount * 3];
        var scalarNorm = new float[vertexCount * 3];
        var scalarTang = new float[vertexCount * 4];

        simdSet.EvaluateAndUpload(bones, default, default, default, simdPos, simdNorm, simdTang, resetHistory: true, forceScalar: false);
        scalarSet.EvaluateAndUpload(bones, default, default, default, scalarPos, scalarNorm, scalarTang, resetHistory: true, forceScalar: true);

        int[] sampleVertices = vertexCount > 32
            ? [0, 1, 2, 3, 16, 1023, 1024, 32767, 65535, vertexCount - 1]
            : Enumerable.Range(0, vertexCount).ToArray();

        foreach (int v in sampleVertices)
        {
            var srcP = new Vec3(restPos[v * 3], restPos[v * 3 + 1], restPos[v * 3 + 2]);
            var srcN = new Vec3(restNorm[v * 3], restNorm[v * 3 + 1], restNorm[v * 3 + 2]);
            var srcW = restTang[v * 4 + 3];

            Matrix4x4 blend = default;
            foreach (var (boneIdx, weight) in influences[v].Span)
            {
                blend += bones[boneIdx] * weight;
            }

            var expectedPos = Vec3.Transform(srcP, blend);
            float blendDet = Upper3x3Determinant(blend);
            Assert.True(MathF.Abs(blendDet) > 1e-3f, $"Blended bone matrix at v={v} must stay non-singular (det={blendDet}).");
            var expectedNorm = Vec3.Normalize(Vec3.TransformNormal(srcN, ComputeInverseTranspose(blend)));
            float expectedW = blendDet < 0f ? -srcW : srcW;

            var sPos = new Vec3(simdPos[v * 3], simdPos[v * 3 + 1], simdPos[v * 3 + 2]);
            var sNorm = new Vec3(simdNorm[v * 3], simdNorm[v * 3 + 1], simdNorm[v * 3 + 2]);
            var sTang = new Vec3(simdTang[v * 4], simdTang[v * 4 + 1], simdTang[v * 4 + 2]);
            var cPos = new Vec3(scalarPos[v * 3], scalarPos[v * 3 + 1], scalarPos[v * 3 + 2]);
            var cNorm = new Vec3(scalarNorm[v * 3], scalarNorm[v * 3 + 1], scalarNorm[v * 3 + 2]);
            var cTang = new Vec3(scalarTang[v * 4], scalarTang[v * 4 + 1], scalarTang[v * 4 + 2]);

            AssertVec3Near(expectedPos, sPos, 1e-4f, $"SIMD position v={v}");
            AssertVec3Near(expectedNorm, sNorm, 1e-4f, $"SIMD normal v={v}");
            Assert.Equal(expectedW, simdTang[v * 4 + 3]);
            Assert.InRange(MathF.Abs(Vec3.Dot(sNorm, sTang)), 0f, 1e-4f);
            Assert.Equal(1f, sTang.Length(), 4);

            AssertVec3Near(sPos, cPos, 1e-5f, $"SIMD vs scalar position v={v}");
            AssertVec3Near(sNorm, cNorm, 1e-5f, $"SIMD vs scalar normal v={v}");
            AssertVec3Near(sTang, cTang, 1e-5f, $"SIMD vs scalar tangent v={v}");
            Assert.Equal(simdTang[v * 4 + 3], scalarTang[v * 4 + 3]);
        }
    }

    [Theory]
    [InlineData(3f, 0.5f, 2f, false)]
    [InlineData(-2f, 1.5f, 0.5f, true)]
    [InlineData(-1f, -1f, -1f, true)]
    public void MeshPreviewTransformGeometry_NonUniformAndNegativeScale_ExactNormalsAndWindingFlip(
        float sx,
        float sy,
        float sz,
        bool expectWindingFlip)
    {
        var partType = typeof(MeshPreviewControl).GetNestedType("MeshPreviewPartGeometry", BindingFlags.NonPublic);
        var transformMethod = typeof(MeshPreviewControl).GetMethod("TransformMeshPreviewPartGeometry", BindingFlags.NonPublic | BindingFlags.Static);
        Assert.NotNull(partType);
        Assert.NotNull(transformMethod);

        OtkVec3[] verts = [new(0f, 0f, 0f), new(1f, 0f, 0f), new(0f, 1f, 0f)];
        var baseFaceNormal = Vec3.Normalize(new Vec3(1f, 1f, 1f));
        OtkVec3[] norms = [new(baseFaceNormal.X, baseFaceNormal.Y, baseFaceNormal.Z), new(baseFaceNormal.X, baseFaceNormal.Y, baseFaceNormal.Z), new(baseFaceNormal.X, baseFaceNormal.Y, baseFaceNormal.Z)];
        OtkVec4[] colors = [OtkVec4.One, OtkVec4.One, OtkVec4.One];
        OtkVec2[] uvs = [new(0f, 0f), new(1f, 0f), new(0f, 1f)];
        int[] indices = [0, 1, 2];

        var part = Activator.CreateInstance(
            partType!,
            [verts, indices, norms, colors, uvs, new[] { 3 }, OtkVec3.Zero, new OtkVec3(1f, 1f, 0f), false])!;

        var world = BuildUnityTrsLeftHanded(
            new Vec3(4f, -2f, 1.5f),
            Quaternion.CreateFromYawPitchRoll(0.3f, -0.2f, 0.45f),
            new Vec3(sx, sy, sz));
        float[] matrix16 = ToUnityColumnVectorRowMajor16(world);

        var transformed = transformMethod!.Invoke(null, [part, matrix16])!;
        var outVerts = (OtkVec3[])partType!.GetProperty("Vertices")!.GetValue(transformed)!;
        var outNorms = (OtkVec3[])partType.GetProperty("Normals")!.GetValue(transformed)!;
        var outIndices = (int[])partType.GetProperty("Indices")!.GetValue(transformed)!;

        int[] expectedIndices = expectWindingFlip ? [0, 2, 1] : [0, 1, 2];
        Assert.Equal(expectedIndices, outIndices);

        var expectedNormal = Vec3.Normalize(Vec3.TransformNormal(baseFaceNormal, ComputeInverseTranspose(world)));
        for (int i = 0; i < 3; i++)
        {
            var expectedPos = Vec3.Transform(new Vec3(verts[i].X, verts[i].Y, verts[i].Z), world);
            AssertVec3Near(expectedPos, new Vec3(outVerts[i].X, outVerts[i].Y, outVerts[i].Z), 1e-4f, $"Vertex {i}");
            AssertVec3Near(expectedNormal, new Vec3(outNorms[i].X, outNorms[i].Y, outNorms[i].Z), 1e-4f, $"Normal {i}");
        }

        if (expectWindingFlip)
        {
            var p0 = new Vec3(outVerts[outIndices[0]].X, outVerts[outIndices[0]].Y, outVerts[outIndices[0]].Z);
            var p1 = new Vec3(outVerts[outIndices[1]].X, outVerts[outIndices[1]].Y, outVerts[outIndices[1]].Z);
            var p2 = new Vec3(outVerts[outIndices[2]].X, outVerts[outIndices[2]].Y, outVerts[outIndices[2]].Z);
            var geoNormal = Vec3.Normalize(Vec3.Cross(p1 - p0, p2 - p0));
            Assert.True(Vec3.Dot(geoNormal, expectedNormal) > 0.1f, $"Flipped winding geometric normal {geoNormal} should stay aligned with outward normal {expectedNormal}.");
        }
    }

    [Fact]
    public void IsMirroredTransformAndDrawPlanner_SeparateNormalMirroredAndDoubleSided()
    {
        var positiveNonUniform = Matrix4x4.CreateScale(2f, 0.5f, 3f);
        var mirroredSingle = Matrix4x4.CreateScale(-1f, 1f, 1f);
        var doubleMirrored = Matrix4x4.CreateScale(-1f, -1f, 1f);
        var tripleMirrored = Matrix4x4.CreateScale(-1f, -1f, -1f);
        var singular = Matrix4x4.CreateScale(0f, 1f, 1f);

        Assert.False(D3D11ShaderPreviewRenderer.IsMirroredTransform(Matrix4x4.Identity));
        Assert.False(D3D11ShaderPreviewRenderer.IsMirroredTransform(in positiveNonUniform));
        Assert.True(D3D11ShaderPreviewRenderer.IsMirroredTransform(in mirroredSingle));
        Assert.False(D3D11ShaderPreviewRenderer.IsMirroredTransform(in doubleMirrored));
        Assert.True(D3D11ShaderPreviewRenderer.IsMirroredTransform(in tripleMirrored));
        Assert.False(D3D11ShaderPreviewRenderer.IsMirroredTransform(in singular));

        var planner = new SceneDrawPlanner();
        var meshes = new[] { new SceneUniqueGpuMesh() };
        var items = new List<Scene3DRenderItem>
        {
            new() { Index = 0, MeshIndex = 0, WorldMatrix = positiveNonUniform },
            new() { Index = 1, MeshIndex = 0, WorldMatrix = mirroredSingle },
            new() { Index = 2, MeshIndex = 0, WorldMatrix = mirroredSingle, IsDoubleSided = true },
            new() { Index = 3, MeshIndex = 0, WorldMatrix = tripleMirrored },
            new() { Index = 4, MeshIndex = 0, WorldMatrix = mirroredSingle, AlphaMode = 2 }
        };

        var counts = planner.Build(items, meshes, null, null, null, false, true, false, null, [], [], null, 0, 0, 0, 0, false);
        Assert.Equal((4, 1), counts);
        Assert.Equal(5, planner.Pack(5, null, Vec3.Zero, null, [], [], null));

        Assert.Equal(1, Assert.Single(planner.Cullable).Count);
        Assert.Equal(2, Assert.Single(planner.MirroredCullable).Count);
        Assert.Equal(1, Assert.Single(planner.DoubleSided).Count);
        Assert.Single(planner.Overlays);

        planner.Build(items, meshes, null, null, null, false, true, isUnifiedSingle: true, null, [], [], null, 0, 0, 0, 0, false);
        planner.Pack(5, null, Vec3.Zero, null, [], [], null);
        Assert.Empty(planner.Cullable);
        Assert.Empty(planner.MirroredCullable);
        Assert.Equal(4, planner.DoubleSided.Sum(static s => s.Count));
        planner.Clear(releaseBuffer: true);
    }

    [Fact]
    public void RayPicker_CollectRayAabbCandidates_ComputesTightBoundsUnderRotatedScaledAndSingularOverrides()
    {
        var localMin = new Vec3(-1f, -0.5f, -0.25f);
        var localMax = new Vec3(1f, 0.5f, 0.25f);
        var mesh = new Scene3DUniqueMesh { MeshIndex = 0, Name = "Box", LocalMin = localMin, LocalMax = localMax };
        var item = new Scene3DRenderItem { Index = 0, MeshIndex = 0, WorldMatrix = Matrix4x4.Identity, WorldMin = localMin, WorldMax = localMax };
        var snapshot = new Scene3DPreviewSnapshot { UniqueMeshes = [mesh], Items = [item] };

        var rot = Matrix4x4.CreateRotationZ(MathF.PI * 0.25f);
        var rotatedScaledWorld = Matrix4x4.CreateScale(2f, 1f, 4f) * rot * Matrix4x4.CreateTranslation(10f, 0f, 0f);
        Scene3DSceneBuilder.TransformAabb(localMin, localMax, rotatedScaledWorld, out var expectedMin, out var expectedMax);
        var rotatedHits = Scene3DRayPicker.CollectRayAabbCandidates(
            new Vec3(10f, 0f, 10f), -Vec3.UnitZ, snapshot, worldMatrixOverride: _ => rotatedScaledWorld);
        Assert.Single(rotatedHits);

        float naiveInflatedEdge = expectedMax.X + 0.5f;
        var outsideMiss = Scene3DRayPicker.CollectRayAabbCandidates(
            new Vec3(naiveInflatedEdge, 0f, 10f), -Vec3.UnitZ, snapshot, worldMatrixOverride: _ => rotatedScaledWorld);
        Assert.Empty(outsideMiss);

        var singularWorld = Matrix4x4.CreateScale(0f, 2f, 2f) * Matrix4x4.CreateTranslation(5f, 0f, 0f);
        var singularHits = Scene3DRayPicker.CollectRayAabbCandidates(
            new Vec3(5f, 0f, 5f), -Vec3.UnitZ, snapshot, worldMatrixOverride: _ => singularWorld);
        Assert.Single(singularHits);
        var singularMiss = Scene3DRayPicker.CollectRayAabbCandidates(
            new Vec3(0f, 0f, 5f), -Vec3.UnitZ, snapshot, worldMatrixOverride: _ => singularWorld);
        Assert.Empty(singularMiss);

        var fallbackMesh = new Scene3DUniqueMesh { MeshIndex = 0, Name = "NoLocalBounds" };
        var singularOrigItem = new Scene3DRenderItem
        {
            Index = 0,
            MeshIndex = 0,
            WorldMatrix = Matrix4x4.CreateScale(0f, 1f, 1f) * Matrix4x4.CreateTranslation(2f, 0f, 0f),
            WorldMin = new Vec3(1.5f, -0.5f, -0.5f),
            WorldMax = new Vec3(2.5f, 0.5f, 0.5f)
        };
        var fallbackSnapshot = new Scene3DPreviewSnapshot { UniqueMeshes = [fallbackMesh], Items = [singularOrigItem] };
        var translated = Matrix4x4.CreateTranslation(8f, 0f, 0f);
        Assert.Single(Scene3DRayPicker.CollectRayAabbCandidates(
            new Vec3(8f, 0f, 5f), -Vec3.UnitZ, fallbackSnapshot, worldMatrixOverride: _ => translated));
        Assert.Empty(Scene3DRayPicker.CollectRayAabbCandidates(
            new Vec3(2f, 0f, 5f), -Vec3.UnitZ, fallbackSnapshot, worldMatrixOverride: _ => translated));
    }

    [Fact]
    public void PlanarReflectionCamera_ObliqueNearPlaneClipsMirrorPlaneAndMatchesDeterminantSign()
    {
        var planeOrigin = new Vec3(0.5f, 0f, -1f);
        var planeNormal = Vec3.Normalize(new Vec3(0.15f, 1f, -0.1f));
        var eye = new Vec3(0f, 4.5f, 8f);
        var view = Matrix4x4.CreateLookAt(eye, planeOrigin, Vec3.UnitY);
        var cam = CreateCamera(eye, Vec3.Normalize(planeOrigin - eye), Vec3.UnitY, 0.1f, 100f, 50f);
        var projGl = cam.Projection(16f / 9f);
        var (_, projFwd01, _) = D3D11ShaderPreviewRenderer.ConvertSceneCamera(view, projGl, eye);
        var projRev01 = D3D11ShaderPreviewRenderer.ConvertProjectionToReversedZ(projFwd01, 0.1f, 100f);

        const float bias = 0.05f;
        var cases = new (Matrix4x4 Proj, bool ZeroToOne, float ExpectedNearNdc, bool ReversedZ)[]
        {
            (projFwd01, true, 0f, false),
            (projGl, false, -1f, false),
            (projRev01, true, 1f, true)
        };

        var pointOnObliquePlane = planeOrigin - planeNormal * bias;
        var pointBehindMirror = planeOrigin - planeNormal * 2.0f;
        var pointAboveMirror = planeOrigin + planeNormal * 2.5f;

        foreach (var (mainProj, zeroToOne, expectedNearNdc, reversedZ) in cases)
        {
            var refl = ScenePlanarCamera.BuildMirroredReflectionCamera(
                in view, in mainProj, eye, planeOrigin, planeNormal, clipPlaneOffset: bias, usesZeroToOneDepth: zeroToOne);

            float mainDet = (view * mainProj).GetDeterminant();
            float reflDet = refl.ReflectedViewProj.GetDeterminant();
            Assert.Equal((reflDet < 0f) != (mainDet < 0f), refl.InvertCulling);
            Assert.False(refl.InvertCulling);

            static float ProjectNdcZ(Matrix4x4 vp, Vec3 p)
            {
                var c = Vec4.Transform(new Vec4(p, 1f), vp);
                return c.Z / c.W;
            }

            float ndcOnPlane = ProjectNdcZ(refl.ReflectedViewProj, pointOnObliquePlane);
            float ndcBehind = ProjectNdcZ(refl.ReflectedViewProj, pointBehindMirror);
            float ndcAbove = ProjectNdcZ(refl.ReflectedViewProj, pointAboveMirror);

            Assert.Equal(expectedNearNdc, ndcOnPlane, 3);
            if (reversedZ)
            {
                Assert.True(ndcBehind > 1f, $"Behind mirror should clip past near plane (Reversed-Z): {ndcBehind}");
                Assert.InRange(ndcAbove, 0f, 1f);
            }
            else if (zeroToOne)
            {
                Assert.True(ndcBehind < 0f, $"Behind mirror should clip before near plane (Forward-Z): {ndcBehind}");
                Assert.InRange(ndcAbove, 0f, 1f);
            }
            else
            {
                Assert.True(ndcBehind < -1f, $"Behind mirror should clip before near plane (OpenGL): {ndcBehind}");
                Assert.InRange(ndcAbove, -1f, 1f);
            }

            Assert.False(refl.ShouldIncludeBounds(pointAboveMirror - Vec3.One, pointAboveMirror + Vec3.One, isMirrorSurface: true));
            Assert.False(refl.ShouldIncludeBounds(pointBehindMirror - new Vec3(0.5f), pointBehindMirror + new Vec3(0.5f)));
            Assert.True(refl.ShouldIncludeBounds(pointAboveMirror - new Vec3(0.5f), pointAboveMirror + new Vec3(0.5f)));
        }
    }

    [Fact]
    public void CameraProjections_DegenerateInputsProduceFiniteMatrices()
    {
        float[] badSizes = [0f, -5f, float.NaN, float.PositiveInfinity];
        float[] badAspects = [0f, -1.5f, float.NaN, float.NegativeInfinity];
        float[] badNears = [0f, -0.5f, float.NaN, float.PositiveInfinity];
        float[] badFars = [0f, -10f, 0.05f, float.NaN, float.PositiveInfinity];
        float[] badFovs = [0f, -20f, 180f, 240f, float.NaN, float.PositiveInfinity];

        foreach (float s in badSizes)
        {
            foreach (float a in badAspects)
            {
                AssertMatrixFinite(Scene3DCameraInfo.OrthographicProjection(a, s, 0.1f, 100f));
            }
        }

        foreach (float n in badNears)
        {
            foreach (float f in badFars)
            {
                var ortho = CreateCamera(nearClip: n, farClip: f, orthoSize: 0f);
                AssertMatrixFinite(ortho.Projection(float.NaN));
                var persp = CreateCamera(nearClip: n, farClip: f, fov: float.NaN);
                AssertMatrixFinite(persp.Projection(0f));
            }
        }

        foreach (float fov in badFovs)
        {
            AssertMatrixFinite(CreateCamera(fov: fov).Projection(16f / 9f));
        }

        Scene3DPhysicalLens[] badLenses =
        [
            new(0f, new Vec2(36f, 24f), Vec2.Zero, 1),
            new(-50f, new Vec2(36f, 24f), Vec2.Zero, 2),
            new(float.NaN, new Vec2(36f, 24f), Vec2.Zero, 3),
            new(50f, new Vec2(0f, 24f), Vec2.Zero, 1),
            new(50f, new Vec2(36f, -1f), Vec2.Zero, 4),
            new(50f, new Vec2(float.NaN, 24f), new Vec2(float.PositiveInfinity, float.NaN), 0)
        ];

        foreach (var lens in badLenses)
        {
            AssertMatrixFinite(CreateCamera(lens: lens).Projection(1.5f));
        }
    }

    [Theory]
    [InlineData(0, 2.0f)]
    [InlineData(1, 2.0f)]
    [InlineData(2, 2.0f)]
    [InlineData(3, 2.0f)]
    [InlineData(4, 2.0f)]
    [InlineData(0, 1.0f)]
    [InlineData(1, 1.0f)]
    [InlineData(2, 1.0f)]
    [InlineData(3, 1.0f)]
    [InlineData(4, 1.0f)]
    public void PhysicalCamera_AllGateFitModesAndLensShiftMatchAnalyticalFormula(int gateFit, float aspect)
    {
        var sensor = new Vec2(36f, 24f);
        const float focal = 50f;
        var shift = new Vec2(0.15f, -0.25f);
        const float near = 0.3f;
        const float far = 250f;

        var cam = CreateCamera(
            nearClip: near,
            farClip: far,
            lens: new Scene3DPhysicalLens(focal, sensor, shift, gateFit));

        var proj = cam.Projection(aspect);
        var film = sensor / (2f * focal);
        bool fitWidth = gateFit switch
        {
            2 => true,
            3 => aspect >= film.X / film.Y,
            4 => aspect < film.X / film.Y,
            _ => false
        };
        float expectedHalfH = fitWidth ? film.X / aspect : film.Y;
        float expectedHalfW = gateFit == 0 ? film.X : expectedHalfH * aspect;
        var expectedShift = 2f * shift * film / new Vec2(expectedHalfW, expectedHalfH);
        float depth = near - far;

        var expected = new Matrix4x4(
            1f / expectedHalfW, 0f, 0f, 0f,
            0f, 1f / expectedHalfH, 0f, 0f,
            expectedShift.X, expectedShift.Y, (far + near) / depth, -1f,
            0f, 0f, 2f * far * near / depth, 0f);

        AssertMatrixNear(expected, proj, 1e-5f);
    }

    [Fact]
    public void CameraViewportRect_ClampingAspectAndApiSpecificYInversion()
    {
        var subCam = CreateCamera(viewportRect: new Vec4(0.1f, 0.2f, 0.5f, 0.6f));
        var (nx, ny, nw, nh, isSub) = subCam.GetClampedNormalizedViewportRect();
        Assert.True(isSub);
        Assert.Equal(0.1f, nx, 5);
        Assert.Equal(0.2f, ny, 5);
        Assert.Equal(0.5f, nw, 5);
        Assert.Equal(0.6f, nh, 5);
        Assert.Equal((1000f * 0.5f) / (500f * 0.6f), subCam.GetEffectiveAspectRatio(1000f, 500f), 4);

        var glVp = subCam.ComputePixelViewportBottomLeft(1000, 500);
        var d3dVp = subCam.ComputePixelViewportTopLeft(1000, 500);
        Assert.Equal((100, 100, 500, 300, true), glVp);
        Assert.Equal((100, 100, 500, 300, true), d3dVp);

        var asymmetricCam = CreateCamera(viewportRect: new Vec4(0.25f, 0.1f, 0.5f, 0.4f));
        var glAsym = asymmetricCam.ComputePixelViewportBottomLeft(800, 400);
        var d3dAsym = asymmetricCam.ComputePixelViewportTopLeft(800, 400);
        Assert.Equal(glAsym.X, d3dAsym.X);
        Assert.Equal(glAsym.Width, d3dAsym.Width);
        Assert.Equal(glAsym.Height, d3dAsym.Height);
        Assert.Equal(400 - (glAsym.Y + glAsym.Height), d3dAsym.Y);
        Assert.Equal(d3dAsym, D3D11ShaderPreviewRenderer.ResolveCameraViewport(
            new Scene3DEffectiveLighting(Vec3.UnitY, Vec3.One, Vec3.UnitY, Vec3.One, Vec3.Zero, true, "Test") { Camera = asymmetricCam },
            800,
            400));
        Assert.Equal((0, 0, 800, 400, false), D3D11ShaderPreviewRenderer.ResolveCameraViewport(null, 800, 400));

        var clampedCam = CreateCamera(viewportRect: new Vec4(-0.2f, 0.5f, 0.7f, 0.8f));
        var (cx, cy, cw, ch, cSub) = clampedCam.GetClampedNormalizedViewportRect();
        Assert.True(cSub);
        Assert.Equal(0f, cx, 5);
        Assert.Equal(0.5f, cy, 5);
        Assert.Equal(0.5f, cw, 5);
        Assert.Equal(0.5f, ch, 5);

        var degenerateCam = CreateCamera(viewportRect: new Vec4(0.5f, 0.5f, 0f, -1f));
        Assert.Equal((0f, 0f, 1f, 1f, false), degenerateCam.GetClampedNormalizedViewportRect());
        var nanCam = CreateCamera(viewportRect: new Vec4(float.NaN, float.NaN, float.NaN, float.NaN));
        Assert.Equal((0f, 0f, 1f, 1f, false), nanCam.GetClampedNormalizedViewportRect());
    }

    [Fact]
    public void CameraClearFlagsAndBackgroundColor_FollowPiecewiseSrgbToLinear()
    {
        Assert.Equal(1u, Scene3DCameraInfo.ClearFlagsSkybox);
        Assert.Equal(2u, Scene3DCameraInfo.ClearFlagsSolidColor);
        Assert.Equal(3u, Scene3DCameraInfo.ClearFlagsDepth);
        Assert.Equal(4u, Scene3DCameraInfo.ClearFlagsNothing);

        var raw = new Vec4(0.02f, 0.5f, 0.8f, 0.75f);
        var cam = CreateCamera(clearFlags: Scene3DCameraInfo.ClearFlagsSolidColor, backgroundColor: raw);
        AssertVec4Near(raw, cam.ComputeClearColor(linearColorSpace: false), 1e-6f);

        static float ExpectedLinear(float c) => c <= 0.04045f ? c / 12.92f : MathF.Pow((c + 0.055f) / 1.055f, 2.4f);
        AssertVec4Near(
            new Vec4(ExpectedLinear(0.02f), ExpectedLinear(0.5f), ExpectedLinear(0.8f), 0.75f),
            cam.ComputeClearColor(linearColorSpace: true),
            1e-6f);

        var edgeCam = CreateCamera(backgroundColor: new Vec4(-0.5f, float.NaN, 1.0f, float.NaN));
        AssertVec4Near(new Vec4(0f, 0f, 1f, 1f), edgeCam.ComputeClearColor(linearColorSpace: true), 1e-6f);
    }

    [Fact]
    public void FreeFlyCameraAndInspectionAlignment_PreserveNearFarLensAndViewportRect()
    {
        var lens = new Scene3DPhysicalLens(35f, new Vec2(36f, 24f), new Vec2(0.1f, -0.2f), 3);
        var vpRect = new Vec4(0.1f, 0.05f, 0.7f, 0.85f);
        var source = CreateCamera(
            positionRh: new Vec3(2f, 3f, 9f),
            forwardRh: Vec3.Normalize(new Vec3(-0.2f, -0.1f, -1f)),
            nearClip: 0.35f,
            farClip: 420f,
            fov: 48f,
            lens: lens,
            viewportRect: vpRect);

        var free = new FreeFlyCameraState
        {
            NearPlane = source.NearClip,
            FarPlane = source.FarClip,
            FovDegrees = source.FieldOfView,
            PhysicalLens = source.Lens,
            ViewportRect = source.ViewportRect
        };
        AssertMatrixNear(source.Projection(16f / 9f, 1f), free.ComputeProjectionMatrix(16f / 9f), 1e-5f);

        var vm = new Scene3DPreviewViewModel(isShaderViewAvailable: static () => true)
        {
            SelectedViewModeIndex = 2,
            SelectedCamera = new Scene3DCameraChoice("PhysicalMain", source, FromCurrentScene: false)
        };
        var snapshot = new Scene3DPreviewSnapshot
        {
            FocusBoundsMin = new Vec3(-5f, -5f, -5f),
            FocusBoundsMax = new Vec3(5f, 5f, 5f)
        };
        var viewportCam = new SceneViewportCamera();
        viewportCam.AlignInspectionCamera(snapshot, vm);

        Assert.Equal(source.NearClip, viewportCam.Inspection.NearPlane);
        Assert.Equal(source.FarClip, viewportCam.Inspection.FarPlane);
        Assert.Equal(source.FieldOfView, viewportCam.Inspection.FovDegrees);
        Assert.Equal(source.Lens, viewportCam.Inspection.PhysicalLens);
        Assert.Equal(source.ViewportRect, viewportCam.Inspection.ViewportRect);
        AssertMatrixNear(
            source.Projection(16f / 9f, 1f, forcePerspective: true),
            viewportCam.Projection(16f / 9f, inspecting: true, walking: false),
            1e-5f);
    }

    [Fact]
    public void SpatialOverlays_AppendCameraOverlays_GeneratesAsymmetricShiftedFrustum()
    {
        var centered = CreateCamera(
            positionRh: Vec3.Zero,
            forwardRh: -Vec3.UnitZ,
            upRh: Vec3.UnitY,
            nearClip: 0.5f,
            farClip: 10f,
            lens: new Scene3DPhysicalLens(50f, new Vec2(36f, 24f), Vec2.Zero, 1));
        var shifted = CreateCamera(
            positionRh: Vec3.Zero,
            forwardRh: -Vec3.UnitZ,
            upRh: Vec3.UnitY,
            nearClip: 0.5f,
            farClip: 10f,
            lens: new Scene3DPhysicalLens(50f, new Vec2(36f, 24f), new Vec2(0.35f, -0.25f), 1));

        static Scene3DPreviewSnapshot WrapCamera(Scene3DCameraInfo cam) => new()
        {
            FocusBoundsMin = new Vec3(-50f, -50f, -50f),
            FocusBoundsMax = new Vec3(50f, 50f, 50f),
            Environment = new Scene3DEnvironmentInfo { Cameras = [cam] }
        };

        using var centeredBuf = new Scene3DSpatialOverlayBuffer();
        using var shiftedBuf = new Scene3DSpatialOverlayBuffer();
        centeredBuf.Build(Scene3DSpatialOverlayFlags.Cameras, WrapCamera(centered), colliderIndex: null);
        shiftedBuf.Build(Scene3DSpatialOverlayFlags.Cameras, WrapCamera(shifted), colliderIndex: null);

        Assert.Equal(19, centeredBuf.CameraSegmentCount);
        Assert.Equal(19, shiftedBuf.CameraSegmentCount);

        static Vec3 FarPlaneCenter(ReadOnlySpan<float> data)
        {
            var sum = Vec3.Zero;
            for (int seg = 4; seg < 8; seg++)
            {
                int o = seg * Scene3DSpatialOverlayBuffer.FloatsPerSegment;
                sum += new Vec3(data[o], data[o + 1], data[o + 2]);
            }
            return sum * 0.25f;
        }

        var centeredFarCenter = FarPlaneCenter(centeredBuf.VertexData);
        var shiftedFarCenter = FarPlaneCenter(shiftedBuf.VertexData);
        AssertVec3Near(new Vec3(0f, 0f, -10f), centeredFarCenter, 1e-3f, "Centered frustum far center");
        Assert.True(MathF.Abs(shiftedFarCenter.X) > 1.0f, $"Expected non-zero horizontal frustum shift, got {shiftedFarCenter}.");
        Assert.True(MathF.Abs(shiftedFarCenter.Y) > 0.5f, $"Expected non-zero vertical frustum shift, got {shiftedFarCenter}.");
        Assert.Equal(-10f, shiftedFarCenter.Z, 3);
    }

    [Fact]
    public void SceneFrameBuilderRenderSignature_RespondsToAllCameraPropertyMutations()
    {
        var snapshot = new Scene3DPreviewSnapshot();
        var baseCam = CreateCamera(
            nearClip: 0.2f,
            farClip: 100f,
            clearFlags: Scene3DCameraInfo.ClearFlagsSkybox,
            backgroundColor: new Vec4(0.1f, 0.2f, 0.3f, 1f),
            viewportRect: new Vec4(0f, 0f, 1f, 1f),
            cullingMask: uint.MaxValue,
            orthoSize: null,
            lens: new Scene3DPhysicalLens(50f, new Vec2(36f, 24f), new Vec2(0f, 0f), 1));

        int SignatureFor(Scene3DCameraInfo cam)
        {
            var lighting = new Scene3DEffectiveLighting(Vec3.UnitY, Vec3.One, -Vec3.UnitY, Vec3.One, Vec3.Zero, true, "Test")
            {
                Camera = cam
            };
            var request = new Scene3DShaderViewRequest(
                Matrix4x4.Identity,
                Matrix4x4.Identity,
                Vec3.Zero,
                320,
                180,
                snapshot,
                Array.Empty<Scene3DShaderViewItem>(),
                EffectiveLighting: lighting);
            return SceneFrameBuilder.ComputeRenderSignature(request, Scene3DDisplayMode.LitPbr, Array.Empty<Scene3DShaderDraw>());
        }

        int baseline = SignatureFor(baseCam);
        Assert.NotEqual(baseline, SignatureFor(baseCam with { NearClip = 0.5f }));
        Assert.NotEqual(baseline, SignatureFor(baseCam with { FarClip = 250f }));
        Assert.NotEqual(baseline, SignatureFor(baseCam with { ClearFlags = Scene3DCameraInfo.ClearFlagsSolidColor }));
        Assert.NotEqual(baseline, SignatureFor(baseCam with { BackgroundColor = new Vec4(0.8f, 0.2f, 0.3f, 1f) }));
        Assert.NotEqual(baseline, SignatureFor(baseCam with { ViewportRect = new Vec4(0.1f, 0.1f, 0.8f, 0.8f) }));
        Assert.NotEqual(baseline, SignatureFor(baseCam with { CullingMask = 0b101u }));
        Assert.NotEqual(baseline, SignatureFor(baseCam with { OrthographicSize = 7.5f }));
        Assert.NotEqual(baseline, SignatureFor(baseCam with { Lens = baseCam.Lens! with { FocalLength = 35f } }));
        Assert.NotEqual(baseline, SignatureFor(baseCam with { Lens = baseCam.Lens! with { SensorSize = new Vec2(32f, 18f) } }));
        Assert.NotEqual(baseline, SignatureFor(baseCam with { Lens = baseCam.Lens! with { Shift = new Vec2(0.1f, 0.0f) } }));
        Assert.NotEqual(baseline, SignatureFor(baseCam with { Lens = baseCam.Lens! with { GateFit = 2 } }));
    }

    [Fact]
    public void TryExtractOpenGlPerspectiveClipPlanes_RecoversExactNearFarForPerspectiveAndOrthographic()
    {
        var persp = CreateCamera(nearClip: 0.15f, farClip: 250f, fov: 50f).Projection(16f / 9f);
        Assert.True(MeshPreviewControl.TryExtractOpenGlPerspectiveClipPlanes(in persp, out float pNear, out float pFar));
        Assert.Equal(0.15f, pNear, 3);
        Assert.Equal(250f, pFar, 1);

        var shiftedPersp = CreateCamera(
            nearClip: 0.25f,
            farClip: 400f,
            lens: new Scene3DPhysicalLens(35f, new Vec2(36f, 24f), new Vec2(0.2f, -0.15f), 2)).Projection(1.5f);
        Assert.True(MeshPreviewControl.TryExtractOpenGlPerspectiveClipPlanes(in shiftedPersp, out float sNear, out float sFar));
        Assert.Equal(0.25f, sNear, 3);
        Assert.Equal(400f, sFar, 1);

        var ortho = Scene3DCameraInfo.OrthographicProjection(16f / 9f, 8f, -10f, 120f);
        Assert.True(MeshPreviewControl.TryExtractOpenGlPerspectiveClipPlanes(in ortho, out float oNear, out float oFar));
        Assert.Equal(-10f, oNear, 3);
        Assert.Equal(120f, oFar, 2);

        var invalid = default(Matrix4x4);
        Assert.False(MeshPreviewControl.TryExtractOpenGlPerspectiveClipPlanes(in invalid, out _, out _));
    }

    [Fact]
    public void GraphicsApiDepthConversionAndStateAdaptation_HandlesForwardReversedAndOpenGl()
    {
        const float near = 0.001f;
        const float far = 100000f;
        var eyeRh = new Vec3(2f, 1f, 0f);
        var viewRh = Matrix4x4.CreateLookAt(eyeRh, new Vec3(2f, 1f, -5f), Vec3.UnitY);
        var perspGl = CreateCamera(eyeRh, -Vec3.UnitZ, Vec3.UnitY, near, far, 60f).Projection(16f / 9f);
        var (viewFwd, projFwd, eyeUnity) = D3D11ShaderPreviewRenderer.ConvertSceneCamera(viewRh, perspGl, eyeRh);
        var (viewRev, projRev, eyeRev) = D3D11ShaderPreviewRenderer.ConvertSceneCameraReversedZ(viewRh, perspGl, eyeRh, near, far);

        Assert.Equal(MirrorX(eyeRh), eyeUnity);
        Assert.Equal(eyeUnity, eyeRev);
        AssertMatrixNear(viewFwd, viewRev, 1e-6f);
        Assert.False(D3D11ShaderPreviewRenderer.IsReversedZProjection(in perspGl));
        Assert.False(D3D11ShaderPreviewRenderer.IsReversedZProjection(in projFwd));
        Assert.True(D3D11ShaderPreviewRenderer.IsReversedZProjection(in projRev));

        var nearPointUnity = new Vec3(eyeUnity.X, eyeUnity.Y, eyeUnity.Z - near);
        var farPointUnity = new Vec3(eyeUnity.X, eyeUnity.Y, eyeUnity.Z - far);
        static float DepthZ(Matrix4x4 vp, Vec3 p)
        {
            var c = Vec4.Transform(new Vec4(p, 1f), vp);
            return c.Z / c.W;
        }
        Assert.Equal(1f, DepthZ(projRev, new Vec3(0f, 0f, -near)), 5);
        Assert.Equal(0f, DepthZ(projRev, new Vec3(0f, 0f, -far)), 5);
        Assert.Equal(1f, DepthZ(viewRev * projRev, nearPointUnity), 5);
        Assert.Equal(0f, DepthZ(viewRev * projRev, farPointUnity), 5);

        var (exFwdNear, exFwdFar) = D3D11ShaderPreviewRenderer.ResolveProjectionNearFar(in projFwd);
        var (exRevNear, exRevFar) = D3D11ShaderPreviewRenderer.ResolveProjectionNearFar(in projRev);
        Assert.Equal(near, exFwdNear, 3);
        Assert.True(float.IsFinite(exFwdFar) && exFwdFar > exFwdNear);
        Assert.Equal(near, exRevNear, 4);
        Assert.Equal(far, exRevFar, 0);

        var stdPerspGl = CreateCamera(eyeRh, -Vec3.UnitZ, Vec3.UnitY, 0.5f, 500f, 60f).Projection(16f / 9f);
        var (_, stdProjFwd, _) = D3D11ShaderPreviewRenderer.ConvertSceneCamera(viewRh, stdPerspGl, eyeRh);
        var (stdFwdNear, stdFwdFar) = D3D11ShaderPreviewRenderer.ResolveProjectionNearFar(in stdProjFwd);
        Assert.Equal(0.5f, stdFwdNear, 4);
        Assert.Equal(500f, stdFwdFar, 0);

        var shiftedCam = CreateCamera(eyeRh, -Vec3.UnitZ, Vec3.UnitY, 0.2f, 80f, lens: new Scene3DPhysicalLens(35f, new Vec2(36f, 24f), new Vec2(0.25f, -0.2f), 1));
        var (_, shiftedFwd, _) = D3D11ShaderPreviewRenderer.ConvertSceneCamera(viewRh, shiftedCam.Projection(1.6f), eyeRh);
        var shiftedRev = D3D11ShaderPreviewRenderer.ConvertProjectionToReversedZ(shiftedFwd, 0.2f, 80f);
        Assert.False(D3D11ShaderPreviewRenderer.IsReversedZProjection(in shiftedFwd));
        Assert.True(D3D11ShaderPreviewRenderer.IsReversedZProjection(in shiftedRev));

        var planeOrigin = new Vec3(0f, 0f, 0f);
        var planeNormal = Vec3.UnitY;
        var obliqueFwd = ScenePlanarCamera.BuildMirroredReflectionCamera(in viewFwd, in projFwd, eyeUnity, planeOrigin, planeNormal, usesZeroToOneDepth: true).ReflectedProjection;
        var obliqueRev = ScenePlanarCamera.BuildMirroredReflectionCamera(in viewRev, in projRev, eyeRev, planeOrigin, planeNormal, usesZeroToOneDepth: true).ReflectedProjection;
        Assert.False(D3D11ShaderPreviewRenderer.IsReversedZProjection(in obliqueFwd));
        Assert.True(D3D11ShaderPreviewRenderer.IsReversedZProjection(in obliqueRev));

        var orthoFwd = BuildOrthographicZeroToOneForward(16f, 9f, 0.5f, 120f);
        var orthoRev = D3D11ShaderPreviewRenderer.ConvertProjectionToReversedZ(orthoFwd);
        Assert.False(D3D11ShaderPreviewRenderer.IsReversedZProjection(in orthoFwd));
        Assert.True(D3D11ShaderPreviewRenderer.IsReversedZProjection(in orthoRev));
        var (oNear, oFar) = D3D11ShaderPreviewRenderer.ResolveProjectionNearFar(in orthoRev);
        Assert.Equal(0.5f, oNear, 3);
        Assert.Equal(120f, oFar, 2);

        var revParams = D3D11ShaderPreviewRenderer.ReversedDepthParameters(0.25f, 100f);
        AssertVec4Near(new Vec4(399f, 1f, 3.99f, 0.01f), revParams, 1e-4f);

        Assert.Equal(ShaderPreviewDepth.Greater, D3D11ShaderPreviewRenderer.AdaptStateForReversedZ(new ShaderPreviewState { ZTest = ShaderPreviewDepth.Less }).ZTest);
        Assert.Equal(ShaderPreviewDepth.GEqual, D3D11ShaderPreviewRenderer.AdaptStateForReversedZ(new ShaderPreviewState { ZTest = ShaderPreviewDepth.LEqual }).ZTest);
        Assert.Equal(ShaderPreviewDepth.Less, D3D11ShaderPreviewRenderer.AdaptStateForReversedZ(new ShaderPreviewState { ZTest = ShaderPreviewDepth.Greater }).ZTest);
        Assert.Equal(ShaderPreviewDepth.LEqual, D3D11ShaderPreviewRenderer.AdaptStateForReversedZ(new ShaderPreviewState { ZTest = ShaderPreviewDepth.GEqual }).ZTest);
        Assert.Equal(ShaderPreviewDepth.Equal, D3D11ShaderPreviewRenderer.AdaptStateForReversedZ(new ShaderPreviewState { ZTest = ShaderPreviewDepth.Equal }).ZTest);
        Assert.Equal(ShaderPreviewDepth.Always, D3D11ShaderPreviewRenderer.AdaptStateForReversedZ(new ShaderPreviewState { ZTest = ShaderPreviewDepth.Always }).ZTest);

        var biased = D3D11ShaderPreviewRenderer.AdaptStateForReversedZ(new ShaderPreviewState
        {
            ZTest = ShaderPreviewDepth.LEqual,
            OffsetFactor = 2.5f,
            OffsetUnits = 3
        });
        Assert.Equal(ShaderPreviewDepth.GEqual, biased.ZTest);
        Assert.Equal(-2.5f, biased.OffsetFactor);
        Assert.Equal(-3, biased.OffsetUnits);

        var zeroBias = D3D11ShaderPreviewRenderer.AdaptStateForReversedZ(new ShaderPreviewState { OffsetFactor = 0f, OffsetUnits = 0 });
        Assert.Equal(0f, zeroBias.OffsetFactor);
        Assert.False(float.IsNegative(zeroBias.OffsetFactor));
    }

    [Fact]
    public void CullOccludedTransparentDepth_ReadbackDepthPreservesNearerAndCullsOccluded()
    {
        // SceneFrameReadback.ReadDepthPixels un-reverses hardware Reversed-Z to [0 = near, 1 = far].
        float[] opaque = [0.50f, 0.50f, 0.50f, 0.50f];
        float[] transparent = [0.25f, 0.50f + 5e-6f, 0.75f, 1.0f];

        D3D11ShaderPreviewRenderer.CullOccludedTransparentDepth(transparent, opaque);

        Assert.Equal(0.25f, transparent[0]);
        Assert.Equal(0.50f + 5e-6f, transparent[1]);
        Assert.Equal(1.0f, transparent[2]);
        Assert.Equal(1.0f, transparent[3]);
    }

    [Fact]
    public void StencilFormatsAndPoolKeys_SeparateStencilFromDepthOnlyInVulkanAndOpenGl()
    {
        var vkD32S8 = new VulkanTextureFormats(CreateVulkanCaps(supportsD32S8: true, supportsD24S8: true));
        var vkDepthOnly = vkD32S8.ResolveTextureFormat(PreviewTextureFormat.Depth32Float, includeStencil: false);
        var vkDepthStencil = vkD32S8.ResolveTextureFormat(PreviewTextureFormat.Depth32Float, includeStencil: true);

        Assert.Equal(VulkanApi.VK_FORMAT_D32_SFLOAT, vkDepthOnly.VkFormat);
        Assert.False(vkDepthOnly.HasStencil);
        Assert.Equal(VulkanApi.VK_IMAGE_ASPECT_DEPTH_BIT, vkDepthOnly.AspectMask);
        Assert.Equal(VulkanApi.VK_FORMAT_D32_SFLOAT_S8_UINT, vkDepthStencil.VkFormat);
        Assert.True(vkDepthStencil.HasStencil);
        Assert.Equal(VulkanApi.VK_IMAGE_ASPECT_DEPTH_BIT | VulkanApi.VK_IMAGE_ASPECT_STENCIL_BIT, vkDepthStencil.AspectMask);

        var vkFallbackD24 = new VulkanTextureFormats(CreateVulkanCaps(supportsD32S8: false, supportsD24S8: true));
        var vkD24Resolved = vkFallbackD24.ResolveTextureFormat(PreviewTextureFormat.Depth32Float, includeStencil: true);
        Assert.Equal(VulkanApi.VK_FORMAT_D24_UNORM_S8_UINT, vkD24Resolved.VkFormat);
        Assert.True(vkD24Resolved.HasStencil);

        var vkNoStencilCaps = new VulkanTextureFormats(CreateVulkanCaps(supportsD32S8: false, supportsD24S8: false));
        var vkFallbackDepthOnly = vkNoStencilCaps.ResolveTextureFormat(PreviewTextureFormat.Depth32Float, includeStencil: true);
        Assert.Equal(VulkanApi.VK_FORMAT_D32_SFLOAT, vkFallbackDepthOnly.VkFormat);
        Assert.False(vkFallbackDepthOnly.HasStencil);

        ReadOnlySpan<uint> colorFmt = [VulkanApi.VK_FORMAT_R8G8B8A8_UNORM];
        var rpNoStencilClear = RenderPassKey.Create(colorFmt, VulkanApi.VK_FORMAT_D32_SFLOAT_S8_UINT, 1u, true, true, clearStencilOnLoad: false);
        var rpWithStencilClear = RenderPassKey.Create(colorFmt, VulkanApi.VK_FORMAT_D32_SFLOAT_S8_UINT, 1u, true, true, clearStencilOnLoad: true);
        Assert.NotEqual(rpNoStencilClear, rpWithStencilClear);

        var vkPoolNoStencil = new TempTexturePoolKey(256, 256, PreviewTextureFormat.Depth32Float, PreviewTextureUsage.DepthStencil, 1, IncludeStencil: false);
        var vkPoolStencil = new TempTexturePoolKey(256, 256, PreviewTextureFormat.Depth32Float, PreviewTextureUsage.DepthStencil, 1, IncludeStencil: true);
        Assert.NotEqual(vkPoolNoStencil, vkPoolStencil);

        var glUploader = new OpenGlTextureUploader(null!, null!, CreateOpenGlCaps(), null!);
        var glDepthOnly = glUploader.ResolveTextureFormat(PreviewTextureFormat.Depth32Float, false, out bool glCpu0, includeStencil: false);
        var glDepthStencil = glUploader.ResolveTextureFormat(PreviewTextureFormat.Depth32Float, false, out bool glCpu1, includeStencil: true);
        Assert.False(glCpu0);
        Assert.False(glCpu1);
        Assert.Equal(GlDispatchTable.GL_DEPTH_COMPONENT32F, glDepthOnly.InternalFormat);
        Assert.Equal(GlDispatchTable.GL_DEPTH_COMPONENT, glDepthOnly.PixelFormat);
        Assert.Equal(GlDispatchTable.GL_FLOAT, glDepthOnly.PixelType);
        Assert.Equal(0x8CADu, glDepthStencil.InternalFormat);
        Assert.Equal(GlDispatchTable.GL_DEPTH_STENCIL, glDepthStencil.PixelFormat);
        Assert.Equal(0x8DADu, glDepthStencil.PixelType);

        var buildKey = typeof(OpenGlResourceTable).GetMethod("BuildTexturePoolKey", BindingFlags.NonPublic | BindingFlags.Static);
        Assert.NotNull(buildKey);
        var descNoStencil = new PreviewTextureDesc(128, 128, PreviewTextureFormat.Depth32Float, PreviewTextureUsage.DepthStencil, IncludeStencil: false);
        var descStencil = descNoStencil with { IncludeStencil = true };
        var glPoolNoStencil = (GlTexturePoolKey)buildKey!.Invoke(null, [descNoStencil])!;
        var glPoolStencil = (GlTexturePoolKey)buildKey.Invoke(null, [descStencil])!;
        Assert.NotEqual(glPoolNoStencil, glPoolStencil);
    }

    [Fact]
    public void DepthReconstruction_RoundtripsExactWorldPositionAndLinearDepthAcrossAllProjectionModes()
    {
        const float near = 0.25f;
        const float far = 120f;
        const float aspect = 16f / 9f;
        var eye = new Vec3(1.5f, 2.5f, 10f);
        var forward = Vec3.Normalize(new Vec3(-0.15f, -0.2f, -1f));
        var viewRh = Matrix4x4.CreateLookTo(eye, forward, Vec3.UnitY);

        var basePerspCam = CreateCamera(eye, forward, Vec3.UnitY, near, far, 55f);
        var shiftedCam = CreateCamera(
            eye,
            forward,
            Vec3.UnitY,
            near,
            far,
            lens: new Scene3DPhysicalLens(35f, new Vec2(36f, 24f), new Vec2(0.18f, -0.22f), 1));

        var perspGl = basePerspCam.Projection(aspect);
        var (_, perspFwd, _) = D3D11ShaderPreviewRenderer.ConvertSceneCamera(viewRh, perspGl, eye);
        var perspRev = D3D11ShaderPreviewRenderer.ConvertProjectionToReversedZ(perspFwd, near, far);

        var orthoGl = Scene3DCameraInfo.OrthographicProjection(aspect, 6f, near, far);
        var (_, orthoFwd, _) = D3D11ShaderPreviewRenderer.ConvertSceneCamera(viewRh, orthoGl, eye);
        var orthoRev = D3D11ShaderPreviewRenderer.ConvertProjectionToReversedZ(orthoFwd);

        var shiftedGl = shiftedCam.Projection(aspect);
        var (_, shiftedFwd, _) = D3D11ShaderPreviewRenderer.ConvertSceneCamera(viewRh, shiftedGl, eye);
        var shiftedRev = D3D11ShaderPreviewRenderer.ConvertProjectionToReversedZ(shiftedFwd, near, far);

        var viewUnity = Matrix4x4.CreateScale(-1f, 1f, 1f) * viewRh;

        (string Name, Matrix4x4 View, Matrix4x4 Proj, bool IsOrtho, bool IsReversedZ, bool IsOpenGl)[] modes =
        [
            ("Perspective Reversed-Z", viewUnity, perspRev, false, true, false),
            ("Perspective Forward-Z", viewUnity, perspFwd, false, false, false),
            ("Perspective OpenGL", viewRh, perspGl, false, false, true),
            ("Orthographic Reversed-Z", viewUnity, orthoRev, true, true, false),
            ("Orthographic OpenGL", viewRh, orthoGl, true, false, true),
            ("Physical Shifted Forward-Z", viewUnity, shiftedFwd, false, false, false),
            ("Physical Shifted Reversed-Z", viewUnity, shiftedRev, false, true, false)
        ];

        Vec3[] viewSpaceTargets =
        [
            new(0f, 0f, -1.5f),
            new(-0.8f, 0.6f, -12f),
            new(1.75f, -0.9f, -45f),
            new(-2.1f, 1.1f, -95f)
        ];

        float revZFarWorldError = float.NaN;
        float fwdZFarWorldError = float.NaN;

        foreach (var mode in modes)
        {
            Assert.True(Matrix4x4.Invert(mode.View, out var invView));
            var vp = mode.View * mode.Proj;
            Assert.True(Matrix4x4.Invert(vp, out var invVp));

            foreach (var vsPoint in viewSpaceTargets)
            {
                var worldPoint = Vec3.Transform(vsPoint, invView);
                var clip = Vec4.Transform(new Vec4(worldPoint, 1f), vp);
                float ndcX = clip.X / clip.W;
                float ndcY = clip.Y / clip.W;
                float ndcZ = clip.Z / clip.W;
                float rawDepth = mode.IsOpenGl ? ndcZ * 0.5f + 0.5f : ndcZ;
                var uvTopLeft = new Vec2(ndcX * 0.5f + 0.5f, 0.5f - ndcY * 0.5f);

                float expectedEyeDepth = -vsPoint.Z;
                float expectedLinear01 = mode.IsOrtho
                    ? (expectedEyeDepth - near) / (far - near)
                    : expectedEyeDepth / far;

                float eyeDepth = D3D11ShaderPreviewRenderer.ReconstructLinearEyeDepth(
                    rawDepth, near, far, mode.IsOrtho, mode.IsReversedZ, isOpenGlMinusOneToOne: false);
                float linear01 = D3D11ShaderPreviewRenderer.ReconstructLinear01Depth(
                    rawDepth, near, far, mode.IsOrtho, mode.IsReversedZ, isOpenGlMinusOneToOne: false);
                var reconstructedWorld = D3D11ShaderPreviewRenderer.ReconstructWorldPositionFromDepth(
                    uvTopLeft, rawDepth, in invVp, mode.IsOpenGl);

                bool isFar32BitForwardPerspective = !mode.IsOrtho && !mode.IsReversedZ && expectedEyeDepth > 50f;
                float eyeTol = isFar32BitForwardPerspective ? 1e-2f : 1e-3f;
                float linTol = isFar32BitForwardPerspective ? 1e-3f : 5e-4f;
                float worldTol = isFar32BitForwardPerspective ? 5e-3f : 1e-3f;

                Assert.True(
                    MathF.Abs(expectedEyeDepth - eyeDepth) < eyeTol,
                    $"{mode.Name} eye depth mismatch for {vsPoint}: expected {expectedEyeDepth}, got {eyeDepth}.");
                Assert.True(
                    MathF.Abs(expectedLinear01 - linear01) < linTol,
                    $"{mode.Name} linear01 mismatch for {vsPoint}: expected {expectedLinear01}, got {linear01}.");
                AssertVec3Near(worldPoint, reconstructedWorld, worldTol, $"{mode.Name} world reconstruction for {vsPoint}");

                if (expectedEyeDepth > 90f)
                {
                    float err = Vec3.Distance(worldPoint, reconstructedWorld);
                    if (mode.Name == "Perspective Reversed-Z") revZFarWorldError = err;
                    else if (mode.Name == "Perspective Forward-Z") fwdZFarWorldError = err;
                }

                if (mode.IsOpenGl)
                {
                    float glEye = D3D11ShaderPreviewRenderer.ReconstructLinearEyeDepth(
                        ndcZ, near, far, mode.IsOrtho, isReversedZ: false, isOpenGlMinusOneToOne: true);
                    float glLin01 = D3D11ShaderPreviewRenderer.ReconstructLinear01Depth(
                        ndcZ, near, far, mode.IsOrtho, isReversedZ: false, isOpenGlMinusOneToOne: true);
                    Assert.True(MathF.Abs(expectedEyeDepth - glEye) < eyeTol, $"{mode.Name} OpenGL NDC eye depth mismatch.");
                    Assert.True(MathF.Abs(expectedLinear01 - glLin01) < linTol, $"{mode.Name} OpenGL NDC linear01 mismatch.");
                }
            }
        }

        Assert.True(revZFarWorldError < fwdZFarWorldError,
            $"Expected Reversed-Z far-plane precision ({revZFarWorldError}) to beat Forward-Z ({fwdZFarWorldError}).");
    }

    [Fact]
    public void PositioningParity_IndividualPreviewScene3DAndUnityMatchAnalytically()
    {
        using var manager = new AssetsManager();
        var sf = CreateSyntheticSerializedFile(manager, "parity.assets");
        var mesh = CreateAsymmetricTetrahedronMesh(sf, pathId: 10, name: "Tetra");
        long nextId = 100;

        var cases = new (string Name, Vec3 Pos, Quaternion Rot, Vec3 Scale)[]
        {
            ("TranslatedRotated", new Vec3(3.2f, -1.5f, 4.4f), Quaternion.CreateFromYawPitchRoll(0.6f, -0.35f, 0.2f), Vec3.One),
            ("NonUniformPositive", new Vec3(-2.5f, 2.0f, 1.2f), Quaternion.CreateFromYawPitchRoll(-0.45f, 0.5f, -0.15f), new Vec3(2.5f, 0.5f, 1.75f)),
            ("NonUniformNegative", new Vec3(1.8f, 0.9f, -3.6f), Quaternion.CreateFromYawPitchRoll(0.25f, 0.3f, -0.55f), new Vec3(-2.0f, 1.25f, 0.75f))
        };

        var parentPos = new Vec3(4.0f, -0.5f, 2.0f);
        var parentRot = Quaternion.CreateFromYawPitchRoll(0.35f, 0.1f, 0.2f);
        var parentScale = new Vec3(1.5f, 0.8f, 2.2f);
        var childPos = new Vec3(-1.2f, 2.3f, 0.7f);
        var childRot = Quaternion.CreateFromYawPitchRoll(-0.5f, 0.4f, 0.15f);
        var childScale = new Vec3(0.75f, -1.2f, 1.1f);

        var expectedWorldsLh = new Dictionary<string, Matrix4x4>(StringComparer.Ordinal);
        foreach (var (name, pos, rot, scale) in cases)
        {
            AddMeshObject(sf, ref nextId, name, mesh, pos, rot, scale);
            expectedWorldsLh[name] = BuildUnityTrsLeftHanded(pos, rot, scale);
        }

        var (_, parentTr) = AddMeshObject(sf, ref nextId, "Parent", mesh, parentPos, parentRot, parentScale);
        AddMeshObject(sf, ref nextId, "Child", mesh, childPos, childRot, childScale, parentTr);
        var parentWorldLh = BuildUnityTrsLeftHanded(parentPos, parentRot, parentScale);
        expectedWorldsLh["Parent"] = parentWorldLh;
        expectedWorldsLh["Child"] = BuildUnityTrsLeftHanded(childPos, childRot, childScale) * parentWorldLh;

        var sceneSnapshot = Scene3DSceneBuilder.BuildFromSerializedFiles([sf], "ParityScene");
        var individualParts = expectedWorldsLh
            .Select(kvp => new UnifiedMeshPartInput
            {
                Mesh = mesh,
                Name = kvp.Key,
                WorldMatrix = UnifiedSingleAssetSceneBuilder.ConvertUnityTransformArrayToRightHanded(ToUnityColumnVectorRowMajor16(kvp.Value))
            })
            .ToArray();
        var individualSnapshot = UnifiedSingleAssetSceneBuilder.BuildMeshOrGroupSnapshot(individualParts, "ParityIndividual");

        var eyeRh = new Vec3(2f, 4f, -14f);
        var targetRh = Vec3.Zero;
        var viewRh = Matrix4x4.CreateLookAt(eyeRh, targetRh, Vec3.UnitY);
        var projGl = CreateCamera(eyeRh, Vec3.Normalize(targetRh - eyeRh), Vec3.UnitY, 0.1f, 150f, 50f).Projection(16f / 9f);
        var (viewUnity, projUnity, _) = D3D11ShaderPreviewRenderer.ConvertSceneCamera(viewRh, projGl, eyeRh);
        var vpGl = viewRh * projGl;
        var vpUnity = viewUnity * projUnity;

        foreach (var (name, worldLh) in expectedWorldsLh)
        {
            var sceneItem = Assert.Single(sceneSnapshot.Items, i => i.Name == name);
            var indItem = Assert.Single(individualSnapshot.Items, i => i.Name == name);
            var expectedWorldRh = Scene3DSceneBuilder.ConvertLeftHandedMatrixToRightHanded(worldLh);

            AssertMatrixNear(expectedWorldRh, sceneItem.WorldMatrix, 1e-4f);
            AssertMatrixNear(expectedWorldRh, indItem.WorldMatrix, 1e-4f);

            var sceneGeom = Scene3DMeshGeometryBuilder.BuildFromUniqueMesh(sceneSnapshot.UniqueMeshes[sceneItem.MeshIndex]);
            var indGeom = Scene3DMeshGeometryBuilder.BuildFromUniqueMesh(individualSnapshot.UniqueMeshes[indItem.MeshIndex]);
            var invTransposeLh = ComputeInverseTranspose(worldLh);
            var invTransposeRh = ComputeInverseTranspose(expectedWorldRh);

            for (int v = 0; v < mesh.m_VertexCount; v++)
            {
                var pLh = new Vec3(mesh.m_Vertices![v * 3], mesh.m_Vertices[v * 3 + 1], mesh.m_Vertices[v * 3 + 2]);
                var nLh = new Vec3(mesh.m_Normals![v * 3], mesh.m_Normals[v * 3 + 1], mesh.m_Normals[v * 3 + 2]);
                var scenePLocal = new Vec3(sceneGeom.InterleavedPosNormUv[v * 8], sceneGeom.InterleavedPosNormUv[v * 8 + 1], sceneGeom.InterleavedPosNormUv[v * 8 + 2]);
                var sceneNLocal = new Vec3(sceneGeom.InterleavedPosNormUv[v * 8 + 3], sceneGeom.InterleavedPosNormUv[v * 8 + 4], sceneGeom.InterleavedPosNormUv[v * 8 + 5]);
                var indPLocal = new Vec3(indGeom.InterleavedPosNormUv[v * 8], indGeom.InterleavedPosNormUv[v * 8 + 1], indGeom.InterleavedPosNormUv[v * 8 + 2]);
                var indNLocal = new Vec3(indGeom.InterleavedPosNormUv[v * 8 + 3], indGeom.InterleavedPosNormUv[v * 8 + 4], indGeom.InterleavedPosNormUv[v * 8 + 5]);

                var expectedWorldPosLh = Vec3.Transform(pLh, worldLh);
                var sceneWorldPos = Vec3.Transform(scenePLocal, sceneItem.WorldMatrix);
                var indWorldPos = Vec3.Transform(indPLocal, indItem.WorldMatrix);
                AssertVec3Near(MirrorX(expectedWorldPosLh), sceneWorldPos, 1e-4f, $"{name} Scene3D world pos v={v}");
                AssertVec3Near(MirrorX(expectedWorldPosLh), indWorldPos, 1e-4f, $"{name} Individual world pos v={v}");

                var expectedWorldNormLh = Vec3.Normalize(Vec3.TransformNormal(nLh, invTransposeLh));
                var sceneWorldNorm = Vec3.Normalize(Vec3.TransformNormal(sceneNLocal, invTransposeRh));
                var indWorldNorm = Vec3.Normalize(Vec3.TransformNormal(indNLocal, invTransposeRh));
                AssertVec3Near(MirrorX(expectedWorldNormLh), sceneWorldNorm, 1e-4f, $"{name} Scene3D normal v={v}");
                AssertVec3Near(MirrorX(expectedWorldNormLh), indWorldNorm, 1e-4f, $"{name} Individual normal v={v}");

                var clipUnity = Vec4.Transform(new Vec4(expectedWorldPosLh, 1f), vpUnity);
                var clipScene = Vec4.Transform(new Vec4(sceneWorldPos, 1f), vpGl);
                var clipInd = Vec4.Transform(new Vec4(indWorldPos, 1f), vpGl);
                Assert.Equal(clipUnity.X / clipUnity.W, clipScene.X / clipScene.W, 4);
                Assert.Equal(clipUnity.Y / clipUnity.W, clipScene.Y / clipScene.W, 4);
                Assert.Equal(clipUnity.Z / clipUnity.W, 0.5f * (clipScene.Z / clipScene.W) + 0.5f, 4);
                Assert.Equal(clipScene.X / clipScene.W, clipInd.X / clipInd.W, 4);
                Assert.Equal(clipScene.Y / clipScene.W, clipInd.Y / clipInd.W, 4);
                Assert.Equal(clipScene.Z / clipScene.W, clipInd.Z / clipInd.W, 4);
            }
        }
    }

    [Fact]
    public void RealVisualReferenceBundles_CameraExtractionSolidColorViewportRectCullingMaskAndLinearDepth()
    {
        Assert.True(
            Scene3DVisualCaptureService.IsBackendAvailable(ShaderPreviewBackendKind.Direct3D11),
            "Direct3D11 backend must be available on Windows for visual reference capture verification.");

        var service = new Scene3DVisualCaptureService();
        const int width = 160;
        const int height = 96;

        string urpBundle = GetVisualReferenceBundlePath("6000.0.85f2-Urp-Linear");
        string builtInBundle = GetVisualReferenceBundlePath("2022.3.62f3-BuiltIn-Linear");

        var urpCapture = service.CaptureUnityBundleScene(
            urpBundle,
            new VisualCaptureRequest(ShaderPreviewBackendKind.Direct3D11, Width: width, Height: height));
        Assert.True(urpCapture.RenderedDrawCount > 0);
        Assert.Equal(42f, urpCapture.Conditions.CameraSettings.FieldOfView, 2);
        Assert.Equal(0.1f, urpCapture.Conditions.CameraSettings.NearClip, 3);
        Assert.Equal(100f, urpCapture.Conditions.CameraSettings.FarClip, 1);
        Assert.Equal("Skybox", urpCapture.Conditions.CameraSettings.ClearFlags);
        Assert.Equal(new float[] { 0f, 0f, 1f, 1f }, urpCapture.Conditions.CameraSettings.ViewportRect);
        Assert.Equal(uint.MaxValue, urpCapture.Conditions.CameraSettings.CullingMask);

        var builtInDefault = service.CaptureUnityBundleScene(
            builtInBundle,
            new VisualCaptureRequest(ShaderPreviewBackendKind.Direct3D11, Width: width, Height: height));
        Assert.True(builtInDefault.RenderedDrawCount > 0);
        Assert.Equal(42f, builtInDefault.Conditions.CameraSettings.FieldOfView, 2);
        Assert.Equal(0.1f, builtInDefault.Conditions.CameraSettings.NearClip, 3);
        Assert.Equal(100f, builtInDefault.Conditions.CameraSettings.FarClip, 1);

        var solidRedCamera = builtInDefault.Conditions.CameraSettings with
        {
            ClearFlags = "SolidColor",
            BackgroundColor = [0.85f, 0.1f, 0.15f, 1f],
            ViewportRect = [0f, 0f, 1f, 1f],
            CullingMask = 0u
        };
        var solidCapture = service.CaptureUnityBundleScene(
            builtInBundle,
            new VisualCaptureRequest(ShaderPreviewBackendKind.Direct3D11, Width: width, Height: height, Camera: solidRedCamera));
        Assert.Equal(0, solidCapture.RenderedDrawCount);
        var redCenter = SampleRgba(solidCapture.Image.Rgba8, width, width / 2, height / 2);
        Assert.True(redCenter.R > redCenter.G * 2 && redCenter.R > redCenter.B * 2, $"Expected solid red clear pixel, got {redCenter}.");

        var subRectGreenCamera = builtInDefault.Conditions.CameraSettings with
        {
            ClearFlags = "SolidColor",
            BackgroundColor = [0.1f, 0.85f, 0.2f, 1f],
            ViewportRect = [0.25f, 0.25f, 0.5f, 0.5f],
            CullingMask = 0u
        };
        var subRectCapture = service.CaptureUnityBundleScene(
            builtInBundle,
            new VisualCaptureRequest(ShaderPreviewBackendKind.Direct3D11, Width: width, Height: height, Camera: subRectGreenCamera));
        Assert.Equal(0, subRectCapture.RenderedDrawCount);
        var insidePixel = SampleRgba(subRectCapture.Image.Rgba8, width, width / 2, height / 2);
        Assert.True(insidePixel.G > insidePixel.R * 2 && insidePixel.G > insidePixel.B * 2, $"Expected green pixel inside sub-rect, got {insidePixel}.");
        (int X, int Y)[] outsideCorners = [(4, 4), (width - 5, 4), (4, height - 5), (width - 5, height - 5)];
        foreach (var (cx, cy) in outsideCorners)
        {
            var p = SampleRgba(subRectCapture.Image.Rgba8, width, cx, cy);
            Assert.Equal((0, 0, 0), (p.R, p.G, p.B));
        }

        var subRectSkyboxSceneCamera = urpCapture.Conditions.CameraSettings with
        {
            ClearFlags = "Skybox",
            ViewportRect = [0.25f, 0.25f, 0.5f, 0.5f],
            CullingMask = uint.MaxValue
        };
        var subRectSkyboxScene = service.CaptureUnityBundleScene(
            urpBundle,
            new VisualCaptureRequest(ShaderPreviewBackendKind.Direct3D11, Width: width, Height: height, Camera: subRectSkyboxSceneCamera));
        Assert.True(subRectSkyboxScene.RenderedDrawCount > 0);
        bool sawNonBlackInside = false;
        for (int y = height / 4 + 4; y < (3 * height) / 4 - 4 && !sawNonBlackInside; y += 2)
        {
            for (int x = width / 4 + 4; x < (3 * width) / 4 - 4; x += 2)
            {
                var p = SampleRgba(subRectSkyboxScene.Image.Rgba8, width, x, y);
                if (p.R > 4 || p.G > 4 || p.B > 4)
                {
                    sawNonBlackInside = true;
                    break;
                }
            }
        }
        Assert.True(sawNonBlackInside, "Expected rendered skybox/geometry pixels inside sub-rect viewport.");
        foreach (var (cx, cy) in outsideCorners)
        {
            var p = SampleRgba(subRectSkyboxScene.Image.Rgba8, width, cx, cy);
            Assert.Equal((0, 0, 0), (p.R, p.G, p.B));
        }

        var depthCamera = urpCapture.Conditions.CameraSettings with { NearClip = 0.1f, FarClip = 100f };
        var depthReq = new VisualCaptureRequest(
            ShaderPreviewBackendKind.Direct3D11,
            Width: width,
            Height: height,
            Camera: depthCamera,
            CaptureDepthBuffer: true);

        var rawDepthCapture = service.CaptureDiagnosticBuffer(urpBundle, depthReq, Scene3DDiagnosticBufferMode.Depth);
        var linearDepthCapture = service.CaptureDiagnosticBuffer(urpBundle, depthReq, Scene3DDiagnosticBufferMode.LinearDepth);

        Assert.NotNull(rawDepthCapture.DepthBuffer);
        Assert.NotNull(linearDepthCapture.DepthBuffer);
        Assert.Equal(width * height, rawDepthCapture.DepthBuffer!.Length);
        Assert.Equal(width * height, linearDepthCapture.DepthBuffer!.Length);

        bool sawBackground = false;
        bool sawForeground = false;
        for (int i = 0; i < rawDepthCapture.DepthBuffer.Length; i++)
        {
            // SceneFrameReadback.ReadDepthPixels un-reverses hardware Reversed-Z to [0 = near, 1 = far].
            float unreversedDepth = rawDepthCapture.DepthBuffer[i];
            float rawHardwareReversedZ = 1f - unreversedDepth;
            float actualLinear = linearDepthCapture.DepthBuffer[i];
            float expectedLinear = D3D11ShaderPreviewRenderer.ReconstructLinear01Depth(
                rawHardwareReversedZ,
                near: 0.1f,
                far: 100f,
                isOrthographic: false,
                isReversedZ: true);
            Assert.True(
                MathF.Abs(expectedLinear - actualLinear) <= 1e-4f,
                $"LinearDepth mismatch at pixel {i}: unreversed={unreversedDepth}, rawRevZ={rawHardwareReversedZ}, expected={expectedLinear}, actual={actualLinear}.");
            if (unreversedDepth == 1f)
            {
                sawBackground = true;
                Assert.Equal(1f, actualLinear, 5);
            }
            else if (unreversedDepth > 0f && unreversedDepth < 1f)
            {
                sawForeground = true;
                Assert.InRange(actualLinear, 0f, 1f);
            }
        }

        Assert.True(sawBackground, "Expected background pixels at far plane (1.0 in un-reversed readback depth).");
        Assert.True(sawForeground, "Expected rendered scene geometry pixels in depth buffer.");
    }

    private static (byte R, byte G, byte B, byte A) SampleRgba(byte[] rgba, int width, int x, int y)
    {
        int offset = (y * width + x) * 4;
        return (rgba[offset], rgba[offset + 1], rgba[offset + 2], rgba[offset + 3]);
    }
}

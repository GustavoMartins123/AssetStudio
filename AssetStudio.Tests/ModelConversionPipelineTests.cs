using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using Xunit;

namespace AssetStudio.Tests;

public sealed class ModelConversionPipelineTests
{
    [Theory]
    [InlineData(2, false)]
    [InlineData(2, true)]
    [InlineData(17, false)]
    [InlineData(17, true)]
    [InlineData(257, true)]
    public void MaterialVariantsKeepNearestOverridesAndVisitEachParentOnce(int depth, bool cycle)
    {
        using var manager = new AssetsManager();
        using var reader = new FileReader("variants.assets",
            new MemoryStream(SyntheticSerializedFile.BuildTextAssets([], out _)));
        var file = new SerializedFile(reader, manager);
        var variants = Enumerable.Range(1, depth).Select(i => MakeMaterial(file, i)).ToArray();
        for (int i = 0; i < depth - 1; i++)
            variants[i].m_Parent = new PPtr<Material>(0, variants[i + 1].m_PathID, file);
        var child = variants[0];
        var ancestor = variants[^1];
        if (cycle)
            ancestor.m_Parent = new PPtr<Material>(0, child.m_PathID, file);

        ancestor.m_SavedProperties.m_Colors = [new("_BaseColor", new Color(.25f, .5f, .75f, 1))];
        ancestor.m_SavedProperties.m_Floats = [new("_Metallic", .25f), new("_Smoothness", .45f)];
        ancestor.m_CustomRenderQueue = 2450;
        ancestor.m_ValidKeywords = ["fromParent", "KEYWORD"];
        ancestor.stringTagMap = [new("Custom", "parent"), new("RenderType", "TransparentCutout")];
        child.m_SavedProperties.m_Ints = [new("_metallic", 1)];
        child.m_SavedProperties.m_Floats = [new("_Roughness", .35f), new("_Roughness", .99f)];
        child.m_ValidKeywords = ["  fromChild  ", "keyword"];
        child.stringTagMap = [new("custom", "child")];

        using var converter = ModelConverter.CreateForScene("variants", []);
        converter.IncludeSelectedAssets([child, child], [], default);
        var result = Assert.Single(converter.MaterialList);
        Assert.Single(converter.MaterialShaderResolutions);
        Assert.Equal(1f, result.Metallic);
        Assert.Equal(.45f, result.Smoothness);
        Assert.Equal(.35f, result.Roughness);
        Assert.Equal(.25f, result.Diffuse.R);
        Assert.Equal(.5f, result.Diffuse.G);
        Assert.Equal(.75f, result.Diffuse.B);
        var metadata = Assert.IsType<ImportedUnityShaderMetadata>(result.UnityShaderMetadata);
        Assert.Equal("Cutout", metadata.Classification);
        Assert.Equal(2450, metadata.RenderQueue);
        Assert.Equal("TransparentCutout", metadata.RenderType);
        Assert.Equal("child", metadata.Tags["custom"]);
        Assert.Equal(new[] { "KEYWORD", "fromChild", "fromParent", "keyword" }, metadata.Keywords);
    }

    [Fact]
    public void TextureBindingsKeepOriginalOwnerAndChildSlotOrderAcrossVariants()
    {
        using var manager = new AssetsManager();
        using var reader = new FileReader("texture-variants.assets",
            new MemoryStream(SyntheticSerializedFile.BuildTextAssets([], out _)));
        var file = new SerializedFile(reader, manager);
        var child = MakeMaterial(file, 1);
        var ancestor = MakeMaterial(file, 2);
        child.m_Parent = new PPtr<Material>(0, ancestor.m_PathID, file);
        child.m_SavedProperties.m_TexEnvs =
        [
            new("_MainTex", Slot(0)), new("_BumpMap", Slot(4))
        ];
        ancestor.m_SavedProperties.m_TexEnvs =
        [
            new("_MainTex", Slot(3)), new("_BUMPMAP", Slot(5))
        ];
        var diffuse = MakeTexture(file, 3, "shared");
        var normal = MakeTexture(file, 4, "shared");
        var calls = new System.Collections.Generic.List<(long Owner, string Key)>();
        using var converter = ModelConverter.CreateForScene("textures", [], textureResolver: (owner, key, ptr) =>
        {
            calls.Add((owner.m_PathID, key));
            return ptr?.m_PathID == 3 ? diffuse : normal;
        });
        converter.IncludeSelectedAssets([child], [normal, diffuse], default);
        Assert.Equal(new[] { (1L, "_BumpMap"), (2L, "_MainTex") }, calls);
        var material = Assert.Single(converter.MaterialList);
        Assert.Equal(new[] { 1, 0 }, material.Textures.Select(t => t.Dest));
        Assert.Equal(new[] { "shared.png", "shared (1).png" }, material.Textures.Select(t => t.Name));
        Assert.Equal(material.Textures.Select(t => t.Name), converter.TextureList.Select(t => t.Name));
        Assert.All(converter.TextureList, texture => Assert.True(texture.ExplicitlySelected && texture.HasData));
        Assert.Equal("shared (1).png", material.UnityShaderMetadata!.TextureProperties["_MainTex"]);

        UnityTexEnv Slot(long id) => new(new PPtr<Texture>(0, id, file), new Vector2(1, 1), Vector2.Zero);
    }

    [Fact]
    public void MaterialIdentityAndCollisionNamesAreIndependentPerConversion()
    {
        using var manager = new AssetsManager();
        using var reader = new FileReader("identity.assets",
            new MemoryStream(SyntheticSerializedFile.BuildTextAssets([], out _)));
        var file = new SerializedFile(reader, manager);
        var first = MakeMaterial(file, 1);
        var second = MakeMaterial(file, 2);
        var third = MakeMaterial(file, 3);
        first.m_Name = second.m_Name = third.m_Name = "shared";
        using var converter = ModelConverter.CreateForScene("first", []);
        converter.IncludeSelectedAssets([first, second, first, third], [], default);
        Assert.Equal(new[] { "shared", "shared_2", "shared_3" }, converter.MaterialList.Select(m => m.Name));
        Assert.Equal(converter.MaterialList.Select(m => m.Name), converter.MaterialShaderResolutions.Select(r => r.MaterialName));
        using var next = ModelConverter.CreateForScene("next", []);
        next.IncludeSelectedAssets([second], [], default);
        Assert.Equal("shared", Assert.Single(next.MaterialList).Name);
    }

    [Fact]
    public void ModelMeshPreservesWindingChannelsWeightsAndMorphDeltas()
    {
        var mesh = (Mesh)RuntimeHelpers.GetUninitializedObject(typeof(Mesh));
        typeof(Mesh).GetField("m_DataProcessed", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(mesh, true);
        mesh.m_Name = "triangle";
        mesh.m_VertexCount = 3;
        mesh.m_Vertices = [1, 2, 3, 9, 0, 1, 2, 9, 0, 0, 0, 9];
        mesh.m_Normals = [1, 0, 0, 0, 1, 0, 0, 0, 1];
        mesh.m_Tangents = [1, 0, 0, 1, 0, 1, 0, 1, 0, 0, 1, -1];
        mesh.m_Colors = [.1f, .2f, .3f, .4f, .5f, .6f, .7f, .8f, .9f];
        mesh.m_UV0 = [.1f, .2f, .3f];
        mesh.m_UV7 = [.5f, .75f, .1f, .2f, .15f, .25f];
        mesh.m_Indices = [0, 1, 2];
        mesh.m_SubMeshes = [new SubMesh { indexCount = 3, vertexCount = 3 }];
        mesh.m_Skin = [new BoneWeights4 { boneIndex = [7, 6, 5, 4, 3], weight = [.4f, .3f, .1f, .1f, .1f] }];
        mesh.m_Shapes = new BlendShapeData
        {
            channels = [new MeshBlendShapeChannel { name = "blendShape.Smile", frameCount = 1 }],
            fullWeights = [80f],
            shapes = [new MeshBlendShape { vertexCount = 1, hasNormals = true, hasTangents = true }],
            vertices = [new BlendShapeVertex { index = 0, vertex = new Vector3(.5f, 1, 2),
                normal = new Vector3(1, 2, 3), tangent = new Vector3(4, 5, 6) }]
        };

        using var converter = ModelConverter.CreateForUnityMeshAsset(mesh, "triangle");
        var result = Assert.Single(converter.MeshList);
        Assert.Equal(new[] { 2, 1, 0 }, Assert.Single(Assert.Single(result.SubmeshList).FaceList).VertexIndices);
        var vertex = result.VertexList[0];
        Assert.Equal(new Vector3(-1, 2, 3), vertex.Vertex);
        Assert.Equal(new Vector3(-1, 0, 0), vertex.Normal);
        Assert.Equal(new Vector4(-1, 0, 0, -1), vertex.Tangent);
        Assert.Equal(1f, vertex.Color.A);
        Assert.Equal(new[] { .1f, 0f }, vertex.UV[0]);
        Assert.Equal(new[] { .5f, .75f }, vertex.UV[7]);
        Assert.Equal(mesh.m_Skin[0].boneIndex, vertex.BoneIndices);
        Assert.Equal(mesh.m_Skin[0].weight, vertex.Weights);
        var channel = Assert.Single(Assert.Single(converter.MorphList).Channels);
        Assert.Equal("Smile", channel.Name);
        var key = Assert.Single(channel.KeyframeList);
        Assert.Equal(80f, key.Weight);
        var morph = Assert.Single(key.VertexList).Vertex;
        Assert.Equal(new Vector3(-1.5f, 3, 5), morph.Vertex);
        Assert.Equal(new Vector3(-1, 2, 3), morph.Normal);
        Assert.Equal(new Vector4(-4, 5, 6, 0), morph.Tangent);
    }

    private static Material MakeMaterial(SerializedFile file, long id)
    {
        var material = (Material)RuntimeHelpers.GetUninitializedObject(typeof(Material));
        material.assetsFile = file;
        material.m_PathID = id;
        material.m_Name = $"material-{id}";
        material.version = file.version;
        material.m_SavedProperties = new UnityPropertySheet();
        file.AddObject(material);
        return material;
    }

    private static Texture2D MakeTexture(SerializedFile file, long id, string name)
    {
        var texture = (Texture2D)RuntimeHelpers.GetUninitializedObject(typeof(Texture2D));
        texture.assetsFile = file;
        texture.version = file.version;
        texture.m_PathID = id;
        texture.m_Name = name;
        texture.m_Width = texture.m_Height = 4;
        texture.m_TextureFormat = TextureFormat.RGBA32;
        texture.image_data = new ResourceReader(new byte[4 * 4 * 4]);
        file.AddObject(texture);
        return texture;
    }
}

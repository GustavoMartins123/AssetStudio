#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.ViewModels;
using Xunit;

namespace AssetStudio.Tests;

public sealed class ShaderPropertyMetadataAndCompositeMaterialTests
{
    private static SerializedFile CreateSyntheticFile(string name = "synthetic.assets")
    {
        var file = (SerializedFile)RuntimeHelpers.GetUninitializedObject(typeof(SerializedFile));
        file.fileName = name;
        file.originalPath = name;
        file.version = [2022, 3, 22, 1];
        file.Objects = new List<Object>();
        file.ObjectsDic = new Dictionary<long, Object>();
        typeof(SerializedFile).GetField("objectCollectionLock", BindingFlags.Instance | BindingFlags.NonPublic)?.SetValue(file, new object());
        return file;
    }

    private static SerializedProperty MakeProp(
        string name,
        string description,
        SerializedPropertyType type,
        ShaderPropertyFlags flags = ShaderPropertyFlags.None,
        TextureDimension texDim = TextureDimension.Tex2D,
        float[]? defValue = null)
    {
        var prop = (SerializedProperty)RuntimeHelpers.GetUninitializedObject(typeof(SerializedProperty));
        prop.m_Name = name;
        prop.m_Description = description;
        prop.m_Attributes = Array.Empty<string>();
        prop.m_Type = type;
        prop.m_Flags = (uint)flags;
        prop.m_DefValue = defValue ?? [1f, 1f, 1f, 1f];
        var defTex = (SerializedTextureProperty)RuntimeHelpers.GetUninitializedObject(typeof(SerializedTextureProperty));
        defTex.m_DefaultName = string.Empty;
        defTex.m_TexDim = texDim;
        prop.m_DefTexture = defTex;
        return prop;
    }

    private static Shader RegisterShader(SerializedFile file, long pathId, string shaderName, params SerializedProperty[] props)
    {
        var shader = (Shader)RuntimeHelpers.GetUninitializedObject(typeof(Shader));
        shader.assetsFile = file;
        shader.m_PathID = pathId;
        shader.m_Name = shaderName;
        shader.version = file.version;
        shader.platforms = [ShaderCompilerPlatform.D3D11];

        var propInfo = (SerializedProperties)RuntimeHelpers.GetUninitializedObject(typeof(SerializedProperties));
        propInfo.m_Props = props;

        var parsed = (SerializedShader)RuntimeHelpers.GetUninitializedObject(typeof(SerializedShader));
        parsed.m_Name = shaderName;
        parsed.m_PropInfo = propInfo;
        parsed.m_SubShaders = Array.Empty<SerializedSubShader>();
        shader.m_ParsedForm = parsed;

        file.Objects.Add(shader);
        file.ObjectsDic[pathId] = shader;
        return shader;
    }

    private static Texture2D RegisterTexture2D(SerializedFile file, long pathId, string name)
    {
        var tex = (Texture2D)RuntimeHelpers.GetUninitializedObject(typeof(Texture2D));
        tex.assetsFile = file;
        tex.m_PathID = pathId;
        tex.m_Name = name;
        tex.m_Width = 4;
        tex.m_Height = 4;
        tex.m_TextureFormat = TextureFormat.RGBA32;
        tex.version = file.version;
        tex.image_data = new ResourceReader(new byte[4 * 4 * 4]);
        file.Objects.Add(tex);
        file.ObjectsDic[pathId] = tex;
        return tex;
    }

    private static Cubemap RegisterCubemap(SerializedFile file, long pathId, string name)
    {
        var cube = (Cubemap)RuntimeHelpers.GetUninitializedObject(typeof(Cubemap));
        cube.assetsFile = file;
        cube.m_PathID = pathId;
        cube.m_Name = name;
        cube.version = file.version;
        file.Objects.Add(cube);
        file.ObjectsDic[pathId] = cube;
        return cube;
    }

    private static PPtr<T> MakePPtr<T>(SerializedFile file, long pathId) where T : Object
    {
        var ptr = (PPtr<T>)RuntimeHelpers.GetUninitializedObject(typeof(PPtr<T>));
        ptr.m_FileID = 0;
        ptr.m_PathID = pathId;
        typeof(PPtr<T>).GetField("assetsFile", BindingFlags.Instance | BindingFlags.NonPublic)?.SetValue(ptr, file);
        return ptr;
    }

    private static UnityTexEnv MakeTexEnv(SerializedFile file, long pathId) =>
        new(MakePPtr<Texture>(file, pathId), new Vector2(1f, 1f), Vector2.Zero);

    private static Material CreateMaterial(
        SerializedFile file,
        long pathId,
        string name,
        Shader shader,
        KeyValuePair<string, Color>[]? colors = null,
        KeyValuePair<string, float>[]? floats = null,
        KeyValuePair<string, UnityTexEnv>[]? texEnvs = null)
    {
        var mat = (Material)RuntimeHelpers.GetUninitializedObject(typeof(Material));
        mat.assetsFile = file;
        mat.m_PathID = pathId;
        mat.m_Name = name;
        mat.version = file.version;
        mat.m_Shader = MakePPtr<Shader>(file, shader.m_PathID);
        mat.m_ValidKeywords = Array.Empty<string>();
        mat.m_SavedProperties = new UnityPropertySheet
        {
            m_Colors = colors ?? Array.Empty<KeyValuePair<string, Color>>(),
            m_Floats = floats ?? Array.Empty<KeyValuePair<string, float>>(),
            m_Ints = Array.Empty<KeyValuePair<string, int>>(),
            m_TexEnvs = texEnvs ?? Array.Empty<KeyValuePair<string, UnityTexEnv>>(),
        };
        file.Objects.Add(mat);
        file.ObjectsDic[pathId] = mat;
        return mat;
    }

    private sealed class TestMaterialConverter : ModelConverter
    {
        public TestMaterialConverter() : base(ImageFormat.Png) { }

        public ImportedMaterial ConvertSingle(Material mat)
        {
            var m = typeof(ModelConverter).GetMethod("ConvertMaterial", BindingFlags.Instance | BindingFlags.NonPublic)!;
            return (ImportedMaterial)m.Invoke(this, new object?[] { mat })!;
        }
    }

    [Fact]
    public void ShaderPropertyMetadata_DistinguishesWholeTokenRolesAndBlackboardDescriptions()
    {
        var file = CreateSyntheticFile();
        var shader = RegisterShader(file, 10, "Shader Graphs/SyntheticMaterial",
            MakeProp("_BASE_COLOR_MAP", "BaseColorMap", SerializedPropertyType.Texture),
            MakeProp("_SpecularMap", "SpecularMap", SerializedPropertyType.Texture),
            MakeProp("_AlbedoAlpha", "AlbedoAlpha", SerializedPropertyType.Texture),
            MakeProp("_GlowColor", "Color", SerializedPropertyType.Color, defValue: [0f, 1f, 0f, 1f]),
            MakeProp("Color_A1B2C3D4", "ALBEDO COLOR", SerializedPropertyType.Color, defValue: [0.9f, 0.7f, 0.3f, 1f]),
            MakeProp("_SampleTexture2D_abc12345_Texture_1_Texture2D", "Texture2D", SerializedPropertyType.Texture, ShaderPropertyFlags.NonModifiableTextureData));

        var meta = ShaderPropertyMetadata.GetOrCreate(shader);
        Assert.NotNull(meta);
        Assert.Same(meta, ShaderPropertyMetadata.GetOrCreate(shader)); // Cached via ConditionalWeakTable
        Assert.Equal("_BASE_COLOR_MAP", meta!.DeclaredMainTextureProperty);
        Assert.Equal("Color_A1B2C3D4", meta.DeclaredMainColorProperty);
        Assert.Equal(ShaderTextureSemanticRole.Albedo, meta.GetTextureRole("_BASE_COLOR_MAP"));
        Assert.Equal(ShaderTextureSemanticRole.Specular, meta.GetTextureRole("_SpecularMap"));
        Assert.Equal(ShaderTextureSemanticRole.Albedo, meta.GetTextureRole("_AlbedoAlpha"));
        Assert.True(meta.IsNonModifiableTexture("_SampleTexture2D_abc12345_Texture_1_Texture2D"));
        Assert.True(meta.IsStaleUndeclaredProperty("_Color"));
        Assert.False(meta.IsStaleUndeclaredProperty("Color_A1B2C3D4"));
    }

    [Fact]
    public void ExplicitDiffuseSuffix_OverridesMidNameMaskToken()
    {
        Assert.True(ShaderPropertyMetadata.HasExplicitDiffuseTextureAssetSuffix("T_Character_Mask_Albedo"));
        Assert.False(ModelConverter.IsLikelyNonDiffuseTextureAssetName("T_Character_Mask_Albedo"));
        Assert.True(ModelConverter.IsLikelyNonDiffuseTextureAssetName("T_Hair_1070_mask"));
        Assert.True(ModelConverter.IsLikelyNonDiffuseTextureAssetName("T_Prop_NormalOpenGl"));
        Assert.True(ModelConverter.IsLikelyNonDiffuseTextureAssetName("T_Shirt_SectionMap"));
        Assert.False(ShaderPropertyMetadata.HasExplicitDiffuseTextureAssetSuffix("T_Panel_EmissionColor"));
    }

    [Fact]
    public void ShaderGraphHair_IgnoresNonModifiableInternalMaskAndUsesDeclaredAlbedoColor()
    {
        var file = CreateSyntheticFile();
        var internalMask = RegisterTexture2D(file, 100, "T_Strand_mask");
        var shader = RegisterShader(file, 10, "Shader Graphs/CustomHair",
            MakeProp("Texture2D_11223344", "MAIN TEX", SerializedPropertyType.Texture, ShaderPropertyFlags.NoScaleOffset),
            MakeProp("Color_A1B2C3D4", "ALBEDO COLOR", SerializedPropertyType.Color, defValue: [1f, 1f, 1f, 1f]),
            MakeProp("_SampleTexture2D_1bc480f2_Texture_1_Texture2D", "Texture2D", SerializedPropertyType.Texture, ShaderPropertyFlags.NonModifiableTextureData));

        var mat = CreateMaterial(file, 20, "BlondeHair", shader,
            colors:
            [
                new("_Color", new Color(0.38f, 0.38f, 0.38f, 1f)), // stale undeclared
                new("Color_A1B2C3D4", new Color(0.89f, 0.66f, 0.31f, 1f)),
            ],
            texEnvs:
            [
                new("Texture2D_11223344", MakeTexEnv(file, 0)), // intentionally empty
                new("_SampleTexture2D_1bc480f2_Texture_1_Texture2D", MakeTexEnv(file, internalMask.m_PathID)),
            ]);

        var pbr = MaterialPbrApproximationResolver.Resolve(mat);
        Assert.Null(pbr.BaseColorSlot);
        Assert.Equal(0.89f, pbr.BaseColor.X, 2);
        Assert.Equal(0.66f, pbr.BaseColor.Y, 2);
        Assert.Equal(0.31f, pbr.BaseColor.Z, 2);
        Assert.Equal(ShaderCompositeKind.ProceduralColorTint, pbr.Composite.Kind);

        using var conv = new TestMaterialConverter();
        var exported = conv.ConvertSingle(mat);
        Assert.DoesNotContain(exported.Textures, t => t.Dest == 0);
        Assert.Equal(0.89f, exported.Diffuse.R, 2);
        Assert.Equal(0.66f, exported.Diffuse.G, 2);
        Assert.Equal(0.31f, exported.Diffuse.B, 2);
    }

    [Fact]
    public void ShaderGraphPalette_RejectsCubemapAndNonModifiableAuxiliaryAndClassifiesComposite()
    {
        var file = CreateSyntheticFile();
        var cube = RegisterCubemap(file, 101, "EnvCube");
        var auxLines = RegisterTexture2D(file, 102, "lines_aux");
        var paletteTex = RegisterTexture2D(file, 103, "T_Outfit_SectionMap");
        var shader = RegisterShader(file, 10, "Shader Graphs/CustomPalette",
            MakeProp("_mainTexture", "Main Texture", SerializedPropertyType.Texture),
            MakeProp("_paletteMap", "PALETTEMAP", SerializedPropertyType.Texture),
            MakeProp("_Color0", "Red Channel", SerializedPropertyType.Color),
            MakeProp("_Color1", "Green Channel", SerializedPropertyType.Color),
            MakeProp("_Color2", "Blue Channel", SerializedPropertyType.Color),
            MakeProp("_CubemapAsset_f50bc8c2_Out_0_Cubemap", "Cubemap", SerializedPropertyType.Texture, ShaderPropertyFlags.NonModifiableTextureData, TextureDimension.Cube),
            MakeProp("_SampleTexture2D_755e8e20_Texture_1_Texture2D", "Texture2D", SerializedPropertyType.Texture, ShaderPropertyFlags.NonModifiableTextureData));

        var mat = CreateMaterial(file, 20, "PaletteOutfit", shader,
            colors:
            [
                new("_Color0", new Color(1f, 0.2f, 0.6f, 1f)),
                new("_Color1", new Color(0.2f, 0.4f, 1f, 1f)),
                new("_Color2", new Color(0.1f, 0.9f, 0.3f, 1f)),
            ],
            texEnvs:
            [
                new("_mainTexture", MakeTexEnv(file, 0)),
                new("_paletteMap", MakeTexEnv(file, paletteTex.m_PathID)),
                new("_CubemapAsset_f50bc8c2_Out_0_Cubemap", MakeTexEnv(file, cube.m_PathID)),
                new("_SampleTexture2D_755e8e20_Texture_1_Texture2D", MakeTexEnv(file, auxLines.m_PathID)),
            ]);

        var pbr = MaterialPbrApproximationResolver.Resolve(mat);
        Assert.Null(pbr.BaseColorSlot);
        Assert.Equal(ShaderCompositeKind.ChannelPalette, pbr.Composite.Kind);
        Assert.True(pbr.Composite.CanBakeAlbedoOnGpu);

        using var conv = new TestMaterialConverter();
        var exported = conv.ConvertSingle(mat);
        Assert.DoesNotContain(exported.Textures, t => t.Dest == 0);
    }

    [Fact]
    public void CustomMaskAndGlassShaders_MapExplicitAlbedoAndRejectNormalMaps()
    {
        var file = CreateSyntheticFile();
        var maskAlbedo = RegisterTexture2D(file, 200, "T_Hero_Mask_Albedo");
        var maskNormal = RegisterTexture2D(file, 201, "T_Hero_Mask_NormalOpenGl");
        var maskShader = RegisterShader(file, 11, "Shader Graphs/mask",
            MakeProp("_normal", "normal", SerializedPropertyType.Texture),
            MakeProp("_tx", "tx", SerializedPropertyType.Texture),
            MakeProp("_emission", "emission", SerializedPropertyType.Texture));
        var maskMat = CreateMaterial(file, 21, "HeroMask", maskShader,
            texEnvs:
            [
                new("_emission", MakeTexEnv(file, maskNormal.m_PathID)),
                new("_normal", MakeTexEnv(file, maskNormal.m_PathID)),
                new("_tx", MakeTexEnv(file, maskAlbedo.m_PathID)),
            ]);

        var maskPbr = MaterialPbrApproximationResolver.Resolve(maskMat);
        Assert.Equal("_tx", maskPbr.BaseColorSlot?.PropertyName);
        Assert.Equal("T_Hero_Mask_Albedo", maskPbr.BaseColorSlot?.TextureName);

        using (var conv = new TestMaterialConverter())
        {
            var exported = conv.ConvertSingle(maskMat);
            var diff = exported.Textures.FirstOrDefault(t => t.Dest == 0);
            Assert.NotNull(diff);
            Assert.StartsWith("T_Hero_Mask_Albedo", diff!.Name);
        }

        var glassNormal = RegisterTexture2D(file, 202, "T_Window_NormalMap");
        var glassShader = RegisterShader(file, 12, "Shader Graphs/glass",
            MakeProp("_glass", "glass", SerializedPropertyType.Texture));
        var glassMat = CreateMaterial(file, 22, "WindowGlass", glassShader,
            texEnvs: [new("_glass", MakeTexEnv(file, glassNormal.m_PathID))]);

        var glassPbr = MaterialPbrApproximationResolver.Resolve(glassMat);
        Assert.Null(glassPbr.BaseColorSlot);
    }

    [Fact]
    public void ModelConverter_CompositeAlbedoBaker_OnlyRunsForCompositeMaterialsAndNeutralizesTint()
    {
        var file = CreateSyntheticFile();
        var mainTex = RegisterTexture2D(file, 300, "T_Face_Base");
        var eyeTex = RegisterTexture2D(file, 301, "T_Face_Eyeshadow");
        var cheekTex = RegisterTexture2D(file, 302, "T_Face_Cheek");
        var lipsTex = RegisterTexture2D(file, 303, "T_Face_Lips");

        var makeupShader = RegisterShader(file, 13, "Shader Graphs/LayeredMakeup",
            MakeProp("Texture2D_11223344", "MAIN TEX", SerializedPropertyType.Texture),
            MakeProp("_eyeshadowTexture", "EYESHADOW", SerializedPropertyType.Texture),
            MakeProp("_cheekTexture", "CHEEK", SerializedPropertyType.Texture),
            MakeProp("_lipsTexture", "LIPS", SerializedPropertyType.Texture));

        var makeupMat = CreateMaterial(file, 23, "FaceMakeup", makeupShader,
            colors: [new("_Color", new Color(0.4f, 0.4f, 0.4f, 1f))],
            texEnvs:
            [
                new("Texture2D_11223344", MakeTexEnv(file, mainTex.m_PathID)),
                new("_eyeshadowTexture", MakeTexEnv(file, eyeTex.m_PathID)),
                new("_cheekTexture", MakeTexEnv(file, cheekTex.m_PathID)),
                new("_lipsTexture", MakeTexEnv(file, lipsTex.m_PathID)),
            ]);

        var stdShader = RegisterShader(file, 14, "Universal Render Pipeline/Lit",
            MakeProp("_BaseMap", "Base Map", SerializedPropertyType.Texture, ShaderPropertyFlags.MainTexture),
            MakeProp("_BaseColor", "Base Color", SerializedPropertyType.Color, ShaderPropertyFlags.MainColor));
        var stdMat = CreateMaterial(file, 24, "StandardProp", stdShader,
            colors: [new("_BaseColor", new Color(0.8f, 0.5f, 0.3f, 1f)), new("_Color", new Color(1f, 1f, 1f, 1f))],
            texEnvs: [new("_BaseMap", MakeTexEnv(file, mainTex.m_PathID))]);

        int bakeCalls = 0;
        using var scope = ModelConverter.PushCompositeAlbedoBaker((m, s, comp, fmt) =>
        {
            bakeCalls++;
            Assert.Equal(ShaderCompositeKind.MultiLayerOverlay, comp.Kind);
            return new ImportedTexture(new byte[] { 137, 80, 78, 71 }, $"{m.m_Name}_BakedAlbedo.png");
        });

        using var conv = new TestMaterialConverter();
        var bakedExport = conv.ConvertSingle(makeupMat);
        var stdExport = conv.ConvertSingle(stdMat);

        Assert.Equal(1, bakeCalls);
        Assert.Equal("FaceMakeup_BakedAlbedo.png", bakedExport.Textures.First(t => t.Dest == 0).Name);
        Assert.Equal(1f, bakedExport.Diffuse.R, 3);
        Assert.Equal(1f, bakedExport.Diffuse.G, 3);
        Assert.Equal(1f, bakedExport.Diffuse.B, 3);

        // Standard URP/Lit skipped baker and preferred _BaseColor over stale _Color
        Assert.StartsWith("T_Face_Base", stdExport.Textures.First(t => t.Dest == 0).Name);
        Assert.Equal(0.8f, stdExport.Diffuse.R, 2);
        Assert.Equal(0.5f, stdExport.Diffuse.G, 2);
        Assert.Equal(0.3f, stdExport.Diffuse.B, 2);
    }

    [Fact]
    public void MaterialEditorViewModel_DisplaysBlackboardDescriptionsAndFiltersInternalAndUnusedProperties()
    {
        var file = CreateSyntheticFile();
        var paletteTex = RegisterTexture2D(file, 400, "T_Dress_SectionMap");
        var internalTex = RegisterTexture2D(file, 401, "T_Internal_Lines");
        var shader = RegisterShader(file, 15, "Shader Graphs/CustomPalette",
            MakeProp("_mainTexture", "Main Texture", SerializedPropertyType.Texture),
            MakeProp("_paletteMap", "Palette Map", SerializedPropertyType.Texture),
            MakeProp("Color_A1B2C3D4", "ALBEDO COLOR", SerializedPropertyType.Color),
            MakeProp("_Color0", "Red Channel", SerializedPropertyType.Color),
            MakeProp("_SampleTexture2D_755e8e20_Texture_1_Texture2D", "Texture2D", SerializedPropertyType.Texture, ShaderPropertyFlags.NonModifiableTextureData));

        var mat = CreateMaterial(file, 25, "DressMat", shader,
            colors:
            [
                new("_Color", new Color(0.38f, 0.38f, 0.38f, 1f)), // stale unused
                new("Color_A1B2C3D4", new Color(1f, 0.8f, 0.6f, 1f)),
                new("_Color0", new Color(0.9f, 0.2f, 0.5f, 1f)),
            ],
            texEnvs:
            [
                new("_mainTexture", MakeTexEnv(file, 0)),
                new("_paletteMap", MakeTexEnv(file, paletteTex.m_PathID)),
                new("_SampleTexture2D_755e8e20_Texture_1_Texture2D", MakeTexEnv(file, internalTex.m_PathID)),
            ]);

        var vm = new MaterialEditorViewModel(mat);

        Assert.True(vm.HasCompositeNotice);
        Assert.Contains("_paletteMap", vm.CompositeNoticeText);
        Assert.True(vm.HasInternalOrUnusedProperties);
        Assert.Equal(2, vm.InternalOrUnusedPropertyCount); // stale _Color + internal _SampleTexture2D_*

        // Default view hides internal/unused rows and shows Blackboard descriptions
        Assert.False(vm.ShowInternalAndUnusedProperties);
        Assert.DoesNotContain(vm.FilteredColors, c => c.PropertyName == "_Color");
        Assert.DoesNotContain(vm.FilteredTextures, t => t.PropertyName.StartsWith("_SampleTexture2D_"));

        var albedoRow = Assert.Single(vm.FilteredColors, c => c.PropertyName == "Color_A1B2C3D4");
        Assert.Equal("ALBEDO COLOR (Color_A1B2C3D4)", albedoRow.DisplayLabel);

        var paletteRow = Assert.Single(vm.FilteredTextures, t => t.PropertyName == "_paletteMap");
        Assert.Equal("Palette Map (_paletteMap)", paletteRow.DisplayLabel);

        // Toggling ShowInternalAndUnusedProperties reveals them with explicit badges
        vm.ShowInternalAndUnusedProperties = true;
        var staleColor = Assert.Single(vm.FilteredColors, c => c.PropertyName == "_Color");
        Assert.Equal("Unused", staleColor.StatusBadgeText);
        var internalSlot = Assert.Single(vm.FilteredTextures, t => t.PropertyName.StartsWith("_SampleTexture2D_"));
        Assert.Equal("Internal", internalSlot.StatusBadgeText);
    }

    [Fact]
    public void ShaderPreviewService_DetectsUnityCrunchVersionThreshold()
    {
        Assert.False(ShaderPreviewService.IsUnityCrunchVersion([5, 6, 7]));
        Assert.False(ShaderPreviewService.IsUnityCrunchVersion([2017, 2, 5]));
        Assert.True(ShaderPreviewService.IsUnityCrunchVersion([2017, 3, 0]));
        Assert.True(ShaderPreviewService.IsUnityCrunchVersion([2018, 4, 36]));
        Assert.True(ShaderPreviewService.IsUnityCrunchVersion([2022, 3, 22]));
        Assert.True(ShaderPreviewService.IsUnityCrunchVersion([6000, 0, 23]));
    }
}

#nullable enable
using System;
using System.Buffers.Binary;
using System.Collections;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using AssetStudio.Editing;
using Xunit;

namespace AssetStudio.Tests;

public sealed class MaterialEditorTests
{
    private const string FixtureEntry = "CAB-5976fa93cd5840156543c9067460ab4e";

    private const long Fixture60003MatPathId = -8695491798070041847L;      // fixture_mat
    private const long Fixture60003StandardPathId = -3248209466632266534L; // fixture_standard
    private const long Fixture60003TextPathId = 2639920777864570373L;      // non-Material TextAsset

    private const long Fixture60005MatPathId = -7825535138539257437L;      // fixture_mat
    private const long Fixture60005StandardPathId = 6430244120600495548L;  // fixture_standard
    private const long Fixture60005TexRgbaPathId = -8534923478801789395L;  // tex_rgba32

    private static string Fixture60003Bundle => UnityFixtureCorpus.File("6000.3/fixture/StandaloneWindows64/lz4/fixture");
    private static string Fixture60005Bundle => UnityFixtureCorpus.File("6000.5/fixture/StandaloneWindows64/lz4/fixture");
    private static string Fixture60005RawBundle => UnityFixtureCorpus.File("6000.5/fixture/StandaloneWindows64/raw-notypetree/fixture");
    private static string Fixture60005PlayerAssets => UnityFixtureCorpus.File("6000.5/player-mono/sharedassets0.assets");

    [Theory]
    [InlineData(UnityFsCompressionMode.None)]
    [InlineData(UnityFsCompressionMode.Lz4)]
    [InlineData(UnityFsCompressionMode.Lz4HC)]
    public void WriteBundleEditedCopy_EditsRealUnity60003And60005MaterialsAcrossCompressionModesAndPreservesOtherObjects(
        UnityFsCompressionMode compression)
    {
        var temp = Directory.CreateTempSubdirectory("as-mat-bundle-");
        try
        {
            foreach (var (bundlePath, matPathId, newTexPathId, newShaderPathId) in new[]
            {
                (Fixture60003Bundle, Fixture60003StandardPathId, -3945229536420818757L, 5912991908845302872L),
                (Fixture60005Bundle, Fixture60005StandardPathId, Fixture60005TexRgbaPathId, -4850512016903265157L)
            })
            {
                byte[] sourceBefore = File.ReadAllBytes(bundlePath);
                var originalRawObjects = ReadAllRawObjects(bundlePath);

                var spec = new MaterialEditSpec
                {
                    Colors = new Dictionary<string, Color>
                    {
                        ["_Color"] = new Color(0.85f, 0.25f, 0.125f, 0.75f),
                        ["_RimTint"] = new Color(0.1f, 0.9f, 0.4f, 1.0f)
                    },
                    Floats = new Dictionary<string, float>
                    {
                        ["_Metallic"] = 0.875f,
                        ["_Glossiness"] = 0.25f,
                        ["_CustomWaveSpeed"] = 3.5f
                    },
                    Ints = new Dictionary<string, int>
                    {
                        ["_StencilRef"] = 7,
                        ["_CullMode"] = 2
                    },
                    Textures = new[]
                    {
                        new MaterialTexturePatch("_MainTex", FileId: 0, PathId: newTexPathId, Scale: new Vector2(2.5f, 3.0f), Offset: new Vector2(0.25f, -0.5f)),
                        new MaterialTexturePatch("_BumpMap", Scale: new Vector2(4.0f, 4.0f)), // preserve existing FileId/PathId/Offset
                        new MaterialTexturePatch("_AddedDetailTex", PathId: newTexPathId),   // default FileId=0, Scale=(1,1), Offset=(0,0)
                        new MaterialTexturePatch("_BlankTexSlot")                            // all defaults
                    },
                    RemoveProperties = new[] { "_Parallax", "_ParallaxMap", "_UnusedNonExistentKey" },
                    ShaderPPtr = (0, newShaderPathId),
                    CustomRenderQueue = 3000,
                    EnableInstancingVariants = true,
                    DoubleSidedGI = true,
                    AddValidKeywords = new[] { "_EMISSION", "_NORMALMAP" }
                };

                string outUncompressed = Path.Combine(temp.FullName, $"uncomp_{matPathId}.bundle");
                string outTarget = Path.Combine(temp.FullName, $"out_{compression}_{matPathId}.bundle");

                var rawRes = MaterialEditor.WriteBundleEditedCopy(
                    bundlePath, FixtureEntry, matPathId, spec, outUncompressed, UnityFsCompressionMode.None);
                var res = compression == UnityFsCompressionMode.None
                    ? rawRes
                    : MaterialEditor.WriteBundleEditedCopy(
                        bundlePath, FixtureEntry, matPathId, spec, outTarget, compression);

                string verifyPath = compression == UnityFsCompressionMode.None ? outUncompressed : outTarget;

                // Source file must remain untouched
                Assert.Equal(sourceBefore, File.ReadAllBytes(bundlePath));

                Assert.Equal(Path.GetFullPath(verifyPath), res.OutputFilePath);
                Assert.Equal(matPathId, res.PathId);
                // 2 colors + 3 floats + 2 ints + 4 textures + 2 removed (_Parallax & _ParallaxMap) + shader + queue + instancing + doubleSided + 2 keywords = 19
                Assert.Equal(19, res.PatchedPropertyCount);
                Assert.NotNull(res.BundleRepackResult);
                Assert.Equal(compression, res.BundleRepackResult!.CompressionMode);

                if (compression != UnityFsCompressionMode.None)
                {
                    Assert.True(res.BundleRepackResult.CompressedFileSize < rawRes.BundleRepackResult!.CompressedFileSize,
                        $"Expected {compression} bundle size ({res.BundleRepackResult.CompressedFileSize}) < uncompressed ({rawRes.BundleRepackResult.CompressedFileSize}).");
                }

                // Verify UnityFS compression flag in header
                using (var fs = File.OpenRead(verifyPath))
                using (var fr = new FileReader(verifyPath, fs))
                {
                    var bf = new BundleFile(fr);
                    var flagMask = bf.m_Header.flags & ArchiveFlags.CompressionTypeMask;
                    Assert.Equal(compression switch
                    {
                        UnityFsCompressionMode.None => (ArchiveFlags)CompressionType.None,
                        UnityFsCompressionMode.Lz4 => (ArchiveFlags)CompressionType.Lz4,
                        UnityFsCompressionMode.Lz4HC => (ArchiveFlags)CompressionType.Lz4HC,
                        _ => throw new ArgumentOutOfRangeException()
                    }, flagMask);
                }

                // Reload with AssetsManager and verify edited Material + exact TypeTree consumption + untouched sibling objects
                using var am = new AssetsManager();
                am.LoadFiles(verifyPath);
                var sf = Assert.Single(am.assetsFileList);
                Assert.Equal(originalRawObjects.Count, sf.Objects.Count);

                var mat = sf.Objects.OfType<Material>().Single(m => m.m_PathID == matPathId);
                Assert.Equal("fixture_standard", mat.m_Name);
                Assert.Equal(0, mat.m_Shader.m_FileID);
                Assert.Equal(newShaderPathId, mat.m_Shader.m_PathID);

                var colors = mat.m_SavedProperties.m_Colors.ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.Ordinal);
                Assert.Equal(new Color(0.85f, 0.25f, 0.125f, 0.75f), colors["_Color"]);
                Assert.Equal(new Color(0.1f, 0.9f, 0.4f, 1.0f), colors["_RimTint"]);
                Assert.Equal(new Color(0f, 0f, 0f, 1f), colors["_EmissionColor"]); // untouched

                var floats = mat.m_SavedProperties.m_Floats.ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.Ordinal);
                Assert.Equal(0.875f, floats["_Metallic"]);
                Assert.Equal(0.25f, floats["_Glossiness"]);
                Assert.Equal(3.5f, floats["_CustomWaveSpeed"]);
                Assert.Equal(1f, floats["_BumpScale"]); // untouched
                Assert.False(floats.ContainsKey("_Parallax"));

                var ints = mat.m_SavedProperties.m_Ints.ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.Ordinal);
                Assert.Equal(7, ints["_StencilRef"]);
                Assert.Equal(2, ints["_CullMode"]);

                var texEnvs = mat.m_SavedProperties.m_TexEnvs.ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.Ordinal);
                Assert.False(texEnvs.ContainsKey("_ParallaxMap"));
                Assert.Equal(0, texEnvs["_MainTex"].m_Texture.m_FileID);
                Assert.Equal(newTexPathId, texEnvs["_MainTex"].m_Texture.m_PathID);
                Assert.Equal(new Vector2(2.5f, 3.0f), texEnvs["_MainTex"].m_Scale);
                Assert.Equal(new Vector2(0.25f, -0.5f), texEnvs["_MainTex"].m_Offset);

                Assert.Equal(0, texEnvs["_BumpMap"].m_Texture.m_FileID);
                Assert.Equal(0L, texEnvs["_BumpMap"].m_Texture.m_PathID);
                Assert.Equal(new Vector2(4.0f, 4.0f), texEnvs["_BumpMap"].m_Scale);
                Assert.Equal(Vector2.Zero, texEnvs["_BumpMap"].m_Offset);

                Assert.Equal(0, texEnvs["_AddedDetailTex"].m_Texture.m_FileID);
                Assert.Equal(newTexPathId, texEnvs["_AddedDetailTex"].m_Texture.m_PathID);
                Assert.Equal(new Vector2(1f, 1f), texEnvs["_AddedDetailTex"].m_Scale);
                Assert.Equal(Vector2.Zero, texEnvs["_AddedDetailTex"].m_Offset);

                Assert.Equal(0, texEnvs["_BlankTexSlot"].m_Texture.m_FileID);
                Assert.Equal(0L, texEnvs["_BlankTexSlot"].m_Texture.m_PathID);
                Assert.Equal(new Vector2(1f, 1f), texEnvs["_BlankTexSlot"].m_Scale);
                Assert.Equal(Vector2.Zero, texEnvs["_BlankTexSlot"].m_Offset);

                // Verify TypeTree fields (render queue, instancing, GI, keywords, lightmap flags) and exact byte consumption
                var objInfo = sf.ObjectInfoDic[matPathId];
                var tt = objInfo.serializedType?.m_Type;
                Assert.NotNull(tt);
                using (var cloneReader = sf.reader.Clone())
                {
                    var objReader = new ObjectReader(cloneReader, sf, objInfo);
                    var parsed = TypeTreeHelper.ReadType(tt!, objReader);
                    Assert.Equal(objInfo.byteSize, (uint)(objReader.Position - objInfo.byteStart));
                    Assert.Equal(3000, Convert.ToInt32(parsed["m_CustomRenderQueue"], CultureInfo.InvariantCulture));
                    Assert.True(Convert.ToBoolean(parsed["m_EnableInstancingVariants"], CultureInfo.InvariantCulture));
                    Assert.True(Convert.ToBoolean(parsed["m_DoubleSidedGI"], CultureInfo.InvariantCulture));
                    Assert.Equal(4u, Convert.ToUInt32(parsed["m_LightmapFlags"], CultureInfo.InvariantCulture));
                    var kwList = Assert.IsAssignableFrom<IList>(parsed["m_ValidKeywords"]);
                    Assert.Equal(new[] { "_EMISSION", "_NORMALMAP" }, kwList.Cast<string>().ToArray());
                }

                // Every unaffected object in the bundle must remain byte-identical
                var editedRawObjects = ReadAllRawObjects(verifyPath);
                Assert.Equal(originalRawObjects.Count, editedRawObjects.Count);
                foreach (var (pid, beforeBytes) in originalRawObjects)
                {
                    if (pid == matPathId) continue;
                    Assert.Equal(beforeBytes, editedRawObjects[pid]);
                }

                // Second pass: remove one keyword, add another, and preserve existing texture PPtr while updating Offset only
                if (compression == UnityFsCompressionMode.Lz4HC)
                {
                    string secondPassPath = Path.Combine(temp.FullName, $"pass2_{matPathId}.bundle");
                    var pass2Spec = new MaterialEditSpec
                    {
                        RemoveValidKeywords = new[] { "_NORMALMAP" },
                        AddValidKeywords = new[] { "_EMISSION", "_ALPHATEST_ON" }, // _EMISSION already exists -> deduplicated
                        Textures = new[]
                        {
                            new MaterialTexturePatch("_MainTex", Offset: new Vector2(0.75f, 0.125f))
                        }
                    };
                    var pass2Res = MaterialEditor.WriteBundleEditedCopy(
                        verifyPath, FixtureEntry, matPathId, pass2Spec, secondPassPath, UnityFsCompressionMode.Lz4HC);
                    // 1 removed keyword + 1 newly added keyword + 1 texture patch = 3
                    Assert.Equal(3, pass2Res.PatchedPropertyCount);

                    using var am2 = new AssetsManager();
                    am2.LoadFiles(secondPassPath);
                    var sf2 = Assert.Single(am2.assetsFileList);
                    var mat2 = sf2.Objects.OfType<Material>().Single(m => m.m_PathID == matPathId);
                    var mainTex = mat2.m_SavedProperties.m_TexEnvs.Single(kv => kv.Key == "_MainTex").Value;
                    Assert.Equal(0, mainTex.m_Texture.m_FileID);
                    Assert.Equal(newTexPathId, mainTex.m_Texture.m_PathID);
                    Assert.Equal(new Vector2(2.5f, 3.0f), mainTex.m_Scale);
                    Assert.Equal(new Vector2(0.75f, 0.125f), mainTex.m_Offset);

                    var tree2 = mat2.ToType()!;
                    var kw2 = Assert.IsAssignableFrom<IList>(tree2["m_ValidKeywords"]).Cast<string>().ToArray();
                    Assert.Equal(new[] { "_EMISSION", "_ALPHATEST_ON" }, kw2);
                }
            }
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }

    [Fact]
    public void WriteBundleEditedCopy_EditsStrippedNoTypeTreeUnity60005BundleAndPreservesSiblings()
    {
        var temp = Directory.CreateTempSubdirectory("as-mat-rawbundle-");
        try
        {
            var originalRawObjects = ReadAllRawObjects(Fixture60005RawBundle);
            string outBundle = Path.Combine(temp.FullName, "edited_raw_mat.bundle");

            var spec = new MaterialEditSpec
            {
                Colors = new Dictionary<string, Color>
                {
                    ["_Tint"] = new Color(0.5f, 0.25f, 0.75f, 1.0f),
                    ["_ExtraColor"] = new Color(1f, 0f, 0.5f, 0.25f)
                },
                Floats = new Dictionary<string, float>
                {
                    ["_Strength"] = 4.25f,
                    ["_AddedFloat"] = -2.5f
                },
                Ints = new Dictionary<string, int>
                {
                    ["_ModeInt"] = 3
                },
                Textures = new[]
                {
                    new MaterialTexturePatch("_MainTex", Scale: new Vector2(3f, 2f), Offset: new Vector2(0.5f, 0.25f)),
                    new MaterialTexturePatch("_MaskTex", FileId: 1, PathId: 987654321L)
                },
                CustomRenderQueue = 2450,
                EnableInstancingVariants = true,
                DoubleSidedGI = true,
                AddValidKeywords = new[] { "CUSTOM_KW_A", "CUSTOM_KW_B" }
            };

            var res = MaterialEditor.WriteBundleEditedCopy(
                Fixture60005RawBundle, FixtureEntry, Fixture60005MatPathId, spec, outBundle, UnityFsCompressionMode.Lz4HC);
            Assert.Equal(Fixture60005MatPathId, res.PathId);
            Assert.Equal(12, res.PatchedPropertyCount);

            using var am = new AssetsManager();
            am.LoadFiles(outBundle);
            var sf = Assert.Single(am.assetsFileList);
            Assert.DoesNotContain(sf.m_Types, t => t.m_Type?.m_Nodes.Count > 0);

            var mat = sf.Objects.OfType<Material>().Single(m => m.m_PathID == Fixture60005MatPathId);
            Assert.Equal("fixture_mat", mat.m_Name);
            Assert.Equal(2450, mat.m_CustomRenderQueue);
            Assert.True(mat.m_EnableInstancingVariants);
            Assert.True(mat.m_DoubleSidedGI);
            Assert.Equal(new[] { "CUSTOM_KW_A", "CUSTOM_KW_B" }, mat.m_ValidKeywords);

            var mainTex = mat.m_SavedProperties.m_TexEnvs.Single(kv => kv.Key == "_MainTex").Value;
            Assert.Equal(0, mainTex.m_Texture.m_FileID);
            Assert.Equal(Fixture60005TexRgbaPathId, mainTex.m_Texture.m_PathID); // preserved!
            Assert.Equal(new Vector2(3f, 2f), mainTex.m_Scale);
            Assert.Equal(new Vector2(0.5f, 0.25f), mainTex.m_Offset);

            var maskTex = mat.m_SavedProperties.m_TexEnvs.Single(kv => kv.Key == "_MaskTex").Value;
            Assert.Equal(1, maskTex.m_Texture.m_FileID);
            Assert.Equal(987654321L, maskTex.m_Texture.m_PathID);
            Assert.Equal(new Vector2(1f, 1f), maskTex.m_Scale);
            Assert.Equal(Vector2.Zero, maskTex.m_Offset);

            Assert.Equal(3, mat.m_SavedProperties.m_Ints.Single(kv => kv.Key == "_ModeInt").Value);
            Assert.Equal(4.25f, mat.m_SavedProperties.m_Floats.Single(kv => kv.Key == "_Strength").Value);
            Assert.Equal(-2.5f, mat.m_SavedProperties.m_Floats.Single(kv => kv.Key == "_AddedFloat").Value);
            Assert.Equal(new Color(0.5f, 0.25f, 0.75f, 1.0f), mat.m_SavedProperties.m_Colors.Single(kv => kv.Key == "_Tint").Value);
            Assert.Equal(new Color(1f, 0f, 0.5f, 0.25f), mat.m_SavedProperties.m_Colors.Single(kv => kv.Key == "_ExtraColor").Value);

            var editedRawObjects = ReadAllRawObjects(outBundle);
            Assert.Equal(originalRawObjects.Count, editedRawObjects.Count);
            foreach (var (pid, beforeBytes) in originalRawObjects)
            {
                if (pid == Fixture60005MatPathId) continue;
                Assert.Equal(beforeBytes, editedRawObjects[pid]);
            }
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }

    [Fact]
    public void WriteStandaloneEditedCopy_EditsRealUnity60005PlayerSharedAssetsAndPreservesAllSiblings()
    {
        var temp = Directory.CreateTempSubdirectory("as-mat-standalone-");
        try
        {
            const long targetMatPathId = 4L; // fixture_standard in player-mono/sharedassets0.assets
            byte[] sourceBefore = File.ReadAllBytes(Fixture60005PlayerAssets);
            var originalRawObjects = ReadAllRawObjects(Fixture60005PlayerAssets);

            string outputPath = Path.Combine(temp.FullName, "sharedassets0_edited.assets");
            var spec = new MaterialEditSpec
            {
                Colors = new Dictionary<string, Color>
                {
                    ["_Color"] = new Color(1f, 0.5f, 0.25f, 0.8f)
                },
                Floats = new Dictionary<string, float>
                {
                    ["_Metallic"] = 0.6f,
                    ["_CustomGlow"] = 2.0f
                },
                Ints = new Dictionary<string, int>
                {
                    ["_QualityTier"] = 4
                },
                Textures = new[]
                {
                    new MaterialTexturePatch("_MainTex", FileId: 0, PathId: 6L, Scale: new Vector2(2f, 2f), Offset: new Vector2(0.1f, 0.2f))
                },
                RemoveProperties = new[] { "_DetailMask", "_UVSec" },
                ShaderPPtr = (0, 1L),
                CustomRenderQueue = 2999,
                EnableInstancingVariants = true,
                DoubleSidedGI = false,
                AddValidKeywords = new[] { "_METALLICGLOSSMAP" }
            };

            var res = MaterialEditor.WriteStandaloneEditedCopy(Fixture60005PlayerAssets, targetMatPathId, spec, outputPath);
            Assert.Equal(Path.GetFullPath(outputPath), res.OutputFilePath);
            Assert.Equal(targetMatPathId, res.PathId);
            Assert.Null(res.BundleRepackResult);
            Assert.Equal(12, res.PatchedPropertyCount);
            Assert.Equal(sourceBefore, File.ReadAllBytes(Fixture60005PlayerAssets));

            using var am = new AssetsManager();
            am.LoadFiles(outputPath);
            var sf = Assert.Single(am.assetsFileList);
            var mat = sf.Objects.OfType<Material>().Single(m => m.m_PathID == targetMatPathId);

            Assert.Equal("fixture_standard", mat.m_Name);
            Assert.Equal(0, mat.m_Shader.m_FileID);
            Assert.Equal(1L, mat.m_Shader.m_PathID);
            Assert.Equal(2999, mat.m_CustomRenderQueue);
            Assert.True(mat.m_EnableInstancingVariants);
            Assert.False(mat.m_DoubleSidedGI);
            Assert.Equal(new[] { "_METALLICGLOSSMAP" }, mat.m_ValidKeywords);
            Assert.Equal(new Color(1f, 0.5f, 0.25f, 0.8f), mat.m_SavedProperties.m_Colors.Single(kv => kv.Key == "_Color").Value);
            Assert.Equal(0.6f, mat.m_SavedProperties.m_Floats.Single(kv => kv.Key == "_Metallic").Value);
            Assert.Equal(2.0f, mat.m_SavedProperties.m_Floats.Single(kv => kv.Key == "_CustomGlow").Value);
            Assert.Equal(4, mat.m_SavedProperties.m_Ints.Single(kv => kv.Key == "_QualityTier").Value);
            Assert.DoesNotContain(mat.m_SavedProperties.m_TexEnvs, kv => kv.Key == "_DetailMask");
            Assert.DoesNotContain(mat.m_SavedProperties.m_Floats, kv => kv.Key == "_UVSec");

            var mainTex = mat.m_SavedProperties.m_TexEnvs.Single(kv => kv.Key == "_MainTex").Value;
            Assert.Equal(0, mainTex.m_Texture.m_FileID);
            Assert.Equal(6L, mainTex.m_Texture.m_PathID);
            Assert.Equal(new Vector2(2f, 2f), mainTex.m_Scale);
            Assert.Equal(new Vector2(0.1f, 0.2f), mainTex.m_Offset);

            // Verify every sibling object (Default-Skybox, fixture_mat, Texture2Ds, etc.) is byte-identical
            var editedRawObjects = ReadAllRawObjects(outputPath);
            Assert.Equal(originalRawObjects.Count, editedRawObjects.Count);
            foreach (var (pid, beforeBytes) in originalRawObjects)
            {
                if (pid == targetMatPathId) continue;
                Assert.Equal(beforeBytes, editedRawObjects[pid]);
            }
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }

    [Fact]
    public void PatchSerializedFileBytes_PreservesMaterialVariantParentLockedPropertiesInvalidKeywordsAndTrailingFieldsViaTypeTree()
    {
        byte[] originalFile = BuildSyntheticMaterialVariantFileWithTypeTree(
            unityVersion: "6000.3.18f1",
            materialPathId: 100L,
            siblingTextPathId: 200L);

        var spec = new MaterialEditSpec
        {
            Colors = new Dictionary<string, Color>
            {
                ["_BaseColor"] = new Color(0.2f, 0.4f, 0.6f, 1.0f),
                ["_AddedColor"] = new Color(0.9f, 0.8f, 0.7f, 0.5f)
            },
            Floats = new Dictionary<string, float>
            {
                ["_Smoothness"] = 0.9f
            },
            Ints = new Dictionary<string, int>
            {
                ["_VariantFlag"] = 42
            },
            Textures = new[]
            {
                // Preserve existing FileId=1 and Scale=(2, 3), update only PathId and Offset
                new MaterialTexturePatch("_BaseMap", PathId: 88888L, Offset: new Vector2(0.25f, 0.75f)),
                // Add new texture slot with defaults for FileId/Offset
                new MaterialTexturePatch("_EmissionMap", PathId: 99999L, Scale: new Vector2(0.5f, 0.5f))
            },
            RemoveProperties = new[] { "_ObsoleteFloat", "_ObsoleteColor", "_ObsoleteInt", "_ObsoleteTex" },
            ShaderPPtr = (2, 77777L),
            CustomRenderQueue = 3100,
            EnableInstancingVariants = false,
            DoubleSidedGI = true,
            RemoveValidKeywords = new[] { "_OLD_KW" },
            AddValidKeywords = new[] { "_VARIANT_KW_NEW" }
        };

        byte[] editedFile = MaterialEditor.PatchSerializedFileBytes(originalFile, 100L, spec);

        using var am = new AssetsManager();
        using var ms = new MemoryStream(editedFile, writable: false);
        using var fr = FileReader.OpenPlain("variant.assets", ms);
        var sf = new SerializedFile(fr, am);

        var matInfo = sf.ObjectInfoDic[100L];
        var matReader = new ObjectReader(fr, sf, matInfo);
        var mat = new Material(matReader);

        Assert.Equal("Mat_Variant_Hero", mat.m_Name);
        Assert.Equal(new[] { "SHADOWCASTER" }, mat.disabledShaderPasses);
        Assert.Equal(new KeyValuePair<string, string>("RenderType", "Transparent"), Assert.Single(mat.stringTagMap));
        Assert.Equal(2, mat.m_Shader.m_FileID);
        Assert.Equal(77777L, mat.m_Shader.m_PathID);
        Assert.Equal(1, mat.m_Parent.m_FileID);
        Assert.Equal(555555L, mat.m_Parent.m_PathID);

        var baseMap = mat.m_SavedProperties.m_TexEnvs.Single(kv => kv.Key == "_BaseMap").Value;
        Assert.Equal(1, baseMap.m_Texture.m_FileID);       // preserved
        Assert.Equal(88888L, baseMap.m_Texture.m_PathID);  // updated
        Assert.Equal(new Vector2(2f, 3f), baseMap.m_Scale); // preserved
        Assert.Equal(new Vector2(0.25f, 0.75f), baseMap.m_Offset); // updated

        var emissMap = mat.m_SavedProperties.m_TexEnvs.Single(kv => kv.Key == "_EmissionMap").Value;
        Assert.Equal(0, emissMap.m_Texture.m_FileID);
        Assert.Equal(99999L, emissMap.m_Texture.m_PathID);
        Assert.Equal(new Vector2(0.5f, 0.5f), emissMap.m_Scale);
        Assert.Equal(Vector2.Zero, emissMap.m_Offset);

        Assert.DoesNotContain(mat.m_SavedProperties.m_TexEnvs, kv => kv.Key == "_ObsoleteTex");
        Assert.DoesNotContain(mat.m_SavedProperties.m_Ints, kv => kv.Key == "_ObsoleteInt");
        Assert.DoesNotContain(mat.m_SavedProperties.m_Floats, kv => kv.Key == "_ObsoleteFloat");
        Assert.DoesNotContain(mat.m_SavedProperties.m_Colors, kv => kv.Key == "_ObsoleteColor");

        // Verify ALL unedited Material Variant + trailing fields via full TypeTree read and exact byte consumption
        var ttReader = new ObjectReader(fr, sf, matInfo);
        var parsed = TypeTreeHelper.ReadType(matInfo.serializedType!.m_Type!, ttReader);
        Assert.Equal(matInfo.byteSize, (uint)(ttReader.Position - matInfo.byteStart));

        var parentDict = Assert.IsType<OrderedDictionary>(parsed["m_Parent"]);
        Assert.Equal(1, Convert.ToInt32(parentDict["m_FileID"], CultureInfo.InvariantCulture));
        Assert.Equal(555555L, Convert.ToInt64(parentDict["m_PathID"], CultureInfo.InvariantCulture));

        Assert.Equal(new[] { "_KEEP_KW", "_VARIANT_KW_NEW" }, Assert.IsAssignableFrom<IList>(parsed["m_ValidKeywords"]).Cast<string>().ToArray());
        Assert.Equal(new[] { "_DEAD_INVALID_KW" }, Assert.IsAssignableFrom<IList>(parsed["m_InvalidKeywords"]).Cast<string>().ToArray());
        Assert.Equal(12u, Convert.ToUInt32(parsed["m_LightmapFlags"], CultureInfo.InvariantCulture));
        Assert.False(Convert.ToBoolean(parsed["m_EnableInstancingVariants"], CultureInfo.InvariantCulture));
        Assert.True(Convert.ToBoolean(parsed["m_DoubleSidedGI"], CultureInfo.InvariantCulture));
        Assert.Equal(3100, Convert.ToInt32(parsed["m_CustomRenderQueue"], CultureInfo.InvariantCulture));

        var tags = Assert.IsType<List<KeyValuePair<object, object>>>(parsed["stringTagMap"]);
        Assert.Single(tags);
        Assert.Equal("RenderType", tags[0].Key);
        Assert.Equal("Transparent", tags[0].Value);

        Assert.Equal(new[] { "SHADOWCASTER" }, Assert.IsAssignableFrom<IList>(parsed["disabledShaderPasses"]).Cast<string>().ToArray());

        var stacks = Assert.IsAssignableFrom<IList>(parsed["m_BuildTextureStacks"]);
        var stack0 = Assert.IsType<OrderedDictionary>(Assert.Single(stacks));
        Assert.Equal("StackGroupA", stack0["groupName"]);
        Assert.Equal("StackItemB", stack0["itemName"]);

        Assert.Equal("_BaseColor,_Metallic", parsed["m_LockedProperties"]);
        Assert.Equal("future_variant_tail_intact", parsed["m_FutureVariantProbe"]);

        // Sibling TextAsset survived byte-identically
        var textInfo = sf.ObjectInfoDic[200L];
        var textObj = new TextAsset(new ObjectReader(fr, sf, textInfo));
        Assert.Equal("sibling_note", textObj.m_Name);
        Assert.Equal("untouched payload"u8.ToArray(), textObj.m_Script);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void PatchSerializedFileBytes_HandlesUnity2020LegacyShaderKeywordsStringAndRejectsInts(bool includeTypeTree)
    {
        byte[] originalFile = BuildSyntheticLegacyUnity2020MaterialFile(
            unityVersion: "2020.3.48f1",
            includeTypeTree: includeTypeTree,
            materialPathId: 50L);

        // Editing Ints on Unity 2020 must fail explicitly (m_Ints was added in Unity 2021.1)
        Assert.Throws<NotSupportedException>(() =>
            MaterialEditor.PatchSerializedFileBytes(originalFile, 50L, new MaterialEditSpec
            {
                Ints = new Dictionary<string, int> { ["_NotIn2020"] = 1 }
            }));

        // Standard edits + space-separated m_ShaderKeywords edit must succeed
        var spec = new MaterialEditSpec
        {
            Colors = new Dictionary<string, Color> { ["_Color"] = new Color(0.1f, 0.2f, 0.3f, 0.4f) },
            Floats = new Dictionary<string, float> { ["_Glossiness"] = 0.75f },
            Textures = new[] { new MaterialTexturePatch("_MainTex", FileId: 0, PathId: 333L) },
            RemoveProperties = new[] { "_OldProp" },
            CustomRenderQueue = 2500,
            EnableInstancingVariants = true,
            DoubleSidedGI = true,
            RemoveValidKeywords = new[] { "_REMOVE_ME" },
            AddValidKeywords = new[] { "_ADDED_2020_KW" }
        };

        byte[] edited = MaterialEditor.PatchSerializedFileBytes(originalFile, 50L, spec);

        using var am = new AssetsManager();
        using var ms = new MemoryStream(edited, writable: false);
        using var fr = FileReader.OpenPlain("u2020.assets", ms);
        var sf = new SerializedFile(fr, am);
        var info = sf.ObjectInfoDic[50L];
        var mat = new Material(new ObjectReader(fr, sf, info));

        Assert.Equal("Legacy_2020_Mat", mat.m_Name);
        Assert.Equal(new[] { "_KEEP_2020", "_ADDED_2020_KW" }, mat.m_ValidKeywords);
        Assert.Equal(0.75f, mat.m_SavedProperties.m_Floats.Single(kv => kv.Key == "_Glossiness").Value);
        Assert.DoesNotContain(mat.m_SavedProperties.m_Floats, kv => kv.Key == "_OldProp");
        Assert.Equal(333L, mat.m_SavedProperties.m_TexEnvs.Single(kv => kv.Key == "_MainTex").Value.m_Texture.m_PathID);

        if (includeTypeTree)
        {
            var parsed = TypeTreeHelper.ReadType(info.serializedType!.m_Type!, new ObjectReader(fr, sf, info));
            Assert.Equal("_KEEP_2020 _ADDED_2020_KW", parsed["m_ShaderKeywords"]);
            Assert.Equal(2500, Convert.ToInt32(parsed["m_CustomRenderQueue"], CultureInfo.InvariantCulture));
            Assert.True(Convert.ToBoolean(parsed["m_EnableInstancingVariants"], CultureInfo.InvariantCulture));
            Assert.True(Convert.ToBoolean(parsed["m_DoubleSidedGI"], CultureInfo.InvariantCulture));
        }
        else
        {
            Assert.Equal(2500, mat.m_CustomRenderQueue);
            Assert.True(mat.m_EnableInstancingVariants);
            Assert.True(mat.m_DoubleSidedGI);
        }
    }

    [Fact]
    public void PatchSerializedFileBytes_HandlesUnity2021_2BinaryWithShaderKeywordsStringAndIntsMap()
    {
        byte[] originalFile = BuildSyntheticLegacyUnity2020MaterialFile(
            unityVersion: "2021.2.19f1",
            includeTypeTree: false,
            materialPathId: 60L,
            includeIntsMap: true);

        byte[] edited = MaterialEditor.PatchSerializedFileBytes(originalFile, 60L, new MaterialEditSpec
        {
            Ints = new Dictionary<string, int> { ["_Stencil"] = 9 },
            RemoveValidKeywords = new[] { "_REMOVE_ME" },
            AddValidKeywords = new[] { "_UNITY_2021_2" }
        });

        using var am = new AssetsManager();
        using var ms = new MemoryStream(edited, writable: false);
        using var fr = FileReader.OpenPlain("u2021_2.assets", ms);
        var sf = new SerializedFile(fr, am);
        var mat = new Material(new ObjectReader(fr, sf, sf.ObjectInfoDic[60L]));

        Assert.Equal(new[] { "_KEEP_2020", "_UNITY_2021_2" }, mat.m_ValidKeywords);
        Assert.Equal(9, mat.m_SavedProperties.m_Ints.Single(kv => kv.Key == "_Stencil").Value);
    }

    [Fact]
    public void PatchSerializedFileBytes_HandlesUnity2019BinaryWithoutBuildTextureStacksAndIndividualBoolFlagsAndPartialTextureUpdates()
    {
        // 1) Unity 2019.4 binary Material (no m_Ints, no m_BuildTextureStacks, space-separated m_ShaderKeywords)
        byte[] u2019File = BuildSyntheticLegacyUnity2020MaterialFile(
            unityVersion: "2019.4.40f1",
            includeTypeTree: false,
            materialPathId: 70L,
            includeIntsMap: false,
            includeBuildTextureStacks: false);

        byte[] edited2019 = MaterialEditor.PatchSerializedFileBytes(u2019File, 70L, new MaterialEditSpec
        {
            Textures = new[]
            {
                // Update only FileId, preserving existing PathId=100, Scale=(1,1), Offset=(0,0)
                new MaterialTexturePatch("_MainTex", FileId: 3)
            },
            RemoveProperties = new[] { "_OldProp" },
            Floats = new Dictionary<string, float>
            {
                // Remove + re-add same property with new value
                ["_OldProp"] = 42.5f
            },
            EnableInstancingVariants = true,
            AddValidKeywords = new[] { "_UNITY_2019" }
        });

        using (var am = new AssetsManager())
        using (var ms = new MemoryStream(edited2019, writable: false))
        using (var fr = FileReader.OpenPlain("u2019.assets", ms))
        {
            var sf = new SerializedFile(fr, am);
            var mat = new Material(new ObjectReader(fr, sf, sf.ObjectInfoDic[70L]));
            var tex = mat.m_SavedProperties.m_TexEnvs.Single(kv => kv.Key == "_MainTex").Value;
            Assert.Equal(3, tex.m_Texture.m_FileID);
            Assert.Equal(100L, tex.m_Texture.m_PathID);
            Assert.Equal(new Vector2(1f, 1f), tex.m_Scale);
            Assert.Equal(Vector2.Zero, tex.m_Offset);
            Assert.Equal(42.5f, mat.m_SavedProperties.m_Floats.Single(kv => kv.Key == "_OldProp").Value);
            Assert.True(mat.m_EnableInstancingVariants);
            Assert.False(mat.m_DoubleSidedGI);
            Assert.Equal(new[] { "_KEEP_2020", "_REMOVE_ME", "_UNITY_2019" }, mat.m_ValidKeywords);
        }

        // 2) TypeTree bool-pair alignment: edit EnableInstancingVariants alone, then DoubleSidedGI alone on real Unity 6000.3 bundle
        var temp = Directory.CreateTempSubdirectory("as-mat-boolpair-");
        try
        {
            string step1 = Path.Combine(temp.FullName, "step1_instancing.bundle");
            string step2 = Path.Combine(temp.FullName, "step2_gi.bundle");

            MaterialEditor.WriteBundleEditedCopy(
                Fixture60003Bundle, FixtureEntry, Fixture60003MatPathId,
                new MaterialEditSpec { EnableInstancingVariants = true },
                step1, UnityFsCompressionMode.Lz4);

            using (var am1 = new AssetsManager())
            {
                am1.LoadFiles(step1);
                var sf1 = Assert.Single(am1.assetsFileList);
                var parsed1 = sf1.Objects.OfType<Material>().Single(m => m.m_PathID == Fixture60003MatPathId).ToType()!;
                Assert.True(Convert.ToBoolean(parsed1["m_EnableInstancingVariants"], CultureInfo.InvariantCulture));
                Assert.False(Convert.ToBoolean(parsed1["m_DoubleSidedGI"], CultureInfo.InvariantCulture));
            }

            MaterialEditor.WriteBundleEditedCopy(
                step1, FixtureEntry, Fixture60003MatPathId,
                new MaterialEditSpec { DoubleSidedGI = true },
                step2, UnityFsCompressionMode.Lz4);

            using (var am2 = new AssetsManager())
            {
                am2.LoadFiles(step2);
                var sf2 = Assert.Single(am2.assetsFileList);
                var parsed2 = sf2.Objects.OfType<Material>().Single(m => m.m_PathID == Fixture60003MatPathId).ToType()!;
                Assert.True(Convert.ToBoolean(parsed2["m_EnableInstancingVariants"], CultureInfo.InvariantCulture));
                Assert.True(Convert.ToBoolean(parsed2["m_DoubleSidedGI"], CultureInfo.InvariantCulture));
            }
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }

    [Fact]
    public void MaterialEditor_RejectsInvalidSpecsNonMaterialPathIdMissingEntriesAndOverwrites()
    {
        var temp = Directory.CreateTempSubdirectory("as-mat-errors-");
        try
        {
            var validSpec = new MaterialEditSpec { CustomRenderQueue = 2000 };
            string outBundle = Path.Combine(temp.FullName, "out.bundle");
            string outStandalone = Path.Combine(temp.FullName, "out.assets");

            // Null / empty specs
            Assert.Throws<ArgumentNullException>(() =>
                MaterialEditor.WriteStandaloneEditedCopy(Fixture60005PlayerAssets, 3L, null!, outStandalone));
            Assert.Throws<ArgumentException>(() =>
                MaterialEditor.WriteStandaloneEditedCopy(Fixture60005PlayerAssets, 3L, new MaterialEditSpec(), outStandalone));
            Assert.Throws<ArgumentException>(() =>
                MaterialEditor.WriteBundleEditedCopy(Fixture60003Bundle, FixtureEntry, Fixture60003MatPathId, new MaterialEditSpec
                {
                    Colors = new Dictionary<string, Color>(),
                    Floats = new Dictionary<string, float>(),
                    Textures = Array.Empty<MaterialTexturePatch>()
                }, outBundle));

            // Invalid property names / keywords with whitespace
            Assert.Throws<ArgumentException>(() =>
                MaterialEditor.WriteStandaloneEditedCopy(Fixture60005PlayerAssets, 3L, new MaterialEditSpec
                {
                    Floats = new Dictionary<string, float> { ["   "] = 1f }
                }, outStandalone));
            Assert.Throws<ArgumentException>(() =>
                MaterialEditor.WriteStandaloneEditedCopy(Fixture60005PlayerAssets, 3L, new MaterialEditSpec
                {
                    AddValidKeywords = new[] { "BAD KEYWORD" }
                }, outStandalone));
            Assert.Throws<ArgumentException>(() =>
                MaterialEditor.WriteStandaloneEditedCopy(Fixture60005PlayerAssets, 3L, new MaterialEditSpec
                {
                    Textures = new[] { new MaterialTexturePatch("") }
                }, outStandalone));

            // Non-Material PathID in bundle and standalone
            Assert.Throws<InvalidDataException>(() =>
                MaterialEditor.WriteBundleEditedCopy(Fixture60003Bundle, FixtureEntry, Fixture60003TextPathId, validSpec, outBundle));
            Assert.Throws<InvalidDataException>(() =>
                MaterialEditor.WriteStandaloneEditedCopy(Fixture60005PlayerAssets, 5L, validSpec, outStandalone)); // Texture2D

            // Missing PathID
            Assert.Throws<InvalidDataException>(() =>
                MaterialEditor.WriteBundleEditedCopy(Fixture60003Bundle, FixtureEntry, 999999999L, validSpec, outBundle));
            Assert.Throws<InvalidDataException>(() =>
                MaterialEditor.WriteStandaloneEditedCopy(Fixture60005PlayerAssets, 999999999L, validSpec, outStandalone));

            // Missing bundle entry
            Assert.Throws<InvalidDataException>(() =>
                MaterialEditor.WriteBundleEditedCopy(Fixture60003Bundle, "CAB-does-not-exist", Fixture60003MatPathId, validSpec, outBundle));

            // No partial output files left behind
            Assert.False(File.Exists(outBundle));
            Assert.False(File.Exists(outStandalone));

            // Existing output file must not be overwritten
            File.WriteAllBytes(outStandalone, "existing"u8.ToArray());
            Assert.Throws<IOException>(() =>
                MaterialEditor.WriteStandaloneEditedCopy(Fixture60005PlayerAssets, 3L, validSpec, outStandalone));
            Assert.Equal("existing"u8.ToArray(), File.ReadAllBytes(outStandalone));

            Assert.Throws<IOException>(() =>
                MaterialEditor.WriteStandaloneEditedCopy(Fixture60005PlayerAssets, 3L, validSpec, Fixture60005PlayerAssets));
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }

    private static Dictionary<long, byte[]> ReadAllRawObjects(string filePath)
    {
        using var am = new AssetsManager();
        am.LoadFiles(filePath);
        var sf = Assert.Single(am.assetsFileList);
        var map = new Dictionary<long, byte[]>(sf.m_Objects.Count);
        foreach (var info in sf.m_Objects)
        {
            using var ms = new MemoryStream();
            sf.WriteRawObject(info, ms);
            map[info.m_PathID] = ms.ToArray();
        }
        return map;
    }

    // --- Synthetic format-22 SerializedFile builders for Material Variant & legacy Unity 2020/2021.2 coverage ---

    private static byte[] BuildSyntheticMaterialVariantFileWithTypeTree(
        string unityVersion,
        long materialPathId,
        long siblingTextPathId)
    {
        var nodes = BuildMaterialTypeTreeNodes(
            includeParent: true,
            useValidKeywordsVector: true,
            includeInts: true,
            includeLockedProperties: true,
            includeFutureTrailingProbe: true);

        byte[] matPayload = BuildMaterialVariantPayload();
        byte[] textPayload = BuildTextAssetPayload("sibling_note", "untouched payload");

        return BuildFormat22SerializedFile(
            unityVersion,
            enableTypeTree: true,
            types: new[]
            {
                ((int)ClassIDType.Material, (List<TypeTreeNode>?)nodes),
                ((int)ClassIDType.TextAsset, (List<TypeTreeNode>?)BuildTextAssetTypeTreeNodes())
            },
            objects: new[]
            {
                (materialPathId, 0, matPayload),
                (siblingTextPathId, 1, textPayload)
            });
    }

    private static byte[] BuildSyntheticLegacyUnity2020MaterialFile(
        string unityVersion,
        bool includeTypeTree,
        long materialPathId,
        bool includeIntsMap = false,
        bool includeBuildTextureStacks = true)
    {
        byte[] payload = BuildLegacyMaterialPayload(includeIntsMap, includeBuildTextureStacks);
        List<TypeTreeNode>? nodes = includeTypeTree
            ? BuildMaterialTypeTreeNodes(
                includeParent: false,
                useValidKeywordsVector: false,
                includeInts: includeIntsMap,
                includeLockedProperties: false,
                includeFutureTrailingProbe: false)
            : null;

        return BuildFormat22SerializedFile(
            unityVersion,
            enableTypeTree: includeTypeTree,
            types: new[] { ((int)ClassIDType.Material, nodes) },
            objects: new[] { (materialPathId, 0, payload) });
    }

    private static byte[] BuildMaterialVariantPayload()
    {
        using var ms = new MemoryStream();
        WriteAlignedString(ms, "Mat_Variant_Hero");
        // m_Shader
        WriteInt32(ms, 0);
        WriteInt64(ms, 11111L);
        // m_Parent (Material Variant!)
        WriteInt32(ms, 1);
        WriteInt64(ms, 555555L);
        // m_ValidKeywords
        WriteInt32(ms, 2);
        WriteAlignedString(ms, "_KEEP_KW");
        WriteAlignedString(ms, "_OLD_KW");
        // m_InvalidKeywords
        WriteInt32(ms, 1);
        WriteAlignedString(ms, "_DEAD_INVALID_KW");
        // m_LightmapFlags
        WriteUInt32(ms, 12u);
        // m_EnableInstancingVariants + m_DoubleSidedGI + align4
        ms.WriteByte(1);
        ms.WriteByte(0);
        Align4(ms);
        // m_CustomRenderQueue
        WriteInt32(ms, 2000);
        // stringTagMap
        WriteInt32(ms, 1);
        WriteAlignedString(ms, "RenderType");
        WriteAlignedString(ms, "Transparent");
        // disabledShaderPasses
        WriteInt32(ms, 1);
        WriteAlignedString(ms, "SHADOWCASTER");
        // m_SavedProperties.m_TexEnvs
        WriteInt32(ms, 2);
        WriteAlignedString(ms, "_BaseMap");
        WriteInt32(ms, 1);
        WriteInt64(ms, 22222L);
        WriteFloat(ms, 2f); WriteFloat(ms, 3f);
        WriteFloat(ms, 0f); WriteFloat(ms, 0f);
        WriteAlignedString(ms, "_ObsoleteTex");
        WriteInt32(ms, 0);
        WriteInt64(ms, 33333L);
        WriteFloat(ms, 1f); WriteFloat(ms, 1f);
        WriteFloat(ms, 0f); WriteFloat(ms, 0f);
        // m_SavedProperties.m_Ints
        WriteInt32(ms, 1);
        WriteAlignedString(ms, "_ObsoleteInt");
        WriteInt32(ms, 5);
        // m_SavedProperties.m_Floats
        WriteInt32(ms, 2);
        WriteAlignedString(ms, "_ObsoleteFloat");
        WriteFloat(ms, 1.5f);
        WriteAlignedString(ms, "_Smoothness");
        WriteFloat(ms, 0.25f);
        // m_SavedProperties.m_Colors
        WriteInt32(ms, 2);
        WriteAlignedString(ms, "_BaseColor");
        WriteFloat(ms, 1f); WriteFloat(ms, 1f); WriteFloat(ms, 1f); WriteFloat(ms, 1f);
        WriteAlignedString(ms, "_ObsoleteColor");
        WriteFloat(ms, 0f); WriteFloat(ms, 0f); WriteFloat(ms, 0f); WriteFloat(ms, 1f);
        // m_BuildTextureStacks
        WriteInt32(ms, 1);
        WriteAlignedString(ms, "StackGroupA");
        WriteAlignedString(ms, "StackItemB");
        // m_LockedProperties
        WriteAlignedString(ms, "_BaseColor,_Metallic");
        // m_FutureVariantProbe
        WriteAlignedString(ms, "future_variant_tail_intact");
        return ms.ToArray();
    }

    private static byte[] BuildLegacyMaterialPayload(bool includeIntsMap, bool includeBuildTextureStacks = true)
    {
        using var ms = new MemoryStream();
        WriteAlignedString(ms, "Legacy_2020_Mat");
        // m_Shader
        WriteInt32(ms, 0);
        WriteInt64(ms, 444L);
        // m_ShaderKeywords (space-separated string)
        WriteAlignedString(ms, "_KEEP_2020 _REMOVE_ME");
        // m_LightmapFlags
        WriteUInt32(ms, 4u);
        // m_EnableInstancingVariants + m_DoubleSidedGI + align4
        ms.WriteByte(0);
        ms.WriteByte(0);
        Align4(ms);
        // m_CustomRenderQueue
        WriteInt32(ms, -1);
        // stringTagMap
        WriteInt32(ms, 0);
        // disabledShaderPasses
        WriteInt32(ms, 0);
        // m_TexEnvs
        WriteInt32(ms, 1);
        WriteAlignedString(ms, "_MainTex");
        WriteInt32(ms, 0);
        WriteInt64(ms, 100L);
        WriteFloat(ms, 1f); WriteFloat(ms, 1f);
        WriteFloat(ms, 0f); WriteFloat(ms, 0f);
        // Optional m_Ints (2021.1+)
        if (includeIntsMap)
        {
            WriteInt32(ms, 0);
        }
        // m_Floats
        WriteInt32(ms, 2);
        WriteAlignedString(ms, "_Glossiness");
        WriteFloat(ms, 0.5f);
        WriteAlignedString(ms, "_OldProp");
        WriteFloat(ms, 9f);
        // m_Colors
        WriteInt32(ms, 1);
        WriteAlignedString(ms, "_Color");
        WriteFloat(ms, 1f); WriteFloat(ms, 1f); WriteFloat(ms, 1f); WriteFloat(ms, 1f);
        // m_BuildTextureStacks (2020.1+)
        if (includeBuildTextureStacks)
        {
            WriteInt32(ms, 0);
        }
        return ms.ToArray();
    }

    private static byte[] BuildTextAssetPayload(string name, string text)
    {
        using var ms = new MemoryStream();
        WriteAlignedString(ms, name);
        WriteAlignedString(ms, text);
        return ms.ToArray();
    }

    private static List<TypeTreeNode> BuildTextAssetTypeTreeNodes()
    {
        var nodes = new List<TypeTreeNode>
        {
            Node("TextAsset", "Base", 0, false)
        };
        AddStringNodes(nodes, "m_Name", 1);
        AddStringNodes(nodes, "m_Script", 1);
        return nodes;
    }

    private static List<TypeTreeNode> BuildMaterialTypeTreeNodes(
        bool includeParent,
        bool useValidKeywordsVector,
        bool includeInts,
        bool includeLockedProperties,
        bool includeFutureTrailingProbe)
    {
        var nodes = new List<TypeTreeNode>
        {
            Node("Material", "Base", 0, false)
        };
        AddStringNodes(nodes, "m_Name", 1);
        AddPPtrNodes(nodes, "PPtr<Shader>", "m_Shader", 1);
        if (includeParent)
        {
            AddPPtrNodes(nodes, "PPtr<Material>", "m_Parent", 1);
        }

        if (useValidKeywordsVector)
        {
            AddStringVectorNodes(nodes, "m_ValidKeywords", 1);
            AddStringVectorNodes(nodes, "m_InvalidKeywords", 1);
        }
        else
        {
            AddStringNodes(nodes, "m_ShaderKeywords", 1);
        }

        nodes.Add(Node("unsigned int", "m_LightmapFlags", 1, false, 4));
        nodes.Add(Node("bool", "m_EnableInstancingVariants", 1, false, 1));
        nodes.Add(Node("bool", "m_DoubleSidedGI", 1, true, 1));
        nodes.Add(Node("int", "m_CustomRenderQueue", 1, false, 4));

        // map stringTagMap
        nodes.Add(Node("map", "stringTagMap", 1, false));
        nodes.Add(Node("Array", "Array", 2, false));
        nodes.Add(Node("int", "size", 3, false, 4));
        nodes.Add(Node("pair", "data", 3, false));
        AddStringNodes(nodes, "first", 4);
        AddStringNodes(nodes, "second", 4);

        AddStringVectorNodes(nodes, "disabledShaderPasses", 1);

        // UnityPropertySheet m_SavedProperties
        nodes.Add(Node("UnityPropertySheet", "m_SavedProperties", 1, false));

        // m_TexEnvs
        nodes.Add(Node("map", "m_TexEnvs", 2, false));
        nodes.Add(Node("Array", "Array", 3, false));
        nodes.Add(Node("int", "size", 4, false, 4));
        nodes.Add(Node("pair", "data", 4, false));
        AddStringNodes(nodes, "first", 5);
        nodes.Add(Node("UnityTexEnv", "second", 5, false));
        AddPPtrNodes(nodes, "PPtr<Texture>", "m_Texture", 6);
        nodes.Add(Node("Vector2f", "m_Scale", 6, false));
        nodes.Add(Node("float", "x", 7, false, 4));
        nodes.Add(Node("float", "y", 7, false, 4));
        nodes.Add(Node("Vector2f", "m_Offset", 6, false));
        nodes.Add(Node("float", "x", 7, false, 4));
        nodes.Add(Node("float", "y", 7, false, 4));

        if (includeInts)
        {
            nodes.Add(Node("map", "m_Ints", 2, false));
            nodes.Add(Node("Array", "Array", 3, false));
            nodes.Add(Node("int", "size", 4, false, 4));
            nodes.Add(Node("pair", "data", 4, false));
            AddStringNodes(nodes, "first", 5);
            nodes.Add(Node("int", "second", 5, false, 4));
        }

        // m_Floats
        nodes.Add(Node("map", "m_Floats", 2, false));
        nodes.Add(Node("Array", "Array", 3, false));
        nodes.Add(Node("int", "size", 4, false, 4));
        nodes.Add(Node("pair", "data", 4, false));
        AddStringNodes(nodes, "first", 5);
        nodes.Add(Node("float", "second", 5, false, 4));

        // m_Colors
        nodes.Add(Node("map", "m_Colors", 2, false));
        nodes.Add(Node("Array", "Array", 3, false));
        nodes.Add(Node("int", "size", 4, false, 4));
        nodes.Add(Node("pair", "data", 4, false));
        AddStringNodes(nodes, "first", 5);
        nodes.Add(Node("ColorRGBA", "second", 5, false));
        nodes.Add(Node("float", "r", 6, false, 4));
        nodes.Add(Node("float", "g", 6, false, 4));
        nodes.Add(Node("float", "b", 6, false, 4));
        nodes.Add(Node("float", "a", 6, false, 4));

        // vector m_BuildTextureStacks
        nodes.Add(Node("vector", "m_BuildTextureStacks", 1, false));
        nodes.Add(Node("Array", "Array", 2, false));
        nodes.Add(Node("int", "size", 3, false, 4));
        nodes.Add(Node("BuildTextureStackReference", "data", 3, false));
        AddStringNodes(nodes, "groupName", 4);
        AddStringNodes(nodes, "itemName", 4);

        if (includeLockedProperties)
        {
            AddStringNodes(nodes, "m_LockedProperties", 1);
        }

        if (includeFutureTrailingProbe)
        {
            AddStringNodes(nodes, "m_FutureVariantProbe", 1);
        }

        return nodes;
    }

    private static TypeTreeNode Node(string type, string name, int level, bool align, int byteSize = -1) =>
        new(type, name, level, align) { m_ByteSize = byteSize };

    private static void AddStringNodes(List<TypeTreeNode> nodes, string name, int level)
    {
        nodes.Add(Node("string", name, level, false));
        nodes.Add(Node("Array", "Array", level + 1, true));
        nodes.Add(Node("int", "size", level + 2, false, 4));
        nodes.Add(Node("char", "data", level + 2, false, 1));
    }

    private static void AddStringVectorNodes(List<TypeTreeNode> nodes, string name, int level)
    {
        nodes.Add(Node("vector", name, level, false));
        nodes.Add(Node("Array", "Array", level + 1, false));
        nodes.Add(Node("int", "size", level + 2, false, 4));
        AddStringNodes(nodes, "data", level + 2);
    }

    private static void AddPPtrNodes(List<TypeTreeNode> nodes, string pptrType, string name, int level)
    {
        nodes.Add(Node(pptrType, name, level, false, 12));
        nodes.Add(Node("int", "m_FileID", level + 1, false, 4));
        nodes.Add(Node("SInt64", "m_PathID", level + 1, false, 8));
    }

    private static byte[] BuildFormat22SerializedFile(
        string unityVersion,
        bool enableTypeTree,
        (int ClassId, List<TypeTreeNode>? Nodes)[] types,
        (long PathId, int TypeIndex, byte[] Payload)[] objects)
    {
        const int headerSize = 48;
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);

        bw.Write(new byte[headerSize]);
        bw.Write(Encoding.ASCII.GetBytes(unityVersion + "\0"));
        bw.Write((int)BuildTarget.StandaloneWindows64);
        bw.Write(enableTypeTree);

        bw.Write(types.Length);
        foreach (var (classId, nodes) in types)
        {
            bw.Write(classId);
            bw.Write(false); // m_IsStrippedType
            bw.Write((short)-1); // m_ScriptTypeIndex
            bw.Write(new byte[16]); // m_OldTypeHash
            if (enableTypeTree)
            {
                WriteTypeTreeBlob(bw, nodes ?? throw new InvalidOperationException("TypeTree nodes required."));
                bw.Write(0); // m_TypeDependencies count
            }
        }

        bw.Write(objects.Length);
        long start = 0;
        foreach (var (pathId, typeIndex, payload) in objects)
        {
            while (ms.Position % 4 != 0) bw.Write((byte)0);
            bw.Write(pathId);
            bw.Write(start);
            bw.Write((uint)payload.Length);
            bw.Write(typeIndex);
            start += (payload.Length + 7) & ~7;
        }

        bw.Write(0); // m_ScriptTypes
        bw.Write(0); // m_Externals
        bw.Write(0); // m_RefTypes
        bw.Write((byte)0); // userInformation

        uint metadataSize = (uint)(ms.Position - headerSize);
        while (ms.Position % 16 != 0) bw.Write((byte)0);
        long dataOffset = ms.Position;

        foreach (var (_, _, payload) in objects)
        {
            bw.Write(payload);
            while ((ms.Position - dataOffset) % 8 != 0) bw.Write((byte)0);
        }

        bw.Flush();
        byte[] bytes = ms.ToArray();
        BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(8), 22u);
        BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(20), metadataSize);
        BinaryPrimitives.WriteInt64BigEndian(bytes.AsSpan(24), bytes.Length);
        BinaryPrimitives.WriteInt64BigEndian(bytes.AsSpan(32), dataOffset);
        return bytes;
    }

    private static void WriteTypeTreeBlob(BinaryWriter bw, List<TypeTreeNode> nodes)
    {
        var stringOffsets = new Dictionary<string, uint>(StringComparer.Ordinal);
        using var strMs = new MemoryStream();
        uint Intern(string s)
        {
            if (stringOffsets.TryGetValue(s, out uint off)) return off;
            uint pos = checked((uint)strMs.Position);
            byte[] utf8 = Encoding.UTF8.GetBytes(s);
            strMs.Write(utf8);
            strMs.WriteByte(0);
            stringOffsets[s] = pos;
            return pos;
        }

        var encodedNodes = new List<(TypeTreeNode Node, uint TypeOff, uint NameOff)>(nodes.Count);
        foreach (var n in nodes)
        {
            encodedNodes.Add((n, Intern(n.m_Type), Intern(n.m_Name)));
        }

        byte[] strBuf = strMs.ToArray();
        bw.Write(encodedNodes.Count);
        bw.Write(strBuf.Length);
        for (int i = 0; i < encodedNodes.Count; i++)
        {
            var (n, typeOff, nameOff) = encodedNodes[i];
            bw.Write((ushort)1); // m_Version
            bw.Write((byte)n.m_Level);
            bw.Write((byte)(n.m_Type == "Array" ? 1 : 0)); // m_TypeFlags
            bw.Write(typeOff);
            bw.Write(nameOff);
            bw.Write(n.m_ByteSize);
            bw.Write(i); // m_Index
            bw.Write(n.m_MetaFlag);
            bw.Write(0UL); // m_RefTypeHash (format >= 19)
        }
        bw.Write(strBuf);
    }

    private static void WriteInt32(Stream s, int value)
    {
        Span<byte> buf = stackalloc byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(buf, value);
        s.Write(buf);
    }

    private static void WriteUInt32(Stream s, uint value)
    {
        Span<byte> buf = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(buf, value);
        s.Write(buf);
    }

    private static void WriteInt64(Stream s, long value)
    {
        Span<byte> buf = stackalloc byte[8];
        BinaryPrimitives.WriteInt64LittleEndian(buf, value);
        s.Write(buf);
    }

    private static void WriteFloat(Stream s, float value)
    {
        Span<byte> buf = stackalloc byte[4];
        BinaryPrimitives.WriteSingleLittleEndian(buf, value);
        s.Write(buf);
    }

    private static void WriteAlignedString(MemoryStream s, string value)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(value);
        WriteInt32(s, bytes.Length);
        if (bytes.Length > 0) s.Write(bytes);
        Align4(s);
    }

    private static void Align4(MemoryStream s)
    {
        while ((s.Position & 3) != 0) s.WriteByte(0);
    }
}

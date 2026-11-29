#nullable enable
using System;
using System.Collections;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Globalization;
using System.IO;
using System.Linq;
using AssetStudio.Avalonia.ViewModels;
using AssetStudio.Editing;
using Xunit;
using UnityColor = AssetStudio.Color;

namespace AssetStudio.Tests;

public sealed class VisualModdingEditorsTests
{
    private const string FixtureEntry = "CAB-5976fa93cd5840156543c9067460ab4e";
    private const long Fixture60005StandardMatPathId = 6430244120600495548L;
    private const long Fixture60005TexRgbaPathId = -8534923478801789395L;
    private const long Fixture60003MbScriptPathId = -4778779971266212079L;
    private const long Fixture60003MbDataPathId = 3872089921780399709L;

    private static string Fixture60003Bundle => UnityFixtureCorpus.File("6000.3/fixture/StandaloneWindows64/lz4/fixture");
    private static string Fixture60005Bundle => UnityFixtureCorpus.File("6000.5/fixture/StandaloneWindows64/lz4/fixture");

    [Fact]
    public void MaterialEditorViewModel_ColorRgbaHexAndHdrSyncBidirectionally_AndValidates()
    {
        var vm = CreateSyntheticMaterialVm();
        var colorRow = vm.Colors.Single(c => c.PropertyName == "_Color");

        Assert.Equal("#FFFFFFFF", colorRow.HexText);
        Assert.Equal(255, colorRow.PreviewColor.R);
        Assert.False(colorRow.IsModified);
        Assert.False(vm.CanSave);
        Assert.Null(vm.BuildEditSpec());

        // Edit RGBA -> updates Hex & PreviewColor
        colorRow.R = 0.5f;
        colorRow.G = 0.25f;
        colorRow.B = 1.0f;
        colorRow.A = 0.5f;
        Assert.True(colorRow.IsModified);
        Assert.Equal("#8040FF80", colorRow.HexText);
        Assert.Equal(128, colorRow.PreviewColor.R);
        Assert.Equal(64, colorRow.PreviewColor.G);
        Assert.Equal(255, colorRow.PreviewColor.B);
        Assert.Equal(128, colorRow.PreviewColor.A);
        Assert.Equal("#808040FF", colorRow.PreviewArgbHex);
        Assert.Equal(1, vm.PendingChangeCount);
        Assert.True(vm.CanSave);

        // Edit via #RRGGBBAA hex -> updates RGBA & PreviewColor
        colorRow.HexText = "#336699CC";
        Assert.False(colorRow.HasValidationError);
        Assert.InRange(colorRow.R, 0.199f, 0.201f);
        Assert.InRange(colorRow.G, 0.399f, 0.401f);
        Assert.InRange(colorRow.B, 0.599f, 0.601f);
        Assert.InRange(colorRow.A, 0.799f, 0.801f);
        Assert.Equal(0x33, colorRow.PreviewColor.R);
        Assert.Equal(0xCC, colorRow.PreviewColor.A);

        // Invalid hex blocks saving
        colorRow.HexText = "#ZZZZZZ";
        Assert.True(colorRow.HasValidationError);
        Assert.True(vm.HasValidationErrors);
        Assert.False(vm.CanSave);
        Assert.Null(vm.BuildEditSpec());

        // Valid #RRGGBB clears validation error and sets alpha = 1
        colorRow.HexText = "#102030";
        Assert.False(colorRow.HasValidationError);
        Assert.False(vm.HasValidationErrors);
        Assert.Equal(1.0f, colorRow.A);
        Assert.True(vm.CanSave);

        // HDR values (> 1.0) are preserved even if slider reads clamped 1.0
        colorRow.RText = "2.5";
        Assert.False(colorRow.HasValidationError);
        Assert.Equal(2.5f, colorRow.R);
        Assert.Equal(1.0, colorRow.RSlider);
        colorRow.RSlider = 1.0; // slider re-sending clamped 1.0 must NOT clobber HDR 2.5
        Assert.Equal(2.5f, colorRow.R);

        // Reset restores original values
        colorRow.ResetCommand.Execute();
        Assert.False(colorRow.IsModified);
        Assert.Equal(1f, colorRow.R);
        Assert.Equal("#FFFFFFFF", colorRow.HexText);
        Assert.Equal(0, vm.PendingChangeCount);
    }

    [Fact]
    public void MaterialEditorViewModel_TexturePickerValidation_AddRemoveResetAndFilteringWork()
    {
        var vm = CreateSyntheticMaterialVm();

        // Texture picker selection updates FileID + PathID
        var mainTex = vm.Textures.Single(t => t.PropertyName == "_MainTex");
        var replacementChoice = vm.AvailableTextures.Single(c => c.DisplayName == "albedo_alt");
        mainTex.SelectedTextureChoice = replacementChoice;

        Assert.Equal("0", mainTex.FileIdText);
        Assert.Equal("2002", mainTex.PathIdText);
        Assert.Equal("albedo_alt", mainTex.ResolvedTextureName);
        Assert.True(mainTex.IsModified);

        // Scale/offset edit + validation
        mainTex.ScaleXText = "not_a_number";
        Assert.True(mainTex.HasValidationError);
        Assert.True(vm.HasValidationErrors);
        Assert.False(vm.CanSave);

        mainTex.ScaleXText = "2.5";
        mainTex.OffsetYText = "-0.25";
        Assert.False(mainTex.HasValidationError);
        Assert.True(vm.CanSave);

        // Clear texture resets PPtr to 0, 0
        mainTex.ClearTextureCommand.Execute();
        Assert.Equal("0", mainTex.FileIdText);
        Assert.Equal("0", mainTex.PathIdText);
        Assert.Null(mainTex.SelectedTextureChoice);

        // Re-select replacement texture for spec test
        mainTex.SelectedTextureChoice = replacementChoice;

        // Float/Int validation & ShowSlider heuristic
        var metallic = vm.Scalars.Single(s => s.PropertyName == "_Metallic");
        var stencil = vm.Scalars.Single(s => s.PropertyName == "_StencilRef");
        Assert.True(metallic.ShowSlider);
        Assert.False(stencil.ShowSlider);

        metallic.ValueText = "abc";
        Assert.True(metallic.HasValidationError);
        Assert.False(vm.CanSave);

        metallic.ValueText = "0.75";
        stencil.ValueText = "9";
        Assert.False(vm.HasValidationErrors);
        Assert.True(vm.CanSave);

        // Add new color, scalar, texture slot, keyword
        vm.NewColorName = "_RimTint";
        vm.AddColorCommand.Execute();
        Assert.Contains(vm.Colors, c => c.PropertyName == "_RimTint" && c.IsAdded);

        vm.NewScalarName = "_WaveSpeed";
        vm.NewScalarIsInt = false;
        vm.NewScalarValueText = "3.25";
        vm.AddScalarCommand.Execute();
        Assert.Contains(vm.Scalars, s => s.PropertyName == "_WaveSpeed" && s.IsAdded);

        vm.NewTextureSlotName = "_DetailMap";
        vm.AddTextureSlotCommand.Execute();
        Assert.Contains(vm.Textures, t => t.PropertyName == "_DetailMap" && t.IsAdded);

        vm.NewKeywordText = "_NORMALMAP";
        vm.AddKeywordCommand.Execute();
        Assert.Contains(vm.Keywords, k => k.Keyword == "_NORMALMAP" && k.IsAdded && k.IsEnabled);

        // Disable existing keyword and mark an existing float removed
        vm.Keywords.Single(k => k.Keyword == "_EMISSION").IsEnabled = false;
        vm.Scalars.Single(s => s.PropertyName == "_Parallax").ToggleRemoveCommand.Execute();

        // Filter by SearchText & ShowModifiedOnly
        vm.SearchText = "Metallic";
        Assert.Single(vm.FilteredScalars);
        Assert.Equal("_Metallic", vm.FilteredScalars[0].PropertyName);
        Assert.Empty(vm.FilteredColors);

        vm.SearchText = string.Empty;
        vm.ShowModifiedOnly = true;
        Assert.All(vm.FilteredColors, c => Assert.True(c.IsModified));
        Assert.All(vm.FilteredScalars, s => Assert.True(s.IsModified));
        Assert.All(vm.FilteredTextures, t => Assert.True(t.IsModified));
        Assert.All(vm.FilteredKeywords, k => Assert.True(k.IsModified));
        vm.ShowModifiedOnly = false;

        // BuildEditSpec contains ONLY changed/added/removed entries
        var spec = vm.BuildEditSpec();
        Assert.NotNull(spec);
        Assert.NotNull(spec!.Colors);
        Assert.Single(spec.Colors!); // only _RimTint, NOT untouched _Color
        Assert.True(spec.Colors!.ContainsKey("_RimTint"));
        Assert.Equal(0.75f, spec.Floats!["_Metallic"]);
        Assert.Equal(3.25f, spec.Floats!["_WaveSpeed"]);
        Assert.Equal(9, spec.Ints!["_StencilRef"]);
        Assert.Contains("_Parallax", spec.RemoveProperties!);
        Assert.Contains("_NORMALMAP", spec.AddValidKeywords!);
        Assert.Contains("_EMISSION", spec.RemoveValidKeywords!);
        Assert.Contains(spec.Textures!, t => t.PropertyName == "_MainTex" && t.PathId == 2002L);
        Assert.Contains(spec.Textures!, t => t.PropertyName == "_DetailMap");

        // ResetAll restores clean state
        vm.ResetAllCommand.Execute();
        Assert.Equal(0, vm.PendingChangeCount);
        Assert.False(vm.CanSave);
        Assert.Null(vm.BuildEditSpec());
    }

    [Fact]
    public void MaterialEditorViewModel_JsonExportImportRoundtrip_PreservesAllChanges()
    {
        using var temp = new TempDir();
        string jsonPath = Path.Combine(temp.Path, "visual_mat_patch.json");

        var vm1 = CreateSyntheticMaterialVm();
        vm1.Colors.Single(c => c.PropertyName == "_Color").HexText = "#CC6633FF";
        vm1.Scalars.Single(s => s.PropertyName == "_Metallic").ValueText = "0.875";
        vm1.Scalars.Single(s => s.PropertyName == "_StencilRef").ValueText = "12";
        vm1.Scalars.Single(s => s.PropertyName == "_Parallax").IsRemoved = true;
        var mainTex = vm1.Textures.Single(t => t.PropertyName == "_MainTex");
        mainTex.SelectedTextureChoice = vm1.AvailableTextures.Single(c => c.PathId == 2002L);
        mainTex.ScaleXText = "3";
        mainTex.ScaleYText = "4";
        mainTex.OffsetXText = "0.5";
        mainTex.OffsetYText = "-0.25";
        vm1.CustomRenderQueueText = "3000";
        vm1.EnableInstancingVariants = true;
        vm1.DoubleSidedGI = true;
        vm1.ShaderFileIdText = "0";
        vm1.ShaderPathIdText = "99999";
        vm1.NewKeywordText = "_ALPHATEST_ON";
        vm1.AddKeywordCommand.Execute();
        vm1.Keywords.Single(k => k.Keyword == "_EMISSION").IsEnabled = false;

        var originalSpec = vm1.BuildEditSpec();
        Assert.NotNull(originalSpec);
        vm1.ExportSpecToJsonFile(jsonPath);
        Assert.True(File.Exists(jsonPath));

        var vm2 = CreateSyntheticMaterialVm();
        vm2.ApplySpecFromJsonFile(jsonPath);
        var roundtrippedSpec = vm2.BuildEditSpec();
        Assert.NotNull(roundtrippedSpec);

        Assert.Equal(originalSpec!.Colors!["_Color"], roundtrippedSpec!.Colors!["_Color"]);
        Assert.Equal(originalSpec.Floats!["_Metallic"], roundtrippedSpec.Floats!["_Metallic"]);
        Assert.Equal(originalSpec.Ints!["_StencilRef"], roundtrippedSpec.Ints!["_StencilRef"]);
        Assert.Equal(originalSpec.RemoveProperties, roundtrippedSpec.RemoveProperties);
        Assert.Equal(originalSpec.CustomRenderQueue, roundtrippedSpec.CustomRenderQueue);
        Assert.Equal(originalSpec.EnableInstancingVariants, roundtrippedSpec.EnableInstancingVariants);
        Assert.Equal(originalSpec.DoubleSidedGI, roundtrippedSpec.DoubleSidedGI);
        Assert.Equal(originalSpec.ShaderPPtr, roundtrippedSpec.ShaderPPtr);
        Assert.Equal(originalSpec.AddValidKeywords, roundtrippedSpec.AddValidKeywords);
        Assert.Equal(originalSpec.RemoveValidKeywords, roundtrippedSpec.RemoveValidKeywords);

        var origTex = originalSpec.Textures!.Single(t => t.PropertyName == "_MainTex");
        var rtTex = roundtrippedSpec.Textures!.Single(t => t.PropertyName == "_MainTex");
        Assert.Equal(origTex, rtTex);
    }

    [Fact]
    public void MaterialEditorViewModel_EndToEndBundleEdit_WritesVerifiedCopyAndReloadsVisualEdits()
    {
        using var temp = new TempDir();
        byte[] sourceBefore = File.ReadAllBytes(Fixture60005Bundle);

        MaterialEditorViewModel vm;
        using (var am = new AssetsManager())
        {
            am.LoadFiles(Fixture60005Bundle);
            var sf = Assert.Single(am.assetsFileList);
            var mat = sf.Objects.OfType<Material>().Single(m => m.m_PathID == Fixture60005StandardMatPathId);
            var textures = sf.Objects
                .OfType<Texture2D>()
                .Select(t => new MaterialTextureChoice(t.m_Name, 0, t.m_PathID))
                .ToArray();
            vm = new MaterialEditorViewModel(mat, textures);
        }

        Assert.Equal(0, vm.PendingChangeCount);
        Assert.False(vm.CanSave);
        Assert.True(vm.Colors.Count > 0);
        Assert.True(vm.Scalars.Count > 0);
        Assert.True(vm.Textures.Count > 0);

        bool? closedConfirmed = null;
        vm.RequestClose += confirmed => closedConfirmed = confirmed;

        // Perform visual edits
        vm.Colors.Single(c => c.PropertyName == "_Color").HexText = "#33CC66FF";
        vm.Scalars.Single(s => s.PropertyName == "_Metallic").ValueText = "0.625";
        vm.NewScalarName = "_VisualIntProp";
        vm.NewScalarIsInt = true;
        vm.NewScalarValueText = "42";
        vm.AddScalarCommand.Execute();

        var mainTex = vm.Textures.Single(t => t.PropertyName == "_MainTex");
        mainTex.SelectedTextureChoice = vm.AvailableTextures.Single(c => c.PathId == Fixture60005TexRgbaPathId);
        mainTex.ScaleXText = "2";
        mainTex.ScaleYText = "3";
        mainTex.OffsetXText = "0.25";
        mainTex.OffsetYText = "0.5";

        vm.CustomRenderQueueText = "2450";
        vm.EnableInstancingVariants = true;
        vm.DoubleSidedGI = true;
        vm.NewKeywordText = "_EMISSION";
        vm.AddKeywordCommand.Execute();

        Assert.True(vm.CanSave);
        vm.SaveCommand.Execute();
        Assert.True(closedConfirmed);
        Assert.NotNull(vm.ConfirmedSpec);

        string outBundle = Path.Combine(temp.Path, "visual_edited_mat.bundle");
        var res = MaterialEditor.WriteBundleEditedCopy(
            Fixture60005Bundle,
            FixtureEntry,
            Fixture60005StandardMatPathId,
            vm.ConfirmedSpec!,
            outBundle,
            UnityFsCompressionMode.Lz4HC);

        Assert.Equal(sourceBefore, File.ReadAllBytes(Fixture60005Bundle));
        Assert.True(File.Exists(res.OutputFilePath));

        using var verifyAm = new AssetsManager();
        verifyAm.LoadFiles(outBundle);
        var verifySf = Assert.Single(verifyAm.assetsFileList);
        var editedMat = verifySf.Objects.OfType<Material>().Single(m => m.m_PathID == Fixture60005StandardMatPathId);

        var color = editedMat.m_SavedProperties.m_Colors.Single(kv => kv.Key == "_Color").Value;
        Assert.InRange(color.R, 0.199f, 0.201f);
        Assert.InRange(color.G, 0.799f, 0.801f);
        Assert.InRange(color.B, 0.399f, 0.401f);
        Assert.Equal(1.0f, color.A);

        Assert.Equal(0.625f, editedMat.m_SavedProperties.m_Floats.Single(kv => kv.Key == "_Metallic").Value);
        Assert.Equal(42, editedMat.m_SavedProperties.m_Ints.Single(kv => kv.Key == "_VisualIntProp").Value);

        var editedMainTex = editedMat.m_SavedProperties.m_TexEnvs.Single(kv => kv.Key == "_MainTex").Value;
        Assert.Equal(0, editedMainTex.m_Texture.m_FileID);
        Assert.Equal(Fixture60005TexRgbaPathId, editedMainTex.m_Texture.m_PathID);
        Assert.Equal(new Vector2(2f, 3f), editedMainTex.m_Scale);
        Assert.Equal(new Vector2(0.25f, 0.5f), editedMainTex.m_Offset);

        Assert.Equal(2450, editedMat.m_CustomRenderQueue);
        Assert.True(editedMat.m_EnableInstancingVariants);
        Assert.True(editedMat.m_DoubleSidedGI);
        Assert.Contains("_EMISSION", editedMat.m_ValidKeywords);
    }

    [Fact]
    public void MonoBehaviourEditorViewModel_ExtractsScalarsStructsArrays_AndSkipsUnsupportedNodes()
    {
        var (typeTree, parsed) = CreateSyntheticMonoBehaviourData();
        var extraction = MonoBehaviourEditorViewModel.ExtractEditableFields(typeTree, parsed);

        Assert.Equal(3, extraction.SkippedUnsupportedCount);
        Assert.False(extraction.WasTruncated);

        var paths = extraction.Fields.Select(f => f.FieldPath).ToArray();
        Assert.Equal(
            new[]
            {
                "m_Enabled",
                "m_Count",
                "m_Speed",
                "m_Title",
                "m_LargeId",
                "m_Stats.m_Hp",
                "m_Stats.m_Critical",
                "m_Numbers[0]",
                "m_Numbers[1]",
                "m_Items[0].m_ItemName",
                "m_Items[0].m_Damage",
                "m_Items[1].m_ItemName",
                "m_Items[1].m_Damage"
            },
            paths);

        var enabledField = extraction.Fields.Single(f => f.FieldPath == "m_Enabled");
        Assert.True(enabledField.IsBool);
        Assert.Equal("true", enabledField.OriginalValueText);
        Assert.Equal("1.5", extraction.Fields.Single(f => f.FieldPath == "m_Speed").OriginalValueText);
    }

    [Fact]
    public void MonoBehaviourEditorViewModel_ValidationFilteringReset_AndJsonRoundtripWork()
    {
        using var temp = new TempDir();
        var (typeTree, parsed) = CreateSyntheticMonoBehaviourData();
        var vm = new MonoBehaviourEditorViewModel("PlayerConfig", "Game.PlayerConfig", 1234L, typeTree, parsed);

        Assert.False(vm.CanSave);
        Assert.Equal(0, vm.PendingChangeCount);
        Assert.True(vm.HasExtractionNote);

        // Live validation blocks invalid numeric inputs
        var countRow = vm.Fields.Single(f => f.FieldPath == "m_Count");
        var speedRow = vm.Fields.Single(f => f.FieldPath == "m_Speed");
        var enabledRow = vm.Fields.Single(f => f.FieldPath == "m_Enabled");
        var itemDamageRow = vm.Fields.Single(f => f.FieldPath == "m_Items[1].m_Damage");

        countRow.CurrentValueText = "not_int";
        Assert.True(countRow.HasValidationError);
        Assert.True(vm.HasValidationErrors);
        Assert.False(vm.CanSave);
        Assert.Empty(vm.BuildPatches());

        countRow.CurrentValueText = "99";
        Assert.False(countRow.HasValidationError);
        Assert.True(countRow.IsModified);
        Assert.True(vm.CanSave);

        speedRow.CurrentValueText = "NaN";
        Assert.True(speedRow.HasValidationError);
        Assert.False(vm.CanSave);

        speedRow.CurrentValueText = "4.75";
        enabledRow.CurrentBoolValue = false;
        Assert.Equal("false", enabledRow.CurrentValueText);
        itemDamageRow.CurrentValueText = "250";

        // Filter by SearchText & ShowModifiedOnly
        vm.SearchText = "m_Items[1]";
        Assert.Equal(2, vm.FilteredFields.Count);
        vm.ShowModifiedOnly = true;
        Assert.Single(vm.FilteredFields);
        Assert.Equal("m_Items[1].m_Damage", vm.FilteredFields[0].FieldPath);
        vm.SearchText = string.Empty;
        vm.ShowModifiedOnly = false;

        // BuildPatches contains ONLY modified fields
        var patches = vm.BuildPatches();
        Assert.Equal(4, patches.Count);
        Assert.Contains(patches, p => p.FieldPath == "m_Count" && p.ValueText == "99");
        Assert.Contains(patches, p => p.FieldPath == "m_Speed" && p.ValueText == "4.75");
        Assert.Contains(patches, p => p.FieldPath == "m_Enabled" && p.ValueText == "false");
        Assert.Contains(patches, p => p.FieldPath == "m_Items[1].m_Damage" && p.ValueText == "250");

        // Export JSON -> Import into fresh VM roundtrip
        string jsonPath = Path.Combine(temp.Path, "mb_patch.json");
        vm.ExportPatchesToJsonFile(jsonPath);
        Assert.True(File.Exists(jsonPath));

        var vm2 = new MonoBehaviourEditorViewModel("PlayerConfig", "Game.PlayerConfig", 1234L, typeTree, parsed);
        var (applied, unmatched) = vm2.ApplyPatchesFromFile(jsonPath);
        Assert.Equal(4, applied);
        Assert.Empty(unmatched);
        Assert.Equal(patches, vm2.BuildPatches());

        // Import with an unmatched path reports it cleanly
        var (_, unmatched2) = vm2.ApplyPatches(new[]
        {
            new MonoBehaviourFieldPatch("m_Title", "Hero"),
            new MonoBehaviourFieldPatch("m_NonExistentField", "123")
        });
        Assert.Single(unmatched2);
        Assert.Equal("m_NonExistentField", unmatched2[0]);

        // Per-row reset & ResetAll
        countRow.ResetCommand.Execute();
        Assert.False(countRow.IsModified);
        Assert.Equal(3, vm.PendingChangeCount);

        vm.ResetAllCommand.Execute();
        Assert.Equal(0, vm.PendingChangeCount);
        Assert.False(vm.CanSave);
    }

    [Fact]
    public void MonoBehaviourEditorViewModel_EndToEndRealBundleEdit_WritesVerifiedCopyAndReloadsVisualEdits()
    {
        using var temp = new TempDir();
        byte[] sourceBefore = File.ReadAllBytes(Fixture60003Bundle);

        MonoBehaviourEditorViewModel scriptVm;
        MonoBehaviourEditorViewModel dataVm;
        using (var am = new AssetsManager())
        {
            am.LoadFiles(Fixture60003Bundle);
            var sf = Assert.Single(am.assetsFileList);

            var mbScript = sf.Objects.OfType<MonoBehaviour>().Single(m => m.m_PathID == Fixture60003MbScriptPathId);
            scriptVm = new MonoBehaviourEditorViewModel(
                mbScript.m_Name,
                "FixtureScript",
                mbScript.m_PathID,
                mbScript.serializedType!.m_Type!,
                mbScript.ToType()!);

            var mbData = sf.Objects.OfType<MonoBehaviour>().Single(m => m.m_PathID == Fixture60003MbDataPathId);
            dataVm = new MonoBehaviourEditorViewModel(
                mbData.m_Name,
                "FixtureData",
                mbData.m_PathID,
                mbData.serializedType!.m_Type!,
                mbData.ToType()!);
        }

        // 1. Visual edit scalar, UInt8, string, nested struct, and struct-array fields on first MonoBehaviour
        scriptVm.Fields.Single(f => f.FieldPath == "intValue").CurrentValueText = "7777";
        scriptVm.Fields.Single(f => f.FieldPath == "text").CurrentValueText = "visual_mb_updated";
        scriptVm.Fields.Single(f => f.FieldPath == "flag").CurrentValueText = "0";
        scriptVm.Fields.Single(f => f.FieldPath == "nested.pos.x").CurrentValueText = "99.5";
        scriptVm.Fields.Single(f => f.FieldPath == "nestedArray[1].tag").CurrentValueText = "visual_nested_item";

        bool? scriptConfirmed = null;
        scriptVm.RequestClose += ok => scriptConfirmed = ok;
        scriptVm.SaveCommand.Execute();
        Assert.True(scriptConfirmed);
        Assert.NotNull(scriptVm.ConfirmedPatches);
        Assert.Equal(5, scriptVm.ConfirmedPatches!.Count);

        string outBundle1 = Path.Combine(temp.Path, "visual_mb_script.bundle");
        MonoBehaviourFieldEditor.WriteBundleEditedCopy(
            Fixture60003Bundle,
            FixtureEntry,
            Fixture60003MbScriptPathId,
            scriptVm.ConfirmedPatches!,
            outBundle1,
            UnityFsCompressionMode.Lz4HC);

        // 2. Visual edit indexed array element + string field on second MonoBehaviour
        dataVm.Fields.Single(f => f.FieldPath == "numbers[1]").CurrentValueText = "9876";
        dataVm.Fields.Single(f => f.FieldPath == "title").CurrentValueText = "visual_array_edited";
        dataVm.SaveCommand.Execute();
        Assert.NotNull(dataVm.ConfirmedPatches);

        string outBundle2 = Path.Combine(temp.Path, "visual_mb_data.bundle");
        MonoBehaviourFieldEditor.WriteBundleEditedCopy(
            Fixture60003Bundle,
            FixtureEntry,
            Fixture60003MbDataPathId,
            dataVm.ConfirmedPatches!,
            outBundle2,
            UnityFsCompressionMode.Lz4HC);

        // Original bundle untouched
        Assert.Equal(sourceBefore, File.ReadAllBytes(Fixture60003Bundle));

        // Verify reloaded values
        using (var am1 = new AssetsManager())
        {
            am1.LoadFiles(outBundle1);
            var mb = am1.assetsFileList[0].Objects.OfType<MonoBehaviour>().Single(m => m.m_PathID == Fixture60003MbScriptPathId);
            var tree = mb.ToType()!;
            Assert.Equal(7777, Convert.ToInt32(tree["intValue"], CultureInfo.InvariantCulture));
            Assert.Equal("visual_mb_updated", tree["text"]);
            Assert.Equal((byte)0, Convert.ToByte(tree["flag"], CultureInfo.InvariantCulture));
            var nested = Assert.IsType<OrderedDictionary>(tree["nested"]);
            var nestedPos = Assert.IsType<OrderedDictionary>(nested["pos"]);
            Assert.Equal(99.5f, Convert.ToSingle(nestedPos["x"], CultureInfo.InvariantCulture));
            var nestedArray = Assert.IsAssignableFrom<IList>(tree["nestedArray"]);
            var item1 = Assert.IsType<OrderedDictionary>(nestedArray[1]);
            Assert.Equal("visual_nested_item", item1["tag"]);
        }

        using (var am2 = new AssetsManager())
        {
            am2.LoadFiles(outBundle2);
            var mb = am2.assetsFileList[0].Objects.OfType<MonoBehaviour>().Single(m => m.m_PathID == Fixture60003MbDataPathId);
            var tree = mb.ToType()!;
            var nums = Assert.IsAssignableFrom<IList>(tree["numbers"]);
            Assert.Equal(9876, Convert.ToInt32(nums[1], CultureInfo.InvariantCulture));
            Assert.Equal("visual_array_edited", tree["title"]);
        }
    }

    private static MaterialEditorViewModel CreateSyntheticMaterialVm()
    {
        var snapshot = new MaterialEditorSnapshot(
            MaterialName: "SampleStandardMat",
            PathId: 5001L,
            Colors: new[]
            {
                new KeyValuePair<string, UnityColor>("_Color", new UnityColor(1f, 1f, 1f, 1f)),
                new KeyValuePair<string, UnityColor>("_EmissionColor", new UnityColor(0f, 0f, 0f, 1f))
            },
            Floats: new[]
            {
                new KeyValuePair<string, float>("_Metallic", 0.25f),
                new KeyValuePair<string, float>("_Parallax", 0.02f)
            },
            Ints: new[]
            {
                new KeyValuePair<string, int>("_StencilRef", 1)
            },
            Textures: new[]
            {
                new MaterialEditorTextureSnapshot("_MainTex", 0, 1001L, new Vector2(1f, 1f), Vector2.Zero),
                new MaterialEditorTextureSnapshot("_BumpMap", 0, 0L, new Vector2(1f, 1f), Vector2.Zero)
            },
            ValidKeywords: new[] { "_EMISSION" },
            ShaderFileId: 0,
            ShaderPathId: 4001L,
            CustomRenderQueue: 2000,
            EnableInstancingVariants: false,
            DoubleSidedGI: false);

        var textures = new[]
        {
            new MaterialTextureChoice("albedo_base", 0, 1001L),
            new MaterialTextureChoice("albedo_alt", 0, 2002L),
            new MaterialTextureChoice("normal_brick", 1, 3003L)
        };

        return new MaterialEditorViewModel(snapshot, textures);
    }

    private static (TypeTree Tree, OrderedDictionary Parsed) CreateSyntheticMonoBehaviourData()
    {
        var tree = new TypeTree
        {
            m_Nodes = new List<TypeTreeNode>
            {
                new("MonoBehaviour", "Base", 0, false),
                new("bool", "m_Enabled", 1, true),
                new("int", "m_Count", 1, false),
                new("float", "m_Speed", 1, false),
                new("string", "m_Title", 1, false),
                new("Array", "Array", 2, true),
                new("int", "size", 3, false),
                new("char", "data", 3, false),
                new("SInt64", "m_LargeId", 1, false),
                new("TypelessData", "m_RawBlob", 1, false),
                new("int", "size", 2, false),
                new("UInt8", "data", 2, false),
                new("map", "m_Lookup", 1, false),
                new("Array", "Array", 2, false),
                new("int", "size", 3, false),
                new("pair", "data", 3, false),
                new("string", "first", 4, false),
                new("int", "second", 4, false),
                new("ReferencedObject", "m_ManagedRef", 1, false),
                new("SInt64", "rid", 2, false),
                new("Stats", "m_Stats", 1, false),
                new("int", "m_Hp", 2, false),
                new("bool", "m_Critical", 2, true),
                new("vector", "m_Numbers", 1, false),
                new("Array", "Array", 2, false),
                new("int", "size", 3, false),
                new("int", "data", 3, false),
                new("vector", "m_Items", 1, false),
                new("Array", "Array", 2, false),
                new("int", "size", 3, false),
                new("ItemEntry", "data", 3, false),
                new("string", "m_ItemName", 4, false),
                new("Array", "Array", 5, true),
                new("int", "size", 6, false),
                new("char", "data", 6, false),
                new("int", "m_Damage", 4, false)
            }
        };

        var parsed = new OrderedDictionary
        {
            ["m_Enabled"] = true,
            ["m_Count"] = 10,
            ["m_Speed"] = 1.5f,
            ["m_Title"] = "Starter",
            ["m_LargeId"] = 9000000001L,
            ["m_RawBlob"] = new byte[] { 1, 2, 3 },
            ["m_Lookup"] = new List<KeyValuePair<object, object>>(),
            ["m_ManagedRef"] = new OrderedDictionary { ["rid"] = -2L },
            ["m_Stats"] = new OrderedDictionary
            {
                ["m_Hp"] = 100,
                ["m_Critical"] = false
            },
            ["m_Numbers"] = new List<object> { 5, 10 },
            ["m_Items"] = new List<object>
            {
                new OrderedDictionary { ["m_ItemName"] = "Sword", ["m_Damage"] = 25 },
                new OrderedDictionary { ["m_ItemName"] = "Bow", ["m_Damage"] = 15 }
            }
        };

        return (tree, parsed);
    }

    private sealed class TempDir : IDisposable
    {
        public TempDir()
        {
            Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "AssetStudio_VisualEditors_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path);
        }

        public string Path { get; }

        public void Dispose()
        {
            try { if (Directory.Exists(Path)) Directory.Delete(Path, recursive: true); } catch { }
        }
    }
}

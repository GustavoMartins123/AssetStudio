#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using AssetStudio.Avalonia.ViewModels;
using Xunit;
using UnityColor = AssetStudio.Color;

namespace AssetStudio.Tests;

public sealed class MaterialEditorUxAndTexturesTests
{
    private static readonly Regex AvaloniaUsingRegex = new(
        @"^\s*using\s+(?:global::)?Avalonia(?:\.[A-Za-z0-9_]+)?\s*;",
        RegexOptions.Multiline | RegexOptions.CultureInvariant);

    [Fact]
    public void ShowEmptyTextureSlots_DefaultsToFalseWhenAssignedSlotsExist_AndHidesEmptyRows()
    {
        var vm = CreateRichMaterialVm(includeAssignedSlots: true);

        Assert.False(vm.ShowEmptyTextureSlots);
        Assert.Equal(2, vm.AssignedTextureSlotCount);
        Assert.Equal(3, vm.EmptyTextureSlotCount);
        Assert.True(vm.HasEmptyTextureSlots);
        Assert.True(vm.HasHiddenEmptyTextureSlots);
        Assert.Equal("Show empty slots (3)", vm.ShowEmptyTextureSlotsLabel);
        Assert.Contains("2 assigned", vm.TextureSlotFilterSummary, StringComparison.OrdinalIgnoreCase);

        // Only assigned slots are visible by default.
        Assert.Equal(2, vm.FilteredTextures.Count);
        Assert.All(vm.FilteredTextures, row => Assert.True(row.IsAssigned));
        Assert.Equal("_BaseMap", vm.FilteredTextures[0].PropertyName);
        Assert.Equal("_BumpMap", vm.FilteredTextures[1].PropertyName);
    }

    [Fact]
    public void ShowEmptyTextureSlots_DefaultsToTrueWhenAllSlotsAreEmpty()
    {
        var vm = CreateRichMaterialVm(includeAssignedSlots: false);

        Assert.True(vm.ShowEmptyTextureSlots);
        Assert.Equal(0, vm.AssignedTextureSlotCount);
        Assert.Equal(3, vm.EmptyTextureSlotCount);
        Assert.False(vm.HasHiddenEmptyTextureSlots);
        Assert.Equal(3, vm.FilteredTextures.Count);
    }

    [Fact]
    public void ShowEmptyTextureSlots_ToggleAndSearchBehavior_FindsEmptySlotsWhenSearching()
    {
        var vm = CreateRichMaterialVm(includeAssignedSlots: true);
        Assert.Equal(2, vm.FilteredTextures.Count);

        // Searching finds hidden empty slots immediately.
        vm.SearchText = "_EmissionMap";
        Assert.Single(vm.FilteredTextures);
        Assert.Equal("_EmissionMap", vm.FilteredTextures[0].PropertyName);
        Assert.False(vm.FilteredTextures[0].IsAssigned);

        // Clearing search returns to assigned-only view while ShowEmptyTextureSlots is false.
        vm.SearchText = string.Empty;
        Assert.Equal(2, vm.FilteredTextures.Count);

        // Toggling ShowEmptyTextureSlots = true reveals all slots, with assigned slots sorted first.
        vm.ShowEmptyTextureSlots = true;
        Assert.Equal(5, vm.FilteredTextures.Count);
        Assert.False(vm.HasHiddenEmptyTextureSlots);
        Assert.True(vm.FilteredTextures[0].IsAssigned);
        Assert.True(vm.FilteredTextures[1].IsAssigned);
        Assert.False(vm.FilteredTextures[2].IsAssigned);
        Assert.False(vm.FilteredTextures[3].IsAssigned);
        Assert.False(vm.FilteredTextures[4].IsAssigned);
    }

    [Fact]
    public void MaterialTextureChoice_RichMetadataAndApplyHydratedTextureMetadata_UpdatesChoicesAndRows()
    {
        var vm = CreateRichMaterialVm(includeAssignedSlots: true);
        var baseMapRow = vm.Textures.Single(t => t.PropertyName == "_BaseMap");

        Assert.Equal("env_props.bundle", baseMapRow.SourceFileDisplay);
        Assert.True(baseMapRow.HasSourceFileDisplay);
        Assert.False(baseMapRow.HasThumbnail);
        Assert.False(baseMapRow.HasDimensionsDisplay);

        byte[] fakePng = { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A };
        vm.ApplyHydratedTextureMetadata(
            fileId: 2,
            pathId: -1119157437021829157L,
            thumbnailPngBytes: fakePng,
            dimensionsText: "1024×1024",
            sourceFileLabel: "env_props_hd.bundle");

        Assert.True(baseMapRow.HasThumbnail);
        Assert.Equal(fakePng, baseMapRow.ThumbnailPngBytes);
        Assert.Equal("1024×1024", baseMapRow.DimensionsDisplay);
        Assert.True(baseMapRow.HasDimensionsDisplay);
        Assert.Equal("env_props_hd.bundle", baseMapRow.SourceFileDisplay);
        Assert.Contains("env_props_hd.bundle", baseMapRow.MetadataSummary, StringComparison.Ordinal);
        Assert.Contains("1024×1024", baseMapRow.MetadataSummary, StringComparison.Ordinal);

        var updatedChoice = vm.AvailableTextures.Single(c => c.FileId == 2 && c.PathId == -1119157437021829157L);
        Assert.True(updatedChoice.HasThumbnail);
        Assert.Equal("1024×1024", updatedChoice.DimensionsText);
        Assert.Equal("env_props_hd.bundle", updatedChoice.SourceFileLabel);
        Assert.Contains("1024×1024", updatedChoice.CompactSubtitle, StringComparison.Ordinal);

        // Picker list item also reflects hydrated metadata.
        var pickerChoice = baseMapRow.FilteredPickerTextures.Single(c => c.FileId == 2 && c.PathId == -1119157437021829157L);
        Assert.True(pickerChoice.HasThumbnail);
        Assert.Equal("1024×1024", pickerChoice.DimensionsText);
    }

    [Fact]
    public void InlineTexturePicker_FiltersAndSelectsChoice_UpdatingPPtrMetadataAndFiringLivePreviewChanged()
    {
        var vm = CreateRichMaterialVm(includeAssignedSlots: true);
        int livePreviewCount = 0;
        vm.LivePreviewChanged += () => livePreviewCount++;

        var baseMapRow = vm.Textures.Single(t => t.PropertyName == "_BaseMap");
        baseMapRow.ToggleTexturePickerCommand.Execute();
        Assert.True(baseMapRow.IsTexturePickerOpen);
        Assert.Equal(3, baseMapRow.FilteredPickerTextures.Count);

        // Filter by bundle/file name
        baseMapRow.PickerSearchText = "characters.bundle";
        var match = Assert.Single(baseMapRow.FilteredPickerTextures);
        Assert.Equal("char_albedo_alt", match.DisplayName);

        // Select the choice
        baseMapRow.SelectTextureChoice(match);

        Assert.False(baseMapRow.IsTexturePickerOpen);
        Assert.Equal("3", baseMapRow.FileIdText);
        Assert.Equal("777001", baseMapRow.PathIdText);
        Assert.Equal("char_albedo_alt", baseMapRow.ResolvedTextureName);
        Assert.Equal("characters.bundle", baseMapRow.SourceFileDisplay);
        Assert.Equal("2048×2048", baseMapRow.DimensionsDisplay);
        Assert.True(baseMapRow.IsModified);
        Assert.True(livePreviewCount > 0);
    }

    [Fact]
    public void LocalReplacementImage_EnablesSaveEvenWithoutMaterialSpecChanges_AndClearsOrResetsCleanly()
    {
        var vm = CreateRichMaterialVm(includeAssignedSlots: true);
        int livePreviewCount = 0;
        vm.LivePreviewChanged += () => livePreviewCount++;

        var baseMapRow = vm.Textures.Single(t => t.PropertyName == "_BaseMap");
        Assert.True(baseMapRow.CanReplaceLocalImage);
        Assert.False(baseMapRow.HasLocalReplacementImage);
        Assert.False(vm.CanSave);
        Assert.False(vm.HasPendingLocalImageReplacements);

        byte[] localThumb = { 1, 2, 3, 4 };
        string samplePath = Path.Combine(Path.GetTempPath(), "custom_truck_albedo.png");
        baseMapRow.SetLocalReplacementImage(samplePath, localThumb, 512, 512);

        Assert.True(baseMapRow.HasLocalReplacementImage);
        Assert.Equal(samplePath, baseMapRow.PendingLocalImagePath);
        Assert.Equal(localThumb, baseMapRow.ThumbnailPngBytes);
        Assert.Equal("512×512", baseMapRow.DimensionsDisplay);
        Assert.Contains("custom_truck_albedo.png", baseMapRow.LocalReplacementSummary, StringComparison.Ordinal);
        Assert.Contains("512×512", baseMapRow.LocalReplacementSummary, StringComparison.Ordinal);
        Assert.True(baseMapRow.IsModified);
        Assert.Equal("Local Image", baseMapRow.StatusBadgeText);

        // VM recognizes pending local texture edit even though MaterialEditSpec itself has no property changes.
        Assert.True(vm.HasPendingLocalImageReplacements);
        Assert.Equal(1, vm.PendingChangeCount);
        Assert.True(vm.CanSave);
        Assert.False(vm.CanExportJson);
        Assert.Null(vm.BuildEditSpec());
        Assert.True(livePreviewCount > 0);

        var pending = vm.GetPendingLocalTextureReplacements();
        var edit = Assert.Single(pending);
        Assert.Equal("_BaseMap", edit.SlotPropertyName);
        Assert.Equal(2, edit.TargetFileId);
        Assert.Equal(-1119157437021829157L, edit.TargetPathId);
        Assert.Equal("truck_albedo", edit.TargetTextureName);
        Assert.Equal("CAB-env-props", edit.TargetSerializedFileName);
        Assert.Equal("/fake/env_props.bundle", edit.TargetSourceDiskPath);
        Assert.Equal(samplePath, edit.LocalImageFilePath);
        Assert.Equal(512, edit.ImageWidth);
        Assert.Equal(512, edit.ImageHeight);

        // Confirming Save succeeds and populates ConfirmedLocalTextureEdits while ConfirmedSpec remains null.
        bool? closedConfirmed = null;
        vm.RequestClose += confirmed => closedConfirmed = confirmed;
        vm.SaveCommand.Execute();
        Assert.True(closedConfirmed);
        Assert.Equal(MaterialEditorDialogOutcome.SaveImmediate, vm.Outcome);
        Assert.Null(vm.ConfirmedSpec);
        Assert.Single(vm.ConfirmedLocalTextureEdits);

        // ClearLocalReplacementImage restores unmodified state.
        baseMapRow.ClearLocalReplacementImage();
        Assert.False(baseMapRow.HasLocalReplacementImage);
        Assert.False(baseMapRow.IsModified);
        Assert.False(vm.HasPendingLocalImageReplacements);
        Assert.False(vm.CanSave);

        // Re-stage and verify ResetToOriginal clears local replacement too.
        baseMapRow.SetLocalReplacementImage(samplePath, localThumb, 256, 256);
        Assert.True(baseMapRow.HasLocalReplacementImage);
        baseMapRow.ResetToOriginal();
        Assert.False(baseMapRow.HasLocalReplacementImage);
        Assert.False(baseMapRow.IsModified);
        Assert.Equal(0, vm.PendingChangeCount);
    }

    [Fact]
    public void LivePreviewEnabled_ToggleFiresLivePreviewChanged_AndBuildMergedLiveMaterialStateReflectsEdits()
    {
        var vm = CreateRichMaterialVm(includeAssignedSlots: true);
        int livePreviewCount = 0;
        vm.LivePreviewChanged += () => livePreviewCount++;

        Assert.True(vm.LivePreviewEnabled);
        vm.LivePreviewEnabled = false;
        Assert.Equal(1, livePreviewCount);
        vm.LivePreviewEnabled = true;
        Assert.Equal(2, livePreviewCount);

        vm.Colors.Single(c => c.PropertyName == "_BaseColor").HexText = "#FF0000FF";
        vm.Scalars.Single(s => s.PropertyName == "_Smoothness").ValueText = "0.9";
        vm.CustomRenderQueueText = "3000";

        var state = vm.BuildMergedLiveMaterialState();
        Assert.Equal(1f, state.Colors["_BaseColor"].R, 3);
        Assert.Equal(0f, state.Colors["_BaseColor"].G, 3);
        Assert.Equal(0.9f, state.Floats["_Smoothness"], 3);
        Assert.Equal(3000, state.RenderQueue);
        Assert.True(state.TexEnvs.ContainsKey("_BaseMap"));
        Assert.Equal(-1119157437021829157L, state.TexEnvs["_BaseMap"].m_Texture.m_PathID);
    }

    [Fact]
    public void MaterialEditorViewModel_HasZeroAvaloniaUsingImports()
    {
        var repoRoot = LocateRepositoryRoot();
        var vmFile = Path.Combine(repoRoot, "AssetStudio.Avalonia", "ViewModels", "MaterialEditorViewModel.cs");
        Assert.True(File.Exists(vmFile), $"ViewModel file not found: {vmFile}");

        var source = File.ReadAllText(vmFile);
        Assert.False(
            AvaloniaUsingRegex.IsMatch(source),
            "MaterialEditorViewModel.cs must remain pure MVVM with ZERO 'using Avalonia' imports.");
    }

    private static MaterialEditorViewModel CreateRichMaterialVm(bool includeAssignedSlots)
    {
        var textures = includeAssignedSlots
            ? new[]
            {
                new MaterialEditorTextureSnapshot("_DetailMask", 0, 0L, new Vector2(1f, 1f), Vector2.Zero),
                new MaterialEditorTextureSnapshot("_BaseMap", 2, -1119157437021829157L, new Vector2(1f, 1f), Vector2.Zero),
                new MaterialEditorTextureSnapshot("_EmissionMap", 0, 0L, new Vector2(1f, 1f), Vector2.Zero),
                new MaterialEditorTextureSnapshot("_BumpMap", 2, 444555L, new Vector2(1f, 1f), Vector2.Zero),
                new MaterialEditorTextureSnapshot("_OcclusionMap", 0, 0L, new Vector2(1f, 1f), Vector2.Zero)
            }
            : new[]
            {
                new MaterialEditorTextureSnapshot("_DetailMask", 0, 0L, new Vector2(1f, 1f), Vector2.Zero),
                new MaterialEditorTextureSnapshot("_EmissionMap", 0, 0L, new Vector2(1f, 1f), Vector2.Zero),
                new MaterialEditorTextureSnapshot("_OcclusionMap", 0, 0L, new Vector2(1f, 1f), Vector2.Zero)
            };

        var snapshot = new MaterialEditorSnapshot(
            MaterialName: "Prop_Truck_Mat",
            PathId: 9001L,
            Colors: new[]
            {
                new KeyValuePair<string, UnityColor>("_BaseColor", new UnityColor(1f, 1f, 1f, 1f))
            },
            Floats: new[]
            {
                new KeyValuePair<string, float>("_Smoothness", 0.5f)
            },
            Ints: Array.Empty<KeyValuePair<string, int>>(),
            Textures: textures,
            ValidKeywords: new[] { "_NORMALMAP" },
            ShaderFileId: 1,
            ShaderPathId: 42L,
            CustomRenderQueue: 2000,
            EnableInstancingVariants: true,
            DoubleSidedGI: false,
            ShaderName: "Universal Render Pipeline/Lit");

        var choices = new[]
        {
            new MaterialTextureChoice(
                DisplayName: "truck_albedo",
                FileId: 2,
                PathId: -1119157437021829157L,
                SourceFileLabel: "env_props.bundle",
                SourceDiskPath: "/fake/env_props.bundle",
                SerializedFileName: "CAB-env-props"),
            new MaterialTextureChoice(
                DisplayName: "truck_normal",
                FileId: 2,
                PathId: 444555L,
                SourceFileLabel: "env_props.bundle",
                SourceDiskPath: "/fake/env_props.bundle",
                SerializedFileName: "CAB-env-props",
                DimensionsText: "1024×1024"),
            new MaterialTextureChoice(
                DisplayName: "char_albedo_alt",
                FileId: 3,
                PathId: 777001L,
                SourceFileLabel: "characters.bundle",
                SourceDiskPath: "/fake/characters.bundle",
                SerializedFileName: "CAB-characters",
                DimensionsText: "2048×2048")
        };

        return new MaterialEditorViewModel(snapshot, choices);
    }

    private static string LocateRepositoryRoot()
    {
        var current = new DirectoryInfo(AppContext.BaseDirectory);
        while (current != null)
        {
            if (File.Exists(Path.Combine(current.FullName, "AssetStudio.Avalonia", "AssetStudio.Avalonia.csproj")))
            {
                return current.FullName;
            }
            current = current.Parent;
        }
        throw new DirectoryNotFoundException("Unable to locate repository root.");
    }
}

#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using System.Text.RegularExpressions;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.ViewModels;
using Xunit;

namespace AssetStudio.Tests;

using Vec3 = System.Numerics.Vector3;

public sealed class Scene3DTabPersistenceAndActionsTests
{
    private static readonly Regex AvaloniaUsingRegex = new(
        @"^\s*using\s+(?:global::)?Avalonia(?:\.[A-Za-z0-9_]+)?\s*;",
        RegexOptions.Multiline | RegexOptions.CultureInvariant);

    private static readonly Regex ClickHandlerRegex = new(
        @"\bClick\s*=",
        RegexOptions.CultureInvariant);

    private static Scene3DRenderItem CreateSampleMeshItem(bool withMaterial = true) => new()
    {
        Index = 0,
        MeshIndex = 0,
        Name = "CrateProp",
        HierarchyPath = "WorldRoot/Room/CrateProp",
        MaterialName = withMaterial ? "Mat_WoodCrate" : string.Empty,
        ShaderName = withMaterial ? "Universal Render Pipeline/Lit" : string.Empty,
        MaterialSourceFileName = withMaterial ? "CAB-materials" : string.Empty,
        MaterialPathId = withMaterial ? 401L : 0L,
        MeshSourceFileName = "CAB-meshes",
        MeshPathId = 201L,
        GameObjectPathId = 101L,
        SourceFileName = "CAB-level0",
        ShadingMode = Scene3DShadingMode.PbrApproximation
    };

    private static Scene3DPreviewSnapshot CreateSampleSnapshot(Scene3DRenderItem item) => new()
    {
        SceneTitle = "WarehouseStage",
        Items = [item],
        Layers = [new SceneLayerSummary(0, "Default", 1)],
        BoundsMin = new Vec3(-2f, -2f, -2f),
        BoundsMax = new Vec3(2f, 2f, 2f),
        FocusBoundsMin = new Vec3(-2f, -2f, -2f),
        FocusBoundsMax = new Vec3(2f, 2f, 2f),
        RendererItemCount = 1
    };

    [Fact]
    public void DisplayModeOptions_HasFiveModes_AndChangingIndexFiresFiltersChangedAndHeatmapState()
    {
        var vm = new Scene3DPreviewViewModel();
        var filtersChangedCount = 0;
        var changedProps = new List<string?>();

        vm.FiltersChanged += () => filtersChangedCount++;
        vm.PropertyChanged += (_, e) => changedProps.Add(e.PropertyName);

        Assert.Equal(5, vm.DisplayModeOptions.Count);
        Assert.Equal("Lit PBR", vm.DisplayModeOptions[0]);
        Assert.Equal("Albedo Only", vm.DisplayModeOptions[1]);
        Assert.Equal("Wireframe", vm.DisplayModeOptions[2]);
        Assert.Equal("Normals", vm.DisplayModeOptions[3]);
        Assert.Equal("Shading Heatmap", vm.DisplayModeOptions[4]);

        Assert.Equal(0, vm.SelectedDisplayModeIndex);
        Assert.False(vm.IsHeatmapModeActive);
        Assert.Contains("Green=PBR", vm.HeatmapLegendText);
        Assert.Contains("Cyan=Toon", vm.HeatmapLegendText);
        Assert.Contains("Amber=Unlit", vm.HeatmapLegendText);
        Assert.Contains("Magenta=Fallback", vm.HeatmapLegendText);

        vm.SelectedDisplayModeIndex = 2;
        Assert.Equal(2, vm.SelectedDisplayModeIndex);
        Assert.False(vm.IsHeatmapModeActive);
        Assert.Equal(1, filtersChangedCount);

        vm.SelectedDisplayModeIndex = 4;
        Assert.Equal(4, vm.SelectedDisplayModeIndex);
        Assert.True(vm.IsHeatmapModeActive);
        Assert.Equal(2, filtersChangedCount);
        Assert.Contains(nameof(Scene3DPreviewViewModel.IsHeatmapModeActive), changedProps);

        // Out-of-range values clamp cleanly without raising redundant FiltersChanged
        vm.SelectedDisplayModeIndex = 99;
        Assert.Equal(4, vm.SelectedDisplayModeIndex);
        Assert.True(vm.IsHeatmapModeActive);
        Assert.Equal(2, filtersChangedCount);

        vm.SelectedDisplayModeIndex = -5;
        Assert.Equal(0, vm.SelectedDisplayModeIndex);
        Assert.False(vm.IsHeatmapModeActive);
        Assert.Equal(3, filtersChangedCount);
    }

    [Fact]
    public void UseSceneLights_AndUpdateLightingSummary_FireNotificationsAndResetOnClear()
    {
        var vm = new Scene3DPreviewViewModel();
        var filtersChangedCount = 0;
        var lightingSummaryNotifications = 0;

        vm.FiltersChanged += () => filtersChangedCount++;
        vm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(Scene3DPreviewViewModel.LightingSummaryText))
            {
                lightingSummaryNotifications++;
            }
        };

        Assert.True(vm.UseSceneLights);
        Assert.Equal("Lighting: Studio", vm.LightingSummaryText);

        vm.UseSceneLights = false;
        Assert.False(vm.UseSceneLights);
        Assert.Equal(1, filtersChangedCount);

        vm.UseSceneLights = true;
        Assert.True(vm.UseSceneLights);
        Assert.Equal(2, filtersChangedCount);

        vm.UpdateLightingSummary("Lighting: 1 Directional · 2 Point");
        Assert.Equal("Lighting: 1 Directional · 2 Point", vm.LightingSummaryText);
        Assert.Equal(1, lightingSummaryNotifications);

        vm.UpdateLightingSummary("   ");
        Assert.Equal("Lighting: Studio", vm.LightingSummaryText);

        vm.UpdateLightingSummary("Lighting: Sun (Intensity 1.4)");
        vm.ClearScene();
        Assert.Equal("Lighting: Studio", vm.LightingSummaryText);
    }

    [Fact]
    public void DirectActionCommands_ToggleCanExecuteWithSelectionAndRaiseEventsWithExactItem()
    {
        var vm = new Scene3DPreviewViewModel();
        var editCanExecuteChanges = 0;
        var dumpCanExecuteChanges = 0;
        var refsCanExecuteChanges = 0;
        Scene3DRenderItem? editedItem = null;
        Scene3DRenderItem? dumpedItem = null;
        Scene3DRenderItem? refsItem = null;

        vm.EditSelectedMaterialCommand.CanExecuteChanged += (_, _) => editCanExecuteChanges++;
        vm.InspectSelectedDumpCommand.CanExecuteChanged += (_, _) => dumpCanExecuteChanges++;
        vm.InspectSelectedReferencesCommand.CanExecuteChanged += (_, _) => refsCanExecuteChanges++;
        vm.EditMaterialRequested += it => editedItem = it;
        vm.InspectDumpRequested += it => dumpedItem = it;
        vm.InspectReferencesRequested += it => refsItem = it;

        Assert.False(vm.EditSelectedMaterialCommand.CanExecute(null));
        Assert.False(vm.InspectSelectedDumpCommand.CanExecute(null));
        Assert.False(vm.InspectSelectedReferencesCommand.CanExecute(null));

        var itemWithMat = CreateSampleMeshItem(withMaterial: true);
        vm.SelectPickedItem(new Scene3DPickHit(itemWithMat, 4.2f, Vec3.Zero, UsedTriangleTest: true));

        Assert.True(vm.EditSelectedMaterialCommand.CanExecute(null));
        Assert.True(vm.InspectSelectedDumpCommand.CanExecute(null));
        Assert.True(vm.InspectSelectedReferencesCommand.CanExecute(null));
        Assert.Equal(1, editCanExecuteChanges);
        Assert.Equal(1, dumpCanExecuteChanges);
        Assert.Equal(1, refsCanExecuteChanges);

        vm.EditSelectedMaterialCommand.Execute(null);
        vm.InspectSelectedDumpCommand.Execute(null);
        vm.InspectSelectedReferencesCommand.Execute(null);
        Assert.Same(itemWithMat, editedItem);
        Assert.Same(itemWithMat, dumpedItem);
        Assert.Same(itemWithMat, refsItem);

        // Selecting a mesh without material keeps Dump and Refs enabled while disabling Edit Material
        var itemWithoutMat = CreateSampleMeshItem(withMaterial: false);
        vm.SelectPickedItem(new Scene3DPickHit(itemWithoutMat, 2.0f, Vec3.UnitZ, UsedTriangleTest: false));
        Assert.False(vm.EditSelectedMaterialCommand.CanExecute(null));
        Assert.True(vm.InspectSelectedDumpCommand.CanExecute(null));
        Assert.True(vm.InspectSelectedReferencesCommand.CanExecute(null));
        Assert.Equal(2, editCanExecuteChanges);
        Assert.Equal(2, dumpCanExecuteChanges);
        Assert.Equal(2, refsCanExecuteChanges);

        // Clearing selection disables all three commands and raises CanExecuteChanged
        vm.SelectPickedItem(null);
        Assert.False(vm.EditSelectedMaterialCommand.CanExecute(null));
        Assert.False(vm.InspectSelectedDumpCommand.CanExecute(null));
        Assert.False(vm.InspectSelectedReferencesCommand.CanExecute(null));
        Assert.Equal(3, editCanExecuteChanges);
        Assert.Equal(3, dumpCanExecuteChanges);
        Assert.Equal(3, refsCanExecuteChanges);
    }

    [Fact]
    public void PreviewSessionTabSwitching_LeavesActiveScene3DStateSelectionAndDisplayModeIntact()
    {
        using var mainVm = new MainWindowViewModel();
        var item = CreateSampleMeshItem(withMaterial: true);
        var snapshot = CreateSampleSnapshot(item);

        mainVm.Scene3DPreview.LoadSnapshot(snapshot);
        mainVm.Scene3DPreview.SelectedDisplayModeIndex = 4;
        mainVm.Scene3DPreview.UseSceneLights = false;
        mainVm.Scene3DPreview.UpdateLightingSummary("Lighting: Directional (1.2)");
        mainVm.Scene3DPreview.SelectPickedItem(new Scene3DPickHit(item, 6.5f, Vec3.UnitX, UsedTriangleTest: true));

        var tabSequence = new[]
        {
            RightPanelTab.Preview,
            RightPanelTab.Dump,
            RightPanelTab.References,
            RightPanelTab.Script,
            RightPanelTab.Preview
        };

        foreach (var tab in tabSequence)
        {
            mainVm.PreviewSession.ActiveRightTab = tab;

            Assert.True(mainVm.Scene3DPreview.IsSceneModeActive);
            Assert.Same(snapshot, mainVm.Scene3DPreview.CurrentSnapshot);
            Assert.Same(item, mainVm.Scene3DPreview.SelectedItem);
            Assert.Equal(4, mainVm.Scene3DPreview.SelectedDisplayModeIndex);
            Assert.True(mainVm.Scene3DPreview.IsHeatmapModeActive);
            Assert.False(mainVm.Scene3DPreview.UseSceneLights);
            Assert.Equal("Lighting: Directional (1.2)", mainVm.Scene3DPreview.LightingSummaryText);
        }

        Assert.Equal(RightPanelTab.Preview, mainVm.PreviewSession.ActiveRightTab);
    }

    [Fact]
    public void PreviewRoutingAndOverlayWiring_PreserveScene3DOnTabReturnAndKeepPureMvvmInvariant()
    {
        var repoRoot = LocateRepositoryRoot();
        var routingPath = Path.Combine(repoRoot, "AssetStudio.Avalonia", "MainWindow.PreviewRouting.cs");
        var scene3DVmPath = Path.Combine(repoRoot, "AssetStudio.Avalonia", "ViewModels", "Scene3DPreviewViewModel.cs");
        var mainWindowAxamlPath = Path.Combine(repoRoot, "AssetStudio.Avalonia", "MainWindow.axaml");

        var routingSource = File.ReadAllText(routingPath);
        var tab0Marker = "else if (RightTabControl.SelectedIndex == 0)";
        var tab0Start = routingSource.IndexOf(tab0Marker, StringComparison.Ordinal);
        Assert.True(tab0Start >= 0, "Expected RightTabControl.SelectedIndex == 0 branch in MainWindow.PreviewRouting.cs.");

        var tab0Section = routingSource.Substring(tab0Start);
        var sceneModeCheckIdx = tab0Section.IndexOf("ViewModel.Scene3DPreview.IsSceneModeActive", StringComparison.Ordinal);
        var resumeCallIdx = tab0Section.IndexOf("ResumeAfterHiddenTab()", StringComparison.Ordinal);
        var immediatePreviewIdx = tab0Section.IndexOf("PreviewSelectedAssetImmediately()", StringComparison.Ordinal);

        Assert.True(sceneModeCheckIdx >= 0, "Tab 0 handler must check ViewModel.Scene3DPreview.IsSceneModeActive.");
        Assert.True(resumeCallIdx > sceneModeCheckIdx, "Tab 0 handler must call ResumeAfterHiddenTab() when restoring Scene 3D.");
        Assert.True(immediatePreviewIdx > sceneModeCheckIdx, "Tab 0 handler must guard active Scene 3D BEFORE calling PreviewSelectedAssetImmediately().");

        // PreviewSelectedAssetImmediately must also avoid wiping an active Scene 3D preview when Asset List has no selection.
        var immediateMethodStart = routingSource.IndexOf("private void PreviewSelectedAssetImmediately()", StringComparison.Ordinal);
        Assert.True(immediateMethodStart >= 0);
        var immediateMethodSection = routingSource.Substring(immediateMethodStart, 600);
        var guardIdx = immediateMethodSection.IndexOf("ViewModel.Scene3DPreview.IsSceneModeActive", StringComparison.Ordinal);
        var clearIdx = immediateMethodSection.IndexOf("ClearPreview(\"Preview Panel\")", StringComparison.Ordinal);
        Assert.True(guardIdx >= 0 && clearIdx > guardIdx, "PreviewSelectedAssetImmediately must guard active Scene 3D before calling ClearPreview.");

        // Pure-MVVM invariant: zero Avalonia imports in Scene3DPreviewViewModel and zero Click= handlers in MainWindow.axaml.
        var vmSource = File.ReadAllText(scene3DVmPath);
        Assert.False(AvaloniaUsingRegex.IsMatch(vmSource), "Scene3DPreviewViewModel must have zero Avalonia imports.");

        var axamlSource = File.ReadAllText(mainWindowAxamlPath);
        Assert.False(ClickHandlerRegex.IsMatch(axamlSource), "MainWindow.axaml must not contain Click= handlers.");
        Assert.Contains("Scene3DPreview.ShadingModeOptions", axamlSource, StringComparison.Ordinal);
        Assert.Contains("Scene3DPreview.SelectedShadingModeIndex", axamlSource, StringComparison.Ordinal);
        Assert.Contains("Scene3DPreview.UseSceneLights", axamlSource, StringComparison.Ordinal);
        Assert.Contains("Scene3DPreview.HasShadingModeLegendText", axamlSource, StringComparison.Ordinal);
        Assert.Contains("Scene3DPreview.ShadingModeLegendText", axamlSource, StringComparison.Ordinal);
        Assert.DoesNotContain("Scene3DPreview.MeshDebugModeOptions", axamlSource, StringComparison.Ordinal);
        Assert.DoesNotContain("Scene3DPreview.DiagnosticBufferModeOptions", axamlSource, StringComparison.Ordinal);
        Assert.Contains("Scene3DPreview.EditSelectedMaterialCommand", axamlSource, StringComparison.Ordinal);
        Assert.Contains("Scene3DPreview.InspectSelectedDumpCommand", axamlSource, StringComparison.Ordinal);
        Assert.Contains("Scene3DPreview.InspectSelectedReferencesCommand", axamlSource, StringComparison.Ordinal);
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

        throw new DirectoryNotFoundException($"Unable to locate repository root from '{AppContext.BaseDirectory}'.");
    }
}

#nullable enable
using System;
using System.IO;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.ViewModels;
using AssetStudio.Editing;
using Xunit;

namespace AssetStudio.Tests;

public sealed class SceneExportAndUnifiedPreviewIntegrationTests
{
    [Fact]
    public void Scene3DPreviewViewModel_TransformAndExportCommands_TrackSelectedItem()
    {
        var vm = new Scene3DPreviewViewModel();
        Scene3DRenderItem? transformRequested = null;
        Scene3DRenderItem? exportRequested = null;
        vm.EditTransformRequested += item => transformRequested = item;
        vm.ExportSelectedItemRequested += item => exportRequested = item;

        Assert.False(vm.CanEditSelectedTransform);
        Assert.False(vm.CanExportSelectedItem);
        Assert.False(vm.EditSelectedTransformCommand.CanExecute(null));
        Assert.False(vm.ExportSelectedItemCommand.CanExecute(null));

        var meshItem = new Scene3DRenderItem
        {
            Index = 0,
            MeshIndex = 0,
            Name = "HeroProp",
            GameObjectPathId = 12345L,
            MeshPathId = 67890L,
            SourceFileName = "CAB-scene0",
            IsCollider = false
        };
        vm.SelectItem(meshItem);

        Assert.True(vm.CanEditSelectedTransform);
        Assert.True(vm.CanExportSelectedItem);
        Assert.True(vm.EditSelectedTransformCommand.CanExecute(null));
        Assert.True(vm.ExportSelectedItemCommand.CanExecute(null));

        vm.EditSelectedTransformCommand.Execute(null);
        vm.ExportSelectedItemCommand.Execute(null);

        Assert.Same(meshItem, transformRequested);
        Assert.Same(meshItem, exportRequested);

        var colliderItem = new Scene3DRenderItem
        {
            Index = 1,
            MeshIndex = 1,
            Name = "BoxTrigger",
            GameObjectPathId = 55555L,
            SourceFileName = "CAB-scene0",
            IsCollider = true,
            IsTrigger = true
        };
        vm.SelectItem(colliderItem);

        // Colliders can still have their Transform/Active state edited, but Export Selected requires mesh geometry
        Assert.True(vm.CanEditSelectedTransform);
        Assert.False(vm.CanExportSelectedItem);

        vm.ClearSelectionCommand.Execute(null);
        Assert.False(vm.CanEditSelectedTransform);
        Assert.False(vm.CanExportSelectedItem);
    }

    [Fact]
    public void PreviewSessionViewModel_SurfaceVisibilityFlags_MatchActiveKind()
    {
        using var vm = new PreviewSessionViewModel();

        Assert.False(vm.IsMaterialSurfaceVisible);
        Assert.False(vm.IsTextureSurfaceVisible);
        Assert.False(vm.IsMesh3DSurfaceVisible);
        Assert.False(vm.IsMonoBehaviourSurfaceVisible);

        vm.ActiveKind = PreviewSurfaceKind.Texture;
        Assert.True(vm.IsTextureSurfaceVisible);
        Assert.False(vm.IsMesh3DSurfaceVisible);
        Assert.False(vm.IsMonoBehaviourSurfaceVisible);

        vm.ActiveKind = PreviewSurfaceKind.Mesh3D;
        Assert.False(vm.IsTextureSurfaceVisible);
        Assert.True(vm.IsMesh3DSurfaceVisible);

        vm.ActiveKind = PreviewSurfaceKind.MonoBehaviour;
        Assert.False(vm.IsMesh3DSurfaceVisible);
        Assert.True(vm.IsMonoBehaviourSurfaceVisible);
    }

    [Fact]
    public void UnifiedSingleAssetSceneBuilder_BuildFromReplacementSpec_ConvertsHandednessAndReversesWinding()
    {
        var spec = new MeshReplacementSpec
        {
            Name = "ReplacedTriangle",
            VertexCount = 3,
            Positions = new[]
            {
                1f, 0f, 0f,
                0f, 2f, 0f,
                0f, 0f, 3f
            },
            UV0 = new[]
            {
                0f, 0f,
                1f, 0.25f,
                0.5f, 1f
            },
            Indices = new uint[] { 0, 1, 2 },
            SubMeshes = new[]
            {
                new SubMeshReplacementSpec(0, 3, 0, 3, Vector3.Zero, Vector3.One)
            }
        };

        var snapshot = UnifiedSingleAssetSceneBuilder.BuildFromReplacementSpec(spec, "TestMesh");

        Assert.Equal("TestMesh", snapshot.SceneTitle);
        Assert.Single(snapshot.UniqueMeshes);
        Assert.Single(snapshot.Items);

        var geom = snapshot.UniqueMeshes[0].PreparedGeometry;
        Assert.NotNull(geom);
        Assert.True(geom!.IsValid);

        // X is negated from Unity LH to OpenGL RH (-1, 0, 0)
        Assert.Equal(-1f, geom.InterleavedPosNormUv[0], 4);
        Assert.Equal(0f, geom.InterleavedPosNormUv[1], 4);
        Assert.Equal(0f, geom.InterleavedPosNormUv[2], 4);
        // UV.y is flipped (1 - v)
        Assert.Equal(1f, geom.InterleavedPosNormUv[7], 4);
        // Winding is reversed (0, 2, 1)
        Assert.Equal(new[] { 0, 2, 1 }, geom.Indices);
    }

    [Fact]
    public void MainWindowAxaml_WiresAllDockedEditorPanelsAndScene3DActions()
    {
        string repoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", ".."));
        string axamlPath = Path.Combine(repoRoot, "AssetStudio.Avalonia", "MainWindow.axaml");
        string axaml = File.ReadAllText(axamlPath);

        Assert.Contains("x:Name=\"DockedMaterialEditorPanel\"", axaml, StringComparison.Ordinal);
        Assert.Contains("x:Name=\"DockedMonoBehaviourEditorPanel\"", axaml, StringComparison.Ordinal);
        Assert.Contains("x:Name=\"DockedTexture2DEditorPanel\"", axaml, StringComparison.Ordinal);
        Assert.Contains("x:Name=\"DockedMeshEditorPanel\"", axaml, StringComparison.Ordinal);
        Assert.Contains("x:Name=\"DockedTransformEditorPanel\"", axaml, StringComparison.Ordinal);
        Assert.Contains("Scene3DPreview.EditSelectedTransformCommand", axaml, StringComparison.Ordinal);
        Assert.Contains("Scene3DPreview.ExportSelectedItemCommand", axaml, StringComparison.Ordinal);
        Assert.Contains("x:Name=\"PreviewEditTextureLiveButton\"", axaml, StringComparison.Ordinal);
        Assert.Contains("x:Name=\"PreviewEditMeshLiveButton\"", axaml, StringComparison.Ordinal);
        Assert.Contains("x:Name=\"PreviewEditMonoBehaviourLiveButton\"", axaml, StringComparison.Ordinal);
        // Regression guard for Model Controls slider overlap fix
        Assert.DoesNotContain("x:Name=\"AvatarMeshDensitySlider\" Minimum=\"1\" Maximum=\"100\" Value=\"{Binding MeshPreview.MeshDensityPercent, Mode=TwoWay}\" TickFrequency=\"1\" Focusable=\"False\" Height=\"28\"", axaml, StringComparison.Ordinal);
    }
}

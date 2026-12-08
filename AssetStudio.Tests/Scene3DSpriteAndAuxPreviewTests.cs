using AssetStudio.Avalonia;
using AssetStudio.Avalonia.ViewModels;
using AssetStudio.Indexing;
using AssetStudio.Models;
using Xunit;

namespace AssetStudio.Tests;

public sealed class Scene3DSpriteAndAuxPreviewTests
{
    [Fact]
    public void IsSpriteFallbackRenderItem_MatchesUnlitDoubleSidedSpriteItemsOnly()
    {
        var spriteItem = new Scene3DRenderItem
        {
            Index = 0,
            MeshIndex = 0,
            MaterialName = "Sprite",
            MaterialSourceFileName = string.Empty,
            MaterialPathId = 0,
            IsUnlit = true,
            IsDoubleSided = true,
            AlphaMode = 2,
            PreserveAlpha = true
        };

        var meshItemWithMaterial = new Scene3DRenderItem
        {
            Index = 1,
            MeshIndex = 1,
            MaterialName = "LitMaterial",
            MaterialSourceFileName = "sharedassets0.assets",
            MaterialPathId = 42,
            IsUnlit = false,
            IsDoubleSided = false
        };

        var unassignedMeshItem = new Scene3DRenderItem
        {
            Index = 2,
            MeshIndex = 2,
            MaterialName = string.Empty,
            MaterialSourceFileName = string.Empty,
            MaterialPathId = 0,
            IsUnlit = false,
            IsDoubleSided = false
        };

        Assert.True(MainWindow.IsSpriteFallbackRenderItem(spriteItem));
        Assert.False(MainWindow.IsSpriteFallbackRenderItem(meshItemWithMaterial));
        Assert.False(MainWindow.IsSpriteFallbackRenderItem(unassignedMeshItem));
    }

    [Fact]
    public void CanPreview_AllowsScenesWhereAllReportedRenderersAreAuxiliary()
    {
        var particleOnlyScene = new Scene3DPreviewSnapshot
        {
            SceneTitle = "ParticleOnlyScene",
            SkippedAuxiliaryRendererCount = 1,
            Environment = new Scene3DEnvironmentInfo { HasRenderSettings = true }
        };

        var unresolvedMissingScene = new Scene3DPreviewSnapshot
        {
            SceneTitle = "MissingGeometryScene",
            SkippedAuxiliaryRendererCount = 0,
            UnassignedMeshRendererCount = 0
        };

        Assert.True(particleOnlyScene.CanPreview(entireScene: true, reportedRendererCount: 1));
        Assert.False(unresolvedMissingScene.CanPreview(entireScene: true, reportedRendererCount: 1));
        Assert.False(particleOnlyScene.CanPreview(entireScene: false, reportedRendererCount: 1));
    }

    [Fact]
    public void LoadSnapshot_AutoEnablesShowInactive_OnlyWhenAllSceneItemsAreInactive()
    {
        var inactiveOnlySnapshot = new Scene3DPreviewSnapshot
        {
            SceneTitle = "InactiveOnly",
            Items =
            [
                new Scene3DRenderItem { Index = 0, Name = "HiddenMesh", IsActive = false },
                new Scene3DRenderItem { Index = 1, Name = "HiddenSprite", IsActive = false }
            ]
        };

        var vmAllInactive = new Scene3DPreviewViewModel();
        Assert.False(vmAllInactive.ShowInactiveObjects);
        vmAllInactive.LoadSnapshot(inactiveOnlySnapshot);
        Assert.True(vmAllInactive.ShowInactiveObjects);

        var mixedSnapshot = new Scene3DPreviewSnapshot
        {
            SceneTitle = "MixedActive",
            Items =
            [
                new Scene3DRenderItem { Index = 0, Name = "ActiveMesh", IsActive = true },
                new Scene3DRenderItem { Index = 1, Name = "HiddenMesh", IsActive = false }
            ]
        };

        var vmMixed = new Scene3DPreviewViewModel();
        vmMixed.LoadSnapshot(mixedSnapshot);
        Assert.False(vmMixed.ShowInactiveObjects);
    }

    [Fact]
    public void BuildSceneCacheKey_DisambiguatesMultiBuildDescriptorsByOriginalPath()
    {
        var buildADescriptor = new LazySceneDescriptor
        {
            Name = "HubScene",
            ScenePath = "Assets/Scenes/HubScene.unity",
            SerializedFileName = "level2",
            OriginalPath = @"C:\Projects\MultiBuild\Main_Data\level2"
        };

        var buildBDescriptor = new LazySceneDescriptor
        {
            Name = "HubScene",
            ScenePath = "Assets/Scenes/HubScene.unity",
            SerializedFileName = "level2",
            OriginalPath = @"C:\Projects\MultiBuild\Addon_Data\level2"
        };

        var buildASlashVariant = new LazySceneDescriptor
        {
            Name = "HubScene",
            ScenePath = "Assets/Scenes/HubScene.unity",
            SerializedFileName = "level2",
            OriginalPath = "c:/projects/multibuild/main_data/level2"
        };

        string keyA = SQLiteProjectIndexCache.BuildSceneCacheKey(buildADescriptor);
        string keyB = SQLiteProjectIndexCache.BuildSceneCacheKey(buildBDescriptor);
        string keyAVariant = SQLiteProjectIndexCache.BuildSceneCacheKey(buildASlashVariant);

        Assert.NotEqual(keyA, keyB);
        Assert.Equal(keyA, keyAVariant);
    }
}

#nullable enable
using AssetStudio.Avalonia.Services.Scene3D;
using AssetStudio.Models;
using Xunit;

namespace AssetStudio.Tests;

public sealed class SceneHighlightBindingsTests
{
    private static Scene3DHighlightEffectInfo Effect(long owner) => new()
    {
        Source = new("level", owner + 100),
        Owner = new("level", owner),
        Targets = [new("level", 42)],
        CamerasLayerMask = 1u << 31,
        SubMeshMask = -1,
        Enabled = true,
        ActiveInHierarchy = true,
        Highlighted = true
    };

    [Fact]
    public void PreviewUsesAssetIdentityAndHonorsSubmeshAndCameraMasks()
    {
        var effect = Effect(42) with { SubMeshMask = 2, Highlighted = false };
        var bindings = new SceneHighlightBindings([effect]);
        Scene3DUniqueMesh[] meshes = [new() { FirstSubMesh = 0 }, new() { FirstSubMesh = 1 }];
        bindings.Bind(new() { Index = 0, SourceFileName = "other", GameObjectPathId = 42, MeshIndex = 1 }, meshes);
        bindings.Bind(new() { Index = 1, SourceFileName = "level", GameObjectPathId = 42, MeshIndex = 0 }, meshes);
        bindings.Bind(new() { Index = 2, SourceFileName = "level", GameObjectPathId = 42, MeshIndex = 1 }, meshes);
        bindings.Bind(new() { Index = 3, SourceFileName = "level", GameObjectPathId = 41, MeshIndex = 1 }, meshes);

        Assert.Null(bindings.Resolve(false, 31));
        Assert.Null(bindings.Resolve(true, 0));
        var preview = bindings.Resolve(true, 31);
        Assert.NotNull(preview);
        Assert.Equal(2, Assert.Single(preview).Key);
        Assert.Same(effect, preview[2]);
        Assert.Same(preview, bindings.Resolve(true, 31));
        Assert.Same(effect, Assert.Single(bindings.Resolve(true, null)!).Value);
        Assert.Null(bindings.Resolve(false, 31));
        Assert.False(effect.Highlighted);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void DirectComponentTakesPrecedenceOverGroupOnlyWhenEligible(bool directFirst)
    {
        var parent = Effect(1);
        var direct = Effect(42) with { Enabled = false, ActiveInHierarchy = false };
        var bindings = new SceneHighlightBindings(directFirst ? [direct, parent] : [parent, direct]);
        bindings.Bind(new() { Index = 6, SourceFileName = "level", GameObjectPathId = 42 }, []);
        Assert.Same(parent, bindings.Resolve(false, 31)![6]);
        Assert.Same(direct, bindings.Resolve(true, 31)![6]);
        Assert.Same(parent, bindings.Resolve(false, 31)![6]);
    }

    [Fact]
    public void PreviewCannotOverrideExplicitExclusions()
    {
        var bindings = new SceneHighlightBindings([Effect(1) with { Ignore = true }, Effect(42) with { CamerasLayerMask = 0 }]);
        bindings.Bind(new() { Index = 0, SourceFileName = "level", GameObjectPathId = 42 }, []);
        Assert.Null(bindings.Resolve(true, null));
        Assert.Null(bindings.Resolve(true, 31));
    }
}

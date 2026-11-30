#nullable enable
using System;
using System.IO;
using System.Numerics;
using AssetStudio.Avalonia;
using AssetStudio.Avalonia.Services;
using Xunit;

namespace AssetStudio.Tests;

using Matrix4x4 = System.Numerics.Matrix4x4;
using Vector3 = System.Numerics.Vector3;
using Vector4 = System.Numerics.Vector4;

public sealed class WireframeAndAvatarPbrTests
{
    [Fact]
    public void BuildTriangleEdgeLineIndices_HandlesNullEmptySingleMultiAndTrailingIndices()
    {
        Assert.Empty(MeshPreviewControl.BuildTriangleEdgeLineIndices(null));
        Assert.Empty(MeshPreviewControl.BuildTriangleEdgeLineIndices(Array.Empty<int>()));
        Assert.Empty(MeshPreviewControl.BuildTriangleEdgeLineIndices(new[] { 0 }));
        Assert.Empty(MeshPreviewControl.BuildTriangleEdgeLineIndices(new[] { 0, 1 }));

        var singleTri = MeshPreviewControl.BuildTriangleEdgeLineIndices(new[] { 3, 7, 11 });
        Assert.Equal(new[] { 3, 7, 7, 11, 11, 3 }, singleTri);

        var multiTri = MeshPreviewControl.BuildTriangleEdgeLineIndices(new[] { 0, 1, 2, 2, 3, 0, 4, 5, 6 });
        Assert.Equal(18, multiTri.Length);
        Assert.Equal(
            new[]
            {
                0, 1, 1, 2, 2, 0,
                2, 3, 3, 0, 0, 2,
                4, 5, 5, 6, 6, 4
            },
            multiTri);

        // Trailing 1 or 2 incomplete indices must be ignored safely
        var withTrailingOne = MeshPreviewControl.BuildTriangleEdgeLineIndices(new[] { 1, 2, 3, 99 });
        Assert.Equal(new[] { 1, 2, 2, 3, 3, 1 }, withTrailingOne);

        var withTrailingTwo = MeshPreviewControl.BuildTriangleEdgeLineIndices(new[] { 1, 2, 3, 4, 5, 6, 77, 88 });
        Assert.Equal(12, withTrailingTwo.Length);
        Assert.Equal(new[] { 1, 2, 2, 3, 3, 1, 4, 5, 5, 6, 6, 4 }, withTrailingTwo);
    }

    [Fact]
    public void LegacySingleSpherePbrShaderAndPass_AreRemovedAndReplacedByUnifiedAndSkinnedPbr()
    {
        var repoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", ".."));
        var openGlSrc = File.ReadAllText(Path.Combine(repoRoot, "AssetStudio.Avalonia", "MeshPreviewControl.OpenGL.cs"));
        var renderingSrc = File.ReadAllText(Path.Combine(repoRoot, "AssetStudio.Avalonia", "MeshPreviewControl.Rendering.cs"));
        var scene3DSrc = File.ReadAllText(Path.Combine(repoRoot, "AssetStudio.Avalonia", "MeshPreviewControl.Scene3D.cs"));

        // Regression guard against reintroducing obsolete duplicate sphere PBR shader
        Assert.DoesNotContain("pgmPbrID", openGlSrc, StringComparison.Ordinal);
        Assert.DoesNotContain("vsPbrSource", openGlSrc, StringComparison.Ordinal);
        Assert.DoesNotContain("fsPbrSource", openGlSrc, StringComparison.Ordinal);
        Assert.DoesNotContain("pgmPbrID", renderingSrc, StringComparison.Ordinal);
        Assert.DoesNotContain("RenderMaterialPbrSpherePass", renderingSrc, StringComparison.Ordinal);

        // Verify skinned PBR shader is wired and cleaned up on OpenGL deinit
        Assert.Contains("pgmSkinnedPbrID", openGlSrc, StringComparison.Ordinal);
        Assert.Contains("DeleteProgramIfCreated(ref pgmSkinnedPbrID);", openGlSrc, StringComparison.Ordinal);
        Assert.Contains("ApplySkinnedMeshPbrMetadata", renderingSrc, StringComparison.Ordinal);

        // Verify GLES wireframe EBO generation, Lines draw path, and GPU cleanup in Scene3D
        Assert.Contains("BuildTriangleEdgeLineIndices", scene3DSrc, StringComparison.Ordinal);
        Assert.Contains("PrimitiveType.Lines", scene3DSrc, StringComparison.Ordinal);
        Assert.Contains("WireframeEbo", scene3DSrc, StringComparison.Ordinal);
    }

    [Fact]
    public void SkinnedPbrFragmentShader_ExposesAllPbrNormalMaskEmissionToonDoubleSidedUniforms()
    {
        string fs = MeshPreviewControl.SkinnedPbrFragmentShaderSource;
        Assert.False(string.IsNullOrWhiteSpace(fs));

        Assert.Contains("uniform sampler2D uBaseMap;", fs);
        Assert.Contains("uniform sampler2D uNormalMap;", fs);
        Assert.Contains("uniform sampler2D uMaskMap;", fs);
        Assert.Contains("uniform sampler2D uEmissionMap;", fs);
        Assert.Contains("uniform vec4 uTint;", fs);
        Assert.Contains("uniform vec4 uUvScaleOffset;", fs);
        Assert.Contains("uniform float uMetallic;", fs);
        Assert.Contains("uniform float uRoughness;", fs);
        Assert.Contains("uniform float uAlphaCutoff;", fs);
        Assert.Contains("uniform int uIsUnlit;", fs);
        Assert.Contains("uniform int uAlphaMode;", fs);
        Assert.Contains("uniform vec3 uEmissionColor;", fs);
        Assert.Contains("uniform int uHasTexture;", fs);
        Assert.Contains("uniform int uAlphaTest;", fs);
        Assert.Contains("uniform float uHasNormalMap;", fs);
        Assert.Contains("uniform float uNormalScale;", fs);
        Assert.Contains("uniform float uHasMaskMap;", fs);
        Assert.Contains("uniform int uMaskPackingKind;", fs);
        Assert.Contains("uniform float uHasEmissionMap;", fs);
        Assert.Contains("uniform float uIsDoubleSided;", fs);
        Assert.Contains("uniform float uIsToon;", fs);
        Assert.Contains("uniform vec3 uCameraPos;", fs);
        Assert.Contains("dFdx(", fs);
        Assert.Contains("dFdy(", fs);
    }

    [Fact]
    public void MatchesSkinnedSurface_MatchesByPathIdSourceBasenameEmptySourceAndNameFallback()
    {
        var surface = new Scene3DResolvedSurface(
            BaseColor: Vector4.One,
            TextureAssetId: "tex#1",
            UvScaleOffset: new Vector4(1f, 1f, 0f, 0f),
            PreserveAlpha: false,
            MaterialName: "CharacterBody_Mat",
            MaterialSourceFileName: "CAB-character",
            MaterialPathId: 4242L);

        Assert.True(MeshPreviewControl.MatchesSkinnedSurface(
            surface,
            new MaterialLivePreviewOverride
            {
                MaterialSourceFileName = "Assets/Bundles/CAB-character",
                MaterialPathId = 4242L,
                MaterialName = "IgnoredWhenPathIdMatches"
            }));

        Assert.True(MeshPreviewControl.MatchesSkinnedSurface(
            surface,
            new MaterialLivePreviewOverride
            {
                MaterialSourceFileName = string.Empty,
                MaterialPathId = 4242L
            }));

        Assert.False(MeshPreviewControl.MatchesSkinnedSurface(
            surface,
            new MaterialLivePreviewOverride
            {
                MaterialSourceFileName = "CAB-other",
                MaterialPathId = 4242L
            }));

        Assert.False(MeshPreviewControl.MatchesSkinnedSurface(
            surface,
            new MaterialLivePreviewOverride
            {
                MaterialSourceFileName = "CAB-character",
                MaterialPathId = 9999L
            }));

        Assert.True(MeshPreviewControl.MatchesSkinnedSurface(
            surface,
            new MaterialLivePreviewOverride
            {
                MaterialPathId = 0,
                MaterialName = "characterbody_mat"
            }));

        Assert.False(MeshPreviewControl.MatchesSkinnedSurface(surface, null));
        Assert.False(MeshPreviewControl.MatchesSkinnedSurface(null, new MaterialLivePreviewOverride { MaterialName = "CharacterBody_Mat" }));
    }

    [Fact]
    public void Scene3DLiveTransformOverride_PreservesPropertiesMatchesItemAndUpdatesWorldBounds()
    {
        var translated = Matrix4x4.CreateScale(2f) * Matrix4x4.CreateTranslation(10f, -5f, 3f);
        var ov = new Scene3DLiveTransformOverride(
            SourceFileName: "Data/level0",
            GameObjectPathId: 12345L,
            WorldMatrix: translated,
            IsActive: false);

        Assert.Equal("Data/level0", ov.SourceFileName);
        Assert.Equal(12345L, ov.GameObjectPathId);
        Assert.Equal(translated, ov.WorldMatrix);
        Assert.False(ov.IsActive);

        var matchingItem = new Scene3DRenderItem
        {
            Index = 0,
            MeshIndex = 0,
            SourceFileName = "level0",
            GameObjectPathId = 12345L,
            WorldMatrix = Matrix4x4.Identity,
            WorldMin = new Vector3(-1f, -1f, -1f),
            WorldMax = new Vector3(1f, 1f, 1f),
            IsActive = true
        };

        var otherItem = new Scene3DRenderItem
        {
            Index = 1,
            MeshIndex = 0,
            SourceFileName = "level0",
            GameObjectPathId = 67890L,
            WorldMatrix = Matrix4x4.Identity,
            WorldMin = new Vector3(-1f, -1f, -1f),
            WorldMax = new Vector3(1f, 1f, 1f),
            IsActive = true
        };

        var snapshot = new Scene3DPreviewSnapshot
        {
            UniqueMeshes =
            [
                new Scene3DUniqueMesh
                {
                    MeshIndex = 0,
                    LocalMin = new Vector3(-1f, -1f, -1f),
                    LocalMax = new Vector3(1f, 1f, 1f)
                }
            ]
        };

        Assert.True(MeshPreviewControl.MatchesSceneItemTransformOverride(matchingItem, ov));
        Assert.False(MeshPreviewControl.MatchesSceneItemTransformOverride(otherItem, ov));

        MeshPreviewControl.ComputeEffectiveWorldBounds(
            matchingItem,
            snapshot,
            ov,
            out var effMatrix,
            out var effMin,
            out var effMax,
            out var effActive);

        Assert.Equal(translated, effMatrix);
        Assert.False(effActive);
        Assert.Equal(new Vector3(8f, -7f, 1f), effMin);
        Assert.Equal(new Vector3(12f, -3f, 5f), effMax);

        MeshPreviewControl.ComputeEffectiveWorldBounds(
            otherItem,
            snapshot,
            ov,
            out var otherMatrix,
            out var otherMin,
            out var otherMax,
            out var otherActive);

        Assert.Equal(Matrix4x4.Identity, otherMatrix);
        Assert.True(otherActive);
        Assert.Equal(otherItem.WorldMin, otherMin);
        Assert.Equal(otherItem.WorldMax, otherMax);
    }
}

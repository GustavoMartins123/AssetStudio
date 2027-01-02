#nullable enable
using System;
using System.Collections;
using System.Collections.Generic;
using System.Threading;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.Services.Vulkan;
using AssetStudio.Models;
using Xunit;
using NumericsMatrix4x4 = System.Numerics.Matrix4x4;
using NumericsVector3 = System.Numerics.Vector3;

namespace AssetStudio.Tests;

public sealed partial class SceneRendererVulkanMdiAndTranslatorTests
{
    [Fact]
    public void TransparentPermutationPreservesDrawIdentityAndEveryOrderingKey()
    {
        const int count = 257;
        var random = new Random(713);
        var items = new List<Scene3DShaderDraw>(count);
        var source = new int[count];
        var keys = new ShaderPreviewRenderer.SceneRenderer.TransparentOrder[count];
        for (int i = 0; i < count; i++)
        {
            source[i] = count - 1 - i;
            var draw = new Scene3DShaderDraw(i % 7, i % 3, i, NumericsMatrix4x4.Identity,
                i % 19 == 0 ? float.NaN : random.Next(5), SortingLayerOrder: i % 2,
                SortingOrder: i % 3, RendererPriority: i % 2, SortingFudge: i % 4);
            items.Add(draw);
            keys[i] = new(i, source[i], 3000 + draw.MaterialKey);
        }
        var expected = items.ToArray();
        Array.Sort(expected, (a, b) =>
        {
            int cmp = ShaderPreviewRenderer.SceneRenderer.CompareTransparentDraws(in a, 3000 + a.MaterialKey, in b, 3000 + b.MaterialKey);
            return cmp != 0 ? cmp : b.MeshKey.CompareTo(a.MeshKey);
        });
        for (int pass = 0; pass < 2; pass++)
        {
            ShaderPreviewRenderer.SceneRenderer.SortTransparentOrder(items, source, keys);
            Assert.Equal(expected, items);
            for (int i = 0; i < count; i++)
                Assert.Equal(count - 1 - items[i].MeshKey, source[i]);
        }
    }

    private sealed class IndexedDrawSource(Scene3DShaderDraw[] items, Action? reachedEnd = null)
        : IReadOnlyList<Scene3DShaderDraw>
    {
        public int Count => items.Length;
        internal int[] Reads { get; } = new int[items.Length];

        public Scene3DShaderDraw this[int index]
        {
            get
            {
                Reads[index]++;
                if (index == items.Length - 1) reachedEnd?.Invoke();
                return items[index];
            }
        }

        public IEnumerator<Scene3DShaderDraw> GetEnumerator() =>
            ((IEnumerable<Scene3DShaderDraw>)items).GetEnumerator();

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }

    [Fact]
    public void CameraRelativeFogMetadataDoesNotOverrideFallbackMeshTransforms()
    {
        const int width = 160, height = 120;
        var scene = BuildMultiMaterialFallbackScene(width, height, matCount: 2, submeshCount: 3, drawCount: 36);
        using var device = new VulkanPreviewDevice(GraphicsTestProfile.Software);
        using var renderer = new ShaderPreviewRenderer.SceneRenderer(device);
        var options = Scene3DShaderRenderOptions.UnifiedDefault with
        {
            EnableShadows = false, EnableSkybox = false, EnableFog = true,
            RequireCpuReadback = true, EnableGpuOcclusionCulling = false
        };
        byte[] Render(NumericsVector3 eye, long revision) =>
            renderer.Render(scene.Draws, scene.View, scene.Proj, eye, width, height, 0, CancellationToken.None,
                options, null, scene.Near, scene.Far, drawListRevision: revision).RgbaPixels.AsSpan().ToArray();

        scene.Upload(renderer);
        int index = scene.Draws.Length * 2 / 3;
        scene.Draws[index] = scene.Draws[index] with
        {
            HeightFog = new Scene3DHeightFog(new Scene3DAssetRef("scene", 17), 2999, NumericsMatrix4x4.Identity, [])
        };
        var original = Render(scene.Eye, 1);
        var offset = new NumericsVector3(0.32f, 0.12f, 0);
        var draw = scene.Draws[index];
        scene.Draws[index] = draw with
        {
            WorldUnity = draw.WorldUnity * NumericsMatrix4x4.CreateTranslation(offset),
            WorldCenterUnity = draw.WorldCenterUnity + offset
        };
        var movedEye = scene.Eye + offset;
        var moved = Render(movedEye, 2);
        Assert.Equal(UnifiedDrawListCacheMode.IncrementalUpdate, renderer.LastFrameUnifiedDrawListCacheMode);
        Assert.False(original.AsSpan().SequenceEqual(moved));
        renderer.ResetScene();
        scene.Upload(renderer);
        Assert.Equal(moved, Render(movedEye, 2));
    }

    [Fact]
    public void UnifiedSceneValidatesThePrefixOnceAndAppliesOnlyValidatedChanges()
    {
        const int width = 160, height = 120;
        var scene = BuildMultiMaterialFallbackScene(width, height, matCount: 2, submeshCount: 3, drawCount: 36);
        using var device = new VulkanPreviewDevice(GraphicsTestProfile.Software);
        using var renderer = new ShaderPreviewRenderer.SceneRenderer(device);
        var options = Scene3DShaderRenderOptions.UnifiedDefault with
        {
            EnableShadows = false, EnableSkybox = false, EnableFog = false,
            RequireCpuReadback = true, EnableGpuOcclusionCulling = false
        };
        byte[] Render(IReadOnlyList<Scene3DShaderDraw> draws, long revision, CancellationToken token = default) =>
            renderer.Render(draws, scene.View, scene.Proj, scene.Eye, width, height, 0, token,
                options, null, scene.Near, scene.Far, drawListRevision: revision).RgbaPixels.AsSpan().ToArray();

        scene.Upload(renderer);
        byte[] initial = Render(scene.Draws, 1);
        var moved = (Scene3DShaderDraw[])scene.Draws.Clone();
        int index = moved.Length * 2 / 3;
        var offset = new NumericsVector3(0.32f, 0.12f, 0);
        moved[index] = moved[index] with
        {
            WorldUnity = moved[index].WorldUnity * NumericsMatrix4x4.CreateTranslation(offset),
            WorldCenterUnity = moved[index].WorldCenterUnity + offset
        };
        moved[^1] = moved[^1] with { ViewDepth = moved[^1].ViewDepth + 1f };

        using var cancellation = new CancellationTokenSource();
        var interrupted = new IndexedDrawSource(moved, cancellation.Cancel);
        Assert.Throws<OperationCanceledException>(() => Render(interrupted, 2, cancellation.Token));
        Assert.Equal(0L, renderer.UnifiedIncrementalUpdateHits);
        Assert.Equal(initial, Render(scene.Draws, 1));
        Assert.Equal(UnifiedDrawListCacheMode.ExactCacheHit, renderer.LastFrameUnifiedDrawListCacheMode);

        var source = new IndexedDrawSource(moved);
        byte[] incremental = Render(source, 2);
        Assert.Equal(UnifiedDrawListCacheMode.IncrementalUpdate, renderer.LastFrameUnifiedDrawListCacheMode);
        Assert.False(initial.AsSpan().SequenceEqual(incremental));
        for (int i = 0; i < moved.Length; i++)
            Assert.Equal(i == index || i == moved.Length - 1 ? 2 : 1, source.Reads[i]);

        var list = new List<Scene3DShaderDraw>(scene.Draws);
        Assert.Equal(initial, Render(list, 3));
        Assert.Equal(UnifiedDrawListCacheMode.IncrementalUpdate, renderer.LastFrameUnifiedDrawListCacheMode);
        list[index] = moved[index];
        list[^1] = moved[^1] with { MaterialKey = 1 };
        Assert.NotEqual(moved[^1].MaterialKey, list[^1].MaterialKey);
        var rebuilt = Render(list, 4);
        Assert.Equal(UnifiedDrawListCacheMode.FullRebuild, renderer.LastFrameUnifiedDrawListCacheMode);
        Assert.Equal(1L, renderer.UnifiedIncrementalRejectionsNonTransformChange);
        renderer.ResetScene();
        scene.Upload(renderer);
        Assert.Equal(rebuilt, Render(list, 4));
        renderer.ResetScene();
        scene.Upload(renderer);
        Assert.Equal(incremental, Render(moved, 5));
        var equivalent = new IndexedDrawSource(moved);
        Assert.Equal(incremental, Render(equivalent, 6));
        Assert.Equal(incremental, Render(equivalent, 6));
        Assert.Equal(UnifiedDrawListCacheMode.ExactCacheHit, renderer.LastFrameUnifiedDrawListCacheMode);
        Assert.All(equivalent.Reads, reads => Assert.Equal(1, reads));
    }
}

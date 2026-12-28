#nullable enable
using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using AssetStudio;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.Services.Pipelines;
using AssetStudio.Avalonia.Services.Scene3D;
using AssetStudio.Avalonia.Services.VisualComparison;
using AssetStudio.Models;
using Xunit;
using NumMat4 = System.Numerics.Matrix4x4;
using NumVec2 = System.Numerics.Vector2;
using NumVec3 = System.Numerics.Vector3;
using NumVec4 = System.Numerics.Vector4;

namespace AssetStudio.Tests;

[Collection("ProjectCloseMemoryRelease")]
public sealed class TransparencyAndRenderStateFidelityTests
{
    private readonly record struct BackendChoice(ShaderPreviewBackendKind Kind, bool ForceSoftware);

    private static BackendChoice[] GetRequiredBackends()
    {
        var choices = new List<BackendChoice>(3);
        if (OperatingSystem.IsWindows())
        {
            Assert.True(
                Scene3DVisualCaptureService.IsBackendAvailable(ShaderPreviewBackendKind.Direct3D11),
                "Direct3D11 backend must be available on Windows.");
            choices.Add(new(ShaderPreviewBackendKind.Direct3D11, false));
        }

        if (Scene3DVisualCaptureService.IsBackendAvailable(ShaderPreviewBackendKind.Vulkan, forceSoftware: false))
        {
            choices.Add(new(ShaderPreviewBackendKind.Vulkan, false));
        }
        else if (Scene3DVisualCaptureService.IsBackendAvailable(ShaderPreviewBackendKind.Vulkan, forceSoftware: true))
        {
            choices.Add(new(ShaderPreviewBackendKind.Vulkan, true));
        }
        else
        {
            Assert.Fail("Vulkan backend must be available (hardware or software).");
        }

        if (Scene3DVisualCaptureService.IsBackendAvailable(ShaderPreviewBackendKind.OpenGL, forceSoftware: false))
        {
            choices.Add(new(ShaderPreviewBackendKind.OpenGL, false));
        }
        else if (Scene3DVisualCaptureService.IsBackendAvailable(ShaderPreviewBackendKind.OpenGL, forceSoftware: true))
        {
            choices.Add(new(ShaderPreviewBackendKind.OpenGL, true));
        }
        else
        {
            Assert.Fail("OpenGL backend must be available (hardware or software).");
        }

        return choices.ToArray();
    }

    private static byte[] ReadEmbeddedDxbc(string resourceName)
    {
        using var stream = typeof(SceneRendererBuiltinShaders).Assembly.GetManifestResourceStream(resourceName)
            ?? throw new InvalidDataException($"Missing embedded DXBC resource '{resourceName}'.");
        byte[] bytes = new byte[checked((int)stream.Length)];
        stream.ReadExactly(bytes);
        return bytes;
    }

    [Fact]
    public void TagManagerSortingLayerRegistry_ParsesTypeTreeAndStrippedBinaryAcrossUnityVersions()
    {
        using var manager = new AssetsManager();

        byte[] typeTreePayload = BuildTagManagerTypeTreePayload(
            [("Background", 111u, true), ("Default", 0u, false), ("Foreground", 222u, false)]);
        var ttFile = CreateSyntheticFile(manager, "globalgamemanagers.assets", [2022, 3, 20, 1], BuildTarget.StandaloneWindows64);
        var ttInfo = RegisterRawObject(ttFile, 7801L, ClassIDType.TagManager, typeTreePayload, BuildTagManagerTypeTree(useUserIdFallback: false));
        var ttRegistry = SceneSortingLayerRegistry.Parse(ttFile, ttInfo);
        Assert.Equal(3, ttRegistry.Count);
        Assert.Equal(1, ttRegistry.DefaultLayerOrder);
        Assert.Equal(0, ttRegistry.ResolveLayerOrder(111u));
        Assert.Equal(1, ttRegistry.ResolveLayerOrder(0u));
        Assert.Equal(2, ttRegistry.ResolveLayerOrder(222u));
        Assert.True(ttRegistry.TryGetLayer(111u, out var bgEntry) && bgEntry.Locked && bgEntry.Name == "Background");
        Assert.True(ttRegistry.TryGetLayerByName("foreground", out var fgEntry) && fgEntry.UniqueId == 222u);
        Assert.Equal(1, ttRegistry.ResolveLayerOrder(999999u));
        Assert.Equal(2, ttRegistry.ResolveLayerOrder(999999u, legacySortingLayerIndex: 2));

        byte[] legacyUserIdPayload = BuildTagManagerTypeTreePayload(
            [("Default", 0u, false), ("Actors", 555u, false)]);
        var userIdFile = CreateSyntheticFile(manager, "legacy_userid.assets", [4, 3, 0, 1], BuildTarget.StandaloneWindows64);
        var userIdInfo = RegisterRawObject(userIdFile, 7802L, ClassIDType.TagManager, legacyUserIdPayload, BuildTagManagerTypeTree(useUserIdFallback: true));
        var userIdRegistry = SceneSortingLayerRegistry.Parse(userIdFile, userIdInfo);
        Assert.Equal(2, userIdRegistry.Count);
        Assert.Equal(1, userIdRegistry.ResolveOrderById(555u));

        foreach (var version in new[] { new[] { 4, 3, 0, 1 }, new[] { 5, 6, 0, 1 }, new[] { 2022, 3, 20, 1 }, new[] { 6000, 0, 30, 1 } })
        {
            byte[] stripped = BuildStrippedTagManagerBytes(
                version,
                includeNoTargetPrefix: false,
                [("Default", 0u, false), ("MidLayer", 3001u, true), ("TopLayer", 3002u, false)]);
            var sf = CreateSyntheticFile(manager, $"tag_{version[0]}.assets", version, BuildTarget.StandaloneWindows64);
            var info = RegisterRawObject(sf, 7810L + version[0], ClassIDType.TagManager, stripped, typeTree: null);
            var reg = SceneSortingLayerRegistry.Parse(sf, info);
            Assert.Equal(3, reg.Count);
            Assert.Equal(0, reg.ResolveOrderById(0u));
            Assert.Equal(1, reg.ResolveOrderById(3001u));
            Assert.Equal(2, reg.ResolveOrderById(3002u));
            Assert.True(reg.TryGetLayer(3001u, out var mid) && mid.Name == "MidLayer" && mid.Locked);
        }

        byte[] noTargetBytes = BuildStrippedTagManagerBytes(
            [6000, 0, 30, 1],
            includeNoTargetPrefix: true,
            [("Default", 0u, false), ("Hud", 4001u, false)]);
        var noTargetFile = CreateSyntheticFile(manager, "notarget.assets", [6000, 0, 30, 1], BuildTarget.NoTarget);
        var noTargetInfo = RegisterRawObject(noTargetFile, 7850L, ClassIDType.TagManager, noTargetBytes, typeTree: null);
        var noTargetReg = SceneSortingLayerRegistry.Parse(noTargetFile, noTargetInfo);
        Assert.Equal(2, noTargetReg.Count);
        Assert.Equal(1, noTargetReg.ResolveOrderById(4001u));

        var defaultOnlyFile = CreateSyntheticFile(manager, "default_only.assets", [2022, 3, 20, 1], BuildTarget.StandaloneWindows64);
        RegisterRawObject(
            defaultOnlyFile,
            7860L,
            ClassIDType.TagManager,
            BuildStrippedTagManagerBytes([2022, 3, 20, 1], includeNoTargetPrefix: false, [("Default", 0u, false)]),
            typeTree: null);

        var customFile = CreateSyntheticFile(manager, "globalgamemanagers", [2022, 3, 20, 1], BuildTarget.StandaloneWindows64);
        RegisterRawObject(
            customFile,
            7861L,
            ClassIDType.TagManager,
            BuildStrippedTagManagerBytes(
                [2022, 3, 20, 1],
                includeNoTargetPrefix: false,
                [("Back", 10u, false), ("Default", 0u, false), ("Overlay", 20u, false)]),
            typeTree: null);

        var loaded = SceneSortingLayerRegistry.LoadFromSerializedFiles([defaultOnlyFile, customFile]);
        Assert.Equal(3, loaded.Count);
        Assert.Equal(0, loaded.ResolveOrderById(10u));
        Assert.Equal(1, loaded.ResolveOrderById(0u));
        Assert.Equal(2, loaded.ResolveOrderById(20u));
    }

    [Fact]
    public void CompareTransparentDraws_RespectsFullPriorityOrder_AndFormsStrictWeakOrderingWithNonFiniteValues()
    {
        static Scene3DShaderDraw Draw(
            int itemIndex,
            int layerOrder = 0,
            int sortingOrder = 0,
            int priority = 0,
            float depth = 10f,
            float fudge = 0f) =>
            new(itemIndex, 1, 1, NumMat4.Identity, depth, IsFallbackPbr: true,
                SortingLayerOrder: layerOrder, SortingOrder: sortingOrder, RendererPriority: priority, SortingFudge: fudge);

        Assert.True(D3D11ShaderPreviewRenderer.SceneRenderer.CompareTransparentDraws(
            Draw(0, layerOrder: 0, sortingOrder: 99, priority: 99, depth: 1f), 4000,
            Draw(1, layerOrder: 1, sortingOrder: -99, priority: -99, depth: 999f), 2500) < 0);

        Assert.True(D3D11ShaderPreviewRenderer.SceneRenderer.CompareTransparentDraws(
            Draw(0, sortingOrder: 1, priority: 99, depth: 1f), 4000,
            Draw(1, sortingOrder: 2, priority: -99, depth: 999f), 2500) < 0);

        Assert.True(D3D11ShaderPreviewRenderer.SceneRenderer.CompareTransparentDraws(
            Draw(0, priority: 99, depth: 1f), 3000,
            Draw(1, priority: -99, depth: 999f), 3001) < 0);

        Assert.True(D3D11ShaderPreviewRenderer.SceneRenderer.CompareTransparentDraws(
            Draw(0, priority: 1, depth: 1f), 3000,
            Draw(1, priority: 2, depth: 999f), 3000) < 0);

        Assert.True(D3D11ShaderPreviewRenderer.SceneRenderer.CompareTransparentDraws(
            Draw(0, depth: 10f, fudge: 5f), 3000,
            Draw(1, depth: 12f, fudge: 0f), 3000) < 0);

        Assert.True(D3D11ShaderPreviewRenderer.SceneRenderer.CompareTransparentDraws(
            Draw(2, depth: 10f), 3000,
            Draw(5, depth: 10f), 3000) < 0);

        Assert.True(D3D11ShaderPreviewRenderer.SceneRenderer.CompareTransparentDraws(
            Draw(0, depth: 100f), 3000,
            Draw(1, depth: float.NaN), 3000) < 0);
        Assert.True(D3D11ShaderPreviewRenderer.SceneRenderer.CompareTransparentDraws(
            Draw(0, depth: -100f), 3000,
            Draw(1, depth: float.PositiveInfinity), 3000) < 0);
        Assert.True(D3D11ShaderPreviewRenderer.SceneRenderer.CompareTransparentDraws(
            Draw(0, depth: 0f), 3000,
            Draw(1, depth: float.NegativeInfinity), 3000) < 0);

        var samples = new List<(Scene3DShaderDraw Draw, int Queue)>
        {
            (Draw(0, 0, 0, 0, float.NaN), 3000),
            (Draw(1, 0, 0, 0, float.PositiveInfinity), 3000),
            (Draw(2, 0, 0, 0, float.NegativeInfinity), 3000),
            (Draw(3, 0, 0, 0, 10f, float.NaN), 3000),
            (Draw(4, 0, 0, 0, float.MaxValue, float.MaxValue), 3000),
            (Draw(5, 0, 0, 0, 25f, -5f), 3000),
            (Draw(6, 0, 0, 0, 20f, 0f), 3000),
            (Draw(7, 0, 0, 0, 20f, 0f), 3000),
            (Draw(8, 0, 0, 1, 5f), 3000),
            (Draw(9, 0, 0, 0, 1f), 3001),
            (Draw(10, 0, 1, 0, 1f), 2999),
            (Draw(11, 1, -5, -5, 1f), 2500),
            (Draw(12, 0, 0, 0, float.NaN, 1f), 3000),
            (Draw(13, 0, 0, 0, -5f, 0f), 3000)
        };

        for (int i = 0; i < samples.Count; i++)
        {
            var si = samples[i];
            Assert.Equal(0, D3D11ShaderPreviewRenderer.SceneRenderer.CompareTransparentDraws(
                in si.Draw, si.Queue, in si.Draw, si.Queue));
            for (int j = 0; j < samples.Count; j++)
            {
                var sj = samples[j];
                int ij = Math.Sign(D3D11ShaderPreviewRenderer.SceneRenderer.CompareTransparentDraws(
                    in si.Draw, si.Queue, in sj.Draw, sj.Queue));
                int ji = Math.Sign(D3D11ShaderPreviewRenderer.SceneRenderer.CompareTransparentDraws(
                    in sj.Draw, sj.Queue, in si.Draw, si.Queue));
                Assert.Equal(-ji, ij);
                for (int k = 0; k < samples.Count; k++)
                {
                    var sk = samples[k];
                    int jk = Math.Sign(D3D11ShaderPreviewRenderer.SceneRenderer.CompareTransparentDraws(
                        in sj.Draw, sj.Queue, in sk.Draw, sk.Queue));
                    int ik = Math.Sign(D3D11ShaderPreviewRenderer.SceneRenderer.CompareTransparentDraws(
                        in si.Draw, si.Queue, in sk.Draw, sk.Queue));
                    if (ij < 0 && jk < 0)
                    {
                        Assert.True(ik < 0);
                    }
                    else if (ij == 0 && jk == 0)
                    {
                        Assert.Equal(0, ik);
                    }
                }
            }
        }

        var large = new List<(Scene3DShaderDraw Draw, int Queue)>(128);
        var rng = new Random(42);
        float[] specialDepths = [float.NaN, float.PositiveInfinity, float.NegativeInfinity, float.MaxValue, -10f, 0f, 10f, 50f];
        for (int i = 0; i < 128; i++)
        {
            float d = i % 3 == 0 ? specialDepths[i % specialDepths.Length] : (float)(rng.NextDouble() * 100.0 - 20.0);
            float f = i % 7 == 0 ? float.NaN : (float)(rng.NextDouble() * 10.0 - 5.0);
            large.Add((Draw(i, rng.Next(0, 3), rng.Next(-1, 2), rng.Next(-1, 2), d, f), 3000 + rng.Next(0, 2)));
        }
        large.Sort(static (a, b) =>
            D3D11ShaderPreviewRenderer.SceneRenderer.CompareTransparentDraws(in a.Draw, a.Queue, in b.Draw, b.Queue));
        for (int i = 1; i < large.Count; i++)
        {
            var prev = large[i - 1];
            var curr = large[i];
            Assert.True(D3D11ShaderPreviewRenderer.SceneRenderer.CompareTransparentDraws(
                in prev.Draw, prev.Queue, in curr.Draw, curr.Queue) <= 0);
        }
    }

    [Fact]
    public void LegacyShaderLab_ParsesPerRenderTargetBlendOpsColorMaskZClip_AndRejectsInvalidTargetIndex()
    {
        const string shaderText = """
            Shader "Synthetic/StateCoverage" {
                SubShader {
                    Tags { "Queue" = "Transparent" }
                    Pass {
                        ZClip Off
                        Blend SrcAlpha OneMinusSrcAlpha, One Zero
                        Blend 1 Off
                        Blend 2 One One, Zero One
                        BlendOp 2 Max, Min
                        ColorMask rg
                        ColorMask r 1
                        ColorMask 10 2
                    }
                }
            }
            """;

        var parsed = LegacyShaderLab.Parse(shaderText);
        var state = LegacyShaderLab.EvaluateState(
            parsed.SubShaders[0].RenderState,
            parsed.SubShaders[0].Passes[0].RenderState,
            new Dictionary<string, NumVec4>(StringComparer.Ordinal));

        Assert.False(state.ZClip);
        Assert.True(state.Blend);
        Assert.True(state.HasExplicitSeparateAlphaBlend);
        Assert.Equal(ShaderPreviewBlend.SrcAlpha, state.Source);
        Assert.Equal(ShaderPreviewBlend.OneMinusSrcAlpha, state.Destination);
        Assert.Equal(ShaderPreviewBlend.One, state.SourceAlpha);
        Assert.Equal(ShaderPreviewBlend.Zero, state.DestinationAlpha);
        Assert.Equal((byte)3, state.ColorMask);

        Assert.NotNull(state.ColorTargetBlends);
        Assert.Equal(3, state.ColorTargetBlends!.Count);
        Assert.True(state.ColorTargetBlends[0].Blend);
        Assert.False(state.ColorTargetBlends[1].Blend);
        Assert.Equal((byte)1, state.ColorTargetBlends[1].ColorMask);
        Assert.True(state.ColorTargetBlends[2].Blend);
        Assert.Equal(ShaderPreviewBlend.One, state.ColorTargetBlends[2].Source);
        Assert.Equal(ShaderPreviewBlend.One, state.ColorTargetBlends[2].Destination);
        Assert.Equal(ShaderPreviewBlend.Zero, state.ColorTargetBlends[2].SourceAlpha);
        Assert.Equal(ShaderPreviewBlend.One, state.ColorTargetBlends[2].DestinationAlpha);
        Assert.Equal(ShaderPreviewBlendOp.Max, state.ColorTargetBlends[2].Operation);
        Assert.Equal(ShaderPreviewBlendOp.Min, state.ColorTargetBlends[2].AlphaOperation);
        Assert.Equal((byte)5, state.ColorTargetBlends[2].ColorMask);

        var emptyProps = new Dictionary<string, NumVec4>(StringComparer.Ordinal);
        Assert.Throws<NotSupportedException>(() => LegacyShaderLab.EvaluateState("", "Blend 8 One One", emptyProps));
        Assert.Throws<NotSupportedException>(() => LegacyShaderLab.EvaluateState("", "BlendOp 8 Add", emptyProps));
        Assert.Throws<NotSupportedException>(() => LegacyShaderLab.EvaluateState("", "ColorMask R 8", emptyProps));
    }

    [Fact]
    public void AdjustTransparentOverlayBlend_PreservesExplicitSeparateAlpha_SynthesizesOverlayAlpha_AndSyncsMrt0()
    {
        var explicitAlpha = new ShaderPreviewState
        {
            Blend = true,
            Source = ShaderPreviewBlend.SrcAlpha,
            Destination = ShaderPreviewBlend.OneMinusSrcAlpha,
            SourceAlpha = ShaderPreviewBlend.One,
            DestinationAlpha = ShaderPreviewBlend.Zero,
            Operation = ShaderPreviewBlendOp.Add,
            AlphaOperation = ShaderPreviewBlendOp.Add,
            HasExplicitSeparateAlphaBlend = true
        };
        var preservedExplicit = D3D11ShaderPreviewRenderer.AdjustTransparentOverlayBlend(explicitAlpha);
        Assert.Equal(ShaderPreviewBlend.One, preservedExplicit.SourceAlpha);
        Assert.Equal(ShaderPreviewBlend.Zero, preservedExplicit.DestinationAlpha);

        var inferredExplicit = explicitAlpha with
        {
            SourceAlpha = ShaderPreviewBlend.Zero,
            DestinationAlpha = ShaderPreviewBlend.One,
            HasExplicitSeparateAlphaBlend = false
        };
        var preservedInferred = D3D11ShaderPreviewRenderer.AdjustTransparentOverlayBlend(inferredExplicit);
        Assert.Equal(ShaderPreviewBlend.Zero, preservedInferred.SourceAlpha);
        Assert.Equal(ShaderPreviewBlend.One, preservedInferred.DestinationAlpha);

        var nonExplicitAlphaWithMrt = new ShaderPreviewState
        {
            Blend = true,
            Source = ShaderPreviewBlend.SrcAlpha,
            Destination = ShaderPreviewBlend.OneMinusSrcAlpha,
            SourceAlpha = ShaderPreviewBlend.One,
            DestinationAlpha = ShaderPreviewBlend.Zero,
            Operation = ShaderPreviewBlendOp.Add,
            AlphaOperation = ShaderPreviewBlendOp.Add,
            HasExplicitSeparateAlphaBlend = false,
            ColorTargetBlends =
            [
                new PreviewRenderTargetBlendDesc(true, ShaderPreviewBlend.SrcAlpha, ShaderPreviewBlend.OneMinusSrcAlpha,
                    ShaderPreviewBlend.One, ShaderPreviewBlend.Zero, ShaderPreviewBlendOp.Add, ShaderPreviewBlendOp.Add, 15),
                new PreviewRenderTargetBlendDesc(true, ShaderPreviewBlend.One, ShaderPreviewBlend.One,
                    ShaderPreviewBlend.Zero, ShaderPreviewBlend.One, ShaderPreviewBlendOp.Add, ShaderPreviewBlendOp.Add, 15)
            ]
        };
        var adjusted = D3D11ShaderPreviewRenderer.AdjustTransparentOverlayBlend(nonExplicitAlphaWithMrt);
        Assert.Equal(ShaderPreviewBlend.One, adjusted.SourceAlpha);
        Assert.Equal(ShaderPreviewBlend.OneMinusSrcAlpha, adjusted.DestinationAlpha);
        Assert.NotNull(adjusted.ColorTargetBlends);
        Assert.Equal(ShaderPreviewBlend.One, adjusted.ColorTargetBlends![0].SourceAlpha);
        Assert.Equal(ShaderPreviewBlend.OneMinusSrcAlpha, adjusted.ColorTargetBlends[0].DestinationAlpha);
        Assert.Equal(ShaderPreviewBlend.Zero, adjusted.ColorTargetBlends[1].SourceAlpha);
        Assert.Equal(ShaderPreviewBlend.One, adjusted.ColorTargetBlends[1].DestinationAlpha);

        var additiveAdjusted = D3D11ShaderPreviewRenderer.AdjustTransparentOverlayBlend(new ShaderPreviewState
        {
            Blend = true,
            Source = ShaderPreviewBlend.SrcAlpha,
            Destination = ShaderPreviewBlend.One,
            SourceAlpha = ShaderPreviewBlend.One,
            DestinationAlpha = ShaderPreviewBlend.Zero
        });
        Assert.Equal(ShaderPreviewBlend.Zero, additiveAdjusted.SourceAlpha);
        Assert.Equal(ShaderPreviewBlend.One, additiveAdjusted.DestinationAlpha);

        var multiplyAdjusted = D3D11ShaderPreviewRenderer.AdjustTransparentOverlayBlend(new ShaderPreviewState
        {
            Blend = true,
            Source = ShaderPreviewBlend.DstColor,
            Destination = ShaderPreviewBlend.Zero,
            SourceAlpha = ShaderPreviewBlend.One,
            DestinationAlpha = ShaderPreviewBlend.Zero
        });
        Assert.Equal(ShaderPreviewBlend.One, multiplyAdjusted.SourceAlpha);
        Assert.Equal(ShaderPreviewBlend.OneMinusSrcAlpha, multiplyAdjusted.DestinationAlpha);

        static SerializedShaderFloatValue Val(float v) => new() { val = v, name = "<noninit>" };
        var serializedState = new SerializedShaderState
        {
            rtSeparateBlend = true,
            rtBlend =
            [
                new SerializedShaderRTBlendState
                {
                    srcBlend = Val(5f),
                    destBlend = Val(10f),
                    srcBlendAlpha = Val(1f),
                    destBlendAlpha = Val(0f),
                    blendOp = Val(0f),
                    blendOpAlpha = Val(0f),
                    colMask = Val(15f)
                },
                new SerializedShaderRTBlendState
                {
                    srcBlend = Val(1f),
                    destBlend = Val(1f),
                    srcBlendAlpha = Val(0f),
                    destBlendAlpha = Val(1f),
                    blendOp = Val(0f),
                    blendOpAlpha = Val(0f),
                    colMask = Val(15f)
                }
            ],
            stencilRef = Val(0f),
            stencilReadMask = Val(255f),
            stencilWriteMask = Val(255f),
            stencilOp = new SerializedStencilOp { comp = Val(8f), pass = Val(0f), fail = Val(0f), zFail = Val(0f) },
            stencilOpFront = new SerializedStencilOp { comp = Val(8f), pass = Val(0f), fail = Val(0f), zFail = Val(0f) },
            stencilOpBack = new SerializedStencilOp { comp = Val(8f), pass = Val(0f), fail = Val(0f), zFail = Val(0f) },
            culling = Val(2f),
            zTest = Val(4f),
            zWrite = Val(0f),
            zClip = Val(0f),
            offsetFactor = Val(0f),
            offsetUnits = Val(0f),
            alphaToMask = Val(0f)
        };
        var readState = SerializedShaderPreviewState.ReadPassState(serializedState, new Dictionary<string, NumVec4>(), colorTargetCount: 2);
        Assert.True(readState.HasExplicitSeparateAlphaBlend);
        Assert.False(readState.ZClip);
        Assert.NotNull(readState.ColorTargetBlends);
        Assert.Equal(2, readState.ColorTargetBlends!.Count);
        Assert.Equal(ShaderPreviewBlend.One, readState.ColorTargetBlends[0].SourceAlpha);
        Assert.Equal(ShaderPreviewBlend.Zero, readState.ColorTargetBlends[0].DestinationAlpha);
    }

    [Fact]
    public void UrpRenderObjectsStencil_StrippedBinary_NeedsD3D11DepthStencil_AndFallbackPbrState_AreFaithful()
    {
        var applyOverrideMethod = typeof(D3D11ShaderPreviewRenderer.SceneRenderer).GetMethod(
            "ApplyRenderObjectsStateOverrides",
            BindingFlags.NonPublic | BindingFlags.Static,
            null,
            [
                typeof(ShaderPreviewState),
                typeof(Scene3DRendererFeatureDescriptor),
                typeof(int), typeof(int), typeof(int), typeof(int),
                typeof(byte), typeof(byte)
            ],
            null);
        Assert.NotNull(applyOverrideMethod);

        var featureDesc = new Scene3DRendererFeatureDescriptor(
            Name: "StencilMaskFeature",
            ClassName: "UnityEngine.Rendering.Universal.RenderObjects",
            AssemblyName: "Unity.RenderPipelines.Universal.Runtime",
            Kind: Scene3DUrpFeatureKind.RenderObjects,
            IsActive: true,
            RenderPassEvent: 300,
            OrderIndex: 0,
            SupportKind: Scene3DRendererFeatureSupportKind.Supported,
            Detail: "Test",
            OverrideDepthState: true,
            WriteDepth: false,
            DepthCompareFunction: 7,
            OverrideStencil: true,
            StencilRef: 11,
            StencilCompareFunction: 3,
            StencilPassOp: 2,
            StencilFailOp: 1,
            StencilZFailOp: 4,
            StencilReadMask: 0x3F,
            StencilWriteMask: 0x0F);

        var overridden = Assert.IsType<ShaderPreviewState>(applyOverrideMethod!.Invoke(
            null,
            [
                new ShaderPreviewState(),
                featureDesc,
                featureDesc.StencilCompareFunction,
                featureDesc.StencilPassOp,
                featureDesc.StencilFailOp,
                featureDesc.StencilZFailOp,
                featureDesc.StencilReadMask,
                featureDesc.StencilWriteMask
            ]));
        Assert.False(overridden.ZWrite);
        Assert.Equal(ShaderPreviewDepth.GEqual, overridden.ZTest);
        Assert.NotNull(overridden.Stencil);
        Assert.Equal((byte)11, overridden.Stencil!.Reference);
        Assert.Equal((byte)0x3F, overridden.Stencil.ReadMask);
        Assert.Equal((byte)0x0F, overridden.Stencil.WriteMask);
        Assert.Equal(ShaderPreviewDepth.Equal, overridden.Stencil.Front.Function);
        Assert.Equal(ShaderPreviewStencilOp.Replace, overridden.Stencil.Front.Pass);
        Assert.Equal(ShaderPreviewStencilOp.Zero, overridden.Stencil.Front.Fail);
        Assert.Equal(ShaderPreviewStencilOp.DecrSat, overridden.Stencil.Front.DepthFail);

        using var manager = new AssetsManager();
        var sf = CreateSyntheticFile(manager, "urp_render_objects.assets", [2022, 3, 20, 1], BuildTarget.StandaloneWindows64);
        var script = CreateSyntheticMonoScript(sf, 100L, "RenderObjects", "UnityEngine.Rendering.Universal", "Unity.RenderPipelines.Universal.Runtime");
        byte[] roBytes = BuildStrippedUrpRenderObjectsPayload(
            goPathId: 0L,
            scriptPathId: script.m_PathID,
            name: "MaskObjects",
            active: true,
            passEvent: 300,
            queueType: 0,
            layerMask: 0xFFu,
            overrideDepth: true,
            depthFunc: 3,
            writeDepth: false,
            overrideStencil: true,
            stencilRef: 7,
            stencilComp: 3,
            stencilPass: 2,
            stencilFail: 1,
            stencilZFail: 4,
            camOverride: 0,
            camRestore: 1);
        var roInfo = RegisterRawObject(sf, 200L, ClassIDType.MonoBehaviour, roBytes, typeTree: null);
        var roBehaviour = new MonoBehaviour(new ObjectReader(sf.reader, sf, roInfo));
        sf.AddObject(roBehaviour);

        using var camReader = new SceneCameraReader(null, manager.TypeTreeStore, CancellationToken.None);
        var readFeatureMethod = typeof(SceneCameraReader).GetMethod(
            "ReadUrpRenderObjectsFeature",
            BindingFlags.NonPublic | BindingFlags.Instance);
        Assert.NotNull(readFeatureMethod);

        var parsedFeature = Assert.IsType<Scene3DRendererFeatureDescriptor>(readFeatureMethod!.Invoke(
            camReader,
            [roBehaviour, script, 0, "MaskObjects", "UnityEngine.Rendering.Universal.RenderObjects", script.m_AssemblyName]));
        Assert.True(parsedFeature.OverrideDepthState);
        Assert.False(parsedFeature.WriteDepth);
        Assert.Equal(3, parsedFeature.DepthCompareFunction);
        Assert.True(parsedFeature.OverrideStencil);
        Assert.Equal(7, parsedFeature.StencilRef);
        Assert.Equal(3, parsedFeature.StencilCompareFunction);
        Assert.Equal(2, parsedFeature.StencilPassOp);
        Assert.Equal(1, parsedFeature.StencilFailOp);
        Assert.Equal(4, parsedFeature.StencilZFailOp);
        Assert.Equal((byte)255, parsedFeature.StencilReadMask);
        Assert.Equal((byte)255, parsedFeature.StencilWriteMask);

        var backends = GetRequiredBackends();
        using var device = Scene3DVisualCaptureService.CreateHeadlessDevice(backends[0].Kind, backends[0].ForceSoftware);
        using var renderer = new D3D11ShaderPreviewRenderer.SceneRenderer(device);

        var needsStencilMethod = typeof(D3D11ShaderPreviewRenderer.SceneRenderer).GetMethod(
            "NeedsD3D11DepthStencil",
            BindingFlags.NonPublic | BindingFlags.Instance);
        var frameContextField = typeof(D3D11ShaderPreviewRenderer.SceneRenderer).GetField(
            "_frameContext",
            BindingFlags.NonPublic | BindingFlags.Instance);
        Assert.NotNull(needsStencilMethod);
        Assert.NotNull(frameContextField);

        Assert.False((bool)needsStencilMethod!.Invoke(renderer, null)!);

        object frameCtx = frameContextField!.GetValue(renderer)!;
        var resolvedFeaturesField = frameCtx.GetType().GetField("ResolvedUrpFeatures", BindingFlags.Public | BindingFlags.Instance);
        Assert.NotNull(resolvedFeaturesField);
        resolvedFeaturesField!.SetValue(frameCtx, new[] { parsedFeature });
        Assert.True((bool)needsStencilMethod.Invoke(renderer, null)!);

        resolvedFeaturesField.SetValue(frameCtx, null);
        Assert.False((bool)needsStencilMethod.Invoke(renderer, null)!);

        var fbStencil = new ShaderPreviewStencil(
            4,
            0x7F,
            0xFF,
            new ShaderPreviewStencilFace(ShaderPreviewDepth.Equal, ShaderPreviewStencilOp.Replace, ShaderPreviewStencilOp.Keep, ShaderPreviewStencilOp.Keep),
            new ShaderPreviewStencilFace(ShaderPreviewDepth.Equal, ShaderPreviewStencilOp.Replace, ShaderPreviewStencilOp.Keep, ShaderPreviewStencilOp.Keep));
        var fbMat = new FallbackPbrMaterialData(
            BaseColorLinear: new NumVec4(0.2f, 0.8f, 0.3f, 0.4f),
            EmissionColorLinear: NumVec4.Zero,
            UvScaleOffset: new NumVec4(1f, 1f, 0f, 0f),
            IsUnlit: true,
            RenderQueue: 3000)
        {
            SrcBlend = ShaderPreviewBlend.SrcAlpha,
            DstBlend = ShaderPreviewBlend.OneMinusSrcAlpha,
            SrcBlendAlpha = ShaderPreviewBlend.One,
            DstBlendAlpha = ShaderPreviewBlend.Zero,
            BlendOp = ShaderPreviewBlendOp.Add,
            BlendOpAlpha = ShaderPreviewBlendOp.Max,
            ZWrite = false,
            ZTest = ShaderPreviewDepth.Less,
            ColorMask = 7,
            Stencil = fbStencil
        };
        renderer.SetFallbackMaterial(42, fbMat);
        Assert.True((bool)needsStencilMethod.Invoke(renderer, null)!);
        renderer.RemoveFallbackMaterial(42);
        Assert.False((bool)needsStencilMethod.Invoke(renderer, null)!);

        var resolveKeyMethod = typeof(D3D11ShaderPreviewRenderer.SceneRenderer).GetMethod(
            "ResolveFallbackPipelineStateKey",
            BindingFlags.NonPublic | BindingFlags.Static);
        var buildStateMethod = typeof(D3D11ShaderPreviewRenderer.SceneRenderer).GetMethod(
            "BuildFallbackPbrState",
            BindingFlags.NonPublic | BindingFlags.Static);
        Assert.NotNull(resolveKeyMethod);
        Assert.NotNull(buildStateMethod);

        object stateKey = resolveKeyMethod!.Invoke(null, [fbMat, ShaderPreviewCull.Off, true])!;
        var fbState = Assert.IsType<ShaderPreviewState>(buildStateMethod!.Invoke(null, [stateKey, fbStencil]));
        Assert.True(fbState.Blend);
        Assert.Equal(ShaderPreviewBlend.SrcAlpha, fbState.Source);
        Assert.Equal(ShaderPreviewBlend.OneMinusSrcAlpha, fbState.Destination);
        Assert.Equal(ShaderPreviewBlend.One, fbState.SourceAlpha);
        Assert.Equal(ShaderPreviewBlend.Zero, fbState.DestinationAlpha);
        Assert.Equal(ShaderPreviewBlendOp.Max, fbState.AlphaOperation);
        Assert.Equal((byte)7, fbState.ColorMask);
        Assert.False(fbState.ZWrite);
        Assert.Equal(ShaderPreviewDepth.Greater, fbState.ZTest);
        Assert.Equal(fbStencil, fbState.Stencil);
    }

    [Fact]
    public void GpuRenderStates_ZTestStandardAndReversedZ_ZWriteOff_ColorMask_Stencil_AndSeparateAlphaBlend_VerifyRealPixels()
    {
        byte[] vsDxbc = ReadEmbeddedDxbc("SceneParticleVs.dxbc");
        byte[] psDxbc = ReadEmbeddedDxbc("SceneParticlePs.dxbc");
        const int size = 64;
        var vertexAttributes = new PreviewVertexAttribute[]
        {
            new("POSITION", 0, 0, 3, PreviewVertexAttributeFormat.Float, 0),
            new("NORMAL", 0, 12, 3, PreviewVertexAttributeFormat.Float, 0),
            new("COLOR", 0, 24, 4, PreviewVertexAttributeFormat.Float, 0),
            new("TEXCOORD", 0, 40, 2, PreviewVertexAttributeFormat.Float, 0),
            new("TEXCOORD", 1, 48, 2, PreviewVertexAttributeFormat.Float, 0),
            new("TEXCOORD", 2, 56, 4, PreviewVertexAttributeFormat.Float, 0)
        };
        int stride = Unsafe.SizeOf<Scene3DParticleGpuVertex>();
        var constants = new Scene3DParticleConstants
        {
            ViewProj = NumMat4.Identity,
            View = NumMat4.Identity,
            InvViewProj = NumMat4.Identity,
            CameraPosAndNear = new NumVec4(0f, 0f, 0f, 0.1f),
            ScreenSizeAndFar = new NumVec4(size, size, 1f / size, 100f),
            DepthAndFeatureFlags = NumVec4.Zero,
            LightDirAndStrength = NumVec4.Zero,
            LightColorAndBlend = NumVec4.Zero,
            AmbientSkyAndBump = NumVec4.Zero,
            AmbientGroundAndMode = NumVec4.Zero,
            FogColorAndDensity = NumVec4.Zero
        };

        foreach (var backend in GetRequiredBackends())
        {
            string label = $"{backend.Kind}(sw={backend.ForceSoftware})";
            using var device = Scene3DVisualCaptureService.CreateHeadlessDevice(backend.Kind, backend.ForceSoftware);
            using var scope = device.EnterContextScope();

            var colorTex = device.CreateTexture(new PreviewTextureDesc(size, size, PreviewTextureFormat.Rgba8Unorm, PreviewTextureUsage.RenderTarget | PreviewTextureUsage.ShaderResource));
            var depthTex = device.CreateTexture(new PreviewTextureDesc(size, size, PreviewTextureFormat.Depth32Float, PreviewTextureUsage.DepthStencil, IncludeStencil: true));
            ReadOnlySpan<byte> whitePx = [255, 255, 255, 255];
            var whiteTex = device.CreateTexture(
                new PreviewTextureDesc(1, 1, PreviewTextureFormat.Rgba8Unorm, PreviewTextureUsage.ShaderResource),
                whitePx,
                [new PreviewTextureSubresource(0, 4, 4, 4)]);
            var sampler = device.CreateSampler(new PreviewSamplerDesc(0, 1));
            var cb = device.CreateBuffer(MemoryMarshal.AsBytes(MemoryMarshal.CreateReadOnlySpan(in constants, 1)), PreviewBufferKind.Constant, mutable: false);
            var ib = device.CreateBuffer(MemoryMarshal.AsBytes<int>([0, 1, 2, 0, 2, 3]), PreviewBufferKind.Index, mutable: false);

            var createdPipes = new List<GpuGraphicsPipelineHandle>();
            var createdVbs = new List<GpuBufferHandle>();

            GpuGraphicsPipelineHandle MakePipe(ShaderPreviewState state)
            {
                var p = device.CreateGraphicsPipeline(new PreviewGraphicsPipelineDesc(
                    Vertex: SceneRendererBuiltinShaders.CreateStage(vsDxbc),
                    Fragment: SceneRendererBuiltinShaders.CreateStage(psDxbc),
                    State: state,
                    VertexAttributes: vertexAttributes,
                    VertexStride: stride,
                    DepthOnly: false,
                    ColorTargetCount: 1,
                    ColorTargetFormats: [PreviewTextureFormat.Rgba8Unorm],
                    FrontCounterClockwise: true));
                createdPipes.Add(p);
                return p;
            }

            void DrawQuad(GpuGraphicsPipelineHandle pipe, float x0, float x1, float z, NumVec4 color, byte stencilRef = 0)
            {
                Scene3DParticleGpuVertex[] verts =
                [
                    new() { Position = new(x0, -1f, z), Normal = NumVec3.UnitZ, Color = color, Uv0 = new(0f, 0f), Uv1 = new(0f, 0f) },
                    new() { Position = new(x1, -1f, z), Normal = NumVec3.UnitZ, Color = color, Uv0 = new(1f, 0f), Uv1 = new(1f, 0f) },
                    new() { Position = new(x1,  1f, z), Normal = NumVec3.UnitZ, Color = color, Uv0 = new(1f, 1f), Uv1 = new(1f, 1f) },
                    new() { Position = new(x0,  1f, z), Normal = NumVec3.UnitZ, Color = color, Uv0 = new(0f, 1f), Uv1 = new(0f, 1f) }
                ];
                var vb = device.CreateBuffer(MemoryMarshal.AsBytes(verts.AsSpan()), PreviewBufferKind.Vertex, mutable: false);
                createdVbs.Add(vb);

                device.SetRenderPass(new PreviewRenderPassDesc(colorTex, depthTex, pipe, 0, 0, size, size, StencilReference: stencilRef));
                device.SetGeometry(vb, ib, stride, PreviewPrimitiveTopology.TriangleList);
                device.SetConstantBuffer(ShaderPreviewProgramKind.Vertex, 0, cb);
                device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, 0, cb);
                device.SetTexture(ShaderPreviewProgramKind.Pixel, 0, whiteTex);
                device.SetTexture(ShaderPreviewProgramKind.Pixel, 1, whiteTex);
                device.SetTexture(ShaderPreviewProgramKind.Pixel, 2, whiteTex);
                device.SetTexture(ShaderPreviewProgramKind.Pixel, 3, whiteTex);
                device.SetSampler(ShaderPreviewProgramKind.Pixel, 0, sampler);
                device.SetSampler(ShaderPreviewProgramKind.Pixel, 1, sampler);
                device.DrawIndexed(6, 0);
            }

            (byte R, byte G, byte B, byte A) Sample(int x, int y)
            {
                byte[] px = device.ReadPixels(colorTex, size, size, PreviewTextureFormat.Rgba8Unorm);
                int i = (y * size + x) * 4;
                return (px[i], px[i + 1], px[i + 2], px[i + 3]);
            }

            try
            {
                var pAlwaysWrite = MakePipe(new ShaderPreviewState { Cull = ShaderPreviewCull.Off, ZTest = ShaderPreviewDepth.Always, ZWrite = true, ColorMask = 15 });
                var pLessWrite = MakePipe(new ShaderPreviewState { Cull = ShaderPreviewCull.Off, ZTest = ShaderPreviewDepth.Less, ZWrite = true, ColorMask = 15 });
                var pGreaterWrite = MakePipe(new ShaderPreviewState { Cull = ShaderPreviewCull.Off, ZTest = ShaderPreviewDepth.Greater, ZWrite = true, ColorMask = 15 });
                var pAlwaysNoWrite = MakePipe(new ShaderPreviewState { Cull = ShaderPreviewCull.Off, ZTest = ShaderPreviewDepth.Always, ZWrite = false, ColorMask = 15 });
                var pColorMask0Write = MakePipe(new ShaderPreviewState { Cull = ShaderPreviewCull.Off, ZTest = ShaderPreviewDepth.Always, ZWrite = true, ColorMask = 0 });
                var pColorMaskR = MakePipe(new ShaderPreviewState { Cull = ShaderPreviewCull.Off, ZTest = ShaderPreviewDepth.Always, ZWrite = false, ColorMask = 1 });

                device.ClearColor(colorTex, new NumVec4(0f, 0f, 0f, 1f));
                device.ClearDepth(depthTex, 1f, clearStencil: true);
                DrawQuad(pAlwaysWrite, -1f, 1f, 0.5f, new(0f, 1f, 0f, 1f));
                DrawQuad(pLessWrite, -1f, 1f, 0.25f, new(1f, 0f, 0f, 1f));
                Assert.True(Sample(32, 32).R > 240, $"{label} Standard-Z Less nearer draw must overwrite.");
                DrawQuad(pLessWrite, -1f, 1f, 0.75f, new(0f, 0f, 1f, 1f));
                Assert.True(Sample(32, 32).R > 240 && Sample(32, 32).B < 10, $"{label} Standard-Z Less farther draw must fail.");
                DrawQuad(pGreaterWrite, -1f, 1f, 0.75f, new(1f, 1f, 0f, 1f));
                var stdGreater = Sample(32, 32);
                Assert.True(stdGreater.R > 240 && stdGreater.G > 240, $"{label} Standard-Z Greater farther draw must overwrite.");
                DrawQuad(pAlwaysNoWrite, -1f, 1f, 0.9f, new(0f, 1f, 1f, 1f));
                var stdAlways = Sample(32, 32);
                Assert.True(stdAlways.G > 240 && stdAlways.B > 240 && stdAlways.R < 10, $"{label} Standard-Z Always must overwrite.");

                device.ClearColor(colorTex, new NumVec4(0f, 0f, 0f, 1f));
                device.ClearDepth(depthTex, 0f, clearStencil: true);
                DrawQuad(pAlwaysWrite, -1f, 1f, 0.5f, new(0f, 1f, 0f, 1f));
                DrawQuad(pGreaterWrite, -1f, 1f, 0.75f, new(1f, 0f, 0f, 1f));
                Assert.True(Sample(32, 32).R > 240, $"{label} Reversed-Z Greater nearer draw must overwrite.");
                DrawQuad(pGreaterWrite, -1f, 1f, 0.25f, new(0f, 0f, 1f, 1f));
                Assert.True(Sample(32, 32).R > 240 && Sample(32, 32).B < 10, $"{label} Reversed-Z Greater farther draw must fail.");
                DrawQuad(pLessWrite, -1f, 1f, 0.25f, new(1f, 1f, 0f, 1f));
                var revLess = Sample(32, 32);
                Assert.True(revLess.R > 240 && revLess.G > 240, $"{label} Reversed-Z Less farther draw must overwrite.");
                DrawQuad(pAlwaysNoWrite, -1f, 1f, 0.1f, new(0f, 1f, 1f, 1f));
                var revAlways = Sample(32, 32);
                Assert.True(revAlways.G > 240 && revAlways.B > 240 && revAlways.R < 10, $"{label} Reversed-Z Always must overwrite.");

                device.ClearColor(colorTex, new NumVec4(0f, 0f, 0f, 1f));
                device.ClearDepth(depthTex, 1f, clearStencil: true);
                DrawQuad(pAlwaysNoWrite, -1f, 1f, 0.2f, new(0f, 1f, 0f, 1f));
                DrawQuad(pLessWrite, -1f, 1f, 0.4f, new(0f, 0f, 1f, 1f));
                Assert.True(Sample(32, 32).B > 240 && Sample(32, 32).G < 10, $"{label} ZWrite Off must not block farther Less draw.");

                device.ClearColor(colorTex, new NumVec4(1f, 0f, 1f, 1f));
                device.ClearDepth(depthTex, 1f, clearStencil: true);
                DrawQuad(pColorMask0Write, -1f, 1f, 0.2f, new(0f, 1f, 0f, 1f));
                var afterMask0 = Sample(32, 32);
                Assert.True(afterMask0.R > 240 && afterMask0.G < 10 && afterMask0.B > 240, $"{label} ColorMask 0 must preserve color.");
                DrawQuad(pLessWrite, -1f, 1f, 0.5f, new(0f, 1f, 0f, 1f));
                var afterOccluded = Sample(32, 32);
                Assert.True(afterOccluded.R > 240 && afterOccluded.G < 10 && afterOccluded.B > 240, $"{label} ColorMask 0 must still write depth.");

                device.ClearColor(colorTex, new NumVec4(0f, 0.7f, 0.35f, 1f));
                device.ClearDepth(depthTex, 1f, clearStencil: true);
                DrawQuad(pColorMaskR, -1f, 1f, 0.2f, new(1f, 1f, 1f, 1f));
                var maskedR = Sample(32, 32);
                Assert.InRange(maskedR.R, 250, 255);
                Assert.InRange(maskedR.G, 165, 192);
                Assert.InRange(maskedR.B, 78, 102);

                var replaceFace = new ShaderPreviewStencilFace(ShaderPreviewDepth.Always, ShaderPreviewStencilOp.Replace, ShaderPreviewStencilOp.Keep, ShaderPreviewStencilOp.Keep);
                var equalFace = new ShaderPreviewStencilFace(ShaderPreviewDepth.Equal, ShaderPreviewStencilOp.Keep, ShaderPreviewStencilOp.Keep, ShaderPreviewStencilOp.Keep);
                var pStencilWrite = MakePipe(new ShaderPreviewState
                {
                    Cull = ShaderPreviewCull.Off, ZTest = ShaderPreviewDepth.Always, ZWrite = false, ColorMask = 0,
                    Stencil = new ShaderPreviewStencil(5, 255, 255, replaceFace, replaceFace)
                });
                var pStencilRead = MakePipe(new ShaderPreviewState
                {
                    Cull = ShaderPreviewCull.Off, ZTest = ShaderPreviewDepth.Always, ZWrite = false, ColorMask = 15,
                    Stencil = new ShaderPreviewStencil(5, 255, 255, equalFace, equalFace)
                });
                device.ClearColor(colorTex, new NumVec4(0f, 0f, 0f, 1f));
                device.ClearDepth(depthTex, 1f, clearStencil: true);
                DrawQuad(pStencilWrite, -1f, 0f, 0.5f, new(1f, 1f, 1f, 1f), stencilRef: 5);
                DrawQuad(pStencilRead, -1f, 1f, 0.5f, new(0f, 1f, 0f, 1f), stencilRef: 5);
                Assert.True(Sample(16, 32).G > 240, $"{label} Stencil Equal must pass inside Replace mask.");
                Assert.True(Sample(48, 32).G < 10, $"{label} Stencil Equal must fail outside Replace mask.");

                var pSepKeepDstA = MakePipe(new ShaderPreviewState
                {
                    Cull = ShaderPreviewCull.Off, ZTest = ShaderPreviewDepth.Always, ZWrite = false, ColorMask = 15,
                    Blend = true,
                    Source = ShaderPreviewBlend.SrcAlpha,
                    Destination = ShaderPreviewBlend.OneMinusSrcAlpha,
                    SourceAlpha = ShaderPreviewBlend.Zero,
                    DestinationAlpha = ShaderPreviewBlend.One,
                    Operation = ShaderPreviewBlendOp.Add,
                    AlphaOperation = ShaderPreviewBlendOp.Add,
                    HasExplicitSeparateAlphaBlend = true
                });
                var pSepWriteSrcA = MakePipe(new ShaderPreviewState
                {
                    Cull = ShaderPreviewCull.Off, ZTest = ShaderPreviewDepth.Always, ZWrite = false, ColorMask = 15,
                    Blend = true,
                    Source = ShaderPreviewBlend.SrcAlpha,
                    Destination = ShaderPreviewBlend.OneMinusSrcAlpha,
                    SourceAlpha = ShaderPreviewBlend.One,
                    DestinationAlpha = ShaderPreviewBlend.Zero,
                    Operation = ShaderPreviewBlendOp.Add,
                    AlphaOperation = ShaderPreviewBlendOp.Add,
                    HasExplicitSeparateAlphaBlend = true
                });
                device.ClearColor(colorTex, new NumVec4(0f, 0f, 0f, 1f));
                device.ClearDepth(depthTex, 1f, clearStencil: true);
                DrawQuad(pSepKeepDstA, -1f, 1f, 0.5f, new(1f, 0f, 0f, 0.25f));
                var sepKeep = Sample(32, 32);
                Assert.InRange(sepKeep.R, 52, 76);
                Assert.InRange(sepKeep.A, 248, 255);

                device.ClearColor(colorTex, new NumVec4(0f, 0f, 0f, 1f));
                device.ClearDepth(depthTex, 1f, clearStencil: true);
                DrawQuad(pSepWriteSrcA, -1f, 1f, 0.5f, new(0f, 1f, 0f, 0.25f));
                var sepWrite = Sample(32, 32);
                Assert.InRange(sepWrite.G, 52, 76);
                Assert.InRange(sepWrite.A, 52, 76);
            }
            finally
            {
                foreach (var vb in createdVbs) device.DestroyBuffer(vb);
                foreach (var p in createdPipes) device.DestroyGraphicsPipeline(p);
                device.DestroyBuffer(ib);
                device.DestroyBuffer(cb);
                device.DestroySampler(sampler);
                device.DestroyTexture(whiteTex);
                device.DestroyTexture(depthTex);
                device.DestroyTexture(colorTex);
            }
        }
    }

    [Fact]
    public void SceneRenderer_FallbackPbr_StencilSeparateAlphaAndTransparentDrawOrder_MatchAcrossBackends()
    {
        const int size = 96;
        var camera = new FreeFlyCameraState
        {
            Position = new NumVec3(0f, 0f, 5f),
            PitchRadians = 0f,
            YawRadians = MathF.PI,
            NearPlane = 0.2f,
            FarPlane = 50f
        };
        var (view, projection, eye) = D3D11ShaderPreviewRenderer.ConvertSceneCamera(
            camera.ComputeViewMatrix(),
            camera.ComputeProjectionMatrix(1f),
            camera.Position);
        var env = new Scene3DEnvironmentInfo
        {
            ActiveRenderPipeline = "Built-in",
            PipelineDescriptor = new RenderPipelineDescriptor { Family = RenderPipelineFamily.BuiltIn, ColorSpace = "Linear" }
        };
        var lighting = Scene3DSceneBuilder.ComputeEffectiveLighting([], true, env, eye);
        var options = Scene3DShaderRenderOptions.UnifiedDefault with
        {
            EnableShadows = false,
            EnableSkybox = false,
            EnableFog = false,
            EnableGpuOcclusionCulling = false,
            SkipPostProcessing = true,
            PreserveOutputAlpha = true,
            CaptureHdrPixels = true
        };

        foreach (var backend in GetRequiredBackends())
        {
            string label = $"{backend.Kind}(sw={backend.ForceSoftware})";
            using var device = Scene3DVisualCaptureService.CreateHeadlessDevice(backend.Kind, backend.ForceSoftware);
            using var renderer = new D3D11ShaderPreviewRenderer.SceneRenderer(device);

            AddQuadMesh(renderer, 1, -1.5f, 1.5f, -1.5f, 1.5f);
            AddQuadMesh(renderer, 2, -1.5f, 0f, -1.5f, 1.5f);

            renderer.SetFallbackMaterial(1, new FallbackPbrMaterialData(new NumVec4(1f, 0f, 0f, 1f), NumVec4.Zero, new NumVec4(1f, 1f, 0f, 0f), IsUnlit: true, AlphaMode: 2, RenderQueue: 3000));
            renderer.SetFallbackMaterial(2, new FallbackPbrMaterialData(new NumVec4(0f, 0f, 1f, 1f), NumVec4.Zero, new NumVec4(1f, 1f, 0f, 0f), IsUnlit: true, AlphaMode: 2, RenderQueue: 3000));
            renderer.SetFallbackMaterial(3, new FallbackPbrMaterialData(new NumVec4(0f, 0f, 1f, 1f), NumVec4.Zero, new NumVec4(1f, 1f, 0f, 0f), IsUnlit: true, AlphaMode: 2, RenderQueue: 3001));

            Scene3DShaderFrame RenderDraws(IReadOnlyList<Scene3DShaderDraw> draws) =>
                renderer.Render(draws, view, projection, eye, size, size, 0f, CancellationToken.None, options, lighting, camera.NearPlane, camera.FarPlane);

            static NumVec4 CenterHdr(Scene3DShaderFrame frame, int x, int y)
            {
                Assert.NotNull(frame.HdrRgbaPixels);
                int idx = (y * frame.Width + x) * 4;
                return new NumVec4(
                    (float)frame.HdrRgbaPixels![idx],
                    (float)frame.HdrRgbaPixels[idx + 1],
                    (float)frame.HdrRgbaPixels[idx + 2],
                    (float)frame.HdrRgbaPixels[idx + 3]);
            }

            var byLayer = RenderDraws([
                new(0, 1, 1, NumMat4.Identity, 5f, IsFallbackPbr: true, SortingLayerOrder: 2),
                new(1, 2, 1, NumMat4.Identity, 10f, IsFallbackPbr: true, SortingLayerOrder: 1)
            ]);
            Assert.True(CenterHdr(byLayer, 48, 48).X > 0.8f && CenterHdr(byLayer, 48, 48).Z < 0.1f, $"{label} Higher SortingLayerOrder must draw on top.");

            var bySortOrder = RenderDraws([
                new(0, 1, 1, NumMat4.Identity, 5f, IsFallbackPbr: true, SortingLayerOrder: 0, SortingOrder: 5),
                new(1, 2, 1, NumMat4.Identity, 10f, IsFallbackPbr: true, SortingLayerOrder: 0, SortingOrder: 1)
            ]);
            Assert.True(CenterHdr(bySortOrder, 48, 48).X > 0.8f && CenterHdr(bySortOrder, 48, 48).Z < 0.1f, $"{label} Higher SortingOrder must draw on top.");

            var byQueue = RenderDraws([
                new(0, 1, 1, NumMat4.Identity, 5f, IsFallbackPbr: true),
                new(1, 3, 1, NumMat4.Identity, 10f, IsFallbackPbr: true)
            ]);
            Assert.True(CenterHdr(byQueue, 48, 48).Z > 0.8f && CenterHdr(byQueue, 48, 48).X < 0.1f, $"{label} Higher RenderQueue must draw on top.");

            var byPriority = RenderDraws([
                new(0, 1, 1, NumMat4.Identity, 5f, IsFallbackPbr: true, RendererPriority: 10),
                new(1, 2, 1, NumMat4.Identity, 10f, IsFallbackPbr: true, RendererPriority: 2)
            ]);
            Assert.True(CenterHdr(byPriority, 48, 48).X > 0.8f && CenterHdr(byPriority, 48, 48).Z < 0.1f, $"{label} Higher RendererPriority must draw on top.");

            var byDepth = RenderDraws([
                new(0, 1, 1, NumMat4.CreateTranslation(0f, 0f, 1f), 4f, IsFallbackPbr: true),
                new(1, 2, 1, NumMat4.CreateTranslation(0f, 0f, -1f), 6f, IsFallbackPbr: true)
            ]);
            Assert.True(CenterHdr(byDepth, 48, 48).X > 0.8f && CenterHdr(byDepth, 48, 48).Z < 0.1f, $"{label} Nearer transparent quad must draw on top (back-to-front).");

            var replaceFace = new ShaderPreviewStencilFace(ShaderPreviewDepth.Always, ShaderPreviewStencilOp.Replace, ShaderPreviewStencilOp.Keep, ShaderPreviewStencilOp.Keep);
            var equalFace = new ShaderPreviewStencilFace(ShaderPreviewDepth.Equal, ShaderPreviewStencilOp.Keep, ShaderPreviewStencilOp.Keep, ShaderPreviewStencilOp.Keep);
            renderer.SetFallbackMaterial(10, new FallbackPbrMaterialData(
                NumVec4.One, NumVec4.Zero, new NumVec4(1f, 1f, 0f, 0f), IsUnlit: true, RenderQueue: 2900)
            {
                ZWrite = true,
                ColorMask = 0,
                Stencil = new ShaderPreviewStencil(3, 255, 255, replaceFace, replaceFace)
            });
            renderer.SetFallbackMaterial(11, new FallbackPbrMaterialData(
                new NumVec4(0f, 1f, 0f, 0.25f), NumVec4.Zero, new NumVec4(1f, 1f, 0f, 0f), IsUnlit: true, RenderQueue: 3000)
            {
                SrcBlend = ShaderPreviewBlend.SrcAlpha,
                DstBlend = ShaderPreviewBlend.OneMinusSrcAlpha,
                SrcBlendAlpha = ShaderPreviewBlend.One,
                DstBlendAlpha = ShaderPreviewBlend.Zero,
                ZWrite = false,
                Stencil = new ShaderPreviewStencil(3, 255, 255, equalFace, equalFace)
            });

            var leftPx = ProjectWorldToPixel(new NumVec3(0.75f, 0f, 0f), view, projection, size, size);
            var rightPx = ProjectWorldToPixel(new NumVec3(-0.75f, 0f, 0f), view, projection, size, size);
            var baselineFrame = RenderDraws([]);
            var bgUnmasked = CenterHdr(baselineFrame, leftPx.X, leftPx.Y);
            var stencilFrame = RenderDraws([
                new(0, 10, 2, NumMat4.Identity, 5f, IsFallbackPbr: true),
                new(1, 11, 1, NumMat4.Identity, 5f, IsFallbackPbr: true)
            ]);
            var masked = CenterHdr(stencilFrame, rightPx.X, rightPx.Y);
            var unmasked = CenterHdr(stencilFrame, leftPx.X, leftPx.Y);
            Assert.True(masked.Y > 0.15f, $"{label} Masked region must show green FallbackPbr draw (got {masked}).");
            Assert.InRange(masked.W, 0.15f, 0.35f);
            Assert.True(
                MathF.Abs(unmasked.X - bgUnmasked.X) < 0.005f
                && MathF.Abs(unmasked.Y - bgUnmasked.Y) < 0.005f
                && MathF.Abs(unmasked.Z - bgUnmasked.Z) < 0.005f,
                $"{label} Unmasked region must stay background (expected {bgUnmasked}, got {unmasked}).");
            Assert.InRange(unmasked.W, 0.95f, 1.05f);
        }
    }

    private static (int X, int Y) ProjectWorldToPixel(NumVec3 worldLH, NumMat4 view, NumMat4 projection, int width, int height)
    {
        var clip = NumVec4.Transform(new NumVec4(worldLH, 1f), view * projection);
        float ndcX = clip.X / clip.W;
        float ndcY = clip.Y / clip.W;
        int x = Math.Clamp((int)MathF.Round((ndcX * 0.5f + 0.5f) * (width - 1)), 0, width - 1);
        int y = Math.Clamp((int)MathF.Round((0.5f - ndcY * 0.5f) * (height - 1)), 0, height - 1);
        return (x, y);
    }

    private static void AddQuadMesh(D3D11ShaderPreviewRenderer.SceneRenderer renderer, int meshKey, float x0, float x1, float y0, float y1)
    {
        ShaderPreviewRenderer.Vertex[] vertices =
        [
            new(new(x0, y0, 0f, 1f), new(0f, 0f, 1f, 0f), new(1f, 0f, 0f, 1f), NumVec4.One, new(0f, 0f, 0f, 0f), new(0f, 0f, 0f, 0f), BlendWeights: NumVec4.UnitX),
            new(new(x1, y0, 0f, 1f), new(0f, 0f, 1f, 0f), new(1f, 0f, 0f, 1f), NumVec4.One, new(1f, 0f, 0f, 0f), new(0f, 0f, 0f, 0f), BlendWeights: NumVec4.UnitX),
            new(new(x1, y1, 0f, 1f), new(0f, 0f, 1f, 0f), new(1f, 0f, 0f, 1f), NumVec4.One, new(1f, 1f, 0f, 0f), new(0f, 0f, 0f, 0f), BlendWeights: NumVec4.UnitX),
            new(new(x0, y1, 0f, 1f), new(0f, 0f, 1f, 0f), new(1f, 0f, 0f, 1f), NumVec4.One, new(0f, 1f, 0f, 0f), new(0f, 0f, 0f, 0f), BlendWeights: NumVec4.UnitX)
        ];
        renderer.AddMesh(meshKey, vertices, [0u, 2u, 1u, 0u, 3u, 2u]);
    }

    private static SerializedFile CreateSyntheticFile(AssetsManager manager, string fileName, int[] version, BuildTarget platform)
    {
        var sf = (SerializedFile)RuntimeHelpers.GetUninitializedObject(typeof(SerializedFile));
        typeof(SerializedFile).GetField("objectCollectionLock", BindingFlags.Instance | BindingFlags.NonPublic)?.SetValue(sf, new object());
        sf.assetsManager = manager;
        sf.fileName = fileName;
        sf.originalPath = fileName;
        sf.m_TargetPlatform = platform;
        sf.version = version;
        sf.unityVersion = $"{version[0]}.{version[1]}.{version[2]}f1";
        sf.header = new SerializedFileHeader { m_Version = SerializedFileFormatVersion.LargeFilesSupport };
        sf.Objects = new List<AssetStudio.Object>();
        sf.ObjectsDic = new Dictionary<long, AssetStudio.Object>();
        sf.ObjectInfoDic = new Dictionary<long, ObjectInfo>();
        sf.m_Objects = new List<ObjectInfo>();
        sf.m_Externals = new List<FileIdentifier>();
        manager.assetsFileList.Add(sf);
        return sf;
    }

    private static ObjectInfo RegisterRawObject(SerializedFile file, long pathId, ClassIDType classId, byte[] payload, TypeTree? typeTree)
    {
        byte[] existing = file.reader?.BaseStream is MemoryStream prevMs ? prevMs.ToArray() : [];
        long offset = existing.Length;
        byte[] combined = new byte[existing.Length + payload.Length];
        Buffer.BlockCopy(existing, 0, combined, 0, existing.Length);
        Buffer.BlockCopy(payload, 0, combined, existing.Length, payload.Length);
        file.reader = new FileReader(file.fileName, new MemoryStream(combined)) { Endian = EndianType.LittleEndian };

        var info = new ObjectInfo
        {
            m_PathID = pathId,
            classID = (int)classId,
            byteStart = offset,
            byteSize = (uint)payload.Length,
            serializedType = new SerializedType
            {
                classID = (int)classId,
                m_Type = typeTree
            }
        };
        file.m_Objects.Add(info);
        file.ObjectInfoDic[pathId] = info;
        return info;
    }

    private static MonoScript CreateSyntheticMonoScript(SerializedFile sf, long pathId, string className, string ns, string assemblyName)
    {
        var ms = (MonoScript)RuntimeHelpers.GetUninitializedObject(typeof(MonoScript));
        ms.assetsFile = sf;
        ms.m_PathID = pathId;
        ms.type = ClassIDType.MonoScript;
        ms.version = sf.version;
        ms.platform = sf.m_TargetPlatform;
        ms.m_Name = className;
        ms.m_ClassName = className;
        ms.m_Namespace = ns;
        ms.m_AssemblyName = assemblyName;
        sf.AddObject(ms);
        return ms;
    }

    private static TypeTree BuildTagManagerTypeTree(bool useUserIdFallback)
    {
        var nodes = new List<TypeTreeNode>
        {
            new("TagManager", "Base", 0, false),
            new("vector", "m_SortingLayers", 1, false),
            new("Array", "Array", 2, false) { m_TypeFlags = 1 },
            new("int", "size", 3, false),
            new("SortingLayerEntry", "data", 3, false),
            new("string", "name", 4, false),
            new("Array", "Array", 5, true) { m_TypeFlags = 1 },
            new("int", "size", 6, false),
            new("char", "data", 6, false),
            new("unsigned int", useUserIdFallback ? "userID" : "uniqueID", 4, false),
            new("bool", "locked", 4, true)
        };
        return new TypeTree { m_Nodes = nodes };
    }

    private static byte[] BuildTagManagerTypeTreePayload((string Name, uint UniqueId, bool Locked)[] layers)
    {
        using var ms = new MemoryStream();
        using var w = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
        w.Write(layers.Length);
        foreach (var (name, id, locked) in layers)
        {
            WriteAlignedString(w, name);
            w.Write(id);
            w.Write(locked ? (byte)1 : (byte)0);
            Align4(ms);
        }
        return ms.ToArray();
    }

    private static byte[] BuildStrippedTagManagerBytes(int[] version, bool includeNoTargetPrefix, (string Name, uint UniqueId, bool Locked)[] layers)
    {
        using var ms = new MemoryStream();
        using var w = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
        if (includeNoTargetPrefix)
        {
            w.Write(0u);
        }
        w.Write(1);
        WriteAlignedString(w, "Untagged");
        if (version[0] >= 5)
        {
            w.Write(1);
            WriteAlignedString(w, "Default");
        }
        else
        {
            for (int i = 0; i < 32; i++)
            {
                WriteAlignedString(w, i == 0 ? "Default" : string.Empty);
            }
        }
        w.Write(layers.Length);
        foreach (var (name, id, locked) in layers)
        {
            WriteAlignedString(w, name);
            if (version[0] < 5)
            {
                w.Write(0u);
            }
            w.Write(id);
            w.Write(locked ? (byte)1 : (byte)0);
            Align4(ms);
        }
        return ms.ToArray();
    }

    private static byte[] BuildStrippedUrpRenderObjectsPayload(
        long goPathId,
        long scriptPathId,
        string name,
        bool active,
        int passEvent,
        int queueType,
        uint layerMask,
        bool overrideDepth,
        int depthFunc,
        bool writeDepth,
        bool overrideStencil,
        int stencilRef,
        int stencilComp,
        int stencilPass,
        int stencilFail,
        int stencilZFail,
        int camOverride,
        int camRestore)
    {
        using var ms = new MemoryStream();
        using var w = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
        w.Write(0);
        w.Write(goPathId);
        w.Write((byte)1);
        Align4(ms);
        w.Write(0);
        w.Write(scriptPathId);
        WriteAlignedString(w, name);
        w.Write(active ? (byte)1 : (byte)0);
        Align4(ms);
        WriteAlignedString(w, string.Empty);
        w.Write(passEvent);
        w.Write(queueType);
        w.Write(layerMask);
        w.Write(0);
        w.Write(0);
        w.Write(0L);
        w.Write(0);
        w.Write(0);
        w.Write(0L);
        w.Write(0);
        w.Write(0);
        w.Write(overrideDepth ? 1 : 0);
        w.Write(depthFunc);
        w.Write(writeDepth ? 1 : 0);
        w.Write(overrideStencil ? 1 : 0);
        w.Write(stencilRef);
        w.Write(stencilComp);
        w.Write(stencilPass);
        w.Write(stencilFail);
        w.Write(stencilZFail);
        w.Write(camOverride);
        w.Write(camRestore);
        w.Write(0);
        w.Write(0f);
        return ms.ToArray();
    }

    private static void WriteAlignedString(BinaryWriter w, string value)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(value);
        w.Write(bytes.Length);
        if (bytes.Length > 0)
        {
            w.Write(bytes);
        }
        Align4((MemoryStream)w.BaseStream);
    }

    private static void Align4(MemoryStream ms)
    {
        long rem = ms.Position & 3L;
        if (rem != 0)
        {
            for (long i = rem; i < 4; i++)
            {
                ms.WriteByte(0);
            }
        }
    }
}

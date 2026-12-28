#nullable enable
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.Services.Pipelines;
using AssetStudio.Models;
using Xunit;
using NumericsMatrix4x4 = System.Numerics.Matrix4x4;
using NumericsVector3 = System.Numerics.Vector3;
using NumericsVector4 = System.Numerics.Vector4;

namespace AssetStudio.Tests;

public sealed class Scene3DRenderPerformanceTests
{
    [Fact]
    public void PureGlobalPerFrameConstantBuffers_DeduplicateAcrossMaterialsAndUpdateOncePerFrame()
    {
        var additionalLightsCb = CreateAdditionalLightsBuffer(slot: 2);
        var perCameraCb = new ShaderPreviewBuffer(
            "UnityPerCamera",
            Slot: 0,
            Size: 32,
            Parameters:
            [
                new ShaderPreviewParameter("_ScreenParams", 0, 1, 4, false, 1, 0),
                new ShaderPreviewParameter("_WorldSpaceCameraPos", 0, 1, 4, false, 1, 16)
            ]);

        using var device = new BufferTrackingPreviewDevice();
        using var renderer = new D3D11ShaderPreviewRenderer.SceneRenderer(device);

        const int materialCount = 8;
        for (int i = 1; i <= materialCount; i++)
        {
            var scene = CreateSyntheticUrpScene(
                name: $"Test/PureGlobalMat_{i}",
                vertexBuffers: [perCameraCb],
                fragmentBuffers: [additionalLightsCb]);
            renderer.AddMaterial(i, scene);
        }

        Assert.Equal(2, renderer.SharedPerFrameBufferCount);
        Assert.Equal(0, renderer.TotalOwnedMaterialConstantBufferCount);
        Assert.Equal(1, renderer.SharedFrameValuesCacheCount);

        AddUnitTriangleMesh(renderer, meshKey: 1);

        var draws = Enumerable.Range(1, materialCount)
            .Select(i => new Scene3DShaderDraw(
                ItemIndex: i,
                MaterialKey: i,
                MeshKey: 1,
                WorldUnity: NumericsMatrix4x4.CreateTranslation(i, 0f, 0f),
                ViewDepth: 5f + i))
            .ToArray();

        var eye = new NumericsVector3(0f, 2f, 5f);
        var view = NumericsMatrix4x4.CreateLookAt(eye, NumericsVector3.Zero, NumericsVector3.UnitY);
        var proj = NumericsMatrix4x4.CreatePerspectiveFieldOfView(MathF.PI / 3f, 16f / 9f, 0.1f, 500f);
        var options = Scene3DShaderRenderOptions.UnifiedDefault with { RequireCpuReadback = false, EnableShadows = false, EnableSkybox = false };

        device.ResetFrameLogs();
        renderer.Render(draws, view, proj, eye, 64, 64, 0.1f, CancellationToken.None, options, cameraNear: 0.1f, cameraFar: 500f);

        // AdditionalLights (24,576 B) and UnityPerCamera (32 B) must each be uploaded exactly ONCE across all 8 materials.
        int additionalUploadsF1 = device.BufferUpdates.Count(u => u.ByteLength == 24576);
        int perCameraUploadsF1 = device.BufferUpdates.Count(u => u.ByteLength == 32);
        Assert.Equal(1, additionalUploadsF1);
        Assert.Equal(1, perCameraUploadsF1);

        // Frame 2 must update each shared PerFrame CB exactly once again.
        device.ResetFrameLogs();
        renderer.Render(draws, view, proj, eye, 64, 64, 0.2f, CancellationToken.None, options, cameraNear: 0.1f, cameraFar: 500f);
        Assert.Equal(1, device.BufferUpdates.Count(u => u.ByteLength == 24576));
        Assert.Equal(1, device.BufferUpdates.Count(u => u.ByteLength == 32));

        // Removing one material must NOT destroy shared PerFrame buffers while other materials still use them.
        var sharedHandles = device.BufferUpdates
            .Where(u => u.ByteLength is 24576 or 32)
            .Select(u => u.Handle)
            .Distinct()
            .ToArray();
        Assert.Equal(2, sharedHandles.Length);

        renderer.RemoveMaterial(1);
        foreach (var h in sharedHandles)
        {
            Assert.DoesNotContain(h, device.DestroyedBuffers);
        }

        // Disposing SceneRenderer must cleanly release all shared PerFrame GPU buffers.
        renderer.Dispose();
        foreach (var h in sharedHandles)
        {
            Assert.Contains(h, device.DestroyedBuffers);
        }
    }

    [Fact]
    public void MixedMaterialAndPerFrameConstantBuffer_StaysPrivatePerMaterial()
    {
        var mixedCb = new ShaderPreviewBuffer(
            "$Globals",
            Slot: 0,
            Size: 32,
            Parameters:
            [
                new ShaderPreviewParameter("_Time", 0, 1, 4, false, 1, 0),
                new ShaderPreviewParameter("_CustomTint", 0, 1, 4, false, 1, 16)
            ]);

        var tintA = new NumericsVector4(0.9f, 0.1f, 0.2f, 1.0f);
        var tintB = new NumericsVector4(0.1f, 0.8f, 0.3f, 1.0f);

        using var device = new BufferTrackingPreviewDevice();
        using var renderer = new D3D11ShaderPreviewRenderer.SceneRenderer(device);

        renderer.AddMaterial(1, CreateSyntheticUrpScene(
            name: "Test/MixedA",
            vertexBuffers: [],
            fragmentBuffers: [mixedCb],
            materialValues: new Dictionary<string, NumericsVector4>(StringComparer.Ordinal) { ["_CustomTint"] = tintA }));
        renderer.AddMaterial(2, CreateSyntheticUrpScene(
            name: "Test/MixedB",
            vertexBuffers: [],
            fragmentBuffers: [mixedCb],
            materialValues: new Dictionary<string, NumericsVector4>(StringComparer.Ordinal) { ["_CustomTint"] = tintB }));

        Assert.Equal(0, renderer.SharedPerFrameBufferCount);
        Assert.Equal(2, renderer.TotalOwnedMaterialConstantBufferCount);

        AddUnitTriangleMesh(renderer, meshKey: 1);

        var draws = new[]
        {
            new Scene3DShaderDraw(0, MaterialKey: 1, MeshKey: 1, WorldUnity: NumericsMatrix4x4.Identity, ViewDepth: 5f),
            new Scene3DShaderDraw(1, MaterialKey: 2, MeshKey: 1, WorldUnity: NumericsMatrix4x4.CreateTranslation(2f, 0f, 0f), ViewDepth: 6f)
        };

        var eye = new NumericsVector3(0f, 2f, 5f);
        var view = NumericsMatrix4x4.CreateLookAt(eye, NumericsVector3.Zero, NumericsVector3.UnitY);
        var proj = NumericsMatrix4x4.CreatePerspectiveFieldOfView(MathF.PI / 3f, 1f, 0.1f, 500f);
        var options = Scene3DShaderRenderOptions.UnifiedDefault with { RequireCpuReadback = false, EnableShadows = false, EnableSkybox = false };

        device.ResetFrameLogs();
        renderer.Render(draws, view, proj, eye, 64, 64, 1.5f, CancellationToken.None, options, cameraNear: 0.1f, cameraFar: 500f);

        var mixedUpdates = device.BufferUpdates.Where(u => u.ByteLength == 32).ToArray();
        Assert.Equal(2, mixedUpdates.Length);
        Assert.NotEqual(mixedUpdates[0].Handle, mixedUpdates[1].Handle);

        var uploadedTintA = ReadVector4(mixedUpdates[0].Data, 16);
        var uploadedTintB = ReadVector4(mixedUpdates[1].Data, 16);
        Assert.Equal(tintA, uploadedTintA);
        Assert.Equal(tintB, uploadedTintB);

        var uploadedTimeA = ReadVector4(mixedUpdates[0].Data, 0);
        var uploadedTimeB = ReadVector4(mixedUpdates[1].Data, 0);
        Assert.Equal(1.5f, uploadedTimeA.Y, precision: 5);
        Assert.Equal(1.5f, uploadedTimeB.Y, precision: 5);
    }

    [Fact]
    public void FramePatchesBulkVectorArrayCopy_MatchesExactByteLayoutOfAdditionalLightsAndLightShadows()
    {
        // 1. Direct byte-for-byte parity test of WriteVectorArray against scalar BinaryPrimitives layout
        var source = new[]
        {
            new NumericsVector4(1.25f, -2.5f, 3.75f, 1f),
            new NumericsVector4(-4.5f, 5.125f, 6.25f, 0f),
            new NumericsVector4(0.5f, 0.25f, 0.125f, 0.75f)
        };
        var nonZeroFallback = new NumericsVector4(0f, 1f, 0f, 1f);

        foreach (byte cols in new byte[] { 4, 3, 2, 1 })
        {
            foreach (var fallback in new[] { NumericsVector4.Zero, nonZeroFallback })
            {
                const int offset = 16;
                const int arraySize = 256;
                var actual = new byte[offset + arraySize * 16 + 16];
                var expected = new byte[actual.Length];

                D3D11ShaderPreviewRenderer.SceneRenderer.WriteVectorArray(actual, offset, cols, arraySize, source, fallback);
                WriteVectorArrayReferenceScalar(expected, offset, cols, arraySize, source, fallback);

                Assert.Equal(expected, actual);
            }
        }

        // 2. End-to-end AdditionalLights (100% FramePatched) + LightShadows (mixed FramePatch + standard params) byte layout test
        var additionalLightsCb = CreateAdditionalLightsBuffer(slot: 2);
        var lightShadowsCb = new ShaderPreviewBuffer(
            "LightShadows",
            Slot: 3,
            Size: 352,
            Parameters:
            [
                new ShaderPreviewParameter("_MainLightWorldToShadow", 0, 4, 4, true, 5, 0),
                new ShaderPreviewParameter("_MainLightShadowmapSize", 0, 1, 4, false, 1, 320),
                new ShaderPreviewParameter("_MainLightShadowParams", 0, 1, 4, false, 1, 336)
            ]);

        using var device = new BufferTrackingPreviewDevice();
        using var renderer = new D3D11ShaderPreviewRenderer.SceneRenderer(device);
        renderer.AddMaterial(1, CreateSyntheticUrpScene("Test/AdditionalAndShadows", [], [additionalLightsCb, lightShadowsCb]));
        AddUnitTriangleMesh(renderer, meshKey: 1);

        var pointLight = new Scene3DLightInfo(
            Name: "PointLight0",
            Kind: LightType.Point,
            DirectionOrPositionRH: new NumericsVector3(3f, 4f, -5f),
            ColorRgb: new NumericsVector3(1f, 0.5f, 0.25f),
            Intensity: 2.0f,
            Range: 10f,
            IsEnabled: true,
            SpotAngle: 30f,
            InnerSpotAngle: 20f,
            ShadowType: 0,
            ShadowStrength: 0f,
            ShadowBias: 0.05f,
            ShadowNormalBias: 0.4f,
            UseColorTemperature: false,
            ColorTemperature: 6570f,
            RenderingLayerMask: 0x00000005u);
        var lighting = new Scene3DEffectiveLighting(
            KeyLightDirection: NumericsVector3.Normalize(new NumericsVector3(0.4f, 0.8f, 0.4f)),
            KeyLightColor: NumericsVector3.One,
            FillLightDirection: NumericsVector3.Normalize(new NumericsVector3(-0.5f, 0.4f, -0.5f)),
            FillLightColor: new NumericsVector3(0.3f),
            AmbientColor: new NumericsVector3(0.2f),
            UsingSceneLights: true,
            SummaryText: "Test")
        {
            AdditionalLights = [pointLight],
            UseSceneLights = true
        };

        var eye = new NumericsVector3(0f, 2f, 5f);
        var view = NumericsMatrix4x4.CreateLookAt(eye, NumericsVector3.Zero, NumericsVector3.UnitY);
        var proj = NumericsMatrix4x4.CreatePerspectiveFieldOfView(MathF.PI / 3f, 1f, 0.1f, 500f);
        var options = Scene3DShaderRenderOptions.UnifiedDefault with { RequireCpuReadback = false, EnableShadows = false, EnableSkybox = false };
        var draw = new Scene3DShaderDraw(0, MaterialKey: 1, MeshKey: 1, WorldUnity: NumericsMatrix4x4.Identity, ViewDepth: 5f);

        device.ResetFrameLogs();
        renderer.Render([draw], view, proj, eye, 64, 64, 0f, CancellationToken.None, options, sceneLighting: lighting, cameraNear: 0.1f, cameraFar: 500f);

        var expectedPacked = UrpRenderPipelineProvider.PackAdditionalLights([pointLight], linearColorSpace: true);
        var addUpdate = device.BufferUpdates.Single(u => u.ByteLength == 24576);
        Assert.Equal(expectedPacked.Positions[0], ReadVector4(addUpdate.Data, 0));
        Assert.Equal(new NumericsVector4(0f, 1f, 0f, 0f), ReadVector4(addUpdate.Data, 1 * 16));
        Assert.Equal(new NumericsVector4(0f, 1f, 0f, 0f), ReadVector4(addUpdate.Data, 255 * 16));
        Assert.Equal(expectedPacked.Colors[0], ReadVector4(addUpdate.Data, 4096));
        Assert.Equal(NumericsVector4.Zero, ReadVector4(addUpdate.Data, 4096 + 255 * 16));
        Assert.Equal(expectedPacked.Attenuations[0], ReadVector4(addUpdate.Data, 8192));
        Assert.Equal(new NumericsVector4(0f, 1f, 0f, 1f), ReadVector4(addUpdate.Data, 8192 + 255 * 16));
        Assert.Equal(expectedPacked.SpotDirections[0], ReadVector4(addUpdate.Data, 12288));
        Assert.Equal(new NumericsVector4(0f, 0f, 1f, 0f), ReadVector4(addUpdate.Data, 12288 + 255 * 16));
        Assert.Equal(expectedPacked.OcclusionProbes[0], ReadVector4(addUpdate.Data, 16384));
        Assert.Equal(new NumericsVector4(-1f, 0f, 0f, 0f), ReadVector4(addUpdate.Data, 16384 + 255 * 16));
        Assert.Equal(expectedPacked.LayerMasks[0], ReadVector4(addUpdate.Data, 20480));

        // Verify LightShadows non-patched parameter (_MainLightShadowmapSize) was still packed cleanly alongside patched matrix array.
        var shadowUpdate = device.GetLatestBufferData(device.BoundPixelCbsByDraw.Last()[3]);
        Assert.NotNull(shadowUpdate);
        var mapSize = ReadVector4(shadowUpdate!, 320);
        Assert.Equal(1f / D3D11ShaderPreviewRenderer.SceneRenderer.ShadowMapSize, mapSize.X, precision: 6);
        Assert.Equal(D3D11ShaderPreviewRenderer.SceneRenderer.ShadowMapSize, mapSize.Z, precision: 3);
    }

    [Fact]
    public void ShadowOrLayerOnlyPerDrawBuffer_SharesAcrossMaterialsAndPreservesExactRenderingLayerMasks()
    {
        // Large 21,008-byte CB mirroring multi-cascade shadow + rendering layer layouts.
        const int largeCbSize = 21008;
        const int renderingLayerOffset = 20992;
        var largeShadowLayerCb = new ShaderPreviewBuffer(
            "LightShadows",
            Slot: 4,
            Size: largeCbSize,
            Parameters:
            [
                new ShaderPreviewParameter("_MainLightWorldToShadow", 0, 4, 4, true, 5, 0),
                new ShaderPreviewParameter("_MainLightShadowParams", 0, 1, 4, false, 1, 320),
                new ShaderPreviewParameter("unity_RenderingLayer", 5, 1, 4, false, 1, renderingLayerOffset)
            ]);

        using var device = new BufferTrackingPreviewDevice();
        using var renderer = new D3D11ShaderPreviewRenderer.SceneRenderer(device);

        for (int m = 1; m <= 4; m++)
        {
            renderer.AddMaterial(m, CreateSyntheticUrpScene($"Test/LargeShadowLayerMat_{m}", [], [largeShadowLayerCb]));
        }

        Assert.Equal(1, renderer.SharedShadowLayerGroupCount);
        Assert.Equal(0, renderer.TotalOwnedMaterialConstantBufferCount);

        AddUnitTriangleMesh(renderer, meshKey: 1);

        // 12 draws across 4 materials cycling through 3 unique RenderingLayerMask values (1, 2, 4).
        uint[] expectedMasks = [1u, 2u, 4u, 1u, 2u, 4u, 1u, 2u, 4u, 1u, 2u, 4u];
        var draws = new Scene3DShaderDraw[expectedMasks.Length];
        for (int i = 0; i < expectedMasks.Length; i++)
        {
            draws[i] = new Scene3DShaderDraw(
                ItemIndex: i,
                MaterialKey: (i % 4) + 1,
                MeshKey: 1,
                WorldUnity: NumericsMatrix4x4.CreateTranslation(i, 0f, 0f),
                ViewDepth: 5f + i,
                ReceiveShadows: 1,
                RenderingLayerMask: expectedMasks[i]);
        }

        var eye = new NumericsVector3(0f, 2f, 5f);
        var view = NumericsMatrix4x4.CreateLookAt(eye, NumericsVector3.Zero, NumericsVector3.UnitY);
        var proj = NumericsMatrix4x4.CreatePerspectiveFieldOfView(MathF.PI / 3f, 1f, 0.1f, 500f);
        var options = Scene3DShaderRenderOptions.UnifiedDefault with { RequireCpuReadback = false, EnableShadows = false, EnableSkybox = false };

        device.ResetFrameLogs();
        renderer.Render(draws, view, proj, eye, 64, 64, 0f, CancellationToken.None, options, cameraNear: 0.1f, cameraFar: 500f);

        // Only 3 distinct masks => 3 variant creations (with initial upload) and ZERO redundant per-draw UpdateBuffer calls!
        int largeCreatesF1 = device.CreatedBuffers.Count(b => b.ByteLength == largeCbSize);
        int largeUpdatesF1 = device.BufferUpdates.Count(u => u.ByteLength == largeCbSize);
        Assert.Equal(3, largeCreatesF1);
        Assert.Equal(0, largeUpdatesF1);

        // Every single draw (after sorting by MaterialKey) must bind the exact variant buffer matching its RenderingLayerMask.
        var sortedExpectedMasks = draws
            .OrderBy(d => d.MaterialKey)
            .ThenBy(d => d.ViewDepth)
            .Select(d => d.RenderingLayerMask)
            .ToArray();
        Assert.Equal(sortedExpectedMasks.Length, device.BoundPixelCbsByDraw.Count);
        for (int d = 0; d < sortedExpectedMasks.Length; d++)
        {
            var boundHandle = device.BoundPixelCbsByDraw[d][4];
            var data = device.GetLatestBufferData(boundHandle);
            Assert.NotNull(data);
            uint actualMask = BinaryPrimitives.ReadUInt32LittleEndian(data!.AsSpan(renderingLayerOffset, 4));
            Assert.Equal(sortedExpectedMasks[d], actualMask);
        }

        // Frame 2 must reuse the 3 cached variant GPU buffers (0 new creates, exactly 3 UpdateBuffer refreshes across 12 draws).
        device.ResetFrameLogs();
        renderer.Render(draws, view, proj, eye, 64, 64, 0.1f, CancellationToken.None, options, cameraNear: 0.1f, cameraFar: 500f);
        Assert.Equal(3, device.BufferUpdates.Count(u => u.ByteLength == largeCbSize));

        // Exceeding 16 unique masks (20 distinct layers) must cleanly fall back and preserve every layer mask.
        var manyLayerDraws = Enumerable.Range(1, 20)
            .Select(i => new Scene3DShaderDraw(
                ItemIndex: 100 + i,
                MaterialKey: 1,
                MeshKey: 1,
                WorldUnity: NumericsMatrix4x4.Identity,
                ViewDepth: i,
                ReceiveShadows: 1,
                RenderingLayerMask: 1u << (i % 30)))
            .ToArray();
        device.ResetFrameLogs();
        renderer.Render(manyLayerDraws, view, proj, eye, 64, 64, 0.2f, CancellationToken.None, options, cameraNear: 0.1f, cameraFar: 500f);
        Assert.Equal(20, device.BoundPixelCbsByDraw.Count);
        for (int i = 0; i < manyLayerDraws.Length; i++)
        {
            var boundData = device.BoundPixelCbSnapshotsByDraw[i][4];
            uint actualMask = BinaryPrimitives.ReadUInt32LittleEndian(boundData.AsSpan(renderingLayerOffset, 4));
            Assert.Equal(manyLayerDraws[i].RenderingLayerMask, actualMask);
        }

        // Dispose must release every variant + fallback GPU buffer.
        var allLargeHandles = device.CreatedBuffers
            .Where(b => b.ByteLength == largeCbSize)
            .Select(b => b.Handle)
            .ToArray();
        Assert.True(allLargeHandles.Length >= 17);
        renderer.Dispose();
        foreach (var h in allLargeHandles)
        {
            Assert.Contains(h, device.DestroyedBuffers);
        }
    }

    [Fact]
    public void PerFrameDomainIsolation_ShadowCasterAndMainCameraDoNotShareBuffers()
    {
        var sharedLayoutCb = new ShaderPreviewBuffer(
            "UnityPerCamera",
            Slot: 0,
            Size: 64,
            Parameters:
            [
                new ShaderPreviewParameter("unity_MatrixVP", 0, 4, 4, true, 1, 0)
            ]);

        var mainPass = CreatePass("Forward", "UniversalForward", [sharedLayoutCb], []);
        var shadowPass = CreatePass("ShadowCaster", "ShadowCaster", [sharedLayoutCb], []);
        var light = new ShaderPreviewLight(NumericsVector3.Normalize(new NumericsVector3(0.3f, 0.8f, 0.5f)), NumericsVector3.One);

        var scene = new ShaderPreviewScene(
            "Test/DomainIsolation",
            ShaderPreviewGeometry.Sphere,
            IsAnimated: false,
            Operations: [new ShaderPreviewDraw(mainPass, light)],
            AmbientLinear: new NumericsVector3(0.1f),
            Lights: [light],
            Values: new Dictionary<string, NumericsVector4>(StringComparer.Ordinal),
            Textures: new Dictionary<string, ShaderPreviewTexture>(StringComparer.Ordinal),
            UnusedMaterialKeywords: [],
            LightingPass: BuiltInLightingPass.None,
            ImageEffect: null,
            CameraTextures: new HashSet<string>(StringComparer.Ordinal))
        {
            SerializedShader = true,
            UniversalPipeline = true,
            PipelineKind = RenderPipelineKind.Urp,
            PipelineProvider = UrpRenderPipelineProvider.Instance,
            ShadowCasterDraw = new ShaderPreviewDraw(shadowPass, light)
        };

        using var device = new BufferTrackingPreviewDevice();
        using var renderer = new D3D11ShaderPreviewRenderer.SceneRenderer(device);
        renderer.AddMaterial(1, scene);
        renderer.AddMaterial(2, scene);

        // Two distinct domains (MainCamera + ShadowCaster) => 2 shared PerFrame buffers across both materials.
        Assert.Equal(2, renderer.SharedPerFrameBufferCount);

        AddUnitTriangleMesh(renderer, meshKey: 1);
        var eye = new NumericsVector3(0f, 2f, 5f);
        var view = NumericsMatrix4x4.CreateLookAt(eye, NumericsVector3.Zero, NumericsVector3.UnitY);
        var proj = NumericsMatrix4x4.CreatePerspectiveFieldOfView(MathF.PI / 3f, 1f, 0.1f, 500f);
        var options = Scene3DShaderRenderOptions.UnifiedDefault with { RequireCpuReadback = false, EnableShadows = true, EnableSkybox = false };
        var draws = new[]
        {
            new Scene3DShaderDraw(0, MaterialKey: 1, MeshKey: 1, WorldUnity: NumericsMatrix4x4.Identity, ViewDepth: 5f, CastShadows: 1),
            new Scene3DShaderDraw(1, MaterialKey: 2, MeshKey: 1, WorldUnity: NumericsMatrix4x4.CreateTranslation(1f, 0f, 0f), ViewDepth: 6f, CastShadows: 1)
        };

        device.ResetFrameLogs();
        renderer.Render(draws, view, proj, eye, 64, 64, 0f, CancellationToken.None, options, cameraNear: 0.1f, cameraFar: 500f);

        var vpUpdates = device.BufferUpdates.Where(u => u.ByteLength == 64).ToArray();
        Assert.Equal(2, vpUpdates.Length);
        Assert.NotEqual(vpUpdates[0].Handle, vpUpdates[1].Handle);
        Assert.False(vpUpdates[0].Data.AsSpan().SequenceEqual(vpUpdates[1].Data));
    }

    [Fact]
    public void SharedPerDrawCompatibleSubsetMerge_UploadsOncePerDrawAcrossStagesAndIsolatesConflicts()
    {
        const int perDrawSize = 688;
        // VS reflects ObjectToWorld (offset 0) + WorldTransformParams (offset 128).
        var vsPerDraw = new ShaderPreviewBuffer(
            "UnityPerDraw",
            Slot: 1,
            Size: perDrawSize,
            Parameters:
            [
                new ShaderPreviewParameter("unity_ObjectToWorld", 0, 4, 4, true, 1, 0),
                new ShaderPreviewParameter("unity_WorldTransformParams", 0, 1, 4, false, 1, 128)
            ]);
        // PS reflects disjoint subset: LightmapST (offset 144) + RenderingLayer (offset 256) in the SAME 688B UnityPerDraw struct.
        var psPerDraw = new ShaderPreviewBuffer(
            "UnityPerDraw",
            Slot: 2,
            Size: perDrawSize,
            Parameters:
            [
                new ShaderPreviewParameter("unity_LightmapST", 0, 1, 4, false, 1, 144),
                new ShaderPreviewParameter("unity_RenderingLayer", 5, 1, 4, false, 1, 256)
            ]);
        // Conflicting layout: puts unity_WorldToObject at offset 0 (clashes with unity_ObjectToWorld at offset 0).
        var conflictingPerDraw = new ShaderPreviewBuffer(
            "UnityPerDraw",
            Slot: 1,
            Size: perDrawSize,
            Parameters:
            [
                new ShaderPreviewParameter("unity_WorldToObject", 0, 4, 4, true, 1, 0)
            ]);

        using var device = new BufferTrackingPreviewDevice();
        using var renderer = new D3D11ShaderPreviewRenderer.SceneRenderer(device);

        renderer.AddMaterial(1, CreateSyntheticUrpScene("Test/MergedPerDrawMat1", [vsPerDraw], [psPerDraw]));
        renderer.AddMaterial(2, CreateSyntheticUrpScene("Test/MergedPerDrawMat2", [vsPerDraw], [psPerDraw]));
        // Disjoint VS + PS subsets across 2 materials must collapse to a SINGLE SharedPerDraw GPU buffer.
        Assert.Equal(1, renderer.SharedPerDrawBaseCount);

        // Adding a material with a conflicting parameter at offset 0 must NOT merge into the first entry.
        renderer.AddMaterial(3, CreateSyntheticUrpScene("Test/ConflictingPerDrawMat", [conflictingPerDraw], []));
        Assert.Equal(2, renderer.SharedPerDrawBaseCount);

        AddUnitTriangleMesh(renderer, meshKey: 1);

        var world = NumericsMatrix4x4.CreateTranslation(3f, -2f, 7f);
        var draw = new Scene3DShaderDraw(
            ItemIndex: 0,
            MaterialKey: 1,
            MeshKey: 1,
            WorldUnity: world,
            ViewDepth: 5f,
            ReceiveShadows: 1,
            RenderingLayerMask: 0x00000015u);

        var eye = new NumericsVector3(0f, 2f, 5f);
        var view = NumericsMatrix4x4.CreateLookAt(eye, NumericsVector3.Zero, NumericsVector3.UnitY);
        var proj = NumericsMatrix4x4.CreatePerspectiveFieldOfView(MathF.PI / 3f, 1f, 0.1f, 500f);
        var options = Scene3DShaderRenderOptions.UnifiedDefault with { RequireCpuReadback = false, EnableShadows = false, EnableSkybox = false };

        device.ResetFrameLogs();
        renderer.Render([draw], view, proj, eye, 64, 64, 0f, CancellationToken.None, options, cameraNear: 0.1f, cameraFar: 500f);

        // Single draw with both VS (slot 1) and PS (slot 2) reading UnityPerDraw must upload ONCE (not twice).
        var perDrawUpdates = device.BufferUpdates.Where(u => u.ByteLength == perDrawSize).ToArray();
        Assert.Single(perDrawUpdates);
        Assert.Single(device.BoundVertexCbsByDraw);
        Assert.Single(device.BoundPixelCbsByDraw);
        Assert.Equal(device.BoundVertexCbsByDraw[0][1], device.BoundPixelCbsByDraw[0][2]);

        // Both VS fields (ObjectToWorld + WorldTransformParams) and PS fields (RenderingLayer) must be exact in the single uploaded buffer.
        byte[] uploaded = perDrawUpdates[0].Data;
        var uploadedWorld = MemoryMarshal.Read<NumericsMatrix4x4>(uploaded.AsSpan(0, 64));
        Assert.Equal(world, uploadedWorld);
        var uploadedTransformParams = MemoryMarshal.Read<NumericsVector4>(uploaded.AsSpan(128, 16));
        Assert.Equal(new NumericsVector4(0f, 0f, 0f, 1f), uploadedTransformParams);
        uint uploadedLayerMask = BinaryPrimitives.ReadUInt32LittleEndian(uploaded.AsSpan(256, 4));
        Assert.Equal(0x00000015u, uploadedLayerMask);

        var createdPerDrawHandles = device.CreatedBuffers
            .Where(b => b.ByteLength == perDrawSize)
            .Select(b => b.Handle)
            .ToArray();
        Assert.Equal(2, createdPerDrawHandles.Length);
        renderer.Dispose();
        foreach (var h in createdPerDrawHandles)
        {
            Assert.Contains(h, device.DestroyedBuffers);
        }
    }

    [Fact]
    public void D3D11DynamicConstantBuffer_UsesWriteDiscardAndRendersIdenticallyAcrossMultipleUpdates()
    {
        if (!D3D11PreviewDevice.IsSupportedOnCurrentHost())
        {
            return;
        }

        using var device = new D3D11PreviewDevice();
        Span<NumericsVector4> initial = [new NumericsVector4(0f, 0f, 0f, 1f)];
        var mutableCb = device.CreateBuffer<NumericsVector4>(initial, PreviewBufferKind.Constant, mutable: true);
        var staticCb = device.CreateBuffer<NumericsVector4>(initial, PreviewBufferKind.Constant, mutable: false);
        var mutableVb = device.CreateBuffer<NumericsVector4>(initial, PreviewBufferKind.Vertex, mutable: true);

        Assert.True(device.IsBufferDynamic(mutableCb));
        Assert.False(device.IsBufferDynamic(staticCb));
        Assert.False(device.IsBufferDynamic(mutableVb));

        var target = device.CreateTexture(new PreviewTextureDesc(
            Width: 16,
            Height: 16,
            Format: PreviewTextureFormat.Rgba8Unorm,
            Usage: PreviewTextureUsage.RenderTarget | PreviewTextureUsage.CopySource));
        var pipeline = device.CreateGraphicsPipeline(new PreviewGraphicsPipelineDesc(
            Vertex: SceneRendererBuiltinShaders.CreateStage(SceneRendererBuiltinShaders.FullscreenVs),
            Fragment: SceneRendererBuiltinShaders.CreateStage(BuildSolidColorCb0PsDxbc()),
            State: new ShaderPreviewState
            {
                Cull = ShaderPreviewCull.Off,
                ZTest = ShaderPreviewDepth.Always,
                ZWrite = false,
                Blend = false
            },
            VertexAttributes: SceneRendererBuiltinShaders.FullscreenVertexAttributes,
            VertexStride: 0));

        (NumericsVector4 Input, byte R, byte G, byte B)[] cases =
        [
            (new NumericsVector4(1f, 0f, 0f, 1f), 255, 0, 0),
            (new NumericsVector4(0f, 1f, 0f, 1f), 0, 255, 0),
            (new NumericsVector4(0f, 0f, 1f, 1f), 0, 0, 255)
        ];

        device.SetRenderPass(new PreviewRenderPassDesc(target, default, pipeline, 0, 0, 16, 16));
        device.SetTopology(PreviewPrimitiveTopology.TriangleList);
        device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, 0, mutableCb);

        foreach (var (color, expectedR, expectedG, expectedB) in cases)
        {
            device.UpdateBuffer<NumericsVector4>(mutableCb, [color]);
            device.DrawVertices(3);
            byte[] pixels = device.ReadPixels(target, 16, 16, PreviewTextureFormat.Rgba8Unorm);
            int center = (8 * 16 + 8) * 4;
            Assert.Equal(expectedR, pixels[center]);
            Assert.Equal(expectedG, pixels[center + 1]);
            Assert.Equal(expectedB, pixels[center + 2]);
            Assert.Equal((byte)255, pixels[center + 3]);
        }

        device.DestroyBuffer(mutableCb);
        device.DestroyBuffer(staticCb);
        device.DestroyBuffer(mutableVb);
        device.DestroyTexture(target);
    }

    private static ShaderPreviewBuffer CreateAdditionalLightsBuffer(int slot) =>
        new(
            "AdditionalLights",
            Slot: slot,
            Size: 24576,
            Parameters:
            [
                new ShaderPreviewParameter("_AdditionalLightsPosition", 0, 1, 4, false, 256, 0),
                new ShaderPreviewParameter("_AdditionalLightsColor", 0, 1, 4, false, 256, 4096),
                new ShaderPreviewParameter("_AdditionalLightsAttenuation", 0, 1, 4, false, 256, 8192),
                new ShaderPreviewParameter("_AdditionalLightsSpotDir", 0, 1, 4, false, 256, 12288),
                new ShaderPreviewParameter("_AdditionalLightsOcclusionProbes", 0, 1, 4, false, 256, 16384),
                new ShaderPreviewParameter("_AdditionalLightsLayerMasks", 0, 1, 4, false, 256, 20480)
            ]);

    private static LegacyShaderPreviewPass CreatePass(
        string passName,
        string lightMode,
        ShaderPreviewBuffer[] vertexBuffers,
        ShaderPreviewBuffer[] fragmentBuffers)
    {
        var state = new ShaderPreviewState
        {
            Cull = ShaderPreviewCull.Off,
            ZTest = ShaderPreviewDepth.LEqual,
            ZWrite = true,
            Blend = false
        };
        return new LegacyShaderPreviewPass(
            passName,
            passName,
            lightMode,
            [],
            state,
            new ShaderPreviewStage(SceneRendererBuiltinShaders.ShadowCasterOpaqueVs, vertexBuffers, []),
            new ShaderPreviewStage(SceneRendererBuiltinShaders.ShadowCasterOpaquePs, fragmentBuffers, []));
    }

    private static ShaderPreviewScene CreateSyntheticUrpScene(
        string name,
        ShaderPreviewBuffer[] vertexBuffers,
        ShaderPreviewBuffer[] fragmentBuffers,
        Dictionary<string, NumericsVector4>? materialValues = null)
    {
        var pass = CreatePass("Forward", "UniversalForward", vertexBuffers, fragmentBuffers);
        var light = new ShaderPreviewLight(NumericsVector3.Normalize(new NumericsVector3(0.3f, 0.8f, 0.5f)), NumericsVector3.One);
        return new ShaderPreviewScene(
            name,
            ShaderPreviewGeometry.Sphere,
            IsAnimated: false,
            Operations: [new ShaderPreviewDraw(pass, light)],
            AmbientLinear: new NumericsVector3(0.1f),
            Lights: [light],
            Values: materialValues ?? new Dictionary<string, NumericsVector4>(StringComparer.Ordinal),
            Textures: new Dictionary<string, ShaderPreviewTexture>(StringComparer.Ordinal),
            UnusedMaterialKeywords: [],
            LightingPass: BuiltInLightingPass.None,
            ImageEffect: null,
            CameraTextures: new HashSet<string>(StringComparer.Ordinal))
        {
            SerializedShader = true,
            UniversalPipeline = true,
            PipelineKind = RenderPipelineKind.Urp,
            PipelineProvider = UrpRenderPipelineProvider.Instance,
            RenderQueue = 2000
        };
    }

    private static void AddUnitTriangleMesh(D3D11ShaderPreviewRenderer.SceneRenderer renderer, int meshKey)
    {
        var vertices = new ShaderPreviewRenderer.Vertex[3]
        {
            new(new(-1f, -1f, -3f, 1f), NumericsVector4.UnitZ, NumericsVector4.UnitX, NumericsVector4.One, NumericsVector4.Zero, BlendWeights: NumericsVector4.UnitX),
            new(new(1f, -1f, -3f, 1f), NumericsVector4.UnitZ, NumericsVector4.UnitX, NumericsVector4.One, NumericsVector4.Zero, BlendWeights: NumericsVector4.UnitX),
            new(new(0f, 1f, -3f, 1f), NumericsVector4.UnitZ, NumericsVector4.UnitX, NumericsVector4.One, NumericsVector4.Zero, BlendWeights: NumericsVector4.UnitX)
        };
        renderer.AddMesh(meshKey, vertices, [0u, 1u, 2u]);
    }

    private static NumericsVector4 ReadVector4(byte[] data, int offset) =>
        MemoryMarshal.Read<NumericsVector4>(data.AsSpan(offset, 16));

    private static void WriteVectorArrayReferenceScalar(
        Span<byte> dest,
        int offset,
        byte columns,
        int arraySize,
        NumericsVector4[] source,
        NumericsVector4 fallback)
    {
        for (int elem = 0; elem < arraySize; elem++)
        {
            int pos = offset + elem * 16;
            if (pos + columns * 4 > dest.Length) break;
            var v = elem < source.Length ? source[elem] : fallback;
            if (columns >= 1) BinaryPrimitives.WriteSingleLittleEndian(dest.Slice(pos, 4), v.X);
            if (columns >= 2) BinaryPrimitives.WriteSingleLittleEndian(dest.Slice(pos + 4, 4), v.Y);
            if (columns >= 3) BinaryPrimitives.WriteSingleLittleEndian(dest.Slice(pos + 8, 4), v.Z);
            if (columns >= 4) BinaryPrimitives.WriteSingleLittleEndian(dest.Slice(pos + 12, 4), v.W);
        }
    }

    private static byte[] BuildSolidColorCb0PsDxbc()
    {
        byte[] isgn = BuildSignatureChunk([("SV_Position", 0, 1, 3, 0, 15), ("TEXCOORD", 0, 0, 3, 1, 3)]);
        byte[] osgn = BuildSignatureChunk([("SV_Target", 0, 0, 3, 0, 15)]);
        uint[] words =
        [
            ((uint)ShaderPreviewProgramKind.Pixel << 16) | 0x0040u, 0u,
            // dcl_constantbuffer cb0[1], immediateIndexed
            (4u << 24) | 89u, (2u << 20) | (8u << 12), 0u, 1u,
            // dcl_output o0.xyzw
            (3u << 24) | 101u, (1u << 20) | (2u << 12) | (0xFu << 4) | 2u, 0u,
            // mov o0.xyzw, cb0[0].xyzw
            (6u << 24) | 54u, (1u << 20) | (2u << 12) | (0xFu << 4) | 2u, 0u, (2u << 20) | (8u << 12) | (0xE4u << 4) | (1u << 2) | 2u, 0u, 0u,
            // ret
            (1u << 24) | 62u
        ];
        words[1] = (uint)words.Length;
        byte[] shdr = new byte[words.Length * 4];
        for (int i = 0; i < words.Length; i++)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(shdr.AsSpan(i * 4), words[i]);
        }
        return PackDxbc([("ISGN", isgn), ("OSGN", osgn), ("SHDR", shdr)]);

        static byte[] BuildSignatureChunk((string Semantic, uint Index, uint SysVal, uint CompType, uint Reg, byte Mask)[] entries)
        {
            using var ms = new MemoryStream();
            using var bw = new BinaryWriter(ms, Encoding.ASCII, leaveOpen: true);
            bw.Write((uint)entries.Length);
            bw.Write(8u);
            int stringBase = 8 + entries.Length * 24;
            var strings = new List<byte>();
            var offsets = new uint[entries.Length];
            for (int i = 0; i < entries.Length; i++)
            {
                offsets[i] = (uint)(stringBase + strings.Count);
                strings.AddRange(Encoding.ASCII.GetBytes(entries[i].Semantic));
                strings.Add(0);
            }
            for (int i = 0; i < entries.Length; i++)
            {
                bw.Write(offsets[i]);
                bw.Write(entries[i].Index);
                bw.Write(entries[i].SysVal);
                bw.Write(entries[i].CompType);
                bw.Write(entries[i].Reg);
                bw.Write(entries[i].Mask);
                bw.Write(entries[i].Mask);
                bw.Write((ushort)0);
            }
            bw.Write(strings.ToArray());
            while (ms.Length % 4 != 0) bw.Write((byte)0);
            return ms.ToArray();
        }

        static byte[] PackDxbc((string FourCc, byte[] Data)[] chunks)
        {
            int headerSize = 32 + chunks.Length * 4;
            int totalSize = headerSize + chunks.Sum(c => 8 + c.Data.Length);
            var bytes = new byte[totalSize];
            Encoding.ASCII.GetBytes("DXBC", bytes.AsSpan(0, 4));
            BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(20), 1u);
            BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(24), (uint)totalSize);
            BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(28), (uint)chunks.Length);
            int offset = headerSize;
            for (int i = 0; i < chunks.Length; i++)
            {
                BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(32 + i * 4), (uint)offset);
                Encoding.ASCII.GetBytes(chunks[i].FourCc, bytes.AsSpan(offset, 4));
                BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(offset + 4), (uint)chunks[i].Data.Length);
                chunks[i].Data.CopyTo(bytes.AsSpan(offset + 8));
                offset += 8 + chunks[i].Data.Length;
            }
            UrpRenderPipelineProvider.ComputeDxbcChecksum(bytes, bytes.AsSpan(4, 16));
            return bytes;
        }
    }

    private sealed class BufferTrackingPreviewDevice : IShaderPreviewDevice
    {
        public readonly record struct CreatedBufferRecord(GpuBufferHandle Handle, PreviewBufferKind Kind, int ByteLength, bool Mutable);
        public readonly record struct BufferUpdateRecord(GpuBufferHandle Handle, int ByteLength, byte[] Data);

        private int _nextId = 1;
        private readonly Dictionary<GpuBufferHandle, byte[]> _latestBufferData = new();
        private readonly Dictionary<int, GpuBufferHandle> _boundVertexCbs = new();
        private readonly Dictionary<int, GpuBufferHandle> _boundPixelCbs = new();

        public List<CreatedBufferRecord> CreatedBuffers { get; } = [];
        public List<BufferUpdateRecord> BufferUpdates { get; } = [];
        public HashSet<GpuBufferHandle> DestroyedBuffers { get; } = [];
        public List<Dictionary<int, GpuBufferHandle>> BoundVertexCbsByDraw { get; } = [];
        public List<Dictionary<int, GpuBufferHandle>> BoundPixelCbsByDraw { get; } = [];
        public List<Dictionary<int, byte[]>> BoundPixelCbSnapshotsByDraw { get; } = [];

        public void ResetFrameLogs()
        {
            BufferUpdates.Clear();
            BoundVertexCbsByDraw.Clear();
            BoundPixelCbsByDraw.Clear();
            BoundPixelCbSnapshotsByDraw.Clear();
        }

        public byte[]? GetLatestBufferData(GpuBufferHandle handle) =>
            _latestBufferData.TryGetValue(handle, out var data) ? data : null;

        public string BackendName => "BufferTracking";
        public ShaderPreviewBackendKind BackendKind => ShaderPreviewBackendKind.Direct3D11;
        public PreviewDeviceCapabilities Capabilities { get; } = new(
            true, true, true, true, true, true, true, 4, true, MaxTexture2DDimension: 16384);
        public IDisposable EnterContextScope() => NoOpScope.Instance;

        public GpuBufferHandle CreateBuffer(ReadOnlySpan<byte> initialData, PreviewBufferKind kind, bool mutable = false, int structureStride = 0)
        {
            var handle = new GpuBufferHandle(_nextId++);
            byte[] copy = initialData.ToArray();
            _latestBufferData[handle] = copy;
            CreatedBuffers.Add(new CreatedBufferRecord(handle, kind, initialData.Length, mutable));
            return handle;
        }

        public void UpdateBuffer(GpuBufferHandle buffer, ReadOnlySpan<byte> data)
        {
            byte[] copy = data.ToArray();
            _latestBufferData[buffer] = copy;
            BufferUpdates.Add(new BufferUpdateRecord(buffer, data.Length, copy));
        }

        public void DestroyBuffer(GpuBufferHandle buffer) => DestroyedBuffers.Add(buffer);
        public GpuComputeBufferHandle CreateComputeBuffer(int elementCount, int elementStride) => new(_nextId++);
        public GpuAppendBufferHandle CreateAppendBuffer(int capacity, int elementStride) => new(_nextId++);
        public GpuTextureHandle CreateTexture(PreviewTextureDesc desc, ReadOnlySpan<byte> initialData = default, ReadOnlySpan<PreviewTextureSubresource> subresources = default) => new(_nextId++);
        public void UpdateTexture2D(GpuTextureHandle texture, ReadOnlySpan<byte> pixels, int rowPitch, int arraySlice = 0, int mipLevel = 0) { }
        public GpuSamplerHandle CreateSampler(PreviewSamplerDesc desc) => new(_nextId++);
        public GpuGraphicsPipelineHandle CreateGraphicsPipeline(PreviewGraphicsPipelineDesc desc) => new(_nextId++);
        public GpuComputePipelineHandle CreateComputePipeline(PreviewComputePipelineDesc desc) => new(_nextId++);
        public void ClearBindings()
        {
            _boundVertexCbs.Clear();
            _boundPixelCbs.Clear();
        }
        public void ClearFrame(GpuTextureHandle colorTarget, GpuTextureHandle depthTarget, int size, bool showBackgroundPattern, float background = 0.18f, float depthValue = 1f) { }
        public void ClearColor(GpuTextureHandle colorTarget, NumericsVector4 color) { }
        public void ClearDepth(GpuTextureHandle depthTarget, float value, bool clearStencil = false) { }
        public void ClearComputeOutput(GpuComputeBufferHandle buffer) { }
        public void ClearComputeOutput(GpuTextureHandle texture) { }
        public void SetRenderPass(PreviewRenderPassDesc pass) { }
        public void SetGeometry(GpuBufferHandle vertexBuffer, GpuBufferHandle indexBuffer, int vertexStride, PreviewPrimitiveTopology topology) { }
        public void SetTopology(PreviewPrimitiveTopology topology) { }
        public void BindComputePipeline(GpuComputePipelineHandle pipeline) { }
        public void SetConstantBuffer(ShaderPreviewProgramKind stage, int slot, GpuBufferHandle buffer)
        {
            if (stage == ShaderPreviewProgramKind.Vertex)
            {
                _boundVertexCbs[slot] = buffer;
            }
            else if (stage == ShaderPreviewProgramKind.Pixel)
            {
                _boundPixelCbs[slot] = buffer;
            }
        }
        public void SetTexture(ShaderPreviewProgramKind stage, int slot, GpuTextureHandle texture) { }
        public void SetSampler(ShaderPreviewProgramKind stage, int slot, GpuSamplerHandle sampler) { }
        public void SetStructuredBuffer(ShaderPreviewProgramKind stage, int slot, GpuBufferHandle buffer) { }
        public void SetStructuredBuffer(ShaderPreviewProgramKind stage, int slot, GpuComputeBufferHandle buffer) { }
        public void SetStructuredBuffer(ShaderPreviewProgramKind stage, int slot, GpuAppendBufferHandle buffer) { }
        public void SetComputeOutput(int slot, GpuComputeBufferHandle buffer) { }
        public void SetComputeOutput(int slot, GpuTextureHandle texture) { }
        public void DrawIndexed(int indexCount, int startIndex = 0)
        {
            BoundVertexCbsByDraw.Add(new Dictionary<int, GpuBufferHandle>(_boundVertexCbs));
            BoundPixelCbsByDraw.Add(new Dictionary<int, GpuBufferHandle>(_boundPixelCbs));
            var snap = new Dictionary<int, byte[]>();
            foreach (var (slot, handle) in _boundPixelCbs)
            {
                if (_latestBufferData.TryGetValue(handle, out var bytes))
                {
                    snap[slot] = (byte[])bytes.Clone();
                }
            }
            BoundPixelCbSnapshotsByDraw.Add(snap);
        }
        public void DrawVertices(int vertexCount) { }
        public void DrawAppendPoints(GpuAppendBufferHandle appendBuffer) { }
        public void Dispatch(uint groupsX, uint groupsY, uint groupsZ) { }
        public void CopyColor(GpuTextureHandle source, GpuTextureHandle destination, bool resolveMultisample) { }
        public void CopySubresource(GpuTextureHandle source, int sourceMip, int sourceSlice, GpuTextureHandle destination, int destinationMip, int destinationSlice) { }
        public void RequireMultisampling(PreviewTextureFormat format, int sampleCount) { }
        public void RequireVertexRenderTargetArrayIndex() { }
        public byte[] ReadPixels(GpuTextureHandle source, int width, int height, PreviewTextureFormat format) =>
            new byte[width * height * PreviewTextureFormatInfo.GetBytesPerBlock(format)];
        public void Dispose() { }
        private sealed class NoOpScope : IDisposable { public static readonly NoOpScope Instance = new(); public void Dispose() { } }
    }
}

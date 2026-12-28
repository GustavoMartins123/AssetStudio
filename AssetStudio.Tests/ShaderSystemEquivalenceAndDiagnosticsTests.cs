#nullable enable
using System;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.Services.Dxbc;
using AssetStudio.Avalonia.Services.Dxil;
using AssetStudio.Avalonia.Services.Pipelines;
using AssetStudio.Avalonia.Services.Scene3DLoading;
using AssetStudio.Avalonia.Services.Shaders.Binding;
using AssetStudio.Avalonia.Services.Shaders.Keywords;
using AssetStudio.Avalonia.Services.Shaders.Preparation;
using AssetStudio.Avalonia.Services.Shaders.Reflection;
using AssetStudio.Avalonia.Services.Shaders.Rules;
using Xunit;
using NMatrix = System.Numerics.Matrix4x4;
using NVector2 = System.Numerics.Vector2;
using NVector3 = System.Numerics.Vector3;
using NVector4 = System.Numerics.Vector4;

namespace AssetStudio.Tests;

public sealed class ShaderSystemEquivalenceAndDiagnosticsTests
{
    public static IEnumerable<object[]> AllTwelveUnityFixturePaths()
    {
        yield return ["5.6/fixture/StandaloneWindows64/lz4/fixture"];
        yield return ["2017.4/fixture/StandaloneWindows64/lz4/fixture"];
        yield return ["2018.4/fixture/StandaloneWindows64/lz4/fixture"];
        yield return ["2019.4/fixture/StandaloneWindows64/lz4/fixture"];
        yield return ["2020.3/fixture/StandaloneWindows64/lz4/fixture"];
        yield return ["2021.3/fixture/StandaloneWindows64/lz4/fixture"];
        yield return ["2022.3/fixture/StandaloneWindows64/lz4/fixture"];
        yield return ["6000.0/fixture/StandaloneWindows64/lz4/fixture"];
        yield return ["6000.3/fixture/StandaloneWindows64/lz4/fixture"];
        yield return ["6000.5/fixture/StandaloneWindows64/lz4/fixture"];
        yield return ["6000.7/fixture/StandaloneWindows64/lz4/fixture"];
        yield return ["7000.0.0a22/fixture/StandaloneWindows64/lz4/fixture"];
    }

    [Theory]
    [MemberData(nameof(AllTwelveUnityFixturePaths))]
    public void RealUnityCorpus_AllTwelveVersions_SingleAndBatchPreparationMaintainExactParityAndMissingMaterialDiagnostics(
        string relativeFixture)
    {
        string fixturePath = UnityFixtureCorpus.File(relativeFixture);
        using var manager = new AssetsManager { LazyLoading = true };
        manager.LoadFiles(fixturePath);

        var filePathByFileName = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var sf in manager.assetsFileList)
        {
            filePathByFileName[sf.fileName] = fixturePath;
        }

        var handles = manager.ProjectIndex.GetHandles().ToArray();
        var materialHandles = handles
            .Where(static h => h.Type == ClassIDType.Material)
            .OrderBy(static h => h.Name ?? string.Empty, StringComparer.Ordinal)
            .ThenBy(static h => h.PathID)
            .ToArray();
        Assert.NotEmpty(materialHandles);

        var snapshot = new Scene3DPreviewSnapshot { SceneTitle = relativeFixture };
        var sharedOptions = Scene3DShaderPrepareOptions.Default;

        using var singleSession = new Scene3DShaderAssetSession(
            manager,
            fn => filePathByFileName.TryGetValue(fn, out string? p) ? p : null);
        using var batchSession = new Scene3DShaderAssetSession(
            manager,
            fn => filePathByFileName.TryGetValue(fn, out string? p) ? p : null);

        var singleCache = new ShaderPreviewSceneCache();
        var batchCache = new ShaderPreviewSceneCache();

        var singleResults = new Dictionary<int, (PreparedScene3DShaderMaterial? Prepared, Exception? Error)>();
        var batchRequests = new List<Scene3DShaderMaterialBatchRequest>();
        var duplicateMap = new List<(int OriginalReqIdx, int DuplicateReqIdx)>();
        int validDirectMaterialCount = 0;

        for (int i = 0; i < materialHandles.Length; i++)
        {
            var mat = Assert.IsType<Material>(manager.ResolveHandle(materialHandles[i]));
            string matName = mat.m_Name ?? string.Empty;

            if (TryResolveMaterialShader(mat, manager) is { } shader)
            {
                ShaderPreviewScene? isolated = null;
                Exception? isolatedEx = null;
                try
                {
                    isolated = ShaderPreviewService.Prepare(
                        shader,
                        mat,
                        static (_, _) => { },
                        manager.ResolveHandle,
                        CancellationToken.None,
                        cache: new ShaderPreviewSceneCache());
                }
                catch (Exception ex) when (ex is NotSupportedException or InvalidDataException)
                {
                    isolatedEx = ex;
                }

                ShaderPreviewScene? scene3d = null;
                Exception? scene3dEx = null;
                try
                {
                    scene3d = ShaderPreviewService.PrepareForScene3D(
                        shader,
                        mat,
                        static (_, _) => { },
                        manager.ResolveHandle,
                        CancellationToken.None,
                        cache: new ShaderPreviewSceneCache(),
                        sceneOptions: sharedOptions);
                }
                catch (Exception ex) when (ex is NotSupportedException or InvalidDataException)
                {
                    scene3dEx = ex;
                }

                if (isolatedEx != null)
                {
                    Assert.NotNull(scene3dEx);
                    Assert.Equal(isolatedEx.GetType(), scene3dEx!.GetType());
                }
                else
                {
                    Assert.Null(scene3dEx);
                    Assert.NotNull(isolated);
                    Assert.NotNull(scene3d);
                    Assert.NotEmpty(isolated!.Operations.OfType<ShaderPreviewDraw>());
                    Assert.NotEmpty(scene3d!.Operations.OfType<ShaderPreviewDraw>());
                    Assert.Equal(isolated.ShaderName, scene3d.ShaderName);
                    Assert.Equal(isolated.PipelineKind, scene3d.PipelineKind);
                }
                validDirectMaterialCount++;
            }

            var item = new Scene3DRenderItem
            {
                Index = i,
                Name = matName,
                MaterialName = matName,
                MaterialSourceFileName = mat.assetsFile.fileName,
                SourceFileName = mat.assetsFile.fileName,
                MaterialPathId = mat.m_PathID
            };

            PreparedScene3DShaderMaterial? singlePrepared = null;
            Exception? singleError = null;
            try
            {
                singlePrepared = singleSession.TryPrepareMaterial(snapshot, item, singleCache, CancellationToken.None, sharedOptions);
            }
            catch (Exception ex) when (ex is NotSupportedException or InvalidDataException)
            {
                singleError = ex;
            }
            singleResults[i] = (singlePrepared, singleError);

            int reqIdx = batchRequests.Count;
            batchRequests.Add(new Scene3DShaderMaterialBatchRequest(reqIdx, item, sharedOptions));

            // Add duplicate request sharing the exact options instance to exercise dedup fan-out.
            int dupIdx = batchRequests.Count;
            var dupItem = new Scene3DRenderItem
            {
                Index = 1000 + i,
                Name = matName,
                MaterialName = matName,
                MaterialSourceFileName = mat.assetsFile.fileName,
                SourceFileName = mat.assetsFile.fileName,
                MaterialPathId = mat.m_PathID
            };
            batchRequests.Add(new Scene3DShaderMaterialBatchRequest(dupIdx, dupItem, sharedOptions));
            duplicateMap.Add((reqIdx, dupIdx));
        }

        // Append missing-material request to verify per-material diagnostic preservation in both single and batch paths.
        var missingItem = new Scene3DRenderItem
        {
            Index = 9999,
            Name = $"MissingMat_{relativeFixture}",
            ShaderName = "Custom/UnloadedShader",
            MaterialName = $"MissingMat_{relativeFixture}",
            MaterialSourceFileName = "CAB-missing-material-file",
            SourceFileName = "CAB-missing-material-file",
            MaterialPathId = 777777L
        };
        Assert.Null(singleSession.TryPrepareMaterial(snapshot, missingItem, singleCache, CancellationToken.None, sharedOptions));
        int missingBatchReqIdx = batchRequests.Count;
        batchRequests.Add(new Scene3DShaderMaterialBatchRequest(missingBatchReqIdx, missingItem, sharedOptions));

        var batchResults = new ConcurrentDictionary<int, (PreparedScene3DShaderMaterial? Prepared, Exception? Error)>();
        batchSession.TryPrepareMaterialBatch(
            snapshot,
            batchRequests,
            batchCache,
            (reqIdx, prepared, error) => batchResults[reqIdx] = (prepared, error),
            CancellationToken.None,
            maxDegreeOfParallelism: 4);

        Assert.True(validDirectMaterialCount >= 1, $"Expected at least 1 resolvable material in {relativeFixture}.");
        Assert.Equal(batchRequests.Count, batchResults.Count);

        for (int i = 0; i < materialHandles.Length; i++)
        {
            var (origIdx, dupIdx) = duplicateMap[i];
            var (singlePrepared, singleErr) = singleResults[i];
            var (batchOrig, origErr) = batchResults[origIdx];
            var (batchDup, dupErr) = batchResults[dupIdx];

            if (singleErr != null)
            {
                Assert.NotNull(origErr);
                Assert.NotNull(dupErr);
                Assert.Equal(singleErr.GetType(), origErr!.GetType());
                Assert.Equal(singleErr.GetType(), dupErr!.GetType());
                continue;
            }

            Assert.Null(origErr);
            Assert.Null(dupErr);

            if (singlePrepared == null)
            {
                Assert.Null(batchOrig);
                Assert.Null(batchDup);
                continue;
            }

            Assert.NotNull(batchOrig);
            Assert.NotNull(batchDup);
            AssertPreparedMaterialParity(singlePrepared, batchOrig!);
            AssertPreparedMaterialParity(batchOrig!, batchDup!);
        }

        Assert.Null(batchResults[missingBatchReqIdx].Prepared);
        Assert.Null(batchResults[missingBatchReqIdx].Error);

        var singleSummary = singleSession.GetShaderFallbackSummary();
        var batchSummary = batchSession.GetShaderFallbackSummary();
        Assert.DoesNotContain(singleSummary.FallbackEntries, static e => e.MaterialName == "<missing-material>");
        Assert.DoesNotContain(batchSummary.FallbackEntries, static e => e.MaterialName == "<missing-material>");
        Assert.Contains(singleSummary.FallbackEntries, e => e.MaterialName == missingItem.Name && e.Kind == ShaderPreviewFallbackKind.BasicFallback);
        Assert.Contains(batchSummary.FallbackEntries, e => e.MaterialName == missingItem.Name && e.Kind == ShaderPreviewFallbackKind.BasicFallback);
    }

    [Fact]
    public void PrepareCore_EvaluationOrderInvariants_ColorSpaceHdrpDeferredVectorsInvalidKeywordsAnimationAndFastFail()
    {
        // 1. sRGB->Linear conversion skips [HDR] and [Gamma] properties while converting normal color properties.
        var colorShader = CreateShaderWithColorProperties(
            ("_BaseColor", SerializedPropertyFlag.None, []),
            ("_EmissionColor", SerializedPropertyFlag.HDR, []),
            ("_GammaColor", SerializedPropertyFlag.Gamma, []),
            ("_AttrHdrColor", SerializedPropertyFlag.None, ["HDR"]),
            ("_AttrGammaColor", SerializedPropertyFlag.None, ["Gamma"]));

        var srgbInput = new NVector4(0.5f, 0.25f, 0.75f, 0.8f);
        var values = new Dictionary<string, NVector4>(StringComparer.Ordinal)
        {
            ["_BaseColor"] = srgbInput,
            ["_EmissionColor"] = srgbInput,
            ["_GammaColor"] = srgbInput,
            ["_AttrHdrColor"] = srgbInput,
            ["_AttrGammaColor"] = srgbInput
        };
        ShaderPreviewService.ConvertMaterialColorsToLinear(colorShader, values);

        Assert.True(values["_BaseColor"].X < 0.25f, "Standard color property must convert sRGB 0.5 -> ~0.214 linear.");
        Assert.Equal(srgbInput.W, values["_BaseColor"].W, 5);
        Assert.Equal(srgbInput, values["_EmissionColor"]);
        Assert.Equal(srgbInput, values["_GammaColor"]);
        Assert.Equal(srgbInput, values["_AttrHdrColor"]);
        Assert.Equal(srgbInput, values["_AttrGammaColor"]);

        // 2. HDRP deferred ShaderVectors injection ONLY injects reflected CB parameters; non-HDRP uses TryAdd without overwriting material values.
        var hdrpStage = new ShaderPreviewStage(
            BuildMinimalDxbcWithSingleCbRead(slot: 0, register: 0),
            [new ShaderPreviewBuffer("ShaderVariablesGlobal", 0, 32, [new ShaderPreviewParameter("_ReflectedGlobal", 0, 1, 4, false, 1, 0)])],
            []);
        var hdrpPass = new StubPassDef("ForwardOnly", "ForwardOnly", new ShaderPreviewState(), [([], hdrpStage)], [([], hdrpStage)]);
        var hdrpSub = new ShaderPreviewSubShader(
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["RenderPipeline"] = "HDRenderPipeline" },
            "",
            [hdrpPass]);
        var hdrpReader = new StubShaderPreviewReader("HDRP/Lit", [hdrpSub]);

        var sceneVectors = new Dictionary<string, NVector4>(StringComparer.Ordinal)
        {
            ["_ReflectedGlobal"] = new(7f, 8f, 9f, 1f),
            ["_UnreflectedNoiseGlobal"] = new(99f, 99f, 99f, 1f),
            ["_MaterialOwned"] = new(42f, 0f, 0f, 1f)
        };
        var hdrpOptions = Scene3DShaderPrepareOptions.Default with
        {
            ScenePipeline = RenderPipelineKind.Hdrp,
            ShaderVectors = sceneVectors
        };
        var hdrpScene = ShaderPreviewService.PrepareFromReader(
            hdrpReader,
            sceneCameraTextures: true,
            cache: new ShaderPreviewSceneCache(),
            sceneOptions: hdrpOptions);
        Assert.Equal(new NVector4(7f, 8f, 9f, 1f), hdrpScene.Values["_ReflectedGlobal"]);
        Assert.False(hdrpScene.Values.ContainsKey("_UnreflectedNoiseGlobal"));

        var urpStage = new ShaderPreviewStage(BuildMinimalDxbcWithoutCbReads(), [], []);
        var urpPass = new StubPassDef("UniversalForward", "UniversalForward", new ShaderPreviewState(), [([], urpStage)], [([], urpStage)]);
        var urpSub = new ShaderPreviewSubShader(
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["RenderPipeline"] = "UniversalPipeline" },
            "",
            [urpPass]);
        var urpReader = new StubShaderPreviewReader(
            "Universal Render Pipeline/Lit",
            [urpSub],
            initialValues: new Dictionary<string, NVector4>(StringComparer.Ordinal) { ["_MaterialOwned"] = new(1f, 2f, 3f, 1f) });
        var urpOptions = Scene3DShaderPrepareOptions.Default with
        {
            ScenePipeline = RenderPipelineKind.Urp,
            ShaderVectors = sceneVectors
        };
        var urpScene = ShaderPreviewService.PrepareFromReader(
            urpReader,
            sceneCameraTextures: true,
            cache: new ShaderPreviewSceneCache(),
            sceneOptions: urpOptions);
        Assert.Equal(new NVector4(1f, 2f, 3f, 1f), urpScene.Values["_MaterialOwned"]);
        Assert.Equal(new NVector4(99f, 99f, 99f, 1f), urpScene.Values["_UnreflectedNoiseGlobal"]);

        // 3. Dual m_InvalidKeywords subtraction overrides provider defaults (e.g., Built-in DIRECTIONAL).
        var builtInStage = new ShaderPreviewStage(BuildMinimalDxbcWithoutCbReads(), [], []);
        var builtInPass = new StubPassDef(
            "ForwardBase",
            "ForwardBase",
            new ShaderPreviewState(),
            VertexVariants: [([], builtInStage), (["DIRECTIONAL"], builtInStage)],
            PixelVariants: [([], builtInStage), (["DIRECTIONAL"], builtInStage)]);
        var builtInSub = new ShaderPreviewSubShader(new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase), "", [builtInPass]);
        var builtInReader = new StubShaderPreviewReader("Custom/BuiltInInvalidKw", [builtInSub]);
        var matDisablingDirectional = CreateSyntheticMaterial("NoDirectionalMat", validKeywords: ["DIRECTIONAL"], invalidKeywords: ["DIRECTIONAL"]);

        var builtInScene = ShaderPreviewService.PrepareFromReader(
            builtInReader,
            material: matDisablingDirectional,
            cache: new ShaderPreviewSceneCache());
        var builtInDraw = Assert.Single(builtInScene.Operations.OfType<ShaderPreviewDraw>());
        Assert.DoesNotContain("DIRECTIONAL", builtInDraw.Pass.Keywords);

        // 4. Animation flag excludes ShadowCaster and ForwardAdd passes even if they read _Time.
        var staticStage = new ShaderPreviewStage(BuildMinimalDxbcWithoutCbReads(), [], []);
        var animatedTimeStage = new ShaderPreviewStage(
            BuildMinimalDxbcWithSingleCbRead(slot: 0, register: 0),
            [new ShaderPreviewBuffer("UnityPerFrame", 0, 16, [new ShaderPreviewParameter("_Time", 0, 1, 4, false, 1, 0)])],
            []);
        var animMainPass = new StubPassDef("ForwardBase", "ForwardBase", new ShaderPreviewState(), [([], staticStage)], [([], staticStage)]);
        var animShadowPass = new StubPassDef("ShadowCaster", "ShadowCaster", new ShaderPreviewState(), [([], animatedTimeStage)], [([], animatedTimeStage)]);
        var animAddPass = new StubPassDef("ForwardAdd", "ForwardAdd", new ShaderPreviewState(), [([], animatedTimeStage)], [([], animatedTimeStage)]);
        var animSub = new ShaderPreviewSubShader(
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
            "",
            [animMainPass, animShadowPass, animAddPass]);
        var animReader = new StubShaderPreviewReader("Custom/StaticMainAnimatedAux", [animSub]);

        var animScene = ShaderPreviewService.PrepareFromReader(
            animReader,
            sceneCameraTextures: true,
            cache: new ShaderPreviewSceneCache(),
            sceneOptions: Scene3DShaderPrepareOptions.Default);
        Assert.False(animScene.IsAnimated);
        Assert.NotNull(animScene.ShadowCasterDraw);
        Assert.NotNull(animScene.ForwardAddDraw);

        // 5. Fatal program-blob exception fast-fails immediately on first PreparePass attempt without enumerating all variants.
        var fatalPass = new StubPassDef(
            "UniversalForward",
            "UniversalForward",
            new ShaderPreviewState(),
            VertexVariants:
            [
                ([], staticStage),
                (["KW_A"], staticStage),
                (["KW_B"], staticStage),
                (["KW_C"], staticStage)
            ],
            PixelVariants:
            [
                ([], staticStage),
                (["KW_A"], staticStage),
                (["KW_B"], staticStage),
                (["KW_C"], staticStage)
            ]);
        var fatalSub = new ShaderPreviewSubShader(
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["RenderPipeline"] = "UniversalPipeline" },
            "",
            [fatalPass]);
        var fatalReader = new StubShaderPreviewReader("Universal Render Pipeline/CorruptBlob", [fatalSub])
        {
            OnPreparePass = _ => throw ShaderPreviewReader.CreateFatalProgramBlobException("Corrupted LZ4 shader program blob.")
        };

        var fatalEx = Assert.Throws<NotSupportedException>(() =>
            VariantPairMatcher.PrepareUniversalPassBestMatch(
                fatalReader,
                fatalSub,
                fatalPass,
                new HashSet<string>(StringComparer.Ordinal),
                new Dictionary<string, NVector4>(StringComparer.Ordinal)));
        Assert.Equal(1, fatalReader.PreparePassCallCount);
        Assert.True(ShaderPreviewReader.IsFatalProgramBlobException(fatalEx));
    }

    [Fact]
    public void LegacyShaderPreview_ConcurrentPreparation_IsThreadSafeUnderReaderLock()
    {
        using var manager = new AssetsManager { LazyLoading = true };
        manager.LoadFiles(UnityFixtureCorpus.File("5.6/fixture/StandaloneWindows64/lz4/fixture"));

        var shaderHandle = manager.ProjectIndex.GetHandles().First(static h => h.Type == ClassIDType.Shader);
        var shader = Assert.IsType<Shader>(manager.ResolveHandle(shaderHandle));
        var sharedCache = new ShaderPreviewSceneCache();
        var reader = sharedCache.GetOrAddReader(shader);

        var errors = new ConcurrentBag<Exception>();
        Parallel.For(0, 16, new ParallelOptions { MaxDegreeOfParallelism = 8 }, _ =>
        {
            try
            {
                var scene = ShaderPreviewService.PrepareFromReader(
                    reader,
                    cache: sharedCache);
                Assert.NotEmpty(scene.Operations.OfType<ShaderPreviewDraw>());
            }
            catch (Exception ex)
            {
                errors.Add(ex);
            }
        });

        Assert.Empty(errors);
    }

    [Fact]
    public void AllSevenPipelineAndShaderFamilyRules_EnforceExactPoliciesAndFailClosedBoundaries()
    {
        var emptyStage = new ShaderPreviewStage(BuildMinimalDxbcWithoutCbReads(), [], []);

        // 1. Built-in rules: ForwardBase/ForwardAdd/Deferred/PrepassFinal/VertexLM + IsUnsetCustomGlobal.
        Assert.True(BuiltInPipelineRules.IsBuiltInLightingLightMode("ForwardBase"));
        Assert.True(BuiltInPipelineRules.IsBuiltInLightingLightMode("ForwardAdd"));
        Assert.True(BuiltInPipelineRules.IsBuiltInLightingLightMode("Deferred"));
        Assert.True(BuiltInPipelineRules.IsBuiltInLightingLightMode("PrepassFinal"));
        Assert.True(BuiltInPipelineRules.IsBuiltInLightingLightMode("VertexLM"));

        var deferredOnlySub = new ShaderPreviewSubShader(
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
            "",
            [new StubPassDef("Deferred", "Deferred", new ShaderPreviewState(), [([], emptyStage)], [([], emptyStage)])]);
        Assert.True(BuiltInPipelineRules.IsDeferredOnlySubShader(deferredOnlySub));

        Assert.True(CustomShaderRules.IsUnsetCustomGlobal("$Globals", "customFloat", BuiltInRenderPipelineProvider.Instance, "Always"));
        Assert.False(CustomShaderRules.IsUnsetCustomGlobal("$Globals", "_CustomUnderscore", BuiltInRenderPipelineProvider.Instance, "Always"));
        Assert.True(CustomShaderRules.IsUnsetCustomGlobal("$Globals", "_CustomUnderscore", BuiltInRenderPipelineProvider.Instance, "ForwardBase"));
        Assert.False(CustomShaderRules.IsUnsetCustomGlobal("$Globals", "_MainLightColor", BuiltInRenderPipelineProvider.Instance, "ForwardBase"));
        Assert.False(CustomShaderRules.IsUnsetCustomGlobal("$Globals", "_CustomUnderscore", HdrpRenderPipelineProvider.Instance, "ForwardOnly"));

        // 2. LWRP rules: LightweightPipeline / LightweightForward / 80B additional lights / RenderPipelineKind.Urp compatibility.
        Assert.Equal(80, LwrpPipelineRules.AdditionalLightStructBytes);
        Assert.False(LwrpPipelineRules.SupportsForwardPlus);
        Assert.False(LwrpPipelineRules.SupportsDBufferDecals);
        Assert.False(LwrpPipelineRules.SupportsRenderingLayers);
        var lwrpPass = new StubPassDef("ForwardLit", "LightweightForward", new ShaderPreviewState(), [([], emptyStage)], [([], emptyStage)]);
        var lwrpSub = new ShaderPreviewSubShader(
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["RenderPipeline"] = "LightweightPipeline" },
            "",
            [lwrpPass]);
        var lwrpReader = new StubShaderPreviewReader("Lightweight Render Pipeline/Lit", [lwrpSub]);
        Assert.True(LwrpPipelineRules.IsLwrpSubShader(lwrpSub, lwrpReader.Name));
        Assert.Equal(RenderPipelineKind.Urp, RenderPipelineDetector.Detect(lwrpReader));

        // 3. URP rules: Forward+, Deferred UrpDeferredPassRequired fail-closed, DeferredPlus, Universal2D, DecalProjector, DepthNormalsOnly, primary forward fail never masked by SRPDefaultUnlit.
        var urpDecl = new HashSet<string>(StringComparer.Ordinal)
        {
            "_CLUSTER_LIGHT_LOOP", "_FORWARD_PLUS", "_REFLECTION_PROBE_ATLAS",
            "_DBUFFER_MRT3", "_DECAL_LAYERS", "_WRITE_RENDERING_LAYERS", "_SCREEN_SPACE_OCCLUSION"
        };
        var fpOpts = Scene3DShaderPrepareOptions.Default with
        {
            ScenePipeline = RenderPipelineKind.Urp,
            UrpSettings = new Scene3DUrpRendererSettings(RenderingMode: 2, DecalTechnique: 1, DBufferSurfaceData: 2, DecalLayers: true, SsaoEnabled: true)
        };
        Assert.True(UrpPipelineRules.ShouldPreferForwardPlus(RenderPipelineKind.Urp, urpDecl, fpOpts));
        var fpKw = new HashSet<string>(StringComparer.Ordinal);
        var fpAllowed = new HashSet<string>(StringComparer.Ordinal);
        UrpPipelineRules.ApplyForwardPlusKeywords(urpDecl, fpOpts.UrpSettings, fpKw, fpAllowed);
        UrpPipelineRules.ApplyProbesDecalsAndSsaoKeywords(urpDecl, fpOpts, preferForwardPlus: true, fpKw, fpAllowed);
        Assert.Contains("_CLUSTER_LIGHT_LOOP", fpKw);
        Assert.Contains("_REFLECTION_PROBE_ATLAS", fpKw);
        Assert.Contains("_DBUFFER_MRT3", fpKw);
        Assert.Contains("_DECAL_LAYERS", fpKw);
        Assert.Contains("_WRITE_RENDERING_LAYERS", fpKw);
        Assert.Contains("_SCREEN_SPACE_OCCLUSION", fpKw);

        var deferredOnlyPasses = new[] { new UrpPassDescriptor("GBuffer", "UniversalGBuffer") };
        var deferredFailDecision = UrpDeferredPipelineCoordinator.RouteMaterial(
            "DeferredMat", "URP/DeferredOnly", deferredOnlyPasses, isTransparent: false,
            UrpRenderingPathMode.DeferredPlus, deferredResolveAvailable: false);
        Assert.Equal(UrpDeferredRouteKind.DeferredPassRequiredDiagnostic, deferredFailDecision.Route);
        Assert.Equal(UrpDeferredPipelineCoordinator.DiagnosticDeferredPassRequired, deferredFailDecision.Diagnostic?.Code);

        // URP 2D, DecalProjector, DepthNormalsOnly pass selection
        var urp2dPass = new StubPassDef("Sprite2D", "Universal2D", new ShaderPreviewState(), [([], emptyStage)], [([], emptyStage)]);
        var urpDecalProjPass = new StubPassDef("DBufferProjector", "DBufferProjector", new ShaderPreviewState(), [([], emptyStage)], [([], emptyStage)]);
        var urpDepthNormalsOnlyPass = new StubPassDef("DepthNormalsOnly", "DepthNormalsOnly", new ShaderPreviewState(), [([], emptyStage)], [([], emptyStage)]);
        var urp2dSub = new ShaderPreviewSubShader(
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["RenderPipeline"] = "UniversalPipeline" },
            "",
            [urp2dPass]);
        var urp2dScene = ShaderPreviewService.PrepareFromReader(
            new StubShaderPreviewReader("Universal Render Pipeline/2D/Sprite-Lit-Default", [urp2dSub]),
            sceneCameraTextures: true,
            cache: new ShaderPreviewSceneCache(),
            sceneOptions: Scene3DShaderPrepareOptions.Default with { ScenePipeline = RenderPipelineKind.Urp, Use2DRenderer = true });
        Assert.Single(urp2dScene.Operations.OfType<ShaderPreviewDraw>());

        var urpDecalSub = new ShaderPreviewSubShader(
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["RenderPipeline"] = "UniversalPipeline" },
            "",
            [urpDecalProjPass]);
        var urpDecalScene = ShaderPreviewService.PrepareUrpDecalProjectorFromReader(
            new StubShaderPreviewReader("Shader Graphs/Decal", [urpDecalSub]),
            cache: new ShaderPreviewSceneCache());
        Assert.Equal("DBufferProjector", Assert.Single(urpDecalScene.Operations.OfType<ShaderPreviewDraw>()).Pass.LightMode);

        var urpFwdAndDnSub = new ShaderPreviewSubShader(
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["RenderPipeline"] = "UniversalPipeline" },
            "",
            [
                new StubPassDef("ForwardLit", "UniversalForward", new ShaderPreviewState(), [([], emptyStage)], [([], emptyStage)]),
                urpDepthNormalsOnlyPass
            ]);
        var urpDnScene = ShaderPreviewService.PrepareFromReader(
            new StubShaderPreviewReader("Universal Render Pipeline/Lit", [urpFwdAndDnSub]),
            sceneCameraTextures: true,
            cache: new ShaderPreviewSceneCache(),
            sceneOptions: Scene3DShaderPrepareOptions.Default with
            {
                ScenePipeline = RenderPipelineKind.Urp,
                UrpSettings = new Scene3DUrpRendererSettings(SsaoEnabled: true, DecalTechnique: 2, DecalLayers: true)
            });
        Assert.NotNull(urpDnScene.UrpDepthNormalsDraw);
        Assert.Equal("DepthNormalsOnly", urpDnScene.UrpDepthNormalsDraw!.Pass.LightMode);

        // Primary UniversalForward failure must NEVER be silently masked by a succeeding secondary SRPDefaultUnlit pass.
        var maskedFwdPass = new StubPassDef("ForwardLit", "UniversalForward", new ShaderPreviewState(), [([], emptyStage)], [([], emptyStage)]);
        var outlineUnlitPass = new StubPassDef("Outline", "SRPDefaultUnlit", new ShaderPreviewState(), [([], emptyStage)], [([], emptyStage)]);
        var maskedSub = new ShaderPreviewSubShader(
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["RenderPipeline"] = "UniversalPipeline" },
            "",
            [maskedFwdPass, outlineUnlitPass]);
        var maskedReader = new StubShaderPreviewReader("Custom/ToonWithOutline", [maskedSub])
        {
            OnPreparePass = p =>
            {
                if (p.LightMode == "UniversalForward")
                {
                    throw new NotSupportedException("Primary UniversalForward failed compilation.");
                }
                return null;
            }
        };
        var maskedEx = Assert.Throws<NotSupportedException>(() =>
            ShaderPreviewService.PrepareFromReader(maskedReader, cache: new ShaderPreviewSceneCache()));
        Assert.Contains("UniversalForward", maskedEx.Message, StringComparison.Ordinal);

        // 4. HDRP strict rules: AllowRelaxedKeywordMatching=false, AllowSoftUniformFallbacks=false, missing keyword throws, missing texture throws,
        //    ZTest==Equal missing depth throws, DBufferMesh constraints, terrain >8 layers throws, generation strides.
        Assert.False(HdrpRenderPipelineProvider.Instance.AllowRelaxedKeywordMatching);
        Assert.False(HdrpRenderPipelineProvider.Instance.AllowSoftUniformFallbacks);

        var hdrpStrictPass = new StubPassDef("ForwardOnly", "ForwardOnly", new ShaderPreviewState(), [([], emptyStage)], [([], emptyStage)]);
        var hdrpStrictSub = new ShaderPreviewSubShader(
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["RenderPipeline"] = "HDRenderPipeline" },
            "",
            [hdrpStrictPass]);
        var hdrpMissingKwReader = new StubShaderPreviewReader(
            "HDRP/Lit",
            [hdrpStrictSub],
            propertyKeywords: new HashSet<string>(StringComparer.Ordinal) { "_MISSING_HDRP_KW" });
        var hdrpMissingKwMat = CreateSyntheticMaterial("HdrpMissingKwMat", validKeywords: ["_MISSING_HDRP_KW"]);
        Assert.Throws<NotSupportedException>(() =>
            ShaderPreviewService.PrepareFromReader(hdrpMissingKwReader, material: hdrpMissingKwMat, cache: new ShaderPreviewSceneCache()));

        var hdrpMissingTexStage = new ShaderPreviewStage(
            BuildMinimalDxbcWithoutCbReads(),
            [],
            [new ShaderPreviewTextureBinding("_UnboundHdrpMap", 0, 0, ShaderPreviewTextureDimension.Texture2D)]);
        var hdrpMissingTexSub = new ShaderPreviewSubShader(
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["RenderPipeline"] = "HDRenderPipeline" },
            "",
            [new StubPassDef("ForwardOnly", "ForwardOnly", new ShaderPreviewState(), [([], emptyStage)], [([], hdrpMissingTexStage)])]);
        Assert.Throws<NotSupportedException>(() =>
            ShaderPreviewService.PrepareFromReader(new StubShaderPreviewReader("HDRP/Lit", [hdrpMissingTexSub]), cache: new ShaderPreviewSceneCache()));

        var hdrpEqualZSub = new ShaderPreviewSubShader(
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["RenderPipeline"] = "HDRenderPipeline" },
            "",
            [new StubPassDef("ForwardOnly", "ForwardOnly", new ShaderPreviewState { ZTest = ShaderPreviewDepth.Equal }, [([], emptyStage)], [([], emptyStage)])]);
        Assert.Throws<NotSupportedException>(() =>
            ShaderPreviewService.PrepareFromReader(
                new StubShaderPreviewReader("HDRP/Lit", [hdrpEqualZSub]),
                sceneCameraTextures: true,
                cache: new ShaderPreviewSceneCache(),
                sceneOptions: Scene3DShaderPrepareOptions.Default with { ScenePipeline = RenderPipelineKind.Hdrp }));

        var hdrpDBufferSub = new ShaderPreviewSubShader(
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["RenderPipeline"] = "HDRenderPipeline" },
            "",
            [new StubPassDef("DBufferMesh", "DBufferMesh", new ShaderPreviewState(), [([], emptyStage)], [([], emptyStage)])]);
        Assert.Throws<NotSupportedException>(() =>
            ShaderPreviewService.PrepareFromReader(
                new StubShaderPreviewReader("HDRP/DecalMesh", [hdrpDBufferSub]),
                sceneCameraTextures: true,
                cache: new ShaderPreviewSceneCache(),
                sceneOptions: Scene3DShaderPrepareOptions.Default with
                {
                    ScenePipeline = RenderPipelineKind.Hdrp,
                    HdrpSettings = new Scene3DHdrpFrameSettings(LightLayers: false, Decals: false, DecalBufferCount: 0)
                }));

        using (var terrainMgr = new AssetsManager { LazyLoading = true })
        using (var terrainSession = new Scene3DShaderAssetSession(terrainMgr, static _ => null))
        {
            var hdrpTerrainShader = (Shader)RuntimeHelpers.GetUninitializedObject(typeof(Shader));
            var hdrpTerrainForm = (SerializedShader)RuntimeHelpers.GetUninitializedObject(typeof(SerializedShader));
            hdrpTerrainForm.m_Name = HdrpTerrainLit.ShaderName;
            hdrpTerrainForm.m_Dependencies = [];
            hdrpTerrainShader.m_ParsedForm = hdrpTerrainForm;
            hdrpTerrainShader.m_Dependencies = [];
            hdrpTerrainShader.version = [6000, 3, 0];

            var terrainFile = (SerializedFile)RuntimeHelpers.GetUninitializedObject(typeof(SerializedFile));
            typeof(SerializedFile)
                .GetField("objectCollectionLock", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(terrainFile, new object());
            terrainFile.fileName = "terrain9.assets";
            terrainFile.fullName = "terrain9.assets";
            terrainFile.originalPath = "terrain9.assets";
            terrainFile.assetsManager = terrainMgr;
            terrainFile.m_Externals = [];
            terrainFile.m_Types = [];
            terrainFile.m_Objects = [];
            terrainFile.Objects = [];
            terrainFile.ObjectsDic = new Dictionary<long, AssetStudio.Object>();
            terrainFile.ObjectInfoDic = new Dictionary<long, ObjectInfo>();
            terrainFile.SetVersion("6000.3.0f1");
            hdrpTerrainShader.assetsFile = terrainFile;

            Texture2D RegisterSolidTex(long id, string texName, byte r, byte g, byte b, byte a)
            {
                var tex = (Texture2D)RuntimeHelpers.GetUninitializedObject(typeof(Texture2D));
                tex.assetsFile = terrainFile;
                tex.m_PathID = id;
                tex.type = ClassIDType.Texture2D;
                tex.m_Name = texName;
                tex.version = [6000, 3, 0];
                tex.m_Width = 2;
                tex.m_Height = 2;
                tex.m_TextureFormat = TextureFormat.RGBA32;
                tex.m_MipCount = 1;
                tex.m_ImageCount = 1;
                tex.m_TextureDimension = 2;
                byte[] px = new byte[16];
                for (int p = 0; p < 4; p++)
                {
                    px[p * 4 + 0] = r;
                    px[p * 4 + 1] = g;
                    px[p * 4 + 2] = b;
                    px[p * 4 + 3] = a;
                }
                tex.image_data = new ResourceReader(px);
                tex.m_TextureSettings = new GLTextureSettings();
                tex.m_StreamData = new StreamingInfo();
                terrainFile.ObjectsDic[id] = tex;
                return tex;
            }

            var terrainData = (TerrainData)RuntimeHelpers.GetUninitializedObject(typeof(TerrainData));
            terrainData.m_Name = "NineLayerHdrpTerrain";
            terrainData.m_PathID = 50L;
            terrainData.assetsFile = terrainFile;
            terrainData.m_Heightmap = new TerrainHeightmap
            {
                m_Width = 3,
                m_Height = 3,
                m_Resolution = 3,
                m_Scale = new Vector3(10f, 5f, 10f),
                m_Heights = new short[9],
                m_Holes = [1, 1, 1, 1]
            };

            var normalTex = RegisterSolidTex(150L, "T_Normal0", 128, 128, 255, 255);
            var maskTex = RegisterSolidTex(160L, "T_Mask0", 100, 200, 0, 180);
            var layerPtrs = new List<PPtr<TerrainLayer>>(9);
            for (int i = 0; i < 9; i++)
            {
                var diff = RegisterSolidTex(100L + i, $"T_Diff{i}", (byte)(40 + i * 20), (byte)(180 - i * 12), (byte)(80 + i * 10), 255);
                var layer = (TerrainLayer)RuntimeHelpers.GetUninitializedObject(typeof(TerrainLayer));
                layer.assetsFile = terrainFile;
                layer.m_PathID = 300L + i;
                layer.type = ClassIDType.TerrainLayer;
                layer.m_Name = $"Layer{i}";
                layer.version = [6000, 3, 0];
                layer.m_DiffuseTexture = MakePPtr<Texture2D>(terrainFile, 0, diff.m_PathID);
                layer.m_NormalMapTexture = i == 0 ? MakePPtr<Texture2D>(terrainFile, 0, normalTex.m_PathID) : MakePPtr<Texture2D>(terrainFile, 0, 0L);
                layer.m_MaskMapTexture = i == 0 ? MakePPtr<Texture2D>(terrainFile, 0, maskTex.m_PathID) : MakePPtr<Texture2D>(terrainFile, 0, 0L);
                layer.m_TileSize = new Vector2(10f, 10f);
                layer.m_TileOffset = Vector2.Zero;
                layer.m_DiffuseRemapMax = new Vector4(1f, 1f, 1f, 1f);
                layer.m_MaskMapRemapMax = new Vector4(1f, 1f, 1f, 1f);
                layer.m_NormalScale = 1f;
                terrainFile.ObjectsDic[layer.m_PathID] = layer;
                layerPtrs.Add(MakePPtr<TerrainLayer>(terrainFile, 0, layer.m_PathID));
            }

            RegisterSolidTex(200L, "T_Control0", 255, 0, 0, 0);
            RegisterSolidTex(201L, "T_Control1", 0, 255, 0, 0);
            RegisterSolidTex(202L, "T_Control2", 255, 0, 0, 0);

            terrainData.m_SplatDatabase = new TerrainSplatDatabase
            {
                m_TerrainLayers = layerPtrs,
                m_AlphaTextures = Enumerable.Range(0, 3)
                    .Select(i => MakePPtr<Texture2D>(terrainFile, 0, 200L + i))
                    .ToList(),
                m_AlphamapResolution = 2,
                m_BaseMapResolution = 2
            };

            var terrainMesh = new Scene3DUniqueMesh { MeshIndex = 0, Name = "Terrain9", SourceTerrain = terrainData };
            var terrainMat = CreateSyntheticMaterial("HdrpTerrain9Mat", assetsFile: terrainFile);
            Scene3DTerrainLayerBindings? capturedBindings = null;
            var preparedHdrpTerrain = terrainSession.PrepareTerrainMaterial(
                hdrpTerrainShader,
                terrainMat,
                Scene3DShaderPrepareOptions.Default with { ScenePipeline = RenderPipelineKind.Hdrp, TerrainMesh = terrainMesh },
                new ShaderPreviewSceneCache(),
                (_, _, opts) =>
                {
                    capturedBindings = opts?.TerrainLayers;
                    var stubPass = new LegacyShaderPreviewPass(
                        HdrpTerrainLit.ShaderName, "Forward", "Forward", [], new ShaderPreviewState(), emptyStage, emptyStage);
                    var stubLight = new ShaderPreviewLight(NVector3.UnitY, NVector3.One);
                    return new ShaderPreviewScene(
                        HdrpTerrainLit.ShaderName,
                        ShaderPreviewGeometry.Terrain,
                        false,
                        [new ShaderPreviewDraw(stubPass, stubLight)],
                        NVector3.Zero,
                        [stubLight],
                        new Dictionary<string, NVector4>(capturedBindings!.Values, StringComparer.Ordinal),
                        new Dictionary<string, ShaderPreviewTexture>(capturedBindings.Textures, StringComparer.Ordinal),
                        [],
                        BuiltInLightingPass.None,
                        null,
                        new HashSet<string>(StringComparer.Ordinal));
                },
                CancellationToken.None);

            Assert.NotNull(preparedHdrpTerrain);
            Assert.NotNull(capturedBindings);
            Assert.Equal(1, capturedBindings!.EffectivePassLayerCount);
            Assert.Equal(new NVector4(1f, 1f, 0f, 0f), capturedBindings.Values["_Splat0_ST"]);
            Assert.True(capturedBindings.HasNormals);
            Assert.True(capturedBindings.HasMasks);
            Assert.False(capturedBindings.Textures["_Control0"].Srgb);
            Assert.False(capturedBindings.Textures["_Normal0"].Srgb);
            Assert.False(capturedBindings.Textures["_Mask0"].Srgb);
            Assert.False(capturedBindings.Textures["_TerrainHolesTexture"].Srgb);
            int distinctTerrainSamplers = capturedBindings.Textures.Values
                .Distinct(ReferenceEqualityComparer.Instance)
                .Count();
            Assert.True(distinctTerrainSamplers <= 5, $"Expected <= 5 distinct terrain samplers for composited HDRP terrain, got {distinctTerrainSamplers}.");
        }

        Assert.Equal(10, HdrpPipelineRules.DetectGenerationFromStructuredStrides(HdrpRenderPipelineProvider.DirectionalLightDataStrideHdrp10));
        Assert.Equal(17, HdrpPipelineRules.DetectGenerationFromStructuredStrides(HdrpRenderPipelineProvider.DirectionalLightDataStrideHdrp17));
        Assert.Equal(12, HdrpPipelineRules.DetectGenerationFromStructuredStrides(HdrpRenderPipelineProvider.DirectionalLightDataStride));
        Assert.Equal(14, HdrpPipelineRules.DetectGenerationFromStructuredStrides(0, 0, HdrpRenderPipelineProvider.DirectionalShadowDataStrideHdrp14));

        // 5. Shader Graph rules: prefix, GUID properties, _BLENDMODE_OFF/_REFRACTION_OFF, structural surface inference.
        Assert.True(ShaderGraphRules.IsShaderGraphShader("Shader Graphs/StylizedWater"));
        Assert.True(ShaderGraphRules.IsGuidPropertyName("Texture2D_0123456789abcdef0123456789ABCDEF"));
        Assert.True(ShaderGraphRules.IsGuidPropertyName("Color_aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"));
        Assert.False(ShaderGraphRules.IsGuidPropertyName("_BaseColor"));

        var sgDeclared = new HashSet<string>(StringComparer.Ordinal) { "_BLENDMODE_OFF", "_REFRACTION_OFF", "_ALPHATEST_ON", "_SURFACE_TYPE_TRANSPARENT" };
        var sgActive = new HashSet<string>(StringComparer.Ordinal);
        ShaderGraphRules.ApplyDefaultOffBlendAndRefractionKeywords(sgDeclared, sgActive);
        Assert.Contains("_BLENDMODE_OFF", sgActive);
        Assert.Contains("_REFRACTION_OFF", sgActive);

        var sgPass = new StubPassDef(
            "ForwardLit",
            "UniversalForward",
            new ShaderPreviewState(),
            [([], emptyStage), (["_ALPHATEST_ON", "_SURFACE_TYPE_TRANSPARENT"], emptyStage)],
            [([], emptyStage), (["_ALPHATEST_ON", "_SURFACE_TYPE_TRANSPARENT"], emptyStage)]);
        var sgSub = new ShaderPreviewSubShader(
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["RenderPipeline"] = "UniversalPipeline" },
            "",
            [sgPass]);
        var sgReader = new StubShaderPreviewReader("Shader Graphs/Foliage", [sgSub]);
        var sgInferred = new HashSet<string>(StringComparer.Ordinal);
        ShaderGraphRules.InferStructuralSurfaceKeywords(
            sgReader,
            sgSub,
            material: CreateSyntheticMaterial("FoliageMat", invalidKeywords: ["_SURFACE_TYPE_TRANSPARENT"]),
            sgInferred,
            new Dictionary<string, NVector4>(StringComparer.Ordinal)
            {
                ["_AlphaClip"] = new(1f, 0f, 0f, 0f),
                ["_Surface"] = new(1f, 0f, 0f, 0f)
            });
        Assert.Contains("_ALPHATEST_ON", sgInferred);
        Assert.DoesNotContain("_SURFACE_TYPE_TRANSPARENT", sgInferred);

        // 6. Custom Shaders: SrpPipelineProfile JSON round-trip, priority 50 (below HDRP 0, above Built-in 100), unknown vectors = 0.
        var customProfile = new SrpPipelineProfile
        {
            Name = "GameCustomSrp",
            RenderPipelineTag = "GameCustomPipeline",
            ShaderNamePrefixes = ["GameCustom/"],
            PreferredLightModes = ["CustomLit", "Always"],
            DefaultKeywords = ["GAME_CUSTOM_LIGHTING"],
            VectorUniformDefaults = new Dictionary<string, float[]>(StringComparer.Ordinal) { ["_GameTint"] = [0.25f, 0.5f, 0.75f, 1f] }
        };
        var roundTripped = SrpPipelineProfile.FromJson(customProfile.ToJson());
        Assert.Equal(customProfile.Name, roundTripped.Name);
        Assert.Equal(customProfile.RenderPipelineTag, roundTripped.RenderPipelineTag);
        Assert.Equal(customProfile.DefaultKeywords, roundTripped.DefaultKeywords);
        Assert.Equal([0.25f, 0.5f, 0.75f, 1f], roundTripped.VectorUniformDefaults["_GameTint"]);

        var customRegistry = RenderPipelineRegistry.WithCustomProfile(roundTripped);
        var customSub = new ShaderPreviewSubShader(
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["RenderPipeline"] = "GameCustomPipeline" },
            "",
            [new StubPassDef("CustomLit", "CustomLit", new ShaderPreviewState(), [([], emptyStage)], [([], emptyStage)])]);
        var customReader = new StubShaderPreviewReader("GameCustom/Hero", [customSub]);
        var resolvedCustom = customRegistry.Resolve(customReader, shadowFilter: null, out _);
        Assert.Equal(RenderPipelineKind.CustomSrp, resolvedCustom.Kind);
        Assert.Equal(50, resolvedCustom.Priority);
        Assert.True(HdrpRenderPipelineProvider.Instance.Priority < resolvedCustom.Priority);
        Assert.True(resolvedCustom.Priority < BuiltInRenderPipelineProvider.Instance.Priority);

        // HDRP still takes precedence over priority-50 custom SRP.
        var resolvedHdrp = customRegistry.Resolve(new StubShaderPreviewReader("HDRP/Lit", [hdrpStrictSub]), shadowFilter: null, out _);
        Assert.Equal(RenderPipelineKind.Hdrp, resolvedHdrp.Kind);

        var dummyPass = new LegacyShaderPreviewPass("GameCustom/Hero", "CustomLit", "CustomLit", [], new ShaderPreviewState(), emptyStage, emptyStage);
        var dummyDraw = new ShaderPreviewDraw(dummyPass, new ShaderPreviewLight(NVector3.UnitY, NVector3.One));
        var dummyScene = new ShaderPreviewScene(
            "GameCustom/Hero",
            ShaderPreviewGeometry.Sphere,
            IsAnimated: false,
            [dummyDraw],
            NVector3.One,
            [new ShaderPreviewLight(NVector3.UnitY, NVector3.One)],
            new Dictionary<string, NVector4>(StringComparer.Ordinal),
            new Dictionary<string, ShaderPreviewTexture>(StringComparer.Ordinal),
            [],
            BuiltInLightingPass.None,
            null,
            new HashSet<string>());
        var softUnknown = SoftUniformDefaults.ResolveVector("_TotallyUnknownEffectParam", new PipelineUniformContext(
            dummyScene, dummyDraw, NMatrix.Identity, NMatrix.Identity, NVector3.UnitZ, 384, 0f, 0f, null, null, null));
        Assert.Equal(NVector4.Zero, softUnknown);

        // 7. Compute Shaders: BindComputeConstants, PrepareDxilComputeKernel, dispatch UAV hazard & dimension fail-closed.
        byte[] cs60Dxil = File.ReadAllBytes(Path.Combine(SyntheticSerializedFile.LocateRepositoryRoot(), "tools", "AssetStudio.Fuzzing", "Corpus", "dxil-sm6", "cs_6_0_buffers_atomics.bin"));
        var dxilKernel = ComputeShaderRules.PrepareDxilComputeKernel("Test/Cs60", "CSMain", cs60Dxil);
        Assert.Equal("CSMain", dxilKernel.Name);
        Assert.True(dxilKernel.ThreadsX >= 1u);

        var computeBuf = new ShaderPreviewBuffer(
            "$Globals",
            0,
            16,
            [new ShaderPreviewParameter("_Gain", 0, 1, 4, false, 1, 0)]);
        var computeStage = new ShaderPreviewStage(
            BuildMinimalDxbcWithoutCbReads(),
            [computeBuf],
            [])
        {
            StructuredBuffers = [new ShaderPreviewStructuredBufferBinding("_SharedBuf", 0)]
        };
        var hazardKernel = new ShaderPreviewComputeKernel(
            "Test/HazardCompute",
            "CSMain",
            computeStage,
            8, 8, 1,
            [new ShaderPreviewComputeOutput("_SharedBuf", 0, null)]);
        var rwBuf = new ShaderPreviewComputeBuffer("_SharedBuf", 64, 4);
        var hazardDispatch = new ShaderPreviewDispatch(hazardKernel, 1, 1, 1)
        {
            Values = new Dictionary<string, NVector4>(StringComparer.Ordinal) { ["_Gain"] = new(3.5f, 2f, 1f, 0f) },
            ComputeBuffers = new Dictionary<string, ShaderPreviewComputeBuffer>(StringComparer.Ordinal) { ["_SharedBuf"] = rwBuf }
        };

        byte[] packedComputeCb = ShaderConstantBinder.BindComputeConstants(computeBuf, hazardDispatch);
        Assert.Equal(3.5f, MemoryMarshal.Cast<byte, float>(packedComputeCb)[0], 5);

        // Read-write hazard on same compute buffer must fail closed.
        var hazardEx = Assert.Throws<NotSupportedException>(() =>
            ComputeShaderRules.ValidateDispatch(
                hazardDispatch,
                static (_, _) => { },
                new HashSet<ShaderPreviewRenderTarget>(),
                new HashSet<ShaderPreviewComputeBuffer>(),
                ShaderPreviewService.MaxDrawTargetSize));
        Assert.Contains("both read and write", hazardEx.Message, StringComparison.Ordinal);

        // Unsupported 3D writable texture dimension on compute output must fail closed.
        var badDimKernel = new ShaderPreviewComputeKernel(
            "Test/BadDimCompute",
            "CSMain",
            new ShaderPreviewStage(BuildMinimalDxbcWithoutCbReads(), [], []),
            4, 4, 1,
            [new ShaderPreviewComputeOutput("_VolOut", 0, ShaderPreviewTextureDimension.Texture3D)]);
        var badDimDispatch = new ShaderPreviewDispatch(badDimKernel, 1, 1, 1);
        var badDimEx = Assert.Throws<NotSupportedException>(() =>
            ComputeShaderRules.ValidateDispatch(
                badDimDispatch,
                static (_, _) => { },
                new HashSet<ShaderPreviewRenderTarget>(),
                new HashSet<ShaderPreviewComputeBuffer>(),
                ShaderPreviewService.MaxDrawTargetSize));
        Assert.Contains("unsupported texture dimension", badDimEx.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void VariantPairMatcher_And_DxbcBytecodeInspector_PreserveScoringTieBreaksStridesAndTimeActivity()
    {
        var emptyStage = new ShaderPreviewStage(BuildMinimalDxbcWithoutCbReads(), [], []);

        // 1. Structural keyword preservation and length tie-breaking in VariantPairMatcher.
        var wanted = new HashSet<string>(StringComparer.Ordinal) { "_ALPHATEST_ON", "_NORMALMAP" };
        var passDef = new StubPassDef(
            "ForwardLit",
            "UniversalForward",
            new ShaderPreviewState(),
            VertexVariants:
            [
                ([], emptyStage),
                (["FOG_LINEAR"], emptyStage),
                (["FOG_LINEAR", "EXTRA_A"], emptyStage)
            ],
            PixelVariants:
            [
                ([], emptyStage),
                (["_ALPHATEST_ON", "_NORMALMAP", "FOG_LINEAR"], emptyStage),
                (["_ALPHATEST_ON", "_NORMALMAP", "FOG_LINEAR", "EXTRA_A"], emptyStage)
            ]);
        var subShader = new ShaderPreviewSubShader(
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["RenderPipeline"] = "UniversalPipeline" },
            "",
            [passDef]);
        var reader = new StubShaderPreviewReader("Universal Render Pipeline/Lit", [subShader]);

        var universalChosen = VariantPairMatcher.ChooseUniversalKeywords(reader, passDef, wanted);
        Assert.Contains("_ALPHATEST_ON", universalChosen);
        Assert.Contains("_NORMALMAP", universalChosen);
        Assert.DoesNotContain("EXTRA_A", universalChosen);

        var standardPrepared = VariantPairMatcher.PrepareStandardRelaxed(
            reader, subShader, passDef, wanted, new Dictionary<string, NVector4>(), null, null, null);
        Assert.Contains("_ALPHATEST_ON", standardPrepared.Keywords);
        Assert.Contains("_NORMALMAP", standardPrepared.Keywords);
        Assert.DoesNotContain("EXTRA_A", standardPrepared.Keywords);

        // Confirm facade methods delegate identically to VariantPairMatcher.
        Assert.Equal(
            VariantPairMatcher.ScoreUniversalVariant(universalChosen, wanted),
            ShaderPreviewService.ScoreUniversalVariant(universalChosen, wanted));
        Assert.Equal(
            VariantPairMatcher.ScoreStandardVariant(universalChosen, wanted),
            RenderPipelineKeywordMatcher.ScoreVariant(universalChosen, wanted));

        // 2. Unified DxbcBytecodeInspector structured strides for URP (80/84) and HDRP (176/236/244/288).
        foreach (int expectedStride in new[] { 80, 84, 176, 236, 244, 288 })
        {
            byte[] dxbc = BuildDxbcWithStructuredBuffer(slot: 3, stride: (uint)expectedStride);
            Assert.True(DxbcBytecodeInspector.TryReadStructuredBufferStride(dxbc, targetSlot: 3, out int inspectorStride));
            Assert.Equal(expectedStride, inspectorStride);
            Assert.True(HdrpRenderPipelineProvider.TryReadDxbcStructuredStride(dxbc, targetSlot: 3, out int hdrpStride));
            Assert.Equal(expectedStride, hdrpStride);
            Assert.False(DxbcBytecodeInspector.TryReadStructuredBufferStride(dxbc, targetSlot: 4, out _));
        }

        // 3. DxbcBytecodeInspector.HasActiveTimeUniform: declared-but-unread returns false; actively read returns true.
        var timeParam = new ShaderPreviewParameter("_TimeParameters", 0, 1, 4, false, 1, 32); // register 2 in slot 0
        var timeBuf = new ShaderPreviewBuffer("UnityPerFrame", 0, 64, [timeParam]);
        var unreadStage = new ShaderPreviewStage(BuildMinimalDxbcWithSingleCbRead(slot: 0, register: 0), [timeBuf], []);
        var readStage = new ShaderPreviewStage(BuildMinimalDxbcWithSingleCbRead(slot: 0, register: 2), [timeBuf], []);
        Assert.False(DxbcBytecodeInspector.HasActiveTimeUniform(unreadStage));
        Assert.True(DxbcBytecodeInspector.HasActiveTimeUniform(readStage));
        Assert.False(ShaderPreviewService.HasActiveTimeUniform(unreadStage));
        Assert.True(ShaderPreviewService.HasActiveTimeUniform(readStage));
    }

    [Fact]
    public void ShaderConstantBinder_BindConstantsInto_IsZeroAllocationAndExpandsRenderingLayerSentinels()
    {
        var buffer = new ShaderPreviewBuffer(
            "UnityPerFrame",
            0,
            160,
            [
                new ShaderPreviewParameter("_MainLightPosition", 0, 1, 4, false, 1, 0),
                new ShaderPreviewParameter("_MainLightColor", 0, 1, 4, false, 1, 16),
                new ShaderPreviewParameter("_MainLightLayerMask", 5, 1, 1, false, 1, 32),          // UInt
                new ShaderPreviewParameter("unity_RenderingLayer", 1, 1, 4, false, 1, 48),         // Int
                new ShaderPreviewParameter("_AdditionalLightsLayerMasks", 5, 1, 4, false, 1, 64),  // UInt
                new ShaderPreviewParameter(HdrpRenderPipelineProvider.DecalLayerMaskFromDecalUniform, 5, 1, 1, false, 1, 80),
                new ShaderPreviewParameter("unity_MatrixV", 0, 4, 4, true, 1, 96)
            ]);

        var stage = new ShaderPreviewStage(BuildMinimalDxbcWithoutCbReads(), [buffer], []);
        var pass = new LegacyShaderPreviewPass("URP/SentinelTest", "Forward", "UniversalForward", [], new ShaderPreviewState(), stage, stage);
        var light = new ShaderPreviewLight(NVector3.Normalize(new NVector3(0.3f, 0.8f, 0.2f)), new NVector3(1f, 0.95f, 0.9f));
        var draw = new ShaderPreviewDraw(pass, light);
        var sentinelVec = new NVector4(
            UrpRenderPipelineProvider.AllRenderingLayerBitsFloat,
            UrpRenderPipelineProvider.AllRenderingLayerBitsFloat,
            UrpRenderPipelineProvider.AllRenderingLayerBitsFloat,
            UrpRenderPipelineProvider.AllRenderingLayerBitsFloat);
        var values = new Dictionary<string, NVector4>(StringComparer.Ordinal)
        {
            ["_MainLightLayerMask"] = sentinelVec,
            ["unity_RenderingLayer"] = sentinelVec,
            ["_AdditionalLightsLayerMasks"] = sentinelVec,
            [HdrpRenderPipelineProvider.DecalLayerMaskFromDecalUniform] = sentinelVec
        };
        var scene = new ShaderPreviewScene(
            "URP/SentinelTest",
            ShaderPreviewGeometry.Sphere,
            IsAnimated: false,
            [draw],
            new NVector3(0.1f),
            [light],
            values,
            new Dictionary<string, ShaderPreviewTexture>(),
            [],
            BuiltInLightingPass.None,
            null,
            new HashSet<string>())
        {
            SerializedShader = true,
            UniversalPipeline = true,
            PipelineKind = RenderPipelineKind.Urp,
            PipelineProvider = UrpRenderPipelineProvider.Instance
        };

        var view = NMatrix.CreateLookAt(new NVector3(0, 1, 4), NVector3.Zero, NVector3.UnitY);
        var proj = NMatrix.CreatePerspectiveFieldOfView(1f, 1f, 0.1f, 100f);
        var eye = new NVector3(0, 1, 4);
        var captures = new HashSet<string>(StringComparer.Ordinal);
        byte[] dest = new byte[160];

        // Warm up JIT and internal caches before measuring allocations.
        for (int i = 0; i < 64; i++)
        {
            ShaderConstantBinder.BindConstantsInto(dest, scene, draw, buffer, view, proj, eye, 384, 384, captures, 1.5f, 0.016f, null, null, null, null, null);
        }

        // Verify rendering-layer sentinel expansion for uint (0xFFFFFFFF) and int (-1).
        Assert.Equal(uint.MaxValue, BinaryPrimitives.ReadUInt32LittleEndian(dest.AsSpan(32, 4)));
        Assert.Equal(-1, BinaryPrimitives.ReadInt32LittleEndian(dest.AsSpan(48, 4)));
        Assert.Equal(-1, BinaryPrimitives.ReadInt32LittleEndian(dest.AsSpan(52, 4)));
        Assert.Equal(uint.MaxValue, BinaryPrimitives.ReadUInt32LittleEndian(dest.AsSpan(64, 4)));
        Assert.Equal(uint.MaxValue, BinaryPrimitives.ReadUInt32LittleEndian(dest.AsSpan(80, 4)));

        // Zero-allocation verification over 2,000 steady-state calls.
        long beforeAlloc = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 2000; i++)
        {
            ShaderConstantBinder.BindConstantsInto(dest, scene, draw, buffer, view, proj, eye, 384, 384, captures, 1.5f, 0.016f, null, null, null, null, null);
        }
        long afterAlloc = GC.GetAllocatedBytesForCurrentThread();
        Assert.Equal(0L, afterAlloc - beforeAlloc);
    }

    [Fact]
    public void NonFatalPreparationDiagnostics_And_SessionDiagnostics_RetainAllEntriesWithoutTruncationOrFallbackFlip()
    {
        // 1. Optional auxiliary pass skips (UrpDepthNormals + ShadowCaster) emit PreparationDiagnostics without flipping FallbackKind.
        var okStage = new ShaderPreviewStage(BuildMinimalDxbcWithoutCbReads(), [], []);
        var forwardPass = new StubPassDef("ForwardLit", "UniversalForward", new ShaderPreviewState(), [([], okStage)], [([], okStage)]);
        var failingDnPass = new StubPassDef("DepthNormals", "DepthNormals", new ShaderPreviewState(), [([], okStage)], [([], okStage)]);
        var failingShadowPass = new StubPassDef("ShadowCaster", "ShadowCaster", new ShaderPreviewState(), [([], okStage)], [([], okStage)]);
        var sub = new ShaderPreviewSubShader(
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["RenderPipeline"] = "UniversalPipeline" },
            "",
            [forwardPass, failingDnPass, failingShadowPass]);
        var reader = new StubShaderPreviewReader("Universal Render Pipeline/Lit", [sub])
        {
            OnPreparePass = p => p.LightMode is "DepthNormals" or "ShadowCaster"
                ? throw new NotSupportedException($"Simulated optional {p.LightMode} pass failure.")
                : null
        };

        var scene = ShaderPreviewService.PrepareFromReader(
            reader,
            sceneCameraTextures: true,
            cache: new ShaderPreviewSceneCache(),
            sceneOptions: Scene3DShaderPrepareOptions.Default with
            {
                ScenePipeline = RenderPipelineKind.Urp,
                UrpSettings = new Scene3DUrpRendererSettings(SsaoEnabled: true)
            });

        Assert.Equal(ShaderPreviewFallbackKind.NativeCompiled, scene.FallbackKind);
        Assert.Empty(scene.FallbackNotes);
        Assert.Null(scene.UrpDepthNormalsDraw);
        Assert.Null(scene.ShadowCasterDraw);
        Assert.Contains(scene.PreparationDiagnostics, static d => d.Code == "UrpDepthNormalsSkipped" && d.Severity == ShaderPreparationDiagnosticSeverity.Info);
        Assert.Contains(scene.PreparationDiagnostics, static d => d.Code == "ShadowCasterPassSkipped" && d.Severity == ShaderPreparationDiagnosticSeverity.Info);

        // 2. Scene3DShaderAssetSession.GetSessionDiagnostics retains >12 distinct failure diagnostics without silent truncation.
        using var mainManager = new AssetsManager { LazyLoading = true };
        var snapshot = new Scene3DPreviewSnapshot { SceneTitle = "ManyDiagnosticsScene" };
        var cache = new ShaderPreviewSceneCache();
        using var session = new Scene3DShaderAssetSession(mainManager, static _ => null);

        const int distinctFailures = 20;
        for (int i = 0; i < distinctFailures; i++)
        {
            var missing = new Scene3DRenderItem
            {
                Index = i,
                Name = $"MissingMat_{i:D2}",
                MaterialName = $"MissingMat_{i:D2}",
                ShaderName = "Custom/Missing",
                MaterialSourceFileName = $"CAB-missing-{i:D2}",
                SourceFileName = $"CAB-missing-{i:D2}",
                MaterialPathId = 10000L + i
            };
            Assert.Null(session.TryPrepareMaterial(snapshot, missing, cache, CancellationToken.None));
        }

        var diagnostics = session.GetSessionDiagnostics();
        Assert.Equal(distinctFailures, diagnostics.Count);
        Assert.All(diagnostics, static d =>
        {
            Assert.Equal("missing-material", d.Category);
            Assert.Equal(1, d.OccurrenceCount);
            Assert.NotEmpty(d.Message);
        });
    }

    [Fact]
    public async Task CrossComponentStress_SessionEvictionVariantMergerCacheGenerationFenceGpuStubAndLivePatchIsolation()
    {
        // 1. MaterialVariantChainMerger: multi-level chain, cycle detection, m_InvalidKeywords override & grandchild re-enable, cross-file texEnvOwners, immutability of parent.
        var rootFile = (SerializedFile)RuntimeHelpers.GetUninitializedObject(typeof(SerializedFile));
        rootFile.fileName = "root.assets";
        var midFile = (SerializedFile)RuntimeHelpers.GetUninitializedObject(typeof(SerializedFile));
        midFile.fileName = "mid.assets";
        var childFile = (SerializedFile)RuntimeHelpers.GetUninitializedObject(typeof(SerializedFile));
        childFile.fileName = "child.assets";

        var rootShaderPtr = MakePPtr<Shader>(rootFile, 1, 500L);
        var rootTexPtr = MakePPtr<Texture>(rootFile, 0, 900L);
        var rootMat = CreateSyntheticMaterial(
            "RootMat",
            assetsFile: rootFile,
            pathId: 10L,
            shaderPtr: rootShaderPtr,
            validKeywords: ["_NORMALMAP", "_EMISSION"],
            texEnvs: [("_BaseMap", new UnityTexEnv(rootTexPtr, new Vector2(1f, 1f), new Vector2(0f, 0f)))]);

        var midMat = CreateSyntheticMaterial(
            "MidMat",
            assetsFile: midFile,
            pathId: 20L,
            validKeywords: [],
            invalidKeywords: ["_EMISSION"],
            floats: [("_Smoothness", 0.7f)]);

        var childMat = CreateSyntheticMaterial(
            "ChildMat",
            assetsFile: childFile,
            pathId: 30L,
            validKeywords: ["_EMISSION"], // Grandchild re-enables _EMISSION disabled by midMat!
            invalidKeywords: ["_NORMALMAP"], // Child disables _NORMALMAP inherited from rootMat!
            texEnvs: [("_BaseMap", new UnityTexEnv(MakePPtr<Texture>(childFile, 0, 0L), new Vector2(2f, 3f), new Vector2(0.5f, 0.25f)))]);

        SerializedFile shaderOwner = childFile;
        var texOwners = MaterialVariantChainMerger.MergeMaterialVariantChain([childMat, midMat, rootMat], ref shaderOwner);

        Assert.Same(rootFile, shaderOwner);
        Assert.Equal(500L, childMat.m_Shader.m_PathID);
        Assert.Contains("_EMISSION", childMat.m_ValidKeywords);
        Assert.DoesNotContain("_NORMALMAP", childMat.m_ValidKeywords);
        var mergedBaseMap = Assert.Single(childMat.m_SavedProperties.m_TexEnvs, static kv => kv.Key == "_BaseMap").Value;
        Assert.Equal(900L, mergedBaseMap.m_Texture.m_PathID);
        Assert.Equal(2f, mergedBaseMap.m_Scale.X);
        Assert.Equal(3f, mergedBaseMap.m_Scale.Y);
        Assert.Equal(0.5f, mergedBaseMap.m_Offset.X);
        Assert.Same(rootFile, texOwners[mergedBaseMap]);
        // Parent material must remain unmutated.
        Assert.Contains("_NORMALMAP", rootMat.m_ValidKeywords);

        // 2. ShaderPreviewSceneCache Clear() generation fence + GPU-resident stub hit parity.
        var sceneCache = new ShaderPreviewSceneCache(maxReaderEntries: 8, maxTextureEntries: 16, maxTextureBytes: 4L * 1024 * 1024);
        var fenceKey = new ShaderPreviewSceneCache.TextureCacheKey("fence.assets#1", 77, LinearColorSpace: true);
        using var enteredFactory = new ManualResetEventSlim(false);
        using var allowFactoryFinish = new ManualResetEventSlim(false);

        var factoryTask = Task.Run(() =>
            sceneCache.GetOrAddTexture(fenceKey, () =>
            {
                enteredFactory.Set();
                allowFactoryFinish.Wait(TimeSpan.FromSeconds(5));
                return new ShaderPreviewTexture(
                    16, 16, 1, PreviewTextureFormat.Rgba8Unorm, 4, false, new byte[16 * 16 * 4],
                    1, 0, 1, 0f, Dimension: ShaderPreviewTextureDimension.Texture2D, Srgb: true);
            }));

        Assert.True(enteredFactory.Wait(TimeSpan.FromSeconds(5)));
        sceneCache.Clear();
        allowFactoryFinish.Set();
        var returnedTex = await factoryTask;
        Assert.NotNull(returnedTex);
        Assert.False(sceneCache.TryGetTexture(fenceKey, out _), "Clear() generation fence must prevent stale in-flight decode from repopulating cache.");

        // GPU-resident stub hit matches exact (assetCacheKey, expectedSrgb, dimension).
        string stubAssetKey = ShaderPreviewSceneCache.BuildTextureAssetCacheKey(fenceKey, ShaderPreviewTextureDimension.Texture2D);
        var gpuStub = new ShaderPreviewTexture(
            64, 64, 1, PreviewTextureFormat.Rgba8Unorm, 4, false, Array.Empty<byte>(),
            1, 0, 1, 0f, Dimension: ShaderPreviewTextureDimension.Texture2D, Srgb: true)
        {
            AssetCacheKey = stubAssetKey,
            LogicalPixelByteLength = 64 * 64 * 4
        };
        var scopedView = sceneCache.CreateScopedView((k, srgb, dim) =>
            k == stubAssetKey && srgb && (!dim.HasValue || dim.Value == ShaderPreviewTextureDimension.Texture2D) ? gpuStub : null);
        var stubResult = scopedView.GetOrAddTexture(fenceKey, static () => throw new InvalidOperationException("Stub hit must skip factory."));
        Assert.Same(gpuStub, stubResult);
        Assert.True(stubResult.IsGpuResidentStub);

        // 3. ShaderPreviewLiveMaterialPatch isolation: patching never mutates cached base ShaderPreviewScene.
        var baseTex = new ShaderPreviewTexture(2, 2, 1, PreviewTextureFormat.Rgba8Unorm, 4, false, new byte[16], 1, 0, 1, 0f);
        var baseStage = new ShaderPreviewStage(BuildMinimalDxbcWithoutCbReads(), [], []);
        var basePass = new LegacyShaderPreviewPass("URP/Lit", "Forward", "UniversalForward", [], new ShaderPreviewState(), baseStage, baseStage);
        var baseDraw = new ShaderPreviewDraw(basePass, new ShaderPreviewLight(NVector3.UnitY, NVector3.One))
        {
            TextureSources = new Dictionary<string, string>(StringComparer.Ordinal) { ["_BaseMap"] = "_AliasedBaseMap" }
        };
        var baseScene = new ShaderPreviewScene(
            "URP/Lit",
            ShaderPreviewGeometry.Sphere,
            IsAnimated: false,
            [baseDraw],
            NVector3.One,
            [new ShaderPreviewLight(NVector3.UnitY, NVector3.One)],
            new Dictionary<string, NVector4>(StringComparer.Ordinal) { ["_BaseColor"] = NVector4.One },
            new Dictionary<string, ShaderPreviewTexture>(StringComparer.Ordinal) { ["_BaseMap"] = baseTex, ["_AliasedBaseMap"] = baseTex },
            [],
            BuiltInLightingPass.None,
            null,
            new HashSet<string>());

        var liveOverride = new MaterialLivePreviewOverride
        {
            ShaderPropertyVectors = new Dictionary<string, NVector4>(StringComparer.OrdinalIgnoreCase) { ["_basecolor"] = new(0.2f, 0.4f, 0.6f, 1f) },
            ShaderPropertyFloats = new Dictionary<string, float>(StringComparer.OrdinalIgnoreCase) { ["_Smoothness"] = 0.9f },
            ShaderTextureOverrides = new Dictionary<string, MaterialLiveTexturePayload?>(StringComparer.OrdinalIgnoreCase)
            {
                ["_BaseMap"] = new MaterialLiveTexturePayload(1, 1, [255, 0, 0, 255], HasAlpha: false)
            }
        };
        var patched = ShaderPreviewLiveMaterialPatch.Apply(baseScene, liveOverride);
        Assert.Equal(NVector4.One, baseScene.Values["_BaseColor"]);
        Assert.Same(baseTex, baseScene.Textures["_BaseMap"]);
        Assert.Equal(new NVector4(0.2f, 0.4f, 0.6f, 1f), patched.Values["_BaseColor"]);
        Assert.Equal(0.9f, patched.Values["_Smoothness"].X);
        Assert.Equal(1, patched.Textures["_BaseMap"].Width);
        Assert.Equal(1, patched.Textures["_AliasedBaseMap"].Width);

        // 4. Multi-threaded Scene3DShaderAssetSession concurrent batch material prep + split mesh packing under eviction pressure.
        string[] fixturePaths =
        [
            UnityFixtureCorpus.File("6000.0/StandaloneWindows64/hdr-terrain"),
            UnityFixtureCorpus.File("6000.0/StandaloneWindows64/sprites"),
            UnityFixtureCorpus.File("6000.5/animated-mesh/sail.bundle"),
            UnityFixtureCorpus.File("7000.0.0a22/fixture/StandaloneWindows64/lz4/fixture")
        ];

        var fileMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var matItems = new List<Scene3DRenderItem>();
        var uniqueMeshes = new List<Scene3DUniqueMesh>();

        foreach (string path in fixturePaths)
        {
            using var probe = new AssetsManager { LazyLoading = true };
            probe.LoadFiles(path);
            foreach (var sf in probe.assetsFileList)
            {
                fileMap[sf.fileName] = path;
            }
            foreach (var h in probe.ProjectIndex.GetHandles())
            {
                if (h.Type == ClassIDType.Material)
                {
                    matItems.Add(new Scene3DRenderItem
                    {
                        Index = matItems.Count,
                        Name = h.Name ?? $"Mat_{matItems.Count}",
                        MaterialName = h.Name ?? string.Empty,
                        MaterialSourceFileName = h.SerializedFileName,
                        MeshSourceFileName = h.SerializedFileName,
                        MaterialPathId = h.PathID
                    });
                }
                else if (h.Type == ClassIDType.Mesh)
                {
                    uniqueMeshes.Add(new Scene3DUniqueMesh
                    {
                        MeshIndex = uniqueMeshes.Count,
                        Name = h.Name ?? $"Mesh_{uniqueMeshes.Count}",
                        MeshSourceFileName = h.SerializedFileName,
                        MeshPathId = h.PathID,
                        FirstSubMesh = 0,
                        SubMeshCount = 1
                    });
                }
            }
        }

        Assert.NotEmpty(matItems);
        Assert.NotEmpty(uniqueMeshes);

        using var mainManager = new AssetsManager { LazyLoading = true };
        var stressSnapshot = new Scene3DPreviewSnapshot
        {
            SceneTitle = "StressEvictionScene",
            UniqueMeshes = uniqueMeshes
        };
        var stressCache = new ShaderPreviewSceneCache();
        using var stressSession = new Scene3DShaderAssetSession(
            mainManager,
            fn => fileMap.TryGetValue(fn, out string? p) ? p : null,
            maxOpenBundles: 1);

        var stressErrors = new ConcurrentBag<Exception>();
        var matBatchTask = Task.Run(() =>
        {
            try
            {
                var reqs = matItems
                    .Select((item, idx) => new Scene3DShaderMaterialBatchRequest(idx, item, Scene3DShaderPrepareOptions.Default))
                    .ToArray();
                stressSession.TryPrepareMaterialBatch(
                    stressSnapshot,
                    reqs,
                    stressCache,
                    (_, _, err) =>
                    {
                        if (err != null) stressErrors.Add(err);
                    },
                    CancellationToken.None,
                    maxDegreeOfParallelism: 4);
            }
            catch (Exception ex)
            {
                stressErrors.Add(ex);
            }
        });

        var meshBatchTask = Task.Run(() =>
        {
            try
            {
                var meshIndices = Enumerable.Range(0, uniqueMeshes.Count).ToArray();
                var preparedMeshes = stressSession.PrepareSplitMeshesBatch(
                    stressSnapshot,
                    meshIndices,
                    CancellationToken.None,
                    maxDegreeOfParallelism: 4);
                Assert.NotEmpty(preparedMeshes);
            }
            catch (Exception ex)
            {
                stressErrors.Add(ex);
            }
        });

        await Task.WhenAll(matBatchTask, meshBatchTask);
        stressSession.TrimToCapacity();
        Assert.Empty(stressErrors);
        Assert.Empty(mainManager.assetsFileList);
        Assert.True(fileMap.Count >= 3, $"Expected >= 3 distinct bundle files, got {fileMap.Count}.");
        Assert.True(stressSession.TotalBundleOpenCount >= 2, $"Expected >= 2 bundle opens, got {stressSession.TotalBundleOpenCount}.");
        Assert.True(stressSession.TotalEvictedBundleCount >= 1, $"Expected LRU eviction under maxOpenBundles=1 (opens={stressSession.TotalBundleOpenCount}, openNow={stressSession.OpenBundleCount}).");
    }

    private static Shader? TryResolveMaterialShader(Material mat, AssetsManager manager)
    {
        if (mat.m_Shader.IsNull) return null;
        if (mat.m_Shader.TryGet(out var direct) && direct != null) return direct;
        if (mat.m_Shader.TryGetAssetsFile(out var targetFile) && targetFile != null)
        {
            var handle = manager.ProjectIndex.GetHandle(targetFile, mat.m_Shader.m_PathID);
            if (handle != null && manager.ResolveHandle(handle) is Shader s) return s;
        }
        return null;
    }

    private static void AssertPreparedMaterialParity(PreparedScene3DShaderMaterial expected, PreparedScene3DShaderMaterial actual)
    {
        Assert.Equal(expected.IsAnimated, actual.IsAnimated);
        Assert.Equal(expected.RequiresFullMeshAttributes, actual.RequiresFullMeshAttributes);
        Assert.Equal(expected.FallbackKind, actual.FallbackKind);
        Assert.Equal(expected.Scene.ShaderName, actual.Scene.ShaderName);
        Assert.Equal(expected.Scene.PipelineKind, actual.Scene.PipelineKind);
        Assert.Equal(expected.Scene.Geometry, actual.Scene.Geometry);
        Assert.Equal(expected.Scene.RenderQueue, actual.Scene.RenderQueue);
        Assert.Equal(expected.Scene.LinearColorSpace, actual.Scene.LinearColorSpace);
        Assert.Equal(expected.Scene.Operations.Count, actual.Scene.Operations.Count);

        var expDraws = expected.Scene.Operations.OfType<ShaderPreviewDraw>().ToArray();
        var actDraws = actual.Scene.Operations.OfType<ShaderPreviewDraw>().ToArray();
        Assert.Equal(expDraws.Length, actDraws.Length);
        for (int i = 0; i < expDraws.Length; i++)
        {
            Assert.Equal(expDraws[i].Pass.PassName, actDraws[i].Pass.PassName);
            Assert.Equal(expDraws[i].Pass.LightMode, actDraws[i].Pass.LightMode);
            Assert.Equal(
                Convert.ToHexString(SHA256.HashData(expDraws[i].Pass.Vertex.Bytecode)),
                Convert.ToHexString(SHA256.HashData(actDraws[i].Pass.Vertex.Bytecode)));
            Assert.Equal(
                Convert.ToHexString(SHA256.HashData(expDraws[i].Pass.Fragment.Bytecode)),
                Convert.ToHexString(SHA256.HashData(actDraws[i].Pass.Fragment.Bytecode)));
        }
    }

    private static Shader CreateShaderWithColorProperties(
        params (string Name, SerializedPropertyFlag Flags, string[] Attributes)[] defs)
    {
        var props = new SerializedProperty[defs.Length];
        for (int i = 0; i < defs.Length; i++)
        {
            var p = (SerializedProperty)RuntimeHelpers.GetUninitializedObject(typeof(SerializedProperty));
            p.m_Name = defs[i].Name;
            p.m_Type = SerializedPropertyType.Color;
            p.m_Flags = (uint)defs[i].Flags;
            p.m_Attributes = defs[i].Attributes;
            props[i] = p;
        }
        var propInfo = (SerializedProperties)RuntimeHelpers.GetUninitializedObject(typeof(SerializedProperties));
        propInfo.m_Props = props;
        var form = (SerializedShader)RuntimeHelpers.GetUninitializedObject(typeof(SerializedShader));
        form.m_Name = "Test/ColorProps";
        form.m_PropInfo = propInfo;
        var shader = (Shader)RuntimeHelpers.GetUninitializedObject(typeof(Shader));
        shader.m_ParsedForm = form;
        shader.version = [6000, 3, 0];
        return shader;
    }

    private static Material CreateSyntheticMaterial(
        string name,
        SerializedFile? assetsFile = null,
        long pathId = 1L,
        PPtr<Shader>? shaderPtr = null,
        string[]? validKeywords = null,
        string[]? invalidKeywords = null,
        KeyValuePair<string, float>[]? floats = null,
        (string Key, UnityTexEnv Env)[]? texEnvs = null)
    {
        var mat = (Material)RuntimeHelpers.GetUninitializedObject(typeof(Material));
        mat.m_Name = name;
        mat.assetsFile = assetsFile;
        mat.m_PathID = pathId;
        mat.m_Shader = shaderPtr ?? MakePPtr<Shader>(assetsFile, 0, 0L);
        mat.m_Parent = MakePPtr<Material>(assetsFile, 0, 0L);
        mat.m_ValidKeywords = validKeywords ?? [];
        mat.m_InvalidKeywords = invalidKeywords ?? [];
        mat.m_CustomRenderQueue = -1;
        mat.stringTagMap = [];
        mat.disabledShaderPasses = [];
        var props = (UnityPropertySheet)RuntimeHelpers.GetUninitializedObject(typeof(UnityPropertySheet));
        props.m_Floats = floats ?? [];
        props.m_Ints = [];
        props.m_Colors = [];
        props.m_TexEnvs = texEnvs?.Select(static t => new KeyValuePair<string, UnityTexEnv>(t.Key, t.Env)).ToArray() ?? [];
        mat.m_SavedProperties = props;
        return mat;
    }

    private static Material CreateSyntheticMaterial(
        string name,
        SerializedFile? assetsFile,
        long pathId,
        string[] validKeywords,
        string[] invalidKeywords,
        (string Key, float Value)[] floats) =>
        CreateSyntheticMaterial(
            name,
            assetsFile,
            pathId,
            shaderPtr: null,
            validKeywords: validKeywords,
            invalidKeywords: invalidKeywords,
            floats: floats.Select(static f => new KeyValuePair<string, float>(f.Key, f.Value)).ToArray());

    private static PPtr<T> MakePPtr<T>(SerializedFile? sf, int fileId, long pathId) where T : AssetStudio.Object
    {
        var ptr = (PPtr<T>)RuntimeHelpers.GetUninitializedObject(typeof(PPtr<T>));
        ptr.m_FileID = fileId;
        ptr.m_PathID = pathId;
        typeof(PPtr<T>).GetField("assetsFile", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public)?.SetValue(ptr, sf);
        return ptr;
    }

    private static byte[] BuildMinimalDxbcWithoutCbReads()
    {
        var body = new List<uint>();
        EmitDxbcInst(body, DxbcOpcode.DclTemps, 0, [1u]);
        EmitDxbcInst(body, DxbcOpcode.Ret, 0);
        return AssembleDxbc(DxbcShaderStage.Pixel, 5, 0, body);
    }

    private static byte[] BuildMinimalDxbcWithSingleCbRead(uint slot, uint register)
    {
        var body = new List<uint>();
        EmitDxbcInst(body, DxbcOpcode.DclTemps, 0, [1u]);
        uint[] dstR0 = [2u | (0xFu << 4) | ((uint)DxbcOperandType.Temp << 12) | (1u << 20), 0u];
        uint[] srcCb = [2u | (1u << 2) | (0xE4u << 4) | ((uint)DxbcOperandType.ConstantBuffer << 12) | (2u << 20), slot, register];
        EmitDxbcInst(body, DxbcOpcode.Mov, 0, dstR0, srcCb);
        EmitDxbcInst(body, DxbcOpcode.Ret, 0);
        return AssembleDxbc(DxbcShaderStage.Pixel, 5, 0, body);
    }

    private static byte[] BuildDxbcWithStructuredBuffer(uint slot, uint stride)
    {
        var body = new List<uint>();
        uint[] srvOp = [0u | ((uint)DxbcOperandType.Resource << 12) | (1u << 20), slot];
        EmitDxbcInst(body, DxbcOpcode.DclResourceStructured, 0, srvOp, stride);
        EmitDxbcInst(body, DxbcOpcode.Ret, 0);
        return AssembleDxbc(DxbcShaderStage.Pixel, 5, 0, body);
    }

    private static void EmitDxbcInst(List<uint> body, uint opcode, uint controls, params object[] parts)
    {
        var words = new List<uint> { 0u };
        foreach (var p in parts)
        {
            if (p is uint u) words.Add(u);
            else if (p is uint[] arr) words.AddRange(arr);
        }
        words[0] = (opcode & 0x7FFu) | ((controls & 0x1FFFu) << 11) | ((uint)words.Count << 24);
        body.AddRange(words);
    }

    private static byte[] AssembleDxbc(DxbcShaderStage stage, int major, int minor, List<uint> body)
    {
        var shex = new byte[(2 + body.Count) * 4];
        BinaryPrimitives.WriteUInt32LittleEndian(shex.AsSpan(0), ((uint)stage << 16) | ((uint)major << 4) | (uint)minor);
        BinaryPrimitives.WriteUInt32LittleEndian(shex.AsSpan(4), (uint)(2 + body.Count));
        for (int i = 0; i < body.Count; i++)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(shex.AsSpan((2 + i) * 4), body[i]);
        }

        const int headerSize = 36;
        int totalSize = headerSize + 8 + shex.Length;
        var result = new byte[totalSize];
        Encoding.ASCII.GetBytes("DXBC", result.AsSpan(0, 4));
        BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(20), 1u);
        BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(24), (uint)totalSize);
        BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(28), 1u);
        BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(32), headerSize);
        Encoding.ASCII.GetBytes("SHEX", result.AsSpan(headerSize, 4));
        BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(headerSize + 4), (uint)shex.Length);
        shex.CopyTo(result.AsSpan(headerSize + 8));
        return result;
    }

    private sealed record StubPassDef(
        string PassName,
        string Mode,
        ShaderPreviewState State,
        (string[] Keywords, ShaderPreviewStage Stage)[] VertexVariants,
        (string[] Keywords, ShaderPreviewStage Stage)[] PixelVariants)
        : ShaderPreviewPassDefinition(PassType.Normal, PassName, Mode, "", [0], [0])
    {
        public override bool HasDirect3D11 => VertexVariants.Length > 0 && PixelVariants.Length > 0;
    }

    private sealed class StubShaderPreviewReader(
        string name,
        IReadOnlyList<ShaderPreviewSubShader> subShaders,
        IReadOnlyDictionary<string, NVector4>? initialValues = null,
        IReadOnlySet<string>? propertyKeywords = null) : ShaderPreviewReader
    {
        public int PreparePassCallCount { get; private set; }
        public Func<StubPassDef, LegacyShaderPreviewPass?>? OnPreparePass { get; init; }

        public override string Name { get; } = name;
        public override IReadOnlyDictionary<string, NVector4> Values { get; } = initialValues ?? new Dictionary<string, NVector4>(StringComparer.Ordinal);
        public override IReadOnlyDictionary<string, string> TextureDefaults { get; } = new Dictionary<string, string>(StringComparer.Ordinal);
        public override IReadOnlyDictionary<string, string> Dependencies { get; } = new Dictionary<string, string>(StringComparer.Ordinal);
        public override IReadOnlySet<string> PropertyKeywords { get; } = propertyKeywords ?? new HashSet<string>(StringComparer.Ordinal);
        public override IReadOnlyList<ShaderPreviewSubShader> SubShaders { get; } = subShaders;

        protected override IEnumerable<IReadOnlyList<string>> GetVariantKeywords(ShaderPreviewPassDefinition pass, ShaderPreviewProgramKind kind)
        {
            if (pass is not StubPassDef def) return [];
            return kind switch
            {
                ShaderPreviewProgramKind.Vertex => def.VertexVariants.Select(static v => (IReadOnlyList<string>)v.Keywords),
                ShaderPreviewProgramKind.Pixel => def.PixelVariants.Select(static p => (IReadOnlyList<string>)p.Keywords),
                _ => []
            };
        }

        public override LegacyShaderPreviewPass PreparePass(
            ShaderPreviewSubShader subShader,
            ShaderPreviewPassDefinition pass,
            IReadOnlySet<string> enabledKeywords,
            IReadOnlyDictionary<string, NVector4> values)
        {
            PreparePassCallCount++;
            if (pass is not StubPassDef def)
            {
                throw new NotSupportedException("Expected StubPassDef.");
            }
            if (OnPreparePass?.Invoke(def) is { } custom)
            {
                return custom;
            }
            var vMatch = MatchVariants(def.VertexVariants, static v => v.Keywords, enabledKeywords, pass, ShaderPreviewProgramKind.Vertex)[0];
            var pMatch = MatchVariants(def.PixelVariants, static p => p.Keywords, enabledKeywords, pass, ShaderPreviewProgramKind.Pixel)[0];
            var mergedKeywords = vMatch.Keywords.Concat(pMatch.Keywords).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
            return new LegacyShaderPreviewPass(Name, def.PassName, def.Mode, mergedKeywords, def.State, vMatch.Stage, pMatch.Stage);
        }
    }
}

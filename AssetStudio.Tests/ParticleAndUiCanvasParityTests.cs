#nullable enable
using System;
using System.Collections;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using AssetStudio.Avalonia.Services;
using SkiaSharp;
using Xunit;
using NumMat4 = System.Numerics.Matrix4x4;
using NumVec2 = System.Numerics.Vector2;
using NumVec3 = System.Numerics.Vector3;
using NumVec4 = System.Numerics.Vector4;

namespace AssetStudio.Tests;

public sealed class ParticleAndUiCanvasParityTests
{
    [Fact]
    public void ParticleBuilder_CollectsMoreThan64Emitters_AndLinksDeepHierarchyAndExternalSubEmitters()
    {
        using var am = new AssetsManager { LazyLoading = true };
        var sfMain = CreateSyntheticSf(am, "CAB-deep-ps-main", "deep_ps_main.assets");
        var sfExt = CreateSyntheticSf(am, "CAB-deep-ps-ext", "deep_ps_ext.assets");

        // Build an 80-emitter hierarchy (well beyond the legacy 64-emitter truncation point).
        // Emitter 0 triggers emitter 75 (inside the same hierarchy) on Birth and an external-file emitter on Death.
        var rootGo = CreateSyntheticObj<GameObject>(sfMain, 1000, ClassIDType.GameObject);
        rootGo.m_Name = "LargeEffectRoot";
        rootGo.m_IsActive = true;
        var rootTr = CreateSyntheticObj<Transform>(sfMain, 1001, ClassIDType.Transform);
        rootTr.m_GameObject = new PPtr<GameObject>(0, rootGo.m_PathID, sfMain);
        rootTr.m_LocalScale = Vector3.One;
        rootTr.m_LocalRotation = new Quaternion(0f, 0f, 0f, 1f);
        rootGo.m_Transform = rootTr;

        var psFieldsByObj = new Dictionary<AssetStudio.Object, OrderedDictionary>(ReferenceEqualityComparer.Instance);
        var childPtrs = new List<PPtr<Transform>>();

        // External sub-emitter in sfExt with a PathID that collides with a local PathID in sfMain (5005)
        var extGo = CreateSyntheticObj<GameObject>(sfExt, 5000, ClassIDType.GameObject);
        extGo.m_Name = "ExternalBurstChild";
        extGo.m_IsActive = true;
        var extTr = CreateSyntheticObj<Transform>(sfExt, 5001, ClassIDType.Transform);
        extTr.m_GameObject = new PPtr<GameObject>(0, extGo.m_PathID, sfExt);
        extTr.m_LocalScale = Vector3.One;
        extTr.m_LocalRotation = new Quaternion(0f, 0f, 0f, 1f);
        extGo.m_Transform = extTr;
        var extPs = CreateSyntheticObj<AssetStudio.Object>(sfExt, 5005, ClassIDType.ParticleSystem);
        extGo.m_Components = new[]
        {
            new PPtr<Component>(0, extTr.m_PathID, sfExt),
            new PPtr<Component>(0, extPs.m_PathID, sfExt)
        };
        psFieldsByObj[extPs] = MakeBasicPsDict(extGo.m_PathID, rateOverTime: 0f, burstCount: 6f);

        // Local emitters 0..79 (emitter 0 lives on rootGo; emitters 1..79 are children)
        long emitter75PsPathId = 2000 + 75 * 10 + 2;
        var rootPs = CreateSyntheticObj<AssetStudio.Object>(sfMain, 2002, ClassIDType.ParticleSystem);
        rootGo.m_Components = new[]
        {
            new PPtr<Component>(0, rootTr.m_PathID, sfMain),
            new PPtr<Component>(0, rootPs.m_PathID, sfMain)
        };
        psFieldsByObj[rootPs] = MakeBasicPsDict(
            rootGo.m_PathID,
            rateOverTime: 10f,
            burstCount: 2f,
            subEmitters: new List<object>
            {
                new OrderedDictionary
                {
                    ["emitter"] = new OrderedDictionary { ["m_FileID"] = 0, ["m_PathID"] = emitter75PsPathId },
                    ["type"] = 0, // Birth
                    ["properties"] = 0,
                    ["emitProbability"] = 1f
                },
                new OrderedDictionary
                {
                    ["emitter"] = new OrderedDictionary { ["m_FileID"] = 1, ["m_PathID"] = extPs.m_PathID },
                    ["type"] = 2, // Death
                    ["properties"] = 0,
                    ["emitProbability"] = 1f
                }
            });

        for (int i = 1; i < 80; i++)
        {
            long baseId = 2000 + i * 10;
            var go = CreateSyntheticObj<GameObject>(sfMain, baseId, ClassIDType.GameObject);
            go.m_Name = $"Emitter_{i:D2}";
            go.m_IsActive = true;
            var tr = CreateSyntheticObj<Transform>(sfMain, baseId + 1, ClassIDType.Transform);
            tr.m_GameObject = new PPtr<GameObject>(0, go.m_PathID, sfMain);
            tr.m_Father = new PPtr<Transform>(0, rootTr.m_PathID, sfMain);
            tr.m_LocalScale = Vector3.One;
            tr.m_LocalRotation = new Quaternion(0f, 0f, 0f, 1f);
            go.m_Transform = tr;

            // Give child #5 a colliding PathID = 5005 to verify cross-file disambiguation
            long psPid = i == 5 ? 5005L : (baseId + 2);
            var ps = CreateSyntheticObj<AssetStudio.Object>(sfMain, psPid, ClassIDType.ParticleSystem);
            go.m_Components = new[]
            {
                new PPtr<Component>(0, tr.m_PathID, sfMain),
                new PPtr<Component>(0, ps.m_PathID, sfMain)
            };
            psFieldsByObj[ps] = MakeBasicPsDict(go.m_PathID, rateOverTime: 5f, burstCount: 1f);
            childPtrs.Add(new PPtr<Transform>(0, tr.m_PathID, sfMain));
        }
        rootTr.m_Children = childPtrs.ToArray();

        var resolver = new ParticleAssetResolver
        {
            ResolvePPtrObject = (sf, fid, pid) =>
            {
                if (pid == 0) return null;
                var targetSf = fid == 0 ? sf : (fid == 1 && ReferenceEquals(sf, sfMain) ? sfExt : null);
                return targetSf != null && targetSf.TryGetObject(pid, out var found) ? found : null;
            },
            ReadObjectFields = obj => psFieldsByObj.TryGetValue(obj, out var dict) ? dict : null
        };

        using var doc = ParticleSystemPreviewBuilder.BuildFromObject(rootGo, resolver);
        Assert.NotNull(doc);
        Assert.Equal(81, doc!.Emitters.Count); // 80 hierarchy emitters + 1 external sub-emitter

        var rootSpec = doc.Emitters[0];
        Assert.True(rootSpec.SubEmitters.Enabled);
        Assert.Equal(2, rootSpec.SubEmitters.SubEmitters.Count);

        int idx75 = rootSpec.SubEmitters.SubEmitters[0].TargetEmitterIndex;
        int idxExt = rootSpec.SubEmitters.SubEmitters[1].TargetEmitterIndex;
        Assert.InRange(idx75, 1, doc.Emitters.Count - 1);
        Assert.InRange(idxExt, 1, doc.Emitters.Count - 1);
        Assert.Equal("Emitter_75", doc.Emitters[idx75].Name);
        Assert.Equal("ExternalBurstChild", doc.Emitters[idxExt].Name);
        Assert.True(doc.Emitters[idx75].IsSubEmitterTarget);
        Assert.True(doc.Emitters[idxExt].IsSubEmitterTarget);
    }

    [Fact]
    public void ParticleBuilder_CustomShaderTextureSlotsBuiltInDefaultsAndMeshFallback_ResolveCleanly()
    {
        using var am = new AssetsManager { LazyLoading = true };
        var sf = CreateSyntheticSf(am, "CAB-custom-slots", "custom_slots.assets");

        var tex2D = CreateSyntheticRgbaTexture(sf, 101, "T_GlowCircle", 32, 32, (x, y) =>
        {
            float d = MathF.Sqrt((x - 15.5f) * (x - 15.5f) + (y - 15.5f) * (y - 15.5f));
            byte a = d < 12f ? (byte)240 : (byte)0;
            return (255, 220, 120, a);
        });
        var ramp1D = CreateSyntheticRgbaTexture(sf, 102, "T_OnlyGradient", 64, 2, (x, _) => ((byte)(x * 4), 180, 255, 255));

        // 1. Shader Graph _Texture2D slot resolves as primary color texture
        var sgMat = CreateSyntheticMaterial(sf, 201, "M_GlowGraph",
            texEnvs: new[] { ("_Texture2D", tex2D.m_PathID) });
        using var sgDoc = BuildSingleEmitterWithRenderer(sf, 300, sgMat.m_PathID, trailMatPathId: 0, renderMode: ParticleRenderMode.Billboard);
        Assert.NotNull(sgDoc.Emitters[0].TextureKey);
        Assert.Contains($":{tex2D.m_PathID}:", sgDoc.Emitters[0].TextureKey);

        // 2. Last-resort 1D gradient ramp binds ONLY when no 2D texture exists at all
        var rampOnlyMat = CreateSyntheticMaterial(sf, 202, "M_RampOnly",
            texEnvs: new[] { ("_GradientTexture", ramp1D.m_PathID) });
        using var rampDoc = BuildSingleEmitterWithRenderer(sf, 310, rampOnlyMat.m_PathID, trailMatPathId: 0, renderMode: ParticleRenderMode.Billboard);
        Assert.NotNull(rampDoc.Emitters[0].TextureKey);
        Assert.Contains(":ramp", rampDoc.Emitters[0].TextureKey);

        // 3. Built-in default materials (Sprites-Default / Default-Line) with _MainTex=null bind built-in procedural sprites/ribbons
        var defaultLineMat = CreateSyntheticMaterial(sf, 203, "Default-Line",
            texEnvs: new[] { ("_MainTex", 0L) });
        var spritesDefaultMat = CreateSyntheticMaterial(sf, 204, "Sprites-Default",
            texEnvs: new[] { ("_MainTex", 0L) });
        using var builtinDoc = BuildSingleEmitterWithRenderer(sf, 320, spritesDefaultMat.m_PathID, trailMatPathId: defaultLineMat.m_PathID, renderMode: ParticleRenderMode.Billboard, enableTrails: true);
        Assert.Equal("builtin:default_particle", builtinDoc.Emitters[0].TextureKey);
        Assert.Equal("builtin:default_ribbon", builtinDoc.Emitters[0].Trails.TrailTextureKey);
        Assert.True(builtinDoc.Textures.ContainsKey("builtin:default_particle"));
        Assert.True(builtinDoc.Textures.ContainsKey("builtin:default_ribbon"));

        // 4. Mesh-mode emitter with unset m_Mesh (PPtr(0:0)) synthesizes clean procedural 3D fallback geometry
        using var meshFallbackDoc = BuildSingleEmitterWithRenderer(sf, 330, sgMat.m_PathID, trailMatPathId: 0, renderMode: ParticleRenderMode.Mesh);
        Assert.Equal(ParticleRenderMode.Mesh, meshFallbackDoc.Emitters[0].RenderMode);
        Assert.NotNull(meshFallbackDoc.Emitters[0].MeshPreview);
        Assert.True(meshFallbackDoc.Emitters[0].MeshPreview!.Vertices.Length >= 4);
        Assert.True(meshFallbackDoc.Emitters[0].MeshPreview!.TriangleIndices.Length >= 6);
    }

    [Fact]
    public void ParticleFramingDistortionAndRibbonRenderer_ProduceVisibleFramesForSmallDelayedDistortionAndFadeInTrails()
    {
        using var renderer = new ParticleSystemPreviewRenderer();
        var opts = new ParticleRenderOptions { ShowGrid = false, ShowEmitterShapes = false, Backdrop = ParticleBackdropMode.Dark };
        using var bgBmp = renderer.RenderFrame(new ParticleSystemSimulator(new ParticleEffectDocument { Title = "Empty" }), new ParticleCameraState(), opts, 192, 192);
        var bgBytes = bgBmp.GetPixelSpan().ToArray();

        // 1. Delayed burst emitter + zero-scale root: root scale promoted and bounds probe advances past startDelay
        using var am = new AssetsManager { LazyLoading = true };
        var sf = CreateSyntheticSf(am, "CAB-delayed", "delayed.assets");
        var rootGo = CreateSyntheticObj<GameObject>(sf, 400, ClassIDType.GameObject);
        rootGo.m_Name = "DelayedBurst";
        rootGo.m_IsActive = true;
        var rootTr = CreateSyntheticObj<Transform>(sf, 401, ClassIDType.Transform);
        rootTr.m_GameObject = new PPtr<GameObject>(0, rootGo.m_PathID, sf);
        rootTr.m_LocalScale = Vector3.Zero; // scene-placed zero scale
        rootTr.m_LocalRotation = new Quaternion(0f, 0f, 0f, 1f);
        rootGo.m_Transform = rootTr;
        var ps = CreateSyntheticObj<AssetStudio.Object>(sf, 402, ClassIDType.ParticleSystem);
        rootGo.m_Components = new[]
        {
            new PPtr<Component>(0, rootTr.m_PathID, sf),
            new PPtr<Component>(0, ps.m_PathID, sf)
        };
        var psDict = MakeBasicPsDict(rootGo.m_PathID, rateOverTime: 0f, burstCount: 20f, startDelay: 1.4f, startSize: 0.4f, startSpeed: 1.2f);
        var resolver = new ParticleAssetResolver
        {
            ResolvePPtrObject = (f, _, pid) => f.TryGetObject(pid, out var o) ? o : null,
            ReadObjectFields = o => ReferenceEquals(o, ps) ? psDict : null
        };
        using var delayedDoc = ParticleSystemPreviewBuilder.BuildFromObject(rootGo, resolver);
        Assert.NotNull(delayedDoc);
        Assert.True(delayedDoc!.BoundsRadius < 6f, $"Expected tight simulated bounds after startDelay, got {delayedDoc.BoundsRadius}");
        Assert.True(delayedDoc.Emitters[0].WorldMatrix.M11 > 0.5f, "Zero-scale preview root should be promoted to unit scale");

        // 2. Distortion-only particle with tiny refraction strength alpha (0.04) renders visible translucent wisps
        var distortDoc = new ParticleEffectDocument
        {
            Title = "DistortWave",
            BoundsCenter = NumVec3.Zero,
            BoundsRadius = 1.0f,
            Emitters = new[]
            {
                new ParticleEmitterSpec
                {
                    Name = "Wave",
                    IsActiveInHierarchy = true,
                    IsRendererEnabled = true,
                    EmissionEnabled = true,
                    Duration = 2f,
                    Looping = true,
                    StartLifetime = ParticleMinMaxCurve.FromConstant(1.5f),
                    StartSpeed = ParticleMinMaxCurve.FromConstant(0f),
                    StartSizeX = ParticleMinMaxCurve.FromConstant(1.4f),
                    StartSizeY = ParticleMinMaxCurve.FromConstant(1.4f),
                    StartColor = ParticleMinMaxGradient.FromColor(new NumVec4(1f, 1f, 1f, 0.04f)),
                    RateOverTime = ParticleMinMaxCurve.FromConstant(4f),
                    ShapeEnabled = false,
                    RenderMode = ParticleRenderMode.Billboard,
                    DetectedBlendMode = ParticleBlendMode.AlphaBlend,
                    MaterialTint = new NumVec4(0.68f, 0.86f, 1.0f, 0.36f),
                    IsDistortionOnly = true
                }
            }
        };
        var distortSim = new ParticleSystemSimulator(distortDoc);
        distortSim.SeekTo(0.5f);
        var distortCam = new ParticleCameraState();
        distortCam.FrameBounds(distortDoc.BoundsCenter, distortDoc.BoundsRadius);
        using var distortFrame = renderer.RenderFrame(distortSim, distortCam, opts, 192, 192);
        int distortDiff = CountDiffPixels(distortFrame, bgBytes);
        Assert.True(distortDiff >= 40, $"Expected visible translucent distortion pixels, got {distortDiff}");

        // 3. Ribbon-mode trail emitter (RenderMode=None) whose ColorOverLifetime starts at alpha=0 (fade-in)
        // must still render the older visible vertices instead of being zeroed out by the age=0 head particle!
        var ribbonDoc = new ParticleEffectDocument
        {
            Title = "FadeInRibbon",
            BoundsCenter = NumVec3.Zero,
            BoundsRadius = 1.5f,
            Emitters = new[]
            {
                new ParticleEmitterSpec
                {
                    Name = "RibbonTrail",
                    IsActiveInHierarchy = true,
                    IsRendererEnabled = true,
                    EmissionEnabled = true,
                    Duration = 3f,
                    Looping = true,
                    StartLifetime = ParticleMinMaxCurve.FromConstant(1.2f),
                    StartSpeed = ParticleMinMaxCurve.FromConstant(2.0f),
                    StartSizeX = ParticleMinMaxCurve.FromConstant(0.18f),
                    StartSizeY = ParticleMinMaxCurve.FromConstant(0.18f),
                    StartColor = ParticleMinMaxGradient.FromColor(new NumVec4(0.2f, 0.9f, 1.0f, 1.0f)),
                    ColorOverLifetime = new ParticleColorModule
                    {
                        Enabled = true,
                        Gradient = new ParticleMinMaxGradient
                        {
                            Mode = ParticleMinMaxGradient.ModeGradient,
                            MaxGradient = new ParticleGradient
                            {
                                ColorKeys = new[] { new ParticleColorKey(0f, 1f, 1f, 1f, 1f), new ParticleColorKey(1f, 1f, 1f, 1f, 1f) },
                                AlphaKeys = new[] { new ParticleAlphaKey(0f, 0f), new ParticleAlphaKey(0.2f, 1f), new ParticleAlphaKey(1f, 1f) }
                            }
                        }
                    },
                    RateOverTime = ParticleMinMaxCurve.FromConstant(20f),
                    ShapeEnabled = true,
                    ShapeType = ParticleShapeType.Cone,
                    AngleDegrees = 0f,
                    Radius = 0.01f,
                    RenderMode = ParticleRenderMode.None,
                    Trails = new ParticleTrailModule
                    {
                        Enabled = true,
                        Mode = 1, // Ribbon
                        RibbonCount = 1,
                        Ratio = 1f,
                        InheritParticleColor = true,
                        SizeAffectsWidth = true,
                        WidthOverTrail = ParticleMinMaxCurve.FromConstant(1f),
                        ColorOverLifetime = ParticleMinMaxGradient.FromColor(NumVec4.One),
                        ColorOverTrail = ParticleMinMaxGradient.FromColor(NumVec4.One),
                        HasTrailMaterial = true,
                        TrailBlendMode = ParticleBlendMode.Additive,
                        TrailMaterialTint = NumVec4.One
                    }
                }
            }
        };
        var ribbonSim = new ParticleSystemSimulator(ribbonDoc);
        ribbonSim.SeekTo(0.8f);
        var ribbonCam = new ParticleCameraState();
        ribbonCam.FrameBounds(ribbonDoc.BoundsCenter, ribbonDoc.BoundsRadius);
        using var ribbonFrame = renderer.RenderFrame(ribbonSim, ribbonCam, opts, 192, 192);
        int ribbonDiff = CountDiffPixels(ribbonFrame, bgBytes);
        Assert.True(ribbonDiff >= 30, $"Expected visible fade-in ribbon trail pixels, got {ribbonDiff}");
    }

    [Fact]
    public void ParticleRendererAndBuilder_SubPixelMeshParticlesAndSlowGrowingLowRateEmitters_RemainVisible()
    {
        using var renderer = new ParticleSystemPreviewRenderer();
        var opts = new ParticleRenderOptions { ShowGrid = false, ShowEmitterShapes = false, Backdrop = ParticleBackdropMode.Dark };
        using var bgBmp = renderer.RenderFrame(new ParticleSystemSimulator(new ParticleEffectDocument { Title = "Empty" }), new ParticleCameraState(), opts, 192, 192);
        var bgBytes = bgBmp.GetPixelSpan().ToArray();

        // 1. Sub-pixel 3D mesh particle (tiny 0.015-unit crown mesh scattered across a 12-unit field)
        // must expand to minimum screen span instead of vanishing between pixel centers.
        var tinyCrown = new ParticleMeshWireframe
        {
            Vertices = new[]
            {
                new NumVec3(-0.015f, 0f, -0.015f),
                new NumVec3(0.015f, 0f, -0.015f),
                new NumVec3(0.015f, 0.015f, 0.015f),
                new NumVec3(-0.015f, 0.015f, 0.015f)
            },
            TriangleIndices = new[] { 0, 1, 2, 0, 2, 3 },
            UVs = new[]
            {
                new NumVec2(0f, 0f), new NumVec2(1f, 0f),
                new NumVec2(1f, 1f), new NumVec2(0f, 1f)
            },
            BoundsRadius = 0.025f
        };
        var meshDoc = new ParticleEffectDocument
        {
            Title = "SubPixelSplash",
            BoundsCenter = NumVec3.Zero,
            BoundsRadius = 12f,
            Emitters = new[]
            {
                new ParticleEmitterSpec
                {
                    Name = "Splash",
                    IsActiveInHierarchy = true,
                    IsRendererEnabled = true,
                    EmissionEnabled = true,
                    Duration = 5f,
                    Looping = true,
                    StartLifetime = ParticleMinMaxCurve.FromConstant(1.8f),
                    StartSpeed = ParticleMinMaxCurve.FromConstant(0f),
                    StartSizeX = ParticleMinMaxCurve.FromConstant(2f),
                    StartSizeY = ParticleMinMaxCurve.FromConstant(2f),
                    StartSizeZ = ParticleMinMaxCurve.FromConstant(2f),
                    StartColor = ParticleMinMaxGradient.FromColor(new NumVec4(0.8f, 0.9f, 1f, 0.9f)),
                    RateOverTime = ParticleMinMaxCurve.FromConstant(40f),
                    ShapeEnabled = true,
                    ShapeType = ParticleShapeType.Circle,
                    Radius = 8f,
                    RenderMode = ParticleRenderMode.Mesh,
                    MeshPreview = tinyCrown,
                    DetectedBlendMode = ParticleBlendMode.Additive,
                    MaterialTint = NumVec4.One
                }
            }
        };
        var meshSim = new ParticleSystemSimulator(meshDoc);
        meshSim.SeekTo(1.2f);
        var meshCam = new ParticleCameraState();
        meshCam.FrameBounds(meshDoc.BoundsCenter, meshDoc.BoundsRadius);
        using var meshFrame = renderer.RenderFrame(meshSim, meshCam, opts, 192, 192);
        int meshDiff = CountDiffPixels(meshFrame, bgBytes);
        Assert.True(meshDiff >= 30, $"Expected visible sub-pixel mesh splashes, got {meshDiff}");

        // 2. Low-rate grow-over-lifetime emitter (2/s rate, 2s lifetime, size grows from 0.001 to 0.1)
        // must probe far enough to measure mature particle size and frame tightly instead of static extent.
        using var am = new AssetsManager { LazyLoading = true };
        var sf = CreateSyntheticSf(am, "CAB-lowrate", "lowrate.assets");
        var go = CreateSyntheticObj<GameObject>(sf, 8100, ClassIDType.GameObject);
        go.m_Name = "LowRateGrow";
        go.m_IsActive = true;
        var tr = CreateSyntheticObj<Transform>(sf, 8101, ClassIDType.Transform);
        tr.m_GameObject = new PPtr<GameObject>(0, go.m_PathID, sf);
        tr.m_LocalScale = Vector3.One;
        tr.m_LocalRotation = new Quaternion(0f, 0f, 0f, 1f);
        go.m_Transform = tr;
        var ps = CreateSyntheticObj<AssetStudio.Object>(sf, 8102, ClassIDType.ParticleSystem);
        go.m_Components = new[]
        {
            new PPtr<Component>(0, tr.m_PathID, sf),
            new PPtr<Component>(0, ps.m_PathID, sf)
        };
        var psDict = MakeBasicPsDict(go.m_PathID, rateOverTime: 2f, burstCount: 0f, startDelay: 0f, startSize: 0.08f, startSpeed: 0f);
        psDict["lengthInSec"] = 1f;
        psDict["ShapeModule"] = new OrderedDictionary { ["enabled"] = (byte)0 };
        var initMod = (OrderedDictionary)psDict["InitialModule"]!;
        initMod["startLifetime"] = new OrderedDictionary { ["minMaxState"] = 0, ["scalar"] = 2f };
        var resolver = new ParticleAssetResolver
        {
            ResolvePPtrObject = (f, _, pid) => f.TryGetObject(pid, out var o) ? o : null,
            ReadObjectFields = o => ReferenceEquals(o, ps) ? psDict : null
        };
        using var lowRateDoc = ParticleSystemPreviewBuilder.BuildFromObject(go, resolver);
        Assert.NotNull(lowRateDoc);
        Assert.True(lowRateDoc!.BoundsRadius <= 0.25f, $"Expected tight bounds for small stationary low-rate emitter, got {lowRateDoc.BoundsRadius}");
    }

    [Theory]
    [InlineData(2017, 4, 40)]
    [InlineData(2019, 3, 10)]
    [InlineData(2021, 3, 30)]
    [InlineData(6000, 0, 30)]
    public void UiCanvasBuilder_StrippedTypeTreeBinaryFallbacks_ParseCoreUnityUiComponentsAcrossVersions(int major, int minor, int patch)
    {
        var ver = new[] { major, minor, patch, 1 };

        // 1. Image
        byte[] imgBytes = BuildStrippedImageBytes(ver, spriteFileId: 1, spritePathId: 777L, imageType: 1, fillAmount: 0.75f, r: 0.25f, g: 0.5f, b: 0.75f, a: 0.9f);
        var imgDict = UiCanvasPreviewBuilder.TryReadKnownUiMonoBehaviourBinaryFallback(CreateObjectReader(ver, imgBytes), "Image", "UnityEngine.UI");
        Assert.NotNull(imgDict);
        Assert.Equal(1, Convert.ToInt32(imgDict!["m_Type"]));
        Assert.InRange(Convert.ToSingle(imgDict["m_FillAmount"]), 0.74f, 0.76f);
        var spritePtr = Assert.IsType<OrderedDictionary>(imgDict["m_Sprite"]);
        Assert.Equal(1, Convert.ToInt32(spritePtr["m_FileID"]));
        Assert.Equal(777L, Convert.ToInt64(spritePtr["m_PathID"]));

        // 2. RawImage
        byte[] rawBytes = BuildStrippedRawImageBytes(ver, texFileId: 2, texPathId: 888L, u: 0.1f, v: 0.2f, w: 0.5f, h: 0.6f);
        var rawDict = UiCanvasPreviewBuilder.TryReadKnownUiMonoBehaviourBinaryFallback(CreateObjectReader(ver, rawBytes), "RawImage", "UnityEngine.UI");
        Assert.NotNull(rawDict);
        var texPtr = Assert.IsType<OrderedDictionary>(rawDict!["m_Texture"]);
        Assert.Equal(888L, Convert.ToInt64(texPtr["m_PathID"]));
        var uvRect = Assert.IsType<OrderedDictionary>(rawDict["m_UVRect"]);
        Assert.InRange(Convert.ToSingle(uvRect["width"]), 0.49f, 0.51f);

        // 3. Legacy Text
        byte[] txtBytes = BuildStrippedLegacyTextBytes(ver, fontPathId: 999L, fontSize: 28, text: "Hello Parity UI");
        var txtDict = UiCanvasPreviewBuilder.TryReadKnownUiMonoBehaviourBinaryFallback(CreateObjectReader(ver, txtBytes), "Text", "UnityEngine.UI");
        Assert.NotNull(txtDict);
        Assert.Equal("Hello Parity UI", txtDict!["m_Text"]?.ToString());
        var fontData = Assert.IsType<OrderedDictionary>(txtDict["m_FontData"]);
        Assert.Equal(28, Convert.ToInt32(fontData["m_FontSize"]));

        // 4. CanvasScaler
        byte[] scalerBytes = BuildStrippedCanvasScalerBytes(ver, scaleMode: 1, refW: 1920f, refH: 1080f, match: 0.5f);
        var scalerDict = UiCanvasPreviewBuilder.TryReadKnownUiMonoBehaviourBinaryFallback(CreateObjectReader(ver, scalerBytes), "CanvasScaler", "UnityEngine.UI");
        Assert.NotNull(scalerDict);
        Assert.Equal(1, Convert.ToInt32(scalerDict!["m_UiScaleMode"]));
        var refRes = Assert.IsType<OrderedDictionary>(scalerDict["m_ReferenceResolution"]);
        Assert.Equal(1920f, Convert.ToSingle(refRes["x"]));
        Assert.Equal(1080f, Convert.ToSingle(refRes["y"]));

        // 5. Mask & RectMask2D
        byte[] maskBytes = BuildStrippedMaskBytes(showMaskGraphic: false);
        var maskDict = UiCanvasPreviewBuilder.TryReadKnownUiMonoBehaviourBinaryFallback(CreateObjectReader(ver, maskBytes), "Mask", "UnityEngine.UI");
        Assert.NotNull(maskDict);
        Assert.False(Convert.ToBoolean(maskDict!["m_ShowMaskGraphic"]));

        byte[] rectMaskBytes = BuildStrippedRectMask2DBytes(includePadding: major >= 2020, padL: 4f, padB: 6f, padR: 8f, padT: 10f);
        var rectMaskDict = UiCanvasPreviewBuilder.TryReadKnownUiMonoBehaviourBinaryFallback(CreateObjectReader(ver, rectMaskBytes), "RectMask2D", "UnityEngine.UI");
        Assert.NotNull(rectMaskDict);
        if (major >= 2020)
        {
            var pad = Assert.IsType<OrderedDictionary>(rectMaskDict!["m_Padding"]);
            Assert.Equal(4f, Convert.ToSingle(pad["x"]));
        }

        // 6. LayoutElement, HorizontalLayoutGroup, GridLayoutGroup, Outline
        byte[] leBytes = BuildStrippedLayoutElementBytes(ignoreLayout: true, prefW: 320f, prefH: 96f);
        var leDict = UiCanvasPreviewBuilder.TryReadKnownUiMonoBehaviourBinaryFallback(CreateObjectReader(ver, leBytes), "LayoutElement", "UnityEngine.UI");
        Assert.NotNull(leDict);
        Assert.True(Convert.ToBoolean(leDict!["m_IgnoreLayout"]));
        Assert.Equal(320f, Convert.ToSingle(leDict["m_PreferredWidth"]));

        byte[] hlgBytes = BuildStrippedBoxLayoutGroupBytes(spacing: 12f, reverse: major >= 2020);
        var hlgDict = UiCanvasPreviewBuilder.TryReadKnownUiMonoBehaviourBinaryFallback(CreateObjectReader(ver, hlgBytes), "HorizontalLayoutGroup", "UnityEngine.UI");
        Assert.NotNull(hlgDict);
        Assert.Equal(12f, Convert.ToSingle(hlgDict!["m_Spacing"]));

        byte[] glgBytes = BuildStrippedGridLayoutGroupBytes(cellW: 64f, cellH: 48f, constraintCount: 4);
        var glgDict = UiCanvasPreviewBuilder.TryReadKnownUiMonoBehaviourBinaryFallback(CreateObjectReader(ver, glgBytes), "GridLayoutGroup", "UnityEngine.UI");
        Assert.NotNull(glgDict);
        Assert.Equal(4, Convert.ToInt32(glgDict!["m_ConstraintCount"]));

        byte[] outBytes = BuildStrippedShadowBytes(distX: 2f, distY: -2f);
        var outDict = UiCanvasPreviewBuilder.TryReadKnownUiMonoBehaviourBinaryFallback(CreateObjectReader(ver, outBytes), "Outline", "UnityEngine.UI");
        Assert.NotNull(outDict);
        var effDist = Assert.IsType<OrderedDictionary>(outDict!["m_EffectDistance"]);
        Assert.Equal(2f, Convert.ToSingle(effDist["x"]));

        // 7. Namespace guard: unrelated script named Image in a custom namespace must NOT be misparsed
        var rejected = UiCanvasPreviewBuilder.TryReadKnownUiMonoBehaviourBinaryFallback(CreateObjectReader(ver, imgBytes), "Image", "CustomApp.Gameplay");
        Assert.Null(rejected);

        // 8. Truncated / corrupted buffers must return null safely without throwing
        Assert.Null(UiCanvasPreviewBuilder.TryReadKnownUiMonoBehaviourBinaryFallback(CreateObjectReader(ver, new byte[12]), "Image", "UnityEngine.UI"));
        Assert.Null(UiCanvasPreviewBuilder.TryReadKnownUiMonoBehaviourBinaryFallback(CreateObjectReader(ver, Enumerable.Repeat((byte)0xFF, 96).ToArray()), "Text", "UnityEngine.UI"));
    }

    [Theory]
    [InlineData(2019, 3, 10, false, 48)]
    [InlineData(2022, 3, 7, false, 52)]
    [InlineData(6000, 0, 30, true, 52)]
    public void UiCanvasBuilder_StrippedTypeTreeBinaryFallbacks_ParseTmpTextFontAssetAndSettingsAcrossEras(
        int major, int minor, int patch, bool eraB, int glyphStride)
    {
        var ver = new[] { major, minor, patch, 1 };

        // 1. TextMeshProUGUI
        byte[] tmpBytes = BuildStrippedTmpTextBytes(ver, text: "Score: 999", fontAssetFileId: 1, fontAssetPathId: 4242L, fontSize: 42f, horizAlign: 2, vertAlign: 512);
        var tmpDict = UiCanvasPreviewBuilder.TryReadKnownUiMonoBehaviourBinaryFallback(CreateObjectReader(ver, tmpBytes), "TextMeshProUGUI", "TMPro");
        Assert.NotNull(tmpDict);
        Assert.Equal("Score: 999", tmpDict!["m_text"]?.ToString());
        Assert.InRange(Convert.ToSingle(tmpDict["m_fontSize"]), 41.9f, 42.1f);
        var faPtr = Assert.IsType<OrderedDictionary>(tmpDict["m_fontAsset"]);
        Assert.Equal(1, Convert.ToInt32(faPtr["m_FileID"]));
        Assert.Equal(4242L, Convert.ToInt64(faPtr["m_PathID"]));

        // 2. TMP_FontAsset (Era A 2019/2022 + Era B 6000.0, both 48B and 52B glyph strides)
        byte[] fontAssetBytes = BuildStrippedTmpFontAssetBytes(ver, eraB, glyphStride, familyName: "ParitySans", atlasPathId: 5555L, glyphUnicode: 'A');
        var faDict = UiCanvasPreviewBuilder.TryReadKnownUiMonoBehaviourBinaryFallback(CreateObjectReader(ver, fontAssetBytes), "TMP_FontAsset", "TMPro");
        Assert.NotNull(faDict);
        var faceInfo = Assert.IsType<OrderedDictionary>(faDict!["m_FaceInfo"]);
        Assert.Equal("ParitySans", faceInfo["m_FamilyName"]?.ToString());
        var atlasList = Assert.IsAssignableFrom<IList>(faDict["m_AtlasTextures"]);
        Assert.Single(atlasList);
        var atlas0 = Assert.IsType<OrderedDictionary>(atlasList[0]);
        Assert.Equal(5555L, Convert.ToInt64(atlas0["m_PathID"]));
        var glyphs = Assert.IsAssignableFrom<IList>(faDict["m_GlyphTable"]);
        var chars = Assert.IsAssignableFrom<IList>(faDict["m_CharacterTable"]);
        Assert.Single(glyphs);
        Assert.Single(chars);

        // 3. TMP_Settings (Era A + Era B)
        byte[] settingsBytes = BuildStrippedTmpSettingsBytes(eraB, defaultFontFileId: 2, defaultFontPathId: 9001L, fallbackFontPathId: 9002L);
        var settingsDict = UiCanvasPreviewBuilder.TryReadKnownUiMonoBehaviourBinaryFallback(CreateObjectReader(ver, settingsBytes), "TMP_Settings", "TMPro");
        Assert.NotNull(settingsDict);
        var defPtr = Assert.IsType<OrderedDictionary>(settingsDict!["m_defaultFontAsset"]);
        Assert.Equal(2, Convert.ToInt32(defPtr["m_FileID"]));
        Assert.Equal(9001L, Convert.ToInt64(defPtr["m_PathID"]));
        var fbList = Assert.IsAssignableFrom<IList>(settingsDict["m_fallbackFontAssets"]);
        Assert.Single(fbList);
        Assert.Equal(9002L, Convert.ToInt64(((OrderedDictionary)fbList[0]!)["m_PathID"]));
    }

    [Fact]
    public void UiCanvasBuilder_ResolvesMissingTmpFontAssetViaTmpSettingsAndMaterialAtlasFallback()
    {
        using var am = new AssetsManager { LazyLoading = true };
        var sf = CreateSyntheticSf(am, "CAB-tmp-default", "tmp_default.assets");

        // Create SDF atlas texture containing glyph 'A' (65)
        var atlasTex = CreateSyntheticRgbaTexture(sf, 7001, "T_DefaultSdfAtlas", 64, 64, (x, y) =>
        {
            float dx = x - 16f;
            float dy = y - 16f;
            float dist = MathF.Sqrt(dx * dx + dy * dy);
            byte sdf = (byte)Math.Clamp((int)MathF.Round((0.5f + (10f - dist) * 0.05f) * 255f), 0, 255);
            return (255, 255, 255, sdf);
        });

        // Material holding _MainTex -> atlasTex (used to verify material-backed TMP atlas lookup)
        var fontMat = CreateSyntheticMaterial(sf, 7002, "M_DefaultSdfMat", texEnvs: new[] { ("_MainTex", atlasTex.m_PathID) });

        // MonoScripts for TMP_Settings, TMP_FontAsset, TextMeshProUGUI
        var msSettings = CreateSyntheticMonoScript(sf, 7101, "TMP_Settings", "TMPro", "Unity.TextMeshPro.dll");
        var msFontAsset = CreateSyntheticMonoScript(sf, 7102, "TMP_FontAsset", "TMPro", "Unity.TextMeshPro.dll");
        var msTmpText = CreateSyntheticMonoScript(sf, 7103, "TextMeshProUGUI", "TMPro", "Unity.TextMeshPro.dll");

        // TMP_FontAsset with EMPTY m_AtlasTextures/atlas, relying on material._MainTex fallback!
        var defaultFontMb = CreateSyntheticMonoBehaviour(sf, 7201, msFontAsset.m_PathID, "DefaultSdfFont");
        var settingsMb = CreateSyntheticMonoBehaviour(sf, 7202, msSettings.m_PathID, "TMP Settings");

        // Canvas + child TMP node whose m_fontAsset is NULL (PPtr(0:0))!
        var canvasGo = CreateSyntheticObj<GameObject>(sf, 7300, ClassIDType.GameObject);
        canvasGo.m_Name = "HudCanvas";
        canvasGo.m_IsActive = true;
        var canvasRt = CreateSyntheticRectTransform(sf, 7301, canvasGo.m_PathID, Vector2.Zero, new Vector2(1f, 1f), Vector2.Zero);
        canvasGo.m_Transform = canvasRt;
        var canvasComp = CreateSyntheticObj<AssetStudio.Object>(sf, 7302, ClassIDType.Canvas);

        var labelGo = CreateSyntheticObj<GameObject>(sf, 7310, ClassIDType.GameObject);
        labelGo.m_Name = "NullFontLabel";
        labelGo.m_IsActive = true;
        var labelRt = CreateSyntheticRectTransform(sf, 7311, labelGo.m_PathID, new Vector2(0.5f, 0.5f), new Vector2(0.5f, 0.5f), new Vector2(240f, 80f));
        labelRt.m_Father = new PPtr<Transform>(0, canvasRt.m_PathID, sf);
        labelGo.m_Transform = labelRt;
        canvasRt.m_Children = new[] { new PPtr<Transform>(0, labelRt.m_PathID, sf) };

        var tmpMb = CreateSyntheticMonoBehaviour(sf, 7312, msTmpText.m_PathID, "");
        tmpMb.m_GameObject = new PPtr<GameObject>(0, labelGo.m_PathID, sf);

        canvasGo.m_Components = new[]
        {
            new PPtr<Component>(0, canvasRt.m_PathID, sf),
            new PPtr<Component>(0, canvasComp.m_PathID, sf)
        };
        labelGo.m_Components = new[]
        {
            new PPtr<Component>(0, labelRt.m_PathID, sf),
            new PPtr<Component>(0, tmpMb.m_PathID, sf)
        };

        // Populate ObjectInfo table so DiscoverDefaultTmpFontCandidatesCore discovers TMP_Settings & TMP_FontAsset
        sf.m_Objects.Add(new ObjectInfo { m_PathID = msSettings.m_PathID, classID = (int)ClassIDType.MonoScript });
        sf.m_Objects.Add(new ObjectInfo { m_PathID = msFontAsset.m_PathID, classID = (int)ClassIDType.MonoScript });
        sf.m_Objects.Add(new ObjectInfo { m_PathID = msTmpText.m_PathID, classID = (int)ClassIDType.MonoScript });
        sf.m_Objects.Add(new ObjectInfo { m_PathID = defaultFontMb.m_PathID, classID = (int)ClassIDType.MonoBehaviour });
        sf.m_Objects.Add(new ObjectInfo { m_PathID = settingsMb.m_PathID, classID = (int)ClassIDType.MonoBehaviour });

        var mbFields = new Dictionary<MonoBehaviour, OrderedDictionary>(ReferenceEqualityComparer.Instance)
        {
            [settingsMb] = new OrderedDictionary
            {
                ["m_defaultFontAsset"] = new OrderedDictionary { ["m_FileID"] = 0, ["m_PathID"] = defaultFontMb.m_PathID }
            },
            [defaultFontMb] = new OrderedDictionary
            {
                ["m_Name"] = "DefaultSdfFont",
                ["material"] = new OrderedDictionary { ["m_FileID"] = 0, ["m_PathID"] = fontMat.m_PathID },
                ["m_AtlasTextures"] = new List<object>(), // empty -> forces material._MainTex fallback!
                ["m_FaceInfo"] = new OrderedDictionary
                {
                    ["m_FamilyName"] = "DefaultSdf",
                    ["m_PointSize"] = 32f,
                    ["m_LineHeight"] = 36f,
                    ["m_AscentLine"] = 28f,
                    ["m_DescentLine"] = -8f
                },
                ["m_GlyphTable"] = new List<object>
                {
                    new OrderedDictionary
                    {
                        ["m_Index"] = 1u,
                        ["m_Scale"] = 1f,
                        ["m_AtlasIndex"] = 0,
                        ["m_Metrics"] = new OrderedDictionary
                        {
                            ["m_Width"] = 24f, ["m_Height"] = 24f,
                            ["m_HorizontalBearingX"] = 2f, ["m_HorizontalBearingY"] = 22f, ["m_HorizontalAdvance"] = 26f
                        },
                        ["m_GlyphRect"] = new OrderedDictionary { ["m_X"] = 4, ["m_Y"] = 4, ["m_Width"] = 24, ["m_Height"] = 24 }
                    }
                },
                ["m_CharacterTable"] = new List<object>
                {
                    new OrderedDictionary { ["m_Unicode"] = (uint)'A', ["m_GlyphIndex"] = 1u, ["m_Scale"] = 1f }
                },
                ["m_AtlasWidth"] = 64,
                ["m_AtlasHeight"] = 64,
                ["m_AtlasPadding"] = 4
            },
            [tmpMb] = new OrderedDictionary
            {
                ["m_text"] = "AAA",
                ["m_fontAsset"] = new OrderedDictionary { ["m_FileID"] = 0, ["m_PathID"] = 0L }, // NULL!
                ["m_fontColor"] = new OrderedDictionary { ["r"] = 1f, ["g"] = 0.95f, ["b"] = 0.2f, ["a"] = 1f },
                ["m_fontSize"] = 40f,
                ["m_HorizontalAlignment"] = 2,
                ["m_VerticalAlignment"] = 512
            }
        };

        var resolver = new UiAssetResolver(
            ResolvePPtrObject: (f, _, pid) => f.TryGetObject(pid, out var o) ? o : null,
            ReadMonoBehaviourFields: mb => mbFields.TryGetValue(mb, out var d) ? d : null,
            ReadObjectFields: o => o.type == ClassIDType.Canvas
                ? new OrderedDictionary { ["m_Enabled"] = (byte)1, ["m_RenderMode"] = 0 }
                : null);

        using var doc = UiCanvasPreviewBuilder.BuildFromGameObject(canvasGo, resolver);
        Assert.Equal(1, doc.TmpTextCount);
        var labelNode = doc.NodesByPathId[labelGo.m_PathID];
        Assert.NotNull(labelNode.TmpText);
        Assert.False(string.IsNullOrEmpty(labelNode.TmpText!.TmpFontResourceKey));
        Assert.True(doc.Resources.TryGetTmpFont(labelNode.TmpText.TmpFontResourceKey!, out var resolvedFont));
        Assert.NotNull(resolvedFont);
        Assert.True(resolvedFont!.HasRenderableAtlas, "Expected TMP_Settings default font + material._MainTex atlas to resolve cleanly");
    }

    [Fact]
    public void UiAndParticleSceneLoader_AutoDiscoversManagedDirectory_AndGracefullySkipsIl2CppLayouts()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), "as_managed_disc_" + Guid.NewGuid().ToString("N"));
        try
        {
            string monoDataDir = Path.Combine(tempRoot, "MonoApp", "Sample_Data");
            string managedDir = Path.Combine(monoDataDir, "Managed");
            Directory.CreateDirectory(managedDir);
            File.WriteAllBytes(Path.Combine(managedDir, "Synthetic.dll"), Array.Empty<byte>());

            string il2cppDataDir = Path.Combine(tempRoot, "Il2CppApp", "Sample_Data");
            Directory.CreateDirectory(Path.Combine(il2cppDataDir, "il2cpp_data", "Metadata"));

            using var monoAm = new AssetsManager { LazyLoading = true, ProjectRoot = Path.Combine(tempRoot, "MonoApp") };
            var monoSf = CreateSyntheticSf(monoAm, "CAB-mono", "resources.assets");
            monoSf.originalPath = Path.Combine(monoDataDir, "resources.assets");

            string? discoveredMono = UiAndParticleSceneLoader.TryDiscoverManagedDirectory(monoSf);
            Assert.NotNull(discoveredMono);
            Assert.Equal(Path.GetFullPath(managedDir), discoveredMono, ignoreCase: true);

            // Also verify discovery from ProjectRoot alone when originalPath is empty
            var monoSfRootOnly = CreateSyntheticSf(monoAm, "CAB-mono2", "level0");
            monoSfRootOnly.originalPath = string.Empty;
            string? discoveredFromRoot = UiAndParticleSceneLoader.TryDiscoverManagedDirectory(monoSfRootOnly);
            Assert.NotNull(discoveredFromRoot);
            Assert.Equal(Path.GetFullPath(managedDir), discoveredFromRoot, ignoreCase: true);

            // IL2CPP layout has no Managed/ folder -> must return null cleanly without throwing
            using var il2cppAm = new AssetsManager { LazyLoading = true, ProjectRoot = il2cppDataDir };
            var il2cppSf = CreateSyntheticSf(il2cppAm, "CAB-il2cpp", "resources.assets");
            il2cppSf.originalPath = Path.Combine(il2cppDataDir, "resources.assets");
            Assert.Null(UiAndParticleSceneLoader.TryDiscoverManagedDirectory(il2cppSf));
            Assert.Null(UiAndParticleSceneLoader.TryGetOrLoadAutoAssemblyLoader(il2cppSf));
        }
        finally
        {
            try { if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    // -------------------------------------------------------------------------
    // Synthetic Asset & Binary Payload Builders
    // -------------------------------------------------------------------------

    private static SerializedFile CreateSyntheticSf(AssetsManager am, string cabName, string fileName)
    {
        var sf = (SerializedFile)RuntimeHelpers.GetUninitializedObject(typeof(SerializedFile));
        typeof(SerializedFile).GetField("objectCollectionLock", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)?.SetValue(sf, new object());
        sf.assetsManager = am;
        sf.fileName = fileName;
        sf.originalPath = fileName;
        sf.m_TargetPlatform = BuildTarget.StandaloneWindows64;
        sf.version = new[] { 2022, 3, 20, 1 };
        sf.unityVersion = "2022.3.20f1";
        sf.header = new SerializedFileHeader { m_Version = SerializedFileFormatVersion.LargeFilesSupport };
        sf.Objects = new List<AssetStudio.Object>();
        sf.ObjectsDic = new Dictionary<long, AssetStudio.Object>();
        sf.ObjectInfoDic = new Dictionary<long, ObjectInfo>();
        sf.m_Objects = new List<ObjectInfo>();
        sf.m_Externals = new List<FileIdentifier>();
        am.assetsFileList.Add(sf);
        return sf;
    }

    private static T CreateSyntheticObj<T>(SerializedFile sf, long pathId, ClassIDType classId) where T : AssetStudio.Object
    {
        var obj = (T)RuntimeHelpers.GetUninitializedObject(typeof(T));
        obj.assetsFile = sf;
        obj.m_PathID = pathId;
        obj.type = classId;
        obj.version = sf.version;
        obj.platform = sf.m_TargetPlatform;
        sf.AddObject(obj);
        return obj;
    }

    private static MonoScript CreateSyntheticMonoScript(SerializedFile sf, long pathId, string className, string ns, string asmName)
    {
        var ms = CreateSyntheticObj<MonoScript>(sf, pathId, ClassIDType.MonoScript);
        ms.m_Name = className;
        ms.m_ClassName = className;
        ms.m_Namespace = ns;
        ms.m_AssemblyName = asmName;
        return ms;
    }

    private static MonoBehaviour CreateSyntheticMonoBehaviour(SerializedFile sf, long pathId, long scriptPathId, string name)
    {
        var mb = CreateSyntheticObj<MonoBehaviour>(sf, pathId, ClassIDType.MonoBehaviour);
        mb.m_Enabled = 1;
        mb.m_Name = name;
        mb.m_Script = new PPtr<MonoScript>(0, scriptPathId, sf);
        return mb;
    }

    private static RectTransform CreateSyntheticRectTransform(SerializedFile sf, long pathId, long goPathId, Vector2 anchorMin, Vector2 anchorMax, Vector2 sizeDelta)
    {
        var rt = CreateSyntheticObj<RectTransform>(sf, pathId, ClassIDType.RectTransform);
        rt.m_GameObject = new PPtr<GameObject>(0, goPathId, sf);
        rt.m_LocalScale = Vector3.One;
        rt.m_LocalRotation = new Quaternion(0f, 0f, 0f, 1f);
        rt.m_AnchorMin = anchorMin;
        rt.m_AnchorMax = anchorMax;
        rt.m_SizeDelta = sizeDelta;
        rt.m_Pivot = new Vector2(0.5f, 0.5f);
        rt.m_AnchoredPosition = Vector2.Zero;
        return rt;
    }

    private static Texture2D CreateSyntheticRgbaTexture(
        SerializedFile sf,
        long pathId,
        string name,
        int width,
        int height,
        Func<int, int, (byte r, byte g, byte b, byte a)> pixelGenerator)
    {
        var tex = CreateSyntheticObj<Texture2D>(sf, pathId, ClassIDType.Texture2D);
        tex.m_Name = name;
        tex.m_Width = width;
        tex.m_Height = height;
        tex.m_TextureFormat = TextureFormat.RGBA32;
        tex.m_MipCount = 1;
        tex.m_ImageCount = 1;
        tex.m_TextureDimension = 2;

        var data = new byte[width * height * 4];
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                var (r, g, b, a) = pixelGenerator(x, y);
                int idx = (y * width + x) * 4;
                data[idx + 0] = r;
                data[idx + 1] = g;
                data[idx + 2] = b;
                data[idx + 3] = a;
            }
        }
        tex.image_data = new ResourceReader(data);
        return tex;
    }

    private static Material CreateSyntheticMaterial(
        SerializedFile sf,
        long pathId,
        string name,
        (string slot, long texPathId)[]? texEnvs = null)
    {
        var mat = CreateSyntheticObj<Material>(sf, pathId, ClassIDType.Material);
        mat.m_Name = name;
        var props = new UnityPropertySheet
        {
            m_TexEnvs = texEnvs != null
                ? texEnvs.Select(t =>
                {
                    var env = (UnityTexEnv)RuntimeHelpers.GetUninitializedObject(typeof(UnityTexEnv));
                    env.m_Texture = new PPtr<Texture>(0, t.texPathId, sf);
                    env.m_Scale = new Vector2(1f, 1f);
                    env.m_Offset = Vector2.Zero;
                    return new KeyValuePair<string, UnityTexEnv>(t.slot, env);
                }).ToArray()
                : Array.Empty<KeyValuePair<string, UnityTexEnv>>(),
            m_Floats = Array.Empty<KeyValuePair<string, float>>(),
            m_Colors = Array.Empty<KeyValuePair<string, Color>>()
        };
        mat.m_SavedProperties = props;
        return mat;
    }

    private static ParticleEffectDocument BuildSingleEmitterWithRenderer(
        SerializedFile sf,
        long baseId,
        long primaryMatPathId,
        long trailMatPathId,
        ParticleRenderMode renderMode,
        bool enableTrails = false)
    {
        var go = CreateSyntheticObj<GameObject>(sf, baseId, ClassIDType.GameObject);
        go.m_Name = $"Emitter_{baseId}";
        go.m_IsActive = true;
        var tr = CreateSyntheticObj<Transform>(sf, baseId + 1, ClassIDType.Transform);
        tr.m_GameObject = new PPtr<GameObject>(0, go.m_PathID, sf);
        tr.m_LocalScale = Vector3.One;
        tr.m_LocalRotation = new Quaternion(0f, 0f, 0f, 1f);
        go.m_Transform = tr;
        var ps = CreateSyntheticObj<AssetStudio.Object>(sf, baseId + 2, ClassIDType.ParticleSystem);
        var psr = CreateSyntheticObj<AssetStudio.Object>(sf, baseId + 3, ClassIDType.ParticleSystemRenderer);
        go.m_Components = new[]
        {
            new PPtr<Component>(0, tr.m_PathID, sf),
            new PPtr<Component>(0, ps.m_PathID, sf),
            new PPtr<Component>(0, psr.m_PathID, sf)
        };

        var psDict = MakeBasicPsDict(go.m_PathID, rateOverTime: 10f, burstCount: 2f, enableTrails: enableTrails);
        var mats = new List<object> { new OrderedDictionary { ["m_FileID"] = 0, ["m_PathID"] = primaryMatPathId } };
        if (trailMatPathId != 0)
        {
            mats.Add(new OrderedDictionary { ["m_FileID"] = 0, ["m_PathID"] = trailMatPathId });
        }
        var psrDict = new OrderedDictionary
        {
            ["m_Enabled"] = true,
            ["m_RenderMode"] = (int)renderMode,
            ["m_Materials"] = mats,
            ["m_Mesh"] = new OrderedDictionary { ["m_FileID"] = 0, ["m_PathID"] = 0L }
        };

        var resolver = new ParticleAssetResolver
        {
            ResolvePPtrObject = (f, _, pid) => f.TryGetObject(pid, out var o) ? o : null,
            ReadObjectFields = o => ReferenceEquals(o, ps) ? psDict : (ReferenceEquals(o, psr) ? psrDict : null)
        };
        return ParticleSystemPreviewBuilder.BuildFromObject(go, resolver)!;
    }

    private static OrderedDictionary MakeConstantCurve(float v) => new()
    {
        ["minMaxState"] = 0,
        ["scalar"] = v,
        ["minScalar"] = v
    };

    private static OrderedDictionary MakeBasicPsDict(
        long goPathId,
        float rateOverTime,
        float burstCount,
        float startDelay = 0f,
        float startSize = 0.5f,
        float startSpeed = 2f,
        bool enableTrails = false,
        List<object>? subEmitters = null)
    {
        var dict = new OrderedDictionary
        {
            ["m_GameObject"] = new OrderedDictionary { ["m_FileID"] = 0, ["m_PathID"] = goPathId },
            ["lengthInSec"] = 2.0f,
            ["looping"] = true,
            ["startDelay"] = MakeConstantCurve(startDelay),
            ["InitialModule"] = new OrderedDictionary
            {
                ["enabled"] = true,
                ["startLifetime"] = MakeConstantCurve(1.0f),
                ["startSpeed"] = MakeConstantCurve(startSpeed),
                ["startSize"] = MakeConstantCurve(startSize),
                ["maxNumParticles"] = 100
            },
            ["EmissionModule"] = new OrderedDictionary
            {
                ["enabled"] = true,
                ["rateOverTime"] = MakeConstantCurve(rateOverTime),
                ["m_Bursts"] = burstCount > 0f
                    ? new List<object>
                    {
                        new OrderedDictionary
                        {
                            ["time"] = 0f,
                            ["countCurve"] = MakeConstantCurve(burstCount),
                            ["cycleCount"] = 1,
                            ["repeatInterval"] = 0.1f,
                            ["probability"] = 1f
                        }
                    }
                    : new List<object>()
            },
            ["ShapeModule"] = new OrderedDictionary
            {
                ["enabled"] = true,
                ["type"] = (int)ParticleShapeType.Sphere,
                ["radius"] = new OrderedDictionary { ["value"] = 0.25f }
            }
        };

        if (enableTrails)
        {
            dict["TrailModule"] = new OrderedDictionary
            {
                ["enabled"] = true,
                ["ratio"] = 1f,
                ["lifetime"] = MakeConstantCurve(0.5f),
                ["minVertexDistance"] = 0.1f,
                ["widthOverTrail"] = MakeConstantCurve(1f)
            };
        }

        if (subEmitters != null)
        {
            dict["SubModule"] = new OrderedDictionary
            {
                ["enabled"] = true,
                ["subEmitters"] = subEmitters
            };
        }

        return dict;
    }

    private static int CountDiffPixels(SKBitmap bmp, byte[] bg)
    {
        var sp = bmp.GetPixelSpan();
        int len = Math.Min(sp.Length, bg.Length);
        int count = 0;
        for (int i = 0; i + 3 < len; i += 4)
        {
            int d = Math.Abs(sp[i] - bg[i]) + Math.Abs(sp[i + 1] - bg[i + 1]) + Math.Abs(sp[i + 2] - bg[i + 2]);
            if (d >= 12) count++;
        }
        return count;
    }

    private static ObjectReader CreateObjectReader(int[] version, byte[] payload)
    {
        var sf = (SerializedFile)RuntimeHelpers.GetUninitializedObject(typeof(SerializedFile));
        sf.version = version;
        sf.unityVersion = $"{version[0]}.{version[1]}.{version[2]}f1";
        sf.m_TargetPlatform = BuildTarget.StandaloneWindows64;
        sf.header = new SerializedFileHeader { m_Version = SerializedFileFormatVersion.LargeFilesSupport };
        var fr = new FileReader("synthetic_mb.assets", new MemoryStream(payload, writable: false)) { Endian = EndianType.LittleEndian };
        var oi = new ObjectInfo { m_PathID = 1, byteStart = 0, byteSize = (uint)payload.Length, classID = (int)ClassIDType.MonoBehaviour };
        return new ObjectReader(fr, sf, oi);
    }

    private static void WriteAlignedString(BinaryWriter bw, string s)
    {
        var bytes = Encoding.UTF8.GetBytes(s);
        bw.Write(bytes.Length);
        bw.Write(bytes);
        int rem = bytes.Length & 3;
        if (rem != 0) bw.Write(new byte[4 - rem]);
    }

    private static void WriteAlignedBool(BinaryWriter bw, bool v)
    {
        bw.Write((byte)(v ? 1 : 0));
        bw.Write((byte)0);
        bw.Write((byte)0);
        bw.Write((byte)0);
    }

    private static void WritePPtr(BinaryWriter bw, int fid, long pid)
    {
        bw.Write(fid);
        bw.Write(pid);
    }

    private static void WriteMonoHeader(BinaryWriter bw, string name = "")
    {
        WritePPtr(bw, 0, 100); // m_GameObject
        WriteAlignedBool(bw, true); // m_Enabled
        WritePPtr(bw, 0, 200); // m_Script
        WriteAlignedString(bw, name);
    }

    private static void WriteGraphicBase(BinaryWriter bw, int[] ver, float r = 1f, float g = 1f, float b = 1f, float a = 1f)
    {
        WriteMonoHeader(bw);
        WritePPtr(bw, 0, 0); // m_Material
        bw.Write(r); bw.Write(g); bw.Write(b); bw.Write(a);
        WriteAlignedBool(bw, true); // m_RaycastTarget
        if (ver[0] >= 2020)
        {
            bw.Write(0f); bw.Write(0f); bw.Write(0f); bw.Write(0f); // m_RaycastPadding
            WriteAlignedBool(bw, true); // m_Maskable
        }
        bw.Write(0); // m_OnCullStateChanged.m_PersistentCalls.m_Calls (count=0)
        if (ver[0] < 2019)
        {
            WriteAlignedString(bw, "UnityEngine.UI.MaskableGraphic+CullStateChangedEvent");
        }
    }

    private static byte[] BuildStrippedImageBytes(int[] ver, int spriteFileId, long spritePathId, int imageType, float fillAmount, float r, float g, float b, float a)
    {
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms);
        WriteGraphicBase(bw, ver, r, g, b, a);
        WritePPtr(bw, spriteFileId, spritePathId);
        bw.Write(imageType);
        WriteAlignedBool(bw, false); // m_PreserveAspect
        WriteAlignedBool(bw, true);  // m_FillCenter
        bw.Write(4);                 // m_FillMethod
        bw.Write(fillAmount);
        WriteAlignedBool(bw, true);  // m_FillClockwise
        bw.Write(0);                 // m_FillOrigin
        if (ver[0] > 2019 || (ver[0] == 2019 && ver[1] >= 2))
        {
            WriteAlignedBool(bw, false); // m_UseSpriteMesh
            bw.Write(1f);                // m_PixelsPerUnitMultiplier
        }
        return ms.ToArray();
    }

    private static byte[] BuildStrippedRawImageBytes(int[] ver, int texFileId, long texPathId, float u, float v, float w, float h)
    {
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms);
        WriteGraphicBase(bw, ver);
        WritePPtr(bw, texFileId, texPathId);
        bw.Write(u); bw.Write(v); bw.Write(w); bw.Write(h);
        return ms.ToArray();
    }

    private static byte[] BuildStrippedLegacyTextBytes(int[] ver, long fontPathId, int fontSize, string text)
    {
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms);
        WriteGraphicBase(bw, ver);
        WritePPtr(bw, 0, fontPathId);
        bw.Write(fontSize);
        bw.Write(0); // m_FontStyle
        WriteAlignedBool(bw, false); // m_BestFit
        bw.Write(10); // m_MinSize
        bw.Write(40); // m_MaxSize
        bw.Write(4);  // m_Alignment
        WriteAlignedBool(bw, false); // m_AlignByGeometry
        WriteAlignedBool(bw, true);  // m_RichText
        bw.Write(0); // m_HorizontalOverflow
        bw.Write(0); // m_VerticalOverflow
        bw.Write(1f); // m_LineSpacing
        WriteAlignedString(bw, text);
        return ms.ToArray();
    }

    private static byte[] BuildStrippedCanvasScalerBytes(int[] ver, int scaleMode, float refW, float refH, float match)
    {
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms);
        WriteMonoHeader(bw);
        bw.Write(scaleMode);
        bw.Write(100f); // m_ReferencePixelsPerUnit
        bw.Write(1f);   // m_ScaleFactor
        bw.Write(refW); bw.Write(refH);
        bw.Write(0);    // m_ScreenMatchMode
        bw.Write(match);
        bw.Write(3);    // m_PhysicalUnit
        bw.Write(96f);  // m_FallbackScreenDPI
        bw.Write(96f);  // m_DefaultSpriteDPI
        bw.Write(1f);   // m_DynamicPixelsPerUnit
        if (ver[0] >= 2020) WriteAlignedBool(bw, false);
        return ms.ToArray();
    }

    private static byte[] BuildStrippedMaskBytes(bool showMaskGraphic)
    {
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms);
        WriteMonoHeader(bw);
        WriteAlignedBool(bw, showMaskGraphic);
        return ms.ToArray();
    }

    private static byte[] BuildStrippedRectMask2DBytes(bool includePadding, float padL, float padB, float padR, float padT)
    {
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms);
        WriteMonoHeader(bw);
        if (includePadding)
        {
            bw.Write(padL); bw.Write(padB); bw.Write(padR); bw.Write(padT);
            bw.Write(2); bw.Write(2); // m_Softness
        }
        return ms.ToArray();
    }

    private static byte[] BuildStrippedLayoutElementBytes(bool ignoreLayout, float prefW, float prefH)
    {
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms);
        WriteMonoHeader(bw);
        WriteAlignedBool(bw, ignoreLayout);
        bw.Write(-1f); bw.Write(-1f);
        bw.Write(prefW); bw.Write(prefH);
        bw.Write(-1f); bw.Write(-1f);
        bw.Write(1);
        return ms.ToArray();
    }

    private static byte[] BuildStrippedBoxLayoutGroupBytes(float spacing, bool reverse)
    {
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms);
        WriteMonoHeader(bw);
        bw.Write(4); bw.Write(4); bw.Write(4); bw.Write(4); // m_Padding
        bw.Write(0); // m_ChildAlignment
        bw.Write(spacing);
        WriteAlignedBool(bw, true);
        WriteAlignedBool(bw, true);
        WriteAlignedBool(bw, false);
        WriteAlignedBool(bw, false);
        WriteAlignedBool(bw, false);
        WriteAlignedBool(bw, false);
        WriteAlignedBool(bw, reverse);
        return ms.ToArray();
    }

    private static byte[] BuildStrippedGridLayoutGroupBytes(float cellW, float cellH, int constraintCount)
    {
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms);
        WriteMonoHeader(bw);
        bw.Write(0); bw.Write(0); bw.Write(0); bw.Write(0);
        bw.Write(0); // m_ChildAlignment
        bw.Write(0); // m_StartCorner
        bw.Write(0); // m_StartAxis
        bw.Write(cellW); bw.Write(cellH);
        bw.Write(4f); bw.Write(4f);
        bw.Write(1); // m_Constraint
        bw.Write(constraintCount);
        return ms.ToArray();
    }

    private static byte[] BuildStrippedShadowBytes(float distX, float distY)
    {
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms);
        WriteMonoHeader(bw);
        bw.Write(0f); bw.Write(0f); bw.Write(0f); bw.Write(0.5f);
        bw.Write(distX); bw.Write(distY);
        WriteAlignedBool(bw, true);
        return ms.ToArray();
    }

    private static byte[] BuildStrippedTmpTextBytes(int[] ver, string text, int fontAssetFileId, long fontAssetPathId, float fontSize, int horizAlign, int vertAlign)
    {
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms);
        WriteGraphicBase(bw, ver);
        WriteAlignedString(bw, text);
        WriteAlignedBool(bw, false); // m_isRightToLeft
        WritePPtr(bw, fontAssetFileId, fontAssetPathId);
        WritePPtr(bw, 0, 0); // m_sharedMaterial
        bw.Write(0); // m_fontSharedMaterials
        WritePPtr(bw, 0, 0); // m_fontMaterial
        bw.Write(0); // m_fontMaterials
        bw.Write(0xFFFFFFFFu); // m_fontColor32
        bw.Write(1f); bw.Write(1f); bw.Write(1f); bw.Write(1f); // m_fontColor
        WriteAlignedBool(bw, false); // m_enableVertexGradient
        bw.Write(3); // m_colorMode
        for (int i = 0; i < 16; i++) bw.Write(1f); // m_fontColorGradient (4 Colors)
        WritePPtr(bw, 0, 0); // m_fontColorGradientPreset
        WritePPtr(bw, 0, 0); // m_spriteAsset
        WriteAlignedBool(bw, false); // m_tintAllSprites

        bool modern = ver[0] >= 2020;
        if (modern)
        {
            WritePPtr(bw, 0, 0); // m_StyleSheet
            bw.Write(unchecked((int)0xB97550F3)); // m_TextStyleHashCode
            WriteAlignedBool(bw, false); // m_overrideHtmlColors
            bw.Write(0xFFFFFFFFu); // m_faceColor
        }
        else
        {
            WriteAlignedBool(bw, false); // m_overrideHtmlColors
            bw.Write(0xFFFFFFFFu); // m_faceColor
            bw.Write(0xFF000000u); // m_outlineColor
        }

        bw.Write(fontSize);
        bw.Write(fontSize); // m_fontSizeBase
        bw.Write(400);      // m_fontWeight
        WriteAlignedBool(bw, false); // m_enableAutoSizing
        bw.Write(18f);      // m_fontSizeMin
        bw.Write(72f);      // m_fontSizeMax
        bw.Write(0);        // m_fontStyle
        if (modern)
        {
            bw.Write(horizAlign);
            bw.Write(vertAlign);
            bw.Write(horizAlign | vertAlign);
            bw.Write(0f); bw.Write(1f); bw.Write(0f); bw.Write(0f); bw.Write(0f); bw.Write(0f); bw.Write(0f);
        }
        else
        {
            bw.Write(horizAlign | vertAlign);
            bw.Write(0f); bw.Write(0f); bw.Write(0f); bw.Write(0f); bw.Write(0f); bw.Write(0f);
        }
        bw.Write(1);  // m_enableWordWrapping / m_TextWrappingMode
        bw.Write(0.4f);
        bw.Write(0);  // m_overflowMode
        return ms.ToArray();
    }

    private static byte[] BuildStrippedTmpFontAssetBytes(int[] ver, bool eraB, int glyphStride, string familyName, long atlasPathId, uint glyphUnicode)
    {
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms);
        WriteMonoHeader(bw, familyName + " SDF");

        void WriteFaceInfo()
        {
            if (ver[0] >= 2020) bw.Write(0); // m_FaceIndex
            WriteAlignedString(bw, familyName);
            WriteAlignedString(bw, "Regular");
            if (ver[0] >= 6000) bw.Write(64f); else bw.Write(64); // m_PointSize
            bw.Write(1f); // m_Scale
            if (ver[0] >= 2021) bw.Write(2048); // m_UnitsPerEM
            bw.Write(72f);  // m_LineHeight
            bw.Write(56f);  // m_AscentLine
            bw.Write(44f);  // m_CapLine
            bw.Write(32f);  // m_MeanLine
            bw.Write(0f);   // m_Baseline
            bw.Write(-16f); // m_DescentLine
            for (int i = 0; i < 9; i++) bw.Write(0f);
        }

        void WriteGlyphsAndAtlas()
        {
            bw.Write(1); // m_GlyphTable count
            bw.Write(1u); // m_Index
            bw.Write(24f); bw.Write(24f); bw.Write(2f); bw.Write(22f); bw.Write(26f); // m_Metrics
            bw.Write(4); bw.Write(4); bw.Write(24); bw.Write(24); // m_GlyphRect
            bw.Write(1f); // m_Scale
            bw.Write(0);  // m_AtlasIndex
            if (glyphStride == 52) bw.Write(0); // m_ClassDefinitionType

            bw.Write(1); // m_CharacterTable count
            bw.Write(1); // m_ElementType
            bw.Write(glyphUnicode);
            bw.Write(1u);
            bw.Write(1f);

            bw.Write(1); // m_AtlasTextures count
            WritePPtr(bw, 0, atlasPathId);
        }

        if (eraB)
        {
            WriteAlignedString(bw, "1.1.0");
            WriteFaceInfo();
            WritePPtr(bw, 0, 5550); // m_Material
            WriteAlignedString(bw, "0123456789abcdef0123456789abcdef"); // m_SourceFontFileGUID
            // m_CreationSettings
            WriteAlignedString(bw, "");
            WriteAlignedString(bw, "0123456789abcdef0123456789abcdef");
            for (int i = 0; i < 9; i++) bw.Write(i == 6 || i == 7 ? 512 : 0);
            WriteAlignedString(bw, "32-126");
            WriteAlignedString(bw, "");
            WriteAlignedString(bw, "");
            bw.Write(0); bw.Write(0f); bw.Write(4169);
            WriteAlignedBool(bw, true);
            WritePPtr(bw, 0, 0); // m_SourceFontFile
            WriteAlignedString(bw, ""); // m_SourceFontFilePath
            bw.Write(0); // m_AtlasPopulationMode
            WriteAlignedBool(bw, false); // InternalDynamicOS
            WriteGlyphsAndAtlas();
            bw.Write(0); // m_AtlasTextureIndex
            WriteAlignedBool(bw, false);
            WriteAlignedBool(bw, true);
            WriteAlignedBool(bw, false);
            bw.Write(512); bw.Write(512); bw.Write(9); bw.Write(4169);
        }
        else
        {
            bw.Write(12345); // hashCode
            WritePPtr(bw, 0, 5550); // material
            bw.Write(67890); // materialHashCode
            WriteAlignedString(bw, "1.1.0");
            WriteAlignedString(bw, ""); // m_SourceFontFileGUID
            WritePPtr(bw, 0, 0); // m_SourceFontFile
            bw.Write(0); // m_AtlasPopulationMode
            WriteFaceInfo();
            WriteGlyphsAndAtlas();
        }

        return ms.ToArray();
    }

    private static byte[] BuildStrippedTmpSettingsBytes(bool eraB, int defaultFontFileId, long defaultFontPathId, long fallbackFontPathId)
    {
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms);
        WriteMonoHeader(bw, "TMP Settings");
        if (eraB)
        {
            WriteAlignedString(bw, "2");
            bw.Write(1); // m_TextWrappingMode
            WriteAlignedBool(bw, true);
            bw.Write(1); // m_ActiveFontFeatures count
            bw.Write(0x6B65726E); // "kern"
            for (int i = 0; i < 8; i++) bw.Write(0);
        }
        else
        {
            for (int i = 0; i < 9; i++) bw.Write(0);
        }

        WritePPtr(bw, defaultFontFileId, defaultFontPathId);
        WriteAlignedString(bw, "Fonts & Materials/");
        bw.Write(36f); bw.Write(0.5f); bw.Write(2f);
        bw.Write(20f); bw.Write(5f); bw.Write(200f); bw.Write(50f);
        bw.Write(0); bw.Write(0);
        bw.Write(1); // m_fallbackFontAssets count
        WritePPtr(bw, 0, fallbackFontPathId);
        return ms.ToArray();
    }
}

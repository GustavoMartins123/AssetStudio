#nullable enable
using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.IO;
using System.Runtime.CompilerServices;
using AssetStudio.Avalonia.Services;
using SkiaSharp;
using Xunit;
using NumMat4 = System.Numerics.Matrix4x4;
using NumVec2 = System.Numerics.Vector2;
using NumVec3 = System.Numerics.Vector3;
using NumVec4 = System.Numerics.Vector4;

namespace AssetStudio.Tests;

public sealed class ParticleShaderTrailsAndSubEmittersTests
{
    [Fact]
    public void FoamWaterDissolveAndShaderGraphSlots_BindNonStandardTexturesTintsAndSingleChannelRedMasks()
    {
        using var am = new AssetsManager { LazyLoading = true };
        var sf = CreateSyntheticSf(am, "CAB-custom-fx", "synthetic_custom_fx.assets");

        // 1. Foam/water shader with _FoamTex + _FoamColor (RGB-only A=0)
        var foamTex = CreateSyntheticRgbaTexture(sf, 1001, "T_FoamSprite", 32, 32, (x, y) =>
        {
            float dx = (x - 15.5f) / 11f;
            float dy = (y - 15.5f) / 11f;
            byte a = dx * dx + dy * dy <= 1f ? (byte)255 : (byte)0;
            return (255, 255, 255, a);
        });
        var foamMat = CreateSyntheticMaterial(sf, 1101, "M_CustomFoam",
            texEnvs: new[] { ("_FoamTex", foamTex.m_PathID) },
            colors: new[] { ("_FoamColor", new Color(0.70f, 0.90f, 1.00f, 0f)) });

        var foamDoc = BuildSingleEmitterDoc(sf, 1200, foamMat.m_PathID, "FoamEmitter");
        Assert.NotNull(foamDoc);
        using (foamDoc!)
        {
            var e = foamDoc.Emitters[0];
            Assert.NotNull(e.TextureKey);
            Assert.InRange(e.MaterialTint.X, 0.68f, 0.72f);
            Assert.InRange(e.MaterialTint.Y, 0.88f, 0.92f);
            Assert.InRange(e.MaterialTint.Z, 0.98f, 1.00f);
            Assert.True(e.MaterialTint.W >= 0.99f, $"Expected RGB-only _FoamColor alpha promoted to 1.0, got {e.MaterialTint.W}");
        }

        // 2. Shader Graph auto-generated Texture2D_* and Color_* slots (no standard _MainTex/_BaseColor)
        var sgTex = CreateSyntheticRgbaTexture(sf, 1002, "T_SgRipple", 32, 32, (x, y) =>
        {
            float d = MathF.Sqrt((x - 15.5f) * (x - 15.5f) + (y - 15.5f) * (y - 15.5f));
            byte v = d < 12f ? (byte)230 : (byte)0;
            return (v, v, v, 255);
        });
        var sgMat = CreateSyntheticMaterial(sf, 1102, "M_ShaderGraphRipple",
            texEnvs: new[] { ("Texture2D_9A1B2C3D", sgTex.m_PathID) },
            colors: new[] { ("Color_4E5F6A7B", new Color(0.25f, 0.75f, 0.95f, 0.85f)) });

        var sgDoc = BuildSingleEmitterDoc(sf, 1300, sgMat.m_PathID, "ShaderGraphEmitter");
        Assert.NotNull(sgDoc);
        using (sgDoc!)
        {
            var e = sgDoc.Emitters[0];
            Assert.NotNull(e.TextureKey);
            Assert.InRange(e.MaterialTint.X, 0.23f, 0.27f);
            Assert.InRange(e.MaterialTint.Y, 0.73f, 0.77f);
            Assert.InRange(e.MaterialTint.Z, 0.93f, 0.97f);
            Assert.InRange(e.MaterialTint.W, 0.83f, 0.87f);
        }

        // 3. 1D gradient ramp (256x1) in _GradientTexture must be skipped in favor of 2D _NoiseTex
        var ramp1D = CreateSyntheticRgbaTexture(sf, 1003, "T_Ramp1D", 64, 1, (x, _) => (255, 255, 255, 255));
        var noise2D = CreateSyntheticRgbaTexture(sf, 1004, "T_Noise2D", 32, 32, (x, y) => (180, 180, 180, 255));
        var rampMat = CreateSyntheticMaterial(sf, 1103, "M_WaterGradientNoise",
            texEnvs: new[]
            {
                ("_GradientTexture", ramp1D.m_PathID),
                ("_NoiseTex", noise2D.m_PathID)
            },
            colors: new[] { ("_WaterColor", new Color(0.15f, 0.65f, 0.85f, 1f)) });

        var rampDoc = BuildSingleEmitterDoc(sf, 1400, rampMat.m_PathID, "WaterNoiseEmitter");
        Assert.NotNull(rampDoc);
        using (rampDoc!)
        {
            var e = rampDoc.Emitters[0];
            Assert.NotNull(e.TextureKey);
            Assert.Contains($":{noise2D.m_PathID}:", e.TextureKey);
            Assert.InRange(e.MaterialTint.Z, 0.83f, 0.87f);
        }

        // 4. Dissolve material: opaque seamless _Main + silhouette _DissolveTex composes transparent edges
        var mainSeamless = CreateSyntheticRgbaTexture(sf, 1005, "T_SeamlessNoise", 32, 32, (x, y) =>
        {
            byte v = (byte)(160 + ((x * 5 + y * 9) % 90));
            return (v, v, v, 255);
        });
        var dissolveMask = CreateSyntheticRgbaTexture(sf, 1006, "T_DissolveMask", 32, 32, (x, y) =>
        {
            float dx = (x - 15.5f) / 10f;
            float dy = (y - 15.5f) / 10f;
            float d = MathF.Sqrt(dx * dx + dy * dy);
            byte v = d >= 1f ? (byte)0 : (byte)Math.Clamp((int)((1f - d) * 255f), 0, 255);
            return (v, v, v, 255);
        });
        var dissolveMat = CreateSyntheticMaterial(sf, 1104, "M_DissolveCloud",
            texEnvs: new[]
            {
                ("_Main", mainSeamless.m_PathID),
                ("_DissolveTex", dissolveMask.m_PathID)
            });

        var dissolveDoc = BuildSingleEmitterDoc(sf, 1500, dissolveMat.m_PathID, "DissolveEmitter");
        Assert.NotNull(dissolveDoc);
        using (dissolveDoc!)
        {
            var e = dissolveDoc.Emitters[0];
            Assert.NotNull(e.TextureKey);
            Assert.True(dissolveDoc.Textures.TryGetValue(e.TextureKey!, out var bmp));
            Assert.Equal((byte)0, bmp!.GetPixel(0, 0).Alpha);
            Assert.True(bmp.GetPixel(16, 16).Alpha >= 180, $"Expected composed dissolve center alpha >= 180, got {bmp.GetPixel(16, 16).Alpha}");
        }

        // 5. Single-channel R-only mask (R8 / RHalf / BC4 decoded as R=mask, G=0, B=0, A=255)
        // Must normalize to grayscale WHITE mask (R == G == B), NEVER solid red!
        using var redOnlyMask = new SKBitmap(new SKImageInfo(64, 64, SKColorType.Bgra8888, SKAlphaType.Unpremul));
        for (int y = 0; y < 64; y++)
        {
            for (int x = 0; x < 64; x++)
            {
                float dx = (x - 31.5f) / 20f;
                float dy = (y - 31.5f) / 20f;
                float d = MathF.Sqrt(dx * dx + dy * dy);
                byte r = d >= 1f ? (byte)0 : (byte)Math.Clamp((int)MathF.Round((1f - d) * 255f), 0, 255);
                redOnlyMask.SetPixel(x, y, new SKColor(r, 0, 0, 255));
            }
        }

        using var normRedMask = ParticleSystemPreviewBuilder.NormalizeParticleTexture(redOnlyMask);
        Assert.Equal((byte)0, normRedMask.GetPixel(0, 0).Alpha);
        var centerPx = normRedMask.GetPixel(32, 32);
        Assert.True(centerPx.Alpha >= 220, $"Expected center alpha >= 220, got {centerPx.Alpha}");
        Assert.Equal(centerPx.Red, centerPx.Green);
        Assert.Equal(centerPx.Red, centerPx.Blue);
        Assert.True(centerPx.Green >= 220, $"Single-channel R-only mask must be white grayscale, not red (got {centerPx})");

        // Seamless bright R-only noise (bright at edges too) must radial-feather as grayscale white, not red
        using var redOnlySeamless = new SKBitmap(new SKImageInfo(64, 64, SKColorType.Bgra8888, SKAlphaType.Unpremul));
        for (int y = 0; y < 64; y++)
        {
            for (int x = 0; x < 64; x++)
            {
                byte r = (byte)(150 + ((x * 3 + y * 5) % 100));
                redOnlySeamless.SetPixel(x, y, new SKColor(r, 0, 0, 255));
            }
        }
        using var normRedSeamless = ParticleSystemPreviewBuilder.NormalizeParticleTexture(redOnlySeamless);
        Assert.Equal((byte)0, normRedSeamless.GetPixel(0, 0).Alpha);
        var midSeamless = normRedSeamless.GetPixel(32, 32);
        Assert.True(midSeamless.Alpha >= 140);
        Assert.Equal(midSeamless.Red, midSeamless.Green);
        Assert.Equal(midSeamless.Red, midSeamless.Blue);
    }

    [Fact]
    public void DistortionOnlyMaterialsAndBlendDetection_HandleRefractionPremultiplyAndExplicitShaders()
    {
        using var am = new AssetsManager { LazyLoading = true };
        var sf = CreateSyntheticSf(am, "CAB-distort-blend", "synthetic_distort.assets");

        // 1. Premultiply shader must detect PremultipliedAlpha, NOT Multiply
        var premulMat = CreateSyntheticMaterial(sf, 2001, "M_SmokePremul");
        Assert.Equal(
            ParticleBlendMode.PremultipliedAlpha,
            ParticleSystemPreviewBuilder.DetectBlendMode(premulMat, "Legacy Shaders/Particles/Alpha Blended Premultiply"));

        // 2. Explicit "Particle Add" shader must stay Additive even if material name contains "Smoke"
        var smokeAddMat = CreateSyntheticMaterial(sf, 2002, "Smoke03");
        Assert.Equal(
            ParticleBlendMode.Additive,
            ParticleSystemPreviewBuilder.DetectBlendMode(smokeAddMat, "Particle Add"));

        // 3. Explicit "Particle Alpha Blend" shader must stay AlphaBlend even if material name contains "Fire"
        var fireAlphaMat = CreateSyntheticMaterial(sf, 2003, "Fire_AlphaBlended");
        Assert.Equal(
            ParticleBlendMode.AlphaBlend,
            ParticleSystemPreviewBuilder.DetectBlendMode(fireAlphaMat, "Particle Alpha Blend"));

        // 4. URP distortion-only particle (_DistortionEnabled=1, _DistortionBlend=1, _BaseColor=black)
        // Must render as subtle translucent refraction wisp instead of invisible black
        var rippleTex = CreateSyntheticRgbaTexture(sf, 2010, "T_Ripple", 32, 32, (x, y) =>
        {
            float d = MathF.Abs(MathF.Sqrt((x - 15.5f) * (x - 15.5f) + (y - 15.5f) * (y - 15.5f)) - 10f);
            byte a = d < 3f ? (byte)220 : (byte)0;
            return (255, 255, 255, a);
        });
        var distortMat = CreateSyntheticMaterial(sf, 2004, "M_WaterRippleDistort",
            texEnvs: new[] { ("_BaseMap", rippleTex.m_PathID) },
            colors: new[] { ("_BaseColor", new Color(0f, 0f, 0f, 1f)) },
            floats: new[]
            {
                ("_DistortionEnabled", 1f),
                ("_DistortionBlend", 1f),
                ("_SrcBlend", 5f),
                ("_DstBlend", 10f)
            });

        var distortDoc = BuildSingleEmitterDoc(sf, 2100, distortMat.m_PathID, "DistortionRipple");
        Assert.NotNull(distortDoc);
        using (distortDoc!)
        {
            var e = distortDoc.Emitters[0];
            Assert.True(e.IsDistortionOnly);
            Assert.Equal(ParticleBlendMode.AlphaBlend, e.DetectedBlendMode);
            Assert.True(e.MaterialTint.Z >= 0.8f, $"Expected translucent cool refraction tint, got {e.MaterialTint}");
            Assert.InRange(e.MaterialTint.W, 0.24f, 0.45f);
        }

        // 5. Shader Graphs/RefractionShader with only _DistortTexture and _OpacityTexture
        var refractShader = CreateSyntheticObj<Shader>(sf, 2050, ClassIDType.Shader);
        refractShader.m_Name = "Shader Graphs/RefractionShader";
        var refractMat = CreateSyntheticMaterial(sf, 2005, "M_HeatWave",
            shaderPathId: refractShader.m_PathID,
            texEnvs: new[]
            {
                ("_DistortTexture", rippleTex.m_PathID),
                ("_OpacityTexture", rippleTex.m_PathID)
            });

        var refractDoc = BuildSingleEmitterDoc(sf, 2200, refractMat.m_PathID, "HeatWave");
        Assert.NotNull(refractDoc);
        using (refractDoc!)
        {
            var e = refractDoc.Emitters[0];
            Assert.True(e.IsDistortionOnly);
            Assert.NotNull(e.TextureKey);
            Assert.InRange(e.MaterialTint.W, 0.24f, 0.45f);
        }

        // 6. HDR emissive energy shader named "VFX/DistortionBeam" with _DistortionOnly=0 and HDR color must NOT become distortion-only
        var hdrShader = CreateSyntheticObj<Shader>(sf, 2051, ClassIDType.Shader);
        hdrShader.m_Name = "VFX/DistortionBeam";
        var hdrBeamMat = CreateSyntheticMaterial(sf, 2006, "M_EnergyBeam",
            shaderPathId: hdrShader.m_PathID,
            texEnvs: new[] { ("_MainTex", rippleTex.m_PathID) },
            colors: new[] { ("_Color", new Color(1024f, 512f, 128f, 1f)) },
            floats: new[]
            {
                ("_DistortionOnly", 0f),
                ("_Power_Luminance", 500f),
                ("_SrcBlend", 1f),
                ("_DstBlend", 10f)
            });

        var hdrDoc = BuildSingleEmitterDoc(sf, 2300, hdrBeamMat.m_PathID, "EnergyBeam");
        Assert.NotNull(hdrDoc);
        using (hdrDoc!)
        {
            var e = hdrDoc.Emitters[0];
            Assert.False(e.IsDistortionOnly);
            Assert.Equal(ParticleBlendMode.Additive, e.DetectedBlendMode);
            Assert.True(e.MaterialTint.X >= 1.0f);
        }
    }

    [Theory]
    [InlineData(5, 3, 1)]
    [InlineData(5, 5, 0)]
    [InlineData(2018, 4, 36)]
    [InlineData(2022, 3, 62)]
    [InlineData(6000, 0, 23)]
    public void BinaryParticleSystemParser_ParsesSubModuleAndTrailModuleAndTrailMaterial_AcrossUnityVersions(int major, int minor, int patch)
    {
        using var am = new AssetsManager { LazyLoading = true };
        var ver = new[] { major, minor, patch, 1 };
        var sf = CreateSyntheticSf(am, $"CAB-tail-{major}_{minor}", $"synthetic_tail_{major}_{minor}.assets");
        sf.version = ver;
        sf.unityVersion = $"{major}.{minor}.{patch}f1";
        sf.header = new SerializedFileHeader { m_Version = SerializedFileFormatVersion.LargeFilesSupport };

        byte[] psBytes = BuildFullParticleSystemBytesWithSubAndTrails(
            ver,
            birthSubPathId: 7001L,
            deathSubPathId: 7002L,
            trailRatio: 0.75f,
            trailLifetime: 0.6f,
            minVertexDist: 0.15f,
            dieWithParticles: false,
            widthOverTrail: 0.45f);

        // Build ParticleSystemRenderer with m_Materials[0] = primaryMat (8001) and m_Materials[1] = trailMat (8002)
        var trailTex = CreateSyntheticRgbaTexture(sf, 8010, "T_TrailStrip", 32, 32, (x, y) => (255, 255, 255, 255));
        var primaryMat = CreateSyntheticMaterial(sf, 8001, "M_ParticlePrimary");
        var trailShader = CreateSyntheticObj<Shader>(sf, 8020, ClassIDType.Shader);
        trailShader.m_Name = "Custom/Particles/AddTrail";
        var trailMat = CreateSyntheticMaterial(sf, 8002, "M_TrailRibbon",
            shaderPathId: trailShader.m_PathID,
            texEnvs: new[] { ("_Noise", trailTex.m_PathID) },
            colors: new[] { ("_StartColor", new Color(0.2f, 0.9f, 1.0f, 1.0f)) });

        byte[] psrBytes = BuildRendererBytesWithMaterials(ver, new[] { primaryMat.m_PathID, trailMat.m_PathID });

        var combined = new byte[psBytes.Length + psrBytes.Length];
        Buffer.BlockCopy(psBytes, 0, combined, 0, psBytes.Length);
        Buffer.BlockCopy(psrBytes, 0, combined, psBytes.Length, psrBytes.Length);

        sf.reader = new FileReader($"synthetic_tail_{major}_{minor}.assets", new MemoryStream(combined, writable: false));
        sf.reader.Endian = EndianType.LittleEndian;

        var psInfo = new ObjectInfo { m_PathID = 501, byteStart = 0, byteSize = (uint)psBytes.Length, classID = (int)ClassIDType.ParticleSystem };
        var psrInfo = new ObjectInfo { m_PathID = 502, byteStart = psBytes.Length, byteSize = (uint)psrBytes.Length, classID = (int)ClassIDType.ParticleSystemRenderer };
        sf.ObjectInfoDic[501] = psInfo;
        sf.ObjectInfoDic[502] = psrInfo;

        var psObj = CreateSyntheticObj<AssetStudio.Object>(sf, 501, ClassIDType.ParticleSystem);
        psObj.reader = new ObjectReader(sf.reader, sf, psInfo);
        var psrObj = CreateSyntheticObj<AssetStudio.Object>(sf, 502, ClassIDType.ParticleSystemRenderer);
        psrObj.reader = new ObjectReader(sf.reader, sf, psrInfo);

        Assert.True(BinaryParticleSystemParser.TryParseParticleSystem(psObj, out var parsedPs));
        Assert.NotNull(parsedPs);

        // SubModule assertions across all versions 5.3 - 6000.x
        Assert.True(parsedPs!.SubEmitters.Enabled);
        Assert.Equal(2, parsedPs.SubEmitters.SubEmitters.Count);
        Assert.Equal(7001L, parsedPs.SubEmitters.SubEmitters[0].TargetParticleSystemPathId);
        Assert.Equal(ParticleSubEmitterEventType.Birth, parsedPs.SubEmitters.SubEmitters[0].EventType);
        Assert.Equal(7002L, parsedPs.SubEmitters.SubEmitters[1].TargetParticleSystemPathId);
        Assert.Equal(ParticleSubEmitterEventType.Death, parsedPs.SubEmitters.SubEmitters[1].EventType);

        if (major > 5 || (major == 5 && minor >= 5))
        {
            Assert.True(parsedPs.SubEmitters.SubEmitters[0].InheritColor);
            Assert.True(parsedPs.SubEmitters.SubEmitters[0].InheritSize);
            if (major > 2018 || (major == 2018 && minor >= 3))
            {
                Assert.Equal(0.8f, parsedPs.SubEmitters.SubEmitters[0].EmitProbability, 2);
            }

            // TrailModule assertions (Unity 5.5+)
            Assert.True(parsedPs.Trails.Enabled);
            Assert.Equal(0.75f, parsedPs.Trails.Ratio, 2);
            Assert.Equal(0.6f, parsedPs.Trails.Lifetime.Evaluate(0f, 0.5f), 2);
            Assert.Equal(0.15f, parsedPs.Trails.MinVertexDistance, 2);
            Assert.False(parsedPs.Trails.DieWithParticles);
            Assert.True(parsedPs.Trails.WorldSpace);
            Assert.True(parsedPs.Trails.SizeAffectsWidth);
            Assert.True(parsedPs.Trails.InheritParticleColor);
            Assert.Equal(0.45f, parsedPs.Trails.WidthOverTrail.Evaluate(0.5f, 0.5f), 2);

            // End-to-end builder wiring: TrailModule + m_Materials[1] trail material
            using var doc = ParticleSystemPreviewBuilder.BuildFromParticleSystem(psObj, psrObj);
            Assert.Single(doc.Emitters);
            var spec = doc.Emitters[0];
            Assert.True(spec.Trails.Enabled);
            Assert.True(spec.Trails.HasTrailMaterial);
            Assert.Equal("M_TrailRibbon", spec.Trails.TrailMaterialName);
            Assert.Equal(ParticleBlendMode.Additive, spec.Trails.TrailBlendMode);
            Assert.NotNull(spec.Trails.TrailTextureKey);
            Assert.InRange(spec.Trails.TrailMaterialTint.Z, 0.98f, 1.0f);
            Assert.Contains("Trails", spec.ModuleSummary);
            Assert.Contains("Sub", spec.ModuleSummary);
        }
    }

    [Fact]
    public void TrailModule_TypeTreeParsing_SimulationRingBuffer_AndRibbonRendering_WorkInGpuAndCpuPaths()
    {
        var psFields = new OrderedDictionary
        {
            ["lengthInSec"] = 3.0f,
            ["looping"] = false,
            ["InitialModule"] = new OrderedDictionary
            {
                ["enabled"] = true,
                ["startLifetime"] = MakeConstantCurveDict(0.6f),
                ["startSpeed"] = MakeConstantCurveDict(6.0f),
                ["startSize"] = MakeConstantCurveDict(0.5f),
                ["startColor"] = MakeColorGradientDict(0.2f, 0.9f, 1.0f, 1.0f),
                ["maxNumParticles"] = 32
            },
            ["EmissionModule"] = new OrderedDictionary
            {
                ["enabled"] = true,
                ["rateOverTime"] = MakeConstantCurveDict(0f),
                ["m_Bursts"] = new List<object>
                {
                    new OrderedDictionary
                    {
                        ["time"] = 0f,
                        ["countCurve"] = MakeConstantCurveDict(1f),
                        ["cycleCount"] = 1,
                        ["repeatInterval"] = 0.1f,
                        ["probability"] = 1f
                    }
                }
            },
            ["ShapeModule"] = new OrderedDictionary
            {
                ["enabled"] = false
            },
            ["TrailModule"] = new OrderedDictionary
            {
                ["enabled"] = true,
                ["mode"] = 0,
                ["ratio"] = 1.0f,
                ["lifetime"] = MakeConstantCurveDict(0.8f), // trail vertex lifetime = 0.6 * 0.8 = 0.48s
                ["minVertexDistance"] = 0.1f,
                ["textureMode"] = 0,
                ["worldSpace"] = true,
                ["dieWithParticles"] = false,
                ["sizeAffectsWidth"] = true,
                ["sizeAffectsLifetime"] = false,
                ["inheritParticleColor"] = true,
                ["widthOverTrail"] = MakeConstantCurveDict(0.8f),
                ["colorOverLifetime"] = MakeColorGradientDict(1f, 1f, 1f, 1f),
                ["colorOverTrail"] = MakeTwoKeyGradientDict((1f, 1f, 1f, 1f), (0.1f, 0.4f, 1f, 0.2f))
            }
        };

        // RenderMode = None verifies that trail-only emitters STILL draw visible ribbons!
        var psrFields = new OrderedDictionary
        {
            ["m_Enabled"] = true,
            ["m_RenderMode"] = (ushort)ParticleRenderMode.None
        };

        var emitter = ParticleSystemPreviewBuilder.ParseEmitterFromDictionaries("TrailOnlyComet", psFields, psrFields);
        Assert.True(emitter.Trails.Enabled);
        Assert.False(emitter.Trails.DieWithParticles);
        Assert.Equal(ParticleRenderMode.None, emitter.RenderMode);

        using var doc = new ParticleEffectDocument
        {
            Title = "TrailComet",
            Emitters = new[] { emitter },
            SuggestedDuration = 2.0f,
            BoundsCenter = new NumVec3(0f, 0f, 1.5f),
            BoundsRadius = 2.5f
        };

        var sim = new ParticleSystemSimulator(doc) { IsLooping = false };
        sim.SeekTo(0.45f);
        Assert.Equal(1, sim.ActiveParticleCount);
        Assert.Equal(1, sim.GetActiveTrailCount(0));

        Span<SimulatedTrailVertex> verts = stackalloc SimulatedTrailVertex[64];
        int vertCount = sim.CopyTrailVertices(0, 0, verts, out var meta);
        Assert.True(vertCount >= 5, $"Expected ring-buffer to record >= 5 trail vertices along fast trajectory, got {vertCount}");
        Assert.True((verts[vertCount - 1].Position - verts[0].Position).Length() > 1.0f);

        // Render in both CPU and GPU-batched modes and verify bright cyan ribbon pixels appear in BOTH!
        using var renderer = new ParticleSystemPreviewRenderer();
        var cam = new ParticleCameraState { YawDeg = 70f, PitchDeg = 12f, Distance = 6f, Target = new NumVec3(0f, 0f, 1.4f) };
        var opts = new ParticleRenderOptions { ShowGrid = false, ShowEmitterShapes = false, Backdrop = ParticleBackdropMode.Midnight };

        var imgInfo = new SKImageInfo(256, 256, SKColorType.Bgra8888, SKAlphaType.Premul);
        using var bmpCpu = new SKBitmap(imgInfo);
        using var bmpGpu = new SKBitmap(imgInfo);
        using (var cCpu = new SKCanvas(bmpCpu))
        {
            renderer.RenderToCanvas(cCpu, sim, cam, opts, 256, 256, isGpuCanvas: false);
        }
        using (var cGpu = new SKCanvas(bmpGpu))
        {
            renderer.RenderToCanvas(cGpu, sim, cam, opts, 256, 256, isGpuCanvas: true);
        }

        int cyanCpu = 0, cyanGpu = 0;
        long totalDiff = 0;
        for (int y = 0; y < 256; y += 2)
        {
            for (int x = 0; x < 256; x += 2)
            {
                var a = bmpCpu.GetPixel(x, y);
                var b = bmpGpu.GetPixel(x, y);
                if (a.Blue > 90 && a.Green > 70) cyanCpu++;
                if (b.Blue > 90 && b.Green > 70) cyanGpu++;
                totalDiff += Math.Abs(a.Red - b.Red) + Math.Abs(a.Green - b.Green) + Math.Abs(a.Blue - b.Blue);
            }
        }

        Assert.True(cyanCpu > 20, $"Expected visible trail ribbon in CPU path, got {cyanCpu} cyan pixels");
        Assert.True(cyanGpu > 20, $"Expected visible trail ribbon in GPU-batched path, got {cyanGpu} cyan pixels");
        double meanDiff = totalDiff / (double)(128 * 128 * 3);
        Assert.True(meanDiff < 2.0, $"Expected GPU and CPU trail rendering parity, got mean diff {meanDiff:F2}");

        // Verify DieWithParticles = false: after particle dies at t=0.65s, orphaned trail stays active briefly, then expires by t=1.3s
        sim.SeekTo(0.72f);
        Assert.Equal(0, sim.ActiveParticleCount);
        Assert.Equal(1, sim.GetActiveTrailCount(0));

        sim.SeekTo(1.30f);
        Assert.Equal(0, sim.GetActiveTrailCount(0));
    }

    [Fact]
    public void TrailModule_RibbonMode_ConnectsParticlesIntoContinuousVisibleRibbon()
    {
        var emitter = new ParticleEmitterSpec
        {
            Name = "RibbonEmitter",
            Duration = 3.0f,
            Looping = true,
            StartLifetime = ParticleMinMaxCurve.FromConstant(1.2f),
            StartSpeed = ParticleMinMaxCurve.FromConstant(4.0f),
            StartSizeX = ParticleMinMaxCurve.FromConstant(0.45f),
            StartColor = ParticleMinMaxGradient.FromColor(new NumVec4(1f, 0.7f, 0.1f, 1f)),
            MaxParticles = 32,
            EmissionEnabled = true,
            RateOverTime = ParticleMinMaxCurve.FromConstant(16f),
            ShapeEnabled = false,
            RenderMode = ParticleRenderMode.None,
            Trails = new ParticleTrailModule
            {
                Enabled = true,
                Mode = 1, // Ribbon mode (connects active particles by age)
                RibbonCount = 1,
                Ratio = 1f,
                Lifetime = ParticleMinMaxCurve.FromConstant(1f),
                WidthOverTrail = ParticleMinMaxCurve.FromConstant(0.9f),
                SizeAffectsWidth = true,
                InheritParticleColor = true,
                HasTrailMaterial = true,
                TrailBlendMode = ParticleBlendMode.Additive,
                TrailMaterialTint = new NumVec4(1f, 0.8f, 0.2f, 1f)
            }
        };

        using var doc = new ParticleEffectDocument
        {
            Title = "RibbonTest",
            Emitters = new[] { emitter },
            SuggestedDuration = 3.0f,
            BoundsCenter = new NumVec3(0f, 0f, 1.5f),
            BoundsRadius = 2.5f
        };

        var sim = new ParticleSystemSimulator(doc) { IsLooping = true };
        sim.SeekTo(0.8f);
        Assert.True(sim.ActiveParticleCount >= 6, $"Expected >= 6 active particles for ribbon, got {sim.ActiveParticleCount}");
        Assert.Equal(1, sim.GetActiveTrailCount(0));

        Span<SimulatedTrailVertex> verts = stackalloc SimulatedTrailVertex[64];
        int vertCount = sim.CopyTrailVertices(0, 0, verts, out _);
        Assert.True(vertCount >= 6, $"Expected Ribbon mode to emit >= 6 vertices, got {vertCount}");

        using var renderer = new ParticleSystemPreviewRenderer();
        var cam = new ParticleCameraState { YawDeg = 75f, PitchDeg = 10f, Distance = 6f, Target = new NumVec3(0f, 0f, 1.5f) };
        var opts = new ParticleRenderOptions { ShowGrid = false, ShowEmitterShapes = false, Backdrop = ParticleBackdropMode.Midnight };
        var imgInfo = new SKImageInfo(256, 256, SKColorType.Bgra8888, SKAlphaType.Premul);
        using var bmpCpu = new SKBitmap(imgInfo);
        using var bmpGpu = new SKBitmap(imgInfo);
        using (var cCpu = new SKCanvas(bmpCpu))
        {
            renderer.RenderToCanvas(cCpu, sim, cam, opts, 256, 256, isGpuCanvas: false);
        }
        using (var cGpu = new SKCanvas(bmpGpu))
        {
            renderer.RenderToCanvas(cGpu, sim, cam, opts, 256, 256, isGpuCanvas: true);
        }

        int warmCpu = 0, warmGpu = 0;
        for (int y = 0; y < 256; y += 2)
        {
            for (int x = 0; x < 256; x += 2)
            {
                var a = bmpCpu.GetPixel(x, y);
                var b = bmpGpu.GetPixel(x, y);
                if (a.Red > 100 && a.Green > 60) warmCpu++;
                if (b.Red > 100 && b.Green > 60) warmGpu++;
            }
        }

        Assert.True(warmCpu > 20, $"Expected visible Ribbon mode strip in CPU path, got {warmCpu} warm pixels");
        Assert.True(warmGpu > 20, $"Expected visible Ribbon mode strip in GPU-batched path, got {warmGpu} warm pixels");
    }

    [Fact]
    public void SubModule_BirthAndDeathSpawningAtParentPosition_AndCycleRecursionGuard()
    {
        // Parent moves along +Z at 5 units/s and lives 0.5s (dies around Z = 2.5)
        var parentDict = new OrderedDictionary
        {
            ["lengthInSec"] = 2.0f,
            ["looping"] = false,
            ["InitialModule"] = new OrderedDictionary
            {
                ["enabled"] = true,
                ["startLifetime"] = MakeConstantCurveDict(0.5f),
                ["startSpeed"] = MakeConstantCurveDict(5.0f),
                ["startSize"] = MakeConstantCurveDict(2.0f),
                ["startColor"] = MakeColorGradientDict(1.0f, 0.2f, 0.1f, 1.0f),
                ["maxNumParticles"] = 16
            },
            ["EmissionModule"] = new OrderedDictionary
            {
                ["enabled"] = true,
                ["rateOverTime"] = MakeConstantCurveDict(0f),
                ["m_Bursts"] = new List<object>
                {
                    new OrderedDictionary
                    {
                        ["time"] = 0f,
                        ["countCurve"] = MakeConstantCurveDict(1f),
                        ["cycleCount"] = 1,
                        ["repeatInterval"] = 0.1f,
                        ["probability"] = 1f
                    }
                }
            },
            ["ShapeModule"] = new OrderedDictionary { ["enabled"] = false },
            ["SubModule"] = new OrderedDictionary
            {
                ["enabled"] = true,
                ["subEmitters"] = new List<object>
                {
                    new OrderedDictionary
                    {
                        ["emitter"] = new OrderedDictionary { ["m_FileID"] = 0, ["m_PathID"] = 9002L },
                        ["type"] = (int)ParticleSubEmitterEventType.Birth,
                        ["properties"] = 1 | 2, // InheritColor | InheritSize
                        ["emitProbability"] = 1.0f
                    },
                    new OrderedDictionary
                    {
                        ["emitter"] = new OrderedDictionary { ["m_FileID"] = 0, ["m_PathID"] = 9003L },
                        ["type"] = (int)ParticleSubEmitterEventType.Death,
                        ["properties"] = 1, // InheritColor
                        ["emitProbability"] = 1.0f
                    }
                }
            }
        };

        var birthChildDict = new OrderedDictionary
        {
            ["lengthInSec"] = 2.0f,
            ["looping"] = false,
            ["InitialModule"] = new OrderedDictionary
            {
                ["enabled"] = true,
                ["startLifetime"] = MakeConstantCurveDict(2.0f),
                ["startSpeed"] = MakeConstantCurveDict(0f),
                ["startSize"] = MakeConstantCurveDict(0.5f),
                ["startColor"] = MakeColorGradientDict(1f, 1f, 1f, 1f),
                ["maxNumParticles"] = 32
            },
            ["EmissionModule"] = new OrderedDictionary
            {
                ["enabled"] = true,
                ["rateOverTime"] = MakeConstantCurveDict(50f) // Must be suppressed autonomously because it's a Birth sub-emitter target!
            },
            ["ShapeModule"] = new OrderedDictionary { ["enabled"] = false }
        };

        var deathChildDict = new OrderedDictionary
        {
            ["lengthInSec"] = 2.0f,
            ["looping"] = false,
            ["InitialModule"] = new OrderedDictionary
            {
                ["enabled"] = true,
                ["startLifetime"] = MakeConstantCurveDict(2.0f),
                ["startSpeed"] = MakeConstantCurveDict(0f),
                ["startSize"] = MakeConstantCurveDict(0.3f),
                ["startColor"] = MakeColorGradientDict(1f, 1f, 1f, 1f),
                ["maxNumParticles"] = 32
            },
            ["EmissionModule"] = new OrderedDictionary
            {
                ["enabled"] = true,
                ["rateOverTime"] = MakeConstantCurveDict(0f),
                ["m_Bursts"] = new List<object>
                {
                    new OrderedDictionary
                    {
                        ["time"] = 0f,
                        ["countCurve"] = MakeConstantCurveDict(4f),
                        ["cycleCount"] = 1,
                        ["repeatInterval"] = 0.1f,
                        ["probability"] = 1f
                    }
                }
            },
            ["ShapeModule"] = new OrderedDictionary { ["enabled"] = false }
        };

        var rawEmitters = new[]
        {
            ParticleSystemPreviewBuilder.ParseEmitterFromDictionaries("Parent", parentDict, particleSystemPathId: 9001L),
            ParticleSystemPreviewBuilder.ParseEmitterFromDictionaries("BirthChild", birthChildDict, particleSystemPathId: 9002L),
            ParticleSystemPreviewBuilder.ParseEmitterFromDictionaries("DeathChild", deathChildDict, particleSystemPathId: 9003L)
        };
        var linked = ParticleSystemPreviewBuilder.LinkSubEmitters(rawEmitters);

        Assert.Equal(1, linked[0].SubEmitters.SubEmitters[0].TargetEmitterIndex);
        Assert.Equal(2, linked[0].SubEmitters.SubEmitters[1].TargetEmitterIndex);
        Assert.False(linked[0].IsSubEmitterTarget);
        Assert.True(linked[1].IsSubEmitterTarget);
        Assert.True(linked[2].IsSubEmitterTarget);

        using var doc = new ParticleEffectDocument { Title = "SubEmitterTest", Emitters = linked, SuggestedDuration = 2f };
        var sim = new ParticleSystemSimulator(doc) { IsLooping = false };

        // At t=0.1s: Parent spawned 1 particle, BirthChild spawned 1 particle at origin with inherited color & size (0.5 * 2.0 = 1.0),
        // and DeathChild has NOT fired yet.
        sim.SeekTo(0.1f);
        Assert.Equal(1, sim.GetActiveParticleCount(0));
        Assert.Equal(1, sim.GetActiveParticleCount(1));
        Assert.Equal(0, sim.GetActiveParticleCount(2));

        var birthPart = sim.GetEmitterParticles(1)[0];
        Assert.True(birthPart.Alive);
        Assert.InRange(birthPart.Size.X, 0.95f, 1.05f);
        Assert.InRange(birthPart.CurrentColor.X, 0.95f, 1.0f);
        Assert.InRange(birthPart.CurrentColor.Y, 0.15f, 0.25f);

        // At t=0.6s: Parent particle died around Z ~ 2.5 -> DeathChild must have spawned 4 particles at Parent's death position!
        sim.SeekTo(0.6f);
        Assert.Equal(0, sim.GetActiveParticleCount(0));
        Assert.Equal(4, sim.GetActiveParticleCount(2));

        var deathParts = sim.GetEmitterParticles(2);
        int verifiedDeathPos = 0;
        for (int i = 0; i < deathParts.Length; i++)
        {
            if (deathParts[i].Alive)
            {
                Assert.True(deathParts[i].Position.Z > 2.0f, $"Expected Death sub-emitter particle spawned near parent death Z~2.5, got {deathParts[i].Position}");
                verifiedDeathPos++;
            }
        }
        Assert.Equal(4, verifiedDeathPos);

        // Cycle & self-loop guard: A -> B -> A and A -> A must never stack-overflow or exceed capacity
        var cycleA = new ParticleEmitterSpec
        {
            Name = "CycleA",
            ParticleSystemPathId = 1,
            Duration = 1f,
            Looping = true,
            StartLifetime = ParticleMinMaxCurve.FromConstant(0.2f),
            StartSpeed = ParticleMinMaxCurve.FromConstant(1f),
            RateOverTime = ParticleMinMaxCurve.FromConstant(10f),
            MaxParticles = 64,
            SubEmitters = new ParticleSubModule
            {
                Enabled = true,
                SubEmitters = new[]
                {
                    new ParticleSubEmitterSpec { TargetEmitterIndex = 0, EventType = ParticleSubEmitterEventType.Birth, EmitProbability = 1f },
                    new ParticleSubEmitterSpec { TargetEmitterIndex = 1, EventType = ParticleSubEmitterEventType.Birth, EmitProbability = 1f }
                }
            }
        };
        var cycleB = new ParticleEmitterSpec
        {
            Name = "CycleB",
            ParticleSystemPathId = 2,
            Duration = 1f,
            Looping = true,
            StartLifetime = ParticleMinMaxCurve.FromConstant(0.2f),
            StartSpeed = ParticleMinMaxCurve.FromConstant(1f),
            RateOverTime = ParticleMinMaxCurve.FromConstant(0f),
            MaxParticles = 64,
            SubEmitters = new ParticleSubModule
            {
                Enabled = true,
                SubEmitters = new[]
                {
                    new ParticleSubEmitterSpec { TargetEmitterIndex = 0, EventType = ParticleSubEmitterEventType.Birth, EmitProbability = 1f }
                }
            }
        };

        using var cycleDoc = new ParticleEffectDocument { Title = "CycleGuard", Emitters = new[] { cycleA, cycleB } };
        var cycleSim = new ParticleSystemSimulator(cycleDoc);
        cycleSim.Step(0.5f);
        Assert.True(cycleSim.ActiveParticleCount > 0 && cycleSim.ActiveParticleCount <= 128);
    }

    // ---------- Synthetic Fixture Helpers ----------

    private static ParticleEffectDocument? BuildSingleEmitterDoc(SerializedFile sf, long basePathId, long matPathId, string name)
    {
        var psFields = new OrderedDictionary
        {
            ["lengthInSec"] = 2f,
            ["looping"] = true,
            ["InitialModule"] = new OrderedDictionary
            {
                ["enabled"] = true,
                ["startLifetime"] = MakeConstantCurveDict(1f),
                ["startSpeed"] = MakeConstantCurveDict(1f),
                ["startSize"] = MakeConstantCurveDict(1f),
                ["maxNumParticles"] = 32
            },
            ["EmissionModule"] = new OrderedDictionary
            {
                ["enabled"] = true,
                ["rateOverTime"] = MakeConstantCurveDict(10f)
            }
        };
        var psrFields = new OrderedDictionary
        {
            ["m_Enabled"] = true,
            ["m_Materials"] = new object[]
            {
                new OrderedDictionary { ["m_FileID"] = 0, ["m_PathID"] = matPathId }
            }
        };

        var go = CreateSyntheticObj<GameObject>(sf, basePathId, ClassIDType.GameObject);
        go.m_Name = name;
        go.m_IsActive = true;
        var psObj = CreateSyntheticObj<AssetStudio.Object>(sf, basePathId + 1, ClassIDType.ParticleSystem);
        var psrObj = CreateSyntheticObj<AssetStudio.Object>(sf, basePathId + 2, ClassIDType.ParticleSystemRenderer);
        go.m_Components = new[]
        {
            new PPtr<Component>(0, psObj.m_PathID, sf),
            new PPtr<Component>(0, psrObj.m_PathID, sf)
        };

        var resolver = new ParticleAssetResolver
        {
            ResolvePPtrObject = (src, _, pid) => src.ObjectsDic.TryGetValue(pid, out var o) ? o : null,
            ReadObjectFields = obj => obj.m_PathID == psObj.m_PathID ? psFields : obj.m_PathID == psrObj.m_PathID ? psrFields : null
        };

        return ParticleSystemPreviewBuilder.BuildFromObject(go, resolver);
    }

    private static Material CreateSyntheticMaterial(
        SerializedFile sf,
        long pathId,
        string name,
        long shaderPathId = 0,
        (string Key, long TexPathId)[]? texEnvs = null,
        (string Key, Color Val)[]? colors = null,
        (string Key, float Val)[]? floats = null)
    {
        var mat = CreateSyntheticObj<Material>(sf, pathId, ClassIDType.Material);
        mat.m_Name = name;
        mat.m_Shader = new PPtr<Shader>(0, shaderPathId, sf);
        mat.m_Parent = new PPtr<Material>(0, 0, sf);
        mat.m_ValidKeywords = Array.Empty<string>();
        mat.m_InvalidKeywords = Array.Empty<string>();
        mat.disabledShaderPasses = Array.Empty<string>();
        mat.stringTagMap = Array.Empty<KeyValuePair<string, string>>();

        var texList = new List<KeyValuePair<string, UnityTexEnv>>();
        if (texEnvs != null)
        {
            foreach (var (k, pid) in texEnvs)
            {
                texList.Add(new KeyValuePair<string, UnityTexEnv>(k, new UnityTexEnv(new PPtr<Texture>(0, pid, sf), new Vector2(1f, 1f), new Vector2(0f, 0f))));
            }
        }
        var colList = new List<KeyValuePair<string, Color>>();
        if (colors != null)
        {
            foreach (var (k, v) in colors) colList.Add(new KeyValuePair<string, Color>(k, v));
        }
        var fltList = new List<KeyValuePair<string, float>>();
        if (floats != null)
        {
            foreach (var (k, v) in floats) fltList.Add(new KeyValuePair<string, float>(k, v));
        }

        mat.m_SavedProperties = new UnityPropertySheet
        {
            m_TexEnvs = texList.ToArray(),
            m_Colors = colList.ToArray(),
            m_Floats = fltList.ToArray(),
            m_Ints = Array.Empty<KeyValuePair<string, int>>()
        };
        return mat;
    }

    private static byte[] BuildFullParticleSystemBytesWithSubAndTrails(
        int[] ver,
        long birthSubPathId,
        long deathSubPathId,
        float trailRatio,
        float trailLifetime,
        float minVertexDist,
        bool dieWithParticles,
        float widthOverTrail)
    {
        bool AtLeast(int maj, int min = 0) => ver[0] != maj ? ver[0] > maj : ver[1] >= min;
        void Align(BinaryWriter w)
        {
            long rem = w.BaseStream.Position % 4;
            if (rem != 0) w.Write(new byte[4 - rem]);
        }
        void WritePPtr(BinaryWriter w, int fid = 0, long pid = 0)
        {
            w.Write(fid);
            w.Write(pid);
        }
        void WriteAnimCurve(BinaryWriter w)
        {
            w.Write(0);
            if (AtLeast(2017, 1)) Align(w);
            w.Write(2);
            w.Write(2);
            if (AtLeast(5, 3)) w.Write(4);
        }
        void WriteMinMaxCurve(BinaryWriter w, float scalar)
        {
            if (!AtLeast(5, 6))
            {
                w.Write(scalar);
                WriteAnimCurve(w);
                WriteAnimCurve(w);
                w.Write((short)0);
                Align(w);
            }
            else if (!AtLeast(2017, 1))
            {
                w.Write((short)0);
                Align(w);
                w.Write(scalar);
                WriteAnimCurve(w);
                WriteAnimCurve(w);
            }
            else
            {
                w.Write((ushort)0);
                Align(w);
                w.Write(scalar);
                w.Write(scalar);
                WriteAnimCurve(w);
                WriteAnimCurve(w);
            }
        }
        void WriteGradient(BinaryWriter w)
        {
            bool floatKeys = AtLeast(5, 6);
            for (int i = 0; i < 8; i++)
            {
                if (floatKeys) { w.Write(1f); w.Write(1f); w.Write(1f); w.Write(1f); }
                else { w.Write(0xFFFFFFFFu); }
            }
            for (int i = 0; i < 8; i++) w.Write((ushort)0);
            for (int i = 0; i < 8; i++) w.Write((ushort)0);
            if (AtLeast(2022, 2)) { w.Write((byte)0); w.Write((sbyte)0); }
            else if (AtLeast(5, 5)) { w.Write(0); }
            w.Write((byte)2);
            w.Write((byte)2);
            Align(w);
        }
        void WriteMinMaxGradient(BinaryWriter w)
        {
            if (!AtLeast(5, 6))
            {
                WriteGradient(w);
                WriteGradient(w);
                if (AtLeast(5, 4)) { for (int i = 0; i < 8; i++) w.Write(1f); }
                else { w.Write(0xFFFFFFFFu); w.Write(0xFFFFFFFFu); }
                w.Write((short)0);
                Align(w);
            }
            else if (!AtLeast(2017, 1))
            {
                w.Write((short)0);
                Align(w);
                WriteGradient(w);
                WriteGradient(w);
                for (int i = 0; i < 8; i++) w.Write(1f);
            }
            else
            {
                w.Write((ushort)0);
                Align(w);
                for (int i = 0; i < 8; i++) w.Write(1f);
                WriteGradient(w);
                WriteGradient(w);
            }
        }
        void WriteMultiMode(BinaryWriter w, bool hasValue, float val)
        {
            if (hasValue) w.Write(val);
            w.Write(0);
            w.Write(0f);
            WriteMinMaxCurve(w, 1f);
        }

        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms);

        // Header
        WritePPtr(bw, 0, 500L);
        bw.Write(3.0f);
        if (!AtLeast(5, 5))
        {
            WriteMinMaxCurve(bw, 0f);
            bw.Write(1f);
            bw.Write(1234u);
            bw.Write(true); bw.Write(false); bw.Write(true); bw.Write(true);
            bw.Write(1);
        }
        else
        {
            bw.Write(1f);
            if (AtLeast(2017, 2)) bw.Write(0);
            if (AtLeast(2018, 3)) { bw.Write(0); bw.Write(0); bw.Write(0f); bw.Write(1f); }
            if (AtLeast(2021, 1)) bw.Write(0);
            bw.Write(true); bw.Write(false); bw.Write(true);
            if (AtLeast(2017, 1)) bw.Write(false);
            bw.Write(true);
            if (AtLeast(2017, 1) && !AtLeast(2021, 1)) bw.Write(false);
            Align(bw);
            WriteMinMaxCurve(bw, 0f); Align(bw);
            bw.Write(1); Align(bw);
            WritePPtr(bw);
            bw.Write(1);
            bw.Write(1234u);
        }

        // 1. InitialModule
        bw.Write(true); Align(bw);
        WriteMinMaxCurve(bw, 1.5f);
        WriteMinMaxCurve(bw, 3.0f);
        WriteMinMaxGradient(bw);
        WriteMinMaxCurve(bw, 1f);
        if (AtLeast(5, 4)) { WriteMinMaxCurve(bw, 1f); WriteMinMaxCurve(bw, 1f); }
        WriteMinMaxCurve(bw, 0f); WriteMinMaxCurve(bw, 0f); WriteMinMaxCurve(bw, 0f);
        bw.Write(0f);
        if (!AtLeast(5, 5)) bw.Write(0f);
        if (AtLeast(2022, 1)) bw.Write(0);
        bw.Write(100);
        if (AtLeast(2021, 1)) { bw.Write(0f); bw.Write(0f); bw.Write(0f); }
        if (AtLeast(5, 4)) bw.Write(false);
        bw.Write(false); Align(bw);
        if (AtLeast(5, 5)) WriteMinMaxCurve(bw, 0f);

        // 2. ShapeModule
        bw.Write(true); Align(bw);
        bw.Write((int)ParticleShapeType.Cone);
        if (!AtLeast(5, 6))
        {
            bw.Write(1f); bw.Write(25f); bw.Write(5f);
            bw.Write(1f); bw.Write(1f); bw.Write(1f);
            bw.Write(360f); bw.Write(0);
            WritePPtr(bw); WritePPtr(bw); WritePPtr(bw);
            bw.Write(0); bw.Write(0f);
            if (AtLeast(5, 5)) bw.Write(1f);
            bw.Write(false); bw.Write(false); bw.Write(false); Align(bw);
            if (AtLeast(5, 5)) { bw.Write(0f); bw.Write(0f); }
        }
        else if (!AtLeast(2017, 1))
        {
            bw.Write(25f); bw.Write(5f); bw.Write(1f); bw.Write(1f); bw.Write(1f);
            WriteMultiMode(bw, true, 1f); WriteMultiMode(bw, true, 360f);
            bw.Write(0); WritePPtr(bw); WritePPtr(bw); WritePPtr(bw);
            bw.Write(0); bw.Write(0f); bw.Write(1f);
            bw.Write(false); bw.Write(false); bw.Write(false); Align(bw);
            bw.Write(0f); bw.Write(0f);
        }
        else
        {
            bw.Write(25f); bw.Write(5f);
            bw.Write(0f); bw.Write(0f); bw.Write(0f);
            bw.Write(1f); bw.Write(0.2f);
            bw.Write(0f); bw.Write(0f); bw.Write(0f);
            bw.Write(0f); bw.Write(0f); bw.Write(0f);
            bw.Write(1f); bw.Write(1f); bw.Write(1f);
            bw.Write(0);
            if (AtLeast(2017, 3))
            {
                bw.Write(0); bw.Write(0f);
                if (AtLeast(2018, 3)) WriteMultiMode(bw, false, 0f);
                WritePPtr(bw); WritePPtr(bw); WritePPtr(bw);
                if (AtLeast(2018, 2)) { WritePPtr(bw); WritePPtr(bw); }
            }
            else
            {
                WritePPtr(bw); WritePPtr(bw); WritePPtr(bw);
                bw.Write(0); bw.Write(0f);
            }
            bw.Write(false); bw.Write(false); bw.Write(false); Align(bw);
            if (AtLeast(2018, 1))
            {
                WritePPtr(bw); bw.Write(0); bw.Write(0f); bw.Write(0);
                bw.Write(false); bw.Write(false); bw.Write(false); Align(bw);
            }
            bw.Write(0f); bw.Write(0f); bw.Write(0f);
            WriteMultiMode(bw, true, 1f); WriteMultiMode(bw, true, 360f);
        }

        // 3. EmissionModule
        bw.Write(true); Align(bw);
        if (!AtLeast(5, 5))
        {
            bw.Write(0); WriteMinMaxCurve(bw, 10f);
            if (!AtLeast(5, 4)) { for (int i = 0; i < 8; i++) bw.Write((ushort)0); }
            else { for (int i = 0; i < 8; i++) bw.Write(0); }
            for (int i = 0; i < 4; i++) bw.Write(0f);
            if (AtLeast(5, 4)) bw.Write(0); else bw.Write((byte)0);
            Align(bw);
        }
        else if (!AtLeast(5, 6))
        {
            WriteMinMaxCurve(bw, 10f); WriteMinMaxCurve(bw, 0f);
            for (int i = 0; i < 8; i++) bw.Write(0);
            for (int i = 0; i < 4; i++) bw.Write(0f);
            bw.Write(0); Align(bw);
        }
        else
        {
            WriteMinMaxCurve(bw, 10f); WriteMinMaxCurve(bw, 0f);
            bw.Write(0); Align(bw);
            bw.Write(0); Align(bw);
        }

        // 4. SizeModule
        bw.Write(false); Align(bw); WriteMinMaxCurve(bw, 1f);
        if (AtLeast(5, 4)) { WriteMinMaxCurve(bw, 1f); WriteMinMaxCurve(bw, 1f); bw.Write(false); Align(bw); }

        // 5. RotationModule
        bw.Write(false); Align(bw);
        WriteMinMaxCurve(bw, 0f); WriteMinMaxCurve(bw, 0f); WriteMinMaxCurve(bw, 0f);
        bw.Write(false); Align(bw);

        // 6. ColorModule
        bw.Write(false); Align(bw); WriteMinMaxGradient(bw);

        // 7. UVModule
        bw.Write(false); Align(bw);
        if (AtLeast(2017, 1)) bw.Write(0);
        if (AtLeast(2018, 3)) { bw.Write(0); bw.Write(30f); }
        WriteMinMaxCurve(bw, 0f);
        if (AtLeast(5, 4)) WriteMinMaxCurve(bw, 0f);
        if (AtLeast(2018, 3)) { bw.Write(0f); bw.Write(1f); }
        bw.Write(1); bw.Write(1); bw.Write(0); bw.Write(0); bw.Write(1f);
        if (AtLeast(5, 4)) bw.Write(-1);
        if (AtLeast(5, 5) && !AtLeast(2018, 3)) { bw.Write(0f); bw.Write(0f); }
        if (AtLeast(2019, 1)) bw.Write(0); else { bw.Write(false); Align(bw); }
        if (AtLeast(2017, 1)) { bw.Write(0); Align(bw); }
        if (AtLeast(2018, 3)) { bw.Write(0f); bw.Write(0f); }

        // 8. VelocityModule
        bw.Write(false); Align(bw);
        WriteMinMaxCurve(bw, 0f); WriteMinMaxCurve(bw, 0f); WriteMinMaxCurve(bw, 0f);
        if (AtLeast(2018, 1)) { for (int i = 0; i < 7; i++) WriteMinMaxCurve(bw, 0f); }
        if (AtLeast(2017, 3)) WriteMinMaxCurve(bw, 1f);
        bw.Write(false); Align(bw);

        // 9. InheritVelocityModule
        bw.Write(false); Align(bw); bw.Write(0); WriteMinMaxCurve(bw, 0f);

        // 10. LifetimeByEmitterSpeedModule (2020.1+)
        if (AtLeast(2020, 1)) { bw.Write(false); Align(bw); WriteMinMaxCurve(bw, 1f); bw.Write(0f); bw.Write(1f); }

        // 11. ForceModule
        bw.Write(false); Align(bw);
        WriteMinMaxCurve(bw, 0f); WriteMinMaxCurve(bw, 0f); WriteMinMaxCurve(bw, 0f);
        bw.Write(false); bw.Write(false); Align(bw);

        // 12. ExternalForcesModule
        bw.Write(false); Align(bw);
        if (AtLeast(2019, 1)) WriteMinMaxCurve(bw, 1f); else bw.Write(1f);
        if (AtLeast(2018, 3)) { bw.Write(0); bw.Write(0u); bw.Write(0); Align(bw); }

        // 13. ClampVelocityModule
        bw.Write(false); Align(bw);
        WriteMinMaxCurve(bw, 0f); WriteMinMaxCurve(bw, 0f); WriteMinMaxCurve(bw, 0f); WriteMinMaxCurve(bw, 1f);
        bw.Write(false); bw.Write(false);
        if (AtLeast(2017, 2)) { bw.Write(false); bw.Write(false); }
        Align(bw);
        bw.Write(0f);
        if (AtLeast(2017, 2)) WriteMinMaxCurve(bw, 0f);

        // 14. NoiseModule (5.5+) — complete including remap + 2017.1+ amount curves
        if (AtLeast(5, 5))
        {
            bw.Write(false); Align(bw);
            WriteMinMaxCurve(bw, 1f); WriteMinMaxCurve(bw, 1f); WriteMinMaxCurve(bw, 1f);
            bw.Write(false); Align(bw);
            bw.Write(0.5f);
            bw.Write(true); Align(bw);
            bw.Write(1); bw.Write(0.5f); bw.Write(2f); bw.Write(2);
            WriteMinMaxCurve(bw, 0f); // scrollSpeed
            WriteMinMaxCurve(bw, 1f); // remap
            WriteMinMaxCurve(bw, 1f); // remapY
            WriteMinMaxCurve(bw, 1f); // remapZ
            bw.Write(false); // remapEnabled (MetaFlag=0 in 5.5/5.6, MetaFlag=4000 in 2017.1+)
            if (AtLeast(2017, 1))
            {
                Align(bw);
                WriteMinMaxCurve(bw, 1f); // positionAmount
                WriteMinMaxCurve(bw, 0f); // rotationAmount
                WriteMinMaxCurve(bw, 0f); // sizeAmount
            }
        }

        // 15. SizeBySpeedModule
        bw.Write(false); Align(bw);
        WriteMinMaxCurve(bw, 1f);
        if (AtLeast(5, 4)) { WriteMinMaxCurve(bw, 1f); WriteMinMaxCurve(bw, 1f); }
        bw.Write(0f); bw.Write(1f);
        if (AtLeast(5, 4)) { bw.Write(false); Align(bw); }

        // 16. RotationBySpeedModule
        bw.Write(false); Align(bw);
        WriteMinMaxCurve(bw, 0f); WriteMinMaxCurve(bw, 0f); WriteMinMaxCurve(bw, 0f);
        bw.Write(false); Align(bw);
        bw.Write(0f); bw.Write(1f);

        // 17. ColorBySpeedModule
        bw.Write(false); Align(bw);
        WriteMinMaxGradient(bw);
        bw.Write(0f); bw.Write(1f);

        // 18. CollisionModule
        bw.Write(false); Align(bw);
        bw.Write(0); bw.Write(0);
        if (AtLeast(2017, 1))
        {
            bw.Write(0f);
            bw.Write(false); bw.Write(false); bw.Write(false); Align(bw);
        }
        if (AtLeast(2020, 2)) { bw.Write(0); Align(bw); }
        else { for (int i = 0; i < 6; i++) WritePPtr(bw); }
        WriteMinMaxCurve(bw, 0f); WriteMinMaxCurve(bw, 1f); WriteMinMaxCurve(bw, 0f);
        bw.Write(0f);
        if (AtLeast(5, 4)) bw.Write(10000f);
        bw.Write(1f); bw.Write(0xFFFFFFFFu); bw.Write(256); bw.Write(0); bw.Write(0.5f);
        bw.Write(false); bw.Write(true); bw.Write(false); Align(bw);

        // 19. TriggerModule (5.4+)
        if (AtLeast(5, 4))
        {
            bw.Write(false); Align(bw);
            if (AtLeast(2020, 2))
            {
                bw.Write(0); bw.Write(0); bw.Write(0); bw.Write(0); bw.Write(0); bw.Write(1f);
                bw.Write(0); Align(bw);
            }
            else
            {
                for (int i = 0; i < 6; i++) WritePPtr(bw);
                bw.Write(0); bw.Write(0); bw.Write(0); bw.Write(0); bw.Write(1f);
            }
        }

        // 20. SubModule
        bw.Write(true); Align(bw);
        if (!AtLeast(5, 5))
        {
            WritePPtr(bw, 0, birthSubPathId); // subEmitterBirth
            WritePPtr(bw); // subEmitterBirth1
            WritePPtr(bw); // subEmitterCollision
            WritePPtr(bw); // subEmitterCollision1
            WritePPtr(bw, 0, deathSubPathId); // subEmitterDeath
            WritePPtr(bw); // subEmitterDeath1
        }
        else
        {
            bw.Write(2); // 2 sub-emitters
            // Entry 0: Birth
            WritePPtr(bw, 0, birthSubPathId);
            bw.Write((int)ParticleSubEmitterEventType.Birth);
            bw.Write(1 | 2); // InheritColor | InheritSize
            if (AtLeast(2018, 3)) bw.Write(0.8f);
            // Entry 1: Death
            WritePPtr(bw, 0, deathSubPathId);
            bw.Write((int)ParticleSubEmitterEventType.Death);
            bw.Write(1); // InheritColor
            if (AtLeast(2018, 3)) bw.Write(1.0f);
            if (AtLeast(2017, 1)) Align(bw);
        }

        // 21. LightsModule (5.5+)
        if (AtLeast(5, 5))
        {
            bw.Write(false); Align(bw);
            bw.Write(0f); WritePPtr(bw);
            bw.Write(true); bw.Write(true); bw.Write(true); bw.Write(true);
            WriteMinMaxCurve(bw, 1f); WriteMinMaxCurve(bw, 1f);
            bw.Write(20);
        }

        // 22. TrailModule (5.5+)
        if (AtLeast(5, 5))
        {
            bw.Write(true); Align(bw); // enabled
            if (AtLeast(2017, 3)) bw.Write(0); // mode = PerParticle
            bw.Write(trailRatio);
            WriteMinMaxCurve(bw, trailLifetime);
            bw.Write(minVertexDist);
            bw.Write(0); // textureMode = Stretch
            if (AtLeast(2022, 1)) { bw.Write(1f); bw.Write(1f); } // textureScale
            if (AtLeast(2017, 3)) bw.Write(1); // ribbonCount
            if (AtLeast(2018, 3)) bw.Write(0f); // shadowBias
            bw.Write(true); // worldSpace
            bw.Write(dieWithParticles);
            bw.Write(true); // sizeAffectsWidth
            bw.Write(false); // sizeAffectsLifetime
            bw.Write(true); // inheritParticleColor
            if (AtLeast(2017, 1)) bw.Write(false); // generateLightingData
            if (AtLeast(2017, 3)) bw.Write(false); // splitSubEmitterRibbons
            if (AtLeast(2018, 3)) bw.Write(false); // attachRibbonsToTransform
            Align(bw);
            WriteMinMaxGradient(bw); // colorOverLifetime
            WriteMinMaxCurve(bw, widthOverTrail);
            WriteMinMaxGradient(bw); // colorOverTrail
        }

        return ms.ToArray();
    }

    private static byte[] BuildRendererBytesWithMaterials(int[] ver, long[] materialPathIds)
    {
        bool AtLeast(int maj, int min = 0) => ver[0] != maj ? ver[0] > maj : ver[1] >= min;
        void Align(BinaryWriter w)
        {
            long rem = w.BaseStream.Position % 4;
            if (rem != 0) w.Write(new byte[4 - rem]);
        }
        void WritePPtr(BinaryWriter w, int fid = 0, long pid = 0)
        {
            w.Write(fid);
            w.Write(pid);
        }

        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms);

        WritePPtr(bw, 0, 500L);
        if (AtLeast(5, 4))
        {
            bw.Write(true);
            bw.Write((byte)0); bw.Write((byte)0);
            if (AtLeast(2017, 2)) bw.Write((byte)0);
            if (AtLeast(2021, 1)) bw.Write((byte)0);
            bw.Write((byte)0); bw.Write((byte)0); bw.Write((byte)0);
            if (AtLeast(2019, 3)) bw.Write((byte)0);
            if (AtLeast(2020, 1)) bw.Write((byte)0);
            if (AtLeast(2023, 2)) { bw.Write((byte)0); bw.Write((byte)0); }
            if (AtLeast(6000, 0)) bw.Write((byte)0);
            Align(bw);
        }
        else
        {
            bw.Write(true); Align(bw);
            bw.Write((byte)0); bw.Write(false); Align(bw);
        }
        if (AtLeast(2018, 1)) bw.Write(1u);
        if (AtLeast(2018, 3)) bw.Write(0);
        bw.Write((ushort)0xFFFF); bw.Write((ushort)0xFFFF);
        bw.Write(1f); bw.Write(1f); bw.Write(0f); bw.Write(0f);
        bw.Write(1f); bw.Write(1f); bw.Write(0f); bw.Write(0f);
        bw.Write(materialPathIds.Length);
        foreach (long mpid in materialPathIds) WritePPtr(bw, 0, mpid);
        if (!AtLeast(5, 5)) bw.Write(0); else { bw.Write((ushort)0); bw.Write((ushort)0); }
        WritePPtr(bw);
        if (AtLeast(5, 4)) { WritePPtr(bw); WritePPtr(bw); }
        else { bw.Write(false); Align(bw); bw.Write(0); WritePPtr(bw); }
        bw.Write(0u);
        if (AtLeast(5, 6)) bw.Write((short)0);
        bw.Write((short)0); Align(bw);

        // ParticleSystemRenderer tail
        bw.Write((ushort)ParticleRenderMode.Billboard);
        if (AtLeast(2021, 2)) { bw.Write((byte)0); bw.Write((byte)0); } else { bw.Write((ushort)0); }
        bw.Write(0f); bw.Write(0.5f); bw.Write(0f); bw.Write(0f); bw.Write(2f); bw.Write(0f); bw.Write(1f);
        if (AtLeast(2018, 3)) bw.Write(0f);
        if (AtLeast(5, 3)) bw.Write(0);
        if (AtLeast(5, 3)) { bw.Write(0f); bw.Write(0f); bw.Write(0f); }
        if (AtLeast(2018, 3)) { bw.Write(0f); bw.Write(0f); bw.Write(0f); }
        if (AtLeast(2022, 3))
        {
            bw.Write(false); bw.Write(true); bw.Write(true); bw.Write(false); bw.Write(false); Align(bw);
            bw.Write(false); Align(bw); bw.Write(0); Align(bw);
            bw.Write(false); Align(bw); bw.Write(0); Align(bw);
        }
        else if (AtLeast(5, 5))
        {
            bw.Write(false);
            if (AtLeast(2018, 1)) bw.Write(false);
            if (AtLeast(2018, 2)) bw.Write(true);
            if (AtLeast(2018, 3)) bw.Write(true);
            if (AtLeast(2020, 1)) { bw.Write(false); bw.Write(false); }
            Align(bw);
            if (AtLeast(5, 6)) { bw.Write(0); Align(bw); } else bw.Write(0);
        }
        WritePPtr(bw); WritePPtr(bw); WritePPtr(bw); WritePPtr(bw);
        if (AtLeast(2021, 2)) { bw.Write(1f); bw.Write(1f); bw.Write(1f); bw.Write(1f); }
        if (AtLeast(2017, 1)) bw.Write(0);
        return ms.ToArray();
    }

    private static OrderedDictionary MakeConstantCurveDict(float value) => new()
    {
        ["minMaxState"] = (ushort)0,
        ["scalar"] = value,
        ["minScalar"] = value
    };

    private static OrderedDictionary MakeColorGradientDict(float r, float g, float b, float a) => new()
    {
        ["minMaxState"] = (ushort)0,
        ["maxColor"] = new OrderedDictionary { ["r"] = r, ["g"] = g, ["b"] = b, ["a"] = a },
        ["minColor"] = new OrderedDictionary { ["r"] = r, ["g"] = g, ["b"] = b, ["a"] = a }
    };

    private static OrderedDictionary MakeTwoKeyGradientDict(
        (float r, float g, float b, float a) start,
        (float r, float g, float b, float a) end) => new()
    {
        ["minMaxState"] = (ushort)1,
        ["maxGradient"] = new OrderedDictionary
        {
            ["key0"] = new OrderedDictionary { ["r"] = start.r, ["g"] = start.g, ["b"] = start.b, ["a"] = start.a },
            ["key1"] = new OrderedDictionary { ["r"] = end.r, ["g"] = end.g, ["b"] = end.b, ["a"] = end.a },
            ["ctime0"] = (ushort)0,
            ["ctime1"] = (ushort)65535,
            ["atime0"] = (ushort)0,
            ["atime1"] = (ushort)65535,
            ["m_NumColorKeys"] = (byte)2,
            ["m_NumAlphaKeys"] = (byte)2,
            ["m_Mode"] = (byte)0
        }
    };

    private static SerializedFile CreateSyntheticSf(AssetsManager am, string fileName, string originalPath)
    {
        var sf = (SerializedFile)RuntimeHelpers.GetUninitializedObject(typeof(SerializedFile));
        var lockField = typeof(SerializedFile).GetField("objectCollectionLock", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
        lockField?.SetValue(sf, new object());
        sf.assetsManager = am;
        sf.fileName = fileName;
        sf.fullName = originalPath;
        sf.originalPath = originalPath;
        sf.unityVersion = "2022.3.62f3";
        sf.version = new[] { 2022, 3, 62, 3 };
        sf.Objects = new List<AssetStudio.Object>();
        sf.ObjectsDic = new Dictionary<long, AssetStudio.Object>();
        sf.ObjectInfoDic = new CompactObjectInfoDictionary();
        sf.m_Externals = new List<FileIdentifier>();
        sf.m_Types = new List<SerializedType>();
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
        sf.AddObject(obj);
        return obj;
    }

    private static Texture2D CreateSyntheticRgbaTexture(
        SerializedFile sf,
        long pathId,
        string name,
        int width,
        int height,
        Func<int, int, (byte r, byte g, byte b, byte a)> pixelGen)
    {
        var pixels = new byte[width * height * 4];
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                var (r, g, b, a) = pixelGen(x, y);
                int idx = (y * width + x) * 4;
                pixels[idx + 0] = r;
                pixels[idx + 1] = g;
                pixels[idx + 2] = b;
                pixels[idx + 3] = a;
            }
        }

        var tex = CreateSyntheticObj<Texture2D>(sf, pathId, ClassIDType.Texture2D);
        tex.m_Name = name;
        tex.m_Width = width;
        tex.m_Height = height;
        tex.m_TextureFormat = TextureFormat.RGBA32;
        tex.m_MipCount = 1;
        tex.m_ImageCount = 1;
        tex.m_TextureDimension = 2;
        tex.image_data = new ResourceReader(pixels);
        return tex;
    }
}

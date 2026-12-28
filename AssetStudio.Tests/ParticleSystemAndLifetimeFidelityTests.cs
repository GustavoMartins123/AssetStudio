#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using AssetStudio;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.Services.Pipelines;
using AssetStudio.Avalonia.Services.Scene3D;
using AssetStudio.Avalonia.Services.VisualComparison;
using SkiaSharp;
using Xunit;
using NumMat4 = System.Numerics.Matrix4x4;
using NumQuat = System.Numerics.Quaternion;
using NumVec2 = System.Numerics.Vector2;
using NumVec3 = System.Numerics.Vector3;
using NumVec4 = System.Numerics.Vector4;

namespace AssetStudio.Tests;

[Collection("ProjectCloseMemoryRelease")]
public sealed class ParticleSystemAndLifetimeFidelityTests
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
    public void ParticleLifetime_SeekToMatchesIncrementalStepBitForBit_IncludingPrewarmAndNonUnitSimulationSpeed()
    {
        foreach (float simSpeed in new[] { 1f, 2.5f, 0.4f })
        {
            bool prewarm = Math.Abs(simSpeed - 1f) > 0.01f;
            using var doc = BuildDeterministicSubEmitterDoc(simSpeed, prewarm);
            var seekSim = new ParticleSystemSimulator(doc);
            var incSim = new ParticleSystemSimulator(doc);

            float[] targets =
            [
                0.25f,
                1.5f,
                15.0f,
                35.0f,
                1000 * ParticleSystemSimulator.CanonicalFixedStep,
                1000.001f
            ];

            long appliedFullSteps = 0;
            double appliedRemainder = 0.0;
            foreach (float target in targets)
            {
                seekSim.SeekTo(target);

                const double stepDouble = 1.0 / 60.0;
                const double tol = 1e-7;
                double exactSteps = target / stepDouble;
                long fullSteps = (long)Math.Floor(exactSteps);
                double rem = target - fullSteps * stepDouble;
                long nearest = (long)Math.Round(exactSteps);
                if (Math.Abs(target - nearest * stepDouble) <= tol || target == (float)(nearest * ParticleSystemSimulator.CanonicalFixedStep))
                {
                    fullSteps = nearest;
                    rem = 0.0;
                }
                else if (rem >= stepDouble - tol)
                {
                    fullSteps++;
                    rem = 0.0;
                }

                if (appliedRemainder > 0.0 || fullSteps < appliedFullSteps)
                {
                    incSim.Reset();
                    appliedFullSteps = 0;
                    appliedRemainder = 0.0;
                }

                for (long s = appliedFullSteps; s < fullSteps; s++)
                {
                    incSim.Step(ParticleSystemSimulator.CanonicalFixedStep);
                }
                appliedFullSteps = fullSteps;
                if (rem > tol)
                {
                    incSim.Step((float)rem);
                    appliedRemainder = rem;
                }

                Assert.Equal(seekSim.ActiveParticleCount, incSim.ActiveParticleCount);
                Assert.Equal(seekSim.TotalSpawnedCount, incSim.TotalSpawnedCount);
                Assert.Equal(seekSim.EmitterCount, incSim.EmitterCount);
                for (int e = 0; e < seekSim.EmitterCount; e++)
                {
                    Assert.Equal(seekSim.GetActiveParticleCount(e), incSim.GetActiveParticleCount(e));
                    var aSpan = seekSim.GetEmitterParticles(e);
                    var bSpan = incSim.GetEmitterParticles(e);
                    Assert.Equal(aSpan.Length, bSpan.Length);
                    for (int p = 0; p < aSpan.Length; p++)
                    {
                        ref readonly var a = ref aSpan[p];
                        ref readonly var b = ref bSpan[p];
                        Assert.Equal(a.Alive, b.Alive);
                        if (!a.Alive)
                        {
                            continue;
                        }
                        Assert.Equal(BitConverter.SingleToInt32Bits(a.Position.X), BitConverter.SingleToInt32Bits(b.Position.X));
                        Assert.Equal(BitConverter.SingleToInt32Bits(a.Position.Y), BitConverter.SingleToInt32Bits(b.Position.Y));
                        Assert.Equal(BitConverter.SingleToInt32Bits(a.Position.Z), BitConverter.SingleToInt32Bits(b.Position.Z));
                        Assert.Equal(BitConverter.SingleToInt32Bits(a.Age), BitConverter.SingleToInt32Bits(b.Age));
                        Assert.Equal(BitConverter.SingleToInt32Bits(a.Lifetime - a.Age), BitConverter.SingleToInt32Bits(b.Lifetime - b.Age));
                        Assert.Equal(a.SpawnOrder, b.SpawnOrder);
                    }
                }
            }
        }
    }

    [Fact]
    public void ParticleSimulator_ZeroArbitraryLimits_LargeCountsRibbonsSubEmitterGraphAndLongDuration()
    {
        using var massDoc = new ParticleEffectDocument
        {
            Title = "MassParticles",
            Emitters =
            [
                new ParticleEmitterSpec
                {
                    Name = "Mass",
                    Duration = 900f,
                    Looping = false,
                    MaxParticles = 6000,
                    StartLifetime = ParticleMinMaxCurve.FromConstant(10f),
                    StartSpeed = ParticleMinMaxCurve.FromConstant(1f),
                    RateOverTime = ParticleMinMaxCurve.FromConstant(0f),
                    Bursts = [new ParticleBurst(0f, ParticleMinMaxCurve.FromConstant(5500f), 1, 0f, 1f)],
                    RandomSeed = 11u
                }
            ]
        };
        var massSim = new ParticleSystemSimulator(massDoc);
        massSim.SeekTo(0.1f);
        Assert.Equal(5500, massSim.ActiveParticleCount);

        using var ribbonDoc = new ParticleEffectDocument
        {
            Title = "ManyRibbons",
            Emitters =
            [
                new ParticleEmitterSpec
                {
                    Name = "Ribbons70",
                    Duration = 10f,
                    Looping = true,
                    MaxParticles = 500,
                    StartLifetime = ParticleMinMaxCurve.FromConstant(5f),
                    StartSpeed = ParticleMinMaxCurve.FromConstant(2f),
                    RateOverTime = ParticleMinMaxCurve.FromConstant(0f),
                    Bursts = [new ParticleBurst(0f, ParticleMinMaxCurve.FromConstant(280f), 1, 0f, 1f)],
                    Trails = new ParticleTrailModule { Enabled = true, Mode = 1, RibbonCount = 70 },
                    RandomSeed = 22u
                }
            ]
        };
        var ribbonSim = new ParticleSystemSimulator(ribbonDoc);
        ribbonSim.SeekTo(0.2f);
        Assert.Equal(70, ribbonSim.GetEmitterTrailCapacity(0));

        var emitters = new ParticleEmitterSpec[80];
        for (int i = 0; i < emitters.Length; i++)
        {
            ParticleSubModule sub = i switch
            {
                0 => new ParticleSubModule
                {
                    Enabled = true,
                    SubEmitters = [new ParticleSubEmitterSpec { TargetEmitterIndex = 70, EventType = ParticleSubEmitterEventType.Birth, EmitProbability = 1f }]
                },
                70 => new ParticleSubModule
                {
                    Enabled = true,
                    SubEmitters = [new ParticleSubEmitterSpec { TargetEmitterIndex = 75, EventType = ParticleSubEmitterEventType.Birth, EmitProbability = 1f }]
                },
                75 => new ParticleSubModule
                {
                    Enabled = true,
                    SubEmitters = [new ParticleSubEmitterSpec { TargetEmitterIndex = 0, EventType = ParticleSubEmitterEventType.Birth, EmitProbability = 1f }]
                },
                _ => new ParticleSubModule()
            };
            emitters[i] = new ParticleEmitterSpec
            {
                Name = $"E{i}",
                Duration = 900f,
                Looping = false,
                IsSubEmitterTarget = i is 70 or 75,
                MaxParticles = 200,
                StartLifetime = ParticleMinMaxCurve.FromConstant(5f),
                StartSpeed = ParticleMinMaxCurve.FromConstant(1f),
                RateOverTime = ParticleMinMaxCurve.FromConstant(0f),
                Bursts = i == 0 ? [new ParticleBurst(0f, ParticleMinMaxCurve.FromConstant(2f), 1, 0f, 1f)] : [],
                SubEmitters = sub,
                RandomSeed = (uint)(100 + i)
            };
        }
        using var graphDoc = new ParticleEffectDocument { Title = "CycleGraph80", Emitters = emitters };
        var graphSim = new ParticleSystemSimulator(graphDoc);
        graphSim.SeekTo(0.2f);
        Assert.True(graphSim.GetActiveParticleCount(0) > 0);
        Assert.True(graphSim.GetActiveParticleCount(70) > 0);
        Assert.True(graphSim.GetActiveParticleCount(75) > 0);

        using var longDoc = new ParticleEffectDocument
        {
            Title = "LongDuration",
            Emitters =
            [
                new ParticleEmitterSpec
                {
                    Name = "LateBurst",
                    Duration = 900f,
                    Looping = false,
                    MaxParticles = 64,
                    StartLifetime = ParticleMinMaxCurve.FromConstant(5f),
                    StartSpeed = ParticleMinMaxCurve.FromConstant(0f),
                    RateOverTime = ParticleMinMaxCurve.FromConstant(0f),
                    Bursts = [new ParticleBurst(700f, ParticleMinMaxCurve.FromConstant(12f), 1, 0f, 1f)],
                    RandomSeed = 33u
                }
            ]
        };
        var longSim = new ParticleSystemSimulator(longDoc);
        longSim.SeekTo(100f);
        Assert.Equal(0, longSim.ActiveParticleCount);
        longSim.SeekTo(700.5f);
        Assert.Equal(12, longSim.ActiveParticleCount);
    }

    [Fact]
    public void ParticleBatchBuilder_BillboardsStretchedAndMeshParticles_ComputeExactBasisNormalsAndOddFlip()
    {
        var builder = new Scene3DGpuParticleBatchBuilder();
        var batchSet = new Scene3DGpuParticleBatchSet();
        var camPos = new NumVec3(0f, 0f, 10f);
        var camRight = NumVec3.UnitX;
        var camUp = NumVec3.UnitY;
        var camFwd = -NumVec3.UnitZ;

        foreach (var align in new[]
        {
            ParticleRenderAlignment.View,
            ParticleRenderAlignment.World,
            ParticleRenderAlignment.Local,
            ParticleRenderAlignment.Facing,
            ParticleRenderAlignment.Velocity
        })
        {
            var localWorld = NumMat4.CreateRotationZ(MathF.PI * 0.5f);
            using var doc = new ParticleEffectDocument
            {
                Title = $"Align_{align}",
                Emitters =
                [
                    new ParticleEmitterSpec
                    {
                        Name = "A",
                        WorldMatrix = localWorld,
                        RenderMode = ParticleRenderMode.Billboard,
                        RenderAlignment = align,
                        AllowRoll = false,
                        StartLifetime = ParticleMinMaxCurve.FromConstant(5f),
                        StartSpeed = ParticleMinMaxCurve.FromConstant(4f),
                        StartSizeX = ParticleMinMaxCurve.FromConstant(2f),
                        StartSizeY = ParticleMinMaxCurve.FromConstant(2f),
                        RateOverTime = ParticleMinMaxCurve.FromConstant(0f),
                        Bursts = [new ParticleBurst(0f, ParticleMinMaxCurve.FromConstant(1f), 1, 0f, 1f)],
                        ShapeEnabled = true,
                        ShapeType = ParticleShapeType.Cone,
                        AngleDegrees = 0f,
                        Radius = 0f,
                        NormalDirection = 1f,
                        RandomSeed = 44u
                    }
                ]
            };
            var sim = new ParticleSystemSimulator(doc);
            sim.SeekTo(0.1f);
            builder.BuildBatches(sim, camPos, camRight, camUp, camFwd, batchSet);
            Assert.Equal(4, batchSet.Vertices.Count);
            Assert.Equal(6, batchSet.Indices.Count);
            var n0 = batchSet.Vertices[0].Normal;
            if (align == ParticleRenderAlignment.Local)
            {
                var p0 = batchSet.Vertices[0].Position;
                var p1 = batchSet.Vertices[1].Position;
                var right = NumVec3.Normalize(p1 - p0);
                Assert.True(MathF.Abs(right.Y - 1f) < 0.05f, $"Local alignment should rotate right axis by 90 deg, got {right}.");
            }
            else if (align == ParticleRenderAlignment.Velocity)
            {
                Assert.True(MathF.Abs(n0.Z) > 0.8f || MathF.Abs(n0.Y) > 0.8f);
            }
            else
            {
                Assert.True(n0.Z > 0.9f, $"{align} normal should face +Z, got {n0}.");
            }
        }

        using var stretchDoc = new ParticleEffectDocument
        {
            Title = "Stretch",
            Emitters =
            [
                new ParticleEmitterSpec
                {
                    Name = "S",
                    RenderMode = ParticleRenderMode.Stretch,
                    CameraVelocityScale = 2f,
                    FreeformStretching = true,
                    RotateWithStretchDirection = true,
                    LengthScale = 1f,
                    VelocityScale = 0.5f,
                    Flip = new NumVec3(1f, 0f, 0f),
                    StartLifetime = ParticleMinMaxCurve.FromConstant(5f),
                    StartSpeed = ParticleMinMaxCurve.FromConstant(0f),
                    StartSizeX = ParticleMinMaxCurve.FromConstant(1f),
                    StartSizeY = ParticleMinMaxCurve.FromConstant(1f),
                    RateOverTime = ParticleMinMaxCurve.FromConstant(0f),
                    Bursts = [new ParticleBurst(0f, ParticleMinMaxCurve.FromConstant(1f), 1, 0f, 1f)],
                    ShapeEnabled = false,
                    RandomSeed = 55u
                }
            ]
        };
        var stretchSim = new ParticleSystemSimulator(stretchDoc);
        stretchSim.SeekTo(0.1f);
        builder.BuildBatches(stretchSim, camPos, camRight, camUp, camFwd, batchSet, camVelocity: new NumVec3(4f, 0f, 0f));
        float spanNoRot = (batchSet.Vertices[1].Position - batchSet.Vertices[0].Position).Length()
            + (batchSet.Vertices[0].Position - batchSet.Vertices[3].Position).Length();
        Assert.True(spanNoRot > 4.5f, $"CameraVelocityScale must stretch particle length, got combined span {spanNoRot}.");
        Assert.True(batchSet.Vertices[0].Uv0.X > batchSet.Vertices[1].Uv0.X, "Flip.X must mirror quad U coordinates.");

        var mesh0 = new ParticleMeshWireframe
        {
            Vertices = [new(-0.5f, 0f, 0f), new(0.5f, 0f, 0f), new(0f, 1f, 0f)],
            Normals = [new(0f, 0f, 1f), new(0f, 0f, 1f), new(0f, 0f, 1f)],
            TriangleIndices = [0, 1, 2],
            UVs = [new(0f, 0f), new(1f, 0f), new(0.5f, 1f)]
        };
        var mesh1 = new ParticleMeshWireframe
        {
            Vertices = [new(-1f, 0f, 0f), new(1f, 0f, 0f), new(0f, 2f, 0f), new(0f, 0f, 1f)],
            TriangleIndices = [0, 1, 2, 0, 2, 3],
            UVs = [new(0f, 0f), new(1f, 0f), new(0.5f, 1f), new(0.5f, 0.5f)]
        };
        using var meshDoc = new ParticleEffectDocument
        {
            Title = "MeshFlip",
            Emitters =
            [
                new ParticleEmitterSpec
                {
                    Name = "M",
                    RenderMode = ParticleRenderMode.Mesh,
                    Meshes = [mesh0, mesh1],
                    Flip = new NumVec3(1f, 0f, 0f),
                    StartLifetime = ParticleMinMaxCurve.FromConstant(5f),
                    StartSpeed = ParticleMinMaxCurve.FromConstant(0f),
                    StartSizeX = ParticleMinMaxCurve.FromConstant(1f),
                    StartSizeY = ParticleMinMaxCurve.FromConstant(1f),
                    StartSizeZ = ParticleMinMaxCurve.FromConstant(1f),
                    RateOverTime = ParticleMinMaxCurve.FromConstant(0f),
                    Bursts = [new ParticleBurst(0f, ParticleMinMaxCurve.FromConstant(16f), 1, 0f, 1f)],
                    ShapeEnabled = false,
                    RandomSeed = 66u
                }
            ]
        };
        var meshSim = new ParticleSystemSimulator(meshDoc);
        meshSim.SeekTo(0.1f);
        var particles = meshSim.GetEmitterParticles(0);
        int seenMesh0 = 0;
        int seenMesh1 = 0;
        for (int i = 0; i < particles.Length; i++)
        {
            if (!particles[i].Alive) continue;
            if (particles[i].MeshIndex == 0) seenMesh0++;
            else if (particles[i].MeshIndex == 1) seenMesh1++;
        }
        Assert.True(seenMesh0 > 0 && seenMesh1 > 0, "Multi-mesh emitter must select across both meshes.");

        builder.BuildBatches(meshSim, camPos, camRight, camUp, camFwd, batchSet);
        Assert.True(batchSet.Indices.Count >= 48);
        Assert.True(batchSet.Vertices.All(static v => v.Normal.LengthSquared() > 0.9f));

        static ParticleEmitterSpec MakeSingleMeshSpec(string name, ParticleMeshWireframe mesh, NumVec3 flip) => new()
        {
            Name = name,
            RenderMode = ParticleRenderMode.Mesh,
            Meshes = [mesh],
            Flip = flip,
            StartLifetime = ParticleMinMaxCurve.FromConstant(5f),
            StartSpeed = ParticleMinMaxCurve.FromConstant(0f),
            StartSizeX = ParticleMinMaxCurve.FromConstant(1f),
            StartSizeY = ParticleMinMaxCurve.FromConstant(1f),
            StartSizeZ = ParticleMinMaxCurve.FromConstant(1f),
            RateOverTime = ParticleMinMaxCurve.FromConstant(0f),
            Bursts = [new ParticleBurst(0f, ParticleMinMaxCurve.FromConstant(1f), 1, 0f, 1f)],
            ShapeEnabled = false,
            RandomSeed = 66u
        };

        using var singleOddFlipDoc = new ParticleEffectDocument
        {
            Title = "OddFlip",
            Emitters = [MakeSingleMeshSpec("Odd", mesh0, new NumVec3(1f, 0f, 0f))]
        };
        var oddSim = new ParticleSystemSimulator(singleOddFlipDoc);
        oddSim.SeekTo(0.1f);
        builder.BuildBatches(oddSim, camPos, camRight, camUp, camFwd, batchSet);
        Assert.Equal(0, batchSet.Indices[0]);
        Assert.Equal(2, batchSet.Indices[1]);
        Assert.Equal(1, batchSet.Indices[2]);

        using var singleEvenFlipDoc = new ParticleEffectDocument
        {
            Title = "EvenFlip",
            Emitters = [MakeSingleMeshSpec("Even", mesh0, new NumVec3(1f, 1f, 0f))]
        };
        var evenSim = new ParticleSystemSimulator(singleEvenFlipDoc);
        evenSim.SeekTo(0.1f);
        builder.BuildBatches(evenSim, camPos, camRight, camUp, camFwd, batchSet);
        Assert.Equal(0, batchSet.Indices[0]);
        Assert.Equal(1, batchSet.Indices[1]);
        Assert.Equal(2, batchSet.Indices[2]);
    }

    [Fact]
    public void ParticleTrailsRibbonsAndLineExtractor_LocalTrailsMonotonicRibbonsAndUnityBinaryVersions()
    {
        using var trailDoc = new ParticleEffectDocument
        {
            Title = "LocalTrail",
            Emitters =
            [
                new ParticleEmitterSpec
                {
                    Name = "T",
                    WorldSimulationSpace = false,
                    StartLifetime = ParticleMinMaxCurve.FromConstant(4f),
                    StartSpeed = ParticleMinMaxCurve.FromConstant(5f),
                    RateOverTime = ParticleMinMaxCurve.FromConstant(0f),
                    Bursts = [new ParticleBurst(0f, ParticleMinMaxCurve.FromConstant(1f), 1, 0f, 1f)],
                    ShapeEnabled = true,
                    ShapeType = ParticleShapeType.Cone,
                    AngleDegrees = 0f,
                    Radius = 0f,
                    Trails = new ParticleTrailModule
                    {
                        Enabled = true,
                        Mode = 0,
                        WorldSpace = false,
                        Lifetime = ParticleMinMaxCurve.FromConstant(2f),
                        MinVertexDistance = 0.05f
                    },
                    RandomSeed = 77u
                }
            ]
        };
        var trailSim = new ParticleSystemSimulator(trailDoc);
        trailSim.SeekTo(0.5f);
        var beforeBuf = new SimulatedTrailVertex[32];
        int beforeCount = trailSim.CopyTrailVertices(0, 0, beforeBuf, out _);
        Assert.True(beforeCount >= 2);

        trailSim.SetEmitterTransform(0, NumMat4.CreateTranslation(10f, 2f, -3f));
        var afterBuf = new SimulatedTrailVertex[32];
        int afterCount = trailSim.CopyTrailVertices(0, 0, afterBuf, out _);
        Assert.Equal(beforeCount, afterCount);
        for (int i = 0; i < afterCount; i++)
        {
            Assert.InRange(afterBuf[i].Position.X - beforeBuf[i].Position.X, 9.99f, 10.01f);
            Assert.InRange(afterBuf[i].Position.Y - beforeBuf[i].Position.Y, 1.99f, 2.01f);
            Assert.InRange(afterBuf[i].Position.Z - beforeBuf[i].Position.Z, -3.01f, -2.99f);
        }

        using var ribbonDoc = new ParticleEffectDocument
        {
            Title = "MonotonicRibbon",
            Emitters =
            [
                new ParticleEmitterSpec
                {
                    Name = "R",
                    Duration = 10f,
                    Looping = true,
                    MaxParticles = 100,
                    StartLifetime = ParticleMinMaxCurve.FromTwoConstants(0.3f, 2.0f),
                    StartSpeed = ParticleMinMaxCurve.FromConstant(3f),
                    RateOverTime = ParticleMinMaxCurve.FromConstant(30f),
                    Trails = new ParticleTrailModule { Enabled = true, Mode = 1, RibbonCount = 3 },
                    RandomSeed = 88u
                }
            ]
        };
        var ribbonSim = new ParticleSystemSimulator(ribbonDoc);
        ribbonSim.SeekTo(2.0f);
        int ribbonStreams = ribbonSim.GetEmitterTrailCapacity(0);
        Assert.Equal(3, ribbonStreams);
        var ribbonVerts = new SimulatedTrailVertex[64];
        for (int r = 0; r < ribbonStreams; r++)
        {
            int count = ribbonSim.CopyTrailVertices(0, r, ribbonVerts, out _);
            Assert.True(count >= 2);
            for (int k = 1; k < count; k++)
            {
                Assert.True(ribbonVerts[k].Age <= ribbonVerts[k - 1].Age + 1e-4f,
                    "Ribbon vertices must remain sorted oldest -> newest even across recycled slots.");
            }
        }

        using var manager = new AssetsManager();
        foreach (var version in new[] { new[] { 5, 4, 0, 1 }, new[] { 2022, 3, 20, 1 }, new[] { 6000, 0, 30, 1 } })
        {
            var sf = CreateSyntheticFile(manager, $"line_{version[0]}.assets", version);

            byte[] lineBytes = BuildStrippedLineRendererBytes(version, [new(0f, 0f, 0f), new(1f, 0f, 0f), new(2f, 1f, 0f)], width: 0.5f, useWorldSpace: false, loop: version[0] >= 2022);
            RegisterRawObject(sf, 500L + version[0], ClassIDType.LineRenderer, lineBytes);
            var lineObj = CreateRawComponent(sf, 500L + version[0], ClassIDType.LineRenderer);
            Assert.True(Scene3DTrailAndLineExtractor.TryExtract(lineObj, null, out var lineData), $"LineRenderer extraction failed for Unity {version[0]}.");
            Assert.NotNull(lineData);
            Assert.Equal(3, lineData!.Positions.Length);
            Assert.False(lineData.UseWorldSpace);
            Assert.Equal(version[0] >= 2022, lineData.Loop);

            var outVerts = new List<Scene3DParticleGpuVertex>();
            var outIdx = new List<int>();
            Scene3DTrailAndLineExtractor.BuildRibbonGeometry(
                lineData, NumMat4.CreateTranslation(5f, 0f, 0f), new NumVec3(0f, 0f, 10f), -NumVec3.UnitZ, outVerts, outIdx);
            Assert.True(outVerts.Count >= 6);
            Assert.True(outIdx.Count >= 12);
            Assert.True(outVerts[0].Position.X > 4.5f);

            byte[] trailBytes = BuildStrippedTrailRendererBytes(version, time: 3.5f, width: 0.4f, minVertexDist: 0.15f);
            RegisterRawObject(sf, 600L + version[0], ClassIDType.TrailRenderer, trailBytes);
            var trailObj = CreateRawComponent(sf, 600L + version[0], ClassIDType.TrailRenderer);
            Assert.True(Scene3DTrailAndLineExtractor.TryExtract(trailObj, null, out var trailData), $"TrailRenderer extraction failed for Unity {version[0]}.");
            Assert.NotNull(trailData);
            Assert.InRange(trailData!.Time, 3.49f, 3.51f);
            Assert.InRange(trailData.MinVertexDistance, 0.14f, 0.16f);
        }
    }

    [Fact]
    public void ParticleModules_FlipbooksSubEmittersNoiseBoxThicknessAndMeshShape_BehaveAccurately()
    {
        using var gridDoc = new ParticleEffectDocument
        {
            Title = "FlipbookGrid",
            Emitters =
            [
                new ParticleEmitterSpec
                {
                    Name = "G",
                    StartLifetime = ParticleMinMaxCurve.FromConstant(2f),
                    StartSpeed = ParticleMinMaxCurve.FromConstant(0f),
                    RateOverTime = ParticleMinMaxCurve.FromConstant(0f),
                    Bursts = [new ParticleBurst(0f, ParticleMinMaxCurve.FromConstant(8f), 1, 0f, 1f)],
                    TextureSheetAnimation = new ParticleUvModule
                    {
                        Enabled = true,
                        Mode = ParticleUvMode.Grid,
                        TimeMode = ParticleUvTimeMode.FPS,
                        Fps = 10f,
                        TilesX = 4,
                        TilesY = 2,
                        RowMode = ParticleUvRowMode.Random,
                        FlipU = 0.5f,
                        FlipV = 0.5f
                    },
                    RandomSeed = 101u
                }
            ]
        };
        var gridSim = new ParticleSystemSimulator(gridDoc);
        gridSim.SeekTo(0.15f);
        var gridParticles = gridSim.GetEmitterParticles(0);
        bool sawBlend = false;
        for (int i = 0; i < gridParticles.Length; i++)
        {
            if (gridParticles[i].Alive && gridParticles[i].FrameBlend > 0.05f && gridParticles[i].FrameBlend < 0.95f)
            {
                sawBlend = true;
            }
        }
        Assert.True(sawBlend, "FPS flipbook mode must produce smooth intermediate FrameBlend.");

        using var spriteDoc = new ParticleEffectDocument
        {
            Title = "FlipbookSprites",
            Emitters =
            [
                new ParticleEmitterSpec
                {
                    Name = "Sp",
                    StartLifetime = ParticleMinMaxCurve.FromConstant(2f),
                    StartSpeed = ParticleMinMaxCurve.FromConstant(0f),
                    RateOverTime = ParticleMinMaxCurve.FromConstant(0f),
                    Bursts = [new ParticleBurst(0f, ParticleMinMaxCurve.FromConstant(4f), 1, 0f, 1f)],
                    TextureSheetAnimation = new ParticleUvModule
                    {
                        Enabled = true,
                        Mode = ParticleUvMode.Sprites,
                        TimeMode = ParticleUvTimeMode.Lifetime,
                        FrameOverTime = ParticleMinMaxCurve.FromCurve(1f, [new ParticleKeyframe(0f, 0f, 1f, 1f), new ParticleKeyframe(1f, 1f, 1f, 1f)]),
                        Sprites =
                        [
                            new ParticleSpriteFrame(0, 1, new NumVec4(0f, 0f, 0.5f, 1f), "atlas:1"),
                            new ParticleSpriteFrame(0, 2, new NumVec4(0.5f, 0f, 1f, 1f), "atlas:1")
                        ]
                    },
                    RandomSeed = 102u
                }
            ]
        };
        var spriteSim = new ParticleSystemSimulator(spriteDoc);
        spriteSim.SeekTo(0.5f);
        var spriteBatchSet = new Scene3DGpuParticleBatchSet();
        new Scene3DGpuParticleBatchBuilder().BuildBatches(spriteSim, new(0f, 0f, 5f), NumVec3.UnitX, NumVec3.UnitY, -NumVec3.UnitZ, spriteBatchSet);
        Assert.Single(spriteBatchSet.Batches);
        Assert.Equal("atlas:1", spriteBatchSet.Batches[0].TextureKey);

        using var subDoc = new ParticleEffectDocument
        {
            Title = "AllSubEmitterEvents",
            Emitters =
            [
                new ParticleEmitterSpec
                {
                    Name = "Parent",
                    Duration = 5f,
                    Looping = false,
                    StartLifetime = ParticleMinMaxCurve.FromConstant(0.4f),
                    StartSpeed = ParticleMinMaxCurve.FromConstant(6f),
                    RateOverTime = ParticleMinMaxCurve.FromConstant(0f),
                    Bursts = [new ParticleBurst(0f, ParticleMinMaxCurve.FromConstant(4f), 1, 0f, 1f)],
                    ShapeEnabled = true,
                    ShapeType = ParticleShapeType.Cone,
                    AngleDegrees = 0f,
                    Radius = 0f,
                    Collision = new ParticleCollisionModule
                    {
                        Enabled = true,
                        Type = 0,
                        Planes = [new ParticleCollisionPlane(new NumVec3(0f, 0f, 1f), new NumVec3(0f, 0f, -1f))]
                    },
                    Trigger = new ParticleTriggerModule
                    {
                        Enabled = true,
                        Enter = ParticleTriggerAction.Callback,
                        Colliders = [new ParticleTriggerVolume(new NumVec3(0f, 0f, 0.5f), new NumVec3(2f, 2f, 2f), IsSphere: false)]
                    },
                    SubEmitters = new ParticleSubModule
                    {
                        Enabled = true,
                        SubEmitters =
                        [
                            new ParticleSubEmitterSpec { TargetEmitterIndex = 1, EventType = ParticleSubEmitterEventType.Birth, EmitProbability = 1f },
                            new ParticleSubEmitterSpec { TargetEmitterIndex = 2, EventType = ParticleSubEmitterEventType.Collision, EmitProbability = 1f },
                            new ParticleSubEmitterSpec { TargetEmitterIndex = 3, EventType = ParticleSubEmitterEventType.Trigger, EmitProbability = 1f },
                            new ParticleSubEmitterSpec { TargetEmitterIndex = 4, EventType = ParticleSubEmitterEventType.Death, EmitProbability = 1f },
                            new ParticleSubEmitterSpec { TargetEmitterIndex = 5, EventType = ParticleSubEmitterEventType.Manual, EmitProbability = 1f }
                        ]
                    },
                    RandomSeed = 103u
                },
                MakeSubChild("BirthChild"),
                MakeSubChild("CollisionChild"),
                MakeSubChild("TriggerChild"),
                MakeSubChild("DeathChild"),
                MakeSubChild("ManualChild")
            ]
        };
        var subSim = new ParticleSystemSimulator(subDoc);
        subSim.SeekTo(0.25f);
        Assert.True(subSim.GetActiveParticleCount(1) > 0, "Birth sub-emitter must spawn.");
        Assert.True(subSim.GetActiveParticleCount(2) > 0, "Collision sub-emitter must spawn.");
        Assert.True(subSim.GetActiveParticleCount(3) > 0, "Trigger sub-emitter must spawn.");
        subSim.Step(0.3f);
        Assert.True(subSim.GetActiveParticleCount(4) > 0, "Death sub-emitter must spawn.");
        subSim.TriggerManualSubEmitter(0, NumVec3.Zero);
        Assert.True(subSim.GetActiveParticleCount(5) > 0, "Manual sub-emitter must spawn.");

        using var noiseDoc = new ParticleEffectDocument
        {
            Title = "NoiseSeparateAxes",
            Emitters =
            [
                new ParticleEmitterSpec
                {
                    Name = "N",
                    StartLifetime = ParticleMinMaxCurve.FromConstant(3f),
                    StartSpeed = ParticleMinMaxCurve.FromConstant(0f),
                    RateOverTime = ParticleMinMaxCurve.FromConstant(0f),
                    Bursts = [new ParticleBurst(0f, ParticleMinMaxCurve.FromConstant(8f), 1, 0f, 1f)],
                    ShapeEnabled = false,
                    Noise = new ParticleNoiseModule
                    {
                        Enabled = true,
                        SeparateAxes = true,
                        Frequency = 1.5f,
                        Strength = ParticleMinMaxCurve.FromConstant(3f),
                        StrengthY = ParticleMinMaxCurve.FromConstant(0f),
                        StrengthZ = ParticleMinMaxCurve.FromConstant(0f),
                        Damping = true,
                        ScrollSpeedCurve = ParticleMinMaxCurve.FromCurve(1f, [new ParticleKeyframe(0f, 0.5f, 0f, 0f), new ParticleKeyframe(1f, 2f, 0f, 0f)]),
                        PositionAmount = ParticleMinMaxCurve.FromConstant(1f)
                    },
                    RandomSeed = 104u
                }
            ]
        };
        var noiseSim = new ParticleSystemSimulator(noiseDoc);
        noiseSim.SeekTo(0.8f);
        var noiseParticles = noiseSim.GetEmitterParticles(0);
        float maxAbsX = 0f;
        float maxAbsY = 0f;
        for (int i = 0; i < noiseParticles.Length; i++)
        {
            if (!noiseParticles[i].Alive) continue;
            maxAbsX = MathF.Max(maxAbsX, MathF.Abs(noiseParticles[i].Position.X));
            maxAbsY = MathF.Max(maxAbsY, MathF.Abs(noiseParticles[i].Position.Y));
        }
        Assert.True(maxAbsX > 0.05f, "Noise X axis must displace particles.");
        Assert.True(maxAbsY < 1e-4f, "Noise Y axis strength=0 must not displace Y.");

        using var boxDoc = new ParticleEffectDocument
        {
            Title = "BoxShell",
            Emitters =
            [
                new ParticleEmitterSpec
                {
                    Name = "B",
                    StartLifetime = ParticleMinMaxCurve.FromConstant(5f),
                    StartSpeed = ParticleMinMaxCurve.FromConstant(0f),
                    RateOverTime = ParticleMinMaxCurve.FromConstant(0f),
                    Bursts = [new ParticleBurst(0f, ParticleMinMaxCurve.FromConstant(40f), 1, 0f, 1f)],
                    ShapeEnabled = true,
                    ShapeType = ParticleShapeType.Box,
                    ShapeScale = new NumVec3(2f, 2f, 2f),
                    BoxThickness = NumVec3.Zero,
                    RandomSeed = 105u
                }
            ]
        };
        var boxSim = new ParticleSystemSimulator(boxDoc);
        boxSim.SeekTo(0.05f);
        var boxParts = boxSim.GetEmitterParticles(0);
        bool anyInsideHollow = false;
        for (int i = 0; i < boxParts.Length; i++)
        {
            if (!boxParts[i].Alive) continue;
            var p = boxParts[i].Position;
            if (MathF.Abs(p.X) < 0.9f && MathF.Abs(p.Y) < 0.9f && MathF.Abs(p.Z) < 0.9f)
            {
                anyInsideHollow = true;
            }
        }
        Assert.True(anyInsideHollow, "Solid BoxThickness=0 fills interior volume.");

        using var boxShellDoc = new ParticleEffectDocument
        {
            Title = "ThinBoxShell",
            Emitters =
            [
                new ParticleEmitterSpec
                {
                    Name = "BThin",
                    StartLifetime = ParticleMinMaxCurve.FromConstant(5f),
                    StartSpeed = ParticleMinMaxCurve.FromConstant(0f),
                    RateOverTime = ParticleMinMaxCurve.FromConstant(0f),
                    Bursts = [new ParticleBurst(0f, ParticleMinMaxCurve.FromConstant(40f), 1, 0f, 1f)],
                    ShapeEnabled = true,
                    ShapeType = ParticleShapeType.Box,
                    ShapeScale = new NumVec3(2f, 2f, 2f),
                    BoxThickness = new NumVec3(0.1f, 0.1f, 0.1f),
                    RandomSeed = 107u
                }
            ]
        };
        var boxShellSim = new ParticleSystemSimulator(boxShellDoc);
        boxShellSim.SeekTo(0.05f);
        var shellParts = boxShellSim.GetEmitterParticles(0);
        for (int i = 0; i < shellParts.Length; i++)
        {
            if (!shellParts[i].Alive) continue;
            var p = shellParts[i].Position;
            float maxCoord = MathF.Max(MathF.Abs(p.X), MathF.Max(MathF.Abs(p.Y), MathF.Abs(p.Z)));
            Assert.True(maxCoord >= 0.89f, $"Thin BoxThickness=0.1 must emit near outer shell faces, got {p}.");
        }

        using var meshShapeDoc = new ParticleEffectDocument
        {
            Title = "MeshShape",
            Emitters =
            [
                new ParticleEmitterSpec
                {
                    Name = "MS",
                    StartLifetime = ParticleMinMaxCurve.FromConstant(5f),
                    StartSpeed = ParticleMinMaxCurve.FromConstant(0f),
                    RateOverTime = ParticleMinMaxCurve.FromConstant(0f),
                    Bursts = [new ParticleBurst(0f, ParticleMinMaxCurve.FromConstant(24f), 1, 0f, 1f)],
                    ShapeEnabled = true,
                    ShapeType = ParticleShapeType.Mesh,
                    ShapeMesh = new ParticleMeshWireframe
                    {
                        Vertices = [new(0f, 3f, 0f), new(2f, 3f, 0f), new(0f, 3f, 2f)],
                        TriangleIndices = [0, 1, 2]
                    },
                    RandomSeed = 106u
                }
            ]
        };
        var meshShapeSim = new ParticleSystemSimulator(meshShapeDoc);
        meshShapeSim.SeekTo(0.05f);
        var msParts = meshShapeSim.GetEmitterParticles(0);
        for (int i = 0; i < msParts.Length; i++)
        {
            if (!msParts[i].Alive) continue;
            Assert.InRange(msParts[i].Position.Y, 2.99f, 3.01f);
            Assert.InRange(msParts[i].Position.X + msParts[i].Position.Z, -0.01f, 2.01f);
        }
    }

    [Fact]
    public void GpuParticles_SoftParticlesStandardAndReversedZ_DistortionLightingAndFlipbookBlend_VerifyRealPixels()
    {
        const int size = 96;
        byte[] vsDxbc = ReadEmbeddedDxbc("SceneParticleVs.dxbc");
        byte[] psDxbc = ReadEmbeddedDxbc("SceneParticlePs.dxbc");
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

        var camera = new FreeFlyCameraState
        {
            Position = new NumVec3(0f, 0f, 5f),
            PitchRadians = 0f,
            YawRadians = MathF.PI,
            NearPlane = 0.2f,
            FarPlane = 50f
        };
        var (view, stdProj, eye) = D3D11ShaderPreviewRenderer.ConvertSceneCamera(
            camera.ComputeViewMatrix(),
            camera.ComputeProjectionMatrix(1f),
            camera.Position);
        var revProj = D3D11ShaderPreviewRenderer.ConvertProjectionToReversedZ(stdProj, camera.NearPlane, camera.FarPlane);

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

        using var bumpBitmap = CreateSolidBitmap(4, 4, 230, 128, 255, 255);
        using var flipbookBitmap = CreateTwoTileFlipbookBitmap();

        foreach (var backend in GetRequiredBackends())
        {
            string label = $"{backend.Kind}(sw={backend.ForceSoftware})";
            using var device = Scene3DVisualCaptureService.CreateHeadlessDevice(backend.Kind, backend.ForceSoftware);
            using var renderer = new D3D11ShaderPreviewRenderer.SceneRenderer(device);

            AddQuadMesh(renderer, 1, -3f, 0f, -3f, 3f);
            AddQuadMesh(renderer, 2, 0f, 3f, -3f, 3f);
            renderer.SetFallbackMaterial(1, new FallbackPbrMaterialData(new NumVec4(0.1f, 0.85f, 0.1f, 1f), NumVec4.Zero, new NumVec4(1f, 1f, 0f, 0f), IsUnlit: true));
            renderer.SetFallbackMaterial(2, new FallbackPbrMaterialData(new NumVec4(0.1f, 0.1f, 0.9f, 1f), NumVec4.Zero, new NumVec4(1f, 1f, 0f, 0f), IsUnlit: true));

            var wallPx = ProjectWorldToPixel(new NumVec3(-1.2f, 0f, 0f), view, stdProj, size, size);
            var skyPx = ProjectWorldToPixel(new NumVec3(1.2f, 0f, 0f), view, stdProj, size, size);
            var softSet = BuildSingleQuadBatchSet(
                x0: -2f, x1: 2f, y0: -2f, y1: 2f, z: 0.05f,
                color: new NumVec4(1f, 0f, 0f, 1f),
                softInvFade: 4f,
                hasSoft: true,
                hasDistortion: false,
                distortionStrength: 0f,
                isLit: false);
            renderer.SetGpuParticleBatches(softSet);
            var softFrame = renderer.Render(
                [new Scene3DShaderDraw(0, 1, 1, NumMat4.Identity, 5f, IsFallbackPbr: true)],
                view, stdProj, eye, size, size, 0f, CancellationToken.None, options, lighting, camera.NearPlane, camera.FarPlane);
            Assert.NotNull(softFrame.HdrRgbaPixels);
            float nearWallRed = ReadHdrPixel(softFrame, wallPx.X, wallPx.Y).X;
            float openSkyRed = ReadHdrPixel(softFrame, skyPx.X, skyPx.Y).X;
            Assert.True(openSkyRed > nearWallRed + 0.25f, $"{label} Soft particle must fade near opaque wall (wall={nearWallRed}, sky={openSkyRed}).");

            var distSet = BuildSingleQuadBatchSet(
                x0: -1.5f, x1: 1.5f, y0: -1.5f, y1: 1.5f, z: 0.5f,
                color: new NumVec4(1f, 1f, 1f, 1f),
                softInvFade: 0f,
                hasSoft: false,
                hasDistortion: true,
                distortionStrength: 0.35f,
                isLit: false,
                bumpTextureKey: "test:bump");
            renderer.SetGpuParticleTexture("test:bump", bumpBitmap);
            renderer.SetGpuParticleBatches(null);
            var baseScene = renderer.Render(
                [
                    new Scene3DShaderDraw(0, 1, 1, NumMat4.Identity, 5f, IsFallbackPbr: true),
                    new Scene3DShaderDraw(1, 2, 2, NumMat4.Identity, 5f, IsFallbackPbr: true)
                ],
                view, stdProj, eye, size, size, 0f, CancellationToken.None, options, lighting, camera.NearPlane, camera.FarPlane);
            renderer.SetGpuParticleBatches(distSet);
            var distFrame = renderer.Render(
                [
                    new Scene3DShaderDraw(0, 1, 1, NumMat4.Identity, 5f, IsFallbackPbr: true),
                    new Scene3DShaderDraw(1, 2, 2, NumMat4.Identity, 5f, IsFallbackPbr: true)
                ],
                view, stdProj, eye, size, size, 0f, CancellationToken.None, options, lighting, camera.NearPlane, camera.FarPlane);
            var baseCenterLeft = ReadHdrPixel(baseScene, 44, 48);
            var distCenterLeft = ReadHdrPixel(distFrame, 44, 48);
            float distDelta = MathF.Abs(distCenterLeft.Z - baseCenterLeft.Z) + MathF.Abs(distCenterLeft.Y - baseCenterLeft.Y);
            Assert.True(distDelta > 0.25f, $"{label} Distortion particle must refract background across stripe boundary (base={baseCenterLeft}, dist={distCenterLeft}).");
            renderer.SetGpuParticleBatches(null);
            renderer.ClearGpuParticleTextures();

            using var scope = device.EnterContextScope();
            var colorTex = device.CreateTexture(new PreviewTextureDesc(size, size, PreviewTextureFormat.Rgba8Unorm, PreviewTextureUsage.RenderTarget | PreviewTextureUsage.ShaderResource));
            var depthTex = device.CreateTexture(new PreviewTextureDesc(size, size, PreviewTextureFormat.Depth32Float, PreviewTextureUsage.DepthStencil));
            var whiteTex = CreateRgbaTexture(device, 1, 1, [255, 255, 255, 255]);
            var flipTex = CreateRgbaTexture(device, flipbookBitmap.Width, flipbookBitmap.Height, ExtractRgba(flipbookBitmap));
            var clampSampler = device.CreateSampler(new PreviewSamplerDesc(1, 1));
            var wrapSampler = device.CreateSampler(new PreviewSamplerDesc(1, 0));
            var ib = device.CreateBuffer(MemoryMarshal.AsBytes<int>([0, 1, 2, 0, 2, 3]), PreviewBufferKind.Index, mutable: false);
            var pipe = device.CreateGraphicsPipeline(new PreviewGraphicsPipelineDesc(
                Vertex: SceneRendererBuiltinShaders.CreateStage(vsDxbc),
                Fragment: SceneRendererBuiltinShaders.CreateStage(psDxbc),
                State: new ShaderPreviewState
                {
                    Cull = ShaderPreviewCull.Off,
                    ZTest = ShaderPreviewDepth.Always,
                    ZWrite = false,
                    Blend = true,
                    Source = ShaderPreviewBlend.SrcAlpha,
                    Destination = ShaderPreviewBlend.OneMinusSrcAlpha,
                    SourceAlpha = ShaderPreviewBlend.One,
                    DestinationAlpha = ShaderPreviewBlend.OneMinusSrcAlpha,
                    ColorMask = 15
                },
                VertexAttributes: vertexAttributes,
                VertexStride: stride,
                DepthOnly: false,
                ColorTargetCount: 1,
                ColorTargetFormats: [PreviewTextureFormat.Rgba8Unorm],
                FrontCounterClockwise: true));

            var tempBuffers = new List<GpuBufferHandle>();
            var tempTextures = new List<GpuTextureHandle>();

            try
            {
                foreach (bool reversedZ in new[] { false, true })
                {
                    var proj = reversedZ ? revProj : stdProj;
                    var wallClip = NumVec4.Transform(new NumVec4(0f, 0f, 0f, 1f), view * proj);
                    var farClip = NumVec4.Transform(new NumVec4(0f, 0f, -5f, 1f), view * proj);
                    float wallRaw = wallClip.Z / wallClip.W;
                    float farRaw = farClip.Z / farClip.W;
                    var depthData = new float[size * size];
                    for (int y = 0; y < size; y++)
                    {
                        for (int x = 0; x < size; x++)
                        {
                            depthData[y * size + x] = x < size / 2 ? wallRaw : farRaw;
                        }
                    }
                    var sceneDepthTex = device.CreateTexture(
                        new PreviewTextureDesc(size, size, PreviewTextureFormat.R32Float, PreviewTextureUsage.ShaderResource),
                        MemoryMarshal.AsBytes(depthData.AsSpan()),
                        [new PreviewTextureSubresource(0, size * size * 4, size * 4, size * size * 4)]);
                    tempTextures.Add(sceneDepthTex);

                    var cbVal = Scene3DGpuParticleBatchBuilder.BuildConstants(
                        in view, in proj, eye, camera.NearPlane, camera.FarPlane, size, size,
                        reversedZ: reversedZ, softParticlesEnabled: true, distortionEnabled: false, 0f, 0.5f, 1f,
                        lightingEnabled: false, NumVec3.UnitY, NumVec3.One, NumVec3.One, NumVec3.Zero,
                        ParticleBlendMode.AlphaBlend, NumVec3.Zero, 0f);
                    var cb = device.CreateBuffer(MemoryMarshal.AsBytes(MemoryMarshal.CreateReadOnlySpan(in cbVal, 1)), PreviewBufferKind.Constant, mutable: false);
                    tempBuffers.Add(cb);

                    Scene3DParticleGpuVertex[] verts =
                    [
                        new() { Position = new(-2f, -2f, 0.2f), Normal = NumVec3.UnitZ, Color = NumVec4.One, Uv0 = new(0f, 0f), Uv1 = new(0f, 0f), SoftInvFade = 2f },
                        new() { Position = new( 2f, -2f, 0.2f), Normal = NumVec3.UnitZ, Color = NumVec4.One, Uv0 = new(1f, 0f), Uv1 = new(1f, 0f), SoftInvFade = 2f },
                        new() { Position = new( 2f,  2f, 0.2f), Normal = NumVec3.UnitZ, Color = NumVec4.One, Uv0 = new(1f, 1f), Uv1 = new(1f, 1f), SoftInvFade = 2f },
                        new() { Position = new(-2f,  2f, 0.2f), Normal = NumVec3.UnitZ, Color = NumVec4.One, Uv0 = new(0f, 1f), Uv1 = new(0f, 1f), SoftInvFade = 2f }
                    ];
                    var vb = device.CreateBuffer(MemoryMarshal.AsBytes(verts.AsSpan()), PreviewBufferKind.Vertex, mutable: false);
                    tempBuffers.Add(vb);

                    device.ClearColor(colorTex, NumVec4.Zero);
                    device.ClearDepth(depthTex, reversedZ ? 0f : 1f);
                    device.SetRenderPass(new PreviewRenderPassDesc(colorTex, depthTex, pipe, 0, 0, size, size));
                    device.SetGeometry(vb, ib, stride, PreviewPrimitiveTopology.TriangleList);
                    device.SetConstantBuffer(ShaderPreviewProgramKind.Vertex, 0, cb);
                    device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, 0, cb);
                    device.SetTexture(ShaderPreviewProgramKind.Pixel, 0, whiteTex);
                    device.SetTexture(ShaderPreviewProgramKind.Pixel, 1, sceneDepthTex);
                    device.SetTexture(ShaderPreviewProgramKind.Pixel, 2, whiteTex);
                    device.SetTexture(ShaderPreviewProgramKind.Pixel, 3, whiteTex);
                    device.SetSampler(ShaderPreviewProgramKind.Pixel, 0, clampSampler);
                    device.SetSampler(ShaderPreviewProgramKind.Pixel, 1, wrapSampler);
                    device.DrawIndexed(6, 0);

                    byte[] px = device.ReadPixels(colorTex, size, size, PreviewTextureFormat.Rgba8Unorm);
                    byte nearA = px[(48 * size + 24) * 4 + 3];
                    byte farA = px[(48 * size + 72) * 4 + 3];
                    Assert.True(farA > nearA + 80, $"{label} reversedZ={reversedZ} soft particle alpha must fade near wall (near={nearA}, far={farA}).");
                }

                var litCbVal = Scene3DGpuParticleBatchBuilder.BuildConstants(
                    in view, in stdProj, eye, camera.NearPlane, camera.FarPlane, size, size,
                    reversedZ: false, softParticlesEnabled: false, distortionEnabled: false, 0f, 0.5f, 1f,
                    lightingEnabled: true, NumVec3.UnitX, new NumVec3(1f, 1f, 1f), new NumVec3(0.05f, 0.05f, 0.05f), new NumVec3(0.05f, 0.05f, 0.05f),
                    ParticleBlendMode.AlphaBlend, NumVec3.Zero, 0f);
                var litCb = device.CreateBuffer(MemoryMarshal.AsBytes(MemoryMarshal.CreateReadOnlySpan(in litCbVal, 1)), PreviewBufferKind.Constant, mutable: false);
                tempBuffers.Add(litCb);

                Scene3DParticleGpuVertex[] litVerts =
                [
                    new() { Position = new(-2f, -2f, 0f), Normal = new(-1f, 0f, 0f), Color = NumVec4.One, Uv0 = new(0f, 0f), Uv1 = new(0f, 0f), LitWeight = 1f },
                    new() { Position = new( 2f, -2f, 0f), Normal = new( 1f, 0f, 0f), Color = NumVec4.One, Uv0 = new(1f, 0f), Uv1 = new(1f, 0f), LitWeight = 1f },
                    new() { Position = new( 2f,  2f, 0f), Normal = new( 1f, 0f, 0f), Color = NumVec4.One, Uv0 = new(1f, 1f), Uv1 = new(1f, 1f), LitWeight = 1f },
                    new() { Position = new(-2f,  2f, 0f), Normal = new(-1f, 0f, 0f), Color = NumVec4.One, Uv0 = new(0f, 1f), Uv1 = new(0f, 1f), LitWeight = 1f }
                ];
                var litVb = device.CreateBuffer(MemoryMarshal.AsBytes(litVerts.AsSpan()), PreviewBufferKind.Vertex, mutable: false);
                tempBuffers.Add(litVb);

                device.ClearColor(colorTex, NumVec4.Zero);
                device.ClearDepth(depthTex, 1f);
                device.SetRenderPass(new PreviewRenderPassDesc(colorTex, depthTex, pipe, 0, 0, size, size));
                device.SetGeometry(litVb, ib, stride, PreviewPrimitiveTopology.TriangleList);
                device.SetConstantBuffer(ShaderPreviewProgramKind.Vertex, 0, litCb);
                device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, 0, litCb);
                device.SetTexture(ShaderPreviewProgramKind.Pixel, 0, whiteTex);
                device.SetTexture(ShaderPreviewProgramKind.Pixel, 1, whiteTex);
                device.SetTexture(ShaderPreviewProgramKind.Pixel, 2, whiteTex);
                device.SetTexture(ShaderPreviewProgramKind.Pixel, 3, whiteTex);
                device.SetSampler(ShaderPreviewProgramKind.Pixel, 0, clampSampler);
                device.SetSampler(ShaderPreviewProgramKind.Pixel, 1, wrapSampler);
                device.DrawIndexed(6, 0);
                byte[] litPx = device.ReadPixels(colorTex, size, size, PreviewTextureFormat.Rgba8Unorm);
                var litPosX = ProjectWorldToPixel(new NumVec3(1.2f, 0f, 0f), view, stdProj, size, size);
                var litNegX = ProjectWorldToPixel(new NumVec3(-1.2f, 0f, 0f), view, stdProj, size, size);
                Assert.True(litPx[(litPosX.Y * size + litPosX.X) * 4] > litPx[(litNegX.Y * size + litNegX.X) * 4] + 100,
                    $"{label} Lit spherical normal particle must shade directionally.");

                Scene3DParticleGpuVertex[] flipVerts =
                [
                    new() { Position = new(-2f, -2f, 0f), Normal = NumVec3.UnitZ, Color = NumVec4.One, Uv0 = new(0.25f, 0.5f), Uv1 = new(0.75f, 0.5f), FrameBlend = 0.5f, LitWeight = 0f },
                    new() { Position = new( 2f, -2f, 0f), Normal = NumVec3.UnitZ, Color = NumVec4.One, Uv0 = new(0.25f, 0.5f), Uv1 = new(0.75f, 0.5f), FrameBlend = 0.5f, LitWeight = 0f },
                    new() { Position = new( 2f,  2f, 0f), Normal = NumVec3.UnitZ, Color = NumVec4.One, Uv0 = new(0.25f, 0.5f), Uv1 = new(0.75f, 0.5f), FrameBlend = 0.5f, LitWeight = 0f },
                    new() { Position = new(-2f,  2f, 0f), Normal = NumVec3.UnitZ, Color = NumVec4.One, Uv0 = new(0.25f, 0.5f), Uv1 = new(0.75f, 0.5f), FrameBlend = 0.5f, LitWeight = 0f }
                ];
                var flipVb = device.CreateBuffer(MemoryMarshal.AsBytes(flipVerts.AsSpan()), PreviewBufferKind.Vertex, mutable: false);
                tempBuffers.Add(flipVb);

                device.ClearColor(colorTex, NumVec4.Zero);
                device.ClearDepth(depthTex, 1f);
                device.SetRenderPass(new PreviewRenderPassDesc(colorTex, depthTex, pipe, 0, 0, size, size));
                device.SetGeometry(flipVb, ib, stride, PreviewPrimitiveTopology.TriangleList);
                device.SetConstantBuffer(ShaderPreviewProgramKind.Vertex, 0, litCb);
                device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, 0, litCb);
                device.SetTexture(ShaderPreviewProgramKind.Pixel, 0, flipTex);
                device.SetTexture(ShaderPreviewProgramKind.Pixel, 1, whiteTex);
                device.SetTexture(ShaderPreviewProgramKind.Pixel, 2, whiteTex);
                device.SetTexture(ShaderPreviewProgramKind.Pixel, 3, whiteTex);
                device.SetSampler(ShaderPreviewProgramKind.Pixel, 0, clampSampler);
                device.SetSampler(ShaderPreviewProgramKind.Pixel, 1, wrapSampler);
                device.DrawIndexed(6, 0);
                byte[] flipPx = device.ReadPixels(colorTex, size, size, PreviewTextureFormat.Rgba8Unorm);
                int fIdx = (48 * size + 48) * 4;
                Assert.InRange(flipPx[fIdx], 105, 150);
                Assert.InRange(flipPx[fIdx + 1], 105, 150);
                Assert.True(flipPx[fIdx + 2] < 15);
            }
            finally
            {
                foreach (var b in tempBuffers) device.DestroyBuffer(b);
                foreach (var t in tempTextures) device.DestroyTexture(t);
                device.DestroyGraphicsPipeline(pipe);
                device.DestroyBuffer(ib);
                device.DestroySampler(wrapSampler);
                device.DestroySampler(clampSampler);
                device.DestroyTexture(flipTex);
                device.DestroyTexture(whiteTex);
                device.DestroyTexture(depthTex);
                device.DestroyTexture(colorTex);
            }
        }
    }

    private static ParticleEffectDocument BuildDeterministicSubEmitterDoc(float simSpeed, bool prewarm) =>
        new()
        {
            Title = "DeterministicLifetime",
            Emitters =
            [
                new ParticleEmitterSpec
                {
                    Name = "Root",
                    Duration = 4f,
                    Looping = true,
                    Prewarm = prewarm,
                    SimulationSpeed = simSpeed,
                    MaxParticles = 300,
                    StartLifetime = ParticleMinMaxCurve.FromTwoConstants(1.2f, 2.4f),
                    StartSpeed = ParticleMinMaxCurve.FromTwoConstants(1f, 3f),
                    RateOverTime = ParticleMinMaxCurve.FromConstant(12f),
                    Bursts = [new ParticleBurst(0.5f, ParticleMinMaxCurve.FromConstant(4f), 1, 0f, 1f)],
                    SubEmitters = new ParticleSubModule
                    {
                        Enabled = true,
                        SubEmitters = [new ParticleSubEmitterSpec { TargetEmitterIndex = 1, EventType = ParticleSubEmitterEventType.Death, EmitProbability = 1f }]
                    },
                    RandomSeed = 9001u
                },
                new ParticleEmitterSpec
                {
                    Name = "Child",
                    Duration = 2f,
                    Looping = false,
                    IsSubEmitterTarget = true,
                    SimulationSpeed = simSpeed,
                    MaxParticles = 200,
                    StartLifetime = ParticleMinMaxCurve.FromConstant(0.8f),
                    StartSpeed = ParticleMinMaxCurve.FromConstant(1.5f),
                    RateOverTime = ParticleMinMaxCurve.FromConstant(0f),
                    RandomSeed = 9002u
                }
            ]
        };

    private static ParticleEmitterSpec MakeSubChild(string name) =>
        new()
        {
            Name = name,
            Duration = 5f,
            Looping = false,
            IsSubEmitterTarget = true,
            MaxParticles = 64,
            StartLifetime = ParticleMinMaxCurve.FromConstant(2f),
            StartSpeed = ParticleMinMaxCurve.FromConstant(1f),
            RateOverTime = ParticleMinMaxCurve.FromConstant(0f),
            Bursts = [new ParticleBurst(0f, ParticleMinMaxCurve.FromConstant(2f), 1, 0f, 1f)],
            RandomSeed = (uint)name.Length + 700u
        };

    private static Scene3DGpuParticleBatchSet BuildSingleQuadBatchSet(
        float x0, float x1, float y0, float y1, float z,
        NumVec4 color,
        float softInvFade,
        bool hasSoft,
        bool hasDistortion,
        float distortionStrength,
        bool isLit,
        string? bumpTextureKey = null)
    {
        var set = new Scene3DGpuParticleBatchSet();
        set.Vertices.Add(new Scene3DParticleGpuVertex { Position = new(x0, y0, z), Normal = NumVec3.UnitZ, Color = color, Uv0 = new(0f, 0f), Uv1 = new(0f, 0f), SoftInvFade = softInvFade, DistortionStr = distortionStrength, LitWeight = isLit ? 1f : 0f });
        set.Vertices.Add(new Scene3DParticleGpuVertex { Position = new(x1, y0, z), Normal = NumVec3.UnitZ, Color = color, Uv0 = new(1f, 0f), Uv1 = new(1f, 0f), SoftInvFade = softInvFade, DistortionStr = distortionStrength, LitWeight = isLit ? 1f : 0f });
        set.Vertices.Add(new Scene3DParticleGpuVertex { Position = new(x1, y1, z), Normal = NumVec3.UnitZ, Color = color, Uv0 = new(1f, 1f), Uv1 = new(1f, 1f), SoftInvFade = softInvFade, DistortionStr = distortionStrength, LitWeight = isLit ? 1f : 0f });
        set.Vertices.Add(new Scene3DParticleGpuVertex { Position = new(x0, y1, z), Normal = NumVec3.UnitZ, Color = color, Uv0 = new(0f, 1f), Uv1 = new(0f, 1f), SoftInvFade = softInvFade, DistortionStr = distortionStrength, LitWeight = isLit ? 1f : 0f });
        set.Indices.AddRange([0, 1, 2, 0, 2, 3]);
        set.Batches.Add(new Scene3DGpuParticleBatch
        {
            StartIndex = 0,
            IndexCount = 6,
            BlendMode = ParticleBlendMode.AlphaBlend,
            RenderQueue = 3000,
            HasSoftParticles = hasSoft,
            SoftInvFade = softInvFade,
            HasDistortion = hasDistortion,
            DistortionStrength = distortionStrength,
            DistortionBlend = 0f,
            BumpScale = 1f,
            BumpTextureKey = bumpTextureKey,
            IsLit = isLit
        });
        return set;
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

    private static NumVec4 ReadHdrPixel(Scene3DShaderFrame frame, int x, int y)
    {
        int i = (y * frame.Width + x) * 4;
        return new NumVec4(
            (float)frame.HdrRgbaPixels![i],
            (float)frame.HdrRgbaPixels[i + 1],
            (float)frame.HdrRgbaPixels[i + 2],
            (float)frame.HdrRgbaPixels[i + 3]);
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

    private static SKBitmap CreateSolidBitmap(int w, int h, byte r, byte g, byte b, byte a)
    {
        var bmp = new SKBitmap(new SKImageInfo(w, h, SKColorType.Rgba8888, SKAlphaType.Unpremul));
        var span = bmp.GetPixelSpan();
        for (int i = 0; i < span.Length; i += 4)
        {
            span[i] = r;
            span[i + 1] = g;
            span[i + 2] = b;
            span[i + 3] = a;
        }
        return bmp;
    }

    private static SKBitmap CreateTwoTileFlipbookBitmap()
    {
        var bmp = new SKBitmap(new SKImageInfo(4, 2, SKColorType.Rgba8888, SKAlphaType.Unpremul));
        var span = bmp.GetPixelSpan();
        for (int y = 0; y < 2; y++)
        {
            for (int x = 0; x < 4; x++)
            {
                int i = (y * 4 + x) * 4;
                bool rightTile = x >= 2;
                span[i] = rightTile ? (byte)0 : (byte)255;
                span[i + 1] = rightTile ? (byte)255 : (byte)0;
                span[i + 2] = 0;
                span[i + 3] = 255;
            }
        }
        return bmp;
    }

    private static byte[] ExtractRgba(SKBitmap bmp) => bmp.GetPixelSpan().ToArray();

    private static GpuTextureHandle CreateRgbaTexture(IShaderPreviewDevice device, int w, int h, byte[] rgba) =>
        device.CreateTexture(
            new PreviewTextureDesc(w, h, PreviewTextureFormat.Rgba8Unorm, PreviewTextureUsage.ShaderResource),
            rgba,
            [new PreviewTextureSubresource(0, rgba.Length, w * 4, rgba.Length)]);

    private static SerializedFile CreateSyntheticFile(AssetsManager manager, string fileName, int[] version)
    {
        var sf = (SerializedFile)RuntimeHelpers.GetUninitializedObject(typeof(SerializedFile));
        typeof(SerializedFile).GetField("objectCollectionLock", BindingFlags.Instance | BindingFlags.NonPublic)?.SetValue(sf, new object());
        sf.assetsManager = manager;
        sf.fileName = fileName;
        sf.originalPath = fileName;
        sf.m_TargetPlatform = BuildTarget.StandaloneWindows64;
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

    private static ObjectInfo RegisterRawObject(SerializedFile file, long pathId, ClassIDType classId, byte[] payload)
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
            serializedType = new SerializedType { classID = (int)classId }
        };
        file.m_Objects.Add(info);
        file.ObjectInfoDic[pathId] = info;
        return info;
    }

    private static AssetStudio.Object CreateRawComponent(SerializedFile sf, long pathId, ClassIDType classId)
    {
        var obj = (AssetStudio.Object)RuntimeHelpers.GetUninitializedObject(typeof(AssetStudio.Object));
        obj.assetsFile = sf;
        obj.m_PathID = pathId;
        obj.type = classId;
        obj.version = sf.version;
        obj.platform = sf.m_TargetPlatform;
        sf.AddObject(obj);
        return obj;
    }

    private static byte[] BuildStrippedLineRendererBytes(int[] version, NumVec3[] positions, float width, bool useWorldSpace, bool loop)
    {
        using var ms = new MemoryStream();
        using var w = new BinaryWriter(ms, System.Text.Encoding.UTF8, leaveOpen: true);
        WriteRendererBaseBytes(ms, w, version);
        w.Write(positions.Length);
        foreach (var p in positions)
        {
            w.Write(p.X);
            w.Write(p.Y);
            w.Write(p.Z);
        }
        if (version[0] > 5 || (version[0] == 5 && version[1] >= 5))
        {
            WriteLineParametersBytes(ms, w, version, width);
            w.Write(useWorldSpace ? (byte)1 : (byte)0);
            if (version[0] > 5 || (version[0] == 5 && version[1] >= 6))
            {
                w.Write(loop ? (byte)1 : (byte)0);
            }
            if (version[0] >= 2022)
            {
                w.Write((byte)0);
            }
            Align4(ms);
            if (version[0] >= 2022 && version[0] < 6000)
            {
                w.Write(0);
            }
        }
        else
        {
            w.Write(width);
            w.Write(width);
            w.Write(0xFFFFFFFFu);
            w.Write(0xFFFFFFFFu);
            w.Write(useWorldSpace ? (byte)1 : (byte)0);
            Align4(ms);
        }
        return ms.ToArray();
    }

    private static byte[] BuildStrippedTrailRendererBytes(int[] version, float time, float width, float minVertexDist)
    {
        using var ms = new MemoryStream();
        using var w = new BinaryWriter(ms, System.Text.Encoding.UTF8, leaveOpen: true);
        WriteRendererBaseBytes(ms, w, version);
        w.Write(time);
        if (version[0] > 5 || (version[0] == 5 && version[1] >= 5))
        {
            WriteLineParametersBytes(ms, w, version, width);
            w.Write(minVertexDist);
            if (version[0] >= 2022 && version[0] < 6000)
            {
                w.Write(0);
            }
            w.Write((byte)0);
            if (version[0] >= 2018)
            {
                w.Write((byte)1);
            }
            if (version[0] >= 2022)
            {
                w.Write((byte)0);
            }
            Align4(ms);
        }
        else
        {
            w.Write(width);
            w.Write(width);
            for (int i = 0; i < 5; i++) w.Write(0xFFFFFFFFu);
            w.Write(minVertexDist);
            w.Write((byte)0);
            Align4(ms);
        }
        return ms.ToArray();
    }

    private static void WriteRendererBaseBytes(MemoryStream ms, BinaryWriter w, int[] version)
    {
        w.Write(0);
        w.Write(0L);
        w.Write((byte)1);
        w.Write((byte)1);
        w.Write((byte)1);
        if (version[0] > 2017 || (version[0] == 2017 && version[1] >= 2))
        {
            w.Write((byte)0);
        }
        if (version[0] >= 2021) w.Write((byte)0);
        w.Write((byte)0);
        w.Write((byte)1);
        w.Write((byte)1);
        if (version[0] > 2019 || (version[0] == 2019 && version[1] >= 3))
        {
            w.Write((byte)0);
        }
        if (version[0] >= 2020)
        {
            w.Write((byte)0);
        }
        if (version[0] > 2023 || (version[0] == 2023 && version[1] >= 2))
        {
            w.Write((byte)0);
            w.Write((byte)0);
        }
        if (version[0] >= 6000)
        {
            w.Write((byte)0);
        }
        Align4(ms);
        if (version[0] >= 2018)
        {
            w.Write(1u);
        }
        if (version[0] > 2018 || (version[0] == 2018 && version[1] >= 3))
        {
            w.Write(0);
        }
        w.Write((ushort)0xFFFF);
        w.Write((ushort)0xFFFF);
        w.Write(1f); w.Write(1f); w.Write(0f); w.Write(0f);
        w.Write(1f); w.Write(1f); w.Write(0f); w.Write(0f);
        w.Write(0);
        if (version[0] > 5 || (version[0] == 5 && version[1] >= 5))
        {
            w.Write((ushort)0);
            w.Write((ushort)0);
        }
        else
        {
            w.Write(0);
        }
        w.Write(0);
        w.Write(0L);
        w.Write(0);
        w.Write(0L);
        w.Write(0);
        w.Write(0L);
        w.Write(0u);
        if (version[0] > 5 || (version[0] == 5 && version[1] >= 6))
        {
            w.Write((short)0);
        }
        w.Write((short)0);
        Align4(ms);
    }

    private static void WriteLineParametersBytes(MemoryStream ms, BinaryWriter w, int[] version, float width)
    {
        w.Write(width);
        w.Write(0);
        w.Write(0);
        w.Write(0);
        w.Write(0);
        for (int i = 0; i < 8; i++)
        {
            w.Write(1f); w.Write(1f); w.Write(1f); w.Write(1f);
        }
        for (int i = 0; i < 8; i++) w.Write((ushort)0);
        for (int i = 0; i < 8; i++) w.Write((ushort)0);
        w.Write((byte)0);
        w.Write((sbyte)0);
        w.Write((byte)2);
        w.Write((byte)2);
        Align4(ms);
        w.Write(0);
        w.Write(0);
        w.Write(0);
        w.Write(0);
        if (version[0] >= 2022)
        {
            w.Write(1f);
            w.Write(1f);
        }
        w.Write(0f);
        w.Write((byte)0);
        Align4(ms);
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

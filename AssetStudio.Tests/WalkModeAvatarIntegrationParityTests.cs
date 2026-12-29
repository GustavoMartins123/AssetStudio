#nullable enable
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text;
using System.Text.Json;
using System.Threading;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.Services.Viewport;
using AssetStudio.Avalonia.Services.VisualComparison;
using AssetStudio.Models;
using Xunit;
using Xunit.Abstractions;
using Mat4 = System.Numerics.Matrix4x4;
using Quat = System.Numerics.Quaternion;
using Vec2 = System.Numerics.Vector2;
using Vec3 = System.Numerics.Vector3;
using Vec4 = System.Numerics.Vector4;

namespace AssetStudio.Tests;

[Collection("ProjectCloseMemoryRelease")]
public sealed class WalkModeAvatarIntegrationParityTests(ITestOutputHelper output)
{
    private readonly ITestOutputHelper _output = output;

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

    private static IShaderPreviewDevice CreateDevice(BackendChoice backend) =>
        Scene3DVisualCaptureService.CreateHeadlessDevice(backend.Kind, backend.ForceSoftware);

    private static WalkAvatarVertex[] CreateFrontQuad(float minX, float maxX, float minY, float maxY, float z, uint joint0 = 0u, float weight0 = 1f)
    {
        var n = new Vec4(0f, 0f, 1f, 0f);
        var sn = new Vec4(0f, 0f, 1f, 1f);
        var w = new Vec4(weight0, 0f, 0f, 0f);
        return
        [
            new(new Vec4(minX, minY, z, 1f), n, sn, new Vec4(0f, 1f, 0f, 0f), w, joint0, 0u, 0u, 0u),
            new(new Vec4(maxX, minY, z, 1f), n, sn, new Vec4(1f, 1f, 0f, 0f), w, joint0, 0u, 0u, 0u),
            new(new Vec4(maxX, maxY, z, 1f), n, sn, new Vec4(1f, 0f, 0f, 0f), w, joint0, 0u, 0u, 0u),
            new(new Vec4(minX, maxY, z, 1f), n, sn, new Vec4(0f, 0f, 0f, 0f), w, joint0, 0u, 0u, 0u)
        ];
    }

    private static (WalkAvatarVertex[] Verts, uint[] Indices) CreateClosedBox(float x0, float x1, float y0, float y1, float z0, float z1, uint offset = 0u)
    {
        var verts = new List<WalkAvatarVertex>(24);
        var indices = new List<uint>(36);

        void Face(Vec3 n, Vec3 p0, Vec3 p1, Vec3 p2, Vec3 p3)
        {
            uint b = offset + (uint)verts.Count;
            var vn = new Vec4(n, 0f);
            var sn = new Vec4(n, 1f);
            var w = new Vec4(1f, 0f, 0f, 0f);
            verts.Add(new(new Vec4(p0, 1f), vn, sn, new Vec4(0f, 0f, 0f, 0f), w, 0u, 0u, 0u, 0u));
            verts.Add(new(new Vec4(p1, 1f), vn, sn, new Vec4(1f, 0f, 0f, 0f), w, 0u, 0u, 0u, 0u));
            verts.Add(new(new Vec4(p2, 1f), vn, sn, new Vec4(1f, 1f, 0f, 0f), w, 0u, 0u, 0u, 0u));
            verts.Add(new(new Vec4(p3, 1f), vn, sn, new Vec4(0f, 1f, 0f, 0f), w, 0u, 0u, 0u, 0u));
            indices.Add(b);
            indices.Add(b + 2);
            indices.Add(b + 1);
            indices.Add(b);
            indices.Add(b + 3);
            indices.Add(b + 2);
        }

        Face(Vec3.UnitZ, new(x0, y0, z1), new(x1, y0, z1), new(x1, y1, z1), new(x0, y1, z1));
        Face(-Vec3.UnitZ, new(x1, y0, z0), new(x0, y0, z0), new(x0, y1, z0), new(x1, y1, z0));
        Face(Vec3.UnitX, new(x1, y0, z1), new(x1, y0, z0), new(x1, y1, z0), new(x1, y1, z1));
        Face(-Vec3.UnitX, new(x0, y0, z0), new(x0, y0, z1), new(x0, y1, z1), new(x0, y1, z0));
        Face(Vec3.UnitY, new(x0, y1, z1), new(x1, y1, z1), new(x1, y1, z0), new(x0, y1, z0));
        Face(-Vec3.UnitY, new(x0, y0, z0), new(x1, y0, z0), new(x1, y0, z1), new(x0, y0, z1));
        return (verts.ToArray(), indices.ToArray());
    }

    private static void AddHorizontalGroundQuad(D3D11ShaderPreviewRenderer.SceneRenderer renderer, int meshKey, float halfExtent, float y)
    {
        var n = new Vec4(0f, 1f, 0f, 0f);
        var t = new Vec4(1f, 0f, 0f, 1f);
        ShaderPreviewRenderer.Vertex[] verts =
        [
            new() { Position = new Vec4(-halfExtent, y, -halfExtent, 1f), Normal = n, Tangent = t, Uv = new Vec4(0f, 0f, 0f, 0f), Color = Vec4.One },
            new() { Position = new Vec4( halfExtent, y, -halfExtent, 1f), Normal = n, Tangent = t, Uv = new Vec4(1f, 0f, 0f, 0f), Color = Vec4.One },
            new() { Position = new Vec4( halfExtent, y,  halfExtent, 1f), Normal = n, Tangent = t, Uv = new Vec4(1f, 1f, 0f, 0f), Color = Vec4.One },
            new() { Position = new Vec4(-halfExtent, y,  halfExtent, 1f), Normal = n, Tangent = t, Uv = new Vec4(0f, 1f, 0f, 0f), Color = Vec4.One }
        ];
        renderer.AddMesh(meshKey, verts, [0u, 1u, 2u, 0u, 2u, 3u]);
    }

    private static void AddVerticalWallQuad(D3D11ShaderPreviewRenderer.SceneRenderer renderer, int meshKey, float x0, float x1, float y0, float y1, float z)
    {
        var n = new Vec4(0f, 0f, 1f, 0f);
        var t = new Vec4(1f, 0f, 0f, 1f);
        ShaderPreviewRenderer.Vertex[] verts =
        [
            new() { Position = new Vec4(x0, y0, z, 1f), Normal = n, Tangent = t, Uv = new Vec4(0f, 0f, 0f, 0f), Color = Vec4.One },
            new() { Position = new Vec4(x1, y0, z, 1f), Normal = n, Tangent = t, Uv = new Vec4(1f, 0f, 0f, 0f), Color = Vec4.One },
            new() { Position = new Vec4(x1, y1, z, 1f), Normal = n, Tangent = t, Uv = new Vec4(1f, 1f, 0f, 0f), Color = Vec4.One },
            new() { Position = new Vec4(x0, y1, z, 1f), Normal = n, Tangent = t, Uv = new Vec4(0f, 1f, 0f, 0f), Color = Vec4.One }
        ];
        renderer.AddMesh(meshKey, verts, [0u, 2u, 1u, 0u, 3u, 2u]);
    }

    private static (Mat4 View, Mat4 Proj, Vec3 Eye) BuildSceneCamera(Vec3 eyeRh, Vec3 targetRh, float aspect = 1f)
    {
        var viewRh = Mat4.CreateLookAt(eyeRh, targetRh, Vec3.UnitY);
        var projGl = new FreeFlyCameraState { NearPlane = 0.05f, FarPlane = 100f }.ComputeProjectionMatrix(aspect);
        return D3D11ShaderPreviewRenderer.ConvertSceneCamera(viewRh, projGl, eyeRh);
    }

    private static (double R, double G, double B, double Luma) MeasureRegion(byte[] rgba, int w, int h, int x0, int y0, int x1, int y1)
    {
        double sr = 0, sg = 0, sb = 0;
        int cnt = 0;
        for (int y = Math.Clamp(y0, 0, h); y < Math.Clamp(y1, 0, h); y++)
        {
            for (int x = Math.Clamp(x0, 0, w); x < Math.Clamp(x1, 0, w); x++)
            {
                int o = (y * w + x) * 4;
                sr += rgba[o];
                sg += rgba[o + 1];
                sb += rgba[o + 2];
                cnt++;
            }
        }
        if (cnt == 0) return (0, 0, 0, 0);
        double r = sr / cnt;
        double g = sg / cnt;
        double b = sb / cnt;
        return (r, g, b, 0.2126 * r + 0.7152 * g + 0.0722 * b);
    }

    private static int CountDiff(byte[] a, byte[] b, int threshold)
    {
        int cnt = 0;
        for (int i = 0; i + 3 < a.Length; i += 4)
        {
            if (Math.Abs(a[i] - b[i]) > threshold
                || Math.Abs(a[i + 1] - b[i + 1]) > threshold
                || Math.Abs(a[i + 2] - b[i + 2]) > threshold)
            {
                cnt++;
            }
        }
        return cnt;
    }

    private static byte[] PackGlb(object jsonModel, byte[] binChunk)
    {
        byte[] jsonBytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(jsonModel));
        int jsonPad = (4 - (jsonBytes.Length & 3)) & 3;
        int binPad = (4 - (binChunk.Length & 3)) & 3;
        int totalJson = jsonBytes.Length + jsonPad;
        int totalBin = binChunk.Length + binPad;
        int totalLen = 12 + 8 + totalJson + (totalBin > 0 ? 8 + totalBin : 0);

        byte[] glb = new byte[totalLen];
        glb[0] = (byte)'g';
        glb[1] = (byte)'l';
        glb[2] = (byte)'T';
        glb[3] = (byte)'F';
        BinaryPrimitives.WriteUInt32LittleEndian(glb.AsSpan(4, 4), 2u);
        BinaryPrimitives.WriteUInt32LittleEndian(glb.AsSpan(8, 4), (uint)totalLen);

        int offset = 12;
        BinaryPrimitives.WriteUInt32LittleEndian(glb.AsSpan(offset, 4), (uint)totalJson);
        BinaryPrimitives.WriteUInt32LittleEndian(glb.AsSpan(offset + 4, 4), 0x4E4F534Au);
        offset += 8;
        jsonBytes.CopyTo(glb, offset);
        for (int i = 0; i < jsonPad; i++) glb[offset + jsonBytes.Length + i] = (byte)' ';
        offset += totalJson;

        if (totalBin > 0)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(glb.AsSpan(offset, 4), (uint)totalBin);
            BinaryPrimitives.WriteUInt32LittleEndian(glb.AsSpan(offset + 4, 4), 0x004E4942u);
            offset += 8;
            binChunk.CopyTo(glb, offset);
        }
        return glb;
    }

    private static byte[] BuildMultiSkinLargePaletteAndMorphGlb(int totalJoints, bool sparseMorph)
    {
        using var bin = new MemoryStream();
        void Align4()
        {
            while ((bin.Length & 3) != 0) bin.WriteByte(0);
        }
        int WriteBytes(ReadOnlySpan<byte> data)
        {
            Align4();
            int off = (int)bin.Position;
            bin.Write(data);
            return off;
        }
        int WriteFloats(params float[] vals)
        {
            var bytes = new byte[vals.Length * 4];
            for (int i = 0; i < vals.Length; i++)
                BinaryPrimitives.WriteSingleLittleEndian(bytes.AsSpan(i * 4, 4), vals[i]);
            return WriteBytes(bytes);
        }
        int WriteUShorts(params ushort[] vals)
        {
            var bytes = new byte[vals.Length * 2];
            for (int i = 0; i < vals.Length; i++)
                BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(i * 2, 2), vals[i]);
            return WriteBytes(bytes);
        }

        int posOff = WriteFloats(-0.4f, 0.2f, 0f, 0.4f, 0.2f, 0f, 0f, 1.2f, 0f);
        int nrmOff = WriteFloats(0f, 0f, 1f, 0f, 0f, 1f, 0f, 0f, 1f);
        int idxOff = WriteUShorts(0, 1, 2);

        int half = totalJoints / 2;
        byte[] jointsA = new byte[3 * 4];
        byte[] jointsB = new byte[3 * 4];
        jointsA[0] = 1;
        jointsA[4] = 1;
        jointsA[8] = 2;
        jointsB[0] = (byte)Math.Min(255, Math.Max(0, half - 1));
        jointsB[4] = (byte)Math.Min(255, Math.Max(0, half - 1));
        jointsB[8] = (byte)Math.Min(255, Math.Max(0, half - 1));
        int jAOff = WriteBytes(jointsA);
        int jBOff = WriteBytes(jointsB);
        int wOff = WriteFloats(1f, 0f, 0f, 0f, 1f, 0f, 0f, 0f, 1f, 0f, 0f, 0f);

        float[] ibmsA = new float[half * 16];
        for (int i = 0; i < half; i++)
        {
            ibmsA[i * 16 + 0] = 1f;
            ibmsA[i * 16 + 5] = 1f;
            ibmsA[i * 16 + 10] = 1f;
            ibmsA[i * 16 + 15] = 1f;
        }
        int secondCount = totalJoints - half;
        float[] ibmsB = new float[secondCount * 16];
        for (int i = 0; i < secondCount; i++)
        {
            ibmsB[i * 16 + 0] = 1f;
            ibmsB[i * 16 + 5] = 1f;
            ibmsB[i * 16 + 10] = 1f;
            ibmsB[i * 16 + 15] = 1f;
        }
        int ibmAOff = WriteFloats(ibmsA);
        int ibmBOff = WriteFloats(ibmsB);

        var bufferViews = new List<object>
        {
            new { buffer = 0, byteOffset = posOff, byteLength = 36 },
            new { buffer = 0, byteOffset = nrmOff, byteLength = 36 },
            new { buffer = 0, byteOffset = idxOff, byteLength = 6 },
            new { buffer = 0, byteOffset = jAOff, byteLength = 12 },
            new { buffer = 0, byteOffset = jBOff, byteLength = 12 },
            new { buffer = 0, byteOffset = wOff, byteLength = 48 },
            new { buffer = 0, byteOffset = ibmAOff, byteLength = ibmsA.Length * 4 },
            new { buffer = 0, byteOffset = ibmBOff, byteLength = ibmsB.Length * 4 }
        };
        var accessors = new List<object>
        {
            new { bufferView = 0, componentType = 5126, count = 3, type = "VEC3" },
            new { bufferView = 1, componentType = 5126, count = 3, type = "VEC3" },
            new { bufferView = 2, componentType = 5123, count = 3, type = "SCALAR" },
            new { bufferView = 3, componentType = 5121, count = 3, type = "VEC4" },
            new { bufferView = 4, componentType = 5121, count = 3, type = "VEC4" },
            new { bufferView = 5, componentType = 5126, count = 3, type = "VEC4" },
            new { bufferView = 6, componentType = 5126, count = half, type = "MAT4" },
            new { bufferView = 7, componentType = 5126, count = secondCount, type = "MAT4" }
        };

        int morphPosAccIdx;
        if (sparseMorph)
        {
            int spIdxOff = WriteUShorts(2);
            int spValOff = WriteFloats(0f, 0.5f, 0f);
            int spIdxBv = bufferViews.Count;
            bufferViews.Add(new { buffer = 0, byteOffset = spIdxOff, byteLength = 2 });
            int spValBv = bufferViews.Count;
            bufferViews.Add(new { buffer = 0, byteOffset = spValOff, byteLength = 12 });
            morphPosAccIdx = accessors.Count;
            accessors.Add(new
            {
                componentType = 5126,
                count = 3,
                type = "VEC3",
                sparse = new
                {
                    count = 1,
                    indices = new { bufferView = spIdxBv, byteOffset = 0, componentType = 5123 },
                    values = new { bufferView = spValBv, byteOffset = 0 }
                }
            });
        }
        else
        {
            int dOff = WriteFloats(0f, 0f, 0f, 0f, 0f, 0f, 0f, 0.5f, 0f);
            int dBv = bufferViews.Count;
            bufferViews.Add(new { buffer = 0, byteOffset = dOff, byteLength = 36 });
            morphPosAccIdx = accessors.Count;
            accessors.Add(new { bufferView = dBv, componentType = 5126, count = 3, type = "VEC3" });
        }

        var nodes = new List<object>(totalJoints + 2);
        for (int i = 0; i < totalJoints; i++)
        {
            nodes.Add(new { name = $"Bone_{i}" });
        }
        nodes.Add(new { name = "GarmentA", mesh = 0, skin = 0 });
        nodes.Add(new { name = "GarmentB", mesh = 1, skin = 1 });

        var skin0Joints = Enumerable.Range(0, half).ToArray();
        var skin1Joints = Enumerable.Range(half, secondCount).ToArray();

        var gltf = new
        {
            asset = new { version = "2.0" },
            scene = 0,
            scenes = new[] { new { nodes = new[] { 0, totalJoints, totalJoints + 1 } } },
            nodes,
            buffers = new[] { new { byteLength = (int)bin.Length } },
            bufferViews,
            accessors,
            materials = new[]
            {
                new { name = "OpaqueMat", pbrMetallicRoughness = new { baseColorFactor = new[] { 0.8f, 0.2f, 0.2f, 1f }, metallicFactor = 0f, roughnessFactor = 0.5f } }
            },
            meshes = new object[]
            {
                new
                {
                    name = "MeshA",
                    weights = new[] { 0.0f },
                    primitives = new[]
                    {
                        new
                        {
                            attributes = new { POSITION = 0, NORMAL = 1, JOINTS_0 = 3, WEIGHTS_0 = 5 },
                            indices = 2,
                            material = 0,
                            targets = new[] { new { POSITION = morphPosAccIdx } }
                        }
                    }
                },
                new
                {
                    name = "MeshB",
                    primitives = new[]
                    {
                        new
                        {
                            attributes = new { POSITION = 0, NORMAL = 1, JOINTS_0 = 4, WEIGHTS_0 = 5 },
                            indices = 2,
                            material = 0
                        }
                    }
                }
            },
            skins = new object[]
            {
                new { joints = skin0Joints, inverseBindMatrices = 6 },
                new { joints = skin1Joints, inverseBindMatrices = 7 }
            }
        };

        return PackGlb(gltf, bin.ToArray());
    }

    [Fact]
    public void WalkAvatar_HdrLinearSceneIntegration_ParticipatesInFogExposureTonemappingAndSkipPostFx_AcrossBackends()
    {
        const int w = 160;
        const int h = 120;
        var quad = CreateFrontQuad(-0.6f, 0.6f, 0.1f, 1.5f, z: 0f);
        var payload = new Scene3DWalkAvatarGpuPayload(
            GeometryVersion: 1,
            Vertices: quad,
            Batches: [new Scene3DWalkAvatarGpuBatch(0, [0u, 2u, 1u, 0u, 3u, 2u])],
            Materials: [new Scene3DWalkAvatarMaterialData(new Vec4(0.9f, 0.1f, 0.1f, 1f), 0f, 0.5f, WalkCharacterMaterialRegion.Default, 0, 0.5f, true, null, null, null)],
            WorldUnity: Mat4.Identity,
            WorldCenterUnity: new Vec3(0f, 0.8f, 0f),
            WorldBoundsExtentUnity: new Vec3(0.6f, 0.7f, 0.2f),
            ViewDepth: 6f,
            SkinMatrices: null,
            ShadingMode: WalkCharacterShadingMode.Pbr,
            OutlineWidthMeters: 0f,
            HasExplicitLighting: true,
            LightDirUnity: Vec3.Normalize(new Vec3(0f, 0.3f, 0.95f)),
            LightColor: new Vec3(2f, 2f, 2f),
            AmbientSky: new Vec3(0.2f, 0.2f, 0.25f),
            AmbientGround: new Vec3(0.1f, 0.1f, 0.1f));

        var (view, proj, eye) = BuildSceneCamera(new Vec3(0f, 0.8f, 6f), new Vec3(0f, 0.8f, 0f), (float)w / h);
        var fogEnv = new Scene3DEnvironmentInfo
        {
            ActiveRenderPipeline = PlayerRenderPipelineSettings.Universal,
            HasRenderSettings = true,
            FogEnabled = true,
            FogMode = 2,
            FogColor = new Vec3(0.1f, 0.4f, 0.9f),
            FogDensity = 0.25f
        };
        var sun = new Scene3DLightInfo("Sun", LightType.Directional, Vec3.Normalize(new Vec3(0f, -0.4f, -0.9f)), Vec3.One, 2f, 0f, true);
        var fogLighting = Scene3DSceneBuilder.ComputeEffectiveLighting(
            Scene3DSceneBuilder.FinalizeSceneLights([sun], fogEnv), true, fogEnv, new Vec3(0f, 0.8f, 6f));

        var baseHdrp = HdrpVisualReferenceBuilder.BuildReferenceScene(HdrpReferenceSceneKind.Exterior, w, h);
        var exp0Vol = new Scene3DHdrpVolume(true, 0f, 1f, 0f, 0, Exposure: new(Mode: Scene3DHdrpExposureMode.Fixed, FixedExposure: 0f));
        var expBrightVol = new Scene3DHdrpVolume(true, 0f, 1f, 0f, 0, Exposure: new(Mode: Scene3DHdrpExposureMode.Fixed, FixedExposure: -2f));
        var hdrpLighting0 = baseHdrp.EffectiveLighting with
        {
            Environment = new Scene3DEnvironmentInfo
            {
                ActiveRenderPipeline = PlayerRenderPipelineSettings.HighDefinition,
                HdrpSettings = baseHdrp.EffectiveLighting.Environment!.HdrpSettings,
                HdrpVolumes = new Scene3DHdrpVolumeStack(exp0Vol, [])
            }
        };
        var hdrpLightingBright = baseHdrp.EffectiveLighting with
        {
            Environment = new Scene3DEnvironmentInfo
            {
                ActiveRenderPipeline = PlayerRenderPipelineSettings.HighDefinition,
                HdrpSettings = baseHdrp.EffectiveLighting.Environment!.HdrpSettings,
                HdrpVolumes = new Scene3DHdrpVolumeStack(expBrightVol, [])
            }
        };

        var opts = Scene3DShaderRenderOptions.UnifiedDefault with { EnableShadows = false, EnableSkybox = false, EnableFog = true };

        foreach (var backend in GetRequiredBackends())
        {
            using var device = CreateDevice(backend);
            using var renderer = new D3D11ShaderPreviewRenderer.SceneRenderer(device);
            renderer.SetWalkAvatar(payload);

            var noFogPx = renderer.Render([], view, proj, eye, w, h, 0f, CancellationToken.None, opts with { EnableFog = false }, fogLighting, 0.05f, 100f).RgbaPixels;
            var fogPx = renderer.Render([], view, proj, eye, w, h, 0.016f, CancellationToken.None, opts, fogLighting, 0.05f, 100f).RgbaPixels;
            var cNoFog = MeasureRegion(noFogPx, w, h, 70, 50, 90, 70);
            var cFog = MeasureRegion(fogPx, w, h, 70, 50, 90, 70);
            Assert.True(cFog.B > cNoFog.B + 15.0, $"{backend.Kind}: blue linear fog must tint avatar ({cNoFog.B:F1} -> {cFog.B:F1}).");

            var exp0Px = renderer.Render([], view, proj, eye, w, h, 0.032f, CancellationToken.None, opts with { EnableFog = false }, hdrpLighting0, 0.05f, 100f).RgbaPixels;
            var expBrightPx = renderer.Render([], view, proj, eye, w, h, 0.048f, CancellationToken.None, opts with { EnableFog = false }, hdrpLightingBright, 0.05f, 100f).RgbaPixels;
            var cExp0 = MeasureRegion(exp0Px, w, h, 70, 50, 90, 70);
            var cExpBright = MeasureRegion(expBrightPx, w, h, 70, 50, 90, 70);
            Assert.True(cExpBright.Luma > cExp0.Luma + 10.0, $"{backend.Kind}: HDRP exposure must affect avatar luminance ({cExp0.Luma:F1} -> {cExpBright.Luma:F1}).");

            renderer.ClearWalkAvatar();
            var emptySkip = renderer.Render([], view, proj, eye, w, h, 0.064f, CancellationToken.None, opts with { SkipPostProcessing = true, EnableFog = false }, fogLighting, 0.05f, 100f).RgbaPixels;
            renderer.SetWalkAvatar(payload);
            var avatarSkip = renderer.Render([], view, proj, eye, w, h, 0.080f, CancellationToken.None, opts with { SkipPostProcessing = true, EnableFog = false }, fogLighting, 0.05f, 100f).RgbaPixels;
            Assert.True(CountDiff(emptySkip, avatarSkip, threshold: 4) > 200, $"{backend.Kind}: avatar must still render when SkipPostProcessing=true.");

            renderer.ClearWalkAvatar();
            var emptyDiag = renderer.Render([], view, proj, eye, w, h, 0.090f, CancellationToken.None,
                opts with { DiagnosticMode = Scene3DDiagnosticBufferMode.PrePostProcessing, CapturePrePostProcessingHdr = true, EnableFog = false },
                fogLighting, 0.05f, 100f);
            renderer.SetWalkAvatar(payload);
            var diagFrame = renderer.Render([], view, proj, eye, w, h, 0.096f, CancellationToken.None,
                opts with { DiagnosticMode = Scene3DDiagnosticBufferMode.PrePostProcessing, CapturePrePostProcessingHdr = true, EnableFog = false },
                fogLighting, 0.05f, 100f);
            Assert.NotNull(emptyDiag.PrePostProcessingHdrRgba);
            Assert.NotNull(diagFrame.PrePostProcessingHdrRgba);
            int centerIdx = ((h / 2) * w + (w / 2)) * 4;
            float emptyCenterR = (float)emptyDiag.PrePostProcessingHdrRgba![centerIdx];
            float avatarCenterR = (float)diagFrame.PrePostProcessingHdrRgba![centerIdx];
            Assert.True(float.IsFinite(avatarCenterR) && MathF.Abs(avatarCenterR - emptyCenterR) > 0.02f,
                $"{backend.Kind}: PrePostProcessingHdrRgba must contain linear avatar radiance delta (emptyCenterR={emptyCenterR:F3}, avatarCenterR={avatarCenterR:F3}).");
            Assert.True(CountDiff(emptySkip, diagFrame.RgbaPixels, threshold: 4) > 200, $"{backend.Kind}: avatar must remain present in diagnostic buffer.");

            _output.WriteLine($"{backend.Kind}: WalkAvatar HDR fog/exposure/SkipPostProcessing/diagnostics verified.");
        }
    }

    [Fact]
    public void WalkAvatar_ShadowsHardSpotlightsLinearColorBakedCullingAndMoreThanFourLocalLights_AcrossBackends()
    {
        var samplePos = new Vec3(0f, 1f, 0f);
        var bakedLight = new Scene3DLightInfo(
            "BakedOnly",
            LightType.Point,
            new Vec3(0f, 1f, 0.5f),
            new Vec3(1f, 1f, 1f),
            10f,
            5f,
            true,
            Lightmapping: LightBakingOutput.Baked,
            BakingOutputLightmapType: LightBakingOutput.Baked,
            IsBaked: true);
        var hardSpotIn = new Scene3DLightInfo(
            "HardSpotIn",
            LightType.Spot,
            new Vec3(0f, 1f, 1f),
            new Vec3(0.5f, 0.8f, 0.2f),
            4f,
            6f,
            true,
            DirectionRH: new Vec3(0f, 0f, -1f),
            SpotAngle: 60f,
            InnerSpotAngle: 60f);
        var hardSpotOut = hardSpotIn with { Name = "HardSpotOut", DirectionRH = new Vec3(0f, 0f, 1f) };

        var manyLights = new List<Scene3DLightInfo> { bakedLight, hardSpotIn, hardSpotOut };
        for (int i = 0; i < 8; i++)
        {
            manyLights.Add(new Scene3DLightInfo(
                $"Pt{i}",
                LightType.Point,
                new Vec3(MathF.Cos(i * 0.7f) * 0.8f, 1f, 0.7f),
                new Vec3(i == 7 ? 1f : 0.1f, i == 7 ? 0.1f : 0.2f, 0.1f),
                i == 7 ? 6f : 0.5f,
                5f,
                true));
        }

        var collected = new List<Scene3DWalkAvatarLocalLight>();
        int count = WalkLighting.CollectWalkCharacterLocalLights(manyLights, samplePos, collected);
        Assert.Equal(9, count); // bakedLight + hardSpotOut excluded; hardSpotIn + 8 point lights kept (>4!)
        Assert.Contains(collected, static l => l.Kind == LightType.Spot && l.InvCosRange == 0f);
        Assert.Equal(hardSpotIn.EffectiveColorLinear * hardSpotIn.Intensity, collected[0].Color);

        const int w = 160;
        const int h = 160;
        var quad = CreateFrontQuad(-0.6f, 0.6f, 0.2f, 1.4f, z: 0f);
        var whiteMat = new Scene3DWalkAvatarMaterialData(Vec4.One, 0f, 0.5f, WalkCharacterMaterialRegion.Default, 0, 0.5f, true, null, null, null);
        var baseAvatar = new Scene3DWalkAvatarGpuPayload(
            GeometryVersion: 2,
            Vertices: quad,
            Batches: [new Scene3DWalkAvatarGpuBatch(0, [0u, 2u, 1u, 0u, 3u, 2u])],
            Materials: [whiteMat],
            WorldUnity: Mat4.Identity,
            WorldCenterUnity: new Vec3(0f, 0.8f, 0f),
            WorldBoundsExtentUnity: new Vec3(0.6f, 0.6f, 0.1f),
            ViewDepth: 2.5f,
            SkinMatrices: null,
            ShadingMode: WalkCharacterShadingMode.Pbr,
            OutlineWidthMeters: 0f,
            HasExplicitLighting: true,
            LightDirUnity: Vec3.Normalize(new Vec3(0f, 0f, -1f)),
            LightColor: Vec3.Zero,
            AmbientSky: Vec3.Zero,
            AmbientGround: Vec3.Zero,
            LocalLights: collected.ToArray(),
            LocalLightCount: collected.Count);
        var noLightsAvatar = baseAvatar with { LocalLights = null, LocalLightCount = 0 };
        var spotOnlyAvatar = baseAvatar with
        {
            LocalLights = [collected[0]],
            LocalLightCount = 1
        };

        var (view, proj, eye) = BuildSceneCamera(new Vec3(0f, 0.8f, 2.5f), new Vec3(0f, 0.8f, 0f));
        var opts = Scene3DShaderRenderOptions.UnifiedDefault with { EnableShadows = true, EnableSkybox = false, EnableFog = false };
        var (shView, shProj, shEye) = BuildSceneCamera(new Vec3(0f, 1.8f, 3.2f), new Vec3(0f, 0.5f, 0.4f));
        var sun = new Scene3DLightInfo("Sun", LightType.Directional, Vec3.Normalize(new Vec3(0.2f, -0.65f, 0.72f)), Vec3.One, 2f, 0f, true, ShadowType: 2, ShadowStrength: 1f);
        var hdrpSun = sun with { DirectionOrPositionRH = Vec3.Normalize(new Vec3(0.2f, -0.55f, -0.8f)) };
        var urpEnv = new Scene3DEnvironmentInfo { ActiveRenderPipeline = PlayerRenderPipelineSettings.Universal };
        var hdrpEnv = new Scene3DEnvironmentInfo { ActiveRenderPipeline = PlayerRenderPipelineSettings.HighDefinition };
        var urpLighting = Scene3DSceneBuilder.ComputeEffectiveLighting(Scene3DSceneBuilder.FinalizeSceneLights([sun], urpEnv), true, urpEnv, shEye);
        var hdrpLighting = Scene3DSceneBuilder.ComputeEffectiveLighting(Scene3DSceneBuilder.FinalizeSceneLights([hdrpSun], hdrpEnv), true, hdrpEnv, eye);

        var groundDraw = new Scene3DShaderDraw(0, -1, 1, Mat4.Identity, 2.5f, IsFallbackPbr: true, CastShadows: 0, ReceiveShadows: 1, WorldCenterUnity: Vec3.Zero, WorldBoundsExtentUnity: new Vec3(4f, 0.1f, 4f));
        var blockerDraw = new Scene3DShaderDraw(
            1, -1, 1,
            Mat4.CreateScale(0.2f, 1f, 0.2f) * Mat4.CreateTranslation(0.32f, 1.68f, 1.28f),
            1.3f, IsFallbackPbr: true, CastShadows: 1, ReceiveShadows: 0,
            WorldCenterUnity: new Vec3(0.32f, 1.68f, 1.28f),
            WorldBoundsExtentUnity: new Vec3(0.8f, 0.1f, 0.8f));

        foreach (var backend in GetRequiredBackends())
        {
            using var device = CreateDevice(backend);
            using var renderer = new D3D11ShaderPreviewRenderer.SceneRenderer(device);
            AddHorizontalGroundQuad(renderer, meshKey: 1, halfExtent: 4f, y: 0f);
            renderer.SetFallbackMaterial(-1, new FallbackPbrMaterialData(new Vec4(0.7f, 0.7f, 0.7f, 1f), Vec4.Zero, new Vec4(1f, 1f, 0f, 0f), 0f, 0.2f, IsDoubleSided: true));

            renderer.SetWalkAvatar(noLightsAvatar);
            var darkPx = renderer.Render([groundDraw], view, proj, eye, w, h, 0f, CancellationToken.None, opts with { EnableShadows = false }, null, 0.05f, 100f).RgbaPixels;
            renderer.SetWalkAvatar(spotOnlyAvatar);
            var spotPx = renderer.Render([groundDraw], view, proj, eye, w, h, 0.016f, CancellationToken.None, opts with { EnableShadows = false }, null, 0.05f, 100f).RgbaPixels;
            renderer.SetWalkAvatar(baseAvatar);
            var multiPx = renderer.Render([groundDraw], view, proj, eye, w, h, 0.032f, CancellationToken.None, opts with { EnableShadows = false }, null, 0.05f, 100f).RgbaPixels;

            Assert.True(MeasureRegion(spotPx, w, h, 55, 55, 105, 105).Luma > MeasureRegion(darkPx, w, h, 55, 55, 105, 105).Luma + 20.0,
                $"{backend.Kind}: hard-edged spotlight must illuminate avatar.");
            Assert.True(MeasureRegion(multiPx, w, h, 55, 55, 105, 105).R > MeasureRegion(spotPx, w, h, 55, 55, 105, 105).R + 20.0,
                $"{backend.Kind}: light index >= 4 (red point light) must illuminate avatar without 4-light cap.");

            // Directional shadow casting under both URP and HDRP cascade paths, comparing shadows ON vs OFF
            // with the avatar present in BOTH frames so only cast/received shadow pixels contribute.
            var shadowAvatar = baseAvatar with { HasExplicitLighting = false, LocalLights = null, LocalLightCount = 0 };
            renderer.SetWalkAvatar(shadowAvatar);
            var urpNoShadow = renderer.Render([groundDraw], shView, shProj, shEye, w, h, 0.048f, CancellationToken.None, opts with { EnableShadows = false }, urpLighting, 0.05f, 100f).RgbaPixels;
            var urpWithShadow = renderer.Render([groundDraw], shView, shProj, shEye, w, h, 0.064f, CancellationToken.None, opts with { EnableShadows = true }, urpLighting, 0.05f, 100f).RgbaPixels;
            int urpDirShadowDraws = renderer.LastFrameDirShadowDrawCount;
            var hdrpNoShadow = renderer.Render([groundDraw, blockerDraw], view, proj, eye, w, h, 0.080f, CancellationToken.None, opts with { EnableShadows = false }, hdrpLighting, 0.05f, 100f).RgbaPixels;
            var hdrpWithShadow = renderer.Render([groundDraw, blockerDraw], view, proj, eye, w, h, 0.096f, CancellationToken.None, opts with { EnableShadows = true }, hdrpLighting, 0.05f, 100f).RgbaPixels;
            int hdrpShadowDraws = renderer.LastFrameHdrpShadowDrawCount;

            int urpDiff = CountDiff(urpNoShadow, urpWithShadow, threshold: 4);
            int hdrpDiff = CountDiff(hdrpNoShadow, hdrpWithShadow, threshold: 4);
            Assert.True(urpDiff > 100,
                $"{backend.Kind}: URP shadow ON vs OFF with avatar present must produce real shadow pixels (diff={urpDiff}, dirShadowDraws={urpDirShadowDraws}).");
            Assert.True(hdrpShadowDraws >= 1,
                $"{backend.Kind}: HDRP cascade shadow pass must draw avatar and blocker casters (hdrpShadowDraws={hdrpShadowDraws}).");
            Assert.True(hdrpDiff > 100,
                $"{backend.Kind}: HDRP shadow ON vs OFF with avatar and blocker must produce real shadow pixels (diff={hdrpDiff}, hdrpShadowDraws={hdrpShadowDraws}).");

            double urpMeanNoSh = MeasureRegion(urpNoShadow, w, h, 0, 90, w, 155).Luma;
            double urpMeanSh = MeasureRegion(urpWithShadow, w, h, 0, 90, w, 155).Luma;
            double hdrpMeanNoSh = MeasureRegion(hdrpNoShadow, w, h, 60, 55, 100, 105).Luma;
            double hdrpMeanSh = MeasureRegion(hdrpWithShadow, w, h, 60, 55, 100, 105).Luma;
            Assert.True(urpMeanSh < urpMeanNoSh, $"{backend.Kind}: URP ground shadow must darken ground ({urpMeanNoSh:F2} -> {urpMeanSh:F2}).");
            Assert.True(hdrpMeanSh < hdrpMeanNoSh, $"{backend.Kind}: HDRP cascade shadow must darken avatar ({hdrpMeanNoSh:F2} -> {hdrpMeanSh:F2}).");

            _output.WriteLine($"{backend.Kind}: WalkAvatar shadows (URP/HDRP), hard spotlight, and >4 local lights verified.");
        }
    }

    [Fact]
    public void WalkAvatar_MultiSkinLargePaletteMorphsAlphaModesOutlineMirroredWindingAndOcclusion_AcrossBackends()
    {
        foreach (bool sparse in new[] { false, true })
        {
            byte[] glb = BuildMultiSkinLargePaletteAndMorphGlb(totalJoints: 160, sparseMorph: sparse);
            using var ms = new MemoryStream(glb);
            using var asset = Scene3DWalkCharacterAsset.LoadFromGlbStream(ms, $"multi_skin_{sparse}.glb");
            Assert.True(asset.IsSkinned);
            Assert.Equal(2, asset.SkinCount);
            Assert.Equal(160, asset.JointCount);
            Assert.True(asset.HasMorphTargets);
            Assert.Single(asset.MorphTargets);

            var pos = new Vec3[asset.VertexCount];
            var nrm = new Vec3[asset.VertexCount];
            var snrm = new Vec3[asset.VertexCount];
            asset.ApplyMorphWeightsToPositionsAndNormals([0f], pos, nrm, snrm);
            float basePeakY = pos[2].Y;
            asset.ApplyMorphWeightsToPositionsAndNormals([1f], pos, nrm, snrm);
            Assert.InRange(pos[2].Y - basePeakY, 0.45f, 0.55f);
        }

        const int w = 160;
        const int h = 160;
        var (view, proj, eye) = BuildSceneCamera(new Vec3(0f, 0.8f, 2.8f), new Vec3(0f, 0.8f, 0f));
        var opts = Scene3DShaderRenderOptions.UnifiedDefault with { EnableShadows = false, EnableSkybox = false, EnableFog = false, EnableGpuOcclusionCulling = true };

        // Joint > 128 dynamic palette test + alpha-blend back-to-front + alpha-clip + mirrored transform + wall occlusion.
        var bigSkinRest = new Mat4[160];
        var bigSkinMove = new Mat4[160];
        Array.Fill(bigSkinRest, Mat4.Identity);
        Array.Fill(bigSkinMove, Mat4.Identity);
        bigSkinMove[145] = Mat4.CreateTranslation(0.6f, 0f, 0f);

        var (boxVerts, boxIdx) = CreateClosedBox(-0.4f, 0.4f, 0.3f, 1.3f, -0.2f, 0.2f);
        for (int i = 0; i < boxVerts.Length; i++)
        {
            boxVerts[i] = boxVerts[i] with { BlendIndex0 = 145u };
        }
        var opaqueRed = new Scene3DWalkAvatarMaterialData(new Vec4(0.95f, 0.1f, 0.1f, 1f), 0f, 0.4f, WalkCharacterMaterialRegion.Default, 0, 0.5f, false, null, null, null);
        var backBlue = new Scene3DWalkAvatarMaterialData(new Vec4(0.1f, 0.1f, 0.95f, 0.6f), 0f, 0.4f, WalkCharacterMaterialRegion.Default, 2, 0.5f, true, null, null, null);
        var frontGreen = new Scene3DWalkAvatarMaterialData(new Vec4(0.1f, 0.95f, 0.1f, 0.6f), 0f, 0.4f, WalkCharacterMaterialRegion.Default, 2, 0.5f, true, null, null, null);
        byte[] clipPixels = new byte[8 * 8 * 4];
        for (int row = 0; row < 8; row++)
        {
            byte alpha = row < 4 ? (byte)0 : (byte)255;
            for (int col = 0; col < 8; col++)
            {
                int o = (row * 8 + col) * 4;
                clipPixels[o] = 255;
                clipPixels[o + 1] = 255;
                clipPixels[o + 2] = 255;
                clipPixels[o + 3] = alpha;
            }
        }
        var clipTex = new ShaderPreviewTexture(8, 8, 1, PreviewTextureFormat.Rgba8Unorm, 4, false,
            clipPixels, 0, 1, 1, 0f, Srgb: true);
        var clipMat = new Scene3DWalkAvatarMaterialData(new Vec4(0.95f, 0.1f, 0.1f, 1f), 0f, 0.4f, WalkCharacterMaterialRegion.Default, 1, 0.5f, true, clipTex, null, null);

        var layeredVerts = CreateFrontQuad(-0.5f, 0.5f, 0.3f, 1.3f, z: -0.2f)
            .Concat(CreateFrontQuad(-0.5f, 0.5f, 0.3f, 1.3f, z: 0.2f))
            .ToArray();
        var clipQuad = CreateFrontQuad(-0.5f, 0.5f, 0.3f, 1.3f, z: 0f);

        var palettePayload = new Scene3DWalkAvatarGpuPayload(
            GeometryVersion: 10, Vertices: boxVerts, Batches: [new Scene3DWalkAvatarGpuBatch(0, boxIdx)], Materials: [opaqueRed],
            WorldUnity: Mat4.Identity, WorldCenterUnity: new Vec3(0f, 0.8f, 0f), WorldBoundsExtentUnity: new Vec3(0.5f, 0.5f, 0.3f),
            ViewDepth: 2.8f, SkinMatrices: bigSkinRest, ShadingMode: WalkCharacterShadingMode.Toon, OutlineWidthMeters: 0.008f, SkinPoseHash: 1,
            HasExplicitLighting: true, LightDirUnity: Vec3.Normalize(new Vec3(0.1f, 0.3f, 0.95f)),
            LightColor: new Vec3(1.5f, 1.5f, 1.5f), AmbientSky: new Vec3(0.4f, 0.4f, 0.45f), AmbientGround: new Vec3(0.2f, 0.2f, 0.2f));
        var movedPalettePayload = palettePayload with { SkinMatrices = bigSkinMove, SkinPoseHash = 2 };
        var mirroredPayload = palettePayload with { WorldUnity = Mat4.CreateScale(-1f, 1f, 1f), OutlineWidthMeters = 0.008f };
        var mirroredNoOutline = mirroredPayload with { OutlineWidthMeters = 0f };
        var layeredPayload = palettePayload with
        {
            GeometryVersion = 11,
            Vertices = layeredVerts,
            Batches =
            [
                new Scene3DWalkAvatarGpuBatch(0, [0u, 2u, 1u, 0u, 3u, 2u], new Vec3(0f, 0.8f, -0.2f)),
                new Scene3DWalkAvatarGpuBatch(1, [4u, 6u, 5u, 4u, 7u, 6u], new Vec3(0f, 0.8f, 0.2f))
            ],
            Materials = [backBlue, frontGreen],
            SkinMatrices = null,
            OutlineWidthMeters = 0f
        };
        var clipPayload = palettePayload with
        {
            GeometryVersion = 12,
            Vertices = clipQuad,
            Batches = [new Scene3DWalkAvatarGpuBatch(0, [0u, 2u, 1u, 0u, 3u, 2u])],
            Materials = [clipMat],
            SkinMatrices = null,
            OutlineWidthMeters = 0f
        };

        var wallDraw = new Scene3DShaderDraw(0, -1, 2, Mat4.Identity, 1.5f, IsFallbackPbr: true, CastShadows: 0, ReceiveShadows: 0, WorldCenterUnity: new Vec3(0.45f, 0.8f, 1.2f), WorldBoundsExtentUnity: new Vec3(0.45f, 0.8f, 0.05f));

        foreach (var backend in GetRequiredBackends())
        {
            using var device = CreateDevice(backend);
            using var renderer = new D3D11ShaderPreviewRenderer.SceneRenderer(device);
            AddVerticalWallQuad(renderer, meshKey: 2, 0.0f, 0.9f, 0f, 1.6f, z: 1.2f);
            renderer.SetFallbackMaterial(-1, new FallbackPbrMaterialData(new Vec4(0.2f, 0.2f, 0.2f, 1f), Vec4.Zero, new Vec4(1f, 1f, 0f, 0f), 0f, 0.2f, IsDoubleSided: true));

            renderer.SetWalkAvatar(palettePayload);
            var restPx = renderer.Render([], view, proj, eye, w, h, 0f, CancellationToken.None, opts, null, 0.05f, 100f).RgbaPixels;
            renderer.SetWalkAvatar(movedPalettePayload);
            var movedPx = renderer.Render([], view, proj, eye, w, h, 0.016f, CancellationToken.None, opts, null, 0.05f, 100f).RgbaPixels;
            Assert.True(CountDiff(restPx, movedPx, threshold: 4) > 500, $"{backend.Kind}: joint 145 (>128) must move rendered avatar pixels.");

            renderer.SetWalkAvatar(mirroredNoOutline);
            var mirNoOutPx = renderer.Render([], view, proj, eye, w, h, 0.032f, CancellationToken.None, opts, null, 0.05f, 100f).RgbaPixels;
            renderer.SetWalkAvatar(mirroredPayload);
            var mirOutPx = renderer.Render([], view, proj, eye, w, h, 0.048f, CancellationToken.None, opts, null, 0.05f, 100f).RgbaPixels;
            Assert.True(CountDiff(mirNoOutPx, mirOutPx, threshold: 4) > 10, $"{backend.Kind}: mirrored transform (det < 0) must still render outline cleanly.");
            Assert.True(MeasureRegion(mirOutPx, w, h, 65, 65, 95, 95).R > 120.0, $"{backend.Kind}: mirrored avatar must stay front-lit without inside-out winding.");

            renderer.SetWalkAvatar(layeredPayload);
            var layeredPx = renderer.Render([], view, proj, eye, w, h, 0.064f, CancellationToken.None, opts, null, 0.05f, 100f).RgbaPixels;
            var centerLayered = MeasureRegion(layeredPx, w, h, 70, 70, 90, 90);
            Assert.True(centerLayered.G > centerLayered.B, $"{backend.Kind}: front green alpha-blend garment must blend over back blue garment ({centerLayered}).");

            renderer.ClearWalkAvatar();
            var emptyClipPx = renderer.Render([], view, proj, eye, w, h, 0.080f, CancellationToken.None, opts, null, 0.05f, 100f).RgbaPixels;
            renderer.SetWalkAvatar(clipPayload);
            var clipPx = renderer.Render([], view, proj, eye, w, h, 0.096f, CancellationToken.None, opts, null, 0.05f, 100f).RgbaPixels;
            var emptyTop = MeasureRegion(emptyClipPx, w, h, 70, 56, 90, 68);
            var emptyBot = MeasureRegion(emptyClipPx, w, h, 70, 92, 90, 104);
            var topClip = MeasureRegion(clipPx, w, h, 70, 56, 90, 68);
            var botClip = MeasureRegion(clipPx, w, h, 70, 92, 90, 104);
            Assert.True(
                Math.Abs(topClip.R - emptyTop.R) < 2.0
                && Math.Abs(topClip.G - emptyTop.G) < 2.0
                && Math.Abs(topClip.B - emptyTop.B) < 2.0,
                $"{backend.Kind}: alpha-clip must discard transparent texels to background (emptyTop=({emptyTop.R:F2},{emptyTop.G:F2},{emptyTop.B:F2}), topClip=({topClip.R:F2},{topClip.G:F2},{topClip.B:F2})).");
            Assert.True(
                botClip.R > emptyBot.R + 40.0,
                $"{backend.Kind}: alpha-clip must preserve opaque lit avatar texels (emptyBot.R={emptyBot.R:F2}, botClip.R={botClip.R:F2}).");

            // Depth occlusion by scene wall + non-culling of unoccluded half.
            renderer.SetWalkAvatar(palettePayload);
            var occludedPx = renderer.Render([wallDraw], view, proj, eye, w, h, 0.112f, CancellationToken.None, opts, null, 0.05f, 100f).RgbaPixels;
            var unoccluded = MeasureRegion(occludedPx, w, h, 84, 65, 97, 95);
            var occluded = MeasureRegion(occludedPx, w, h, 63, 65, 76, 95);
            Assert.True(unoccluded.R - unoccluded.G > 60.0,
                $"{backend.Kind}: unoccluded avatar half must remain visible under GPU occlusion (RGB=({unoccluded.R:F2},{unoccluded.G:F2},{unoccluded.B:F2})).");
            Assert.True(Math.Abs(occluded.R - occluded.G) < 15.0,
                $"{backend.Kind}: closer neutral wall must depth-occlude red avatar behind it (RGB=({occluded.R:F2},{occluded.G:F2},{occluded.B:F2})).");

            _output.WriteLine($"{backend.Kind}: multi-skin, >128 joints, alpha-blend/clip, mirrored outline, and depth occlusion verified.");
        }
    }

    [Fact]
    public void WalkAvatar_FootIkGroundContactAndFullToeChainPropagation_MatchesRealAsset()
    {
        string? glbPath = Scene3DWalkCharacterAsset.TryResolveDefaultAssetPath();
        Assert.False(string.IsNullOrWhiteSpace(glbPath), "WalkAvatar.glb must exist in Assets.");
        using var asset = Scene3DWalkCharacterAsset.LoadFromGlbFile(glbPath!);
        var rig = asset.HumanoidRig;
        Assert.True(rig.HasValidLegs && rig.LeftToeJoint >= 0 && rig.RightToeJoint >= 0);

        using var stepBuilder = new Scene3DColliderIndexBuilder(4);
        stepBuilder.AddBoxCollider(new Vec3(-5f, -0.5f, 0f), new Vec3(5f, 0.5f, 5f), Mat4.Identity, 0, true, false, 0);
        stepBuilder.AddBoxCollider(new Vec3(5f, 0.11f - 0.5f, 0f), new Vec3(5f, 0.5f + 0.11f, 5f), Mat4.Identity, 0, true, false, 1);
        using var stepIndex = stepBuilder.Build();

        var animator = new Scene3DWalkCharacterAnimator(asset) { EnableFootIk = true };
        var motion = new WalkCharacterMotionInput(0f, 0f, true, false, false, false, false, false, 0.5735f, Mat4.Identity);
        for (int i = 0; i < 45; i++)
        {
            animator.Update(1f / 60f, in motion, stepIndex, ColliderQueryFilter.SolidWalkDefault);
        }

        var wm = animator.WorldMatrices;
        float leftToeY = wm[rig.LeftToeJoint].Translation.Y;
        float rightToeY = wm[rig.RightToeJoint].Translation.Y;
        Assert.True(leftToeY - rightToeY > 0.15f, $"Expected left toe bone chain lifted onto raised step: L={leftToeY:F3}, R={rightToeY:F3}.");

        float leftFootToToe = Vec3.Distance(wm[rig.LeftFootJoint].Translation, wm[rig.LeftToeJoint].Translation);
        float rightFootToToe = Vec3.Distance(wm[rig.RightFootJoint].Translation, wm[rig.RightToeJoint].Translation);
        Assert.InRange(MathF.Abs(leftFootToToe - rightFootToToe), 0f, 0.03f);

        GC.Collect(0, GCCollectionMode.Forced, blocking: true);
        long alloc0 = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 120; i++)
        {
            animator.Update(1f / 60f, in motion, stepIndex, ColliderQueryFilter.SolidWalkDefault);
        }
        Assert.Equal(0L, GC.GetAllocatedBytesForCurrentThread() - alloc0);
    }

    [Fact]
    public void WalkAvatar_MotionVectorsUseUnjitteredVpAndResetOnCutResizeAndSceneSwap_AcrossBackends()
    {
        const int w = 128;
        const int h = 128;
        var baseScene = HdrpVisualReferenceBuilder.BuildReferenceScene(HdrpReferenceSceneKind.Exterior, w, h);
        var hdrpEnv = new Scene3DEnvironmentInfo
        {
            ActiveRenderPipeline = PlayerRenderPipelineSettings.HighDefinition,
            HdrpSettings = baseScene.EffectiveLighting.Environment!.HdrpSettings
        };
        var lighting = baseScene.EffectiveLighting with { Environment = hdrpEnv };
        var (view, proj, eye) = BuildSceneCamera(new Vec3(0f, 0.8f, 3f), new Vec3(0f, 0.8f, 0f));
        var opts = Scene3DShaderRenderOptions.UnifiedDefault with { EnableShadows = false, EnableSkybox = false, EnableFog = false };

        var skinA = new Mat4[4];
        var skinB = new Mat4[4];
        Array.Fill(skinA, Mat4.Identity);
        Array.Fill(skinB, Mat4.Identity);
        skinB[1] = Mat4.CreateTranslation(0.15f, 0f, 0f);

        var quad = CreateFrontQuad(-0.4f, 0.4f, 0.3f, 1.3f, z: 0f, joint0: 1u);
        var whiteMat = new Scene3DWalkAvatarMaterialData(Vec4.One, 0f, 0.5f, WalkCharacterMaterialRegion.Default, 0, 0.5f, true, null, null, null);
        var payloadA = new Scene3DWalkAvatarGpuPayload(
            GeometryVersion: 77, Vertices: quad, Batches: [new Scene3DWalkAvatarGpuBatch(0, [0u, 2u, 1u, 0u, 3u, 2u])],
            Materials: [whiteMat], WorldUnity: Mat4.Identity, WorldCenterUnity: new Vec3(0f, 0.8f, 0f),
            WorldBoundsExtentUnity: new Vec3(0.4f, 0.5f, 0.1f), ViewDepth: 3f, SkinMatrices: skinA, SkinPoseHash: 1);
        var payloadB = payloadA with { SkinMatrices = skinB, SkinPoseHash = 2 };

        foreach (var backend in GetRequiredBackends())
        {
            using (var device = CreateDevice(backend))
            using (device.EnterContextScope())
            {
                var rt = device.CreateTexture(new PreviewTextureDesc(w, h, PreviewTextureFormat.Rgba16Float,
                    PreviewTextureUsage.RenderTarget | PreviewTextureUsage.CopySource));
                var whiteTex = device.CreateTexture(
                    new PreviewTextureDesc(1, 1, PreviewTextureFormat.Rgba8Unorm, PreviewTextureUsage.ShaderResource),
                    [255, 255, 255, 255],
                    [new PreviewTextureSubresource(0, 4, 4, 4)]);
                var wrapSamp = device.CreateSampler(new PreviewSamplerDesc(FilterMode: 1, WrapMode: 0));
                var vb = device.CreateBuffer<WalkAvatarVertex>(quad, PreviewBufferKind.Vertex);
                uint[] quadIdx = [0u, 2u, 1u, 0u, 3u, 2u];
                var ib = device.CreateBuffer<uint>(quadIdx, PreviewBufferKind.Index);
                var frameCb = device.CreateBuffer<WalkAvatarFrameCb>([default], PreviewBufferKind.Constant, mutable: true);
                var objCb = device.CreateBuffer<WalkAvatarObjectCb>([default], PreviewBufferKind.Constant, mutable: true);
                var matCb = device.CreateBuffer<WalkAvatarMaterialCb>([new WalkAvatarMaterialCb
                {
                    BaseColorFactor = Vec4.One,
                    MaterialParams = new Vec4(0f, 0.5f, 0.5f, 0f),
                    MaterialFlags = Vec4.Zero
                }], PreviewBufferKind.Constant, mutable: false);
                var skinCurrSb = device.CreateBuffer<Mat4>(skinA, PreviewBufferKind.StructuredShaderResource, mutable: true, structured: true);
                var skinPrevSb = device.CreateBuffer<Mat4>(skinA, PreviewBufferKind.StructuredShaderResource, mutable: true, structured: true);
                var motionPipe = device.CreateGraphicsPipeline(new PreviewGraphicsPipelineDesc(
                    Vertex: WalkAvatarBuiltinShaders.CreateStage(WalkAvatarBuiltinShaders.WalkAvatarMotionVs),
                    Fragment: WalkAvatarBuiltinShaders.CreateStage(WalkAvatarBuiltinShaders.WalkAvatarMotionPs),
                    State: new ShaderPreviewState
                    {
                        Cull = ShaderPreviewCull.Off,
                        ZTest = ShaderPreviewDepth.Always,
                        ZWrite = false,
                        Blend = false
                    },
                    VertexAttributes: WalkAvatarBuiltinShaders.VertexAttributes,
                    VertexStride: WalkAvatarBuiltinShaders.VertexStride,
                    ColorTargetFormats: [PreviewTextureFormat.Rgba16Float]));

                try
                {
                    var vp = view * proj;
                    Vec2 RenderMotionCenter(Mat4[] currSkin, Mat4[] prevSkin, Mat4 currWorld, Mat4 prevWorld, Mat4 currVp, Mat4 prevVp)
                    {
                        device.UpdateBuffer<Mat4>(skinCurrSb, currSkin);
                        device.UpdateBuffer<Mat4>(skinPrevSb, prevSkin);
                        device.UpdateBuffer<WalkAvatarFrameCb>(frameCb, [new WalkAvatarFrameCb { ViewProj = currVp, PrevViewProj = prevVp }]);
                        device.UpdateBuffer<WalkAvatarObjectCb>(objCb, [new WalkAvatarObjectCb
                        {
                            ObjectToWorld = currWorld,
                            WorldToObject = Mat4.Identity,
                            PrevObjectToWorld = prevWorld,
                            ObjectFlags = new Vec4(1f, 0f, 0f, currSkin.Length),
                            PrevObjectFlags = new Vec4(1f, prevSkin.Length, 0f, 0f)
                        }]);
                        device.ClearColor(rt, new Vec4(0f, 0f, 0f, -1f));
                        device.SetRenderPass(new PreviewRenderPassDesc(rt, default, motionPipe, 0, 0, w, h));
                        device.SetGeometry(vb, ib, WalkAvatarBuiltinShaders.VertexStride, PreviewPrimitiveTopology.TriangleList);
                        device.SetConstantBuffer(ShaderPreviewProgramKind.Vertex, WalkAvatarFrameCb.Slot, frameCb);
                        device.SetConstantBuffer(ShaderPreviewProgramKind.Vertex, WalkAvatarObjectCb.Slot, objCb);
                        device.SetConstantBuffer(ShaderPreviewProgramKind.Vertex, WalkAvatarMaterialCb.Slot, matCb);
                        device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, WalkAvatarMaterialCb.Slot, matCb);
                        device.SetStructuredBuffer(ShaderPreviewProgramKind.Vertex, WalkAvatarBuiltinShaders.SkinBufferSlot, skinCurrSb);
                        device.SetStructuredBuffer(ShaderPreviewProgramKind.Vertex, WalkAvatarBuiltinShaders.PrevSkinBufferSlot, skinPrevSb);
                        device.SetTexture(ShaderPreviewProgramKind.Pixel, WalkAvatarBuiltinShaders.BaseColorMapSlot, whiteTex);
                        device.SetSampler(ShaderPreviewProgramKind.Pixel, WalkAvatarBuiltinShaders.LinearWrapSamplerSlot, wrapSamp);
                        device.DrawIndexed(6, 0);
                        device.ClearBindings();
                        byte[] px = device.ReadPixels(rt, w, h, PreviewTextureFormat.Rgba16Float);
                        var halfs = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, Half>(px.AsSpan());
                        int o = ((h / 2) * w + (w / 2)) * 4;
                        Assert.Equal(1.0f, (float)halfs[o + 3], 2);
                        return new Vec2((float)halfs[o], (float)halfs[o + 1]);
                    }

                    // Static unjittered VP and matching skin produce zero motion vector velocity.
                    Vec2 mvStatic = RenderMotionCenter(skinA, skinA, Mat4.Identity, Mat4.Identity, vp, vp);
                    Assert.InRange(MathF.Abs(mvStatic.X), 0f, 0.002f);
                    Assert.InRange(MathF.Abs(mvStatic.Y), 0f, 0.002f);

                    // Passing a jittered VP against an unjittered PrevViewProj introduces spurious velocity drift.
                    var jitProj = TemporalAntialiasingPreview.ApplyJitterToProjection(in proj, w, h, new Vec2(0.45f, -0.45f));
                    Vec2 mvJitMismatch = RenderMotionCenter(skinA, skinA, Mat4.Identity, Mat4.Identity, view * jitProj, vp);
                    Assert.True(MathF.Abs(mvJitMismatch.X) > 0.002f || MathF.Abs(mvJitMismatch.Y) > 0.002f,
                        $"{backend.Kind}: jittered vs unjittered VP mismatch must produce non-zero drift (got {mvJitMismatch}).");

                    // Bone displacement produces non-zero horizontal velocity while keeping screen center covered.
                    Vec2 mvBoneMove = RenderMotionCenter(skinB, skinA, Mat4.Identity, Mat4.Identity, vp, vp);
                    Assert.True(MathF.Abs(mvBoneMove.X) > 0.01f, $"{backend.Kind}: moved avatar bone must produce non-zero motion vector (got {mvBoneMove}).");

                    // Post-cut/reset binding current skin at t5 snaps velocity back to zero.
                    Vec2 mvReset = RenderMotionCenter(skinB, skinB, Mat4.Identity, Mat4.Identity, vp, vp);
                    Assert.InRange(MathF.Abs(mvReset.X), 0f, 0.002f);
                    Assert.InRange(MathF.Abs(mvReset.Y), 0f, 0.002f);
                }
                finally
                {
                    device.DestroyGraphicsPipeline(motionPipe);
                    device.DestroyBuffer(skinPrevSb);
                    device.DestroyBuffer(skinCurrSb);
                    device.DestroyBuffer(matCb);
                    device.DestroyBuffer(objCb);
                    device.DestroyBuffer(frameCb);
                    device.DestroyBuffer(ib);
                    device.DestroyBuffer(vb);
                    device.DestroySampler(wrapSamp);
                    device.DestroyTexture(whiteTex);
                    device.DestroyTexture(rt);
                }
            }

            using var sceneDevice = CreateDevice(backend);
            using var renderer = new D3D11ShaderPreviewRenderer.SceneRenderer(sceneDevice);
            renderer.SetCameraTaaEnabled(true);
            renderer.SetWalkAvatar(payloadA);

            var f0 = renderer.Render([], view, proj, eye, w, h, 0f, CancellationToken.None, opts, lighting, 0.05f, 100f);
            Assert.Equal(w * h * 4, f0.RgbaPixels.Length);
            var f1 = renderer.Render([], view, proj, eye, w, h, 0.016f, CancellationToken.None, opts, lighting, 0.05f, 100f);
            Assert.False(renderer.MotionHistoryTracker.ActiveCamera.WasCutThisFrame);

            renderer.SetWalkAvatar(payloadB);
            var fMove = renderer.Render([], view, proj, eye, w, h, 0.032f, CancellationToken.None, opts, lighting, 0.05f, 100f);
            Assert.True(CountDiff(f1.RgbaPixels, fMove.RgbaPixels, threshold: 4) > 100);

            renderer.NotifyCameraCut();
            _ = renderer.Render([], view, proj, eye, w, h, 0.048f, CancellationToken.None, opts, lighting, 0.05f, 100f);
            Assert.True(renderer.MotionHistoryTracker.ActiveCamera.WasCutThisFrame);

            renderer.NotifyViewportResize(w + 16, h, cameraId: 0);
            _ = renderer.Render([], view, proj, eye, w + 16, h, 0.064f, CancellationToken.None, opts, lighting, 0.05f, 100f);
            Assert.True(renderer.MotionHistoryTracker.ActiveCamera.WasCutThisFrame);

            renderer.NotifySceneSwap();
            renderer.SetWalkAvatar(payloadA);
            _ = renderer.Render([], view, proj, eye, w + 16, h, 0.080f, CancellationToken.None, opts, lighting, 0.05f, 100f);
            Assert.True(renderer.MotionHistoryTracker.ActiveCamera.WasCutThisFrame);

            _output.WriteLine($"{backend.Kind}: WalkAvatar motion vector pass & history resets verified.");
        }
    }

    [Fact]
    public void WalkAvatar_MalformedGlbBoundsAndTypeValidation_RejectsCleanlyWithoutOomOrCrash()
    {
        byte[] validSkinnedBin = BuildMinimalSkinnedMeshBin(out int posLen, out int idxOff, out int jntOff, out int wgtOff, out int ibmOff);
        byte[] hugeAnimCountGlb = PackGlb(new
        {
            asset = new { version = "2.0" },
            buffers = new[] { new { byteLength = validSkinnedBin.Length } },
            bufferViews = new[]
            {
                new { buffer = 0, byteOffset = 0, byteLength = posLen },
                new { buffer = 0, byteOffset = idxOff, byteLength = 6 },
                new { buffer = 0, byteOffset = jntOff, byteLength = 12 },
                new { buffer = 0, byteOffset = wgtOff, byteLength = 48 },
                new { buffer = 0, byteOffset = ibmOff, byteLength = 64 }
            },
            accessors = new[]
            {
                new { bufferView = 0, componentType = 5126, count = 3, type = "VEC3" },
                new { bufferView = 1, componentType = 5123, count = 3, type = "SCALAR" },
                new { bufferView = 2, componentType = 5121, count = 3, type = "VEC4" },
                new { bufferView = 3, componentType = 5126, count = 3, type = "VEC4" },
                new { bufferView = 4, componentType = 5126, count = 1, type = "MAT4" },
                new { bufferView = 0, componentType = 5126, count = 100_000_000, type = "SCALAR" },
                new { bufferView = 0, componentType = 5126, count = 100_000_000, type = "VEC3" }
            },
            nodes = new object[] { new { name = "Root" }, new { name = "MeshNode", mesh = 0, skin = 0 } },
            meshes = new[] { new { primitives = new[] { new { attributes = new { POSITION = 0, JOINTS_0 = 2, WEIGHTS_0 = 3 }, indices = 1 } } } },
            skins = new[] { new { joints = new[] { 0 }, inverseBindMatrices = 4 } },
            animations = new[]
            {
                new
                {
                    name = "HugeAnim",
                    samplers = new[] { new { input = 5, output = 6 } },
                    channels = new[] { new { sampler = 0, target = new { node = 0, path = "translation" } } }
                }
            }
        }, validSkinnedBin);

        byte[] wrongTypeGlb = PackGlb(new
        {
            asset = new { version = "2.0" },
            buffers = new[] { new { byteLength = validSkinnedBin.Length } },
            bufferViews = new[]
            {
                new { buffer = 0, byteOffset = 0, byteLength = posLen },
                new { buffer = 0, byteOffset = idxOff, byteLength = 6 },
                new { buffer = 0, byteOffset = jntOff, byteLength = 12 },
                new { buffer = 0, byteOffset = wgtOff, byteLength = 48 },
                new { buffer = 0, byteOffset = ibmOff, byteLength = 64 }
            },
            accessors = new[]
            {
                new { bufferView = 0, componentType = 5126, count = 3, type = "VEC3" },
                new { bufferView = 1, componentType = 5123, count = 3, type = "SCALAR" },
                new { bufferView = 2, componentType = 5121, count = 3, type = "VEC4" },
                new { bufferView = 3, componentType = 5126, count = 3, type = "VEC4" },
                new { bufferView = 4, componentType = 5126, count = 1, type = "MAT4" },
                new { bufferView = 0, componentType = 5126, count = 1, type = "SCALAR" },
                new { bufferView = 0, componentType = 5126, count = 1, type = "VEC2" }
            },
            nodes = new object[] { new { name = "Root" }, new { name = "MeshNode", mesh = 0, skin = 0 } },
            meshes = new[] { new { primitives = new[] { new { attributes = new { POSITION = 0, JOINTS_0 = 2, WEIGHTS_0 = 3 }, indices = 1 } } } },
            skins = new[] { new { joints = new[] { 0 }, inverseBindMatrices = 4 } },
            animations = new[]
            {
                new
                {
                    name = "BadType",
                    samplers = new[] { new { input = 5, output = 6 } },
                    channels = new[] { new { sampler = 0, target = new { node = 0, path = "translation" } } }
                }
            }
        }, validSkinnedBin);

        byte[] badBufferViewGlb = PackGlb(new
        {
            asset = new { version = "2.0" },
            buffers = new[] { new { byteLength = 16 } },
            bufferViews = new[] { new { buffer = 0, byteOffset = 12, byteLength = 16 } },
            accessors = new[] { new { bufferView = 0, componentType = 5126, count = 3, type = "VEC3" } },
            meshes = new[] { new { primitives = new[] { new { attributes = new { POSITION = 0 } } } } }
        }, new byte[16]);

        byte[] badSparseGlb = PackGlb(new
        {
            asset = new { version = "2.0" },
            buffers = new[] { new { byteLength = 64 } },
            bufferViews = new[]
            {
                new { buffer = 0, byteOffset = 0, byteLength = 36 },
                new { buffer = 0, byteOffset = 36, byteLength = 4 },
                new { buffer = 0, byteOffset = 40, byteLength = 12 }
            },
            accessors = new object[]
            {
                new { bufferView = 0, componentType = 5126, count = 3, type = "VEC3" },
                new
                {
                    componentType = 5126,
                    count = 3,
                    type = "VEC3",
                    sparse = new
                    {
                        count = 1,
                        indices = new { bufferView = 1, byteOffset = 0, componentType = 5123 },
                        values = new { bufferView = 2, byteOffset = 0 }
                    }
                }
            },
            meshes = new[]
            {
                new
                {
                    primitives = new[]
                    {
                        new
                        {
                            attributes = new { POSITION = 0 },
                            targets = new[] { new { POSITION = 1 } }
                        }
                    }
                }
            }
        }, BuildSparseOutOfBoundsBin());

        byte[] overflowOffsetGlb = PackGlb(new
        {
            asset = new { version = "2.0" },
            buffers = new[] { new { byteLength = 16 } },
            bufferViews = new[] { new { buffer = 0, byteOffset = int.MaxValue - 4, byteLength = 16 } },
            accessors = new[] { new { bufferView = 0, componentType = 5126, count = 1, type = "VEC3" } },
            meshes = new[] { new { primitives = new[] { new { attributes = new { POSITION = 0 } } } } }
        }, new byte[16]);

        foreach (var (name, bytes) in new[]
        {
            ("hugeAnimCount", hugeAnimCountGlb),
            ("wrongType", wrongTypeGlb),
            ("badBufferView", badBufferViewGlb),
            ("badSparse", badSparseGlb),
            ("overflowOffset", overflowOffsetGlb)
        })
        {
            using var ms = new MemoryStream(bytes);
            var ex = Record.Exception(() => Scene3DWalkCharacterAsset.LoadFromGlbStream(ms, $"{name}.glb"));
            Assert.True(ex is InvalidDataException, $"{name}: expected InvalidDataException, got {ex?.GetType().Name ?? "no exception"} ({ex?.Message}).");
        }
    }

    private static byte[] BuildMinimalSkinnedMeshBin(out int posLen, out int idxOff, out int jntOff, out int wgtOff, out int ibmOff)
    {
        using var bin = new MemoryStream();
        void Align4()
        {
            while ((bin.Length & 3) != 0) bin.WriteByte(0);
        }
        int WriteFloats(params float[] vals)
        {
            Align4();
            int off = (int)bin.Position;
            Span<byte> buf = stackalloc byte[4];
            for (int i = 0; i < vals.Length; i++)
            {
                BinaryPrimitives.WriteSingleLittleEndian(buf, vals[i]);
                bin.Write(buf);
            }
            return off;
        }
        WriteFloats(0f, 0f, 0f, 1f, 0f, 0f, 0f, 1f, 0f);
        posLen = 36;
        Align4();
        idxOff = (int)bin.Position;
        byte[] idxBytes = new byte[6];
        BinaryPrimitives.WriteUInt16LittleEndian(idxBytes.AsSpan(0, 2), 0);
        BinaryPrimitives.WriteUInt16LittleEndian(idxBytes.AsSpan(2, 2), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(idxBytes.AsSpan(4, 2), 2);
        bin.Write(idxBytes);
        Align4();
        jntOff = (int)bin.Position;
        bin.Write(new byte[12]);
        wgtOff = WriteFloats(1f, 0f, 0f, 0f, 1f, 0f, 0f, 0f, 1f, 0f, 0f, 0f);
        ibmOff = WriteFloats(
            1f, 0f, 0f, 0f,
            0f, 1f, 0f, 0f,
            0f, 0f, 1f, 0f,
            0f, 0f, 0f, 1f);
        return bin.ToArray();
    }

    private static byte[] BuildSparseOutOfBoundsBin()
    {
        byte[] bin = new byte[64];
        BinaryPrimitives.WriteUInt16LittleEndian(bin.AsSpan(36, 2), 999);
        return bin;
    }
}

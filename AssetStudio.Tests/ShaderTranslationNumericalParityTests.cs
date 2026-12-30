#nullable enable
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using AssetStudio;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.Services.Dxbc;
using AssetStudio.Avalonia.Services.Dxil;
using AssetStudio.Avalonia.Services.OpenGl;
using AssetStudio.Avalonia.Services.Shaders.Binding;
using AssetStudio.Avalonia.Services.Shaders.Caching;
using AssetStudio.Avalonia.Services.SpirV;
using AssetStudio.Avalonia.Services.Vulkan;
using Xunit;
using NumericsMatrix4x4 = System.Numerics.Matrix4x4;
using NumericsVector3 = System.Numerics.Vector3;
using NumericsVector4 = System.Numerics.Vector4;

namespace AssetStudio.Tests;

public sealed class ShaderTranslationNumericalParityTests
{
    private const uint SpirVCapSampled1D = 43u;
    private const uint SpirVCapSampledBuffer = 46u;
    private const uint SpirVCapImageBuffer = 47u;
    private const uint SpirVImgFmtRgba32f = 1u;

    private static readonly byte[] GatherTestTexels =
    [
        16,  80, 144, 208,
        32,  96, 160, 224,
        48, 112, 176, 240,
        64, 128, 192, 255
    ];

    [Fact]
    public void DxbcRdefParser_And_ShaderConstantBinder_PackMatricesArraysAndExactInt32Bits()
    {
        const string hlsl = """
            cbuffer LayoutCb : register(b0)
            {
                column_major float4x4 uColMat;
                row_major float4x4 uRowMat;
                row_major float3x4 uRow3x4;
                column_major float3x4 uCol3x4;
                float3x3 uMat3x3;
                float uFloatVal;
                int uIntVal;
                uint uUintVal;
                float4 uVecArr[4];
                float4x4 uMatArr[4];
            };
            float4 main(float4 pos : POSITION) : SV_Position
            {
                return mul(uColMat, pos)
                    + mul(pos, uRowMat)
                    + float4(mul(uRow3x4, pos), 0.0)
                    + float4(mul(uCol3x4, pos), 0.0)
                    + float4(mul((float3x3)uMat3x3, pos.xyz), 0.0)
                    + uFloatVal
                    + float(uIntVal)
                    + float(uUintVal)
                    + uVecArr[3]
                    + mul(uMatArr[2], pos);
            }
            """;

        byte[] dxbc = CompileHlslDxbc(hlsl, "main", "vs_5_0");
        Assert.True(TryExtractChunk(dxbc, "RDEF"u8, out ReadOnlySpan<byte> rdefPayload));
        var rdef = DxbcRdefParser.TryParse(rdefPayload);
        Assert.NotNull(rdef);
        var cb = Assert.Single(rdef!.ConstantBuffers);
        Assert.Equal("LayoutCb", cb.Name);

        var colMat = cb.Fields.Single(static f => f.Name == "uColMat");
        var rowMat = cb.Fields.Single(static f => f.Name == "uRowMat");
        var row3x4 = cb.Fields.Single(static f => f.Name == "uRow3x4");
        var col3x4 = cb.Fields.Single(static f => f.Name == "uCol3x4");
        var mat3x3 = cb.Fields.Single(static f => f.Name == "uMat3x3");
        var vecArr = cb.Fields.Single(static f => f.Name == "uVecArr");
        var matArr = cb.Fields.Single(static f => f.Name == "uMatArr");

        Assert.True(colMat.IsMatrix && !colMat.IsRowMajor);
        Assert.True(rowMat.IsMatrix && rowMat.IsRowMajor);
        Assert.True(row3x4.IsMatrix && row3x4.IsRowMajor && row3x4.ByteSize == 48);
        Assert.True(col3x4.IsMatrix && !col3x4.IsRowMajor && col3x4.ByteSize == 60);
        Assert.True(mat3x3.IsMatrix && mat3x3.Rows == 3 && mat3x3.Columns == 3);
        Assert.Equal(4, vecArr.ElementCount);
        Assert.Equal(4, matArr.ElementCount);

        var mCol = new NumericsMatrix4x4(
            1f, 2f, 3f, 4f,
            5f, 6f, 7f, 8f,
            9f, 10f, 11f, 12f,
            13f, 14f, 15f, 16f);
        var mRow = new NumericsMatrix4x4(
            10f, 20f, 30f, 40f,
            50f, 60f, 70f, 80f,
            90f, 100f, 110f, 120f,
            130f, 140f, 150f, 160f);
        const int exactPosInt = 0x0100_0001;
        const int exactNegInt = -16777219;

        var buf = new ShaderPreviewBuffer(
            "PackedTest", 0, 512,
            [
                new ShaderPreviewParameter("uColMat", 0, 4, 4, true, 1, 0) { IsRowMajor = false },
                new ShaderPreviewParameter("uRowMat", 0, 4, 4, true, 1, 64) { IsRowMajor = true },
                new ShaderPreviewParameter("uRow3x4", 0, 3, 4, true, 1, 128) { IsRowMajor = true },
                new ShaderPreviewParameter("uPosInt", 1, 1, 1, false, 1, 176),
                new ShaderPreviewParameter("uNegInt", 1, 1, 1, false, 1, 180),
                new ShaderPreviewParameter("uUint", 5, 1, 1, false, 1, 184),
                new ShaderPreviewParameter("uVecArr", 0, 1, 4, false, 4, 192) { ElementStrideBytes = 16 },
                new ShaderPreviewParameter("uMatArr", 0, 4, 4, true, 4, 256) { ElementStrideBytes = 64 }
            ]);

        var matrices = new Dictionary<string, NumericsMatrix4x4>(StringComparer.Ordinal)
        {
            ["uColMat"] = mCol,
            ["uRowMat"] = mRow,
            ["uRow3x4"] = mRow,
            ["uMatArr[0]"] = mCol,
            ["uMatArr[1]"] = mRow,
            ["uMatArr[2]"] = mCol,
            ["uMatArr[3]"] = mRow
        };
        var vectors = new Dictionary<string, NumericsVector4>(StringComparer.Ordinal)
        {
            ["uVecArr[0]"] = new(1f, 2f, 3f, 4f),
            ["uVecArr[1]"] = new(5f, 6f, 7f, 8f),
            ["uVecArr[2]"] = new(9f, 10f, 11f, 12f),
            ["uVecArr[3]"] = new(13f, 14f, 15f, 16f)
        };
        var ints = new Dictionary<string, int>(StringComparer.Ordinal)
        {
            ["uPosInt"] = exactPosInt,
            ["uNegInt"] = exactNegInt,
            ["uUint"] = exactPosInt
        };

        byte[] packed = new byte[512];
        var resolver = new TestConstantResolver(matrices, vectors, ints);
        ShaderConstantBinder.PackConstantsInto(packed, buf, in resolver);

        Assert.Equal(mCol.M11, MemoryMarshal.Read<float>(packed.AsSpan(0, 4)));
        Assert.Equal(mCol.M21, MemoryMarshal.Read<float>(packed.AsSpan(16, 4)));
        Assert.Equal(mRow.M11, MemoryMarshal.Read<float>(packed.AsSpan(64, 4)));
        Assert.Equal(mRow.M21, MemoryMarshal.Read<float>(packed.AsSpan(68, 4)));
        Assert.Equal(mRow.M12, MemoryMarshal.Read<float>(packed.AsSpan(80, 4)));
        Assert.Equal(mRow.M43, MemoryMarshal.Read<float>(packed.AsSpan(128 + 44, 4)));
        Assert.Equal(exactPosInt, BinaryPrimitives.ReadInt32LittleEndian(packed.AsSpan(176, 4)));
        Assert.Equal(exactNegInt, BinaryPrimitives.ReadInt32LittleEndian(packed.AsSpan(180, 4)));
        Assert.Equal((uint)exactPosInt, BinaryPrimitives.ReadUInt32LittleEndian(packed.AsSpan(184, 4)));
        Assert.Equal(13f, MemoryMarshal.Read<float>(packed.AsSpan(192 + 48, 4)));
        Assert.Equal(mRow.M11, MemoryMarshal.Read<float>(packed.AsSpan(256 + 64, 4)));
    }

    [Fact]
    public void LiveGpuParity_MatricesAndUniformArrays_MatchAcrossD3D11VulkanAndOpenGl()
    {
        const string vsHlsl = """
            struct VsIn { float3 pos : POSITION; };
            struct VsOut { float4 pos : SV_Position; };
            VsOut main(VsIn input)
            {
                VsOut o;
                o.pos = float4(input.pos, 1.0);
                return o;
            }
            """;

        const string psHlsl = """
            cbuffer TestCb : register(b0)
            {
                column_major float4x4 uColMat;
                row_major float4x4 uRowMat;
                float4 uArr[4];
                int4 uInts;
            };
            float4 main(float4 pos : SV_Position) : SV_Target0
            {
                float4 v = float4(0.25, 0.5, 0.0, 1.0);
                float4 a = mul(uColMat, v);
                float4 b = mul(v, uRowMat);
                float exactBit = (uInts.x == 16777217 && uInts.y == -16777219) ? 0.125 : 0.0;
                return saturate(float4(a.x, b.y, uArr[2].z + exactBit, 1.0));
            }
            """;

        byte[] vsDxbc = CompileHlslDxbc(vsHlsl, "main", "vs_5_0");
        byte[] psDxbc = CompileHlslDxbc(psHlsl, "main", "ps_5_0");

        ValidateSpirVWithRealTool(
            VulkanDxbcToSpirVTranslator.Translate(DxbcParser.Parse(psDxbc), VulkanShaderTargetProfile.DefaultVulkan11),
            "vulkan1.1",
            "MatrixArrayPs");

        byte[] cbBytes = new byte[208];
        var colMat = new NumericsMatrix4x4(
            0.8f, 0.2f, 0f, 0f,
            0f,   1f,   0f, 0f,
            0f,   0f,   1f, 0f,
            0f,   0f,   0f, 1f);
        var rowMat = new NumericsMatrix4x4(
            1f, 0.4f, 0f, 0f,
            0f, 0.6f, 0f, 0f,
            0f, 0f,   1f, 0f,
            0f, 0f,   0f, 1f);

        float[] colFloats =
        [
            colMat.M11, colMat.M21, colMat.M31, colMat.M41,
            colMat.M12, colMat.M22, colMat.M32, colMat.M42,
            colMat.M13, colMat.M23, colMat.M33, colMat.M43,
            colMat.M14, colMat.M24, colMat.M34, colMat.M44
        ];
        float[] rowFloats =
        [
            rowMat.M11, rowMat.M12, rowMat.M13, rowMat.M14,
            rowMat.M21, rowMat.M22, rowMat.M23, rowMat.M24,
            rowMat.M31, rowMat.M32, rowMat.M33, rowMat.M34,
            rowMat.M41, rowMat.M42, rowMat.M43, rowMat.M44
        ];
        MemoryMarshal.AsBytes(colFloats.AsSpan()).CopyTo(cbBytes.AsSpan(0, 64));
        MemoryMarshal.AsBytes(rowFloats.AsSpan()).CopyTo(cbBytes.AsSpan(64, 64));
        MemoryMarshal.Write(cbBytes.AsSpan(128 + 32, 16), new NumericsVector4(0f, 0f, 0.5f, 0f));
        BinaryPrimitives.WriteInt32LittleEndian(cbBytes.AsSpan(192, 4), 16777217);
        BinaryPrimitives.WriteInt32LittleEndian(cbBytes.AsSpan(196, 4), -16777219);

        float expectedR = 0.8f * 0.25f + 0.2f * 0.5f;
        float expectedG = 0.25f * 0.4f + 0.5f * 0.6f;
        float expectedB = 0.5f + 0.125f;

        var vsStage = new ShaderPreviewStage(vsDxbc, [], []);
        var psStage = new ShaderPreviewStage(psDxbc, [new ShaderPreviewBuffer("TestCb", 0, cbBytes.Length, [])], []);

        using var d3d = new D3D11PreviewDevice();
        using var vk = new VulkanPreviewDevice(forceSoftware: false);
        using var gl = new OpenGlPreviewDevice(forceSoftware: false);

        foreach (IShaderPreviewDevice dev in new IShaderPreviewDevice[] { d3d, vk, gl })
        {
            byte[] px = RenderFullscreenQuad(dev, vsStage, psStage, cbBytes, textureBytes: null, texW: 0, texH: 0, samplerDesc: null, size: 16);
            int mid = (8 * 16 + 8) * 4;
            AssertChannelNear(px[mid + 0], expectedR, $"{dev.BackendName} R");
            AssertChannelNear(px[mid + 1], expectedG, $"{dev.BackendName} G");
            AssertChannelNear(px[mid + 2], expectedB, $"{dev.BackendName} B");
            Assert.Equal(255, px[mid + 3]);
        }
    }

    [Fact]
    public void LiveGpuParity_Gather4ChannelSelection_MatchesAcrossD3D11VulkanAndOpenGl()
    {
        const string vsHlsl = """
            struct VsIn { float3 pos : POSITION; };
            struct VsOut { float4 pos : SV_Position; };
            VsOut main(VsIn input)
            {
                VsOut o;
                o.pos = float4(input.pos, 1.0);
                return o;
            }
            """;

        string[] channels = ["Red", "Green", "Blue", "Alpha"];
        float[][] expectedPerChannel =
        [
            [48f / 255f, 64f / 255f, 32f / 255f, 16f / 255f],
            [112f / 255f, 128f / 255f, 96f / 255f, 80f / 255f],
            [176f / 255f, 192f / 255f, 160f / 255f, 144f / 255f],
            [240f / 255f, 255f / 255f, 224f / 255f, 208f / 255f]
        ];

        byte[] vsDxbc = CompileHlslDxbc(vsHlsl, "main", "vs_5_0");
        var vsStage = new ShaderPreviewStage(vsDxbc, [], []);
        var clampPoint = new PreviewSamplerDesc(FilterMode: 0, WrapMode: 1);

        using var d3d = new D3D11PreviewDevice();
        using var vk = new VulkanPreviewDevice(forceSoftware: false);
        using var gl = new OpenGlPreviewDevice(forceSoftware: false);

        for (int c = 0; c < channels.Length; c++)
        {
            string psHlsl = $$"""
                Texture2D<float4> gTex : register(t0);
                SamplerState gSamp : register(s0);
                float4 main(float4 pos : SV_Position) : SV_Target0
                {
                    return gTex.Gather{{channels[c]}}(gSamp, float2(0.5, 0.5));
                }
                """;
            byte[] psDxbc = CompileHlslDxbc(psHlsl, "main", "ps_5_0");
            ValidateSpirVWithRealTool(
                VulkanDxbcToSpirVTranslator.Translate(DxbcParser.Parse(psDxbc), VulkanShaderTargetProfile.DefaultVulkan11),
                "vulkan1.1",
                $"Gather{channels[c]}");

            var psStage = new ShaderPreviewStage(
                psDxbc,
                [],
                [new ShaderPreviewTextureBinding("gTex", 0, 0, ShaderPreviewTextureDimension.Texture2D)])
            {
                InlineSamplers = [new ShaderPreviewSamplerBinding(0, Filter: 0, Wrap: 1)]
            };

            foreach (IShaderPreviewDevice dev in new IShaderPreviewDevice[] { d3d, vk, gl })
            {
                byte[] px = RenderFullscreenQuad(dev, vsStage, psStage, cbBytes: null, GatherTestTexels, texW: 2, texH: 2, clampPoint, size: 8);
                int mid = (4 * 8 + 4) * 4;
                AssertChannelNear(px[mid + 0], expectedPerChannel[c][0], $"{dev.BackendName} Gather{channels[c]}.x", tolerance: 3);
                AssertChannelNear(px[mid + 1], expectedPerChannel[c][1], $"{dev.BackendName} Gather{channels[c]}.y", tolerance: 3);
                AssertChannelNear(px[mid + 2], expectedPerChannel[c][2], $"{dev.BackendName} Gather{channels[c]}.z", tolerance: 3);
                AssertChannelNear(px[mid + 3], expectedPerChannel[c][3], $"{dev.BackendName} Gather{channels[c]}.w", tolerance: 3);
            }
        }
    }

    [Fact]
    public void DxbcAndDxil_RegisterSpacesShadowGatherTypedBuffersRawDimensionsCounterBitAndIntegerImages_ValidateWithSpirVVal()
    {
        byte[] realSpace1Dxil = LoadEmbeddedSpace1Dxil();
        var allowedProfile = VulkanShaderTargetProfile.DefaultVulkan11 with { MaxBoundDescriptorSets = 4u };
        var translator = new VulkanShaderTranslator(allowedProfile) { ValidateWithExternalSpirVVal = true };
        var space1Outcome = translator.ResolveStage(realSpace1Dxil, PreviewShaderIrFormat.Dxil, ShaderPreviewProgramKind.Compute, "main", allowedProfile);
        Assert.NotEmpty(space1Outcome.SpirV);
        var extVal = translator.ValidateWithExternalSpirVValIfAvailable(space1Outcome.SpirV, "vulkan1.1");
        Assert.True(extVal.ToolAvailable);
        Assert.True(extVal.IsValid, extVal.Diagnostics);

        var reflector = CreateReflector(maxBoundDescriptorSets: 4u);
        var space1Refl = reflector.ReflectSpirV(space1Outcome.SpirV, ShaderPreviewProgramKind.Compute, runtimeTextureCount: 0);
        Assert.Contains(space1Refl.DescriptorBindings, static b => b.Set == 1 && b.DescriptorType == VulkanApi.VK_DESCRIPTOR_TYPE_UNIFORM_BUFFER);

        var restrictedTranslator = new VulkanShaderTranslator(VulkanShaderTargetProfile.DefaultVulkan11 with { MaxBoundDescriptorSets = 1u });
        var spaceEx = Assert.Throws<NotSupportedException>(() =>
            restrictedTranslator.Resolve(realSpace1Dxil, PreviewShaderIrFormat.Dxil, ShaderPreviewProgramKind.Compute, "main"));
        Assert.Contains("register space 1", spaceEx.Message, StringComparison.OrdinalIgnoreCase);

        const string shadowPsHlsl = """
            Texture2D gShadow : register(t0);
            TextureCubeArray gCubeShadow : register(t1);
            SamplerComparisonState gCmp : register(s0);
            float4 main(float4 pos : SV_Position) : SV_Target0
            {
                float s0 = gShadow.SampleCmpLevelZero(gCmp, float2(0.5, 0.5), 0.5);
                float s1 = gCubeShadow.SampleCmpLevelZero(gCmp, float4(1, 0, 0, 0), 0.5);
                return float4(s0, s1, 0.0, 1.0);
            }
            """;
        const string shadowVsHlsl = """
            Texture2D gVsShadow : register(t0);
            SamplerComparisonState gVsCmp : register(s0);
            float4 main(float3 pos : POSITION) : SV_Position
            {
                float s = gVsShadow.SampleCmpLevelZero(gVsCmp, float2(0.5, 0.5), 0.5);
                return float4(pos.xy, s, 1.0);
            }
            """;
        byte[] shadowPsDxbc = CompileHlslDxbc(shadowPsHlsl, "main", "ps_5_0");
        byte[] shadowVsDxbc = CompileHlslDxbc(shadowVsHlsl, "main", "vs_5_0");
        var cubeProfile = VulkanShaderTargetProfile.DefaultVulkan11 with { SupportsImageCubeArray = true };
        byte[] shadowPsSpv = VulkanDxbcToSpirVTranslator.Translate(DxbcParser.Parse(shadowPsDxbc), cubeProfile);
        ValidateSpirVWithRealTool(shadowPsSpv, "vulkan1.1", "ShadowPs");
        var shadowRefl = reflector.ReflectSpirV(shadowPsSpv, ShaderPreviewProgramKind.Pixel, runtimeTextureCount: 0);
        Assert.Contains(shadowRefl.DescriptorBindings, static b => b.ImageDepth == 2u);

        var shadowGlsl = DxbcToGlslTranslator.TranslateGraphics(new DxbcGraphicsTranslationRequest(
            shadowVsDxbc, shadowPsDxbc, GlslTargetProfile.OpenGl45Core));
        Assert.Contains("samplerCubeArrayShadow", shadowGlsl.Fragment!.GlslSource, StringComparison.Ordinal);
        Assert.Contains("textureLod(", shadowGlsl.Vertex.GlslSource, StringComparison.Ordinal);

        const string ldAndCounterCsHlsl = """
            Texture1D<float4> gT1d : register(t0);
            Texture2D<float4> gT2d : register(t1);
            Texture3D<float4> gT3d : register(t2);
            ByteAddressBuffer gRaw : register(t3);
            RWStructuredBuffer<uint> gCounterBuf : register(u0);
            RWTexture2D<uint4> gOutU : register(u1);
            RWTexture2D<int4> gOutI : register(u2);
            [numthreads(1, 1, 1)]
            void main(uint3 id : SV_DispatchThreadID)
            {
                float4 a = gT1d.Load(int2(0, 1));
                float4 b = gT2d.Load(int3(0, 0, 2));
                float4 c = gT3d.Load(int4(0, 0, 0, 1));
                uint byteLen = 0;
                gRaw.GetDimensions(byteLen);
                uint idx = gCounterBuf.IncrementCounter();
                gCounterBuf[idx] = byteLen + (uint)(a.x + b.x + c.x);
                gOutU[id.xy] = uint4(byteLen, idx, 1u, 2u);
                gOutI[id.xy] = int4(-1, 2, -3, 4);
            }
            """;
        byte[] ldCsDxbc = CompileHlslDxbc(ldAndCounterCsHlsl, "main", "cs_5_0");
        var ldProg = DxbcParser.Parse(ldCsDxbc);
        Assert.Contains(ldProg.UnorderedAccessViews, static u => u.HasCounter);
        ValidateSpirVWithRealTool(
            VulkanDxbcToSpirVTranslator.Translate(ldProg, VulkanShaderTargetProfile.DefaultVulkan11),
            "vulkan1.1",
            "LdRawCounterIntImagesCs");

        var ldGlsl = DxbcToGlslTranslator.TranslateCompute(new DxbcComputeTranslationRequest(ldCsDxbc, GlslTargetProfile.OpenGl45Core));
        Assert.Contains("uimage2D", ldGlsl.Compute.GlslSource, StringComparison.Ordinal);
        Assert.Contains("iimage2D", ldGlsl.Compute.GlslSource, StringComparison.Ordinal);
        Assert.Contains("rgba32ui", ldGlsl.Compute.GlslSource, StringComparison.Ordinal);
        Assert.Contains("rgba32i", ldGlsl.Compute.GlslSource, StringComparison.Ordinal);

        const string typedStrideCsHlsl = """
            Buffer<uint> gScalarBuf : register(t0);
            Buffer<uint4> gVecBuf : register(t1);
            RWBuffer<uint4> gOutVec : register(u0);
            RWStructuredBuffer<uint> gOutScalar : register(u1);
            [numthreads(4, 1, 1)]
            void main(uint3 id : SV_DispatchThreadID)
            {
                uint s = gScalarBuf[id.x];
                uint4 v = gVecBuf[id.x];
                gOutVec[id.x] = v + uint4(s, 0u, 0u, 0u);
                gOutScalar[id.x] = s * 10u + v.y;
            }
            """;
        byte[] typedCsDxbc = CompileHlslDxbc(typedStrideCsHlsl, "main", "cs_5_0");
        var typedProg = DxbcParser.Parse(typedCsDxbc);
        ValidateSpirVWithRealTool(
            VulkanDxbcToSpirVTranslator.Translate(typedProg, VulkanShaderTargetProfile.DefaultVulkan11),
            "vulkan1.1",
            "TypedStrideCs");

        using var vk = new VulkanPreviewDevice(forceSoftware: false);
        using (vk.EnterContextScope())
        {
            uint[] scalarData = [11u, 22u, 33u, 44u];
            uint[] vecData = [1u, 2u, 3u, 4u, 5u, 6u, 7u, 8u, 9u, 10u, 11u, 12u, 13u, 14u, 15u, 16u];
            var scalarBuf = vk.CreateBuffer(MemoryMarshal.AsBytes(scalarData.AsSpan()), PreviewBufferKind.StructuredShaderResource, structureStride: 4);
            var vecBuf = vk.CreateBuffer(MemoryMarshal.AsBytes(vecData.AsSpan()), PreviewBufferKind.StructuredShaderResource, structureStride: 16);
            var outVecBuf = vk.CreateComputeBuffer(4, 16);
            var outScalarBuf = vk.CreateComputeBuffer(4, 4);
            var stage = new ShaderPreviewStage(typedCsDxbc, [], [])
            {
                StructuredBuffers =
                [
                    new ShaderPreviewStructuredBufferBinding("gScalarBuf", 0),
                    new ShaderPreviewStructuredBufferBinding("gVecBuf", 1)
                ],
                Uavs =
                [
                    new ShaderPreviewUavBinding("gOutVec", 0),
                    new ShaderPreviewUavBinding("gOutScalar", 1)
                ]
            };
            var kernel = new ShaderPreviewComputeKernel(
                "TypedStride", "main", stage, 4, 1, 1,
                [
                    new ShaderPreviewComputeOutput("gOutVec", 0, null),
                    new ShaderPreviewComputeOutput("gOutScalar", 1, null)
                ]);
            var pipe = vk.CreateComputePipeline(new PreviewComputePipelineDesc(kernel));

            vk.ClearBindings();
            vk.ClearComputeOutput(outVecBuf);
            vk.ClearComputeOutput(outScalarBuf);
            vk.BindComputePipeline(pipe);
            vk.SetStructuredBuffer(ShaderPreviewProgramKind.Compute, 0, scalarBuf);
            vk.SetStructuredBuffer(ShaderPreviewProgramKind.Compute, 1, vecBuf);
            vk.SetComputeOutput(0, outVecBuf);
            vk.SetComputeOutput(1, outScalarBuf);
            vk.Dispatch(1u, 1u, 1u);

            var gotScalar = MemoryMarshal.Cast<byte, uint>(vk.ReadComputeBuffer(outScalarBuf));
            Assert.Equal([112u, 226u, 340u, 454u], gotScalar.ToArray());
        }
    }

    [Fact]
    public void StageSystemValues_GlslInterfaceMismatch_NativeGlslComputeReflection_VulkanFallbackDiagnostics_And_SpirVReflectorV2()
    {
        const string clipVsHlsl = """
            struct VsOut
            {
                float4 pos : SV_Position;
                float2 clip : SV_ClipDistance0;
                float2 cull : SV_CullDistance0;
                float2 uv : TEXCOORD0;
            };
            VsOut main(float3 pos : POSITION)
            {
                VsOut o;
                o.pos = float4(pos, 1.0);
                o.clip = float2(pos.x, pos.y);
                o.cull = float2(pos.z, 1.0);
                o.uv = pos.xy;
                return o;
            }
            """;
        const string sysValPsHlsl = """
            struct PsIn
            {
                float4 uv : TEXCOORD0;
                float2 missing : TEXCOORD2;
                uint primId : SV_PrimitiveID;
                bool front : SV_IsFrontFace;
                uint sampleId : SV_SampleIndex;
            };
            struct PsOut
            {
                float4 color : SV_Target0;
                uint cov : SV_Coverage;
            };
            PsOut main(PsIn input)
            {
                PsOut o;
                o.color = float4(input.uv.zw, input.missing.x, input.front ? 1.0 : float(input.sampleId + input.primId));
                o.cov = 1u;
                return o;
            }
            """;
        byte[] clipVsDxbc = CompileHlslDxbc(clipVsHlsl, "main", "vs_5_0");
        byte[] sysValPsDxbc = CompileHlslDxbc(sysValPsHlsl, "main", "ps_5_0");
        var sysProfile = VulkanShaderTargetProfile.DefaultVulkan11 with { SupportsShaderOutputLayer = true, SupportsGeometryShader = true };
        ValidateSpirVWithRealTool(VulkanDxbcToSpirVTranslator.Translate(DxbcParser.Parse(clipVsDxbc), sysProfile), "vulkan1.1", "ClipCullVs");
        ValidateSpirVWithRealTool(VulkanDxbcToSpirVTranslator.Translate(DxbcParser.Parse(sysValPsDxbc), sysProfile), "vulkan1.1", "SysValPs");

        var glslMismatch = DxbcToGlslTranslator.TranslateGraphics(new DxbcGraphicsTranslationRequest(
            clipVsDxbc, sysValPsDxbc, GlslTargetProfile.OpenGl45Core));
        Assert.NotEmpty(glslMismatch.InterfaceDiagnostics);
        Assert.Contains(glslMismatch.InterfaceDiagnostics, static d => d.Contains("zero-filled", StringComparison.OrdinalIgnoreCase) || d.Contains("zero-initialized", StringComparison.OrdinalIgnoreCase));

        const string nativeGlslCompute = """
            #version 430 core
            layout(local_size_x = 4, local_size_y = 2, local_size_z = 1) in;
            layout(std140, binding = 0) uniform Params { vec4 scale; };
            layout(std430, binding = 1) buffer OutBuf { uint data[]; } outBuf;
            layout(rgba16f, binding = 2) uniform image2D outImg;
            layout(binding = 3) uniform sampler2D inTex;
            void main()
            {
                uint idx = gl_GlobalInvocationID.x;
                outBuf.data[idx] = uint(scale.x + texture(inTex, vec2(0.5)).x);
                imageStore(outImg, ivec2(gl_GlobalInvocationID.xy), scale);
            }
            """;
        using (var glCtx = OpenGlOffscreenContext.Create(forceSoftware: false))
        using (glCtx.EnterScope())
        using (var resTable = new OpenGlResourceTable(glCtx.Gl))
        using (var hub = new ShaderArtifactShareHub(new ShaderDiskCacheOptions(Enabled: false)))
        {
            var compiler = new OpenGlPipelineCompiler(
                glCtx.Gl, glCtx.Capabilities, GlslTargetProfile.OpenGl45Core, resTable,
                supportsAppend: true, ShaderContentDigest.Zero, useProgramBinaryDiskCache: false);
            var nativeStage = new PreviewNativeShaderStage(PreviewShaderIrFormat.GlslCore, Encoding.UTF8.GetBytes(nativeGlslCompute));
            var dummyKernel = new ShaderPreviewComputeKernel("NativeGl", "main", new ShaderPreviewStage([], [], []), 1, 1, 1, []);
            var pipeHandle = compiler.CreateComputePipeline(new PreviewComputePipelineDesc(dummyKernel, NativeCompute: nativeStage), hub);
            var compiled = compiler.ResolveComputeVariant(resTable.GetComputePipeline(pipeHandle), new Dictionary<int, GpuTextureHandle>(), hub, out _);
            Assert.Equal(4u, compiled.Translated.ThreadsX);
            Assert.Equal(2u, compiled.Translated.ThreadsY);
            Assert.Equal(1u, compiled.Translated.ThreadsZ);
            Assert.Single(compiled.Translated.UniformBuffers);
            Assert.Single(compiled.Translated.StorageBuffers);
            Assert.Single(compiled.Translated.Images);
            Assert.Single(compiled.Translated.CombinedSamplers);
        }

        const string missingResVs = "float4 main(float3 p : POSITION) : SV_Position { return float4(p, 1.0); }";
        const string missingResPs = """
            cbuffer MissingCb : register(b0) { float4 tint; };
            Texture2D MissingTex : register(t0);
            SamplerState MissingSamp : register(s0);
            float4 main(float4 p : SV_Position) : SV_Target0
            {
                return MissingTex.Sample(MissingSamp, float2(0.5, 0.5)) * tint;
            }
            """;
        using (var vk = new VulkanPreviewDevice(forceSoftware: false))
        {
            vk.ClearDescriptorFallbackDiagnostics();
            Assert.Equal(0, vk.DescriptorFallbackDiagnosticCount);
            var vsS = new ShaderPreviewStage(CompileHlslDxbc(missingResVs, "main", "vs_5_0"), [], []);
            var psS = new ShaderPreviewStage(
                CompileHlslDxbc(missingResPs, "main", "ps_5_0"),
                [new ShaderPreviewBuffer("MissingCb", 0, 16, [])],
                [new ShaderPreviewTextureBinding("MissingTex", 0, 0, ShaderPreviewTextureDimension.Texture2D)])
            {
                InlineSamplers = [new ShaderPreviewSamplerBinding(0, 0, 1)]
            };
            _ = RenderFullscreenQuad(vk, vsS, psS, cbBytes: null, textureBytes: null, texW: 0, texH: 0, samplerDesc: null, size: 8);
            var diags = vk.GetDescriptorFallbackDiagnostics();
            Assert.True(vk.DescriptorFallbackDiagnosticCount > 0);
            Assert.Contains(diags, static d => d.ResourceKind == VulkanFallbackResourceKind.DummyUniformBuffer);
            Assert.Contains(diags, static d => d.ResourceKind == VulkanFallbackResourceKind.DummySampledTexture);
            vk.ClearDescriptorFallbackDiagnostics();
            Assert.Equal(0, vk.DescriptorFallbackDiagnosticCount);
        }

        Assert.Equal("spirv-reflect-v3", VulkanSpirVReflector.ReflectorVersion);
        byte[] richSpv = BuildReflectorTestSpirV();
        ValidateSpirVWithRealTool(richSpv, "vulkan1.1", "ReflectorV2RichModule");
        var v2Reflector = CreateReflector(maxBoundDescriptorSets: 4u);
        var richRefl = v2Reflector.ReflectSpirV(richSpv, ShaderPreviewProgramKind.Compute, runtimeTextureCount: 0);
        Assert.NotNull(richRefl.LocalWorkgroupSize);
        Assert.Equal((4u, 2u, 1u), (richRefl.LocalWorkgroupSize!.Value.X, richRefl.LocalWorkgroupSize.Value.Y, richRefl.LocalWorkgroupSize.Value.Z));
        var push = Assert.Single(richRefl.PushConstants);
        Assert.NotNull(push.Layout);
        var pushLayout = push.Layout!.Value;
        Assert.Equal(0, push.ByteOffset);
        Assert.Equal(192, push.ByteSize);
        Assert.Equal(192, pushLayout.ByteSize);
        Assert.Equal(3, pushLayout.Members.Count);
        Assert.True(pushLayout.Members[0].IsMatrix && pushLayout.Members[0].IsColMajor && pushLayout.Members[0].ByteOffset == 0 && pushLayout.Members[0].MatrixStride == 16 && pushLayout.Members[0].ByteSize == 64);
        Assert.True(pushLayout.Members[1].IsMatrix && pushLayout.Members[1].IsRowMajor && pushLayout.Members[1].ByteOffset == 64 && pushLayout.Members[1].MatrixStride == 16 && pushLayout.Members[1].ByteSize == 64);
        Assert.Equal(128, pushLayout.Members[2].ByteOffset);
        Assert.Equal(16, pushLayout.Members[2].ArrayStride);
        Assert.Equal(64, pushLayout.Members[2].ByteSize);
        Assert.Contains(richRefl.DescriptorBindings, static b => b.DescriptorType == VulkanApi.VK_DESCRIPTOR_TYPE_UNIFORM_TEXEL_BUFFER);
        Assert.Contains(richRefl.DescriptorBindings, static b => b.DescriptorType == VulkanApi.VK_DESCRIPTOR_TYPE_STORAGE_TEXEL_BUFFER);
        Assert.Contains(richRefl.DescriptorBindings, static b => b.ImageDim == SpirVDim.Dim1D);
    }

    private static byte[] RenderFullscreenQuad(
        IShaderPreviewDevice device,
        ShaderPreviewStage vsStage,
        ShaderPreviewStage psStage,
        byte[]? cbBytes,
        byte[]? textureBytes,
        int texW,
        int texH,
        PreviewSamplerDesc? samplerDesc,
        int size)
    {
        float[] verts =
        [
            -1f, -1f, 0.5f,
             1f, -1f, 0.5f,
             1f,  1f, 0.5f,
            -1f,  1f, 0.5f
        ];
        uint[] indices = [0, 1, 2, 0, 2, 3];

        using (device.EnterContextScope())
        {
            var rt = device.CreateTexture(new PreviewTextureDesc(
                size, size, PreviewTextureFormat.Rgba8Unorm,
                PreviewTextureUsage.RenderTarget | PreviewTextureUsage.CopySource));
            var vb = device.CreateBuffer(MemoryMarshal.AsBytes(verts.AsSpan()), PreviewBufferKind.Vertex);
            var ib = device.CreateBuffer(MemoryMarshal.AsBytes(indices.AsSpan()), PreviewBufferKind.Index);
            var state = new ShaderPreviewState { Cull = ShaderPreviewCull.Off, ZWrite = false, ZTest = ShaderPreviewDepth.Always };
            var pipe = device.CreateGraphicsPipeline(new PreviewGraphicsPipelineDesc(
                Vertex: vsStage,
                Fragment: psStage,
                State: state,
                VertexAttributes: [new PreviewVertexAttribute("POSITION", 0, 0, 3)],
                VertexStride: 12));

            GpuBufferHandle cb = default;
            GpuTextureHandle tex = default;
            GpuSamplerHandle samp = default;
            try
            {
                device.ClearBindings();
                device.ClearColor(rt, new NumericsVector4(0f, 0f, 0f, 1f));
                device.SetRenderPass(new PreviewRenderPassDesc(rt, default, pipe, 0, 0, size, size));
                if (cbBytes != null)
                {
                    cb = device.CreateBuffer(cbBytes, PreviewBufferKind.Constant);
                    device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, 0, cb);
                }
                if (textureBytes != null)
                {
                    tex = device.CreateTexture(
                        new PreviewTextureDesc(texW, texH, PreviewTextureFormat.Rgba8Unorm, PreviewTextureUsage.ShaderResource),
                        textureBytes,
                        [new PreviewTextureSubresource(0, textureBytes.Length, texW * 4, textureBytes.Length)]);
                    device.SetTexture(ShaderPreviewProgramKind.Pixel, 0, tex);
                }
                if (samplerDesc.HasValue)
                {
                    samp = device.CreateSampler(samplerDesc.Value);
                    device.SetSampler(ShaderPreviewProgramKind.Pixel, 0, samp);
                }
                device.SetGeometry(vb, ib, 12, PreviewPrimitiveTopology.TriangleList);
                device.DrawIndexed(6);
                return device.ReadPixels(rt, size, size, PreviewTextureFormat.Rgba8Unorm);
            }
            finally
            {
                if (samp.IsValid) device.DestroySampler(samp);
                if (tex.IsValid) device.DestroyTexture(tex);
                if (cb.IsValid) device.DestroyBuffer(cb);
                device.DestroyGraphicsPipeline(pipe);
                device.DestroyBuffer(ib);
                device.DestroyBuffer(vb);
                device.DestroyTexture(rt);
            }
        }
    }

    private static void AssertChannelNear(byte actual, float expectedNormalized, string label, int tolerance = 2)
    {
        int expectedByte = Math.Clamp((int)MathF.Round(expectedNormalized * 255f), 0, 255);
        Assert.True(Math.Abs(actual - expectedByte) <= tolerance, $"{label}: expected ~{expectedByte} ({expectedNormalized:F4}), got {actual}.");
    }

    private static void ValidateSpirVWithRealTool(byte[] spirv, string targetEnv, string label)
    {
        Assert.NotEmpty(spirv);
        bool ok = SpirVExternalValidator.TryValidateWithSpirVVal(spirv, targetEnv, out string? diag, out bool toolAvailable);
        Assert.True(toolAvailable, "spirv-val must be installed and available.");
        Assert.True(ok, $"spirv-val failed for {label} ({targetEnv}): {diag}");
    }

    private static VulkanSpirVReflector CreateReflector(uint maxBoundDescriptorSets)
    {
        var limits = new VulkanApi.VkPhysicalDeviceLimits
        {
            MaxPerStageDescriptorSampledImages = 1024u,
            MaxPerStageDescriptorSamplers = 1024u,
            MaxPerStageResources = 1024u,
            MaxBoundDescriptorSets = maxBoundDescriptorSets
        };
        var caps = new PreviewDeviceCapabilities(
            SupportsCompute: true, SupportsAppendBuffer: true, SupportsVertexRenderTargetArrayIndex: true,
            SupportsClipControlZeroToOne: true, SupportsS3tc: true, SupportsRgtc: true, SupportsBptc: true,
            MaxMsaaSamples: 4, IsSoftwareRenderer: false, SupportsNativeSpirV: true, SupportsSeparateSamplers: true);
        return new VulkanSpirVReflector(SpirVConstants.Version15, limits, updateAfterBind: false, caps);
    }

    private static byte[] LoadEmbeddedSpace1Dxil()
    {
        var field = typeof(DxilSm6AndUnity7000ShaderTests).GetField("Space1GzipBase64", BindingFlags.NonPublic | BindingFlags.Static);
        Assert.NotNull(field);
        string b64 = Assert.IsType<string>(field!.GetValue(null));
        using var input = new MemoryStream(Convert.FromBase64String(b64), writable: false);
        using var gz = new GZipStream(input, CompressionMode.Decompress);
        using var output = new MemoryStream();
        gz.CopyTo(output);
        return output.ToArray();
    }

    private static bool TryExtractChunk(ReadOnlySpan<byte> dxbc, ReadOnlySpan<byte> fourCc, out ReadOnlySpan<byte> payload)
    {
        uint count = BinaryPrimitives.ReadUInt32LittleEndian(dxbc[28..32]);
        for (int i = 0; i < count; i++)
        {
            int off = (int)BinaryPrimitives.ReadUInt32LittleEndian(dxbc[(32 + i * 4)..]);
            if (dxbc.Slice(off, 4).SequenceEqual(fourCc))
            {
                int size = (int)BinaryPrimitives.ReadUInt32LittleEndian(dxbc[(off + 4)..]);
                payload = dxbc.Slice(off + 8, size);
                return true;
            }
        }
        payload = default;
        return false;
    }

    private static byte[] BuildReflectorTestSpirV()
    {
        var w = new List<uint>();
        void Emit(uint op, params uint[] args)
        {
            w.Add(((uint)(args.Length + 1) << 16) | op);
            w.AddRange(args);
        }
        void EmitName(uint id, string name)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(name + "\0");
            int wordCount = (bytes.Length + 3) / 4;
            w.Add(((uint)(wordCount + 2) << 16) | SpirVOp.Name);
            w.Add(id);
            for (int i = 0; i < wordCount; i++)
            {
                uint packed = 0u;
                for (int b = 0; b < 4; b++)
                {
                    int idx = i * 4 + b;
                    if (idx < bytes.Length) packed |= (uint)bytes[idx] << (b * 8);
                }
                w.Add(packed);
            }
        }

        const uint tVoid = 1, tFn = 2, tF32 = 3, tVec4 = 4, tMat4 = 5, tU32 = 6, cFour = 7, tArr = 8;
        const uint tPushStruct = 9, tPtrPush = 10, vPush = 11;
        const uint tUniformBufImg = 12, tPtrUniformBufImg = 13, vUniformBuf = 14;
        const uint tStorageBufImg = 15, tPtrStorageBufImg = 16, vStorageBuf = 17;
        const uint tImg1D = 18, tPtrImg1D = 19, vImg1D = 20;
        const uint fnMain = 21, lblEntry = 22;

        w.Add(SpirVConstants.MagicNumber);
        w.Add(SpirVConstants.Version13);
        w.Add(0u);
        w.Add(23u);
        w.Add(0u);

        Emit(SpirVOp.Capability, SpirVCapability.Shader);
        Emit(SpirVOp.Capability, SpirVCapSampled1D);
        Emit(SpirVOp.Capability, SpirVCapSampledBuffer);
        Emit(SpirVOp.Capability, SpirVCapImageBuffer);
        Emit(SpirVOp.MemoryModel, 0u, 1u);
        Emit(SpirVOp.EntryPoint, SpirVExecutionModel.GLCompute, fnMain, 0x6E69616Du, 0u);
        Emit(SpirVOp.ExecutionMode, fnMain, SpirVExecutionMode.LocalSize, 4u, 2u, 1u);

        EmitName(tPushStruct, "PushBlock");
        EmitName(vPush, "pc");
        EmitName(vUniformBuf, "uTexel");
        EmitName(vStorageBuf, "rwTexel");
        EmitName(vImg1D, "tex1d");

        Emit(SpirVOp.Decorate, tArr, SpirVDecoration.ArrayStride, 16u);
        Emit(SpirVOp.Decorate, tPushStruct, SpirVDecoration.Block);
        Emit(SpirVOp.MemberDecorate, tPushStruct, 0u, SpirVDecoration.ColMajor);
        Emit(SpirVOp.MemberDecorate, tPushStruct, 0u, SpirVDecoration.Offset, 0u);
        Emit(SpirVOp.MemberDecorate, tPushStruct, 0u, SpirVDecoration.MatrixStride, 16u);
        Emit(SpirVOp.MemberDecorate, tPushStruct, 1u, SpirVDecoration.RowMajor);
        Emit(SpirVOp.MemberDecorate, tPushStruct, 1u, SpirVDecoration.Offset, 64u);
        Emit(SpirVOp.MemberDecorate, tPushStruct, 1u, SpirVDecoration.MatrixStride, 16u);
        Emit(SpirVOp.MemberDecorate, tPushStruct, 2u, SpirVDecoration.Offset, 128u);

        Emit(SpirVOp.Decorate, vUniformBuf, SpirVDecoration.DescriptorSet, 0u);
        Emit(SpirVOp.Decorate, vUniformBuf, SpirVDecoration.Binding, 0u);
        Emit(SpirVOp.Decorate, vStorageBuf, SpirVDecoration.DescriptorSet, 0u);
        Emit(SpirVOp.Decorate, vStorageBuf, SpirVDecoration.Binding, 1u);
        Emit(SpirVOp.Decorate, vImg1D, SpirVDecoration.DescriptorSet, 1u);
        Emit(SpirVOp.Decorate, vImg1D, SpirVDecoration.Binding, 2u);

        Emit(SpirVOp.TypeVoid, tVoid);
        Emit(SpirVOp.TypeFunction, tFn, tVoid);
        Emit(SpirVOp.TypeFloat, tF32, 32u);
        Emit(SpirVOp.TypeVector, tVec4, tF32, 4u);
        Emit(SpirVOp.TypeMatrix, tMat4, tVec4, 4u);
        Emit(SpirVOp.TypeInt, tU32, 32u, 0u);
        Emit(SpirVOp.Constant, tU32, cFour, 4u);
        Emit(SpirVOp.TypeArray, tArr, tVec4, cFour);
        Emit(SpirVOp.TypeStruct, tPushStruct, tMat4, tMat4, tArr);
        Emit(SpirVOp.TypePointer, tPtrPush, SpirVStorageClass.PushConstant, tPushStruct);
        Emit(SpirVOp.Variable, tPtrPush, vPush, SpirVStorageClass.PushConstant);

        Emit(SpirVOp.TypeImage, tUniformBufImg, tF32, SpirVDim.Buffer, 0u, 0u, 0u, 1u, 0u);
        Emit(SpirVOp.TypePointer, tPtrUniformBufImg, SpirVStorageClass.UniformConstant, tUniformBufImg);
        Emit(SpirVOp.Variable, tPtrUniformBufImg, vUniformBuf, SpirVStorageClass.UniformConstant);

        Emit(SpirVOp.TypeImage, tStorageBufImg, tF32, SpirVDim.Buffer, 0u, 0u, 0u, 2u, SpirVImgFmtRgba32f);
        Emit(SpirVOp.TypePointer, tPtrStorageBufImg, SpirVStorageClass.UniformConstant, tStorageBufImg);
        Emit(SpirVOp.Variable, tPtrStorageBufImg, vStorageBuf, SpirVStorageClass.UniformConstant);

        Emit(SpirVOp.TypeImage, tImg1D, tF32, SpirVDim.Dim1D, 0u, 0u, 0u, 1u, 0u);
        Emit(SpirVOp.TypePointer, tPtrImg1D, SpirVStorageClass.UniformConstant, tImg1D);
        Emit(SpirVOp.Variable, tPtrImg1D, vImg1D, SpirVStorageClass.UniformConstant);

        Emit(SpirVOp.Function, tVoid, fnMain, 0u, tFn);
        Emit(SpirVOp.Label, lblEntry);
        Emit(SpirVOp.Return);
        Emit(SpirVOp.FunctionEnd);

        byte[] bytes = new byte[w.Count * 4];
        for (int i = 0; i < w.Count; i++)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(i * 4, 4), w[i]);
        }
        return bytes;
    }

    private readonly struct TestConstantResolver(
        Dictionary<string, NumericsMatrix4x4> matrices,
        Dictionary<string, NumericsVector4> vectors,
        Dictionary<string, int> ints) : IConstantValueResolver
    {
        public NumericsMatrix4x4 ResolveMatrix(string name, int arraySize, int element)
        {
            string key = arraySize > 1 ? $"{name}[{element}]" : name;
            return matrices.TryGetValue(key, out var m) ? m : NumericsMatrix4x4.Identity;
        }

        public NumericsVector4 ResolveVector(string name, int arraySize, int element)
        {
            string key = arraySize > 1 ? $"{name}[{element}]" : name;
            return vectors.TryGetValue(key, out var v) ? v : NumericsVector4.Zero;
        }

        public bool TryResolveInt32(string name, int arraySize, int element, out int value)
        {
            string key = arraySize > 1 ? $"{name}[{element}]" : name;
            return ints.TryGetValue(key, out value);
        }
    }

    [DllImport("d3dcompiler_47.dll", CallingConvention = CallingConvention.Winapi, ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int D3DCompile(
        byte[] srcData, nuint srcDataSize, nint sourceName, nint defines, nint include,
        [MarshalAs(UnmanagedType.LPStr)] string entrypoint, [MarshalAs(UnmanagedType.LPStr)] string target,
        uint flags1, uint flags2, out nint code, out nint errorMsgs);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate nint BlobGetBufferPointerProc(nint blob);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate nuint BlobGetBufferSizeProc(nint blob);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate uint ComReleaseProc(nint obj);

    private static byte[] CompileHlslDxbc(string hlsl, string entry, string target)
    {
        byte[] src = Encoding.UTF8.GetBytes(hlsl);
        int hr = D3DCompile(src, (nuint)src.Length, 0, 0, 0, entry, target, 0, 0, out nint code, out nint err);
        try
        {
            if (hr < 0 || code == 0)
            {
                string msg = err != 0 ? Encoding.UTF8.GetString(ReadComBlob(err)) : $"0x{hr:X8}";
                throw new InvalidOperationException($"D3DCompile({target}) failed: {msg}");
            }
            return ReadComBlob(code);
        }
        finally
        {
            ReleaseCom(err);
            ReleaseCom(code);
        }
    }

    private static byte[] ReadComBlob(nint blob)
    {
        nint vtbl = Marshal.ReadIntPtr(blob);
        var getPtr = Marshal.GetDelegateForFunctionPointer<BlobGetBufferPointerProc>(Marshal.ReadIntPtr(vtbl, 3 * IntPtr.Size));
        var getSize = Marshal.GetDelegateForFunctionPointer<BlobGetBufferSizeProc>(Marshal.ReadIntPtr(vtbl, 4 * IntPtr.Size));
        nint ptr = getPtr(blob);
        int len = checked((int)getSize(blob));
        if (ptr == 0 || len == 0) return [];
        byte[] data = new byte[len];
        Marshal.Copy(ptr, data, 0, len);
        return data;
    }

    private static void ReleaseCom(nint obj)
    {
        if (obj == 0) return;
        nint vtbl = Marshal.ReadIntPtr(obj);
        var release = Marshal.GetDelegateForFunctionPointer<ComReleaseProc>(Marshal.ReadIntPtr(vtbl, 2 * IntPtr.Size));
        _ = release(obj);
    }
}

#nullable enable
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Text;
using System.Threading;
using AssetStudio.Avalonia.Services.Dxbc;
using AssetStudio.Avalonia.Services.Pipelines;
using AssetStudio.Avalonia.Services.Shaders.Caching;

namespace AssetStudio.Avalonia.Services;

internal static class D3D12GpuDrivenShaders
{
    internal const string InstanceIdSemanticName = "AS_INSTID";
    internal const int InstanceIdInputSlot = 4;
    internal const int FallbackMdiCommandUIntStride = 6;
    internal const int FallbackMdiCommandByteStride = 24;

    private const uint FourCcDxbc = 0x43425844u;
    private const uint FourCcIsgn = 0x4E475349u;
    private const uint FourCcIsg1 = 0x31475349u;
    private const uint FourCcShex = 0x58454853u;
    private const uint FourCcShdr = 0x52444853u;
    private const uint FourCcDxil = 0x4C495844u;
    private const uint SystemValueInstanceId = 8u;
    private const uint ComponentTypeUInt32 = 1u;

    internal static byte[] CompileFallbackPbrMdiVs(int shaderModel, bool extended, CancellationToken token)
    {
        string cacheKey = extended ? "fallback-mdi-vs-ext" : "fallback-mdi-vs-std";
        var cache = ShaderArtifactShareHub.Default.GetOrCreateCache<(string Key, int Model), byte[]>("dx12.gpuDriven.shaders");
        if (cache.TryGet((cacheKey, shaderModel), out var cached))
        {
            return cached;
        }

        string hlsl = BuildFallbackPbrMdiVsHlsl(extended);
        byte[] compiled = D3D12ShaderCompiler.Compile(
            hlsl,
            "FallbackPbrMdiVs",
            ShaderPreviewProgramKind.Vertex,
            shaderModel,
            minimumShaderModel: shaderModel >= 0x66 ? 0x66 : 0x60,
            token);
        return cache.GetOrAdd((cacheKey, shaderModel), _ => compiled, static blob => blob.LongLength);
    }

    internal static byte[] CompileFallbackPbrMdiPs(int shaderModel, bool bindless, bool extended, CancellationToken token)
    {
        bool useHelperLaneGuard = shaderModel >= 0x66;
        string cacheKey = (bindless, extended, useHelperLaneGuard) switch
        {
            (true, true, _) => "fallback-mdi-ps-bindless-ext",
            (true, false, _) => "fallback-mdi-ps-bindless-std",
            (false, true, true) => "fallback-mdi-ps-bound-ext-sm66",
            (false, false, true) => "fallback-mdi-ps-bound-std-sm66",
            (false, true, false) => "fallback-mdi-ps-bound-ext",
            (false, false, false) => "fallback-mdi-ps-bound-std"
        };
        var cache = ShaderArtifactShareHub.Default.GetOrCreateCache<(string Key, int Model), byte[]>("dx12.gpuDriven.shaders");
        if (cache.TryGet((cacheKey, shaderModel), out var cached))
        {
            return cached;
        }

        string hlsl = BuildFallbackPbrMdiPsHlsl(bindless, extended, useHelperLaneGuard);
        byte[] compiled = D3D12ShaderCompiler.Compile(
            hlsl,
            "FallbackPbrMdiPs",
            ShaderPreviewProgramKind.Pixel,
            shaderModel,
            minimumShaderModel: (bindless || useHelperLaneGuard) ? 0x66 : 0x60,
            token);
        return cache.GetOrAdd((cacheKey, shaderModel), _ => compiled, static blob => blob.LongLength);
    }

    internal static byte[] CompileCompactVisibleIndirectDrawsCs(int shaderModel, bool useWaveOps, CancellationToken token)
    {
        string cacheKey = useWaveOps ? "compact-indirect-cs-wave" : "compact-indirect-cs-shared";
        var cache = ShaderArtifactShareHub.Default.GetOrCreateCache<(string Key, int Model), byte[]>("dx12.gpuDriven.shaders");
        if (cache.TryGet((cacheKey, shaderModel), out var cached))
        {
            return cached;
        }

        string hlsl = BuildCompactVisibleIndirectDrawsCsHlsl(useWaveOps);
        byte[] compiled = D3D12ShaderCompiler.Compile(
            hlsl,
            "CSCompactVisibleIndirectDraws",
            ShaderPreviewProgramKind.Compute,
            shaderModel,
            minimumShaderModel: 0x60,
            token);
        return cache.GetOrAdd((cacheKey, shaderModel), _ => compiled, static blob => blob.LongLength);
    }

    internal static byte[] CompileBuildHiZMsaaCs(int shaderModel, CancellationToken token)
    {
        const string cacheKey = "hiz-build-msaa-cs";
        var cache = ShaderArtifactShareHub.Default.GetOrCreateCache<(string Key, int Model), byte[]>("dx12.gpuDriven.shaders");
        if (cache.TryGet((cacheKey, shaderModel), out var cached))
        {
            return cached;
        }

        byte[] compiled = D3D12ShaderCompiler.Compile(
            BuildHiZMsaaCsHlsl(),
            "CSBuildHiZMsaa",
            ShaderPreviewProgramKind.Compute,
            shaderModel,
            minimumShaderModel: 0x60,
            token);
        return cache.GetOrAdd((cacheKey, shaderModel), _ => compiled, static blob => blob.LongLength);
    }

    internal static bool TryPatchDxbcInstanceIdToVertexInput(byte[] dxbcBytes, out byte[] patchedDxbc)
    {
        patchedDxbc = Array.Empty<byte>();
        if (dxbcBytes == null || dxbcBytes.Length < 32)
        {
            return false;
        }
        if (BinaryPrimitives.ReadUInt32LittleEndian(dxbcBytes.AsSpan(0, 4)) != FourCcDxbc)
        {
            return false;
        }
        uint declaredSize = BinaryPrimitives.ReadUInt32LittleEndian(dxbcBytes.AsSpan(24, 4));
        uint chunkCount = BinaryPrimitives.ReadUInt32LittleEndian(dxbcBytes.AsSpan(28, 4));
        if (declaredSize != (uint)dxbcBytes.Length || chunkCount == 0u || 32UL + chunkCount * 4UL > (ulong)dxbcBytes.Length)
        {
            return false;
        }

        var chunks = new List<(uint FourCc, byte[] Payload)>((int)chunkCount);
        int isgnIdx = -1;
        int codeIdx = -1;

        for (int i = 0; i < (int)chunkCount; i++)
        {
            uint offset = BinaryPrimitives.ReadUInt32LittleEndian(dxbcBytes.AsSpan(32 + i * 4, 4));
            if (offset < 32u + chunkCount * 4u || offset > (uint)dxbcBytes.Length - 8u)
            {
                return false;
            }
            uint fourCc = BinaryPrimitives.ReadUInt32LittleEndian(dxbcBytes.AsSpan((int)offset, 4));
            uint size = BinaryPrimitives.ReadUInt32LittleEndian(dxbcBytes.AsSpan((int)offset + 4, 4));
            if (size > (uint)dxbcBytes.Length - offset - 8u)
            {
                return false;
            }
            if (fourCc is FourCcDxil or FourCcIsg1)
            {
                return false;
            }
            var payload = new byte[size];
            if (size > 0u)
            {
                Buffer.BlockCopy(dxbcBytes, (int)offset + 8, payload, 0, (int)size);
            }
            if (fourCc == FourCcIsgn)
            {
                isgnIdx = i;
            }
            else if (fourCc is FourCcShex or FourCcShdr)
            {
                codeIdx = i;
            }
            chunks.Add((fourCc, payload));
        }

        if (isgnIdx < 0 || codeIdx < 0)
        {
            return false;
        }

        byte[] origIsgn = chunks[isgnIdx].Payload;
        if (origIsgn.Length < 8)
        {
            return false;
        }
        uint elemCount = BinaryPrimitives.ReadUInt32LittleEndian(origIsgn.AsSpan(0, 4));
        if (elemCount == 0u || 8UL + elemCount * 24UL > (ulong)origIsgn.Length)
        {
            return false;
        }

        int instEntryIdx = -1;
        uint instRegister = 0u;
        for (int i = 0; i < (int)elemCount; i++)
        {
            int off = 8 + i * 24;
            uint sysVal = BinaryPrimitives.ReadUInt32LittleEndian(origIsgn.AsSpan(off + 8, 4));
            if (sysVal == SystemValueInstanceId)
            {
                if (instEntryIdx >= 0)
                {
                    return false;
                }
                byte mask = origIsgn[off + 20];
                if (mask != 0x1)
                {
                    return false;
                }
                instEntryIdx = i;
                instRegister = BinaryPrimitives.ReadUInt32LittleEndian(origIsgn.AsSpan(off + 16, 4));
            }
        }

        if (instEntryIdx < 0)
        {
            return false;
        }

        for (int i = 0; i < (int)elemCount; i++)
        {
            if (i == instEntryIdx)
            {
                continue;
            }
            int off = 8 + i * 24;
            uint reg = BinaryPrimitives.ReadUInt32LittleEndian(origIsgn.AsSpan(off + 16, 4));
            if (reg == instRegister)
            {
                return false;
            }
        }

        byte[] origCode = chunks[codeIdx].Payload;
        if (origCode.Length < 8 || (origCode.Length & 3) != 0)
        {
            return false;
        }
        int wordCount = origCode.Length >> 2;
        uint programVersion = BinaryPrimitives.ReadUInt32LittleEndian(origCode.AsSpan(0, 4));
        uint stageKind = programVersion >> 16;
        uint declaredWords = BinaryPrimitives.ReadUInt32LittleEndian(origCode.AsSpan(4, 4));
        if (stageKind != 1u || declaredWords != (uint)wordCount)
        {
            return false;
        }

        var outWords = new List<uint>(wordCount);
        outWords.Add(programVersion);
        outWords.Add(0u);

        int patchedDecls = 0;
        for (int pos = 2; pos < wordCount;)
        {
            uint token = BinaryPrimitives.ReadUInt32LittleEndian(origCode.AsSpan(pos * 4, 4));
            uint op = token & 0x7FFu;
            uint len = op == DxbcOpcode.CustomData && pos + 1 < wordCount
                ? BinaryPrimitives.ReadUInt32LittleEndian(origCode.AsSpan((pos + 1) * 4, 4))
                : (token >> 24) & 0x7Fu;
            if (len == 0u || pos + (int)len > wordCount)
            {
                return false;
            }

            if (op == DxbcOpcode.DclInputSgv && len == 4u && (token & 0x80000000u) == 0u)
            {
                uint opnd = BinaryPrimitives.ReadUInt32LittleEndian(origCode.AsSpan((pos + 1) * 4, 4));
                uint reg = BinaryPrimitives.ReadUInt32LittleEndian(origCode.AsSpan((pos + 2) * 4, 4));
                uint sysVal = BinaryPrimitives.ReadUInt32LittleEndian(origCode.AsSpan((pos + 3) * 4, 4));
                if (reg == instRegister && sysVal == SystemValueInstanceId)
                {
                    outWords.Add((3u << 24) | DxbcOpcode.DclInput);
                    outWords.Add(opnd);
                    outWords.Add(reg);
                    patchedDecls++;
                    pos += (int)len;
                    continue;
                }
            }

            for (int w = 0; w < (int)len; w++)
            {
                outWords.Add(BinaryPrimitives.ReadUInt32LittleEndian(origCode.AsSpan((pos + w) * 4, 4)));
            }
            pos += (int)len;
        }

        if (patchedDecls != 1)
        {
            return false;
        }

        outWords[1] = checked((uint)outWords.Count);
        var patchedCode = new byte[outWords.Count * 4];
        for (int i = 0; i < outWords.Count; i++)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(patchedCode.AsSpan(i * 4, 4), outWords[i]);
        }

        byte[] newNameBytes = Encoding.ASCII.GetBytes(InstanceIdSemanticName + "\0");
        int nameOffset = origIsgn.Length;
        int paddedIsgnLen = (origIsgn.Length + newNameBytes.Length + 3) & ~3;
        var patchedIsgn = new byte[paddedIsgnLen];
        Buffer.BlockCopy(origIsgn, 0, patchedIsgn, 0, origIsgn.Length);
        Buffer.BlockCopy(newNameBytes, 0, patchedIsgn, nameOffset, newNameBytes.Length);
        for (int p = origIsgn.Length + newNameBytes.Length; p < paddedIsgnLen; p++)
        {
            patchedIsgn[p] = 0xAB;
        }

        int entryOff = 8 + instEntryIdx * 24;
        BinaryPrimitives.WriteUInt32LittleEndian(patchedIsgn.AsSpan(entryOff + 0, 4), checked((uint)nameOffset));
        BinaryPrimitives.WriteUInt32LittleEndian(patchedIsgn.AsSpan(entryOff + 4, 4), 0u);
        BinaryPrimitives.WriteUInt32LittleEndian(patchedIsgn.AsSpan(entryOff + 8, 4), 0u);
        BinaryPrimitives.WriteUInt32LittleEndian(patchedIsgn.AsSpan(entryOff + 12, 4), ComponentTypeUInt32);

        chunks[isgnIdx] = (chunks[isgnIdx].FourCc, patchedIsgn);
        chunks[codeIdx] = (chunks[codeIdx].FourCc, patchedCode);

        int headerBytes = 32 + chunks.Count * 4;
        int totalBytes = headerBytes;
        for (int i = 0; i < chunks.Count; i++)
        {
            totalBytes += 8 + chunks[i].Payload.Length;
        }

        var result = new byte[totalBytes];
        BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(0, 4), FourCcDxbc);
        BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(20, 4), 1u);
        BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(24, 4), checked((uint)totalBytes));
        BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(28, 4), checked((uint)chunks.Count));

        int cursor = headerBytes;
        for (int i = 0; i < chunks.Count; i++)
        {
            var entry = chunks[i];
            BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(32 + i * 4, 4), checked((uint)cursor));
            BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(cursor, 4), entry.FourCc);
            BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(cursor + 4, 4), checked((uint)entry.Payload.Length));
            if (entry.Payload.Length > 0)
            {
                Buffer.BlockCopy(entry.Payload, 0, result, cursor + 8, entry.Payload.Length);
            }
            cursor += 8 + entry.Payload.Length;
        }

        UrpRenderPipelineProvider.ComputeDxbcChecksum(result, result.AsSpan(4, 16));
        patchedDxbc = result;
        return true;
    }

    private static string BuildDrawDataStructHlsl(bool extended)
    {
        var sb = new StringBuilder(1024);
        sb.AppendLine("struct FallbackMdiDrawData");
        sb.AppendLine("{");
        sb.AppendLine("    row_major float4x4 ObjectToWorld;");
        sb.AppendLine("    row_major float4x4 WorldToObject;");
        sb.AppendLine("    float4 WorldTransformParams;");
        sb.AppendLine("    float4 LightmapST;");
        sb.AppendLine("    float4 BaseColor;");
        sb.AppendLine("    float4 EmissionColor;");
        sb.AppendLine("    float4 UvScaleOffset;");
        sb.AppendLine("    float4 PbrParams;");
        sb.AppendLine("    float  AlphaCutoff;");
        sb.AppendLine("    uint   MaskMode;");
        sb.AppendLine("    uint   SurfaceFlags;");
        sb.AppendLine("    float  LightmapHdrScale;");
        sb.AppendLine("    uint   BaseMapIdx;");
        sb.AppendLine("    uint   NormalMapIdx;");
        sb.AppendLine("    uint   MaskMapIdx;");
        sb.AppendLine("    uint   EmissionMapIdx;");
        sb.AppendLine("    uint   LightmapIdx;");
        sb.AppendLine("    uint   LightmapDirIdx;");
        sb.AppendLine("    uint   ShadowMaskIdx;");
        if (extended)
        {
            sb.AppendLine("    uint   DetailAlbedoMapIdx;");
            sb.AppendLine("    uint   DetailNormalMapIdx;");
            sb.AppendLine("    uint   HeightMapIdx;");
            sb.AppendLine("    uint   Pad0;");
            sb.AppendLine("    uint   Pad1;");
            sb.AppendLine("    float4 NormalUvScaleOffset;");
            sb.AppendLine("    float4 MaskUvScaleOffset;");
            sb.AppendLine("    float4 EmissionUvScaleOffset;");
            sb.AppendLine("    float4 DetailUvScaleOffset;");
            sb.AppendLine("    float4 HeightUvScaleOffset;");
            sb.AppendLine("    float4 MetallicAoRemap;");
            sb.AppendLine("    float4 SmoothnessDetailParams;");
            sb.AppendLine("    float4 SpecularColorAndParallax;");
            sb.AppendLine("    float4 CoatAnisoTransmission;");
            sb.AppendLine("    float4 SubsurfaceColorAndMask;");
            sb.AppendLine("    float  Ior;");
            sb.AppendLine("    float  HeightScale;");
            sb.AppendLine("    uint   ExtendedFlags;");
            sb.AppendLine("    uint   ExtendedReserved0;");
        }
        else
        {
            sb.AppendLine("    uint   Pad;");
        }
        sb.AppendLine("};");
        return sb.ToString();
    }

    private static string BuildSceneFrameCbHlsl() => """
cbuffer SceneFrameCb : register(b0)
{
    row_major float4x4 ViewProj;
    float4 CameraPos;
    float4 MainLightDir;
    float4 MainLightColor;
    float4 MainLightShadowParams;
    row_major float4x4 MainLightWorldToShadow;
    float4 MainLightShadowmapSize;
    float4 FogParams;
    float4 FogColor;
    float4 SHAr;
    float4 SHAg;
    float4 SHAb;
    float4 SHBr;
    float4 SHBg;
    float4 SHBb;
    float4 SHC;
    float4 SpecCubeHdr;
    int4   AdditionalLightCount;
    float4 AdditionalLightPos[16];
    float4 AdditionalLightColor[16];
    float4 AdditionalLightAtten[16];
    float4 AdditionalLightSpotDir[16];
};
""";

    private static string BuildFallbackPbrMdiVsHlsl(bool extended)
    {
        var sb = new StringBuilder(2048);
        sb.AppendLine(BuildSceneFrameCbHlsl());
        sb.AppendLine("cbuffer MdiDrawRoot : register(b0, space999)");
        sb.AppendLine("{");
        sb.AppendLine("    uint DrawDataBase;");
        sb.AppendLine("};");
        sb.AppendLine(BuildDrawDataStructHlsl(extended));
        sb.AppendLine("StructuredBuffer<FallbackMdiDrawData> DrawDataBuffer : register(t10);");
        sb.AppendLine("""
struct VsIn
{
    float4 posOS        : POSITION;
    float4 normalOS     : NORMAL;
    float4 tangentOS    : TANGENT;
    float4 color        : COLOR;
    float4 uv0          : TEXCOORD0;
    float4 uv1          : TEXCOORD1;
    float4 blendWeights : BLENDWEIGHT;
    uint4  blendIndices : BLENDINDICES;
    uint   instanceId   : SV_InstanceID;
};

struct VsOut
{
    float4 posCS     : SV_Position;
    float3 posWS     : TEXCOORD0;
    float3 normalWS  : TEXCOORD1;
    float4 tangentWS : TEXCOORD2;
    float4 color     : TEXCOORD3;
    float4 uvs       : TEXCOORD4;
    nointerpolation uint drawIndex : TEXCOORD5;
};

VsOut FallbackPbrMdiVs(VsIn input)
{
    VsOut o;
    uint drawIdx = DrawDataBase + input.instanceId;
    float4x4 objToWorld = DrawDataBuffer[drawIdx].ObjectToWorld;
    float4x4 worldToObj = DrawDataBuffer[drawIdx].WorldToObject;
    float4 uvSt = DrawDataBuffer[drawIdx].UvScaleOffset;
    float4 lmSt = DrawDataBuffer[drawIdx].LightmapST;
    float4 posWS = mul(float4(input.posOS.xyz, 1.0), objToWorld);

    float3 nWS = mul((float3x3)worldToObj, input.normalOS.xyz);
    float nLenSq = dot(nWS, nWS);
    o.normalWS = (nLenSq > 1e-8) ? (nWS * rsqrt(nLenSq)) : float3(0.0, 1.0, 0.0);

    o.posCS = mul(posWS, ViewProj);
    o.posWS = posWS.xyz;

    float3 tWS = mul(input.tangentOS.xyz, (float3x3)objToWorld);
    float tLenSq = dot(tWS, tWS);
    o.tangentWS = float4((tLenSq > 1e-8) ? (tWS * rsqrt(tLenSq)) : float3(0.0, 0.0, 0.0), input.tangentOS.w);

    o.color = input.color;
    o.uvs = float4(
        input.uv0.xy * uvSt.xy + uvSt.zw,
        input.uv1.xy * lmSt.xy + lmSt.zw);
    o.drawIndex = drawIdx;
    return o;
}
""");
        return sb.ToString();
    }

    private static string BuildFallbackPbrMdiPsHlsl(bool bindless, bool extended, bool useHelperLaneGuard)
    {
        var sb = new StringBuilder(16384);
        sb.AppendLine("""
static const float PI = 3.14159265359;
static const float INV_PI = 0.31830988618;

static const uint FLAG_ALPHA_CLIP          = 1u << 0;
static const uint FLAG_HAS_NORMAL          = 1u << 1;
static const uint FLAG_HAS_MASK            = 1u << 2;
static const uint FLAG_HAS_EMISSION        = 1u << 3;
static const uint FLAG_HAS_LIGHTMAP        = 1u << 4;
static const uint FLAG_UNLIT               = 1u << 5;
static const uint FLAG_TOON                = 1u << 6;
static const uint FLAG_RECEIVE_SHADOWS     = 1u << 7;
static const uint FLAG_WATER               = 1u << 8;
static const uint FLAG_HAS_DIR_LM          = 1u << 9;
static const uint FLAG_HAS_SHADOWMASK      = 1u << 10;
static const uint FLAG_FOG_LINEAR          = 1u << 11;
static const uint FLAG_FOG_EXP             = 1u << 12;
static const uint FLAG_FOG_EXP2            = 1u << 13;
static const uint FLAG_DOUBLE_SIDED        = 1u << 14;
static const uint FLAG_USE_VERTEX_COLOR    = 1u << 15;
static const uint FLAG_BUILTIN_STANDARD    = 1u << 16;
static const uint FLAG_SPECULAR_WORKFLOW   = 1u << 17;
static const uint FLAG_NORMAL_DXT5NM       = 1u << 18;
static const uint FLAG_NORMAL_OBJECT_SPACE = 1u << 19;
static const uint FLAG_NORMAL_FLIP_GREEN   = 1u << 20;
static const uint FLAG_SMOOTHNESS_FROM_ALBEDO = 1u << 21;
static const uint FLAG_HAS_DETAIL_ALBEDO   = 1u << 22;
static const uint FLAG_HAS_DETAIL_NORMAL   = 1u << 23;
static const uint FLAG_HAS_HEIGHT          = 1u << 24;
static const uint FLAG_HAS_CLEAR_COAT      = 1u << 25;
static const uint FLAG_HAS_ANISOTROPY      = 1u << 26;
static const uint FLAG_HAS_TRANSMISSION    = 1u << 27;
static const uint FLAG_HAS_SUBSURFACE      = 1u << 28;
static const uint FLAG_DETAIL_USES_UV1     = 1u << 29;
static const uint FLAG_BASE_USES_UV1       = 1u << 30;
static const uint FLAG_LIGHTMAP_RGBM       = 1u << 31;

static const uint EXT_FLAG_HAS_NORMAL_ST         = 1u << 0;
static const uint EXT_FLAG_HAS_MASK_ST           = 1u << 1;
static const uint EXT_FLAG_HAS_EMISSION_ST       = 1u << 2;
static const uint EXT_FLAG_HAS_DETAIL_ST         = 1u << 3;
static const uint EXT_FLAG_HAS_HEIGHT_ST         = 1u << 4;
static const uint EXT_FLAG_HAS_METALLIC_REMAP    = 1u << 5;
static const uint EXT_FLAG_HAS_AO_REMAP          = 1u << 6;
static const uint EXT_FLAG_HAS_SMOOTHNESS_REMAP  = 1u << 7;
static const uint EXT_FLAG_HAS_DETAIL_SCALES     = 1u << 8;
static const uint EXT_FLAG_DETAIL_NORMAL_DXT5NM  = 1u << 12;
static const uint EXT_FLAG_DETAIL_NORMAL_FLIP_G  = 1u << 13;
""");
        sb.AppendLine(BuildSceneFrameCbHlsl());
        sb.AppendLine("""
cbuffer FallbackCascadeCb : register(b8)
{
    row_major float4x4 CascadeWorldToShadow[4];
    float4 CascadeSplitSpheres[4];
    float4 CascadeSplitSqRadii;
    float4 CascadeBorders;
    float4 CascadeParams;
    float4 ExtraLightsMeta;
};

cbuffer FallbackProbeCb : register(b9)
{
    float4 SpecCube0BoxMin;
    float4 SpecCube0BoxMax;
    float4 SpecCube0ProbePos;
    float4 SpecCube0Rotation;
    float4 SpecCube0Hdr;
    float4 SpecCube1BoxMin;
    float4 SpecCube1BoxMax;
    float4 SpecCube1ProbePos;
    float4 SpecCube1Rotation;
    float4 SpecCube1Hdr;
    float4 SkySpecCubeHdr;
    float4 ProbeBlendParams;
    float4 FogForwardAndMode;
};

struct FallbackExtraLight
{
    float4 posRange;
    float4 colorType;
    float4 attenFlags;
    float4 spotDir;
    uint4  masks;
};
""");
        sb.AppendLine(BuildDrawDataStructHlsl(extended));
        sb.AppendLine("StructuredBuffer<FallbackMdiDrawData> DrawDataBuffer : register(t10);");
        sb.AppendLine("StructuredBuffer<FallbackExtraLight> ExtraLights : register(t41);");
        if (!bindless)
        {
            sb.AppendLine("Texture2D    BaseMap            : register(t0);");
            sb.AppendLine("Texture2D    NormalMap          : register(t1);");
            sb.AppendLine("Texture2D    MaskMap            : register(t2);");
            sb.AppendLine("Texture2D    EmissionMap        : register(t3);");
            sb.AppendLine("Texture2D    LightmapTex        : register(t6);");
            sb.AppendLine("Texture2D    LightmapDirTex     : register(t7);");
            sb.AppendLine("Texture2D    ShadowMaskTex      : register(t8);");
            if (extended)
            {
                sb.AppendLine("Texture2D    DetailAlbedoMap    : register(t38);");
                sb.AppendLine("Texture2D    DetailNormalMap    : register(t39);");
                sb.AppendLine("Texture2D    HeightMap          : register(t40);");
            }
        }
        sb.AppendLine("""
Texture2D    MainLightShadowmap : register(t4);
TextureCube  SpecCube0          : register(t5);
TextureCube  SpecCube1          : register(t42);
TextureCube  SkySpecCube        : register(t43);

SamplerState           LinearSampler       : register(s0);
SamplerComparisonState ShadowCmpSampler    : register(s1);
SamplerState           LinearClampSampler  : register(s2);
SamplerState           NormalSampler       : register(s3);
SamplerState           MaskSampler         : register(s4);
SamplerState           EmissionSampler     : register(s5);
SamplerState           DetailAlbedoSampler : register(s6);
SamplerState           DetailNormalSampler : register(s7);
SamplerState           HeightSampler       : register(s8);

struct VsOut
{
    float4 posCS     : SV_Position;
    float3 posWS     : TEXCOORD0;
    float3 normalWS  : TEXCOORD1;
    float4 tangentWS : TEXCOORD2;
    float4 color     : TEXCOORD3;
    float4 uvs       : TEXCOORD4;
    nointerpolation uint drawIndex : TEXCOORD5;
};

float3 EvaluateAmbientSH(float3 normalWS)
{
    float4 n = float4(normalWS, 1.0);
    float3 x1;
    x1.r = dot(SHAr, n);
    x1.g = dot(SHAg, n);
    x1.b = dot(SHAb, n);

    float4 vB = n.xyzz * n.yzzx;
    float3 x2;
    x2.r = dot(SHBr, vB);
    x2.g = dot(SHBg, vB);
    x2.b = dot(SHBb, vB);

    float vC = n.x * n.x - n.y * n.y;
    float3 x3 = SHC.rgb * vC;
    return max(x1 + x2 + x3, float3(0.0, 0.0, 0.0));
}

float SampleShadow5x5Tent(float3 shadowCoord, float2 texelSize, bool soft, float4 uvBounds)
{
    if (shadowCoord.x < uvBounds.x - 0.5 * texelSize.x || shadowCoord.x > uvBounds.z + 0.5 * texelSize.x ||
        shadowCoord.y < uvBounds.y - 0.5 * texelSize.y || shadowCoord.y > uvBounds.w + 0.5 * texelSize.y ||
        shadowCoord.z <= 0.0 || shadowCoord.z >= 1.0)
    {
        return 1.0;
    }

    if (!soft)
    {
        return MainLightShadowmap.SampleCmpLevelZero(ShadowCmpSampler, clamp(shadowCoord.xy, uvBounds.xy, uvBounds.zw), shadowCoord.z);
    }

    static const float w[5] = { 1.0, 4.0, 6.0, 4.0, 1.0 };
    float s = 0.0;
    [unroll]
    for (int y = -2; y <= 2; y++)
    {
        float wy = w[y + 2];
        [unroll]
        for (int x = -2; x <= 2; x++)
        {
            float2 tapUv = clamp(shadowCoord.xy + float2((float)x * texelSize.x, (float)y * texelSize.y), uvBounds.xy, uvBounds.zw);
            s += (wy * w[x + 2]) * MainLightShadowmap.SampleCmpLevelZero(ShadowCmpSampler, tapUv, shadowCoord.z);
        }
    }
    return s * (1.0 / 256.0);
}

float4 ComputeCascadeTileBounds(int cascadeIndex, int cascadeCount, float2 texelSize)
{
    uint cols = (cascadeCount >= 2) ? 2u : 1u;
    uint rows = (cascadeCount >= 3) ? 2u : 1u;
    uint idx = (uint)max(0, cascadeIndex);
    float fCols = (float)cols;
    float fRows = (float)rows;
    float col = (float)(idx % cols);
    float row = (float)(idx / cols);
    float2 tileMin = float2(col / fCols, row / fRows);
    float2 tileMax = float2((col + 1.0) / fCols, (row + 1.0) / fRows);
    float2 halfTexel = 0.5 * texelSize;
    return float4(tileMin + halfTexel, tileMax - halfTexel);
}

float SampleCascadeShadow(float3 posWS, float2 texelSize, bool soft, out float shadowFade)
{
    shadowFade = 1.0;
    float result = 1.0;
    int count = (int)CascadeParams.x;
    if (count <= 1)
    {
        float3 delta = posWS - CameraPos.xyz;
        shadowFade = saturate(dot(delta, delta) * MainLightShadowParams.z + MainLightShadowParams.w);
        float4 shadowH = mul(float4(posWS, 1.0), MainLightWorldToShadow);
        float3 shadowCoord = shadowH.xyz / max(abs(shadowH.w), 1e-6);
        float4 fullBounds = float4(0.5 * texelSize, 1.0 - 0.5 * texelSize);
        result = SampleShadow5x5Tent(shadowCoord, texelSize, soft, fullBounds);
    }
    else
    {
        count = min(count, 4);
        int selected = -1;
        float ratioSq = 0.0;
        [unroll]
        for (int c = 0; c < 4; c++)
        {
            if (c < count && selected < 0)
            {
                float3 delta = posWS - CascadeSplitSpheres[c].xyz;
                float distSq = dot(delta, delta);
                float radSq = CascadeSplitSqRadii[c];
                if (radSq > 1e-6 && distSq <= radSq)
                {
                    selected = c;
                    ratioSq = distSq / radSq;
                }
            }
        }

        if (selected >= 0)
        {
            float3 camDelta = posWS - CameraPos.xyz;
            shadowFade = saturate(dot(camDelta, camDelta) * CascadeParams.z + CascadeParams.w);
            float4 h0 = mul(float4(posWS, 1.0), CascadeWorldToShadow[selected]);
            float3 sc0 = h0.xyz / max(abs(h0.w), 1e-6);
            float s0 = SampleShadow5x5Tent(sc0, texelSize, soft, ComputeCascadeTileBounds(selected, count, texelSize));

            float border = CascadeBorders[selected];
            if (border > 1e-4 && selected + 1 < count)
            {
                float t = saturate((ratioSq - (1.0 - border)) / border);
                if (t > 0.0)
                {
                    float4 h1 = mul(float4(posWS, 1.0), CascadeWorldToShadow[selected + 1]);
                    float3 sc1 = h1.xyz / max(abs(h1.w), 1e-6);
                    float s1 = SampleShadow5x5Tent(sc1, texelSize, soft, ComputeCascadeTileBounds(selected + 1, count, texelSize));
                    s0 = lerp(s0, s1, t);
                }
            }
            result = s0;
        }
    }
    return result;
}

float Pow5(float x)
{
    float x2 = x * x;
    return x2 * x2 * x;
}

float3 FallbackSrgbToLinear(float3 srgb)
{
    float3 c = max(srgb, float3(0.0, 0.0, 0.0));
    float3 lo = c / 12.92;
    float3 hi = pow(max((c + 0.055) / 1.055, float3(0.0, 0.0, 0.0)), float3(2.4, 2.4, 2.4));
    return float3(
        (c.r <= 0.04045) ? lo.r : hi.r,
        (c.g <= 0.04045) ? lo.g : hi.g,
        (c.b <= 0.04045) ? lo.b : hi.b);
}

float3 EvaluateDirectPbr(float3 N, float3 V, float3 L, float3 lightColor, float3 diffuseColor, float3 f0,
                         float perceptualRoughness, float roughness, float NdotV, uint surfaceFlags)
{
    float NdotL = saturate(dot(N, L));
    if (NdotL <= 0.0)
    {
        return float3(0.0, 0.0, 0.0);
    }

    float3 H = L + V;
    float hLenSq = dot(H, H);
    float a2 = roughness * roughness;
    if ((surfaceFlags & FLAG_BUILTIN_STANDARD) != 0u)
    {
        H *= rsqrt(max(hLenSq, 0.001));
        float lh = saturate(dot(L, H));
        float nh = saturate(dot(N, H));
        float scatter = 2.0 * perceptualRoughness * lh * lh - 0.5;
        float diffuse = (1.0 + scatter * Pow5(1.0 - NdotL)) * (1.0 + scatter * Pow5(1.0 - NdotV));
        float d = 1.0 + nh * (nh * a2 - nh);
        float distribution = a2 / (d * d + 1e-7);
        float visibility = 0.5 / (2.0 * NdotL * NdotV * (1.0 - roughness) + roughness * (NdotL + NdotV) + 1e-5);
        float3 fresnel = lerp(f0, float3(1.0, 1.0, 1.0), Pow5(1.0 - lh));
        return (diffuseColor * diffuse + fresnel * (distribution * visibility)) * lightColor * NdotL;
    }

    H = (hLenSq > 1e-8) ? (H * rsqrt(hLenSq)) : N;
    float NdotH = saturate(dot(N, H));
    float HdotV = saturate(dot(H, V));

    float denom = NdotH * NdotH * (a2 - 1.0) + 1.0;
    float D = a2 / max(denom * denom, 1e-5);

    float lambdaV = NdotL * sqrt(NdotV * NdotV * (1.0 - a2) + a2);
    float lambdaL = NdotV * sqrt(NdotL * NdotL * (1.0 - a2) + a2);
    float Vis = 0.5 / max(lambdaV + lambdaL, 1e-5);

    float oneMinusHdotV = 1.0 - HdotV;
    float fresnelPow = oneMinusHdotV * oneMinusHdotV;
    fresnelPow = fresnelPow * fresnelPow * oneMinusHdotV;
    float3 F = f0 + (1.0 - f0) * fresnelPow;

    float3 kd = (1.0 - F) * diffuseColor;
    float3 spec = D * Vis * F;
    return (kd + spec) * lightColor * NdotL;
}

float3 ApplyFog(float3 color, float3 posWS, uint surfaceFlags)
{
    bool fogLinear = (surfaceFlags & FLAG_FOG_LINEAR) != 0u;
    bool fogExp    = (surfaceFlags & FLAG_FOG_EXP) != 0u;
    bool fogExp2   = (surfaceFlags & FLAG_FOG_EXP2) != 0u;
    if (!fogLinear && !fogExp && !fogExp2)
    {
        return color;
    }

    float3 delta = posWS - CameraPos.xyz;
    float viewDist = (dot(FogForwardAndMode.xyz, FogForwardAndMode.xyz) > 0.25 && FogForwardAndMode.w < 0.5)
        ? max(dot(delta, FogForwardAndMode.xyz), 0.0)
        : length(delta);
    float fogFactor = 1.0;
    if (fogLinear)
    {
        fogFactor = saturate(viewDist * FogParams.z + FogParams.w);
    }
    else if (fogExp)
    {
        fogFactor = saturate(exp2(-FogParams.y * viewDist));
    }
    else
    {
        float f = FogParams.x * viewDist;
        fogFactor = saturate(exp2(-(f * f)));
    }
    return lerp(FogColor.rgb, color, fogFactor);
}

float3 RotateByQuatFallback(float3 v, float4 q)
{
    float3 t = 2.0 * cross(q.xyz, v);
    return v + q.w * t + cross(q.xyz, t);
}

float3 RotateByInvQuatFallback(float3 v, float4 q)
{
    return RotateByQuatFallback(v, float4(-q.xyz, q.w));
}

float3 BoxProjectFallbackDir(float3 posWS, float3 R, float4 boxMin, float4 boxMax, float4 probePos, float4 worldToLocalRot)
{
    if (probePos.w < 0.5)
        return R;
    float3 boxCenter = 0.5 * (boxMin.xyz + boxMax.xyz);
    float3 localPos = RotateByQuatFallback(posWS - boxCenter, worldToLocalRot) + boxCenter;
    float3 localR = RotateByQuatFallback(R, worldToLocalRot);
    float3 safeR = float3(
        abs(localR.x) < 1e-6 ? (localR.x < 0.0 ? -1e-6 : 1e-6) : localR.x,
        abs(localR.y) < 1e-6 ? (localR.y < 0.0 ? -1e-6 : 1e-6) : localR.y,
        abs(localR.z) < 1e-6 ? (localR.z < 0.0 ? -1e-6 : 1e-6) : localR.z);
    float3 tMax = (boxMax.xyz - localPos) / safeR;
    float3 tMin = (boxMin.xyz - localPos) / safeR;
    float3 tPos = max(tMax, tMin);
    float dist = max(min(tPos.x, min(tPos.y, tPos.z)), 0.0);
    float3 hitLocal = localPos + localR * dist;
    float3 hitWS = RotateByInvQuatFallback(hitLocal - boxCenter, worldToLocalRot) + boxCenter;
    return hitWS - probePos.xyz;
}

float ProbeBoxWeightFallback(float3 posWS, float4 boxMin, float4 boxMax, float4 worldToLocalRot)
{
    float3 boxCenter = 0.5 * (boxMin.xyz + boxMax.xyz);
    float3 localPos = RotateByQuatFallback(posWS - boxCenter, worldToLocalRot) + boxCenter;
    float blendDist = max(boxMax.w, 1e-4);
    float3 halfExt = 0.5 * abs(boxMax.xyz - boxMin.xyz);
    float3 d = max(abs(localPos - boxCenter) - halfExt, float3(0.0, 0.0, 0.0));
    float outside = max(d.x, max(d.y, d.z));
    float w = saturate(1.0 - outside / blendDist);
    return w * w * (3.0 - 2.0 * w);
}

float3 DecodeHdrEnvFallback(float4 sampleColor, float4 hdr)
{
    float alpha = max(hdr.w * (sampleColor.a - 1.0) + 1.0, 0.0);
    float expTerm = (hdr.y > 0.0) ? (alpha > 0.0 ? pow(alpha, hdr.y) : 0.0) : 1.0;
    return max(sampleColor.rgb, float3(0.0, 0.0, 0.0)) * (max(hdr.x, 0.0) * expTerm);
}

float3 SampleDualFallbackEnvironment(float3 posWS, float3 R, float iblPr, bool builtIn)
{
    float lod = iblPr * (1.7 - 0.7 * iblPr);
    bool hasProbe0 = SpecCube0BoxMin.w > 0.5;
    bool hasProbe1 = SpecCube1BoxMin.w > 0.5;
    bool hasSky = ProbeBlendParams.z > 0.5;
    float3 accum = float3(0.0, 0.0, 0.0);

    if (!hasProbe0 && !hasProbe1 && !hasSky)
    {
        float mip = lod * (SpecCube0Hdr.z > 0.0 ? SpecCube0Hdr.z : (builtIn ? 6.0 : 5.0));
        float4 envSample = SpecCube0.SampleLevel(LinearClampSampler, R, mip);
        float hdrMul = max(SpecCubeHdr.x, 0.0);
        if (SpecCubeHdr.y > 1e-4)
            hdrMul *= pow(max(envSample.a, 1e-4), SpecCubeHdr.y);
        accum = max(envSample.rgb, float3(0.0, 0.0, 0.0)) * hdrMul;
    }
    else
    {
        float totalW = 0.0;
        bool perPixelW = ProbeBlendParams.w > 0.5;

        if (hasProbe0 || hasProbe1)
        {
            float w0 = hasProbe0 ? (perPixelW ? ProbeBoxWeightFallback(posWS, SpecCube0BoxMin, SpecCube0BoxMax, SpecCube0Rotation) : saturate(ProbeBlendParams.x)) : 0.0;
            float w1 = hasProbe1 ? (perPixelW ? ProbeBoxWeightFallback(posWS, SpecCube1BoxMin, SpecCube1BoxMax, SpecCube1Rotation) : saturate(ProbeBlendParams.y)) : 0.0;
            if (perPixelW && hasProbe0 && hasProbe1)
            {
                if (ProbeBlendParams.w > 2.5)
                    w0 = min(w0, max(0.0, 1.0 - w1));
                else if (ProbeBlendParams.w > 1.5)
                    w1 = min(w1, max(0.0, 1.0 - w0));
                else
                {
                    float sumW = w0 + w1;
                    if (sumW > 1.0)
                    {
                        w0 /= sumW;
                        w1 /= sumW;
                    }
                }
            }
            if (w0 > 1e-4)
            {
                float3 dir0 = BoxProjectFallbackDir(posWS, R, SpecCube0BoxMin, SpecCube0BoxMax, SpecCube0ProbePos, SpecCube0Rotation);
                float mip0 = lod * max(SpecCube0Hdr.z, 0.0);
                accum += DecodeHdrEnvFallback(SpecCube0.SampleLevel(LinearClampSampler, dir0, mip0), SpecCube0Hdr) * w0;
                totalW += w0;
            }
            if (w1 > 1e-4)
            {
                float3 dir1 = BoxProjectFallbackDir(posWS, R, SpecCube1BoxMin, SpecCube1BoxMax, SpecCube1ProbePos, SpecCube1Rotation);
                float mip1 = lod * max(SpecCube1Hdr.z, 0.0);
                accum += DecodeHdrEnvFallback(SpecCube1.SampleLevel(LinearClampSampler, dir1, mip1), SpecCube1Hdr) * w1;
                totalW += w1;
            }
        }

        float skyW = saturate(1.0 - totalW);
        if (hasSky && skyW > 1e-4)
        {
            float skyMip = lod * max(SkySpecCubeHdr.z, 0.0);
            accum += DecodeHdrEnvFallback(SkySpecCube.SampleLevel(LinearClampSampler, R, skyMip), SkySpecCubeHdr) * skyW;
        }
    }
    return accum;
}
""");

        if (extended)
        {
            sb.AppendLine("""
float3 EvaluateDirectPbrExtended(
    float3 N, float3 T, float3 B, float3 V, float3 L, float3 lightColor,
    float3 albedo, float3 diffuseColor, float3 f0,
    float perceptualRoughness, float roughness, float NdotV, float metallic, uint surfaceFlags,
    bool hasAniso, float anisoAt, float anisoAb,
    bool hasCoat, float coatMask, float coatRoughness,
    bool hasTrans, float transmission, float dielectricF0,
    bool hasSss, float sssMask, float3 sssColor)
{
    float3 result = float3(0.0, 0.0, 0.0);
    float rawNdotL = dot(N, L);
    float NdotL = saturate(rawNdotL);

    if (NdotL > 0.0)
    {
        float3 H = L + V;
        float hLenSq = dot(H, H);
        H = (hLenSq > 1e-8) ? (H * rsqrt(hLenSq)) : N;
        float NdotH = saturate(dot(N, H));
        float HdotV = saturate(dot(H, V));

        float3 baseLight;
        if (hasAniso)
        {
            float TdotH = dot(T, H);
            float BdotH = dot(B, H);
            float TdotV = dot(T, V);
            float BdotV = dot(B, V);
            float TdotL = dot(T, L);
            float BdotL = dot(B, L);
            float a2ab = anisoAt * anisoAb;
            float3 vVec = float3(anisoAb * TdotH, anisoAt * BdotH, a2ab * NdotH);
            float v2 = dot(vVec, vVec);
            float w2 = a2ab / max(v2, 1e-6);
            float D = a2ab * w2 * w2;
            float lambdaV = NdotL * length(float3(anisoAt * TdotV, anisoAb * BdotV, NdotV));
            float lambdaL = NdotV * length(float3(anisoAt * TdotL, anisoAb * BdotL, NdotL));
            float Vis = 0.5 / max(lambdaV + lambdaL, 1e-5);
            float3 F = f0 + (1.0 - f0) * Pow5(1.0 - HdotV);
            baseLight = ((1.0 - F) * diffuseColor + D * Vis * F) * lightColor * NdotL;
        }
        else
        {
            baseLight = EvaluateDirectPbr(N, V, L, lightColor, diffuseColor, f0, perceptualRoughness, roughness, NdotV, surfaceFlags);
        }

        if (hasCoat && coatMask > 0.0)
        {
            float coatA = max(coatRoughness * coatRoughness, 0.002);
            float coatA2 = coatA * coatA;
            float coatDenom = NdotH * NdotH * (coatA2 - 1.0) + 1.0;
            float coatD = coatA2 / max(coatDenom * coatDenom, 1e-5);
            float coatLambdaV = NdotL * sqrt(NdotV * NdotV * (1.0 - coatA2) + coatA2);
            float coatLambdaL = NdotV * sqrt(NdotL * NdotL * (1.0 - coatA2) + coatA2);
            float coatVis = 0.5 / max(coatLambdaV + coatLambdaL, 1e-5);
            float coatF = coatMask * (0.04 + 0.96 * Pow5(1.0 - HdotV));
            baseLight = baseLight * (1.0 - coatF) + (coatD * coatVis * coatF) * lightColor * NdotL;
        }
        result += baseLight;
    }

    if (hasTrans && transmission > 0.0)
    {
        float backNdotL = saturate(-rawNdotL);
        float transWeight = transmission * (1.0 - metallic);
        float fIorV = dielectricF0 + (1.0 - dielectricF0) * Pow5(1.0 - NdotV);
        result += albedo * (transWeight * (1.0 - fIorV) * backNdotL) * lightColor;
    }

    if (hasSss && sssMask > 0.0)
    {
        float wrappedNdotL = saturate((rawNdotL + 0.5) / 1.5);
        float extraWrap = max(wrappedNdotL - NdotL, 0.0);
        float3 backDir = L + N * 0.35;
        float bdLenSq = dot(backDir, backDir);
        backDir = (bdLenSq > 1e-8) ? (backDir * rsqrt(bdLenSq)) : L;
        float backScatter = pow(saturate(dot(V, -backDir)), 3.0) * 0.5;
        result += albedo * sssColor * (sssMask * (extraWrap * 0.5 + backScatter)) * lightColor;
    }

    return result;
}
""");
        }

        string sampleBase = bindless
            ? "Texture2D baseTexRes = ResourceDescriptorHeap[NonUniformResourceIndex(DrawDataBuffer[drawIdx].BaseMapIdx)]; float4 baseTex = baseTexRes.SampleGrad(LinearSampler, uv, uvDx, uvDy);"
            : "float4 baseTex = BaseMap.SampleGrad(LinearSampler, uv, uvDx, uvDy);";
        string sampleEmis = bindless
            ? "Texture2D emisTexRes = ResourceDescriptorHeap[NonUniformResourceIndex(DrawDataBuffer[drawIdx].EmissionMapIdx)]; float3 emTex = max(emisTexRes.SampleGrad(EmissionSampler, emissionUv, emissionDx, emissionDy).rgb, float3(0.0, 0.0, 0.0));"
            : "float3 emTex = max(EmissionMap.SampleGrad(EmissionSampler, emissionUv, emissionDx, emissionDy).rgb, float3(0.0, 0.0, 0.0));";
        string sampleNorm = bindless
            ? "Texture2D normTexRes = ResourceDescriptorHeap[NonUniformResourceIndex(DrawDataBuffer[drawIdx].NormalMapIdx)]; float4 ns = normTexRes.SampleGrad(NormalSampler, normalUv, normalDx, normalDy);"
            : "float4 ns = NormalMap.SampleGrad(NormalSampler, normalUv, normalDx, normalDy);";
        string sampleMask = bindless
            ? "Texture2D maskTexRes = ResourceDescriptorHeap[NonUniformResourceIndex(DrawDataBuffer[drawIdx].MaskMapIdx)]; float4 mask = maskTexRes.SampleGrad(MaskSampler, maskUv, maskDx, maskDy);"
            : "float4 mask = MaskMap.SampleGrad(MaskSampler, maskUv, maskDx, maskDy);";
        string sampleShadowMask = bindless
            ? "Texture2D shadowMaskRes = ResourceDescriptorHeap[NonUniformResourceIndex(DrawDataBuffer[drawIdx].ShadowMaskIdx)]; float4 bakedMaskSample = shadowMaskRes.SampleGrad(LinearClampSampler, uvLm, lmDx, lmDy);"
            : "float4 bakedMaskSample = ShadowMaskTex.SampleGrad(LinearClampSampler, uvLm, lmDx, lmDy);";
        string sampleLm = bindless
            ? "Texture2D lmRes = ResourceDescriptorHeap[NonUniformResourceIndex(DrawDataBuffer[drawIdx].LightmapIdx)]; float4 lmSample = lmRes.SampleGrad(LinearClampSampler, uvLm, lmDx, lmDy);"
            : "float4 lmSample = LightmapTex.SampleGrad(LinearClampSampler, uvLm, lmDx, lmDy);";
        string sampleLmDir = bindless
            ? "Texture2D lmDirRes = ResourceDescriptorHeap[NonUniformResourceIndex(DrawDataBuffer[drawIdx].LightmapDirIdx)]; float4 dirTex = lmDirRes.SampleGrad(LinearClampSampler, uvLm, lmDx, lmDy);"
            : "float4 dirTex = LightmapDirTex.SampleGrad(LinearClampSampler, uvLm, lmDx, lmDy);";
        string sampleHeight = bindless
            ? "Texture2D heightRes = ResourceDescriptorHeap[NonUniformResourceIndex(DrawDataBuffer[drawIdx].HeightMapIdx)]; float h = heightRes.SampleGrad(HeightSampler, heightUv, heightDx, heightDy).r;"
            : "float h = HeightMap.SampleGrad(HeightSampler, heightUv, heightDx, heightDy).r;";
        string sampleDetailAlbedo = bindless
            ? "Texture2D detailAlbedoRes = ResourceDescriptorHeap[NonUniformResourceIndex(DrawDataBuffer[drawIdx].DetailAlbedoMapIdx)]; float3 detailTex = max(detailAlbedoRes.SampleGrad(DetailAlbedoSampler, detailUv, detailDx, detailDy).rgb, float3(0.0, 0.0, 0.0));"
            : "float3 detailTex = max(DetailAlbedoMap.SampleGrad(DetailAlbedoSampler, detailUv, detailDx, detailDy).rgb, float3(0.0, 0.0, 0.0));";
        string sampleDetailNormal = bindless
            ? "Texture2D detailNormalRes = ResourceDescriptorHeap[NonUniformResourceIndex(DrawDataBuffer[drawIdx].DetailNormalMapIdx)]; float4 dns = detailNormalRes.SampleGrad(DetailNormalSampler, detailUv, detailDx, detailDy);"
            : "float4 dns = DetailNormalMap.SampleGrad(DetailNormalSampler, detailUv, detailDx, detailDy);";

        sb.AppendLine("float4 FallbackPbrMdiPs(VsOut input, bool isFrontFace : SV_IsFrontFace) : SV_Target0");
        sb.AppendLine("{");
        sb.AppendLine("    float2 inUv0Dx = ddx(input.uvs.xy);");
        sb.AppendLine("    float2 inUv0Dy = ddy(input.uvs.xy);");
        sb.AppendLine("    float2 inUv1Dx = ddx(input.uvs.zw);");
        sb.AppendLine("    float2 inUv1Dy = ddy(input.uvs.zw);");
        sb.AppendLine("    float3 dp1     = ddx(input.posWS);");
        sb.AppendLine("    float3 dp2     = ddy(input.posWS);");
        if (useHelperLaneGuard)
        {
            sb.AppendLine("    [branch]");
            sb.AppendLine("    if (IsHelperLane())");
            sb.AppendLine("    {");
            sb.AppendLine("        return float4(0.0, 0.0, 0.0, 0.0);");
            sb.AppendLine("    }");
        }
        sb.AppendLine("    uint drawIdx = input.drawIndex;");
        sb.AppendLine("    uint surfaceFlags = DrawDataBuffer[drawIdx].SurfaceFlags;");
        sb.AppendLine("    float4 uvScaleOffset = DrawDataBuffer[drawIdx].UvScaleOffset;");
        sb.AppendLine("    float4 lightmapSt = DrawDataBuffer[drawIdx].LightmapST;");
        sb.AppendLine("    float4 worldTransformParams = DrawDataBuffer[drawIdx].WorldTransformParams;");
        sb.AppendLine("    float4 pbrParams = DrawDataBuffer[drawIdx].PbrParams;");
        sb.AppendLine("    float2 uv = input.uvs.xy;");
        sb.AppendLine("    float2 uvLm = input.uvs.zw;");
        sb.AppendLine("    bool baseUsesUv1 = (surfaceFlags & FLAG_BASE_USES_UV1) != 0u;");
        sb.AppendLine("    bool hasValidUvSt = abs(uvScaleOffset.x) > 1e-6 && abs(uvScaleOffset.y) > 1e-6;");
        sb.AppendLine("    float2 safeUvSt = float2(abs(uvScaleOffset.x) > 1e-6 ? uvScaleOffset.x : 1.0, abs(uvScaleOffset.y) > 1e-6 ? uvScaleOffset.y : 1.0);");
        sb.AppendLine("    float2 rawUv0 = hasValidUvSt ? ((input.uvs.xy - uvScaleOffset.zw) / safeUvSt) : input.uvs.xy;");
        sb.AppendLine("    bool hasValidLmSt = abs(lightmapSt.x) > 1e-6 && abs(lightmapSt.y) > 1e-6;");
        sb.AppendLine("    float2 safeLmSt = float2(abs(lightmapSt.x) > 1e-6 ? lightmapSt.x : 1.0, abs(lightmapSt.y) > 1e-6 ? lightmapSt.y : 1.0);");
        sb.AppendLine("    float2 rawUv1 = hasValidLmSt ? ((input.uvs.zw - lightmapSt.zw) / safeLmSt) : input.uvs.zw;");
        sb.AppendLine("    float2 baseRawUv = baseUsesUv1 ? rawUv1 : rawUv0;");
        sb.AppendLine("    uv = baseUsesUv1 ? (baseRawUv * uvScaleOffset.xy + uvScaleOffset.zw) : input.uvs.xy;");
        sb.AppendLine("    float2 raw0Dx = hasValidUvSt ? (inUv0Dx / safeUvSt) : inUv0Dx;");
        sb.AppendLine("    float2 raw0Dy = hasValidUvSt ? (inUv0Dy / safeUvSt) : inUv0Dy;");
        sb.AppendLine("    float2 raw1Dx = hasValidLmSt ? (inUv1Dx / safeLmSt) : inUv1Dx;");
        sb.AppendLine("    float2 raw1Dy = hasValidLmSt ? (inUv1Dy / safeLmSt) : inUv1Dy;");
        sb.AppendLine("    float2 baseRawDx = baseUsesUv1 ? raw1Dx : raw0Dx;");
        sb.AppendLine("    float2 baseRawDy = baseUsesUv1 ? raw1Dy : raw0Dy;");
        sb.AppendLine("    float2 uvDx = baseUsesUv1 ? (baseRawDx * uvScaleOffset.xy) : inUv0Dx;");
        sb.AppendLine("    float2 uvDy = baseUsesUv1 ? (baseRawDy * uvScaleOffset.xy) : inUv0Dy;");
        sb.AppendLine("    float2 lmDx = inUv1Dx;");
        sb.AppendLine("    float2 lmDy = inUv1Dy;");

        if (extended)
        {
            sb.AppendLine("    uint extFlags = DrawDataBuffer[drawIdx].ExtendedFlags;");
            sb.AppendLine("    bool detailUsesUv1 = (surfaceFlags & FLAG_DETAIL_USES_UV1) != 0u;");
            sb.AppendLine("    float2 normalUv = uv; float2 normalDx = uvDx; float2 normalDy = uvDy;");
            sb.AppendLine("    if ((extFlags & EXT_FLAG_HAS_NORMAL_ST) != 0u)");
            sb.AppendLine("    {");
            sb.AppendLine("        float4 nSt = DrawDataBuffer[drawIdx].NormalUvScaleOffset;");
            sb.AppendLine("        normalUv = baseRawUv * nSt.xy + nSt.zw; normalDx = baseRawDx * nSt.xy; normalDy = baseRawDy * nSt.xy;");
            sb.AppendLine("    }");
            sb.AppendLine("    float2 maskUv = uv; float2 maskDx = uvDx; float2 maskDy = uvDy;");
            sb.AppendLine("    if ((extFlags & EXT_FLAG_HAS_MASK_ST) != 0u)");
            sb.AppendLine("    {");
            sb.AppendLine("        float4 mSt = DrawDataBuffer[drawIdx].MaskUvScaleOffset;");
            sb.AppendLine("        maskUv = baseRawUv * mSt.xy + mSt.zw; maskDx = baseRawDx * mSt.xy; maskDy = baseRawDy * mSt.xy;");
            sb.AppendLine("    }");
            sb.AppendLine("    float2 emissionUv = uv; float2 emissionDx = uvDx; float2 emissionDy = uvDy;");
            sb.AppendLine("    if ((extFlags & EXT_FLAG_HAS_EMISSION_ST) != 0u)");
            sb.AppendLine("    {");
            sb.AppendLine("        float4 eSt = DrawDataBuffer[drawIdx].EmissionUvScaleOffset;");
            sb.AppendLine("        emissionUv = baseRawUv * eSt.xy + eSt.zw; emissionDx = baseRawDx * eSt.xy; emissionDy = baseRawDy * eSt.xy;");
            sb.AppendLine("    }");
            sb.AppendLine("    float2 detailRawUv = detailUsesUv1 ? rawUv1 : rawUv0;");
            sb.AppendLine("    float2 detailRawDx = detailUsesUv1 ? raw1Dx : raw0Dx;");
            sb.AppendLine("    float2 detailRawDy = detailUsesUv1 ? raw1Dy : raw0Dy;");
            sb.AppendLine("    float2 detailUv = detailRawUv; float2 detailDx = detailRawDx; float2 detailDy = detailRawDy;");
            sb.AppendLine("    if ((extFlags & EXT_FLAG_HAS_DETAIL_ST) != 0u)");
            sb.AppendLine("    {");
            sb.AppendLine("        float4 dSt = DrawDataBuffer[drawIdx].DetailUvScaleOffset;");
            sb.AppendLine("        detailUv = detailRawUv * dSt.xy + dSt.zw; detailDx = detailRawDx * dSt.xy; detailDy = detailRawDy * dSt.xy;");
            sb.AppendLine("    }");
            sb.AppendLine("    float2 heightUv = uv; float2 heightDx = uvDx; float2 heightDy = uvDy;");
            sb.AppendLine("    if ((extFlags & EXT_FLAG_HAS_HEIGHT_ST) != 0u)");
            sb.AppendLine("    {");
            sb.AppendLine("        float4 hSt = DrawDataBuffer[drawIdx].HeightUvScaleOffset;");
            sb.AppendLine("        heightUv = baseRawUv * hSt.xy + hSt.zw; heightDx = baseRawDx * hSt.xy; heightDy = baseRawDy * hSt.xy;");
            sb.AppendLine("    }");
        }
        else
        {
            sb.AppendLine("    float2 normalUv = uv; float2 normalDx = uvDx; float2 normalDy = uvDy;");
            sb.AppendLine("    float2 maskUv = uv; float2 maskDx = uvDx; float2 maskDy = uvDy;");
            sb.AppendLine("    float2 emissionUv = uv; float2 emissionDx = uvDx; float2 emissionDy = uvDy;");
        }

        sb.AppendLine("""
    float3 toCam = CameraPos.xyz - input.posWS;
    float camDistSq = dot(toCam, toCam);
    float3 V = (camDistSq > 1e-8) ? (toCam * rsqrt(camDistSq)) : float3(0.0, 0.0, 1.0);

    float nLenSq = dot(input.normalWS, input.normalWS);
    float3 geomN = (nLenSq > 1e-8) ? (input.normalWS * rsqrt(nLenSq)) : float3(0.0, 1.0, 0.0);
    if (((surfaceFlags & FLAG_DOUBLE_SIDED) != 0u) && !isFrontFace)
    {
        geomN = -geomN;
    }

    float3 frameT;
    float3 frameB;
    float3 projT = input.tangentWS.xyz - geomN * dot(geomN, input.tangentWS.xyz);
    float projTLenSq = dot(projT, projT);
    if (projTLenSq > 1e-5)
    {
        frameT = projT * rsqrt(projTLenSq);
        float tSign = (input.tangentWS.w < 0.0) ? -1.0 : 1.0;
        float mSign = (worldTransformParams.w < 0.0) ? -1.0 : 1.0;
        frameB = cross(geomN, frameT) * (tSign * mSign);
    }
    else
    {
        float3 dp2perp = cross(dp2, geomN);
        float3 dp1perp = cross(geomN, dp1);
        float3 cT = dp2perp * uvDx.x + dp1perp * uvDy.x;
        float3 cB = dp2perp * uvDx.y + dp1perp * uvDy.y;
        float invMax = rsqrt(max(max(dot(cT, cT), dot(cB, cB)), 1e-10));
        frameT = cT * invMax;
        frameB = cB * invMax;
    }
""");

        if (extended)
        {
            sb.AppendLine("    if ((surfaceFlags & FLAG_HAS_HEIGHT) != 0u)");
            sb.AppendLine("    {");
            sb.AppendLine("        float specParallax = DrawDataBuffer[drawIdx].SpecularColorAndParallax.w;");
            sb.AppendLine("        float effectiveParallax = (specParallax > 1e-5) ? specParallax : DrawDataBuffer[drawIdx].HeightScale;");
            sb.AppendLine("        if (effectiveParallax > 1e-5)");
            sb.AppendLine("        {");
            sb.AppendLine("            " + sampleHeight);
            sb.AppendLine("            float2 viewTS = float2(dot(V, frameT), dot(V, frameB));");
            sb.AppendLine("            float2 parallaxOffset = (h - 0.5) * effectiveParallax * (viewTS / (saturate(dot(V, geomN)) + 0.42));");
            sb.AppendLine("            uv += parallaxOffset;");
            sb.AppendLine("            normalUv += parallaxOffset;");
            sb.AppendLine("            maskUv += parallaxOffset;");
            sb.AppendLine("            emissionUv += parallaxOffset;");
            sb.AppendLine("            detailUv += parallaxOffset;");
            sb.AppendLine("        }");
            sb.AppendLine("    }");
        }

        sb.AppendLine("    " + sampleBase);
        sb.AppendLine("    float4 baseColor = DrawDataBuffer[drawIdx].BaseColor;");
        sb.AppendLine("    float4 emissionColor = DrawDataBuffer[drawIdx].EmissionColor;");
        sb.AppendLine("    float4 vertexColor = ((surfaceFlags & FLAG_USE_VERTEX_COLOR) != 0u) ? input.color : float4(1.0, 1.0, 1.0, 1.0);");
        sb.AppendLine("    float3 albedo = max(baseTex.rgb * baseColor.rgb * vertexColor.rgb, float3(0.0, 0.0, 0.0));");
        sb.AppendLine("    float alpha = saturate(baseTex.a * baseColor.a * vertexColor.a);");
        sb.AppendLine("    if ((surfaceFlags & FLAG_ALPHA_CLIP) != 0u) { clip(alpha - DrawDataBuffer[drawIdx].AlphaCutoff); }");
        sb.AppendLine("    float3 emission = max(emissionColor.rgb, float3(0.0, 0.0, 0.0)) * max(emissionColor.w, 0.0);");
        sb.AppendLine("    if ((surfaceFlags & FLAG_HAS_EMISSION) != 0u)");
        sb.AppendLine("    {");
        sb.AppendLine("        " + sampleEmis);
        sb.AppendLine("        float emSum = emission.r + emission.g + emission.b;");
        sb.AppendLine("        emission = (emSum > 1e-5) ? (emission * emTex) : emTex;");
        sb.AppendLine("    }");
        sb.AppendLine("    if ((surfaceFlags & FLAG_UNLIT) != 0u)");
        sb.AppendLine("    {");
        sb.AppendLine("        float3 unlitHdr = ApplyFog(albedo + emission, input.posWS, surfaceFlags);");
        sb.AppendLine("        return float4(max(unlitHdr, float3(0.0, 0.0, 0.0)), alpha);");
        sb.AppendLine("    }");

        sb.AppendLine("    float3 N = geomN;");
        sb.AppendLine("    float3 baseTS = float3(0.0, 0.0, 1.0);");
        sb.AppendLine("    bool usedObjectSpaceNormal = false;");
        sb.AppendLine("    if ((surfaceFlags & FLAG_HAS_NORMAL) != 0u)");
        sb.AppendLine("    {");
        sb.AppendLine("        " + sampleNorm);
        sb.AppendLine("        float normalScale = pbrParams.z;");
        sb.AppendLine("        bool flipGreen = (surfaceFlags & FLAG_NORMAL_FLIP_GREEN) != 0u;");
        sb.AppendLine("        if ((surfaceFlags & FLAG_NORMAL_OBJECT_SPACE) != 0u)");
        sb.AppendLine("        {");
        sb.AppendLine("            usedObjectSpaceNormal = true;");
        sb.AppendLine("            float3 osN = ns.xyz * 2.0 - 1.0;");
        sb.AppendLine("            float osLenSq = dot(osN, osN);");
        sb.AppendLine("            osN = (osLenSq > 1e-8) ? (osN * rsqrt(osLenSq)) : float3(0.0, 0.0, 1.0);");
        sb.AppendLine("            float3 wN = mul((float3x3)DrawDataBuffer[drawIdx].WorldToObject, osN);");
        sb.AppendLine("            float wLenSq = dot(wN, wN);");
        sb.AppendLine("            wN = (wLenSq > 1e-8) ? (wN * rsqrt(wLenSq)) : geomN;");
        sb.AppendLine("            if (((surfaceFlags & FLAG_DOUBLE_SIDED) != 0u) && !isFrontFace) wN = -wN;");
        sb.AppendLine("            float3 blended = lerp(geomN, wN, saturate(abs(normalScale)));");
        sb.AppendLine("            float bLenSq = dot(blended, blended);");
        sb.AppendLine("            N = (bLenSq > 1e-8) ? (blended * rsqrt(bLenSq)) : geomN;");
        sb.AppendLine("        }");
        sb.AppendLine("        else");
        sb.AppendLine("        {");
        sb.AppendLine("            bool isDxt5nm = (surfaceFlags & FLAG_NORMAL_DXT5NM) != 0u;");
        sb.AppendLine("            float2 nxy = (isDxt5nm ? float2(ns.a, ns.g) : ns.rg) * 2.0 - 1.0;");
        sb.AppendLine("            if (flipGreen) nxy.y = -nxy.y;");
        sb.AppendLine("            nxy *= normalScale;");
        sb.AppendLine("            float nz = sqrt(saturate(1.0 - dot(nxy, nxy)));");
        sb.AppendLine("            baseTS = normalize(float3(nxy, max(nz, 1e-3)));");
        sb.AppendLine("            float3 perturbed = frameT * baseTS.x + frameB * baseTS.y + geomN * baseTS.z;");
        sb.AppendLine("            float pLenSq = dot(perturbed, perturbed);");
        sb.AppendLine("            N = (pLenSq > 1e-8) ? (perturbed * rsqrt(pLenSq)) : geomN;");
        sb.AppendLine("        }");
        sb.AppendLine("    }");

        sb.AppendLine("    float metallic = saturate(pbrParams.x);");
        sb.AppendLine("    float smoothness = saturate(pbrParams.y);");
        sb.AppendLine("    float ao = 1.0;");
        sb.AppendLine("    float detailMask = 1.0;");
        sb.AppendLine("    bool isSpecWorkflow = (surfaceFlags & FLAG_SPECULAR_WORKFLOW) != 0u;");
        sb.AppendLine("    float3 specColor = float3(0.04, 0.04, 0.04);");
        if (extended)
        {
            sb.AppendLine("    if (isSpecWorkflow) specColor = max(DrawDataBuffer[drawIdx].SpecularColorAndParallax.rgb, float3(0.0, 0.0, 0.0));");
        }
        sb.AppendLine("    if ((surfaceFlags & FLAG_HAS_MASK) != 0u)");
        sb.AppendLine("    {");
        sb.AppendLine("        " + sampleMask);
        sb.AppendLine("        uint maskMode = DrawDataBuffer[drawIdx].MaskMode;");
        sb.AppendLine("        if (maskMode == 1u) { metallic = saturate(mask.r); smoothness = saturate(mask.a); }");
        sb.AppendLine("        else if (maskMode == 2u) { metallic = saturate(mask.r); ao = saturate(mask.g); detailMask = saturate(mask.b); smoothness = saturate(mask.a); }");
        sb.AppendLine("        else if (maskMode == 3u) { smoothness = saturate(1.0 - mask.g); metallic = saturate(mask.b); }");
        sb.AppendLine("        else if (maskMode == 4u) { ao = saturate(mask.g); }");
        sb.AppendLine("        else if (maskMode == 5u) { ao = saturate(mask.r); smoothness = saturate(1.0 - mask.g); metallic = saturate(mask.b); }");
        sb.AppendLine("        else if (maskMode == 6u) { specColor = max(FallbackSrgbToLinear(mask.rgb), float3(0.0, 0.0, 0.0)); smoothness = saturate(mask.a); isSpecWorkflow = true; }");
        sb.AppendLine("        else if (maskMode == 7u) { smoothness = saturate(1.0 - mask.r); metallic = saturate(mask.g); ao = saturate(mask.b); }");
        sb.AppendLine("        else if (maskMode == 8u) { metallic = saturate(mask.r); smoothness = saturate(1.0 - mask.g); ao = saturate(mask.b); }");
        sb.AppendLine("        else if (maskMode == 9u) { smoothness = saturate(baseTex.a); }");
        sb.AppendLine("    }");
        sb.AppendLine("    if ((surfaceFlags & FLAG_SMOOTHNESS_FROM_ALBEDO) != 0u) smoothness = saturate(baseTex.a);");

        if (extended)
        {
            sb.AppendLine("    if ((extFlags & (EXT_FLAG_HAS_METALLIC_REMAP | EXT_FLAG_HAS_AO_REMAP)) != 0u)");
            sb.AppendLine("    {");
            sb.AppendLine("        float4 maRemap = DrawDataBuffer[drawIdx].MetallicAoRemap;");
            sb.AppendLine("        if ((extFlags & EXT_FLAG_HAS_METALLIC_REMAP) != 0u) metallic = saturate(lerp(maRemap.x, maRemap.y, metallic));");
            sb.AppendLine("        if ((extFlags & EXT_FLAG_HAS_AO_REMAP) != 0u) ao = saturate(lerp(maRemap.z, maRemap.w, ao));");
            sb.AppendLine("    }");
            sb.AppendLine("    float detailAlbedoScale = 1.0;");
            sb.AppendLine("    float detailNormalScale = 1.0;");
            sb.AppendLine("    if ((extFlags & (EXT_FLAG_HAS_SMOOTHNESS_REMAP | EXT_FLAG_HAS_DETAIL_SCALES)) != 0u)");
            sb.AppendLine("    {");
            sb.AppendLine("        float4 sdParams = DrawDataBuffer[drawIdx].SmoothnessDetailParams;");
            sb.AppendLine("        if ((extFlags & EXT_FLAG_HAS_SMOOTHNESS_REMAP) != 0u) smoothness = saturate(lerp(sdParams.x, sdParams.y, smoothness));");
            sb.AppendLine("        if ((extFlags & EXT_FLAG_HAS_DETAIL_SCALES) != 0u) { detailAlbedoScale = sdParams.z; detailNormalScale = sdParams.w; }");
            sb.AppendLine("    }");
            sb.AppendLine("    ao = lerp(1.0, ao, saturate(pbrParams.w));");
            sb.AppendLine("    if ((surfaceFlags & FLAG_HAS_DETAIL_ALBEDO) != 0u)");
            sb.AppendLine("    {");
            sb.AppendLine("        " + sampleDetailAlbedo);
            sb.AppendLine("        albedo *= lerp(float3(1.0, 1.0, 1.0), detailTex * 2.0, saturate(detailMask * detailAlbedoScale));");
            sb.AppendLine("    }");
            sb.AppendLine("    if ((surfaceFlags & FLAG_HAS_DETAIL_NORMAL) != 0u)");
            sb.AppendLine("    {");
            sb.AppendLine("        " + sampleDetailNormal);
            sb.AppendLine("        float2 dnxy = (((extFlags & EXT_FLAG_DETAIL_NORMAL_DXT5NM) != 0u) ? float2(dns.a, dns.g) : dns.rg) * 2.0 - 1.0;");
            sb.AppendLine("        if ((extFlags & EXT_FLAG_DETAIL_NORMAL_FLIP_G) != 0u) dnxy.y = -dnxy.y;");
            sb.AppendLine("        dnxy *= (detailNormalScale * detailMask);");
            sb.AppendLine("        float dnz = sqrt(saturate(1.0 - dot(dnxy, dnxy)));");
            sb.AppendLine("        float3 detailTS = normalize(float3(dnxy, max(dnz, 1e-3)));");
            sb.AppendLine("        if (usedObjectSpaceNormal)");
            sb.AppendLine("        {");
            sb.AppendLine("            float3 dT = frameT - N * dot(N, frameT);");
            sb.AppendLine("            float dTLenSq = dot(dT, dT);");
            sb.AppendLine("            dT = (dTLenSq > 1e-6) ? (dT * rsqrt(dTLenSq)) : frameT;");
            sb.AppendLine("            float3 dB = cross(N, dT);");
            sb.AppendLine("            float3 perturbed = dT * detailTS.x + dB * detailTS.y + N * detailTS.z;");
            sb.AppendLine("            float pLenSq = dot(perturbed, perturbed);");
            sb.AppendLine("            N = (pLenSq > 1e-8) ? (perturbed * rsqrt(pLenSq)) : N;");
            sb.AppendLine("        }");
            sb.AppendLine("        else");
            sb.AppendLine("        {");
            sb.AppendLine("            float3 rnmT = baseTS + float3(0.0, 0.0, 1.0);");
            sb.AppendLine("            float3 rnmU = float3(-detailTS.xy, detailTS.z);");
            sb.AppendLine("            float3 rnm = rnmT * (dot(rnmT, rnmU) / max(rnmT.z, 1e-4)) - rnmU;");
            sb.AppendLine("            float rLenSq = dot(rnm, rnm);");
            sb.AppendLine("            float3 blendedTS = (rLenSq > 1e-8) ? (rnm * rsqrt(rLenSq)) : baseTS;");
            sb.AppendLine("            float3 perturbed = frameT * blendedTS.x + frameB * blendedTS.y + geomN * blendedTS.z;");
            sb.AppendLine("            float pLenSq = dot(perturbed, perturbed);");
            sb.AppendLine("            N = (pLenSq > 1e-8) ? (perturbed * rsqrt(pLenSq)) : N;");
            sb.AppendLine("        }");
            sb.AppendLine("    }");
        }
        else
        {
            sb.AppendLine("    ao = lerp(1.0, ao, saturate(pbrParams.w));");
        }

        sb.AppendLine("""
    bool isWater = (surfaceFlags & FLAG_WATER) != 0u;
    if (isWater)
    {
        metallic = 0.0;
        smoothness = max(smoothness, 0.88);
    }

    bool builtIn = (surfaceFlags & FLAG_BUILTIN_STANDARD) != 0u;
    float perceptualRoughness = max(1.0 - smoothness, builtIn ? 0.0 : 0.04);
    float roughness = max(perceptualRoughness * perceptualRoughness, 0.002);
    float a2 = roughness * roughness;
    float NdotV = builtIn ? abs(dot(N, V)) : max(dot(N, V), 1e-4);

    uint objLayerMask = asuint(worldTransformParams.x);
    uint objFlags = asuint(worldTransformParams.y);
    bool lightLayersActive = (objFlags & 16u) != 0u;
    int occCh = (int)(objFlags & 7u) - 1;
    bool subtractiveDedup = (objFlags & 8u) != 0u;
    uint objLayer = (objFlags >> 5) & 31u;
    bool mainExcluded = (objFlags & 1024u) != 0u;

    float3 mainL = MainLightDir.xyz;
    float mainLLenSq = dot(mainL, mainL);
    mainL = (mainLLenSq > 1e-8) ? (mainL * rsqrt(mainLLenSq)) : float3(0.0, 1.0, 0.0);
    float3 mainColor = mainExcluded ? float3(0.0, 0.0, 0.0) : max(MainLightColor.rgb, float3(0.0, 0.0, 0.0));

    float mainShadow = 1.0;
    float shadowFade = saturate(camDistSq * MainLightShadowParams.z + MainLightShadowParams.w);
    float shadowStrength = saturate(MainLightShadowParams.x);
    bool hasRealtimeShadow = ((surfaceFlags & FLAG_RECEIVE_SHADOWS) != 0u) && (shadowStrength > 1e-4) && !mainExcluded;
    if (hasRealtimeShadow)
    {
        float rawShadow = SampleCascadeShadow(input.posWS, MainLightShadowmapSize.xy, MainLightShadowParams.y > 0.5, shadowFade);
        mainShadow = lerp(1.0, rawShadow, shadowStrength);
        mainShadow = lerp(mainShadow, 1.0, shadowFade);
    }
""");
        sb.AppendLine("    if ((surfaceFlags & FLAG_HAS_SHADOWMASK) != 0u && occCh >= 0)");
        sb.AppendLine("    {");
        sb.AppendLine("        " + sampleShadowMask);
        sb.AppendLine("        float bakedShadow = (occCh == 1) ? bakedMaskSample.g : ((occCh == 2) ? bakedMaskSample.b : ((occCh == 3) ? bakedMaskSample.a : bakedMaskSample.r));");
        sb.AppendLine("        float bakedAtten = lerp(1.0, bakedShadow, shadowStrength);");
        sb.AppendLine("        mainShadow = hasRealtimeShadow ? lerp(min(mainShadow, bakedAtten), bakedAtten, shadowFade) : bakedAtten;");
        sb.AppendLine("    }");
        sb.AppendLine("    float3 indirectDiffuse;");
        sb.AppendLine("    if ((surfaceFlags & FLAG_HAS_LIGHTMAP) != 0u)");
        sb.AppendLine("    {");
        sb.AppendLine("        " + sampleLm);
        sb.AppendLine("        float rawLmScale = DrawDataBuffer[drawIdx].LightmapHdrScale;");
        sb.AppendLine("        float lmScale = (rawLmScale > 1e-5) ? rawLmScale : 1.0;");
        sb.AppendLine("        if ((surfaceFlags & FLAG_LIGHTMAP_RGBM) != 0u) lmScale *= pow(max(lmSample.a, 1e-4), 2.2);");
        sb.AppendLine("        indirectDiffuse = max(lmSample.rgb, float3(0.0, 0.0, 0.0)) * lmScale;");
        sb.AppendLine("        if ((surfaceFlags & FLAG_HAS_DIR_LM) != 0u)");
        sb.AppendLine("        {");
        sb.AppendLine("            " + sampleLmDir);
        sb.AppendLine("            float3 lmDir = dirTex.xyz * 2.0 - 1.0;");
        sb.AppendLine("            float halfLambert = dot(N, lmDir) * 0.5 + 0.5;");
        sb.AppendLine("            indirectDiffuse *= halfLambert / max(dirTex.w, 1e-4);");
        sb.AppendLine("        }");
        sb.AppendLine("    }");
        sb.AppendLine("    else");
        sb.AppendLine("    {");
        sb.AppendLine("        indirectDiffuse = EvaluateAmbientSH(N);");
        sb.AppendLine("    }");

        sb.AppendLine("""
    if ((surfaceFlags & FLAG_TOON) != 0u)
    {
        float mainNdotL = dot(N, mainL);
        float cel = smoothstep(0.02, 0.12, mainNdotL) * mainShadow;
        float3 directToon = albedo * mainColor * cel;

        int addCount = clamp(AdditionalLightCount.x, 0, 16);
        [loop]
        for (int i = 0; i < addCount; i++)
        {
            float4 lp = AdditionalLightPos[i];
            float4 lc = AdditionalLightColor[i];
            float4 la = AdditionalLightAtten[i];
            float4 sd = AdditionalLightSpotDir[i];

            float3 L;
            float atten = 1.0;
            if (lp.w > 0.5)
            {
                float3 lv = lp.xyz - input.posWS;
                float d2 = max(dot(lv, lv), 1e-5);
                L = lv * rsqrt(d2);
                float factor = d2 * la.x;
                float sm = saturate(1.0 - factor * factor);
                atten = (sm * sm) / d2;
            }
            else
            {
                float l2 = dot(lp.xyz, lp.xyz);
                L = (l2 > 1e-8) ? (lp.xyz * rsqrt(l2)) : float3(0.0, 1.0, 0.0);
            }
            if (la.z > 0.0 || la.w != 0.0)
            {
                float spot = saturate(dot(sd.xyz, L) * la.z + la.w);
                atten *= spot * spot;
            }
            float addCel = smoothstep(0.02, 0.12, dot(N, L));
            directToon += albedo * max(lc.rgb, float3(0.0, 0.0, 0.0)) * (addCel * atten);
        }

        float rim = pow(saturate(1.0 - NdotV), 3.2) * smoothstep(0.0, 0.45, mainNdotL + 0.35) * 0.22;
        float3 toonHdr = (albedo * indirectDiffuse + directToon) * ao + albedo * rim + emission;
        toonHdr = ApplyFog(toonHdr, input.posWS, surfaceFlags);
        return float4(max(toonHdr, float3(0.0, 0.0, 0.0)), alpha);
    }
""");

        if (extended)
        {
            sb.AppendLine("""
    bool hasCoat = false;
    float coatMask = 0.0;
    float coatRoughness = 0.15;
    bool hasAniso = false;
    float aniso = 0.0;
    bool hasTrans = false;
    float transmission = 0.0;
    float effectiveIor = 1.5;
    if ((surfaceFlags & (FLAG_HAS_CLEAR_COAT | FLAG_HAS_ANISOTROPY | FLAG_HAS_TRANSMISSION)) != 0u)
    {
        float4 cat = DrawDataBuffer[drawIdx].CoatAnisoTransmission;
        hasCoat = (surfaceFlags & FLAG_HAS_CLEAR_COAT) != 0u && cat.x > 0.0;
        coatMask = hasCoat ? saturate(cat.x) : 0.0;
        coatRoughness = hasCoat ? clamp(cat.y, 0.04, 1.0) : 0.15;
        hasAniso = (surfaceFlags & FLAG_HAS_ANISOTROPY) != 0u && abs(cat.z) > 1e-4;
        aniso = hasAniso ? clamp(cat.z, -1.0, 1.0) : 0.0;
        hasTrans = (surfaceFlags & FLAG_HAS_TRANSMISSION) != 0u && cat.w > 0.0;
        transmission = hasTrans ? saturate(cat.w) : 0.0;
        if (hasTrans)
        {
            float rawIor = DrawDataBuffer[drawIdx].Ior;
            effectiveIor = (rawIor > 0.0) ? max(rawIor, 1.0) : 1.5;
        }
    }
    float anisoAt = max(roughness * (1.0 + aniso), 0.002);
    float anisoAb = max(roughness * (1.0 - aniso), 0.002);
    float iorRatio = (effectiveIor - 1.0) / (effectiveIor + 1.0);
    float dielectricF0 = (hasTrans && !isSpecWorkflow && !isWater) ? (iorRatio * iorRatio) : (isWater ? 0.02 : 0.04);
    bool hasSss = false;
    float sssMask = 0.0;
    float3 sssColor = float3(0.0, 0.0, 0.0);
    if ((surfaceFlags & FLAG_HAS_SUBSURFACE) != 0u)
    {
        float4 sssData = DrawDataBuffer[drawIdx].SubsurfaceColorAndMask;
        hasSss = sssData.w > 0.0;
        sssMask = hasSss ? saturate(sssData.w) : 0.0;
        sssColor = hasSss ? max(sssData.rgb, float3(0.0, 0.0, 0.0)) : float3(0.0, 0.0, 0.0);
    }
    bool useExtendedDirect = hasAniso || hasCoat || hasTrans || hasSss;
    float3 f0;
    float diffuseWeight;
    if (isSpecWorkflow)
    {
        f0 = specColor;
        diffuseWeight = saturate(1.0 - max(specColor.r, max(specColor.g, specColor.b)));
        metallic = 0.0;
    }
    else
    {
        float3 baseF0 = float3(dielectricF0, dielectricF0, dielectricF0);
        f0 = lerp(baseF0, albedo, metallic);
        diffuseWeight = (1.0 - metallic) * (builtIn ? 0.96 : 1.0);
    }
    float3 diffuseColor = albedo * diffuseWeight;
    if (hasTrans) diffuseColor *= (1.0 - transmission * (1.0 - metallic));
    if (hasTrans && (surfaceFlags & FLAG_HAS_LIGHTMAP) == 0u)
        indirectDiffuse = lerp(indirectDiffuse, EvaluateAmbientSH(-N), transmission * (1.0 - metallic));
    if (hasSss && sssMask > 0.0)
        indirectDiffuse += EvaluateAmbientSH(-N) * sssColor * (sssMask * 0.25);
    float3 shadeT = frameT;
    float3 shadeB = frameB;
    if (hasAniso)
    {
        float3 tProj = frameT - N * dot(N, frameT);
        float tLenSq = dot(tProj, tProj);
        if (tLenSq > 1e-6)
        {
            shadeT = tProj * rsqrt(tLenSq);
        }
        else
        {
            float3 refAxis = (abs(N.y) < 0.95) ? float3(0.0, 1.0, 0.0) : float3(1.0, 0.0, 0.0);
            float3 orthoT = cross(refAxis, N);
            float oLenSq = dot(orthoT, orthoT);
            shadeT = (oLenSq > 1e-8) ? (orthoT * rsqrt(oLenSq)) : float3(1.0, 0.0, 0.0);
        }
        float3 rawB = cross(N, shadeT);
        float bLenSq = dot(rawB, rawB);
        shadeB = (bLenSq > 1e-8) ? (rawB * rsqrt(bLenSq)) : float3(0.0, 0.0, 1.0);
    }
""");
        }
        else
        {
            sb.AppendLine("""
    float dielectricF0 = isWater ? 0.02 : 0.04;
    float3 f0;
    float diffuseWeight;
    if (isSpecWorkflow)
    {
        f0 = specColor;
        diffuseWeight = saturate(1.0 - max(specColor.r, max(specColor.g, specColor.b)));
        metallic = 0.0;
    }
    else
    {
        float3 baseF0 = float3(dielectricF0, dielectricF0, dielectricF0);
        f0 = lerp(baseF0, albedo, metallic);
        diffuseWeight = (1.0 - metallic) * (builtIn ? 0.96 : 1.0);
    }
    float3 diffuseColor = albedo * diffuseWeight;
""");
        }

        sb.AppendLine("    float3 direct = float3(0.0, 0.0, 0.0);");
        sb.AppendLine("    if (dot(mainColor, mainColor) > 1e-8)");
        sb.AppendLine("    {");
        sb.AppendLine("        float3 mainDiffColor = subtractiveDedup ? float3(0.0, 0.0, 0.0) : diffuseColor;");
        if (extended)
        {
            sb.AppendLine("        if (useExtendedDirect)");
            sb.AppendLine("            direct += EvaluateDirectPbrExtended(N, shadeT, shadeB, V, mainL, mainColor * mainShadow, albedo, mainDiffColor, f0, perceptualRoughness, roughness, NdotV, metallic, surfaceFlags, hasAniso, anisoAt, anisoAb, hasCoat, coatMask, coatRoughness, hasTrans, transmission, dielectricF0, hasSss, sssMask, sssColor);");
            sb.AppendLine("        else");
            sb.AppendLine("            direct += EvaluateDirectPbr(N, V, mainL, mainColor * mainShadow, mainDiffColor, f0, perceptualRoughness, roughness, NdotV, surfaceFlags);");
        }
        else
        {
            sb.AppendLine("        direct += EvaluateDirectPbr(N, V, mainL, mainColor * mainShadow, mainDiffColor, f0, perceptualRoughness, roughness, NdotV, surfaceFlags);");
        }
        sb.AppendLine("    }");

        string addLightEval = extended
            ? "if (useExtendedDirect) direct += EvaluateDirectPbrExtended(N, shadeT, shadeB, V, L, addCol, albedo, addDiff, f0, perceptualRoughness, roughness, NdotV, metallic, surfaceFlags, hasAniso, anisoAt, anisoAb, hasCoat, coatMask, coatRoughness, hasTrans, transmission, dielectricF0, hasSss, sssMask, sssColor); else direct += EvaluateDirectPbr(N, V, L, addCol, addDiff, f0, perceptualRoughness, roughness, NdotV, surfaceFlags);"
            : "direct += EvaluateDirectPbr(N, V, L, addCol, addDiff, f0, perceptualRoughness, roughness, NdotV, surfaceFlags);";

        sb.AppendLine($$"""
    bool hasExtraBuffer = ExtraLightsMeta.x > 0.5;
    bool isLightmappedStd = (surfaceFlags & FLAG_HAS_LIGHTMAP) != 0u;
    if (hasExtraBuffer)
    {
        uint extraCount = (uint)ExtraLightsMeta.x;
        uint objLayerBit = 1u << objLayer;
        [loop]
        for (uint i = 0u; i < extraCount; i++)
        {
            FallbackExtraLight el = ExtraLights[i];
            if ((el.masks.x & objLayerBit) == 0u)
                continue;
            if (lightLayersActive && (el.masks.y & objLayerMask) == 0u)
                continue;
            bool elSub = isLightmappedStd && ((el.masks.z & 1u) != 0u);

            float4 lp = el.posRange;
            float4 lc = el.colorType;
            float4 la = el.attenFlags;
            float4 sd = el.spotDir;

            float3 L;
            float atten = 1.0;
            if (lp.w > 0.5)
            {
                float3 lv = lp.xyz - input.posWS;
                float d2 = max(dot(lv, lv), 1e-5);
                L = lv * rsqrt(d2);
                float normD2 = d2 * la.x;
                if (builtIn)
                {
                    atten = (normD2 < 1.0) ? ((1.0 / (1.0 + 25.0 * normD2)) * saturate(1.0 - normD2 * normD2)) : 0.0;
                }
                else
                {
                    float sm = saturate(1.0 - normD2 * normD2);
                    atten = (sm * sm) / d2;
                }
            }
            else
            {
                float l2 = dot(lp.xyz, lp.xyz);
                L = (l2 > 1e-8) ? (lp.xyz * rsqrt(l2)) : float3(0.0, 1.0, 0.0);
            }

            if (la.z > 0.0 || la.w != 0.0)
            {
                float spot = saturate(dot(sd.xyz, L) * la.z + la.w);
                atten *= spot * spot;
            }
            if (atten <= 1e-6)
                continue;

            float3 addCol = max(lc.rgb, float3(0.0, 0.0, 0.0)) * atten;
            float3 addDiff = elSub ? float3(0.0, 0.0, 0.0) : diffuseColor;
            {{addLightEval}}
        }
    }
    else
    {
        int lightCount = clamp(AdditionalLightCount.x, 0, 16);
        [loop]
        for (int i = 0; i < lightCount; i++)
        {
            float4 lp = AdditionalLightPos[i];
            float4 lc = AdditionalLightColor[i];
            float4 la = AdditionalLightAtten[i];
            float4 sd = AdditionalLightSpotDir[i];

            float3 L;
            float atten = 1.0;
            if (lp.w > 0.5)
            {
                float3 lv = lp.xyz - input.posWS;
                float d2 = max(dot(lv, lv), 1e-5);
                L = lv * rsqrt(d2);
                float normD2 = d2 * la.x;
                if (builtIn)
                {
                    atten = (normD2 < 1.0) ? ((1.0 / (1.0 + 25.0 * normD2)) * saturate(1.0 - normD2 * normD2)) : 0.0;
                }
                else
                {
                    float sm = saturate(1.0 - normD2 * normD2);
                    atten = (sm * sm) / d2;
                }
            }
            else
            {
                float l2 = dot(lp.xyz, lp.xyz);
                L = (l2 > 1e-8) ? (lp.xyz * rsqrt(l2)) : float3(0.0, 1.0, 0.0);
            }

            if (la.z > 0.0 || la.w != 0.0)
            {
                float spot = saturate(dot(sd.xyz, L) * la.z + la.w);
                atten *= spot * spot;
            }

            float3 addCol = max(lc.rgb, float3(0.0, 0.0, 0.0)) * atten;
            float3 addDiff = diffuseColor;
            {{addLightEval}}
        }
    }

    float3 R = reflect(-V, N);
    float3 iblR = R;
    float iblPr = perceptualRoughness;
""");

        if (extended)
        {
            sb.AppendLine("""
    if (hasAniso)
    {
        float3 grain = (aniso >= 0.0) ? shadeB : shadeT;
        float3 grainNormal = V - grain * dot(V, grain);
        float gnLenSq = dot(grainNormal, grainNormal);
        if (gnLenSq > 1e-8)
        {
            grainNormal *= rsqrt(gnLenSq);
            float stretch = abs(aniso) * saturate(1.5 * sqrt(perceptualRoughness));
            iblR = reflect(-V, normalize(lerp(N, grainNormal, stretch)));
            iblPr *= saturate(1.2 - abs(aniso));
        }
    }
""");
        }

        sb.AppendLine("""
    float3 envSpec = SampleDualFallbackEnvironment(input.posWS, iblR, iblPr, builtIn);
    float surfaceReduction = 1.0 / (a2 + 1.0);
    float reflectivity = (builtIn || isSpecWorkflow) ? 1.0 - diffuseWeight : max(f0.r, max(f0.g, f0.b));
    float grazingTerm = saturate(smoothness + reflectivity);
    float fresnelIbl = builtIn ? Pow5(1.0 - NdotV) : pow(saturate(1.0 - NdotV), 4.0);
    float3 fIbl = lerp(f0, float3(grazingTerm, grazingTerm, grazingTerm), fresnelIbl);
    float3 indirectSpec = surfaceReduction * fIbl * envSpec;
    float3 ambient = (diffuseColor * indirectDiffuse + indirectSpec) * ao;
""");

        if (extended)
        {
            sb.AppendLine("""
    if (hasCoat && coatMask > 0.0)
    {
        float coatFresnelV = coatMask * (0.04 + 0.96 * Pow5(1.0 - NdotV));
        float coatA = max(coatRoughness * coatRoughness, 0.002);
        float3 coatSpec = SampleDualFallbackEnvironment(input.posWS, R, coatRoughness, builtIn);
        float coatSurfaceReduction = 1.0 / (coatA * coatA + 1.0);
        ambient = ambient * (1.0 - coatFresnelV) + (coatSurfaceReduction * coatFresnelV * coatSpec) * ao;
    }
""");
        }

        sb.AppendLine("""
    float3 hdrColor = ambient + direct + emission;
    if (isWater)
    {
        float waterFresnel = 0.02 + 0.98 * pow(saturate(1.0 - NdotV), 5.0);
        alpha = saturate(max(alpha, waterFresnel * 0.85));
    }
    hdrColor = ApplyFog(hdrColor, input.posWS, surfaceFlags);
    return float4(max(hdrColor, float3(0.0, 0.0, 0.0)), alpha);
}
""");
        return sb.ToString();
    }

    private static string BuildCompactVisibleIndirectDrawsCsHlsl(bool useWaveOps)
    {
        if (useWaveOps)
        {
            return """
cbuffer CompactParams : register(b0, space999)
{
    uint StartDraw;
    uint DrawCount;
    uint ExpectedVisState;
    uint OutBaseCmdOffset;
    uint CounterWordOffset;
    uint CompactMode;
    uint Pad0;
    uint Pad1;
};

StructuredBuffer<uint> TemplateCmds : register(t0);
StructuredBuffer<uint> VisState : register(t1);
RWStructuredBuffer<uint> OutCmds : register(u0);
RWStructuredBuffer<uint> DrawCounts : register(u1);

[numthreads(64, 1, 1)]
void CSCompactVisibleIndirectDraws(uint3 dtid : SV_DispatchThreadID)
{
    uint localIdx = dtid.x;
    bool active = localIdx < DrawCount;
    uint drawIdx = StartDraw + localIdx;
    bool visible = false;
    if (active)
    {
        visible = (VisState[drawIdx] == ExpectedVisState);
    }

    if (CompactMode != 0u)
    {
        uint waveVisibleCount = WaveActiveCountBits(visible);
        uint laneOffset = WavePrefixCountBits(visible);
        uint waveBase = 0u;
        if (waveVisibleCount > 0u && WaveIsFirstLane())
        {
            InterlockedAdd(DrawCounts[CounterWordOffset], waveVisibleCount, waveBase);
        }
        waveBase = WaveReadLaneFirst(waveBase);
        if (visible)
        {
            uint outSlot = OutBaseCmdOffset + waveBase + laneOffset;
            uint srcBase = drawIdx * 6u;
            uint dstBase = outSlot * 6u;
            OutCmds[dstBase + 0u] = TemplateCmds[srcBase + 0u];
            OutCmds[dstBase + 1u] = TemplateCmds[srcBase + 1u];
            OutCmds[dstBase + 2u] = TemplateCmds[srcBase + 2u];
            OutCmds[dstBase + 3u] = TemplateCmds[srcBase + 3u];
            OutCmds[dstBase + 4u] = TemplateCmds[srcBase + 4u];
            OutCmds[dstBase + 5u] = TemplateCmds[srcBase + 5u];
        }
    }
    else if (active)
    {
        uint srcBase = drawIdx * 6u;
        uint dstBase = (OutBaseCmdOffset + localIdx) * 6u;
        OutCmds[dstBase + 0u] = TemplateCmds[srcBase + 0u];
        OutCmds[dstBase + 1u] = TemplateCmds[srcBase + 1u];
        OutCmds[dstBase + 2u] = visible ? TemplateCmds[srcBase + 2u] : 0u;
        OutCmds[dstBase + 3u] = TemplateCmds[srcBase + 3u];
        OutCmds[dstBase + 4u] = TemplateCmds[srcBase + 4u];
        OutCmds[dstBase + 5u] = TemplateCmds[srcBase + 5u];
    }
}
""";
        }

        return """
cbuffer CompactParams : register(b0, space999)
{
    uint StartDraw;
    uint DrawCount;
    uint ExpectedVisState;
    uint OutBaseCmdOffset;
    uint CounterWordOffset;
    uint CompactMode;
    uint Pad0;
    uint Pad1;
};

StructuredBuffer<uint> TemplateCmds : register(t0);
StructuredBuffer<uint> VisState : register(t1);
RWStructuredBuffer<uint> OutCmds : register(u0);
RWStructuredBuffer<uint> DrawCounts : register(u1);

groupshared uint gsScan[64];
groupshared uint gsBaseSlot;

[numthreads(64, 1, 1)]
void CSCompactVisibleIndirectDraws(uint3 dtid : SV_DispatchThreadID, uint gtid : SV_GroupIndex)
{
    uint localIdx = dtid.x;
    bool active = localIdx < DrawCount;
    uint drawIdx = StartDraw + localIdx;
    bool visible = false;
    if (active)
    {
        visible = (VisState[drawIdx] == ExpectedVisState);
    }

    if (CompactMode != 0u)
    {
        gsScan[gtid] = visible ? 1u : 0u;
        GroupMemoryBarrierWithGroupSync();

        [unroll]
        for (uint stride = 1u; stride < 64u; stride <<= 1u)
        {
            uint val = (gtid >= stride) ? gsScan[gtid - stride] : 0u;
            GroupMemoryBarrierWithGroupSync();
            gsScan[gtid] += val;
            GroupMemoryBarrierWithGroupSync();
        }

        if (gtid == 63u)
        {
            uint groupTotal = gsScan[63u];
            uint baseSlot = 0u;
            if (groupTotal > 0u)
            {
                InterlockedAdd(DrawCounts[CounterWordOffset], groupTotal, baseSlot);
            }
            gsBaseSlot = baseSlot;
        }
        GroupMemoryBarrierWithGroupSync();

        if (visible)
        {
            uint localOffset = (gtid > 0u) ? gsScan[gtid - 1u] : 0u;
            uint outSlot = OutBaseCmdOffset + gsBaseSlot + localOffset;
            uint srcBase = drawIdx * 6u;
            uint dstBase = outSlot * 6u;
            OutCmds[dstBase + 0u] = TemplateCmds[srcBase + 0u];
            OutCmds[dstBase + 1u] = TemplateCmds[srcBase + 1u];
            OutCmds[dstBase + 2u] = TemplateCmds[srcBase + 2u];
            OutCmds[dstBase + 3u] = TemplateCmds[srcBase + 3u];
            OutCmds[dstBase + 4u] = TemplateCmds[srcBase + 4u];
            OutCmds[dstBase + 5u] = TemplateCmds[srcBase + 5u];
        }
    }
    else if (active)
    {
        uint srcBase = drawIdx * 6u;
        uint dstBase = (OutBaseCmdOffset + localIdx) * 6u;
        OutCmds[dstBase + 0u] = TemplateCmds[srcBase + 0u];
        OutCmds[dstBase + 1u] = TemplateCmds[srcBase + 1u];
        OutCmds[dstBase + 2u] = visible ? TemplateCmds[srcBase + 2u] : 0u;
        OutCmds[dstBase + 3u] = TemplateCmds[srcBase + 3u];
        OutCmds[dstBase + 4u] = TemplateCmds[srcBase + 4u];
        OutCmds[dstBase + 5u] = TemplateCmds[srcBase + 5u];
    }
}
""";
    }

    private static string BuildHiZMsaaCsHlsl() => """
cbuffer HiZBuildCb : register(b0)
{
    uint SrcWidth;
    uint SrcHeight;
    uint DstWidth;
    uint DstHeight;
    uint IsReversedZ;
    uint Pad0;
    uint Pad1;
    uint Pad2;
};

Texture2DMS<float> SrcDepthMs : register(t0);
RWTexture2D<float> DstMip : register(u0);

float ReducePixelMsaa(int2 coord, uint sampleCount, bool reversedZ)
{
    float d = SrcDepthMs.Load(coord, 0);
    [loop]
    for (uint s = 1u; s < sampleCount; s++)
    {
        float sd = SrcDepthMs.Load(coord, (int)s);
        d = reversedZ ? min(d, sd) : max(d, sd);
    }
    return d;
}

[numthreads(8, 8, 1)]
void CSBuildHiZMsaa(uint3 dtid : SV_DispatchThreadID)
{
    if (dtid.x >= DstWidth || dtid.y >= DstHeight)
    {
        return;
    }

    uint texW = 0u;
    uint texH = 0u;
    uint sampleCount = 1u;
    SrcDepthMs.GetDimensions(texW, texH, sampleCount);

    bool reversedZ = IsReversedZ != 0u;
    int2 maxCoord = int2((int)SrcWidth - 1, (int)SrcHeight - 1);
    int2 baseCoord = int2((int)(dtid.x * 2u), (int)(dtid.y * 2u));

    float d00 = ReducePixelMsaa(min(baseCoord + int2(0, 0), maxCoord), sampleCount, reversedZ);
    float d10 = ReducePixelMsaa(min(baseCoord + int2(1, 0), maxCoord), sampleCount, reversedZ);
    float d01 = ReducePixelMsaa(min(baseCoord + int2(0, 1), maxCoord), sampleCount, reversedZ);
    float d11 = ReducePixelMsaa(min(baseCoord + int2(1, 1), maxCoord), sampleCount, reversedZ);

    float d = reversedZ ? min(min(d00, d10), min(d01, d11)) : max(max(d00, d10), max(d01, d11));

    bool extraX = ((SrcWidth & 1u) != 0u) && (dtid.x == DstWidth - 1u) && (SrcWidth > 1u);
    bool extraY = ((SrcHeight & 1u) != 0u) && (dtid.y == DstHeight - 1u) && (SrcHeight > 1u);

    if (extraX)
    {
        float d20 = ReducePixelMsaa(min(baseCoord + int2(2, 0), maxCoord), sampleCount, reversedZ);
        float d21 = ReducePixelMsaa(min(baseCoord + int2(2, 1), maxCoord), sampleCount, reversedZ);
        float ex = reversedZ ? min(d20, d21) : max(d20, d21);
        d = reversedZ ? min(d, ex) : max(d, ex);
    }
    if (extraY)
    {
        float d02 = ReducePixelMsaa(min(baseCoord + int2(0, 2), maxCoord), sampleCount, reversedZ);
        float d12 = ReducePixelMsaa(min(baseCoord + int2(1, 2), maxCoord), sampleCount, reversedZ);
        float ey = reversedZ ? min(d02, d12) : max(d02, d12);
        d = reversedZ ? min(d, ey) : max(d, ey);
    }
    if (extraX && extraY)
    {
        float d22 = ReducePixelMsaa(min(baseCoord + int2(2, 2), maxCoord), sampleCount, reversedZ);
        d = reversedZ ? min(d, d22) : max(d, d22);
    }

    DstMip[dtid.xy] = d;
}
""";
}

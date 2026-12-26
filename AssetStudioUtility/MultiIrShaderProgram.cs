using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using Smolv;

namespace AssetStudio
{
    public enum ShaderIrFormat
    {
        Unknown = 0,
        Dxbc = 1,
        Dxil = 2,
        SpirV = 3,
        GlslCore = 4,
        GlslEs = 5,
        MetalSource = 6,
        MetalAir = 7,
        Wgsl = 8
    }

    public enum ShaderStageKind
    {
        Vertex = 0,
        Fragment = 1,
        Geometry = 2,
        Hull = 3,
        Domain = 4,
        Compute = 5
    }

    public enum TargetGraphicsBackend
    {
        Vulkan = 0,
        Direct3D11 = 1,
        Direct3D12 = 2,
        OpenGL = 3,
        OpenGLES = 4,
        Metal = 5,
        WebGPU = 6
    }

    public sealed record ShaderStageIoVariable(string Name, string Type, int Location = -1, string BuiltIn = "");

    public sealed record ExtractedShaderStageIr(
        ShaderStageKind Stage,
        ShaderIrFormat Format,
        byte[] Payload,
        string EntryPoint,
        ShaderGpuProgramType GpuProgramType,
        IReadOnlyList<string> Keywords,
        int HardwareTier = 0)
    {
        public string? SourceText { get; init; }
        public IReadOnlyDictionary<int, int>? VertexChannels { get; init; }
        public uint SpirVVersion { get; init; }
        public uint SpirVBound { get; init; }
        public ShaderPreviewBuffer[] Buffers { get; init; } = [];
        public ShaderPreviewTextureBinding[] Textures { get; init; } = [];
        public ShaderPreviewStructuredBufferBinding[] StructuredBuffers { get; init; } = [];
        public ShaderPreviewSamplerBinding[] InlineSamplers { get; init; } = [];
        public ShaderPreviewUavBinding[] Uavs { get; init; } = [];
        public ShaderPreviewSpecializationConstant[] SpecializationConstants { get; init; } = [];
        public long ShaderRequirements { get; init; }
        public string[] LocalKeywords { get; init; } = [];
        public string[] GlobalKeywords { get; init; } = [];
        public ShaderStageIoVariable[] StageInputs { get; init; } = [];
        public ShaderStageIoVariable[] StageOutputs { get; init; } = [];
        public uint[] WorkgroupSize { get; init; } = [];
    }

    public sealed record ExtractedMultiIrProgram(
        string ShaderName,
        int SubShaderIndex,
        int PassIndex,
        string PassName,
        string LightMode,
        ShaderCompilerPlatform Platform,
        IReadOnlyList<string> Keywords,
        IReadOnlyList<ExtractedShaderStageIr> Stages)
    {
        public ExtractedShaderStageIr? Vertex => GetStage(ShaderStageKind.Vertex);
        public ExtractedShaderStageIr? Fragment => GetStage(ShaderStageKind.Fragment);
        public ExtractedShaderStageIr? Geometry => GetStage(ShaderStageKind.Geometry);
        public ExtractedShaderStageIr? Hull => GetStage(ShaderStageKind.Hull);
        public ExtractedShaderStageIr? Domain => GetStage(ShaderStageKind.Domain);
        public ExtractedShaderStageIr? Compute => GetStage(ShaderStageKind.Compute);

        public ExtractedShaderStageIr? GetStage(ShaderStageKind stage)
        {
            for (int i = 0; i < Stages.Count; i++)
            {
                if (Stages[i].Stage == stage)
                {
                    return Stages[i];
                }
            }
            return null;
        }
    }

    public sealed record ParsedPlayerParameterBlob(
        ShaderPreviewBuffer[] Buffers,
        ShaderPreviewTextureBinding[] Textures,
        ShaderPreviewStructuredBufferBinding[] StructuredBuffers,
        ShaderPreviewSamplerBinding[] InlineSamplers,
        ShaderPreviewUavBinding[] Uavs,
        ShaderPreviewSpecializationConstant[] SpecializationConstants);

    public static class MultiIrShaderExtractor
    {
        public const int PlayerParamFormat2020 = SerializedShaderPreview.PlayerParamFormat2020;
        public const int PlayerParamFormatTuanjie2023 = SerializedShaderPreview.PlayerParamFormatTuanjie2023;
        public const int PlayerParamFormatUnity7 = SerializedShaderPreview.PlayerParamFormatUnity7;

        public static ParsedPlayerParameterBlob ParsePlayerParameterBlob(BinaryReader reader, bool decodeVulkanBindings = false)
        {
            ArgumentNullException.ThrowIfNull(reader);
            var parsed = SerializedShaderPreview.ReadPlayerBindings(reader, decodeVulkanBindings);
            var layoutsByName = parsed.Layouts
                .GroupBy(l => l.Name, StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => g.ToArray(), StringComparer.Ordinal);
            var buffers = new List<ShaderPreviewBuffer>(parsed.Buffers.Count);
            var boundNames = new HashSet<string>(StringComparer.Ordinal);
            foreach (var bind in parsed.Buffers)
            {
                if (!layoutsByName.TryGetValue(bind.Name, out var layouts))
                {
                    continue;
                }
                boundNames.Add(bind.Name);
                int size = layouts.Max(l => l.Size);
                var merged = SerializedShaderPreview.MergeConstantBufferParameters(bind.Name, layouts);
                var instancedArrays = SerializedShaderPreview.MergeConstantBufferInstancedArrays(layouts);
                buffers.Add(new ShaderPreviewBuffer(bind.Name, bind.Slot, size, merged)
                {
                    DescriptorSet = bind.DescriptorSet,
                    InstancedArrays = instancedArrays
                });
            }
            foreach (var (name, layouts) in layoutsByName)
            {
                if (boundNames.Contains(name))
                {
                    continue;
                }
                int size = layouts.Max(l => l.Size);
                var merged = SerializedShaderPreview.MergeConstantBufferParameters(name, layouts);
                var instancedArrays = SerializedShaderPreview.MergeConstantBufferInstancedArrays(layouts);
                buffers.Add(new ShaderPreviewBuffer(name, -1, size, merged)
                {
                    InstancedArrays = instancedArrays
                });
            }

            return new ParsedPlayerParameterBlob(
                buffers.ToArray(),
                parsed.Textures.Select(t => t.Binding).ToArray(),
                parsed.StructuredBuffers.Select(b => new ShaderPreviewStructuredBufferBinding(b.Name, b.Slot) { DescriptorSet = b.DescriptorSet }).ToArray(),
                parsed.Samplers.Select(s => s.Binding).ToArray(),
                parsed.Uavs.Select(u => u.Binding).ToArray(),
                parsed.SpecializationConstants.ToArray());
        }
        private const uint MetalHeaderFourCc = 0xF00DCAFEu;
        private const uint MetalLibMagic = 0x424C544Du; // 'MTLB'
        private const uint LlvmBitcodeMagic = 0xDEC04342u; // 'BC\xC0\xDE'
        private const uint LlvmBitcodeWrapperMagic = 0x0B17C0DEu;
        private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: false);

        public static ShaderCompilerPlatform? SelectBestPlatformForBackend(Shader shader, TargetGraphicsBackend backend)
        {
            ArgumentNullException.ThrowIfNull(shader);
            return SelectBestPlatformForBackend(shader.platforms, backend);
        }

        public static ShaderCompilerPlatform? SelectBestPlatformForBackend(
            IReadOnlyList<ShaderCompilerPlatform> availablePlatforms,
            string backendName)
        {
            ArgumentNullException.ThrowIfNull(availablePlatforms);
            if (string.IsNullOrWhiteSpace(backendName))
            {
                return availablePlatforms.Count > 0 ? availablePlatforms[0] : null;
            }

            TargetGraphicsBackend backend = backendName.Trim().ToLowerInvariant() switch
            {
                "vulkan" or "vk" => TargetGraphicsBackend.Vulkan,
                "d3d11" or "direct3d11" or "dx11" => TargetGraphicsBackend.Direct3D11,
                "d3d12" or "direct3d12" or "dx12" => TargetGraphicsBackend.Direct3D12,
                "opengl" or "gl" or "glcore" => TargetGraphicsBackend.OpenGL,
                "opengles" or "gles" or "gles3" => TargetGraphicsBackend.OpenGLES,
                "metal" or "mtl" => TargetGraphicsBackend.Metal,
                "webgpu" or "wgpu" or "wgsl" => TargetGraphicsBackend.WebGPU,
                _ => throw new ArgumentException($"Unknown graphics backend '{backendName}'.", nameof(backendName))
            };
            return SelectBestPlatformForBackend(availablePlatforms, backend);
        }

        public static ShaderCompilerPlatform? SelectBestPlatformForBackend(
            IReadOnlyList<ShaderCompilerPlatform> availablePlatforms,
            TargetGraphicsBackend backend)
        {
            ArgumentNullException.ThrowIfNull(availablePlatforms);
            if (availablePlatforms.Count == 0)
            {
                return null;
            }

            // Always pick zero-conversion native pass-through first when embedded in the shader.
            ReadOnlySpan<ShaderCompilerPlatform> order = backend switch
            {
                TargetGraphicsBackend.Vulkan =>
                [
                    ShaderCompilerPlatform.Vulkan,
                    ShaderCompilerPlatform.D3D11,
                    ShaderCompilerPlatform.D3D12,
                    ShaderCompilerPlatform.OpenGLCore,
                    ShaderCompilerPlatform.GLES3Plus,
                    ShaderCompilerPlatform.Metal
                ],
                TargetGraphicsBackend.Direct3D11 =>
                [
                    ShaderCompilerPlatform.D3D11,
                    ShaderCompilerPlatform.D3D12,
                    ShaderCompilerPlatform.Vulkan,
                    ShaderCompilerPlatform.OpenGLCore,
                    ShaderCompilerPlatform.GLES3Plus
                ],
                TargetGraphicsBackend.Direct3D12 =>
                [
                    ShaderCompilerPlatform.D3D12,
                    ShaderCompilerPlatform.D3D11,
                    ShaderCompilerPlatform.Vulkan,
                    ShaderCompilerPlatform.OpenGLCore
                ],
                TargetGraphicsBackend.Metal =>
                [
                    ShaderCompilerPlatform.Metal,
                    ShaderCompilerPlatform.Vulkan,
                    ShaderCompilerPlatform.D3D11,
                    ShaderCompilerPlatform.OpenGLCore,
                    ShaderCompilerPlatform.GLES3Plus
                ],
                TargetGraphicsBackend.OpenGL =>
                [
                    ShaderCompilerPlatform.OpenGLCore,
                    ShaderCompilerPlatform.D3D11,
                    ShaderCompilerPlatform.GLES3Plus,
                    ShaderCompilerPlatform.Vulkan,
                    ShaderCompilerPlatform.D3D12,
                    ShaderCompilerPlatform.GL
                ],
                TargetGraphicsBackend.OpenGLES =>
                [
                    ShaderCompilerPlatform.GLES3Plus,
                    ShaderCompilerPlatform.GLES20,
                    ShaderCompilerPlatform.OpenGLCore,
                    ShaderCompilerPlatform.Vulkan,
                    ShaderCompilerPlatform.D3D11
                ],
                TargetGraphicsBackend.WebGPU =>
                [
                    ShaderCompilerPlatform.WebGPU,
                    ShaderCompilerPlatform.Vulkan,
                    ShaderCompilerPlatform.D3D11,
                    ShaderCompilerPlatform.D3D12,
                    ShaderCompilerPlatform.OpenGLCore,
                    ShaderCompilerPlatform.GLES3Plus
                ],
                _ => throw new ArgumentOutOfRangeException(nameof(backend))
            };

            foreach (var candidate in order)
            {
                for (int i = 0; i < availablePlatforms.Count; i++)
                {
                    if (availablePlatforms[i] == candidate)
                    {
                        return candidate;
                    }
                }
            }

            return availablePlatforms[0];
        }

        public static bool IsZeroConversionMatch(TargetGraphicsBackend backend, ShaderIrFormat format) => (backend, format) switch
        {
            (TargetGraphicsBackend.Vulkan, ShaderIrFormat.SpirV) => true,
            (TargetGraphicsBackend.Direct3D11, ShaderIrFormat.Dxbc) => true,
            (TargetGraphicsBackend.Direct3D12, ShaderIrFormat.Dxil or ShaderIrFormat.Dxbc) => true,
            (TargetGraphicsBackend.OpenGL, ShaderIrFormat.GlslCore) => true,
            (TargetGraphicsBackend.OpenGLES, ShaderIrFormat.GlslEs) => true,
            (TargetGraphicsBackend.Metal, ShaderIrFormat.MetalSource or ShaderIrFormat.MetalAir) => true,
            (TargetGraphicsBackend.WebGPU, ShaderIrFormat.Wgsl) => true,
            _ => false
        };

        public static IReadOnlyList<ExtractedMultiIrProgram> ExtractForBackend(
            Shader shader,
            TargetGraphicsBackend backend,
            int? subShaderIndex = null,
            int? passIndex = null)
        {
            ArgumentNullException.ThrowIfNull(shader);
            var selected = SelectBestPlatformForBackend(shader, backend);
            return Extract(shader, selected, subShaderIndex, passIndex);
        }

        public static IReadOnlyList<ExtractedMultiIrProgram> Extract(
            Shader shader,
            ShaderCompilerPlatform? preferredPlatform = null,
            int? subShaderIndex = null,
            int? passIndex = null)
        {
            ArgumentNullException.ThrowIfNull(shader);
            if (shader.m_ParsedForm != null && shader.compressedBlob != null)
            {
                return ExtractSerialized(shader, preferredPlatform, subShaderIndex, passIndex);
            }
            if (shader.m_SubProgramBlob != null && shader.m_Script != null)
            {
                return ExtractLegacy(shader, subShaderIndex, passIndex);
            }
            return [];
        }

        public static ShaderIrFormat DetectDxContainerFormat(ReadOnlySpan<byte> dxContainerBytes)
        {
            if (dxContainerBytes.Length < 32 || !dxContainerBytes.StartsWith("DXBC"u8))
            {
                return ShaderIrFormat.Unknown;
            }

            uint containerSize = BinaryPrimitives.ReadUInt32LittleEndian(dxContainerBytes[24..28]);
            if (containerSize < 32 || containerSize > (uint)dxContainerBytes.Length)
            {
                return ShaderIrFormat.Unknown;
            }

            uint chunkCount = BinaryPrimitives.ReadUInt32LittleEndian(dxContainerBytes[28..32]);
            if (chunkCount == 0 || chunkCount > (containerSize - 32) / 4)
            {
                return ShaderIrFormat.Unknown;
            }

            bool hasDxil = false;
            bool hasDxbcCode = false;
            for (int i = 0; i < chunkCount; i++)
            {
                uint offset = BinaryPrimitives.ReadUInt32LittleEndian(dxContainerBytes[(32 + i * 4)..]);
                if (offset < 32 + chunkCount * 4 || offset > containerSize - 8)
                {
                    return ShaderIrFormat.Unknown;
                }
                uint chunkLen = BinaryPrimitives.ReadUInt32LittleEndian(dxContainerBytes[((int)offset + 4)..]);
                if (chunkLen > containerSize - offset - 8)
                {
                    return ShaderIrFormat.Unknown;
                }

                ReadOnlySpan<byte> fourCc = dxContainerBytes.Slice((int)offset, 4);
                if (fourCc.SequenceEqual("DXIL"u8))
                {
                    hasDxil = true;
                }
                else if (fourCc.SequenceEqual("SHDR"u8) || fourCc.SequenceEqual("SHEX"u8))
                {
                    hasDxbcCode = true;
                }
            }

            if (hasDxil)
            {
                return ShaderIrFormat.Dxil;
            }
            return hasDxbcCode ? ShaderIrFormat.Dxbc : ShaderIrFormat.Unknown;
        }

        public static bool TryExtractDxContainer(
            ReadOnlySpan<byte> unityProgramCode,
            out ReadOnlySpan<byte> containerBytes,
            out ShaderIrFormat format,
            int programVersion = 0)
        {
            containerBytes = default;
            format = ShaderIrFormat.Unknown;
            if (unityProgramCode.Length < 32)
            {
                return false;
            }

            int prefix = -1;
            if (unityProgramCode.StartsWith("DXBC"u8))
            {
                prefix = 0;
            }
            else if (unityProgramCode[0] == 1)
            {
                if (programVersion == 201509030 && unityProgramCode.Length >= 37 && unityProgramCode.Slice(5, 4).SequenceEqual("DXBC"u8))
                {
                    prefix = 5;
                }
                else if (unityProgramCode.Length >= 38 && unityProgramCode.Slice(6, 4).SequenceEqual("DXBC"u8))
                {
                    prefix = 6;
                }
                else if (unityProgramCode.Length >= 37 && unityProgramCode.Slice(5, 4).SequenceEqual("DXBC"u8))
                {
                    prefix = 5;
                }
            }
            else if (unityProgramCode[0] == 2 && unityProgramCode.Length >= 70 && unityProgramCode.Slice(38, 4).SequenceEqual("DXBC"u8))
            {
                prefix = 38;
            }

            if (prefix < 0)
            {
                return false;
            }

            var candidate = unityProgramCode[prefix..];
            uint containerSize = BinaryPrimitives.ReadUInt32LittleEndian(candidate[24..28]);
            if (containerSize < 32 || containerSize > (uint)candidate.Length)
            {
                return false;
            }

            var slice = candidate[..(int)containerSize];
            var detected = DetectDxContainerFormat(slice);
            if (detected == ShaderIrFormat.Unknown)
            {
                return false;
            }

            containerBytes = slice;
            format = detected;
            return true;
        }

        public static bool TryDecodeSmolv(ReadOnlySpan<byte> smolvOrSpirv, out byte[] spirvBytes)
        {
            spirvBytes = [];
            if (smolvOrSpirv.Length < 20)
            {
                return false;
            }

            uint magic = BinaryPrimitives.ReadUInt32LittleEndian(smolvOrSpirv[0..4]);
            if (magic == SmolvDecoder.SpirVHeaderMagic)
            {
                if ((smolvOrSpirv.Length & 3) != 0)
                {
                    return false;
                }
                spirvBytes = smolvOrSpirv.ToArray();
                return true;
            }

            if (magic != SmolvDecoder.SmolHeaderMagic || smolvOrSpirv.Length < 24)
            {
                return false;
            }

            uint rawVersion = BinaryPrimitives.ReadUInt32LittleEndian(smolvOrSpirv[4..8]);
            uint smolvVersion = rawVersion >> 24;
            uint spirvVersion = rawVersion & 0x00FFFFFFu;
            if (smolvVersion > 1 || spirvVersion < 0x00010000u || spirvVersion > 0x00010600u)
            {
                return false;
            }

            int decodedSize = BinaryPrimitives.ReadInt32LittleEndian(smolvOrSpirv[20..24]);
            if (decodedSize < 20 || (decodedSize & 3) != 0 || decodedSize > Array.MaxLength)
            {
                return false;
            }

            var output = new byte[decodedSize];
            if (smolvVersion == 0)
            {
                // Delegate SMOL-V format v0 directly to existing SmolvDecoder (stream overload supports SPIR-V 1.0..1.6).
                using var inputStream = new ReadOnlyMemoryStream(smolvOrSpirv.ToArray());
                using var outputStream = new WritableMemoryStream(output);
                try
                {
                    if (!SmolvDecoder.Decode(inputStream, smolvOrSpirv.Length, outputStream))
                    {
                        return false;
                    }
                }
                catch (Exception ex) when (ex is NotSupportedException or IOException or ArgumentException)
                {
                    return false;
                }
                spirvBytes = output;
                return true;
            }

            // SMOL-V format v1 (Unity 2020.2+ / Unity 6000.x Android/Vulkan):
            // - Header version masks off SMOL-V format byte (version & 0x00FFFFFF)
            // - OpDecorate & OpMemberDecorate use zigzag-signed delta IDs
            // - OpMemberDecorate is batched by target struct ID with delta member & Offset encoding
            // - OpDeltaFromResult operands use zigzag-signed deltas from prevResult
            int inPos = 24;
            int outPos = 0;

            BinaryPrimitives.WriteUInt32LittleEndian(output.AsSpan(0, 4), SmolvDecoder.SpirVHeaderMagic);
            BinaryPrimitives.WriteUInt32LittleEndian(output.AsSpan(4, 4), spirvVersion);
            BinaryPrimitives.WriteUInt32LittleEndian(output.AsSpan(8, 4), BinaryPrimitives.ReadUInt32LittleEndian(smolvOrSpirv[8..12]));
            BinaryPrimitives.WriteUInt32LittleEndian(output.AsSpan(12, 4), BinaryPrimitives.ReadUInt32LittleEndian(smolvOrSpirv[12..16]));
            BinaryPrimitives.WriteUInt32LittleEndian(output.AsSpan(16, 4), BinaryPrimitives.ReadUInt32LittleEndian(smolvOrSpirv[16..20]));
            outPos = 20;

            int prevResult = 0;
            int prevDecorate = 0;

            while (inPos < smolvOrSpirv.Length)
            {
                if (!ReadSmolvVarint(smolvOrSpirv, ref inPos, out uint lo))
                {
                    return false;
                }

                uint instrLen = ((lo >> 20) << 4) | ((lo >> 4) & 0xFu);
                SpvOp op = RemapSmolvOp((SpvOp)(((lo >> 4) & 0xFFF0u) | (lo & 0xFu)));
                instrLen = DecodeSmolvLen(op, instrLen);

                if (op == SpvOp.MemberDecorate)
                {
                    if (!ReadSmolvVarint(smolvOrSpirv, ref inPos, out uint idDelta))
                    {
                        return false;
                    }
                    prevDecorate += SmolvZigDecode(idDelta);
                    if (!ReadSmolvVarint(smolvOrSpirv, ref inPos, out uint memberCount))
                    {
                        return false;
                    }
                    uint prevMember = 0;
                    uint prevOffset = 0;
                    for (uint m = 0; m < memberCount; m++)
                    {
                        if (!ReadSmolvVarint(smolvOrSpirv, ref inPos, out uint mDelta) ||
                            !ReadSmolvVarint(smolvOrSpirv, ref inPos, out uint dec))
                        {
                            return false;
                        }
                        prevMember += mDelta;
                        int knownExtra = SmolvDecorationExtraOps((int)dec);
                        uint extraCount;
                        if (knownExtra == -1)
                        {
                            if (!ReadSmolvVarint(smolvOrSpirv, ref inPos, out extraCount))
                            {
                                return false;
                            }
                        }
                        else
                        {
                            extraCount = (uint)knownExtra;
                        }

                        if (extraCount > 0xFFFFu - 4u)
                        {
                            return false;
                        }

                        uint wordCount = 4u + extraCount;
                        if (outPos + (long)wordCount * 4 > decodedSize)
                        {
                            return false;
                        }

                        WriteU32(output, ref outPos, (wordCount << 16) | (uint)SpvOp.MemberDecorate);
                        WriteU32(output, ref outPos, unchecked((uint)prevDecorate));
                        WriteU32(output, ref outPos, prevMember);
                        WriteU32(output, ref outPos, dec);

                        if (dec == 35 /* Offset */ && extraCount == 1)
                        {
                            if (!ReadSmolvVarint(smolvOrSpirv, ref inPos, out uint offDelta))
                            {
                                return false;
                            }
                            prevOffset += offDelta;
                            WriteU32(output, ref outPos, prevOffset);
                        }
                        else
                        {
                            for (uint e = 0; e < extraCount; e++)
                            {
                                if (!ReadSmolvVarint(smolvOrSpirv, ref inPos, out uint extraVal))
                                {
                                    return false;
                                }
                                WriteU32(output, ref outPos, extraVal);
                            }
                        }
                    }
                    continue;
                }

                bool wasSwizzle = op == SpvOp.VectorShuffleCompact;
                if (wasSwizzle)
                {
                    op = SpvOp.VectorShuffle;
                }

                if (instrLen == 0 || instrLen > 0xFFFFu || outPos + (long)instrLen * 4 > decodedSize)
                {
                    return false;
                }

                WriteU32(output, ref outPos, (instrLen << 16) | (uint)op);
                uint ioffs = 1;

                if (op.OpHasType())
                {
                    if (ioffs >= instrLen || !ReadSmolvVarint(smolvOrSpirv, ref inPos, out uint typeId))
                    {
                        return false;
                    }
                    WriteU32(output, ref outPos, typeId);
                    ioffs++;
                }

                if (op.OpHasResult())
                {
                    if (ioffs >= instrLen || !ReadSmolvVarint(smolvOrSpirv, ref inPos, out uint resDelta))
                    {
                        return false;
                    }
                    prevResult += SmolvZigDecode(resDelta);
                    WriteU32(output, ref outPos, unchecked((uint)prevResult));
                    ioffs++;
                }

                if (op == SpvOp.Decorate)
                {
                    if (ioffs >= instrLen || !ReadSmolvVarint(smolvOrSpirv, ref inPos, out uint decDelta))
                    {
                        return false;
                    }
                    prevDecorate += SmolvZigDecode(decDelta);
                    WriteU32(output, ref outPos, unchecked((uint)prevDecorate));
                    ioffs++;
                }

                int relativeCount = op.OpDeltaFromResult();
                if (relativeCount < 0)
                {
                    relativeCount = -relativeCount;
                }
                for (int i = 0; i < relativeCount && ioffs < instrLen; i++, ioffs++)
                {
                    if (!ReadSmolvVarint(smolvOrSpirv, ref inPos, out uint delta))
                    {
                        return false;
                    }
                    WriteU32(output, ref outPos, unchecked((uint)(prevResult - SmolvZigDecode(delta))));
                }

                if (wasSwizzle && instrLen <= 9)
                {
                    if (inPos >= smolvOrSpirv.Length)
                    {
                        return false;
                    }
                    uint swizzle = smolvOrSpirv[inPos++];
                    if (instrLen > 5) WriteU32(output, ref outPos, swizzle >> 6);
                    if (instrLen > 6) WriteU32(output, ref outPos, (swizzle >> 4) & 3u);
                    if (instrLen > 7) WriteU32(output, ref outPos, (swizzle >> 2) & 3u);
                    if (instrLen > 8) WriteU32(output, ref outPos, swizzle & 3u);
                }
                else if (op.OpVarRest())
                {
                    for (; ioffs < instrLen; ioffs++)
                    {
                        if (!ReadSmolvVarint(smolvOrSpirv, ref inPos, out uint val))
                        {
                            return false;
                        }
                        WriteU32(output, ref outPos, val);
                    }
                }
                else
                {
                    for (; ioffs < instrLen; ioffs++)
                    {
                        if (inPos + 4 > smolvOrSpirv.Length)
                        {
                            return false;
                        }
                        WriteU32(output, ref outPos, BinaryPrimitives.ReadUInt32LittleEndian(smolvOrSpirv.Slice(inPos, 4)));
                        inPos += 4;
                    }
                }
            }

            if (outPos != decodedSize)
            {
                return false;
            }

            spirvBytes = output;
            return true;
        }

        public static bool TryInspectSpirV(
            ReadOnlySpan<byte> spirvBytes,
            out uint spirvVersion,
            out uint bound,
            out ShaderStageKind? stageKind,
            out string? entryPoint)
        {
            spirvVersion = 0;
            bound = 0;
            stageKind = null;
            entryPoint = null;

            if (spirvBytes.Length < 20 || (spirvBytes.Length & 3) != 0)
            {
                return false;
            }

            uint magic = BinaryPrimitives.ReadUInt32LittleEndian(spirvBytes[0..4]);
            if (magic != SmolvDecoder.SpirVHeaderMagic)
            {
                return false;
            }

            spirvVersion = BinaryPrimitives.ReadUInt32LittleEndian(spirvBytes[4..8]);
            if ((spirvVersion & 0xFF0000FFu) != 0)
            {
                return false;
            }

            bound = BinaryPrimitives.ReadUInt32LittleEndian(spirvBytes[12..16]);
            int wordCount = spirvBytes.Length / 4;
            int idx = 5;
            while (idx < wordCount)
            {
                uint word = BinaryPrimitives.ReadUInt32LittleEndian(spirvBytes.Slice(idx * 4, 4));
                int len = (int)(word >> 16);
                int op = (int)(word & 0xFFFFu);
                if (len <= 0 || idx + len > wordCount)
                {
                    return false;
                }

                if (op == (int)SpvOp.EntryPoint && len >= 4 && entryPoint == null)
                {
                    uint execModel = BinaryPrimitives.ReadUInt32LittleEndian(spirvBytes.Slice((idx + 1) * 4, 4));
                    stageKind = execModel switch
                    {
                        0 => ShaderStageKind.Vertex,
                        1 => ShaderStageKind.Hull,
                        2 => ShaderStageKind.Domain,
                        3 => ShaderStageKind.Geometry,
                        4 => ShaderStageKind.Fragment,
                        5 => ShaderStageKind.Compute,
                        _ => null
                    };

                    int nameStart = (idx + 3) * 4;
                    int nameLimit = (idx + len) * 4;
                    int nameEnd = nameStart;
                    while (nameEnd < nameLimit && spirvBytes[nameEnd] != 0)
                    {
                        nameEnd++;
                    }
                    entryPoint = Encoding.UTF8.GetString(spirvBytes.Slice(nameStart, nameEnd - nameStart));
                }

                idx += len;
            }

            return true;
        }

        public static IReadOnlyList<ExtractedShaderStageIr> ExtractVulkanSpirVStages(
            byte[] programCode,
            IReadOnlyList<string> keywords,
            int hardwareTier = 0) =>
            ExtractVulkanSpirVStagesCore(programCode, keywords, hardwareTier, strict: false);

        internal static List<ExtractedShaderStageIr> ExtractVulkanSpirVStagesCore(
            byte[] programCode,
            IReadOnlyList<string> keywords,
            int hardwareTier,
            bool strict)
        {
            ArgumentNullException.ThrowIfNull(programCode);
            if (programCode.Length < 12)
            {
                if (strict && programCode.Length > 0)
                {
                    throw new InvalidDataException("Truncated Vulkan shader program code.");
                }
                return [];
            }

            // Direct raw SPIR-V or standalone SMOL-V payload.
            uint headMagic = BinaryPrimitives.ReadUInt32LittleEndian(programCode.AsSpan(0, 4));
            if (headMagic is SmolvDecoder.SpirVHeaderMagic or SmolvDecoder.SmolHeaderMagic)
            {
                if (TryDecodeSmolv(programCode, out var singleSpirv) &&
                    TryInspectSpirV(singleSpirv, out uint ver, out uint bound, out var stage, out var ep))
                {
                    return
                    [
                        new ExtractedShaderStageIr(
                            stage ?? ShaderStageKind.Vertex,
                            ShaderIrFormat.SpirV,
                            singleSpirv,
                            string.IsNullOrEmpty(ep) ? "main" : ep,
                            ShaderGpuProgramType.SPIRV,
                            keywords,
                            hardwareTier)
                        {
                            SpirVVersion = ver,
                            SpirVBound = bound
                        }
                    ];
                }
                if (strict)
                {
                    throw new InvalidDataException("Failed to decode standalone Vulkan SPIR-V/SMOL-V shader payload.");
                }
                return [];
            }

            // Unity Vulkan snippet table: int32 requirements + up to 6 (offset, size) entries.
            var stages = new List<ExtractedShaderStageIr>(2);
            int minOffset = programCode.Length;
            int pos = 4; // skip requirements int32
            for (int snippetIndex = 0; snippetIndex < 6 && pos + 8 <= minOffset; snippetIndex++, pos += 8)
            {
                int offset = BinaryPrimitives.ReadInt32LittleEndian(programCode.AsSpan(pos, 4));
                int size = BinaryPrimitives.ReadInt32LittleEndian(programCode.AsSpan(pos + 4, 4));
                if (size < 0)
                {
                    if (strict)
                    {
                        throw new InvalidDataException($"Invalid negative Vulkan snippet size at slot {snippetIndex} (offset {offset}, size {size}).");
                    }
                    continue;
                }
                if (size == 0)
                {
                    continue;
                }
                if (offset < 0 || offset > programCode.Length - size)
                {
                    if (strict)
                    {
                        throw new InvalidDataException($"Invalid Vulkan snippet bounds at slot {snippetIndex} (offset {offset}, size {size}).");
                    }
                    continue;
                }
                if (offset < minOffset)
                {
                    minOffset = offset;
                }

                if (!TryDecodeSmolv(programCode.AsSpan(offset, size), out var spirvBytes))
                {
                    if (strict)
                    {
                        throw new InvalidDataException($"Failed to decode SMOL-V/SPIR-V payload for Vulkan snippet slot {snippetIndex}.");
                    }
                    continue;
                }
                if (!TryInspectSpirV(spirvBytes, out uint ver, out uint bound, out var inspectedStage, out var ep))
                {
                    if (strict)
                    {
                        throw new InvalidDataException($"Invalid SPIR-V module header or instruction stream for Vulkan snippet slot {snippetIndex}.");
                    }
                    continue;
                }

                ShaderStageKind stageKind = inspectedStage ?? snippetIndex switch
                {
                    0 => ShaderStageKind.Vertex,
                    1 => ShaderStageKind.Fragment,
                    2 => ShaderStageKind.Hull,
                    3 => ShaderStageKind.Domain,
                    4 => ShaderStageKind.Geometry,
                    5 => ShaderStageKind.Compute,
                    _ => ShaderStageKind.Vertex
                };

                stages.Add(new ExtractedShaderStageIr(
                    stageKind,
                    ShaderIrFormat.SpirV,
                    spirvBytes,
                    string.IsNullOrEmpty(ep) ? "main" : ep,
                    ShaderGpuProgramType.SPIRV,
                    keywords,
                    hardwareTier)
                {
                    SpirVVersion = ver,
                    SpirVBound = bound
                });
            }

            return stages;
        }

        public static IReadOnlyList<ExtractedShaderStageIr> ExtractGlslStages(
            byte[] programCode,
            ShaderGpuProgramType gpuType,
            IReadOnlyList<string> keywords,
            int hardwareTier = 0,
            ShaderStageKind? fallbackStage = null)
        {
            ArgumentNullException.ThrowIfNull(programCode);
            if (programCode.Length == 0)
            {
                return [];
            }

            ShaderIrFormat format = gpuType is ShaderGpuProgramType.GLES or ShaderGpuProgramType.GLES3
                or ShaderGpuProgramType.GLES31 or ShaderGpuProgramType.GLES31AEP
                ? ShaderIrFormat.GlslEs
                : ShaderIrFormat.GlslCore;

            string fullSource = Utf8NoBom.GetString(programCode).TrimEnd('\0');
            if (string.IsNullOrWhiteSpace(fullSource))
            {
                return [];
            }

            var split = SplitGlslConditionalStages(fullSource);
            if (split.Count == 0)
            {
                var stage = fallbackStage ?? ShaderStageKind.Vertex;
                var reflected = ReflectGlslSource(fullSource);
                return
                [
                    new ExtractedShaderStageIr(
                        stage,
                        format,
                        Utf8NoBom.GetBytes(fullSource),
                        "main",
                        gpuType,
                        keywords,
                        hardwareTier)
                    {
                        SourceText = fullSource,
                        Buffers = reflected.Buffers,
                        Textures = reflected.Textures,
                        StructuredBuffers = reflected.StructuredBuffers,
                        Uavs = reflected.Uavs,
                        StageInputs = reflected.Inputs,
                        StageOutputs = reflected.Outputs,
                        WorkgroupSize = reflected.WorkgroupSize
                    }
                ];
            }

            var result = new List<ExtractedShaderStageIr>(split.Count);
            foreach (var (stage, source) in split)
            {
                var reflected = ReflectGlslSource(source);
                result.Add(new ExtractedShaderStageIr(
                    stage,
                    format,
                    Utf8NoBom.GetBytes(source),
                    "main",
                    gpuType,
                    keywords,
                    hardwareTier)
                {
                    SourceText = source,
                    Buffers = reflected.Buffers,
                    Textures = reflected.Textures,
                    StructuredBuffers = reflected.StructuredBuffers,
                    Uavs = reflected.Uavs,
                    StageInputs = reflected.Inputs,
                    StageOutputs = reflected.Outputs,
                    WorkgroupSize = reflected.WorkgroupSize
                });
            }
            return result;
        }

        public static IReadOnlyList<ExtractedShaderStageIr> ExtractWgslStages(
            byte[] programCode,
            IReadOnlyList<string> keywords,
            int hardwareTier = 0,
            ShaderStageKind? fallbackStage = null)
        {
            ArgumentNullException.ThrowIfNull(programCode);
            if (programCode.Length == 0)
            {
                return [];
            }

            string source = programCode.Length >= 6 && programCode.AsSpan(0, 4).SequenceEqual("GWCS"u8)
                && ComputeShaderInspector.TryExtractGwcsWgsl(programCode, out _, out var gwcsWgsl)
                ? gwcsWgsl
                : Utf8NoBom.GetString(programCode).TrimEnd('\0');
            if (string.IsNullOrWhiteSpace(source))
            {
                return [];
            }

            var reflected = ReflectWgslSource(source);
            var payloadBytes = Utf8NoBom.GetBytes(source);

            if (reflected.EntryPoints.Count == 0)
            {
                return
                [
                    new ExtractedShaderStageIr(
                        fallbackStage ?? ShaderStageKind.Vertex,
                        ShaderIrFormat.Wgsl,
                        payloadBytes,
                        "main",
                        ShaderGpuProgramType.WebGPU,
                        keywords,
                        hardwareTier)
                    {
                        SourceText = source,
                        Buffers = reflected.Buffers,
                        Textures = reflected.Textures,
                        StructuredBuffers = reflected.StructuredBuffers,
                        InlineSamplers = reflected.Samplers,
                        Uavs = reflected.Uavs,
                        StageInputs = reflected.Inputs,
                        StageOutputs = reflected.Outputs,
                        WorkgroupSize = reflected.DefaultWorkgroupSize
                    }
                ];
            }

            var results = new List<ExtractedShaderStageIr>(reflected.EntryPoints.Count);
            foreach (var ep in reflected.EntryPoints)
            {
                results.Add(new ExtractedShaderStageIr(
                    ep.Stage,
                    ShaderIrFormat.Wgsl,
                    payloadBytes,
                    ep.Name,
                    ShaderGpuProgramType.WebGPU,
                    keywords,
                    hardwareTier)
                {
                    SourceText = source,
                    Buffers = reflected.Buffers,
                    Textures = reflected.Textures,
                    StructuredBuffers = reflected.StructuredBuffers,
                    InlineSamplers = reflected.Samplers,
                    Uavs = reflected.Uavs,
                    StageInputs = ep.Inputs.Length > 0 ? ep.Inputs : reflected.Inputs,
                    StageOutputs = ep.Outputs.Length > 0 ? ep.Outputs : reflected.Outputs,
                    WorkgroupSize = ep.WorkgroupSize.Length > 0 ? ep.WorkgroupSize : reflected.DefaultWorkgroupSize
                });
            }
            return results;
        }

        private sealed record ReflectedShaderSource(
            ShaderPreviewBuffer[] Buffers,
            ShaderPreviewTextureBinding[] Textures,
            ShaderPreviewStructuredBufferBinding[] StructuredBuffers,
            ShaderPreviewSamplerBinding[] Samplers,
            ShaderPreviewUavBinding[] Uavs,
            ShaderStageIoVariable[] Inputs,
            ShaderStageIoVariable[] Outputs,
            uint[] WorkgroupSize);

        private sealed record ReflectedWgslEntryPoint(
            ShaderStageKind Stage,
            string Name,
            uint[] WorkgroupSize,
            ShaderStageIoVariable[] Inputs,
            ShaderStageIoVariable[] Outputs);

        private sealed record ReflectedWgslSource(
            ShaderPreviewBuffer[] Buffers,
            ShaderPreviewTextureBinding[] Textures,
            ShaderPreviewStructuredBufferBinding[] StructuredBuffers,
            ShaderPreviewSamplerBinding[] Samplers,
            ShaderPreviewUavBinding[] Uavs,
            ShaderStageIoVariable[] Inputs,
            ShaderStageIoVariable[] Outputs,
            uint[] DefaultWorkgroupSize,
            List<ReflectedWgslEntryPoint> EntryPoints);

        private static readonly Regex GlslLayoutAttrRegex = new(
            @"layout\s*\((?<attrs>[^)]*)\)",
            RegexOptions.Compiled | RegexOptions.CultureInvariant);

        private static readonly Regex GlslIntAttrRegex = new(
            @"\b(?<key>binding|set|location|local_size_x|local_size_y|local_size_z)\s*=\s*(?<val>\d+)\b",
            RegexOptions.Compiled | RegexOptions.CultureInvariant);

        private static readonly Regex GlslUniformBlockRegex = new(
            @"layout\s*\((?<attrs>[^)]*)\)\s*(?:(?:row_major|column_major)\s+)*uniform\s+(?<name>[A-Za-z_][A-Za-z0-9_]*)\s*\{(?<body>[^}]*)\}\s*(?:[A-Za-z_][A-Za-z0-9_]*\s*)?;",
            RegexOptions.Compiled | RegexOptions.CultureInvariant);

        private static readonly Regex GlslStorageBlockRegex = new(
            @"layout\s*\((?<attrs>[^)]*)\)\s*(?<mods>(?:(?:readonly|writeonly|coherent|restrict|volatile|std140|std430)\s+)*)buffer\s+(?<name>[A-Za-z_][A-Za-z0-9_]*)\s*\{",
            RegexOptions.Compiled | RegexOptions.CultureInvariant);

        private static readonly Regex GlslImageDeclRegex = new(
            @"(?:layout\s*\((?<attrs>[^)]*)\)\s*)?(?:(?:readonly|writeonly|coherent|restrict|volatile|highp|mediump|lowp)\s+)*uniform\s+(?:(?:readonly|writeonly|coherent|restrict|volatile|highp|mediump|lowp)\s+)*(?<type>[iu]?image(?:1D|2D|3D|Cube|1DArray|2DArray|CubeArray|2DMS|2DMSArray|Buffer))\s+(?<name>[A-Za-z_][A-Za-z0-9_]*)\s*;",
            RegexOptions.Compiled | RegexOptions.CultureInvariant);

        private static readonly Regex GlslSamplerDeclRegex = new(
            @"(?:layout\s*\((?<attrs>[^)]*)\)\s*)?(?:(?:highp|mediump|lowp)\s+)*uniform\s+(?:(?:highp|mediump|lowp)\s+)*(?<type>[iu]?sampler(?:1D|2D|3D|Cube|1DArray|2DArray|CubeArray|2DMS|2DMSArray|2DRect|Buffer)(?:Shadow)?)\s+(?<name>[A-Za-z_][A-Za-z0-9_]*)\s*(?:\[\s*\d+\s*\])?\s*;",
            RegexOptions.Compiled | RegexOptions.CultureInvariant);

        private static readonly Regex GlslBareUniformRegex = new(
            @"^\s*(?:layout\s*\((?<attrs>[^)]*)\)\s*)?uniform\s+(?:(?:highp|mediump|lowp|flat|smooth|noperspective)\s+)*(?<type>(?:bool|int|uint|float|double|[biud]?vec[234]|d?mat[234](?:x[234])?))\s+(?<name>[A-Za-z_][A-Za-z0-9_]*)(?:\s*\[\s*(?<arr>\d+)\s*\])?\s*;",
            RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.Multiline);

        private static readonly Regex GlslBlockMemberRegex = new(
            @"(?:(?<pack>row_major|column_major)\s+)?(?:(?:highp|mediump|lowp|flat)\s+)*(?<type>(?:bool|int|uint|float|double|[biud]?vec[234]|d?mat[234](?:x[234])?))\s+(?<name>[A-Za-z_][A-Za-z0-9_]*)(?:\s*\[\s*(?<arr>\d+)\s*\])?\s*;",
            RegexOptions.Compiled | RegexOptions.CultureInvariant);

        private static readonly Regex GlslStageIoRegex = new(
            @"^\s*(?:layout\s*\((?<attrs>[^)]*)\)\s*)?(?:(?:flat|smooth|noperspective|centroid|sample|invariant|highp|mediump|lowp)\s+)*(?<dir>in|out)\s+(?:(?:flat|smooth|noperspective|centroid|highp|mediump|lowp)\s+)*(?<type>[A-Za-z_][A-Za-z0-9_]*)\s+(?<name>[A-Za-z_][A-Za-z0-9_]*)(?:\s*\[\s*\d+\s*\])?\s*;",
            RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.Multiline);

        private static readonly Regex WgslVarRegex = new(
            @"(?<attrs>(?:@[A-Za-z_][A-Za-z0-9_]*(?:\s*\([^)]*\))?\s*)+)var(?:\s*<\s*(?<addr>[^>]+)\s*>)?\s+(?<name>[A-Za-z_][A-Za-z0-9_]*)\s*:\s*(?<type>[^;=]+)",
            RegexOptions.Compiled | RegexOptions.CultureInvariant);

        private static readonly Regex WgslGroupAttrRegex = new(
            @"@group\s*\(\s*(?<val>\d+)\s*\)",
            RegexOptions.Compiled | RegexOptions.CultureInvariant);

        private static readonly Regex WgslBindingAttrRegex = new(
            @"@binding\s*\(\s*(?<val>\d+)\s*\)",
            RegexOptions.Compiled | RegexOptions.CultureInvariant);

        private static readonly Regex WgslEntryAttrBlockRegex = new(
            @"(?<attrs>(?:@[A-Za-z_][A-Za-z0-9_]*(?:\s*\([^)]*\))?\s*)+)fn\s+(?<name>[A-Za-z_][A-Za-z0-9_]*)\s*\(",
            RegexOptions.Compiled | RegexOptions.CultureInvariant);

        private static bool TryReadWgslEntrySignature(string source, int afterOpenParen, out string paramsText, out string retText)
        {
            paramsText = string.Empty;
            retText = string.Empty;

            int depth = 1;
            int closeParen = -1;
            for (int i = afterOpenParen; i < source.Length; i++)
            {
                char ch = source[i];
                if (ch == '(')
                {
                    depth++;
                }
                else if (ch == ')')
                {
                    depth--;
                    if (depth == 0)
                    {
                        closeParen = i;
                        break;
                    }
                }
            }

            if (closeParen < 0)
            {
                return false;
            }

            paramsText = source[afterOpenParen..closeParen];
            int pos = closeParen + 1;
            while (pos < source.Length && char.IsWhiteSpace(source[pos]))
            {
                pos++;
            }

            if (pos + 1 < source.Length && source[pos] == '-' && source[pos + 1] == '>')
            {
                int retStart = pos + 2;
                int bodyStart = source.IndexOfAny(['{', ';'], retStart);
                retText = (bodyStart >= 0 ? source[retStart..bodyStart] : source[retStart..]).Trim();
            }

            return true;
        }

        private static readonly Regex WgslWorkgroupAttrRegex = new(
            @"@workgroup_size\s*\(\s*(?<x>\d+)u?(?:\s*,\s*(?<y>\d+)u?)?(?:\s*,\s*(?<z>\d+)u?)?\s*\)",
            RegexOptions.Compiled | RegexOptions.CultureInvariant);

        private static readonly Regex WgslLocationOrBuiltinParamRegex = new(
            @"(?:@location\s*\(\s*(?<loc>\d+)\s*\)|@builtin\s*\(\s*(?<bi>[A-Za-z_][A-Za-z0-9_]*)\s*\))\s*(?:@interpolate\s*\([^)]*\)\s*)*(?<name>[A-Za-z_][A-Za-z0-9_]*)\s*:\s*(?<type>[^,)]+)",
            RegexOptions.Compiled | RegexOptions.CultureInvariant);

        private static readonly Regex WgslReturnAttrRegex = new(
            @"(?:@location\s*\(\s*(?<loc>\d+)\s*\)|@builtin\s*\(\s*(?<bi>[A-Za-z_][A-Za-z0-9_]*)\s*\))\s*(?<type>.+)",
            RegexOptions.Compiled | RegexOptions.CultureInvariant);

        private static string StripCComments(string source)
        {
            var sb = new StringBuilder(source.Length);
            int i = 0;
            while (i < source.Length)
            {
                char ch = source[i];
                if (ch == '/' && i + 1 < source.Length && source[i + 1] == '/')
                {
                    while (i < source.Length && source[i] != '\n')
                    {
                        i++;
                    }
                    continue;
                }
                if (ch == '/' && i + 1 < source.Length && source[i + 1] == '*')
                {
                    i += 2;
                    int depth = 1;
                    while (i < source.Length && depth > 0)
                    {
                        if (source[i] == '/' && i + 1 < source.Length && source[i + 1] == '*')
                        {
                            depth++;
                            i += 2;
                        }
                        else if (source[i] == '*' && i + 1 < source.Length && source[i + 1] == '/')
                        {
                            depth--;
                            i += 2;
                        }
                        else
                        {
                            if (source[i] == '\n') sb.Append('\n');
                            i++;
                        }
                    }
                    continue;
                }
                sb.Append(ch);
                i++;
            }
            return sb.ToString();
        }

        private static void ParseGlslLayoutAttrs(string attrs, out int binding, out int set, out int location, out uint lx, out uint ly, out uint lz, out bool hasLocalSize)
        {
            binding = -1;
            set = 0;
            location = -1;
            lx = ly = lz = 0;
            hasLocalSize = false;
            if (string.IsNullOrWhiteSpace(attrs))
            {
                return;
            }
            foreach (Match m in GlslIntAttrRegex.Matches(attrs))
            {
                if (!int.TryParse(m.Groups["val"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int val))
                {
                    continue;
                }
                switch (m.Groups["key"].Value)
                {
                    case "binding": binding = val; break;
                    case "set": set = val; break;
                    case "location": location = val; break;
                    case "local_size_x": lx = (uint)val; hasLocalSize = true; break;
                    case "local_size_y": ly = (uint)val; hasLocalSize = true; break;
                    case "local_size_z": lz = (uint)val; hasLocalSize = true; break;
                }
            }
        }

        private static ShaderPreviewTextureDimension MapGlslTextureDimension(string typeName, out bool isMultiSampled)
        {
            isMultiSampled = typeName.Contains("2DMS", StringComparison.Ordinal);
            if (typeName.Contains("CubeArray", StringComparison.Ordinal)) return ShaderPreviewTextureDimension.TextureCubeArray;
            if (typeName.Contains("Cube", StringComparison.Ordinal)) return ShaderPreviewTextureDimension.Cube;
            if (typeName.Contains("2DArray", StringComparison.Ordinal) || typeName.Contains("2DMSArray", StringComparison.Ordinal)) return ShaderPreviewTextureDimension.Texture2DArray;
            if (typeName.Contains("3D", StringComparison.Ordinal)) return ShaderPreviewTextureDimension.Texture3D;
            return ShaderPreviewTextureDimension.Texture2D;
        }

        private static bool TryParseGlslScalarOrMatrix(
            string typeName,
            string name,
            int arraySize,
            bool isRowMajor,
            ref int cursorOffset,
            out ShaderPreviewParameter param)
        {
            int elemType = 0; // float
            if (typeName.StartsWith("u", StringComparison.Ordinal)) elemType = 5;
            else if (typeName.StartsWith("i", StringComparison.Ordinal) || typeName == "int") elemType = 1;
            else if (typeName.StartsWith("b", StringComparison.Ordinal) || typeName == "bool") elemType = 2;

            bool isMatrix = typeName.Contains("mat", StringComparison.Ordinal);
            int rows = 1;
            int cols = 1;
            if (isMatrix)
            {
                int matPos = typeName.IndexOf("mat", StringComparison.Ordinal) + 3;
                string dims = typeName[matPos..];
                int xIdx = dims.IndexOf('x');
                if (xIdx > 0 && xIdx + 1 < dims.Length)
                {
                    cols = dims[0] - '0';
                    rows = dims[xIdx + 1] - '0';
                }
                else if (dims.Length == 1 && char.IsDigit(dims[0]))
                {
                    rows = cols = dims[0] - '0';
                }
            }
            else
            {
                int vecPos = typeName.IndexOf("vec", StringComparison.Ordinal);
                if (vecPos >= 0 && vecPos + 3 < typeName.Length && char.IsDigit(typeName[vecPos + 3]))
                {
                    cols = typeName[vecPos + 3] - '0';
                }
            }

            bool isDouble = typeName.StartsWith("double", StringComparison.Ordinal)
                || typeName.StartsWith("dvec", StringComparison.Ordinal)
                || typeName.StartsWith("dmat", StringComparison.Ordinal);
            int scalarBytes = isDouble ? 8 : 4;
            int align;
            int stride;
            int totalBytes;
            if (isMatrix)
            {
                int vecLen = isRowMajor ? cols : rows;
                int vecCount = isRowMajor ? rows : cols;
                int rawMajorBytes = Math.Max(1, vecLen) * scalarBytes;
                int majorStride = Math.Max(16, (rawMajorBytes + 15) & ~15);
                align = majorStride;
                cursorOffset = (cursorOffset + align - 1) & ~(align - 1);
                stride = Math.Max(1, vecCount) * majorStride;
                totalBytes = stride * arraySize;
            }
            else
            {
                int vecWidth = Math.Max(1, cols) * scalarBytes;
                int baseAlign = cols >= 3 ? 4 * scalarBytes : (cols == 2 ? 2 * scalarBytes : scalarBytes);
                align = arraySize > 1 ? Math.Max(16, baseAlign) : baseAlign;
                cursorOffset = (cursorOffset + align - 1) & ~(align - 1);
                stride = arraySize > 1 ? Math.Max(16, (vecWidth + 15) & ~15) : vecWidth;
                totalBytes = stride * arraySize;
            }
            param = new ShaderPreviewParameter(name, elemType, rows, cols, isMatrix, arraySize, cursorOffset)
            {
                IsRowMajor = isRowMajor,
                ElementStrideBytes = stride
            };
            cursorOffset += totalBytes;
            return true;
        }

        private static ReflectedShaderSource ReflectGlslSource(string rawSource)
        {
            string source = StripCComments(rawSource);
            var buffers = new List<ShaderPreviewBuffer>();
            var textures = new List<ShaderPreviewTextureBinding>();
            var structured = new List<ShaderPreviewStructuredBufferBinding>();
            var uavs = new List<ShaderPreviewUavBinding>();
            var inputs = new List<ShaderStageIoVariable>();
            var outputs = new List<ShaderStageIoVariable>();
            uint[] workgroupSize = [];

            foreach (Match lm in GlslLayoutAttrRegex.Matches(source))
            {
                ParseGlslLayoutAttrs(lm.Groups["attrs"].Value, out _, out _, out _, out uint lx, out uint ly, out uint lz, out bool hasLocal);
                if (hasLocal && workgroupSize.Length == 0)
                {
                    workgroupSize = [lx == 0 ? 1u : lx, ly == 0 ? 1u : ly, lz == 0 ? 1u : lz];
                }
            }

            var uniformBlockMatches = GlslUniformBlockRegex.Matches(source);
            var usedBufferSlots = new HashSet<int>();
            foreach (Match m in uniformBlockMatches)
            {
                ParseGlslLayoutAttrs(m.Groups["attrs"].Value, out int explicitBinding, out _, out _, out _, out _, out _, out _);
                if (explicitBinding >= 0)
                {
                    usedBufferSlots.Add(explicitBinding);
                }
            }

            int nextBufferSlot = 0;
            foreach (Match m in uniformBlockMatches)
            {
                string attrs = m.Groups["attrs"].Value;
                ParseGlslLayoutAttrs(attrs, out int binding, out int set, out _, out _, out _, out _, out _);
                bool defaultRowMajor = attrs.Contains("row_major", StringComparison.Ordinal);
                string blockName = m.Groups["name"].Value;
                string body = m.Groups["body"].Value;
                int cursor = 0;
                var members = new List<ShaderPreviewParameter>();
                foreach (Match mm in GlslBlockMemberRegex.Matches(body))
                {
                    string pack = mm.Groups["pack"].Value;
                    bool isRowMajor = pack.Length > 0 ? pack == "row_major" : defaultRowMajor;
                    int arr = 1;
                    if (mm.Groups["arr"].Success)
                    {
                        if (!int.TryParse(mm.Groups["arr"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsedArr))
                        {
                            continue;
                        }
                        arr = Math.Max(1, parsedArr);
                    }
                    TryParseGlslScalarOrMatrix(mm.Groups["type"].Value, mm.Groups["name"].Value, arr, isRowMajor, ref cursor, out var prm);
                    members.Add(prm);
                }
                int slot;
                if (binding >= 0)
                {
                    slot = binding;
                }
                else
                {
                    while (!usedBufferSlots.Add(nextBufferSlot))
                    {
                        nextBufferSlot++;
                    }
                    slot = nextBufferSlot++;
                }
                int size = (cursor + 15) & ~15;
                buffers.Add(new ShaderPreviewBuffer(blockName, slot, size, members.ToArray())
                {
                    DescriptorSet = set
                });
            }

            foreach (Match m in GlslStorageBlockRegex.Matches(source))
            {
                ParseGlslLayoutAttrs(m.Groups["attrs"].Value, out int binding, out int set, out _, out _, out _, out _, out _);
                bool isReadOnly = m.Groups["mods"].Value.Contains("readonly", StringComparison.Ordinal);
                string name = m.Groups["name"].Value;
                if (isReadOnly)
                {
                    structured.Add(new ShaderPreviewStructuredBufferBinding(name, Math.Max(0, binding)) { DescriptorSet = set });
                }
                else
                {
                    uavs.Add(new ShaderPreviewUavBinding(name, Math.Max(0, binding)) { DescriptorSet = set });
                }
            }

            var imageMatches = GlslImageDeclRegex.Matches(source);
            var usedImageSlots = new HashSet<(int Set, int Slot)>();
            foreach (Match m in imageMatches)
            {
                ParseGlslLayoutAttrs(m.Groups["attrs"].Value, out int binding, out int set, out _, out _, out _, out _, out _);
                if (binding >= 0)
                {
                    usedImageSlots.Add((set, binding));
                }
            }

            int nextImageSlot = 0;
            foreach (Match m in imageMatches)
            {
                ParseGlslLayoutAttrs(m.Groups["attrs"].Value, out int binding, out int set, out _, out _, out _, out _, out _);
                int slot;
                if (binding >= 0)
                {
                    slot = binding;
                }
                else
                {
                    while (!usedImageSlots.Add((set, nextImageSlot)))
                    {
                        nextImageSlot++;
                    }
                    slot = nextImageSlot++;
                }
                uavs.Add(new ShaderPreviewUavBinding(m.Groups["name"].Value, slot) { DescriptorSet = set });
            }

            var samplerMatches = GlslSamplerDeclRegex.Matches(source);
            var usedTexSlots = new HashSet<(int Set, int Slot)>();
            foreach (Match m in samplerMatches)
            {
                ParseGlslLayoutAttrs(m.Groups["attrs"].Value, out int binding, out int set, out _, out _, out _, out _, out _);
                if (binding >= 0)
                {
                    usedTexSlots.Add((set, binding));
                }
            }

            int nextTexSlot = 0;
            var seenTextures = new HashSet<string>(StringComparer.Ordinal);
            foreach (Match m in samplerMatches)
            {
                string name = m.Groups["name"].Value;
                if (!seenTextures.Add(name))
                {
                    continue;
                }
                ParseGlslLayoutAttrs(m.Groups["attrs"].Value, out int binding, out int set, out _, out _, out _, out _, out _);
                int slot;
                if (binding >= 0)
                {
                    slot = binding;
                }
                else
                {
                    while (!usedTexSlots.Add((set, nextTexSlot)))
                    {
                        nextTexSlot++;
                    }
                    slot = nextTexSlot++;
                }
                var dim = MapGlslTextureDimension(m.Groups["type"].Value, out bool isMs);
                textures.Add(new ShaderPreviewTextureBinding(name, slot, slot, dim)
                {
                    IsMultiSampled = isMs,
                    DescriptorSet = set
                });
            }

            int globalsCursor = 0;
            var globalParams = new List<ShaderPreviewParameter>();
            foreach (Match m in GlslBareUniformRegex.Matches(source))
            {
                string typeName = m.Groups["type"].Value;
                string name = m.Groups["name"].Value;
                int arr = 1;
                if (m.Groups["arr"].Success)
                {
                    if (!int.TryParse(m.Groups["arr"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsedArr))
                    {
                        continue;
                    }
                    arr = Math.Max(1, parsedArr);
                }
                TryParseGlslScalarOrMatrix(typeName, name, arr, isRowMajor: false, ref globalsCursor, out var prm);
                globalParams.Add(prm);
            }
            if (globalParams.Count > 0)
            {
                buffers.Add(new ShaderPreviewBuffer("$Globals", -1, (globalsCursor + 15) & ~15, globalParams.ToArray()));
            }

            foreach (Match m in GlslStageIoRegex.Matches(source))
            {
                string dir = m.Groups["dir"].Value;
                string type = m.Groups["type"].Value;
                string name = m.Groups["name"].Value;
                if (type is "uniform" or "buffer" or "struct" or "shared")
                {
                    continue;
                }
                ParseGlslLayoutAttrs(m.Groups["attrs"].Value, out _, out _, out int loc, out _, out _, out _, out _);
                var io = new ShaderStageIoVariable(name, type, loc);
                if (dir == "in")
                {
                    inputs.Add(io);
                }
                else
                {
                    outputs.Add(io);
                }
            }

            return new ReflectedShaderSource(
                buffers.ToArray(),
                textures.ToArray(),
                structured.ToArray(),
                [],
                uavs.ToArray(),
                inputs.ToArray(),
                outputs.ToArray(),
                workgroupSize);
        }

        private static ReflectedWgslSource ReflectWgslSource(string rawSource)
        {
            string source = StripCComments(rawSource);
            var buffers = new List<ShaderPreviewBuffer>();
            var textures = new List<ShaderPreviewTextureBinding>();
            var structured = new List<ShaderPreviewStructuredBufferBinding>();
            var samplers = new List<ShaderPreviewSamplerBinding>();
            var uavs = new List<ShaderPreviewUavBinding>();
            var defaultWorkgroupSize = Array.Empty<uint>();
            var entryPoints = new List<ReflectedWgslEntryPoint>();

            foreach (Match m in WgslVarRegex.Matches(source))
            {
                string attrs = m.Groups["attrs"].Value;
                var groupMatch = WgslGroupAttrRegex.Match(attrs);
                var bindingMatch = WgslBindingAttrRegex.Match(attrs);
                if (!groupMatch.Success || !bindingMatch.Success)
                {
                    continue;
                }

                if (!int.TryParse(groupMatch.Groups["val"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int group)
                    || !int.TryParse(bindingMatch.Groups["val"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int binding))
                {
                    continue;
                }
                string addrSpace = m.Groups["addr"].Value.Trim();
                string name = m.Groups["name"].Value.Trim();
                string typeDecl = m.Groups["type"].Value.Trim();

                if (addrSpace.StartsWith("uniform", StringComparison.Ordinal))
                {
                    buffers.Add(new ShaderPreviewBuffer(name, binding, 0, []) { DescriptorSet = group });
                }
                else if (addrSpace.StartsWith("storage", StringComparison.Ordinal))
                {
                    if (addrSpace.Contains("read_write", StringComparison.Ordinal))
                    {
                        uavs.Add(new ShaderPreviewUavBinding(name, binding) { DescriptorSet = group });
                    }
                    else
                    {
                        structured.Add(new ShaderPreviewStructuredBufferBinding(name, binding) { DescriptorSet = group });
                    }
                }
                else if (typeDecl.StartsWith("texture_storage_", StringComparison.Ordinal))
                {
                    uavs.Add(new ShaderPreviewUavBinding(name, binding) { DescriptorSet = group });
                }
                else if (typeDecl.StartsWith("texture_", StringComparison.Ordinal))
                {
                    bool isMs = typeDecl.Contains("multisampled", StringComparison.Ordinal);
                    var dim = typeDecl.Contains("cube_array", StringComparison.Ordinal) ? ShaderPreviewTextureDimension.TextureCubeArray
                        : typeDecl.Contains("cube", StringComparison.Ordinal) ? ShaderPreviewTextureDimension.Cube
                        : typeDecl.Contains("2d_array", StringComparison.Ordinal) ? ShaderPreviewTextureDimension.Texture2DArray
                        : typeDecl.Contains("3d", StringComparison.Ordinal) ? ShaderPreviewTextureDimension.Texture3D
                        : ShaderPreviewTextureDimension.Texture2D;
                    textures.Add(new ShaderPreviewTextureBinding(name, binding, -1, dim)
                    {
                        IsMultiSampled = isMs,
                        DescriptorSet = group
                    });
                }
                else if (typeDecl.StartsWith("sampler", StringComparison.Ordinal))
                {
                    bool isCompare = typeDecl.Contains("comparison", StringComparison.Ordinal);
                    samplers.Add(new ShaderPreviewSamplerBinding(binding, Filter: 1, Wrap: 1) { Comparison = isCompare });
                }
            }

            foreach (Match m in WgslEntryAttrBlockRegex.Matches(source))
            {
                string attrs = m.Groups["attrs"].Value;
                ShaderStageKind? stage = null;
                if (attrs.Contains("@compute", StringComparison.Ordinal)) stage = ShaderStageKind.Compute;
                else if (attrs.Contains("@vertex", StringComparison.Ordinal)) stage = ShaderStageKind.Vertex;
                else if (attrs.Contains("@fragment", StringComparison.Ordinal)) stage = ShaderStageKind.Fragment;
                if (!stage.HasValue)
                {
                    continue;
                }

                uint[] wgSize = [];
                var wgMatch = WgslWorkgroupAttrRegex.Match(attrs);
                if (wgMatch.Success && uint.TryParse(wgMatch.Groups["x"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out uint x))
                {
                    uint y = 1u;
                    uint z = 1u;
                    if ((!wgMatch.Groups["y"].Success || uint.TryParse(wgMatch.Groups["y"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out y))
                        && (!wgMatch.Groups["z"].Success || uint.TryParse(wgMatch.Groups["z"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out z)))
                    {
                        wgSize = [x, y, z];
                        if (defaultWorkgroupSize.Length == 0)
                        {
                            defaultWorkgroupSize = wgSize;
                        }
                    }
                }

                if (!TryReadWgslEntrySignature(source, m.Index + m.Length, out string paramsText, out string retText))
                {
                    continue;
                }

                var epInputs = new List<ShaderStageIoVariable>();
                foreach (Match pm in WgslLocationOrBuiltinParamRegex.Matches(paramsText))
                {
                    int loc = -1;
                    if (pm.Groups["loc"].Success && !int.TryParse(pm.Groups["loc"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out loc))
                    {
                        loc = -1;
                    }
                    string bi = pm.Groups["bi"].Value;
                    epInputs.Add(new ShaderStageIoVariable(pm.Groups["name"].Value.Trim(), pm.Groups["type"].Value.Trim(), loc, bi));
                }

                var epOutputs = new List<ShaderStageIoVariable>();
                if (retText.Length > 0)
                {
                    var rm = WgslReturnAttrRegex.Match(retText);
                    if (rm.Success)
                    {
                        int loc = -1;
                        if (rm.Groups["loc"].Success && !int.TryParse(rm.Groups["loc"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out loc))
                        {
                            loc = -1;
                        }
                        string bi = rm.Groups["bi"].Value;
                        epOutputs.Add(new ShaderStageIoVariable("return", rm.Groups["type"].Value.Trim(), loc, bi));
                    }
                    else
                    {
                        epOutputs.Add(new ShaderStageIoVariable("return", retText));
                    }
                }

                entryPoints.Add(new ReflectedWgslEntryPoint(stage.Value, m.Groups["name"].Value, wgSize, epInputs.ToArray(), epOutputs.ToArray()));
            }

            return new ReflectedWgslSource(
                buffers.ToArray(),
                textures.ToArray(),
                structured.ToArray(),
                samplers.ToArray(),
                uavs.ToArray(),
                [],
                [],
                defaultWorkgroupSize,
                entryPoints);
        }

        public static ExtractedShaderStageIr? ExtractMetalStage(
            byte[] programCode,
            ShaderGpuProgramType gpuType,
            IReadOnlyList<string> keywords,
            int hardwareTier = 0)
        {
            ArgumentNullException.ThrowIfNull(programCode);
            if (programCode.Length < 4)
            {
                return null;
            }

            ShaderStageKind stageKind = gpuType switch
            {
                ShaderGpuProgramType.MetalVS => ShaderStageKind.Vertex,
                ShaderGpuProgramType.MetalFS => ShaderStageKind.Fragment,
                _ => ShaderStageKind.Vertex
            };

            int offset = 0;
            string entryPoint = "main0";

            uint fourCc = BinaryPrimitives.ReadUInt32LittleEndian(programCode.AsSpan(0, 4));
            if (fourCc == MetalHeaderFourCc && programCode.Length >= 8)
            {
                int targetOffset = BinaryPrimitives.ReadInt32LittleEndian(programCode.AsSpan(4, 4));
                if (targetOffset >= 8 && targetOffset < programCode.Length)
                {
                    offset = targetOffset;
                }
            }
            else if (IsMetalAirHeader(programCode))
            {
                return new ExtractedShaderStageIr(
                    stageKind,
                    ShaderIrFormat.MetalAir,
                    programCode.ToArray(),
                    entryPoint,
                    gpuType,
                    keywords,
                    hardwareTier);
            }

            // Unity Metal blobs store a null-terminated entry point name before MSL source or AIR/metallib bytes.
            if (offset < programCode.Length && !IsMetalAirHeader(programCode.AsSpan(offset)))
            {
                int nullIdx = Array.IndexOf(programCode, (byte)0, offset, Math.Min(256, programCode.Length - offset));
                if (nullIdx > offset && IsAsciiIdentifier(programCode.AsSpan(offset, nullIdx - offset)))
                {
                    entryPoint = Encoding.ASCII.GetString(programCode, offset, nullIdx - offset);
                    offset = nullIdx + 1;
                }
            }

            if (offset >= programCode.Length)
            {
                return null;
            }

            ReadOnlySpan<byte> payload = programCode.AsSpan(offset);
            if (IsMetalAirHeader(payload))
            {
                return new ExtractedShaderStageIr(
                    stageKind,
                    ShaderIrFormat.MetalAir,
                    payload.ToArray(),
                    entryPoint,
                    gpuType,
                    keywords,
                    hardwareTier);
            }

            string source = Utf8NoBom.GetString(payload).TrimEnd('\0');
            return new ExtractedShaderStageIr(
                stageKind,
                ShaderIrFormat.MetalSource,
                Utf8NoBom.GetBytes(source),
                entryPoint,
                gpuType,
                keywords,
                hardwareTier)
            {
                SourceText = source
            };
        }

        private static bool IsMetalAirHeader(ReadOnlySpan<byte> bytes)
        {
            if (bytes.Length < 4)
            {
                return false;
            }
            uint magic = BinaryPrimitives.ReadUInt32LittleEndian(bytes[0..4]);
            return magic is MetalLibMagic or LlvmBitcodeMagic or LlvmBitcodeWrapperMagic;
        }

        private static bool IsAsciiIdentifier(ReadOnlySpan<byte> bytes)
        {
            if (bytes.Length == 0)
            {
                return false;
            }
            for (int i = 0; i < bytes.Length; i++)
            {
                byte b = bytes[i];
                bool valid = (b >= (byte)'a' && b <= (byte)'z')
                    || (b >= (byte)'A' && b <= (byte)'Z')
                    || (b >= (byte)'0' && b <= (byte)'9')
                    || b == (byte)'_';
                if (!valid)
                {
                    return false;
                }
            }
            return true;
        }

        private static List<(ShaderStageKind Stage, string Source)> SplitGlslConditionalStages(string fullSource)
        {
            var results = new List<(ShaderStageKind Stage, string Source)>();
            ShaderStageKind? currentStage = null;
            int depth = 0;
            StringBuilder? currentBuilder = null;

            using var sr = new StringReader(fullSource);
            string? line;
            while ((line = sr.ReadLine()) != null)
            {
                string trimmed = line.Trim();
                if (currentStage == null)
                {
                    if (TryMatchStageDirective(trimmed, out var matchedStage))
                    {
                        currentStage = matchedStage;
                        depth = 1;
                        currentBuilder = new StringBuilder();
                        continue;
                    }
                }
                else
                {
                    if (trimmed.StartsWith("#if", StringComparison.Ordinal))
                    {
                        depth++;
                        currentBuilder!.AppendLine(line);
                    }
                    else if (trimmed.StartsWith("#endif", StringComparison.Ordinal))
                    {
                        depth--;
                        if (depth == 0)
                        {
                            string block = currentBuilder!.ToString().Trim();
                            if (block.Length > 0)
                            {
                                results.Add((currentStage.Value, block));
                            }
                            currentStage = null;
                            currentBuilder = null;
                        }
                        else
                        {
                            currentBuilder!.AppendLine(line);
                        }
                    }
                    else
                    {
                        currentBuilder!.AppendLine(line);
                    }
                }
            }

            if (currentStage != null && currentBuilder != null)
            {
                string block = currentBuilder.ToString().Trim();
                if (block.Length > 0)
                {
                    results.Add((currentStage.Value, block));
                }
            }

            return results;
        }

        private static bool TryMatchStageDirective(string trimmedLine, out ShaderStageKind stage)
        {
            stage = default;
            if (!trimmedLine.StartsWith("#if", StringComparison.Ordinal))
            {
                return false;
            }

            if (trimmedLine is "#ifdef VERTEX" or "#if defined(VERTEX)")
            {
                stage = ShaderStageKind.Vertex;
                return true;
            }
            if (trimmedLine is "#ifdef FRAGMENT" or "#if defined(FRAGMENT)")
            {
                stage = ShaderStageKind.Fragment;
                return true;
            }
            if (trimmedLine is "#ifdef GEOMETRY" or "#if defined(GEOMETRY)")
            {
                stage = ShaderStageKind.Geometry;
                return true;
            }
            if (trimmedLine is "#ifdef HULL" or "#if defined(HULL)")
            {
                stage = ShaderStageKind.Hull;
                return true;
            }
            if (trimmedLine is "#ifdef DOMAIN" or "#if defined(DOMAIN)")
            {
                stage = ShaderStageKind.Domain;
                return true;
            }
            return false;
        }

        private sealed record BlobTable(Lazy<byte[]>[] Segments, int EntryCount, int EntrySize, int TableEnd);

        internal sealed record StageCandidate(
            uint BlobIndex,
            uint? ParameterBlobIndex,
            ShaderGpuProgramType GpuProgramType,
            int HardwareTier,
            string[] Keywords,
            SerializedProgramParameters? CommonParameters,
            SerializedSubProgram? LegacySubProgram,
            int LegacyVariantIndex = -1,
            long ShaderRequirements = 0,
            string[]? LocalKeywords = null,
            string[]? GlobalKeywords = null);

        internal sealed class StageCandidateIndex
        {
            private readonly HashSet<string> _universe;
            private readonly Dictionary<string, List<StageCandidate>> _byKey;

            private StageCandidateIndex(HashSet<string> universe, Dictionary<string, List<StageCandidate>> byKey)
            {
                _universe = universe;
                _byKey = byKey;
            }

            public static StageCandidateIndex? Build(List<StageCandidate> candidates)
            {
                if (candidates.Count == 0)
                {
                    return null;
                }

                var universe = new HashSet<string>(StringComparer.Ordinal);
                var byKey = new Dictionary<string, List<StageCandidate>>(candidates.Count, StringComparer.Ordinal);
                for (int i = 0; i < candidates.Count; i++)
                {
                    var candidate = candidates[i];
                    var kws = candidate.Keywords;
                    for (int k = 0; k < kws.Length; k++)
                    {
                        universe.Add(kws[k]);
                    }
                    string key = SerializedShaderPreview.BuildCanonicalKeywordsKey(kws, out _);
                    if (!byKey.TryGetValue(key, out var bucket))
                    {
                        bucket = new List<StageCandidate>(1);
                        byKey.Add(key, bucket);
                    }
                    bucket.Add(candidate);
                }

                return new StageCandidateIndex(universe, byKey);
            }

            public StageCandidate? Match(string[] enabledKeywords, int preferredTier)
            {
                List<string>? filtered = null;
                for (int i = 0; i < enabledKeywords.Length; i++)
                {
                    string kw = enabledKeywords[i];
                    if (_universe.Contains(kw))
                    {
                        (filtered ??= new List<string>(4)).Add(kw);
                    }
                }

                string key = SerializedShaderPreview.BuildCanonicalKeywordsKey(filtered);
                if (!_byKey.TryGetValue(key, out var bucket))
                {
                    return null;
                }

                StageCandidate? best = null;
                for (int i = 0; i < bucket.Count; i++)
                {
                    var candidate = bucket[i];
                    if (candidate.HardwareTier == preferredTier)
                    {
                        return candidate;
                    }
                    if (best == null || candidate.HardwareTier > best.HardwareTier)
                    {
                        best = candidate;
                    }
                }
                return best;
            }
        }

        private static IReadOnlyList<ExtractedMultiIrProgram> ExtractSerialized(
            Shader shader,
            ShaderCompilerPlatform? preferredPlatform,
            int? subShaderIndex,
            int? passIndex)
        {
            var form = shader.m_ParsedForm!;
            if (shader.platforms.Length == 0 || shader.compressedBlob == null)
            {
                return [];
            }

            var targetPlatform = preferredPlatform ?? shader.platforms[0];
            int platformIndex = Array.IndexOf(shader.platforms, targetPlatform);
            if (platformIndex < 0)
            {
                return [];
            }

            var effectiveVersion = ShaderConverter.ResolveEffectiveShaderVersion(shader);
            if (!TryReadBlobTable(shader, platformIndex, effectiveVersion, out var table))
            {
                return [];
            }

            bool decodeVulkanBindings = targetPlatform == ShaderCompilerPlatform.Vulkan;
            var results = new List<ExtractedMultiIrProgram>();

            for (int ssIdx = 0; ssIdx < form.m_SubShaders.Length; ssIdx++)
            {
                if (subShaderIndex.HasValue && ssIdx != subShaderIndex.Value)
                {
                    continue;
                }

                var subShader = form.m_SubShaders[ssIdx];
                for (int pIdx = 0; pIdx < subShader.m_Passes.Length; pIdx++)
                {
                    if (passIndex.HasValue && pIdx != passIndex.Value)
                    {
                        continue;
                    }

                    var pass = subShader.m_Passes[pIdx];
                    if (pass.m_Type != PassType.Normal)
                    {
                        continue;
                    }

                    var tags = (pass.m_State.m_Tags.tags.Length != 0 ? pass.m_State.m_Tags : pass.m_Tags)
                        .tags.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.OrdinalIgnoreCase);
                    string lightMode = tags.GetValueOrDefault("LightMode", "Always");
                    string passName = pass.m_State.m_Name;
                    var names = pass.m_NameIndices.ToDictionary(pair => pair.Value, pair => pair.Key);

                    var vsCandidates = CollectCandidates(pass.progVertex, form, names, targetPlatform);
                    var fsCandidates = CollectCandidates(pass.progFragment, form, names, targetPlatform);
                    var gsCandidates = CollectCandidates(pass.progGeometry, form, names, targetPlatform);
                    var hsCandidates = CollectCandidates(pass.progHull, form, names, targetPlatform);
                    var dsCandidates = CollectCandidates(pass.progDomain, form, names, targetPlatform);

                    bool combinedProgramPlatform = targetPlatform is ShaderCompilerPlatform.Vulkan
                        or ShaderCompilerPlatform.GLES3Plus or ShaderCompilerPlatform.GLES20
                        or ShaderCompilerPlatform.OpenGLCore or ShaderCompilerPlatform.GL
                        or ShaderCompilerPlatform.WebGPU;

                    if (combinedProgramPlatform && vsCandidates.Count > 0 && fsCandidates.Count == 0)
                    {
                        foreach (var candidate in vsCandidates)
                        {
                            var stages = ExtractStagesFromBlob(
                                table, effectiveVersion, candidate, names, targetPlatform,
                                ShaderStageKind.Vertex, decodeVulkanBindings);
                            if (stages.Count == 0)
                            {
                                continue;
                            }
                            results.Add(new ExtractedMultiIrProgram(
                                form.m_Name,
                                ssIdx,
                                pIdx,
                                passName,
                                lightMode,
                                targetPlatform,
                                candidate.Keywords,
                                stages));
                        }
                        continue;
                    }

                    // Per-stage platform (D3D11, D3D12, Metal, or split GL/Vulkan): pair VS with matching FS/GS/HS/DS.
                    var fsIndex = StageCandidateIndex.Build(fsCandidates);
                    var gsIndex = StageCandidateIndex.Build(gsCandidates);
                    var hsIndex = StageCandidateIndex.Build(hsCandidates);
                    var dsIndex = StageCandidateIndex.Build(dsCandidates);

                    foreach (var vs in vsCandidates)
                    {
                        var stages = new List<ExtractedShaderStageIr>(2);
                        stages.AddRange(ExtractStagesFromBlob(
                            table, effectiveVersion, vs, names, targetPlatform,
                            ShaderStageKind.Vertex, decodeVulkanBindings));

                        var matchedFs = fsIndex?.Match(vs.Keywords, vs.HardwareTier);
                        if (matchedFs != null)
                        {
                            stages.AddRange(ExtractStagesFromBlob(
                                table, effectiveVersion, matchedFs, names, targetPlatform,
                                ShaderStageKind.Fragment, decodeVulkanBindings));
                        }

                        var matchedGs = gsIndex?.Match(vs.Keywords, vs.HardwareTier);
                        if (matchedGs != null)
                        {
                            stages.AddRange(ExtractStagesFromBlob(
                                table, effectiveVersion, matchedGs, names, targetPlatform,
                                ShaderStageKind.Geometry, decodeVulkanBindings));
                        }

                        var matchedHs = hsIndex?.Match(vs.Keywords, vs.HardwareTier);
                        if (matchedHs != null)
                        {
                            stages.AddRange(ExtractStagesFromBlob(
                                table, effectiveVersion, matchedHs, names, targetPlatform,
                                ShaderStageKind.Hull, decodeVulkanBindings));
                        }

                        var matchedDs = dsIndex?.Match(vs.Keywords, vs.HardwareTier);
                        if (matchedDs != null)
                        {
                            stages.AddRange(ExtractStagesFromBlob(
                                table, effectiveVersion, matchedDs, names, targetPlatform,
                                ShaderStageKind.Domain, decodeVulkanBindings));
                        }

                        if (stages.Count == 0)
                        {
                            continue;
                        }

                        var combinedKeywords = stages.SelectMany(s => s.Keywords)
                            .Distinct(StringComparer.Ordinal)
                            .Order(StringComparer.Ordinal)
                            .ToArray();

                        results.Add(new ExtractedMultiIrProgram(
                            form.m_Name,
                            ssIdx,
                            pIdx,
                            passName,
                            lightMode,
                            targetPlatform,
                            combinedKeywords,
                            stages));
                    }
                }
            }

            return results;
        }

        internal static List<StageCandidate> CollectCandidates(
            SerializedProgram? program,
            SerializedShader form,
            IReadOnlyDictionary<int, string> passNames,
            ShaderCompilerPlatform platform)
        {
            var list = new List<StageCandidate>();
            if (program == null)
            {
                return list;
            }

            string ResolveKw(ushort idx)
            {
                if (form.m_KeywordNames.Length > 0 && idx < form.m_KeywordNames.Length)
                {
                    return form.m_KeywordNames[idx];
                }
                return passNames.TryGetValue(idx, out var name) ? name : $"kw_{idx}";
            }

            bool hasPlayer = false;
            if (program.m_PlayerSubPrograms != null)
            {
                for (int t = 0; t < program.m_PlayerSubPrograms.Length; t++)
                {
                    if (program.m_PlayerSubPrograms[t] is { Length: > 0 })
                    {
                        hasPlayer = true;
                        break;
                    }
                }
            }

            if (hasPlayer)
            {
                for (int tier = 0; tier < program.m_PlayerSubPrograms!.Length; tier++)
                {
                    var subs = program.m_PlayerSubPrograms[tier];
                    if (subs == null)
                    {
                        continue;
                    }
                    var paramTier = program.m_ParameterBlobIndices != null && tier < program.m_ParameterBlobIndices.Length
                        ? program.m_ParameterBlobIndices[tier]
                        : Array.Empty<uint>();
                    for (int i = 0; i < subs.Length; i++)
                    {
                        var sub = subs[i];
                        if (sub == null || !ShaderConverter.CheckGpuProgramUsable(platform, sub.m_GpuProgramType))
                        {
                            continue;
                        }
                        var kwIndices = sub.m_KeywordIndices;
                        string[] keywords;
                        if (kwIndices.Length == 0)
                        {
                            keywords = [];
                        }
                        else
                        {
                            keywords = new string[kwIndices.Length];
                            for (int k = 0; k < kwIndices.Length; k++)
                            {
                                keywords[k] = ResolveKw(kwIndices[k]);
                            }
                        }
                        uint? paramIdx = paramTier != null && i < paramTier.Length ? paramTier[i] : null;
                        list.Add(new StageCandidate(
                            sub.m_BlobIndex, paramIdx, sub.m_GpuProgramType, tier, keywords,
                            program.m_CommonParameters, null,
                            LegacyVariantIndex: -1,
                            ShaderRequirements: sub.m_ShaderRequirements));
                    }
                }
            }
            else if (program.m_SubPrograms != null)
            {
                int legacyVariantIndex = 0;
                for (int i = 0; i < program.m_SubPrograms.Length; i++)
                {
                    var sub = program.m_SubPrograms[i];
                    if (sub == null || !ShaderConverter.CheckGpuProgramUsable(platform, sub.m_GpuProgramType))
                    {
                        continue;
                    }
                    var kwIndices = sub.m_KeywordIndices;
                    string[] keywords;
                    if (kwIndices.Length == 0)
                    {
                        keywords = [];
                    }
                    else
                    {
                        keywords = new string[kwIndices.Length];
                        for (int k = 0; k < kwIndices.Length; k++)
                        {
                            keywords[k] = ResolveKw(kwIndices[k]);
                        }
                    }
                    string[]? localKws = sub.m_LocalKeywordIndices is { Length: > 0 }
                        ? sub.m_LocalKeywordIndices.Select(ResolveKw).ToArray()
                        : null;
                    string[]? globalKws = sub.m_GlobalKeywordIndices is { Length: > 0 }
                        ? sub.m_GlobalKeywordIndices.Select(ResolveKw).ToArray()
                        : null;
                    list.Add(new StageCandidate(
                        sub.m_BlobIndex, null, sub.m_GpuProgramType, sub.m_ShaderHardwareTier, keywords,
                        program.m_CommonParameters, sub, legacyVariantIndex++,
                        ShaderRequirements: sub.m_ShaderRequirements,
                        LocalKeywords: localKws,
                        GlobalKeywords: globalKws));
                }
            }

            return list;
        }

        private static List<ExtractedShaderStageIr> ExtractStagesFromBlob(
            BlobTable table,
            int[] version,
            StageCandidate candidate,
            IReadOnlyDictionary<int, string> passNames,
            ShaderCompilerPlatform platform,
            ShaderStageKind expectedStage,
            bool decodeVulkanBindings)
        {
            if (!TryOpenEntry(table, version, candidate.BlobIndex, out var reader))
            {
                return [];
            }

            using (reader)
            {
                return ExtractStagesFromReader(
                    reader,
                    paramIdx =>
                    {
                        if (!TryOpenEntry(table, version, paramIdx, out var paramReader))
                        {
                            return SerializedShaderPreview.EmbeddedBindings.Empty;
                        }
                        using (paramReader)
                        {
                            try
                            {
                                return SerializedShaderPreview.ReadPlayerBindings(paramReader, decodeVulkanBindings);
                            }
                            catch
                            {
                                return SerializedShaderPreview.EmbeddedBindings.Empty;
                            }
                        }
                    },
                    candidate,
                    passNames,
                    platform,
                    expectedStage,
                    decodeVulkanBindings,
                    strict: false);
            }
        }

        internal static List<ExtractedShaderStageIr> ExtractStagesFromReader(
            BinaryReader reader,
            Func<uint, SerializedShaderPreview.EmbeddedBindings> readPlayerBindings,
            StageCandidate candidate,
            IReadOnlyDictionary<int, string> passNames,
            ShaderCompilerPlatform platform,
            ShaderStageKind expectedStage,
            bool decodeVulkanBindings,
            bool strict)
        {
            Dictionary<int, int>? vertexChannels = null;
            ShaderSubProgram subProgram;
            SerializedShaderPreview.EmbeddedBindings embedded = SerializedShaderPreview.EmbeddedBindings.Empty;

            if (strict)
            {
                subProgram = new ShaderSubProgram(reader);
            }
            else
            {
                try
                {
                    subProgram = new ShaderSubProgram(reader);
                }
                catch
                {
                    return [];
                }
            }

            if (decodeVulkanBindings && expectedStage == ShaderStageKind.Vertex)
            {
                if (candidate.ParameterBlobIndex.HasValue && reader.BaseStream.Position < reader.BaseStream.Length)
                {
                    uint mask = reader.ReadUInt32();
                    uint count = reader.ReadUInt32();
                    if (count > 32) throw new InvalidDataException("Invalid Vulkan vertex channel count.");
                    for (int c = 0; c < count; c++)
                    {
                        int source = reader.ReadInt32(), target = reader.ReadInt32();
                        if ((uint)source >= 32 || (mask & (1u << source)) == 0 || target is < 13 or > 28)
                            throw new InvalidDataException($"Invalid Vulkan vertex channel {source} -> {target}.");
                        (vertexChannels ??= new()).Add(target - 13, source);
                    }
                }
                else if (candidate.LegacySubProgram?.m_Channels?.m_Channels is { } channels)
                {
                    foreach (var channel in channels)
                    {
                        if (channel.target is < 13 or > 28 || channel.source < 0)
                            throw new InvalidDataException("Invalid serialized Vulkan vertex channel.");
                        (vertexChannels ??= new()).Add(channel.target - 13, channel.source);
                    }
                }
            }

            if (candidate.ParameterBlobIndex is uint paramIdx)
            {
                embedded = readPlayerBindings(paramIdx);
            }
            else if (subProgram.m_ProgramCode.Length > 0 && subProgram.m_ProgramCode[0] == 2 &&
                     reader.BaseStream.Position < reader.BaseStream.Length)
            {
                if (strict)
                {
                    embedded = SerializedShaderPreview.ReadEmbeddedBindings(reader, decodeVulkanBindings);
                }
                else
                {
                    try
                    {
                        embedded = SerializedShaderPreview.ReadEmbeddedBindings(reader, decodeVulkanBindings);
                    }
                    catch
                    {
                        embedded = SerializedShaderPreview.EmbeddedBindings.Empty;
                    }
                }
            }

            var extracted = new List<ExtractedShaderStageIr>();
            switch (platform)
            {
                case ShaderCompilerPlatform.Vulkan:
                    extracted.AddRange(ExtractVulkanSpirVStagesCore(subProgram.m_ProgramCode, candidate.Keywords, candidate.HardwareTier, strict));
                    break;
                case ShaderCompilerPlatform.D3D11:
                case ShaderCompilerPlatform.D3D12:
                    if (TryExtractDxContainer(subProgram.m_ProgramCode, out var dxBytes, out var dxFormat, subProgram.Version))
                    {
                        extracted.Add(new ExtractedShaderStageIr(
                            MapDxStage(subProgram.m_ProgramType, expectedStage),
                            dxFormat,
                            dxBytes.ToArray(),
                            "main",
                            subProgram.m_ProgramType,
                            candidate.Keywords,
                            candidate.HardwareTier));
                    }
                    break;
                case ShaderCompilerPlatform.OpenGLCore:
                case ShaderCompilerPlatform.GLES3Plus:
                case ShaderCompilerPlatform.GLES20:
                case ShaderCompilerPlatform.GL:
                    extracted.AddRange(ExtractGlslStages(subProgram.m_ProgramCode, subProgram.m_ProgramType, candidate.Keywords, candidate.HardwareTier, expectedStage));
                    break;
                case ShaderCompilerPlatform.Metal:
                    if (ExtractMetalStage(subProgram.m_ProgramCode, subProgram.m_ProgramType, candidate.Keywords, candidate.HardwareTier) is { } metalStage)
                    {
                        extracted.Add(metalStage);
                    }
                    break;
                case ShaderCompilerPlatform.WebGPU:
                    extracted.AddRange(ExtractWgslStages(subProgram.m_ProgramCode, candidate.Keywords, candidate.HardwareTier, expectedStage));
                    break;
            }

            if (extracted.Count == 0)
            {
                return extracted;
            }

            for (int i = 0; i < extracted.Count; i++)
            {
                var stage = extracted[i];
                if (stage.Stage == ShaderStageKind.Vertex && vertexChannels != null)
                    stage = stage with { VertexChannels = vertexChannels };
                if (candidate.ShaderRequirements != 0 && stage.ShaderRequirements == 0)
                    stage = stage with { ShaderRequirements = candidate.ShaderRequirements };
                if (candidate.LocalKeywords is { Length: > 0 } && stage.LocalKeywords.Length == 0)
                    stage = stage with { LocalKeywords = candidate.LocalKeywords };
                if (candidate.GlobalKeywords is { Length: > 0 } && stage.GlobalKeywords.Length == 0)
                    stage = stage with { GlobalKeywords = candidate.GlobalKeywords };
                extracted[i] = AttachReflectionBindings(stage, candidate, passNames, embedded, decodeVulkanBindings, strict);
            }

            return extracted;
        }

        private static ExtractedShaderStageIr AttachReflectionBindings(
            ExtractedShaderStageIr stage,
            StageCandidate candidate,
            IReadOnlyDictionary<int, string> passNames,
            SerializedShaderPreview.EmbeddedBindings embedded,
            bool decodeVulkanBindings,
            bool strict)
        {
            string NameOf(int id) => passNames.TryGetValue(id, out var n) ? n : $"param_{id}";
            var sub = candidate.LegacySubProgram;
            var specific = sub?.m_Parameters;
            var common = candidate.CommonParameters;

            IEnumerable<T> Params<T>(T[]? legacy, Func<SerializedProgramParameters, T[]> select) =>
                common == null ? (legacy ?? []) : specific == null ? select(common) : select(common).Concat(select(specific));

            bool MatchesStage(byte stageMask)
            {
                if (!decodeVulkanBindings || stageMask == 0)
                {
                    return true;
                }
                return stage.Stage switch
                {
                    ShaderStageKind.Vertex => (stageMask & 0x04) != 0,
                    ShaderStageKind.Fragment => (stageMask & 0x08) != 0,
                    ShaderStageKind.Geometry => (stageMask & 0x10) != 0,
                    ShaderStageKind.Hull => (stageMask & 0x20) != 0,
                    ShaderStageKind.Domain => (stageMask & 0x40) != 0,
                    ShaderStageKind.Compute => (stageMask & 0x80) != 0,
                    _ => true
                };
            }

            var layoutByName = Params(sub?.m_ConstantBuffers, p => p.m_ConstantBuffers)
                .Select(cb => SerializedShaderPreview.ReadConstantBufferLayout(cb, NameOf))
                .Concat(embedded.Layouts)
                .GroupBy(l => l.Name, StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => g.ToArray(), StringComparer.Ordinal);

            var buffers = new List<ShaderPreviewBuffer>();
            var cbBindings = Params(sub?.m_ConstantBufferBindings, p => p.m_ConstantBufferBindings)
                .Select(b =>
                {
                    SerializedShaderPreview.DecodeSlot(b.m_Index, decodeVulkanBindings, out int slot, out int descSet, out byte mask);
                    return new SerializedShaderPreview.EmbeddedResourceBinding(NameOf(b.m_NameIndex), slot, descSet, mask);
                })
                .Concat(embedded.Buffers)
                .Where(b => MatchesStage(b.StageMask))
                .Distinct();

            foreach (var bind in cbBindings)
            {
                if (!layoutByName.TryGetValue(bind.Name, out var layouts))
                {
                    continue;
                }
                int size = layouts.Max(l => l.Size);
                if (size <= 0)
                {
                    continue;
                }
                ShaderPreviewParameter[] mergedParams;
                if (strict)
                {
                    mergedParams = SerializedShaderPreview.MergeConstantBufferParameters(bind.Name, layouts);
                }
                else
                {
                    try
                    {
                        mergedParams = SerializedShaderPreview.MergeConstantBufferParameters(bind.Name, layouts);
                    }
                    catch
                    {
                        mergedParams = layouts.SelectMany(l => l.Parameters).Distinct().ToArray();
                    }
                }
                buffers.Add(new ShaderPreviewBuffer(bind.Name, bind.Slot, size, mergedParams)
                {
                    DescriptorSet = bind.DescriptorSet,
                    InstancedArrays = SerializedShaderPreview.MergeConstantBufferInstancedArrays(layouts)
                });
            }

            var textures = Params(sub?.m_TextureParams, p => p.m_TextureParams)
                .Where(t => Enum.IsDefined((ShaderPreviewTextureDimension)t.m_Dim))
                .Select(t =>
                {
                    SerializedShaderPreview.DecodeSlot(t.m_Index, decodeVulkanBindings, out int slot, out int descSet, out byte mask);
                    int samplerSlot = t.m_SamplerIndex == -1
                        ? -1
                        : (decodeVulkanBindings ? (int)(unchecked((uint)t.m_SamplerIndex) & 0xFFFFu) : t.m_SamplerIndex);
                    return new SerializedShaderPreview.EmbeddedTextureEntry(
                        new ShaderPreviewTextureBinding(NameOf(t.m_NameIndex), slot, samplerSlot, (ShaderPreviewTextureDimension)t.m_Dim)
                        {
                            IsMultiSampled = t.m_MultiSampled,
                            DescriptorSet = descSet
                        },
                        mask);
                })
                .Concat(embedded.Textures)
                .Where(t => MatchesStage(t.StageMask))
                .Select(t => t.Binding)
                .Distinct()
                .ToArray();

            var structured = Params(sub?.m_BufferParams, p => p.m_BufferParams)
                .Select(b =>
                {
                    SerializedShaderPreview.DecodeSlot(b.m_Index, decodeVulkanBindings, out int slot, out int descSet, out byte mask);
                    return new SerializedShaderPreview.EmbeddedResourceBinding(NameOf(b.m_NameIndex), slot, descSet, mask);
                })
                .Concat(embedded.StructuredBuffers)
                .Where(b => MatchesStage(b.StageMask))
                .Select(b => new ShaderPreviewStructuredBufferBinding(b.Name, b.Slot) { DescriptorSet = b.DescriptorSet })
                .Distinct()
                .ToArray();

            var uavs = Params(sub?.m_UAVParams, p => p.m_UAVParams)
                .Select(u =>
                {
                    SerializedShaderPreview.DecodeSlot(u.m_Index, decodeVulkanBindings, out int slot, out int descSet, out byte mask);
                    return new SerializedShaderPreview.EmbeddedUavEntry(
                        new ShaderPreviewUavBinding(NameOf(u.m_NameIndex), slot, u.m_OriginalIndex) { DescriptorSet = descSet },
                        mask);
                })
                .Concat(embedded.Uavs)
                .Where(u => MatchesStage(u.StageMask))
                .Select(u => u.Binding)
                .Distinct()
                .ToArray();

            var samplers = new List<ShaderPreviewSamplerBinding>(
                embedded.Samplers.Where(s => MatchesStage(s.StageMask)).Select(s => s.Binding));
            foreach (var s in Params(sub?.m_Samplers, p => p.m_Samplers))
            {
                if (strict)
                {
                    SerializedShaderPreview.DecodeSlot(s.bindPoint, decodeVulkanBindings, out int samplerSlot, out _, out byte samplerStageMask);
                    if (!MatchesStage(samplerStageMask))
                    {
                        continue;
                    }
                    samplers.Add(ShaderPreviewReader.ReadInlineSampler(s.sampler, samplerSlot, decodeVulkanBindings ? 65536 : 16));
                }
                else
                {
                    try
                    {
                        SerializedShaderPreview.DecodeSlot(s.bindPoint, decodeVulkanBindings, out int samplerSlot, out _, out byte samplerStageMask);
                        if (!MatchesStage(samplerStageMask))
                        {
                            continue;
                        }
                        samplers.Add(ShaderPreviewReader.ReadInlineSampler(s.sampler, samplerSlot, decodeVulkanBindings ? 65536 : 16));
                    }
                    catch
                    {
                        // Skip invalid inline sampler metadata during best-effort multi-IR extraction.
                    }
                }
            }

            var specConstants = (common?.m_SpecializationConstantParams ?? [])
                .Concat(specific?.m_SpecializationConstantParams ?? [])
                .Select(p => new ShaderPreviewSpecializationConstant(
                    NameOf(p.NameIndex), unchecked((int)p.Binding.Slot), p.Binding.EncodedData))
                .Concat(embedded.SpecializationConstants)
                .Distinct()
                .ToArray();

            return stage with
            {
                Buffers = buffers.Count > 0 ? buffers.ToArray() : stage.Buffers,
                Textures = textures.Length > 0 ? textures : stage.Textures,
                StructuredBuffers = structured.Length > 0 ? structured : stage.StructuredBuffers,
                InlineSamplers = samplers.Count > 0 ? samplers.Distinct().ToArray() : stage.InlineSamplers,
                Uavs = uavs.Length > 0 ? uavs : stage.Uavs,
                SpecializationConstants = specConstants.Length > 0 ? specConstants : stage.SpecializationConstants
            };
        }

        private static IReadOnlyList<ExtractedMultiIrProgram> ExtractLegacy(Shader shader, int? subShaderIndex, int? passIndex)
        {
            if (shader.m_Script == null || shader.m_SubProgramBlob == null || shader.decompressedSize == 0 || shader.decompressedSize > (uint)Array.MaxLength)
            {
                return [];
            }

            var preview = LegacyShaderPreview.Read(shader);
            var results = new List<ExtractedMultiIrProgram>();
            for (int ssIdx = 0; ssIdx < preview.SubShaders.Count; ssIdx++)
            {
                if (subShaderIndex.HasValue && ssIdx != subShaderIndex.Value)
                {
                    continue;
                }
                var sub = preview.SubShaders[ssIdx];
                for (int pIdx = 0; pIdx < sub.Passes.Count; pIdx++)
                {
                    if (passIndex.HasValue && pIdx != passIndex.Value)
                    {
                        continue;
                    }
                    var pass = sub.Passes[pIdx];
                    if (!pass.HasDirect3D11)
                    {
                        continue;
                    }
                    try
                    {
                        var prepared = preview.PreparePass(sub, pass, new HashSet<string>(StringComparer.Ordinal), preview.Values);
                        var stages = new List<ExtractedShaderStageIr>
                        {
                            FromLegacyStage(prepared.Vertex, ShaderStageKind.Vertex, ShaderGpuProgramType.DX11VertexSM40, prepared.Keywords),
                            FromLegacyStage(prepared.Fragment, ShaderStageKind.Fragment, ShaderGpuProgramType.DX11PixelSM40, prepared.Keywords)
                        };
                        if (prepared.Geometry != null)
                        {
                            stages.Add(FromLegacyStage(prepared.Geometry, ShaderStageKind.Geometry, ShaderGpuProgramType.DX11GeometrySM40, prepared.Keywords));
                        }
                        results.Add(new ExtractedMultiIrProgram(
                            preview.Name, ssIdx, pIdx, pass.Name, pass.LightMode,
                            ShaderCompilerPlatform.D3D11, prepared.Keywords, stages));
                    }
                    catch
                    {
                        // Skip passes without a default-keyword D3D11 variant.
                    }
                }
            }
            return results;
        }

        private static ExtractedShaderStageIr FromLegacyStage(
            ShaderPreviewStage stage,
            ShaderStageKind kind,
            ShaderGpuProgramType gpuType,
            IReadOnlyList<string> keywords) =>
            new(kind, DetectDxContainerFormat(stage.Bytecode), stage.Bytecode, "main", gpuType, keywords)
            {
                Buffers = stage.Buffers,
                Textures = stage.Textures,
                StructuredBuffers = stage.StructuredBuffers,
                InlineSamplers = stage.InlineSamplers,
                Uavs = stage.Uavs,
                SpecializationConstants = stage.SpecializationConstants
            };

        private static ShaderStageKind MapDxStage(ShaderGpuProgramType gpuType, ShaderStageKind fallback) => gpuType switch
        {
            ShaderGpuProgramType.DX11VertexSM40 or ShaderGpuProgramType.DX11VertexSM50
                or ShaderGpuProgramType.DX12VertexSM40 or ShaderGpuProgramType.DX12VertexSM50
                or ShaderGpuProgramType.DX12VertexSM60 => ShaderStageKind.Vertex,
            ShaderGpuProgramType.DX11PixelSM40 or ShaderGpuProgramType.DX11PixelSM50
                or ShaderGpuProgramType.DX12PixelSM40 or ShaderGpuProgramType.DX12PixelSM50
                or ShaderGpuProgramType.DX12PixelSM60 => ShaderStageKind.Fragment,
            ShaderGpuProgramType.DX11GeometrySM40 or ShaderGpuProgramType.DX11GeometrySM50
                or ShaderGpuProgramType.DX12GeometrySM40 or ShaderGpuProgramType.DX12GeometrySM50
                or ShaderGpuProgramType.DX12GeometrySM60 => ShaderStageKind.Geometry,
            ShaderGpuProgramType.DX11HullSM50 or ShaderGpuProgramType.DX12HullSM50
                or ShaderGpuProgramType.DX12HullSM60 => ShaderStageKind.Hull,
            ShaderGpuProgramType.DX11DomainSM50 or ShaderGpuProgramType.DX12DomainSM50
                or ShaderGpuProgramType.DX12DomainSM60 => ShaderStageKind.Domain,
            _ => fallback
        };

        private static bool TryReadBlobTable(Shader shader, int platformIndex, int[] effectiveVersion, out BlobTable table)
        {
            table = default!;
            if (shader.compressedBlob is not { } compressed ||
                platformIndex < 0 ||
                platformIndex >= shader.offsets.Length ||
                platformIndex >= shader.compressedLengths.Length ||
                platformIndex >= shader.decompressedLengths.Length)
            {
                return false;
            }

            var offsets = shader.offsets[platformIndex];
            var lengths = shader.compressedLengths[platformIndex];
            var sizes = shader.decompressedLengths[platformIndex];
            int entrySize = ShaderSubProgramEntry.SerializedSize(effectiveVersion);
            if (offsets.Length == 0 || lengths.Length != offsets.Length || sizes.Length != offsets.Length)
            {
                return false;
            }

            var segments = new Lazy<byte[]>[offsets.Length];
            for (int i = 0; i < segments.Length; i++)
            {
                int seg = i;
                segments[i] = new Lazy<byte[]>(() =>
                    SerializedShaderPreview.DecodeSegmentShared(compressed, offsets[seg], lengths[seg], sizes[seg], seg));
            }

            byte[] tableBytes;
            try
            {
                tableBytes = segments[0].Value;
            }
            catch
            {
                return false;
            }

            if (tableBytes.Length < sizeof(int))
            {
                return false;
            }

            int count = BinaryPrimitives.ReadInt32LittleEndian(tableBytes);
            if (count < 0 || count > (tableBytes.Length - sizeof(int)) / entrySize)
            {
                return false;
            }

            table = new BlobTable(segments, count, entrySize, sizeof(int) + count * entrySize);
            return true;
        }

        private static bool TryOpenEntry(BlobTable table, int[] version, uint index, out BinaryReader reader)
        {
            reader = default!;
            if (index >= (uint)table.EntryCount)
            {
                return false;
            }

            int entryOffset = sizeof(int) + (int)index * table.EntrySize;
            SerializedShaderPreview.ReadProgramEntry(
                table.Segments[0].Value,
                entryOffset,
                table.EntrySize,
                out int offset,
                out int length,
                out int segment);
            if ((uint)segment >= (uint)table.Segments.Length)
            {
                return false;
            }

            byte[] segBytes;
            try
            {
                segBytes = table.Segments[segment].Value;
            }
            catch
            {
                return false;
            }

            int minOffset = segment == 0 ? table.TableEnd : 0;
            if (offset < minOffset || (offset & 3) != 0 ||
                length <= 0 || offset > segBytes.Length - length)
            {
                return false;
            }

            reader = new BinaryReader(new ReadOnlyMemoryStream(segBytes.AsMemory(offset, length)));
            return true;
        }

        private static void WriteU32(byte[] dst, ref int pos, uint value)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(dst.AsSpan(pos, 4), value);
            pos += 4;
        }

        private static bool ReadSmolvVarint(ReadOnlySpan<byte> src, ref int pos, out uint value)
        {
            uint v = 0;
            int shift = 0;
            while (pos < src.Length && shift < 35)
            {
                byte b = src[pos++];
                v |= (uint)(b & 0x7Fu) << shift;
                shift += 7;
                if ((b & 0x80u) == 0)
                {
                    value = v;
                    return true;
                }
            }
            value = 0;
            return false;
        }

        private static SpvOp RemapSmolvOp(SpvOp op) => op switch
        {
            SpvOp.Decorate => SpvOp.Nop,
            SpvOp.Nop => SpvOp.Decorate,
            SpvOp.Load => SpvOp.Undef,
            SpvOp.Undef => SpvOp.Load,
            SpvOp.Store => SpvOp.SourceContinued,
            SpvOp.SourceContinued => SpvOp.Store,
            SpvOp.AccessChain => SpvOp.Source,
            SpvOp.Source => SpvOp.AccessChain,
            SpvOp.VectorShuffle => SpvOp.SourceExtension,
            SpvOp.SourceExtension => SpvOp.VectorShuffle,
            SpvOp.MemberDecorate => SpvOp.String,
            SpvOp.String => SpvOp.MemberDecorate,
            SpvOp.Label => SpvOp.Line,
            SpvOp.Line => SpvOp.Label,
            SpvOp.Variable => (SpvOp)9,
            (SpvOp)9 => SpvOp.Variable,
            SpvOp.FMul => SpvOp.Extension,
            SpvOp.Extension => SpvOp.FMul,
            SpvOp.FAdd => SpvOp.ExtInstImport,
            SpvOp.ExtInstImport => SpvOp.FAdd,
            SpvOp.TypePointer => SpvOp.MemoryModel,
            SpvOp.MemoryModel => SpvOp.TypePointer,
            SpvOp.FNegate => SpvOp.EntryPoint,
            SpvOp.EntryPoint => SpvOp.FNegate,
            _ => op
        };

        private static uint DecodeSmolvLen(SpvOp op, uint len) => (len + 1u) + op switch
        {
            SpvOp.VectorShuffle or SpvOp.VectorShuffleCompact => 4u,
            SpvOp.Decorate => 2u,
            SpvOp.Load or SpvOp.AccessChain => 3u,
            _ => 0u
        };

        private static int SmolvDecorationExtraOps(int dec)
        {
            if (dec == 0 || (dec >= 2 && dec <= 5))
            {
                return 0;
            }
            if (dec >= 29 && dec <= 37)
            {
                return 1;
            }
            return -1;
        }

        private static int SmolvZigDecode(uint u) =>
            (u & 1u) != 0 ? unchecked((int)~(u >> 1)) : unchecked((int)(u >> 1));
    }
}

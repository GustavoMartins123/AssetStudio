using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using AssetStudio.Avalonia.Services.Dxbc;
using AssetStudio.Avalonia.Services.Vulkan;

namespace AssetStudio.Avalonia.Services.Dxil;

/// <summary>
/// Deterministic, pure-C#, off-frame DXIL (Shader Model 6.x) to Vulkan SPIR-V 1.0+ translator.
/// Emits AssetStudio's exact stage-isolated Direct3D Vulkan descriptor bindings (CBV/SRV/Sampler/UAV),
/// structured SPIR-V control flow for arbitrary LLVM CFGs, and strict fail-closed diagnostics for any
/// unsupported shader stage, resource binding, LLVM instruction, or DXIL intrinsic.
/// </summary>
internal sealed class DxilToSpirVTranslator
{
    private const uint SpirVMagic = 0x07230203u;
    private const uint SpirVVersion10 = 0x00010000u;
    private const uint SpirVVersion13 = 0x00010300u;
    private const uint SpirVVersion15 = 0x00010500u;

    // SPIR-V capabilities
    private const uint CapShader = 1;
    private const uint CapGeometry = 2;
    private const uint CapUniformBufferArrayDynamicIndexing = 28;
    private const uint CapSampledImageArrayDynamicIndexing = 29;
    private const uint CapStorageBufferArrayDynamicIndexing = 30;
    private const uint CapStorageImageArrayDynamicIndexing = 31;
    private const uint CapImageCubeArray = 34;
    private const uint CapSampleRateShading = 35;
    private const uint CapSampled1D = 43;
    private const uint CapImage1D = 44;
    private const uint CapSampledCubeArray = 45;
    private const uint CapSampledBuffer = 46;
    private const uint CapImageBuffer = 47;
    private const uint CapImageMSArray = 48;
    private const uint CapImageQuery = 50;
    private const uint CapDerivativeControl = 51;
    private const uint CapStorageImageReadWithoutFormat = 55;
    private const uint CapStorageImageWriteWithoutFormat = 56;
    private const uint CapGroupNonUniform = 61;
    private const uint CapGroupNonUniformVote = 62;
    private const uint CapGroupNonUniformArithmetic = 63;
    private const uint CapGroupNonUniformBallot = 64;
    private const uint CapGroupNonUniformShuffle = 65;
    private const uint CapGroupNonUniformQuad = 68;
    private const uint CapShaderLayer = 69;
    private const uint CapShaderViewportIndex = 70;
    private const uint CapShaderViewportIndexLayerEXT = 5254;
    private const uint CapShaderNonUniform = 5301;
    private const uint CapRuntimeDescriptorArray = 5302;
    private const uint CapUniformTexelBufferArrayDynamicIndexing = 5304;
    private const uint CapStorageTexelBufferArrayDynamicIndexing = 5305;
    private const uint CapUniformBufferArrayNonUniformIndexing = 5306;
    private const uint CapSampledImageArrayNonUniformIndexing = 5307;
    private const uint CapStorageBufferArrayNonUniformIndexing = 5308;
    private const uint CapStorageImageArrayNonUniformIndexing = 5309;
    private const uint CapUniformTexelBufferArrayNonUniformIndexing = 5311;
    private const uint CapStorageTexelBufferArrayNonUniformIndexing = 5312;

    // Storage classes
    private const uint ScUniformConstant = 0;
    private const uint ScInput = 1;
    private const uint ScUniform = 2;
    private const uint ScOutput = 3;
    private const uint ScWorkgroup = 4;
    private const uint ScFunction = 7;

    // BuiltIns
    private const uint BuiltInPosition = 0;
    private const uint BuiltInPrimitiveId = 7;
    private const uint BuiltInLayer = 9;
    private const uint BuiltInViewportIndex = 10;
    private const uint BuiltInFragCoord = 15;
    private const uint BuiltInFrontFacing = 17;
    private const uint BuiltInSampleId = 18;
    private const uint BuiltInFragDepth = 22;
    private const uint BuiltInWorkgroupId = 26;
    private const uint BuiltInLocalInvocationId = 27;
    private const uint BuiltInGlobalInvocationId = 28;
    private const uint BuiltInLocalInvocationIndex = 29;
    private const uint BuiltInSubgroupSize = 36;
    private const uint BuiltInSubgroupLocalInvocationId = 41;
    private const uint BuiltInVertexIndex = 42;
    private const uint BuiltInInstanceIndex = 43;

    // Decorations
    private const uint DecBlock = 2;
    private const uint DecBufferBlock = 3;
    private const uint DecArrayStride = 6;
    private const uint DecBuiltIn = 11;
    private const uint DecNoPerspective = 13;
    private const uint DecFlat = 14;
    private const uint DecCentroid = 16;
    private const uint DecSample = 17;
    private const uint DecNonWritable = 24;
    private const uint DecLocation = 30;
    private const uint DecBinding = 33;
    private const uint DecDescriptorSet = 34;
    private const uint DecOffset = 35;
    private const uint DecNonUniform = 5300;

    // GLSL.std.450 opcodes
    private const uint GlslRoundEven = 2;
    private const uint GlslTrunc = 3;
    private const uint GlslFAbs = 4;
    private const uint GlslFloor = 8;
    private const uint GlslCeil = 9;
    private const uint GlslFract = 10;
    private const uint GlslSin = 13;
    private const uint GlslCos = 14;
    private const uint GlslTan = 15;
    private const uint GlslAsin = 16;
    private const uint GlslAcos = 17;
    private const uint GlslAtan = 18;
    private const uint GlslSinh = 19;
    private const uint GlslCosh = 20;
    private const uint GlslTanh = 21;
    private const uint GlslExp2 = 29;
    private const uint GlslLog2 = 30;
    private const uint GlslSqrt = 31;
    private const uint GlslInverseSqrt = 32;
    private const uint GlslFMin = 37;
    private const uint GlslUMin = 38;
    private const uint GlslSMin = 39;
    private const uint GlslFMax = 40;
    private const uint GlslUMax = 41;
    private const uint GlslSMax = 42;
    private const uint GlslFClamp = 43;
    private const uint GlslFma = 50;
    private const uint GlslPackHalf2x16 = 58;
    private const uint GlslUnpackHalf2x16 = 62;
    private const uint GlslFindILsb = 73;
    private const uint GlslFindSMsb = 74;
    private const uint GlslFindUMsb = 75;

    internal readonly record struct SpirVModuleSummary(
        uint Version,
        uint Bound,
        int InstructionCount,
        IReadOnlyList<uint> Capabilities)
    {
        internal IReadOnlyList<string> Extensions { get; init; } = Array.Empty<string>();
        internal IReadOnlyList<uint> ExecutionModels { get; init; } = Array.Empty<uint>();
        internal IReadOnlyList<uint> ExecutionModes { get; init; } = Array.Empty<uint>();
        internal int FunctionCount { get; init; }
        internal int BasicBlockCount { get; init; }
    }

    internal static SpirVModuleSummary ValidateSpirVWords(byte[] spirvBytes)
    {
        ArgumentNullException.ThrowIfNull(spirvBytes);
        return ValidateSpirVWords(spirvBytes.AsSpan());
    }

    internal static SpirVModuleSummary ValidateSpirVWords(ReadOnlySpan<byte> spirvBytes)
    {
        if (!TryValidateSpirVWords(spirvBytes, out string? error, out var summary))
        {
            throw new InvalidDataException(error);
        }
        return summary;
    }

    internal static bool TryValidateSpirVWords(ReadOnlySpan<byte> spirvBytes, out string? error, out SpirVModuleSummary summary)
    {
        error = null;
        summary = default;
        if (spirvBytes.Length < 20 || (spirvBytes.Length & 3) != 0)
        {
            error = $"Invalid SPIR-V byte length {spirvBytes.Length} (must be >= 20 and multiple of 4).";
            return false;
        }

        uint magic = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(spirvBytes.Slice(0, 4));
        if (magic != SpirVMagic)
        {
            error = $"Invalid SPIR-V magic 0x{magic:X8} (expected 0x{SpirVMagic:X8}).";
            return false;
        }

        uint version = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(spirvBytes.Slice(4, 4));
        uint versionMajor = (version >> 16) & 0xFFu;
        uint versionMinor = (version >> 8) & 0xFFu;
        if ((version & 0xFF0000FFu) != 0 || versionMajor != 1 || versionMinor > 6)
        {
            error = $"Unsupported or malformed SPIR-V version 0x{version:X8}.";
            return false;
        }

        uint bound = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(spirvBytes.Slice(12, 4));
        uint schema = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(spirvBytes.Slice(16, 4));
        if (bound <= 1 || schema != 0)
        {
            error = $"Invalid SPIR-V header (bound={bound}, schema={schema}).";
            return false;
        }

        int wordCount = spirvBytes.Length / 4;
        var words = MemoryMarshal.Cast<byte, uint>(spirvBytes);
        int cursor = 5;
        int instCount = 0;
        var capabilities = new List<uint>();
        var extensions = new List<string>();
        var execModels = new List<uint>();
        var execModes = new List<uint>();
        var definedIds = new HashSet<uint>();
        bool hasMemoryModel = false;
        bool inFunction = false;
        bool inBlock = false;
        bool blockTerminated = false;
        int functionCount = 0;
        int basicBlockCount = 0;
        int blocksInCurrentFunction = 0;

        while (cursor < wordCount)
        {
            uint headerWord = words[cursor];
            int len = (int)(headerWord >> 16);
            uint opcode = headerWord & 0xFFFFu;
            if (len <= 0 || cursor + len > wordCount)
            {
                error = $"Invalid SPIR-V instruction word count {len} at word {cursor} (opcode {opcode}, total words {wordCount}).";
                return false;
            }

            switch (opcode)
            {
                case 10u when len >= 2: // OpExtension
                    extensions.Add(DecodeSpirVString(words, cursor + 1, cursor + len));
                    break;
                case 11u when len >= 3: // OpExtInstImport
                    if (!ValidateDefinedResultId(words[cursor + 1], bound, definedIds, opcode, cursor, out error)) return false;
                    break;
                case 14u: // OpMemoryModel
                    if (len != 3)
                    {
                        error = $"Malformed OpMemoryModel word count {len} at word {cursor}.";
                        return false;
                    }
                    hasMemoryModel = true;
                    break;
                case 15u when len >= 4: // OpEntryPoint
                    execModels.Add(words[cursor + 1]);
                    if (words[cursor + 2] == 0 || words[cursor + 2] >= bound)
                    {
                        error = $"OpEntryPoint target ID {words[cursor + 2]} out of bound {bound} at word {cursor}.";
                        return false;
                    }
                    break;
                case 16u when len >= 3: // OpExecutionMode
                    if (words[cursor + 1] == 0 || words[cursor + 1] >= bound)
                    {
                        error = $"OpExecutionMode target ID {words[cursor + 1]} out of bound {bound} at word {cursor}.";
                        return false;
                    }
                    execModes.Add(words[cursor + 2]);
                    break;
                case 17u when len >= 2: // OpCapability
                    capabilities.Add(words[cursor + 1]);
                    break;
                case 19u or 20u or 21u or 22u or 23u or 25u or 26u or 27u or 28u or 29u or 30u or 32u or 33u when len >= 2:
                    // OpType* result ID is operand 1
                    if (!ValidateDefinedResultId(words[cursor + 1], bound, definedIds, opcode, cursor, out error)) return false;
                    break;
                case 41u or 42u or 43u or 44u when len >= 3:
                    // OpConstant* result ID is operand 2
                    if (!ValidateDefinedResultId(words[cursor + 2], bound, definedIds, opcode, cursor, out error)) return false;
                    break;
                case 54u: // OpFunction
                    if (inFunction || len < 5)
                    {
                        error = $"Invalid OpFunction at word {cursor} (nested={inFunction}, len={len}).";
                        return false;
                    }
                    if (!ValidateDefinedResultId(words[cursor + 2], bound, definedIds, opcode, cursor, out error)) return false;
                    inFunction = true;
                    inBlock = false;
                    blockTerminated = false;
                    blocksInCurrentFunction = 0;
                    functionCount++;
                    break;
                case 56u: // OpFunctionEnd
                    if (!inFunction || (inBlock && !blockTerminated))
                    {
                        error = $"Invalid OpFunctionEnd at word {cursor} (inFunction={inFunction}, inBlock={inBlock}, blockTerminated={blockTerminated}).";
                        return false;
                    }
                    inFunction = false;
                    inBlock = false;
                    blockTerminated = false;
                    break;
                case 248u: // OpLabel
                    if (!inFunction || len != 2 || (inBlock && !blockTerminated))
                    {
                        error = $"Invalid OpLabel at word {cursor} (inFunction={inFunction}, prevBlockTerminated={blockTerminated}).";
                        return false;
                    }
                    if (!ValidateDefinedResultId(words[cursor + 1], bound, definedIds, opcode, cursor, out error)) return false;
                    inBlock = true;
                    blockTerminated = false;
                    blocksInCurrentFunction++;
                    basicBlockCount++;
                    break;
                case 249u or 250u or 251u or 252u or 253u or 254u or 255u or 4416u: // Block terminators
                    if (!inFunction || !inBlock || blockTerminated)
                    {
                        error = $"Invalid SPIR-V block terminator opcode {opcode} at word {cursor}.";
                        return false;
                    }
                    blockTerminated = true;
                    break;
                case 59u when len >= 4: // OpVariable
                    if (!ValidateDefinedResultId(words[cursor + 2], bound, definedIds, opcode, cursor, out error)) return false;
                    if (words[cursor + 3] == ScFunction && (!inFunction || !inBlock || blocksInCurrentFunction != 1 || blockTerminated))
                    {
                        error = $"Function-scope OpVariable at word {cursor} must appear in the function entry block.";
                        return false;
                    }
                    break;
                case 71u when len >= 3: // OpDecorate
                case 72u when len >= 4: // OpMemberDecorate
                    if (words[cursor + 1] == 0 || words[cursor + 1] >= bound)
                    {
                        error = $"Decoration target ID {words[cursor + 1]} out of bound {bound} at word {cursor}.";
                        return false;
                    }
                    break;
                default:
                    if (inFunction && (!inBlock || blockTerminated) && opcode != 55u /* OpFunctionParameter */)
                    {
                        error = $"Instruction opcode {opcode} at word {cursor} appeared outside an active SPIR-V basic block.";
                        return false;
                    }
                    if (TryGetStandardResultIdWord(opcode, len, out int resWordIdx))
                    {
                        if (!ValidateDefinedResultId(words[cursor + resWordIdx], bound, definedIds, opcode, cursor, out error)) return false;
                    }
                    break;
            }

            cursor += len;
            instCount++;
        }

        if (inFunction)
        {
            error = "Unterminated SPIR-V OpFunction (missing OpFunctionEnd).";
            return false;
        }
        if (!hasMemoryModel)
        {
            error = "SPIR-V module is missing OpMemoryModel.";
            return false;
        }
        if (execModels.Count == 0)
        {
            error = "SPIR-V module is missing OpEntryPoint.";
            return false;
        }

        summary = new SpirVModuleSummary(version, bound, instCount, capabilities)
        {
            Extensions = extensions,
            ExecutionModels = execModels,
            ExecutionModes = execModes,
            FunctionCount = functionCount,
            BasicBlockCount = basicBlockCount
        };
        return true;
    }

    private static bool ValidateDefinedResultId(uint id, uint bound, HashSet<uint> definedIds, uint opcode, int wordIndex, out string? error)
    {
        error = null;
        if (id == 0 || id >= bound)
        {
            error = $"SPIR-V result ID {id} for opcode {opcode} at word {wordIndex} is outside valid range [1, {bound}).";
            return false;
        }
        if (!definedIds.Add(id))
        {
            error = $"Duplicate SPIR-V result ID %{id} defined by opcode {opcode} at word {wordIndex}.";
            return false;
        }
        return true;
    }

    private static bool TryGetStandardResultIdWord(uint opcode, int len, out int wordIndex)
    {
        wordIndex = 2;
        if (len < 3) return false;
        // Standard SPIR-V instructions with [ResultType, ResultId, ...]
        return opcode is 12u or 61u or 65u or 68u or 80u or 81u or 83u or 86u
            or 87u or 88u or 89u or 90u or 95u or 96u or 97u or 98u
            or 103u or 104u or 105u or 106u
            or (>= 109u and <= 112u) or 124u
            or (>= 128u and <= 140u) or 148u
            or 156u or 157u
            or (>= 164u and <= 191u) or (>= 194u and <= 205u)
            or 210u or 211u or 213u or 214u
            or 229u or 230u or (>= 234u and <= 242u)
            or 333u or 335u or 336u or 337u or 338u or 339u or 345u
            or (>= 349u and <= 361u) or 365u or 366u;
    }

    private static string DecodeSpirVString(ReadOnlySpan<uint> words, int startWord, int endWord)
    {
        if (startWord >= endWord) return string.Empty;
        var bytes = MemoryMarshal.AsBytes(words.Slice(startWord, endWord - startWord));
        int nul = bytes.IndexOf((byte)0);
        return Encoding.UTF8.GetString(nul >= 0 ? bytes[..nul] : bytes);
    }

    internal static byte[] Translate(DxilProgram program, VulkanShaderTargetProfile targetProfile) =>
        Translate(program, targetProfile, DefaultOptionsForProfile(targetProfile));

    internal static byte[] Translate(ReadOnlySpan<byte> dxilContainerBytes, VulkanShaderTargetProfile targetProfile) =>
        Translate(DxilProgramParser.Parse(dxilContainerBytes), targetProfile);

    internal static byte[] Translate(DxilProgram program, VulkanShaderTargetProfile targetProfile, DxilSpirVTranslationOptions options)
    {
        ArgumentNullException.ThrowIfNull(program);
        if (program.Reflection.ShaderKind is not (DxilShaderKind.Vertex or DxilShaderKind.Pixel or DxilShaderKind.Compute))
        {
            throw new NotSupportedException(
                $"Built-in DXIL-to-SPIR-V translator currently supports Vertex, Pixel, and Compute shaders (got {program.Reflection.ShaderKind} SM {program.Reflection.ShaderModelMajor}.{program.Reflection.ShaderModelMinor}).");
        }
        var emitter = new Emitter(program, targetProfile, options);
        return emitter.Build();
    }

    internal static byte[] Translate(ReadOnlySpan<byte> dxilContainerBytes, VulkanShaderTargetProfile targetProfile, DxilSpirVTranslationOptions options)
    {
        var program = DxilProgramParser.Parse(dxilContainerBytes);
        return Translate(program, targetProfile, options);
    }

    private static DxilSpirVTranslationOptions DefaultOptionsForProfile(VulkanShaderTargetProfile profile) =>
        new(
            EnableDynamicDescriptorIndexing: profile.SupportsBindlessTextures,
            EnableTypedBuffers: profile.SupportsBindlessTextures || profile.MaxSpirVVersion >= SpirVVersion15);

    private sealed class Emitter
    {
        private readonly DxilProgram _program;
        private readonly LlvmModule _mod;
        private readonly LlvmFunction _entry;
        private readonly DxilReflectionInfo _refl;
        private readonly VulkanShaderTargetProfile _profile;
        private readonly DxilSpirVTranslationOptions _options;

        private uint _nextId = 1;
        private uint _spirvVersion = SpirVVersion10;
        private readonly HashSet<uint> _capSet = [];
        private readonly List<uint> _capabilities = [];
        private readonly HashSet<string> _extSet = new(StringComparer.Ordinal);
        private readonly List<uint> _extensions = [];
        private readonly List<uint> _extImports = [];
        private readonly List<uint> _memoryModel = [];
        private readonly List<uint> _entryPoints = [];
        private readonly List<uint> _executionModes = [];
        private readonly List<uint> _debug = [];
        private readonly List<uint> _annotations = [];
        private readonly List<uint> _types = [];
        private readonly List<uint> _funcVars = [];
        private readonly List<uint> _funcBody = [];
        private readonly List<uint> _interfaceVars = [];

        private uint _glslExtId;

        // Core types
        private uint _tVoid, _tBool, _tInt, _tUint, _tFloat;
        private uint _tIvec2, _tIvec3, _tIvec4, _tUvec2, _tUvec3, _tUvec4;
        private uint _tVec2, _tVec3, _tVec4;
        private uint _tSampler, _tPtrUnifSampler;
        private uint _tPtrFuncFloat, _tPtrFuncUint, _tPtrFuncInt, _tPtrFuncBool, _tPtrFuncVec4, _tPtrFuncIvec4, _tPtrFuncUvec4;
        private uint _tPtrUnifVec4, _tPtrUnifUint;

        private readonly Dictionary<(uint Sc, uint Pointee), uint> _ptrTypes = new();
        private readonly Dictionary<(uint Elem, uint Len, uint Stride), uint> _arrTypes = new();
        private readonly Dictionary<(uint SampledType, uint Dim, uint Depth, uint Arrayed, uint Ms, uint Sampled, uint Format), uint> _imageTypes = new();
        private readonly Dictionary<uint, uint> _sampledImageTypes = new();
        private readonly Dictionary<uint, uint> _constU32 = new();
        private readonly Dictionary<int, uint> _constS32 = new();
        private readonly Dictionary<uint, uint> _constF32 = new();
        private readonly Dictionary<int, uint> _llvmTypeToSpv = new();
        private uint _cBoolFalse, _cBoolTrue, _cFloat0, _cFloat1, _cUint0, _cUint1, _cInt0, _cVec4Zero, _cVec4PosInit, _cIvec4Zero, _cUvec4Zero;

        // Resources
        private readonly Dictionary<uint, CbResource> _cbByRangeId = new();
        private readonly Dictionary<(uint Space, uint Slot), CbResource> _cbBySlot = new();
        private readonly Dictionary<uint, SrvResource> _srvByRangeId = new();
        private readonly Dictionary<(uint Space, uint Slot), SrvResource> _srvBySlot = new();
        private readonly Dictionary<uint, UavResource> _uavByRangeId = new();
        private readonly Dictionary<(uint Space, uint Slot), UavResource> _uavBySlot = new();
        private readonly Dictionary<uint, SamplerResource> _samplerByRangeId = new();
        private readonly Dictionary<(uint Space, uint Slot), SamplerResource> _samplerBySlot = new();

        // Dynamic descriptor indexing / SM 6.6 heap runtime arrays
        private readonly Dictionary<uint, uint> _runtimeArrTypes = new();
        private readonly Dictionary<(uint Set, uint Binding, uint ImageTypeId, bool IsStorage), uint> _dynamicImageArrays = new();
        private readonly Dictionary<(uint Set, uint Binding), uint> _dynamicSamplerArrays = new();
        private readonly Dictionary<(uint Set, uint Binding, bool NonWritable), (uint VarId, uint StructTypeId)> _dynamicSsboArrays = new();
        private readonly Dictionary<(uint Set, uint Binding), (uint VarId, uint StructTypeId)> _dynamicUboArrays = new();

        // Handle tracking: LLVM ValueId -> ResolvedHandle
        private readonly Dictionary<int, ResolvedHandle> _handles = new();

        // Workgroup globals & Allocas
        private readonly Dictionary<int, (uint VarId, uint PointeeSpvType, int PointeeLlvmTypeId, uint StorageClass)> _memVars = new();

        // Stage I/O
        private readonly Dictionary<int, InputSigInfo> _inputSigs = new();
        private readonly Dictionary<int, OutputSigInfo> _outputSigs = new();
        private uint _vsPerVertexVar;
        private uint _vsPosShadowVar;
        private uint _vsVertexIndexVar;
        private uint _vsInstanceIndexVar;
        private uint _outLayerVar;
        private uint _outLayerShadowVar;
        private uint _outViewportVar;
        private uint _outViewportShadowVar;
        private uint _psFragCoordVar;
        private uint _psFrontFacingVar;
        private uint _psSampleIdVar;
        private uint _psPrimIdVar;
        private uint _psDepthVar;
        private uint _psDepthShadowVar;
        private uint _psDepthMode; // 0=none, 12=DepthReplacing, 14=DepthGreater, 15=DepthLess
        private uint _csGlobalIdVar;
        private uint _csWorkgroupIdVar;
        private uint _csLocalIdVar;
        private uint _csLocalIndexVar;
        private uint _subgroupSizeVar;
        private uint _subgroupLocalIdVar;

        // SSA & CFG value lowering
        private readonly Dictionary<int, SpvVal> _ssaValues = new();
        private readonly Dictionary<int, SpvPromotedSlot> _promotedVars = new();
        private readonly Dictionary<int, List<LlvmInstruction>> _phisByBlock = new();
        private readonly Dictionary<int, uint> _gepPointers = new();
        private bool _multiBlockMode;
        private uint _nextBlockVar;
        private uint _switchMergeLabel;

        private sealed record CbResource(DxilResourceDecl Decl, uint VarId, int Vec4Count);
        private sealed record SrvResource(DxilResourceDecl Decl, bool IsBufferSsbo, uint VarId, uint ImageTypeId, uint SampledImageTypeId, uint SampledCompType, bool IsTypedBuffer = false);
        private sealed record UavResource(DxilResourceDecl Decl, bool IsBufferSsbo, uint VarId, uint ImageTypeId, uint SampledCompType, bool IsTypedBuffer = false);
        private sealed record SamplerResource(DxilResourceDecl Decl, uint VarId);
        private sealed record ResolvedHandle(
            DxilResourceClass ResourceClass,
            uint Space,
            uint Slot,
            uint RangeId,
            DxilResourceKind KindHint,
            DxilComponentType CompHint,
            bool IsDynamicHeap = false,
            bool IsDynamicBinding = false,
            bool IsSamplerHeap = false,
            bool IsNonUniform = false,
            int IndexValueId = -1,
            uint BaseLowerBound = 0,
            uint StrideBytesHint = 0,
            uint SizeBytesHint = 0);

        private sealed record InputSigInfo(DxilSignatureElement Elem, uint[] RowVarIds, uint CompSpvType, bool IsBuiltIn, uint BuiltInKind);
        private sealed record OutputSigInfo(DxilSignatureElement Elem, uint[] RowGlobalVarIds, uint[] RowShadowVarIds, uint CompSpvType, bool IsBuiltIn, uint BuiltInKind);

        private enum SpvScalarKind { Float, Uint, Bool }

        private sealed record SpvVal(
            uint Id,
            SpvScalarKind ScalarKind,
            int BitWidth = 32,
            bool IsAggregate = false,
            SpvVal[]? Fields = null,
            bool IsPointer = false,
            uint PointeeSpvType = 0,
            uint StorageClass = 0);

        private sealed record SpvPromotedSlot(
            uint VarId,
            uint SpvType,
            SpvScalarKind ScalarKind,
            int BitWidth,
            SpvPromotedSlot[]? AggregateSlots = null);

        public Emitter(DxilProgram program, VulkanShaderTargetProfile profile, DxilSpirVTranslationOptions options)
        {
            _program = program;
            _mod = program.Module;
            _entry = program.EntryFunction;
            _refl = program.Reflection;
            _profile = profile;
            _options = options;
        }

        public byte[] Build()
        {
            AddCapability(CapShader);
            _glslExtId = AllocId();
            Emit(_extImports, 11, BuildExtImportOperands(_glslExtId, "GLSL.std.450"));
            Emit(_memoryModel, 14, 0u, 1u); // Logical, GLSL450

            InitCoreTypes();
            PreScanHandlesAndCapabilities();
            DeclareResources();
            DeclareWorkgroupGlobals();
            DeclareStageIo();

            uint tFn = AllocId();
            Emit(_types, 33, tFn, _tVoid);
            uint mainFn = AllocId();

            EmitFunctionBody();

            uint execModel = _refl.Stage switch
            {
                DxbcShaderStage.Vertex => 0u,
                DxbcShaderStage.Pixel => 4u,
                DxbcShaderStage.Compute => 5u,
                _ => throw new NotSupportedException($"Unsupported DXIL SPIR-V execution model for {_refl.Stage}.")
            };

            EmitEntryPoint(execModel, mainFn, "main", _interfaceVars);
            EmitExecutionModes(mainFn);

            uint entryLabel = AllocId();
            var words = new List<uint>(512)
            {
                SpirVMagic,
                _spirvVersion,
                0u,
                _nextId,
                0u
            };
            words.AddRange(_capabilities);
            words.AddRange(_extensions);
            words.AddRange(_extImports);
            words.AddRange(_memoryModel);
            words.AddRange(_entryPoints);
            words.AddRange(_executionModes);
            words.AddRange(_debug);
            words.AddRange(_annotations);
            words.AddRange(_types);

            Emit(words, 54, _tVoid, mainFn, 0u, tFn);
            Emit(words, 248, entryLabel);
            words.AddRange(_funcVars);
            words.AddRange(_funcBody);
            Emit(words, 56); // OpFunctionEnd
            words[3] = _nextId;

            var bytes = new byte[words.Count * 4];
            MemoryMarshal.AsBytes(CollectionsMarshal.AsSpan(words)).CopyTo(bytes);
            return bytes;
        }

        private void InitCoreTypes()
        {
            _tVoid = AllocId(); Emit(_types, 19, _tVoid);
            _tBool = AllocId(); Emit(_types, 20, _tBool);
            _tInt = AllocId(); Emit(_types, 21, _tInt, 32u, 1u);
            _tUint = AllocId(); Emit(_types, 21, _tUint, 32u, 0u);
            _tFloat = AllocId(); Emit(_types, 22, _tFloat, 32u);

            _tIvec2 = AllocId(); Emit(_types, 23, _tIvec2, _tInt, 2u);
            _tIvec3 = AllocId(); Emit(_types, 23, _tIvec3, _tInt, 3u);
            _tIvec4 = AllocId(); Emit(_types, 23, _tIvec4, _tInt, 4u);
            _tUvec2 = AllocId(); Emit(_types, 23, _tUvec2, _tUint, 2u);
            _tUvec3 = AllocId(); Emit(_types, 23, _tUvec3, _tUint, 3u);
            _tUvec4 = AllocId(); Emit(_types, 23, _tUvec4, _tUint, 4u);
            _tVec2 = AllocId(); Emit(_types, 23, _tVec2, _tFloat, 2u);
            _tVec3 = AllocId(); Emit(_types, 23, _tVec3, _tFloat, 3u);
            _tVec4 = AllocId(); Emit(_types, 23, _tVec4, _tFloat, 4u);

            _tSampler = AllocId(); Emit(_types, 26, _tSampler);
            _tPtrUnifSampler = GetPointerType(ScUniformConstant, _tSampler);
            _tPtrFuncFloat = GetPointerType(ScFunction, _tFloat);
            _tPtrFuncUint = GetPointerType(ScFunction, _tUint);
            _tPtrFuncInt = GetPointerType(ScFunction, _tInt);
            _tPtrFuncBool = GetPointerType(ScFunction, _tBool);
            _tPtrFuncVec4 = GetPointerType(ScFunction, _tVec4);
            _tPtrFuncIvec4 = GetPointerType(ScFunction, _tIvec4);
            _tPtrFuncUvec4 = GetPointerType(ScFunction, _tUvec4);
            _tPtrUnifVec4 = GetPointerType(ScUniform, _tVec4);
            _tPtrUnifUint = GetPointerType(ScUniform, _tUint);

            _cBoolFalse = AllocId(); Emit(_types, 42, _tBool, _cBoolFalse);
            _cBoolTrue = AllocId(); Emit(_types, 41, _tBool, _cBoolTrue);
            _cFloat0 = ConstF32(0f);
            _cFloat1 = ConstF32(1f);
            _cUint0 = ConstU32(0u);
            _cUint1 = ConstU32(1u);
            _cInt0 = ConstS32(0);

            _cVec4Zero = AllocId(); Emit(_types, 44, _tVec4, _cVec4Zero, _cFloat0, _cFloat0, _cFloat0, _cFloat0);
            _cVec4PosInit = AllocId(); Emit(_types, 44, _tVec4, _cVec4PosInit, _cFloat0, _cFloat0, _cFloat0, _cFloat1);
            _cIvec4Zero = AllocId(); Emit(_types, 44, _tIvec4, _cIvec4Zero, _cInt0, _cInt0, _cInt0, _cInt0);
            _cUvec4Zero = AllocId(); Emit(_types, 44, _tUvec4, _cUvec4Zero, _cUint0, _cUint0, _cUint0, _cUint0);
        }

        private void PreScanHandlesAndCapabilities()
        {
            foreach (var bb in _entry.BasicBlocks)
            {
                foreach (var inst in bb.Instructions)
                {
                    if (inst.InstKind != LlvmInstKind.Call) continue;
                    string callee = GetCalleeName(inst);
                    if (!callee.StartsWith("dx.op.", StringComparison.Ordinal))
                    {
                        throw new NotSupportedException($"Unsupported non-DXIL function call '{callee}' inside DXIL shader.");
                    }
                    int dxOp = GetConstantInt32(inst.OperandValueIds[0]);
                    switch (dxOp)
                    {
                        case 57: // CreateHandle(57, resClass, rangeId, index, nonUniform)
                        {
                            var cls = (DxilResourceClass)GetConstantInt32(inst.OperandValueIds[1]);
                            uint rangeId = (uint)GetConstantInt32(inst.OperandValueIds[2]);
                            var decl = FindResourceByRangeId(cls, rangeId);
                            if (decl.Space != 0)
                            {
                                throw new NotSupportedException($"DXIL resource '{decl.Name}' uses register space {decl.Space}; only register space 0 is supported.");
                            }
                            bool nonUniform = inst.OperandValueIds.Length >= 5
                                && TryGetConstantInt32(inst.OperandValueIds[4], out int nu57) && nu57 != 0;
                            if (!TryGetConstantInt32(inst.OperandValueIds[3], out int idxVal))
                            {
                                if (!_options.EnableDynamicDescriptorIndexing)
                                {
                                    throw new NotSupportedException("Dynamic or negative resource handle indexing in DXIL CreateHandle is not supported.");
                                }
                                EnsureDescriptorIndexingSupport(cls, decl.Kind, nonUniform: true);
                                _handles[inst.Id] = new ResolvedHandle(
                                    cls,
                                    decl.Space,
                                    decl.LowerBound,
                                    rangeId,
                                    decl.Kind,
                                    decl.ElementType,
                                    IsDynamicBinding: true,
                                    IsNonUniform: nonUniform || true,
                                    IndexValueId: inst.OperandValueIds[3],
                                    BaseLowerBound: decl.LowerBound,
                                    StrideBytesHint: decl.StrideBytes,
                                    SizeBytesHint: decl.SizeBytes);
                                break;
                            }
                            if (idxVal < 0)
                            {
                                throw new NotSupportedException("Dynamic or negative resource handle indexing in DXIL CreateHandle is not supported.");
                            }
                            uint index = (uint)idxVal;
                            if (decl.RangeSize != uint.MaxValue && (index < decl.LowerBound || index >= decl.LowerBound + decl.RangeSize))
                            {
                                throw new NotSupportedException($"DXIL resource handle index {index} is outside declared range [{decl.LowerBound}..{decl.LowerBound + decl.RangeSize}) for '{decl.Name}'.");
                            }
                            _handles[inst.Id] = new ResolvedHandle(cls, decl.Space, index, rangeId, decl.Kind, decl.ElementType, StrideBytesHint: decl.StrideBytes, SizeBytesHint: decl.SizeBytes);
                            break;
                        }
                        case 217: // CreateHandleFromBinding(217, ResBind{lower,upper,space,class}, index, nonUniform)
                        {
                            ParseResBindConstant(inst.OperandValueIds[1], out uint lower, out uint upper, out uint space, out var cls);
                            if (space != 0)
                            {
                                throw new NotSupportedException($"DXIL SM 6.6 resource binding uses register space {space}; only register space 0 is supported.");
                            }
                            bool nonUniform = inst.OperandValueIds.Length >= 4
                                && TryGetConstantInt32(inst.OperandValueIds[3], out int nu217) && nu217 != 0;
                            if (!TryGetConstantInt32(inst.OperandValueIds[2], out int idxVal))
                            {
                                if (!_options.EnableDynamicDescriptorIndexing)
                                {
                                    throw new NotSupportedException("Dynamic non-constant resource handle indexing in DXIL SM 6.6 CreateHandleFromBinding is not supported.");
                                }
                                var baseDecl = TryFindResourceBySlot(cls, space, lower);
                                EnsureDescriptorIndexingSupport(cls, baseDecl?.Kind ?? DxilResourceKind.Invalid, nonUniform: true);
                                _handles[inst.Id] = new ResolvedHandle(
                                    cls,
                                    space,
                                    lower,
                                    baseDecl?.RangeId ?? lower,
                                    baseDecl?.Kind ?? DxilResourceKind.Invalid,
                                    baseDecl?.ElementType ?? DxilComponentType.F32,
                                    IsDynamicBinding: true,
                                    IsNonUniform: nonUniform || true,
                                    IndexValueId: inst.OperandValueIds[2],
                                    BaseLowerBound: lower,
                                    StrideBytesHint: baseDecl?.StrideBytes ?? 0u,
                                    SizeBytesHint: baseDecl?.SizeBytes ?? 0u);
                                break;
                            }
                            if (idxVal < 0)
                            {
                                throw new NotSupportedException("Dynamic non-constant resource handle indexing in DXIL SM 6.6 CreateHandleFromBinding is not supported.");
                            }
                            uint index = (uint)idxVal;
                            if (index < lower || index > upper)
                            {
                                throw new NotSupportedException($"DXIL SM 6.6 resource handle index {index} is outside declared binding range [{lower}..{upper}].");
                            }
                            var decl = TryFindResourceBySlot(cls, space, index);
                            _handles[inst.Id] = new ResolvedHandle(
                                cls,
                                space,
                                index,
                                decl?.RangeId ?? index,
                                decl?.Kind ?? DxilResourceKind.Invalid,
                                decl?.ElementType ?? DxilComponentType.F32,
                                StrideBytesHint: decl?.StrideBytes ?? 0u,
                                SizeBytesHint: decl?.SizeBytes ?? 0u);
                            break;
                        }
                        case 218: // CreateHandleFromHeap(218, index, samplerHeap, nonUniform)
                        {
                            bool isSampler = inst.OperandValueIds.Length >= 3
                                && TryGetConstantInt32(inst.OperandValueIds[2], out int sv) && sv != 0;
                            bool isNonUniform = inst.OperandValueIds.Length >= 4
                                && TryGetConstantInt32(inst.OperandValueIds[3], out int nu) && nu != 0;
                            string heapKind = isSampler ? "SamplerDescriptorHeap" : "ResourceDescriptorHeap";
                            if (!_options.EnableDynamicDescriptorIndexing)
                            {
                                throw new NotSupportedException(
                                    $"DXIL SM 6.6 CreateHandleFromHeap ({heapKind}) requires dynamic descriptor heap indexing (UsesDynamicDescriptorHeaps=true) and is not supported when descriptor indexing is disabled on the target Vulkan profile.");
                            }

                            int indexValId = inst.OperandValueIds[1];
                            bool dynamicIdx = !TryGetConstantInt32(indexValId, out int constHeapIdx);
                            bool nonUniformEffective = isNonUniform || dynamicIdx;
                            var initialCls = isSampler ? DxilResourceClass.Sampler : DxilResourceClass.Srv;
                            var initialKind = isSampler ? DxilResourceKind.Sampler : DxilResourceKind.Invalid;
                            AddExtension("SPV_EXT_descriptor_indexing");
                            AddCapability(CapRuntimeDescriptorArray);
                            if (nonUniformEffective) AddCapability(CapShaderNonUniform);
                            if (isSampler)
                            {
                                EnsureDescriptorIndexingSupport(DxilResourceClass.Sampler, DxilResourceKind.Sampler, nonUniformEffective);
                            }
                            _handles[inst.Id] = new ResolvedHandle(
                                initialCls,
                                Space: isSampler ? 2u : 1u,
                                Slot: dynamicIdx ? 0u : (uint)Math.Max(0, constHeapIdx),
                                RangeId: uint.MaxValue,
                                KindHint: initialKind,
                                CompHint: DxilComponentType.F32,
                                IsDynamicHeap: true,
                                IsSamplerHeap: isSampler,
                                IsNonUniform: nonUniformEffective,
                                IndexValueId: indexValId);
                            break;
                        }
                        case 110: // WaveIsFirstLane
                        case 111: // WaveGetLaneIndex
                        case 112: // WaveGetLaneCount
                        {
                            EnsureSubgroupSupport(CapGroupNonUniform);
                            break;
                        }
                        case 113: // WaveAnyTrue
                        case 114: // WaveAllTrue
                        case 115: // WaveActiveAllEqual
                        {
                            EnsureSubgroupSupport(CapGroupNonUniformVote);
                            break;
                        }
                        case 116: // WaveActiveBallot
                        case 118: // WaveReadLaneFirst
                        {
                            EnsureSubgroupSupport(CapGroupNonUniformBallot);
                            break;
                        }
                        case 117: // WaveReadLaneAt
                        {
                            EnsureSubgroupSupport(CapGroupNonUniformShuffle);
                            break;
                        }
                        case 119: // WaveActiveOp
                        case 120: // WaveActiveBit
                        case 121: // WavePrefixOp
                        {
                            EnsureSubgroupSupport(CapGroupNonUniformArithmetic);
                            break;
                        }
                        case 122: // QuadReadLaneAt
                        case 123: // QuadOp
                        {
                            EnsureSubgroupSupport(CapGroupNonUniformQuad);
                            break;
                        }
                        case 216: // AnnotateHandle(216, handle, ResourceProperties{prop0, prop1})
                        {
                            int srcHandleId = inst.OperandValueIds[1];
                            if (!_handles.TryGetValue(srcHandleId, out var srcHandle))
                            {
                                throw new InvalidDataException("DXIL AnnotateHandle references an unresolved resource handle.");
                            }
                            ParseResourcePropertiesConstant(inst.OperandValueIds[2], out uint prop0, out uint prop1);
                            var kindHint = (DxilResourceKind)(prop0 & 0xFFu);
                            bool isUavProp = (prop0 & 0x1000u) != 0;
                            var resolvedKind = kindHint != DxilResourceKind.Invalid ? kindHint : srcHandle.KindHint;
                            var resolvedClass = srcHandle.ResourceClass;
                            if (srcHandle.IsDynamicHeap)
                            {
                                resolvedClass = resolvedKind switch
                                {
                                    DxilResourceKind.Sampler => DxilResourceClass.Sampler,
                                    DxilResourceKind.CBuffer => DxilResourceClass.CBuffer,
                                    _ => isUavProp ? DxilResourceClass.Uav : DxilResourceClass.Srv
                                };
                                if (resolvedClass == DxilResourceClass.Uav && _refl.Stage == DxbcShaderStage.Pixel && !_profile.SupportsFragmentStoresAndAtomics)
                                {
                                    throw new NotSupportedException("DXIL pixel shader UAV writes via ResourceDescriptorHeap require Vulkan fragmentStoresAndAtomics support.");
                                }
                            }

                            var compHint = srcHandle.CompHint;
                            uint strideHint = srcHandle.StrideBytesHint;
                            uint sizeHint = srcHandle.SizeBytesHint;
                            if (resolvedKind == DxilResourceKind.StructuredBuffer)
                            {
                                if (prop1 > 0) strideHint = prop1;
                            }
                            else if (resolvedKind == DxilResourceKind.CBuffer)
                            {
                                if (prop1 > 0) sizeHint = prop1;
                            }
                            else if (resolvedKind is not (DxilResourceKind.Sampler or DxilResourceKind.RawBuffer or DxilResourceKind.Invalid))
                            {
                                var parsedComp = (DxilComponentType)(prop1 & 0xFFu);
                                if (parsedComp != DxilComponentType.Invalid) compHint = parsedComp;
                            }

                            if (srcHandle.IsDynamicHeap || srcHandle.IsDynamicBinding)
                            {
                                EnsureDescriptorIndexingSupport(resolvedClass, resolvedKind, srcHandle.IsNonUniform);
                            }

                            _handles[inst.Id] = srcHandle with
                            {
                                ResourceClass = resolvedClass,
                                KindHint = resolvedKind,
                                CompHint = compHint,
                                StrideBytesHint = strideHint,
                                SizeBytesHint = sizeHint
                            };
                            break;
                        }
                        case 72: // GetDimensions
                            AddCapability(CapImageQuery);
                            break;
                        case 83: // DerivCoarseX
                        case 84: // DerivCoarseY
                        case 85: // DerivFineX
                        case 86: // DerivFineY
                            AddCapability(CapDerivativeControl);
                            break;
                        case 66: // TextureLoad
                        {
                            if (_handles.TryGetValue(inst.OperandValueIds[1], out var h) && h.ResourceClass == DxilResourceClass.Uav)
                            {
                                AddCapability(CapStorageImageReadWithoutFormat);
                            }
                            break;
                        }
                        case 67: // TextureStore
                            AddCapability(CapStorageImageWriteWithoutFormat);
                            break;
                        case 68: // BufferLoad
                        {
                            if (_handles.TryGetValue(inst.OperandValueIds[1], out var h) && h.ResourceClass == DxilResourceClass.Uav && h.KindHint == DxilResourceKind.TypedBuffer)
                            {
                                AddCapability(CapStorageImageReadWithoutFormat);
                            }
                            break;
                        }
                        case 69: // BufferStore
                        {
                            if (_handles.TryGetValue(inst.OperandValueIds[1], out var h) && h.ResourceClass == DxilResourceClass.Uav && h.KindHint == DxilResourceKind.TypedBuffer)
                            {
                                AddCapability(CapStorageImageWriteWithoutFormat);
                            }
                            break;
                        }
                    }
                }
            }
        }

        private void DeclareResources()
        {
            // Constant buffers (bank 0)
            foreach (var cb in _refl.ConstantBuffers)
            {
                if (IsDynamicallyIndexedBinding(DxilResourceClass.CBuffer, cb.Space, cb.LowerBound, cb.RangeSize))
                {
                    if (cb.Space != 0)
                    {
                        throw new NotSupportedException($"DXIL resource '{cb.Name}' in register space {cb.Space} is not supported (only space 0).");
                    }
                    continue;
                }
                ValidateResourceRange(cb);
                ulong vec4CountU = ((ulong)cb.SizeBytes + 15UL) / 16UL;
                if (vec4CountU > 16_777_216UL)
                {
                    throw new InvalidDataException($"DXIL constant buffer '{cb.Name}' vec4 count {vec4CountU} exceeds safety bound.");
                }
                int vec4Count = Math.Max(1, (int)vec4CountU);
                for (uint i = 0; i < cb.RangeSize; i++)
                {
                    uint slot = cb.LowerBound + i;
                    uint arrType = GetArrayType(_tVec4, (uint)vec4Count, arrayStride: 16u);
                    uint structType = AllocId();
                    Emit(_types, 30, structType, arrType);
                    Decorate(structType, DecBlock);
                    MemberDecorate(structType, 0u, DecOffset, 0u);
                    uint ptrStruct = GetPointerType(ScUniform, structType);
                    uint varId = AllocId();
                    Emit(_types, 59, ptrStruct, varId, ScUniform);
                    EmitName(varId, $"cb{slot}_0");
                    Decorate(varId, DecDescriptorSet, 0u);
                    Decorate(varId, DecBinding, (uint)VulkanDxbcToSpirVTranslator.ComputeDxbcBinding(_refl.Stage, 0, SafeSlotInt(slot, "CBuffer")));
                    var res = new CbResource(cb, varId, vec4Count);
                    if (i == 0) _cbByRangeId[cb.RangeId] = res;
                    _cbBySlot[(cb.Space, slot)] = res;
                }
            }

            // SRVs (bank 1)
            foreach (var srv in _refl.ShaderResourceViews)
            {
                if (IsDynamicallyIndexedBinding(DxilResourceClass.Srv, srv.Space, srv.LowerBound, srv.RangeSize))
                {
                    if (srv.Space != 0)
                    {
                        throw new NotSupportedException($"DXIL resource '{srv.Name}' in register space {srv.Space} is not supported (only space 0).");
                    }
                    continue;
                }
                ValidateResourceRange(srv);
                bool isTypedBuf = srv.Kind == DxilResourceKind.TypedBuffer;
                if (isTypedBuf && !_options.EnableTypedBuffers)
                {
                    throw new NotSupportedException($"DXIL typed buffer SRV '{srv.Name}' (Buffer<T>) is not supported; only StructuredBuffer, ByteAddressBuffer/RawBuffer, and textures are supported.");
                }
                bool isBuf = srv.Kind is DxilResourceKind.StructuredBuffer or DxilResourceKind.RawBuffer;
                for (uint i = 0; i < srv.RangeSize; i++)
                {
                    uint slot = srv.LowerBound + i;
                    uint binding = (uint)VulkanDxbcToSpirVTranslator.ComputeDxbcBinding(_refl.Stage, 1, SafeSlotInt(slot, "SRV"));
                    SrvResource res;
                    if (isBuf)
                    {
                        uint varId = DeclareSsboVariable(binding, $"t{slot}", nonWritable: true);
                        res = new SrvResource(srv, IsBufferSsbo: true, varId, 0u, 0u, _tUint);
                    }
                    else if (isTypedBuf)
                    {
                        AddCapability(CapSampledBuffer);
                        uint sampledType = MapComponentSpvType(srv.ElementType);
                        uint imgType = GetImageType(sampledType, dim: 5u, depth: 0u, arrayed: 0u, ms: 0u, sampled: 1u, format: 0u);
                        uint ptrImg = GetPointerType(ScUniformConstant, imgType);
                        uint varId = AllocId();
                        Emit(_types, 59, ptrImg, varId, ScUniformConstant);
                        EmitName(varId, $"t{slot}");
                        Decorate(varId, DecDescriptorSet, 0u);
                        Decorate(varId, DecBinding, binding);
                        res = new SrvResource(srv, IsBufferSsbo: false, varId, imgType, 0u, sampledType, IsTypedBuffer: true);
                    }
                    else
                    {
                        var (dim, arrayed, ms) = MapImageDimension(srv.Kind, isStorage: false);
                        uint sampledType = MapComponentSpvType(srv.ElementType);
                        uint imgType = GetImageType(sampledType, dim, depth: 0u, arrayed, ms, sampled: 1u, format: 0u);
                        uint sampImgType = GetSampledImageType(imgType);
                        uint ptrImg = GetPointerType(ScUniformConstant, imgType);
                        uint varId = AllocId();
                        Emit(_types, 59, ptrImg, varId, ScUniformConstant);
                        EmitName(varId, $"t{slot}");
                        Decorate(varId, DecDescriptorSet, 0u);
                        Decorate(varId, DecBinding, binding);
                        res = new SrvResource(srv, IsBufferSsbo: false, varId, imgType, sampImgType, sampledType);
                    }
                    if (i == 0) _srvByRangeId[srv.RangeId] = res;
                    _srvBySlot[(srv.Space, slot)] = res;
                }
            }

            // Samplers (bank 2)
            foreach (var samp in _refl.Samplers)
            {
                if (IsDynamicallyIndexedBinding(DxilResourceClass.Sampler, samp.Space, samp.LowerBound, samp.RangeSize))
                {
                    if (samp.Space != 0)
                    {
                        throw new NotSupportedException($"DXIL resource '{samp.Name}' in register space {samp.Space} is not supported (only space 0).");
                    }
                    continue;
                }
                ValidateResourceRange(samp);
                for (uint i = 0; i < samp.RangeSize; i++)
                {
                    uint slot = samp.LowerBound + i;
                    uint binding = (uint)VulkanDxbcToSpirVTranslator.ComputeDxbcBinding(_refl.Stage, 2, SafeSlotInt(slot, "Sampler"));
                    uint varId = AllocId();
                    Emit(_types, 59, _tPtrUnifSampler, varId, ScUniformConstant);
                    EmitName(varId, $"s{slot}");
                    Decorate(varId, DecDescriptorSet, 0u);
                    Decorate(varId, DecBinding, binding);
                    var res = new SamplerResource(samp, varId);
                    if (i == 0) _samplerByRangeId[samp.RangeId] = res;
                    _samplerBySlot[(samp.Space, slot)] = res;
                }
            }

            // UAVs (bank 3)
            if (_refl.UnorderedAccessViews.Count > 0 && _refl.Stage == DxbcShaderStage.Pixel && !_profile.SupportsFragmentStoresAndAtomics)
            {
                throw new NotSupportedException("DXIL pixel shader UAV writes require Vulkan fragmentStoresAndAtomics support.");
            }
            foreach (var uav in _refl.UnorderedAccessViews)
            {
                if (IsDynamicallyIndexedBinding(DxilResourceClass.Uav, uav.Space, uav.LowerBound, uav.RangeSize))
                {
                    if (uav.Space != 0)
                    {
                        throw new NotSupportedException($"DXIL resource '{uav.Name}' in register space {uav.Space} is not supported (only space 0).");
                    }
                    continue;
                }
                ValidateResourceRange(uav);
                bool isTypedBuf = uav.Kind == DxilResourceKind.TypedBuffer;
                if (isTypedBuf && !_options.EnableTypedBuffers)
                {
                    throw new NotSupportedException($"DXIL typed buffer UAV '{uav.Name}' (RWBuffer<T>) is not supported; only RWStructuredBuffer, RWByteAddressBuffer/RawBuffer, and RWTextures are supported.");
                }
                bool isBuf = uav.Kind is DxilResourceKind.StructuredBuffer or DxilResourceKind.RawBuffer;
                for (uint i = 0; i < uav.RangeSize; i++)
                {
                    uint slot = uav.LowerBound + i;
                    uint binding = (uint)VulkanDxbcToSpirVTranslator.ComputeDxbcBinding(_refl.Stage, 3, SafeSlotInt(slot, "UAV"));
                    UavResource res;
                    if (isBuf)
                    {
                        uint varId = DeclareSsboVariable(binding, $"u{slot}", nonWritable: false);
                        res = new UavResource(uav, IsBufferSsbo: true, varId, 0u, _tUint);
                    }
                    else if (isTypedBuf)
                    {
                        AddCapability(CapImageBuffer);
                        uint sampledType = MapComponentSpvType(uav.ElementType);
                        uint imgType = GetImageType(sampledType, dim: 5u, depth: 0u, arrayed: 0u, ms: 0u, sampled: 2u, format: 0u);
                        uint ptrImg = GetPointerType(ScUniformConstant, imgType);
                        uint varId = AllocId();
                        Emit(_types, 59, ptrImg, varId, ScUniformConstant);
                        EmitName(varId, $"u{slot}");
                        Decorate(varId, DecDescriptorSet, 0u);
                        Decorate(varId, DecBinding, binding);
                        res = new UavResource(uav, IsBufferSsbo: false, varId, imgType, sampledType, IsTypedBuffer: true);
                    }
                    else
                    {
                        var (dim, arrayed, ms) = MapImageDimension(uav.Kind, isStorage: true);
                        uint sampledType = MapComponentSpvType(uav.ElementType);
                        uint imgType = GetImageType(sampledType, dim, depth: 0u, arrayed, ms, sampled: 2u, format: 0u);
                        uint ptrImg = GetPointerType(ScUniformConstant, imgType);
                        uint varId = AllocId();
                        Emit(_types, 59, ptrImg, varId, ScUniformConstant);
                        EmitName(varId, $"u{slot}");
                        Decorate(varId, DecDescriptorSet, 0u);
                        Decorate(varId, DecBinding, binding);
                        res = new UavResource(uav, IsBufferSsbo: false, varId, imgType, sampledType);
                    }
                    if (i == 0) _uavByRangeId[uav.RangeId] = res;
                    _uavBySlot[(uav.Space, slot)] = res;
                }
            }
        }

        private bool IsDynamicallyIndexedBinding(DxilResourceClass cls, uint space, uint lowerBound, uint rangeSize)
        {
            if (!_options.EnableDynamicDescriptorIndexing) return false;
            foreach (var h in _handles.Values)
            {
                if (!h.IsDynamicBinding || h.ResourceClass != cls || h.Space != space) continue;
                if (h.BaseLowerBound == lowerBound || (rangeSize == uint.MaxValue && h.BaseLowerBound >= lowerBound))
                {
                    return true;
                }
            }
            return false;
        }

        private void ValidateResourceRange(DxilResourceDecl decl)
        {
            if (decl.Space != 0)
            {
                throw new NotSupportedException($"DXIL resource '{decl.Name}' in register space {decl.Space} is not supported (only space 0).");
            }
            if (decl.RangeSize == 0 || decl.RangeSize == uint.MaxValue)
            {
                throw new NotSupportedException($"DXIL unbounded descriptor array '{decl.Name}' is not supported.");
            }
            if (decl.LowerBound + decl.RangeSize > 256u)
            {
                throw new NotSupportedException($"DXIL resource '{decl.Name}' register range [{decl.LowerBound}..{decl.LowerBound + decl.RangeSize}) exceeds supported Vulkan binding bank range [0, 256).");
            }
        }

        private uint DeclareSsboVariable(uint binding, string name, bool nonWritable)
        {
            uint rtArr = AllocId();
            Emit(_types, 29, rtArr, _tUint);
            Decorate(rtArr, DecArrayStride, 4u);
            uint ssboStruct = AllocId();
            Emit(_types, 30, ssboStruct, rtArr);
            Decorate(ssboStruct, DecBufferBlock);
            MemberDecorate(ssboStruct, 0u, DecOffset, 0u);
            if (nonWritable) MemberDecorate(ssboStruct, 0u, DecNonWritable);
            uint ptrSsbo = GetPointerType(ScUniform, ssboStruct);
            uint varId = AllocId();
            Emit(_types, 59, ptrSsbo, varId, ScUniform);
            EmitName(varId, name);
            Decorate(varId, DecDescriptorSet, 0u);
            Decorate(varId, DecBinding, binding);
            return varId;
        }

        private void DeclareWorkgroupGlobals()
        {
            foreach (var gv in _mod.Globals)
            {
                if (gv.AddressSpace != 3) continue; // Only groupshared (addrspace 3)
                uint pointeeSpv = ConvertLlvmTypeToSpvMemoryType(gv.PointeeTypeId);
                uint ptrType = GetPointerType(ScWorkgroup, pointeeSpv);
                uint varId = AllocId();
                Emit(_types, 59, ptrType, varId, ScWorkgroup);
                _memVars[gv.Id] = (varId, pointeeSpv, gv.PointeeTypeId, ScWorkgroup);
            }
        }

        private uint ConvertLlvmTypeToSpvMemoryType(int llvmTypeId)
        {
            if (_llvmTypeToSpv.TryGetValue(llvmTypeId, out uint cached)) return cached;
            var ty = _mod.GetType(llvmTypeId);
            uint res = ty.Kind switch
            {
                LlvmTypeKind.Float or LlvmTypeKind.Half => _tFloat,
                LlvmTypeKind.Integer => ty.BitWidth == 1 ? _tBool : (ty.BitWidth <= 32 ? _tUint : throw new NotSupportedException($"Unsupported {ty.BitWidth}-bit integer in DXIL memory type.")),
                LlvmTypeKind.Vector => MapVectorSpvType(ConvertLlvmTypeToSpvMemoryType(ty.ElementTypeId), (int)ty.ElementCount),
                LlvmTypeKind.Array => GetArrayType(
                    ConvertLlvmTypeToSpvMemoryType(ty.ElementTypeId),
                    ty.ElementCount is > 0 and <= uint.MaxValue
                        ? (uint)ty.ElementCount
                        : throw new InvalidDataException($"Invalid DXIL array element count {ty.ElementCount}.")),
                LlvmTypeKind.Struct => BuildSpvStructType(ty),
                _ => throw new NotSupportedException($"Unsupported LLVM memory type kind '{ty.Kind}' in DXIL.")
            };
            _llvmTypeToSpv[llvmTypeId] = res;
            return res;
        }

        private uint BuildSpvStructType(LlvmType ty)
        {
            uint[] fields = new uint[ty.MemberTypeIds.Length];
            for (int i = 0; i < fields.Length; i++)
            {
                fields[i] = ConvertLlvmTypeToSpvMemoryType(ty.MemberTypeIds[i]);
            }
            uint id = AllocId();
            var ops = new uint[1 + fields.Length];
            ops[0] = id;
            fields.CopyTo(ops, 1);
            Emit(_types, 30, ops);
            return id;
        }

        private uint MapVectorSpvType(uint elemSpvType, int count)
        {
            if (elemSpvType == _tFloat)
            {
                return count switch { 2 => _tVec2, 3 => _tVec3, 4 => _tVec4, _ => throw new NotSupportedException($"Unsupported float vector width {count}.") };
            }
            if (elemSpvType == _tUint)
            {
                return count switch { 2 => _tUvec2, 3 => _tUvec3, 4 => _tUvec4, _ => throw new NotSupportedException($"Unsupported uint vector width {count}.") };
            }
            if (elemSpvType == _tInt)
            {
                return count switch { 2 => _tIvec2, 3 => _tIvec3, 4 => _tIvec4, _ => throw new NotSupportedException($"Unsupported int vector width {count}.") };
            }
            throw new NotSupportedException($"Unsupported SPIR-V vector element type {elemSpvType}.");
        }

        private void DeclareStageIo()
        {
            switch (_refl.Stage)
            {
                case DxbcShaderStage.Vertex:
                    DeclareVertexIo();
                    break;
                case DxbcShaderStage.Pixel:
                    DeclarePixelIo();
                    break;
                case DxbcShaderStage.Compute:
                    DeclareComputeIo();
                    break;
            }
        }

        private void DeclareVertexIo()
        {
            var locVars = new Dictionary<int, (uint VarId, uint CompType)>();
            foreach (var elem in _refl.Inputs)
            {
                if (elem.SemanticKind == DxilSemanticKind.VertexID || elem.SemanticName.Equals("SV_VertexID", StringComparison.OrdinalIgnoreCase))
                {
                    if (_vsVertexIndexVar == 0) _vsVertexIndexVar = DeclareBuiltInInput(_tUint, BuiltInVertexIndex);
                    _inputSigs[elem.Id] = new InputSigInfo(elem, [_vsVertexIndexVar], _tUint, true, BuiltInVertexIndex);
                    continue;
                }
                if (elem.SemanticKind == DxilSemanticKind.InstanceID || elem.SemanticName.Equals("SV_InstanceID", StringComparison.OrdinalIgnoreCase))
                {
                    if (_vsInstanceIndexVar == 0) _vsInstanceIndexVar = DeclareBuiltInInput(_tUint, BuiltInInstanceIndex);
                    _inputSigs[elem.Id] = new InputSigInfo(elem, [_vsInstanceIndexVar], _tUint, true, BuiltInInstanceIndex);
                    continue;
                }
                int rows = Math.Max(1, elem.Rows);
                uint compType = MapComponentSpvType(elem.ComponentType);
                var rowVars = new uint[rows];
                for (int r = 0; r < rows; r++)
                {
                    int loc = checked(Math.Max(0, elem.StartRow) + r);
                    if (!locVars.TryGetValue(loc, out var existing))
                    {
                        uint vecType = Vec4ForComp(compType);
                        uint ptrIn = GetPointerType(ScInput, vecType);
                        uint varId = AllocId();
                        Emit(_types, 59, ptrIn, varId, ScInput);
                        int semIdx = elem.SemanticIndices.Length > r
                            ? elem.SemanticIndices[r]
                            : (elem.SemanticIndices.Length > 0 ? elem.SemanticIndices[0] + r : r);
                        EmitName(varId, $"in_{elem.SemanticName}{semIdx}");
                        Decorate(varId, DecLocation, (uint)loc);
                        _interfaceVars.Add(varId);
                        existing = (varId, compType);
                        locVars[loc] = existing;
                    }
                    rowVars[r] = existing.VarId;
                    compType = existing.CompType;
                }
                _inputSigs[elem.Id] = new InputSigInfo(elem, rowVars, compType, false, 0u);
            }

            // gl_PerVertex for SV_Position
            uint perVertStruct = AllocId();
            Emit(_types, 30, perVertStruct, _tVec4);
            Decorate(perVertStruct, DecBlock);
            MemberDecorate(perVertStruct, 0u, DecBuiltIn, BuiltInPosition);
            uint ptrPerVert = GetPointerType(ScOutput, perVertStruct);
            _vsPerVertexVar = AllocId();
            Emit(_types, 59, ptrPerVert, _vsPerVertexVar, ScOutput);
            _interfaceVars.Add(_vsPerVertexVar);
            _vsPosShadowVar = AllocFuncVar(_tVec4, _cVec4PosInit);

            var outLocVars = new Dictionary<int, (uint GlobalId, uint ShadowId, uint CompType)>();
            foreach (var elem in _refl.Outputs)
            {
                if (elem.SemanticKind == DxilSemanticKind.Position || elem.SemanticName.Equals("SV_Position", StringComparison.OrdinalIgnoreCase))
                {
                    _outputSigs[elem.Id] = new OutputSigInfo(elem, [_vsPerVertexVar], [_vsPosShadowVar], _tFloat, true, BuiltInPosition);
                    continue;
                }
                if (elem.SemanticKind == DxilSemanticKind.RenderTargetArrayIndex || elem.SemanticName.Equals("SV_RenderTargetArrayIndex", StringComparison.OrdinalIgnoreCase))
                {
                    if (_outLayerVar == 0)
                    {
                        if (_profile.MaxSpirVVersion >= SpirVVersion15)
                        {
                            RequireSpirVVersion(SpirVVersion15);
                            AddCapability(CapShaderLayer);
                        }
                        else
                        {
                            AddExtension("SPV_EXT_shader_viewport_index_layer");
                            AddCapability(CapShaderViewportIndexLayerEXT);
                        }
                        _outLayerVar = DeclareBuiltInOutput(_tInt, BuiltInLayer);
                        _outLayerShadowVar = AllocFuncVar(_tInt, _cInt0);
                    }
                    _outputSigs[elem.Id] = new OutputSigInfo(elem, [_outLayerVar], [_outLayerShadowVar], _tInt, true, BuiltInLayer);
                    continue;
                }
                if (elem.SemanticKind == DxilSemanticKind.ViewportArrayIndex || elem.SemanticName.Equals("SV_ViewportArrayIndex", StringComparison.OrdinalIgnoreCase))
                {
                    if (_outViewportVar == 0)
                    {
                        if (_profile.MaxSpirVVersion >= SpirVVersion15)
                        {
                            RequireSpirVVersion(SpirVVersion15);
                            AddCapability(CapShaderViewportIndex);
                        }
                        else
                        {
                            AddExtension("SPV_EXT_shader_viewport_index_layer");
                            AddCapability(CapShaderViewportIndexLayerEXT);
                        }
                        _outViewportVar = DeclareBuiltInOutput(_tInt, BuiltInViewportIndex);
                        _outViewportShadowVar = AllocFuncVar(_tInt, _cInt0);
                    }
                    _outputSigs[elem.Id] = new OutputSigInfo(elem, [_outViewportVar], [_outViewportShadowVar], _tInt, true, BuiltInViewportIndex);
                    continue;
                }

                int rows = Math.Max(1, elem.Rows);
                uint compType = MapComponentSpvType(elem.ComponentType);
                var rowGlobals = new uint[rows];
                var rowShadows = new uint[rows];
                for (int r = 0; r < rows; r++)
                {
                    int loc = checked(Math.Max(0, elem.StartRow) + r);
                    if (!outLocVars.TryGetValue(loc, out var existing))
                    {
                        uint vecType = Vec4ForComp(compType);
                        uint ptrOut = GetPointerType(ScOutput, vecType);
                        uint globalVar = AllocId();
                        Emit(_types, 59, ptrOut, globalVar, ScOutput);
                        Decorate(globalVar, DecLocation, (uint)loc);
                        if (compType != _tFloat) Decorate(globalVar, DecFlat);
                        _interfaceVars.Add(globalVar);
                        uint shadowVar = AllocFuncVar(vecType, ZeroVec4ForComp(compType));
                        existing = (globalVar, shadowVar, compType);
                        outLocVars[loc] = existing;
                    }
                    rowGlobals[r] = existing.GlobalId;
                    rowShadows[r] = existing.ShadowId;
                    compType = existing.CompType;
                }
                _outputSigs[elem.Id] = new OutputSigInfo(elem, rowGlobals, rowShadows, compType, false, 0u);
            }
        }

        private void DeclarePixelIo()
        {
            var inLocVars = new Dictionary<int, (uint VarId, uint CompType)>();
            foreach (var elem in _refl.Inputs)
            {
                if (elem.SemanticKind == DxilSemanticKind.Position || elem.SemanticName.Equals("SV_Position", StringComparison.OrdinalIgnoreCase))
                {
                    if (_psFragCoordVar == 0) _psFragCoordVar = DeclareBuiltInInput(_tVec4, BuiltInFragCoord);
                    _inputSigs[elem.Id] = new InputSigInfo(elem, [_psFragCoordVar], _tFloat, true, BuiltInFragCoord);
                    continue;
                }
                if (elem.SemanticKind == DxilSemanticKind.IsFrontFace || elem.SemanticName.Equals("SV_IsFrontFace", StringComparison.OrdinalIgnoreCase))
                {
                    if (_psFrontFacingVar == 0) _psFrontFacingVar = DeclareBuiltInInput(_tBool, BuiltInFrontFacing);
                    _inputSigs[elem.Id] = new InputSigInfo(elem, [_psFrontFacingVar], _tBool, true, BuiltInFrontFacing);
                    continue;
                }
                if (elem.SemanticKind == DxilSemanticKind.SampleIndex || elem.SemanticName.Equals("SV_SampleIndex", StringComparison.OrdinalIgnoreCase))
                {
                    AddCapability(CapSampleRateShading);
                    if (_psSampleIdVar == 0) _psSampleIdVar = DeclareBuiltInInput(_tInt, BuiltInSampleId);
                    _inputSigs[elem.Id] = new InputSigInfo(elem, [_psSampleIdVar], _tInt, true, BuiltInSampleId);
                    continue;
                }
                if (elem.SemanticKind == DxilSemanticKind.PrimitiveID || elem.SemanticName.Equals("SV_PrimitiveID", StringComparison.OrdinalIgnoreCase))
                {
                    AddCapability(CapGeometry);
                    if (_psPrimIdVar == 0) _psPrimIdVar = DeclareBuiltInInput(_tInt, BuiltInPrimitiveId);
                    _inputSigs[elem.Id] = new InputSigInfo(elem, [_psPrimIdVar], _tInt, true, BuiltInPrimitiveId);
                    continue;
                }

                int rows = Math.Max(1, elem.Rows);
                uint compType = MapComponentSpvType(elem.ComponentType);
                var rowVars = new uint[rows];
                for (int r = 0; r < rows; r++)
                {
                    int loc = checked(Math.Max(0, elem.StartRow) + r);
                    if (!inLocVars.TryGetValue(loc, out var existing))
                    {
                        uint vecType = Vec4ForComp(compType);
                        uint ptrIn = GetPointerType(ScInput, vecType);
                        uint varId = AllocId();
                        Emit(_types, 59, ptrIn, varId, ScInput);
                        Decorate(varId, DecLocation, (uint)loc);
                        ApplyInterpolationDecorations(varId, elem.InterpMode, compType);
                        _interfaceVars.Add(varId);
                        existing = (varId, compType);
                        inLocVars[loc] = existing;
                    }
                    rowVars[r] = existing.VarId;
                    compType = existing.CompType;
                }
                _inputSigs[elem.Id] = new InputSigInfo(elem, rowVars, compType, false, 0u);
            }

            var outTargetVars = new Dictionary<int, (uint GlobalId, uint ShadowId, uint CompType)>();
            foreach (var elem in _refl.Outputs)
            {
                if (elem.SemanticKind is DxilSemanticKind.Depth or DxilSemanticKind.DepthLessEqual or DxilSemanticKind.DepthGreaterEqual
                    || elem.SemanticName.Equals("SV_Depth", StringComparison.OrdinalIgnoreCase)
                    || elem.SemanticName.Equals("SV_DepthLessEqual", StringComparison.OrdinalIgnoreCase)
                    || elem.SemanticName.Equals("SV_DepthGreaterEqual", StringComparison.OrdinalIgnoreCase))
                {
                    if (_psDepthVar == 0)
                    {
                        _psDepthVar = DeclareBuiltInOutput(_tFloat, BuiltInFragDepth);
                        _psDepthShadowVar = AllocFuncVar(_tFloat, _cFloat0);
                    }
                    _psDepthMode = elem.SemanticKind switch
                    {
                        DxilSemanticKind.DepthGreaterEqual => 14u,
                        DxilSemanticKind.DepthLessEqual => 15u,
                        _ => 12u
                    };
                    _outputSigs[elem.Id] = new OutputSigInfo(elem, [_psDepthVar], [_psDepthShadowVar], _tFloat, true, BuiltInFragDepth);
                    continue;
                }

                int rows = Math.Max(1, elem.Rows);
                uint compType = MapComponentSpvType(elem.ComponentType);
                var rowGlobals = new uint[rows];
                var rowShadows = new uint[rows];
                for (int r = 0; r < rows; r++)
                {
                    int targetIdx = elem.SemanticIndices.Length > r
                        ? elem.SemanticIndices[r]
                        : (elem.SemanticIndices.Length > 0 ? elem.SemanticIndices[0] + r : checked(Math.Max(0, elem.StartRow) + r));
                    if (!outTargetVars.TryGetValue(targetIdx, out var existing))
                    {
                        uint vecType = Vec4ForComp(compType);
                        uint ptrOut = GetPointerType(ScOutput, vecType);
                        uint globalVar = AllocId();
                        Emit(_types, 59, ptrOut, globalVar, ScOutput);
                        EmitName(globalVar, $"out_SV_Target{targetIdx}");
                        Decorate(globalVar, DecLocation, (uint)targetIdx);
                        _interfaceVars.Add(globalVar);
                        uint shadowVar = AllocFuncVar(vecType, ZeroVec4ForComp(compType));
                        existing = (globalVar, shadowVar, compType);
                        outTargetVars[targetIdx] = existing;
                    }
                    rowGlobals[r] = existing.GlobalId;
                    rowShadows[r] = existing.ShadowId;
                    compType = existing.CompType;
                }
                _outputSigs[elem.Id] = new OutputSigInfo(elem, rowGlobals, rowShadows, compType, false, 0u);
            }
        }

        private void DeclareComputeIo()
        {
            _csGlobalIdVar = DeclareBuiltInInput(_tUvec3, BuiltInGlobalInvocationId);
            _csWorkgroupIdVar = DeclareBuiltInInput(_tUvec3, BuiltInWorkgroupId);
            _csLocalIdVar = DeclareBuiltInInput(_tUvec3, BuiltInLocalInvocationId);
            _csLocalIndexVar = DeclareBuiltInInput(_tUint, BuiltInLocalInvocationIndex);
        }

        private void ApplyInterpolationDecorations(uint varId, DxilInterpolationMode mode, uint compType)
        {
            if (compType != _tFloat || mode == DxilInterpolationMode.Constant)
            {
                Decorate(varId, DecFlat);
                return;
            }
            switch (mode)
            {
                case DxilInterpolationMode.LinearCentroid:
                    Decorate(varId, DecCentroid);
                    break;
                case DxilInterpolationMode.LinearNoperspective:
                    Decorate(varId, DecNoPerspective);
                    break;
                case DxilInterpolationMode.LinearNoperspectiveCentroid:
                    Decorate(varId, DecNoPerspective);
                    Decorate(varId, DecCentroid);
                    break;
                case DxilInterpolationMode.LinearSample:
                    AddCapability(CapSampleRateShading);
                    Decorate(varId, DecSample);
                    break;
                case DxilInterpolationMode.LinearNoperspectiveSample:
                    AddCapability(CapSampleRateShading);
                    Decorate(varId, DecNoPerspective);
                    Decorate(varId, DecSample);
                    break;
            }
        }

        private uint DeclareBuiltInInput(uint spvType, uint builtIn)
        {
            uint ptrType = GetPointerType(ScInput, spvType);
            uint varId = AllocId();
            Emit(_types, 59, ptrType, varId, ScInput);
            Decorate(varId, DecBuiltIn, builtIn);
            _interfaceVars.Add(varId);
            return varId;
        }

        private uint DeclareBuiltInOutput(uint spvType, uint builtIn)
        {
            uint ptrType = GetPointerType(ScOutput, spvType);
            uint varId = AllocId();
            Emit(_types, 59, ptrType, varId, ScOutput);
            Decorate(varId, DecBuiltIn, builtIn);
            _interfaceVars.Add(varId);
            return varId;
        }

        private uint AllocFuncVar(uint spvType, uint initializerId = 0)
        {
            uint ptrType = GetPointerType(ScFunction, spvType);
            uint varId = AllocId();
            if (initializerId != 0)
                Emit(_funcVars, 59, ptrType, varId, ScFunction, initializerId);
            else
                Emit(_funcVars, 59, ptrType, varId, ScFunction);
            return varId;
        }

        private void EmitExecutionModes(uint mainFn)
        {
            if (_refl.Stage == DxbcShaderStage.Pixel)
            {
                Emit(_executionModes, 16, mainFn, 7u); // OriginUpperLeft
                if (_psDepthVar != 0)
                {
                    Emit(_executionModes, 16, mainFn, 12u); // DepthReplacing
                    if (_psDepthMode is 14u or 15u)
                    {
                        Emit(_executionModes, 16, mainFn, _psDepthMode);
                    }
                }
            }
            else if (_refl.Stage == DxbcShaderStage.Compute)
            {
                Emit(_executionModes, 16, mainFn, 17u, Math.Max(1u, _refl.ThreadsX), Math.Max(1u, _refl.ThreadsY), Math.Max(1u, _refl.ThreadsZ));
            }
        }

        // Function Body Lowering (Single-Block Fast Path + Multi-Block Structured CFG)

        private void EmitFunctionBody()
        {
            // Declare all allocas in entry block first (SPIR-V requires Function OpVariables at entry top).
            foreach (var bb in _entry.BasicBlocks)
            {
                foreach (var inst in bb.Instructions)
                {
                    if (inst.InstKind == LlvmInstKind.Alloca)
                    {
                        uint elemSpv = ConvertLlvmTypeToSpvMemoryType(inst.ExplicitTypeId);
                        uint varId = AllocFuncVar(elemSpv);
                        _memVars[inst.Id] = (varId, elemSpv, inst.ExplicitTypeId, ScFunction);
                    }
                }
            }

            if (_entry.BasicBlocks.Count == 1)
            {
                _multiBlockMode = false;
                EmitBasicBlockInstructions(_entry.BasicBlocks[0]);
                return;
            }

            _multiBlockMode = true;
            PrepareMultiBlockPromotion();

            if (TryEmitStructuredCfg())
            {
                return;
            }

            // Fallback for irreducible / multi-exit / switch CFGs: structured state-machine dispatcher.
            _nextBlockVar = AllocFuncVar(_tInt, _cInt0);
            uint loopHeader = AllocId();
            uint loopBody = AllocId();
            _switchMergeLabel = AllocId();
            uint loopContinue = AllocId();
            uint exitLabel = AllocId();

            var bbLabels = new uint[_entry.BasicBlocks.Count];
            for (int i = 0; i < bbLabels.Length; i++) bbLabels[i] = AllocId();

            // Branch from entry to loop header
            Emit(_funcBody, 249, loopHeader);

            // Loop header: while (_nextBlock >= 0)
            // Note: OpLoopMerge MUST immediately precede the terminating branch instruction.
            Emit(_funcBody, 248, loopHeader);
            uint curBlk = AllocId();
            Emit(_funcBody, 61, _tInt, curBlk, _nextBlockVar);
            uint keepGoing = AllocId();
            Emit(_funcBody, 175, _tBool, keepGoing, curBlk, _cInt0); // OpSGreaterThanEqual
            Emit(_funcBody, 246, exitLabel, loopContinue, 0u); // OpLoopMerge
            Emit(_funcBody, 250, keepGoing, loopBody, exitLabel); // OpBranchConditional

            // Loop body: structured switch dispatch to BB_0 .. BB_{N-1}
            Emit(_funcBody, 248, loopBody);
            Emit(_funcBody, 247, _switchMergeLabel, 0u); // OpSelectionMerge
            var switchOps = new uint[2 + bbLabels.Length * 2];
            switchOps[0] = curBlk;
            switchOps[1] = _switchMergeLabel;
            for (int i = 0; i < bbLabels.Length; i++)
            {
                switchOps[2 + i * 2] = (uint)i;
                switchOps[2 + i * 2 + 1] = bbLabels[i];
            }
            Emit(_funcBody, 251, switchOps); // OpSwitch

            // Emit each basic block
            for (int b = 0; b < _entry.BasicBlocks.Count; b++)
            {
                Emit(_funcBody, 248, bbLabels[b]);
                _ssaValues.Clear();
                _gepPointers.Clear();
                EmitBasicBlockInstructions(_entry.BasicBlocks[b]);
            }

            // Switch merge -> loop continue -> loop header
            Emit(_funcBody, 248, _switchMergeLabel);
            Emit(_funcBody, 249, loopContinue);
            Emit(_funcBody, 248, loopContinue);
            Emit(_funcBody, 249, loopHeader);

            // Exit block: flush outputs once and OpReturn
            Emit(_funcBody, 248, exitLabel);
            EmitFlushOutputs();
            Emit(_funcBody, 253); // OpReturn
        }

        private sealed class StructuredCfgPlan
        {
            public required int VirtualExit { get; init; }
            public required HashSet<int> Reachable { get; init; }
            public required Dictionary<int, HashSet<int>> LoopBodies { get; init; }
            public required Dictionary<int, int> LoopExit { get; init; }
            public required int[] ImmediatePostDom { get; init; }
            public required LlvmInstruction?[] Terminators { get; init; }
            public required bool[] ContainsDiscard { get; init; }
        }

        private bool TryEmitStructuredCfg()
        {
            var plan = TryBuildStructuredCfgPlan();
            if (plan == null) return false;

            int n = _entry.BasicBlocks.Count;
            var bbLabels = new uint[n];
            for (int i = 0; i < n; i++) bbLabels[i] = AllocId();

            Emit(_funcBody, 249, bbLabels[0]);
            EmitStructuredRegion(
                startBb: 0,
                stopBb: plan.VirtualExit,
                stopLabel: 0u,
                activeLoopHeader: -1,
                activeLoopContinueLabel: 0u,
                activeLoopExitBb: -1,
                activeLoopExitLabel: 0u,
                plan,
                bbLabels);
            return true;
        }

        private StructuredCfgPlan? TryBuildStructuredCfgPlan()
        {
            int n = _entry.BasicBlocks.Count;
            int vExit = n;
            var succs = new List<int>[n];
            var terminators = new LlvmInstruction?[n];
            var containsDiscard = new bool[n];

            for (int b = 0; b < n; b++)
            {
                succs[b] = [];
                foreach (var inst in _entry.BasicBlocks[b].Instructions)
                {
                    if (inst.InstKind == LlvmInstKind.Call && GetCalleeName(inst).StartsWith("dx.op.", StringComparison.Ordinal)
                        && inst.OperandValueIds.Length > 0 && TryGetConstantInt32(inst.OperandValueIds[0], out int dxOp) && dxOp == 82)
                    {
                        containsDiscard[b] = true;
                    }
                    if (inst.InstKind == LlvmInstKind.Switch)
                    {
                        return null; // Switch falls back to state-machine dispatcher.
                    }
                    if (inst.InstKind is LlvmInstKind.Br or LlvmInstKind.Ret or LlvmInstKind.Unreachable)
                    {
                        terminators[b] = inst;
                        if (inst.InstKind == LlvmInstKind.Br)
                        {
                            foreach (int t in inst.TargetBlocks)
                            {
                                if ((uint)t >= (uint)n) return null;
                                if (!succs[b].Contains(t)) succs[b].Add(t);
                            }
                        }
                        break;
                    }
                }
            }

            // Reachability from BB 0
            var reachable = new HashSet<int>();
            var queue = new Queue<int>();
            reachable.Add(0);
            queue.Enqueue(0);
            while (queue.Count > 0)
            {
                int u = queue.Dequeue();
                foreach (int v in succs[u])
                {
                    if (reachable.Add(v)) queue.Enqueue(v);
                }
            }

            var preds = new List<int>[n];
            for (int b = 0; b < n; b++) preds[b] = [];
            foreach (int u in reachable)
            {
                foreach (int v in succs[u]) preds[v].Add(u);
            }

            // Dominators (Cooper-Harvey-Kennedy iterative fixed-point)
            var dom = new Dictionary<int, HashSet<int>>(reachable.Count);
            foreach (int b in reachable)
            {
                dom[b] = b == 0 ? [0] : [.. reachable];
            }
            bool changed = true;
            while (changed)
            {
                changed = false;
                foreach (int b in reachable)
                {
                    if (b == 0) continue;
                    HashSet<int>? inter = null;
                    foreach (int p in preds[b])
                    {
                        if (inter == null) inter = [.. dom[p]];
                        else inter.IntersectWith(dom[p]);
                    }
                    inter ??= [];
                    inter.Add(b);
                    if (!inter.SetEquals(dom[b]))
                    {
                        dom[b] = inter;
                        changed = true;
                    }
                }
            }

            // Natural loops from back-edges (u -> h where h dominates u)
            var latchesByHeader = new Dictionary<int, List<int>>();
            foreach (int u in reachable)
            {
                foreach (int h in succs[u])
                {
                    if (dom[u].Contains(h))
                    {
                        if (!latchesByHeader.TryGetValue(h, out var list))
                        {
                            list = [];
                            latchesByHeader[h] = list;
                        }
                        list.Add(u);
                    }
                }
            }

            var loopBodies = new Dictionary<int, HashSet<int>>();
            var loopExit = new Dictionary<int, int>();
            foreach (var (h, latches) in latchesByHeader)
            {
                var body = new HashSet<int> { h };
                var stack = new Stack<int>();
                foreach (int latch in latches)
                {
                    if (body.Add(latch)) stack.Push(latch);
                }
                while (stack.Count > 0)
                {
                    int cur = stack.Pop();
                    foreach (int p in preds[cur])
                    {
                        if (body.Add(p)) stack.Push(p);
                    }
                }

                // Single-entry reducibility check
                foreach (int x in body)
                {
                    if (x == h) continue;
                    foreach (int p in preds[x])
                    {
                        if (!body.Contains(p)) return null;
                    }
                }

                // Single-exit check
                var exits = new HashSet<int>();
                foreach (int x in body)
                {
                    foreach (int s in succs[x])
                    {
                        if (!body.Contains(s)) exits.Add(s);
                    }
                }
                if (exits.Count != 1) return null;
                loopBodies[h] = body;
                foreach (int e in exits) loopExit[h] = e;
            }

            // Proper nesting check for nested loops
            foreach (var (h1, b1) in loopBodies)
            {
                foreach (var (h2, b2) in loopBodies)
                {
                    if (h1 == h2) continue;
                    if (b1.Overlaps(b2) && !b1.IsSubsetOf(b2) && !b2.IsSubsetOf(b1))
                    {
                        return null;
                    }
                }
            }

            // Acyclicized CFG for post-dominators (back-edges u -> h redirected to loopExit[h])
            var dagSuccs = new List<int>[n + 1];
            for (int b = 0; b <= n; b++) dagSuccs[b] = [];
            foreach (int u in reachable)
            {
                foreach (int s in succs[u])
                {
                    int target = (loopBodies.TryGetValue(s, out var hBody) && hBody.Contains(u))
                        ? loopExit[s]
                        : s;
                    if (!dagSuccs[u].Contains(target)) dagSuccs[u].Add(target);
                }
                if (dagSuccs[u].Count == 0)
                {
                    dagSuccs[u].Add(vExit);
                }
            }

            var allWithExit = new HashSet<int>(reachable) { vExit };
            var pdom = new Dictionary<int, HashSet<int>>(allWithExit.Count);
            foreach (int b in allWithExit)
            {
                pdom[b] = b == vExit ? [vExit] : [.. allWithExit];
            }
            changed = true;
            while (changed)
            {
                changed = false;
                foreach (int b in reachable)
                {
                    HashSet<int>? inter = null;
                    foreach (int s in dagSuccs[b])
                    {
                        if (inter == null) inter = [.. pdom[s]];
                        else inter.IntersectWith(pdom[s]);
                    }
                    inter ??= [vExit];
                    inter.Add(b);
                    if (!inter.SetEquals(pdom[b]))
                    {
                        pdom[b] = inter;
                        changed = true;
                    }
                }
            }

            var ipdom = new int[n];
            Array.Fill(ipdom, vExit);
            foreach (int b in reachable)
            {
                int best = vExit;
                foreach (int cand in pdom[b])
                {
                    if (cand == b) continue;
                    bool isImmediate = true;
                    foreach (int other in pdom[b])
                    {
                        if (other == b || other == cand) continue;
                        if (!pdom[cand].Contains(other))
                        {
                            isImmediate = false;
                            break;
                        }
                    }
                    if (isImmediate)
                    {
                        best = cand;
                        break;
                    }
                }
                ipdom[b] = best;
            }

            var plan = new StructuredCfgPlan
            {
                VirtualExit = vExit,
                Reachable = reachable,
                LoopBodies = loopBodies,
                LoopExit = loopExit,
                ImmediatePostDom = ipdom,
                Terminators = terminators,
                ContainsDiscard = containsDiscard
            };

            // Dry-run validation: guarantees every reachable block is emitted exactly once in valid nested regions.
            var visited = new HashSet<int>();
            if (!ValidateStructuredRegion(0, vExit, -1, -1, plan, visited) || visited.Count != reachable.Count)
            {
                return null;
            }
            return plan;
        }

        private bool CanInlineLoopHeader(int h, int exitBb, StructuredCfgPlan plan)
        {
            if (plan.ContainsDiscard[h]) return false;
            var term = plan.Terminators[h];
            if (term == null || term.InstKind != LlvmInstKind.Br) return false;
            if (!term.IsConditional) return true;
            int t = term.TargetBlocks[0];
            int f = term.TargetBlocks[1];
            // Inline header conditional branch needs NO OpSelectionMerge when ipdom[h] == exitBb and at least one branch directly continues or exits.
            return plan.ImmediatePostDom[h] == exitBb && (t == h || t == exitBb || f == h || f == exitBb);
        }

        private bool ValidateStructuredRegion(int startBb, int stopBb, int activeLoopHeader, int activeLoopExitBb, StructuredCfgPlan plan, HashSet<int> visited)
        {
            int curBb = startBb;
            while (curBb != stopBb && curBb != plan.VirtualExit)
            {
                if (activeLoopHeader >= 0 && !plan.LoopBodies[activeLoopHeader].Contains(curBb))
                {
                    return false;
                }
                if (!visited.Add(curBb)) return false;

                if (plan.LoopBodies.ContainsKey(curBb) && curBb != activeLoopHeader)
                {
                    int exitBb = plan.LoopExit[curBb];
                    if (activeLoopHeader >= 0 && exitBb != activeLoopExitBb && !plan.LoopBodies[activeLoopHeader].Contains(exitBb))
                    {
                        return false;
                    }
                    if (!ValidateStructuredBlockAfterEntry(curBb, stopBb: exitBb, activeLoopHeader: curBb, activeLoopExitBb: exitBb, plan, visited, out int nextInside))
                    {
                        return false;
                    }
                    if (nextInside != exitBb && nextInside != curBb && nextInside != plan.VirtualExit)
                    {
                        if (!ValidateStructuredRegion(nextInside, stopBb: exitBb, activeLoopHeader: curBb, activeLoopExitBb: exitBb, plan, visited))
                        {
                            return false;
                        }
                    }
                    curBb = exitBb;
                    continue;
                }

                if (!ValidateStructuredBlockAfterEntry(curBb, stopBb, activeLoopHeader, activeLoopExitBb, plan, visited, out int nextBb))
                {
                    return false;
                }
                curBb = nextBb;
            }
            return true;
        }

        private bool ValidateStructuredBlockAfterEntry(int curBb, int stopBb, int activeLoopHeader, int activeLoopExitBb, StructuredCfgPlan plan, HashSet<int> visited, out int nextBb)
        {
            nextBb = stopBb;
            var term = plan.Terminators[curBb];
            if (term == null || term.InstKind is LlvmInstKind.Ret or LlvmInstKind.Unreachable)
            {
                nextBb = plan.VirtualExit;
                return true;
            }
            if (term.InstKind != LlvmInstKind.Br) return false;

            if (!term.IsConditional)
            {
                int target = term.TargetBlocks[0];
                if (target == activeLoopHeader || target == activeLoopExitBb || target == stopBb)
                {
                    nextBb = stopBb;
                    return true;
                }
                nextBb = target;
                return true;
            }

            int t = term.TargetBlocks[0];
            int f = term.TargetBlocks[1];
            int mergeBb = plan.ImmediatePostDom[curBb];
            if (activeLoopHeader >= 0 && mergeBb != plan.VirtualExit && mergeBb != activeLoopExitBb && mergeBb != stopBb && !plan.LoopBodies[activeLoopHeader].Contains(mergeBb))
            {
                return false;
            }

            int branchStop = mergeBb == plan.VirtualExit ? plan.VirtualExit : mergeBb;
            foreach (int arm in (ReadOnlySpan<int>)[t, f])
            {
                if (arm == activeLoopHeader || arm == activeLoopExitBb || arm == branchStop || arm == stopBb) continue;
                if (!ValidateStructuredRegion(arm, branchStop, activeLoopHeader, activeLoopExitBb, plan, visited))
                {
                    return false;
                }
            }

            nextBb = mergeBb;
            return true;
        }

        private void EmitStructuredRegion(
            int startBb,
            int stopBb,
            uint stopLabel,
            int activeLoopHeader,
            uint activeLoopContinueLabel,
            int activeLoopExitBb,
            uint activeLoopExitLabel,
            StructuredCfgPlan plan,
            uint[] bbLabels)
        {
            int curBb = startBb;
            while (curBb != stopBb && curBb != plan.VirtualExit)
            {
                if (plan.LoopBodies.ContainsKey(curBb) && curBb != activeLoopHeader)
                {
                    int h = curBb;
                    int exitBb = plan.LoopExit[h];
                    uint loopCont = AllocId();
                    uint exitLabel = ResolveStructuredTargetLabel(exitBb, stopBb, stopLabel, activeLoopExitBb, activeLoopExitLabel, bbLabels);

                    if (CanInlineLoopHeader(h, exitBb, plan))
                    {
                        Emit(_funcBody, 248, bbLabels[h]);
                        _ssaValues.Clear();
                        _gepPointers.Clear();
                        EmitBasicBlockBodyWithoutTerminator(_entry.BasicBlocks[h]);
                        var term = plan.Terminators[h]!;
                        Emit(_funcBody, 246, exitLabel, loopCont, 0u); // OpLoopMerge immediately before terminator
                        if (!term.IsConditional)
                        {
                            int target = term.TargetBlocks[0];
                            EmitPhiEdgeCopies(h, target);
                            if (target == h)
                            {
                                Emit(_funcBody, 249, loopCont);
                            }
                            else if (target == exitBb)
                            {
                                Emit(_funcBody, 249, exitLabel);
                            }
                            else
                            {
                                Emit(_funcBody, 249, bbLabels[target]);
                                EmitStructuredRegion(target, exitBb, exitLabel, h, loopCont, exitBb, exitLabel, plan, bbLabels);
                            }
                        }
                        else
                        {
                            uint cond = CoerceScalar(EvalValue(term.OperandValueIds[0]), SpvScalarKind.Bool);
                            int t = term.TargetBlocks[0];
                            int f = term.TargetBlocks[1];
                            uint lEdgeT = AllocId();
                            uint lEdgeF = AllocId();
                            var savedSsa = new Dictionary<int, SpvVal>(_ssaValues);
                            Emit(_funcBody, 250, cond, lEdgeT, lEdgeF);

                            EmitStructuredEdgeArm(h, t, lEdgeT, exitBb, exitLabel, h, loopCont, exitBb, exitLabel, plan, bbLabels);

                            _ssaValues.Clear();
                            foreach (var kv in savedSsa) _ssaValues[kv.Key] = kv.Value;
                            _gepPointers.Clear();
                            EmitStructuredEdgeArm(h, f, lEdgeF, exitBb, exitLabel, h, loopCont, exitBb, exitLabel, plan, bbLabels);
                        }
                    }
                    else
                    {
                        uint lLoopBodyStart = AllocId();
                        Emit(_funcBody, 248, bbLabels[h]);
                        Emit(_funcBody, 246, exitLabel, loopCont, 0u); // OpLoopMerge
                        Emit(_funcBody, 249, lLoopBodyStart);
                        int nextInside = EmitStructuredSingleBlock(h, lLoopBodyStart, exitBb, exitLabel, h, loopCont, exitBb, exitLabel, plan, bbLabels);
                        if (nextInside != exitBb && nextInside != h && nextInside != plan.VirtualExit)
                        {
                            EmitStructuredRegion(nextInside, exitBb, exitLabel, h, loopCont, exitBb, exitLabel, plan, bbLabels);
                        }
                    }

                    Emit(_funcBody, 248, loopCont);
                    Emit(_funcBody, 249, bbLabels[h]);
                    curBb = exitBb;
                    continue;
                }

                curBb = EmitStructuredSingleBlock(curBb, bbLabels[curBb], stopBb, stopLabel, activeLoopHeader, activeLoopContinueLabel, activeLoopExitBb, activeLoopExitLabel, plan, bbLabels);
            }
        }

        private int EmitStructuredSingleBlock(
            int curBb,
            uint blockLabel,
            int stopBb,
            uint stopLabel,
            int activeLoopHeader,
            uint activeLoopContinueLabel,
            int activeLoopExitBb,
            uint activeLoopExitLabel,
            StructuredCfgPlan plan,
            uint[] bbLabels)
        {
            Emit(_funcBody, 248, blockLabel);
            _ssaValues.Clear();
            _gepPointers.Clear();
            EmitBasicBlockBodyWithoutTerminator(_entry.BasicBlocks[curBb]);

            var term = plan.Terminators[curBb];
            if (term == null || term.InstKind == LlvmInstKind.Ret)
            {
                EmitFlushOutputs();
                Emit(_funcBody, 253); // OpReturn
                return plan.VirtualExit;
            }
            if (term.InstKind == LlvmInstKind.Unreachable)
            {
                Emit(_funcBody, 255); // OpUnreachable
                return plan.VirtualExit;
            }

            if (!term.IsConditional)
            {
                int target = term.TargetBlocks[0];
                EmitPhiEdgeCopies(curBb, target);
                if (target == activeLoopHeader)
                {
                    Emit(_funcBody, 249, activeLoopContinueLabel);
                    return stopBb;
                }
                if (target == activeLoopExitBb)
                {
                    Emit(_funcBody, 249, activeLoopExitLabel);
                    return stopBb;
                }
                if (target == stopBb)
                {
                    Emit(_funcBody, 249, stopLabel);
                    return stopBb;
                }
                Emit(_funcBody, 249, bbLabels[target]);
                return target;
            }

            uint cond = CoerceScalar(EvalValue(term.OperandValueIds[0]), SpvScalarKind.Bool);
            int t = term.TargetBlocks[0];
            int f = term.TargetBlocks[1];
            int mergeBb = plan.ImmediatePostDom[curBb];
            uint lEdgeT = AllocId();
            uint lEdgeF = AllocId();
            var savedSsa = new Dictionary<int, SpvVal>(_ssaValues);

            if (mergeBb == plan.VirtualExit)
            {
                uint lSynthMerge = AllocId();
                Emit(_funcBody, 247, lSynthMerge, 0u); // OpSelectionMerge
                Emit(_funcBody, 250, cond, lEdgeT, lEdgeF);

                EmitStructuredEdgeArm(curBb, t, lEdgeT, plan.VirtualExit, lSynthMerge, activeLoopHeader, activeLoopContinueLabel, activeLoopExitBb, activeLoopExitLabel, plan, bbLabels);

                _ssaValues.Clear();
                foreach (var kv in savedSsa) _ssaValues[kv.Key] = kv.Value;
                _gepPointers.Clear();
                EmitStructuredEdgeArm(curBb, f, lEdgeF, plan.VirtualExit, lSynthMerge, activeLoopHeader, activeLoopContinueLabel, activeLoopExitBb, activeLoopExitLabel, plan, bbLabels);

                Emit(_funcBody, 248, lSynthMerge);
                Emit(_funcBody, 253); // OpReturn
                return plan.VirtualExit;
            }

            bool bothDirectLoopJumps = activeLoopHeader >= 0
                && (t == activeLoopHeader || t == activeLoopExitBb)
                && (f == activeLoopHeader || f == activeLoopExitBb);
            if (bothDirectLoopJumps)
            {
                uint lUnreachMerge = AllocId();
                Emit(_funcBody, 247, lUnreachMerge, 0u); // OpSelectionMerge
                Emit(_funcBody, 250, cond, lEdgeT, lEdgeF);

                EmitStructuredEdgeArm(curBb, t, lEdgeT, mergeBb, lUnreachMerge, activeLoopHeader, activeLoopContinueLabel, activeLoopExitBb, activeLoopExitLabel, plan, bbLabels);

                _ssaValues.Clear();
                foreach (var kv in savedSsa) _ssaValues[kv.Key] = kv.Value;
                _gepPointers.Clear();
                EmitStructuredEdgeArm(curBb, f, lEdgeF, mergeBb, lUnreachMerge, activeLoopHeader, activeLoopContinueLabel, activeLoopExitBb, activeLoopExitLabel, plan, bbLabels);

                Emit(_funcBody, 248, lUnreachMerge);
                Emit(_funcBody, 255); // OpUnreachable
                return stopBb;
            }

            uint mergeLabel = ResolveStructuredTargetLabel(mergeBb, stopBb, stopLabel, activeLoopExitBb, activeLoopExitLabel, bbLabels);
            Emit(_funcBody, 247, mergeLabel, 0u); // OpSelectionMerge
            Emit(_funcBody, 250, cond, lEdgeT, lEdgeF);

            EmitStructuredEdgeArm(curBb, t, lEdgeT, mergeBb, mergeLabel, activeLoopHeader, activeLoopContinueLabel, activeLoopExitBb, activeLoopExitLabel, plan, bbLabels);

            _ssaValues.Clear();
            foreach (var kv in savedSsa) _ssaValues[kv.Key] = kv.Value;
            _gepPointers.Clear();
            EmitStructuredEdgeArm(curBb, f, lEdgeF, mergeBb, mergeLabel, activeLoopHeader, activeLoopContinueLabel, activeLoopExitBb, activeLoopExitLabel, plan, bbLabels);

            return mergeBb;
        }

        private void EmitStructuredEdgeArm(
            int fromBb,
            int targetBb,
            uint edgeLabel,
            int mergeBb,
            uint mergeLabel,
            int activeLoopHeader,
            uint activeLoopContinueLabel,
            int activeLoopExitBb,
            uint activeLoopExitLabel,
            StructuredCfgPlan plan,
            uint[] bbLabels)
        {
            Emit(_funcBody, 248, edgeLabel);
            EmitPhiEdgeCopies(fromBb, targetBb);
            if (targetBb == activeLoopHeader)
            {
                Emit(_funcBody, 249, activeLoopContinueLabel);
                return;
            }
            if (targetBb == activeLoopExitBb)
            {
                Emit(_funcBody, 249, activeLoopExitLabel);
                return;
            }
            if (targetBb == mergeBb)
            {
                Emit(_funcBody, 249, mergeLabel);
                return;
            }
            Emit(_funcBody, 249, bbLabels[targetBb]);
            EmitStructuredRegion(targetBb, mergeBb, mergeLabel, activeLoopHeader, activeLoopContinueLabel, activeLoopExitBb, activeLoopExitLabel, plan, bbLabels);
        }

        private static uint ResolveStructuredTargetLabel(
            int targetBb,
            int stopBb,
            uint stopLabel,
            int activeLoopExitBb,
            uint activeLoopExitLabel,
            uint[] bbLabels)
        {
            if (targetBb == stopBb && stopLabel != 0u) return stopLabel;
            if (targetBb == activeLoopExitBb && activeLoopExitLabel != 0u) return activeLoopExitLabel;
            return bbLabels[targetBb];
        }

        private void EmitBasicBlockBodyWithoutTerminator(LlvmBasicBlock bb)
        {
            foreach (var inst in bb.Instructions)
            {
                if (inst.InstKind is LlvmInstKind.Ret or LlvmInstKind.Br or LlvmInstKind.Switch or LlvmInstKind.Unreachable)
                {
                    break;
                }
                EmitSingleNonTerminatorInstruction(inst);
            }
        }

        private void PrepareMultiBlockPromotion()
        {
            var defBlock = new Dictionary<int, int>();
            var crossBlockUsed = new HashSet<int>();

            for (int b = 0; b < _entry.BasicBlocks.Count; b++)
            {
                var bb = _entry.BasicBlocks[b];
                foreach (var inst in bb.Instructions)
                {
                    if (inst.Id >= 0) defBlock[inst.Id] = b;
                    if (inst.InstKind == LlvmInstKind.Phi)
                    {
                        if (!_phisByBlock.TryGetValue(b, out var list))
                        {
                            list = [];
                            _phisByBlock[b] = list;
                        }
                        list.Add(inst);
                        crossBlockUsed.Add(inst.Id);
                    }
                }
            }

            void MarkUsedInBlock(int valId, int useBlock)
            {
                if (defBlock.TryGetValue(valId, out int db) && db != useBlock)
                {
                    if (crossBlockUsed.Add(valId) && _entry.LocalValues[valId] is LlvmInstruction { InstKind: LlvmInstKind.Gep } gep)
                    {
                        // Re-emitting a cross-block GEP in another block also evaluates its index operands.
                        foreach (int gepOp in gep.OperandValueIds)
                        {
                            if (defBlock.ContainsKey(gepOp)) crossBlockUsed.Add(gepOp);
                        }
                    }
                }
            }

            for (int b = 0; b < _entry.BasicBlocks.Count; b++)
            {
                foreach (var inst in _entry.BasicBlocks[b].Instructions)
                {
                    foreach (int opId in inst.OperandValueIds)
                    {
                        MarkUsedInBlock(opId, b);
                    }
                    if (inst.InstKind == LlvmInstKind.Phi)
                    {
                        foreach (var (vId, incBb) in inst.PhiIncoming)
                        {
                            MarkUsedInBlock(vId, incBb);
                        }
                    }
                }
            }

            // Ensure dynamic descriptor handle index operands survive across basic blocks.
            foreach (var h in _handles.Values)
            {
                if ((h.IsDynamicHeap || h.IsDynamicBinding) && h.IndexValueId >= 0 && defBlock.ContainsKey(h.IndexValueId))
                {
                    crossBlockUsed.Add(h.IndexValueId);
                }
            }

            foreach (int valId in crossBlockUsed)
            {
                if (_handles.ContainsKey(valId) || _memVars.ContainsKey(valId)) continue;
                var val = _entry.LocalValues[valId];
                if (val is LlvmInstruction { InstKind: LlvmInstKind.Gep }) continue;
                var slot = AllocatePromotedSlotForLlvmType(val.TypeId);
                if (slot != null)
                {
                    _promotedVars[valId] = slot;
                }
            }
        }

        private SpvPromotedSlot? AllocatePromotedSlotForLlvmType(int llvmTypeId)
        {
            if (llvmTypeId < 0) return null;
            var ty = _mod.GetType(llvmTypeId);
            switch (ty.Kind)
            {
                case LlvmTypeKind.Float or LlvmTypeKind.Half:
                    return new SpvPromotedSlot(AllocFuncVar(_tFloat, _cFloat0), _tFloat, SpvScalarKind.Float, 32);
                case LlvmTypeKind.Integer when ty.BitWidth == 1:
                    return new SpvPromotedSlot(AllocFuncVar(_tBool, _cBoolFalse), _tBool, SpvScalarKind.Bool, 1);
                case LlvmTypeKind.Integer when ty.BitWidth <= 32:
                    return new SpvPromotedSlot(AllocFuncVar(_tUint, _cUint0), _tUint, SpvScalarKind.Uint, ty.BitWidth);
                case LlvmTypeKind.Struct:
                {
                    if (ty.Name == "dx.types.Handle") return null;
                    var fields = new SpvPromotedSlot[ty.MemberTypeIds.Length];
                    for (int i = 0; i < fields.Length; i++)
                    {
                        fields[i] = AllocatePromotedSlotForLlvmType(ty.MemberTypeIds[i])
                            ?? new SpvPromotedSlot(AllocFuncVar(_tUint, _cUint0), _tUint, SpvScalarKind.Uint, 32);
                    }
                    return new SpvPromotedSlot(0u, 0u, SpvScalarKind.Uint, 32, fields);
                }
                case LlvmTypeKind.Vector:
                {
                    if (ty.ElementCount > 4096UL)
                    {
                        throw new InvalidDataException($"DXIL promoted vector element count {ty.ElementCount} exceeds safety limit.");
                    }
                    var fields = new SpvPromotedSlot[(int)ty.ElementCount];
                    for (int i = 0; i < fields.Length; i++)
                    {
                        fields[i] = AllocatePromotedSlotForLlvmType(ty.ElementTypeId)
                            ?? new SpvPromotedSlot(AllocFuncVar(_tUint, _cUint0), _tUint, SpvScalarKind.Uint, 32);
                    }
                    return new SpvPromotedSlot(0u, 0u, SpvScalarKind.Uint, 32, fields);
                }
                default:
                    return null;
            }
        }

        private void StoreToPromoted(SpvPromotedSlot slot, SpvVal val)
        {
            if (slot.AggregateSlots != null)
            {
                if (!val.IsAggregate || val.Fields == null)
                {
                    throw new InvalidDataException("Expected aggregate SPIR-V value when storing to promoted struct slot.");
                }
                int count = Math.Min(slot.AggregateSlots.Length, val.Fields.Length);
                for (int i = 0; i < count; i++)
                {
                    StoreToPromoted(slot.AggregateSlots[i], val.Fields[i]);
                }
                return;
            }
            uint scalarId = CoerceScalar(val, slot.ScalarKind);
            Emit(_funcBody, 62, slot.VarId, scalarId);
        }

        private SpvVal LoadFromPromoted(SpvPromotedSlot slot)
        {
            if (slot.AggregateSlots != null)
            {
                var fields = new SpvVal[slot.AggregateSlots.Length];
                for (int i = 0; i < fields.Length; i++)
                {
                    fields[i] = LoadFromPromoted(slot.AggregateSlots[i]);
                }
                return new SpvVal(0u, SpvScalarKind.Uint, 32, IsAggregate: true, Fields: fields);
            }
            uint loaded = AllocId();
            Emit(_funcBody, 61, slot.SpvType, loaded, slot.VarId);
            return new SpvVal(loaded, slot.ScalarKind, slot.BitWidth);
        }

        private void BindInstructionResult(int instId, SpvVal val)
        {
            if (instId < 0) return;
            _ssaValues[instId] = val;
            if (_multiBlockMode && _promotedVars.TryGetValue(instId, out var slot))
            {
                StoreToPromoted(slot, val);
            }
        }

        private void EmitSingleNonTerminatorInstruction(LlvmInstruction inst)
        {
            switch (inst.InstKind)
            {
                case LlvmInstKind.Alloca:
                    break;
                case LlvmInstKind.Phi:
                {
                    if (!_promotedVars.TryGetValue(inst.Id, out var phiSlot))
                    {
                        throw new InvalidDataException($"PHI instruction %{inst.Id} missing promoted slot.");
                    }
                    _ssaValues[inst.Id] = LoadFromPromoted(phiSlot);
                    break;
                }
                case LlvmInstKind.BinOp:
                    BindInstructionResult(inst.Id, EmitBinOp(inst));
                    break;
                case LlvmInstKind.Cast:
                    BindInstructionResult(inst.Id, EmitCast(inst));
                    break;
                case LlvmInstKind.Cmp:
                    BindInstructionResult(inst.Id, EmitCmp(inst));
                    break;
                case LlvmInstKind.Select:
                    BindInstructionResult(inst.Id, EmitSelect(inst));
                    break;
                case LlvmInstKind.ExtractValue:
                    BindInstructionResult(inst.Id, EmitExtractValue(inst));
                    break;
                case LlvmInstKind.InsertValue:
                    BindInstructionResult(inst.Id, EmitInsertValue(inst));
                    break;
                case LlvmInstKind.ExtractElement:
                    BindInstructionResult(inst.Id, EmitExtractElement(inst));
                    break;
                case LlvmInstKind.InsertElement:
                    BindInstructionResult(inst.Id, EmitInsertElement(inst));
                    break;
                case LlvmInstKind.Gep:
                    _gepPointers[inst.Id] = EmitGepPointer(inst);
                    break;
                case LlvmInstKind.Load:
                    BindInstructionResult(inst.Id, EmitLoad(inst));
                    break;
                case LlvmInstKind.Store:
                    EmitStore(inst);
                    break;
                case LlvmInstKind.AtomicRmw:
                    BindInstructionResult(inst.Id, EmitAtomicRmw(inst));
                    break;
                case LlvmInstKind.CmpXchg:
                    BindInstructionResult(inst.Id, EmitCmpXchg(inst));
                    break;
                case LlvmInstKind.Fence:
                    Emit(_funcBody, 225, ConstU32(1u), ConstU32(0x108u)); // OpMemoryBarrier Device, AcqRel|Uniform|Workgroup
                    break;
                case LlvmInstKind.Call:
                {
                    var callRes = EmitDxilCall(inst);
                    if (callRes != null)
                    {
                        BindInstructionResult(inst.Id, callRes);
                    }
                    break;
                }
                default:
                    throw new NotSupportedException($"Unsupported LLVM instruction '{inst.InstKind}' in DXIL shader.");
            }
        }

        private void EmitBasicBlockInstructions(LlvmBasicBlock bb)
        {
            bool emittedTerminator = false;
            foreach (var inst in bb.Instructions)
            {
                switch (inst.InstKind)
                {
                    case LlvmInstKind.Ret:
                        emittedTerminator = true;
                        if (!_multiBlockMode)
                        {
                            EmitFlushOutputs();
                            Emit(_funcBody, 253); // OpReturn
                        }
                        else
                        {
                            Emit(_funcBody, 62, _nextBlockVar, ConstS32(-1));
                            Emit(_funcBody, 249, _switchMergeLabel);
                        }
                        break;
                    case LlvmInstKind.Br:
                        emittedTerminator = true;
                        EmitBranch(bb.Index, inst);
                        break;
                    case LlvmInstKind.Switch:
                        emittedTerminator = true;
                        EmitSwitch(bb.Index, inst);
                        break;
                    case LlvmInstKind.Unreachable:
                        emittedTerminator = true;
                        if (!_multiBlockMode)
                        {
                            Emit(_funcBody, 255); // OpUnreachable
                        }
                        else
                        {
                            Emit(_funcBody, 62, _nextBlockVar, ConstS32(-1));
                            Emit(_funcBody, 249, _switchMergeLabel);
                        }
                        break;
                    default:
                        EmitSingleNonTerminatorInstruction(inst);
                        break;
                }
            }

            if (!emittedTerminator)
            {
                if (!_multiBlockMode)
                {
                    EmitFlushOutputs();
                    Emit(_funcBody, 253);
                }
                else
                {
                    Emit(_funcBody, 62, _nextBlockVar, ConstS32(-1));
                    Emit(_funcBody, 249, _switchMergeLabel);
                }
            }
        }

        private void EmitBranch(int fromBb, LlvmInstruction inst)
        {
            if (!_multiBlockMode)
            {
                throw new InvalidDataException("Branch instruction encountered in single-block mode.");
            }
            if (!inst.IsConditional)
            {
                int target = inst.TargetBlocks[0];
                EmitPhiEdgeCopies(fromBb, target);
                Emit(_funcBody, 62, _nextBlockVar, ConstS32(target));
                Emit(_funcBody, 249, _switchMergeLabel);
                return;
            }

            uint cond = CoerceScalar(EvalValue(inst.OperandValueIds[0]), SpvScalarKind.Bool);
            int trueBb = inst.TargetBlocks[0];
            int falseBb = inst.TargetBlocks[1];
            bool trueHasPhis = BlockHasPhisFrom(trueBb, fromBb);
            bool falseHasPhis = BlockHasPhisFrom(falseBb, fromBb);

            if (!trueHasPhis && !falseHasPhis)
            {
                uint sel = AllocId();
                Emit(_funcBody, 169, _tInt, sel, cond, ConstS32(trueBb), ConstS32(falseBb));
                Emit(_funcBody, 62, _nextBlockVar, sel);
                Emit(_funcBody, 249, _switchMergeLabel);
                return;
            }

            uint lTrue = AllocId();
            uint lFalse = AllocId();
            uint lMerge = AllocId();
            Emit(_funcBody, 247, lMerge, 0u); // OpSelectionMerge
            Emit(_funcBody, 250, cond, lTrue, lFalse);

            Emit(_funcBody, 248, lTrue);
            EmitPhiEdgeCopies(fromBb, trueBb);
            Emit(_funcBody, 62, _nextBlockVar, ConstS32(trueBb));
            Emit(_funcBody, 249, lMerge);

            Emit(_funcBody, 248, lFalse);
            EmitPhiEdgeCopies(fromBb, falseBb);
            Emit(_funcBody, 62, _nextBlockVar, ConstS32(falseBb));
            Emit(_funcBody, 249, lMerge);

            Emit(_funcBody, 248, lMerge);
            Emit(_funcBody, 249, _switchMergeLabel);
        }

        private void EmitSwitch(int fromBb, LlvmInstruction inst)
        {
            uint cond = CoerceScalar(EvalValue(inst.OperandValueIds[0]), SpvScalarKind.Uint);
            int defaultBb = inst.TargetBlocks[0];
            uint lMerge = AllocId();
            uint lDefault = AllocId();
            var caseLabels = new uint[inst.SwitchCases.Length];
            for (int i = 0; i < caseLabels.Length; i++) caseLabels[i] = AllocId();

            Emit(_funcBody, 247, lMerge, 0u);
            var swOps = new uint[2 + caseLabels.Length * 2];
            swOps[0] = cond;
            swOps[1] = lDefault;
            for (int i = 0; i < caseLabels.Length; i++)
            {
                swOps[2 + i * 2] = unchecked((uint)inst.SwitchCases[i].CaseValue);
                swOps[2 + i * 2 + 1] = caseLabels[i];
            }
            Emit(_funcBody, 251, swOps);

            Emit(_funcBody, 248, lDefault);
            EmitPhiEdgeCopies(fromBb, defaultBb);
            Emit(_funcBody, 62, _nextBlockVar, ConstS32(defaultBb));
            Emit(_funcBody, 249, lMerge);

            for (int i = 0; i < caseLabels.Length; i++)
            {
                Emit(_funcBody, 248, caseLabels[i]);
                EmitPhiEdgeCopies(fromBb, inst.SwitchCases[i].BlockIndex);
                Emit(_funcBody, 62, _nextBlockVar, ConstS32(inst.SwitchCases[i].BlockIndex));
                Emit(_funcBody, 249, lMerge);
            }

            Emit(_funcBody, 248, lMerge);
            Emit(_funcBody, 249, _switchMergeLabel);
        }

        private bool BlockHasPhisFrom(int targetBb, int fromBb)
        {
            if (!_phisByBlock.TryGetValue(targetBb, out var phis)) return false;
            foreach (var phi in phis)
            {
                foreach (var (_, incBb) in phi.PhiIncoming)
                {
                    if (incBb == fromBb) return true;
                }
            }
            return false;
        }

        private void EmitPhiEdgeCopies(int fromBb, int targetBb)
        {
            if (!_phisByBlock.TryGetValue(targetBb, out var phis)) return;
            // Evaluate all incoming values first so simultaneous PHIs never clobber one another.
            var pending = new List<(SpvPromotedSlot Slot, SpvVal Val)>(phis.Count);
            foreach (var phi in phis)
            {
                if (!_promotedVars.TryGetValue(phi.Id, out var slot)) continue;
                foreach (var (valId, incBb) in phi.PhiIncoming)
                {
                    if (incBb == fromBb)
                    {
                        pending.Add((slot, EvalValue(valId)));
                        break;
                    }
                }
            }
            foreach (var (slot, val) in pending)
            {
                StoreToPromoted(slot, val);
            }
        }

        private void EmitFlushOutputs()
        {
            var flushedGlobals = new HashSet<uint>();
            foreach (var info in _outputSigs.Values)
            {
                if (info.IsBuiltIn && info.BuiltInKind == BuiltInPosition)
                {
                    if (!flushedGlobals.Add(_vsPerVertexVar)) continue;
                    uint posVal = AllocId();
                    Emit(_funcBody, 61, _tVec4, posVal, _vsPosShadowVar);
                    uint ptrPos = AllocId();
                    Emit(_funcBody, 65, GetPointerType(ScOutput, _tVec4), ptrPos, _vsPerVertexVar, _cInt0);
                    Emit(_funcBody, 62, ptrPos, posVal);
                    continue;
                }
                if (info.IsBuiltIn && info.BuiltInKind is BuiltInLayer or BuiltInViewportIndex)
                {
                    uint globalVar = info.RowGlobalVarIds[0];
                    if (!flushedGlobals.Add(globalVar)) continue;
                    uint val = AllocId();
                    Emit(_funcBody, 61, _tInt, val, info.RowShadowVarIds[0]);
                    Emit(_funcBody, 62, globalVar, val);
                    continue;
                }
                if (info.IsBuiltIn && info.BuiltInKind == BuiltInFragDepth)
                {
                    uint globalVar = info.RowGlobalVarIds[0];
                    if (!flushedGlobals.Add(globalVar)) continue;
                    uint val = AllocId();
                    Emit(_funcBody, 61, _tFloat, val, info.RowShadowVarIds[0]);
                    Emit(_funcBody, 62, globalVar, val);
                    continue;
                }
                uint vecType = Vec4ForComp(info.CompSpvType);
                for (int r = 0; r < info.RowGlobalVarIds.Length; r++)
                {
                    uint globalVar = info.RowGlobalVarIds[r];
                    if (!flushedGlobals.Add(globalVar)) continue;
                    uint outVal = AllocId();
                    Emit(_funcBody, 61, vecType, outVal, info.RowShadowVarIds[r]);
                    Emit(_funcBody, 62, globalVar, outVal);
                }
            }
        }

        // LLVM Value Evaluation & ALU / Cast / Compare / Memory Lowering

        private SpvVal EvalValue(int valId)
        {
            if (_ssaValues.TryGetValue(valId, out var existing))
            {
                return existing;
            }
            if (_multiBlockMode && _promotedVars.TryGetValue(valId, out var slot))
            {
                var loaded = LoadFromPromoted(slot);
                _ssaValues[valId] = loaded;
                return loaded;
            }
            if ((uint)valId >= (uint)_entry.LocalValues.Count)
            {
                throw new InvalidDataException($"DXIL LLVM value ID {valId} out of range [0, {_entry.LocalValues.Count}).");
            }
            var val = _entry.LocalValues[valId];
            var ty = _mod.GetType(val.TypeId);
            switch (val)
            {
                case LlvmConstantInt ci:
                {
                    if (ty.BitWidth == 1)
                    {
                        return new SpvVal(ci.SignedValue != 0 ? _cBoolTrue : _cBoolFalse, SpvScalarKind.Bool, 1);
                    }
                    if (ty.BitWidth > 32)
                    {
                        throw new NotSupportedException($"DXIL {ty.BitWidth}-bit integer constants are not supported in SPIR-V 1.0.");
                    }
                    uint mask = ty.BitWidth == 32 ? uint.MaxValue : ((1u << ty.BitWidth) - 1u);
                    return new SpvVal(ConstU32(unchecked((uint)ci.SignedValue) & mask), SpvScalarKind.Uint, ty.BitWidth);
                }
                case LlvmConstantFloat cf:
                {
                    float f = ty.Kind switch
                    {
                        LlvmTypeKind.Half => (float)cf.AsFloat16,
                        LlvmTypeKind.Float => cf.AsFloat32,
                        LlvmTypeKind.Double => (float)cf.AsFloat64,
                        _ => cf.AsFloat32
                    };
                    return new SpvVal(ConstF32(f), SpvScalarKind.Float, 32);
                }
                case LlvmConstantAggregate agg:
                {
                    var fields = new SpvVal[agg.ElementValueIds.Length];
                    for (int i = 0; i < fields.Length; i++) fields[i] = EvalValue(agg.ElementValueIds[i]);
                    return new SpvVal(0u, SpvScalarKind.Uint, 32, IsAggregate: true, Fields: fields);
                }
                case LlvmConstantData data:
                {
                    var elemTy = _mod.GetType(ty.ElementTypeId);
                    var fields = new SpvVal[data.Elements.Length];
                    for (int i = 0; i < fields.Length; i++)
                    {
                        fields[i] = elemTy.Kind is LlvmTypeKind.Float or LlvmTypeKind.Half
                            ? new SpvVal(ConstF32(elemTy.Kind == LlvmTypeKind.Half ? (float)BitConverter.UInt16BitsToHalf((ushort)data.Elements[i]) : BitConverter.UInt32BitsToSingle((uint)data.Elements[i])), SpvScalarKind.Float, 32)
                            : new SpvVal(ConstU32(unchecked((uint)data.Elements[i])), SpvScalarKind.Uint, elemTy.BitWidth);
                    }
                    return new SpvVal(0u, SpvScalarKind.Uint, 32, IsAggregate: true, Fields: fields);
                }
                case { Kind: LlvmValueKind.ConstantNull or LlvmValueKind.ConstantUndef }:
                    return BuildZeroValueForLlvmType(val.TypeId);
                default:
                    throw new NotSupportedException($"Unsupported LLVM value kind '{val.Kind}' (%{valId}) in DXIL expression.");
            }
        }

        private SpvVal BuildZeroValueForLlvmType(int llvmTypeId)
        {
            var ty = _mod.GetType(llvmTypeId);
            return ty.Kind switch
            {
                LlvmTypeKind.Float or LlvmTypeKind.Half or LlvmTypeKind.Double => new SpvVal(_cFloat0, SpvScalarKind.Float, 32),
                LlvmTypeKind.Integer when ty.BitWidth == 1 => new SpvVal(_cBoolFalse, SpvScalarKind.Bool, 1),
                LlvmTypeKind.Integer when ty.BitWidth <= 32 => new SpvVal(_cUint0, SpvScalarKind.Uint, ty.BitWidth),
                LlvmTypeKind.Struct => BuildZeroAggregate(ty.MemberTypeIds),
                LlvmTypeKind.Vector or LlvmTypeKind.Array => BuildZeroRepeated(
                    ty.ElementTypeId,
                    ty.ElementCount <= 4096UL
                        ? (int)ty.ElementCount
                        : throw new InvalidDataException($"DXIL zero aggregate element count {ty.ElementCount} exceeds safety limit.")),
                _ => new SpvVal(_cUint0, SpvScalarKind.Uint, 32)
            };
        }

        private SpvVal BuildZeroAggregate(int[] memberTypeIds)
        {
            var fields = new SpvVal[memberTypeIds.Length];
            for (int i = 0; i < fields.Length; i++) fields[i] = BuildZeroValueForLlvmType(memberTypeIds[i]);
            return new SpvVal(0u, SpvScalarKind.Uint, 32, IsAggregate: true, Fields: fields);
        }

        private SpvVal BuildZeroRepeated(int elemTypeId, int count)
        {
            var zero = BuildZeroValueForLlvmType(elemTypeId);
            var fields = new SpvVal[count];
            for (int i = 0; i < count; i++) fields[i] = zero;
            return new SpvVal(0u, SpvScalarKind.Uint, 32, IsAggregate: true, Fields: fields);
        }

        private SpvVal EmitBinOp(LlvmInstruction inst)
        {
            var ty = _mod.GetType(inst.TypeId);
            bool isFloat = ty.Kind is LlvmTypeKind.Float or LlvmTypeKind.Half;
            if (ty.Kind == LlvmTypeKind.Double || (ty.Kind == LlvmTypeKind.Integer && ty.BitWidth > 32))
            {
                throw new NotSupportedException($"DXIL 64-bit arithmetic ({ty.Kind} {ty.BitWidth}) is not supported in SPIR-V 1.0.");
            }
            var a = EvalValue(inst.OperandValueIds[0]);
            var b = EvalValue(inst.OperandValueIds[1]);

            if (isFloat)
            {
                uint fa = CoerceScalar(a, SpvScalarKind.Float);
                uint fb = CoerceScalar(b, SpvScalarKind.Float);
                uint op = inst.SubOpcode switch
                {
                    0 => 129u, // OpFAdd
                    1 => 131u, // OpFSub
                    2 => 133u, // OpFMul
                    4 => 136u, // OpFDiv
                    6 => 140u, // OpFRem
                    _ => throw new NotSupportedException($"Unsupported DXIL float binary opcode {inst.SubOpcode}.")
                };
                uint res = AllocId();
                Emit(_funcBody, op, _tFloat, res, fa, fb);
                return new SpvVal(res, SpvScalarKind.Float, 32);
            }

            if (ty.Kind == LlvmTypeKind.Integer && ty.BitWidth == 1)
            {
                uint ba = CoerceScalar(a, SpvScalarKind.Bool);
                uint bb = CoerceScalar(b, SpvScalarKind.Bool);
                uint res = AllocId();
                switch (inst.SubOpcode)
                {
                    case 10: Emit(_funcBody, 167, _tBool, res, ba, bb); break; // OpLogicalAnd
                    case 11: Emit(_funcBody, 166, _tBool, res, ba, bb); break; // OpLogicalOr
                    case 12: Emit(_funcBody, 165, _tBool, res, ba, bb); break; // OpLogicalNotEqual (xor)
                    default: throw new NotSupportedException($"Unsupported DXIL i1 binary opcode {inst.SubOpcode}.");
                }
                return new SpvVal(res, SpvScalarKind.Bool, 1);
            }

            uint ua = CoerceScalar(a, SpvScalarKind.Uint);
            uint ub = CoerceScalar(b, SpvScalarKind.Uint);
            uint iRes;
            switch (inst.SubOpcode)
            {
                case 0: iRes = AllocId(); Emit(_funcBody, 128, _tUint, iRes, ua, ub); break; // OpIAdd
                case 1: iRes = AllocId(); Emit(_funcBody, 130, _tUint, iRes, ua, ub); break; // OpISub
                case 2: iRes = AllocId(); Emit(_funcBody, 132, _tUint, iRes, ua, ub); break; // OpIMul
                case 3: iRes = AllocId(); Emit(_funcBody, 134, _tUint, iRes, ua, ub); break; // OpUDiv
                case 4: // OpSDiv
                {
                    uint sa = BitcastToInt(ua);
                    uint sb = BitcastToInt(ub);
                    uint sr = AllocId(); Emit(_funcBody, 135, _tInt, sr, sa, sb);
                    iRes = BitcastToUint(sr);
                    break;
                }
                case 5: iRes = AllocId(); Emit(_funcBody, 137, _tUint, iRes, ua, ub); break; // OpUMod
                case 6: // OpSRem
                {
                    uint sa = BitcastToInt(ua);
                    uint sb = BitcastToInt(ub);
                    uint sr = AllocId(); Emit(_funcBody, 138, _tInt, sr, sa, sb);
                    iRes = BitcastToUint(sr);
                    break;
                }
                case 7: iRes = AllocId(); Emit(_funcBody, 196, _tUint, iRes, ua, ub); break; // OpShiftLeftLogical
                case 8: iRes = AllocId(); Emit(_funcBody, 194, _tUint, iRes, ua, ub); break; // OpShiftRightLogical
                case 9: // OpShiftRightArithmetic
                {
                    uint sa = BitcastToInt(ua);
                    uint sr = AllocId(); Emit(_funcBody, 195, _tInt, sr, sa, ub);
                    iRes = BitcastToUint(sr);
                    break;
                }
                case 10: iRes = AllocId(); Emit(_funcBody, 199, _tUint, iRes, ua, ub); break; // OpBitwiseAnd
                case 11: iRes = AllocId(); Emit(_funcBody, 197, _tUint, iRes, ua, ub); break; // OpBitwiseOr
                case 12: iRes = AllocId(); Emit(_funcBody, 198, _tUint, iRes, ua, ub); break; // OpBitwiseXor
                default:
                    throw new NotSupportedException($"Unsupported DXIL integer binary opcode {inst.SubOpcode}.");
            }
            if (ty.BitWidth < 32)
            {
                uint mask = (1u << ty.BitWidth) - 1u;
                uint masked = AllocId();
                Emit(_funcBody, 199, _tUint, masked, iRes, ConstU32(mask));
                iRes = masked;
            }
            return new SpvVal(iRes, SpvScalarKind.Uint, ty.BitWidth);
        }

        private SpvVal EmitCast(LlvmInstruction inst)
        {
            var src = EvalValue(inst.OperandValueIds[0]);
            var dstTy = _mod.GetType(inst.TypeId);
            if (dstTy.Kind == LlvmTypeKind.Double || (dstTy.Kind == LlvmTypeKind.Integer && dstTy.BitWidth > 32))
            {
                throw new NotSupportedException($"DXIL 64-bit cast target ({dstTy.Kind} {dstTy.BitWidth}) is not supported in SPIR-V 1.0.");
            }

            switch (inst.SubOpcode)
            {
                case 0: // TRUNC
                {
                    uint u = CoerceScalar(src, SpvScalarKind.Uint);
                    if (dstTy.BitWidth == 1)
                    {
                        uint bit = AllocId(); Emit(_funcBody, 199, _tUint, bit, u, _cUint1);
                        uint b = AllocId(); Emit(_funcBody, 171, _tBool, b, bit, _cUint0);
                        return new SpvVal(b, SpvScalarKind.Bool, 1);
                    }
                    uint mask = (1u << dstTy.BitWidth) - 1u;
                    uint m = AllocId(); Emit(_funcBody, 199, _tUint, m, u, ConstU32(mask));
                    return new SpvVal(m, SpvScalarKind.Uint, dstTy.BitWidth);
                }
                case 1: // ZEXT
                {
                    if (src.ScalarKind == SpvScalarKind.Bool)
                    {
                        uint sel = AllocId(); Emit(_funcBody, 169, _tUint, sel, src.Id, _cUint1, _cUint0);
                        return new SpvVal(sel, SpvScalarKind.Uint, dstTy.BitWidth);
                    }
                    uint u = CoerceScalar(src, SpvScalarKind.Uint);
                    if (src.BitWidth < 32)
                    {
                        uint mask = (1u << src.BitWidth) - 1u;
                        uint m = AllocId(); Emit(_funcBody, 199, _tUint, m, u, ConstU32(mask));
                        u = m;
                    }
                    return new SpvVal(u, SpvScalarKind.Uint, dstTy.BitWidth);
                }
                case 2: // SEXT
                {
                    if (src.ScalarKind == SpvScalarKind.Bool)
                    {
                        uint sel = AllocId(); Emit(_funcBody, 169, _tUint, sel, src.Id, ConstU32(0xFFFFFFFFu), _cUint0);
                        return new SpvVal(sel, SpvScalarKind.Uint, dstTy.BitWidth);
                    }
                    uint u = CoerceScalar(src, SpvScalarKind.Uint);
                    if (src.BitWidth < 32)
                    {
                        uint shift = ConstU32((uint)(32 - src.BitWidth));
                        uint s = BitcastToInt(u);
                        uint sl = AllocId(); Emit(_funcBody, 196, _tInt, sl, s, shift);
                        uint sr = AllocId(); Emit(_funcBody, 195, _tInt, sr, sl, shift);
                        u = BitcastToUint(sr);
                    }
                    return new SpvVal(u, SpvScalarKind.Uint, dstTy.BitWidth);
                }
                case 3: // FPTOUI
                {
                    uint f = CoerceScalar(src, SpvScalarKind.Float);
                    uint u = AllocId(); Emit(_funcBody, 109, _tUint, u, f);
                    return new SpvVal(u, SpvScalarKind.Uint, dstTy.BitWidth);
                }
                case 4: // FPTOSI
                {
                    uint f = CoerceScalar(src, SpvScalarKind.Float);
                    uint s = AllocId(); Emit(_funcBody, 110, _tInt, s, f);
                    return new SpvVal(BitcastToUint(s), SpvScalarKind.Uint, dstTy.BitWidth);
                }
                case 5: // UITOFP
                {
                    uint u = CoerceScalar(src, SpvScalarKind.Uint);
                    uint f = AllocId(); Emit(_funcBody, 112, _tFloat, f, u);
                    return new SpvVal(f, SpvScalarKind.Float, 32);
                }
                case 6: // SITOFP
                {
                    uint u = CoerceScalar(src, SpvScalarKind.Uint);
                    uint s = BitcastToInt(u);
                    uint f = AllocId(); Emit(_funcBody, 111, _tFloat, f, s);
                    return new SpvVal(f, SpvScalarKind.Float, 32);
                }
                case 7: // FPTRUNC (f32 -> f16 promoted to f32)
                case 8: // FPEXT (f16 -> f32)
                    return new SpvVal(CoerceScalar(src, SpvScalarKind.Float), SpvScalarKind.Float, 32);
                case 11: // BITCAST
                {
                    if (dstTy.Kind is LlvmTypeKind.Float or LlvmTypeKind.Half)
                    {
                        if (src.ScalarKind == SpvScalarKind.Float) return src;
                        uint f = AllocId(); Emit(_funcBody, 124, _tFloat, f, CoerceScalar(src, SpvScalarKind.Uint));
                        return new SpvVal(f, SpvScalarKind.Float, 32);
                    }
                    if (dstTy.Kind == LlvmTypeKind.Integer)
                    {
                        if (src.ScalarKind == SpvScalarKind.Uint) return src;
                        uint u = AllocId(); Emit(_funcBody, 124, _tUint, u, CoerceScalar(src, SpvScalarKind.Float));
                        return new SpvVal(u, SpvScalarKind.Uint, dstTy.BitWidth);
                    }
                    throw new NotSupportedException($"Unsupported DXIL bitcast target type '{dstTy.Kind}'.");
                }
                default:
                    throw new NotSupportedException($"Unsupported DXIL cast opcode {inst.SubOpcode}.");
            }
        }

        private SpvVal EmitCmp(LlvmInstruction inst)
        {
            var a = EvalValue(inst.OperandValueIds[0]);
            var b = EvalValue(inst.OperandValueIds[1]);
            uint pred = inst.SubOpcode;

            if (pred <= 15u) // FCmp
            {
                if (pred == 0u) return new SpvVal(_cBoolFalse, SpvScalarKind.Bool, 1);
                if (pred == 15u) return new SpvVal(_cBoolTrue, SpvScalarKind.Bool, 1);
                uint fa = CoerceScalar(a, SpvScalarKind.Float);
                uint fb = CoerceScalar(b, SpvScalarKind.Float);
                if (pred == 7u || pred == 8u) // ORD / UNO
                {
                    uint nanA = AllocId(); Emit(_funcBody, 156, _tBool, nanA, fa);
                    uint nanB = AllocId(); Emit(_funcBody, 156, _tBool, nanB, fb);
                    uint uno = AllocId(); Emit(_funcBody, 166, _tBool, uno, nanA, nanB);
                    if (pred == 8u) return new SpvVal(uno, SpvScalarKind.Bool, 1);
                    uint ord = AllocId(); Emit(_funcBody, 168, _tBool, ord, uno);
                    return new SpvVal(ord, SpvScalarKind.Bool, 1);
                }
                uint spvOp = pred switch
                {
                    1 => 180u, // OpFOrdEqual
                    2 => 186u, // OpFOrdGreaterThan
                    3 => 190u, // OpFOrdGreaterThanEqual
                    4 => 184u, // OpFOrdLessThan
                    5 => 188u, // OpFOrdLessThanEqual
                    6 => 182u, // OpFOrdNotEqual
                    9 => 181u, // OpFUnordEqual
                    10 => 187u, // OpFUnordGreaterThan
                    11 => 191u, // OpFUnordGreaterThanEqual
                    12 => 185u, // OpFUnordLessThan
                    13 => 189u, // OpFUnordLessThanEqual
                    14 => 183u, // OpFUnordNotEqual
                    _ => throw new NotSupportedException($"Unsupported DXIL FCmp predicate {pred}.")
                };
                uint r = AllocId();
                Emit(_funcBody, spvOp, _tBool, r, fa, fb);
                return new SpvVal(r, SpvScalarKind.Bool, 1);
            }

            // ICmp (32..41)
            if (a.ScalarKind == SpvScalarKind.Bool && b.ScalarKind == SpvScalarKind.Bool && pred is 32 or 33)
            {
                uint r = AllocId();
                Emit(_funcBody, pred == 32 ? 164u : 165u, _tBool, r, a.Id, b.Id);
                return new SpvVal(r, SpvScalarKind.Bool, 1);
            }

            uint ua = CoerceScalar(a, SpvScalarKind.Uint);
            uint ub = CoerceScalar(b, SpvScalarKind.Uint);
            uint ir = AllocId();
            switch (pred)
            {
                case 32: Emit(_funcBody, 170, _tBool, ir, ua, ub); break; // OpIEqual
                case 33: Emit(_funcBody, 171, _tBool, ir, ua, ub); break; // OpINotEqual
                case 34: Emit(_funcBody, 172, _tBool, ir, ua, ub); break; // OpUGreaterThan
                case 35: Emit(_funcBody, 174, _tBool, ir, ua, ub); break; // OpUGreaterThanEqual
                case 36: Emit(_funcBody, 176, _tBool, ir, ua, ub); break; // OpULessThan
                case 37: Emit(_funcBody, 178, _tBool, ir, ua, ub); break; // OpULessThanEqual
                case 38: Emit(_funcBody, 173, _tBool, ir, BitcastToInt(ua), BitcastToInt(ub)); break; // OpSGreaterThan
                case 39: Emit(_funcBody, 175, _tBool, ir, BitcastToInt(ua), BitcastToInt(ub)); break; // OpSGreaterThanEqual
                case 40: Emit(_funcBody, 177, _tBool, ir, BitcastToInt(ua), BitcastToInt(ub)); break; // OpSLessThan
                case 41: Emit(_funcBody, 179, _tBool, ir, BitcastToInt(ua), BitcastToInt(ub)); break; // OpSLessThanEqual
                default:
                    throw new NotSupportedException($"Unsupported DXIL ICmp predicate {pred}.");
            }
            return new SpvVal(ir, SpvScalarKind.Bool, 1);
        }

        private SpvVal EmitSelect(LlvmInstruction inst)
        {
            uint cond = CoerceScalar(EvalValue(inst.OperandValueIds[0]), SpvScalarKind.Bool);
            var tv = EvalValue(inst.OperandValueIds[1]);
            var fv = EvalValue(inst.OperandValueIds[2]);
            var dstTy = _mod.GetType(inst.TypeId);
            if (dstTy.Kind is LlvmTypeKind.Float or LlvmTypeKind.Half)
            {
                uint res = AllocId();
                Emit(_funcBody, 169, _tFloat, res, cond, CoerceScalar(tv, SpvScalarKind.Float), CoerceScalar(fv, SpvScalarKind.Float));
                return new SpvVal(res, SpvScalarKind.Float, 32);
            }
            if (dstTy.Kind == LlvmTypeKind.Integer && dstTy.BitWidth == 1)
            {
                uint res = AllocId();
                Emit(_funcBody, 169, _tBool, res, cond, CoerceScalar(tv, SpvScalarKind.Bool), CoerceScalar(fv, SpvScalarKind.Bool));
                return new SpvVal(res, SpvScalarKind.Bool, 1);
            }
            uint uRes = AllocId();
            Emit(_funcBody, 169, _tUint, uRes, cond, CoerceScalar(tv, SpvScalarKind.Uint), CoerceScalar(fv, SpvScalarKind.Uint));
            return new SpvVal(uRes, SpvScalarKind.Uint, dstTy.BitWidth);
        }

        private SpvVal EmitExtractValue(LlvmInstruction inst)
        {
            var cur = EvalValue(inst.OperandValueIds[0]);
            foreach (int fieldIdx in inst.Indices)
            {
                if (!cur.IsAggregate || cur.Fields == null || (uint)fieldIdx >= (uint)cur.Fields.Length)
                {
                    throw new InvalidDataException($"DXIL extractvalue index {fieldIdx} out of bounds.");
                }
                cur = cur.Fields[fieldIdx];
            }
            return cur;
        }

        private SpvVal EmitInsertValue(LlvmInstruction inst)
        {
            var agg = EvalValue(inst.OperandValueIds[0]);
            var elt = EvalValue(inst.OperandValueIds[1]);
            if (inst.Indices.Length != 1 || !agg.IsAggregate || agg.Fields == null)
            {
                throw new NotSupportedException("Nested or non-aggregate DXIL insertvalue is not supported.");
            }
            int idx = inst.Indices[0];
            if ((uint)idx >= (uint)agg.Fields.Length)
            {
                throw new InvalidDataException($"DXIL insertvalue index {idx} out of bounds.");
            }
            var copy = (SpvVal[])agg.Fields.Clone();
            copy[idx] = elt;
            return agg with { Fields = copy };
        }

        private SpvVal EmitExtractElement(LlvmInstruction inst)
        {
            var vec = EvalValue(inst.OperandValueIds[0]);
            int idx = GetConstantInt32(inst.OperandValueIds[1]);
            if (!vec.IsAggregate || vec.Fields == null || (uint)idx >= (uint)vec.Fields.Length)
            {
                throw new InvalidDataException($"DXIL extractelement index {idx} out of bounds.");
            }
            return vec.Fields[idx];
        }

        private SpvVal EmitInsertElement(LlvmInstruction inst)
        {
            var vec = EvalValue(inst.OperandValueIds[0]);
            var elt = EvalValue(inst.OperandValueIds[1]);
            int idx = GetConstantInt32(inst.OperandValueIds[2]);
            if (!vec.IsAggregate || vec.Fields == null || (uint)idx >= (uint)vec.Fields.Length)
            {
                throw new InvalidDataException($"DXIL insertelement index {idx} out of bounds.");
            }
            var copy = (SpvVal[])vec.Fields.Clone();
            copy[idx] = elt;
            return vec with { Fields = copy };
        }

        private uint EmitGepPointer(LlvmInstruction inst)
        {
            int baseId = inst.OperandValueIds[0];
            if (!_memVars.TryGetValue(baseId, out var mem))
            {
                throw new NotSupportedException($"DXIL GEP base pointer %{baseId} is not a supported Workgroup or Function memory variable.");
            }
            // operands[1] is the initial pointer dereference index (must be 0 for Workgroup/Function variable).
            int curLlvmTyId = mem.PointeeLlvmTypeId;
            var chainIndices = new List<uint>();
            for (int i = 2; i < inst.OperandValueIds.Length; i++)
            {
                var curTy = _mod.GetType(curLlvmTyId);
                if (curTy.Kind == LlvmTypeKind.Struct)
                {
                    int fieldIdx = GetConstantInt32(inst.OperandValueIds[i]);
                    chainIndices.Add(ConstS32(fieldIdx));
                    curLlvmTyId = curTy.MemberTypeIds[fieldIdx];
                }
                else if (curTy.Kind is LlvmTypeKind.Array or LlvmTypeKind.Vector)
                {
                    uint idxVal = CoerceScalar(EvalValue(inst.OperandValueIds[i]), SpvScalarKind.Uint);
                    chainIndices.Add(idxVal);
                    curLlvmTyId = curTy.ElementTypeId;
                }
            }
            if (chainIndices.Count == 0)
            {
                return mem.VarId;
            }
            uint elemSpv = ConvertLlvmTypeToSpvMemoryType(curLlvmTyId);
            uint resPtrType = GetPointerType(mem.StorageClass, elemSpv);
            uint resPtr = AllocId();
            var ops = new uint[3 + chainIndices.Count];
            ops[0] = resPtrType;
            ops[1] = resPtr;
            ops[2] = mem.VarId;
            for (int i = 0; i < chainIndices.Count; i++) ops[3 + i] = chainIndices[i];
            Emit(_funcBody, 65, ops); // OpAccessChain
            return resPtr;
        }

        private uint ResolvePointerOperand(int ptrValId, out int pointeeLlvmTyId)
        {
            if (_gepPointers.TryGetValue(ptrValId, out uint gepPtr))
            {
                var ptrTy = _mod.GetType(_entry.LocalValues[ptrValId].TypeId);
                pointeeLlvmTyId = ptrTy.ElementTypeId;
                return gepPtr;
            }
            if (_memVars.TryGetValue(ptrValId, out var mem))
            {
                pointeeLlvmTyId = mem.PointeeLlvmTypeId;
                return mem.VarId;
            }
            if (_entry.LocalValues[ptrValId] is LlvmInstruction { InstKind: LlvmInstKind.Gep } gepInst)
            {
                uint p = EmitGepPointer(gepInst);
                _gepPointers[ptrValId] = p;
                pointeeLlvmTyId = _mod.GetType(gepInst.TypeId).ElementTypeId;
                return p;
            }
            throw new NotSupportedException($"DXIL memory operation references unsupported pointer %{ptrValId}.");
        }

        private SpvVal EmitLoad(LlvmInstruction inst)
        {
            uint ptr = ResolvePointerOperand(inst.OperandValueIds[0], out _);
            var ty = _mod.GetType(inst.TypeId);
            if (ty.Kind == LlvmTypeKind.Double || (ty.Kind == LlvmTypeKind.Integer && ty.BitWidth > 32))
            {
                throw new NotSupportedException($"DXIL 64-bit memory load ({ty.Kind} {ty.BitWidth}-bit) is not supported in SPIR-V 1.0.");
            }
            if (ty.Kind is not (LlvmTypeKind.Float or LlvmTypeKind.Half or LlvmTypeKind.Integer))
            {
                throw new NotSupportedException($"DXIL non-scalar memory load of type '{ty.Kind}' is not supported.");
            }
            uint spvTy = ConvertLlvmTypeToSpvMemoryType(inst.TypeId);
            uint loaded = AllocId();
            Emit(_funcBody, 61, spvTy, loaded, ptr);
            return WrapScalarId(loaded, ty);
        }

        private void EmitStore(LlvmInstruction inst)
        {
            var val = EvalValue(inst.OperandValueIds[0]);
            uint ptr = ResolvePointerOperand(inst.OperandValueIds[1], out int pointeeTyId);
            var ty = _mod.GetType(pointeeTyId);
            if (ty.Kind == LlvmTypeKind.Double || (ty.Kind == LlvmTypeKind.Integer && ty.BitWidth > 32))
            {
                throw new NotSupportedException($"DXIL 64-bit memory store ({ty.Kind} {ty.BitWidth}-bit) is not supported in SPIR-V 1.0.");
            }
            if (ty.Kind is not (LlvmTypeKind.Float or LlvmTypeKind.Half or LlvmTypeKind.Integer))
            {
                throw new NotSupportedException($"DXIL non-scalar memory store of type '{ty.Kind}' is not supported.");
            }
            uint scalar = ty.Kind is LlvmTypeKind.Float or LlvmTypeKind.Half
                ? CoerceScalar(val, SpvScalarKind.Float)
                : (ty.Kind == LlvmTypeKind.Integer && ty.BitWidth == 1
                    ? CoerceScalar(val, SpvScalarKind.Bool)
                    : CoerceScalar(val, SpvScalarKind.Uint));
            Emit(_funcBody, 62, ptr, scalar);
        }

        private SpvVal EmitAtomicRmw(LlvmInstruction inst)
        {
            uint ptr = ResolvePointerOperand(inst.OperandValueIds[0], out _);
            uint val = CoerceScalar(EvalValue(inst.OperandValueIds[1]), SpvScalarKind.Uint);
            uint scope = ConstU32(2u); // Workgroup
            uint sem = _cUint0;
            uint spvOp = inst.SubOpcode switch
            {
                0 => 229u, // Xchg -> OpAtomicExchange
                1 => 234u, // Add -> OpAtomicIAdd
                2 => 235u, // Sub -> OpAtomicISub
                3 => 240u, // And -> OpAtomicAnd
                5 => 241u, // Or -> OpAtomicOr
                6 => 242u, // Xor -> OpAtomicXor
                7 => 238u, // Max -> OpAtomicSMax
                8 => 236u, // Min -> OpAtomicSMin
                9 => 239u, // UMax -> OpAtomicUMax
                10 => 237u, // UMin -> OpAtomicUMin
                _ => throw new NotSupportedException($"Unsupported LLVM atomicrmw op {inst.SubOpcode}.")
            };
            uint res = AllocId();
            Emit(_funcBody, spvOp, _tUint, res, ptr, scope, sem, val);
            return new SpvVal(res, SpvScalarKind.Uint, 32);
        }

        private SpvVal EmitCmpXchg(LlvmInstruction inst)
        {
            uint ptr = ResolvePointerOperand(inst.OperandValueIds[0], out _);
            uint cmp = CoerceScalar(EvalValue(inst.OperandValueIds[1]), SpvScalarKind.Uint);
            uint newVal = CoerceScalar(EvalValue(inst.OperandValueIds[2]), SpvScalarKind.Uint);
            uint oldVal = AllocId();
            Emit(_funcBody, 230, _tUint, oldVal, ptr, ConstU32(2u), _cUint0, _cUint0, newVal, cmp);
            uint eq = AllocId();
            Emit(_funcBody, 170, _tBool, eq, oldVal, cmp);
            return new SpvVal(0u, SpvScalarKind.Uint, 32, IsAggregate: true, Fields:
            [
                new SpvVal(oldVal, SpvScalarKind.Uint, 32),
                new SpvVal(eq, SpvScalarKind.Bool, 1)
            ]);
        }

        // DXIL Intrinsic Lowering (dx.op.*)

        private SpvVal? EmitDxilCall(LlvmInstruction inst)
        {
            string callee = GetCalleeName(inst);
            if (!callee.StartsWith("dx.op.", StringComparison.Ordinal))
            {
                throw new NotSupportedException($"Unsupported DXIL call target '{callee}'.");
            }

            int dxOp = GetConstantInt32(inst.OperandValueIds[0]);
            var retTy = _mod.GetType(inst.TypeId);

            switch (dxOp)
            {
                case 57:  // CreateHandle (tracked in PreScan)
                case 216: // AnnotateHandle (tracked in PreScan)
                case 217: // CreateHandleFromBinding (tracked in PreScan)
                case 218: // CreateHandleFromHeap (tracked in PreScan)
                    return null;

                // SM 6.0+ Subgroup intrinsics (SPIR-V 1.3 GroupNonUniform*)
                case 110: // WaveIsFirstLane -> OpGroupNonUniformElect (333)
                {
                    uint r = AllocId();
                    Emit(_funcBody, 333, _tBool, r, ConstU32(3u));
                    return new SpvVal(r, SpvScalarKind.Bool, 1);
                }
                case 111: // WaveGetLaneIndex -> BuiltIn SubgroupLocalInvocationId (41)
                {
                    if (_subgroupLocalIdVar == 0) _subgroupLocalIdVar = DeclareBuiltInInput(_tUint, BuiltInSubgroupLocalInvocationId);
                    uint r = AllocId();
                    Emit(_funcBody, 61, _tUint, r, _subgroupLocalIdVar);
                    return new SpvVal(r, SpvScalarKind.Uint, 32);
                }
                case 112: // WaveGetLaneCount -> BuiltIn SubgroupSize (36)
                {
                    if (_subgroupSizeVar == 0) _subgroupSizeVar = DeclareBuiltInInput(_tUint, BuiltInSubgroupSize);
                    uint r = AllocId();
                    Emit(_funcBody, 61, _tUint, r, _subgroupSizeVar);
                    return new SpvVal(r, SpvScalarKind.Uint, 32);
                }
                case 113: // WaveAnyTrue -> OpGroupNonUniformAny (336)
                {
                    uint pred = CoerceScalar(EvalValue(inst.OperandValueIds[1]), SpvScalarKind.Bool);
                    uint r = AllocId();
                    Emit(_funcBody, 336, _tBool, r, ConstU32(3u), pred);
                    return new SpvVal(r, SpvScalarKind.Bool, 1);
                }
                case 114: // WaveAllTrue -> OpGroupNonUniformAll (335)
                {
                    uint pred = CoerceScalar(EvalValue(inst.OperandValueIds[1]), SpvScalarKind.Bool);
                    uint r = AllocId();
                    Emit(_funcBody, 335, _tBool, r, ConstU32(3u), pred);
                    return new SpvVal(r, SpvScalarKind.Bool, 1);
                }
                case 115: // WaveActiveAllEqual -> OpGroupNonUniformAllEqual (337)
                {
                    var val = EvalValue(inst.OperandValueIds[1]);
                    uint r = AllocId();
                    Emit(_funcBody, 337, _tBool, r, ConstU32(3u), val.Id);
                    return new SpvVal(r, SpvScalarKind.Bool, 1);
                }
                case 116: // WaveActiveBallot -> OpGroupNonUniformBallot (338)
                {
                    uint pred = CoerceScalar(EvalValue(inst.OperandValueIds[1]), SpvScalarKind.Bool);
                    uint vec = AllocId();
                    Emit(_funcBody, 338, _tUvec4, vec, ConstU32(3u), pred);
                    var fields = new SpvVal[4];
                    for (int c = 0; c < 4; c++)
                    {
                        fields[c] = new SpvVal(ExtractComp(_tUint, vec, (uint)c), SpvScalarKind.Uint, 32);
                    }
                    return new SpvVal(0u, SpvScalarKind.Uint, 32, IsAggregate: true, Fields: fields);
                }
                case 117: // WaveReadLaneAt -> OpGroupNonUniformShuffle (345)
                {
                    var val = EvalValue(inst.OperandValueIds[1]);
                    uint lane = CoerceScalar(EvalValue(inst.OperandValueIds[2]), SpvScalarKind.Uint);
                    uint spvTy = val.ScalarKind == SpvScalarKind.Float ? _tFloat : val.ScalarKind == SpvScalarKind.Bool ? _tBool : _tUint;
                    uint r = AllocId();
                    Emit(_funcBody, 345, spvTy, r, ConstU32(3u), val.Id, lane);
                    return new SpvVal(r, val.ScalarKind, val.BitWidth);
                }
                case 118: // WaveReadLaneFirst -> OpGroupNonUniformBroadcastFirst (339)
                {
                    var val = EvalValue(inst.OperandValueIds[1]);
                    uint spvTy = val.ScalarKind == SpvScalarKind.Float ? _tFloat : val.ScalarKind == SpvScalarKind.Bool ? _tBool : _tUint;
                    uint r = AllocId();
                    Emit(_funcBody, 339, spvTy, r, ConstU32(3u), val.Id);
                    return new SpvVal(r, val.ScalarKind, val.BitWidth);
                }
                case 119: // WaveActiveOp(value, opKind, sop) -> Reduce (0)
                    return EmitSubgroupArithmeticOp(inst, groupOp: 0u);
                case 120: // WaveActiveBit(value, opKind) -> BitwiseAnd/Or/Xor
                    return EmitSubgroupBitOp(inst);
                case 121: // WavePrefixOp(value, opKind, sop) -> ExclusiveScan (2)
                    return EmitSubgroupArithmeticOp(inst, groupOp: 2u);
                case 122: // QuadReadLaneAt -> OpGroupNonUniformQuadBroadcast (365)
                {
                    var val = EvalValue(inst.OperandValueIds[1]);
                    uint lane = CoerceScalar(EvalValue(inst.OperandValueIds[2]), SpvScalarKind.Uint);
                    uint spvTy = val.ScalarKind == SpvScalarKind.Float ? _tFloat : val.ScalarKind == SpvScalarKind.Bool ? _tBool : _tUint;
                    uint r = AllocId();
                    Emit(_funcBody, 365, spvTy, r, ConstU32(3u), val.Id, lane);
                    return new SpvVal(r, val.ScalarKind, val.BitWidth);
                }
                case 123: // QuadOp(value, op) -> OpGroupNonUniformQuadSwap (366)
                {
                    var val = EvalValue(inst.OperandValueIds[1]);
                    uint dir = ConstU32((uint)Math.Clamp(GetConstantInt32(inst.OperandValueIds[2]), 0, 2));
                    uint spvTy = val.ScalarKind == SpvScalarKind.Float ? _tFloat : val.ScalarKind == SpvScalarKind.Bool ? _tBool : _tUint;
                    uint r = AllocId();
                    Emit(_funcBody, 366, spvTy, r, ConstU32(3u), val.Id, dir);
                    return new SpvVal(r, val.ScalarKind, val.BitWidth);
                }

                case 4: // LoadInput(4, inputSigId, rowIndex, colIndex, gsVertexAxis)
                    return EmitLoadInput(inst, retTy);

                case 5: // StoreOutput(5, outputSigId, rowIndex, colIndex, value)
                    EmitStoreOutput(inst);
                    return null;

                // Unary float math (6..29)
                case 6: // FAbs
                    return EmitGlslUnaryF32(GlslFAbs, inst.OperandValueIds[1]);
                case 7: // Saturate
                {
                    uint v = CoerceScalar(EvalValue(inst.OperandValueIds[1]), SpvScalarKind.Float);
                    uint r = AllocId();
                    Emit(_funcBody, 12, _tFloat, r, _glslExtId, GlslFClamp, v, _cFloat0, _cFloat1);
                    return new SpvVal(r, SpvScalarKind.Float, 32);
                }
                case 8: // IsNaN
                {
                    uint v = CoerceScalar(EvalValue(inst.OperandValueIds[1]), SpvScalarKind.Float);
                    uint r = AllocId(); Emit(_funcBody, 156, _tBool, r, v);
                    return new SpvVal(r, SpvScalarKind.Bool, 1);
                }
                case 9: // IsInf
                {
                    uint v = CoerceScalar(EvalValue(inst.OperandValueIds[1]), SpvScalarKind.Float);
                    uint r = AllocId(); Emit(_funcBody, 157, _tBool, r, v);
                    return new SpvVal(r, SpvScalarKind.Bool, 1);
                }
                case 10: // IsFinite
                {
                    uint v = CoerceScalar(EvalValue(inst.OperandValueIds[1]), SpvScalarKind.Float);
                    uint n = AllocId(); Emit(_funcBody, 156, _tBool, n, v);
                    uint inf = AllocId(); Emit(_funcBody, 157, _tBool, inf, v);
                    uint bad = AllocId(); Emit(_funcBody, 166, _tBool, bad, n, inf);
                    uint r = AllocId(); Emit(_funcBody, 168, _tBool, r, bad);
                    return new SpvVal(r, SpvScalarKind.Bool, 1);
                }
                case 11: // IsNormal
                {
                    uint v = CoerceScalar(EvalValue(inst.OperandValueIds[1]), SpvScalarKind.Float);
                    uint bits = AllocId(); Emit(_funcBody, 124, _tUint, bits, v);
                    uint exp = AllocId(); Emit(_funcBody, 199, _tUint, exp, bits, ConstU32(0x7F800000u));
                    uint notZero = AllocId(); Emit(_funcBody, 171, _tBool, notZero, exp, _cUint0);
                    uint notMax = AllocId(); Emit(_funcBody, 171, _tBool, notMax, exp, ConstU32(0x7F800000u));
                    uint r = AllocId(); Emit(_funcBody, 167, _tBool, r, notZero, notMax);
                    return new SpvVal(r, SpvScalarKind.Bool, 1);
                }
                case 12: return EmitGlslUnaryF32(GlslCos, inst.OperandValueIds[1]);
                case 13: return EmitGlslUnaryF32(GlslSin, inst.OperandValueIds[1]);
                case 14: return EmitGlslUnaryF32(GlslTan, inst.OperandValueIds[1]);
                case 15: return EmitGlslUnaryF32(GlslAcos, inst.OperandValueIds[1]);
                case 16: return EmitGlslUnaryF32(GlslAsin, inst.OperandValueIds[1]);
                case 17: return EmitGlslUnaryF32(GlslAtan, inst.OperandValueIds[1]);
                case 18: return EmitGlslUnaryF32(GlslCosh, inst.OperandValueIds[1]);
                case 19: return EmitGlslUnaryF32(GlslSinh, inst.OperandValueIds[1]);
                case 20: return EmitGlslUnaryF32(GlslTanh, inst.OperandValueIds[1]);
                case 21: return EmitGlslUnaryF32(GlslExp2, inst.OperandValueIds[1]);
                case 22: return EmitGlslUnaryF32(GlslFract, inst.OperandValueIds[1]);
                case 23: return EmitGlslUnaryF32(GlslLog2, inst.OperandValueIds[1]);
                case 24: return EmitGlslUnaryF32(GlslSqrt, inst.OperandValueIds[1]);
                case 25: return EmitGlslUnaryF32(GlslInverseSqrt, inst.OperandValueIds[1]);
                case 26: return EmitGlslUnaryF32(GlslRoundEven, inst.OperandValueIds[1]);
                case 27: return EmitGlslUnaryF32(GlslFloor, inst.OperandValueIds[1]);
                case 28: return EmitGlslUnaryF32(GlslCeil, inst.OperandValueIds[1]);
                case 29: return EmitGlslUnaryF32(GlslTrunc, inst.OperandValueIds[1]);

                // Bitwise unary (30..34)
                case 30: // Bfrev
                {
                    uint u = CoerceScalar(EvalValue(inst.OperandValueIds[1]), SpvScalarKind.Uint);
                    uint r = AllocId(); Emit(_funcBody, 204, _tUint, r, u);
                    return new SpvVal(r, SpvScalarKind.Uint, 32);
                }
                case 31: // Countbits
                {
                    uint u = CoerceScalar(EvalValue(inst.OperandValueIds[1]), SpvScalarKind.Uint);
                    uint r = AllocId(); Emit(_funcBody, 205, _tUint, r, u);
                    return new SpvVal(r, SpvScalarKind.Uint, 32);
                }
                case 32: // FirstbitLo
                {
                    uint u = CoerceScalar(EvalValue(inst.OperandValueIds[1]), SpvScalarKind.Uint);
                    uint r = AllocId(); Emit(_funcBody, 12, _tUint, r, _glslExtId, GlslFindILsb, u);
                    return new SpvVal(r, SpvScalarKind.Uint, 32);
                }
                case 33: // FirstbitHi (DXIL returns 31 - msb, or 0xFFFFFFFF if 0)
                case 34: // FirstbitSHi
                {
                    uint u = CoerceScalar(EvalValue(inst.OperandValueIds[1]), SpvScalarKind.Uint);
                    uint msb;
                    if (dxOp == 33)
                    {
                        msb = AllocId(); Emit(_funcBody, 12, _tUint, msb, _glslExtId, GlslFindUMsb, u);
                    }
                    else
                    {
                        uint s = BitcastToInt(u);
                        uint sm = AllocId(); Emit(_funcBody, 12, _tInt, sm, _glslExtId, GlslFindSMsb, s);
                        msb = BitcastToUint(sm);
                    }
                    uint isNeg1 = AllocId(); Emit(_funcBody, 170, _tBool, isNeg1, msb, ConstU32(0xFFFFFFFFu));
                    uint fromHi = AllocId(); Emit(_funcBody, 130, _tUint, fromHi, ConstU32(31u), msb);
                    uint r = AllocId(); Emit(_funcBody, 169, _tUint, r, isNeg1, ConstU32(0xFFFFFFFFu), fromHi);
                    return new SpvVal(r, SpvScalarKind.Uint, 32);
                }

                // Binary math (35..40)
                case 35: return EmitGlslBinaryF32(GlslFMax, inst.OperandValueIds[1], inst.OperandValueIds[2]);
                case 36: return EmitGlslBinaryF32(GlslFMin, inst.OperandValueIds[1], inst.OperandValueIds[2]);
                case 37: return EmitGlslBinaryS32(GlslSMax, inst.OperandValueIds[1], inst.OperandValueIds[2]);
                case 38: return EmitGlslBinaryS32(GlslSMin, inst.OperandValueIds[1], inst.OperandValueIds[2]);
                case 39: return EmitGlslBinaryU32(GlslUMax, inst.OperandValueIds[1], inst.OperandValueIds[2]);
                case 40: return EmitGlslBinaryU32(GlslUMin, inst.OperandValueIds[1], inst.OperandValueIds[2]);

                // Tertiary math (46..53)
                case 46: // FMad
                case 47: // Fma
                {
                    uint a = CoerceScalar(EvalValue(inst.OperandValueIds[1]), SpvScalarKind.Float);
                    uint b = CoerceScalar(EvalValue(inst.OperandValueIds[2]), SpvScalarKind.Float);
                    uint c = CoerceScalar(EvalValue(inst.OperandValueIds[3]), SpvScalarKind.Float);
                    uint r = AllocId(); Emit(_funcBody, 12, _tFloat, r, _glslExtId, GlslFma, a, b, c);
                    return new SpvVal(r, SpvScalarKind.Float, 32);
                }
                case 48: // IMad
                case 49: // UMad
                {
                    uint a = CoerceScalar(EvalValue(inst.OperandValueIds[1]), SpvScalarKind.Uint);
                    uint b = CoerceScalar(EvalValue(inst.OperandValueIds[2]), SpvScalarKind.Uint);
                    uint c = CoerceScalar(EvalValue(inst.OperandValueIds[3]), SpvScalarKind.Uint);
                    uint m = AllocId(); Emit(_funcBody, 132, _tUint, m, a, b);
                    uint r = AllocId(); Emit(_funcBody, 128, _tUint, r, m, c);
                    return new SpvVal(r, SpvScalarKind.Uint, 32);
                }
                case 51: // Ibfe(width, offset, val)
                {
                    uint w = CoerceScalar(EvalValue(inst.OperandValueIds[1]), SpvScalarKind.Uint);
                    uint o = CoerceScalar(EvalValue(inst.OperandValueIds[2]), SpvScalarKind.Uint);
                    uint v = BitcastToInt(CoerceScalar(EvalValue(inst.OperandValueIds[3]), SpvScalarKind.Uint));
                    uint s = AllocId(); Emit(_funcBody, 202, _tInt, s, v, o, w); // OpBitFieldSExtract
                    return new SpvVal(BitcastToUint(s), SpvScalarKind.Uint, 32);
                }
                case 52: // Ubfe(width, offset, val)
                {
                    uint w = CoerceScalar(EvalValue(inst.OperandValueIds[1]), SpvScalarKind.Uint);
                    uint o = CoerceScalar(EvalValue(inst.OperandValueIds[2]), SpvScalarKind.Uint);
                    uint v = CoerceScalar(EvalValue(inst.OperandValueIds[3]), SpvScalarKind.Uint);
                    uint r = AllocId(); Emit(_funcBody, 203, _tUint, r, v, o, w); // OpBitFieldUExtract
                    return new SpvVal(r, SpvScalarKind.Uint, 32);
                }
                case 53: // Bfi(width, offset, insert, base)
                {
                    uint w = CoerceScalar(EvalValue(inst.OperandValueIds[1]), SpvScalarKind.Uint);
                    uint o = CoerceScalar(EvalValue(inst.OperandValueIds[2]), SpvScalarKind.Uint);
                    uint ins = CoerceScalar(EvalValue(inst.OperandValueIds[3]), SpvScalarKind.Uint);
                    uint bas = CoerceScalar(EvalValue(inst.OperandValueIds[4]), SpvScalarKind.Uint);
                    uint r = AllocId(); Emit(_funcBody, 201, _tUint, r, bas, ins, o, w);
                    return new SpvVal(r, SpvScalarKind.Uint, 32);
                }

                // Dot products (54..56)
                case 54: return EmitDot(inst, 2);
                case 55: return EmitDot(inst, 3);
                case 56: return EmitDot(inst, 4);

                // Constant buffer loads (58, 59)
                case 58: return EmitCBufferLoad(inst, retTy);
                case 59: return EmitCBufferLoadLegacy(inst, retTy);

                // Texture sampling & loads/stores (60..67)
                case 60:
                case 61:
                case 62:
                case 63:
                case 64:
                case 65:
                    return EmitTextureSample(inst, dxOp, retTy);
                case 66:
                    return EmitTextureLoad(inst, retTy);
                case 67:
                    EmitTextureStore(inst);
                    return null;

                // Buffer loads/stores (68, 69, 139, 140)
                case 68:
                    return EmitBufferLoad(inst, isRaw: false, retTy);
                case 69:
                    EmitBufferStore(inst, isRaw: false);
                    return null;
                case 139:
                    return EmitBufferLoad(inst, isRaw: true, retTy);
                case 140:
                    EmitBufferStore(inst, isRaw: true);
                    return null;

                case 72: // GetDimensions
                    return EmitGetDimensions(inst);
                case 73: // TextureGather
                case 74: // TextureGatherCmp
                    return EmitTextureGather(inst, isCmp: dxOp == 74, retTy);

                // Atomics & Barriers (78, 79, 80)
                case 78:
                    return EmitAtomicBinOp(inst);
                case 79:
                    return EmitAtomicCompareExchange(inst);
                case 80:
                    EmitBarrier(inst);
                    return null;

                // Pixel discard & derivatives (82..86)
                case 82:
                    EmitDiscard(inst);
                    return null;
                case 83: return EmitDeriv(213u, inst.OperandValueIds[1]); // OpDPdxCoarse
                case 84: return EmitDeriv(214u, inst.OperandValueIds[1]); // OpDPdyCoarse
                case 85: return EmitDeriv(210u, inst.OperandValueIds[1]); // OpDPdxFine
                case 86: return EmitDeriv(211u, inst.OperandValueIds[1]); // OpDPdyFine

                // Compute thread IDs (93..96)
                case 93: return EmitComputeBuiltInVec3(_csGlobalIdVar, inst.OperandValueIds[1]);
                case 94: return EmitComputeBuiltInVec3(_csWorkgroupIdVar, inst.OperandValueIds[1]);
                case 95: return EmitComputeBuiltInVec3(_csLocalIdVar, inst.OperandValueIds[1]);
                case 96:
                {
                    uint r = AllocId();
                    Emit(_funcBody, 61, _tUint, r, _csLocalIndexVar);
                    return new SpvVal(r, SpvScalarKind.Uint, 32);
                }

                // Legacy F32 <-> F16 conversion (130, 131)
                case 130: // LegacyF32ToF16
                {
                    uint f = CoerceScalar(EvalValue(inst.OperandValueIds[1]), SpvScalarKind.Float);
                    uint v2 = AllocId(); Emit(_funcBody, 80, _tVec2, v2, f, _cFloat0);
                    uint packed = AllocId(); Emit(_funcBody, 12, _tUint, packed, _glslExtId, GlslPackHalf2x16, v2);
                    uint lo = AllocId(); Emit(_funcBody, 199, _tUint, lo, packed, ConstU32(0xFFFFu));
                    return new SpvVal(lo, SpvScalarKind.Uint, 32);
                }
                case 131: // LegacyF16ToF32
                {
                    uint u = CoerceScalar(EvalValue(inst.OperandValueIds[1]), SpvScalarKind.Uint);
                    uint v2 = AllocId(); Emit(_funcBody, 12, _tVec2, v2, _glslExtId, GlslUnpackHalf2x16, u);
                    uint f = AllocId(); Emit(_funcBody, 81, _tFloat, f, v2, 0u);
                    return new SpvVal(f, SpvScalarKind.Float, 32);
                }

                default:
                    throw new NotSupportedException($"Unsupported DXIL intrinsic '{callee}' (opcode {dxOp}).");
            }
        }

        private SpvVal EmitLoadInput(LlvmInstruction inst, LlvmType retTy)
        {
            int sigId = GetConstantInt32(inst.OperandValueIds[1]);
            int colIdx = GetConstantInt32(inst.OperandValueIds[3]);
            if (!_inputSigs.TryGetValue(sigId, out var sig))
            {
                throw new InvalidDataException($"DXIL loadInput references unknown input signature ID {sigId}.");
            }
            if (!TryGetConstantInt32(inst.OperandValueIds[2], out int rowIdx))
            {
                throw new NotSupportedException($"Dynamic non-constant signature rowIndex in DXIL loadInput for '{sig.Elem.SemanticName}' is not supported.");
            }
            if ((uint)rowIdx >= (uint)sig.RowVarIds.Length)
            {
                throw new NotSupportedException($"DXIL loadInput rowIndex {rowIdx} is out of bounds [0..{sig.RowVarIds.Length}) for '{sig.Elem.SemanticName}'.");
            }
            int channelIdx = sig.Elem.StartCol + colIdx;
            if (colIdx < 0 || channelIdx < 0 || channelIdx > 3)
            {
                throw new InvalidDataException($"DXIL loadInput column index {colIdx} (startCol {sig.Elem.StartCol}) out of bounds for '{sig.Elem.SemanticName}'.");
            }

            uint rowVarId = sig.RowVarIds[rowIdx];
            if (sig.IsBuiltIn)
            {
                if (sig.BuiltInKind is BuiltInVertexIndex or BuiltInInstanceIndex)
                {
                    uint r = AllocId(); Emit(_funcBody, 61, _tUint, r, rowVarId);
                    return new SpvVal(r, SpvScalarKind.Uint, 32);
                }
                if (sig.BuiltInKind is BuiltInSampleId or BuiltInPrimitiveId)
                {
                    uint s = AllocId(); Emit(_funcBody, 61, _tInt, s, rowVarId);
                    return new SpvVal(BitcastToUint(s), SpvScalarKind.Uint, 32);
                }
                if (sig.BuiltInKind == BuiltInFrontFacing)
                {
                    uint b = AllocId(); Emit(_funcBody, 61, _tBool, b, rowVarId);
                    if (retTy.Kind == LlvmTypeKind.Integer && retTy.BitWidth == 1)
                    {
                        return new SpvVal(b, SpvScalarKind.Bool, 1);
                    }
                    uint u = AllocId(); Emit(_funcBody, 169, _tUint, u, b, _cUint1, _cUint0);
                    return new SpvVal(u, SpvScalarKind.Uint, 32);
                }
                if (sig.BuiltInKind == BuiltInFragCoord)
                {
                    uint v4 = AllocId(); Emit(_funcBody, 61, _tVec4, v4, rowVarId);
                    uint comp = AllocId(); Emit(_funcBody, 81, _tFloat, comp, v4, (uint)channelIdx);
                    return new SpvVal(comp, SpvScalarKind.Float, 32);
                }
            }

            uint vecType = Vec4ForComp(sig.CompSpvType);
            uint loadedVec = AllocId();
            Emit(_funcBody, 61, vecType, loadedVec, rowVarId);
            uint scalar = AllocId();
            Emit(_funcBody, 81, sig.CompSpvType, scalar, loadedVec, (uint)channelIdx);

            if (sig.CompSpvType == _tInt) scalar = BitcastToUint(scalar);
            if (retTy.Kind is LlvmTypeKind.Float or LlvmTypeKind.Half)
            {
                if (sig.CompSpvType != _tFloat)
                {
                    uint bf = AllocId(); Emit(_funcBody, 124, _tFloat, bf, scalar);
                    scalar = bf;
                }
                return new SpvVal(scalar, SpvScalarKind.Float, 32);
            }
            if (sig.CompSpvType == _tFloat)
            {
                uint bu = AllocId(); Emit(_funcBody, 124, _tUint, bu, scalar);
                scalar = bu;
            }
            return new SpvVal(scalar, SpvScalarKind.Uint, retTy.BitWidth > 0 ? retTy.BitWidth : 32);
        }

        private void EmitStoreOutput(LlvmInstruction inst)
        {
            int sigId = GetConstantInt32(inst.OperandValueIds[1]);
            int colIdx = GetConstantInt32(inst.OperandValueIds[3]);
            var val = EvalValue(inst.OperandValueIds[4]);
            if (!_outputSigs.TryGetValue(sigId, out var sig))
            {
                throw new InvalidDataException($"DXIL storeOutput references unknown output signature ID {sigId}.");
            }
            if (!TryGetConstantInt32(inst.OperandValueIds[2], out int rowIdx))
            {
                throw new NotSupportedException($"Dynamic non-constant signature rowIndex in DXIL storeOutput for '{sig.Elem.SemanticName}' is not supported.");
            }
            if ((uint)rowIdx >= (uint)sig.RowShadowVarIds.Length)
            {
                throw new NotSupportedException($"DXIL storeOutput rowIndex {rowIdx} is out of bounds [0..{sig.RowShadowVarIds.Length}) for '{sig.Elem.SemanticName}'.");
            }
            int channel = sig.Elem.StartCol + colIdx;
            if (colIdx < 0 || channel < 0 || channel > 3)
            {
                throw new InvalidDataException($"DXIL storeOutput column index {colIdx} (startCol {sig.Elem.StartCol}) out of bounds for '{sig.Elem.SemanticName}'.");
            }

            uint shadowVarId = sig.RowShadowVarIds[rowIdx];
            if (sig.IsBuiltIn && sig.BuiltInKind is BuiltInLayer or BuiltInViewportIndex)
            {
                uint s = BitcastToInt(CoerceScalar(val, SpvScalarKind.Uint));
                Emit(_funcBody, 62, shadowVarId, s);
                return;
            }
            if (sig.IsBuiltIn && sig.BuiltInKind == BuiltInFragDepth)
            {
                uint f = CoerceScalar(val, SpvScalarKind.Float);
                Emit(_funcBody, 62, shadowVarId, f);
                return;
            }

            uint elemPtrType = GetPointerType(ScFunction, sig.CompSpvType);
            uint compPtr = AllocId();
            Emit(_funcBody, 65, elemPtrType, compPtr, shadowVarId, ConstS32(channel));

            uint toStore;
            if (sig.CompSpvType == _tFloat)
            {
                toStore = val.ScalarKind == SpvScalarKind.Float ? val.Id : BitcastToFloat(CoerceScalar(val, SpvScalarKind.Uint));
            }
            else if (sig.CompSpvType == _tInt)
            {
                toStore = BitcastToInt(val.ScalarKind == SpvScalarKind.Float ? BitcastToUint(val.Id) : CoerceScalar(val, SpvScalarKind.Uint));
            }
            else
            {
                toStore = val.ScalarKind == SpvScalarKind.Float ? BitcastToUint(val.Id) : CoerceScalar(val, SpvScalarKind.Uint);
            }
            Emit(_funcBody, 62, compPtr, toStore);
        }

        private SpvVal EmitCBufferLoadLegacy(LlvmInstruction inst, LlvmType retTy)
        {
            if (retTy.Kind != LlvmTypeKind.Struct || retTy.MemberTypeIds.Length != 4)
            {
                throw new NotSupportedException(
                    $"DXIL cbufferLoadLegacy return type ({retTy.Kind} with {retTy.MemberTypeIds.Length} fields) is not supported; only 4x32-bit cbufferRet loads are supported.");
            }
            bool isFloat = false;
            for (int m = 0; m < 4; m++)
            {
                var mTy = _mod.GetType(retTy.MemberTypeIds[m]);
                bool mIsFloat = mTy.Kind == LlvmTypeKind.Float;
                bool mIsInt32 = mTy.Kind == LlvmTypeKind.Integer && mTy.BitWidth == 32;
                if (!mIsFloat && !mIsInt32)
                {
                    throw new NotSupportedException(
                        $"DXIL cbufferLoadLegacy member type {mTy.Kind} ({mTy.BitWidth}-bit) is not supported in SPIR-V 1.0 (only 32-bit float/int/uint).");
                }
                if (m == 0) isFloat = mIsFloat;
            }

            uint regIndex = CoerceScalar(EvalValue(inst.OperandValueIds[2]), SpvScalarKind.Uint);
            uint vecPtr = EmitCbVec4Pointer(inst.OperandValueIds[1], regIndex);
            uint vec = AllocId();
            Emit(_funcBody, 61, _tVec4, vec, vecPtr);

            var fields = new SpvVal[4];
            for (int c = 0; c < 4; c++)
            {
                uint comp = AllocId();
                Emit(_funcBody, 81, _tFloat, comp, vec, (uint)c);
                if (isFloat)
                {
                    fields[c] = new SpvVal(comp, SpvScalarKind.Float, 32);
                }
                else
                {
                    uint u = AllocId(); Emit(_funcBody, 124, _tUint, u, comp);
                    fields[c] = new SpvVal(u, SpvScalarKind.Uint, 32);
                }
            }
            return new SpvVal(0u, isFloat ? SpvScalarKind.Float : SpvScalarKind.Uint, 32, IsAggregate: true, Fields: fields);
        }

        private SpvVal EmitCBufferLoad(LlvmInstruction inst, LlvmType retTy)
        {
            bool isFloat32 = retTy.Kind == LlvmTypeKind.Float;
            bool isInt32 = retTy.Kind == LlvmTypeKind.Integer && retTy.BitWidth == 32;
            if (!isFloat32 && !isInt32)
            {
                throw new NotSupportedException(
                    $"DXIL cbufferLoad return type {retTy.Kind} ({retTy.BitWidth}-bit) is not supported in SPIR-V 1.0 (only 32-bit scalar float/int/uint).");
            }
            if (TryGetConstantInt32(inst.OperandValueIds[2], out int constByteOff) && (constByteOff < 0 || (constByteOff & 3) != 0))
            {
                throw new NotSupportedException($"DXIL cbufferLoad unaligned byte offset {constByteOff} is not supported (requires 4-byte alignment).");
            }

            uint byteOff = CoerceScalar(EvalValue(inst.OperandValueIds[2]), SpvScalarKind.Uint);
            uint vecIdx = AllocId(); Emit(_funcBody, 194, _tUint, vecIdx, byteOff, ConstU32(4u));
            uint wordInVec = AllocId(); Emit(_funcBody, 194, _tUint, wordInVec, byteOff, ConstU32(2u));
            uint compIdx = AllocId(); Emit(_funcBody, 199, _tUint, compIdx, wordInVec, ConstU32(3u));

            uint ptrF = EmitCbFloatPointer(inst.OperandValueIds[1], vecIdx, compIdx);
            uint f = AllocId();
            Emit(_funcBody, 61, _tFloat, f, ptrF);

            if (isFloat32)
            {
                return new SpvVal(f, SpvScalarKind.Float, 32);
            }
            uint u = AllocId(); Emit(_funcBody, 124, _tUint, u, f);
            return new SpvVal(u, SpvScalarKind.Uint, 32);
        }

        private SpvVal EmitTextureSample(LlvmInstruction inst, int dxOp, LlvmType retTy)
        {
            if (dxOp is 60 or 61 or 64 && _refl.Stage != DxbcShaderStage.Pixel)
            {
                throw new NotSupportedException($"DXIL implicit-LOD texture sample (opcode {dxOp}) is only supported in Pixel shaders.");
            }

            LoadSampledTextureHandle(
                inst.OperandValueIds[1],
                out uint img,
                out uint sampledImgTypeId,
                out var texKind,
                out uint sampledCompType,
                out bool texNonUniform);
            LoadSamplerHandle(inst.OperandValueIds[2], out uint smp, out bool smpNonUniform);
            uint combined = AllocId(); Emit(_funcBody, 86, sampledImgTypeId, combined, img, smp);
            if (texNonUniform || smpNonUniform) Decorate(combined, DecNonUniform);

            uint coord = BuildSampleCoord(texKind, inst.OperandValueIds[3], inst.OperandValueIds[4], inst.OperandValueIds[5], inst.OperandValueIds[6]);
            bool hasOffset = TryBuildConstTexOffset(texKind, inst.OperandValueIds[7], inst.OperandValueIds[8], inst.OperandValueIds[9], out uint offsetId);

            bool isCmp = dxOp is 64 or 65;
            uint resultVecType = isCmp ? _tFloat : Vec4ForComp(sampledCompType);
            uint sampledId = AllocId();

            var extraMask = 0u;
            var extraOps = new List<uint>();

            switch (dxOp)
            {
                case 60: // Sample
                    if (hasOffset) { extraMask |= 0x08u; extraOps.Add(offsetId); }
                    EmitSampleInstruction(87u, resultVecType, sampledId, combined, coord, drefId: 0u, extraMask, extraOps);
                    break;
                case 61: // SampleBias
                    extraMask |= 0x01u;
                    extraOps.Add(CoerceScalar(EvalValue(inst.OperandValueIds[10]), SpvScalarKind.Float));
                    if (hasOffset) { extraMask |= 0x08u; extraOps.Add(offsetId); }
                    EmitSampleInstruction(87u, resultVecType, sampledId, combined, coord, drefId: 0u, extraMask, extraOps);
                    break;
                case 62: // SampleLevel
                    extraMask |= 0x02u;
                    extraOps.Add(CoerceScalar(EvalValue(inst.OperandValueIds[10]), SpvScalarKind.Float));
                    if (hasOffset) { extraMask |= 0x08u; extraOps.Add(offsetId); }
                    EmitSampleInstruction(88u, resultVecType, sampledId, combined, coord, drefId: 0u, extraMask, extraOps);
                    break;
                case 63: // SampleGrad
                {
                    uint ddx = BuildGradVector(texKind, inst.OperandValueIds[10], inst.OperandValueIds[11], inst.OperandValueIds[12]);
                    uint ddy = BuildGradVector(texKind, inst.OperandValueIds[13], inst.OperandValueIds[14], inst.OperandValueIds[15]);
                    extraMask |= 0x04u;
                    extraOps.Add(ddx);
                    extraOps.Add(ddy);
                    if (hasOffset) { extraMask |= 0x08u; extraOps.Add(offsetId); }
                    EmitSampleInstruction(88u, resultVecType, sampledId, combined, coord, drefId: 0u, extraMask, extraOps);
                    break;
                }
                case 64: // SampleCmp
                {
                    uint dref = CoerceScalar(EvalValue(inst.OperandValueIds[10]), SpvScalarKind.Float);
                    if (hasOffset) { extraMask |= 0x08u; extraOps.Add(offsetId); }
                    EmitSampleInstruction(89u, _tFloat, sampledId, combined, coord, dref, extraMask, extraOps);
                    break;
                }
                case 65: // SampleCmpLevelZero
                {
                    uint dref = CoerceScalar(EvalValue(inst.OperandValueIds[10]), SpvScalarKind.Float);
                    extraMask |= 0x02u;
                    extraOps.Add(_cFloat0);
                    if (hasOffset) { extraMask |= 0x08u; extraOps.Add(offsetId); }
                    EmitSampleInstruction(90u, _tFloat, sampledId, combined, coord, dref, extraMask, extraOps);
                    break;
                }
            }

            if (isCmp)
            {
                return BuildResRetScalar(sampledId, retTy);
            }
            return BuildResRetFromVec4(sampledId, sampledCompType, retTy);
        }

        private void EmitSampleInstruction(uint spvOp, uint resType, uint resId, uint sampledImg, uint coord, uint drefId, uint imgMask, List<uint> imgOps)
        {
            var ops = new List<uint>(8) { resType, resId, sampledImg, coord };
            if (drefId != 0u) ops.Add(drefId);
            if (imgMask != 0u)
            {
                ops.Add(imgMask);
                ops.AddRange(imgOps);
            }
            Emit(_funcBody, spvOp, ops.ToArray());
        }

        private SpvVal EmitTextureGather(LlvmInstruction inst, bool isCmp, LlvmType retTy)
        {
            LoadSampledTextureHandle(
                inst.OperandValueIds[1],
                out uint img,
                out uint sampledImgTypeId,
                out var texKind,
                out uint sampledCompType,
                out bool texNonUniform);
            LoadSamplerHandle(inst.OperandValueIds[2], out uint smp, out bool smpNonUniform);
            uint combined = AllocId(); Emit(_funcBody, 86, sampledImgTypeId, combined, img, smp);
            if (texNonUniform || smpNonUniform) Decorate(combined, DecNonUniform);

            uint coord = BuildSampleCoord(texKind, inst.OperandValueIds[3], inst.OperandValueIds[4], inst.OperandValueIds[5], inst.OperandValueIds[6]);
            bool hasOffset = TryBuildConstTexOffset(texKind, inst.OperandValueIds[7], inst.OperandValueIds[8], -1, out uint offsetId);

            uint resultVecType = isCmp ? _tVec4 : Vec4ForComp(sampledCompType);
            uint gatheredId = AllocId();
            var ops = new List<uint>(8) { resultVecType, gatheredId, combined, coord };
            if (isCmp)
            {
                uint dref = CoerceScalar(EvalValue(inst.OperandValueIds[10]), SpvScalarKind.Float);
                ops.Add(dref);
                if (hasOffset) { ops.Add(0x08u); ops.Add(offsetId); }
                Emit(_funcBody, 97u, ops.ToArray()); // OpImageDrefGather
                return BuildResRetFromVec4(gatheredId, _tFloat, retTy);
            }

            uint compId = BitcastToInt(CoerceScalar(EvalValue(inst.OperandValueIds[9]), SpvScalarKind.Uint));
            ops.Add(compId);
            if (hasOffset) { ops.Add(0x08u); ops.Add(offsetId); }
            Emit(_funcBody, 96u, ops.ToArray()); // OpImageGather
            return BuildResRetFromVec4(gatheredId, sampledCompType, retTy);
        }

        private SpvVal EmitTextureLoad(LlvmInstruction inst, LlvmType retTy)
        {
            int handleId = inst.OperandValueIds[1];
            if (!_handles.TryGetValue(handleId, out var h))
            {
                throw new InvalidDataException("DXIL textureLoad references unresolved handle.");
            }
            if (h.ResourceClass == DxilResourceClass.Uav)
            {
                LoadStorageImageHandle(handleId, allowTypedBuffer: false, out uint img, out var uavKind, out uint uavCompType);
                uint coord = BuildIntCoord(uavKind, inst.OperandValueIds[3], inst.OperandValueIds[4], inst.OperandValueIds[5]);
                uint vecType = Vec4ForComp(uavCompType);
                uint readVec = AllocId(); Emit(_funcBody, 98, vecType, readVec, img, coord); // OpImageRead
                return BuildResRetFromVec4(readVec, uavCompType, retTy);
            }

            LoadSampledTextureHandle(handleId, out uint sImg, out _, out var srvKind, out uint srvCompType, out _);
            uint sCoord = BuildIntCoord(srvKind, inst.OperandValueIds[3], inst.OperandValueIds[4], inst.OperandValueIds[5]);
            uint sVecType = Vec4ForComp(srvCompType);
            uint fetched = AllocId();

            bool isMs = srvKind is DxilResourceKind.Texture2DMS or DxilResourceKind.Texture2DMSArray;
            uint lodOrSample = BitcastToInt(CoerceScalar(EvalValue(inst.OperandValueIds[2]), SpvScalarKind.Uint));
            bool hasOffset = TryBuildConstTexOffset(srvKind, inst.OperandValueIds[6], inst.OperandValueIds[7], inst.OperandValueIds[8], out uint offsetId);

            uint mask = isMs ? 0x40u : 0x02u;
            var ops = new List<uint>(8) { sVecType, fetched, sImg, sCoord };
            if (hasOffset) mask |= 0x08u;
            ops.Add(mask);
            if (!isMs) ops.Add(lodOrSample);
            if (hasOffset) ops.Add(offsetId);
            if (isMs) ops.Add(lodOrSample);
            Emit(_funcBody, 95, ops.ToArray()); // OpImageFetch
            return BuildResRetFromVec4(fetched, srvCompType, retTy);
        }

        private void EmitTextureStore(LlvmInstruction inst)
        {
            LoadStorageImageHandle(inst.OperandValueIds[1], allowTypedBuffer: false, out uint img, out var uavKind, out uint uavCompType);
            uint coord = BuildIntCoord(uavKind, inst.OperandValueIds[2], inst.OperandValueIds[3], inst.OperandValueIds[4]);

            uint[] comps = new uint[4];
            for (int c = 0; c < 4; c++)
            {
                var v = EvalValue(inst.OperandValueIds[5 + c]);
                comps[c] = uavCompType == _tFloat
                    ? CoerceScalar(v, SpvScalarKind.Float)
                    : (uavCompType == _tInt ? BitcastToInt(CoerceScalar(v, SpvScalarKind.Uint)) : CoerceScalar(v, SpvScalarKind.Uint));
            }
            uint vecType = Vec4ForComp(uavCompType);
            uint texel = AllocId(); Emit(_funcBody, 80, vecType, texel, comps[0], comps[1], comps[2], comps[3]);
            Emit(_funcBody, 99, img, coord, texel); // OpImageWrite
        }

        private SpvVal EmitBufferLoad(LlvmInstruction inst, bool isRaw, LlvmType retTy)
        {
            int handleId = inst.OperandValueIds[1];
            if (!isRaw && TryLoadTypedBufferHandle(handleId, out uint tbImg, out uint tbCompType, out bool tbIsUav))
            {
                uint elemCoord = BitcastToInt(CoerceScalar(EvalValue(inst.OperandValueIds[2]), SpvScalarKind.Uint));
                uint vecType = Vec4ForComp(tbCompType);
                uint loadedVec = AllocId();
                if (tbIsUav)
                {
                    AddCapability(CapStorageImageReadWithoutFormat);
                    Emit(_funcBody, 98, vecType, loadedVec, tbImg, elemCoord); // OpImageRead
                }
                else
                {
                    Emit(_funcBody, 95, vecType, loadedVec, tbImg, elemCoord); // OpImageFetch (Dim=Buffer: no Lod)
                }
                return BuildResRetFromVec4(loadedVec, tbCompType, retTy);
            }

            ResolveSsboHandle(
                handleId,
                requireWritable: false,
                defaultKind: isRaw ? DxilResourceKind.RawBuffer : DxilResourceKind.StructuredBuffer,
                out uint ssboVarId,
                out _,
                out bool isDynArr,
                out uint descIdx,
                out bool isNonUniform,
                out var bufKind,
                out uint strideBytes);

            uint baseWordIdx = ComputeBufferWordIndex(bufKind, strideBytes, inst.OperandValueIds[2], inst.OperandValueIds[3]);
            int mask = isRaw ? GetConstantInt32(inst.OperandValueIds[4]) : 0xF;

            bool isFloat = retTy.Kind == LlvmTypeKind.Struct && retTy.MemberTypeIds.Length > 0
                && _mod.GetType(retTy.MemberTypeIds[0]).Kind is LlvmTypeKind.Float or LlvmTypeKind.Half;

            var fields = new SpvVal[5];
            for (int c = 0; c < 4; c++)
            {
                if ((mask & (1 << c)) == 0)
                {
                    fields[c] = isFloat ? new SpvVal(_cFloat0, SpvScalarKind.Float, 32) : new SpvVal(_cUint0, SpvScalarKind.Uint, 32);
                    continue;
                }
                uint wordIdx = c == 0 ? baseWordIdx : AddUint(baseWordIdx, ConstU32((uint)c));
                uint ptr = EmitSsboWordPointer(ssboVarId, isDynArr, descIdx, isNonUniform, wordIdx);
                uint word = AllocId(); Emit(_funcBody, 61, _tUint, word, ptr);
                if (isFloat)
                {
                    uint f = AllocId(); Emit(_funcBody, 124, _tFloat, f, word);
                    fields[c] = new SpvVal(f, SpvScalarKind.Float, 32);
                }
                else
                {
                    fields[c] = new SpvVal(word, SpvScalarKind.Uint, 32);
                }
            }
            fields[4] = new SpvVal(_cUint0, SpvScalarKind.Uint, 32); // status
            return new SpvVal(0u, isFloat ? SpvScalarKind.Float : SpvScalarKind.Uint, 32, IsAggregate: true, Fields: fields);
        }

        private void EmitBufferStore(LlvmInstruction inst, bool isRaw)
        {
            int handleId = inst.OperandValueIds[1];
            int mask = GetConstantInt32(inst.OperandValueIds[8]);

            if (!isRaw && TryLoadTypedBufferHandle(handleId, out uint tbImg, out uint tbCompType, out bool tbIsUav))
            {
                if (!tbIsUav)
                {
                    throw new InvalidDataException("DXIL bufferStore cannot target read-only typed buffer SRV.");
                }
                AddCapability(CapStorageImageWriteWithoutFormat);
                uint elemCoord = BitcastToInt(CoerceScalar(EvalValue(inst.OperandValueIds[2]), SpvScalarKind.Uint));
                uint zeroScalar = tbCompType == _tFloat ? _cFloat0 : (tbCompType == _tInt ? _cInt0 : _cUint0);
                uint[] comps = new uint[4];
                for (int c = 0; c < 4; c++)
                {
                    if ((mask & (1 << c)) == 0 || IsUndefValue(inst.OperandValueIds[4 + c]))
                    {
                        comps[c] = zeroScalar;
                        continue;
                    }
                    var v = EvalValue(inst.OperandValueIds[4 + c]);
                    comps[c] = tbCompType == _tFloat
                        ? CoerceScalar(v, SpvScalarKind.Float)
                        : (tbCompType == _tInt ? BitcastToInt(CoerceScalar(v, SpvScalarKind.Uint)) : CoerceScalar(v, SpvScalarKind.Uint));
                }
                uint vecType = Vec4ForComp(tbCompType);
                uint texel = AllocId(); Emit(_funcBody, 80, vecType, texel, comps[0], comps[1], comps[2], comps[3]);
                Emit(_funcBody, 99, tbImg, elemCoord, texel); // OpImageWrite
                return;
            }

            ResolveSsboHandle(
                handleId,
                requireWritable: true,
                defaultKind: isRaw ? DxilResourceKind.RawBuffer : DxilResourceKind.StructuredBuffer,
                out uint ssboVarId,
                out _,
                out bool isDynArr,
                out uint descIdx,
                out bool isNonUniform,
                out var bufKind,
                out uint strideBytes);

            uint baseWordIdx = ComputeBufferWordIndex(bufKind, strideBytes, inst.OperandValueIds[2], inst.OperandValueIds[3]);

            for (int c = 0; c < 4; c++)
            {
                if ((mask & (1 << c)) == 0) continue;
                var val = EvalValue(inst.OperandValueIds[4 + c]);
                uint word = val.ScalarKind == SpvScalarKind.Float ? BitcastToUint(val.Id) : CoerceScalar(val, SpvScalarKind.Uint);
                uint wordIdx = c == 0 ? baseWordIdx : AddUint(baseWordIdx, ConstU32((uint)c));
                uint ptr = EmitSsboWordPointer(ssboVarId, isDynArr, descIdx, isNonUniform, wordIdx);
                Emit(_funcBody, 62, ptr, word);
            }
        }

        private SpvVal EmitGetDimensions(LlvmInstruction inst)
        {
            int handleId = inst.OperandValueIds[1];
            if (!_handles.TryGetValue(handleId, out var h))
            {
                throw new InvalidDataException($"DXIL getDimensions references unresolved handle %{handleId}.");
            }

            if (TryLoadTypedBufferHandle(handleId, out uint tbImg, out _, out _))
            {
                uint sizeVal = AllocId();
                Emit(_funcBody, 104, _tUint, sizeVal, tbImg); // OpImageQuerySize
                return new SpvVal(0u, SpvScalarKind.Uint, 32, IsAggregate: true, Fields:
                [
                    new SpvVal(sizeVal, SpvScalarKind.Uint, 32),
                    new SpvVal(_cUint0, SpvScalarKind.Uint, 32),
                    new SpvVal(_cUint0, SpvScalarKind.Uint, 32),
                    new SpvVal(_cUint0, SpvScalarKind.Uint, 32)
                ]);
            }

            bool isBufferKind = h.KindHint is DxilResourceKind.StructuredBuffer or DxilResourceKind.RawBuffer;
            if (!isBufferKind && !h.IsDynamicHeap && !h.IsDynamicBinding)
            {
                if (h.ResourceClass == DxilResourceClass.Srv && ResolveSrvHandle(handleId).IsBufferSsbo) isBufferKind = true;
                else if (h.ResourceClass == DxilResourceClass.Uav && ResolveUavHandle(handleId).IsBufferSsbo) isBufferKind = true;
            }

            if (isBufferKind)
            {
                ResolveSsboHandle(
                    handleId,
                    requireWritable: false,
                    defaultKind: h.KindHint is DxilResourceKind.RawBuffer ? DxilResourceKind.RawBuffer : DxilResourceKind.StructuredBuffer,
                    out uint ssboVarId,
                    out uint structTypeId,
                    out bool isDynArr,
                    out uint descIdx,
                    out bool isNonUniform,
                    out var bufKind,
                    out uint strideBytes);

                uint structPtr = ssboVarId;
                if (isDynArr)
                {
                    structPtr = AllocId();
                    Emit(_funcBody, 65, GetPointerType(ScUniform, structTypeId), structPtr, ssboVarId, descIdx);
                    if (isNonUniform) Decorate(structPtr, DecNonUniform);
                }
                uint len = AllocId(); Emit(_funcBody, 68, _tUint, len, structPtr, 0u); // OpArrayLength
                uint elemCount;
                uint secondField;
                if (bufKind == DxilResourceKind.RawBuffer)
                {
                    elemCount = MulUint(len, ConstU32(4u));
                    secondField = _cUint0;
                }
                else
                {
                    uint strideWords = Math.Max(1u, strideBytes / 4u);
                    elemCount = strideWords > 1 ? DivUint(len, ConstU32(strideWords)) : len;
                    secondField = ConstU32(Math.Max(4u, strideBytes));
                }
                return new SpvVal(0u, SpvScalarKind.Uint, 32, IsAggregate: true, Fields:
                [
                    new SpvVal(elemCount, SpvScalarKind.Uint, 32),
                    new SpvVal(secondField, SpvScalarKind.Uint, 32),
                    new SpvVal(_cUint0, SpvScalarKind.Uint, 32),
                    new SpvVal(_cUint0, SpvScalarKind.Uint, 32)
                ]);
            }

            uint img;
            DxilResourceKind texKind;
            bool isStorageUav = h.ResourceClass == DxilResourceClass.Uav;
            if (isStorageUav)
            {
                LoadStorageImageHandle(handleId, allowTypedBuffer: false, out img, out texKind, out _);
            }
            else
            {
                LoadSampledTextureHandle(handleId, out img, out _, out texKind, out _, out _);
            }

            bool isMs = texKind is DxilResourceKind.Texture2DMS or DxilResourceKind.Texture2DMSArray;
            int comps = texKind switch
            {
                DxilResourceKind.Texture1D => 1,
                DxilResourceKind.Texture1DArray or DxilResourceKind.Texture2D or DxilResourceKind.Texture2DMS or DxilResourceKind.TextureCube => 2,
                _ => 3
            };
            uint sizeType = comps switch { 1 => _tUint, 2 => _tUvec2, _ => _tUvec3 };
            uint texSizeVal = AllocId();
            if (isStorageUav || isMs)
            {
                Emit(_funcBody, 104, sizeType, texSizeVal, img); // OpImageQuerySize
            }
            else
            {
                uint mip = IsUndefValue(inst.OperandValueIds[2])
                    ? _cInt0
                    : BitcastToInt(CoerceScalar(EvalValue(inst.OperandValueIds[2]), SpvScalarKind.Uint));
                Emit(_funcBody, 103, sizeType, texSizeVal, img, mip); // OpImageQuerySizeLod
            }

            uint levels;
            if (isStorageUav)
            {
                levels = _cUint1;
            }
            else
            {
                levels = AllocId();
                Emit(_funcBody, isMs ? 106u : 105u, _tUint, levels, img); // OpImageQuerySamples / OpImageQueryLevels
            }

            uint w = comps == 1 ? texSizeVal : ExtractComp(_tUint, texSizeVal, 0u);
            uint hDim = comps >= 2 ? ExtractComp(_tUint, texSizeVal, 1u) : _cUint0;
            uint d = comps >= 3 ? ExtractComp(_tUint, texSizeVal, 2u) : _cUint0;
            return new SpvVal(0u, SpvScalarKind.Uint, 32, IsAggregate: true, Fields:
            [
                new SpvVal(w, SpvScalarKind.Uint, 32),
                new SpvVal(hDim, SpvScalarKind.Uint, 32),
                new SpvVal(d, SpvScalarKind.Uint, 32),
                new SpvVal(levels, SpvScalarKind.Uint, 32)
            ]);
        }

        private SpvVal EmitAtomicBinOp(LlvmInstruction inst)
        {
            ResolveSsboHandle(
                inst.OperandValueIds[1],
                requireWritable: true,
                defaultKind: DxilResourceKind.StructuredBuffer,
                out uint ssboVarId,
                out _,
                out bool isDynArr,
                out uint descIdx,
                out bool isNonUniform,
                out var bufKind,
                out uint strideBytes);

            int atomicOp = GetConstantInt32(inst.OperandValueIds[2]);
            uint wordIdx = ComputeBufferWordIndex(bufKind, strideBytes, inst.OperandValueIds[3], inst.OperandValueIds[4]);
            uint val = CoerceScalar(EvalValue(inst.OperandValueIds[6]), SpvScalarKind.Uint);

            uint ptr = EmitSsboWordPointer(ssboVarId, isDynArr, descIdx, isNonUniform, wordIdx);
            uint spvOp = atomicOp switch
            {
                0 => 234u, // Add -> OpAtomicIAdd
                1 => 240u, // And -> OpAtomicAnd
                2 => 241u, // Or -> OpAtomicOr
                3 => 242u, // Xor -> OpAtomicXor
                4 => 236u, // IMin -> OpAtomicSMin
                5 => 238u, // IMax -> OpAtomicSMax
                6 => 237u, // UMin -> OpAtomicUMin
                7 => 239u, // UMax -> OpAtomicUMax
                8 => 229u, // Exchange -> OpAtomicExchange
                _ => throw new NotSupportedException($"Unsupported DXIL atomicBinOp opcode {atomicOp}.")
            };
            uint res = AllocId();
            Emit(_funcBody, spvOp, _tUint, res, ptr, ConstU32(1u), _cUint0, val);
            return new SpvVal(res, SpvScalarKind.Uint, 32);
        }

        private SpvVal EmitAtomicCompareExchange(LlvmInstruction inst)
        {
            ResolveSsboHandle(
                inst.OperandValueIds[1],
                requireWritable: true,
                defaultKind: DxilResourceKind.StructuredBuffer,
                out uint ssboVarId,
                out _,
                out bool isDynArr,
                out uint descIdx,
                out bool isNonUniform,
                out var bufKind,
                out uint strideBytes);

            uint wordIdx = ComputeBufferWordIndex(bufKind, strideBytes, inst.OperandValueIds[2], inst.OperandValueIds[3]);
            uint cmpVal = CoerceScalar(EvalValue(inst.OperandValueIds[5]), SpvScalarKind.Uint);
            uint newVal = CoerceScalar(EvalValue(inst.OperandValueIds[6]), SpvScalarKind.Uint);
            uint ptr = EmitSsboWordPointer(ssboVarId, isDynArr, descIdx, isNonUniform, wordIdx);
            uint res = AllocId();
            Emit(_funcBody, 230, _tUint, res, ptr, ConstU32(1u), _cUint0, _cUint0, newVal, cmpVal);
            return new SpvVal(res, SpvScalarKind.Uint, 32);
        }

        private void EmitBarrier(LlvmInstruction inst)
        {
            int mode = GetConstantInt32(inst.OperandValueIds[1]);
            bool syncGroup = (mode & 1) != 0;
            uint memSem = 0x8u; // AcquireRelease
            if ((mode & 2) != 0 || (mode & 4) != 0) memSem |= 0x40u | 0x800u; // UniformMemory | ImageMemory
            if ((mode & 8) != 0) memSem |= 0x100u; // WorkgroupMemory
            uint memScope = (mode & 2) != 0 ? 1u : 2u; // Device vs Workgroup
            if (syncGroup)
            {
                Emit(_funcBody, 224, ConstU32(2u), ConstU32(memScope), ConstU32(memSem)); // OpControlBarrier
            }
            else
            {
                Emit(_funcBody, 225, ConstU32(memScope), ConstU32(memSem)); // OpMemoryBarrier
            }
        }

        private void EmitDiscard(LlvmInstruction inst)
        {
            if (_refl.Stage != DxbcShaderStage.Pixel)
            {
                throw new NotSupportedException("DXIL discard is only valid in Pixel shaders.");
            }
            uint cond = CoerceScalar(EvalValue(inst.OperandValueIds[1]), SpvScalarKind.Bool);
            uint lKill = AllocId();
            uint lAfter = AllocId();
            Emit(_funcBody, 247, lAfter, 0u); // OpSelectionMerge
            Emit(_funcBody, 250, cond, lKill, lAfter);
            Emit(_funcBody, 248, lKill);
            Emit(_funcBody, 252); // OpKill
            Emit(_funcBody, 248, lAfter);
        }

        private SpvVal EmitDeriv(uint spvOp, int argValId)
        {
            uint f = CoerceScalar(EvalValue(argValId), SpvScalarKind.Float);
            uint r = AllocId(); Emit(_funcBody, spvOp, _tFloat, r, f);
            return new SpvVal(r, SpvScalarKind.Float, 32);
        }

        private SpvVal EmitComputeBuiltInVec3(uint varId, int compArgId)
        {
            uint comp = (uint)Math.Clamp(GetConstantInt32(compArgId), 0, 2);
            uint v3 = AllocId(); Emit(_funcBody, 61, _tUvec3, v3, varId);
            uint c = AllocId(); Emit(_funcBody, 81, _tUint, c, v3, comp);
            return new SpvVal(c, SpvScalarKind.Uint, 32);
        }

        private SpvVal EmitDot(LlvmInstruction inst, int dims)
        {
            uint[] a = new uint[dims];
            uint[] b = new uint[dims];
            for (int i = 0; i < dims; i++)
            {
                a[i] = CoerceScalar(EvalValue(inst.OperandValueIds[1 + i]), SpvScalarKind.Float);
                b[i] = CoerceScalar(EvalValue(inst.OperandValueIds[1 + dims + i]), SpvScalarKind.Float);
            }
            uint vecTy = dims switch { 2 => _tVec2, 3 => _tVec3, _ => _tVec4 };
            uint va = AllocId(); Emit(_funcBody, 80, Prepend(vecTy, va, a));
            uint vb = AllocId(); Emit(_funcBody, 80, Prepend(vecTy, vb, b));
            uint r = AllocId(); Emit(_funcBody, 148, _tFloat, r, va, vb); // OpDot
            return new SpvVal(r, SpvScalarKind.Float, 32);
        }

        private SpvVal EmitGlslUnaryF32(uint glslOp, int argId)
        {
            uint f = CoerceScalar(EvalValue(argId), SpvScalarKind.Float);
            uint r = AllocId(); Emit(_funcBody, 12, _tFloat, r, _glslExtId, glslOp, f);
            return new SpvVal(r, SpvScalarKind.Float, 32);
        }

        private SpvVal EmitGlslBinaryF32(uint glslOp, int aId, int bId)
        {
            uint a = CoerceScalar(EvalValue(aId), SpvScalarKind.Float);
            uint b = CoerceScalar(EvalValue(bId), SpvScalarKind.Float);
            uint r = AllocId(); Emit(_funcBody, 12, _tFloat, r, _glslExtId, glslOp, a, b);
            return new SpvVal(r, SpvScalarKind.Float, 32);
        }

        private SpvVal EmitGlslBinaryS32(uint glslOp, int aId, int bId)
        {
            uint a = BitcastToInt(CoerceScalar(EvalValue(aId), SpvScalarKind.Uint));
            uint b = BitcastToInt(CoerceScalar(EvalValue(bId), SpvScalarKind.Uint));
            uint s = AllocId(); Emit(_funcBody, 12, _tInt, s, _glslExtId, glslOp, a, b);
            return new SpvVal(BitcastToUint(s), SpvScalarKind.Uint, 32);
        }

        private SpvVal EmitGlslBinaryU32(uint glslOp, int aId, int bId)
        {
            uint a = CoerceScalar(EvalValue(aId), SpvScalarKind.Uint);
            uint b = CoerceScalar(EvalValue(bId), SpvScalarKind.Uint);
            uint r = AllocId(); Emit(_funcBody, 12, _tUint, r, _glslExtId, glslOp, a, b);
            return new SpvVal(r, SpvScalarKind.Uint, 32);
        }

        // Resource, Coordinate, Type & SPIR-V Binary Helpers

        private uint ComputeBufferWordIndex(DxilResourceKind kind, uint strideBytes, int coord0ValId, int coord1ValId)
        {
            uint c0 = CoerceScalar(EvalValue(coord0ValId), SpvScalarKind.Uint);
            if (kind == DxilResourceKind.RawBuffer)
            {
                uint word = AllocId(); Emit(_funcBody, 194, _tUint, word, c0, ConstU32(2u));
                return word;
            }
            if (kind == DxilResourceKind.StructuredBuffer)
            {
                uint strideWords = Math.Max(1u, strideBytes / 4u);
                uint elemBase = strideWords == 1 ? c0 : MulUint(c0, ConstU32(strideWords));
                if (!IsUndefValue(coord1ValId))
                {
                    uint byteOff = CoerceScalar(EvalValue(coord1ValId), SpvScalarKind.Uint);
                    uint wordOff = AllocId(); Emit(_funcBody, 194, _tUint, wordOff, byteOff, ConstU32(2u));
                    return AddUint(elemBase, wordOff);
                }
                return elemBase;
            }
            throw new NotSupportedException($"Unsupported DXIL buffer resource kind '{kind}' in buffer addressing.");
        }

        private uint BuildSampleCoord(DxilResourceKind kind, int c0Id, int c1Id, int c2Id, int c3Id)
        {
            uint c0 = CoerceScalar(EvalValue(c0Id), SpvScalarKind.Float);
            if (kind == DxilResourceKind.Texture1D) return c0;
            uint c1 = CoerceScalar(EvalValue(c1Id), SpvScalarKind.Float);
            if (kind is DxilResourceKind.Texture1DArray or DxilResourceKind.Texture2D)
            {
                uint v2 = AllocId(); Emit(_funcBody, 80, _tVec2, v2, c0, c1);
                return v2;
            }
            uint c2 = CoerceScalar(EvalValue(c2Id), SpvScalarKind.Float);
            if (kind is DxilResourceKind.Texture2DArray or DxilResourceKind.Texture3D or DxilResourceKind.TextureCube)
            {
                uint v3 = AllocId(); Emit(_funcBody, 80, _tVec3, v3, c0, c1, c2);
                return v3;
            }
            uint c3 = CoerceScalar(EvalValue(c3Id), SpvScalarKind.Float);
            uint v4 = AllocId(); Emit(_funcBody, 80, _tVec4, v4, c0, c1, c2, c3);
            return v4;
        }

        private uint BuildGradVector(DxilResourceKind kind, int d0Id, int d1Id, int d2Id)
        {
            uint d0 = CoerceScalar(EvalValue(d0Id), SpvScalarKind.Float);
            if (kind is DxilResourceKind.Texture1D or DxilResourceKind.Texture1DArray) return d0;
            uint d1 = CoerceScalar(EvalValue(d1Id), SpvScalarKind.Float);
            if (kind is DxilResourceKind.Texture2D or DxilResourceKind.Texture2DArray)
            {
                uint v2 = AllocId(); Emit(_funcBody, 80, _tVec2, v2, d0, d1);
                return v2;
            }
            uint d2 = CoerceScalar(EvalValue(d2Id), SpvScalarKind.Float);
            uint v3 = AllocId(); Emit(_funcBody, 80, _tVec3, v3, d0, d1, d2);
            return v3;
        }

        private uint BuildIntCoord(DxilResourceKind kind, int c0Id, int c1Id, int c2Id)
        {
            uint c0 = BitcastToInt(CoerceScalar(EvalValue(c0Id), SpvScalarKind.Uint));
            if (kind == DxilResourceKind.Texture1D) return c0;
            uint c1 = BitcastToInt(CoerceScalar(EvalValue(c1Id), SpvScalarKind.Uint));
            if (kind is DxilResourceKind.Texture1DArray or DxilResourceKind.Texture2D or DxilResourceKind.Texture2DMS)
            {
                uint v2 = AllocId(); Emit(_funcBody, 80, _tIvec2, v2, c0, c1);
                return v2;
            }
            uint c2 = BitcastToInt(CoerceScalar(EvalValue(c2Id), SpvScalarKind.Uint));
            uint v3 = AllocId(); Emit(_funcBody, 80, _tIvec3, v3, c0, c1, c2);
            return v3;
        }

        private bool TryBuildConstTexOffset(DxilResourceKind kind, int o0Id, int o1Id, int o2Id, out uint constVecId)
        {
            constVecId = 0u;
            int dims = kind switch
            {
                DxilResourceKind.Texture1D or DxilResourceKind.Texture1DArray => 1,
                DxilResourceKind.Texture2D or DxilResourceKind.Texture2DArray or DxilResourceKind.Texture2DMS or DxilResourceKind.Texture2DMSArray => 2,
                DxilResourceKind.Texture3D => 3,
                _ => 0
            };
            if (dims == 0) return false;
            int v0 = TryGetConstantInt32(o0Id, out int x) ? x : 0;
            int v1 = dims >= 2 && TryGetConstantInt32(o1Id, out int y) ? y : 0;
            int v2 = dims >= 3 && TryGetConstantInt32(o2Id, out int z) ? z : 0;
            if (v0 == 0 && v1 == 0 && v2 == 0) return false;

            if (dims == 1)
            {
                constVecId = ConstS32(v0);
                return true;
            }
            constVecId = AllocId();
            if (dims == 2)
                Emit(_types, 44, _tIvec2, constVecId, ConstS32(v0), ConstS32(v1));
            else
                Emit(_types, 44, _tIvec3, constVecId, ConstS32(v0), ConstS32(v1), ConstS32(v2));
            return true;
        }

        private SpvVal BuildResRetFromVec4(uint vecId, uint vecCompType, LlvmType retTy)
        {
            bool retFloat = retTy.Kind == LlvmTypeKind.Struct && retTy.MemberTypeIds.Length > 0
                && _mod.GetType(retTy.MemberTypeIds[0]).Kind is LlvmTypeKind.Float or LlvmTypeKind.Half;
            var fields = new SpvVal[5];
            for (int c = 0; c < 4; c++)
            {
                uint comp = ExtractComp(vecCompType, vecId, (uint)c);
                if (retFloat)
                {
                    if (vecCompType != _tFloat) comp = BitcastToFloat(vecCompType == _tInt ? BitcastToUint(comp) : comp);
                    fields[c] = new SpvVal(comp, SpvScalarKind.Float, 32);
                }
                else
                {
                    if (vecCompType == _tFloat) comp = BitcastToUint(comp);
                    else if (vecCompType == _tInt) comp = BitcastToUint(comp);
                    fields[c] = new SpvVal(comp, SpvScalarKind.Uint, 32);
                }
            }
            fields[4] = new SpvVal(_cUint0, SpvScalarKind.Uint, 32);
            return new SpvVal(0u, retFloat ? SpvScalarKind.Float : SpvScalarKind.Uint, 32, IsAggregate: true, Fields: fields);
        }

        private SpvVal BuildResRetScalar(uint floatId, LlvmType retTy)
        {
            var fields = new SpvVal[5];
            fields[0] = new SpvVal(floatId, SpvScalarKind.Float, 32);
            fields[1] = new SpvVal(_cFloat0, SpvScalarKind.Float, 32);
            fields[2] = new SpvVal(_cFloat0, SpvScalarKind.Float, 32);
            fields[3] = new SpvVal(_cFloat0, SpvScalarKind.Float, 32);
            fields[4] = new SpvVal(_cUint0, SpvScalarKind.Uint, 32);
            return new SpvVal(0u, SpvScalarKind.Float, 32, IsAggregate: true, Fields: fields);
        }

        private void EnsureDescriptorIndexingSupport(DxilResourceClass cls, DxilResourceKind kind, bool nonUniform)
        {
            AddExtension("SPV_EXT_descriptor_indexing");
            AddCapability(CapRuntimeDescriptorArray);
            if (nonUniform)
            {
                AddCapability(CapShaderNonUniform);
            }

            switch (cls)
            {
                case DxilResourceClass.CBuffer:
                    AddCapability(CapUniformBufferArrayDynamicIndexing);
                    if (nonUniform) AddCapability(CapUniformBufferArrayNonUniformIndexing);
                    break;
                case DxilResourceClass.Sampler:
                    AddCapability(CapSampledImageArrayDynamicIndexing);
                    if (nonUniform) AddCapability(CapSampledImageArrayNonUniformIndexing);
                    break;
                case DxilResourceClass.Srv:
                    if (kind is DxilResourceKind.StructuredBuffer or DxilResourceKind.RawBuffer)
                    {
                        AddCapability(CapStorageBufferArrayDynamicIndexing);
                        if (nonUniform) AddCapability(CapStorageBufferArrayNonUniformIndexing);
                    }
                    else if (kind == DxilResourceKind.TypedBuffer)
                    {
                        AddCapability(CapSampledBuffer);
                        AddCapability(CapUniformTexelBufferArrayDynamicIndexing);
                        if (nonUniform) AddCapability(CapUniformTexelBufferArrayNonUniformIndexing);
                    }
                    else
                    {
                        AddCapability(CapSampledImageArrayDynamicIndexing);
                        if (nonUniform) AddCapability(CapSampledImageArrayNonUniformIndexing);
                    }
                    break;
                case DxilResourceClass.Uav:
                    if (kind is DxilResourceKind.StructuredBuffer or DxilResourceKind.RawBuffer)
                    {
                        AddCapability(CapStorageBufferArrayDynamicIndexing);
                        if (nonUniform) AddCapability(CapStorageBufferArrayNonUniformIndexing);
                    }
                    else if (kind == DxilResourceKind.TypedBuffer)
                    {
                        AddCapability(CapImageBuffer);
                        AddCapability(CapStorageTexelBufferArrayDynamicIndexing);
                        if (nonUniform) AddCapability(CapStorageTexelBufferArrayNonUniformIndexing);
                    }
                    else
                    {
                        AddCapability(CapStorageImageArrayDynamicIndexing);
                        if (nonUniform) AddCapability(CapStorageImageArrayNonUniformIndexing);
                    }
                    break;
            }
        }

        private uint GetRuntimeArrayType(uint elemType)
        {
            if (_runtimeArrTypes.TryGetValue(elemType, out uint id)) return id;
            id = AllocId();
            Emit(_types, 29, id, elemType);
            _runtimeArrTypes[elemType] = id;
            return id;
        }

        private uint ComputeDynamicDescriptorIndex(ResolvedHandle h)
        {
            uint rawIdx = h.IndexValueId >= 0
                ? CoerceScalar(EvalValue(h.IndexValueId), SpvScalarKind.Uint)
                : ConstU32(h.Slot);
            if (h.IsDynamicBinding && h.BaseLowerBound > 0)
            {
                uint sub = AllocId();
                Emit(_funcBody, 130, _tUint, sub, rawIdx, ConstU32(h.BaseLowerBound));
                rawIdx = sub;
            }
            if (h.IsNonUniform)
            {
                uint copy = AllocId();
                Emit(_funcBody, 83, _tUint, copy, rawIdx); // OpCopyObject so NonUniform never decorates a shared constant
                Decorate(copy, DecNonUniform);
                return copy;
            }
            return rawIdx;
        }

        private (uint Set, uint Binding) ComputeDynamicDescriptorBinding(ResolvedHandle h, DxilResourceKind kind, uint sampledCompType, bool isStorage)
        {
            if (h.IsDynamicHeap)
            {
                if (h.IsSamplerHeap || h.ResourceClass == DxilResourceClass.Sampler)
                {
                    return (2u, 0u);
                }
                uint compSlot = sampledCompType == _tInt ? 1u : (sampledCompType == _tUint ? 2u : 0u);
                if (h.ResourceClass == DxilResourceClass.CBuffer) return (1u, 0u);
                if (kind is DxilResourceKind.StructuredBuffer or DxilResourceKind.RawBuffer)
                {
                    return (1u, isStorage ? 2u : 1u);
                }
                uint baseOff = isStorage ? 128u : 16u;
                return (1u, baseOff + (uint)kind * 4u + compSlot);
            }

            int bank = h.ResourceClass switch
            {
                DxilResourceClass.CBuffer => 0,
                DxilResourceClass.Srv => 1,
                DxilResourceClass.Sampler => 2,
                DxilResourceClass.Uav => 3,
                _ => 1
            };
            return (0u, (uint)VulkanDxbcToSpirVTranslator.ComputeDxbcBinding(_refl.Stage, bank, SafeSlotInt(h.BaseLowerBound, "DynamicHandle")));
        }

        private static int SafeSlotInt(uint slot, string kind)
        {
            if (slot > int.MaxValue)
            {
                throw new InvalidDataException($"DXIL {kind} register slot {slot} exceeds signed 32-bit range.");
            }
            return (int)slot;
        }

        private uint GetOrCreateDynamicImageArray(ResolvedHandle h, DxilResourceKind kind, uint sampledCompType, uint imgTypeId, bool isStorage)
        {
            var (set, binding) = ComputeDynamicDescriptorBinding(h, kind, sampledCompType, isStorage);
            var key = (set, binding, imgTypeId, isStorage);
            if (_dynamicImageArrays.TryGetValue(key, out uint varId)) return varId;

            uint rtArr = GetRuntimeArrayType(imgTypeId);
            uint ptrRtArr = GetPointerType(ScUniformConstant, rtArr);
            varId = AllocId();
            Emit(_types, 59, ptrRtArr, varId, ScUniformConstant);
            EmitName(varId, h.IsDynamicHeap ? $"heap_{(isStorage ? "uav" : "srv")}_{kind}" : $"dyn_{(isStorage ? "u" : "t")}{h.BaseLowerBound}");
            Decorate(varId, DecDescriptorSet, set);
            Decorate(varId, DecBinding, binding);
            _dynamicImageArrays[key] = varId;
            return varId;
        }

        private uint GetOrCreateDynamicSamplerArray(ResolvedHandle h)
        {
            var (set, binding) = ComputeDynamicDescriptorBinding(h, DxilResourceKind.Sampler, 0u, isStorage: false);
            var key = (set, binding);
            if (_dynamicSamplerArrays.TryGetValue(key, out uint varId)) return varId;

            uint rtArr = GetRuntimeArrayType(_tSampler);
            uint ptrRtArr = GetPointerType(ScUniformConstant, rtArr);
            varId = AllocId();
            Emit(_types, 59, ptrRtArr, varId, ScUniformConstant);
            EmitName(varId, h.IsDynamicHeap ? "heap_samplers" : $"dyn_s{h.BaseLowerBound}");
            Decorate(varId, DecDescriptorSet, set);
            Decorate(varId, DecBinding, binding);
            _dynamicSamplerArrays[key] = varId;
            return varId;
        }

        private (uint VarId, uint StructTypeId) GetOrCreateDynamicSsboArray(ResolvedHandle h, bool nonWritable)
        {
            var (set, binding) = ComputeDynamicDescriptorBinding(h, DxilResourceKind.StructuredBuffer, _tUint, isStorage: !nonWritable);
            var key = (set, binding, nonWritable);
            if (_dynamicSsboArrays.TryGetValue(key, out var cached)) return cached;

            uint innerRtArr = AllocId();
            Emit(_types, 29, innerRtArr, _tUint);
            Decorate(innerRtArr, DecArrayStride, 4u);
            uint ssboStruct = AllocId();
            Emit(_types, 30, ssboStruct, innerRtArr);
            Decorate(ssboStruct, DecBufferBlock);
            MemberDecorate(ssboStruct, 0u, DecOffset, 0u);
            if (nonWritable) MemberDecorate(ssboStruct, 0u, DecNonWritable);

            uint outerRtArr = GetRuntimeArrayType(ssboStruct);
            uint ptrOuter = GetPointerType(ScUniform, outerRtArr);
            uint varId = AllocId();
            Emit(_types, 59, ptrOuter, varId, ScUniform);
            EmitName(varId, h.IsDynamicHeap ? (nonWritable ? "heap_srv_buf" : "heap_uav_buf") : $"dyn_{(nonWritable ? "t" : "u")}{h.BaseLowerBound}_buf");
            Decorate(varId, DecDescriptorSet, set);
            Decorate(varId, DecBinding, binding);
            var created = (varId, ssboStruct);
            _dynamicSsboArrays[key] = created;
            return created;
        }

        private (uint VarId, uint StructTypeId) GetOrCreateDynamicUboArray(ResolvedHandle h)
        {
            var (set, binding) = ComputeDynamicDescriptorBinding(h, DxilResourceKind.CBuffer, 0u, isStorage: false);
            var key = (set, binding);
            if (_dynamicUboArrays.TryGetValue(key, out var cached)) return cached;

            uint vec4Count = h.SizeBytesHint > 0 ? Math.Max(1u, (h.SizeBytesHint + 15u) / 16u) : 4096u;
            uint arrType = GetArrayType(_tVec4, vec4Count, arrayStride: 16u);
            uint uboStruct = AllocId();
            Emit(_types, 30, uboStruct, arrType);
            Decorate(uboStruct, DecBlock);
            MemberDecorate(uboStruct, 0u, DecOffset, 0u);

            uint outerRtArr = GetRuntimeArrayType(uboStruct);
            uint ptrOuter = GetPointerType(ScUniform, outerRtArr);
            uint varId = AllocId();
            Emit(_types, 59, ptrOuter, varId, ScUniform);
            EmitName(varId, h.IsDynamicHeap ? "heap_cbv" : $"dyn_cb{h.BaseLowerBound}");
            Decorate(varId, DecDescriptorSet, set);
            Decorate(varId, DecBinding, binding);
            var created = (varId, uboStruct);
            _dynamicUboArrays[key] = created;
            return created;
        }

        private uint EmitCbVec4Pointer(int handleValId, uint regIndex)
        {
            if (!_handles.TryGetValue(handleValId, out var h) || h.ResourceClass != DxilResourceClass.CBuffer)
                throw new InvalidDataException($"DXIL CBV operation references invalid handle %{handleValId}.");
            if (h.IsDynamicHeap || h.IsDynamicBinding)
            {
                EnsureDescriptorIndexingSupport(DxilResourceClass.CBuffer, DxilResourceKind.CBuffer, h.IsNonUniform);
                var (arrVarId, _) = GetOrCreateDynamicUboArray(h);
                uint descIdx = ComputeDynamicDescriptorIndex(h);
                uint ptr = AllocId();
                Emit(_funcBody, 65, _tPtrUnifVec4, ptr, arrVarId, descIdx, _cInt0, regIndex);
                if (h.IsNonUniform) Decorate(ptr, DecNonUniform);
                return ptr;
            }
            var cb = ResolveCbHandle(handleValId);
            uint staticPtr = AllocId();
            Emit(_funcBody, 65, _tPtrUnifVec4, staticPtr, cb.VarId, _cInt0, regIndex);
            return staticPtr;
        }

        private uint EmitCbFloatPointer(int handleValId, uint vecIdx, uint compIdx)
        {
            if (!_handles.TryGetValue(handleValId, out var h) || h.ResourceClass != DxilResourceClass.CBuffer)
                throw new InvalidDataException($"DXIL CBV operation references invalid handle %{handleValId}.");
            uint ptrFloatTy = GetPointerType(ScUniform, _tFloat);
            if (h.IsDynamicHeap || h.IsDynamicBinding)
            {
                EnsureDescriptorIndexingSupport(DxilResourceClass.CBuffer, DxilResourceKind.CBuffer, h.IsNonUniform);
                var (arrVarId, _) = GetOrCreateDynamicUboArray(h);
                uint descIdx = ComputeDynamicDescriptorIndex(h);
                uint ptr = AllocId();
                Emit(_funcBody, 65, ptrFloatTy, ptr, arrVarId, descIdx, _cInt0, vecIdx, compIdx);
                if (h.IsNonUniform) Decorate(ptr, DecNonUniform);
                return ptr;
            }
            var cb = ResolveCbHandle(handleValId);
            uint staticPtr = AllocId();
            Emit(_funcBody, 65, ptrFloatTy, staticPtr, cb.VarId, _cInt0, vecIdx, compIdx);
            return staticPtr;
        }

        private void LoadSampledTextureHandle(
            int handleValId,
            out uint imgId,
            out uint sampledImgTypeId,
            out DxilResourceKind kind,
            out uint sampledCompType,
            out bool isNonUniform)
        {
            if (!_handles.TryGetValue(handleValId, out var h) || h.ResourceClass != DxilResourceClass.Srv)
                throw new InvalidDataException($"DXIL SRV texture operation references invalid handle %{handleValId}.");

            if (h.IsDynamicHeap || h.IsDynamicBinding)
            {
                kind = h.KindHint != DxilResourceKind.Invalid ? h.KindHint : DxilResourceKind.Texture2D;
                if (kind is DxilResourceKind.StructuredBuffer or DxilResourceKind.RawBuffer or DxilResourceKind.TypedBuffer)
                    throw new InvalidDataException($"DXIL texture operation cannot target dynamic buffer kind '{kind}'.");
                EnsureDescriptorIndexingSupport(DxilResourceClass.Srv, kind, h.IsNonUniform);
                var (dim, arrayed, ms) = MapImageDimension(kind, isStorage: false);
                sampledCompType = MapComponentSpvType(h.CompHint);
                uint imgType = GetImageType(sampledCompType, dim, depth: 0u, arrayed, ms, sampled: 1u, format: 0u);
                sampledImgTypeId = GetSampledImageType(imgType);
                uint arrVarId = GetOrCreateDynamicImageArray(h, kind, sampledCompType, imgType, isStorage: false);
                uint descIdx = ComputeDynamicDescriptorIndex(h);
                uint ptrImg = AllocId();
                Emit(_funcBody, 65, GetPointerType(ScUniformConstant, imgType), ptrImg, arrVarId, descIdx);
                if (h.IsNonUniform) Decorate(ptrImg, DecNonUniform);
                imgId = AllocId();
                Emit(_funcBody, 61, imgType, imgId, ptrImg);
                if (h.IsNonUniform) Decorate(imgId, DecNonUniform);
                isNonUniform = h.IsNonUniform;
                return;
            }

            var srv = ResolveSrvHandle(handleValId);
            if (srv.IsBufferSsbo || srv.IsTypedBuffer)
                throw new InvalidDataException($"DXIL texture operation cannot target buffer SRV '{srv.Decl.Name}'.");
            imgId = AllocId();
            Emit(_funcBody, 61, srv.ImageTypeId, imgId, srv.VarId);
            sampledImgTypeId = srv.SampledImageTypeId;
            kind = srv.Decl.Kind;
            sampledCompType = srv.SampledCompType;
            isNonUniform = false;
        }

        private void LoadSamplerHandle(int handleValId, out uint smpId, out bool isNonUniform)
        {
            if (!_handles.TryGetValue(handleValId, out var h) || h.ResourceClass != DxilResourceClass.Sampler)
                throw new InvalidDataException($"DXIL sampler operation references invalid handle %{handleValId}.");

            if (h.IsDynamicHeap || h.IsDynamicBinding)
            {
                EnsureDescriptorIndexingSupport(DxilResourceClass.Sampler, DxilResourceKind.Sampler, h.IsNonUniform);
                uint arrVarId = GetOrCreateDynamicSamplerArray(h);
                uint descIdx = ComputeDynamicDescriptorIndex(h);
                uint ptrSmp = AllocId();
                Emit(_funcBody, 65, _tPtrUnifSampler, ptrSmp, arrVarId, descIdx);
                if (h.IsNonUniform) Decorate(ptrSmp, DecNonUniform);
                smpId = AllocId();
                Emit(_funcBody, 61, _tSampler, smpId, ptrSmp);
                if (h.IsNonUniform) Decorate(smpId, DecNonUniform);
                isNonUniform = h.IsNonUniform;
                return;
            }

            var samp = ResolveSamplerHandle(handleValId);
            smpId = AllocId();
            Emit(_funcBody, 61, _tSampler, smpId, samp.VarId);
            isNonUniform = false;
        }

        private void LoadStorageImageHandle(
            int handleValId,
            bool allowTypedBuffer,
            out uint imgId,
            out DxilResourceKind kind,
            out uint sampledCompType)
        {
            if (!_handles.TryGetValue(handleValId, out var h) || h.ResourceClass != DxilResourceClass.Uav)
                throw new InvalidDataException($"DXIL UAV image operation references invalid handle %{handleValId}.");

            if (h.IsDynamicHeap || h.IsDynamicBinding)
            {
                kind = h.KindHint != DxilResourceKind.Invalid ? h.KindHint : DxilResourceKind.Texture2D;
                if (kind is DxilResourceKind.StructuredBuffer or DxilResourceKind.RawBuffer || (!allowTypedBuffer && kind == DxilResourceKind.TypedBuffer))
                    throw new InvalidDataException($"DXIL UAV texture operation cannot target dynamic buffer kind '{kind}'.");
                EnsureDescriptorIndexingSupport(DxilResourceClass.Uav, kind, h.IsNonUniform);
                sampledCompType = MapComponentSpvType(h.CompHint);
                uint imgType;
                if (kind == DxilResourceKind.TypedBuffer)
                {
                    AddCapability(CapImageBuffer);
                    imgType = GetImageType(sampledCompType, dim: 5u, depth: 0u, arrayed: 0u, ms: 0u, sampled: 2u, format: 0u);
                }
                else
                {
                    var (dim, arrayed, ms) = MapImageDimension(kind, isStorage: true);
                    imgType = GetImageType(sampledCompType, dim, depth: 0u, arrayed, ms, sampled: 2u, format: 0u);
                }
                uint arrVarId = GetOrCreateDynamicImageArray(h, kind, sampledCompType, imgType, isStorage: true);
                uint descIdx = ComputeDynamicDescriptorIndex(h);
                uint ptrImg = AllocId();
                Emit(_funcBody, 65, GetPointerType(ScUniformConstant, imgType), ptrImg, arrVarId, descIdx);
                if (h.IsNonUniform) Decorate(ptrImg, DecNonUniform);
                imgId = AllocId();
                Emit(_funcBody, 61, imgType, imgId, ptrImg);
                if (h.IsNonUniform) Decorate(imgId, DecNonUniform);
                return;
            }

            var uav = ResolveUavHandle(handleValId);
            if (uav.IsBufferSsbo || (!allowTypedBuffer && uav.IsTypedBuffer))
                throw new InvalidDataException($"DXIL UAV texture operation cannot target buffer UAV '{uav.Decl.Name}'.");
            imgId = AllocId();
            Emit(_funcBody, 61, uav.ImageTypeId, imgId, uav.VarId);
            kind = uav.Decl.Kind;
            sampledCompType = uav.SampledCompType;
        }

        private bool TryLoadTypedBufferHandle(int handleValId, out uint imgId, out uint sampledCompType, out bool isUav)
        {
            imgId = 0u;
            sampledCompType = _tFloat;
            isUav = false;
            if (!_handles.TryGetValue(handleValId, out var h)) return false;

            if (h.IsDynamicHeap || h.IsDynamicBinding)
            {
                if (h.KindHint != DxilResourceKind.TypedBuffer) return false;
                if (!_options.EnableTypedBuffers)
                {
                    throw new NotSupportedException("DXIL typed buffer (Buffer<T> / RWBuffer<T>) requires typed buffer translation support.");
                }
                isUav = h.ResourceClass == DxilResourceClass.Uav;
                EnsureDescriptorIndexingSupport(h.ResourceClass, DxilResourceKind.TypedBuffer, h.IsNonUniform);
                AddCapability(isUav ? CapImageBuffer : CapSampledBuffer);
                sampledCompType = MapComponentSpvType(h.CompHint);
                uint imgType = GetImageType(sampledCompType, dim: 5u, depth: 0u, arrayed: 0u, ms: 0u, sampled: isUav ? 2u : 1u, format: 0u);
                uint arrVarId = GetOrCreateDynamicImageArray(h, DxilResourceKind.TypedBuffer, sampledCompType, imgType, isStorage: isUav);
                uint descIdx = ComputeDynamicDescriptorIndex(h);
                uint ptrImg = AllocId();
                Emit(_funcBody, 65, GetPointerType(ScUniformConstant, imgType), ptrImg, arrVarId, descIdx);
                if (h.IsNonUniform) Decorate(ptrImg, DecNonUniform);
                imgId = AllocId();
                Emit(_funcBody, 61, imgType, imgId, ptrImg);
                if (h.IsNonUniform) Decorate(imgId, DecNonUniform);
                return true;
            }

            if (h.ResourceClass == DxilResourceClass.Uav)
            {
                var uav = ResolveUavHandle(handleValId);
                if (!uav.IsTypedBuffer) return false;
                imgId = AllocId();
                Emit(_funcBody, 61, uav.ImageTypeId, imgId, uav.VarId);
                sampledCompType = uav.SampledCompType;
                isUav = true;
                return true;
            }
            if (h.ResourceClass == DxilResourceClass.Srv)
            {
                var srv = ResolveSrvHandle(handleValId);
                if (!srv.IsTypedBuffer) return false;
                imgId = AllocId();
                Emit(_funcBody, 61, srv.ImageTypeId, imgId, srv.VarId);
                sampledCompType = srv.SampledCompType;
                isUav = false;
                return true;
            }
            return false;
        }

        private void ResolveSsboHandle(
            int handleValId,
            bool requireWritable,
            DxilResourceKind defaultKind,
            out uint ssboVarId,
            out uint structTypeId,
            out bool isDynamicArray,
            out uint descIdx,
            out bool isNonUniform,
            out DxilResourceKind kind,
            out uint strideBytes)
        {
            if (!_handles.TryGetValue(handleValId, out var h))
                throw new InvalidDataException($"DXIL buffer operation references invalid handle %{handleValId}.");
            if (requireWritable && h.ResourceClass != DxilResourceClass.Uav)
                throw new InvalidDataException($"DXIL writable buffer operation requires a UAV handle (got {h.ResourceClass}).");

            if (h.IsDynamicHeap || h.IsDynamicBinding)
            {
                kind = h.KindHint is DxilResourceKind.RawBuffer or DxilResourceKind.StructuredBuffer
                    ? h.KindHint
                    : defaultKind;
                strideBytes = kind == DxilResourceKind.RawBuffer ? 4u : Math.Max(4u, h.StrideBytesHint);
                bool nonWritable = !requireWritable && h.ResourceClass == DxilResourceClass.Srv;
                EnsureDescriptorIndexingSupport(h.ResourceClass, kind, h.IsNonUniform);
                (ssboVarId, structTypeId) = GetOrCreateDynamicSsboArray(h, nonWritable);
                isDynamicArray = true;
                descIdx = ComputeDynamicDescriptorIndex(h);
                isNonUniform = h.IsNonUniform;
                return;
            }

            isDynamicArray = false;
            descIdx = 0u;
            isNonUniform = false;
            structTypeId = 0u;
            if (h.ResourceClass == DxilResourceClass.Uav)
            {
                var u = ResolveUavHandle(handleValId);
                if (!u.IsBufferSsbo)
                    throw new NotSupportedException($"DXIL buffer/atomic op cannot target non-SSBO UAV '{u.Decl.Name}' ({u.Decl.Kind}).");
                ssboVarId = u.VarId;
                kind = u.Decl.Kind;
                strideBytes = u.Decl.StrideBytes;
                return;
            }
            var s = ResolveSrvHandle(handleValId);
            if (!s.IsBufferSsbo)
                throw new NotSupportedException($"DXIL buffer op cannot target non-SSBO SRV '{s.Decl.Name}' ({s.Decl.Kind}).");
            ssboVarId = s.VarId;
            kind = s.Decl.Kind;
            strideBytes = s.Decl.StrideBytes;
        }

        private uint EmitSsboWordPointer(uint ssboVarId, bool isDynamicArray, uint descIdx, bool isNonUniform, uint wordIdx)
        {
            uint ptr = AllocId();
            if (isDynamicArray)
            {
                Emit(_funcBody, 65, _tPtrUnifUint, ptr, ssboVarId, descIdx, _cInt0, wordIdx);
                if (isNonUniform) Decorate(ptr, DecNonUniform);
            }
            else
            {
                Emit(_funcBody, 65, _tPtrUnifUint, ptr, ssboVarId, _cInt0, wordIdx);
            }
            return ptr;
        }

        private CbResource ResolveCbHandle(int handleValId)
        {
            if (!_handles.TryGetValue(handleValId, out var h) || h.ResourceClass != DxilResourceClass.CBuffer)
                throw new InvalidDataException($"DXIL CBV operation references invalid handle %{handleValId}.");
            if (_cbBySlot.TryGetValue((h.Space, h.Slot), out var bySlot)) return bySlot;
            if (_cbByRangeId.TryGetValue(h.RangeId, out var byRange)) return byRange;
            throw new InvalidDataException($"DXIL CBV slot b{h.Slot} (space {h.Space}) is not declared.");
        }

        private SrvResource ResolveSrvHandle(int handleValId)
        {
            if (!_handles.TryGetValue(handleValId, out var h) || h.ResourceClass != DxilResourceClass.Srv)
                throw new InvalidDataException($"DXIL SRV operation references invalid handle %{handleValId}.");
            if (_srvBySlot.TryGetValue((h.Space, h.Slot), out var bySlot)) return bySlot;
            if (_srvByRangeId.TryGetValue(h.RangeId, out var byRange)) return byRange;
            throw new InvalidDataException($"DXIL SRV slot t{h.Slot} (space {h.Space}) is not declared.");
        }

        private UavResource ResolveUavHandle(int handleValId)
        {
            if (!_handles.TryGetValue(handleValId, out var h) || h.ResourceClass != DxilResourceClass.Uav)
                throw new InvalidDataException($"DXIL UAV operation references invalid handle %{handleValId}.");
            if (_uavBySlot.TryGetValue((h.Space, h.Slot), out var bySlot)) return bySlot;
            if (_uavByRangeId.TryGetValue(h.RangeId, out var byRange)) return byRange;
            throw new InvalidDataException($"DXIL UAV slot u{h.Slot} (space {h.Space}) is not declared.");
        }

        private SamplerResource ResolveSamplerHandle(int handleValId)
        {
            if (!_handles.TryGetValue(handleValId, out var h) || h.ResourceClass != DxilResourceClass.Sampler)
                throw new InvalidDataException($"DXIL sampler operation references invalid handle %{handleValId}.");
            if (_samplerBySlot.TryGetValue((h.Space, h.Slot), out var bySlot)) return bySlot;
            if (_samplerByRangeId.TryGetValue(h.RangeId, out var byRange)) return byRange;
            throw new InvalidDataException($"DXIL sampler slot s{h.Slot} (space {h.Space}) is not declared.");
        }

        private DxilResourceDecl FindResourceByRangeId(DxilResourceClass cls, uint rangeId)
        {
            var list = cls switch
            {
                DxilResourceClass.Srv => _refl.ShaderResourceViews,
                DxilResourceClass.Uav => _refl.UnorderedAccessViews,
                DxilResourceClass.CBuffer => _refl.ConstantBuffers,
                DxilResourceClass.Sampler => _refl.Samplers,
                _ => throw new InvalidDataException($"Invalid DXIL resource class {cls}.")
            };
            foreach (var d in list)
            {
                if (d.RangeId == rangeId) return d;
            }
            throw new InvalidDataException($"DXIL resource rangeId {rangeId} not found in {cls} table.");
        }

        private DxilResourceDecl? TryFindResourceBySlot(DxilResourceClass cls, uint space, uint slot)
        {
            var list = cls switch
            {
                DxilResourceClass.Srv => _refl.ShaderResourceViews,
                DxilResourceClass.Uav => _refl.UnorderedAccessViews,
                DxilResourceClass.CBuffer => _refl.ConstantBuffers,
                DxilResourceClass.Sampler => _refl.Samplers,
                _ => []
            };
            foreach (var d in list)
            {
                if (d.Space == space && slot >= d.LowerBound && slot < d.LowerBound + d.RangeSize) return d;
            }
            return null;
        }

        private void ParseResBindConstant(int valId, out uint lower, out uint upper, out uint space, out DxilResourceClass cls)
        {
            lower = upper = space = 0;
            cls = DxilResourceClass.Srv;
            var v = _entry.LocalValues[valId];
            if (v.Kind is LlvmValueKind.ConstantNull or LlvmValueKind.ConstantUndef) return;
            if (v is LlvmConstantAggregate agg && agg.ElementValueIds.Length >= 4)
            {
                lower = (uint)GetConstantInt32(agg.ElementValueIds[0]);
                upper = (uint)GetConstantInt32(agg.ElementValueIds[1]);
                space = (uint)GetConstantInt32(agg.ElementValueIds[2]);
                cls = (DxilResourceClass)GetConstantInt32(agg.ElementValueIds[3]);
                return;
            }
            throw new InvalidDataException($"Expected constant ResBind aggregate for createHandleFromBinding, got {v.Kind}.");
        }

        private void ParseResourcePropertiesConstant(int valId, out uint prop0, out uint prop1)
        {
            prop0 = prop1 = 0;
            var v = _entry.LocalValues[valId];
            if (v is LlvmConstantAggregate agg && agg.ElementValueIds.Length >= 2)
            {
                prop0 = (uint)GetConstantInt32(agg.ElementValueIds[0]);
                prop1 = (uint)GetConstantInt32(agg.ElementValueIds[1]);
            }
        }

        private (uint Dim, uint Arrayed, uint Ms) MapImageDimension(DxilResourceKind kind, bool isStorage)
        {
            switch (kind)
            {
                case DxilResourceKind.Texture1D:
                    AddCapability(isStorage ? CapImage1D : CapSampled1D);
                    return (0u, 0u, 0u);
                case DxilResourceKind.Texture1DArray:
                    AddCapability(isStorage ? CapImage1D : CapSampled1D);
                    return (0u, 1u, 0u);
                case DxilResourceKind.Texture2D:
                    return (1u, 0u, 0u);
                case DxilResourceKind.Texture2DArray:
                    return (1u, 1u, 0u);
                case DxilResourceKind.Texture2DMS:
                    return (1u, 0u, 1u);
                case DxilResourceKind.Texture2DMSArray:
                    AddCapability(CapImageMSArray);
                    return (1u, 1u, 1u);
                case DxilResourceKind.Texture3D:
                    return (2u, 0u, 0u);
                case DxilResourceKind.TextureCube:
                    return (3u, 0u, 0u);
                case DxilResourceKind.TextureCubeArray:
                    if (!_profile.SupportsImageCubeArray)
                        throw new NotSupportedException("Vulkan device does not support TextureCubeArray (imageCubeArray disabled).");
                    AddCapability(CapImageCubeArray);
                    if (!isStorage) AddCapability(CapSampledCubeArray);
                    return (3u, 1u, 0u);
                default:
                    throw new NotSupportedException($"Unsupported DXIL image resource kind '{kind}'.");
            }
        }

        private uint MapComponentSpvType(DxilComponentType comp) => comp switch
        {
            DxilComponentType.I32 or DxilComponentType.I16 => _tInt,
            DxilComponentType.U32 or DxilComponentType.U16 => _tUint,
            _ => _tFloat
        };

        private uint Vec4ForComp(uint compType) =>
            compType == _tInt ? _tIvec4 : compType == _tUint ? _tUvec4 : _tVec4;

        private uint ZeroVec4ForComp(uint compType) =>
            compType == _tInt ? _cIvec4Zero : compType == _tUint ? _cUvec4Zero : _cVec4Zero;

        private SpvVal WrapScalarId(uint id, LlvmType ty) =>
            ty.Kind is LlvmTypeKind.Float or LlvmTypeKind.Half
                ? new SpvVal(id, SpvScalarKind.Float, 32)
                : (ty.Kind == LlvmTypeKind.Integer && ty.BitWidth == 1
                    ? new SpvVal(id, SpvScalarKind.Bool, 1)
                    : new SpvVal(id, SpvScalarKind.Uint, ty.BitWidth > 0 ? ty.BitWidth : 32));

        private uint CoerceScalar(SpvVal val, SpvScalarKind expected)
        {
            if (val.IsAggregate) throw new InvalidDataException("Expected scalar SPIR-V value, got aggregate.");
            if (val.ScalarKind == expected) return val.Id;
            if (expected == SpvScalarKind.Uint && val.ScalarKind == SpvScalarKind.Bool)
            {
                uint sel = AllocId(); Emit(_funcBody, 169, _tUint, sel, val.Id, _cUint1, _cUint0);
                return sel;
            }
            if (expected == SpvScalarKind.Bool && val.ScalarKind == SpvScalarKind.Uint)
            {
                uint b = AllocId(); Emit(_funcBody, 171, _tBool, b, val.Id, _cUint0);
                return b;
            }
            if (expected == SpvScalarKind.Float && val.ScalarKind == SpvScalarKind.Uint)
            {
                return BitcastToFloat(val.Id);
            }
            if (expected == SpvScalarKind.Uint && val.ScalarKind == SpvScalarKind.Float)
            {
                return BitcastToUint(val.Id);
            }
            throw new InvalidDataException($"Cannot coerce SPIR-V scalar from {val.ScalarKind} to {expected}.");
        }

        private uint BitcastToInt(uint uId) { uint s = AllocId(); Emit(_funcBody, 124, _tInt, s, uId); return s; }
        private uint BitcastToUint(uint xId) { uint u = AllocId(); Emit(_funcBody, 124, _tUint, u, xId); return u; }
        private uint BitcastToFloat(uint uId) { uint f = AllocId(); Emit(_funcBody, 124, _tFloat, f, uId); return f; }
        private uint AddUint(uint a, uint b) { uint r = AllocId(); Emit(_funcBody, 128, _tUint, r, a, b); return r; }
        private uint MulUint(uint a, uint b) { uint r = AllocId(); Emit(_funcBody, 132, _tUint, r, a, b); return r; }
        private uint DivUint(uint a, uint b) { uint r = AllocId(); Emit(_funcBody, 134, _tUint, r, a, b); return r; }
        private uint ExtractComp(uint compType, uint vecId, uint idx) { uint c = AllocId(); Emit(_funcBody, 81, compType, c, vecId, idx); return c; }

        private string GetCalleeName(LlvmInstruction call) =>
            (uint)call.CalleeValueId < (uint)_entry.LocalValues.Count
                ? _entry.LocalValues[call.CalleeValueId].Name
                : string.Empty;

        private bool IsUndefValue(int valId) =>
            (uint)valId < (uint)_entry.LocalValues.Count && _entry.LocalValues[valId].Kind == LlvmValueKind.ConstantUndef;

        private bool TryGetConstantInt32(int valId, out int result)
        {
            result = 0;
            if ((uint)valId >= (uint)_entry.LocalValues.Count) return false;
            var v = _entry.LocalValues[valId];
            if (v is LlvmConstantInt ci) { result = unchecked((int)ci.SignedValue); return true; }
            if (v.Kind == LlvmValueKind.ConstantNull) { result = 0; return true; }
            return false;
        }

        private int GetConstantInt32(int valId) =>
            TryGetConstantInt32(valId, out int v)
                ? v
                : throw new NotSupportedException($"Expected compile-time constant integer operand for DXIL intrinsic (value %{valId}).");

        private uint AllocId() => _nextId++;
        private void RequireSpirVVersion(uint v) { if (v > _spirvVersion) _spirvVersion = v; }

        private void EnsureSubgroupSupport(uint requiredCapability)
        {
            if (_profile.MaxSpirVVersion < SpirVVersion13)
            {
                throw new NotSupportedException(
                    $"DXIL subgroup intrinsics require SPIR-V 1.3 (Vulkan 1.1+), but target profile MaxSpirVVersion is 0x{_profile.MaxSpirVVersion:X8}.");
            }
            RequireSpirVVersion(SpirVVersion13);
            AddCapability(CapGroupNonUniform);
            AddCapability(requiredCapability);
        }

        private SpvVal EmitSubgroupArithmeticOp(LlvmInstruction inst, uint groupOp)
        {
            var val = EvalValue(inst.OperandValueIds[1]);
            int opKind = GetConstantInt32(inst.OperandValueIds[2]); // 0=Sum, 1=Product, 2=Min, 3=Max
            int sop = GetConstantInt32(inst.OperandValueIds[3]); // 0=Signed, 1=Unsigned
            uint scope = ConstU32(3u); // Subgroup

            if (val.ScalarKind == SpvScalarKind.Float)
            {
                uint opcode = opKind switch
                {
                    0 => 350u, // OpGroupNonUniformFAdd
                    1 => 352u, // OpGroupNonUniformFMul
                    2 => 355u, // OpGroupNonUniformFMin
                    3 => 358u, // OpGroupNonUniformFMax
                    _ => throw new NotSupportedException($"Unsupported DXIL float subgroup arithmetic opKind {opKind}.")
                };
                uint r = AllocId();
                Emit(_funcBody, opcode, _tFloat, r, scope, groupOp, val.Id);
                return new SpvVal(r, SpvScalarKind.Float, 32);
            }

            uint uVal = CoerceScalar(val, SpvScalarKind.Uint);
            if (sop == 0 && (opKind is 2 or 3))
            {
                uint sVal = BitcastToInt(uVal);
                uint opcode = opKind == 2 ? 353u : 356u; // SMin / SMax
                uint r = AllocId();
                Emit(_funcBody, opcode, _tInt, r, scope, groupOp, sVal);
                return new SpvVal(BitcastToUint(r), SpvScalarKind.Uint, 32);
            }

            uint uOpcode = opKind switch
            {
                0 => 349u, // OpGroupNonUniformIAdd
                1 => 351u, // OpGroupNonUniformIMul
                2 => 354u, // OpGroupNonUniformUMin
                3 => 357u, // OpGroupNonUniformUMax
                _ => throw new NotSupportedException($"Unsupported DXIL integer subgroup arithmetic opKind {opKind}.")
            };
            uint ur = AllocId();
            Emit(_funcBody, uOpcode, _tUint, ur, scope, groupOp, uVal);
            return new SpvVal(ur, SpvScalarKind.Uint, 32);
        }

        private SpvVal EmitSubgroupBitOp(LlvmInstruction inst)
        {
            uint uVal = CoerceScalar(EvalValue(inst.OperandValueIds[1]), SpvScalarKind.Uint);
            int opKind = GetConstantInt32(inst.OperandValueIds[2]); // 0=And, 1=Or, 2=Xor
            uint opcode = opKind switch
            {
                0 => 359u, // OpGroupNonUniformBitwiseAnd
                1 => 360u, // OpGroupNonUniformBitwiseOr
                2 => 361u, // OpGroupNonUniformBitwiseXor
                _ => throw new NotSupportedException($"Unsupported DXIL subgroup bitwise opKind {opKind}.")
            };
            uint r = AllocId();
            Emit(_funcBody, opcode, _tUint, r, ConstU32(3u), 0u, uVal);
            return new SpvVal(r, SpvScalarKind.Uint, 32);
        }
        private void AddCapability(uint cap) { if (_capSet.Add(cap)) Emit(_capabilities, 17, cap); }
        private void AddExtension(string ext) { if (_extSet.Add(ext)) Emit(_extensions, 10, EncodeString(ext)); }

        private static void Emit(List<uint> dst, uint op, params uint[] ops)
        {
            dst.Add(((uint)(1 + ops.Length) << 16) | op);
            for (int i = 0; i < ops.Length; i++) dst.Add(ops[i]);
        }

        private static uint[] Prepend(uint a, uint b, uint[] tail)
        {
            var res = new uint[2 + tail.Length];
            res[0] = a; res[1] = b; tail.CopyTo(res, 2);
            return res;
        }

        private static uint[] EncodeString(string s)
        {
            byte[] utf8 = Encoding.UTF8.GetBytes(s);
            var words = new uint[(utf8.Length + 4) / 4];
            utf8.CopyTo(MemoryMarshal.AsBytes(words.AsSpan()));
            return words;
        }

        private static uint[] BuildExtImportOperands(uint id, string name)
        {
            var nw = EncodeString(name);
            var ops = new uint[1 + nw.Length];
            ops[0] = id;
            nw.CopyTo(ops, 1);
            return ops;
        }

        private void EmitEntryPoint(uint execModel, uint fnId, string name, List<uint> interfaces)
        {
            var nw = EncodeString(name);
            var ops = new uint[2 + nw.Length + interfaces.Count];
            ops[0] = execModel;
            ops[1] = fnId;
            nw.CopyTo(ops, 2);
            for (int i = 0; i < interfaces.Count; i++) ops[2 + nw.Length + i] = interfaces[i];
            Emit(_entryPoints, 15, ops);
        }

        private void EmitName(uint target, string name)
        {
            var nw = EncodeString(name);
            var ops = new uint[1 + nw.Length];
            ops[0] = target;
            nw.CopyTo(ops, 1);
            Emit(_debug, 5, ops);
        }

        private void Decorate(uint target, uint dec, params uint[] lit)
        {
            var ops = new uint[2 + lit.Length];
            ops[0] = target; ops[1] = dec; lit.CopyTo(ops, 2);
            Emit(_annotations, 71, ops);
        }

        private void MemberDecorate(uint st, uint member, uint dec, params uint[] lit)
        {
            var ops = new uint[3 + lit.Length];
            ops[0] = st; ops[1] = member; ops[2] = dec; lit.CopyTo(ops, 3);
            Emit(_annotations, 72, ops);
        }

        private uint GetPointerType(uint sc, uint pointee)
        {
            if (_ptrTypes.TryGetValue((sc, pointee), out uint id)) return id;
            id = AllocId(); Emit(_types, 32, id, sc, pointee);
            _ptrTypes[(sc, pointee)] = id;
            return id;
        }

        private uint GetArrayType(uint elem, uint len, uint arrayStride = 0)
        {
            if (_arrTypes.TryGetValue((elem, len, arrayStride), out uint id)) return id;
            id = AllocId(); Emit(_types, 28, id, elem, ConstU32(len));
            if (arrayStride > 0) Decorate(id, DecArrayStride, arrayStride);
            _arrTypes[(elem, len, arrayStride)] = id;
            return id;
        }

        private uint GetImageType(uint sampledType, uint dim, uint depth, uint arrayed, uint ms, uint sampled, uint format)
        {
            var key = (sampledType, dim, depth, arrayed, ms, sampled, format);
            if (_imageTypes.TryGetValue(key, out uint id)) return id;
            id = AllocId(); Emit(_types, 25, id, sampledType, dim, depth, arrayed, ms, sampled, format);
            _imageTypes[key] = id;
            return id;
        }

        private uint GetSampledImageType(uint imgType)
        {
            if (_sampledImageTypes.TryGetValue(imgType, out uint id)) return id;
            id = AllocId(); Emit(_types, 27, id, imgType);
            _sampledImageTypes[imgType] = id;
            return id;
        }

        private uint ConstU32(uint v)
        {
            if (_constU32.TryGetValue(v, out uint id)) return id;
            id = AllocId(); Emit(_types, 43, _tUint, id, v);
            _constU32[v] = id;
            return id;
        }

        private uint ConstS32(int v)
        {
            if (_constS32.TryGetValue(v, out uint id)) return id;
            id = AllocId(); Emit(_types, 43, _tInt, id, unchecked((uint)v));
            _constS32[v] = id;
            return id;
        }

        private uint ConstF32(float v)
        {
            uint bits = BitConverter.SingleToUInt32Bits(v);
            if (_constF32.TryGetValue(bits, out uint id)) return id;
            id = AllocId(); Emit(_types, 43, _tFloat, id, bits);
            _constF32[bits] = id;
            return id;
        }
    }
}

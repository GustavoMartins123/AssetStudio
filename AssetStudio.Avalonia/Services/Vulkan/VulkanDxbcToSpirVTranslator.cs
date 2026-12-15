using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using AssetStudio.Avalonia.Services.Dxbc;

namespace AssetStudio.Avalonia.Services.Vulkan;

/// <summary>
/// Self-contained, deterministic SM4/SM5 DXBC to Vulkan SPIR-V 1.0 translator.
/// Emits native Vulkan separate image/sampler descriptors, stage-isolated binding slots,
/// structured SPIR-V control flow, and exact D3D11 register/swizzle/comparison semantics.
/// Fails explicitly on any unsupported stage, opcode, operand, or resource declaration.
/// </summary>
internal sealed class VulkanDxbcToSpirVTranslator
{
    private const uint SpirVMagic = 0x07230203u;
    private const uint SpirVVersion10 = 0x00010000u;

    // SPIR-V capabilities
    private const uint CapShader = 1;
    private const uint CapImageCubeArray = 34;
    private const uint CapSampled1D = 43;
    private const uint CapImage1D = 44;
    private const uint CapSampledCubeArray = 45;
    private const uint CapImageMSArray = 48;
    private const uint CapStorageImageExtendedFormats = 49;
    private const uint CapImageQuery = 50;
    private const uint CapDerivativeControl = 51;
    private const uint CapStorageImageReadWithoutFormat = 55;
    private const uint CapStorageImageWriteWithoutFormat = 56;

    // Storage classes
    private const uint ScUniformConstant = 0;
    private const uint ScInput = 1;
    private const uint ScUniform = 2;
    private const uint ScOutput = 3;
    private const uint ScWorkgroup = 4;
    private const uint ScPrivate = 6;
    private const uint ScFunction = 7;

    // BuiltIns
    private const uint BuiltInPosition = 0;
    private const uint BuiltInPrimitiveId = 7;
    private const uint BuiltInFragCoord = 15;
    private const uint BuiltInFrontFacing = 17;
    private const uint BuiltInSampleId = 18;
    private const uint BuiltInFragDepth = 22;
    private const uint BuiltInWorkgroupId = 26;
    private const uint BuiltInLocalInvocationId = 27;
    private const uint BuiltInGlobalInvocationId = 28;
    private const uint BuiltInLocalInvocationIndex = 29;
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

    // GLSL.std.450 opcodes
    private const uint GlslRoundEven = 2;
    private const uint GlslTrunc = 3;
    private const uint GlslFAbs = 4;
    private const uint GlslFloor = 8;
    private const uint GlslCeil = 9;
    private const uint GlslFract = 10;
    private const uint GlslSin = 13;
    private const uint GlslCos = 14;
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
    private const uint GlslPackHalf2x16 = 58;
    private const uint GlslUnpackHalf2x16 = 62;
    private const uint GlslFindILsb = 73;
    private const uint GlslFindSMsb = 74;
    private const uint GlslFindUMsb = 75;

    internal static int ComputeDxbcBinding(DxbcShaderStage stage, int bank, int slot)
    {
        if ((uint)slot >= 256u)
        {
            throw new NotSupportedException($"DXBC register slot {slot} in stage {stage} exceeds supported binding bank range [0, 255].");
        }
        return ((int)stage * 4 + bank) * 256 + slot;
    }

    internal static byte[] Translate(DxbcProgram program, VulkanShaderTargetProfile targetProfile)
    {
        ArgumentNullException.ThrowIfNull(program);
        if (program.Stage is not (DxbcShaderStage.Vertex or DxbcShaderStage.Pixel or DxbcShaderStage.Compute))
        {
            throw new NotSupportedException($"Built-in DXBC-to-SPIR-V translator does not support {program.Stage} shaders.");
        }
        var emitter = new Emitter(program, targetProfile);
        return emitter.Build();
    }

    private sealed class Emitter
    {
        private readonly DxbcProgram _program;
        private readonly VulkanShaderTargetProfile _profile;

        private uint _nextId = 1;
        private readonly HashSet<uint> _capabilitySet = new();
        private readonly List<uint> _capabilities = new();
        private readonly List<uint> _extImports = new();
        private readonly List<uint> _memoryModel = new();
        private readonly List<uint> _entryPoints = new();
        private readonly List<uint> _executionModes = new();
        private readonly List<uint> _debug = new();
        private readonly List<uint> _annotations = new();
        private readonly List<uint> _types = new();
        private readonly List<uint> _funcVars = new();
        private readonly List<uint> _funcBody = new();

        private readonly List<uint> _interfaceVars = new();
        private uint _glslExtId;

        // Core cached types
        private uint _tVoid, _tBool, _tInt, _tUint, _tFloat;
        private uint _tBvec4, _tIvec2, _tIvec3, _tIvec4, _tUvec2, _tUvec3, _tUvec4;
        private uint _tVec2, _tVec3, _tVec4;
        private uint _tPtrFuncVec4;
        private uint _tPtrPrivVec4, _tPtrUnifVec4, _tPtrUnifUint, _tPtrWgUint;
        private uint _tSampler, _tPtrUnifSampler;
        private readonly Dictionary<(uint SampledType, uint Dim, uint Depth, uint Arrayed, uint Ms, uint Sampled, uint Format), uint> _imageTypes = new();
        private readonly Dictionary<uint, uint> _sampledImageTypes = new();
        private readonly Dictionary<(uint Sc, uint Pointee), uint> _pointerTypes = new();
        private readonly Dictionary<(uint Elem, uint Len, uint Stride), uint> _arrayTypes = new();
        private readonly Dictionary<uint, uint> _constU32 = new();
        private readonly Dictionary<int, uint> _constS32 = new();
        private readonly Dictionary<uint, uint> _constF32Bits = new();

        private uint _cFloat0, _cFloat1, _cVec4Zero, _cVec4One;
        private uint _cUint0, _cUintAllOnes, _cUvec4Zero, _cUvec4AllOnes;
        private uint _cInt0;

        // Register & resource maps
        private uint[] _tempVars = [];
        private readonly Dictionary<int, (uint VarId, uint ElemPtrType, uint RegCount)> _indexableTemps = new();
        private readonly Dictionary<int, (uint VarId, int Vec4Count)> _cbVars = new();
        private readonly Dictionary<int, SrvResource> _srvResources = new();
        private readonly Dictionary<int, uint> _samplerVars = new();
        private readonly Dictionary<int, UavResource> _uavResources = new();
        private readonly Dictionary<int, (uint VarId, uint StrideBytes, uint WordCount)> _tgsmVars = new();
        private uint _icbVar;

        // Stage I/O maps (function-local shadows avoid OpLoad on Output storage class)
        private readonly Dictionary<uint, InputRegInfo> _inputRegs = new();
        private readonly Dictionary<uint, OutputRegInfo> _outputRegs = new();
        private uint _vsPerVertexVar;
        private uint _vsPositionShadowVar;
        private uint _vsPositionReg = uint.MaxValue;
        private uint _psFragCoordVar;
        private uint _psFragCoordReg = uint.MaxValue;
        private uint _psFrontFacingVar;
        private uint _psFrontFacingReg = uint.MaxValue;
        private uint _psDepthVar;
        private uint _vsVertexIndexVar;
        private uint _vsVertexIndexReg = uint.MaxValue;
        private uint _vsVertexIndexComp;
        private uint _vsInstanceIndexVar;
        private uint _vsInstanceIndexReg = uint.MaxValue;
        private uint _vsInstanceIndexComp;
        private uint _csGlobalIdVar;
        private uint _csWorkgroupIdVar;
        private uint _csLocalIdVar;
        private uint _csLocalIndexVar;
        private uint _psSampleIdVar;
        private uint _psSampleIdReg = uint.MaxValue;
        private uint _psPrimIdVar;
        private uint _psPrimIdReg = uint.MaxValue;

        // Control flow stacks
        private readonly Stack<IfFrame> _ifStack = new();
        private readonly Stack<LoopFrame> _loopStack = new();
        private readonly Stack<SwitchFrame> _switchStack = new();
        private bool _blockTerminated;
        private readonly HashSet<int> _comparisonSamplers = new();
        private readonly HashSet<int> _comparisonTextures = new();

        private sealed record SrvResource(
            int Slot,
            DxbcResourceDimension Dimension,
            DxbcReturnType ReturnType,
            uint Stride,
            bool IsBufferSsbo,
            uint VarId,
            uint ImageTypeId,
            uint SampledImageTypeId);

        private sealed record UavResource(
            int Slot,
            DxbcResourceDimension Dimension,
            DxbcReturnType ReturnType,
            uint Stride,
            bool IsBufferSsbo,
            uint VarId,
            uint ImageTypeId);

        private sealed record InputRegInfo(uint Register, uint VarId, DxbcComponentType CompType);
        private sealed record OutputRegInfo(uint Register, uint GlobalVarId, uint ShadowVarId, DxbcComponentType CompType);

        private sealed class IfFrame(uint elseLabel, uint mergeLabel)
        {
            public uint ElseLabel { get; } = elseLabel;
            public uint MergeLabel { get; } = mergeLabel;
            public bool SawElse { get; set; }
        }

        private sealed record LoopFrame(uint HeaderLabel, uint ContinueLabel, uint MergeLabel);

        private sealed class SwitchFrame(uint selectorId, uint mergeLabel)
        {
            public uint SelectorId { get; } = selectorId;
            public uint MergeLabel { get; } = mergeLabel;
            public uint DefaultLabel { get; set; }
            public List<(uint Value, uint Label)> Cases { get; } = new();
            public bool HasOpenBlock { get; set; }
            public List<uint> SavedBody { get; } = new();
        }

        public Emitter(DxbcProgram program, VulkanShaderTargetProfile profile)
        {
            _program = program;
            _profile = profile;
        }

        public byte[] Build()
        {
            AddCapability(CapShader);
            _glslExtId = AllocId();
            Emit(_extImports, 11, BuildExtImportOperands(_glslExtId, "GLSL.std.450"));
            Emit(_memoryModel, 14, 0u, 1u); // Logical, GLSL450

            InitCoreTypes();
            ScanUsageForCapabilitiesAndBindings();
            DeclareResources();
            DeclareStageIo();
            DeclareTempRegisters();

            uint tFn = AllocId();
            Emit(_types, 33, tFn, _tVoid);
            uint mainFn = AllocId();

            EmitInstructions();
            if (!_blockTerminated)
            {
                FlushOutputs();
                Emit(_funcBody, 253); // OpReturn
            }

            uint execModel = _program.Stage switch
            {
                DxbcShaderStage.Vertex => 0u,
                DxbcShaderStage.Pixel => 4u,
                DxbcShaderStage.Compute => 5u,
                _ => throw new NotSupportedException($"Unsupported stage {_program.Stage}.")
            };

            EmitEntryPoint(execModel, mainFn, "main", _interfaceVars);
            if (_program.Stage == DxbcShaderStage.Pixel)
            {
                Emit(_executionModes, 16, mainFn, 7u); // OriginUpperLeft
                if (_psDepthVar != 0)
                {
                    Emit(_executionModes, 16, mainFn, 12u); // DepthReplacing
                }
            }
            else if (_program.Stage == DxbcShaderStage.Compute)
            {
                uint tx = Math.Max(1u, _program.ThreadsX);
                uint ty = Math.Max(1u, _program.ThreadsY);
                uint tz = Math.Max(1u, _program.ThreadsZ);
                Emit(_executionModes, 16, mainFn, 17u, tx, ty, tz); // LocalSize
            }

            var words = new List<uint>(256)
            {
                SpirVMagic,
                SpirVVersion10,
                0u,
                _nextId,
                0u
            };
            words.AddRange(_capabilities);
            words.AddRange(_extImports);
            words.AddRange(_memoryModel);
            words.AddRange(_entryPoints);
            words.AddRange(_executionModes);
            words.AddRange(_debug);
            words.AddRange(_annotations);
            words.AddRange(_types);

            // Function header + entry label + function local vars + body + FunctionEnd
            Emit(words, 54, _tVoid, mainFn, 0u, tFn);
            Emit(words, 248, AllocId()); // entry block label
            words.AddRange(_funcVars);
            words.AddRange(_funcBody);
            Emit(words, 56); // OpFunctionEnd

            var bytes = new byte[words.Count * 4];
            MemoryMarshal.AsBytes(CollectionsMarshal.AsSpan(words)).CopyTo(bytes);
            return bytes;
        }

        private uint AllocId() => _nextId++;

        private void AddCapability(uint cap)
        {
            if (_capabilitySet.Add(cap))
            {
                Emit(_capabilities, 17, cap);
            }
        }

        private static void Emit(List<uint> target, uint opcode, params uint[] operands)
        {
            target.Add(((uint)(1 + operands.Length) << 16) | opcode);
            for (int i = 0; i < operands.Length; i++)
            {
                target.Add(operands[i]);
            }
        }

        private static uint[] EncodeString(string s)
        {
            byte[] utf8 = Encoding.UTF8.GetBytes(s);
            int wordCount = (utf8.Length + 4) / 4;
            uint[] words = new uint[wordCount];
            utf8.CopyTo(MemoryMarshal.AsBytes(words.AsSpan()));
            return words;
        }

        private static uint[] BuildExtImportOperands(uint id, string name)
        {
            uint[] nameWords = EncodeString(name);
            uint[] ops = new uint[1 + nameWords.Length];
            ops[0] = id;
            nameWords.CopyTo(ops, 1);
            return ops;
        }

        private void EmitEntryPoint(uint execModel, uint fnId, string name, List<uint> interfaces)
        {
            uint[] nameWords = EncodeString(name);
            var ops = new uint[2 + nameWords.Length + interfaces.Count];
            ops[0] = execModel;
            ops[1] = fnId;
            nameWords.CopyTo(ops, 2);
            for (int i = 0; i < interfaces.Count; i++)
            {
                ops[2 + nameWords.Length + i] = interfaces[i];
            }
            Emit(_entryPoints, 15, ops);
        }

        private void EmitName(uint target, string name)
        {
            uint[] nw = EncodeString(name);
            var ops = new uint[1 + nw.Length];
            ops[0] = target;
            nw.CopyTo(ops, 1);
            Emit(_debug, 5, ops);
        }

        private void Decorate(uint target, uint decoration, params uint[] literals)
        {
            var ops = new uint[2 + literals.Length];
            ops[0] = target;
            ops[1] = decoration;
            literals.CopyTo(ops, 2);
            Emit(_annotations, 71, ops);
        }

        private void MemberDecorate(uint structType, uint member, uint decoration, params uint[] literals)
        {
            var ops = new uint[3 + literals.Length];
            ops[0] = structType;
            ops[1] = member;
            ops[2] = decoration;
            literals.CopyTo(ops, 3);
            Emit(_annotations, 72, ops);
        }

        private uint GetPointerType(uint storageClass, uint pointee)
        {
            var key = (storageClass, pointee);
            if (_pointerTypes.TryGetValue(key, out uint existing)) return existing;
            uint id = AllocId();
            Emit(_types, 32, id, storageClass, pointee);
            _pointerTypes[key] = id;
            return id;
        }

        private uint GetArrayType(uint elemType, uint length, uint arrayStride = 0)
        {
            var key = (elemType, length, arrayStride);
            if (_arrayTypes.TryGetValue(key, out uint existing)) return existing;
            uint lenId = ConstU32(length);
            uint id = AllocId();
            Emit(_types, 28, id, elemType, lenId);
            if (arrayStride > 0)
            {
                Decorate(id, DecArrayStride, arrayStride);
            }
            _arrayTypes[key] = id;
            return id;
        }

        private uint GetImageType(uint sampledType, uint dim, uint depth, uint arrayed, uint ms, uint sampled, uint format)
        {
            var key = (sampledType, dim, depth, arrayed, ms, sampled, format);
            if (_imageTypes.TryGetValue(key, out uint existing)) return existing;
            uint id = AllocId();
            Emit(_types, 25, id, sampledType, dim, depth, arrayed, ms, sampled, format);
            _imageTypes[key] = id;
            return id;
        }

        private uint GetSampledImageType(uint imageType)
        {
            if (_sampledImageTypes.TryGetValue(imageType, out uint existing)) return existing;
            uint id = AllocId();
            Emit(_types, 27, id, imageType);
            _sampledImageTypes[imageType] = id;
            return id;
        }

        private uint ConstU32(uint value)
        {
            if (_constU32.TryGetValue(value, out uint id)) return id;
            id = AllocId();
            Emit(_types, 43, _tUint, id, value);
            _constU32[value] = id;
            return id;
        }

        private uint ConstS32(int value)
        {
            if (_constS32.TryGetValue(value, out uint id)) return id;
            id = AllocId();
            Emit(_types, 43, _tInt, id, unchecked((uint)value));
            _constS32[value] = id;
            return id;
        }

        private uint ConstF32(float value) => ConstF32Bits(BitConverter.SingleToUInt32Bits(value));

        private uint ConstF32Bits(uint bits)
        {
            if (_constF32Bits.TryGetValue(bits, out uint id)) return id;
            id = AllocId();
            Emit(_types, 43, _tFloat, id, bits);
            _constF32Bits[bits] = id;
            return id;
        }

        private void InitCoreTypes()
        {
            _tVoid = AllocId(); Emit(_types, 19, _tVoid);
            _tBool = AllocId(); Emit(_types, 20, _tBool);
            _tInt = AllocId(); Emit(_types, 21, _tInt, 32u, 1u);
            _tUint = AllocId(); Emit(_types, 21, _tUint, 32u, 0u);
            _tFloat = AllocId(); Emit(_types, 22, _tFloat, 32u);

            _tBvec4 = AllocId(); Emit(_types, 23, _tBvec4, _tBool, 4u);
            _tIvec2 = AllocId(); Emit(_types, 23, _tIvec2, _tInt, 2u);
            _tIvec3 = AllocId(); Emit(_types, 23, _tIvec3, _tInt, 3u);
            _tIvec4 = AllocId(); Emit(_types, 23, _tIvec4, _tInt, 4u);
            _tUvec2 = AllocId(); Emit(_types, 23, _tUvec2, _tUint, 2u);
            _tUvec3 = AllocId(); Emit(_types, 23, _tUvec3, _tUint, 3u);
            _tUvec4 = AllocId(); Emit(_types, 23, _tUvec4, _tUint, 4u);
            _tVec2 = AllocId(); Emit(_types, 23, _tVec2, _tFloat, 2u);
            _tVec3 = AllocId(); Emit(_types, 23, _tVec3, _tFloat, 3u);
            _tVec4 = AllocId(); Emit(_types, 23, _tVec4, _tFloat, 4u);

            _tPtrFuncVec4 = GetPointerType(ScFunction, _tVec4);
            _tPtrPrivVec4 = GetPointerType(ScPrivate, _tVec4);
            _tPtrUnifVec4 = GetPointerType(ScUniform, _tVec4);
            _tPtrUnifUint = GetPointerType(ScUniform, _tUint);
            _tPtrWgUint = GetPointerType(ScWorkgroup, _tUint);

            _tSampler = AllocId(); Emit(_types, 26, _tSampler);
            _tPtrUnifSampler = GetPointerType(ScUniformConstant, _tSampler);

            _cFloat0 = ConstF32(0f);
            _cFloat1 = ConstF32(1f);
            _cVec4Zero = AllocId(); Emit(_types, 44, _tVec4, _cVec4Zero, _cFloat0, _cFloat0, _cFloat0, _cFloat0);
            _cVec4One = AllocId(); Emit(_types, 44, _tVec4, _cVec4One, _cFloat1, _cFloat1, _cFloat1, _cFloat1);
            _cUint0 = ConstU32(0u);
            _cUintAllOnes = ConstU32(0xFFFFFFFFu);
            _cUvec4Zero = AllocId(); Emit(_types, 44, _tUvec4, _cUvec4Zero, _cUint0, _cUint0, _cUint0, _cUint0);
            _cUvec4AllOnes = AllocId(); Emit(_types, 44, _tUvec4, _cUvec4AllOnes, _cUintAllOnes, _cUintAllOnes, _cUintAllOnes, _cUintAllOnes);
            _cInt0 = ConstS32(0);
        }

        private void ScanUsageForCapabilitiesAndBindings()
        {
            foreach (var s in _program.Samplers)
            {
                if (s.IsComparison) _comparisonSamplers.Add(s.Slot);
            }

            foreach (var inst in _program.Instructions)
            {
                switch (inst.Opcode)
                {
                    case DxbcOpcode.SampleC:
                    case DxbcOpcode.SampleCLz:
                    case DxbcOpcode.Gather4C:
                    case DxbcOpcode.Gather4PoC:
                        if (inst.Operands.Length >= 3 && inst.Operands[2].Type == DxbcOperandType.Resource && inst.Operands[2].Indices.Length > 0)
                        {
                            _comparisonTextures.Add((int)inst.Operands[2].Indices[0].Immediate);
                        }
                        break;
                    case DxbcOpcode.ResInfo:
                    case DxbcOpcode.SampleInfo:
                    case DxbcOpcode.Lod:
                        AddCapability(CapImageQuery);
                        break;
                    case DxbcOpcode.DerivRtxFine:
                    case DxbcOpcode.DerivRtxCoarse:
                    case DxbcOpcode.DerivRtyFine:
                    case DxbcOpcode.DerivRtyCoarse:
                        AddCapability(CapDerivativeControl);
                        break;
                    case DxbcOpcode.LdUavTyped:
                        AddCapability(CapStorageImageReadWithoutFormat);
                        break;
                    case DxbcOpcode.StoreUavTyped:
                        AddCapability(CapStorageImageWriteWithoutFormat);
                        break;
                }
            }
        }

        private void DeclareResources()
        {
            // Constant buffers (bank 0)
            var cbCounts = new Dictionary<int, int>();
            foreach (var cb in _program.ConstantBuffers)
            {
                cbCounts[cb.Slot] = Math.Max(1, cb.Vec4Count);
            }
            // Ensure declared count covers all static CB accesses
            foreach (var inst in _program.Instructions)
            {
                foreach (var op in inst.Operands)
                {
                    if (op.Type == DxbcOperandType.ConstantBuffer && op.Indices.Length >= 2 && !op.Indices[0].IsRelative)
                    {
                        int slot = (int)op.Indices[0].Immediate;
                        if (!cbCounts.ContainsKey(slot))
                        {
                            throw new InvalidDataException($"DXBC {_program.Stage} shader references undeclared constant buffer cb{slot}.");
                        }
                        if (!op.Indices[1].IsRelative)
                        {
                            int needed = checked((int)op.Indices[1].Immediate + 1);
                            if (needed > cbCounts[slot]) cbCounts[slot] = needed;
                        }
                    }
                }
            }

            foreach (var (slot, vec4Count) in cbCounts)
            {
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
                Decorate(varId, DecBinding, (uint)ComputeDxbcBinding(_program.Stage, 0, slot));
                _cbVars[slot] = (varId, vec4Count);
            }

            // SRVs (bank 1): Sampled images OR read-only storage buffers
            foreach (var res in _program.Resources)
            {
                uint binding = (uint)ComputeDxbcBinding(_program.Stage, 1, res.Slot);
                if (res.Dimension is DxbcResourceDimension.RawBuffer or DxbcResourceDimension.StructuredBuffer or DxbcResourceDimension.Buffer)
                {
                    uint ssboVar = DeclareSsboVariable(binding, $"t{res.Slot}", nonWritable: true);
                    _srvResources[res.Slot] = new SrvResource(res.Slot, res.Dimension, res.ReturnType, res.Stride, true, ssboVar, 0, 0);
                }
                else
                {
                    (uint dim, uint arrayed, uint ms) = MapImageDimension(res.Dimension, isStorage: false);
                    uint depth = _comparisonTextures.Contains(res.Slot) ? 2u : 0u;
                    uint sampledScalar = res.ReturnType switch
                    {
                        DxbcReturnType.UInt => _tUint,
                        DxbcReturnType.SInt => _tInt,
                        _ => _tFloat
                    };
                    uint imgType = GetImageType(sampledScalar, dim, depth, arrayed, ms, sampled: 1u, format: 0u);
                    uint sampledImgType = GetSampledImageType(imgType);
                    uint ptrImg = GetPointerType(ScUniformConstant, imgType);
                    uint varId = AllocId();
                    Emit(_types, 59, ptrImg, varId, ScUniformConstant);
                    EmitName(varId, $"t{res.Slot}");
                    Decorate(varId, DecDescriptorSet, 0u);
                    Decorate(varId, DecBinding, binding);
                    _srvResources[res.Slot] = new SrvResource(res.Slot, res.Dimension, res.ReturnType, res.Stride, false, varId, imgType, sampledImgType);
                }
            }

            // Samplers (bank 2)
            foreach (var samp in _program.Samplers)
            {
                uint varId = AllocId();
                Emit(_types, 59, _tPtrUnifSampler, varId, ScUniformConstant);
                EmitName(varId, $"s{samp.Slot}");
                Decorate(varId, DecDescriptorSet, 0u);
                Decorate(varId, DecBinding, (uint)ComputeDxbcBinding(_program.Stage, 2, samp.Slot));
                _samplerVars[samp.Slot] = varId;
            }

            // UAVs (bank 3): Storage images OR read-write storage buffers
            foreach (var uav in _program.UnorderedAccessViews)
            {
                uint binding = (uint)ComputeDxbcBinding(_program.Stage, 3, uav.Slot);
                if (uav.Dimension is DxbcResourceDimension.RawBuffer or DxbcResourceDimension.StructuredBuffer or DxbcResourceDimension.Buffer)
                {
                    uint ssboVar = DeclareSsboVariable(binding, $"u{uav.Slot}", nonWritable: false);
                    _uavResources[uav.Slot] = new UavResource(uav.Slot, uav.Dimension, uav.ReturnType, uav.Stride, true, ssboVar, 0);
                }
                else
                {
                    (uint dim, uint arrayed, uint ms) = MapImageDimension(uav.Dimension, isStorage: true);
                    AddCapability(CapStorageImageExtendedFormats);
                    uint sampledScalar = uav.ReturnType switch
                    {
                        DxbcReturnType.UInt => _tUint,
                        DxbcReturnType.SInt => _tInt,
                        _ => _tFloat
                    };
                    uint imgType = GetImageType(sampledScalar, dim, depth: 0u, arrayed, ms, sampled: 2u, format: 0u);
                    uint ptrImg = GetPointerType(ScUniformConstant, imgType);
                    uint varId = AllocId();
                    Emit(_types, 59, ptrImg, varId, ScUniformConstant);
                    EmitName(varId, $"u{uav.Slot}");
                    Decorate(varId, DecDescriptorSet, 0u);
                    Decorate(varId, DecBinding, binding);
                    _uavResources[uav.Slot] = new UavResource(uav.Slot, uav.Dimension, uav.ReturnType, uav.Stride, false, varId, imgType);
                }
            }

            // Thread-group shared memory (TGSM)
            foreach (var tgsm in _program.ThreadGroupSharedMemories)
            {
                uint totalBytes = tgsm.IsStructured ? checked(tgsm.Stride * tgsm.Count) : tgsm.Count;
                uint wordCount = Math.Max(1u, (totalBytes + 3u) / 4u);
                uint arrType = GetArrayType(_tUint, wordCount);
                uint ptrArr = GetPointerType(ScWorkgroup, arrType);
                uint varId = AllocId();
                Emit(_types, 59, ptrArr, varId, ScWorkgroup);
                _tgsmVars[tgsm.Slot] = (varId, tgsm.IsStructured ? tgsm.Stride : 4u, wordCount);
            }

            // Immediate Constant Buffer (icb)
            if (_program.ImmediateConstantBuffer.Length > 0)
            {
                int vec4Count = (_program.ImmediateConstantBuffer.Length + 3) / 4;
                uint[] vecIds = new uint[vec4Count];
                for (int i = 0; i < vec4Count; i++)
                {
                    uint x = ConstF32Bits(i * 4 + 0 < _program.ImmediateConstantBuffer.Length ? _program.ImmediateConstantBuffer[i * 4 + 0] : 0u);
                    uint y = ConstF32Bits(i * 4 + 1 < _program.ImmediateConstantBuffer.Length ? _program.ImmediateConstantBuffer[i * 4 + 1] : 0u);
                    uint z = ConstF32Bits(i * 4 + 2 < _program.ImmediateConstantBuffer.Length ? _program.ImmediateConstantBuffer[i * 4 + 2] : 0u);
                    uint w = ConstF32Bits(i * 4 + 3 < _program.ImmediateConstantBuffer.Length ? _program.ImmediateConstantBuffer[i * 4 + 3] : 0u);
                    uint vid = AllocId();
                    Emit(_types, 44, _tVec4, vid, x, y, z, w);
                    vecIds[i] = vid;
                }
                uint arrType = GetArrayType(_tVec4, (uint)vec4Count);
                uint initConst = AllocId();
                var initOps = new uint[2 + vec4Count];
                initOps[0] = arrType;
                initOps[1] = initConst;
                vecIds.CopyTo(initOps, 2);
                Emit(_types, 44, initOps);
                uint ptrPrivArr = GetPointerType(ScPrivate, arrType);
                _icbVar = AllocId();
                Emit(_types, 59, ptrPrivArr, _icbVar, ScPrivate, initConst);
            }
        }

        private uint DeclareSsboVariable(uint binding, string name, bool nonWritable)
        {
            uint rtArr = AllocId();
            Emit(_types, 29, rtArr, _tUint); // OpTypeRuntimeArray uint
            Decorate(rtArr, DecArrayStride, 4u);
            uint ssboStruct = AllocId();
            Emit(_types, 30, ssboStruct, rtArr);
            Decorate(ssboStruct, DecBufferBlock);
            MemberDecorate(ssboStruct, 0u, DecOffset, 0u);
            if (nonWritable)
            {
                MemberDecorate(ssboStruct, 0u, DecNonWritable);
            }
            uint ptrSsbo = GetPointerType(ScUniform, ssboStruct);
            uint varId = AllocId();
            Emit(_types, 59, ptrSsbo, varId, ScUniform);
            EmitName(varId, name);
            Decorate(varId, DecDescriptorSet, 0u);
            Decorate(varId, DecBinding, binding);
            return varId;
        }

        private (uint Dim, uint Arrayed, uint Ms) MapImageDimension(DxbcResourceDimension dim, bool isStorage)
        {
            switch (dim)
            {
                case DxbcResourceDimension.Texture1D:
                    AddCapability(isStorage ? CapImage1D : CapSampled1D);
                    return (0u, 0u, 0u);
                case DxbcResourceDimension.Texture1DArray:
                    AddCapability(isStorage ? CapImage1D : CapSampled1D);
                    return (0u, 1u, 0u);
                case DxbcResourceDimension.Texture2D:
                    return (1u, 0u, 0u);
                case DxbcResourceDimension.Texture2DArray:
                    return (1u, 1u, 0u);
                case DxbcResourceDimension.Texture2DMultisample:
                    return (1u, 0u, 1u);
                case DxbcResourceDimension.Texture2DMultisampleArray:
                    AddCapability(CapImageMSArray);
                    return (1u, 1u, 1u);
                case DxbcResourceDimension.Texture3D:
                    return (2u, 0u, 0u);
                case DxbcResourceDimension.TextureCube:
                    return (3u, 0u, 0u);
                case DxbcResourceDimension.TextureCubeArray:
                    if (!_profile.SupportsImageCubeArray)
                    {
                        throw new NotSupportedException("Vulkan device does not support TextureCubeArray (imageCubeArray feature disabled).");
                    }
                    AddCapability(CapImageCubeArray);
                    if (!isStorage) AddCapability(CapSampledCubeArray);
                    return (3u, 1u, 0u);
                default:
                    throw new NotSupportedException($"Unsupported DXBC resource dimension {dim}.");
            }
        }

        private void DeclareStageIo()
        {
            if (_program.Stage == DxbcShaderStage.Vertex)
            {
                DeclareVertexIo();
            }
            else if (_program.Stage == DxbcShaderStage.Pixel)
            {
                DeclarePixelIo();
            }
            else if (_program.Stage == DxbcShaderStage.Compute)
            {
                DeclareComputeIo();
            }
        }

        private void DeclareVertexIo()
        {
            // Inputs from ISGN
            var seenRegs = new HashSet<uint>();
            foreach (var elem in _program.Inputs)
            {
                if (elem.SystemValue == DxbcSystemValue.VertexId || elem.SemanticName.Equals("SV_VertexID", StringComparison.OrdinalIgnoreCase))
                {
                    _vsVertexIndexVar = DeclareBuiltInInput(_tUint, BuiltInVertexIndex);
                    _vsVertexIndexReg = elem.Register;
                    _vsVertexIndexComp = FirstMaskComponent(elem.Mask);
                    continue;
                }
                if (elem.SystemValue == DxbcSystemValue.InstanceId || elem.SemanticName.Equals("SV_InstanceID", StringComparison.OrdinalIgnoreCase))
                {
                    _vsInstanceIndexVar = DeclareBuiltInInput(_tUint, BuiltInInstanceIndex);
                    _vsInstanceIndexReg = elem.Register;
                    _vsInstanceIndexComp = FirstMaskComponent(elem.Mask);
                    continue;
                }
                if (!seenRegs.Add(elem.Register))
                {
                    continue;
                }

                uint vecType = elem.ComponentType switch
                {
                    DxbcComponentType.UInt32 => _tUvec4,
                    DxbcComponentType.SInt32 => _tIvec4,
                    _ => _tVec4
                };
                uint ptrIn = GetPointerType(ScInput, vecType);
                uint varId = AllocId();
                Emit(_types, 59, ptrIn, varId, ScInput);
                EmitName(varId, $"in_{elem.SemanticName}{elem.SemanticIndex}");
                Decorate(varId, DecLocation, elem.Register);
                _interfaceVars.Add(varId);
                _inputRegs[elem.Register] = new InputRegInfo(elem.Register, varId, elem.ComponentType);
            }

            // Outputs from OSGN
            // Always declare gl_PerVertex for SV_Position
            uint perVertStruct = AllocId();
            Emit(_types, 30, perVertStruct, _tVec4);
            Decorate(perVertStruct, DecBlock);
            MemberDecorate(perVertStruct, 0u, DecBuiltIn, BuiltInPosition);
            uint ptrPerVert = GetPointerType(ScOutput, perVertStruct);
            _vsPerVertexVar = AllocId();
            Emit(_types, 59, ptrPerVert, _vsPerVertexVar, ScOutput);
            _interfaceVars.Add(_vsPerVertexVar);
            _vsPositionShadowVar = AllocId();
            Emit(_funcVars, 59, _tPtrFuncVec4, _vsPositionShadowVar, ScFunction, _cVec4Zero);

            var seenOutRegs = new HashSet<uint>();
            foreach (var elem in _program.Outputs)
            {
                if (elem.SystemValue == DxbcSystemValue.Position || elem.SemanticName.Equals("SV_Position", StringComparison.OrdinalIgnoreCase))
                {
                    _vsPositionReg = elem.Register;
                    continue;
                }
                if (elem.SystemValue == DxbcSystemValue.RenderTargetArrayIndex || elem.SemanticName.Equals("SV_RenderTargetArrayIndex", StringComparison.OrdinalIgnoreCase))
                {
                    throw new NotSupportedException("DXBC SV_RenderTargetArrayIndex in vertex shader is not supported in SPIR-V 1.0 translation.");
                }
                if (elem.SystemValue is DxbcSystemValue.ClipDistance or DxbcSystemValue.CullDistance)
                {
                    continue;
                }
                if (!seenOutRegs.Add(elem.Register))
                {
                    continue;
                }
                uint vecType = elem.ComponentType switch
                {
                    DxbcComponentType.UInt32 => _tUvec4,
                    DxbcComponentType.SInt32 => _tIvec4,
                    _ => _tVec4
                };
                uint ptrOut = GetPointerType(ScOutput, vecType);
                uint varId = AllocId();
                Emit(_types, 59, ptrOut, varId, ScOutput);
                Decorate(varId, DecLocation, elem.Register);
                if (elem.ComponentType is DxbcComponentType.UInt32 or DxbcComponentType.SInt32)
                {
                    Decorate(varId, DecFlat);
                }
                _interfaceVars.Add(varId);
                uint shadow = AllocId();
                Emit(_funcVars, 59, _tPtrFuncVec4, shadow, ScFunction, _cVec4Zero);
                _outputRegs[elem.Register] = new OutputRegInfo(elem.Register, varId, shadow, elem.ComponentType);
            }
        }

        private void DeclarePixelIo()
        {
            var declByReg = new Dictionary<uint, DxbcInputDecl>();
            foreach (var d in _program.InputDeclarations)
            {
                declByReg[d.Register] = d;
            }

            var seenRegs = new HashSet<uint>();
            foreach (var elem in _program.Inputs)
            {
                if (elem.SystemValue == DxbcSystemValue.Position || elem.SemanticName.Equals("SV_Position", StringComparison.OrdinalIgnoreCase))
                {
                    if (_psFragCoordVar == 0)
                    {
                        _psFragCoordVar = DeclareBuiltInInput(_tVec4, BuiltInFragCoord);
                    }
                    _psFragCoordReg = elem.Register;
                    continue;
                }
                if (elem.SystemValue == DxbcSystemValue.IsFrontFace || elem.SemanticName.Equals("SV_IsFrontFace", StringComparison.OrdinalIgnoreCase))
                {
                    if (_psFrontFacingVar == 0)
                    {
                        _psFrontFacingVar = DeclareBuiltInInput(_tBool, BuiltInFrontFacing);
                    }
                    _psFrontFacingReg = elem.Register;
                    continue;
                }
                if (elem.SystemValue == DxbcSystemValue.SampleIndex || elem.SemanticName.Equals("SV_SampleIndex", StringComparison.OrdinalIgnoreCase))
                {
                    if (_psSampleIdVar == 0)
                    {
                        _psSampleIdVar = DeclareBuiltInInput(_tUint, BuiltInSampleId);
                    }
                    _psSampleIdReg = elem.Register;
                    continue;
                }
                if (elem.SystemValue == DxbcSystemValue.PrimitiveId || elem.SemanticName.Equals("SV_PrimitiveID", StringComparison.OrdinalIgnoreCase))
                {
                    if (_psPrimIdVar == 0)
                    {
                        _psPrimIdVar = DeclareBuiltInInput(_tUint, BuiltInPrimitiveId);
                    }
                    _psPrimIdReg = elem.Register;
                    continue;
                }
                if (elem.SystemValue == DxbcSystemValue.Coverage || elem.SemanticName.Equals("SV_Coverage", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                if (!seenRegs.Add(elem.Register))
                {
                    continue;
                }

                uint vecType = elem.ComponentType switch
                {
                    DxbcComponentType.UInt32 => _tUvec4,
                    DxbcComponentType.SInt32 => _tIvec4,
                    _ => _tVec4
                };
                uint ptrIn = GetPointerType(ScInput, vecType);
                uint varId = AllocId();
                Emit(_types, 59, ptrIn, varId, ScInput);
                Decorate(varId, DecLocation, elem.Register);

                DxbcInterpolationMode interp = declByReg.TryGetValue(elem.Register, out var d)
                    ? d.Interpolation
                    : DxbcInterpolationMode.Linear;
                if (interp == DxbcInterpolationMode.Constant || elem.ComponentType is DxbcComponentType.UInt32 or DxbcComponentType.SInt32)
                {
                    Decorate(varId, DecFlat);
                }
                else
                {
                    if (interp is DxbcInterpolationMode.LinearNoPerspective or DxbcInterpolationMode.LinearNoPerspectiveCentroid or DxbcInterpolationMode.LinearNoPerspectiveSample)
                    {
                        Decorate(varId, DecNoPerspective);
                    }
                    if (interp is DxbcInterpolationMode.LinearCentroid or DxbcInterpolationMode.LinearNoPerspectiveCentroid)
                    {
                        Decorate(varId, DecCentroid);
                    }
                    if (interp is DxbcInterpolationMode.LinearSample or DxbcInterpolationMode.LinearNoPerspectiveSample)
                    {
                        Decorate(varId, DecSample);
                    }
                }
                _interfaceVars.Add(varId);
                _inputRegs[elem.Register] = new InputRegInfo(elem.Register, varId, elem.ComponentType);
            }

            // Fragment outputs (SV_Target0..N, SV_Depth)
            var seenOut = new HashSet<uint>();
            foreach (var elem in _program.Outputs)
            {
                if (elem.SystemValue is DxbcSystemValue.Depth or DxbcSystemValue.DepthGreaterEqual or DxbcSystemValue.DepthLessEqual ||
                    elem.SemanticName.StartsWith("SV_Depth", StringComparison.OrdinalIgnoreCase))
                {
                    EnsurePsDepthVar();
                    continue;
                }
                if (elem.SystemValue == DxbcSystemValue.Coverage || elem.SemanticName.Equals("SV_Coverage", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                if (!seenOut.Add(elem.Register))
                {
                    continue;
                }
                uint vecType = elem.ComponentType switch
                {
                    DxbcComponentType.UInt32 => _tUvec4,
                    DxbcComponentType.SInt32 => _tIvec4,
                    _ => _tVec4
                };
                uint ptrOut = GetPointerType(ScOutput, vecType);
                uint varId = AllocId();
                Emit(_types, 59, ptrOut, varId, ScOutput);
                Decorate(varId, DecLocation, elem.Register);
                _interfaceVars.Add(varId);
                uint shadow = AllocId();
                Emit(_funcVars, 59, _tPtrFuncVec4, shadow, ScFunction, _cVec4Zero);
                _outputRegs[elem.Register] = new OutputRegInfo(elem.Register, varId, shadow, elem.ComponentType);
            }

            // Ensure depth variable if instructions reference oDepth
            foreach (var inst in _program.Instructions)
            {
                foreach (var op in inst.Operands)
                {
                    if (op.Type is DxbcOperandType.OutputDepth or DxbcOperandType.OutputDepthGreaterEqual or DxbcOperandType.OutputDepthLessEqual)
                    {
                        EnsurePsDepthVar();
                    }
                }
            }
        }

        private void EnsurePsDepthVar()
        {
            if (_psDepthVar != 0) return;
            uint ptrOutFloat = GetPointerType(ScOutput, _tFloat);
            _psDepthVar = AllocId();
            Emit(_types, 59, ptrOutFloat, _psDepthVar, ScOutput);
            Decorate(_psDepthVar, DecBuiltIn, BuiltInFragDepth);
            _interfaceVars.Add(_psDepthVar);
        }

        private void DeclareComputeIo()
        {
            foreach (var inst in _program.Instructions)
            {
                foreach (var op in inst.Operands)
                {
                    switch (op.Type)
                    {
                        case DxbcOperandType.InputThreadId when _csGlobalIdVar == 0:
                            _csGlobalIdVar = DeclareBuiltInInput(_tUvec3, BuiltInGlobalInvocationId);
                            break;
                        case DxbcOperandType.InputThreadGroupId when _csWorkgroupIdVar == 0:
                            _csWorkgroupIdVar = DeclareBuiltInInput(_tUvec3, BuiltInWorkgroupId);
                            break;
                        case DxbcOperandType.InputThreadIdInGroup when _csLocalIdVar == 0:
                            _csLocalIdVar = DeclareBuiltInInput(_tUvec3, BuiltInLocalInvocationId);
                            break;
                        case DxbcOperandType.InputThreadIdInGroupFlattened when _csLocalIndexVar == 0:
                            _csLocalIndexVar = DeclareBuiltInInput(_tUint, BuiltInLocalInvocationIndex);
                            break;
                    }
                }
            }
        }

        private uint DeclareBuiltInInput(uint typeId, uint builtIn)
        {
            uint ptr = GetPointerType(ScInput, typeId);
            uint varId = AllocId();
            Emit(_types, 59, ptr, varId, ScInput);
            Decorate(varId, DecBuiltIn, builtIn);
            _interfaceVars.Add(varId);
            return varId;
        }

        private static uint FirstMaskComponent(byte mask)
        {
            for (uint c = 0; c < 4; c++)
            {
                if ((mask & (1 << (int)c)) != 0) return c;
            }
            return 0u;
        }

        private void DeclareTempRegisters()
        {
            int count = _program.TempRegisterCount;
            // Scan instructions in case temp index exceeds TempRegisterCount
            foreach (var inst in _program.Instructions)
            {
                foreach (var op in inst.Operands)
                {
                    if (op.Type == DxbcOperandType.Temp && op.Indices.Length > 0)
                    {
                        int idx = (int)op.Indices[0].Immediate;
                        if (idx + 1 > count) count = idx + 1;
                    }
                }
            }
            _tempVars = new uint[count];
            for (int i = 0; i < count; i++)
            {
                uint id = AllocId();
                Emit(_funcVars, 59, _tPtrFuncVec4, id, ScFunction, _cVec4Zero);
                _tempVars[i] = id;
            }

            foreach (var it in _program.IndexableTemps)
            {
                uint len = Math.Max(1u, it.RegisterCount);
                uint arrType = GetArrayType(_tVec4, len);
                uint ptrArr = GetPointerType(ScFunction, arrType);
                uint nullInit = AllocId();
                Emit(_types, 46, arrType, nullInit); // OpConstantNull
                uint varId = AllocId();
                Emit(_funcVars, 59, ptrArr, varId, ScFunction, nullInit);
                _indexableTemps[it.Index] = (varId, _tPtrFuncVec4, len);
            }
        }

        private void FlushOutputs()
        {
            if (_program.Stage == DxbcShaderStage.Vertex && _vsPerVertexVar != 0 && _vsPositionShadowVar != 0)
            {
                uint posVal = AllocId();
                Emit(_funcBody, 61u, _tVec4, posVal, _vsPositionShadowVar);
                uint ptrPos = AllocId();
                Emit(_funcBody, 65u, GetPointerType(ScOutput, _tVec4), ptrPos, _vsPerVertexVar, _cInt0);
                Emit(_funcBody, 62u, ptrPos, posVal);
            }
            foreach (var outInfo in _outputRegs.Values)
            {
                uint val = AllocId();
                Emit(_funcBody, 61u, _tVec4, val, outInfo.ShadowVarId);
                if (outInfo.CompType == DxbcComponentType.UInt32)
                {
                    Emit(_funcBody, 62u, outInfo.GlobalVarId, Bitcast(_tUvec4, val));
                }
                else if (outInfo.CompType == DxbcComponentType.SInt32)
                {
                    Emit(_funcBody, 62u, outInfo.GlobalVarId, Bitcast(_tIvec4, val));
                }
                else
                {
                    Emit(_funcBody, 62u, outInfo.GlobalVarId, val);
                }
            }
        }

        private void EmitInstructions()
        {
            foreach (var inst in _program.Instructions)
            {
                EmitInstruction(inst);
            }
        }

        private void EmitInstruction(DxbcInstruction inst)
        {
            // Structural control flow keywords MUST be processed even when _blockTerminated is true
            switch (inst.Opcode)
            {
                case DxbcOpcode.Else:
                    EmitElse();
                    return;
                case DxbcOpcode.EndIf:
                    EmitEndIf();
                    return;
                case DxbcOpcode.EndLoop:
                    EmitEndLoop();
                    return;
                case DxbcOpcode.Case:
                    EmitSwitchCase(inst);
                    return;
                case DxbcOpcode.Default:
                    EmitSwitchDefault();
                    return;
                case DxbcOpcode.EndSwitch:
                    EmitEndSwitch();
                    return;
            }

            if (_blockTerminated)
            {
                return;
            }

            switch (inst.Opcode)
            {
                case DxbcOpcode.Nop:
                    return;
                case DxbcOpcode.Ret:
                    FlushOutputs();
                    Emit(_funcBody, 253);
                    _blockTerminated = true;
                    return;
                case DxbcOpcode.RetC:
                    EmitRetC(inst);
                    return;
                case DxbcOpcode.Discard:
                    EmitDiscard(inst);
                    return;
                case DxbcOpcode.If:
                    EmitIf(inst);
                    return;
                case DxbcOpcode.Loop:
                    EmitLoop();
                    return;
                case DxbcOpcode.Break:
                    EmitBreak();
                    return;
                case DxbcOpcode.BreakC:
                    EmitBreakC(inst);
                    return;
                case DxbcOpcode.Continue:
                    EmitContinue();
                    return;
                case DxbcOpcode.ContinueC:
                    EmitContinueC(inst);
                    return;
                case DxbcOpcode.Switch:
                    EmitSwitch(inst);
                    return;
                case DxbcOpcode.Mov:
                    StoreFloat4(inst.Operands[0], LoadFloat4(inst.Operands[1]), inst.Saturate);
                    return;
                case DxbcOpcode.MovC:
                    EmitMovC(inst);
                    return;
                case DxbcOpcode.SwapC:
                    EmitSwapC(inst);
                    return;
                case DxbcOpcode.Add:
                    EmitBinaryFloat(inst, 129u); // OpFAdd
                    return;
                case DxbcOpcode.Mul:
                    EmitBinaryFloat(inst, 133u); // OpFMul
                    return;
                case DxbcOpcode.Div:
                    EmitBinaryFloat(inst, 136u); // OpFDiv
                    return;
                case DxbcOpcode.Mad:
                    EmitMad(inst);
                    return;
                case DxbcOpcode.Min:
                    EmitGlslBinaryFloat(inst, GlslFMin);
                    return;
                case DxbcOpcode.Max:
                    EmitGlslBinaryFloat(inst, GlslFMax);
                    return;
                case DxbcOpcode.Dp2:
                    EmitDot(inst, 2);
                    return;
                case DxbcOpcode.Dp3:
                    EmitDot(inst, 3);
                    return;
                case DxbcOpcode.Dp4:
                    EmitDot(inst, 4);
                    return;
                case DxbcOpcode.Sqrt:
                    EmitGlslUnaryFloat(inst, GlslSqrt);
                    return;
                case DxbcOpcode.Rsq:
                    EmitGlslUnaryFloat(inst, GlslInverseSqrt);
                    return;
                case DxbcOpcode.Rcp:
                    EmitRcp(inst);
                    return;
                case DxbcOpcode.Exp:
                    EmitGlslUnaryFloat(inst, GlslExp2);
                    return;
                case DxbcOpcode.Log:
                    EmitGlslUnaryFloat(inst, GlslLog2);
                    return;
                case DxbcOpcode.Frc:
                    EmitGlslUnaryFloat(inst, GlslFract);
                    return;
                case DxbcOpcode.RoundNe:
                    EmitGlslUnaryFloat(inst, GlslRoundEven);
                    return;
                case DxbcOpcode.RoundNi:
                    EmitGlslUnaryFloat(inst, GlslFloor);
                    return;
                case DxbcOpcode.RoundPi:
                    EmitGlslUnaryFloat(inst, GlslCeil);
                    return;
                case DxbcOpcode.RoundZ:
                    EmitGlslUnaryFloat(inst, GlslTrunc);
                    return;
                case DxbcOpcode.SinCos:
                    EmitSinCos(inst);
                    return;
                case DxbcOpcode.DerivRtx:
                    EmitUnaryFloatOp(inst, 207u);
                    return;
                case DxbcOpcode.DerivRty:
                    EmitUnaryFloatOp(inst, 208u);
                    return;
                case DxbcOpcode.DerivRtxFine:
                    EmitUnaryFloatOp(inst, 210u);
                    return;
                case DxbcOpcode.DerivRtyFine:
                    EmitUnaryFloatOp(inst, 211u);
                    return;
                case DxbcOpcode.DerivRtxCoarse:
                    EmitUnaryFloatOp(inst, 212u);
                    return;
                case DxbcOpcode.DerivRtyCoarse:
                    EmitUnaryFloatOp(inst, 213u);
                    return;
                case DxbcOpcode.Eq:
                    EmitFloatCompare(inst, 180u); // OpFOrdEqual
                    return;
                case DxbcOpcode.Ne:
                    EmitFloatCompare(inst, 183u); // OpFUnordNotEqual
                    return;
                case DxbcOpcode.Lt:
                    EmitFloatCompare(inst, 184u); // OpFOrdLessThan
                    return;
                case DxbcOpcode.Ge:
                    EmitFloatCompare(inst, 190u); // OpFOrdGreaterThanEqual
                    return;
                case DxbcOpcode.FtoI:
                    EmitConvertFloatToInt(inst, signed: true);
                    return;
                case DxbcOpcode.FtoU:
                    EmitConvertFloatToInt(inst, signed: false);
                    return;
                case DxbcOpcode.ItoF:
                    EmitConvertIntToFloat(inst, signed: true);
                    return;
                case DxbcOpcode.UtoF:
                    EmitConvertIntToFloat(inst, signed: false);
                    return;
                case DxbcOpcode.F16toF32:
                    EmitF16ToF32(inst);
                    return;
                case DxbcOpcode.F32toF16:
                    EmitF32ToF16(inst);
                    return;
                case DxbcOpcode.IAdd:
                    EmitBinaryInt(inst, 128u, signed: true);
                    return;
                case DxbcOpcode.INeg:
                    EmitUnaryInt(inst, 126u, signed: true);
                    return;
                case DxbcOpcode.IMin:
                    EmitGlslBinaryInt(inst, GlslSMin, signed: true);
                    return;
                case DxbcOpcode.IMax:
                    EmitGlslBinaryInt(inst, GlslSMax, signed: true);
                    return;
                case DxbcOpcode.UMin:
                    EmitGlslBinaryInt(inst, GlslUMin, signed: false);
                    return;
                case DxbcOpcode.UMax:
                    EmitGlslBinaryInt(inst, GlslUMax, signed: false);
                    return;
                case DxbcOpcode.IMad:
                    EmitIMad(inst, signed: true);
                    return;
                case DxbcOpcode.UMad:
                    EmitIMad(inst, signed: false);
                    return;
                case DxbcOpcode.IMul:
                    EmitMulExtended(inst, signed: true);
                    return;
                case DxbcOpcode.UMul:
                    EmitMulExtended(inst, signed: false);
                    return;
                case DxbcOpcode.UDiv:
                    EmitUDiv(inst);
                    return;
                case DxbcOpcode.And:
                    EmitBinaryInt(inst, 199u, signed: false);
                    return;
                case DxbcOpcode.Or:
                    EmitBinaryInt(inst, 197u, signed: false);
                    return;
                case DxbcOpcode.Xor:
                    EmitBinaryInt(inst, 198u, signed: false);
                    return;
                case DxbcOpcode.Not:
                    EmitUnaryInt(inst, 200u, signed: false);
                    return;
                case DxbcOpcode.IShl:
                    EmitShift(inst, 196u, signed: false);
                    return;
                case DxbcOpcode.IShr:
                    EmitShift(inst, 195u, signed: true);
                    return;
                case DxbcOpcode.UShr:
                    EmitShift(inst, 194u, signed: false);
                    return;
                case DxbcOpcode.IEq:
                    EmitIntCompare(inst, 170u, signed: true);
                    return;
                case DxbcOpcode.INe:
                    EmitIntCompare(inst, 171u, signed: true);
                    return;
                case DxbcOpcode.ILt:
                    EmitIntCompare(inst, 177u, signed: true);
                    return;
                case DxbcOpcode.IGe:
                    EmitIntCompare(inst, 175u, signed: true);
                    return;
                case DxbcOpcode.ULt:
                    EmitIntCompare(inst, 176u, signed: false);
                    return;
                case DxbcOpcode.UGe:
                    EmitIntCompare(inst, 174u, signed: false);
                    return;
                case DxbcOpcode.CountBits:
                    EmitUnaryInt(inst, 205u, signed: false);
                    return;
                case DxbcOpcode.BfRev:
                    EmitUnaryInt(inst, 204u, signed: false);
                    return;
                case DxbcOpcode.FirstBitLo:
                    EmitGlslUnaryInt(inst, GlslFindILsb, signed: false);
                    return;
                case DxbcOpcode.FirstBitHi:
                    EmitFirstBitHi(inst, signed: false);
                    return;
                case DxbcOpcode.FirstBitSHi:
                    EmitFirstBitHi(inst, signed: true);
                    return;
                case DxbcOpcode.UBfe:
                    EmitBitFieldExtract(inst, signed: false);
                    return;
                case DxbcOpcode.IBfe:
                    EmitBitFieldExtract(inst, signed: true);
                    return;
                case DxbcOpcode.Bfi:
                    EmitBitFieldInsert(inst);
                    return;
                case DxbcOpcode.UAddC:
                    EmitAddCarrySubBorrow(inst, isAdd: true);
                    return;
                case DxbcOpcode.USubB:
                    EmitAddCarrySubBorrow(inst, isAdd: false);
                    return;
                case DxbcOpcode.Sample:
                case DxbcOpcode.SampleL:
                case DxbcOpcode.SampleB:
                case DxbcOpcode.SampleD:
                case DxbcOpcode.SampleC:
                case DxbcOpcode.SampleCLz:
                    EmitSample(inst);
                    return;
                case DxbcOpcode.Gather4:
                case DxbcOpcode.Gather4C:
                case DxbcOpcode.Gather4Po:
                case DxbcOpcode.Gather4PoC:
                    EmitGather4(inst);
                    return;
                case DxbcOpcode.Ld:
                case DxbcOpcode.LdMs:
                    EmitLd(inst);
                    return;
                case DxbcOpcode.ResInfo:
                    EmitResInfo(inst);
                    return;
                case DxbcOpcode.SampleInfo:
                    EmitSampleInfo(inst);
                    return;
                case DxbcOpcode.Lod:
                    EmitLod(inst);
                    return;
                case DxbcOpcode.LdStructured:
                    EmitLdStructured(inst);
                    return;
                case DxbcOpcode.StoreStructured:
                    EmitStoreStructured(inst);
                    return;
                case DxbcOpcode.LdRaw:
                    EmitLdRaw(inst);
                    return;
                case DxbcOpcode.StoreRaw:
                    EmitStoreRaw(inst);
                    return;
                case DxbcOpcode.LdUavTyped:
                    EmitLdUavTyped(inst);
                    return;
                case DxbcOpcode.StoreUavTyped:
                    EmitStoreUavTyped(inst);
                    return;
                case DxbcOpcode.Sync:
                    EmitSync(inst);
                    return;
                case DxbcOpcode.AtomicIAdd:
                case DxbcOpcode.AtomicAnd:
                case DxbcOpcode.AtomicOr:
                case DxbcOpcode.AtomicXor:
                case DxbcOpcode.AtomicIMin:
                case DxbcOpcode.AtomicIMax:
                case DxbcOpcode.AtomicUMin:
                case DxbcOpcode.AtomicUMax:
                case DxbcOpcode.AtomicCmpStore:
                case DxbcOpcode.ImmAtomicIAdd:
                case DxbcOpcode.ImmAtomicAnd:
                case DxbcOpcode.ImmAtomicOr:
                case DxbcOpcode.ImmAtomicXor:
                case DxbcOpcode.ImmAtomicExch:
                case DxbcOpcode.ImmAtomicCmpExch:
                case DxbcOpcode.ImmAtomicIMin:
                case DxbcOpcode.ImmAtomicIMax:
                case DxbcOpcode.ImmAtomicUMin:
                case DxbcOpcode.ImmAtomicUMax:
                    EmitAtomic(inst);
                    return;
                default:
                    throw new NotSupportedException($"Unsupported DXBC opcode {inst.Opcode} in {_program.Stage} shader.");
            }
        }

        // ---------------------------------------------------------------------
        // Operand Loading & Storing
        // ---------------------------------------------------------------------

        private uint Bitcast(uint targetType, uint srcId)
        {
            uint id = AllocId();
            Emit(_funcBody, 124u, targetType, id, srcId);
            return id;
        }

        private uint LoadRawVec4(DxbcOperand op)
        {
            switch (op.Type)
            {
                case DxbcOperandType.Temp:
                {
                    int idx = (int)op.Indices[0].Immediate;
                    uint id = AllocId();
                    Emit(_funcBody, 61u, _tVec4, id, _tempVars[idx]);
                    return id;
                }
                case DxbcOperandType.IndexableTemp:
                {
                    int bank = (int)op.Indices[0].Immediate;
                    if (!_indexableTemps.TryGetValue(bank, out var info))
                    {
                        throw new InvalidDataException($"DXBC references undeclared indexable temp x{bank}.");
                    }
                    uint elemIdx = EvalIndexUint(op.Indices[1]);
                    uint ptr = AllocId();
                    Emit(_funcBody, 65u, info.ElemPtrType, ptr, info.VarId, elemIdx);
                    uint val = AllocId();
                    Emit(_funcBody, 61u, _tVec4, val, ptr);
                    return val;
                }
                case DxbcOperandType.Immediate32:
                {
                    if (op.ImmediateValues.Length == 1)
                    {
                        uint c = ConstF32Bits(op.ImmediateValues[0]);
                        uint id = AllocId();
                        Emit(_funcBody, 80u, _tVec4, id, c, c, c, c);
                        return id;
                    }
                    uint c0 = ConstF32Bits(op.ImmediateValues.Length > 0 ? op.ImmediateValues[0] : 0u);
                    uint c1 = ConstF32Bits(op.ImmediateValues.Length > 1 ? op.ImmediateValues[1] : 0u);
                    uint c2 = ConstF32Bits(op.ImmediateValues.Length > 2 ? op.ImmediateValues[2] : 0u);
                    uint c3 = ConstF32Bits(op.ImmediateValues.Length > 3 ? op.ImmediateValues[3] : 0u);
                    uint vid = AllocId();
                    Emit(_funcBody, 80u, _tVec4, vid, c0, c1, c2, c3);
                    return vid;
                }
                case DxbcOperandType.ConstantBuffer:
                {
                    int slot = (int)op.Indices[0].Immediate;
                    if (!_cbVars.TryGetValue(slot, out var cb))
                    {
                        throw new InvalidDataException($"DXBC references undeclared constant buffer cb{slot}.");
                    }
                    uint elemIdx = EvalIndexUint(op.Indices[1]);
                    uint ptr = AllocId();
                    Emit(_funcBody, 65u, _tPtrUnifVec4, ptr, cb.VarId, _cInt0, elemIdx);
                    uint val = AllocId();
                    Emit(_funcBody, 61u, _tVec4, val, ptr);
                    return val;
                }
                case DxbcOperandType.ImmediateConstantBuffer:
                {
                    if (_icbVar == 0)
                    {
                        throw new InvalidDataException("DXBC references icb without immediate constant buffer data.");
                    }
                    uint elemIdx = EvalIndexUint(op.Indices[0]);
                    uint ptr = AllocId();
                    Emit(_funcBody, 65u, _tPtrPrivVec4, ptr, _icbVar, elemIdx);
                    uint val = AllocId();
                    Emit(_funcBody, 61u, _tVec4, val, ptr);
                    return val;
                }
                case DxbcOperandType.Input:
                {
                    uint reg = op.Indices[0].Immediate;
                    return LoadInputRegister(reg);
                }
                case DxbcOperandType.InputThreadId:
                {
                    uint v = AllocId(); Emit(_funcBody, 61u, _tUvec3, v, _csGlobalIdVar);
                    return PackUvec3AsFloat4(v);
                }
                case DxbcOperandType.InputThreadGroupId:
                {
                    uint v = AllocId(); Emit(_funcBody, 61u, _tUvec3, v, _csWorkgroupIdVar);
                    return PackUvec3AsFloat4(v);
                }
                case DxbcOperandType.InputThreadIdInGroup:
                {
                    uint v = AllocId(); Emit(_funcBody, 61u, _tUvec3, v, _csLocalIdVar);
                    return PackUvec3AsFloat4(v);
                }
                case DxbcOperandType.InputThreadIdInGroupFlattened:
                {
                    uint s = AllocId(); Emit(_funcBody, 61u, _tUint, s, _csLocalIndexVar);
                    uint sf = Bitcast(_tFloat, s);
                    uint id = AllocId(); Emit(_funcBody, 80u, _tVec4, id, sf, sf, sf, sf);
                    return id;
                }
                default:
                    throw new NotSupportedException($"Unsupported DXBC source operand type {op.Type} in {_program.Stage} shader.");
            }
        }

        private uint PackUvec3AsFloat4(uint uvec3Id)
        {
            uint x = AllocId(); Emit(_funcBody, 81u, _tUint, x, uvec3Id, 0u);
            uint y = AllocId(); Emit(_funcBody, 81u, _tUint, y, uvec3Id, 1u);
            uint z = AllocId(); Emit(_funcBody, 81u, _tUint, z, uvec3Id, 2u);
            uint uv4 = AllocId(); Emit(_funcBody, 80u, _tUvec4, uv4, x, y, z, _cUint0);
            return Bitcast(_tVec4, uv4);
        }

        private uint LoadInputRegister(uint reg)
        {
            if (_program.Stage == DxbcShaderStage.Vertex)
            {
                if (reg == _vsVertexIndexReg && _vsVertexIndexVar != 0)
                {
                    uint v = AllocId(); Emit(_funcBody, 61u, _tUint, v, _vsVertexIndexVar);
                    return PlaceScalarUintAtComponent(v, _vsVertexIndexComp);
                }
                if (reg == _vsInstanceIndexReg && _vsInstanceIndexVar != 0)
                {
                    uint v = AllocId(); Emit(_funcBody, 61u, _tUint, v, _vsInstanceIndexVar);
                    return PlaceScalarUintAtComponent(v, _vsInstanceIndexComp);
                }
            }
            else if (_program.Stage == DxbcShaderStage.Pixel)
            {
                if (reg == _psFragCoordReg && _psFragCoordVar != 0)
                {
                    uint v = AllocId(); Emit(_funcBody, 61u, _tVec4, v, _psFragCoordVar);
                    return v;
                }
                if (reg == _psFrontFacingReg && _psFrontFacingVar != 0)
                {
                    uint b = AllocId(); Emit(_funcBody, 61u, _tBool, b, _psFrontFacingVar);
                    uint u = AllocId(); Emit(_funcBody, 169u, _tUint, u, b, _cUintAllOnes, _cUint0);
                    return PlaceScalarUintAtComponent(u, 0u);
                }
                if (reg == _psSampleIdReg && _psSampleIdVar != 0)
                {
                    uint v = AllocId(); Emit(_funcBody, 61u, _tUint, v, _psSampleIdVar);
                    return PlaceScalarUintAtComponent(v, 0u);
                }
                if (reg == _psPrimIdReg && _psPrimIdVar != 0)
                {
                    uint v = AllocId(); Emit(_funcBody, 61u, _tUint, v, _psPrimIdVar);
                    return PlaceScalarUintAtComponent(v, 0u);
                }
            }

            if (_inputRegs.TryGetValue(reg, out var info))
            {
                uint loadType = info.CompType switch
                {
                    DxbcComponentType.UInt32 => _tUvec4,
                    DxbcComponentType.SInt32 => _tIvec4,
                    _ => _tVec4
                };
                uint v = AllocId();
                Emit(_funcBody, 61u, loadType, v, info.VarId);
                return loadType == _tVec4 ? v : Bitcast(_tVec4, v);
            }

            throw new InvalidDataException($"DXBC {_program.Stage} shader reads undeclared input register v{reg}.");
        }

        private uint PlaceScalarUintAtComponent(uint uintVal, uint comp)
        {
            uint f = Bitcast(_tFloat, uintVal);
            uint c0 = comp == 0 ? f : _cFloat0;
            uint c1 = comp == 1 ? f : _cFloat0;
            uint c2 = comp == 2 ? f : _cFloat0;
            uint c3 = comp == 3 ? f : _cFloat0;
            uint id = AllocId();
            Emit(_funcBody, 80u, _tVec4, id, c0, c1, c2, c3);
            return id;
        }

        private uint ApplySwizzle(uint vec4Id, DxbcOperand op)
        {
            if (op.SelectionMode == DxbcOperandSelectionMode.Select1)
            {
                uint c = op.SwizzleX;
                uint id = AllocId();
                Emit(_funcBody, 79u, _tVec4, id, vec4Id, vec4Id, c, c, c, c);
                return id;
            }
            if (op.SwizzleX == 0 && op.SwizzleY == 1 && op.SwizzleZ == 2 && op.SwizzleW == 3)
            {
                return vec4Id;
            }
            uint shuf = AllocId();
            Emit(_funcBody, 79u, _tVec4, shuf, vec4Id, vec4Id, op.SwizzleX, op.SwizzleY, op.SwizzleZ, op.SwizzleW);
            return shuf;
        }

        private uint LoadFloat4(DxbcOperand op)
        {
            uint v = ApplySwizzle(LoadRawVec4(op), op);
            if (op.Absolute)
            {
                uint absId = AllocId();
                Emit(_funcBody, 12u, _tVec4, absId, _glslExtId, GlslFAbs, v);
                v = absId;
            }
            if (op.Negate)
            {
                uint negId = AllocId();
                Emit(_funcBody, 127u, _tVec4, negId, v); // OpFNegate
                v = negId;
            }
            return v;
        }

        private uint LoadUint4(DxbcOperand op)
        {
            uint v = Bitcast(_tUvec4, ApplySwizzle(LoadRawVec4(op), op));
            if (op.Negate)
            {
                uint iv = Bitcast(_tIvec4, v);
                uint neg = AllocId();
                Emit(_funcBody, 126u, _tIvec4, neg, iv); // OpSNegate
                v = Bitcast(_tUvec4, neg);
            }
            return v;
        }

        private uint LoadInt4(DxbcOperand op)
        {
            uint v = Bitcast(_tIvec4, ApplySwizzle(LoadRawVec4(op), op));
            if (op.Absolute)
            {
                uint absId = AllocId();
                Emit(_funcBody, 12u, _tIvec4, absId, _glslExtId, 5u /* SAbs */, v);
                v = absId;
            }
            if (op.Negate)
            {
                uint neg = AllocId();
                Emit(_funcBody, 126u, _tIvec4, neg, v);
                v = neg;
            }
            return v;
        }

        private uint LoadScalarUint(DxbcOperand op)
        {
            uint uv4 = LoadUint4(op);
            uint id = AllocId();
            Emit(_funcBody, 81u, _tUint, id, uv4, 0u);
            return id;
        }

        private uint LoadScalarInt(DxbcOperand op)
        {
            uint iv4 = LoadInt4(op);
            uint id = AllocId();
            Emit(_funcBody, 81u, _tInt, id, iv4, 0u);
            return id;
        }

        private uint EvalIndexUint(DxbcOperandIndex idx)
        {
            if (!idx.IsRelative || idx.Relative == null)
            {
                return ConstU32(idx.Immediate);
            }
            uint rel = LoadScalarUint(idx.Relative);
            if (idx.Immediate == 0) return rel;
            uint sum = AllocId();
            Emit(_funcBody, 128u, _tUint, sum, rel, ConstU32(idx.Immediate));
            return sum;
        }

        private void StoreFloat4(DxbcOperand dst, uint valVec4, bool saturate)
        {
            if (dst.Type == DxbcOperandType.Null)
            {
                return;
            }
            if (saturate)
            {
                uint clamped = AllocId();
                Emit(_funcBody, 12u, _tVec4, clamped, _glslExtId, GlslFClamp, valVec4, _cVec4Zero, _cVec4One);
                valVec4 = clamped;
            }

            if (dst.Type is DxbcOperandType.OutputDepth or DxbcOperandType.OutputDepthGreaterEqual or DxbcOperandType.OutputDepthLessEqual)
            {
                uint s = AllocId();
                Emit(_funcBody, 81u, _tFloat, s, valVec4, 0u);
                Emit(_funcBody, 62u, _psDepthVar, s);
                return;
            }

            byte mask = dst.WriteMask == 0 ? (byte)0xF : dst.WriteMask;
            if (dst.Type == DxbcOperandType.Temp)
            {
                StoreMaskedVec4(_tempVars[(int)dst.Indices[0].Immediate], _tVec4, valVec4, mask);
                return;
            }
            if (dst.Type == DxbcOperandType.IndexableTemp)
            {
                int bank = (int)dst.Indices[0].Immediate;
                if (!_indexableTemps.TryGetValue(bank, out var info))
                {
                    throw new InvalidDataException($"DXBC stores to undeclared indexable temp x{bank}.");
                }
                uint elemIdx = EvalIndexUint(dst.Indices[1]);
                uint ptr = AllocId();
                Emit(_funcBody, 65u, info.ElemPtrType, ptr, info.VarId, elemIdx);
                StoreMaskedVec4(ptr, _tVec4, valVec4, mask);
                return;
            }
            if (dst.Type == DxbcOperandType.Output)
            {
                uint reg = dst.Indices[0].Immediate;
                if (_program.Stage == DxbcShaderStage.Vertex && reg == _vsPositionReg)
                {
                    StoreMaskedVec4(_vsPositionShadowVar, _tVec4, valVec4, mask);
                    return;
                }
                if (_outputRegs.TryGetValue(reg, out var outInfo))
                {
                    StoreMaskedVec4(outInfo.ShadowVarId, _tVec4, valVec4, mask);
                    return;
                }
                return;
            }

            throw new NotSupportedException($"Unsupported DXBC destination operand type {dst.Type}.");
        }

        private void StoreUint4(DxbcOperand dst, uint uvec4Val) =>
            StoreFloat4(dst, Bitcast(_tVec4, uvec4Val), saturate: false);

        private void StoreInt4(DxbcOperand dst, uint ivec4Val) =>
            StoreFloat4(dst, Bitcast(_tVec4, ivec4Val), saturate: false);

        private void StoreMaskedVec4(uint ptrVar, uint vecType, uint newVal, byte mask)
        {
            if ((mask & 0xF) == 0xF)
            {
                Emit(_funcBody, 62u, ptrVar, newVal);
                return;
            }
            uint oldVal = AllocId();
            Emit(_funcBody, 61u, vecType, oldVal, ptrVar);
            uint c0 = (mask & 1) != 0 ? 4u : 0u;
            uint c1 = (mask & 2) != 0 ? 5u : 1u;
            uint c2 = (mask & 4) != 0 ? 6u : 2u;
            uint c3 = (mask & 8) != 0 ? 7u : 3u;
            uint merged = AllocId();
            Emit(_funcBody, 79u, vecType, merged, oldVal, newVal, c0, c1, c2, c3);
            Emit(_funcBody, 62u, ptrVar, merged);
        }

        // ---------------------------------------------------------------------
        // Structured Control Flow
        // ---------------------------------------------------------------------

        private uint EvalBranchCondition(DxbcOperand condOp, bool testNonZero)
        {
            uint scalar = LoadScalarUint(condOp);
            uint cmp = AllocId();
            Emit(_funcBody, testNonZero ? 171u : 170u, _tBool, cmp, scalar, _cUint0);
            return cmp;
        }

        private void EmitIf(DxbcInstruction inst)
        {
            uint cond = EvalBranchCondition(inst.Operands[0], inst.TestNonZero);
            uint thenLabel = AllocId();
            uint elseLabel = AllocId();
            uint mergeLabel = AllocId();
            Emit(_funcBody, 247u, mergeLabel, 0u); // OpSelectionMerge
            Emit(_funcBody, 250u, cond, thenLabel, elseLabel); // OpBranchConditional
            Emit(_funcBody, 248u, thenLabel);
            _ifStack.Push(new IfFrame(elseLabel, mergeLabel));
            _blockTerminated = false;
        }

        private void EmitElse()
        {
            if (_ifStack.Count == 0) throw new InvalidDataException("Unmatched DXBC else.");
            var frame = _ifStack.Peek();
            if (!_blockTerminated)
            {
                Emit(_funcBody, 249u, frame.MergeLabel);
            }
            frame.SawElse = true;
            Emit(_funcBody, 248u, frame.ElseLabel);
            _blockTerminated = false;
        }

        private void EmitEndIf()
        {
            if (_ifStack.Count == 0) throw new InvalidDataException("Unmatched DXBC endif.");
            var frame = _ifStack.Pop();
            if (!_blockTerminated)
            {
                Emit(_funcBody, 249u, frame.MergeLabel);
            }
            if (!frame.SawElse)
            {
                Emit(_funcBody, 248u, frame.ElseLabel);
                Emit(_funcBody, 249u, frame.MergeLabel);
            }
            Emit(_funcBody, 248u, frame.MergeLabel);
            _blockTerminated = false;
        }

        private void EmitLoop()
        {
            uint headerLabel = AllocId();
            uint bodyLabel = AllocId();
            uint continueLabel = AllocId();
            uint mergeLabel = AllocId();
            Emit(_funcBody, 249u, headerLabel);
            Emit(_funcBody, 248u, headerLabel);
            Emit(_funcBody, 246u, mergeLabel, continueLabel, 0u); // OpLoopMerge
            Emit(_funcBody, 249u, bodyLabel);
            Emit(_funcBody, 248u, bodyLabel);
            _loopStack.Push(new LoopFrame(headerLabel, continueLabel, mergeLabel));
            _breakTargets.Push(mergeLabel);
            _blockTerminated = false;
        }

        private void EmitEndLoop()
        {
            if (_loopStack.Count == 0) throw new InvalidDataException("Unmatched DXBC endloop.");
            var frame = _loopStack.Pop();
            _breakTargets.Pop();
            if (!_blockTerminated)
            {
                Emit(_funcBody, 249u, frame.ContinueLabel);
            }
            Emit(_funcBody, 248u, frame.ContinueLabel);
            Emit(_funcBody, 249u, frame.HeaderLabel);
            Emit(_funcBody, 248u, frame.MergeLabel);
            _blockTerminated = false;
        }

        private readonly Stack<uint> _breakTargets = new();

        private void EmitBreak()
        {
            if (_breakTargets.Count == 0) throw new InvalidDataException("DXBC break outside loop or switch.");
            Emit(_funcBody, 249u, _breakTargets.Peek());
            _blockTerminated = true;
        }

        private void EmitBreakC(DxbcInstruction inst)
        {
            if (_breakTargets.Count == 0) throw new InvalidDataException("DXBC breakc outside loop or switch.");
            uint cond = EvalBranchCondition(inst.Operands[0], inst.TestNonZero);
            uint afterLabel = AllocId();
            Emit(_funcBody, 247u, afterLabel, 0u);
            Emit(_funcBody, 250u, cond, _breakTargets.Peek(), afterLabel);
            Emit(_funcBody, 248u, afterLabel);
            _blockTerminated = false;
        }

        private void EmitContinue()
        {
            if (_loopStack.Count == 0) throw new InvalidDataException("DXBC continue outside loop.");
            Emit(_funcBody, 249u, _loopStack.Peek().ContinueLabel);
            _blockTerminated = true;
        }

        private void EmitContinueC(DxbcInstruction inst)
        {
            if (_loopStack.Count == 0) throw new InvalidDataException("DXBC continuec outside loop.");
            uint cond = EvalBranchCondition(inst.Operands[0], inst.TestNonZero);
            uint afterLabel = AllocId();
            Emit(_funcBody, 247u, afterLabel, 0u);
            Emit(_funcBody, 250u, cond, _loopStack.Peek().ContinueLabel, afterLabel);
            Emit(_funcBody, 248u, afterLabel);
            _blockTerminated = false;
        }

        private void EmitRetC(DxbcInstruction inst)
        {
            uint cond = EvalBranchCondition(inst.Operands[0], inst.TestNonZero);
            uint retLabel = AllocId();
            uint afterLabel = AllocId();
            Emit(_funcBody, 247u, afterLabel, 0u);
            Emit(_funcBody, 250u, cond, retLabel, afterLabel);
            Emit(_funcBody, 248u, retLabel);
            FlushOutputs();
            Emit(_funcBody, 253u);
            Emit(_funcBody, 248u, afterLabel);
            _blockTerminated = false;
        }

        private void EmitDiscard(DxbcInstruction inst)
        {
            uint cond = EvalBranchCondition(inst.Operands[0], inst.TestNonZero);
            uint killLabel = AllocId();
            uint afterLabel = AllocId();
            Emit(_funcBody, 247u, afterLabel, 0u);
            Emit(_funcBody, 250u, cond, killLabel, afterLabel);
            Emit(_funcBody, 248u, killLabel);
            Emit(_funcBody, 252u); // OpKill
            Emit(_funcBody, 248u, afterLabel);
            _blockTerminated = false;
        }

        private void EmitSwitch(DxbcInstruction inst)
        {
            uint sel = LoadScalarUint(inst.Operands[0]);
            uint mergeLabel = AllocId();
            var frame = new SwitchFrame(sel, mergeLabel);
            // Save current _funcBody prefix and collect case blocks into _funcBody cleanly
            frame.SavedBody.AddRange(_funcBody);
            _funcBody.Clear();
            _switchStack.Push(frame);
            _breakTargets.Push(mergeLabel);
            _blockTerminated = true;
        }

        private void EmitSwitchCase(DxbcInstruction inst)
        {
            if (_switchStack.Count == 0) throw new InvalidDataException("Unmatched DXBC case.");
            var frame = _switchStack.Peek();
            uint val = inst.Operands[0].ImmediateValues[0];
            uint lbl = AllocId();
            if (frame.HasOpenBlock && !_blockTerminated)
            {
                Emit(_funcBody, 249u, lbl); // fallthrough
            }
            frame.Cases.Add((val, lbl));
            Emit(_funcBody, 248u, lbl);
            frame.HasOpenBlock = true;
            _blockTerminated = false;
        }

        private void EmitSwitchDefault()
        {
            if (_switchStack.Count == 0) throw new InvalidDataException("Unmatched DXBC default.");
            var frame = _switchStack.Peek();
            uint lbl = AllocId();
            if (frame.HasOpenBlock && !_blockTerminated)
            {
                Emit(_funcBody, 249u, lbl);
            }
            frame.DefaultLabel = lbl;
            Emit(_funcBody, 248u, lbl);
            frame.HasOpenBlock = true;
            _blockTerminated = false;
        }

        private void EmitEndSwitch()
        {
            if (_switchStack.Count == 0) throw new InvalidDataException("Unmatched DXBC endswitch.");
            var frame = _switchStack.Pop();
            _breakTargets.Pop();
            if (frame.HasOpenBlock && !_blockTerminated)
            {
                Emit(_funcBody, 249u, frame.MergeLabel);
            }
            var caseCode = new List<uint>(_funcBody);
            _funcBody.Clear();
            _funcBody.AddRange(frame.SavedBody);

            uint defaultTarget = frame.DefaultLabel != 0 ? frame.DefaultLabel : frame.MergeLabel;
            Emit(_funcBody, 247u, frame.MergeLabel, 0u); // OpSelectionMerge
            var swOps = new uint[2 + frame.Cases.Count * 2];
            swOps[0] = frame.SelectorId;
            swOps[1] = defaultTarget;
            for (int i = 0; i < frame.Cases.Count; i++)
            {
                swOps[2 + i * 2] = frame.Cases[i].Value;
                swOps[2 + i * 2 + 1] = frame.Cases[i].Label;
            }
            Emit(_funcBody, 251u, swOps); // OpSwitch
            _funcBody.AddRange(caseCode);
            Emit(_funcBody, 248u, frame.MergeLabel);
            _blockTerminated = false;
        }

        // ---------------------------------------------------------------------
        // Arithmetic, Logic, Bitwise & Conversions
        // ---------------------------------------------------------------------

        private void EmitMovC(DxbcInstruction inst)
        {
            uint condU = LoadUint4(inst.Operands[1]);
            uint a = LoadFloat4(inst.Operands[2]);
            uint b = LoadFloat4(inst.Operands[3]);
            uint cmp = AllocId();
            Emit(_funcBody, 171u, _tBvec4, cmp, condU, _cUvec4Zero); // OpINotEqual
            uint res = AllocId();
            Emit(_funcBody, 169u, _tVec4, res, cmp, a, b); // OpSelect
            StoreFloat4(inst.Operands[0], res, inst.Saturate);
        }

        private void EmitSwapC(DxbcInstruction inst)
        {
            // DXBC SM5 swapc dst0, dst1, src0, src1, src2:
            // Component-wise: if (src0 != 0) { dst0 = src2; dst1 = src1; } else { dst0 = src1; dst1 = src2; }
            // Load all sources before storing either destination so dst/src register aliasing stays exact.
            uint condU = LoadUint4(inst.Operands[2]);
            uint cmp = AllocId();
            Emit(_funcBody, 171u, _tBvec4, cmp, condU, _cUvec4Zero); // OpINotEqual

            bool hasModifiers = inst.Operands[3].Negate || inst.Operands[3].Absolute
                || inst.Operands[4].Negate || inst.Operands[4].Absolute;
            if (!hasModifiers)
            {
                uint aU = LoadUint4(inst.Operands[3]);
                uint bU = LoadUint4(inst.Operands[4]);
                if (inst.Operands[0].Type != DxbcOperandType.Null)
                {
                    uint res0 = AllocId();
                    Emit(_funcBody, 169u, _tUvec4, res0, cmp, bU, aU);
                    StoreUint4(inst.Operands[0], res0);
                }
                if (inst.Operands[1].Type != DxbcOperandType.Null)
                {
                    uint res1 = AllocId();
                    Emit(_funcBody, 169u, _tUvec4, res1, cmp, aU, bU);
                    StoreUint4(inst.Operands[1], res1);
                }
            }
            else
            {
                uint a = LoadFloat4(inst.Operands[3]);
                uint b = LoadFloat4(inst.Operands[4]);
                if (inst.Operands[0].Type != DxbcOperandType.Null)
                {
                    uint res0 = AllocId();
                    Emit(_funcBody, 169u, _tVec4, res0, cmp, b, a);
                    StoreFloat4(inst.Operands[0], res0, inst.Saturate);
                }
                if (inst.Operands[1].Type != DxbcOperandType.Null)
                {
                    uint res1 = AllocId();
                    Emit(_funcBody, 169u, _tVec4, res1, cmp, a, b);
                    StoreFloat4(inst.Operands[1], res1, inst.Saturate);
                }
            }
        }

        private void EmitBinaryFloat(DxbcInstruction inst, uint spirvOp)
        {
            uint a = LoadFloat4(inst.Operands[1]);
            uint b = LoadFloat4(inst.Operands[2]);
            uint res = AllocId();
            Emit(_funcBody, spirvOp, _tVec4, res, a, b);
            StoreFloat4(inst.Operands[0], res, inst.Saturate);
        }

        private void EmitMad(DxbcInstruction inst)
        {
            uint a = LoadFloat4(inst.Operands[1]);
            uint b = LoadFloat4(inst.Operands[2]);
            uint c = LoadFloat4(inst.Operands[3]);
            uint prod = AllocId();
            Emit(_funcBody, 133u, _tVec4, prod, a, b);
            uint sum = AllocId();
            Emit(_funcBody, 129u, _tVec4, sum, prod, c);
            StoreFloat4(inst.Operands[0], sum, inst.Saturate);
        }

        private void EmitRcp(DxbcInstruction inst)
        {
            uint a = LoadFloat4(inst.Operands[1]);
            uint res = AllocId();
            Emit(_funcBody, 136u, _tVec4, res, _cVec4One, a);
            StoreFloat4(inst.Operands[0], res, inst.Saturate);
        }

        private void EmitGlslUnaryFloat(DxbcInstruction inst, uint glslOp)
        {
            uint a = LoadFloat4(inst.Operands[1]);
            uint res = AllocId();
            Emit(_funcBody, 12u, _tVec4, res, _glslExtId, glslOp, a);
            StoreFloat4(inst.Operands[0], res, inst.Saturate);
        }

        private void EmitGlslBinaryFloat(DxbcInstruction inst, uint glslOp)
        {
            uint a = LoadFloat4(inst.Operands[1]);
            uint b = LoadFloat4(inst.Operands[2]);
            uint res = AllocId();
            Emit(_funcBody, 12u, _tVec4, res, _glslExtId, glslOp, a, b);
            StoreFloat4(inst.Operands[0], res, inst.Saturate);
        }

        private void EmitUnaryFloatOp(DxbcInstruction inst, uint spirvOp)
        {
            uint a = LoadFloat4(inst.Operands[1]);
            uint res = AllocId();
            Emit(_funcBody, spirvOp, _tVec4, res, a);
            StoreFloat4(inst.Operands[0], res, inst.Saturate);
        }

        private void EmitDot(DxbcInstruction inst, int dims)
        {
            uint a = LoadFloat4(inst.Operands[1]);
            uint b = LoadFloat4(inst.Operands[2]);
            uint dot;
            if (dims == 4)
            {
                dot = AllocId();
                Emit(_funcBody, 148u, _tFloat, dot, a, b);
            }
            else if (dims == 3)
            {
                uint a3 = AllocId(); Emit(_funcBody, 79u, _tVec3, a3, a, a, 0u, 1u, 2u);
                uint b3 = AllocId(); Emit(_funcBody, 79u, _tVec3, b3, b, b, 0u, 1u, 2u);
                dot = AllocId(); Emit(_funcBody, 148u, _tFloat, dot, a3, b3);
            }
            else
            {
                uint a2 = AllocId(); Emit(_funcBody, 79u, _tVec2, a2, a, a, 0u, 1u);
                uint b2 = AllocId(); Emit(_funcBody, 79u, _tVec2, b2, b, b, 0u, 1u);
                dot = AllocId(); Emit(_funcBody, 148u, _tFloat, dot, a2, b2);
            }
            uint splat = AllocId();
            Emit(_funcBody, 80u, _tVec4, splat, dot, dot, dot, dot);
            StoreFloat4(inst.Operands[0], splat, inst.Saturate);
        }

        private void EmitSinCos(DxbcInstruction inst)
        {
            uint angle = LoadFloat4(inst.Operands[2]);
            if (inst.Operands[0].Type != DxbcOperandType.Null)
            {
                uint s = AllocId();
                Emit(_funcBody, 12u, _tVec4, s, _glslExtId, GlslSin, angle);
                StoreFloat4(inst.Operands[0], s, inst.Saturate);
            }
            if (inst.Operands[1].Type != DxbcOperandType.Null)
            {
                uint c = AllocId();
                Emit(_funcBody, 12u, _tVec4, c, _glslExtId, GlslCos, angle);
                StoreFloat4(inst.Operands[1], c, inst.Saturate);
            }
        }

        private void EmitFloatCompare(DxbcInstruction inst, uint spirvCmpOp)
        {
            uint a = LoadFloat4(inst.Operands[1]);
            uint b = LoadFloat4(inst.Operands[2]);
            uint cmp = AllocId();
            Emit(_funcBody, spirvCmpOp, _tBvec4, cmp, a, b);
            uint mask = AllocId();
            Emit(_funcBody, 169u, _tUvec4, mask, cmp, _cUvec4AllOnes, _cUvec4Zero);
            StoreUint4(inst.Operands[0], mask);
        }

        private void EmitIntCompare(DxbcInstruction inst, uint spirvCmpOp, bool signed)
        {
            uint a = signed ? LoadInt4(inst.Operands[1]) : LoadUint4(inst.Operands[1]);
            uint b = signed ? LoadInt4(inst.Operands[2]) : LoadUint4(inst.Operands[2]);
            uint cmp = AllocId();
            Emit(_funcBody, spirvCmpOp, _tBvec4, cmp, a, b);
            uint mask = AllocId();
            Emit(_funcBody, 169u, _tUvec4, mask, cmp, _cUvec4AllOnes, _cUvec4Zero);
            StoreUint4(inst.Operands[0], mask);
        }

        private void EmitConvertFloatToInt(DxbcInstruction inst, bool signed)
        {
            uint a = LoadFloat4(inst.Operands[1]);
            uint res = AllocId();
            if (signed)
            {
                Emit(_funcBody, 110u, _tIvec4, res, a); // OpConvertFToS
                StoreInt4(inst.Operands[0], res);
            }
            else
            {
                Emit(_funcBody, 109u, _tUvec4, res, a); // OpConvertFToU
                StoreUint4(inst.Operands[0], res);
            }
        }

        private void EmitConvertIntToFloat(DxbcInstruction inst, bool signed)
        {
            uint a = signed ? LoadInt4(inst.Operands[1]) : LoadUint4(inst.Operands[1]);
            uint res = AllocId();
            Emit(_funcBody, signed ? 111u : 112u, _tVec4, res, a);
            StoreFloat4(inst.Operands[0], res, inst.Saturate);
        }

        private void EmitF16ToF32(DxbcInstruction inst)
        {
            uint srcU = LoadUint4(inst.Operands[1]);
            uint[] comps = new uint[4];
            for (uint c = 0; c < 4; c++)
            {
                uint sc = AllocId(); Emit(_funcBody, 81u, _tUint, sc, srcU, c);
                uint unpacked = AllocId(); Emit(_funcBody, 12u, _tVec2, unpacked, _glslExtId, GlslUnpackHalf2x16, sc);
                uint f = AllocId(); Emit(_funcBody, 81u, _tFloat, f, unpacked, 0u);
                comps[c] = f;
            }
            uint v = AllocId();
            Emit(_funcBody, 80u, _tVec4, v, comps[0], comps[1], comps[2], comps[3]);
            StoreFloat4(inst.Operands[0], v, inst.Saturate);
        }

        private void EmitF32ToF16(DxbcInstruction inst)
        {
            uint srcF = LoadFloat4(inst.Operands[1]);
            uint[] comps = new uint[4];
            for (uint c = 0; c < 4; c++)
            {
                uint sf = AllocId(); Emit(_funcBody, 81u, _tFloat, sf, srcF, c);
                uint pair = AllocId(); Emit(_funcBody, 80u, _tVec2, pair, sf, _cFloat0);
                uint packed = AllocId(); Emit(_funcBody, 12u, _tUint, packed, _glslExtId, GlslPackHalf2x16, pair);
                uint low16 = AllocId(); Emit(_funcBody, 199u, _tUint, low16, packed, ConstU32(0xFFFFu));
                comps[c] = low16;
            }
            uint uv = AllocId();
            Emit(_funcBody, 80u, _tUvec4, uv, comps[0], comps[1], comps[2], comps[3]);
            StoreUint4(inst.Operands[0], uv);
        }

        private void EmitBinaryInt(DxbcInstruction inst, uint spirvOp, bool signed)
        {
            uint ty = signed ? _tIvec4 : _tUvec4;
            uint a = signed ? LoadInt4(inst.Operands[1]) : LoadUint4(inst.Operands[1]);
            uint b = signed ? LoadInt4(inst.Operands[2]) : LoadUint4(inst.Operands[2]);
            uint res = AllocId();
            Emit(_funcBody, spirvOp, ty, res, a, b);
            if (signed) StoreInt4(inst.Operands[0], res);
            else StoreUint4(inst.Operands[0], res);
        }

        private void EmitUnaryInt(DxbcInstruction inst, uint spirvOp, bool signed)
        {
            uint ty = signed ? _tIvec4 : _tUvec4;
            uint a = signed ? LoadInt4(inst.Operands[1]) : LoadUint4(inst.Operands[1]);
            uint res = AllocId();
            Emit(_funcBody, spirvOp, ty, res, a);
            if (signed) StoreInt4(inst.Operands[0], res);
            else StoreUint4(inst.Operands[0], res);
        }

        private void EmitGlslUnaryInt(DxbcInstruction inst, uint glslOp, bool signed)
        {
            uint ty = signed ? _tIvec4 : _tUvec4;
            uint a = signed ? LoadInt4(inst.Operands[1]) : LoadUint4(inst.Operands[1]);
            uint res = AllocId();
            Emit(_funcBody, 12u, ty, res, _glslExtId, glslOp, a);
            if (signed) StoreInt4(inst.Operands[0], res);
            else StoreUint4(inst.Operands[0], res);
        }

        private void EmitGlslBinaryInt(DxbcInstruction inst, uint glslOp, bool signed)
        {
            uint ty = signed ? _tIvec4 : _tUvec4;
            uint a = signed ? LoadInt4(inst.Operands[1]) : LoadUint4(inst.Operands[1]);
            uint b = signed ? LoadInt4(inst.Operands[2]) : LoadUint4(inst.Operands[2]);
            uint res = AllocId();
            Emit(_funcBody, 12u, ty, res, _glslExtId, glslOp, a, b);
            if (signed) StoreInt4(inst.Operands[0], res);
            else StoreUint4(inst.Operands[0], res);
        }

        private void EmitShift(DxbcInstruction inst, uint spirvOp, bool signed)
        {
            uint ty = signed ? _tIvec4 : _tUvec4;
            uint a = signed ? LoadInt4(inst.Operands[1]) : LoadUint4(inst.Operands[1]);
            uint shift = LoadUint4(inst.Operands[2]);
            uint c31 = ConstU32(31u);
            uint mask31 = AllocId(); Emit(_funcBody, 80u, _tUvec4, mask31, c31, c31, c31, c31);
            uint clampedShift = AllocId(); Emit(_funcBody, 199u, _tUvec4, clampedShift, shift, mask31);
            uint res = AllocId();
            Emit(_funcBody, spirvOp, ty, res, a, clampedShift);
            if (signed) StoreInt4(inst.Operands[0], res);
            else StoreUint4(inst.Operands[0], res);
        }

        private void EmitIMad(DxbcInstruction inst, bool signed)
        {
            uint ty = signed ? _tIvec4 : _tUvec4;
            uint a = signed ? LoadInt4(inst.Operands[1]) : LoadUint4(inst.Operands[1]);
            uint b = signed ? LoadInt4(inst.Operands[2]) : LoadUint4(inst.Operands[2]);
            uint c = signed ? LoadInt4(inst.Operands[3]) : LoadUint4(inst.Operands[3]);
            uint prod = AllocId(); Emit(_funcBody, 132u, ty, prod, a, b);
            uint sum = AllocId(); Emit(_funcBody, 128u, ty, sum, prod, c);
            if (signed) StoreInt4(inst.Operands[0], sum);
            else StoreUint4(inst.Operands[0], sum);
        }

        private void EmitMulExtended(DxbcInstruction inst, bool signed)
        {
            uint ty = signed ? _tIvec4 : _tUvec4;
            uint a = signed ? LoadInt4(inst.Operands[2]) : LoadUint4(inst.Operands[2]);
            uint b = signed ? LoadInt4(inst.Operands[3]) : LoadUint4(inst.Operands[3]);
            if (inst.Operands[0].Type == DxbcOperandType.Null && inst.Operands[1].Type != DxbcOperandType.Null)
            {
                uint lo = AllocId(); Emit(_funcBody, 132u, ty, lo, a, b);
                if (signed) StoreInt4(inst.Operands[1], lo); else StoreUint4(inst.Operands[1], lo);
                return;
            }
            uint resStruct = AllocId(); Emit(_types, 30, resStruct, ty, ty);
            uint pair = AllocId(); Emit(_funcBody, signed ? 152u : 151u, resStruct, pair, a, b);
            if (inst.Operands[1].Type != DxbcOperandType.Null)
            {
                uint lo = AllocId(); Emit(_funcBody, 81u, ty, lo, pair, 0u);
                if (signed) StoreInt4(inst.Operands[1], lo); else StoreUint4(inst.Operands[1], lo);
            }
            if (inst.Operands[0].Type != DxbcOperandType.Null)
            {
                uint hi = AllocId(); Emit(_funcBody, 81u, ty, hi, pair, 1u);
                if (signed) StoreInt4(inst.Operands[0], hi); else StoreUint4(inst.Operands[0], hi);
            }
        }

        private void EmitUDiv(DxbcInstruction inst)
        {
            uint a = LoadUint4(inst.Operands[2]);
            uint b = LoadUint4(inst.Operands[3]);
            if (inst.Operands[0].Type != DxbcOperandType.Null)
            {
                uint q = AllocId(); Emit(_funcBody, 134u, _tUvec4, q, a, b);
                StoreUint4(inst.Operands[0], q);
            }
            if (inst.Operands[1].Type != DxbcOperandType.Null)
            {
                uint r = AllocId(); Emit(_funcBody, 137u, _tUvec4, r, a, b);
                StoreUint4(inst.Operands[1], r);
            }
        }

        private void EmitAddCarrySubBorrow(DxbcInstruction inst, bool isAdd)
        {
            uint a = LoadUint4(inst.Operands[2]);
            uint b = LoadUint4(inst.Operands[3]);
            uint resStruct = AllocId(); Emit(_types, 30, resStruct, _tUvec4, _tUvec4);
            uint pair = AllocId(); Emit(_funcBody, isAdd ? 149u : 150u, resStruct, pair, a, b);
            if (inst.Operands[0].Type != DxbcOperandType.Null)
            {
                uint sum = AllocId(); Emit(_funcBody, 81u, _tUvec4, sum, pair, 0u);
                StoreUint4(inst.Operands[0], sum);
            }
            if (inst.Operands[1].Type != DxbcOperandType.Null)
            {
                uint carry = AllocId(); Emit(_funcBody, 81u, _tUvec4, carry, pair, 1u);
                StoreUint4(inst.Operands[1], carry);
            }
        }

        private void EmitFirstBitHi(DxbcInstruction inst, bool signed)
        {
            // DXBC firstbit_hi counts from MSB (31 - FindUMsb), returning 0xFFFFFFFF when input == 0
            uint a = signed ? LoadInt4(inst.Operands[1]) : LoadUint4(inst.Operands[1]);
            uint ty = signed ? _tIvec4 : _tUvec4;
            uint msb = AllocId();
            Emit(_funcBody, 12u, ty, msb, _glslExtId, signed ? GlslFindSMsb : GlslFindUMsb, a);
            uint msbI = signed ? msb : Bitcast(_tIvec4, msb);
            uint c31 = ConstS32(31);
            uint v31 = AllocId(); Emit(_funcBody, 80u, _tIvec4, v31, c31, c31, c31, c31);
            uint cNeg1 = ConstS32(-1);
            uint vNeg1 = AllocId(); Emit(_funcBody, 80u, _tIvec4, vNeg1, cNeg1, cNeg1, cNeg1, cNeg1);
            uint isNeg = AllocId(); Emit(_funcBody, 177u, _tBvec4, isNeg, msbI, Bitcast(_tIvec4, _cUvec4Zero));
            uint fromMsb = AllocId(); Emit(_funcBody, 130u, _tIvec4, fromMsb, v31, msbI);
            uint res = AllocId(); Emit(_funcBody, 169u, _tIvec4, res, isNeg, vNeg1, fromMsb);
            StoreInt4(inst.Operands[0], res);
        }

        private void EmitBitFieldExtract(DxbcInstruction inst, bool signed)
        {
            uint width = LoadUint4(inst.Operands[1]);
            uint offset = LoadUint4(inst.Operands[2]);
            uint src = signed ? LoadInt4(inst.Operands[3]) : LoadUint4(inst.Operands[3]);
            uint ty = signed ? _tIvec4 : _tUvec4;
            uint scalarTy = signed ? _tInt : _tUint;
            uint[] comps = new uint[4];
            for (uint c = 0; c < 4; c++)
            {
                uint s = AllocId(); Emit(_funcBody, 81u, scalarTy, s, src, c);
                uint o = AllocId(); Emit(_funcBody, 81u, _tUint, o, offset, c);
                uint w = AllocId(); Emit(_funcBody, 81u, _tUint, w, width, c);
                uint oM = AllocId(); Emit(_funcBody, 199u, _tUint, oM, o, ConstU32(31u));
                uint wM = AllocId(); Emit(_funcBody, 199u, _tUint, wM, w, ConstU32(31u));
                uint r = AllocId(); Emit(_funcBody, signed ? 202u : 203u, scalarTy, r, s, oM, wM);
                comps[c] = r;
            }
            uint res = AllocId(); Emit(_funcBody, 80u, ty, res, comps[0], comps[1], comps[2], comps[3]);
            if (signed) StoreInt4(inst.Operands[0], res);
            else StoreUint4(inst.Operands[0], res);
        }

        private void EmitBitFieldInsert(DxbcInstruction inst)
        {
            uint width = LoadUint4(inst.Operands[1]);
            uint offset = LoadUint4(inst.Operands[2]);
            uint insert = LoadUint4(inst.Operands[3]);
            uint baseVal = LoadUint4(inst.Operands[4]);
            uint[] comps = new uint[4];
            for (uint c = 0; c < 4; c++)
            {
                uint b = AllocId(); Emit(_funcBody, 81u, _tUint, b, baseVal, c);
                uint ins = AllocId(); Emit(_funcBody, 81u, _tUint, ins, insert, c);
                uint o = AllocId(); Emit(_funcBody, 81u, _tUint, o, offset, c);
                uint w = AllocId(); Emit(_funcBody, 81u, _tUint, w, width, c);
                uint oM = AllocId(); Emit(_funcBody, 199u, _tUint, oM, o, ConstU32(31u));
                uint wM = AllocId(); Emit(_funcBody, 199u, _tUint, wM, w, ConstU32(31u));
                uint r = AllocId(); Emit(_funcBody, 201u, _tUint, r, b, ins, oM, wM);
                comps[c] = r;
            }
            uint res = AllocId(); Emit(_funcBody, 80u, _tUvec4, res, comps[0], comps[1], comps[2], comps[3]);
            StoreUint4(inst.Operands[0], res);
        }

        // ---------------------------------------------------------------------
        // Texture Sampling, Load, Gather & Query
        // ---------------------------------------------------------------------

        private SrvResource RequireSrv(DxbcOperand op)
        {
            int slot = (int)op.Indices[0].Immediate;
            if (!_srvResources.TryGetValue(slot, out var srv))
            {
                throw new InvalidDataException($"DXBC {_program.Stage} shader references undeclared texture/SRV t{slot}.");
            }
            return srv;
        }

        private uint RequireSampler(DxbcOperand op)
        {
            int slot = (int)op.Indices[0].Immediate;
            if (!_samplerVars.TryGetValue(slot, out uint varId))
            {
                throw new InvalidDataException($"DXBC {_program.Stage} shader references undeclared sampler s{slot}.");
            }
            return varId;
        }

        private uint ExtractCoordVector(uint vec4Id, DxbcResourceDimension dim, out int coordDims)
        {
            coordDims = dim switch
            {
                DxbcResourceDimension.Texture1D => 1,
                DxbcResourceDimension.Texture2D or DxbcResourceDimension.Texture1DArray => 2,
                DxbcResourceDimension.Texture3D or DxbcResourceDimension.TextureCube or DxbcResourceDimension.Texture2DArray => 3,
                DxbcResourceDimension.TextureCubeArray => 4,
                _ => throw new NotSupportedException($"Unsupported texture sampling dimension {dim}.")
            };
            if (coordDims == 1)
            {
                uint id = AllocId(); Emit(_funcBody, 81u, _tFloat, id, vec4Id, 0u); return id;
            }
            if (coordDims == 2)
            {
                uint id = AllocId(); Emit(_funcBody, 79u, _tVec2, id, vec4Id, vec4Id, 0u, 1u); return id;
            }
            if (coordDims == 3)
            {
                uint id = AllocId(); Emit(_funcBody, 79u, _tVec3, id, vec4Id, vec4Id, 0u, 1u, 2u); return id;
            }
            return vec4Id;
        }

        private uint MakeConstTexOffset(DxbcInstruction inst, DxbcResourceDimension dim)
        {
            int offsetDims = dim switch
            {
                DxbcResourceDimension.Texture1D or DxbcResourceDimension.Texture1DArray => 1,
                DxbcResourceDimension.Texture2D or DxbcResourceDimension.Texture2DArray => 2,
                DxbcResourceDimension.Texture3D => 3,
                _ => 0
            };
            if (offsetDims == 1) return ConstS32(inst.TexOffsetU);
            if (offsetDims == 2)
            {
                uint id = AllocId();
                Emit(_types, 44, _tIvec2, id, ConstS32(inst.TexOffsetU), ConstS32(inst.TexOffsetV));
                return id;
            }
            if (offsetDims == 3)
            {
                uint id = AllocId();
                Emit(_types, 44, _tIvec3, id, ConstS32(inst.TexOffsetU), ConstS32(inst.TexOffsetV), ConstS32(inst.TexOffsetW));
                return id;
            }
            return 0u;
        }

        private void EmitSample(DxbcInstruction inst)
        {
            var srv = RequireSrv(inst.Operands[2]);
            uint sampVar = RequireSampler(inst.Operands[3]);
            uint img = AllocId(); Emit(_funcBody, 61u, srv.ImageTypeId, img, srv.VarId);
            uint samp = AllocId(); Emit(_funcBody, 61u, _tSampler, samp, sampVar);
            uint combined = AllocId(); Emit(_funcBody, 86u, srv.SampledImageTypeId, combined, img, samp);

            uint coordFull = LoadFloat4(inst.Operands[1]);
            uint coord = ExtractCoordVector(coordFull, srv.Dimension, out _);
            uint constOffset = inst.HasTexOffset ? MakeConstTexOffset(inst, srv.Dimension) : 0u;
            bool forceExplicitLod = _program.Stage != DxbcShaderStage.Pixel;

            uint rawResult;
            switch (inst.Opcode)
            {
                case DxbcOpcode.Sample:
                {
                    if (forceExplicitLod)
                    {
                        rawResult = EmitSampleExplicitLod(combined, coord, _cFloat0, constOffset);
                    }
                    else
                    {
                        rawResult = AllocId();
                        if (constOffset != 0) Emit(_funcBody, 87u, _tVec4, rawResult, combined, coord, 0x8u, constOffset);
                        else Emit(_funcBody, 87u, _tVec4, rawResult, combined, coord);
                    }
                    break;
                }
                case DxbcOpcode.SampleL:
                {
                    uint lodVec = LoadFloat4(inst.Operands[4]);
                    uint lod = AllocId(); Emit(_funcBody, 81u, _tFloat, lod, lodVec, 0u);
                    rawResult = EmitSampleExplicitLod(combined, coord, lod, constOffset);
                    break;
                }
                case DxbcOpcode.SampleB:
                {
                    uint biasVec = LoadFloat4(inst.Operands[4]);
                    uint bias = AllocId(); Emit(_funcBody, 81u, _tFloat, bias, biasVec, 0u);
                    rawResult = AllocId();
                    if (constOffset != 0) Emit(_funcBody, 87u, _tVec4, rawResult, combined, coord, 0x9u, bias, constOffset);
                    else Emit(_funcBody, 87u, _tVec4, rawResult, combined, coord, 0x1u, bias);
                    break;
                }
                case DxbcOpcode.SampleD:
                {
                    uint ddxFull = LoadFloat4(inst.Operands[4]);
                    uint ddyFull = LoadFloat4(inst.Operands[5]);
                    uint ddx = ExtractDerivVector(ddxFull, srv.Dimension);
                    uint ddy = ExtractDerivVector(ddyFull, srv.Dimension);
                    rawResult = AllocId();
                    if (constOffset != 0) Emit(_funcBody, 88u, _tVec4, rawResult, combined, coord, 0xCu, ddx, ddy, constOffset);
                    else Emit(_funcBody, 88u, _tVec4, rawResult, combined, coord, 0x4u, ddx, ddy);
                    break;
                }
                case DxbcOpcode.SampleC:
                case DxbcOpcode.SampleCLz:
                {
                    uint drefVec = LoadFloat4(inst.Operands[4]);
                    uint dref = AllocId(); Emit(_funcBody, 81u, _tFloat, dref, drefVec, 0u);
                    uint scalarRes = AllocId();
                    if (inst.Opcode == DxbcOpcode.SampleCLz || forceExplicitLod)
                    {
                        if (constOffset != 0) Emit(_funcBody, 90u, _tFloat, scalarRes, combined, coord, dref, 0xAu, _cFloat0, constOffset);
                        else Emit(_funcBody, 90u, _tFloat, scalarRes, combined, coord, dref, 0x2u, _cFloat0);
                    }
                    else
                    {
                        if (constOffset != 0) Emit(_funcBody, 89u, _tFloat, scalarRes, combined, coord, dref, 0x8u, constOffset);
                        else Emit(_funcBody, 89u, _tFloat, scalarRes, combined, coord, dref);
                    }
                    rawResult = AllocId();
                    Emit(_funcBody, 80u, _tVec4, rawResult, scalarRes, _cFloat0, _cFloat0, _cFloat0);
                    break;
                }
                default:
                    throw new NotSupportedException($"Unsupported sample opcode {inst.Opcode}.");
            }

            uint swizzled = ApplySwizzle(rawResult, inst.Operands[2]);
            StoreFloat4(inst.Operands[0], swizzled, inst.Saturate);
        }

        private uint EmitSampleExplicitLod(uint combined, uint coord, uint lod, uint constOffset)
        {
            uint id = AllocId();
            if (constOffset != 0) Emit(_funcBody, 88u, _tVec4, id, combined, coord, 0xAu, lod, constOffset);
            else Emit(_funcBody, 88u, _tVec4, id, combined, coord, 0x2u, lod);
            return id;
        }

        private uint ExtractDerivVector(uint vec4Id, DxbcResourceDimension dim) => dim switch
        {
            DxbcResourceDimension.Texture1D or DxbcResourceDimension.Texture1DArray => ExtractScalar(vec4Id, 0u),
            DxbcResourceDimension.Texture2D or DxbcResourceDimension.Texture2DArray => ShuffleVec2(vec4Id),
            DxbcResourceDimension.Texture3D or DxbcResourceDimension.TextureCube or DxbcResourceDimension.TextureCubeArray => ShuffleVec3(vec4Id),
            _ => ShuffleVec2(vec4Id)
        };

        private uint ExtractScalar(uint vec4Id, uint c) { uint id = AllocId(); Emit(_funcBody, 81u, _tFloat, id, vec4Id, c); return id; }
        private uint ShuffleVec2(uint vec4Id) { uint id = AllocId(); Emit(_funcBody, 79u, _tVec2, id, vec4Id, vec4Id, 0u, 1u); return id; }
        private uint ShuffleVec3(uint vec4Id) { uint id = AllocId(); Emit(_funcBody, 79u, _tVec3, id, vec4Id, vec4Id, 0u, 1u, 2u); return id; }

        private void EmitGather4(DxbcInstruction inst)
        {
            bool hasPo = inst.Opcode is DxbcOpcode.Gather4Po or DxbcOpcode.Gather4PoC;
            bool isCmp = inst.Opcode is DxbcOpcode.Gather4C or DxbcOpcode.Gather4PoC;
            int resIdx = hasPo ? 3 : 2;
            int sampIdx = resIdx + 1;
            var srv = RequireSrv(inst.Operands[resIdx]);
            uint sampVar = RequireSampler(inst.Operands[sampIdx]);
            uint img = AllocId(); Emit(_funcBody, 61u, srv.ImageTypeId, img, srv.VarId);
            uint samp = AllocId(); Emit(_funcBody, 61u, _tSampler, samp, sampVar);
            uint combined = AllocId(); Emit(_funcBody, 86u, srv.SampledImageTypeId, combined, img, samp);

            uint coordFull = LoadFloat4(inst.Operands[1]);
            uint coord = ExtractCoordVector(coordFull, srv.Dimension, out _);
            uint res = AllocId();
            if (isCmp)
            {
                uint drefVec = LoadFloat4(inst.Operands[sampIdx + 1]);
                uint dref = ExtractScalar(drefVec, 0u);
                if (hasPo)
                {
                    uint off = LoadInt4(inst.Operands[2]);
                    uint off2 = AllocId(); Emit(_funcBody, 79u, _tIvec2, off2, off, off, 0u, 1u);
                    Emit(_funcBody, 97u, _tVec4, res, combined, coord, dref, 0x10u, off2); // Offset
                }
                else Emit(_funcBody, 97u, _tVec4, res, combined, coord, dref);
            }
            else
            {
                uint comp = ConstU32(inst.Operands[resIdx].SwizzleX);
                if (hasPo)
                {
                    uint off = LoadInt4(inst.Operands[2]);
                    uint off2 = AllocId(); Emit(_funcBody, 79u, _tIvec2, off2, off, off, 0u, 1u);
                    Emit(_funcBody, 96u, _tVec4, res, combined, coord, comp, 0x10u, off2);
                }
                else Emit(_funcBody, 96u, _tVec4, res, combined, coord, comp);
            }
            StoreFloat4(inst.Operands[0], res, inst.Saturate);
        }

        private uint GetImageVec4Type(DxbcReturnType retType) => retType switch
        {
            DxbcReturnType.UInt => _tUvec4,
            DxbcReturnType.SInt => _tIvec4,
            _ => _tVec4
        };

        private uint NormalizeImageResultToFloat4(uint valId, DxbcReturnType retType) =>
            retType is DxbcReturnType.UInt or DxbcReturnType.SInt ? Bitcast(_tVec4, valId) : valId;

        private uint ConvertFloat4ToImageValue(uint float4Id, DxbcReturnType retType) => retType switch
        {
            DxbcReturnType.UInt => Bitcast(_tUvec4, float4Id),
            DxbcReturnType.SInt => Bitcast(_tIvec4, float4Id),
            _ => float4Id
        };

        private void EmitLd(DxbcInstruction inst)
        {
            var srv = RequireSrv(inst.Operands[2]);
            uint coordI = LoadInt4(inst.Operands[1]);
            if (srv.IsBufferSsbo)
            {
                // Buffer load by element index (4 x 32-bit values per element)
                uint idx = AllocId(); Emit(_funcBody, 81u, _tUint, idx, Bitcast(_tUvec4, coordI), 0u);
                uint wordBase = AllocId(); Emit(_funcBody, 196u, _tUint, wordBase, idx, ConstU32(2u));
                uint loaded = LoadSsboVec4(srv.VarId, wordBase);
                StoreFloat4(inst.Operands[0], ApplySwizzle(loaded, inst.Operands[2]), inst.Saturate);
                return;
            }

            uint img = AllocId(); Emit(_funcBody, 61u, srv.ImageTypeId, img, srv.VarId);
            uint fetchType = GetImageVec4Type(srv.ReturnType);
            uint fetchRes = AllocId();
            if (inst.Opcode == DxbcOpcode.LdMs)
            {
                uint sampleIdx = LoadScalarInt(inst.Operands[3]);
                uint c = srv.Dimension == DxbcResourceDimension.Texture2DMultisampleArray
                    ? ShuffleIvec3(coordI)
                    : ShuffleIvec2(coordI);
                Emit(_funcBody, 95u, fetchType, fetchRes, img, c, 0x40u, sampleIdx); // Sample operand
            }
            else
            {
                uint c;
                uint lod;
                switch (srv.Dimension)
                {
                    case DxbcResourceDimension.Texture1D:
                        c = ExtractInt(coordI, 0u); lod = ExtractInt(coordI, 1u); break;
                    case DxbcResourceDimension.Texture2D:
                    case DxbcResourceDimension.Texture1DArray:
                        c = ShuffleIvec2(coordI); lod = ExtractInt(coordI, 2u); break;
                    case DxbcResourceDimension.Texture2DArray:
                    case DxbcResourceDimension.Texture3D:
                        c = ShuffleIvec3(coordI); lod = ExtractInt(coordI, 3u); break;
                    default:
                        throw new NotSupportedException($"Unsupported DXBC ld dimension {srv.Dimension}.");
                }
                Emit(_funcBody, 95u, fetchType, fetchRes, img, c, 0x2u, lod); // Lod operand
            }
            uint asFloat4 = NormalizeImageResultToFloat4(fetchRes, srv.ReturnType);
            StoreFloat4(inst.Operands[0], ApplySwizzle(asFloat4, inst.Operands[2]), inst.Saturate);
        }

        private uint ExtractInt(uint ivec4Id, uint c) { uint id = AllocId(); Emit(_funcBody, 81u, _tInt, id, ivec4Id, c); return id; }
        private uint ShuffleIvec2(uint ivec4Id) { uint id = AllocId(); Emit(_funcBody, 79u, _tIvec2, id, ivec4Id, ivec4Id, 0u, 1u); return id; }
        private uint ShuffleIvec3(uint ivec4Id) { uint id = AllocId(); Emit(_funcBody, 79u, _tIvec3, id, ivec4Id, ivec4Id, 0u, 1u, 2u); return id; }

        private void EmitResInfo(DxbcInstruction inst)
        {
            var srv = RequireSrv(inst.Operands[2]);
            uint mip = LoadScalarInt(inst.Operands[1]);
            uint img = AllocId(); Emit(_funcBody, 61u, srv.ImageTypeId, img, srv.VarId);
            uint levels = AllocId(); Emit(_funcBody, 106u, _tUint, levels, img);

            uint w = _cUint0, h = _cUint0, d = _cUint0;
            switch (srv.Dimension)
            {
                case DxbcResourceDimension.Texture1D:
                    w = AllocId(); Emit(_funcBody, 103u, _tUint, w, img, mip);
                    break;
                case DxbcResourceDimension.Texture1DArray:
                {
                    uint sz = AllocId(); Emit(_funcBody, 103u, _tUvec2, sz, img, mip);
                    w = AllocId(); Emit(_funcBody, 81u, _tUint, w, sz, 0u);
                    h = AllocId(); Emit(_funcBody, 81u, _tUint, h, sz, 1u);
                    break;
                }
                case DxbcResourceDimension.Texture2D:
                case DxbcResourceDimension.TextureCube:
                {
                    uint sz = AllocId(); Emit(_funcBody, 103u, _tUvec2, sz, img, mip);
                    w = AllocId(); Emit(_funcBody, 81u, _tUint, w, sz, 0u);
                    h = AllocId(); Emit(_funcBody, 81u, _tUint, h, sz, 1u);
                    break;
                }
                case DxbcResourceDimension.Texture2DArray:
                case DxbcResourceDimension.Texture3D:
                case DxbcResourceDimension.TextureCubeArray:
                {
                    uint sz = AllocId(); Emit(_funcBody, 103u, _tUvec3, sz, img, mip);
                    w = AllocId(); Emit(_funcBody, 81u, _tUint, w, sz, 0u);
                    h = AllocId(); Emit(_funcBody, 81u, _tUint, h, sz, 1u);
                    d = AllocId(); Emit(_funcBody, 81u, _tUint, d, sz, 2u);
                    break;
                }
                case DxbcResourceDimension.Texture2DMultisample:
                {
                    uint sz = AllocId(); Emit(_funcBody, 104u, _tUvec2, sz, img);
                    w = AllocId(); Emit(_funcBody, 81u, _tUint, w, sz, 0u);
                    h = AllocId(); Emit(_funcBody, 81u, _tUint, h, sz, 1u);
                    levels = ConstU32(1u);
                    break;
                }
                default:
                    throw new NotSupportedException($"Unsupported DXBC resinfo dimension {srv.Dimension}.");
            }

            uint uvec = AllocId(); Emit(_funcBody, 80u, _tUvec4, uvec, w, h, d, levels);
            if ((inst.Controls & 2u) != 0) // _uint
            {
                StoreUint4(inst.Operands[0], uvec);
            }
            else
            {
                uint fvec = AllocId(); Emit(_funcBody, 112u, _tVec4, fvec, uvec);
                if ((inst.Controls & 1u) != 0) // _rcpFloat
                {
                    uint rcp = AllocId(); Emit(_funcBody, 136u, _tVec4, rcp, _cVec4One, fvec);
                    fvec = rcp;
                }
                StoreFloat4(inst.Operands[0], fvec, inst.Saturate);
            }
        }

        private void EmitSampleInfo(DxbcInstruction inst)
        {
            uint count;
            if (inst.Operands[1].Type == DxbcOperandType.Rasterizer)
            {
                count = ConstU32(1u);
            }
            else
            {
                var srv = RequireSrv(inst.Operands[1]);
                uint img = AllocId(); Emit(_funcBody, 61u, srv.ImageTypeId, img, srv.VarId);
                count = AllocId(); Emit(_funcBody, 107u, _tUint, count, img);
            }
            uint uv = AllocId(); Emit(_funcBody, 80u, _tUvec4, uv, count, _cUint0, _cUint0, _cUint0);
            if ((inst.Controls & 1u) != 0) StoreUint4(inst.Operands[0], uv);
            else
            {
                uint fv = AllocId(); Emit(_funcBody, 112u, _tVec4, fv, uv);
                StoreFloat4(inst.Operands[0], fv, inst.Saturate);
            }
        }

        private void EmitLod(DxbcInstruction inst)
        {
            var srv = RequireSrv(inst.Operands[2]);
            uint sampVar = RequireSampler(inst.Operands[3]);
            uint img = AllocId(); Emit(_funcBody, 61u, srv.ImageTypeId, img, srv.VarId);
            uint samp = AllocId(); Emit(_funcBody, 61u, _tSampler, samp, sampVar);
            uint combined = AllocId(); Emit(_funcBody, 86u, srv.SampledImageTypeId, combined, img, samp);
            uint coord = ExtractCoordVector(LoadFloat4(inst.Operands[1]), srv.Dimension, out _);
            uint lod2 = AllocId(); Emit(_funcBody, 105u, _tVec2, lod2, combined, coord);
            uint x = AllocId(); Emit(_funcBody, 81u, _tFloat, x, lod2, 0u);
            uint y = AllocId(); Emit(_funcBody, 81u, _tFloat, y, lod2, 1u);
            uint res = AllocId(); Emit(_funcBody, 80u, _tVec4, res, x, y, _cFloat0, _cFloat0);
            StoreFloat4(inst.Operands[0], res, inst.Saturate);
        }

        // ---------------------------------------------------------------------
        // Storage Buffers, Typed UAV Images, TGSM, Sync & Atomics
        // ---------------------------------------------------------------------

        private (uint VarId, uint StrideBytes, bool IsWorkgroup) ResolveBufferTarget(DxbcOperand op)
        {
            int slot = (int)op.Indices[0].Immediate;
            if (op.Type == DxbcOperandType.Resource)
            {
                var srv = RequireSrv(op);
                if (!srv.IsBufferSsbo) throw new InvalidDataException($"DXBC SRV t{slot} is not a raw/structured buffer.");
                return (srv.VarId, srv.Stride, false);
            }
            if (op.Type == DxbcOperandType.UnorderedAccessView)
            {
                if (!_uavResources.TryGetValue(slot, out var uav) || !uav.IsBufferSsbo)
                    throw new InvalidDataException($"DXBC UAV u{slot} is not a raw/structured buffer.");
                return (uav.VarId, uav.Stride, false);
            }
            if (op.Type == DxbcOperandType.ThreadGroupSharedMemory)
            {
                if (!_tgsmVars.TryGetValue(slot, out var tgsm))
                    throw new InvalidDataException($"DXBC TGSM g{slot} is not declared.");
                return (tgsm.VarId, tgsm.StrideBytes, true);
            }
            throw new NotSupportedException($"Unsupported DXBC buffer operand type {op.Type}.");
        }

        private uint ComputeWordAddress(uint structIdx, uint strideBytes, uint byteOffset)
        {
            uint addrBytes = byteOffset;
            if (structIdx != 0)
            {
                uint mul = AllocId(); Emit(_funcBody, 132u, _tUint, mul, structIdx, ConstU32(strideBytes));
                addrBytes = AllocId(); Emit(_funcBody, 128u, _tUint, addrBytes, mul, byteOffset);
            }
            uint wordIdx = AllocId();
            Emit(_funcBody, 194u, _tUint, wordIdx, addrBytes, ConstU32(2u)); // >> 2
            return wordIdx;
        }

        private uint LoadSsboVec4(uint varId, uint wordBase, bool isWorkgroup = false)
        {
            uint[] words = new uint[4];
            for (uint c = 0; c < 4; c++)
            {
                uint wIdx = c == 0 ? wordBase : AllocId();
                if (c > 0) Emit(_funcBody, 128u, _tUint, wIdx, wordBase, ConstU32(c));
                uint ptr = AllocId();
                if (isWorkgroup) Emit(_funcBody, 65u, _tPtrWgUint, ptr, varId, wIdx);
                else Emit(_funcBody, 65u, _tPtrUnifUint, ptr, varId, _cInt0, wIdx);
                uint v = AllocId(); Emit(_funcBody, 61u, _tUint, v, ptr);
                words[c] = v;
            }
            uint uv4 = AllocId(); Emit(_funcBody, 80u, _tUvec4, uv4, words[0], words[1], words[2], words[3]);
            return Bitcast(_tVec4, uv4);
        }

        private void EmitLdStructured(DxbcInstruction inst)
        {
            var (varId, stride, isWg) = ResolveBufferTarget(inst.Operands[3]);
            uint structIdx = LoadScalarUint(inst.Operands[1]);
            uint byteOff = LoadScalarUint(inst.Operands[2]);
            uint wordBase = ComputeWordAddress(structIdx, Math.Max(4u, stride), byteOff);
            byte mask = inst.Operands[0].WriteMask == 0 ? (byte)0xF : inst.Operands[0].WriteMask;
            uint[] words = new uint[4];
            for (uint c = 0; c < 4; c++)
            {
                if ((mask & (1 << (int)c)) == 0) { words[c] = _cUint0; continue; }
                uint srcComp = c switch { 0 => inst.Operands[3].SwizzleX, 1 => inst.Operands[3].SwizzleY, 2 => inst.Operands[3].SwizzleZ, _ => inst.Operands[3].SwizzleW };
                uint wIdx = srcComp == 0 ? wordBase : AllocId();
                if (srcComp > 0) Emit(_funcBody, 128u, _tUint, wIdx, wordBase, ConstU32(srcComp));
                uint ptr = AllocId();
                if (isWg) Emit(_funcBody, 65u, _tPtrWgUint, ptr, varId, wIdx);
                else Emit(_funcBody, 65u, _tPtrUnifUint, ptr, varId, _cInt0, wIdx);
                uint v = AllocId(); Emit(_funcBody, 61u, _tUint, v, ptr);
                words[c] = v;
            }
            uint uv4 = AllocId(); Emit(_funcBody, 80u, _tUvec4, uv4, words[0], words[1], words[2], words[3]);
            StoreUint4(inst.Operands[0], uv4);
        }

        private void EmitStoreStructured(DxbcInstruction inst)
        {
            var (varId, stride, isWg) = ResolveBufferTarget(inst.Operands[0]);
            uint structIdx = LoadScalarUint(inst.Operands[1]);
            uint byteOff = LoadScalarUint(inst.Operands[2]);
            uint valU = LoadUint4(inst.Operands[3]);
            uint wordBase = ComputeWordAddress(structIdx, Math.Max(4u, stride), byteOff);
            byte mask = inst.Operands[0].WriteMask == 0 ? (byte)0xF : inst.Operands[0].WriteMask;
            uint outIdx = 0;
            for (uint c = 0; c < 4; c++)
            {
                if ((mask & (1 << (int)c)) == 0) continue;
                uint wIdx = outIdx == 0 ? wordBase : AllocId();
                if (outIdx > 0) Emit(_funcBody, 128u, _tUint, wIdx, wordBase, ConstU32(outIdx));
                uint ptr = AllocId();
                if (isWg) Emit(_funcBody, 65u, _tPtrWgUint, ptr, varId, wIdx);
                else Emit(_funcBody, 65u, _tPtrUnifUint, ptr, varId, _cInt0, wIdx);
                uint elem = AllocId(); Emit(_funcBody, 81u, _tUint, elem, valU, c);
                Emit(_funcBody, 62u, ptr, elem);
                outIdx++;
            }
        }

        private void EmitLdRaw(DxbcInstruction inst)
        {
            var (varId, _, isWg) = ResolveBufferTarget(inst.Operands[2]);
            uint byteOff = LoadScalarUint(inst.Operands[1]);
            uint wordBase = ComputeWordAddress(0u, 4u, byteOff);
            byte mask = inst.Operands[0].WriteMask == 0 ? (byte)0xF : inst.Operands[0].WriteMask;
            uint[] words = new uint[4];
            for (uint c = 0; c < 4; c++)
            {
                if ((mask & (1 << (int)c)) == 0) { words[c] = _cUint0; continue; }
                uint srcComp = c switch { 0 => inst.Operands[2].SwizzleX, 1 => inst.Operands[2].SwizzleY, 2 => inst.Operands[2].SwizzleZ, _ => inst.Operands[2].SwizzleW };
                uint wIdx = srcComp == 0 ? wordBase : AllocId();
                if (srcComp > 0) Emit(_funcBody, 128u, _tUint, wIdx, wordBase, ConstU32(srcComp));
                uint ptr = AllocId();
                if (isWg) Emit(_funcBody, 65u, _tPtrWgUint, ptr, varId, wIdx);
                else Emit(_funcBody, 65u, _tPtrUnifUint, ptr, varId, _cInt0, wIdx);
                uint v = AllocId(); Emit(_funcBody, 61u, _tUint, v, ptr);
                words[c] = v;
            }
            uint uv4 = AllocId(); Emit(_funcBody, 80u, _tUvec4, uv4, words[0], words[1], words[2], words[3]);
            StoreUint4(inst.Operands[0], uv4);
        }

        private void EmitStoreRaw(DxbcInstruction inst)
        {
            var (varId, _, isWg) = ResolveBufferTarget(inst.Operands[0]);
            uint byteOff = LoadScalarUint(inst.Operands[1]);
            uint valU = LoadUint4(inst.Operands[2]);
            uint wordBase = ComputeWordAddress(0u, 4u, byteOff);
            byte mask = inst.Operands[0].WriteMask == 0 ? (byte)0xF : inst.Operands[0].WriteMask;
            uint outIdx = 0;
            for (uint c = 0; c < 4; c++)
            {
                if ((mask & (1 << (int)c)) == 0) continue;
                uint wIdx = outIdx == 0 ? wordBase : AllocId();
                if (outIdx > 0) Emit(_funcBody, 128u, _tUint, wIdx, wordBase, ConstU32(outIdx));
                uint ptr = AllocId();
                if (isWg) Emit(_funcBody, 65u, _tPtrWgUint, ptr, varId, wIdx);
                else Emit(_funcBody, 65u, _tPtrUnifUint, ptr, varId, _cInt0, wIdx);
                uint elem = AllocId(); Emit(_funcBody, 81u, _tUint, elem, valU, c);
                Emit(_funcBody, 62u, ptr, elem);
                outIdx++;
            }
        }

        private void EmitLdUavTyped(DxbcInstruction inst)
        {
            int slot = (int)inst.Operands[2].Indices[0].Immediate;
            if (!_uavResources.TryGetValue(slot, out var uav) || uav.IsBufferSsbo)
                throw new InvalidDataException($"DXBC ld_uav_typed references invalid typed UAV u{slot}.");
            uint coordI = LoadInt4(inst.Operands[1]);
            uint c = uav.Dimension switch
            {
                DxbcResourceDimension.Texture1D => ExtractInt(coordI, 0u),
                DxbcResourceDimension.Texture2D or DxbcResourceDimension.Texture1DArray => ShuffleIvec2(coordI),
                DxbcResourceDimension.Texture3D or DxbcResourceDimension.Texture2DArray => ShuffleIvec3(coordI),
                _ => throw new NotSupportedException($"Unsupported typed UAV dimension {uav.Dimension}.")
            };
            uint img = AllocId(); Emit(_funcBody, 61u, uav.ImageTypeId, img, uav.VarId);
            uint readType = GetImageVec4Type(uav.ReturnType);
            uint res = AllocId(); Emit(_funcBody, 98u, readType, res, img, c); // OpImageRead
            StoreFloat4(inst.Operands[0], ApplySwizzle(NormalizeImageResultToFloat4(res, uav.ReturnType), inst.Operands[2]), inst.Saturate);
        }

        private void EmitStoreUavTyped(DxbcInstruction inst)
        {
            int slot = (int)inst.Operands[0].Indices[0].Immediate;
            if (!_uavResources.TryGetValue(slot, out var uav) || uav.IsBufferSsbo)
                throw new InvalidDataException($"DXBC store_uav_typed references invalid typed UAV u{slot}.");
            uint coordI = LoadInt4(inst.Operands[1]);
            uint valF = LoadFloat4(inst.Operands[2]);
            uint c = uav.Dimension switch
            {
                DxbcResourceDimension.Texture1D => ExtractInt(coordI, 0u),
                DxbcResourceDimension.Texture2D or DxbcResourceDimension.Texture1DArray => ShuffleIvec2(coordI),
                DxbcResourceDimension.Texture3D or DxbcResourceDimension.Texture2DArray => ShuffleIvec3(coordI),
                _ => throw new NotSupportedException($"Unsupported typed UAV dimension {uav.Dimension}.")
            };
            uint img = AllocId(); Emit(_funcBody, 61u, uav.ImageTypeId, img, uav.VarId);
            Emit(_funcBody, 99u, img, c, ConvertFloat4ToImageValue(valF, uav.ReturnType)); // OpImageWrite
        }

        private void EmitSync(DxbcInstruction inst)
        {
            bool groupSync = (inst.Controls & 1u) != 0;
            uint memSemantics = 0x8u; // AcquireRelease
            if ((inst.Controls & 2u) != 0) memSemantics |= 0x100u; // WorkgroupMemory
            if ((inst.Controls & 0xCu) != 0) memSemantics |= 0x40u | 0x800u; // UniformMemory | ImageMemory
            if (groupSync)
            {
                Emit(_funcBody, 224u, ConstU32(2u), ConstU32(2u), ConstU32(memSemantics)); // OpControlBarrier Workgroup
            }
            else
            {
                Emit(_funcBody, 225u, ConstU32(1u), ConstU32(memSemantics)); // OpMemoryBarrier Device
            }
        }

        private void EmitAtomic(DxbcInstruction inst)
        {
            bool isImm = inst.Opcode >= DxbcOpcode.ImmAtomicIAdd;
            int dstOpIdx = isImm ? 0 : -1;
            int uavOpIdx = isImm ? 1 : 0;
            int addrOpIdx = uavOpIdx + 1;
            int valOpIdx = addrOpIdx + 1;

            var (varId, stride, isWg) = ResolveBufferTarget(inst.Operands[uavOpIdx]);
            uint wordAddr;
            uint addrU = LoadUint4(inst.Operands[addrOpIdx]);
            uint a0 = AllocId(); Emit(_funcBody, 81u, _tUint, a0, addrU, 0u);
            if (stride > 0 && inst.Operands[uavOpIdx].Type != DxbcOperandType.ThreadGroupSharedMemory &&
                _uavResources.TryGetValue((int)inst.Operands[uavOpIdx].Indices[0].Immediate, out var uav) &&
                uav.Dimension == DxbcResourceDimension.StructuredBuffer)
            {
                uint a1 = AllocId(); Emit(_funcBody, 81u, _tUint, a1, addrU, 1u);
                wordAddr = ComputeWordAddress(a0, stride, a1);
            }
            else
            {
                wordAddr = ComputeWordAddress(0u, 4u, a0);
            }

            uint ptr = AllocId();
            if (isWg) Emit(_funcBody, 65u, _tPtrWgUint, ptr, varId, wordAddr);
            else Emit(_funcBody, 65u, _tPtrUnifUint, ptr, varId, _cInt0, wordAddr);

            uint scope = ConstU32(isWg ? 2u : 1u);
            uint semantics = ConstU32(0u);
            uint val0 = LoadScalarUint(inst.Operands[valOpIdx]);
            uint orig = AllocId();

            if (inst.Opcode is DxbcOpcode.AtomicCmpStore or DxbcOpcode.ImmAtomicCmpExch)
            {
                uint val1 = LoadScalarUint(inst.Operands[valOpIdx + 1]);
                Emit(_funcBody, 230u, _tUint, orig, ptr, scope, semantics, semantics, val1, val0);
            }
            else
            {
                uint spirvOp = inst.Opcode switch
                {
                    DxbcOpcode.AtomicIAdd or DxbcOpcode.ImmAtomicIAdd => 234u,
                    DxbcOpcode.AtomicAnd or DxbcOpcode.ImmAtomicAnd => 241u,
                    DxbcOpcode.AtomicOr or DxbcOpcode.ImmAtomicOr => 242u,
                    DxbcOpcode.AtomicXor or DxbcOpcode.ImmAtomicXor => 243u,
                    DxbcOpcode.AtomicUMin or DxbcOpcode.ImmAtomicUMin => 238u,
                    DxbcOpcode.AtomicUMax or DxbcOpcode.ImmAtomicUMax => 240u,
                    DxbcOpcode.AtomicIMin or DxbcOpcode.ImmAtomicIMin => 237u,
                    DxbcOpcode.AtomicIMax or DxbcOpcode.ImmAtomicIMax => 239u,
                    DxbcOpcode.ImmAtomicExch => 229u,
                    _ => throw new NotSupportedException($"Unsupported DXBC atomic opcode {inst.Opcode}.")
                };
                Emit(_funcBody, spirvOp, _tUint, orig, ptr, scope, semantics, val0);
            }

            if (isImm && inst.Operands[dstOpIdx].Type != DxbcOperandType.Null)
            {
                uint splat = AllocId();
                Emit(_funcBody, 80u, _tUvec4, splat, orig, orig, orig, orig);
                StoreUint4(inst.Operands[dstOpIdx], splat);
            }
        }
    }
}

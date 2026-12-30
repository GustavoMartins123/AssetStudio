namespace AssetStudio.Avalonia.Services.SpirV;

/// <summary>
/// Authoritative SPIR-V 1.0–1.6 binary constants shared across DXBC, DXIL, reflection, and validation.
/// Opcode values are verified against the SPIR-V core grammar and SPIR-V 1.3–1.6 specifications.
/// </summary>
internal static class SpirVConstants
{
    internal const uint MagicNumber = 0x07230203u;
    internal const uint Version10 = 0x00010000u;
    internal const uint Version11 = 0x00010100u;
    internal const uint Version12 = 0x00010200u;
    internal const uint Version13 = 0x00010300u;
    internal const uint Version14 = 0x00010400u;
    internal const uint Version15 = 0x00010500u;
    internal const uint Version16 = 0x00010600u;

    internal const int HeaderWordCount = 5;
    internal const int HeaderByteSize = HeaderWordCount * sizeof(uint);

    internal const string GlslStd450Name = "GLSL.std.450";
    internal const string ExtShaderViewportIndexLayer = "SPV_EXT_shader_viewport_index_layer";
    internal const string ExtDescriptorIndexing = "SPV_EXT_descriptor_indexing";
    internal const string ExtDemoteToHelperInvocation = "SPV_EXT_demote_to_helper_invocation";
}

internal static class SpirVOp
{
    internal const uint Nop = 0u;
    internal const uint Undef = 1u;
    internal const uint SourceContinued = 2u;
    internal const uint Source = 3u;
    internal const uint SourceExtension = 4u;
    internal const uint Name = 5u;
    internal const uint MemberName = 6u;
    internal const uint String = 7u;
    internal const uint Line = 8u;
    internal const uint Extension = 10u;
    internal const uint ExtInstImport = 11u;
    internal const uint ExtInst = 12u;
    internal const uint MemoryModel = 14u;
    internal const uint EntryPoint = 15u;
    internal const uint ExecutionMode = 16u;
    internal const uint Capability = 17u;

    internal const uint TypeVoid = 19u;
    internal const uint TypeBool = 20u;
    internal const uint TypeInt = 21u;
    internal const uint TypeFloat = 22u;
    internal const uint TypeVector = 23u;
    internal const uint TypeMatrix = 24u;
    internal const uint TypeImage = 25u;
    internal const uint TypeSampler = 26u;
    internal const uint TypeSampledImage = 27u;
    internal const uint TypeArray = 28u;
    internal const uint TypeRuntimeArray = 29u;
    internal const uint TypeStruct = 30u;
    internal const uint TypeOpaque = 31u;
    internal const uint TypePointer = 32u;
    internal const uint TypeFunction = 33u;
    internal const uint TypeEvent = 34u;
    internal const uint TypeDeviceEvent = 35u;
    internal const uint TypeReserveId = 36u;
    internal const uint TypeQueue = 37u;
    internal const uint TypePipe = 38u;
    internal const uint TypeForwardPointer = 39u;

    internal const uint ConstantTrue = 41u;
    internal const uint ConstantFalse = 42u;
    internal const uint Constant = 43u;
    internal const uint ConstantComposite = 44u;
    internal const uint ConstantSampler = 45u;
    internal const uint ConstantNull = 46u;
    internal const uint SpecConstantTrue = 48u;
    internal const uint SpecConstantFalse = 49u;
    internal const uint SpecConstant = 50u;
    internal const uint SpecConstantComposite = 51u;
    internal const uint SpecConstantOp = 52u;

    internal const uint Function = 54u;
    internal const uint FunctionParameter = 55u;
    internal const uint FunctionEnd = 56u;
    internal const uint FunctionCall = 57u;

    internal const uint Variable = 59u;
    internal const uint ImageTexelPointer = 60u;
    internal const uint Load = 61u;
    internal const uint Store = 62u;
    internal const uint CopyMemory = 63u;
    internal const uint CopyMemorySized = 64u;
    internal const uint AccessChain = 65u;
    internal const uint InBoundsAccessChain = 66u;
    internal const uint PtrAccessChain = 67u;
    internal const uint ArrayLength = 68u;
    internal const uint GenericPtrMemSemantics = 69u;
    internal const uint InBoundsPtrAccessChain = 70u;

    internal const uint Decorate = 71u;
    internal const uint MemberDecorate = 72u;
    internal const uint DecorationGroup = 73u;
    internal const uint GroupDecorate = 74u;
    internal const uint GroupMemberDecorate = 75u;

    internal const uint VectorExtractDynamic = 77u;
    internal const uint VectorInsertDynamic = 78u;
    internal const uint VectorShuffle = 79u;
    internal const uint CompositeConstruct = 80u;
    internal const uint CompositeExtract = 81u;
    internal const uint CompositeInsert = 82u;
    internal const uint CopyObject = 83u;
    internal const uint Transpose = 84u;

    internal const uint SampledImage = 86u;
    internal const uint ImageSampleImplicitLod = 87u;
    internal const uint ImageSampleExplicitLod = 88u;
    internal const uint ImageSampleDrefImplicitLod = 89u;
    internal const uint ImageSampleDrefExplicitLod = 90u;
    internal const uint ImageSampleProjImplicitLod = 91u;
    internal const uint ImageSampleProjExplicitLod = 92u;
    internal const uint ImageSampleProjDrefImplicitLod = 93u;
    internal const uint ImageSampleProjDrefExplicitLod = 94u;
    internal const uint ImageFetch = 95u;
    internal const uint ImageGather = 96u;
    internal const uint ImageDrefGather = 97u;
    internal const uint ImageRead = 98u;
    internal const uint ImageWrite = 99u;
    internal const uint Image = 100u;
    internal const uint ImageQueryFormat = 101u;
    internal const uint ImageQueryOrder = 102u;
    internal const uint ImageQuerySizeLod = 103u;
    internal const uint ImageQuerySize = 104u;
    internal const uint ImageQueryLod = 105u;
    internal const uint ImageQueryLevels = 106u;
    internal const uint ImageQuerySamples = 107u;

    internal const uint ConvertFToU = 109u;
    internal const uint ConvertFToS = 110u;
    internal const uint ConvertSToF = 111u;
    internal const uint ConvertUToF = 112u;
    internal const uint UConvert = 113u;
    internal const uint SConvert = 114u;
    internal const uint FConvert = 115u;
    internal const uint QuantizeToF16 = 116u;
    internal const uint ConvertPtrToU = 117u;
    internal const uint SatConvertSToU = 118u;
    internal const uint SatConvertUToS = 119u;
    internal const uint ConvertUToPtr = 120u;
    internal const uint PtrCastToGeneric = 121u;
    internal const uint GenericCastToPtr = 122u;
    internal const uint GenericCastToPtrExplicit = 123u;
    internal const uint Bitcast = 124u;

    internal const uint SNegate = 126u;
    internal const uint FNegate = 127u;
    internal const uint IAdd = 128u;
    internal const uint FAdd = 129u;
    internal const uint ISub = 130u;
    internal const uint FSub = 131u;
    internal const uint IMul = 132u;
    internal const uint FMul = 133u;
    internal const uint UDiv = 134u;
    internal const uint SDiv = 135u;
    internal const uint FDiv = 136u;
    internal const uint UMod = 137u;
    internal const uint SRem = 138u;
    internal const uint SMod = 139u;
    internal const uint FRem = 140u;
    internal const uint FMod = 141u;
    internal const uint VectorTimesScalar = 142u;
    internal const uint MatrixTimesScalar = 143u;
    internal const uint VectorTimesMatrix = 144u;
    internal const uint MatrixTimesVector = 145u;
    internal const uint MatrixTimesMatrix = 146u;
    internal const uint OuterProduct = 147u;
    internal const uint Dot = 148u;
    internal const uint IAddCarry = 149u;
    internal const uint ISubBorrow = 150u;
    internal const uint UMulExtended = 151u;
    internal const uint SMulExtended = 152u;

    internal const uint Any = 154u;
    internal const uint All = 155u;
    internal const uint IsNan = 156u;
    internal const uint IsInf = 157u;
    internal const uint IsFinite = 158u;
    internal const uint IsNormal = 159u;
    internal const uint SignBitSet = 160u;
    internal const uint LessOrGreater = 161u;
    internal const uint Ordered = 162u;
    internal const uint Unordered = 163u;
    internal const uint LogicalEqual = 164u;
    internal const uint LogicalNotEqual = 165u;
    internal const uint LogicalOr = 166u;
    internal const uint LogicalAnd = 167u;
    internal const uint LogicalNot = 168u;
    internal const uint Select = 169u;
    internal const uint IEqual = 170u;
    internal const uint INotEqual = 171u;
    internal const uint UGreaterThan = 172u;
    internal const uint SGreaterThan = 173u;
    internal const uint UGreaterThanEqual = 174u;
    internal const uint SGreaterThanEqual = 175u;
    internal const uint ULessThan = 176u;
    internal const uint SLessThan = 177u;
    internal const uint ULessThanEqual = 178u;
    internal const uint SLessThanEqual = 179u;
    internal const uint FOrdEqual = 180u;
    internal const uint FUnordEqual = 181u;
    internal const uint FOrdNotEqual = 182u;
    internal const uint FUnordNotEqual = 183u;
    internal const uint FOrdLessThan = 184u;
    internal const uint FUnordLessThan = 185u;
    internal const uint FOrdGreaterThan = 186u;
    internal const uint FUnordGreaterThan = 187u;
    internal const uint FOrdLessThanEqual = 188u;
    internal const uint FUnordLessThanEqual = 189u;
    internal const uint FOrdGreaterThanEqual = 190u;
    internal const uint FUnordGreaterThanEqual = 191u;

    internal const uint ShiftRightLogical = 194u;
    internal const uint ShiftRightArithmetic = 195u;
    internal const uint ShiftLeftLogical = 196u;
    internal const uint BitwiseOr = 197u;
    internal const uint BitwiseXor = 198u;
    internal const uint BitwiseAnd = 199u;
    internal const uint Not = 200u;
    internal const uint BitFieldInsert = 201u;
    internal const uint BitFieldSExtract = 202u;
    internal const uint BitFieldUExtract = 203u;
    internal const uint BitReverse = 204u;
    internal const uint BitCount = 205u;

    internal const uint DPdx = 207u;
    internal const uint DPdy = 208u;
    internal const uint Fwidth = 209u;
    internal const uint DPdxFine = 210u;
    internal const uint DPdyFine = 211u;
    internal const uint FwidthFine = 212u;
    internal const uint DPdxCoarse = 213u;
    internal const uint DPdyCoarse = 214u;
    internal const uint FwidthCoarse = 215u;

    internal const uint EmitVertex = 218u;
    internal const uint EndPrimitive = 219u;
    internal const uint EmitStreamVertex = 220u;
    internal const uint EndStreamPrimitive = 221u;

    internal const uint ControlBarrier = 224u;
    internal const uint MemoryBarrier = 225u;

    internal const uint AtomicLoad = 227u;
    internal const uint AtomicStore = 228u;
    internal const uint AtomicExchange = 229u;
    internal const uint AtomicCompareExchange = 230u;
    internal const uint AtomicCompareExchangeWeak = 231u;
    internal const uint AtomicIIncrement = 232u;
    internal const uint AtomicIDecrement = 233u;
    internal const uint AtomicIAdd = 234u;
    internal const uint AtomicISub = 235u;
    internal const uint AtomicSMin = 236u;
    internal const uint AtomicUMin = 237u;
    internal const uint AtomicSMax = 238u;
    internal const uint AtomicUMax = 239u;
    internal const uint AtomicAnd = 240u;
    internal const uint AtomicOr = 241u;
    internal const uint AtomicXor = 242u;

    internal const uint Phi = 245u;
    internal const uint LoopMerge = 246u;
    internal const uint SelectionMerge = 247u;
    internal const uint Label = 248u;
    internal const uint Branch = 249u;
    internal const uint BranchConditional = 250u;
    internal const uint Switch = 251u;
    internal const uint Kill = 252u;
    internal const uint Return = 253u;
    internal const uint ReturnValue = 254u;
    internal const uint Unreachable = 255u;
    internal const uint LifetimeStart = 256u;
    internal const uint LifetimeStop = 257u;

    internal const uint NoLine = 317u;
    internal const uint ModuleProcessed = 330u;
    internal const uint ExecutionModeId = 331u;
    internal const uint DecorateId = 332u;

    internal const uint GroupNonUniformElect = 333u;
    internal const uint GroupNonUniformAll = 334u;
    internal const uint GroupNonUniformAny = 335u;
    internal const uint GroupNonUniformAllEqual = 336u;
    internal const uint GroupNonUniformBroadcast = 337u;
    internal const uint GroupNonUniformBroadcastFirst = 338u;
    internal const uint GroupNonUniformBallot = 339u;
    internal const uint GroupNonUniformInverseBallot = 340u;
    internal const uint GroupNonUniformBallotBitExtract = 341u;
    internal const uint GroupNonUniformBallotBitCount = 342u;
    internal const uint GroupNonUniformBallotFindLsb = 343u;
    internal const uint GroupNonUniformBallotFindMsb = 344u;
    internal const uint GroupNonUniformShuffle = 345u;
    internal const uint GroupNonUniformShuffleXor = 346u;
    internal const uint GroupNonUniformShuffleUp = 347u;
    internal const uint GroupNonUniformShuffleDown = 348u;
    internal const uint GroupNonUniformIAdd = 349u;
    internal const uint GroupNonUniformFAdd = 350u;
    internal const uint GroupNonUniformIMul = 351u;
    internal const uint GroupNonUniformFMul = 352u;
    internal const uint GroupNonUniformSMin = 353u;
    internal const uint GroupNonUniformUMin = 354u;
    internal const uint GroupNonUniformFMin = 355u;
    internal const uint GroupNonUniformSMax = 356u;
    internal const uint GroupNonUniformUMax = 357u;
    internal const uint GroupNonUniformFMax = 358u;
    internal const uint GroupNonUniformBitwiseAnd = 359u;
    internal const uint GroupNonUniformBitwiseOr = 360u;
    internal const uint GroupNonUniformBitwiseXor = 361u;
    internal const uint GroupNonUniformLogicalAnd = 362u;
    internal const uint GroupNonUniformLogicalOr = 363u;
    internal const uint GroupNonUniformLogicalXor = 364u;
    internal const uint GroupNonUniformQuadBroadcast = 365u;
    internal const uint GroupNonUniformQuadSwap = 366u;

    internal const uint TerminateInvocation = 4416u;
    internal const uint DemoteToHelperInvocation = 5380u;
}

internal static class SpirVCapability
{
    internal const uint Matrix = 0u;
    internal const uint Shader = 1u;
    internal const uint Geometry = 2u;
    internal const uint Tessellation = 3u;
    internal const uint Float16 = 9u;
    internal const uint Float64 = 10u;
    internal const uint Int64 = 11u;
    internal const uint Int64Atomics = 12u;
    internal const uint Int16 = 22u;
    internal const uint ImageGatherExtended = 25u;
    internal const uint StorageImageMultisample = 27u;
    internal const uint UniformBufferArrayDynamicIndexing = 28u;
    internal const uint SampledImageArrayDynamicIndexing = 29u;
    internal const uint StorageBufferArrayDynamicIndexing = 30u;
    internal const uint StorageImageArrayDynamicIndexing = 31u;
    internal const uint ClipDistance = 32u;
    internal const uint CullDistance = 33u;
    internal const uint ImageCubeArray = 34u;
    internal const uint SampleRateShading = 35u;
    internal const uint Int8 = 39u;
    internal const uint InputAttachment = 40u;
    internal const uint MinLod = 42u;
    internal const uint Sampled1D = 43u;
    internal const uint Image1D = 44u;
    internal const uint SampledCubeArray = 45u;
    internal const uint SampledBuffer = 46u;
    internal const uint ImageBuffer = 47u;
    internal const uint ImageMSArray = 48u;
    internal const uint StorageImageExtendedFormats = 49u;
    internal const uint ImageQuery = 50u;
    internal const uint DerivativeControl = 51u;
    internal const uint InterpolationFunction = 52u;
    internal const uint TransformFeedback = 53u;
    internal const uint GeometryStreams = 54u;
    internal const uint StorageImageReadWithoutFormat = 55u;
    internal const uint StorageImageWriteWithoutFormat = 56u;
    internal const uint MultiViewport = 57u;
    internal const uint GroupNonUniform = 61u;
    internal const uint GroupNonUniformVote = 62u;
    internal const uint GroupNonUniformArithmetic = 63u;
    internal const uint GroupNonUniformBallot = 64u;
    internal const uint GroupNonUniformShuffle = 65u;
    internal const uint GroupNonUniformShuffleRelative = 66u;
    internal const uint GroupNonUniformClustered = 67u;
    internal const uint GroupNonUniformQuad = 68u;
    internal const uint ShaderLayer = 69u;
    internal const uint ShaderViewportIndex = 70u;
    internal const uint ShaderViewportIndexLayerEXT = 5254u;
    internal const uint ShaderNonUniform = 5301u;
    internal const uint RuntimeDescriptorArray = 5302u;
    internal const uint InputAttachmentArrayDynamicIndexing = 5303u;
    internal const uint UniformTexelBufferArrayDynamicIndexing = 5304u;
    internal const uint StorageTexelBufferArrayDynamicIndexing = 5305u;
    internal const uint UniformBufferArrayNonUniformIndexing = 5306u;
    internal const uint SampledImageArrayNonUniformIndexing = 5307u;
    internal const uint StorageBufferArrayNonUniformIndexing = 5308u;
    internal const uint StorageImageArrayNonUniformIndexing = 5309u;
    internal const uint InputAttachmentArrayNonUniformIndexing = 5310u;
    internal const uint UniformTexelBufferArrayNonUniformIndexing = 5311u;
    internal const uint StorageTexelBufferArrayNonUniformIndexing = 5312u;
    internal const uint DemoteToHelperInvocation = 5379u;
}

internal static class SpirVStorageClass
{
    internal const uint UniformConstant = 0u;
    internal const uint Input = 1u;
    internal const uint Uniform = 2u;
    internal const uint Output = 3u;
    internal const uint Workgroup = 4u;
    internal const uint CrossWorkgroup = 5u;
    internal const uint Private = 6u;
    internal const uint Function = 7u;
    internal const uint Generic = 8u;
    internal const uint PushConstant = 9u;
    internal const uint AtomicCounter = 10u;
    internal const uint Image = 11u;
    internal const uint StorageBuffer = 12u;
}

internal static class SpirVBuiltIn
{
    internal const uint Position = 0u;
    internal const uint PointSize = 1u;
    internal const uint ClipDistance = 3u;
    internal const uint CullDistance = 4u;
    internal const uint VertexId = 5u;
    internal const uint InstanceId = 6u;
    internal const uint PrimitiveId = 7u;
    internal const uint InvocationId = 8u;
    internal const uint Layer = 9u;
    internal const uint ViewportIndex = 10u;
    internal const uint TessLevelOuter = 11u;
    internal const uint TessLevelInner = 12u;
    internal const uint TessCoord = 13u;
    internal const uint PatchVertices = 14u;
    internal const uint FragCoord = 15u;
    internal const uint PointCoord = 16u;
    internal const uint FrontFacing = 17u;
    internal const uint SampleId = 18u;
    internal const uint SamplePosition = 19u;
    internal const uint SampleMask = 20u;
    internal const uint FragDepth = 22u;
    internal const uint HelperInvocation = 23u;
    internal const uint NumWorkgroups = 24u;
    internal const uint WorkgroupSize = 25u;
    internal const uint WorkgroupId = 26u;
    internal const uint LocalInvocationId = 27u;
    internal const uint GlobalInvocationId = 28u;
    internal const uint LocalInvocationIndex = 29u;
    internal const uint SubgroupSize = 36u;
    internal const uint SubgroupMaxSize = 37u;
    internal const uint NumSubgroups = 38u;
    internal const uint SubgroupId = 40u;
    internal const uint SubgroupLocalInvocationId = 41u;
    internal const uint VertexIndex = 42u;
    internal const uint InstanceIndex = 43u;
    internal const uint BaseVertex = 4424u;
    internal const uint BaseInstance = 4425u;
    internal const uint DrawIndex = 4426u;
    internal const uint ViewIndex = 4440u;
}

internal static class SpirVDecoration
{
    internal const uint RelaxedPrecision = 0u;
    internal const uint SpecId = 1u;
    internal const uint Block = 2u;
    internal const uint BufferBlock = 3u;
    internal const uint RowMajor = 4u;
    internal const uint ColMajor = 5u;
    internal const uint ArrayStride = 6u;
    internal const uint MatrixStride = 7u;
    internal const uint BuiltIn = 11u;
    internal const uint NoPerspective = 13u;
    internal const uint Flat = 14u;
    internal const uint Patch = 15u;
    internal const uint Centroid = 16u;
    internal const uint Sample = 17u;
    internal const uint Invariant = 18u;
    internal const uint Coherent = 23u;
    internal const uint NonWritable = 24u;
    internal const uint NonReadable = 25u;
    internal const uint Uniform = 26u;
    internal const uint Stream = 29u;
    internal const uint Location = 30u;
    internal const uint Component = 31u;
    internal const uint Index = 32u;
    internal const uint Binding = 33u;
    internal const uint DescriptorSet = 34u;
    internal const uint Offset = 35u;
    internal const uint NoContraction = 42u;
    internal const uint InputAttachmentIndex = 43u;
    internal const uint NonUniform = 5300u;
}

internal static class SpirVExecutionModel
{
    internal const uint Vertex = 0u;
    internal const uint TessellationControl = 1u;
    internal const uint TessellationEvaluation = 2u;
    internal const uint Geometry = 3u;
    internal const uint Fragment = 4u;
    internal const uint GLCompute = 5u;
    internal const uint Kernel = 6u;
}

internal static class SpirVExecutionMode
{
    internal const uint Invocations = 0u;
    internal const uint SpacingEqual = 1u;
    internal const uint SpacingFractionalEven = 2u;
    internal const uint SpacingFractionalOdd = 3u;
    internal const uint VertexOrderCw = 4u;
    internal const uint VertexOrderCcw = 5u;
    internal const uint PixelCenterInteger = 6u;
    internal const uint OriginUpperLeft = 7u;
    internal const uint OriginLowerLeft = 8u;
    internal const uint EarlyFragmentTests = 9u;
    internal const uint PointMode = 10u;
    internal const uint Xfb = 11u;
    internal const uint DepthReplacing = 12u;
    internal const uint DepthGreater = 14u;
    internal const uint DepthLess = 15u;
    internal const uint DepthUnchanged = 16u;
    internal const uint LocalSize = 17u;
    internal const uint LocalSizeHint = 18u;
    internal const uint InputPoints = 19u;
    internal const uint InputLines = 20u;
    internal const uint InputLinesAdjacency = 21u;
    internal const uint Triangles = 22u;
    internal const uint InputTrianglesAdjacency = 23u;
    internal const uint Quads = 24u;
    internal const uint Isolines = 25u;
    internal const uint OutputVertices = 26u;
    internal const uint OutputPoints = 27u;
    internal const uint OutputLineStrip = 28u;
    internal const uint OutputTriangleStrip = 29u;
    internal const uint ContractionOff = 31u;
    internal const uint LocalSizeId = 38u;
}

internal static class SpirVAddressingModel
{
    internal const uint Logical = 0u;
    internal const uint Physical32 = 1u;
    internal const uint Physical64 = 2u;
}

internal static class SpirVMemoryModel
{
    internal const uint Simple = 0u;
    internal const uint Glsl450 = 1u;
    internal const uint OpenCL = 2u;
}

internal static class SpirVScope
{
    internal const uint CrossDevice = 0u;
    internal const uint Device = 1u;
    internal const uint Workgroup = 2u;
    internal const uint Subgroup = 3u;
    internal const uint Invocation = 4u;
}

internal static class SpirVMemorySemantics
{
    internal const uint None = 0x0u;
    internal const uint Relaxed = 0x0u;
    internal const uint Acquire = 0x2u;
    internal const uint Release = 0x4u;
    internal const uint AcquireRelease = 0x8u;
    internal const uint SequentiallyConsistent = 0x10u;
    internal const uint UniformMemory = 0x40u;
    internal const uint SubgroupMemory = 0x80u;
    internal const uint WorkgroupMemory = 0x100u;
    internal const uint CrossWorkgroupMemory = 0x200u;
    internal const uint AtomicCounterMemory = 0x400u;
    internal const uint ImageMemory = 0x800u;
}

internal static class SpirVImageOperands
{
    internal const uint None = 0x0u;
    internal const uint Bias = 0x1u;
    internal const uint Lod = 0x2u;
    internal const uint Grad = 0x4u;
    internal const uint ConstOffset = 0x8u;
    internal const uint Offset = 0x10u;
    internal const uint ConstOffsets = 0x20u;
    internal const uint Sample = 0x40u;
    internal const uint MinLod = 0x80u;
}

internal static class SpirVDim
{
    internal const uint Dim1D = 0u;
    internal const uint Dim2D = 1u;
    internal const uint Dim3D = 2u;
    internal const uint Cube = 3u;
    internal const uint Rect = 4u;
    internal const uint Buffer = 5u;
    internal const uint SubpassData = 6u;
}

internal static class SpirVImageFormat
{
    internal const uint Unknown = 0u;
    internal const uint Rgba32f = 1u;
    internal const uint Rgba16f = 2u;
    internal const uint R32f = 3u;
    internal const uint Rgba8 = 4u;
    internal const uint Rgba32i = 21u;
    internal const uint R32i = 24u;
    internal const uint Rgba32ui = 30u;
    internal const uint R32ui = 33u;
}

internal static class SpirVGroupOperation
{
    internal const uint Reduce = 0u;
    internal const uint InclusiveScan = 1u;
    internal const uint ExclusiveScan = 2u;
}

internal static class SpirVFunctionControl
{
    internal const uint None = 0u;
    internal const uint Inline = 1u;
    internal const uint DontInline = 2u;
    internal const uint Pure = 4u;
    internal const uint Const = 8u;
}

internal static class SpirVSelectionControl
{
    internal const uint None = 0u;
    internal const uint Flatten = 1u;
    internal const uint DontFlatten = 2u;
}

internal static class SpirVLoopControl
{
    internal const uint None = 0u;
    internal const uint Unroll = 1u;
    internal const uint DontUnroll = 2u;
}

internal static class SpirVGlslStd450Op
{
    internal const uint Round = 1u;
    internal const uint RoundEven = 2u;
    internal const uint Trunc = 3u;
    internal const uint FAbs = 4u;
    internal const uint SAbs = 5u;
    internal const uint FSign = 6u;
    internal const uint SSign = 7u;
    internal const uint Floor = 8u;
    internal const uint Ceil = 9u;
    internal const uint Fract = 10u;
    internal const uint Radians = 11u;
    internal const uint Degrees = 12u;
    internal const uint Sin = 13u;
    internal const uint Cos = 14u;
    internal const uint Tan = 15u;
    internal const uint Asin = 16u;
    internal const uint Acos = 17u;
    internal const uint Atan = 18u;
    internal const uint Sinh = 19u;
    internal const uint Cosh = 20u;
    internal const uint Tanh = 21u;
    internal const uint Atan2 = 25u;
    internal const uint Pow = 26u;
    internal const uint Exp = 27u;
    internal const uint Log = 28u;
    internal const uint Exp2 = 29u;
    internal const uint Log2 = 30u;
    internal const uint Sqrt = 31u;
    internal const uint InverseSqrt = 32u;
    internal const uint FMin = 37u;
    internal const uint UMin = 38u;
    internal const uint SMin = 39u;
    internal const uint FMax = 40u;
    internal const uint UMax = 41u;
    internal const uint SMax = 42u;
    internal const uint FClamp = 43u;
    internal const uint UClamp = 44u;
    internal const uint SClamp = 45u;
    internal const uint FMix = 46u;
    internal const uint Step = 48u;
    internal const uint SmoothStep = 49u;
    internal const uint Fma = 50u;
    internal const uint PackSnorm4x8 = 54u;
    internal const uint PackUnorm4x8 = 55u;
    internal const uint PackSnorm2x16 = 56u;
    internal const uint PackUnorm2x16 = 57u;
    internal const uint PackHalf2x16 = 58u;
    internal const uint UnpackSnorm2x16 = 60u;
    internal const uint UnpackUnorm2x16 = 61u;
    internal const uint UnpackHalf2x16 = 62u;
    internal const uint UnpackSnorm4x8 = 63u;
    internal const uint UnpackUnorm4x8 = 64u;
    internal const uint Length = 66u;
    internal const uint Distance = 67u;
    internal const uint Cross = 68u;
    internal const uint Normalize = 69u;
    internal const uint FaceForward = 70u;
    internal const uint Reflect = 71u;
    internal const uint Refract = 72u;
    internal const uint FindILsb = 73u;
    internal const uint FindSMsb = 74u;
    internal const uint FindUMsb = 75u;
    internal const uint InterpolateAtCentroid = 76u;
    internal const uint InterpolateAtSample = 77u;
    internal const uint InterpolateAtOffset = 78u;
}

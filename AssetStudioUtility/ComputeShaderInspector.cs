#nullable enable
using System;
using System.Buffers.Binary;
using System.Collections;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using Smolv;

namespace AssetStudio
{
    public enum ComputeShaderBytecodeFormat
    {
        Unknown = 0,
        Empty = 1,
        Dxbc = 2,
        Dxil = 3,
        SpirV = 4,
        SmolV = 5,
        Glsl = 6,
        MetalMsl = 7,
        MetalLib = 8,
        WgslGwcs = 9,
        Wgsl = 10
    }

    public enum ComputeShaderParamType
    {
        Float = 0,
        Int = 1,
        Bool = 2,
        Half = 3,
        Short = 4,
        UInt = 5
    }

    public enum ComputeShaderResourceKind
    {
        Unknown = 0,
        ConstantBuffer = 1,
        Texture = 2,
        Sampler = 3,
        StructuredBuffer = 4,
        RWStructuredBuffer = 5,
        AppendStructuredBuffer = 6,
        ConsumeStructuredBuffer = 7,
        CounterStructuredBuffer = 8,
        ByteAddressBuffer = 9,
        RWByteAddressBuffer = 10,
        RWTexture = 11,
        IndirectArgumentsBuffer = 12,
        Buffer = 13,
        RWBuffer = 14,
        RayTracingAccelerationStructure = 15
    }

    public enum ComputeShaderDiagnosticSeverity
    {
        Info = 0,
        Warning = 1,
        Error = 2
    }

    public sealed record ComputeShaderDiagnostic(
        ComputeShaderDiagnosticSeverity Severity,
        string Code,
        string Message,
        long? StreamOffset = null);

    public readonly record struct ComputeShaderDecodedBindPoint(
        int RawBindPoint,
        int Slot,
        int SecondarySlot,
        int DescriptorSet,
        uint BindingFlags,
        bool IsBitPacked);

    public sealed record ComputeShaderParamReport(
        string Name,
        ComputeShaderParamType Type,
        int RawType,
        uint Offset,
        uint ArraySize,
        uint RowCount,
        uint ColCount);

    public sealed record ComputeShaderConstantBufferReport(
        int VariantBufferIndex,
        string Name,
        int ByteSize,
        IReadOnlyList<ComputeShaderParamReport> Params);

    public sealed record ComputeShaderResourceReport(
        string Name,
        string GeneratedName,
        int RawBindPoint,
        ComputeShaderDecodedBindPoint DecodedBindPoint,
        int SecondaryBindPoint,
        int CounterOffset,
        int TextureDimension,
        int ResourceType,
        ComputeShaderResourceKind InferredKind,
        int ConstantBufferVariantIndex = -1,
        ComputeShaderConstantBufferReport? ConstantBufferLayout = null,
        int CounterSlot = -1,
        string? StorageFormat = null)
    {
        public int Slot => DecodedBindPoint.Slot;
        public uint BindingEncodedData { get; init; }
        public uint BindingExtraData { get; init; }
        public uint SamplerBindingEncodedData { get; init; }
        public uint SamplerBindingExtraData { get; init; }
    }

    public sealed record ComputeShaderBuiltinSamplerReport(
        uint RawSamplerState,
        int RawBindPoint,
        ComputeShaderDecodedBindPoint DecodedBindPoint,
        int FilterMode,
        int WrapU,
        int WrapV,
        int WrapW,
        int CompareMode,
        string HlslSamplerName)
    {
        public int Slot => DecodedBindPoint.Slot;
        public bool IsComparison => CompareMode != 0;
        public uint BindingEncodedData { get; init; }
        public uint BindingExtraData { get; init; }
    }

    public sealed record ComputeShaderGwcsFormatEntry(
        uint EncodedBindPoint,
        int BindingSlot,
        uint WgslOffset,
        string FormatName);

    public sealed record ComputeShaderReflectedResource(
        string Name,
        ComputeShaderResourceKind Kind,
        int BindPoint,
        int BindCount,
        int DescriptorSet,
        uint ByteStride,
        string? Format = null);

    public sealed record ComputeShaderBytecodeReflection(
        ComputeShaderBytecodeFormat Format,
        uint? ReflectedThreadsX,
        uint? ReflectedThreadsY,
        uint? ReflectedThreadsZ,
        string? EntryPoint,
        string? SourcePathComment,
        string? ShaderModel,
        IReadOnlyList<ComputeShaderReflectedResource> Resources,
        IReadOnlyList<int> CounterUavSlots,
        IReadOnlyList<ComputeShaderGwcsFormatEntry> WebGpuStorageFormats,
        IReadOnlyList<string> ContainerChunks)
    {
        public static ComputeShaderBytecodeReflection Empty { get; } = new(
            ComputeShaderBytecodeFormat.Empty,
            null, null, null,
            null, null, null,
            Array.Empty<ComputeShaderReflectedResource>(),
            Array.Empty<int>(),
            Array.Empty<ComputeShaderGwcsFormatEntry>(),
            Array.Empty<string>());
    }

    public sealed record ComputeShaderVariantAlias(
        string KeywordKey,
        IReadOnlyList<string> Keywords,
        uint UniqueVariantIndex);

    public sealed record ComputeShaderKernelVariantReport(
        string KernelName,
        int UniqueVariantIndex,
        ComputeShaderRenderer TargetRenderer,
        string CacheKey,
        IReadOnlyList<string> Keywords,
        IReadOnlyList<string> KeywordAliases,
        uint ThreadGroupSizeX,
        uint ThreadGroupSizeY,
        uint ThreadGroupSizeZ,
        long Requirements,
        ComputeShaderBytecodeFormat BytecodeFormat,
        int BytecodeSize,
        ReadOnlyMemory<byte> RawCode,
        IReadOnlyList<uint> ConstantBufferVariantIndices,
        IReadOnlyList<ComputeShaderResourceReport> ConstantBuffers,
        IReadOnlyList<ComputeShaderResourceReport> Textures,
        IReadOnlyList<ComputeShaderBuiltinSamplerReport> BuiltinSamplers,
        IReadOnlyList<ComputeShaderResourceReport> InBuffers,
        IReadOnlyList<ComputeShaderResourceReport> OutBuffers,
        IReadOnlyList<ComputeShaderResourceReport> CounterResources,
        IReadOnlyList<ComputeShaderResourceReport> IndirectArgumentBuffers,
        ComputeShaderBytecodeReflection BytecodeReflection,
        IReadOnlyList<ComputeShaderDiagnostic> Diagnostics);

    public sealed record ComputeShaderKernelParentReport(
        string Name,
        IReadOnlyList<string> GlobalKeywords,
        IReadOnlyList<string> LocalKeywords,
        IReadOnlyList<string> DynamicKeywords,
        IReadOnlyList<string> ValidKeywords,
        IReadOnlyList<string> InvalidKeywords,
        IReadOnlyList<ComputeShaderVariantAlias> VariantAliases,
        IReadOnlyList<ComputeShaderKernelVariantReport> UniqueVariants);

    public sealed record ComputeShaderVariantReport(
        ComputeShaderRenderer TargetRenderer,
        int RawTargetRenderer,
        ShaderCompilerPlatform MappedPlatform,
        int TargetLevel,
        bool ResourcesResolved,
        IReadOnlyList<ComputeShaderConstantBufferReport> ConstantBuffers,
        IReadOnlyList<ComputeShaderKernelParentReport> KernelParents);

    public sealed record ComputeShaderInspectionReport(
        bool Success,
        string Name,
        int[] UnityVersion,
        int[] EffectiveUnityVersion,
        bool ParsedWithTypeTreeFallback,
        long BytesConsumed,
        long TotalPayloadBytes,
        long TrailingBytes,
        IReadOnlyList<ComputeShaderVariantReport> Variants,
        IReadOnlyList<ComputeShaderDiagnostic> Diagnostics)
    {
        public bool IsIncludeOnly => Success && Variants.Count == 0;
        public int TotalKernelParentCount => Variants.Sum(static v => v.KernelParents.Count);
        public int TotalUniqueVariantCount => Variants.Sum(static v => v.KernelParents.Sum(static p => p.UniqueVariants.Count));
        public string? AssetGuid { get; init; }
        public long? AssetLocalIdentifierInFile { get; init; }
    }

    public sealed record ComputeShaderDisassemblyResult(
        bool Success,
        ComputeShaderBytecodeFormat Format,
        string Text,
        string? Diagnostic = null);

    public static class ComputeShaderInspector
    {
        private const uint SpirVMagic = 0x07230203u;
        private const uint SmolvMagic = 0x534D4F4Cu;
        private const uint MetalHeaderFourCc = 0xF00DCAFEu;
        private const uint MetalLibMagic = 0x424C544Du;
        private const uint LlvmBitcodeMagic = 0xDEC04342u;
        private const uint LlvmBitcodeWrapperMagic = 0x0B17C0DEu;
        private const int GwcsHeaderBytes = 6;
        private const int GwcsExtendedHeaderBytes = 16;
        private const int GwcsEntryBytes = 40;

        private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: false);

        private static readonly Regex WgslWorkgroupSizeRegex = new(
            @"@workgroup_size\s*\(\s*(\d+)u?(?:\s*,\s*(\d+)u?)?(?:\s*,\s*(\d+)u?)?\s*\)",
            RegexOptions.Compiled | RegexOptions.CultureInvariant);

        private static readonly Regex WgslComputeEntryRegex = new(
            @"((?:@[A-Za-z_][A-Za-z0-9_]*(?:\s*\([^)]*\))?\s*)+)fn\s+([A-Za-z_][A-Za-z0-9_]*)\s*\(",
            RegexOptions.Compiled | RegexOptions.CultureInvariant);

        private static readonly Regex WgslVarBindingRegex = new(
            @"((?:@[A-Za-z_][A-Za-z0-9_]*(?:\s*\([^)]*\))?\s*)+)var(?:\s*<([^>]+)>)?\s+([A-Za-z_][A-Za-z0-9_]*)\s*:\s*([^;=]+)",
            RegexOptions.Compiled | RegexOptions.CultureInvariant);

        private static readonly Regex WgslGroupAttrRegex = new(
            @"@group\s*\(\s*(\d+)\s*\)",
            RegexOptions.Compiled | RegexOptions.CultureInvariant);

        private static readonly Regex WgslBindingAttrRegex = new(
            @"@binding\s*\(\s*(\d+)\s*\)",
            RegexOptions.Compiled | RegexOptions.CultureInvariant);

        private static readonly Regex GlslLocalSizeRegex = new(
            @"layout\s*\([^)]*local_size_x\s*=\s*(\d+)(?:[^)]*local_size_y\s*=\s*(\d+))?(?:[^)]*local_size_z\s*=\s*(\d+))?",
            RegexOptions.Compiled | RegexOptions.CultureInvariant);

        private static readonly Regex GlslVersionRegex = new(
            @"^\s*#version\s+([^\r\n]+)",
            RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.Multiline);

        private static readonly Regex GlslAtomicCounterRegex = new(
            @"(?:layout\s*\(([^)]*)\)\s*)?(?:uniform\s+)?atomic_uint\s+([A-Za-z_][A-Za-z0-9_]*)",
            RegexOptions.Compiled | RegexOptions.CultureInvariant);

        private static readonly Regex GlslBindingNumberRegex = new(
            @"\bbinding\s*=\s*(\d+)\b",
            RegexOptions.Compiled | RegexOptions.CultureInvariant);

        private static readonly Regex GlslBufferRegex = new(
            @"layout\s*\([^)]*binding\s*=\s*(\d+)[^)]*\)\s*(readonly\s+|writeonly\s+)?buffer\s+([A-Za-z_][A-Za-z0-9_]*)",
            RegexOptions.Compiled | RegexOptions.CultureInvariant);

        private static readonly Regex GlslImageRegex = new(
            @"layout\s*\([^)]*binding\s*=\s*(\d+)[^)]*\)\s*(?:readonly\s+|writeonly\s+|coherent\s+|restrict\s+|volatile\s+)*uniform\s+[iu]?image(?:1D|2D|3D|Cube|2DArray|Buffer)\s+([A-Za-z_][A-Za-z0-9_]*)",
            RegexOptions.Compiled | RegexOptions.CultureInvariant);

        private static readonly Regex MetalNumThreadsRegex = new(
            @"numthreads\s*\(\s*(\d+)\s*,\s*(\d+)\s*,\s*(\d+)\s*\)",
            RegexOptions.Compiled | RegexOptions.CultureInvariant);

        private static readonly Regex MetalKernelEntryRegex = new(
            @"\bkernel\s+void\s+([A-Za-z_][A-Za-z0-9_]*)\s*\(",
            RegexOptions.Compiled | RegexOptions.CultureInvariant);

        private enum ResourceBinaryLayout
        {
            NameAndBindPointOnly = 0,        // 5.0
            SecondaryBindPoint = 1,          // 5.1 - 5.2
            CounterStruct = 2,               // 5.3 - 2017.4
            NameGeneratedBindPointOnly = 3,  // 2018.1
            SamplerAndDimension = 4,         // 2018.2 - 6000.2
            SamplerDimensionAndResType = 5,  // 6000.3 - 6000.5
            Binding8DimensionAndResType = 6, // 6000.7 (format 26: 8-byte Binding)
            Binding12AndDimension = 7        // 7000.0 (format 28: 12-byte Binding, no resType)
        }

        private readonly record struct VersionSchema(
            ResourceBinaryLayout ResourceLayout,
            bool HasBuiltinSamplers,
            int BuiltinSamplerBindingBytes,
            bool HasThreadGroupSize,
            bool HasResourcesResolved,
            bool IsKernelParentModel,
            bool HasCacheKeyOnKernel,
            bool HasCbVariantIndices,
            bool HasRequirements,
            bool HasVariantIndicesMap,
            bool HasAssetGuidTrailer);

        private sealed class HeaderNameReader : NamedObject
        {
            public HeaderNameReader(ObjectReader reader) : base(reader)
            {
            }
        }

        private sealed class ComputeShaderFormatException : IOException
        {
            public long FieldOffset { get; }

            public ComputeShaderFormatException(long fieldOffset, string message) : base(message)
            {
                FieldOffset = fieldOffset;
            }
        }

        public static ComputeShaderInspectionReport TryInspect(Object asset)
        {
            if (asset == null)
            {
                return BuildErrorReport(
                    string.Empty,
                    Array.Empty<int>(),
                    Array.Empty<int>(),
                    0L,
                    "ComputeShaderInvalidAsset",
                    "Asset reference is null.",
                    streamOffset: 0L);
            }

            if (asset.type != ClassIDType.ComputeShader)
            {
                return BuildErrorReport(
                    asset is NamedObject named ? named.m_Name ?? string.Empty : string.Empty,
                    asset.version ?? Array.Empty<int>(),
                    NormalizeUnityVersion(asset.version, asset.assetsFile?.IsTuanjie == true, asset.assetsFile?.unityVersion),
                    0L,
                    "ComputeShaderInvalidAsset",
                    $"Expected ClassIDType.ComputeShader, got {asset.type}.",
                    streamOffset: 0L);
            }

            int[] rawVersion = asset.version ?? Array.Empty<int>();
            int[] effectiveVersion = asset is ComputeShader typedCs
                ? typedCs.GetEffectiveUnityVersion()
                : NormalizeUnityVersion(rawVersion, asset.assetsFile?.IsTuanjie == true, asset.assetsFile?.unityVersion);

            string assetName;
            byte[] payload;
            EndianType endian;

            try
            {
                if (asset is ComputeShader cs)
                {
                    assetName = cs.m_Name ?? string.Empty;
                    endian = cs.assetsFile?.reader?.Endian ?? EndianType.LittleEndian;
                    payload = cs.ReadVariantsPayload();
                }
                else
                {
                    var file = asset.assetsFile;
                    if (file?.reader == null || !file.ObjectInfoDic.TryGetValue(asset.m_PathID, out var info))
                    {
                        return BuildErrorReport(
                            string.Empty,
                            rawVersion,
                            effectiveVersion,
                            0L,
                            "ComputeShaderReaderUnavailable",
                            "Backing SerializedFile reader or object metadata is unavailable.",
                            streamOffset: 0L);
                    }

                    endian = file.reader.Endian;
                    using var stream = file.reader.Clone();
                    var objReader = new ObjectReader(stream, file, info);
                    var header = new HeaderNameReader(objReader);
                    assetName = header.m_Name ?? string.Empty;
                    long remaining = Math.Max(0L, (objReader.byteStart + objReader.byteSize) - objReader.Position);
                    payload = remaining > 0 ? objReader.ReadBytes(checked((int)remaining)) : Array.Empty<byte>();
                }
            }
            catch (Exception ex)
            {
                return BuildErrorReport(
                    asset is NamedObject n ? n.m_Name ?? string.Empty : string.Empty,
                    rawVersion,
                    effectiveVersion,
                    0L,
                    "ComputeShaderReadFailed",
                    $"Failed to read serialized ComputeShader payload: {ex.Message}",
                    streamOffset: 0L);
            }

            SerializedFileFormatVersion? formatVersion = asset.assetsFile?.header?.m_Version;
            var report = InspectMemoryCore(payload, rawVersion, effectiveVersion, assetName, endian, formatVersion);
            if (!report.Success || report.TrailingBytes > 4)
            {
                if (asset.serializedType?.m_Type != null)
                {
                    if (TryInspectFromTypeTree(asset, assetName, rawVersion, effectiveVersion, payload.LongLength, out var typeTreeReport, out var fallbackError))
                    {
                        return typeTreeReport;
                    }
                    if (fallbackError != null)
                    {
                        var merged = report.Diagnostics.Concat([fallbackError]).ToArray();
                        return report with { Diagnostics = merged };
                    }
                }
            }

            return report;
        }

        public static ComputeShaderInspectionReport InspectBytes(
            ReadOnlySpan<byte> serializedVariantsPayload,
            int[] unityVersion,
            string? name = null,
            EndianType endian = EndianType.LittleEndian)
        {
            byte[] buffer = serializedVariantsPayload.IsEmpty ? Array.Empty<byte>() : serializedVariantsPayload.ToArray();
            return InspectMemory(buffer, unityVersion, name, endian);
        }

        public static ComputeShaderInspectionReport InspectMemory(
            ReadOnlyMemory<byte> serializedVariantsPayload,
            int[] unityVersion,
            string? name = null,
            EndianType endian = EndianType.LittleEndian)
        {
            int[] rawVersion = unityVersion ?? Array.Empty<int>();
            int[] effectiveVersion = NormalizeUnityVersion(rawVersion, isTuanjie: false, rawUnityVersion: null);
            return InspectMemoryCore(serializedVariantsPayload, rawVersion, effectiveVersion, name ?? string.Empty, endian);
        }

        public static ComputeShaderDisassemblyResult DisassembleKernel(
            ComputeShaderKernelVariantReport kernel,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(kernel);
            cancellationToken.ThrowIfCancellationRequested();

            var raw = kernel.RawCode.Span;
            if (raw.IsEmpty || kernel.BytecodeFormat == ComputeShaderBytecodeFormat.Empty)
            {
                return new ComputeShaderDisassemblyResult(
                    Success: false,
                    ComputeShaderBytecodeFormat.Empty,
                    "// Kernel contains no compiled bytecode (stripped or empty).",
                    "Kernel contains no compiled bytecode.");
            }

            switch (kernel.BytecodeFormat)
            {
                case ComputeShaderBytecodeFormat.Dxbc:
                {
                    if (DxbcDisassembler.TryDisassemble(raw, out var asm, out var err))
                    {
                        return new ComputeShaderDisassemblyResult(true, ComputeShaderBytecodeFormat.Dxbc, NormalizeLineEndings(asm));
                    }
                    return new ComputeShaderDisassemblyResult(
                        false,
                        ComputeShaderBytecodeFormat.Dxbc,
                        $"// DXBC disassembly unavailable: {err}",
                        err);
                }

                case ComputeShaderBytecodeFormat.Dxil:
                {
                    var sb = new StringBuilder();
                    sb.Append("// DXIL Compute Shader Container (").Append(raw.Length.ToString(CultureInfo.InvariantCulture)).AppendLine(" bytes)");
                    if (!string.IsNullOrEmpty(kernel.BytecodeReflection.ShaderModel))
                    {
                        sb.Append("// Shader Model: ").AppendLine(kernel.BytecodeReflection.ShaderModel);
                    }
                    if (kernel.BytecodeReflection.ContainerChunks.Count > 0)
                    {
                        sb.Append("// Container Chunks: ").AppendLine(string.Join(", ", kernel.BytecodeReflection.ContainerChunks));
                    }
                    sb.AppendLine("// Full DXIL bitcode disassembly requires Microsoft DXC (dxcompiler.dll / dxil.dll).");
                    return new ComputeShaderDisassemblyResult(
                        false,
                        ComputeShaderBytecodeFormat.Dxil,
                        sb.ToString(),
                        "DXIL bitcode disassembly requires DXC; container metadata and chunk layout extracted.");
                }

                case ComputeShaderBytecodeFormat.SpirV:
                case ComputeShaderBytecodeFormat.SmolV:
                {
                    return DisassembleSpirVOrSmolV(raw, kernel.BytecodeFormat, cancellationToken);
                }

                case ComputeShaderBytecodeFormat.WgslGwcs:
                {
                    if (TryExtractGwcsWgsl(raw, out var entries, out var wgsl))
                    {
                        var sb = new StringBuilder(wgsl.Length + entries.Count * 64 + 64);
                        if (entries.Count > 0)
                        {
                            sb.AppendLine("// WebGPU GWCS Storage Texture Format Table:");
                            for (int i = 0; i < entries.Count; i++)
                            {
                                var e = entries[i];
                                sb.Append("//   binding=").Append(e.BindingSlot.ToString(CultureInfo.InvariantCulture))
                                  .Append(" raw=0x").Append(e.EncodedBindPoint.ToString("X8", CultureInfo.InvariantCulture))
                                  .Append(" offset=").Append(e.WgslOffset.ToString(CultureInfo.InvariantCulture))
                                  .Append(" format=").AppendLine(e.FormatName);
                            }
                        }
                        sb.Append(NormalizeLineEndings(wgsl));
                        return new ComputeShaderDisassemblyResult(true, ComputeShaderBytecodeFormat.WgslGwcs, sb.ToString());
                    }
                    return new ComputeShaderDisassemblyResult(
                        false,
                        ComputeShaderBytecodeFormat.WgslGwcs,
                        "// Invalid GWCS WebGPU compute shader container.",
                        "Failed to parse GWCS container header.");
                }

                case ComputeShaderBytecodeFormat.Wgsl:
                {
                    string text = NormalizeLineEndings(Utf8NoBom.GetString(raw).TrimEnd('\0'));
                    return new ComputeShaderDisassemblyResult(true, ComputeShaderBytecodeFormat.Wgsl, text);
                }

                case ComputeShaderBytecodeFormat.Glsl:
                {
                    string text = NormalizeLineEndings(Utf8NoBom.GetString(raw).TrimEnd('\0'));
                    return new ComputeShaderDisassemblyResult(true, ComputeShaderBytecodeFormat.Glsl, text);
                }

                case ComputeShaderBytecodeFormat.MetalMsl:
                {
                    string text = NormalizeLineEndings(ExtractMetalSourceText(raw));
                    return new ComputeShaderDisassemblyResult(true, ComputeShaderBytecodeFormat.MetalMsl, text);
                }

                case ComputeShaderBytecodeFormat.MetalLib:
                {
                    return new ComputeShaderDisassemblyResult(
                        false,
                        ComputeShaderBytecodeFormat.MetalLib,
                        $"// Binary MetalLib / LLVM AIR compute payload ({raw.Length.ToString(CultureInfo.InvariantCulture)} bytes).\n// Disassembly of precompiled Metal AIR requires Apple Metal developer tools.",
                        "Binary MetalLib/AIR bytecode cannot be disassembled directly.");
                }

                default:
                {
                    string sig = raw.Length >= 4
                        ? $"0x{BinaryPrimitives.ReadUInt32LittleEndian(raw):X8}"
                        : $"{raw.Length} bytes";
                    return new ComputeShaderDisassemblyResult(
                        false,
                        ComputeShaderBytecodeFormat.Unknown,
                        $"// Unsupported or unrecognized compute bytecode format ({sig}, {raw.Length.ToString(CultureInfo.InvariantCulture)} bytes).",
                        $"Unsupported compute bytecode signature ({sig}).");
                }
            }
        }

        public static int[] NormalizeUnityVersion(int[]? unityVersion, bool isTuanjie = false, string? rawUnityVersion = null)
        {
            if (unityVersion == null || unityVersion.Length == 0)
            {
                return Array.Empty<int>();
            }

            if (unityVersion is [1, ..])
            {
                if (!string.IsNullOrEmpty(rawUnityVersion))
                {
                    return TuanjieDetector.MapToUnityBaseVersion(rawUnityVersion, unityVersion);
                }
                if (isTuanjie)
                {
                    return TuanjieDetector.MapToUnityBaseVersion(string.Empty, unityVersion);
                }
                return [2022, 3, 0, 1];
            }

            return unityVersion;
        }

        public static ComputeShaderDecodedBindPoint DecodeBindPoint(ComputeShaderRenderer renderer, int rawBindPoint)
        {
            if (rawBindPoint == -1)
            {
                return new ComputeShaderDecodedBindPoint(-1, -1, -1, 0, 0u, false);
            }

            uint u = unchecked((uint)rawBindPoint);
            bool bitPacked = rawBindPoint < 0 || u >= 0x10000u;

            switch (renderer)
            {
                case ComputeShaderRenderer.Direct3D11:
                case ComputeShaderRenderer.Direct3D12:
                {
                    if (!bitPacked)
                    {
                        return new ComputeShaderDecodedBindPoint(rawBindPoint, rawBindPoint, -1, 0, 0u, false);
                    }
                    int low = (int)(u & 0xFFFFu);
                    ushort high = (ushort)(u >> 16);
                    int secondary = high == 0xFFFF ? -1 : high;
                    return new ComputeShaderDecodedBindPoint(rawBindPoint, low, secondary, 0, high, true);
                }

                case ComputeShaderRenderer.Vulkan:
                {
                    if (!bitPacked)
                    {
                        return new ComputeShaderDecodedBindPoint(rawBindPoint, rawBindPoint, -1, 0, 0u, false);
                    }
                    int slot = (int)(u & 0xFFFFu);
                    int descriptorSet = rawBindPoint >= 0
                        ? (int)((u >> 16) & 0xFFu)
                        : (int)((u >> 16) & 0x1Fu);
                    uint flags = u >> 16;
                    return new ComputeShaderDecodedBindPoint(rawBindPoint, slot, -1, descriptorSet, flags, true);
                }

                case ComputeShaderRenderer.WebGpu:
                {
                    if (!bitPacked)
                    {
                        return new ComputeShaderDecodedBindPoint(rawBindPoint, rawBindPoint, -1, 0, 0u, false);
                    }
                    int slot = (int)(u & 0xFFFFu);
                    int group = rawBindPoint >= 0
                        ? (int)((u >> 16) & 0xFFu)
                        : (int)((u >> 16) & 0x1Fu);
                    uint flags = u >> 16;
                    return new ComputeShaderDecodedBindPoint(rawBindPoint, slot, -1, group, flags, true);
                }

                default:
                {
                    if (!bitPacked)
                    {
                        return new ComputeShaderDecodedBindPoint(rawBindPoint, rawBindPoint, -1, 0, 0u, false);
                    }
                    int slot = (int)(u & 0xFFFFu);
                    uint flags = u >> 16;
                    return new ComputeShaderDecodedBindPoint(rawBindPoint, slot, -1, 0, flags, true);
                }
            }
        }

        public static bool TryMapRendererToPlatform(ComputeShaderRenderer renderer, out ShaderCompilerPlatform platform)
        {
            switch (renderer)
            {
                case ComputeShaderRenderer.OpenGL:
                    platform = ShaderCompilerPlatform.GL;
                    return true;
                case ComputeShaderRenderer.Direct3D9:
                    platform = ShaderCompilerPlatform.D3D9;
                    return true;
                case ComputeShaderRenderer.Direct3D11:
                    platform = ShaderCompilerPlatform.D3D11;
                    return true;
                case ComputeShaderRenderer.OpenGLES20:
                    platform = ShaderCompilerPlatform.GLES20;
                    return true;
                case ComputeShaderRenderer.OpenGLES30:
                    platform = ShaderCompilerPlatform.GLES3Plus;
                    return true;
                case ComputeShaderRenderer.PlayStation4:
                    platform = ShaderCompilerPlatform.PS4;
                    return true;
                case ComputeShaderRenderer.XboxOne:
                    platform = ShaderCompilerPlatform.XboxOne;
                    return true;
                case ComputeShaderRenderer.Metal:
                    platform = ShaderCompilerPlatform.Metal;
                    return true;
                case ComputeShaderRenderer.OpenGLCore:
                    platform = ShaderCompilerPlatform.OpenGLCore;
                    return true;
                case ComputeShaderRenderer.Direct3D12:
                    platform = ShaderCompilerPlatform.D3D12;
                    return true;
                case ComputeShaderRenderer.Vulkan:
                    platform = ShaderCompilerPlatform.Vulkan;
                    return true;
                case ComputeShaderRenderer.Switch:
                    platform = ShaderCompilerPlatform.Switch;
                    return true;
                case ComputeShaderRenderer.XboxOneD3D12:
                    platform = ShaderCompilerPlatform.XboxOneD3D12;
                    return true;
                case ComputeShaderRenderer.GameCoreXboxOne:
                    platform = ShaderCompilerPlatform.GameCoreXboxOne;
                    return true;
                case ComputeShaderRenderer.GameCoreScarlett:
                    platform = ShaderCompilerPlatform.GameCoreScarlett;
                    return true;
                case ComputeShaderRenderer.PlayStation5:
                    platform = ShaderCompilerPlatform.PS5;
                    return true;
                case ComputeShaderRenderer.PlayStation5Nggc:
                    platform = ShaderCompilerPlatform.PS5NGGC;
                    return true;
                case ComputeShaderRenderer.WebGpu:
                    platform = ShaderCompilerPlatform.WebGPU;
                    return true;
                default:
                    platform = ShaderCompilerPlatform.None;
                    return false;
            }
        }

        public static string GetRendererDisplayName(ComputeShaderRenderer renderer) => renderer switch
        {
            ComputeShaderRenderer.OpenGL => "OpenGL2",
            ComputeShaderRenderer.Direct3D9 => "Direct3D9",
            ComputeShaderRenderer.Direct3D11 => "Direct3D11",
            ComputeShaderRenderer.Null => "Null",
            ComputeShaderRenderer.OpenGLES20 => "OpenGLES2",
            ComputeShaderRenderer.OpenGLES30 => "OpenGLES3",
            ComputeShaderRenderer.PlayStation4 => "PlayStation4",
            ComputeShaderRenderer.XboxOne => "XboxOne",
            ComputeShaderRenderer.Metal => "Metal",
            ComputeShaderRenderer.OpenGLCore => "OpenGLCore",
            ComputeShaderRenderer.Direct3D12 => "Direct3D12",
            ComputeShaderRenderer.Vulkan => "Vulkan",
            ComputeShaderRenderer.Switch => "Switch",
            ComputeShaderRenderer.XboxOneD3D12 => "XboxOneD3D12",
            ComputeShaderRenderer.GameCoreXboxOne => "GameCoreXboxOne",
            ComputeShaderRenderer.GameCoreScarlett => "GameCoreXboxSeries",
            ComputeShaderRenderer.PlayStation5 => "PlayStation5",
            ComputeShaderRenderer.PlayStation5Nggc => "PlayStation5NGGC",
            ComputeShaderRenderer.WebGpu => "WebGPU",
            ComputeShaderRenderer.Switch2 => "Switch2",
            _ => $"Renderer({(int)renderer})"
        };

        public static bool TryExtractGwcsWgsl(
            ReadOnlySpan<byte> code,
            out IReadOnlyList<ComputeShaderGwcsFormatEntry> formatEntries,
            out string wgslSource)
        {
            formatEntries = Array.Empty<ComputeShaderGwcsFormatEntry>();
            wgslSource = string.Empty;

            if (code.Length < GwcsHeaderBytes || !code[..4].SequenceEqual("GWCS"u8))
            {
                return false;
            }

            int entryCount = code[5];
            bool hasZeroPaddingAfterCount = code.Length >= GwcsExtendedHeaderBytes;
            if (hasZeroPaddingAfterCount)
            {
                for (int i = GwcsHeaderBytes; i < GwcsExtendedHeaderBytes; i++)
                {
                    if (code[i] != 0)
                    {
                        hasZeroPaddingAfterCount = false;
                        break;
                    }
                }
            }

            if (entryCount == 0)
            {
                int headerSize = hasZeroPaddingAfterCount ? GwcsExtendedHeaderBytes : GwcsHeaderBytes;
                return TryParseGwcsLayout(code, headerSize, 0, out formatEntries, out wgslSource, out _);
            }

            if (hasZeroPaddingAfterCount
                && TryParseGwcsLayout(code, GwcsExtendedHeaderBytes, entryCount, out var extEntries, out var extWgsl, out int extWgslBytes))
            {
                bool extHasValidWgsl = LooksLikeValidWgslPayload(extWgsl);
                bool extFormatsValid = HasValidGwcsEntryFormatsAndOffsets(extEntries, extWgslBytes);
                if (extHasValidWgsl && extFormatsValid)
                {
                    formatEntries = extEntries;
                    wgslSource = extWgsl;
                    return true;
                }

                if (TryParseGwcsLayout(code, GwcsHeaderBytes, entryCount, out var compactEntries, out var compactWgsl, out int compactWgslBytes))
                {
                    bool compactHasValidWgsl = LooksLikeValidWgslPayload(compactWgsl);
                    bool compactFormatsValid = HasValidGwcsEntryFormatsAndOffsets(compactEntries, compactWgslBytes);
                    if (compactHasValidWgsl && compactFormatsValid)
                    {
                        formatEntries = compactEntries;
                        wgslSource = compactWgsl;
                        return true;
                    }
                    if (!extHasValidWgsl && compactHasValidWgsl)
                    {
                        formatEntries = compactEntries;
                        wgslSource = compactWgsl;
                        return true;
                    }
                }

                formatEntries = extEntries;
                wgslSource = extWgsl;
                return true;
            }

            if (TryParseGwcsLayout(code, GwcsHeaderBytes, entryCount, out formatEntries, out wgslSource, out _))
            {
                return true;
            }

            return code.Length >= GwcsExtendedHeaderBytes
                && TryParseGwcsLayout(code, GwcsExtendedHeaderBytes, entryCount, out formatEntries, out wgslSource, out _);
        }

        private static bool HasValidGwcsEntryFormatsAndOffsets(
            IReadOnlyList<ComputeShaderGwcsFormatEntry> entries,
            int wgslByteLength)
        {
            for (int i = 0; i < entries.Count; i++)
            {
                var entry = entries[i];
                if (string.IsNullOrEmpty(entry.FormatName) || entry.WgslOffset > (uint)wgslByteLength)
                {
                    return false;
                }
            }
            return true;
        }

        private static bool TryParseGwcsLayout(
            ReadOnlySpan<byte> code,
            int headerBytes,
            int entryCount,
            out IReadOnlyList<ComputeShaderGwcsFormatEntry> formatEntries,
            out string wgslSource,
            out int wgslByteLength)
        {
            formatEntries = Array.Empty<ComputeShaderGwcsFormatEntry>();
            wgslSource = string.Empty;
            wgslByteLength = 0;

            long wgslStartLong = (long)headerBytes + (long)entryCount * GwcsEntryBytes;
            if (wgslStartLong > code.Length)
            {
                return false;
            }

            int wgslStart = (int)wgslStartLong;
            if (entryCount > 0)
            {
                var entries = new ComputeShaderGwcsFormatEntry[entryCount];
                for (int i = 0; i < entryCount; i++)
                {
                    int off = headerBytes + i * GwcsEntryBytes;
                    uint encodedBindPoint = BinaryPrimitives.ReadUInt32LittleEndian(code[off..]);
                    uint wgslOffset = BinaryPrimitives.ReadUInt32LittleEndian(code[(off + 4)..]);
                    var fmtSpan = code.Slice(off + 8, 32);
                    int zeroIdx = fmtSpan.IndexOf((byte)0);
                    var activeFmt = zeroIdx >= 0 ? fmtSpan[..zeroIdx] : fmtSpan;
                    for (int k = 0; k < activeFmt.Length; k++)
                    {
                        byte ch = activeFmt[k];
                        if (ch < 0x20 || ch > 0x7E)
                        {
                            return false;
                        }
                    }
                    string fmtName = Encoding.ASCII.GetString(activeFmt).Trim();
                    entries[i] = new ComputeShaderGwcsFormatEntry(
                        encodedBindPoint,
                        (int)(encodedBindPoint & 0xFFFFu),
                        wgslOffset,
                        fmtName);
                }
                formatEntries = entries;
            }

            var wgslSpan = code[wgslStart..];
            while (wgslSpan.Length > 0 && wgslSpan[^1] == 0)
            {
                wgslSpan = wgslSpan[..^1];
            }
            wgslByteLength = wgslSpan.Length;
            wgslSource = Utf8NoBom.GetString(wgslSpan);
            return true;
        }

        private static bool LooksLikeValidWgslPayload(string text) =>
            !string.IsNullOrWhiteSpace(text)
            && (text.Contains("@compute", StringComparison.Ordinal)
                || text.Contains("@workgroup_size", StringComparison.Ordinal)
                || text.Contains("@group", StringComparison.Ordinal)
                || text.Contains("@binding", StringComparison.Ordinal)
                || text.Contains("fn ", StringComparison.Ordinal));

        internal static bool TryDecodeSpirVPayload(
            ReadOnlySpan<byte> rawCode,
            ComputeShaderRenderer renderer,
            out byte[] decodedSpirV,
            out ComputeShaderBytecodeFormat sourceFormat,
            out string? error)
        {
            decodedSpirV = Array.Empty<byte>();
            sourceFormat = ComputeShaderBytecodeFormat.Unknown;
            error = null;

            if (rawCode.Length < 4)
            {
                error = "SPIR-V payload is shorter than 4 bytes.";
                return false;
            }

            int maxScan = renderer == ComputeShaderRenderer.Vulkan
                ? Math.Min(64, rawCode.Length - 4)
                : 0;

            for (int offset = 0; offset <= maxScan; offset += 4)
            {
                uint magic = BinaryPrimitives.ReadUInt32LittleEndian(rawCode[offset..]);
                if (magic == SpirVMagic)
                {
                    var slice = rawCode[offset..];
                    if (slice.Length < 20 || (slice.Length & 3) != 0)
                    {
                        error = "Truncated or unaligned SPIR-V payload.";
                        return false;
                    }
                    decodedSpirV = slice.ToArray();
                    sourceFormat = ComputeShaderBytecodeFormat.SpirV;
                    return true;
                }
                if (magic == SmolvMagic)
                {
                    var slice = rawCode[offset..].ToArray();
                    var decoded = SmolvDecoder.Decode(slice);
                    if (decoded == null || decoded.Length < 20 || (decoded.Length & 3) != 0)
                    {
                        error = "Failed to decode SMOL-V payload to valid SPIR-V.";
                        return false;
                    }
                    decodedSpirV = decoded;
                    sourceFormat = ComputeShaderBytecodeFormat.SmolV;
                    return true;
                }
            }

            error = "Payload does not contain a SPIR-V or SMOL-V magic header.";
            return false;
        }

        private static ComputeShaderInspectionReport InspectMemoryCore(
            ReadOnlyMemory<byte> payload,
            int[] rawVersion,
            int[] effectiveVersion,
            string assetName,
            EndianType endian,
            SerializedFileFormatVersion? formatVersion = null)
        {
            var diagnostics = new List<ComputeShaderDiagnostic>();
            var schema = ResolveVersionSchema(effectiveVersion, formatVersion);

            if (payload.IsEmpty)
            {
                diagnostics.Add(new ComputeShaderDiagnostic(
                    ComputeShaderDiagnosticSeverity.Info,
                    "ComputeShaderHasNoCompiledVariants",
                    $"ComputeShader '{assetName}' contains zero serialized bytes (no compiled variants).",
                    0L));
                return new ComputeShaderInspectionReport(
                    Success: true,
                    assetName,
                    rawVersion,
                    effectiveVersion,
                    ParsedWithTypeTreeFallback: false,
                    BytesConsumed: 0L,
                    TotalPayloadBytes: 0L,
                    TrailingBytes: 0L,
                    Variants: Array.Empty<ComputeShaderVariantReport>(),
                    Diagnostics: diagnostics);
            }

            using var ms = new ReadOnlyMemoryStream(payload);
            using var reader = new EndianBinaryReader(ms, endian);
            long streamEnd = payload.Length;

            try
            {
                int variantCount = ReadCount(reader, streamEnd, 12);
                var variants = new List<ComputeShaderVariantReport>(variantCount);

                for (int v = 0; v < variantCount; v++)
                {
                    variants.Add(ReadVariant(reader, payload, streamEnd, schema, diagnostics));
                }

                string? assetGuid = null;
                long? assetLocalId = null;
                if (schema.HasAssetGuidTrailer && streamEnd - reader.Position >= 24)
                {
                    byte[] guidBytes = reader.ReadBytes(16);
                    assetGuid = Convert.ToHexString(guidBytes).ToLowerInvariant();
                    assetLocalId = reader.ReadInt64();
                }

                long consumed = reader.Position;
                long trailing = streamEnd - consumed;

                if (variantCount == 0)
                {
                    diagnostics.Add(new ComputeShaderDiagnostic(
                        ComputeShaderDiagnosticSeverity.Info,
                        "ComputeShaderHasNoCompiledVariants",
                        $"ComputeShader '{assetName}' has 0 compiled variants (include-only or stripped asset).",
                        consumed));
                }

                if (trailing > 0)
                {
                    bool isValidOptionalFlagTrailer = variantCount > 0
                        && trailing == 4
                        && BinaryPrimitives.ReadUInt32LittleEndian(payload.Span.Slice((int)consumed, 4)) is 0u or 1u;
                    if (isValidOptionalFlagTrailer)
                    {
                        diagnostics.Add(new ComputeShaderDiagnostic(
                            ComputeShaderDiagnosticSeverity.Info,
                            "ComputeShaderTrailingBytes",
                            $"ComputeShader '{assetName}' has 4 trailing bytes after variants array (optional editor flag/padding).",
                            consumed));
                    }
                    else
                    {
                        diagnostics.Add(new ComputeShaderDiagnostic(
                            ComputeShaderDiagnosticSeverity.Error,
                            "ComputeShaderTrailingBytes",
                            $"ComputeShader '{assetName}' has {trailing} unexpected trailing bytes after variants array.",
                            consumed));
                        return new ComputeShaderInspectionReport(
                            Success: false,
                            assetName,
                            rawVersion,
                            effectiveVersion,
                            ParsedWithTypeTreeFallback: false,
                            BytesConsumed: consumed,
                            TotalPayloadBytes: streamEnd,
                            TrailingBytes: trailing,
                            Variants: variants,
                            Diagnostics: diagnostics);
                    }
                }

                return new ComputeShaderInspectionReport(
                    Success: true,
                    assetName,
                    rawVersion,
                    effectiveVersion,
                    ParsedWithTypeTreeFallback: false,
                    BytesConsumed: consumed,
                    TotalPayloadBytes: streamEnd,
                    TrailingBytes: trailing,
                    Variants: variants,
                    Diagnostics: diagnostics)
                {
                    AssetGuid = assetGuid,
                    AssetLocalIdentifierInFile = assetLocalId
                };
            }
            catch (Exception ex) when (ex is ComputeShaderFormatException or InvalidDataException or EndOfStreamException or OverflowException)
            {
                long errorOffset = ex is ComputeShaderFormatException fmtEx ? fmtEx.FieldOffset : reader.Position;
                diagnostics.Add(new ComputeShaderDiagnostic(
                    ComputeShaderDiagnosticSeverity.Error,
                    "ComputeShaderBinaryParseError",
                    $"Binary parse failed at offset {errorOffset} for Unity {FormatVersion(effectiveVersion)}: {ex.Message}",
                    errorOffset));
                return new ComputeShaderInspectionReport(
                    Success: false,
                    assetName,
                    rawVersion,
                    effectiveVersion,
                    ParsedWithTypeTreeFallback: false,
                    BytesConsumed: errorOffset,
                    TotalPayloadBytes: streamEnd,
                    TrailingBytes: Math.Max(0L, streamEnd - errorOffset),
                    Variants: Array.Empty<ComputeShaderVariantReport>(),
                    Diagnostics: diagnostics);
            }
        }

        private static ComputeShaderVariantReport ReadVariant(
            EndianBinaryReader reader,
            ReadOnlyMemory<byte> payloadMemory,
            long streamEnd,
            VersionSchema schema,
            List<ComputeShaderDiagnostic> reportDiagnostics)
        {
            int rawRenderer = reader.ReadInt32();
            var renderer = (ComputeShaderRenderer)rawRenderer;
            int targetLevel = reader.ReadInt32();

            var rawParents = new List<RawKernelParent>();
            if (schema.IsKernelParentModel)
            {
                int parentCount = ReadCount(reader, streamEnd, 16);
                rawParents.Capacity = parentCount;
                for (int p = 0; p < parentCount; p++)
                {
                    rawParents.Add(ReadRawKernelParent(reader, payloadMemory, streamEnd, schema));
                }
            }
            else
            {
                int kernelCount = ReadCount(reader, streamEnd, 20);
                rawParents.Capacity = kernelCount;
                for (int k = 0; k < kernelCount; k++)
                {
                    var rawKernel = ReadRawKernelLegacy(reader, payloadMemory, streamEnd, schema);
                    rawParents.Add(new RawKernelParent(
                        rawKernel.Name,
                        Array.Empty<string>(),
                        Array.Empty<string>(),
                        Array.Empty<string>(),
                        Array.Empty<string>(),
                        Array.Empty<string>(),
                        Array.Empty<ComputeShaderVariantAlias>(),
                        [rawKernel]));
                }
            }

            int cbCount = ReadCount(reader, streamEnd, 12);
            var constantBuffers = new ComputeShaderConstantBufferReport[cbCount];
            for (int c = 0; c < cbCount; c++)
            {
                constantBuffers[c] = ReadConstantBuffer(reader, streamEnd, c);
            }

            bool resourcesResolved = true;
            if (schema.HasResourcesResolved)
            {
                resourcesResolved = reader.ReadBoolean();
                reader.AlignStream();
            }

            if (!resourcesResolved)
            {
                reportDiagnostics.Add(new ComputeShaderDiagnostic(
                    ComputeShaderDiagnosticSeverity.Warning,
                    "ComputeShaderUnresolvedResources",
                    $"Variant {GetRendererDisplayName(renderer)} (level {targetLevel}) has resourcesResolved=false."));
            }

            var cbByName = new Dictionary<string, ComputeShaderConstantBufferReport>(constantBuffers.Length, StringComparer.Ordinal);
            for (int c = 0; c < constantBuffers.Length; c++)
            {
                cbByName.TryAdd(constantBuffers[c].Name, constantBuffers[c]);
            }

            var finalizedParents = new ComputeShaderKernelParentReport[rawParents.Count];
            for (int p = 0; p < rawParents.Count; p++)
            {
                finalizedParents[p] = FinalizeKernelParent(renderer, rawParents[p], constantBuffers, cbByName);
            }

            TryMapRendererToPlatform(renderer, out var platform);
            return new ComputeShaderVariantReport(
                renderer,
                rawRenderer,
                platform,
                targetLevel,
                resourcesResolved,
                constantBuffers,
                finalizedParents);
        }

        private sealed record RawResource(
            string Name,
            string GeneratedName,
            int RawBindPoint,
            int SecondaryBindPoint,
            int CounterOffset,
            int TextureDimension,
            int ResourceType,
            uint BindingEncodedData = 0u,
            uint BindingExtraData = 0u,
            uint SamplerBindingEncodedData = 0u,
            uint SamplerBindingExtraData = 0u);

        private sealed record RawBuiltinSampler(
            uint RawSamplerState,
            int RawBindPoint,
            uint BindingEncodedData = 0u,
            uint BindingExtraData = 0u);

        private sealed record RawKernelVariant(
            string Name,
            string CacheKey,
            uint[] CbVariantIndices,
            RawResource[] Cbs,
            RawResource[] Textures,
            RawBuiltinSampler[] BuiltinSamplers,
            RawResource[] InBuffers,
            RawResource[] OutBuffers,
            ReadOnlyMemory<byte> RawCode,
            uint[] ThreadGroupSize,
            long Requirements);

        private sealed record RawKernelParent(
            string Name,
            string[] GlobalKeywords,
            string[] LocalKeywords,
            string[] DynamicKeywords,
            string[] ValidKeywords,
            string[] InvalidKeywords,
            ComputeShaderVariantAlias[] VariantAliases,
            RawKernelVariant[] UniqueVariants);

        private static RawKernelParent ReadRawKernelParent(
            EndianBinaryReader reader,
            ReadOnlyMemory<byte> payloadMemory,
            long streamEnd,
            VersionSchema schema)
        {
            string parentName = ReadAlignedStringChecked(reader, streamEnd);
            int uniqueCount = ReadCount(reader, streamEnd, 20);
            var uniqueVariants = new RawKernelVariant[uniqueCount];

            for (int i = 0; i < uniqueCount; i++)
            {
                string cacheKey = schema.HasCacheKeyOnKernel ? ReadAlignedStringChecked(reader, streamEnd) : string.Empty;
                uint[] cbVariantIndices = schema.HasCbVariantIndices
                    ? ReadArray(reader, streamEnd, sizeof(uint), static r => r.ReadUInt32())
                    : Array.Empty<uint>();
                var cbs = ReadResourceArray(reader, streamEnd, schema.ResourceLayout);
                var textures = ReadResourceArray(reader, streamEnd, schema.ResourceLayout);
                var samplers = schema.HasBuiltinSamplers
                    ? ReadBuiltinSamplers(reader, streamEnd, schema.BuiltinSamplerBindingBytes)
                    : Array.Empty<RawBuiltinSampler>();
                var inBuffers = ReadResourceArray(reader, streamEnd, schema.ResourceLayout);
                var outBuffers = ReadResourceArray(reader, streamEnd, schema.ResourceLayout);
                var rawCode = ReadCodeSlice(reader, payloadMemory, streamEnd);
                var threads = ReadArray(reader, streamEnd, sizeof(uint), static r => r.ReadUInt32());
                long requirements = schema.HasRequirements ? reader.ReadInt64() : 0L;

                uniqueVariants[i] = new RawKernelVariant(
                    parentName,
                    cacheKey,
                    cbVariantIndices,
                    cbs,
                    textures,
                    samplers,
                    inBuffers,
                    outBuffers,
                    rawCode,
                    threads,
                    requirements);
            }

            if (schema.HasVariantIndicesMap)
            {
                int mapCount = ReadCount(reader, streamEnd, 8);
                var aliases = new ComputeShaderVariantAlias[mapCount];
                for (int i = 0; i < mapCount; i++)
                {
                    string key = ReadAlignedStringChecked(reader, streamEnd);
                    uint variantIndex = reader.ReadUInt32();
                    aliases[i] = new ComputeShaderVariantAlias(key, SplitKeywordString(key), variantIndex);
                }

                var globalKeywords = ReadStringArrayChecked(reader, streamEnd);
                var localKeywords = ReadStringArrayChecked(reader, streamEnd);
                var dynamicKeywords = ReadStringArrayChecked(reader, streamEnd);

                return new RawKernelParent(
                    parentName,
                    globalKeywords,
                    localKeywords,
                    dynamicKeywords,
                    Array.Empty<string>(),
                    Array.Empty<string>(),
                    aliases,
                    uniqueVariants);
            }
            else
            {
                var validKeywords = ReadStringArrayChecked(reader, streamEnd);
                var invalidKeywords = ReadStringArrayChecked(reader, streamEnd);
                var aliases = new ComputeShaderVariantAlias[uniqueVariants.Length];
                for (int i = 0; i < uniqueVariants.Length; i++)
                {
                    string key = uniqueVariants[i].CacheKey;
                    aliases[i] = new ComputeShaderVariantAlias(key, SplitKeywordString(key), (uint)i);
                }

                return new RawKernelParent(
                    parentName,
                    Array.Empty<string>(),
                    Array.Empty<string>(),
                    Array.Empty<string>(),
                    validKeywords,
                    invalidKeywords,
                    aliases,
                    uniqueVariants);
            }
        }

        private static RawKernelVariant ReadRawKernelLegacy(
            EndianBinaryReader reader,
            ReadOnlyMemory<byte> payloadMemory,
            long streamEnd,
            VersionSchema schema)
        {
            string name = ReadAlignedStringChecked(reader, streamEnd);
            var cbs = ReadResourceArray(reader, streamEnd, schema.ResourceLayout);
            var textures = ReadResourceArray(reader, streamEnd, schema.ResourceLayout);
            var samplers = schema.HasBuiltinSamplers
                ? ReadArray(reader, streamEnd, 8, static r => new RawBuiltinSampler(r.ReadUInt32(), r.ReadInt32()))
                : Array.Empty<RawBuiltinSampler>();
            var inBuffers = ReadResourceArray(reader, streamEnd, schema.ResourceLayout);
            var outBuffers = ReadResourceArray(reader, streamEnd, schema.ResourceLayout);
            var rawCode = ReadCodeSlice(reader, payloadMemory, streamEnd);
            var threads = schema.HasThreadGroupSize
                ? ReadArray(reader, streamEnd, sizeof(uint), static r => r.ReadUInt32())
                : Array.Empty<uint>();

            return new RawKernelVariant(
                name,
                string.Empty,
                Array.Empty<uint>(),
                cbs,
                textures,
                samplers,
                inBuffers,
                outBuffers,
                rawCode,
                threads,
                0L);
        }

        private static RawBuiltinSampler[] ReadBuiltinSamplers(
            EndianBinaryReader reader,
            long streamEnd,
            int bindingBytes)
        {
            return bindingBytes switch
            {
                12 => ReadArray(reader, streamEnd, 16, static r =>
                {
                    uint sampler = r.ReadUInt32();
                    uint enc = r.ReadUInt32();
                    int slot = r.ReadInt32();
                    uint extra = r.ReadUInt32();
                    return new RawBuiltinSampler(sampler, slot, enc, extra);
                }),
                8 => ReadArray(reader, streamEnd, 12, static r =>
                {
                    uint sampler = r.ReadUInt32();
                    uint enc = r.ReadUInt32();
                    int slot = r.ReadInt32();
                    return new RawBuiltinSampler(sampler, slot, enc, 0u);
                }),
                _ => ReadArray(reader, streamEnd, 8, static r => new RawBuiltinSampler(r.ReadUInt32(), r.ReadInt32()))
            };
        }

        private static RawResource[] ReadResourceArray(
            EndianBinaryReader reader,
            long streamEnd,
            ResourceBinaryLayout layout)
        {
            int minItemBytes = layout switch
            {
                ResourceBinaryLayout.NameAndBindPointOnly => 8,
                ResourceBinaryLayout.NameGeneratedBindPointOnly => 12,
                ResourceBinaryLayout.SecondaryBindPoint => 16,
                ResourceBinaryLayout.CounterStruct => 20,
                ResourceBinaryLayout.SamplerAndDimension => 20,
                ResourceBinaryLayout.SamplerDimensionAndResType => 24,
                ResourceBinaryLayout.Binding8DimensionAndResType => 32,
                ResourceBinaryLayout.Binding12AndDimension => 36,
                _ => 8
            };
            int count = ReadCount(reader, streamEnd, minItemBytes);
            if (count == 0)
            {
                return Array.Empty<RawResource>();
            }

            var items = new RawResource[count];
            for (int i = 0; i < count; i++)
            {
                string name = ReadAlignedStringChecked(reader, streamEnd);
                string genName = layout == ResourceBinaryLayout.NameAndBindPointOnly
                    ? string.Empty
                    : ReadAlignedStringChecked(reader, streamEnd);

                int bindPoint;
                uint bindingEncodedData = 0u;
                uint bindingExtraData = 0u;
                uint samplerBindingEncodedData = 0u;
                uint samplerBindingExtraData = 0u;
                int secondary = -1;
                int counterOffset = -1;
                int texDim = -1;
                int resType = 0;

                switch (layout)
                {
                    case ResourceBinaryLayout.NameAndBindPointOnly:
                    case ResourceBinaryLayout.NameGeneratedBindPointOnly:
                        bindPoint = reader.ReadInt32();
                        break;
                    case ResourceBinaryLayout.SecondaryBindPoint:
                        bindPoint = reader.ReadInt32();
                        secondary = reader.ReadInt32();
                        break;
                    case ResourceBinaryLayout.CounterStruct:
                        bindPoint = reader.ReadInt32();
                        secondary = reader.ReadInt32();      // ComputeBufferCounter.bindpoint
                        counterOffset = reader.ReadInt32();  // ComputeBufferCounter.offset
                        break;
                    case ResourceBinaryLayout.SamplerAndDimension:
                        bindPoint = reader.ReadInt32();
                        secondary = reader.ReadInt32();      // samplerBindPoint
                        texDim = reader.ReadInt32();         // texDimension
                        break;
                    case ResourceBinaryLayout.SamplerDimensionAndResType:
                        bindPoint = reader.ReadInt32();
                        secondary = reader.ReadInt32();      // samplerBindPoint
                        texDim = reader.ReadInt32();         // texDimension
                        resType = reader.ReadInt32();        // resType (6000.3 - 6000.5)
                        break;
                    case ResourceBinaryLayout.Binding8DimensionAndResType:
                        bindingEncodedData = reader.ReadUInt32();        // m_Binding.m_EncodedData (6000.7 format 26)
                        bindPoint = reader.ReadInt32();                  // m_Binding.m_Slot
                        samplerBindingEncodedData = reader.ReadUInt32(); // m_SamplerBinding.m_EncodedData
                        secondary = reader.ReadInt32();                  // m_SamplerBinding.m_Slot
                        texDim = reader.ReadInt32();                     // texDimension
                        resType = reader.ReadInt32();                    // resType
                        break;
                    case ResourceBinaryLayout.Binding12AndDimension:
                        bindingEncodedData = reader.ReadUInt32();        // m_Binding.m_EncodedData (7000.0 format 28)
                        bindPoint = reader.ReadInt32();                  // m_Binding.m_Slot
                        bindingExtraData = reader.ReadUInt32();          // m_Binding.m_ExtraData
                        samplerBindingEncodedData = reader.ReadUInt32(); // m_SamplerBinding.m_EncodedData
                        secondary = reader.ReadInt32();                  // m_SamplerBinding.m_Slot
                        samplerBindingExtraData = reader.ReadUInt32();   // m_SamplerBinding.m_ExtraData
                        texDim = reader.ReadInt32();                     // texDimension (resType removed in 7000.0)
                        break;
                    default:
                        bindPoint = reader.ReadInt32();
                        break;
                }

                items[i] = new RawResource(
                    name, genName, bindPoint, secondary, counterOffset, texDim, resType,
                    bindingEncodedData, bindingExtraData, samplerBindingEncodedData, samplerBindingExtraData);
            }
            return items;
        }

        private static ComputeShaderConstantBufferReport ReadConstantBuffer(
            EndianBinaryReader reader,
            long streamEnd,
            int index)
        {
            string name = ReadAlignedStringChecked(reader, streamEnd);
            int byteSize = reader.ReadInt32();
            int paramCount = ReadCount(reader, streamEnd, 24);
            var parameters = paramCount == 0 ? Array.Empty<ComputeShaderParamReport>() : new ComputeShaderParamReport[paramCount];
            for (int i = 0; i < paramCount; i++)
            {
                string paramName = ReadAlignedStringChecked(reader, streamEnd);
                int rawType = reader.ReadInt32();
                uint offset = reader.ReadUInt32();
                uint arraySize = reader.ReadUInt32();
                uint rowCount = reader.ReadUInt32();
                uint colCount = reader.ReadUInt32();
                var paramType = Enum.IsDefined((ComputeShaderParamType)rawType)
                    ? (ComputeShaderParamType)rawType
                    : ComputeShaderParamType.Float;
                parameters[i] = new ComputeShaderParamReport(paramName, paramType, rawType, offset, arraySize, rowCount, colCount);
            }
            return new ComputeShaderConstantBufferReport(index, name, byteSize, parameters);
        }

        private static ReadOnlyMemory<byte> ReadCodeSlice(
            EndianBinaryReader reader,
            ReadOnlyMemory<byte> payloadMemory,
            long streamEnd)
        {
            int codeLen = ReadCount(reader, streamEnd, 1);
            int codeStart = checked((int)reader.Position);
            if ((long)codeStart + codeLen > streamEnd)
            {
                throw new EndOfStreamException($"ComputeShader kernel code length ({codeLen}) exceeds stream bounds.");
            }
            reader.Position = codeStart + codeLen;
            reader.AlignStream();
            return codeLen == 0 ? ReadOnlyMemory<byte>.Empty : payloadMemory.Slice(codeStart, codeLen);
        }

        private static ComputeShaderKernelParentReport FinalizeKernelParent(
            ComputeShaderRenderer renderer,
            RawKernelParent rawParent,
            ComputeShaderConstantBufferReport[] variantConstantBuffers,
            Dictionary<string, ComputeShaderConstantBufferReport> cbByName)
        {
            var aliasesByVariant = new List<string>[rawParent.UniqueVariants.Length];
            for (int i = 0; i < aliasesByVariant.Length; i++)
            {
                aliasesByVariant[i] = new List<string>();
            }

            foreach (var alias in rawParent.VariantAliases)
            {
                if (alias.UniqueVariantIndex < (uint)aliasesByVariant.Length)
                {
                    aliasesByVariant[alias.UniqueVariantIndex].Add(alias.KeywordKey);
                }
            }

            var finalizedVariants = new ComputeShaderKernelVariantReport[rawParent.UniqueVariants.Length];
            for (int i = 0; i < rawParent.UniqueVariants.Length; i++)
            {
                finalizedVariants[i] = FinalizeKernelVariant(
                    renderer,
                    rawParent.UniqueVariants[i],
                    i,
                    aliasesByVariant[i],
                    variantConstantBuffers,
                    cbByName);
            }

            return new ComputeShaderKernelParentReport(
                rawParent.Name,
                rawParent.GlobalKeywords,
                rawParent.LocalKeywords,
                rawParent.DynamicKeywords,
                rawParent.ValidKeywords,
                rawParent.InvalidKeywords,
                rawParent.VariantAliases,
                finalizedVariants);
        }

        private static ComputeShaderKernelVariantReport FinalizeKernelVariant(
            ComputeShaderRenderer renderer,
            RawKernelVariant raw,
            int uniqueVariantIndex,
            List<string> aliasKeys,
            ComputeShaderConstantBufferReport[] variantConstantBuffers,
            Dictionary<string, ComputeShaderConstantBufferReport> cbByName)
        {
            var kernelDiagnostics = new List<ComputeShaderDiagnostic>();
            var reflection = ReflectBytecode(renderer, raw.RawCode.Span);

            if (raw.RawCode.IsEmpty)
            {
                kernelDiagnostics.Add(new ComputeShaderDiagnostic(
                    ComputeShaderDiagnosticSeverity.Warning,
                    "ComputeShaderKernelEmptyCode",
                    $"Kernel '{raw.Name}' variant #{uniqueVariantIndex} ({GetRendererDisplayName(renderer)}) has empty bytecode."));
            }

            uint tx = raw.ThreadGroupSize.Length > 0 ? raw.ThreadGroupSize[0] : 0u;
            uint ty = raw.ThreadGroupSize.Length > 1 ? raw.ThreadGroupSize[1] : 0u;
            uint tz = raw.ThreadGroupSize.Length > 2 ? raw.ThreadGroupSize[2] : 0u;

            if ((tx == 0 || ty == 0 || tz == 0) &&
                reflection.ReflectedThreadsX is > 0 &&
                reflection.ReflectedThreadsY is > 0 &&
                reflection.ReflectedThreadsZ is > 0)
            {
                tx = reflection.ReflectedThreadsX.Value;
                ty = reflection.ReflectedThreadsY.Value;
                tz = reflection.ReflectedThreadsZ.Value;
            }

            if (tx == 0 || ty == 0 || tz == 0)
            {
                kernelDiagnostics.Add(new ComputeShaderDiagnostic(
                    ComputeShaderDiagnosticSeverity.Warning,
                    "ComputeShaderZeroThreadGroupSize",
                    $"Kernel '{raw.Name}' variant #{uniqueVariantIndex} has zero threadGroupSize ({tx}, {ty}, {tz})."));
            }

            var cbs = new ComputeShaderResourceReport[raw.Cbs.Length];
            for (int i = 0; i < raw.Cbs.Length; i++)
            {
                var r = raw.Cbs[i];
                var decoded = DecodeBindPoint(renderer, r.RawBindPoint);
                if (r.BindingEncodedData != 0u && decoded.BindingFlags == 0u)
                {
                    decoded = decoded with { BindingFlags = r.BindingEncodedData };
                }
                int cbIndex = -1;
                ComputeShaderConstantBufferReport? layout = null;

                if (i < raw.CbVariantIndices.Length && raw.CbVariantIndices[i] < (uint)variantConstantBuffers.Length)
                {
                    cbIndex = (int)raw.CbVariantIndices[i];
                    layout = variantConstantBuffers[cbIndex];
                }
                else if (cbByName.TryGetValue(r.Name, out var byName))
                {
                    cbIndex = byName.VariantBufferIndex;
                    layout = byName;
                }

                cbs[i] = new ComputeShaderResourceReport(
                    r.Name,
                    r.GeneratedName,
                    r.RawBindPoint,
                    decoded,
                    r.SecondaryBindPoint,
                    r.CounterOffset,
                    r.TextureDimension,
                    r.ResourceType,
                    ComputeShaderResourceKind.ConstantBuffer,
                    ConstantBufferVariantIndex: cbIndex,
                    ConstantBufferLayout: layout)
                {
                    BindingEncodedData = r.BindingEncodedData,
                    BindingExtraData = r.BindingExtraData,
                    SamplerBindingEncodedData = r.SamplerBindingEncodedData,
                    SamplerBindingExtraData = r.SamplerBindingExtraData
                };
            }

            var textures = new ComputeShaderResourceReport[raw.Textures.Length];
            for (int i = 0; i < raw.Textures.Length; i++)
            {
                var r = raw.Textures[i];
                var decoded = DecodeBindPoint(renderer, r.RawBindPoint);
                if (r.BindingEncodedData != 0u && decoded.BindingFlags == 0u)
                {
                    decoded = decoded with { BindingFlags = r.BindingEncodedData };
                }
                int samplerSlot = r.SecondaryBindPoint >= 0 ? r.SecondaryBindPoint : decoded.SecondarySlot;
                textures[i] = new ComputeShaderResourceReport(
                    r.Name,
                    r.GeneratedName,
                    r.RawBindPoint,
                    decoded,
                    samplerSlot,
                    r.CounterOffset,
                    r.TextureDimension,
                    r.ResourceType,
                    ComputeShaderResourceKind.Texture)
                {
                    BindingEncodedData = r.BindingEncodedData,
                    BindingExtraData = r.BindingExtraData,
                    SamplerBindingEncodedData = r.SamplerBindingEncodedData,
                    SamplerBindingExtraData = r.SamplerBindingExtraData
                };
            }

            var samplers = new ComputeShaderBuiltinSamplerReport[raw.BuiltinSamplers.Length];
            for (int i = 0; i < raw.BuiltinSamplers.Length; i++)
            {
                var s = raw.BuiltinSamplers[i];
                samplers[i] = DecodeBuiltinSampler(renderer, s.RawSamplerState, s.RawBindPoint, s.BindingEncodedData, s.BindingExtraData);
            }

            var counters = new List<ComputeShaderResourceReport>();
            var indirectArgs = new List<ComputeShaderResourceReport>();

            var inBuffers = new ComputeShaderResourceReport[raw.InBuffers.Length];
            for (int i = 0; i < raw.InBuffers.Length; i++)
            {
                var r = raw.InBuffers[i];
                var decoded = DecodeBindPoint(renderer, r.RawBindPoint);
                if (r.BindingEncodedData != 0u && decoded.BindingFlags == 0u)
                {
                    decoded = decoded with { BindingFlags = r.BindingEncodedData };
                }
                var reflected = FindReflectedResource(reflection.Resources, r.Name, r.GeneratedName, decoded.Slot, isOutput: false);

                ComputeShaderResourceKind kind;
                if (reflected != null && reflected.Kind is ComputeShaderResourceKind.ByteAddressBuffer or ComputeShaderResourceKind.Buffer or ComputeShaderResourceKind.RayTracingAccelerationStructure or ComputeShaderResourceKind.StructuredBuffer)
                {
                    kind = reflected.Kind;
                }
                else if (LooksLikeRawByteAddressBuffer(r.Name))
                {
                    kind = ComputeShaderResourceKind.ByteAddressBuffer;
                }
                else
                {
                    kind = ComputeShaderResourceKind.StructuredBuffer;
                }

                bool isIndirect = LooksLikeIndirectArgsBuffer(r.Name);
                if (isIndirect && kind == ComputeShaderResourceKind.StructuredBuffer)
                {
                    kind = ComputeShaderResourceKind.IndirectArgumentsBuffer;
                }

                var report = new ComputeShaderResourceReport(
                    r.Name,
                    r.GeneratedName,
                    r.RawBindPoint,
                    decoded,
                    r.SecondaryBindPoint,
                    r.CounterOffset,
                    r.TextureDimension,
                    r.ResourceType,
                    kind)
                {
                    BindingEncodedData = r.BindingEncodedData,
                    BindingExtraData = r.BindingExtraData,
                    SamplerBindingEncodedData = r.SamplerBindingEncodedData,
                    SamplerBindingExtraData = r.SamplerBindingExtraData
                };
                inBuffers[i] = report;

                if (isIndirect)
                {
                    indirectArgs.Add(report);
                }
            }

            var outBuffers = new ComputeShaderResourceReport[raw.OutBuffers.Length];
            for (int i = 0; i < raw.OutBuffers.Length; i++)
            {
                var r = raw.OutBuffers[i];
                var decoded = DecodeBindPoint(renderer, r.RawBindPoint);
                if (r.BindingEncodedData != 0u && decoded.BindingFlags == 0u)
                {
                    decoded = decoded with { BindingFlags = r.BindingEncodedData };
                }
                var reflected = FindReflectedResource(reflection.Resources, r.Name, r.GeneratedName, decoded.Slot, isOutput: true);
                string? storageFormat = reflected?.Format;

                if (storageFormat == null && reflection.WebGpuStorageFormats.Count > 0)
                {
                    for (int f = 0; f < reflection.WebGpuStorageFormats.Count; f++)
                    {
                        var entry = reflection.WebGpuStorageFormats[f];
                        if (entry.BindingSlot == decoded.Slot || entry.EncodedBindPoint == unchecked((uint)r.RawBindPoint))
                        {
                            storageFormat = entry.FormatName;
                            break;
                        }
                    }
                }

                bool isTexture = r.TextureDimension > 0 || reflected?.Kind == ComputeShaderResourceKind.RWTexture || storageFormat != null;
                bool hasReflectedCounter = reflection.CounterUavSlots.Contains(decoded.Slot);
                bool hasMetadataCounter = !isTexture && r.SecondaryBindPoint >= 0;
                bool isIndirect = !isTexture && LooksLikeIndirectArgsBuffer(r.Name);

                ComputeShaderResourceKind kind;
                if (isTexture)
                {
                    kind = ComputeShaderResourceKind.RWTexture;
                }
                else if (reflected != null && reflected.Kind is
                    ComputeShaderResourceKind.AppendStructuredBuffer or
                    ComputeShaderResourceKind.ConsumeStructuredBuffer or
                    ComputeShaderResourceKind.CounterStructuredBuffer or
                    ComputeShaderResourceKind.RWByteAddressBuffer or
                    ComputeShaderResourceKind.RWBuffer or
                    ComputeShaderResourceKind.RWStructuredBuffer)
                {
                    kind = reflected.Kind;
                    if (kind == ComputeShaderResourceKind.RWStructuredBuffer && (hasReflectedCounter || hasMetadataCounter))
                    {
                        kind = InferCounterKindFromName(r.Name);
                    }
                }
                else if (isIndirect)
                {
                    kind = ComputeShaderResourceKind.IndirectArgumentsBuffer;
                }
                else if (hasReflectedCounter || hasMetadataCounter || LooksLikeCounterOrAppendBuffer(r.Name))
                {
                    kind = InferCounterKindFromName(r.Name);
                }
                else if (LooksLikeRawByteAddressBuffer(r.Name))
                {
                    kind = ComputeShaderResourceKind.RWByteAddressBuffer;
                }
                else
                {
                    kind = ComputeShaderResourceKind.RWStructuredBuffer;
                }

                int counterSlot = -1;
                if (!isTexture)
                {
                    if (hasMetadataCounter)
                    {
                        counterSlot = r.SecondaryBindPoint;
                    }
                    else if (hasReflectedCounter || kind is ComputeShaderResourceKind.AppendStructuredBuffer or ComputeShaderResourceKind.ConsumeStructuredBuffer or ComputeShaderResourceKind.CounterStructuredBuffer)
                    {
                        counterSlot = decoded.Slot;
                    }
                }

                var report = new ComputeShaderResourceReport(
                    r.Name,
                    r.GeneratedName,
                    r.RawBindPoint,
                    decoded,
                    r.SecondaryBindPoint,
                    r.CounterOffset,
                    r.TextureDimension,
                    r.ResourceType,
                    kind,
                    CounterSlot: counterSlot,
                    StorageFormat: storageFormat)
                {
                    BindingEncodedData = r.BindingEncodedData,
                    BindingExtraData = r.BindingExtraData,
                    SamplerBindingEncodedData = r.SamplerBindingEncodedData,
                    SamplerBindingExtraData = r.SamplerBindingExtraData
                };
                outBuffers[i] = report;

                if (counterSlot >= 0)
                {
                    counters.Add(report);
                }
                if (isIndirect)
                {
                    indirectArgs.Add(report);
                }
            }

            string primaryKey = !string.IsNullOrEmpty(raw.CacheKey)
                ? raw.CacheKey
                : aliasKeys.Count > 0 ? aliasKeys[0] : string.Empty;
            var primaryKeywords = SplitKeywordString(primaryKey);
            IReadOnlyList<string> finalAliases = aliasKeys.Count > 0
                ? aliasKeys.ToArray()
                : !string.IsNullOrEmpty(raw.CacheKey) ? [raw.CacheKey] : Array.Empty<string>();

            return new ComputeShaderKernelVariantReport(
                raw.Name,
                uniqueVariantIndex,
                renderer,
                primaryKey,
                primaryKeywords,
                finalAliases,
                tx, ty, tz,
                raw.Requirements,
                reflection.Format,
                raw.RawCode.Length,
                raw.RawCode,
                raw.CbVariantIndices,
                cbs,
                textures,
                samplers,
                inBuffers,
                outBuffers,
                counters,
                indirectArgs,
                reflection,
                kernelDiagnostics);
        }

        private static ComputeShaderBytecodeReflection ReflectBytecode(ComputeShaderRenderer renderer, ReadOnlySpan<byte> rawCode)
        {
            if (rawCode.IsEmpty)
            {
                return ComputeShaderBytecodeReflection.Empty;
            }

            if (rawCode.Length >= 4)
            {
                if (rawCode[..4].SequenceEqual("DXBC"u8))
                {
                    return ReflectDxContainer(rawCode);
                }

                if (rawCode[..4].SequenceEqual("GWCS"u8))
                {
                    return ReflectWebGpuGwcs(rawCode);
                }

                uint magic = BinaryPrimitives.ReadUInt32LittleEndian(rawCode);
                if (magic == SpirVMagic)
                {
                    return ReflectSpirVBytes(rawCode, ComputeShaderBytecodeFormat.SpirV);
                }

                if (magic == SmolvMagic)
                {
                    if (TryDecodeSpirVPayload(rawCode, renderer, out var decoded, out _, out _))
                    {
                        return ReflectSpirVBytes(decoded, ComputeShaderBytecodeFormat.SmolV);
                    }
                    return new ComputeShaderBytecodeReflection(
                        ComputeShaderBytecodeFormat.SmolV,
                        null, null, null, null, null, "SMOL-V",
                        Array.Empty<ComputeShaderReflectedResource>(),
                        Array.Empty<int>(),
                        Array.Empty<ComputeShaderGwcsFormatEntry>(),
                        Array.Empty<string>());
                }

                if (magic is MetalLibMagic or LlvmBitcodeMagic or LlvmBitcodeWrapperMagic)
                {
                    return new ComputeShaderBytecodeReflection(
                        ComputeShaderBytecodeFormat.MetalLib,
                        null, null, null, null, null, "Metal AIR",
                        Array.Empty<ComputeShaderReflectedResource>(),
                        Array.Empty<int>(),
                        Array.Empty<ComputeShaderGwcsFormatEntry>(),
                        Array.Empty<string>());
                }

                if (magic == MetalHeaderFourCc)
                {
                    if (IsMetalWrappedBinary(rawCode))
                    {
                        return new ComputeShaderBytecodeReflection(
                            ComputeShaderBytecodeFormat.MetalLib,
                            null, null, null, null, null, "Metal AIR",
                            Array.Empty<ComputeShaderReflectedResource>(),
                            Array.Empty<int>(),
                            Array.Empty<ComputeShaderGwcsFormatEntry>(),
                            Array.Empty<string>());
                    }
                    return ReflectMetalSource(ExtractMetalSourceText(rawCode));
                }
            }

            if (renderer == ComputeShaderRenderer.Vulkan)
            {
                if (TryDecodeSpirVPayload(rawCode, renderer, out var decoded, out var fmt, out _))
                {
                    return ReflectSpirVBytes(decoded, fmt);
                }
            }

            if (renderer is ComputeShaderRenderer.OpenGLCore or ComputeShaderRenderer.OpenGL or ComputeShaderRenderer.OpenGLES30 or ComputeShaderRenderer.OpenGLES20)
            {
                return ReflectGlslSource(Utf8NoBom.GetString(rawCode).TrimEnd('\0'));
            }

            if (renderer == ComputeShaderRenderer.Metal)
            {
                return ReflectMetalSource(Utf8NoBom.GetString(rawCode).TrimEnd('\0'));
            }

            if (renderer == ComputeShaderRenderer.WebGpu)
            {
                string maybeWgsl = Utf8NoBom.GetString(rawCode).TrimEnd('\0');
                if (maybeWgsl.Contains("@compute", StringComparison.Ordinal) || maybeWgsl.Contains("@workgroup_size", StringComparison.Ordinal))
                {
                    return ReflectWgslText(maybeWgsl, Array.Empty<ComputeShaderGwcsFormatEntry>(), ComputeShaderBytecodeFormat.Wgsl);
                }
            }

            return new ComputeShaderBytecodeReflection(
                ComputeShaderBytecodeFormat.Unknown,
                null, null, null, null, null, null,
                Array.Empty<ComputeShaderReflectedResource>(),
                Array.Empty<int>(),
                Array.Empty<ComputeShaderGwcsFormatEntry>(),
                Array.Empty<string>());
        }

        private static ComputeShaderBytecodeReflection ReflectDxContainer(ReadOnlySpan<byte> dxbc)
        {
            var chunks = new List<string>();
            bool isDxil = false;
            ReadOnlySpan<byte> rdefChunk = default;
            ReadOnlySpan<byte> shexChunk = default;
            ReadOnlySpan<byte> dxilChunk = default;

            if (dxbc.Length >= 32)
            {
                uint chunkCount = BinaryPrimitives.ReadUInt32LittleEndian(dxbc[28..]);
                uint maxChunks = (uint)(dxbc.Length - 32) / 4u;
                if (chunkCount <= maxChunks)
                {
                    for (uint i = 0; i < chunkCount; i++)
                    {
                        uint offset = BinaryPrimitives.ReadUInt32LittleEndian(dxbc[(int)(32u + i * 4u)..]);
                        if (offset > (uint)(dxbc.Length - 8))
                        {
                            continue;
                        }
                        var chunkHeader = dxbc[(int)offset..];
                        uint chunkLen = BinaryPrimitives.ReadUInt32LittleEndian(chunkHeader[4..]);
                        if (chunkLen > (uint)(chunkHeader.Length - 8))
                        {
                            continue;
                        }
                        var fourCc = chunkHeader[..4];
                        chunks.Add(Encoding.ASCII.GetString(fourCc));
                        var chunkBody = chunkHeader.Slice(8, (int)chunkLen);
                        if (fourCc.SequenceEqual("DXIL"u8))
                        {
                            isDxil = true;
                            dxilChunk = chunkBody;
                        }
                        else if (fourCc.SequenceEqual("RDEF"u8))
                        {
                            rdefChunk = chunkBody;
                        }
                        else if (fourCc.SequenceEqual("SHEX"u8) || (shexChunk.IsEmpty && fourCc.SequenceEqual("SHDR"u8)))
                        {
                            shexChunk = chunkBody;
                        }
                    }
                }
            }

            var resources = new List<ComputeShaderReflectedResource>();
            var counterSlots = new List<int>();
            string? shaderModel = null;
            uint? tx = null, ty = null, tz = null;

            if (!rdefChunk.IsEmpty)
            {
                ParseDxbcRdef(rdefChunk, resources, counterSlots, out shaderModel);
            }

            if (!shexChunk.IsEmpty)
            {
                ParseDxbcShex(shexChunk, resources, counterSlots, out tx, out ty, out tz, out var shexModel);
                shaderModel ??= shexModel;
            }

            if (isDxil && shaderModel == null && dxilChunk.Length >= 4)
            {
                uint versionToken = BinaryPrimitives.ReadUInt32LittleEndian(dxilChunk);
                uint major = (versionToken >> 4) & 0xFu;
                uint minor = versionToken & 0xFu;
                shaderModel = $"cs_{major}_{minor}";
            }

            return new ComputeShaderBytecodeReflection(
                isDxil ? ComputeShaderBytecodeFormat.Dxil : ComputeShaderBytecodeFormat.Dxbc,
                tx, ty, tz,
                null,
                null,
                shaderModel,
                resources,
                counterSlots,
                Array.Empty<ComputeShaderGwcsFormatEntry>(),
                chunks);
        }

        private static void ParseDxbcRdef(
            ReadOnlySpan<byte> rdef,
            List<ComputeShaderReflectedResource> resources,
            List<int> counterSlots,
            out string? shaderModel)
        {
            shaderModel = null;
            if (rdef.Length < 28)
            {
                return;
            }

            uint rbCount = BinaryPrimitives.ReadUInt32LittleEndian(rdef[8..]);
            uint rbOffset = BinaryPrimitives.ReadUInt32LittleEndian(rdef[12..]);
            byte minor = rdef[16];
            byte major = rdef[17];
            ushort programType = BinaryPrimitives.ReadUInt16LittleEndian(rdef[18..]);
            if (programType == 0x4353) // CS
            {
                shaderModel = $"cs_{major}_{minor}";
            }

            bool isRd11 = rdef.Length >= 32 && rdef.Slice(28, 4).SequenceEqual("RD11"u8);
            bool hasSm51BindDesc = isRd11 && (major > 5 || (major == 5 && minor >= 1));
            int entryStride = hasSm51BindDesc ? 40 : 32;

            if (rbCount == 0 || rbOffset >= (uint)rdef.Length)
            {
                return;
            }

            ulong maxCount = ((ulong)rdef.Length - rbOffset) / (ulong)entryStride;
            uint safeCount = (uint)Math.Min(rbCount, maxCount);

            for (uint i = 0; i < safeCount; i++)
            {
                int off = (int)(rbOffset + i * (uint)entryStride);
                uint nameOffset = BinaryPrimitives.ReadUInt32LittleEndian(rdef[off..]);
                uint inputType = BinaryPrimitives.ReadUInt32LittleEndian(rdef[(off + 4)..]);
                uint dimension = BinaryPrimitives.ReadUInt32LittleEndian(rdef[(off + 12)..]);
                uint numSamplesOrStride = BinaryPrimitives.ReadUInt32LittleEndian(rdef[(off + 16)..]);
                uint bindPoint = BinaryPrimitives.ReadUInt32LittleEndian(rdef[(off + 20)..]);
                uint bindCount = BinaryPrimitives.ReadUInt32LittleEndian(rdef[(off + 24)..]);
                int space = hasSm51BindDesc ? (int)BinaryPrimitives.ReadUInt32LittleEndian(rdef[(off + 32)..]) : 0;

                string resName = ReadNullTerminatedAscii(rdef, nameOffset);
                var kind = inputType switch
                {
                    0u => ComputeShaderResourceKind.ConstantBuffer,
                    1u => ComputeShaderResourceKind.Buffer,
                    2u => dimension == 1u ? ComputeShaderResourceKind.Buffer : ComputeShaderResourceKind.Texture,
                    3u => ComputeShaderResourceKind.Sampler,
                    4u => dimension == 1u ? ComputeShaderResourceKind.RWBuffer : ComputeShaderResourceKind.RWTexture,
                    5u => ComputeShaderResourceKind.StructuredBuffer,
                    6u => ComputeShaderResourceKind.RWStructuredBuffer,
                    7u => ComputeShaderResourceKind.ByteAddressBuffer,
                    8u => ComputeShaderResourceKind.RWByteAddressBuffer,
                    9u => ComputeShaderResourceKind.AppendStructuredBuffer,
                    10u => ComputeShaderResourceKind.ConsumeStructuredBuffer,
                    11u => ComputeShaderResourceKind.CounterStructuredBuffer,
                    12u => ComputeShaderResourceKind.RayTracingAccelerationStructure,
                    _ => ComputeShaderResourceKind.Unknown
                };

                if (kind is ComputeShaderResourceKind.AppendStructuredBuffer or ComputeShaderResourceKind.ConsumeStructuredBuffer or ComputeShaderResourceKind.CounterStructuredBuffer)
                {
                    if (!counterSlots.Contains((int)bindPoint))
                    {
                        counterSlots.Add((int)bindPoint);
                    }
                }

                uint byteStride = kind is ComputeShaderResourceKind.StructuredBuffer or ComputeShaderResourceKind.RWStructuredBuffer or ComputeShaderResourceKind.AppendStructuredBuffer or ComputeShaderResourceKind.ConsumeStructuredBuffer or ComputeShaderResourceKind.CounterStructuredBuffer
                    ? numSamplesOrStride
                    : 0u;

                resources.Add(new ComputeShaderReflectedResource(
                    resName,
                    kind,
                    (int)bindPoint,
                    (int)Math.Max(1u, bindCount),
                    space,
                    byteStride));
            }
        }

        private static void ParseDxbcShex(
            ReadOnlySpan<byte> shex,
            List<ComputeShaderReflectedResource> resources,
            List<int> counterSlots,
            out uint? tx,
            out uint? ty,
            out uint? tz,
            out string? shaderModel)
        {
            tx = ty = tz = null;
            shaderModel = null;
            if (shex.Length < 8 || (shex.Length & 3) != 0)
            {
                return;
            }

            uint versionToken = BinaryPrimitives.ReadUInt32LittleEndian(shex);
            uint major = (versionToken >> 4) & 0xFu;
            uint minor = versionToken & 0xFu;
            uint stage = versionToken >> 16;
            if (stage == 5u) // Compute shader
            {
                shaderModel = $"cs_{major}_{minor}";
            }

            bool hasRdef = resources.Count > 0;
            int pos = 8;
            while (pos + 4 <= shex.Length)
            {
                uint token = BinaryPrimitives.ReadUInt32LittleEndian(shex[pos..]);
                uint opcode = token & 0x7FFu;
                uint words = (token >> 24) & 0x7Fu;
                if (words == 0 || pos + (int)words * 4 > shex.Length)
                {
                    break;
                }

                // DCL_THREAD_GROUP (155): [opcode, x, y, z]
                if (opcode == 155u && words >= 4u)
                {
                    uint dx = BinaryPrimitives.ReadUInt32LittleEndian(shex[(pos + 4)..]);
                    uint dy = BinaryPrimitives.ReadUInt32LittleEndian(shex[(pos + 8)..]);
                    uint dz = BinaryPrimitives.ReadUInt32LittleEndian(shex[(pos + 12)..]);
                    if (dx > 0 && dy > 0 && dz > 0)
                    {
                        tx = dx;
                        ty = dy;
                        tz = dz;
                    }
                }
                // DCL_UNORDERED_ACCESS_VIEW_STRUCTURED (165)
                else if (opcode == 165u && words >= 4u)
                {
                    int slot = (int)BinaryPrimitives.ReadUInt32LittleEndian(shex[(pos + 8)..]);
                    uint stride = BinaryPrimitives.ReadUInt32LittleEndian(shex[(pos + 12)..]);
                    bool hasCounter = (token & (1u << 23)) != 0;
                    if (hasCounter && !counterSlots.Contains(slot))
                    {
                        counterSlots.Add(slot);
                    }
                    if (!hasRdef)
                    {
                        resources.Add(new ComputeShaderReflectedResource(
                            $"u{slot}",
                            hasCounter ? ComputeShaderResourceKind.CounterStructuredBuffer : ComputeShaderResourceKind.RWStructuredBuffer,
                            slot,
                            1,
                            0,
                            stride));
                    }
                }
                // DCL_UNORDERED_ACCESS_VIEW_RAW (163)
                else if (opcode == 163u && words >= 3u && !hasRdef)
                {
                    int slot = (int)BinaryPrimitives.ReadUInt32LittleEndian(shex[(pos + 8)..]);
                    resources.Add(new ComputeShaderReflectedResource(
                        $"u{slot}",
                        ComputeShaderResourceKind.RWByteAddressBuffer,
                        slot,
                        1,
                        0,
                        0u));
                }
                // DCL_UNORDERED_ACCESS_VIEW_TYPED (156)
                else if (opcode == 156u && words >= 3u && !hasRdef)
                {
                    int slot = (int)BinaryPrimitives.ReadUInt32LittleEndian(shex[(pos + 8)..]);
                    uint dim = (token >> 11) & 0x1Fu;
                    var kind = dim == 1u ? ComputeShaderResourceKind.RWBuffer : ComputeShaderResourceKind.RWTexture;
                    resources.Add(new ComputeShaderReflectedResource($"u{slot}", kind, slot, 1, 0, 0u));
                }
                // DCL_RESOURCE_RAW (161)
                else if (opcode == 161u && words >= 3u && !hasRdef)
                {
                    int slot = (int)BinaryPrimitives.ReadUInt32LittleEndian(shex[(pos + 8)..]);
                    resources.Add(new ComputeShaderReflectedResource(
                        $"t{slot}",
                        ComputeShaderResourceKind.ByteAddressBuffer,
                        slot,
                        1,
                        0,
                        0u));
                }
                // DCL_RESOURCE_STRUCTURED (162)
                else if (opcode == 162u && words >= 4u && !hasRdef)
                {
                    int slot = (int)BinaryPrimitives.ReadUInt32LittleEndian(shex[(pos + 8)..]);
                    uint stride = BinaryPrimitives.ReadUInt32LittleEndian(shex[(pos + 12)..]);
                    resources.Add(new ComputeShaderReflectedResource(
                        $"t{slot}",
                        ComputeShaderResourceKind.StructuredBuffer,
                        slot,
                        1,
                        0,
                        stride));
                }

                pos += (int)words * 4;
            }
        }

        private static ComputeShaderBytecodeReflection ReflectSpirVBytes(
            ReadOnlySpan<byte> spirv,
            ComputeShaderBytecodeFormat format)
        {
            if (spirv.Length < 20 || (spirv.Length & 3) != 0)
            {
                return new ComputeShaderBytecodeReflection(
                    format,
                    null, null, null, null, null, "SPIR-V",
                    Array.Empty<ComputeShaderReflectedResource>(),
                    Array.Empty<int>(),
                    Array.Empty<ComputeShaderGwcsFormatEntry>(),
                    Array.Empty<string>());
            }

            var words = MemoryMarshal.Cast<byte, uint>(spirv);
            if (words[0] != SpirVMagic)
            {
                return new ComputeShaderBytecodeReflection(
                    format,
                    null, null, null, null, null, "SPIR-V",
                    Array.Empty<ComputeShaderReflectedResource>(),
                    Array.Empty<int>(),
                    Array.Empty<ComputeShaderGwcsFormatEntry>(),
                    Array.Empty<string>());
            }

            uint versionWord = words[1];
            string shaderModel = $"SPIR-V {(versionWord >> 16) & 0xFFu}.{(versionWord >> 8) & 0xFFu}";

            uint? tx = null, ty = null, tz = null;
            string? entryPoint = null;
            var names = new Dictionary<uint, string>();
            var bindings = new Dictionary<uint, int>();
            var sets = new Dictionary<uint, int>();
            var nonWritable = new HashSet<uint>();
            var bufferBlocks = new HashSet<uint>();
            var pointerPointee = new Dictionary<uint, uint>();
            var imageTypes = new HashSet<uint>();
            var sampledImageTypes = new HashSet<uint>();
            var samplerTypes = new HashSet<uint>();
            var variables = new List<(uint Id, uint TypeId, uint StorageClass)>();

            int pos = 5;
            while (pos < words.Length)
            {
                uint header = words[pos];
                int wordCount = (int)(header >> 16);
                uint opcode = header & 0xFFFFu;
                if (wordCount <= 0 || pos + wordCount > words.Length)
                {
                    break;
                }

                switch (opcode)
                {
                    case 5u when wordCount >= 3: // OpName
                        names[words[pos + 1]] = ReadSpirVString(words, pos + 2, pos + wordCount);
                        break;
                    case 15u when wordCount >= 4: // OpEntryPoint
                        if (words[pos + 1] == 5u) // ExecutionModel.GLCompute
                        {
                            entryPoint ??= ReadSpirVString(words, pos + 3, pos + wordCount);
                        }
                        break;
                    case 16u when wordCount >= 6 && words[pos + 2] == 17u: // OpExecutionMode LocalSize
                        if (words[pos + 3] > 0 && words[pos + 4] > 0 && words[pos + 5] > 0)
                        {
                            tx = words[pos + 3];
                            ty = words[pos + 4];
                            tz = words[pos + 5];
                        }
                        break;
                    case 25u when wordCount >= 2: // OpTypeImage
                        imageTypes.Add(words[pos + 1]);
                        break;
                    case 26u when wordCount >= 2: // OpTypeSampler
                        samplerTypes.Add(words[pos + 1]);
                        break;
                    case 27u when wordCount >= 2: // OpTypeSampledImage
                        sampledImageTypes.Add(words[pos + 1]);
                        break;
                    case 32u when wordCount >= 4: // OpTypePointer
                        pointerPointee[words[pos + 1]] = words[pos + 3];
                        break;
                    case 59u when wordCount >= 4: // OpVariable
                        variables.Add((words[pos + 2], words[pos + 1], words[pos + 3]));
                        break;
                    case 71u when wordCount >= 3: // OpDecorate
                    {
                        uint target = words[pos + 1];
                        uint decoration = words[pos + 2];
                        if (decoration == 33u && wordCount >= 4) // Binding
                        {
                            bindings[target] = (int)words[pos + 3];
                        }
                        else if (decoration == 34u && wordCount >= 4) // DescriptorSet
                        {
                            sets[target] = (int)words[pos + 3];
                        }
                        else if (decoration == 24u) // NonWritable
                        {
                            nonWritable.Add(target);
                        }
                        else if (decoration == 3u) // BufferBlock
                        {
                            bufferBlocks.Add(target);
                        }
                        break;
                    }
                }

                pos += wordCount;
            }

            var resources = new List<ComputeShaderReflectedResource>();
            foreach (var (id, ptrTypeId, storageClass) in variables)
            {
                if (!bindings.TryGetValue(id, out int binding))
                {
                    continue;
                }

                int set = sets.GetValueOrDefault(id, 0);
                string varName = names.GetValueOrDefault(id, $"binding_{set}_{binding}");
                uint pointee = pointerPointee.GetValueOrDefault(ptrTypeId, 0u);
                bool isReadOnly = nonWritable.Contains(id) || nonWritable.Contains(pointee);

                ComputeShaderResourceKind kind;
                if (storageClass == 12u || (storageClass == 2u && bufferBlocks.Contains(pointee)))
                {
                    kind = isReadOnly
                        ? ComputeShaderResourceKind.StructuredBuffer
                        : ComputeShaderResourceKind.RWStructuredBuffer;
                }
                else if (storageClass == 2u) // Uniform (UBO)
                {
                    kind = ComputeShaderResourceKind.ConstantBuffer;
                }
                else if (storageClass == 0u) // UniformConstant (images/samplers)
                {
                    if (samplerTypes.Contains(pointee))
                    {
                        kind = ComputeShaderResourceKind.Sampler;
                    }
                    else if (sampledImageTypes.Contains(pointee))
                    {
                        kind = ComputeShaderResourceKind.Texture;
                    }
                    else if (imageTypes.Contains(pointee))
                    {
                        kind = isReadOnly ? ComputeShaderResourceKind.Texture : ComputeShaderResourceKind.RWTexture;
                    }
                    else
                    {
                        kind = ComputeShaderResourceKind.Texture;
                    }
                }
                else
                {
                    continue;
                }

                resources.Add(new ComputeShaderReflectedResource(varName, kind, binding, 1, set, 0u));
            }

            return new ComputeShaderBytecodeReflection(
                format,
                tx, ty, tz,
                entryPoint,
                null,
                shaderModel,
                resources,
                Array.Empty<int>(),
                Array.Empty<ComputeShaderGwcsFormatEntry>(),
                Array.Empty<string>());
        }

        private static ComputeShaderBytecodeReflection ReflectWebGpuGwcs(ReadOnlySpan<byte> rawCode)
        {
            if (!TryExtractGwcsWgsl(rawCode, out var entries, out var wgsl))
            {
                return new ComputeShaderBytecodeReflection(
                    ComputeShaderBytecodeFormat.WgslGwcs,
                    null, null, null, null, null, "WGSL",
                    Array.Empty<ComputeShaderReflectedResource>(),
                    Array.Empty<int>(),
                    Array.Empty<ComputeShaderGwcsFormatEntry>(),
                    Array.Empty<string>());
            }

            return ReflectWgslText(wgsl, entries);
        }

        private static ComputeShaderBytecodeReflection ReflectWgslText(
            string wgsl,
            IReadOnlyList<ComputeShaderGwcsFormatEntry> gwcsEntries,
            ComputeShaderBytecodeFormat bytecodeFormat = ComputeShaderBytecodeFormat.WgslGwcs)
        {
            string? sourcePath = null;
            int nl = wgsl.IndexOf('\n');
            string firstLine = nl >= 0 ? wgsl[..nl].Trim() : wgsl.Trim();
            if (firstLine.StartsWith("//", StringComparison.Ordinal))
            {
                string trimmed = firstLine[2..].Trim();
                if (trimmed.EndsWith(".compute", StringComparison.OrdinalIgnoreCase))
                {
                    sourcePath = trimmed;
                }
            }

            uint? tx = null, ty = null, tz = null;
            string? entryPoint = null;
            foreach (Match em in WgslComputeEntryRegex.Matches(wgsl))
            {
                string attrs = em.Groups[1].Value;
                if (!attrs.Contains("@compute", StringComparison.Ordinal))
                {
                    continue;
                }
                entryPoint ??= em.Groups[2].Value;
                if (!tx.HasValue)
                {
                    var wgAttr = WgslWorkgroupSizeRegex.Match(attrs);
                    if (wgAttr.Success && TryParseUInt32(wgAttr.Groups[1].Value, out uint wx))
                    {
                        uint wy = 1u;
                        uint wz = 1u;
                        if ((!wgAttr.Groups[2].Success || TryParseUInt32(wgAttr.Groups[2].Value, out wy))
                            && (!wgAttr.Groups[3].Success || TryParseUInt32(wgAttr.Groups[3].Value, out wz)))
                        {
                            tx = wx;
                            ty = wy;
                            tz = wz;
                        }
                    }
                }
            }

            if (!tx.HasValue)
            {
                var wgMatch = WgslWorkgroupSizeRegex.Match(wgsl);
                if (wgMatch.Success && TryParseUInt32(wgMatch.Groups[1].Value, out uint wx))
                {
                    uint wy = 1u;
                    uint wz = 1u;
                    if ((!wgMatch.Groups[2].Success || TryParseUInt32(wgMatch.Groups[2].Value, out wy))
                        && (!wgMatch.Groups[3].Success || TryParseUInt32(wgMatch.Groups[3].Value, out wz)))
                    {
                        tx = wx;
                        ty = wy;
                        tz = wz;
                    }
                }
            }

            var resources = new List<ComputeShaderReflectedResource>();
            foreach (Match m in WgslVarBindingRegex.Matches(wgsl))
            {
                string attrs = m.Groups[1].Value;
                var groupMatch = WgslGroupAttrRegex.Match(attrs);
                var bindingMatch = WgslBindingAttrRegex.Match(attrs);
                if (!groupMatch.Success || !bindingMatch.Success)
                {
                    continue;
                }

                if (!int.TryParse(groupMatch.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int group)
                    || !int.TryParse(bindingMatch.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int binding))
                {
                    continue;
                }
                string addrSpace = m.Groups[2].Value.Trim();
                string varName = m.Groups[3].Value.Trim();
                string typeDecl = m.Groups[4].Value.Trim();

                string? format = null;
                ComputeShaderResourceKind kind;
                if (addrSpace.StartsWith("uniform", StringComparison.Ordinal))
                {
                    kind = ComputeShaderResourceKind.ConstantBuffer;
                }
                else if (addrSpace.StartsWith("storage", StringComparison.Ordinal))
                {
                    kind = addrSpace.Contains("read_write", StringComparison.Ordinal)
                        ? ComputeShaderResourceKind.RWStructuredBuffer
                        : ComputeShaderResourceKind.StructuredBuffer;
                }
                else if (typeDecl.StartsWith("texture_storage_", StringComparison.Ordinal))
                {
                    kind = ComputeShaderResourceKind.RWTexture;
                    int lt = typeDecl.IndexOf('<');
                    int comma = lt >= 0 ? typeDecl.IndexOf(',', lt + 1) : -1;
                    if (lt >= 0 && comma > lt + 1)
                    {
                        format = typeDecl[(lt + 1)..comma].Trim();
                    }
                }
                else if (typeDecl.StartsWith("texture_", StringComparison.Ordinal))
                {
                    kind = ComputeShaderResourceKind.Texture;
                }
                else if (typeDecl.StartsWith("sampler", StringComparison.Ordinal))
                {
                    kind = ComputeShaderResourceKind.Sampler;
                }
                else
                {
                    kind = ComputeShaderResourceKind.Unknown;
                }

                if (format == null && kind == ComputeShaderResourceKind.RWTexture && gwcsEntries.Count > 0)
                {
                    for (int e = 0; e < gwcsEntries.Count; e++)
                    {
                        var entry = gwcsEntries[e];
                        int entryGroup = (int)((entry.EncodedBindPoint >> 16) & 0xFFu);
                        if (entry.BindingSlot == binding && entryGroup == group)
                        {
                            format = entry.FormatName;
                            break;
                        }
                    }
                }

                resources.Add(new ComputeShaderReflectedResource(varName, kind, binding, 1, group, 0u, format));
            }

            return new ComputeShaderBytecodeReflection(
                bytecodeFormat,
                tx, ty, tz,
                entryPoint,
                sourcePath,
                "WGSL",
                resources,
                Array.Empty<int>(),
                gwcsEntries,
                Array.Empty<string>());
        }

        private static bool TryParseUInt32(string text, out uint value) =>
            uint.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out value);

        private static ComputeShaderBytecodeReflection ReflectGlslSource(string glsl)
        {
            uint? tx = null, ty = null, tz = null;
            var localMatch = GlslLocalSizeRegex.Match(glsl);
            if (localMatch.Success && TryParseUInt32(localMatch.Groups[1].Value, out uint lx))
            {
                uint ly = 1u;
                uint lz = 1u;
                if ((!localMatch.Groups[2].Success || TryParseUInt32(localMatch.Groups[2].Value, out ly))
                    && (!localMatch.Groups[3].Success || TryParseUInt32(localMatch.Groups[3].Value, out lz)))
                {
                    tx = lx;
                    ty = ly;
                    tz = lz;
                }
            }

            var verMatch = GlslVersionRegex.Match(glsl);
            string shaderModel = verMatch.Success ? $"GLSL {verMatch.Groups[1].Value.Trim()}" : "GLSL";

            var resources = new List<ComputeShaderReflectedResource>();
            foreach (Match m in GlslBufferRegex.Matches(glsl))
            {
                if (!int.TryParse(m.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int binding))
                {
                    continue;
                }
                bool isReadOnly = m.Groups[2].Value.Contains("readonly", StringComparison.Ordinal);
                string name = m.Groups[3].Value;
                resources.Add(new ComputeShaderReflectedResource(
                    name,
                    isReadOnly ? ComputeShaderResourceKind.StructuredBuffer : ComputeShaderResourceKind.RWStructuredBuffer,
                    binding,
                    1,
                    0,
                    0u));
            }

            foreach (Match m in GlslImageRegex.Matches(glsl))
            {
                if (!int.TryParse(m.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int binding))
                {
                    continue;
                }
                string name = m.Groups[2].Value;
                resources.Add(new ComputeShaderReflectedResource(name, ComputeShaderResourceKind.RWTexture, binding, 1, 0, 0u));
            }

            foreach (Match m in GlslAtomicCounterRegex.Matches(glsl))
            {
                int binding = 0;
                if (m.Groups[1].Success)
                {
                    var bindMatch = GlslBindingNumberRegex.Match(m.Groups[1].Value);
                    if (bindMatch.Success && !int.TryParse(bindMatch.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out binding))
                    {
                        continue;
                    }
                }
                resources.Add(new ComputeShaderReflectedResource(
                    m.Groups[2].Value,
                    ComputeShaderResourceKind.CounterStructuredBuffer,
                    binding,
                    1,
                    0,
                    4u));
            }

            return new ComputeShaderBytecodeReflection(
                ComputeShaderBytecodeFormat.Glsl,
                tx, ty, tz,
                "main",
                null,
                shaderModel,
                resources,
                Array.Empty<int>(),
                Array.Empty<ComputeShaderGwcsFormatEntry>(),
                Array.Empty<string>());
        }

        private static ComputeShaderBytecodeReflection ReflectMetalSource(string msl)
        {
            uint? tx = null, ty = null, tz = null;
            var ntMatch = MetalNumThreadsRegex.Match(msl);
            if (ntMatch.Success
                && TryParseUInt32(ntMatch.Groups[1].Value, out uint mx)
                && TryParseUInt32(ntMatch.Groups[2].Value, out uint my)
                && TryParseUInt32(ntMatch.Groups[3].Value, out uint mz))
            {
                tx = mx;
                ty = my;
                tz = mz;
            }

            var entryMatch = MetalKernelEntryRegex.Match(msl);
            string? entry = entryMatch.Success ? entryMatch.Groups[1].Value : null;

            return new ComputeShaderBytecodeReflection(
                ComputeShaderBytecodeFormat.MetalMsl,
                tx, ty, tz,
                entry,
                null,
                "Metal MSL",
                Array.Empty<ComputeShaderReflectedResource>(),
                Array.Empty<int>(),
                Array.Empty<ComputeShaderGwcsFormatEntry>(),
                Array.Empty<string>());
        }

        private static ComputeShaderDisassemblyResult DisassembleSpirVOrSmolV(
            ReadOnlySpan<byte> raw,
            ComputeShaderBytecodeFormat format,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (!TryDecodeSpirVPayload(raw, ComputeShaderRenderer.Vulkan, out var spirvBytes, out var detectedFormat, out var decodeError))
            {
                return new ComputeShaderDisassemblyResult(
                    false,
                    format,
                    $"// SPIR-V decode error: {decodeError}",
                    decodeError);
            }

            cancellationToken.ThrowIfCancellationRequested();

            try
            {
                using var ms = new ReadOnlyMemoryStream(spirvBytes);
                var module = SpirV.Module.ReadFrom(ms);
                cancellationToken.ThrowIfCancellationRequested();
                var disassembler = new SpirV.Disassembler();
                string text = NormalizeLineEndings(disassembler.Disassemble(module, SpirV.DisassemblyOptions.Default));
                return new ComputeShaderDisassemblyResult(true, detectedFormat, text);
            }
            catch (Exception ex)
            {
                return new ComputeShaderDisassemblyResult(
                    false,
                    detectedFormat,
                    $"// SPIR-V disassembly failed: {ex.Message}",
                    ex.Message);
            }
        }

        private static bool IsMetalWrappedBinary(ReadOnlySpan<byte> raw)
        {
            if (raw.Length < 8 || BinaryPrimitives.ReadUInt32LittleEndian(raw) != MetalHeaderFourCc)
            {
                return false;
            }

            int pos = 4;
            while (pos < raw.Length && raw[pos] == 0)
            {
                pos++;
            }
            if (pos + 4 <= raw.Length)
            {
                uint inner = BinaryPrimitives.ReadUInt32LittleEndian(raw[pos..]);
                if (inner is MetalLibMagic or LlvmBitcodeMagic or LlvmBitcodeWrapperMagic)
                {
                    return true;
                }
            }

            int offset = BinaryPrimitives.ReadInt32LittleEndian(raw[4..]);
            if (offset >= 8 && offset + 4 <= raw.Length)
            {
                uint atOffset = BinaryPrimitives.ReadUInt32LittleEndian(raw[offset..]);
                if (atOffset is MetalLibMagic or LlvmBitcodeMagic or LlvmBitcodeWrapperMagic)
                {
                    return true;
                }
            }

            return false;
        }

        internal static string ExtractMetalSourceText(ReadOnlySpan<byte> raw)
        {
            if (raw.Length >= 8 && BinaryPrimitives.ReadUInt32LittleEndian(raw) == MetalHeaderFourCc)
            {
                int offset = BinaryPrimitives.ReadInt32LittleEndian(raw[4..]);
                if (offset >= 8 && offset < raw.Length)
                {
                    // Unity Metal binary wrapper format: 0xF00DCAFE + int32 offset -> null-terminated entry name + MSL source.
                    int nul = raw[offset..].IndexOf((byte)0);
                    if (nul > 0 && offset + nul + 1 < raw.Length)
                    {
                        bool looksAsciiName = true;
                        for (int i = 0; i < nul; i++)
                        {
                            byte b = raw[offset + i];
                            if (b < 32 || b > 126)
                            {
                                looksAsciiName = false;
                                break;
                            }
                        }
                        if (looksAsciiName)
                        {
                            return Utf8NoBom.GetString(raw[(offset + nul + 1)..]).TrimEnd('\0');
                        }
                    }
                }

                int pos = 4;
                while (pos < raw.Length && raw[pos] == 0)
                {
                    pos++;
                }
                return Utf8NoBom.GetString(raw[pos..]).TrimEnd('\0');
            }

            return Utf8NoBom.GetString(raw).TrimEnd('\0');
        }

        private static bool TryInspectFromTypeTree(
            Object asset,
            string fallbackName,
            int[] rawVersion,
            int[] effectiveVersion,
            long totalPayloadBytes,
            out ComputeShaderInspectionReport report,
            out ComputeShaderDiagnostic? fallbackError)
        {
            report = default!;
            fallbackError = null;
            try
            {
                var root = asset.ToType();
                if (root == null)
                {
                    return false;
                }

                string name = GetString(root, "m_Name") ?? fallbackName;
                var diagnostics = new List<ComputeShaderDiagnostic>
                {
                    new(
                        ComputeShaderDiagnosticSeverity.Info,
                        "ComputeShaderTypeTreeFallbackUsed",
                        $"ComputeShader '{name}' was parsed using embedded TypeTree metadata.")
                };

                var variantsObj = GetList(root, "variants");
                var variants = new List<ComputeShaderVariantReport>(variantsObj.Count);

                foreach (var vItem in variantsObj)
                {
                    if (vItem is not OrderedDictionary vDict)
                    {
                        continue;
                    }

                    int rawRenderer = GetInt(vDict, "targetRenderer");
                    var renderer = (ComputeShaderRenderer)rawRenderer;
                    int targetLevel = GetInt(vDict, "targetLevel");
                    bool resolved = vDict.Contains("resourcesResolved") ? GetBool(vDict, "resourcesResolved") : true;

                    var cbList = GetList(vDict, "constantBuffers");
                    var cbs = new ComputeShaderConstantBufferReport[cbList.Count];
                    var cbByName = new Dictionary<string, ComputeShaderConstantBufferReport>(cbList.Count, StringComparer.Ordinal);
                    for (int c = 0; c < cbList.Count; c++)
                    {
                        var cbDict = cbList[c] as OrderedDictionary;
                        string cbName = cbDict != null ? (GetString(cbDict, "name") ?? string.Empty) : string.Empty;
                        int byteSize = cbDict != null ? GetInt(cbDict, "byteSize") : 0;
                        var paramList = cbDict != null ? GetList(cbDict, "params") : Array.Empty<object>();
                        var parameters = new ComputeShaderParamReport[paramList.Count];
                        for (int p = 0; p < paramList.Count; p++)
                        {
                            var pDict = paramList[p] as OrderedDictionary;
                            string pName = pDict != null ? (GetString(pDict, "name") ?? string.Empty) : string.Empty;
                            int pRawType = pDict != null ? GetInt(pDict, "type") : 0;
                            var pType = Enum.IsDefined((ComputeShaderParamType)pRawType)
                                ? (ComputeShaderParamType)pRawType
                                : ComputeShaderParamType.Float;
                            parameters[p] = new ComputeShaderParamReport(
                                pName,
                                pType,
                                pRawType,
                                pDict != null ? GetUInt(pDict, "offset") : 0u,
                                pDict != null ? GetUInt(pDict, "arraySize") : 0u,
                                pDict != null ? GetUInt(pDict, "rowCount") : 0u,
                                pDict != null ? GetUInt(pDict, "colCount") : 0u);
                        }
                        cbs[c] = new ComputeShaderConstantBufferReport(c, cbName, byteSize, parameters);
                        cbByName.TryAdd(cbName, cbs[c]);
                    }

                    var kernelsList = GetList(vDict, "kernels");
                    var finalizedParents = new List<ComputeShaderKernelParentReport>(kernelsList.Count);
                    foreach (var kItem in kernelsList)
                    {
                        if (kItem is not OrderedDictionary kDict)
                        {
                            continue;
                        }

                        if (kDict.Contains("uniqueVariants"))
                        {
                            string parentName = GetString(kDict, "name") ?? string.Empty;
                            var uvList = GetList(kDict, "uniqueVariants");
                            var uniqueVariants = new RawKernelVariant[uvList.Count];
                            for (int u = 0; u < uvList.Count; u++)
                            {
                                uniqueVariants[u] = ReadKernelFromTypeTree(parentName, uvList[u] as OrderedDictionary);
                            }

                            var globalKws = GetStringList(kDict, "globalKeywords");
                            var localKws = GetStringList(kDict, "localKeywords");
                            var dynamicKws = GetStringList(kDict, "dynamicKeywords");
                            var validKws = GetStringList(kDict, "validKeywords");
                            var invalidKws = GetStringList(kDict, "invalidKeywords");

                            var aliases = new List<ComputeShaderVariantAlias>();
                            if (kDict.Contains("variantIndices"))
                            {
                                foreach (var pairObj in GetList(kDict, "variantIndices"))
                                {
                                    if (pairObj is KeyValuePair<object, object> kv)
                                    {
                                        string key = kv.Key?.ToString() ?? string.Empty;
                                        uint idx = Convert.ToUInt32(kv.Value, CultureInfo.InvariantCulture);
                                        aliases.Add(new ComputeShaderVariantAlias(key, SplitKeywordString(key), idx));
                                    }
                                    else if (pairObj is OrderedDictionary pairDict)
                                    {
                                        string key = GetString(pairDict, "first") ?? string.Empty;
                                        uint idx = GetUInt(pairDict, "second");
                                        aliases.Add(new ComputeShaderVariantAlias(key, SplitKeywordString(key), idx));
                                    }
                                }
                            }
                            else
                            {
                                for (int u = 0; u < uniqueVariants.Length; u++)
                                {
                                    string key = uniqueVariants[u].CacheKey;
                                    aliases.Add(new ComputeShaderVariantAlias(key, SplitKeywordString(key), (uint)u));
                                }
                            }

                            var rawParent = new RawKernelParent(
                                parentName,
                                globalKws,
                                localKws,
                                dynamicKws,
                                validKws,
                                invalidKws,
                                aliases.ToArray(),
                                uniqueVariants);
                            finalizedParents.Add(FinalizeKernelParent(renderer, rawParent, cbs, cbByName));
                        }
                        else
                        {
                            string kName = GetString(kDict, "name") ?? string.Empty;
                            var single = ReadKernelFromTypeTree(kName, kDict);
                            var rawParent = new RawKernelParent(
                                kName,
                                Array.Empty<string>(),
                                Array.Empty<string>(),
                                Array.Empty<string>(),
                                Array.Empty<string>(),
                                Array.Empty<string>(),
                                Array.Empty<ComputeShaderVariantAlias>(),
                                [single]);
                            finalizedParents.Add(FinalizeKernelParent(renderer, rawParent, cbs, cbByName));
                        }
                    }

                    TryMapRendererToPlatform(renderer, out var platform);
                    variants.Add(new ComputeShaderVariantReport(
                        renderer,
                        rawRenderer,
                        platform,
                        targetLevel,
                        resolved,
                        cbs,
                        finalizedParents));
                }

                if (variants.Count == 0)
                {
                    diagnostics.Add(new ComputeShaderDiagnostic(
                        ComputeShaderDiagnosticSeverity.Info,
                        "ComputeShaderHasNoCompiledVariants",
                        $"ComputeShader '{name}' has 0 compiled variants (include-only or stripped asset)."));
                }

                report = new ComputeShaderInspectionReport(
                    Success: true,
                    name,
                    rawVersion,
                    effectiveVersion,
                    ParsedWithTypeTreeFallback: true,
                    BytesConsumed: totalPayloadBytes,
                    TotalPayloadBytes: totalPayloadBytes,
                    TrailingBytes: 0L,
                    Variants: variants,
                    Diagnostics: diagnostics);
                return true;
            }
            catch (Exception ex)
            {
                fallbackError = new ComputeShaderDiagnostic(
                    ComputeShaderDiagnosticSeverity.Warning,
                    "ComputeShaderTypeTreeFallbackFailed",
                    $"Embedded TypeTree fallback failed for ComputeShader '{fallbackName}': {ex.Message}");
                return false;
            }
        }

        private static RawKernelVariant ReadKernelFromTypeTree(string kernelName, OrderedDictionary? dict)
        {
            if (dict == null)
            {
                return new RawKernelVariant(
                    kernelName,
                    string.Empty,
                    Array.Empty<uint>(),
                    Array.Empty<RawResource>(),
                    Array.Empty<RawResource>(),
                    Array.Empty<RawBuiltinSampler>(),
                    Array.Empty<RawResource>(),
                    Array.Empty<RawResource>(),
                    ReadOnlyMemory<byte>.Empty,
                    Array.Empty<uint>(),
                    0L);
            }

            string cacheKey = GetString(dict, "cacheKey") ?? string.Empty;
            var cbIndices = GetUIntList(dict, "cbVariantIndices");
            var cbs = ReadResourcesFromTypeTree(dict, "cbs");
            var textures = ReadResourcesFromTypeTree(dict, "textures");
            var inBuffers = ReadResourcesFromTypeTree(dict, "inBuffers");
            var outBuffers = ReadResourcesFromTypeTree(dict, "outBuffers");

            var samplerList = GetList(dict, "builtinSamplers");
            var samplers = new RawBuiltinSampler[samplerList.Count];
            for (int i = 0; i < samplerList.Count; i++)
            {
                if (samplerList[i] is OrderedDictionary sDict)
                {
                    if (sDict.Contains("m_Binding") && sDict["m_Binding"] is OrderedDictionary bDict)
                    {
                        uint enc = GetUInt(bDict, "m_EncodedData");
                        int slot = unchecked((int)GetUInt(bDict, "m_Slot", 0xFFFFFFFFu));
                        uint extra = GetUInt(bDict, "m_ExtraData");
                        samplers[i] = new RawBuiltinSampler(GetUInt(sDict, "sampler"), slot, enc, extra);
                    }
                    else
                    {
                        samplers[i] = new RawBuiltinSampler(GetUInt(sDict, "sampler"), GetInt(sDict, "bindPoint"));
                    }
                }
            }

            byte[] codeBytes = GetBytes(dict, "code");
            uint[] threads = GetUIntList(dict, "threadGroupSize");
            long requirements = GetLong(dict, "requirements");

            return new RawKernelVariant(
                kernelName,
                cacheKey,
                cbIndices,
                cbs,
                textures,
                samplers,
                inBuffers,
                outBuffers,
                codeBytes,
                threads,
                requirements);
        }

        private static RawResource[] ReadResourcesFromTypeTree(OrderedDictionary parent, string key)
        {
            var list = GetList(parent, key);
            if (list.Count == 0)
            {
                return Array.Empty<RawResource>();
            }
            var result = new RawResource[list.Count];
            for (int i = 0; i < list.Count; i++)
            {
                if (list[i] is not OrderedDictionary rDict)
                {
                    result[i] = new RawResource(string.Empty, string.Empty, -1, -1, -1, -1, 0);
                    continue;
                }
                string name = GetString(rDict, "name") ?? string.Empty;
                string genName = GetString(rDict, "generatedName") ?? string.Empty;
                int bindPoint;
                uint bindingEncodedData = 0u;
                uint bindingExtraData = 0u;
                if (rDict.Contains("m_Binding") && rDict["m_Binding"] is OrderedDictionary bDict)
                {
                    bindingEncodedData = GetUInt(bDict, "m_EncodedData");
                    bindPoint = unchecked((int)GetUInt(bDict, "m_Slot", 0xFFFFFFFFu));
                    bindingExtraData = GetUInt(bDict, "m_ExtraData");
                }
                else
                {
                    bindPoint = GetInt(rDict, "bindPoint", -1);
                }
                int secondary;
                if (rDict.Contains("m_SamplerBinding") && rDict["m_SamplerBinding"] is OrderedDictionary sbDict)
                {
                    secondary = unchecked((int)GetUInt(sbDict, "m_Slot", 0xFFFFFFFFu));
                }
                else
                {
                    secondary = rDict.Contains("samplerBindPoint")
                        ? GetInt(rDict, "samplerBindPoint", -1)
                        : rDict.Contains("secondaryBindPoint")
                            ? GetInt(rDict, "secondaryBindPoint", -1)
                            : -1;
                }
                int counterOffset = -1;
                if (rDict.Contains("counter") && rDict["counter"] is OrderedDictionary cDict)
                {
                    secondary = GetInt(cDict, "bindpoint", -1);
                    counterOffset = GetInt(cDict, "offset", -1);
                }
                int texDim = rDict.Contains("texDimension") ? GetInt(rDict, "texDimension", -1) : -1;
                int resType = rDict.Contains("resType") ? GetInt(rDict, "resType", 0) : 0;
                uint samplerEnc = rDict.Contains("m_SamplerBinding") && rDict["m_SamplerBinding"] is OrderedDictionary sEncDict
                    ? GetUInt(sEncDict, "m_EncodedData")
                    : 0u;
                uint samplerExtra = rDict.Contains("m_SamplerBinding") && rDict["m_SamplerBinding"] is OrderedDictionary sExtDict
                    ? GetUInt(sExtDict, "m_ExtraData")
                    : 0u;
                result[i] = new RawResource(name, genName, bindPoint, secondary, counterOffset, texDim, resType, bindingEncodedData, bindingExtraData, samplerEnc, samplerExtra);
            }
            return result;
        }

        private static ComputeShaderBuiltinSamplerReport DecodeBuiltinSampler(
            ComputeShaderRenderer renderer,
            uint rawSampler,
            int rawBindPoint,
            uint bindingEncodedData = 0u,
            uint bindingExtraData = 0u)
        {
            var decoded = DecodeBindPoint(renderer, rawBindPoint);
            if (bindingEncodedData != 0u && decoded.BindingFlags == 0u)
            {
                decoded = decoded with { BindingFlags = bindingEncodedData };
            }
            int filter = (int)(rawSampler & 0x3u);
            int wrapU = (int)((rawSampler >> 2) & 0x3u);
            int wrapV = (int)((rawSampler >> 4) & 0x3u);
            int wrapW = (int)((rawSampler >> 6) & 0x3u);
            int compare = (int)((rawSampler >> 8) & 0xFu);

            string filterName = filter switch
            {
                0 => "Point",
                1 => "Linear",
                2 => "Trilinear",
                _ => "Linear"
            };
            static string WrapName(int w) => w switch
            {
                0 => "Repeat",
                1 => "Clamp",
                2 => "Mirror",
                3 => "MirrorOnce",
                _ => "Clamp"
            };

            string wrapSuffix = (wrapU == wrapV && wrapV == wrapW)
                ? WrapName(wrapU)
                : $"{WrapName(wrapU)}U{WrapName(wrapV)}V{WrapName(wrapW)}W";
            string prefix = compare != 0 ? "sampler_Compare" : "sampler_";

            return new ComputeShaderBuiltinSamplerReport(
                rawSampler,
                rawBindPoint,
                decoded,
                filter,
                wrapU,
                wrapV,
                wrapW,
                compare,
                prefix + filterName + wrapSuffix)
            {
                BindingEncodedData = bindingEncodedData,
                BindingExtraData = bindingExtraData
            };
        }

        private static ComputeShaderReflectedResource? FindReflectedResource(
            IReadOnlyList<ComputeShaderReflectedResource> resources,
            string name,
            string generatedName,
            int slot,
            bool isOutput)
        {
            ComputeShaderReflectedResource? bySlot = null;
            for (int i = 0; i < resources.Count; i++)
            {
                var r = resources[i];
                bool matchesDirection = isOutput
                    ? r.Kind is ComputeShaderResourceKind.RWStructuredBuffer
                        or ComputeShaderResourceKind.AppendStructuredBuffer
                        or ComputeShaderResourceKind.ConsumeStructuredBuffer
                        or ComputeShaderResourceKind.CounterStructuredBuffer
                        or ComputeShaderResourceKind.RWByteAddressBuffer
                        or ComputeShaderResourceKind.RWBuffer
                        or ComputeShaderResourceKind.RWTexture
                    : r.Kind is ComputeShaderResourceKind.StructuredBuffer
                        or ComputeShaderResourceKind.ByteAddressBuffer
                        or ComputeShaderResourceKind.Buffer
                        or ComputeShaderResourceKind.RayTracingAccelerationStructure;

                if (!matchesDirection)
                {
                    continue;
                }

                if ((!string.IsNullOrEmpty(name) && string.Equals(r.Name, name, StringComparison.Ordinal)) ||
                    (!string.IsNullOrEmpty(generatedName) && string.Equals(r.Name, generatedName, StringComparison.Ordinal)))
                {
                    return r;
                }

                if (bySlot == null && slot >= 0 && r.BindPoint == slot)
                {
                    bySlot = r;
                }
            }
            return bySlot;
        }

        private static VersionSchema ResolveVersionSchema(int[] version, SerializedFileFormatVersion? formatVersion = null)
        {
            bool atLeast5_1 = IsVersionAtLeast(version, 5, 1);
            bool atLeast5_3 = IsVersionAtLeast(version, 5, 3);
            bool atLeast5_4 = IsVersionAtLeast(version, 5, 4);
            bool atLeast2018_1 = IsVersionAtLeast(version, 2018, 1);
            bool atLeast2018_2 = IsVersionAtLeast(version, 2018, 2);
            bool atLeast2020_1 = IsVersionAtLeast(version, 2020, 1);
            bool atLeast2021_1 = IsVersionAtLeast(version, 2021, 1);
            bool atLeast2022_1 = IsVersionAtLeast(version, 2022, 1);
            bool atLeast6000_3 = IsVersionAtLeast(version, 6000, 3);
            bool isFormat28OrUnity7000 = formatVersion is >= SerializedFileFormatVersion.SharedTypeTrees
                || IsVersionAtLeast(version, 7000, 0);
            bool isFormat26OrUnity6000_7 = !isFormat28OrUnity7000
                && (formatVersion == (SerializedFileFormatVersion)26 || IsVersionAtLeast(version, 6000, 7));

            ResourceBinaryLayout resLayout;
            int samplerBindingBytes = 4;
            if (isFormat28OrUnity7000)
            {
                resLayout = ResourceBinaryLayout.Binding12AndDimension;
                samplerBindingBytes = 12;
            }
            else if (isFormat26OrUnity6000_7)
            {
                resLayout = ResourceBinaryLayout.Binding8DimensionAndResType;
                samplerBindingBytes = 8;
            }
            else if (atLeast6000_3)
            {
                resLayout = ResourceBinaryLayout.SamplerDimensionAndResType;
            }
            else if (atLeast2018_2)
            {
                resLayout = ResourceBinaryLayout.SamplerAndDimension;
            }
            else if (atLeast2018_1)
            {
                resLayout = ResourceBinaryLayout.NameGeneratedBindPointOnly;
            }
            else if (atLeast5_3)
            {
                resLayout = ResourceBinaryLayout.CounterStruct;
            }
            else if (atLeast5_1)
            {
                resLayout = ResourceBinaryLayout.SecondaryBindPoint;
            }
            else
            {
                resLayout = ResourceBinaryLayout.NameAndBindPointOnly;
            }

            return new VersionSchema(
                ResourceLayout: resLayout,
                HasBuiltinSamplers: atLeast5_4 || isFormat26OrUnity6000_7 || isFormat28OrUnity7000,
                BuiltinSamplerBindingBytes: samplerBindingBytes,
                HasThreadGroupSize: atLeast5_4 || isFormat26OrUnity6000_7 || isFormat28OrUnity7000,
                HasResourcesResolved: atLeast5_3 || isFormat26OrUnity6000_7 || isFormat28OrUnity7000,
                IsKernelParentModel: atLeast2020_1 || isFormat26OrUnity6000_7 || isFormat28OrUnity7000,
                HasCacheKeyOnKernel: atLeast2020_1 && !atLeast2022_1 && !isFormat26OrUnity6000_7 && !isFormat28OrUnity7000,
                HasCbVariantIndices: atLeast2020_1 || isFormat26OrUnity6000_7 || isFormat28OrUnity7000,
                HasRequirements: atLeast2021_1 || isFormat26OrUnity6000_7 || isFormat28OrUnity7000,
                HasVariantIndicesMap: atLeast2022_1 || isFormat26OrUnity6000_7 || isFormat28OrUnity7000,
                HasAssetGuidTrailer: isFormat28OrUnity7000);
        }

        private static bool IsVersionAtLeast(int[] ver, int major, int minor) =>
            ver.Length > 0 && (ver[0] > major || (ver[0] == major && (ver.Length > 1 ? ver[1] : 0) >= minor));

        private static string FormatVersion(int[] ver) =>
            ver.Length == 0 ? "unknown" : string.Join(".", ver);

        private static ComputeShaderInspectionReport BuildErrorReport(
            string name,
            int[] rawVersion,
            int[] effectiveVersion,
            long totalPayloadBytes,
            string code,
            string message,
            long? streamOffset) =>
            new(
                Success: false,
                name,
                rawVersion,
                effectiveVersion,
                ParsedWithTypeTreeFallback: false,
                BytesConsumed: streamOffset ?? 0L,
                TotalPayloadBytes: totalPayloadBytes,
                TrailingBytes: totalPayloadBytes,
                Variants: Array.Empty<ComputeShaderVariantReport>(),
                Diagnostics:
                [
                    new ComputeShaderDiagnostic(ComputeShaderDiagnosticSeverity.Error, code, message, streamOffset)
                ]);

        private static string ReadAlignedStringChecked(EndianBinaryReader reader, long streamEnd)
        {
            long fieldOffset = reader.Position;
            if (streamEnd - fieldOffset < sizeof(int))
            {
                throw new EndOfStreamException($"Unexpected end of ComputeShader stream while reading string length at offset {fieldOffset}.");
            }
            int len = reader.ReadInt32();
            if (len < 0 || len > streamEnd - reader.Position)
            {
                throw new ComputeShaderFormatException(fieldOffset, $"Invalid ComputeShader string length ({len}) at offset {fieldOffset}.");
            }
            if (len == 0)
            {
                return string.Empty;
            }
            byte[] bytes = reader.ReadBytes(len);
            if (bytes.Length != len)
            {
                throw new EndOfStreamException($"Unexpected end of ComputeShader stream while reading string bytes at offset {fieldOffset}.");
            }
            reader.AlignStream();
            return Utf8NoBom.GetString(bytes);
        }

        private static string[] ReadStringArrayChecked(EndianBinaryReader reader, long streamEnd)
        {
            int count = ReadCount(reader, streamEnd, sizeof(int));
            if (count == 0)
            {
                return Array.Empty<string>();
            }
            var items = new string[count];
            for (int i = 0; i < count; i++)
            {
                items[i] = ReadAlignedStringChecked(reader, streamEnd);
            }
            return items;
        }

        private static T[] ReadArray<T>(EndianBinaryReader reader, long streamEnd, int minimumItemBytes, Func<EndianBinaryReader, T> read)
        {
            int count = ReadCount(reader, streamEnd, minimumItemBytes);
            if (count == 0)
            {
                return Array.Empty<T>();
            }
            var items = new T[count];
            for (int i = 0; i < count; i++)
            {
                items[i] = read(reader);
            }
            return items;
        }

        private static int ReadCount(EndianBinaryReader reader, long streamEnd, int minimumItemBytes)
        {
            long fieldOffset = reader.Position;
            if (streamEnd - fieldOffset < sizeof(int))
            {
                throw new EndOfStreamException($"Unexpected end of ComputeShader stream at offset {fieldOffset}.");
            }
            int count = reader.ReadInt32();
            long remaining = streamEnd - reader.Position;
            if (count < 0 || (long)count * Math.Max(1, minimumItemBytes) > remaining)
            {
                throw new ComputeShaderFormatException(fieldOffset, $"Invalid ComputeShader array length ({count}) at offset {fieldOffset}.");
            }
            return count;
        }

        private static string[] SplitKeywordString(string key)
        {
            if (string.IsNullOrWhiteSpace(key))
            {
                return Array.Empty<string>();
            }
            return key.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        }

        private static string ReadNullTerminatedAscii(ReadOnlySpan<byte> data, uint offset)
        {
            if (offset >= (uint)data.Length)
            {
                return string.Empty;
            }
            var slice = data[(int)offset..];
            int nul = slice.IndexOf((byte)0);
            return Encoding.ASCII.GetString(nul >= 0 ? slice[..nul] : slice);
        }

        private static string ReadSpirVString(ReadOnlySpan<uint> words, int startWord, int endWord)
        {
            if (startWord >= endWord)
            {
                return string.Empty;
            }
            var bytes = MemoryMarshal.AsBytes(words.Slice(startWord, endWord - startWord));
            int nul = bytes.IndexOf((byte)0);
            return Utf8NoBom.GetString(nul >= 0 ? bytes[..nul] : bytes);
        }

        private static ComputeShaderResourceKind InferCounterKindFromName(string name)
        {
            if (name.Contains("Consume", StringComparison.OrdinalIgnoreCase))
            {
                return ComputeShaderResourceKind.ConsumeStructuredBuffer;
            }
            if (name.Contains("Append", StringComparison.OrdinalIgnoreCase))
            {
                return ComputeShaderResourceKind.AppendStructuredBuffer;
            }
            return ComputeShaderResourceKind.CounterStructuredBuffer;
        }

        private static bool LooksLikeCounterOrAppendBuffer(string name) =>
            name.Contains("Append", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Consume", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Counter", StringComparison.OrdinalIgnoreCase);

        private static bool LooksLikeIndirectArgsBuffer(string name) =>
            name.Contains("Indirect", StringComparison.OrdinalIgnoreCase)
            || name.Contains("DrawArgs", StringComparison.OrdinalIgnoreCase)
            || name.Contains("DispatchArgs", StringComparison.OrdinalIgnoreCase)
            || name.EndsWith("Args", StringComparison.OrdinalIgnoreCase);

        private static bool LooksLikeRawByteAddressBuffer(string name) =>
            name.Contains("ByteAddress", StringComparison.OrdinalIgnoreCase)
            || name.Contains("RawBuffer", StringComparison.OrdinalIgnoreCase);

        private static string NormalizeLineEndings(string text) =>
            text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');

        private static IList GetList(OrderedDictionary dict, string key)
        {
            if (!dict.Contains(key) || dict[key] is not IList list)
            {
                return Array.Empty<object>();
            }
            if (list is TypeTreeZeroByteCollection zb)
            {
                throw new InvalidDataException($"ComputeShader TypeTree field '{key}' is an unmaterializable zero-byte collection ({zb.Count} elements).");
            }
            return list;
        }

        private static string? GetString(OrderedDictionary dict, string key) =>
            dict.Contains(key) ? dict[key]?.ToString() : null;

        private static int GetInt(OrderedDictionary dict, string key, int defaultValue = 0) =>
            dict.Contains(key) && dict[key] != null ? Convert.ToInt32(dict[key], CultureInfo.InvariantCulture) : defaultValue;

        private static uint GetUInt(OrderedDictionary dict, string key, uint defaultValue = 0u) =>
            dict.Contains(key) && dict[key] != null ? Convert.ToUInt32(dict[key], CultureInfo.InvariantCulture) : defaultValue;

        private static long GetLong(OrderedDictionary dict, string key, long defaultValue = 0L) =>
            dict.Contains(key) && dict[key] != null ? Convert.ToInt64(dict[key], CultureInfo.InvariantCulture) : defaultValue;

        private static bool GetBool(OrderedDictionary dict, string key, bool defaultValue = false) =>
            dict.Contains(key) && dict[key] != null ? Convert.ToBoolean(dict[key], CultureInfo.InvariantCulture) : defaultValue;

        private static string[] GetStringList(OrderedDictionary dict, string key)
        {
            var list = GetList(dict, key);
            if (list.Count == 0)
            {
                return Array.Empty<string>();
            }
            var arr = new string[list.Count];
            for (int i = 0; i < list.Count; i++)
            {
                arr[i] = list[i]?.ToString() ?? string.Empty;
            }
            return arr;
        }

        private static uint[] GetUIntList(OrderedDictionary dict, string key)
        {
            var list = GetList(dict, key);
            if (list.Count == 0)
            {
                return Array.Empty<uint>();
            }
            var arr = new uint[list.Count];
            for (int i = 0; i < list.Count; i++)
            {
                arr[i] = list[i] != null ? Convert.ToUInt32(list[i], CultureInfo.InvariantCulture) : 0u;
            }
            return arr;
        }

        private static byte[] GetBytes(OrderedDictionary dict, string key)
        {
            if (!dict.Contains(key) || dict[key] == null)
            {
                return Array.Empty<byte>();
            }
            if (dict[key] is byte[] bytes)
            {
                return bytes;
            }
            if (dict[key] is TypeTreeZeroByteCollection zb)
            {
                throw new InvalidDataException($"ComputeShader TypeTree byte buffer '{key}' is a zero-byte collection ({zb.Count} elements).");
            }
            if (dict[key] is IList list)
            {
                var result = new byte[list.Count];
                for (int i = 0; i < list.Count; i++)
                {
                    result[i] = list[i] != null ? Convert.ToByte(list[i], CultureInfo.InvariantCulture) : (byte)0;
                }
                return result;
            }
            return Array.Empty<byte>();
        }
    }
}

using System;
using System.Buffers.Binary;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace AssetStudio
{
    internal static unsafe class DxbcDisassembler
    {
        internal static ReadOnlySpan<byte> GetBytecode(byte[] program)
        {
            int prefix = program switch
            {
                [1, ..] => 6,
                [2, ..] => 38,
                _ => throw new InvalidDataException("Unknown Unity Direct3D program header.")
            };
            if (program.Length < prefix + 32)
                throw new InvalidDataException("Truncated DXBC header.");
            var code = program.AsSpan(prefix);
            if (!code.StartsWith("DXBC"u8) || BinaryPrimitives.ReadUInt32LittleEndian(code[24..]) != code.Length)
                throw new InvalidDataException("Invalid DXBC signature or container length.");
            uint count = BinaryPrimitives.ReadUInt32LittleEndian(code[28..]);
            if (count == 0 || count > (code.Length - 32) / 4)
                throw new InvalidDataException("Invalid DXBC chunk table size.");
            for (int i = 0; i < count; i++)
            {
                uint offset = BinaryPrimitives.ReadUInt32LittleEndian(code[(32 + 4 * i)..]);
                if (offset < 32 + count * 4 || offset > code.Length - 8 ||
                    BinaryPrimitives.ReadUInt32LittleEndian(code[((int)offset + 4)..]) > code.Length - offset - 8)
                    throw new InvalidDataException("DXBC chunk exceeds the container bounds.");
            }
            return code;
        }

        internal static bool TryValidateContainer(ReadOnlySpan<byte> code, out string? error)
        {
            if (code.Length < 32)
            {
                error = "Truncated DXBC header.";
                return false;
            }
            if (!code.StartsWith("DXBC"u8))
            {
                error = "Invalid DXBC signature.";
                return false;
            }
            uint totalLength = BinaryPrimitives.ReadUInt32LittleEndian(code[24..]);
            if (totalLength < 32 || totalLength > (uint)code.Length)
            {
                error = "Invalid DXBC container length.";
                return false;
            }
            uint count = BinaryPrimitives.ReadUInt32LittleEndian(code[28..]);
            if (count == 0 || count > (totalLength - 32u) / 4u)
            {
                error = "Invalid DXBC chunk table size.";
                return false;
            }
            uint tableEnd = 32u + count * 4u;
            for (uint i = 0; i < count; i++)
            {
                uint offset = BinaryPrimitives.ReadUInt32LittleEndian(code[(int)(32u + 4u * i)..]);
                if (offset < tableEnd || offset > totalLength - 8u)
                {
                    error = "DXBC chunk offset exceeds container bounds.";
                    return false;
                }
                uint chunkLength = BinaryPrimitives.ReadUInt32LittleEndian(code[(int)(offset + 4u)..]);
                if (chunkLength > totalLength - offset - 8u)
                {
                    error = "DXBC chunk length exceeds container bounds.";
                    return false;
                }
            }
            error = null;
            return true;
        }

        internal static bool TryDisassemble(ReadOnlySpan<byte> code, out string disassembly, out string? error)
        {
            disassembly = string.Empty;
            if (!TryValidateContainer(code, out error))
            {
                return false;
            }

            uint declaredLength = BinaryPrimitives.ReadUInt32LittleEndian(code[24..]);
            var container = declaredLength < (uint)code.Length ? code[..(int)declaredLength] : code;
            if (OperatingSystem.IsWindows())
            {
                try
                {
                    disassembly = Disassemble(container);
                    error = null;
                    return true;
                }
                catch (Exception ex) when (ex is InvalidDataException or DllNotFoundException or EntryPointNotFoundException or PlatformNotSupportedException)
                {
                    if (TryDisassembleManaged(container, out disassembly, out _))
                    {
                        error = null;
                        return true;
                    }
                    error = ex.Message;
                    return false;
                }
            }

            return TryDisassembleManaged(container, out disassembly, out error);
        }

        internal static bool TryDisassembleManaged(ReadOnlySpan<byte> container, out string disassembly, out string? error)
        {
            disassembly = string.Empty;
            if (!TryValidateContainer(container, out error))
            {
                return false;
            }

            uint chunkCount = BinaryPrimitives.ReadUInt32LittleEndian(container[28..]);
            ReadOnlySpan<byte> shexChunk = default;
            ReadOnlySpan<byte> rdefChunk = default;
            for (uint i = 0; i < chunkCount; i++)
            {
                uint offset = BinaryPrimitives.ReadUInt32LittleEndian(container[(int)(32u + 4u * i)..]);
                uint length = BinaryPrimitives.ReadUInt32LittleEndian(container[(int)(offset + 4u)..]);
                var tag = container.Slice((int)offset, 4);
                var body = container.Slice((int)(offset + 8u), (int)length);
                if (tag.SequenceEqual("SHEX"u8) || (shexChunk.IsEmpty && tag.SequenceEqual("SHDR"u8)))
                {
                    shexChunk = body;
                }
                else if (tag.SequenceEqual("RDEF"u8))
                {
                    rdefChunk = body;
                }
            }

            if (shexChunk.IsEmpty || shexChunk.Length < 8 || (shexChunk.Length & 3) != 0)
            {
                error = "DXBC container does not contain a valid SHEX/SHDR bytecode chunk.";
                return false;
            }

            uint versionToken = BinaryPrimitives.ReadUInt32LittleEndian(shexChunk);
            uint major = (versionToken >> 4) & 0xFu;
            uint minor = versionToken & 0xFu;
            uint stage = versionToken >> 16;
            string stagePrefix = stage switch
            {
                0u => "ps",
                1u => "vs",
                2u => "gs",
                3u => "hs",
                4u => "ds",
                5u => "cs",
                _ => $"s{stage}"
            };

            var sb = new StringBuilder(512);
            sb.AppendLine("// Managed DXBC disassembly");
            if (!rdefChunk.IsEmpty)
            {
                AppendManagedRdefSummary(sb, rdefChunk);
            }

            sb.Append(stagePrefix).Append('_').Append(major).Append('_').Append(minor).AppendLine();

            int pos = 8;
            while (pos + 4 <= shexChunk.Length)
            {
                uint token = BinaryPrimitives.ReadUInt32LittleEndian(shexChunk[pos..]);
                uint opcode = token & 0x7FFu;
                uint words = (token >> 24) & 0x7Fu;
                if (words == 0 || pos + (int)words * 4 > shexChunk.Length)
                {
                    break;
                }

                AppendManagedShexInstruction(sb, shexChunk.Slice(pos, (int)words * 4), token, opcode, words);
                pos += (int)words * 4;
            }

            disassembly = sb.ToString();
            error = null;
            return true;
        }

        private static void AppendManagedRdefSummary(StringBuilder sb, ReadOnlySpan<byte> rdef)
        {
            if (rdef.Length < 28)
            {
                return;
            }

            uint rbCount = BinaryPrimitives.ReadUInt32LittleEndian(rdef[8..]);
            uint rbOffset = BinaryPrimitives.ReadUInt32LittleEndian(rdef[12..]);
            if (rbCount == 0 || rbOffset >= (uint)rdef.Length)
            {
                return;
            }

            bool isRd11 = rdef.Length >= 32 && rdef.Slice(28, 4).SequenceEqual("RD11"u8);
            int stride = isRd11 ? 40 : 32;
            uint maxCount = (uint)(((ulong)rdef.Length - rbOffset) / (ulong)stride);
            uint count = Math.Min(rbCount, maxCount);
            if (count == 0)
            {
                return;
            }

            sb.AppendLine("// Resource Bindings:");
            for (uint i = 0; i < count; i++)
            {
                int off = (int)(rbOffset + i * (uint)stride);
                uint nameOff = BinaryPrimitives.ReadUInt32LittleEndian(rdef[off..]);
                uint inputType = BinaryPrimitives.ReadUInt32LittleEndian(rdef[(off + 4)..]);
                uint bindPoint = BinaryPrimitives.ReadUInt32LittleEndian(rdef[(off + 20)..]);
                uint bindCount = BinaryPrimitives.ReadUInt32LittleEndian(rdef[(off + 24)..]);
                string name = ReadAsciiZ(rdef, nameOff);
                string kind = inputType switch
                {
                    0u => "cbuffer",
                    1u => "tbuffer",
                    2u => "texture",
                    3u => "sampler",
                    4u => "UAV_typed",
                    5u => "structured",
                    6u => "UAV_structured",
                    7u => "byteaddress",
                    8u => "UAV_byteaddress",
                    9u => "UAV_append",
                    10u => "UAV_consume",
                    11u => "UAV_counter",
                    _ => $"type({inputType})"
                };
                sb.Append("//   ").Append(name)
                  .Append(" : ").Append(kind)
                  .Append(" bind=").Append(bindPoint)
                  .Append(" count=").Append(bindCount)
                  .AppendLine();
            }
        }

        private static string ReadAsciiZ(ReadOnlySpan<byte> data, uint offset)
        {
            if (offset >= (uint)data.Length)
            {
                return string.Empty;
            }
            var slice = data[(int)offset..];
            int end = slice.IndexOf((byte)0);
            if (end >= 0)
            {
                slice = slice[..end];
            }
            return Encoding.ASCII.GetString(slice);
        }

        private static void AppendManagedShexInstruction(StringBuilder sb, ReadOnlySpan<byte> inst, uint token, uint opcode, uint words)
        {
            switch (opcode)
            {
                case 106u: // DCL_GLOBAL_FLAGS
                {
                    var flags = new StringBuilder();
                    if ((token & (1u << 11)) != 0) AppendFlag(flags, "refactoringAllowed");
                    if ((token & (1u << 12)) != 0) AppendFlag(flags, "enableDoublePrecisionFloatOps");
                    if ((token & (1u << 13)) != 0) AppendFlag(flags, "forceEarlyDepthStencil");
                    if ((token & (1u << 14)) != 0) AppendFlag(flags, "enableRawAndStructuredBuffers");
                    sb.Append("dcl_globalFlags ");
                    sb.AppendLine(flags.Length > 0 ? flags.ToString() : "none");
                    return;
                }
                case 155u when words >= 4u: // DCL_THREAD_GROUP
                {
                    uint x = BinaryPrimitives.ReadUInt32LittleEndian(inst[4..]);
                    uint y = BinaryPrimitives.ReadUInt32LittleEndian(inst[8..]);
                    uint z = BinaryPrimitives.ReadUInt32LittleEndian(inst[12..]);
                    sb.Append("dcl_thread_group ").Append(x).Append(", ").Append(y).Append(", ").Append(z).AppendLine();
                    return;
                }
                case 104u when words >= 2u: // DCL_TEMPS
                {
                    uint count = BinaryPrimitives.ReadUInt32LittleEndian(inst[4..]);
                    sb.Append("dcl_temps ").Append(count).AppendLine();
                    return;
                }
                case 89u when words >= 4u: // DCL_CONSTANT_BUFFER
                {
                    uint slot = BinaryPrimitives.ReadUInt32LittleEndian(inst[8..]);
                    uint size = BinaryPrimitives.ReadUInt32LittleEndian(inst[12..]);
                    sb.Append("dcl_constantbuffer cb").Append(slot).Append('[').Append(size).AppendLine("], immediateIndexed");
                    return;
                }
                case 90u when words >= 3u: // DCL_SAMPLER
                {
                    uint slot = BinaryPrimitives.ReadUInt32LittleEndian(inst[8..]);
                    sb.Append("dcl_sampler s").Append(slot).AppendLine(", mode_default");
                    return;
                }
                case 88u when words >= 3u: // DCL_RESOURCE
                {
                    uint slot = BinaryPrimitives.ReadUInt32LittleEndian(inst[8..]);
                    sb.Append("dcl_resource_texture t").Append(slot).AppendLine();
                    return;
                }
                case 161u when words >= 3u: // DCL_RESOURCE_RAW
                {
                    uint slot = BinaryPrimitives.ReadUInt32LittleEndian(inst[8..]);
                    sb.Append("dcl_resource_raw t").Append(slot).AppendLine();
                    return;
                }
                case 162u when words >= 4u: // DCL_RESOURCE_STRUCTURED
                {
                    uint slot = BinaryPrimitives.ReadUInt32LittleEndian(inst[8..]);
                    uint stride = BinaryPrimitives.ReadUInt32LittleEndian(inst[12..]);
                    sb.Append("dcl_resource_structured t").Append(slot).Append(", ").Append(stride).AppendLine();
                    return;
                }
                case 156u when words >= 3u: // DCL_UNORDERED_ACCESS_VIEW_TYPED
                {
                    uint slot = BinaryPrimitives.ReadUInt32LittleEndian(inst[8..]);
                    sb.Append("dcl_uav_typed u").Append(slot).AppendLine();
                    return;
                }
                case 163u when words >= 3u: // DCL_UNORDERED_ACCESS_VIEW_RAW
                {
                    uint slot = BinaryPrimitives.ReadUInt32LittleEndian(inst[8..]);
                    sb.Append("dcl_uav_raw u").Append(slot).AppendLine();
                    return;
                }
                case 165u when words >= 4u: // DCL_UNORDERED_ACCESS_VIEW_STRUCTURED
                {
                    uint slot = BinaryPrimitives.ReadUInt32LittleEndian(inst[8..]);
                    uint stride = BinaryPrimitives.ReadUInt32LittleEndian(inst[12..]);
                    bool hasCounter = (token & (1u << 23)) != 0;
                    sb.Append(hasCounter ? "dcl_uav_structured_with_counter u" : "dcl_uav_structured u")
                      .Append(slot).Append(", ").Append(stride).AppendLine();
                    return;
                }
                case 159u when words >= 4u: // DCL_THREAD_GROUP_SHARED_MEMORY_RAW
                {
                    uint slot = BinaryPrimitives.ReadUInt32LittleEndian(inst[8..]);
                    uint bytes = BinaryPrimitives.ReadUInt32LittleEndian(inst[12..]);
                    sb.Append("dcl_tgsm_raw g").Append(slot).Append(", ").Append(bytes).AppendLine();
                    return;
                }
                case 160u when words >= 5u: // DCL_THREAD_GROUP_SHARED_MEMORY_STRUCTURED
                {
                    uint slot = BinaryPrimitives.ReadUInt32LittleEndian(inst[8..]);
                    uint stride = BinaryPrimitives.ReadUInt32LittleEndian(inst[12..]);
                    uint count = BinaryPrimitives.ReadUInt32LittleEndian(inst[16..]);
                    sb.Append("dcl_tgsm_structured g").Append(slot).Append(", ").Append(stride).Append(", ").Append(count).AppendLine();
                    return;
                }
                case 62u: // RET
                {
                    sb.AppendLine("ret");
                    return;
                }
                default:
                {
                    sb.Append(GetManagedOpcodeName(opcode));
                    if (words > 1u)
                    {
                        sb.Append(" /* ").Append(words - 1u).Append(" operand word(s) */");
                    }
                    sb.AppendLine();
                    return;
                }
            }
        }

        private static void AppendFlag(StringBuilder sb, string flag)
        {
            if (sb.Length > 0)
            {
                sb.Append(" | ");
            }
            sb.Append(flag);
        }

        private static string GetManagedOpcodeName(uint opcode) => opcode switch
        {
            0u => "add",
            1u => "and",
            2u => "break",
            3u => "breakc",
            14u => "div",
            16u => "dp3",
            17u => "dp4",
            18u => "else",
            21u => "endif",
            22u => "endloop",
            27u => "ftoi",
            28u => "ftou",
            31u => "if",
            36u => "itof",
            45u => "ld",
            48u => "loop",
            50u => "mad",
            51u => "min",
            52u => "max",
            54u => "mov",
            55u => "movc",
            56u => "mul",
            60u => "or",
            65u => "rsq",
            69u => "sample",
            70u => "sample_c",
            72u => "sample_l",
            78u => "sqrt",
            86u => "utof",
            119u => "sync",
            166u => "ld_raw",
            167u => "store_raw",
            168u => "ld_structured",
            169u => "store_structured",
            170u => "atomic_and",
            171u => "atomic_or",
            172u => "atomic_xor",
            173u => "atomic_cmp_store",
            174u => "atomic_iadd",
            175u => "atomic_imax",
            176u => "atomic_imin",
            177u => "atomic_umax",
            178u => "atomic_umin",
            179u => "imm_atomic_alloc",
            180u => "imm_atomic_consume",
            181u => "imm_atomic_iadd",
            182u => "imm_atomic_and",
            183u => "imm_atomic_or",
            184u => "imm_atomic_xor",
            185u => "imm_atomic_exch",
            186u => "imm_atomic_cmp_exch",
            187u => "imm_atomic_imax",
            188u => "imm_atomic_imin",
            189u => "imm_atomic_umax",
            190u => "imm_atomic_umin",
            _ => $"op_{opcode}"
        };

        internal static string Disassemble(ReadOnlySpan<byte> code)
        {
            if (!OperatingSystem.IsWindows())
                throw new PlatformNotSupportedException("Disassembling Unity 7 DXBC shader programs requires Windows D3DCompiler.");

            nint blob = 0;
            try
            {
                int result;
                fixed (byte* bytes = code)
                    result = D3DDisassemble(bytes, (nuint)code.Length, 0, 0, out blob);
                if (result < 0 || blob == 0)
                    throw new InvalidDataException($"D3DDisassemble rejected the shader bytecode (HRESULT 0x{result:X8}).");

                // ID3DBlob inherits IUnknown, followed by GetBufferPointer and GetBufferSize.
                var methods = *(nint**)blob;
                var address = ((delegate* unmanaged[Stdcall]<nint, byte*>)methods[3])(blob);
                var size = ((delegate* unmanaged[Stdcall]<nint, nuint>)methods[4])(blob);
                var assembly = new ReadOnlySpan<byte>(address, checked((int)size));
                return Encoding.UTF8.GetString(assembly.TrimEnd((byte)0));
            }
            finally
            {
                if (blob != 0) Marshal.Release(blob);
            }
        }

        [DllImport("d3dcompiler_47.dll", ExactSpelling = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern int D3DDisassemble(byte* data, nuint size, uint flags, nint comments, out nint disassembly);
    }
}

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

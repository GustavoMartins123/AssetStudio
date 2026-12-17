using System;
using System.Buffers.Binary;
using System.IO;
using System.Text;

namespace AssetStudio.Fuzzing.Formats
{
    /// <summary>Minimal endian-aware binary writer used by the structure-aware seed builders.</summary>
    public sealed class BinWriter
    {
        private readonly MemoryStream ms = new();

        public bool BigEndian { get; set; }

        public BinWriter(bool bigEndian = false)
        {
            BigEndian = bigEndian;
        }

        public long Position
        {
            get => ms.Position;
            set => ms.Position = value;
        }

        public long Length => ms.Length;

        public BinWriter U8(byte v) { ms.WriteByte(v); return this; }
        public BinWriter Bool(bool v) => U8(v ? (byte)1 : (byte)0);
        public BinWriter Bytes(ReadOnlySpan<byte> v) { ms.Write(v); return this; }
        public BinWriter Zeros(int count) { for (int i = 0; i < count; i++) ms.WriteByte(0); return this; }

        public BinWriter I16(short v)
        {
            Span<byte> b = stackalloc byte[2];
            if (BigEndian) BinaryPrimitives.WriteInt16BigEndian(b, v); else BinaryPrimitives.WriteInt16LittleEndian(b, v);
            ms.Write(b);
            return this;
        }

        public BinWriter U16(ushort v) => I16(unchecked((short)v));

        public BinWriter I32(int v)
        {
            Span<byte> b = stackalloc byte[4];
            if (BigEndian) BinaryPrimitives.WriteInt32BigEndian(b, v); else BinaryPrimitives.WriteInt32LittleEndian(b, v);
            ms.Write(b);
            return this;
        }

        public BinWriter U32(uint v) => I32(unchecked((int)v));

        public BinWriter I64(long v)
        {
            Span<byte> b = stackalloc byte[8];
            if (BigEndian) BinaryPrimitives.WriteInt64BigEndian(b, v); else BinaryPrimitives.WriteInt64LittleEndian(b, v);
            ms.Write(b);
            return this;
        }

        public BinWriter U64(ulong v) => I64(unchecked((long)v));
        public BinWriter F32(float v) => I32(BitConverter.SingleToInt32Bits(v));

        public BinWriter CString(string s)
        {
            ms.Write(Encoding.UTF8.GetBytes(s));
            ms.WriteByte(0);
            return this;
        }

        /// <summary>Unity aligned string: int32 length + UTF-8 bytes + 4-byte alignment.</summary>
        public BinWriter AlignedString(string s)
        {
            var bytes = Encoding.UTF8.GetBytes(s);
            I32(bytes.Length);
            ms.Write(bytes);
            return Align(4);
        }

        public BinWriter AlignedBytes(ReadOnlySpan<byte> bytes)
        {
            I32(bytes.Length);
            ms.Write(bytes);
            return Align(4);
        }

        public BinWriter Align(int alignment)
        {
            while (ms.Position % alignment != 0)
            {
                ms.WriteByte(0);
            }
            return this;
        }

        public void PatchU32BE(long offset, uint value)
        {
            var buf = ms.GetBuffer();
            BinaryPrimitives.WriteUInt32BigEndian(buf.AsSpan((int)offset, 4), value);
        }

        public void PatchI64BE(long offset, long value)
        {
            var buf = ms.GetBuffer();
            BinaryPrimitives.WriteInt64BigEndian(buf.AsSpan((int)offset, 8), value);
        }

        public void PatchI32(long offset, int value)
        {
            var buf = ms.GetBuffer();
            if (BigEndian) BinaryPrimitives.WriteInt32BigEndian(buf.AsSpan((int)offset, 4), value);
            else BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan((int)offset, 4), value);
        }

        public byte[] ToArray() => ms.ToArray();
    }
}

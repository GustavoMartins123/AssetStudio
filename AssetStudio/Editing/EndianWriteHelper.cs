#nullable enable
using System;
using System.Buffers;
using System.Buffers.Binary;
using System.IO;
using System.Text;

namespace AssetStudio.Editing;

internal static class EndianWriteHelper
{
    private const int StackAllocLimit = 256;

    internal static void WriteByte(Stream output, byte value) => output.WriteByte(value);

    internal static void WriteSByte(Stream output, sbyte value) => output.WriteByte(unchecked((byte)value));

    internal static void WriteBoolean(Stream output, bool value) => output.WriteByte(value ? (byte)1 : (byte)0);

    internal static void WriteInt16(Stream output, short value, bool bigEndian)
    {
        Span<byte> buf = stackalloc byte[sizeof(short)];
        WriteInt16(buf, value, bigEndian);
        output.Write(buf);
    }

    internal static void WriteUInt16(Stream output, ushort value, bool bigEndian)
    {
        Span<byte> buf = stackalloc byte[sizeof(ushort)];
        WriteUInt16(buf, value, bigEndian);
        output.Write(buf);
    }

    internal static void WriteInt32(Stream output, int value, bool bigEndian)
    {
        Span<byte> buf = stackalloc byte[sizeof(int)];
        WriteInt32(buf, value, bigEndian);
        output.Write(buf);
    }

    internal static void WriteUInt32(Stream output, uint value, bool bigEndian)
    {
        Span<byte> buf = stackalloc byte[sizeof(uint)];
        WriteUInt32(buf, value, bigEndian);
        output.Write(buf);
    }

    internal static void WriteInt64(Stream output, long value, bool bigEndian)
    {
        Span<byte> buf = stackalloc byte[sizeof(long)];
        WriteInt64(buf, value, bigEndian);
        output.Write(buf);
    }

    internal static void WriteUInt64(Stream output, ulong value, bool bigEndian)
    {
        Span<byte> buf = stackalloc byte[sizeof(ulong)];
        WriteUInt64(buf, value, bigEndian);
        output.Write(buf);
    }

    internal static void WriteHalf(Stream output, Half value, bool bigEndian)
    {
        Span<byte> buf = stackalloc byte[2];
        WriteHalf(buf, value, bigEndian);
        output.Write(buf);
    }

    internal static void WriteSingle(Stream output, float value, bool bigEndian)
    {
        Span<byte> buf = stackalloc byte[sizeof(float)];
        WriteSingle(buf, value, bigEndian);
        output.Write(buf);
    }

    internal static void WriteDouble(Stream output, double value, bool bigEndian)
    {
        Span<byte> buf = stackalloc byte[sizeof(double)];
        WriteDouble(buf, value, bigEndian);
        output.Write(buf);
    }

    internal static void WriteInt16(Span<byte> destination, short value, bool bigEndian)
    {
        if (bigEndian) BinaryPrimitives.WriteInt16BigEndian(destination, value);
        else BinaryPrimitives.WriteInt16LittleEndian(destination, value);
    }

    internal static void WriteUInt16(Span<byte> destination, ushort value, bool bigEndian)
    {
        if (bigEndian) BinaryPrimitives.WriteUInt16BigEndian(destination, value);
        else BinaryPrimitives.WriteUInt16LittleEndian(destination, value);
    }

    internal static void WriteInt32(Span<byte> destination, int value, bool bigEndian)
    {
        if (bigEndian) BinaryPrimitives.WriteInt32BigEndian(destination, value);
        else BinaryPrimitives.WriteInt32LittleEndian(destination, value);
    }

    internal static void WriteUInt32(Span<byte> destination, uint value, bool bigEndian)
    {
        if (bigEndian) BinaryPrimitives.WriteUInt32BigEndian(destination, value);
        else BinaryPrimitives.WriteUInt32LittleEndian(destination, value);
    }

    internal static void WriteInt64(Span<byte> destination, long value, bool bigEndian)
    {
        if (bigEndian) BinaryPrimitives.WriteInt64BigEndian(destination, value);
        else BinaryPrimitives.WriteInt64LittleEndian(destination, value);
    }

    internal static void WriteUInt64(Span<byte> destination, ulong value, bool bigEndian)
    {
        if (bigEndian) BinaryPrimitives.WriteUInt64BigEndian(destination, value);
        else BinaryPrimitives.WriteUInt64LittleEndian(destination, value);
    }

    internal static void WriteHalf(Span<byte> destination, Half value, bool bigEndian)
    {
        if (bigEndian) BinaryPrimitives.WriteHalfBigEndian(destination, value);
        else BinaryPrimitives.WriteHalfLittleEndian(destination, value);
    }

    internal static void WriteSingle(Span<byte> destination, float value, bool bigEndian)
    {
        if (bigEndian) BinaryPrimitives.WriteSingleBigEndian(destination, value);
        else BinaryPrimitives.WriteSingleLittleEndian(destination, value);
    }

    internal static void WriteDouble(Span<byte> destination, double value, bool bigEndian)
    {
        if (bigEndian) BinaryPrimitives.WriteDoubleBigEndian(destination, value);
        else BinaryPrimitives.WriteDoubleLittleEndian(destination, value);
    }

    internal static void WriteBytes(Stream output, ReadOnlySpan<byte> bytes)
    {
        if (!bytes.IsEmpty)
        {
            output.Write(bytes);
        }
    }

    internal static void WriteAlignedBytes(Stream output, ReadOnlySpan<byte> bytes, bool bigEndian)
    {
        WriteInt32(output, bytes.Length, bigEndian);
        if (!bytes.IsEmpty)
        {
            output.Write(bytes);
        }

        int pad = (-bytes.Length) & 3;
        if (pad != 0)
        {
            Span<byte> zeros = stackalloc byte[4];
            zeros.Clear();
            output.Write(zeros[..pad]);
        }
    }

    internal static void WriteAlignedString(Stream output, string? value, bool bigEndian)
    {
        if (string.IsNullOrEmpty(value))
        {
            WriteInt32(output, 0, bigEndian);
            return;
        }

        int byteCount = Encoding.UTF8.GetByteCount(value);
        WriteInt32(output, byteCount, bigEndian);

        int pad = (-byteCount) & 3;
        int totalBytes = checked(byteCount + pad);
        if (totalBytes <= StackAllocLimit)
        {
            Span<byte> buf = stackalloc byte[totalBytes];
            Encoding.UTF8.GetBytes(value.AsSpan(), buf[..byteCount]);
            if (pad != 0)
            {
                buf.Slice(byteCount, pad).Clear();
            }
            output.Write(buf);
            return;
        }

        byte[] rented = ArrayPool<byte>.Shared.Rent(totalBytes);
        try
        {
            Encoding.UTF8.GetBytes(value.AsSpan(), rented.AsSpan(0, byteCount));
            if (pad != 0)
            {
                rented.AsSpan(byteCount, pad).Clear();
            }
            output.Write(rented, 0, totalBytes);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    internal static void WriteNullTerminatedUtf8(Stream output, string value)
    {
        if (string.IsNullOrEmpty(value))
        {
            output.WriteByte(0);
            return;
        }

        int byteCount = Encoding.UTF8.GetByteCount(value);
        int totalBytes = checked(byteCount + 1);
        if (totalBytes <= StackAllocLimit)
        {
            Span<byte> buf = stackalloc byte[totalBytes];
            Encoding.UTF8.GetBytes(value.AsSpan(), buf[..byteCount]);
            buf[byteCount] = 0;
            output.Write(buf);
            return;
        }

        byte[] rented = ArrayPool<byte>.Shared.Rent(totalBytes);
        try
        {
            Encoding.UTF8.GetBytes(value.AsSpan(), rented.AsSpan(0, byteCount));
            rented[byteCount] = 0;
            output.Write(rented, 0, totalBytes);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    internal static void WriteAlign4(Stream output)
    {
        int pad = (int)((-output.Position) & 3L);
        if (pad == 0)
        {
            return;
        }

        Span<byte> zeros = stackalloc byte[4];
        zeros.Clear();
        output.Write(zeros[..pad]);
    }

    internal static void WriteAlign(Stream output, int alignment)
    {
        if (alignment <= 0 || (alignment & (alignment - 1)) != 0)
        {
            throw new ArgumentOutOfRangeException(nameof(alignment), "Alignment must be a positive power of two.");
        }

        int pad = (int)((-output.Position) & (alignment - 1L));
        if (pad != 0)
        {
            WriteZeroBytes(output, pad);
        }
    }

    internal static void WriteZeroBytes(Stream output, int count) => WriteZeroBytes(output, (long)count);

    internal static void WriteZeroBytes(Stream output, long count)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(count);
        if (count == 0)
        {
            return;
        }

        if (count <= StackAllocLimit)
        {
            Span<byte> zeros = stackalloc byte[(int)count];
            zeros.Clear();
            output.Write(zeros);
            return;
        }

        int chunkSize = (int)Math.Min(count, StreamCopyHelper.DefaultBufferSize);
        byte[] rented = ArrayPool<byte>.Shared.Rent(chunkSize);
        try
        {
            Array.Clear(rented, 0, chunkSize);
            long remaining = count;
            while (remaining > 0)
            {
                int toWrite = (int)Math.Min(chunkSize, remaining);
                output.Write(rented, 0, toWrite);
                remaining -= toWrite;
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }
}

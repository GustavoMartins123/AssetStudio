using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text;

namespace AssetStudio.Avalonia.Services.Shaders.Caching;

/// <summary>
/// Allocation-free 256-bit SHA-256 content digest used as a stable key across in-memory
/// and persistent shader caches.
/// </summary>
internal readonly record struct ShaderContentDigest(ulong A, ulong B, ulong C, ulong D) : IComparable<ShaderContentDigest>
{
    internal const int ByteSize = 32;
    internal const int HexCharLength = 64;
    private const int StackUtf8ThresholdBytes = 256;

    internal static ShaderContentDigest Zero => default;

    internal bool IsZero => (A | B | C | D) == 0UL;

    internal static ShaderContentDigest Compute(ReadOnlySpan<byte> data)
    {
        Span<byte> hash = stackalloc byte[ByteSize];
        SHA256.HashData(data, hash);
        return ReadFrom(hash);
    }

    internal static ShaderContentDigest ComputeUtf8(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return Compute(ReadOnlySpan<byte>.Empty);
        }

        int maxBytes = Encoding.UTF8.GetMaxByteCount(value.Length);
        if (maxBytes <= StackUtf8ThresholdBytes)
        {
            Span<byte> buffer = stackalloc byte[StackUtf8ThresholdBytes];
            int written = Encoding.UTF8.GetBytes(value.AsSpan(), buffer);
            return Compute(buffer.Slice(0, written));
        }

        byte[] rented = ArrayPool<byte>.Shared.Rent(maxBytes);
        try
        {
            int written = Encoding.UTF8.GetBytes(value.AsSpan(), rented);
            return Compute(rented.AsSpan(0, written));
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    internal static ShaderContentDigest ComputeCombined(ReadOnlySpan<ShaderContentDigest> digests)
    {
        if (digests.IsEmpty)
        {
            return Compute(ReadOnlySpan<byte>.Empty);
        }

        if (digests.Length <= 8)
        {
            int totalBytes = digests.Length * ByteSize;
            Span<byte> buffer = stackalloc byte[totalBytes];
            for (int i = 0; i < digests.Length; i++)
            {
                digests[i].WriteTo(buffer.Slice(i * ByteSize, ByteSize));
            }
            return Compute(buffer);
        }

        using var builder = ShaderDigestBuilder.Create();
        for (int i = 0; i < digests.Length; i++)
        {
            builder.AppendDigest(digests[i]);
        }
        return builder.Finish();
    }

    /// <summary>
    /// Computes a canonical digest over a sequence of strings by sorting a copy with
    /// <see cref="StringComparer.Ordinal"/> without mutating the input collection.
    /// </summary>
    internal static ShaderContentDigest ComputeStringsCanonical(IReadOnlyCollection<string>? values)
    {
        if (values == null || values.Count == 0)
        {
            return Compute(ReadOnlySpan<byte>.Empty);
        }

        string[] sorted = new string[values.Count];
        int index = 0;
        foreach (string item in values)
        {
            sorted[index++] = item;
        }
        Array.Sort(sorted, StringComparer.Ordinal);

        using var builder = ShaderDigestBuilder.Create();
        builder.AppendInt32(sorted.Length);
        for (int i = 0; i < sorted.Length; i++)
        {
            builder.AppendUtf8(sorted[i]);
        }
        return builder.Finish();
    }

    internal void WriteTo(Span<byte> destination)
    {
        if (destination.Length < ByteSize)
        {
            throw new ArgumentException($"Destination span must be at least {ByteSize} bytes.", nameof(destination));
        }

        BinaryPrimitives.WriteUInt64LittleEndian(destination.Slice(0, 8), A);
        BinaryPrimitives.WriteUInt64LittleEndian(destination.Slice(8, 8), B);
        BinaryPrimitives.WriteUInt64LittleEndian(destination.Slice(16, 8), C);
        BinaryPrimitives.WriteUInt64LittleEndian(destination.Slice(24, 8), D);
    }

    internal static ShaderContentDigest ReadFrom(ReadOnlySpan<byte> source)
    {
        if (source.Length < ByteSize)
        {
            throw new ArgumentException($"Source span must be at least {ByteSize} bytes.", nameof(source));
        }

        ulong a = BinaryPrimitives.ReadUInt64LittleEndian(source.Slice(0, 8));
        ulong b = BinaryPrimitives.ReadUInt64LittleEndian(source.Slice(8, 8));
        ulong c = BinaryPrimitives.ReadUInt64LittleEndian(source.Slice(16, 8));
        ulong d = BinaryPrimitives.ReadUInt64LittleEndian(source.Slice(24, 8));
        return new ShaderContentDigest(a, b, c, d);
    }

    internal void WriteHex(Span<char> destination)
    {
        if (destination.Length < HexCharLength)
        {
            throw new ArgumentException($"Destination span must be at least {HexCharLength} chars.", nameof(destination));
        }

        Span<byte> bytes = stackalloc byte[ByteSize];
        WriteTo(bytes);

        ReadOnlySpan<char> hex = "0123456789abcdef";
        for (int i = 0; i < ByteSize; i++)
        {
            byte value = bytes[i];
            destination[i * 2] = hex[value >> 4];
            destination[i * 2 + 1] = hex[value & 0x0F];
        }
    }

    internal string ToHexString() =>
        string.Create(HexCharLength, this, static (span, digest) => digest.WriteHex(span));

    internal static bool TryParseHex(ReadOnlySpan<char> hex, out ShaderContentDigest digest)
    {
        if (hex.Length != HexCharLength)
        {
            digest = Zero;
            return false;
        }

        Span<byte> bytes = stackalloc byte[ByteSize];
        for (int i = 0; i < ByteSize; i++)
        {
            int hi = ParseHexNibble(hex[i * 2]);
            int lo = ParseHexNibble(hex[i * 2 + 1]);
            if (hi < 0 || lo < 0)
            {
                digest = Zero;
                return false;
            }
            bytes[i] = (byte)((hi << 4) | lo);
        }

        digest = ReadFrom(bytes);
        return true;
    }

    public int CompareTo(ShaderContentDigest other)
    {
        int cmp = A.CompareTo(other.A);
        if (cmp != 0) return cmp;
        cmp = B.CompareTo(other.B);
        if (cmp != 0) return cmp;
        cmp = C.CompareTo(other.C);
        return cmp != 0 ? cmp : D.CompareTo(other.D);
    }

    public override string ToString() => ToHexString();

    private static int ParseHexNibble(char ch)
    {
        if (ch is >= '0' and <= '9') return ch - '0';
        if (ch is >= 'a' and <= 'f') return ch - 'a' + 10;
        if (ch is >= 'A' and <= 'F') return ch - 'A' + 10;
        return -1;
    }
}

/// <summary>
/// Streaming SHA-256 builder for structured cache keys and fingerprints with unambiguous
/// length-prefixed framing and pooled encoding buffers.
/// </summary>
internal sealed class ShaderDigestBuilder : IDisposable
{
    private const int StackUtf8ThresholdBytes = 256;
    private readonly IncrementalHash _hash;
    private bool _disposed;

    private ShaderDigestBuilder(IncrementalHash hash)
    {
        _hash = hash;
    }

    internal static ShaderDigestBuilder Create() =>
        new(IncrementalHash.CreateHash(HashAlgorithmName.SHA256));

    internal void AppendBool(bool value) => AppendByte(value ? (byte)1 : (byte)0);

    internal void AppendByte(byte value)
    {
        Span<byte> buf = stackalloc byte[1];
        buf[0] = value;
        _hash.AppendData(buf);
    }

    internal void AppendInt32(int value)
    {
        Span<byte> buf = stackalloc byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(buf, value);
        _hash.AppendData(buf);
    }

    internal void AppendUInt32(uint value)
    {
        Span<byte> buf = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(buf, value);
        _hash.AppendData(buf);
    }

    internal void AppendInt64(long value)
    {
        Span<byte> buf = stackalloc byte[8];
        BinaryPrimitives.WriteInt64LittleEndian(buf, value);
        _hash.AppendData(buf);
    }

    internal void AppendUInt64(ulong value)
    {
        Span<byte> buf = stackalloc byte[8];
        BinaryPrimitives.WriteUInt64LittleEndian(buf, value);
        _hash.AppendData(buf);
    }

    internal void AppendBytes(ReadOnlySpan<byte> bytes) => _hash.AppendData(bytes);

    internal void AppendDigest(ShaderContentDigest digest)
    {
        Span<byte> buf = stackalloc byte[ShaderContentDigest.ByteSize];
        digest.WriteTo(buf);
        _hash.AppendData(buf);
    }

    internal void AppendUtf8(string? value)
    {
        if (value == null)
        {
            AppendInt32(-1);
            return;
        }

        if (value.Length == 0)
        {
            AppendInt32(0);
            return;
        }

        int maxBytes = Encoding.UTF8.GetMaxByteCount(value.Length);
        if (maxBytes <= StackUtf8ThresholdBytes)
        {
            Span<byte> buf = stackalloc byte[StackUtf8ThresholdBytes];
            int written = Encoding.UTF8.GetBytes(value.AsSpan(), buf);
            AppendInt32(written);
            _hash.AppendData(buf.Slice(0, written));
            return;
        }

        byte[] rented = ArrayPool<byte>.Shared.Rent(maxBytes);
        try
        {
            int written = Encoding.UTF8.GetBytes(value.AsSpan(), rented);
            AppendInt32(written);
            _hash.AppendData(rented.AsSpan(0, written));
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    internal ShaderContentDigest Finish()
    {
        Span<byte> digest = stackalloc byte[ShaderContentDigest.ByteSize];
        _hash.GetHashAndReset(digest);
        return ShaderContentDigest.ReadFrom(digest);
    }

    public void Dispose()
    {
        if (!_disposed)
        {
            _disposed = true;
            _hash.Dispose();
        }
    }
}

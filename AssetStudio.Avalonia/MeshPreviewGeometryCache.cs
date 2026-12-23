using System;
using System.Buffers.Binary;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace AssetStudio.Avalonia
{
using Matrix4 = OpenTK.Mathematics.Matrix4;
using Vector2 = OpenTK.Mathematics.Vector2;
using Vector3 = OpenTK.Mathematics.Vector3;
using Vector4 = OpenTK.Mathematics.Vector4;

internal sealed class MeshPreviewGeometryCache
{
    public const int AlgorithmVersion = 3;

    public Matrix4 ModelMatrix { get; init; }
    public Vector3[] Vertices { get; init; } = Array.Empty<Vector3>();
    public int[] Indices { get; init; } = Array.Empty<int>();
    public Vector3[]? Normals { get; init; }
    public Vector3[]? CalculatedNormals { get; init; }
    public Vector4[] Colors { get; init; } = Array.Empty<Vector4>();
    public Vector2[]? Uvs { get; init; }
    public int[]? SubMeshIndexCounts { get; init; }
}

internal static class MeshPreviewGeometryCacheSerializer
{
    private const int Magic = 0x41534d50; // ASMP
    private const int HeaderSizeBytes = sizeof(int) * 2 + 16 * sizeof(float);

    public static byte[] Serialize(MeshPreviewGeometryCache cache)
    {
        ArgumentNullException.ThrowIfNull(cache);

        var vertices = cache.Vertices ?? Array.Empty<Vector3>();
        var indices = cache.Indices ?? Array.Empty<int>();
        var colors = cache.Colors ?? Array.Empty<Vector4>();

        long totalBytes = checked(
            HeaderSizeBytes
            + GetArraySerializedSize(vertices)
            + GetArraySerializedSize(indices)
            + GetNullableArraySerializedSize(cache.Normals)
            + GetNullableArraySerializedSize(cache.CalculatedNormals)
            + GetArraySerializedSize(colors)
            + GetNullableArraySerializedSize(cache.Uvs)
            + GetNullableArraySerializedSize(cache.SubMeshIndexCounts));

        var buffer = new byte[checked((int)totalBytes)];
        var span = buffer.AsSpan();
        int offset = 0;

        WriteInt32(span, ref offset, Magic);
        WriteInt32(span, ref offset, MeshPreviewGeometryCache.AlgorithmVersion);
        WriteMatrix(span, ref offset, cache.ModelMatrix);
        WriteArray(span, ref offset, vertices);
        WriteArray(span, ref offset, indices);
        WriteNullableArray(span, ref offset, cache.Normals);
        WriteNullableArray(span, ref offset, cache.CalculatedNormals);
        WriteArray(span, ref offset, colors);
        WriteNullableArray(span, ref offset, cache.Uvs);
        WriteNullableArray(span, ref offset, cache.SubMeshIndexCounts);

        return buffer;
    }

    public static MeshPreviewGeometryCache Deserialize(byte[] data)
    {
        ArgumentNullException.ThrowIfNull(data);

        var span = data.AsSpan();
        int offset = 0;

        var magic = ReadInt32(span, ref offset);
        if (magic != Magic)
        {
            throw new InvalidDataException("Invalid mesh preview cache payload.");
        }

        var version = ReadInt32(span, ref offset);
        if (version != MeshPreviewGeometryCache.AlgorithmVersion)
        {
            throw new InvalidDataException("Unsupported mesh preview cache payload version.");
        }

        return new MeshPreviewGeometryCache
        {
            ModelMatrix = ReadMatrix(span, ref offset),
            Vertices = ReadArray<Vector3>(span, ref offset),
            Indices = ReadArray<int>(span, ref offset),
            Normals = ReadNullableArray<Vector3>(span, ref offset),
            CalculatedNormals = ReadNullableArray<Vector3>(span, ref offset),
            Colors = ReadArray<Vector4>(span, ref offset),
            Uvs = ReadNullableArray<Vector2>(span, ref offset),
            SubMeshIndexCounts = ReadNullableArray<int>(span, ref offset)
        };
    }

    private static long GetArraySerializedSize<T>(T[] values)
        where T : unmanaged =>
        sizeof(int) + (long)values.Length * Unsafe.SizeOf<T>();

    private static long GetNullableArraySerializedSize<T>(T[]? values)
        where T : unmanaged =>
        values == null ? sizeof(int) : GetArraySerializedSize(values);

    private static void WriteInt32(Span<byte> destination, ref int offset, int value)
    {
        BinaryPrimitives.WriteInt32LittleEndian(destination.Slice(offset, sizeof(int)), value);
        offset += sizeof(int);
    }

    private static int ReadInt32(ReadOnlySpan<byte> source, ref int offset)
    {
        if (source.Length - offset < sizeof(int))
        {
            throw new InvalidDataException("Truncated mesh preview cache payload.");
        }

        int value = BinaryPrimitives.ReadInt32LittleEndian(source.Slice(offset, sizeof(int)));
        offset += sizeof(int);
        return value;
    }

    private static void WriteMatrix(Span<byte> destination, ref int offset, Matrix4 matrix)
    {
        Span<float> elements = stackalloc float[16];
        elements[0] = matrix.M11;
        elements[1] = matrix.M12;
        elements[2] = matrix.M13;
        elements[3] = matrix.M14;
        elements[4] = matrix.M21;
        elements[5] = matrix.M22;
        elements[6] = matrix.M23;
        elements[7] = matrix.M24;
        elements[8] = matrix.M31;
        elements[9] = matrix.M32;
        elements[10] = matrix.M33;
        elements[11] = matrix.M34;
        elements[12] = matrix.M41;
        elements[13] = matrix.M42;
        elements[14] = matrix.M43;
        elements[15] = matrix.M44;

        var srcBytes = MemoryMarshal.AsBytes(elements);
        var dstBytes = destination.Slice(offset, srcBytes.Length);
        srcBytes.CopyTo(dstBytes);
        if (!BitConverter.IsLittleEndian)
        {
            ReverseEndianness32(dstBytes);
        }

        offset += srcBytes.Length;
    }

    private static Matrix4 ReadMatrix(ReadOnlySpan<byte> source, ref int offset)
    {
        const int byteCount = 16 * sizeof(float);
        if (source.Length - offset < byteCount)
        {
            throw new InvalidDataException("Truncated mesh preview cache payload.");
        }

        Span<float> elements = stackalloc float[16];
        var dstBytes = MemoryMarshal.AsBytes(elements);
        source.Slice(offset, byteCount).CopyTo(dstBytes);
        if (!BitConverter.IsLittleEndian)
        {
            ReverseEndianness32(dstBytes);
        }

        offset += byteCount;
        return new Matrix4(
            elements[0], elements[1], elements[2], elements[3],
            elements[4], elements[5], elements[6], elements[7],
            elements[8], elements[9], elements[10], elements[11],
            elements[12], elements[13], elements[14], elements[15]);
    }

    private static void WriteArray<T>(Span<byte> destination, ref int offset, T[] values)
        where T : unmanaged
    {
        WriteInt32(destination, ref offset, values.Length);
        if (values.Length == 0)
        {
            return;
        }

        var srcBytes = MemoryMarshal.AsBytes(values.AsSpan());
        var dstBytes = destination.Slice(offset, srcBytes.Length);
        srcBytes.CopyTo(dstBytes);
        if (!BitConverter.IsLittleEndian)
        {
            ReverseEndianness32(dstBytes);
        }

        offset += srcBytes.Length;
    }

    private static void WriteNullableArray<T>(Span<byte> destination, ref int offset, T[]? values)
        where T : unmanaged
    {
        if (values == null)
        {
            WriteInt32(destination, ref offset, -1);
            return;
        }

        WriteArray(destination, ref offset, values);
    }

    private static T[] ReadArray<T>(ReadOnlySpan<byte> source, ref int offset)
        where T : unmanaged
    {
        int length = ReadInt32(source, ref offset);
        if (length < 0)
        {
            throw new InvalidDataException("Invalid negative array length in mesh preview cache payload.");
        }

        return ReadArrayBody<T>(source, ref offset, length);
    }

    private static T[]? ReadNullableArray<T>(ReadOnlySpan<byte> source, ref int offset)
        where T : unmanaged
    {
        int length = ReadInt32(source, ref offset);
        if (length == -1)
        {
            return null;
        }

        if (length < 0)
        {
            throw new InvalidDataException("Invalid negative array length in mesh preview cache payload.");
        }

        return ReadArrayBody<T>(source, ref offset, length);
    }

    private static T[] ReadArrayBody<T>(ReadOnlySpan<byte> source, ref int offset, int length)
        where T : unmanaged
    {
        if (length == 0)
        {
            return Array.Empty<T>();
        }

        long byteCount = (long)length * Unsafe.SizeOf<T>();
        long remaining = source.Length - offset;
        if (byteCount < 0 || byteCount > remaining)
        {
            throw new InvalidDataException("Truncated mesh preview cache payload.");
        }

        var values = new T[length];
        var dstBytes = MemoryMarshal.AsBytes(values.AsSpan());
        source.Slice(offset, (int)byteCount).CopyTo(dstBytes);
        if (!BitConverter.IsLittleEndian)
        {
            ReverseEndianness32(dstBytes);
        }

        offset += (int)byteCount;
        return values;
    }

    private static void ReverseEndianness32(Span<byte> bytes)
    {
        var words = MemoryMarshal.Cast<byte, uint>(bytes);
        for (int i = 0; i < words.Length; i++)
        {
            words[i] = BinaryPrimitives.ReverseEndianness(words[i]);
        }
    }
}
}

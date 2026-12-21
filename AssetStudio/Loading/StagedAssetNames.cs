using System;
using System.Buffers.Binary;
using System.Text;

namespace AssetStudio;

// A scan writes names in object order and publication consumes them once in that same order.
// Keep the bytes private until commit, without retaining a string or an offset per object.
internal sealed class StagedAssetNames
{
    private sealed class Page(int capacity)
    {
        internal readonly byte[] Bytes = new byte[capacity];
        internal int Written;
        internal Page? Next;
    }

    private Page? first;
    private Page? last;
    private int readOffset;
    private int nextPageSize = 128;

    internal int Count { get; private set; }

    internal void Append(ReadOnlySpan<char> name)
    {
        int length = Encoding.UTF8.GetByteCount(name);
        int size = checked(length + (length < byte.MaxValue ? 1 : 1 + sizeof(int)));
        if (last == null || size > last.Bytes.Length - last.Written)
        {
            // Grow small files gradually. A large name gets a contiguous page of its own.
            var page = new Page(Math.Max(nextPageSize, size));
            nextPageSize = Math.Min(nextPageSize * 2, 64 * 1024);
            if (last == null)
                first = page;
            else
                last.Next = page;
            last = page;
        }

        Span<byte> record = last.Bytes.AsSpan(last.Written, size);
        if (length < byte.MaxValue)
            record[0] = (byte)length;
        else
        {
            record[0] = byte.MaxValue;
            BinaryPrimitives.WriteInt32LittleEndian(record[1..], length);
        }
        Encoding.UTF8.GetBytes(name, record[^length..]);
        last.Written += size;
        Count++;
    }

    internal ReadOnlySpan<byte> Take()
    {
        var page = first ?? throw new InvalidOperationException("No staged asset names remain.");
        int length = page.Bytes[readOffset++];
        if (length == byte.MaxValue)
        {
            length = BinaryPrimitives.ReadInt32LittleEndian(page.Bytes.AsSpan(readOffset));
            readOffset += sizeof(int);
        }
        var name = page.Bytes.AsSpan(readOffset, length);
        readOffset += length;
        Count--;
        if (readOffset == page.Written)
        {
            first = page.Next;
            if (first == null)
                last = null;
            readOffset = 0;
        }
        return name;
    }
}

using System;
using System.Buffers.Binary;
using System.Text;

namespace AssetStudio;

// A scan writes names in object order and publication consumes them once in that same order.
// Keep the bytes private until commit, without retaining a string or an offset per object.
internal sealed class StagedAssetNames : IDisposable
{
    private sealed class Page(int capacity)
    {
        internal byte[] Bytes = BigArrayPool<byte>.Shared.Rent(capacity);
        internal int Written;
        internal Page? Next;
    }

    private Page? first;
    private Page? last;
    private Page? pendingReturn;
    private int readOffset;
    private int nextPageSize = 128;

    internal int Count { get; private set; }

    internal void Append(ReadOnlySpan<char> name)
    {
        int length = Encoding.UTF8.GetByteCount(name);
        Span<byte> record = ReserveRecord(length);
        Encoding.UTF8.GetBytes(name, record[^length..]);
        Count++;
    }

    internal void AppendUtf8(ReadOnlySpan<byte> utf8Bytes)
    {
        int length = utf8Bytes.Length;
        Span<byte> record = ReserveRecord(length);
        if (length > 0)
        {
            utf8Bytes.CopyTo(record[^length..]);
        }
        Count++;
    }

    private Span<byte> ReserveRecord(int length)
    {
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
        last.Written += size;
        return record;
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

            // Keep the page backing the returned span alive until the next Take() or Dispose().
            ReturnPage(pendingReturn);
            pendingReturn = page;
        }
        return name;
    }

    public void Dispose()
    {
        ReturnPage(pendingReturn);
        pendingReturn = null;

        var node = first;
        first = null;
        last = null;
        readOffset = 0;
        Count = 0;
        while (node != null)
        {
            var next = node.Next;
            node.Next = null;
            ReturnPage(node);
            node = next;
        }
    }

    private static void ReturnPage(Page? page)
    {
        if (page == null)
        {
            return;
        }

        var bytes = page.Bytes;
        page.Bytes = Array.Empty<byte>();
        if (bytes.Length > 0)
        {
            BigArrayPool<byte>.Shared.Return(bytes);
        }
    }
}

#nullable enable
using System;
using System.Buffers;
using System.IO;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Threading;

[assembly: InternalsVisibleTo("AssetStudio.Modding")]

namespace AssetStudio.Editing;

internal static class StreamCopyHelper
{
    internal const int DefaultBufferSize = 128 * 1024;

    internal static long CopyPooled(
        Stream source,
        Stream destination,
        CancellationToken cancellationToken = default,
        int bufferSize = DefaultBufferSize)
    {
        return CopyPooled(source, destination, hasher: null, cancellationToken, bufferSize);
    }

    internal static long CopyPooled(
        Stream source,
        Stream destination,
        IncrementalHash? hasher,
        CancellationToken cancellationToken = default,
        int bufferSize = DefaultBufferSize)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(destination);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(bufferSize);

        byte[] buffer = ArrayPool<byte>.Shared.Rent(bufferSize);
        long total = 0;
        try
        {
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                int read = source.Read(buffer, 0, buffer.Length);
                if (read <= 0)
                {
                    break;
                }

                cancellationToken.ThrowIfCancellationRequested();
                destination.Write(buffer, 0, read);
                hasher?.AppendData(buffer, 0, read);
                total += read;
            }

            return total;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    internal static void CopyExactPooled(
        Stream source,
        Stream destination,
        long byteCount,
        CancellationToken cancellationToken = default,
        int bufferSize = DefaultBufferSize)
    {
        CopyExactPooled(source, destination, byteCount, hasher: null, cancellationToken, bufferSize);
    }

    internal static void CopyExactPooled(
        Stream source,
        Stream destination,
        long byteCount,
        IncrementalHash? hasher,
        CancellationToken cancellationToken = default,
        int bufferSize = DefaultBufferSize)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(destination);
        ArgumentOutOfRangeException.ThrowIfNegative(byteCount);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(bufferSize);

        if (byteCount == 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return;
        }

        int rentSize = (int)Math.Min(bufferSize, byteCount);
        byte[] buffer = ArrayPool<byte>.Shared.Rent(rentSize);
        try
        {
            long remaining = byteCount;
            while (remaining > 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                int toRead = (int)Math.Min(buffer.Length, remaining);
                int read = source.Read(buffer, 0, toRead);
                if (read <= 0)
                {
                    throw new EndOfStreamException($"Unexpected end of stream: {remaining} byte(s) remaining.");
                }

                cancellationToken.ThrowIfCancellationRequested();
                destination.Write(buffer, 0, read);
                hasher?.AppendData(buffer, 0, read);
                remaining -= read;
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }
}

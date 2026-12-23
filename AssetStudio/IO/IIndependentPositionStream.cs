#nullable enable
using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace AssetStudio
{
    /// <summary>
    /// Implemented by read-only streams that can produce an independent-position view
    /// sharing the same underlying pooled handle without copying the stream contents.
    /// </summary>
    internal interface IIndependentPositionStream
    {
        Stream CloneWithIndependentPosition();
    }

    /// <summary>
    /// Implemented by thread-safe streams supporting explicit-offset reads without mutating
    /// shared stream position, enabling lock-free concurrent reads from multiple SubStream views.
    /// </summary>
    internal interface IRandomAccessBlockReader
    {
        int ReadAt(long offset, Span<byte> destination);

        ValueTask<int> ReadAtAsync(long offset, Memory<byte> destination, CancellationToken cancellationToken = default)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                return ValueTask.FromCanceled<int>(cancellationToken);
            }

            return ValueTask.FromResult(ReadAt(offset, destination.Span));
        }
    }
}

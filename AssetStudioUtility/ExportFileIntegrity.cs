using System;
using System.Buffers;
using System.IO;
using System.Security.Cryptography;
using System.Threading;

namespace AssetStudio;

internal readonly record struct ExportFileIntegrity(long Length, byte[] Digest)
{
    private const int BufferSize = 64 * 1024;

    internal static ExportFileIntegrity Read(string path, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize: BufferSize);
        long length = stream.Length;
        if (!cancellationToken.CanBeCanceled)
        {
            return new ExportFileIntegrity(length, SHA256.HashData(stream));
        }

        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] buffer = ArrayPool<byte>.Shared.Rent(BufferSize);
        try
        {
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                int bytesRead = stream.Read(buffer, 0, BufferSize);
                if (bytesRead == 0)
                {
                    break;
                }
                hasher.AppendData(buffer, 0, bytesRead);
            }

            return new ExportFileIntegrity(length, hasher.GetHashAndReset());
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }
}

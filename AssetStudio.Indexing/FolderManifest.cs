using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using AssetStudio;

namespace AssetStudio.Indexing
{
    public enum ContentFingerprintMode
    {
        Sampled = 0,
        Full = 1
    }

    public sealed record FolderManifestEntry(
        string RelativePath,
        string FullPath,
        long Size,
        long LastWriteTimeUtcTicks,
        ProjectFileKind Kind,
        ulong ContentSampleHash,
        string ContentFingerprint,
        string AppliedDecryptionProvider);

    public sealed class FolderManifest
    {
        public FolderManifest(
            string rootPath,
            bool caseSensitive,
            ContentFingerprintMode fingerprintMode,
            string? decryptionContextDigest,
            string signature,
            IReadOnlyList<FolderManifestEntry> entries)
        {
            RootPath = rootPath ?? string.Empty;
            CaseSensitive = caseSensitive;
            FingerprintMode = fingerprintMode;
            DecryptionContextDigest = decryptionContextDigest;
            Signature = signature ?? string.Empty;
            Entries = entries ?? Array.Empty<FolderManifestEntry>();
        }

        public string RootPath { get; }
        public bool CaseSensitive { get; }
        public ContentFingerprintMode FingerprintMode { get; }
        public string? DecryptionContextDigest { get; }
        public string Signature { get; }
        public IReadOnlyList<FolderManifestEntry> Entries { get; }
    }

    public sealed class FolderManifestDiff
    {
        public FolderManifestDiff(
            IReadOnlyList<FolderManifestEntry> added,
            IReadOnlyList<FolderManifestEntry> removed,
            IReadOnlyList<FolderManifestEntry> modified,
            IReadOnlyList<FolderManifestEntry> unchanged)
        {
            Added = added ?? Array.Empty<FolderManifestEntry>();
            Removed = removed ?? Array.Empty<FolderManifestEntry>();
            Modified = modified ?? Array.Empty<FolderManifestEntry>();
            Unchanged = unchanged ?? Array.Empty<FolderManifestEntry>();
        }

        public IReadOnlyList<FolderManifestEntry> Added { get; }
        public IReadOnlyList<FolderManifestEntry> Removed { get; }
        public IReadOnlyList<FolderManifestEntry> Modified { get; }
        public IReadOnlyList<FolderManifestEntry> Unchanged { get; }
        public bool HasChanges => Added.Count > 0 || Removed.Count > 0 || Modified.Count > 0;
    }

    internal static class FolderContentFingerprinter
    {
        public const int SampleWindowBytes = 4096;
        public const int FullSampleThresholdBytes = SampleWindowBytes * 3; // 12 KiB
        private const int FullHashChunkBytes = 64 * 1024;

        /// <summary>
        /// Computes a streaming SHA-256 content fingerprint without loading the file into RAM.
        /// In <see cref="ContentFingerprintMode.Sampled"/> mode, hashes at most 12 KiB (header, middle, tail
        /// windows or the entire file when &lt;= 12 KiB). In <see cref="ContentFingerprintMode.Full"/> mode,
        /// streams the entire file in bounded 64 KiB pooled chunks.
        /// </summary>
        public static string ComputeFileContentFingerprint(
            string filePath,
            long expectedSize,
            ContentFingerprintMode mode,
            out long bytesReadTotal)
        {
            bytesReadTotal = 0;
            if (string.IsNullOrWhiteSpace(filePath))
            {
                return string.Empty;
            }

            using var handle = File.OpenHandle(
                filePath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete,
                mode == ContentFingerprintMode.Full || expectedSize <= FullSampleThresholdBytes
                    ? FileOptions.SequentialScan
                    : FileOptions.RandomAccess);

            long fileLength = RandomAccess.GetLength(handle);
            using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

            Span<byte> headerMeta = stackalloc byte[12];
            BinaryPrimitives.WriteInt32LittleEndian(headerMeta.Slice(0, 4), mode == ContentFingerprintMode.Full ? 2 : 1);
            BinaryPrimitives.WriteInt64LittleEndian(headerMeta.Slice(4, 8), fileLength);
            hasher.AppendData(headerMeta);

            if (fileLength <= 0)
            {
                return Convert.ToHexStringLower(hasher.GetHashAndReset());
            }

            if (mode == ContentFingerprintMode.Full || fileLength <= FullSampleThresholdBytes)
            {
                int chunkSize = (int)Math.Min(FullHashChunkBytes, fileLength);
                byte[] buffer = ArrayPool<byte>.Shared.Rent(Math.Max(1, chunkSize));
                try
                {
                    long offset = 0;
                    while (offset < fileLength)
                    {
                        int toRead = (int)Math.Min(buffer.Length, fileLength - offset);
                        int read = RandomAccess.Read(handle, buffer.AsSpan(0, toRead), offset);
                        if (read <= 0)
                        {
                            break;
                        }

                        hasher.AppendData(buffer.AsSpan(0, read));
                        offset += read;
                        bytesReadTotal += read;
                    }
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(buffer);
                }

                return Convert.ToHexStringLower(hasher.GetHashAndReset());
            }

            byte[] window = ArrayPool<byte>.Shared.Rent(SampleWindowBytes);
            try
            {
                bytesReadTotal += AppendSampleWindow(hasher, handle, window, 0L, SampleWindowBytes);

                long midOffset = Math.Max((long)SampleWindowBytes, (fileLength / 2L) - (SampleWindowBytes / 2));
                int midLength = (int)Math.Min(SampleWindowBytes, fileLength - midOffset);
                if (midLength > 0)
                {
                    bytesReadTotal += AppendSampleWindow(hasher, handle, window, midOffset, midLength);
                }

                long tailOffset = Math.Max(0L, fileLength - SampleWindowBytes);
                int tailLength = (int)Math.Min(SampleWindowBytes, fileLength - tailOffset);
                if (tailLength > 0)
                {
                    bytesReadTotal += AppendSampleWindow(hasher, handle, window, tailOffset, tailLength);
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(window);
            }

            return Convert.ToHexStringLower(hasher.GetHashAndReset());
        }

        public static string ComputeOrFallbackFingerprint(
            ScannedFileInfo file,
            ContentFingerprintMode mode,
            bool requireExactMetadataMatch = true)
        {
            if (file == null)
            {
                return string.Empty;
            }

            if (!string.IsNullOrWhiteSpace(file.Path)
                && !ArchiveContainerReader.TrySplitVirtualPath(file.Path, out _, out _))
            {
                try
                {
                    var info = new FileInfo(file.Path);
                    if (info.Exists)
                    {
                        bool metadataMatches = !requireExactMetadataMatch
                            || (info.Length == file.Size
                                && (file.LastWriteTimeUtcTicks == 0 || info.LastWriteTimeUtc.Ticks == file.LastWriteTimeUtcTicks));
                        if (metadataMatches)
                        {
                            var prefix = mode == ContentFingerprintMode.Full ? "f:" : "s:";
                            return prefix + ComputeFileContentFingerprint(file.Path, info.Length, mode, out _);
                        }
                    }
                }
                catch
                {
                    // Synthetic or inaccessible file path: fall back to scanned metadata sample hash.
                }
            }

            return string.Create(
                CultureInfo.InvariantCulture,
                $"m:{file.Size}:{file.LastWriteTimeUtcTicks}:{file.ContentSampleHash:x16}");
        }

        private static long AppendSampleWindow(
            IncrementalHash hasher,
            Microsoft.Win32.SafeHandles.SafeFileHandle handle,
            byte[] buffer,
            long offset,
            int length)
        {
            Span<byte> tag = stackalloc byte[12];
            BinaryPrimitives.WriteInt64LittleEndian(tag.Slice(0, 8), offset);
            BinaryPrimitives.WriteInt32LittleEndian(tag.Slice(8, 4), length);
            hasher.AppendData(tag);

            int totalRead = 0;
            while (totalRead < length)
            {
                int read = RandomAccess.Read(handle, buffer.AsSpan(totalRead, length - totalRead), offset + totalRead);
                if (read <= 0)
                {
                    break;
                }
                totalRead += read;
            }

            if (totalRead > 0)
            {
                hasher.AppendData(buffer.AsSpan(0, totalRead));
            }

            return totalRead;
        }
    }
}

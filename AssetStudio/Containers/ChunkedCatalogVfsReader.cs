#nullable enable
using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using AssetStudio.Security;

namespace AssetStudio.Containers
{
    [Flags]
    public enum ChunkedVfsEntryFlags : byte
    {
        None = 0,
        Encrypted = 1 << 0
    }

    /// <summary>
    /// Compact value-type metadata for a single virtual file stored inside a chunked catalog VFS.
    /// Kept free of managed object references so hundreds of thousands of entries incur zero Gen2 GC scan cost.
    /// </summary>
    public readonly struct ChunkedVfsEntry
    {
        public int ChunkIndex { get; }
        public long Offset { get; }
        public long Length { get; }
        public long IvSeed { get; }
        public byte BlockType { get; }
        public ChunkedVfsEntryFlags Flags { get; }

        public bool IsEncrypted => (Flags & ChunkedVfsEntryFlags.Encrypted) != 0;

        public ChunkedVfsEntry(
            int chunkIndex,
            long offset,
            long length,
            long ivSeed,
            byte blockType,
            ChunkedVfsEntryFlags flags)
        {
            ChunkIndex = chunkIndex;
            Offset = offset;
            Length = length;
            IvSeed = ivSeed;
            BlockType = blockType;
            Flags = flags;
        }
    }

    /// <summary>
    /// Metadata describing a resolved content-addressed chunk blob backing one or more VFS entries.
    /// </summary>
    public sealed class ChunkedVfsChunkInfo
    {
        public int ChunkIndex { get; }
        public string ChunkMd5Hex { get; }
        public string PhysicalPath { get; }
        public long DeclaredLength { get; }
        public long ActualFileLength { get; }
        public long LastWriteTimeUtcTicks { get; }
        public string GroupDirectoryName { get; }
        public byte BlockType { get; }
        public bool IsAvailableOnDisk { get; }

        internal ChunkedVfsChunkInfo(
            int chunkIndex,
            string chunkMd5Hex,
            string physicalPath,
            long declaredLength,
            long actualFileLength,
            long lastWriteTimeUtcTicks,
            string groupDirectoryName,
            byte blockType,
            bool isAvailableOnDisk)
        {
            ChunkIndex = chunkIndex;
            ChunkMd5Hex = chunkMd5Hex;
            PhysicalPath = physicalPath;
            DeclaredLength = declaredLength;
            ActualFileLength = actualFileLength;
            LastWriteTimeUtcTicks = lastWriteTimeUtcTicks;
            GroupDirectoryName = groupDirectoryName;
            BlockType = blockType;
            IsAvailableOnDisk = isAvailableOnDisk;
        }
    }

    /// <summary>
    /// Summary of an individual binary catalog group selected by the overlay resolver.
    /// </summary>
    public sealed class ChunkedVfsCatalogSummary
    {
        public string GroupKey { get; }
        public string GroupName { get; }
        public string GroupDirectoryName { get; }
        public string CatalogPath { get; }
        public int CodeVersion { get; }
        public int CatalogVersion { get; }
        public byte BlockType { get; }
        public int DeclaredFileCount { get; }
        public int ParsedEntryCount { get; }
        public int ChunkCount { get; }

        internal ChunkedVfsCatalogSummary(
            string groupKey,
            string groupName,
            string groupDirectoryName,
            string catalogPath,
            int codeVersion,
            int catalogVersion,
            byte blockType,
            int declaredFileCount,
            int parsedEntryCount,
            int chunkCount)
        {
            GroupKey = groupKey;
            GroupName = groupName;
            GroupDirectoryName = groupDirectoryName;
            CatalogPath = catalogPath;
            CodeVersion = codeVersion;
            CatalogVersion = catalogVersion;
            BlockType = blockType;
            DeclaredFileCount = declaredFileCount;
            ParsedEntryCount = parsedEntryCount;
            ChunkCount = chunkCount;
        }
    }

    /// <summary>
    /// Parsed representation of a single binary catalog file prior to multi-layer overlay merging.
    /// </summary>
    public sealed class ParsedChunkedCatalog
    {
        public string CatalogPath { get; }
        public string GroupDirectoryPath { get; }
        public string GroupDirectoryName { get; }
        public string GroupKey { get; }
        public string GroupName { get; }
        public long DirectoryHash { get; }
        public int CodeVersion { get; }
        public int CatalogVersion { get; }
        public byte BlockType { get; }
        public int DeclaredFileCount { get; }
        public long TotalChunksLength { get; }
        public long FooterTimestamp { get; }
        public IReadOnlyList<ParsedChunkDescriptor> Chunks { get; }
        public IReadOnlyList<ParsedCatalogEntry> Entries { get; }
        public IReadOnlyList<(string RawPath, string Reason)> RejectedUnsafeEntries { get; }

        internal ParsedChunkedCatalog(
            string catalogPath,
            string groupDirectoryPath,
            string groupDirectoryName,
            string groupKey,
            string groupName,
            long directoryHash,
            int codeVersion,
            int catalogVersion,
            byte blockType,
            int declaredFileCount,
            long totalChunksLength,
            long footerTimestamp,
            List<ParsedChunkDescriptor> chunks,
            List<ParsedCatalogEntry> entries,
            List<(string RawPath, string Reason)> rejectedUnsafeEntries)
        {
            CatalogPath = catalogPath;
            GroupDirectoryPath = groupDirectoryPath;
            GroupDirectoryName = groupDirectoryName;
            GroupKey = groupKey;
            GroupName = groupName;
            DirectoryHash = directoryHash;
            CodeVersion = codeVersion;
            CatalogVersion = catalogVersion;
            BlockType = blockType;
            DeclaredFileCount = declaredFileCount;
            TotalChunksLength = totalChunksLength;
            FooterTimestamp = footerTimestamp;
            Chunks = chunks;
            Entries = entries;
            RejectedUnsafeEntries = rejectedUnsafeEntries;
        }
    }

    public readonly struct ParsedChunkDescriptor
    {
        public string ChunkMd5Hex { get; }
        public long DeclaredLength { get; }
        public byte BlockType { get; }
        public ulong MainTag { get; }

        public ParsedChunkDescriptor(string chunkMd5Hex, long declaredLength, byte blockType, ulong mainTag)
        {
            ChunkMd5Hex = chunkMd5Hex;
            DeclaredLength = declaredLength;
            BlockType = blockType;
            MainTag = mainTag;
        }
    }

    public readonly struct ParsedCatalogEntry
    {
        public int LocalChunkIndex { get; }
        public string NormalizedPath { get; }
        public long Offset { get; }
        public long Length { get; }
        public long IvSeed { get; }
        public byte BlockType { get; }
        public ChunkedVfsEntryFlags Flags { get; }

        public bool IsEncrypted => (Flags & ChunkedVfsEntryFlags.Encrypted) != 0;

        public ParsedCatalogEntry(
            int localChunkIndex,
            string normalizedPath,
            long offset,
            long length,
            long ivSeed,
            byte blockType,
            ChunkedVfsEntryFlags flags)
        {
            LocalChunkIndex = localChunkIndex;
            NormalizedPath = normalizedPath;
            Offset = offset;
            Length = length;
            IvSeed = ivSeed;
            BlockType = blockType;
            Flags = flags;
        }
    }

    /// <summary>
    /// Memory-less, zero-extraction streaming reader for chunked binary catalog VFS containers
    /// (catalog versions 3, 4, and 5; plaintext or user-configured ChaCha20; multi-layer versioned overlays).
    /// Stores entries in compact unmanaged SoA arrays with a packed UTF-8 path slab, shares one ref-counted
    /// <see cref="SharedFileHandle"/> per physical chunk blob, and exposes zero-copy <see cref="SubStream"/>
    /// slices (optionally wrapped in random-access <see cref="CipherTransformStream"/> for encrypted entries).
    /// </summary>
    public sealed class ChunkedCatalogVfsReader : IDisposable
    {
        private const int MinimumEntryBytes = 2 + 8 + 16 + 16 + 8 + 8 + 1 + 1;
        private const int MinimumChunkBytes = 16 + 16 + 8 + 1 + 4;
        private const int V5FooterBytes = 10;

        private readonly ChunkedCatalogVfsProfile _profile;
        private readonly byte[]? _keyBytes;
        private readonly ChunkedVfsChunkInfo[] _chunks;
        private readonly ChunkedVfsEntry[] _entries;
        private readonly byte[] _pathUtf8Slab;
        private readonly int[] _pathStartOffsets;
        private readonly int[] _pathByteLengths;
        private readonly int[] _chunkPathHashBuckets;
        private readonly int[] _chunkPathHashNext;
        private readonly int[] _relPathHashBuckets;
        private readonly int[] _relPathHashNext;
        private readonly Dictionary<string, int> _chunkIndexByPhysicalPath;
        private readonly List<ChunkedVfsCatalogSummary> _catalogSummaries;
        private readonly List<(string RawPath, string Reason)> _rejectedUnsafeEntries;
        private readonly HashSet<string> _consumedPhysicalFiles;
        private readonly SharedFileHandle?[] _chunkHandles;
        private readonly object _handleLock = new();
        private int _disposed;

        public string RootPath { get; }
        public ChunkedCatalogVfsProfile Profile => _profile.Clone();
        public int EntryCount => _entries.Length;
        public int ChunkCount => _chunks.Length;
        public int MissingChunkCount { get; }
        public IReadOnlyList<ChunkedVfsCatalogSummary> Catalogs => _catalogSummaries;
        public IReadOnlyList<(string RawPath, string Reason)> RejectedUnsafeEntries => _rejectedUnsafeEntries;
        public IReadOnlySet<string> ConsumedPhysicalFiles => _consumedPhysicalFiles;

        public int ActiveSharedHandleCount
        {
            get
            {
                int count = 0;
                for (int i = 0; i < _chunkHandles.Length; i++)
                {
                    if (Volatile.Read(ref _chunkHandles[i]) != null)
                    {
                        count++;
                    }
                }
                return count;
            }
        }

        private ChunkedCatalogVfsReader(
            string rootPath,
            ChunkedCatalogVfsProfile profile,
            byte[]? keyBytes,
            ChunkedVfsChunkInfo[] chunks,
            ChunkedVfsEntry[] entries,
            byte[] pathUtf8Slab,
            int[] pathStartOffsets,
            int[] pathByteLengths,
            List<ChunkedVfsCatalogSummary> catalogSummaries,
            List<(string RawPath, string Reason)> rejectedUnsafeEntries,
            HashSet<string> consumedPhysicalFiles)
        {
            RootPath = rootPath;
            _profile = profile;
            _keyBytes = keyBytes;
            _chunks = chunks;
            _entries = entries;
            _pathUtf8Slab = pathUtf8Slab;
            _pathStartOffsets = pathStartOffsets;
            _pathByteLengths = pathByteLengths;
            _catalogSummaries = catalogSummaries;
            _rejectedUnsafeEntries = rejectedUnsafeEntries;
            _consumedPhysicalFiles = consumedPhysicalFiles;
            _chunkHandles = new SharedFileHandle?[chunks.Length];

            int missing = 0;
            _chunkIndexByPhysicalPath = new Dictionary<string, int>(chunks.Length, SafePathValidator.PathComparer);
            for (int i = 0; i < chunks.Length; i++)
            {
                if (!chunks[i].IsAvailableOnDisk)
                {
                    missing++;
                }
                if (!string.IsNullOrEmpty(chunks[i].PhysicalPath))
                {
                    _chunkIndexByPhysicalPath[NormalizePathKey(chunks[i].PhysicalPath)] = i;
                }
            }
            MissingChunkCount = missing;

            int bucketCount = ComputeBucketCount(entries.Length);
            _chunkPathHashBuckets = new int[bucketCount];
            _chunkPathHashNext = new int[entries.Length];
            _relPathHashBuckets = new int[bucketCount];
            _relPathHashNext = new int[entries.Length];
            Array.Fill(_chunkPathHashBuckets, -1);
            Array.Fill(_relPathHashBuckets, -1);

            int bucketMask = bucketCount - 1;
            for (int i = 0; i < entries.Length; i++)
            {
                ReadOnlySpan<byte> pathUtf8 = _pathUtf8Slab.AsSpan(_pathStartOffsets[i], _pathByteLengths[i]);
                ulong pathHash = ComputeFnv1aIgnoreAsciiCase(pathUtf8);
                int relBucket = (int)(pathHash & (uint)bucketMask);
                _relPathHashNext[i] = _relPathHashBuckets[relBucket];
                _relPathHashBuckets[relBucket] = i;

                ulong combinedHash = CombineHash(pathHash, (uint)entries[i].ChunkIndex);
                int chunkBucket = (int)(combinedHash & (uint)bucketMask);
                _chunkPathHashNext[i] = _chunkPathHashBuckets[chunkBucket];
                _chunkPathHashBuckets[chunkBucket] = i;
            }
        }

        public static bool TryOpen(
            string rootPath,
            ChunkedCatalogVfsProfile profile,
            [NotNullWhen(true)] out ChunkedCatalogVfsReader? reader,
            CancellationToken cancellationToken = default)
            => TryOpen(rootPath, profile, discoveredFiles: null, out reader, cancellationToken);

        public static bool TryOpen(
            string rootPath,
            ChunkedCatalogVfsProfile profile,
            IReadOnlyList<string>? discoveredFiles,
            [NotNullWhen(true)] out ChunkedCatalogVfsReader? reader,
            CancellationToken cancellationToken = default)
        {
            reader = null;
            if (string.IsNullOrWhiteSpace(rootPath) || profile == null || !profile.Enabled || !Directory.Exists(rootPath))
            {
                return false;
            }

            if (!profile.Validate(out _))
            {
                return false;
            }

            return ChunkedVfsOverlayResolver.TryResolveAndBuild(rootPath, profile.Clone(), discoveredFiles, out reader, cancellationToken);
        }

        public static bool TryOpen(
            string rootPath,
            IReadOnlyList<ChunkedCatalogVfsProfile> profiles,
            [NotNullWhen(true)] out ChunkedCatalogVfsReader? reader,
            CancellationToken cancellationToken = default)
            => TryOpen(rootPath, profiles, discoveredFiles: null, out reader, cancellationToken);

        public static bool TryOpen(
            string rootPath,
            IReadOnlyList<ChunkedCatalogVfsProfile> profiles,
            IReadOnlyList<string>? discoveredFiles,
            [NotNullWhen(true)] out ChunkedCatalogVfsReader? reader,
            CancellationToken cancellationToken = default)
        {
            reader = null;
            if (string.IsNullOrWhiteSpace(rootPath) || profiles == null || profiles.Count == 0 || !Directory.Exists(rootPath))
            {
                return false;
            }

            for (int i = 0; i < profiles.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (TryOpen(rootPath, profiles[i], discoveredFiles, out reader, cancellationToken))
                {
                    return true;
                }
            }

            return false;
        }

        public ChunkedVfsEntry GetEntry(int index)
        {
            if ((uint)index >= (uint)_entries.Length)
            {
                throw new ArgumentOutOfRangeException(nameof(index));
            }
            return _entries[index];
        }

        public ChunkedVfsChunkInfo GetChunkInfo(int chunkIndex)
        {
            if ((uint)chunkIndex >= (uint)_chunks.Length)
            {
                throw new ArgumentOutOfRangeException(nameof(chunkIndex));
            }
            return _chunks[chunkIndex];
        }

        public string GetRelativePath(int index)
        {
            if ((uint)index >= (uint)_entries.Length)
            {
                throw new ArgumentOutOfRangeException(nameof(index));
            }
            return Encoding.UTF8.GetString(_pathUtf8Slab, _pathStartOffsets[index], _pathByteLengths[index]);
        }

        public string GetChunkPhysicalPath(int index)
        {
            if ((uint)index >= (uint)_entries.Length)
            {
                throw new ArgumentOutOfRangeException(nameof(index));
            }
            return _chunks[_entries[index].ChunkIndex].PhysicalPath;
        }

        public string GetVirtualPath(int index)
        {
            if ((uint)index >= (uint)_entries.Length)
            {
                throw new ArgumentOutOfRangeException(nameof(index));
            }
            string chunkPath = _chunks[_entries[index].ChunkIndex].PhysicalPath;
            string relativePath = Encoding.UTF8.GetString(_pathUtf8Slab, _pathStartOffsets[index], _pathByteLengths[index]);
            return ArchiveContainerReader.FormatVirtualPath(chunkPath, relativePath);
        }

        public bool IsEntryBackedOnDisk(int index)
        {
            if ((uint)index >= (uint)_entries.Length)
            {
                return false;
            }
            ref readonly var entry = ref _entries[index];
            var chunk = _chunks[entry.ChunkIndex];
            return chunk.IsAvailableOnDisk
                && entry.Offset >= 0
                && entry.Length >= 0
                && entry.Offset <= chunk.ActualFileLength
                && entry.Length <= chunk.ActualFileLength - entry.Offset;
        }

        public bool TryFindEntry(string virtualOrRelativePath, out int entryIndex)
        {
            entryIndex = -1;
            if (string.IsNullOrWhiteSpace(virtualOrRelativePath) || _entries.Length == 0)
            {
                return false;
            }

            int bucketMask = _relPathHashBuckets.Length - 1;
            if (ArchiveContainerReader.TrySplitVirtualPath(virtualOrRelativePath, out string physicalChunkPath, out string entryRelPath))
            {
                if (!TryNormalizeLookupPath(entryRelPath, out string normalizedRel))
                {
                    return false;
                }

                string chunkKey = NormalizePathKey(physicalChunkPath);
                if (_chunkIndexByPhysicalPath.TryGetValue(chunkKey, out int chunkIdx))
                {
                    if (TryFindInChunkBucket(chunkIdx, normalizedRel, bucketMask, out entryIndex))
                    {
                        return true;
                    }
                }

                // Fallback: look up by relative path if caller supplied a different physical prefix alias.
                return TryFindInRelBucket(normalizedRel, bucketMask, out entryIndex);
            }

            if (!TryNormalizeLookupPath(virtualOrRelativePath, out string normalized))
            {
                return false;
            }

            return TryFindInRelBucket(normalized, bucketMask, out entryIndex);
        }

        public bool TryGetEntryMetadata(
            string virtualOrRelativePath,
            out ChunkedVfsEntry entry,
            out string relativePath,
            [NotNullWhen(true)] out ChunkedVfsChunkInfo? chunkInfo)
        {
            if (TryFindEntry(virtualOrRelativePath, out int idx))
            {
                entry = _entries[idx];
                relativePath = GetRelativePath(idx);
                chunkInfo = _chunks[entry.ChunkIndex];
                return true;
            }

            entry = default;
            relativePath = string.Empty;
            chunkInfo = null;
            return false;
        }

        /// <summary>
        /// Opens a lazy, seekable, zero-copy stream over the specified VFS entry.
        /// Plaintext entries return a direct <see cref="SubStream"/> backed by a shared <see cref="SharedFileHandle"/>;
        /// encrypted entries wrap that slice in a random-access <see cref="CipherTransformStream"/>.
        /// </summary>
        public Stream OpenEntryStream(int entryIndex)
        {
            ThrowIfDisposed();
            if ((uint)entryIndex >= (uint)_entries.Length)
            {
                throw new ArgumentOutOfRangeException(nameof(entryIndex));
            }

            ref readonly var entry = ref _entries[entryIndex];
            var chunk = _chunks[entry.ChunkIndex];
            if (!chunk.IsAvailableOnDisk || string.IsNullOrEmpty(chunk.PhysicalPath))
            {
                throw new FileNotFoundException(
                    $"Chunk blob '{chunk.ChunkMd5Hex}{_profile.NormalizedChunkExtension}' for entry '{GetRelativePath(entryIndex)}' was not found on disk.",
                    chunk.PhysicalPath);
            }

            if (entry.Offset < 0
                || entry.Length < 0
                || entry.Offset > chunk.ActualFileLength
                || entry.Length > chunk.ActualFileLength - entry.Offset)
            {
                throw new InvalidDataException(
                    $"VFS entry '{GetRelativePath(entryIndex)}' range [{entry.Offset}, {entry.Offset + entry.Length}) exceeds chunk file length {chunk.ActualFileLength}.");
            }

            SharedFileHandle handle = GetOrAcquireChunkHandle(entry.ChunkIndex, chunk.PhysicalPath);
            var slice = new SubStream(handle, entry.Offset, entry.Length);

            if (!entry.IsEncrypted)
            {
                return slice;
            }

            if (_profile.CipherKind != ChunkedVfsCipherKind.ChaCha20 || _keyBytes == null || _keyBytes.Length != ChunkedCatalogVfsProfile.ChaCha20KeyByteLength)
            {
                slice.Dispose();
                throw new InvalidOperationException(
                    $"VFS entry '{GetRelativePath(entryIndex)}' is marked encrypted, but profile '{_profile.ProfileId}' has no valid ChaCha20 key configured.");
            }

            try
            {
                byte[] nonce = new byte[ChunkedCatalogVfsProfile.ChaCha20NonceByteLength];
                BinaryPrimitives.WriteInt32LittleEndian(nonce.AsSpan(0, 4), _profile.EntryNoncePrefix);
                BinaryPrimitives.WriteInt64LittleEndian(nonce.AsSpan(4, 8), entry.IvSeed);

                return new CipherTransformStream(
                    slice,
                    StreamCipherAlgorithm.ChaCha20,
                    _keyBytes,
                    nonce,
                    headerSkipBytes: 0,
                    rangeStart: 0,
                    rangeLength: -1,
                    pkcs7Padding: false,
                    counterStart: _profile.InitialCounter,
                    counterLittleEndian: false);
            }
            catch
            {
                slice.Dispose();
                throw;
            }
        }

        public bool TryOpenVirtualStream(
            string virtualPath,
            [NotNullWhen(true)] out Stream? stream,
            [NotNullWhen(true)] out string? entryName)
        {
            stream = null;
            entryName = null;

            if (Volatile.Read(ref _disposed) != 0 || !TryFindEntry(virtualPath, out int entryIndex))
            {
                return false;
            }

            if (!IsEntryBackedOnDisk(entryIndex))
            {
                return false;
            }

            stream = OpenEntryStream(entryIndex);
            string relPath = GetRelativePath(entryIndex);
            entryName = ArchiveContainerReader.GetVirtualFileName(relPath);
            return true;
        }

        /// <summary>
        /// Parses and validates a single binary catalog file (versions 3, 4, or 5) using pooled memory.
        /// Returns false cleanly on wrong key, CRC32 mismatch, or structural corruption.
        /// </summary>
        public static bool TryParseCatalogFile(
            string catalogPath,
            ChunkedCatalogVfsProfile profile,
            [NotNullWhen(true)] out ParsedChunkedCatalog? parsed,
            out string? error)
        {
            parsed = null;
            error = null;

            if (string.IsNullOrWhiteSpace(catalogPath) || profile == null)
            {
                error = "Catalog path and profile are required.";
                return false;
            }

            if (!profile.Validate(out string? profileError))
            {
                error = profileError;
                return false;
            }

            if (!File.Exists(catalogPath))
            {
                error = $"Catalog file '{catalogPath}' does not exist.";
                return false;
            }

            byte[]? rented = null;
            int payloadLength = 0;
            try
            {
                using var fs = new FileStream(
                    catalogPath,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete,
                    bufferSize: 64 * 1024,
                    FileOptions.SequentialScan);

                long fileLength = fs.Length;
                int headerOffset = profile.CipherKind == ChunkedVfsCipherKind.ChaCha20 ? profile.CatalogNonceLength : 0;
                int minTotal = headerOffset + (profile.VerifyTrailingCrc32 ? 4 : 0) + 27;
                if (fileLength < minTotal || fileLength - headerOffset > Array.MaxLength)
                {
                    error = $"Catalog file length {fileLength} is out of valid range.";
                    return false;
                }

                payloadLength = (int)(fileLength - headerOffset);
                rented = ArrayPool<byte>.Shared.Rent(payloadLength);
                Span<byte> plainSpan = rented.AsSpan(0, payloadLength);

                if (profile.CipherKind == ChunkedVfsCipherKind.ChaCha20)
                {
                    byte[] nonce = new byte[profile.CatalogNonceLength];
                    ReadExact(fs, nonce);

                    profile.TryGetKeyBytes(out byte[] keyBytes);
                    using var cipherStream = new CipherTransformStream(
                        fs,
                        StreamCipherAlgorithm.ChaCha20,
                        keyBytes,
                        nonce,
                        headerSkipBytes: headerOffset,
                        rangeStart: 0,
                        rangeLength: -1,
                        pkcs7Padding: false,
                        counterStart: profile.InitialCounter,
                        counterLittleEndian: false)
                    {
                        LeaveBaseStreamOpen = true
                    };
                    ReadExact(cipherStream, plainSpan);
                }
                else
                {
                    ReadExact(fs, plainSpan);
                }

                ReadOnlySpan<byte> bodySpan = plainSpan;
                if (profile.VerifyTrailingCrc32)
                {
                    if (bodySpan.Length < 4)
                    {
                        error = "Catalog payload too short for CRC32 trailer.";
                        return false;
                    }

                    ReadOnlySpan<byte> dataWithoutCrc = bodySpan.Slice(0, bodySpan.Length - 4);
                    uint expectedCrc = BinaryPrimitives.ReadUInt32LittleEndian(bodySpan.Slice(bodySpan.Length - 4, 4));
                    uint actualCrc = IeeeCrc32.Compute(dataWithoutCrc);
                    if (expectedCrc != actualCrc)
                    {
                        error = $"Catalog CRC32 mismatch (expected 0x{expectedCrc:X8}, computed 0x{actualCrc:X8}).";
                        return false;
                    }

                    bodySpan = dataWithoutCrc;
                }

                return TryParseCatalogBody(catalogPath, bodySpan, out parsed, out error);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            {
                error = ex.Message;
                return false;
            }
            finally
            {
                if (rented != null)
                {
                    // Zero decrypted catalog scratch memory before returning to pool.
                    Array.Clear(rented, 0, Math.Min(rented.Length, Math.Max(0, payloadLength)));
                    ArrayPool<byte>.Shared.Return(rented);
                }
            }
        }

        internal static bool TryParseCatalogBody(
            string catalogPath,
            ReadOnlySpan<byte> body,
            [NotNullWhen(true)] out ParsedChunkedCatalog? parsed,
            out string? error)
        {
            parsed = null;
            error = null;

            int pos = 0;
            if (!TryReadInt32(body, ref pos, out int rawVersion))
            {
                error = "Truncated catalog version header.";
                return false;
            }

            int codeVersion;
            int catalogVersion;
            if (rawVersion < 11)
            {
                if (rawVersion < 1)
                {
                    error = $"Unsupported catalog code version {rawVersion}.";
                    return false;
                }
                codeVersion = rawVersion;
                if (!TryReadInt32(body, ref pos, out catalogVersion))
                {
                    error = "Truncated catalog build version.";
                    return false;
                }
            }
            else
            {
                codeVersion = 3;
                catalogVersion = rawVersion;
            }

            if (!TryReadUInt16(body, ref pos, out ushort nameLen) || nameLen == 0 || nameLen > 512 || pos + nameLen > body.Length)
            {
                error = $"Invalid catalog group name length {nameLen}.";
                return false;
            }

            ReadOnlySpan<byte> nameBytes = body.Slice(pos, nameLen);
            if (!IsPlausibleAsciiIdentifier(nameBytes))
            {
                error = "Catalog group name contains non-printable control characters.";
                return false;
            }
            string groupName = Encoding.UTF8.GetString(nameBytes);
            pos += nameLen;

            if (!TryReadInt64(body, ref pos, out long dirHash)
                || !TryReadInt32(body, ref pos, out int declaredFileCount)
                || !TryReadInt64(body, ref pos, out long totalChunksLength)
                || !TryReadByte(body, ref pos, out byte groupBlockType)
                || !TryReadInt32(body, ref pos, out int chunkCount))
            {
                error = "Truncated catalog header fields.";
                return false;
            }

            if (declaredFileCount < 0 || totalChunksLength < 0 || chunkCount < 0)
            {
                error = $"Negative header count/size (files={declaredFileCount}, chunks={chunkCount}, length={totalChunksLength}).";
                return false;
            }

            int tagSize = codeVersion <= 3 ? 0 : (codeVersion == 4 ? 4 : 8);
            long minBytesPerChunk = MinimumChunkBytes + tagSize;
            if ((long)chunkCount * minBytesPerChunk > body.Length - pos)
            {
                error = $"Declared chunk count {chunkCount} exceeds remaining catalog bytes.";
                return false;
            }

            var chunks = new List<ParsedChunkDescriptor>(chunkCount);
            var chunkIndexByMd5 = new Dictionary<string, int>(chunkCount, StringComparer.OrdinalIgnoreCase);
            var entries = new List<ParsedCatalogEntry>(Math.Min(declaredFileCount, 1024));
            var rejectedUnsafe = new List<(string RawPath, string Reason)>();

            int minBytesPerEntry = MinimumEntryBytes + tagSize;
            Span<byte> currentChunkMd5 = stackalloc byte[16];

            for (int ci = 0; ci < chunkCount; ci++)
            {
                if (pos + MinimumChunkBytes + tagSize > body.Length)
                {
                    error = $"Truncated chunk header at index {ci}.";
                    return false;
                }

                ReadOnlySpan<byte> chunkMd5Span = body.Slice(pos, 16);
                chunkMd5Span.CopyTo(currentChunkMd5);
                string chunkMd5Hex = Convert.ToHexString(chunkMd5Span);
                pos += 16;

                // Skip contentMd5 (16 bytes).
                pos += 16;

                long chunkDeclaredLength = BinaryPrimitives.ReadInt64LittleEndian(body.Slice(pos, 8));
                pos += 8;
                if (chunkDeclaredLength < 0)
                {
                    error = $"Negative chunk length {chunkDeclaredLength} at index {ci}.";
                    return false;
                }

                byte chunkBlockType = body[pos++];
                ulong mainTag = 0;
                if (tagSize == 4)
                {
                    mainTag = BinaryPrimitives.ReadUInt32LittleEndian(body.Slice(pos, 4));
                    pos += 4;
                }
                else if (tagSize == 8)
                {
                    mainTag = BinaryPrimitives.ReadUInt64LittleEndian(body.Slice(pos, 8));
                    pos += 8;
                }

                int fileCount = BinaryPrimitives.ReadInt32LittleEndian(body.Slice(pos, 4));
                pos += 4;
                if (fileCount < 0 || (long)fileCount * minBytesPerEntry > body.Length - pos)
                {
                    error = $"Invalid chunk file count {fileCount} at chunk {ci}.";
                    return false;
                }

                if (!chunkIndexByMd5.TryGetValue(chunkMd5Hex, out int currentChunkIndex))
                {
                    currentChunkIndex = chunks.Count;
                    chunks.Add(new ParsedChunkDescriptor(chunkMd5Hex, chunkDeclaredLength, chunkBlockType, mainTag));
                    chunkIndexByMd5[chunkMd5Hex] = currentChunkIndex;
                }

                if (entries.Capacity < entries.Count + fileCount)
                {
                    entries.EnsureCapacity(entries.Count + fileCount);
                }

                for (int fi = 0; fi < fileCount; fi++)
                {
                    if (!TryReadUInt16(body, ref pos, out ushort fnLen) || pos + fnLen + (MinimumEntryBytes - 2) + tagSize > body.Length)
                    {
                        error = $"Truncated file entry {fi} in chunk {ci}.";
                        return false;
                    }

                    string rawPath = Encoding.UTF8.GetString(body.Slice(pos, fnLen));
                    pos += fnLen;

                    // Skip fnHash (8 bytes).
                    pos += 8;

                    ReadOnlySpan<byte> fileChunkMd5Span = body.Slice(pos, 16);
                    pos += 16;

                    // Skip fileDataMd5 (16 bytes).
                    pos += 16;

                    long fileOffset = BinaryPrimitives.ReadInt64LittleEndian(body.Slice(pos, 8));
                    pos += 8;
                    long fileLength = BinaryPrimitives.ReadInt64LittleEndian(body.Slice(pos, 8));
                    pos += 8;

                    byte fileBlockType = body[pos++];
                    bool useEncrypt = body[pos++] != 0;

                    long ivSeed = 0;
                    if (useEncrypt)
                    {
                        if (!TryReadInt64(body, ref pos, out ivSeed))
                        {
                            error = $"Truncated IV seed at file entry {fi} in chunk {ci}.";
                            return false;
                        }
                    }

                    if (tagSize > 0)
                    {
                        if (pos + tagSize > body.Length)
                        {
                            error = $"Truncated file tag at file entry {fi} in chunk {ci}.";
                            return false;
                        }
                        pos += tagSize;
                    }

                    if (fileOffset < 0 || fileLength < 0 || fileOffset > long.MaxValue - fileLength)
                    {
                        error = $"Invalid file range (offset={fileOffset}, length={fileLength}) at entry {fi} in chunk {ci}.";
                        return false;
                    }

                    if (!SafePathGuard.TryNormalizeRelativeEntryPath(
                        rawPath,
                        out string normalizedPath,
                        out _,
                        out string? pathError,
                        allowMixedSeparators: true))
                    {
                        rejectedUnsafe.Add((rawPath, pathError ?? "Rejected unsafe VFS entry path."));
                        continue;
                    }

                    int entryChunkIndex = currentChunkIndex;
                    if (!fileChunkMd5Span.SequenceEqual(currentChunkMd5))
                    {
                        string fileChunkMd5Hex = Convert.ToHexString(fileChunkMd5Span);
                        if (!chunkIndexByMd5.TryGetValue(fileChunkMd5Hex, out entryChunkIndex))
                        {
                            entryChunkIndex = chunks.Count;
                            chunks.Add(new ParsedChunkDescriptor(fileChunkMd5Hex, 0, fileBlockType, 0));
                            chunkIndexByMd5[fileChunkMd5Hex] = entryChunkIndex;
                        }
                    }

                    var flags = useEncrypt ? ChunkedVfsEntryFlags.Encrypted : ChunkedVfsEntryFlags.None;
                    entries.Add(new ParsedCatalogEntry(
                        entryChunkIndex,
                        normalizedPath,
                        fileOffset,
                        fileLength,
                        ivSeed,
                        fileBlockType,
                        flags));
                }
            }

            int trailingBytes = body.Length - pos;
            long footerTimestamp = 0;
            if (codeVersion >= 5 && trailingBytes == V5FooterBytes)
            {
                footerTimestamp = BinaryPrimitives.ReadInt64LittleEndian(body.Slice(pos, 8));
                pos += V5FooterBytes;
                trailingBytes = 0;
            }

            if (trailingBytes != 0)
            {
                error = $"Unexpected trailing bytes ({trailingBytes}) after parsing catalog (codeVersion={codeVersion}).";
                return false;
            }

            string fullCatalogPath = Path.GetFullPath(catalogPath);
            string groupDirPath = Path.GetDirectoryName(fullCatalogPath) ?? string.Empty;
            string groupDirName = Path.GetFileName(groupDirPath);
            string catalogStem = Path.GetFileNameWithoutExtension(fullCatalogPath);
            string groupKey = !string.IsNullOrEmpty(groupDirName)
                && string.Equals(groupDirName, catalogStem, StringComparison.OrdinalIgnoreCase)
                ? groupDirName.ToUpperInvariant()
                : $"{groupName}#{dirHash:X16}";

            parsed = new ParsedChunkedCatalog(
                fullCatalogPath,
                groupDirPath,
                groupDirName,
                groupKey,
                groupName,
                dirHash,
                codeVersion,
                catalogVersion,
                groupBlockType,
                declaredFileCount,
                totalChunksLength,
                footerTimestamp,
                chunks,
                entries,
                rejectedUnsafe);
            return true;
        }

        private SharedFileHandle GetOrAcquireChunkHandle(int chunkIndex, string physicalPath)
        {
            var existing = Volatile.Read(ref _chunkHandles[chunkIndex]);
            if (existing != null && !existing.IsDisposed)
            {
                return existing;
            }

            lock (_handleLock)
            {
                ThrowIfDisposed();
                existing = _chunkHandles[chunkIndex];
                if (existing != null && !existing.IsDisposed)
                {
                    return existing;
                }

                var acquired = SharedFileHandle.Acquire(physicalPath);
                Volatile.Write(ref _chunkHandles[chunkIndex], acquired);
                return acquired;
            }
        }

        private bool TryFindInChunkBucket(int chunkIndex, string normalizedRelPath, int bucketMask, out int entryIndex)
        {
            entryIndex = -1;
            int maxUtf8Bytes = Encoding.UTF8.GetMaxByteCount(normalizedRelPath.Length);
            byte[]? rented = maxUtf8Bytes > 512 ? ArrayPool<byte>.Shared.Rent(maxUtf8Bytes) : null;
            try
            {
                Span<byte> utf8Buf = rented != null ? rented.AsSpan(0, maxUtf8Bytes) : stackalloc byte[512];
                int len = Encoding.UTF8.GetBytes(normalizedRelPath, utf8Buf);
                ReadOnlySpan<byte> target = utf8Buf.Slice(0, len);

                ulong combined = CombineHash(ComputeFnv1aIgnoreAsciiCase(target), (uint)chunkIndex);
                int cur = _chunkPathHashBuckets[(int)(combined & (uint)bucketMask)];
                while (cur >= 0)
                {
                    if (_entries[cur].ChunkIndex == chunkIndex
                        && _pathByteLengths[cur] == len
                        && EqualsIgnoreAsciiCase(_pathUtf8Slab.AsSpan(_pathStartOffsets[cur], len), target))
                    {
                        entryIndex = cur;
                        return true;
                    }
                    cur = _chunkPathHashNext[cur];
                }
                return false;
            }
            finally
            {
                if (rented != null)
                {
                    ArrayPool<byte>.Shared.Return(rented);
                }
            }
        }

        private bool TryFindInRelBucket(string normalizedRelPath, int bucketMask, out int entryIndex)
        {
            entryIndex = -1;
            int maxUtf8Bytes = Encoding.UTF8.GetMaxByteCount(normalizedRelPath.Length);
            byte[]? rented = maxUtf8Bytes > 512 ? ArrayPool<byte>.Shared.Rent(maxUtf8Bytes) : null;
            try
            {
                Span<byte> utf8Buf = rented != null ? rented.AsSpan(0, maxUtf8Bytes) : stackalloc byte[512];
                int len = Encoding.UTF8.GetBytes(normalizedRelPath, utf8Buf);
                ReadOnlySpan<byte> target = utf8Buf.Slice(0, len);

                ulong hash = ComputeFnv1aIgnoreAsciiCase(target);
                int cur = _relPathHashBuckets[(int)(hash & (uint)bucketMask)];
                while (cur >= 0)
                {
                    if (_pathByteLengths[cur] == len
                        && EqualsIgnoreAsciiCase(_pathUtf8Slab.AsSpan(_pathStartOffsets[cur], len), target))
                    {
                        entryIndex = cur;
                        return true;
                    }
                    cur = _relPathHashNext[cur];
                }
                return false;
            }
            finally
            {
                if (rented != null)
                {
                    ArrayPool<byte>.Shared.Return(rented);
                }
            }
        }

        private static bool TryNormalizeLookupPath(string raw, out string normalized)
        {
            normalized = string.Empty;
            if (string.IsNullOrWhiteSpace(raw))
            {
                return false;
            }

            string candidate = raw.Replace('\\', '/').TrimStart('/');
            if (candidate.Length == 0)
            {
                return false;
            }

            normalized = candidate;
            return true;
        }

        private static int ComputeBucketCount(int entryCount)
        {
            int target = Math.Max(16, entryCount + (entryCount >> 1) + 1);
            int power = 16;
            while (power < target && power < (1 << 29))
            {
                power <<= 1;
            }
            return power;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static ulong ComputeFnv1aIgnoreAsciiCase(ReadOnlySpan<byte> utf8)
        {
            const ulong offsetBasis = 14695981039346656037UL;
            const ulong prime = 1099511628211UL;
            ulong hash = offsetBasis;
            for (int i = 0; i < utf8.Length; i++)
            {
                byte b = utf8[i];
                if (b is >= (byte)'A' and <= (byte)'Z')
                {
                    b = (byte)(b + 32);
                }
                hash ^= b;
                hash *= prime;
            }
            return hash;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static ulong CombineHash(ulong pathHash, uint chunkIndex)
        {
            ulong h = pathHash ^ (chunkIndex * 0x9E3779B97F4A7C15UL);
            h ^= h >> 33;
            h *= 0xFF51AFD7ED558CCDUL;
            h ^= h >> 33;
            return h;
        }

        private static bool EqualsIgnoreAsciiCase(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b)
        {
            if (a.Length != b.Length)
            {
                return false;
            }

            for (int i = 0; i < a.Length; i++)
            {
                byte ba = a[i];
                byte bb = b[i];
                if (ba == bb)
                {
                    continue;
                }
                if (ba is >= (byte)'A' and <= (byte)'Z') ba = (byte)(ba + 32);
                if (bb is >= (byte)'A' and <= (byte)'Z') bb = (byte)(bb + 32);
                if (ba != bb)
                {
                    return false;
                }
            }
            return true;
        }

        private static bool IsPlausibleAsciiIdentifier(ReadOnlySpan<byte> bytes)
        {
            for (int i = 0; i < bytes.Length; i++)
            {
                byte b = bytes[i];
                if (b < 0x20 || b > 0x7E)
                {
                    return false;
                }
            }
            return true;
        }

        private static void ReadExact(Stream stream, Span<byte> destination)
        {
            int offset = 0;
            while (offset < destination.Length)
            {
                int read = stream.Read(destination.Slice(offset));
                if (read <= 0)
                {
                    throw new EndOfStreamException($"Unexpected end of stream after {offset} of {destination.Length} bytes.");
                }
                offset += read;
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool TryReadByte(ReadOnlySpan<byte> span, ref int pos, out byte value)
        {
            if (pos >= span.Length)
            {
                value = 0;
                return false;
            }
            value = span[pos++];
            return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool TryReadUInt16(ReadOnlySpan<byte> span, ref int pos, out ushort value)
        {
            if (pos + 2 > span.Length)
            {
                value = 0;
                return false;
            }
            value = BinaryPrimitives.ReadUInt16LittleEndian(span.Slice(pos, 2));
            pos += 2;
            return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool TryReadInt32(ReadOnlySpan<byte> span, ref int pos, out int value)
        {
            if (pos + 4 > span.Length)
            {
                value = 0;
                return false;
            }
            value = BinaryPrimitives.ReadInt32LittleEndian(span.Slice(pos, 4));
            pos += 4;
            return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool TryReadInt64(ReadOnlySpan<byte> span, ref int pos, out long value)
        {
            if (pos + 8 > span.Length)
            {
                value = 0;
                return false;
            }
            value = BinaryPrimitives.ReadInt64LittleEndian(span.Slice(pos, 8));
            pos += 8;
            return true;
        }

        internal static string NormalizePathKey(string path)
        {
            try
            {
                return Path.GetFullPath(path);
            }
            catch
            {
                return path;
            }
        }

        private void ThrowIfDisposed()
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                throw new ObjectDisposedException(nameof(ChunkedCatalogVfsReader));
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            lock (_handleLock)
            {
                for (int i = 0; i < _chunkHandles.Length; i++)
                {
                    var handle = Interlocked.Exchange(ref _chunkHandles[i], null);
                    handle?.Release();
                }
            }
        }

        /// <summary>
        /// Resolves multi-layer chunked VFS overlays beneath a project root, selecting the highest-version
        /// catalog per logical group, merging unique groups across layers, and resolving content-addressed
        /// chunk blobs from the winning layer first with fallback to sibling layers.
        /// </summary>
        internal static class ChunkedVfsOverlayResolver
        {
            private readonly record struct DiskChunkFile(string FullPath, long Length, long LastWriteUtcTicks);

            public static bool TryResolveAndBuild(
                string rootPath,
                ChunkedCatalogVfsProfile profile,
                IReadOnlyList<string>? discoveredFiles,
                [NotNullWhen(true)] out ChunkedCatalogVfsReader? reader,
                CancellationToken cancellationToken)
            {
                reader = null;
                string fullRoot = Path.GetFullPath(rootPath);
                string catalogExt = profile.NormalizedCatalogExtension;
                string chunkExt = profile.NormalizedChunkExtension;

                var discoveredCatalogPaths = DiscoverCatalogFiles(fullRoot, catalogExt, profile.CatalogSubdirectory, discoveredFiles, cancellationToken);
                if (discoveredCatalogPaths.Count == 0)
                {
                    return false;
                }

                var parsedCatalogs = new List<ParsedChunkedCatalog>();
                for (int i = 0; i < discoveredCatalogPaths.Count; i++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (TryParseCatalogFile(discoveredCatalogPaths[i], profile, out var parsed, out _) && parsed != null)
                    {
                        parsedCatalogs.Add(parsed);
                    }
                }

                if (parsedCatalogs.Count == 0)
                {
                    return false;
                }

                var consumedPhysicalFiles = new HashSet<string>(SafePathValidator.PathComparer);
                var chunksByDir = new Dictionary<string, Dictionary<string, DiskChunkFile>>(SafePathValidator.PathComparer);
                var globalChunkFallback = new Dictionary<string, DiskChunkFile>(StringComparer.OrdinalIgnoreCase);

                for (int i = 0; i < parsedCatalogs.Count; i++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var cat = parsedCatalogs[i];
                    consumedPhysicalFiles.Add(NormalizePathKey(cat.CatalogPath));

                    if (string.IsNullOrEmpty(cat.GroupDirectoryPath) || chunksByDir.ContainsKey(cat.GroupDirectoryPath))
                    {
                        continue;
                    }

                    var dirChunks = EnumerateChunksInDirectory(cat.GroupDirectoryPath, chunkExt, consumedPhysicalFiles);
                    chunksByDir[cat.GroupDirectoryPath] = dirChunks;
                    foreach (var kvp in dirChunks)
                    {
                        globalChunkFallback.TryAdd(kvp.Key, kvp.Value);
                    }
                }

                var catalogsByGroup = new Dictionary<string, List<ParsedChunkedCatalog>>(StringComparer.OrdinalIgnoreCase);
                for (int i = 0; i < parsedCatalogs.Count; i++)
                {
                    var cat = parsedCatalogs[i];
                    if (!catalogsByGroup.TryGetValue(cat.GroupKey, out var list))
                    {
                        list = new List<ParsedChunkedCatalog>(2);
                        catalogsByGroup[cat.GroupKey] = list;
                    }
                    list.Add(cat);
                }

                var normalizedOverlayRoots = NormalizeOverlayRoots(fullRoot, profile.OverlayRoots);
                var winningCatalogs = new List<(ParsedChunkedCatalog Winner, List<ParsedChunkedCatalog> OrderedLayers)>(catalogsByGroup.Count);

                foreach (var kvp in catalogsByGroup)
                {
                    var layers = kvp.Value;
                    layers.Sort((a, b) => CompareCatalogPrecedence(a, b, normalizedOverlayRoots, chunksByDir));
                    winningCatalogs.Add((layers[0], layers));
                }

                winningCatalogs.Sort(static (a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.Winner.GroupKey, b.Winner.GroupKey));

                // Assemble compact SoA tables across all merged winning groups.
                var allChunks = new List<ChunkedVfsChunkInfo>();
                var globalChunkIdxByKey = new Dictionary<(string GroupKey, string Md5Hex), int>();
                var globalChunkIdxByPath = new Dictionary<string, int>(SafePathValidator.PathComparer);
                var catalogSummaries = new List<ChunkedVfsCatalogSummary>(winningCatalogs.Count);
                var rejectedUnsafe = new List<(string RawPath, string Reason)>();

                int totalEntryEstimate = 0;
                for (int i = 0; i < winningCatalogs.Count; i++)
                {
                    totalEntryEstimate += winningCatalogs[i].Winner.Entries.Count;
                }

                var entriesList = new List<ChunkedVfsEntry>(totalEntryEstimate);
                var pathOffsets = new int[totalEntryEstimate];
                var pathLengths = new int[totalEntryEstimate];
                var pathSlab = new MemoryStream(Math.Max(256, Math.Min(totalEntryEstimate, 65536) * 48));
                Span<byte> stackUtf8Buf = stackalloc byte[512];

                for (int gi = 0; gi < winningCatalogs.Count; gi++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var (winner, orderedLayers) = winningCatalogs[gi];

                    if (winner.RejectedUnsafeEntries.Count > 0)
                    {
                        rejectedUnsafe.AddRange(winner.RejectedUnsafeEntries);
                    }

                    // Map winner's local chunk indices to merged global chunk indices with cross-layer fallback.
                    var localToGlobalChunk = new int[winner.Chunks.Count];
                    for (int ci = 0; ci < winner.Chunks.Count; ci++)
                    {
                        var desc = winner.Chunks[ci];
                        if (TryResolveChunkOnDisk(desc.ChunkMd5Hex, orderedLayers, chunksByDir, globalChunkFallback, out var diskChunk))
                        {
                            string normChunkPath = NormalizePathKey(diskChunk.FullPath);
                            if (!globalChunkIdxByPath.TryGetValue(normChunkPath, out int existingIdx))
                            {
                                existingIdx = allChunks.Count;
                                allChunks.Add(new ChunkedVfsChunkInfo(
                                    existingIdx,
                                    desc.ChunkMd5Hex,
                                    normChunkPath,
                                    desc.DeclaredLength,
                                    diskChunk.Length,
                                    diskChunk.LastWriteUtcTicks,
                                    winner.GroupDirectoryName,
                                    desc.BlockType,
                                    isAvailableOnDisk: true));
                                globalChunkIdxByPath[normChunkPath] = existingIdx;
                            }
                            localToGlobalChunk[ci] = existingIdx;
                        }
                        else
                        {
                            var missingKey = (winner.GroupKey, desc.ChunkMd5Hex);
                            if (!globalChunkIdxByKey.TryGetValue(missingKey, out int missingIdx))
                            {
                                string expectedPath = Path.Combine(winner.GroupDirectoryPath, desc.ChunkMd5Hex + chunkExt);
                                missingIdx = allChunks.Count;
                                allChunks.Add(new ChunkedVfsChunkInfo(
                                    missingIdx,
                                    desc.ChunkMd5Hex,
                                    NormalizePathKey(expectedPath),
                                    desc.DeclaredLength,
                                    actualFileLength: 0,
                                    lastWriteTimeUtcTicks: 0,
                                    winner.GroupDirectoryName,
                                    desc.BlockType,
                                    isAvailableOnDisk: false));
                                globalChunkIdxByKey[missingKey] = missingIdx;
                            }
                            localToGlobalChunk[ci] = missingIdx;
                        }
                    }

                    var winnerEntries = winner.Entries;
                    for (int ei = 0; ei < winnerEntries.Count; ei++)
                    {
                        var pe = winnerEntries[ei];
                        int globalChunkIdx = localToGlobalChunk[pe.LocalChunkIndex];
                        int entryIdx = entriesList.Count;

                        int maxBytes = Encoding.UTF8.GetMaxByteCount(pe.NormalizedPath.Length);
                        byte[]? rentedUtf8 = maxBytes > 512 ? ArrayPool<byte>.Shared.Rent(maxBytes) : null;
                        try
                        {
                            Span<byte> buf = rentedUtf8 != null ? rentedUtf8.AsSpan(0, maxBytes) : stackUtf8Buf;
                            int written = Encoding.UTF8.GetBytes(pe.NormalizedPath, buf);
                            int startOff = checked((int)pathSlab.Position);
                            pathSlab.Write(buf.Slice(0, written));
                            pathOffsets[entryIdx] = startOff;
                            pathLengths[entryIdx] = written;
                        }
                        finally
                        {
                            if (rentedUtf8 != null)
                            {
                                ArrayPool<byte>.Shared.Return(rentedUtf8);
                            }
                        }

                        entriesList.Add(new ChunkedVfsEntry(
                            globalChunkIdx,
                            pe.Offset,
                            pe.Length,
                            pe.IvSeed,
                            pe.BlockType,
                            pe.Flags));
                    }

                    catalogSummaries.Add(new ChunkedVfsCatalogSummary(
                        winner.GroupKey,
                        winner.GroupName,
                        winner.GroupDirectoryName,
                        winner.CatalogPath,
                        winner.CodeVersion,
                        winner.CatalogVersion,
                        winner.BlockType,
                        winner.DeclaredFileCount,
                        winnerEntries.Count,
                        winner.Chunks.Count));
                }

                byte[]? keyBytes = null;
                if (profile.CipherKind == ChunkedVfsCipherKind.ChaCha20)
                {
                    profile.TryGetKeyBytes(out keyBytes);
                }

                reader = new ChunkedCatalogVfsReader(
                    fullRoot,
                    profile,
                    keyBytes,
                    allChunks.ToArray(),
                    entriesList.ToArray(),
                    pathSlab.ToArray(),
                    pathOffsets,
                    pathLengths,
                    catalogSummaries,
                    rejectedUnsafe,
                    consumedPhysicalFiles);
                return true;
            }

            private static List<string> DiscoverCatalogFiles(
                string fullRoot,
                string catalogExt,
                string? catalogSubdirectory,
                IReadOnlyList<string>? discoveredFiles,
                CancellationToken cancellationToken)
            {
                var results = new List<string>();
                string normalizedRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(fullRoot));
                if (discoveredFiles != null)
                {
                    bool requireSubdir = !string.IsNullOrWhiteSpace(catalogSubdirectory);
                    for (int i = 0; i < discoveredFiles.Count; i++)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        string file = discoveredFiles[i];
                        if (string.IsNullOrEmpty(file)
                            || !Path.GetFileName(file).EndsWith(catalogExt, StringComparison.OrdinalIgnoreCase))
                        {
                            continue;
                        }
                        string fullFile;
                        try
                        {
                            fullFile = Path.GetFullPath(file);
                        }
                        catch
                        {
                            continue;
                        }
                        if (!IsPathUnderRoot(fullFile, normalizedRoot))
                        {
                            continue;
                        }
                        if (requireSubdir && !HasDirectorySegment(fullFile, normalizedRoot, catalogSubdirectory!))
                        {
                            continue;
                        }
                        results.Add(fullFile);
                    }

                    results.Sort(SafePathValidator.PathComparer);
                    return results;
                }

                var options = new EnumerationOptions
                {
                    RecurseSubdirectories = true,
                    IgnoreInaccessible = true,
                    AttributesToSkip = FileAttributes.ReparsePoint
                };

                try
                {
                    foreach (string file in Directory.EnumerateFiles(normalizedRoot, "*" + catalogExt, options))
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        if (!string.IsNullOrWhiteSpace(catalogSubdirectory)
                            && !HasDirectorySegment(file, normalizedRoot, catalogSubdirectory))
                        {
                            continue;
                        }
                        results.Add(file);
                    }
                }
                catch (IOException)
                {
                }
                catch (UnauthorizedAccessException)
                {
                }

                results.Sort(SafePathValidator.PathComparer);
                return results;
            }

            private static bool IsPathUnderRoot(string fullFilePath, string normalizedRoot)
            {
                if (fullFilePath.Length <= normalizedRoot.Length)
                {
                    return false;
                }
                if (!fullFilePath.StartsWith(normalizedRoot, SafePathValidator.PathComparison))
                {
                    return false;
                }
                if (Path.EndsInDirectorySeparator(normalizedRoot))
                {
                    return true;
                }
                char next = fullFilePath[normalizedRoot.Length];
                return next == Path.DirectorySeparatorChar || next == Path.AltDirectorySeparatorChar;
            }

            private static bool HasDirectorySegment(string filePath, string rootPath, string requiredSubdir)
            {
                string normalizedRoot = Path.TrimEndingDirectorySeparator(rootPath);
                string? dir = Path.GetDirectoryName(filePath);
                while (!string.IsNullOrEmpty(dir))
                {
                    string normalizedDir = Path.TrimEndingDirectorySeparator(dir);
                    if (string.Equals(normalizedDir, normalizedRoot, SafePathValidator.PathComparison))
                    {
                        break;
                    }
                    string name = Path.GetFileName(normalizedDir);
                    if (string.Equals(name, requiredSubdir, StringComparison.OrdinalIgnoreCase))
                    {
                        return true;
                    }
                    dir = Path.GetDirectoryName(normalizedDir);
                }
                return false;
            }

            private static Dictionary<string, DiskChunkFile> EnumerateChunksInDirectory(
                string directoryPath,
                string chunkExt,
                HashSet<string> consumedPhysicalFiles)
            {
                var map = new Dictionary<string, DiskChunkFile>(StringComparer.OrdinalIgnoreCase);
                if (!Directory.Exists(directoryPath))
                {
                    return map;
                }

                try
                {
                    var dirInfo = new DirectoryInfo(directoryPath);
                    foreach (var fi in dirInfo.EnumerateFiles("*" + chunkExt, SearchOption.TopDirectoryOnly))
                    {
                        string full = NormalizePathKey(fi.FullName);
                        consumedPhysicalFiles.Add(full);
                        string stem = Path.GetFileNameWithoutExtension(fi.Name).ToUpperInvariant();
                        map[stem] = new DiskChunkFile(full, fi.Length, fi.LastWriteTimeUtc.Ticks);
                    }
                }
                catch (IOException)
                {
                }
                catch (UnauthorizedAccessException)
                {
                }

                return map;
            }

            private static List<string> NormalizeOverlayRoots(string fullRoot, List<string>? overlayRoots)
            {
                var list = new List<string>();
                if (overlayRoots == null || overlayRoots.Count == 0)
                {
                    return list;
                }

                for (int i = 0; i < overlayRoots.Count; i++)
                {
                    string raw = overlayRoots[i];
                    if (string.IsNullOrWhiteSpace(raw))
                    {
                        continue;
                    }

                    string combined = Path.IsPathRooted(raw)
                        ? Path.GetFullPath(raw)
                        : Path.GetFullPath(Path.Combine(fullRoot, raw));
                    list.Add(combined.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
                }

                return list;
            }

            private static int GetOverlayPriority(string catalogPath, List<string> normalizedOverlayRoots)
            {
                if (normalizedOverlayRoots.Count == 0)
                {
                    return -1;
                }

                string normCat = NormalizePathKey(catalogPath);
                int best = -1;
                for (int i = 0; i < normalizedOverlayRoots.Count; i++)
                {
                    string root = normalizedOverlayRoots[i];
                    if (normCat.StartsWith(root + Path.DirectorySeparatorChar, SafePathValidator.PathComparison)
                        || string.Equals(normCat, root, SafePathValidator.PathComparison))
                    {
                        best = i;
                    }
                }
                return best;
            }

            private static int CompareCatalogPrecedence(
                ParsedChunkedCatalog a,
                ParsedChunkedCatalog b,
                List<string> normalizedOverlayRoots,
                Dictionary<string, Dictionary<string, DiskChunkFile>> chunksByDir)
            {
                // 1. Strictly higher catalog version always wins.
                int verCmp = b.CatalogVersion.CompareTo(a.CatalogVersion);
                if (verCmp != 0)
                {
                    return verCmp;
                }

                // 2. Higher explicit overlay root priority wins on equal version.
                int prioA = GetOverlayPriority(a.CatalogPath, normalizedOverlayRoots);
                int prioB = GetOverlayPriority(b.CatalogPath, normalizedOverlayRoots);
                int prioCmp = prioB.CompareTo(prioA);
                if (prioCmp != 0)
                {
                    return prioCmp;
                }

                // 3. Prefer the layer that has more of its declared chunks present locally.
                int localA = CountLocallyPresentChunks(a, chunksByDir);
                int localB = CountLocallyPresentChunks(b, chunksByDir);
                int localCmp = localB.CompareTo(localA);
                if (localCmp != 0)
                {
                    return localCmp;
                }

                // 4. Deterministic path tie-breaker.
                return StringComparer.OrdinalIgnoreCase.Compare(a.CatalogPath, b.CatalogPath);
            }

            private static int CountLocallyPresentChunks(
                ParsedChunkedCatalog catalog,
                Dictionary<string, Dictionary<string, DiskChunkFile>> chunksByDir)
            {
                if (!chunksByDir.TryGetValue(catalog.GroupDirectoryPath, out var localMap) || localMap.Count == 0)
                {
                    return 0;
                }

                int count = 0;
                for (int i = 0; i < catalog.Chunks.Count; i++)
                {
                    if (localMap.ContainsKey(catalog.Chunks[i].ChunkMd5Hex))
                    {
                        count++;
                    }
                }
                return count;
            }

            private static bool TryResolveChunkOnDisk(
                string chunkMd5Hex,
                List<ParsedChunkedCatalog> orderedLayers,
                Dictionary<string, Dictionary<string, DiskChunkFile>> chunksByDir,
                Dictionary<string, DiskChunkFile> globalChunkFallback,
                out DiskChunkFile resolved)
            {
                // Check active layer first, then sibling layers of the same group in precedence order.
                for (int i = 0; i < orderedLayers.Count; i++)
                {
                    if (chunksByDir.TryGetValue(orderedLayers[i].GroupDirectoryPath, out var dirMap)
                        && dirMap.TryGetValue(chunkMd5Hex, out resolved))
                    {
                        return true;
                    }
                }

                // Final fallback across all discovered VFS layers.
                if (globalChunkFallback.TryGetValue(chunkMd5Hex, out resolved))
                {
                    return true;
                }

                resolved = default;
                return false;
            }
        }

        /// <summary>
        /// Clean-room IEEE 802.3 CRC32 (reflected polynomial 0xEDB88320), zero-allocation.
        /// </summary>
        internal static class IeeeCrc32
        {
            private static readonly uint[] Table = BuildTable();

            private static uint[] BuildTable()
            {
                var table = new uint[256];
                const uint poly = 0xEDB88320u;
                for (uint i = 0; i < 256; i++)
                {
                    uint c = i;
                    for (int bit = 0; bit < 8; bit++)
                    {
                        c = (c & 1u) != 0 ? (poly ^ (c >> 1)) : (c >> 1);
                    }
                    table[i] = c;
                }
                return table;
            }

            public static uint Compute(ReadOnlySpan<byte> data)
            {
                uint crc = 0xFFFFFFFFu;
                uint[] table = Table;
                for (int i = 0; i < data.Length; i++)
                {
                    crc = table[(crc ^ data[i]) & 0xFFu] ^ (crc >> 8);
                }
                return ~crc;
            }
        }
    }
}

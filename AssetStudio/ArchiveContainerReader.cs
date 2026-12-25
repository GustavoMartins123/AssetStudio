#nullable enable
using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Threading;
using AssetStudio.Security;

namespace AssetStudio
{
    public enum ArchiveEntryCompression : ushort
    {
        Stored = 0,
        Deflate = 8,
        Other = 65535
    }

    public sealed class ArchiveContainerEntry
    {
        public string RawName { get; }
        public string NormalizedPath { get; }
        public string FileName { get; }
        public string DirectoryPath { get; }
        public string VirtualPath { get; }
        public ArchiveEntryCompression Compression { get; }
        public ushort RawCompressionMethod { get; }
        public bool IsEncrypted { get; }
        public long CompressedSize { get; }
        public long UncompressedSize { get; }
        public long LocalHeaderOffset { get; }
        public bool IsStored => Compression == ArchiveEntryCompression.Stored && !IsEncrypted && CompressedSize == UncompressedSize;
        public bool IsDeflate => Compression == ArchiveEntryCompression.Deflate && !IsEncrypted;

        internal ArchiveContainerEntry(
            string rawName,
            string normalizedPath,
            string virtualPath,
            ushort rawCompressionMethod,
            bool isEncrypted,
            long compressedSize,
            long uncompressedSize,
            long localHeaderOffset)
        {
            RawName = rawName;
            NormalizedPath = normalizedPath;
            VirtualPath = virtualPath;
            RawCompressionMethod = rawCompressionMethod;
            Compression = rawCompressionMethod switch
            {
                0 => ArchiveEntryCompression.Stored,
                8 => ArchiveEntryCompression.Deflate,
                _ => ArchiveEntryCompression.Other
            };
            IsEncrypted = isEncrypted;
            CompressedSize = compressedSize;
            UncompressedSize = uncompressedSize;
            LocalHeaderOffset = localHeaderOffset;

            int lastSlash = normalizedPath.LastIndexOf('/');
            if (lastSlash >= 0)
            {
                DirectoryPath = normalizedPath.Substring(0, lastSlash);
                FileName = normalizedPath.Substring(lastSlash + 1);
            }
            else
            {
                DirectoryPath = string.Empty;
                FileName = normalizedPath;
            }
        }
    }

    /// <summary>
    /// Streaming, zero-extraction reader for ZIP-family Unity containers (.zip, .apk, .obb, .aab, .xapk).
    /// Reads the Central Directory (including ZIP64) without artificial entry count or size caps, enforces
    /// Zip-Slip path sanitization, exposes zero-copy SubStream/SharedFileHandle slices for Store entries,
    /// streams Deflate entries on demand, preserves <c>archive!entry/path</c> virtual source paths, and
    /// resolves sibling .resS/.resource files inside the same archive.
    /// </summary>
    public sealed class ArchiveContainerReader : IDisposable
    {
        private const uint EndOfCentralDirectorySignature = 0x06054B50;
        private const uint Zip64EndOfCentralDirectorySignature = 0x06064B50;
        private const uint Zip64LocatorSignature = 0x07064B50;
        private const uint CentralDirectorySignature = 0x02014B50;
        private const uint LocalHeaderSignature = 0x04034B50;
        private const int EndOfCentralDirectorySize = 22;
        private const int MaxCommentLength = ushort.MaxValue;
        private const int LocalHeaderFixedSize = 30;
        private const int CentralDirectoryFixedSize = 46;
        private const long DefaultInMemoryThresholdBytes = 16L * 1024 * 1024;

        private readonly Stream _source;
        private readonly bool _leaveOpen;
        private readonly SharedFileHandle? _sharedHandle;
        private readonly long _baseStreamOffset;
        private readonly object _streamLock = new();
        private readonly List<ArchiveContainerEntry> _entries;
        private readonly List<(string RawName, string Reason)> _rejectedUnsafeEntries;
        private readonly Dictionary<string, ArchiveContainerEntry> _entriesByPath;
        private readonly Dictionary<string, List<ArchiveContainerEntry>> _entriesByFileName;
        private int _disposed;

        public string ArchivePath { get; }
        public bool IsAndroidUnityPackage { get; }
        public IReadOnlyList<ArchiveContainerEntry> Entries => _entries;
        public IReadOnlyList<(string RawName, string Reason)> RejectedUnsafeEntries => _rejectedUnsafeEntries;

        private ArchiveContainerReader(
            string archivePath,
            Stream source,
            bool leaveOpen,
            SharedFileHandle? sharedHandle,
            long baseStreamOffset,
            List<ArchiveContainerEntry> entries,
            List<(string RawName, string Reason)> rejectedUnsafeEntries,
            bool isAndroidUnityPackage)
        {
            ArchivePath = archivePath;
            _source = source;
            _leaveOpen = leaveOpen;
            _sharedHandle = sharedHandle;
            _baseStreamOffset = baseStreamOffset;
            _entries = entries;
            _rejectedUnsafeEntries = rejectedUnsafeEntries;
            IsAndroidUnityPackage = isAndroidUnityPackage;

            _entriesByPath = new Dictionary<string, ArchiveContainerEntry>(entries.Count, StringComparer.OrdinalIgnoreCase);
            _entriesByFileName = new Dictionary<string, List<ArchiveContainerEntry>>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < entries.Count; i++)
            {
                var entry = entries[i];
                _entriesByPath[entry.NormalizedPath] = entry;
                if (!_entriesByFileName.TryGetValue(entry.FileName, out var bucket))
                {
                    bucket = new List<ArchiveContainerEntry>(1);
                    _entriesByFileName[entry.FileName] = bucket;
                }
                bucket.Add(entry);
            }
        }

        public static bool IsSupportedArchiveExtension(string? path)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                return false;
            }

            string ext = Path.GetExtension(path);
            return ext.Equals(".zip", StringComparison.OrdinalIgnoreCase)
                || ext.Equals(".apk", StringComparison.OrdinalIgnoreCase)
                || ext.Equals(".obb", StringComparison.OrdinalIgnoreCase)
                || ext.Equals(".aab", StringComparison.OrdinalIgnoreCase)
                || ext.Equals(".xapk", StringComparison.OrdinalIgnoreCase);
        }

        public static bool HasZipMagic(ReadOnlySpan<byte> header)
        {
            if (header.Length < 4)
            {
                return false;
            }

            uint sig = BinaryPrimitives.ReadUInt32LittleEndian(header);
            return sig is 0x04034B50u or 0x08074B50u or 0x06054B50u;
        }

        public static bool IsArchiveContainer(string? path, ReadOnlySpan<byte> header)
        {
            return HasZipMagic(header) || (IsSupportedArchiveExtension(path) && header.Length == 0);
        }

        public static string FormatVirtualPath(string archivePath, string normalizedEntryPath)
        {
            if (string.IsNullOrEmpty(archivePath))
            {
                return normalizedEntryPath ?? string.Empty;
            }

            string cleanEntry = (normalizedEntryPath ?? string.Empty).Replace('\\', '/').TrimStart('/');
            return $"{archivePath}!{cleanEntry}";
        }

        public static bool TrySplitVirtualPath(
            string? path,
            out string archivePath,
            out string entryPath)
        {
            archivePath = string.Empty;
            entryPath = string.Empty;
            if (string.IsNullOrEmpty(path))
            {
                return false;
            }

            int bang = path.LastIndexOf('!');
            if (bang <= 0 || bang >= path.Length - 1)
            {
                return false;
            }

            archivePath = path.Substring(0, bang);
            entryPath = path.Substring(bang + 1).Replace('\\', '/');
            return true;
        }

        public static string NormalizeVirtualOrPhysicalPath(string path)
        {
            if (string.IsNullOrEmpty(path))
            {
                return string.Empty;
            }

            int firstBang = path.IndexOf('!');
            if (firstBang <= 0)
            {
                return Path.GetFullPath(path);
            }

            string physicalPrefix = path.Substring(0, firstBang);
            string virtualSuffix = path.Substring(firstBang + 1).Replace('\\', '/');
            string fullPrefix;
            try
            {
                fullPrefix = Path.GetFullPath(physicalPrefix);
            }
            catch
            {
                fullPrefix = physicalPrefix;
            }

            return $"{fullPrefix}!{virtualSuffix}";
        }

        public static string GetVirtualFileName(string? path)
        {
            if (string.IsNullOrEmpty(path))
            {
                return string.Empty;
            }

            if (TrySplitVirtualPath(path, out _, out string entryPath))
            {
                int slash = entryPath.LastIndexOf('/');
                return slash >= 0 ? entryPath.Substring(slash + 1) : entryPath;
            }

            return Path.GetFileName(path);
        }

        public static bool TrySanitizeEntryPath(
            string? rawEntryPath,
            out string normalizedPosixPath,
            out string? error)
        {
            normalizedPosixPath = string.Empty;
            error = null;
            if (string.IsNullOrEmpty(rawEntryPath))
            {
                error = "Archive entry path cannot be empty.";
                return false;
            }

            return SafePathGuard.TryNormalizeRelativeEntryPath(
                rawEntryPath,
                out normalizedPosixPath,
                out _,
                out error,
                allowMixedSeparators: false);
        }

        public static bool IsDirectoryEntryName(string? rawEntryPath)
        {
            if (string.IsNullOrEmpty(rawEntryPath))
            {
                return true;
            }

            char last = rawEntryPath[^1];
            return last == '/' || last == '\\';
        }

        public static ArchiveContainerReader Open(string archivePath, bool throwOnUnsafeEntry = false)
        {
            if (string.IsNullOrWhiteSpace(archivePath))
            {
                throw new ArgumentException("Archive path must not be empty.", nameof(archivePath));
            }

            string fullPath = Path.GetFullPath(archivePath);
            var streamOptions = StorageVolumeProfiler.CreateReadFileStreamOptions(fullPath, FileAccessPattern.Random);
            streamOptions.BufferSize = 4096;
            var fileStream = new FileStream(fullPath, streamOptions);
            try
            {
                return OpenCore(fullPath, fileStream, leaveOpen: false, throwOnUnsafeEntry);
            }
            catch
            {
                fileStream.Dispose();
                throw;
            }
        }

        public static ArchiveContainerReader Open(
            string virtualArchivePath,
            Stream sourceStream,
            bool leaveOpen = true,
            bool throwOnUnsafeEntry = false)
        {
            ArgumentNullException.ThrowIfNull(sourceStream);
            if (!sourceStream.CanRead || !sourceStream.CanSeek)
            {
                throw new ArgumentException("Archive source stream must support reading and seeking.", nameof(sourceStream));
            }

            string normalizedArchivePath = string.IsNullOrWhiteSpace(virtualArchivePath)
                ? string.Empty
                : NormalizeVirtualOrPhysicalPath(virtualArchivePath);
            return OpenCore(normalizedArchivePath, sourceStream, leaveOpen, throwOnUnsafeEntry);
        }

        private static ArchiveContainerReader OpenCore(
            string archivePath,
            Stream source,
            bool leaveOpen,
            bool throwOnUnsafeEntry)
        {
            long length = source.Length;
            if (length < EndOfCentralDirectorySize)
            {
                throw new InvalidDataException($"Archive '{archivePath}' is too short ({length} bytes) to contain a valid ZIP central directory.");
            }

            if (!TryLocateCentralDirectory(source, length, out long entryCount, out long directoryOffset, out long directorySize))
            {
                throw new InvalidDataException($"Archive '{archivePath}' does not contain a valid ZIP/ZIP64 central directory.");
            }

            var entries = new List<ArchiveContainerEntry>(entryCount > 0 && entryCount <= 65536 ? (int)entryCount : 64);
            var rejected = new List<(string RawName, string Reason)>();
            bool isAndroidUnity = false;

            long cdCursor = directoryOffset;
            long cdEnd = directoryOffset + directorySize;
            byte[] fixedHeader = new byte[CentralDirectoryFixedSize];
            byte[] varScratch = ArrayPool<byte>.Shared.Rent(4096);

            try
            {
                for (long i = 0; i < entryCount; i++)
                {
                    if (cdCursor + CentralDirectoryFixedSize > cdEnd)
                    {
                        throw new InvalidDataException($"Truncated ZIP central directory at entry {i}.");
                    }

                    ReadExactAt(source, cdCursor, fixedHeader.AsSpan(0, CentralDirectoryFixedSize));
                    if (BinaryPrimitives.ReadUInt32LittleEndian(fixedHeader) != CentralDirectorySignature)
                    {
                        throw new InvalidDataException($"Invalid ZIP central directory signature at entry {i}.");
                    }

                    ushort flags = BinaryPrimitives.ReadUInt16LittleEndian(fixedHeader.AsSpan(8, 2));
                    ushort method = BinaryPrimitives.ReadUInt16LittleEndian(fixedHeader.AsSpan(10, 2));
                    long compressedSize = BinaryPrimitives.ReadUInt32LittleEndian(fixedHeader.AsSpan(20, 4));
                    long uncompressedSize = BinaryPrimitives.ReadUInt32LittleEndian(fixedHeader.AsSpan(24, 4));
                    int nameLength = BinaryPrimitives.ReadUInt16LittleEndian(fixedHeader.AsSpan(28, 2));
                    int extraLength = BinaryPrimitives.ReadUInt16LittleEndian(fixedHeader.AsSpan(30, 2));
                    int commentLength = BinaryPrimitives.ReadUInt16LittleEndian(fixedHeader.AsSpan(32, 2));
                    uint externalAttributes = BinaryPrimitives.ReadUInt32LittleEndian(fixedHeader.AsSpan(38, 4));
                    long localHeaderOffset = BinaryPrimitives.ReadUInt32LittleEndian(fixedHeader.AsSpan(42, 4));

                    long entrySize = (long)CentralDirectoryFixedSize + nameLength + extraLength + commentLength;
                    if (cdCursor < 0 || cdCursor > long.MaxValue - entrySize)
                    {
                        throw new InvalidDataException($"ZIP central directory entry {i} offset overflows 64-bit bounds.");
                    }
                    long nextCursor = cdCursor + entrySize;
                    if (nextCursor > cdEnd)
                    {
                        throw new InvalidDataException($"ZIP central directory entry {i} extends past directory bounds.");
                    }

                    int needed = nameLength + extraLength;
                    if (needed > varScratch.Length)
                    {
                        ArrayPool<byte>.Shared.Return(varScratch);
                        varScratch = ArrayPool<byte>.Shared.Rent(needed);
                    }

                    if (needed > 0)
                    {
                        ReadExactAt(source, cdCursor + CentralDirectoryFixedSize, varScratch.AsSpan(0, needed));
                    }

                    if (uncompressedSize == uint.MaxValue || compressedSize == uint.MaxValue || localHeaderOffset == uint.MaxValue)
                    {
                        ApplyZip64Extra(
                            varScratch.AsSpan(nameLength, extraLength),
                            ref uncompressedSize,
                            ref compressedSize,
                            ref localHeaderOffset);
                    }

                    if (compressedSize < 0 || uncompressedSize < 0 || localHeaderOffset < 0)
                    {
                        throw new InvalidDataException($"ZIP central directory entry {i} has negative size or offset.");
                    }

                    string rawName = nameLength > 0
                        ? Encoding.UTF8.GetString(varScratch, 0, nameLength)
                        : string.Empty;

                    cdCursor = nextCursor;

                    if (IsDirectoryEntryName(rawName))
                    {
                        continue;
                    }

                    bool isUnixSymlink = (((externalAttributes >> 16) & 0xF000u) == 0xA000u);
                    if (isUnixSymlink)
                    {
                        string symlinkReason = $"Symbolic link archive entry '{rawName}' is not permitted.";
                        if (throwOnUnsafeEntry)
                        {
                            throw new InvalidDataException($"Blocked unsafe archive entry '{rawName}': {symlinkReason}");
                        }

                        rejected.Add((rawName, symlinkReason));
                        continue;
                    }

                    if (!TrySanitizeEntryPath(rawName, out string normalizedPath, out string? error))
                    {
                        string reason = error ?? $"Unsafe archive entry path '{rawName}'.";
                        if (throwOnUnsafeEntry)
                        {
                            throw new InvalidDataException($"Blocked unsafe archive entry '{rawName}': {reason}");
                        }

                        rejected.Add((rawName, reason));
                        continue;
                    }

                    if (normalizedPath.StartsWith("assets/bin/Data/", StringComparison.Ordinal)
                        || normalizedPath.Contains("/assets/bin/Data/", StringComparison.Ordinal))
                    {
                        isAndroidUnity = true;
                    }

                    bool isEncrypted = (flags & 0x1) != 0;
                    string virtualPath = FormatVirtualPath(archivePath, normalizedPath);
                    entries.Add(new ArchiveContainerEntry(
                        rawName,
                        normalizedPath,
                        virtualPath,
                        method,
                        isEncrypted,
                        compressedSize,
                        uncompressedSize,
                        localHeaderOffset));
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(varScratch);
            }

            SharedFileHandle? sharedHandle = null;
            long baseOffset = 0;
            if (source is FileStream fs && !string.IsNullOrEmpty(fs.Name))
            {
                sharedHandle = SharedFileHandle.Acquire(fs.Name);
                baseOffset = 0;
            }
            else if (source is SubStream { SharedHandle: { } parentHandle } parentSub)
            {
                sharedHandle = parentHandle.AddRef();
                baseOffset = parentSub.Offset;
            }

            return new ArchiveContainerReader(
                archivePath,
                source,
                leaveOpen,
                sharedHandle,
                baseOffset,
                entries,
                rejected,
                isAndroidUnity);
        }

        public bool IsUnityRelevantEntry(ArchiveContainerEntry entry)
        {
            ArgumentNullException.ThrowIfNull(entry);
            if (!IsAndroidUnityPackage)
            {
                return true;
            }

            return entry.NormalizedPath.StartsWith("assets/", StringComparison.Ordinal)
                || entry.NormalizedPath.Contains("/assets/", StringComparison.Ordinal);
        }

        public bool TryGetEntry(string entryPath, [NotNullWhen(true)] out ArchiveContainerEntry? entry)
        {
            ThrowIfDisposed();
            entry = null;
            if (string.IsNullOrWhiteSpace(entryPath))
            {
                return false;
            }

            string normalized = entryPath.Replace('\\', '/').TrimStart('/');
            return _entriesByPath.TryGetValue(normalized, out entry);
        }

        public bool TryFindSiblingResource(
            string referenceEntryPath,
            string resourceNameOrPath,
            [NotNullWhen(true)] out ArchiveContainerEntry? entry)
        {
            ThrowIfDisposed();
            entry = null;
            if (string.IsNullOrWhiteSpace(resourceNameOrPath))
            {
                return false;
            }

            string cleanResource = StripArchiveScheme(resourceNameOrPath).Replace('\\', '/').TrimStart('/');
            string resourceFileName = GetVirtualFileName(cleanResource);

            // 1. Direct sibling inside the reference entry's directory.
            if (!string.IsNullOrWhiteSpace(referenceEntryPath))
            {
                string cleanRef = referenceEntryPath.Replace('\\', '/').TrimStart('/');
                int lastSlash = cleanRef.LastIndexOf('/');
                string refDir = lastSlash >= 0 ? cleanRef.Substring(0, lastSlash) : string.Empty;
                string siblingCandidate = string.IsNullOrEmpty(refDir)
                    ? resourceFileName
                    : $"{refDir}/{resourceFileName}";

                if (_entriesByPath.TryGetValue(siblingCandidate, out entry))
                {
                    return true;
                }

                if (!string.Equals(cleanResource, resourceFileName, StringComparison.OrdinalIgnoreCase)
                    && !string.IsNullOrEmpty(refDir)
                    && _entriesByPath.TryGetValue($"{refDir}/{cleanResource}", out entry))
                {
                    return true;
                }
            }

            // 2. Exact relative path match inside archive.
            if (_entriesByPath.TryGetValue(cleanResource, out entry))
            {
                return true;
            }

            // 3. Unique suffix match inside archive.
            if (cleanResource.Contains('/'))
            {
                ArchiveContainerEntry? matched = null;
                string slashSuffix = "/" + cleanResource;
                for (int i = 0; i < _entries.Count; i++)
                {
                    var candidate = _entries[i];
                    if (candidate.NormalizedPath.EndsWith(slashSuffix, StringComparison.OrdinalIgnoreCase))
                    {
                        if (matched != null)
                        {
                            matched = null;
                            break;
                        }
                        matched = candidate;
                    }
                }

                if (matched != null)
                {
                    entry = matched;
                    return true;
                }
            }

            // 4. Unique filename match inside archive.
            if (!string.IsNullOrEmpty(resourceFileName)
                && _entriesByFileName.TryGetValue(resourceFileName, out var byName)
                && byName.Count == 1)
            {
                entry = byName[0];
                return true;
            }

            return false;
        }

        public bool TryResolveEntryDataRange(
            ArchiveContainerEntry entry,
            out long dataOffset,
            out long compressedSize)
        {
            ThrowIfDisposed();
            ArgumentNullException.ThrowIfNull(entry);
            dataOffset = 0;
            compressedSize = 0;

            Span<byte> localHeader = stackalloc byte[LocalHeaderFixedSize];
            lock (_streamLock)
            {
                if (!TryReadAt(_source, entry.LocalHeaderOffset, localHeader)
                    || BinaryPrimitives.ReadUInt32LittleEndian(localHeader) != LocalHeaderSignature)
                {
                    return false;
                }

                int nameLen = BinaryPrimitives.ReadUInt16LittleEndian(localHeader.Slice(26, 2));
                int extraLen = BinaryPrimitives.ReadUInt16LittleEndian(localHeader.Slice(28, 2));
                long headerBytes = (long)LocalHeaderFixedSize + nameLen + extraLen;
                if (entry.LocalHeaderOffset < 0 || entry.LocalHeaderOffset > long.MaxValue - headerBytes)
                {
                    return false;
                }
                long offset = entry.LocalHeaderOffset + headerBytes;
                if (offset < 0 || entry.CompressedSize < 0 || entry.CompressedSize > _source.Length - offset)
                {
                    return false;
                }

                dataOffset = offset;
                compressedSize = entry.CompressedSize;
                return true;
            }
        }

        /// <summary>
        /// Opens an entry directly without full archive extraction.
        /// For <see cref="ArchiveEntryCompression.Stored"/> entries, returns a zero-copy <see cref="SubStream"/>
        /// (backed by <see cref="SharedFileHandle"/> for files, copying 0 bytes).
        /// For <see cref="ArchiveEntryCompression.Deflate"/> entries, streams on demand into a pooled
        /// <see cref="SegmentedBufferStream"/> or a temporary <see cref="FileStream"/> when above <paramref name="inMemoryThresholdBytes"/>.
        /// </summary>
        public Stream OpenEntryStream(
            ArchiveContainerEntry entry,
            long inMemoryThresholdBytes = DefaultInMemoryThresholdBytes,
            Action<long>? onBytesExtracted = null,
            CancellationToken cancellationToken = default,
            long maxUncompressedBytes = long.MaxValue,
            double maxCompressionRatio = 0.0)
        {
            ThrowIfDisposed();
            ArgumentNullException.ThrowIfNull(entry);
            cancellationToken.ThrowIfCancellationRequested();

            if (entry.IsEncrypted)
            {
                throw new NotSupportedException($"Encrypted ZIP entry '{entry.NormalizedPath}' is not supported.");
            }

            if (entry.UncompressedSize < 0 || entry.CompressedSize < 0)
            {
                throw new InvalidDataException($"Archive entry '{entry.NormalizedPath}' has negative size metadata.");
            }

            if (maxUncompressedBytes > 0 && entry.UncompressedSize > maxUncompressedBytes)
            {
                throw new InvalidDataException(
                    $"Archive entry '{entry.NormalizedPath}' declared uncompressed size ({entry.UncompressedSize} bytes) exceeds limit ({maxUncompressedBytes} bytes).");
            }

            if (!TryResolveEntryDataRange(entry, out long dataOffset, out long compressedSize))
            {
                throw new InvalidDataException($"Corrupt local file header or out-of-bounds data for archive entry '{entry.NormalizedPath}'.");
            }

            if (entry.IsStored)
            {
                if (maxUncompressedBytes > 0 && entry.UncompressedSize > maxUncompressedBytes)
                {
                    throw new InvalidDataException(
                        $"Stored archive entry '{entry.NormalizedPath}' exceeds size limit ({maxUncompressedBytes} bytes).");
                }
                return CreateZeroCopySlice(dataOffset, entry.UncompressedSize);
            }

            if (!entry.IsDeflate)
            {
                throw new NotSupportedException($"Unsupported ZIP compression method {entry.RawCompressionMethod} for entry '{entry.NormalizedPath}'.");
            }

            if (maxCompressionRatio >= 1.0 && entry.UncompressedSize > 0)
            {
                SafePathGuard.ValidateDecompressionBudget(
                    compressedSize,
                    entry.UncompressedSize,
                    maxUncompressedBytes,
                    maxCompressionRatio,
                    declaredUncompressedBytes: entry.UncompressedSize);
            }

            Stream compressedSlice = CreateZeroCopySlice(dataOffset, compressedSize);
            Stream? output = null;
            byte[] copyBuffer = ArrayPool<byte>.Shared.Rent(128 * 1024);
            try
            {
                using (compressedSlice)
                using (var deflate = new DeflateStream(compressedSlice, CompressionMode.Decompress, leaveOpen: true))
                {
                    long threshold = Math.Max(4096L, inMemoryThresholdBytes);
                    bool useTempFile = entry.UncompressedSize > threshold || entry.UncompressedSize > int.MaxValue;
                    output = useTempFile
                        ? BundleFile.CreateTemporaryStream(entry.VirtualPath, "zipentry", entry.UncompressedSize)
                        : new SegmentedBufferStream();

                    long totalWritten = 0;
                    int read;
                    while ((read = deflate.Read(copyBuffer, 0, copyBuffer.Length)) > 0)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        if (read > long.MaxValue - totalWritten)
                        {
                            throw new InvalidDataException($"Deflate entry '{entry.NormalizedPath}' size overflows 64-bit bounds.");
                        }
                        totalWritten += read;

                        SafePathGuard.ValidateDecompressionBudget(
                            compressedSize,
                            totalWritten,
                            maxUncompressedBytes,
                            maxCompressionRatio,
                            declaredUncompressedBytes: entry.UncompressedSize);

                        onBytesExtracted?.Invoke(read);

                        if (output is SegmentedBufferStream && totalWritten > threshold)
                        {
                            output = ContainerStreamExtraction.SpillToDisk(
                                output,
                                entry.VirtualPath,
                                "zipentry",
                                Math.Max(entry.UncompressedSize, totalWritten));
                        }

                        output.Write(copyBuffer, 0, read);
                    }

                    if (entry.UncompressedSize >= 0 && totalWritten != entry.UncompressedSize)
                    {
                        throw new EndOfStreamException($"Deflate entry '{entry.NormalizedPath}' produced {totalWritten} bytes, expected {entry.UncompressedSize} bytes.");
                    }

                    output.Position = 0;
                    var result = output;
                    output = null;
                    return result;
                }
            }
            catch
            {
                output?.Dispose();
                throw;
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(copyBuffer);
            }
        }

        public FileReader OpenEntryReader(
            ArchiveContainerEntry entry,
            long inMemoryThresholdBytes = DefaultInMemoryThresholdBytes,
            Action<long>? onBytesExtracted = null,
            CancellationToken cancellationToken = default)
        {
            Stream entryStream = OpenEntryStream(entry, inMemoryThresholdBytes, onBytesExtracted, cancellationToken);
            try
            {
                return new FileReader(entry.VirtualPath, entryStream);
            }
            catch
            {
                entryStream.Dispose();
                throw;
            }
        }

        private Stream CreateZeroCopySlice(long dataOffset, long length)
        {
            if (_sharedHandle != null)
            {
                if (_baseStreamOffset < 0 || dataOffset < 0 || dataOffset > long.MaxValue - _baseStreamOffset)
                {
                    throw new InvalidDataException($"ZIP entry slice offset ({_baseStreamOffset} + {dataOffset}) overflows 64-bit bounds.");
                }
                return new SubStream(_sharedHandle, _baseStreamOffset + dataOffset, length);
            }

            return new SubStream(_source, dataOffset, length, syncRoot: _streamLock, leaveOpen: true);
        }

        private static bool TryLocateCentralDirectory(
            Stream source,
            long length,
            out long entryCount,
            out long directoryOffset,
            out long directorySize)
        {
            entryCount = 0;
            directoryOffset = 0;
            directorySize = 0;

            int tailLength = (int)Math.Min(length, EndOfCentralDirectorySize + MaxCommentLength);
            byte[] tail = ArrayPool<byte>.Shared.Rent(tailLength);
            try
            {
                if (!TryReadAt(source, length - tailLength, tail.AsSpan(0, tailLength)))
                {
                    return false;
                }

                int eocd = -1;
                for (int i = tailLength - EndOfCentralDirectorySize; i >= 0; i--)
                {
                    if (BinaryPrimitives.ReadUInt32LittleEndian(tail.AsSpan(i, 4)) == EndOfCentralDirectorySignature)
                    {
                        int commentLen = BinaryPrimitives.ReadUInt16LittleEndian(tail.AsSpan(i + 20, 2));
                        if (i + EndOfCentralDirectorySize + commentLen == tailLength)
                        {
                            eocd = i;
                            break;
                        }
                        if (eocd < 0)
                        {
                            eocd = i;
                        }
                    }
                }

                if (eocd < 0)
                {
                    return false;
                }

                var record = tail.AsSpan(eocd, EndOfCentralDirectorySize);
                entryCount = BinaryPrimitives.ReadUInt16LittleEndian(record.Slice(10, 2));
                directorySize = BinaryPrimitives.ReadUInt32LittleEndian(record.Slice(12, 4));
                directoryOffset = BinaryPrimitives.ReadUInt32LittleEndian(record.Slice(16, 4));

                if (entryCount == ushort.MaxValue || directorySize == uint.MaxValue || directoryOffset == uint.MaxValue)
                {
                    long eocdAbsolute = length - tailLength + eocd;
                    Span<byte> locator = stackalloc byte[20];
                    if (eocdAbsolute < 20
                        || !TryReadAt(source, eocdAbsolute - 20, locator)
                        || BinaryPrimitives.ReadUInt32LittleEndian(locator) != Zip64LocatorSignature)
                    {
                        return false;
                    }

                    long zip64RecordOffset = (long)BinaryPrimitives.ReadUInt64LittleEndian(locator.Slice(8, 8));
                    Span<byte> zip64 = stackalloc byte[56];
                    if (!TryReadAt(source, zip64RecordOffset, zip64)
                        || BinaryPrimitives.ReadUInt32LittleEndian(zip64) != Zip64EndOfCentralDirectorySignature)
                    {
                        return false;
                    }

                    entryCount = (long)BinaryPrimitives.ReadUInt64LittleEndian(zip64.Slice(32, 8));
                    directorySize = (long)BinaryPrimitives.ReadUInt64LittleEndian(zip64.Slice(40, 8));
                    directoryOffset = (long)BinaryPrimitives.ReadUInt64LittleEndian(zip64.Slice(48, 8));
                }

                if (directorySize < 0
                    || directoryOffset < 0
                    || directoryOffset > length - directorySize
                    || entryCount < 0
                    || (entryCount > 0 && entryCount > directorySize / CentralDirectoryFixedSize))
                {
                    return false;
                }

                return true;
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(tail);
            }
        }

        private static void ApplyZip64Extra(
            ReadOnlySpan<byte> extra,
            ref long uncompressedSize,
            ref long compressedSize,
            ref long localHeaderOffset)
        {
            int pos = 0;
            while (pos + 4 <= extra.Length)
            {
                ushort id = BinaryPrimitives.ReadUInt16LittleEndian(extra.Slice(pos, 2));
                ushort size = BinaryPrimitives.ReadUInt16LittleEndian(extra.Slice(pos + 2, 2));
                if (pos + 4 + size > extra.Length)
                {
                    return;
                }

                if (id == 0x0001)
                {
                    var data = extra.Slice(pos + 4, size);
                    int field = 0;
                    if (uncompressedSize == uint.MaxValue && field + 8 <= data.Length)
                    {
                        uncompressedSize = (long)BinaryPrimitives.ReadUInt64LittleEndian(data.Slice(field, 8));
                        field += 8;
                    }
                    if (compressedSize == uint.MaxValue && field + 8 <= data.Length)
                    {
                        compressedSize = (long)BinaryPrimitives.ReadUInt64LittleEndian(data.Slice(field, 8));
                        field += 8;
                    }
                    if (localHeaderOffset == uint.MaxValue && field + 8 <= data.Length)
                    {
                        localHeaderOffset = (long)BinaryPrimitives.ReadUInt64LittleEndian(data.Slice(field, 8));
                    }
                    return;
                }

                pos += 4 + size;
            }
        }

        private static string StripArchiveScheme(string value)
        {
            if (value.StartsWith("archive:/", StringComparison.OrdinalIgnoreCase))
            {
                return value.Substring("archive:/".Length);
            }

            if (value.StartsWith("archive:", StringComparison.OrdinalIgnoreCase))
            {
                return value.Substring("archive:".Length);
            }

            return value;
        }

        private static bool TryReadAt(Stream source, long offset, Span<byte> destination)
        {
            if (offset < 0 || offset > source.Length - destination.Length)
            {
                return false;
            }

            source.Position = offset;
            int read = 0;
            while (read < destination.Length)
            {
                int n = source.Read(destination.Slice(read));
                if (n <= 0)
                {
                    return false;
                }
                read += n;
            }

            return true;
        }

        private static void ReadExactAt(Stream source, long offset, Span<byte> destination)
        {
            if (!TryReadAt(source, offset, destination))
            {
                throw new EndOfStreamException($"Unexpected end of archive stream at offset {offset} (requested {destination.Length} bytes).");
            }
        }

        private void ThrowIfDisposed()
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                throw new ObjectDisposedException(nameof(ArchiveContainerReader));
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                _sharedHandle?.Release();
                if (!_leaveOpen)
                {
                    _source.Dispose();
                }
            }
        }
    }
}

using System;
using System.Buffers;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;

namespace AssetStudio
{
    public class ResourceReader
    {
        private static volatile bool s_enableXorInversionHeuristic;

        /// <summary>
        /// Enables the legacy heuristic that XOR-inverts (0xFF) resource payloads when more than 50%
        /// of the first 1024 bytes equal 0x01. Disabled by default to prevent corrupting legitimate
        /// dark R8/Alpha8 textures and binary payloads.
        /// </summary>
        public static bool EnableXorInversionHeuristic
        {
            get => s_enableXorInversionHeuristic;
            set => s_enableXorInversionHeuristic = value;
        }

        private object? _syncRoot;
        private bool needSearch;
        private string path = string.Empty;
        private SerializedFile? assetsFile;
        private long offset;
        private long size;
        private BinaryReader? reader;
        private readonly byte[]? rawData;
        private bool isEmbedded;

        private static readonly ConditionalWeakTable<Stream, object> StreamSyncRoots = new();

        private object SyncRoot =>
            Volatile.Read(ref _syncRoot)
            ?? Interlocked.CompareExchange(ref _syncRoot, new object(), null)
            ?? _syncRoot!;

        private static object GetStreamSyncRoot(BinaryReader binaryReader)
        {
            var stream = binaryReader.BaseStream;
            if (stream is SubStream { SyncRoot: { } subLock })
            {
                return subLock;
            }
            return StreamSyncRoots.GetValue(stream, static _ => new object());
        }

        private static bool SupportsRandomAccessRead(Stream stream) =>
            stream is IRandomAccessBlockReader
            || stream is SubStream
            || (stream is MemoryStream memStream && memStream.TryGetBuffer(out _));

        private static bool TryReadViaRandomAccess(Stream stream, long targetOffset, Span<byte> destination, out int totalRead)
        {
            totalRead = 0;
            if (stream is IRandomAccessBlockReader blockReader)
            {
                while (totalRead < destination.Length)
                {
                    int read = blockReader.ReadAt(targetOffset + totalRead, destination.Slice(totalRead));
                    if (read <= 0)
                    {
                        break;
                    }
                    totalRead += read;
                }
                return true;
            }

            if (stream is SubStream subStream)
            {
                while (totalRead < destination.Length)
                {
                    int read = subStream.ReadAt(targetOffset + totalRead, destination.Slice(totalRead));
                    if (read <= 0)
                    {
                        break;
                    }
                    totalRead += read;
                }
                return true;
            }

            if (stream is MemoryStream memStream && memStream.TryGetBuffer(out var segment) && segment.Array != null)
            {
                if (targetOffset < 0 || targetOffset > segment.Count)
                {
                    totalRead = 0;
                    return true;
                }
                int available = segment.Count - (int)targetOffset;
                int count = Math.Min(available, destination.Length);
                if (count > 0)
                {
                    segment.Array.AsSpan(segment.Offset + (int)targetOffset, count).CopyTo(destination);
                }
                totalRead = count;
                return true;
            }

            return false;
        }

        internal long InMemoryByteCount => rawData?.LongLength ?? 0L;

        public int Size { get => (int)size; }
        public long LongSize => size;

        public ResourceReader(string path, SerializedFile assetsFile, long offset, long size)
        {
            needSearch = true;
            this.path = NormalizeResourcePath(path);
            this.assetsFile = assetsFile;
            this.offset = offset;
            this.size = size;
        }

        public ResourceReader(byte[] data)
        {
            rawData = data ?? Array.Empty<byte>();
            offset = 0;
            size = rawData.Length;
        }

        public ResourceReader(BinaryReader reader, long offset, long size)
        {
            if (reader is ObjectReader objReader)
            {
                this.assetsFile = objReader.assetsFile;
                this.isEmbedded = true;
            }
            else
            {
                this.reader = reader;
            }
            this.offset = offset;
            this.size = size;
        }

        private static readonly System.Buffers.SearchValues<char> InvalidResourcePathChars =
            System.Buffers.SearchValues.Create(Path.GetInvalidPathChars());

        private BinaryReader GetReader(out bool shouldDispose)
        {
            lock (SyncRoot)
            {
                shouldDispose = false;
                if (needSearch)
                {
                    var normalizedPath = NormalizePath(path);
                    // The resource path comes straight from (possibly corrupt) serialized data. Characters that can
                    // never appear in a file system path (NUL, and on Windows <>|" etc.) would otherwise surface as
                    // ArgumentException from File.Open; such a resource simply cannot exist.
                    if (normalizedPath.AsSpan().IndexOfAny(InvalidResourcePathChars) >= 0)
                    {
                        throw new FileNotFoundException($"Can't find the resource file: invalid characters in resource path '{path.Replace("\0", "\\0")}'.");
                    }
                    var resourceFileName = Path.GetFileName(normalizedPath);

                    if (assetsFile != null && (string.Equals(resourceFileName, assetsFile.fileName, StringComparison.OrdinalIgnoreCase)
                        || string.Equals(normalizedPath, assetsFile.fileName, StringComparison.OrdinalIgnoreCase)))
                    {
                        needSearch = false;
                        reader = assetsFile.reader;
                        return CloneIfFileReader(reader, out shouldDispose);
                    }

                    if (assetsFile?.GetStandaloneSiblingPath(normalizedPath) is { } sibling
                        && assetsFile.assetsManager is { } manager)
                    {
                        var key = NormalizePath(sibling);
                        BinaryReader? resolvedReader;
                        lock (manager.loadLock)
                        {
                            manager.resourceFileReaders.TryGetValue(key, out resolvedReader);
                        }

                        if (resolvedReader == null)
                        {
                            var created = new FileReader(sibling);
                            bool registered = false;
                            try
                            {
                                lock (manager.loadLock)
                                {
                                    if (manager.resourceFileReaders.TryGetValue(key, out var existingReader))
                                    {
                                        resolvedReader = existingReader;
                                    }
                                    else
                                    {
                                        manager.RegisterResourceFileReader(created, key);
                                        resolvedReader = created;
                                        registered = true;
                                    }
                                }
                            }
                            finally
                            {
                                if (!registered)
                                {
                                    created.Dispose();
                                }
                            }
                        }

                        reader = resolvedReader;
                        needSearch = false;
                        return CloneIfFileReader(resolvedReader, out shouldDispose);
                    }

                    if (assetsFile?.assetsManager != null
                        && assetsFile.assetsManager.TryGetBundleScopedResourceReader(
                            assetsFile.originalPath,
                            normalizedPath,
                            resourceFileName,
                            out var scopedReader)
                        && CanReadRange(scopedReader))
                    {
                        needSearch = false;
                        reader = scopedReader;
                        return CloneIfFileReader(scopedReader, out shouldDispose);
                    }

                    if (assetsFile?.assetsManager != null
                        && assetsFile.assetsManager.resourceFileReaders.TryGetValue(normalizedPath, out var cachedReader)
                        && CanReadRange(cachedReader))
                    {
                        needSearch = false;
                        reader = cachedReader;
                        return CloneIfFileReader(cachedReader, out shouldDispose);
                    }
                    if (TryGetResourceReaderBySuffix(normalizedPath, out var suffixReader))
                    {
                        needSearch = false;
                        reader = suffixReader;
                        return CloneIfFileReader(suffixReader, out shouldDispose);
                    }
                    if (!HasDirectory(normalizedPath)
                        && assetsFile?.assetsManager != null
                        && assetsFile.assetsManager.resourceFileReaders.TryGetValue(resourceFileName, out var fileNameReader)
                        && CanReadRange(fileNameReader))
                    {
                        needSearch = false;
                        reader = fileNameReader;
                        return CloneIfFileReader(fileNameReader, out shouldDispose);
                    }

                    var resourceFilePath = ResolveResourceFilePath(resourceFileName, normalizedPath);
                    if (resourceFilePath != null)
                    {
                        var resolvedKey = NormalizePath(Path.GetFullPath(resourceFilePath));
                        var fileReader = new FileReader(resourceFilePath);
                        if (assetsFile?.assetsManager != null)
                        {
                            needSearch = false;
                            if (!HasDirectory(normalizedPath) && !assetsFile.assetsManager.resourceFileReaders.ContainsKey(resourceFileName))
                            {
                                assetsFile.assetsManager.RegisterResourceFileReader(fileReader, normalizedPath, resolvedKey, resourceFileName);
                            }
                            else
                            {
                                assetsFile.assetsManager.RegisterResourceFileReader(fileReader, normalizedPath, resolvedKey);
                            }
                            reader = fileReader;
                            return CloneIfFileReader(fileReader, out shouldDispose);
                        }
                        shouldDispose = true;
                        return fileReader;
                    }
                    throw new FileNotFoundException($"Can't find the resource file {path}");
                }
                else
                {
                    if (isEmbedded && assetsFile != null)
                    {
                        shouldDispose = true;
                        return assetsFile.reader.Clone();
                    }
                    if (reader == null)
                    {
                        throw new InvalidOperationException("Resource reader is not initialized.");
                    }
                    return CloneIfFileReader(reader, out shouldDispose);
                }
            }
        }

        private bool TryGetResourceReaderBySuffix(string normalizedPath, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out BinaryReader? reader)
        {
            reader = null;
            if (string.IsNullOrEmpty(normalizedPath) || assetsFile?.assetsManager == null)
            {
                return false;
            }

            BinaryReader? matchedReader = null;
            foreach (var pair in assetsFile.assetsManager.resourceFileReaders)
            {
                var key = NormalizePath(pair.Key);
                if (!key.EndsWith(normalizedPath, StringComparison.OrdinalIgnoreCase) || !CanReadRange(pair.Value))
                {
                    continue;
                }

                if (matchedReader == null || ReferenceEquals(matchedReader, pair.Value))
                {
                    matchedReader = pair.Value;
                    continue;
                }

                return false;
            }

            reader = matchedReader;
            return reader != null;
        }

        private static BinaryReader CloneIfFileReader(BinaryReader binaryReader, out bool shouldDispose)
        {
            if (binaryReader is FileReader fileReader)
            {
                shouldDispose = true;
                return fileReader.Clone();
            }

            if (binaryReader.BaseStream is IRandomAccessBlockReader)
            {
                shouldDispose = false;
                return binaryReader;
            }

            if (binaryReader.BaseStream is SubStream { BaseStream: UnityFsBlockStream or RegisteredCodecBlockStream } lazySub)
            {
                shouldDispose = true;
                return new BinaryReader(new SubStream(lazySub.BaseStream, lazySub.Offset, lazySub.Length, lazySub.SyncRoot, leaveOpen: true));
            }

            shouldDispose = false;
            return binaryReader;
        }

        private string? ResolveResourceFilePath(string resourceFileName, string normalizedPath)
        {
            var searchRoots = GetSearchRoots();
            if (searchRoots.Length == 0 || string.IsNullOrEmpty(normalizedPath))
            {
                return null;
            }

            bool hasValidFileName = !string.IsNullOrEmpty(resourceFileName)
                && resourceFileName != "."
                && resourceFileName != "..";

            // Confine rooted paths strictly inside the allowed search roots to block arbitrary host file reads.
            if (Path.IsPathRooted(normalizedPath))
            {
                if (IsPathWithinAnyRoot(normalizedPath, searchRoots))
                {
                    if (File.Exists(normalizedPath))
                    {
                        return Path.GetFullPath(normalizedPath);
                    }

                    var dir = Path.GetDirectoryName(normalizedPath);
                    if (hasValidFileName && dir != null && Directory.Exists(dir))
                    {
                        var matchedFile = Directory.EnumerateFiles(dir)
                            .FirstOrDefault(f => string.Equals(Path.GetFileName(f), resourceFileName, StringComparison.OrdinalIgnoreCase));
                        if (matchedFile != null && IsPathWithinAnyRoot(matchedFile, searchRoots))
                        {
                            return Path.GetFullPath(matchedFile);
                        }
                    }
                }
            }

            foreach (var root in searchRoots)
            {
                if (!Path.IsPathRooted(normalizedPath))
                {
                    var directPath = Path.Combine(root, normalizedPath);
                    if (IsPathWithinRoot(directPath, root))
                    {
                        if (File.Exists(directPath))
                        {
                            return Path.GetFullPath(directPath);
                        }

                        var directDir = Path.GetDirectoryName(directPath);
                        if (directDir != null && Directory.Exists(directDir))
                        {
                            var fileToFind = Path.GetFileName(directPath);
                            var matchedFile = Directory.EnumerateFiles(directDir)
                                .FirstOrDefault(f => string.Equals(Path.GetFileName(f), fileToFind, StringComparison.OrdinalIgnoreCase));
                            if (matchedFile != null && IsPathWithinRoot(matchedFile, root))
                            {
                                return Path.GetFullPath(matchedFile);
                            }
                        }
                    }
                }

                if (!hasValidFileName)
                {
                    continue;
                }

                var resourceFilePath = Path.Combine(root, resourceFileName);
                if (IsPathWithinRoot(resourceFilePath, root) && File.Exists(resourceFilePath))
                {
                    return Path.GetFullPath(resourceFilePath);
                }

                if (Directory.Exists(root))
                {
                    var matchedFile = Directory.EnumerateFiles(root)
                        .FirstOrDefault(f => string.Equals(Path.GetFileName(f), resourceFileName, StringComparison.OrdinalIgnoreCase));
                    if (matchedFile != null && IsPathWithinRoot(matchedFile, root))
                    {
                        return Path.GetFullPath(matchedFile);
                    }

                    var findFiles = ImportHelper.GetFilesSafe(root, "*", true)
                        .Where(f => string.Equals(Path.GetFileName(f), resourceFileName, StringComparison.OrdinalIgnoreCase)
                            && IsPathWithinRoot(f, root))
                        .ToArray();

                    var suffixMatches = findFiles
                        .Where(x => NormalizePath(x).EndsWith(normalizedPath, StringComparison.OrdinalIgnoreCase))
                        .ToArray();
                    if (suffixMatches.Length == 1)
                    {
                        return Path.GetFullPath(suffixMatches[0]);
                    }
                    if (suffixMatches.Length > 1)
                    {
                        throw new IOException($"Found multiple resource files matching {path}");
                    }
                    if (findFiles.Length == 1)
                    {
                        return Path.GetFullPath(findFiles[0]);
                    }
                }
            }

            // Fallback for renamed companion files (like level77 + level77.resS / level77.assets.resS)
            var assetsFileDir = assetsFile != null ? Path.GetDirectoryName(assetsFile.fullName) : null;
            if (hasValidFileName && assetsFile != null && !string.IsNullOrEmpty(assetsFileDir))
            {
                var assetsFileNameWithoutExt = Path.GetFileNameWithoutExtension(assetsFile.fullName);
                var resourceExtension = Path.GetExtension(resourceFileName); // e.g. ".resS" or ".resource"
                if (!string.IsNullOrEmpty(resourceExtension))
                {
                    string[] possibleNames = {
                        assetsFileNameWithoutExt + resourceExtension,
                        assetsFileNameWithoutExt + ".assets" + resourceExtension,
                        assetsFileNameWithoutExt + (resourceExtension.Equals(".resS", StringComparison.OrdinalIgnoreCase) ? ".resource" : ".resS"),
                        assetsFileNameWithoutExt + ".assets" + (resourceExtension.Equals(".resS", StringComparison.OrdinalIgnoreCase) ? ".resource" : ".resS")
                    };

                    foreach (var name in possibleNames)
                    {
                        var companionPath = Path.Combine(assetsFileDir, name);
                        if (IsPathWithinAnyRoot(companionPath, searchRoots) && File.Exists(companionPath))
                        {
                            return Path.GetFullPath(companionPath);
                        }
                    }
                }
            }

            return null;
        }

        private string[] GetSearchRoots()
        {
            if (assetsFile == null)
            {
                return Array.Empty<string>();
            }

            var candidates = new[]
            {
                Path.GetDirectoryName(assetsFile.fullName),
                Path.GetDirectoryName(assetsFile.originalPath),
                assetsFile.assetsManager?.ProjectRoot
            };

            return candidates
                .Where(x => !string.IsNullOrEmpty(x) && Directory.Exists(x))
                .Select(x =>
                {
                    try { return Path.GetFullPath(x!); }
                    catch { return null; }
                })
                .Where(x => !string.IsNullOrEmpty(x))
                .Select(x => x!)
                .Distinct(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal)
                .ToArray();
        }

        private static bool IsPathWithinAnyRoot(string candidatePath, string[] roots)
        {
            foreach (var root in roots)
            {
                if (IsPathWithinRoot(candidatePath, root))
                {
                    return true;
                }
            }
            return false;
        }

        private static bool IsPathWithinRoot(string candidatePath, string rootDir)
        {
            if (string.IsNullOrEmpty(candidatePath) || string.IsNullOrEmpty(rootDir))
            {
                return false;
            }

            try
            {
                var fullCandidate = Path.GetFullPath(candidatePath);
                var fullRoot = Path.GetFullPath(rootDir)
                    .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                    + Path.DirectorySeparatorChar;
                var comparison = OperatingSystem.IsWindows()
                    ? StringComparison.OrdinalIgnoreCase
                    : StringComparison.Ordinal;
                return fullCandidate.StartsWith(fullRoot, comparison);
            }
            catch
            {
                return false;
            }
        }

        private static string NormalizePath(string value)
        {
            return value.Replace('/', Path.DirectorySeparatorChar).Replace('\\', Path.DirectorySeparatorChar);
        }

        private static string NormalizeResourcePath(string? value)
        {
            if (value == null)
            {
                return string.Empty;
            }

            const string archivePrefix = "archive:/";
            if (value.StartsWith(archivePrefix, StringComparison.OrdinalIgnoreCase))
            {
                value = value.Substring(archivePrefix.Length);
                var slash = value.IndexOf('/');
                if (slash >= 0)
                {
                    value = value.Substring(slash + 1);
                }
            }

            return value;
        }

        private static bool HasDirectory(string value)
        {
            return !string.IsNullOrEmpty(Path.GetDirectoryName(value));
        }

        private bool CanReadRange(BinaryReader binaryReader)
        {
            try
            {
                long length = binaryReader.BaseStream.Length;
                return offset >= 0 && size >= 0 && offset <= length && size <= length - offset;
            }
            catch (ObjectDisposedException)
            {
                return false;
            }
            catch (IOException)
            {
                return false;
            }
        }

        public bool TryValidateAvailableRange(long requestedBytes = -1)
        {
            if (offset < 0 || size < 0 || size > int.MaxValue)
            {
                return false;
            }

            long required = requestedBytes >= 0 ? requestedBytes : size;
            if (required < 0 || required > size)
            {
                return false;
            }

            if (rawData != null)
            {
                return required <= rawData.Length;
            }

            if (required == 0)
            {
                return true;
            }

            BinaryReader binaryReader;
            bool shouldDispose;
            try
            {
                binaryReader = GetReader(out shouldDispose);
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException or IOException or UnauthorizedAccessException or ObjectDisposedException or InvalidDataException)
            {
                return false;
            }

            try
            {
                if (shouldDispose || SupportsRandomAccessRead(binaryReader.BaseStream))
                {
                    var stream = binaryReader.BaseStream;
                    return !stream.CanSeek || (offset <= stream.Length && required <= stream.Length - offset);
                }

                lock (GetStreamSyncRoot(binaryReader))
                {
                    var stream = binaryReader.BaseStream;
                    return !stream.CanSeek || (offset <= stream.Length && required <= stream.Length - offset);
                }
            }
            catch (Exception ex) when (ex is ObjectDisposedException or IOException or NotSupportedException)
            {
                return false;
            }
            finally
            {
                if (shouldDispose)
                {
                    binaryReader.Dispose();
                }
            }
        }

        public bool TryValidateSegmentRange(long segmentOffset, long byteCount)
        {
            if (offset < 0
                || size < 0
                || segmentOffset < 0
                || byteCount < 0
                || segmentOffset > size
                || byteCount > size - segmentOffset
                || offset > long.MaxValue - segmentOffset)
            {
                return false;
            }

            if (rawData != null)
            {
                return segmentOffset <= rawData.Length && byteCount <= rawData.Length - segmentOffset;
            }

            long targetOffset = offset + segmentOffset;
            BinaryReader binaryReader;
            bool shouldDispose;
            try
            {
                binaryReader = GetReader(out shouldDispose);
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException or IOException or UnauthorizedAccessException or ObjectDisposedException or InvalidDataException)
            {
                return false;
            }

            try
            {
                if (shouldDispose || SupportsRandomAccessRead(binaryReader.BaseStream))
                {
                    var stream = binaryReader.BaseStream;
                    return !stream.CanSeek || (targetOffset <= stream.Length && byteCount <= stream.Length - targetOffset);
                }

                lock (GetStreamSyncRoot(binaryReader))
                {
                    var stream = binaryReader.BaseStream;
                    return !stream.CanSeek || (targetOffset <= stream.Length && byteCount <= stream.Length - targetOffset);
                }
            }
            catch (Exception ex) when (ex is ObjectDisposedException or IOException or NotSupportedException)
            {
                return false;
            }
            finally
            {
                if (shouldDispose)
                {
                    binaryReader.Dispose();
                }
            }
        }

        private static void ValidateStreamRange(Stream stream, long targetOffset, long byteCount, string resourcePath)
        {
            if (targetOffset < 0 || byteCount < 0)
            {
                throw new EndOfStreamException($"Invalid resource range (offset {targetOffset}, size {byteCount}) for {resourcePath}.");
            }
            if (stream.CanSeek && (targetOffset > stream.Length || byteCount > stream.Length - targetOffset))
            {
                throw new EndOfStreamException($"Unable to read {byteCount} bytes from resource {resourcePath} at offset {targetOffset} (stream length {stream.Length}).");
            }
        }

        private static int ReadExact(BinaryReader binaryReader, byte[] buffer, int bufferOffset, int count)
        {
            int totalRead = 0;
            while (totalRead < count)
            {
                int read = binaryReader.Read(buffer, bufferOffset + totalRead, count - totalRead);
                if (read <= 0)
                {
                    break;
                }
                totalRead += read;
            }
            return totalRead;
        }

        private static bool ShouldApplyXorInversionHeuristic(ReadOnlySpan<byte> data)
        {
            int sampleSize = Math.Min(data.Length, 1024);
            if (sampleSize == 0)
            {
                return false;
            }

            int count01 = 0;
            for (int i = 0; i < sampleSize; i++)
            {
                if (data[i] == 0x01)
                {
                    count01++;
                }
            }

            return count01 * 2 > sampleSize;
        }

        private static void ApplyXorInversionInPlace(Span<byte> data)
        {
            for (int i = 0; i < data.Length; i++)
            {
                data[i] ^= 0xFF;
            }
        }

        private static int ReadExact(Stream stream, Span<byte> destination)
        {
            int totalRead = 0;
            while (totalRead < destination.Length)
            {
                int read = stream.Read(destination.Slice(totalRead));
                if (read <= 0)
                {
                    break;
                }
                totalRead += read;
            }
            return totalRead;
        }

        public int ReadData(Span<byte> destination)
        {
            if (offset < 0 || size < 0 || size > int.MaxValue)
            {
                throw new InvalidDataException($"Invalid resource range (offset {offset}, size {size}) for {path}.");
            }
            if (size > destination.Length)
            {
                throw new ArgumentOutOfRangeException(nameof(destination), $"Destination buffer ({destination.Length} bytes) is smaller than resource size ({size} bytes).");
            }

            int toRead = (int)size;
            if (toRead == 0)
            {
                return 0;
            }

            if (rawData != null)
            {
                if (toRead > rawData.Length)
                {
                    throw new EndOfStreamException($"Unable to read {size} bytes from resource {path} (length {rawData.Length}).");
                }
                rawData.AsSpan(0, toRead).CopyTo(destination);
                return toRead;
            }

            var targetSlice = destination.Slice(0, toRead);
            var binaryReader = GetReader(out var shouldDispose);
            try
            {
                int read;
                var stream = binaryReader.BaseStream;
                if (SupportsRandomAccessRead(stream))
                {
                    ValidateStreamRange(stream, offset, size, path);
                    TryReadViaRandomAccess(stream, offset, targetSlice, out read);
                }
                else if (shouldDispose)
                {
                    ValidateStreamRange(stream, offset, size, path);
                    if (stream.Position != offset)
                    {
                        stream.Position = offset;
                    }
                    read = ReadExact(stream, targetSlice);
                }
                else
                {
                    lock (GetStreamSyncRoot(binaryReader))
                    {
                        ValidateStreamRange(stream, offset, size, path);
                        if (stream.Position != offset)
                        {
                            stream.Position = offset;
                        }
                        read = ReadExact(stream, targetSlice);
                    }
                }

                if (read != toRead)
                {
                    throw new EndOfStreamException($"Unable to read {size} bytes from resource {path} at offset {offset}. Read {read} bytes.");
                }

                if (EnableXorInversionHeuristic && ShouldApplyXorInversionHeuristic(targetSlice))
                {
                    ApplyXorInversionInPlace(targetSlice);
                }

                return toRead;
            }
            finally
            {
                if (shouldDispose)
                {
                    binaryReader.Dispose();
                }
            }
        }

        public PooledByteBuffer GetDataPooled(
            MemoryBudgetTracker? memoryBudget = null,
            MemoryBudgetCategory category = MemoryBudgetCategory.ReadBufferPool,
            WorkPriority priority = WorkPriority.Batch,
            CancellationToken cancellationToken = default)
        {
            if (offset < 0 || size < 0 || size > int.MaxValue)
            {
                throw new InvalidDataException($"Invalid resource range (offset {offset}, size {size}) for {path}.");
            }

            int toRead = (int)size;
            if (toRead == 0)
            {
                return PooledByteBuffer.Rent(0, memoryBudget, category, priority, clearOnReturn: false, cancellationToken);
            }

            if (rawData != null)
            {
                if (toRead > rawData.Length)
                {
                    throw new EndOfStreamException($"Unable to read {size} bytes from resource {path} (length {rawData.Length}).");
                }

                var rawBuffer = PooledByteBuffer.Rent(toRead, memoryBudget, category, priority, clearOnReturn: false, cancellationToken);
                try
                {
                    rawData.AsSpan(0, toRead).CopyTo(rawBuffer.Span);
                    return rawBuffer;
                }
                catch
                {
                    rawBuffer.Dispose();
                    throw;
                }
            }

            var binaryReader = GetReader(out var shouldDispose);
            try
            {
                var stream = binaryReader.BaseStream;
                bool canRandomAccess = SupportsRandomAccessRead(stream);
                if (shouldDispose || canRandomAccess)
                {
                    ValidateStreamRange(stream, offset, size, path);
                    var buffer = PooledByteBuffer.Rent(toRead, memoryBudget, category, priority, clearOnReturn: false, cancellationToken);
                    try
                    {
                        int read;
                        if (!TryReadViaRandomAccess(stream, offset, buffer.Span, out read))
                        {
                            if (stream.Position != offset)
                            {
                                stream.Position = offset;
                            }
                            read = ReadExact(stream, buffer.Span);
                        }
                        if (read != toRead)
                        {
                            throw new EndOfStreamException($"Unable to read {size} bytes from resource {path} at offset {offset}. Read {read} bytes.");
                        }

                        if (EnableXorInversionHeuristic && ShouldApplyXorInversionHeuristic(buffer.Span))
                        {
                            ApplyXorInversionInPlace(buffer.Span);
                        }

                        return buffer;
                    }
                    catch
                    {
                        buffer.Dispose();
                        throw;
                    }
                }
                else
                {
                    lock (GetStreamSyncRoot(binaryReader))
                    {
                        ValidateStreamRange(stream, offset, size, path);
                        var buffer = PooledByteBuffer.Rent(toRead, memoryBudget, category, priority, clearOnReturn: false, cancellationToken);
                        try
                        {
                            if (stream.Position != offset)
                            {
                                stream.Position = offset;
                            }
                            int read = ReadExact(stream, buffer.Span);
                            if (read != toRead)
                            {
                                throw new EndOfStreamException($"Unable to read {size} bytes from resource {path} at offset {offset}. Read {read} bytes.");
                            }

                            if (EnableXorInversionHeuristic && ShouldApplyXorInversionHeuristic(buffer.Span))
                            {
                                ApplyXorInversionInPlace(buffer.Span);
                            }

                            return buffer;
                        }
                        catch
                        {
                            buffer.Dispose();
                            throw;
                        }
                    }
                }
            }
            finally
            {
                if (shouldDispose)
                {
                    binaryReader.Dispose();
                }
            }
        }

        public byte[] GetData()
        {
            if (offset < 0 || size < 0 || size > int.MaxValue)
            {
                throw new InvalidDataException($"Invalid resource range (offset {offset}, size {size}) for {path}.");
            }
            if (rawData != null)
            {
                if (size > rawData.Length)
                {
                    throw new EndOfStreamException($"Unable to read {size} bytes from resource {path} (length {rawData.Length}).");
                }
                var copy = new byte[size];
                Buffer.BlockCopy(rawData, 0, copy, 0, (int)size);
                return copy;
            }

            var binaryReader = GetReader(out var shouldDispose);
            try
            {
                byte[] data;
                var stream = binaryReader.BaseStream;
                if (SupportsRandomAccessRead(stream))
                {
                    ValidateStreamRange(stream, offset, size, path);
                    data = new byte[(int)size];
                    TryReadViaRandomAccess(stream, offset, data, out int read);
                    if (read != size)
                    {
                        throw new EndOfStreamException($"Unable to read {size} bytes from resource {path} at offset {offset}. Read {read} bytes.");
                    }
                }
                else if (shouldDispose)
                {
                    ValidateStreamRange(stream, offset, size, path);
                    if (stream.Position != offset)
                    {
                        stream.Position = offset;
                    }
                    data = binaryReader.ReadBytes((int)size);
                }
                else
                {
                    lock (GetStreamSyncRoot(binaryReader))
                    {
                        ValidateStreamRange(stream, offset, size, path);
                        if (stream.Position != offset)
                        {
                            stream.Position = offset;
                        }
                        data = binaryReader.ReadBytes((int)size);
                    }
                }
                if (data.Length != size)
                {
                    throw new EndOfStreamException($"Unable to read {size} bytes from resource {path} at offset {offset}. Read {data.Length} bytes.");
                }

                if (EnableXorInversionHeuristic && ShouldApplyXorInversionHeuristic(data))
                {
                    ApplyXorInversionInPlace(data);
                }

                return data;
            }
            finally
            {
                if (shouldDispose)
                {
                    binaryReader.Dispose();
                }
            }
        }

        public void GetData(byte[] buff)
        {
            if (buff == null)
            {
                throw new ArgumentNullException(nameof(buff));
            }
            if (offset < 0 || size < 0 || size > int.MaxValue)
            {
                throw new InvalidDataException($"Invalid resource range (offset {offset}, size {size}) for {path}.");
            }
            if (size > buff.Length)
            {
                throw new ArgumentOutOfRangeException(nameof(buff), $"Destination buffer ({buff.Length} bytes) is smaller than resource size ({size} bytes).");
            }

            int toRead = (int)size;
            if (rawData != null)
            {
                if (toRead > rawData.Length)
                {
                    throw new EndOfStreamException($"Unable to read {size} bytes from resource {path} (length {rawData.Length}).");
                }
                Buffer.BlockCopy(rawData, 0, buff, 0, toRead);
                return;
            }

            var binaryReader = GetReader(out var shouldDispose);
            try
            {
                int read;
                var stream = binaryReader.BaseStream;
                if (SupportsRandomAccessRead(stream))
                {
                    ValidateStreamRange(stream, offset, size, path);
                    TryReadViaRandomAccess(stream, offset, buff.AsSpan(0, toRead), out read);
                }
                else if (shouldDispose)
                {
                    ValidateStreamRange(stream, offset, size, path);
                    if (stream.Position != offset)
                    {
                        stream.Position = offset;
                    }
                    read = ReadExact(binaryReader, buff, 0, toRead);
                }
                else
                {
                    lock (GetStreamSyncRoot(binaryReader))
                    {
                        ValidateStreamRange(stream, offset, size, path);
                        if (stream.Position != offset)
                        {
                            stream.Position = offset;
                        }
                        read = ReadExact(binaryReader, buff, 0, toRead);
                    }
                }
                if (read != toRead)
                {
                    throw new EndOfStreamException($"Unable to read {size} bytes from resource {path} at offset {offset}. Read {read} bytes.");
                }

                // Inspect and transform only the 'toRead' bytes actually read — buff may be oversized from BigArrayPool.
                var payloadSpan = buff.AsSpan(0, toRead);
                if (EnableXorInversionHeuristic && ShouldApplyXorInversionHeuristic(payloadSpan))
                {
                    ApplyXorInversionInPlace(payloadSpan);
                }
            }
            finally
            {
                if (shouldDispose)
                {
                    binaryReader.Dispose();
                }
            }
        }

        public ReadSession OpenReadSession()
        {
            if (rawData != null)
            {
                return new ReadSession(rawData, size, path);
            }

            var binaryReader = GetReader(out var shouldDispose);
            return new ReadSession(binaryReader, shouldDispose, offset, size, path, shouldDispose ? null : GetStreamSyncRoot(binaryReader));
        }

        public void ReadSegment(long segmentOffset, byte[] buffer, int bufferOffset, int count)
        {
            using (var session = OpenReadSession())
            {
                session.ReadSegment(segmentOffset, buffer, bufferOffset, count);
            }
        }

        public sealed class ReadSession : IDisposable
        {
            private readonly byte[]? rawData;
            private BinaryReader? binaryReader;
            private readonly bool shouldDispose;
            private readonly long baseOffset;
            private readonly long size;
            private readonly string resourcePath;
            private readonly object? syncRoot;
            private bool disposed;

            public long Size => size;

            internal ReadSession(byte[] rawData, long size, string resourcePath)
            {
                this.rawData = rawData;
                this.size = size;
                this.resourcePath = resourcePath;
            }

            internal ReadSession(BinaryReader binaryReader, bool shouldDispose, long baseOffset, long size, string resourcePath, object? syncRoot = null)
            {
                this.binaryReader = binaryReader ?? throw new ArgumentNullException(nameof(binaryReader));
                this.shouldDispose = shouldDispose;
                this.baseOffset = baseOffset;
                this.size = size;
                this.resourcePath = resourcePath;
                this.syncRoot = shouldDispose ? null : (syncRoot ?? binaryReader);
            }

            public int ReadSegment(long segmentOffset, byte[] buff, int buffOffset, int count)
            {
                if (disposed)
                {
                    throw new ObjectDisposedException(nameof(ReadSession));
                }
                if (buff == null)
                {
                    throw new ArgumentNullException(nameof(buff));
                }
                if (buffOffset < 0 || count < 0 || buffOffset > buff.Length - count)
                {
                    throw new ArgumentOutOfRangeException(nameof(count));
                }
                if (segmentOffset < 0 || size < count || segmentOffset > size - count)
                {
                    throw new EndOfStreamException($"Unable to read {count} bytes from resource {resourcePath} at segment offset {segmentOffset} (size {size}).");
                }
                if (count == 0)
                {
                    return 0;
                }

                if (rawData != null)
                {
                    if (segmentOffset > rawData.Length || count > rawData.Length - segmentOffset)
                    {
                        throw new EndOfStreamException($"Unable to read {count} bytes from resource {resourcePath} at segment offset {segmentOffset} (length {rawData.Length}).");
                    }
                    Buffer.BlockCopy(rawData, (int)segmentOffset, buff, buffOffset, count);
                    return count;
                }

                var reader = binaryReader ?? throw new ObjectDisposedException(nameof(ReadSession));
                if (baseOffset < 0 || segmentOffset > long.MaxValue - baseOffset)
                {
                    throw new EndOfStreamException($"Invalid resource offset ({baseOffset} + {segmentOffset}) for {resourcePath}.");
                }
                var targetPosition = baseOffset + segmentOffset;
                if (shouldDispose)
                {
                    return ReadSegmentCore(reader, targetPosition, segmentOffset, buff, buffOffset, count);
                }

                lock (syncRoot!)
                {
                    return ReadSegmentCore(reader, targetPosition, segmentOffset, buff, buffOffset, count);
                }
            }

            private int ReadSegmentCore(BinaryReader reader, long targetPosition, long segmentOffset, byte[] buff, int buffOffset, int count)
            {
                var stream = reader.BaseStream;
                ValidateStreamRange(stream, targetPosition, count, resourcePath);
                if (TryReadViaRandomAccess(stream, targetPosition, buff.AsSpan(buffOffset, count), out int randomRead))
                {
                    if (randomRead != count)
                    {
                        throw new EndOfStreamException($"Unable to read {count} bytes from resource {resourcePath} at segment offset {segmentOffset}. Read {randomRead} bytes.");
                    }
                    return randomRead;
                }

                if (stream.Position != targetPosition)
                {
                    stream.Position = targetPosition;
                }

                var read = ReadExact(reader, buff, buffOffset, count);
                if (read != count)
                {
                    throw new EndOfStreamException($"Unable to read {count} bytes from resource {resourcePath} at segment offset {segmentOffset}. Read {read} bytes.");
                }
                return read;
            }

            public void Dispose()
            {
                if (disposed)
                {
                    return;
                }
                disposed = true;
                if (shouldDispose)
                {
                    binaryReader?.Dispose();
                }
                binaryReader = null;
            }
        }

        public void WriteData(string path)
        {
            WriteData(path, memoryBudget: null);
        }

        public void WriteData(
            string path,
            MemoryBudgetTracker? memoryBudget,
            WorkPriority priority = WorkPriority.Batch,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (rawData != null)
            {
                using var ioSlot = memoryBudget != null
                    ? memoryBudget.AcquireIoSlotAsync(priority, cancellationToken).AsTask().GetAwaiter().GetResult()
                    : null;
                using (var writer = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    writer.Write(rawData, 0, (int)size);
                }
                return;
            }

            using var ioLease = memoryBudget != null
                ? memoryBudget.AcquireIoSlotAsync(priority, cancellationToken).AsTask().GetAwaiter().GetResult()
                : null;
            var binaryReader = GetReader(out var shouldDispose);
            try
            {
                var stream = binaryReader.BaseStream;
                if (shouldDispose || SupportsRandomAccessRead(stream))
                {
                    WriteDataCore(stream, path, memoryBudget, priority, cancellationToken);
                }
                else
                {
                    lock (GetStreamSyncRoot(binaryReader))
                    {
                        WriteDataCore(stream, path, memoryBudget, priority, cancellationToken);
                    }
                }
            }
            finally
            {
                if (shouldDispose)
                {
                    binaryReader.Dispose();
                }
            }
        }

        private void WriteDataCore(
            Stream sourceStream,
            string outputPath,
            MemoryBudgetTracker? memoryBudget,
            WorkPriority priority,
            CancellationToken cancellationToken)
        {
            ValidateStreamRange(sourceStream, offset, size, this.path);
            bool useRandomAccess = SupportsRandomAccessRead(sourceStream);
            if (!useRandomAccess && sourceStream.Position != offset)
            {
                sourceStream.Position = offset;
            }
            using (var writer = new FileStream(outputPath, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                if (size == 0)
                {
                    return;
                }

                if (memoryBudget != null)
                {
                    int chunkSize = (int)Math.Min(Math.Min(size, 128L * 1024L), memoryBudget.GetEffectiveCategoryCapBytes(MemoryBudgetCategory.Export));
                    if (chunkSize > 0)
                    {
                        using var chunk = memoryBudget.RentBuffer(chunkSize, MemoryBudgetCategory.Export, priority, cancellationToken: cancellationToken);
                        long remaining = size;
                        long currentOffset = offset;
                        while (remaining > 0)
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            int toRead = (int)Math.Min(chunk.Length, remaining);
                            int read;
                            if (useRandomAccess)
                            {
                                TryReadViaRandomAccess(sourceStream, currentOffset, chunk.Array.AsSpan(0, toRead), out read);
                            }
                            else
                            {
                                read = sourceStream.Read(chunk.Array, 0, toRead);
                            }
                            if (read <= 0)
                            {
                                throw new EndOfStreamException($"Unable to read {size} bytes from resource {this.path} at offset {offset}. Reached EOF after {size - remaining} bytes.");
                            }
                            writer.Write(chunk.Array, 0, read);
                            remaining -= read;
                            currentOffset += read;
                        }
                        return;
                    }
                }

                int fallbackChunkSize = (int)Math.Min(size, 128L * 1024L);
                byte[] rented = ArrayPool<byte>.Shared.Rent(fallbackChunkSize);
                try
                {
                    long remaining = size;
                    long currentOffset = offset;
                    while (remaining > 0)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        int toRead = (int)Math.Min(rented.Length, remaining);
                        int read;
                        if (useRandomAccess)
                        {
                            TryReadViaRandomAccess(sourceStream, currentOffset, rented.AsSpan(0, toRead), out read);
                        }
                        else
                        {
                            read = sourceStream.Read(rented, 0, toRead);
                        }
                        if (read <= 0)
                        {
                            throw new EndOfStreamException($"Unable to read {size} bytes from resource {this.path} at offset {offset}. Reached EOF after {size - remaining} bytes.");
                        }
                        writer.Write(rented, 0, read);
                        remaining -= read;
                        currentOffset += read;
                    }
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(rented);
                }
            }
        }
    }
}

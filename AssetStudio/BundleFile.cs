#nullable enable
using K4os.Compression.LZ4;
using Microsoft.Win32.SafeHandles;
using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Globalization;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio.Scheduling;
using AssetStudio.Security;
using AssetStudio.Storage;

namespace AssetStudio
{
    [Flags]
    public enum ArchiveFlags
    {
        CompressionTypeMask = 0x3f,
        BlocksAndDirectoryInfoCombined = 0x40,
        BlocksInfoAtTheEnd = 0x80,
        OldWebPluginCompatibility = 0x100,
        BlockInfoNeedPaddingAtStart = 0x200
    }

    [Flags]
    public enum StorageBlockFlags
    {
        CompressionTypeMask = 0x3f,
        Streamed = 0x40
    }

    public enum CompressionType
    {
        None,
        Lzma,
        Lz4,
        Lz4HC,
        Lzham
    }

    internal sealed class LegacyBundleEditLayout
    {
        internal string Signature { get; }
        internal uint Version { get; }
        internal string UnityVersion { get; }
        internal string UnityRevision { get; }
        internal bool HasHashAndCrc { get; }
        internal byte[] Hash { get; }
        internal uint Crc { get; }
        internal uint MinimumStreamedBytes { get; }
        internal uint HeaderSize { get; }
        internal byte[] HeaderPaddingBytes { get; }
        internal uint NumberOfLevelsToDownloadBeforeStreaming { get; }
        internal (uint CompressedSize, uint UncompressedSize)[] Levels { get; }
        internal bool HasCompleteFileSize { get; }
        internal uint CompleteFileSize { get; }
        internal bool HasFileInfoHeaderSize { get; }
        internal uint FileInfoHeaderSize { get; }
        internal long OriginalDirectoryTableEnd { get; private set; }
        internal (string Path, long Offset, long Size)[] OriginalEntries { get; private set; } = Array.Empty<(string, long, long)>();

        internal LegacyBundleEditLayout(
            string signature,
            uint version,
            string unityVersion,
            string unityRevision,
            bool hasHashAndCrc,
            byte[] hash,
            uint crc,
            uint minimumStreamedBytes,
            uint headerSize,
            byte[] headerPaddingBytes,
            uint numberOfLevelsToDownloadBeforeStreaming,
            (uint CompressedSize, uint UncompressedSize)[] levels,
            bool hasCompleteFileSize,
            uint completeFileSize,
            bool hasFileInfoHeaderSize,
            uint fileInfoHeaderSize)
        {
            Signature = signature;
            Version = version;
            UnityVersion = unityVersion;
            UnityRevision = unityRevision;
            HasHashAndCrc = hasHashAndCrc;
            Hash = hash;
            Crc = crc;
            MinimumStreamedBytes = minimumStreamedBytes;
            HeaderSize = headerSize;
            HeaderPaddingBytes = headerPaddingBytes;
            NumberOfLevelsToDownloadBeforeStreaming = numberOfLevelsToDownloadBeforeStreaming;
            Levels = levels;
            HasCompleteFileSize = hasCompleteFileSize;
            CompleteFileSize = completeFileSize;
            HasFileInfoHeaderSize = hasFileInfoHeaderSize;
            FileInfoHeaderSize = fileInfoHeaderSize;
        }

        internal void CaptureDirectoryInfo(long directoryTableEnd, BundleFile.Node[] nodes)
        {
            OriginalDirectoryTableEnd = directoryTableEnd;
            var entries = new (string Path, long Offset, long Size)[nodes.Length];
            for (int i = 0; i < nodes.Length; i++)
            {
                entries[i] = (nodes[i].path, nodes[i].offset, nodes[i].size);
            }
            OriginalEntries = entries;
        }
    }

    public class BundleFile : IDisposable
    {
        public static bool LowMemoryMode { get; set; } = true;
        public static long LowMemoryThreshold { get; set; } = 200L * 1024 * 1024;
        public static string TemporaryDirectory { get; set; } = "";
        public static string CacheDirectory { get; set; } = "";
        private static readonly System.Threading.AsyncLocal<string?> ambientCacheDirectoryOverride = new();
        internal static string? AmbientCacheDirectoryOverride
        {
            get => ambientCacheDirectoryOverride.Value;
            set => ambientCacheDirectoryOverride.Value = value;
        }

        internal readonly struct CacheDirectoryScope : IDisposable
        {
            private readonly string? previous;

            internal CacheDirectoryScope(string? cacheDirectory)
            {
                previous = ambientCacheDirectoryOverride.Value;
                ambientCacheDirectoryOverride.Value = cacheDirectory;
            }

            public void Dispose()
            {
                ambientCacheDirectoryOverride.Value = previous;
            }
        }

        internal static CacheDirectoryScope PushCacheDirectoryScope(string? cacheDirectory) => new(cacheDirectory);
        internal static int MaxPooledLazyFileHandles
        {
            get => PooledFileHandleStream.MaxOpenHandles;
            set => PooledFileHandleStream.MaxOpenHandles = value;
        }
        internal static int ActivePooledFileHandleCount => PooledFileHandleStream.OpenHandleCount;
        private static readonly System.Threading.AsyncLocal<Func<string, long?>?> availableDiskSpaceOverride = new();
        internal static Func<string, long?>? AvailableDiskSpaceOverride
        {
            get => availableDiskSpaceOverride.Value;
            set => availableDiskSpaceOverride.Value = value;
        }
        public const int MaxUncompressedBlocksInfoSize = 128 * 1024 * 1024; // 128 MiB safety cap
        public const int MinParallelBlockCount = 4;
        private const int PersistentCacheSampleBytes = 1024 * 1024;
        private const long PersistentCacheFullSignatureThreshold = 8L * 1024 * 1024;
        private const ulong PersistentCacheHashSeed = 0x9E3779B97F4A7C15UL;

        public class Header
        {
            public string signature = "";
            public uint version;
            public string unityVersion = "";
            public string unityRevision = "";
            public long size;
            public uint compressedBlocksInfoSize;
            public uint uncompressedBlocksInfoSize;
            public ArchiveFlags flags;
        }

        public class StorageBlock
        {
            public uint compressedSize;
            public uint uncompressedSize;
            public StorageBlockFlags flags;
            internal long? compressedOffset;
        }

        internal static int StorageBlockEntrySize(uint version) => version switch
        {
            <= 8 => 10,
            9 => 18,
            _ => throw new NotSupportedException($"Unsupported UnityFS version {version}.")
        };

        public class Node
        {
            public long offset;
            public long size;
            public uint flags;
            public string path = "";
        }

        public Header m_Header = new Header();
        private StorageBlock[] m_BlocksInfo = Array.Empty<StorageBlock>();
        private Node[] m_DirectoryInfo = Array.Empty<Node>();
        internal IReadOnlyList<Node> DirectoryNodes => m_DirectoryInfo;
        internal byte[] UncompressedDataHash { get; private set; } = Array.Empty<byte>();
        internal IReadOnlyList<StorageBlock> StorageBlocks => m_BlocksInfo;
        internal UnityFsEditLayout? EditLayout { get; }
        internal LegacyBundleEditLayout? LegacyEditLayout { get; private set; }
        public bool IsLegacyWebOrRawBundle => m_Header.signature is "UnityWeb" or "UnityRaw" && m_Header.version != 6;
        public bool IsLegacyWebOrRawV6Bundle => m_Header.signature is "UnityWeb" or "UnityRaw" or "TuanjieWeb" && m_Header.version == 6;
        private readonly bool allowParallelDecompression;
        private readonly long? lowMemoryThresholdOverride;
        private readonly AssetReaderLimits readerLimits;
        private readonly bool hasExplicitLimits;
        private readonly MemoryBudgetTracker? memoryBudget;
        private readonly IBlockTransform? blockTransform;
        private readonly IBlockCompressionProvider? blockCodecOverride;
        private readonly bool encryptUncompressedBlocks;
        private readonly string? instanceCacheDirectory;

        public StreamFile[] fileList = Array.Empty<StreamFile>();
        public Stream? BlocksStream { get; set; }
        public bool LoadedFromDecompressionCache { get; private set; }
        public string? CachedBlocksPath { get; private set; }
        public bool UsedParallelDecompression { get; private set; }
        public bool UsedPartialDecompression { get; private set; }
        public bool UsedLazyBlockDecompression { get; private set; }
        public bool IsObfuscatedContainer { get; private set; }
        public string? ObfuscatedProfileId { get; private set; }
        public int DecompressedBlockCount { get; private set; }
        internal long TotalUncompressedBytes { get; private set; }
        internal long PayloadDataStart { get; private set; }
        internal bool IsBlocksInfoZstd { get; private set; }
        internal bool HasZstdStorageBlocks { get; private set; }
        internal bool HasUnsupportedStorageBlocks { get; private set; }
        internal int? DetectedZstdCodecId { get; private set; }
        internal long LegacyCompleteFileSize { get; private set; }
        public EngineVariant EngineVariant { get; private set; } = EngineVariant.Unknown;

        internal long GetDeclaredContainerByteLength()
        {
            if (m_Header.signature is "UnityFS" or "UnityArchive" || m_Header.version == 6)
            {
                return m_Header.size;
            }

            if (LegacyCompleteFileSize > 0)
            {
                return LegacyCompleteFileSize;
            }

            if (m_BlocksInfo != null && m_BlocksInfo.Length > 0)
            {
                return m_Header.size + m_BlocksInfo[0].compressedSize;
            }

            return m_Header.size;
        }
        public bool IsTuanjie => EngineVariant == EngineVariant.Tuanjie;

        public BundleFile(FileReader reader)
            : this(reader, null, allowParallelDecompression: true, lowMemoryThresholdOverride: null, serializedFilesOnly: false, lazyBlockDecompression: false, editSizeLimit: null, limits: null)
        {
        }

        public BundleFile(FileReader reader, AssetReaderLimits? limits)
            : this(reader, null, allowParallelDecompression: true, lowMemoryThresholdOverride: null, serializedFilesOnly: false, lazyBlockDecompression: false, editSizeLimit: null, limits: limits)
        {
        }

        public BundleFile(FileReader reader, DecompressedBundleCache? decompressionCache)
            : this(reader, decompressionCache, allowParallelDecompression: true, lowMemoryThresholdOverride: null, serializedFilesOnly: false, lazyBlockDecompression: false, editSizeLimit: null, limits: null)
        {
        }

        public BundleFile(
            FileReader reader,
            DecompressedBundleCache? decompressionCache,
            bool allowParallelDecompression,
            long? lowMemoryThresholdOverride = null,
            bool serializedFilesOnly = false,
            bool lazyBlockDecompression = false)
            : this(reader, decompressionCache, allowParallelDecompression, lowMemoryThresholdOverride, serializedFilesOnly, lazyBlockDecompression, editSizeLimit: null, limits: null)
        {
        }

        public BundleFile(
            FileReader reader,
            DecompressedBundleCache? decompressionCache,
            bool allowParallelDecompression,
            long? lowMemoryThresholdOverride,
            bool serializedFilesOnly,
            bool lazyBlockDecompression,
            AssetReaderLimits? limits)
            : this(reader, decompressionCache, allowParallelDecompression, lowMemoryThresholdOverride, serializedFilesOnly, lazyBlockDecompression, editSizeLimit: null, limits: limits, memoryBudget: null)
        {
        }

        public BundleFile(
            FileReader reader,
            DecompressedBundleCache? decompressionCache,
            bool allowParallelDecompression,
            long? lowMemoryThresholdOverride,
            bool serializedFilesOnly,
            bool lazyBlockDecompression,
            AssetReaderLimits? limits,
            MemoryBudgetTracker? memoryBudget)
            : this(reader, decompressionCache, allowParallelDecompression, lowMemoryThresholdOverride, serializedFilesOnly, lazyBlockDecompression, limits, memoryBudget, readLargeBundlesInPlace: false)
        {
        }

        public BundleFile(
            FileReader reader,
            DecompressedBundleCache? decompressionCache,
            bool allowParallelDecompression,
            long? lowMemoryThresholdOverride,
            bool serializedFilesOnly,
            bool lazyBlockDecompression,
            AssetReaderLimits? limits,
            MemoryBudgetTracker? memoryBudget,
            bool readLargeBundlesInPlace)
            : this(reader, decompressionCache, allowParallelDecompression, lowMemoryThresholdOverride, serializedFilesOnly, lazyBlockDecompression, editSizeLimit: null, limits: limits, memoryBudget: memoryBudget, readLargeBundlesInPlace: readLargeBundlesInPlace)
        {
        }

        internal BundleFile(
            FileReader reader,
            DecompressedBundleCache? decompressionCache,
            bool allowParallelDecompression,
            long? lowMemoryThresholdOverride,
            bool serializedFilesOnly,
            bool lazyBlockDecompression,
            AssetReaderLimits? limits,
            MemoryBudgetTracker? memoryBudget,
            bool readLargeBundlesInPlace,
            string? cacheDirectoryOverride)
            : this(reader, decompressionCache, allowParallelDecompression, lowMemoryThresholdOverride, serializedFilesOnly, lazyBlockDecompression, editSizeLimit: null, limits: limits, memoryBudget: memoryBudget, readLargeBundlesInPlace: readLargeBundlesInPlace, cacheDirectoryOverride: cacheDirectoryOverride)
        {
        }

        internal BundleFile(FileReader reader, int editSizeLimit)
            : this(reader, null, false, long.MaxValue, false, false, editSizeLimit, limits: null, memoryBudget: null)
        {
        }

        internal static BundleFile OpenForStreamingEdit(FileReader reader, AssetReaderLimits limits) =>
            new(reader, null, false, 0L, false, true, null, limits, streamingEdit: true);

        internal static BundleFile OpenForMetadataProbe(
            FileReader reader,
            AssetReaderLimits? limits = null,
            bool validateEditLayout = true) =>
            new(reader, null, false, 0L, false, false, null, limits, metadataOnly: true, validateEditLayout: validateEditLayout);

        internal static bool TryProbeBundleMetadata(
            string path,
            [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out BundleFile? bundle,
            out string? error,
            AssetReaderLimits? limits = null,
            bool validateEditLayout = true)
        {
            bundle = null;
            error = null;
            if (string.IsNullOrWhiteSpace(path))
            {
                error = "Bundle path is empty.";
                return false;
            }

            try
            {
                string fullPath = Path.GetFullPath(path);
                using var fs = new FileStream(fullPath, StorageVolumeProfiler.CreateReadFileStreamOptions(fullPath, FileAccessPattern.Sequential));
                using var reader = FileReader.OpenPlain(fullPath, fs);
                if (reader.FileType != FileType.BundleFile)
                {
                    error = $"File '{Path.GetFileName(fullPath)}' is not a Unity bundle.";
                    return false;
                }

                bundle = OpenForMetadataProbe(reader, limits, validateEditLayout);
                return true;
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or NotSupportedException or UnauthorizedAccessException or OverflowException)
            {
                error = ex.Message;
                return false;
            }
        }

        internal static bool TryProbeUnityFsMetadata(
            string path,
            [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out BundleFile? bundle,
            out string? error,
            AssetReaderLimits? limits = null,
            bool validateEditLayout = true) =>
            TryProbeBundleMetadata(path, out bundle, out error, limits, validateEditLayout);

        private BundleFile(FileReader reader, DecompressedBundleCache? decompressionCache,
            bool allowParallelDecompression, long? lowMemoryThresholdOverride, bool serializedFilesOnly, bool lazyBlockDecompression, int? editSizeLimit, AssetReaderLimits? limits, MemoryBudgetTracker? memoryBudget = null, bool readLargeBundlesInPlace = false,
            bool streamingEdit = false, bool metadataOnly = false, bool validateEditLayout = false, string? cacheDirectoryOverride = null)
        {
            bool editing = streamingEdit || editSizeLimit.HasValue || (metadataOnly && validateEditLayout);
            this.allowParallelDecompression = allowParallelDecompression;
            this.lowMemoryThresholdOverride = lowMemoryThresholdOverride;
            this.hasExplicitLimits = limits != null && !ReferenceEquals(limits, AssetReaderLimits.Default);
            this.readerLimits = limits ?? AssetReaderLimits.Default;
            this.memoryBudget = memoryBudget;
            this.instanceCacheDirectory = !string.IsNullOrEmpty(cacheDirectoryOverride)
                ? cacheDirectoryOverride
                : ambientCacheDirectoryOverride.Value;
            if (ObfuscatedBundleReader.TryReadMetadata(reader, this.readerLimits, this.memoryBudget, out var obfuscatedMeta))
            {
                if (editing)
                {
                    throw new NotSupportedException("Editing obfuscated bundle containers is not supported.");
                }

                IsObfuscatedContainer = true;
                ObfuscatedProfileId = obfuscatedMeta.Profile.Id;
                m_Header = obfuscatedMeta.Header;
                m_BlocksInfo = obfuscatedMeta.BlocksInfo;
                m_DirectoryInfo = obfuscatedMeta.DirectoryInfo;
                blockTransform = obfuscatedMeta.BlockTransform;
                blockCodecOverride = obfuscatedMeta.BlockCodecOverride;
                encryptUncompressedBlocks = obfuscatedMeta.Profile.EncryptUncompressedBlocks;
                EngineVariant = TuanjieDetector.DetectVariant(m_Header.unityRevision);
                LoadUnityFsPayload(reader, decompressionCache, serializedFilesOnly, lazyBlockDecompression, readLargeBundlesInPlace);
                return;
            }

            m_Header = new Header();
            m_Header.signature = reader.ReadStringToNull();
            if (m_Header.signature == "UnityArchive")
            {
                long archiveStart = reader.Position - 13;
                uint firstU32 = reader.ReadUInt32();
                long availableLength = reader.BaseStream.CanSeek ? reader.BaseStream.Length - archiveStart : -1;

                if (IsUnityArchiveV6PlusLayout(reader.BaseStream, archiveStart, availableLength, firstU32))
                {
                    m_Header.version = firstU32;
                    m_Header.unityVersion = reader.ReadStringToNull();
                    m_Header.unityRevision = reader.ReadStringToNull();
                    EngineVariant = TuanjieDetector.DetectVariant(m_Header.unityRevision);
                    if (editing)
                    {
                        throw new NotSupportedException($"Editing is not supported for {m_Header.signature} v{m_Header.version}.");
                    }
                    ReadHeader(reader);
                    ReadBlocksInfoAndDirectory(reader);
                    PayloadDataStart = reader.Position;
                    if (metadataOnly)
                    {
                        ValidateBundleDecompressionLimits(reader, allowDeferredTotalLimit: true);
                        ProbeStorageBlockCodecs(reader);
                        return;
                    }
                    LoadUnityFsPayload(reader, decompressionCache, serializedFilesOnly, lazyBlockDecompression, readLargeBundlesInPlace);
                    return;
                }

                if (TryResolveUnityArchiveV5HeaderOffset(reader, archiveStart, availableLength, firstU32, out long headerOffset))
                {
                    if (editing)
                    {
                        m_Header.version = 5;
                        throw new NotSupportedException($"Editing is not supported for {m_Header.signature} v{m_Header.version}.");
                    }
                    ReadUnityArchiveV5HeaderAndTables(reader, archiveStart, headerOffset);
                    EngineVariant = TuanjieDetector.DetectVariant(m_Header.unityRevision);
                    if (metadataOnly)
                    {
                        ValidateBundleDecompressionLimits(reader, allowDeferredTotalLimit: true);
                        ProbeStorageBlockCodecs(reader);
                        return;
                    }
                    LoadUnityFsPayload(reader, decompressionCache, serializedFilesOnly, lazyBlockDecompression, readLargeBundlesInPlace);
                    return;
                }

                throw new NotSupportedException($"UnityArchive format version {firstU32} is not supported.");
            }
            m_Header.version = reader.ReadUInt32();
            m_Header.unityVersion = reader.ReadStringToNull();
            m_Header.unityRevision = reader.ReadStringToNull();
            EngineVariant = TuanjieDetector.DetectVariant(m_Header.unityRevision);
            bool isUnityFs = m_Header.signature == "UnityFS";
            bool isLegacyWebOrRawV6 = m_Header.signature is "UnityWeb" or "UnityRaw" or "TuanjieWeb" && m_Header.version == 6;
            bool isLegacyWebOrRaw = m_Header.signature is "UnityWeb" or "UnityRaw" && m_Header.version != 6;
            if (metadataOnly && !isUnityFs && !isLegacyWebOrRawV6 && !isLegacyWebOrRaw)
                throw new NotSupportedException($"Metadata probe is not supported for {m_Header.signature} v{m_Header.version}.");
            if (editing)
            {
                bool supportedForEdit =
                    (isUnityFs && EditFormatCapabilities.SupportsUnityFS(m_Header.version))
                    || (isLegacyWebOrRawV6 && EditFormatCapabilities.SupportsUnityWebOrRaw(m_Header.version))
                    || (isLegacyWebOrRaw && EditFormatCapabilities.SupportsUnityWebOrRaw(m_Header.version));
                if (!supportedForEdit)
                    throw new NotSupportedException($"Editing is not supported for {m_Header.signature} v{m_Header.version}.");
            }
            switch (m_Header.signature)
            {
                case "UnityWeb":
                case "TuanjieWeb":
                case "UnityRaw":
                    {
                        if (m_Header.version == 6)
                        {
                            goto case "UnityFS";
                        }
                        ReadHeaderAndBlocksInfo(reader, captureEditLayout: editing || metadataOnly);
                        PayloadDataStart = m_Header.size;
                        if (metadataOnly)
                        {
                            ValidateBundleDecompressionLimits(reader, allowDeferredTotalLimit: true);
                            if (validateEditLayout)
                            {
                                ValidateLegacyEditContainerBounds(reader);
                            }
                            break;
                        }
                        if (streamingEdit)
                        {
                            ValidateBundleDecompressionLimits(reader, allowDeferredTotalLimit: false);
                            ValidateLegacyEditContainerBounds(reader);
                            LoadLegacyBundleForStreamingEdit(reader);
                            break;
                        }
                        if (editSizeLimit.HasValue)
                        {
                            ValidateBundleDecompressionLimits(reader, allowDeferredTotalLimit: false);
                            ValidateLegacyEditContainerBounds(reader);
                            long size = SumUncompressedSizes();
                            if (size > editSizeLimit.Value)
                            {
                                throw new NotSupportedException("Decompressed bundle exceeds the requested editing size limit.");
                            }
                            var data = new MemoryStream((int)Math.Min(size, 1L << 20));
                            try
                            {
                                ReadBlocksAndDirectory(reader, data);
                                ReadFiles(data, reader.FullPath);
                                BlocksStream = data;
                            }
                            catch
                            {
                                data.Dispose();
                                throw;
                            }
                            break;
                        }
                        ValidateBundleDecompressionLimits(reader, allowDeferredTotalLimit: false);
                        if (TryLoadLegacyUnityRawZeroCopy(reader))
                        {
                            break;
                        }
                        if (decompressionCache != null
                            && HasCompressedBlocks()
                            && !string.IsNullOrEmpty(reader.FullPath)
                            && File.Exists(reader.FullPath))
                        {
                            var uncompressedSizeSum = SumUncompressedSizes();
                            var cacheEntry = decompressionCache.GetOrExtractBlocks(
                                reader.FullPath,
                                uncompressedSizeSum,
                                tempStream =>
                                {
                                    EnsureFreeDiskSpaceFor(tempStream, uncompressedSizeSum, reader.FullPath);
                                    ReadBlocksAndDirectory(reader, tempStream);
                                },
                                decryptionFingerprint: reader.DecryptionFingerprint);
                            if (cacheEntry.FromCache)
                            {
                                using var cachedStream = new FileStream(
                                    cacheEntry.BlocksFilePath,
                                    FileMode.Open,
                                    FileAccess.Read,
                                    FileShare.ReadWrite | FileShare.Delete);
                                ReadDirectoryInfoOnly(cachedStream);
                            }
                            LoadedFromDecompressionCache = cacheEntry.FromCache;
                            CachedBlocksPath = cacheEntry.BlocksFilePath;
                            ReadFilesFromDiskPath(cacheEntry.BlocksFilePath, cacheEntry.UncompressedSize);
                            break;
                        }
                        var blocksStream = CreateBlocksStream(reader, out var isCached, out var tempCachePath, out var targetCachePath);
                        try
                        {
                            if (!isCached)
                            {
                                ReadBlocksAndDirectory(reader, blocksStream);
                                if (!string.IsNullOrEmpty(targetCachePath) && !string.IsNullOrEmpty(tempCachePath))
                                {
                                    blocksStream.Flush();
                                    blocksStream.Dispose();

                                    bool useExisting = false;
                                    try
                                    {
                                        if (File.Exists(targetCachePath))
                                        {
                                            useExisting = true;
                                        }
                                        else
                                        {
                                            File.Move(tempCachePath, targetCachePath);
                                        }
                                    }
                                    catch (IOException)
                                    {
                                        if (File.Exists(targetCachePath))
                                        {
                                            useExisting = true;
                                        }
                                        else
                                        {
                                            throw;
                                        }
                                    }

                                    if (useExisting)
                                    {
                                        try
                                        {
                                            File.Delete(tempCachePath);
                                        }
                                        catch
                                        {
                                            // Ignore failure to delete temp file
                                        }
                                    }

                                    blocksStream = new FileStream(targetCachePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                                }
                            }
                            else
                            {
                                ReadDirectoryInfoOnly(blocksStream);
                            }
                            ReadFiles(blocksStream, reader.FullPath);
                        }
                        catch
                        {
                            blocksStream.Dispose();
                            if (!isCached && !string.IsNullOrEmpty(tempCachePath))
                            {
                                try
                                {
                                    if (File.Exists(tempCachePath))
                                    {
                                        File.Delete(tempCachePath);
                                    }
                                }
                                catch
                                {
                                    // Ignore cleanup errors
                                }
                            }
                            throw;
                        }
                        if (blocksStream is MemoryStream)
                        {
                            blocksStream.Dispose();
                        }
                        else
                        {
                            BlocksStream = blocksStream;
                        }
                        break;
                    }
                case "UnityFS":
                    {
                        long sizeFieldPosition = reader.Position;
                        ReadHeader(reader);
                        if (editing)
                            EditLayout = new UnityFsEditLayout(reader.BaseStream, m_Header, sizeFieldPosition, editSizeLimit);
                        ReadBlocksInfoAndDirectory(reader);
                        PayloadDataStart = reader.Position;
                        EditLayout?.ValidateBlocks(m_BlocksInfo, reader.Position, editSizeLimit);
                        if (metadataOnly)
                        {
                            ValidateBundleDecompressionLimits(reader, allowDeferredTotalLimit: true);
                            ProbeStorageBlockCodecs(reader);
                            break;
                        }
                        if (editSizeLimit.HasValue)
                        {
                            ValidateBundleDecompressionLimits(reader, allowDeferredTotalLimit: false);
                            long size = SumUncompressedSizes();
                            if (size > editSizeLimit.Value)
                                throw new NotSupportedException("Decompressed bundle exceeds the requested editing size limit.");
                            var data = new MemoryStream((int)size);
                            try
                            {
                                ReadBlocks(reader, data);
                                if (data.Length != size) throw new InvalidDataException("UnityFS payload length mismatch.");
                                ReadFiles(data, reader.FullPath);
                                BlocksStream = data;
                            }
                            catch { data.Dispose(); throw; }
                            break;
                        }
                        LoadUnityFsPayload(reader, decompressionCache, serializedFilesOnly, lazyBlockDecompression, readLargeBundlesInPlace);
                        break;
                    }
                default:
                    throw new NotSupportedException($"Unsupported bundle signature '{m_Header.signature}'.");
            }
        }

        private void LoadUnityFsPayload(
            FileReader reader,
            DecompressedBundleCache? decompressionCache,
            bool serializedFilesOnly,
            bool lazyBlockDecompression,
            bool readLargeBundlesInPlace)
        {
            ValidateBundleDecompressionLimits(reader, allowDeferredTotalLimit: serializedFilesOnly || lazyBlockDecompression);
            if (serializedFilesOnly && TryReadSerializedNodesPartial(reader))
            {
                return;
            }
            if (lazyBlockDecompression && TryReadFilesLazyBlocks(reader, serializedFilesOnly, allowLazyLzmaBlocks: true))
            {
                return;
            }
            if (TotalUncompressedBytes > readerLimits.MaxBundleTotalDecompressedBytes)
            {
                throw AssetLimitViolation.Create(
                    AssetDiagnosticCode.DecompressLimitExceeded,
                    AssetOperationStage.Decompression,
                    $"Bundle total uncompressed size {TotalUncompressedBytes} exceeds configured limit of {readerLimits.MaxBundleTotalDecompressedBytes} bytes.",
                    reader.FullPath,
                    reader.BaseStream.CanSeek ? reader.Position : null);
            }
            ValidateBlocksBeforeFullDecompression(reader);
            if (readLargeBundlesInPlace && CanReadInPlace(reader) && TryReadFilesLazyBlocks(reader))
            {
                return;
            }
            if (decompressionCache != null
                && HasCompressedBlocks()
                && !string.IsNullOrEmpty(reader.FullPath)
                && File.Exists(reader.FullPath))
            {
                var uncompressedSizeSum = SumUncompressedSizes();
                var cachedNodes = BuildCachedNodes(m_DirectoryInfo);
                string? fingerprint = string.IsNullOrEmpty(ObfuscatedProfileId)
                    ? reader.DecryptionFingerprint
                    : $"{reader.DecryptionFingerprint}|obf:{ObfuscatedProfileId}";
                var cacheEntry = decompressionCache.GetOrExtractBlocks(
                    reader.FullPath,
                    uncompressedSizeSum,
                    tempStream =>
                    {
                        EnsureFreeDiskSpaceFor(tempStream, uncompressedSizeSum, reader.FullPath);
                        ReadBlocks(reader, tempStream);
                    },
                    cachedNodes,
                    decryptionFingerprint: fingerprint);
                LoadedFromDecompressionCache = cacheEntry.FromCache;
                CachedBlocksPath = cacheEntry.BlocksFilePath;
                ReadFilesFromDiskPath(cacheEntry.BlocksFilePath, cacheEntry.UncompressedSize);
                return;
            }
            var blocksStream = CreateBlocksStream(reader, out var isCached, out var tempCachePath, out var targetCachePath);
            try
            {
                if (!isCached)
                {
                    ReadBlocks(reader, blocksStream);
                    if (!string.IsNullOrEmpty(targetCachePath) && !string.IsNullOrEmpty(tempCachePath))
                    {
                        blocksStream.Flush();
                        blocksStream.Dispose();

                        bool useExisting = false;
                        try
                        {
                            if (File.Exists(targetCachePath))
                            {
                                useExisting = true;
                            }
                            else
                            {
                                File.Move(tempCachePath, targetCachePath);
                            }
                        }
                        catch (IOException)
                        {
                            if (File.Exists(targetCachePath))
                            {
                                useExisting = true;
                            }
                            else
                            {
                                throw;
                            }
                        }

                        if (useExisting)
                        {
                            try
                            {
                                File.Delete(tempCachePath);
                            }
                            catch
                            {
                                // Ignore failure to delete temp file
                            }
                        }

                        blocksStream = new FileStream(targetCachePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                    }
                }
                ReadFiles(blocksStream, reader.FullPath);
            }
            catch
            {
                blocksStream.Dispose();
                if (!isCached && !string.IsNullOrEmpty(tempCachePath))
                {
                    try
                    {
                        if (File.Exists(tempCachePath))
                        {
                            File.Delete(tempCachePath);
                        }
                    }
                    catch
                    {
                        // Ignore cleanup errors
                    }
                }
                throw;
            }
            if (blocksStream is MemoryStream)
            {
                blocksStream.Dispose();
            }
            else
            {
                BlocksStream = blocksStream;
            }
        }

        private bool HasBlockCodecOverride(int codecId, ReadOnlySpan<byte> compressedSample)
            => blockCodecOverride != null && blockCodecOverride.CanHandle(codecId, compressedSample);

        private void DecompressCompressedBlock(int codecId, CompressionType compressionType, ReadOnlySpan<byte> compressedSpan, Span<byte> destSpan)
        {
            if (blockCodecOverride != null && blockCodecOverride.CanHandle(codecId, compressedSpan))
            {
                int written = blockCodecOverride.Decompress(compressedSpan, destSpan, codecId);
                if (written != destSpan.Length)
                {
                    throw new IOException($"Block codec '{blockCodecOverride.Name}' decompression error: wrote {written} bytes, expected {destSpan.Length} bytes.");
                }
                return;
            }

            if (compressionType is CompressionType.Lz4 or CompressionType.Lz4HC)
            {
                int numWrite = LZ4Codec.Decode(compressedSpan, destSpan);
                if (numWrite != destSpan.Length)
                {
                    throw new IOException($"Lz4 decompression error, write {numWrite} bytes but expected {destSpan.Length} bytes");
                }
                return;
            }

            BlockCompressionRegistry.DecompressBlock(codecId, compressedSpan, destSpan);
        }

        private static long CheckedAdd(long a, long b, string context)
        {
            if ((b > 0 && a > long.MaxValue - b) || (b < 0 && a < long.MinValue - b))
            {
                throw new InvalidDataException($"Integer overflow while computing {context} ({a} + {b}).");
            }
            return a + b;
        }

        private static long CheckedSub(long a, long b, string context)
        {
            if ((b > 0 && a < long.MinValue + b) || (b < 0 && a > long.MaxValue + b))
            {
                throw new InvalidDataException($"Integer overflow while computing {context} ({a} - {b}).");
            }
            return a - b;
        }

        private static int CheckedToInt32(long value, string context)
        {
            if (value < int.MinValue || value > int.MaxValue)
            {
                throw new InvalidDataException($"Value {value} for {context} exceeds Int32 range.");
            }
            return (int)value;
        }

        private void DecompressCustomBlockToStream(int codecId, ReadOnlySpan<byte> compressedSpan, Stream blocksStream, uint uncompressedSize)
        {
            if (blockCodecOverride != null && blockCodecOverride.CanHandle(codecId, compressedSpan))
            {
                if (blockCodecOverride is IStreamingBlockCompressionProvider streamingProvider)
                {
                    streamingProvider.DecompressToStream(compressedSpan, blocksStream, uncompressedSize, codecId);
                    return;
                }

                int expected = CheckedToInt32(uncompressedSize, "decompressed block size");
                byte[] rented = BigArrayPool<byte>.Shared.Rent(Math.Max(1, expected));
                try
                {
                    int written = blockCodecOverride.Decompress(compressedSpan, rented.AsSpan(0, expected), codecId);
                    if (written != expected)
                    {
                        throw new IOException($"Block codec '{blockCodecOverride.Name}' decompression error: wrote {written} bytes, expected {expected} bytes.");
                    }
                    blocksStream.Write(rented, 0, expected);
                }
                finally
                {
                    BigArrayPool<byte>.Shared.Return(rented);
                }
                return;
            }

            BlockCompressionRegistry.DecompressBlockToStream(codecId, compressedSpan, blocksStream, uncompressedSize);
        }

        private bool HasCompressedBlocks()
        {
            if (m_Header.signature == "UnityWeb")
            {
                return true;
            }

            if (m_BlocksInfo == null)
            {
                return false;
            }

            for (int i = 0; i < m_BlocksInfo.Length; i++)
            {
                var compressionType = (CompressionType)(m_BlocksInfo[i].flags & StorageBlockFlags.CompressionTypeMask);
                if (compressionType != CompressionType.None)
                {
                    return true;
                }
            }

            return false;
        }

        private static CachedBundleNode[] BuildCachedNodes(Node[] directoryInfo)
        {
            var result = new CachedBundleNode[directoryInfo.Length];
            for (int i = 0; i < directoryInfo.Length; i++)
            {
                var node = directoryInfo[i];
                result[i] = new CachedBundleNode
                {
                    Path = node.path,
                    Offset = node.offset,
                    Size = node.size,
                    Flags = node.flags
                };
            }

            return result;
        }

        private void ReadFilesFromDiskPath(string cachedBlocksPath, long blocksLength)
        {
            fileList = DecompressedBundleCache.CreateStreamFiles(cachedBlocksPath, blocksLength, m_DirectoryInfo);
        }

        private void ReadHeaderAndBlocksInfo(EndianBinaryReader reader, bool captureEditLayout = false)
        {
            bool hasHashAndCrc = m_Header.version >= 4;
            byte[] hash = Array.Empty<byte>();
            uint crc = 0;
            if (hasHashAndCrc)
            {
                hash = reader.ReadBytes(16);
                if (hash.Length != 16)
                {
                    throw new EndOfStreamException("Unexpected end of legacy bundle header while reading v4 hash.");
                }
                crc = reader.ReadUInt32();
            }
            uint minimumStreamedBytes = reader.ReadUInt32();
            uint headerSize = reader.ReadUInt32();
            m_Header.size = headerSize;
            uint numberOfLevelsToDownloadBeforeStreaming = reader.ReadUInt32();
            int levelCount = reader.ReadInt32();
            if (levelCount < 0 || (long)levelCount * 8 > reader.BaseStream.Length - reader.Position)
            {
                throw new InvalidDataException($"Invalid bundle level count {levelCount}.");
            }
            var levels = captureEditLayout ? new (uint CompressedSize, uint UncompressedSize)[levelCount] : null;
            m_BlocksInfo = levelCount > 0 ? new StorageBlock[1] : Array.Empty<StorageBlock>();
            for (int i = 0; i < levelCount; i++)
            {
                var storageBlock = new StorageBlock()
                {
                    compressedSize = reader.ReadUInt32(),
                    uncompressedSize = reader.ReadUInt32(),
                };
                if (levels != null)
                {
                    levels[i] = (storageBlock.compressedSize, storageBlock.uncompressedSize);
                }
                if (i == levelCount - 1)
                {
                    m_BlocksInfo[0] = storageBlock;
                }
            }
            bool hasCompleteFileSize = m_Header.version >= 2;
            uint completeFileSize = 0;
            if (hasCompleteFileSize)
            {
                completeFileSize = reader.ReadUInt32();
            }
            bool hasFileInfoHeaderSize = m_Header.version >= 3;
            uint fileInfoHeaderSize = 0;
            if (hasFileInfoHeaderSize)
            {
                fileInfoHeaderSize = reader.ReadUInt32();
            }
            long headerFieldsEnd = reader.Position;
            if (m_Header.size < 0 || (reader.BaseStream.CanSeek && m_Header.size > reader.BaseStream.Length))
            {
                throw new InvalidDataException($"Invalid legacy bundle header size {m_Header.size}.");
            }
            if (captureEditLayout)
            {
                if (headerSize < headerFieldsEnd)
                {
                    throw new InvalidDataException($"Invalid legacy bundle header size {headerSize} (header fields end at {headerFieldsEnd}).");
                }
                byte[] headerPaddingBytes = Array.Empty<byte>();
                if (headerSize > headerFieldsEnd)
                {
                    int padLen = CheckedToInt32(CheckedSub(headerSize, headerFieldsEnd, "legacy header padding"), "legacy header padding");
                    headerPaddingBytes = reader.ReadBytes(padLen);
                    if (headerPaddingBytes.Length != padLen)
                    {
                        throw new EndOfStreamException("Unexpected end of legacy bundle header padding.");
                    }
                }
                LegacyEditLayout = new LegacyBundleEditLayout(
                    m_Header.signature,
                    m_Header.version,
                    m_Header.unityVersion,
                    m_Header.unityRevision,
                    hasHashAndCrc,
                    hasHashAndCrc ? hash : Array.Empty<byte>(),
                    crc,
                    minimumStreamedBytes,
                    headerSize,
                    headerPaddingBytes,
                    numberOfLevelsToDownloadBeforeStreaming,
                    levels!,
                    hasCompleteFileSize,
                    completeFileSize,
                    hasFileInfoHeaderSize,
                    fileInfoHeaderSize);
            }
            long computedLegacyEnd = m_BlocksInfo.Length > 0
                ? m_Header.size + m_BlocksInfo[0].compressedSize
                : m_Header.size;
            LegacyCompleteFileSize = hasCompleteFileSize && completeFileSize >= m_Header.size
                ? completeFileSize
                : computedLegacyEnd;
            reader.Position = m_Header.size;
        }

        private void ValidateLegacyEditContainerBounds(FileReader reader)
        {
            if (LegacyEditLayout == null)
            {
                throw new InvalidOperationException("Legacy bundle layout was not captured for editing.");
            }
            if (m_BlocksInfo.Length == 0)
            {
                throw new InvalidDataException($"Legacy {m_Header.signature} bundle has no storage levels.");
            }
            if (reader.BaseStream.CanSeek)
            {
                long expectedEnd = CheckedAdd(m_Header.size, m_BlocksInfo[0].compressedSize, "legacy bundle end offset");
                if (expectedEnd > reader.BaseStream.Length)
                {
                    throw new EndOfStreamException($"Legacy {m_Header.signature} bundle is truncated: expected {expectedEnd} bytes, stream length is {reader.BaseStream.Length}.");
                }
                if (expectedEnd != reader.BaseStream.Length)
                {
                    throw new NotSupportedException($"Legacy {m_Header.signature} bundle declared length {expectedEnd} does not match stream length {reader.BaseStream.Length} (multi-bundle or trailing data is not supported for editing).");
                }
            }
            if (m_Header.signature == "UnityRaw" && m_BlocksInfo[0].compressedSize != m_BlocksInfo[0].uncompressedSize)
            {
                throw new InvalidDataException($"Legacy UnityRaw block size mismatch (compressed {m_BlocksInfo[0].compressedSize}, uncompressed {m_BlocksInfo[0].uncompressedSize}).");
            }
        }

        private void LoadLegacyBundleForStreamingEdit(FileReader reader)
        {
            if (m_Header.signature == "UnityRaw")
            {
                long payloadSize = m_BlocksInfo[0].compressedSize;
                var rawStream = new SubStream(reader.BaseStream, m_Header.size, payloadSize, leaveOpen: true);
                try
                {
                    TotalUncompressedBytes = payloadSize;
                    ReadLegacyDirectoryInfo(rawStream, strictPaths: true);
                    var rawFiles = new StreamFile[m_DirectoryInfo.Length];
                    for (int i = 0; i < m_DirectoryInfo.Length; i++)
                    {
                        var node = m_DirectoryInfo[i];
                        if (node.offset < 0 || node.size < 0 || node.offset > payloadSize - node.size)
                        {
                            throw new InvalidDataException($"Invalid bundle node '{node.path}' range (offset {node.offset}, size {node.size}, stream length {payloadSize}).");
                        }
                        rawFiles[i] = new StreamFile
                        {
                            path = node.path,
                            fileName = Path.GetFileName(node.path.Replace('\\', '/')),
                            stream = new SubStream(rawStream, node.offset, node.size, syncRoot: rawStream.SyncRoot, leaveOpen: true)
                        };
                    }
                    fileList = rawFiles;
                    BlocksStream = rawStream;
                    UsedLazyBlockDecompression = true;
                }
                catch
                {
                    rawStream.Dispose();
                    throw;
                }
                return;
            }

            if (m_Header.signature == "UnityWeb")
            {
                long expectedUncompressed = m_BlocksInfo[0].uncompressedSize;
                var tempStream = CreateTemporaryStream(reader.FullPath, "legacy-blocks", expectedUncompressed);
                try
                {
                    reader.Position = m_Header.size;
                    long maxDecompressed = Math.Min(readerLimits.MaxBlockDecompressedBytes, readerLimits.MaxBundleTotalDecompressedBytes);
                    long decompressed = SevenZipHelper.StreamDecompressAlone(
                        reader.BaseStream,
                        tempStream,
                        m_BlocksInfo[0].compressedSize,
                        maxDecompressed,
                        expectedUncompressedSize: expectedUncompressed > 0 ? expectedUncompressed : -1);
                    tempStream.Flush();
                    TotalUncompressedBytes = decompressed;
                    ReadLegacyDirectoryInfo(tempStream, strictPaths: true);
                    ReadFiles(tempStream, reader.FullPath);
                    BlocksStream = tempStream;
                }
                catch
                {
                    tempStream.Dispose();
                    throw;
                }
                return;
            }

            throw new NotSupportedException($"Streaming edit is not supported for legacy bundle signature '{m_Header.signature}'.");
        }

        private void ReadLegacyDirectoryInfo(Stream blocksStream, bool strictPaths)
        {
            blocksStream.Position = 0;
            var blocksReader = new EndianBinaryReader(blocksStream);
            int nodesCount = blocksReader.ReadInt32();
            if (nodesCount < 0 || (long)nodesCount * 9 > blocksStream.Length - blocksStream.Position)
            {
                throw new InvalidDataException($"Invalid bundle directory node count {nodesCount}.");
            }
            m_DirectoryInfo = new Node[nodesCount];
            for (int i = 0; i < nodesCount; i++)
            {
                m_DirectoryInfo[i] = new Node
                {
                    path = strictPaths ? UnityFsEditLayout.ReadDirectoryPath(blocksReader) : blocksReader.ReadStringToNull(),
                    offset = blocksReader.ReadUInt32(),
                    size = blocksReader.ReadUInt32()
                };
            }
            LegacyEditLayout?.CaptureDirectoryInfo(blocksReader.Position, m_DirectoryInfo);
        }

        private string ResolveEffectiveCacheDirectory()
        {
            if (!string.IsNullOrEmpty(instanceCacheDirectory))
            {
                return instanceCacheDirectory!;
            }

            var ambient = ambientCacheDirectoryOverride.Value;
            if (!string.IsNullOrEmpty(ambient))
            {
                return ambient!;
            }

            return CacheDirectory;
        }

        private Stream CreateBlocksStream(FileReader reader, out bool isCached, out string? tempCachePath, out string? targetCachePath)
        {
            var path = reader.FullPath;
            isCached = false;
            tempCachePath = null;
            targetCachePath = null;
            var uncompressedSizeSum = SumUncompressedSizes();
            var effectiveCacheDir = ResolveEffectiveCacheDirectory();
            // Virtual paths (e.g. the second bundle stored inside one file) have no on-disk identity to key a cache entry on.
            if (!string.IsNullOrEmpty(effectiveCacheDir) && !string.IsNullOrEmpty(path) && File.Exists(path))
            {
                try
                {
                    var fileInfo = new FileInfo(path);
                    var sourceLength = fileInfo.Length;
                    var sourceLastWriteUtcTicks = fileInfo.LastWriteTimeUtc.Ticks;
                    var sourceSignature = ComputeSourceContentSignature(path, sourceLength);
                    var cachedFileName = CreatePersistentBlocksCacheFileName(path, sourceLength, sourceLastWriteUtcTicks, sourceSignature);
                    var cachedFilePath = Path.Combine(effectiveCacheDir, cachedFileName);

                    Directory.CreateDirectory(effectiveCacheDir);

                    if (File.Exists(cachedFilePath))
                    {
                        var cacheFileInfo = new FileInfo(cachedFilePath);
                        if (cacheFileInfo.Length == uncompressedSizeSum)
                        {
                            isCached = true;
                            return new FileStream(cachedFilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                        }
                        else
                        {
                            try
                            {
                                File.Delete(cachedFilePath);
                            }
                            catch
                            {
                                // Ignore if locked
                            }
                        }
                    }
                    else
                    {
                        var legacyFileName = CreateLegacyPersistentBlocksCacheFileName(path, sourceLength, sourceSignature);
                        var legacyFilePath = Path.Combine(effectiveCacheDir, legacyFileName);
                        if (File.Exists(legacyFilePath))
                        {
                            var legacyFileInfo = new FileInfo(legacyFilePath);
                            if (legacyFileInfo.Length == uncompressedSizeSum
                                && legacyFileInfo.LastWriteTimeUtc.Ticks >= sourceLastWriteUtcTicks)
                            {
                                var pathToOpen = legacyFilePath;
                                try
                                {
                                    File.Move(legacyFilePath, cachedFilePath, overwrite: true);
                                    pathToOpen = cachedFilePath;
                                }
                                catch
                                {
                                    // Open legacy cache in place when migration is blocked.
                                }

                                isCached = true;
                                return new FileStream(pathToOpen, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                            }
                        }
                    }

                    EnsureFreeDiskSpace(effectiveCacheDir, uncompressedSizeSum, path, suggestTemporaryDirectory: false);
                    targetCachePath = cachedFilePath;
                    tempCachePath = cachedFilePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
                    return new FileStream(tempCachePath, FileMode.Create, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete);
                }
                catch (Exception ex)
                {
                    Logger.Warning($"Failed to use persistent cache for {path}: {ex.Message}. Falling back to default stream.");
                }
            }

            Stream blocksStream;
            if (ShouldUseTemporaryStream(uncompressedSizeSum, lowMemoryThresholdOverride)
                || (memoryBudget != null
                    && (uncompressedSizeSum > memoryBudget.GetEffectiveCategoryCapBytes(MemoryBudgetCategory.Decompression)
                        || (memoryBudget.PreferDiskSpill
                            && !lowMemoryThresholdOverride.HasValue
                            && ((LowMemoryMode && uncompressedSizeSum > 0) || uncompressedSizeSum >= 1024 * 1024)))))
            {
                /*var memoryMappedFile = MemoryMappedFile.CreateNew(null, uncompressedSizeSum);
                assetsDataStream = memoryMappedFile.CreateViewStream();*/
                var tempDirectory = ResolveTemporaryDirectoryForAllocation(uncompressedSizeSum, path);
                blocksStream = CreateTemporaryStreamInDirectory(tempDirectory, path, "blocks");
            }
            else
            {
                long compressedSizeSum = SumCompressedSizes();
                long availableSource = reader.BaseStream.CanSeek
                    ? Math.Max(0L, reader.BaseStream.Length - reader.Position)
                    : compressedSizeSum;
                long effectiveCompressed = Math.Min(compressedSizeSum, availableSource);
                int initialCapacity;
                long exactPreallocCeiling = LowMemoryMode
                    ? (lowMemoryThresholdOverride ?? LowMemoryThreshold)
                    : Math.Min(readerLimits.MaxBundleTotalDecompressedBytes, LowMemoryThreshold);
                if (uncompressedSizeSum > 0
                    && uncompressedSizeSum <= int.MaxValue
                    && uncompressedSizeSum <= exactPreallocCeiling
                    && uncompressedSizeSum <= readerLimits.MaxBundleTotalDecompressedBytes
                    && effectiveCompressed > 0
                    && compressedSizeSum <= availableSource
                    && AreBlocksSafeForExactPreallocation(effectiveCompressed, uncompressedSizeSum))
                {
                    initialCapacity = (int)uncompressedSizeSum;
                }
                else
                {
                    const long MaxConservativeInitialCapacity = 256L * 1024L;
                    long boundedInitial = Math.Min(
                        Math.Max(Math.Min(effectiveCompressed, int.MaxValue / 4) * 4L, 64L * 1024L),
                        MaxConservativeInitialCapacity);
                    initialCapacity = (int)Math.Min(Math.Max(0L, uncompressedSizeSum), boundedInitial);
                }
                blocksStream = new MemoryStream(initialCapacity);
            }
            return blocksStream;
        }

        private long SumUncompressedSizes()
        {
            long sum = 0;
            var blocks = m_BlocksInfo;
            for (int i = 0; i < blocks.Length; i++)
            {
                checked { sum += blocks[i].uncompressedSize; }
            }
            return sum;
        }

        private long SumCompressedSizes()
        {
            long sum = 0;
            var blocks = m_BlocksInfo;
            for (int i = 0; i < blocks.Length; i++)
            {
                checked { sum += blocks[i].compressedSize; }
            }
            return sum;
        }

        private bool AreBlocksSafeForExactPreallocation(long effectiveCompressed, long uncompressedSizeSum)
        {
            if (m_BlocksInfo == null || m_BlocksInfo.Length == 0)
            {
                return false;
            }

            if (m_Header.signature is "UnityFS" or "UnityArchive")
            {
                for (int i = 0; i < m_BlocksInfo.Length; i++)
                {
                    var block = m_BlocksInfo[i];
                    var compressionType = (CompressionType)(block.flags & StorageBlockFlags.CompressionTypeMask);
                    if (compressionType == CompressionType.None)
                    {
                        if (block.uncompressedSize != block.compressedSize)
                        {
                            return false;
                        }
                    }
                    else if (compressionType == CompressionType.Lz4 || compressionType == CompressionType.Lz4HC)
                    {
                        if (block.uncompressedSize > readerLimits.MaxBlockDecompressedBytes)
                        {
                            return false;
                        }
                        if (block.uncompressedSize > 0 && block.compressedSize == 0)
                        {
                            return false;
                        }
                        if (block.uncompressedSize > (long)block.compressedSize * 256L + 64L)
                        {
                            return false;
                        }
                    }
                    else if (!SafePathGuard.TryValidateDecompressionBudget(
                        block.compressedSize,
                        block.uncompressedSize,
                        readerLimits.MaxBlockDecompressedBytes,
                        maxCompressionRatio: 256.0,
                        out _,
                        out _))
                    {
                        return false;
                    }
                }
            }
            else if (string.Equals(m_Header.signature, "UnityRaw", StringComparison.Ordinal))
            {
                for (int i = 0; i < m_BlocksInfo.Length; i++)
                {
                    if (m_BlocksInfo[i].uncompressedSize != m_BlocksInfo[i].compressedSize)
                    {
                        return false;
                    }
                }
            }
            else
            {
                for (int i = 0; i < m_BlocksInfo.Length; i++)
                {
                    var block = m_BlocksInfo[i];
                    if (!SafePathGuard.TryValidateDecompressionBudget(
                        block.compressedSize,
                        block.uncompressedSize,
                        readerLimits.MaxBlockDecompressedBytes,
                        maxCompressionRatio: 256.0,
                        out _,
                        out _))
                    {
                        return false;
                    }
                }
            }

            return SafePathGuard.TryValidateDecompressionBudget(
                effectiveCompressed,
                uncompressedSizeSum,
                readerLimits.MaxBundleTotalDecompressedBytes,
                maxCompressionRatio: 256.0,
                out _,
                out _);
        }

        private void ReadDirectoryInfoOnly(Stream blocksStream)
        {
            blocksStream.Position = 0;
            var blocksReader = new EndianBinaryReader(blocksStream);
            var nodesCount = blocksReader.ReadInt32();
            if (nodesCount < 0 || (long)nodesCount * 9 > blocksStream.Length - blocksStream.Position)
            {
                throw new InvalidDataException($"Invalid bundle directory node count {nodesCount}.");
            }
            m_DirectoryInfo = new Node[nodesCount];
            for (int i = 0; i < nodesCount; i++)
            {
                m_DirectoryInfo[i] = new Node
                {
                    path = LegacyEditLayout != null ? UnityFsEditLayout.ReadDirectoryPath(blocksReader) : blocksReader.ReadStringToNull(),
                    offset = blocksReader.ReadUInt32(),
                    size = blocksReader.ReadUInt32()
                };
            }
            LegacyEditLayout?.CaptureDirectoryInfo(blocksReader.Position, m_DirectoryInfo);
        }

        internal static bool ShouldUseTemporaryStream(long size, long? thresholdOverride = null)
        {
            long threshold = thresholdOverride ?? LowMemoryThreshold;
            return size >= int.MaxValue || ((LowMemoryMode || thresholdOverride.HasValue) && size >= threshold);
        }

        internal static FileStream CreateTemporaryStream(string sourcePath, string kind, long requiredBytes)
        {
            var tempDirectory = ResolveTemporaryDirectoryForAllocation(requiredBytes, sourcePath);
            return CreateTemporaryStreamInDirectory(tempDirectory, sourcePath, kind);
        }

        internal static FileStream CreateTemporaryStream(string sourcePath, string kind)
        {
            var tempDirectory = GetTemporaryDirectory();
            return CreateTemporaryStreamInDirectory(tempDirectory, sourcePath, kind);
        }

        private static FileStream CreateTemporaryStreamInDirectory(string tempDirectory, string sourcePath, string kind)
        {
            Directory.CreateDirectory(tempDirectory);
            var fileName = $"{SanitizeTempFilePart(ArchiveContainerReader.GetVirtualFileName(sourcePath))}.{SanitizeTempFilePart(kind)}.{Guid.NewGuid():N}.tmp";
            var tempPath = Path.Combine(tempDirectory, fileName);
            return new FileStream(
                tempPath,
                FileMode.CreateNew,
                FileAccess.ReadWrite,
                FileShare.ReadWrite | FileShare.Delete,
                1024 * 1024,
                FileOptions.DeleteOnClose);
        }

        private static string GetTemporaryDirectory()
        {
            string? preferredRoot = !string.IsNullOrWhiteSpace(TemporaryDirectory)
                ? TemporaryDirectory
                : null;
            using IDisposable? scopedProbe = AvailableDiskSpaceOverride is { } diskOverride
                ? TempStorageRouter.Default.BeginScopedFreeSpaceProbe(diskOverride)
                : null;
            return TempStorageRouter.Default.ResolveTempDirectory(
                requiredBytes: 0,
                preferredRoot: preferredRoot,
                requireFreeSpace: false);
        }

        private static string ResolveTemporaryDirectoryForAllocation(long requiredBytes, string? sourcePath)
        {
            string? preferredRoot = !string.IsNullOrWhiteSpace(TemporaryDirectory)
                ? TemporaryDirectory
                : null;
            using IDisposable? scopedProbe = AvailableDiskSpaceOverride is { } diskOverride
                ? TempStorageRouter.Default.BeginScopedFreeSpaceProbe(diskOverride)
                : null;
            try
            {
                return TempStorageRouter.Default.ResolveTempDirectory(
                    requiredBytes: requiredBytes,
                    preferredRoot: preferredRoot,
                    requireFreeSpace: requiredBytes > 0);
            }
            catch (IOException routerEx)
            {
                var fileName = string.IsNullOrEmpty(sourcePath) ? "bundle" : ArchiveContainerReader.GetVirtualFileName(sourcePath);
                string fallbackDir = preferredRoot
                    ?? Environment.GetEnvironmentVariable("ASSETSTUDIO_TEMP_DIR")
                    ?? Path.Combine(Path.GetTempPath(), "AssetStudio");
                long? available;
                try
                {
                    available = (AvailableDiskSpaceOverride ?? ProbeAvailableDiskSpace)(fallbackDir);
                }
                catch
                {
                    available = null;
                }

                string freeInfo = available is long freeBytes
                    ? $"only {FormatByteSize(freeBytes)} is free there"
                    : "no volume had sufficient space";
                var message = $"Not enough free disk space to decompress '{fileName}': it needs {FormatByteSize(requiredBytes)} in '{fallbackDir}', but {freeInfo}. Details: {routerEx.Message} Free up space on that drive or set the ASSETSTUDIO_TEMP_DIR / ASSETSTUDIO_TEMP_DIRS environment variables to folders on drives with more room.";
                throw AssetLimitViolation.CreateIOException(
                    AssetDiagnosticCode.DiskSpaceInsufficient,
                    AssetOperationStage.Decompression,
                    message,
                    sourcePath);
            }
        }

        private void ValidateBlocksBeforeFullDecompression(FileReader reader)
        {
            long initialRemaining = reader.BaseStream.CanSeek
                ? Math.Max(0L, reader.BaseStream.Length - reader.Position)
                : long.MaxValue;
            long remaining = initialRemaining;
            long expectedStreamLength = 0;
            foreach (var block in m_BlocksInfo)
            {
                if (TuanjieDetector.HasUnityCnBlockEncryptionFlag(block.flags))
                {
                    throw new NotSupportedException($"UnityFS storage block uses Tuanjie/UnityCN block encryption flag (0x{(uint)block.flags:X}) and requires a matching decryption key or adapter.");
                }
                var compressionType = (CompressionType)(block.flags & StorageBlockFlags.CompressionTypeMask);
                string truncatedMessage;
                switch (compressionType)
                {
                    case CompressionType.None:
                        checked { expectedStreamLength += block.compressedSize; }
                        truncatedMessage = $"Unexpected end of bundle stream while copying uncompressed block: {block.compressedSize} bytes requested, {remaining} bytes remaining.";
                        break;
                    case CompressionType.Lzma:
                        if (block.compressedSize < 5)
                        {
                            throw new InvalidDataException($"Invalid LZMA block sizes (compressed {block.compressedSize}, uncompressed {block.uncompressedSize}).");
                        }
                        checked { expectedStreamLength += block.uncompressedSize; }
                        truncatedMessage = $"Unexpected end of LZMA block stream: expected {block.compressedSize} bytes, only {remaining} bytes remain.";
                        break;
                    case CompressionType.Lz4:
                    case CompressionType.Lz4HC:
                        ValidateLz4BlockBounds(block.compressedSize, block.uncompressedSize);
                        checked { expectedStreamLength += block.uncompressedSize; }
                        truncatedMessage = $"Unexpected end of bundle stream: expected {block.compressedSize} bytes, only {remaining} bytes remain.";
                        break;
                    default:
                        if (block.compressedSize == 0 || block.compressedSize > int.MaxValue || block.uncompressedSize > int.MaxValue)
                        {
                            throw new IOException($"Unsupported compression type {compressionType}");
                        }
                        checked { expectedStreamLength += block.uncompressedSize; }
                        truncatedMessage = $"Unexpected end of bundle stream: expected {block.compressedSize} bytes, only {remaining} bytes remain.";
                        break;
                }
                if (block.compressedOffset is long compOff)
                {
                    if (compOff < 0 || compOff > initialRemaining || block.compressedSize > initialRemaining - compOff)
                    {
                        long available = compOff < 0 || compOff > initialRemaining ? 0L : initialRemaining - compOff;
                        throw new EndOfStreamException($"Unexpected end of bundle stream: expected {block.compressedSize} bytes at offset {compOff}, only {available} bytes remain.");
                    }
                }
                else
                {
                    if (block.compressedSize > remaining)
                    {
                        throw new EndOfStreamException(truncatedMessage);
                    }
                    remaining -= block.compressedSize;
                }
            }

            foreach (var node in m_DirectoryInfo)
            {
                if (node.offset < 0 || node.size < 0 || node.offset > expectedStreamLength - node.size)
                {
                    throw new InvalidDataException($"Invalid bundle node '{node.path}' range (offset {node.offset}, size {node.size}, stream length {expectedStreamLength}).");
                }
            }
        }

        private bool TryLoadLegacyUnityRawZeroCopy(FileReader reader)
        {
            if (!string.Equals(m_Header.signature, "UnityRaw", StringComparison.Ordinal)
                || !reader.BaseStream.CanSeek
                || m_BlocksInfo == null
                || m_BlocksInfo.Length != 1
                || m_BlocksInfo[0].compressedSize != m_BlocksInfo[0].uncompressedSize
                || !string.IsNullOrEmpty(ResolveEffectiveCacheDirectory()))
            {
                return false;
            }

            long payloadSize = m_BlocksInfo[0].compressedSize;
            if (payloadSize > readerLimits.MaxBlockDecompressedBytes)
            {
                throw AssetLimitViolation.Create(
                    AssetDiagnosticCode.DecompressLimitExceeded,
                    AssetOperationStage.Decompression,
                    $"Legacy bundle block size {payloadSize} exceeds configured limit of {readerLimits.MaxBlockDecompressedBytes} bytes.");
            }
            if (payloadSize > readerLimits.MaxBundleTotalDecompressedBytes)
            {
                throw AssetLimitViolation.Create(
                    AssetDiagnosticCode.DecompressLimitExceeded,
                    AssetOperationStage.Decompression,
                    $"Legacy bundle total size {payloadSize} exceeds configured limit of {readerLimits.MaxBundleTotalDecompressedBytes} bytes.");
            }
            if (m_Header.size < 0 || m_Header.size > reader.BaseStream.Length || payloadSize > reader.BaseStream.Length - m_Header.size)
            {
                long available = Math.Max(0L, reader.BaseStream.Length - Math.Max(0L, m_Header.size));
                throw new EndOfStreamException($"Unexpected end of bundle stream: expected {payloadSize} bytes, only {available} bytes remain.");
            }

            byte[]? sharedMemBuffer = null;
            long memBaseOffset = 0;
            Stream? ownedBacking = null;
            SharedFileHandle? sharedHandle = null;
            long backingBaseOffset = m_Header.size;
            bool releaseLocalHandle = false;

            if (reader.BaseStream is MemoryStream memStream && memStream.TryGetBuffer(out var seg) && seg.Array != null)
            {
                sharedMemBuffer = seg.Array;
                memBaseOffset = CheckedAdd(seg.Offset, m_Header.size, "legacy memory base offset");
            }
            else if (reader.BaseStream is FileStream fs && !string.IsNullOrEmpty(fs.Name))
            {
                ownedBacking = new PooledFileHandleStream(fs.Name, fs.Length);
                backingBaseOffset = m_Header.size;
            }
            else if (reader.BaseStream is SubStream ss && ss.SharedHandle != null)
            {
                if (!ss.SharedHandle.IsUnpooled && !string.IsNullOrEmpty(ss.FilePath))
                {
                    ownedBacking = new PooledFileHandleStream(ss.FilePath);
                    backingBaseOffset = CheckedAdd(ss.Offset, m_Header.size, "legacy backing base offset");
                }
                else
                {
                    sharedHandle = ss.SharedHandle.AddRef();
                    releaseLocalHandle = true;
                    backingBaseOffset = CheckedAdd(ss.Offset, m_Header.size, "legacy backing base offset");
                }
            }
            else if (TryCloneWithPooledFileHandle(reader.BaseStream, out var pooledClone))
            {
                ownedBacking = pooledClone;
                backingBaseOffset = m_Header.size;
            }
            else
            {
                return false;
            }

            try
            {
                reader.Position = m_Header.size;
                using (var dirSlice = new SubStream(reader.BaseStream, m_Header.size, payloadSize, leaveOpen: true))
                {
                    ReadLegacyDirectoryInfo(dirSlice, strictPaths: false);
                }

                for (int i = 0; i < m_DirectoryInfo.Length; i++)
                {
                    var node = m_DirectoryInfo[i];
                    if (node.offset < 0 || node.size < 0 || node.offset > payloadSize - node.size)
                    {
                        throw new InvalidDataException($"Invalid bundle node '{node.path}' range (offset {node.offset}, size {node.size}, stream length {payloadSize}).");
                    }
                }

                if (m_DirectoryInfo.Length == 0)
                {
                    fileList = Array.Empty<StreamFile>();
                    BlocksStream = null;
                    TotalUncompressedBytes = payloadSize;
                    UsedLazyBlockDecompression = true;
                    UsedPartialDecompression = true;
                    DecompressedBlockCount = 0;
                    return true;
                }

                var files = new StreamFile[m_DirectoryInfo.Length];
                try
                {
                    for (int i = 0; i < m_DirectoryInfo.Length; i++)
                    {
                        var node = m_DirectoryInfo[i];
                        Stream entryStream;
                        if (sharedMemBuffer != null)
                        {
                            if (node.offset > int.MaxValue
                                || node.size > int.MaxValue
                                || memBaseOffset + node.offset > sharedMemBuffer.Length - node.size)
                            {
                                throw new InvalidDataException($"Bundle node '{node.path}' exceeds in-memory buffer bounds.");
                            }
                            entryStream = new MemoryStream(
                                sharedMemBuffer,
                                CheckedToInt32(CheckedAdd(memBaseOffset, node.offset, "bundle node memory offset"), "bundle node memory offset"),
                                (int)node.size,
                                writable: false,
                                publiclyVisible: true);
                        }
                        else if (sharedHandle != null)
                        {
                            entryStream = new SubStream(sharedHandle, CheckedAdd(backingBaseOffset, node.offset, "bundle node offset"), node.size);
                        }
                        else
                        {
                            entryStream = new SubStream(
                                ownedBacking!,
                                CheckedAdd(backingBaseOffset, node.offset, "bundle node offset"),
                                node.size,
                                syncRoot: ownedBacking,
                                leaveOpen: true);
                        }

                        files[i] = new StreamFile
                        {
                            path = node.path,
                            fileName = Path.GetFileName(node.path.Replace('\\', '/')),
                            stream = entryStream
                        };
                    }
                }
                catch
                {
                    for (int i = 0; i < files.Length; i++)
                    {
                        files[i]?.stream?.Dispose();
                    }
                    throw;
                }

                fileList = files;
                BlocksStream = ownedBacking;
                ownedBacking = null;
                TotalUncompressedBytes = payloadSize;
                UsedLazyBlockDecompression = true;
                UsedPartialDecompression = true;
                DecompressedBlockCount = 0;
                return true;
            }
            finally
            {
                if (releaseLocalHandle && sharedHandle != null)
                {
                    sharedHandle.Release();
                }
                ownedBacking?.Dispose();
            }
        }

        private bool CanReadInPlace(FileReader reader)
        {
            bool pressureLazy = memoryBudget != null
                && !lowMemoryThresholdOverride.HasValue
                && (memoryBudget.PreferDiskSpill || memoryBudget.ParallelismScale < 1.0)
                && TotalUncompressedBytes >= 256 * 1024;
            if (!ShouldUseTemporaryStream(TotalUncompressedBytes, lowMemoryThresholdOverride) && !pressureLazy)
            {
                return false;
            }

            if (reader.BaseStream is not (FileStream { Name.Length: > 0 } or SubStream { SharedHandle: not null }))
            {
                return false;
            }

            long cachedBlockBudget = lowMemoryThresholdOverride ?? LowMemoryThreshold;
            foreach (var block in m_BlocksInfo)
            {
                var compressionType = (CompressionType)(block.flags & StorageBlockFlags.CompressionTypeMask);
                if (compressionType == CompressionType.None)
                {
                    continue;
                }
                if (compressionType == CompressionType.Lzma)
                {
                    return false;
                }
                if ((long)block.uncompressedSize * UnityFsBlockStream.DefaultMaxCachedBlocks > cachedBlockBudget)
                {
                    return false;
                }
            }

            return true;
        }

        private void ProbeStorageBlockCodecs(FileReader reader)
        {
            long baseOffset = PayloadDataStart;
            long streamLength = reader.BaseStream.CanSeek ? reader.BaseStream.Length : long.MaxValue;

            for (int i = 0; i < m_DirectoryInfo.Length; i++)
            {
                var node = m_DirectoryInfo[i];
                if (node.offset < 0 || node.size < 0 || node.offset > TotalUncompressedBytes - node.size)
                {
                    throw new InvalidDataException($"Invalid bundle node '{node.path}' range (offset {node.offset}, size {node.size}, stream length {TotalUncompressedBytes}).");
                }
            }

            long runningCompressed = 0;
            Span<byte> probe = stackalloc byte[4];
            for (int i = 0; i < m_BlocksInfo.Length; i++)
            {
                var block = m_BlocksInfo[i];
                long compOffset = block.compressedOffset ?? runningCompressed;
                runningCompressed = Math.Max(runningCompressed, CheckedAdd(compOffset, block.compressedSize, "compressed block end offset"));

                if (TuanjieDetector.HasUnityCnBlockEncryptionFlag(block.flags))
                {
                    HasUnsupportedStorageBlocks = true;
                    continue;
                }

                var compressionType = (CompressionType)(block.flags & StorageBlockFlags.CompressionTypeMask);
                if (compressionType is CompressionType.None or CompressionType.Lzma or CompressionType.Lz4 or CompressionType.Lz4HC)
                {
                    continue;
                }

                int codecId = (int)compressionType;
                if (block.compressedSize == 0 || !reader.BaseStream.CanSeek)
                {
                    HasUnsupportedStorageBlocks = true;
                    continue;
                }

                long fileOffset = CheckedAdd(baseOffset, compOffset, "storage block file offset");
                int probeLen = (int)Math.Min(4u, block.compressedSize);
                if (fileOffset < 0 || fileOffset > streamLength - probeLen)
                {
                    HasUnsupportedStorageBlocks = true;
                    continue;
                }

                reader.Position = fileOffset;
                int read = reader.BaseStream.ReadAtLeast(probe[..probeLen], probeLen, throwOnEndOfStream: false);
                if (read < probeLen)
                {
                    HasUnsupportedStorageBlocks = true;
                    continue;
                }

                var sample = probe[..read];
                if (ZstdBlockCompressionProvider.IsZstdFrame(sample))
                {
                    HasZstdStorageBlocks = true;
                    DetectedZstdCodecId ??= codecId;
                    continue;
                }

                if (!HasBlockCodecOverride(codecId, sample)
                    && (!BlockCompressionRegistry.TryResolve(codecId, sample, out var resolved) || !resolved.IsAvailable))
                {
                    HasUnsupportedStorageBlocks = true;
                }
            }

            if (reader.BaseStream.CanSeek)
            {
                reader.Position = baseOffset;
            }
        }

        private static void EnsureFreeDiskSpaceFor(Stream destination, long requiredBytes, string? sourcePath)
        {
            if (destination is FileStream fileStream)
            {
                var directory = Path.GetDirectoryName(fileStream.Name);
                if (!string.IsNullOrEmpty(directory))
                {
                    EnsureFreeDiskSpace(directory, requiredBytes, sourcePath, suggestTemporaryDirectory: false);
                }
            }
        }

        private static void EnsureFreeDiskSpace(string directory, long requiredBytes, string? sourcePath, bool suggestTemporaryDirectory)
        {
            if (requiredBytes <= 0 || string.IsNullOrEmpty(directory))
            {
                return;
            }

            long? available;
            try
            {
                available = (AvailableDiskSpaceOverride ?? ProbeAvailableDiskSpace)(directory);
            }
            catch
            {
                available = null;
            }

            if (available is long freeBytes && freeBytes < requiredBytes)
            {
                var fileName = string.IsNullOrEmpty(sourcePath) ? "bundle" : ArchiveContainerReader.GetVirtualFileName(sourcePath);
                var message = $"Not enough free disk space to decompress '{fileName}': it needs {FormatByteSize(requiredBytes)} in '{directory}', but only {FormatByteSize(freeBytes)} is free there.";
                if (suggestTemporaryDirectory)
                {
                    message += " Free up space on that drive or set the ASSETSTUDIO_TEMP_DIR environment variable to a folder on a drive with more room.";
                }
                throw AssetLimitViolation.CreateIOException(
                    AssetDiagnosticCode.DiskSpaceInsufficient,
                    AssetOperationStage.Decompression,
                    message,
                    sourcePath);
            }
        }

        private static long? ProbeAvailableDiskSpace(string directory)
        {
            var fullPath = Path.GetFullPath(directory);
            var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            DriveInfo? bestDrive = null;
            int bestRootLength = -1;
            foreach (var drive in DriveInfo.GetDrives())
            {
                string root;
                try
                {
                    root = drive.RootDirectory.FullName;
                }
                catch
                {
                    continue;
                }
                if (root.Length > bestRootLength && IsSameOrChildPath(fullPath, root, comparison))
                {
                    bestDrive = drive;
                    bestRootLength = root.Length;
                }
            }

            if (bestDrive == null)
            {
                return null;
            }

            try
            {
                return bestDrive.IsReady ? bestDrive.AvailableFreeSpace : null;
            }
            catch
            {
                return null;
            }
        }

        private static bool IsSameOrChildPath(string path, string root, StringComparison comparison)
        {
            if (!path.StartsWith(root, comparison))
            {
                return false;
            }
            if (path.Length == root.Length)
            {
                return true;
            }
            char lastRootChar = root[^1];
            if (lastRootChar == Path.DirectorySeparatorChar || lastRootChar == Path.AltDirectorySeparatorChar)
            {
                return true;
            }
            char next = path[root.Length];
            return next == Path.DirectorySeparatorChar || next == Path.AltDirectorySeparatorChar;
        }

        private static string FormatByteSize(long bytes)
        {
            const double GiB = 1024d * 1024 * 1024;
            const double MiB = 1024d * 1024;
            return bytes >= GiB
                ? (bytes / GiB).ToString("0.0", CultureInfo.InvariantCulture) + " GiB"
                : (bytes / MiB).ToString("0.0", CultureInfo.InvariantCulture) + " MiB";
        }

        private static string SanitizeTempFilePart(string value)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                return "bundle";
            }

            var invalidChars = Path.GetInvalidFileNameChars();
            var chars = value.ToCharArray();
            for (int i = 0; i < chars.Length; i++)
            {
                if (invalidChars.Contains(chars[i]))
                {
                    chars[i] = '_';
                }
            }
            return new string(chars);
        }

        private static string CreatePersistentBlocksCacheFileName(string path, long sourceLength, long sourceLastWriteUtcTicks)
        {
            var sourceSignature = ComputeSourceContentSignature(path, sourceLength);
            return CreatePersistentBlocksCacheFileName(path, sourceLength, sourceLastWriteUtcTicks, sourceSignature);
        }

        private static string CreatePersistentBlocksCacheFileName(string path, long sourceLength, long sourceLastWriteUtcTicks, string sourceSignature)
        {
            var keyHash = FastHash64.Combine(PersistentCacheHashSeed, (ulong)sourceLength);
            keyHash = FastHash64.Combine(keyHash, (ulong)sourceLastWriteUtcTicks);
            return $"{SanitizeTempFilePart(Path.GetFileName(path))}_{sourceLength}_{sourceLastWriteUtcTicks}_{sourceSignature}_{keyHash:x16}.blocks";
        }

        private static string CreateLegacyPersistentBlocksCacheFileName(string path, long sourceLength, string sourceSignature)
        {
            return $"{SanitizeTempFilePart(Path.GetFileName(path))}_{sourceLength}_{sourceSignature}.blocks";
        }

        public static string ComputeSourceContentSignature(string path, long sourceLength)
        {
            var hash = FastHash64.Combine(PersistentCacheHashSeed, (ulong)sourceLength);
            var buffer = ArrayPool<byte>.Shared.Rent(PersistentCacheSampleBytes);
            var ioProfile = StorageVolumeProfiler.GetProfileForPath(path);
            var fileOptions = sourceLength <= PersistentCacheFullSignatureThreshold
                ? ioProfile.PreferredSequentialOptions
                : ioProfile.PreferredRandomOptions;
            using var handle = File.OpenHandle(
                path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete,
                fileOptions);
            try
            {
                if (sourceLength <= PersistentCacheFullSignatureThreshold)
                {
                    hash = AddSample(hash, handle, buffer, 0, sourceLength);
                }
                else
                {
                    hash = AddSample(hash, handle, buffer, 0, PersistentCacheSampleBytes);
                    hash = AddSample(
                        hash,
                        handle,
                        buffer,
                        Math.Max(0, sourceLength - PersistentCacheSampleBytes),
                        PersistentCacheSampleBytes);
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }

            return "s1_" + hash.ToString("x16");
        }

        private static ulong AddSample(ulong hash, SafeFileHandle handle, byte[] buffer, long offset, long bytesToRead)
        {
            if (bytesToRead <= 0)
            {
                return hash;
            }

            var currentOffset = offset;
            var remaining = bytesToRead;
            hash = FastHash64.Combine(hash, (ulong)offset);
            while (remaining > 0)
            {
                var readSize = (int)Math.Min(buffer.Length, remaining);
                var bytesRead = RandomAccess.Read(handle, buffer.AsSpan(0, readSize), currentOffset);
                if (bytesRead <= 0)
                {
                    break;
                }

                hash = FastHash64.Hash(buffer.AsSpan(0, bytesRead), hash);
                currentOffset += bytesRead;
                remaining -= bytesRead;
            }

            return hash;
        }

        private static void ReadExact(EndianBinaryReader reader, byte[] buffer, int count)
        {
            int totalRead = 0;
            while (totalRead < count)
            {
                int read = reader.Read(buffer, totalRead, count - totalRead);
                if (read <= 0)
                {
                    throw new EndOfStreamException($"Unexpected end of bundle stream: expected {count} bytes, read {totalRead} bytes.");
                }
                totalRead += read;
            }
        }

        private void ReadBlocksAndDirectory(EndianBinaryReader reader, Stream blocksStream)
        {
            var isCompressed = m_Header.signature == "UnityWeb";
            long totalDecompressed = 0;
            foreach (var blockInfo in m_BlocksInfo)
            {
                if (blockInfo.compressedSize > int.MaxValue)
                {
                    throw new InvalidDataException($"Bundle block compressed size {blockInfo.compressedSize} exceeds maximum buffer size.");
                }
                var compressedSize = (int)blockInfo.compressedSize;
                if (reader.BaseStream.CanSeek && compressedSize > reader.BaseStream.Length - reader.Position)
                {
                    long available = Math.Max(0L, reader.BaseStream.Length - reader.Position);
                    throw new EndOfStreamException($"Unexpected end of bundle stream: expected {compressedSize} bytes, only {available} bytes remain.");
                }
                if (isCompressed)
                {
                    long remainingTotalAllowed = readerLimits.MaxBundleTotalDecompressedBytes - totalDecompressed;
                    if (remainingTotalAllowed < 0)
                    {
                        remainingTotalAllowed = 0;
                    }
                    long maxBlockAllowed = Math.Min(readerLimits.MaxBlockDecompressedBytes, remainingTotalAllowed);
                    long blockWritten = SevenZipHelper.StreamDecompressAlone(
                        reader.BaseStream,
                        blocksStream,
                        compressedSize,
                        maxBlockAllowed,
                        expectedUncompressedSize: -1);
                    totalDecompressed = CheckedAdd(totalDecompressed, blockWritten, "total legacy decompressed bytes");
                }
                else
                {
                    if (compressedSize > readerLimits.MaxBlockDecompressedBytes)
                    {
                        throw AssetLimitViolation.Create(
                            AssetDiagnosticCode.DecompressLimitExceeded,
                            AssetOperationStage.Decompression,
                            $"Legacy bundle block size {compressedSize} exceeds configured limit of {readerLimits.MaxBlockDecompressedBytes} bytes.");
                    }
                    totalDecompressed += compressedSize;
                    if (totalDecompressed > readerLimits.MaxBundleTotalDecompressedBytes)
                    {
                        throw AssetLimitViolation.Create(
                            AssetDiagnosticCode.DecompressLimitExceeded,
                            AssetOperationStage.Decompression,
                            $"Legacy bundle total size {totalDecompressed} exceeds configured limit of {readerLimits.MaxBundleTotalDecompressedBytes} bytes.");
                    }
                    var buffer = BigArrayPool<byte>.Shared.Rent(compressedSize);
                    try
                    {
                        ReadExact(reader, buffer, compressedSize);
                        blocksStream.Write(buffer, 0, compressedSize);
                    }
                    finally
                    {
                        BigArrayPool<byte>.Shared.Return(buffer);
                    }
                }
            }
            TotalUncompressedBytes = totalDecompressed;
            blocksStream.Position = 0;
            var blocksReader = new EndianBinaryReader(blocksStream);
            var nodesCount = blocksReader.ReadInt32();
            if (nodesCount < 0 || (long)nodesCount * 9 > blocksStream.Length - blocksStream.Position)
            {
                throw new InvalidDataException($"Invalid bundle directory node count {nodesCount}.");
            }
            m_DirectoryInfo = new Node[nodesCount];
            for (int i = 0; i < nodesCount; i++)
            {
                m_DirectoryInfo[i] = new Node
                {
                    path = LegacyEditLayout != null ? UnityFsEditLayout.ReadDirectoryPath(blocksReader) : blocksReader.ReadStringToNull(),
                    offset = blocksReader.ReadUInt32(),
                    size = blocksReader.ReadUInt32()
                };
            }
            LegacyEditLayout?.CaptureDirectoryInfo(blocksReader.Position, m_DirectoryInfo);
        }

        public void ReadFiles(Stream blocksStream, string path)
        {
            var streamLength = blocksStream.Length;
            foreach (var node in m_DirectoryInfo)
            {
                if (node.offset < 0 || node.size < 0 || node.offset > streamLength - node.size)
                {
                    throw new InvalidDataException($"Invalid bundle node '{node.path}' range (offset {node.offset}, size {node.size}, stream length {streamLength}).");
                }
            }

            fileList = new StreamFile[m_DirectoryInfo.Length];
            if (blocksStream is MemoryStream memStream)
            {
                byte[] sharedBuffer;
                try
                {
                    sharedBuffer = memStream.GetBuffer();
                }
                catch (UnauthorizedAccessException)
                {
                    sharedBuffer = memStream.ToArray();
                }

                for (int i = 0; i < m_DirectoryInfo.Length; i++)
                {
                    var node = m_DirectoryInfo[i];
                    if (node.offset > int.MaxValue || node.size > int.MaxValue || node.offset > sharedBuffer.Length - node.size)
                    {
                        throw new InvalidDataException($"Bundle node '{node.path}' exceeds in-memory buffer bounds.");
                    }
                    var file = new StreamFile();
                    fileList[i] = file;
                    file.path = node.path;
                    file.fileName = Path.GetFileName(node.path.Replace('\\', '/'));
                    
                    // Directly wrap the shared buffer! Zero memory copy, zero allocation!
                    file.stream = new MemoryStream(sharedBuffer, (int)node.offset, (int)node.size, writable: false, publiclyVisible: true);
                }
            }
            else if (blocksStream is FileStream fileStream)
            {
                var tempFilePath = fileStream.Name;
                using var sharedHandle = new SharedFileHandle(tempFilePath);
                for (int i = 0; i < m_DirectoryInfo.Length; i++)
                {
                    var node = m_DirectoryInfo[i];
                    var file = new StreamFile();
                    fileList[i] = file;
                    file.path = node.path;
                    file.fileName = Path.GetFileName(node.path.Replace('\\', '/'));

                    // Directly wrap in a SubStream sharing one ref-counted SafeFileHandle!
                    // Zero disk copy! Zero extra temp files! Zero duplicate OS handles!
                    file.stream = new SubStream(sharedHandle, node.offset, node.size);
                }
            }
            else
            {
                // Fallback for custom streams
                for (int i = 0; i < m_DirectoryInfo.Length; i++)
                {
                    var node = m_DirectoryInfo[i];
                    if (node.size > int.MaxValue)
                    {
                        throw new InvalidDataException($"Bundle node '{node.path}' size {node.size} exceeds MemoryStream limit.");
                    }
                    var file = new StreamFile();
                    fileList[i] = file;
                    file.path = node.path;
                    file.fileName = Path.GetFileName(node.path.Replace('\\', '/'));
                    file.stream = new MemoryStream((int)node.size);
                    
                    blocksStream.Position = node.offset;
                    blocksStream.CopyTo(file.stream, node.size);
                    file.stream.Position = 0;
                }
            }
        }

        internal static bool IsUnityArchiveV6PlusLayout(Stream stream, long archiveStart, long availableLength, uint firstU32)
        {
            if (firstU32 is < 6 or > 9)
            {
                return false;
            }

            if (!stream.CanSeek || availableLength < 0)
            {
                return true;
            }

            long candidateHigh = (long)firstU32 << 32;
            if (availableLength <= candidateHigh)
            {
                return true;
            }

            long savedPos = stream.Position;
            try
            {
                if (archiveStart < 0 || archiveStart > long.MaxValue - 17)
                {
                    return true;
                }
                long v6VersionOffset = archiveStart + 17;
                if (v6VersionOffset < 0 || v6VersionOffset > stream.Length - 4)
                {
                    return true;
                }

                stream.Position = v6VersionOffset;
                Span<byte> lowBytes = stackalloc byte[4];
                if (stream.ReadAtLeast(lowBytes, 4, throwOnEndOfStream: false) != 4)
                {
                    return true;
                }

                uint lowU32 = BinaryPrimitives.ReadUInt32BigEndian(lowBytes);
                long candidateHeaderOffset = candidateHigh | lowU32;
                bool looksLikeV6VersionString = HasPrintableNullTerminatedAscii(stream, v6VersionOffset, 64, out long afterFirstString)
                    && HasPrintableNullTerminatedAscii(stream, afterFirstString, 64, out _);
                bool pointsToV5Header = candidateHeaderOffset >= 21
                    && candidateHeaderOffset <= availableLength - 4
                    && candidateHeaderOffset <= long.MaxValue - archiveStart
                    && candidateHeaderOffset + 4 <= long.MaxValue - archiveStart
                    && PeekUInt32BE(stream, archiveStart + candidateHeaderOffset) == 5u
                    && HasPrintableNullTerminatedAscii(stream, archiveStart + candidateHeaderOffset + 4, 64, out long afterTarget)
                    && HasPrintableNullTerminatedAscii(stream, afterTarget, 64, out _);

                return !(pointsToV5Header && !looksLikeV6VersionString);
            }
            finally
            {
                stream.Position = savedPos;
            }
        }

        internal static bool TryResolveUnityArchiveV5HeaderOffset(
            EndianBinaryReader reader,
            long archiveStart,
            long availableLength,
            uint firstU32,
            out long headerOffset)
        {
            headerOffset = 0;
            if (firstU32 == 0)
            {
                uint lowU32 = reader.ReadUInt32();
                if (!reader.BaseStream.CanSeek)
                {
                    throw new NotSupportedException("UnityArchive v5 requires a seekable stream.");
                }

                headerOffset = lowU32;
                if (headerOffset < 21 || headerOffset > availableLength - 4)
                {
                    throw new InvalidDataException($"Invalid UnityArchive header offset {headerOffset}.");
                }

                return true;
            }

            if (reader.BaseStream.CanSeek && firstU32 <= int.MaxValue && availableLength > ((long)firstU32 << 32))
            {
                long savedPos = reader.Position;
                uint lowU32 = reader.ReadUInt32();
                long candidate = ((long)firstU32 << 32) | lowU32;
                if (candidate >= 21 && candidate <= availableLength - 4
                    && archiveStart >= 0 && candidate <= long.MaxValue - archiveStart
                    && PeekUInt32BE(reader.BaseStream, archiveStart + candidate) == 5u)
                {
                    reader.Position = savedPos + 4;
                    headerOffset = candidate;
                    return true;
                }

                reader.Position = savedPos;
            }

            return false;
        }

        private static uint PeekUInt32BE(Stream stream, long offset)
        {
            stream.Position = offset;
            Span<byte> bytes = stackalloc byte[4];
            if (stream.ReadAtLeast(bytes, 4, throwOnEndOfStream: false) != 4)
            {
                return 0u;
            }

            return BinaryPrimitives.ReadUInt32BigEndian(bytes);
        }

        private static bool HasPrintableNullTerminatedAscii(Stream stream, long offset, int maxLength, out long nextOffset)
        {
            nextOffset = offset;
            if (offset < 0 || offset >= stream.Length || maxLength <= 0)
            {
                return false;
            }

            stream.Position = offset;
            Span<byte> buffer = stackalloc byte[Math.Min(maxLength, 64)];
            int toRead = (int)Math.Min(buffer.Length, stream.Length - offset);
            int read = stream.ReadAtLeast(buffer[..toRead], toRead, throwOnEndOfStream: false);
            for (int i = 0; i < read; i++)
            {
                byte b = buffer[i];
                if (b == 0)
                {
                    nextOffset = offset + i + 1;
                    return i > 0;
                }
                if (b is < 0x20 or > 0x7E)
                {
                    return false;
                }
            }

            return false;
        }

        private void ReadUnityArchiveV5HeaderAndTables(EndianBinaryReader reader, long archiveStart, long headerOffset)
        {
            if (!reader.BaseStream.CanSeek)
            {
                throw new NotSupportedException("UnityArchive v5 requires a seekable stream.");
            }

            long availableLength = reader.BaseStream.Length - archiveStart;
            if (headerOffset < 21 || headerOffset > availableLength - 4)
            {
                throw new InvalidDataException($"Invalid UnityArchive header offset {headerOffset}.");
            }

            reader.Position = CheckedAdd(archiveStart, headerOffset, "UnityArchive header offset");

            uint formatVersion = reader.ReadUInt32();
            if (formatVersion != 5)
            {
                throw new NotSupportedException($"UnityArchive format version {formatVersion} is not supported.");
            }

            m_Header.version = formatVersion;
            m_Header.unityVersion = reader.ReadStringToNull();
            m_Header.unityRevision = reader.ReadStringToNull();

            byte[] guid = reader.ReadBytes(16);
            if (guid.Length != 16)
            {
                throw new EndOfStreamException("Unexpected end of UnityArchive v5 header while reading GUID.");
            }
            UncompressedDataHash = guid;

            _ = reader.ReadUInt32(); // reserved1
            _ = reader.ReadUInt32(); // reserved2
            uint storageInfoOffset = reader.ReadUInt32();

            if (headerOffset > long.MaxValue - storageInfoOffset)
            {
                throw new InvalidDataException($"Invalid UnityArchive storage info offset {storageInfoOffset}.");
            }

            long storageInfoPos = headerOffset + storageInfoOffset;
            long currentRelPos = reader.Position - archiveStart;
            if (storageInfoPos < currentRelPos || storageInfoPos >= availableLength)
            {
                throw new InvalidDataException($"Invalid UnityArchive storage info offset {storageInfoOffset}.");
            }

            reader.Position = CheckedAdd(archiveStart, storageInfoPos, "UnityArchive storage info offset");
            uint dataOffset = reader.ReadUInt32();
            long storageDataOffset = dataOffset;
            if (storageDataOffset > availableLength)
            {
                throw new InvalidDataException($"Invalid UnityArchive data offset {dataOffset}.");
            }

            uint numNodes = reader.ReadUInt32();
            long remainingAfterNodeCount = reader.BaseStream.Length - reader.Position;
            if (numNodes > readerLimits.MaxCollectionElements || (long)numNodes * 21L > remainingAfterNodeCount)
            {
                throw new InvalidDataException($"Invalid UnityArchive node count {numNodes}.");
            }

            m_DirectoryInfo = new Node[numNodes];
            for (int i = 0; i < (int)numNodes; i++)
            {
                ulong nodeOffset = reader.ReadUInt64();
                ulong nodeSize = reader.ReadUInt64();
                if (nodeOffset > long.MaxValue || nodeSize > long.MaxValue)
                {
                    throw new InvalidDataException($"Invalid UnityArchive node {i} range (offset {nodeOffset}, size {nodeSize}).");
                }
                uint status = reader.ReadUInt32();
                string name = reader.ReadStringToNull();
                m_DirectoryInfo[i] = new Node
                {
                    offset = (long)nodeOffset,
                    size = (long)nodeSize,
                    flags = status,
                    path = name
                };
            }

            uint numBlocks = reader.ReadUInt32();
            long remainingAfterBlockCount = reader.BaseStream.Length - reader.Position;
            if (numBlocks > readerLimits.MaxCollectionElements
                || remainingAfterBlockCount < 24L + (long)numBlocks * 24L)
            {
                throw new InvalidDataException($"Invalid UnityArchive block count {numBlocks}.");
            }

            ulong firstBlockOffset = reader.ReadUInt64();
            if (firstBlockOffset > long.MaxValue)
            {
                throw new InvalidDataException($"Invalid UnityArchive first block offset {firstBlockOffset}.");
            }

            m_BlocksInfo = numBlocks == 0 ? Array.Empty<StorageBlock>() : new StorageBlock[numBlocks];
            ulong prevUncompressedOffset = firstBlockOffset;
            for (int i = 0; i < (int)numBlocks; i++)
            {
                ulong nextBlockOffset = reader.ReadUInt64();
                if (nextBlockOffset < prevUncompressedOffset)
                {
                    throw new InvalidDataException($"UnityArchive uncompressed block offset {i} is not monotonic ({nextBlockOffset} < {prevUncompressedOffset}).");
                }
                ulong delta = nextBlockOffset - prevUncompressedOffset;
                if (delta > uint.MaxValue)
                {
                    throw new InvalidDataException($"UnityArchive block {i} uncompressed size {delta} exceeds uint32 range.");
                }
                m_BlocksInfo[i] = new StorageBlock
                {
                    uncompressedSize = (uint)delta
                };
                prevUncompressedOffset = nextBlockOffset;
            }

            ulong prevFileOffset = 0;
            ulong lastFileOffset = 0;
            for (int j = 0; j <= (int)numBlocks; j++)
            {
                ulong fileOffset = reader.ReadUInt64();
                uint compressionType = reader.ReadUInt32();
                uint flag40 = reader.ReadUInt32();

                if (j > 0)
                {
                    if (fileOffset < prevFileOffset)
                    {
                        throw new InvalidDataException($"UnityArchive compressed block offset {j} is not monotonic ({fileOffset} < {prevFileOffset}).");
                    }
                    ulong compressedDelta = fileOffset - prevFileOffset;
                    if (compressedDelta > uint.MaxValue)
                    {
                        throw new InvalidDataException($"UnityArchive block {j - 1} compressed size {compressedDelta} exceeds uint32 range.");
                    }
                    m_BlocksInfo[j - 1].compressedSize = (uint)compressedDelta;
                }
                else if (fileOffset > long.MaxValue)
                {
                    throw new InvalidDataException($"UnityArchive block 0 file offset {fileOffset} exceeds int64 range.");
                }

                if (j < (int)numBlocks)
                {
                    if (fileOffset > long.MaxValue)
                    {
                        throw new InvalidDataException($"UnityArchive block {j} file offset {fileOffset} exceeds int64 range.");
                    }
                    if (compressionType > 0x3Fu)
                    {
                        throw new NotSupportedException($"Unsupported UnityArchive block compression type {compressionType}.");
                    }
                    m_BlocksInfo[j].compressedOffset = (long)fileOffset;
                    m_BlocksInfo[j].flags = (StorageBlockFlags)(compressionType & 0x3Fu)
                        | ((flag40 & 1u) != 0 ? StorageBlockFlags.Streamed : 0);
                }

                prevFileOffset = fileOffset;
                lastFileOffset = fileOffset;
            }

            long absPayloadStart = CheckedAdd(archiveStart, storageDataOffset, "UnityArchive payload offset");
            if (numBlocks > 0)
            {
                if (lastFileOffset > (ulong)long.MaxValue || (long)lastFileOffset > availableLength - storageDataOffset)
                {
                    throw new EndOfStreamException($"UnityArchive block payload extends beyond stream length ({storageDataOffset} + {lastFileOffset} > {availableLength}).");
                }
            }

            if (firstBlockOffset != 0)
            {
                long baseBlockOffset = (long)firstBlockOffset;
                for (int i = 0; i < m_DirectoryInfo.Length; i++)
                {
                    long adjusted = CheckedSub(m_DirectoryInfo[i].offset, baseBlockOffset, "UnityArchive node offset");
                    if (adjusted < 0)
                    {
                        throw new InvalidDataException($"Invalid UnityArchive node '{m_DirectoryInfo[i].path}' offset {m_DirectoryInfo[i].offset} precedes firstBlockOffset {firstBlockOffset}.");
                    }
                    m_DirectoryInfo[i].offset = adjusted;
                }
            }

            long metadataEnd = reader.Position - archiveStart;
            long dataEnd = CheckedAdd(storageDataOffset, numBlocks > 0 ? (long)lastFileOffset : 0L, "UnityArchive data end offset");
            m_Header.size = Math.Max(dataEnd, metadataEnd);
            PayloadDataStart = absPayloadStart;
            reader.Position = absPayloadStart;
        }

        private void ReadHeader(EndianBinaryReader reader)
        {
            m_Header.size = reader.ReadInt64();
            m_Header.compressedBlocksInfoSize = reader.ReadUInt32();
            m_Header.uncompressedBlocksInfoSize = reader.ReadUInt32();
            m_Header.flags = (ArchiveFlags)reader.ReadUInt32();
            if (m_Header.signature is not ("UnityFS" or "UnityArchive"))
            {
                reader.ReadByte();
            }
        }

        private void ReadBlocksInfoAndDirectory(EndianBinaryReader reader)
        {
            const int minTableSize = 24; // Hash and two counts.
            const int minNodeEntrySize = 21; // Offset, length, flags and a path terminator.
            const int blockEntryMemoryBytes = 64; // StorageBlock object and its array reference.
            const int nodeEntryMemoryBytes = 96; // Node, reference and fixed string overhead.
            const int tableOverheadBytes = 512;
            const int maxSharedPoolBufferBytes = 1024 * 1024;

            if (TuanjieDetector.HasUnityCnEncryptionFlags(m_Header.flags))
            {
                throw new NotSupportedException($"UnityFS bundle uses Tuanjie/UnityCN encryption flags (0x{(uint)m_Header.flags:X}) and requires a matching decryption key or adapter.");
            }
            int entrySize = StorageBlockEntrySize(m_Header.version);
            var compressionType = (CompressionType)(m_Header.flags & ArchiveFlags.CompressionTypeMask);
            bool lz4 = compressionType is CompressionType.Lz4 or CompressionType.Lz4HC;
            bool stored = compressionType == CompressionType.None;
            bool budgeted = stored || lz4;
            var memoryPolicy = memoryBudget?.Policy ?? MemoryBudgetPolicy.Default;
            long metadataBudget = memoryBudget != null
                ? memoryBudget.GetEffectiveCategoryCapBytes(MemoryBudgetCategory.Decompression)
                : MemoryBudgetPolicy.Default.GetEffectiveCategoryCapBytes(MemoryBudgetCategory.Decompression);
            if (m_Header.version >= 7)
            {
                reader.AlignStream(16);
            }
            if (m_Header.compressedBlocksInfoSize > Array.MaxLength || m_Header.compressedBlocksInfoSize > reader.BaseStream.Length)
            {
                throw new InvalidDataException($"Invalid compressed blocks info size {m_Header.compressedBlocksInfoSize} (file length {reader.BaseStream.Length}).");
            }
            long maxBlocksInfoSize = Math.Min(readerLimits.MaxBlockDecompressedBytes,
                budgeted ? Math.Min(Array.MaxLength, metadataBudget) : MaxUncompressedBlocksInfoSize);
            if (m_Header.uncompressedBlocksInfoSize > maxBlocksInfoSize)
            {
                throw MetadataLimit($"Invalid uncompressed blocks info size {m_Header.uncompressedBlocksInfoSize} (exceeds safety limit of {maxBlocksInfoSize} bytes).");
            }
            int compressedSize = (int)m_Header.compressedBlocksInfoSize;
            int uncompressedSize = (int)m_Header.uncompressedBlocksInfoSize;
            bool blocksInfoAtEnd = (m_Header.flags & ArchiveFlags.BlocksInfoAtTheEnd) != 0;
            long headerEnd = reader.Position;
            long blocksInfoOffset = headerEnd;
            if (blocksInfoAtEnd)
            {
                // The stream can contain further UnityFS bundles after this one.
                if (m_Header.size > reader.BaseStream.Length)
                {
                    throw new EndOfStreamException($"Bundle size {m_Header.size} exceeds the available stream length.");
                }
                if (m_Header.size < headerEnd || compressedSize > m_Header.size - headerEnd)
                {
                    throw new InvalidDataException("Blocks info at the end of the UnityFS bundle overlaps its header.");
                }
                blocksInfoOffset = m_Header.size - compressedSize;
            }
            else if (compressedSize > reader.BaseStream.Length - headerEnd)
            {
                throw new EndOfStreamException($"Compressed blocks info size {compressedSize} exceeds remaining bundle stream.");
            }
            else if (m_Header.size != 0 && (m_Header.size < headerEnd || compressedSize > m_Header.size - headerEnd))
            {
                throw new InvalidDataException("Compressed blocks info extends beyond the declared UnityFS bundle.");
            }
            if (stored && compressedSize != uncompressedSize)
            {
                throw new InvalidDataException($"Invalid UnityFS blocks info sizes (compressed {compressedSize}, uncompressed {uncompressedSize}).");
            }

            long tableBufferBytes = compressedSize + (lz4 ? (long)uncompressedSize : 0);
            if (lz4)
            {
                ValidateLz4BlockBounds(m_Header.compressedBlocksInfoSize, m_Header.uncompressedBlocksInfoSize);
                if (compressedSize > LZ4Codec.MaximumOutputSize(uncompressedSize))
                    throw new InvalidDataException("Compressed UnityFS blocks info exceeds the LZ4 encoded size limit.");
            }
            if (budgeted && tableBufferBytes > metadataBudget)
                throw MetadataLimit($"UnityFS blocks info buffers require {tableBufferBytes} bytes, above the memory budget of {metadataBudget} bytes.");

            // Reserve for the buffers and worst-case object expansion in one lease.
            // Both entry types cost more per input byte than UTF-16 paths.
            long entryBytes = Math.Max(0, uncompressedSize - minTableSize);
            long maxMaterializationBytes = tableOverheadBytes + Math.Max(
                entryBytes * blockEntryMemoryBytes / entrySize, entryBytes * nodeEntryMemoryBytes / minNodeEntrySize);
            int pooledBufferBytes = budgeted && tableBufferBytes <= maxSharedPoolBufferBytes
                ? (int)System.Numerics.BitOperations.RoundUpToPowerOf2((uint)tableBufferBytes) : 0;
            bool usePooledBuffer = pooledBufferBytes != 0 && pooledBufferBytes <= memoryPolicy.MaxPooledBufferBytes
                && pooledBufferBytes + maxMaterializationBytes <= metadataBudget;
            long reservedBufferBytes = usePooledBuffer ? pooledBufferBytes : tableBufferBytes;
            using var metadataLease = budgeted ? memoryBudget?.Acquire(
                Math.Min(metadataBudget, reservedBufferBytes + maxMaterializationBytes), MemoryBudgetCategory.Decompression) : null;
            // Small tables share one pooled buffer. The lease already accounts for the full bucket.
            using var compressedBuffer = usePooledBuffer
                ? PooledByteBuffer.Rent(pooledBufferBytes)
                : budgeted
                    ? PooledByteBuffer.Rent(compressedSize, tracker: null, category: MemoryBudgetCategory.ReadBufferPool)
                    : RentScratchBuffer(compressedSize, MemoryBudgetCategory.ReadBufferPool);
            var compressedBytes = compressedBuffer?.Array ?? GC.AllocateUninitializedArray<byte>(compressedSize);
            reader.Position = blocksInfoOffset;
            ReadExact(reader, compressedBytes, compressedSize);
            if (blocksInfoAtEnd)
            {
                reader.Position = headerEnd;
            }

            PooledByteBuffer? decodedBuffer = null;
            try
            {
            using (var infoStream = DecodeBlocksInfo())
            using (var infoReader = new EndianBinaryReader(infoStream))
            {
                UncompressedDataHash = infoReader.ReadBytes(16);
                int blockCount = infoReader.ReadInt32();
                long blocksStart = infoReader.Position;
                long directoryStart = blocksStart + (long)blockCount * entrySize;
                if (blockCount < 0 || blockCount > readerLimits.MaxCollectionElements || directoryStart > infoStream.Length - sizeof(int))
                {
                    throw new InvalidDataException($"Invalid bundle blocks info count {blockCount}.");
                }

                infoReader.Position = directoryStart;
                int nodeCount = infoReader.ReadInt32();
                long pathBytes = infoStream.Length - infoReader.Position - (long)minNodeEntrySize * nodeCount;
                if (nodeCount < 0 || nodeCount > readerLimits.MaxCollectionElements || pathBytes < 0)
                {
                    throw new InvalidDataException($"Invalid bundle directory node count {nodeCount}.");
                }

                // Include array references, per-entry objects and the UTF-16 path strings.
                long compressedWorkingBytes = usePooledBuffer ? compressedBytes.LongLength : compressedSize;
                long decodedWorkingBytes = stored || usePooledBuffer
                    ? 0
                    : (lz4 ? uncompressedSize : (infoStream is MemoryStream ms ? ms.Capacity : infoStream.Length));
                long tableWorkingBytes = compressedWorkingBytes
                    + decodedWorkingBytes + tableOverheadBytes
                    + (long)blockEntryMemoryBytes * blockCount + (long)nodeEntryMemoryBytes * nodeCount + 2 * pathBytes;
                long reservedBytes = metadataLease?.ReservedBytes ?? metadataBudget;
                if (tableWorkingBytes > reservedBytes)
                {
                    throw MetadataLimit($"UnityFS directory and blocks info require up to {tableWorkingBytes} bytes, above the memory budget of {reservedBytes} bytes.");
                }

                infoReader.Position = blocksStart;
                m_BlocksInfo = new StorageBlock[blockCount];
                for (int i = 0; i < blockCount; i++)
                {
                    m_BlocksInfo[i] = new StorageBlock
                    {
                        uncompressedSize = infoReader.ReadUInt32(),
                        compressedSize = infoReader.ReadUInt32(),
                        flags = (StorageBlockFlags)infoReader.ReadUInt16(),
                        compressedOffset = m_Header.version == 9 ? infoReader.ReadInt64() : null
                    };
                }

                infoReader.Position = directoryStart + sizeof(int);
                m_DirectoryInfo = new Node[nodeCount];
                for (int i = 0; i < nodeCount; i++)
                {
                    m_DirectoryInfo[i] = new Node
                    {
                        offset = infoReader.ReadInt64(),
                        size = infoReader.ReadInt64(),
                        flags = infoReader.ReadUInt32(),
                        path = m_Header.version == 9 || EditLayout != null
                            ? UnityFsEditLayout.ReadDirectoryPath(infoReader)
                            : infoReader.ReadStringToNull(),
                    };
                }
                if (infoReader.Position < infoStream.Length && EditLayout != null)
                    EditLayout.DirectoryTrailer = infoReader.ReadBytes(CheckedToInt32(CheckedSub(infoStream.Length, infoReader.Position, "directory trailer length"), "directory trailer length"));
            }
            }
            finally
            {
                decodedBuffer?.Dispose();
            }

            if ((m_Header.flags & ArchiveFlags.BlockInfoNeedPaddingAtStart) != 0)
            {
                reader.AlignStream(16);
            }
            if (m_Header.version == 9)
            {
                long dataEnd = m_Header.size;
                if (dataEnd < reader.Position || dataEnd > reader.BaseStream.Length)
                    throw new InvalidDataException("Invalid UnityFS v9 bundle size.");
                if (blocksInfoAtEnd)
                    dataEnd -= compressedSize;
                long available = dataEnd - reader.Position;
                foreach (var block in m_BlocksInfo)
                    if (block.compressedOffset < 0 || block.compressedOffset > available - block.compressedSize)
                        throw new InvalidDataException("UnityFS v9 storage block outside the bundle payload.");
            }

            Stream DecodeBlocksInfo()
            {
                if (stored)
                    return new ReadOnlyMemoryStream(compressedBytes.AsMemory(0, compressedSize));
                if (lz4)
                {
                    var encoded = compressedBytes.AsSpan(0, compressedSize);
                    if (!Lz4BlockValidator.IsValid(encoded, uncompressedSize))
                        throw new IOException("Invalid LZ4 block sequence in UnityFS blocks info.");
                    byte[] decodedBytes;
                    if (usePooledBuffer)
                    {
                        decodedBytes = compressedBytes;
                    }
                    else
                    {
                        decodedBuffer = PooledByteBuffer.Rent(uncompressedSize, tracker: null, category: MemoryBudgetCategory.Decompression);
                        decodedBytes = decodedBuffer.Array;
                    }
                    int decodedOffset = usePooledBuffer ? compressedSize : 0;
                    int written = LZ4Codec.Decode(encoded, decodedBytes.AsSpan(decodedOffset, uncompressedSize));
                    if (written != uncompressedSize)
                        throw new IOException($"LZ4 decompression wrote {written} bytes, expected {uncompressedSize}.");
                    return new ReadOnlyMemoryStream(decodedBytes.AsMemory(decodedOffset, uncompressedSize));
                }

                bool lzma = compressionType == CompressionType.Lzma;
                if (!lzma)
                {
                    int codecId = (int)compressionType;
                    if (!BlockCompressionRegistry.TryResolve(codecId, compressedBytes.AsSpan(0, compressedSize), out var provider))
                        throw new IOException($"Unsupported compression type {compressionType}");
                    if (!provider.IsAvailable)
                        throw new BlockCompressionUnavailableException(
                            provider.Name,
                            codecId,
                            provider.UnavailableDiagnostic ?? $"Compression provider '{provider.Name}' is unavailable.");
                    if (provider is ZstdBlockCompressionProvider)
                    {
                        IsBlocksInfoZstd = true;
                        DetectedZstdCodecId ??= codecId;
                    }
                }

                if (lzma && uncompressedSize <= 4 * 1024 * 1024
                    && uncompressedSize <= Math.Max((long)compressedSize * 64L, 65536L))
                {
                    byte[] decodedBytes = new byte[uncompressedSize];
                    SevenZipHelper.DecompressBlock(compressedBytes, 0, compressedSize, decodedBytes, 0, uncompressedSize);
                    return new ReadOnlyMemoryStream(decodedBytes);
                }

                var decoded = new MemoryStream((int)Math.Min(uncompressedSize, Math.Max(compressedSize * 8L, 64L * 1024)));
                try
                {
                    if (lzma)
                    {
                        using var input = new ReadOnlyMemoryStream(compressedBytes.AsMemory(0, compressedSize));
                        SevenZipHelper.StreamDecompress(input, decoded, compressedSize, uncompressedSize);
                    }
                    else
                    {
                        BlockCompressionRegistry.DecompressBlockToStream((int)compressionType, compressedBytes.AsSpan(0, compressedSize), decoded, uncompressedSize);
                    }
                    decoded.Position = 0;
                    return decoded;
                }
                catch
                {
                    decoded.Dispose();
                    throw;
                }
            }

            InvalidDataException MetadataLimit(string message) => AssetLimitViolation.Create(
                AssetDiagnosticCode.DecompressLimitExceeded, AssetOperationStage.Decompression, message,
                (reader as FileReader)?.FullPath, reader.BaseStream.CanSeek ? reader.Position : null);
        }

        private void ReadBlocks(EndianBinaryReader reader, Stream blocksStream)
        {
            DecompressedBlockCount = m_BlocksInfo.Length;
            if (allowParallelDecompression && TryReadBlocksParallel(reader, blocksStream))
            {
                UsedParallelDecompression = true;
                return;
            }

            UsedParallelDecompression = false;
            ReadBlocksSequential(reader, blocksStream);
        }

        private bool TryReadSerializedNodesPartial(EndianBinaryReader reader)
        {
            if (m_DirectoryInfo == null || m_DirectoryInfo.Length == 0 || m_BlocksInfo == null || m_BlocksInfo.Length == 0)
            {
                return false;
            }

            if (!reader.BaseStream.CanSeek)
            {
                return false;
            }

            if (!TryBuildBlockOffsets(
                m_BlocksInfo,
                out var compressedOffsets,
                out var uncompressedOffsets,
                out _,
                out var totalUncompressedSize,
                allowUncompressedBlocksOver2GiB: false,
                allowLazyLzmaBlocks: false,
                allowRegisteredCodecs: true))
            {
                return false;
            }

            if (totalUncompressedSize <= 0)
            {
                return false;
            }

            // Select SerializedFile nodes (flag 0x4). If no node carries flag 0x4, fall back to
            // excluding known streaming resource extensions (.resS / .resource).
            bool anyFlag4 = false;
            for (int i = 0; i < m_DirectoryInfo.Length; i++)
            {
                if ((m_DirectoryInfo[i].flags & 4u) != 0)
                {
                    anyFlag4 = true;
                    break;
                }
            }

            var selectedNodes = new System.Collections.Generic.List<Node>(m_DirectoryInfo.Length);
            long totalSelectedBytes = 0;
            for (int i = 0; i < m_DirectoryInfo.Length; i++)
            {
                var node = m_DirectoryInfo[i];
                bool include = anyFlag4
                    ? (node.flags & 4u) != 0
                    : !IsStreamingResourceNodePath(node.path);

                if (!include)
                {
                    continue;
                }

                if (node.offset < 0 || node.size < 0 || node.offset > totalUncompressedSize - node.size || node.size > int.MaxValue)
                {
                    return false;
                }

                totalSelectedBytes = CheckedAdd(totalSelectedBytes, node.size, "selected bundle nodes size");
                selectedNodes.Add(node);
            }

            if (selectedNodes.Count == 0 || selectedNodes.Count == m_DirectoryInfo.Length)
            {
                return false;
            }

            // Avoid exceeding the low-memory threshold in-memory when the SerializedFile payload itself is huge.
            if (ShouldUseTemporaryStream(totalSelectedBytes, lowMemoryThresholdOverride))
            {
                return false;
            }

            int blockCount = m_BlocksInfo.Length;
            var neededBlocks = new bool[blockCount];
            int neededBlockCount = 0;
            long neededUncompressedBytes = 0;

            for (int n = 0; n < selectedNodes.Count; n++)
            {
                var node = selectedNodes[n];
                if (node.size == 0)
                {
                    continue;
                }

                long nodeStart = node.offset;
                long nodeEnd = node.offset + node.size;
                int startBlock = FindBlockIndexForOffset(uncompressedOffsets, m_BlocksInfo, nodeStart);
                for (int b = startBlock; b < blockCount; b++)
                {
                    long blockStart = uncompressedOffsets[b];
                    if (blockStart >= nodeEnd)
                    {
                        break;
                    }

                    long blockEnd = blockStart + m_BlocksInfo[b].uncompressedSize;
                    if (blockEnd <= nodeStart)
                    {
                        continue;
                    }

                    if (!neededBlocks[b])
                    {
                        neededBlocks[b] = true;
                        neededBlockCount++;
                        neededUncompressedBytes += m_BlocksInfo[b].uncompressedSize;
                        if (neededUncompressedBytes > readerLimits.MaxBundleTotalDecompressedBytes)
                        {
                            throw AssetLimitViolation.Create(
                                AssetDiagnosticCode.DecompressLimitExceeded,
                                AssetOperationStage.Decompression,
                                $"Bundle partial decompressed size {neededUncompressedBytes} exceeds configured limit of {readerLimits.MaxBundleTotalDecompressedBytes} bytes.",
                                (reader as FileReader)?.FullPath,
                                reader.BaseStream.CanSeek ? reader.Position : null);
                        }
                    }
                }
            }

            if (neededBlockCount >= blockCount)
            {
                return false;
            }

            long baseCompressedOffset = reader.Position;
            long sourceLength = reader.BaseStream.Length;
            for (int b = 0; b < blockCount; b++)
            {
                if (!neededBlocks[b])
                {
                    continue;
                }

                var neededBlock = m_BlocksInfo[b];
                var neededType = (CompressionType)(neededBlock.flags & StorageBlockFlags.CompressionTypeMask);
                if (neededType == CompressionType.Lz4 || neededType == CompressionType.Lz4HC)
                {
                    ValidateLz4BlockBounds(neededBlock.compressedSize, neededBlock.uncompressedSize);
                }

                long blockFileOffset = CheckedAdd(baseCompressedOffset, compressedOffsets[b], "bundle block file offset");
                if (blockFileOffset < 0 || neededBlock.compressedSize > sourceLength - blockFileOffset)
                {
                    long available = Math.Max(0L, sourceLength - blockFileOffset);
                    throw new EndOfStreamException($"Unexpected end of bundle stream: expected {neededBlock.compressedSize} bytes, only {available} bytes remain.");
                }
            }

            var nodeBuffers = new byte[selectedNodes.Count][];
            for (int n = 0; n < selectedNodes.Count; n++)
            {
                var size = (int)selectedNodes[n].size;
                nodeBuffers[n] = size == 0 ? Array.Empty<byte>() : new byte[size];
            }

            CentralFileHandlePool.HandleLease srcLease = default;
            SharedFileHandle? srcPinnedRef = null;
            SafeFileHandle? srcHandle = null;
            long srcHandleBaseOffset = 0;
            string? srcFilePath = null;
            var sourceStream = reader.BaseStream;
            if (sourceStream is FileStream partialFs)
            {
                srcHandle = partialFs.SafeFileHandle;
                srcHandleBaseOffset = baseCompressedOffset;
                srcFilePath = partialFs.Name;
            }
            else if (sourceStream is SubStream partialSs && partialSs.SharedHandle != null)
            {
                srcHandleBaseOffset = CheckedAdd(partialSs.Offset, baseCompressedOffset, "partial bundle source offset");
                srcFilePath = partialSs.FilePath;
                if (partialSs.SharedHandle.TryAcquireLease(out srcLease))
                {
                    srcHandle = srcLease.Handle;
                }
                else
                {
                    srcPinnedRef = partialSs.SharedHandle.AddRef();
                    srcHandle = srcPinnedRef.SafeFileHandle;
                }
            }
            else if (sourceStream is IDirectHandleLeaseSource partialLeaseSource
                && partialLeaseSource.TryAcquireDirectHandleLease(baseCompressedOffset, out srcLease, out long physicalBase))
            {
                srcHandle = srcLease.Handle;
                srcHandleBaseOffset = physicalBase;
                srcFilePath = UnityFsBlockStream.TryGetSourceFilePath(sourceStream);
            }

            byte[]? compressedBuffer = null;
            byte[]? uncompressedBuffer = null;
            byte[]? regionBuffer = null;
            try
            {
                if (srcHandle != null)
                {
                    var neededIndices = new List<int>(neededBlockCount);
                    for (int b = 0; b < blockCount; b++)
                    {
                        if (neededBlocks[b] && m_BlocksInfo[b].uncompressedSize > 0)
                        {
                            neededIndices.Add(b);
                        }
                    }

                    neededIndices.Sort((a, b) => compressedOffsets[a].CompareTo(compressedOffsets[b]));

                    StorageIoProfile ioProfile = StorageVolumeProfiler.GetProfileForPath(srcFilePath, isCompressed: true);
                    int maxRegionBytes = ioProfile.MaxCoalescedRegionBytes;
                    if (memoryBudget != null)
                    {
                        long budgetCap = memoryBudget.GetEffectiveCategoryCapBytes(MemoryBudgetCategory.Decompression);
                        maxRegionBytes = (int)Math.Clamp(Math.Min(maxRegionBytes, budgetCap), 64L * 1024L, int.MaxValue);
                    }

                    int idx = 0;
                    while (idx < neededIndices.Count)
                    {
                        int groupEnd = idx;
                        long regionStart = CheckedAdd(srcHandleBaseOffset, compressedOffsets[neededIndices[idx]], "partial region start");
                        long regionEnd = CheckedAdd(regionStart, m_BlocksInfo[neededIndices[idx]].compressedSize, "partial region end");

                        while (groupEnd + 1 < neededIndices.Count)
                        {
                            int nextBlock = neededIndices[groupEnd + 1];
                            long nextStart = CheckedAdd(srcHandleBaseOffset, compressedOffsets[nextBlock], "next partial block start");
                            long nextEnd = CheckedAdd(nextStart, m_BlocksInfo[nextBlock].compressedSize, "next partial block end");
                            long gap = nextStart - regionEnd;
                            long span = nextEnd - regionStart;
                            if (gap < 0 || gap > ioProfile.CoalesceGapBytes || span > maxRegionBytes || span > int.MaxValue)
                            {
                                break;
                            }

                            regionEnd = nextEnd;
                            groupEnd++;
                        }

                        if (groupEnd > idx)
                        {
                            int regionLength = CheckedToInt32(CheckedSub(regionEnd, regionStart, "partial region length"), "partial region length");
                            EnsureBufferCapacity(ref regionBuffer, regionLength);
                            ReadExactRandomAccess(srcHandle, regionBuffer!.AsSpan(0, regionLength), regionStart);

                            for (int g = idx; g <= groupEnd; g++)
                            {
                                int b = neededIndices[g];
                                var blockInfo = m_BlocksInfo[b];
                                int compressedSize = (int)blockInfo.compressedSize;
                                int uncompressedSize = (int)blockInfo.uncompressedSize;
                                int offsetInRegion = CheckedToInt32(CheckedSub(CheckedAdd(srcHandleBaseOffset, compressedOffsets[b], "partial block offset"), regionStart, "partial block offset in region"), "partial block offset in region");
                                var compressionType = (CompressionType)(blockInfo.flags & StorageBlockFlags.CompressionTypeMask);

                                if (compressionType == CompressionType.None)
                                {
                                    Span<byte> rawSpan = regionBuffer.AsSpan(offsetInRegion, uncompressedSize);
                                    if (encryptUncompressedBlocks)
                                    {
                                        blockTransform?.TransformInPlace(rawSpan, b);
                                    }
                                    ScatterBlockToSelectedNodes(uncompressedOffsets[b], uncompressedSize, rawSpan, selectedNodes, nodeBuffers);
                                }
                                else
                                {
                                    if (compressedSize <= 0)
                                    {
                                        return false;
                                    }
                                    Span<byte> compSpan = regionBuffer.AsSpan(offsetInRegion, compressedSize);
                                    blockTransform?.TransformInPlace(compSpan, b);
                                    EnsureBufferCapacity(ref uncompressedBuffer, uncompressedSize);
                                    DecompressCompressedBlock(
                                        (int)compressionType,
                                        compressionType,
                                        compSpan,
                                        uncompressedBuffer!.AsSpan(0, uncompressedSize));
                                    ScatterBlockToSelectedNodes(uncompressedOffsets[b], uncompressedSize, uncompressedBuffer.AsSpan(0, uncompressedSize), selectedNodes, nodeBuffers);
                                }
                            }
                        }
                        else
                        {
                            int b = neededIndices[idx];
                            var blockInfo = m_BlocksInfo[b];
                            int compressedSize = (int)blockInfo.compressedSize;
                            int uncompressedSize = (int)blockInfo.uncompressedSize;
                            long physicalOffset = CheckedAdd(srcHandleBaseOffset, compressedOffsets[b], "partial block physical offset");
                            var compressionType = (CompressionType)(blockInfo.flags & StorageBlockFlags.CompressionTypeMask);

                            if (compressionType == CompressionType.None)
                            {
                                EnsureBufferCapacity(ref uncompressedBuffer, uncompressedSize);
                                Span<byte> rawSpan = uncompressedBuffer!.AsSpan(0, uncompressedSize);
                                ReadExactRandomAccess(srcHandle, rawSpan, physicalOffset);
                                if (encryptUncompressedBlocks)
                                {
                                    blockTransform?.TransformInPlace(rawSpan, b);
                                }
                                ScatterBlockToSelectedNodes(uncompressedOffsets[b], uncompressedSize, rawSpan, selectedNodes, nodeBuffers);
                            }
                            else
                            {
                                if (compressedSize <= 0)
                                {
                                    return false;
                                }
                                EnsureBufferCapacity(ref compressedBuffer, compressedSize);
                                EnsureBufferCapacity(ref uncompressedBuffer, uncompressedSize);
                                Span<byte> compSpan = compressedBuffer!.AsSpan(0, compressedSize);
                                ReadExactRandomAccess(srcHandle, compSpan, physicalOffset);
                                blockTransform?.TransformInPlace(compSpan, b);
                                DecompressCompressedBlock(
                                    (int)compressionType,
                                    compressionType,
                                    compSpan,
                                    uncompressedBuffer!.AsSpan(0, uncompressedSize));
                                ScatterBlockToSelectedNodes(uncompressedOffsets[b], uncompressedSize, uncompressedBuffer.AsSpan(0, uncompressedSize), selectedNodes, nodeBuffers);
                            }
                        }

                        idx = groupEnd + 1;
                    }
                }
                else
                {
                    for (int b = 0; b < blockCount; b++)
                    {
                        if (!neededBlocks[b])
                        {
                            continue;
                        }

                        var blockInfo = m_BlocksInfo[b];
                        int compressedSize = (int)blockInfo.compressedSize;
                        int uncompressedSize = (int)blockInfo.uncompressedSize;
                        if (uncompressedSize == 0)
                        {
                            continue;
                        }

                        long targetPos = CheckedAdd(baseCompressedOffset, compressedOffsets[b], "partial block stream offset");
                        if (reader.Position != targetPos)
                        {
                            reader.Position = targetPos;
                        }

                        EnsureBufferCapacity(ref uncompressedBuffer, uncompressedSize);
                        var compressionType = (CompressionType)(blockInfo.flags & StorageBlockFlags.CompressionTypeMask);
                        switch (compressionType)
                        {
                            case CompressionType.None:
                                ReadExact(reader, uncompressedBuffer!, uncompressedSize);
                                if (encryptUncompressedBlocks)
                                {
                                    blockTransform?.TransformInPlace(uncompressedBuffer!.AsSpan(0, uncompressedSize), b);
                                }
                                break;
                            case CompressionType.Lz4:
                            case CompressionType.Lz4HC:
                                EnsureBufferCapacity(ref compressedBuffer, compressedSize);
                                ReadExact(reader, compressedBuffer!, compressedSize);
                                blockTransform?.TransformInPlace(compressedBuffer!.AsSpan(0, compressedSize), b);
                                DecompressCompressedBlock(
                                    (int)compressionType,
                                    compressionType,
                                    compressedBuffer!.AsSpan(0, compressedSize),
                                    uncompressedBuffer!.AsSpan(0, uncompressedSize));
                                break;
                            default:
                                if (compressedSize <= 0)
                                {
                                    return false;
                                }
                                EnsureBufferCapacity(ref compressedBuffer, compressedSize);
                                ReadExact(reader, compressedBuffer!, compressedSize);
                                blockTransform?.TransformInPlace(compressedBuffer!.AsSpan(0, compressedSize), b);
                                DecompressCompressedBlock(
                                    (int)compressionType,
                                    compressionType,
                                    compressedBuffer!.AsSpan(0, compressedSize),
                                    uncompressedBuffer!.AsSpan(0, uncompressedSize));
                                break;
                        }

                        ScatterBlockToSelectedNodes(uncompressedOffsets[b], uncompressedSize, uncompressedBuffer!.AsSpan(0, uncompressedSize), selectedNodes, nodeBuffers);
                    }
                }
            }
            finally
            {
                srcLease.Dispose();
                srcPinnedRef?.Release();
                if (regionBuffer != null)
                {
                    BigArrayPool<byte>.Shared.Return(regionBuffer);
                }
                if (compressedBuffer != null)
                {
                    BigArrayPool<byte>.Shared.Return(compressedBuffer);
                }
                if (uncompressedBuffer != null)
                {
                    BigArrayPool<byte>.Shared.Return(uncompressedBuffer);
                }
            }

            var partialFiles = new StreamFile[selectedNodes.Count];
            for (int n = 0; n < selectedNodes.Count; n++)
            {
                var node = selectedNodes[n];
                partialFiles[n] = new StreamFile
                {
                    path = node.path,
                    fileName = Path.GetFileName(node.path.Replace('\\', '/')),
                    stream = new MemoryStream(nodeBuffers[n], 0, nodeBuffers[n].Length, writable: false, publiclyVisible: true)
                };
            }

            fileList = partialFiles;
            UsedPartialDecompression = true;
            UsedParallelDecompression = false;
            DecompressedBlockCount = neededBlockCount;
            return true;
        }

        private bool TryReadFilesLazyBlocks(FileReader reader, bool serializedFilesOnly = false, bool allowLazyLzmaBlocks = false)
        {
            if (m_DirectoryInfo == null || m_DirectoryInfo.Length == 0 || m_BlocksInfo == null || m_BlocksInfo.Length == 0)
            {
                return false;
            }

            if (!reader.BaseStream.CanSeek)
            {
                return false;
            }

            bool hasRegisteredCodecBlocks = false;
            for (int i = 0; i < m_BlocksInfo.Length; i++)
            {
                var cType = (CompressionType)(m_BlocksInfo[i].flags & StorageBlockFlags.CompressionTypeMask);
                if (cType is not (CompressionType.None or CompressionType.Lz4 or CompressionType.Lz4HC or CompressionType.Lzma))
                {
                    hasRegisteredCodecBlocks = true;
                    break;
                }
            }

            bool useRegisteredCodecStream = hasRegisteredCodecBlocks || blockTransform != null || blockCodecOverride != null;

            if (!TryBuildBlockOffsets(
                m_BlocksInfo,
                out var compressedOffsets,
                out var uncompressedOffsets,
                out var totalCompressedSize,
                out var totalUncompressedSize,
                allowUncompressedBlocksOver2GiB: true,
                allowLazyLzmaBlocks: allowLazyLzmaBlocks,
                allowRegisteredCodecs: useRegisteredCodecStream))
            {
                return false;
            }

            if (totalUncompressedSize <= 0)
            {
                return false;
            }

            long baseCompressedOffset = reader.Position;
            if (baseCompressedOffset < 0 || baseCompressedOffset > reader.BaseStream.Length - totalCompressedSize)
            {
                return false;
            }

            for (int i = 0; i < m_DirectoryInfo.Length; i++)
            {
                var node = m_DirectoryInfo[i];
                if (node.offset < 0 || node.size < 0 || node.offset > totalUncompressedSize - node.size)
                {
                    throw new InvalidDataException($"Invalid bundle node '{node.path}' range (offset {node.offset}, size {node.size}, stream length {totalUncompressedSize}).");
                }
            }

            Span<byte> probe = stackalloc byte[4];
            for (int i = 0; i < m_BlocksInfo.Length; i++)
            {
                var block = m_BlocksInfo[i];
                if (TuanjieDetector.HasUnityCnBlockEncryptionFlag(block.flags))
                {
                    return false;
                }
                var compressionType = (CompressionType)(block.flags & StorageBlockFlags.CompressionTypeMask);
                if (compressionType == CompressionType.Lz4 || compressionType == CompressionType.Lz4HC)
                {
                    ValidateLz4BlockBounds(block.compressedSize, block.uncompressedSize);
                }
                else if (compressionType == CompressionType.Lzma)
                {
                    if (!allowLazyLzmaBlocks
                        || block.compressedSize < 5
                        || block.compressedSize > int.MaxValue
                        || block.uncompressedSize > UnityFsBlockStream.MaxLazyLzmaBlockBytes)
                    {
                        return false;
                    }
                }
                else if (compressionType != CompressionType.None)
                {
                    if (block.compressedSize == 0 || block.compressedSize > int.MaxValue || block.uncompressedSize > int.MaxValue)
                    {
                        return false;
                    }
                    int codecId = (int)compressionType;
                    if (!HasBlockCodecOverride(codecId, ReadOnlySpan<byte>.Empty)
                        && !BlockCompressionRegistry.HasExplicitCodecRegistration(codecId))
                    {
                        long savedPos = reader.Position;
                        try
                        {
                            int probeLen = (int)Math.Min(4u, block.compressedSize);
                            reader.Position = baseCompressedOffset + compressedOffsets[i];
                            int read = reader.BaseStream.ReadAtLeast(probe[..probeLen], probeLen, throwOnEndOfStream: false);
                            if (read < probeLen || !BlockCompressionRegistry.TryResolve(codecId, probe[..read], out var resolved) || !resolved.IsAvailable)
                            {
                                return false;
                            }
                        }
                        finally
                        {
                            reader.Position = savedPos;
                        }
                    }
                }
            }

            var nodesToWrap = serializedFilesOnly ? SelectSerializedDirectoryNodes() : m_DirectoryInfo;
            if (nodesToWrap.Length == 0)
            {
                fileList = Array.Empty<StreamFile>();
                BlocksStream = null;
                UsedLazyBlockDecompression = true;
                UsedPartialDecompression = true;
                UsedParallelDecompression = false;
                DecompressedBlockCount = 0;
                return true;
            }

            Stream lazyStream;
            if (EditLayout != null)
            {
                // Editing keeps the input alive through verification. Borrow a bounded view so a
                // split, transformed, memory-backed, or Zstd/registered-codec input does not need a whole-stream clone.
                var view = new SubStream(reader.BaseStream, 0, reader.BaseStream.Length, leaveOpen: true);
                if (useRegisteredCodecStream)
                {
                    lazyStream = new RegisteredCodecBlockStream(
                        view,
                        ownedDisposable: null,
                        baseCompressedOffset,
                        m_BlocksInfo,
                        compressedOffsets,
                        uncompressedOffsets,
                        totalUncompressedSize,
                        blockTransform: blockTransform,
                        codecProviderOverride: blockCodecOverride,
                        encryptUncompressedBlocks: encryptUncompressedBlocks,
                        memoryBudget: memoryBudget);
                }
                else
                {
                    lazyStream = new UnityFsBlockStream(view, null, baseCompressedOffset, m_BlocksInfo,
                        compressedOffsets, uncompressedOffsets, totalUncompressedSize, memoryBudget: memoryBudget);
                }
            }
            else if (useRegisteredCodecStream)
            {
                if (reader.BaseStream is FileStream fsReg && !string.IsNullOrEmpty(fsReg.Name))
                {
                    var pooledStream = new PooledFileHandleStream(fsReg.Name, fsReg.Length);
                    try
                    {
                        lazyStream = new RegisteredCodecBlockStream(
                            pooledStream,
                            ownedDisposable: null,
                            baseCompressedOffset,
                            m_BlocksInfo,
                            compressedOffsets,
                            uncompressedOffsets,
                            totalUncompressedSize,
                            blockTransform: blockTransform,
                            codecProviderOverride: blockCodecOverride,
                            encryptUncompressedBlocks: encryptUncompressedBlocks,
                            memoryBudget: memoryBudget);
                    }
                    catch
                    {
                        pooledStream.Dispose();
                        throw;
                    }
                }
                else if (reader.BaseStream is SubStream ssReg && ssReg.SharedHandle != null)
                {
                    var sharedHandle = ssReg.SharedHandle.AddRef();
                    try
                    {
                        lazyStream = new RegisteredCodecBlockStream(
                            sharedHandle,
                            CheckedAdd(ssReg.Offset, baseCompressedOffset, "registered codec base offset"),
                            m_BlocksInfo,
                            compressedOffsets,
                            uncompressedOffsets,
                            totalUncompressedSize,
                            blockTransform: blockTransform,
                            codecProviderOverride: blockCodecOverride,
                            encryptUncompressedBlocks: encryptUncompressedBlocks,
                            memoryBudget: memoryBudget);
                    }
                    catch
                    {
                        sharedHandle.Release();
                        throw;
                    }
                }
                else if (TryCloneWithPooledFileHandle(reader.BaseStream, out var pooledWrappedRegStream))
                {
                    try
                    {
                        lazyStream = new RegisteredCodecBlockStream(
                            pooledWrappedRegStream,
                            ownedDisposable: null,
                            baseCompressedOffset,
                            m_BlocksInfo,
                            compressedOffsets,
                            uncompressedOffsets,
                            totalUncompressedSize,
                            blockTransform: blockTransform,
                            codecProviderOverride: blockCodecOverride,
                            encryptUncompressedBlocks: encryptUncompressedBlocks,
                            memoryBudget: memoryBudget);
                    }
                    catch
                    {
                        pooledWrappedRegStream.Dispose();
                        throw;
                    }
                }
                else
                {
                    var clonedReader = reader.Clone();
                    try
                    {
                        lazyStream = new RegisteredCodecBlockStream(
                            clonedReader.BaseStream,
                            clonedReader,
                            baseCompressedOffset,
                            m_BlocksInfo,
                            compressedOffsets,
                            uncompressedOffsets,
                            totalUncompressedSize,
                            blockTransform: blockTransform,
                            codecProviderOverride: blockCodecOverride,
                            encryptUncompressedBlocks: encryptUncompressedBlocks,
                            memoryBudget: memoryBudget);
                    }
                    catch
                    {
                        clonedReader.Dispose();
                        throw;
                    }
                }
            }
            else if (reader.BaseStream is FileStream fs && !string.IsNullOrEmpty(fs.Name))
            {
                var pooledStream = new PooledFileHandleStream(fs.Name, fs.Length);
                try
                {
                    lazyStream = new UnityFsBlockStream(
                        pooledStream,
                        ownedDisposable: null,
                        baseCompressedOffset,
                        m_BlocksInfo,
                        compressedOffsets,
                        uncompressedOffsets,
                        totalUncompressedSize,
                        memoryBudget: memoryBudget);
                }
                catch
                {
                    pooledStream.Dispose();
                    throw;
                }
            }
            else if (reader.BaseStream is SubStream ss && ss.SharedHandle != null)
            {
                if (!ss.SharedHandle.IsUnpooled && !string.IsNullOrEmpty(ss.FilePath))
                {
                    var pooledStream = new PooledFileHandleStream(ss.FilePath);
                    try
                    {
                        lazyStream = new UnityFsBlockStream(
                            pooledStream,
                            ownedDisposable: null,
                            CheckedAdd(ss.Offset, baseCompressedOffset, "UnityFS base offset"),
                            m_BlocksInfo,
                            compressedOffsets,
                            uncompressedOffsets,
                            totalUncompressedSize,
                            memoryBudget: memoryBudget);
                    }
                    catch
                    {
                        pooledStream.Dispose();
                        throw;
                    }
                }
                else
                {
                    var sharedHandle = ss.SharedHandle.AddRef();
                    try
                    {
                        lazyStream = new UnityFsBlockStream(
                            sharedHandle,
                            CheckedAdd(ss.Offset, baseCompressedOffset, "UnityFS base offset"),
                            m_BlocksInfo,
                            compressedOffsets,
                            uncompressedOffsets,
                            totalUncompressedSize,
                            memoryBudget: memoryBudget);
                    }
                    catch
                    {
                        sharedHandle.Release();
                        throw;
                    }
                }
            }
            else if (TryCloneWithPooledFileHandle(reader.BaseStream, out var pooledWrappedStream))
            {
                try
                {
                    lazyStream = new UnityFsBlockStream(
                        pooledWrappedStream,
                        ownedDisposable: null,
                        baseCompressedOffset,
                        m_BlocksInfo,
                        compressedOffsets,
                        uncompressedOffsets,
                        totalUncompressedSize,
                        memoryBudget: memoryBudget);
                }
                catch
                {
                    pooledWrappedStream.Dispose();
                    throw;
                }
            }
            else
            {
                var clonedReader = reader.Clone();
                try
                {
                    lazyStream = new UnityFsBlockStream(
                        clonedReader.BaseStream,
                        clonedReader,
                        baseCompressedOffset,
                        m_BlocksInfo,
                        compressedOffsets,
                        uncompressedOffsets,
                        totalUncompressedSize,
                        memoryBudget: memoryBudget);
                }
                catch
                {
                    clonedReader.Dispose();
                    throw;
                }
            }

            try
            {
                var lazyFiles = new StreamFile[nodesToWrap.Length];
                for (int i = 0; i < nodesToWrap.Length; i++)
                {
                    var node = nodesToWrap[i];
                    lazyFiles[i] = new StreamFile
                    {
                        path = node.path,
                        fileName = Path.GetFileName(node.path.Replace('\\', '/')),
                        stream = new SubStream(lazyStream, node.offset, node.size, syncRoot: null, leaveOpen: true)
                    };
                }

                fileList = lazyFiles;
                BlocksStream = lazyStream;
                UsedLazyBlockDecompression = true;
                UsedPartialDecompression = true;
                UsedParallelDecompression = false;
                DecompressedBlockCount = 0;
                return true;
            }
            catch
            {
                lazyStream.Dispose();
                throw;
            }
        }

        private Node[] SelectSerializedDirectoryNodes()
        {
            bool anyFlag4 = false;
            for (int i = 0; i < m_DirectoryInfo.Length; i++)
            {
                if ((m_DirectoryInfo[i].flags & 4u) != 0)
                {
                    anyFlag4 = true;
                    break;
                }
            }

            var selected = new List<Node>(m_DirectoryInfo.Length);
            for (int i = 0; i < m_DirectoryInfo.Length; i++)
            {
                var node = m_DirectoryInfo[i];
                bool include = anyFlag4
                    ? (node.flags & 4u) != 0
                    : !IsStreamingResourceNodePath(node.path);
                if (include)
                {
                    selected.Add(node);
                }
            }

            return selected.Count == m_DirectoryInfo.Length ? m_DirectoryInfo : selected.ToArray();
        }

        private static int FindBlockIndexForOffset(long[] uncompressedOffsets, StorageBlock[] blocksInfo, long targetOffset)
        {
            int lo = 0;
            int hi = uncompressedOffsets.Length - 1;
            int best = 0;
            while (lo <= hi)
            {
                int mid = lo + ((hi - lo) >> 1);
                long start = uncompressedOffsets[mid];
                if (start <= targetOffset)
                {
                    best = mid;
                    lo = mid + 1;
                }
                else
                {
                    hi = mid - 1;
                }
            }

            // Back up past any zero-length trailing blocks sharing the same start offset.
            while (best > 0 && uncompressedOffsets[best] == targetOffset && blocksInfo[best].uncompressedSize == 0)
            {
                best--;
            }

            return best;
        }

        private static bool IsStreamingResourceNodePath(string? nodePath)
        {
            if (string.IsNullOrEmpty(nodePath))
            {
                return false;
            }

            return nodePath.EndsWith(".resS", StringComparison.OrdinalIgnoreCase)
                || nodePath.EndsWith(".resource", StringComparison.OrdinalIgnoreCase);
        }

        public static bool TryBuildBlockOffsets(
            StorageBlock[] blocksInfo,
            out long[] compressedOffsets,
            out long[] uncompressedOffsets,
            out long totalCompressedSize,
            out long totalUncompressedSize)
        {
            return TryBuildBlockOffsets(blocksInfo, out compressedOffsets, out uncompressedOffsets,
                out totalCompressedSize, out totalUncompressedSize, allowUncompressedBlocksOver2GiB: false);
        }

        public static bool TryBuildBlockOffsets(
            StorageBlock[] blocksInfo,
            out long[] compressedOffsets,
            out long[] uncompressedOffsets,
            out long totalCompressedSize,
            out long totalUncompressedSize,
            bool allowUncompressedBlocksOver2GiB)
        {
            return TryBuildBlockOffsets(
                blocksInfo,
                out compressedOffsets,
                out uncompressedOffsets,
                out totalCompressedSize,
                out totalUncompressedSize,
                allowUncompressedBlocksOver2GiB,
                allowLazyLzmaBlocks: false);
        }

        internal static bool TryBuildBlockOffsets(
            StorageBlock[] blocksInfo,
            out long[] compressedOffsets,
            out long[] uncompressedOffsets,
            out long totalCompressedSize,
            out long totalUncompressedSize,
            bool allowUncompressedBlocksOver2GiB,
            bool allowLazyLzmaBlocks,
            bool allowRegisteredCodecs = false)
        {
            compressedOffsets = Array.Empty<long>();
            uncompressedOffsets = Array.Empty<long>();
            totalCompressedSize = 0;
            totalUncompressedSize = 0;

            if (blocksInfo == null || blocksInfo.Length == 0)
            {
                return false;
            }

            var compOffsets = new long[blocksInfo.Length];
            var uncompOffsets = new long[blocksInfo.Length];
            long runningCompressed = 0;
            long runningUncompressed = 0;

            for (int i = 0; i < blocksInfo.Length; i++)
            {
                var block = blocksInfo[i];
                var compressionType = (CompressionType)(block.flags & StorageBlockFlags.CompressionTypeMask);
                bool isLzmaAllowed = allowLazyLzmaBlocks
                    && compressionType == CompressionType.Lzma
                    && block.compressedSize >= 5
                    && block.compressedSize <= int.MaxValue
                    && block.uncompressedSize <= UnityFsBlockStream.MaxLazyLzmaBlockBytes;
                bool isRegisteredAllowed = allowRegisteredCodecs
                    && compressionType is not (CompressionType.None or CompressionType.Lzma or CompressionType.Lz4 or CompressionType.Lz4HC)
                    && block.compressedSize > 0
                    && block.compressedSize <= int.MaxValue
                    && block.uncompressedSize <= int.MaxValue;
                if (compressionType != CompressionType.None
                    && compressionType != CompressionType.Lz4
                    && compressionType != CompressionType.Lz4HC
                    && !isLzmaAllowed
                    && !isRegisteredAllowed)
                {
                    return false;
                }

                if ((block.compressedSize > int.MaxValue || block.uncompressedSize > int.MaxValue)
                    && !(allowUncompressedBlocksOver2GiB && compressionType == CompressionType.None))
                {
                    return false;
                }

                if (compressionType == CompressionType.None && block.compressedSize != block.uncompressedSize)
                {
                    return false;
                }

                long blockCompOffset = block.compressedOffset ?? runningCompressed;
                if (blockCompOffset < 0 || blockCompOffset > long.MaxValue - block.compressedSize || runningUncompressed > long.MaxValue - block.uncompressedSize)
                {
                    return false;
                }
                compOffsets[i] = blockCompOffset;
                uncompOffsets[i] = runningUncompressed;
                runningCompressed = Math.Max(runningCompressed, blockCompOffset + block.compressedSize);
                runningUncompressed += block.uncompressedSize;
            }

            compressedOffsets = compOffsets;
            uncompressedOffsets = uncompOffsets;
            totalCompressedSize = runningCompressed;
            totalUncompressedSize = runningUncompressed;
            return true;
        }

        private void ValidateBundleDecompressionLimits(FileReader reader, bool allowDeferredTotalLimit)
        {
            long totalUncompressed = 0;
            long? streamPos = reader.BaseStream.CanSeek ? reader.Position : null;
            for (int i = 0; i < m_BlocksInfo.Length; i++)
            {
                var block = m_BlocksInfo[i];
                var compressionType = (CompressionType)(block.flags & StorageBlockFlags.CompressionTypeMask);
                bool isStandardCompression = compressionType == CompressionType.None
                    || compressionType == CompressionType.Lzma
                    || compressionType == CompressionType.Lz4
                    || compressionType == CompressionType.Lz4HC;

                if ((isStandardCompression || hasExplicitLimits || block.uncompressedSize <= int.MaxValue)
                    && block.uncompressedSize > readerLimits.MaxBlockDecompressedBytes)
                {
                    throw AssetLimitViolation.Create(
                        AssetDiagnosticCode.DecompressLimitExceeded,
                        AssetOperationStage.Decompression,
                        $"Bundle storage block {i} uncompressed size {block.uncompressedSize} exceeds configured limit of {readerLimits.MaxBlockDecompressedBytes} bytes.",
                        reader.FullPath,
                        streamPos);
                }

                if (totalUncompressed > long.MaxValue - block.uncompressedSize)
                {
                    throw AssetLimitViolation.Create(
                        AssetDiagnosticCode.DecompressLimitExceeded,
                        AssetOperationStage.Decompression,
                        "Bundle total uncompressed size overflows 64-bit bounds.",
                        reader.FullPath,
                        streamPos);
                }

                totalUncompressed += block.uncompressedSize;
            }

            TotalUncompressedBytes = totalUncompressed;

            if ((!allowDeferredTotalLimit || hasExplicitLimits) && totalUncompressed > readerLimits.MaxBundleTotalDecompressedBytes)
            {
                throw AssetLimitViolation.Create(
                    AssetDiagnosticCode.DecompressLimitExceeded,
                    AssetOperationStage.Decompression,
                    $"Bundle total uncompressed size {totalUncompressed} exceeds configured limit of {readerLimits.MaxBundleTotalDecompressedBytes} bytes.",
                    reader.FullPath,
                    streamPos);
            }
        }

        internal static void ValidateLz4BlockBounds(uint compressedSize, uint uncompressedSize)
        {
            if (compressedSize > int.MaxValue || uncompressedSize > int.MaxValue)
            {
                throw new InvalidDataException($"LZ4 block size exceeds buffer limit (compressed {compressedSize}, uncompressed {uncompressedSize}).");
            }
            if (uncompressedSize > 0 && compressedSize == 0)
            {
                throw new InvalidDataException($"LZ4 block declares {uncompressedSize} uncompressed bytes with 0 compressed bytes.");
            }
            // Mathematically an LZ4 block cannot expand beyond 255x its compressed length plus minimal overhead.
            long maxPossibleUncompressed = (long)compressedSize * 256L + 64L;
            if (uncompressedSize > maxPossibleUncompressed)
            {
                throw new InvalidDataException($"LZ4 block uncompressed size {uncompressedSize} exceeds maximum possible expansion for {compressedSize} compressed bytes.");
            }
        }

        private bool TryReadBlocksParallel(EndianBinaryReader reader, Stream blocksStream)
        {
            int blockCount = m_BlocksInfo.Length;
            if (blockCount < MinParallelBlockCount)
            {
                return false;
            }

            if (!TryBuildBlockOffsets(
                m_BlocksInfo,
                out var compressedOffsets,
                out var uncompressedOffsets,
                out var totalCompressedSize,
                out var totalUncompressedSize,
                allowUncompressedBlocksOver2GiB: false,
                allowLazyLzmaBlocks: false,
                allowRegisteredCodecs: true))
            {
                return false;
            }

            if (totalUncompressedSize <= 0)
            {
                return false;
            }

            var sourceStream = reader.BaseStream;
            if (!sourceStream.CanSeek)
            {
                return false;
            }

            long baseCompressedOffset = reader.Position;
            if (baseCompressedOffset < 0)
            {
                return false;
            }

            long sourceLength = sourceStream.Length;
            if (baseCompressedOffset > sourceLength - totalCompressedSize)
            {
                return false;
            }

            for (int i = 0; i < blockCount; i++)
            {
                var blockInfo = m_BlocksInfo[i];
                var compressionType = (CompressionType)(blockInfo.flags & StorageBlockFlags.CompressionTypeMask);
                if (compressionType == CompressionType.Lz4 || compressionType == CompressionType.Lz4HC)
                {
                    ValidateLz4BlockBounds(blockInfo.compressedSize, blockInfo.uncompressedSize);
                }
                else if (compressionType == CompressionType.None && blockInfo.compressedSize != blockInfo.uncompressedSize)
                {
                    return false;
                }
            }

            CentralFileHandlePool.HandleLease srcLease = default;
            SharedFileHandle? srcPinnedRef = null;
            SafeFileHandle? srcHandle = null;
            long srcFileBaseOffset = 0;
            string? srcFilePath = null;
            byte[]? srcBuffer = null;
            long srcBufferBaseOffset = 0;
            long srcBufferAvailable = 0;
            byte[]? rentedSrcBuffer = null;

            if (sourceStream is FileStream srcFileStream)
            {
                srcHandle = srcFileStream.SafeFileHandle;
                srcFileBaseOffset = baseCompressedOffset;
                srcFilePath = srcFileStream.Name;
            }
            else if (sourceStream is SubStream srcSubStream && srcSubStream.SharedHandle != null)
            {
                srcFileBaseOffset = CheckedAdd(srcSubStream.Offset, baseCompressedOffset, "parallel source base offset");
                srcFilePath = srcSubStream.FilePath;
                if (srcSubStream.SharedHandle.TryAcquireLease(out srcLease))
                {
                    srcHandle = srcLease.Handle;
                }
                else
                {
                    srcPinnedRef = srcSubStream.SharedHandle.AddRef();
                    srcHandle = srcPinnedRef.SafeFileHandle;
                }
            }
            else if (sourceStream is IDirectHandleLeaseSource srcLeaseSource
                && srcLeaseSource.TryAcquireDirectHandleLease(baseCompressedOffset, out srcLease, out long leasedBaseOffset))
            {
                srcHandle = srcLease.Handle;
                srcFileBaseOffset = leasedBaseOffset;
                srcFilePath = UnityFsBlockStream.TryGetSourceFilePath(sourceStream);
            }
            else if (sourceStream is MemoryStream srcMemStream)
            {
                if (srcMemStream.TryGetBuffer(out ArraySegment<byte> srcSeg) && srcSeg.Array != null)
                {
                    srcBuffer = srcSeg.Array;
                    srcBufferBaseOffset = srcSeg.Offset + baseCompressedOffset;
                    srcBufferAvailable = Math.Max(0L, srcMemStream.Length - baseCompressedOffset);
                }
                else if (totalCompressedSize <= int.MaxValue)
                {
                    long available = Math.Max(0L, srcMemStream.Length - baseCompressedOffset);
                    int toRead = (int)Math.Min(totalCompressedSize, available);
                    rentedSrcBuffer = BigArrayPool<byte>.Shared.Rent(Math.Max(1, toRead));
                    srcMemStream.Position = baseCompressedOffset;
                    int totalRead = 0;
                    while (totalRead < toRead)
                    {
                        int r = srcMemStream.Read(rentedSrcBuffer, totalRead, toRead - totalRead);
                        if (r <= 0)
                        {
                            break;
                        }
                        totalRead += r;
                    }
                    srcBuffer = rentedSrcBuffer;
                    srcBufferBaseOffset = 0;
                    srcBufferAvailable = totalRead;
                }
                else
                {
                    return false;
                }
            }
            else
            {
                return false;
            }

            try
            {
                byte[]? dstBuffer = null;
                int dstBufferBaseOffset = 0;
                SafeFileHandle? dstHandle = null;

                if (blocksStream is MemoryStream dstMemStream)
                {
                    if (totalUncompressedSize > int.MaxValue || dstMemStream.Position != 0)
                    {
                        return false;
                    }

                    dstMemStream.SetLength(totalUncompressedSize);
                    if (!dstMemStream.TryGetBuffer(out ArraySegment<byte> dstSeg) || dstSeg.Array == null)
                    {
                        return false;
                    }

                    dstBuffer = dstSeg.Array;
                    dstBufferBaseOffset = dstSeg.Offset;
                }
                else if (blocksStream is FileStream dstFileStream)
                {
                    if (dstFileStream.Position != 0)
                    {
                        return false;
                    }

                    dstFileStream.Flush();
                    if (baseCompressedOffset <= sourceLength - totalCompressedSize)
                    {
                        dstFileStream.SetLength(totalUncompressedSize);
                    }
                    dstHandle = dstFileStream.SafeFileHandle;
                }
                else
                {
                    return false;
                }

                var blocksInfo = m_BlocksInfo;
                var blockExceptions = new Exception?[blockCount];
                int maxParallel = Math.Max(1, Math.Min(Environment.ProcessorCount, blockCount));
                StorageIoProfile ioProfile = StorageVolumeProfiler.GetProfileForPath(srcFilePath, isCompressed: true);
                if (srcHandle != null)
                {
                    maxParallel = Math.Max(1, Math.Min(maxParallel, ioProfile.MaxConcurrentReads));
                }

                int maxRegionBytes = ioProfile.MaxCoalescedRegionBytes;
                MemoryLease? decompressionLease = null;
                if (memoryBudget != null)
                {
                    maxParallel = Math.Max(1, Math.Min(maxParallel, memoryBudget.EffectiveMaxCpuConcurrency));
                }

                maxParallel = GlobalWorkloadCoordinator.Default.GetRecommendedDegreeOfParallelism(
                    WorkloadKind.CpuBound,
                    WorkloadPriority.Normal,
                    maxParallel);

                if (memoryBudget != null)
                {
                    long maxSingleBlockBytes = 0;
                    for (int i = 0; i < blockCount; i++)
                    {
                        long blockWorking = (long)blocksInfo[i].compressedSize + blocksInfo[i].uncompressedSize;
                        if (blockWorking > maxSingleBlockBytes)
                        {
                            maxSingleBlockBytes = blockWorking;
                        }
                    }

                    long effectiveCap = memoryBudget.GetEffectiveCategoryCapBytes(MemoryBudgetCategory.Decompression);
                    if (dstBuffer == null && maxSingleBlockBytes > 0)
                    {
                        int budgetParallel = (int)Math.Clamp(effectiveCap / maxSingleBlockBytes, 1L, maxParallel);
                        maxParallel = Math.Min(maxParallel, budgetParallel);
                    }

                    long perWorkerRegionCap = Math.Max(64L * 1024L, effectiveCap / Math.Max(1, maxParallel));
                    maxRegionBytes = (int)Math.Clamp(Math.Min(maxRegionBytes, perWorkerRegionCap), 64L * 1024L, int.MaxValue);

                    long leaseBytes = dstBuffer != null
                        ? Math.Min(totalUncompressedSize, effectiveCap)
                        : Math.Min(maxSingleBlockBytes * maxParallel, effectiveCap);
                    if (leaseBytes > 0)
                    {
                        decompressionLease = memoryBudget.Acquire(leaseBytes, MemoryBudgetCategory.Decompression);
                    }
                }

                int[] sortedIndices = new int[blockCount];
                CoalescedBlockRegion[] regions;
                if (srcHandle != null)
                {
                    for (int i = 0; i < blockCount; i++)
                    {
                        sortedIndices[i] = i;
                    }
                    Array.Sort(sortedIndices, (a, b) => compressedOffsets[a].CompareTo(compressedOffsets[b]));

                    var regionList = new List<CoalescedBlockRegion>(blockCount);
                    int rIdx = 0;
                    while (rIdx < blockCount)
                    {
                        int firstIdx = sortedIndices[rIdx];
                        var firstBlock = blocksInfo[firstIdx];
                        var firstType = (CompressionType)(firstBlock.flags & StorageBlockFlags.CompressionTypeMask);
                        long regionStart = compressedOffsets[firstIdx];
                        long regionEnd = CheckedAdd(regionStart, firstBlock.compressedSize, "parallel region end");
                        int groupEnd = rIdx;
                        bool directToDst = false;

                        if (dstBuffer != null && firstType == CompressionType.None)
                        {
                            if (firstBlock.compressedSize > 0
                                && firstBlock.compressedSize == firstBlock.uncompressedSize)
                            {
                                long regionUncompEnd = CheckedAdd(uncompressedOffsets[firstIdx], firstBlock.uncompressedSize, "parallel region uncompressed end");
                                while (groupEnd + 1 < blockCount)
                                {
                                    int nextIdx = sortedIndices[groupEnd + 1];
                                    var nextBlock = blocksInfo[nextIdx];
                                    var nextType = (CompressionType)(nextBlock.flags & StorageBlockFlags.CompressionTypeMask);
                                    if (nextType != CompressionType.None
                                        || nextBlock.compressedSize == 0
                                        || nextBlock.compressedSize != nextBlock.uncompressedSize)
                                    {
                                        break;
                                    }

                                    long nextStart = compressedOffsets[nextIdx];
                                    long nextUncompStart = uncompressedOffsets[nextIdx];
                                    long nextEnd = CheckedAdd(nextStart, nextBlock.compressedSize, "parallel next block end");
                                    long span = nextEnd - regionStart;
                                    if (nextStart != regionEnd
                                        || nextUncompStart != regionUncompEnd
                                        || span > maxRegionBytes
                                        || span > int.MaxValue)
                                    {
                                        break;
                                    }

                                    regionEnd = nextEnd;
                                    regionUncompEnd = CheckedAdd(nextUncompStart, nextBlock.uncompressedSize, "parallel next uncompressed end");
                                    groupEnd++;
                                }

                                directToDst = groupEnd > rIdx;
                            }
                        }
                        else
                        {
                            bool firstCoalescable = firstBlock.compressedSize > 0
                                && (firstType != CompressionType.None || firstBlock.compressedSize <= maxRegionBytes);

                            if (firstCoalescable)
                            {
                                while (groupEnd + 1 < blockCount)
                                {
                                    int nextIdx = sortedIndices[groupEnd + 1];
                                    var nextBlock = blocksInfo[nextIdx];
                                    var nextType = (CompressionType)(nextBlock.flags & StorageBlockFlags.CompressionTypeMask);
                                    if (nextBlock.compressedSize == 0
                                        || (nextType == CompressionType.None && (dstBuffer != null || nextBlock.compressedSize > maxRegionBytes)))
                                    {
                                        break;
                                    }

                                    long nextStart = compressedOffsets[nextIdx];
                                    long nextEnd = CheckedAdd(nextStart, nextBlock.compressedSize, "parallel next block end");
                                    long gap = nextStart - regionEnd;
                                    long span = nextEnd - regionStart;
                                    if (gap < 0 || gap > ioProfile.CoalesceGapBytes || span > maxRegionBytes || span > int.MaxValue)
                                    {
                                        break;
                                    }

                                    regionEnd = nextEnd;
                                    groupEnd++;
                                }
                            }
                        }

                        int count = groupEnd - rIdx + 1;
                        int regionLen = count > 1 ? CheckedToInt32(CheckedSub(regionEnd, regionStart, "parallel region length"), "parallel region length") : 0;
                        regionList.Add(new CoalescedBlockRegion(rIdx, count, regionStart, regionLen, directToDst));
                        rIdx = groupEnd + 1;
                    }

                    regions = regionList.ToArray();
                    maxParallel = Math.Max(1, Math.Min(maxParallel, regions.Length));
                }
                else
                {
                    regions = Array.Empty<CoalescedBlockRegion>();
                }

                var parallelOptions = new ParallelOptions
                {
                    MaxDegreeOfParallelism = maxParallel
                };

                try
                {
                    if (srcHandle != null)
                    {
                        ParallelBlockScratch ProcessRegion(int regionIdx, ParallelLoopState? loopState, ParallelBlockScratch scratch)
                        {
                            var region = regions[regionIdx];
                            int currentBlockIndex = sortedIndices[region.StartPos];
                            try
                            {
                                if (region.Count > 1 && region.DirectToDst)
                                {
                                    long firstUncompOffset = uncompressedOffsets[currentBlockIndex];
                                    Span<byte> destSpan = dstBuffer!.AsSpan(
                                        CheckedToInt32(CheckedAdd(dstBufferBaseOffset, firstUncompOffset, "destination buffer offset"), "destination buffer offset"),
                                        region.Length);
                                    ReadExactRandomAccessForCopy(
                                        srcHandle,
                                        destSpan,
                                        CheckedAdd(srcFileBaseOffset, region.OffsetFromBase, "region read offset"));

                                    if (encryptUncompressedBlocks && blockTransform != null)
                                    {
                                        for (int offset = 0; offset < region.Count; offset++)
                                        {
                                            int i = sortedIndices[region.StartPos + offset];
                                            currentBlockIndex = i;
                                            var blockInfo = blocksInfo[i];
                                            Span<byte> blockSpan = dstBuffer.AsSpan(
                                                CheckedToInt32(CheckedAdd(dstBufferBaseOffset, uncompressedOffsets[i], "block buffer offset"), "block buffer offset"),
                                                (int)blockInfo.uncompressedSize);
                                            blockTransform.TransformInPlace(blockSpan, i);
                                        }
                                    }
                                }
                                else if (region.Count > 1)
                                {
                                    byte[] regionBuf = scratch.EnsureCompressedBuffer(region.Length);
                                    ReadExactRandomAccess(srcHandle, regionBuf.AsSpan(0, region.Length), CheckedAdd(srcFileBaseOffset, region.OffsetFromBase, "region read offset"));

                                    for (int offset = 0; offset < region.Count; offset++)
                                    {
                                        int i = sortedIndices[region.StartPos + offset];
                                        currentBlockIndex = i;
                                        var blockInfo = blocksInfo[i];
                                        var compressionType = (CompressionType)(blockInfo.flags & StorageBlockFlags.CompressionTypeMask);
                                        int compressedSize = (int)blockInfo.compressedSize;
                                        int uncompressedSize = (int)blockInfo.uncompressedSize;
                                        int sliceStart = CheckedToInt32(CheckedSub(compressedOffsets[i], region.OffsetFromBase, "region slice offset"), "region slice offset");
                                        long uncompOffset = uncompressedOffsets[i];

                                        Span<byte> compSpan = regionBuf.AsSpan(sliceStart, compressedSize);
                                        if (compressionType == CompressionType.None)
                                        {
                                            if (compressedSize == 0)
                                            {
                                                continue;
                                            }
                                            if (encryptUncompressedBlocks && blockTransform != null)
                                            {
                                                blockTransform.TransformInPlace(compSpan, i);
                                            }
                                            if (dstBuffer != null)
                                            {
                                                compSpan.CopyTo(dstBuffer.AsSpan(dstBufferBaseOffset + (int)uncompOffset, uncompressedSize));
                                            }
                                            else
                                            {
                                                RandomAccess.Write(dstHandle!, compSpan, uncompOffset);
                                            }
                                        }
                                        else
                                        {
                                            blockTransform?.TransformInPlace(compSpan, i);
                                            if (dstBuffer != null)
                                            {
                                                Span<byte> destSpan = dstBuffer.AsSpan(dstBufferBaseOffset + (int)uncompOffset, uncompressedSize);
                                                DecompressCompressedBlock((int)compressionType, compressionType, compSpan, destSpan);
                                            }
                                            else
                                            {
                                                byte[] uncompBuf = scratch.EnsureUncompressedBuffer(uncompressedSize);
                                                Span<byte> destSpan = uncompBuf.AsSpan(0, uncompressedSize);
                                                DecompressCompressedBlock((int)compressionType, compressionType, compSpan, destSpan);
                                                RandomAccess.Write(dstHandle!, destSpan, uncompOffset);
                                            }
                                        }
                                    }
                                }
                                else
                                {
                                    int i = currentBlockIndex;
                                    var blockInfo = blocksInfo[i];
                                    var compressionType = (CompressionType)(blockInfo.flags & StorageBlockFlags.CompressionTypeMask);
                                    int compressedSize = (int)blockInfo.compressedSize;
                                    int uncompressedSize = (int)blockInfo.uncompressedSize;
                                    long compOffset = compressedOffsets[i];
                                    long uncompOffset = uncompressedOffsets[i];

                                    if (compressionType == CompressionType.None)
                                    {
                                        if (compressedSize == 0)
                                        {
                                            return scratch;
                                        }

                                        if (encryptUncompressedBlocks && blockTransform != null)
                                        {
                                            if (dstBuffer != null)
                                            {
                                                Span<byte> destSpan = dstBuffer.AsSpan(dstBufferBaseOffset + (int)uncompOffset, uncompressedSize);
                                                ReadExactRandomAccessForCopy(srcHandle, destSpan, CheckedAdd(srcFileBaseOffset, compOffset, "block read offset"));
                                                blockTransform.TransformInPlace(destSpan, i);
                                            }
                                            else
                                            {
                                                byte[] uncompBuf = scratch.EnsureUncompressedBuffer(uncompressedSize);
                                                Span<byte> destSpan = uncompBuf.AsSpan(0, uncompressedSize);
                                                ReadExactRandomAccessForCopy(srcHandle, destSpan, CheckedAdd(srcFileBaseOffset, compOffset, "block read offset"));
                                                blockTransform.TransformInPlace(destSpan, i);
                                                RandomAccess.Write(dstHandle!, destSpan, uncompOffset);
                                            }
                                        }
                                        else if (dstBuffer != null)
                                        {
                                            Span<byte> destSpan = dstBuffer.AsSpan(dstBufferBaseOffset + (int)uncompOffset, uncompressedSize);
                                            ReadExactRandomAccessForCopy(srcHandle, destSpan, CheckedAdd(srcFileBaseOffset, compOffset, "block read offset"));
                                        }
                                        else
                                        {
                                            int chunkSize = Math.Min(compressedSize, 1024 * 1024);
                                            byte[] chunkBuf = scratch.EnsureCompressedBuffer(chunkSize);
                                            int remaining = compressedSize;
                                            long readOffset = CheckedAdd(srcFileBaseOffset, compOffset, "block read offset");
                                            long writeOffset = uncompOffset;
                                            while (remaining > 0)
                                            {
                                                int toRead = Math.Min(chunkBuf.Length, remaining);
                                                int read = RandomAccess.Read(srcHandle, chunkBuf.AsSpan(0, toRead), readOffset);
                                                if (read <= 0)
                                                {
                                                    throw new EndOfStreamException($"Unexpected end of bundle stream while copying uncompressed block: {remaining} bytes remaining.");
                                                }
                                                RandomAccess.Write(dstHandle!, chunkBuf.AsSpan(0, read), writeOffset);
                                                readOffset += read;
                                                writeOffset += read;
                                                remaining -= read;
                                            }
                                        }
                                    }
                                    else
                                    {
                                        byte[] compBuf = scratch.EnsureCompressedBuffer(compressedSize);
                                        Span<byte> compSpan = compBuf.AsSpan(0, compressedSize);
                                        ReadExactRandomAccess(srcHandle, compSpan, CheckedAdd(srcFileBaseOffset, compOffset, "block read offset"));
                                        blockTransform?.TransformInPlace(compSpan, i);

                                        if (dstBuffer != null)
                                        {
                                            Span<byte> destSpan = dstBuffer.AsSpan(dstBufferBaseOffset + (int)uncompOffset, uncompressedSize);
                                            DecompressCompressedBlock((int)compressionType, compressionType, compSpan, destSpan);
                                        }
                                        else
                                        {
                                            byte[] uncompBuf = scratch.EnsureUncompressedBuffer(uncompressedSize);
                                            Span<byte> destSpan = uncompBuf.AsSpan(0, uncompressedSize);
                                            DecompressCompressedBlock((int)compressionType, compressionType, compSpan, destSpan);
                                            RandomAccess.Write(dstHandle!, destSpan, uncompOffset);
                                        }
                                    }
                                }
                            }
                            catch (Exception ex)
                            {
                                blockExceptions[currentBlockIndex] = ex;
                                loopState?.Break();
                            }

                            return scratch;
                        }

                        if (maxParallel <= 1 || regions.Length <= 1)
                        {
                            using var scratch = new ParallelBlockScratch();
                            for (int regionIdx = 0; regionIdx < regions.Length; regionIdx++)
                            {
                                ProcessRegion(regionIdx, loopState: null, scratch);
                                var region = regions[regionIdx];
                                bool regionFailed = false;
                                for (int offset = 0; offset < region.Count; offset++)
                                {
                                    if (blockExceptions[sortedIndices[region.StartPos + offset]] != null)
                                    {
                                        regionFailed = true;
                                        break;
                                    }
                                }
                                if (regionFailed)
                                {
                                    break;
                                }
                            }
                        }
                        else
                        {
                            Parallel.For<ParallelBlockScratch>(
                                0,
                                regions.Length,
                                parallelOptions,
                                () => new ParallelBlockScratch(),
                                (regionIdx, loopState, scratch) => ProcessRegion(regionIdx, loopState, scratch),
                                scratch => scratch.Dispose());
                        }
                    }
                    else
                    {
                        ParallelBlockScratch ProcessMemoryBlock(int i, ParallelLoopState? loopState, ParallelBlockScratch scratch)
                        {
                            try
                            {
                                var blockInfo = blocksInfo[i];
                                var compressionType = (CompressionType)(blockInfo.flags & StorageBlockFlags.CompressionTypeMask);
                                int compressedSize = (int)blockInfo.compressedSize;
                                int uncompressedSize = (int)blockInfo.uncompressedSize;
                                long compOffset = compressedOffsets[i];
                                long uncompOffset = uncompressedOffsets[i];

                                if (compressionType == CompressionType.None)
                                {
                                    if (compressedSize == 0)
                                    {
                                        return scratch;
                                    }

                                    if (compOffset > srcBufferAvailable - compressedSize)
                                    {
                                        int available = (int)Math.Max(0L, srcBufferAvailable - compOffset);
                                        throw new EndOfStreamException($"Unexpected end of bundle stream while copying uncompressed block: {compressedSize - available} bytes remaining.");
                                    }

                                    ReadOnlySpan<byte> srcSpan = srcBuffer!.AsSpan((int)(srcBufferBaseOffset + compOffset), compressedSize);
                                    if (encryptUncompressedBlocks && blockTransform != null)
                                    {
                                        if (dstBuffer != null)
                                        {
                                            Span<byte> destSpan = dstBuffer.AsSpan(dstBufferBaseOffset + (int)uncompOffset, uncompressedSize);
                                            srcSpan.CopyTo(destSpan);
                                            blockTransform.TransformInPlace(destSpan, i);
                                        }
                                        else
                                        {
                                            byte[] uncompBuf = scratch.EnsureUncompressedBuffer(uncompressedSize);
                                            Span<byte> destSpan = uncompBuf.AsSpan(0, uncompressedSize);
                                            srcSpan.CopyTo(destSpan);
                                            blockTransform.TransformInPlace(destSpan, i);
                                            RandomAccess.Write(dstHandle!, destSpan, uncompOffset);
                                        }
                                    }
                                    else if (dstBuffer != null)
                                    {
                                        srcSpan.CopyTo(dstBuffer.AsSpan(dstBufferBaseOffset + (int)uncompOffset, uncompressedSize));
                                    }
                                    else
                                    {
                                        RandomAccess.Write(dstHandle!, srcSpan, uncompOffset);
                                    }
                                }
                                else
                                {
                                    if (compOffset > srcBufferAvailable - compressedSize)
                                    {
                                        int actualRead = (int)Math.Max(0L, srcBufferAvailable - compOffset);
                                        throw new EndOfStreamException($"Unexpected end of bundle stream: expected {compressedSize} bytes, read {actualRead} bytes.");
                                    }

                                    ReadOnlySpan<byte> compressedSpan;
                                    if (blockTransform != null)
                                    {
                                        byte[] compBuf = scratch.EnsureCompressedBuffer(compressedSize);
                                        Span<byte> compSpan = compBuf.AsSpan(0, compressedSize);
                                        srcBuffer!.AsSpan((int)(srcBufferBaseOffset + compOffset), compressedSize).CopyTo(compSpan);
                                        blockTransform.TransformInPlace(compSpan, i);
                                        compressedSpan = compSpan;
                                    }
                                    else
                                    {
                                        compressedSpan = srcBuffer!.AsSpan((int)(srcBufferBaseOffset + compOffset), compressedSize);
                                    }

                                    if (dstBuffer != null)
                                    {
                                        Span<byte> destSpan = dstBuffer.AsSpan(dstBufferBaseOffset + (int)uncompOffset, uncompressedSize);
                                        DecompressCompressedBlock((int)compressionType, compressionType, compressedSpan, destSpan);
                                    }
                                    else
                                    {
                                        byte[] uncompBuf = scratch.EnsureUncompressedBuffer(uncompressedSize);
                                        Span<byte> destSpan = uncompBuf.AsSpan(0, uncompressedSize);
                                        DecompressCompressedBlock((int)compressionType, compressionType, compressedSpan, destSpan);
                                        RandomAccess.Write(dstHandle!, destSpan, uncompOffset);
                                    }
                                }
                            }
                            catch (Exception ex)
                            {
                                blockExceptions[i] = ex;
                                loopState?.Break();
                            }

                            return scratch;
                        }

                        if (maxParallel <= 1 || blockCount <= 1)
                        {
                            using var scratch = new ParallelBlockScratch();
                            for (int i = 0; i < blockCount; i++)
                            {
                                ProcessMemoryBlock(i, loopState: null, scratch);
                                if (blockExceptions[i] != null)
                                {
                                    break;
                                }
                            }
                        }
                        else
                        {
                            Parallel.For<ParallelBlockScratch>(
                                0,
                                blockCount,
                                parallelOptions,
                                () => new ParallelBlockScratch(),
                                (i, loopState, scratch) => ProcessMemoryBlock(i, loopState, scratch),
                                scratch => scratch.Dispose());
                        }
                    }
                }
                finally
                {
                    decompressionLease?.Dispose();
                }

                for (int i = 0; i < blockCount; i++)
                {
                    var ex = blockExceptions[i];
                    if (ex != null)
                    {
                        ExceptionDispatchInfo.Capture(ex).Throw();
                    }
                }

                reader.Position = CheckedAdd(baseCompressedOffset, totalCompressedSize, "bundle compressed end offset");
                blocksStream.Position = 0;
                return true;
            }
            finally
            {
                srcLease.Dispose();
                srcPinnedRef?.Release();
                if (rentedSrcBuffer != null)
                {
                    BigArrayPool<byte>.Shared.Return(rentedSrcBuffer);
                }
            }
        }

        private readonly record struct CoalescedBlockRegion(int StartPos, int Count, long OffsetFromBase, int Length, bool DirectToDst = false);

        private static void EnsureBufferCapacity(ref byte[]? buffer, int minSize)
        {
            if (buffer == null || buffer.Length < minSize)
            {
                if (buffer != null)
                {
                    var old = buffer;
                    buffer = null;
                    BigArrayPool<byte>.Shared.Return(old);
                }
                buffer = BigArrayPool<byte>.Shared.Rent(Math.Max(1, minSize));
            }
        }

        private static void ScatterBlockToSelectedNodes(
            long blockStart,
            int uncompressedSize,
            ReadOnlySpan<byte> blockData,
            List<Node> selectedNodes,
            byte[][] nodeBuffers)
        {
            long blockEnd = CheckedAdd(blockStart, uncompressedSize, "scatter block end offset");
            for (int n = 0; n < selectedNodes.Count; n++)
            {
                var node = selectedNodes[n];
                if (node.size == 0)
                {
                    continue;
                }

                long nodeStart = node.offset;
                long nodeEnd = CheckedAdd(nodeStart, node.size, "scatter node end offset");
                if (nodeEnd <= blockStart || nodeStart >= blockEnd)
                {
                    continue;
                }

                long overlapStart = Math.Max(blockStart, nodeStart);
                long overlapEnd = Math.Min(blockEnd, nodeEnd);
                int copyLen = (int)(overlapEnd - overlapStart);
                if (copyLen > 0)
                {
                    blockData.Slice((int)(overlapStart - blockStart), copyLen)
                        .CopyTo(nodeBuffers[n].AsSpan((int)(overlapStart - nodeStart), copyLen));
                }
            }
        }

        private static void ReadExactRandomAccess(SafeFileHandle handle, Span<byte> destination, long fileOffset)
        {
            int totalRead = 0;
            int count = destination.Length;
            while (totalRead < count)
            {
                int read = RandomAccess.Read(handle, destination.Slice(totalRead), fileOffset + totalRead);
                if (read <= 0)
                {
                    throw new EndOfStreamException($"Unexpected end of bundle stream: expected {count} bytes, read {totalRead} bytes.");
                }
                totalRead += read;
            }
        }

        private static void ReadExactRandomAccessForCopy(SafeFileHandle handle, Span<byte> destination, long fileOffset)
        {
            int totalRead = 0;
            int count = destination.Length;
            while (totalRead < count)
            {
                int read = RandomAccess.Read(handle, destination.Slice(totalRead), fileOffset + totalRead);
                if (read <= 0)
                {
                    throw new EndOfStreamException($"Unexpected end of bundle stream while copying uncompressed block: {count - totalRead} bytes remaining.");
                }
                totalRead += read;
            }
        }

        private sealed class ParallelBlockScratch : IDisposable
        {
            private byte[]? compressedBuffer;
            private byte[]? uncompressedBuffer;

            public byte[] EnsureCompressedBuffer(int minSize)
            {
                int required = Math.Max(1, minSize);
                if (compressedBuffer == null || compressedBuffer.Length < required)
                {
                    if (compressedBuffer != null)
                    {
                        var old = compressedBuffer;
                        compressedBuffer = null;
                        BigArrayPool<byte>.Shared.Return(old);
                    }
                    compressedBuffer = BigArrayPool<byte>.Shared.Rent(required);
                }
                return compressedBuffer;
            }

            public byte[] EnsureUncompressedBuffer(int minSize)
            {
                int required = Math.Max(1, minSize);
                if (uncompressedBuffer == null || uncompressedBuffer.Length < required)
                {
                    if (uncompressedBuffer != null)
                    {
                        var old = uncompressedBuffer;
                        uncompressedBuffer = null;
                        BigArrayPool<byte>.Shared.Return(old);
                    }
                    uncompressedBuffer = BigArrayPool<byte>.Shared.Rent(required);
                }
                return uncompressedBuffer;
            }

            public void Dispose()
            {
                if (compressedBuffer != null)
                {
                    var old = compressedBuffer;
                    compressedBuffer = null;
                    BigArrayPool<byte>.Shared.Return(old);
                }
                if (uncompressedBuffer != null)
                {
                    var old = uncompressedBuffer;
                    uncompressedBuffer = null;
                    BigArrayPool<byte>.Shared.Return(old);
                }
            }
        }

        private PooledByteBuffer? RentScratchBuffer(int size, MemoryBudgetCategory category, bool allowBlocking = true)
        {
            if (size <= 0)
            {
                return null;
            }

            if (memoryBudget != null && size <= memoryBudget.GetEffectiveCategoryCapBytes(category))
            {
                if (allowBlocking)
                {
                    return memoryBudget.RentBuffer(size, category);
                }

                // Secondary scratch buffers acquired while already holding a primary lease must never
                // block on another lease, preventing self-deadlock (MaxMemoryConcurrentLeases == 1) and
                // multi-worker hold-and-wait deadlocks under tight budgets.
                if (memoryBudget.TryRentBuffer(size, out var secondaryBuffer, category) && secondaryBuffer != null)
                {
                    return secondaryBuffer;
                }
            }

            return PooledByteBuffer.Rent(size, tracker: null, category: category);
        }

        private void ReadBlocksSequential(EndianBinaryReader reader, Stream blocksStream)
        {
            long dataStart = reader.Position;
            byte[]? compressedBuffer = null;
            byte[]? uncompressedBuffer = null;
            MemoryLease? decompressionLease = null;
            if (memoryBudget != null && m_BlocksInfo.Length > 0)
            {
                long maxBlockWorking = 0;
                for (int i = 0; i < m_BlocksInfo.Length; i++)
                {
                    long working = (long)m_BlocksInfo[i].compressedSize + m_BlocksInfo[i].uncompressedSize;
                    if (working > maxBlockWorking)
                    {
                        maxBlockWorking = working;
                    }
                }

                long effectiveCap = memoryBudget.GetEffectiveCategoryCapBytes(MemoryBudgetCategory.Decompression);
                long desiredBytes = blocksStream is MemoryStream
                    ? Math.Min(Math.Max(TotalUncompressedBytes, maxBlockWorking), effectiveCap)
                    : Math.Min(maxBlockWorking, effectiveCap);
                if (desiredBytes > 0)
                {
                    decompressionLease = memoryBudget.Acquire(desiredBytes, MemoryBudgetCategory.Decompression);
                }
            }
            try
            {
                for (int blockIndex = 0; blockIndex < m_BlocksInfo.Length; blockIndex++)
                {
                    var blockInfo = m_BlocksInfo[blockIndex];
                    if (TuanjieDetector.HasUnityCnBlockEncryptionFlag(blockInfo.flags))
                    {
                        throw new NotSupportedException($"UnityFS storage block uses Tuanjie/UnityCN block encryption flag (0x{(uint)blockInfo.flags:X}) and requires a matching decryption key or adapter.");
                    }
                    if (blockInfo.compressedOffset is long offset)
                        reader.Position = CheckedAdd(dataStart, offset, "sequential block offset");
                    var compressionType = (CompressionType)(blockInfo.flags & StorageBlockFlags.CompressionTypeMask);
                    switch (compressionType)
                    {
                        case CompressionType.None:
                            {
                                if (encryptUncompressedBlocks && blockTransform != null)
                                {
                                    if (blockInfo.compressedSize > int.MaxValue)
                                    {
                                        throw new InvalidDataException($"Encrypted uncompressed block size {blockInfo.compressedSize} exceeds buffer limit.");
                                    }
                                    int rawSize = (int)blockInfo.compressedSize;
                                    if (rawSize > 0)
                                    {
                                        if (uncompressedBuffer == null || uncompressedBuffer.Length < rawSize)
                                        {
                                            if (uncompressedBuffer != null)
                                            {
                                                var oldBuffer = uncompressedBuffer;
                                                uncompressedBuffer = null;
                                                BigArrayPool<byte>.Shared.Return(oldBuffer);
                                            }
                                            uncompressedBuffer = BigArrayPool<byte>.Shared.Rent(rawSize);
                                        }
                                        ReadExact(reader, uncompressedBuffer, rawSize);
                                        blockTransform.TransformInPlace(uncompressedBuffer.AsSpan(0, rawSize), blockIndex);
                                        blocksStream.Write(uncompressedBuffer, 0, rawSize);
                                    }
                                }
                                else
                                {
                                    CopyExact(reader.BaseStream, blocksStream, blockInfo.compressedSize);
                                }
                                break;
                            }
                        case CompressionType.Lzma:
                            {
                                if (blockTransform != null)
                                {
                                    if (blockInfo.compressedSize > int.MaxValue)
                                    {
                                        throw new InvalidDataException($"Encrypted LZMA block size {blockInfo.compressedSize} exceeds buffer limit.");
                                    }
                                    int compressedSize = (int)blockInfo.compressedSize;
                                    if (compressedBuffer == null || compressedBuffer.Length < compressedSize)
                                    {
                                        if (compressedBuffer != null)
                                        {
                                            var oldBuffer = compressedBuffer;
                                            compressedBuffer = null;
                                            BigArrayPool<byte>.Shared.Return(oldBuffer);
                                        }
                                        compressedBuffer = BigArrayPool<byte>.Shared.Rent(compressedSize);
                                    }
                                    ReadExact(reader, compressedBuffer, compressedSize);
                                    blockTransform.TransformInPlace(compressedBuffer.AsSpan(0, compressedSize), blockIndex);
                                    if (blockInfo.uncompressedSize <= 4L * 1024L * 1024L
                                        && blockInfo.uncompressedSize <= Math.Max((long)compressedSize * 64L, 65536L))
                                    {
                                        int uncompressedSize = (int)blockInfo.uncompressedSize;
                                        if (uncompressedBuffer == null || uncompressedBuffer.Length < uncompressedSize)
                                        {
                                            if (uncompressedBuffer != null)
                                            {
                                                var oldBuffer = uncompressedBuffer;
                                                uncompressedBuffer = null;
                                                BigArrayPool<byte>.Shared.Return(oldBuffer);
                                            }
                                            uncompressedBuffer = BigArrayPool<byte>.Shared.Rent(uncompressedSize);
                                        }
                                        SevenZipHelper.DecompressBlock(compressedBuffer, 0, compressedSize, uncompressedBuffer, 0, uncompressedSize);
                                        blocksStream.Write(uncompressedBuffer, 0, uncompressedSize);
                                    }
                                    else
                                    {
                                        using var lzmaIn = new ReadOnlyMemoryStream(compressedBuffer.AsMemory(0, compressedSize));
                                        SevenZipHelper.StreamDecompress(lzmaIn, blocksStream, blockInfo.compressedSize, blockInfo.uncompressedSize);
                                    }
                                }
                                else
                                {
                                    SevenZipHelper.StreamDecompress(reader.BaseStream, blocksStream, blockInfo.compressedSize, blockInfo.uncompressedSize);
                                }
                                break;
                            }
                        case CompressionType.Lz4:
                        case CompressionType.Lz4HC:
                            {
                                ValidateLz4BlockBounds(blockInfo.compressedSize, blockInfo.uncompressedSize);
                                if (reader.BaseStream.CanSeek && blockInfo.compressedSize > reader.BaseStream.Length - reader.Position)
                                {
                                    long available = Math.Max(0L, reader.BaseStream.Length - reader.Position);
                                    throw new EndOfStreamException($"Unexpected end of bundle stream: expected {blockInfo.compressedSize} bytes, only {available} bytes remain.");
                                }
                                var compressedSize = (int)blockInfo.compressedSize;
                                if (compressedBuffer == null || compressedBuffer.Length < compressedSize)
                                {
                                    if (compressedBuffer != null)
                                    {
                                        var oldBuffer = compressedBuffer;
                                        compressedBuffer = null;
                                        BigArrayPool<byte>.Shared.Return(oldBuffer);
                                    }
                                    compressedBuffer = BigArrayPool<byte>.Shared.Rent(compressedSize);
                                }
                                ReadExact(reader, compressedBuffer, compressedSize);
                                blockTransform?.TransformInPlace(compressedBuffer.AsSpan(0, compressedSize), blockIndex);

                                var uncompressedSize = (int)blockInfo.uncompressedSize;
                                if (uncompressedBuffer == null || uncompressedBuffer.Length < uncompressedSize)
                                {
                                    if (uncompressedBuffer != null)
                                    {
                                        var oldBuffer = uncompressedBuffer;
                                        uncompressedBuffer = null;
                                        BigArrayPool<byte>.Shared.Return(oldBuffer);
                                    }
                                    uncompressedBuffer = BigArrayPool<byte>.Shared.Rent(uncompressedSize);
                                }

                                DecompressCompressedBlock(
                                    (int)compressionType,
                                    compressionType,
                                    compressedBuffer.AsSpan(0, compressedSize),
                                    uncompressedBuffer.AsSpan(0, uncompressedSize));
                                blocksStream.Write(uncompressedBuffer, 0, uncompressedSize);
                                break;
                            }
                        default:
                            {
                                if (blockInfo.compressedSize == 0 || blockInfo.compressedSize > int.MaxValue)
                                {
                                    throw new IOException($"Unsupported compression type {compressionType}");
                                }
                                if (reader.BaseStream.CanSeek && blockInfo.compressedSize > reader.BaseStream.Length - reader.Position)
                                {
                                    long available = Math.Max(0L, reader.BaseStream.Length - reader.Position);
                                    throw new EndOfStreamException($"Unexpected end of bundle stream: expected {blockInfo.compressedSize} bytes, only {available} bytes remain.");
                                }

                                var compressedSize = (int)blockInfo.compressedSize;
                                if (compressedBuffer == null || compressedBuffer.Length < compressedSize)
                                {
                                    if (compressedBuffer != null)
                                    {
                                        var oldBuffer = compressedBuffer;
                                        compressedBuffer = null;
                                        BigArrayPool<byte>.Shared.Return(oldBuffer);
                                    }
                                    compressedBuffer = BigArrayPool<byte>.Shared.Rent(compressedSize);
                                }
                                ReadExact(reader, compressedBuffer, compressedSize);
                                blockTransform?.TransformInPlace(compressedBuffer.AsSpan(0, compressedSize), blockIndex);
                                DecompressCustomBlockToStream(
                                    (int)compressionType,
                                    compressedBuffer.AsSpan(0, compressedSize),
                                    blocksStream,
                                    blockInfo.uncompressedSize);
                                break;
                            }
                    }
                }
            }
            finally
            {
                decompressionLease?.Dispose();
                if (compressedBuffer != null)
                {
                    BigArrayPool<byte>.Shared.Return(compressedBuffer);
                }
                if (uncompressedBuffer != null)
                {
                    BigArrayPool<byte>.Shared.Return(uncompressedBuffer);
                }
            }
            blocksStream.Position = 0;
        }

        public readonly record struct BundleSegment(int Index, long Offset, long Size);

        /// <summary>
        /// Finds Unity bundles stored back to back after <paramref name="firstBundle"/> in the same stream.
        /// Delegates to <see cref="MultiBundleReader"/> so UnityFS, UnityRaw, UnityWeb, and TuanjieWeb segments are all supported.
        /// </summary>
        public static IReadOnlyList<BundleSegment> FindFollowingSegments(Stream source, BundleFile firstBundle) =>
            FindFollowingSegments(source, firstBundle, CancellationToken.None);

        public static IReadOnlyList<BundleSegment> FindFollowingSegments(Stream source, BundleFile firstBundle, CancellationToken cancellationToken)
        {
            var slices = MultiBundleReader.FindFollowingSegments(source, firstBundle, cancellationToken);
            if (slices.Count == 0)
            {
                return Array.Empty<BundleSegment>();
            }

            var segments = new BundleSegment[slices.Count];
            for (int i = 0; i < slices.Count; i++)
            {
                segments[i] = new BundleSegment(slices[i].Index, slices[i].Offset, slices[i].Size);
            }
            return segments;
        }

        /// <summary>
        /// Opens one bundle stored inside a larger file as a zero-copy window over that file.
        /// </summary>
        public static FileReader OpenSegmentReader(FileReader parent, BundleSegment segment)
        {
            Stream view = MultiBundleReader.CreateSliceStream(parent.BaseStream, segment.Offset, segment.Size);
            return new FileReader(MultiBundleReader.FormatVirtualPath(parent.FullPath, segment.Index), view);
        }

        public static bool IsZstdFrame(byte[] data, int length)
        {
            return data != null && length >= 4 && data.Length >= length && ZstdBlockCompressionProvider.IsZstdFrame(data.AsSpan(0, length));
        }

        public static bool TryDecompressZstd(byte[] source, int uncompressedSize, out byte[] uncompressed)
        {
            uncompressed = Array.Empty<byte>();
            if (source == null || uncompressedSize < 0 || !ZstdBlockCompressionProvider.IsZstdFrame(source))
            {
                return false;
            }

            try
            {
                var buffer = new byte[uncompressedSize];
                ZstdBlockCompressionProvider.Instance.Decompress(source, buffer, codecId: 0);
                uncompressed = buffer;
                return true;
            }
            catch (Exception ex) when (ex is IOException or ArgumentException)
            {
                return false;
            }
        }

        private static void CopyExact(Stream source, Stream destination, long byteCount)
        {
            if (byteCount <= 0)
            {
                return;
            }
            if (source.CanSeek && byteCount > source.Length - source.Position)
            {
                long available = Math.Max(0L, source.Length - source.Position);
                throw new EndOfStreamException($"Unexpected end of bundle stream while copying uncompressed block: {byteCount} bytes requested, {available} bytes remaining.");
            }

            var bufferSize = (int)Math.Min(byteCount, 1024 * 1024);
            var buffer = ArrayPool<byte>.Shared.Rent(bufferSize);
            try
            {
                long remaining = byteCount;
                while (remaining > 0)
                {
                    var toRead = (int)Math.Min(buffer.Length, remaining);
                    var read = source.Read(buffer, 0, toRead);
                    if (read <= 0)
                    {
                        throw new EndOfStreamException($"Unexpected end of bundle stream while copying uncompressed block: {remaining} bytes remaining.");
                    }

                    destination.Write(buffer, 0, read);
                    remaining -= read;
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
        }

        private static bool TryCloneWithPooledFileHandle(Stream source, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out Stream? pooledClone)
        {
            if (source is FileStream fs && !string.IsNullOrEmpty(fs.Name))
            {
                pooledClone = new PooledFileHandleStream(fs.Name, fs.Length);
                return true;
            }

            if (source is SubStream ss)
            {
                if (ss.SharedHandle != null && !ss.SharedHandle.IsUnpooled && !string.IsNullOrEmpty(ss.FilePath))
                {
                    pooledClone = new SubStream(new PooledFileHandleStream(ss.FilePath), ss.Offset, ss.Length, syncRoot: null, leaveOpen: false);
                    return true;
                }
                if (ss.BaseStream != null && TryCloneWithPooledFileHandle(ss.BaseStream, out var innerSub))
                {
                    pooledClone = new SubStream(innerSub, ss.Offset, ss.Length, syncRoot: null, leaveOpen: false);
                    return true;
                }
                pooledClone = null;
                return false;
            }

            if (source is DecryptedStream decStream && TryCloneWithPooledFileHandle(decStream.BaseStream, out var innerDec))
            {
                pooledClone = new DecryptedStream(innerDec, decStream.Token);
                return true;
            }

            if (source is XorTransformStream xorStream && TryCloneWithPooledFileHandle(xorStream.BaseStream, out var innerXor))
            {
                pooledClone = xorStream.Clone(innerXor);
                return true;
            }

            if (source is CipherTransformStream cipherStream && TryCloneWithPooledFileHandle(cipherStream.BaseStream, out var innerCipher))
            {
                pooledClone = cipherStream.Clone(innerCipher);
                return true;
            }

            if (source is RijndaelCbcTransformStream rijndaelStream && TryCloneWithPooledFileHandle(rijndaelStream.BaseStream, out var innerRijndael))
            {
                pooledClone = rijndaelStream.Clone(innerRijndael);
                return true;
            }

            if (source is HeaderMaskStream maskStream && TryCloneWithPooledFileHandle(maskStream.InnerStream, out var innerMask))
            {
                pooledClone = maskStream.Clone(innerMask);
                return true;
            }

            pooledClone = null;
            return false;
        }

        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            var files = Interlocked.Exchange(ref fileList, Array.Empty<StreamFile>());
            if (files != null)
            {
                for (int i = 0; i < files.Length; i++)
                {
                    var entry = files[i];
                    files[i] = null!;
                    entry?.stream?.Dispose();
                }
            }

            var blocksStream = BlocksStream;
            BlocksStream = null;
            blocksStream?.Dispose();
        }

        /// <summary>
        /// Seekable read-only stream delegating to <see cref="CentralFileHandlePool.Default"/> so
        /// lazy bundles share the process-wide adaptive FD budget with independent 64-bit positions
        /// and lock-free direct <see cref="RandomAccess"/> handle leases.
        /// </summary>
        private sealed class PooledFileHandleStream : Stream, IIndependentPositionStream, IDirectHandleLeaseSource
        {
            public static int MaxOpenHandles
            {
                get => CentralFileHandlePool.Default.MaxOpenHandles;
                set => CentralFileHandlePool.Default.SetMaxOpenHandles(value);
            }

            public static int OpenHandleCount => CentralFileHandlePool.Default.ActiveOpenHandleCount;

            private readonly RandomAccessFileStream _inner;

            public PooledFileHandleStream(string filePath, long knownLength = -1)
            {
                _inner = new RandomAccessFileStream(CentralFileHandlePool.Default, filePath, knownLength);
            }

            private PooledFileHandleStream(RandomAccessFileStream inner)
            {
                _inner = inner;
            }

            public string FilePath => _inner.FilePath;
            string? IDirectHandleLeaseSource.SourceFilePath => _inner.FilePath;
            public override bool CanRead => _inner.CanRead;
            public override bool CanSeek => _inner.CanSeek;
            public override bool CanWrite => false;
            public override long Length => _inner.Length;

            public override long Position
            {
                get => _inner.Position;
                set => _inner.Position = value;
            }

            public bool TryAcquireDirectHandleLease(
                long logicalOffset,
                out CentralFileHandlePool.HandleLease lease,
                out long physicalOffset)
            {
                physicalOffset = logicalOffset;
                return _inner.TryAcquireDirectHandleLease(out lease);
            }

            public Stream CloneWithIndependentPosition()
            {
                return new PooledFileHandleStream((RandomAccessFileStream)_inner.CloneWithIndependentPosition());
            }

            public override int Read(byte[] buffer, int offset, int count) => _inner.Read(buffer, offset, count);
            public override int Read(Span<byte> buffer) => _inner.Read(buffer);
            public override int ReadByte() => _inner.ReadByte();
            public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
                => _inner.ReadAsync(buffer, cancellationToken);
            public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
                => _inner.ReadAsync(buffer, offset, count, cancellationToken);
            public override long Seek(long offset, SeekOrigin origin) => _inner.Seek(offset, origin);
            public override void Flush() { }
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

            protected override void Dispose(bool disposing)
            {
                if (disposing)
                {
                    _inner.Dispose();
                }

                base.Dispose(disposing);
            }
        }
    }
}

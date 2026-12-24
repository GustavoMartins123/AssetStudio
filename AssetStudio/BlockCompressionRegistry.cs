#nullable enable
using K4os.Compression.LZ4;
using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Threading;
using Microsoft.Win32.SafeHandles;

namespace AssetStudio
{
    public interface IBlockCompressionProvider
    {
        string Name { get; }
        bool IsAvailable { get; }
        string? UnavailableDiagnostic { get; }
        bool CanHandle(int codecId, ReadOnlySpan<byte> compressedHeader);
        int Decompress(ReadOnlySpan<byte> compressed, Span<byte> destination, int codecId);
    }

    public interface IStreamingBlockCompressionProvider : IBlockCompressionProvider
    {
        void DecompressToStream(ReadOnlySpan<byte> compressed, Stream destination, long expectedUncompressedSize, int codecId);
    }

    public sealed class BlockCompressionUnavailableException : IOException
    {
        public string CodecName { get; }
        public int CodecId { get; }
        public string DiagnosticDetail { get; }

        public BlockCompressionUnavailableException(string codecName, int codecId, string diagnosticDetail)
            : base($"Unsupported compression codec '{codecName}' (id {codecId}): {diagnosticDetail}")
        {
            CodecName = codecName;
            CodecId = codecId;
            DiagnosticDetail = diagnosticDetail;
        }
    }

    public sealed class ZstdBlockCompressionProvider : IStreamingBlockCompressionProvider
    {
        public const uint FrameMagic = 0xFD2FB528u;
        public const string LibraryPathEnvironmentVariable = "ASSETSTUDIO_ZSTD_LIB";
        private const string BuiltInNativeLibraryDescription = "System.IO.Compression.Native (built-in ZstandardDecoder)";
        private const int StreamingOutputChunkBytes = 128 * 1024;

        private static readonly int MaxPooledDecoders = Math.Max(4, Environment.ProcessorCount * 2);
        private static readonly ConcurrentBag<ZstandardDecoder> DecoderPool = new();
        private static int s_pooledDecoderCount;

        public static ZstdBlockCompressionProvider Instance { get; } = new(requireNativeLibrary: false);

        private readonly bool _requireNativeLibrary;
        private readonly int? _explicitCodecId;

        public ZstdBlockCompressionProvider(bool requireNativeLibrary = false, int? explicitCodecId = null)
        {
            _requireNativeLibrary = requireNativeLibrary;
            _explicitCodecId = explicitCodecId;
        }

        public string Name => _requireNativeLibrary ? "Zstd (Native)" : "Zstd";

        public bool IsAvailable => true;

        public string? UnavailableDiagnostic => null;

        public static bool TryProbeNativeLibrary(out string? loadedLibraryPath, out string? diagnostic)
        {
            loadedLibraryPath = BuiltInNativeLibraryDescription;
            diagnostic = null;
            return true;
        }

        public static bool IsZstdFrame(ReadOnlySpan<byte> data)
        {
            return data.Length >= 4 && BinaryPrimitives.ReadUInt32LittleEndian(data) == FrameMagic;
        }

        public static bool TryReadFrameContentSize(ReadOnlySpan<byte> frame, out ulong contentSize)
        {
            contentSize = 0;
            if (frame.Length < 5 || !IsZstdFrame(frame))
            {
                return false;
            }

            byte fhd = frame[4];
            int fcsFieldSizeFlag = (fhd >> 6) & 0x3;
            bool singleSegment = (fhd & 0x20) != 0;
            int dictIdFlag = fhd & 0x3;

            int offset = 5;
            if (!singleSegment)
            {
                offset += 1;
            }
            offset += dictIdFlag switch
            {
                1 => 1,
                2 => 2,
                3 => 4,
                _ => 0
            };

            int fcsBytes = fcsFieldSizeFlag switch
            {
                0 => singleSegment ? 1 : 0,
                1 => 2,
                2 => 4,
                3 => 8,
                _ => 0
            };
            if (fcsBytes == 0 || offset + fcsBytes > frame.Length)
            {
                return false;
            }

            contentSize = fcsBytes switch
            {
                1 => frame[offset],
                2 => (ulong)BinaryPrimitives.ReadUInt16LittleEndian(frame.Slice(offset, 2)) + 256UL,
                4 => BinaryPrimitives.ReadUInt32LittleEndian(frame.Slice(offset, 4)),
                8 => BinaryPrimitives.ReadUInt64LittleEndian(frame.Slice(offset, 8)),
                _ => 0UL
            };
            return true;
        }

        public static void ValidateFrameContentSize(ReadOnlySpan<byte> frame, long expectedUncompressedSize)
        {
            if (expectedUncompressedSize < 0)
            {
                throw new IOException($"Invalid expected Zstd uncompressed size {expectedUncompressedSize}.");
            }

            if (TryReadFrameContentSize(frame, out ulong frameContentSize)
                && frameContentSize != (ulong)expectedUncompressedSize)
            {
                throw new IOException($"Zstd frame content size {frameContentSize} does not match declared block uncompressed size {expectedUncompressedSize}.");
            }
        }

        public bool CanHandle(int codecId, ReadOnlySpan<byte> compressedHeader)
        {
            if (_explicitCodecId.HasValue && codecId == _explicitCodecId.Value)
            {
                return IsZstdFrame(compressedHeader);
            }

            return IsZstdFrame(compressedHeader);
        }

        public int Decompress(ReadOnlySpan<byte> compressed, Span<byte> destination, int codecId)
        {
            if (!IsZstdFrame(compressed))
            {
                throw new IOException($"Invalid Zstd frame magic for codec id {codecId}.");
            }

            ValidateFrameContentSize(compressed, destination.Length);

            var decoder = RentDecoder();
            try
            {
                return DecompressCore(decoder, compressed, destination);
            }
            finally
            {
                ReturnDecoder(decoder);
            }
        }

        public void DecompressToStream(ReadOnlySpan<byte> compressed, Stream destination, long expectedUncompressedSize, int codecId)
        {
            ArgumentNullException.ThrowIfNull(destination);
            if (!IsZstdFrame(compressed))
            {
                throw new IOException($"Invalid Zstd frame magic for codec id {codecId}.");
            }

            ValidateFrameContentSize(compressed, expectedUncompressedSize);

            if (expectedUncompressedSize == 0)
            {
                return;
            }

            var decoder = RentDecoder();
            int chunkSize = (int)Math.Min(expectedUncompressedSize, StreamingOutputChunkBytes);
            byte[] outputBuffer = ArrayPool<byte>.Shared.Rent(chunkSize);
            long totalWritten = 0;
            try
            {
                int srcOffset = 0;
                while (true)
                {
                    long remaining = expectedUncompressedSize - totalWritten;
                    int maxWrite = remaining >= outputBuffer.Length
                        ? outputBuffer.Length
                        : (int)Math.Min(outputBuffer.Length, remaining + 1);

                    OperationStatus status = decoder.Decompress(
                        compressed.Slice(srcOffset),
                        outputBuffer.AsSpan(0, maxWrite),
                        out int consumed,
                        out int written);

                    srcOffset += consumed;

                    if (written > 0)
                    {
                        totalWritten += written;
                        if (totalWritten > expectedUncompressedSize)
                        {
                            throw new IOException($"Zstd decompression error, the block holds more than the expected {expectedUncompressedSize} bytes");
                        }

                        destination.Write(outputBuffer, 0, written);
                    }

                    if (status == OperationStatus.Done)
                    {
                        if (srcOffset < compressed.Length)
                        {
                            if (consumed == 0)
                            {
                                throw new IOException($"Zstd decompression error: unexpected trailing data at offset {srcOffset}.");
                            }

                            decoder.Reset();
                            continue;
                        }

                        break;
                    }

                    if (status == OperationStatus.DestinationTooSmall)
                    {
                        if (totalWritten >= expectedUncompressedSize && consumed == 0 && written == 0)
                        {
                            throw new IOException($"Zstd decompression error, the block holds more than the expected {expectedUncompressedSize} bytes");
                        }

                        if (consumed == 0 && written == 0)
                        {
                            throw new IOException($"Zstd decompression error: decoder made no progress at offset {srcOffset}.");
                        }

                        continue;
                    }

                    if (status == OperationStatus.NeedMoreData)
                    {
                        throw new IOException($"Zstd decompression error: truncated Zstd frame after consuming {srcOffset} of {compressed.Length} bytes.");
                    }

                    throw new IOException($"Zstd decompression error: invalid Zstd frame data at offset {srcOffset}.");
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(outputBuffer);
                ReturnDecoder(decoder);
            }

            if (totalWritten != expectedUncompressedSize)
            {
                throw new IOException($"Zstd decompression error, write {totalWritten} bytes but expected {expectedUncompressedSize} bytes");
            }
        }

        private static int DecompressCore(ZstandardDecoder decoder, ReadOnlySpan<byte> compressed, Span<byte> destination)
        {
            int srcOffset = 0;
            int dstOffset = 0;
            Span<byte> probe = stackalloc byte[1];

            while (true)
            {
                var remainingSrc = compressed.Slice(srcOffset);
                var remainingDst = destination.Slice(dstOffset);
                bool usingProbe = remainingDst.IsEmpty;

                OperationStatus status = decoder.Decompress(
                    remainingSrc,
                    usingProbe ? probe : remainingDst,
                    out int consumed,
                    out int written);

                srcOffset += consumed;

                if (usingProbe)
                {
                    if (written > 0 || status == OperationStatus.DestinationTooSmall)
                    {
                        throw new IOException($"Zstd decompression error, the block holds more than the expected {destination.Length} bytes");
                    }
                }
                else
                {
                    dstOffset += written;
                }

                if (status == OperationStatus.Done)
                {
                    if (srcOffset < compressed.Length)
                    {
                        if (consumed == 0)
                        {
                            throw new IOException($"Zstd decompression error: unexpected trailing data at offset {srcOffset}.");
                        }

                        decoder.Reset();
                        continue;
                    }

                    break;
                }

                if (status == OperationStatus.DestinationTooSmall)
                {
                    if (dstOffset >= destination.Length)
                    {
                        if (consumed == 0 && written == 0)
                        {
                            throw new IOException($"Zstd decompression error, the block holds more than the expected {destination.Length} bytes");
                        }

                        continue;
                    }

                    if (consumed == 0 && written == 0)
                    {
                        throw new IOException($"Zstd decompression error: destination buffer of {destination.Length} bytes is too small.");
                    }

                    continue;
                }

                if (status == OperationStatus.NeedMoreData)
                {
                    throw new IOException($"Zstd decompression error: truncated Zstd frame after consuming {srcOffset} of {compressed.Length} bytes.");
                }

                throw new IOException($"Zstd decompression error: invalid Zstd frame data at offset {srcOffset}.");
            }

            if (dstOffset != destination.Length)
            {
                throw new IOException($"Zstd decompression error, write {dstOffset} bytes but expected {destination.Length} bytes");
            }

            return dstOffset;
        }

        internal static void TrimDecoderPool()
        {
            while (DecoderPool.TryTake(out var decoder))
            {
                Interlocked.Decrement(ref s_pooledDecoderCount);
                try
                {
                    decoder.Dispose();
                }
                catch
                {
                }
            }
        }

        private static ZstandardDecoder RentDecoder()
        {
            if (DecoderPool.TryTake(out var decoder))
            {
                Interlocked.Decrement(ref s_pooledDecoderCount);
                return decoder;
            }

            return new ZstandardDecoder();
        }

        private static void ReturnDecoder(ZstandardDecoder decoder)
        {
            if (Interlocked.Increment(ref s_pooledDecoderCount) <= MaxPooledDecoders)
            {
                try
                {
                    decoder.Reset();
                    DecoderPool.Add(decoder);
                    return;
                }
                catch
                {
                    Interlocked.Decrement(ref s_pooledDecoderCount);
                    decoder.Dispose();
                    return;
                }
            }

            Interlocked.Decrement(ref s_pooledDecoderCount);
            decoder.Dispose();
        }
    }

    public sealed class OodleBlockCompressionProvider : IBlockCompressionProvider
    {
        public const string LibraryPathEnvironmentVariable = "ASSETSTUDIO_OODLE_LIB";

        public delegate int CustomOodleDecompressor(ReadOnlySpan<byte> compressed, Span<byte> destination, int codecId);

        private sealed class SafeNativeLibraryHandle : SafeHandleZeroOrMinusOneIsInvalid
        {
            public SafeNativeLibraryHandle(IntPtr existingHandle, bool ownsHandle = true)
                : base(ownsHandle)
            {
                SetHandle(existingHandle);
            }

            protected override bool ReleaseHandle()
            {
                NativeLibrary.Free(handle);
                return true;
            }
        }

        private sealed unsafe class NativeOodleBinding
        {
            public SafeNativeLibraryHandle LibraryHandle { get; }
            public string LibraryPath { get; }
            public delegate* unmanaged[Cdecl]<
                byte*, nint,
                byte*, nint,
                int, int, int,
                IntPtr, nint,
                IntPtr, IntPtr,
                IntPtr, nint,
                int,
                nint> Decompress { get; }

            public NativeOodleBinding(
                SafeNativeLibraryHandle libraryHandle,
                string libraryPath,
                delegate* unmanaged[Cdecl]<
                    byte*, nint,
                    byte*, nint,
                    int, int, int,
                    IntPtr, nint,
                    IntPtr, IntPtr,
                    IntPtr, nint,
                    int,
                    nint> decompress)
            {
                LibraryHandle = libraryHandle;
                LibraryPath = libraryPath;
                Decompress = decompress;
            }
        }

        private static readonly object NativeProbeLock = new();
        private static readonly Dictionary<string, NativeOodleBinding> s_bindingsByPath = new(
            OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        private static bool s_nativeProbed;
        private static NativeOodleBinding? s_nativeBinding;
        private static string? s_nativeProbeDiagnostic;
        private static string? s_lastEnvOverride;

        public static OodleBlockCompressionProvider Instance { get; } = new();

        private readonly CustomOodleDecompressor? _customDecoder;
        private readonly int? _explicitCodecId;

        public OodleBlockCompressionProvider(int? explicitCodecId = null, CustomOodleDecompressor? customDecoder = null)
        {
            _explicitCodecId = explicitCodecId;
            _customDecoder = customDecoder;
        }

        public static OodleBlockCompressionProvider CreateWithCustomDecoder(
            CustomOodleDecompressor decoder,
            int? explicitCodecId = null)
        {
            ArgumentNullException.ThrowIfNull(decoder);
            return new OodleBlockCompressionProvider(explicitCodecId, decoder);
        }

        public string Name => "Oodle";

        public bool IsAvailable => _customDecoder != null || GetNativeBinding() != null;

        public string? UnavailableDiagnostic
        {
            get
            {
                if (IsAvailable)
                {
                    return null;
                }

                GetNativeBinding();
                string? probeDiagnostic;
                lock (NativeProbeLock)
                {
                    probeDiagnostic = s_nativeProbeDiagnostic;
                }

                return probeDiagnostic
                    ?? $"No native Oodle library was found. Supply a user-owned oo2core_* library via {LibraryPathEnvironmentVariable} or register a custom IBlockCompressionProvider.";
            }
        }

        public static bool TryProbeNativeLibrary(out string? loadedLibraryPath, out string? diagnostic)
        {
            var binding = GetNativeBinding();
            if (binding != null)
            {
                loadedLibraryPath = binding.LibraryPath;
                diagnostic = null;
                return true;
            }

            string? probeDiagnostic;
            lock (NativeProbeLock)
            {
                probeDiagnostic = s_nativeProbeDiagnostic;
            }

            loadedLibraryPath = null;
            diagnostic = probeDiagnostic
                ?? $"No native Oodle library was found. Set {LibraryPathEnvironmentVariable} to a user-supplied oo2core_* library path.";
            return false;
        }

        /// <summary>
        /// Recognizes standard OodleLZ 2-byte chunk headers (LZNA, Kraken, Mermaid/Selkie, BitKnit, Leviathan).
        /// </summary>
        public static bool IsOodleFrame(ReadOnlySpan<byte> header)
        {
            if (header.Length < 2)
            {
                return false;
            }

            byte b0 = header[0];
            if (b0 != 0x8C && b0 != 0xCC)
            {
                return false;
            }

            byte algo = (byte)(header[1] & 0x7F);
            return algo is 0x05 or 0x06 or 0x0A or 0x0B or 0x0C;
        }

        public bool CanHandle(int codecId, ReadOnlySpan<byte> compressedHeader)
        {
            if (_explicitCodecId.HasValue)
            {
                return codecId == _explicitCodecId.Value;
            }

            return codecId > (int)CompressionType.Lzham && IsOodleFrame(compressedHeader);
        }

        public unsafe int Decompress(ReadOnlySpan<byte> compressed, Span<byte> destination, int codecId)
        {
            if (_customDecoder != null)
            {
                int written = _customDecoder(compressed, destination, codecId);
                if (written != destination.Length)
                {
                    throw new IOException($"Oodle decompression error: wrote {written} bytes, expected {destination.Length} bytes.");
                }
                return written;
            }

            var native = GetNativeBinding();
            if (native == null)
            {
                throw new BlockCompressionUnavailableException(
                    Name,
                    codecId,
                    UnavailableDiagnostic
                    ?? $"No native Oodle library was found. Set {LibraryPathEnvironmentVariable} to a user-supplied oo2core_* library or register a custom IBlockCompressionProvider.");
            }

            bool addedLibraryRef = false;
            try
            {
                native.LibraryHandle.DangerousAddRef(ref addedLibraryRef);
                return InvokeNativeDecompress(native.Decompress, compressed, destination);
            }
            finally
            {
                if (addedLibraryRef) native.LibraryHandle.DangerousRelease();
            }
        }

        internal static unsafe int InvokeNativeDecompress(
            delegate* unmanaged[Cdecl]<
                byte*, nint,
                byte*, nint,
                int, int, int,
                IntPtr, nint,
                IntPtr, IntPtr,
                IntPtr, nint,
                int,
                nint> decompressFn,
            ReadOnlySpan<byte> compressed,
            Span<byte> destination)
        {
            byte emptySrc = 0;
            byte emptyDst = 0;
            fixed (byte* rawSrc = compressed)
            fixed (byte* rawDst = destination)
            {
                byte* srcPtr = compressed.IsEmpty ? &emptySrc : rawSrc;
                byte* dstPtr = destination.IsEmpty ? &emptyDst : rawDst;
                int fuzzSafe = compressed.Length >= 2
                    && (compressed[0] is 0x8C or 0xCC)
                    && (compressed[1] & 0x7F) == 0x05
                    ? 0
                    : 1;

                nint result = decompressFn(
                    srcPtr,
                    compressed.Length,
                    dstPtr,
                    destination.Length,
                    fuzzSafe,
                    0,
                    0,
                    IntPtr.Zero,
                    0,
                    IntPtr.Zero,
                    IntPtr.Zero,
                    IntPtr.Zero,
                    0,
                    0);

                if (result != destination.Length)
                {
                    throw new IOException($"Oodle native decompression failed (returned {result}, expected {destination.Length} bytes).");
                }

                return destination.Length;
            }
        }

        internal static unsafe int InvokeNativeDecompress(
            IntPtr decompressFunctionPointer,
            ReadOnlySpan<byte> compressed,
            Span<byte> destination)
        {
            if (decompressFunctionPointer == IntPtr.Zero)
            {
                throw new ArgumentException("Native Oodle function pointer cannot be zero.", nameof(decompressFunctionPointer));
            }

            var fn = (delegate* unmanaged[Cdecl]<
                byte*, nint,
                byte*, nint,
                int, int, int,
                IntPtr, nint,
                IntPtr, IntPtr,
                IntPtr, nint,
                int,
                nint>)decompressFunctionPointer;
            return InvokeNativeDecompress(fn, compressed, destination);
        }

        private static unsafe NativeOodleBinding CreateNativeBinding(
            SafeNativeLibraryHandle libraryHandle,
            string libraryPath,
            IntPtr symbolPointer)
        {
            var fn = (delegate* unmanaged[Cdecl]<
                byte*, nint,
                byte*, nint,
                int, int, int,
                IntPtr, nint,
                IntPtr, IntPtr,
                IntPtr, nint,
                int,
                nint>)symbolPointer;
            return new NativeOodleBinding(libraryHandle, libraryPath, fn);
        }

        private static NativeOodleBinding? GetNativeBinding()
        {
            string? envPath = Environment.GetEnvironmentVariable(LibraryPathEnvironmentVariable);
            lock (NativeProbeLock)
            {
                if (s_nativeProbed && string.Equals(s_lastEnvOverride, envPath, StringComparison.Ordinal))
                {
                    return s_nativeBinding;
                }

                s_lastEnvOverride = envPath;
                s_nativeProbed = true;
                s_nativeBinding = null;

                var candidates = BuildCandidateLibraryNames(envPath);
                var tried = new List<string>(candidates.Count);
                foreach (var candidate in candidates)
                {
                    tried.Add(candidate);
                    string cacheKey = NormalizeLibraryKey(candidate);
                    if (s_bindingsByPath.TryGetValue(cacheKey, out var cached)
                        && !cached.LibraryHandle.IsClosed
                        && !cached.LibraryHandle.IsInvalid)
                    {
                        s_nativeBinding = cached;
                        s_nativeProbeDiagnostic = null;
                        return cached;
                    }

                    if (!NativeLibrary.TryLoad(candidate, out IntPtr handle))
                    {
                        continue;
                    }

                    if (NativeLibrary.TryGetExport(handle, "OodleLZ_Decompress", out IntPtr symPtr))
                    {
                        var safeHandle = new SafeNativeLibraryHandle(handle, ownsHandle: true);
                        var binding = CreateNativeBinding(safeHandle, candidate, symPtr);
                        s_bindingsByPath[cacheKey] = binding;
                        s_nativeBinding = binding;
                        s_nativeProbeDiagnostic = null;
                        return binding;
                    }

                    NativeLibrary.Free(handle);
                }

                s_nativeProbeDiagnostic = $"Native Oodle library was not found (searched: {string.Join(", ", tried)}). " +
                    $"Set {LibraryPathEnvironmentVariable} to a user-supplied oo2core_* library path or register a custom IBlockCompressionProvider.";
                return null;
            }
        }

        private static string NormalizeLibraryKey(string candidate)
        {
            string trimmed = candidate.Trim();
            if (Path.IsPathRooted(trimmed)
                || trimmed.IndexOf(Path.DirectorySeparatorChar) >= 0
                || trimmed.IndexOf(Path.AltDirectorySeparatorChar) >= 0)
            {
                try
                {
                    return Path.GetFullPath(trimmed);
                }
                catch
                {
                }
            }

            return trimmed;
        }

        private static List<string> BuildCandidateLibraryNames(string? envOverride)
        {
            var result = new List<string>(24);
            if (!string.IsNullOrWhiteSpace(envOverride))
            {
                result.Add(envOverride.Trim());
                return result;
            }

            var seen = new HashSet<string>(
                OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
            string baseDir = AppContext.BaseDirectory;

            if (OperatingSystem.IsWindows())
            {
                string arch = Environment.Is64BitProcess ? "win64" : "win32";
                var names = new string[5];
                for (int i = 0; i < names.Length; i++)
                {
                    names[i] = $"oo2core_{9 - i}_{arch}.dll";
                }

                string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                foreach (var name in names)
                {
                    AddUniqueCandidate(result, seen, name);
                }

                if (!string.IsNullOrWhiteSpace(localAppData))
                {
                    string userNativeDir = Path.Combine(localAppData, "AssetStudio", "native");
                    foreach (var name in names)
                    {
                        AddUniqueCandidate(result, seen, Path.Combine(userNativeDir, name));
                    }
                }

                if (!string.IsNullOrWhiteSpace(baseDir))
                {
                    foreach (var name in names)
                    {
                        AddUniqueCandidate(result, seen, Path.Combine(baseDir, name));
                    }
                }
            }
            else if (OperatingSystem.IsMacOS())
            {
                string[] names =
                {
                    "liboo2core.dylib",
                    "liboo2core.9.dylib",
                    "liboo2core.8.dylib"
                };

                string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                foreach (var name in names)
                {
                    AddUniqueCandidate(result, seen, name);
                }

                if (!string.IsNullOrWhiteSpace(userProfile))
                {
                    string appSupportDir = Path.Combine(userProfile, "Library", "Application Support", "AssetStudio", "native");
                    foreach (var name in names)
                    {
                        AddUniqueCandidate(result, seen, Path.Combine(appSupportDir, name));
                    }

                    string localLibDir = Path.Combine(userProfile, ".local", "lib", "assetstudio");
                    foreach (var name in names)
                    {
                        AddUniqueCandidate(result, seen, Path.Combine(localLibDir, name));
                    }
                }

                foreach (var name in names)
                {
                    AddUniqueCandidate(result, seen, Path.Combine("/usr/local/lib", name));
                }

                if (!string.IsNullOrWhiteSpace(baseDir))
                {
                    foreach (var name in names)
                    {
                        AddUniqueCandidate(result, seen, Path.Combine(baseDir, name));
                    }
                }
            }
            else
            {
                string[] names =
                {
                    "liboo2core.so",
                    "liboo2core.so.9",
                    "liboo2core.so.8",
                    "liboo2corelinux64.so.9",
                    "liboo2core_9_linux64.so",
                    "liboo2core_8_linux64.so"
                };

                string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                foreach (var name in names)
                {
                    AddUniqueCandidate(result, seen, name);
                }

                if (!string.IsNullOrWhiteSpace(userProfile))
                {
                    string localLibDir = Path.Combine(userProfile, ".local", "lib", "assetstudio");
                    foreach (var name in names)
                    {
                        AddUniqueCandidate(result, seen, Path.Combine(localLibDir, name));
                    }
                }

                foreach (var name in names)
                {
                    AddUniqueCandidate(result, seen, Path.Combine("/usr/local/lib", name));
                }

                if (!string.IsNullOrWhiteSpace(baseDir))
                {
                    foreach (var name in names)
                    {
                        AddUniqueCandidate(result, seen, Path.Combine(baseDir, name));
                    }
                }
            }

            return result;
        }

        private static void AddUniqueCandidate(List<string> target, HashSet<string> seen, string candidate)
        {
            if (string.IsNullOrWhiteSpace(candidate))
            {
                return;
            }

            string trimmed = candidate.Trim();
            if (seen.Add(trimmed))
            {
                target.Add(trimmed);
            }
        }
    }

    public static class BlockCompressionRegistry
    {
        private readonly record struct ProviderEntry(int? CodecId, IBlockCompressionProvider Provider, long RegistrationId);

        private static readonly object RegistryLock = new();
        private static long s_nextRegistrationId;
        private static ProviderEntry[] s_customEntries = Array.Empty<ProviderEntry>();
        private static readonly IBlockCompressionProvider[] BuiltInProviders =
        {
            ZstdBlockCompressionProvider.Instance,
            OodleBlockCompressionProvider.Instance
        };

        private sealed class RegistrationHandle : IDisposable
        {
            private long _registrationId;

            public RegistrationHandle(long registrationId)
            {
                _registrationId = registrationId;
            }

            public void Dispose()
            {
                long id = Interlocked.Exchange(ref _registrationId, 0);
                if (id != 0)
                {
                    UnregisterById(id);
                }
            }
        }

        public static IDisposable Register(IBlockCompressionProvider provider)
        {
            ArgumentNullException.ThrowIfNull(provider);
            return RegisterCore(codecId: null, provider);
        }

        public static IDisposable Register(int codecId, IBlockCompressionProvider provider)
        {
            ArgumentNullException.ThrowIfNull(provider);
            if (codecId < 0 || codecId > (int)StorageBlockFlags.CompressionTypeMask)
            {
                throw new ArgumentOutOfRangeException(nameof(codecId), "Codec ID must fit within the 6-bit UnityFS compression type mask (0..63).");
            }

            return RegisterCore(codecId, provider);
        }

        public static bool Unregister(IBlockCompressionProvider provider)
        {
            ArgumentNullException.ThrowIfNull(provider);
            lock (RegistryLock)
            {
                var current = s_customEntries;
                var kept = new List<ProviderEntry>(current.Length);
                bool removed = false;
                for (int i = 0; i < current.Length; i++)
                {
                    if (ReferenceEquals(current[i].Provider, provider))
                    {
                        removed = true;
                        continue;
                    }
                    kept.Add(current[i]);
                }

                if (removed)
                {
                    Volatile.Write(ref s_customEntries, kept.Count == 0 ? Array.Empty<ProviderEntry>() : kept.ToArray());
                }
                return removed;
            }
        }

        public static IReadOnlyList<IBlockCompressionProvider> GetRegisteredProviders()
        {
            var custom = Volatile.Read(ref s_customEntries);
            var list = new List<IBlockCompressionProvider>(custom.Length + BuiltInProviders.Length);
            for (int i = custom.Length - 1; i >= 0; i--)
            {
                list.Add(custom[i].Provider);
            }
            for (int i = 0; i < BuiltInProviders.Length; i++)
            {
                list.Add(BuiltInProviders[i]);
            }
            return list;
        }

        public static bool HasExplicitCodecRegistration(int codecId)
        {
            var custom = Volatile.Read(ref s_customEntries);
            for (int i = custom.Length - 1; i >= 0; i--)
            {
                if (custom[i].CodecId == codecId)
                {
                    return true;
                }
            }

            return false;
        }

        public static bool TryResolve(
            int codecId,
            ReadOnlySpan<byte> compressedHeader,
            [NotNullWhen(true)] out IBlockCompressionProvider? provider)
        {
            var custom = Volatile.Read(ref s_customEntries);

            // 1. Most recently registered explicit codec-ID bindings win first.
            for (int i = custom.Length - 1; i >= 0; i--)
            {
                var entry = custom[i];
                if (entry.CodecId == codecId && entry.Provider.CanHandle(codecId, compressedHeader))
                {
                    provider = entry.Provider;
                    return true;
                }
            }

            // 2. Wildcard custom providers (most recent first).
            for (int i = custom.Length - 1; i >= 0; i--)
            {
                var entry = custom[i];
                if (entry.CodecId == null && entry.Provider.CanHandle(codecId, compressedHeader))
                {
                    provider = entry.Provider;
                    return true;
                }
            }

            // 3. Built-in optional providers (Zstd, Oodle).
            for (int i = 0; i < BuiltInProviders.Length; i++)
            {
                if (BuiltInProviders[i].CanHandle(codecId, compressedHeader))
                {
                    provider = BuiltInProviders[i];
                    return true;
                }
            }

            provider = null;
            return false;
        }

        public static int DecompressBlock(int codecId, ReadOnlySpan<byte> compressed, Span<byte> destination)
        {
            if (!TryResolve(codecId, compressed, out var provider))
            {
                throw new IOException($"Unsupported compression type {(CompressionType)codecId}");
            }

            if (!provider.IsAvailable)
            {
                throw new BlockCompressionUnavailableException(
                    provider.Name,
                    codecId,
                    provider.UnavailableDiagnostic ?? $"Compression provider '{provider.Name}' is not available on this host.");
            }

            int written = provider.Decompress(compressed, destination, codecId);
            if (written != destination.Length)
            {
                throw new IOException($"{provider.Name} decompression error, write {written} bytes but expected {destination.Length} bytes");
            }

            return written;
        }

        public static void DecompressBlockToStream(
            int codecId,
            ReadOnlySpan<byte> compressed,
            Stream destination,
            long expectedUncompressedSize)
        {
            ArgumentNullException.ThrowIfNull(destination);
            if (!TryResolve(codecId, compressed, out var provider))
            {
                throw new IOException($"Unsupported compression type {(CompressionType)codecId}");
            }

            if (!provider.IsAvailable)
            {
                throw new BlockCompressionUnavailableException(
                    provider.Name,
                    codecId,
                    provider.UnavailableDiagnostic ?? $"Compression provider '{provider.Name}' is not available on this host.");
            }

            if (provider is IStreamingBlockCompressionProvider streamingProvider)
            {
                streamingProvider.DecompressToStream(compressed, destination, expectedUncompressedSize, codecId);
                return;
            }

            if (expectedUncompressedSize < 0 || expectedUncompressedSize > int.MaxValue)
            {
                throw new IOException($"{provider.Name} block uncompressed size {expectedUncompressedSize} exceeds single-buffer range.");
            }

            int targetLen = (int)expectedUncompressedSize;
            if (targetLen == 0)
            {
                return;
            }

            byte[] buffer = BigArrayPool<byte>.Shared.Rent(targetLen);
            try
            {
                int written = provider.Decompress(compressed, buffer.AsSpan(0, targetLen), codecId);
                if (written != targetLen)
                {
                    throw new IOException($"{provider.Name} decompression error, write {written} bytes but expected {targetLen} bytes");
                }
                destination.Write(buffer, 0, targetLen);
            }
            finally
            {
                BigArrayPool<byte>.Shared.Return(buffer);
            }
        }

        private static IDisposable RegisterCore(int? codecId, IBlockCompressionProvider provider)
        {
            lock (RegistryLock)
            {
                long id = Interlocked.Increment(ref s_nextRegistrationId);
                var current = s_customEntries;
                var updated = new ProviderEntry[current.Length + 1];
                Array.Copy(current, updated, current.Length);
                updated[current.Length] = new ProviderEntry(codecId, provider, id);
                Volatile.Write(ref s_customEntries, updated);
                return new RegistrationHandle(id);
            }
        }

        private static void UnregisterById(long registrationId)
        {
            lock (RegistryLock)
            {
                var current = s_customEntries;
                int index = -1;
                for (int i = 0; i < current.Length; i++)
                {
                    if (current[i].RegistrationId == registrationId)
                    {
                        index = i;
                        break;
                    }
                }

                if (index < 0)
                {
                    return;
                }

                if (current.Length == 1)
                {
                    Volatile.Write(ref s_customEntries, Array.Empty<ProviderEntry>());
                    return;
                }

                var updated = new ProviderEntry[current.Length - 1];
                if (index > 0)
                {
                    Array.Copy(current, 0, updated, 0, index);
                }
                if (index < current.Length - 1)
                {
                    Array.Copy(current, index + 1, updated, index, current.Length - index - 1);
                }
                Volatile.Write(ref s_customEntries, updated);
            }
        }
    }

    /// <summary>
    /// Seekable, read-only, block-on-demand random-access stream for UnityFS bundles using
    /// registered block compression providers, custom per-block transforms, or codec overrides
    /// alongside standard codecs. Participates in <see cref="UnityFsBlockStream"/>'s process-wide
    /// byte-bounded LRU cache so total resident block memory stays bounded across active bundles.
    /// </summary>
    internal sealed class RegisteredCodecBlockStream : Stream, IRandomAccessBlockReader, IGlobalBlockCacheOwner
    {
        private const int DefaultMaxCachedBlocks = 8;

        private readonly object _syncRoot = new();
        private readonly BundleBlockCacheEngine _engine;
        private long _position;
        private int _disposed;

        public object SyncRoot => _syncRoot;
        internal BundleBlockIndex BlockIndex => _engine.BlockIndex;
        public int BlockCount => _engine.BlockIndex.Count;
        public long DecompressedBlockReadCount => _engine.DecompressedBlockReadCount;
        internal long CacheHitCount => _engine.CacheHitCount;
        internal long CoalescedRequestCount => _engine.CoalescedRequestCount;
        internal long PrefetchScheduledCount => _engine.PrefetchScheduledCount;
        internal long PrefetchHitCount => _engine.PrefetchHitCount;
        internal long TotalDecompressedBytes => _engine.TotalDecompressedBytes;
        internal long DirectZeroCopyReadBytes => _engine.DirectZeroCopyReadBytes;

        internal bool EnableAdaptivePrefetch
        {
            get => _engine.EnableAdaptivePrefetch;
            set => _engine.EnableAdaptivePrefetch = value;
        }

        public RegisteredCodecBlockStream(
            SharedFileHandle sharedHandle,
            long sourceBaseOffset,
            BundleFile.StorageBlock[] blocksInfo,
            long[] compressedOffsets,
            long[] uncompressedOffsets,
            long totalUncompressedSize,
            int maxCachedBlocks = DefaultMaxCachedBlocks,
            IBlockTransform? blockTransform = null,
            IBlockCompressionProvider? codecProviderOverride = null,
            bool encryptUncompressedBlocks = false,
            MemoryBudgetTracker? memoryBudget = null)
        {
            _engine = new BundleBlockCacheEngine(
                sharedHandle,
                sourceBaseOffset,
                blocksInfo,
                compressedOffsets,
                uncompressedOffsets,
                totalUncompressedSize,
                maxCachedBlocks,
                blockTransform,
                codecProviderOverride,
                encryptUncompressedBlocks,
                segmentUncompressedBlocks: false,
                allowRegistryCodecs: true,
                maxLzmaBlockBytes: int.MaxValue,
                ownerTypeName: nameof(RegisteredCodecBlockStream),
                memoryBudget: memoryBudget);
        }

        public RegisteredCodecBlockStream(
            Stream ownedSourceStream,
            IDisposable? ownedDisposable,
            long sourceBaseOffset,
            BundleFile.StorageBlock[] blocksInfo,
            long[] compressedOffsets,
            long[] uncompressedOffsets,
            long totalUncompressedSize,
            int maxCachedBlocks = DefaultMaxCachedBlocks,
            IBlockTransform? blockTransform = null,
            IBlockCompressionProvider? codecProviderOverride = null,
            bool encryptUncompressedBlocks = false,
            MemoryBudgetTracker? memoryBudget = null)
        {
            _engine = new BundleBlockCacheEngine(
                ownedSourceStream,
                ownedDisposable,
                sourceBaseOffset,
                blocksInfo,
                compressedOffsets,
                uncompressedOffsets,
                totalUncompressedSize,
                maxCachedBlocks,
                blockTransform,
                codecProviderOverride,
                encryptUncompressedBlocks,
                segmentUncompressedBlocks: false,
                allowRegistryCodecs: true,
                maxLzmaBlockBytes: int.MaxValue,
                ownerTypeName: nameof(RegisteredCodecBlockStream),
                memoryBudget: memoryBudget);
        }

        public override bool CanRead => Volatile.Read(ref _disposed) == 0;
        public override bool CanSeek => Volatile.Read(ref _disposed) == 0;
        public override bool CanWrite => false;
        public override long Length => _engine.TotalUncompressedSize;

        public override long Position
        {
            get => Interlocked.Read(ref _position);
            set
            {
                ThrowIfDisposed();
                if (value < 0 || value > _engine.TotalUncompressedSize)
                {
                    throw new ArgumentOutOfRangeException(nameof(value));
                }
                Interlocked.Exchange(ref _position, value);
            }
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (buffer == null) throw new ArgumentNullException(nameof(buffer));
            if (offset < 0) throw new ArgumentOutOfRangeException(nameof(offset));
            if (count < 0) throw new ArgumentOutOfRangeException(nameof(count));
            if (buffer.Length - offset < count) throw new ArgumentException("Invalid offset and count for buffer length.");
            return Read(buffer.AsSpan(offset, count));
        }

        public override int Read(Span<byte> buffer)
        {
            ThrowIfDisposed();
            if (buffer.IsEmpty)
            {
                return 0;
            }

            long startPos = Interlocked.Read(ref _position);
            if (startPos >= _engine.TotalUncompressedSize)
            {
                return 0;
            }

            int read = _engine.ReadAt(startPos, buffer);
            if (read > 0)
            {
                Interlocked.CompareExchange(ref _position, startPos + read, startPos);
            }
            return read;
        }

        public override System.Threading.Tasks.Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            if (buffer == null) throw new ArgumentNullException(nameof(buffer));
            if (offset < 0) throw new ArgumentOutOfRangeException(nameof(offset));
            if (count < 0) throw new ArgumentOutOfRangeException(nameof(count));
            if (buffer.Length - offset < count) throw new ArgumentException("Invalid offset and count for buffer length.");
            return ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
        }

        public override async System.Threading.Tasks.ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            ThrowIfDisposed();
            cancellationToken.ThrowIfCancellationRequested();
            if (buffer.IsEmpty)
            {
                return 0;
            }

            long startPos = Interlocked.Read(ref _position);
            if (startPos >= _engine.TotalUncompressedSize)
            {
                return 0;
            }

            int read = await _engine.ReadAtAsync(startPos, buffer, cancellationToken).ConfigureAwait(false);
            if (read > 0)
            {
                Interlocked.CompareExchange(ref _position, startPos + read, startPos);
            }
            return read;
        }

        int IRandomAccessBlockReader.ReadAt(long offset, Span<byte> destination) => ReadAt(offset, destination);

        System.Threading.Tasks.ValueTask<int> IRandomAccessBlockReader.ReadAtAsync(long offset, Memory<byte> destination, CancellationToken cancellationToken) =>
            ReadAtAsync(offset, destination, cancellationToken);

        internal int ReadAt(long offset, Span<byte> destination)
        {
            ThrowIfDisposed();
            return _engine.ReadAt(offset, destination);
        }

        internal System.Threading.Tasks.ValueTask<int> ReadAtAsync(long offset, Memory<byte> destination, CancellationToken cancellationToken = default)
        {
            ThrowIfDisposed();
            return _engine.ReadAtAsync(offset, destination, cancellationToken);
        }

        public override long Seek(long offset, SeekOrigin origin)
        {
            ThrowIfDisposed();
            long target = origin switch
            {
                SeekOrigin.Begin => offset,
                SeekOrigin.Current => Interlocked.Read(ref _position) + offset,
                SeekOrigin.End => _engine.TotalUncompressedSize + offset,
                _ => throw new ArgumentOutOfRangeException(nameof(origin))
            };

            if (target < 0 || target > _engine.TotalUncompressedSize)
            {
                throw new ArgumentOutOfRangeException(nameof(offset));
            }

            Interlocked.Exchange(ref _position, target);
            return target;
        }

        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Flush() { }

        bool IGlobalBlockCacheOwner.GlobalIsProtected
        {
            get => _engine.GlobalIsProtected;
            set => _engine.GlobalIsProtected = value;
        }

        int IGlobalBlockCacheOwner.GlobalAccessCount
        {
            get => _engine.GlobalAccessCount;
            set => _engine.GlobalAccessCount = value;
        }

        long IGlobalBlockCacheOwner.TryEvictCachedBlocks() => TryEvictCachedBlocks();

        internal long TryEvictCachedBlocks() => _engine.TryEvictCachedBlocks();

        internal long EvictCachedBlocks() => _engine.EvictCachedBlocks();

        private void ThrowIfDisposed()
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                throw new ObjectDisposedException(nameof(RegisteredCodecBlockStream));
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0 && disposing)
            {
                _engine.Dispose();
            }

            base.Dispose(disposing);
        }
    }
}

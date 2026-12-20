#nullable enable
using K4os.Compression.LZ4;
using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;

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

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate nuint ZstdDecompressDelegate(IntPtr dst, nuint dstCapacity, IntPtr src, nuint compressedSize);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate uint ZstdIsErrorDelegate(nuint code);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate IntPtr ZstdGetErrorNameDelegate(nuint code);

        private sealed class NativeZstdBinding
        {
            public IntPtr LibraryHandle { get; }
            public string LibraryPath { get; }
            public ZstdDecompressDelegate Decompress { get; }
            public ZstdIsErrorDelegate IsError { get; }
            public ZstdGetErrorNameDelegate? GetErrorName { get; }

            public NativeZstdBinding(
                IntPtr libraryHandle,
                string libraryPath,
                ZstdDecompressDelegate decompress,
                ZstdIsErrorDelegate isError,
                ZstdGetErrorNameDelegate? getErrorName)
            {
                LibraryHandle = libraryHandle;
                LibraryPath = libraryPath;
                Decompress = decompress;
                IsError = isError;
                GetErrorName = getErrorName;
            }
        }

        private static readonly object NativeProbeLock = new();
        private static bool s_nativeProbed;
        private static NativeZstdBinding? s_nativeBinding;
        private static string? s_nativeProbeDiagnostic;
        private static string? s_lastEnvOverride;

        public static ZstdBlockCompressionProvider Instance { get; } = new(requireNativeLibrary: false);

        private readonly bool _requireNativeLibrary;
        private readonly int? _explicitCodecId;

        public ZstdBlockCompressionProvider(bool requireNativeLibrary = false, int? explicitCodecId = null)
        {
            _requireNativeLibrary = requireNativeLibrary;
            _explicitCodecId = explicitCodecId;
        }

        public string Name => _requireNativeLibrary ? "Zstd (Native)" : "Zstd";

        public bool IsAvailable => !_requireNativeLibrary || GetNativeBinding() != null;

        public string? UnavailableDiagnostic
        {
            get
            {
                if (IsAvailable)
                {
                    return null;
                }

                GetNativeBinding();
                return s_nativeProbeDiagnostic
                    ?? $"Native libzstd library could not be loaded. Set {LibraryPathEnvironmentVariable} or install system libzstd.";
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

            loadedLibraryPath = null;
            diagnostic = s_nativeProbeDiagnostic
                ?? $"Native libzstd library was not found. Set {LibraryPathEnvironmentVariable} to a valid libzstd library path.";
            return false;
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

            var native = GetNativeBinding();
            if (native != null)
            {
                return DecompressNative(native, compressed, destination);
            }

            if (_requireNativeLibrary)
            {
                throw new BlockCompressionUnavailableException(
                    Name,
                    codecId,
                    UnavailableDiagnostic ?? $"Native libzstd library is unavailable. Set {LibraryPathEnvironmentVariable} or install system libzstd.");
            }

            return DecompressManaged(compressed, destination);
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

            // Use native one-shot when loaded and block fits within a modest pooled buffer;
            // stream larger blocks through ZstdSharp.DecompressionStream to keep peak RAM bounded.
            var native = GetNativeBinding();
            if (native != null && expectedUncompressedSize <= 4L * 1024 * 1024)
            {
                int targetLen = (int)expectedUncompressedSize;
                byte[] rented = BigArrayPool<byte>.Shared.Rent(targetLen);
                try
                {
                    int written = DecompressNative(native, compressed, rented.AsSpan(0, targetLen));
                    if (written != targetLen)
                    {
                        throw new IOException($"Zstd decompression error, write {written} bytes but expected {targetLen} bytes");
                    }
                    destination.Write(rented, 0, targetLen);
                    return;
                }
                finally
                {
                    BigArrayPool<byte>.Shared.Return(rented);
                }
            }

            if (_requireNativeLibrary)
            {
                if (native == null)
                {
                    throw new BlockCompressionUnavailableException(
                        Name,
                        codecId,
                        UnavailableDiagnostic ?? $"Native libzstd library is unavailable. Set {LibraryPathEnvironmentVariable}.");
                }

                if (expectedUncompressedSize > int.MaxValue)
                {
                    throw new IOException($"Zstd block uncompressed size {expectedUncompressedSize} exceeds native one-shot buffer range.");
                }

                int targetLen = (int)expectedUncompressedSize;
                byte[] rented = BigArrayPool<byte>.Shared.Rent(targetLen);
                try
                {
                    int written = DecompressNative(native, compressed, rented.AsSpan(0, targetLen));
                    if (written != targetLen)
                    {
                        throw new IOException($"Zstd decompression error, write {written} bytes but expected {targetLen} bytes");
                    }
                    destination.Write(rented, 0, targetLen);
                    return;
                }
                finally
                {
                    BigArrayPool<byte>.Shared.Return(rented);
                }
            }

            byte[] srcBuffer = BigArrayPool<byte>.Shared.Rent(compressed.Length);
            byte[] copyBuffer = ArrayPool<byte>.Shared.Rent(128 * 1024);
            long totalWritten = 0;
            try
            {
                compressed.CopyTo(srcBuffer);
                using var input = new MemoryStream(srcBuffer, 0, compressed.Length, writable: false);
                using var decompressor = new ZstdSharp.DecompressionStream(input);
                int read;
                while ((read = decompressor.Read(copyBuffer, 0, (int)Math.Min(copyBuffer.Length, expectedUncompressedSize - totalWritten + 1))) > 0)
                {
                    totalWritten += read;
                    if (totalWritten > expectedUncompressedSize)
                    {
                        throw new IOException($"Zstd decompression error, the block holds more than the expected {expectedUncompressedSize} bytes");
                    }
                    destination.Write(copyBuffer, 0, read);
                }
            }
            catch (Exception ex) when (ex is ZstdSharp.ZstdException or EndOfStreamException)
            {
                throw new IOException($"Zstd decompression error: {ex.Message}", ex);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(copyBuffer);
                BigArrayPool<byte>.Shared.Return(srcBuffer);
            }

            if (totalWritten != expectedUncompressedSize)
            {
                throw new IOException($"Zstd decompression error, write {totalWritten} bytes but expected {expectedUncompressedSize} bytes");
            }
        }

        private static int DecompressManaged(ReadOnlySpan<byte> compressed, Span<byte> destination)
        {
            int written;
            try
            {
                using var decompressor = new ZstdSharp.Decompressor();
                written = decompressor.Unwrap(compressed, destination);
            }
            catch (ZstdSharp.ZstdException ex)
            {
                throw new IOException($"Zstd decompression error: {ex.Message}", ex);
            }

            if (written != destination.Length)
            {
                throw new IOException($"Zstd decompression error, write {written} bytes but expected {destination.Length} bytes");
            }

            return written;
        }

        private static int DecompressNative(NativeZstdBinding native, ReadOnlySpan<byte> compressed, Span<byte> destination)
        {
            byte[] srcArray = BigArrayPool<byte>.Shared.Rent(Math.Max(1, compressed.Length));
            byte[] dstArray = BigArrayPool<byte>.Shared.Rent(Math.Max(1, destination.Length));
            GCHandle srcPin = default;
            GCHandle dstPin = default;
            try
            {
                compressed.CopyTo(srcArray);
                srcPin = GCHandle.Alloc(srcArray, GCHandleType.Pinned);
                dstPin = GCHandle.Alloc(dstArray, GCHandleType.Pinned);
                nuint code = native.Decompress(
                    dstPin.AddrOfPinnedObject(),
                    (nuint)destination.Length,
                    srcPin.AddrOfPinnedObject(),
                    (nuint)compressed.Length);

                if (native.IsError(code) != 0)
                {
                    string errorName = "unknown error";
                    if (native.GetErrorName != null)
                    {
                        IntPtr errPtr = native.GetErrorName(code);
                        if (errPtr != IntPtr.Zero)
                        {
                            errorName = Marshal.PtrToStringUTF8(errPtr) ?? errorName;
                        }
                    }
                    throw new IOException($"Zstd native decompression error: {errorName}");
                }

                if (code > (nuint)int.MaxValue || (int)code != destination.Length)
                {
                    throw new IOException($"Zstd decompression error, write {code} bytes but expected {destination.Length} bytes");
                }

                int written = (int)code;
                dstArray.AsSpan(0, written).CopyTo(destination);
                return written;
            }
            finally
            {
                if (dstPin.IsAllocated) dstPin.Free();
                if (srcPin.IsAllocated) srcPin.Free();
                BigArrayPool<byte>.Shared.Return(dstArray);
                BigArrayPool<byte>.Shared.Return(srcArray);
            }
        }

        private static NativeZstdBinding? GetNativeBinding()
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
                    if (!NativeLibrary.TryLoad(candidate, out IntPtr handle))
                    {
                        continue;
                    }

                    if (NativeLibrary.TryGetExport(handle, "ZSTD_decompress", out IntPtr decPtr)
                        && NativeLibrary.TryGetExport(handle, "ZSTD_isError", out IntPtr errPtr))
                    {
                        NativeLibrary.TryGetExport(handle, "ZSTD_getErrorName", out IntPtr errNamePtr);
                        s_nativeBinding = new NativeZstdBinding(
                            handle,
                            candidate,
                            Marshal.GetDelegateForFunctionPointer<ZstdDecompressDelegate>(decPtr),
                            Marshal.GetDelegateForFunctionPointer<ZstdIsErrorDelegate>(errPtr),
                            errNamePtr != IntPtr.Zero
                                ? Marshal.GetDelegateForFunctionPointer<ZstdGetErrorNameDelegate>(errNamePtr)
                                : null);
                        s_nativeProbeDiagnostic = null;
                        return s_nativeBinding;
                    }

                    NativeLibrary.Free(handle);
                }

                s_nativeProbeDiagnostic = $"Native libzstd library could not be loaded (searched: {string.Join(", ", tried)}). " +
                    $"Set {LibraryPathEnvironmentVariable} to a valid libzstd library path.";
                return null;
            }
        }

        private static List<string> BuildCandidateLibraryNames(string? envOverride)
        {
            var result = new List<string>(6);
            if (!string.IsNullOrWhiteSpace(envOverride))
            {
                result.Add(envOverride.Trim());
            }

            if (OperatingSystem.IsWindows())
            {
                result.Add("libzstd.dll");
                result.Add("zstd.dll");
            }
            else if (OperatingSystem.IsMacOS())
            {
                result.Add("libzstd.1.dylib");
                result.Add("libzstd.dylib");
            }
            else
            {
                result.Add("libzstd.so.1");
                result.Add("libzstd.so");
            }

            return result;
        }
    }

    public sealed class OodleBlockCompressionProvider : IBlockCompressionProvider
    {
        public const string LibraryPathEnvironmentVariable = "ASSETSTUDIO_OODLE_LIB";

        public delegate int CustomOodleDecompressor(ReadOnlySpan<byte> compressed, Span<byte> destination, int codecId);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate nint OodleLzDecompressDelegate(
            IntPtr compBuf,
            nint compBufSize,
            IntPtr rawBuf,
            nint rawLen,
            int fuzzSafe,
            int checkCrc,
            int verbosity,
            IntPtr decBufBase,
            nint decBufSize,
            IntPtr fpCallback,
            IntPtr callbackUserData,
            IntPtr decoderMemory,
            nint decoderMemorySize,
            int threadMode);

        private sealed class NativeOodleBinding
        {
            public IntPtr LibraryHandle { get; }
            public string LibraryPath { get; }
            public OodleLzDecompressDelegate Decompress { get; }

            public NativeOodleBinding(IntPtr libraryHandle, string libraryPath, OodleLzDecompressDelegate decompress)
            {
                LibraryHandle = libraryHandle;
                LibraryPath = libraryPath;
                Decompress = decompress;
            }
        }

        private static readonly object NativeProbeLock = new();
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
                return s_nativeProbeDiagnostic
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

            loadedLibraryPath = null;
            diagnostic = s_nativeProbeDiagnostic
                ?? $"No native Oodle library was found. Set {LibraryPathEnvironmentVariable} to a user-supplied oo2core_* library path.";
            return false;
        }

        /// <summary>
        /// Recognizes standard OodleLZ 2-byte chunk headers (Kraken, Mermaid/Selkie, BitKnit, Leviathan, LZNA).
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

            byte algo = (byte)(header[1] & 0x0F);
            return algo is 0x06 or 0x0A or 0x0B or 0x0C or 0x0D;
        }

        public bool CanHandle(int codecId, ReadOnlySpan<byte> compressedHeader)
        {
            if (_explicitCodecId.HasValue)
            {
                return codecId == _explicitCodecId.Value;
            }

            return codecId > (int)CompressionType.Lzham && IsOodleFrame(compressedHeader);
        }

        public int Decompress(ReadOnlySpan<byte> compressed, Span<byte> destination, int codecId)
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

            byte[] srcArray = BigArrayPool<byte>.Shared.Rent(Math.Max(1, compressed.Length));
            byte[] dstArray = BigArrayPool<byte>.Shared.Rent(Math.Max(1, destination.Length));
            GCHandle srcPin = default;
            GCHandle dstPin = default;
            try
            {
                compressed.CopyTo(srcArray);
                srcPin = GCHandle.Alloc(srcArray, GCHandleType.Pinned);
                dstPin = GCHandle.Alloc(dstArray, GCHandleType.Pinned);

                nint result = native.Decompress(
                    srcPin.AddrOfPinnedObject(),
                    compressed.Length,
                    dstPin.AddrOfPinnedObject(),
                    destination.Length,
                    fuzzSafe: 1,
                    checkCrc: 0,
                    verbosity: 0,
                    decBufBase: IntPtr.Zero,
                    decBufSize: 0,
                    fpCallback: IntPtr.Zero,
                    callbackUserData: IntPtr.Zero,
                    decoderMemory: IntPtr.Zero,
                    decoderMemorySize: 0,
                    threadMode: 0);

                if (result != destination.Length)
                {
                    throw new IOException($"Oodle native decompression failed (returned {result}, expected {destination.Length} bytes).");
                }

                dstArray.AsSpan(0, destination.Length).CopyTo(destination);
                return destination.Length;
            }
            finally
            {
                if (dstPin.IsAllocated) dstPin.Free();
                if (srcPin.IsAllocated) srcPin.Free();
                BigArrayPool<byte>.Shared.Return(dstArray);
                BigArrayPool<byte>.Shared.Return(srcArray);
            }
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
                    if (!NativeLibrary.TryLoad(candidate, out IntPtr handle))
                    {
                        continue;
                    }

                    if (NativeLibrary.TryGetExport(handle, "OodleLZ_Decompress", out IntPtr symPtr))
                    {
                        s_nativeBinding = new NativeOodleBinding(
                            handle,
                            candidate,
                            Marshal.GetDelegateForFunctionPointer<OodleLzDecompressDelegate>(symPtr));
                        s_nativeProbeDiagnostic = null;
                        return s_nativeBinding;
                    }

                    NativeLibrary.Free(handle);
                }

                s_nativeProbeDiagnostic = $"Native Oodle library was not found (searched: {string.Join(", ", tried)}). " +
                    $"Set {LibraryPathEnvironmentVariable} to a user-supplied oo2core_* library path or register a custom IBlockCompressionProvider.";
                return null;
            }
        }

        private static List<string> BuildCandidateLibraryNames(string? envOverride)
        {
            var result = new List<string>(12);
            if (!string.IsNullOrWhiteSpace(envOverride))
            {
                result.Add(envOverride.Trim());
            }

            if (OperatingSystem.IsWindows())
            {
                string arch = Environment.Is64BitProcess ? "win64" : "win32";
                for (int ver = 9; ver >= 5; ver--)
                {
                    result.Add($"oo2core_{ver}_{arch}.dll");
                }
            }
            else if (OperatingSystem.IsMacOS())
            {
                result.Add("liboo2core.dylib");
                result.Add("liboo2core.9.dylib");
                result.Add("liboo2core.8.dylib");
            }
            else
            {
                result.Add("liboo2core.so");
                result.Add("liboo2core.so.9");
                result.Add("liboo2core.so.8");
                result.Add("liboo2core_9_linux64.so");
                result.Add("liboo2core_8_linux64.so");
            }

            return result;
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
    internal sealed class RegisteredCodecBlockStream : Stream, IGlobalBlockCacheOwner
    {
        private const int DefaultMaxCachedBlocks = 8;

        private struct CachedSlot
        {
            public int BlockIndex;
            public byte[]? Buffer;
            public int Length;
            public long LastUsedTick;
        }

        private readonly object _syncRoot = new();
        private readonly BundleFile.StorageBlock[] _blocksInfo;
        private readonly long[] _compressedOffsets;
        private readonly long[] _uncompressedOffsets;
        private readonly long _sourceBaseOffset;
        private readonly long _totalUncompressedSize;
        private readonly CachedSlot[] _cache;
        private readonly IBlockTransform? _blockTransform;
        private readonly IBlockCompressionProvider? _codecProviderOverride;
        private readonly bool _encryptUncompressedBlocks;

        private SharedFileHandle? _sharedHandle;
        private Stream? _ownedSourceStream;
        private IDisposable? _ownedDisposable;
        private LinkedListNode<IGlobalBlockCacheOwner>? _globalLruNode;
        private long _residentBytes;
        private long _position;
        private long _lruTick;
        private int _lastBlockIndex = -1;
        private long _decompressedBlockReadCount;
        private long _totalDecompressedBytes;
        private int _disposed;

        public object SyncRoot => _syncRoot;
        public int BlockCount => _blocksInfo.Length;
        public long DecompressedBlockReadCount => Volatile.Read(ref _decompressedBlockReadCount);
        internal long TotalDecompressedBytes => Volatile.Read(ref _totalDecompressedBytes);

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
            bool encryptUncompressedBlocks = false)
        {
            _sharedHandle = sharedHandle ?? throw new ArgumentNullException(nameof(sharedHandle));
            _sourceBaseOffset = sourceBaseOffset;
            _blocksInfo = blocksInfo;
            _compressedOffsets = compressedOffsets;
            _uncompressedOffsets = uncompressedOffsets;
            _totalUncompressedSize = totalUncompressedSize;
            _cache = CreateSlots(maxCachedBlocks);
            _blockTransform = blockTransform;
            _codecProviderOverride = codecProviderOverride;
            _encryptUncompressedBlocks = encryptUncompressedBlocks;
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
            bool encryptUncompressedBlocks = false)
        {
            _ownedSourceStream = ownedSourceStream ?? throw new ArgumentNullException(nameof(ownedSourceStream));
            _ownedDisposable = ownedDisposable;
            _sourceBaseOffset = sourceBaseOffset;
            _blocksInfo = blocksInfo;
            _compressedOffsets = compressedOffsets;
            _uncompressedOffsets = uncompressedOffsets;
            _totalUncompressedSize = totalUncompressedSize;
            _cache = CreateSlots(maxCachedBlocks);
            _blockTransform = blockTransform;
            _codecProviderOverride = codecProviderOverride;
            _encryptUncompressedBlocks = encryptUncompressedBlocks;
        }

        private static CachedSlot[] CreateSlots(int count)
        {
            int clamped = Math.Clamp(count, 1, 64);
            var slots = new CachedSlot[clamped];
            for (int i = 0; i < clamped; i++)
            {
                slots[i].BlockIndex = -1;
            }
            return slots;
        }

        public override bool CanRead => Volatile.Read(ref _disposed) == 0;
        public override bool CanSeek => Volatile.Read(ref _disposed) == 0;
        public override bool CanWrite => false;
        public override long Length => _totalUncompressedSize;

        public override long Position
        {
            get => Volatile.Read(ref _position);
            set
            {
                ThrowIfDisposed();
                if (value < 0 || value > _totalUncompressedSize)
                {
                    throw new ArgumentOutOfRangeException(nameof(value));
                }
                Volatile.Write(ref _position, value);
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

            int copied = 0;
            bool touchedCache = false;
            lock (_syncRoot)
            {
                ThrowIfDisposed();
                long pos = _position;
                if (pos >= _totalUncompressedSize)
                {
                    return 0;
                }

                int toRead = (int)Math.Min(buffer.Length, _totalUncompressedSize - pos);

                while (copied < toRead)
                {
                    int blockIdx = FindBlockIndexLocked(pos);
                    if (blockIdx < 0 || blockIdx >= _blocksInfo.Length)
                    {
                        break;
                    }

                    while (blockIdx < _blocksInfo.Length && _blocksInfo[blockIdx].uncompressedSize == 0)
                    {
                        blockIdx++;
                    }
                    if (blockIdx >= _blocksInfo.Length)
                    {
                        break;
                    }

                    long blockStart = _uncompressedOffsets[blockIdx];
                    long blockLen = _blocksInfo[blockIdx].uncompressedSize;
                    long offsetInBlock = pos - blockStart;
                    if (offsetInBlock < 0 || offsetInBlock >= blockLen)
                    {
                        break;
                    }

                    int remainingInBlock = (int)Math.Min(toRead - copied, blockLen - offsetInBlock);
                    bool isPlaintextUncompressed =
                        (CompressionType)(_blocksInfo[blockIdx].flags & StorageBlockFlags.CompressionTypeMask) == CompressionType.None
                        && !(_encryptUncompressedBlocks && _blockTransform != null);
                    if (isPlaintextUncompressed
                        && (remainingInBlock >= UnityFsBlockStream.DirectZeroCopyReadThresholdBytes || blockLen > int.MaxValue))
                    {
                        long sourceOffset = _sourceBaseOffset + _compressedOffsets[blockIdx] + offsetInBlock;
                        ReadExactFromSourceLocked(buffer.Slice(copied, remainingInBlock), sourceOffset);
                        copied += remainingInBlock;
                        pos += remainingInBlock;
                        continue;
                    }

                    byte[] blockData = GetOrLoadBlockLocked(blockIdx, out int loadedLength);
                    touchedCache = true;
                    int offsetInBuf = (int)offsetInBlock;
                    if (offsetInBuf >= loadedLength)
                    {
                        break;
                    }

                    int take = Math.Min(toRead - copied, loadedLength - offsetInBuf);
                    blockData.AsSpan(offsetInBuf, take).CopyTo(buffer.Slice(copied, take));
                    copied += take;
                    pos += take;
                }

                _position = pos;
            }

            if (touchedCache && UnityFsBlockStream.IsGlobalCacheOverLimit)
            {
                UnityFsBlockStream.TrimGlobalCacheIfNeeded(exclude: this);
            }

            return copied;
        }

        public override long Seek(long offset, SeekOrigin origin)
        {
            ThrowIfDisposed();
            long target = origin switch
            {
                SeekOrigin.Begin => offset,
                SeekOrigin.Current => Volatile.Read(ref _position) + offset,
                SeekOrigin.End => _totalUncompressedSize + offset,
                _ => throw new ArgumentOutOfRangeException(nameof(origin))
            };

            if (target < 0 || target > _totalUncompressedSize)
            {
                throw new ArgumentOutOfRangeException(nameof(offset));
            }

            Volatile.Write(ref _position, target);
            return target;
        }

        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Flush() { }

        private int FindBlockIndexLocked(long targetOffset)
        {
            int last = _lastBlockIndex;
            if ((uint)last < (uint)_blocksInfo.Length)
            {
                long start = _uncompressedOffsets[last];
                if (targetOffset >= start && targetOffset < start + _blocksInfo[last].uncompressedSize)
                {
                    return last;
                }
                int next = last + 1;
                if (next < _blocksInfo.Length)
                {
                    long nextStart = _uncompressedOffsets[next];
                    if (targetOffset >= nextStart && targetOffset < nextStart + _blocksInfo[next].uncompressedSize)
                    {
                        _lastBlockIndex = next;
                        return next;
                    }
                }
            }

            int lo = 0;
            int hi = _blocksInfo.Length - 1;
            int best = 0;
            while (lo <= hi)
            {
                int mid = lo + ((hi - lo) >> 1);
                if (_uncompressedOffsets[mid] <= targetOffset)
                {
                    best = mid;
                    lo = mid + 1;
                }
                else
                {
                    hi = mid - 1;
                }
            }

            _lastBlockIndex = best;
            return best;
        }

        private byte[] GetOrLoadBlockLocked(int blockIndex, out int loadedLength)
        {
            for (int i = 0; i < _cache.Length; i++)
            {
                if (_cache[i].BlockIndex == blockIndex && _cache[i].Buffer != null)
                {
                    _cache[i].LastUsedTick = ++_lruTick;
                    UnityFsBlockStream.TouchGlobalLru(this, ref _globalLruNode, _residentBytes);
                    loadedLength = _cache[i].Length;
                    return _cache[i].Buffer!;
                }
            }

            int slotIndex = 0;
            long oldestTick = long.MaxValue;
            for (int i = 0; i < _cache.Length; i++)
            {
                if (_cache[i].BlockIndex < 0)
                {
                    slotIndex = i;
                    break;
                }
                if (_cache[i].LastUsedTick < oldestTick)
                {
                    oldestTick = _cache[i].LastUsedTick;
                    slotIndex = i;
                }
            }

            var block = _blocksInfo[blockIndex];
            int codecId = (int)(block.flags & StorageBlockFlags.CompressionTypeMask);
            int uncompressedSize = checked((int)block.uncompressedSize);
            int compressedSize = checked((int)block.compressedSize);

            byte[]? dstBuffer = _cache[slotIndex].Buffer;
            if (dstBuffer == null || dstBuffer.Length < uncompressedSize)
            {
                if (dstBuffer != null)
                {
                    int oldLength = dstBuffer.Length;
                    _cache[slotIndex].Buffer = null;
                    _cache[slotIndex].BlockIndex = -1;
                    _cache[slotIndex].Length = 0;
                    BigArrayPool<byte>.Shared.Return(dstBuffer);
                    UnityFsBlockStream.AdjustGlobalResidentBytes(this, ref _globalLruNode, ref _residentBytes, -oldLength);
                }
                dstBuffer = BigArrayPool<byte>.Shared.Rent(Math.Max(1, uncompressedSize));
                _cache[slotIndex].Buffer = dstBuffer;
                UnityFsBlockStream.AdjustGlobalResidentBytes(this, ref _globalLruNode, ref _residentBytes, dstBuffer.Length);
            }
            else
            {
                UnityFsBlockStream.TouchGlobalLru(this, ref _globalLruNode, _residentBytes);
            }

            _cache[slotIndex].BlockIndex = -1;
            _cache[slotIndex].Length = 0;

            long readOffset = _sourceBaseOffset + _compressedOffsets[blockIndex];
            var compressionType = (CompressionType)codecId;
            if (compressionType == CompressionType.None)
            {
                var dstSpan = dstBuffer.AsSpan(0, uncompressedSize);
                ReadExactFromSourceLocked(dstSpan, readOffset);
                if (_encryptUncompressedBlocks)
                {
                    _blockTransform?.TransformInPlace(dstSpan, blockIndex);
                }
            }
            else
            {
                byte[] compScratch = BigArrayPool<byte>.Shared.Rent(Math.Max(1, compressedSize));
                try
                {
                    ReadExactFromSourceLocked(compScratch.AsSpan(0, compressedSize), readOffset);
                    var compSpan = compScratch.AsSpan(0, compressedSize);
                    _blockTransform?.TransformInPlace(compSpan, blockIndex);
                    var dstSpan = dstBuffer.AsSpan(0, uncompressedSize);

                    if (_codecProviderOverride != null && _codecProviderOverride.CanHandle(codecId, compSpan))
                    {
                        int written = _codecProviderOverride.Decompress(compSpan, dstSpan, codecId);
                        if (written != uncompressedSize)
                        {
                            throw new IOException($"Block codec '{_codecProviderOverride.Name}' decompression error at block {blockIndex}: wrote {written} bytes, expected {uncompressedSize} bytes.");
                        }
                    }
                    else
                    {
                        switch (compressionType)
                        {
                            case CompressionType.Lz4:
                            case CompressionType.Lz4HC:
                                BundleFile.ValidateLz4BlockBounds(block.compressedSize, block.uncompressedSize);
                                int lz4Written = LZ4Codec.Decode(compSpan, dstSpan);
                                if (lz4Written != uncompressedSize)
                                {
                                    throw new IOException($"LZ4 block decompression error at block {blockIndex}: wrote {lz4Written} bytes, expected {uncompressedSize} bytes.");
                                }
                                break;

                            case CompressionType.Lzma:
                                using (var lzmaIn = new MemoryStream(compScratch, 0, compressedSize, writable: false))
                                using (var lzmaOut = new MemoryStream(dstBuffer, 0, uncompressedSize, writable: true))
                                {
                                    SevenZipHelper.StreamDecompress(lzmaIn, lzmaOut, compressedSize, uncompressedSize);
                                    if (lzmaOut.Position != uncompressedSize)
                                    {
                                        throw new IOException($"LZMA block decompression error at block {blockIndex}: wrote {lzmaOut.Position} bytes, expected {uncompressedSize} bytes.");
                                    }
                                }
                                break;

                            default:
                                BlockCompressionRegistry.DecompressBlock(codecId, compSpan, dstSpan);
                                break;
                        }
                    }
                }
                finally
                {
                    BigArrayPool<byte>.Shared.Return(compScratch);
                }
            }

            _cache[slotIndex].BlockIndex = blockIndex;
            _cache[slotIndex].Length = uncompressedSize;
            _cache[slotIndex].LastUsedTick = ++_lruTick;
            Interlocked.Increment(ref _decompressedBlockReadCount);
            Interlocked.Add(ref _totalDecompressedBytes, uncompressedSize);

            loadedLength = uncompressedSize;
            return dstBuffer;
        }

        private long ReleaseAllCachedBuffersLocked()
        {
            for (int i = 0; i < _cache.Length; i++)
            {
                var buf = _cache[i].Buffer;
                _cache[i].Buffer = null;
                _cache[i].BlockIndex = -1;
                _cache[i].Length = 0;
                _cache[i].LastUsedTick = 0;
                if (buf != null)
                {
                    BigArrayPool<byte>.Shared.Return(buf);
                }
            }

            return UnityFsBlockStream.ReleaseGlobalResidentBytes(this, ref _globalLruNode, ref _residentBytes);
        }

        long IGlobalBlockCacheOwner.TryEvictCachedBlocks() => TryEvictCachedBlocks();

        internal long TryEvictCachedBlocks()
        {
            if (!Monitor.TryEnter(_syncRoot))
            {
                return 0;
            }

            try
            {
                return ReleaseAllCachedBuffersLocked();
            }
            finally
            {
                Monitor.Exit(_syncRoot);
            }
        }

        internal long EvictCachedBlocks()
        {
            lock (_syncRoot)
            {
                return ReleaseAllCachedBuffersLocked();
            }
        }

        private void ReadExactFromSourceLocked(Span<byte> destination, long sourceOffset)
        {
            if (destination.IsEmpty)
            {
                return;
            }

            var handle = _sharedHandle;
            if (handle != null)
            {
                int total = 0;
                while (total < destination.Length)
                {
                    int read = RandomAccess.Read(handle.SafeFileHandle, destination.Slice(total), sourceOffset + total);
                    if (read <= 0)
                    {
                        throw new EndOfStreamException($"Unexpected end of UnityFS bundle stream at offset {sourceOffset + total}.");
                    }
                    total += read;
                }
                return;
            }

            var stream = _ownedSourceStream;
            if (stream != null)
            {
                stream.Position = sourceOffset;
                int total = 0;
                while (total < destination.Length)
                {
                    int read = stream.Read(destination.Slice(total));
                    if (read <= 0)
                    {
                        throw new EndOfStreamException($"Unexpected end of UnityFS bundle stream at offset {sourceOffset + total}.");
                    }
                    total += read;
                }
                return;
            }

            throw new ObjectDisposedException(nameof(RegisteredCodecBlockStream));
        }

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
                lock (_syncRoot)
                {
                    ReleaseAllCachedBuffersLocked();

                    Interlocked.Exchange(ref _sharedHandle, null)?.Release();
                    var disposable = Interlocked.Exchange(ref _ownedDisposable, null);
                    var stream = Interlocked.Exchange(ref _ownedSourceStream, null);
                    if (disposable != null)
                    {
                        disposable.Dispose();
                    }
                    else
                    {
                        stream?.Dispose();
                    }
                }
            }

            base.Dispose(disposing);
        }
    }
}

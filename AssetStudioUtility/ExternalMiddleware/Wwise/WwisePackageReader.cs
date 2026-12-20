#nullable enable
using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;

namespace AssetStudio.ExternalMiddleware.Wwise
{
    public enum WwisePackageEntryKind
    {
        SoundBank = 0,
        StreamedWem = 1,
        ExternalSource = 2
    }

    public sealed class WwisePackageEntry
    {
        public WwisePackageEntryKind Kind { get; init; }
        public ulong Id { get; init; }
        public uint IdLow => unchecked((uint)Id);
        public uint LanguageId { get; init; }
        public string? LanguageName { get; init; }
        public uint BlockSize { get; init; }
        public long Offset { get; init; }
        public long Length { get; init; }
        public bool Is64BitId { get; init; }
    }

    public sealed class WwisePackageParseResult
    {
        public bool IsValid { get; init; }
        public bool IsBigEndian { get; init; }
        public bool IsObfuscated { get; init; }
        public bool IsProtectedOrEncrypted { get; init; }
        public uint HeaderSize { get; init; }
        public SeededFnvXorProfile? AppliedProfile { get; init; }
        public IReadOnlyDictionary<uint, string> Languages { get; init; } = new Dictionary<uint, string>();
        public IReadOnlyList<WwisePackageEntry> Entries { get; init; } = Array.Empty<WwisePackageEntry>();
        public IReadOnlyList<string> Diagnostics { get; init; } = Array.Empty<string>();
        public IReadOnlyDictionary<string, string> Metadata { get; init; } = new Dictionary<string, string>(StringComparer.Ordinal);
    }

    /// <summary>
    /// Stateless, seekable 32-bit FNV-like seeded XOR keystream transform parameterized exclusively
    /// by caller-supplied <see cref="SeededFnvXorProfile"/> constants.
    /// </summary>
    public static class SeededFnvXorTransform
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static uint DeriveWordKey(uint wordSeed, uint multiplier, uint xorConstant)
        {
            uint state = unchecked(((wordSeed & 0xFFu) ^ xorConstant) * multiplier);
            state = unchecked((state ^ ((wordSeed >> 8) & 0xFFu)) * multiplier);
            state = unchecked((state ^ ((wordSeed >> 16) & 0xFFu)) * multiplier);
            state = unchecked((state ^ ((wordSeed >> 24) & 0xFFu)) * multiplier);
            return state;
        }

        /// <summary>
        /// Transforms <paramref name="buffer"/> in place at logical byte offset <paramref name="logicalOffset"/>
        /// using <paramref name="seed"/>, <paramref name="multiplier"/>, and <paramref name="xorConstant"/>.
        /// </summary>
        public static void TransformInPlace(
            Span<byte> buffer,
            uint seed,
            long logicalOffset,
            uint multiplier,
            uint xorConstant)
        {
            if (buffer.IsEmpty)
            {
                return;
            }

            if (logicalOffset < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(logicalOffset), "Logical offset must be non-negative.");
            }

            uint wordIndex = unchecked(seed + (uint)(logicalOffset >> 2));
            int pos = 0;
            int remaining = buffer.Length;

            int alignment = (int)(logicalOffset & 3L);
            if (alignment != 0)
            {
                uint keyWord = DeriveWordKey(wordIndex, multiplier, xorConstant);
                int prefixLen = Math.Min(4 - alignment, remaining);
                for (int i = 0; i < prefixLen; i++)
                {
                    int shift = (alignment + i) * 8;
                    buffer[pos++] ^= (byte)((keyWord >> shift) & 0xFFu);
                }

                remaining -= prefixLen;
                wordIndex = unchecked(wordIndex + 1u);
            }

            int fullWords = remaining >> 2;
            for (int i = 0; i < fullWords; i++)
            {
                uint keyWord = DeriveWordKey(wordIndex, multiplier, xorConstant);
                var slice = buffer.Slice(pos, 4);
                uint raw = BinaryPrimitives.ReadUInt32LittleEndian(slice);
                BinaryPrimitives.WriteUInt32LittleEndian(slice, raw ^ keyWord);
                pos += 4;
                wordIndex = unchecked(wordIndex + 1u);
            }

            int tail = remaining & 3;
            if (tail > 0)
            {
                uint keyWord = DeriveWordKey(wordIndex, multiplier, xorConstant);
                for (int i = 0; i < tail; i++)
                {
                    buffer[pos++] ^= (byte)((keyWord >> (i * 8)) & 0xFFu);
                }
            }
        }
    }

    /// <summary>
    /// Seekable, read-only, zero-buffering stream wrapper that applies <see cref="SeededFnvXorTransform"/>
    /// on the fly as callers read or seek across a package entry slice.
    /// </summary>
    public sealed class SeededFnvXorStream : Stream
    {
        private readonly Stream _inner;
        private readonly uint _seed;
        private readonly uint _multiplier;
        private readonly uint _xorConstant;
        private readonly bool _leaveOpen;
        private bool _disposed;

        public SeededFnvXorStream(
            Stream inner,
            uint seed,
            uint multiplier,
            uint xorConstant,
            bool leaveOpen = false)
        {
            _inner = inner ?? throw new ArgumentNullException(nameof(inner));
            if (!inner.CanRead || !inner.CanSeek)
            {
                throw new ArgumentException("SeededFnvXorStream requires a readable and seekable inner stream.", nameof(inner));
            }

            _seed = seed;
            _multiplier = multiplier;
            _xorConstant = xorConstant;
            _leaveOpen = leaveOpen;
        }

        public override bool CanRead => !_disposed && _inner.CanRead;
        public override bool CanSeek => !_disposed && _inner.CanSeek;
        public override bool CanWrite => false;
        public override long Length
        {
            get
            {
                ThrowIfDisposed();
                return _inner.Length;
            }
        }

        public override long Position
        {
            get
            {
                ThrowIfDisposed();
                return _inner.Position;
            }
            set
            {
                ThrowIfDisposed();
                _inner.Position = value;
            }
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            ArgumentNullException.ThrowIfNull(buffer);
            if (offset < 0 || count < 0 || buffer.Length - offset < count)
            {
                throw new ArgumentOutOfRangeException(nameof(offset));
            }

            return Read(buffer.AsSpan(offset, count));
        }

        public override int Read(Span<byte> buffer)
        {
            ThrowIfDisposed();
            if (buffer.IsEmpty)
            {
                return 0;
            }

            long startOffset = _inner.Position;
            int bytesRead = _inner.Read(buffer);
            if (bytesRead > 0)
            {
                SeededFnvXorTransform.TransformInPlace(
                    buffer.Slice(0, bytesRead),
                    _seed,
                    startOffset,
                    _multiplier,
                    _xorConstant);
            }

            return bytesRead;
        }

        public override long Seek(long offset, SeekOrigin origin)
        {
            ThrowIfDisposed();
            return _inner.Seek(offset, origin);
        }

        public override void Flush() { }
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (!_disposed)
            {
                _disposed = true;
                if (disposing && !_leaveOpen)
                {
                    _inner.Dispose();
                }
            }

            base.Dispose(disposing);
        }

        private void ThrowIfDisposed()
        {
            if (_disposed)
            {
                throw new ObjectDisposedException(nameof(SeededFnvXorStream));
            }
        }
    }

    /// <summary>
    /// Memory-less, streaming parser for Wwise SoundBank Package (<c>.pck</c> / <c>AKPK</c>) archives.
    /// Reads only the package header tables into pooled buffers and opens individual SoundBank or WEM
    /// payloads lazily via zero-copy <see cref="SubStream"/> (optionally wrapped in <see cref="SeededFnvXorStream"/>
    /// when a user-supplied <see cref="SeededFnvXorProfile"/> matches an obfuscated package).
    /// </summary>
    public static class WwisePackageReader
    {
        public const int MinHeaderBytes = 24;

        public static bool HasAkpkSignature(ReadOnlySpan<byte> header)
        {
            return header.Length >= 4
                && header[0] == (byte)'A'
                && header[1] == (byte)'K'
                && header[2] == (byte)'P'
                && header[3] == (byte)'K';
        }

        public static bool MatchesAnyConfiguredMagic(
            ReadOnlySpan<byte> header,
            string? pathOrName,
            ExternalMiddlewareKeyProfileSet? keyProfiles)
        {
            if (header.Length < 4 || keyProfiles == null || keyProfiles.SeededFnvXorProfiles.Count == 0)
            {
                return false;
            }

            var candidates = keyProfiles.ResolveSeededFnvXorProfiles(pathOrName);
            for (int i = 0; i < candidates.Count; i++)
            {
                if (candidates[i].TryGetMagicBytes(out byte[] magic)
                    && magic.Length == 4
                    && header.Slice(0, 4).SequenceEqual(magic))
                {
                    return true;
                }
            }

            return false;
        }

        /// <summary>
        /// Parses a Wwise <c>.pck</c> archive directly from a seekable <see cref="Stream"/> without
        /// buffering entry payloads into RAM.
        /// </summary>
        public static WwisePackageParseResult Parse(
            Stream stream,
            ExternalResourceLimits? limits = null,
            string? pathOrName = null,
            ExternalMiddlewareKeyProfileSet? keyProfiles = null,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(stream);
            if (!stream.CanRead || !stream.CanSeek)
            {
                throw new ArgumentException("Wwise PCK streaming parser requires a readable and seekable stream.", nameof(stream));
            }

            limits ??= ExternalResourceLimits.Default;
            long streamLength = stream.Length;
            limits.EnsureWithinSizeLimit(streamLength, "Wwise PCK");

            var diagnostics = new List<string>();
            if (streamLength < MinHeaderBytes)
            {
                diagnostics.Add($"Wwise PCK stream is too small ({streamLength} bytes; minimum {MinHeaderBytes} bytes).");
                return new WwisePackageParseResult
                {
                    IsValid = false,
                    Diagnostics = diagnostics
                };
            }

            stream.Position = 0;
            Span<byte> prefix = stackalloc byte[12];
            if (ReadExactOrEof(stream, prefix) < 12)
            {
                diagnostics.Add("Failed to read Wwise PCK header prefix.");
                return new WwisePackageParseResult
                {
                    IsValid = false,
                    Diagnostics = diagnostics
                };
            }

            if (HasAkpkSignature(prefix))
            {
                return ParsePlaintextAkpk(stream, prefix, streamLength, limits, cancellationToken);
            }

            return TryParseObfuscatedAkpk(stream, prefix, streamLength, pathOrName, keyProfiles, limits, cancellationToken);
        }

        /// <summary>
        /// Opens a seekable, read-only stream over a single package entry without buffering the package.
        /// When <paramref name="profile"/> is supplied for an obfuscated package, entries whose payload
        /// does not already begin with a plaintext Wwise signature (<c>BKHD</c>, <c>RIFF</c>, <c>RIFX</c>)
        /// are transparently decrypted on read with <see cref="SeededFnvXorStream"/> using <see cref="WwisePackageEntry.IdLow"/>.
        /// </summary>
        public static Stream OpenEntryStream(
            Stream packageStream,
            WwisePackageEntry entry,
            SeededFnvXorProfile? profile = null,
            bool leavePackageOpen = true)
        {
            ArgumentNullException.ThrowIfNull(packageStream);
            ArgumentNullException.ThrowIfNull(entry);
            return OpenEntrySlice(packageStream, entry.Offset, entry.Length, entry.Kind, entry.IdLow, profile, leavePackageOpen);
        }

        internal static Stream OpenEntrySlice(
            Stream packageStream,
            long offset,
            long length,
            WwisePackageEntryKind kind,
            uint entrySeed,
            SeededFnvXorProfile? profile,
            bool leavePackageOpen)
        {
            if (offset < 0 || length < 0 || offset > packageStream.Length - length)
            {
                throw new InvalidDataException($"Wwise PCK entry slice ({offset}+{length}) exceeds container length ({packageStream.Length}).");
            }

            var subStream = new SubStream(packageStream, offset, length, leaveOpen: leavePackageOpen);
            if (profile == null || length < 4)
            {
                return subStream;
            }

            Span<byte> peek = stackalloc byte[4];
            int got = ReadExactOrEof(subStream, peek);
            subStream.Position = 0;
            if (got == 4 && IsPlaintextEntrySignature(peek, kind))
            {
                return subStream;
            }

            return new SeededFnvXorStream(
                subStream,
                entrySeed,
                profile.Multiplier,
                profile.XorConstant,
                leaveOpen: false);
        }

        private static bool IsPlaintextEntrySignature(ReadOnlySpan<byte> head4, WwisePackageEntryKind kind)
        {
            if (head4.Length < 4)
            {
                return false;
            }

            if (kind == WwisePackageEntryKind.SoundBank)
            {
                return head4[0] == (byte)'B' && head4[1] == (byte)'K' && head4[2] == (byte)'H' && head4[3] == (byte)'D';
            }

            return (head4[0] == (byte)'R' && head4[1] == (byte)'I' && head4[2] == (byte)'F'
                && (head4[3] == (byte)'F' || head4[3] == (byte)'X'));
        }

        private static WwisePackageParseResult ParsePlaintextAkpk(
            Stream stream,
            ReadOnlySpan<byte> prefix,
            long streamLength,
            ExternalResourceLimits limits,
            CancellationToken cancellationToken)
        {
            var diagnostics = new List<string>();
            uint flagLe = BinaryPrimitives.ReadUInt32LittleEndian(prefix.Slice(8, 4));
            bool isBigEndian;
            if (flagLe == 1u)
            {
                isBigEndian = false;
            }
            else if (BinaryPrimitives.ReverseEndianness(flagLe) == 1u)
            {
                isBigEndian = true;
            }
            else
            {
                diagnostics.Add($"Unsupported Wwise AKPK endianness flag 0x{flagLe:X8}.");
                return new WwisePackageParseResult
                {
                    IsValid = false,
                    Diagnostics = diagnostics
                };
            }

            uint headerSize = ReadUInt32(prefix.Slice(4, 4), isBigEndian);
            if (headerSize < 16u || 8L + headerSize > streamLength || headerSize > int.MaxValue)
            {
                diagnostics.Add($"Invalid Wwise AKPK header size {headerSize} for stream length {streamLength}.");
                return new WwisePackageParseResult
                {
                    IsValid = false,
                    Diagnostics = diagnostics
                };
            }

            int payloadBytes = (int)(headerSize - 4u);
            byte[] headerBuf = ArrayPool<byte>.Shared.Rent(payloadBytes);
            try
            {
                stream.Position = 12;
                if (ReadExactOrEof(stream, headerBuf.AsSpan(0, payloadBytes)) != payloadBytes)
                {
                    diagnostics.Add("Truncated Wwise AKPK header section.");
                    return new WwisePackageParseResult
                    {
                        IsValid = false,
                        Diagnostics = diagnostics
                    };
                }

                return ParseHeaderSections(
                    headerBuf.AsSpan(0, payloadBytes),
                    headerSize,
                    isBigEndian,
                    isObfuscated: false,
                    appliedProfile: null,
                    streamLength,
                    limits,
                    strictStructureOnly: false,
                    cancellationToken);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(headerBuf);
            }
        }

        private static WwisePackageParseResult TryParseObfuscatedAkpk(
            Stream stream,
            ReadOnlySpan<byte> prefix,
            long streamLength,
            string? pathOrName,
            ExternalMiddlewareKeyProfileSet? keyProfiles,
            ExternalResourceLimits limits,
            CancellationToken cancellationToken)
        {
            var diagnostics = new List<string>();
            IReadOnlyList<SeededFnvXorProfile> candidates = keyProfiles != null
                ? keyProfiles.ResolveSeededFnvXorProfiles(pathOrName)
                : Array.Empty<SeededFnvXorProfile>();

            if (candidates.Count == 0)
            {
                string magicHex = Convert.ToHexString(prefix.Slice(0, 4));
                diagnostics.Add(
                    $"Wwise package starts with non-standard header 0x{magicHex} and no seeded-XOR key profile is configured.");
                return new WwisePackageParseResult
                {
                    IsValid = false,
                    IsObfuscated = true,
                    IsProtectedOrEncrypted = true,
                    Diagnostics = diagnostics
                };
            }

            uint headerSize = BinaryPrimitives.ReadUInt32LittleEndian(prefix.Slice(4, 4));
            if (headerSize < 16u || 8L + headerSize > streamLength || headerSize > int.MaxValue)
            {
                diagnostics.Add($"Non-AKPK package header size {headerSize} is out of bounds for stream length {streamLength}.");
                return new WwisePackageParseResult
                {
                    IsValid = false,
                    IsProtectedOrEncrypted = true,
                    Diagnostics = diagnostics
                };
            }

            int payloadBytes = (int)(headerSize - 4u);
            byte[] encryptedHeader = ArrayPool<byte>.Shared.Rent(payloadBytes);
            byte[] scratchHeader = ArrayPool<byte>.Shared.Rent(payloadBytes);
            try
            {
                stream.Position = 12;
                if (ReadExactOrEof(stream, encryptedHeader.AsSpan(0, payloadBytes)) != payloadBytes)
                {
                    diagnostics.Add("Truncated obfuscated Wwise PCK header.");
                    return new WwisePackageParseResult
                    {
                        IsValid = false,
                        IsProtectedOrEncrypted = true,
                        Diagnostics = diagnostics
                    };
                }

                for (int i = 0; i < candidates.Count; i++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var profile = candidates[i];
                    if (profile.Multiplier == 0)
                    {
                        continue;
                    }

                    if (profile.TryGetMagicBytes(out byte[] expectedMagic)
                        && expectedMagic.Length == 4
                        && !prefix.Slice(0, 4).SequenceEqual(expectedMagic))
                    {
                        continue;
                    }

                    Buffer.BlockCopy(encryptedHeader, 0, scratchHeader, 0, payloadBytes);
                    Span<byte> candidateSpan = scratchHeader.AsSpan(0, payloadBytes);
                    SeededFnvXorTransform.TransformInPlace(
                        candidateSpan,
                        seed: headerSize,
                        logicalOffset: 0,
                        profile.Multiplier,
                        profile.XorConstant);

                    var parsed = ParseHeaderSections(
                        candidateSpan,
                        headerSize,
                        isBigEndian: false,
                        isObfuscated: true,
                        appliedProfile: profile,
                        streamLength,
                        limits,
                        strictStructureOnly: true,
                        cancellationToken);

                    if (!parsed.IsValid)
                    {
                        continue;
                    }

                    if (VerifySampleEntryWithProfile(stream, parsed.Entries, profile))
                    {
                        return parsed;
                    }
                }

                diagnostics.Add(
                    $"Failed to validate obfuscated Wwise PCK header against {candidates.Count} configured seeded-XOR profile(s).");
                return new WwisePackageParseResult
                {
                    IsValid = false,
                    IsObfuscated = true,
                    IsProtectedOrEncrypted = true,
                    Diagnostics = diagnostics
                };
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(encryptedHeader);
                ArrayPool<byte>.Shared.Return(scratchHeader);
            }
        }

        private static bool VerifySampleEntryWithProfile(
            Stream packageStream,
            IReadOnlyList<WwisePackageEntry> entries,
            SeededFnvXorProfile profile)
        {
            if (entries.Count == 0)
            {
                return true;
            }

            Span<byte> probe = stackalloc byte[4];
            for (int i = 0; i < entries.Count; i++)
            {
                var entry = entries[i];
                if (entry.Length < 4 || entry.Offset < 0 || entry.Offset > packageStream.Length - 4)
                {
                    continue;
                }

                packageStream.Position = entry.Offset;
                if (ReadExactOrEof(packageStream, probe) < 4)
                {
                    return false;
                }

                if (IsPlaintextEntrySignature(probe, entry.Kind))
                {
                    return true;
                }

                SeededFnvXorTransform.TransformInPlace(probe, entry.IdLow, 0, profile.Multiplier, profile.XorConstant);
                return IsPlaintextEntrySignature(probe, entry.Kind);
            }

            return true;
        }

        private static WwisePackageParseResult ParseHeaderSections(
            ReadOnlySpan<byte> headerBody,
            uint headerSize,
            bool isBigEndian,
            bool isObfuscated,
            SeededFnvXorProfile? appliedProfile,
            long streamLength,
            ExternalResourceLimits limits,
            bool strictStructureOnly,
            CancellationToken cancellationToken)
        {
            var diagnostics = new List<string>();
            if (headerBody.Length < 12)
            {
                diagnostics.Add("Wwise AKPK header body is smaller than sector size directory.");
                return new WwisePackageParseResult { IsValid = false, Diagnostics = diagnostics };
            }

            uint langsSize = ReadUInt32(headerBody.Slice(0, 4), isBigEndian);
            uint banksSize = ReadUInt32(headerBody.Slice(4, 4), isBigEndian);
            uint soundsSize = ReadUInt32(headerBody.Slice(8, 4), isBigEndian);
            int pos = 12;

            uint externalsSize = 0;
            ulong baseSum = (ulong)langsSize + banksSize + soundsSize + 16UL;
            if (baseSum < headerSize && headerSize - baseSum >= 4UL && pos + 4 <= headerBody.Length)
            {
                externalsSize = ReadUInt32(headerBody.Slice(pos, 4), isBigEndian);
                pos += 4;
            }

            ulong totalRequired = (ulong)pos + langsSize + banksSize + soundsSize + externalsSize;
            if (totalRequired > (ulong)headerBody.Length)
            {
                diagnostics.Add($"Wwise AKPK sector sizes ({totalRequired} bytes) exceed header body length ({headerBody.Length} bytes).");
                return new WwisePackageParseResult { IsValid = false, Diagnostics = diagnostics };
            }

            if (strictStructureOnly)
            {
                ulong slack = (ulong)headerBody.Length - totalRequired;
                if (slack >= 16UL)
                {
                    return new WwisePackageParseResult { IsValid = false, Diagnostics = diagnostics };
                }
            }

            var languages = new Dictionary<uint, string>();
            if (langsSize > 0)
            {
                var langSlice = headerBody.Slice(pos, (int)langsSize);
                if (!TryParseLanguages(langSlice, isBigEndian, languages, limits, diagnostics) && strictStructureOnly)
                {
                    return new WwisePackageParseResult { IsValid = false, Diagnostics = diagnostics };
                }

                pos += (int)langsSize;
            }

            var entries = new List<WwisePackageEntry>();
            int entryTotal = 0;

            if (banksSize > 0)
            {
                var slice = headerBody.Slice(pos, (int)banksSize);
                if (!TryParseEntrySector(
                        slice,
                        WwisePackageEntryKind.SoundBank,
                        isBigEndian,
                        languages,
                        streamLength,
                        limits,
                        ref entryTotal,
                        entries,
                        diagnostics,
                        strictStructureOnly,
                        cancellationToken))
                {
                    return new WwisePackageParseResult { IsValid = false, Diagnostics = diagnostics };
                }

                pos += (int)banksSize;
            }

            if (soundsSize > 0)
            {
                var slice = headerBody.Slice(pos, (int)soundsSize);
                if (!TryParseEntrySector(
                        slice,
                        WwisePackageEntryKind.StreamedWem,
                        isBigEndian,
                        languages,
                        streamLength,
                        limits,
                        ref entryTotal,
                        entries,
                        diagnostics,
                        strictStructureOnly,
                        cancellationToken))
                {
                    return new WwisePackageParseResult { IsValid = false, Diagnostics = diagnostics };
                }

                pos += (int)soundsSize;
            }

            if (externalsSize > 0)
            {
                var slice = headerBody.Slice(pos, (int)externalsSize);
                if (!TryParseEntrySector(
                        slice,
                        WwisePackageEntryKind.ExternalSource,
                        isBigEndian,
                        languages,
                        streamLength,
                        limits,
                        ref entryTotal,
                        entries,
                        diagnostics,
                        strictStructureOnly,
                        cancellationToken))
                {
                    return new WwisePackageParseResult { IsValid = false, Diagnostics = diagnostics };
                }
            }

            var metadata = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["containerKind"] = "WwisePCK",
                ["headerSize"] = headerSize.ToString(System.Globalization.CultureInfo.InvariantCulture),
                ["endianness"] = isBigEndian ? "BigEndian" : "LittleEndian",
                ["languageCount"] = languages.Count.ToString(System.Globalization.CultureInfo.InvariantCulture),
                ["entryCount"] = entries.Count.ToString(System.Globalization.CultureInfo.InvariantCulture)
            };

            if (isObfuscated)
            {
                metadata["obfuscated"] = "true";
                if (appliedProfile != null && !string.IsNullOrEmpty(appliedProfile.Name))
                {
                    metadata["keyProfile"] = appliedProfile.Name;
                }
            }

            return new WwisePackageParseResult
            {
                IsValid = true,
                IsBigEndian = isBigEndian,
                IsObfuscated = isObfuscated,
                IsProtectedOrEncrypted = false,
                HeaderSize = headerSize,
                AppliedProfile = appliedProfile,
                Languages = languages,
                Entries = entries,
                Diagnostics = diagnostics,
                Metadata = metadata
            };
        }

        private static bool TryParseLanguages(
            ReadOnlySpan<byte> section,
            bool isBigEndian,
            Dictionary<uint, string> languages,
            ExternalResourceLimits limits,
            List<string> diagnostics)
        {
            if (section.Length < 4)
            {
                diagnostics.Add("Wwise AKPK language map is truncated.");
                return false;
            }

            uint count = ReadUInt32(section.Slice(0, 4), isBigEndian);
            limits.EnsureWithinEntryLimit(count, "Wwise PCK languages");

            ulong tableBytes = 4UL + (ulong)count * 8UL;
            if (tableBytes > (ulong)section.Length)
            {
                diagnostics.Add($"Wwise AKPK language count ({count}) exceeds language map size ({section.Length} bytes).");
                return false;
            }

            for (uint i = 0; i < count; i++)
            {
                int entryPos = 4 + (int)(i * 8u);
                uint stringOffset = ReadUInt32(section.Slice(entryPos, 4), isBigEndian);
                uint languageId = ReadUInt32(section.Slice(entryPos + 4, 4), isBigEndian);

                if (stringOffset >= (uint)section.Length)
                {
                    diagnostics.Add($"Wwise AKPK language string offset {stringOffset} exceeds language map bounds.");
                    return false;
                }

                string name = ReadLanguageString(section.Slice((int)stringOffset), isBigEndian);
                languages[languageId] = name;
            }

            return true;
        }

        private static string ReadLanguageString(ReadOnlySpan<byte> slice, bool isBigEndian)
        {
            if (slice.IsEmpty)
            {
                return string.Empty;
            }

            // Standard Wwise packages encode language names as NUL-terminated UTF-16, while some
            // custom toolchains emit NUL-terminated UTF-8/ASCII. Detect UTF-16 by leading ASCII zero-byte.
            bool looksUtf16 = slice.Length >= 2 && (isBigEndian
                ? (slice[0] == 0 && slice[1] >= 0x20 && slice[1] < 0x7F)
                : (slice[1] == 0 && slice[0] >= 0x20 && slice[0] < 0x7F));

            if (looksUtf16)
            {
                int byteLen = 0;
                while (byteLen + 1 < slice.Length && !(slice[byteLen] == 0 && slice[byteLen + 1] == 0))
                {
                    byteLen += 2;
                }

                Encoding enc = isBigEndian ? Encoding.BigEndianUnicode : Encoding.Unicode;
                return enc.GetString(slice.Slice(0, byteLen));
            }

            int nul = slice.IndexOf((byte)0);
            ReadOnlySpan<byte> utf8Bytes = nul >= 0 ? slice.Slice(0, nul) : slice;
            return Encoding.UTF8.GetString(utf8Bytes);
        }

        private static bool TryParseEntrySector(
            ReadOnlySpan<byte> section,
            WwisePackageEntryKind kind,
            bool isBigEndian,
            Dictionary<uint, string> languages,
            long streamLength,
            ExternalResourceLimits limits,
            ref int totalEntryCount,
            List<WwisePackageEntry> entries,
            List<string> diagnostics,
            bool strictStructureOnly,
            CancellationToken cancellationToken)
        {
            if (section.Length < 4)
            {
                return !strictStructureOnly;
            }

            uint count = ReadUInt32(section.Slice(0, 4), isBigEndian);
            if (count == 0)
            {
                return true;
            }

            long remaining = section.Length - 4L;
            if (remaining < count * 20L)
            {
                diagnostics.Add($"Wwise AKPK {kind} entry count ({count}) exceeds sector size ({section.Length} bytes).");
                return false;
            }

            int entrySize = (int)(remaining / count);
            if (entrySize != 20 && entrySize != 24)
            {
                diagnostics.Add($"Unsupported Wwise AKPK {kind} entry stride ({entrySize} bytes).");
                return false;
            }

            if (strictStructureOnly && remaining != count * (long)entrySize)
            {
                return false;
            }

            bool isAltStride = entrySize == 24;
            bool isExternal64Id = isAltStride && kind == WwisePackageEntryKind.ExternalSource;

            for (uint i = 0; i < count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                totalEntryCount++;
                limits.EnsureWithinEntryLimit(totalEntryCount, "Wwise PCK entries");

                int p = 4 + (int)(i * (uint)entrySize);
                ulong id;
                uint blockSize;
                ulong fileSize;
                uint startBlock;
                uint languageId;

                if (isExternal64Id)
                {
                    uint idLow = ReadUInt32(section.Slice(p, 4), isBigEndian);
                    uint idHigh = ReadUInt32(section.Slice(p + 4, 4), isBigEndian);
                    id = ((ulong)idHigh << 32) | idLow;
                    blockSize = ReadUInt32(section.Slice(p + 8, 4), isBigEndian);
                    fileSize = ReadUInt32(section.Slice(p + 12, 4), isBigEndian);
                    startBlock = ReadUInt32(section.Slice(p + 16, 4), isBigEndian);
                    languageId = ReadUInt32(section.Slice(p + 20, 4), isBigEndian);
                }
                else if (isAltStride)
                {
                    id = ReadUInt32(section.Slice(p, 4), isBigEndian);
                    blockSize = ReadUInt32(section.Slice(p + 4, 4), isBigEndian);
                    fileSize = ReadUInt64(section.Slice(p + 8, 8), isBigEndian);
                    startBlock = ReadUInt32(section.Slice(p + 16, 4), isBigEndian);
                    languageId = ReadUInt32(section.Slice(p + 20, 4), isBigEndian);
                }
                else
                {
                    id = ReadUInt32(section.Slice(p, 4), isBigEndian);
                    blockSize = ReadUInt32(section.Slice(p + 4, 4), isBigEndian);
                    fileSize = ReadUInt32(section.Slice(p + 8, 4), isBigEndian);
                    startBlock = ReadUInt32(section.Slice(p + 12, 4), isBigEndian);
                    languageId = ReadUInt32(section.Slice(p + 16, 4), isBigEndian);
                }

                ulong byteOffsetU64 = blockSize != 0u
                    ? (ulong)startBlock * blockSize
                    : startBlock;

                if (byteOffsetU64 > (ulong)streamLength
                    || fileSize > (ulong)streamLength - byteOffsetU64
                    || byteOffsetU64 > long.MaxValue
                    || fileSize > long.MaxValue)
                {
                    diagnostics.Add($"Wwise AKPK {kind} entry {id} bounds ({byteOffsetU64}+{fileSize}) exceed package length ({streamLength}).");
                    if (strictStructureOnly)
                    {
                        return false;
                    }

                    continue;
                }

                languages.TryGetValue(languageId, out string? langName);
                entries.Add(new WwisePackageEntry
                {
                    Kind = kind,
                    Id = id,
                    LanguageId = languageId,
                    LanguageName = langName,
                    BlockSize = blockSize,
                    Offset = (long)byteOffsetU64,
                    Length = (long)fileSize,
                    Is64BitId = isExternal64Id
                });
            }

            return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static uint ReadUInt32(ReadOnlySpan<byte> span, bool bigEndian) =>
            bigEndian
                ? BinaryPrimitives.ReadUInt32BigEndian(span)
                : BinaryPrimitives.ReadUInt32LittleEndian(span);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static ulong ReadUInt64(ReadOnlySpan<byte> span, bool bigEndian) =>
            bigEndian
                ? BinaryPrimitives.ReadUInt64BigEndian(span)
                : BinaryPrimitives.ReadUInt64LittleEndian(span);

        private static int ReadExactOrEof(Stream stream, Span<byte> destination)
        {
            int total = 0;
            while (total < destination.Length)
            {
                int n = stream.Read(destination.Slice(total));
                if (n <= 0)
                {
                    break;
                }

                total += n;
            }

            return total;
        }
    }
}

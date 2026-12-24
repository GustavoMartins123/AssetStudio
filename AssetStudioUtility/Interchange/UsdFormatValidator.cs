#nullable enable
using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

namespace AssetStudio.Interchange
{
    public sealed class UsdzEntryValidationInfo
    {
        public string Name { get; init; } = string.Empty;
        public ushort CompressionMethod { get; init; }
        public long LocalHeaderOffset { get; init; }
        public long DataPayloadOffset { get; init; }
        public bool Is64ByteAligned { get; init; }
        public long UncompressedSize { get; init; }
        public bool Crc32Valid { get; init; }
    }

    public sealed class UsdValidationResult
    {
        public bool IsValid => Errors.Count == 0;
        public List<string> Errors { get; } = new();
        public List<string> Warnings { get; } = new();
        public bool IsUsdzPackage { get; internal set; }
        public int EntryCount { get; internal set; }
        public bool AllEntriesUncompressed { get; internal set; }
        public bool AllEntries64ByteAligned { get; internal set; }
        public string FirstEntryName { get; internal set; } = string.Empty;
        public string DefaultPrim { get; internal set; } = string.Empty;
        public string UpAxis { get; internal set; } = string.Empty;
        public double MetersPerUnit { get; internal set; }
        public int PrimCount { get; internal set; }
        public int XformCount { get; internal set; }
        public int MeshCount { get; internal set; }
        public int MaterialCount { get; internal set; }
        public int ShaderCount { get; internal set; }
        public int GeomSubsetCount { get; internal set; }
        public int TextureEntryCount { get; internal set; }
        public List<UsdzEntryValidationInfo> Entries { get; } = new();
    }

    /// <summary>
    /// Streaming structural validator for ASCII OpenUSD (.usda) layers and USDZ (.usdz) packages.
    /// Validates USDA syntax, metadata, prim framing, and USDZ STORE compression, 64-byte payload
    /// alignment, CRC-32 integrity, and root .usda entry validity without loading files into memory.
    /// </summary>
    public static class UsdFormatValidator
    {
        private const uint LocalFileHeaderSignature = 0x04034B50u;
        private const uint CentralDirectoryHeaderSignature = 0x02014B50u;
        private const uint EndOfCentralDirectorySignature = 0x06054B50u;
        private const uint Zip64EndOfCentralDirectorySignature = 0x06064B50u;
        private const uint Zip64EndOfCentralDirectoryLocatorSignature = 0x07064B50u;

        public static UsdValidationResult ValidateFile(string path)
        {
            var result = new UsdValidationResult();
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            {
                result.Errors.Add($"USD/USDZ file does not exist: '{path}'.");
                return result;
            }

            string ext = Path.GetExtension(path);
            if (string.Equals(ext, ".usdz", StringComparison.OrdinalIgnoreCase))
            {
                return ValidateUsdzFile(path);
            }

            // Sniff ZIP local header signature in case file lacks .usdz extension.
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024);
            if (fs.Length >= 4)
            {
                Span<byte> magic = stackalloc byte[4];
                if (fs.Read(magic) == 4 && BinaryPrimitives.ReadUInt32LittleEndian(magic) == LocalFileHeaderSignature)
                {
                    fs.Position = 0;
                    return ValidateUsdzStream(fs);
                }
                fs.Position = 0;
            }

            return ValidateUsdaStream(fs);
        }

        public static UsdValidationResult ValidateUsdaFile(string path)
        {
            var result = new UsdValidationResult();
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            {
                result.Errors.Add($"USDA file does not exist: '{path}'.");
                return result;
            }

            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024);
            return ValidateUsdaStream(fs);
        }

        public static UsdValidationResult ValidateUsdzFile(string path)
        {
            var result = new UsdValidationResult { IsUsdzPackage = true };
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            {
                result.Errors.Add($"USDZ file does not exist: '{path}'.");
                return result;
            }

            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024);
            return ValidateUsdzStream(fs);
        }

        public static UsdValidationResult ValidateUsdaStream(Stream stream)
        {
            ArgumentNullException.ThrowIfNull(stream);
            var result = new UsdValidationResult { IsUsdzPackage = false };
            ValidateUsdaInto(stream, result);
            return result;
        }

        public static UsdValidationResult ValidateUsdzStream(Stream stream)
        {
            ArgumentNullException.ThrowIfNull(stream);
            var result = new UsdValidationResult
            {
                IsUsdzPackage = true,
                AllEntriesUncompressed = true,
                AllEntries64ByteAligned = true
            };

            if (!stream.CanSeek)
            {
                result.Errors.Add("USDZ validation requires a seekable stream.");
                return result;
            }

            long length = stream.Length;
            if (length < 22)
            {
                result.Errors.Add($"USDZ file is too small ({length} bytes; minimum ZIP EOCD is 22 bytes).");
                return result;
            }

            if (!TryLocateEocd(stream, length, out long eocdOffset, out long entryCount, out long centralDirSize, out long centralDirOffset))
            {
                result.Errors.Add("USDZ archive is missing a valid ZIP End of Central Directory (EOCD) record.");
                return result;
            }

            if (entryCount <= 0)
            {
                result.Errors.Add("USDZ archive contains zero entries.");
                return result;
            }

            if (centralDirOffset < 0 || centralDirSize < 0 || centralDirOffset + centralDirSize > eocdOffset)
            {
                result.Errors.Add($"USDZ central directory bounds [{centralDirOffset}..{centralDirOffset + centralDirSize}] exceed archive bounds.");
                return result;
            }

            result.EntryCount = (int)Math.Min(entryCount, int.MaxValue);

            // Parse Central Directory entries sequentially.
            var cdEntries = new List<(string Name, ushort Method, ushort Flags, uint Crc32, long CompSize, long UncompSize, long LocalOffset)>();
            stream.Position = centralDirOffset;
            long cdEnd = centralDirOffset + centralDirSize;
            Span<byte> cdHeader = stackalloc byte[46];

            for (long i = 0; i < entryCount; i++)
            {
                if (stream.Position + 46 > cdEnd)
                {
                    result.Errors.Add($"Truncated ZIP central directory header at entry {i}.");
                    return result;
                }

                ReadExactly(stream, cdHeader);
                uint sig = BinaryPrimitives.ReadUInt32LittleEndian(cdHeader.Slice(0, 4));
                if (sig != CentralDirectoryHeaderSignature)
                {
                    result.Errors.Add($"Invalid ZIP central directory signature 0x{sig:X8} at entry {i}.");
                    return result;
                }

                ushort flags = BinaryPrimitives.ReadUInt16LittleEndian(cdHeader.Slice(8, 2));
                ushort method = BinaryPrimitives.ReadUInt16LittleEndian(cdHeader.Slice(10, 2));
                uint crc32 = BinaryPrimitives.ReadUInt32LittleEndian(cdHeader.Slice(16, 4));
                long compSize = BinaryPrimitives.ReadUInt32LittleEndian(cdHeader.Slice(20, 4));
                long uncompSize = BinaryPrimitives.ReadUInt32LittleEndian(cdHeader.Slice(24, 4));
                ushort nameLen = BinaryPrimitives.ReadUInt16LittleEndian(cdHeader.Slice(28, 2));
                ushort extraLen = BinaryPrimitives.ReadUInt16LittleEndian(cdHeader.Slice(30, 2));
                ushort commentLen = BinaryPrimitives.ReadUInt16LittleEndian(cdHeader.Slice(32, 2));
                long localOffset = BinaryPrimitives.ReadUInt32LittleEndian(cdHeader.Slice(42, 4));

                if (stream.Position + nameLen + extraLen + commentLen > cdEnd)
                {
                    result.Errors.Add($"Truncated ZIP central directory metadata for entry {i}.");
                    return result;
                }

                string name = string.Empty;
                if (nameLen > 0)
                {
                    byte[] nameBuf = ArrayPool<byte>.Shared.Rent(nameLen);
                    try
                    {
                        var nameSpan = nameBuf.AsSpan(0, nameLen);
                        ReadExactly(stream, nameSpan);
                        name = Encoding.UTF8.GetString(nameSpan);
                    }
                    finally
                    {
                        ArrayPool<byte>.Shared.Return(nameBuf);
                    }
                }

                if (extraLen > 0)
                {
                    byte[] extraBuf = ArrayPool<byte>.Shared.Rent(extraLen);
                    try
                    {
                        var extraSpan = extraBuf.AsSpan(0, extraLen);
                        ReadExactly(stream, extraSpan);
                        ParseZip64ExtraField(extraSpan, ref uncompSize, ref compSize, ref localOffset);
                    }
                    finally
                    {
                        ArrayPool<byte>.Shared.Return(extraBuf);
                    }
                }

                if (commentLen > 0)
                {
                    stream.Position += commentLen;
                }

                cdEntries.Add((name, method, flags, crc32, compSize, uncompSize, localOffset));
            }

            if (cdEntries.Count == 0)
            {
                result.Errors.Add("USDZ central directory parsed zero entries.");
                return result;
            }

            result.FirstEntryName = cdEntries[0].Name;
            string firstExt = Path.GetExtension(result.FirstEntryName);
            if (!string.Equals(firstExt, ".usda", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(firstExt, ".usdc", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(firstExt, ".usd", StringComparison.OrdinalIgnoreCase))
            {
                result.Errors.Add($"USDZ first entry must be a USD layer (.usda/.usdc/.usd), found '{result.FirstEntryName}'.");
            }

            // Visit each entry's Local File Header to verify method=0, flags, 64-byte payload alignment, and streaming CRC-32.
            Span<byte> lfh = stackalloc byte[30];
            long firstPayloadOffset = -1;
            long firstPayloadLength = -1;
            int textureEntries = 0;

            for (int i = 0; i < cdEntries.Count; i++)
            {
                var entry = cdEntries[i];
                if (entry.LocalOffset < 0 || entry.LocalOffset + 30 > centralDirOffset)
                {
                    result.Errors.Add($"USDZ entry '{entry.Name}' has out-of-bounds local header offset {entry.LocalOffset}.");
                    result.AllEntries64ByteAligned = false;
                    continue;
                }

                stream.Position = entry.LocalOffset;
                ReadExactly(stream, lfh);
                uint lfhSig = BinaryPrimitives.ReadUInt32LittleEndian(lfh.Slice(0, 4));
                if (lfhSig != LocalFileHeaderSignature)
                {
                    result.Errors.Add($"USDZ entry '{entry.Name}' has invalid local header signature 0x{lfhSig:X8}.");
                    continue;
                }

                ushort lfhFlags = BinaryPrimitives.ReadUInt16LittleEndian(lfh.Slice(6, 2));
                ushort lfhMethod = BinaryPrimitives.ReadUInt16LittleEndian(lfh.Slice(8, 2));
                ushort lfhNameLen = BinaryPrimitives.ReadUInt16LittleEndian(lfh.Slice(26, 2));
                ushort lfhExtraLen = BinaryPrimitives.ReadUInt16LittleEndian(lfh.Slice(28, 2));

                bool isUncompressed = entry.Method == 0 && lfhMethod == 0;
                if (!isUncompressed)
                {
                    result.AllEntriesUncompressed = false;
                    result.Errors.Add($"USDZ entry '{entry.Name}' uses compression method {lfhMethod} (USDZ requires uncompressed STORE method 0).");
                }

                if ((entry.Flags & 0x0001) != 0 || (lfhFlags & 0x0001) != 0)
                {
                    result.Errors.Add($"USDZ entry '{entry.Name}' is encrypted (USDZ prohibits encryption).");
                }
                if ((entry.Flags & 0x0008) != 0 || (lfhFlags & 0x0008) != 0)
                {
                    result.Errors.Add($"USDZ entry '{entry.Name}' uses a streaming data descriptor (bit 3); USDZ requires inline header sizes/CRC.");
                }
                if (entry.CompSize != entry.UncompSize)
                {
                    result.Errors.Add($"USDZ entry '{entry.Name}' compressed size ({entry.CompSize}) != uncompressed size ({entry.UncompSize}).");
                }

                long payloadOffset = entry.LocalOffset + 30L + lfhNameLen + lfhExtraLen;
                bool aligned64 = (payloadOffset % 64L) == 0L;
                if (!aligned64)
                {
                    result.AllEntries64ByteAligned = false;
                    result.Errors.Add($"USDZ entry '{entry.Name}' payload offset {payloadOffset} is not 64-byte aligned (remainder {payloadOffset % 64L}).");
                }

                bool crcValid = false;
                if (payloadOffset + entry.UncompSize > centralDirOffset)
                {
                    result.Errors.Add($"USDZ entry '{entry.Name}' payload [{payloadOffset}..{payloadOffset + entry.UncompSize}] exceeds central directory offset {centralDirOffset}.");
                }
                else
                {
                    uint computedCrc = ComputeStreamSliceCrc32(stream, payloadOffset, entry.UncompSize);
                    crcValid = computedCrc == entry.Crc32;
                    if (!crcValid)
                    {
                        result.Errors.Add($"USDZ entry '{entry.Name}' CRC-32 mismatch (expected 0x{entry.Crc32:X8}, actual 0x{computedCrc:X8}).");
                    }

                    if (i == 0)
                    {
                        firstPayloadOffset = payloadOffset;
                        firstPayloadLength = entry.UncompSize;
                    }
                }

                string entryExt = Path.GetExtension(entry.Name);
                if (entryExt.Equals(".png", StringComparison.OrdinalIgnoreCase)
                    || entryExt.Equals(".jpg", StringComparison.OrdinalIgnoreCase)
                    || entryExt.Equals(".jpeg", StringComparison.OrdinalIgnoreCase)
                    || entryExt.Equals(".webp", StringComparison.OrdinalIgnoreCase))
                {
                    textureEntries++;
                }

                result.Entries.Add(new UsdzEntryValidationInfo
                {
                    Name = entry.Name,
                    CompressionMethod = lfhMethod,
                    LocalHeaderOffset = entry.LocalOffset,
                    DataPayloadOffset = payloadOffset,
                    Is64ByteAligned = aligned64,
                    UncompressedSize = entry.UncompSize,
                    Crc32Valid = crcValid
                });
            }

            result.TextureEntryCount = textureEntries;

            // Validate the root .usda layer streamingly in place without copying the archive into RAM.
            if (firstPayloadOffset >= 0
                && firstPayloadLength >= 0
                && string.Equals(firstExt, ".usda", StringComparison.OrdinalIgnoreCase))
            {
                stream.Position = firstPayloadOffset;
                using var slice = new BoundedReadStream(stream, firstPayloadLength);
                ValidateUsdaInto(slice, result);
            }

            return result;
        }

        private static void ValidateUsdaInto(Stream stream, UsdValidationResult result)
        {
            using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, bufferSize: 64 * 1024, leaveOpen: true);

            string? firstLine = reader.ReadLine();
            if (firstLine == null)
            {
                result.Errors.Add("USDA stream is empty.");
                return;
            }

            string trimmedHeader = firstLine.Trim();
            if (!trimmedHeader.StartsWith("#usda ", StringComparison.Ordinal))
            {
                result.Errors.Add($"Invalid USDA header '{trimmedHeader}' (expected '#usda 1.0').");
                return;
            }

            int parenDepth = 0;
            int bracketDepth = 0;
            int braceDepth = 0;
            var topLevelPrims = new HashSet<string>(StringComparer.Ordinal);
            bool inLayerMetadata = false;
            bool seenLayerMetadata = false;
            bool hasNonFiniteToken = false;
            int lineNumber = 1;

            string? line;
            while ((line = reader.ReadLine()) != null)
            {
                lineNumber++;
                string trimmed = line.Trim();
                if (trimmed.Length == 0 || trimmed.StartsWith('#'))
                {
                    continue;
                }

                if (!seenLayerMetadata && braceDepth == 0 && trimmed == "(")
                {
                    inLayerMetadata = true;
                }

                if (inLayerMetadata)
                {
                    TryParseLayerMetadataLine(trimmed, result);
                }

                // Detect prim declarations (def <Type> "<Name>" ...).
                if (trimmed.StartsWith("def ", StringComparison.Ordinal))
                {
                    ParsePrimDeclaration(trimmed, braceDepth, result, topLevelPrims);
                }

                // Scan balanced delimiters outside string literals ("...") and asset paths (@...@) and comments (#).
                bool inQuotes = false;
                bool inAssetPath = false;
                bool escapeNext = false;
                for (int i = 0; i < line.Length; i++)
                {
                    char c = line[i];
                    if (inQuotes)
                    {
                        if (escapeNext)
                        {
                            escapeNext = false;
                        }
                        else if (c == '\\')
                        {
                            escapeNext = true;
                        }
                        else if (c == '"')
                        {
                            inQuotes = false;
                        }
                        continue;
                    }

                    if (inAssetPath)
                    {
                        if (c == '@')
                        {
                            inAssetPath = false;
                        }
                        continue;
                    }

                    if (c == '#')
                    {
                        break;
                    }
                    if (c == '"')
                    {
                        inQuotes = true;
                        continue;
                    }
                    if (c == '@')
                    {
                        inAssetPath = true;
                        continue;
                    }

                    switch (c)
                    {
                        case '(':
                            parenDepth++;
                            break;
                        case ')':
                            parenDepth--;
                            if (parenDepth < 0)
                            {
                                result.Errors.Add($"USDA unbalanced ')' at line {lineNumber}.");
                                return;
                            }
                            if (inLayerMetadata && parenDepth == 0)
                            {
                                inLayerMetadata = false;
                                seenLayerMetadata = true;
                            }
                            break;
                        case '[':
                            bracketDepth++;
                            break;
                        case ']':
                            bracketDepth--;
                            if (bracketDepth < 0)
                            {
                                result.Errors.Add($"USDA unbalanced ']' at line {lineNumber}.");
                                return;
                            }
                            break;
                        case '{':
                            braceDepth++;
                            break;
                        case '}':
                            braceDepth--;
                            if (braceDepth < 0)
                            {
                                result.Errors.Add($"USDA unbalanced '}}' at line {lineNumber}.");
                                return;
                            }
                            break;
                    }
                }

                if (inQuotes)
                {
                    result.Errors.Add($"USDA unterminated string literal at line {lineNumber}.");
                    return;
                }
                if (inAssetPath)
                {
                    result.Errors.Add($"USDA unterminated asset path '@' at line {lineNumber}.");
                    return;
                }

                if (!hasNonFiniteToken
                    && bracketDepth > 0
                    && (trimmed.Contains("NaN", StringComparison.Ordinal)
                        || trimmed.Contains("Infinity", StringComparison.Ordinal)))
                {
                    hasNonFiniteToken = true;
                    result.Errors.Add($"USDA numeric array contains non-finite value at line {lineNumber}.");
                }
            }

            if (parenDepth != 0)
            {
                result.Errors.Add($"USDA has unbalanced parentheses (remaining depth {parenDepth}).");
            }
            if (bracketDepth != 0)
            {
                result.Errors.Add($"USDA has unbalanced brackets (remaining depth {bracketDepth}).");
            }
            if (braceDepth != 0)
            {
                result.Errors.Add($"USDA has unbalanced braces (remaining depth {braceDepth}).");
            }
            if (result.PrimCount == 0)
            {
                result.Errors.Add("USDA layer declares zero prims.");
            }
            if (!string.IsNullOrEmpty(result.DefaultPrim) && !topLevelPrims.Contains(result.DefaultPrim))
            {
                result.Errors.Add($"USDA defaultPrim '{result.DefaultPrim}' does not match any top-level prim.");
            }
            if (!string.IsNullOrEmpty(result.UpAxis) && result.UpAxis is not ("Y" or "Z"))
            {
                result.Errors.Add($"USDA upAxis '{result.UpAxis}' is invalid (expected 'Y' or 'Z').");
            }
            if (result.MetersPerUnit < 0 || !double.IsFinite(result.MetersPerUnit))
            {
                result.Errors.Add($"USDA metersPerUnit ({result.MetersPerUnit}) must be finite and positive.");
            }
        }

        private static void TryParseLayerMetadataLine(string trimmed, UsdValidationResult result)
        {
            if (trimmed.StartsWith("defaultPrim", StringComparison.Ordinal))
            {
                string? val = ExtractQuotedString(trimmed);
                if (!string.IsNullOrEmpty(val))
                {
                    result.DefaultPrim = val;
                }
            }
            else if (trimmed.StartsWith("upAxis", StringComparison.Ordinal))
            {
                string? val = ExtractQuotedString(trimmed);
                if (!string.IsNullOrEmpty(val))
                {
                    result.UpAxis = val;
                }
            }
            else if (trimmed.StartsWith("metersPerUnit", StringComparison.Ordinal))
            {
                int eq = trimmed.IndexOf('=');
                if (eq >= 0 && double.TryParse(trimmed[(eq + 1)..].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double mpu))
                {
                    result.MetersPerUnit = mpu;
                }
            }
        }

        private static void ParsePrimDeclaration(
            string trimmed,
            int braceDepth,
            UsdValidationResult result,
            HashSet<string> topLevelPrims)
        {
            result.PrimCount++;
            int firstQuote = trimmed.IndexOf('"');
            if (firstQuote > 4)
            {
                string primType = trimmed[4..firstQuote].Trim();
                switch (primType)
                {
                    case "Xform": result.XformCount++; break;
                    case "Mesh": result.MeshCount++; break;
                    case "Material": result.MaterialCount++; break;
                    case "Shader": result.ShaderCount++; break;
                    case "GeomSubset": result.GeomSubsetCount++; break;
                }

                string? primName = ExtractQuotedString(trimmed);
                if (braceDepth == 0 && !string.IsNullOrEmpty(primName))
                {
                    topLevelPrims.Add(primName);
                }
            }
        }

        private static string? ExtractQuotedString(string text)
        {
            int first = text.IndexOf('"');
            if (first < 0)
            {
                return null;
            }
            int second = text.IndexOf('"', first + 1);
            if (second <= first)
            {
                return null;
            }
            return text[(first + 1)..second];
        }

        private static bool TryLocateEocd(
            Stream stream,
            long length,
            out long eocdOffset,
            out long entryCount,
            out long centralDirSize,
            out long centralDirOffset)
        {
            eocdOffset = -1;
            entryCount = 0;
            centralDirSize = 0;
            centralDirOffset = 0;

            int searchLen = (int)Math.Min(length, 65535 + 22);
            long searchStart = length - searchLen;
            byte[] tail = ArrayPool<byte>.Shared.Rent(searchLen);
            try
            {
                stream.Position = searchStart;
                ReadExactly(stream, tail.AsSpan(0, searchLen));

                for (int i = searchLen - 22; i >= 0; i--)
                {
                    if (BinaryPrimitives.ReadUInt32LittleEndian(tail.AsSpan(i, 4)) == EndOfCentralDirectorySignature)
                    {
                        ushort commentLen = BinaryPrimitives.ReadUInt16LittleEndian(tail.AsSpan(i + 20, 2));
                        if (i + 22 + commentLen == searchLen)
                        {
                            eocdOffset = searchStart + i;
                            entryCount = BinaryPrimitives.ReadUInt16LittleEndian(tail.AsSpan(i + 10, 2));
                            centralDirSize = BinaryPrimitives.ReadUInt32LittleEndian(tail.AsSpan(i + 12, 4));
                            centralDirOffset = BinaryPrimitives.ReadUInt32LittleEndian(tail.AsSpan(i + 16, 4));

                            if (entryCount == ushort.MaxValue
                                || centralDirSize == uint.MaxValue
                                || centralDirOffset == uint.MaxValue)
                            {
                                TryReadZip64Eocd(stream, eocdOffset, ref entryCount, ref centralDirSize, ref centralDirOffset);
                            }

                            return true;
                        }
                    }
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(tail);
            }

            return false;
        }

        private static void TryReadZip64Eocd(
            Stream stream,
            long eocdOffset,
            ref long entryCount,
            ref long centralDirSize,
            ref long centralDirOffset)
        {
            if (eocdOffset < 20)
            {
                return;
            }

            Span<byte> loc = stackalloc byte[20];
            stream.Position = eocdOffset - 20;
            ReadExactly(stream, loc);
            if (BinaryPrimitives.ReadUInt32LittleEndian(loc.Slice(0, 4)) != Zip64EndOfCentralDirectoryLocatorSignature)
            {
                return;
            }

            long z64EocdOffset = checked((long)BinaryPrimitives.ReadUInt64LittleEndian(loc.Slice(8, 8)));
            if (z64EocdOffset < 0 || z64EocdOffset + 56 > eocdOffset - 20)
            {
                return;
            }

            Span<byte> z64 = stackalloc byte[56];
            stream.Position = z64EocdOffset;
            ReadExactly(stream, z64);
            if (BinaryPrimitives.ReadUInt32LittleEndian(z64.Slice(0, 4)) != Zip64EndOfCentralDirectorySignature)
            {
                return;
            }

            entryCount = checked((long)BinaryPrimitives.ReadUInt64LittleEndian(z64.Slice(32, 8)));
            centralDirSize = checked((long)BinaryPrimitives.ReadUInt64LittleEndian(z64.Slice(40, 8)));
            centralDirOffset = checked((long)BinaryPrimitives.ReadUInt64LittleEndian(z64.Slice(48, 8)));
        }

        private static void ParseZip64ExtraField(ReadOnlySpan<byte> extra, ref long uncompSize, ref long compSize, ref long localOffset)
        {
            int pos = 0;
            while (pos + 4 <= extra.Length)
            {
                ushort id = BinaryPrimitives.ReadUInt16LittleEndian(extra.Slice(pos, 2));
                ushort size = BinaryPrimitives.ReadUInt16LittleEndian(extra.Slice(pos + 2, 2));
                pos += 4;
                if (pos + size > extra.Length)
                {
                    break;
                }

                if (id == 0x0001)
                {
                    int p = pos;
                    int end = pos + size;
                    if (uncompSize == uint.MaxValue && p + 8 <= end)
                    {
                        uncompSize = checked((long)BinaryPrimitives.ReadUInt64LittleEndian(extra.Slice(p, 8)));
                        p += 8;
                    }
                    if (compSize == uint.MaxValue && p + 8 <= end)
                    {
                        compSize = checked((long)BinaryPrimitives.ReadUInt64LittleEndian(extra.Slice(p, 8)));
                        p += 8;
                    }
                    if (localOffset == uint.MaxValue && p + 8 <= end)
                    {
                        localOffset = checked((long)BinaryPrimitives.ReadUInt64LittleEndian(extra.Slice(p, 8)));
                    }
                    break;
                }

                pos += size;
            }
        }

        private static uint ComputeStreamSliceCrc32(Stream stream, long offset, long length)
        {
            stream.Position = offset;
            byte[] buffer = ArrayPool<byte>.Shared.Rent(64 * 1024);
            try
            {
                uint crc = 0xFFFFFFFFu;
                long remaining = length;
                while (remaining > 0)
                {
                    int toRead = (int)Math.Min(buffer.Length, remaining);
                    int read = stream.Read(buffer, 0, toRead);
                    if (read <= 0)
                    {
                        throw new EndOfStreamException("Unexpected end of stream while verifying USDZ entry CRC-32.");
                    }
                    crc = UsdzPackageWriter.UpdateCrc32(crc, buffer.AsSpan(0, read));
                    remaining -= read;
                }
                return ~crc;
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
        }

        private static void ReadExactly(Stream stream, Span<byte> destination)
        {
            int total = 0;
            while (total < destination.Length)
            {
                int read = stream.Read(destination.Slice(total));
                if (read <= 0)
                {
                    throw new EndOfStreamException("Unexpected end of USDZ stream.");
                }
                total += read;
            }
        }

        private sealed class BoundedReadStream : Stream
        {
            private readonly Stream _inner;
            private long _remaining;

            public BoundedReadStream(Stream inner, long length)
            {
                _inner = inner;
                _remaining = length;
            }

            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => false;
            public override long Length => throw new NotSupportedException();
            public override long Position
            {
                get => throw new NotSupportedException();
                set => throw new NotSupportedException();
            }

            public override int Read(byte[] buffer, int offset, int count)
            {
                if (_remaining <= 0 || count <= 0)
                {
                    return 0;
                }
                int toRead = (int)Math.Min(count, _remaining);
                int read = _inner.Read(buffer, offset, toRead);
                _remaining -= read;
                return read;
            }

            public override void Flush() { }
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        }
    }
}

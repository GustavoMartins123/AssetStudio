using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text;

namespace AssetStudio.Interchange
{
    /// <summary>
    /// Structural and semantic validator for binary FBX (7400 32-bit / 7500 64-bit) and ASCII FBX files.
    /// Validates binary header/version/footer, node tree framing, geometry/UV/normal/tangent/color layers,
    /// deformers (skinning clusters and blend shapes), materials, bind poses, connections, and animation stacks/curves.
    /// </summary>
    public static class FbxFormatValidator
    {
        private static readonly byte[] BinaryHeaderMagic = Encoding.ASCII.GetBytes("Kaydara FBX Binary  \0\u001a\0");
        private static readonly byte[] StandardFooterId = { 0xfa, 0xbc, 0xab, 0x09, 0xd0, 0xc8, 0xd4, 0x66, 0xb1, 0x76, 0xfb, 0x83, 0x1c, 0xf7, 0x26, 0x7e };
        private static readonly byte[] StandardFooterExtMagic = { 0xf8, 0x5a, 0x8c, 0x6a, 0xde, 0xf5, 0xd9, 0x7e, 0xec, 0xe9, 0x0c, 0xe3, 0x75, 0x8f, 0x29, 0x0b };
        private const int ArrayValidationChunkBytes = 64 * 1024;

        private sealed class ArrayPropertySummary
        {
            public char TypeCode { get; init; }
            public int Length { get; init; }
            public int FirstNonFiniteIndex { get; set; } = -1;
            public int FirstNonMonotonicIndex { get; set; } = -1;
            public long FirstNonMonotonicPrev { get; set; }
            public long FirstNonMonotonicCurr { get; set; }
            public int FirstNegativeIndex { get; set; } = -1;
            public int FirstNegativeValue { get; set; }
            public int MaxIndex { get; set; } = int.MinValue;
            public int MaxIndexPos { get; set; } = -1;
        }

        private sealed class BoundedReadStream : Stream
        {
            private readonly Stream _inner;
            private long _remaining;

            public BoundedReadStream(Stream inner, long maxBytes)
            {
                _inner = inner;
                _remaining = maxBytes;
            }

            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => false;
            public override long Length => throw new NotSupportedException();
            public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
            public override void Flush() { }

            public override int Read(byte[] buffer, int offset, int count)
            {
                if (_remaining <= 0 || count <= 0)
                {
                    return 0;
                }

                int toRead = (int)Math.Min(count, _remaining);
                int read = _inner.Read(buffer, offset, toRead);
                if (read > 0)
                {
                    _remaining -= read;
                }
                return read;
            }

            public override int Read(Span<byte> buffer)
            {
                if (_remaining <= 0 || buffer.IsEmpty)
                {
                    return 0;
                }

                int toRead = (int)Math.Min(buffer.Length, _remaining);
                int read = _inner.Read(buffer.Slice(0, toRead));
                if (read > 0)
                {
                    _remaining -= read;
                }
                return read;
            }

            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        }

        private sealed class ParsedFbxNode
        {
            public string Name { get; }
            public List<object?> Properties { get; } = new();
            public List<ParsedFbxNode> Children { get; } = new();

            public ParsedFbxNode(string name)
            {
                Name = name;
            }

            public ParsedFbxNode? FindChild(string name)
            {
                for (int i = 0; i < Children.Count; i++)
                {
                    if (string.Equals(Children[i].Name, name, StringComparison.Ordinal))
                    {
                        return Children[i];
                    }
                }
                return null;
            }
        }

        public static FbxValidationResult ValidateFile(string path)
        {
            var result = new FbxValidationResult();
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            {
                result.Errors.Add($"FBX file does not exist: '{path}'.");
                return result;
            }

            using var fs = new FileStream(path, new FileStreamOptions
            {
                Mode = FileMode.Open,
                Access = FileAccess.Read,
                Share = FileShare.ReadWrite | FileShare.Delete,
                BufferSize = 65536,
                Options = FileOptions.SequentialScan
            });

            long fileLength = fs.Length;
            if (fileLength < 27)
            {
                result.Errors.Add($"FBX payload is too small ({fileLength} bytes).");
                return result;
            }

            Span<byte> header = stackalloc byte[27];
            fs.ReadExactly(header);

            if (IsBinaryHeader(header))
            {
                result.IsBinary = true;
                ValidateBinaryStream(fs, fileLength, header, result);
            }
            else
            {
                result.IsBinary = false;
                fs.Position = 0;
                ValidateAsciiStream(fs, result);
            }

            return result;
        }

        public static FbxValidationResult ValidateBytes(ReadOnlySpan<byte> bytes)
        {
            var result = new FbxValidationResult();
            if (bytes.Length < 27)
            {
                result.Errors.Add($"FBX payload is too small ({bytes.Length} bytes).");
                return result;
            }

            if (IsBinaryHeader(bytes))
            {
                result.IsBinary = true;
                ValidateBinary(bytes, result);
            }
            else
            {
                result.IsBinary = false;
                ValidateAscii(bytes, result);
            }

            return result;
        }

        private static bool IsBinaryHeader(ReadOnlySpan<byte> bytes)
        {
            if (bytes.Length < BinaryHeaderMagic.Length + 4)
            {
                return false;
            }
            return bytes.Slice(0, BinaryHeaderMagic.Length).SequenceEqual(BinaryHeaderMagic);
        }

        private static void ValidateBinaryStream(FileStream stream, long fileLength, ReadOnlySpan<byte> header, FbxValidationResult result)
        {
            int version = BinaryPrimitives.ReadInt32LittleEndian(header.Slice(BinaryHeaderMagic.Length, 4));
            result.Version = version;
            if (version < 7100 || version > 7700)
            {
                result.Errors.Add($"Unsupported binary FBX version {version} (expected 7100..7700).");
                return;
            }

            bool is64Bit = version >= 7500;
            int sentinelSize = is64Bit ? 25 : 13;
            long pos = BinaryHeaderMagic.Length + 4;
            var topNodes = new List<ParsedFbxNode>();
            bool foundTopSentinel = false;
            int totalNodes = 0;
            Span<byte> sentinelBuf = stackalloc byte[25];
            byte[] chunkBuf = ArrayPool<byte>.Shared.Rent(ArrayValidationChunkBytes);
            try
            {
                while (pos < fileLength)
                {
                    if (pos + sentinelSize > fileLength)
                    {
                        result.Errors.Add($"Truncated top-level FBX node header at offset {pos}.");
                        return;
                    }

                    if (stream.Position != pos)
                    {
                        stream.Position = pos;
                    }
                    stream.ReadExactly(sentinelBuf.Slice(0, sentinelSize));
                    if (IsNullSentinel(sentinelBuf, 0, is64Bit))
                    {
                        pos += sentinelSize;
                        foundTopSentinel = true;
                        break;
                    }

                    var node = ReadBinaryNodeStream(stream, fileLength, sentinelBuf.Slice(0, sentinelSize), ref pos, is64Bit, chunkBuf, result, ref totalNodes, depth: 0);
                    if (node == null)
                    {
                        return;
                    }
                    topNodes.Add(node);
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(chunkBuf);
            }

            result.NodeCount = totalNodes;
            if (!foundTopSentinel)
            {
                result.Errors.Add("Binary FBX stream is missing the top-level null sentinel record.");
            }

            ValidateBinaryFooterStream(stream, fileLength, pos, version, result);
            ValidateSemanticTree(topNodes, result);
        }

        private static void ValidateBinaryFooterStream(FileStream stream, long fileLength, long footerOffset, int expectedVersion, FbxValidationResult result)
        {
            long remaining = fileLength - footerOffset;
            if (remaining < 16 + 4 + 1 + 4 + 120 + 16)
            {
                result.Warnings.Add($"Binary FBX footer is shorter than standard Autodesk footer ({remaining} bytes remaining).");
                return;
            }

            Span<byte> footId = stackalloc byte[16];
            stream.Position = footerOffset;
            stream.ReadExactly(footId);
            bool hasFootId = footId.SequenceEqual(StandardFooterId);

            Span<byte> extMagic = stackalloc byte[16];
            stream.Position = fileLength - 16;
            stream.ReadExactly(extMagic);
            bool hasExtMagic = extMagic.SequenceEqual(StandardFooterExtMagic);

            long versionPos = fileLength - 16 - 120 - 4;
            int footerVersion = -1;
            if (versionPos >= footerOffset)
            {
                Span<byte> verBuf = stackalloc byte[4];
                stream.Position = versionPos;
                stream.ReadExactly(verBuf);
                footerVersion = BinaryPrimitives.ReadInt32LittleEndian(verBuf);
            }

            result.HasFooter = hasFootId && hasExtMagic && footerVersion == expectedVersion;
            if (!hasFootId)
            {
                result.Warnings.Add("Binary FBX footer FootId does not match the canonical Autodesk footer ID.");
            }
            if (!hasExtMagic)
            {
                result.Errors.Add("Binary FBX footer extension magic does not match the canonical Autodesk trailer.");
            }
            if (footerVersion != expectedVersion)
            {
                result.Errors.Add($"Binary FBX footer version ({footerVersion}) does not match header version ({expectedVersion}).");
            }
        }

        private static ParsedFbxNode? ReadBinaryNodeStream(
            FileStream stream,
            long fileLength,
            ReadOnlySpan<byte> nodeHeader,
            ref long pos,
            bool is64Bit,
            byte[] chunkBuf,
            FbxValidationResult result,
            ref int totalNodes,
            int depth)
        {
            if (depth > 128)
            {
                result.Errors.Add("FBX node nesting depth exceeded safety limit (128).");
                return null;
            }

            long endOffset;
            long numProperties;
            long propListLen;
            int nameLen;
            long headerStart = pos;

            if (is64Bit)
            {
                endOffset = checked((long)BinaryPrimitives.ReadUInt64LittleEndian(nodeHeader.Slice(0, 8)));
                numProperties = checked((long)BinaryPrimitives.ReadUInt64LittleEndian(nodeHeader.Slice(8, 8)));
                propListLen = checked((long)BinaryPrimitives.ReadUInt64LittleEndian(nodeHeader.Slice(16, 8)));
                nameLen = nodeHeader[24];
                pos += 25;
            }
            else
            {
                endOffset = BinaryPrimitives.ReadUInt32LittleEndian(nodeHeader.Slice(0, 4));
                numProperties = BinaryPrimitives.ReadUInt32LittleEndian(nodeHeader.Slice(4, 4));
                propListLen = BinaryPrimitives.ReadUInt32LittleEndian(nodeHeader.Slice(8, 4));
                nameLen = nodeHeader[12];
                pos += 13;
            }

            if (pos + nameLen > fileLength)
            {
                result.Errors.Add($"FBX node name exceeds file bounds at offset {headerStart}.");
                return null;
            }

            Span<byte> nameBuf = stackalloc byte[255];
            if (nameLen > 0)
            {
                stream.ReadExactly(nameBuf.Slice(0, nameLen));
            }
            string nodeName = Encoding.UTF8.GetString(nameBuf.Slice(0, nameLen));
            pos += nameLen;

            if (endOffset <= headerStart || endOffset > fileLength)
            {
                result.Errors.Add($"FBX node '{nodeName}' has invalid endOffset {endOffset} (start {headerStart}, fileLength {fileLength}).");
                return null;
            }

            if (propListLen < 0 || propListLen > endOffset - pos)
            {
                result.Errors.Add($"FBX node '{nodeName}' property list ({propListLen} bytes) exceeds node endOffset {endOffset}.");
                return null;
            }

            long propsEnd = pos + propListLen;

            var node = new ParsedFbxNode(nodeName);
            totalNodes++;

            for (long i = 0; i < numProperties; i++)
            {
                if (pos >= propsEnd)
                {
                    result.Errors.Add($"FBX node '{nodeName}' truncated before property {i}/{numProperties}.");
                    return null;
                }

                if (!TryReadPropertyStream(stream, ref pos, propsEnd, nodeName, chunkBuf, result, out var propVal))
                {
                    return null;
                }
                node.Properties.Add(propVal);
            }

            if (pos != propsEnd)
            {
                result.Errors.Add($"FBX node '{nodeName}' property list length mismatch (parsed {pos - (propsEnd - propListLen)}, declared {propListLen}).");
                pos = propsEnd;
                if (stream.Position != pos)
                {
                    stream.Position = pos;
                }
            }

            int sentinelSize = is64Bit ? 25 : 13;
            if (pos < endOffset)
            {
                bool foundChildSentinel = false;
                Span<byte> childHeader = stackalloc byte[25];
                while (pos < endOffset)
                {
                    if (pos + sentinelSize > endOffset)
                    {
                        result.Errors.Add($"FBX node '{nodeName}' has truncated child block at offset {pos}.");
                        return null;
                    }

                    if (stream.Position != pos)
                    {
                        stream.Position = pos;
                    }
                    stream.ReadExactly(childHeader.Slice(0, sentinelSize));
                    if (IsNullSentinel(childHeader, 0, is64Bit))
                    {
                        pos += sentinelSize;
                        foundChildSentinel = true;
                        break;
                    }

                    var child = ReadBinaryNodeStream(stream, fileLength, childHeader.Slice(0, sentinelSize), ref pos, is64Bit, chunkBuf, result, ref totalNodes, depth + 1);
                    if (child == null)
                    {
                        return null;
                    }
                    node.Children.Add(child);
                }

                if (!foundChildSentinel)
                {
                    result.Errors.Add($"FBX node '{nodeName}' child list is missing its null sentinel.");
                }
            }

            if (pos != endOffset)
            {
                result.Errors.Add($"FBX node '{nodeName}' ended at offset {pos} instead of declared endOffset {endOffset}.");
                pos = endOffset;
                if (stream.Position != pos)
                {
                    stream.Position = pos;
                }
            }

            return node;
        }

        private static bool TryReadPropertyStream(
            FileStream stream,
            ref long pos,
            long propsEnd,
            string nodeName,
            byte[] chunkBuf,
            FbxValidationResult result,
            out object? value)
        {
            value = null;
            int typeByte = stream.ReadByte();
            if (typeByte < 0)
            {
                result.Errors.Add($"Node '{nodeName}' truncated property type code.");
                return false;
            }

            pos++;
            byte typeCode = (byte)typeByte;
            Span<byte> scalar = stackalloc byte[8];
            switch ((char)typeCode)
            {
                case 'Y':
                    if (pos + 2 > propsEnd) { result.Errors.Add($"Node '{nodeName}' truncated Int16 property."); return false; }
                    stream.ReadExactly(scalar.Slice(0, 2));
                    value = BinaryPrimitives.ReadInt16LittleEndian(scalar.Slice(0, 2));
                    pos += 2;
                    return true;
                case 'C':
                    if (pos + 1 > propsEnd) { result.Errors.Add($"Node '{nodeName}' truncated Bool property."); return false; }
                    stream.ReadExactly(scalar.Slice(0, 1));
                    value = (scalar[0] & 1) != 0;
                    pos++;
                    return true;
                case 'I':
                    if (pos + 4 > propsEnd) { result.Errors.Add($"Node '{nodeName}' truncated Int32 property."); return false; }
                    stream.ReadExactly(scalar.Slice(0, 4));
                    value = BinaryPrimitives.ReadInt32LittleEndian(scalar.Slice(0, 4));
                    pos += 4;
                    return true;
                case 'F':
                    if (pos + 4 > propsEnd) { result.Errors.Add($"Node '{nodeName}' truncated Float32 property."); return false; }
                    stream.ReadExactly(scalar.Slice(0, 4));
                    value = BitConverter.Int32BitsToSingle(BinaryPrimitives.ReadInt32LittleEndian(scalar.Slice(0, 4)));
                    pos += 4;
                    return true;
                case 'D':
                    if (pos + 8 > propsEnd) { result.Errors.Add($"Node '{nodeName}' truncated Float64 property."); return false; }
                    stream.ReadExactly(scalar);
                    value = BitConverter.Int64BitsToDouble(BinaryPrimitives.ReadInt64LittleEndian(scalar));
                    pos += 8;
                    return true;
                case 'L':
                    if (pos + 8 > propsEnd) { result.Errors.Add($"Node '{nodeName}' truncated Int64 property."); return false; }
                    stream.ReadExactly(scalar);
                    value = BinaryPrimitives.ReadInt64LittleEndian(scalar);
                    pos += 8;
                    return true;
                case 'S':
                case 'R':
                    if (pos + 4 > propsEnd) { result.Errors.Add($"Node '{nodeName}' truncated string/raw length."); return false; }
                    stream.ReadExactly(scalar.Slice(0, 4));
                    int strLen = BinaryPrimitives.ReadInt32LittleEndian(scalar.Slice(0, 4));
                    pos += 4;
                    if (strLen < 0 || pos + strLen > propsEnd)
                    {
                        result.Errors.Add($"Node '{nodeName}' string/raw length {strLen} exceeds property bounds.");
                        return false;
                    }
                    if (typeCode == (byte)'S')
                    {
                        if (strLen == 0)
                        {
                            value = string.Empty;
                        }
                        else
                        {
                            byte[] strBuf = ArrayPool<byte>.Shared.Rent(strLen);
                            try
                            {
                                stream.ReadExactly(strBuf.AsSpan(0, strLen));
                                value = Encoding.UTF8.GetString(strBuf.AsSpan(0, strLen));
                            }
                            finally
                            {
                                ArrayPool<byte>.Shared.Return(strBuf);
                            }
                        }
                    }
                    else
                    {
                        stream.Position = pos + strLen;
                    }
                    pos += strLen;
                    return true;
                case 'f':
                case 'd':
                case 'l':
                case 'i':
                case 'b':
                    return TryReadArrayPropertyStream(stream, ref pos, propsEnd, (char)typeCode, nodeName, chunkBuf, result, out value);
                default:
                    result.Errors.Add($"Node '{nodeName}' contains unknown FBX property type code 0x{typeCode:X2}.");
                    return false;
            }
        }

        private static bool TryReadArrayPropertyStream(
            FileStream stream,
            ref long pos,
            long propsEnd,
            char typeCode,
            string nodeName,
            byte[] chunkBuf,
            FbxValidationResult result,
            out object? value)
        {
            value = null;
            if (pos + 12 > propsEnd)
            {
                result.Errors.Add($"Node '{nodeName}' truncated array header.");
                return false;
            }

            Span<byte> arrHdr = stackalloc byte[12];
            stream.ReadExactly(arrHdr);
            int arrayLength = BinaryPrimitives.ReadInt32LittleEndian(arrHdr.Slice(0, 4));
            int encoding = BinaryPrimitives.ReadInt32LittleEndian(arrHdr.Slice(4, 4));
            int compressedLength = BinaryPrimitives.ReadInt32LittleEndian(arrHdr.Slice(8, 4));
            pos += 12;

            if (arrayLength < 0 || compressedLength < 0 || pos + compressedLength > propsEnd)
            {
                result.Errors.Add($"Node '{nodeName}' array bounds invalid (arrayLength={arrayLength}, compressedLength={compressedLength}).");
                return false;
            }

            int elemSize = GetArrayElementSize(typeCode);
            long expectedRawBytes = (long)arrayLength * elemSize;
            long payloadEnd = pos + compressedLength;

            bool needsSummary = NeedsArraySummary(nodeName, typeCode);
            GetArrayInspectionFlags(nodeName, typeCode, out bool checkFinite, out bool checkMonotonic, out bool checkPolyIdx);
            bool needsInspection = checkFinite || checkMonotonic || checkPolyIdx;
            ArrayPropertySummary? summary = needsSummary ? new ArrayPropertySummary { TypeCode = typeCode, Length = arrayLength } : null;

            if (encoding == 0)
            {
                if (compressedLength != expectedRawBytes)
                {
                    result.Errors.Add($"Node '{nodeName}' raw array byte length {compressedLength} != expected {expectedRawBytes}.");
                    return false;
                }

                if (needsInspection && expectedRawBytes > 0)
                {
                    using var bounded = new BoundedReadStream(stream, compressedLength);
                    if (!StreamValidateArrayData(bounded, typeCode, elemSize, expectedRawBytes, chunkBuf, nodeName, checkFinite, checkMonotonic, checkPolyIdx, summary, result, isCompressed: false))
                    {
                        return false;
                    }
                }
                else if (stream.Position != payloadEnd)
                {
                    stream.Position = payloadEnd;
                }

                pos = payloadEnd;
                value = summary;
                return true;
            }

            if (encoding == 1)
            {
                try
                {
                    using var bounded = new BoundedReadStream(stream, compressedLength);
                    using var zlib = new ZLibStream(bounded, CompressionMode.Decompress, leaveOpen: true);
                    if (!StreamValidateArrayData(zlib, typeCode, elemSize, expectedRawBytes, chunkBuf, nodeName, checkFinite, checkMonotonic, checkPolyIdx, summary, result, isCompressed: true))
                    {
                        return false;
                    }
                }
                catch (Exception ex)
                {
                    result.Errors.Add($"Node '{nodeName}' failed to decompress zlib array: {ex.Message}");
                    return false;
                }

                if (stream.Position != payloadEnd)
                {
                    stream.Position = payloadEnd;
                }
                pos = payloadEnd;
                value = summary;
                return true;
            }

            result.Errors.Add($"Node '{nodeName}' has unsupported array encoding {encoding}.");
            return false;
        }

        private static void ValidateBinary(ReadOnlySpan<byte> bytes, FbxValidationResult result)
        {
            int version = BinaryPrimitives.ReadInt32LittleEndian(bytes.Slice(BinaryHeaderMagic.Length, 4));
            result.Version = version;
            if (version < 7100 || version > 7700)
            {
                result.Errors.Add($"Unsupported binary FBX version {version} (expected 7100..7700).");
                return;
            }

            bool is64Bit = version >= 7500;
            int sentinelSize = is64Bit ? 25 : 13;
            int pos = BinaryHeaderMagic.Length + 4;
            var topNodes = new List<ParsedFbxNode>();
            bool foundTopSentinel = false;
            int totalNodes = 0;
            byte[] chunkBuf = ArrayPool<byte>.Shared.Rent(ArrayValidationChunkBytes);
            try
            {
                while (pos < bytes.Length)
                {
                    if (pos + sentinelSize > bytes.Length)
                    {
                        result.Errors.Add($"Truncated top-level FBX node header at offset {pos}.");
                        return;
                    }

                    if (IsNullSentinel(bytes, pos, is64Bit))
                    {
                        pos += sentinelSize;
                        foundTopSentinel = true;
                        break;
                    }

                    var node = ReadBinaryNode(bytes, ref pos, is64Bit, chunkBuf, result, ref totalNodes, depth: 0);
                    if (node == null)
                    {
                        return;
                    }
                    topNodes.Add(node);
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(chunkBuf);
            }

            result.NodeCount = totalNodes;
            if (!foundTopSentinel)
            {
                result.Errors.Add("Binary FBX stream is missing the top-level null sentinel record.");
            }

            ValidateBinaryFooter(bytes, pos, version, result);
            ValidateSemanticTree(topNodes, result);
        }

        private static void ValidateBinaryFooter(ReadOnlySpan<byte> bytes, int footerOffset, int expectedVersion, FbxValidationResult result)
        {
            int remaining = bytes.Length - footerOffset;
            if (remaining < 16 + 4 + 1 + 4 + 120 + 16)
            {
                result.Warnings.Add($"Binary FBX footer is shorter than standard Autodesk footer ({remaining} bytes remaining).");
                return;
            }

            bool hasFootId = bytes.Slice(footerOffset, 16).SequenceEqual(StandardFooterId);
            bool hasExtMagic = bytes.Slice(bytes.Length - 16, 16).SequenceEqual(StandardFooterExtMagic);
            int versionPos = bytes.Length - 16 - 120 - 4;
            int footerVersion = versionPos >= footerOffset
                ? BinaryPrimitives.ReadInt32LittleEndian(bytes.Slice(versionPos, 4))
                : -1;

            result.HasFooter = hasFootId && hasExtMagic && footerVersion == expectedVersion;
            if (!hasFootId)
            {
                result.Warnings.Add("Binary FBX footer FootId does not match the canonical Autodesk footer ID.");
            }
            if (!hasExtMagic)
            {
                result.Errors.Add("Binary FBX footer extension magic does not match the canonical Autodesk trailer.");
            }
            if (footerVersion != expectedVersion)
            {
                result.Errors.Add($"Binary FBX footer version ({footerVersion}) does not match header version ({expectedVersion}).");
            }
        }

        private static bool IsNullSentinel(ReadOnlySpan<byte> bytes, int pos, bool is64Bit)
        {
            if (is64Bit)
            {
                return BinaryPrimitives.ReadUInt64LittleEndian(bytes.Slice(pos, 8)) == 0
                    && BinaryPrimitives.ReadUInt64LittleEndian(bytes.Slice(pos + 8, 8)) == 0
                    && BinaryPrimitives.ReadUInt64LittleEndian(bytes.Slice(pos + 16, 8)) == 0
                    && bytes[pos + 24] == 0;
            }

            return BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(pos, 4)) == 0
                && BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(pos + 4, 4)) == 0
                && BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(pos + 8, 4)) == 0
                && bytes[pos + 12] == 0;
        }

        private static ParsedFbxNode? ReadBinaryNode(
            ReadOnlySpan<byte> bytes,
            ref int pos,
            bool is64Bit,
            byte[] chunkBuf,
            FbxValidationResult result,
            ref int totalNodes,
            int depth)
        {
            if (depth > 128)
            {
                result.Errors.Add("FBX node nesting depth exceeded safety limit (128).");
                return null;
            }

            long endOffset;
            long numProperties;
            long propListLen;
            int nameLen;
            int headerStart = pos;

            if (is64Bit)
            {
                if (pos + 25 > bytes.Length)
                {
                    result.Errors.Add($"Truncated 64-bit FBX node header at offset {pos}.");
                    return null;
                }
                endOffset = checked((long)BinaryPrimitives.ReadUInt64LittleEndian(bytes.Slice(pos, 8)));
                numProperties = checked((long)BinaryPrimitives.ReadUInt64LittleEndian(bytes.Slice(pos + 8, 8)));
                propListLen = checked((long)BinaryPrimitives.ReadUInt64LittleEndian(bytes.Slice(pos + 16, 8)));
                nameLen = bytes[pos + 24];
                pos += 25;
            }
            else
            {
                if (pos + 13 > bytes.Length)
                {
                    result.Errors.Add($"Truncated 32-bit FBX node header at offset {pos}.");
                    return null;
                }
                endOffset = BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(pos, 4));
                numProperties = BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(pos + 4, 4));
                propListLen = BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(pos + 8, 4));
                nameLen = bytes[pos + 12];
                pos += 13;
            }

            if (pos + nameLen > bytes.Length)
            {
                result.Errors.Add($"FBX node name exceeds file bounds at offset {headerStart}.");
                return null;
            }

            string nodeName = Encoding.UTF8.GetString(bytes.Slice(pos, nameLen));
            pos += nameLen;

            if (endOffset <= headerStart || endOffset > bytes.Length)
            {
                result.Errors.Add($"FBX node '{nodeName}' has invalid endOffset {endOffset} (start {headerStart}, fileLength {bytes.Length}).");
                return null;
            }

            if (propListLen < 0 || propListLen > endOffset - pos)
            {
                result.Errors.Add($"FBX node '{nodeName}' property list ({propListLen} bytes) exceeds node endOffset {endOffset}.");
                return null;
            }

            long propsEnd = pos + propListLen;

            var node = new ParsedFbxNode(nodeName);
            totalNodes++;

            for (long i = 0; i < numProperties; i++)
            {
                if (pos >= propsEnd)
                {
                    result.Errors.Add($"FBX node '{nodeName}' truncated before property {i}/{numProperties}.");
                    return null;
                }

                if (!TryReadProperty(bytes, ref pos, (int)propsEnd, nodeName, chunkBuf, result, out var propVal))
                {
                    return null;
                }
                node.Properties.Add(propVal);
            }

            if (pos != propsEnd)
            {
                result.Errors.Add($"FBX node '{nodeName}' property list length mismatch (parsed {pos - (propsEnd - propListLen)}, declared {propListLen}).");
                pos = (int)propsEnd;
            }

            int sentinelSize = is64Bit ? 25 : 13;
            if (pos < endOffset)
            {
                bool foundChildSentinel = false;
                while (pos < endOffset)
                {
                    if (pos + sentinelSize > endOffset)
                    {
                        result.Errors.Add($"FBX node '{nodeName}' has truncated child block at offset {pos}.");
                        return null;
                    }

                    if (IsNullSentinel(bytes, pos, is64Bit))
                    {
                        pos += sentinelSize;
                        foundChildSentinel = true;
                        break;
                    }

                    var child = ReadBinaryNode(bytes, ref pos, is64Bit, chunkBuf, result, ref totalNodes, depth + 1);
                    if (child == null)
                    {
                        return null;
                    }
                    node.Children.Add(child);
                }

                if (!foundChildSentinel)
                {
                    result.Errors.Add($"FBX node '{nodeName}' child list is missing its null sentinel.");
                }
            }

            if (pos != endOffset)
            {
                result.Errors.Add($"FBX node '{nodeName}' ended at offset {pos} instead of declared endOffset {endOffset}.");
                pos = (int)endOffset;
            }

            return node;
        }

        private static bool TryReadProperty(
            ReadOnlySpan<byte> bytes,
            ref int pos,
            int propsEnd,
            string nodeName,
            byte[] chunkBuf,
            FbxValidationResult result,
            out object? value)
        {
            value = null;
            byte typeCode = bytes[pos++];
            switch ((char)typeCode)
            {
                case 'Y':
                    if (pos + 2 > propsEnd) { result.Errors.Add($"Node '{nodeName}' truncated Int16 property."); return false; }
                    value = BinaryPrimitives.ReadInt16LittleEndian(bytes.Slice(pos, 2));
                    pos += 2;
                    return true;
                case 'C':
                    if (pos + 1 > propsEnd) { result.Errors.Add($"Node '{nodeName}' truncated Bool property."); return false; }
                    value = (bytes[pos++] & 1) != 0;
                    return true;
                case 'I':
                    if (pos + 4 > propsEnd) { result.Errors.Add($"Node '{nodeName}' truncated Int32 property."); return false; }
                    value = BinaryPrimitives.ReadInt32LittleEndian(bytes.Slice(pos, 4));
                    pos += 4;
                    return true;
                case 'F':
                    if (pos + 4 > propsEnd) { result.Errors.Add($"Node '{nodeName}' truncated Float32 property."); return false; }
                    value = BitConverter.Int32BitsToSingle(BinaryPrimitives.ReadInt32LittleEndian(bytes.Slice(pos, 4)));
                    pos += 4;
                    return true;
                case 'D':
                    if (pos + 8 > propsEnd) { result.Errors.Add($"Node '{nodeName}' truncated Float64 property."); return false; }
                    value = BitConverter.Int64BitsToDouble(BinaryPrimitives.ReadInt64LittleEndian(bytes.Slice(pos, 8)));
                    pos += 8;
                    return true;
                case 'L':
                    if (pos + 8 > propsEnd) { result.Errors.Add($"Node '{nodeName}' truncated Int64 property."); return false; }
                    value = BinaryPrimitives.ReadInt64LittleEndian(bytes.Slice(pos, 8));
                    pos += 8;
                    return true;
                case 'S':
                case 'R':
                    if (pos + 4 > propsEnd) { result.Errors.Add($"Node '{nodeName}' truncated string/raw length."); return false; }
                    int strLen = BinaryPrimitives.ReadInt32LittleEndian(bytes.Slice(pos, 4));
                    pos += 4;
                    if (strLen < 0 || pos + strLen > propsEnd)
                    {
                        result.Errors.Add($"Node '{nodeName}' string/raw length {strLen} exceeds property bounds.");
                        return false;
                    }
                    value = typeCode == (byte)'S'
                        ? Encoding.UTF8.GetString(bytes.Slice(pos, strLen))
                        : null;
                    pos += strLen;
                    return true;
                case 'f':
                case 'd':
                case 'l':
                case 'i':
                case 'b':
                    return TryReadArrayProperty(bytes, ref pos, propsEnd, (char)typeCode, nodeName, chunkBuf, result, out value);
                default:
                    result.Errors.Add($"Node '{nodeName}' contains unknown FBX property type code 0x{typeCode:X2}.");
                    return false;
            }
        }

        private static bool TryReadArrayProperty(
            ReadOnlySpan<byte> bytes,
            ref int pos,
            int propsEnd,
            char typeCode,
            string nodeName,
            byte[] chunkBuf,
            FbxValidationResult result,
            out object? value)
        {
            value = null;
            if (pos + 12 > propsEnd)
            {
                result.Errors.Add($"Node '{nodeName}' truncated array header.");
                return false;
            }

            int arrayLength = BinaryPrimitives.ReadInt32LittleEndian(bytes.Slice(pos, 4));
            int encoding = BinaryPrimitives.ReadInt32LittleEndian(bytes.Slice(pos + 4, 4));
            int compressedLength = BinaryPrimitives.ReadInt32LittleEndian(bytes.Slice(pos + 8, 4));
            pos += 12;

            if (arrayLength < 0 || compressedLength < 0 || pos + compressedLength > propsEnd)
            {
                result.Errors.Add($"Node '{nodeName}' array bounds invalid (arrayLength={arrayLength}, compressedLength={compressedLength}).");
                return false;
            }

            int elemSize = GetArrayElementSize(typeCode);
            long expectedRawBytes = (long)arrayLength * elemSize;
            ReadOnlySpan<byte> payloadSlice = bytes.Slice(pos, compressedLength);
            pos += compressedLength;

            bool needsSummary = NeedsArraySummary(nodeName, typeCode);
            GetArrayInspectionFlags(nodeName, typeCode, out bool checkFinite, out bool checkMonotonic, out bool checkPolyIdx);
            bool needsInspection = checkFinite || checkMonotonic || checkPolyIdx;
            ArrayPropertySummary? summary = needsSummary ? new ArrayPropertySummary { TypeCode = typeCode, Length = arrayLength } : null;

            if (encoding == 0)
            {
                if (compressedLength != expectedRawBytes)
                {
                    result.Errors.Add($"Node '{nodeName}' raw array byte length {compressedLength} != expected {expectedRawBytes}.");
                    return false;
                }

                if (needsInspection && expectedRawBytes > 0)
                {
                    bool hasPrev = false;
                    long prev = 0;
                    InspectArrayElements(payloadSlice, typeCode, elemSize, baseIndex: 0, checkFinite, checkMonotonic, checkPolyIdx, ref hasPrev, ref prev, summary!);
                }

                value = summary;
                return true;
            }

            if (encoding == 1)
            {
                byte[]? compBuf = compressedLength > 0 ? ArrayPool<byte>.Shared.Rent(compressedLength) : null;
                try
                {
                    if (compBuf != null)
                    {
                        payloadSlice.CopyTo(compBuf.AsSpan(0, compressedLength));
                    }
                    using var compStream = compBuf != null
                        ? new MemoryStream(compBuf, 0, compressedLength, writable: false)
                        : new MemoryStream(Array.Empty<byte>(), writable: false);
                    using var zlib = new ZLibStream(compStream, CompressionMode.Decompress, leaveOpen: false);
                    if (!StreamValidateArrayData(zlib, typeCode, elemSize, expectedRawBytes, chunkBuf, nodeName, checkFinite, checkMonotonic, checkPolyIdx, summary, result, isCompressed: true))
                    {
                        return false;
                    }
                }
                catch (Exception ex)
                {
                    result.Errors.Add($"Node '{nodeName}' failed to decompress zlib array: {ex.Message}");
                    return false;
                }
                finally
                {
                    if (compBuf != null)
                    {
                        ArrayPool<byte>.Shared.Return(compBuf);
                    }
                }

                value = summary;
                return true;
            }

            result.Errors.Add($"Node '{nodeName}' has unsupported array encoding {encoding}.");
            return false;
        }

        private static int GetArrayElementSize(char typeCode) => typeCode switch
        {
            'd' => 8,
            'l' => 8,
            'f' => 4,
            'i' => 4,
            'b' => 1,
            _ => 0
        };

        private static bool NeedsArraySummary(string nodeName, char typeCode) => (nodeName, typeCode) switch
        {
            ("Vertices", 'd') => true,
            ("PolygonVertexIndex", 'i') => true,
            ("UV", 'd') => true,
            ("Colors", 'd') => true,
            ("Indexes", 'i') => true,
            ("Weights", 'd') => true,
            ("KeyTime", 'l') => true,
            ("KeyValueFloat", 'f') => true,
            _ => false
        };

        private static void GetArrayInspectionFlags(
            string nodeName,
            char typeCode,
            out bool checkFinite,
            out bool checkMonotonic,
            out bool checkPolyIdx)
        {
            checkFinite = (typeCode == 'd' && (nodeName == "Vertices" || nodeName == "Weights"))
                || (typeCode == 'f' && nodeName == "KeyValueFloat");
            checkMonotonic = typeCode == 'l' && nodeName == "KeyTime";
            checkPolyIdx = typeCode == 'i' && nodeName == "PolygonVertexIndex";
        }

        private static bool StreamValidateArrayData(
            Stream source,
            char typeCode,
            int elemSize,
            long expectedRawBytes,
            byte[] chunkBuf,
            string nodeName,
            bool checkFinite,
            bool checkMonotonic,
            bool checkPolyIdx,
            ArrayPropertySummary? summary,
            FbxValidationResult result,
            bool isCompressed)
        {
            bool inspect = summary != null && (checkFinite || checkMonotonic || checkPolyIdx);
            long totalWritten = 0;
            int carry = 0;
            int elementIndex = 0;
            bool hasPrev = false;
            long prev = 0;

            while (true)
            {
                int read = source.Read(chunkBuf, carry, chunkBuf.Length - carry);
                if (read <= 0)
                {
                    break;
                }

                totalWritten += read;
                if (totalWritten > expectedRawBytes)
                {
                    result.Errors.Add(isCompressed
                        ? $"Node '{nodeName}' zlib-decompressed array byte length exceeds expected {expectedRawBytes}."
                        : $"Node '{nodeName}' raw array byte length exceeds expected {expectedRawBytes}.");
                    return false;
                }

                if (!inspect)
                {
                    continue;
                }

                int available = carry + read;
                int fullElements = available / elemSize;
                int consumedBytes = fullElements * elemSize;
                if (consumedBytes > 0)
                {
                    InspectArrayElements(
                        chunkBuf.AsSpan(0, consumedBytes),
                        typeCode,
                        elemSize,
                        elementIndex,
                        checkFinite,
                        checkMonotonic,
                        checkPolyIdx,
                        ref hasPrev,
                        ref prev,
                        summary!);
                    elementIndex += fullElements;
                }

                carry = available - consumedBytes;
                if (carry > 0)
                {
                    Buffer.BlockCopy(chunkBuf, consumedBytes, chunkBuf, 0, carry);
                }
            }

            if (totalWritten != expectedRawBytes)
            {
                result.Errors.Add(isCompressed
                    ? $"Node '{nodeName}' zlib-decompressed array byte length {totalWritten} != expected {expectedRawBytes}."
                    : $"Node '{nodeName}' raw array byte length {totalWritten} != expected {expectedRawBytes}.");
                return false;
            }

            return true;
        }

        private static void InspectArrayElements(
            ReadOnlySpan<byte> data,
            char typeCode,
            int elemSize,
            int baseIndex,
            bool checkFinite,
            bool checkMonotonic,
            bool checkPolyIdx,
            ref bool hasPrev,
            ref long prev,
            ArrayPropertySummary summary)
        {
            int count = data.Length / elemSize;
            if (checkFinite && typeCode == 'd')
            {
                if (summary.FirstNonFiniteIndex >= 0)
                {
                    return;
                }
                for (int i = 0; i < count; i++)
                {
                    double d = BitConverter.Int64BitsToDouble(BinaryPrimitives.ReadInt64LittleEndian(data.Slice(i * 8, 8)));
                    if (!double.IsFinite(d))
                    {
                        summary.FirstNonFiniteIndex = baseIndex + i;
                        return;
                    }
                }
            }
            else if (checkFinite && typeCode == 'f')
            {
                if (summary.FirstNonFiniteIndex >= 0)
                {
                    return;
                }
                for (int i = 0; i < count; i++)
                {
                    float f = BitConverter.Int32BitsToSingle(BinaryPrimitives.ReadInt32LittleEndian(data.Slice(i * 4, 4)));
                    if (!float.IsFinite(f))
                    {
                        summary.FirstNonFiniteIndex = baseIndex + i;
                        return;
                    }
                }
            }
            else if (checkMonotonic && typeCode == 'l')
            {
                if (summary.FirstNonMonotonicIndex >= 0)
                {
                    return;
                }
                for (int i = 0; i < count; i++)
                {
                    long curr = BinaryPrimitives.ReadInt64LittleEndian(data.Slice(i * 8, 8));
                    if (hasPrev && curr < prev)
                    {
                        summary.FirstNonMonotonicIndex = baseIndex + i;
                        summary.FirstNonMonotonicPrev = prev;
                        summary.FirstNonMonotonicCurr = curr;
                        return;
                    }
                    prev = curr;
                    hasPrev = true;
                }
            }
            else if (checkPolyIdx && typeCode == 'i')
            {
                for (int i = 0; i < count; i++)
                {
                    int raw = BinaryPrimitives.ReadInt32LittleEndian(data.Slice(i * 4, 4));
                    int vIdx = raw < 0 ? ~raw : raw;
                    if (vIdx < 0)
                    {
                        if (summary.FirstNegativeIndex < 0)
                        {
                            summary.FirstNegativeIndex = baseIndex + i;
                            summary.FirstNegativeValue = vIdx;
                        }
                    }
                    else if (vIdx > summary.MaxIndex)
                    {
                        summary.MaxIndex = vIdx;
                        summary.MaxIndexPos = baseIndex + i;
                    }
                }
            }
        }

        private static void ValidateSemanticTree(List<ParsedFbxNode> topNodes, FbxValidationResult result)
        {
            ParsedFbxNode? headerNode = null;
            ParsedFbxNode? globalSettingsNode = null;
            ParsedFbxNode? definitionsNode = null;
            ParsedFbxNode? objectsNode = null;
            ParsedFbxNode? connectionsNode = null;
            ParsedFbxNode? takesNode = null;

            for (int i = 0; i < topNodes.Count; i++)
            {
                var n = topNodes[i];
                switch (n.Name)
                {
                    case "FBXHeaderExtension": headerNode = n; break;
                    case "GlobalSettings": globalSettingsNode = n; break;
                    case "Definitions": definitionsNode = n; break;
                    case "Objects": objectsNode = n; break;
                    case "Connections": connectionsNode = n; break;
                    case "Takes": takesNode = n; break;
                }
            }

            if (headerNode == null) result.Errors.Add("Missing required top-level FBXHeaderExtension node.");
            if (globalSettingsNode == null) result.Errors.Add("Missing required top-level GlobalSettings node.");
            if (definitionsNode == null) result.Warnings.Add("Missing Definitions node.");
            if (objectsNode == null) result.Errors.Add("Missing required top-level Objects node.");
            if (connectionsNode == null) result.Errors.Add("Missing required top-level Connections node.");
            result.HasTakes = takesNode != null;

            if (globalSettingsNode != null)
            {
                ValidateGlobalSettings(globalSettingsNode, result);
            }

            var objectIds = new HashSet<long> { 0L };
            if (objectsNode != null)
            {
                ValidateObjects(objectsNode, objectIds, result);
            }

            if (connectionsNode != null)
            {
                ValidateConnections(connectionsNode, objectIds, result);
            }
        }

        private static void ValidateGlobalSettings(ParsedFbxNode globalSettings, FbxValidationResult result)
        {
            var props70 = globalSettings.FindChild("Properties70");
            if (props70 == null)
            {
                result.Errors.Add("GlobalSettings is missing Properties70.");
                return;
            }

            for (int i = 0; i < props70.Children.Count; i++)
            {
                var p = props70.Children[i];
                if (!string.Equals(p.Name, "P", StringComparison.Ordinal) || p.Properties.Count < 5)
                {
                    continue;
                }

                string? propName = p.Properties[0] as string;
                if (propName == "UpAxis" && p.Properties[4] is int upAxis)
                {
                    result.UpAxis = upAxis;
                }
                else if (propName == "UpAxisSign" && p.Properties[4] is int upAxisSign)
                {
                    result.UpAxisSign = upAxisSign;
                }
                else if (propName == "UnitScaleFactor")
                {
                    if (p.Properties[4] is double d) result.UnitScaleFactor = d;
                    else if (p.Properties[4] is float f) result.UnitScaleFactor = f;
                }
            }

            if (result.UpAxis < 0 || result.UpAxis > 2)
            {
                result.Errors.Add($"GlobalSettings.UpAxis is invalid ({result.UpAxis}; expected 0, 1, or 2).");
            }
            if (!double.IsFinite(result.UnitScaleFactor) || result.UnitScaleFactor <= 0.0)
            {
                result.Errors.Add($"GlobalSettings.UnitScaleFactor must be finite and > 0 (got {result.UnitScaleFactor}).");
            }
        }

        private static void ValidateObjects(ParsedFbxNode objectsNode, HashSet<long> objectIds, FbxValidationResult result)
        {
            for (int i = 0; i < objectsNode.Children.Count; i++)
            {
                var obj = objectsNode.Children[i];
                if (obj.Properties.Count >= 1 && obj.Properties[0] is long id)
                {
                    if (!objectIds.Add(id))
                    {
                        result.Errors.Add($"Duplicate FBX object ID {id} on '{obj.Name}'.");
                    }
                }

                if (obj.Properties.Count >= 2 && obj.Properties[1] is string objName)
                {
                    if (result.IsBinary && objName.Contains("::", StringComparison.Ordinal))
                    {
                        result.Errors.Add($"Binary FBX object '{obj.Name}' uses ASCII '::' separator instead of binary NUL+SOH in '{objName}'.");
                    }
                }

                string subType = obj.Properties.Count >= 3 && obj.Properties[2] is string st ? st : string.Empty;

                switch (obj.Name)
                {
                    case "Model":
                        result.ModelCount++;
                        break;
                    case "Geometry":
                        if (string.Equals(subType, "Mesh", StringComparison.Ordinal))
                        {
                            result.GeometryCount++;
                            ValidateGeometryMesh(obj, result);
                        }
                        break;
                    case "Material":
                        result.MaterialCount++;
                        break;
                    case "Texture":
                        result.TextureCount++;
                        break;
                    case "Pose":
                        if (string.Equals(subType, "BindPose", StringComparison.Ordinal))
                        {
                            result.HasBindPose = true;
                        }
                        break;
                    case "Deformer":
                        ValidateDeformer(obj, subType, result);
                        break;
                    case "AnimationStack":
                        result.AnimStackCount++;
                        break;
                    case "AnimationLayer":
                        result.AnimLayerCount++;
                        break;
                    case "AnimationCurveNode":
                        result.AnimCurveNodeCount++;
                        break;
                    case "AnimationCurve":
                        result.AnimCurveCount++;
                        ValidateAnimationCurve(obj, result);
                        break;
                }
            }
        }

        private static void ValidateGeometryMesh(ParsedFbxNode geo, FbxValidationResult result)
        {
            var verticesNode = geo.FindChild("Vertices");
            var polyIdxNode = geo.FindChild("PolygonVertexIndex");

            int vertexCount = 0;
            if (verticesNode == null || verticesNode.Properties.Count == 0 || verticesNode.Properties[0] is not ArrayPropertySummary { TypeCode: 'd' } verts)
            {
                result.Errors.Add("FBX Geometry mesh is missing a double[] Vertices array.");
            }
            else
            {
                if (verts.Length % 3 != 0)
                {
                    result.Errors.Add($"FBX Geometry Vertices array length ({verts.Length}) is not divisible by 3.");
                }
                vertexCount = verts.Length / 3;
                if (verts.FirstNonFiniteIndex >= 0)
                {
                    result.Errors.Add($"FBX Geometry Vertices contains non-finite value at index {verts.FirstNonFiniteIndex}.");
                }
            }

            if (polyIdxNode == null || polyIdxNode.Properties.Count == 0 || polyIdxNode.Properties[0] is not ArrayPropertySummary { TypeCode: 'i' } indices)
            {
                result.Errors.Add("FBX Geometry mesh is missing an int[] PolygonVertexIndex array.");
            }
            else if (vertexCount > 0)
            {
                if (indices.FirstNegativeIndex >= 0)
                {
                    result.Errors.Add($"FBX Geometry PolygonVertexIndex[{indices.FirstNegativeIndex}] resolves to out-of-range vertex {indices.FirstNegativeValue} (vertexCount={vertexCount}).");
                }
                else if (indices.Length > 0 && indices.MaxIndex >= vertexCount)
                {
                    result.Errors.Add($"FBX Geometry PolygonVertexIndex[{indices.MaxIndexPos}] resolves to out-of-range vertex {indices.MaxIndex} (vertexCount={vertexCount}).");
                }
            }

            for (int i = 0; i < geo.Children.Count; i++)
            {
                var child = geo.Children[i];
                switch (child.Name)
                {
                    case "LayerElementNormal":
                        result.NormalLayerCount++;
                        break;
                    case "LayerElementUV":
                        result.UvLayerCount++;
                        var uvArrNode = child.FindChild("UV");
                        if (uvArrNode == null || uvArrNode.Properties.Count == 0 || uvArrNode.Properties[0] is not ArrayPropertySummary { TypeCode: 'd' } uvs || uvs.Length % 2 != 0)
                        {
                            result.Errors.Add("FBX LayerElementUV is missing a valid double[] UV array (length divisible by 2).");
                        }
                        break;
                    case "LayerElementTangent":
                        result.TangentLayerCount++;
                        break;
                    case "LayerElementBinormal":
                        result.BinormalLayerCount++;
                        break;
                    case "LayerElementColor":
                        result.ColorLayerCount++;
                        var colorArrNode = child.FindChild("Colors");
                        if (colorArrNode == null || colorArrNode.Properties.Count == 0 || colorArrNode.Properties[0] is not ArrayPropertySummary { TypeCode: 'd' } colors || colors.Length % 4 != 0)
                        {
                            result.Errors.Add("FBX LayerElementColor is missing a valid double[] Colors array (length divisible by 4).");
                        }
                        break;
                }
            }
        }

        private static void ValidateDeformer(ParsedFbxNode deformer, string subType, FbxValidationResult result)
        {
            switch (subType)
            {
                case "Skin":
                    result.SkinCount++;
                    break;
                case "Cluster":
                    result.ClusterCount++;
                    var idxNode = deformer.FindChild("Indexes");
                    var weightNode = deformer.FindChild("Weights");
                    if (idxNode != null && weightNode != null
                        && idxNode.Properties.Count > 0 && weightNode.Properties.Count > 0
                        && idxNode.Properties[0] is ArrayPropertySummary { TypeCode: 'i' } idxs
                        && weightNode.Properties[0] is ArrayPropertySummary { TypeCode: 'd' } weights)
                    {
                        if (idxs.Length != weights.Length)
                        {
                            result.Errors.Add($"FBX Cluster Indexes length ({idxs.Length}) != Weights length ({weights.Length}).");
                        }
                        if (weights.FirstNonFiniteIndex >= 0)
                        {
                            result.Errors.Add($"FBX Cluster Weights contains non-finite value at index {weights.FirstNonFiniteIndex}.");
                        }
                    }
                    break;
                case "BlendShape":
                    result.BlendShapeCount++;
                    break;
                case "BlendShapeChannel":
                    result.BlendShapeChannelCount++;
                    break;
            }
        }

        private static void ValidateAnimationCurve(ParsedFbxNode curve, FbxValidationResult result)
        {
            var timesNode = curve.FindChild("KeyTime");
            var valuesNode = curve.FindChild("KeyValueFloat");
            if (timesNode == null || valuesNode == null)
            {
                result.Errors.Add("FBX AnimationCurve is missing KeyTime or KeyValueFloat.");
                return;
            }

            if (timesNode.Properties.Count == 0 || timesNode.Properties[0] is not ArrayPropertySummary { TypeCode: 'l' } times)
            {
                result.Errors.Add("FBX AnimationCurve KeyTime is not a valid Int64 array.");
                return;
            }

            if (valuesNode.Properties.Count == 0 || valuesNode.Properties[0] is not ArrayPropertySummary { TypeCode: 'f' } values)
            {
                result.Errors.Add("FBX AnimationCurve KeyValueFloat is not a valid Float32 array.");
                return;
            }

            if (times.Length != values.Length)
            {
                result.Errors.Add($"FBX AnimationCurve KeyTime length ({times.Length}) != KeyValueFloat length ({values.Length}).");
            }

            if (times.FirstNonMonotonicIndex >= 0)
            {
                result.Errors.Add($"FBX AnimationCurve KeyTime is not monotonically non-decreasing at index {times.FirstNonMonotonicIndex} ({times.FirstNonMonotonicCurr} < {times.FirstNonMonotonicPrev}).");
            }

            if (values.FirstNonFiniteIndex >= 0)
            {
                result.Errors.Add($"FBX AnimationCurve KeyValueFloat contains non-finite value at index {values.FirstNonFiniteIndex}.");
            }
        }

        private static void ValidateConnections(ParsedFbxNode connectionsNode, HashSet<long> objectIds, FbxValidationResult result)
        {
            for (int i = 0; i < connectionsNode.Children.Count; i++)
            {
                var c = connectionsNode.Children[i];
                if (!string.Equals(c.Name, "C", StringComparison.Ordinal))
                {
                    continue;
                }

                result.ConnectionCount++;
                if (c.Properties.Count < 3)
                {
                    result.Errors.Add($"FBX Connection[{i}] has fewer than 3 properties.");
                    continue;
                }

                if (c.Properties[1] is long childId && childId != 0 && !objectIds.Contains(childId))
                {
                    result.Errors.Add($"FBX Connection[{i}] references unknown child object ID {childId}.");
                }
                if (c.Properties[2] is long parentId && parentId != 0 && !objectIds.Contains(parentId))
                {
                    result.Errors.Add($"FBX Connection[{i}] references unknown parent object ID {parentId}.");
                }
            }
        }

        private static void ValidateAsciiStream(FileStream stream, FbxValidationResult result)
        {
            const int byteChunkSize = 65536;
            byte[] byteBuf = ArrayPool<byte>.Shared.Rent(byteChunkSize);
            int maxChars = Encoding.UTF8.GetMaxCharCount(byteChunkSize);
            char[] charBuf = ArrayPool<char>.Shared.Rent(maxChars);
            var decoder = Encoding.UTF8.GetDecoder();

            bool foundNul = false;
            long byteOffset = 0;

            bool hasHeader = false;
            bool hasGlobalSettings = false;
            bool hasObjects = false;
            bool hasConnections = false;
            bool hasTakes = false;
            bool hasBindPose = false;
            bool hasVersion7500 = false;
            bool hasVersion7400 = false;

            int braceBalance = 0;
            bool inString = false;
            bool braceStop = false;

            int modelCount = 0;
            int geometryCount = 0;
            int materialCount = 0;
            int skinCount = 0;
            int clusterCount = 0;
            int blendShapeCount = 0;
            int blendShapeChannelCount = 0;
            int animStackCount = 0;
            int animLayerCount = 0;
            int animCurveNodeCount = 0;
            int animCurveCount = 0;
            int uvLayerCount = 0;
            int normalLayerCount = 0;
            int tangentLayerCount = 0;
            int binormalLayerCount = 0;
            int colorLayerCount = 0;
            int connectionCount = 0;

            const int linePrefixCap = 32;
            const int rollingCap = 32;
            char[] linePrefix = new char[linePrefixCap];
            int linePrefixLen = 0;
            bool lineStarted = false;
            bool lineIsComment = false;
            bool lineGeometryCounted = false;
            bool lineSkinCounted = false;
            bool lineClusterCounted = false;
            bool lineBlendShapeCounted = false;
            bool lineBlendShapeChannelCounted = false;
            bool prevWasCr = false;

            char[] rolling = new char[rollingCap * 2];
            int rollingKeep = 0;

            void CheckGlobalSubstrings(ReadOnlySpan<char> span)
            {
                if (!hasHeader && span.Contains("FBXHeaderExtension:".AsSpan(), StringComparison.Ordinal)) hasHeader = true;
                if (!hasGlobalSettings && span.Contains("GlobalSettings:".AsSpan(), StringComparison.Ordinal)) hasGlobalSettings = true;
                if (!hasObjects && span.Contains("Objects:".AsSpan(), StringComparison.Ordinal)) hasObjects = true;
                if (!hasConnections && span.Contains("Connections:".AsSpan(), StringComparison.Ordinal)) hasConnections = true;
                if (!hasTakes && span.Contains("Takes:".AsSpan(), StringComparison.Ordinal)) hasTakes = true;
                if (!hasBindPose && span.Contains("\"BindPose\"".AsSpan(), StringComparison.Ordinal)) hasBindPose = true;
                if (!hasVersion7500 && span.Contains("FBXVersion: 7500".AsSpan(), StringComparison.Ordinal)) hasVersion7500 = true;
                if (!hasVersion7400 && span.Contains("FBXVersion: 7400".AsSpan(), StringComparison.Ordinal)) hasVersion7400 = true;
            }

            void FinishLine()
            {
                if (lineStarted && !lineIsComment)
                {
                    ReadOnlySpan<char> pfx = linePrefix.AsSpan(0, linePrefixLen);
                    if (pfx.StartsWith("Model:".AsSpan(), StringComparison.Ordinal)) modelCount++;
                    else if (pfx.StartsWith("Material:".AsSpan(), StringComparison.Ordinal)) materialCount++;
                    else if (pfx.StartsWith("AnimationStack:".AsSpan(), StringComparison.Ordinal)) animStackCount++;
                    else if (pfx.StartsWith("AnimationLayer:".AsSpan(), StringComparison.Ordinal)) animLayerCount++;
                    else if (pfx.StartsWith("AnimationCurveNode:".AsSpan(), StringComparison.Ordinal)) animCurveNodeCount++;
                    else if (pfx.StartsWith("AnimationCurve:".AsSpan(), StringComparison.Ordinal)) animCurveCount++;
                    else if (pfx.StartsWith("LayerElementUV:".AsSpan(), StringComparison.Ordinal)) uvLayerCount++;
                    else if (pfx.StartsWith("LayerElementNormal:".AsSpan(), StringComparison.Ordinal)) normalLayerCount++;
                    else if (pfx.StartsWith("LayerElementTangent:".AsSpan(), StringComparison.Ordinal)) tangentLayerCount++;
                    else if (pfx.StartsWith("LayerElementBinormal:".AsSpan(), StringComparison.Ordinal)) binormalLayerCount++;
                    else if (pfx.StartsWith("LayerElementColor:".AsSpan(), StringComparison.Ordinal)) colorLayerCount++;
                    else if (pfx.StartsWith("C: \"".AsSpan(), StringComparison.Ordinal)) connectionCount++;
                    else if (pfx.StartsWith("Geometry:".AsSpan(), StringComparison.Ordinal) && lineGeometryCounted) geometryCount++;
                    else if (pfx.StartsWith("Deformer:".AsSpan(), StringComparison.Ordinal))
                    {
                        if (lineSkinCounted) skinCount++;
                        else if (lineClusterCounted) clusterCount++;
                        else if (lineBlendShapeCounted) blendShapeCount++;
                        else if (lineBlendShapeChannelCounted) blendShapeChannelCount++;
                    }
                }

                linePrefixLen = 0;
                lineStarted = false;
                lineIsComment = false;
                lineGeometryCounted = false;
                lineSkinCounted = false;
                lineClusterCounted = false;
                lineBlendShapeCounted = false;
                lineBlendShapeChannelCounted = false;
            }

            try
            {
                char[] lineRolling = new char[rollingCap * 2];
                int lineRollKeep = 0;
                while (true)
                {
                    int read = stream.Read(byteBuf, 0, byteChunkSize);
                    bool isEof = read <= 0;
                    if (!isEof && !foundNul)
                    {
                        int nulIdx = byteBuf.AsSpan(0, read).IndexOf((byte)0);
                        if (nulIdx >= 0)
                        {
                            result.Errors.Add($"ASCII FBX contains unexpected NUL byte at offset {byteOffset + nulIdx}.");
                            foundNul = true;
                        }
                    }

                    byteOffset += Math.Max(0, read);
                    int charsDecoded = decoder.GetChars(byteBuf, 0, Math.Max(0, read), charBuf, 0, flush: isEof);
                    if (charsDecoded > 0)
                    {
                        ReadOnlySpan<char> chars = charBuf.AsSpan(0, charsDecoded);

                        // Scan global substrings across chunk boundaries using a bounded tail window.
                        if (rollingKeep > 0)
                        {
                            int take = Math.Min(rollingCap, chars.Length);
                            chars.Slice(0, take).CopyTo(rolling.AsSpan(rollingKeep));
                            CheckGlobalSubstrings(rolling.AsSpan(0, rollingKeep + take));
                        }
                        CheckGlobalSubstrings(chars);
                        if (chars.Length >= rollingCap)
                        {
                            chars.Slice(chars.Length - rollingCap, rollingCap).CopyTo(rolling);
                            rollingKeep = rollingCap;
                        }
                        else
                        {
                            int combined = rollingKeep + chars.Length;
                            if (combined <= rollingCap)
                            {
                                chars.CopyTo(rolling.AsSpan(rollingKeep));
                                rollingKeep = combined;
                            }
                            else
                            {
                                int drop = combined - rollingCap;
                                rolling.AsSpan(drop, rollingKeep - drop).CopyTo(rolling);
                                chars.CopyTo(rolling.AsSpan(rollingKeep - drop));
                                rollingKeep = rollingCap;
                            }
                        }

                        int lineSegStart = 0;
                        for (int i = 0; i < chars.Length; i++)
                        {
                            char ch = chars[i];
                            if (!braceStop)
                            {
                                if (ch == '"')
                                {
                                    inString = !inString;
                                }
                                else if (!inString)
                                {
                                    if (ch == '{') braceBalance++;
                                    else if (ch == '}')
                                    {
                                        braceBalance--;
                                        if (braceBalance < 0)
                                        {
                                            result.Errors.Add("ASCII FBX has unmatched closing brace '}'.");
                                            braceStop = true;
                                        }
                                    }
                                }
                            }

                            if (prevWasCr)
                            {
                                prevWasCr = false;
                                if (ch == '\n')
                                {
                                    lineSegStart = i + 1;
                                    continue;
                                }
                            }

                            if (ch == '\r' || ch == '\n')
                            {
                                CheckLineSubstrings(chars.Slice(lineSegStart, i - lineSegStart), lineRolling, ref lineRollKeep,
                                    ref lineGeometryCounted, ref lineSkinCounted, ref lineClusterCounted,
                                    ref lineBlendShapeCounted, ref lineBlendShapeChannelCounted);
                                FinishLine();
                                lineRollKeep = 0;
                                prevWasCr = ch == '\r';
                                lineSegStart = i + 1;
                                continue;
                            }

                            if (!lineStarted)
                            {
                                if (char.IsWhiteSpace(ch))
                                {
                                    continue;
                                }

                                lineStarted = true;
                                if (ch == ';')
                                {
                                    lineIsComment = true;
                                }
                            }

                            if (!lineIsComment && linePrefixLen < linePrefixCap)
                            {
                                linePrefix[linePrefixLen++] = ch;
                            }
                        }

                        if (lineSegStart < chars.Length)
                        {
                            CheckLineSubstrings(chars.Slice(lineSegStart), lineRolling, ref lineRollKeep,
                                ref lineGeometryCounted, ref lineSkinCounted, ref lineClusterCounted,
                                ref lineBlendShapeCounted, ref lineBlendShapeChannelCounted);
                        }
                    }

                    if (isEof)
                    {
                        break;
                    }
                }

                FinishLine();
            }
            finally
            {
                ArrayPool<char>.Shared.Return(charBuf);
                ArrayPool<byte>.Shared.Return(byteBuf);
            }

            if (!hasHeader)
            {
                result.Errors.Add("ASCII FBX is missing FBXHeaderExtension section.");
            }
            if (!hasGlobalSettings)
            {
                result.Errors.Add("ASCII FBX is missing GlobalSettings section.");
            }
            if (!hasObjects)
            {
                result.Errors.Add("ASCII FBX is missing Objects section.");
            }
            if (!hasConnections)
            {
                result.Errors.Add("ASCII FBX is missing Connections section.");
            }

            result.HasTakes = hasTakes;
            result.HasBindPose = hasBindPose;

            if (braceStop)
            {
                result.Errors.Add("ASCII FBX has unbalanced braces (net balance -1).");
            }
            else if (braceBalance != 0)
            {
                result.Errors.Add($"ASCII FBX has unbalanced braces (net balance {braceBalance}).");
            }

            result.ModelCount = modelCount;
            result.GeometryCount = geometryCount;
            result.MaterialCount = materialCount;
            result.SkinCount = skinCount;
            result.ClusterCount = clusterCount;
            result.BlendShapeCount = blendShapeCount;
            result.BlendShapeChannelCount = blendShapeChannelCount;
            result.AnimStackCount = animStackCount;
            result.AnimLayerCount = animLayerCount;
            result.AnimCurveNodeCount = animCurveNodeCount;
            result.AnimCurveCount = animCurveCount;
            result.UvLayerCount = uvLayerCount;
            result.NormalLayerCount = normalLayerCount;
            result.TangentLayerCount = tangentLayerCount;
            result.BinormalLayerCount = binormalLayerCount;
            result.ColorLayerCount = colorLayerCount;
            result.ConnectionCount = connectionCount;

            if (hasVersion7500)
            {
                result.Version = 7500;
            }
            else if (hasVersion7400)
            {
                result.Version = 7400;
            }

            static void CheckLineSubstrings(
                ReadOnlySpan<char> seg,
                char[] rollingBuf,
                ref int keep,
                ref bool isGeoMesh,
                ref bool isSkin,
                ref bool isCluster,
                ref bool isBlendShape,
                ref bool isBlendShapeChannel)
            {
                if (seg.IsEmpty)
                {
                    return;
                }

                const int cap = 32;
                if (keep > 0)
                {
                    int take = Math.Min(cap, seg.Length);
                    seg.Slice(0, take).CopyTo(rollingBuf.AsSpan(keep));
                    ReadOnlySpan<char> bridge = rollingBuf.AsSpan(0, keep + take);
                    if (!isGeoMesh && bridge.Contains("\"Mesh\" {".AsSpan(), StringComparison.Ordinal)) isGeoMesh = true;
                    if (!isSkin && bridge.Contains("\"Skin\" {".AsSpan(), StringComparison.Ordinal)) isSkin = true;
                    if (!isCluster && bridge.Contains("\"Cluster\" {".AsSpan(), StringComparison.Ordinal)) isCluster = true;
                    if (!isBlendShape && bridge.Contains("\"BlendShape\" {".AsSpan(), StringComparison.Ordinal)) isBlendShape = true;
                    if (!isBlendShapeChannel && bridge.Contains("\"BlendShapeChannel\" {".AsSpan(), StringComparison.Ordinal)) isBlendShapeChannel = true;
                }

                if (!isGeoMesh && seg.Contains("\"Mesh\" {".AsSpan(), StringComparison.Ordinal)) isGeoMesh = true;
                if (!isSkin && seg.Contains("\"Skin\" {".AsSpan(), StringComparison.Ordinal)) isSkin = true;
                if (!isCluster && seg.Contains("\"Cluster\" {".AsSpan(), StringComparison.Ordinal)) isCluster = true;
                if (!isBlendShape && seg.Contains("\"BlendShape\" {".AsSpan(), StringComparison.Ordinal)) isBlendShape = true;
                if (!isBlendShapeChannel && seg.Contains("\"BlendShapeChannel\" {".AsSpan(), StringComparison.Ordinal)) isBlendShapeChannel = true;

                if (seg.Length >= cap)
                {
                    seg.Slice(seg.Length - cap, cap).CopyTo(rollingBuf);
                    keep = cap;
                }
                else
                {
                    int combined = keep + seg.Length;
                    if (combined <= cap)
                    {
                        seg.CopyTo(rollingBuf.AsSpan(keep));
                        keep = combined;
                    }
                    else
                    {
                        int drop = combined - cap;
                        rollingBuf.AsSpan(drop, keep - drop).CopyTo(rollingBuf);
                        seg.CopyTo(rollingBuf.AsSpan(keep - drop));
                        keep = cap;
                    }
                }
            }
        }

        private static void ValidateAscii(ReadOnlySpan<byte> bytes, FbxValidationResult result)
        {
            for (int i = 0; i < bytes.Length; i++)
            {
                if (bytes[i] == 0)
                {
                    result.Errors.Add($"ASCII FBX contains unexpected NUL byte at offset {i}.");
                    break;
                }
            }

            string text = Encoding.UTF8.GetString(bytes);
            if (!text.Contains("FBXHeaderExtension:", StringComparison.Ordinal))
            {
                result.Errors.Add("ASCII FBX is missing FBXHeaderExtension section.");
            }
            if (!text.Contains("GlobalSettings:", StringComparison.Ordinal))
            {
                result.Errors.Add("ASCII FBX is missing GlobalSettings section.");
            }
            if (!text.Contains("Objects:", StringComparison.Ordinal))
            {
                result.Errors.Add("ASCII FBX is missing Objects section.");
            }
            if (!text.Contains("Connections:", StringComparison.Ordinal))
            {
                result.Errors.Add("ASCII FBX is missing Connections section.");
            }

            result.HasTakes = text.Contains("Takes:", StringComparison.Ordinal);
            result.HasBindPose = text.Contains("\"BindPose\"", StringComparison.Ordinal);

            int braceBalance = 0;
            bool inString = false;
            for (int i = 0; i < text.Length; i++)
            {
                char ch = text[i];
                if (ch == '"')
                {
                    inString = !inString;
                }
                else if (!inString)
                {
                    if (ch == '{') braceBalance++;
                    else if (ch == '}')
                    {
                        braceBalance--;
                        if (braceBalance < 0)
                        {
                            result.Errors.Add("ASCII FBX has unmatched closing brace '}'.");
                            break;
                        }
                    }
                }
            }

            if (braceBalance != 0)
            {
                result.Errors.Add($"ASCII FBX has unbalanced braces (net balance {braceBalance}).");
            }

            int modelCount = 0;
            int geometryCount = 0;
            int materialCount = 0;
            int skinCount = 0;
            int clusterCount = 0;
            int blendShapeCount = 0;
            int blendShapeChannelCount = 0;
            int animStackCount = 0;
            int animLayerCount = 0;
            int animCurveNodeCount = 0;
            int animCurveCount = 0;
            int uvLayerCount = 0;
            int normalLayerCount = 0;
            int tangentLayerCount = 0;
            int binormalLayerCount = 0;
            int colorLayerCount = 0;
            int connectionCount = 0;

            using (var reader = new StringReader(text))
            {
                string? rawLine;
                while ((rawLine = reader.ReadLine()) != null)
                {
                    var line = rawLine.AsSpan().TrimStart();
                    if (line.IsEmpty || line[0] == ';')
                    {
                        continue;
                    }

                    if (line.StartsWith("Model:", StringComparison.Ordinal))
                    {
                        modelCount++;
                    }
                    else if (line.StartsWith("Geometry:", StringComparison.Ordinal)
                        && line.Contains("\"Mesh\" {", StringComparison.Ordinal))
                    {
                        geometryCount++;
                    }
                    else if (line.StartsWith("Material:", StringComparison.Ordinal))
                    {
                        materialCount++;
                    }
                    else if (line.StartsWith("Deformer:", StringComparison.Ordinal))
                    {
                        if (line.Contains("\"Skin\" {", StringComparison.Ordinal)) skinCount++;
                        else if (line.Contains("\"Cluster\" {", StringComparison.Ordinal)) clusterCount++;
                        else if (line.Contains("\"BlendShape\" {", StringComparison.Ordinal)) blendShapeCount++;
                        else if (line.Contains("\"BlendShapeChannel\" {", StringComparison.Ordinal)) blendShapeChannelCount++;
                    }
                    else if (line.StartsWith("AnimationStack:", StringComparison.Ordinal))
                    {
                        animStackCount++;
                    }
                    else if (line.StartsWith("AnimationLayer:", StringComparison.Ordinal))
                    {
                        animLayerCount++;
                    }
                    else if (line.StartsWith("AnimationCurveNode:", StringComparison.Ordinal))
                    {
                        animCurveNodeCount++;
                    }
                    else if (line.StartsWith("AnimationCurve:", StringComparison.Ordinal))
                    {
                        animCurveCount++;
                    }
                    else if (line.StartsWith("LayerElementUV:", StringComparison.Ordinal))
                    {
                        uvLayerCount++;
                    }
                    else if (line.StartsWith("LayerElementNormal:", StringComparison.Ordinal))
                    {
                        normalLayerCount++;
                    }
                    else if (line.StartsWith("LayerElementTangent:", StringComparison.Ordinal))
                    {
                        tangentLayerCount++;
                    }
                    else if (line.StartsWith("LayerElementBinormal:", StringComparison.Ordinal))
                    {
                        binormalLayerCount++;
                    }
                    else if (line.StartsWith("LayerElementColor:", StringComparison.Ordinal))
                    {
                        colorLayerCount++;
                    }
                    else if (line.StartsWith("C: \"", StringComparison.Ordinal))
                    {
                        connectionCount++;
                    }
                }
            }

            result.ModelCount = modelCount;
            result.GeometryCount = geometryCount;
            result.MaterialCount = materialCount;
            result.SkinCount = skinCount;
            result.ClusterCount = clusterCount;
            result.BlendShapeCount = blendShapeCount;
            result.BlendShapeChannelCount = blendShapeChannelCount;
            result.AnimStackCount = animStackCount;
            result.AnimLayerCount = animLayerCount;
            result.AnimCurveNodeCount = animCurveNodeCount;
            result.AnimCurveCount = animCurveCount;
            result.UvLayerCount = uvLayerCount;
            result.NormalLayerCount = normalLayerCount;
            result.TangentLayerCount = tangentLayerCount;
            result.BinormalLayerCount = binormalLayerCount;
            result.ColorLayerCount = colorLayerCount;
            result.ConnectionCount = connectionCount;

            if (text.Contains("FBXVersion: 7500", StringComparison.Ordinal))
            {
                result.Version = 7500;
            }
            else if (text.Contains("FBXVersion: 7400", StringComparison.Ordinal))
            {
                result.Version = 7400;
            }
        }
    }
}

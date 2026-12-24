#nullable enable
using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;

namespace AssetStudio.Interchange
{
    /// <summary>
    /// Streaming, zero-dependency pure-C# USDZ package writer adhering to the Pixar/Apple USDZ
    /// specification: uncompressed ZIP (STORE, method 0), root .usda as the first entry, and
    /// exact 64-byte payload alignment on every archive entry via ZIP extra-field padding.
    /// </summary>
    public static class UsdzPackageWriter
    {
        private const uint LocalFileHeaderSignature = 0x04034B50u;
        private const uint CentralDirectoryHeaderSignature = 0x02014B50u;
        private const uint EndOfCentralDirectorySignature = 0x06054B50u;
        private const uint Zip64EndOfCentralDirectorySignature = 0x06064B50u;
        private const uint Zip64EndOfCentralDirectoryLocatorSignature = 0x07064B50u;

        private const ushort CompressionMethodStore = 0;
        private const ushort GeneralPurposeUtf8Flag = 0x0800;
        private const ushort DeterministicDosTime = 0x0000; // 00:00:00
        private const ushort DeterministicDosDate = 0x0021; // 1980-01-01
        private const ushort Zip64ExtraHeaderId = 0x0001;
        private const ushort UsdzPaddingExtraHeaderId = 0x1986;
        private const int AlignmentBytes = 64;

        private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
        private static readonly Lazy<uint[]> Crc32Tables = new(BuildCrc32SlicingBy8Tables);

        private readonly record struct ZipEntryRecord(
            string EntryName,
            byte[] NameBytes,
            long LocalHeaderOffset,
            long PayloadOffset,
            uint Crc32,
            long Size);

        public static UsdWriteStatistics ExportFile(
            IImported imported,
            string outputPath,
            UsdExportOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(imported);
            if (string.IsNullOrWhiteSpace(outputPath))
            {
                throw new ArgumentException("Output path cannot be empty.", nameof(outputPath));
            }

            options ??= new UsdExportOptions();
            string fullPath = Path.GetFullPath(outputPath);
            string? dir = Path.GetDirectoryName(fullPath);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            string rootBaseName = UsdaWriter.SanitizeUsdIdentifier(
                Path.GetFileNameWithoutExtension(fullPath),
                "scene");
            string rootUsdaEntryName = rootBaseName + ".usda";

            var textureMap = options.IncludeMaterials && options.EmbedTexturesInUsdz
                ? UsdaWriter.BuildDeterministicTextureMap(imported.TextureList, out var orderedTextures)
                : BuildEmptyTextureMap(out orderedTextures);

            string tempUsdzPath = fullPath + "." + Guid.NewGuid().ToString("N") + ".tmp";

            try
            {
                UsdWriteStatistics stats = new();
                using (var usdzStream = new FileStream(tempUsdzPath, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 64 * 1024))
                {
                    var records = new List<ZipEntryRecord>(1 + orderedTextures.Count);

                    // Entry 0 MUST be the root .usda file, streamed directly at its 64-byte-aligned offset.
                    var rootRecord = WriteAlignedStoreEntryStreaming(
                        usdzStream,
                        rootUsdaEntryName,
                        dest =>
                        {
                            using var writer = new StreamWriter(dest, Utf8NoBom, 64 * 1024, leaveOpen: true) { NewLine = "\n" };
                            stats = UsdaWriter.WriteTo(
                                imported,
                                writer,
                                options,
                                textureAssetPathResolver: options.IncludeMaterials && options.EmbedTexturesInUsdz
                                    ? name => UsdaWriter.TryResolveTexturePath(textureMap, name, prefixDotSlash: false)
                                    : null,
                                cancellationToken: cancellationToken);
                            writer.Flush();
                        });
                    records.Add(rootRecord);

                    // Subsequent entries: embedded textures streamed in a single pass with inline CRC-32 and LFH backpatch.
                    var embeddedNames = new List<string>(orderedTextures.Count);
                    for (int i = 0; i < orderedTextures.Count; i++)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        var (archiveRelPath, tex) = orderedTextures[i];
                        if (!tex.HasData)
                        {
                            continue;
                        }

                        var texRecord = WriteAlignedStoreEntryStreaming(
                            usdzStream,
                            archiveRelPath,
                            dest => tex.CopyDataTo(dest));
                        records.Add(texRecord);
                        embeddedNames.Add(archiveRelPath);
                    }

                    WriteCentralDirectoryAndEocd(usdzStream, records);
                    usdzStream.Flush();
                    stats.WrittenTextureFiles = embeddedNames;
                }

                File.Move(tempUsdzPath, fullPath, overwrite: true);
                return stats;
            }
            catch
            {
                TryDeleteFile(tempUsdzPath);
                throw;
            }
        }

        private static Dictionary<string, string> BuildEmptyTextureMap(
            out List<(string ArchiveRelativePath, ImportedTexture Texture)> orderedTextures)
        {
            orderedTextures = new List<(string, ImportedTexture)>();
            return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        }

        private static ZipEntryRecord WriteAlignedStoreEntryStreaming(
            Stream archiveStream,
            string entryName,
            Action<Stream> writePayload)
        {
            string normalizedName = entryName.Replace('\\', '/').TrimStart('/');
            byte[] nameBytes = Utf8NoBom.GetBytes(normalizedName);
            long localHeaderOffset = archiveStream.Position;

            long unalignedPayloadOffset = localHeaderOffset + 30L + nameBytes.Length;
            int padExtraLen = ComputeAlignmentExtraLength(unalignedPayloadOffset);
            if (padExtraLen > ushort.MaxValue)
            {
                throw new InvalidDataException($"ZIP extra field length ({padExtraLen}) exceeds maximum.");
            }

            Span<byte> header = stackalloc byte[30];
            BinaryPrimitives.WriteUInt32LittleEndian(header.Slice(0, 4), LocalFileHeaderSignature);
            BinaryPrimitives.WriteUInt16LittleEndian(header.Slice(4, 2), 20);
            BinaryPrimitives.WriteUInt16LittleEndian(header.Slice(6, 2), GeneralPurposeUtf8Flag);
            BinaryPrimitives.WriteUInt16LittleEndian(header.Slice(8, 2), CompressionMethodStore);
            BinaryPrimitives.WriteUInt16LittleEndian(header.Slice(10, 2), DeterministicDosTime);
            BinaryPrimitives.WriteUInt16LittleEndian(header.Slice(12, 2), DeterministicDosDate);
            BinaryPrimitives.WriteUInt32LittleEndian(header.Slice(14, 4), 0u);
            BinaryPrimitives.WriteUInt32LittleEndian(header.Slice(18, 4), 0u);
            BinaryPrimitives.WriteUInt32LittleEndian(header.Slice(22, 4), 0u);
            BinaryPrimitives.WriteUInt16LittleEndian(header.Slice(26, 2), checked((ushort)nameBytes.Length));
            BinaryPrimitives.WriteUInt16LittleEndian(header.Slice(28, 2), checked((ushort)padExtraLen));

            archiveStream.Write(header);
            archiveStream.Write(nameBytes, 0, nameBytes.Length);

            if (padExtraLen > 0)
            {
                Span<byte> pad = stackalloc byte[padExtraLen];
                pad.Clear();
                BinaryPrimitives.WriteUInt16LittleEndian(pad.Slice(0, 2), UsdzPaddingExtraHeaderId);
                BinaryPrimitives.WriteUInt16LittleEndian(pad.Slice(2, 2), checked((ushort)(padExtraLen - 4)));
                archiveStream.Write(pad);
            }

            long payloadOffset = archiveStream.Position;
            if ((payloadOffset % AlignmentBytes) != 0)
            {
                throw new InvalidOperationException($"USDZ alignment invariant violated for '{normalizedName}' at offset {payloadOffset}.");
            }

            var hashingStream = new Crc32WriteStream(archiveStream);
            writePayload(hashingStream);
            hashingStream.Flush();

            uint crc32 = hashingStream.GetFinalCrc32();
            long payloadLength = hashingStream.BytesWritten;
            long endPos = archiveStream.Position;
            if (endPos - payloadOffset != payloadLength)
            {
                throw new IOException($"USDZ entry '{normalizedName}' wrote {endPos - payloadOffset} bytes instead of tracked {payloadLength} bytes.");
            }

            if (payloadLength < uint.MaxValue)
            {
                Span<byte> patch = stackalloc byte[12];
                BinaryPrimitives.WriteUInt32LittleEndian(patch.Slice(0, 4), crc32);
                BinaryPrimitives.WriteUInt32LittleEndian(patch.Slice(4, 4), (uint)payloadLength);
                BinaryPrimitives.WriteUInt32LittleEndian(patch.Slice(8, 4), (uint)payloadLength);
                archiveStream.Position = localHeaderOffset + 14L;
                archiveStream.Write(patch);
                archiveStream.Position = endPos;
                return new ZipEntryRecord(normalizedName, nameBytes, localHeaderOffset, payloadOffset, crc32, payloadLength);
            }

            const int zip64ExtraLen = 20;
            long newUnalignedOffset = localHeaderOffset + 30L + nameBytes.Length + zip64ExtraLen;
            int newPadExtraLen = ComputeAlignmentExtraLength(newUnalignedOffset);
            int totalExtraLen = zip64ExtraLen + newPadExtraLen;
            if (totalExtraLen > ushort.MaxValue)
            {
                throw new InvalidDataException($"ZIP extra field length ({totalExtraLen}) exceeds maximum.");
            }

            long newPayloadOffset = newUnalignedOffset + newPadExtraLen;
            long delta = newPayloadOffset - payloadOffset;
            if (delta < 0)
            {
                throw new InvalidOperationException($"USDZ Zip64 header expansion produced invalid shift {delta} for '{normalizedName}'.");
            }
            if (delta > 0)
            {
                ShiftPayloadForward(archiveStream, payloadOffset, payloadLength, delta);
            }

            BinaryPrimitives.WriteUInt16LittleEndian(header.Slice(4, 2), 45);
            BinaryPrimitives.WriteUInt32LittleEndian(header.Slice(14, 4), crc32);
            BinaryPrimitives.WriteUInt32LittleEndian(header.Slice(18, 4), uint.MaxValue);
            BinaryPrimitives.WriteUInt32LittleEndian(header.Slice(22, 4), uint.MaxValue);
            BinaryPrimitives.WriteUInt16LittleEndian(header.Slice(28, 2), checked((ushort)totalExtraLen));

            archiveStream.Position = localHeaderOffset;
            archiveStream.Write(header);
            archiveStream.Write(nameBytes, 0, nameBytes.Length);

            Span<byte> z64 = stackalloc byte[zip64ExtraLen];
            BinaryPrimitives.WriteUInt16LittleEndian(z64.Slice(0, 2), Zip64ExtraHeaderId);
            BinaryPrimitives.WriteUInt16LittleEndian(z64.Slice(2, 2), 16);
            BinaryPrimitives.WriteUInt64LittleEndian(z64.Slice(4, 8), (ulong)payloadLength);
            BinaryPrimitives.WriteUInt64LittleEndian(z64.Slice(12, 8), (ulong)payloadLength);
            archiveStream.Write(z64);

            if (newPadExtraLen > 0)
            {
                Span<byte> newPad = stackalloc byte[newPadExtraLen];
                newPad.Clear();
                BinaryPrimitives.WriteUInt16LittleEndian(newPad.Slice(0, 2), UsdzPaddingExtraHeaderId);
                BinaryPrimitives.WriteUInt16LittleEndian(newPad.Slice(2, 2), checked((ushort)(newPadExtraLen - 4)));
                archiveStream.Write(newPad);
            }

            if ((newPayloadOffset % AlignmentBytes) != 0)
            {
                throw new InvalidOperationException($"USDZ alignment invariant violated for '{normalizedName}' at offset {newPayloadOffset}.");
            }

            archiveStream.Position = newPayloadOffset + payloadLength;
            return new ZipEntryRecord(normalizedName, nameBytes, localHeaderOffset, newPayloadOffset, crc32, payloadLength);
        }

        private static void ShiftPayloadForward(Stream stream, long payloadOffset, long payloadLength, long delta)
        {
            const int chunkSize = 1024 * 1024;
            byte[] buffer = ArrayPool<byte>.Shared.Rent(chunkSize);
            try
            {
                long remaining = payloadLength;
                while (remaining > 0)
                {
                    int toMove = (int)Math.Min(chunkSize, remaining);
                    long srcPos = payloadOffset + remaining - toMove;
                    stream.Position = srcPos;
                    stream.ReadExactly(buffer.AsSpan(0, toMove));
                    stream.Position = srcPos + delta;
                    stream.Write(buffer, 0, toMove);
                    remaining -= toMove;
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
        }

        private static void WriteCentralDirectoryAndEocd(Stream archiveStream, List<ZipEntryRecord> records)
        {
            long centralDirStart = archiveStream.Position;
            Span<byte> cdh = stackalloc byte[46];
            Span<byte> z64Buf = stackalloc byte[28];

            for (int i = 0; i < records.Count; i++)
            {
                var r = records[i];
                bool z64Size = r.Size >= uint.MaxValue;
                bool z64Offset = r.LocalHeaderOffset >= uint.MaxValue;
                int z64DataBytes = (z64Size ? 16 : 0) + (z64Offset ? 8 : 0);
                int extraLen = z64DataBytes > 0 ? 4 + z64DataBytes : 0;

                BinaryPrimitives.WriteUInt32LittleEndian(cdh.Slice(0, 4), CentralDirectoryHeaderSignature);
                BinaryPrimitives.WriteUInt16LittleEndian(cdh.Slice(4, 2), (ushort)(extraLen > 0 ? 45 : 20)); // version made by
                BinaryPrimitives.WriteUInt16LittleEndian(cdh.Slice(6, 2), (ushort)(extraLen > 0 ? 45 : 20)); // version needed
                BinaryPrimitives.WriteUInt16LittleEndian(cdh.Slice(8, 2), GeneralPurposeUtf8Flag);
                BinaryPrimitives.WriteUInt16LittleEndian(cdh.Slice(10, 2), CompressionMethodStore);
                BinaryPrimitives.WriteUInt16LittleEndian(cdh.Slice(12, 2), DeterministicDosTime);
                BinaryPrimitives.WriteUInt16LittleEndian(cdh.Slice(14, 2), DeterministicDosDate);
                BinaryPrimitives.WriteUInt32LittleEndian(cdh.Slice(16, 4), r.Crc32);
                BinaryPrimitives.WriteUInt32LittleEndian(cdh.Slice(20, 4), z64Size ? uint.MaxValue : (uint)r.Size);
                BinaryPrimitives.WriteUInt32LittleEndian(cdh.Slice(24, 4), z64Size ? uint.MaxValue : (uint)r.Size);
                BinaryPrimitives.WriteUInt16LittleEndian(cdh.Slice(28, 2), checked((ushort)r.NameBytes.Length));
                BinaryPrimitives.WriteUInt16LittleEndian(cdh.Slice(30, 2), checked((ushort)extraLen));
                BinaryPrimitives.WriteUInt16LittleEndian(cdh.Slice(32, 2), 0); // comment length
                BinaryPrimitives.WriteUInt16LittleEndian(cdh.Slice(34, 2), 0); // disk number start
                BinaryPrimitives.WriteUInt16LittleEndian(cdh.Slice(36, 2), 0); // internal file attrs
                BinaryPrimitives.WriteUInt32LittleEndian(cdh.Slice(38, 4), 0); // external file attrs
                BinaryPrimitives.WriteUInt32LittleEndian(cdh.Slice(42, 4), z64Offset ? uint.MaxValue : (uint)r.LocalHeaderOffset);

                archiveStream.Write(cdh);
                archiveStream.Write(r.NameBytes, 0, r.NameBytes.Length);

                if (extraLen > 0)
                {
                    Span<byte> z64 = z64Buf.Slice(0, extraLen);
                    int pos = 0;
                    BinaryPrimitives.WriteUInt16LittleEndian(z64.Slice(pos, 2), Zip64ExtraHeaderId); pos += 2;
                    BinaryPrimitives.WriteUInt16LittleEndian(z64.Slice(pos, 2), (ushort)z64DataBytes); pos += 2;
                    if (z64Size)
                    {
                        BinaryPrimitives.WriteUInt64LittleEndian(z64.Slice(pos, 8), (ulong)r.Size); pos += 8;
                        BinaryPrimitives.WriteUInt64LittleEndian(z64.Slice(pos, 8), (ulong)r.Size); pos += 8;
                    }
                    if (z64Offset)
                    {
                        BinaryPrimitives.WriteUInt64LittleEndian(z64.Slice(pos, 8), (ulong)r.LocalHeaderOffset);
                    }
                    archiveStream.Write(z64);
                }
            }

            long centralDirSize = archiveStream.Position - centralDirStart;
            bool needsZip64Eocd = records.Count >= ushort.MaxValue
                || centralDirSize >= uint.MaxValue
                || centralDirStart >= uint.MaxValue;

            if (needsZip64Eocd)
            {
                long zip64EocdOffset = archiveStream.Position;
                Span<byte> z64Eocd = stackalloc byte[56];
                BinaryPrimitives.WriteUInt32LittleEndian(z64Eocd.Slice(0, 4), Zip64EndOfCentralDirectorySignature);
                BinaryPrimitives.WriteUInt64LittleEndian(z64Eocd.Slice(4, 8), 44UL);
                BinaryPrimitives.WriteUInt16LittleEndian(z64Eocd.Slice(12, 2), 45);
                BinaryPrimitives.WriteUInt16LittleEndian(z64Eocd.Slice(14, 2), 45);
                BinaryPrimitives.WriteUInt32LittleEndian(z64Eocd.Slice(16, 4), 0);
                BinaryPrimitives.WriteUInt32LittleEndian(z64Eocd.Slice(20, 4), 0);
                BinaryPrimitives.WriteUInt64LittleEndian(z64Eocd.Slice(24, 8), (ulong)records.Count);
                BinaryPrimitives.WriteUInt64LittleEndian(z64Eocd.Slice(32, 8), (ulong)records.Count);
                BinaryPrimitives.WriteUInt64LittleEndian(z64Eocd.Slice(40, 8), (ulong)centralDirSize);
                BinaryPrimitives.WriteUInt64LittleEndian(z64Eocd.Slice(48, 8), (ulong)centralDirStart);
                archiveStream.Write(z64Eocd);

                Span<byte> z64Loc = stackalloc byte[20];
                BinaryPrimitives.WriteUInt32LittleEndian(z64Loc.Slice(0, 4), Zip64EndOfCentralDirectoryLocatorSignature);
                BinaryPrimitives.WriteUInt32LittleEndian(z64Loc.Slice(4, 4), 0);
                BinaryPrimitives.WriteUInt64LittleEndian(z64Loc.Slice(8, 8), (ulong)zip64EocdOffset);
                BinaryPrimitives.WriteUInt32LittleEndian(z64Loc.Slice(16, 4), 1);
                archiveStream.Write(z64Loc);
            }

            Span<byte> eocd = stackalloc byte[22];
            BinaryPrimitives.WriteUInt32LittleEndian(eocd.Slice(0, 4), EndOfCentralDirectorySignature);
            BinaryPrimitives.WriteUInt16LittleEndian(eocd.Slice(4, 2), 0);
            BinaryPrimitives.WriteUInt16LittleEndian(eocd.Slice(6, 2), 0);
            ushort count16 = records.Count >= ushort.MaxValue ? ushort.MaxValue : (ushort)records.Count;
            BinaryPrimitives.WriteUInt16LittleEndian(eocd.Slice(8, 2), count16);
            BinaryPrimitives.WriteUInt16LittleEndian(eocd.Slice(10, 2), count16);
            BinaryPrimitives.WriteUInt32LittleEndian(eocd.Slice(12, 4), centralDirSize >= uint.MaxValue ? uint.MaxValue : (uint)centralDirSize);
            BinaryPrimitives.WriteUInt32LittleEndian(eocd.Slice(16, 4), centralDirStart >= uint.MaxValue ? uint.MaxValue : (uint)centralDirStart);
            BinaryPrimitives.WriteUInt16LittleEndian(eocd.Slice(20, 2), 0);
            archiveStream.Write(eocd);
        }

        private static int ComputeAlignmentExtraLength(long unalignedPayloadOffset)
        {
            int rem = (int)(unalignedPayloadOffset % AlignmentBytes);
            if (rem == 0)
            {
                return 0;
            }

            int pad = AlignmentBytes - rem;
            // ZIP extra field requires a 4-byte header (headerId + dataSize).
            if (pad < 4)
            {
                pad += AlignmentBytes;
            }

            return pad;
        }

        internal static uint UpdateCrc32(uint crc, ReadOnlySpan<byte> data)
        {
            uint[] tables = Crc32Tables.Value;
            uint c = crc;
            int offset = 0;
            int remaining = data.Length;

            while (remaining >= 8)
            {
                uint low = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(offset, 4)) ^ c;
                uint high = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(offset + 4, 4));
                c = tables[7 * 256 + (low & 0xFF)]
                    ^ tables[6 * 256 + ((low >> 8) & 0xFF)]
                    ^ tables[5 * 256 + ((low >> 16) & 0xFF)]
                    ^ tables[4 * 256 + (low >> 24)]
                    ^ tables[3 * 256 + (high & 0xFF)]
                    ^ tables[2 * 256 + ((high >> 8) & 0xFF)]
                    ^ tables[1 * 256 + ((high >> 16) & 0xFF)]
                    ^ tables[0 * 256 + (high >> 24)];
                offset += 8;
                remaining -= 8;
            }

            while (remaining > 0)
            {
                c = tables[(c ^ data[offset]) & 0xFF] ^ (c >> 8);
                offset++;
                remaining--;
            }

            return c;
        }

        private static uint[] BuildCrc32SlicingBy8Tables()
        {
            var tables = new uint[8 * 256];
            for (uint i = 0; i < 256; i++)
            {
                uint c = i;
                for (int bit = 0; bit < 8; bit++)
                {
                    c = (c & 1u) != 0 ? (0xEDB88320u ^ (c >> 1)) : (c >> 1);
                }
                tables[i] = c;
            }

            for (uint i = 0; i < 256; i++)
            {
                uint c = tables[i];
                for (int t = 1; t < 8; t++)
                {
                    c = tables[c & 0xFF] ^ (c >> 8);
                    tables[(t << 8) + i] = c;
                }
            }
            return tables;
        }

        private sealed class Crc32WriteStream : Stream
        {
            private readonly Stream _inner;
            private uint _crc = 0xFFFFFFFFu;
            private long _bytesWritten;

            public Crc32WriteStream(Stream inner)
            {
                _inner = inner;
            }

            public long BytesWritten => _bytesWritten;
            public uint GetFinalCrc32() => ~_crc;

            public override bool CanRead => false;
            public override bool CanSeek => false;
            public override bool CanWrite => true;
            public override long Length => _bytesWritten;
            public override long Position
            {
                get => _bytesWritten;
                set => throw new NotSupportedException();
            }

            public override void Flush() => _inner.Flush();

            public override void Write(byte[] buffer, int offset, int count)
            {
                if (count <= 0)
                {
                    return;
                }
                _crc = UpdateCrc32(_crc, buffer.AsSpan(offset, count));
                _inner.Write(buffer, offset, count);
                _bytesWritten += count;
            }

            public override void Write(ReadOnlySpan<byte> buffer)
            {
                if (buffer.Length == 0)
                {
                    return;
                }
                _crc = UpdateCrc32(_crc, buffer);
                _inner.Write(buffer);
                _bytesWritten += buffer.Length;
            }

            public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
        }

        private static void TryDeleteFile(string path)
        {
            try
            {
                if (File.Exists(path))
                {
                    File.Delete(path);
                }
            }
            catch
            {
            }
        }
    }
}

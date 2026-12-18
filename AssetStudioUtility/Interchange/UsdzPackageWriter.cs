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
        private static readonly uint[] Crc32Table = BuildCrc32Table();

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

            string tempUsdaPath = fullPath + "." + Guid.NewGuid().ToString("N") + ".root.usda.tmp";
            string tempUsdzPath = fullPath + "." + Guid.NewGuid().ToString("N") + ".tmp";

            try
            {
                // Step 1: Stream the root .usda to a temporary file while computing its IEEE CRC-32 and byte length.
                UsdWriteStatistics stats;
                uint rootCrc;
                long rootLength;
                using (var usdaFileStream = new FileStream(tempUsdaPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 64 * 1024))
                using (var hashingStream = new Crc32WriteStream(usdaFileStream))
                using (var writer = new StreamWriter(hashingStream, Utf8NoBom, 64 * 1024, leaveOpen: true) { NewLine = "\n" })
                {
                    stats = UsdaWriter.WriteTo(
                        imported,
                        writer,
                        options,
                        textureAssetPathResolver: options.IncludeMaterials && options.EmbedTexturesInUsdz
                            ? name => UsdaWriter.TryResolveTexturePath(textureMap, name, prefixDotSlash: false)
                            : null,
                        cancellationToken: cancellationToken);
                    writer.Flush();
                    hashingStream.Flush();
                    rootCrc = hashingStream.GetFinalCrc32();
                    rootLength = hashingStream.BytesWritten;
                }

                // Step 2: Assemble the aligned, uncompressed USDZ archive streamingly.
                using (var usdzStream = new FileStream(tempUsdzPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 64 * 1024))
                {
                    var records = new List<ZipEntryRecord>(1 + orderedTextures.Count);

                    // Entry 0 MUST be the root .usda file.
                    using (var rootReadStream = new FileStream(tempUsdaPath, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024))
                    {
                        var rootRecord = WriteAlignedStoreEntryFromStream(
                            usdzStream,
                            rootUsdaEntryName,
                            rootReadStream,
                            rootLength,
                            rootCrc,
                            cancellationToken);
                        records.Add(rootRecord);
                    }

                    // Subsequent entries: embedded textures (streamed with pooled buffer; zero giant allocations).
                    var embeddedNames = new List<string>(orderedTextures.Count);
                    for (int i = 0; i < orderedTextures.Count; i++)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        var (archiveRelPath, tex) = orderedTextures[i];
                        if (!tex.HasData)
                        {
                            continue;
                        }

                        var measure = new Crc32MeasureStream();
                        tex.CopyDataTo(measure);
                        uint texCrc = measure.GetFinalCrc32();
                        long texLen = measure.BytesWritten;

                        var texRecord = WriteAlignedStoreEntryFromAction(
                            usdzStream,
                            archiveRelPath,
                            texLen,
                            texCrc,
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
            finally
            {
                TryDeleteFile(tempUsdaPath);
            }
        }

        private static Dictionary<string, string> BuildEmptyTextureMap(
            out List<(string ArchiveRelativePath, ImportedTexture Texture)> orderedTextures)
        {
            orderedTextures = new List<(string, ImportedTexture)>();
            return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        }

        private static ZipEntryRecord WriteAlignedStoreEntryFromStream(
            Stream archiveStream,
            string entryName,
            Stream payloadStream,
            long payloadLength,
            uint crc32,
            CancellationToken cancellationToken)
        {
            return WriteAlignedStoreEntryFromAction(
                archiveStream,
                entryName,
                payloadLength,
                crc32,
                dest => CopyStreamPooled(payloadStream, dest, cancellationToken));
        }

        private static ZipEntryRecord WriteAlignedStoreEntryFromAction(
            Stream archiveStream,
            string entryName,
            long payloadLength,
            uint crc32,
            Action<Stream> writePayload)
        {
            string normalizedName = entryName.Replace('\\', '/').TrimStart('/');
            byte[] nameBytes = Utf8NoBom.GetBytes(normalizedName);
            long localHeaderOffset = archiveStream.Position;

            bool needsZip64Size = payloadLength >= uint.MaxValue;
            int zip64ExtraLen = needsZip64Size ? 20 : 0; // 4-byte header + 8-byte uncompressed + 8-byte compressed
            long unalignedPayloadOffset = localHeaderOffset + 30L + nameBytes.Length + zip64ExtraLen;

            int padExtraLen = ComputeAlignmentExtraLength(unalignedPayloadOffset);
            int totalExtraLen = zip64ExtraLen + padExtraLen;
            if (totalExtraLen > ushort.MaxValue)
            {
                throw new InvalidDataException($"ZIP extra field length ({totalExtraLen}) exceeds maximum.");
            }

            Span<byte> header = stackalloc byte[30];
            BinaryPrimitives.WriteUInt32LittleEndian(header.Slice(0, 4), LocalFileHeaderSignature);
            BinaryPrimitives.WriteUInt16LittleEndian(header.Slice(4, 2), (ushort)(needsZip64Size ? 45 : 20));
            BinaryPrimitives.WriteUInt16LittleEndian(header.Slice(6, 2), GeneralPurposeUtf8Flag);
            BinaryPrimitives.WriteUInt16LittleEndian(header.Slice(8, 2), CompressionMethodStore);
            BinaryPrimitives.WriteUInt16LittleEndian(header.Slice(10, 2), DeterministicDosTime);
            BinaryPrimitives.WriteUInt16LittleEndian(header.Slice(12, 2), DeterministicDosDate);
            BinaryPrimitives.WriteUInt32LittleEndian(header.Slice(14, 4), crc32);
            BinaryPrimitives.WriteUInt32LittleEndian(header.Slice(18, 4), needsZip64Size ? uint.MaxValue : (uint)payloadLength);
            BinaryPrimitives.WriteUInt32LittleEndian(header.Slice(22, 4), needsZip64Size ? uint.MaxValue : (uint)payloadLength);
            BinaryPrimitives.WriteUInt16LittleEndian(header.Slice(26, 2), checked((ushort)nameBytes.Length));
            BinaryPrimitives.WriteUInt16LittleEndian(header.Slice(28, 2), checked((ushort)totalExtraLen));

            archiveStream.Write(header);
            archiveStream.Write(nameBytes, 0, nameBytes.Length);

            if (needsZip64Size)
            {
                Span<byte> z64 = stackalloc byte[20];
                BinaryPrimitives.WriteUInt16LittleEndian(z64.Slice(0, 2), Zip64ExtraHeaderId);
                BinaryPrimitives.WriteUInt16LittleEndian(z64.Slice(2, 2), 16);
                BinaryPrimitives.WriteUInt64LittleEndian(z64.Slice(4, 8), (ulong)payloadLength);
                BinaryPrimitives.WriteUInt64LittleEndian(z64.Slice(12, 8), (ulong)payloadLength);
                archiveStream.Write(z64);
            }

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

            writePayload(archiveStream);

            long writtenBytes = archiveStream.Position - payloadOffset;
            if (writtenBytes != payloadLength)
            {
                throw new IOException($"USDZ entry '{normalizedName}' wrote {writtenBytes} bytes instead of declared {payloadLength} bytes.");
            }

            return new ZipEntryRecord(normalizedName, nameBytes, localHeaderOffset, payloadOffset, crc32, payloadLength);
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

        private static void CopyStreamPooled(Stream source, Stream destination, CancellationToken cancellationToken)
        {
            byte[] buffer = ArrayPool<byte>.Shared.Rent(64 * 1024);
            try
            {
                int read;
                while ((read = source.Read(buffer, 0, buffer.Length)) > 0)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    destination.Write(buffer, 0, read);
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
        }

        internal static uint UpdateCrc32(uint crc, ReadOnlySpan<byte> data)
        {
            uint c = crc;
            for (int i = 0; i < data.Length; i++)
            {
                c = Crc32Table[(c ^ data[i]) & 0xFF] ^ (c >> 8);
            }
            return c;
        }

        private static uint[] BuildCrc32Table()
        {
            var table = new uint[256];
            for (uint i = 0; i < 256; i++)
            {
                uint c = i;
                for (int bit = 0; bit < 8; bit++)
                {
                    c = (c & 1u) != 0 ? (0xEDB88320u ^ (c >> 1)) : (c >> 1);
                }
                table[i] = c;
            }
            return table;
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

        private sealed class Crc32MeasureStream : Stream
        {
            private uint _crc = 0xFFFFFFFFu;
            private long _bytesWritten;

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

            public override void Flush() { }

            public override void Write(byte[] buffer, int offset, int count)
            {
                if (count <= 0)
                {
                    return;
                }
                _crc = UpdateCrc32(_crc, buffer.AsSpan(offset, count));
                _bytesWritten += count;
            }

            public override void Write(ReadOnlySpan<byte> buffer)
            {
                if (buffer.Length == 0)
                {
                    return;
                }
                _crc = UpdateCrc32(_crc, buffer);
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

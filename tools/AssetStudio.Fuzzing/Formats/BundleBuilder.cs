using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text;
using K4os.Compression.LZ4;

namespace AssetStudio.Fuzzing.Formats
{
    public sealed record BundleNode(string Path, byte[] Data, uint Flags = 4);

    /// <summary>Builds UnityFS (v6/v7/v8), UnityRaw/UnityWeb (v3), UnityWebData and gzip/brotli container seeds.</summary>
    public static class BundleBuilder
    {
        public static byte[] UnityFs(
            IReadOnlyList<BundleNode> nodes,
            CompressionType blockCompression = CompressionType.Lz4,
            CompressionType infoCompression = CompressionType.Lz4,
            uint version = 6,
            bool blocksInfoAtEnd = false,
            int blockSize = 0x20000,
            string unityVersion = "2022.3.20f1")
        {
            using var raw = new MemoryStream();
            var dir = new List<(long Offset, long Size, uint Flags, string Path)>();
            foreach (var n in nodes)
            {
                dir.Add((raw.Position, n.Data.Length, n.Flags, n.Path));
                raw.Write(n.Data);
            }
            var payload = raw.ToArray();

            var blocks = new List<(uint U, uint C, ushort F)>();
            using var blockData = new MemoryStream();
            int cursor = 0;
            do
            {
                int len = Math.Min(blockSize, payload.Length - cursor);
                var slice = payload.AsSpan(cursor, len);
                var stored = Compress(slice, blockCompression);
                blocks.Add(((uint)len, (uint)stored.Length, (ushort)blockCompression));
                blockData.Write(stored);
                cursor += len;
            }
            while (cursor < payload.Length);

            var info = new BinWriter(bigEndian: true);
            info.Zeros(16);
            info.I32(blocks.Count);
            foreach (var b in blocks)
            {
                info.U32(b.U).U32(b.C).U16(b.F);
            }
            info.I32(dir.Count);
            foreach (var d in dir)
            {
                info.I64(d.Offset).I64(d.Size).U32(d.Flags).CString(d.Path);
            }
            var infoRaw = info.ToArray();
            var infoStored = Compress(infoRaw, infoCompression);

            uint flags = (uint)infoCompression | (uint)ArchiveFlags.BlocksAndDirectoryInfoCombined;
            if (blocksInfoAtEnd) flags |= (uint)ArchiveFlags.BlocksInfoAtTheEnd;
            bool pad = version >= 7;
            if (pad) flags |= (uint)ArchiveFlags.BlockInfoNeedPaddingAtStart;

            var w = new BinWriter(bigEndian: true);
            w.CString("UnityFS").U32(version).CString("5.x.x").CString(unityVersion);
            long sizePos = w.Position;
            w.I64(0).U32((uint)infoStored.Length).U32((uint)infoRaw.Length).U32(flags);
            if (pad) w.Align(16);
            if (!blocksInfoAtEnd)
            {
                w.Bytes(infoStored);
                if (pad) w.Align(16);
                w.Bytes(blockData.ToArray());
            }
            else
            {
                w.Bytes(blockData.ToArray());
                w.Bytes(infoStored);
            }
            w.PatchI64BE(sizePos, w.Length);
            return w.ToArray();
        }

        /// <summary>Legacy UnityRaw (uncompressed) or UnityWeb (LZMA alone) version-3 bundle.</summary>
        public static byte[] Legacy(IReadOnlyList<BundleNode> nodes, bool unityWeb, uint version = 3, string unityVersion = "5.6.7f1")
        {
            // Directory + file payloads live inside the (optionally compressed) level block.
            var dir = new BinWriter(bigEndian: true);
            dir.I32(nodes.Count);
            int headerLen = 4;
            foreach (var n in nodes) headerLen += Encoding.UTF8.GetByteCount(n.Path) + 1 + 8;
            int offset = headerLen;
            foreach (var n in nodes)
            {
                dir.CString(n.Path).U32((uint)offset).U32((uint)n.Data.Length);
                offset += n.Data.Length;
            }
            foreach (var n in nodes) dir.Bytes(n.Data);
            var level = dir.ToArray();
            var stored = unityWeb ? LiteralLzmaEncoder.CompressAlone(level) : level;

            var w = new BinWriter(bigEndian: true);
            w.CString(unityWeb ? "UnityWeb" : "UnityRaw").U32(version).CString("5.x.x").CString(unityVersion);
            if (version >= 4)
            {
                w.Zeros(16).U32(0);
            }
            w.U32((uint)stored.Length);           // minimumStreamedBytes
            long headerSizePos = w.Position;
            w.U32(0);                              // header size (patched)
            w.U32(1);                              // levels before streaming
            w.I32(1);                              // level count
            w.U32((uint)stored.Length).U32((uint)level.Length);
            if (version >= 2) w.U32(0);            // complete file size (patched)
            if (version >= 3) w.U32((uint)headerLen);
            long headerEnd = w.Position;
            w.Bytes(stored);
            w.PatchU32BE(headerSizePos, (uint)headerEnd);
            if (version >= 2) w.PatchU32BE(headerEnd - (version >= 3 ? 8 : 4), (uint)w.Length);
            return w.ToArray();
        }

        /// <summary>UnityWebData1.0 container (WebGL data file).</summary>
        public static byte[] WebData(IReadOnlyList<BundleNode> nodes)
        {
            var w = new BinWriter(bigEndian: false);
            w.CString("UnityWebData1.0");
            long headLenPos = w.Position;
            w.I32(0);
            int headLength = (int)w.Position;
            foreach (var n in nodes) headLength += 12 + Encoding.UTF8.GetByteCount(n.Path);
            int offset = headLength;
            foreach (var n in nodes)
            {
                var path = Encoding.UTF8.GetBytes(n.Path);
                w.I32(offset).I32(n.Data.Length).I32(path.Length).Bytes(path);
                offset += n.Data.Length;
            }
            foreach (var n in nodes) w.Bytes(n.Data);
            w.PatchI32(headLenPos, headLength);
            return w.ToArray();
        }

        public static byte[] GZip(byte[] data)
        {
            using var ms = new MemoryStream();
            using (var gz = new GZipStream(ms, CompressionLevel.Fastest, leaveOpen: true)) gz.Write(data);
            return ms.ToArray();
        }

        public static byte[] Brotli(byte[] data)
        {
            using var ms = new MemoryStream();
            using (var br = new BrotliStream(ms, CompressionLevel.Fastest, leaveOpen: true)) br.Write(data);
            return ms.ToArray();
        }

        public static byte[] Compress(ReadOnlySpan<byte> input, CompressionType type)
        {
            switch (type)
            {
                case CompressionType.None:
                    return input.ToArray();
                case CompressionType.Lz4:
                case CompressionType.Lz4HC:
                    {
                        if (input.Length == 0) return Array.Empty<byte>();
                        var dst = new byte[LZ4Codec.MaximumOutputSize(input.Length)];
                        int n = LZ4Codec.Encode(input, dst, type == CompressionType.Lz4HC ? LZ4Level.L09_HC : LZ4Level.L00_FAST);
                        return dst.AsSpan(0, n).ToArray();
                    }
                case CompressionType.Lzma:
                    return LiteralLzmaEncoder.CompressRaw(input);
                default:
                    throw new NotSupportedException(type.ToString());
            }
        }
    }
}

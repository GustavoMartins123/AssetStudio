using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace AssetStudio
{
    public class WebFile
    {
        public StreamFile[] fileList;

        private class WebData
        {
            public int dataOffset;
            public int dataLength;
            public string path = string.Empty;
        }

        public WebFile(EndianBinaryReader reader)
        {
            reader.Endian = EndianType.LittleEndian;
            var streamLength = reader.BaseStream.Length;
            var signature = reader.ReadStringToNull();
            var headLength = reader.ReadInt32();
            if (headLength < reader.BaseStream.Position || headLength > streamLength)
            {
                throw new InvalidDataException($"Invalid WebFile header length {headLength} (file length {streamLength}).");
            }
            var dataList = new List<WebData>();
            long minPayloadOffset = long.MaxValue;
            long maxPayloadEnd = 0;
            while (reader.BaseStream.Position < headLength)
            {
                if (headLength - reader.BaseStream.Position < 12)
                {
                    throw new InvalidDataException($"Truncated WebFile directory entry at position {reader.BaseStream.Position} (header length {headLength}).");
                }
                var data = new WebData();
                data.dataOffset = reader.ReadInt32();
                data.dataLength = reader.ReadInt32();
                var pathLength = reader.ReadInt32();
                if (pathLength < 0 || pathLength > headLength - reader.BaseStream.Position)
                {
                    throw new InvalidDataException($"Invalid WebFile entry path length {pathLength}.");
                }
                if (data.dataOffset < 0 || data.dataLength < 0 || (long)data.dataOffset + data.dataLength > streamLength)
                {
                    throw new InvalidDataException($"Invalid WebFile entry range (offset {data.dataOffset}, length {data.dataLength}, file length {streamLength}).");
                }
                data.path = Encoding.UTF8.GetString(reader.ReadBytes(pathLength));
                if (data.dataLength > 0)
                {
                    if (data.dataOffset < minPayloadOffset)
                    {
                        minPayloadOffset = data.dataOffset;
                    }
                    long end = (long)data.dataOffset + data.dataLength;
                    if (end > maxPayloadEnd)
                    {
                        maxPayloadEnd = end;
                    }
                }
                dataList.Add(data);
            }

            fileList = new StreamFile[dataList.Count];
            if (dataList.Count == 0)
            {
                return;
            }

            try
            {
                PopulateFileStreams(reader.BaseStream, dataList, minPayloadOffset, maxPayloadEnd);
            }
            catch
            {
                for (int i = 0; i < fileList.Length; i++)
                {
                    fileList[i]?.stream?.Dispose();
                }
                throw;
            }
        }

        private void PopulateFileStreams(Stream baseStream, List<WebData> dataList, long minPayloadOffset, long maxPayloadEnd)
        {
            if (maxPayloadEnd <= minPayloadOffset)
            {
                for (int i = 0; i < dataList.Count; i++)
                {
                    fileList[i] = CreateEntry(dataList[i], new MemoryStream(Array.Empty<byte>(), writable: false));
                }
                return;
            }

            // 1. Direct zero-copy slice over an exposable in-memory buffer (survives reader disposal).
            if (TryGetBackingMemoryBuffer(baseStream, out var memBuffer, out var memBaseOffset))
            {
                for (int i = 0; i < dataList.Count; i++)
                {
                    var data = dataList[i];
                    Stream entryStream = data.dataLength == 0
                        ? new MemoryStream(Array.Empty<byte>(), writable: false)
                        : new MemoryStream(memBuffer, CheckedMemoryOffset(memBaseOffset, data.dataOffset, memBuffer.Length, data.dataLength), data.dataLength, writable: false, publiclyVisible: true);
                    fileList[i] = CreateEntry(data, entryStream);
                }
                return;
            }

            // 2. Direct zero-copy ref-counted SubStream over a disk file or parent file-backed SubStream.
            // EnsureHandle() opens the OS handle eagerly while the parent stream is still open so even
            // DeleteOnClose temporary files stay readable after the caller disposes the parent reader.
            if (TryAcquireSharedFileBacking(baseStream, out var sharedHandle, out var baseFileOffset, out var releaseLocalHandle))
            {
                try
                {
                    for (int i = 0; i < dataList.Count; i++)
                    {
                        var data = dataList[i];
                        Stream entryStream = data.dataLength == 0
                            ? new MemoryStream(Array.Empty<byte>(), writable: false)
                            : new SubStream(sharedHandle, CheckedAddOffset(baseFileOffset, data.dataOffset, "WebFile entry offset"), data.dataLength);
                        fileList[i] = CreateEntry(data, entryStream);
                    }
                    return;
                }
                finally
                {
                    if (releaseLocalHandle)
                    {
                        sharedHandle.Release();
                    }
                }
            }

            // Zero-copy ref-counted SubStream views over random-access cloneable streams
            // (for example, SegmentedBufferStream or CompositeSplitStream) so entries outlive
            // the parent reader without copying the container payload.
            if (TryGetRandomAccessCloneable(baseStream, out var cloneableSource, out var randomAccessBaseOffset))
            {
                for (int i = 0; i < dataList.Count; i++)
                {
                    var data = dataList[i];
                    Stream entryStream;
                    if (data.dataLength == 0)
                    {
                        entryStream = new MemoryStream(Array.Empty<byte>(), writable: false);
                    }
                    else
                    {
                        Stream entryView = cloneableSource.CloneWithIndependentPosition();
                        try
                        {
                            entryStream = new SubStream(
                                entryView,
                                CheckedAddOffset(randomAccessBaseOffset, data.dataOffset, "WebFile entry offset"),
                                data.dataLength,
                                syncRoot: null,
                                leaveOpen: false);
                        }
                        catch
                        {
                            entryView.Dispose();
                            throw;
                        }
                    }
                    fileList[i] = CreateEntry(data, entryStream);
                }
                return;
            }

            // 3. Fallback for non-exposable MemoryStream or custom seekable streams (e.g., DecryptedStream):
            // materialize the physical payload span [minPayloadOffset, maxPayloadEnd) ONCE and hand out zero-copy
            // slices over it, so overlapping/deduplicated entries never amplify memory beyond the physical container.
            long spanLength = maxPayloadEnd - minPayloadOffset;
            if (spanLength <= Array.MaxLength)
            {
                var sharedBytes = new byte[(int)spanLength];
                ReadSpanExact(baseStream, minPayloadOffset, sharedBytes);
                for (int i = 0; i < dataList.Count; i++)
                {
                    var data = dataList[i];
                    Stream entryStream = data.dataLength == 0
                        ? new MemoryStream(Array.Empty<byte>(), writable: false)
                        : new MemoryStream(sharedBytes, (int)(data.dataOffset - minPayloadOffset), data.dataLength, writable: false, publiclyVisible: true);
                    fileList[i] = CreateEntry(data, entryStream);
                }
                return;
            }

            // Very large (>2 GiB) non-file seekable stream: spill the physical span once to a temp file and slice it.
            using var tempStream = BundleFile.CreateTemporaryStream("webfile", "payload", spanLength);
            CopySpanExact(baseStream, minPayloadOffset, spanLength, tempStream);
            tempStream.Flush();
            var tempHandle = SharedFileHandle.Acquire(tempStream.Name);
            try
            {
                tempHandle.EnsureHandle();
                for (int i = 0; i < dataList.Count; i++)
                {
                    var data = dataList[i];
                    Stream entryStream = data.dataLength == 0
                        ? new MemoryStream(Array.Empty<byte>(), writable: false)
                        : new SubStream(tempHandle, data.dataOffset - minPayloadOffset, data.dataLength);
                    fileList[i] = CreateEntry(data, entryStream);
                }
            }
            finally
            {
                tempHandle.Release();
            }
        }

        private static StreamFile CreateEntry(WebData data, Stream stream)
        {
            return new StreamFile
            {
                path = data.path,
                fileName = Path.GetFileName(data.path.Replace('\\', '/')),
                stream = stream
            };
        }

        private static bool TryGetBackingMemoryBuffer(Stream stream, out byte[] buffer, out long baseOffset)
        {
            if (stream is MemoryStream memStream && memStream.TryGetBuffer(out var seg) && seg.Array != null)
            {
                buffer = seg.Array;
                baseOffset = seg.Offset;
                return true;
            }

            if (FileReader.TryGetPooledMemoryBuffer(stream, out var pooledBuf, out var pooledOffset, out _))
            {
                buffer = pooledBuf;
                baseOffset = pooledOffset;
                return true;
            }

            if (stream is SubStream subStream && subStream.BaseStream != null
                && TryGetBackingMemoryBuffer(subStream.BaseStream, out var innerBuf, out var innerOffset))
            {
                long combinedOffset = innerOffset + subStream.Offset;
                if (combinedOffset >= 0 && combinedOffset + subStream.Length <= innerBuf.Length)
                {
                    buffer = innerBuf;
                    baseOffset = combinedOffset;
                    return true;
                }
            }

            buffer = Array.Empty<byte>();
            baseOffset = 0;
            return false;
        }

        private static long CheckedAddOffset(long a, long b, string context)
        {
            if (a < 0 || b < 0 || b > long.MaxValue - a)
            {
                throw new InvalidDataException($"Invalid {context} ({a} + {b}).");
            }
            return a + b;
        }

        private static int CheckedMemoryOffset(long baseOffset, long entryOffset, int bufferLength, int entryLength)
        {
            long combined = CheckedAddOffset(baseOffset, entryOffset, "WebFile memory entry offset");
            if (combined > int.MaxValue || entryLength < 0 || combined > bufferLength - entryLength)
            {
                throw new InvalidDataException($"WebFile entry offset {combined} (length {entryLength}) exceeds buffer length {bufferLength}.");
            }
            return (int)combined;
        }

        private static bool TryGetRandomAccessCloneable(
            Stream stream,
            out IIndependentPositionStream cloneable,
            out long baseOffset)
        {
            long accumulatedOffset = 0;
            Stream? current = stream;
            while (current is SubStream sub)
            {
                accumulatedOffset = CheckedAddOffset(accumulatedOffset, sub.Offset, "WebFile substream offset");
                current = sub.BaseStream;
            }

            if (current is IRandomAccessBlockReader && current is IIndependentPositionStream independent)
            {
                cloneable = independent;
                baseOffset = accumulatedOffset;
                return true;
            }

            cloneable = null!;
            baseOffset = 0;
            return false;
        }

        private static bool TryAcquireSharedFileBacking(
            Stream stream,
            out SharedFileHandle sharedHandle,
            out long baseFileOffset,
            out bool releaseLocalHandle)
        {
            if (stream is SubStream subStream)
            {
                if (subStream.SharedHandle != null)
                {
                    try
                    {
                        subStream.SharedHandle.EnsureHandle();
                        sharedHandle = subStream.SharedHandle;
                        baseFileOffset = subStream.Offset;
                        releaseLocalHandle = false;
                        return true;
                    }
                    catch (IOException)
                    {
                    }
                    catch (UnauthorizedAccessException)
                    {
                    }
                }
                else if (!string.IsNullOrEmpty(subStream.FilePath))
                {
                    if (TryAcquireAndOpenHandle(subStream.FilePath, out sharedHandle))
                    {
                        baseFileOffset = subStream.Offset;
                        releaseLocalHandle = true;
                        return true;
                    }
                }
            }
            else if (stream is FileStream fileStream && !string.IsNullOrEmpty(fileStream.Name))
            {
                if (TryAcquireAndOpenHandle(fileStream.Name, out sharedHandle))
                {
                    baseFileOffset = 0;
                    releaseLocalHandle = true;
                    return true;
                }
            }

            sharedHandle = null!;
            baseFileOffset = 0;
            releaseLocalHandle = false;
            return false;
        }

        private static bool TryAcquireAndOpenHandle(string filePath, out SharedFileHandle sharedHandle)
        {
            SharedFileHandle? acquired = null;
            try
            {
                acquired = SharedFileHandle.Acquire(filePath);
                acquired.EnsureHandle();
                sharedHandle = acquired;
                return true;
            }
            catch (IOException)
            {
                acquired?.Release();
            }
            catch (UnauthorizedAccessException)
            {
                acquired?.Release();
            }
            catch (ArgumentException)
            {
                acquired?.Release();
            }
            sharedHandle = null!;
            return false;
        }

        private static void ReadSpanExact(Stream source, long offset, byte[] destination)
        {
            source.Position = offset;
            int total = 0;
            while (total < destination.Length)
            {
                int read = source.Read(destination, total, destination.Length - total);
                if (read <= 0)
                {
                    throw new EndOfStreamException($"Unexpected end of WebFile stream while reading payload at offset {offset + total}.");
                }
                total += read;
            }
        }

        private static void CopySpanExact(Stream source, long offset, long length, Stream destination)
        {
            source.Position = offset;
            byte[] copyBuffer = ArrayPool<byte>.Shared.Rent(81920);
            try
            {
                long remaining = length;
                while (remaining > 0)
                {
                    int toRead = (int)Math.Min(copyBuffer.Length, remaining);
                    int read = source.Read(copyBuffer, 0, toRead);
                    if (read <= 0)
                    {
                        throw new EndOfStreamException($"Unexpected end of WebFile stream while copying payload ({remaining} bytes remaining).");
                    }
                    destination.Write(copyBuffer, 0, read);
                    remaining -= read;
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(copyBuffer);
            }
        }
    }
}

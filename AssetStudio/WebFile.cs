using System;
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
            long totalPayloadBytes = 0;
            // UnityWebData is an uncompressed container: entries are laid out sequentially in the body.
            // Reject overlapping entry tables that would amplify memory beyond 2x the container length.
            long maxTotalPayloadBytes = streamLength <= long.MaxValue / 2 ? Math.Max(streamLength * 2L, 4096L) : long.MaxValue;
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
                if (data.dataLength > maxTotalPayloadBytes - totalPayloadBytes)
                {
                    throw new InvalidDataException(
                        $"WebFile overlapping entries declare {totalPayloadBytes + data.dataLength} total bytes, exceeding limit {maxTotalPayloadBytes} for a {streamLength}-byte container.");
                }
                totalPayloadBytes += data.dataLength;
                data.path = Encoding.UTF8.GetString(reader.ReadBytes(pathLength));
                dataList.Add(data);
            }
            fileList = new StreamFile[dataList.Count];
            try
            {
                for (int i = 0; i < dataList.Count; i++)
                {
                    var data = dataList[i];
                    var file = new StreamFile();
                    file.path = data.path;
                    file.fileName = Path.GetFileName(data.path.Replace('\\', '/'));
                    reader.BaseStream.Position = data.dataOffset;
                    file.stream = new MemoryStream(reader.ReadBytes(data.dataLength));
                    fileList[i] = file;
                }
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
    }
}

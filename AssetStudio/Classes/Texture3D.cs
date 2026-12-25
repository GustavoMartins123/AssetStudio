#nullable enable
using System;
using System.IO;
using System.Linq;

namespace AssetStudio
{
    public sealed class Texture3D : Texture
    {
        public int m_ColorSpace;
        public int m_Format;
        public int m_GraphicsFormat { get; set; }
        public TextureFormat m_TextureFormat;
        public int m_Width;
        public int m_Height;
        public int m_Depth;
        public bool m_MipMap;
        public int m_MipCount;
        public uint m_DataSize;
        public int m_CompleteImageSize
        {
            get => unchecked((int)m_DataSize);
            set => m_DataSize = unchecked((uint)value);
        }
        public GLTextureSettings m_TextureSettings;
        public int m_UsageMode;
        public bool m_IsReadable;
        public ResourceReader image_data;
        public StreamingInfo? m_StreamData;
        public bool IsFormatSupported { get; private set; }
        public bool IsTruncated { get; private set; }

        public Texture3D(ObjectReader reader) : base(reader)
        {
            var position = reader.Position;
            if (TryReadFromTypeTree())
            {
                return;
            }
            reader.Position = position;

            m_TextureSettings = new GLTextureSettings();
            image_data = new ResourceReader(Array.Empty<byte>());

            long objectEnd = Math.Min(reader.byteStart + reader.byteSize, reader.BaseStream.Length);
            bool is2019OrUp = version.Length > 0 && version[0] >= 2019;
            int minHeaderBytes = is2019OrUp ? 28 : 20;
            if (reader.Position + minHeaderBytes > objectEnd)
            {
                IsTruncated = true;
                Logger.Warning($"Texture3D '{m_Name}' (PathID {m_PathID}): truncated header.");
                return;
            }

            try
            {
                if (is2019OrUp) // 2019.1 and up
                {
                    m_ColorSpace = reader.ReadInt32();
                    m_Format = reader.ReadInt32();
                    m_Width = reader.ReadInt32();
                    m_Height = reader.ReadInt32();
                    m_Depth = reader.ReadInt32();
                    m_MipCount = reader.ReadInt32();
                    m_DataSize = reader.ReadUInt32();
                }
                else
                {
                    m_Width = reader.ReadInt32();
                    m_Height = reader.ReadInt32();
                    m_Depth = reader.ReadInt32();
                    m_Format = reader.ReadInt32();
                    if (version.Length >= 2 && (version[0] < 5 || (version[0] == 5 && version[1] < 2))) // < 5.2
                    {
                        m_MipMap = reader.ReadBoolean();
                        reader.AlignStream();
                        m_MipCount = m_MipMap ? ComputeFullMipCount(m_Width, m_Height, m_Depth) : 1;
                    }
                    else
                    {
                        m_MipCount = reader.ReadInt32();
                    }
                    m_DataSize = reader.ReadUInt32();
                }

                ResolveTextureFormat(isExplicitTextureFormat: !is2019OrUp);

                int minSettingsBytes = version.Length > 0 && version[0] >= 2017 ? 24 : 16;
                if (reader.Position + minSettingsBytes > objectEnd)
                {
                    IsTruncated = true;
                    Logger.Warning($"Texture3D '{m_Name}' (PathID {m_PathID}): truncated texture settings.");
                    return;
                }
                m_TextureSettings = new GLTextureSettings(reader);

                if (version.Length >= 2 && (version[0] > 2020 || (version[0] == 2020 && version[1] >= 2))) // 2020.2 and up
                {
                    if (reader.Position + 4 > objectEnd)
                    {
                        IsTruncated = true;
                        Logger.Warning($"Texture3D '{m_Name}' (PathID {m_PathID}): truncated m_UsageMode.");
                        return;
                    }
                    m_UsageMode = reader.ReadInt32();
                }

                if (HasIsReadable(version) && reader.Position + 1 <= objectEnd)
                {
                    m_IsReadable = reader.ReadBoolean();
                    reader.AlignStream();
                }

                if (reader.Position + 4 > objectEnd)
                {
                    IsTruncated = true;
                    Logger.Warning($"Texture3D '{m_Name}' (PathID {m_PathID}): missing image data header.");
                    return;
                }

                int imageDataSize = reader.ReadInt32();
                if (imageDataSize > 0)
                {
                    long remainingInObj = objectEnd - reader.Position;
                    if (imageDataSize <= remainingInObj)
                    {
                        image_data = new ResourceReader(reader, reader.BaseStream.Position, imageDataSize);
                        reader.BaseStream.Position += imageDataSize;
                        reader.AlignStream();
                        remainingInObj = objectEnd - reader.Position;
                        if (HasStreamData(version) && remainingInObj >= 12)
                        {
                            m_StreamData = new StreamingInfo(reader);
                        }
                    }
                    else
                    {
                        IsTruncated = true;
                        long available = Math.Max(0L, remainingInObj);
                        image_data = new ResourceReader(reader, reader.BaseStream.Position, available);
                        Logger.Warning($"Texture3D '{m_Name}' (PathID {m_PathID}): declared image data size {imageDataSize} exceeds remaining object bytes {remainingInObj}.");
                    }
                }
                else if (imageDataSize == 0 && HasStreamData(version) && reader.Position + 12 <= objectEnd)
                {
                    m_StreamData = new StreamingInfo(reader);
                    if (!string.IsNullOrEmpty(m_StreamData.path) && (m_StreamData.path.Length > 260 || m_StreamData.path.Any(char.IsControl)))
                    {
                        IsTruncated = true;
                        m_StreamData = null;
                        Logger.Warning($"Texture3D '{m_Name}' (PathID {m_PathID}): invalid StreamingInfo path.");
                        return;
                    }

                    if (!string.IsNullOrEmpty(m_StreamData.path) && m_StreamData.size > 0)
                    {
                        image_data = new ResourceReader(m_StreamData.path, assetsFile, m_StreamData.offset, m_StreamData.size);
                    }
                }
            }
            catch (Exception ex) when (ex is EndOfStreamException or InvalidDataException or ArgumentOutOfRangeException)
            {
                IsTruncated = true;
                Logger.Warning($"Texture3D '{m_Name}' (PathID {m_PathID}): failed binary read safely ({ex.Message}).");
            }
        }

        private static bool HasIsReadable(int[] version)
        {
            return version.Length >= 2 && ((version[0] == 5 && version[1] >= 6) || version[0] > 5);
        }

        private static bool HasStreamData(int[] version)
        {
            return version.Length >= 2 && ((version[0] == 5 && version[1] >= 6) || version[0] > 5);
        }

        private static int ComputeFullMipCount(int width, int height, int depth)
        {
            int maxDim = Math.Max(1, Math.Max(width, Math.Max(height, depth)));
            int mips = 1;
            while (maxDim > 1)
            {
                maxDim >>= 1;
                mips++;
            }
            return mips;
        }

        private void ResolveTextureFormat(bool isExplicitTextureFormat)
        {
            if (isExplicitTextureFormat || (version.Length > 0 && version[0] < 2019))
            {
                m_GraphicsFormat = 0;
                IsFormatSupported = Enum.IsDefined(typeof(TextureFormat), m_Format);
                m_TextureFormat = IsFormatSupported ? (TextureFormat)m_Format : default;
                return;
            }

            m_GraphicsFormat = m_Format;
            if (Texture2DArray.TryMapGraphicsFormatToTextureFormat(m_Format, out var mapped))
            {
                m_TextureFormat = mapped;
                IsFormatSupported = true;
            }
            else if (Enum.IsDefined(typeof(TextureFormat), m_Format))
            {
                m_TextureFormat = (TextureFormat)m_Format;
                IsFormatSupported = true;
            }
            else
            {
                m_TextureFormat = default;
                IsFormatSupported = false;
            }
        }

        public static bool IsSrgbGraphicsFormat(int graphicsFormat) =>
            Texture2DArray.IsSrgbGraphicsFormat(graphicsFormat);

        public static bool IsSignedGraphicsFormat(int graphicsFormat) =>
            Texture2DArray.IsSignedGraphicsFormat(graphicsFormat);

        [System.Diagnostics.CodeAnalysis.MemberNotNullWhen(true, nameof(m_TextureSettings), nameof(image_data))]
        private bool TryReadFromTypeTree()
        {
            var typeTree = serializedType?.m_Type;
            if (typeTree == null || typeTree.m_Nodes.Count == 0)
            {
                return false;
            }

            try
            {
                var nodes = typeTree.m_Nodes;
                var nextSibling = TypeTreeHelper.GetNextSiblingTable(nodes);
                reader.Reset();

                int colorSpace = 0;
                int format = 0;
                bool hasFormat = false;
                bool hasExplicitTextureFormat = false;
                int width = 0;
                int height = 0;
                int depth = 0;
                bool mipMap = false;
                int mipCount = 0;
                bool hasMipCount = false;
                uint dataSize = 0;
                GLTextureSettings? textureSettings = null;
                int usageMode = 0;
                bool isReadable = false;
                StreamingInfo? streamData = null;
                long imageDataOffset = 0;
                int imageDataSize = 0;
                long imageDataUnderscoreOffset = 0;
                int imageDataUnderscoreSize = 0;

                for (int i = 1; i < nodes.Count; i++)
                {
                    switch (nodes[i].m_Name)
                    {
                        case "m_Name":
                            TypeTreeHelper.TryReadString(nodes, nextSibling, reader, ref i, out m_Name);
                            break;
                        case "m_ColorSpace":
                            if (!TypeTreeHelper.TryReadInt32(nodes, nextSibling, reader, ref i, out colorSpace))
                                return false;
                            break;
                        case "m_Format":
                            if (!TypeTreeHelper.TryReadInt32(nodes, nextSibling, reader, ref i, out format))
                                return false;
                            hasFormat = true;
                            break;
                        case "m_TextureFormat":
                            if (!TypeTreeHelper.TryReadInt32(nodes, nextSibling, reader, ref i, out format))
                                return false;
                            hasFormat = true;
                            hasExplicitTextureFormat = true;
                            break;
                        case "m_Width":
                            if (!TypeTreeHelper.TryReadInt32(nodes, nextSibling, reader, ref i, out width))
                                return false;
                            break;
                        case "m_Height":
                            if (!TypeTreeHelper.TryReadInt32(nodes, nextSibling, reader, ref i, out height))
                                return false;
                            break;
                        case "m_Depth":
                            if (!TypeTreeHelper.TryReadInt32(nodes, nextSibling, reader, ref i, out depth))
                                return false;
                            break;
                        case "m_MipMap":
                            if (!TypeTreeHelper.TryReadBoolean(nodes, nextSibling, reader, ref i, out mipMap))
                                return false;
                            break;
                        case "m_MipCount":
                            if (!TypeTreeHelper.TryReadInt32(nodes, nextSibling, reader, ref i, out mipCount))
                                return false;
                            hasMipCount = true;
                            break;
                        case "m_DataSize":
                        case "m_CompleteImageSize":
                            if (!TypeTreeHelper.TryReadUInt32(nodes, nextSibling, reader, ref i, out dataSize))
                                return false;
                            break;
                        case "m_TextureSettings":
                            textureSettings = Texture2D.ReadTextureSettingsStreaming(nodes, nextSibling, reader, ref i);
                            break;
                        case "m_UsageMode":
                            if (!TypeTreeHelper.TryReadInt32(nodes, nextSibling, reader, ref i, out usageMode))
                                return false;
                            break;
                        case "m_IsReadable":
                            if (!TypeTreeHelper.TryReadBoolean(nodes, nextSibling, reader, ref i, out isReadable))
                                return false;
                            break;
                        case "m_StreamData":
                            streamData = Texture2D.ReadStreamingInfoStreaming(nodes, nextSibling, reader, ref i);
                            break;
                        case "image data":
                            TypeTreeHelper.TrySkipBlob(nodes, nextSibling, reader, ref i, out imageDataOffset, out imageDataSize);
                            break;
                        case "image_data":
                            TypeTreeHelper.TrySkipBlob(nodes, nextSibling, reader, ref i, out imageDataUnderscoreOffset, out imageDataUnderscoreSize);
                            break;
                        default:
                            TypeTreeHelper.SkipNode(nodes, nextSibling, reader, ref i);
                            break;
                    }
                }

                if (width < 0 || height < 0 || depth < 0 || !hasFormat)
                {
                    return false;
                }

                ResourceReader resourceReader;
                if (!string.IsNullOrEmpty(streamData?.path) && streamData.size > 0)
                {
                    resourceReader = new ResourceReader(streamData.path, assetsFile, streamData.offset, streamData.size);
                }
                else if (imageDataSize > 0)
                {
                    resourceReader = new ResourceReader(reader, imageDataOffset, imageDataSize);
                }
                else if (imageDataUnderscoreSize > 0)
                {
                    resourceReader = new ResourceReader(reader, imageDataUnderscoreOffset, imageDataUnderscoreSize);
                }
                else
                {
                    resourceReader = new ResourceReader(reader, reader.BaseStream.Position, 0);
                }

                m_ColorSpace = colorSpace;
                m_Format = format;
                m_Width = width;
                m_Height = height;
                m_Depth = depth;
                m_MipMap = mipMap;
                m_MipCount = hasMipCount ? mipCount : (mipMap ? ComputeFullMipCount(width, height, depth) : 1);
                m_DataSize = dataSize;
                m_TextureSettings = textureSettings ?? new GLTextureSettings();
                m_UsageMode = usageMode;
                m_IsReadable = isReadable;
                m_StreamData = streamData;
                image_data = resourceReader;
                ResolveTextureFormat(hasExplicitTextureFormat);
                return true;
            }
            catch
            {
                return false;
            }
        }
    }
}

using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections;
using System.Collections.Generic;
using System.IO;

namespace AssetStudio
{
    public sealed class TerrainSplatPrototype
    {
        public PPtr<Texture2D>? texture;
        public PPtr<Texture2D>? normalMap;
        public Vector2 tileSize = new Vector2(15f, 15f);
        public Vector2 tileOffset;
        public Vector4 specularMetallic;
        public float smoothness;
    }

    public sealed class TerrainSplatDatabase
    {
        public List<TerrainSplatPrototype> m_Splats = new List<TerrainSplatPrototype>();
        public List<PPtr<TerrainLayer>> m_TerrainLayers = new List<PPtr<TerrainLayer>>();
        public List<PPtr<Texture2D>> m_AlphaTextures = new List<PPtr<Texture2D>>();
        public int m_AlphamapResolution;
        public int m_BaseMapResolution;
        public int m_ColorSpace;
        public bool m_MaterialRequiresMetallic;
        public bool m_MaterialRequiresSmoothness;
    }

    public sealed class TerrainDetailPatch
    {
        public static readonly TerrainDetailPatch Empty = new TerrainDetailPatch();
        public byte[] layerIndices = Array.Empty<byte>();
        public byte[] numberOfObjects = Array.Empty<byte>();
    }

    public sealed class TerrainDetailPrototype
    {
        public PPtr<GameObject>? prototype;
        public PPtr<Texture2D>? prototypeTexture;
        public float minWidth = 1f;
        public float maxWidth = 2f;
        public float minHeight = 1f;
        public float maxHeight = 2f;
        public float noiseSeed;
        public float noiseSpread = 0.1f;
        public float holeEdgePadding;
        public float bendFactor = 0.1f;
        public Color healthyColor = new Color(0.2627f, 0.9765f, 0.1686f, 1f);
        public Color dryColor = new Color(0.8039f, 0.7373f, 0.102f, 1f);
        public float lightmapFactor = 1f;
        public int renderMode;
        public int usePrototypeMesh;
        public int useInstancing;
        public int useDensityScaling;
        public float alignToGround;
        public float positionJitter;
        public float density = 1f;
    }

    public sealed class TerrainTreePrototype
    {
        public PPtr<GameObject>? prefab;
        public float bendFactor;
        public int navMeshLod;
    }

    public struct TerrainTreeInstance
    {
        public Vector3 position;
        public float widthScale;
        public float heightScale;
        public float rotation;
        public uint color;
        public uint lightmapColor;
        public int index;
    }

    public sealed class TerrainDetailDatabase
    {
        public List<TerrainDetailPatch> m_Patches = new List<TerrainDetailPatch>();
        public List<TerrainDetailPrototype> m_DetailPrototypes = new List<TerrainDetailPrototype>();
        public int m_PatchCount;
        public int m_PatchSamples;
        public Color WavingGrassTint = new Color(0.69803923f, 0.6f, 0.5019608f, 0f);
        public float m_WavingGrassStrength = 0.5f;
        public float m_WavingGrassAmount = 0.5f;
        public float m_WavingGrassSpeed = 0.5f;
        public int m_DetailScatterMode;
        public List<TerrainTreeInstance> m_TreeInstances = new List<TerrainTreeInstance>();
        public List<TerrainTreePrototype> m_TreePrototypes = new List<TerrainTreePrototype>();

        public void Clear()
        {
            m_Patches.Clear();
            m_DetailPrototypes.Clear();
            m_PatchCount = 0;
            m_PatchSamples = 0;
            m_DetailScatterMode = 0;
            m_TreeInstances.Clear();
            m_TreePrototypes.Clear();
        }
    }

    public sealed class TerrainHeightmap
    {
        public short[] m_Heights = Array.Empty<short>();
        public byte[] m_Holes = Array.Empty<byte>();
        public bool m_EnableHolesTextureCompression = true;
        public int m_Resolution;
        public int m_Width;
        public int m_Height;
        public float m_Thickness = 1f;
        public int m_Levels;
        public Vector3 m_Scale = new Vector3(1f, 1f, 1f);

        public int EffectiveWidth => m_Width > 0 ? m_Width : m_Resolution;
        public int EffectiveHeight => m_Height > 0 ? m_Height : m_Resolution;

        public Vector3 TerrainSize => new Vector3(
            Math.Max(0, EffectiveWidth - 1) * m_Scale.X,
            m_Scale.Y,
            Math.Max(0, EffectiveHeight - 1) * m_Scale.Z);

        public bool HasValidHeightmap =>
            m_Heights != null
            && EffectiveWidth >= 2
            && EffectiveHeight >= 2
            && (long)m_Heights.Length >= (long)EffectiveWidth * EffectiveHeight
            && float.IsFinite(m_Scale.X) && m_Scale.X > 0f
            && float.IsFinite(m_Scale.Y)
            && float.IsFinite(m_Scale.Z) && m_Scale.Z > 0f;
    }

    public sealed class TerrainData : NamedObject
    {
        public TerrainSplatDatabase m_SplatDatabase = new TerrainSplatDatabase();
        public TerrainDetailDatabase m_DetailDatabase = new TerrainDetailDatabase();
        public TerrainHeightmap m_Heightmap = new TerrainHeightmap();
        public bool IsTruncated { get; private set; }

        public bool HasValidHeightmap => m_Heightmap != null && m_Heightmap.HasValidHeightmap;

        public TerrainData(ObjectReader reader)
            : base(PrepareSafeNamedObjectReader(reader, out var baseTruncated))
        {
            this.reader = reader;
            byteSize = reader.byteSize;
            m_Name ??= string.Empty;

            if (baseTruncated)
            {
                IsTruncated = true;
                Logger.Warning($"TerrainData (PathID {m_PathID}): truncated header (byteSize {reader.byteSize}).");
                return;
            }

            if (TryReadFromTypeTreeStreaming(reader))
            {
                NormalizeHeightmapDimensions();
                return;
            }

            ReadBinaryFallback(reader);
            NormalizeHeightmapDimensions();
        }

        private void NormalizeHeightmapDimensions()
        {
            if (m_Heightmap == null)
            {
                m_Heightmap = new TerrainHeightmap();
                return;
            }

            if (m_Heightmap.m_Resolution > 0)
            {
                if (m_Heightmap.m_Width <= 0) m_Heightmap.m_Width = m_Heightmap.m_Resolution;
                if (m_Heightmap.m_Height <= 0) m_Heightmap.m_Height = m_Heightmap.m_Resolution;
            }
            else if (m_Heightmap.m_Width > 0 && m_Heightmap.m_Height > 0)
            {
                m_Heightmap.m_Resolution = Math.Max(m_Heightmap.m_Width, m_Heightmap.m_Height);
            }
        }

        private void ReadBinaryFallback(ObjectReader reader)
        {
            try
            {
                int pptrBytes = reader.m_Version < SerializedFileFormatVersion.Unknown_14 ? 8 : 12;
                bool is2018_3OrUp = IsVersionAtLeast(2018, 3);
                bool is2019_3OrUp = IsVersionAtLeast(2019, 3);
                bool is5_0OrUp = IsVersionAtLeast(5, 0);
                bool is5_0_1OrUp = IsVersionAtLeast(5, 0, 1);

                // 1. SplatDatabase
                if (is2018_3OrUp)
                {
                    EnsureRemainingBytes(reader, 4);
                    int layerCount = reader.ReadInt32();
                    if (layerCount < 0 || (long)layerCount * pptrBytes > RemainingObjectBytes(reader))
                    {
                        throw new OverflowException($"Invalid TerrainData.m_TerrainLayers count: {layerCount}.");
                    }

                    reader.CheckArrayLength(layerCount, pptrBytes);
                    for (int i = 0; i < layerCount; i++)
                    {
                        EnsureRemainingBytes(reader, pptrBytes);
                        m_SplatDatabase.m_TerrainLayers.Add(new PPtr<TerrainLayer>(reader));
                    }
                }
                else
                {
                    EnsureRemainingBytes(reader, 4);
                    int splatCount = reader.ReadInt32();
                    int minSplatBytes = pptrBytes + 16;
                    if (splatCount < 0 || (long)splatCount * minSplatBytes > RemainingObjectBytes(reader))
                    {
                        throw new OverflowException($"Invalid TerrainData.m_Splats count: {splatCount}.");
                    }

                    reader.CheckArrayLength(splatCount, minSplatBytes);
                    for (int i = 0; i < splatCount; i++)
                    {
                        var proto = new TerrainSplatPrototype();
                        EnsureRemainingBytes(reader, pptrBytes);
                        proto.texture = new PPtr<Texture2D>(reader);
                        if (IsVersionAtLeast(4, 0))
                        {
                            EnsureRemainingBytes(reader, pptrBytes);
                            proto.normalMap = new PPtr<Texture2D>(reader);
                        }
                        EnsureRemainingBytes(reader, 16);
                        proto.tileSize = reader.ReadVector2();
                        proto.tileOffset = reader.ReadVector2();
                        if (is5_0_1OrUp)
                        {
                            EnsureRemainingBytes(reader, 20);
                            proto.specularMetallic = reader.ReadVector4();
                            proto.smoothness = reader.ReadSingle();
                        }
                        else if (is5_0OrUp)
                        {
                            EnsureRemainingBytes(reader, 4);
                            proto.smoothness = reader.ReadSingle();
                        }

                        m_SplatDatabase.m_Splats.Add(proto);
                    }
                }

                EnsureRemainingBytes(reader, 4);
                int alphaCount = reader.ReadInt32();
                if (alphaCount < 0 || (long)alphaCount * pptrBytes > RemainingObjectBytes(reader))
                {
                    throw new OverflowException($"Invalid TerrainData.m_AlphaTextures count: {alphaCount}.");
                }

                reader.CheckArrayLength(alphaCount, pptrBytes);
                for (int i = 0; i < alphaCount; i++)
                {
                    EnsureRemainingBytes(reader, pptrBytes);
                    m_SplatDatabase.m_AlphaTextures.Add(new PPtr<Texture2D>(reader));
                }

                EnsureRemainingBytes(reader, 8);
                m_SplatDatabase.m_AlphamapResolution = reader.ReadInt32();
                m_SplatDatabase.m_BaseMapResolution = reader.ReadInt32();

                // m_ColorSpace, m_MaterialRequiresMetallic, and m_MaterialRequiresSmoothness existed
                // in SplatDatabase on Unity 5.0..2018.2 and were removed in Unity 2018.3 with TerrainLayer.
                if (!is2018_3OrUp && is5_0OrUp && RemainingObjectBytes(reader) >= 4)
                {
                    m_SplatDatabase.m_ColorSpace = reader.ReadInt32();
                    if (is5_0_1OrUp && RemainingObjectBytes(reader) >= 4)
                    {
                        m_SplatDatabase.m_MaterialRequiresMetallic = reader.ReadBoolean();
                        m_SplatDatabase.m_MaterialRequiresSmoothness = reader.ReadBoolean();
                        reader.AlignStream();
                    }
                }

                long afterSplatOffset = reader.Position;

                // 2. DetailDatabase + Heightmap (try sequential read first; if DetailDatabase layout
                //    varies or has detail prototypes without TypeTree, recover Heightmap cleanly from
                //    the mathematically verified binary tail).
                try
                {
                    ReadDetailDatabaseBinary(reader, pptrBytes);
                    ReadHeightmapSequentialBinary(reader, is2019_3OrUp, is5_0OrUp);
                    NormalizeHeightmapDimensions();
                    if (HasValidHeightmap)
                    {
                        return;
                    }
                }
                catch (Exception ex) when (ex is EndOfStreamException or OverflowException or InvalidDataException or ArgumentOutOfRangeException)
                {
                    m_DetailDatabase.Clear();
                    // Fall through to tail-anchored binary recovery below.
                    Logger.Debug($"TerrainData (PathID {m_PathID}): sequential binary read fallback triggered ({ex.GetType().Name}: {ex.Message}).");
                }

                if (TryRecoverHeightmapFromBinaryTail(reader, afterSplatOffset, pptrBytes, is2019_3OrUp, is5_0OrUp))
                {
                    NormalizeHeightmapDimensions();
                    IsTruncated = false;
                    return;
                }

                IsTruncated = true;
                Logger.Warning($"TerrainData (PathID {m_PathID}): unable to recover heightmap from binary payload without TypeTree.");
            }
            catch (Exception ex) when (ex is EndOfStreamException or OverflowException or InvalidDataException or ArgumentOutOfRangeException)
            {
                IsTruncated = true;
                Logger.Warning($"TerrainData (PathID {m_PathID}): failed to read fields ({ex.GetType().Name}: {ex.Message}).");
            }
        }

        private void ReadHeightmapSequentialBinary(ObjectReader reader, bool is2019_3OrUp, bool is5_0OrUp)
        {
            EnsureRemainingBytes(reader, 4);
            int heightCount = reader.ReadInt32();
            if (heightCount < 0 || (long)heightCount * 2L > RemainingObjectBytes(reader))
            {
                throw new OverflowException($"Invalid TerrainData.m_Heights count: {heightCount}.");
            }

            EnsureRemainingBytes(reader, (long)heightCount * 2L);
            var heights = heightCount == 0 ? Array.Empty<short>() : new short[heightCount];
            for (int i = 0; i < heightCount; i++)
            {
                heights[i] = reader.ReadInt16();
            }
            reader.AlignStream();
            m_Heightmap.m_Heights = heights;

            if (is2019_3OrUp)
            {
                EnsureRemainingBytes(reader, 4);
                int holesCount = reader.ReadInt32();
                if (holesCount < 0 || holesCount > RemainingObjectBytes(reader))
                {
                    throw new OverflowException($"Invalid TerrainData.m_Holes count: {holesCount}.");
                }

                EnsureRemainingBytes(reader, holesCount);
                m_Heightmap.m_Holes = holesCount == 0 ? Array.Empty<byte>() : reader.ReadBytes(holesCount);
                reader.AlignStream();

                EnsureRemainingBytes(reader, 4);
                int holesLodCount = reader.ReadInt32();
                if (holesLodCount < 0 || holesLodCount > RemainingObjectBytes(reader))
                {
                    throw new OverflowException($"Invalid TerrainData.m_HolesLOD count: {holesLodCount}.");
                }

                EnsureRemainingBytes(reader, holesLodCount);
                reader.Position += holesLodCount;
                reader.AlignStream();

                EnsureRemainingBytes(reader, 1);
                m_Heightmap.m_EnableHolesTextureCompression = reader.ReadBoolean();
                reader.AlignStream();

                // Unity 2019.3+ still serializes m_PrecomputedError + m_MinMaxPatchHeights
                // before m_Resolution / m_Levels / m_Scale.
                long beforeErrorPos = reader.Position;
                bool readErrorVectors = false;
                if (RemainingObjectBytes(reader) >= 28)
                {
                    int preErrCount = reader.ReadInt32();
                    long remAfterPre = RemainingObjectBytes(reader);
                    if (preErrCount >= 0 && (long)preErrCount * 4L + 24 <= remAfterPre)
                    {
                        reader.Position += (long)preErrCount * 4L;
                        int minMaxCount = reader.ReadInt32();
                        long remAfterMinMax = RemainingObjectBytes(reader);
                        if (minMaxCount >= 0 && (long)minMaxCount * 4L + 20 <= remAfterMinMax)
                        {
                            reader.Position += (long)minMaxCount * 4L;
                            int candRes = reader.ReadInt32();
                            int candLevels = reader.ReadInt32();
                            var candScale = reader.ReadVector3();
                            if (IsPlausibleResolution(candRes, heightCount) && candLevels >= 0 && candLevels <= 30 && IsPlausibleScale(candScale))
                            {
                                m_Heightmap.m_Resolution = candRes;
                                m_Heightmap.m_Levels = candLevels;
                                m_Heightmap.m_Scale = candScale;
                                readErrorVectors = true;
                            }
                        }
                    }
                }

                if (!readErrorVectors)
                {
                    reader.Position = beforeErrorPos;
                    EnsureRemainingBytes(reader, 20);
                    m_Heightmap.m_Resolution = reader.ReadInt32();
                    m_Heightmap.m_Levels = reader.ReadInt32();
                    m_Heightmap.m_Scale = reader.ReadVector3();
                }
            }
            else
            {
                EnsureRemainingBytes(reader, 4);
                int precomputedCount = reader.ReadInt32();
                if (precomputedCount < 0 || (long)precomputedCount * 4L > RemainingObjectBytes(reader))
                {
                    throw new OverflowException($"Invalid Heightmap.m_PrecomputedError count: {precomputedCount}.");
                }
                EnsureRemainingBytes(reader, (long)precomputedCount * 4L);
                reader.Position += (long)precomputedCount * 4L;

                EnsureRemainingBytes(reader, 4);
                int minMaxCount = reader.ReadInt32();
                if (minMaxCount < 0 || (long)minMaxCount * 4L > RemainingObjectBytes(reader))
                {
                    throw new OverflowException($"Invalid Heightmap.m_MinMaxPatchHeights count: {minMaxCount}.");
                }
                EnsureRemainingBytes(reader, (long)minMaxCount * 4L);
                reader.Position += (long)minMaxCount * 4L;

                EnsureRemainingBytes(reader, 8);
                m_Heightmap.m_Width = reader.ReadInt32();
                m_Heightmap.m_Height = reader.ReadInt32();

                if (is5_0OrUp)
                {
                    EnsureRemainingBytes(reader, 4);
                    m_Heightmap.m_Thickness = reader.ReadSingle();
                }

                EnsureRemainingBytes(reader, 16);
                m_Heightmap.m_Levels = reader.ReadInt32();
                m_Heightmap.m_Scale = reader.ReadVector3();
            }
        }

        private bool TryRecoverHeightmapFromBinaryTail(
            ObjectReader reader,
            long minOffset,
            int pptrBytes,
            bool is2019_3OrUp,
            bool is5_0OrUp)
        {
            long objectEnd = reader.byteStart + reader.byteSize;
            if (minOffset < reader.byteStart) minOffset = reader.byteStart;
            if (objectEnd - minOffset < 32)
            {
                return false;
            }

            // Unity 2018.4+ appends m_PreloadShaders (vector<PPtr<Shader>>) after m_Heightmap.
            var endCandidates = new List<long>(4);
            long minCandidateEnd = minOffset + 24L;
            long maxCandidateEnd = objectEnd - 4L;
            if (maxCandidateEnd >= minCandidateEnd)
            {
                const int ScanChunkBytes = 65_536;
                bool isBigEndian = reader.Endian == EndianType.BigEndian;
                byte[] chunkBuf = ArrayPool<byte>.Shared.Rent(ScanChunkBytes);
                try
                {
                    long chunkHigh = maxCandidateEnd + 4L;
                    long highestAllowed = maxCandidateEnd;
                    while (chunkHigh > minCandidateEnd)
                    {
                        long chunkLow = Math.Max(minCandidateEnd, chunkHigh - ScanChunkBytes);
                        int toRead = (int)(chunkHigh - chunkLow);
                        reader.Position = chunkLow;
                        int bytesRead = 0;
                        while (bytesRead < toRead)
                        {
                            int n = reader.BaseStream.Read(chunkBuf, bytesRead, toRead - bytesRead);
                            if (n <= 0) break;
                            bytesRead += n;
                        }
                        if (bytesRead < 4)
                        {
                            if (chunkLow <= minCandidateEnd) break;
                            chunkHigh = chunkLow + 4L;
                            continue;
                        }

                        long scanTop = Math.Min(highestAllowed, chunkLow + bytesRead - 4L);
                        // Align start downward to (objectEnd - 4L) mod pptrBytes.
                        long rem = (maxCandidateEnd - scanTop) % pptrBytes;
                        long alignedStart = rem == 0 ? scanTop : scanTop - (pptrBytes - rem);
                        for (long candidateEnd = alignedStart; candidateEnd >= chunkLow; candidateEnd -= pptrBytes)
                        {
                            long shaderCountLong = (maxCandidateEnd - candidateEnd) / pptrBytes;
                            if (shaderCountLong > int.MaxValue) continue;
                            int shaderCount = (int)shaderCountLong;
                            int off = (int)(candidateEnd - chunkLow);
                            if (off < 0 || off + 4 > bytesRead) continue;

                            int storedCount = isBigEndian
                                ? BinaryPrimitives.ReadInt32BigEndian(chunkBuf.AsSpan(off, 4))
                                : BinaryPrimitives.ReadInt32LittleEndian(chunkBuf.AsSpan(off, 4));
                            if (storedCount != shaderCount)
                            {
                                continue;
                            }

                            reader.Position = candidateEnd + 4L;
                            bool validShaders = true;
                            for (int s = 0; s < shaderCount; s++)
                            {
                                int fileId = reader.ReadInt32();
                                long pathId = pptrBytes >= 12 ? reader.ReadInt64() : reader.ReadInt32();
                                if (fileId < 0 || (fileId == 0 && pathId == 0 && shaderCount > 1))
                                {
                                    validShaders = false;
                                    break;
                                }
                            }

                            if (validShaders)
                            {
                                endCandidates.Add(candidateEnd);
                            }
                        }

                        if (chunkLow <= minCandidateEnd)
                        {
                            break;
                        }
                        highestAllowed = chunkLow - 1L;
                        chunkHigh = chunkLow + 4L;
                    }
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(chunkBuf, clearArray: false);
                }
            }

            // Legacy pre-2018.4 (or empty tail): m_Heightmap ends directly at objectEnd.
            if (!endCandidates.Contains(objectEnd))
            {
                endCandidates.Add(objectEnd);
            }

            foreach (var heightmapEnd in endCandidates)
            {
                // Try modern (2019.3+) 20-byte footer first, then legacy 28/24-byte footer.
                if (is2019_3OrUp && TryRecoverWithFooter(reader, minOffset, heightmapEnd, modernLayout: true, hasThickness: false))
                {
                    return true;
                }

                if (!is2019_3OrUp && TryRecoverWithFooter(reader, minOffset, heightmapEnd, modernLayout: false, hasThickness: is5_0OrUp))
                {
                    return true;
                }

                // Cross-layout fallback if Unity version was overridden/ambiguous
                if (TryRecoverWithFooter(reader, minOffset, heightmapEnd, modernLayout: !is2019_3OrUp, hasThickness: is5_0OrUp))
                {
                    return true;
                }
            }

            return false;
        }

        private bool TryRecoverWithFooter(
            ObjectReader reader,
            long minOffset,
            long heightmapEnd,
            bool modernLayout,
            bool hasThickness)
        {
            int footerSize = modernLayout ? 20 : (hasThickness ? 28 : 24);
            long footerStart = heightmapEnd - footerSize;
            if (footerStart < minOffset + 16)
            {
                return false;
            }

            reader.Position = footerStart;
            int width;
            int height;
            float thickness = 1f;
            int levels;
            Vector3 scale;

            if (modernLayout)
            {
                int res = reader.ReadInt32();
                levels = reader.ReadInt32();
                scale = reader.ReadVector3();
                width = res;
                height = res;
            }
            else
            {
                width = reader.ReadInt32();
                height = reader.ReadInt32();
                if (hasThickness)
                {
                    thickness = reader.ReadSingle();
                }
                levels = reader.ReadInt32();
                scale = reader.ReadVector3();
            }

            if (!IsPlausibleResolution(width)
                || !IsPlausibleResolution(height)
                || levels < 0 || levels > 30
                || !float.IsFinite(thickness) || thickness < 0f
                || !IsPlausibleScale(scale))
            {
                return false;
            }

            long expectedCountLong = (long)width * height;
            long maxHeightsByBytes = (footerStart - minOffset) / 2L;
            if (expectedCountLong <= 0 || expectedCountLong > maxHeightsByBytes || expectedCountLong > Array.MaxLength)
            {
                return false;
            }

            int expectedCount = (int)expectedCountLong;
            long heightsAlignedBytes = ((expectedCountLong * 2L) + 3L) & ~3L;
            long maxHeightsPos = footerStart - 4L - heightsAlignedBytes;
            if (maxHeightsPos < minOffset)
            {
                return false;
            }

            // Scan backwards in buffered chunks aligned on 4-byte boundaries (zero per-entry stream seeks).
            const int ScanChunkBytes = 65_536;
            long scanEnd = maxHeightsPos - ((maxHeightsPos - reader.byteStart) & 3L);
            if (scanEnd < minOffset)
            {
                return false;
            }

            bool isBigEndian = reader.Endian == EndianType.BigEndian;
            byte[] chunkBuf = ArrayPool<byte>.Shared.Rent(ScanChunkBytes);
            try
            {
                long chunkHigh = scanEnd + 4L;
                while (chunkHigh > minOffset)
                {
                    long chunkLow = Math.Max(minOffset, chunkHigh - ScanChunkBytes);
                    int toRead = (int)(chunkHigh - chunkLow);
                    reader.Position = chunkLow;
                    int bytesRead = 0;
                    while (bytesRead < toRead)
                    {
                        int n = reader.BaseStream.Read(chunkBuf, bytesRead, toRead - bytesRead);
                        if (n <= 0) break;
                        bytesRead += n;
                    }
                    if (bytesRead < 4)
                    {
                        if (chunkLow <= minOffset) break;
                        chunkHigh = chunkLow + 4L;
                        continue;
                    }

                    long validHigh = chunkLow + bytesRead - 4L;
                    long alignedPos = validHigh - ((validHigh - reader.byteStart) & 3L);
                    for (long pos = alignedPos; pos >= chunkLow; pos -= 4L)
                    {
                        int off = (int)(pos - chunkLow);
                        if (off < 0 || off + 4 > bytesRead) continue;
                        int candidateCount = isBigEndian
                            ? BinaryPrimitives.ReadInt32BigEndian(chunkBuf.AsSpan(off, 4))
                            : BinaryPrimitives.ReadInt32LittleEndian(chunkBuf.AsSpan(off, 4));
                        if (candidateCount != expectedCount)
                        {
                            continue;
                        }

                        long afterHeights = pos + 4L + heightsAlignedBytes;
                        if (!VerifyBetweenHeightsAndFooter(reader, afterHeights, footerStart, modernLayout, out var holes))
                        {
                            continue;
                        }

                        reader.Position = pos + 4L;
                        var heights = new short[expectedCount];
                        for (int i = 0; i < expectedCount; i++)
                        {
                            heights[i] = reader.ReadInt16();
                        }

                        m_Heightmap.m_Heights = heights;
                        m_Heightmap.m_Holes = holes;
                        m_Heightmap.m_Width = width;
                        m_Heightmap.m_Height = height;
                        m_Heightmap.m_Resolution = Math.Max(width, height);
                        m_Heightmap.m_Thickness = thickness;
                        m_Heightmap.m_Levels = levels;
                        m_Heightmap.m_Scale = scale;
                        return true;
                    }

                    if (chunkLow <= minOffset)
                    {
                        break;
                    }
                    chunkHigh = chunkLow + 4L;
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(chunkBuf, clearArray: false);
            }

            return false;
        }

        private static bool VerifyBetweenHeightsAndFooter(
            ObjectReader reader,
            long afterHeights,
            long footerStart,
            bool modernLayout,
            out byte[] holes)
        {
            holes = Array.Empty<byte>();
            if (afterHeights > footerStart)
            {
                return false;
            }

            reader.Position = afterHeights;
            if (modernLayout)
            {
                if (reader.Position + 4 > footerStart) return false;
                int holesCount = reader.ReadInt32();
                long remainingForHoles = footerStart - reader.Position;
                if (holesCount < 0 || holesCount > remainingForHoles) return false;
                long holesAligned = ((long)holesCount + 3L) & ~3L;
                if (holesAligned > remainingForHoles) return false;
                byte[] candidateHoles = holesCount == 0 ? Array.Empty<byte>() : reader.ReadBytes(holesCount);
                reader.AlignStream();

                if (reader.Position + 4 > footerStart) return false;
                int holesLodCount = reader.ReadInt32();
                long remainingForHolesLod = footerStart - reader.Position;
                if (holesLodCount < 0 || holesLodCount > remainingForHolesLod) return false;
                long holesLodAligned = ((long)holesLodCount + 3L) & ~3L;
                if (holesLodAligned > remainingForHolesLod) return false;
                reader.Position += holesLodAligned;

                if (reader.Position + 4 > footerStart) return false;
                byte compFlag = reader.ReadByte();
                if (compFlag > 1) return false;
                reader.AlignStream();

                if (reader.Position == footerStart)
                {
                    holes = candidateHoles;
                    return true;
                }

                if (!VerifyTwoFloatVectorsExact(reader, footerStart))
                {
                    return false;
                }

                holes = candidateHoles;
                return true;
            }

            return VerifyTwoFloatVectorsExact(reader, footerStart);
        }

        private static bool VerifyTwoFloatVectorsExact(ObjectReader reader, long footerStart)
        {
            if (reader.Position + 4 > footerStart) return false;
            int count1 = reader.ReadInt32();
            long remaining1 = footerStart - reader.Position;
            if (count1 < 0 || (long)count1 * 4L + 4L > remaining1) return false;
            long bytes1 = (long)count1 * 4L;
            reader.Position += bytes1;

            int count2 = reader.ReadInt32();
            long remaining2 = footerStart - reader.Position;
            if (count2 < 0) return false;
            long bytes2 = (long)count2 * 4L;
            return bytes2 == remaining2;
        }

        private static bool IsPlausibleResolution(int value, long expectedSampleCount = -1)
        {
            if (value < 2)
            {
                return false;
            }

            if (expectedSampleCount >= 0 && (long)value * value != expectedSampleCount)
            {
                return false;
            }

            if (value <= 32)
            {
                return true;
            }

            int n = value - 1;
            return (n & (n - 1)) == 0;
        }

        private static bool IsPlausibleScale(Vector3 scale)
        {
            return float.IsFinite(scale.X) && scale.X > 0f
                && float.IsFinite(scale.Y) && scale.Y >= 0f
                && float.IsFinite(scale.Z) && scale.Z > 0f;
        }

        private void ReadDetailDatabaseBinary(ObjectReader reader, int pptrBytes)
        {
            bool is2020_2OrUp = IsVersionAtLeast(2020, 2);
            bool is2022_2OrUp = IsVersionAtLeast(2022, 2);
            bool is5_0OrUp = IsVersionAtLeast(5, 0);

            EnsureRemainingBytes(reader, 4);
            int patchCount = reader.ReadInt32();
            long minPatchBytes = is2020_2OrUp ? 8L : 32L;
            if (patchCount < 0 || (long)patchCount * minPatchBytes > RemainingObjectBytes(reader))
            {
                throw new OverflowException($"Invalid DetailDatabase.m_Patches count: {patchCount}.");
            }

            if (patchCount > 0)
            {
                m_DetailDatabase.m_Patches.Capacity = patchCount;
            }

            for (int i = 0; i < patchCount; i++)
            {
                if (!is2020_2OrUp)
                {
                    EnsureRemainingBytes(reader, 24);
                    reader.Position += 24;
                }

                EnsureRemainingBytes(reader, 4);
                int layerIdxCount = reader.ReadInt32();
                if (layerIdxCount < 0 || layerIdxCount > RemainingObjectBytes(reader))
                {
                    throw new OverflowException($"Invalid DetailPatch.layerIndices count: {layerIdxCount}.");
                }
                EnsureRemainingBytes(reader, layerIdxCount);
                byte[] layerIndices = layerIdxCount == 0 ? Array.Empty<byte>() : reader.ReadBytes(layerIdxCount);
                reader.AlignStream();

                EnsureRemainingBytes(reader, 4);
                int numObjCount = reader.ReadInt32();
                if (numObjCount < 0 || numObjCount > RemainingObjectBytes(reader))
                {
                    throw new OverflowException($"Invalid DetailPatch.numberOfObjects count: {numObjCount}.");
                }
                EnsureRemainingBytes(reader, numObjCount);
                byte[] numberOfObjects = numObjCount == 0 ? Array.Empty<byte>() : reader.ReadBytes(numObjCount);
                reader.AlignStream();

                m_DetailDatabase.m_Patches.Add(
                    layerIndices.Length == 0 && numberOfObjects.Length == 0
                        ? TerrainDetailPatch.Empty
                        : new TerrainDetailPatch { layerIndices = layerIndices, numberOfObjects = numberOfObjects });
            }

            EnsureRemainingBytes(reader, 4);
            int detailProtoCount = reader.ReadInt32();
            if (detailProtoCount < 0 || (long)detailProtoCount * (2L * pptrBytes) > RemainingObjectBytes(reader))
            {
                throw new OverflowException($"Invalid DetailDatabase.m_DetailPrototypes count: {detailProtoCount}.");
            }

            if (detailProtoCount > 0)
            {
                int matchedPayloadBytes = ResolveDetailPrototypePayloadBytes(
                    reader,
                    detailProtoCount,
                    pptrBytes,
                    is2020_2OrUp,
                    is2022_2OrUp,
                    is5_0OrUp,
                    out DetailPrototypeBinaryLayout layout);
                if (matchedPayloadBytes < 0)
                {
                    throw new InvalidDataException($"DetailDatabase contains {detailProtoCount} detail prototype(s) whose binary layout could not be matched without TypeTree.");
                }

                long stride = 2L * pptrBytes + matchedPayloadBytes;
                EnsureRemainingBytes(reader, (long)detailProtoCount * stride);
                for (int p = 0; p < detailProtoCount; p++)
                {
                    long protoEnd = reader.Position + stride;
                    var proto = ReadDetailPrototypeRecord(reader, layout, matchedPayloadBytes);
                    reader.Position = protoEnd;
                    m_DetailDatabase.m_DetailPrototypes.Add(proto);
                }
            }

            EnsureRemainingBytes(reader, 8);
            m_DetailDatabase.m_PatchCount = reader.ReadInt32();
            m_DetailDatabase.m_PatchSamples = reader.ReadInt32();

            if (!is2020_2OrUp)
            {
                EnsureRemainingBytes(reader, 4);
                int randRotCount = reader.ReadInt32();
                if (randRotCount < 0 || (long)randRotCount * 12L > RemainingObjectBytes(reader))
                {
                    throw new OverflowException($"Invalid DetailDatabase.m_RandomRotations count: {randRotCount}.");
                }
                EnsureRemainingBytes(reader, (long)randRotCount * 12L);
                reader.Position += (long)randRotCount * 12L;
            }

            EnsureRemainingBytes(reader, 28);
            m_DetailDatabase.WavingGrassTint = reader.ReadColor4();
            m_DetailDatabase.m_WavingGrassStrength = reader.ReadSingle();
            m_DetailDatabase.m_WavingGrassAmount = reader.ReadSingle();
            m_DetailDatabase.m_WavingGrassSpeed = reader.ReadSingle();

            if (is2022_2OrUp)
            {
                EnsureRemainingBytes(reader, 4);
                m_DetailDatabase.m_DetailScatterMode = reader.ReadInt32();
            }

            EnsureRemainingBytes(reader, 4);
            int treeInstCount = reader.ReadInt32();
            int treeInstSize = is5_0OrUp ? 36 : 32;
            if (treeInstCount < 0 || (long)treeInstCount * treeInstSize > RemainingObjectBytes(reader))
            {
                throw new OverflowException($"Invalid DetailDatabase.m_TreeInstances count: {treeInstCount}.");
            }
            EnsureRemainingBytes(reader, (long)treeInstCount * treeInstSize);
            if (treeInstCount > 0)
            {
                m_DetailDatabase.m_TreeInstances.Capacity = treeInstCount;
                for (int t = 0; t < treeInstCount; t++)
                {
                    var inst = new TerrainTreeInstance
                    {
                        position = reader.ReadVector3(),
                        widthScale = reader.ReadSingle(),
                        heightScale = reader.ReadSingle(),
                        rotation = is5_0OrUp ? reader.ReadSingle() : 0f,
                        color = reader.ReadUInt32(),
                        lightmapColor = reader.ReadUInt32(),
                        index = reader.ReadInt32()
                    };
                    m_DetailDatabase.m_TreeInstances.Add(inst);
                }
            }

            EnsureRemainingBytes(reader, 4);
            int treeProtoCount = reader.ReadInt32();
            int treeProtoSize = pptrBytes + 4 + (is2020_2OrUp ? 4 : 0);
            if (treeProtoCount < 0 || (long)treeProtoCount * treeProtoSize > RemainingObjectBytes(reader))
            {
                throw new OverflowException($"Invalid DetailDatabase.m_TreePrototypes count: {treeProtoCount}.");
            }
            EnsureRemainingBytes(reader, (long)treeProtoCount * treeProtoSize);
            for (int t = 0; t < treeProtoCount; t++)
            {
                var tp = new TerrainTreePrototype
                {
                    prefab = new PPtr<GameObject>(reader),
                    bendFactor = reader.ReadSingle(),
                    navMeshLod = is2020_2OrUp ? reader.ReadInt32() : 0
                };
                m_DetailDatabase.m_TreePrototypes.Add(tp);
            }

            EnsureRemainingBytes(reader, 4);
            int atlasCount = reader.ReadInt32();
            if (atlasCount < 0 || (long)atlasCount * pptrBytes > RemainingObjectBytes(reader))
            {
                throw new OverflowException($"Invalid DetailDatabase.m_PreloadTextureAtlasData count: {atlasCount}.");
            }
            EnsureRemainingBytes(reader, (long)atlasCount * pptrBytes);
            reader.Position += (long)atlasCount * pptrBytes;

            long shaderTripletBytes = 3L * pptrBytes;
            if (is2020_2OrUp && RemainingObjectBytes(reader) >= shaderTripletBytes + 4)
            {
                long beforeShaders = reader.Position;
                bool looksLikeThreeShaderPPtrs = true;
                for (int s = 0; s < 3; s++)
                {
                    int fileId = reader.ReadInt32();
                    _ = pptrBytes >= 12 ? reader.ReadInt64() : reader.ReadInt32();
                    if (fileId < 0)
                    {
                        looksLikeThreeShaderPPtrs = false;
                        break;
                    }
                }

                if (looksLikeThreeShaderPPtrs)
                {
                    int nextHeightsCount = reader.ReadInt32();
                    bool validAfterShaders = nextHeightsCount >= 4
                        && (long)nextHeightsCount * 2L <= RemainingObjectBytes(reader);
                    reader.Position = validAfterShaders ? beforeShaders + shaderTripletBytes : beforeShaders;
                }
                else
                {
                    reader.Position = beforeShaders;
                }
            }
        }

        private enum DetailPrototypeBinaryLayout
        {
            Classic,
            ClassicWithHolePadding,
            WithNoiseSeedAndInstancing,
            Modern2022
        }

        private int ResolveDetailPrototypePayloadBytes(
            ObjectReader reader,
            int detailProtoCount,
            int pptrBytes,
            bool is2020_2OrUp,
            bool is2022_2OrUp,
            bool is5_0OrUp,
            out DetailPrototypeBinaryLayout matchedLayout)
        {
            long startPos = reader.Position;
            matchedLayout = DetailPrototypeBinaryLayout.Modern2022;

            (int PayloadBytes, DetailPrototypeBinaryLayout Layout)[] candidates;
            if (IsVersionAtLeast(6000, 0))
            {
                candidates =
                [
                    (92, DetailPrototypeBinaryLayout.Modern2022),
                    (96, DetailPrototypeBinaryLayout.Modern2022),
                    (88, DetailPrototypeBinaryLayout.Modern2022),
                    (100, DetailPrototypeBinaryLayout.Modern2022),
                    (104, DetailPrototypeBinaryLayout.Modern2022),
                    (76, DetailPrototypeBinaryLayout.WithNoiseSeedAndInstancing),
                    (80, DetailPrototypeBinaryLayout.WithNoiseSeedAndInstancing),
                    (72, DetailPrototypeBinaryLayout.ClassicWithHolePadding),
                    (68, DetailPrototypeBinaryLayout.Classic)
                ];
            }
            else if (is2022_2OrUp)
            {
                candidates =
                [
                    (92, DetailPrototypeBinaryLayout.Modern2022),
                    (96, DetailPrototypeBinaryLayout.Modern2022),
                    (88, DetailPrototypeBinaryLayout.Modern2022),
                    (76, DetailPrototypeBinaryLayout.WithNoiseSeedAndInstancing),
                    (80, DetailPrototypeBinaryLayout.WithNoiseSeedAndInstancing)
                ];
            }
            else if (IsVersionAtLeast(2021, 2))
            {
                candidates =
                [
                    (76, DetailPrototypeBinaryLayout.WithNoiseSeedAndInstancing),
                    (80, DetailPrototypeBinaryLayout.WithNoiseSeedAndInstancing),
                    (72, DetailPrototypeBinaryLayout.ClassicWithHolePadding),
                    (92, DetailPrototypeBinaryLayout.Modern2022),
                    (68, DetailPrototypeBinaryLayout.Classic),
                    (84, DetailPrototypeBinaryLayout.WithNoiseSeedAndInstancing)
                ];
            }
            else if (IsVersionAtLeast(2019, 3))
            {
                candidates =
                [
                    (68, DetailPrototypeBinaryLayout.Classic),
                    (72, DetailPrototypeBinaryLayout.ClassicWithHolePadding),
                    (76, DetailPrototypeBinaryLayout.WithNoiseSeedAndInstancing),
                    (64, DetailPrototypeBinaryLayout.Classic)
                ];
            }
            else
            {
                candidates =
                [
                    (68, DetailPrototypeBinaryLayout.Classic),
                    (64, DetailPrototypeBinaryLayout.Classic),
                    (72, DetailPrototypeBinaryLayout.ClassicWithHolePadding),
                    (76, DetailPrototypeBinaryLayout.WithNoiseSeedAndInstancing)
                ];
            }

            try
            {
                for (int c = 0; c < candidates.Length; c++)
                {
                    var cand = candidates[c];
                    long stride = 2L * pptrBytes + cand.PayloadBytes;
                    long totalProtoBytes = (long)detailProtoCount * stride;
                    reader.Position = startPos;
                    if (totalProtoBytes + 48L > RemainingObjectBytes(reader))
                    {
                        continue;
                    }

                    reader.Position = startPos + totalProtoBytes;
                    if (ValidateDetailDatabaseTail(reader, pptrBytes, is2020_2OrUp, is2022_2OrUp, is5_0OrUp))
                    {
                        matchedLayout = cand.Layout;
                        return cand.PayloadBytes;
                    }
                }
                return -1;
            }
            finally
            {
                reader.Position = startPos;
            }
        }

        private bool ValidateDetailDatabaseTail(
            ObjectReader reader,
            int pptrBytes,
            bool is2020_2OrUp,
            bool is2022_2OrUp,
            bool is5_0OrUp)
        {
            if (RemainingObjectBytes(reader) < 8) return false;
            int patchCount = reader.ReadInt32();
            int patchSamples = reader.ReadInt32();
            if (patchCount < 0 || patchSamples < 0) return false;

            if (!is2020_2OrUp)
            {
                if (RemainingObjectBytes(reader) < 4) return false;
                int randRotCount = reader.ReadInt32();
                if (randRotCount < 0 || (long)randRotCount * 12L > RemainingObjectBytes(reader)) return false;
                reader.Position += (long)randRotCount * 12L;
            }

            if (RemainingObjectBytes(reader) < 28) return false;
            var tint = reader.ReadColor4();
            float strength = reader.ReadSingle();
            float amount = reader.ReadSingle();
            float speed = reader.ReadSingle();
            if (!float.IsFinite(tint.R) || !float.IsFinite(tint.G) || !float.IsFinite(tint.B) || !float.IsFinite(tint.A)
                || !float.IsFinite(strength) || !float.IsFinite(amount) || !float.IsFinite(speed))
            {
                return false;
            }

            if (is2022_2OrUp)
            {
                if (RemainingObjectBytes(reader) < 4) return false;
                int scatterMode = reader.ReadInt32();
                if (scatterMode < 0 || scatterMode > 1) return false;
            }

            int treeInstSize = is5_0OrUp ? 36 : 32;
            if (RemainingObjectBytes(reader) < 4) return false;
            int treeInstCount = reader.ReadInt32();
            if (treeInstCount < 0 || (long)treeInstCount * treeInstSize > RemainingObjectBytes(reader)) return false;
            reader.Position += (long)treeInstCount * treeInstSize;

            int treeProtoSize = pptrBytes + 4 + (is2020_2OrUp ? 4 : 0);
            if (RemainingObjectBytes(reader) < 4) return false;
            int treeProtoCount = reader.ReadInt32();
            if (treeProtoCount < 0 || (long)treeProtoCount * treeProtoSize > RemainingObjectBytes(reader)) return false;
            reader.Position += (long)treeProtoCount * treeProtoSize;

            if (RemainingObjectBytes(reader) < 4) return false;
            int atlasCount = reader.ReadInt32();
            if (atlasCount < 0 || (long)atlasCount * pptrBytes > RemainingObjectBytes(reader)) return false;
            reader.Position += (long)atlasCount * pptrBytes;

            if (is2020_2OrUp && RemainingObjectBytes(reader) >= 3L * pptrBytes + 4)
            {
                long beforeShaders = reader.Position;
                bool validShaders = true;
                for (int s = 0; s < 3; s++)
                {
                    int fid = reader.ReadInt32();
                    _ = pptrBytes >= 12 ? reader.ReadInt64() : reader.ReadInt32();
                    if (fid < 0) { validShaders = false; break; }
                }
                if (validShaders)
                {
                    int nextHeightsWithShaders = reader.ReadInt32();
                    if (nextHeightsWithShaders >= 4 && (long)nextHeightsWithShaders * 2L <= RemainingObjectBytes(reader))
                    {
                        return true;
                    }
                }
                reader.Position = beforeShaders;
            }

            if (RemainingObjectBytes(reader) < 4) return false;
            int nextHeights = reader.ReadInt32();
            return nextHeights > 0 && (long)nextHeights * 2L <= RemainingObjectBytes(reader);
        }

        private static float ReadNoiseSeedAsFloat(ObjectReader reader)
        {
            uint bits = reader.ReadUInt32();
            if (bits == 0) return 0f;
            if ((bits & 0x7F800000u) == 0u) return unchecked((int)bits);
            float f = BitConverter.UInt32BitsToSingle(bits);
            return float.IsFinite(f) ? f : unchecked((int)bits);
        }

        private static TerrainDetailPrototype ReadDetailPrototypeRecord(
            ObjectReader reader,
            DetailPrototypeBinaryLayout layout,
            int payloadBytes)
        {
            var proto = new TerrainDetailPrototype
            {
                prototype = new PPtr<GameObject>(reader),
                prototypeTexture = new PPtr<Texture2D>(reader),
                minWidth = reader.ReadSingle(),
                maxWidth = reader.ReadSingle(),
                minHeight = reader.ReadSingle(),
                maxHeight = reader.ReadSingle()
            };

            switch (layout)
            {
                case DetailPrototypeBinaryLayout.Modern2022:
                    proto.noiseSeed = ReadNoiseSeedAsFloat(reader);
                    proto.noiseSpread = reader.ReadSingle();
                    proto.holeEdgePadding = reader.ReadSingle();
                    proto.healthyColor = reader.ReadColor4();
                    proto.dryColor = reader.ReadColor4();
                    proto.lightmapFactor = reader.ReadSingle();
                    proto.renderMode = reader.ReadInt32();
                    proto.usePrototypeMesh = reader.ReadInt32();
                    proto.useInstancing = reader.ReadInt32();
                    if (payloadBytes >= 80) proto.useDensityScaling = reader.ReadInt32();
                    if (payloadBytes >= 84) proto.alignToGround = reader.ReadSingle();
                    if (payloadBytes >= 88) proto.positionJitter = reader.ReadSingle();
                    if (payloadBytes >= 92) proto.density = reader.ReadSingle();
                    break;

                case DetailPrototypeBinaryLayout.WithNoiseSeedAndInstancing:
                    proto.noiseSeed = ReadNoiseSeedAsFloat(reader);
                    proto.noiseSpread = reader.ReadSingle();
                    if (payloadBytes >= 80) proto.bendFactor = reader.ReadSingle();
                    proto.holeEdgePadding = reader.ReadSingle();
                    proto.healthyColor = reader.ReadColor4();
                    proto.dryColor = reader.ReadColor4();
                    proto.lightmapFactor = reader.ReadSingle();
                    proto.renderMode = reader.ReadInt32();
                    proto.usePrototypeMesh = reader.ReadInt32();
                    proto.useInstancing = reader.ReadInt32();
                    break;

                case DetailPrototypeBinaryLayout.ClassicWithHolePadding:
                    proto.noiseSpread = reader.ReadSingle();
                    proto.bendFactor = reader.ReadSingle();
                    proto.holeEdgePadding = reader.ReadSingle();
                    proto.healthyColor = reader.ReadColor4();
                    proto.dryColor = reader.ReadColor4();
                    proto.lightmapFactor = reader.ReadSingle();
                    proto.renderMode = reader.ReadInt32();
                    proto.usePrototypeMesh = reader.ReadInt32();
                    break;

                default:
                    proto.noiseSpread = reader.ReadSingle();
                    proto.bendFactor = reader.ReadSingle();
                    proto.healthyColor = reader.ReadColor4();
                    proto.dryColor = reader.ReadColor4();
                    if (payloadBytes >= 68)
                    {
                        proto.lightmapFactor = reader.ReadSingle();
                    }
                    proto.renderMode = reader.ReadInt32();
                    proto.usePrototypeMesh = reader.ReadInt32();
                    break;
            }

            return proto;
        }

        private bool TryReadFromTypeTreeStreaming(ObjectReader reader)
        {
            var typeTree = serializedType?.m_Type;
            if (typeTree?.m_Nodes == null || typeTree.m_Nodes.Count == 0)
            {
                return false;
            }

            var savedPosition = reader.Position;
            try
            {
                var nodes = typeTree.m_Nodes;
                var nextSibling = TypeTreeHelper.GetNextSiblingTable(nodes);
                reader.Reset();

                bool foundHeightmapOrSplat = false;
                for (int i = 1; i < nodes.Count; i++)
                {
                    switch (nodes[i].m_Name)
                    {
                        case "m_Name" when nodes[i].m_Type == "string":
                            if (TypeTreeHelper.TryReadString(nodes, nextSibling, reader, ref i, out var nameStr, depth: 0))
                            {
                                m_Name = nameStr;
                            }
                            break;
                        case "m_SplatDatabase":
                            ReadSplatDatabaseStreaming(nodes, nextSibling, reader, ref i);
                            foundHeightmapOrSplat = true;
                            break;
                        case "m_DetailDatabase":
                            ReadDetailDatabaseStreaming(nodes, nextSibling, reader, ref i);
                            break;
                        case "m_Heightmap":
                            ReadHeightmapStreaming(nodes, nextSibling, reader, ref i);
                            foundHeightmapOrSplat = true;
                            break;
                        default:
                            // Skips m_PreloadShaders, etc. in O(1) without boxing!
                            TypeTreeHelper.SkipNode(nodes, nextSibling, reader, ref i, depth: 0);
                            break;
                    }
                }

                return foundHeightmapOrSplat;
            }
            catch (Exception ex) when (ex is EndOfStreamException or OverflowException or InvalidDataException or ArgumentOutOfRangeException)
            {
                IsTruncated = true;
                Logger.Warning($"TerrainData (PathID {m_PathID}): TypeTree read failed ({ex.GetType().Name}: {ex.Message}).");
                return true;
            }
            catch
            {
                reader.Position = savedPosition;
                return false;
            }
        }

        private void ReadSplatDatabaseStreaming(List<TypeTreeNode> nodes, int[] nextSibling, ObjectReader reader, ref int index)
        {
            if (!TypeTreeHelper.IsClassNode(nodes, index))
            {
                TypeTreeHelper.SkipNode(nodes, nextSibling, reader, ref index, depth: 1);
                return;
            }

            bool align = (nodes[index].m_MetaFlag & 0x4000) != 0;
            int childStart = index + 1;
            int childEnd = nextSibling[index];
            index = childEnd - 1;

            for (int j = childStart; j < childEnd; j++)
            {
                switch (nodes[j].m_Name)
                {
                    case "m_TerrainLayers":
                        ReadPPtrVectorStreaming<TerrainLayer>(nodes, nextSibling, reader, ref j, m_SplatDatabase.m_TerrainLayers, depth: 2);
                        break;
                    case "m_AlphaTextures":
                        ReadPPtrVectorStreaming<Texture2D>(nodes, nextSibling, reader, ref j, m_SplatDatabase.m_AlphaTextures, depth: 2);
                        break;
                    case "m_Splats":
                        ReadSplatPrototypeVectorStreaming(nodes, nextSibling, reader, ref j);
                        break;
                    case "m_AlphamapResolution":
                        if (TypeTreeHelper.TryReadInt32(nodes, nextSibling, reader, ref j, out int alphaRes, depth: 2))
                            m_SplatDatabase.m_AlphamapResolution = alphaRes;
                        break;
                    case "m_BaseMapResolution":
                        if (TypeTreeHelper.TryReadInt32(nodes, nextSibling, reader, ref j, out int baseRes, depth: 2))
                            m_SplatDatabase.m_BaseMapResolution = baseRes;
                        break;
                    case "m_ColorSpace":
                        if (TypeTreeHelper.TryReadInt32(nodes, nextSibling, reader, ref j, out int colorSpace, depth: 2))
                            m_SplatDatabase.m_ColorSpace = colorSpace;
                        break;
                    case "m_MaterialRequiresMetallic" when nodes[j].m_Type == "bool":
                        EnsureRemainingBytes(reader, 1);
                        m_SplatDatabase.m_MaterialRequiresMetallic = reader.ReadBoolean();
                        if ((nodes[j].m_MetaFlag & 0x4000) != 0) reader.AlignStream();
                        j = nextSibling[j] - 1;
                        break;
                    case "m_MaterialRequiresSmoothness" when nodes[j].m_Type == "bool":
                        EnsureRemainingBytes(reader, 1);
                        m_SplatDatabase.m_MaterialRequiresSmoothness = reader.ReadBoolean();
                        if ((nodes[j].m_MetaFlag & 0x4000) != 0) reader.AlignStream();
                        j = nextSibling[j] - 1;
                        break;
                    default:
                        TypeTreeHelper.SkipNode(nodes, nextSibling, reader, ref j, depth: 2);
                        break;
                }
            }

            if (align) reader.AlignStream();
        }

        private void ReadSplatPrototypeVectorStreaming(List<TypeTreeNode> nodes, int[] nextSibling, ObjectReader reader, ref int index)
        {
            if (!TryBeginVector(nodes, nextSibling, reader, ref index, minElementBytes: 16, out int count, out int elemIndex, out bool align))
            {
                return;
            }

            for (int k = 0; k < count; k++)
            {
                int eIdx = elemIndex;
                var proto = ReadSplatPrototypeStreaming(nodes, nextSibling, reader, ref eIdx);
                m_SplatDatabase.m_Splats.Add(proto);
            }

            if (align) reader.AlignStream();
        }

        private TerrainSplatPrototype ReadSplatPrototypeStreaming(List<TypeTreeNode> nodes, int[] nextSibling, ObjectReader reader, ref int index)
        {
            var proto = new TerrainSplatPrototype();
            if (!TypeTreeHelper.IsClassNode(nodes, index))
            {
                TypeTreeHelper.SkipNode(nodes, nextSibling, reader, ref index, depth: 3);
                return proto;
            }

            bool align = (nodes[index].m_MetaFlag & 0x4000) != 0;
            int childStart = index + 1;
            int childEnd = nextSibling[index];
            index = childEnd - 1;

            for (int j = childStart; j < childEnd; j++)
            {
                switch (nodes[j].m_Name)
                {
                    case "texture":
                        proto.texture = ReadPPtrStreaming<Texture2D>(nodes, nextSibling, reader, ref j, depth: 4);
                        break;
                    case "normalMap":
                        proto.normalMap = ReadPPtrStreaming<Texture2D>(nodes, nextSibling, reader, ref j, depth: 4);
                        break;
                    case "tileSize":
                        proto.tileSize = ReadVector2Streaming(nodes, nextSibling, reader, ref j, depth: 4);
                        break;
                    case "tileOffset":
                        proto.tileOffset = ReadVector2Streaming(nodes, nextSibling, reader, ref j, depth: 4);
                        break;
                    case "specularMetallic":
                        proto.specularMetallic = ReadVector4Streaming(nodes, nextSibling, reader, ref j, depth: 4);
                        break;
                    case "smoothness":
                        if (TypeTreeHelper.TryReadSingle(nodes, nextSibling, reader, ref j, out float sm, depth: 4))
                            proto.smoothness = sm;
                        break;
                    default:
                        TypeTreeHelper.SkipNode(nodes, nextSibling, reader, ref j, depth: 4);
                        break;
                }
            }

            if (align) reader.AlignStream();
            return proto;
        }

        private void ReadDetailDatabaseStreaming(List<TypeTreeNode> nodes, int[] nextSibling, ObjectReader reader, ref int index)
        {
            if (!TypeTreeHelper.IsClassNode(nodes, index))
            {
                TypeTreeHelper.SkipNode(nodes, nextSibling, reader, ref index, depth: 1);
                return;
            }

            bool align = (nodes[index].m_MetaFlag & 0x4000) != 0;
            int childStart = index + 1;
            int childEnd = nextSibling[index];
            index = childEnd - 1;

            for (int j = childStart; j < childEnd; j++)
            {
                switch (nodes[j].m_Name)
                {
                    case "m_Patches":
                        ReadDetailPatchVectorStreaming(nodes, nextSibling, reader, ref j);
                        break;
                    case "m_DetailPrototypes":
                        ReadDetailPrototypeVectorStreaming(nodes, nextSibling, reader, ref j);
                        break;
                    case "m_PatchCount":
                        if (TypeTreeHelper.TryReadInt32(nodes, nextSibling, reader, ref j, out int patchCount, depth: 2))
                            m_DetailDatabase.m_PatchCount = patchCount;
                        break;
                    case "m_PatchSamples":
                        if (TypeTreeHelper.TryReadInt32(nodes, nextSibling, reader, ref j, out int patchSamples, depth: 2))
                            m_DetailDatabase.m_PatchSamples = patchSamples;
                        break;
                    case "WavingGrassTint":
                        m_DetailDatabase.WavingGrassTint = ReadColorStreaming(nodes, nextSibling, reader, ref j, depth: 2);
                        break;
                    case "m_WavingGrassStrength":
                        if (TypeTreeHelper.TryReadSingle(nodes, nextSibling, reader, ref j, out float wStr, depth: 2))
                            m_DetailDatabase.m_WavingGrassStrength = wStr;
                        break;
                    case "m_WavingGrassAmount":
                        if (TypeTreeHelper.TryReadSingle(nodes, nextSibling, reader, ref j, out float wAmt, depth: 2))
                            m_DetailDatabase.m_WavingGrassAmount = wAmt;
                        break;
                    case "m_WavingGrassSpeed":
                        if (TypeTreeHelper.TryReadSingle(nodes, nextSibling, reader, ref j, out float wSpd, depth: 2))
                            m_DetailDatabase.m_WavingGrassSpeed = wSpd;
                        break;
                    case "m_DetailScatterMode":
                        if (TypeTreeHelper.TryReadInt32(nodes, nextSibling, reader, ref j, out int scatterMode, depth: 2))
                            m_DetailDatabase.m_DetailScatterMode = scatterMode;
                        break;
                    case "m_TreeInstances":
                        ReadTreeInstanceVectorStreaming(nodes, nextSibling, reader, ref j);
                        break;
                    case "m_TreePrototypes":
                        ReadTreePrototypeVectorStreaming(nodes, nextSibling, reader, ref j);
                        break;
                    default:
                        TypeTreeHelper.SkipNode(nodes, nextSibling, reader, ref j, depth: 2);
                        break;
                }
            }

            if (align) reader.AlignStream();
        }

        private void ReadDetailPatchVectorStreaming(List<TypeTreeNode> nodes, int[] nextSibling, ObjectReader reader, ref int index)
        {
            if (!TryBeginVector(nodes, nextSibling, reader, ref index, minElementBytes: 8, out int count, out int elemIndex, out bool align))
            {
                return;
            }

            if (count > 0)
            {
                m_DetailDatabase.m_Patches.Capacity = count;
            }

            for (int k = 0; k < count; k++)
            {
                int eIdx = elemIndex;
                m_DetailDatabase.m_Patches.Add(ReadDetailPatchStreaming(nodes, nextSibling, reader, ref eIdx));
            }

            if (align) reader.AlignStream();
        }

        private static TerrainDetailPatch ReadDetailPatchStreaming(List<TypeTreeNode> nodes, int[] nextSibling, ObjectReader reader, ref int index)
        {
            if (!TypeTreeHelper.IsClassNode(nodes, index))
            {
                TypeTreeHelper.SkipNode(nodes, nextSibling, reader, ref index, depth: 3);
                return TerrainDetailPatch.Empty;
            }

            bool align = (nodes[index].m_MetaFlag & 0x4000) != 0;
            int childStart = index + 1;
            int childEnd = nextSibling[index];
            index = childEnd - 1;

            byte[] layerIndices = Array.Empty<byte>();
            byte[] numberOfObjects = Array.Empty<byte>();

            for (int j = childStart; j < childEnd; j++)
            {
                switch (nodes[j].m_Name)
                {
                    case "layerIndices":
                        layerIndices = ReadByteVectorStreaming(nodes, nextSibling, reader, ref j);
                        break;
                    case "numberOfObjects":
                    case "coverage":
                        numberOfObjects = ReadByteVectorStreaming(nodes, nextSibling, reader, ref j);
                        break;
                    default:
                        TypeTreeHelper.SkipNode(nodes, nextSibling, reader, ref j, depth: 4);
                        break;
                }
            }

            if (align) reader.AlignStream();
            return layerIndices.Length == 0 && numberOfObjects.Length == 0
                ? TerrainDetailPatch.Empty
                : new TerrainDetailPatch { layerIndices = layerIndices, numberOfObjects = numberOfObjects };
        }

        private void ReadDetailPrototypeVectorStreaming(List<TypeTreeNode> nodes, int[] nextSibling, ObjectReader reader, ref int index)
        {
            if (!TryBeginVector(nodes, nextSibling, reader, ref index, minElementBytes: 16, out int count, out int elemIndex, out bool align))
            {
                return;
            }

            for (int k = 0; k < count; k++)
            {
                int eIdx = elemIndex;
                m_DetailDatabase.m_DetailPrototypes.Add(ReadDetailPrototypeStreaming(nodes, nextSibling, reader, ref eIdx));
            }

            if (align) reader.AlignStream();
        }

        private TerrainDetailPrototype ReadDetailPrototypeStreaming(List<TypeTreeNode> nodes, int[] nextSibling, ObjectReader reader, ref int index)
        {
            var proto = new TerrainDetailPrototype();
            if (!TypeTreeHelper.IsClassNode(nodes, index))
            {
                TypeTreeHelper.SkipNode(nodes, nextSibling, reader, ref index, depth: 3);
                return proto;
            }

            bool align = (nodes[index].m_MetaFlag & 0x4000) != 0;
            int childStart = index + 1;
            int childEnd = nextSibling[index];
            index = childEnd - 1;

            for (int j = childStart; j < childEnd; j++)
            {
                switch (nodes[j].m_Name)
                {
                    case "prototype":
                        proto.prototype = ReadPPtrStreaming<GameObject>(nodes, nextSibling, reader, ref j, depth: 4);
                        break;
                    case "prototypeTexture":
                        proto.prototypeTexture = ReadPPtrStreaming<Texture2D>(nodes, nextSibling, reader, ref j, depth: 4);
                        break;
                    case "minWidth":
                        if (TypeTreeHelper.TryReadSingle(nodes, nextSibling, reader, ref j, out float minW, depth: 4)) proto.minWidth = minW;
                        break;
                    case "maxWidth":
                        if (TypeTreeHelper.TryReadSingle(nodes, nextSibling, reader, ref j, out float maxW, depth: 4)) proto.maxWidth = maxW;
                        break;
                    case "minHeight":
                        if (TypeTreeHelper.TryReadSingle(nodes, nextSibling, reader, ref j, out float minH, depth: 4)) proto.minHeight = minH;
                        break;
                    case "maxHeight":
                        if (TypeTreeHelper.TryReadSingle(nodes, nextSibling, reader, ref j, out float maxH, depth: 4)) proto.maxHeight = maxH;
                        break;
                    case "noiseSeed":
                        if (TypeTreeHelper.TryReadSingle(nodes, nextSibling, reader, ref j, out float nSeed, depth: 4)) proto.noiseSeed = nSeed;
                        break;
                    case "noiseSpread":
                        if (TypeTreeHelper.TryReadSingle(nodes, nextSibling, reader, ref j, out float nSpread, depth: 4)) proto.noiseSpread = nSpread;
                        break;
                    case "holeEdgePadding":
                    case "holeTestRadius":
                        if (TypeTreeHelper.TryReadSingle(nodes, nextSibling, reader, ref j, out float holePad, depth: 4)) proto.holeEdgePadding = holePad;
                        break;
                    case "bendFactor":
                        if (TypeTreeHelper.TryReadSingle(nodes, nextSibling, reader, ref j, out float bend, depth: 4)) proto.bendFactor = bend;
                        break;
                    case "healthyColor":
                        proto.healthyColor = ReadColorStreaming(nodes, nextSibling, reader, ref j, depth: 4);
                        break;
                    case "dryColor":
                        proto.dryColor = ReadColorStreaming(nodes, nextSibling, reader, ref j, depth: 4);
                        break;
                    case "lightmapFactor":
                        if (TypeTreeHelper.TryReadSingle(nodes, nextSibling, reader, ref j, out float lmf, depth: 4)) proto.lightmapFactor = lmf;
                        break;
                    case "renderMode":
                        if (TypeTreeHelper.TryReadInt32(nodes, nextSibling, reader, ref j, out int rm, depth: 4)) proto.renderMode = rm;
                        break;
                    case "usePrototypeMesh":
                        if (TypeTreeHelper.TryReadInt32(nodes, nextSibling, reader, ref j, out int upm, depth: 4)) proto.usePrototypeMesh = upm;
                        break;
                    case "useInstancing":
                        if (TypeTreeHelper.TryReadInt32(nodes, nextSibling, reader, ref j, out int ui, depth: 4)) proto.useInstancing = ui;
                        break;
                    case "useDensityScaling":
                        if (TypeTreeHelper.TryReadInt32(nodes, nextSibling, reader, ref j, out int uds, depth: 4)) proto.useDensityScaling = uds;
                        break;
                    case "alignToGround":
                        if (TypeTreeHelper.TryReadSingle(nodes, nextSibling, reader, ref j, out float atg, depth: 4)) proto.alignToGround = atg;
                        break;
                    case "positionJitter":
                        if (TypeTreeHelper.TryReadSingle(nodes, nextSibling, reader, ref j, out float pj, depth: 4)) proto.positionJitter = pj;
                        break;
                    case "density":
                        if (TypeTreeHelper.TryReadSingle(nodes, nextSibling, reader, ref j, out float den, depth: 4)) proto.density = den;
                        break;
                    default:
                        TypeTreeHelper.SkipNode(nodes, nextSibling, reader, ref j, depth: 4);
                        break;
                }
            }

            if (align) reader.AlignStream();
            return proto;
        }

        private void ReadTreePrototypeVectorStreaming(List<TypeTreeNode> nodes, int[] nextSibling, ObjectReader reader, ref int index)
        {
            if (!TryBeginVector(nodes, nextSibling, reader, ref index, minElementBytes: 12, out int count, out int elemIndex, out bool align))
            {
                return;
            }

            for (int k = 0; k < count; k++)
            {
                int eIdx = elemIndex;
                m_DetailDatabase.m_TreePrototypes.Add(ReadTreePrototypeStreaming(nodes, nextSibling, reader, ref eIdx));
            }

            if (align) reader.AlignStream();
        }

        private TerrainTreePrototype ReadTreePrototypeStreaming(List<TypeTreeNode> nodes, int[] nextSibling, ObjectReader reader, ref int index)
        {
            var tp = new TerrainTreePrototype();
            if (!TypeTreeHelper.IsClassNode(nodes, index))
            {
                TypeTreeHelper.SkipNode(nodes, nextSibling, reader, ref index, depth: 3);
                return tp;
            }

            bool align = (nodes[index].m_MetaFlag & 0x4000) != 0;
            int childStart = index + 1;
            int childEnd = nextSibling[index];
            index = childEnd - 1;

            for (int j = childStart; j < childEnd; j++)
            {
                switch (nodes[j].m_Name)
                {
                    case "prefab":
                        tp.prefab = ReadPPtrStreaming<GameObject>(nodes, nextSibling, reader, ref j, depth: 4);
                        break;
                    case "bendFactor":
                        if (TypeTreeHelper.TryReadSingle(nodes, nextSibling, reader, ref j, out float bend, depth: 4)) tp.bendFactor = bend;
                        break;
                    case "navMeshLod":
                        if (TypeTreeHelper.TryReadInt32(nodes, nextSibling, reader, ref j, out int lod, depth: 4)) tp.navMeshLod = lod;
                        break;
                    default:
                        TypeTreeHelper.SkipNode(nodes, nextSibling, reader, ref j, depth: 4);
                        break;
                }
            }

            if (align) reader.AlignStream();
            return tp;
        }

        private void ReadTreeInstanceVectorStreaming(List<TypeTreeNode> nodes, int[] nextSibling, ObjectReader reader, ref int index)
        {
            if (!TryBeginVector(nodes, nextSibling, reader, ref index, minElementBytes: 32, out int count, out int elemIndex, out bool align))
            {
                return;
            }

            if (count > 0)
            {
                m_DetailDatabase.m_TreeInstances.Capacity = count;
            }

            for (int k = 0; k < count; k++)
            {
                int eIdx = elemIndex;
                m_DetailDatabase.m_TreeInstances.Add(ReadTreeInstanceStreaming(nodes, nextSibling, reader, ref eIdx));
            }

            if (align) reader.AlignStream();
        }

        private static TerrainTreeInstance ReadTreeInstanceStreaming(List<TypeTreeNode> nodes, int[] nextSibling, ObjectReader reader, ref int index)
        {
            var inst = new TerrainTreeInstance
            {
                widthScale = 1f,
                heightScale = 1f,
                color = 0xFFFFFFFFu,
                lightmapColor = 0xFFFFFFFFu
            };
            if (!TypeTreeHelper.IsClassNode(nodes, index))
            {
                TypeTreeHelper.SkipNode(nodes, nextSibling, reader, ref index, depth: 3);
                return inst;
            }

            bool align = (nodes[index].m_MetaFlag & 0x4000) != 0;
            int childStart = index + 1;
            int childEnd = nextSibling[index];
            index = childEnd - 1;

            for (int j = childStart; j < childEnd; j++)
            {
                switch (nodes[j].m_Name)
                {
                    case "position":
                        inst.position = ReadVector3Streaming(nodes, nextSibling, reader, ref j, depth: 4);
                        break;
                    case "widthScale":
                        if (TypeTreeHelper.TryReadSingle(nodes, nextSibling, reader, ref j, out float ws, depth: 4)) inst.widthScale = ws;
                        break;
                    case "heightScale":
                        if (TypeTreeHelper.TryReadSingle(nodes, nextSibling, reader, ref j, out float hs, depth: 4)) inst.heightScale = hs;
                        break;
                    case "rotation":
                        if (TypeTreeHelper.TryReadSingle(nodes, nextSibling, reader, ref j, out float rot, depth: 4)) inst.rotation = rot;
                        break;
                    case "color":
                        inst.color = ReadColor32Streaming(nodes, nextSibling, reader, ref j, depth: 4);
                        break;
                    case "lightmapColor":
                        inst.lightmapColor = ReadColor32Streaming(nodes, nextSibling, reader, ref j, depth: 4);
                        break;
                    case "index":
                        if (TypeTreeHelper.TryReadInt32(nodes, nextSibling, reader, ref j, out int idx, depth: 4)) inst.index = idx;
                        break;
                    default:
                        TypeTreeHelper.SkipNode(nodes, nextSibling, reader, ref j, depth: 4);
                        break;
                }
            }

            if (align) reader.AlignStream();
            return inst;
        }

        private static Color ReadColorStreaming(List<TypeTreeNode> nodes, int[] nextSibling, ObjectReader reader, ref int index, int depth)
        {
            if (!TypeTreeHelper.IsClassNode(nodes, index))
            {
                TypeTreeHelper.SkipNode(nodes, nextSibling, reader, ref index, depth + 1);
                return default;
            }

            bool align = (nodes[index].m_MetaFlag & 0x4000) != 0;
            int childStart = index + 1;
            int childEnd = nextSibling[index];
            index = childEnd - 1;

            float r = 0f, g = 0f, b = 0f, a = 1f;
            for (int j = childStart; j < childEnd; j++)
            {
                switch (nodes[j].m_Name)
                {
                    case "r":
                        TypeTreeHelper.TryReadSingle(nodes, nextSibling, reader, ref j, out r, depth + 1);
                        break;
                    case "g":
                        TypeTreeHelper.TryReadSingle(nodes, nextSibling, reader, ref j, out g, depth + 1);
                        break;
                    case "b":
                        TypeTreeHelper.TryReadSingle(nodes, nextSibling, reader, ref j, out b, depth + 1);
                        break;
                    case "a":
                        TypeTreeHelper.TryReadSingle(nodes, nextSibling, reader, ref j, out a, depth + 1);
                        break;
                    default:
                        TypeTreeHelper.SkipNode(nodes, nextSibling, reader, ref j, depth + 1);
                        break;
                }
            }

            if (align) reader.AlignStream();
            return new Color(r, g, b, a);
        }

        private static uint ReadColor32Streaming(List<TypeTreeNode> nodes, int[] nextSibling, ObjectReader reader, ref int index, int depth)
        {
            if (!TypeTreeHelper.IsClassNode(nodes, index))
            {
                return TryReadColor32RgbaNode(nodes, nextSibling, reader, ref index, out uint directRgba, depth + 1)
                    ? directRgba
                    : 0xFFFFFFFFu;
            }

            bool align = (nodes[index].m_MetaFlag & 0x4000) != 0;
            int childStart = index + 1;
            int childEnd = nextSibling[index];
            index = childEnd - 1;

            uint rgba = 0xFFFFFFFFu;
            for (int j = childStart; j < childEnd; j++)
            {
                if (nodes[j].m_Name == "rgba")
                {
                    if (TryReadColor32RgbaNode(nodes, nextSibling, reader, ref j, out uint parsedRgba, depth + 1))
                    {
                        rgba = parsedRgba;
                    }
                }
                else
                {
                    TypeTreeHelper.SkipNode(nodes, nextSibling, reader, ref j, depth + 1);
                }
            }

            if (align) reader.AlignStream();
            return rgba;
        }

        private static bool TryReadColor32RgbaNode(List<TypeTreeNode> nodes, int[] nextSibling, ObjectReader reader, ref int index, out uint rgba, int depth)
        {
            string nodeType = nodes[index].m_Type;
            if (nodeType is "UInt32" or "unsigned int" or "UInt16" or "unsigned short" or "UInt8" or "UInt64" or "unsigned long long" or "FileSize" or "Type*")
            {
                return TypeTreeHelper.TryReadUInt32(nodes, nextSibling, reader, ref index, out rgba, depth);
            }

            if (TypeTreeHelper.TryReadInt32(nodes, nextSibling, reader, ref index, out int rawVal, depth))
            {
                rgba = unchecked((uint)rawVal);
                return true;
            }

            rgba = 0xFFFFFFFFu;
            return false;
        }

        private void ReadHeightmapStreaming(List<TypeTreeNode> nodes, int[] nextSibling, ObjectReader reader, ref int index)
        {
            if (!TypeTreeHelper.IsClassNode(nodes, index))
            {
                TypeTreeHelper.SkipNode(nodes, nextSibling, reader, ref index, depth: 1);
                return;
            }

            bool align = (nodes[index].m_MetaFlag & 0x4000) != 0;
            int childStart = index + 1;
            int childEnd = nextSibling[index];
            index = childEnd - 1;

            for (int j = childStart; j < childEnd; j++)
            {
                switch (nodes[j].m_Name)
                {
                    case "m_Heights":
                        m_Heightmap.m_Heights = ReadInt16VectorStreaming(nodes, nextSibling, reader, ref j);
                        break;
                    case "m_Holes":
                        m_Heightmap.m_Holes = ReadByteVectorStreaming(nodes, nextSibling, reader, ref j);
                        break;
                    case "m_EnableHolesTextureCompression" when nodes[j].m_Type == "bool":
                        EnsureRemainingBytes(reader, 1);
                        m_Heightmap.m_EnableHolesTextureCompression = reader.ReadBoolean();
                        if ((nodes[j].m_MetaFlag & 0x4000) != 0) reader.AlignStream();
                        j = nextSibling[j] - 1;
                        break;
                    case "m_Resolution":
                        if (TypeTreeHelper.TryReadInt32(nodes, nextSibling, reader, ref j, out int res, depth: 2))
                            m_Heightmap.m_Resolution = res;
                        break;
                    case "m_Width":
                        if (TypeTreeHelper.TryReadInt32(nodes, nextSibling, reader, ref j, out int w, depth: 2))
                            m_Heightmap.m_Width = w;
                        break;
                    case "m_Height":
                        if (TypeTreeHelper.TryReadInt32(nodes, nextSibling, reader, ref j, out int h, depth: 2))
                            m_Heightmap.m_Height = h;
                        break;
                    case "m_Thickness":
                        if (TypeTreeHelper.TryReadSingle(nodes, nextSibling, reader, ref j, out float thickness, depth: 2))
                            m_Heightmap.m_Thickness = thickness;
                        break;
                    case "m_Levels":
                        if (TypeTreeHelper.TryReadInt32(nodes, nextSibling, reader, ref j, out int levels, depth: 2))
                            m_Heightmap.m_Levels = levels;
                        break;
                    case "m_Scale":
                        m_Heightmap.m_Scale = ReadVector3Streaming(nodes, nextSibling, reader, ref j, depth: 2);
                        break;
                    default:
                        TypeTreeHelper.SkipNode(nodes, nextSibling, reader, ref j, depth: 2);
                        break;
                }
            }

            if (align) reader.AlignStream();
        }

        private static bool TryBeginVector(
            List<TypeTreeNode> nodes,
            int[] nextSibling,
            ObjectReader reader,
            ref int index,
            long minElementBytes,
            out int count,
            out int elemIndex,
            out bool align)
        {
            int vecEnd = nextSibling[index];
            align = (nodes[index].m_MetaFlag & 0x4000) != 0;

            int arrayIdx = index + 1;
            if (arrayIdx >= vecEnd || nodes[arrayIdx].m_Type != "Array")
            {
                TypeTreeHelper.SkipNode(nodes, nextSibling, reader, ref index, depth: 2);
                count = 0;
                elemIndex = -1;
                return false;
            }

            if ((nodes[arrayIdx].m_MetaFlag & 0x4000) != 0)
            {
                align = true;
            }

            int sizeIdx = arrayIdx + 1;
            elemIndex = sizeIdx < vecEnd ? nextSibling[sizeIdx] : vecEnd;
            index = vecEnd - 1;

            EnsureRemainingBytes(reader, 4);
            count = reader.ReadInt32();
            if (count < 0 || (minElementBytes > 0 && (long)count * minElementBytes > RemainingObjectBytes(reader)))
            {
                throw new OverflowException($"Invalid TerrainData vector length: {count}.");
            }

            if (count > 0 && elemIndex >= vecEnd)
            {
                throw new InvalidDataException("Invalid TerrainData vector TypeTree layout.");
            }

            return true;
        }

        private static short[] ReadInt16VectorStreaming(List<TypeTreeNode> nodes, int[] nextSibling, ObjectReader reader, ref int index)
        {
            if (!TryBeginVector(nodes, nextSibling, reader, ref index, minElementBytes: 2, out int count, out int elemIndex, out bool align))
            {
                return Array.Empty<short>();
            }

            var elemType = elemIndex < nodes.Count ? nodes[elemIndex].m_Type : "SInt16";
            bool is2Byte = elemType is "SInt16" or "short" or "UInt16" or "unsigned short";
            bool elemAlign = elemIndex < nodes.Count && (nodes[elemIndex].m_MetaFlag & 0x4000) != 0;

            var result = count == 0 ? Array.Empty<short>() : new short[count];
            if (is2Byte && !elemAlign)
            {
                EnsureRemainingBytes(reader, (long)count * 2L);
                for (int i = 0; i < count; i++)
                {
                    result[i] = reader.ReadInt16();
                }
            }
            else
            {
                for (int i = 0; i < count; i++)
                {
                    int tmp = elemIndex;
                    if (TypeTreeHelper.TryReadInt32(nodes, nextSibling, reader, ref tmp, out int v, depth: 3))
                    {
                        result[i] = (short)Math.Clamp(v, short.MinValue, short.MaxValue);
                    }
                    else
                    {
                        TypeTreeHelper.SkipNode(nodes, nextSibling, reader, ref tmp, depth: 3);
                    }
                }
            }

            if (align) reader.AlignStream();
            return result;
        }

        private static byte[] ReadByteVectorStreaming(List<TypeTreeNode> nodes, int[] nextSibling, ObjectReader reader, ref int index)
        {
            if (!TryBeginVector(nodes, nextSibling, reader, ref index, minElementBytes: 1, out int count, out int elemIndex, out bool align))
            {
                return Array.Empty<byte>();
            }

            var elemType = elemIndex < nodes.Count ? nodes[elemIndex].m_Type : "UInt8";
            bool is1Byte = elemType is "UInt8" or "SInt8" or "char" or "bool";
            bool elemAlign = elemIndex < nodes.Count && (nodes[elemIndex].m_MetaFlag & 0x4000) != 0;

            byte[] result;
            if (is1Byte && !elemAlign)
            {
                EnsureRemainingBytes(reader, count);
                result = count == 0 ? Array.Empty<byte>() : reader.ReadBytes(count);
            }
            else
            {
                result = count == 0 ? Array.Empty<byte>() : new byte[count];
                for (int i = 0; i < count; i++)
                {
                    int tmp = elemIndex;
                    if (TypeTreeHelper.TryReadInt32(nodes, nextSibling, reader, ref tmp, out int v, depth: 3))
                    {
                        result[i] = (byte)Math.Clamp(v, 0, 255);
                    }
                    else
                    {
                        TypeTreeHelper.SkipNode(nodes, nextSibling, reader, ref tmp, depth: 3);
                    }
                }
            }

            if (align) reader.AlignStream();
            return result;
        }

        private void ReadPPtrVectorStreaming<T>(
            List<TypeTreeNode> nodes,
            int[] nextSibling,
            ObjectReader reader,
            ref int index,
            List<PPtr<T>> destination,
            int depth) where T : Object
        {
            long minPptrBytes = reader.m_Version < SerializedFileFormatVersion.Unknown_14 ? 8L : 12L;
            if (!TryBeginVector(nodes, nextSibling, reader, ref index, minPptrBytes, out int count, out int elemIndex, out bool align))
            {
                return;
            }

            for (int k = 0; k < count; k++)
            {
                int eIdx = elemIndex;
                destination.Add(ReadPPtrStreaming<T>(nodes, nextSibling, reader, ref eIdx, depth + 1));
            }

            if (align) reader.AlignStream();
        }

        private PPtr<T> ReadPPtrStreaming<T>(List<TypeTreeNode> nodes, int[] nextSibling, ObjectReader reader, ref int index, int depth) where T : Object
        {
            if (!TypeTreeHelper.IsClassNode(nodes, index))
            {
                TypeTreeHelper.SkipNode(nodes, nextSibling, reader, ref index, depth + 1);
                return new PPtr<T>(0, 0, assetsFile);
            }

            bool align = (nodes[index].m_MetaFlag & 0x4000) != 0;
            int childStart = index + 1;
            int childEnd = nextSibling[index];
            index = childEnd - 1;

            int fileId = 0;
            long pathId = 0;
            for (int j = childStart; j < childEnd; j++)
            {
                switch (nodes[j].m_Name)
                {
                    case "m_FileID":
                        if (!TypeTreeHelper.TryReadInt32(nodes, nextSibling, reader, ref j, out fileId, depth + 1))
                            throw new InvalidDataException("Invalid TerrainData PPtr.m_FileID node.");
                        break;
                    case "m_PathID":
                        if (!TypeTreeHelper.TryReadInt64(nodes, nextSibling, reader, ref j, out pathId, depth + 1))
                            throw new InvalidDataException("Invalid TerrainData PPtr.m_PathID node.");
                        break;
                    default:
                        TypeTreeHelper.SkipNode(nodes, nextSibling, reader, ref j, depth + 1);
                        break;
                }
            }

            if (align) reader.AlignStream();
            return new PPtr<T>(fileId, pathId, assetsFile);
        }

        private static Vector2 ReadVector2Streaming(List<TypeTreeNode> nodes, int[] nextSibling, ObjectReader reader, ref int index, int depth)
        {
            if (!TypeTreeHelper.IsClassNode(nodes, index))
            {
                TypeTreeHelper.SkipNode(nodes, nextSibling, reader, ref index, depth + 1);
                return Vector2.Zero;
            }

            bool align = (nodes[index].m_MetaFlag & 0x4000) != 0;
            int childStart = index + 1;
            int childEnd = nextSibling[index];
            index = childEnd - 1;

            float x = 0f, y = 0f;
            for (int j = childStart; j < childEnd; j++)
            {
                switch (nodes[j].m_Name)
                {
                    case "x":
                        TypeTreeHelper.TryReadSingle(nodes, nextSibling, reader, ref j, out x, depth + 1);
                        break;
                    case "y":
                        TypeTreeHelper.TryReadSingle(nodes, nextSibling, reader, ref j, out y, depth + 1);
                        break;
                    default:
                        TypeTreeHelper.SkipNode(nodes, nextSibling, reader, ref j, depth + 1);
                        break;
                }
            }

            if (align) reader.AlignStream();
            return new Vector2(x, y);
        }

        private static Vector3 ReadVector3Streaming(List<TypeTreeNode> nodes, int[] nextSibling, ObjectReader reader, ref int index, int depth)
        {
            if (!TypeTreeHelper.IsClassNode(nodes, index))
            {
                TypeTreeHelper.SkipNode(nodes, nextSibling, reader, ref index, depth + 1);
                return Vector3.Zero;
            }

            bool align = (nodes[index].m_MetaFlag & 0x4000) != 0;
            int childStart = index + 1;
            int childEnd = nextSibling[index];
            index = childEnd - 1;

            float x = 0f, y = 0f, z = 0f;
            for (int j = childStart; j < childEnd; j++)
            {
                switch (nodes[j].m_Name)
                {
                    case "x":
                        TypeTreeHelper.TryReadSingle(nodes, nextSibling, reader, ref j, out x, depth + 1);
                        break;
                    case "y":
                        TypeTreeHelper.TryReadSingle(nodes, nextSibling, reader, ref j, out y, depth + 1);
                        break;
                    case "z":
                        TypeTreeHelper.TryReadSingle(nodes, nextSibling, reader, ref j, out z, depth + 1);
                        break;
                    default:
                        TypeTreeHelper.SkipNode(nodes, nextSibling, reader, ref j, depth + 1);
                        break;
                }
            }

            if (align) reader.AlignStream();
            return new Vector3(x, y, z);
        }

        private static Vector4 ReadVector4Streaming(List<TypeTreeNode> nodes, int[] nextSibling, ObjectReader reader, ref int index, int depth)
        {
            if (!TypeTreeHelper.IsClassNode(nodes, index))
            {
                TypeTreeHelper.SkipNode(nodes, nextSibling, reader, ref index, depth + 1);
                return Vector4.Zero;
            }

            bool align = (nodes[index].m_MetaFlag & 0x4000) != 0;
            int childStart = index + 1;
            int childEnd = nextSibling[index];
            index = childEnd - 1;

            float x = 0f, y = 0f, z = 0f, w = 0f;
            for (int j = childStart; j < childEnd; j++)
            {
                switch (nodes[j].m_Name)
                {
                    case "x":
                        TypeTreeHelper.TryReadSingle(nodes, nextSibling, reader, ref j, out x, depth + 1);
                        break;
                    case "y":
                        TypeTreeHelper.TryReadSingle(nodes, nextSibling, reader, ref j, out y, depth + 1);
                        break;
                    case "z":
                        TypeTreeHelper.TryReadSingle(nodes, nextSibling, reader, ref j, out z, depth + 1);
                        break;
                    case "w":
                        TypeTreeHelper.TryReadSingle(nodes, nextSibling, reader, ref j, out w, depth + 1);
                        break;
                    default:
                        TypeTreeHelper.SkipNode(nodes, nextSibling, reader, ref j, depth + 1);
                        break;
                }
            }

            if (align) reader.AlignStream();
            return new Vector4(x, y, z, w);
        }

        private static ObjectReader PrepareSafeNamedObjectReader(ObjectReader reader, out bool truncated)
        {
            truncated = false;
            var savedPos = reader.Position;
            try
            {
                reader.Reset();
                long minHeader = reader.platform == BuildTarget.NoTarget ? 8 : 4;
                if (RemainingObjectBytes(reader) < minHeader)
                {
                    truncated = true;
                    return TypeTreeHelper.CreateSyntheticZeroObjectReader(reader, 64);
                }

                if (reader.platform == BuildTarget.NoTarget)
                {
                    reader.Position += 4;
                }

                int strLen = reader.ReadInt32();
                if (strLen < 0 || strLen > RemainingObjectBytes(reader))
                {
                    truncated = true;
                    reader.Position = savedPos;
                    return TypeTreeHelper.CreateSyntheticZeroObjectReader(reader, 64);
                }

                reader.Reset();
                return reader;
            }
            catch
            {
                truncated = true;
                reader.Position = savedPos;
                return TypeTreeHelper.CreateSyntheticZeroObjectReader(reader, 64);
            }
        }

        private bool IsVersionAtLeast(int major, int minor, int patch = 0)
        {
            if (version == null || version.Length == 0)
            {
                return false;
            }

            if (version[0] != major)
            {
                return version[0] > major;
            }

            int vMinor = version.Length > 1 ? version[1] : 0;
            if (vMinor != minor)
            {
                return vMinor > minor;
            }

            int vPatch = version.Length > 2 ? version[2] : 0;
            return vPatch >= patch;
        }

        private static void EnsureRemainingBytes(ObjectReader reader, long required)
        {
            if (RemainingObjectBytes(reader) < required)
            {
                throw new EndOfStreamException($"TerrainData requires {required} bytes, but only {RemainingObjectBytes(reader)} remain.");
            }
        }

        private static long RemainingObjectBytes(ObjectReader reader)
        {
            var remainingInObject = (long)reader.byteSize - (reader.Position - reader.byteStart);
            var remainingInStream = reader.BaseStream.CanSeek
                ? reader.BaseStream.Length - reader.Position
                : remainingInObject;
            return Math.Min(remainingInObject, remainingInStream);
        }
    }
}

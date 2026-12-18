#nullable enable
using System;
using System.Collections;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.IO;

namespace AssetStudio
{
    public sealed class LightmapData
    {
        public PPtr<Texture2D>? m_Lightmap;
        public PPtr<Texture2D>? m_DirLightmap;
        public PPtr<Texture2D>? m_ShadowMask;
    }

    public sealed class LightmapSettings : Object
    {
        public LightmapData[] m_Lightmaps = Array.Empty<LightmapData>();
        public int m_LightmapsMode;
        public PPtr<LightProbes>? m_LightProbes;
        public bool m_UseShadowmask;
        public bool IsTruncated { get; private set; }

        public LightmapSettings(ObjectReader reader) : base(reader)
        {
            if (serializedType?.m_Type?.m_Nodes is { Count: > 0 })
            {
                if (!TryReadFromTypeTree(reader))
                    throw new InvalidDataException($"Cannot read LightmapSettings type tree for object {m_PathID}.");
                return;
            }

            ReadBinary(reader);
        }

        private bool TryReadFromTypeTree(ObjectReader reader)
        {
            var typeTree = serializedType?.m_Type;
            if (typeTree?.m_Nodes == null || typeTree.m_Nodes.Count == 0)
            {
                return false;
            }

            if (!TypeTreeHelper.TryReadType(typeTree, reader, out OrderedDictionary? dict, out _) || dict == null)
            {
                return false;
            }

            try
            {
                if (TypeTreeHelper.TryExtractPPtr<LightProbes>(dict, "m_LightProbes", assetsFile, out var lightProbes))
                {
                    m_LightProbes = lightProbes;
                }

                if (dict.Contains("m_Lightmaps") && dict["m_Lightmaps"] is IEnumerable lmItems && dict["m_Lightmaps"] is not string)
                {
                    var list = new List<LightmapData>();
                    foreach (var entry in lmItems)
                    {
                        if (entry is not IDictionary lmDict)
                        {
                            continue;
                        }

                        var data = new LightmapData();
                        if (TypeTreeHelper.TryExtractPPtr<Texture2D>(lmDict, "m_Lightmap", assetsFile, out var lmTex))
                            data.m_Lightmap = lmTex;

                        // Unity 5.0-5.5 named directional lightmap m_IndirectLightmap; 5.6+ renamed to m_DirLightmap
                        if (TypeTreeHelper.TryExtractPPtr<Texture2D>(lmDict, "m_DirLightmap", assetsFile, out var dirTex))
                            data.m_DirLightmap = dirTex;
                        else if (TypeTreeHelper.TryExtractPPtr<Texture2D>(lmDict, "m_IndirectLightmap", assetsFile, out var indirectTex))
                            data.m_DirLightmap = indirectTex;

                        if (TypeTreeHelper.TryExtractPPtr<Texture2D>(lmDict, "m_ShadowMask", assetsFile, out var maskTex))
                            data.m_ShadowMask = maskTex;

                        list.Add(data);
                    }

                    m_Lightmaps = list.Count > 0 ? list.ToArray() : Array.Empty<LightmapData>();
                }

                if (TypeTreeHelper.TryExtractInt32(dict, "m_LightmapsMode", out var lmMode))
                {
                    m_LightmapsMode = lmMode;
                }

                if (TypeTreeHelper.TryExtractBoolean(dict, "m_UseShadowmask", out var useShadowmask))
                {
                    m_UseShadowmask = useShadowmask;
                }

                return true;
            }
            catch (Exception ex) when (ex is EndOfStreamException or OverflowException or InvalidDataException or ArgumentOutOfRangeException)
            {
                IsTruncated = true;
                Logger.Warning($"LightmapSettings (PathID {m_PathID}): TypeTree read failed ({ex.GetType().Name}: {ex.Message}).");
                return true;
            }
        }

        private void ReadBinary(ObjectReader reader)
        {
            try
            {
                int pptrSize = reader.m_Version < SerializedFileFormatVersion.Unknown_14 ? 8 : 12;
                bool is5_0OrUp = IsVersionAtLeast(5, 0);
                bool is5_6OrUp = IsVersionAtLeast(5, 6);
                bool is2017_1OrUp = IsVersionAtLeast(2017, 1);
                bool is2018_3OrUp = IsVersionAtLeast(2018, 3);

                if (is5_0OrUp)
                {
                    SkipEnlightenSceneMapping(reader, pptrSize);
                }

                if (IsVersionAtLeast(6000, 0, 22))
                    SkipCheckedBytes(reader, sizeof(int)); // m_BakeOnSceneLoad

                if (is5_0OrUp)
                    EnsureRemainingBytes(reader, pptrSize + sizeof(int));

                if (RemainingObjectBytes(reader) >= pptrSize)
                {
                    m_LightProbes = new PPtr<LightProbes>(reader);
                }

                if (RemainingObjectBytes(reader) >= 4)
                {
                    int lightmapCount = reader.ReadInt32();
                    reader.CheckArrayLength(lightmapCount);
                    if (lightmapCount > 0)
                    {
                        int fields = is5_6OrUp ? 3 : is5_0OrUp ? 2 : 1;
                        EnsureRemainingBytes(reader, (long)lightmapCount * fields * pptrSize + sizeof(int));
                        var list = new LightmapData[lightmapCount];
                        for (int i = 0; i < lightmapCount; i++)
                        {
                            var entry = new LightmapData();
                            entry.m_Lightmap = new PPtr<Texture2D>(reader);

                            if (is5_0OrUp)
                            {
                                entry.m_DirLightmap = new PPtr<Texture2D>(reader);
                            }

                            if (is5_6OrUp)
                            {
                                entry.m_ShadowMask = new PPtr<Texture2D>(reader);
                            }

                            list[i] = entry;
                        }
                        m_Lightmaps = list;
                    }
                }

                if (RemainingObjectBytes(reader) >= 4)
                {
                    m_LightmapsMode = reader.ReadInt32();
                }

                // m_GISettings
                if (is5_0OrUp && RemainingObjectBytes(reader) >= 16)
                {
                    _ = reader.ReadSingle(); // m_BounceScale
                    _ = reader.ReadSingle(); // m_IndirectOutputScale
                    _ = reader.ReadSingle(); // m_AlbedoBoost
                    if (!is2018_3OrUp && RemainingObjectBytes(reader) >= 4)
                    {
                        _ = reader.ReadSingle(); // m_TemporalCoherenceThreshold
                    }
                    if (RemainingObjectBytes(reader) >= 4)
                    {
                        _ = reader.ReadUInt32(); // m_EnvironmentLightingMode
                    }
                    if (RemainingObjectBytes(reader) >= 2)
                    {
                        _ = reader.ReadBoolean(); // m_EnableBakedLightmaps
                        _ = reader.ReadBoolean(); // m_EnableRealtimeLightmaps
                        reader.AlignStream();
                    }
                }

                if (is2017_1OrUp && !IsVersionAtLeast(2020, 1) && RemainingObjectBytes(reader) >= 1)
                {
                    m_UseShadowmask = reader.ReadBoolean();
                    reader.AlignStream();
                }
            }
            catch (Exception ex) when (ex is EndOfStreamException or OverflowException or InvalidDataException or ArgumentOutOfRangeException)
            {
                IsTruncated = true;
                Logger.Warning($"LightmapSettings (PathID {m_PathID}): failed to read binary fields ({ex.GetType().Name}: {ex.Message}).");
            }
        }

        private void SkipEnlightenSceneMapping(ObjectReader reader, int pptrSize)
        {
            // m_Renderers: EnlightenRendererInformation[]
            EnsureRemainingBytes(reader, 4);
            int rendererCount = reader.ReadInt32();
            reader.CheckArrayLength(rendererCount);
            long rendererStride = (long)pptrSize + 16 + 4 + 16;
            SkipCheckedBytes(reader, checked(rendererCount * rendererStride));

            // m_Systems: EnlightenSystemInformation[]
            //   rendererIndex (4) + rendererSize (4) + atlasIndex (4) + atlasOffsetX (4) + atlasOffsetY (4) + inputSystemHash (16) + radiositySystemHash (16) = 52B
            EnsureRemainingBytes(reader, 4);
            int systemCount = reader.ReadInt32();
            reader.CheckArrayLength(systemCount);
            SkipCheckedBytes(reader, checked(systemCount * 52L));

            // m_Probesets: Hash128[] (16B each)
            if (IsVersionAtLeast(5, 3))
            {
                EnsureRemainingBytes(reader, 4);
                int probesetCount = reader.ReadInt32();
                reader.CheckArrayLength(probesetCount);
                SkipCheckedBytes(reader, checked(probesetCount * 16L));
            }

            // m_SystemAtlases: EnlightenSystemAtlasInformation[] (24B each: atlasSize 4 + atlasHash 16 + firstSystemId 4)
            EnsureRemainingBytes(reader, 4);
            int atlasCount = reader.ReadInt32();
            reader.CheckArrayLength(atlasCount);
            SkipCheckedBytes(reader, checked(atlasCount * 24L));

            // m_TerrainChunks: EnlightenTerrainChunksInformation[] (12B each: firstChunk 4 + numChunksInX 4 + numChunksInY 4)
            EnsureRemainingBytes(reader, 4);
            int terrainChunkCount = reader.ReadInt32();
            reader.CheckArrayLength(terrainChunkCount);
            SkipCheckedBytes(reader, checked(terrainChunkCount * 12L));

            if (IsVersionAtLeast(6000, 6) && !(version is [6000, 6, 0, ..] && buildType?.IsAlpha == true))
            {
                // Each m_CAHMap entry stores two hashes separated by an aligned extension string.
                EnsureRemainingBytes(reader, 4);
                int count = reader.ReadInt32();
                reader.CheckArrayLength(count);
                for (int i = 0; i < count; i++)
                {
                    EnsureRemainingBytes(reader, 20);
                    reader.Position += 16;
                    int length = reader.ReadInt32();
                    reader.CheckArrayLength(length);
                    SkipCheckedBytes(reader, ((length + 3L) & ~3L) + 16);
                }
            }
        }

        private static void SkipCheckedBytes(ObjectReader reader, long byteCount)
        {
            if (byteCount <= 0) return;
            EnsureRemainingBytes(reader, byteCount);
            reader.Position += byteCount;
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
            if (version.Length < 2 || version[1] != minor)
                return version.Length > 1 && version[1] > minor;
            return patch == 0 || (version.Length > 2 && version[2] >= patch);
        }

        private static void EnsureRemainingBytes(ObjectReader reader, long required)
        {
            long remaining = RemainingObjectBytes(reader);
            if (remaining < required)
            {
                throw new EndOfStreamException($"LightmapSettings requires {required} bytes, but only {remaining} remain.");
            }
        }

        private static long RemainingObjectBytes(ObjectReader reader)
        {
            long remainingInObject = (long)reader.byteSize - (reader.Position - reader.byteStart);
            long remainingInStream = reader.BaseStream.CanSeek
                ? reader.BaseStream.Length - reader.Position
                : remainingInObject;
            return Math.Min(remainingInObject, remainingInStream);
        }
    }
}

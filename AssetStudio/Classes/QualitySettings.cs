#nullable enable
using System;
using System.Collections;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.IO;
using System.Text;

namespace AssetStudio
{
    public sealed class QualitySettingEntry
    {
        public string name = string.Empty;
        public int pixelLightCount;
        public int shadows = 2;
        public int shadowResolution = 2;
        public int shadowProjection = 1;
        public int shadowCascades = 4;
        public float shadowDistance = 150f;
        public float shadowNearPlaneOffset = 3f;
        public float shadowCascade2Split = 0.33333334f;
        public Vector3 shadowCascade4Split = new Vector3(0.06666667f, 0.2f, 0.46666667f);
        public int shadowmaskMode;
        public int antiAliasing;
        public float lodBias = 1f;
        public int maximumLODLevel;
        public PPtr<Object>? customRenderPipeline;
    }

    public sealed class QualitySettings : Object
    {
        private enum QualityBinaryLayout
        {
            Unsupported,
            Legacy5_0To5_5,
            Legacy5_6To2018_1,
            Unity2018_2,
            Unity2018_3To2019_2,
            Unity2019_3To2022_1,
            Unity2021_2To2021_3,
            Unity2021_3Variant,
            Unity2022_2To2023_1,
            Unity2023_2To6000_2,
            Unity6000_3Plus
        }

        private const string Quality5_3Hash = "4D47EB52C44B5042B1D33F9885218658";
        private const string Quality5_6To2018_1Hash = "581BD504AF272E053722C99937B4C64C";
        private const string Quality2018_2Hash = "8AC989E507458DE47A751D7E49CF8288";
        private const string Quality2018_4Hash = "D8933C976EEF2701287D157AD04D9AB3";
        private const string Quality2019_2Hash = "E8E1B87CFB3896BFD1E98217A084508C";
        private const string Quality2020Hash = "6AF9DB8F2E101CAC5AD39A8981D8FBC6";
        private const string Quality2021Hash = "8241E914E4354F2B3A08F23C4E6B7C9B";
        private const string Quality2021_3VariantHash = "3F158A18F013BCD75BA629372B699B8C";
        private const string Quality2022Hash = "278DC3B90DDE2A3E54E7477B461107AA";
        private const string QualityAdaptiveVsyncHash = "5C2453EA881B32C0AE30DD8331C1009E";
        private const string QualityMeshLodThresholdHash = "0EC23EFA0E85E55443F83D05D29D5788";

        public int m_CurrentQuality;
        public QualitySettingEntry[] m_QualitySettings = Array.Empty<QualitySettingEntry>();
        public Dictionary<string, int> m_PerPlatformDefaultQuality = new(StringComparer.OrdinalIgnoreCase);
        public bool IsTruncated { get; private set; }

        public QualitySettingEntry? ActiveQualitySetting =>
            m_QualitySettings.Length == 0
                ? null
                : m_QualitySettings[Math.Clamp(m_CurrentQuality, 0, m_QualitySettings.Length - 1)];

        public int m_Shadows => ActiveQualitySetting?.shadows ?? 2;
        public int m_ShadowResolution => ActiveQualitySetting?.shadowResolution ?? 2;
        public float m_ShadowDistance => ActiveQualitySetting?.shadowDistance ?? 150f;
        public int m_ShadowCascades => ActiveQualitySetting?.shadowCascades ?? 4;
        public float m_ShadowCascade2Split => ActiveQualitySetting?.shadowCascade2Split ?? 0.33333334f;
        public Vector3 m_ShadowCascade4Split => ActiveQualitySetting?.shadowCascade4Split ?? new Vector3(0.06666667f, 0.2f, 0.46666667f);
        public float m_ShadowNearPlaneOffset => ActiveQualitySetting?.shadowNearPlaneOffset ?? 3f;
        public int m_ShadowmaskMode => ActiveQualitySetting?.shadowmaskMode ?? 0;

        public QualitySettings(ObjectReader reader) : base(reader)
        {
            if (TryReadFromTypeTree(reader))
            {
                return;
            }

            ReadBinary(reader);
        }

        public int ResolveActiveQualityIndex(BuildTarget target, int? qualityLevelOverride = null)
        {
            int count = m_QualitySettings.Length;
            if (count <= 0)
            {
                return 0;
            }

            if (qualityLevelOverride is { } ov && (uint)ov < (uint)count)
            {
                return ov;
            }

            if (TryGetPlatformQualityIndex(target, out int platformIdx) && (uint)platformIdx < (uint)count)
            {
                return platformIdx;
            }

            return (uint)m_CurrentQuality < (uint)count ? m_CurrentQuality : 0;
        }

        public QualitySettingEntry? GetQualitySetting(BuildTarget target, int? qualityLevelOverride = null)
        {
            if (m_QualitySettings.Length == 0)
            {
                return null;
            }

            return m_QualitySettings[ResolveActiveQualityIndex(target, qualityLevelOverride)];
        }

        private bool TryReadFromTypeTree(ObjectReader reader)
        {
            var typeTree = serializedType?.m_Type;
            if (typeTree?.m_Nodes == null || typeTree.m_Nodes.Count == 0)
            {
                return false;
            }

            if (!TypeTreeHelper.TryReadType(typeTree, reader, out OrderedDictionary? dict, out var error) || dict == null)
            {
                throw new InvalidDataException($"Cannot read QualitySettings type tree for object {m_PathID}: {error}");
            }

            try
            {
                TypeTreeHelper.TryExtractInt32(dict, "m_CurrentQuality", out m_CurrentQuality);

                if (dict.Contains("m_QualitySettings") && dict["m_QualitySettings"] is IEnumerable seq && dict["m_QualitySettings"] is not string)
                {
                    var list = new List<QualitySettingEntry>();
                    foreach (var item in seq)
                    {
                        if (item is not IDictionary d)
                        {
                            continue;
                        }

                        var entry = new QualitySettingEntry
                        {
                            name = d.Contains("name") && d["name"] is string n ? n : string.Empty
                        };
                        if (TypeTreeHelper.TryExtractInt32(d, "pixelLightCount", out int pixelLights)) entry.pixelLightCount = pixelLights;
                        if (TypeTreeHelper.TryExtractInt32(d, "shadows", out int shadows)) entry.shadows = shadows;
                        if (TypeTreeHelper.TryExtractInt32(d, "shadowResolution", out int shadowRes)) entry.shadowResolution = shadowRes;
                        if (TypeTreeHelper.TryExtractInt32(d, "shadowProjection", out int shadowProj)) entry.shadowProjection = shadowProj;
                        if (TypeTreeHelper.TryExtractInt32(d, "shadowCascades", out int shadowCascades)) entry.shadowCascades = shadowCascades;
                        if (TypeTreeHelper.TryExtractSingle(d, "shadowDistance", out float shadowDist)) entry.shadowDistance = shadowDist;
                        if (TypeTreeHelper.TryExtractSingle(d, "shadowNearPlaneOffset", out float nearOffset)) entry.shadowNearPlaneOffset = nearOffset;
                        if (TypeTreeHelper.TryExtractSingle(d, "shadowCascade2Split", out float c2)) entry.shadowCascade2Split = c2;
                        if (d.Contains("shadowCascade4Split") && d["shadowCascade4Split"] is IDictionary c4)
                        {
                            TypeTreeHelper.TryExtractSingle(c4, "x", out float x);
                            TypeTreeHelper.TryExtractSingle(c4, "y", out float y);
                            TypeTreeHelper.TryExtractSingle(c4, "z", out float z);
                            entry.shadowCascade4Split = new Vector3(x, y, z);
                        }
                        if (TypeTreeHelper.TryExtractInt32(d, "shadowmaskMode", out int shadowmaskMode)) entry.shadowmaskMode = shadowmaskMode;
                        if (TypeTreeHelper.TryExtractInt32(d, "antiAliasing", out int aa)) entry.antiAliasing = aa;
                        if (TypeTreeHelper.TryExtractSingle(d, "lodBias", out float lodBias)) entry.lodBias = lodBias;
                        if (TypeTreeHelper.TryExtractInt32(d, "maximumLODLevel", out int maxLod)) entry.maximumLODLevel = maxLod;
                        if (TypeTreeHelper.TryExtractPPtr<Object>(d, "customRenderPipeline", assetsFile, out var crp))
                        {
                            entry.customRenderPipeline = crp;
                        }
                        list.Add(entry);
                    }
                    m_QualitySettings = list.ToArray();
                }

                if (dict.Contains("m_PerPlatformDefaultQuality") && dict["m_PerPlatformDefaultQuality"] is IEnumerable mapSeq && dict["m_PerPlatformDefaultQuality"] is not string)
                {
                    foreach (var pairObj in mapSeq)
                    {
                        if (pairObj is KeyValuePair<object, object> kv
                            && kv.Key is string kvKey
                            && kv.Value is int kvVal)
                        {
                            m_PerPlatformDefaultQuality[kvKey] = kvVal;
                        }
                        else if (pairObj is IDictionary pair
                            && pair.Contains("first") && pair["first"] is string key
                            && TypeTreeHelper.TryExtractInt32(pair, "second", out int val))
                        {
                            m_PerPlatformDefaultQuality[key] = val;
                        }
                    }
                }

                return true;
            }
            catch (Exception ex) when (ex is EndOfStreamException or OverflowException or InvalidDataException or ArgumentOutOfRangeException)
            {
                IsTruncated = true;
                Logger.Warning($"QualitySettings (PathID {m_PathID}): TypeTree read failed ({ex.GetType().Name}: {ex.Message}).");
                return true;
            }
        }

        private QualityBinaryLayout ResolveBinaryLayout(string hash)
        {
            switch (hash)
            {
                case Quality5_3Hash:
                    return QualityBinaryLayout.Legacy5_0To5_5;
                case Quality5_6To2018_1Hash:
                    return QualityBinaryLayout.Legacy5_6To2018_1;
                case Quality2018_2Hash:
                    return QualityBinaryLayout.Unity2018_2;
                case Quality2018_4Hash:
                case Quality2019_2Hash:
                    return QualityBinaryLayout.Unity2018_3To2019_2;
                case Quality2020Hash:
                    return QualityBinaryLayout.Unity2019_3To2022_1;
                case Quality2021Hash:
                    return QualityBinaryLayout.Unity2021_2To2021_3;
                case Quality2021_3VariantHash:
                    return QualityBinaryLayout.Unity2021_3Variant;
                case Quality2022Hash:
                    return QualityBinaryLayout.Unity2022_2To2023_1;
                case QualityAdaptiveVsyncHash:
                    return QualityBinaryLayout.Unity2023_2To6000_2;
                case QualityMeshLodThresholdHash:
                    return QualityBinaryLayout.Unity6000_3Plus;
            }

            if (IsVersionAtLeast(6000, 3)) return QualityBinaryLayout.Unity6000_3Plus;
            if (IsVersionAtLeast(2023, 2)) return QualityBinaryLayout.Unity2023_2To6000_2;
            if (IsVersionAtLeast(2022, 2)) return QualityBinaryLayout.Unity2022_2To2023_1;
            if (IsVersionAtLeast(2022, 0)) return QualityBinaryLayout.Unity2019_3To2022_1;
            if (IsVersionAtLeast(2021, 2)) return QualityBinaryLayout.Unity2021_2To2021_3;
            if (IsVersionAtLeast(2019, 3)) return QualityBinaryLayout.Unity2019_3To2022_1;
            if (IsVersionAtLeast(2018, 3)) return QualityBinaryLayout.Unity2018_3To2019_2;
            if (IsVersionAtLeast(2018, 2)) return QualityBinaryLayout.Unity2018_2;
            if (IsVersionAtLeast(5, 6)) return QualityBinaryLayout.Legacy5_6To2018_1;
            if (IsVersionAtLeast(5, 0)) return QualityBinaryLayout.Legacy5_0To5_5;
            return QualityBinaryLayout.Unsupported;
        }

        private void ReadBinary(ObjectReader reader)
        {
            string hash = Convert.ToHexString(serializedType?.m_OldTypeHash ?? Array.Empty<byte>());
            QualityBinaryLayout layout = ResolveBinaryLayout(hash);
            if (layout == QualityBinaryLayout.Unsupported)
            {
                return;
            }

            bool hasMeshLodThreshold = layout == QualityBinaryLayout.Unity6000_3Plus;
            bool hasAdaptiveVsync = layout is QualityBinaryLayout.Unity2023_2To6000_2 or QualityBinaryLayout.Unity6000_3Plus;
            bool hasTextureMipmapLimitGroups = layout is QualityBinaryLayout.Unity2022_2To2023_1
                or QualityBinaryLayout.Unity2023_2To6000_2
                or QualityBinaryLayout.Unity6000_3Plus;
            bool hasAsyncUpload = IsVersionAtLeast(5, 3);
            int pptrSize = reader.m_Version < SerializedFileFormatVersion.Unknown_14 ? 8 : 12;

            try
            {
                EnsureRemainingBytes(reader, 8);
                m_CurrentQuality = reader.ReadInt32();
                int count = reader.ReadInt32();
                reader.CheckArrayLength(count);
                EnsureRemainingBytes(reader, (long)count * (sizeof(int) + 44));
                var entries = count > 0 ? new QualitySettingEntry[count] : Array.Empty<QualitySettingEntry>();

                for (int i = 0; i < count; i++)
                {
                    string name = ReadAlignedUtf8String(reader);

                    EnsureRemainingBytes(reader, 44);
                    var entry = new QualitySettingEntry
                    {
                        name = name,
                        pixelLightCount = reader.ReadInt32(),
                        shadows = reader.ReadInt32(),
                        shadowResolution = reader.ReadInt32(),
                        shadowProjection = reader.ReadInt32(),
                        shadowCascades = reader.ReadInt32(),
                        shadowDistance = reader.ReadSingle(),
                        shadowNearPlaneOffset = reader.ReadSingle(),
                        shadowCascade2Split = reader.ReadSingle(),
                        shadowCascade4Split = reader.ReadVector3()
                    };

                    switch (layout)
                    {
                        case QualityBinaryLayout.Legacy5_0To5_5:
                            EnsureRemainingBytes(reader, 36 + (hasAsyncUpload ? 8 : 0));
                            SkipCheckedBytes(reader, 12); // blendWeights, textureQuality, anisotropicTextures
                            entry.antiAliasing = reader.ReadInt32();
                            SkipCheckedBytes(reader, 8); // softParticles..billboardsFaceCameraPosition, vSyncCount
                            entry.lodBias = reader.ReadSingle();
                            entry.maximumLODLevel = reader.ReadInt32();
                            SkipCheckedBytes(reader, 4 + (hasAsyncUpload ? 8 : 0)); // particleRaycastBudget, optional asyncUploadTimeSlice/BufferSize
                            break;

                        case QualityBinaryLayout.Legacy5_6To2018_1:
                        case QualityBinaryLayout.Unity2018_2:
                        case QualityBinaryLayout.Unity2018_3To2019_2:
                        case QualityBinaryLayout.Unity2019_3To2022_1:
                        case QualityBinaryLayout.Unity2021_2To2021_3:
                            EnsureRemainingBytes(reader, 36 + (layout == QualityBinaryLayout.Unity2021_2To2021_3 ? 4 : 0));
                            entry.shadowmaskMode = reader.ReadInt32();
                            SkipCheckedBytes(reader, 12); // blendWeights/skinWeights, textureQuality, anisotropicTextures
                            entry.antiAliasing = reader.ReadInt32();
                            SkipCheckedBytes(reader, 8); // softParticles..billboardsFaceCameraPosition, vSyncCount
                            if (layout == QualityBinaryLayout.Unity2021_2To2021_3)
                            {
                                SkipCheckedBytes(reader, 4); // realtimeGICPUUsage
                            }
                            entry.lodBias = reader.ReadSingle();
                            entry.maximumLODLevel = reader.ReadInt32();
                            if (layout == QualityBinaryLayout.Legacy5_6To2018_1)
                            {
                                SkipCheckedBytes(reader, 16); // particleRaycastBudget, asyncUpload*, resolutionScalingFixedDPIFactor
                            }
                            else
                            {
                                SkipCheckedBytes(reader, 2); // streamingMipmapsActive, streamingMipmapsAddAllCameras
                                reader.AlignStream();
                                SkipCheckedBytes(reader, 7 * 4L); // streamingMipmaps*, particleRaycastBudget, asyncUploadTimeSlice/BufferSize
                                if (layout != QualityBinaryLayout.Unity2018_2)
                                {
                                    SkipCheckedBytes(reader, 1); // asyncUploadPersistentBuffer
                                    reader.AlignStream();
                                }
                                SkipCheckedBytes(reader, 4); // resolutionScalingFixedDPIFactor
                                if (layout is QualityBinaryLayout.Unity2019_3To2022_1 or QualityBinaryLayout.Unity2021_2To2021_3)
                                {
                                    EnsureRemainingBytes(reader, pptrSize);
                                    entry.customRenderPipeline = new PPtr<Object>(reader);
                                }
                            }
                            break;

                        case QualityBinaryLayout.Unity2021_3Variant:
                            EnsureRemainingBytes(reader, 104 + pptrSize);
                            entry.shadowmaskMode = reader.ReadInt32();
                            SkipCheckedBytes(reader, 12); // skinWeights, textureQuality, anisotropicTextures
                            entry.antiAliasing = reader.ReadInt32();
                            SkipCheckedBytes(reader, 16); // flags, extra, vSyncCount, realtimeGICPUUsage
                            entry.lodBias = reader.ReadSingle();
                            entry.maximumLODLevel = reader.ReadInt32();
                            SkipCheckedBytes(reader, 52); // extra, streamingMipmaps*, particleRaycastBudget, asyncUpload*, resolutionScalingFixedDPIFactor
                            EnsureRemainingBytes(reader, pptrSize);
                            entry.customRenderPipeline = new PPtr<Object>(reader);
                            SkipCheckedBytes(reader, 8);
                            break;

                        default:
                            EnsureRemainingBytes(reader, 16);
                            entry.shadowmaskMode = reader.ReadInt32();
                            SkipCheckedBytes(reader, 8); // skinWeights, globalTextureMipmapLimit
                            int mipLimitCount = reader.ReadInt32();
                            reader.CheckArrayLength(mipLimitCount);
                            SkipCheckedBytes(reader, checked(mipLimitCount * 8L));
                            EnsureRemainingBytes(reader, 8);
                            SkipCheckedBytes(reader, 4); // anisotropicTextures
                            entry.antiAliasing = reader.ReadInt32();
                            SkipCheckedBytes(reader, 5 + (hasAdaptiveVsync ? 1 : 0));
                            reader.AlignStream();
                            SkipCheckedBytes(reader, (2 + (hasAdaptiveVsync ? 2 : 0)) * 4L);
                            EnsureRemainingBytes(reader, 4 + (hasMeshLodThreshold ? 4 : 0) + 4);
                            entry.lodBias = reader.ReadSingle();
                            if (hasMeshLodThreshold)
                            {
                                SkipCheckedBytes(reader, 4); // meshLodThreshold
                            }
                            entry.maximumLODLevel = reader.ReadInt32();
                            SkipCheckedBytes(reader, 3);
                            reader.AlignStream();
                            SkipCheckedBytes(reader, 7 * 4 + 1);
                            reader.AlignStream();
                            SkipCheckedBytes(reader, 4); // resolutionScalingFixedDPIFactor
                            EnsureRemainingBytes(reader, pptrSize);
                            entry.customRenderPipeline = new PPtr<Object>(reader);
                            SkipCheckedBytes(reader, 9 * 4L); // terrain fields
                            break;
                    }

                    entries[i] = entry;
                }

                m_QualitySettings = entries;

                if (RemainingObjectBytes(reader) >= 4)
                {
                    long savedPos = reader.Position;
                    if (hasTextureMipmapLimitGroups
                        && TryReadPerPlatformDefaultQualityMap(reader, count, skipMipmapGroups: true, out var mapWithGroups))
                    {
                        foreach (var kv in mapWithGroups) m_PerPlatformDefaultQuality[kv.Key] = kv.Value;
                    }
                    else
                    {
                        reader.Position = savedPos;
                        if (TryReadPerPlatformDefaultQualityMap(reader, count, skipMipmapGroups: false, out var directMap))
                        {
                            foreach (var kv in directMap) m_PerPlatformDefaultQuality[kv.Key] = kv.Value;
                        }
                        else
                        {
                            reader.Position = savedPos;
                            throw new InvalidDataException("QualitySettings per-platform default quality map is malformed.");
                        }
                    }
                }
            }
            catch (Exception ex) when (ex is EndOfStreamException or OverflowException or InvalidDataException or ArgumentOutOfRangeException)
            {
                IsTruncated = true;
                Logger.Warning($"QualitySettings (PathID {m_PathID}): failed to read binary fields ({ex.GetType().Name}: {ex.Message}).");
            }
        }

        private bool IsVersionAtLeast(int major, int minor)
        {
            if (version == null || version.Length == 0)
            {
                return false;
            }
            if (version[0] != major)
            {
                return version[0] > major;
            }
            return version.Length > 1 && version[1] >= minor;
        }

        private static bool TryReadPerPlatformDefaultQualityMap(
            ObjectReader reader,
            int levelCount,
            bool skipMipmapGroups,
            out Dictionary<string, int> map)
        {
            map = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            if (skipMipmapGroups)
            {
                if (RemainingObjectBytes(reader) < 4) return false;
                int groupCount = reader.ReadInt32();
                if (groupCount < 0 || RemainingObjectBytes(reader) < groupCount * 4L) return false;
                for (int i = 0; i < groupCount; i++)
                {
                    if (RemainingObjectBytes(reader) < 4) return false;
                    int len = reader.ReadInt32();
                    long aligned = ((long)len + 3L) & ~3L;
                    if (len < 0 || RemainingObjectBytes(reader) < aligned) return false;
                    reader.Position += aligned;
                }
            }

            if (RemainingObjectBytes(reader) < 4) return false;
            int mapCount = reader.ReadInt32();
            if (mapCount < 0 || RemainingObjectBytes(reader) < mapCount * 8L) return false;
            for (int i = 0; i < mapCount; i++)
            {
                if (RemainingObjectBytes(reader) < 4) return false;
                int len = reader.ReadInt32();
                long aligned = ((long)len + 3L) & ~3L;
                if (len < 0 || RemainingObjectBytes(reader) < aligned + 4L) return false;
                string key = len > 0 ? Encoding.UTF8.GetString(reader.ReadBytes(len)) : string.Empty;
                reader.Position += aligned - len;
                int val = reader.ReadInt32();
                if (val < 0 || (levelCount > 0 && val >= levelCount)) return false;
                map[key] = val;
            }
            return true;
        }

        private static string ReadAlignedUtf8String(ObjectReader reader)
        {
            EnsureRemainingBytes(reader, 4);
            int len = reader.ReadInt32();
            if (len < 0)
            {
                throw new InvalidDataException($"QualitySettings string length {len} is negative.");
            }
            long aligned = ((long)len + 3L) & ~3L;
            EnsureRemainingBytes(reader, aligned);
            string value = len > 0 ? Encoding.UTF8.GetString(reader.ReadBytes(len)) : string.Empty;
            reader.Position += aligned - len;
            return value;
        }

        private bool TryGetPlatformQualityIndex(BuildTarget target, out int index)
        {
            if (target is BuildTarget.NoTarget or BuildTarget.AnyPlayer or BuildTarget.ValidPlayer or BuildTarget.UnknownPlatform)
            {
                index = 0;
                return false;
            }

            string[] keys = target switch
            {
                BuildTarget.StandaloneWindows => ["StandaloneWindows", "StandaloneWindows64", "Windows", "Win", "Standalone"],
                BuildTarget.StandaloneWindows64 => ["StandaloneWindows64", "StandaloneWindows", "Windows", "Win64", "Standalone"],
                BuildTarget.StandaloneOSX or BuildTarget.StandaloneOSXPPC or BuildTarget.StandaloneOSXIntel or BuildTarget.StandaloneOSXIntel64 => [target.ToString(), "StandaloneOSX", "OSX", "Standalone"],
                BuildTarget.StandaloneLinux or BuildTarget.StandaloneLinux64 or BuildTarget.StandaloneLinuxUniversal => [target.ToString(), "StandaloneLinux64", "Linux", "Standalone"],
                BuildTarget.Android => ["Android"],
                BuildTarget.iOS => ["iPhone", "iOS"],
                BuildTarget.tvOS => ["tvOS", "Apple TV", "AppleTV"],
                BuildTarget.VisionOS => ["VisionOS", "visionOS"],
                BuildTarget.WebGL => ["WebGL"],
                BuildTarget.WSAPlayer => ["Windows Store Apps", "WSA", "UWP", "WSAPlayer"],
                BuildTarget.Switch => ["Nintendo Switch", "Switch"],
                BuildTarget.Switch2 => ["Nintendo Switch 2", "Switch2", "Nintendo Switch", "Switch"],
                BuildTarget.PS4 => ["PS4", "PlayStation 4"],
                BuildTarget.PS5 => ["PS5", "PlayStation 5"],
                BuildTarget.PSP2 => ["PSP2", "PSVita"],
                BuildTarget.PS3 => ["PS3"],
                BuildTarget.XboxOne => ["XboxOne", "Xbox One"],
                BuildTarget.GameCoreXboxOne => ["GameCoreXboxOne", "XboxOne", "Xbox One"],
                BuildTarget.GameCoreXboxSeries => ["GameCoreXboxSeries", "GameCoreScarlett", "XboxSeries", "XboxOne"],
                BuildTarget.XBOX360 => ["XBOX360", "Xbox 360"],
                BuildTarget.Stadia => ["Stadia"],
                BuildTarget.Lumin => ["Lumin", "Magic Leap"],
                BuildTarget.CloudRendering => ["CloudRendering", "LinuxHeadlessSimulation"],
                BuildTarget.EmbeddedLinux => ["EmbeddedLinux", "Linux"],
                BuildTarget.QNX => ["QNX"],
                BuildTarget.ArmLinux or BuildTarget.ArmLinuxServer => [target.ToString(), "Linux", "Standalone"],
                BuildTarget.OpenHarmony => ["OpenHarmony"],
                BuildTarget.HMIAndroid => ["HMIAndroid", "Android"],
                BuildTarget.MiniGame => ["MiniGame", "WeixinMiniGame", "WebGL"],
                BuildTarget.WiiU => ["WiiU"],
                BuildTarget.N3DS => ["N3DS"],
                _ => [target.ToString()]
            };

            for (int i = 0; i < keys.Length; i++)
            {
                if (m_PerPlatformDefaultQuality.TryGetValue(keys[i], out index))
                {
                    return true;
                }
            }

            index = 0;
            return false;
        }

        private static void SkipCheckedBytes(ObjectReader reader, long byteCount)
        {
            if (byteCount <= 0) return;
            EnsureRemainingBytes(reader, byteCount);
            reader.Position += byteCount;
        }

        private static void EnsureRemainingBytes(ObjectReader reader, long required)
        {
            long remaining = RemainingObjectBytes(reader);
            if (remaining < required)
            {
                throw new EndOfStreamException($"QualitySettings requires {required} bytes, but only {remaining} remain.");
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

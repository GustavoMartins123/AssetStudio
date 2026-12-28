#nullable enable
using System;
using System.Collections;
using System.Globalization;
using System.IO;

namespace AssetStudio
{
    public enum LightType
    {
        Spot = 0,
        Directional = 1,
        Point = 2,
        Area = 3,
        Disc = 4,
        Pyramid = 5,
        Box = 6,
        Tube = 7
    }

    public sealed class ShadowSettings
    {
        public int m_Type;
        public int m_Resolution = -1;
        public int m_CustomResolution = -1;
        public float m_Strength = 1f;
        public float m_Bias = 0.05f;
        public float m_NormalBias = 0.4f;
        public float m_NearPlane = 0.2f;
    }

    public sealed class LightBakingOutput
    {
        public const int Mixed = 1;
        public const int Baked = 2;
        public const int Realtime = 4;
        public const int Subtractive = 1;

        public int m_ProbeOcclusionLightIndex = -1;
        public int m_OcclusionMaskChannel = -1;
        public int m_LightmapBakeType = Realtime;
        public int m_MixedLightingMode = 2;
        public bool m_IsBaked;

        public bool IsRealtimeContributor => !(m_IsBaked && m_LightmapBakeType == Baked);

        public bool IsSubtractive => m_IsBaked && m_LightmapBakeType == Mixed && m_MixedLightingMode == Subtractive;

        public System.Numerics.Vector4 OcclusionProbeChannels => m_LightmapBakeType == Mixed
            ? m_OcclusionMaskChannel switch
            {
                0 => System.Numerics.Vector4.UnitX,
                1 => System.Numerics.Vector4.UnitY,
                2 => System.Numerics.Vector4.UnitZ,
                3 => System.Numerics.Vector4.UnitW,
                _ => System.Numerics.Vector4.Zero
            }
            : System.Numerics.Vector4.Zero;
    }

    public sealed class Light : Behaviour
    {
        public LightType m_Type = LightType.Point;
        public int m_Shape;
        public Color m_Color = new Color(1f, 1f, 1f, 1f);
        public float m_Intensity = 1f;
        public float m_Range = 10f;
        public float m_SpotAngle = 30f;
        public float m_InnerSpotAngle;
        public float m_CookieSize = 10f;
        public Vector2 m_CookieSize2D;
        public ShadowSettings m_Shadows = new ShadowSettings();
        public PPtr<Texture>? m_Cookie;
        public bool m_DrawHalo;
        public LightBakingOutput m_BakingOutput = new LightBakingOutput();
        public int m_RenderMode;
        public uint m_CullingMask = uint.MaxValue;
        public uint m_RenderingLayerMask = 1;
        public int m_Lightmapping = LightBakingOutput.Realtime; // 1=Mixed, 2=Baked, 4=Realtime
        public int m_LightShadowCasterMode;
        public Vector2 m_AreaSize = new Vector2(1f, 1f);
        public float m_BounceIntensity = 1f;
        public float m_ColorTemperature = 6570f;
        public bool m_UseColorTemperature;
        public float m_ShadowRadius;
        public float m_ShadowAngle;
        public float m_ShapeRadius;
        public int m_LightUnit { get; set; } = -1;
        public bool HasSerializedLightUnit { get; private set; }
        public float m_LuxAtDistance { get; set; } = 1f;
        public bool m_EnableSpotReflector { get; set; }
        public bool IsTruncated { get; private set; }

        public bool Enabled => m_Enabled != 0;

        public Light(ObjectReader reader) : base(reader)
        {
            if (TryReadFromTypeTree(reader))
            {
                return;
            }

            try
            {
                int pptrSize = reader.m_Version < SerializedFileFormatVersion.Unknown_14 ? 8 : 12;
                bool is5_0OrUp = IsVersionAtLeast(5, 0);
                bool is5_3OrUp = IsVersionAtLeast(5, 3);
                bool is5_4OrUp = IsVersionAtLeast(5, 4);
                bool is5_6OrUp = IsVersionAtLeast(5, 6);
                bool is2017_3OrUp = IsVersionAtLeast(2017, 3);
                bool is2018_2OrUp = IsVersionAtLeast(2018, 2);
                bool is2019_1OrUp = IsVersionAtLeast(2019, 1);
                bool is2019_3OrUp = IsVersionAtLeast(2019, 3);
                bool is2020_2OrUp = IsVersionAtLeast(2020, 2);
                bool is6000_0OrUp = IsVersionAtLeast(6000, 0);

                EnsureRemainingBytes(reader, 4);
                m_Type = (LightType)reader.ReadInt32();

                if (is2019_3OrUp && !IsVersionAtLeast(2023, 2))
                {
                    EnsureRemainingBytes(reader, 4);
                    m_Shape = reader.ReadInt32();
                }

                EnsureRemainingBytes(reader, 28); // m_Color (16) + m_Intensity (4) + m_Range (4) + m_SpotAngle (4)
                m_Color = reader.ReadColor4();
                m_Intensity = reader.ReadSingle();
                m_Range = reader.ReadSingle();
                m_SpotAngle = reader.ReadSingle();

                if (is2019_1OrUp)
                {
                    EnsureRemainingBytes(reader, 4);
                    m_InnerSpotAngle = reader.ReadSingle();
                }

                if (IsVersionAtLeast(6000, 3))
                {
                    EnsureRemainingBytes(reader, 8);
                    m_CookieSize2D = reader.ReadVector2();
                    m_CookieSize = m_CookieSize2D.X;
                }
                else
                {
                    EnsureRemainingBytes(reader, 4);
                    m_CookieSize = reader.ReadSingle();
                }

                // ShadowSettings block
                if (RemainingObjectBytes(reader) >= 16)
                {
                    m_Shadows.m_Type = reader.ReadInt32();
                    m_Shadows.m_Resolution = reader.ReadInt32();
                    if (is5_4OrUp && RemainingObjectBytes(reader) >= 4)
                    {
                        m_Shadows.m_CustomResolution = reader.ReadInt32();
                    }
                    if (RemainingObjectBytes(reader) >= 4)
                    {
                        m_Shadows.m_Strength = reader.ReadSingle();
                    }
                    if (RemainingObjectBytes(reader) >= 4)
                    {
                        m_Shadows.m_Bias = reader.ReadSingle();
                    }
                    if (is5_0OrUp && RemainingObjectBytes(reader) >= 4)
                    {
                        m_Shadows.m_NormalBias = reader.ReadSingle();
                    }
                    if (is5_3OrUp && RemainingObjectBytes(reader) >= 4)
                    {
                        m_Shadows.m_NearPlane = reader.ReadSingle();
                    }
                    if (is2019_1OrUp && RemainingObjectBytes(reader) >= 68)
                    {
                        _ = reader.ReadMatrix();  // m_CullingMatrixOverride
                        _ = reader.ReadBoolean(); // m_UseCullingMatrixOverride
                        reader.AlignStream();
                    }
                }

                if (RemainingObjectBytes(reader) >= pptrSize)
                {
                    m_Cookie = new PPtr<Texture>(reader);
                }

                if (RemainingObjectBytes(reader) >= 1)
                {
                    m_DrawHalo = reader.ReadBoolean();
                    if (is5_6OrUp)
                    {
                        reader.AlignStream();
                    }
                }

                if (is2017_3OrUp && ShouldReadBakingOutput2017_3(reader, pptrSize, is2018_2OrUp, is2019_1OrUp, is6000_0OrUp, IsVersionAtLeast(6000, 4)))
                {
                    if (RemainingObjectBytes(reader) >= 20)
                    {
                        m_BakingOutput.m_ProbeOcclusionLightIndex = reader.ReadInt32();
                        m_BakingOutput.m_OcclusionMaskChannel = reader.ReadInt32();
                        m_BakingOutput.m_LightmapBakeType = reader.ReadInt32();
                        m_BakingOutput.m_MixedLightingMode = reader.ReadInt32();
                        m_BakingOutput.m_IsBaked = reader.ReadBoolean();
                        reader.AlignStream();
                    }
                }
                else if (!is2017_3OrUp)
                {
                    if (!is5_6OrUp)
                    {
                        if (RemainingObjectBytes(reader) >= 1)
                        {
                            m_BakingOutput.m_IsBaked = reader.ReadBoolean(); // m_ActuallyLightmapped
                        }
                        reader.AlignStream();
                    }
                    if (is5_4OrUp && RemainingObjectBytes(reader) >= 4)
                    {
                        _ = reader.ReadInt32(); // m_BakedIndex
                    }
                }

                if (RemainingObjectBytes(reader) >= pptrSize)
                {
                    _ = new PPtr<Object>(reader); // m_Flare
                }

                if (RemainingObjectBytes(reader) >= 4)
                {
                    m_RenderMode = reader.ReadInt32();
                }

                if (RemainingObjectBytes(reader) >= 4)
                {
                    m_CullingMask = reader.ReadUInt32();
                }

                if (is2019_1OrUp && RemainingObjectBytes(reader) >= 4)
                {
                    m_RenderingLayerMask = reader.ReadUInt32();
                }

                if (RemainingObjectBytes(reader) >= 4)
                {
                    m_Lightmapping = reader.ReadInt32();
                    if (!is2017_3OrUp && m_BakingOutput.m_IsBaked)
                    {
                        m_BakingOutput.m_LightmapBakeType = m_Lightmapping;
                    }
                }

                if (is2018_2OrUp && RemainingObjectBytes(reader) >= 4)
                {
                    m_LightShadowCasterMode = reader.ReadInt32();
                }

                if (is5_0OrUp && (is5_4OrUp || platform == BuildTarget.NoTarget) && RemainingObjectBytes(reader) >= 8)
                {
                    m_AreaSize = reader.ReadVector2();
                }

                if (is5_0OrUp && RemainingObjectBytes(reader) >= 4)
                {
                    m_BounceIntensity = reader.ReadSingle();
                }

                if (is5_6OrUp && RemainingObjectBytes(reader) >= 5)
                {
                    m_ColorTemperature = reader.ReadSingle();
                    m_UseColorTemperature = reader.ReadBoolean();
                    reader.AlignStream();
                }

                if (is2019_1OrUp)
                {
                    EnsureRemainingBytes(reader, 20);
                    _ = reader.ReadVector4(); // m_BoundingSphereOverride
                    _ = reader.ReadBoolean(); // m_UseBoundingSphereOverride
                    if (is2020_2OrUp)
                        _ = reader.ReadBoolean(); // m_UseViewFrustumForShadowCasterCull
                    if (is6000_0OrUp)
                        _ = reader.ReadBoolean(); // m_ForceVisible
                    reader.AlignStream();
                }

                long minEditorShadowRemaining = is6000_0OrUp ? 16L : 4L;
                if (IsVersionAtLeast(6000, 4))
                {
                    EnsureRemainingBytes(reader, sizeof(float));
                    m_ShapeRadius = reader.ReadSingle();
                }
                else if (platform == BuildTarget.NoTarget && RemainingObjectBytes(reader) >= minEditorShadowRemaining)
                {
                    m_ShadowRadius = reader.ReadSingle();
                }

                if (platform == BuildTarget.NoTarget && RemainingObjectBytes(reader) >= minEditorShadowRemaining)
                {
                    m_ShadowAngle = reader.ReadSingle();
                }

                if (is6000_0OrUp)
                {
                    EnsureRemainingBytes(reader, 12);
                    m_LightUnit = reader.ReadInt32();
                    HasSerializedLightUnit = true;
                    m_LuxAtDistance = reader.ReadSingle();
                    m_EnableSpotReflector = reader.ReadBoolean();
                    reader.AlignStream();
                }
            }
            catch (Exception ex) when (ex is EndOfStreamException or OverflowException or InvalidDataException or ArgumentOutOfRangeException)
            {
                IsTruncated = true;
                m_Shadows ??= new ShadowSettings();
                m_BakingOutput ??= new LightBakingOutput();
                Logger.Warning($"Light (PathID {m_PathID}): failed to read fields ({ex.GetType().Name}: {ex.Message}).");
            }
        }

        private bool TryReadFromTypeTree(ObjectReader reader)
        {
            var typeTree = serializedType?.m_Type;
            if (typeTree?.m_Nodes == null || typeTree.m_Nodes.Count == 0)
            {
                return false;
            }

            try
            {
                var dict = TypeTreeHelper.ReadType(typeTree, reader);

                if (TryReadByte(dict, "m_Enabled", out var enabledByte))
                {
                    m_Enabled = enabledByte;
                }

                if (TryReadInt(dict, "m_Type", out var lightType))
                {
                    m_Type = (LightType)lightType;
                }

                if (TryReadInt(dict, "m_Shape", out var shape))
                {
                    m_Shape = shape;
                }

                if (TryReadColor(dict, "m_Color", out var color))
                {
                    m_Color = color;
                }

                if (TryReadFloat(dict, "m_Intensity", out var intensity))
                {
                    m_Intensity = intensity;
                }

                if (TryReadFloat(dict, "m_Range", out var range))
                {
                    m_Range = range;
                }

                if (TryReadFloat(dict, "m_SpotAngle", out var spotAngle))
                {
                    m_SpotAngle = spotAngle;
                }

                if (TryReadFloat(dict, "m_InnerSpotAngle", out var innerSpotAngle))
                {
                    m_InnerSpotAngle = innerSpotAngle;
                }

                if (dict.Contains("m_CookieSize2D"))
                {
                    if (dict["m_CookieSize2D"] is not IDictionary size ||
                        !TryReadFloat(size, "x", out var width) || !TryReadFloat(size, "y", out var height))
                        throw new InvalidDataException("Invalid m_CookieSize2D vector.");
                    m_CookieSize2D = new Vector2(width, height);
                    m_CookieSize = width;
                }
                else if (TryReadFloat(dict, "m_CookieSize", out var cookieSize))
                {
                    m_CookieSize = cookieSize;
                }

                if (dict.Contains("m_Shadows") && dict["m_Shadows"] is IDictionary shadowsDict)
                {
                    if (TryReadInt(shadowsDict, "m_Type", out var shadowType))
                        m_Shadows.m_Type = shadowType;
                    if (TryReadInt(shadowsDict, "m_Resolution", out var shadowRes))
                        m_Shadows.m_Resolution = shadowRes;
                    if (TryReadInt(shadowsDict, "m_CustomResolution", out var customRes))
                        m_Shadows.m_CustomResolution = customRes;
                    if (TryReadFloat(shadowsDict, "m_Strength", out var strength))
                        m_Shadows.m_Strength = strength;
                    if (TryReadFloat(shadowsDict, "m_Bias", out var bias))
                        m_Shadows.m_Bias = bias;
                    if (TryReadFloat(shadowsDict, "m_NormalBias", out var normalBias))
                        m_Shadows.m_NormalBias = normalBias;
                    if (TryReadFloat(shadowsDict, "m_NearPlane", out var nearPlane))
                        m_Shadows.m_NearPlane = nearPlane;
                }

                if (TypeTreeHelper.TryExtractPPtr<Texture>(dict, "m_Cookie", assetsFile, out var cookie))
                {
                    m_Cookie = cookie;
                }

                if (TypeTreeHelper.TryExtractBoolean(dict, "m_DrawHalo", out var drawHalo))
                {
                    m_DrawHalo = drawHalo;
                }

                if (dict.Contains("m_BakingOutput") && dict["m_BakingOutput"] is IDictionary bakeDict)
                {
                    if (TryReadInt(bakeDict, "probeOcclusionLightIndex", out var probeIdx))
                        m_BakingOutput.m_ProbeOcclusionLightIndex = probeIdx;
                    if (TryReadInt(bakeDict, "occlusionMaskChannel", out var occChannel))
                        m_BakingOutput.m_OcclusionMaskChannel = occChannel;
                    if (bakeDict.Contains("lightmapBakeMode") && bakeDict["lightmapBakeMode"] is IDictionary modeDict)
                    {
                        if (TryReadInt(modeDict, "lightmapBakeType", out var bakeType))
                            m_BakingOutput.m_LightmapBakeType = bakeType;
                        if (TryReadInt(modeDict, "mixedLightingMode", out var mixedMode))
                            m_BakingOutput.m_MixedLightingMode = mixedMode;
                    }
                    if (TypeTreeHelper.TryExtractBoolean(bakeDict, "isBaked", out var isBaked))
                        m_BakingOutput.m_IsBaked = isBaked;
                }
                else if (TypeTreeHelper.TryExtractBoolean(dict, "m_ActuallyLightmapped", out var legacyBaked))
                {
                    m_BakingOutput.m_IsBaked = legacyBaked;
                }

                if (TryReadInt(dict, "m_RenderMode", out var renderMode))
                {
                    m_RenderMode = renderMode;
                }

                if (TryReadBitField(dict, "m_CullingMask", out var cullingMask))
                {
                    m_CullingMask = cullingMask;
                }

                if (TypeTreeHelper.TryExtractUInt32(dict, "m_RenderingLayerMask", out var renderingLayerMask))
                {
                    m_RenderingLayerMask = renderingLayerMask;
                }

                if (TryReadInt(dict, "m_Lightmapping", out var lightmapping))
                {
                    m_Lightmapping = lightmapping;
                    if (!dict.Contains("m_BakingOutput") && m_BakingOutput.m_IsBaked)
                    {
                        m_BakingOutput.m_LightmapBakeType = m_Lightmapping;
                    }
                }

                if (TryReadInt(dict, "m_LightShadowCasterMode", out var shadowCasterMode))
                {
                    m_LightShadowCasterMode = shadowCasterMode;
                }

                if (dict.Contains("m_AreaSize") && dict["m_AreaSize"] is IDictionary areaDict)
                {
                    TryReadFloat(areaDict, "x", out float ax);
                    TryReadFloat(areaDict, "y", out float ay);
                    m_AreaSize = new Vector2(ax, ay);
                }

                if (TryReadFloat(dict, "m_BounceIntensity", out var bounceIntensity))
                {
                    m_BounceIntensity = bounceIntensity;
                }

                if (TryReadFloat(dict, "m_ColorTemperature", out var colorTemp))
                {
                    m_ColorTemperature = colorTemp;
                }

                if (TypeTreeHelper.TryExtractBoolean(dict, "m_UseColorTemperature", out var useColorTemp))
                {
                    m_UseColorTemperature = useColorTemp;
                }

                if (TryReadFloat(dict, "m_ShadowRadius", out var shadowRadius))
                {
                    m_ShadowRadius = shadowRadius;
                }
                if (TryReadFloat(dict, "m_ShapeRadius", out var shapeRadius))
                {
                    m_ShapeRadius = shapeRadius;
                }

                if (TryReadFloat(dict, "m_ShadowAngle", out var shadowAngle))
                {
                    m_ShadowAngle = shadowAngle;
                }

                if (TryReadInt(dict, "m_LightUnit", out var lightUnit))
                {
                    m_LightUnit = lightUnit;
                    HasSerializedLightUnit = true;
                }

                if (TryReadFloat(dict, "m_LuxAtDistance", out var luxAtDistance))
                {
                    m_LuxAtDistance = luxAtDistance;
                }

                if (TypeTreeHelper.TryExtractBoolean(dict, "m_EnableSpotReflector", out var enableSpotReflector))
                {
                    m_EnableSpotReflector = enableSpotReflector;
                }

                return true;
            }
            catch (Exception ex) when (ex is EndOfStreamException or OverflowException or InvalidDataException or ArgumentOutOfRangeException)
            {
                IsTruncated = true;
                m_Shadows ??= new ShadowSettings();
                m_BakingOutput ??= new LightBakingOutput();
                Logger.Warning($"Light (PathID {m_PathID}): TypeTree read failed ({ex.GetType().Name}: {ex.Message}).");
                return true;
            }
        }

        private bool ShouldReadBakingOutput2017_3(
            ObjectReader reader,
            int pptrSize,
            bool is2018_2OrUp,
            bool is2019_1OrUp,
            bool is6000_0OrUp,
            bool is6000_4OrUp)
        {
            long remaining = RemainingObjectBytes(reader);
            if (remaining < 20)
            {
                return false;
            }
            if (platform != BuildTarget.NoTarget)
            {
                return true;
            }

            long tailBase = pptrSize
                + 4 // m_RenderMode
                + 4 // m_CullingMask
                + (is2019_1OrUp ? 4L : 0L) // m_RenderingLayerMask
                + 4 // m_Lightmapping
                + (is2018_2OrUp ? 4L : 0L) // m_LightShadowCasterMode
                + 8 // m_AreaSize
                + 4 // m_BounceIntensity
                + 4 // m_ColorTemperature
                + 4 // m_UseColorTemperature (aligned)
                + (is2019_1OrUp ? 20L : 0L) // m_BoundingSphereOverride + bools
                + (is6000_4OrUp ? 4L : 0L) // m_ShapeRadius
                + (is6000_0OrUp ? 12L : 0L); // m_LightUnit + m_LuxAtDistance + m_EnableSpotReflector
            long editorExtra = is6000_4OrUp ? 4L : 8L;

            if (remaining == tailBase || remaining == tailBase + editorExtra)
            {
                return false;
            }

            long savedPos = reader.Position;
            try
            {
                bool exactWithBaking = remaining == tailBase + 20L || remaining == tailBase + 20L + editorExtra;
                int probeOccIndex = reader.ReadInt32();
                int occChannel = reader.ReadInt32();
                int bakeType = reader.ReadInt32();
                int mixedMode = reader.ReadInt32();
                byte isBaked = reader.ReadByte();
                byte pad0 = reader.ReadByte();
                byte pad1 = reader.ReadByte();
                byte pad2 = reader.ReadByte();
                if (isBaked > 1 || pad0 != 0 || pad1 != 0 || pad2 != 0)
                {
                    return false;
                }

                if (remaining < 20 + pptrSize)
                {
                    return false;
                }
                int flareFileId = reader.ReadInt32();
                long flarePathId = pptrSize >= 12 ? reader.ReadInt64() : reader.ReadInt32();
                if (!IsValidExternalFileId(flareFileId) || (flareFileId > 0 && flarePathId == 0))
                {
                    return false;
                }

                if (exactWithBaking)
                {
                    return true;
                }

                if (remaining < 20 + pptrSize + 4)
                {
                    return false;
                }
                int renderMode = reader.ReadInt32();
                return probeOccIndex >= -1
                    && occChannel is >= -1 and <= 3
                    && bakeType is 0 or 1 or 2 or 4
                    && mixedMode is >= 0 and <= 2
                    && renderMode is >= 0 and <= 2;
            }
            finally
            {
                reader.Position = savedPos;
            }
        }

        private bool IsValidExternalFileId(int fileId) =>
            fileId >= 0 && fileId <= (assetsFile?.m_Externals?.Count ?? 0);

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

        private static bool TryReadBitField(IDictionary dict, string key, out uint value)
        {
            value = uint.MaxValue;
            if (!dict.Contains(key) || dict[key] == null)
            {
                return false;
            }

            if (dict[key] is IDictionary bfDict)
            {
                return TypeTreeHelper.TryExtractUInt32(bfDict, "m_Bits", out value);
            }

            return TypeTreeHelper.TryExtractUInt32(dict, key, out value);
        }

        private static bool TryReadColor(IDictionary dict, string key, out Color value)
        {
            value = default;
            if (!dict.Contains(key) || dict[key] is not IDictionary c)
            {
                return false;
            }

            TryReadFloat(c, "r", out float r);
            TryReadFloat(c, "g", out float g);
            TryReadFloat(c, "b", out float b);
            TryReadFloat(c, "a", out float a);
            value = new Color(r, g, b, a);
            return true;
        }

        private static bool TryReadFloat(IDictionary dict, string key, out float value)
        {
            value = 0f;
            if (!dict.Contains(key) || dict[key] is not IConvertible convertible) return false;
            try
            {
                value = Convert.ToSingle(convertible, CultureInfo.InvariantCulture);
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static bool TryReadInt(IDictionary dict, string key, out int value)
        {
            value = 0;
            if (!dict.Contains(key) || dict[key] is not IConvertible convertible) return false;
            try
            {
                value = Convert.ToInt32(convertible, CultureInfo.InvariantCulture);
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static bool TryReadByte(IDictionary dict, string key, out byte value)
        {
            value = 0;
            if (!dict.Contains(key) || dict[key] is not IConvertible convertible) return false;
            try
            {
                value = Convert.ToByte(convertible, CultureInfo.InvariantCulture);
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static void EnsureRemainingBytes(ObjectReader reader, long required)
        {
            if (RemainingObjectBytes(reader) < required)
            {
                throw new EndOfStreamException($"Light requires {required} bytes, but only {RemainingObjectBytes(reader)} remain.");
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

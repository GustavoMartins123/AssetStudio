#nullable enable
using System;
using System.Collections;
using System.Collections.Specialized;
using System.Globalization;
using System.IO;

namespace AssetStudio
{
    public sealed class RenderSettings : Object
    {
        public bool m_Fog;
        public Color m_FogColor = new Color(0.5f, 0.5f, 0.5f, 1f);
        public int m_FogMode = 3; // 1=Linear, 2=Exp, 3=Exp2
        public float m_FogDensity = 0.01f;
        public float m_LinearFogStart;
        public float m_LinearFogEnd = 300f;
        public Color m_AmbientSkyColor = new Color(0.212f, 0.227f, 0.259f, 1f);
        public Color m_AmbientEquatorColor = new Color(0.114f, 0.125f, 0.133f, 1f);
        public Color m_AmbientGroundColor = new Color(0.047f, 0.043f, 0.035f, 1f);
        public float m_AmbientIntensity = 1f;
        public int m_AmbientMode; // 0=Skybox, 1=Trilight, 3=Flat, 4=Custom
        public Color m_SubtractiveShadowColor = new Color(0.42f, 0.478f, 0.627f, 1f);
        public PPtr<Material>? m_SkyboxMaterial;
        public float m_HaloStrength = 0.5f;
        public float m_FlareStrength = 1f;
        public float m_FlareFadeSpeed = 3f;
        public PPtr<Texture>? m_HaloTexture;
        public PPtr<Texture>? m_SpotCookie;
        public int m_DefaultReflectionMode; // 0=Skybox, 1=Custom
        public int m_DefaultReflectionResolution = 128;
        public int m_ReflectionBounces = 1;
        public float m_ReflectionIntensity = 1f;
        public PPtr<Texture>? m_CustomReflection;
        public PPtr<Light>? m_Sun;
        public Color m_IndirectSpecularColor = new Color(0f, 0f, 0f, 1f);
        public bool m_UseRadianceAmbientProbe;
        public SphericalHarmonicsL2? m_AmbientProbe;
        public bool m_AmbientProbeInGamma;
        public PPtr<Texture>? m_GeneratedSkyboxReflection;
        public bool IsTruncated { get; private set; }

        public RenderSettings(ObjectReader reader) : base(reader)
        {
            if (TryReadFromTypeTree(reader))
            {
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

            if (!TypeTreeHelper.TryReadType(typeTree, reader, out OrderedDictionary? dict, out var error) || dict == null)
            {
                IsTruncated = true;
                Logger.Warning($"RenderSettings (PathID {m_PathID}): TypeTree read failed ({error}).");
                return true;
            }

            try
            {
                if (TypeTreeHelper.TryExtractBoolean(dict, "m_Fog", out var fog))
                    m_Fog = fog;
                if (TryReadColor(dict, "m_FogColor", out var fogColor))
                    m_FogColor = fogColor;
                if (TypeTreeHelper.TryExtractInt32(dict, "m_FogMode", out var fogMode))
                    m_FogMode = fogMode;
                if (TypeTreeHelper.TryExtractSingle(dict, "m_FogDensity", out var fogDensity))
                    m_FogDensity = fogDensity;
                if (TypeTreeHelper.TryExtractSingle(dict, "m_LinearFogStart", out var fogStart))
                    m_LinearFogStart = fogStart;
                if (TypeTreeHelper.TryExtractSingle(dict, "m_LinearFogEnd", out var fogEnd))
                    m_LinearFogEnd = fogEnd;

                if (TryReadColor(dict, "m_AmbientSkyColor", out var skyColor))
                    m_AmbientSkyColor = skyColor;
                else if (TryReadColor(dict, "m_AmbientLight", out var legacyAmbient))
                    m_AmbientSkyColor = legacyAmbient;

                if (TryReadColor(dict, "m_AmbientEquatorColor", out var eqColor))
                    m_AmbientEquatorColor = eqColor;
                if (TryReadColor(dict, "m_AmbientGroundColor", out var groundColor))
                    m_AmbientGroundColor = groundColor;
                if (TypeTreeHelper.TryExtractSingle(dict, "m_AmbientIntensity", out var ambIntensity))
                    m_AmbientIntensity = ambIntensity;
                if (TypeTreeHelper.TryExtractInt32(dict, "m_AmbientMode", out var ambMode))
                    m_AmbientMode = ambMode;
                if (TryReadColor(dict, "m_SubtractiveShadowColor", out var subShadow))
                    m_SubtractiveShadowColor = subShadow;

                if (TypeTreeHelper.TryExtractPPtr<Material>(dict, "m_SkyboxMaterial", assetsFile, out var skyboxMat))
                    m_SkyboxMaterial = skyboxMat;
                if (TypeTreeHelper.TryExtractSingle(dict, "m_HaloStrength", out var haloStrength))
                    m_HaloStrength = haloStrength;
                if (TypeTreeHelper.TryExtractSingle(dict, "m_FlareStrength", out var flareStrength))
                    m_FlareStrength = flareStrength;
                if (TypeTreeHelper.TryExtractSingle(dict, "m_FlareFadeSpeed", out var flareFadeSpeed))
                    m_FlareFadeSpeed = flareFadeSpeed;
                if (TypeTreeHelper.TryExtractPPtr<Texture>(dict, "m_HaloTexture", assetsFile, out var haloTex))
                    m_HaloTexture = haloTex;
                if (TypeTreeHelper.TryExtractPPtr<Texture>(dict, "m_SpotCookie", assetsFile, out var spotCookie))
                    m_SpotCookie = spotCookie;

                if (TypeTreeHelper.TryExtractInt32(dict, "m_DefaultReflectionMode", out var reflMode))
                    m_DefaultReflectionMode = reflMode;
                if (TypeTreeHelper.TryExtractInt32(dict, "m_DefaultReflectionResolution", out var reflRes))
                    m_DefaultReflectionResolution = reflRes;
                if (TypeTreeHelper.TryExtractInt32(dict, "m_ReflectionBounces", out var reflBounces))
                    m_ReflectionBounces = reflBounces;
                if (TypeTreeHelper.TryExtractSingle(dict, "m_ReflectionIntensity", out var reflIntensity))
                    m_ReflectionIntensity = reflIntensity;

                // Unity 2022.1+ renamed m_CustomReflection -> m_CustomReflectionTexture
                if (TypeTreeHelper.TryExtractPPtr<Texture>(dict, "m_CustomReflectionTexture", assetsFile, out var customReflTex))
                    m_CustomReflection = customReflTex;
                else if (TypeTreeHelper.TryExtractPPtr<Texture>(dict, "m_CustomReflection", assetsFile, out var customRefl))
                    m_CustomReflection = customRefl;

                if (TypeTreeHelper.TryExtractPPtr<Light>(dict, "m_Sun", assetsFile, out var sun))
                    m_Sun = sun;
                if (TryReadColor(dict, "m_IndirectSpecularColor", out var indirectSpec))
                    m_IndirectSpecularColor = indirectSpec;
                if (TypeTreeHelper.TryExtractBoolean(dict, "m_UseRadianceAmbientProbe", out var useRadianceProbe))
                    m_UseRadianceAmbientProbe = useRadianceProbe;

                if (dict.Contains("m_AmbientProbe") && dict["m_AmbientProbe"] is IDictionary probeDict
                    && SphericalHarmonicsL2.TryReadFromTypeTree(probeDict, out var probe))
                {
                    m_AmbientProbe = probe;
                }

                if (dict.Contains("m_AmbientProbeInGamma"))
                {
                    if (dict["m_AmbientProbeInGamma"] is IDictionary gammaDict
                        && SphericalHarmonicsL2.TryReadFromTypeTree(gammaDict, out var gammaProbe))
                    {
                        m_AmbientProbeInGamma = HasNonZeroCoefficient(gammaProbe);
                    }
                    else if (TypeTreeHelper.TryExtractBoolean(dict, "m_AmbientProbeInGamma", out var isGamma))
                    {
                        m_AmbientProbeInGamma = isGamma;
                    }
                }

                if (TypeTreeHelper.TryExtractPPtr<Texture>(dict, "m_GeneratedSkyboxReflection", assetsFile, out var genSkyRefl))
                    m_GeneratedSkyboxReflection = genSkyRefl;

                return true;
            }
            catch (Exception ex) when (ex is EndOfStreamException or OverflowException or InvalidDataException or ArgumentOutOfRangeException)
            {
                IsTruncated = true;
                Logger.Warning($"RenderSettings (PathID {m_PathID}): TypeTree read failed ({ex.GetType().Name}: {ex.Message}).");
                return true;
            }
        }

        private void ReadBinary(ObjectReader reader)
        {
            try
            {
                int pptrSize = reader.m_Version < SerializedFileFormatVersion.Unknown_14 ? 8 : 12;
                bool is5_0OrUp = IsVersionAtLeast(5, 0);
                bool is5_3OrUp = IsVersionAtLeast(5, 3);
                bool player = platform != BuildTarget.NoTarget;

                EnsureRemainingBytes(reader, 1);
                m_Fog = reader.ReadBoolean();
                reader.AlignStream();

                EnsureRemainingBytes(reader, 32); // m_FogColor (16) + m_FogMode (4) + m_FogDensity (4) + m_LinearFogStart (4) + m_LinearFogEnd (4)
                m_FogColor = reader.ReadColor4();
                m_FogMode = reader.ReadInt32();
                m_FogDensity = reader.ReadSingle();
                m_LinearFogStart = reader.ReadSingle();
                m_LinearFogEnd = reader.ReadSingle();

                if (is5_0OrUp)
                {
                    EnsureRemainingBytes(reader, 56); // 3 * Color4 (48) + m_AmbientIntensity (4) + m_AmbientMode (4)
                    m_AmbientSkyColor = reader.ReadColor4();
                    m_AmbientEquatorColor = reader.ReadColor4();
                    m_AmbientGroundColor = reader.ReadColor4();
                    m_AmbientIntensity = reader.ReadSingle();
                    m_AmbientMode = reader.ReadInt32();
                    reader.AlignStream();

                    if (IsVersionAtLeast(5, 6))
                    {
                        EnsureRemainingBytes(reader, 16);
                        m_SubtractiveShadowColor = reader.ReadColor4();
                    }
                }
                else
                {
                    EnsureRemainingBytes(reader, 16);
                    m_AmbientSkyColor = reader.ReadColor4();
                }

                if (RemainingObjectBytes(reader) >= pptrSize)
                {
                    m_SkyboxMaterial = new PPtr<Material>(reader);
                }
                if (RemainingObjectBytes(reader) >= 12)
                {
                    m_HaloStrength = reader.ReadSingle();
                    m_FlareStrength = reader.ReadSingle();
                    m_FlareFadeSpeed = reader.ReadSingle();
                }
                if (RemainingObjectBytes(reader) >= pptrSize)
                {
                    m_HaloTexture = new PPtr<Texture>(reader);
                }
                if (RemainingObjectBytes(reader) >= pptrSize)
                {
                    m_SpotCookie = new PPtr<Texture>(reader);
                }

                if (is5_0OrUp)
                {
                    if (RemainingObjectBytes(reader) >= 16)
                    {
                        m_DefaultReflectionMode = reader.ReadInt32();
                        m_DefaultReflectionResolution = reader.ReadInt32();
                        m_ReflectionBounces = reader.ReadInt32();
                        m_ReflectionIntensity = reader.ReadSingle();
                    }

                    EnsureRemainingBytes(reader, pptrSize);
                    m_CustomReflection = new PPtr<Texture>(reader);
                    bool hasRadianceFlag = IsVersionAtLeast(2018, 1);
                    bool hasIndirectSpecularColor = IsVersionAtLeast(5, 4);
                    int probeBytes = SphericalHarmonicsL2.CoefficientCount * sizeof(float);
                    bool hasSecondProbe = !is5_3OrUp;
                    if (is5_3OrUp && player)
                    {
                        long remaining = RemainingObjectBytes(reader);
                        long expectedTwoProbesRemaining = 2L * probeBytes + pptrSize + pptrSize
                            + (hasIndirectSpecularColor ? 16L : 0L)
                            + (hasRadianceFlag ? 1L : 0L);
                        long delta = remaining - expectedTwoProbesRemaining;
                        if (delta is >= 0 and <= 3)
                        {
                            long probeStart = reader.Position;
                            reader.Position = probeStart + 2L * probeBytes;
                            int genReflFileId = reader.ReadInt32();
                            reader.Position += pptrSize - 4;
                            int sunFileId = reader.ReadInt32();
                            reader.Position = probeStart;
                            hasSecondProbe = IsValidExternalFileId(genReflFileId) && IsValidExternalFileId(sunFileId);
                        }
                    }
                    int probeBlockBytes = (hasSecondProbe ? 2 : 1) * probeBytes + pptrSize;
                    if (player || RemainingObjectBytes(reader) >= probeBlockBytes + pptrSize)
                    {
                        EnsureRemainingBytes(reader, probeBlockBytes);
                        m_AmbientProbe = SphericalHarmonicsL2.ReadBinary(reader);
                        if (hasSecondProbe)
                        {
                            var gammaProbe = SphericalHarmonicsL2.ReadBinary(reader);
                            m_AmbientProbeInGamma = HasNonZeroCoefficient(gammaProbe);
                        }
                        m_GeneratedSkyboxReflection = new PPtr<Texture>(reader);
                    }

                    EnsureRemainingBytes(reader, pptrSize);
                    m_Sun = new PPtr<Light>(reader);
                    // Some editor patch releases and stripped players omit the indirect specular color before the final flag.
                    long expectedWithIndirect = 16L + (hasRadianceFlag ? 1L : 0L);
                    if (hasIndirectSpecularColor
                        && RemainingObjectBytes(reader) >= expectedWithIndirect
                        && (player || RemainingObjectBytes(reader) == expectedWithIndirect))
                    {
                        m_IndirectSpecularColor = reader.ReadColor4();
                    }
                    if (hasRadianceFlag)
                    {
                        EnsureRemainingBytes(reader, 1);
                        m_UseRadianceAmbientProbe = reader.ReadBoolean();
                    }
                }
            }
            catch (Exception ex) when (ex is EndOfStreamException or OverflowException or InvalidDataException or ArgumentOutOfRangeException)
            {
                IsTruncated = true;
                Logger.Warning($"RenderSettings (PathID {m_PathID}): failed to read binary fields ({ex.GetType().Name}: {ex.Message}).");
            }
        }

        private bool IsValidExternalFileId(int fileId) =>
            fileId >= 0 && fileId <= (assetsFile?.m_Externals?.Count ?? 0);

        private static bool HasNonZeroCoefficient(in SphericalHarmonicsL2 probe)
        {
            if (!probe.IsValid)
            {
                return false;
            }

            for (int i = 0; i < SphericalHarmonicsL2.CoefficientCount; i++)
            {
                if (MathF.Abs(probe[i]) > 0f)
                {
                    return true;
                }
            }
            return false;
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

        private static bool TryReadColor(IDictionary dict, string key, out Color value)
        {
            value = default;
            if (!dict.Contains(key) || dict[key] is not IDictionary c)
            {
                return false;
            }

            TryReadSingle(c, "r", out float r);
            TryReadSingle(c, "g", out float g);
            TryReadSingle(c, "b", out float b);
            if (!TryReadSingle(c, "a", out float a))
            {
                a = 1f;
            }
            value = new Color(r, g, b, a);
            return true;
        }

        private static bool TryReadSingle(IDictionary dict, string key, out float value)
        {
            value = 0f;
            if (!dict.Contains(key) || dict[key] is not IConvertible convertible)
            {
                return false;
            }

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

        private static void EnsureRemainingBytes(ObjectReader reader, long required)
        {
            long remaining = RemainingObjectBytes(reader);
            if (remaining < required)
            {
                throw new EndOfStreamException($"RenderSettings requires {required} bytes, but only {remaining} remain.");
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

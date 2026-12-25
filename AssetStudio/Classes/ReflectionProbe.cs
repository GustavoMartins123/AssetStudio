#nullable enable
using System;
using System.Collections;
using System.Collections.Specialized;
using System.Globalization;
using System.IO;

namespace AssetStudio
{
    public sealed class ReflectionProbe : Behaviour
    {
        public int m_Type;
        public int m_Mode; // 0=Baked, 1=Realtime, 2=Custom
        public int m_RefreshMode;
        public int m_TimeSlicingMode;
        public int m_Resolution = 128;
        public int m_UpdateFrequency;
        public Vector3 m_BoxSize = new Vector3(10f, 10f, 10f);
        public Vector3 m_BoxOffset = Vector3.Zero;
        public float m_NearClip = 0.3f;
        public float m_FarClip = 1000f;
        public float m_ShadowDistance = 100f;
        public uint m_ClearFlags = 1;
        public Color m_BackGroundColor = new Color(0.192f, 0.301f, 0.474f, 0f);
        public uint m_CullingMask = uint.MaxValue;
        public float m_IntensityMultiplier = 1f;
        public float m_BlendDistance = 1f;
        public bool m_HDR = true;
        public bool m_BoxProjection;
        public bool m_RenderDynamicObjects;
        public bool m_UseOcclusionCulling = true;
        public int m_Importance = 1;
        public PPtr<Texture>? m_CustomBakedTexture;
        public PPtr<Texture>? m_BakedTexture;
        public bool IsTruncated { get; private set; }

        public bool Enabled => m_Enabled != 0;

        public ReflectionProbe(ObjectReader reader) : base(reader)
        {
            if (TryReadFromTypeTree(reader))
            {
                return;
            }

            ReadBinaryFallback(reader);
        }

        private bool TryReadFromTypeTree(ObjectReader reader)
        {
            var typeTree = serializedType?.m_Type;
            if (typeTree?.m_Nodes == null || typeTree.m_Nodes.Count == 0)
            {
                return false;
            }

            var savedPosition = reader.Position;
            if (!TypeTreeHelper.TryReadType(typeTree, reader, out OrderedDictionary? dict, out _) || dict == null)
            {
                reader.Position = savedPosition;
                return false;
            }

            try
            {
                if (TypeTreeHelper.TryExtractByte(dict, "m_Enabled", out var enabled))
                    m_Enabled = enabled;
                if (TypeTreeHelper.TryExtractInt32(dict, "m_Type", out var typeVal))
                    m_Type = typeVal;
                if (TypeTreeHelper.TryExtractInt32(dict, "m_Mode", out var mode))
                    m_Mode = mode;
                if (TypeTreeHelper.TryExtractInt32(dict, "m_RefreshMode", out var refreshMode))
                    m_RefreshMode = refreshMode;
                if (TypeTreeHelper.TryExtractInt32(dict, "m_TimeSlicingMode", out var timeSlicing))
                    m_TimeSlicingMode = timeSlicing;
                if (TypeTreeHelper.TryExtractInt32(dict, "m_Resolution", out var resolution))
                    m_Resolution = resolution;
                if (TypeTreeHelper.TryExtractInt32(dict, "m_UpdateFrequency", out var updateFreq))
                    m_UpdateFrequency = updateFreq;
                if (TypeTreeHelper.TryExtractVector3(dict, "m_BoxSize", out var boxSize))
                    m_BoxSize = boxSize;
                if (TypeTreeHelper.TryExtractVector3(dict, "m_BoxOffset", out var boxOffset))
                    m_BoxOffset = boxOffset;
                if (TypeTreeHelper.TryExtractSingle(dict, "m_NearClip", out var nearClip))
                    m_NearClip = nearClip;
                if (TypeTreeHelper.TryExtractSingle(dict, "m_FarClip", out var farClip))
                    m_FarClip = farClip;
                if (TypeTreeHelper.TryExtractSingle(dict, "m_ShadowDistance", out var shadowDist))
                    m_ShadowDistance = shadowDist;
                if (TypeTreeHelper.TryExtractUInt32(dict, "m_ClearFlags", out var clearFlags))
                    m_ClearFlags = clearFlags;
                if (TryReadColor(dict, "m_BackGroundColor", out var bgColor))
                    m_BackGroundColor = bgColor;
                if (TryReadBitField(dict, "m_CullingMask", out var cullingMask))
                    m_CullingMask = cullingMask;
                if (TypeTreeHelper.TryExtractSingle(dict, "m_IntensityMultiplier", out var intensity))
                    m_IntensityMultiplier = intensity;
                if (TypeTreeHelper.TryExtractSingle(dict, "m_BlendDistance", out var blendDist))
                    m_BlendDistance = blendDist;
                if (TypeTreeHelper.TryExtractBoolean(dict, "m_HDR", out var hdr))
                    m_HDR = hdr;
                if (TypeTreeHelper.TryExtractBoolean(dict, "m_BoxProjection", out var boxProj))
                    m_BoxProjection = boxProj;
                if (TypeTreeHelper.TryExtractBoolean(dict, "m_RenderDynamicObjects", out var renderDyn))
                    m_RenderDynamicObjects = renderDyn;
                if (TypeTreeHelper.TryExtractBoolean(dict, "m_UseOcclusionCulling", out var occCull))
                    m_UseOcclusionCulling = occCull;
                if (TypeTreeHelper.TryExtractInt32(dict, "m_Importance", out var importance))
                    m_Importance = importance;
                if (TypeTreeHelper.TryExtractPPtr<Texture>(dict, "m_CustomBakedTexture", assetsFile, out var customTex))
                    m_CustomBakedTexture = customTex;
                if (TypeTreeHelper.TryExtractPPtr<Texture>(dict, "m_BakedTexture", assetsFile, out var bakedTex))
                    m_BakedTexture = bakedTex;

                return true;
            }
            catch (Exception ex) when (ex is EndOfStreamException or OverflowException or InvalidDataException or ArgumentOutOfRangeException)
            {
                IsTruncated = true;
                Logger.Warning($"ReflectionProbe (PathID {m_PathID}): TypeTree read failed ({ex.GetType().Name}: {ex.Message}).");
                return true;
            }
        }

        private void ReadBinaryFallback(ObjectReader reader)
        {
            try
            {
                int pptrSize = reader.m_Version < SerializedFileFormatVersion.Unknown_14 ? 8 : 12;
                bool is5_2OrUp = IsVersionAtLeast(5, 2);

                EnsureRemainingBytes(reader, 24);
                m_Type = reader.ReadInt32();
                m_Mode = reader.ReadInt32();
                m_RefreshMode = reader.ReadInt32();
                m_TimeSlicingMode = reader.ReadInt32();
                m_Resolution = reader.ReadInt32();
                m_UpdateFrequency = reader.ReadInt32();

                EnsureRemainingBytes(reader, 24);
                m_BoxSize = reader.ReadVector3();
                m_BoxOffset = reader.ReadVector3();

                EnsureRemainingBytes(reader, 36); // NearClip(4)+FarClip(4)+ShadowDist(4)+ClearFlags(4)+BackGroundColor(16)+CullingMask(4)
                m_NearClip = reader.ReadSingle();
                m_FarClip = reader.ReadSingle();
                m_ShadowDistance = reader.ReadSingle();
                m_ClearFlags = reader.ReadUInt32();
                m_BackGroundColor = reader.ReadColor4();
                m_CullingMask = reader.ReadUInt32();

                if (RemainingObjectBytes(reader) >= 4)
                {
                    m_IntensityMultiplier = reader.ReadSingle();
                }

                if (is5_2OrUp && RemainingObjectBytes(reader) >= 4)
                {
                    m_BlendDistance = reader.ReadSingle();
                }

                if (RemainingObjectBytes(reader) >= 4)
                {
                    m_HDR = reader.ReadBoolean();
                    m_BoxProjection = reader.ReadBoolean();
                    m_RenderDynamicObjects = reader.ReadBoolean();
                    m_UseOcclusionCulling = reader.ReadBoolean();
                    reader.AlignStream();
                }

                if (RemainingObjectBytes(reader) >= 4)
                {
                    m_Importance = reader.ReadInt32();
                }

                if (RemainingObjectBytes(reader) >= pptrSize)
                {
                    m_CustomBakedTexture = new PPtr<Texture>(reader);
                }

                if (RemainingObjectBytes(reader) >= pptrSize)
                {
                    m_BakedTexture = new PPtr<Texture>(reader);
                }
            }
            catch (Exception ex) when (ex is EndOfStreamException or OverflowException or InvalidDataException or ArgumentOutOfRangeException)
            {
                IsTruncated = true;
                Logger.Warning($"ReflectionProbe (PathID {m_PathID}): failed to read binary fields ({ex.GetType().Name}: {ex.Message}).");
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
                throw new EndOfStreamException($"ReflectionProbe requires {required} bytes, but only {remaining} remain.");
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

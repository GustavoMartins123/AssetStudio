using System;
using System.Collections;
using System.IO;

namespace AssetStudio
{
    public sealed class Camera : Behaviour
    {
        public uint m_ClearFlags = 1;
        public Color m_BackGroundColor = new Color(0.19215687f, 0.3019608f, 0.4745098f, 0f);
        public int m_ProjectionMatrixMode;
        public int m_GateFitMode = 2;
        public Vector2 m_SensorSize = new Vector2(36f, 24f);
        public Vector2 m_LensShift;
        public int m_Iso { get; set; } = 200;
        public float m_ShutterSpeed { get; set; } = 0.005f;
        public float m_Aperture { get; set; } = 16f;
        public float m_FocusDistance { get; set; } = 10f;
        public int m_BladeCount { get; set; } = 5;
        public Vector2 m_Curvature { get; set; } = new Vector2(2f, 11f);
        public float m_BarrelClipping { get; set; } = 0.25f;
        public float m_Anamorphism { get; set; }
        public bool HasSerializedPhysicalExposure { get; private set; }
        public float m_FocalLength = 50f;
        public Vector4 m_NormalizedViewPortRect = new Vector4(0f, 0f, 1f, 1f);
        public float m_NearClipPlane = 0.3f;
        public float m_FarClipPlane = 1000f;
        public float m_FieldOfView = 60f;
        public bool m_Orthographic;
        public float m_OrthographicSize = 5f;
        public float m_Depth;
        public uint m_CullingMask = uint.MaxValue;
        public int m_RenderingPath = -1;
        public PPtr<Texture>? m_TargetTexture;
        public int m_TargetDisplay;
        public int m_TargetEye = 3;
        public bool m_HDR = true;
        public bool m_AllowMSAA = true;
        public bool m_AllowDynamicResolution;
        public bool m_ForceIntoRT;
        public bool m_OcclusionCulling = true;
        public bool HasSerializedRenderingPath { get; private set; }
        public bool HasSerializedTargetTexture { get; private set; }
        public bool HasSerializedTargetDisplay { get; private set; }
        public bool HasSerializedTargetEye { get; private set; }
        public bool HasSerializedHdr { get; private set; }
        public bool HasSerializedMsaa { get; private set; }
        public bool HasSerializedAllowDynamicResolution { get; private set; }
        public bool HasSerializedForceIntoRt { get; private set; }
        public bool HasSerializedOcclusionCulling { get; private set; }
        public bool HasSerializedCameraFlags =>
            HasSerializedHdr
            || HasSerializedMsaa
            || HasSerializedAllowDynamicResolution
            || HasSerializedForceIntoRt
            || HasSerializedOcclusionCulling;
        public bool HasTargetTexture => m_TargetTexture != null && m_TargetTexture.m_PathID != 0;
        public int TargetTextureFileId => m_TargetTexture?.m_FileID ?? 0;
        public long TargetTexturePathId => m_TargetTexture?.m_PathID ?? 0L;
        public bool m_AllowHDR => m_HDR;
        public bool IsTruncated { get; private set; }

        public bool Enabled => m_Enabled != 0;

        public Camera(ObjectReader reader) : base(reader)
        {
            if (TryReadFromTypeTree(reader))
            {
                return;
            }

            try
            {
                EnsureRemainingBytes(reader, 20); // m_ClearFlags (4) + m_BackGroundColor (16)
                m_ClearFlags = reader.ReadUInt32();
                m_BackGroundColor = reader.ReadColor4();

                bool is2018_2OrUp = IsVersionAtLeast(2018, 2);
                bool is2019_1OrUp = IsVersionAtLeast(2019, 1);
                bool is2022_2OrUp = IsVersionAtLeast(2022, 2);

                if (is2018_2OrUp)
                {
                    EnsureRemainingBytes(reader, 4);
                    m_ProjectionMatrixMode = reader.ReadInt32();
                }

                if (is2019_1OrUp)
                {
                    EnsureRemainingBytes(reader, 4);
                    m_GateFitMode = reader.ReadInt32();
                    if (platform == BuildTarget.NoTarget)
                    {
                        EnsureRemainingBytes(reader, 4);
                        _ = reader.ReadInt32(); // m_FOVAxisMode (editor-only)
                    }
                }

                if (is2022_2OrUp)
                {
                    EnsureRemainingBytes(reader, 56);
                    m_Iso = reader.ReadInt32();
                    m_ShutterSpeed = reader.ReadSingle();
                    m_Aperture = reader.ReadSingle();
                    m_FocusDistance = reader.ReadSingle();
                    m_FocalLength = reader.ReadSingle();
                    m_BladeCount = reader.ReadInt32();
                    m_Curvature = reader.ReadVector2();
                    m_BarrelClipping = reader.ReadSingle();
                    m_Anamorphism = reader.ReadSingle();
                    m_SensorSize = reader.ReadVector2();
                    m_LensShift = reader.ReadVector2();
                    HasSerializedPhysicalExposure = true;
                }
                else if (is2018_2OrUp)
                {
                    EnsureRemainingBytes(reader, 20);
                    m_SensorSize = reader.ReadVector2();
                    m_LensShift = reader.ReadVector2();
                    m_FocalLength = reader.ReadSingle();
                }

                // Core projection & clipping block (consistent across Unity 3.x–6000.x)
                EnsureRemainingBytes(reader, 40);
                m_NormalizedViewPortRect = reader.ReadVector4();
                m_NearClipPlane = reader.ReadSingle();
                m_FarClipPlane = reader.ReadSingle();
                m_FieldOfView = reader.ReadSingle();
                m_Orthographic = reader.ReadBoolean();
                reader.AlignStream();
                m_OrthographicSize = reader.ReadSingle();
                m_Depth = reader.ReadSingle();

                if (RemainingObjectBytes(reader) >= 4)
                {
                    m_CullingMask = reader.ReadUInt32();
                }

                if (RemainingObjectBytes(reader) >= 4)
                {
                    m_RenderingPath = reader.ReadInt32();
                    HasSerializedRenderingPath = true;
                }

                ReadBinaryTail(reader);
            }
            catch (Exception ex) when (ex is EndOfStreamException or OverflowException or InvalidDataException or ArgumentOutOfRangeException)
            {
                IsTruncated = true;
                Logger.Warning($"Camera (PathID {m_PathID}): failed to read fields ({ex.GetType().Name}: {ex.Message}).");
            }
        }

        private bool TryReadFromTypeTree(ObjectReader reader)
        {
            var typeTree = serializedType?.m_Type;
            if (typeTree?.m_Nodes == null || typeTree.m_Nodes.Count == 0)
            {
                return false;
            }

            var savedPosition = reader.Position;
            try
            {
                var dict = TypeTreeHelper.ReadType(typeTree, reader);
                if (dict == null)
                {
                    reader.Position = savedPosition;
                    return false;
                }

                if (TryReadByte(dict, "m_Enabled", out var enabledByte))
                {
                    m_Enabled = enabledByte;
                }

                if (TryReadUInt(dict, "m_ClearFlags", out var clearFlags))
                {
                    m_ClearFlags = clearFlags;
                }

                if (TryReadColor(dict, "m_BackGroundColor", out var bgColor))
                {
                    m_BackGroundColor = bgColor;
                }

                if (TryReadInt(dict, "m_projectionMatrixMode", out var projMode))
                {
                    m_ProjectionMatrixMode = projMode;
                }

                if (TryReadInt(dict, "m_GateFitMode", out var gateFit))
                {
                    m_GateFitMode = gateFit;
                }

                if (TryReadVector2(dict, "m_SensorSize", out var sensorSize))
                {
                    m_SensorSize = sensorSize;
                }

                if (TryReadVector2(dict, "m_LensShift", out var lensShift))
                {
                    m_LensShift = lensShift;
                }

                bool hasIso = TryReadInt(dict, "m_Iso", out var iso);
                if (hasIso)
                {
                    m_Iso = iso;
                }

                bool hasShutterSpeed = TryReadFloat(dict, "m_ShutterSpeed", out var shutterSpeed);
                if (hasShutterSpeed)
                {
                    m_ShutterSpeed = shutterSpeed;
                }

                bool hasAperture = TryReadFloat(dict, "m_Aperture", out var aperture);
                if (hasAperture)
                {
                    m_Aperture = aperture;
                }

                HasSerializedPhysicalExposure = hasIso || hasShutterSpeed || hasAperture;

                if (TryReadFloat(dict, "m_FocusDistance", out var focusDistance))
                {
                    m_FocusDistance = focusDistance;
                }

                if (TryReadFloat(dict, "m_FocalLength", out var focalLength))
                {
                    m_FocalLength = focalLength;
                }

                if (TryReadInt(dict, "m_BladeCount", out var bladeCount))
                {
                    m_BladeCount = bladeCount;
                }

                if (TryReadVector2(dict, "m_Curvature", out var curvature))
                {
                    m_Curvature = curvature;
                }

                if (TryReadFloat(dict, "m_BarrelClipping", out var barrelClipping))
                {
                    m_BarrelClipping = barrelClipping;
                }

                if (TryReadFloat(dict, "m_Anamorphism", out var anamorphism))
                {
                    m_Anamorphism = anamorphism;
                }

                if (TryReadRect(dict, "m_NormalizedViewPortRect", out var viewport))
                {
                    m_NormalizedViewPortRect = viewport;
                }

                if (TryReadFloat(dict, "near clip plane", out var nearClip))
                {
                    m_NearClipPlane = nearClip;
                }

                if (TryReadFloat(dict, "far clip plane", out var farClip))
                {
                    m_FarClipPlane = farClip;
                }

                if (TryReadFloat(dict, "field of view", out var fov))
                {
                    m_FieldOfView = fov;
                }

                if (TryReadBool(dict, "orthographic", out var ortho))
                {
                    m_Orthographic = ortho;
                }

                if (TryReadFloat(dict, "orthographic size", out var orthoSize))
                {
                    m_OrthographicSize = orthoSize;
                }

                if (TryReadFloat(dict, "m_Depth", out var depth))
                {
                    m_Depth = depth;
                }

                if (dict.Contains("m_CullingMask"))
                {
                    if (dict["m_CullingMask"] is IDictionary maskDict && TryReadUInt(maskDict, "m_Bits", out var bits))
                    {
                        m_CullingMask = bits;
                    }
                    else if (TryReadUInt(dict, "m_CullingMask", out var rawMask))
                    {
                        m_CullingMask = rawMask;
                    }
                }

                if (TryReadInt(dict, "m_RenderingPath", out var renderingPath))
                {
                    m_RenderingPath = renderingPath;
                    HasSerializedRenderingPath = true;
                }

                if (TypeTreeHelper.TryExtractPPtr<Texture>(dict, "m_TargetTexture", assetsFile, out var targetTexture))
                {
                    m_TargetTexture = targetTexture;
                    HasSerializedTargetTexture = true;
                }

                if (TryReadDisplayIndex(dict, "m_TargetDisplay", out var targetDisplay))
                {
                    m_TargetDisplay = targetDisplay;
                    HasSerializedTargetDisplay = true;
                }

                if (TryReadInt(dict, "m_TargetEye", out var targetEye))
                {
                    m_TargetEye = targetEye;
                    HasSerializedTargetEye = true;
                }

                if (TryReadBool(dict, "m_HDR", out var hdr) || TryReadBool(dict, "m_AllowHDR", out hdr))
                {
                    m_HDR = hdr;
                    HasSerializedHdr = true;
                }

                if (TryReadBool(dict, "m_AllowMSAA", out var allowMsaa))
                {
                    m_AllowMSAA = allowMsaa;
                    HasSerializedMsaa = true;
                }

                if (TryReadBool(dict, "m_AllowDynamicResolution", out var allowDynamicResolution))
                {
                    m_AllowDynamicResolution = allowDynamicResolution;
                    HasSerializedAllowDynamicResolution = true;
                }

                if (TryReadBool(dict, "m_ForceIntoRT", out var forceIntoRt))
                {
                    m_ForceIntoRT = forceIntoRt;
                    HasSerializedForceIntoRt = true;
                }

                if (TryReadBool(dict, "m_OcclusionCulling", out var occlusionCulling))
                {
                    m_OcclusionCulling = occlusionCulling;
                    HasSerializedOcclusionCulling = true;
                }

                return true;
            }
            catch (Exception ex) when (ex is EndOfStreamException or OverflowException or InvalidDataException or ArgumentOutOfRangeException)
            {
                IsTruncated = true;
                Logger.Warning($"Camera (PathID {m_PathID}): TypeTree read failed ({ex.GetType().Name}: {ex.Message}).");
                return true;
            }
        }

        private void ReadBinaryTail(ObjectReader reader)
        {
            int pptrSize = reader.m_Version < SerializedFileFormatVersion.Unknown_14 ? 8 : 12;
            if (RemainingObjectBytes(reader) < pptrSize)
            {
                return;
            }

            m_TargetTexture = new PPtr<Texture>(reader);
            HasSerializedTargetTexture = true;

            if (IsVersionAtLeast(5, 3))
            {
                if (RemainingObjectBytes(reader) < 4)
                {
                    return;
                }
                m_TargetDisplay = reader.ReadInt32();
                HasSerializedTargetDisplay = true;

                if (RemainingObjectBytes(reader) < 4)
                {
                    return;
                }
                m_TargetEye = reader.ReadInt32();
                HasSerializedTargetEye = true;
            }
            else if (IsVersionAtLeast(4, 5))
            {
                if (RemainingObjectBytes(reader) < 4)
                {
                    return;
                }
                uint rawDisplay = reader.ReadUInt32();
                m_TargetDisplay = rawDisplay > int.MaxValue ? int.MaxValue : (int)rawDisplay;
                HasSerializedTargetDisplay = true;
            }

            if (IsVersionAtLeast(3, 5))
            {
                if (RemainingObjectBytes(reader) < 1)
                {
                    return;
                }
                m_HDR = reader.ReadBoolean();
                HasSerializedHdr = true;
            }

            if (IsVersionAtLeast(5, 6))
            {
                if (RemainingObjectBytes(reader) < 1)
                {
                    return;
                }
                m_AllowMSAA = reader.ReadBoolean();
                HasSerializedMsaa = true;
            }

            if (IsVersionAtLeast(2017, 3))
            {
                if (RemainingObjectBytes(reader) < 1)
                {
                    return;
                }
                m_AllowDynamicResolution = reader.ReadBoolean();
                HasSerializedAllowDynamicResolution = true;
            }

            if (IsVersionAtLeast(5, 6))
            {
                if (RemainingObjectBytes(reader) < 1)
                {
                    return;
                }
                m_ForceIntoRT = reader.ReadBoolean();
                HasSerializedForceIntoRt = true;
            }

            if (IsVersionAtLeast(4, 3))
            {
                if (RemainingObjectBytes(reader) < 1)
                {
                    return;
                }
                m_OcclusionCulling = reader.ReadBoolean();
                HasSerializedOcclusionCulling = true;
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

        private static bool TryReadVector2(IDictionary dict, string key, out Vector2 value)
        {
            value = Vector2.Zero;
            if (!dict.Contains(key) || dict[key] is not IDictionary v)
            {
                return false;
            }

            TryReadFloat(v, "x", out float x);
            TryReadFloat(v, "y", out float y);
            value = new Vector2(x, y);
            return true;
        }

        private static bool TryReadRect(IDictionary dict, string key, out Vector4 value)
        {
            value = new Vector4(0f, 0f, 1f, 1f);
            if (!dict.Contains(key) || dict[key] is not IDictionary r)
            {
                return false;
            }

            TryReadFloat(r, "x", out float x);
            TryReadFloat(r, "y", out float y);
            TryReadFloat(r, "width", out float w);
            TryReadFloat(r, "height", out float h);
            value = new Vector4(x, y, w, h);
            return true;
        }

        private static bool TryReadFloat(IDictionary dict, string key, out float value)
        {
            value = 0f;
            if (!dict.Contains(key) || dict[key] is not IConvertible convertible) return false;
            try
            {
                value = Convert.ToSingle(convertible);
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
                value = Convert.ToInt32(convertible);
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static bool TryReadDisplayIndex(IDictionary dict, string key, out int value)
        {
            value = 0;
            if (!dict.Contains(key) || dict[key] is not IConvertible convertible) return false;
            try
            {
                long raw = Convert.ToInt64(convertible);
                value = raw > int.MaxValue ? int.MaxValue : raw < int.MinValue ? int.MinValue : (int)raw;
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static bool TryReadUInt(IDictionary dict, string key, out uint value)
        {
            value = 0;
            if (!dict.Contains(key) || dict[key] is not IConvertible convertible) return false;
            try
            {
                value = unchecked((uint)Convert.ToInt64(convertible));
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
                value = Convert.ToByte(convertible);
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static bool TryReadBool(IDictionary dict, string key, out bool value)
        {
            value = false;
            if (!dict.Contains(key) || dict[key] is not IConvertible convertible) return false;
            try
            {
                value = Convert.ToBoolean(convertible);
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
                throw new EndOfStreamException($"Camera requires {required} bytes, but only {RemainingObjectBytes(reader)} remain.");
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

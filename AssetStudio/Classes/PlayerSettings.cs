using System;
using System.Collections;
using System.Collections.Specialized;
using System.Globalization;
using System.IO;

namespace AssetStudio
{
    public sealed class PlayerSettings : Object
    {
        public string companyName = string.Empty;
        public string productName = string.Empty;
        public int m_ActiveColorSpace = -1;
        public bool HasSerializedColorSpace { get; private set; }
        public int defaultScreenWidth;
        public int defaultScreenHeight;
        public bool HasSerializedScreenResolution { get; private set; }
        public bool m_GraphicsJobs;
        public bool HasSerializedGraphicsJobs { get; private set; }
        public bool m_UseHDRDisplay;
        public bool HasSerializedUseHdrDisplay { get; private set; }
        public bool IsTruncated { get; private set; }

        public BuildTarget TargetPlatform => platform;

        public string ActiveColorSpaceName => m_ActiveColorSpace switch
        {
            0 => "Gamma",
            1 => "Linear",
            _ => "Unknown"
        };

        public PlayerSettings(ObjectReader reader) : base(reader)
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

            long savedPosition = reader.Position;
            if (!TypeTreeHelper.TryReadType(typeTree, reader, out OrderedDictionary? dict, out var error) || dict == null)
            {
                reader.Position = savedPosition;
                Logger.Warning($"PlayerSettings (PathID {m_PathID}): TypeTree read failed ({error}); attempting binary fallback.");
                return false;
            }

            try
            {
                if (TryReadString(dict, "companyName", out var parsedCompany))
                {
                    companyName = parsedCompany;
                }

                if (TryReadString(dict, "productName", out var parsedProduct))
                {
                    productName = parsedProduct;
                }

                if (TypeTreeHelper.TryExtractInt32(dict, "m_ActiveColorSpace", out var colorSpace))
                {
                    m_ActiveColorSpace = colorSpace;
                    HasSerializedColorSpace = true;
                }

                bool hasWidth = TypeTreeHelper.TryExtractInt32(dict, "defaultScreenWidth", out var width);
                bool hasHeight = TypeTreeHelper.TryExtractInt32(dict, "defaultScreenHeight", out var height);
                if (hasWidth)
                {
                    defaultScreenWidth = width;
                }
                if (hasHeight)
                {
                    defaultScreenHeight = height;
                }
                if (hasWidth || hasHeight)
                {
                    HasSerializedScreenResolution = true;
                }

                if (TryReadFlag(dict, "m_GraphicsJobs", out var graphicsJobs))
                {
                    m_GraphicsJobs = graphicsJobs;
                    HasSerializedGraphicsJobs = true;
                }

                if (TryReadFlag(dict, "m_UseHDRDisplay", out var useHdrDisplay))
                {
                    m_UseHDRDisplay = useHdrDisplay;
                    HasSerializedUseHdrDisplay = true;
                }

                return true;
            }
            catch (Exception ex) when (ex is EndOfStreamException or OverflowException or InvalidDataException or ArgumentOutOfRangeException)
            {
                IsTruncated = true;
                Logger.Warning($"PlayerSettings (PathID {m_PathID}): TypeTree field extraction failed ({ex.GetType().Name}: {ex.Message}).");
                return true;
            }
        }

        private void ReadBinary(ObjectReader reader)
        {
            try
            {
                if (IsVersionAtLeast(5, 4))
                {
                    EnsureRemainingBytes(reader, 16);
                    _ = reader.ReadBytes(16); // productGUID
                }

                EnsureRemainingBytes(reader, 1);
                _ = reader.ReadBoolean(); // AndroidProfiler
                reader.AlignStream();

                EnsureRemainingBytes(reader, 8);
                _ = reader.ReadInt32(); // defaultScreenOrientation
                _ = reader.ReadInt32(); // targetDevice

                if (!IsVersionAtLeast(5, 3))
                {
                    if (!IsVersionAtLeast(5, 0))
                    {
                        EnsureRemainingBytes(reader, 4);
                        _ = reader.ReadInt32(); // targetPlatform / targetGlesGraphics
                        if (IsVersionAtLeast(4, 6))
                        {
                            EnsureRemainingBytes(reader, 4);
                            _ = reader.ReadInt32(); // targetIOSGraphics
                        }
                    }

                    EnsureRemainingBytes(reader, 4);
                    _ = reader.ReadInt32(); // targetResolution
                }
                else
                {
                    EnsureRemainingBytes(reader, 1);
                    _ = reader.ReadBoolean(); // useOnDemandResources
                    reader.AlignStream();
                }

                if (IsVersionAtLeast(3, 5))
                {
                    EnsureRemainingBytes(reader, 4);
                    _ = reader.ReadInt32(); // accelerometerFrequency
                }

                if (RemainingObjectBytes(reader) >= 4)
                {
                    companyName = reader.ReadAlignedString();
                }
                if (RemainingObjectBytes(reader) >= 4)
                {
                    productName = reader.ReadAlignedString();
                }

                TryReadBinaryRenderingMetadata(reader);
            }
            catch (Exception ex) when (ex is EndOfStreamException or OverflowException or InvalidDataException or ArgumentOutOfRangeException)
            {
                IsTruncated = true;
                Logger.Warning($"PlayerSettings (PathID {m_PathID}): failed to read binary fields ({ex.GetType().Name}: {ex.Message}).");
            }
        }

        private void TryReadBinaryRenderingMetadata(ObjectReader reader)
        {
            int pptrSize = reader.m_Version < SerializedFileFormatVersion.Unknown_14 ? 8 : 12;
            long savedPosition = reader.Position;

            if (!IsVersionAtLeast(5, 5))
            {
                TryReadLegacyBinaryRenderingMetadata(reader, pptrSize, savedPosition);
                return;
            }

            try
            {
                // defaultCursor (PPtr) + cursorHotspot (Vec2) + m_SplashScreenBackgroundColor (Color4)
                long prefixBytes = pptrSize + 8 + 16;
                if (RemainingObjectBytes(reader) < prefixBytes + 4 + 32 + 32 + 4)
                {
                    return;
                }

                int cursorFileId = reader.ReadInt32();
                if (!IsValidFileId(cursorFileId))
                {
                    reader.Position = savedPosition;
                    return;
                }
                reader.Position += pptrSize - 4;
                reader.Position += 8 + 16;

                byte showUnitySplash = reader.ReadByte();
                byte showUnityLogo = reader.ReadByte();
                if (showUnitySplash > 1 || showUnityLogo > 1)
                {
                    reader.Position = savedPosition;
                    return;
                }
                reader.AlignStream();

                float overlayOpacity = reader.ReadSingle();
                int splashAnim = reader.ReadInt32();
                int splashLogoStyle = reader.ReadInt32();
                int splashDrawMode = reader.ReadInt32();
                float bgAnimZoom = reader.ReadSingle();
                float logoAnimZoom = reader.ReadSingle();
                float landscapeAspect = reader.ReadSingle();
                float portraitAspect = reader.ReadSingle();

                if (!float.IsFinite(overlayOpacity) || overlayOpacity < 0f || overlayOpacity > 1f
                    || splashAnim is < 0 or > 2
                    || splashLogoStyle is < 0 or > 1
                    || splashDrawMode is < 0 or > 1
                    || !float.IsFinite(bgAnimZoom) || bgAnimZoom < 0f
                    || !float.IsFinite(logoAnimZoom) || logoAnimZoom < 0f
                    || !float.IsFinite(landscapeAspect) || landscapeAspect < 0f
                    || !float.IsFinite(portraitAspect) || portraitAspect < 0f)
                {
                    reader.Position = savedPosition;
                    return;
                }

                // m_SplashScreenBackgroundLandscapeUvs (Rectf) + m_SplashScreenBackgroundPortraitUvs (Rectf)
                reader.Position += 32;

                int logoCount = reader.ReadInt32();
                long logoEntrySize = pptrSize + 4;
                if (logoCount < 0 || (long)logoCount * logoEntrySize > RemainingObjectBytes(reader))
                {
                    reader.Position = savedPosition;
                    return;
                }

                for (int i = 0; i < logoCount; i++)
                {
                    int logoFileId = reader.ReadInt32();
                    if (!IsValidFileId(logoFileId))
                    {
                        reader.Position = savedPosition;
                        return;
                    }
                    reader.Position += pptrSize - 4;
                    float duration = reader.ReadSingle();
                    if (!float.IsFinite(duration) || duration < 0f)
                    {
                        reader.Position = savedPosition;
                        return;
                    }
                }

                // Unity Release PlayerSettings serializes splash/VR/holographic PPtrs after m_SplashScreenLogos:
                // - Unity 5.5 - 2017.1: m_VirtualRealitySplashScreen, m_HolographicTrackingLossScreen (2 PPtrs)
                // - Unity 2017.2 - 2021.x: + m_SplashScreenBackgroundLandscape, m_SplashScreenBackgroundPortrait (4 PPtrs)
                // - Unity 2022.1 - 6000.x: + m_UnitySplashLogo (5 PPtrs); probe further valid PPtrs for future versions.
                long afterLogosPosition = reader.Position;
                ReadOnlySpan<int> candidatePptrCounts = IsVersionAtLeast(2022, 1)
                    ? [5, 4, 3, 2]
                    : IsVersionAtLeast(2017, 2)
                        ? [4, 5, 3, 2]
                        : [2, 3, 4];

                for (int c = 0; c < candidatePptrCounts.Length; c++)
                {
                    if (TryReadBinaryDisplayAndColorSpace(
                            reader,
                            afterLogosPosition,
                            pptrSize,
                            candidatePptrCounts[c],
                            out int width,
                            out int height,
                            out int activeColorSpace))
                    {
                        defaultScreenWidth = width;
                        defaultScreenHeight = height;
                        HasSerializedScreenResolution = true;
                        m_ActiveColorSpace = activeColorSpace;
                        HasSerializedColorSpace = true;
                        return;
                    }
                }

                long remainingAfterLogos = (long)reader.byteSize - (afterLogosPosition - reader.byteStart);
                if (reader.BaseStream.CanSeek)
                {
                    remainingAfterLogos = Math.Min(remainingAfterLogos, reader.BaseStream.Length - afterLogosPosition);
                }
                int maxPptrs = (int)Math.Max(0, (remainingAfterLogos - 24) / pptrSize);
                for (int pptrCount = 2; pptrCount <= maxPptrs; pptrCount++)
                {
                    bool alreadyChecked = false;
                    for (int c = 0; c < candidatePptrCounts.Length; c++)
                    {
                        if (candidatePptrCounts[c] == pptrCount)
                        {
                            alreadyChecked = true;
                            break;
                        }
                    }
                    if (alreadyChecked)
                    {
                        continue;
                    }
                    if (!HasValidTrailingPptrPrefix(reader, afterLogosPosition, pptrSize, pptrCount))
                    {
                        break;
                    }
                    if (TryReadBinaryDisplayAndColorSpace(
                            reader,
                            afterLogosPosition,
                            pptrSize,
                            pptrCount,
                            out int width,
                            out int height,
                            out int activeColorSpace,
                            requireStrictAnchor: true))
                    {
                        defaultScreenWidth = width;
                        defaultScreenHeight = height;
                        HasSerializedScreenResolution = true;
                        m_ActiveColorSpace = activeColorSpace;
                        HasSerializedColorSpace = true;
                        return;
                    }
                }

                reader.Position = savedPosition;
            }
            catch (Exception ex) when (ex is EndOfStreamException or OverflowException or InvalidDataException or ArgumentOutOfRangeException)
            {
                reader.Position = savedPosition;
            }
        }

        private void TryReadLegacyBinaryRenderingMetadata(ObjectReader reader, int pptrSize, long savedPosition)
        {
            try
            {
                // Unity 5.0-5.4 stores defaultCursor (PPtr) and cursorHotspot (Vec2), followed by optional splash PPtr/flags
                // before defaultScreenWidth, defaultScreenHeight, defaultScreenWidthWeb, defaultScreenHeightWeb,
                // optional stereo/rendering word, and m_ActiveColorSpace.
                long cursorBytes = pptrSize + 8;
                if (RemainingObjectBytes(reader) < cursorBytes + 20)
                {
                    return;
                }

                int cursorFileId = reader.ReadInt32();
                if (!IsValidFileId(cursorFileId))
                {
                    reader.Position = savedPosition;
                    return;
                }
                reader.Position += pptrSize - 4;
                float hotspotX = reader.ReadSingle();
                float hotspotY = reader.ReadSingle();
                if (!float.IsFinite(hotspotX) || !float.IsFinite(hotspotY))
                {
                    reader.Position = savedPosition;
                    return;
                }

                long afterCursor = reader.Position;
                bool hasStereoWord = IsVersionAtLeast(5, 4);
                ReadOnlySpan<int> prefixSkips = [0, 4, pptrSize, pptrSize + 4, 2 * pptrSize];
                for (int i = 0; i < prefixSkips.Length; i++)
                {
                    int skip = prefixSkips[i];
                    reader.Position = afterCursor;
                    if (RemainingObjectBytes(reader) < skip + (hasStereoWord ? 24 : 20))
                    {
                        continue;
                    }

                    if (!HasValidLegacySkipPrefix(reader, afterCursor, pptrSize, skip))
                    {
                        continue;
                    }

                    reader.Position = afterCursor + skip;

                    int width = reader.ReadInt32();
                    int height = reader.ReadInt32();
                    int webWidth = reader.ReadInt32();
                    int webHeight = reader.ReadInt32();
                    int nextWord = reader.ReadInt32();
                    int colorSpace;
                    bool stereoValid = true;
                    if (hasStereoWord && RemainingObjectBytes(reader) >= 4)
                    {
                        stereoValid = nextWord is >= 0 and <= 2;
                        colorSpace = reader.ReadInt32();
                    }
                    else
                    {
                        colorSpace = nextWord;
                    }

                    bool hasValidResolution = width > 0 && height > 0;
                    bool trailingFlagValid = RemainingObjectBytes(reader) < 1 || reader.ReadByte() <= 1;
                    if (stereoValid && hasValidResolution && webWidth >= 0 && webHeight >= 0 && colorSpace is 0 or 1 && trailingFlagValid)
                    {
                        defaultScreenWidth = width;
                        defaultScreenHeight = height;
                        HasSerializedScreenResolution = true;
                        m_ActiveColorSpace = colorSpace;
                        HasSerializedColorSpace = true;
                        return;
                    }
                }

                reader.Position = savedPosition;
            }
            catch (Exception ex) when (ex is EndOfStreamException or OverflowException or InvalidDataException or ArgumentOutOfRangeException)
            {
                reader.Position = savedPosition;
            }
        }

        private bool HasValidLegacySkipPrefix(ObjectReader reader, long afterCursor, int pptrSize, int skip)
        {
            reader.Position = afterCursor;
            int remainingSkip = skip;
            while (remainingSkip >= pptrSize)
            {
                int fileId = reader.ReadInt32();
                if (!IsValidFileId(fileId))
                {
                    return false;
                }
                long pathId = pptrSize >= 12 ? reader.ReadInt64() : reader.ReadInt32();
                if (fileId > 0 && pathId == 0)
                {
                    return false;
                }
                remainingSkip -= pptrSize;
            }
            if (remainingSkip == 4)
            {
                byte b0 = reader.ReadByte();
                byte b1 = reader.ReadByte();
                byte b2 = reader.ReadByte();
                byte b3 = reader.ReadByte();
                return b0 <= 1 && b1 <= 1 && b2 == 0 && b3 == 0;
            }
            return remainingSkip == 0;
        }

        private bool HasValidTrailingPptrPrefix(ObjectReader reader, long afterLogosPosition, int pptrSize, int pptrCount)
        {
            if (pptrCount <= 0)
            {
                return true;
            }
            reader.Position = afterLogosPosition;
            long bytes = (long)pptrSize * pptrCount;
            if (RemainingObjectBytes(reader) < bytes)
            {
                return false;
            }
            for (int i = 0; i < pptrCount; i++)
            {
                int fileId = reader.ReadInt32();
                if (!IsValidFileId(fileId))
                {
                    return false;
                }
                long pathId = pptrSize >= 12 ? reader.ReadInt64() : reader.ReadInt32();
                if (fileId > 0 && pathId == 0)
                {
                    return false;
                }
            }
            return true;
        }

        private bool TryReadBinaryDisplayAndColorSpace(
            ObjectReader reader,
            long afterLogosPosition,
            int pptrSize,
            int trailingPptrCount,
            out int width,
            out int height,
            out int activeColorSpace,
            bool requireStrictAnchor = false)
        {
            width = 0;
            height = 0;
            activeColorSpace = -1;
            reader.Position = afterLogosPosition;

            long tailBytes = (long)pptrSize * trailingPptrCount + 24;
            if (RemainingObjectBytes(reader) < tailBytes)
            {
                return false;
            }

            for (int i = 0; i < trailingPptrCount; i++)
            {
                int fileId = reader.ReadInt32();
                if (!IsValidFileId(fileId))
                {
                    return false;
                }
                long pathId = pptrSize >= 12 ? reader.ReadInt64() : reader.ReadInt32();
                if (fileId > 0 && pathId == 0)
                {
                    return false;
                }
            }

            width = reader.ReadInt32();
            height = reader.ReadInt32();
            int webWidth = reader.ReadInt32();
            int webHeight = reader.ReadInt32();
            int stereoRenderingPath = reader.ReadInt32();
            activeColorSpace = reader.ReadInt32();

            bool hasValidResolution = requireStrictAnchor
                ? width > 0 && height > 0 && webWidth >= 0 && webHeight >= 0
                : (width > 0 && height > 0) || (width == 0 && height == 0 && webWidth > 0 && webHeight > 0);
            if (!hasValidResolution
                || webWidth < 0 || webHeight < 0
                || stereoRenderingPath is < 0 or > 2
                || activeColorSpace is not (0 or 1))
            {
                return false;
            }

            if (requireStrictAnchor)
            {
                long trailing = RemainingObjectBytes(reader);
                if (trailing >= 1 && reader.ReadByte() > 1)
                {
                    return false;
                }
                if (trailing >= 2 && reader.ReadByte() > 1)
                {
                    return false;
                }
            }

            return true;
        }

        private bool IsValidFileId(int fileId)
        {
            if (fileId == 0)
            {
                return true;
            }

            return fileId > 0 && assetsFile?.m_Externals != null && fileId <= assetsFile.m_Externals.Count;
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

        private static bool TryReadString(IDictionary dict, string key, out string value)
        {
            value = string.Empty;
            if (!dict.Contains(key) || dict[key] == null)
            {
                return false;
            }

            if (dict[key] is string text)
            {
                value = text;
                return true;
            }

            return false;
        }

        private static bool TryReadFlag(IDictionary dict, string key, out bool value)
        {
            value = false;
            if (!dict.Contains(key) || dict[key] == null)
            {
                return false;
            }

            object? raw = dict[key];
            if (raw is bool boolValue)
            {
                value = boolValue;
                return true;
            }

            if (raw is not IConvertible convertible)
            {
                return false;
            }

            try
            {
                value = Convert.ToInt64(convertible, CultureInfo.InvariantCulture) != 0;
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
                throw new EndOfStreamException($"PlayerSettings requires {required} bytes, but only {remaining} remain.");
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

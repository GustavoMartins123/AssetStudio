#nullable enable
using System;
using System.Buffers.Binary;
using System.Collections.Generic;

namespace AssetStudio
{
    public enum SwitchDeswizzleStatus
    {
        NotSwitch = 0,
        Success = 1,
        InvalidPlatformBlob = 2,
        UnsupportedFormat = 3,
        TruncatedData = 4
    }

    public sealed record SwitchTextureFormatInfo(
        int BlockWidth,
        int BlockHeight,
        int BytesPerBlock);

    public sealed record SwitchDeswizzleResult(
        SwitchDeswizzleStatus Status,
        byte[]? DeswizzledData,
        int Width,
        int Height,
        int MipLevel,
        int GobsPerBlock,
        string? Diagnostic)
    {
        public bool IsSuccess => Status is SwitchDeswizzleStatus.NotSwitch or SwitchDeswizzleStatus.Success;
    }

    /// <summary>
    /// Decodes Nintendo Switch (Tegra X1 / NVN block-linear GOB) swizzled textures into linear
    /// row-major pixel/block buffers, and produces explicit diagnostics for unknown or unsupported layouts.
    /// </summary>
    public static class SwitchTextureDeswizzler
    {
        public const int GobWidthBytes = 64;
        public const int GobHeightRows = 8;
        public const int GobSizeBytes = GobWidthBytes * GobHeightRows; // 512 bytes
        public const int MaxBlockHeightLog2 = 5; // 1, 2, 4, 8, 16, or 32 GOBs per block

        public static bool TryGetFormatInfo(TextureFormat format, out SwitchTextureFormatInfo info)
        {
            info = format switch
            {
                TextureFormat.Alpha8 or TextureFormat.R8 => new(1, 1, 1),
                TextureFormat.R16 or TextureFormat.RG16 or TextureFormat.RGB565 or TextureFormat.RGBA4444 or TextureFormat.ARGB4444 or TextureFormat.RHalf => new(1, 1, 2),
                TextureFormat.RGBA32 or TextureFormat.ARGB32 or TextureFormat.BGRA32 or TextureFormat.RG32 or TextureFormat.RGHalf or TextureFormat.RFloat => new(1, 1, 4),
                TextureFormat.RGBAHalf or TextureFormat.RGFloat => new(1, 1, 8),
                TextureFormat.RGBAFloat or TextureFormat.ARGBFloat => new(1, 1, 16),

                TextureFormat.DXT1 or TextureFormat.BC4 or TextureFormat.ETC_RGB4 or TextureFormat.ETC2_RGB or TextureFormat.ETC2_RGBA1 or TextureFormat.EAC_R or TextureFormat.EAC_R_SIGNED => new(4, 4, 8),
                TextureFormat.DXT3 or TextureFormat.DXT5 or TextureFormat.BC5 or TextureFormat.BC6H or TextureFormat.BC7 or TextureFormat.ETC2_RGBA8 or TextureFormat.EAC_RG or TextureFormat.EAC_RG_SIGNED => new(4, 4, 16),

                TextureFormat.ASTC_RGB_4x4 or TextureFormat.ASTC_RGBA_4x4 or TextureFormat.ASTC_HDR_4x4 => new(4, 4, 16),
                TextureFormat.ASTC_RGB_5x5 or TextureFormat.ASTC_RGBA_5x5 or TextureFormat.ASTC_HDR_5x5 => new(5, 5, 16),
                TextureFormat.ASTC_RGB_6x6 or TextureFormat.ASTC_RGBA_6x6 or TextureFormat.ASTC_HDR_6x6 => new(6, 6, 16),
                TextureFormat.ASTC_RGB_8x8 or TextureFormat.ASTC_RGBA_8x8 or TextureFormat.ASTC_HDR_8x8 => new(8, 8, 16),
                TextureFormat.ASTC_RGB_10x10 or TextureFormat.ASTC_RGBA_10x10 or TextureFormat.ASTC_HDR_10x10 => new(10, 10, 16),
                TextureFormat.ASTC_RGB_12x12 or TextureFormat.ASTC_RGBA_12x12 or TextureFormat.ASTC_HDR_12x12 => new(12, 12, 16),

                _ => new(0, 0, 0)
            };

            return info.BytesPerBlock > 0;
        }

        public static bool RequiresPlatformBlob(int[]? unityVersion)
        {
            if (unityVersion == null || unityVersion.Length < 2)
            {
                return false;
            }

            return unityVersion[0] > 2020 || (unityVersion[0] == 2020 && unityVersion[1] >= 2);
        }

        public static bool TryParseBaseGobsPerBlock(
            byte[]? platformBlob,
            int[]? unityVersion,
            int baseHeightInBlocks,
            out int gobsPerBlock,
            out string? diagnostic)
        {
            gobsPerBlock = 0;
            diagnostic = null;

            if (platformBlob != null && platformBlob.Length > 0)
            {
                if (platformBlob.Length < 12)
                {
                    diagnostic = $"Nintendo Switch m_PlatformBlob is too short ({platformBlob.Length} bytes; expected at least 12 bytes).";
                    return false;
                }

                int blockHeightLog2 = BinaryPrimitives.ReadInt32LittleEndian(platformBlob.AsSpan(8, 4));
                if (blockHeightLog2 < 0 || blockHeightLog2 > MaxBlockHeightLog2)
                {
                    diagnostic = $"Nintendo Switch m_PlatformBlob declares unsupported blockHeightLog2={blockHeightLog2} (supported range: 0..{MaxBlockHeightLog2}).";
                    return false;
                }

                gobsPerBlock = 1 << blockHeightLog2;
                return true;
            }

            if (RequiresPlatformBlob(unityVersion))
            {
                diagnostic = "Nintendo Switch texture (Unity 2020.2+) is missing m_PlatformBlob layout metadata; refusing to decode unknown swizzle layout.";
                return false;
            }

            // Legacy Unity Switch builds (< 2020.2) did not serialize m_PlatformBlob; derive the default Tegra block height.
            gobsPerBlock = ComputeMipGobsPerBlock(16, Math.Max(1, baseHeightInBlocks));
            return true;
        }

        public static int ComputeMipGobsPerBlock(int baseGobsPerBlock, int mipHeightInBlocks)
        {
            int gobs = Math.Clamp(baseGobsPerBlock, 1, 1 << MaxBlockHeightLog2);
            while (gobs > 1 && mipHeightInBlocks <= (gobs * GobHeightRows) / 2)
            {
                gobs >>= 1;
            }

            return gobs;
        }

        public static long ComputeSwizzledMipByteSize(
            SwitchTextureFormatInfo formatInfo,
            int mipWidth,
            int mipHeight,
            int mipGobsPerBlock)
        {
            long blocksX = DivideRoundUpLong(Math.Max(1, mipWidth), formatInfo.BlockWidth);
            long blocksY = DivideRoundUpLong(Math.Max(1, mipHeight), formatInfo.BlockHeight);
            long rowBytes = MultiplySaturating(blocksX, formatInfo.BytesPerBlock);
            long alignedRowBytes = AlignUpLong(rowBytes, GobWidthBytes);
            long blockRows = Math.Max(1L, (long)mipGobsPerBlock * GobHeightRows);
            long alignedRows = AlignUpLong(blocksY, blockRows);
            return MultiplySaturating(alignedRowBytes, alignedRows);
        }

        public static long ComputeLinearMipByteSize(
            SwitchTextureFormatInfo formatInfo,
            int mipWidth,
            int mipHeight)
        {
            long blocksX = DivideRoundUpLong(Math.Max(1, mipWidth), formatInfo.BlockWidth);
            long blocksY = DivideRoundUpLong(Math.Max(1, mipHeight), formatInfo.BlockHeight);
            return MultiplySaturating(MultiplySaturating(blocksX, blocksY), formatInfo.BytesPerBlock);
        }

        public static SwitchDeswizzleResult ValidateLayout(
            BuildTarget platform,
            TextureFormat format,
            int baseWidth,
            int baseHeight,
            int[]? unityVersion,
            byte[]? platformBlob,
            long availableBytes,
            int mipLevel = 0)
        {
            if (platform != BuildTarget.Switch)
            {
                return new SwitchDeswizzleResult(SwitchDeswizzleStatus.NotSwitch, null, baseWidth, baseHeight, mipLevel, 0, null);
            }

            if (baseWidth <= 0 || baseHeight <= 0 || mipLevel < 0)
            {
                return new SwitchDeswizzleResult(
                    SwitchDeswizzleStatus.InvalidPlatformBlob,
                    null,
                    baseWidth,
                    baseHeight,
                    mipLevel,
                    0,
                    $"Invalid Nintendo Switch texture dimensions {baseWidth}x{baseHeight} (mip {mipLevel}).");
            }

            if (!TryGetFormatInfo(format, out var formatInfo))
            {
                return new SwitchDeswizzleResult(
                    SwitchDeswizzleStatus.UnsupportedFormat,
                    null,
                    baseWidth,
                    baseHeight,
                    mipLevel,
                    0,
                    $"Nintendo Switch block-linear deswizzling does not support TextureFormat.{format}.");
            }

            int baseHeightInBlocks = (int)Math.Min(int.MaxValue, DivideRoundUpLong(baseHeight, formatInfo.BlockHeight));
            if (!TryParseBaseGobsPerBlock(platformBlob, unityVersion, baseHeightInBlocks, out int baseGobsPerBlock, out var blobError))
            {
                return new SwitchDeswizzleResult(
                    SwitchDeswizzleStatus.InvalidPlatformBlob,
                    null,
                    baseWidth,
                    baseHeight,
                    mipLevel,
                    0,
                    blobError);
            }

            int mipWidth = mipLevel >= 31 ? 1 : Math.Max(1, baseWidth >> mipLevel);
            int mipHeight = mipLevel >= 31 ? 1 : Math.Max(1, baseHeight >> mipLevel);
            int mipBlocksY = (int)Math.Min(int.MaxValue, DivideRoundUpLong(mipHeight, formatInfo.BlockHeight));
            int mipGobsPerBlock = ComputeMipGobsPerBlock(baseGobsPerBlock, mipBlocksY);
            long requiredBytes = ComputeSwizzledMipByteSize(formatInfo, mipWidth, mipHeight, mipGobsPerBlock);
            long linearBytes = ComputeLinearMipByteSize(formatInfo, mipWidth, mipHeight);
            if (requiredBytes <= 0 || requiredBytes > int.MaxValue || linearBytes <= 0 || linearBytes > int.MaxValue || availableBytes < requiredBytes)
            {
                return new SwitchDeswizzleResult(
                    SwitchDeswizzleStatus.TruncatedData,
                    null,
                    mipWidth,
                    mipHeight,
                    mipLevel,
                    mipGobsPerBlock,
                    $"Nintendo Switch swizzled texture data is truncated for {format} {mipWidth}x{mipHeight} (mip {mipLevel}, gobsPerBlock={mipGobsPerBlock}): expected {requiredBytes} bytes, got {availableBytes} bytes.");
            }

            return new SwitchDeswizzleResult(SwitchDeswizzleStatus.Success, null, mipWidth, mipHeight, mipLevel, mipGobsPerBlock, null);
        }

        public static SwitchDeswizzleResult TryDeswizzleMipLevel(
            ReadOnlySpan<byte> swizzledData,
            TextureFormat format,
            int baseWidth,
            int baseHeight,
            int[]? unityVersion,
            byte[]? platformBlob,
            int mipLevel = 0)
        {
            var validation = ValidateLayout(
                BuildTarget.Switch,
                format,
                baseWidth,
                baseHeight,
                unityVersion,
                platformBlob,
                swizzledData.Length,
                mipLevel);
            if (validation.Status != SwitchDeswizzleStatus.Success)
            {
                return validation;
            }

            TryGetFormatInfo(format, out var formatInfo);
            var linear = DeswizzleCore(swizzledData, formatInfo, validation.Width, validation.Height, validation.GobsPerBlock);
            return validation with { DeswizzledData = linear };
        }

        public static IReadOnlyList<TextureMipLevelInfo> ComputeSwitchMipChain(Texture2D texture, out SwitchDeswizzleResult? layoutDiagnostic)
        {
            layoutDiagnostic = null;
            if (texture.platform != BuildTarget.Switch)
            {
                return Array.Empty<TextureMipLevelInfo>();
            }

            long availableBytes = Math.Max(0L, texture.image_data?.Size ?? 0L);
            var mip0Validation = ValidateLayout(
                BuildTarget.Switch,
                texture.m_TextureFormat,
                texture.m_Width,
                texture.m_Height,
                texture.version,
                texture.m_PlatformBlob,
                availableBytes,
                mipLevel: 0);
            layoutDiagnostic = mip0Validation;

            if (mip0Validation.Status is SwitchDeswizzleStatus.InvalidPlatformBlob or SwitchDeswizzleStatus.UnsupportedFormat)
            {
                return new[]
                {
                    new TextureMipLevelInfo(0, texture.m_Width, texture.m_Height, 0, 0, IsAvailable: false)
                };
            }

            TryGetFormatInfo(texture.m_TextureFormat, out var formatInfo);
            int baseHeightInBlocks = (int)Math.Min(int.MaxValue, DivideRoundUpLong(texture.m_Height, formatInfo.BlockHeight));
            TryParseBaseGobsPerBlock(texture.m_PlatformBlob, texture.version, baseHeightInBlocks, out int baseGobsPerBlock, out _);

            int maxPossibleMips = ComputeMaxMipLevels(texture.m_Width, texture.m_Height);
            int targetMipCount = texture.m_MipCount > 0
                ? Math.Min(texture.m_MipCount, maxPossibleMips)
                : (texture.m_MipMap ? maxPossibleMips : 1);

            var levels = new List<TextureMipLevelInfo>(targetMipCount);
            long offset = 0;
            for (int level = 0; level < targetMipCount; level++)
            {
                int mipW = level >= 31 ? 1 : Math.Max(1, texture.m_Width >> level);
                int mipH = level >= 31 ? 1 : Math.Max(1, texture.m_Height >> level);
                int mipBlocksY = (int)Math.Min(int.MaxValue, DivideRoundUpLong(mipH, formatInfo.BlockHeight));
                int mipGobs = ComputeMipGobsPerBlock(baseGobsPerBlock, mipBlocksY);
                long swizzledSize = ComputeSwizzledMipByteSize(formatInfo, mipW, mipH, mipGobs);

                bool isAvailable = swizzledSize > 0
                    && offset >= 0
                    && offset <= availableBytes
                    && swizzledSize <= availableBytes - offset;

                levels.Add(new TextureMipLevelInfo(level, mipW, mipH, offset, swizzledSize, isAvailable));

                offset = (swizzledSize > 0 && offset <= long.MaxValue - swizzledSize)
                    ? offset + swizzledSize
                    : long.MaxValue;

                if (mipW == 1 && mipH == 1)
                {
                    break;
                }
            }

            return levels;
        }

        /// <summary>
        /// Builds a standard Unity 2020.2+ Nintendo Switch m_PlatformBlob for the given blockHeightLog2 (0..5).
        /// </summary>
        public static byte[] CreatePlatformBlob(int blockHeightLog2)
        {
            if (blockHeightLog2 < 0 || blockHeightLog2 > MaxBlockHeightLog2)
            {
                throw new ArgumentOutOfRangeException(nameof(blockHeightLog2));
            }

            var blob = new byte[12];
            BinaryPrimitives.WriteInt32LittleEndian(blob.AsSpan(8, 4), blockHeightLog2);
            return blob;
        }

        /// <summary>
        /// Exact inverse Tegra X1 block-linear swizzler used to verify deswizzling round-trips.
        /// </summary>
        public static byte[] SwizzleMipLevel(
            ReadOnlySpan<byte> linearData,
            TextureFormat format,
            int baseWidth,
            int baseHeight,
            int blockHeightLog2,
            int mipLevel = 0)
        {
            if (!TryGetFormatInfo(format, out var formatInfo))
            {
                throw new NotSupportedException($"Unsupported Nintendo Switch texture format: {format}.");
            }
            if (blockHeightLog2 < 0 || blockHeightLog2 > MaxBlockHeightLog2)
            {
                throw new ArgumentOutOfRangeException(nameof(blockHeightLog2));
            }

            int mipWidth = Math.Max(1, baseWidth >> mipLevel);
            int mipHeight = Math.Max(1, baseHeight >> mipLevel);
            int blocksX = DivideRoundUp(mipWidth, formatInfo.BlockWidth);
            int blocksY = DivideRoundUp(mipHeight, formatInfo.BlockHeight);
            int bpp = formatInfo.BytesPerBlock;
            int linearRowBytes = checked(blocksX * bpp);
            long expectedLinearBytes = (long)linearRowBytes * blocksY;
            if (linearData.Length < expectedLinearBytes)
            {
                throw new ArgumentException($"Linear buffer too short: expected {expectedLinearBytes} bytes, got {linearData.Length}.", nameof(linearData));
            }

            int mipGobsPerBlock = ComputeMipGobsPerBlock(1 << blockHeightLog2, blocksY);
            long swizzledSize = ComputeSwizzledMipByteSize(formatInfo, mipWidth, mipHeight, mipGobsPerBlock);
            var swizzled = new byte[checked((int)swizzledSize)];

            int widthInGobs = DivideRoundUp(linearRowBytes, GobWidthBytes);
            int blockHeightRows = mipGobsPerBlock * GobHeightRows;

            for (int y = 0; y < blocksY; y++)
            {
                int gobY = y / blockHeightRows;
                int gobInBlock = (y % blockHeightRows) / GobHeightRows;
                int yInGob = y % GobHeightRows;
                int yGobOffset = ((yInGob / 2) * 64) + ((yInGob % 2) * 16);
                int linearRowOffset = y * linearRowBytes;

                for (int x = 0; x < blocksX; x++)
                {
                    int bx = x * bpp;
                    int gobX = bx / GobWidthBytes;
                    int xInGob = bx % GobWidthBytes;
                    int swizzledOffset =
                        ((gobY * widthInGobs + gobX) * mipGobsPerBlock + gobInBlock) * GobSizeBytes
                        + ((xInGob / 32) * 256)
                        + yGobOffset
                        + (((xInGob % 32) / 16) * 32)
                        + (xInGob % 16);

                    linearData.Slice(linearRowOffset + bx, bpp).CopyTo(swizzled.AsSpan(swizzledOffset, bpp));
                }
            }

            return swizzled;
        }

        private static byte[] DeswizzleCore(
            ReadOnlySpan<byte> swizzled,
            SwitchTextureFormatInfo formatInfo,
            int mipWidth,
            int mipHeight,
            int mipGobsPerBlock)
        {
            int blocksX = DivideRoundUp(mipWidth, formatInfo.BlockWidth);
            int blocksY = DivideRoundUp(mipHeight, formatInfo.BlockHeight);
            int bpp = formatInfo.BytesPerBlock;
            int linearRowBytes = checked(blocksX * bpp);
            var linear = new byte[checked(linearRowBytes * blocksY)];

            int widthInGobs = DivideRoundUp(linearRowBytes, GobWidthBytes);
            int blockHeightRows = mipGobsPerBlock * GobHeightRows;

            for (int y = 0; y < blocksY; y++)
            {
                int gobY = y / blockHeightRows;
                int gobInBlock = (y % blockHeightRows) / GobHeightRows;
                int yInGob = y % GobHeightRows;
                int yGobOffset = ((yInGob / 2) * 64) + ((yInGob % 2) * 16);
                int linearRowOffset = y * linearRowBytes;

                for (int x = 0; x < blocksX; x++)
                {
                    int bx = x * bpp;
                    int gobX = bx / GobWidthBytes;
                    int xInGob = bx % GobWidthBytes;
                    int swizzledOffset =
                        ((gobY * widthInGobs + gobX) * mipGobsPerBlock + gobInBlock) * GobSizeBytes
                        + ((xInGob / 32) * 256)
                        + yGobOffset
                        + (((xInGob % 32) / 16) * 32)
                        + (xInGob % 16);

                    swizzled.Slice(swizzledOffset, bpp).CopyTo(linear.AsSpan(linearRowOffset + bx, bpp));
                }
            }

            return linear;
        }

        private static int DivideRoundUp(int value, int divisor) => (int)DivideRoundUpLong(value, divisor);
        private static long DivideRoundUpLong(long value, long divisor) => (value + divisor - 1) / divisor;
        private static long AlignUpLong(long value, long alignment)
        {
            if (value <= 0) return 0;
            if (value > long.MaxValue - alignment) return long.MaxValue;
            long units = (value + alignment - 1) / alignment;
            return MultiplySaturating(units, alignment);
        }
        private static long MultiplySaturating(long a, long b)
        {
            if (a <= 0 || b <= 0) return 0;
            return a > long.MaxValue / b ? long.MaxValue : a * b;
        }

        private static int ComputeMaxMipLevels(int width, int height)
        {
            int maxDim = Math.Max(width, height);
            int levels = 1;
            while (maxDim > 1)
            {
                maxDim >>= 1;
                levels++;
            }

            return levels;
        }
    }
}

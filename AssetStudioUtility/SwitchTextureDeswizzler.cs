#nullable enable
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;

namespace AssetStudio
{
    public enum SwitchDeswizzleStatus
    {
        NotSwitch = 0,
        Success = 1,
        InvalidPlatformBlob = 2,
        UnsupportedFormat = 3,
        TruncatedData = 4,
        InvalidDimensions = 5,
        InvalidSlice = 6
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
        public int SliceIndex { get; init; }
        public long ByteOffset { get; init; }
        public long RequiredSwizzledBytes { get; init; }
        public long SliceStrideBytes { get; init; }
        public long SliceAlignmentBytes { get; init; }
    }

    public sealed record SwitchSliceLayoutInfo(
        int SliceCount,
        int MipCount,
        int BaseGobsPerBlock,
        int Mip0GobsPerBlock,
        long RawSliceByteSize,
        long SliceAlignmentBytes,
        long SliceStrideBytes,
        long TotalAlignedByteSize,
        IReadOnlyList<TextureMipLevelInfo> MipLevels);

    /// <summary>
    /// Decodes Nintendo Switch (Tegra X1 / NVN block-linear GOB) swizzled textures into linear
    /// row-major pixel/block buffers across single-mip, mip-chain, Texture2DArray, and Cubemap layouts,
    /// emitting explicit diagnostics for unsupported formats, malformed metadata, or truncated payloads.
    /// </summary>
    public static class SwitchTextureDeswizzler
    {
        public const int GobWidthBytes = 64;
        public const int GobHeightRows = 8;
        public const int GobSizeBytes = GobWidthBytes * GobHeightRows; // 512 bytes
        public const int MaxBlockHeightLog2 = 5; // 1, 2, 4, 8, 16, or 32 GOBs per block
        public const int MaxPlatformBlobBytes = 4096;
        private const int SectorWidthBytes = 16;

        public static bool TryGetFormatInfo(TextureFormat format, out SwitchTextureFormatInfo info)
        {
            info = format switch
            {
                TextureFormat.Alpha8 or TextureFormat.R8 => new(1, 1, 1),
                TextureFormat.R16 or TextureFormat.RG16 or TextureFormat.RGB565 or TextureFormat.RGBA4444 or TextureFormat.ARGB4444 or TextureFormat.RHalf => new(1, 1, 2),
                TextureFormat.RGB24 or TextureFormat.BGR24 => new(1, 1, 3),
                TextureFormat.RGBA32 or TextureFormat.ARGB32 or TextureFormat.BGRA32 or TextureFormat.RG32 or TextureFormat.RGHalf or TextureFormat.RFloat or TextureFormat.RGB9e5Float => new(1, 1, 4),
                TextureFormat.RGB48 => new(1, 1, 6),
                TextureFormat.RGBAHalf or TextureFormat.RGFloat or TextureFormat.RGBA64 => new(1, 1, 8),
                TextureFormat.RGBFloat => new(1, 1, 12),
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

        public static int ComputeDefaultBaseGobsPerBlock(int baseHeightInBlocks)
        {
            return ComputeMipGobsPerBlock(16, Math.Max(1, baseHeightInBlocks));
        }

        public static bool TryParseBaseGobsPerBlock(
            byte[]? platformBlob,
            int[]? unityVersion,
            int baseHeightInBlocks,
            out int gobsPerBlock,
            out string? diagnostic)
        {
            return TryParseBaseGobsPerBlock(
                platformBlob,
                unityVersion,
                baseHeightInBlocks,
                allowDefaultLayoutWhenBlobMissing: false,
                out gobsPerBlock,
                out diagnostic);
        }

        public static bool TryParseBaseGobsPerBlock(
            byte[]? platformBlob,
            int[]? unityVersion,
            int baseHeightInBlocks,
            bool allowDefaultLayoutWhenBlobMissing,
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

                if (platformBlob.Length > MaxPlatformBlobBytes)
                {
                    diagnostic = $"Nintendo Switch m_PlatformBlob is unexpectedly large ({platformBlob.Length} bytes; maximum supported is {MaxPlatformBlobBytes} bytes).";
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

            if (RequiresPlatformBlob(unityVersion) && !allowDefaultLayoutWhenBlobMissing)
            {
                diagnostic = "Nintendo Switch texture (Unity 2020.2+) is missing m_PlatformBlob layout metadata; refusing to decode unknown swizzle layout.";
                return false;
            }

            // Legacy Unity Switch builds (< 2020.2) and Texture2DArray assets do not serialize m_PlatformBlob;
            // derive the standard NVN/Tegra X1 block height from the base height in blocks.
            gobsPerBlock = ComputeDefaultBaseGobsPerBlock(baseHeightInBlocks);
            return true;
        }

        public static int ComputeMipDimension(int baseDimension, int mipLevel)
        {
            if (baseDimension <= 0)
            {
                return 0;
            }

            return mipLevel >= 31 ? 1 : Math.Max(1, baseDimension >> mipLevel);
        }

        public static int ComputeMipGobsPerBlock(int baseGobsPerBlock, int mipHeightInBlocks)
        {
            int gobs = NormalizeGobsPerBlock(baseGobsPerBlock);
            int clampedHeight = Math.Max(1, mipHeightInBlocks);
            while (gobs > 1 && clampedHeight <= (gobs * GobHeightRows) / 2)
            {
                gobs >>= 1;
            }

            return gobs;
        }

        /// <summary>
        /// Computes the exact 9-bit byte offset inside a 64x8 (512-byte) Tegra X1 GOB using
        /// hardware bit interleaving: [x5][y2][y1][x4][y0][x3][x2][x1][x0].
        /// </summary>
        public static int ComputeGobByteOffset(int xInGob, int yInGob)
        {
            if ((uint)xInGob >= GobWidthBytes)
            {
                throw new ArgumentOutOfRangeException(nameof(xInGob), xInGob, $"xInGob must be in 0..{GobWidthBytes - 1}.");
            }
            if ((uint)yInGob >= GobHeightRows)
            {
                throw new ArgumentOutOfRangeException(nameof(yInGob), yInGob, $"yInGob must be in 0..{GobHeightRows - 1}.");
            }

            return ((xInGob & 32) << 3)
                 | ((yInGob & 6) << 5)
                 | ((xInGob & 16) << 1)
                 | ((yInGob & 1) << 4)
                 | (xInGob & 15);
        }

        /// <summary>
        /// Computes the exact byte offset in a Tegra X1 block-linear surface for linear coordinates
        /// (<paramref name="byteX"/>, <paramref name="rowY"/>).
        /// </summary>
        public static long ComputeSwizzledByteOffset(int byteX, int rowY, int widthInGobs, int mipGobsPerBlock)
        {
            if (byteX < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(byteX));
            }
            if (rowY < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(rowY));
            }
            if (widthInGobs <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(widthInGobs));
            }

            int normalizedGobs = NormalizeGobsPerBlock(mipGobsPerBlock);
            int blockHeightRows = normalizedGobs * GobHeightRows;
            long gobY = rowY / blockHeightRows;
            int gobInBlock = (rowY % blockHeightRows) / GobHeightRows;
            int yInGob = rowY % GobHeightRows;
            long gobX = byteX / GobWidthBytes;
            int xInGob = byteX % GobWidthBytes;

            long gobIndex = (gobY * widthInGobs + gobX) * normalizedGobs + gobInBlock;
            return gobIndex * GobSizeBytes + ComputeGobByteOffset(xInGob, yInGob);
        }

        public static long ComputeSliceAlignmentBytes(int mip0GobsPerBlock)
        {
            return (long)GobSizeBytes * NormalizeGobsPerBlock(mip0GobsPerBlock);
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
            long blockRows = (long)NormalizeGobsPerBlock(mipGobsPerBlock) * GobHeightRows;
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

        public static long ComputeSwizzledMipChainByteSize(
            SwitchTextureFormatInfo formatInfo,
            int baseWidth,
            int baseHeight,
            int baseGobsPerBlock,
            int mipCount)
        {
            if (baseWidth <= 0 || baseHeight <= 0 || formatInfo.BlockWidth <= 0 || formatInfo.BlockHeight <= 0 || formatInfo.BytesPerBlock <= 0)
            {
                return 0;
            }

            int maxPossibleMips = ComputeMaxMipLevels(baseWidth, baseHeight);
            int effectiveMipCount = mipCount > 0 ? Math.Min(mipCount, maxPossibleMips) : 1;
            int normalizedBaseGobs = NormalizeGobsPerBlock(baseGobsPerBlock);

            long total = 0;
            for (int level = 0; level < effectiveMipCount; level++)
            {
                int mipW = ComputeMipDimension(baseWidth, level);
                int mipH = ComputeMipDimension(baseHeight, level);
                int mipBlocksY = (int)Math.Min(int.MaxValue, DivideRoundUpLong(mipH, formatInfo.BlockHeight));
                int mipGobs = ComputeMipGobsPerBlock(normalizedBaseGobs, mipBlocksY);
                long mipSize = ComputeSwizzledMipByteSize(formatInfo, mipW, mipH, mipGobs);
                if (mipSize <= 0 || total > long.MaxValue - mipSize)
                {
                    return long.MaxValue;
                }

                total += mipSize;
                if (mipW == 1 && mipH == 1)
                {
                    break;
                }
            }

            return total;
        }

        /// <summary>
        /// Computes the Tegra X1 array layer / cubemap face stride:
        /// <c>alignUp(rawSliceMipChainBytes, GobSizeBytes * mip0GobsPerBlock)</c>.
        /// </summary>
        public static long ComputeSwizzledSliceStrideBytes(
            SwitchTextureFormatInfo formatInfo,
            int baseWidth,
            int baseHeight,
            int baseGobsPerBlock,
            int mipCount)
        {
            if (baseWidth <= 0 || baseHeight <= 0)
            {
                return 0;
            }

            int baseBlocksY = (int)Math.Min(int.MaxValue, DivideRoundUpLong(baseHeight, formatInfo.BlockHeight));
            int mip0Gobs = ComputeMipGobsPerBlock(baseGobsPerBlock, baseBlocksY);
            long rawSliceBytes = ComputeSwizzledMipChainByteSize(formatInfo, baseWidth, baseHeight, baseGobsPerBlock, mipCount);
            long alignment = ComputeSliceAlignmentBytes(mip0Gobs);
            return AlignUpLong(rawSliceBytes, alignment);
        }

        public static bool TryComputeSliceLayout(
            TextureFormat format,
            int baseWidth,
            int baseHeight,
            int sliceCount,
            int mipCount,
            int[]? unityVersion,
            byte[]? platformBlob,
            [NotNullWhen(true)] out SwitchSliceLayoutInfo? layout,
            out SwitchDeswizzleResult diagnosticResult,
            bool allowDefaultLayoutWhenBlobMissing = false)
        {
            layout = null;

            if (baseWidth <= 0 || baseHeight <= 0 || mipCount < 0)
            {
                diagnosticResult = new SwitchDeswizzleResult(
                    SwitchDeswizzleStatus.InvalidDimensions,
                    null,
                    baseWidth,
                    baseHeight,
                    0,
                    0,
                    $"Invalid Nintendo Switch texture dimensions {baseWidth}x{baseHeight} (mipCount={mipCount}).");
                return false;
            }

            if (sliceCount <= 0)
            {
                diagnosticResult = new SwitchDeswizzleResult(
                    SwitchDeswizzleStatus.InvalidSlice,
                    null,
                    baseWidth,
                    baseHeight,
                    0,
                    0,
                    $"Invalid Nintendo Switch slice count {sliceCount} for {baseWidth}x{baseHeight}.");
                return false;
            }

            if (!TryGetFormatInfo(format, out var formatInfo))
            {
                diagnosticResult = new SwitchDeswizzleResult(
                    SwitchDeswizzleStatus.UnsupportedFormat,
                    null,
                    baseWidth,
                    baseHeight,
                    0,
                    0,
                    $"Nintendo Switch block-linear deswizzling does not support TextureFormat.{format}.");
                return false;
            }

            int baseHeightInBlocks = (int)Math.Min(int.MaxValue, DivideRoundUpLong(baseHeight, formatInfo.BlockHeight));
            if (!TryParseBaseGobsPerBlock(platformBlob, unityVersion, baseHeightInBlocks, allowDefaultLayoutWhenBlobMissing, out int baseGobsPerBlock, out var blobError))
            {
                diagnosticResult = new SwitchDeswizzleResult(
                    SwitchDeswizzleStatus.InvalidPlatformBlob,
                    null,
                    baseWidth,
                    baseHeight,
                    0,
                    0,
                    blobError);
                return false;
            }

            int maxPossibleMips = ComputeMaxMipLevels(baseWidth, baseHeight);
            int effectiveMipCount = mipCount > 0 ? Math.Min(mipCount, maxPossibleMips) : 1;
            int mip0Gobs = ComputeMipGobsPerBlock(baseGobsPerBlock, baseHeightInBlocks);
            long sliceAlignment = ComputeSliceAlignmentBytes(mip0Gobs);

            var levels = new List<TextureMipLevelInfo>(effectiveMipCount);
            long offset = 0;
            for (int level = 0; level < effectiveMipCount; level++)
            {
                int mipW = ComputeMipDimension(baseWidth, level);
                int mipH = ComputeMipDimension(baseHeight, level);
                int mipBlocksY = (int)Math.Min(int.MaxValue, DivideRoundUpLong(mipH, formatInfo.BlockHeight));
                int mipGobs = ComputeMipGobsPerBlock(baseGobsPerBlock, mipBlocksY);
                long mipSize = ComputeSwizzledMipByteSize(formatInfo, mipW, mipH, mipGobs);

                levels.Add(new TextureMipLevelInfo(level, mipW, mipH, offset, mipSize, IsAvailable: mipSize > 0 && mipSize < long.MaxValue));

                offset = (mipSize > 0 && offset <= long.MaxValue - mipSize)
                    ? offset + mipSize
                    : long.MaxValue;

                if (mipW == 1 && mipH == 1)
                {
                    break;
                }
            }

            long rawSliceBytes = offset;
            long sliceStride = AlignUpLong(rawSliceBytes, sliceAlignment);
            long totalAlignedBytes = MultiplySaturating(sliceStride, sliceCount);

            layout = new SwitchSliceLayoutInfo(
                SliceCount: sliceCount,
                MipCount: levels.Count,
                BaseGobsPerBlock: baseGobsPerBlock,
                Mip0GobsPerBlock: mip0Gobs,
                RawSliceByteSize: rawSliceBytes,
                SliceAlignmentBytes: sliceAlignment,
                SliceStrideBytes: sliceStride,
                TotalAlignedByteSize: totalAlignedBytes,
                MipLevels: levels);

            diagnosticResult = new SwitchDeswizzleResult(
                SwitchDeswizzleStatus.Success,
                null,
                baseWidth,
                baseHeight,
                0,
                mip0Gobs,
                null)
            {
                SliceIndex = 0,
                ByteOffset = 0,
                RequiredSwizzledBytes = levels.Count > 0 ? levels[0].ByteSize : 0,
                SliceStrideBytes = sliceStride,
                SliceAlignmentBytes = sliceAlignment
            };
            return true;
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
            return ValidateLayoutCore(
                platform,
                format,
                baseWidth,
                baseHeight,
                unityVersion,
                platformBlob,
                availableBytes,
                mipLevel,
                allowDefaultLayoutWhenBlobMissing: false);
        }

        internal static SwitchDeswizzleResult ValidateLayoutCore(
            BuildTarget platform,
            TextureFormat format,
            int baseWidth,
            int baseHeight,
            int[]? unityVersion,
            byte[]? platformBlob,
            long availableBytes,
            int mipLevel,
            bool allowDefaultLayoutWhenBlobMissing)
        {
            if (platform != BuildTarget.Switch)
            {
                return new SwitchDeswizzleResult(SwitchDeswizzleStatus.NotSwitch, null, baseWidth, baseHeight, mipLevel, 0, null);
            }

            if (baseWidth <= 0 || baseHeight <= 0 || mipLevel < 0)
            {
                return new SwitchDeswizzleResult(
                    SwitchDeswizzleStatus.InvalidDimensions,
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
            if (!TryParseBaseGobsPerBlock(platformBlob, unityVersion, baseHeightInBlocks, allowDefaultLayoutWhenBlobMissing, out int baseGobsPerBlock, out var blobError))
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

            int mipWidth = ComputeMipDimension(baseWidth, mipLevel);
            int mipHeight = ComputeMipDimension(baseHeight, mipLevel);
            int mipBlocksY = (int)Math.Min(int.MaxValue, DivideRoundUpLong(mipHeight, formatInfo.BlockHeight));
            int mipGobsPerBlock = ComputeMipGobsPerBlock(baseGobsPerBlock, mipBlocksY);
            long requiredBytes = ComputeSwizzledMipByteSize(formatInfo, mipWidth, mipHeight, mipGobsPerBlock);
            long linearBytes = ComputeLinearMipByteSize(formatInfo, mipWidth, mipHeight);
            long sliceAlignment = ComputeSliceAlignmentBytes(ComputeMipGobsPerBlock(baseGobsPerBlock, baseHeightInBlocks));

            if (requiredBytes <= 0 || requiredBytes > int.MaxValue || linearBytes <= 0 || linearBytes > int.MaxValue || availableBytes < requiredBytes)
            {
                return new SwitchDeswizzleResult(
                    SwitchDeswizzleStatus.TruncatedData,
                    null,
                    mipWidth,
                    mipHeight,
                    mipLevel,
                    mipGobsPerBlock,
                    $"Nintendo Switch swizzled texture data is truncated for {format} {mipWidth}x{mipHeight} (mip {mipLevel}, gobsPerBlock={mipGobsPerBlock}): expected {requiredBytes} bytes, got {availableBytes} bytes.")
                {
                    RequiredSwizzledBytes = requiredBytes,
                    SliceAlignmentBytes = sliceAlignment
                };
            }

            return new SwitchDeswizzleResult(SwitchDeswizzleStatus.Success, null, mipWidth, mipHeight, mipLevel, mipGobsPerBlock, null)
            {
                ByteOffset = 0,
                RequiredSwizzledBytes = requiredBytes,
                SliceStrideBytes = requiredBytes,
                SliceAlignmentBytes = sliceAlignment
            };
        }

        public static SwitchDeswizzleResult ValidateSliceLayout(
            BuildTarget platform,
            TextureFormat format,
            int baseWidth,
            int baseHeight,
            int sliceCount,
            int mipCount,
            int[]? unityVersion,
            byte[]? platformBlob,
            long availableBytes,
            int sliceIndex = 0,
            int mipLevel = 0,
            bool allowDefaultLayoutWhenBlobMissing = false)
        {
            if (platform != BuildTarget.Switch)
            {
                return new SwitchDeswizzleResult(SwitchDeswizzleStatus.NotSwitch, null, baseWidth, baseHeight, mipLevel, 0, null)
                {
                    SliceIndex = sliceIndex
                };
            }

            if (!TryComputeSliceLayout(
                format,
                baseWidth,
                baseHeight,
                sliceCount,
                mipCount,
                unityVersion,
                platformBlob,
                out var layout,
                out var failure,
                allowDefaultLayoutWhenBlobMissing))
            {
                return failure with { SliceIndex = sliceIndex, MipLevel = mipLevel };
            }

            if (sliceIndex < 0 || sliceIndex >= layout!.SliceCount)
            {
                return new SwitchDeswizzleResult(
                    SwitchDeswizzleStatus.InvalidSlice,
                    null,
                    baseWidth,
                    baseHeight,
                    mipLevel,
                    layout.Mip0GobsPerBlock,
                    $"Requested Nintendo Switch slice {sliceIndex} is out of range for sliceCount={layout.SliceCount}.")
                {
                    SliceIndex = sliceIndex,
                    SliceStrideBytes = layout.SliceStrideBytes,
                    SliceAlignmentBytes = layout.SliceAlignmentBytes
                };
            }

            if (mipLevel < 0 || mipLevel >= layout.MipLevels.Count)
            {
                return new SwitchDeswizzleResult(
                    SwitchDeswizzleStatus.InvalidDimensions,
                    null,
                    baseWidth,
                    baseHeight,
                    mipLevel,
                    layout.Mip0GobsPerBlock,
                    $"Requested Nintendo Switch mip level {mipLevel} is out of range for mipCount={layout.MipLevels.Count} ({baseWidth}x{baseHeight}).")
                {
                    SliceIndex = sliceIndex,
                    SliceStrideBytes = layout.SliceStrideBytes,
                    SliceAlignmentBytes = layout.SliceAlignmentBytes
                };
            }

            TryGetFormatInfo(format, out var formatInfo);
            var mipInfo = layout.MipLevels[mipLevel];
            int mipBlocksY = (int)Math.Min(int.MaxValue, DivideRoundUpLong(mipInfo.Height, formatInfo.BlockHeight));
            int mipGobs = ComputeMipGobsPerBlock(layout.BaseGobsPerBlock, mipBlocksY);
            long linearBytes = ComputeLinearMipByteSize(formatInfo, mipInfo.Width, mipInfo.Height);
            long sliceOffset = MultiplySaturating(sliceIndex, layout.SliceStrideBytes);
            long byteOffset = (sliceOffset <= long.MaxValue - mipInfo.ByteOffset)
                ? sliceOffset + mipInfo.ByteOffset
                : long.MaxValue;
            long requiredBytes = mipInfo.ByteSize;
            long requiredEnd = (requiredBytes > 0 && byteOffset <= long.MaxValue - requiredBytes)
                ? byteOffset + requiredBytes
                : long.MaxValue;

            if (requiredBytes <= 0
                || requiredBytes > int.MaxValue
                || linearBytes <= 0
                || linearBytes > int.MaxValue
                || byteOffset < 0
                || requiredEnd == long.MaxValue
                || availableBytes < requiredEnd)
            {
                return new SwitchDeswizzleResult(
                    SwitchDeswizzleStatus.TruncatedData,
                    null,
                    mipInfo.Width,
                    mipInfo.Height,
                    mipLevel,
                    mipGobs,
                    $"Nintendo Switch swizzled slice data is truncated for {format} {mipInfo.Width}x{mipInfo.Height} (slice {sliceIndex}/{layout.SliceCount}, mip {mipLevel}, gobsPerBlock={mipGobs}, offset={byteOffset}, sliceStride={layout.SliceStrideBytes}): expected at least {requiredEnd} bytes, got {availableBytes} bytes.")
                {
                    SliceIndex = sliceIndex,
                    ByteOffset = byteOffset,
                    RequiredSwizzledBytes = requiredBytes,
                    SliceStrideBytes = layout.SliceStrideBytes,
                    SliceAlignmentBytes = layout.SliceAlignmentBytes
                };
            }

            return new SwitchDeswizzleResult(
                SwitchDeswizzleStatus.Success,
                null,
                mipInfo.Width,
                mipInfo.Height,
                mipLevel,
                mipGobs,
                null)
            {
                SliceIndex = sliceIndex,
                ByteOffset = byteOffset,
                RequiredSwizzledBytes = requiredBytes,
                SliceStrideBytes = layout.SliceStrideBytes,
                SliceAlignmentBytes = layout.SliceAlignmentBytes
            };
        }

        public static bool TryDeswizzle(
            ReadOnlySpan<byte> swizzledData,
            TextureFormat format,
            int baseWidth,
            int baseHeight,
            int[]? unityVersion,
            byte[]? platformBlob,
            [NotNullWhen(true)] out byte[]? linearData,
            out string? diagnostic,
            int mipLevel = 0)
        {
            var result = TryDeswizzleMipLevel(swizzledData, format, baseWidth, baseHeight, unityVersion, platformBlob, mipLevel);
            linearData = result.DeswizzledData;
            diagnostic = result.Diagnostic;
            return result.Status == SwitchDeswizzleStatus.Success && linearData != null;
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
            return TryDeswizzleMipLevelCore(
                swizzledData,
                format,
                baseWidth,
                baseHeight,
                unityVersion,
                platformBlob,
                mipLevel,
                allowDefaultLayoutWhenBlobMissing: false);
        }

        internal static SwitchDeswizzleResult TryDeswizzleMipLevelCore(
            ReadOnlySpan<byte> swizzledData,
            TextureFormat format,
            int baseWidth,
            int baseHeight,
            int[]? unityVersion,
            byte[]? platformBlob,
            int mipLevel,
            bool allowDefaultLayoutWhenBlobMissing)
        {
            var validation = ValidateLayoutCore(
                BuildTarget.Switch,
                format,
                baseWidth,
                baseHeight,
                unityVersion,
                platformBlob,
                swizzledData.Length,
                mipLevel,
                allowDefaultLayoutWhenBlobMissing);
            if (validation.Status != SwitchDeswizzleStatus.Success)
            {
                return validation;
            }

            TryGetFormatInfo(format, out var formatInfo);
            var linear = DeswizzleCore(swizzledData, formatInfo, validation.Width, validation.Height, validation.GobsPerBlock);
            return validation with { DeswizzledData = linear };
        }

        public static SwitchDeswizzleResult TryDeswizzleSliceMipLevel(
            ReadOnlySpan<byte> swizzledBuffer,
            TextureFormat format,
            int baseWidth,
            int baseHeight,
            int sliceCount,
            int mipCount,
            int[]? unityVersion,
            byte[]? platformBlob,
            int sliceIndex,
            int mipLevel = 0,
            bool allowDefaultLayoutWhenBlobMissing = false)
        {
            var validation = ValidateSliceLayout(
                BuildTarget.Switch,
                format,
                baseWidth,
                baseHeight,
                sliceCount,
                mipCount,
                unityVersion,
                platformBlob,
                swizzledBuffer.Length,
                sliceIndex,
                mipLevel,
                allowDefaultLayoutWhenBlobMissing);
            if (validation.Status != SwitchDeswizzleStatus.Success)
            {
                return validation;
            }

            if (validation.ByteOffset > int.MaxValue || validation.RequiredSwizzledBytes > int.MaxValue)
            {
                return validation with
                {
                    Status = SwitchDeswizzleStatus.TruncatedData,
                    Diagnostic = $"Nintendo Switch slice offset ({validation.ByteOffset}) or size ({validation.RequiredSwizzledBytes}) exceeds span bounds."
                };
            }

            TryGetFormatInfo(format, out var formatInfo);
            var mipSlice = swizzledBuffer.Slice((int)validation.ByteOffset, (int)validation.RequiredSwizzledBytes);
            var linear = DeswizzleCore(mipSlice, formatInfo, validation.Width, validation.Height, validation.GobsPerBlock);
            return validation with { DeswizzledData = linear };
        }

        public static IReadOnlyList<TextureMipLevelInfo> ComputeSwitchMipChain(Texture2D texture, out SwitchDeswizzleResult? layoutDiagnostic)
        {
            return ComputeSwitchMipChain(texture, sliceIndex: 0, out layoutDiagnostic);
        }

        public static IReadOnlyList<TextureMipLevelInfo> ComputeSwitchMipChain(Texture2D texture, int sliceIndex, out SwitchDeswizzleResult? layoutDiagnostic)
        {
            layoutDiagnostic = null;
            if (texture == null || texture.platform != BuildTarget.Switch)
            {
                return Array.Empty<TextureMipLevelInfo>();
            }

            long availableBytes = Math.Max(0L, texture.image_data?.LongSize ?? 0L);
            if (texture.m_Width <= 0 || texture.m_Height <= 0)
            {
                layoutDiagnostic = new SwitchDeswizzleResult(
                    SwitchDeswizzleStatus.InvalidDimensions,
                    null,
                    texture.m_Width,
                    texture.m_Height,
                    0,
                    0,
                    $"Invalid Nintendo Switch texture dimensions {texture.m_Width}x{texture.m_Height}.");
                return Array.Empty<TextureMipLevelInfo>();
            }

            int maxPossibleMips = ComputeMaxMipLevels(texture.m_Width, texture.m_Height);
            int targetMipCount = texture.m_MipCount > 0
                ? Math.Min(texture.m_MipCount, maxPossibleMips)
                : (texture.m_MipMap ? maxPossibleMips : 1);
            int declaredSlices = Math.Max(1, texture.m_ImageCount);

            if (!TryComputeSliceLayout(
                texture.m_TextureFormat,
                texture.m_Width,
                texture.m_Height,
                declaredSlices,
                targetMipCount,
                texture.version,
                texture.m_PlatformBlob,
                out var sliceLayout,
                out var layoutFailure))
            {
                layoutDiagnostic = layoutFailure;
                return new[]
                {
                    new TextureMipLevelInfo(0, texture.m_Width, texture.m_Height, 0, 0, IsAvailable: false)
                };
            }

            var mip0Validation = ValidateSliceLayout(
                BuildTarget.Switch,
                texture.m_TextureFormat,
                texture.m_Width,
                texture.m_Height,
                declaredSlices,
                targetMipCount,
                texture.version,
                texture.m_PlatformBlob,
                availableBytes,
                sliceIndex,
                mipLevel: 0);
            layoutDiagnostic = mip0Validation;

            if (sliceIndex < 0 || sliceIndex >= declaredSlices)
            {
                return Array.Empty<TextureMipLevelInfo>();
            }

            long sliceBaseOffset = MultiplySaturating(sliceIndex, sliceLayout!.SliceStrideBytes);
            var levels = new List<TextureMipLevelInfo>(sliceLayout.MipLevels.Count);
            for (int i = 0; i < sliceLayout.MipLevels.Count; i++)
            {
                var mip = sliceLayout.MipLevels[i];
                long absoluteOffset = (sliceBaseOffset <= long.MaxValue - mip.ByteOffset)
                    ? sliceBaseOffset + mip.ByteOffset
                    : long.MaxValue;
                bool isAvailable = mip.ByteSize > 0
                    && absoluteOffset >= 0
                    && absoluteOffset <= availableBytes
                    && mip.ByteSize <= availableBytes - absoluteOffset;

                levels.Add(new TextureMipLevelInfo(
                    mip.Level,
                    mip.Width,
                    mip.Height,
                    absoluteOffset,
                    mip.ByteSize,
                    isAvailable));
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
        /// Exact inverse Tegra X1 block-linear swizzler for a single mip level.
        /// </summary>
        public static byte[] Swizzle(
            ReadOnlySpan<byte> linearData,
            TextureFormat format,
            int baseWidth,
            int baseHeight,
            int blockHeightLog2,
            int mipLevel = 0)
        {
            return SwizzleMipLevel(linearData, format, baseWidth, baseHeight, blockHeightLog2, mipLevel);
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
            if (baseWidth <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(baseWidth));
            }
            if (baseHeight <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(baseHeight));
            }
            if (mipLevel < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(mipLevel));
            }
            if (!TryGetFormatInfo(format, out var formatInfo))
            {
                throw new NotSupportedException($"Unsupported Nintendo Switch texture format: {format}.");
            }
            if (blockHeightLog2 < 0 || blockHeightLog2 > MaxBlockHeightLog2)
            {
                throw new ArgumentOutOfRangeException(nameof(blockHeightLog2));
            }

            int mipWidth = ComputeMipDimension(baseWidth, mipLevel);
            int mipHeight = ComputeMipDimension(baseHeight, mipLevel);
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
            return SwizzleCore(linearData, formatInfo, mipWidth, mipHeight, mipGobsPerBlock);
        }

        /// <summary>
        /// Swizzles a full mip chain for a single slice using exact per-mip block height shrinking
        /// and optional Tegra X1 slice stride alignment (<c>alignUp(sliceSize, blockSize)</c>).
        /// </summary>
        public static byte[] SwizzleMipChain(
            IReadOnlyList<byte[]> linearMips,
            TextureFormat format,
            int baseWidth,
            int baseHeight,
            int blockHeightLog2,
            bool alignToSliceStride = false)
        {
            ArgumentNullException.ThrowIfNull(linearMips);
            if (linearMips.Count == 0)
            {
                throw new ArgumentException("At least one mip level is required.", nameof(linearMips));
            }
            if (baseWidth <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(baseWidth));
            }
            if (baseHeight <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(baseHeight));
            }
            if (!TryGetFormatInfo(format, out var formatInfo))
            {
                throw new NotSupportedException($"Unsupported Nintendo Switch texture format: {format}.");
            }
            if (blockHeightLog2 < 0 || blockHeightLog2 > MaxBlockHeightLog2)
            {
                throw new ArgumentOutOfRangeException(nameof(blockHeightLog2));
            }

            int maxMips = ComputeMaxMipLevels(baseWidth, baseHeight);
            if (linearMips.Count > maxMips)
            {
                throw new ArgumentException($"Mip count {linearMips.Count} exceeds maximum {maxMips} for {baseWidth}x{baseHeight}.", nameof(linearMips));
            }

            int baseGobsPerBlock = 1 << blockHeightLog2;
            long rawSliceBytes = ComputeSwizzledMipChainByteSize(formatInfo, baseWidth, baseHeight, baseGobsPerBlock, linearMips.Count);
            long totalBytes = alignToSliceStride
                ? ComputeSwizzledSliceStrideBytes(formatInfo, baseWidth, baseHeight, baseGobsPerBlock, linearMips.Count)
                : rawSliceBytes;

            var output = new byte[checked((int)totalBytes)];
            int cursor = 0;
            for (int level = 0; level < linearMips.Count; level++)
            {
                var swizzledMip = SwizzleMipLevel(linearMips[level], format, baseWidth, baseHeight, blockHeightLog2, level);
                swizzledMip.CopyTo(output, cursor);
                cursor += swizzledMip.Length;
            }

            return output;
        }

        /// <summary>
        /// Swizzles a multi-slice Texture2DArray or Cubemap with exact Tegra X1 slice stride alignment
        /// (<c>alignUp(sliceSize, GobSizeBytes * mip0GobsPerBlock)</c>) between every slice.
        /// </summary>
        public static byte[] SwizzleSliceArray(
            IReadOnlyList<IReadOnlyList<byte[]>> linearSlicesAndMips,
            TextureFormat format,
            int baseWidth,
            int baseHeight,
            int blockHeightLog2)
        {
            ArgumentNullException.ThrowIfNull(linearSlicesAndMips);
            if (linearSlicesAndMips.Count == 0)
            {
                throw new ArgumentException("At least one slice is required.", nameof(linearSlicesAndMips));
            }

            int mipCount = linearSlicesAndMips[0].Count;
            if (mipCount <= 0)
            {
                throw new ArgumentException("Each slice must contain at least one mip level.", nameof(linearSlicesAndMips));
            }

            if (!TryGetFormatInfo(format, out var formatInfo))
            {
                throw new NotSupportedException($"Unsupported Nintendo Switch texture format: {format}.");
            }
            if (blockHeightLog2 < 0 || blockHeightLog2 > MaxBlockHeightLog2)
            {
                throw new ArgumentOutOfRangeException(nameof(blockHeightLog2));
            }

            long sliceStride = ComputeSwizzledSliceStrideBytes(formatInfo, baseWidth, baseHeight, 1 << blockHeightLog2, mipCount);
            long totalBytes = checked(sliceStride * linearSlicesAndMips.Count);
            var output = new byte[checked((int)totalBytes)];

            for (int slice = 0; slice < linearSlicesAndMips.Count; slice++)
            {
                var sliceMips = linearSlicesAndMips[slice];
                if (sliceMips.Count != mipCount)
                {
                    throw new ArgumentException($"Slice {slice} has {sliceMips.Count} mip levels; expected {mipCount}.", nameof(linearSlicesAndMips));
                }

                var swizzledSlice = SwizzleMipChain(sliceMips, format, baseWidth, baseHeight, blockHeightLog2, alignToSliceStride: true);
                swizzledSlice.CopyTo(output, checked((int)(slice * sliceStride)));
            }

            return output;
        }

        internal static byte[] DeswizzleMipLevelCore(
            ReadOnlySpan<byte> swizzled,
            SwitchTextureFormatInfo formatInfo,
            int mipWidth,
            int mipHeight,
            int mipGobsPerBlock)
        {
            return DeswizzleCore(swizzled, formatInfo, mipWidth, mipHeight, mipGobsPerBlock);
        }

        internal static int DeswizzleMipLevelInto(
            ReadOnlySpan<byte> swizzled,
            SwitchTextureFormatInfo formatInfo,
            int mipWidth,
            int mipHeight,
            int mipGobsPerBlock,
            Span<byte> destination)
        {
            int blocksX = DivideRoundUp(mipWidth, formatInfo.BlockWidth);
            int blocksY = DivideRoundUp(mipHeight, formatInfo.BlockHeight);
            int linearRowBytes = checked(blocksX * formatInfo.BytesPerBlock);
            int linearSize = checked(linearRowBytes * blocksY);
            if (destination.Length < linearSize)
            {
                throw new ArgumentException($"Destination buffer ({destination.Length} bytes) is smaller than required linear mip size ({linearSize} bytes).", nameof(destination));
            }

            int normalizedGobs = NormalizeGobsPerBlock(mipGobsPerBlock);
            long requiredSwizzled = ComputeSwizzledMipByteSize(formatInfo, mipWidth, mipHeight, normalizedGobs);
            if (requiredSwizzled <= 0 || requiredSwizzled > swizzled.Length)
            {
                throw new ArgumentException($"Swizzled buffer ({swizzled.Length} bytes) is smaller than required size ({requiredSwizzled} bytes).", nameof(swizzled));
            }

            int widthInGobs = DivideRoundUp(linearRowBytes, GobWidthBytes);
            int blockHeightRows = normalizedGobs * GobHeightRows;
            long gobRowStride = (long)widthInGobs * normalizedGobs * GobSizeBytes;
            long gobXStride = (long)normalizedGobs * GobSizeBytes;
            int fullSectorsEnd = linearRowBytes & ~(SectorWidthBytes - 1);
            int tailLen = linearRowBytes - fullSectorsEnd;
            ref byte srcBase = ref MemoryMarshal.GetReference(swizzled);
            ref byte dstBase = ref MemoryMarshal.GetReference(destination);

            for (int y = 0; y < blocksY; y++)
            {
                long gobY = y / blockHeightRows;
                int gobInBlock = (y % blockHeightRows) / GobHeightRows;
                int yInGob = y % GobHeightRows;
                int yGobOffset = ((yInGob & 6) << 5) | ((yInGob & 1) << 4);
                long yBase = gobY * gobRowStride + (long)gobInBlock * GobSizeBytes + yGobOffset;
                int linearRowOffset = y * linearRowBytes;

                for (int sectorX = 0; sectorX < fullSectorsEnd; sectorX += SectorWidthBytes)
                {
                    int xGobOffset = ((sectorX & 32) << 3) | ((sectorX & 16) << 1);
                    int swizzledOffset = (int)(yBase + (sectorX >> 6) * gobXStride) + xGobOffset;
                    if (Vector128.IsHardwareAccelerated)
                    {
                        Vector128.LoadUnsafe(ref srcBase, (nuint)swizzledOffset)
                            .StoreUnsafe(ref dstBase, (nuint)(linearRowOffset + sectorX));
                    }
                    else
                    {
                        Unsafe.CopyBlockUnaligned(
                            ref Unsafe.Add(ref dstBase, linearRowOffset + sectorX),
                            ref Unsafe.Add(ref srcBase, swizzledOffset),
                            SectorWidthBytes);
                    }
                }

                if (tailLen > 0)
                {
                    int xGobOffset = ((fullSectorsEnd & 32) << 3) | ((fullSectorsEnd & 16) << 1);
                    int swizzledOffset = (int)(yBase + (fullSectorsEnd >> 6) * gobXStride) + xGobOffset;
                    Unsafe.CopyBlockUnaligned(
                        ref Unsafe.Add(ref dstBase, linearRowOffset + fullSectorsEnd),
                        ref Unsafe.Add(ref srcBase, swizzledOffset),
                        (uint)tailLen);
                }
            }

            return linearSize;
        }

        private static byte[] SwizzleCore(
            ReadOnlySpan<byte> linearData,
            SwitchTextureFormatInfo formatInfo,
            int mipWidth,
            int mipHeight,
            int mipGobsPerBlock)
        {
            int blocksX = DivideRoundUp(mipWidth, formatInfo.BlockWidth);
            int blocksY = DivideRoundUp(mipHeight, formatInfo.BlockHeight);
            int linearRowBytes = checked(blocksX * formatInfo.BytesPerBlock);
            int linearSize = checked(linearRowBytes * blocksY);
            if (linearData.Length < linearSize)
            {
                throw new ArgumentException($"Linear buffer ({linearData.Length} bytes) is smaller than required size ({linearSize} bytes).", nameof(linearData));
            }

            int normalizedGobs = NormalizeGobsPerBlock(mipGobsPerBlock);
            long swizzledSize = ComputeSwizzledMipByteSize(formatInfo, mipWidth, mipHeight, normalizedGobs);
            var swizzled = new byte[checked((int)swizzledSize)];

            int widthInGobs = DivideRoundUp(linearRowBytes, GobWidthBytes);
            int blockHeightRows = normalizedGobs * GobHeightRows;
            long gobRowStride = (long)widthInGobs * normalizedGobs * GobSizeBytes;
            long gobXStride = (long)normalizedGobs * GobSizeBytes;
            int fullSectorsEnd = linearRowBytes & ~(SectorWidthBytes - 1);
            int tailLen = linearRowBytes - fullSectorsEnd;
            ref byte srcBase = ref MemoryMarshal.GetReference(linearData);
            ref byte dstBase = ref MemoryMarshal.GetReference(swizzled.AsSpan());

            // Within every 16-byte-aligned horizontal sector (xInGob & ~15), low 4 bits x3..x0
            // map linearly with stride 1 inside the GOB, so copying up to 16 bytes per sector
            // is exact for ALL pixel/block byte widths including 3B (RGB24), 6B (RGB48), and 12B (RGBFloat).
            for (int y = 0; y < blocksY; y++)
            {
                long gobY = y / blockHeightRows;
                int gobInBlock = (y % blockHeightRows) / GobHeightRows;
                int yInGob = y % GobHeightRows;
                int yGobOffset = ((yInGob & 6) << 5) | ((yInGob & 1) << 4);
                long yBase = gobY * gobRowStride + (long)gobInBlock * GobSizeBytes + yGobOffset;
                int linearRowOffset = y * linearRowBytes;

                for (int sectorX = 0; sectorX < fullSectorsEnd; sectorX += SectorWidthBytes)
                {
                    int xGobOffset = ((sectorX & 32) << 3) | ((sectorX & 16) << 1);
                    int swizzledOffset = (int)(yBase + (sectorX >> 6) * gobXStride) + xGobOffset;
                    if (Vector128.IsHardwareAccelerated)
                    {
                        Vector128.LoadUnsafe(ref srcBase, (nuint)(linearRowOffset + sectorX))
                            .StoreUnsafe(ref dstBase, (nuint)swizzledOffset);
                    }
                    else
                    {
                        Unsafe.CopyBlockUnaligned(
                            ref Unsafe.Add(ref dstBase, swizzledOffset),
                            ref Unsafe.Add(ref srcBase, linearRowOffset + sectorX),
                            SectorWidthBytes);
                    }
                }

                if (tailLen > 0)
                {
                    int xGobOffset = ((fullSectorsEnd & 32) << 3) | ((fullSectorsEnd & 16) << 1);
                    int swizzledOffset = (int)(yBase + (fullSectorsEnd >> 6) * gobXStride) + xGobOffset;
                    Unsafe.CopyBlockUnaligned(
                        ref Unsafe.Add(ref dstBase, swizzledOffset),
                        ref Unsafe.Add(ref srcBase, linearRowOffset + fullSectorsEnd),
                        (uint)tailLen);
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
            int linearRowBytes = checked(blocksX * formatInfo.BytesPerBlock);
            int linearSize = checked(linearRowBytes * blocksY);
            var linear = new byte[linearSize];
            DeswizzleMipLevelInto(swizzled, formatInfo, mipWidth, mipHeight, mipGobsPerBlock, linear);
            return linear;
        }

        private static int NormalizeGobsPerBlock(int gobsPerBlock)
        {
            int clamped = Math.Clamp(gobsPerBlock, 1, 1 << MaxBlockHeightLog2);
            return 1 << BitOperations.Log2((uint)clamped);
        }

        private static int DivideRoundUp(int value, int divisor) => (int)DivideRoundUpLong(value, divisor);
        private static long DivideRoundUpLong(long value, long divisor) => (value + divisor - 1) / divisor;
        private static long AlignUpLong(long value, long alignment)
        {
            if (value <= 0) return 0;
            if (alignment <= 1) return value;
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

#nullable enable
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;

namespace AssetStudio.Editing;

public sealed class Texture2DReplacementSpec
{
    public Texture2DReplacementSpec(
        int width,
        int height,
        TextureFormat format,
        byte[] imageData,
        int mipCount = 1,
        bool? writeToStreamedResS = null,
        string? resSFileName = null)
    {
        if (width <= 0 || width > 16384)
        {
            throw new ArgumentOutOfRangeException(nameof(width), "Texture width must be between 1 and 16384.");
        }
        if (height <= 0 || height > 16384)
        {
            throw new ArgumentOutOfRangeException(nameof(height), "Texture height must be between 1 and 16384.");
        }
        if (imageData == null || imageData.Length == 0)
        {
            throw new ArgumentException("Replacement texture data cannot be empty.", nameof(imageData));
        }

        int maxMips = ComputeMaxMipCount(width, height);
        if (mipCount < 1 || mipCount > maxMips)
        {
            throw new ArgumentOutOfRangeException(nameof(mipCount), $"MipCount must be between 1 and {maxMips} for {width}x{height}.");
        }

        Width = width;
        Height = height;
        Format = format;
        ImageData = imageData;
        MipCount = mipCount;
        WriteToStreamedResS = writeToStreamedResS;
        ResSFileName = resSFileName;
    }

    public int Width { get; }
    public int Height { get; }
    public TextureFormat Format { get; }
    public byte[] ImageData { get; }
    public int MipCount { get; }
    public bool? WriteToStreamedResS { get; }
    public string? ResSFileName { get; }

    public static int ComputeMaxMipCount(int width, int height)
    {
        int mips = 1;
        int w = width;
        int h = height;
        while (w > 1 || h > 1)
        {
            w = Math.Max(1, w >> 1);
            h = Math.Max(1, h >> 1);
            mips++;
        }
        return mips;
    }

    /// <summary>
    /// Creates an RGBA32 replacement payload from top-left-origin RGBA pixels, optionally flipping
    /// rows into Unity's bottom-left origin and generating a full box-filtered mipmap chain.
    /// </summary>
    public static Texture2DReplacementSpec FromRgba32(
        int width,
        int height,
        ReadOnlySpan<byte> rgba32Pixels,
        bool generateMipmaps = false,
        bool flipVerticalForUnity = true,
        bool? writeToStreamedResS = null,
        string? resSFileName = null)
    {
        int expectedBaseSize = checked(width * height * 4);
        if (rgba32Pixels.Length != expectedBaseSize)
        {
            throw new ArgumentException($"Expected {expectedBaseSize} bytes for {width}x{height} RGBA32, got {rgba32Pixels.Length}.", nameof(rgba32Pixels));
        }

        if (!generateMipmaps)
        {
            byte[] level0 = new byte[expectedBaseSize];
            int singleRowBytes = checked(width * 4);
            if (flipVerticalForUnity)
            {
                for (int y = 0; y < height; y++)
                {
                    rgba32Pixels.Slice((height - 1 - y) * singleRowBytes, singleRowBytes).CopyTo(level0.AsSpan(y * singleRowBytes, singleRowBytes));
                }
            }
            else
            {
                rgba32Pixels.CopyTo(level0);
            }
            return new Texture2DReplacementSpec(width, height, TextureFormat.RGBA32, level0, 1, writeToStreamedResS, resSFileName);
        }

        long totalBytes = expectedBaseSize;
        int mipCount = 1;
        int cw = width;
        int ch = height;
        while (cw > 1 || ch > 1)
        {
            cw = Math.Max(1, cw >> 1);
            ch = Math.Max(1, ch >> 1);
            totalBytes = checked(totalBytes + (long)cw * ch * 4L);
            mipCount++;
        }

        byte[] mipChain = new byte[checked((int)totalBytes)];
        int rowBytes = checked(width * 4);
        if (flipVerticalForUnity)
        {
            for (int y = 0; y < height; y++)
            {
                rgba32Pixels.Slice((height - 1 - y) * rowBytes, rowBytes).CopyTo(mipChain.AsSpan(y * rowBytes, rowBytes));
            }
        }
        else
        {
            rgba32Pixels.CopyTo(mipChain.AsSpan(0, expectedBaseSize));
        }

        int prevOffset = 0;
        int dstOffset = expectedBaseSize;
        int curW = width;
        int curH = height;

        while (curW > 1 || curH > 1)
        {
            int nextW = Math.Max(1, curW >> 1);
            int nextH = Math.Max(1, curH >> 1);
            int nextSize = checked(nextW * nextH * 4);

            for (int y = 0; y < nextH; y++)
            {
                int sy0 = Math.Min(curH - 1, y * 2);
                int sy1 = Math.Min(curH - 1, sy0 + 1);
                for (int x = 0; x < nextW; x++)
                {
                    int sx0 = Math.Min(curW - 1, x * 2);
                    int sx1 = Math.Min(curW - 1, sx0 + 1);

                    int o00 = prevOffset + (sy0 * curW + sx0) * 4;
                    int o10 = prevOffset + (sy0 * curW + sx1) * 4;
                    int o01 = prevOffset + (sy1 * curW + sx0) * 4;
                    int o11 = prevOffset + (sy1 * curW + sx1) * 4;
                    int dst = dstOffset + (y * nextW + x) * 4;

                    for (int c = 0; c < 4; c++)
                    {
                        mipChain[dst + c] = (byte)((mipChain[o00 + c] + mipChain[o10 + c] + mipChain[o01 + c] + mipChain[o11 + c] + 2) >> 2);
                    }
                }
            }

            prevOffset = dstOffset;
            dstOffset += nextSize;
            curW = nextW;
            curH = nextH;
        }

        return new Texture2DReplacementSpec(width, height, TextureFormat.RGBA32, mipChain, mipCount, writeToStreamedResS, resSFileName);
    }
}

public sealed record Texture2DEditResult(
    string OutputFilePath,
    string? SidecarResSPath,
    long PathId,
    int Width,
    int Height,
    TextureFormat Format,
    int MipCount,
    bool IsStreamed,
    int PayloadByteCount,
    UnityFsRepackResult? BundleRepackResult = null);

/// <summary>
/// Creates verified edited copies of legacy and modern Unity SerializedFiles and UnityFS/UnityWeb/UnityRaw
/// bundles with replaced Texture2D payloads, mipmaps, and optional .resS streaming sidecars.
/// </summary>
public static class Texture2DEditor
{
    public static Texture2DEditResult WriteStandaloneEditedCopy(
        string sourcePath,
        long pathId,
        Texture2DReplacementSpec replacement,
        string outputPath)
    {
        ArgumentNullException.ThrowIfNull(replacement);
        sourcePath = Path.GetFullPath(sourcePath);
        outputPath = Path.GetFullPath(outputPath);
        if (File.Exists(outputPath))
        {
            throw new IOException($"Output already exists: '{outputPath}'.");
        }

        string sourceDir = Path.GetDirectoryName(sourcePath) ?? string.Empty;
        string outputDir = Path.GetDirectoryName(outputPath) ?? string.Empty;
        string outputFileName = Path.GetFileName(outputPath);

        var staging = Directory.CreateTempSubdirectory("AssetStudioTex-");
        try
        {
            string stagedCabPath = Path.Combine(staging.FullName, "edited.assets");
            int sidecarCounter = 0;

            PatchSerializedFile(
                sourcePath,
                stagedCabPath,
                pathId,
                replacement,
                bundleEntryName: null,
                resolveExistingResSFile: resName =>
                {
                    string candidate = Path.Combine(sourceDir, Path.GetFileName(resName));
                    return File.Exists(candidate) ? candidate : null;
                },
                allocateOutputResSFile: _ => Path.Combine(staging.FullName, $"sidecar_{sidecarCounter++}.resS"),
                defaultResSFileName: outputFileName + ".resS",
                out bool isStreamed,
                out string? resSEntryName,
                out string? stagedResSPath);

            string? sidecarOutputPath = null;
            if (isStreamed && !string.IsNullOrEmpty(resSEntryName) && stagedResSPath != null)
            {
                string resFileOnly = Path.GetFileName(resSEntryName);
                sidecarOutputPath = Path.Combine(outputDir, resFileOnly);
                if (File.Exists(sidecarOutputPath))
                {
                    throw new IOException($"Sidecar output already exists: '{sidecarOutputPath}'.");
                }
            }

            bool publishedSidecar = false;
            bool publishedOutput = false;
            try
            {
                if (sidecarOutputPath != null && stagedResSPath != null)
                {
                    PublishStagedFileAtomic(stagedResSPath, sidecarOutputPath);
                    publishedSidecar = true;
                }

                PublishStagedFileAtomic(stagedCabPath, outputPath);
                publishedOutput = true;

                VerifyTextureOnDisk(outputPath, pathId, replacement);
            }
            catch
            {
                if (publishedOutput)
                {
                    try { if (File.Exists(outputPath)) File.Delete(outputPath); } catch { }
                }
                if (publishedSidecar && sidecarOutputPath != null)
                {
                    try { if (File.Exists(sidecarOutputPath)) File.Delete(sidecarOutputPath); } catch { }
                }
                throw;
            }

            return new Texture2DEditResult(
                OutputFilePath: outputPath,
                SidecarResSPath: sidecarOutputPath,
                PathId: pathId,
                Width: replacement.Width,
                Height: replacement.Height,
                Format: replacement.Format,
                MipCount: replacement.MipCount,
                IsStreamed: isStreamed,
                PayloadByteCount: replacement.ImageData.Length);
        }
        finally
        {
            try { staging.Delete(recursive: true); } catch { }
        }
    }

    public static Texture2DEditResult WriteBundleEditedCopy(
        string sourceBundlePath,
        string serializedEntryName,
        long pathId,
        Texture2DReplacementSpec replacement,
        string outputBundlePath) =>
        WriteBundleEditedCopyCore(sourceBundlePath, serializedEntryName, pathId, replacement, outputBundlePath, compression: null);

    public static Texture2DEditResult WriteBundleEditedCopy(
        string sourceBundlePath,
        string serializedEntryName,
        long pathId,
        Texture2DReplacementSpec replacement,
        string outputBundlePath,
        UnityFsCompressionMode compression) =>
        WriteBundleEditedCopyCore(sourceBundlePath, serializedEntryName, pathId, replacement, outputBundlePath, compression);

    public static Texture2DEditResult WriteBundleEditedCopy(
        string sourceBundlePath,
        string serializedEntryName,
        long pathId,
        Texture2DReplacementSpec replacement,
        string outputBundlePath,
        UnityFsCompressionMode? compression) =>
        WriteBundleEditedCopyCore(sourceBundlePath, serializedEntryName, pathId, replacement, outputBundlePath, compression);

    private static Texture2DEditResult WriteBundleEditedCopyCore(
        string sourceBundlePath,
        string serializedEntryName,
        long pathId,
        Texture2DReplacementSpec replacement,
        string outputBundlePath,
        UnityFsCompressionMode? compression)
    {
        ArgumentNullException.ThrowIfNull(replacement);
        if (string.IsNullOrWhiteSpace(serializedEntryName))
        {
            throw new ArgumentException("Serialized entry name is required.", nameof(serializedEntryName));
        }

        bool isStreamed = false;
        string? resSEntryName = null;

        var staging = Directory.CreateTempSubdirectory("AssetStudioTex-");
        try
        {
            var repack = UnityFsEditEntries.RepackStreaming(
                sourceBundlePath,
                outputBundlePath,
                bundle =>
                {
                    string runDir = Path.Combine(staging.FullName, Guid.NewGuid().ToString("N"));
                    Directory.CreateDirectory(runDir);

                    var target = UnityFsEditEntries.SerializedNode(bundle, serializedEntryName);
                    string stagedOriginalCab = Path.Combine(runDir, "original.assets");
                    string stagedEditedCab = Path.Combine(runDir, "edited.assets");
                    UnityFsEditEntries.ExtractEntryToFile(bundle, target, stagedOriginalCab);

                    int sidecarCounter = 0;
                    string? existingResEntryPath = null;

                    PatchSerializedFile(
                        stagedOriginalCab,
                        stagedEditedCab,
                        pathId,
                        replacement,
                        bundleEntryName: serializedEntryName,
                        resolveExistingResSFile: resName =>
                        {
                            string fileOnly = Path.GetFileName(resName);
                            var existingRes = UnityFsEditEntries.FindResource(bundle, fileOnly);
                            if (existingRes == null)
                            {
                                return null;
                            }

                            existingResEntryPath = existingRes.path;
                            string stagedSrcRes = Path.Combine(runDir, $"source_{sidecarCounter++}.resS");
                            UnityFsEditEntries.ExtractEntryToFile(bundle, existingRes, stagedSrcRes);
                            return stagedSrcRes;
                        },
                        allocateOutputResSFile: _ => Path.Combine(runDir, $"updated_{sidecarCounter++}.resS"),
                        defaultResSFileName: serializedEntryName + ".resS",
                        out bool wroteStreamed,
                        out string? resolvedResSName,
                        out string? updatedResSPath);

                    isStreamed = wroteStreamed;
                    resSEntryName = resolvedResSName;

                    var mutations = new List<UnityFsStreamEntryMutation>(2)
                    {
                        UnityFsStreamEntryMutation.FromFile(serializedEntryName, stagedEditedCab)
                    };

                    if (wroteStreamed && !string.IsNullOrEmpty(resolvedResSName) && updatedResSPath != null)
                    {
                        string fileOnly = Path.GetFileName(resolvedResSName);
                        string entryPath = existingResEntryPath
                            ?? UnityFsEditEntries.FindResource(bundle, fileOnly)?.path
                            ?? fileOnly;
                        mutations.Add(UnityFsStreamEntryMutation.FromFile(entryPath, updatedResSPath, flagsIfAdded: 0u));
                    }

                    return mutations;
                },
                compression);

            try
            {
                VerifyTextureOnDisk(outputBundlePath, pathId, replacement);
            }
            catch
            {
                try { if (File.Exists(outputBundlePath)) File.Delete(outputBundlePath); } catch { }
                throw;
            }

            return new Texture2DEditResult(
                OutputFilePath: outputBundlePath,
                SidecarResSPath: resSEntryName,
                PathId: pathId,
                Width: replacement.Width,
                Height: replacement.Height,
                Format: replacement.Format,
                MipCount: replacement.MipCount,
                IsStreamed: isStreamed,
                PayloadByteCount: replacement.ImageData.Length,
                BundleRepackResult: repack);
        }
        finally
        {
            try { staging.Delete(recursive: true); } catch { }
        }
    }

    internal static void PatchSerializedFile(
        string sourcePath,
        string outputPath,
        long pathId,
        Texture2DReplacementSpec replacement,
        string? bundleEntryName,
        Func<string, string?> resolveExistingResSFile,
        Func<string, string> allocateOutputResSFile,
        string defaultResSFileName,
        out bool wroteStreamed,
        out string? resSEntryFileName,
        out string? updatedResSFilePath,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(replacement);
        ArgumentNullException.ThrowIfNull(resolveExistingResSFile);
        ArgumentNullException.ThrowIfNull(allocateOutputResSFile);

        bool localStreamed = false;
        string? localResSName = null;
        string? localResSPath = null;

        SerializedFileObjectPatcher.PatchSingleObjectFile(
            sourcePath,
            outputPath,
            pathId,
            ClassIDType.Texture2D,
            ctx =>
            {
                var profile = UnityFormatProfile.FromSerializedFile(ctx.SerializedFile);
                bool isBigEndian = ValidateEndiannessAndFormat(profile, replacement);
                ValidateTextureMipCount(profile, replacement);

                byte[] objBytes = ctx.ReadTargetObjectBytes();
                var localInfo = CreateLocalObjectInfo(ctx.TargetInfo);
                var typeTree = ctx.TargetInfo.serializedType?.m_Type;
                bool hasTypeTree = typeTree != null && typeTree.m_Nodes.Count > 0;

                Texture2D currentTex = InspectTexture2D(ctx.SerializedFile, localInfo, objBytes, isBigEndian);
                bool supportsStreamData = SupportsStreamData(profile, hasTypeTree ? typeTree : null);
                if (!supportsStreamData && replacement.WriteToStreamedResS == true)
                {
                    throw new NotSupportedException(
                        $"Streamed .resS Texture2D payloads require Unity 5.3 or newer with m_StreamData support (file is Unity {ctx.SerializedFile.unityVersion}).");
                }

                bool existingStreamed = supportsStreamData
                    && !string.IsNullOrEmpty(currentTex.m_StreamData?.path)
                    && currentTex.m_StreamData.size > 0;
                bool useStreamed = supportsStreamData && (replacement.WriteToStreamedResS ?? existingStreamed);
                localStreamed = useStreamed;

                ulong streamOffset = 0;
                uint streamSize = 0;
                string streamPath = string.Empty;

                if (useStreamed)
                {
                    long maxStreamOffset = ResolveMaxStreamingOffset(profile, hasTypeTree ? typeTree : null);
                    string existingStreamPath = currentTex.m_StreamData?.path ?? string.Empty;
                    string targetResFileName = ResolveTargetResSFileName(replacement, existingStreamPath, defaultResSFileName);
                    localResSName = targetResFileName;
                    streamPath = ResolveStreamDescriptorPath(bundleEntryName, existingStreamPath, targetResFileName);

                    string? existingResFile = resolveExistingResSFile(targetResFileName);
                    string outputResFile = allocateOutputResSFile(targetResFileName);

                    var patchResult = ExternalResourceStreamPatcher.PatchResource(
                        ExternalResourcePatchRequest.FromBytes(
                            sourceResourcePath: existingResFile,
                            outputResourcePath: outputResFile,
                            payloadBytes: replacement.ImageData,
                            assetKind: ExternalResourceAssetKind.Texture2D,
                            writeMode: ExternalResourceWriteMode.AppendAligned,
                            alignment: 16,
                            descriptorPath: streamPath,
                            bundleEntryName: bundleEntryName,
                            overwriteOutput: true,
                            maxOffset: maxStreamOffset),
                        maxOffset: maxStreamOffset);

                    localResSPath = patchResult.OutputResourcePath;
                    streamOffset = checked((ulong)patchResult.Descriptor.Offset);
                    streamSize = checked((uint)patchResult.Descriptor.Size);
                }

                byte[] inlineImageBytes = useStreamed ? Array.Empty<byte>() : replacement.ImageData;
                bool preservePlatformBlob = currentTex.m_Width == replacement.Width
                    && currentTex.m_Height == replacement.Height
                    && currentTex.m_TextureFormat == replacement.Format;

                return hasTypeTree
                    ? RewriteTexture2DByTypeTree(ctx.SerializedFile, localInfo, typeTree!, objBytes, replacement, inlineImageBytes, streamOffset, streamSize, streamPath, preservePlatformBlob, isBigEndian)
                    : RewriteTexture2DBinary(profile, objBytes, replacement, inlineImageBytes, streamOffset, streamSize, streamPath, preservePlatformBlob);
            },
            overwriteOutput: true,
            cancellationToken: cancellationToken,
            allowBigEndian: AllowBigEndianForFile(sourcePath));

        wroteStreamed = localStreamed;
        resSEntryFileName = localResSName;
        updatedResSFilePath = localResSPath;
    }

    internal static byte[] PatchSerializedFileBytes(
        byte[] originalSerializedBytes,
        long pathId,
        Texture2DReplacementSpec replacement,
        string? bundleEntryName,
        Func<string, byte[]?> resolveExistingResSBytes,
        string defaultResSFileName,
        out bool wroteStreamed,
        out string? resSEntryFileName,
        out byte[]? updatedResSBytes)
    {
        bool localStreamed = false;
        string? localResSName = null;
        byte[]? localResSBytes = null;

        byte[] edited = SerializedFileObjectPatcher.PatchSingleObject(
            originalSerializedBytes,
            pathId,
            ClassIDType.Texture2D,
            ctx =>
            {
                var profile = UnityFormatProfile.FromSerializedFile(ctx.SerializedFile);
                bool isBigEndian = ValidateEndiannessAndFormat(profile, replacement);
                ValidateTextureMipCount(profile, replacement);

                byte[] objBytes = ctx.FileBytes.AsSpan(checked((int)ctx.TargetInfo.byteStart), checked((int)ctx.TargetInfo.byteSize)).ToArray();
                var localInfo = CreateLocalObjectInfo(ctx.TargetInfo);
                var typeTree = ctx.TargetInfo.serializedType?.m_Type;
                bool hasTypeTree = typeTree != null && typeTree.m_Nodes.Count > 0;

                Texture2D currentTex = InspectTexture2D(ctx.SerializedFile, localInfo, objBytes, isBigEndian);
                bool supportsStreamData = SupportsStreamData(profile, hasTypeTree ? typeTree : null);
                if (!supportsStreamData && replacement.WriteToStreamedResS == true)
                {
                    throw new NotSupportedException(
                        $"Streamed .resS Texture2D payloads require Unity 5.3 or newer with m_StreamData support (file is Unity {ctx.SerializedFile.unityVersion}).");
                }

                bool existingStreamed = supportsStreamData
                    && !string.IsNullOrEmpty(currentTex.m_StreamData?.path)
                    && currentTex.m_StreamData.size > 0;
                bool useStreamed = supportsStreamData && (replacement.WriteToStreamedResS ?? existingStreamed);
                localStreamed = useStreamed;

                ulong streamOffset = 0;
                uint streamSize = 0;
                string streamPath = string.Empty;

                if (useStreamed)
                {
                    long maxStreamOffset = ResolveMaxStreamingOffset(profile, hasTypeTree ? typeTree : null);
                    string existingStreamPath = currentTex.m_StreamData?.path ?? string.Empty;
                    string targetResFileName = ResolveTargetResSFileName(replacement, existingStreamPath, defaultResSFileName);
                    localResSName = targetResFileName;

                    byte[]? existingResBytes = resolveExistingResSBytes(targetResFileName);
                    long appendOffset = existingResBytes != null
                        ? SerializedFileObjectPatcher.Align64(existingResBytes.LongLength, 16)
                        : 0;
                    if (appendOffset > maxStreamOffset)
                    {
                        throw new OverflowException(
                            $"Planned .resS streaming offset ({appendOffset}) exceeds maximum representable StreamingInfo.offset ({maxStreamOffset}) for Unity {ctx.SerializedFile.unityVersion}.");
                    }

                    long newResLength = checked(appendOffset + replacement.ImageData.LongLength);
                    if (newResLength > Array.MaxLength)
                    {
                        throw new NotSupportedException("Updated .resS sidecar cannot fit in a single byte array.");
                    }

                    var newResBytes = new byte[checked((int)newResLength)];
                    if (existingResBytes != null)
                    {
                        existingResBytes.CopyTo(newResBytes, 0);
                    }
                    replacement.ImageData.CopyTo(newResBytes, checked((int)appendOffset));

                    localResSBytes = newResBytes;
                    streamOffset = checked((ulong)appendOffset);
                    streamSize = checked((uint)replacement.ImageData.Length);
                    streamPath = ResolveStreamDescriptorPath(bundleEntryName, existingStreamPath, targetResFileName);
                }

                byte[] inlineImageBytes = useStreamed ? Array.Empty<byte>() : replacement.ImageData;
                bool preservePlatformBlob = currentTex.m_Width == replacement.Width
                    && currentTex.m_Height == replacement.Height
                    && currentTex.m_TextureFormat == replacement.Format;

                return hasTypeTree
                    ? RewriteTexture2DByTypeTree(ctx.SerializedFile, localInfo, typeTree!, objBytes, replacement, inlineImageBytes, streamOffset, streamSize, streamPath, preservePlatformBlob, isBigEndian)
                    : RewriteTexture2DBinary(profile, objBytes, replacement, inlineImageBytes, streamOffset, streamSize, streamPath, preservePlatformBlob);
            },
            allowBigEndian: AllowBigEndianForHeader(originalSerializedBytes));

        wroteStreamed = localStreamed;
        resSEntryFileName = localResSName;
        updatedResSBytes = localResSBytes;
        return edited;
    }

    private static bool ValidateEndiannessAndFormat(UnityFormatProfile profile, Texture2DReplacementSpec replacement)
    {
        bool isBigEndian = profile.IsBigEndian;
        if (isBigEndian && !EditFormatCapabilities.SupportsBigEndianSerializedFile(profile.Format))
        {
            throw new NotSupportedException($"Unsupported big-endian serialized file format {(uint)profile.Format} for Texture2D editing.");
        }
        if (isBigEndian && !IsBigEndianSupportedPixelFormat(replacement.Format))
        {
            throw new NotSupportedException(
                $"Big-endian Texture2D pixel-data replacement is not supported for multi-byte texel format '{replacement.Format}'. " +
                "Only byte-ordered or block-compressed formats (RGBA32, ARGB32, BGRA32, RGB24, Alpha8, R8, DXT/BC, ETC/EAC, ASTC) are supported.");
        }
        return isBigEndian;
    }

    private static void ValidateTextureMipCount(UnityFormatProfile profile, Texture2DReplacementSpec replacement)
    {
        if (profile.HasTextureMipCount || replacement.MipCount <= 1)
        {
            return;
        }

        int maxMips = Texture2DReplacementSpec.ComputeMaxMipCount(replacement.Width, replacement.Height);
        if (replacement.MipCount != maxMips)
        {
            throw new NotSupportedException(
                $"Unity < 5.2 Texture2D only stores a boolean m_MipMap flag (single-mip count 1 or full mipmap chain of {maxMips} levels for {replacement.Width}x{replacement.Height}); partial mip count {replacement.MipCount} is not supported.");
        }
    }

    private static bool SupportsStreamData(UnityFormatProfile profile, TypeTree? typeTree)
    {
        if (!profile.HasTextureStreamData)
        {
            return false;
        }

        if (typeTree is { m_Nodes.Count: > 0 })
        {
            return HasTopLevelNode(typeTree, "m_StreamData");
        }

        return true;
    }

    private static bool HasTopLevelNode(TypeTree typeTree, string nodeName)
    {
        var nodes = typeTree.m_Nodes;
        for (int i = 1; i < nodes.Count; i++)
        {
            if (nodes[i].m_Level == 1 && nodes[i].m_Name == nodeName)
            {
                return true;
            }
        }
        return false;
    }

    private static long ResolveMaxStreamingOffset(UnityFormatProfile profile, TypeTree? typeTree)
    {
        long maxOffset = profile.MaxStreamingInfoOffset;
        if (typeTree is { m_Nodes.Count: > 0 })
        {
            var nodes = typeTree.m_Nodes;
            var nextSibling = TypeTreeHelper.GetNextSiblingTable(nodes);
            for (int i = 1; i < nodes.Count; i++)
            {
                if (nodes[i].m_Level == 1 && nodes[i].m_Name == "m_StreamData")
                {
                    int end = nextSibling[i];
                    for (int c = i + 1; c < end; c++)
                    {
                        if (nodes[c].m_Name == "offset")
                        {
                            bool is64Bit = nodes[c].m_Type is "UInt64" or "unsigned long long" or "FileSize" or "SInt64" or "long long";
                            if (!is64Bit)
                            {
                                maxOffset = Math.Min(maxOffset, uint.MaxValue);
                            }
                            break;
                        }
                    }
                    break;
                }
            }
        }
        return maxOffset;
    }

    private static bool IsBigEndianSupportedPixelFormat(TextureFormat format) => format is
        TextureFormat.RGBA32
        or TextureFormat.ARGB32
        or TextureFormat.BGRA32
        or TextureFormat.RGB24
        or TextureFormat.BGR24
        or TextureFormat.Alpha8
        or TextureFormat.R8
        or TextureFormat.DXT1
        or TextureFormat.DXT3
        or TextureFormat.DXT5
        or TextureFormat.DXT1Crunched
        or TextureFormat.DXT5Crunched
        or TextureFormat.BC4
        or TextureFormat.BC5
        or TextureFormat.BC6H
        or TextureFormat.BC7
        or TextureFormat.ETC_RGB4
        or TextureFormat.ETC2_RGB
        or TextureFormat.ETC2_RGBA1
        or TextureFormat.ETC2_RGBA8
        or TextureFormat.ETC_RGB4_3DS
        or TextureFormat.ETC_RGBA8_3DS
        or TextureFormat.ETC_RGB4Crunched
        or TextureFormat.ETC2_RGBA8Crunched
        or TextureFormat.EAC_R
        or TextureFormat.EAC_R_SIGNED
        or TextureFormat.EAC_RG
        or TextureFormat.EAC_RG_SIGNED
        or TextureFormat.ASTC_RGB_4x4
        or TextureFormat.ASTC_RGB_5x5
        or TextureFormat.ASTC_RGB_6x6
        or TextureFormat.ASTC_RGB_8x8
        or TextureFormat.ASTC_RGB_10x10
        or TextureFormat.ASTC_RGB_12x12
        or TextureFormat.ASTC_RGBA_4x4
        or TextureFormat.ASTC_RGBA_5x5
        or TextureFormat.ASTC_RGBA_6x6
        or TextureFormat.ASTC_RGBA_8x8
        or TextureFormat.ASTC_RGBA_10x10
        or TextureFormat.ASTC_RGBA_12x12
        or TextureFormat.ASTC_HDR_4x4
        or TextureFormat.ASTC_HDR_5x5
        or TextureFormat.ASTC_HDR_6x6
        or TextureFormat.ASTC_HDR_8x8
        or TextureFormat.ASTC_HDR_10x10
        or TextureFormat.ASTC_HDR_12x12;

    private static Texture2D InspectTexture2D(SerializedFile file, ObjectInfo localInfo, byte[] objBytes, bool isBigEndian)
    {
        using var objMs = new ReadOnlyMemoryStream(objBytes);
        using var objFr = FileReader.OpenPlain("inspect.assets", objMs);
        objFr.Endian = isBigEndian ? EndianType.BigEndian : EndianType.LittleEndian;
        var objReader = new ObjectReader(objFr, file, localInfo);
        return new Texture2D(objReader);
    }

    private static ObjectInfo CreateLocalObjectInfo(ObjectInfo target) => new()
    {
        byteStart = 0,
        byteSize = target.byteSize,
        typeID = target.typeID,
        classID = target.classID,
        isDestroyed = target.isDestroyed,
        stripped = target.stripped,
        m_PathID = target.m_PathID,
        serializedType = target.serializedType
    };

    private static string ResolveTargetResSFileName(Texture2DReplacementSpec replacement, string existingStreamPath, string defaultResSFileName) =>
        !string.IsNullOrWhiteSpace(replacement.ResSFileName)
            ? Path.GetFileName(replacement.ResSFileName!)
            : (!string.IsNullOrWhiteSpace(existingStreamPath)
                ? Path.GetFileName(existingStreamPath)
                : Path.GetFileName(defaultResSFileName));

    private static string ResolveStreamDescriptorPath(string? bundleEntryName, string existingStreamPath, string targetResFileName)
    {
        if (!string.IsNullOrWhiteSpace(bundleEntryName))
        {
            return !string.IsNullOrWhiteSpace(existingStreamPath)
                && existingStreamPath.StartsWith("archive:/", StringComparison.OrdinalIgnoreCase)
                && string.Equals(Path.GetFileName(existingStreamPath), targetResFileName, StringComparison.OrdinalIgnoreCase)
                    ? existingStreamPath
                    : $"archive:/{bundleEntryName}/{targetResFileName}";
        }
        return targetResFileName;
    }

    private static byte[] RewriteTexture2DByTypeTree(
        SerializedFile file,
        ObjectInfo localInfo,
        TypeTree typeTree,
        byte[] originalObjectBytes,
        Texture2DReplacementSpec replacement,
        byte[] inlineImageBytes,
        ulong streamOffset,
        uint streamSize,
        string streamPath,
        bool preservePlatformBlob,
        bool isBigEndian)
    {
        var nodes = typeTree.m_Nodes;
        var nextSibling = TypeTreeHelper.GetNextSiblingTable(nodes);

        using var inMs = new ReadOnlyMemoryStream(originalObjectBytes);
        using var inFr = FileReader.OpenPlain("tex.assets", inMs);
        inFr.Endian = isBigEndian ? EndianType.BigEndian : EndianType.LittleEndian;
        var reader = new ObjectReader(inFr, file, localInfo);
        reader.Reset();

        using var outMs = new MemoryStream(originalObjectBytes.Length + inlineImageBytes.Length + 64);

        for (int i = 1; i < nodes.Count; i++)
        {
            var node = nodes[i];
            long fieldStart = reader.Position;

            switch (node.m_Name)
            {
                case "m_Width":
                    TypeTreeHelper.SkipNode(nodes, nextSibling, reader, ref i);
                    EndianWriteHelper.WriteInt32(outMs, replacement.Width, isBigEndian);
                    AlignOutputIfNeeded(outMs, node);
                    break;
                case "m_Height":
                    TypeTreeHelper.SkipNode(nodes, nextSibling, reader, ref i);
                    EndianWriteHelper.WriteInt32(outMs, replacement.Height, isBigEndian);
                    AlignOutputIfNeeded(outMs, node);
                    break;
                case "m_CompleteImageSize":
                    TypeTreeHelper.SkipNode(nodes, nextSibling, reader, ref i);
                    EndianWriteHelper.WriteUInt32(outMs, checked((uint)replacement.ImageData.Length), isBigEndian);
                    AlignOutputIfNeeded(outMs, node);
                    break;
                case "m_MipsStripped":
                    TypeTreeHelper.SkipNode(nodes, nextSibling, reader, ref i);
                    EndianWriteHelper.WriteInt32(outMs, 0, isBigEndian);
                    AlignOutputIfNeeded(outMs, node);
                    break;
                case "m_TextureFormat":
                    TypeTreeHelper.SkipNode(nodes, nextSibling, reader, ref i);
                    EndianWriteHelper.WriteInt32(outMs, (int)replacement.Format, isBigEndian);
                    AlignOutputIfNeeded(outMs, node);
                    break;
                case "m_MipCount":
                    TypeTreeHelper.SkipNode(nodes, nextSibling, reader, ref i);
                    EndianWriteHelper.WriteInt32(outMs, replacement.MipCount, isBigEndian);
                    AlignOutputIfNeeded(outMs, node);
                    break;
                case "m_MipMap":
                    TypeTreeHelper.SkipNode(nodes, nextSibling, reader, ref i);
                    outMs.WriteByte(replacement.MipCount > 1 ? (byte)1 : (byte)0);
                    AlignOutputIfNeeded(outMs, node);
                    break;
                case "m_PlatformBlob":
                    {
                        bool blobAlign = (node.m_MetaFlag & 0x4000) != 0
                            || (i + 1 < nodes.Count && nodes[i + 1].m_Type == "Array" && (nodes[i + 1].m_MetaFlag & 0x4000) != 0);
                        TypeTreeHelper.SkipNode(nodes, nextSibling, reader, ref i);
                        if (preservePlatformBlob)
                        {
                            long blobFieldEnd = reader.Position;
                            outMs.Write(originalObjectBytes, checked((int)fieldStart), checked((int)(blobFieldEnd - fieldStart)));
                        }
                        else
                        {
                            EndianWriteHelper.WriteInt32(outMs, 0, isBigEndian);
                            if (blobAlign)
                            {
                                EndianWriteHelper.WriteAlign4(outMs);
                            }
                        }
                        break;
                    }
                case "image data":
                case "image_data":
                    {
                        bool blobAlign = (node.m_MetaFlag & 0x4000) != 0
                            || (i + 1 < nodes.Count && nodes[i + 1].m_Type == "Array" && (nodes[i + 1].m_MetaFlag & 0x4000) != 0);
                        TypeTreeHelper.SkipNode(nodes, nextSibling, reader, ref i);
                        EndianWriteHelper.WriteInt32(outMs, inlineImageBytes.Length, isBigEndian);
                        if (inlineImageBytes.Length > 0)
                        {
                            outMs.Write(inlineImageBytes);
                        }
                        if (blobAlign)
                        {
                            EndianWriteHelper.WriteAlign4(outMs);
                        }
                        break;
                    }
                case "m_StreamData":
                    WriteStreamingInfoFromTypeTree(nodes, nextSibling, reader, ref i, outMs, streamOffset, streamSize, streamPath, isBigEndian);
                    break;
                default:
                    TypeTreeHelper.SkipNode(nodes, nextSibling, reader, ref i);
                    long fieldEnd = reader.Position;
                    int rawLen = checked((int)(fieldEnd - fieldStart));
                    outMs.Write(originalObjectBytes, checked((int)fieldStart), rawLen);
                    break;
            }
        }

        if (reader.Position != localInfo.byteSize)
        {
            throw new InvalidDataException($"Texture2D TypeTree consumed {reader.Position} of {localInfo.byteSize} bytes.");
        }

        return outMs.ToArray();
    }

    private static void WriteStreamingInfoFromTypeTree(
        List<TypeTreeNode> nodes,
        int[] nextSibling,
        ObjectReader reader,
        ref int nodeIndex,
        MemoryStream outMs,
        ulong offset,
        uint size,
        string path,
        bool isBigEndian)
    {
        var root = nodes[nodeIndex];
        int end = nextSibling[nodeIndex];
        for (int c = nodeIndex + 1; c < end; c++)
        {
            var child = nodes[c];
            switch (child.m_Name)
            {
                case "offset":
                    TypeTreeHelper.SkipNode(nodes, nextSibling, reader, ref c);
                    if (child.m_Type is "UInt64" or "unsigned long long" or "FileSize" or "SInt64" or "long long")
                    {
                        EndianWriteHelper.WriteUInt64(outMs, offset, isBigEndian);
                    }
                    else
                    {
                        EndianWriteHelper.WriteUInt32(outMs, checked((uint)offset), isBigEndian);
                    }
                    AlignOutputIfNeeded(outMs, child);
                    break;
                case "size":
                    TypeTreeHelper.SkipNode(nodes, nextSibling, reader, ref c);
                    EndianWriteHelper.WriteUInt32(outMs, size, isBigEndian);
                    AlignOutputIfNeeded(outMs, child);
                    break;
                case "path":
                    TypeTreeHelper.SkipNode(nodes, nextSibling, reader, ref c);
                    EndianWriteHelper.WriteAlignedString(outMs, path, isBigEndian);
                    break;
                default:
                    long startPos = reader.Position;
                    TypeTreeHelper.SkipNode(nodes, nextSibling, reader, ref c);
                    long len = reader.Position - startPos;
                    reader.Position = startPos;
                    outMs.Write(reader.ReadBytes(checked((int)len)));
                    break;
            }
        }
        if ((root.m_MetaFlag & 0x4000) != 0)
        {
            reader.AlignStream();
            EndianWriteHelper.WriteAlign4(outMs);
        }
        nodeIndex = end - 1;
    }

    private static byte[] RewriteTexture2DBinary(
        UnityFormatProfile profile,
        byte[] objBytes,
        Texture2DReplacementSpec replacement,
        byte[] inlineImageBytes,
        ulong streamOffset,
        uint streamSize,
        string streamPath,
        bool preservePlatformBlob)
    {
        bool isBigEndian = profile.IsBigEndian;
        using var inMs = new ReadOnlyMemoryStream(objBytes);
        using var br = new EndianBinaryReader(inMs, isBigEndian ? EndianType.BigEndian : EndianType.LittleEndian);
        using var outMs = new MemoryStream(objBytes.Length + inlineImageBytes.Length + 64);

        int editorPrefixSize = profile.GetEditorExtensionPrefixByteSize();
        if (editorPrefixSize > 0)
        {
            if (objBytes.Length < editorPrefixSize)
            {
                throw new InvalidDataException($"Texture2D payload ({objBytes.Length} bytes) is shorter than EditorExtension prefix ({editorPrefixSize} bytes).");
            }
            outMs.Write(objBytes, 0, editorPrefixSize);
            inMs.Position = editorPrefixSize;
        }

        // m_Name (aligned string)
        int nameLen = br.ReadInt32();
        if (nameLen < 0 || nameLen > objBytes.Length - inMs.Position)
        {
            throw new InvalidDataException("Invalid Texture2D m_Name length.");
        }
        byte[] nameBytes = br.ReadBytes(nameLen);
        AlignReader4(inMs);
        EndianWriteHelper.WriteInt32(outMs, nameLen, isBigEndian);
        outMs.Write(nameBytes);
        EndianWriteHelper.WriteAlign4(outMs);

        // m_ForcedFallbackFormat + m_DownscaleFallback (2017.3..2023.1) + m_IsAlphaChannelOptional (2020.2+)
        if (profile.VersionAtLeast(2017, 3))
        {
            if (profile.VersionLessThan(2023, 2))
            {
                EndianWriteHelper.WriteInt32(outMs, br.ReadInt32(), isBigEndian); // m_ForcedFallbackFormat
                outMs.WriteByte(br.ReadByte()); // m_DownscaleFallback
            }
            if (profile.VersionAtLeast(2020, 2))
            {
                outMs.WriteByte(br.ReadByte()); // m_IsAlphaChannelOptional
            }
            AlignReader4(inMs);
            EndianWriteHelper.WriteAlign4(outMs);
        }

        // m_Width, m_Height, m_CompleteImageSize
        _ = br.ReadInt32();
        _ = br.ReadInt32();
        _ = br.ReadInt32();
        EndianWriteHelper.WriteInt32(outMs, replacement.Width, isBigEndian);
        EndianWriteHelper.WriteInt32(outMs, replacement.Height, isBigEndian);
        EndianWriteHelper.WriteUInt32(outMs, checked((uint)replacement.ImageData.Length), isBigEndian);

        // m_MipsStripped (2020.1+)
        if (profile.HasTextureMipsStripped)
        {
            _ = br.ReadInt32();
            EndianWriteHelper.WriteInt32(outMs, 0, isBigEndian);
        }

        // Tuanjie m_StreamingEntry
        if (profile.IsTuanjie)
        {
            if (objBytes.Length - inMs.Position < 36)
            {
                throw new InvalidDataException("Truncated Tuanjie Texture2D StreamingResourceEntry header.");
            }
            outMs.Write(br.ReadBytes(32));
            int formatCount = br.ReadInt32();
            if (formatCount < 0 || (long)formatCount * 4 > objBytes.Length - inMs.Position)
            {
                throw new InvalidDataException($"Invalid Tuanjie Texture2D StreamingResourceEntry format count {formatCount}.");
            }
            EndianWriteHelper.WriteInt32(outMs, formatCount, isBigEndian);
            if (formatCount > 0)
            {
                outMs.Write(br.ReadBytes(checked(formatCount * 4)));
            }
        }

        // m_TextureFormat
        _ = br.ReadInt32();
        EndianWriteHelper.WriteInt32(outMs, (int)replacement.Format, isBigEndian);

        // m_MipMap (< 5.2) vs m_MipCount (5.2+)
        if (!profile.HasTextureMipCount)
        {
            _ = br.ReadByte();
            outMs.WriteByte(replacement.MipCount > 1 ? (byte)1 : (byte)0);
        }
        else
        {
            _ = br.ReadInt32();
            EndianWriteHelper.WriteInt32(outMs, replacement.MipCount, isBigEndian);
        }

        // Flags up through m_StreamingMipmaps
        if (profile.HasTextureIsReadable)
        {
            outMs.WriteByte(br.ReadByte()); // m_IsReadable
        }
        if (profile.HasTextureIsPreProcessed)
        {
            outMs.WriteByte(br.ReadByte()); // m_IsPreProcessed
        }
        if (profile.HasTextureMipmapLimitGroup)
        {
            outMs.WriteByte(br.ReadByte()); // m_IgnoreMipmapLimit
            AlignReader4(inMs);
            EndianWriteHelper.WriteAlign4(outMs);
            int groupLen = br.ReadInt32();
            if (groupLen < 0 || groupLen > objBytes.Length - inMs.Position)
            {
                throw new InvalidDataException($"Invalid Texture2D m_MipmapLimitGroupName length {groupLen}.");
            }
            byte[] groupBytes = br.ReadBytes(groupLen);
            AlignReader4(inMs);
            EndianWriteHelper.WriteInt32(outMs, groupLen, isBigEndian);
            outMs.Write(groupBytes);
            EndianWriteHelper.WriteAlign4(outMs);
        }
        else if (profile.HasTextureIgnoreMasterTextureLimit)
        {
            outMs.WriteByte(br.ReadByte()); // m_IgnoreMasterTextureLimit
        }
        if (profile.HasTextureReadAllowed)
        {
            outMs.WriteByte(br.ReadByte()); // m_ReadAllowed
        }
        if (profile.HasTextureStreamingMipmaps)
        {
            outMs.WriteByte(br.ReadByte()); // m_StreamingMipmaps
        }
        AlignReader4(inMs);
        EndianWriteHelper.WriteAlign4(outMs);

        if (profile.HasTextureStreamingMipmaps)
        {
            EndianWriteHelper.WriteInt32(outMs, br.ReadInt32(), isBigEndian); // m_StreamingMipmapsPriority
        }

        // m_ImageCount, m_TextureDimension
        EndianWriteHelper.WriteInt32(outMs, br.ReadInt32(), isBigEndian);
        EndianWriteHelper.WriteInt32(outMs, br.ReadInt32(), isBigEndian);

        // GLTextureSettings (2017+ = 6 ints: FilterMode, Aniso, MipBias, WrapU, WrapV, WrapW)
        int glSettingsInts = profile.HasTextureWrapUVW ? 6 : 4;
        outMs.Write(br.ReadBytes(glSettingsInts * 4));

        // m_LightmapFormat (3.0+) + m_ColorSpace (3.5+)
        if (profile.HasTextureLightmapFormat)
        {
            EndianWriteHelper.WriteInt32(outMs, br.ReadInt32(), isBigEndian);
        }
        if (profile.HasTextureColorSpace)
        {
            EndianWriteHelper.WriteInt32(outMs, br.ReadInt32(), isBigEndian);
        }

        // m_PlatformBlob (2020.2+)
        if (profile.HasTexturePlatformBlob)
        {
            int blobLen = br.ReadInt32();
            if (blobLen < 0 || blobLen > objBytes.Length - inMs.Position)
            {
                throw new InvalidDataException($"Invalid Texture2D m_PlatformBlob length {blobLen}.");
            }
            byte[] blob = br.ReadBytes(blobLen);
            AlignReader4(inMs);
            if (preservePlatformBlob)
            {
                EndianWriteHelper.WriteInt32(outMs, blobLen, isBigEndian);
                outMs.Write(blob);
                EndianWriteHelper.WriteAlign4(outMs);
            }
            else
            {
                EndianWriteHelper.WriteInt32(outMs, 0, isBigEndian);
                EndianWriteHelper.WriteAlign4(outMs);
            }
        }

        // Original image data
        int origDataSize = br.ReadInt32();
        if (origDataSize < 0 || origDataSize > objBytes.Length - inMs.Position)
        {
            throw new InvalidDataException($"Invalid Texture2D image data length {origDataSize}.");
        }
        if (origDataSize > 0)
        {
            inMs.Position += origDataSize;
            if (inMs.Position < objBytes.Length)
            {
                long aligned = SerializedFileObjectPatcher.Align64(inMs.Position, 4);
                if (aligned <= objBytes.Length)
                {
                    inMs.Position = aligned;
                }
            }
        }

        // Write replacement inline image data
        EndianWriteHelper.WriteInt32(outMs, inlineImageBytes.Length, isBigEndian);
        if (inlineImageBytes.Length > 0)
        {
            outMs.Write(inlineImageBytes);
            if (profile.HasTextureStreamData || profile.IsTuanjie)
            {
                EndianWriteHelper.WriteAlign4(outMs);
            }
        }

        // m_StreamData (5.3+)
        if (profile.HasTextureStreamData)
        {
            bool offsetIs64 = profile.HasStreamingInfo64BitOffset;
            if (inMs.Position < objBytes.Length)
            {
                if (offsetIs64) _ = br.ReadUInt64();
                else _ = br.ReadUInt32();
                _ = br.ReadUInt32(); // size
                int oldPathLen = br.ReadInt32();
                if (oldPathLen < 0 || oldPathLen > objBytes.Length - inMs.Position)
                {
                    throw new InvalidDataException("Invalid Texture2D m_StreamData.path length.");
                }
                inMs.Position += oldPathLen;
                AlignReader4(inMs);
            }

            if (offsetIs64) EndianWriteHelper.WriteUInt64(outMs, streamOffset, isBigEndian);
            else EndianWriteHelper.WriteUInt32(outMs, checked((uint)streamOffset), isBigEndian);
            EndianWriteHelper.WriteUInt32(outMs, streamSize, isBigEndian);
            EndianWriteHelper.WriteAlignedString(outMs, streamPath, isBigEndian);
        }

        // Tuanjie 24-byte tail: m_OriginalWidth (4B) + m_OriginalHeight (4B) + m_OriginalAssetGuid (16B)
        if (profile.IsTuanjie && objBytes.Length - inMs.Position >= 24)
        {
            outMs.Write(br.ReadBytes(24));
        }

        if (inMs.Position != objBytes.Length)
        {
            throw new InvalidDataException($"Unsupported Texture2D binary tail ({objBytes.Length - inMs.Position} unconsumed bytes).");
        }

        return outMs.ToArray();
    }

    private static void VerifyTextureOnDisk(string path, long pathId, Texture2DReplacementSpec expected)
    {
        using var am = new AssetsManager { InstanceLogger = new DummyLogger() };
        am.LoadFiles(path);

        SerializedFile? ownerFile = null;
        Texture2D? tex = null;
        foreach (var sf in am.assetsFileList)
        {
            var found = sf.Objects.OfType<Texture2D>().SingleOrDefault(t => t.m_PathID == pathId);
            if (found != null)
            {
                ownerFile = sf;
                tex = found;
                break;
            }
        }

        if (tex == null || ownerFile == null)
        {
            throw new InvalidDataException($"Edited Texture2D PathID {pathId} not found during read-back verification.");
        }

        var profile = UnityFormatProfile.FromSerializedFile(ownerFile);
        bool mipMatches = profile.HasTextureMipCount
            ? tex.m_MipCount == expected.MipCount
            : tex.m_MipMap == (expected.MipCount > 1);

        if (tex.m_Width != expected.Width
            || tex.m_Height != expected.Height
            || tex.m_TextureFormat != expected.Format
            || !mipMatches)
        {
            throw new InvalidDataException("Edited Texture2D header metadata failed read-back verification.");
        }

        byte[] readBack = tex.image_data.GetData();
        if (!readBack.AsSpan().SequenceEqual(expected.ImageData))
        {
            throw new InvalidDataException("Edited Texture2D pixel/payload bytes failed read-back verification.");
        }
    }

    internal static void PublishStagedFileAtomic(string stagedSourcePath, string destinationPath)
    {
        string destDir = Path.GetDirectoryName(destinationPath)
            ?? throw new ArgumentException($"Invalid destination path: '{destinationPath}'.", nameof(destinationPath));
        Directory.CreateDirectory(destDir);
        string localTemp = $"{destinationPath}.{Guid.NewGuid():N}.tmp";
        try
        {
            using (var src = new FileStream(stagedSourcePath, FileMode.Open, FileAccess.Read, FileShare.Read, StreamCopyHelper.DefaultBufferSize, FileOptions.SequentialScan))
            using (var dst = new FileStream(localTemp, FileMode.CreateNew, FileAccess.Write, FileShare.None, StreamCopyHelper.DefaultBufferSize, FileOptions.SequentialScan))
            {
                StreamCopyHelper.CopyPooled(src, dst);
                dst.Flush(flushToDisk: true);
            }
            File.Move(localTemp, destinationPath, overwrite: false);
        }
        finally
        {
            try { if (File.Exists(localTemp)) File.Delete(localTemp); } catch { }
        }
    }

    private static bool AllowBigEndianForHeader(ReadOnlySpan<byte> header)
    {
        if (header.Length < 12)
            return false;
        var format = (SerializedFileFormatVersion)BinaryPrimitives.ReadUInt32BigEndian(header[8..]);
        return EditFormatCapabilities.SupportsBigEndianSerializedFile(format);
    }

    private static bool AllowBigEndianForFile(string sourcePath)
    {
        if (string.IsNullOrWhiteSpace(sourcePath))
            return false;
        string fullPath = Path.GetFullPath(sourcePath);
        if (!File.Exists(fullPath))
            return false;
        using var fs = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        if (fs.Length < 12)
            return false;
        Span<byte> header = stackalloc byte[12];
        fs.ReadExactly(header);
        return AllowBigEndianForHeader(header);
    }

    private static void AlignReader4(Stream s)
    {
        long mod = s.Position & 3;
        if (mod != 0)
        {
            s.Position += 4 - mod;
        }
    }

    private static void AlignOutputIfNeeded(Stream outMs, TypeTreeNode node)
    {
        if ((node.m_MetaFlag & 0x4000) != 0)
        {
            EndianWriteHelper.WriteAlign4(outMs);
        }
    }
}

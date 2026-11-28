#nullable enable
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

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

        byte[] level0 = new byte[expectedBaseSize];
        int rowBytes = checked(width * 4);
        if (flipVerticalForUnity)
        {
            for (int y = 0; y < height; y++)
            {
                rgba32Pixels.Slice((height - 1 - y) * rowBytes, rowBytes).CopyTo(level0.AsSpan(y * rowBytes, rowBytes));
            }
        }
        else
        {
            rgba32Pixels.CopyTo(level0);
        }

        if (!generateMipmaps)
        {
            return new Texture2DReplacementSpec(width, height, TextureFormat.RGBA32, level0, 1, writeToStreamedResS, resSFileName);
        }

        using var ms = new MemoryStream();
        ms.Write(level0);
        int mipCount = 1;
        int curW = width;
        int curH = height;
        byte[] prev = level0;

        while (curW > 1 || curH > 1)
        {
            int nextW = Math.Max(1, curW >> 1);
            int nextH = Math.Max(1, curH >> 1);
            byte[] next = new byte[checked(nextW * nextH * 4)];

            for (int y = 0; y < nextH; y++)
            {
                int sy0 = Math.Min(curH - 1, y * 2);
                int sy1 = Math.Min(curH - 1, sy0 + 1);
                for (int x = 0; x < nextW; x++)
                {
                    int sx0 = Math.Min(curW - 1, x * 2);
                    int sx1 = Math.Min(curW - 1, sx0 + 1);

                    int o00 = (sy0 * curW + sx0) * 4;
                    int o10 = (sy0 * curW + sx1) * 4;
                    int o01 = (sy1 * curW + sx0) * 4;
                    int o11 = (sy1 * curW + sx1) * 4;
                    int dst = (y * nextW + x) * 4;

                    for (int c = 0; c < 4; c++)
                    {
                        next[dst + c] = (byte)((prev[o00 + c] + prev[o10 + c] + prev[o01 + c] + prev[o11 + c] + 2) >> 2);
                    }
                }
            }

            ms.Write(next);
            prev = next;
            curW = nextW;
            curH = nextH;
            mipCount++;
        }

        return new Texture2DReplacementSpec(width, height, TextureFormat.RGBA32, ms.ToArray(), mipCount, writeToStreamedResS, resSFileName);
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
/// Creates verified edited copies of Unity SerializedFiles (formats 22/23) and UnityFS bundles
/// with replaced Texture2D payloads, mipmaps, and optional .resS streaming sidecars.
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

        byte[] original = ReadBoundedFile(sourcePath);
        string sourceDir = Path.GetDirectoryName(sourcePath) ?? string.Empty;
        string outputDir = Path.GetDirectoryName(outputPath) ?? string.Empty;
        string outputFileName = Path.GetFileName(outputPath);

        string? sidecarOutputPath = null;
        bool isStreamed = false;
        byte[]? sidecarBytesToWrite = null;

        byte[] edited = PatchSerializedFileBytes(
            original,
            pathId,
            replacement,
            bundleEntryName: null,
            resolveExistingResSBytes: resName =>
            {
                string candidate = Path.Combine(sourceDir, Path.GetFileName(resName));
                return File.Exists(candidate) ? File.ReadAllBytes(candidate) : null;
            },
            defaultResSFileName: outputFileName + ".resS",
            out bool wroteStreamed,
            out string? resSEntryName,
            out byte[]? updatedResSBytes);

        isStreamed = wroteStreamed;
        if (wroteStreamed && !string.IsNullOrEmpty(resSEntryName) && updatedResSBytes != null)
        {
            string resFileOnly = Path.GetFileName(resSEntryName);
            sidecarOutputPath = Path.Combine(outputDir, resFileOnly);
            if (File.Exists(sidecarOutputPath))
            {
                throw new IOException($"Sidecar output already exists: '{sidecarOutputPath}'.");
            }
            sidecarBytesToWrite = updatedResSBytes;
        }

        if (sidecarBytesToWrite != null && sidecarOutputPath != null)
        {
            TextAssetEditor.WriteNewFile(sidecarOutputPath, sidecarBytesToWrite);
        }

        try
        {
            TextAssetEditor.WriteNewFile(outputPath, edited);
            VerifyTextureOnDisk(outputPath, pathId, replacement);
        }
        catch
        {
            try { if (File.Exists(outputPath)) File.Delete(outputPath); } catch { }
            try { if (sidecarOutputPath != null && File.Exists(sidecarOutputPath)) File.Delete(sidecarOutputPath); } catch { }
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

    public static Texture2DEditResult WriteBundleEditedCopy(
        string sourceBundlePath,
        string serializedEntryName,
        long pathId,
        Texture2DReplacementSpec replacement,
        string outputBundlePath,
        UnityFsCompressionMode compression = UnityFsCompressionMode.None)
    {
        ArgumentNullException.ThrowIfNull(replacement);
        if (string.IsNullOrWhiteSpace(serializedEntryName))
        {
            throw new ArgumentException("Serialized entry name is required.", nameof(serializedEntryName));
        }

        bool isStreamed = false;
        string? resSEntryName = null;

        var repack = UnityFsBundleRepacker.RepackBundle(
            sourceBundlePath,
            outputBundlePath,
            (bundle, payload) =>
            {
                var target = bundle.DirectoryNodes.SingleOrDefault(n => n.path == serializedEntryName)
                    ?? throw new InvalidDataException($"No UnityFS entry named '{serializedEntryName}'.");
                if ((target.flags & 4) == 0)
                {
                    throw new InvalidDataException("The selected entry is not marked as serialized.");
                }

                byte[] serializedBytes = payload.Slice(checked((int)target.offset), checked((int)target.size)).ToArray();
                var resSEntries = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
                foreach (var node in bundle.DirectoryNodes)
                {
                    if (node.path.EndsWith(".resS", StringComparison.OrdinalIgnoreCase))
                    {
                        byte[] resBytes = payload.Slice(checked((int)node.offset), checked((int)node.size)).ToArray();
                        resSEntries[node.path] = resBytes;
                        resSEntries[Path.GetFileName(node.path)] = resBytes;
                    }
                }

                byte[] editedSerialized = PatchSerializedFileBytes(
                    serializedBytes,
                    pathId,
                    replacement,
                    bundleEntryName: serializedEntryName,
                    resolveExistingResSBytes: resName =>
                        resSEntries.TryGetValue(resName, out var exact)
                            ? exact
                            : (resSEntries.TryGetValue(Path.GetFileName(resName), out var byFile) ? byFile : null),
                    defaultResSFileName: serializedEntryName + ".resS",
                    out bool wroteStreamed,
                    out string? resolvedResSName,
                    out byte[]? updatedResSBytes);

                isStreamed = wroteStreamed;
                resSEntryName = resolvedResSName;

                var mutations = new List<UnityFsEntryMutation>(2)
                {
                    new(serializedEntryName, editedSerialized)
                };

                if (wroteStreamed && !string.IsNullOrEmpty(resolvedResSName) && updatedResSBytes != null)
                {
                    string fileOnly = Path.GetFileName(resolvedResSName);
                    var existingRes = bundle.DirectoryNodes.FirstOrDefault(n =>
                        string.Equals(n.path, resolvedResSName, StringComparison.OrdinalIgnoreCase)
                        || string.Equals(Path.GetFileName(n.path), fileOnly, StringComparison.OrdinalIgnoreCase));
                    string entryPath = existingRes?.path ?? fileOnly;
                    mutations.Add(new UnityFsEntryMutation(entryPath, updatedResSBytes, FlagsIfAdded: 0u));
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
                byte[] objBytes = ctx.FileBytes.AsSpan(checked((int)ctx.TargetInfo.byteStart), checked((int)ctx.TargetInfo.byteSize)).ToArray();
                var typeTree = ctx.TargetInfo.serializedType?.m_Type;
                bool hasTypeTree = typeTree != null && typeTree.m_Nodes.Count > 0;

                // Inspect current texture to preserve streaming decision when WriteToStreamedResS is null
                Texture2D currentTex;
                using (var objMs = new MemoryStream(ctx.FileBytes, writable: false))
                using (var objFr = FileReader.OpenPlain("inspect.assets", objMs))
                {
                    objFr.Endian = EndianType.LittleEndian;
                    var objReader = new ObjectReader(objFr, ctx.SerializedFile, ctx.TargetInfo);
                    currentTex = new Texture2D(objReader);
                }

                bool existingStreamed = !string.IsNullOrEmpty(currentTex.m_StreamData?.path) && currentTex.m_StreamData.size > 0;
                bool useStreamed = replacement.WriteToStreamedResS ?? existingStreamed;
                localStreamed = useStreamed;

                ulong streamOffset = 0;
                uint streamSize = 0;
                string streamPath = string.Empty;

                if (useStreamed)
                {
                    string existingStreamPath = currentTex.m_StreamData?.path ?? string.Empty;
                    string targetResFileName = !string.IsNullOrWhiteSpace(replacement.ResSFileName)
                        ? Path.GetFileName(replacement.ResSFileName!)
                        : (!string.IsNullOrWhiteSpace(existingStreamPath)
                            ? Path.GetFileName(existingStreamPath)
                            : Path.GetFileName(defaultResSFileName));

                    localResSName = targetResFileName;

                    byte[]? existingResBytes = resolveExistingResSBytes(targetResFileName);
                    long appendOffset = existingResBytes != null
                        ? SerializedFileObjectPatcher.Align64(existingResBytes.LongLength, 16)
                        : 0;

                    long newResLength = checked(appendOffset + replacement.ImageData.LongLength);
                    if (newResLength > SerializedFileObjectPatcher.DefaultSizeLimit)
                    {
                        throw new NotSupportedException("Updated .resS sidecar exceeds 128 MiB limit.");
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

                    if (!string.IsNullOrWhiteSpace(bundleEntryName))
                    {
                        streamPath = !string.IsNullOrWhiteSpace(existingStreamPath)
                            && existingStreamPath.StartsWith("archive:/", StringComparison.OrdinalIgnoreCase)
                            && string.Equals(Path.GetFileName(existingStreamPath), targetResFileName, StringComparison.OrdinalIgnoreCase)
                                ? existingStreamPath
                                : $"archive:/{bundleEntryName}/{targetResFileName}";
                    }
                    else
                    {
                        streamPath = targetResFileName;
                    }
                }

                byte[] inlineImageBytes = useStreamed ? Array.Empty<byte>() : replacement.ImageData;

                return hasTypeTree
                    ? RewriteTexture2DByTypeTree(ctx, typeTree!, objBytes, replacement, inlineImageBytes, streamOffset, streamSize, streamPath)
                    : RewriteTexture2DBinary(ctx.SerializedFile, objBytes, replacement, inlineImageBytes, streamOffset, streamSize, streamPath);
            });

        wroteStreamed = localStreamed;
        resSEntryFileName = localResSName;
        updatedResSBytes = localResSBytes;
        return edited;
    }

    private static byte[] RewriteTexture2DByTypeTree(
        SerializedObjectContext ctx,
        TypeTree typeTree,
        byte[] originalObjectBytes,
        Texture2DReplacementSpec replacement,
        byte[] inlineImageBytes,
        ulong streamOffset,
        uint streamSize,
        string streamPath)
    {
        var nodes = typeTree.m_Nodes;
        var nextSibling = TypeTreeHelper.GetNextSiblingTable(nodes);

        using var inMs = new MemoryStream(ctx.FileBytes, writable: false);
        using var inFr = FileReader.OpenPlain("tex.assets", inMs);
        inFr.Endian = EndianType.LittleEndian;
        var reader = new ObjectReader(inFr, ctx.SerializedFile, ctx.TargetInfo);
        reader.Reset();

        using var outMs = new MemoryStream(originalObjectBytes.Length + inlineImageBytes.Length + 64);
        long objStart = ctx.TargetInfo.byteStart;

        for (int i = 1; i < nodes.Count; i++)
        {
            var node = nodes[i];
            long fieldStart = reader.Position;

            switch (node.m_Name)
            {
                case "m_Width":
                    TypeTreeHelper.SkipNode(nodes, nextSibling, reader, ref i);
                    WriteInt32LE(outMs, replacement.Width);
                    AlignOutputIfNeeded(outMs, node);
                    break;
                case "m_Height":
                    TypeTreeHelper.SkipNode(nodes, nextSibling, reader, ref i);
                    WriteInt32LE(outMs, replacement.Height);
                    AlignOutputIfNeeded(outMs, node);
                    break;
                case "m_CompleteImageSize":
                    TypeTreeHelper.SkipNode(nodes, nextSibling, reader, ref i);
                    WriteUInt32LE(outMs, checked((uint)replacement.ImageData.Length));
                    AlignOutputIfNeeded(outMs, node);
                    break;
                case "m_MipsStripped":
                    TypeTreeHelper.SkipNode(nodes, nextSibling, reader, ref i);
                    WriteInt32LE(outMs, 0);
                    AlignOutputIfNeeded(outMs, node);
                    break;
                case "m_TextureFormat":
                    TypeTreeHelper.SkipNode(nodes, nextSibling, reader, ref i);
                    WriteInt32LE(outMs, (int)replacement.Format);
                    AlignOutputIfNeeded(outMs, node);
                    break;
                case "m_MipCount":
                    TypeTreeHelper.SkipNode(nodes, nextSibling, reader, ref i);
                    WriteInt32LE(outMs, replacement.MipCount);
                    AlignOutputIfNeeded(outMs, node);
                    break;
                case "m_MipMap":
                    TypeTreeHelper.SkipNode(nodes, nextSibling, reader, ref i);
                    outMs.WriteByte(replacement.MipCount > 1 ? (byte)1 : (byte)0);
                    AlignOutputIfNeeded(outMs, node);
                    break;
                case "image data":
                case "image_data":
                    {
                        bool blobAlign = (node.m_MetaFlag & 0x4000) != 0
                            || (i + 1 < nodes.Count && nodes[i + 1].m_Type == "Array" && (nodes[i + 1].m_MetaFlag & 0x4000) != 0);
                        TypeTreeHelper.SkipNode(nodes, nextSibling, reader, ref i);
                        WriteInt32LE(outMs, inlineImageBytes.Length);
                        if (inlineImageBytes.Length > 0)
                        {
                            outMs.Write(inlineImageBytes);
                        }
                        if (blobAlign)
                        {
                            AlignStream4(outMs);
                        }
                        break;
                    }
                case "m_StreamData":
                    WriteStreamingInfoFromTypeTree(nodes, nextSibling, reader, ref i, outMs, streamOffset, streamSize, streamPath);
                    break;
                default:
                    TypeTreeHelper.SkipNode(nodes, nextSibling, reader, ref i);
                    long fieldEnd = reader.Position;
                    int rawLen = checked((int)(fieldEnd - fieldStart));
                    outMs.Write(ctx.FileBytes, checked((int)fieldStart), rawLen);
                    break;
            }
        }

        if (reader.Position != objStart + ctx.TargetInfo.byteSize)
        {
            throw new InvalidDataException($"Texture2D TypeTree consumed {reader.Position - objStart} of {ctx.TargetInfo.byteSize} bytes.");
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
        string path)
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
                        WriteUInt64LE(outMs, offset);
                    }
                    else
                    {
                        WriteUInt32LE(outMs, checked((uint)offset));
                    }
                    AlignOutputIfNeeded(outMs, child);
                    break;
                case "size":
                    TypeTreeHelper.SkipNode(nodes, nextSibling, reader, ref c);
                    WriteUInt32LE(outMs, size);
                    AlignOutputIfNeeded(outMs, child);
                    break;
                case "path":
                    TypeTreeHelper.SkipNode(nodes, nextSibling, reader, ref c);
                    WriteAlignedStringLE(outMs, path);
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
            AlignStream4(outMs);
        }
        nodeIndex = end - 1;
    }

    private static byte[] RewriteTexture2DBinary(
        SerializedFile file,
        byte[] objBytes,
        Texture2DReplacementSpec replacement,
        byte[] inlineImageBytes,
        ulong streamOffset,
        uint streamSize,
        string streamPath)
    {
        var version = file.version;
        using var inMs = new MemoryStream(objBytes, writable: false);
        using var br = new BinaryReader(inMs, Encoding.UTF8, leaveOpen: true);
        using var outMs = new MemoryStream(objBytes.Length + inlineImageBytes.Length + 64);

        // m_Name (aligned string)
        int nameLen = br.ReadInt32();
        if (nameLen < 0 || nameLen > objBytes.Length - 4)
        {
            throw new InvalidDataException("Invalid Texture2D m_Name length.");
        }
        byte[] nameBytes = br.ReadBytes(nameLen);
        AlignReader4(inMs);
        WriteInt32LE(outMs, nameLen);
        outMs.Write(nameBytes);
        AlignStream4(outMs);

        // m_ForcedFallbackFormat + m_DownscaleFallback (2017.3..2023.1) + m_IsAlphaChannelOptional (2020.2+)
        if (version[0] > 2017 || (version[0] == 2017 && version[1] >= 3))
        {
            if (version[0] < 2023 || (version[0] == 2023 && version[1] < 2))
            {
                WriteInt32LE(outMs, br.ReadInt32()); // m_ForcedFallbackFormat
                outMs.WriteByte(br.ReadByte()); // m_DownscaleFallback
            }
            if (version[0] > 2020 || (version[0] == 2020 && version[1] >= 2))
            {
                outMs.WriteByte(br.ReadByte()); // m_IsAlphaChannelOptional
            }
            AlignReader4(inMs);
            AlignStream4(outMs);
        }

        // m_Width, m_Height, m_CompleteImageSize
        _ = br.ReadInt32();
        _ = br.ReadInt32();
        _ = br.ReadInt32();
        WriteInt32LE(outMs, replacement.Width);
        WriteInt32LE(outMs, replacement.Height);
        WriteUInt32LE(outMs, checked((uint)replacement.ImageData.Length));

        // m_MipsStripped (2020.1+)
        if (version[0] >= 2020)
        {
            _ = br.ReadInt32();
            WriteInt32LE(outMs, 0);
        }

        // Tuanjie m_StreamingEntry
        if (file.IsTuanjie)
        {
            outMs.Write(br.ReadBytes(32));
            int formatCount = br.ReadInt32();
            WriteInt32LE(outMs, formatCount);
            if (formatCount > 0)
            {
                outMs.Write(br.ReadBytes(checked(formatCount * 4)));
            }
        }

        // m_TextureFormat
        _ = br.ReadInt32();
        WriteInt32LE(outMs, (int)replacement.Format);

        // m_MipCount (5.2+)
        if (version[0] < 5 || (version[0] == 5 && version[1] < 2))
        {
            _ = br.ReadByte();
            outMs.WriteByte(replacement.MipCount > 1 ? (byte)1 : (byte)0);
        }
        else
        {
            _ = br.ReadInt32();
            WriteInt32LE(outMs, replacement.MipCount);
        }

        // Flags up through m_StreamingMipmaps
        if (version[0] > 2 || (version[0] == 2 && version[1] >= 6))
        {
            outMs.WriteByte(br.ReadByte()); // m_IsReadable
        }
        if (version[0] >= 2020)
        {
            outMs.WriteByte(br.ReadByte()); // m_IsPreProcessed
        }
        if (version[0] > 2022 || (version[0] == 2022 && version[1] >= 2))
        {
            outMs.WriteByte(br.ReadByte()); // m_IgnoreMipmapLimit
            AlignReader4(inMs);
            AlignStream4(outMs);
            int groupLen = br.ReadInt32();
            byte[] groupBytes = br.ReadBytes(groupLen);
            AlignReader4(inMs);
            WriteInt32LE(outMs, groupLen);
            outMs.Write(groupBytes);
            AlignStream4(outMs);
        }
        else if (version[0] > 2019 || (version[0] == 2019 && version[1] >= 3))
        {
            outMs.WriteByte(br.ReadByte()); // m_IgnoreMasterTextureLimit
        }
        if (version[0] >= 3 && (version[0] < 5 || (version[0] == 5 && version[1] <= 4)))
        {
            outMs.WriteByte(br.ReadByte()); // m_ReadAllowed
        }
        if (version[0] > 2018 || (version[0] == 2018 && version[1] >= 2))
        {
            outMs.WriteByte(br.ReadByte()); // m_StreamingMipmaps
        }
        AlignReader4(inMs);
        AlignStream4(outMs);

        if (version[0] > 2018 || (version[0] == 2018 && version[1] >= 2))
        {
            WriteInt32LE(outMs, br.ReadInt32()); // m_StreamingMipmapsPriority
        }

        // m_ImageCount, m_TextureDimension
        WriteInt32LE(outMs, br.ReadInt32());
        WriteInt32LE(outMs, br.ReadInt32());

        // GLTextureSettings (2017+ = 6 ints: FilterMode, Aniso, MipBias, WrapU, WrapV, WrapW)
        int glSettingsInts = (version[0] >= 2017) ? 6 : 4;
        outMs.Write(br.ReadBytes(glSettingsInts * 4));

        // m_LightmapFormat (3.0+) + m_ColorSpace (3.5+)
        if (version[0] >= 3)
        {
            WriteInt32LE(outMs, br.ReadInt32());
        }
        if (version[0] > 3 || (version[0] == 3 && version[1] >= 5))
        {
            WriteInt32LE(outMs, br.ReadInt32());
        }

        // m_PlatformBlob (2020.2+)
        if (version[0] > 2020 || (version[0] == 2020 && version[1] >= 2))
        {
            int blobLen = br.ReadInt32();
            byte[] blob = br.ReadBytes(blobLen);
            AlignReader4(inMs);
            WriteInt32LE(outMs, blobLen);
            outMs.Write(blob);
            AlignStream4(outMs);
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
            AlignReader4(inMs);
        }

        // Write replacement inline image data
        WriteInt32LE(outMs, inlineImageBytes.Length);
        if (inlineImageBytes.Length > 0)
        {
            outMs.Write(inlineImageBytes);
            AlignStream4(outMs);
        }

        // m_StreamData (5.3+)
        bool hasStreamData = (version[0] == 5 && version[1] >= 3) || version[0] > 5;
        if (hasStreamData)
        {
            bool offsetIs64 = version[0] >= 2020;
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

            if (offsetIs64) WriteUInt64LE(outMs, streamOffset);
            else WriteUInt32LE(outMs, checked((uint)streamOffset));
            WriteUInt32LE(outMs, streamSize);
            WriteAlignedStringLE(outMs, streamPath);
        }

        if (inMs.Position != objBytes.Length)
        {
            throw new InvalidDataException($"Unsupported Texture2D binary tail ({objBytes.Length - inMs.Position} unconsumed bytes).");
        }

        return outMs.ToArray();
    }

    private static void VerifyTextureOnDisk(string path, long pathId, Texture2DReplacementSpec expected)
    {
        using var am = new AssetsManager();
        am.LoadFiles(path);
        var tex = am.assetsFileList
            .SelectMany(static f => f.Objects.OfType<Texture2D>())
            .SingleOrDefault(t => t.m_PathID == pathId)
            ?? throw new InvalidDataException($"Edited Texture2D PathID {pathId} not found during read-back verification.");

        if (tex.m_Width != expected.Width
            || tex.m_Height != expected.Height
            || tex.m_TextureFormat != expected.Format
            || tex.m_MipCount != expected.MipCount)
        {
            throw new InvalidDataException("Edited Texture2D header metadata failed read-back verification.");
        }

        byte[] readBack = tex.image_data.GetData();
        if (!readBack.AsSpan().SequenceEqual(expected.ImageData))
        {
            throw new InvalidDataException("Edited Texture2D pixel/payload bytes failed read-back verification.");
        }
    }

    private static byte[] ReadBoundedFile(string path)
    {
        using var fs = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (fs.Length > SerializedFileObjectPatcher.DefaultSizeLimit)
        {
            throw new NotSupportedException("Source file exceeds 128 MiB editing limit.");
        }
        byte[] bytes = new byte[checked((int)fs.Length)];
        fs.ReadExactly(bytes);
        return bytes;
    }

    private static void AlignReader4(MemoryStream ms)
    {
        long mod = ms.Position & 3;
        if (mod != 0)
        {
            ms.Position += 4 - mod;
        }
    }

    private static void AlignStream4(MemoryStream ms)
    {
        while ((ms.Position & 3) != 0)
        {
            ms.WriteByte(0);
        }
    }

    private static void AlignOutputIfNeeded(MemoryStream outMs, TypeTreeNode node)
    {
        if ((node.m_MetaFlag & 0x4000) != 0)
        {
            AlignStream4(outMs);
        }
    }

    private static void WriteInt32LE(Stream s, int value)
    {
        Span<byte> buf = stackalloc byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(buf, value);
        s.Write(buf);
    }

    private static void WriteUInt32LE(Stream s, uint value)
    {
        Span<byte> buf = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(buf, value);
        s.Write(buf);
    }

    private static void WriteUInt64LE(Stream s, ulong value)
    {
        Span<byte> buf = stackalloc byte[8];
        BinaryPrimitives.WriteUInt64LittleEndian(buf, value);
        s.Write(buf);
    }

    private static void WriteAlignedStringLE(MemoryStream s, string value)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(value ?? string.Empty);
        WriteInt32LE(s, bytes.Length);
        if (bytes.Length > 0)
        {
            s.Write(bytes);
        }
        AlignStream4(s);
    }
}

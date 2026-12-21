#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;

namespace AssetStudio.Editing;

/// <summary>
/// Unified repacking entry point routing UnityFS (v6-v9) and v6 UnityWeb/UnityRaw/TuanjieWeb bundles
/// to <see cref="UnityFsBundleRepacker"/>, and legacy UnityWeb/UnityRaw (v1-v4) bundles to
/// <see cref="LegacyBundleRepacker"/> while preserving container signature, version, and compression.
/// </summary>
public static class BundleRepackDispatcher
{
    public static UnityFsCompressionMode ResolveDefaultCompression(BundleFile bundle)
    {
        ArgumentNullException.ThrowIfNull(bundle);

        if (bundle.IsLegacyWebOrRawBundle)
        {
            return LegacyBundleRepacker.GetRequiredCompression(bundle.m_Header.signature);
        }

        if (bundle.HasZstdStorageBlocks || bundle.IsBlocksInfoZstd)
        {
            return UnityFsCompressionMode.Zstd;
        }

        if (bundle.StorageBlocks.Count > 0)
        {
            bool hasLzma = false;
            bool hasZstd = false;
            bool hasLz4HC = false;
            bool hasLz4 = false;

            for (int i = 0; i < bundle.StorageBlocks.Count; i++)
            {
                int rawType = (int)(bundle.StorageBlocks[i].flags & StorageBlockFlags.CompressionTypeMask);
                switch (rawType)
                {
                    case (int)CompressionType.Lzma:
                        hasLzma = true;
                        break;
                    case (int)UnityFsCompressionMode.Zstd:
                        hasZstd = true;
                        break;
                    case (int)CompressionType.Lz4HC:
                        hasLz4HC = true;
                        break;
                    case (int)CompressionType.Lz4:
                        hasLz4 = true;
                        break;
                }
            }

            if (hasLzma)
            {
                return UnityFsCompressionMode.Lzma;
            }
            if (hasZstd)
            {
                return UnityFsCompressionMode.Zstd;
            }
            if (hasLz4HC)
            {
                return UnityFsCompressionMode.Lz4HC;
            }
            if (hasLz4)
            {
                return UnityFsCompressionMode.Lz4;
            }

            return UnityFsCompressionMode.None;
        }

        int headerType = (int)(bundle.m_Header.flags & ArchiveFlags.CompressionTypeMask);
        return headerType switch
        {
            (int)CompressionType.Lzma => UnityFsCompressionMode.Lzma,
            (int)CompressionType.Lz4 => UnityFsCompressionMode.Lz4,
            (int)CompressionType.Lz4HC => UnityFsCompressionMode.Lz4HC,
            (int)UnityFsCompressionMode.Zstd => UnityFsCompressionMode.Zstd,
            _ => UnityFsCompressionMode.None
        };
    }

    public static UnityFsRepackResult RepackBundleStreaming(
        string sourcePath,
        string outputPath,
        IReadOnlyList<UnityFsStreamEntryMutation> mutations,
        UnityFsCompressionMode? compression = null,
        int chunkSize = UnityFsBundleRepacker.DefaultChunkSize,
        bool overwriteOutput = false,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(mutations);
        return RepackBundleStreaming(
            sourcePath,
            outputPath,
            _ => mutations,
            compression,
            chunkSize,
            overwriteOutput,
            cancellationToken);
    }

    public static UnityFsRepackResult RepackBundleStreaming(
        string sourcePath,
        string outputPath,
        Func<BundleFile, IReadOnlyList<UnityFsStreamEntryMutation>> buildMutations,
        UnityFsCompressionMode? compression = null,
        int chunkSize = UnityFsBundleRepacker.DefaultChunkSize,
        bool overwriteOutput = false,
        CancellationToken cancellationToken = default)
    {
        return RepackBundleStreamingCore(
            sourcePath,
            outputPath,
            buildMutations,
            compression,
            chunkSize,
            overwriteOutput,
            allowEmptyMutations: false,
            cancellationToken);
    }

    public static UnityFsRepackResult RepackBundle(
        string sourcePath,
        string outputPath,
        Func<BundleFile, ReadOnlySpan<byte>, IReadOnlyList<UnityFsEntryMutation>> buildMutations,
        UnityFsCompressionMode? compression = null,
        int chunkSize = UnityFsBundleRepacker.DefaultChunkSize,
        bool overwriteOutput = false,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(buildMutations);
        return RepackBundleStreaming(
            sourcePath,
            outputPath,
            bundle =>
            {
                var mutations = buildMutations(bundle, UnityFsBundleRepacker.GetBundlePayload(bundle, cancellationToken));
                if (mutations == null || mutations.Count == 0)
                {
                    throw new InvalidDataException("At least one bundle directory entry mutation is required.");
                }
                return UnityFsBundleRepacker.ConvertToStreamMutations(mutations);
            },
            compression,
            chunkSize,
            overwriteOutput,
            cancellationToken);
    }

    internal static UnityFsRepackResult RepackBundleStreamingAllowEmpty(
        string sourcePath,
        string outputPath,
        Func<BundleFile, IReadOnlyList<UnityFsStreamEntryMutation>> buildMutations,
        UnityFsCompressionMode? compression = null,
        int chunkSize = UnityFsBundleRepacker.DefaultChunkSize,
        bool overwriteOutput = false,
        CancellationToken cancellationToken = default)
    {
        return RepackBundleStreamingCore(
            sourcePath,
            outputPath,
            buildMutations,
            compression,
            chunkSize,
            overwriteOutput,
            allowEmptyMutations: true,
            cancellationToken);
    }

    internal static UnityFsRepackResult RepackOpenedBundleToVerifiedTempStreaming(
        BundleFile bundle,
        IReadOnlyList<UnityFsStreamEntryMutation> mutations,
        string outputPath,
        UnityFsCompressionMode? compression,
        int chunkSize,
        bool allowEmptyMutations,
        out string verifiedContainerTempPath,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(bundle);
        ArgumentNullException.ThrowIfNull(mutations);

        if (bundle.IsLegacyWebOrRawBundle)
        {
            return LegacyBundleRepacker.RepackPlainBundleToVerifiedTempStreaming(
                bundle,
                mutations,
                outputPath,
                compression,
                allowEmptyMutations,
                out verifiedContainerTempPath,
                cancellationToken);
        }

        UnityFsCompressionMode effectiveCompression = compression ?? ResolveDefaultCompression(bundle);
        UnityFsBundleRepacker.ValidateCompressionAndChunkSize(effectiveCompression, chunkSize);
        return UnityFsBundleRepacker.RepackPlainBundleToVerifiedTempStreaming(
            bundle,
            mutations,
            outputPath,
            effectiveCompression,
            chunkSize,
            allowEmptyMutations,
            out verifiedContainerTempPath,
            cancellationToken);
    }

    private static UnityFsRepackResult RepackBundleStreamingCore(
        string sourcePath,
        string outputPath,
        Func<BundleFile, IReadOnlyList<UnityFsStreamEntryMutation>> buildMutations,
        UnityFsCompressionMode? compression,
        int chunkSize,
        bool overwriteOutput,
        bool allowEmptyMutations,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(buildMutations);
        sourcePath = Path.GetFullPath(sourcePath);
        outputPath = Path.GetFullPath(outputPath);
        if (!overwriteOutput && File.Exists(outputPath))
        {
            throw new IOException($"Output already exists: '{outputPath}'.");
        }
        cancellationToken.ThrowIfCancellationRequested();

        if (compression.HasValue)
        {
            UnityFsBundleRepacker.ValidateCompressionAndChunkSize(compression.Value, chunkSize);
        }
        else
        {
            UnityFsBundleRepacker.ValidateCompressionAndChunkSize(UnityFsCompressionMode.None, chunkSize);
        }

        long sourceLength;
        string? verifiedTempContainer = null;
        UnityFsRepackResult? stagedResult = null;
        bool handledPlain = false;

        var sourceKey = ResourceAccessCoordinator.FileKey(sourcePath);
        using (ResourceAccessCoordinator.Shared.AcquireReadIfNotOwnedInFlow(sourceKey, cancellationToken))
        using (ResourceAccessCoordinator.Shared.PushOwnedKeyScope(sourceKey))
        {
            using (var source = new FileStream(
                sourcePath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete,
                UnityFsBundleRepacker.DefaultChunkSize,
                FileOptions.SequentialScan))
            {
                sourceLength = source.Length;
                using var plainReader = FileReader.OpenPlain(sourcePath, source);
                if (plainReader.FileType == FileType.BundleFile)
                {
                    using var bundle = UnityFsBundleRepacker.OpenStreamingBundle(plainReader, sourceLength);
                    var mutations = buildMutations(bundle);
                    if (!allowEmptyMutations && (mutations == null || mutations.Count == 0))
                    {
                        throw new InvalidDataException("At least one bundle directory entry mutation is required.");
                    }

                    stagedResult = RepackOpenedBundleToVerifiedTempStreaming(
                        bundle,
                        mutations ?? Array.Empty<UnityFsStreamEntryMutation>(),
                        outputPath,
                        compression,
                        chunkSize,
                        allowEmptyMutations,
                        out verifiedTempContainer,
                        cancellationToken);
                    handledPlain = true;
                }
            }
        }

        if (!handledPlain)
        {
            return UnityFsBundleRepacker.RepackEncryptedBundleStreaming(
                sourcePath,
                outputPath,
                sourceLength,
                buildMutations,
                compression,
                chunkSize,
                overwriteOutput,
                cancellationToken,
                allowEmptyMutations);
        }

        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            File.Move(verifiedTempContainer!, outputPath, overwrite: overwriteOutput);
            return stagedResult!;
        }
        finally
        {
            UnityFsBundleRepacker.TryDeleteQuietly(verifiedTempContainer!);
        }
    }
}

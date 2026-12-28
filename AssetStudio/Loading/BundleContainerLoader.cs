using System;
using System.IO;
using System.Threading;

namespace AssetStudio;

internal static class BundleContainerLoader
{
    internal static void Load(AssetContainerLoader traversal, FileReader reader, string? originalPath, int containerDepth)
    {
        var manager = traversal.Manager;
        var context = traversal.Context;
        using var ownedReader = reader;
        manager.LogInfo("Loading " + reader.FullPath, context);
        BundleFile? bundleFile = null;
        int handedOffCount = 0;
        bool blocksStreamHandedOff = false;
        string effectivePath = originalPath ?? reader.FullPath;
        try
        {
            ContainerStreamExtraction.EnsureContainerNestingDepth(containerDepth, effectivePath, context);
            traversal.ThrowIfCanceled();

            bool serializedFilesOnly = context.SerializedFilesOnly || (manager.LazyLoading && context.IsolateStreams);
            bundleFile = OpenBundle(traversal, reader, effectivePath, containerDepth, serializedFilesOnly);
            if (containerDepth > 1 && bundleFile.TotalUncompressedBytes > 0)
            {
                context.AddNestedExtractedBytesOrThrow(bundleFile.TotalUncompressedBytes, effectivePath, AssetOperationStage.Decompression);
            }

            if (TypeTreeStore.IsTypeTreeArchive(bundleFile))
            {
                traversal.ThrowIfCanceled();
                var store = context.TypeTreeStore ?? manager.TypeTreeStore;
                int added = store.AddArchive(bundleFile, reader.FileName);
                handedOffCount = bundleFile.fileList.Length;
                blocksStreamHandedOff = true;
                bundleFile.Dispose();
                Interlocked.Increment(ref context.LoadedTypeTreeArchivesCount);
                manager.LogInfo($"Loaded {added} TypeTree(s) from TypeTree data archive {reader.FileName}", context);
                return;
            }
            var baseDir = ArchiveContainerReader.TrySplitVirtualPath(reader.FullPath, out var archiveParent, out var archiveEntry)
                ? ArchiveContainerReader.FormatVirtualPath(
                    archiveParent,
                    archiveEntry.Contains('/') ? archiveEntry.Substring(0, archiveEntry.LastIndexOf('/')) : string.Empty).TrimEnd('!')
                : Path.GetDirectoryName(reader.FullPath);
            bool retainedAnyEntry = false;
            for (int i = 0; i < bundleFile.fileList.Length; i++)
            {
                traversal.ThrowIfCanceled();
                var file = bundleFile.fileList[i];
                var nodeFlags = i < bundleFile.DirectoryNodes.Count ? bundleFile.DirectoryNodes[i].flags : 0u;
                handedOffCount = i + 1;
                if (LoadEntry(traversal, file, nodeFlags, baseDir, effectivePath,
                        bundleFile.m_Header.unityRevision, containerDepth, serializedFilesOnly, bundleFile.UsedLazyBlockDecompression))
                {
                    retainedAnyEntry = true;
                    if (!blocksStreamHandedOff && bundleFile.BlocksStream != null)
                    {
                        RegisterBlocksStream(traversal, bundleFile.BlocksStream);
                        blocksStreamHandedOff = true;
                    }
                }
            }

            if (!retainedAnyEntry && bundleFile.BlocksStream != null)
            {
                try { bundleFile.BlocksStream.Dispose(); } catch { }
                blocksStreamHandedOff = true;
            }

            LoadFollowingBundleSegments(traversal, reader, bundleFile, effectivePath, containerDepth);
        }
        catch (OperationCanceledException)
        {
            DisposeUnhandedBundleResources(bundleFile, handedOffCount, blocksStreamHandedOff);
            throw;
        }
        catch (Exception e)
        {
            long? byteOffset = AssetsManager.TryGetReaderPosition(reader);
            DisposeUnhandedBundleResources(bundleFile, handedOffCount, blocksStreamHandedOff);
            var str = $"Error while reading bundle file {reader.FullPath}";
            if (originalPath != null)
            {
                str += $" from {Path.GetFileName(originalPath)}";
            }
            var stage = e is NotSupportedException or EndOfStreamException
                ? AssetOperationStage.Read
                : (e is IOException || AssetLimitViolation.TryExtract(e, out _, out _, out _, out _) ? AssetOperationStage.Decompression : AssetOperationStage.Read);
            context.ReportLoadError(
                str,
                e,
                filePath: effectivePath,
                defaultStage: stage,
                engineVersion: string.IsNullOrWhiteSpace(bundleFile?.m_Header?.unityRevision) ? null : bundleFile!.m_Header.unityRevision,
                byteOffset: byteOffset);
            if (context.StrictInput) throw;
        }
    }

    private static BundleFile OpenBundle(AssetContainerLoader traversal, FileReader reader, string effectivePath,
        int containerDepth, bool serializedFilesOnly)
    {
        var manager = traversal.Manager;
        var context = traversal.Context;
        bool skipDecompressionCache = context.SkipDecompressionCache || (manager.LazyLoading && context.IsolateStreams);
        AssetReaderLimits bundleLimits = context.Limits;
        bool tightenedForNestedVolume = false;
        if (containerDepth > 1)
        {
            long remainingNested = context.Limits.MaxNestedContainerExtractedBytes - context.NestedExtractedBytes;
            if (remainingNested <= 0)
            {
                throw AssetLimitViolation.Create(
                    AssetDiagnosticCode.NestedVolumeExceeded,
                    AssetOperationStage.Decompression,
                    $"Cumulative extracted volume from nested containers ({context.NestedExtractedBytes} bytes) exceeds configured limit ({context.Limits.MaxNestedContainerExtractedBytes} bytes) while reading '{effectivePath}'.",
                    effectivePath);
            }
            if (remainingNested < bundleLimits.MaxBundleTotalDecompressedBytes || remainingNested < bundleLimits.MaxBlockDecompressedBytes)
            {
                bundleLimits = bundleLimits.With(
                    maxBlockDecompressedBytes: Math.Min(bundleLimits.MaxBlockDecompressedBytes, remainingNested),
                    maxBundleTotalDecompressedBytes: Math.Min(bundleLimits.MaxBundleTotalDecompressedBytes, remainingNested));
                tightenedForNestedVolume = true;
            }
        }

        try
        {
            bool useDecompressionCache = !skipDecompressionCache && manager.DecompressionCache != null;
            bool useLazyBlockDecompression = context.LazyBlockDecompression && !useDecompressionCache;
            var effectiveCacheDir = manager.EffectiveCacheDirectory;
            using var cacheScope = BundleFile.PushCacheDirectoryScope(effectiveCacheDir);
            return new BundleFile(
                reader,
                decompressionCache: useDecompressionCache ? manager.DecompressionCache : null,
                allowParallelDecompression: true,
                lowMemoryThresholdOverride: null,
                serializedFilesOnly: serializedFilesOnly,
                lazyBlockDecompression: useLazyBlockDecompression,
                limits: bundleLimits,
                memoryBudget: manager.MemoryBudget,
                readLargeBundlesInPlace: true,
                cacheDirectoryOverride: effectiveCacheDir);
        }
        catch (InvalidDataException limitEx) when (tightenedForNestedVolume
            && AssetLimitViolation.TryExtract(limitEx, out var code, out _, out _, out var offset)
            && code == AssetDiagnosticCode.DecompressLimitExceeded)
        {
            throw AssetLimitViolation.Create(
                AssetDiagnosticCode.NestedVolumeExceeded,
                AssetOperationStage.Decompression,
                $"Nested bundle '{effectivePath}' decompressed volume exceeds configured nested container limit ({context.Limits.MaxNestedContainerExtractedBytes} bytes).",
                effectivePath,
                offset,
                limitEx);
        }
    }

    private static void RegisterBlocksStream(AssetContainerLoader traversal, Stream stream)
    {
        var context = traversal.Context;
        if (context.IsolateStreams)
        {
            context.BundleStreams.Add(stream);
            return;
        }

        var manager = traversal.Manager;
        lock (manager.loadLock)
        {
            if (manager.IsCanceledOrSuperseded(context))
            {
                throw new OperationCanceledException(context.CancellationToken);
            }
            context.TrackedBundleStreams.Add(stream);
            manager.bundleStreams.Add(stream);
        }
    }

    private static bool LoadEntry(AssetContainerLoader traversal, StreamFile file, uint nodeFlags,
        string? baseDir, string effectivePath, string? unityRevision, int containerDepth, bool serializedFilesOnly,
        bool usedLazyBlockDecompression)
    {
        var context = traversal.Context;
        var manager = traversal.Manager;
        bool isKnownResource = AssetsManager.IsKnownResourceFileName(file.fileName ?? file.path);
        if (serializedFilesOnly && isKnownResource)
        {
            file.stream.Dispose();
            return false;
        }

        string dummyPath;
        try
        {
            dummyPath = AssetContainerLoader.BuildSafeContainerPath(baseDir, file.path);
        }
        catch
        {
            file.stream.Dispose();
            throw;
        }

        bool canContainArchive = !context.StrictInput && (nodeFlags & 4) == 0;
        if (canContainArchive && !serializedFilesOnly && isKnownResource
            && ((context.LazyBlockDecompression && file.stream is SubStream { BaseStream: UnityFsBlockStream or RegisteredCodecBlockStream })
                || (usedLazyBlockDecompression && file.stream is SubStream)))
        {
            // Do not probe or decompress the first block of a known resource backed by a lazy stream.
            manager.RegisterResourceFileReader(new BinaryReader(file.stream), context, effectivePath,
                file.fileName, file.path, dummyPath);
            return true;
        }

        var subReader = AssetInputReader.OpenOwned(dummyPath, file.stream, context.StrictInput);
        if (subReader.FileType == FileType.AssetsFile)
        {
            return manager.LoadAssetsFromMemory(subReader, context, effectivePath, unityRevision);
        }

        if (canContainArchive)
        {
            switch (subReader.FileType)
            {
                case FileType.BundleFile:
                    Load(traversal, subReader, effectivePath, containerDepth + 1);
                    return true;
                case FileType.ZipFile:
                    ZipContainerLoader.Load(traversal, subReader, containerDepth + 1);
                    return true;
                case FileType.WebFile:
                    WebContainerLoader.Load(traversal, subReader, containerDepth + 1);
                    return true;
            }
        }

        if ((context.StrictInput || context.ReportFailures) && (nodeFlags & 4) != 0)
        {
            subReader.Dispose();
            throw new InvalidDataException($"Unrecognized serialized bundle entry '{file.path}'.");
        }
        if (serializedFilesOnly)
        {
            subReader.Dispose();
            return false;
        }
        if ((context.LazyBlockDecompression || usedLazyBlockDecompression)
            && subReader.BaseStream is SubStream)
        {
            subReader.Position = 0;
        }
        manager.RegisterResourceFileReader(subReader, context, effectivePath, file.fileName, file.path, subReader.FullPath);
        return true;
    }

    private static void DisposeUnhandedBundleResources(BundleFile? bundleFile, int handedOffCount, bool blocksStreamHandedOff)
    {
        if (bundleFile == null)
        {
            return;
        }

        if (bundleFile.fileList != null)
        {
            for (int i = handedOffCount; i < bundleFile.fileList.Length; i++)
            {
                try { bundleFile.fileList[i]?.stream?.Dispose(); } catch { }
            }
        }

        if (!blocksStreamHandedOff && bundleFile.BlocksStream != null)
        {
            try { bundleFile.BlocksStream.Dispose(); } catch { }
            bundleFile.BlocksStream = null;
        }
    }

    /// <summary>
    /// Loads Unity bundles (UnityFS, UnityRaw, UnityWeb, TuanjieWeb) stored back to back in one file.
    /// Each following bundle is read through a zero-copy SubStream/SharedFileHandle window with a
    /// virtual segment path (<c>file.bundle#bundle[N]</c>), while its assets keep the physical path.
    /// </summary>
    private static void LoadFollowingBundleSegments(AssetContainerLoader traversal, FileReader reader,
        BundleFile firstBundle, string physicalPath, int containerDepth)
    {
        var context = traversal.Context;
        var manager = traversal.Manager;
        var followingSegments = MultiBundleReader.FindFollowingSegments(reader.BaseStream, firstBundle, context.CancellationToken);
        if (followingSegments.Count == 0)
        {
            return;
        }

        SharedFileHandle? sharedHandle = reader.BaseStream is FileStream { Name.Length: > 0 } fs
            ? SharedFileHandle.Acquire(fs.Name)
            : null;
        try
        {
            for (int i = 0; i < followingSegments.Count; i++)
            {
                var segment = followingSegments[i];
                traversal.ThrowIfCanceled();
                manager.LogInfo($"Found additional {segment.Signature} bundle {segment.Index} at offset 0x{segment.Offset:X} ({segment.Size} bytes) in {reader.FileName}", context);
                var segmentReader = MultiBundleReader.OpenSegmentReader(reader, segment, sharedHandle);
                if (segmentReader.FileType != FileType.BundleFile)
                {
                    segmentReader.Dispose();
                    return;
                }

                Load(traversal, segmentReader, physicalPath, containerDepth);
            }
        }
        finally
        {
            sharedHandle?.Release();
        }
    }
}

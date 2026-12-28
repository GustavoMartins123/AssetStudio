using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio.Caching;
using AssetStudio.Scheduling;
using static AssetStudio.Modding.ProjectCacheStorage;
using PreviewImageLimiter = AssetStudio.Modding.ProjectLoadingService.PreviewImageLimiter;

namespace AssetStudio.Modding
{
    internal static class ProjectPreviewCache
    {
        private sealed class ProjectEncodeState
        {
            public ProjectEncodeState(string projectKey)
            {
                ProjectKey = projectKey;
            }

            public string ProjectKey { get; }
            public CancellationTokenSource Cts { get; } = new();
            public int PendingCount;
            public int InFlightCount;
            public bool Cancelled;
            public bool CtsDisposed;
        }

        private sealed class PendingTextureEncode
        {
            public PendingTextureEncode(
                ProjectEncodeState projectState,
                SQLiteProjectIndexCache sqliteCache,
                string folderPath,
                string signature,
                string assetId,
                string cacheKind,
                int algorithmVersion,
                string parameters,
                SkiaSharp.SKBitmap snapshot,
                long estimatedBytes)
            {
                ProjectState = projectState;
                SqliteCache = sqliteCache;
                FolderPath = folderPath;
                Signature = signature;
                AssetId = assetId;
                CacheKind = cacheKind;
                AlgorithmVersion = algorithmVersion;
                Parameters = parameters;
                Snapshot = snapshot;
                EstimatedBytes = estimatedBytes;
            }

            public ProjectEncodeState ProjectState { get; }
            public SQLiteProjectIndexCache SqliteCache { get; }
            public string FolderPath { get; }
            public string Signature { get; }
            public string AssetId { get; }
            public string CacheKind { get; }
            public int AlgorithmVersion { get; }
            public string Parameters { get; }
            public SkiaSharp.SKBitmap Snapshot { get; }
            public long EstimatedBytes { get; }
        }

        private static readonly StringComparer ProjectKeyComparer =
            OperatingSystem.IsLinux() ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase;
        private static readonly object EncodeQueueLock = new();
        private static readonly Queue<string> EncodeOrder = new();
        private static readonly Dictionary<string, PendingTextureEncode> EncodeByKey = new(StringComparer.Ordinal);
        private static readonly Dictionary<string, ProjectEncodeState> ProjectStates = new(ProjectKeyComparer);
        private static readonly List<ProjectEncodeState> DrainingStates = new();
        private sealed class DecodedThumbnailFlightPayload
        {
            public required byte[] Pixels { get; init; }
            public required int Width { get; init; }
            public required int Height { get; init; }
            public required int RowBytes { get; init; }
            public required SkiaSharp.SKColorType ColorType { get; init; }
            public required SkiaSharp.SKAlphaType AlphaType { get; init; }
            public required bool Downscaled { get; init; }
            public required int SourceWidth { get; init; }
            public required int SourceHeight { get; init; }
            public required bool FromCache { get; init; }
            public bool RequiresDirectDecodeFallback { get; init; }

            public static DecodedThumbnailFlightPayload CreateFallbackMarker(
                bool downscaled,
                int sourceWidth,
                int sourceHeight)
            {
                return new DecodedThumbnailFlightPayload
                {
                    Pixels = Array.Empty<byte>(),
                    Width = 0,
                    Height = 0,
                    RowBytes = 0,
                    ColorType = SkiaSharp.SKColorType.Unknown,
                    AlphaType = SkiaSharp.SKAlphaType.Unknown,
                    Downscaled = downscaled,
                    SourceWidth = sourceWidth,
                    SourceHeight = sourceHeight,
                    FromCache = false,
                    RequiresDirectDecodeFallback = true
                };
            }

            public static DecodedThumbnailFlightPayload? Capture(
                SkiaSharp.SKBitmap bitmap,
                bool fromCache,
                bool downscaled,
                int sourceWidth,
                int sourceHeight)
            {
                if (bitmap.Width <= 0 || bitmap.Height <= 0)
                {
                    return null;
                }

                var info = new SkiaSharp.SKImageInfo(bitmap.Width, bitmap.Height, bitmap.ColorType, bitmap.AlphaType);
                int byteCount = info.BytesSize;
                int rowBytes = info.RowBytes;
                if (byteCount <= 0 || rowBytes <= 0)
                {
                    return null;
                }

                using var pixmap = bitmap.PeekPixels();
                if (pixmap == null)
                {
                    return null;
                }

                var pixels = new byte[byteCount];
                var handle = GCHandle.Alloc(pixels, GCHandleType.Pinned);
                bool copied;
                try
                {
                    copied = pixmap.ReadPixels(info, handle.AddrOfPinnedObject(), rowBytes, 0, 0);
                }
                finally
                {
                    handle.Free();
                }

                if (!copied)
                {
                    return null;
                }

                return new DecodedThumbnailFlightPayload
                {
                    Pixels = pixels,
                    Width = info.Width,
                    Height = info.Height,
                    RowBytes = rowBytes,
                    ColorType = info.ColorType,
                    AlphaType = info.AlphaType,
                    Downscaled = downscaled,
                    SourceWidth = sourceWidth,
                    SourceHeight = sourceHeight,
                    FromCache = fromCache
                };
            }

            public TexturePreviewImageResult? ToResult()
            {
                var info = new SkiaSharp.SKImageInfo(Width, Height, ColorType, AlphaType);
                var bitmap = new SkiaSharp.SKBitmap(info);
                var destPtr = bitmap.GetPixels();
                if (destPtr == IntPtr.Zero)
                {
                    bitmap.Dispose();
                    return null;
                }

                if (bitmap.RowBytes == RowBytes)
                {
                    Marshal.Copy(Pixels, 0, destPtr, Pixels.Length);
                }
                else
                {
                    int copyBytesPerRow = Math.Min(RowBytes, bitmap.RowBytes);
                    for (int y = 0; y < Height; y++)
                    {
                        Marshal.Copy(Pixels, y * RowBytes, IntPtr.Add(destPtr, y * bitmap.RowBytes), copyBytesPerRow);
                    }
                }

                return new TexturePreviewImageResult(bitmap, FromCache, Downscaled, SourceWidth, SourceHeight);
            }
        }

        private static readonly SingleFlightCoalescer<string, DecodedThumbnailFlightPayload?> ThumbnailDecodeCoalescer = new(StringComparer.Ordinal);
        private static readonly int BaseMaxEncodeWorkers = Math.Max(1, Environment.ProcessorCount / 2);
        private static int ActiveEncodeWorkers;

        private static int GetMaxEncodeWorkers()
        {
            return GlobalWorkloadCoordinator.Default.GetRecommendedDegreeOfParallelism(
                WorkloadKind.Background,
                WorkloadPriority.Background,
                BaseMaxEncodeWorkers);
        }

        private static long EstimateBitmapBytes(SkiaSharp.SKBitmap snapshot)
        {
            return Math.Max(0L, (long)snapshot.Width * Math.Max(1, snapshot.Height) * Math.Max(1, snapshot.BytesPerPixel));
        }

        private static string NormalizeProjectKey(string? folderPath)
        {
            if (string.IsNullOrWhiteSpace(folderPath))
            {
                return string.Empty;
            }

            return SQLiteProjectIndexCache.NormalizeFolderPathKey(folderPath, OperatingSystem.IsLinux());
        }

        private static void DisposeProjectStateCtsIfUnused(ProjectEncodeState state)
        {
            if (!state.CtsDisposed && state.Cancelled && state.PendingCount == 0 && state.InFlightCount == 0)
            {
                state.CtsDisposed = true;
                try
                {
                    state.Cts.Dispose();
                }
                catch
                {
                }
            }
        }

        public static void CancelAndDrainForProject(string? folderPath)
        {
            var projectKey = NormalizeProjectKey(folderPath);
            if (string.IsNullOrEmpty(projectKey))
            {
                return;
            }

            var comparison = OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
            var drainedSnapshots = new List<SkiaSharp.SKBitmap>();
            ProjectEncodeState? removedState = null;

            lock (EncodeQueueLock)
            {
                if (ProjectStates.Remove(projectKey, out removedState))
                {
                    removedState.Cancelled = true;
                    try
                    {
                        removedState.Cts.Cancel();
                    }
                    catch (ObjectDisposedException)
                    {
                    }

                    if (removedState.InFlightCount > 0)
                    {
                        DrainingStates.Add(removedState);
                    }
                }

                if (EncodeByKey.Count > 0)
                {
                    var keysToRemove = new List<string>();
                    foreach (var kvp in EncodeByKey)
                    {
                        var matches = removedState != null
                            ? ReferenceEquals(kvp.Value.ProjectState, removedState)
                            : string.Equals(kvp.Value.ProjectState.ProjectKey, projectKey, comparison);
                        if (matches)
                        {
                            keysToRemove.Add(kvp.Key);
                            drainedSnapshots.Add(kvp.Value.Snapshot);
                            kvp.Value.ProjectState.PendingCount = Math.Max(0, kvp.Value.ProjectState.PendingCount - 1);
                        }
                    }

                    for (var i = 0; i < keysToRemove.Count; i++)
                    {
                        EncodeByKey.Remove(keysToRemove[i]);
                    }
                }

                while ((removedState != null && removedState.InFlightCount > 0)
                    || HasDrainingStateForProjectLocked(projectKey, comparison))
                {
                    Monitor.Wait(EncodeQueueLock);
                }

                if (removedState != null)
                {
                    DrainingStates.Remove(removedState);
                    DisposeProjectStateCtsIfUnused(removedState);
                }
            }

            for (var i = 0; i < drainedSnapshots.Count; i++)
            {
                try
                {
                    drainedSnapshots[i].Dispose();
                }
                catch
                {
                }
            }
        }

        private static bool HasDrainingStateForProjectLocked(string projectKey, StringComparison comparison)
        {
            for (var i = 0; i < DrainingStates.Count; i++)
            {
                var state = DrainingStates[i];
                if (state.InFlightCount > 0 && string.Equals(state.ProjectKey, projectKey, comparison))
                {
                    return true;
                }
            }

            return false;
        }

        public static void CancelAndDrainAll()
        {
            var drainedSnapshots = new List<SkiaSharp.SKBitmap>();
            var removedStates = new List<ProjectEncodeState>();

            lock (EncodeQueueLock)
            {
                foreach (var state in ProjectStates.Values)
                {
                    state.Cancelled = true;
                    try
                    {
                        state.Cts.Cancel();
                    }
                    catch (ObjectDisposedException)
                    {
                    }

                    if (state.InFlightCount > 0)
                    {
                        DrainingStates.Add(state);
                    }

                    removedStates.Add(state);
                }

                ProjectStates.Clear();

                foreach (var work in EncodeByKey.Values)
                {
                    drainedSnapshots.Add(work.Snapshot);
                    work.ProjectState.PendingCount = Math.Max(0, work.ProjectState.PendingCount - 1);
                }

                EncodeByKey.Clear();
                EncodeOrder.Clear();

                while (ActiveEncodeWorkers > 0)
                {
                    Monitor.Wait(EncodeQueueLock);
                }

                DrainingStates.Clear();
                for (var i = 0; i < removedStates.Count; i++)
                {
                    DisposeProjectStateCtsIfUnused(removedStates[i]);
                }
            }

            for (var i = 0; i < drainedSnapshots.Count; i++)
            {
                try
                {
                    drainedSnapshots[i].Dispose();
                }
                catch
                {
                }
            }
        }

        private static void EnqueueTextureEncode(
            SQLiteProjectIndexCache sqliteCache,
            string folderPath,
            string signature,
            string assetId,
            string cacheKind,
            int algorithmVersion,
            string parameters,
            SkiaSharp.SKBitmap snapshot)
        {
            var projectKey = NormalizeProjectKey(folderPath);
            if (string.IsNullOrEmpty(projectKey))
            {
                snapshot.Dispose();
                return;
            }

            var dedupeKey = string.Concat(projectKey, "\u001f", signature, "\u001f", assetId, "\u001f", cacheKind, "\u001f", algorithmVersion.ToString(CultureInfo.InvariantCulture), "\u001f", parameters);
            var estimatedBytes = EstimateBitmapBytes(snapshot);
            var maxWorkers = GetMaxEncodeWorkers();
            PendingTextureEncode? replaced = null;
            bool startWorker = false;

            lock (EncodeQueueLock)
            {
                if (!ProjectStates.TryGetValue(projectKey, out var state))
                {
                    state = new ProjectEncodeState(projectKey);
                    ProjectStates[projectKey] = state;
                }

                var work = new PendingTextureEncode(
                    state,
                    sqliteCache,
                    folderPath,
                    signature,
                    assetId,
                    cacheKind,
                    algorithmVersion,
                    parameters,
                    snapshot,
                    estimatedBytes);

                if (EncodeByKey.TryGetValue(dedupeKey, out replaced))
                {
                    replaced.ProjectState.PendingCount = Math.Max(0, replaced.ProjectState.PendingCount - 1);
                    EncodeByKey[dedupeKey] = work;
                    CacheCoordinatorRegistry.Default.RecordEviction(CacheCategory.Thumbnail, projectKey, replaced.EstimatedBytes);
                }
                else
                {
                    EncodeByKey[dedupeKey] = work;
                    EncodeOrder.Enqueue(dedupeKey);
                }

                state.PendingCount++;

                if (ActiveEncodeWorkers < maxWorkers)
                {
                    ActiveEncodeWorkers++;
                    startWorker = true;
                }
            }

            replaced?.Snapshot.Dispose();

            if (startWorker)
            {
                Task workerTask;
                using (ExecutionContext.SuppressFlow())
                {
                    workerTask = Task.Run(RunTextureEncodeWorkerAsync);
                }

                AsyncTaskObserver.Observe(workerTask, "ProjectPreviewCache.TextureEncodeWorker");
            }
        }

        private static async Task RunTextureEncodeWorkerAsync()
        {
            while (true)
            {
                PendingTextureEncode? next = null;
                CancellationToken ct = CancellationToken.None;
                List<SkiaSharp.SKBitmap>? cancelledSnapshots = null;
                bool exitWorker = false;
                lock (EncodeQueueLock)
                {
                    while (EncodeOrder.Count > 0)
                    {
                        var key = EncodeOrder.Dequeue();
                        if (EncodeByKey.Remove(key, out next))
                        {
                            next.ProjectState.PendingCount = Math.Max(0, next.ProjectState.PendingCount - 1);
                            if (next.ProjectState.Cancelled || next.ProjectState.Cts.IsCancellationRequested)
                            {
                                cancelledSnapshots ??= new List<SkiaSharp.SKBitmap>();
                                cancelledSnapshots.Add(next.Snapshot);
                                if (next.ProjectState.PendingCount == 0 && next.ProjectState.InFlightCount == 0)
                                {
                                    DrainingStates.Remove(next.ProjectState);
                                    DisposeProjectStateCtsIfUnused(next.ProjectState);
                                    Monitor.PulseAll(EncodeQueueLock);
                                }

                                next = null;
                                continue;
                            }

                            next.ProjectState.InFlightCount++;
                            ct = next.ProjectState.Cts.Token;
                            break;
                        }
                    }

                    if (next == null)
                    {
                        ActiveEncodeWorkers--;
                        if (ActiveEncodeWorkers == 0)
                        {
                            Monitor.PulseAll(EncodeQueueLock);
                        }
                        exitWorker = true;
                    }
                }

                if (cancelledSnapshots != null)
                {
                    for (var i = 0; i < cancelledSnapshots.Count; i++)
                    {
                        try
                        {
                            cancelledSnapshots[i].Dispose();
                        }
                        catch
                        {
                        }
                    }
                }

                if (exitWorker || next == null)
                {
                    return;
                }

                try
                {
                    using (next.Snapshot)
                    {
                        if (ct.IsCancellationRequested || Volatile.Read(ref next.ProjectState.Cancelled))
                        {
                            continue;
                        }

                        using var lease = await GlobalWorkloadCoordinator.Default.AcquireLeaseAsync(
                            new WorkloadDescriptor(
                                WorkloadKind.Background,
                                WorkloadPriority.Background,
                                EstimatedMemoryBytes: next.EstimatedBytes,
                                Source: "ProjectPreviewCache.TextureEncode"),
                            ct).ConfigureAwait(false);

                        if (ct.IsCancellationRequested || Volatile.Read(ref next.ProjectState.Cancelled))
                        {
                            continue;
                        }

                        using var stream = new MemoryStream();
                        next.Snapshot.WriteToStream(stream, ImageFormat.Png);

                        if (ct.IsCancellationRequested || Volatile.Read(ref next.ProjectState.Cancelled) || !Directory.Exists(next.FolderPath))
                        {
                            continue;
                        }

                        byte[] bytes;
                        string hash;
                        if (stream.TryGetBuffer(out var bufferSeg) && bufferSeg.Array is not null)
                        {
                            var span = bufferSeg.AsSpan();
                            hash = Convert.ToHexStringLower(SHA256.HashData(span));
                            if (ct.IsCancellationRequested || Volatile.Read(ref next.ProjectState.Cancelled) || !Directory.Exists(next.FolderPath))
                            {
                                continue;
                            }

                            bytes = bufferSeg.Offset == 0 && bufferSeg.Count == bufferSeg.Array.Length
                                ? bufferSeg.Array
                                : span.ToArray();
                        }
                        else
                        {
                            bytes = stream.ToArray();
                            hash = ComputeSha256Hex(bytes);
                            if (ct.IsCancellationRequested || Volatile.Read(ref next.ProjectState.Cancelled) || !Directory.Exists(next.FolderPath))
                            {
                                continue;
                            }
                        }

                        var payloadPath = GetPreviewCachePayloadPath(next.FolderPath, hash, ".texturepreview.png");
                        next.SqliteCache.EnqueuePreviewCachePayload(
                            next.FolderPath,
                            next.Signature,
                            next.AssetId,
                            next.CacheKind,
                            next.AlgorithmVersion,
                            next.Parameters,
                            hash,
                            bytes,
                            payloadPath);
                        CacheCoordinatorRegistry.Default.RecordPersistedBytesDelta(
                            CacheCategory.Thumbnail,
                            next.ProjectState.ProjectKey,
                            bytes.LongLength);
                    }
                }
                catch (OperationCanceledException)
                {
                }
                catch (ObjectDisposedException)
                {
                }
                catch (Exception ex)
                {
                    Logger.Warning($"Failed to save texture thumbnail cache: {ex.Message}");
                }
                finally
                {
                    lock (EncodeQueueLock)
                    {
                        var state = next.ProjectState;
                        state.InFlightCount = Math.Max(0, state.InFlightCount - 1);
                        if (state.PendingCount == 0 && state.InFlightCount == 0)
                        {
                            if (state.Cancelled)
                            {
                                DrainingStates.Remove(state);
                                DisposeProjectStateCtsIfUnused(state);
                                Monitor.PulseAll(EncodeQueueLock);
                            }
                            else if (ProjectStates.TryGetValue(state.ProjectKey, out var current) && ReferenceEquals(current, state))
                            {
                                ProjectStates.Remove(state.ProjectKey);
                                state.CtsDisposed = true;
                                try
                                {
                                    state.Cts.Dispose();
                                }
                                catch
                                {
                                }
                            }
                        }
                    }
                }
            }
        }
        internal static byte[]? LoadMeshPreviewGeometryBytes(
            SQLiteProjectIndexCache sqliteCache,
            string folderPath,
            ProjectScanResult? currentScanResult,
            Mesh mesh,
            float densityPercent,
            int algorithmVersion)
        {
            if (sqliteCache == null || mesh?.assetsFile == null || currentScanResult == null)
            {
                return null;
            }

            if (string.IsNullOrWhiteSpace(folderPath) || !Directory.Exists(folderPath))
            {
                return null;
            }

            try
            {
                var assetId = AssetHandle.BuildUniqueID(mesh.assetsFile, mesh.m_PathID);
                var signature = sqliteCache.GetFolderSignature(currentScanResult);
                var parameters = BuildMeshPreviewCacheParameters(mesh, densityPercent);
                if (!sqliteCache.TryLoadPreviewCacheBytes(
                    folderPath,
                    signature,
                    assetId,
                    "mesh-geometry",
                    algorithmVersion,
                    parameters,
                    out var bytes,
                    out var entry)
                    || bytes == null
                    || entry == null)
                {
                    return null;
                }

                if (!entry.IsInlineBlob
                    && (string.IsNullOrWhiteSpace(entry.PayloadPath)
                        || !IsPathInsideDirectory(GetPreviewCacheRoot(folderPath), entry.PayloadPath)))
                {
                    return null;
                }

                if (!string.Equals(ComputeSha256Hex(bytes), entry.PayloadHash, StringComparison.OrdinalIgnoreCase))
                {
                    return null;
                }

                return bytes;
            }
            catch (Exception ex)
            {
                Logger.Warning($"Failed to load mesh preview geometry cache: {ex.Message}");
                return null;
            }
        }

        internal static void EnqueueSaveMeshPreviewGeometryBytes(
            SQLiteProjectIndexCache sqliteCache,
            string folderPath,
            ProjectScanResult? currentScanResult,
            Mesh mesh,
            float densityPercent,
            byte[] bytes,
            int algorithmVersion)
        {
            if (sqliteCache == null || mesh?.assetsFile == null || currentScanResult == null || bytes == null)
            {
                return;
            }

            if (string.IsNullOrWhiteSpace(folderPath) || !Directory.Exists(folderPath))
            {
                return;
            }

            try
            {
                var hash = ComputeSha256Hex(bytes);
                var payloadPath = GetPreviewCachePayloadPath(folderPath, hash);
                var assetId = AssetHandle.BuildUniqueID(mesh.assetsFile, mesh.m_PathID);
                var signature = sqliteCache.GetFolderSignature(currentScanResult);
                sqliteCache.EnqueuePreviewCachePayload(
                    folderPath,
                    signature,
                    assetId,
                    "mesh-geometry",
                    algorithmVersion,
                    BuildMeshPreviewCacheParameters(mesh, densityPercent),
                    hash,
                    bytes,
                    payloadPath);
            }
            catch (Exception ex)
            {
                Logger.Warning($"Failed to enqueue mesh preview geometry cache: {ex.Message}");
            }
        }

        internal static TexturePreviewImageResult? TryLoadCachedTexturePreviewThumbnailByAssetId(
            SQLiteProjectIndexCache sqliteCache,
            string folderPath,
            ProjectScanResult? currentScanResult,
            string textureAssetId,
            int maxDimension,
            int algorithmVersion,
            bool forceNormalMapUnpack = false) =>
            TryLoadCachedTexturePreviewThumbnailByAssetId(
                sqliteCache,
                folderPath,
                currentScanResult,
                textureAssetId,
                maxDimension,
                algorithmVersion,
                forceNormalMapUnpack,
                expectedParameters: null,
                expectedSignature: null);

        internal static TexturePreviewImageResult? TryLoadCachedTexturePreviewThumbnailByAssetId(
            SQLiteProjectIndexCache sqliteCache,
            string folderPath,
            ProjectScanResult? currentScanResult,
            string textureAssetId,
            int maxDimension,
            int algorithmVersion,
            bool forceNormalMapUnpack,
            string? expectedParameters,
            string? expectedSignature = null)
        {
            if (sqliteCache == null
                || string.IsNullOrWhiteSpace(textureAssetId)
                || currentScanResult == null
                || string.IsNullOrWhiteSpace(folderPath)
                || !Directory.Exists(folderPath))
            {
                return null;
            }

            try
            {
                var signature = sqliteCache.GetFolderSignature(currentScanResult);
                if (!string.IsNullOrWhiteSpace(expectedSignature)
                    && !string.Equals(signature, expectedSignature, StringComparison.Ordinal))
                {
                    return null;
                }

                var cacheKind = forceNormalMapUnpack ? "texture-normal-thumbnail-png" : "texture-thumbnail-png";
                byte[]? bytes;
                PreviewCacheEntry? entry;
                bool loaded;
                if (!string.IsNullOrWhiteSpace(expectedParameters))
                {
                    loaded = sqliteCache.TryLoadPreviewCacheBytes(
                        folderPath,
                        signature,
                        textureAssetId,
                        cacheKind,
                        algorithmVersion,
                        expectedParameters,
                        out bytes,
                        out entry);
                }
                else
                {
                    var parametersPrefix = "max=" + maxDimension.ToString(CultureInfo.InvariantCulture) + "|";
                    loaded = sqliteCache.TryLoadLatestPreviewCacheBytesByAssetId(
                        folderPath,
                        signature,
                        textureAssetId,
                        cacheKind,
                        algorithmVersion,
                        parametersPrefix,
                        out bytes,
                        out entry);
                }

                if (loaded
                    && bytes != null
                    && entry != null
                    && (entry.IsInlineBlob
                        || (!string.IsNullOrWhiteSpace(entry.PayloadPath)
                            && IsPathInsideDirectory(GetPreviewCacheRoot(folderPath), entry.PayloadPath))))
                {
                    if (string.Equals(ComputeSha256Hex(bytes), entry.PayloadHash, StringComparison.OrdinalIgnoreCase))
                    {
                        var cachedImage = ImageExtensions.DecodeBgraUnpremul(bytes);
                        if (cachedImage != null)
                        {
                            CacheCoordinatorRegistry.Default.RecordHit(CacheCategory.Thumbnail, NormalizeProjectKey(folderPath));
                            return new TexturePreviewImageResult(
                                cachedImage,
                                fromCache: true,
                                downscaled: false,
                                cachedImage.Width,
                                cachedImage.Height);
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                Logger.Warning($"Failed to load cached texture thumbnail by asset id: {ex.Message}");
            }

            CacheCoordinatorRegistry.Default.RecordMiss(CacheCategory.Thumbnail, NormalizeProjectKey(folderPath));
            return null;
        }

        internal static TexturePreviewImageResult? LoadTexturePreviewThumbnail(
            SQLiteProjectIndexCache sqliteCache,
            string folderPath,
            ProjectScanResult? currentScanResult,
            Texture2D texture,
            int maxDimension,
            int algorithmVersion,
            PreviewImageLimiter limitPreviewImage,
            bool forceNormalMapUnpack = false)
        {
            if (texture == null)
            {
                return null;
            }

            var sourceWidth = texture.m_Width;
            var sourceHeight = texture.m_Height;
            var cacheKind = forceNormalMapUnpack ? "texture-normal-thumbnail-png" : "texture-thumbnail-png";
            var canUsePersistentCache = sqliteCache != null
                && texture.assetsFile != null
                && currentScanResult != null
                && !string.IsNullOrWhiteSpace(folderPath)
                && Directory.Exists(folderPath);

            var projectKey = string.IsNullOrWhiteSpace(folderPath) ? null : NormalizeProjectKey(folderPath);
            string? persistentAssetId = null;
            string? persistentSignature = null;
            string? persistentParameters = null;

            if (canUsePersistentCache)
            {
                try
                {
                    persistentAssetId = AssetHandle.BuildUniqueID(texture.assetsFile!, texture.m_PathID);
                    persistentSignature = sqliteCache!.GetFolderSignature(currentScanResult!);
                    persistentParameters = BuildTexturePreviewCacheParameters(texture, maxDimension, forceNormalMapUnpack);
                    if (sqliteCache.TryLoadPreviewCacheBytes(
                        folderPath,
                        persistentSignature,
                        persistentAssetId,
                        cacheKind,
                        algorithmVersion,
                        persistentParameters,
                        out var bytes,
                        out var entry)
                        && bytes != null
                        && entry != null
                        && (entry.IsInlineBlob
                            || (!string.IsNullOrWhiteSpace(entry.PayloadPath)
                                && IsPathInsideDirectory(GetPreviewCacheRoot(folderPath), entry.PayloadPath))))
                    {
                        if (string.Equals(ComputeSha256Hex(bytes), entry.PayloadHash, StringComparison.OrdinalIgnoreCase))
                        {
                            var cachedImage = ImageExtensions.DecodeBgraUnpremul(bytes);
                            if (cachedImage != null)
                            {
                                CacheCoordinatorRegistry.Default.RecordHit(CacheCategory.Thumbnail, projectKey);
                                return new TexturePreviewImageResult(
                                    cachedImage,
                                    fromCache: true,
                                    downscaled: sourceWidth > cachedImage.Width || sourceHeight > cachedImage.Height,
                                    sourceWidth,
                                    sourceHeight);
                            }
                        }
                    }
                }
                catch (Exception ex)
                {
                    Logger.Warning($"Failed to load texture thumbnail cache: {ex.Message}");
                }
            }

            string? flightKey = null;
            if (canUsePersistentCache && persistentAssetId != null && persistentSignature != null && persistentParameters != null)
            {
                flightKey = string.Concat(
                    projectKey ?? string.Empty,
                    "\u001f",
                    persistentSignature,
                    "\u001f",
                    persistentAssetId,
                    "\u001f",
                    cacheKind,
                    "\u001f",
                    algorithmVersion.ToString(CultureInfo.InvariantCulture),
                    "\u001f",
                    persistentParameters);
            }
            else if (texture.assetsFile != null)
            {
                var parameters = BuildTexturePreviewCacheParameters(texture, maxDimension, forceNormalMapUnpack);
                flightKey = string.Concat(
                    texture.assetsFile.fullName ?? texture.assetsFile.fileName ?? string.Empty,
                    "\u001f",
                    texture.m_PathID.ToString(CultureInfo.InvariantCulture),
                    "\u001f",
                    cacheKind,
                    "\u001f",
                    algorithmVersion.ToString(CultureInfo.InvariantCulture),
                    "\u001f",
                    parameters);
            }

            if (flightKey != null)
            {
                bool fallbackFromNonReadable = false;
                TexturePreviewImageResult? fallbackDirect = null;
                var payload = ThumbnailDecodeCoalescer.Execute(flightKey, _ =>
                {
                    CacheCoordinatorRegistry.Default.RecordMiss(CacheCategory.Thumbnail, projectKey);
                    long startTicks = Stopwatch.GetTimestamp();
                    var decoded = DecodeTexturePreviewBitmap(texture, forceNormalMapUnpack);
                    double rebuildMs = Stopwatch.GetElapsedTime(startTicks).TotalMilliseconds;
                    CacheCoordinatorRegistry.Default.RecordRebuild(CacheCategory.Thumbnail, projectKey, rebuildMs);
                    if (decoded == null)
                    {
                        return null;
                    }

                    var isDownscaled = limitPreviewImage != null && limitPreviewImage(ref decoded, maxDimension);
                    if (canUsePersistentCache && sqliteCache != null && !string.IsNullOrEmpty(folderPath))
                    {
                        var snapshotForCache = decoded.Copy();
                        if (snapshotForCache != null)
                        {
                            EnqueueTextureEncode(
                                sqliteCache,
                                folderPath,
                                persistentSignature ?? sqliteCache.GetFolderSignature(currentScanResult!),
                                persistentAssetId ?? AssetHandle.BuildUniqueID(texture.assetsFile!, texture.m_PathID),
                                cacheKind,
                                algorithmVersion,
                                persistentParameters ?? BuildTexturePreviewCacheParameters(texture, maxDimension, forceNormalMapUnpack),
                                snapshotForCache);
                        }
                    }

                    var captured = DecodedThumbnailFlightPayload.Capture(decoded, fromCache: false, isDownscaled, sourceWidth, sourceHeight);
                    if (captured != null)
                    {
                        decoded.Dispose();
                        return captured;
                    }

                    fallbackFromNonReadable = true;
                    fallbackDirect = new TexturePreviewImageResult(decoded, fromCache: false, isDownscaled, sourceWidth, sourceHeight);
                    return DecodedThumbnailFlightPayload.CreateFallbackMarker(isDownscaled, sourceWidth, sourceHeight);
                });

                if (fallbackFromNonReadable && fallbackDirect != null)
                {
                    return fallbackDirect;
                }

                if (payload == null || !payload.RequiresDirectDecodeFallback)
                {
                    return payload?.ToResult();
                }
            }

            CacheCoordinatorRegistry.Default.RecordMiss(CacheCategory.Thumbnail, projectKey);
            long directStartTicks = Stopwatch.GetTimestamp();
            var image = DecodeTexturePreviewBitmap(texture, forceNormalMapUnpack);
            CacheCoordinatorRegistry.Default.RecordRebuild(
                CacheCategory.Thumbnail,
                projectKey,
                Stopwatch.GetElapsedTime(directStartTicks).TotalMilliseconds);
            if (image == null)
            {
                return null;
            }

            var downscaled = limitPreviewImage != null && limitPreviewImage(ref image, maxDimension);
            return new TexturePreviewImageResult(image, fromCache: false, downscaled, sourceWidth, sourceHeight);
        }

        private static bool IsUnambiguousRgNormalFormat(TextureFormat format)
            => format is TextureFormat.BC5 or TextureFormat.EAC_RG or TextureFormat.EAC_RG_SIGNED;

        private static bool IsPixelHeuristicNormalFormat(TextureFormat format)
            => format is TextureFormat.DXT5 or TextureFormat.DXT5Crunched
                || NormalMapReconstruction.IsAstcFormat(format);

        internal static SkiaSharp.SKBitmap? DecodeTexturePreviewBitmap(Texture2D texture, bool forceNormalMapUnpack)
        {
            if (forceNormalMapUnpack && IsPixelHeuristicNormalFormat(texture.m_TextureFormat))
            {
                var bitmap = texture.ConvertToImage(flip: true, unpackNormalMap: false);
                if (bitmap != null)
                {
                    Texture2DConverter.UnpackNormalMapBgra32(
                        bitmap.GetPixelSpan(),
                        texture.m_TextureFormat,
                        isNormalMap: true,
                        forceUnpack: false);
                }

                return bitmap;
            }

            bool effectiveForceUnpack = forceNormalMapUnpack && IsUnambiguousRgNormalFormat(texture.m_TextureFormat);
            return texture.ConvertToImage(
                flip: true,
                unpackNormalMap: true,
                forceNormalMapUnpack: effectiveForceUnpack);
        }

        internal static string BuildMeshPreviewCacheParameters(Mesh mesh, float densityPercent)
        {
            return string.Join("|",
                "density=" + densityPercent.ToString("0.###", CultureInfo.InvariantCulture),
                "vertices=" + mesh.m_VertexCount.ToString(CultureInfo.InvariantCulture),
                "indices=" + (mesh.m_Indices?.Count ?? 0).ToString(CultureInfo.InvariantCulture),
                "submeshes=" + (mesh.m_SubMeshes?.Length ?? 0).ToString(CultureInfo.InvariantCulture),
                "bytes=" + mesh.byteSize.ToString(CultureInfo.InvariantCulture));
        }

        internal static string BuildTexturePreviewCacheParameters(Texture2D texture, int maxDimension) =>
            BuildTexturePreviewCacheParameters(texture, maxDimension, forceNormalMapUnpack: false);

        internal static string BuildTexturePreviewCacheParameters(Texture2D texture, int maxDimension, bool forceNormalMapUnpack)
        {
            var baseParams = string.Join("|",
                "max=" + maxDimension.ToString(CultureInfo.InvariantCulture),
                "width=" + texture.m_Width.ToString(CultureInfo.InvariantCulture),
                "height=" + texture.m_Height.ToString(CultureInfo.InvariantCulture),
                "format=" + texture.m_TextureFormat,
                "mips=" + texture.m_MipCount.ToString(CultureInfo.InvariantCulture),
                "bytes=" + texture.byteSize.ToString(CultureInfo.InvariantCulture),
                "streamSize=" + (texture.m_StreamData?.size ?? 0).ToString(CultureInfo.InvariantCulture),
                "streamOffset=" + (texture.m_StreamData?.offset ?? 0).ToString(CultureInfo.InvariantCulture));
            return forceNormalMapUnpack ? baseParams + "|normalUnpack=1" : baseParams;
        }
    }
}

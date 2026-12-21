using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using static AssetStudio.Modding.ProjectCacheStorage;
using PreviewImageLimiter = AssetStudio.Modding.ProjectLoadingService.PreviewImageLimiter;

namespace AssetStudio.Modding
{
    internal static class ProjectPreviewCache
    {
        private sealed class PendingTextureEncode
        {
            public PendingTextureEncode(
                SQLiteProjectIndexCache sqliteCache,
                string folderPath,
                string signature,
                string assetId,
                string cacheKind,
                int algorithmVersion,
                string parameters,
                SkiaSharp.SKBitmap snapshot)
            {
                SqliteCache = sqliteCache;
                FolderPath = folderPath;
                Signature = signature;
                AssetId = assetId;
                CacheKind = cacheKind;
                AlgorithmVersion = algorithmVersion;
                Parameters = parameters;
                Snapshot = snapshot;
            }

            public SQLiteProjectIndexCache SqliteCache { get; }
            public string FolderPath { get; }
            public string Signature { get; }
            public string AssetId { get; }
            public string CacheKind { get; }
            public int AlgorithmVersion { get; }
            public string Parameters { get; }
            public SkiaSharp.SKBitmap Snapshot { get; }
        }

        private static readonly object EncodeQueueLock = new();
        private static readonly Queue<string> EncodeOrder = new();
        private static readonly Dictionary<string, PendingTextureEncode> EncodeByKey = new(StringComparer.Ordinal);
        private static readonly int MaxEncodeWorkers = Math.Clamp(Environment.ProcessorCount / 2, 1, 2);
        private static int ActiveEncodeWorkers;

        private static void EnqueueTextureEncode(PendingTextureEncode work)
        {
            var dedupeKey = string.Concat(work.FolderPath, "\u001f", work.AssetId, "\u001f", work.CacheKind, "\u001f", work.AlgorithmVersion.ToString(CultureInfo.InvariantCulture), "\u001f", work.Parameters);
            PendingTextureEncode? replaced = null;
            bool startWorker = false;

            lock (EncodeQueueLock)
            {
                if (EncodeByKey.TryGetValue(dedupeKey, out replaced))
                {
                    EncodeByKey[dedupeKey] = work;
                }
                else
                {
                    EncodeByKey[dedupeKey] = work;
                    EncodeOrder.Enqueue(dedupeKey);
                }

                if (ActiveEncodeWorkers < MaxEncodeWorkers)
                {
                    ActiveEncodeWorkers++;
                    startWorker = true;
                }
            }

            replaced?.Snapshot.Dispose();

            if (startWorker)
            {
                var workerTask = Task.Run(RunTextureEncodeWorker);
                AsyncTaskObserver.Observe(workerTask, "ProjectPreviewCache.TextureEncodeWorker");
            }
        }

        private static void RunTextureEncodeWorker()
        {
            while (true)
            {
                PendingTextureEncode? next = null;
                lock (EncodeQueueLock)
                {
                    while (EncodeOrder.Count > 0)
                    {
                        var key = EncodeOrder.Dequeue();
                        if (EncodeByKey.Remove(key, out next))
                        {
                            break;
                        }
                    }

                    if (next == null)
                    {
                        ActiveEncodeWorkers--;
                        return;
                    }
                }

                try
                {
                    using (next.Snapshot)
                    {
                        using var stream = new MemoryStream();
                        next.Snapshot.WriteToStream(stream, ImageFormat.Png);
                        var bytes = stream.ToArray();
                        var hash = ComputeSha256Hex(bytes);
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
                    }
                }
                catch (ObjectDisposedException)
                {
                }
                catch (Exception ex)
                {
                    Logger.Warning($"Failed to save texture thumbnail cache: {ex.Message}");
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
            bool forceNormalMapUnpack = false)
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
                var cacheKind = forceNormalMapUnpack ? "texture-normal-thumbnail-png" : "texture-thumbnail-png";
                var parametersPrefix = "max=" + maxDimension.ToString(CultureInfo.InvariantCulture) + "|";
                if (sqliteCache.TryLoadLatestPreviewCacheBytesByAssetId(
                    folderPath,
                    signature,
                    textureAssetId,
                    cacheKind,
                    algorithmVersion,
                    parametersPrefix,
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

            if (canUsePersistentCache)
            {
                try
                {
                    var assetId = AssetHandle.BuildUniqueID(texture.assetsFile!, texture.m_PathID);
                    var signature = sqliteCache!.GetFolderSignature(currentScanResult!);
                    var parameters = BuildTexturePreviewCacheParameters(texture, maxDimension, forceNormalMapUnpack);
                    if (sqliteCache.TryLoadPreviewCacheBytes(
                        folderPath,
                        signature,
                        assetId,
                        cacheKind,
                        algorithmVersion,
                        parameters,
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

            var image = texture.ConvertToImage(flip: true, unpackNormalMap: true, forceNormalMapUnpack: forceNormalMapUnpack);
            if (image == null)
            {
                return null;
            }

            var downscaled = limitPreviewImage != null && limitPreviewImage(ref image, maxDimension);
            if (canUsePersistentCache)
            {
                // Persist PNG thumbnail through a bounded encoder queue so rendering never blocks or floods the ThreadPool.
                var snapshotForCache = image.Copy();
                if (snapshotForCache != null)
                {
                    var assetId = AssetHandle.BuildUniqueID(texture.assetsFile!, texture.m_PathID);
                    var signature = sqliteCache!.GetFolderSignature(currentScanResult!);
                    var parameters = BuildTexturePreviewCacheParameters(texture, maxDimension, forceNormalMapUnpack);
                    EnqueueTextureEncode(new PendingTextureEncode(
                        sqliteCache,
                        folderPath,
                        signature,
                        assetId,
                        cacheKind,
                        algorithmVersion,
                        parameters,
                        snapshotForCache));
                }
            }

            return new TexturePreviewImageResult(image, fromCache: false, downscaled, sourceWidth, sourceHeight);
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

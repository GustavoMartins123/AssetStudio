#nullable enable
using System;
using System.Collections.Generic;
using System.Numerics;
using Microsoft.Data.Sqlite;

namespace AssetStudio.Indexing
{
    public readonly record struct SpatialRegionSummary(
        int RegionX,
        int RegionZ,
        bool IsOutlier,
        Vector3 Min,
        Vector3 Max,
        int ItemCount,
        long EstimatedBytes,
        uint LodMask,
        bool HasColliders);

    public readonly record struct SpatialBoundItemRecord(
        int RegionX,
        int RegionZ,
        bool IsOutlier,
        int ItemIndex,
        long GameObjectPathId,
        int MeshKey,
        int MaterialKey,
        Vector3 Min,
        Vector3 Max,
        uint LodMask,
        uint Flags);

    public static class Scene3DSpatialBoundsStore
    {
        public const uint FlagIsCollider = 1u << 7;
        public const uint FlagNonStandardBounds = 1u << 14;
        private const long DefaultEstimatedBytesPerItem = 192L;

        public static bool WriteSceneSpatialBounds(
            SQLiteProjectIndexCache cache,
            string folderPath,
            string signature,
            string sceneKey,
            IEnumerable<SpatialBoundItemRecord> items,
            bool replaceExisting = true,
            Func<SpatialBoundItemRecord, long>? itemByteEstimator = null)
        {
            ArgumentNullException.ThrowIfNull(cache);
            ArgumentNullException.ThrowIfNull(items);
            if (string.IsNullOrWhiteSpace(folderPath)
                || string.IsNullOrWhiteSpace(signature)
                || string.IsNullOrWhiteSpace(sceneKey))
            {
                return false;
            }

            return cache.ExecuteProjectWriteTransaction(folderPath, signature, (conn, tx, projectId) =>
            {
                WriteSceneSpatialBounds(conn, tx, projectId, sceneKey, items, replaceExisting, itemByteEstimator);
            });
        }

        public static void WriteSceneSpatialBounds(
            SqliteConnection conn,
            SqliteTransaction tx,
            long projectId,
            string sceneKey,
            IEnumerable<SpatialBoundItemRecord> items,
            bool replaceExisting = true,
            Func<SpatialBoundItemRecord, long>? itemByteEstimator = null)
        {
            ArgumentNullException.ThrowIfNull(conn);
            ArgumentNullException.ThrowIfNull(tx);
            ArgumentNullException.ThrowIfNull(items);
            if (string.IsNullOrWhiteSpace(sceneKey))
            {
                throw new ArgumentException("Scene key cannot be empty.", nameof(sceneKey));
            }

            if (replaceExisting)
            {
                DeleteSceneSpatialBounds(conn, tx, projectId, sceneKey);
            }

            var regionAccumulators = replaceExisting
                ? new Dictionary<(int RegionX, int RegionZ, bool IsOutlier), RegionAccumulator>()
                : null;
            var touchedRegions = replaceExisting
                ? null
                : new HashSet<(int RegionX, int RegionZ, bool IsOutlier)>();

            using (var itemCmd = conn.CreateCommand())
            {
                itemCmd.Transaction = tx;
                itemCmd.CommandText = @"
                    INSERT OR REPLACE INTO Scene3DSpatialBounds (
                        ProjectId, SceneKey, RegionX, RegionZ, IsOutlier, ItemIndex,
                        GameObjectPathId, MeshKey, MaterialKey,
                        MinX, MinY, MinZ, MaxX, MaxY, MaxZ, LodMask, Flags)
                    VALUES (
                        @projectId, @sceneKey, @regionX, @regionZ, @isOutlier, @itemIndex,
                        @goPathId, @meshKey, @materialKey,
                        @minX, @minY, @minZ, @maxX, @maxY, @maxZ, @lodMask, @flags);";

                var pProjectId = itemCmd.Parameters.Add("@projectId", SqliteType.Integer);
                var pSceneKey = itemCmd.Parameters.Add("@sceneKey", SqliteType.Text);
                var pRegionX = itemCmd.Parameters.Add("@regionX", SqliteType.Integer);
                var pRegionZ = itemCmd.Parameters.Add("@regionZ", SqliteType.Integer);
                var pIsOutlier = itemCmd.Parameters.Add("@isOutlier", SqliteType.Integer);
                var pItemIndex = itemCmd.Parameters.Add("@itemIndex", SqliteType.Integer);
                var pGoPathId = itemCmd.Parameters.Add("@goPathId", SqliteType.Integer);
                var pMeshKey = itemCmd.Parameters.Add("@meshKey", SqliteType.Integer);
                var pMaterialKey = itemCmd.Parameters.Add("@materialKey", SqliteType.Integer);
                var pMinX = itemCmd.Parameters.Add("@minX", SqliteType.Real);
                var pMinY = itemCmd.Parameters.Add("@minY", SqliteType.Real);
                var pMinZ = itemCmd.Parameters.Add("@minZ", SqliteType.Real);
                var pMaxX = itemCmd.Parameters.Add("@maxX", SqliteType.Real);
                var pMaxY = itemCmd.Parameters.Add("@maxY", SqliteType.Real);
                var pMaxZ = itemCmd.Parameters.Add("@maxZ", SqliteType.Real);
                var pLodMask = itemCmd.Parameters.Add("@lodMask", SqliteType.Integer);
                var pFlags = itemCmd.Parameters.Add("@flags", SqliteType.Integer);

                pProjectId.Value = projectId;
                pSceneKey.Value = sceneKey;
                itemCmd.Prepare();

                foreach (var rec in items)
                {
                    bool isStandard = IsStandardFiniteAabb(rec.Min, rec.Max) && (rec.Flags & FlagNonStandardBounds) == 0u;
                    bool effectiveIsOutlier = rec.IsOutlier || !isStandard;
                    uint effectiveFlags = isStandard ? rec.Flags : (rec.Flags | FlagNonStandardBounds);

                    pRegionX.Value = rec.RegionX;
                    pRegionZ.Value = rec.RegionZ;
                    pIsOutlier.Value = effectiveIsOutlier ? 1 : 0;
                    pItemIndex.Value = rec.ItemIndex;
                    pGoPathId.Value = rec.GameObjectPathId;
                    pMeshKey.Value = rec.MeshKey;
                    pMaterialKey.Value = rec.MaterialKey;
                    pMinX.Value = SanitizeReal(rec.Min.X);
                    pMinY.Value = SanitizeReal(rec.Min.Y);
                    pMinZ.Value = SanitizeReal(rec.Min.Z);
                    pMaxX.Value = SanitizeReal(rec.Max.X);
                    pMaxY.Value = SanitizeReal(rec.Max.Y);
                    pMaxZ.Value = SanitizeReal(rec.Max.Z);
                    pLodMask.Value = (long)rec.LodMask;
                    pFlags.Value = (long)effectiveFlags;
                    itemCmd.ExecuteNonQuery();

                    var key = (rec.RegionX, rec.RegionZ, effectiveIsOutlier);
                    if (regionAccumulators != null)
                    {
                        if (!regionAccumulators.TryGetValue(key, out var acc))
                        {
                            acc = RegionAccumulator.CreateEmpty();
                        }

                        var effectiveRecord = rec with { IsOutlier = effectiveIsOutlier, Flags = effectiveFlags };
                        acc.Accumulate(effectiveRecord, isStandard, itemByteEstimator);
                        regionAccumulators[key] = acc;
                    }
                    else
                    {
                        touchedRegions!.Add(key);
                    }
                }
            }

            if (touchedRegions != null)
            {
                if (touchedRegions.Count == 0)
                {
                    return;
                }

                regionAccumulators = ReaggregateRegionsFromTable(conn, tx, projectId, sceneKey, touchedRegions, itemByteEstimator);
            }

            if (regionAccumulators == null || regionAccumulators.Count == 0)
            {
                return;
            }

            WriteRegionSummaries(conn, tx, projectId, sceneKey, regionAccumulators);
        }

        private static Dictionary<(int RegionX, int RegionZ, bool IsOutlier), RegionAccumulator> ReaggregateRegionsFromTable(
            SqliteConnection conn,
            SqliteTransaction tx,
            long projectId,
            string sceneKey,
            HashSet<(int RegionX, int RegionZ, bool IsOutlier)> touchedRegions,
            Func<SpatialBoundItemRecord, long>? itemByteEstimator)
        {
            var result = new Dictionary<(int RegionX, int RegionZ, bool IsOutlier), RegionAccumulator>(touchedRegions.Count);

            using var selectCmd = conn.CreateCommand();
            selectCmd.Transaction = tx;
            selectCmd.CommandText = @"
                SELECT RegionX, RegionZ, IsOutlier, ItemIndex, GameObjectPathId, MeshKey, MaterialKey,
                       MinX, MinY, MinZ, MaxX, MaxY, MaxZ, LodMask, Flags
                FROM Scene3DSpatialBounds
                WHERE ProjectId = @projectId
                  AND SceneKey = @sceneKey
                  AND RegionX = @regionX
                  AND RegionZ = @regionZ
                  AND IsOutlier = @isOutlier;";

            var pProjectId = selectCmd.Parameters.Add("@projectId", SqliteType.Integer);
            var pSceneKey = selectCmd.Parameters.Add("@sceneKey", SqliteType.Text);
            var pRegionX = selectCmd.Parameters.Add("@regionX", SqliteType.Integer);
            var pRegionZ = selectCmd.Parameters.Add("@regionZ", SqliteType.Integer);
            var pIsOutlier = selectCmd.Parameters.Add("@isOutlier", SqliteType.Integer);
            pProjectId.Value = projectId;
            pSceneKey.Value = sceneKey;
            selectCmd.Prepare();

            foreach (var key in touchedRegions)
            {
                pRegionX.Value = key.RegionX;
                pRegionZ.Value = key.RegionZ;
                pIsOutlier.Value = key.IsOutlier ? 1 : 0;

                var acc = RegionAccumulator.CreateEmpty();
                using var reader = selectCmd.ExecuteReader();
                while (reader.Read())
                {
                    var rec = ReadItemRow(reader);
                    bool isStandard = IsStandardFiniteAabb(rec.Min, rec.Max) && (rec.Flags & FlagNonStandardBounds) == 0u;
                    acc.Accumulate(rec, isStandard, itemByteEstimator);
                }

                if (acc.ItemCount > 0)
                {
                    result[key] = acc;
                }
            }

            return result;
        }

        private static void WriteRegionSummaries(
            SqliteConnection conn,
            SqliteTransaction tx,
            long projectId,
            string sceneKey,
            Dictionary<(int RegionX, int RegionZ, bool IsOutlier), RegionAccumulator> regionAccumulators)
        {
            using var regionCmd = conn.CreateCommand();
            regionCmd.Transaction = tx;
            regionCmd.CommandText = @"
                INSERT OR REPLACE INTO Scene3DSpatialRegions (
                    ProjectId, SceneKey, RegionX, RegionZ, IsOutlier,
                    MinX, MinY, MinZ, MaxX, MaxY, MaxZ,
                    ItemCount, EstimatedBytes, LodMask, HasColliders)
                VALUES (
                    @projectId, @sceneKey, @regionX, @regionZ, @isOutlier,
                    @minX, @minY, @minZ, @maxX, @maxY, @maxZ,
                    @itemCount, @estimatedBytes, @lodMask, @hasColliders);";

            var rpProjectId = regionCmd.Parameters.Add("@projectId", SqliteType.Integer);
            var rpSceneKey = regionCmd.Parameters.Add("@sceneKey", SqliteType.Text);
            var rpRegionX = regionCmd.Parameters.Add("@regionX", SqliteType.Integer);
            var rpRegionZ = regionCmd.Parameters.Add("@regionZ", SqliteType.Integer);
            var rpIsOutlier = regionCmd.Parameters.Add("@isOutlier", SqliteType.Integer);
            var rpMinX = regionCmd.Parameters.Add("@minX", SqliteType.Real);
            var rpMinY = regionCmd.Parameters.Add("@minY", SqliteType.Real);
            var rpMinZ = regionCmd.Parameters.Add("@minZ", SqliteType.Real);
            var rpMaxX = regionCmd.Parameters.Add("@maxX", SqliteType.Real);
            var rpMaxY = regionCmd.Parameters.Add("@maxY", SqliteType.Real);
            var rpMaxZ = regionCmd.Parameters.Add("@maxZ", SqliteType.Real);
            var rpItemCount = regionCmd.Parameters.Add("@itemCount", SqliteType.Integer);
            var rpEstimatedBytes = regionCmd.Parameters.Add("@estimatedBytes", SqliteType.Integer);
            var rpLodMask = regionCmd.Parameters.Add("@lodMask", SqliteType.Integer);
            var rpHasColliders = regionCmd.Parameters.Add("@hasColliders", SqliteType.Integer);

            rpProjectId.Value = projectId;
            rpSceneKey.Value = sceneKey;
            regionCmd.Prepare();

            foreach (var kvp in regionAccumulators)
            {
                var (rx, rz, isOutlier) = kvp.Key;
                var acc = kvp.Value;
                bool unboundedSentinel = acc.HasNonStandard || !acc.HasFiniteBounds;
                rpRegionX.Value = rx;
                rpRegionZ.Value = rz;
                rpIsOutlier.Value = isOutlier ? 1 : 0;
                rpMinX.Value = unboundedSentinel ? 1.0 : acc.MinX;
                rpMinY.Value = unboundedSentinel ? 0.0 : acc.MinY;
                rpMinZ.Value = unboundedSentinel ? 0.0 : acc.MinZ;
                rpMaxX.Value = unboundedSentinel ? -1.0 : acc.MaxX;
                rpMaxY.Value = unboundedSentinel ? 0.0 : acc.MaxY;
                rpMaxZ.Value = unboundedSentinel ? 0.0 : acc.MaxZ;
                rpItemCount.Value = acc.ItemCount;
                rpEstimatedBytes.Value = acc.EstimatedBytes;
                rpLodMask.Value = (long)acc.LodMask;
                rpHasColliders.Value = acc.HasColliders ? 1 : 0;
                regionCmd.ExecuteNonQuery();
            }
        }

        public static void DeleteSceneSpatialBounds(
            SQLiteProjectIndexCache cache,
            string folderPath,
            string signature,
            string sceneKey)
        {
            ArgumentNullException.ThrowIfNull(cache);
            if (string.IsNullOrWhiteSpace(folderPath)
                || string.IsNullOrWhiteSpace(signature)
                || string.IsNullOrWhiteSpace(sceneKey))
            {
                return;
            }

            cache.ExecuteProjectWriteTransaction(folderPath, signature, (conn, tx, projectId) =>
            {
                DeleteSceneSpatialBounds(conn, tx, projectId, sceneKey);
            });
        }

        public static void DeleteSceneSpatialBounds(SqliteConnection conn, SqliteTransaction tx, long projectId, string sceneKey)
        {
            ArgumentNullException.ThrowIfNull(conn);
            ArgumentNullException.ThrowIfNull(tx);

            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = @"
                DELETE FROM Scene3DSpatialBounds WHERE ProjectId = @projectId AND SceneKey = @sceneKey;
                DELETE FROM Scene3DSpatialRegions WHERE ProjectId = @projectId AND SceneKey = @sceneKey;";
            cmd.Parameters.AddWithValue("@projectId", projectId);
            cmd.Parameters.AddWithValue("@sceneKey", sceneKey);
            cmd.ExecuteNonQuery();
        }

        public static void ReadRegionSummaries(
            SQLiteProjectIndexCache cache,
            string folderPath,
            string signature,
            string sceneKey,
            List<SpatialRegionSummary> results,
            bool includeOutliers = true)
        {
            ArgumentNullException.ThrowIfNull(cache);
            ArgumentNullException.ThrowIfNull(results);
            if (string.IsNullOrWhiteSpace(folderPath)
                || string.IsNullOrWhiteSpace(signature)
                || string.IsNullOrWhiteSpace(sceneKey))
            {
                return;
            }

            cache.ExecuteProjectReadQuery(folderPath, signature, "Scene3DSpatialRegions", (conn, tx, projectId) =>
            {
                ReadRegionSummaries(conn, tx, projectId, sceneKey, results, includeOutliers);
            });
        }

        public static void ReadRegionSummaries(
            SqliteConnection conn,
            SqliteTransaction? tx,
            long projectId,
            string sceneKey,
            List<SpatialRegionSummary> results,
            bool includeOutliers = true)
        {
            ArgumentNullException.ThrowIfNull(conn);
            ArgumentNullException.ThrowIfNull(results);

            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = includeOutliers
                ? @"
                    SELECT RegionX, RegionZ, IsOutlier, MinX, MinY, MinZ, MaxX, MaxY, MaxZ,
                           ItemCount, EstimatedBytes, LodMask, HasColliders
                    FROM Scene3DSpatialRegions
                    WHERE ProjectId = @projectId AND SceneKey = @sceneKey;"
                : @"
                    SELECT RegionX, RegionZ, IsOutlier, MinX, MinY, MinZ, MaxX, MaxY, MaxZ,
                           ItemCount, EstimatedBytes, LodMask, HasColliders
                    FROM Scene3DSpatialRegions
                    WHERE ProjectId = @projectId AND SceneKey = @sceneKey AND IsOutlier = 0;";
            cmd.Parameters.AddWithValue("@projectId", projectId);
            cmd.Parameters.AddWithValue("@sceneKey", sceneKey);

            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                results.Add(ReadSummaryRow(reader));
            }
        }

        public static void QueryRegionsIntersectingBox(
            SQLiteProjectIndexCache cache,
            string folderPath,
            string signature,
            string sceneKey,
            Vector3 min,
            Vector3 max,
            List<SpatialRegionSummary> results,
            bool includeOutliers = true)
        {
            ArgumentNullException.ThrowIfNull(cache);
            ArgumentNullException.ThrowIfNull(results);
            if (string.IsNullOrWhiteSpace(folderPath)
                || string.IsNullOrWhiteSpace(signature)
                || string.IsNullOrWhiteSpace(sceneKey)
                || !IsStandardFiniteAabb(min, max))
            {
                return;
            }

            cache.ExecuteProjectReadQuery(folderPath, signature, "Scene3DSpatialRegions", (conn, tx, projectId) =>
            {
                QueryRegionsIntersectingBox(conn, tx, projectId, sceneKey, min, max, results, includeOutliers);
            });
        }

        public static void QueryRegionsIntersectingBox(
            SqliteConnection conn,
            SqliteTransaction? tx,
            long projectId,
            string sceneKey,
            Vector3 min,
            Vector3 max,
            List<SpatialRegionSummary> results,
            bool includeOutliers = true)
        {
            ArgumentNullException.ThrowIfNull(conn);
            ArgumentNullException.ThrowIfNull(results);
            if (!IsStandardFiniteAabb(min, max))
            {
                return;
            }

            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = includeOutliers
                ? @"
                    SELECT RegionX, RegionZ, IsOutlier, MinX, MinY, MinZ, MaxX, MaxY, MaxZ,
                           ItemCount, EstimatedBytes, LodMask, HasColliders
                    FROM Scene3DSpatialRegions
                    WHERE ProjectId = @projectId
                      AND SceneKey = @sceneKey
                      AND ((MaxX >= @minX AND MinX <= @maxX
                            AND MaxZ >= @minZ AND MinZ <= @maxZ
                            AND MaxY >= @minY AND MinY <= @maxY)
                           OR (IsOutlier <> 0 AND MinX > MaxX));"
                : @"
                    SELECT RegionX, RegionZ, IsOutlier, MinX, MinY, MinZ, MaxX, MaxY, MaxZ,
                           ItemCount, EstimatedBytes, LodMask, HasColliders
                    FROM Scene3DSpatialRegions
                    WHERE ProjectId = @projectId
                      AND SceneKey = @sceneKey
                      AND IsOutlier = 0
                      AND MaxX >= @minX AND MinX <= @maxX
                      AND MaxZ >= @minZ AND MinZ <= @maxZ
                      AND MaxY >= @minY AND MinY <= @maxY;";

            cmd.Parameters.AddWithValue("@projectId", projectId);
            cmd.Parameters.AddWithValue("@sceneKey", sceneKey);
            cmd.Parameters.AddWithValue("@minX", (double)min.X);
            cmd.Parameters.AddWithValue("@maxX", (double)max.X);
            cmd.Parameters.AddWithValue("@minZ", (double)min.Z);
            cmd.Parameters.AddWithValue("@maxZ", (double)max.Z);
            cmd.Parameters.AddWithValue("@minY", (double)min.Y);
            cmd.Parameters.AddWithValue("@maxY", (double)max.Y);

            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                results.Add(ReadSummaryRow(reader));
            }
        }

        public static void QueryRegionsInSweptEnvelope(
            SQLiteProjectIndexCache cache,
            string folderPath,
            string signature,
            string sceneKey,
            Vector3 origin,
            Vector3 velocity,
            float lookAheadSeconds,
            float baseRadius,
            float verticalPad,
            List<SpatialRegionSummary> results,
            bool includeOutliers = true)
        {
            ArgumentNullException.ThrowIfNull(cache);
            ArgumentNullException.ThrowIfNull(results);
            if (string.IsNullOrWhiteSpace(folderPath)
                || string.IsNullOrWhiteSpace(signature)
                || string.IsNullOrWhiteSpace(sceneKey)
                || !TryComputeSweptBounds(origin, velocity, lookAheadSeconds, baseRadius, verticalPad, out _, out _, out _, out _))
            {
                return;
            }

            cache.ExecuteProjectReadQuery(folderPath, signature, "Scene3DSpatialRegions", (conn, tx, projectId) =>
            {
                QueryRegionsInSweptEnvelope(conn, tx, projectId, sceneKey, origin, velocity, lookAheadSeconds, baseRadius, verticalPad, results, includeOutliers);
            });
        }

        public static void QueryRegionsInSweptEnvelope(
            SqliteConnection conn,
            SqliteTransaction? tx,
            long projectId,
            string sceneKey,
            Vector3 origin,
            Vector3 velocity,
            float lookAheadSeconds,
            float baseRadius,
            float verticalPad,
            List<SpatialRegionSummary> results,
            bool includeOutliers = true)
        {
            ArgumentNullException.ThrowIfNull(conn);
            ArgumentNullException.ThrowIfNull(results);
            if (!TryComputeSweptBounds(origin, velocity, lookAheadSeconds, baseRadius, verticalPad, out var endPos, out var min, out var max, out float radiusSq))
            {
                return;
            }

            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = includeOutliers
                ? @"
                    SELECT RegionX, RegionZ, IsOutlier, MinX, MinY, MinZ, MaxX, MaxY, MaxZ,
                           ItemCount, EstimatedBytes, LodMask, HasColliders
                    FROM Scene3DSpatialRegions
                    WHERE ProjectId = @projectId
                      AND SceneKey = @sceneKey
                      AND ((MaxX >= @minX AND MinX <= @maxX
                            AND MaxZ >= @minZ AND MinZ <= @maxZ
                            AND MaxY >= @minY AND MinY <= @maxY)
                           OR (IsOutlier <> 0 AND MinX > MaxX));"
                : @"
                    SELECT RegionX, RegionZ, IsOutlier, MinX, MinY, MinZ, MaxX, MaxY, MaxZ,
                           ItemCount, EstimatedBytes, LodMask, HasColliders
                    FROM Scene3DSpatialRegions
                    WHERE ProjectId = @projectId
                      AND SceneKey = @sceneKey
                      AND IsOutlier = 0
                      AND MaxX >= @minX AND MinX <= @maxX
                      AND MaxZ >= @minZ AND MinZ <= @maxZ
                      AND MaxY >= @minY AND MinY <= @maxY;";

            cmd.Parameters.AddWithValue("@projectId", projectId);
            cmd.Parameters.AddWithValue("@sceneKey", sceneKey);
            cmd.Parameters.AddWithValue("@minX", (double)min.X);
            cmd.Parameters.AddWithValue("@maxX", (double)max.X);
            cmd.Parameters.AddWithValue("@minZ", (double)min.Z);
            cmd.Parameters.AddWithValue("@maxZ", (double)max.Z);
            cmd.Parameters.AddWithValue("@minY", (double)min.Y);
            cmd.Parameters.AddWithValue("@maxY", (double)max.Y);

            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                var summary = ReadSummaryRow(reader);
                bool isUnboundedOutlier = summary.IsOutlier && summary.Min.X > summary.Max.X;
                if (isUnboundedOutlier
                    || Segment2DIntersectsRect2DExpanded(origin.X, origin.Z, endPos.X, endPos.Z, summary.Min.X, summary.Min.Z, summary.Max.X, summary.Max.Z, radiusSq))
                {
                    results.Add(summary);
                }
            }
        }

        public static int ReadRegionItems(
            SQLiteProjectIndexCache cache,
            string folderPath,
            string signature,
            string sceneKey,
            IEnumerable<(int RegionX, int RegionZ)> regionKeys,
            List<SpatialBoundItemRecord> results,
            bool includeOutliers = true)
        {
            ArgumentNullException.ThrowIfNull(cache);
            ArgumentNullException.ThrowIfNull(results);
            int count = 0;
            StreamRegionItems(cache, folderPath, signature, sceneKey, regionKeys, rec =>
            {
                results.Add(rec);
                count++;
            }, includeOutliers);
            return count;
        }

        public static int StreamRegionItems(
            SQLiteProjectIndexCache cache,
            string folderPath,
            string signature,
            string sceneKey,
            IEnumerable<(int RegionX, int RegionZ)> regionKeys,
            Action<SpatialBoundItemRecord> onItem,
            bool includeOutliers = true)
        {
            ArgumentNullException.ThrowIfNull(cache);
            ArgumentNullException.ThrowIfNull(regionKeys);
            ArgumentNullException.ThrowIfNull(onItem);
            if (string.IsNullOrWhiteSpace(folderPath)
                || string.IsNullOrWhiteSpace(signature)
                || string.IsNullOrWhiteSpace(sceneKey))
            {
                return 0;
            }

            int total = 0;
            cache.ExecuteProjectReadQuery(folderPath, signature, "Scene3DSpatialBounds", (conn, tx, projectId) =>
            {
                total = StreamRegionItems(conn, tx, projectId, sceneKey, regionKeys, onItem, includeOutliers);
            });
            return total;
        }

        public static int ReadRegionItems(
            SqliteConnection conn,
            SqliteTransaction? tx,
            long projectId,
            string sceneKey,
            IEnumerable<(int RegionX, int RegionZ)> regionKeys,
            List<SpatialBoundItemRecord> results,
            bool includeOutliers = true)
        {
            ArgumentNullException.ThrowIfNull(results);
            return StreamRegionItems(conn, tx, projectId, sceneKey, regionKeys, results.Add, includeOutliers);
        }

        public static int StreamRegionItems(
            SqliteConnection conn,
            SqliteTransaction? tx,
            long projectId,
            string sceneKey,
            IEnumerable<(int RegionX, int RegionZ)> regionKeys,
            Action<SpatialBoundItemRecord> onItem,
            bool includeOutliers = true)
        {
            ArgumentNullException.ThrowIfNull(conn);
            ArgumentNullException.ThrowIfNull(regionKeys);
            ArgumentNullException.ThrowIfNull(onItem);

            int readCount = 0;
            using (var regionCmd = conn.CreateCommand())
            {
                regionCmd.Transaction = tx;
                regionCmd.CommandText = @"
                    SELECT RegionX, RegionZ, IsOutlier, ItemIndex, GameObjectPathId, MeshKey, MaterialKey,
                           MinX, MinY, MinZ, MaxX, MaxY, MaxZ, LodMask, Flags
                    FROM Scene3DSpatialBounds
                    WHERE ProjectId = @projectId
                      AND SceneKey = @sceneKey
                      AND RegionX = @regionX
                      AND RegionZ = @regionZ
                      AND IsOutlier = 0;";

                var pProjectId = regionCmd.Parameters.Add("@projectId", SqliteType.Integer);
                var pSceneKey = regionCmd.Parameters.Add("@sceneKey", SqliteType.Text);
                var pRegionX = regionCmd.Parameters.Add("@regionX", SqliteType.Integer);
                var pRegionZ = regionCmd.Parameters.Add("@regionZ", SqliteType.Integer);
                pProjectId.Value = projectId;
                pSceneKey.Value = sceneKey;
                regionCmd.Prepare();

                var visited = new HashSet<(int, int)>();
                foreach (var key in regionKeys)
                {
                    if (!visited.Add(key))
                    {
                        continue;
                    }

                    pRegionX.Value = key.RegionX;
                    pRegionZ.Value = key.RegionZ;
                    using var reader = regionCmd.ExecuteReader();
                    while (reader.Read())
                    {
                        onItem(ReadItemRow(reader));
                        readCount++;
                    }
                }
            }

            if (includeOutliers)
            {
                using var outlierCmd = conn.CreateCommand();
                outlierCmd.Transaction = tx;
                outlierCmd.CommandText = @"
                    SELECT RegionX, RegionZ, IsOutlier, ItemIndex, GameObjectPathId, MeshKey, MaterialKey,
                           MinX, MinY, MinZ, MaxX, MaxY, MaxZ, LodMask, Flags
                    FROM Scene3DSpatialBounds
                    WHERE ProjectId = @projectId
                      AND SceneKey = @sceneKey
                      AND IsOutlier <> 0;";
                outlierCmd.Parameters.AddWithValue("@projectId", projectId);
                outlierCmd.Parameters.AddWithValue("@sceneKey", sceneKey);
                using var reader = outlierCmd.ExecuteReader();
                while (reader.Read())
                {
                    onItem(ReadItemRow(reader));
                    readCount++;
                }
            }

            return readCount;
        }

        private struct RegionAccumulator
        {
            public float MinX;
            public float MinY;
            public float MinZ;
            public float MaxX;
            public float MaxY;
            public float MaxZ;
            public int ItemCount;
            public long EstimatedBytes;
            public uint LodMask;
            public bool HasColliders;
            public bool HasFiniteBounds;
            public bool HasNonStandard;

            public static RegionAccumulator CreateEmpty() => new()
            {
                MinX = float.PositiveInfinity,
                MinY = float.PositiveInfinity,
                MinZ = float.PositiveInfinity,
                MaxX = float.NegativeInfinity,
                MaxY = float.NegativeInfinity,
                MaxZ = float.NegativeInfinity
            };

            public void Accumulate(SpatialBoundItemRecord rec, bool isStandard, Func<SpatialBoundItemRecord, long>? itemByteEstimator)
            {
                if (isStandard)
                {
                    if (rec.Min.X < MinX) MinX = rec.Min.X;
                    if (rec.Min.Y < MinY) MinY = rec.Min.Y;
                    if (rec.Min.Z < MinZ) MinZ = rec.Min.Z;
                    if (rec.Max.X > MaxX) MaxX = rec.Max.X;
                    if (rec.Max.Y > MaxY) MaxY = rec.Max.Y;
                    if (rec.Max.Z > MaxZ) MaxZ = rec.Max.Z;
                    HasFiniteBounds = true;
                }
                else
                {
                    HasNonStandard = true;
                }

                long estBytes = itemByteEstimator != null ? Math.Max(0L, itemByteEstimator(rec)) : DefaultEstimatedBytesPerItem;
                ItemCount++;
                EstimatedBytes += estBytes;
                LodMask |= rec.LodMask;
                if ((rec.Flags & FlagIsCollider) != 0u)
                {
                    HasColliders = true;
                }
            }
        }

        private static SpatialRegionSummary ReadSummaryRow(SqliteDataReader reader)
        {
            return new SpatialRegionSummary(
                RegionX: reader.GetInt32(0),
                RegionZ: reader.GetInt32(1),
                IsOutlier: reader.GetInt32(2) != 0,
                Min: new Vector3((float)reader.GetDouble(3), (float)reader.GetDouble(4), (float)reader.GetDouble(5)),
                Max: new Vector3((float)reader.GetDouble(6), (float)reader.GetDouble(7), (float)reader.GetDouble(8)),
                ItemCount: reader.GetInt32(9),
                EstimatedBytes: reader.GetInt64(10),
                LodMask: unchecked((uint)reader.GetInt64(11)),
                HasColliders: reader.GetInt32(12) != 0);
        }

        private static SpatialBoundItemRecord ReadItemRow(SqliteDataReader reader)
        {
            return new SpatialBoundItemRecord(
                RegionX: reader.GetInt32(0),
                RegionZ: reader.GetInt32(1),
                IsOutlier: reader.GetInt32(2) != 0,
                ItemIndex: reader.GetInt32(3),
                GameObjectPathId: reader.GetInt64(4),
                MeshKey: reader.GetInt32(5),
                MaterialKey: reader.GetInt32(6),
                Min: new Vector3((float)reader.GetDouble(7), (float)reader.GetDouble(8), (float)reader.GetDouble(9)),
                Max: new Vector3((float)reader.GetDouble(10), (float)reader.GetDouble(11), (float)reader.GetDouble(12)),
                LodMask: unchecked((uint)reader.GetInt64(13)),
                Flags: unchecked((uint)reader.GetInt64(14)));
        }

        private static double SanitizeReal(float v) => float.IsFinite(v) ? v : 0.0;

        private static bool IsStandardFiniteAabb(Vector3 min, Vector3 max)
        {
            return float.IsFinite(min.X) && float.IsFinite(min.Y) && float.IsFinite(min.Z)
                && float.IsFinite(max.X) && float.IsFinite(max.Y) && float.IsFinite(max.Z)
                && min.X <= max.X && min.Y <= max.Y && min.Z <= max.Z;
        }

        private static bool TryComputeSweptBounds(
            Vector3 origin,
            Vector3 velocity,
            float lookAheadSeconds,
            float baseRadius,
            float verticalPad,
            out Vector3 endPos,
            out Vector3 min,
            out Vector3 max,
            out float radiusSq)
        {
            if (!float.IsFinite(origin.X) || !float.IsFinite(origin.Y) || !float.IsFinite(origin.Z)
                || !float.IsFinite(baseRadius) || baseRadius < 0f
                || !float.IsFinite(verticalPad) || verticalPad < 0f)
            {
                endPos = default;
                min = default;
                max = default;
                radiusSq = 0f;
                return false;
            }

            float dt = float.IsFinite(lookAheadSeconds) && lookAheadSeconds > 0f ? lookAheadSeconds : 0f;
            endPos = origin;
            if (dt > 0f && float.IsFinite(velocity.X) && float.IsFinite(velocity.Y) && float.IsFinite(velocity.Z))
            {
                Vector3 candidate = origin + velocity * dt;
                if (float.IsFinite(candidate.X) && float.IsFinite(candidate.Y) && float.IsFinite(candidate.Z))
                {
                    endPos = candidate;
                }
            }

            min = new Vector3(
                MathF.Min(origin.X, endPos.X) - baseRadius,
                MathF.Min(origin.Y, endPos.Y) - verticalPad,
                MathF.Min(origin.Z, endPos.Z) - baseRadius);
            max = new Vector3(
                MathF.Max(origin.X, endPos.X) + baseRadius,
                MathF.Max(origin.Y, endPos.Y) + verticalPad,
                MathF.Max(origin.Z, endPos.Z) + baseRadius);
            radiusSq = baseRadius * baseRadius;
            return IsStandardFiniteAabb(min, max);
        }

        private static bool Segment2DIntersectsRect2DExpanded(
            float ax, float az,
            float bx, float bz,
            float rMinX, float rMinZ,
            float rMaxX, float rMaxZ,
            float radiusSq)
        {
            if (float.IsNaN(rMinX) || float.IsNaN(rMinZ) || float.IsNaN(rMaxX) || float.IsNaN(rMaxZ)
                || rMinX > rMaxX || rMinZ > rMaxZ)
            {
                return false;
            }

            if (Segment2DIntersectsRect2D(ax, az, bx, bz, rMinX, rMinZ, rMaxX, rMaxZ))
            {
                return true;
            }

            double rSqD = radiusSq;
            if (PointToRect2DDistanceSq(ax, az, rMinX, rMinZ, rMaxX, rMaxZ) <= rSqD
                || PointToRect2DDistanceSq(bx, bz, rMinX, rMinZ, rMaxX, rMaxZ) <= rSqD)
            {
                return true;
            }

            double dx = (double)bx - ax;
            double dz = (double)bz - az;
            double lenSq = dx * dx + dz * dz;
            if (lenSq <= 1e-18 || !double.IsFinite(lenSq))
            {
                return false;
            }

            return PointToSegment2DDistanceSq(rMinX, rMinZ, ax, az, dx, dz, lenSq) <= rSqD
                || PointToSegment2DDistanceSq(rMaxX, rMinZ, ax, az, dx, dz, lenSq) <= rSqD
                || PointToSegment2DDistanceSq(rMinX, rMaxZ, ax, az, dx, dz, lenSq) <= rSqD
                || PointToSegment2DDistanceSq(rMaxX, rMaxZ, ax, az, dx, dz, lenSq) <= rSqD;
        }

        private static bool Segment2DIntersectsRect2D(
            float ax, float az,
            float bx, float bz,
            float rMinX, float rMinZ,
            float rMaxX, float rMaxZ)
        {
            if (float.IsNaN(rMinX) || float.IsNaN(rMinZ) || float.IsNaN(rMaxX) || float.IsNaN(rMaxZ)
                || rMinX > rMaxX || rMinZ > rMaxZ)
            {
                return false;
            }

            double tMin = 0.0;
            double tMax = 1.0;
            double dx = (double)bx - ax;
            if (Math.Abs(dx) <= 1e-12)
            {
                if (ax < rMinX || ax > rMaxX) return false;
            }
            else
            {
                double invDx = 1.0 / dx;
                double t1 = ((double)rMinX - ax) * invDx;
                double t2 = ((double)rMaxX - ax) * invDx;
                if (t1 > t2) (t1, t2) = (t2, t1);
                if (t1 > tMin) tMin = t1;
                if (t2 < tMax) tMax = t2;
                if (tMin > tMax) return false;
            }

            double dz = (double)bz - az;
            if (Math.Abs(dz) <= 1e-12)
            {
                return az >= rMinZ && az <= rMaxZ;
            }

            double invDz = 1.0 / dz;
            double tz1 = ((double)rMinZ - az) * invDz;
            double tz2 = ((double)rMaxZ - az) * invDz;
            if (tz1 > tz2) (tz1, tz2) = (tz2, tz1);
            if (tz1 > tMin) tMin = tz1;
            if (tz2 < tMax) tMax = tz2;
            return tMin <= tMax;
        }

        private static double PointToRect2DDistanceSq(double px, double pz, double rMinX, double rMinZ, double rMaxX, double rMaxZ)
        {
            double dx = px < rMinX ? rMinX - px : (px > rMaxX ? px - rMaxX : 0.0);
            double dz = pz < rMinZ ? rMinZ - pz : (pz > rMaxZ ? pz - rMaxZ : 0.0);
            return dx * dx + dz * dz;
        }

        private static double PointToSegment2DDistanceSq(double px, double pz, double ax, double az, double dx, double dz, double lenSq)
        {
            double t = Math.Clamp(((px - ax) * dx + (pz - az) * dz) / lenSq, 0.0, 1.0);
            double cx = ax + dx * t;
            double cz = az + dz * t;
            double ex = px - cx;
            double ez = pz - cz;
            return ex * ex + ez * ez;
        }
    }
}

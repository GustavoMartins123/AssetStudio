#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text;
using AssetStudio;
using K4os.Compression.LZ4;
using Microsoft.Data.Sqlite;

namespace AssetStudio.Indexing
{
    public sealed class CachedSceneHierarchyData
    {
        public string SceneKey { get; init; } = string.Empty;
        public string SerializedFileName { get; init; } = string.Empty;
        public int TotalGameObjects { get; init; }
        public int RendererCount { get; init; }
        public int CompanionAttachmentCount { get; init; }
        public IReadOnlyList<GameObjectNode> RootChildren { get; init; } = Array.Empty<GameObjectNode>();
    }

    public sealed class CachedScene3DUniqueMeshEntry
    {
        public TerrainPatch? TerrainPatch { get; init; }
        public Scene3DMeshGeometryPayload? PreparedGeometry { get; init; }
        public int MeshIndex { get; init; }
        public bool IsColliderGeometry { get; init; }
        public string Name { get; init; } = string.Empty;
        public string MeshSourceFileName { get; init; } = string.Empty;
        public string? MeshOriginalPath { get; init; }
        public long MeshPathId { get; init; }
        public int FirstSubMesh { get; init; }
        public int SubMeshCount { get; init; }
        public System.Numerics.Vector3 LocalMin { get; init; }
        public System.Numerics.Vector3 LocalMax { get; init; }
        public ColliderMeshGeometry? ColliderGeometry { get; init; }
    }

    public sealed class CachedScene3DTextureEntry
    {
        public int TerrainMeshIndex { get; init; } = -1;
        public int TextureIndex { get; init; }
        public string AssetUniqueId { get; init; } = string.Empty;
        public bool PreserveAlpha { get; init; }
        public bool IsNormalMap { get; init; }
    }

    public sealed class CachedScene3DInstanceEntry
    {
        public int MeshIndex { get; init; }
        public int TextureIndex { get; init; } = -1;
        public int NormalTextureIndex { get; init; } = -1;
        public float NormalScale { get; init; } = 1f;
        public int MaskTextureIndex { get; init; } = -1;
        public int MaskPackingKind { get; init; }
        public HdrpLitMaterial? HdrpLit { get; init; }
        public int EmissionTextureIndex { get; init; } = -1;
        public string Name { get; init; } = string.Empty;
        public string HierarchyPath { get; init; } = string.Empty;
        public int Layer { get; init; }
        public bool IsActive { get; init; }
        public bool IsCollider { get; init; }
        public bool IsTrigger { get; init; }
        public bool PreserveAlpha { get; init; }
        public float Metallic { get; init; }
        public float Roughness { get; init; } = 0.65f;
        public float AlphaCutoff { get; init; } = 0.5f;
        public int AlphaMode { get; init; }
        public bool IsUnlit { get; init; }
        public bool IsDoubleSided { get; init; }
        public bool IsToon { get; init; }
        public Scene3DShadingMode ShadingMode { get; init; } = Scene3DShadingMode.PbrApproximation;
        public System.Numerics.Vector3 EmissionColor { get; init; }
        public float EmissiveExposureWeight { get; init; } = 1f;
        public string MaterialName { get; init; } = string.Empty;
        public string ShaderName { get; init; } = string.Empty;
        public string MaterialSourceFileName { get; init; } = string.Empty;
        public string MaterialAssetId { get; init; } = string.Empty;
        public long MaterialPathId { get; init; }
        public ColliderKind? ColliderKind { get; init; }
        public System.Numerics.Matrix4x4 WorldMatrix { get; init; }
        public System.Numerics.Vector3 WorldMin { get; init; }
        public System.Numerics.Vector3 WorldMax { get; init; }
        public System.Numerics.Vector4 Tint { get; init; }
        public System.Numerics.Vector4 UvScaleOffset { get; init; } = new(1f, 1f, 0f, 0f);
        public byte CastShadows { get; init; } = Renderer.ShadowCastingModeOn;
        public byte ReceiveShadows { get; init; } = 1;
        public bool StaticShadowCaster { get; init; }
        public bool HasProbeAnchor { get; init; }
        public System.Numerics.Vector3 ProbeAnchorWorldPos { get; init; }
        public Scene3DAssetRef LightProbeVolumeOverride { get; init; } = Scene3DAssetRef.Empty;
        public int LightmapIndex { get; init; } = -1;
        public System.Numerics.Vector4 LightmapScaleOffset { get; init; } = new(1f, 1f, 0f, 0f);
        public int DynamicLightmapIndex { get; init; } = -1;
        public System.Numerics.Vector4 DynamicLightmapScaleOffset { get; init; } = new(1f, 1f, 0f, 0f);
        public byte ReflectionProbeUsage { get; init; } = 1;
        public byte LightProbeUsage { get; init; } = 1;
        public uint RenderingLayerMask { get; init; } = 1;
        public bool IsVertexColorMaterial { get; init; }
        public int LodGroupIndex { get; init; } = -1;
        public uint LodMask { get; init; }
        public long GameObjectPathId { get; init; }
        public string SourceFileName { get; init; } = string.Empty;
    }

    public sealed class CachedScene3DLayoutData
    {
        public string SceneKey { get; init; } = string.Empty;
        public string SceneTitle { get; init; } = string.Empty;
        public System.Numerics.Vector3 BoundsMin { get; init; }
        public System.Numerics.Vector3 BoundsMax { get; init; }
        public System.Numerics.Vector3 FocusBoundsMin { get; init; }
        public System.Numerics.Vector3 FocusBoundsMax { get; init; }
        public int SkippedLodRendererCount { get; init; }
        public int SkippedAuxiliaryRendererCount { get; init; }
        public int UnassignedMeshRendererCount { get; init; }
        public IReadOnlyList<CachedScene3DUniqueMeshEntry> UniqueMeshes { get; init; } = Array.Empty<CachedScene3DUniqueMeshEntry>();
        public IReadOnlyList<CachedScene3DTextureEntry> UniqueTextures { get; init; } = Array.Empty<CachedScene3DTextureEntry>();
        public IReadOnlyList<CachedScene3DInstanceEntry> Items { get; init; } = Array.Empty<CachedScene3DInstanceEntry>();
        public IReadOnlyList<Scene3DLightInfo> SceneLights { get; init; } = Array.Empty<Scene3DLightInfo>();
        public Scene3DEnvironmentInfo? Environment { get; init; }
        public IReadOnlyList<Scene3DLightmapEntry> Lightmaps { get; init; } = Array.Empty<Scene3DLightmapEntry>();
        public IReadOnlyList<Scene3DReflectionProbeInfo> ReflectionProbes { get; init; } = Array.Empty<Scene3DReflectionProbeInfo>();
        public IReadOnlyList<Scene3DLodGroupInfo> LodGroups { get; init; } = Array.Empty<Scene3DLodGroupInfo>();
    }

    public partial class SQLiteProjectIndexCache
    {
        internal const int SceneHierarchyCacheFormatVersion = 3;
        internal const int Scene3DLayoutCacheFormatVersion = 43;
        private const int LegacySceneHierarchyCacheFormatVersion = 2;
        private const int SceneHierarchyMagic = 0x31434853; // "SHC1"
        private const int Scene3DLayoutMagic = 0x35443353; // "S3D5"

        private const byte HierarchyNodeFlagInactive = 1 << 0;
        private const byte HierarchyNodeFlagHasRenderer = 1 << 1;
        private const byte HierarchyNodeFlagCustomSubtitle = 1 << 2;

        private const byte Scene3DItemFlagActive = 1 << 0;
        private const byte Scene3DItemFlagCollider = 1 << 1;
        private const byte Scene3DItemFlagTrigger = 1 << 2;
        private const byte Scene3DItemFlagHasColliderKind = 1 << 3;
        private const byte Scene3DItemFlagPreserveAlpha = 1 << 4;
        private const byte Scene3DItemFlagIsUnlit = 1 << 5;
        private const byte Scene3DItemFlagIsDoubleSided = 1 << 6;
        private const byte Scene3DItemFlagIsToon = 1 << 7;

        public static string BuildSceneCacheKey(LazySceneDescriptor descriptor)
        {
            ArgumentNullException.ThrowIfNull(descriptor);
            string baseKey;
            if (!string.IsNullOrWhiteSpace(descriptor.ScenePath))
            {
                baseKey = $"path:{descriptor.ScenePath.Trim().Replace('\\', '/')}";
            }
            else if (!string.IsNullOrWhiteSpace(descriptor.SerializedFileName))
            {
                baseKey = $"file:{descriptor.SerializedFileName.Trim()}";
            }
            else
            {
                baseKey = $"name:{descriptor.Name.Trim()}";
            }

            if (!string.IsNullOrWhiteSpace(descriptor.OriginalPath))
            {
                string normPath = descriptor.OriginalPath.Trim().Replace('\\', '/').ToLowerInvariant();
                ulong hash = 14695981039346656037UL;
                for (int i = 0; i < normPath.Length; i++)
                {
                    hash ^= normPath[i];
                    hash *= 1099511628211UL;
                }
                return $"{baseKey}|orig:{hash:x16}";
            }

            return baseKey;
        }

        public bool SaveCachedSceneHierarchy(
            string folderPath,
            string signature,
            string sceneKey,
            string serializedFileName,
            IReadOnlyList<GameObjectNode> rootChildren,
            int totalGameObjects,
            int rendererCount,
            int companionAttachmentCount)
        {
            if (string.IsNullOrWhiteSpace(folderPath)
                || string.IsNullOrWhiteSpace(signature)
                || string.IsNullOrWhiteSpace(sceneKey)
                || rootChildren == null
                || rootChildren.Count == 0)
            {
                return false;
            }

            EnsureInitialized(folderPath);
            var dbPath = GetDbPath(folderPath);

            byte[] compressedBlob;
            int uncompressedBytes;
            try
            {
                compressedBlob = SerializeSceneHierarchyBlob(
                    rootChildren,
                    totalGameObjects,
                    rendererCount,
                    companionAttachmentCount,
                    out uncompressedBytes);
            }
            catch (Exception ex)
            {
                Logger.Warning($"Failed to serialize SceneHierarchyCache blob for '{sceneKey}': {ex.Message}");
                return false;
            }

            try
            {
                using (AcquireDbWriteLock(dbPath))
                {
                    using var writeLease = RentWriteConnection(dbPath);
                    var conn = writeLease.Connection;
                    try
                    {
                        var projectId = FindProjectId(conn, null, folderPath, signature, _caseSensitivePaths);
                        if (projectId == null)
                        {
                            return false;
                        }

                        using var cmd = conn.CreateCommand();
                        cmd.CommandText = @"
                            INSERT OR REPLACE INTO SceneHierarchyCache (
                                ProjectId, SceneKey, SerializedFileName, TotalGameObjects, RendererCount,
                                CompanionAttachmentCount, FormatVersion, UncompressedBytes, PayloadBlob, UpdatedUtc)
                            VALUES (
                                @projectId, @sceneKey, @sfName, @totalGo, @rendererCount,
                                @companionCount, @formatVersion, @uncompressedBytes, @payload, @updatedUtc);";
                        cmd.Parameters.AddWithValue("@projectId", projectId.Value);
                        cmd.Parameters.AddWithValue("@sceneKey", sceneKey);
                        cmd.Parameters.AddWithValue("@sfName", serializedFileName ?? string.Empty);
                        cmd.Parameters.AddWithValue("@totalGo", totalGameObjects);
                        cmd.Parameters.AddWithValue("@rendererCount", rendererCount);
                        cmd.Parameters.AddWithValue("@companionCount", companionAttachmentCount);
                        cmd.Parameters.AddWithValue("@formatVersion", SceneHierarchyCacheFormatVersion);
                        cmd.Parameters.AddWithValue("@uncompressedBytes", uncompressedBytes);
                        cmd.Parameters.Add("@payload", SqliteType.Blob).Value = compressedBlob;
                        cmd.Parameters.AddWithValue("@updatedUtc", DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture));
                        cmd.ExecuteNonQuery();
                        NotifyDatabaseMutated(dbPath);
                        AssetStudio.Caching.CacheCoordinatorRegistry.Default.RecordPersistedBytesDelta(
                            AssetStudio.Caching.CacheCategory.Scene3D,
                            folderPath,
                            compressedBlob.LongLength);
                        return true;
                    }
                    catch
                    {
                        writeLease.MarkUnhealthy();
                        throw;
                    }
                }
            }
            catch (Exception ex)
            {
                Logger.Warning($"Failed to save SceneHierarchyCache for '{sceneKey}': {ex.Message}");
                return false;
            }
        }

        public bool TryLoadCachedSceneHierarchy(
            string folderPath,
            string signature,
            string sceneKey,
            out CachedSceneHierarchyData? cached)
        {
            cached = null;
            if (string.IsNullOrWhiteSpace(folderPath)
                || string.IsNullOrWhiteSpace(signature)
                || string.IsNullOrWhiteSpace(sceneKey))
            {
                return false;
            }

            byte[]? payload = null;
            string sfName = string.Empty;
            int totalGo = 0;
            int rendererCount = 0;
            int companionCount = 0;
            int formatVersion = 0;

            ExecuteProjectReadQuery(folderPath, signature, "SceneHierarchyCache", (conn, tx, projectId) =>
            {
                using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = @"
                    SELECT SerializedFileName, TotalGameObjects, RendererCount, CompanionAttachmentCount, FormatVersion, PayloadBlob
                    FROM SceneHierarchyCache
                    WHERE ProjectId = @projectId
                      AND SceneKey = @sceneKey
                    LIMIT 1;";
                cmd.Parameters.AddWithValue("@projectId", projectId);
                cmd.Parameters.AddWithValue("@sceneKey", sceneKey);

                using var reader = cmd.ExecuteReader();
                if (!reader.Read())
                {
                    return;
                }

                sfName = reader.IsDBNull(0) ? string.Empty : reader.GetString(0);
                totalGo = reader.IsDBNull(1) ? 0 : reader.GetInt32(1);
                rendererCount = reader.IsDBNull(2) ? 0 : reader.GetInt32(2);
                companionCount = reader.IsDBNull(3) ? 0 : reader.GetInt32(3);
                formatVersion = reader.IsDBNull(4) ? 0 : reader.GetInt32(4);
                if (!reader.IsDBNull(5))
                {
                    payload = reader.GetFieldValue<byte[]>(5);
                }
            });

            if (payload == null || payload.Length == 0
                || (formatVersion != SceneHierarchyCacheFormatVersion && formatVersion != LegacySceneHierarchyCacheFormatVersion))
            {
                return false;
            }

            try
            {
                var deserialized = DeserializeSceneHierarchyBlob(payload, sceneKey, sfName);
                if (deserialized == null || deserialized.RootChildren.Count == 0)
                {
                    return false;
                }

                cached = new CachedSceneHierarchyData
                {
                    SceneKey = sceneKey,
                    SerializedFileName = sfName,
                    TotalGameObjects = totalGo > 0 ? totalGo : deserialized.TotalGameObjects,
                    RendererCount = rendererCount >= 0 ? rendererCount : deserialized.RendererCount,
                    CompanionAttachmentCount = companionCount >= 0 ? companionCount : deserialized.CompanionAttachmentCount,
                    RootChildren = deserialized.RootChildren
                };
                AssetStudio.Caching.CacheCoordinatorRegistry.Default.RecordHit(AssetStudio.Caching.CacheCategory.Scene3D, folderPath);
                return true;
            }
            catch (Exception ex)
            {
                Logger.Warning($"Corrupt SceneHierarchyCache entry for '{sceneKey}', rebuilding on demand: {ex.Message}");
                return false;
            }
        }

        public bool SaveCachedScene3DLayout(
            string folderPath,
            string signature,
            string sceneKey,
            Scene3DPreviewSnapshot snapshot)
        {
            if (string.IsNullOrWhiteSpace(folderPath)
                || string.IsNullOrWhiteSpace(signature)
                || string.IsNullOrWhiteSpace(sceneKey)
                || snapshot == null || snapshot.Environment?.OriginalShaderError != null)
            {
                return false;
            }

            EnsureInitialized(folderPath);
            var dbPath = GetDbPath(folderPath);

            byte[] compressedBlob;
            int uncompressedBytes;
            try
            {
                compressedBlob = SerializeScene3DLayoutBlob(snapshot, out uncompressedBytes);
            }
            catch (Exception ex)
            {
                Logger.Warning($"Failed to serialize Scene3DLayoutCache blob for '{sceneKey}': {ex.Message}");
                return false;
            }

            try
            {
                using (AcquireDbWriteLock(dbPath))
                {
                    using var writeLease = RentWriteConnection(dbPath);
                    var conn = writeLease.Connection;
                    try
                    {
                        var projectId = FindProjectId(conn, null, folderPath, signature, _caseSensitivePaths);
                        if (projectId == null)
                        {
                            return false;
                        }

                        using var tx = conn.BeginTransaction();
                        int pipeIdx = sceneKey.IndexOf('|');
                        string sceneKeyPrefix = pipeIdx >= 0 ? sceneKey[..pipeIdx] : sceneKey;
                        if (!string.IsNullOrEmpty(sceneKeyPrefix))
                        {
                            using var pruneCmd = conn.CreateCommand();
                            pruneCmd.Transaction = tx;
                            pruneCmd.CommandText = @"
                                DELETE FROM Scene3DLayoutCache
                                WHERE ProjectId = @projectId
                                  AND FormatVersion != @formatVersion
                                  AND (SceneKey = @basePrefix OR SceneKey LIKE @basePrefixLike ESCAPE '\');";
                            pruneCmd.Parameters.AddWithValue("@projectId", projectId.Value);
                            pruneCmd.Parameters.AddWithValue("@formatVersion", Scene3DLayoutCacheFormatVersion);
                            pruneCmd.Parameters.AddWithValue("@basePrefix", sceneKeyPrefix);
                            pruneCmd.Parameters.AddWithValue("@basePrefixLike", EscapeSqliteLikePattern(sceneKeyPrefix) + "|%");
                            pruneCmd.ExecuteNonQuery();
                        }

                        using var cmd = conn.CreateCommand();
                        cmd.Transaction = tx;
                        cmd.CommandText = @"
                            INSERT OR REPLACE INTO Scene3DLayoutCache (
                                ProjectId, SceneKey, RendererCount, ColliderCount, UniqueMeshCount,
                                FormatVersion, UncompressedBytes, PayloadBlob, UpdatedUtc)
                            VALUES (
                                @projectId, @sceneKey, @rendererCount, @colliderCount, @uniqueMeshCount,
                                @formatVersion, @uncompressedBytes, @payload, @updatedUtc);";
                        cmd.Parameters.AddWithValue("@projectId", projectId.Value);
                        cmd.Parameters.AddWithValue("@sceneKey", sceneKey);
                        cmd.Parameters.AddWithValue("@rendererCount", snapshot.RendererItemCount);
                        cmd.Parameters.AddWithValue("@colliderCount", snapshot.ColliderItemCount);
                        cmd.Parameters.AddWithValue("@uniqueMeshCount", snapshot.UniqueMeshCount);
                        cmd.Parameters.AddWithValue("@formatVersion", Scene3DLayoutCacheFormatVersion);
                        cmd.Parameters.AddWithValue("@uncompressedBytes", uncompressedBytes);
                        cmd.Parameters.Add("@payload", SqliteType.Blob).Value = compressedBlob;
                        cmd.Parameters.AddWithValue("@updatedUtc", DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture));
                        cmd.ExecuteNonQuery();
                        tx.Commit();
                        NotifyDatabaseMutated(dbPath);
                        AssetStudio.Caching.CacheCoordinatorRegistry.Default.RecordPersistedBytesDelta(
                            AssetStudio.Caching.CacheCategory.Scene3D,
                            folderPath,
                            compressedBlob.LongLength);
                        return true;
                    }
                    catch
                    {
                        writeLease.MarkUnhealthy();
                        throw;
                    }
                }
            }
            catch (Exception ex)
            {
                Logger.Warning($"Failed to save Scene3DLayoutCache for '{sceneKey}': {ex.Message}");
                return false;
            }
        }

        public bool TryLoadCachedScene3DLayout(
            string folderPath,
            string signature,
            string sceneKey,
            out CachedScene3DLayoutData? layout)
        {
            layout = null;
            if (string.IsNullOrWhiteSpace(folderPath)
                || string.IsNullOrWhiteSpace(signature)
                || string.IsNullOrWhiteSpace(sceneKey))
            {
                return false;
            }

            byte[]? payload = null;
            int formatVersion = 0;

            ExecuteProjectReadQuery(folderPath, signature, "Scene3DLayoutCache", (conn, tx, projectId) =>
            {
                using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = @"
                    SELECT FormatVersion, PayloadBlob
                    FROM Scene3DLayoutCache
                    WHERE ProjectId = @projectId
                      AND SceneKey = @sceneKey
                    LIMIT 1;";
                cmd.Parameters.AddWithValue("@projectId", projectId);
                cmd.Parameters.AddWithValue("@sceneKey", sceneKey);

                using var reader = cmd.ExecuteReader();
                if (!reader.Read())
                {
                    return;
                }

                formatVersion = reader.IsDBNull(0) ? 0 : reader.GetInt32(0);
                if (!reader.IsDBNull(1))
                {
                    payload = reader.GetFieldValue<byte[]>(1);
                }
            });

            if (payload == null || payload.Length == 0
                || formatVersion != Scene3DLayoutCacheFormatVersion)
            {
                AssetStudio.Caching.CacheCoordinatorRegistry.Default.RecordMiss(AssetStudio.Caching.CacheCategory.Scene3D, folderPath);
                return false;
            }

            try
            {
                layout = DeserializeScene3DLayoutBlob(payload, sceneKey);
                if (layout != null)
                {
                    AssetStudio.Caching.CacheCoordinatorRegistry.Default.RecordHit(AssetStudio.Caching.CacheCategory.Scene3D, folderPath);
                    return true;
                }

                AssetStudio.Caching.CacheCoordinatorRegistry.Default.RecordMiss(AssetStudio.Caching.CacheCategory.Scene3D, folderPath);
                return false;
            }
            catch (Exception ex)
            {
                Logger.Warning($"Corrupt Scene3DLayoutCache entry for '{sceneKey}', rebuilding on demand: {ex.Message}");
                return false;
            }
        }

        internal bool ExecuteProjectWriteTransaction(
            string folderPath,
            string signature,
            Action<SqliteConnection, SqliteTransaction, long> writeAction)
        {
            if (string.IsNullOrWhiteSpace(folderPath)
                || string.IsNullOrWhiteSpace(signature)
                || writeAction == null)
            {
                return false;
            }

            EnsureInitialized(folderPath);
            var dbPath = GetDbPath(folderPath);

            using (AcquireDbWriteLock(dbPath))
            {
                using var writeLease = RentWriteConnection(dbPath);
                var conn = writeLease.Connection;
                try
                {
                    var projectId = FindProjectId(conn, null, folderPath, signature, _caseSensitivePaths);
                    if (projectId == null)
                    {
                        return false;
                    }

                    using var tx = conn.BeginTransaction();
                    writeAction(conn, tx, projectId.Value);
                    tx.Commit();
                    NotifyDatabaseMutated(dbPath);
                    return true;
                }
                catch
                {
                    writeLease.MarkUnhealthy();
                    throw;
                }
            }
        }

        internal static byte[] SerializeSceneHierarchyBlob(
            IReadOnlyList<GameObjectNode> rootChildren,
            int totalGameObjects,
            int rendererCount,
            int companionAttachmentCount,
            out int uncompressedBytes)
        {
            // Flatten pre-order into a compact list (single pass, zero recursion)
            var flatNodes = new List<(GameObjectNode Node, int ParentIndex)>(Math.Max(16, totalGameObjects));
            var stack = new Stack<(GameObjectNode Node, int ParentIndex)>();
            for (int i = rootChildren.Count - 1; i >= 0; i--)
            {
                var r = rootChildren[i];
                if (r != null && !r.IsPlaceholder)
                {
                    stack.Push((r, -1));
                }
            }

            var fileNameToIndex = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var fileNames = new List<string>();

            int InternFileName(string? name)
            {
                if (string.IsNullOrEmpty(name))
                {
                    return -1;
                }

                if (fileNameToIndex.TryGetValue(name, out var existing))
                {
                    return existing;
                }

                var idx = fileNames.Count;
                fileNames.Add(name);
                fileNameToIndex[name] = idx;
                return idx;
            }

            while (stack.Count > 0)
            {
                var (node, parentIdx) = stack.Pop();
                int myIndex = flatNodes.Count;
                flatNodes.Add((node, parentIdx));

                var sfName = node.GameObject?.assetsFile?.fileName ?? node.CachedSerializedFileName;
                if (!string.IsNullOrEmpty(sfName))
                {
                    InternFileName(sfName);
                }

                var children = node.Children;
                for (int c = children.Count - 1; c >= 0; c--)
                {
                    var child = children[c];
                    if (child != null && !child.IsPlaceholder)
                    {
                        stack.Push((child, myIndex));
                    }
                }
            }

            long estimatedHierarchyBytes = (long)flatNodes.Count * 36L;
            int initialHierarchyCapacity = (int)Math.Clamp(estimatedHierarchyBytes, 256L, Array.MaxLength);
            using var ms = new MemoryStream(initialHierarchyCapacity);
            using (var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true))
            {
                bw.Write(SceneHierarchyMagic);
                bw.Write(SceneHierarchyCacheFormatVersion);
                bw.Write(flatNodes.Count);
                bw.Write(totalGameObjects);
                bw.Write(rendererCount);
                bw.Write(companionAttachmentCount);

                bw.Write(fileNames.Count);
                for (int i = 0; i < fileNames.Count; i++)
                {
                    bw.Write(fileNames[i]);
                }

                for (int i = 0; i < flatNodes.Count; i++)
                {
                    var (node, parentIdx) = flatNodes[i];
                    var go = node.GameObject;
                    long pathId = go != null ? go.m_PathID : node.CachedGameObjectPathId;
                    var sfName = go?.assetsFile?.fileName ?? node.CachedSerializedFileName;
                    int sfIdx = InternFileName(sfName);

                    bool isInactive = node.IsInactiveGameObject;
                    bool hasRenderer = go != null
                        ? (go.m_MeshRenderer != null || go.m_SkinnedMeshRenderer != null)
                        : node.HasCachedRenderer;

                    var subtitle = node.Subtitle;
                    bool hasCustomSubtitle = !string.IsNullOrEmpty(subtitle)
                        && !(isInactive && string.Equals(subtitle, "[Inactive]", StringComparison.Ordinal));

                    byte nodeFlags = 0;
                    if (isInactive) nodeFlags |= HierarchyNodeFlagInactive;
                    if (hasRenderer) nodeFlags |= HierarchyNodeFlagHasRenderer;
                    if (hasCustomSubtitle) nodeFlags |= HierarchyNodeFlagCustomSubtitle;

                    bw.Write(parentIdx);
                    bw.Write(pathId);
                    bw.Write(sfIdx);
                    bw.Write(nodeFlags);
                    bw.Write(node.Name ?? string.Empty);
                    if (hasCustomSubtitle)
                    {
                        bw.Write(subtitle);
                    }
                }
            }

            var raw = ms.ToArray();
            uncompressedBytes = raw.Length;
            return LZ4Pickler.Pickle(raw, LZ4Level.L00_FAST);
        }

        internal static CachedSceneHierarchyData? DeserializeSceneHierarchyBlob(
            byte[] compressedBlob,
            string sceneKey,
            string serializedFileName)
        {
            var raw = LZ4Pickler.Unpickle(compressedBlob);
            using var ms = new ReadOnlyMemoryStream(raw);
            using var br = new BinaryReader(ms, Encoding.UTF8, leaveOpen: false);

            int magic = br.ReadInt32();
            int version = br.ReadInt32();
            if (magic != SceneHierarchyMagic
                || (version != SceneHierarchyCacheFormatVersion && version != LegacySceneHierarchyCacheFormatVersion))
            {
                return null;
            }

            bool useIntStringIndices = version >= SceneHierarchyCacheFormatVersion;
            int minNodeBytes = useIntStringIndices ? 18 : 16;

            int nodeCount = br.ReadInt32();
            int totalGo = br.ReadInt32();
            int rendererCount = br.ReadInt32();
            int companionCount = br.ReadInt32();
            if (nodeCount < 0 || (long)nodeCount * minNodeBytes > br.BaseStream.Length - br.BaseStream.Position)
            {
                return null;
            }

            int fileNameCount = br.ReadInt32();
            if (fileNameCount < 0 || fileNameCount > br.BaseStream.Length - br.BaseStream.Position)
            {
                return null;
            }

            var fileNames = fileNameCount > 0 ? new string[fileNameCount] : Array.Empty<string>();
            for (int i = 0; i < fileNameCount; i++)
            {
                fileNames[i] = br.ReadString();
            }

            if ((long)nodeCount * minNodeBytes > br.BaseStream.Length - br.BaseStream.Position)
            {
                return null;
            }

            var nodes = new GameObjectNode[nodeCount];
            var roots = new List<GameObjectNode>();

            for (int i = 0; i < nodeCount; i++)
            {
                int parentIdx = br.ReadInt32();
                long pathId = br.ReadInt64();
                int sfIdx = ReadStringIndex(br, useIntStringIndices);
                byte nodeFlags = br.ReadByte();
                string name = br.ReadString();
                bool isInactive = (nodeFlags & HierarchyNodeFlagInactive) != 0;
                bool hasRenderer = (nodeFlags & HierarchyNodeFlagHasRenderer) != 0;
                bool hasCustomSubtitle = (nodeFlags & HierarchyNodeFlagCustomSubtitle) != 0;
                string subtitle = hasCustomSubtitle
                    ? br.ReadString()
                    : (isInactive ? "[Inactive]" : string.Empty);

                var node = new GameObjectNode
                {
                    Name = name,
                    Subtitle = subtitle,
                    CachedGameObjectPathId = pathId,
                    CachedSerializedFileName = (sfIdx >= 0 && sfIdx < fileNames.Length) ? fileNames[sfIdx] : null,
                    IsCachedInactive = isInactive,
                    HasCachedRenderer = hasRenderer
                };

                nodes[i] = node;
                if (parentIdx < 0)
                {
                    roots.Add(node);
                }
                else if (parentIdx < i)
                {
                    nodes[parentIdx].AddChild(node);
                }
            }

            return new CachedSceneHierarchyData
            {
                SceneKey = sceneKey,
                SerializedFileName = serializedFileName,
                TotalGameObjects = totalGo,
                RendererCount = rendererCount,
                CompanionAttachmentCount = companionCount,
                RootChildren = roots
            };
        }

        internal static byte[] SerializeScene3DLayoutBlob(Scene3DPreviewSnapshot snapshot, out int uncompressedBytes)
        {
            var fileNameToIndex = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var fileNames = new List<string>();
            var materialNameToIndex = new Dictionary<string, int>(StringComparer.Ordinal);
            var materialNames = new List<string>();
            var shaderNameToIndex = new Dictionary<string, int>(StringComparer.Ordinal);
            var shaderNames = new List<string>();
            var originIndices = new Dictionary<string, int>(StringComparer.Ordinal);
            var assetOriginList = new List<string>();
            void RegisterOrigin(string? value)
            {
                string key = value ?? string.Empty;
                if (originIndices.TryAdd(key, assetOriginList.Count))
                {
                    assetOriginList.Add(key);
                }
            }
            for (int i = 0; i < snapshot.Items.Count; i++)
            {
                RegisterOrigin(snapshot.Items[i].MaterialAssetId);
            }
            for (int i = 0; i < snapshot.UniqueMeshes.Count; i++)
            {
                RegisterOrigin(snapshot.UniqueMeshes[i].MeshOriginalPath);
            }
            if (snapshot.Environment?.HdrpDecalProjectors is { Count: > 0 } hdrpOriginDecals)
            {
                for (int i = 0; i < hdrpOriginDecals.Count; i++)
                {
                    RegisterOrigin(hdrpOriginDecals[i].MaterialOriginalPath);
                }
            }
            if (snapshot.Environment?.UrpDecalProjectors is { Count: > 0 } urpOriginDecals)
            {
                for (int i = 0; i < urpOriginDecals.Count; i++)
                {
                    RegisterOrigin(urpOriginDecals[i].MaterialOriginalPath);
                }
            }
            var assetOrigins = assetOriginList.ToArray();

            static int InternString(
                string? value,
                Dictionary<string, int> map,
                List<string> table)
            {
                if (string.IsNullOrEmpty(value))
                {
                    return -1;
                }

                if (map.TryGetValue(value, out var existing))
                {
                    return existing;
                }

                var idx = table.Count;
                table.Add(value);
                map[value] = idx;
                return idx;
            }

            int InternFileName(string? name) => InternString(name, fileNameToIndex, fileNames);
            int InternMaterialName(string? name) => InternString(name, materialNameToIndex, materialNames);
            int InternShaderName(string? name) => InternString(name, shaderNameToIndex, shaderNames);

            // Pre-populate string tables so we can write them once in the header
            for (int u = 0; u < snapshot.UniqueMeshes.Count; u++)
            {
                var um = snapshot.UniqueMeshes[u];
                var mfName = !string.IsNullOrEmpty(um.MeshSourceFileName)
                    ? um.MeshSourceFileName
                    : um.SourceMesh?.assetsFile?.fileName;
                InternFileName(mfName);
            }

            for (int i = 0; i < snapshot.Items.Count; i++)
            {
                var item = snapshot.Items[i];
                InternFileName(item.SourceFileName);
                InternFileName(item.MaterialSourceFileName);
                InternFileName(item.LightProbeVolumeOverride.SourceFileName);
                InternMaterialName(item.MaterialName);
                InternShaderName(item.ShaderName);
            }

            var preLights = snapshot.SceneLights ?? Array.Empty<Scene3DLightInfo>();
            for (int i = 0; i < preLights.Count; i++)
            {
                InternFileName(preLights[i].SourceFileName);
                InternFileName(preLights[i].CookieRef.SourceFileName);
                if (preLights[i].Hdrp is { CookieTextureRef: { IsValid: true } preCookieRef })
                {
                    InternFileName(preCookieRef.SourceFileName);
                }
            }

            if (snapshot.Environment is { } preEnv)
            {
                void InternFeatureMaterials(IReadOnlyList<Scene3DRendererFeatureDescriptor>? features)
                {
                    if (features == null) return;
                    for (int i = 0; i < features.Count; i++)
                        InternFileName(features[i].OverrideMaterial.SourceFileName);
                }

                InternFeatureMaterials(preEnv.RendererFeatures);
                InternFeatureMaterials(preEnv.UrpSettings?.RendererFeatures);
                if (preEnv.UrpRenderersByIndex is { } renderers)
                {
                    foreach (var renderer in renderers.Values)
                        InternFeatureMaterials(renderer.RendererFeatures);
                }
                InternFileName(preEnv.SkyboxMaterial.SourceFileName);
                if (preEnv.Cameras is { Length: > 0 } preCameras)
                {
                    for (int c = 0; c < preCameras.Length; c++)
                    {
                        if (preCameras[c].OverlayStackCameras is { Count: > 0 } overlayStack)
                        {
                            for (int s = 0; s < overlayStack.Count; s++)
                            {
                                InternFileName(overlayStack[s].SourceFileName);
                            }
                        }
                    }
                }
                if (preEnv.HeightFog != null) InternFileName(preEnv.HeightFog.Owner.SourceFileName);
                if (preEnv.HdrpVolumes is { } preHdrpVolumes)
                {
                    if (preHdrpVolumes.DefaultProfile?.HdriSky?.Cubemap is { } defaultCube)
                        InternFileName(defaultCube.SourceFileName);
                    if (preHdrpVolumes.Volumes != null)
                    {
                        for (int v = 0; v < preHdrpVolumes.Volumes.Count; v++)
                        {
                            if (preHdrpVolumes.Volumes[v].HdriSky?.Cubemap is { } volCube)
                                InternFileName(volCube.SourceFileName);
                        }
                    }
                }
                if (preEnv.HdrpDecalProjectors is { Count: > 0 } preDecals)
                {
                    for (int d = 0; d < preDecals.Count; d++)
                    {
                        var decal = preDecals[d];
                        InternFileName(decal.SourceFileName);
                        InternFileName(decal.MaterialSourceFileName);
                        InternMaterialName(decal.MaterialName);
                    }
                }
                if (preEnv.UrpDecalProjectors is { Count: > 0 } preUrpDecals)
                {
                    for (int d = 0; d < preUrpDecals.Count; d++)
                    {
                        var decal = preUrpDecals[d];
                        InternFileName(decal.SourceFileName);
                        InternFileName(decal.MaterialSourceFileName);
                        InternMaterialName(decal.MaterialName);
                    }
                }
                if (preEnv.HdrpCustomPasses is { Count: > 0 } preCustomPasses)
                {
                    for (int cp = 0; cp < preCustomPasses.Count; cp++)
                    {
                        if (preCustomPasses[cp] is { FullScreenMaterial: { IsValid: true } passMatRef })
                        {
                            InternFileName(passMatRef.SourceFileName);
                        }
                    }
                }
                InternFileName(preEnv.SunLight.SourceFileName);
                InternFileName(preEnv.CustomReflectionTexture.SourceFileName);
                InternFileName(preEnv.GeneratedSkyboxReflectionTexture.SourceFileName);
                InternFileName(preEnv.LightProbesAsset.SourceFileName);
                InternFileName(preEnv.AdaptiveProbeVolumeAsset.SourceFileName);
                foreach (var effect in preEnv.HighlightEffects)
                {
                    InternFileName(effect.Source.SourceFileName);
                    InternFileName(effect.Owner.SourceFileName);
                    foreach (var target in effect.Targets)
                        InternFileName(target.SourceFileName);
                }
                if (preEnv.LightProbeProxyVolumes is { Count: > 0 } preLppvs)
                {
                    for (int p = 0; p < preLppvs.Count; p++)
                    {
                        InternFileName(preLppvs[p].SourceFileName);
                    }
                }
            }

            var preLightmaps = snapshot.Lightmaps ?? Array.Empty<Scene3DLightmapEntry>();
            for (int i = 0; i < preLightmaps.Count; i++)
            {
                InternFileName(preLightmaps[i].ColorLightmap.SourceFileName);
                InternFileName(preLightmaps[i].DirLightmap.SourceFileName);
                InternFileName(preLightmaps[i].ShadowMask.SourceFileName);
            }

            var preProbes = snapshot.ReflectionProbes ?? Array.Empty<Scene3DReflectionProbeInfo>();
            for (int i = 0; i < preProbes.Count; i++)
            {
                InternFileName(preProbes[i].BakedTexture.SourceFileName);
                InternFileName(preProbes[i].CustomBakedTexture.SourceFileName);
                InternFileName(preProbes[i].SourceFileName);
            }

            long estimatedLayoutBytes = (long)snapshot.Items.Count * 192L + (long)snapshot.UniqueMeshes.Count * 64L;
            int initialLayoutCapacity = (int)Math.Clamp(estimatedLayoutBytes, 1024L, Array.MaxLength);
            using var ms = new MemoryStream(initialLayoutCapacity);
            using (var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true))
            {
                bw.Write(Scene3DLayoutMagic);
                bw.Write(Scene3DLayoutCacheFormatVersion);
                bw.Write(snapshot.SceneTitle ?? string.Empty);
                WriteVec3(bw, snapshot.BoundsMin);
                WriteVec3(bw, snapshot.BoundsMax);
                WriteVec3(bw, snapshot.FocusBoundsMin);
                WriteVec3(bw, snapshot.FocusBoundsMax);
                bw.Write(snapshot.SkippedLodRendererCount);
                bw.Write(snapshot.SkippedAuxiliaryRendererCount);
                bw.Write(snapshot.UnassignedMeshRendererCount);

                bw.Write(fileNames.Count);
                for (int i = 0; i < fileNames.Count; i++)
                {
                    bw.Write(fileNames[i]);
                }

                bw.Write(materialNames.Count);
                for (int i = 0; i < materialNames.Count; i++)
                {
                    bw.Write(materialNames[i]);
                }

                bw.Write(shaderNames.Count);
                for (int i = 0; i < shaderNames.Count; i++)
                {
                    bw.Write(shaderNames[i]);
                }

                bw.Write(assetOrigins.Length);
                foreach (string origin in assetOrigins)
                    bw.Write(origin);

                bw.Write(snapshot.UniqueMeshes.Count);
                for (int u = 0; u < snapshot.UniqueMeshes.Count; u++)
                {
                    var um = snapshot.UniqueMeshes[u];
                    bool isColliderGeom = um.ColliderGeometry != null && um.SourceMesh == null;
                    bool hasBackingMesh = um.MeshPathId != 0 || um.SourceMesh != null;
                    bool isPreparedGeometry = !isColliderGeom
                        && !um.TerrainPatch.HasValue
                        && !hasBackingMesh
                        && um.PreparedGeometry is { IsValid: true };
                    bw.Write((byte)(isColliderGeom
                        ? 1
                        : isPreparedGeometry
                            ? 3
                            : um.TerrainPatch.HasValue ? 2 : 0));
                    bw.Write(um.Name ?? string.Empty);
                    WriteVec3(bw, um.LocalMin);
                    WriteVec3(bw, um.LocalMax);

                    if (isPreparedGeometry)
                    {
                        WritePreparedGeometry(bw, um.PreparedGeometry!);
                    }
                    else if (!isColliderGeom)
                    {
                        var mfName = !string.IsNullOrEmpty(um.MeshSourceFileName)
                            ? um.MeshSourceFileName
                            : um.SourceMesh?.assetsFile?.fileName;
                        long meshPathId = um.MeshPathId != 0
                            ? um.MeshPathId
                            : (um.SourceMesh?.m_PathID ?? 0L);
                        bw.Write(InternFileName(mfName));
                        bw.Write(originIndices[um.MeshOriginalPath ?? string.Empty]);
                        bw.Write(meshPathId);
                        bw.Write(um.FirstSubMesh);
                        bw.Write(um.SubMeshCount);
                        if (um.TerrainPatch is { } patch)
                        {
                            bw.Write(patch.X);
                            bw.Write(patch.Z);
                            bw.Write(patch.Width);
                            bw.Write(patch.Height);
                        }
                    }
                    else
                    {
                        var cg = um.ColliderGeometry!;
                        bw.Write((byte)cg.ColliderKind);
                        bw.Write(cg.IsTrigger);
                        bw.Write(cg.Positions.Length);
                        for (int p = 0; p < cg.Positions.Length; p++)
                        {
                            bw.Write(cg.Positions[p].X);
                            bw.Write(cg.Positions[p].Y);
                            bw.Write(cg.Positions[p].Z);
                        }
                        bw.Write(cg.Normals.Length);
                        for (int n = 0; n < cg.Normals.Length; n++)
                        {
                            bw.Write(cg.Normals[n].X);
                            bw.Write(cg.Normals[n].Y);
                            bw.Write(cg.Normals[n].Z);
                        }
                        bw.Write(cg.TriangleIndices.Length);
                        for (int t = 0; t < cg.TriangleIndices.Length; t++)
                        {
                            bw.Write(cg.TriangleIndices[t]);
                        }
                    }
                }

                bw.Write(snapshot.UniqueTextures.Count);
                for (int t = 0; t < snapshot.UniqueTextures.Count; t++)
                {
                    var ut = snapshot.UniqueTextures[t];
                    bw.Write(ut.AssetUniqueId ?? string.Empty);
                    bw.Write(ut.PreserveAlpha);
                    bw.Write(ut.IsNormalMap);
                    bw.Write(ut.TerrainMeshIndex);
                }

                var lodGroups = snapshot.LodGroups;
                int lodGroupCount = lodGroups?.Count ?? 0;
                bw.Write(lodGroupCount);
                if (lodGroups != null && lodGroupCount > 0)
                {
                    for (int g = 0; g < lodGroupCount; g++)
                    {
                        var lg = lodGroups[g];
                        WriteVec3(bw, lg.WorldReferencePoint);
                        bw.Write(lg.WorldSize);
                        bw.Write(lg.Enabled);
                        bw.Write(lg.FadeMode);
                        var heights = lg.ScreenRelativeTransitionHeights ?? Array.Empty<float>();
                        int heightCount = Math.Min(heights.Length, 64);
                        bw.Write((byte)heightCount);
                        for (int h = 0; h < heightCount; h++)
                        {
                            bw.Write(heights[h]);
                        }
                    }
                }

                bw.Write(snapshot.Items.Count);
                for (int i = 0; i < snapshot.Items.Count; i++)
                {
                    var item = snapshot.Items[i];
                    bw.Write(item.MeshIndex);
                    bw.Write(item.TextureIndex);
                    bw.Write(item.NormalTextureIndex);
                    bw.Write(item.NormalScale);
                    bw.Write(item.MaskTextureIndex);
                    bw.Write((byte)Math.Clamp(item.MaskPackingKind, 0, 255));
                    bw.Write(item.EmissionTextureIndex);
                    WriteHdrpLit(bw, item.HdrpLit);
                    bw.Write(item.Name ?? string.Empty);
                    bw.Write(item.HierarchyPath ?? string.Empty);
                    bw.Write((byte)Math.Clamp(item.Layer, 0, 31));

                    byte itemFlags = 0;
                    if (item.IsActive) itemFlags |= Scene3DItemFlagActive;
                    if (item.IsCollider) itemFlags |= Scene3DItemFlagCollider;
                    if (item.IsTrigger) itemFlags |= Scene3DItemFlagTrigger;
                    if (item.ColliderKind.HasValue) itemFlags |= Scene3DItemFlagHasColliderKind;
                    if (item.PreserveAlpha) itemFlags |= Scene3DItemFlagPreserveAlpha;
                    if (item.IsUnlit) itemFlags |= Scene3DItemFlagIsUnlit;
                    if (item.IsDoubleSided) itemFlags |= Scene3DItemFlagIsDoubleSided;
                    if (item.IsToon) itemFlags |= Scene3DItemFlagIsToon;
                    bw.Write(itemFlags);
                    bw.Write((byte)Math.Clamp(item.AlphaMode, 0, 2));
                    bw.Write((byte)Math.Clamp((int)item.ShadingMode, 0, 3));
                    if (item.ColliderKind.HasValue)
                    {
                        bw.Write((byte)item.ColliderKind.Value);
                    }

                    WriteMat4(bw, item.WorldMatrix);
                    WriteVec3(bw, item.WorldMin);
                    WriteVec3(bw, item.WorldMax);
                    WriteVec4(bw, item.Tint);
                    WriteVec4(bw, item.UvScaleOffset);
                    bw.Write(item.Metallic);
                    bw.Write(item.Roughness);
                    bw.Write(item.AlphaCutoff);
                    WriteVec3(bw, item.EmissionColor);
                    bw.Write(item.GameObjectPathId);
                    bw.Write(InternFileName(item.SourceFileName));
                    bw.Write(InternMaterialName(item.MaterialName));
                    bw.Write(InternShaderName(item.ShaderName));
                    bw.Write(InternFileName(item.MaterialSourceFileName));
                    bw.Write(originIndices[item.MaterialAssetId]);
                    bw.Write(item.MaterialPathId);
                    bw.Write(item.CastShadows);
                    bw.Write(item.ReceiveShadows);
                    bw.Write(item.StaticShadowCaster);
                    bw.Write(item.HasProbeAnchor);
                    if (item.HasProbeAnchor)
                    {
                        WriteVec3(bw, item.ProbeAnchorWorldPos);
                    }
                    WriteAssetRef(bw, item.LightProbeVolumeOverride, InternFileName);
                    bw.Write(item.LightmapIndex);
                    WriteVec4(bw, item.LightmapScaleOffset);
                    bw.Write(item.DynamicLightmapIndex);
                    WriteVec4(bw, item.DynamicLightmapScaleOffset);
                    bw.Write(item.ReflectionProbeUsage);
                    bw.Write(item.LightProbeUsage);
                    bw.Write(item.RenderingLayerMask);
                    bw.Write(item.IsVertexColorMaterial);
                    bw.Write(item.EmissiveExposureWeight);
                    if (lodGroupCount > 0)
                    {
                        int lodGroupIndex = (uint)item.LodGroupIndex < (uint)lodGroupCount ? item.LodGroupIndex : -1;
                        bw.Write(lodGroupIndex);
                        if (lodGroupIndex >= 0)
                        {
                            bw.Write(item.LodMask);
                        }
                    }
                }

                var lights = snapshot.SceneLights ?? Array.Empty<Scene3DLightInfo>();
                bw.Write(lights.Count);
                for (int i = 0; i < lights.Count; i++)
                {
                    var l = lights[i];
                    bw.Write(l.Name ?? string.Empty);
                    bw.Write((byte)l.Kind);
                    WriteVec3(bw, l.DirectionOrPositionRH);
                    WriteVec3(bw, l.ColorRgb);
                    bw.Write(l.Intensity);
                    bw.Write(l.Range);
                    bw.Write(l.IsEnabled);
                    WriteVec3(bw, l.DirectionRH);
                    bw.Write(l.SpotAngle);
                    bw.Write(l.InnerSpotAngle);
                    bw.Write(l.ShadowType);
                    bw.Write(l.ShadowStrength);
                    bw.Write(l.ShadowBias);
                    bw.Write(l.ShadowNormalBias);
                    bw.Write(l.ShadowNearPlane);
                    bw.Write(l.ShadowResolution);
                    bw.Write(l.UseColorTemperature);
                    bw.Write(l.ColorTemperature);
                    bw.Write(l.Lightmapping);
                    bw.Write(l.BounceIntensity);
                    bw.Write(l.RenderingLayerMask);
                    bw.Write(InternFileName(l.SourceFileName));
                    bw.Write(l.LightPathId);
                    bw.Write(l.IsSun);
                    bw.Write(l.BakingOutputLightmapType);
                    bw.Write(l.MixedLightingMode);
                    bw.Write(l.OcclusionMaskChannel);
                    bw.Write(l.IsBaked);
                    bw.Write(l.LightUnit);
                    bw.Write(l.LuxAtDistance);
                    bw.Write(l.EnableSpotReflector);
                    bw.Write(l.InteractsWithSky);
                    bw.Write(l.CullingMask);
                    bw.Write(l.ProbeOcclusionLightIndex);
                    WriteAssetRef(bw, l.CookieRef, InternFileName);
                    bw.Write(l.CookieSize2D.X);
                    bw.Write(l.CookieSize2D.Y);
                    bw.Write(l.AreaSize.X);
                    bw.Write(l.AreaSize.Y);
                    bw.Write(l.Shape);
                    bw.Write(l.ShapeRadius);
                    bw.Write(l.ShadowCustomResolution);
                    WriteGroups(bw, l.Groups);
                    bw.Write(l.Hdrp.HasValue);
                    if (l.Hdrp is { } hdLight)
                    {
                        bw.Write(hdLight.Radius);
                        bw.Write(hdLight.FadeDistance);
                        bw.Write(hdLight.ApplyRangeAttenuation);
                        bw.Write(hdLight.AffectDiffuse);
                        bw.Write(hdLight.AffectSpecular);
                        bw.Write(hdLight.SpotShape);
                        bw.Write(hdLight.CastsShadows);
                        bw.Write(hdLight.ShadowDimmer);
                        WriteVec3(bw, hdLight.ShadowTintLinear);
                        bw.Write(hdLight.PenumbraTint);
                        bw.Write(hdLight.NormalBias);
                        bw.Write(hdLight.SlopeBias);
                        bw.Write(hdLight.ShadowNearPlane);
                        bw.Write(hdLight.ShadowFadeDistance);
                        bw.Write(hdLight.ShadowResolution);
                        bw.Write(hdLight.ShadowMaskChannel);
                        bw.Write(hdLight.UseCustomSpotShadowCone);
                        bw.Write(hdLight.CustomSpotShadowCone);
                        bw.Write(hdLight.GpuLightType);
                        WriteVec3(bw, hdLight.RightLH);
                        WriteVec3(bw, hdLight.UpLH);
                        bw.Write(hdLight.ShapeWidth);
                        bw.Write(hdLight.ShapeHeight);
                        bw.Write(hdLight.AspectRatio);
                        bw.Write(hdLight.BarnDoorAngle);
                        bw.Write(hdLight.BarnDoorLength);
                        bw.Write(hdLight.SpotIesCutoffPercent);
                        bw.Write(hdLight.CookieTextureRef is { IsValid: true });
                        if (hdLight.CookieTextureRef is { IsValid: true } cookieRef)
                            WriteAssetRef(bw, cookieRef, InternFileName);
                        bw.Write(hdLight.CookieMode);
                        bw.Write(hdLight.AngularDiameter);
                    }
                }

                // Environment (optional)
                var env = snapshot.Environment;
                if (env == null)
                {
                    bw.Write((byte)0);
                }
                else
                {
                    bw.Write((byte)1);
                    bw.Write(env.HasRenderSettings);
                    bw.Write(env.ActiveRenderPipeline ?? string.Empty);
                    bw.Write(env.DefaultRenderer);
                    bw.Write(env.HdrpSettings.HasValue);
                    if (env.HdrpSettings is { } hdrp)
                    {
                        WriteHdrpFrameSettingsValue(bw, hdrp);
                    }
                    WriteCameras(bw, env.Cameras, InternFileName);
                    WriteGroupSelectors(bw, env.GroupSelectors);
                    WriteCameraVolumes(bw, env.CameraVolumes);
                    WriteHdrpVolumes(bw, env.HdrpVolumes, InternFileName);
                    WriteHdrpDecalProjectors(bw, env.HdrpDecalProjectors, InternFileName, InternMaterialName, originIndices);
                    WriteHdrpCustomPasses(bw, env.HdrpCustomPasses, InternFileName);
                    WriteUrpSettings(bw, env.UrpSettings, InternFileName);
                    WriteUrpRendererFeatures(bw, env.RendererFeatures, InternFileName);
                    bw.Write(env.UrpDecalProjectors != null);
                    if (env.UrpDecalProjectors != null)
                    {
                        WriteHdrpDecalProjectors(bw, env.UrpDecalProjectors, InternFileName, InternMaterialName, originIndices);
                    }
                    WriteShaderVectors(bw, env.ShaderVectors);
                    bw.Write(env.HeightFog != null);
                    if (env.HeightFog is { } fog)
                    {
                        WriteAssetRef(bw, fog.Owner, InternFileName);
                        bw.Write(fog.RenderQueue);
                        bw.Write(fog.CameraRelativeBasis.HasValue);
                        if (fog.CameraRelativeBasis is { } basis) WriteMat4(bw, basis);
                        bw.Write(fog.Volumes.Length);
                        foreach (var volume in fog.Volumes)
                        {
                            WriteCollider(bw, volume.Collider);
                            bw.Write(volume.FadeDistance);
                            WriteShaderVectors(bw, volume.Values);
                        }
                    }
                    WriteAssetRef(bw, env.SkyboxMaterial, InternFileName);
                    WriteAssetRef(bw, env.SunLight, InternFileName);
                    bw.Write(env.AmbientMode);
                    WriteVec3(bw, env.AmbientSkyColor);
                    WriteVec3(bw, env.AmbientEquatorColor);
                    WriteVec3(bw, env.AmbientGroundColor);
                    bw.Write(env.AmbientIntensity);
                    WriteVec3(bw, env.SubtractiveShadowColor);
                    if (env.AmbientProbeSh is { Length: >= SphericalHarmonicsL2.CoefficientCount } sh)
                    {
                        bw.Write((byte)1);
                        for (int s = 0; s < SphericalHarmonicsL2.CoefficientCount; s++)
                        {
                            bw.Write(sh[s]);
                        }
                    }
                    else
                    {
                        bw.Write((byte)0);
                    }
                    bw.Write(env.DefaultReflectionMode);
                    bw.Write(env.DefaultReflectionResolution);
                    bw.Write(env.ReflectionIntensity);
                    bw.Write(env.ReflectionBounces);
                    WriteAssetRef(bw, env.CustomReflectionTexture, InternFileName);
                    WriteAssetRef(bw, env.GeneratedSkyboxReflectionTexture, InternFileName);
                    bw.Write(env.FogEnabled);
                    bw.Write(env.FogMode);
                    WriteVec3(bw, env.FogColor);
                    bw.Write(env.FogDensity);
                    bw.Write(env.LinearFogStart);
                    bw.Write(env.LinearFogEnd);
                    bw.Write(env.LightmapsMode);
                    bw.Write(env.UseShadowmask);
                    WriteAssetRef(bw, env.LightProbesAsset, InternFileName);
                    WriteLightProbeProxyVolumes(bw, env.LightProbeProxyVolumes, InternFileName);
                    WriteShadowSettingsInfo(bw, env.ShadowSettings);
                    WriteAssetRef(bw, env.AdaptiveProbeVolumeAsset, InternFileName);
                    WriteHighlightEffects(bw, env.HighlightEffects, InternFileName);
                    WriteLightingProvenance(bw, env.LightingProvenance);
                    bw.Write((byte)env.EnvironmentProvenance);
                    WriteUrpRenderersByIndex(bw, env.UrpRenderersByIndex, InternFileName);
                    WriteRendererNamesByIndex(bw, env.RendererNamesByIndex);
                    WritePipelineDescriptor(bw, env.PipelineDescriptor);
                }

                // Lightmaps
                var lightmaps = snapshot.Lightmaps ?? Array.Empty<Scene3DLightmapEntry>();
                bw.Write(lightmaps.Count);
                for (int i = 0; i < lightmaps.Count; i++)
                {
                    var lm = lightmaps[i];
                    bw.Write(lm.Index);
                    WriteAssetRef(bw, lm.ColorLightmap, InternFileName);
                    WriteAssetRef(bw, lm.DirLightmap, InternFileName);
                    WriteAssetRef(bw, lm.ShadowMask, InternFileName);
                }

                // ReflectionProbes
                var probes = snapshot.ReflectionProbes ?? Array.Empty<Scene3DReflectionProbeInfo>();
                bw.Write(probes.Count);
                for (int i = 0; i < probes.Count; i++)
                {
                    var rp = probes[i];
                    bw.Write(rp.Name ?? string.Empty);
                    WriteVec3(bw, rp.WorldPositionRH);
                    WriteVec3(bw, rp.BoxSize);
                    WriteVec3(bw, rp.BoxOffsetRH);
                    bw.Write(rp.Intensity);
                    bw.Write(rp.BlendDistance);
                    bw.Write(rp.BoxProjection);
                    bw.Write(rp.Importance);
                    bw.Write(rp.IsHdr);
                    bw.Write(rp.Mode);
                    bw.Write(rp.IsEnabled);
                    WriteAssetRef(bw, rp.BakedTexture, InternFileName);
                    WriteAssetRef(bw, rp.CustomBakedTexture, InternFileName);
                    var q = rp.WorldToProbeRotationUnity;
                    WriteVec4(bw, new System.Numerics.Vector4(q.X, q.Y, q.Z, q.W));
                    bw.Write(rp.LightLayerMask);
                    bw.Write(rp.ProbeWeight);
                    bw.Write(rp.IsSphereInfluence);
                    bw.Write(rp.SphereRadius);
                    bw.Write(rp.IsHdrpProbe);
                    bw.Write(InternFileName(rp.SourceFileName));
                    bw.Write(rp.GameObjectPathId);
                    bw.Write(rp.ProbeType);
                    WriteVec3(bw, rp.BlendDistancePositive);
                    WriteVec3(bw, rp.BlendDistanceNegative);
                    bw.Write(rp.SphereBlendDistance);
                    bw.Write(rp.UseInfluenceVolumeAsProxyVolume);
                    bw.Write(rp.ProxyShape);
                    WriteVec3(bw, rp.ProxyBoxSize);
                    bw.Write(rp.ProxySphereRadius);
                    WriteVec3(bw, rp.CapturePositionProxySpace);
                    bw.Write(rp.MinProjectionDistance);
                }
            }

            var raw = ms.ToArray();
            uncompressedBytes = raw.Length;
            return LZ4Pickler.Pickle(raw, LZ4Level.L00_FAST);
        }

        internal static CachedScene3DLayoutData? DeserializeScene3DLayoutBlob(byte[] compressedBlob, string sceneKey)
        {
            var raw = LZ4Pickler.Unpickle(compressedBlob);
            using var ms = new ReadOnlyMemoryStream(raw);
            using var br = new BinaryReader(ms, Encoding.UTF8, leaveOpen: false);

            int magic = br.ReadInt32();
            int version = br.ReadInt32();
            if (magic != Scene3DLayoutMagic
                || version != Scene3DLayoutCacheFormatVersion)
            {
                return null;
            }

            bool useIntStringIndices = true;

            string title = br.ReadString();
            var boundsMin = ReadVec3(br);
            var boundsMax = ReadVec3(br);
            var focusMin = ReadVec3(br);
            var focusMax = ReadVec3(br);
            int skippedLod = br.ReadInt32();
            int skippedAux = br.ReadInt32();
            int unassignedMeshRenderers = br.ReadInt32();

            int fileNameCount = br.ReadInt32();
            if (fileNameCount < 0 || fileNameCount > br.BaseStream.Length - br.BaseStream.Position)
                throw new InvalidDataException("Invalid scene file name table.");
            var fileNames = fileNameCount > 0 ? new string[fileNameCount] : Array.Empty<string>();
            for (int i = 0; i < fileNameCount; i++)
            {
                fileNames[i] = br.ReadString();
            }

            int materialNameCount = br.ReadInt32();
            if (materialNameCount < 0 || materialNameCount > br.BaseStream.Length - br.BaseStream.Position)
                throw new InvalidDataException("Invalid scene material name table.");
            var materialNames = materialNameCount > 0 ? new string[materialNameCount] : Array.Empty<string>();
            for (int i = 0; i < materialNameCount; i++)
            {
                materialNames[i] = br.ReadString();
            }

            int shaderNameCount = br.ReadInt32();
            if (shaderNameCount < 0 || shaderNameCount > br.BaseStream.Length - br.BaseStream.Position)
                throw new InvalidDataException("Invalid scene shader name table.");
            var shaderNames = shaderNameCount > 0 ? new string[shaderNameCount] : Array.Empty<string>();
            for (int i = 0; i < shaderNameCount; i++)
            {
                shaderNames[i] = br.ReadString();
            }

            int originCount = br.ReadInt32();
            if (originCount < 0 || originCount > ms.Length - ms.Position)
                throw new InvalidDataException("Invalid scene asset origin table.");
            var assetOrigins = new string[originCount];
            for (int i = 0; i < originCount; i++)
                assetOrigins[i] = br.ReadString();

            int uniqueCount = br.ReadInt32();
            if (uniqueCount < 0 || (long)uniqueCount * 26 > br.BaseStream.Length - br.BaseStream.Position)
            {
                return null;
            }

            var uniqueMeshes = new List<CachedScene3DUniqueMeshEntry>(uniqueCount);
            for (int u = 0; u < uniqueCount; u++)
            {
                byte kind = br.ReadByte();
                string name = br.ReadString();
                var localMin = ReadVec3(br);
                var localMax = ReadVec3(br);

                if (kind > 3) throw new InvalidDataException($"Invalid scene geometry kind {kind}.");
                if (kind == 3)
                {
                    uniqueMeshes.Add(new CachedScene3DUniqueMeshEntry
                    {
                        MeshIndex = u,
                        IsColliderGeometry = false,
                        Name = name,
                        PreparedGeometry = ReadPreparedGeometry(br),
                        LocalMin = localMin,
                        LocalMax = localMax
                    });
                }
                else if (kind != 1)
                {
                    int sfIdx = ReadStringIndex(br, useIntStringIndices);
                    int meshOriginIdx = br.ReadInt32();
                    if ((uint)meshOriginIdx >= (uint)assetOrigins.Length)
                        throw new InvalidDataException("Invalid mesh asset origin index.");
                    string meshOrigin = assetOrigins[meshOriginIdx];
                    long meshPathId = br.ReadInt64();
                    int firstSub = br.ReadInt32();
                    int subCount = br.ReadInt32();
                    uniqueMeshes.Add(new CachedScene3DUniqueMeshEntry
                    {
                        MeshIndex = u,
                        IsColliderGeometry = false,
                        Name = name,
                        MeshSourceFileName = (sfIdx >= 0 && sfIdx < fileNames.Length) ? fileNames[sfIdx] : string.Empty,
                        MeshOriginalPath = meshOrigin.Length == 0 ? null : meshOrigin,
                        MeshPathId = meshPathId,
                        FirstSubMesh = firstSub,
                        SubMeshCount = subCount,
                        TerrainPatch = kind == 2 ? new TerrainPatch(br.ReadInt32(), br.ReadInt32(), br.ReadInt32(), br.ReadInt32()) : null,
                        LocalMin = localMin,
                        LocalMax = localMax
                    });
                }
                else
                {
                    var colKind = (ColliderKind)br.ReadByte();
                    bool isTrigger = br.ReadBoolean();
                    int posCount = br.ReadInt32();
                    if (posCount < 0 || (long)posCount * 12 > br.BaseStream.Length - br.BaseStream.Position)
                        throw new InvalidDataException("Invalid collider position count.");
                    var positions = new AssetStudio.Vector3[posCount];
                    for (int p = 0; p < posCount; p++)
                    {
                        positions[p] = new AssetStudio.Vector3(br.ReadSingle(), br.ReadSingle(), br.ReadSingle());
                    }
                    int normCount = br.ReadInt32();
                    if (normCount < 0 || (long)normCount * 12 > br.BaseStream.Length - br.BaseStream.Position)
                        throw new InvalidDataException("Invalid collider normal count.");
                    var normals = new AssetStudio.Vector3[normCount];
                    for (int n = 0; n < normCount; n++)
                    {
                        normals[n] = new AssetStudio.Vector3(br.ReadSingle(), br.ReadSingle(), br.ReadSingle());
                    }
                    int idxCount = br.ReadInt32();
                    if (idxCount < 0 || (long)idxCount * 4 > br.BaseStream.Length - br.BaseStream.Position)
                        throw new InvalidDataException("Invalid collider index count.");
                    var indices = new int[idxCount];
                    for (int t = 0; t < idxCount; t++)
                    {
                        indices[t] = br.ReadInt32();
                    }

                    uniqueMeshes.Add(new CachedScene3DUniqueMeshEntry
                    {
                        MeshIndex = u,
                        IsColliderGeometry = true,
                        Name = name,
                        LocalMin = localMin,
                        LocalMax = localMax,
                        ColliderGeometry = new ColliderMeshGeometry
                        {
                            Name = name,
                            ColliderKind = colKind,
                            IsTrigger = isTrigger,
                            Positions = positions,
                            Normals = normals,
                            TriangleIndices = indices
                        }
                    });
                }
            }

            int uniqueTexCount = br.ReadInt32();
            if (uniqueTexCount < 0 || (long)uniqueTexCount * 7 > br.BaseStream.Length - br.BaseStream.Position)
            {
                return null;
            }

            var uniqueTextures = new List<CachedScene3DTextureEntry>(uniqueTexCount);
            for (int t = 0; t < uniqueTexCount; t++)
            {
                string texAssetId = br.ReadString();
                bool preserveAlpha = br.ReadBoolean();
                bool isNormalMap = br.ReadBoolean();
                int terrainMesh = br.ReadInt32();
                if (terrainMesh != -1 && ((uint)terrainMesh >= (uint)uniqueMeshes.Count || uniqueMeshes[terrainMesh].TerrainPatch == null))
                    throw new InvalidDataException("Invalid terrain albedo reference.");
                uniqueTextures.Add(new CachedScene3DTextureEntry
                {
                    TextureIndex = t,
                    AssetUniqueId = texAssetId,
                    PreserveAlpha = preserveAlpha,
                    IsNormalMap = isNormalMap,
                    TerrainMeshIndex = terrainMesh
                });
            }

            int lodGroupCount = br.ReadInt32();
            if (lodGroupCount < 0 || (long)lodGroupCount * 22 > br.BaseStream.Length - br.BaseStream.Position)
            {
                throw new InvalidDataException("Invalid scene LODGroup count.");
            }

            Scene3DLodGroupInfo[] lodGroups = lodGroupCount > 0
                ? new Scene3DLodGroupInfo[lodGroupCount]
                : Array.Empty<Scene3DLodGroupInfo>();
            for (int g = 0; g < lodGroupCount; g++)
            {
                var worldRef = ReadVec3(br);
                float worldSize = br.ReadSingle();
                bool enabled = br.ReadBoolean();
                int fadeMode = br.ReadInt32();
                int heightCount = br.ReadByte();
                if (heightCount > 64 || (long)heightCount * sizeof(float) > br.BaseStream.Length - br.BaseStream.Position)
                {
                    throw new InvalidDataException("Invalid LODGroup threshold count.");
                }

                var heights = heightCount == 0 ? Array.Empty<float>() : new float[heightCount];
                for (int h = 0; h < heightCount; h++)
                {
                    heights[h] = br.ReadSingle();
                }

                lodGroups[g] = new Scene3DLodGroupInfo(worldRef, worldSize, heights, enabled, fadeMode);
            }

            int itemCount = br.ReadInt32();
            int minItemBytes = useIntStringIndices ? 276 : 268;
            if (itemCount < 0 || (long)itemCount * minItemBytes > br.BaseStream.Length - br.BaseStream.Position)
            {
                return null;
            }

            var items = new List<CachedScene3DInstanceEntry>(itemCount);
            for (int i = 0; i < itemCount; i++)
            {
                int meshIdx = br.ReadInt32();
                int texIdx = br.ReadInt32();
                int normalTexIdx = br.ReadInt32();
                float normalScale = br.ReadSingle();
                int maskTexIdx = br.ReadInt32();
                int maskPackingKind = br.ReadByte();
                int emissionTexIdx = br.ReadInt32();
                var hdrpLit = ReadHdrpLit(br);
                string name = br.ReadString();
                string hierarchyPath = br.ReadString();
                int layer = br.ReadByte();
                byte flags = br.ReadByte();
                int alphaMode = br.ReadByte();
                var shadingMode = (Scene3DShadingMode)Math.Clamp(br.ReadByte(), (byte)0, (byte)3);
                ColliderKind? colKind = (flags & Scene3DItemFlagHasColliderKind) != 0
                    ? (ColliderKind)br.ReadByte()
                    : null;
                var worldMatrix = ReadMat4(br);
                var worldMin = ReadVec3(br);
                var worldMax = ReadVec3(br);
                var tint = ReadVec4(br);
                var uvScaleOffset = ReadVec4(br);
                float metallic = br.ReadSingle();
                float roughness = br.ReadSingle();
                float alphaCutoff = br.ReadSingle();
                var emissionColor = ReadVec3(br);
                long goPathId = br.ReadInt64();
                int sfIdx = ReadStringIndex(br, useIntStringIndices);
                int matNameIdx = ReadStringIndex(br, useIntStringIndices);
                int shaderNameIdx = ReadStringIndex(br, useIntStringIndices);
                int matSfIdx = ReadStringIndex(br, useIntStringIndices);
                int matOriginIdx = br.ReadInt32();
                if ((uint)matOriginIdx >= (uint)assetOrigins.Length)
                    throw new InvalidDataException("Invalid material asset origin index.");
                string materialAssetId = assetOrigins[matOriginIdx];
                long matPathId = br.ReadInt64();
                byte castShadows = br.ReadByte();
                byte receiveShadows = br.ReadByte();
                bool staticShadowCaster = br.ReadBoolean();
                bool hasProbeAnchor = br.ReadBoolean();
                System.Numerics.Vector3 probeAnchorWorldPos = hasProbeAnchor ? ReadVec3(br) : default;
                var lightProbeVolumeOverride = ReadAssetRef(br, fileNames, useIntStringIndices);
                int lightmapIndex = br.ReadInt32();
                var lightmapScaleOffset = ReadVec4(br);
                int dynamicLightmapIndex = br.ReadInt32();
                var dynamicLightmapScaleOffset = ReadVec4(br);
                byte reflectionProbeUsage = br.ReadByte();
                byte lightProbeUsage = br.ReadByte();
                uint renderingLayerMask = br.ReadUInt32();
                bool isVertexColorMaterial = br.ReadBoolean();
                float emissiveExposureWeight = br.ReadSingle();
                int lodGroupIndex = -1;
                uint lodMask = 0u;
                if (lodGroupCount > 0)
                {
                    lodGroupIndex = br.ReadInt32();
                    if (lodGroupIndex >= 0)
                    {
                        if (lodGroupIndex >= lodGroupCount)
                        {
                            throw new InvalidDataException("Invalid item LODGroup index.");
                        }
                        lodMask = br.ReadUInt32();
                    }
                    else if (lodGroupIndex != -1)
                    {
                        throw new InvalidDataException("Invalid item LODGroup index.");
                    }
                }

                items.Add(new CachedScene3DInstanceEntry
                {
                    MeshIndex = meshIdx,
                    TextureIndex = texIdx,
                    NormalTextureIndex = normalTexIdx,
                    NormalScale = float.IsFinite(normalScale) ? normalScale : 1f,
                    MaskTextureIndex = maskTexIdx,
                    MaskPackingKind = maskPackingKind,
                    HdrpLit = hdrpLit,
                    EmissionTextureIndex = emissionTexIdx,
                    Name = name,
                    HierarchyPath = hierarchyPath,
                    Layer = layer,
                    IsActive = (flags & Scene3DItemFlagActive) != 0,
                    IsCollider = (flags & Scene3DItemFlagCollider) != 0,
                    IsTrigger = (flags & Scene3DItemFlagTrigger) != 0,
                    PreserveAlpha = (flags & Scene3DItemFlagPreserveAlpha) != 0,
                    IsUnlit = (flags & Scene3DItemFlagIsUnlit) != 0,
                    IsDoubleSided = (flags & Scene3DItemFlagIsDoubleSided) != 0,
                    IsToon = (flags & Scene3DItemFlagIsToon) != 0,
                    ShadingMode = shadingMode,
                    AlphaMode = alphaMode,
                    Metallic = metallic,
                    Roughness = roughness,
                    AlphaCutoff = alphaCutoff,
                    EmissionColor = emissionColor,
                    EmissiveExposureWeight = float.IsFinite(emissiveExposureWeight) ? Math.Clamp(emissiveExposureWeight, 0f, 1f) : 1f,
                    MaterialName = (matNameIdx >= 0 && matNameIdx < materialNames.Length) ? materialNames[matNameIdx] : string.Empty,
                    ShaderName = (shaderNameIdx >= 0 && shaderNameIdx < shaderNames.Length) ? shaderNames[shaderNameIdx] : string.Empty,
                    MaterialSourceFileName = (matSfIdx >= 0 && matSfIdx < fileNames.Length) ? fileNames[matSfIdx] : string.Empty,
                    MaterialAssetId = materialAssetId,
                    MaterialPathId = matPathId,
                    ColliderKind = colKind,
                    WorldMatrix = worldMatrix,
                    WorldMin = worldMin,
                    WorldMax = worldMax,
                    Tint = tint,
                    UvScaleOffset = uvScaleOffset,
                    CastShadows = castShadows,
                    ReceiveShadows = receiveShadows,
                    StaticShadowCaster = staticShadowCaster,
                    HasProbeAnchor = hasProbeAnchor,
                    ProbeAnchorWorldPos = probeAnchorWorldPos,
                    LightProbeVolumeOverride = lightProbeVolumeOverride,
                    LightmapIndex = lightmapIndex,
                    LightmapScaleOffset = lightmapScaleOffset,
                    DynamicLightmapIndex = dynamicLightmapIndex,
                    DynamicLightmapScaleOffset = dynamicLightmapScaleOffset,
                    ReflectionProbeUsage = reflectionProbeUsage,
                    LightProbeUsage = lightProbeUsage,
                    RenderingLayerMask = renderingLayerMask,
                    IsVertexColorMaterial = isVertexColorMaterial,
                    LodGroupIndex = lodGroupIndex,
                    LodMask = lodMask,
                    GameObjectPathId = goPathId,
                    SourceFileName = (sfIdx >= 0 && sfIdx < fileNames.Length) ? fileNames[sfIdx] : string.Empty
                });
            }

            int lightCount = br.ReadInt32();
            if (lightCount < 0 || lightCount > (br.BaseStream.Length - br.BaseStream.Position) / 100)
            {
                throw new InvalidDataException("Invalid scene light count.");
            }
            var sceneLights = new List<Scene3DLightInfo>(lightCount);
            if (lightCount > 0)
            {
                for (int i = 0; i < lightCount; i++)
                {
                    string lightName = br.ReadString();
                    var kind = (LightType)br.ReadByte();
                    var dirOrPos = ReadVec3(br);
                    var colorRgb = ReadVec3(br);
                    float intensity = br.ReadSingle();
                    float range = br.ReadSingle();
                    bool isEnabled = br.ReadBoolean();
                    var dirRh = ReadVec3(br);
                    float spotAngle = br.ReadSingle();
                    float innerSpotAngle = br.ReadSingle();
                    int shadowType = br.ReadInt32();
                    float shadowStrength = br.ReadSingle();
                    float shadowBias = br.ReadSingle();
                    float shadowNormalBias = br.ReadSingle();
                    float shadowNearPlane = br.ReadSingle();
                    int shadowResolution = br.ReadInt32();
                    bool useColorTemp = br.ReadBoolean();
                    float colorTemp = br.ReadSingle();
                    int lightmapping = br.ReadInt32();
                    float bounceIntensity = br.ReadSingle();
                    uint lightRenderLayerMask = br.ReadUInt32();
                    int lightSfIdx = ReadStringIndex(br, useIntStringIndices);
                    long lightPathId = br.ReadInt64();
                    bool isSun = br.ReadBoolean();
                    int bakingOutputLightmapType = br.ReadInt32();
                    int mixedLightingMode = br.ReadInt32();
                    int occlusionMaskChannel = br.ReadInt32();
                    bool isBaked = br.ReadBoolean();
                    int lightUnit = br.ReadInt32();
                    float luxAtDistance = br.ReadSingle();
                    bool enableSpotReflector = br.ReadBoolean();
                    bool interactsWithSky = br.ReadBoolean();
                    uint cullingMask = br.ReadUInt32();
                    int probeOcclusionLightIndex = br.ReadInt32();
                    var cookieRef = ReadAssetRef(br, fileNames, useIntStringIndices);
                    var cookieSize2D = new System.Numerics.Vector2(br.ReadSingle(), br.ReadSingle());
                    var areaSize = new System.Numerics.Vector2(br.ReadSingle(), br.ReadSingle());
                    int shape = br.ReadInt32();
                    float shapeRadius = br.ReadSingle();
                    int shadowCustomResolution = br.ReadInt32();
                    string lightSourceFile = (lightSfIdx >= 0 && lightSfIdx < fileNames.Length) ? fileNames[lightSfIdx] : string.Empty;

                    sceneLights.Add(new Scene3DLightInfo(
                        Name: lightName,
                        Kind: kind,
                        DirectionOrPositionRH: dirOrPos,
                        ColorRgb: colorRgb,
                        Intensity: intensity,
                        Range: range,
                        IsEnabled: isEnabled,
                        DirectionRH: dirRh,
                        SpotAngle: spotAngle,
                        InnerSpotAngle: innerSpotAngle,
                        ShadowType: shadowType,
                        ShadowStrength: shadowStrength,
                        ShadowBias: shadowBias,
                        ShadowNormalBias: shadowNormalBias,
                        ShadowNearPlane: shadowNearPlane,
                        ShadowResolution: shadowResolution,
                        UseColorTemperature: useColorTemp,
                        ColorTemperature: colorTemp,
                        Lightmapping: lightmapping,
                        BounceIntensity: bounceIntensity,
                        RenderingLayerMask: lightRenderLayerMask,
                        SourceFileName: lightSourceFile,
                        LightPathId: lightPathId,
                        IsSun: isSun,
                        BakingOutputLightmapType: bakingOutputLightmapType,
                        MixedLightingMode: mixedLightingMode,
                        OcclusionMaskChannel: occlusionMaskChannel,
                        IsBaked: isBaked)
                    {
                        LightUnit = lightUnit,
                        LuxAtDistance = luxAtDistance,
                        EnableSpotReflector = enableSpotReflector,
                        InteractsWithSky = interactsWithSky,
                        CullingMask = cullingMask,
                        ProbeOcclusionLightIndex = probeOcclusionLightIndex,
                        CookieRef = cookieRef,
                        CookieSize2D = cookieSize2D,
                        AreaSize = areaSize,
                        Shape = shape,
                        ShapeRadius = shapeRadius,
                        ShadowCustomResolution = shadowCustomResolution,
                        Groups = ReadGroups(br),
                        Hdrp = br.ReadBoolean() ?
                            new Scene3DHdrpLight(
                                Radius: br.ReadSingle(),
                                FadeDistance: br.ReadSingle(),
                                ApplyRangeAttenuation: br.ReadBoolean(),
                                AffectDiffuse: br.ReadBoolean(),
                                AffectSpecular: br.ReadBoolean(),
                                SpotShape: br.ReadInt32(),
                                CastsShadows: br.ReadBoolean(),
                                ShadowDimmer: br.ReadSingle(),
                                ShadowTintLinear: ReadVec3(br),
                                PenumbraTint: br.ReadBoolean(),
                                NormalBias: br.ReadSingle(),
                                SlopeBias: br.ReadSingle(),
                                ShadowNearPlane: br.ReadSingle(),
                                ShadowFadeDistance: br.ReadSingle(),
                                ShadowResolution: br.ReadInt32(),
                                ShadowMaskChannel: br.ReadInt32(),
                                UseCustomSpotShadowCone: br.ReadBoolean(),
                                CustomSpotShadowCone: br.ReadSingle(),
                                GpuLightType: br.ReadInt32(),
                                RightLH: ReadVec3(br),
                                UpLH: ReadVec3(br),
                                ShapeWidth: br.ReadSingle(),
                                ShapeHeight: br.ReadSingle(),
                                AspectRatio: br.ReadSingle(),
                                BarnDoorAngle: br.ReadSingle(),
                                BarnDoorLength: br.ReadSingle(),
                                SpotIesCutoffPercent: br.ReadSingle(),
                                CookieTextureRef: br.ReadBoolean() ? ReadAssetRef(br, fileNames, useIntStringIndices) : null,
                                CookieMode: br.ReadInt32(),
                                AngularDiameter: br.ReadSingle()) : null });
                }
            }

            Scene3DEnvironmentInfo? environment = null;
            byte hasEnv = br.ReadByte();
            if (hasEnv != 0)
            {
                bool hasRenderSettings = br.ReadBoolean();
                string activePipeline = br.ReadString();
                string defaultRenderer = br.ReadString();
                Scene3DHdrpFrameSettings? hdrp = br.ReadBoolean()
                    ? ReadHdrpFrameSettingsValue(br)
                    : null;
                var cameras = ReadCameras(br, fileNames, useIntStringIndices);
                var groupSelectors = ReadGroupSelectors(br);
                var cameraVolumes = ReadCameraVolumes(br);
                var hdrpVolumes = ReadHdrpVolumes(br, fileNames, useIntStringIndices);
                var hdrpDecalProjectors = ReadHdrpDecalProjectors(br, fileNames, materialNames, assetOrigins, useIntStringIndices);
                var hdrpCustomPasses = ReadHdrpCustomPasses(br, fileNames, useIntStringIndices);
                var urpSettings = ReadUrpSettings(br, fileNames, useIntStringIndices);
                var rendererFeatures = ReadUrpRendererFeatures(br, fileNames, useIntStringIndices);
                Scene3DHdrpDecalProjectorInfo[]? urpDecalProjectors = br.ReadBoolean()
                    ? ReadHdrpDecalProjectors(br, fileNames, materialNames, assetOrigins, useIntStringIndices)
                    : null;
                var shaderVectors = ReadShaderVectors(br);
                Scene3DHeightFog? fog = null;
                if (br.ReadBoolean())
                {
                    var owner = ReadAssetRef(br, fileNames, useIntStringIndices);
                    int queue = br.ReadInt32();
                    System.Numerics.Matrix4x4? basis = br.ReadBoolean() ? ReadMat4(br) : null;
                    int n = br.ReadInt32();
                    if (n < 0 || n > (br.BaseStream.Length - br.BaseStream.Position) / 52)
                        throw new InvalidDataException("Invalid scene height fog volume count.");
                    var volumes = new Scene3DHeightFogVolume[n];
                    for (int i = 0; i < n; i++) volumes[i] = new(ReadCollider(br), br.ReadSingle(), ReadShaderVectors(br));
                    fog = new(owner, queue, basis, volumes);
                }
                var skyboxMat = ReadAssetRef(br, fileNames, useIntStringIndices);
                var sunLight = ReadAssetRef(br, fileNames, useIntStringIndices);
                int ambientMode = br.ReadInt32();
                var ambientSky = ReadVec3(br);
                var ambientEquator = ReadVec3(br);
                var ambientGround = ReadVec3(br);
                float ambientIntensity = br.ReadSingle();
                var subtractiveShadow = ReadVec3(br);
                float[]? ambientProbeSh = null;
                if (br.ReadByte() != 0)
                {
                    ambientProbeSh = new float[SphericalHarmonicsL2.CoefficientCount];
                    for (int s = 0; s < SphericalHarmonicsL2.CoefficientCount; s++)
                    {
                        ambientProbeSh[s] = br.ReadSingle();
                    }
                }
                int defaultReflMode = br.ReadInt32();
                int defaultReflRes = br.ReadInt32();
                float reflIntensity = br.ReadSingle();
                int reflBounces = br.ReadInt32();
                var customRefl = ReadAssetRef(br, fileNames, useIntStringIndices);
                var genSkyRefl = ReadAssetRef(br, fileNames, useIntStringIndices);
                bool fogEnabled = br.ReadBoolean();
                int fogMode = br.ReadInt32();
                var fogColor = ReadVec3(br);
                float fogDensity = br.ReadSingle();
                float linearFogStart = br.ReadSingle();
                float linearFogEnd = br.ReadSingle();
                int lightmapsMode = br.ReadInt32();
                bool useShadowmask = br.ReadBoolean();
                var lightProbesAsset = ReadAssetRef(br, fileNames, useIntStringIndices);
                var lightProbeProxyVolumes = ReadLightProbeProxyVolumes(br, fileNames, useIntStringIndices);
                var shadowSettings = ReadShadowSettingsInfo(br);
                var adaptiveProbeVolumeAsset = ReadAssetRef(br, fileNames, useIntStringIndices);
                var highlightEffects = ReadHighlightEffects(br, fileNames, useIntStringIndices);
                var lightingProvenance = ReadLightingProvenance(br);
                var environmentProvenance = ReadProvenance(br);
                var urpRenderersByIndex = ReadUrpRenderersByIndex(br, fileNames, useIntStringIndices);
                var rendererNamesByIndex = ReadRendererNamesByIndex(br);
                var pipelineDescriptor = ReadPipelineDescriptor(br);

                environment = new Scene3DEnvironmentInfo
                {
                    HasRenderSettings = hasRenderSettings,
                    ActiveRenderPipeline = activePipeline.Length == 0 ? null : activePipeline,
                    DefaultRenderer = defaultRenderer,
                    HdrpSettings = hdrp,
                    HdrpVolumes = hdrpVolumes,
                    HdrpDecalProjectors = hdrpDecalProjectors,
                    HdrpCustomPasses = hdrpCustomPasses,
                    UrpSettings = urpSettings,
                    RendererFeatures = rendererFeatures,
                    UrpDecalProjectors = urpDecalProjectors,
                    HeightFog = fog,
                    Cameras = cameras,
                    GroupSelectors = groupSelectors,
                    CameraVolumes = cameraVolumes,
                    ShaderVectors = shaderVectors,
                    SkyboxMaterial = skyboxMat,
                    SunLight = sunLight,
                    AmbientMode = ambientMode,
                    AmbientSkyColor = ambientSky,
                    AmbientEquatorColor = ambientEquator,
                    AmbientGroundColor = ambientGround,
                    AmbientIntensity = ambientIntensity,
                    SubtractiveShadowColor = subtractiveShadow,
                    AmbientProbeSh = ambientProbeSh,
                    DefaultReflectionMode = defaultReflMode,
                    DefaultReflectionResolution = defaultReflRes,
                    ReflectionIntensity = reflIntensity,
                    ReflectionBounces = reflBounces,
                    CustomReflectionTexture = customRefl,
                    GeneratedSkyboxReflectionTexture = genSkyRefl,
                    FogEnabled = fogEnabled,
                    FogMode = fogMode,
                    FogColor = fogColor,
                    FogDensity = fogDensity,
                    LinearFogStart = linearFogStart,
                    LinearFogEnd = linearFogEnd,
                    LightmapsMode = lightmapsMode,
                    UseShadowmask = useShadowmask,
                    LightProbesAsset = lightProbesAsset,
                    LightProbeProxyVolumes = lightProbeProxyVolumes,
                    ShadowSettings = shadowSettings,
                    AdaptiveProbeVolumeAsset = adaptiveProbeVolumeAsset,
                    HighlightEffects = highlightEffects,
                    LightingProvenance = lightingProvenance,
                    EnvironmentProvenance = environmentProvenance,
                    UrpRenderersByIndex = urpRenderersByIndex,
                    RendererNamesByIndex = rendererNamesByIndex,
                    PipelineDescriptor = pipelineDescriptor
                };
            }

            int lightmapCount = br.ReadInt32();
            int minLightmapBytes = useIntStringIndices ? 43 : 37;
            if (lightmapCount < 0 || (long)lightmapCount * minLightmapBytes > br.BaseStream.Length - br.BaseStream.Position)
            {
                throw new InvalidDataException("Invalid scene lightmap count.");
            }

            var lightmaps = new List<Scene3DLightmapEntry>(lightmapCount);
            for (int i = 0; i < lightmapCount; i++)
            {
                int idx = br.ReadInt32();
                var colorLm = ReadAssetRef(br, fileNames, useIntStringIndices);
                var dirLm = ReadAssetRef(br, fileNames, useIntStringIndices);
                var shadowMask = ReadAssetRef(br, fileNames, useIntStringIndices);
                lightmaps.Add(new Scene3DLightmapEntry(idx, colorLm, dirLm, shadowMask));
            }

            int probeCount = br.ReadInt32();
            int minProbeBytes = useIntStringIndices ? 193 : 187;
            if (probeCount < 0 || (long)probeCount * minProbeBytes > br.BaseStream.Length - br.BaseStream.Position)
            {
                throw new InvalidDataException("Invalid scene reflection probe count.");
            }

            var reflectionProbes = new List<Scene3DReflectionProbeInfo>(probeCount);
            for (int i = 0; i < probeCount; i++)
            {
                string probeName = br.ReadString();
                var worldPos = ReadVec3(br);
                var boxSize = ReadVec3(br);
                var boxOffset = ReadVec3(br);
                float intensity = br.ReadSingle();
                float blendDist = br.ReadSingle();
                bool boxProj = br.ReadBoolean();
                int importance = br.ReadInt32();
                bool isHdr = br.ReadBoolean();
                int mode = br.ReadInt32();
                bool isEnabled = br.ReadBoolean();
                var bakedTex = ReadAssetRef(br, fileNames, useIntStringIndices);
                var customBakedTex = ReadAssetRef(br, fileNames, useIntStringIndices);
                var q = ReadVec4(br);
                uint lightLayerMask = br.ReadUInt32();
                float probeWeight = br.ReadSingle();
                bool isSphereInfluence = br.ReadBoolean();
                float sphereRadius = br.ReadSingle();
                bool isHdrpProbe = br.ReadBoolean();
                int probeSfIdx = ReadStringIndex(br, useIntStringIndices);
                long probeGoPathId = br.ReadInt64();
                int probeType = br.ReadInt32();
                var blendPos = ReadVec3(br);
                var blendNeg = ReadVec3(br);
                float sphereBlendDist = br.ReadSingle();
                bool useInfAsProxy = br.ReadBoolean();
                int proxyShape = br.ReadInt32();
                var proxyBoxSize = ReadVec3(br);
                float proxySphereRadius = br.ReadSingle();
                var capturePosProxy = ReadVec3(br);
                float minProjDist = br.ReadSingle();
                string probeSourceFile = (probeSfIdx >= 0 && probeSfIdx < fileNames.Length) ? fileNames[probeSfIdx] : string.Empty;
                reflectionProbes.Add(new Scene3DReflectionProbeInfo(
                    probeName, worldPos, boxSize, boxOffset, intensity, blendDist,
                    boxProj, importance, isHdr, mode, isEnabled, bakedTex, customBakedTex)
                {
                    WorldToProbeRotationUnity = new System.Numerics.Quaternion(q.X, q.Y, q.Z, q.W),
                    LightLayerMask = lightLayerMask,
                    ProbeWeight = probeWeight,
                    IsSphereInfluence = isSphereInfluence,
                    SphereRadius = sphereRadius,
                    IsHdrpProbe = isHdrpProbe,
                    SourceFileName = probeSourceFile,
                    GameObjectPathId = probeGoPathId,
                    ProbeType = probeType,
                    BlendDistancePositive = blendPos,
                    BlendDistanceNegative = blendNeg,
                    SphereBlendDistance = sphereBlendDist,
                    UseInfluenceVolumeAsProxyVolume = useInfAsProxy,
                    ProxyShape = proxyShape,
                    ProxyBoxSize = proxyBoxSize,
                    ProxySphereRadius = proxySphereRadius,
                    CapturePositionProxySpace = capturePosProxy,
                    MinProjectionDistance = minProjDist
                });
            }

            return new CachedScene3DLayoutData
            {
                SceneKey = sceneKey,
                SceneTitle = title,
                BoundsMin = boundsMin,
                BoundsMax = boundsMax,
                FocusBoundsMin = focusMin,
                FocusBoundsMax = focusMax,
                SkippedLodRendererCount = skippedLod,
                SkippedAuxiliaryRendererCount = skippedAux,
                UnassignedMeshRendererCount = unassignedMeshRenderers,
                UniqueMeshes = uniqueMeshes,
                UniqueTextures = uniqueTextures,
                Items = items,
                SceneLights = sceneLights,
                Environment = environment,
                Lightmaps = lightmaps,
                ReflectionProbes = reflectionProbes,
                LodGroups = lodGroups
            };
        }

        private static string EscapeSqliteLikePattern(string literal)
        {
            return literal
                .Replace("\\", "\\\\", StringComparison.Ordinal)
                .Replace("%", "\\%", StringComparison.Ordinal)
                .Replace("_", "\\_", StringComparison.Ordinal);
        }

        private static void WritePreparedGeometry(
            BinaryWriter bw,
            Scene3DMeshGeometryPayload geometry)
        {
            bw.Write(geometry.InterleavedPosNormUv.Length);
            for (int i = 0; i < geometry.InterleavedPosNormUv.Length; i++)
            {
                bw.Write(geometry.InterleavedPosNormUv[i]);
            }

            var uv1 = geometry.Uv1;
            bw.Write(uv1?.Length ?? 0);
            if (uv1 != null)
            {
                for (int i = 0; i < uv1.Length; i++)
                {
                    bw.Write(uv1[i]);
                }
            }

            bw.Write(geometry.Indices.Length);
            for (int i = 0; i < geometry.Indices.Length; i++)
            {
                bw.Write(geometry.Indices[i]);
            }

            var occluder = geometry.OccluderMesh;
            bw.Write(occluder is { IsValid: true });
            if (occluder is not { IsValid: true })
            {
                return;
            }

            bw.Write(occluder.Positions.Length);
            for (int i = 0; i < occluder.Positions.Length; i++)
            {
                bw.Write(occluder.Positions[i]);
            }

            bw.Write(occluder.Indices.Length);
            for (int i = 0; i < occluder.Indices.Length; i++)
            {
                bw.Write(occluder.Indices[i]);
            }
        }

        private static Scene3DMeshGeometryPayload ReadPreparedGeometry(BinaryReader br)
        {
            int vertexValueCount = br.ReadInt32();
            if (vertexValueCount < Scene3DMeshGeometryPayload.VertexFloatStride
                || vertexValueCount > 100_000_000
                || vertexValueCount % Scene3DMeshGeometryPayload.VertexFloatStride != 0)
            {
                throw new InvalidDataException("Invalid cached prepared geometry vertex data.");
            }

            var vertices = new float[vertexValueCount];
            for (int i = 0; i < vertices.Length; i++)
            {
                vertices[i] = br.ReadSingle();
            }

            int uv1Count = br.ReadInt32();
            if (uv1Count < 0 || uv1Count > 100_000_000 || (uv1Count != 0 && uv1Count % 2 != 0))
            {
                throw new InvalidDataException("Invalid cached prepared geometry UV data.");
            }

            float[]? uv1 = null;
            if (uv1Count > 0)
            {
                uv1 = new float[uv1Count];
                for (int i = 0; i < uv1.Length; i++)
                {
                    uv1[i] = br.ReadSingle();
                }
            }

            int indexCount = br.ReadInt32();
            if (indexCount < 3 || indexCount > 100_000_000 || indexCount % 3 != 0)
            {
                throw new InvalidDataException("Invalid cached prepared geometry index data.");
            }

            var indices = new int[indexCount];
            for (int i = 0; i < indices.Length; i++)
            {
                indices[i] = br.ReadInt32();
            }

            Scene3DOccluderMesh? occluder = null;
            if (br.ReadBoolean())
            {
                int positionCount = br.ReadInt32();
                if (positionCount < 9 || positionCount > 100_000_000 || positionCount % 3 != 0)
                {
                    throw new InvalidDataException("Invalid cached occluder vertex data.");
                }

                var positions = new float[positionCount];
                for (int i = 0; i < positions.Length; i++)
                {
                    positions[i] = br.ReadSingle();
                }

                int occluderIndexCount = br.ReadInt32();
                if (occluderIndexCount < 3 || occluderIndexCount > 100_000_000 || occluderIndexCount % 3 != 0)
                {
                    throw new InvalidDataException("Invalid cached occluder index data.");
                }

                var occluderIndices = new int[occluderIndexCount];
                for (int i = 0; i < occluderIndices.Length; i++)
                {
                    occluderIndices[i] = br.ReadInt32();
                }

                occluder = new Scene3DOccluderMesh(positions, occluderIndices);
            }

            return new Scene3DMeshGeometryPayload
            {
                InterleavedPosNormUv = vertices,
                Uv1 = uv1,
                Indices = indices,
                OccluderMesh = occluder
            };
        }

        private static int ReadStringIndex(BinaryReader br, bool useIntStringIndices) =>
            useIntStringIndices ? br.ReadInt32() : br.ReadInt16();

        private static void WriteLightProbeProxyVolumes(
            BinaryWriter bw,
            IReadOnlyList<Scene3DLightProbeProxyVolumeInfo>? volumes,
            Func<string?, int> internFileName)
        {
            int count = volumes?.Count ?? 0;
            bw.Write(count);
            if (volumes == null || count == 0) return;
            for (int i = 0; i < count; i++)
            {
                var v = volumes[i];
                bw.Write(v.GameObjectPathId);
                bw.Write(internFileName(v.SourceFileName));
                bw.Write(v.BoundingBoxMode);
                WriteVec3(bw, v.Origin);
                WriteVec3(bw, v.Size);
                WriteMat4(bw, v.WorldToLocal);
                bw.Write(v.ProbePositionMode);
                bw.Write(v.ResolutionX);
                bw.Write(v.ResolutionY);
                bw.Write(v.ResolutionZ);
                bw.Write(v.RefreshMode);
                bw.Write(v.DataFormat);
            }
        }

        private static Scene3DLightProbeProxyVolumeInfo[] ReadLightProbeProxyVolumes(
            BinaryReader br,
            string[] fileNames,
            bool useIntStringIndices)
        {
            int count = br.ReadInt32();
            if (count == 0) return Array.Empty<Scene3DLightProbeProxyVolumeInfo>();
            int minBytes = useIntStringIndices ? 128 : 126;
            if (count < 0 || (long)count * minBytes > br.BaseStream.Length - br.BaseStream.Position)
                throw new InvalidDataException("Invalid light probe proxy volume count.");
            var result = new Scene3DLightProbeProxyVolumeInfo[count];
            for (int i = 0; i < count; i++)
            {
                long goPathId = br.ReadInt64();
                int sfIdx = ReadStringIndex(br, useIntStringIndices);
                string sfName = (sfIdx >= 0 && sfIdx < fileNames.Length) ? fileNames[sfIdx] : string.Empty;
                int boundingBoxMode = br.ReadInt32();
                var origin = ReadVec3(br);
                var size = ReadVec3(br);
                var worldToLocal = ReadMat4(br);
                int probePositionMode = br.ReadInt32();
                int resX = br.ReadInt32();
                int resY = br.ReadInt32();
                int resZ = br.ReadInt32();
                int refreshMode = br.ReadInt32();
                int dataFormat = br.ReadInt32();
                result[i] = new Scene3DLightProbeProxyVolumeInfo(
                    goPathId, sfName, boundingBoxMode, origin, size, worldToLocal,
                    probePositionMode, resX, resY, resZ, refreshMode, dataFormat);
            }
            return result;
        }

        private static void WriteHighlightEffects(BinaryWriter bw, IReadOnlyList<Scene3DHighlightEffectInfo> effects,
            Func<string?, int> internFileName)
        {
            bw.Write(effects.Count);
            foreach (var effect in effects)
            {
                WriteAssetRef(bw, effect.Source, internFileName);
                WriteAssetRef(bw, effect.Owner, internFileName);
                bw.Write(effect.Name);
                bw.Write(effect.Enabled);
                bw.Write(effect.ActiveInHierarchy);
                bw.Write(effect.Highlighted);
                bw.Write(effect.Ignore);
                bw.Write(effect.CamerasLayerMask);
                bw.Write(effect.SubMeshMask);
                bw.Write(effect.ConstantWidth);
                bw.Write(effect.CullBackFaces);
                bw.Write(effect.AlphaCutOff);
                bw.Write(effect.Outline);
                bw.Write(effect.OutlineWidth);
                WriteVec4(bw, effect.OutlineColor);
                bw.Write(effect.OutlineQuality);
                bw.Write(effect.OutlineVisibility);
                bw.Write(effect.Glow);
                bw.Write(effect.GlowWidth);
                WriteVec4(bw, effect.GlowColor);
                bw.Write(effect.GlowQuality);
                bw.Write(effect.GlowVisibility);
                bw.Write(effect.GlowBlendMode);
                bw.Write(effect.GlowMagicNumber1);
                bw.Write(effect.GlowMagicNumber2);
                bw.Write(effect.InnerGlow);
                bw.Write(effect.InnerGlowWidth);
                WriteVec4(bw, effect.InnerGlowColor);
                bw.Write(effect.Overlay);
                WriteVec4(bw, effect.OverlayColor);
                bw.Write(effect.GlowPasses.Count);
                foreach (var pass in effect.GlowPasses)
                {
                    bw.Write(pass.Offset);
                    bw.Write(pass.Alpha);
                    WriteVec4(bw, pass.Color);
                }
                bw.Write(effect.Targets.Count);
                foreach (var target in effect.Targets)
                    WriteAssetRef(bw, target, internFileName);
            }
        }

        private static Scene3DHighlightEffectInfo[] ReadHighlightEffects(BinaryReader br, string[] fileNames, bool useIntStringIndices)
        {
            int refBytes = (useIntStringIndices ? sizeof(int) : sizeof(ushort)) + sizeof(long) + sizeof(byte);
            int effects = ReadLength(2 * refBytes + sizeof(byte) + 6 * sizeof(bool) + 9 * sizeof(int) + 26 * sizeof(float));
            if (effects == 0) return [];
            var result = new Scene3DHighlightEffectInfo[effects];
            for (int i = 0; i < result.Length; i++)
            {
                result[i] = new Scene3DHighlightEffectInfo
                {
                    Source = ReadAssetRef(br, fileNames, useIntStringIndices),
                    Owner = ReadAssetRef(br, fileNames, useIntStringIndices),
                    Name = br.ReadString(),
                    Enabled = br.ReadBoolean(),
                    ActiveInHierarchy = br.ReadBoolean(),
                    Highlighted = br.ReadBoolean(),
                    Ignore = br.ReadBoolean(),
                    CamerasLayerMask = br.ReadUInt32(),
                    SubMeshMask = br.ReadInt32(),
                    ConstantWidth = br.ReadBoolean(),
                    CullBackFaces = br.ReadBoolean(),
                    AlphaCutOff = br.ReadSingle(),
                    Outline = br.ReadSingle(),
                    OutlineWidth = br.ReadSingle(),
                    OutlineColor = ReadVec4(br),
                    OutlineQuality = br.ReadInt32(),
                    OutlineVisibility = br.ReadInt32(),
                    Glow = br.ReadSingle(),
                    GlowWidth = br.ReadSingle(),
                    GlowColor = ReadVec4(br),
                    GlowQuality = br.ReadInt32(),
                    GlowVisibility = br.ReadInt32(),
                    GlowBlendMode = br.ReadInt32(),
                    GlowMagicNumber1 = br.ReadSingle(),
                    GlowMagicNumber2 = br.ReadSingle(),
                    InnerGlow = br.ReadSingle(),
                    InnerGlowWidth = br.ReadSingle(),
                    InnerGlowColor = ReadVec4(br),
                    Overlay = br.ReadSingle(),
                    OverlayColor = ReadVec4(br),
                    GlowPasses = ReadPasses(),
                    Targets = ReadTargets()
                };
            }
            return result;

            int ReadLength(int minimumBytes)
            {
                int count = br.ReadInt32();
                if (count < 0 || (long)count * minimumBytes > br.BaseStream.Length - br.BaseStream.Position)
                    throw new InvalidDataException("Invalid highlight array length.");
                return count;
            }

            Scene3DHighlightGlowPass[] ReadPasses()
            {
                int count = ReadLength(6 * sizeof(float));
                if (count == 0) return [];
                var passes = new Scene3DHighlightGlowPass[count];
                for (int i = 0; i < count; i++)
                    passes[i] = new(br.ReadSingle(), br.ReadSingle(), ReadVec4(br));
                return passes;
            }

            Scene3DAssetRef[] ReadTargets()
            {
                int count = ReadLength(refBytes);
                if (count == 0) return [];
                var targets = new Scene3DAssetRef[count];
                for (int i = 0; i < count; i++)
                    targets[i] = ReadAssetRef(br, fileNames, useIntStringIndices);
                return targets;
            }
        }

        private static void WriteShadowSettingsInfo(BinaryWriter bw, Scene3DShadowSettingsInfo? settings)
        {
            bw.Write(settings != null);
            if (settings == null) return;
            bw.Write(settings.ShadowDistance);
            bw.Write(settings.CascadeCount);
            bw.Write(settings.Cascade2Split);
            WriteVec3(bw, settings.Cascade4Split);
            bw.Write(settings.CascadeBorder);
            bw.Write(settings.MainLightShadowResolution);
            bw.Write(settings.AdditionalLightShadowResolution);
            bw.Write(settings.SoftShadows);
            bw.Write(settings.SoftShadowQuality);
            bw.Write(settings.ShadowmaskMode);
            bw.Write(settings.IsOriginalData);
            bw.Write(settings.ShadowsEnabled);
        }

        private static Scene3DShadowSettingsInfo? ReadShadowSettingsInfo(BinaryReader br)
        {
            if (!br.ReadBoolean()) return null;
            return new Scene3DShadowSettingsInfo(
                ShadowDistance: br.ReadSingle(),
                CascadeCount: br.ReadInt32(),
                Cascade2Split: br.ReadSingle(),
                Cascade4Split: ReadVec3(br),
                CascadeBorder: br.ReadSingle(),
                MainLightShadowResolution: br.ReadInt32(),
                AdditionalLightShadowResolution: br.ReadInt32(),
                SoftShadows: br.ReadBoolean(),
                SoftShadowQuality: br.ReadInt32(),
                ShadowmaskMode: br.ReadInt32(),
                IsOriginalData: br.ReadBoolean())
            {
                ShadowsEnabled = br.ReadBoolean()
            };
        }

        private static void WriteLightingProvenance(BinaryWriter bw, Scene3DLightingProvenance? prov)
        {
            bw.Write(prov != null);
            if (prov == null) return;
            bw.Write((byte)prov.DirectLights);
            bw.Write(prov.StudioSunSubstituted);
            bw.Write(prov.HasApproximatedNonPunctualLights);
            bw.Write((byte)prov.Cookies);
            bw.Write((byte)prov.BakedMixedDedup);
            bw.Write((byte)prov.AmbientSh);
            bw.Write((byte)prov.LightProbes);
            bw.Write((byte)prov.LightProbeProxyVolumes);
            bw.Write((byte)prov.AdaptiveProbeVolumes);
            bw.Write((byte)prov.Lightmaps);
            bw.Write(prov.LightmapsDirectional);
            bw.Write((byte)prov.Shadowmask);
            bw.Write((byte)prov.ShadowSettings);
            bw.Write((byte)prov.CutoutShadowMaps);
            bw.Write(prov.Summary ?? string.Empty);
        }

        private static Scene3DLightingProvenance? ReadLightingProvenance(BinaryReader br)
        {
            if (!br.ReadBoolean()) return null;
            return new Scene3DLightingProvenance(
                DirectLights: ReadRequiredEnum<Scene3DLightingDataSource>(br, "direct lights provenance"),
                StudioSunSubstituted: br.ReadBoolean(),
                HasApproximatedNonPunctualLights: br.ReadBoolean(),
                Cookies: ReadRequiredEnum<Scene3DLightingDataSource>(br, "cookies provenance"),
                BakedMixedDedup: ReadRequiredEnum<Scene3DLightingDataSource>(br, "baked/mixed dedup provenance"),
                AmbientSh: ReadRequiredEnum<Scene3DLightingDataSource>(br, "ambient SH provenance"),
                LightProbes: ReadRequiredEnum<Scene3DLightingDataSource>(br, "light probes provenance"),
                LightProbeProxyVolumes: ReadRequiredEnum<Scene3DLightingDataSource>(br, "LPPV provenance"),
                AdaptiveProbeVolumes: ReadRequiredEnum<Scene3DLightingDataSource>(br, "APV provenance"),
                Lightmaps: ReadRequiredEnum<Scene3DLightingDataSource>(br, "lightmaps provenance"),
                LightmapsDirectional: br.ReadBoolean(),
                Shadowmask: ReadRequiredEnum<Scene3DLightingDataSource>(br, "shadowmask provenance"),
                ShadowSettings: ReadRequiredEnum<Scene3DLightingDataSource>(br, "shadow settings provenance"),
                CutoutShadowMaps: ReadRequiredEnum<Scene3DLightingDataSource>(br, "cutout shadow maps provenance"),
                Summary: br.ReadString());
        }

        private static void WriteAssetRef(BinaryWriter bw, Scene3DAssetRef assetRef, Func<string?, int> internFileName)
        {
            bw.Write(internFileName(assetRef.SourceFileName));
            bw.Write(assetRef.PathId);
            bw.Write(assetRef.AssetUniqueId ?? string.Empty);
        }

        private static Scene3DAssetRef ReadAssetRef(BinaryReader br, string[] fileNames, bool useIntStringIndices)
        {
            int sfIdx = ReadStringIndex(br, useIntStringIndices);
            long pathId = br.ReadInt64();
            string uniqueId = br.ReadString();
            string sfName = (sfIdx >= 0 && sfIdx < fileNames.Length) ? fileNames[sfIdx] : string.Empty;
            return new Scene3DAssetRef(sfName, pathId, uniqueId);
        }

        private static void WriteGroupSelectors(BinaryWriter bw, Scene3DNearestGroupSelector[] selectors)
        {
            bw.Write(selectors.Length);
            foreach (var selector in selectors)
            {
                WriteVec3(bw, selector.PlayerPositionUnity);
                bw.Write(selector.TargetsUnity.Length);
                foreach (var target in selector.TargetsUnity)
                {
                    bw.Write(target.HasValue);
                    if (target is { } position) WriteVec3(bw, position);
                }
            }
        }

        private static Scene3DNearestGroupSelector[] ReadGroupSelectors(BinaryReader br)
        {
            int count = br.ReadInt32();
            if (count < 0 || count > (br.BaseStream.Length - br.BaseStream.Position) / 16)
                throw new InvalidDataException("Invalid scene group selector count.");
            var selectors = new Scene3DNearestGroupSelector[count];
            for (int i = 0; i < count; i++)
            {
                var player = ReadVec3(br);
                int groups = br.ReadInt32();
                if (groups < 0 || groups > br.BaseStream.Length - br.BaseStream.Position)
                    throw new InvalidDataException("Invalid scene group count.");
                var targets = new System.Numerics.Vector3?[groups];
                for (int j = 0; j < groups; j++)
                    if (br.ReadBoolean()) targets[j] = ReadVec3(br);
                selectors[i] = new(player, targets);
            }
            return selectors;
        }

        private static void WriteGroups(BinaryWriter bw, Scene3DGroupMembership[] groups)
        {
            bw.Write(groups.Length);
            foreach (var group in groups)
            {
                bw.Write(group.Selector);
                bw.Write(group.Group);
            }
        }

        private static Scene3DGroupMembership[] ReadGroups(BinaryReader br)
        {
            int count = br.ReadInt32();
            if (count < 0 || count > (br.BaseStream.Length - br.BaseStream.Position) / 8)
                throw new InvalidDataException("Invalid scene group membership count.");
            if (count == 0) return [];
            var groups = new Scene3DGroupMembership[count];
            for (int i = 0; i < groups.Length; i++)
                groups[i] = new(br.ReadInt32(), br.ReadInt32());
            return groups;
        }

        private static int ReadSubsurfaceSampleBudget(BinaryReader reader)
        {
            int samples = reader.ReadInt32();
            return samples >= 0 ? samples : throw new InvalidDataException("Invalid HDRP subsurface sample budget.");
        }

        private static int ReadSupportedLitShaderMode(BinaryReader reader)
        {
            int mode = reader.ReadInt32();
            return mode is >= -1 and <= 2
                ? mode
                : throw new InvalidDataException($"Invalid HDRP supported lit shader mode ({mode}).");
        }

        private static SettingProvenance ReadProvenance(BinaryReader reader) =>
            ReadRequiredEnum<SettingProvenance>(reader, "setting provenance");

        private static TEnum ReadRequiredEnum<TEnum>(BinaryReader reader, string label) where TEnum : struct, Enum
        {
            byte raw = reader.ReadByte();
            var value = (TEnum)Enum.ToObject(typeof(TEnum), raw);
            if (!Enum.IsDefined(value))
                throw new InvalidDataException($"Invalid {label} value ({raw}).");
            return value;
        }

        private static void WriteNullableString(BinaryWriter bw, string? value)
        {
            bw.Write(value != null);
            if (value != null) bw.Write(value);
        }

        private static string? ReadNullableString(BinaryReader br) => br.ReadBoolean() ? br.ReadString() : null;

        private static void WriteStringList(BinaryWriter bw, IReadOnlyList<string>? values)
        {
            int count = values?.Count ?? 0;
            bw.Write(count);
            for (int i = 0; i < count; i++)
            {
                bw.Write(values![i] ?? string.Empty);
            }
        }

        private static string[] ReadStringList(BinaryReader br, string label)
        {
            int count = br.ReadInt32();
            if (count < 0 || count > br.BaseStream.Length - br.BaseStream.Position)
                throw new InvalidDataException($"Invalid {label} count.");
            if (count == 0) return Array.Empty<string>();
            var values = new string[count];
            for (int i = 0; i < count; i++)
            {
                values[i] = br.ReadString();
            }
            return values;
        }

        private static void WriteCameras(BinaryWriter bw, Scene3DCameraInfo[] cameras, Func<string?, int> internFileName)
        {
            bw.Write(cameras.Length);
            foreach (var camera in cameras)
            {
                bw.Write(camera.Source.SourceFileName);
                bw.Write(camera.Source.PathId);
                bw.Write(camera.Source.AssetUniqueId);
                bw.Write(camera.Name);
                bw.Write(camera.Renderer);
                WriteVec3(bw, camera.PositionRH);
                WriteVec3(bw, camera.ForwardRH);
                WriteVec3(bw, camera.UpRH);
                bw.Write(camera.NearClip);
                bw.Write(camera.FarClip);
                bw.Write(camera.FieldOfView);
                bw.Write(camera.OrthographicSize.HasValue);
                if (camera.OrthographicSize is { } size) bw.Write(size);
                bw.Write(camera.CullingMask);
                bw.Write(camera.IsActive);
                bw.Write(camera.IsMain);
                bw.Write(camera.IsOverlay);
                bw.Write(camera.Lens != null);
                if (camera.Lens is { } lens)
                {
                    bw.Write(lens.FocalLength);
                    bw.Write(lens.SensorSize.X);
                    bw.Write(lens.SensorSize.Y);
                    bw.Write(lens.Shift.X);
                    bw.Write(lens.Shift.Y);
                    bw.Write(lens.GateFit);
                    bw.Write(lens.Iso);
                    bw.Write(lens.ShutterSpeed);
                    bw.Write(lens.Aperture);
                    bw.Write(lens.HasPhysicalExposure);
                }
                WriteGrading(bw, camera.Grading);
                bw.Write(camera.Hdrp.HasValue);
                if (camera.Hdrp is { } hdCam)
                {
                    bw.Write((byte)hdCam.ClearColorMode);
                    WriteVec4(bw, hdCam.BackgroundColorHdr);
                    bw.Write(hdCam.VolumeLayerMask);
                    bw.Write(hdCam.VolumeAnchorOverrideUnity.HasValue);
                    if (hdCam.VolumeAnchorOverrideUnity is { } anchor) WriteVec3(bw, anchor);
                    bw.Write(hdCam.ProbeLayerMask);
                    bw.Write(hdCam.SubsurfaceSampleBudget);
                    bw.Write(hdCam.SupportedLitShaderMode);
                    bw.Write((byte)hdCam.Provenance);
                    bw.Write(hdCam.CameraLitShaderMode);
                    bw.Write(hdCam.CustomRenderingSettings);
                    bw.Write(hdCam.FrameSettingsOverride.HasValue);
                    if (hdCam.FrameSettingsOverride is { } frameOverride)
                    {
                        WriteHdrpFrameSettingsValue(bw, frameOverride);
                    }
                    bw.Write(hdCam.StopNaNs);
                    bw.Write(hdCam.AntialiasingMode);
                    bw.Write(hdCam.Dithering);
                    bw.Write(hdCam.ClearDepth);
                }
                bw.Write(camera.RendererIndex);
                bw.Write((byte)camera.RenderingPath);
                bw.Write(camera.RawUnityRenderingPath);
                bw.Write(camera.RenderPostProcessing);
                bw.Write(camera.RenderShadows);
                bw.Write(camera.AntialiasingMode);
                bw.Write(camera.AntialiasingQuality);
                WriteNullableBool(bw, camera.AllowHdr);
                WriteNullableBool(bw, camera.AllowMsaa);
                bw.Write(camera.ClearFlags);
                WriteVec4(bw, camera.BackgroundColor);
                WriteVec4(bw, camera.ViewportRect);
                bw.Write(camera.CameraDepth);
                bw.Write(camera.GameObjectLayer);
                bw.Write(camera.TargetDisplay);
                if (camera.OverlayStackCameras is { } overlayStack)
                {
                    bw.Write(true);
                    bw.Write(overlayStack.Count);
                    for (int s = 0; s < overlayStack.Count; s++)
                    {
                        WriteAssetRef(bw, overlayStack[s], internFileName);
                    }
                }
                else
                {
                    bw.Write(false);
                }
                bw.Write((byte)camera.SettingsProvenance);
            }
        }

        private static Scene3DCameraInfo[] ReadCameras(BinaryReader br, string[] fileNames, bool useIntStringIndices)
        {
            int count = br.ReadInt32();
            if (count < 0 || count > (br.BaseStream.Length - br.BaseStream.Position) / 64)
                throw new InvalidDataException("Invalid scene camera count.");
            var cameras = new Scene3DCameraInfo[count];
            for (int i = 0; i < count; i++)
            {
                var source = new Scene3DAssetRef(br.ReadString(), br.ReadInt64(), br.ReadString());
                string name = br.ReadString();
                string renderer = br.ReadString();
                var position = ReadVec3(br);
                var forward = ReadVec3(br);
                var up = ReadVec3(br);
                float near = br.ReadSingle(), far = br.ReadSingle(), fov = br.ReadSingle();
                float? size = br.ReadBoolean() ? br.ReadSingle() : null;
                uint mask = br.ReadUInt32();
                bool active = br.ReadBoolean(), main = br.ReadBoolean(), overlay = br.ReadBoolean();
                var lens = br.ReadBoolean()
                    ? new Scene3DPhysicalLens(
                        br.ReadSingle(),
                        new(br.ReadSingle(), br.ReadSingle()),
                        new(br.ReadSingle(), br.ReadSingle()),
                        br.ReadInt32())
                    {
                        Iso = br.ReadInt32(),
                        ShutterSpeed = br.ReadSingle(),
                        Aperture = br.ReadSingle(),
                        HasPhysicalExposure = br.ReadBoolean()
                    }
                    : null;
                var grading = ReadGrading(br);
                Scene3DHdrpCameraData? hdCam = null;
                if (br.ReadBoolean())
                {
                    byte clearByte = br.ReadByte();
                    if (!Enum.IsDefined((Scene3DHdrpClearColorMode)clearByte))
                        throw new InvalidDataException("Invalid HDRP camera clear color mode.");
                    var bgHdr = ReadVec4(br);
                    uint volMask = br.ReadUInt32();
                    System.Numerics.Vector3? anchor = br.ReadBoolean() ? ReadVec3(br) : null;
                    uint probeMask = br.ReadUInt32();
                    int sssBudget = ReadSubsurfaceSampleBudget(br);
                    int supportedLitMode = ReadSupportedLitShaderMode(br);
                    var provenance = ReadProvenance(br);
                    int cameraLitMode = ReadSupportedLitShaderMode(br);
                    bool customRenderingSettings = br.ReadBoolean();
                    Scene3DHdrpFrameSettings? frameOverride = br.ReadBoolean()
                        ? ReadHdrpFrameSettingsValue(br)
                        : null;
                    bool stopNaNs = br.ReadBoolean();
                    int aaMode = br.ReadInt32();
                    bool dithering = br.ReadBoolean();
                    bool clearDepth = br.ReadBoolean();
                    hdCam = new Scene3DHdrpCameraData(
                        (Scene3DHdrpClearColorMode)clearByte,
                        bgHdr,
                        volMask,
                        anchor,
                        probeMask,
                        sssBudget,
                        supportedLitMode,
                        provenance,
                        cameraLitMode,
                        customRenderingSettings)
                    {
                        FrameSettingsOverride = frameOverride,
                        StopNaNs = stopNaNs,
                        AntialiasingMode = aaMode,
                        Dithering = dithering,
                        ClearDepth = clearDepth
                    };
                }
                int rendererIndex = br.ReadInt32();
                var renderingPath = ReadRequiredEnum<RenderPathKind>(br, "camera rendering path");
                int rawUnityRenderingPath = br.ReadInt32();
                bool renderPostProcessing = br.ReadBoolean();
                bool renderShadows = br.ReadBoolean();
                int antialiasingMode = br.ReadInt32();
                int antialiasingQuality = br.ReadInt32();
                bool? allowHdr = ReadNullableBool(br);
                bool? allowMsaa = ReadNullableBool(br);
                uint clearFlags = br.ReadUInt32();
                var backgroundColor = ReadVec4(br);
                var viewportRect = ReadVec4(br);
                float cameraDepth = br.ReadSingle();
                int gameObjectLayer = br.ReadInt32();
                int targetDisplay = br.ReadInt32();
                Scene3DAssetRef[]? overlayStack = null;
                if (br.ReadBoolean())
                {
                    int overlayCount = br.ReadInt32();
                    int minRefBytes = useIntStringIndices ? 13 : 11;
                    if (overlayCount < 0 || (long)overlayCount * minRefBytes > br.BaseStream.Length - br.BaseStream.Position)
                        throw new InvalidDataException("Invalid camera overlay stack count.");
                    overlayStack = overlayCount == 0 ? Array.Empty<Scene3DAssetRef>() : new Scene3DAssetRef[overlayCount];
                    for (int s = 0; s < overlayCount; s++)
                    {
                        overlayStack[s] = ReadAssetRef(br, fileNames, useIntStringIndices);
                    }
                }
                var settingsProvenance = ReadProvenance(br);
                cameras[i] = new(source, name, position, forward, up, near, far, fov, size, mask, active, main, overlay, lens, grading)
                {
                    Renderer = renderer,
                    Hdrp = hdCam,
                    RendererIndex = rendererIndex,
                    RenderingPath = renderingPath,
                    RawUnityRenderingPath = rawUnityRenderingPath,
                    RenderPostProcessing = renderPostProcessing,
                    RenderShadows = renderShadows,
                    AntialiasingMode = antialiasingMode,
                    AntialiasingQuality = antialiasingQuality,
                    AllowHdr = allowHdr,
                    AllowMsaa = allowMsaa,
                    ClearFlags = clearFlags,
                    BackgroundColor = backgroundColor,
                    ViewportRect = viewportRect,
                    CameraDepth = cameraDepth,
                    GameObjectLayer = gameObjectLayer,
                    TargetDisplay = targetDisplay,
                    OverlayStackCameras = overlayStack,
                    SettingsProvenance = settingsProvenance
                };
            }
            return cameras;
        }

        private static void WriteGrading(BinaryWriter bw, Scene3DCameraGrading? grading)
        {
            bw.Write(grading.HasValue);
            if (grading is not { } value) return;
            bw.Write(value.LayerMask);
            bw.Write(value.TriggerUnity.HasValue);
            if (value.TriggerUnity is { } trigger) WriteVec3(bw, trigger);
        }

        private static Scene3DCameraGrading? ReadGrading(BinaryReader br)
        {
            if (!br.ReadBoolean()) return null;
            return new(br.ReadUInt32(), br.ReadBoolean() ? ReadVec3(br) : null);
        }

        private static void WriteUrpRendererFeatures(
            BinaryWriter bw,
            IReadOnlyList<Scene3DRendererFeatureDescriptor> features,
            Func<string?, int> internFileName)
        {
            bw.Write(features.Count);
            for (int i = 0; i < features.Count; i++)
            {
                var feature = features[i];
                bw.Write(feature.Name);
                bw.Write(feature.ClassName);
                bw.Write(feature.AssemblyName);
                bw.Write((byte)feature.Kind);
                bw.Write(feature.IsActive);
                bw.Write(feature.RenderPassEvent);
                bw.Write(feature.OrderIndex);
                bw.Write((byte)feature.SupportKind);
                bw.Write(feature.Detail);
                bw.Write(feature.LayerMask);
                bw.Write(feature.RenderQueueType);
                bw.Write(feature.OverrideDepthState);
                bw.Write(feature.WriteDepth);
                bw.Write(feature.DepthCompareFunction);
                bw.Write(feature.OverrideStencil);
                bw.Write(feature.StencilRef);
                bw.Write(feature.FullScreenRequirements);
                bw.Write(feature.OverrideMaterial != default);
                if (feature.OverrideMaterial != default)
                    WriteAssetRef(bw, feature.OverrideMaterial, internFileName);
                bw.Write(feature.FullScreenPassIndex);
            }
        }

        private static Scene3DRendererFeatureDescriptor[] ReadUrpRendererFeatures(
            BinaryReader br,
            string[] fileNames,
            bool useIntStringIndices)
        {
            int count = br.ReadInt32();
            if (count == 0) return Array.Empty<Scene3DRendererFeatureDescriptor>();
            // Four string length prefixes, two enums, five flags and eight 32-bit fields.
            const int minimumFeatureBytes = 4 + 2 * sizeof(byte) + 5 * sizeof(bool) + 8 * sizeof(int);
            if (count < 0 || (long)count * minimumFeatureBytes > br.BaseStream.Length - br.BaseStream.Position)
                throw new InvalidDataException("Invalid URP renderer feature count.");

            var features = new Scene3DRendererFeatureDescriptor[count];
            for (int i = 0; i < count; i++)
            {
                features[i] = new Scene3DRendererFeatureDescriptor(
                    Name: br.ReadString(),
                    ClassName: br.ReadString(),
                    AssemblyName: br.ReadString(),
                    Kind: ReadRequiredEnum<Scene3DUrpFeatureKind>(br, "URP renderer feature kind"),
                    IsActive: br.ReadBoolean(),
                    RenderPassEvent: br.ReadInt32(),
                    OrderIndex: br.ReadInt32(),
                    SupportKind: ReadRequiredEnum<Scene3DRendererFeatureSupportKind>(br, "URP renderer feature support kind"),
                    Detail: br.ReadString(),
                    LayerMask: br.ReadUInt32(),
                    RenderQueueType: br.ReadInt32(),
                    OverrideDepthState: br.ReadBoolean(),
                    WriteDepth: br.ReadBoolean(),
                    DepthCompareFunction: br.ReadInt32(),
                    OverrideStencil: br.ReadBoolean(),
                    StencilRef: br.ReadInt32(),
                    FullScreenRequirements: br.ReadInt32(),
                    OverrideMaterial: br.ReadBoolean() ? ReadAssetRef(br, fileNames, useIntStringIndices) : default,
                    FullScreenPassIndex: br.ReadInt32());
            }
            return features;
        }

        private static void WriteUrpSettingsValue(
            BinaryWriter bw,
            in Scene3DUrpRendererSettings urp,
            Func<string?, int> internFileName)
        {
            bw.Write(urp.RenderingMode);
            bw.Write(urp.DecalTechnique);
            bw.Write(urp.DBufferSurfaceData);
            bw.Write(urp.DecalLayers);
            bw.Write(urp.DecalNormalBlend);
            bw.Write(urp.DecalMaxDrawDistance);
            bw.Write(urp.SsaoEnabled);
            bw.Write(urp.SsaoIntensity);
            bw.Write(urp.SsaoRadius);
            bw.Write(urp.SsaoDirectLightingStrength);
            bw.Write(urp.ReflectionProbeBlending);
            bw.Write(urp.ReflectionProbeBoxProjection);
            bw.Write(urp.ReflectionProbeAtlas);
            bw.Write((byte)urp.Provenance);
            bw.Write(urp.ScreenSpaceShadowsEnabled);
            bw.Write(urp.SsaoAfterOpaque);
            bw.Write(urp.SsaoSource);
            bw.Write(urp.SsaoDownsample);
            bw.Write(urp.SsaoSampleCount);
            bw.Write(urp.UrpGeneration);
            bw.Write(urp.RendererFeatures != null);
            if (urp.RendererFeatures is { } features)
                WriteUrpRendererFeatures(bw, features, internFileName);
        }

        private static Scene3DUrpRendererSettings ReadUrpSettingsValue(
            BinaryReader br, string[] fileNames, bool useIntStringIndices)
        {
            int renderingMode = br.ReadInt32();
            int decalTechnique = br.ReadInt32();
            int dBufferSurfaceData = br.ReadInt32();
            bool decalLayers = br.ReadBoolean();
            int decalNormalBlend = br.ReadInt32();
            float decalMaxDrawDistance = br.ReadSingle();
            bool ssaoEnabled = br.ReadBoolean();
            float ssaoIntensity = br.ReadSingle();
            float ssaoRadius = br.ReadSingle();
            float ssaoDirectLightingStrength = br.ReadSingle();
            bool reflectionProbeBlending = br.ReadBoolean();
            bool reflectionProbeBoxProjection = br.ReadBoolean();
            bool reflectionProbeAtlas = br.ReadBoolean();
            var provenance = ReadProvenance(br);
            if (renderingMode is < 0 or > 3
                || decalTechnique is < 0 or > 2
                || dBufferSurfaceData is < 0 or > 2
                || decalNormalBlend is < 0 or > 2)
            {
                throw new InvalidDataException("Invalid URP renderer settings layout.");
            }
            return new Scene3DUrpRendererSettings(
                RenderingMode: renderingMode,
                DecalTechnique: decalTechnique,
                DBufferSurfaceData: dBufferSurfaceData,
                DecalLayers: decalLayers,
                DecalNormalBlend: decalNormalBlend,
                DecalMaxDrawDistance: decalMaxDrawDistance,
                SsaoEnabled: ssaoEnabled,
                SsaoIntensity: ssaoIntensity,
                SsaoRadius: ssaoRadius,
                SsaoDirectLightingStrength: ssaoDirectLightingStrength,
                ReflectionProbeBlending: reflectionProbeBlending,
                ReflectionProbeBoxProjection: reflectionProbeBoxProjection,
                ReflectionProbeAtlas: reflectionProbeAtlas,
                Provenance: provenance)
            {
                ScreenSpaceShadowsEnabled = br.ReadBoolean(),
                SsaoAfterOpaque = br.ReadBoolean(),
                SsaoSource = br.ReadInt32(),
                SsaoDownsample = br.ReadBoolean(),
                SsaoSampleCount = br.ReadInt32(),
                UrpGeneration = br.ReadInt32(),
                RendererFeatures = br.ReadBoolean() ? ReadUrpRendererFeatures(br, fileNames, useIntStringIndices) : null
            };
        }

        private static void WriteUrpSettings(
            BinaryWriter bw, Scene3DUrpRendererSettings? settings, Func<string?, int> internFileName)
        {
            bw.Write(settings.HasValue);
            if (settings is { } urp) WriteUrpSettingsValue(bw, urp, internFileName);
        }

        private static Scene3DUrpRendererSettings? ReadUrpSettings(
            BinaryReader br, string[] fileNames, bool useIntStringIndices) =>
            br.ReadBoolean() ? ReadUrpSettingsValue(br, fileNames, useIntStringIndices) : null;

        private static void WriteUrpRenderersByIndex(
            BinaryWriter bw,
            IReadOnlyDictionary<int, Scene3DUrpRendererSettings>? map,
            Func<string?, int> internFileName)
        {
            bw.Write(map != null);
            if (map == null) return;
            bw.Write(map.Count);
            foreach (var (index, settings) in map)
            {
                bw.Write(index);
                WriteUrpSettingsValue(bw, settings, internFileName);
            }
        }

        private static Dictionary<int, Scene3DUrpRendererSettings>? ReadUrpRenderersByIndex(
            BinaryReader br, string[] fileNames, bool useIntStringIndices)
        {
            if (!br.ReadBoolean()) return null;
            int count = br.ReadInt32();
            if (count < 0 || (long)count * 40 > br.BaseStream.Length - br.BaseStream.Position)
                throw new InvalidDataException("Invalid URP renderer settings map count.");
            var result = new Dictionary<int, Scene3DUrpRendererSettings>(count);
            for (int i = 0; i < count; i++)
            {
                int index = br.ReadInt32();
                var settings = ReadUrpSettingsValue(br, fileNames, useIntStringIndices);
                if (!result.TryAdd(index, settings))
                    throw new InvalidDataException("Duplicate URP renderer settings index.");
            }
            return result;
        }

        private static void WriteRendererNamesByIndex(
            BinaryWriter bw,
            IReadOnlyDictionary<int, string>? map)
        {
            bw.Write(map != null);
            if (map == null) return;
            bw.Write(map.Count);
            foreach (var (index, name) in map)
            {
                bw.Write(index);
                bw.Write(name ?? string.Empty);
            }
        }

        private static Dictionary<int, string>? ReadRendererNamesByIndex(BinaryReader br)
        {
            if (!br.ReadBoolean()) return null;
            int count = br.ReadInt32();
            if (count < 0 || (long)count * 5 > br.BaseStream.Length - br.BaseStream.Position)
                throw new InvalidDataException("Invalid renderer name map count.");
            var result = new Dictionary<int, string>(count);
            for (int i = 0; i < count; i++)
            {
                int index = br.ReadInt32();
                string name = br.ReadString();
                if (!result.TryAdd(index, name))
                    throw new InvalidDataException("Duplicate renderer name index.");
            }
            return result;
        }

        private static void WritePipelineDescriptor(BinaryWriter bw, RenderPipelineDescriptor? descriptor)
        {
            bw.Write(descriptor != null);
            if (descriptor == null) return;

            bw.Write((byte)descriptor.Family);
            bw.Write(descriptor.DisplayName ?? string.Empty);
            bw.Write(descriptor.Generation ?? string.Empty);
            bw.Write((byte)descriptor.RenderingPath);
            bw.Write(descriptor.ColorSpace ?? string.Empty);
            bw.Write((int)descriptor.Platform);
            bw.Write((byte)descriptor.GraphicsTier);
            bw.Write(descriptor.ActiveQualityLevelIndex);
            bw.Write(descriptor.ActiveQualityLevelName ?? string.Empty);
            bw.Write(descriptor.QualityOverrideActive);
            WriteNullableString(bw, descriptor.PipelineAssetName);
            WriteNullableString(bw, descriptor.PipelineScriptClassName);
            WriteNullableString(bw, descriptor.GlobalSettingsName);
            WriteNullableString(bw, descriptor.DefaultVolumeProfileName);
            bw.Write(descriptor.DefaultRendererIndex);

            var renderers = descriptor.Renderers;
            bw.Write(renderers.Count);
            for (int i = 0; i < renderers.Count; i++)
            {
                var r = renderers[i];
                bw.Write(r.Index);
                bw.Write(r.Name ?? string.Empty);
                bw.Write(r.ScriptClassName ?? string.Empty);
                bw.Write((byte)r.RenderingPath);
                bw.Write(r.Is2D);
                bw.Write(r.DecalsEnabled);
                bw.Write(r.DecalTechnique);
                bw.Write(r.SsaoEnabled);
                bw.Write(r.AccurateGbufferNormals);
                bw.Write(r.IntermediateTextureMode);
                WriteStringList(bw, r.FeatureClassNames);
                bw.Write((byte)r.Provenance);
            }

            var qualityLevels = descriptor.QualityLevels;
            bw.Write(qualityLevels.Count);
            for (int i = 0; i < qualityLevels.Count; i++)
            {
                var q = qualityLevels[i];
                bw.Write(q.Index);
                bw.Write(q.Name ?? string.Empty);
                bw.Write(q.HasCustomRenderPipeline);
                WriteNullableString(bw, q.CustomRenderPipelineName);
                bw.Write(q.PixelLightCount);
                bw.Write(q.Shadows);
                bw.Write(q.ShadowResolution);
                bw.Write(q.ShadowCascades);
                bw.Write(q.ShadowDistance);
                bw.Write(q.AntiAliasing);
                bw.Write(q.LodBias);
                bw.Write(q.MaximumLodLevel);
                bw.Write((byte)q.Provenance);
            }

            var graphicsTiers = descriptor.GraphicsTiers;
            bw.Write(graphicsTiers.Count);
            for (int i = 0; i < graphicsTiers.Count; i++)
            {
                var t = graphicsTiers[i];
                bw.Write((int)t.Platform);
                bw.Write((byte)t.Tier);
                bw.Write((byte)t.RenderingPath);
                bw.Write(t.UseHdr);
                bw.Write(t.UseCascadedShadowMaps);
                bw.Write(t.UseReflectionProbeBlending);
                bw.Write(t.UseReflectionProbeBoxProjection);
                bw.Write((byte)t.Provenance);
            }

            WriteStringList(bw, descriptor.RecoveredCustomFeatures);

            var conflicts = descriptor.Conflicts;
            bw.Write(conflicts.Count);
            for (int i = 0; i < conflicts.Count; i++)
            {
                var c = conflicts[i];
                bw.Write(c.Category ?? string.Empty);
                bw.Write(c.Message ?? string.Empty);
                WriteNullableString(bw, c.ChosenSource);
                WriteNullableString(bw, c.IgnoredSource);
            }

            WriteStringList(bw, descriptor.Diagnostics);
            WriteStringList(bw, descriptor.SignatureFiles);
        }

        private static RenderPipelineDescriptor? ReadPipelineDescriptor(BinaryReader br)
        {
            if (!br.ReadBoolean()) return null;

            var family = ReadRequiredEnum<RenderPipelineFamily>(br, "render pipeline family");
            string displayName = br.ReadString();
            string generation = br.ReadString();
            var renderingPath = ReadRequiredEnum<RenderPathKind>(br, "render pipeline path");
            string colorSpace = br.ReadString();
            var platform = (BuildTarget)br.ReadInt32();
            var graphicsTier = ReadRequiredEnum<GraphicsTierLevel>(br, "graphics tier");
            int activeQualityLevelIndex = br.ReadInt32();
            string activeQualityLevelName = br.ReadString();
            bool qualityOverrideActive = br.ReadBoolean();
            string? pipelineAssetName = ReadNullableString(br);
            string? pipelineScriptClassName = ReadNullableString(br);
            string? globalSettingsName = ReadNullableString(br);
            string? defaultVolumeProfileName = ReadNullableString(br);
            int defaultRendererIndex = br.ReadInt32();

            int rendererCount = br.ReadInt32();
            if (rendererCount < 0 || (long)rendererCount * 21 > br.BaseStream.Length - br.BaseStream.Position)
                throw new InvalidDataException("Invalid render pipeline renderer count.");
            var renderers = rendererCount == 0
                ? Array.Empty<ResolvedRendererDescriptor>()
                : new ResolvedRendererDescriptor[rendererCount];
            for (int i = 0; i < rendererCount; i++)
            {
                int index = br.ReadInt32();
                string name = br.ReadString();
                string scriptClass = br.ReadString();
                var rendererPath = ReadRequiredEnum<RenderPathKind>(br, "renderer path");
                bool is2D = br.ReadBoolean();
                bool decalsEnabled = br.ReadBoolean();
                int decalTechnique = br.ReadInt32();
                bool ssaoEnabled = br.ReadBoolean();
                bool accurateGbufferNormals = br.ReadBoolean();
                bool intermediateTextureMode = br.ReadBoolean();
                var features = ReadStringList(br, "renderer feature list");
                var prov = ReadProvenance(br);
                renderers[i] = new ResolvedRendererDescriptor(
                    index,
                    name,
                    scriptClass,
                    rendererPath,
                    is2D,
                    decalsEnabled,
                    decalTechnique,
                    ssaoEnabled,
                    accurateGbufferNormals,
                    intermediateTextureMode,
                    features,
                    prov);
            }

            int qualityCount = br.ReadInt32();
            if (qualityCount < 0 || (long)qualityCount * 40 > br.BaseStream.Length - br.BaseStream.Position)
                throw new InvalidDataException("Invalid render pipeline quality level count.");
            var qualityLevels = qualityCount == 0
                ? Array.Empty<ResolvedQualityLevelInfo>()
                : new ResolvedQualityLevelInfo[qualityCount];
            for (int i = 0; i < qualityCount; i++)
            {
                qualityLevels[i] = new ResolvedQualityLevelInfo(
                    Index: br.ReadInt32(),
                    Name: br.ReadString(),
                    HasCustomRenderPipeline: br.ReadBoolean(),
                    CustomRenderPipelineName: ReadNullableString(br),
                    PixelLightCount: br.ReadInt32(),
                    Shadows: br.ReadInt32(),
                    ShadowResolution: br.ReadInt32(),
                    ShadowCascades: br.ReadInt32(),
                    ShadowDistance: br.ReadSingle(),
                    AntiAliasing: br.ReadInt32(),
                    LodBias: br.ReadSingle(),
                    MaximumLodLevel: br.ReadInt32(),
                    Provenance: ReadProvenance(br));
            }

            int tierCount = br.ReadInt32();
            if (tierCount < 0 || (long)tierCount * 11 > br.BaseStream.Length - br.BaseStream.Position)
                throw new InvalidDataException("Invalid render pipeline graphics tier count.");
            var graphicsTiers = tierCount == 0
                ? Array.Empty<ResolvedGraphicsTierInfo>()
                : new ResolvedGraphicsTierInfo[tierCount];
            for (int i = 0; i < tierCount; i++)
            {
                graphicsTiers[i] = new ResolvedGraphicsTierInfo(
                    Platform: (BuildTarget)br.ReadInt32(),
                    Tier: ReadRequiredEnum<GraphicsTierLevel>(br, "graphics tier entry"),
                    RenderingPath: ReadRequiredEnum<RenderPathKind>(br, "graphics tier rendering path"),
                    UseHdr: br.ReadBoolean(),
                    UseCascadedShadowMaps: br.ReadBoolean(),
                    UseReflectionProbeBlending: br.ReadBoolean(),
                    UseReflectionProbeBoxProjection: br.ReadBoolean(),
                    Provenance: ReadProvenance(br));
            }

            var recoveredCustomFeatures = ReadStringList(br, "recovered custom features");

            int conflictCount = br.ReadInt32();
            if (conflictCount < 0 || (long)conflictCount * 4 > br.BaseStream.Length - br.BaseStream.Position)
                throw new InvalidDataException("Invalid render pipeline conflict count.");
            var conflicts = conflictCount == 0
                ? Array.Empty<ResolvedPipelineConflict>()
                : new ResolvedPipelineConflict[conflictCount];
            for (int i = 0; i < conflictCount; i++)
            {
                conflicts[i] = new ResolvedPipelineConflict(
                    Category: br.ReadString(),
                    Message: br.ReadString(),
                    ChosenSource: ReadNullableString(br),
                    IgnoredSource: ReadNullableString(br));
            }

            var diagnostics = ReadStringList(br, "render pipeline diagnostics");
            var signatureFiles = ReadStringList(br, "render pipeline signature files");

            return new RenderPipelineDescriptor
            {
                Family = family,
                DisplayName = displayName,
                Generation = generation,
                RenderingPath = renderingPath,
                ColorSpace = colorSpace,
                Platform = platform,
                GraphicsTier = graphicsTier,
                ActiveQualityLevelIndex = activeQualityLevelIndex,
                ActiveQualityLevelName = activeQualityLevelName,
                QualityOverrideActive = qualityOverrideActive,
                PipelineAssetName = pipelineAssetName,
                PipelineScriptClassName = pipelineScriptClassName,
                GlobalSettingsName = globalSettingsName,
                DefaultVolumeProfileName = defaultVolumeProfileName,
                DefaultRendererIndex = defaultRendererIndex,
                Renderers = renderers,
                QualityLevels = qualityLevels,
                GraphicsTiers = graphicsTiers,
                RecoveredCustomFeatures = recoveredCustomFeatures,
                Conflicts = conflicts,
                Diagnostics = diagnostics,
                SignatureFiles = signatureFiles
            };
        }

        private static void WriteCameraVolumes(BinaryWriter bw, Scene3DCameraVolumeStack? stack)
        {
            bw.Write(stack != null);
            if (stack == null) return;
            bw.Write(stack.HdrGrading);
            WriteNullableString(bw, stack.PipelineFamilyName);
            bw.Write(stack.PipelineMajorVersion);
            bw.Write(stack.PipelineMinorVersion);
            WriteGrading(bw, stack.InspectionGrading);
            bw.Write(stack.DefaultProfile != null);
            if (stack.DefaultProfile is { } defaultProfile)
            {
                WriteColorVolume(bw, defaultProfile);
            }
            bw.Write(stack.Volumes.Count);
            foreach (var volume in stack.Volumes)
            {
                WriteColorVolume(bw, volume);
            }
        }

        private static void WriteColorVolume(BinaryWriter bw, Scene3DColorVolume volume)
        {
            bw.Write(volume.Layer);
            WriteGroups(bw, volume.Groups);
            bw.Write(volume.Weight);
            bw.Write(volume.BlendDistance);
            WriteNullableFloat(bw, volume.PostExposure);
            WriteNullableFloat(bw, volume.Contrast);
            WriteNullableFloat(bw, volume.Saturation);
            bw.Write(volume.Tonemapping is { } mode ? (int)mode : -1);
            bw.Write(volume.Colliders?.Length ?? -1);
            if (volume.Colliders != null)
            {
                foreach (var collider in volume.Colliders) WriteCollider(bw, collider);
            }

            byte extFlags = 0;
            if (volume.ColorFilter.HasValue) extFlags |= 1 << 0;
            if (volume.HueShift.HasValue) extFlags |= 1 << 1;
            if (volume.Bloom != null) extFlags |= 1 << 2;
            if (volume.Vignette != null) extFlags |= 1 << 3;
            if (volume.WhiteBalance != null) extFlags |= 1 << 4;
            if (volume.LiftGammaGain != null) extFlags |= 1 << 5;
            if (volume.ShadowsMidtonesHighlights != null) extFlags |= 1 << 6;
            bw.Write(extFlags);

            if (volume.ColorFilter is { } colorFilter) WriteVec3(bw, colorFilter);
            if (volume.HueShift is { } hueShift) bw.Write(hueShift);
            if (volume.Bloom is { } bloom)
            {
                WriteNullableBool(bw, bloom.Enabled);
                WriteNullableFloat(bw, bloom.Threshold);
                WriteNullableFloat(bw, bloom.Intensity);
                WriteNullableFloat(bw, bloom.Scatter);
                WriteNullableFloat(bw, bloom.Clamp);
                WriteNullableVec3(bw, bloom.TintLinear);
            }
            if (volume.Vignette is { } vignette)
            {
                WriteNullableBool(bw, vignette.Enabled);
                WriteNullableVec3(bw, vignette.ColorLinear);
                WriteNullableVec2(bw, vignette.Center);
                WriteNullableFloat(bw, vignette.Intensity);
                WriteNullableFloat(bw, vignette.Smoothness);
                WriteNullableBool(bw, vignette.Rounded);
            }
            if (volume.WhiteBalance is { } wb)
            {
                WriteNullableFloat(bw, wb.Temperature);
                WriteNullableFloat(bw, wb.Tint);
            }
            if (volume.LiftGammaGain is { } lgg)
            {
                WriteNullableVec4(bw, lgg.Lift);
                WriteNullableVec4(bw, lgg.Gamma);
                WriteNullableVec4(bw, lgg.Gain);
            }
            if (volume.ShadowsMidtonesHighlights is { } smh)
            {
                WriteNullableVec4(bw, smh.Shadows);
                WriteNullableVec4(bw, smh.Midtones);
                WriteNullableVec4(bw, smh.Highlights);
                WriteNullableFloat(bw, smh.ShadowsStart);
                WriteNullableFloat(bw, smh.ShadowsEnd);
                WriteNullableFloat(bw, smh.HighlightsStart);
                WriteNullableFloat(bw, smh.HighlightsEnd);
            }
        }

        private static Scene3DCameraVolumeStack? ReadCameraVolumes(BinaryReader br)
        {
            if (!br.ReadBoolean()) return null;
            bool hdr = br.ReadBoolean();
            string? pipelineFamilyName = ReadNullableString(br);
            int pipelineMajorVersion = br.ReadInt32();
            int pipelineMinorVersion = br.ReadInt32();
            var grading = ReadGrading(br);
            Scene3DColorVolume? defaultProfile = br.ReadBoolean() ? ReadColorVolume(br) : null;
            int count = br.ReadInt32();
            if (count < 0 || count > (br.BaseStream.Length - br.BaseStream.Position) / 24)
                throw new InvalidDataException("Invalid scene volume count.");
            var volumes = new Scene3DColorVolume[count];
            for (int i = 0; i < count; i++)
            {
                volumes[i] = ReadColorVolume(br);
            }
            return new(hdr, grading, volumes)
            {
                DefaultProfile = defaultProfile,
                PipelineFamilyName = pipelineFamilyName,
                PipelineMajorVersion = pipelineMajorVersion,
                PipelineMinorVersion = pipelineMinorVersion
            };
        }

        private static Scene3DColorVolume ReadColorVolume(BinaryReader br)
        {
            int layer = br.ReadInt32();
            if ((uint)layer >= 32) throw new InvalidDataException("Invalid scene volume layer.");
            var groups = ReadGroups(br);
            float weight = br.ReadSingle(), blendDistance = br.ReadSingle();
            float? exposure = ReadNullableFloat(br), contrast = ReadNullableFloat(br), saturation = ReadNullableFloat(br);
            int mode = br.ReadInt32();
            int n = br.ReadInt32();
            if (mode < -1 || mode > (int)Scene3DTonemapping.External ||
                n < -1 || n > (br.BaseStream.Length - br.BaseStream.Position) / 44)
                throw new InvalidDataException("Invalid scene color volume.");
            var colliders = n >= 0 ? new Scene3DVolumeCollider[n] : null;
            for (int j = 0; j < n; j++)
                colliders![j] = ReadCollider(br);

            byte extFlags = br.ReadByte();
            System.Numerics.Vector3? colorFilter = (extFlags & (1 << 0)) != 0 ? ReadVec3(br) : null;
            float? hueShift = (extFlags & (1 << 1)) != 0 ? br.ReadSingle() : null;
            Scene3DUrpBloomOverride? bloom = null;
            if ((extFlags & (1 << 2)) != 0)
            {
                bloom = new Scene3DUrpBloomOverride(
                    Enabled: ReadNullableBool(br),
                    Threshold: ReadNullableFloat(br),
                    Intensity: ReadNullableFloat(br),
                    Scatter: ReadNullableFloat(br),
                    Clamp: ReadNullableFloat(br),
                    TintLinear: ReadNullableVec3(br));
            }
            Scene3DUrpVignetteOverride? vignette = null;
            if ((extFlags & (1 << 3)) != 0)
            {
                vignette = new Scene3DUrpVignetteOverride(
                    Enabled: ReadNullableBool(br),
                    ColorLinear: ReadNullableVec3(br),
                    Center: ReadNullableVec2(br),
                    Intensity: ReadNullableFloat(br),
                    Smoothness: ReadNullableFloat(br),
                    Rounded: ReadNullableBool(br));
            }
            Scene3DUrpWhiteBalanceOverride? whiteBalance = null;
            if ((extFlags & (1 << 4)) != 0)
            {
                whiteBalance = new Scene3DUrpWhiteBalanceOverride(
                    Temperature: ReadNullableFloat(br),
                    Tint: ReadNullableFloat(br));
            }
            Scene3DUrpLiftGammaGainOverride? lgg = null;
            if ((extFlags & (1 << 5)) != 0)
            {
                lgg = new Scene3DUrpLiftGammaGainOverride(
                    Lift: ReadNullableVec4(br),
                    Gamma: ReadNullableVec4(br),
                    Gain: ReadNullableVec4(br));
            }
            Scene3DUrpShadowsMidtonesHighlightsOverride? smh = null;
            if ((extFlags & (1 << 6)) != 0)
            {
                smh = new Scene3DUrpShadowsMidtonesHighlightsOverride(
                    Shadows: ReadNullableVec4(br),
                    Midtones: ReadNullableVec4(br),
                    Highlights: ReadNullableVec4(br),
                    ShadowsStart: ReadNullableFloat(br),
                    ShadowsEnd: ReadNullableFloat(br),
                    HighlightsStart: ReadNullableFloat(br),
                    HighlightsEnd: ReadNullableFloat(br));
            }

            return new(weight, blendDistance, colliders, exposure, contrast, saturation,
                mode < 0 ? null : (Scene3DTonemapping)mode)
            {
                Layer = layer,
                Groups = groups,
                ColorFilter = colorFilter,
                HueShift = hueShift,
                Bloom = bloom,
                Vignette = vignette,
                WhiteBalance = whiteBalance,
                LiftGammaGain = lgg,
                ShadowsMidtonesHighlights = smh
            };
        }

        private static void WriteHdrpVolumes(BinaryWriter bw, Scene3DHdrpVolumeStack? stack, Func<string?, int> internFileName)
        {
            bw.Write(stack != null);
            if (stack == null) return;
            bw.Write(stack.LensAttenuationMode);
            bw.Write(stack.DefaultVolumeLayerMask);
            bw.Write(stack.DefaultProfile != null);
            if (stack.DefaultProfile != null)
            {
                WriteHdrpVolume(bw, stack.DefaultProfile, internFileName);
            }
            var volumes = stack.Volumes ?? Array.Empty<Scene3DHdrpVolume>();
            bw.Write(volumes.Count);
            for (int i = 0; i < volumes.Count; i++)
            {
                WriteHdrpVolume(bw, volumes[i], internFileName);
            }
            var diffProfiles = stack.DiffusionProfiles;
            int dpCount = diffProfiles?.Count ?? 0;
            bw.Write(dpCount);
            if (diffProfiles != null)
            {
                for (int i = 0; i < dpCount; i++)
                {
                    var dp = diffProfiles[i];
                    bw.Write(dp.Hash);
                    WriteVec3(bw, dp.ScatteringDistance);
                    bw.Write(dp.ScatteringDistanceMultiplier);
                    WriteVec3(bw, dp.TransmissionTintLinear);
                    bw.Write(dp.ThicknessRemap.X);
                    bw.Write(dp.ThicknessRemap.Y);
                    bw.Write(dp.WorldScale);
                    bw.Write(dp.Ior);
                    bw.Write(dp.TransmissionMode);
                    bw.Write(dp.TexturingMode);
                    bw.Write(dp.SmoothnessMultiplierA);
                    bw.Write(dp.SmoothnessMultiplierB);
                    bw.Write(dp.LobeMix);
                    bw.Write(dp.DiffuseShadingPower);
                    WriteVec3(bw, dp.BorderAttenuationColor);
                }
            }
        }

        private static Scene3DHdrpVolumeStack? ReadHdrpVolumes(BinaryReader br, string[] fileNames, bool useIntStringIndices)
        {
            if (!br.ReadBoolean()) return null;
            int lensMode = br.ReadInt32();
            uint defaultLayerMask = br.ReadUInt32();
            Scene3DHdrpVolume? defaultProfile = br.ReadBoolean() ? ReadHdrpVolume(br, fileNames, useIntStringIndices) : null;
            int count = br.ReadInt32();
            if (count < 0 || count > (br.BaseStream.Length - br.BaseStream.Position) / 21)
                throw new InvalidDataException("Invalid HDRP volume count.");
            var volumes = new Scene3DHdrpVolume[count];
            for (int i = 0; i < count; i++)
            {
                volumes[i] = ReadHdrpVolume(br, fileNames, useIntStringIndices);
            }
            int dpCount = br.ReadInt32();
            if (dpCount < 0 || dpCount > (br.BaseStream.Length - br.BaseStream.Position) / 84)
                throw new InvalidDataException("Invalid HDRP diffusion profile count.");
            Scene3DHdrpDiffusionProfile[]? diffProfiles = null;
            if (dpCount > 0)
            {
                diffProfiles = new Scene3DHdrpDiffusionProfile[dpCount];
                for (int i = 0; i < dpCount; i++)
                {
                    uint hash = br.ReadUInt32();
                    var scatterDist = ReadVec3(br);
                    float scatterMul = br.ReadSingle();
                    var transTint = ReadVec3(br);
                    var thicknessRemap = new System.Numerics.Vector2(br.ReadSingle(), br.ReadSingle());
                    float worldScale = br.ReadSingle();
                    float ior = br.ReadSingle();
                    uint transMode = br.ReadUInt32();
                    uint texMode = br.ReadUInt32();
                    float smoothnessMulA = br.ReadSingle();
                    float smoothnessMulB = br.ReadSingle();
                    float lobeMix = br.ReadSingle();
                    float diffusePower = br.ReadSingle();
                    var borderAttenuation = ReadVec3(br);
                    diffProfiles[i] = new Scene3DHdrpDiffusionProfile(
                        hash, scatterDist, scatterMul, transTint, thicknessRemap, worldScale, ior, transMode, texMode)
                    {
                        SmoothnessMultiplierA = smoothnessMulA,
                        SmoothnessMultiplierB = smoothnessMulB,
                        LobeMix = lobeMix,
                        DiffuseShadingPower = diffusePower,
                        BorderAttenuationColor = borderAttenuation
                    };
                }
            }
            return new Scene3DHdrpVolumeStack(defaultProfile, volumes, lensMode, defaultLayerMask, diffProfiles);
        }

        private static void WriteHdrpVolume(BinaryWriter bw, Scene3DHdrpVolume volume, Func<string?, int> internFileName)
        {
            bw.Write(volume.IsGlobal);
            bw.Write(volume.Priority);
            bw.Write(volume.Weight);
            bw.Write(volume.BlendDistance);
            bw.Write((byte)Math.Clamp(volume.Layer, 0, 31));
            bw.Write(volume.Colliders?.Length ?? -1);
            if (volume.Colliders != null)
            {
                for (int i = 0; i < volume.Colliders.Length; i++)
                    WriteCollider(bw, volume.Colliders[i]);
            }

            uint flags = 0;
            if (volume.VisualEnvironment != null) flags |= 1u << 0;
            if (volume.HdriSky != null) flags |= 1u << 1;
            if (volume.PhysicallyBasedSky != null) flags |= 1u << 2;
            if (volume.GradientSky != null) flags |= 1u << 3;
            if (volume.IndirectLighting != null) flags |= 1u << 4;
            if (volume.Exposure != null) flags |= 1u << 5;
            if (volume.Tonemapping != null) flags |= 1u << 6;
            if (volume.ColorAdjustments != null) flags |= 1u << 7;
            if (volume.ShadowSettings != null) flags |= 1u << 8;
            if (volume.Fog != null) flags |= 1u << 9;
            if (volume.Bloom != null) flags |= 1u << 10;
            if (volume.Vignette != null) flags |= 1u << 11;
            if (volume.AmbientOcclusion != null) flags |= 1u << 12;
            if (volume.ContactShadows != null) flags |= 1u << 13;
            if (volume.WhiteBalance != null) flags |= 1u << 14;
            if (volume.LiftGammaGain != null) flags |= 1u << 15;
            if (volume.ShadowsMidtonesHighlights != null) flags |= 1u << 16;
            if (volume.ScreenSpaceReflection != null) flags |= 1u << 17;
            if (volume.MicroShadows != null) flags |= 1u << 18;
            if (volume.GlobalIllumination != null) flags |= 1u << 19;
            bw.Write(flags);

            if (volume.VisualEnvironment is { } ve)
            {
                WriteNullableByte(bw, ve.SkyType.HasValue ? (byte)ve.SkyType.Value : null);
                WriteNullableByte(bw, ve.SkyAmbientMode.HasValue ? (byte)ve.SkyAmbientMode.Value : null);
            }
            if (volume.HdriSky is { } hdri)
            {
                WriteHdrpSkyBase(bw, hdri.Sky);
                bw.Write(hdri.Cubemap.HasValue);
                if (hdri.Cubemap is { } cube) WriteAssetRef(bw, cube, internFileName);
            }
            if (volume.PhysicallyBasedSky is { } pbs)
            {
                WriteHdrpSkyBase(bw, pbs.Sky);
                WriteNullableByte(bw, pbs.ModelType.HasValue ? (byte)pbs.ModelType.Value : null);
                WriteNullableFloat(bw, pbs.AirDensityR);
                WriteNullableFloat(bw, pbs.AirDensityG);
                WriteNullableFloat(bw, pbs.AirDensityB);
                WriteNullableVec3(bw, pbs.AirTint);
                WriteNullableFloat(bw, pbs.AerosolDensity);
                WriteNullableVec3(bw, pbs.AerosolTint);
                WriteNullableFloat(bw, pbs.AerosolAnisotropy);
                WriteNullableVec3(bw, pbs.GroundTint);
                WriteNullableVec3(bw, pbs.HorizonTint);
                WriteNullableVec3(bw, pbs.ZenithTint);
                WriteNullableFloat(bw, pbs.HorizonZenithShift);
                WriteNullableFloat(bw, pbs.ColorSaturation);
                WriteNullableFloat(bw, pbs.SpaceEmissionMultiplier);
                WriteNullableFloat(bw, pbs.GroundEmissionMultiplier);
            }
            if (volume.GradientSky is { } grad)
            {
                WriteHdrpSkyBase(bw, grad.Sky);
                WriteNullableVec3(bw, grad.Top);
                WriteNullableVec3(bw, grad.Middle);
                WriteNullableVec3(bw, grad.Bottom);
                WriteNullableFloat(bw, grad.GradientDiffusion);
            }
            if (volume.IndirectLighting is { } ind)
            {
                WriteNullableFloat(bw, ind.IndirectDiffuseMultiplier);
                WriteNullableUInt(bw, ind.IndirectDiffuseLayers);
                WriteNullableFloat(bw, ind.ReflectionLightingMultiplier);
                WriteNullableUInt(bw, ind.ReflectionLayers);
                WriteNullableFloat(bw, ind.ReflectionProbeIntensityMultiplier);
            }
            if (volume.Exposure is { } exp)
            {
                WriteNullableByte(bw, exp.Mode.HasValue ? (byte)exp.Mode.Value : null);
                WriteNullableFloat(bw, exp.FixedExposure);
                WriteNullableFloat(bw, exp.Compensation);
                WriteNullableFloat(bw, exp.LimitMin);
                WriteNullableFloat(bw, exp.LimitMax);
                WriteNullableInt(bw, exp.MeteringMode);
                WriteNullableInt(bw, exp.AdaptationMode);
                WriteNullableFloat(bw, exp.AdaptationSpeedDarkToLight);
                WriteNullableFloat(bw, exp.AdaptationSpeedLightToDark);
                WriteNullableFloat(bw, exp.HistogramLowPercent);
                WriteNullableFloat(bw, exp.HistogramHighPercent);
                WriteNullableInt(bw, exp.TargetMidGray);
                WriteNullableVec2(bw, exp.ProceduralCenter);
                WriteNullableVec2(bw, exp.ProceduralRadii);
                WriteNullableFloat(bw, exp.ProceduralSoftness);
                WriteExposureCurve(bw, exp.CurveMap);
                WriteExposureCurve(bw, exp.LimitMinCurveMap);
                WriteExposureCurve(bw, exp.LimitMaxCurveMap);
            }
            if (volume.Tonemapping is { } tm)
            {
                WriteNullableByte(bw, tm.Mode.HasValue ? (byte)tm.Mode.Value : null);
            }
            if (volume.ColorAdjustments is { } ca)
            {
                WriteNullableFloat(bw, ca.PostExposure);
                WriteNullableFloat(bw, ca.Contrast);
                WriteNullableVec3(bw, ca.ColorFilter);
                WriteNullableFloat(bw, ca.HueShift);
                WriteNullableFloat(bw, ca.Saturation);
            }
            if (volume.ShadowSettings is { } sh)
            {
                WriteNullableBool(bw, sh.InterCascadeBorders);
                WriteNullableFloat(bw, sh.MaxShadowDistance);
                WriteNullableFloat(bw, sh.DirectionalTransmissionMultiplier);
                WriteNullableInt(bw, sh.CascadeShadowSplitCount);
                WriteNullableFloat(bw, sh.CascadeShadowSplit0);
                WriteNullableFloat(bw, sh.CascadeShadowSplit1);
                WriteNullableFloat(bw, sh.CascadeShadowSplit2);
                WriteNullableFloat(bw, sh.CascadeShadowBorder0);
                WriteNullableFloat(bw, sh.CascadeShadowBorder1);
                WriteNullableFloat(bw, sh.CascadeShadowBorder2);
                WriteNullableFloat(bw, sh.CascadeShadowBorder3);
            }
            if (volume.Fog is { } fog)
            {
                WriteNullableBool(bw, fog.Enabled);
                WriteNullableInt(bw, fog.ColorMode);
                WriteNullableVec3(bw, fog.ColorLinear);
                WriteNullableVec3(bw, fog.TintLinear);
                WriteNullableFloat(bw, fog.MaxFogDistance);
                WriteNullableFloat(bw, fog.MipFogMaxMip);
                WriteNullableFloat(bw, fog.MipFogNear);
                WriteNullableFloat(bw, fog.MipFogFar);
                WriteNullableFloat(bw, fog.BaseHeight);
                WriteNullableFloat(bw, fog.MaximumHeight);
                WriteNullableFloat(bw, fog.MeanFreePath);
                WriteNullableBool(bw, fog.EnableVolumetricFog);
                WriteNullableVec3(bw, fog.AlbedoLinear);
                WriteNullableFloat(bw, fog.Anisotropy);
                WriteNullableFloat(bw, fog.DepthExtent);
                WriteNullableFloat(bw, fog.SliceDistributionUniformity);
                WriteNullableFloat(bw, fog.GlobalLightProbeDimmer);
                WriteNullableInt(bw, fog.FogControlMode);
                WriteNullableFloat(bw, fog.ScreenResolutionPercentage);
                WriteNullableInt(bw, fog.VolumeSliceCount);
                WriteNullableFloat(bw, fog.VolumetricFogBudget);
                WriteNullableFloat(bw, fog.ResolutionDepthRatio);
                WriteNullableBool(bw, fog.DirectionalLightsOnly);
            }
            if (volume.Bloom is { } bloom)
            {
                WriteNullableFloat(bw, bloom.Threshold);
                WriteNullableFloat(bw, bloom.Intensity);
                WriteNullableFloat(bw, bloom.Scatter);
                WriteNullableVec3(bw, bloom.TintLinear);
                WriteNullableFloat(bw, bloom.DirtIntensity);
            }
            if (volume.Vignette is { } vignette)
            {
                WriteNullableInt(bw, vignette.Mode);
                WriteNullableVec3(bw, vignette.ColorLinear);
                WriteNullableVec2(bw, vignette.Center);
                WriteNullableFloat(bw, vignette.Intensity);
                WriteNullableFloat(bw, vignette.Smoothness);
                WriteNullableFloat(bw, vignette.Roundness);
                WriteNullableBool(bw, vignette.Rounded);
                WriteNullableFloat(bw, vignette.Opacity);
            }
            if (volume.AmbientOcclusion is { } ao)
            {
                WriteNullableFloat(bw, ao.Intensity);
                WriteNullableFloat(bw, ao.DirectLightingStrength);
                WriteNullableFloat(bw, ao.Radius);
                WriteNullableFloat(bw, ao.SpecularOcclusion);
                WriteNullableInt(bw, ao.StepCount);
                WriteNullableInt(bw, ao.MaximumRadiusInPixels);
            }
            if (volume.ContactShadows is { } cs)
            {
                WriteNullableBool(bw, cs.Enable);
                WriteNullableFloat(bw, cs.Length);
                WriteNullableFloat(bw, cs.Opacity);
                WriteNullableFloat(bw, cs.DistanceScaleFactor);
                WriteNullableFloat(bw, cs.MaxDistance);
                WriteNullableFloat(bw, cs.MinDistance);
                WriteNullableFloat(bw, cs.FadeDistance);
                WriteNullableFloat(bw, cs.FadeInDistance);
                WriteNullableFloat(bw, cs.RayBias);
                WriteNullableFloat(bw, cs.ThicknessScale);
                WriteNullableInt(bw, cs.SampleCount);
            }
            if (volume.WhiteBalance is { } wb)
            {
                WriteNullableFloat(bw, wb.Temperature);
                WriteNullableFloat(bw, wb.Tint);
            }
            if (volume.LiftGammaGain is { } lgg)
            {
                WriteNullableVec4(bw, lgg.Lift);
                WriteNullableVec4(bw, lgg.Gamma);
                WriteNullableVec4(bw, lgg.Gain);
            }
            if (volume.ShadowsMidtonesHighlights is { } smh)
            {
                WriteNullableVec4(bw, smh.Shadows);
                WriteNullableVec4(bw, smh.Midtones);
                WriteNullableVec4(bw, smh.Highlights);
                WriteNullableFloat(bw, smh.ShadowsStart);
                WriteNullableFloat(bw, smh.ShadowsEnd);
                WriteNullableFloat(bw, smh.HighlightsStart);
                WriteNullableFloat(bw, smh.HighlightsEnd);
            }
            if (volume.ScreenSpaceReflection is { } ssr)
            {
                WriteNullableBool(bw, ssr.Enabled);
                WriteNullableInt(bw, ssr.Algorithm);
                WriteNullableFloat(bw, ssr.MinSmoothness);
                WriteNullableFloat(bw, ssr.SmoothnessFadeStart);
                WriteNullableInt(bw, ssr.MaxRaySteps);
                WriteNullableFloat(bw, ssr.ScreenFadeDistance);
                WriteNullableFloat(bw, ssr.ObjectThickness);
            }
            if (volume.MicroShadows is { } ms)
            {
                WriteNullableBool(bw, ms.Enable);
                WriteNullableFloat(bw, ms.Opacity);
            }
            if (volume.GlobalIllumination is { } gi)
            {
                WriteNullableBool(bw, gi.Enable);
                WriteNullableInt(bw, gi.RaySteps);
                WriteNullableFloat(bw, gi.MaxRayDistance);
                WriteNullableFloat(bw, gi.DepthBufferThickness);
                WriteNullableBool(bw, gi.FullResolution);
            }
        }

        private static Scene3DHdrpVolume ReadHdrpVolume(BinaryReader br, string[] fileNames, bool useIntStringIndices)
        {
            bool isGlobal = br.ReadBoolean();
            float priority = br.ReadSingle();
            float weight = br.ReadSingle();
            float blendDistance = br.ReadSingle();
            int layer = br.ReadByte();
            if ((uint)layer >= 32u)
                throw new InvalidDataException("Invalid HDRP volume layer.");
            int colliderCount = br.ReadInt32();
            if (colliderCount < -1 || colliderCount > (br.BaseStream.Length - br.BaseStream.Position) / 44)
                throw new InvalidDataException("Invalid HDRP volume collider count.");
            var colliders = colliderCount >= 0 ? new Scene3DVolumeCollider[colliderCount] : null;
            for (int i = 0; i < colliderCount; i++)
                colliders![i] = ReadCollider(br);

            uint flags = br.ReadUInt32();
            Scene3DHdrpVisualEnvironmentOverride? ve = null;
            Scene3DHdrpHdriSkyOverride? hdri = null;
            Scene3DHdrpPhysicallyBasedSkyOverride? pbs = null;
            Scene3DHdrpGradientSkyOverride? grad = null;
            Scene3DHdrpIndirectLightingOverride? ind = null;
            Scene3DHdrpExposureOverride? exp = null;
            Scene3DHdrpTonemappingOverride? tm = null;
            Scene3DHdrpColorAdjustmentsOverride? ca = null;
            Scene3DHdrpShadowSettingsOverride? sh = null;
            Scene3DHdrpFogOverride? fog = null;
            Scene3DHdrpBloomOverride? bloom = null;
            Scene3DHdrpVignetteOverride? vignette = null;
            Scene3DHdrpAoOverride? ao = null;
            Scene3DHdrpContactShadowsOverride? cs = null;
            Scene3DUrpWhiteBalanceOverride? wb = null;
            Scene3DUrpLiftGammaGainOverride? lgg = null;
            Scene3DUrpShadowsMidtonesHighlightsOverride? smh = null;
            Scene3DHdrpSsrOverride? ssr = null;
            Scene3DHdrpMicroShadowsOverride? ms = null;
            Scene3DHdrpGlobalIlluminationOverride? gi = null;

            if ((flags & (1 << 0)) != 0)
            {
                ve = new Scene3DHdrpVisualEnvironmentOverride(
                    ReadNullableEnum<Scene3DHdrpSkyType>(br, "HDRP sky type"),
                    ReadNullableEnum<Scene3DHdrpSkyAmbientMode>(br, "HDRP sky ambient mode"));
            }
            if ((flags & (1 << 1)) != 0)
            {
                var sky = ReadHdrpSkyBase(br);
                Scene3DAssetRef? cube = br.ReadBoolean() ? ReadAssetRef(br, fileNames, useIntStringIndices) : null;
                hdri = new Scene3DHdrpHdriSkyOverride(sky, cube);
            }
            if ((flags & (1 << 2)) != 0)
            {
                var sky = ReadHdrpSkyBase(br);
                pbs = new Scene3DHdrpPhysicallyBasedSkyOverride(
                    sky,
                    ReadNullableEnum<Scene3DHdrpPhysicallyBasedSkyModel>(br, "HDRP physically based sky model"),
                    ReadNullableFloat(br),
                    ReadNullableFloat(br),
                    ReadNullableFloat(br),
                    ReadNullableVec3(br),
                    ReadNullableFloat(br),
                    ReadNullableVec3(br),
                    ReadNullableFloat(br),
                    ReadNullableVec3(br),
                    ReadNullableVec3(br),
                    ReadNullableVec3(br),
                    ReadNullableFloat(br),
                    ReadNullableFloat(br),
                    ReadNullableFloat(br),
                    ReadNullableFloat(br));
            }
            if ((flags & (1 << 3)) != 0)
            {
                var sky = ReadHdrpSkyBase(br);
                grad = new Scene3DHdrpGradientSkyOverride(
                    sky,
                    ReadNullableVec3(br),
                    ReadNullableVec3(br),
                    ReadNullableVec3(br),
                    ReadNullableFloat(br));
            }
            if ((flags & (1 << 4)) != 0)
            {
                ind = new Scene3DHdrpIndirectLightingOverride(
                    ReadNullableFloat(br),
                    ReadNullableUInt(br),
                    ReadNullableFloat(br),
                    ReadNullableUInt(br),
                    ReadNullableFloat(br));
            }
            if ((flags & (1 << 5)) != 0)
            {
                exp = new Scene3DHdrpExposureOverride(
                    ReadNullableEnum<Scene3DHdrpExposureMode>(br, "HDRP exposure mode"),
                    ReadNullableFloat(br),
                    ReadNullableFloat(br),
                    ReadNullableFloat(br),
                    ReadNullableFloat(br),
                    ReadNullableInt(br),
                    ReadNullableInt(br),
                    ReadNullableFloat(br),
                    ReadNullableFloat(br),
                    ReadNullableFloat(br),
                    ReadNullableFloat(br),
                    ReadNullableInt(br),
                    ReadNullableVec2(br),
                    ReadNullableVec2(br),
                    ReadNullableFloat(br))
                {
                    CurveMap = ReadExposureCurve(br),
                    LimitMinCurveMap = ReadExposureCurve(br),
                    LimitMaxCurveMap = ReadExposureCurve(br)
                };
            }
            if ((flags & (1 << 6)) != 0)
            {
                tm = new Scene3DHdrpTonemappingOverride(
                    ReadNullableEnum<Scene3DHdrpTonemappingMode>(br, "HDRP tonemapping mode"));
            }
            if ((flags & (1 << 7)) != 0)
            {
                ca = new Scene3DHdrpColorAdjustmentsOverride(
                    ReadNullableFloat(br),
                    ReadNullableFloat(br),
                    ReadNullableVec3(br),
                    ReadNullableFloat(br),
                    ReadNullableFloat(br));
            }
            if ((flags & (1 << 8)) != 0)
            {
                sh = new Scene3DHdrpShadowSettingsOverride(
                    ReadNullableBool(br),
                    ReadNullableFloat(br),
                    ReadNullableFloat(br),
                    ReadNullableInt(br),
                    ReadNullableFloat(br),
                    ReadNullableFloat(br),
                    ReadNullableFloat(br),
                    ReadNullableFloat(br),
                    ReadNullableFloat(br),
                    ReadNullableFloat(br),
                    ReadNullableFloat(br));
            }
            if ((flags & (1 << 9)) != 0)
            {
                fog = new Scene3DHdrpFogOverride(
                    ReadNullableBool(br),
                    ReadNullableInt(br),
                    ReadNullableVec3(br),
                    ReadNullableVec3(br),
                    ReadNullableFloat(br),
                    ReadNullableFloat(br),
                    ReadNullableFloat(br),
                    ReadNullableFloat(br),
                    ReadNullableFloat(br),
                    ReadNullableFloat(br),
                    ReadNullableFloat(br),
                    ReadNullableBool(br))
                {
                    AlbedoLinear = ReadNullableVec3(br),
                    Anisotropy = ReadNullableFloat(br),
                    DepthExtent = ReadNullableFloat(br),
                    SliceDistributionUniformity = ReadNullableFloat(br),
                    GlobalLightProbeDimmer = ReadNullableFloat(br),
                    FogControlMode = ReadNullableInt(br),
                    ScreenResolutionPercentage = ReadNullableFloat(br),
                    VolumeSliceCount = ReadNullableInt(br),
                    VolumetricFogBudget = ReadNullableFloat(br),
                    ResolutionDepthRatio = ReadNullableFloat(br),
                    DirectionalLightsOnly = ReadNullableBool(br)
                };
            }
            if ((flags & (1 << 10)) != 0)
            {
                bloom = new Scene3DHdrpBloomOverride(
                    ReadNullableFloat(br),
                    ReadNullableFloat(br),
                    ReadNullableFloat(br),
                    ReadNullableVec3(br),
                    ReadNullableFloat(br));
            }
            if ((flags & (1 << 11)) != 0)
            {
                vignette = new Scene3DHdrpVignetteOverride(
                    ReadNullableInt(br),
                    ReadNullableVec3(br),
                    ReadNullableVec2(br),
                    ReadNullableFloat(br),
                    ReadNullableFloat(br),
                    ReadNullableFloat(br),
                    ReadNullableBool(br),
                    ReadNullableFloat(br));
            }
            if ((flags & (1 << 12)) != 0)
            {
                ao = new Scene3DHdrpAoOverride(
                    ReadNullableFloat(br),
                    ReadNullableFloat(br),
                    ReadNullableFloat(br),
                    ReadNullableFloat(br),
                    ReadNullableInt(br),
                    ReadNullableInt(br));
            }
            if ((flags & (1 << 13)) != 0)
            {
                cs = new Scene3DHdrpContactShadowsOverride(
                    ReadNullableBool(br),
                    ReadNullableFloat(br),
                    ReadNullableFloat(br),
                    ReadNullableFloat(br),
                    ReadNullableFloat(br),
                    ReadNullableFloat(br),
                    ReadNullableFloat(br),
                    ReadNullableFloat(br),
                    ReadNullableFloat(br),
                    ReadNullableFloat(br),
                    ReadNullableInt(br));
            }
            if ((flags & (1u << 14)) != 0)
            {
                wb = new Scene3DUrpWhiteBalanceOverride(
                    Temperature: ReadNullableFloat(br),
                    Tint: ReadNullableFloat(br));
            }
            if ((flags & (1u << 15)) != 0)
            {
                lgg = new Scene3DUrpLiftGammaGainOverride(
                    Lift: ReadNullableVec4(br),
                    Gamma: ReadNullableVec4(br),
                    Gain: ReadNullableVec4(br));
            }
            if ((flags & (1u << 16)) != 0)
            {
                smh = new Scene3DUrpShadowsMidtonesHighlightsOverride(
                    Shadows: ReadNullableVec4(br),
                    Midtones: ReadNullableVec4(br),
                    Highlights: ReadNullableVec4(br),
                    ShadowsStart: ReadNullableFloat(br),
                    ShadowsEnd: ReadNullableFloat(br),
                    HighlightsStart: ReadNullableFloat(br),
                    HighlightsEnd: ReadNullableFloat(br));
            }
            if ((flags & (1u << 17)) != 0)
            {
                ssr = new Scene3DHdrpSsrOverride(
                    Enabled: ReadNullableBool(br),
                    Algorithm: ReadNullableInt(br),
                    MinSmoothness: ReadNullableFloat(br),
                    SmoothnessFadeStart: ReadNullableFloat(br),
                    MaxRaySteps: ReadNullableInt(br),
                    ScreenFadeDistance: ReadNullableFloat(br),
                    ObjectThickness: ReadNullableFloat(br));
            }
            if ((flags & (1u << 18)) != 0)
            {
                ms = new Scene3DHdrpMicroShadowsOverride(
                    Enable: ReadNullableBool(br),
                    Opacity: ReadNullableFloat(br));
            }
            if ((flags & (1u << 19)) != 0)
            {
                gi = new Scene3DHdrpGlobalIlluminationOverride(
                    Enable: ReadNullableBool(br),
                    RaySteps: ReadNullableInt(br),
                    MaxRayDistance: ReadNullableFloat(br),
                    DepthBufferThickness: ReadNullableFloat(br),
                    FullResolution: ReadNullableBool(br));
            }

            return new Scene3DHdrpVolume(isGlobal, priority, weight, blendDistance, layer, colliders, ve, hdri, pbs, grad, ind, exp, tm, ca, sh, fog, bloom, vignette, ao, cs)
            {
                WhiteBalance = wb,
                LiftGammaGain = lgg,
                ShadowsMidtonesHighlights = smh,
                ScreenSpaceReflection = ssr,
                MicroShadows = ms,
                GlobalIllumination = gi
            };
        }

        private static void WriteHdrpFrameSettingsValue(BinaryWriter bw, in Scene3DHdrpFrameSettings hdrp)
        {
            bw.Write(hdrp.LightLayers);
            bw.Write(hdrp.Decals);
            bw.Write((byte)hdrp.DecalBufferCount);
            bw.Write(hdrp.DecalSurfaceGradient);
            bw.Write(hdrp.HighPrecisionDecalNormal);
            bw.Write(hdrp.DecalLayers);
            bw.Write(hdrp.DecalDrawDistance);
            bw.Write(hdrp.DirectionalShadowResolution0);
            bw.Write(hdrp.DirectionalShadowResolution1);
            bw.Write(hdrp.DirectionalShadowResolution2);
            bw.Write(hdrp.DirectionalShadowResolution3);
            bw.Write(hdrp.PunctualShadowResolution0);
            bw.Write(hdrp.PunctualShadowResolution1);
            bw.Write(hdrp.PunctualShadowResolution2);
            bw.Write(hdrp.PunctualShadowResolution3);
            bw.Write(hdrp.HdrpGeneration);
            bw.Write(hdrp.SubsurfaceSampleBudget);
            bw.Write(hdrp.SupportedLitShaderMode);
            bw.Write((byte)hdrp.Provenance);
        }

        private static Scene3DHdrpFrameSettings ReadHdrpFrameSettingsValue(BinaryReader br)
        {
            var hdrp = new Scene3DHdrpFrameSettings(
                LightLayers: br.ReadBoolean(),
                Decals: br.ReadBoolean(),
                DecalBufferCount: br.ReadByte(),
                DecalSurfaceGradient: br.ReadBoolean(),
                HighPrecisionDecalNormal: br.ReadBoolean(),
                DecalLayers: br.ReadBoolean(),
                DecalDrawDistance: br.ReadSingle(),
                DirectionalShadowResolution0: br.ReadInt32(),
                DirectionalShadowResolution1: br.ReadInt32(),
                DirectionalShadowResolution2: br.ReadInt32(),
                DirectionalShadowResolution3: br.ReadInt32(),
                PunctualShadowResolution0: br.ReadInt32(),
                PunctualShadowResolution1: br.ReadInt32(),
                PunctualShadowResolution2: br.ReadInt32(),
                PunctualShadowResolution3: br.ReadInt32(),
                HdrpGeneration: br.ReadInt32(),
                SubsurfaceSampleBudget: ReadSubsurfaceSampleBudget(br),
                SupportedLitShaderMode: ReadSupportedLitShaderMode(br),
                Provenance: ReadProvenance(br));
            if (hdrp is { DecalBufferCount: not (0 or 3 or 4) } or { Decals: true, DecalBufferCount: 0 })
                throw new InvalidDataException("Invalid HDRP decal buffer layout.");
            return hdrp;
        }

        private static void WriteExposureCurve(BinaryWriter bw, IReadOnlyList<Scene3DHdrpExposureCurvePoint>? curve)
        {
            bw.Write(curve != null);
            if (curve == null) return;
            bw.Write(curve.Count);
            for (int i = 0; i < curve.Count; i++)
            {
                bw.Write(curve[i].Time);
                bw.Write(curve[i].Value);
            }
        }

        private static Scene3DHdrpExposureCurvePoint[]? ReadExposureCurve(BinaryReader br)
        {
            if (!br.ReadBoolean()) return null;
            int count = br.ReadInt32();
            if (count < 0 || (long)count * 8 > br.BaseStream.Length - br.BaseStream.Position)
                throw new InvalidDataException("Invalid HDRP exposure curve count.");
            if (count == 0) return Array.Empty<Scene3DHdrpExposureCurvePoint>();
            var points = new Scene3DHdrpExposureCurvePoint[count];
            for (int i = 0; i < count; i++)
            {
                points[i] = new Scene3DHdrpExposureCurvePoint(br.ReadSingle(), br.ReadSingle());
            }
            return points;
        }

        private static void WriteHdrpCustomPasses(
            BinaryWriter bw,
            IReadOnlyList<Scene3DHdrpCustomPassDescriptor>? passes,
            Func<string?, int> internFileName)
        {
            bw.Write(passes != null);
            if (passes == null) return;
            bw.Write(passes.Count);
            for (int i = 0; i < passes.Count; i++)
            {
                var p = passes[i];
                bw.Write(p.Name ?? string.Empty);
                bw.Write(p.ClassName ?? string.Empty);
                bw.Write(p.AssemblyName ?? string.Empty);
                bw.Write(p.InjectionPoint);
                bw.Write(p.OrderIndex);
                bw.Write(p.IsActive);
                bw.Write((byte)p.SupportKind);
                bw.Write(p.Detail ?? string.Empty);
                WriteAssetRef(bw, p.FullScreenMaterial, internFileName);
                bw.Write(p.FullScreenPassIndex);
                WriteNullableString(bw, p.MaterialPassName);
                bw.Write(p.LayerMask);
                bw.Write(p.ClearFlags);
                bw.Write(p.FadeRadius);
            }
        }

        private static Scene3DHdrpCustomPassDescriptor[]? ReadHdrpCustomPasses(
            BinaryReader br,
            string[] fileNames,
            bool useIntStringIndices)
        {
            if (!br.ReadBoolean()) return null;
            int count = br.ReadInt32();
            if (count == 0) return Array.Empty<Scene3DHdrpCustomPassDescriptor>();
            if (count < 0 || (long)count * 36 > br.BaseStream.Length - br.BaseStream.Position)
                throw new InvalidDataException("Invalid HDRP custom pass count.");

            var result = new Scene3DHdrpCustomPassDescriptor[count];
            for (int i = 0; i < count; i++)
            {
                string name = br.ReadString();
                string className = br.ReadString();
                string assemblyName = br.ReadString();
                int injectionPoint = br.ReadInt32();
                int orderIndex = br.ReadInt32();
                bool isActive = br.ReadBoolean();
                var supportKind = ReadRequiredEnum<Scene3DRendererFeatureSupportKind>(br, "HDRP custom pass support kind");
                string detail = br.ReadString();
                var fullScreenMaterial = ReadAssetRef(br, fileNames, useIntStringIndices);
                int fullScreenPassIndex = br.ReadInt32();
                string? materialPassName = ReadNullableString(br);
                uint layerMask = br.ReadUInt32();
                int clearFlags = br.ReadInt32();
                float fadeRadius = br.ReadSingle();
                result[i] = new Scene3DHdrpCustomPassDescriptor(
                    Name: name,
                    ClassName: className,
                    AssemblyName: assemblyName,
                    InjectionPoint: injectionPoint,
                    OrderIndex: orderIndex,
                    IsActive: isActive,
                    SupportKind: supportKind,
                    Detail: detail,
                    FullScreenMaterial: fullScreenMaterial,
                    FullScreenPassIndex: fullScreenPassIndex,
                    LayerMask: layerMask,
                    ClearFlags: clearFlags,
                    FadeRadius: fadeRadius)
                {
                    MaterialPassName = materialPassName
                };
            }
            return result;
        }

        private static void WriteHdrpDecalProjectors(
            BinaryWriter bw,
            IReadOnlyList<Scene3DHdrpDecalProjectorInfo>? projectors,
            Func<string?, int> internFileName,
            Func<string?, int> internMaterialName,
            Dictionary<string, int> originIndices)
        {
            int count = projectors?.Count ?? 0;
            bw.Write(count);
            if (count == 0 || projectors == null) return;

            for (int i = 0; i < count; i++)
            {
                var p = projectors[i];
                bw.Write(p.Name ?? string.Empty);
                bw.Write(p.GameObjectPathId);
                bw.Write((byte)Math.Clamp(p.Layer, 0, 31));
                bw.Write(internFileName(p.SourceFileName));
                bw.Write(internMaterialName(p.MaterialName));
                bw.Write(internFileName(p.MaterialSourceFileName));
                bw.Write(originIndices[p.MaterialOriginalPath ?? string.Empty]);
                bw.Write(p.MaterialPathId);
                WriteMat4(bw, p.DecalToWorldLH);
                var q = p.ResolvedRotationLH;
                WriteVec4(bw, new System.Numerics.Vector4(q.X, q.Y, q.Z, q.W));
                WriteVec3(bw, p.WorldBoundsMinLH);
                WriteVec3(bw, p.WorldBoundsMaxLH);
                WriteVec3(bw, p.BoundingCenterLH);
                bw.Write(p.BoundingRadius);
                bw.Write(p.DrawDistance);
                bw.Write(p.FadeScale);
                bw.Write(p.StartAngleFade);
                bw.Write(p.EndAngleFade);
                bw.Write(p.UVScale.X);
                bw.Write(p.UVScale.Y);
                bw.Write(p.UVBias.X);
                bw.Write(p.UVBias.Y);
                bw.Write(p.FadeFactor);
                bw.Write(p.DecalLayerMask);
                bw.Write(p.AffectsTransparency);
                bw.Write(p.ScaleMode);
                WriteVec3(bw, p.Size);
                WriteVec3(bw, p.Offset);
            }
        }

        private static Scene3DHdrpDecalProjectorInfo[] ReadHdrpDecalProjectors(
            BinaryReader br,
            string[] fileNames,
            string[] materialNames,
            string[] assetOrigins,
            bool useIntStringIndices)
        {
            int count = br.ReadInt32();
            if (count == 0) return Array.Empty<Scene3DHdrpDecalProjectorInfo>();
            if (count < 0 || count > (br.BaseStream.Length - br.BaseStream.Position) / 100)
                throw new InvalidDataException("Invalid HDRP decal projector count.");

            var result = new Scene3DHdrpDecalProjectorInfo[count];
            for (int i = 0; i < count; i++)
            {
                string name = br.ReadString();
                long goPathId = br.ReadInt64();
                int layer = br.ReadByte();
                if ((uint)layer >= 32u)
                    throw new InvalidDataException("Invalid HDRP decal projector layer.");
                int sfIdx = ReadStringIndex(br, useIntStringIndices);
                int matNameIdx = ReadStringIndex(br, useIntStringIndices);
                int matSfIdx = ReadStringIndex(br, useIntStringIndices);
                int originIdx = br.ReadInt32();
                if ((uint)originIdx >= (uint)assetOrigins.Length)
                    throw new InvalidDataException("Invalid HDRP decal projector material origin index.");
                long matPathId = br.ReadInt64();
                var decalToWorld = ReadMat4(br);
                var qv = ReadVec4(br);
                var boundsMin = ReadVec3(br);
                var boundsMax = ReadVec3(br);
                var center = ReadVec3(br);
                float radius = br.ReadSingle();
                float drawDistance = br.ReadSingle();
                float fadeScale = br.ReadSingle();
                float startAngleFade = br.ReadSingle();
                float endAngleFade = br.ReadSingle();
                var uvScale = new System.Numerics.Vector2(br.ReadSingle(), br.ReadSingle());
                var uvBias = new System.Numerics.Vector2(br.ReadSingle(), br.ReadSingle());
                float fadeFactor = br.ReadSingle();
                uint decalLayerMask = br.ReadUInt32();
                bool affectsTransparency = br.ReadBoolean();
                int scaleMode = br.ReadInt32();
                var size = ReadVec3(br);
                var offset = ReadVec3(br);

                string sourceFile = (sfIdx >= 0 && sfIdx < fileNames.Length) ? fileNames[sfIdx] : string.Empty;
                string matName = (matNameIdx >= 0 && matNameIdx < materialNames.Length) ? materialNames[matNameIdx] : string.Empty;
                string matSourceFile = (matSfIdx >= 0 && matSfIdx < fileNames.Length) ? fileNames[matSfIdx] : string.Empty;
                string? matOriginalPath = assetOrigins[originIdx].Length == 0 ? null : assetOrigins[originIdx];

                result[i] = new Scene3DHdrpDecalProjectorInfo(
                    Name: name,
                    GameObjectPathId: goPathId,
                    Layer: layer,
                    MaterialName: matName,
                    MaterialSourceFileName: matSourceFile,
                    MaterialOriginalPath: matOriginalPath,
                    MaterialPathId: matPathId,
                    DecalToWorldLH: decalToWorld,
                    ResolvedRotationLH: new System.Numerics.Quaternion(qv.X, qv.Y, qv.Z, qv.W),
                    WorldBoundsMinLH: boundsMin,
                    WorldBoundsMaxLH: boundsMax,
                    BoundingCenterLH: center,
                    BoundingRadius: radius,
                    DrawDistance: drawDistance,
                    FadeScale: fadeScale,
                    StartAngleFade: startAngleFade,
                    EndAngleFade: endAngleFade,
                    UVScale: uvScale,
                    UVBias: uvBias,
                    FadeFactor: fadeFactor,
                    DecalLayerMask: decalLayerMask,
                    AffectsTransparency: affectsTransparency,
                    ScaleMode: scaleMode,
                    Size: size,
                    Offset: offset,
                    SourceFileName: sourceFile);
            }
            return result;
        }

        private static void WriteHdrpSkyBase(BinaryWriter bw, in Scene3DHdrpSkyBaseOverride sky)
        {
            WriteNullableFloat(bw, sky.Rotation);
            WriteNullableByte(bw, sky.IntensityMode.HasValue ? (byte)sky.IntensityMode.Value : null);
            WriteNullableFloat(bw, sky.Exposure);
            WriteNullableFloat(bw, sky.Multiplier);
            WriteNullableFloat(bw, sky.UpperHemisphereLuxValue);
            WriteNullableFloat(bw, sky.DesiredLuxValue);
        }

        private static Scene3DHdrpSkyBaseOverride ReadHdrpSkyBase(BinaryReader br) => new(
            Rotation: ReadNullableFloat(br),
            IntensityMode: ReadNullableEnum<Scene3DHdrpSkyIntensityMode>(br, "HDRP sky intensity mode"),
            Exposure: ReadNullableFloat(br),
            Multiplier: ReadNullableFloat(br),
            UpperHemisphereLuxValue: ReadNullableFloat(br),
            DesiredLuxValue: ReadNullableFloat(br));

        private static void WriteNullableBool(BinaryWriter bw, bool? value)
        {
            bw.Write(value.HasValue);
            if (value is { } v) bw.Write(v);
        }

        private static bool? ReadNullableBool(BinaryReader br) => br.ReadBoolean() ? br.ReadBoolean() : null;

        private static void WriteNullableInt(BinaryWriter bw, int? value)
        {
            bw.Write(value.HasValue);
            if (value is { } v) bw.Write(v);
        }

        private static int? ReadNullableInt(BinaryReader br) => br.ReadBoolean() ? br.ReadInt32() : null;

        private static void WriteNullableByte(BinaryWriter bw, byte? value)
        {
            bw.Write(value.HasValue);
            if (value is { } v) bw.Write(v);
        }

        private static TEnum? ReadNullableEnum<TEnum>(BinaryReader br, string label) where TEnum : struct, Enum
        {
            if (!br.ReadBoolean()) return null;
            int raw = br.ReadByte();
            var value = (TEnum)(object)raw;
            if (!Enum.IsDefined(value))
                throw new InvalidDataException($"Invalid {label} value ({raw}).");
            return value;
        }

        private static void WriteNullableFloat(BinaryWriter bw, float? value)
        {
            bw.Write(value.HasValue);
            if (value is { } v) bw.Write(v);
        }

        private static float? ReadNullableFloat(BinaryReader br) => br.ReadBoolean() ? br.ReadSingle() : null;

        private static void WriteNullableUInt(BinaryWriter bw, uint? value)
        {
            bw.Write(value.HasValue);
            if (value is { } v) bw.Write(v);
        }

        private static uint? ReadNullableUInt(BinaryReader br) => br.ReadBoolean() ? br.ReadUInt32() : null;

        private static void WriteHdrpLit(BinaryWriter writer, HdrpLitMaterial? material)
        {
            writer.Write(material != null);
            if (material == null) return;
            writer.Write((byte)material.Feature);
            writer.Write((byte)material.SpecializedKind);
            writer.Write(material.CoatMask);
            WriteVec4(writer, material.CoatMaskScaleOffset);
            writer.Write(material.Anisotropy);
            writer.Write(material.IridescenceMask);
            writer.Write(material.IridescenceThickness);
            writer.Write(material.SubsurfaceMask);
            writer.Write(material.DiffusionProfileHash);
            writer.Write(material.TransmissionMask);
            writer.Write(material.Thickness);
            WriteVec4(writer, material.ThicknessRemap);
            WriteVec4(writer, material.MetallicSmoothnessRemap);
            writer.Write(material.AoRemapMin);
            writer.Write(material.AoRemapMax);
            writer.Write(material.DetailAlbedoScale);
            writer.Write(material.DetailNormalScale);
            writer.Write(material.DetailSmoothnessScale);
            WriteVec4(writer, material.SpecularColor);
            writer.Write(material.EmissiveExposureWeight);
            writer.Write(material.UseEmissiveIntensity);
            writer.Write(material.EmissiveIntensity);
            writer.Write(material.SpecializedFlags);
            WriteVec4(writer, material.SpecializedParams0);
            WriteVec4(writer, material.SpecializedParams1);
            WriteVec4(writer, material.LayerMaskScaleOffset);
            writer.Write((byte)material.VertexColorMode);
            writer.Write((byte)material.Layers.Length);
            if (material.Layers.Length > 0)
            {
                writer.Write((byte)material.LayerMaskMapping);
                writer.Write(material.LayerMaskWorldScale);
                writer.Write(material.HeightBlend);
                writer.Write(material.HeightTransition);
                writer.Write(material.MainLayerInfluence);
            }
            foreach (var layer in material.Layers)
            {
                WriteVec4(writer, layer.Color);
                WriteVec4(writer, layer.ScaleOffset);
                writer.Write(layer.Metallic);
                writer.Write(layer.Smoothness);
                writer.Write(layer.NormalScale);
                WriteVec4(writer, layer.MetallicSmoothnessRemap);
                writer.Write(layer.OcclusionMin);
                writer.Write(layer.OcclusionMax);
                writer.Write((byte)layer.Mapping);
                writer.Write(layer.WorldScale);
                writer.Write(layer.HeightAmplitude);
                writer.Write(layer.HeightCenter);
                writer.Write(layer.InheritColor);
                writer.Write(layer.InheritNormal);
                writer.Write((byte)layer.ColorMipLevel);
            }
            writer.Write((byte)material.Maps.Length);
            foreach (var map in material.Maps)
            {
                writer.Write(map.Property);
                writer.Write((byte)map.Slot);
                writer.Write(map.Srgb);
                writer.Write(map.TextureIndex);
            }
        }

        private static HdrpLitMaterial? ReadHdrpLit(BinaryReader reader)
        {
            if (!reader.ReadBoolean()) return null;
            var material = new HdrpLitMaterial
            {
                Feature = (HdrpLitFeature)reader.ReadByte(),
                SpecializedKind = (HdrpSpecializedSurfaceKind)reader.ReadByte(),
                CoatMask = reader.ReadSingle(),
                CoatMaskScaleOffset = ReadVec4(reader),
                Anisotropy = reader.ReadSingle(),
                IridescenceMask = reader.ReadSingle(),
                IridescenceThickness = reader.ReadSingle(),
                SubsurfaceMask = reader.ReadSingle(),
                DiffusionProfileHash = reader.ReadUInt32(),
                TransmissionMask = reader.ReadSingle(),
                Thickness = reader.ReadSingle(),
                ThicknessRemap = ReadVec4(reader),
                MetallicSmoothnessRemap = ReadVec4(reader),
                AoRemapMin = reader.ReadSingle(),
                AoRemapMax = reader.ReadSingle(),
                DetailAlbedoScale = reader.ReadSingle(),
                DetailNormalScale = reader.ReadSingle(),
                DetailSmoothnessScale = reader.ReadSingle(),
                SpecularColor = ReadVec4(reader),
                EmissiveExposureWeight = reader.ReadSingle(),
                UseEmissiveIntensity = reader.ReadBoolean(),
                EmissiveIntensity = reader.ReadSingle(),
                SpecializedFlags = reader.ReadUInt32(),
                SpecializedParams0 = ReadVec4(reader),
                SpecializedParams1 = ReadVec4(reader),
                LayerMaskScaleOffset = ReadVec4(reader),
                VertexColorMode = reader.ReadByte()
            };
            int count = reader.ReadByte();
            if (!Enum.IsDefined(material.Feature) || !Enum.IsDefined(material.SpecializedKind) || count > 4 || count == 1 || (count != 0) != (material.Feature == HdrpLitFeature.Layered))
                throw new InvalidDataException("Invalid HDRP material or layer count.");
            var layers = new HdrpLitLayer[count];
            if (count > 0)
            {
                material = material with
                {
                    LayerMaskMapping = reader.ReadByte(),
                    LayerMaskWorldScale = reader.ReadSingle(),
                    HeightBlend = reader.ReadBoolean(),
                    HeightTransition = reader.ReadSingle(),
                    MainLayerInfluence = reader.ReadBoolean()
                };
            }
            for (int i = 0; i < count; i++)
                layers[i] = new(ReadVec4(reader), ReadVec4(reader), reader.ReadSingle(), reader.ReadSingle(),
                    reader.ReadSingle(), ReadVec4(reader), reader.ReadSingle(), reader.ReadSingle(),
                    reader.ReadByte(), reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle(),
                    reader.ReadSingle(), reader.ReadSingle(), reader.ReadByte());
            int mapCount = reader.ReadByte();
            int mapLimit = count > 0 ? 15 : 4;
            if (mapCount > mapLimit) throw new InvalidDataException("Invalid HDRP map count.");
            var maps = new HdrpLitMap[mapCount];
            for (int i = 0; i < mapCount; i++)
            {
                maps[i] = new(reader.ReadString(), reader.ReadByte(), reader.ReadBoolean(), TextureIndex: reader.ReadInt32());
                if (maps[i].Slot >= mapLimit) throw new InvalidDataException("Invalid HDRP map slot.");
            }
            return material with { Maps = maps, Layers = layers };
        }

        private static void WriteNullableVec2(BinaryWriter bw, System.Numerics.Vector2? value)
        {
            bw.Write(value.HasValue);
            if (value is { } v)
            {
                bw.Write(v.X);
                bw.Write(v.Y);
            }
        }

        private static System.Numerics.Vector2? ReadNullableVec2(BinaryReader br) =>
            br.ReadBoolean() ? new System.Numerics.Vector2(br.ReadSingle(), br.ReadSingle()) : null;

        private static void WriteNullableVec3(BinaryWriter bw, System.Numerics.Vector3? value)
        {
            bw.Write(value.HasValue);
            if (value is { } v) WriteVec3(bw, v);
        }

        private static System.Numerics.Vector3? ReadNullableVec3(BinaryReader br) => br.ReadBoolean() ? ReadVec3(br) : null;

        private static void WriteNullableVec4(BinaryWriter bw, System.Numerics.Vector4? value)
        {
            bw.Write(value.HasValue);
            if (value is { } v) WriteVec4(bw, v);
        }

        private static System.Numerics.Vector4? ReadNullableVec4(BinaryReader br) => br.ReadBoolean() ? ReadVec4(br) : null;

        private static void WriteCollider(BinaryWriter bw, Scene3DVolumeCollider collider)
        {
            WriteVec3(bw, collider.Center);
            var q = collider.Rotation;
            WriteVec4(bw, new(q.X, q.Y, q.Z, q.W));
            WriteVec3(bw, collider.Extents);
            bw.Write(collider.Radius);
        }

        private static Scene3DVolumeCollider ReadCollider(BinaryReader br)
        {
            var center = ReadVec3(br);
            var q = ReadVec4(br);
            return new(center, new(q.X, q.Y, q.Z, q.W), ReadVec3(br), br.ReadSingle());
        }

        private static void WriteShaderVectors(BinaryWriter bw, IReadOnlyDictionary<string, System.Numerics.Vector4> values)
        {
            bw.Write(values.Count);
            foreach (var (name, value) in values)
            {
                bw.Write(name);
                WriteVec4(bw, value);
            }
        }

        private static Dictionary<string, System.Numerics.Vector4> ReadShaderVectors(BinaryReader br)
        {
            int count = br.ReadInt32();
            if (count < 0 || count > (br.BaseStream.Length - br.BaseStream.Position) / 17)
                throw new InvalidDataException("Invalid scene shader vector count.");
            var values = new Dictionary<string, System.Numerics.Vector4>(count, StringComparer.Ordinal);
            for (int i = 0; i < count; i++)
                if (!values.TryAdd(br.ReadString(), ReadVec4(br))) throw new InvalidDataException("Duplicate scene shader vector.");
            return values;
        }

        private static void WriteVec3(BinaryWriter bw, System.Numerics.Vector3 v)
        {
            bw.Write(v.X);
            bw.Write(v.Y);
            bw.Write(v.Z);
        }

        private static System.Numerics.Vector3 ReadVec3(BinaryReader br)
            => new(br.ReadSingle(), br.ReadSingle(), br.ReadSingle());

        private static void WriteVec4(BinaryWriter bw, System.Numerics.Vector4 v)
        {
            bw.Write(v.X);
            bw.Write(v.Y);
            bw.Write(v.Z);
            bw.Write(v.W);
        }

        private static System.Numerics.Vector4 ReadVec4(BinaryReader br)
            => new(br.ReadSingle(), br.ReadSingle(), br.ReadSingle(), br.ReadSingle());

        private static void WriteMat4(BinaryWriter bw, System.Numerics.Matrix4x4 m)
        {
            bw.Write(m.M11); bw.Write(m.M12); bw.Write(m.M13); bw.Write(m.M14);
            bw.Write(m.M21); bw.Write(m.M22); bw.Write(m.M23); bw.Write(m.M24);
            bw.Write(m.M31); bw.Write(m.M32); bw.Write(m.M33); bw.Write(m.M34);
            bw.Write(m.M41); bw.Write(m.M42); bw.Write(m.M43); bw.Write(m.M44);
        }

        private static System.Numerics.Matrix4x4 ReadMat4(BinaryReader br)
            => new(
                br.ReadSingle(), br.ReadSingle(), br.ReadSingle(), br.ReadSingle(),
                br.ReadSingle(), br.ReadSingle(), br.ReadSingle(), br.ReadSingle(),
                br.ReadSingle(), br.ReadSingle(), br.ReadSingle(), br.ReadSingle(),
                br.ReadSingle(), br.ReadSingle(), br.ReadSingle(), br.ReadSingle());
    }
}

using System;

namespace AssetStudio
{
    public sealed class PPtr<T> where T : Object
    {
        public int m_FileID;
        public long m_PathID;

        private SerializedFile assetsFile;
        internal SerializedFile OwnerFile => assetsFile;
        private int index = -2; //-2 - Prepare, -1 - Missing
        private int cachedAssetsFileCount = -1;
        private int cachedFileListRevision;

        public PPtr(int fileID, long pathID, SerializedFile assetsFile)
        {
            m_FileID = fileID;
            m_PathID = pathID;
            this.assetsFile = assetsFile;
        }

        public PPtr(ObjectReader reader)
        {
            m_FileID = reader.ReadInt32();
            m_PathID = reader.m_Version < SerializedFileFormatVersion.Unknown_14 ? reader.ReadInt32() : reader.ReadInt64();
            assetsFile = reader.assetsFile;
        }

        public bool TryGetAssetsFile([System.Diagnostics.CodeAnalysis.MaybeNullWhen(false)] out SerializedFile result)
        {
            result = null!;
            if (assetsFile == null)
            {
                return false;
            }

            if (m_FileID == 0)
            {
                result = assetsFile;
                return true;
            }

            var externals = assetsFile.m_Externals;
            var assetsManager = assetsFile.assetsManager;
            if (m_FileID > 0 && externals != null && m_FileID - 1 < externals.Count && assetsManager != null)
            {
                lock (assetsManager.loadLock)
                {
                    var assetsFileList = assetsManager.assetsFileList;
                    var assetsFileIndexCache = assetsManager.assetsFileIndexCache;

                    if (index == -2 || cachedFileListRevision != assetsManager.FileListRevision
                        || (index == -1 && cachedAssetsFileCount != assetsFileList.Count))
                    {
                        var m_External = externals[m_FileID - 1];
                        var name = m_External.fileName;
                        var sibling = assetsFile.GetStandaloneExternalPath(m_External);
                        var cacheKey = sibling ?? (name + "|" + m_External.pathName);
                        if (!assetsFileIndexCache.TryGetValue(cacheKey, out index) || index < 0)
                        {
                            index = sibling == null
                                ? assetsFileList.FindIndex(x => IsExternalFileMatch(x, m_External))
                                : assetsFileList.FindIndex(x => string.Equals(x.originalPath, sibling,
                                    OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal));
                            if (index >= 0)
                            {
                                assetsFileIndexCache[cacheKey] = index;
                            }
                        }
                        cachedAssetsFileCount = assetsFileList.Count;
                        cachedFileListRevision = assetsManager.FileListRevision;
                    }

                    if (index >= 0 && index < assetsFileList.Count)
                    {
                        result = assetsFileList[index];
                        return true;
                    }
                }
            }

            return false;
        }

        public bool TryGet([System.Diagnostics.CodeAnalysis.MaybeNullWhen(false)] out T result)
        {
            if (TryGetAssetsFile(out var sourceFile))
            {
                if (TryGetObject(sourceFile, out result))
                    return true;
            }

            if (TryGetObjectFromLoadedFiles(out result))
                return true;

            result = null!;
            return false;
        }

        public bool TryGet<T2>([System.Diagnostics.CodeAnalysis.MaybeNullWhen(false)] out T2 result) where T2 : Object
        {
            if (TryGetAssetsFile(out var sourceFile))
            {
                if (TryGetObject(sourceFile, out result))
                    return true;
            }

            if (TryGetObjectFromLoadedFiles(out result))
                return true;

            result = null!;
            return false;
        }

        public void ResetCache()
        {
            var loadLock = assetsFile?.assetsManager?.loadLock;
            if (loadLock != null)
            {
                lock (loadLock)
                {
                    index = -2;
                    cachedAssetsFileCount = -1;
                }
            }
            else
            {
                index = -2;
                cachedAssetsFileCount = -1;
            }
        }

        private bool TryGetObject<TObject>(SerializedFile sourceFile, [System.Diagnostics.CodeAnalysis.MaybeNullWhen(false)] out TObject result) where TObject : Object
        {
            if (sourceFile == null)
            {
                result = null!;
                return false;
            }

            // SerializedFile.TryGetObject synchronizes on the file's internal objectCollectionLock,
            // the same lock used by AddObject/RemoveObject (lazy materialization / LRU eviction).
            // If the target object is already materialized in sourceFile with an incompatible runtime type
            // (for example a BoxCollider/MeshCollider instantiated as plain Object queried as Component),
            // return false immediately without falling through to ProjectIndex.GetHandle / ResolveHandle.
            if (sourceFile.TryGetObject(m_PathID, out var existing) && existing != null)
            {
                if (existing is TObject existingObject)
                {
                    result = existingObject;
                    return true;
                }

                result = null!;
                return false;
            }

            // Fast-reject unmaterialized objects whose ClassID cannot instantiate a TObject subclass
            // before touching ProjectIndex or cloning a FileReader.
            if (typeof(TObject) != typeof(Object)
                && sourceFile.TryGetObjectClassId(m_PathID, out int classId)
                && !AssetsManager.IsClassIdCompatibleWith<TObject>(ClassIDTypeHelper.FromClassId(classId)))
            {
                result = null!;
                return false;
            }

            var manager = sourceFile.assetsManager;
            var arena = manager?.ProjectIndex?.Arena;
            if (manager != null && arena != null)
            {
                var origin = AssetHandleOrigin.Intern(sourceFile);
                var key = new AssetHandleKey(origin.KeyOriginId, m_PathID);
                if (arena.TryGetIndex(key, out int arenaIndex))
                {
                    var existingArenaObj = arena.GetRealObject(arenaIndex);
                    if (existingArenaObj != null)
                    {
                        if (existingArenaObj is TObject cachedObject)
                        {
                            result = cachedObject;
                            return true;
                        }

                        result = null!;
                        return false;
                    }

                    if (typeof(TObject) != typeof(Object))
                    {
                        var arenaType = arena.GetType(arenaIndex);
                        if (arenaType != ClassIDType.UnknownType
                            && !AssetsManager.IsClassIdCompatibleWith<TObject>(arenaType))
                        {
                            result = null!;
                            return false;
                        }
                    }

                    if (arena.TryMaterializeHandle(arenaIndex, out var handle) && handle != null)
                    {
                        var obj = manager.ResolveHandle(handle);
                        if (obj is TObject variable)
                        {
                            result = variable;
                            return true;
                        }
                    }
                }
            }

            result = null!;
            return false;
        }

        private bool TryGetObjectFromLoadedFiles<TObject>([System.Diagnostics.CodeAnalysis.MaybeNullWhen(false)] out TObject result) where TObject : Object
        {
            result = null!;
            var manager = assetsFile?.assetsManager;
            if (m_FileID <= 0 || assetsFile == null || manager == null)
            {
                return false;
            }

            if (assetsFile.m_Externals is { } externals && m_FileID <= externals.Count
                && assetsFile.GetStandaloneExternalPath(externals[m_FileID - 1]) != null)
                return false;

            System.Collections.Generic.List<SerializedFile> filesSnapshot;
            lock (manager.loadLock)
            {
                filesSnapshot = new System.Collections.Generic.List<SerializedFile>(manager.assetsFileList);
            }

            var arena = manager.ProjectIndex?.Arena;
            SerializedFile? singleCandidate = null;
            int singleSnapshotIndex = 0;
            System.Collections.Generic.List<(SerializedFile File, int Score, int SnapshotIndex)>? scoredCandidates = null;
            string? refDir = null;
            string? refName = null;

            for (int snapshotIndex = 0; snapshotIndex < filesSnapshot.Count; snapshotIndex++)
            {
                var sourceFile = filesSnapshot[snapshotIndex];
                if (sourceFile == assetsFile)
                {
                    continue;
                }

                if (!IsCandidateCompatibleWithoutMaterializing<TObject>(sourceFile, arena))
                {
                    continue;
                }

                if (singleCandidate == null)
                {
                    singleCandidate = sourceFile;
                    singleSnapshotIndex = snapshotIndex;
                }
                else
                {
                    if (scoredCandidates == null)
                    {
                        refDir = System.IO.Path.GetDirectoryName(assetsFile.fullName) ?? string.Empty;
                        refName = System.IO.Path.GetFileNameWithoutExtension(assetsFile.fullName) ?? string.Empty;
                        scoredCandidates = new System.Collections.Generic.List<(SerializedFile File, int Score, int SnapshotIndex)>
                        {
                            (singleCandidate, ScoreCandidateFile(singleCandidate, assetsFile, refDir, refName), singleSnapshotIndex)
                        };
                    }

                    scoredCandidates.Add((sourceFile, ScoreCandidateFile(sourceFile, assetsFile, refDir!, refName!), snapshotIndex));
                }
            }

            if (singleCandidate == null)
            {
                return false;
            }

            if (scoredCandidates == null)
            {
                return TryGetObject(singleCandidate, out result);
            }

            scoredCandidates.Sort(static (a, b) =>
            {
                int cmp = b.Score.CompareTo(a.Score);
                return cmp != 0 ? cmp : a.SnapshotIndex.CompareTo(b.SnapshotIndex);
            });
            for (int i = 0; i < scoredCandidates.Count; i++)
            {
                if (TryGetObject(scoredCandidates[i].File, out result))
                {
                    return true;
                }
            }

            result = null!;
            return false;
        }

        private bool IsCandidateCompatibleWithoutMaterializing<TObject>(SerializedFile sourceFile, AssetIndexArena? arena) where TObject : Object
        {
            if (sourceFile.TryGetObject(m_PathID, out var existing) && existing != null)
            {
                return existing is TObject;
            }

            if (sourceFile.TryGetObjectMetadata(m_PathID, out _, out _, out int classId, out _))
            {
                return typeof(TObject) == typeof(Object)
                    || AssetsManager.IsClassIdCompatibleWith<TObject>(ClassIDTypeHelper.FromClassId(classId));
            }

            if (arena != null)
            {
                var origin = AssetHandleOrigin.Intern(sourceFile);
                if (arena.TryGetIndex(new AssetHandleKey(origin.KeyOriginId, m_PathID), out int arenaIndex))
                {
                    var existingArenaObj = arena.GetRealObject(arenaIndex);
                    if (existingArenaObj != null)
                    {
                        return existingArenaObj is TObject;
                    }

                    if (typeof(TObject) == typeof(Object))
                    {
                        return true;
                    }

                    var arenaType = arena.GetType(arenaIndex);
                    return arenaType == ClassIDType.UnknownType
                        || AssetsManager.IsClassIdCompatibleWith<TObject>(arenaType);
                }
            }

            return false;
        }

        private static int ScoreCandidateFile(SerializedFile candidateFile, SerializedFile refFile, string refDir, string refName)
        {
            int score = 0;

            var candidateDir = System.IO.Path.GetDirectoryName(candidateFile.fullName) ?? string.Empty;
            if (string.Equals(candidateDir, refDir, StringComparison.OrdinalIgnoreCase))
            {
                score += 10;
            }

            var candidateName = System.IO.Path.GetFileNameWithoutExtension(candidateFile.fullName) ?? string.Empty;
            if (string.Equals(candidateName, refName, StringComparison.OrdinalIgnoreCase))
            {
                score += 50;
            }
            else if (candidateName.Contains(refName, StringComparison.OrdinalIgnoreCase) || refName.Contains(candidateName, StringComparison.OrdinalIgnoreCase))
            {
                score += 20;
            }

            if (string.Equals(candidateFile.originalPath, refFile.originalPath, StringComparison.OrdinalIgnoreCase))
            {
                score += 100;
            }

            return score;
        }

        private static bool IsExternalFileMatch(SerializedFile candidate, FileIdentifier external)
        {
            var externalFileName = NormalizeFileName(external.fileName);
            if (!string.IsNullOrEmpty(externalFileName)
                && (EqualsIgnoreCase(NormalizeFileName(candidate.fileName), externalFileName)
                    || EqualsIgnoreCase(NormalizeFileName(candidate.originalPath), externalFileName)
                    || EqualsIgnoreCase(NormalizeFileName(candidate.fullName), externalFileName)))
            {
                return true;
            }

            var externalPathFileName = NormalizeFileName(external.pathName);
            return !string.IsNullOrEmpty(externalPathFileName)
                && (EqualsIgnoreCase(NormalizeFileName(candidate.fileName), externalPathFileName)
                    || EqualsIgnoreCase(NormalizeFileName(candidate.originalPath), externalPathFileName)
                    || EqualsIgnoreCase(NormalizeFileName(candidate.fullName), externalPathFileName));
        }

        private static string NormalizeFileName(string path)
        {
            if (string.IsNullOrEmpty(path))
            {
                return path;
            }

            var normalized = path.Replace('\\', '/').TrimEnd('/');
            var slash = normalized.LastIndexOf('/');
            return slash >= 0 ? normalized.Substring(slash + 1) : normalized;
        }

        private static bool EqualsIgnoreCase(string left, string right)
        {
            return string.Equals(left, right, StringComparison.OrdinalIgnoreCase);
        }

        public void Set(T m_Object)
        {
            var name = m_Object.assetsFile.fileName;
            if (string.Equals(assetsFile.fileName, name, StringComparison.OrdinalIgnoreCase))
            {
                m_FileID = 0;
            }
            else
            {
                m_FileID = assetsFile.m_Externals.FindIndex(x => string.Equals(x.fileName, name, StringComparison.OrdinalIgnoreCase));
                if (m_FileID == -1)
                {
                    assetsFile.m_Externals.Add(new FileIdentifier
                    {
                        fileName = m_Object.assetsFile.fileName
                    });
                    m_FileID = assetsFile.m_Externals.Count;
                }
                else
                {
                    m_FileID += 1;
                }
            }

            m_PathID = m_Object.m_PathID;
            ResetCache();
        }

        public bool IsNull => m_PathID == 0 || m_FileID < 0;
    }
}

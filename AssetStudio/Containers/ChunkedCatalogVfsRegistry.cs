#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Security.Cryptography;
using System.Threading;

namespace AssetStudio.Containers
{
    /// <summary>
    /// Diagnostic metadata emitted when a directory tree contains chunked catalog VFS files
    /// that cannot be decrypted with any currently registered profile.
    /// </summary>
    public sealed class ChunkedVfsBarrierInfo
    {
        public IReadOnlyList<string> CatalogPaths { get; }
        public IReadOnlyDictionary<string, int> ChunkCountsByCatalogPath { get; }
        public IReadOnlyDictionary<string, StreamEncryptionBarrier> BarriersByCatalogPath { get; }
        public IReadOnlySet<string> ChunkPaths { get; }
        public int TotalChunkFileCount { get; }

        internal ChunkedVfsBarrierInfo(
            List<string> catalogPaths,
            Dictionary<string, int> chunkCountsByCatalogPath,
            Dictionary<string, StreamEncryptionBarrier> barriersByCatalogPath,
            HashSet<string> chunkPaths,
            int totalChunkFileCount)
        {
            CatalogPaths = catalogPaths;
            ChunkCountsByCatalogPath = chunkCountsByCatalogPath;
            BarriersByCatalogPath = barriersByCatalogPath;
            ChunkPaths = chunkPaths;
            TotalChunkFileCount = totalChunkFileCount;
        }
    }

    /// <summary>
    /// Process-wide thread-safe registry of user-supplied <see cref="ChunkedCatalogVfsProfile"/> definitions
    /// and bounded cache of active <see cref="ChunkedCatalogVfsReader"/> instances for on-demand virtual
    /// entry streaming (<c>chunk.chk!relative/entry/path</c>).
    /// </summary>
    public static class ChunkedCatalogVfsRegistry
    {
        public const string MissingProfileBarrierProviderId = "ChunkedCatalogVfsMissingProfile";
        private const int MaxCachedReaders = 8;

        private static readonly object RegistryLock = new();
        private static readonly List<ChunkedCatalogVfsProfile> RegisteredProfiles = new();
        private static readonly LinkedList<CachedReaderEntry> CachedReaders = new();
        private static readonly ChunkedCatalogVfsProfile BuiltInPlaintextProfile =
            ChunkedCatalogVfsProfile.CreatePlaintextDefault();

        private sealed class CachedReaderEntry
        {
            public string NormalizedRoot { get; }
            public ChunkedCatalogVfsReader Reader { get; }

            public CachedReaderEntry(string normalizedRoot, ChunkedCatalogVfsReader reader)
            {
                NormalizedRoot = normalizedRoot;
                Reader = reader;
            }
        }

        public static void RegisterProfile(ChunkedCatalogVfsProfile profile)
        {
            ArgumentNullException.ThrowIfNull(profile);
            var copy = profile.Clone();
            if (string.IsNullOrWhiteSpace(copy.ProfileId))
            {
                copy.ProfileId = $"chunked-vfs-{Guid.NewGuid():N}".Substring(0, 20);
            }

            if (!copy.Validate(out string? error))
            {
                throw new ArgumentException($"Invalid ChunkedCatalogVfsProfile '{copy.ProfileId}': {error}", nameof(profile));
            }

            List<ChunkedCatalogVfsReader> toDispose;
            lock (RegistryLock)
            {
                RegisteredProfiles.RemoveAll(p => string.Equals(p.ProfileId, copy.ProfileId, StringComparison.OrdinalIgnoreCase));
                RegisteredProfiles.Add(copy);
                toDispose = DetachAllCachedReadersLocked();
            }

            DisposeReaders(toDispose);
        }

        public static bool UnregisterProfile(string profileId)
        {
            if (string.IsNullOrWhiteSpace(profileId))
            {
                return false;
            }

            bool removed;
            List<ChunkedCatalogVfsReader> toDispose;
            lock (RegistryLock)
            {
                removed = RegisteredProfiles.RemoveAll(p => string.Equals(p.ProfileId, profileId, StringComparison.OrdinalIgnoreCase)) > 0;
                toDispose = removed ? DetachAllCachedReadersLocked() : new List<ChunkedCatalogVfsReader>(0);
            }

            DisposeReaders(toDispose);
            return removed;
        }

        public static void ClearProfiles()
        {
            List<ChunkedCatalogVfsReader> toDispose;
            lock (RegistryLock)
            {
                RegisteredProfiles.Clear();
                toDispose = DetachAllCachedReadersLocked();
            }

            DisposeReaders(toDispose);
        }

        public static void ClearCachedReaders()
        {
            List<ChunkedCatalogVfsReader> toDispose;
            lock (RegistryLock)
            {
                toDispose = DetachAllCachedReadersLocked();
            }

            DisposeReaders(toDispose);
        }

        public static IReadOnlyList<ChunkedCatalogVfsProfile> GetRegisteredProfiles()
        {
            lock (RegistryLock)
            {
                if (RegisteredProfiles.Count == 0)
                {
                    return Array.Empty<ChunkedCatalogVfsProfile>();
                }

                var snapshot = new ChunkedCatalogVfsProfile[RegisteredProfiles.Count];
                for (int i = 0; i < RegisteredProfiles.Count; i++)
                {
                    snapshot[i] = RegisteredProfiles[i].Clone();
                }
                return snapshot;
            }
        }

        /// <summary>
        /// Attempts to open a chunked catalog VFS tree beneath <paramref name="rootPath"/> using enabled
        /// user-registered profiles first, then falling back to the built-in keyless plaintext catalog profile.
        /// Caller owns the returned <see cref="ChunkedCatalogVfsReader"/> and must dispose it.
        /// </summary>
        public static bool TryOpenRoot(
            string rootPath,
            [NotNullWhen(true)] out ChunkedCatalogVfsReader? reader,
            CancellationToken cancellationToken = default)
        {
            reader = null;
            if (string.IsNullOrWhiteSpace(rootPath) || !Directory.Exists(rootPath))
            {
                return false;
            }

            var profiles = GetEnabledProfilesSnapshot();
            for (int i = 0; i < profiles.Length; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (ChunkedCatalogVfsReader.TryOpen(rootPath, profiles[i], out reader, cancellationToken))
                {
                    return true;
                }
            }

            cancellationToken.ThrowIfCancellationRequested();
            return ChunkedCatalogVfsReader.TryOpen(rootPath, BuiltInPlaintextProfile, out reader, cancellationToken);
        }

        /// <summary>
        /// Opens a lazy, seekable stream for a virtual chunked VFS path (<c>chunk_path!relative/entry/path</c>)
        /// using the bounded reader cache so repeated loads reuse parsed catalog metadata and shared OS handles.
        /// </summary>
        public static bool TryOpenVirtualEntry(
            string virtualPath,
            [NotNullWhen(true)] out Stream? stream,
            [NotNullWhen(true)] out string? entryName)
        {
            stream = null;
            entryName = null;

            if (string.IsNullOrWhiteSpace(virtualPath)
                || !ArchiveContainerReader.TrySplitVirtualPath(virtualPath, out string physicalChunkPath, out _))
            {
                return false;
            }

            string normalizedChunkPath = ChunkedCatalogVfsReader.NormalizePathKey(physicalChunkPath);

            // 1. Fast path: check already-cached open readers covering this chunk path.
            lock (RegistryLock)
            {
                var node = CachedReaders.First;
                while (node != null)
                {
                    var cached = node.Value;
                    if (IsPathUnderRoot(normalizedChunkPath, cached.NormalizedRoot)
                        && cached.Reader.TryOpenVirtualStream(virtualPath, out stream, out entryName))
                    {
                        if (node != CachedReaders.First)
                        {
                            CachedReaders.Remove(node);
                            CachedReaders.AddFirst(node);
                        }
                        return true;
                    }
                    node = node.Next;
                }
            }

            // 2. Cold path: probe bounded ancestor roots (multi-layer overlay root first, then single group dir).
            var candidateRoots = ResolveCandidateVfsRoots(normalizedChunkPath);
            for (int c = 0; c < candidateRoots.Count; c++)
            {
                string candidateRoot = candidateRoots[c];
                if (string.IsNullOrEmpty(candidateRoot) || !Directory.Exists(candidateRoot))
                {
                    continue;
                }

                if (!TryOpenRoot(candidateRoot, out var openedReader) || openedReader == null)
                {
                    continue;
                }

                string normalizedRoot = ChunkedCatalogVfsReader.NormalizePathKey(openedReader.RootPath)
                    .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

                ChunkedCatalogVfsReader? evictedToDispose = null;
                bool opened;
                lock (RegistryLock)
                {
                    var existing = FindCachedNodeLocked(normalizedRoot);
                    if (existing != null)
                    {
                        evictedToDispose = openedReader;
                        opened = existing.Value.Reader.TryOpenVirtualStream(virtualPath, out stream, out entryName);
                        if (existing != CachedReaders.First)
                        {
                            CachedReaders.Remove(existing);
                            CachedReaders.AddFirst(existing);
                        }
                    }
                    else
                    {
                        opened = openedReader.TryOpenVirtualStream(virtualPath, out stream, out entryName);
                        if (opened)
                        {
                            CachedReaders.AddFirst(new CachedReaderEntry(normalizedRoot, openedReader));
                            if (CachedReaders.Count > MaxCachedReaders && CachedReaders.Last != null)
                            {
                                evictedToDispose = CachedReaders.Last.Value.Reader;
                                CachedReaders.RemoveLast();
                            }
                        }
                        else
                        {
                            evictedToDispose = openedReader;
                        }
                    }
                }

                evictedToDispose?.Dispose();
                if (opened && stream != null && entryName != null)
                {
                    return true;
                }
            }

            return false;
        }

        /// <summary>
        /// Inspects discovered physical file paths to detect chunked binary catalog VFS trees
        /// that could not be unlocked by any registered profile or plaintext parser.
        /// Never reads chunk blob payloads; reads at most 16 bytes from candidate catalog headers.
        /// </summary>
        public static bool HasChunkedCatalogFilesWithoutProfile(
            string rootPath,
            IReadOnlyList<string> discoveredFiles,
            [NotNullWhen(true)] out ChunkedVfsBarrierInfo? barrierInfo)
        {
            barrierInfo = null;
            if (string.IsNullOrWhiteSpace(rootPath) || discoveredFiles == null || discoveredFiles.Count == 0)
            {
                return false;
            }

            HashSet<string> catalogExtensions =
            [
                with(StringComparer.OrdinalIgnoreCase),
                ChunkedCatalogVfsProfile.DefaultCatalogExtension
            ];
            HashSet<string> chunkExtensions =
            [
                with(StringComparer.OrdinalIgnoreCase),
                ChunkedCatalogVfsProfile.DefaultChunkExtension
            ];

            var profiles = GetEnabledProfilesSnapshot();
            for (int i = 0; i < profiles.Length; i++)
            {
                catalogExtensions.Add(profiles[i].NormalizedCatalogExtension);
                chunkExtensions.Add(profiles[i].NormalizedChunkExtension);
            }

            var catalogsByDir = new Dictionary<string, List<string>>(SafePathValidator.PathComparer);
            var chunkPathsByDir = new Dictionary<string, List<string>>(SafePathValidator.PathComparer);
            var chunkCountByDir = new Dictionary<string, int>(SafePathValidator.PathComparer);
            var hexChunkCountByDir = new Dictionary<string, int>(SafePathValidator.PathComparer);

            for (int i = 0; i < discoveredFiles.Count; i++)
            {
                string file = discoveredFiles[i];
                if (string.IsNullOrEmpty(file))
                {
                    continue;
                }

                string ext = Path.GetExtension(file);
                if (string.IsNullOrEmpty(ext))
                {
                    continue;
                }

                string? dir = Path.GetDirectoryName(file);
                if (string.IsNullOrEmpty(dir))
                {
                    continue;
                }

                if (catalogExtensions.Contains(ext))
                {
                    if (!catalogsByDir.TryGetValue(dir, out var list))
                    {
                        list = new List<string>(1);
                        catalogsByDir[dir] = list;
                    }
                    list.Add(file);
                }
                else if (chunkExtensions.Contains(ext))
                {
                    if (!chunkPathsByDir.TryGetValue(dir, out var chunkList))
                    {
                        chunkList = new List<string>();
                        chunkPathsByDir[dir] = chunkList;
                    }
                    chunkList.Add(file);
                    chunkCountByDir[dir] = chunkCountByDir.TryGetValue(dir, out int cur) ? cur + 1 : 1;
                    string stem = Path.GetFileNameWithoutExtension(file);
                    if (IsHexString(stem, 32))
                    {
                        hexChunkCountByDir[dir] = hexChunkCountByDir.TryGetValue(dir, out int hcur) ? hcur + 1 : 1;
                    }
                }
            }

            if (catalogsByDir.Count == 0)
            {
                return false;
            }

            var matchedCatalogs = new List<string>();
            var chunkCountsByCatalog = new Dictionary<string, int>(SafePathValidator.PathComparer);
            var barriersByCatalog = new Dictionary<string, StreamEncryptionBarrier>(SafePathValidator.PathComparer);
            var matchedChunkPaths = new HashSet<string>(SafePathValidator.PathComparer);
            int totalChunks = 0;

            foreach (var kvp in catalogsByDir)
            {
                string dir = kvp.Key;
                string dirName = Path.GetFileName(dir);
                chunkCountByDir.TryGetValue(dir, out int dirChunks);
                hexChunkCountByDir.TryGetValue(dir, out int dirHexChunks);
                bool dirMatched = false;

                foreach (string catPath in kvp.Value)
                {
                    string stem = Path.GetFileNameWithoutExtension(catPath);
                    bool dirNameMatchesStem = !string.IsNullOrEmpty(dirName)
                        && string.Equals(dirName, stem, StringComparison.OrdinalIgnoreCase);

                    // Require a clear chunked catalog structure: either sibling chunk blobs exist,
                    // or <hexDir>/<hexDir>.blc layout (empty patch/overlay catalog group).
                    bool looksLikeChunkedCatalog = dirHexChunks > 0
                        || dirChunks > 0
                        || (dirNameMatchesStem && IsHexString(dirName, 8));
                    if (!looksLikeChunkedCatalog)
                    {
                        continue;
                    }

                    long catLength;
                    string prefixHex;
                    try
                    {
                        var fi = new FileInfo(catPath);
                        if (!fi.Exists || fi.Length < 16)
                        {
                            continue;
                        }
                        catLength = fi.Length;
                        prefixHex = ReadHeaderPrefixHex(catPath, 16);
                    }
                    catch (IOException)
                    {
                        continue;
                    }
                    catch (UnauthorizedAccessException)
                    {
                        continue;
                    }

                    string normalizedCat = ChunkedCatalogVfsReader.NormalizePathKey(catPath);
                    matchedCatalogs.Add(normalizedCat);
                    chunkCountsByCatalog[normalizedCat] = dirChunks;
                    totalChunks += dirChunks;
                    dirMatched = true;

                    var candidates = new[]
                    {
                        new DetectedCipherCandidate(
                            CipherAlgorithm: StreamCipherAlgorithm.ChaCha20,
                            SchemeId: "chunked-catalog-vfs-chacha20",
                            DisplayName: "Chunked Catalog VFS (ChaCha20 + CRC32)",
                            Confidence: 0.96,
                            Evidence: dirChunks > 0
                                ? $"Binary catalog index ({catLength:N0} B) paired with {dirChunks:N0} content-addressed chunk blob(s)."
                                : $"Binary catalog index ({catLength:N0} B) matching chunked VFS group layout.",
                            SuggestedSkipBytes: 0,
                            SuggestedRangeStart: 0,
                            SuggestedRangeLength: -1,
                            SuggestedPkcs7: false,
                            SuggestedIvFromPrefix: true)
                    };

                    string fileName = Path.GetFileName(catPath);
                    string reason = dirChunks > 0
                        ? $"Encrypted chunked catalog VFS container ('{fileName}', {dirChunks:N0} chunk blob(s)) requires a user-supplied decryption profile (for example a 32-byte ChaCha20 key with 12-byte prefix nonce and initial counter 1; prefix: {prefixHex})."
                        : $"Encrypted chunked catalog VFS container ('{fileName}') requires a user-supplied decryption profile (for example a 32-byte ChaCha20 key with 12-byte prefix nonce and initial counter 1; prefix: {prefixHex}).";

                    barriersByCatalog[normalizedCat] = new StreamEncryptionBarrier(
                        providerId: MissingProfileBarrierProviderId,
                        filePath: catPath,
                        reason: reason,
                        confidence: 0.96,
                        headerPrefixHex: prefixHex,
                        candidateAlgorithms: candidates);
                }

                if (dirMatched && chunkPathsByDir.TryGetValue(dir, out var dirChunkList))
                {
                    for (int ci = 0; ci < dirChunkList.Count; ci++)
                    {
                        matchedChunkPaths.Add(ChunkedCatalogVfsReader.NormalizePathKey(dirChunkList[ci]));
                    }
                }
            }

            if (matchedCatalogs.Count == 0)
            {
                return false;
            }

            matchedCatalogs.Sort(SafePathValidator.PathComparer);
            barrierInfo = new ChunkedVfsBarrierInfo(
                matchedCatalogs,
                chunkCountsByCatalog,
                barriersByCatalog,
                matchedChunkPaths,
                totalChunks);
            return true;
        }

        internal static bool AppendDigestContribution(IncrementalHash hasher)
        {
            var profiles = GetEnabledProfilesSnapshot();
            if (profiles.Length == 0)
            {
                return false;
            }

            Array.Sort(profiles, static (a, b) => StringComparer.Ordinal.Compare(a.ProfileId ?? string.Empty, b.ProfileId ?? string.Empty));
            for (int i = 0; i < profiles.Length; i++)
            {
                profiles[i].AppendDigestContribution(hasher);
            }

            return true;
        }

        internal static bool HasEnabledProfiles()
        {
            lock (RegistryLock)
            {
                for (int i = 0; i < RegisteredProfiles.Count; i++)
                {
                    if (RegisteredProfiles[i].Enabled)
                    {
                        return true;
                    }
                }
                return false;
            }
        }

        private static ChunkedCatalogVfsProfile[] GetEnabledProfilesSnapshot()
        {
            lock (RegistryLock)
            {
                if (RegisteredProfiles.Count == 0)
                {
                    return Array.Empty<ChunkedCatalogVfsProfile>();
                }

                var enabled = new List<ChunkedCatalogVfsProfile>(RegisteredProfiles.Count);
                for (int i = 0; i < RegisteredProfiles.Count; i++)
                {
                    if (RegisteredProfiles[i].Enabled)
                    {
                        enabled.Add(RegisteredProfiles[i].Clone());
                    }
                }
                return enabled.Count == 0 ? Array.Empty<ChunkedCatalogVfsProfile>() : enabled.ToArray();
            }
        }

        private static LinkedListNode<CachedReaderEntry>? FindCachedNodeLocked(string normalizedRoot)
        {
            var node = CachedReaders.First;
            while (node != null)
            {
                if (string.Equals(node.Value.NormalizedRoot, normalizedRoot, SafePathValidator.PathComparison))
                {
                    return node;
                }
                node = node.Next;
            }
            return null;
        }

        private static List<ChunkedCatalogVfsReader> DetachAllCachedReadersLocked()
        {
            var list = new List<ChunkedCatalogVfsReader>(CachedReaders.Count);
            var node = CachedReaders.First;
            while (node != null)
            {
                list.Add(node.Value.Reader);
                node = node.Next;
            }
            CachedReaders.Clear();
            return list;
        }

        private static void DisposeReaders(List<ChunkedCatalogVfsReader> readers)
        {
            for (int i = 0; i < readers.Count; i++)
            {
                try
                {
                    readers[i].Dispose();
                }
                catch
                {
                    // Ignore dispose failures during cache teardown.
                }
            }
        }

        private static bool IsPathUnderRoot(string normalizedPath, string normalizedRoot)
        {
            if (string.IsNullOrEmpty(normalizedRoot))
            {
                return false;
            }

            return string.Equals(normalizedPath, normalizedRoot, SafePathValidator.PathComparison)
                || normalizedPath.StartsWith(normalizedRoot + Path.DirectorySeparatorChar, SafePathValidator.PathComparison);
        }

        private static List<string> ResolveCandidateVfsRoots(string normalizedChunkPath)
        {
            var candidates = new List<string>(3);
            string? groupDir = Path.GetDirectoryName(normalizedChunkPath);
            if (string.IsNullOrEmpty(groupDir))
            {
                return candidates;
            }

            string groupName = Path.GetFileName(groupDir);
            string? parent1 = Path.GetDirectoryName(groupDir);
            string? parent2 = !string.IsNullOrEmpty(parent1) ? Path.GetDirectoryName(parent1) : null;
            string? parent3 = !string.IsNullOrEmpty(parent2) ? Path.GetDirectoryName(parent2) : null;

            // Multi-layer layout: <projectRoot>/<layerA>/<vfsSubdir>/<groupDir>/<chunk>.chk
            // Only climb to parent3 when sibling layer directories contain the same vfsSubdir name.
            if (!string.IsNullOrEmpty(parent3)
                && !string.IsNullOrEmpty(parent1)
                && !IsSystemTempOrDriveRoot(parent3))
            {
                string vfsSubdirName = Path.GetFileName(parent1);
                if (!string.IsNullOrEmpty(vfsSubdirName) && CountSiblingSubdirsContaining(parent3, vfsSubdirName) >= 2)
                {
                    candidates.Add(parent3);
                }
            }

            // Two-layer layout without intermediate VFS subdir: <projectRoot>/<layerA>/<groupDir>/<chunk>.chk
            if (!string.IsNullOrEmpty(parent2)
                && !string.IsNullOrEmpty(groupName)
                && !IsSystemTempOrDriveRoot(parent2)
                && CountSiblingSubdirsContaining(parent2, groupName) >= 2)
            {
                candidates.Add(parent2);
            }

            // Single-layer VFS root (<vfsRoot>/<groupDir>/<chunk>.chk) when parent1 is not temp/drive root.
            if (!string.IsNullOrEmpty(parent1) && !IsSystemTempOrDriveRoot(parent1))
            {
                candidates.Add(parent1);
            }

            // Direct group directory containing both catalog and chunk.
            candidates.Add(groupDir);
            return candidates;
        }

        private static int CountSiblingSubdirsContaining(string parentDir, string childName)
        {
            int matches = 0;
            try
            {
                foreach (string sub in Directory.EnumerateDirectories(parentDir))
                {
                    if (Directory.Exists(Path.Combine(sub, childName)))
                    {
                        matches++;
                        if (matches >= 2)
                        {
                            return matches;
                        }
                    }
                }
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
            return matches;
        }

        private static bool IsSystemTempOrDriveRoot(string dir)
        {
            string norm = dir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (string.IsNullOrEmpty(norm) || Path.GetDirectoryName(norm) == null)
            {
                return true;
            }

            string tempRoot = Path.GetFullPath(Path.GetTempPath())
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (string.Equals(norm, tempRoot, SafePathValidator.PathComparison))
            {
                return true;
            }

            try
            {
                var options = AssetStudio.Storage.TempStorageRouter.Default.GetCurrentOptions();
                if (options.ConfiguredTempDirectories != null)
                {
                    for (int i = 0; i < options.ConfiguredTempDirectories.Count; i++)
                    {
                        string configured = options.ConfiguredTempDirectories[i];
                        if (!string.IsNullOrWhiteSpace(configured)
                            && string.Equals(norm, AssetStudio.Storage.StoragePathProtection.NormalizeFullPath(configured), SafePathValidator.PathComparison))
                        {
                            return true;
                        }
                    }
                }

                string? envTempDirs = Environment.GetEnvironmentVariable("ASSETSTUDIO_TEMP_DIRS");
                if (!string.IsNullOrWhiteSpace(envTempDirs))
                {
                    string[] split = envTempDirs.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                    for (int i = 0; i < split.Length; i++)
                    {
                        if (!string.IsNullOrWhiteSpace(split[i])
                            && string.Equals(norm, AssetStudio.Storage.StoragePathProtection.NormalizeFullPath(split[i]), SafePathValidator.PathComparison))
                        {
                            return true;
                        }
                    }
                }

                string? envTempDir = Environment.GetEnvironmentVariable("ASSETSTUDIO_TEMP_DIR");
                if (!string.IsNullOrWhiteSpace(envTempDir)
                    && string.Equals(norm, AssetStudio.Storage.StoragePathProtection.NormalizeFullPath(envTempDir), SafePathValidator.PathComparison))
                {
                    return true;
                }
            }
            catch
            {
            }

            return false;
        }

        private static bool IsHexString(string? value, int expectedLength)
        {
            if (string.IsNullOrEmpty(value) || value.Length != expectedLength)
            {
                return false;
            }

            for (int i = 0; i < value.Length; i++)
            {
                char c = value[i];
                bool isHex = (c >= '0' && c <= '9')
                    || (c >= 'a' && c <= 'f')
                    || (c >= 'A' && c <= 'F');
                if (!isHex)
                {
                    return false;
                }
            }

            return true;
        }

        private static string ReadHeaderPrefixHex(string path, int maxBytes)
        {
            Span<byte> buf = stackalloc byte[Math.Min(maxBytes, 32)];
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            int read = fs.Read(buf);
            return UnityHeaderProbe.FormatHexPrefix(buf.Slice(0, read), maxBytes);
        }
    }
}

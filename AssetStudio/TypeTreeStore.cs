using System;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Linq;
using System.Threading;

namespace AssetStudio
{
    /// <summary>
    /// Stores TypeTrees extracted out of serialized files (Unity 6000.5+ ContentBuildFlags.ExtractTypeTree)
    /// as well as externally loaded TypeTree schemas (.tpk TypeTreePackage binaries and per-version .json schemas).
    /// </summary>
    public sealed class TypeTreeStore
    {
        private readonly record struct LearnedTypeContext(
            SerializedFileFormatVersion FormatVersion,
            BuildTarget Platform,
            EngineVariant EngineVariant,
            EndianType Endian)
        {
            public bool IsUnspecified =>
                FormatVersion == 0
                && Platform == BuildTarget.UnknownPlatform
                && EngineVariant == EngineVariant.Unknown
                && Endian == EndianType.LittleEndian;

            public static LearnedTypeContext FromSchemaContext(TypeTreeSchemaContext ctx) =>
                new(ctx.FormatVersion, ctx.Platform, ctx.EngineVariant, ctx.Endian);
        }

        private readonly record struct LearnedTypeKey(int ClassId, ulong HashLo, ulong HashHi, LearnedTypeContext Context);
        private readonly record struct UnscopedLearnedTypeKey(int ClassId, ulong HashLo, ulong HashHi);

        private static readonly TypeTree AmbiguousLearnedTree = new();

        private const int HashLength = 16;
        private readonly ConcurrentDictionary<string, TypeTree> trees = new(StringComparer.OrdinalIgnoreCase);
        private readonly ConcurrentDictionary<LearnedTypeKey, TypeTree> learnedTrees = new();
        private readonly ConcurrentDictionary<UnscopedLearnedTypeKey, TypeTree> learnedTreesUnscoped = new();
        private readonly ConcurrentDictionary<LearnedTypeKey, ConcurrentBag<WeakReference<SerializedType>>> pendingStrippedTypes = new();
        private readonly ConcurrentDictionary<LearnedTypeKey, byte> attemptedUnlearnedProbes = new();
        private readonly ConcurrentDictionary<UnscopedLearnedTypeKey, byte> attemptedUnlearnedProbesUnscoped = new();

        private readonly object externalLock = new();
        private readonly List<ExternalTypeTreeEntry> externalEntries = new();
        private readonly Dictionary<string, ExternalTypeTreeEntry> externalByTypeHash = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<(int ClassId, string ScriptHashHex), List<ExternalTypeTreeEntry>> externalByScriptHash = new();
        private readonly Dictionary<int, List<ExternalTypeTreeEntry>> externalByClassId = new();
        private volatile int externalEntryCount;

        public int Count => trees.Count;
        public int ExternalSchemaEntryCount => externalEntryCount;
        public int LearnedTypeTreeCount => learnedTrees.Count;
        public bool HasAnySchemas => Count > 0 || ExternalSchemaEntryCount > 0 || LearnedTypeTreeCount > 0;

        /// <summary>
        /// Registers a canonical TypeTree learned from a TypeTree-enabled <see cref="SerializedFile"/>
        /// in the current project session, keyed by exact <c>(classId, oldTypeHash)</c>.
        /// Automatically backfills any previously loaded stripped <see cref="SerializedType"/> instances
        /// waiting on the same key without duplicating node lists.
        /// </summary>
        public bool RegisterLearnedTypeTree(int classId, ReadOnlySpan<byte> oldTypeHash, TypeTree typeTree) =>
            RegisterLearnedTypeTree(classId, oldTypeHash, typeTree, schemaContext: default);

        /// <summary>
        /// Registers a canonical TypeTree learned from a TypeTree-enabled <see cref="SerializedFile"/>
        /// in the current project session, isolated by <c>(classId, oldTypeHash, formatVersion, platform, engineVariant, endian)</c>
        /// so incompatible schemas are never reused across platforms, endianness, format versions, or engine variants.
        /// Automatically backfills compatible waiting stripped <see cref="SerializedType"/> instances.
        /// </summary>
        public bool RegisterLearnedTypeTree(
            int classId,
            ReadOnlySpan<byte> oldTypeHash,
            TypeTree typeTree,
            TypeTreeSchemaContext schemaContext)
        {
            if (typeTree?.m_Nodes is not { Count: > 0 } || !TryCreateLearnedKey(classId, oldTypeHash, schemaContext, out var key, out var unscopedKey))
            {
                return false;
            }

            bool added = learnedTrees.TryAdd(key, typeTree);
            attemptedUnlearnedProbes.TryRemove(key, out _);
            attemptedUnlearnedProbesUnscoped.TryRemove(unscopedKey, out _);
            var canonicalTree = added ? typeTree : (learnedTrees.TryGetValue(key, out var existing) ? existing : typeTree);

            learnedTreesUnscoped.AddOrUpdate(
                unscopedKey,
                canonicalTree,
                (_, prior) => ReferenceEquals(prior, canonicalTree) || ReferenceEquals(prior.m_Nodes, canonicalTree.m_Nodes)
                    ? prior
                    : AmbiguousLearnedTree);

            BackfillWaiters(key, canonicalTree);

            // Stripped files whose version string was "0.0.0" register with EngineVariant.Unknown;
            // allow standard Unity schemas (never Tuanjie) of the exact same FormatVersion/Platform/Endian to backfill them.
            if (key.Context.EngineVariant == EngineVariant.Unity)
            {
                var strippedUnityKey = key with { Context = key.Context with { EngineVariant = EngineVariant.Unknown } };
                attemptedUnlearnedProbes.TryRemove(strippedUnityKey, out _);
                BackfillWaiters(strippedUnityKey, canonicalTree);
            }

            return added;
        }

        private void BackfillWaiters(LearnedTypeKey key, TypeTree canonicalTree)
        {
            if (pendingStrippedTypes.TryRemove(key, out var waiters))
            {
                while (waiters.TryTake(out var weakRef))
                {
                    if (weakRef.TryGetTarget(out var target))
                    {
                        Interlocked.CompareExchange(ref target.m_Type, canonicalTree, null);
                    }
                }
            }
        }

        /// <summary>
        /// Looks up a previously learned project-wide TypeTree by exact <c>(classId, oldTypeHash)</c>.
        /// Returns false if multiple incompatible contexts registered different trees for the same hash.
        /// </summary>
        public bool TryGetLearnedTypeTree(int classId, ReadOnlySpan<byte> oldTypeHash, [NotNullWhen(true)] out TypeTree? typeTree)
        {
            typeTree = null;
            if (!TryCreateUnscopedKey(classId, oldTypeHash, out var unscopedKey))
            {
                return false;
            }

            var defaultKey = new LearnedTypeKey(unscopedKey.ClassId, unscopedKey.HashLo, unscopedKey.HashHi, default);
            if (learnedTrees.TryGetValue(defaultKey, out typeTree) && typeTree.m_Nodes.Count > 0)
            {
                return true;
            }

            if (learnedTreesUnscoped.TryGetValue(unscopedKey, out var unscoped)
                && !ReferenceEquals(unscoped, AmbiguousLearnedTree)
                && unscoped.m_Nodes.Count > 0)
            {
                typeTree = unscoped;
                return true;
            }

            typeTree = null;
            return false;
        }

        /// <summary>
        /// Looks up a previously learned project-wide TypeTree scoped strictly to <paramref name="schemaContext"/>.
        /// </summary>
        public bool TryGetLearnedTypeTree(
            int classId,
            ReadOnlySpan<byte> oldTypeHash,
            TypeTreeSchemaContext schemaContext,
            [NotNullWhen(true)] out TypeTree? typeTree)
        {
            typeTree = null;
            if (!TryCreateLearnedKey(classId, oldTypeHash, schemaContext, out var key, out var unscopedKey))
            {
                return false;
            }

            if (key.Context.IsUnspecified)
            {
                return TryGetLearnedTypeTree(classId, oldTypeHash, out typeTree);
            }

            if (learnedTrees.TryGetValue(key, out typeTree) && typeTree.m_Nodes.Count > 0)
            {
                return true;
            }

            // A stripped file with "0.0.0" has EngineVariant.Unknown; match an exact (Format, Platform, Endian) Unity tree.
            if (key.Context.EngineVariant == EngineVariant.Unknown)
            {
                var unityKey = key with { Context = key.Context with { EngineVariant = EngineVariant.Unity } };
                if (learnedTrees.TryGetValue(unityKey, out typeTree) && typeTree.m_Nodes.Count > 0)
                {
                    return true;
                }
            }

            // Also allow explicitly context-free registrations (via legacy 3-argument RegisterLearnedTypeTree).
            var defaultKey = new LearnedTypeKey(unscopedKey.ClassId, unscopedKey.HashLo, unscopedKey.HashHi, default);
            if (learnedTrees.TryGetValue(defaultKey, out typeTree) && typeTree.m_Nodes.Count > 0)
            {
                return true;
            }

            typeTree = null;
            return false;
        }

        /// <summary>
        /// Clears all session-learned TypeTrees and pending stripped-type backfills.
        /// </summary>
        public void ClearLearnedTypeTrees()
        {
            learnedTrees.Clear();
            learnedTreesUnscoped.Clear();
            pendingStrippedTypes.Clear();
            attemptedUnlearnedProbes.Clear();
            attemptedUnlearnedProbesUnscoped.Clear();
        }

        internal bool IsUnlearnedProbeAttempted(int classId, ReadOnlySpan<byte> oldTypeHash)
        {
            return TryCreateUnscopedKey(classId, oldTypeHash, out var unscopedKey)
                && attemptedUnlearnedProbesUnscoped.ContainsKey(unscopedKey);
        }

        internal bool IsUnlearnedProbeAttempted(int classId, ReadOnlySpan<byte> oldTypeHash, TypeTreeSchemaContext schemaContext)
        {
            if (!TryCreateLearnedKey(classId, oldTypeHash, schemaContext, out var key, out var unscopedKey))
            {
                return false;
            }

            return key.Context.IsUnspecified
                ? attemptedUnlearnedProbesUnscoped.ContainsKey(unscopedKey)
                : attemptedUnlearnedProbes.ContainsKey(key);
        }

        internal void MarkUnlearnedProbeAttempted(int classId, ReadOnlySpan<byte> oldTypeHash)
        {
            MarkUnlearnedProbeAttempted(classId, oldTypeHash, schemaContext: default);
        }

        internal void MarkUnlearnedProbeAttempted(int classId, ReadOnlySpan<byte> oldTypeHash, TypeTreeSchemaContext schemaContext)
        {
            if (TryCreateLearnedKey(classId, oldTypeHash, schemaContext, out var key, out var unscopedKey))
            {
                attemptedUnlearnedProbes.TryAdd(key, 0);
                attemptedUnlearnedProbesUnscoped.TryAdd(unscopedKey, 0);
            }
        }

        /// <summary>
        /// Attaches a learned TypeTree immediately if already known, or tracks a weak reference
        /// so that later compatible TypeTree-enabled files in the same session backfill
        /// <see cref="SerializedType.m_Type"/> automatically without retaining closed files in memory.
        /// </summary>
        internal bool AttachOrTrackStrippedType(SerializedType serializedType) =>
            AttachOrTrackStrippedType(serializedType, schemaContext: default);

        internal bool AttachOrTrackStrippedType(SerializedType serializedType, TypeTreeSchemaContext schemaContext)
        {
            if (serializedType == null || serializedType.m_Type?.m_Nodes is { Count: > 0 } || serializedType.m_OldTypeHash == null)
            {
                return false;
            }

            if (!TryCreateLearnedKey(serializedType.classID, serializedType.m_OldTypeHash, schemaContext, out var key, out _))
            {
                return false;
            }

            if (TryGetLearnedTypeTree(serializedType.classID, serializedType.m_OldTypeHash, schemaContext, out var existing))
            {
                Interlocked.CompareExchange(ref serializedType.m_Type, existing, null);
                return true;
            }

            var waiters = pendingStrippedTypes.GetOrAdd(key, static _ => new ConcurrentBag<WeakReference<SerializedType>>());
            waiters.Add(new WeakReference<SerializedType>(serializedType));

            // Re-check after enqueueing to close any concurrent registration window.
            if (TryGetLearnedTypeTree(serializedType.classID, serializedType.m_OldTypeHash, schemaContext, out existing))
            {
                Interlocked.CompareExchange(ref serializedType.m_Type, existing, null);
                return true;
            }

            return false;
        }

        private static bool TryCreateUnscopedKey(int classId, ReadOnlySpan<byte> oldTypeHash, out UnscopedLearnedTypeKey key)
        {
            if (oldTypeHash.Length != HashLength)
            {
                key = default;
                return false;
            }

            ulong lo = BinaryPrimitives.ReadUInt64LittleEndian(oldTypeHash.Slice(0, 8));
            ulong hi = BinaryPrimitives.ReadUInt64LittleEndian(oldTypeHash.Slice(8, 8));
            if (lo == 0 && hi == 0)
            {
                key = default;
                return false;
            }

            key = new UnscopedLearnedTypeKey(classId, lo, hi);
            return true;
        }

        private static bool TryCreateLearnedKey(
            int classId,
            ReadOnlySpan<byte> oldTypeHash,
            TypeTreeSchemaContext schemaContext,
            out LearnedTypeKey key,
            out UnscopedLearnedTypeKey unscopedKey)
        {
            if (!TryCreateUnscopedKey(classId, oldTypeHash, out unscopedKey))
            {
                key = default;
                return false;
            }

            key = new LearnedTypeKey(
                unscopedKey.ClassId,
                unscopedKey.HashLo,
                unscopedKey.HashHi,
                LearnedTypeContext.FromSchemaContext(schemaContext));
            return true;
        }

        public bool TryGet(byte[] typeTreeHash, [NotNullWhen(true)] out TypeTree? tree)
        {
            tree = null;
            return typeTreeHash.Length == HashLength && trees.TryGetValue(Convert.ToHexString(typeTreeHash), out tree);
        }

        /// <summary>Reads the embedded schema, an exact layout hash, or a native schema declared for this Unity version.</summary>
        public TypeTree? GetExactTypeTree(SerializedType? type, int[]? unityVersion = null, BuildType? buildType = null)
        {
            if (type == null || type.HasEmbeddedTypeTree)
                return type?.m_Type;

            var hash = type.m_TypeTreeHash ?? type.m_OldTypeHash;
            bool hasHash = hash is { Length: HashLength } && !ExternalTypeTreeEntry.IsAllZeroHash(hash);
            if (hasHash && TryGet(hash!, out var archiveTree))
                return archiveTree;
            if (hasHash && TryGetLearnedTypeTree(type.classID, hash!, out var learnedTree))
                return learnedTree;
            if (externalEntryCount == 0)
                return null;

            lock (externalLock)
            {
                if (hasHash && externalByTypeHash.TryGetValue(Convert.ToHexString(hash!), out var entry) && entry.ClassId == type.classID)
                    return entry.GetTypeTree();
                if (type.m_TypeTreeHash != null || type.classID == (int)ClassIDType.MonoBehaviour ||
                    unityVersion == null || !externalByClassId.TryGetValue(type.classID, out var candidates))
                    return null;
                var version = UnityVersionKey.FromVersionArray(unityVersion, buildType);
                return SelectBestVersionMatch(candidates, version, false, false, hash, declaredVersionsOnly: true)?.GetTypeTree();
            }
        }

        /// <summary>
        /// Loads an external TypeTree schema file (.tpk binary package or .json schema) into this store.
        /// Format is auto-detected from file magic bytes and extension.
        /// </summary>
        public int LoadExternalSchemaFile(string filePath)
        {
            if (string.IsNullOrWhiteSpace(filePath))
            {
                throw new ArgumentException("Schema file path must not be empty.", nameof(filePath));
            }
            if (!File.Exists(filePath))
            {
                throw new FileNotFoundException($"External TypeTree schema file not found: '{filePath}'.", filePath);
            }

            string ext = Path.GetExtension(filePath);
            bool isTpk = false;
            bool isJson = false;

            using (var fs = File.OpenRead(filePath))
            {
                Span<byte> prefix = stackalloc byte[32];
                int read = fs.Read(prefix);
                ReadOnlySpan<byte> header = prefix.Slice(0, read);
                if (TpkTypeTreeLoader.HasTpkMagic(header))
                {
                    isTpk = true;
                }
                else if (ext.Equals(".tpk", StringComparison.OrdinalIgnoreCase))
                {
                    isTpk = true;
                }
                else if (ext.Equals(".json", StringComparison.OrdinalIgnoreCase) || LooksLikeJsonObject(header))
                {
                    isJson = true;
                }
            }

            if (isTpk)
            {
                var entries = TpkTypeTreeLoader.LoadEntries(filePath);
                return AddExternalSchemas(entries);
            }

            if (isJson)
            {
                var entries = JsonTypeTreeSchemaLoader.LoadFile(filePath);
                return AddExternalSchemas(entries);
            }

            throw new NotSupportedException($"Unsupported external TypeTree schema file '{filePath}'. Expected a .tpk package or .json schema.");
        }

        /// <summary>
        /// Loads all .tpk and .json schema files found in <paramref name="directoryPath"/>.
        /// </summary>
        public int LoadExternalSchemaDirectory(string directoryPath)
        {
            if (string.IsNullOrWhiteSpace(directoryPath))
            {
                throw new ArgumentException("Schema directory path must not be empty.", nameof(directoryPath));
            }
            if (!Directory.Exists(directoryPath))
            {
                throw new DirectoryNotFoundException($"External TypeTree schema directory not found: '{directoryPath}'.");
            }

            var files = Directory.EnumerateFiles(directoryPath)
                .Where(f =>
                {
                    string ext = Path.GetExtension(f);
                    return ext.Equals(".tpk", StringComparison.OrdinalIgnoreCase)
                        || ext.Equals(".json", StringComparison.OrdinalIgnoreCase);
                })
                .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
                .ToArray();

            int totalAdded = 0;
            foreach (var file in files)
            {
                totalAdded += LoadExternalSchemaFile(file);
            }
            return totalAdded;
        }

        /// <summary>
        /// Registers externally loaded TypeTree entries in this store.
        /// </summary>
        public int AddExternalSchemas(IEnumerable<ExternalTypeTreeEntry> entries)
        {
            if (entries == null)
            {
                throw new ArgumentNullException(nameof(entries));
            }

            int added = 0;
            lock (externalLock)
            {
                foreach (var entry in entries)
                {
                    if (entry == null)
                    {
                        continue;
                    }

                    externalEntries.Add(entry);
                    added++;

                    if (entry.TypeHashHex != null)
                    {
                        externalByTypeHash[entry.TypeHashHex] = entry;
                    }

                    if (entry.ScriptHashHex != null)
                    {
                        var key = (entry.ClassId, entry.ScriptHashHex.ToUpperInvariant());
                        if (!externalByScriptHash.TryGetValue(key, out var scriptList))
                        {
                            scriptList = new List<ExternalTypeTreeEntry>();
                            externalByScriptHash[key] = scriptList;
                        }
                        scriptList.Add(entry);
                    }
                    else
                    {
                        if (!externalByClassId.TryGetValue(entry.ClassId, out var classList))
                        {
                            classList = new List<ExternalTypeTreeEntry>();
                            externalByClassId[entry.ClassId] = classList;
                        }
                        classList.Add(entry);
                    }
                }

                externalEntryCount = externalEntries.Count;
            }

            return added;
        }

        /// <summary>
        /// Resolves a TypeTree using priority:
        /// (1) exact typeHash match (ExtractTypeTree archive or external entry),
        /// (2) exact (classId, scriptHash) match for MonoBehaviour scripts,
        /// (3) best version match for classId (exact version &gt; declared [min, max] range or closest &lt;= target within same major line &gt; closest available in TPK).
        /// </summary>
        public bool TryGetForType(
            int classId,
            int[]? unityVersion,
            byte[]? typeHash,
            byte[]? scriptHash,
            [NotNullWhen(true)] out TypeTree? tree) =>
            TryGetForType(classId, unityVersion, buildType: null, typeHash, scriptHash, schemaContext: default, out tree);

        internal bool TryGetForType(
            int classId,
            int[]? unityVersion,
            BuildType? buildType,
            byte[]? typeHash,
            byte[]? scriptHash,
            [NotNullWhen(true)] out TypeTree? tree) =>
            TryGetForType(classId, unityVersion, buildType, typeHash, scriptHash, schemaContext: default, out tree);

        internal bool TryGetForType(
            int classId,
            int[]? unityVersion,
            BuildType? buildType,
            byte[]? typeHash,
            byte[]? scriptHash,
            TypeTreeSchemaContext schemaContext,
            [NotNullWhen(true)] out TypeTree? tree)
        {
            tree = null;

            bool hasNonZeroTypeHash = typeHash != null && typeHash.Length == HashLength && !ExternalTypeTreeEntry.IsAllZeroHash(typeHash);
            bool hasNonZeroScriptHash = scriptHash != null && scriptHash.Length == HashLength && !ExternalTypeTreeEntry.IsAllZeroHash(scriptHash);

            if (hasNonZeroTypeHash && TryGet(typeHash!, out tree))
            {
                return true;
            }

            if (hasNonZeroTypeHash && TryGetLearnedTypeTree(classId, typeHash!, schemaContext, out tree))
            {
                return true;
            }

            if (externalEntryCount == 0)
            {
                return false;
            }

            var targetVersion = UnityVersionKey.FromVersionArray(unityVersion, buildType);
            ExternalTypeTreeEntry? matched = null;

            lock (externalLock)
            {
                // 1b. Exact typeHash match in external schemas
                if (hasNonZeroTypeHash)
                {
                    string typeHashHex = Convert.ToHexString(typeHash!);
                    if (externalByTypeHash.TryGetValue(typeHashHex, out var byHash))
                    {
                        matched = byHash;
                    }
                }

                // 2. Exact (classId, scriptHash) match for MonoBehaviour scripts
                if (matched == null && hasNonZeroScriptHash)
                {
                    var key = (classId, Convert.ToHexString(scriptHash!));
                    if (externalByScriptHash.TryGetValue(key, out var scriptCandidates))
                    {
                        matched = SelectBestVersionMatch(scriptCandidates, targetVersion, allowTpkCrossMajorFallback: true, skipConflictingMonoTypeHash: false, queriedTypeHash: typeHash);
                    }
                }

                // 3. Best version match for classId (general class entries without a script-specific hash)
                if (matched == null && externalByClassId.TryGetValue(classId, out var classCandidates))
                {
                    matched = SelectBestVersionMatch(
                        classCandidates,
                        targetVersion,
                        allowTpkCrossMajorFallback: true,
                        skipConflictingMonoTypeHash: classId == (int)ClassIDType.MonoBehaviour && hasNonZeroTypeHash,
                        queriedTypeHash: typeHash);
                }
            }

            if (matched == null)
            {
                return false;
            }

            tree = matched.GetTypeTree();
            return tree != null && tree.m_Nodes.Count > 0;
        }

        private static ExternalTypeTreeEntry? SelectBestVersionMatch(
            List<ExternalTypeTreeEntry> candidates,
            UnityVersionKey targetVersion,
            bool allowTpkCrossMajorFallback,
            bool skipConflictingMonoTypeHash,
            byte[]? queriedTypeHash,
            bool declaredVersionsOnly = false)
        {
            if (candidates.Count == 0)
            {
                return null;
            }

            ExternalTypeTreeEntry? bestExact = null;
            bool bestExactFullMatch = false;

            ExternalTypeTreeEntry? bestRange = null;
            ulong bestRangeSpan = ulong.MaxValue;

            ExternalTypeTreeEntry? bestSameMajorLe = null;
            ExternalTypeTreeEntry? bestUnversioned = null;
            ExternalTypeTreeEntry? bestTpkLe = null;
            ExternalTypeTreeEntry? bestTpkClosest = null;
            ulong bestTpkDistance = ulong.MaxValue;
            ExternalTypeTreeEntry? bestUnknownVersionFallback = null;

            foreach (var entry in candidates)
            {
                if (declaredVersionsOnly && (targetVersion.IsZero || entry.TypeHash != null)) continue;
                if (skipConflictingMonoTypeHash && entry.TypeHash != null && queriedTypeHash != null &&
                    !entry.TypeHash.AsSpan().SequenceEqual(queriedTypeHash))
                {
                    continue;
                }

                if (targetVersion.IsZero)
                {
                    if (bestUnknownVersionFallback == null ||
                        (!entry.IsFromTpk && bestUnknownVersionFallback.IsFromTpk) ||
                        (entry.IsFromTpk == bestUnknownVersionFallback.IsFromTpk &&
                         (entry.UnityVersion ?? default) >= (bestUnknownVersionFallback.UnityVersion ?? default)))
                    {
                        bestUnknownVersionFallback = entry;
                    }
                    continue;
                }

                // Tier 1: Exact UnityVersion match
                if (entry.UnityVersion.HasValue)
                {
                    var ev = entry.UnityVersion.Value;
                    bool fullMatch = ev == targetVersion;
                    bool tripleMatch = !entry.HasExplicitBuildType &&
                                       ev.Major == targetVersion.Major &&
                                       ev.Minor == targetVersion.Minor &&
                                       ev.Build == targetVersion.Build;

                    if (fullMatch || tripleMatch)
                    {
                        if (bestExact == null ||
                            (fullMatch && !bestExactFullMatch) ||
                            (fullMatch == bestExactFullMatch && (!entry.IsFromTpk || bestExact.IsFromTpk)))
                        {
                            bestExact = entry;
                            bestExactFullMatch = fullMatch;
                        }
                        continue;
                    }
                }

                // Tier 2: Declared [minVersion, maxVersion] range match
                if (entry.HasVersionRange)
                {
                    if (entry.MatchesRange(targetVersion))
                    {
                        ulong minVal = entry.MinVersion?.PackedValue ?? 0UL;
                        ulong maxVal = entry.MaxVersion?.PackedValue ?? ulong.MaxValue;
                        ulong span = maxVal >= minVal ? maxVal - minVal : ulong.MaxValue;
                        if (bestRange == null ||
                            span < bestRangeSpan ||
                            (span == bestRangeSpan && (!entry.IsFromTpk || bestRange.IsFromTpk)))
                        {
                            bestRange = entry;
                            bestRangeSpan = span;
                        }
                    }
                    // Entries with an explicit range that does NOT include targetVersion must not fall back.
                    continue;
                }

                // Tier 3: Closest <= targetVersion within same major line
                if (entry.UnityVersion.HasValue)
                {
                    var ev = entry.UnityVersion.Value;
                    if (ev.Major == targetVersion.Major && ev <= targetVersion)
                    {
                        if (bestSameMajorLe == null ||
                            ev > bestSameMajorLe.UnityVersion!.Value ||
                            (ev == bestSameMajorLe.UnityVersion!.Value && (!entry.IsFromTpk || bestSameMajorLe.IsFromTpk)))
                        {
                            bestSameMajorLe = entry;
                        }
                    }

                    // Tier 4/5: TPK cross-major fallback (closest <= targetVersion, else closest available)
                    if (allowTpkCrossMajorFallback && entry.IsFromTpk)
                    {
                        if (ev <= targetVersion)
                        {
                            if (bestTpkLe == null || ev >= bestTpkLe.UnityVersion!.Value)
                            {
                                bestTpkLe = entry;
                            }
                        }

                        ulong dist = ev.DistanceTo(targetVersion);
                        if (bestTpkClosest == null || dist < bestTpkDistance)
                        {
                            bestTpkClosest = entry;
                            bestTpkDistance = dist;
                        }
                    }
                }
                else
                {
                    // Unversioned entry (e.g. version-agnostic JSON schema or scriptHash-only entry)
                    bestUnversioned = entry;
                }
            }

            if (declaredVersionsOnly)
                return bestExact ?? bestRange;
            if (targetVersion.IsZero)
            {
                return bestUnknownVersionFallback;
            }

            return bestExact
                ?? bestRange
                ?? bestSameMajorLe
                ?? bestUnversioned
                ?? bestTpkLe
                ?? bestTpkClosest;
        }

        private static bool LooksLikeJsonObject(ReadOnlySpan<byte> header)
        {
            int idx = 0;
            if (header.Length >= 3 && header[0] == 0xEF && header[1] == 0xBB && header[2] == 0xBF)
            {
                idx = 3;
            }
            while (idx < header.Length && header[idx] is (byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n')
            {
                idx++;
            }
            return idx < header.Length && header[idx] == (byte)'{';
        }

        /// <summary>True when every entry of the bundle is named by a TypeTree hash and starts with the 'tthm' header.</summary>
        public static bool IsTypeTreeArchive(BundleFile bundle)
        {
            if (bundle.fileList.Length == 0)
            {
                return false;
            }
            foreach (var file in bundle.fileList)
            {
                if (!IsHashName(file.path) || file.stream.Length < 16)
                {
                    return false;
                }
            }
            var first = bundle.fileList[0].stream;
            Span<byte> magic = stackalloc byte[4];
            first.Position = 0;
            int read = first.Read(magic);
            first.Position = 0;
            return read == 4 && magic.SequenceEqual("mhtt"u8);
        }

        /// <summary>Adds every entry of a TypeTree archive and disposes the entry streams. Returns the number of TypeTrees added.</summary>
        public int AddArchive(BundleFile bundle, string sourceName)
        {
            int added = 0;
            foreach (var file in bundle.fileList)
            {
                using var stream = file.stream;
                stream.Position = 0;
                var tree = new TypeTree();
                using (var reader = new EndianBinaryReader(stream, EndianType.LittleEndian))
                {
                    SerializedFile.ReadTypeTreeData(reader, stream.Length, tree, $"{sourceName}/{file.path}");
                }
                if (trees.TryAdd(file.path, tree))
                {
                    added++;
                }
            }
            return added;
        }

        private static bool IsHashName(string name)
        {
            if (name.Length != HashLength * 2)
            {
                return false;
            }
            foreach (var c in name)
            {
                if (!Uri.IsHexDigit(c))
                {
                    return false;
                }
            }
            return true;
        }
    }
}

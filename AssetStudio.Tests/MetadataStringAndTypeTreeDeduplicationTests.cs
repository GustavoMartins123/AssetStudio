#nullable enable
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Runtime.CompilerServices;
using System.Text;
using AssetStudio.Editing;
using AssetStudio.Indexing;
using Xunit;

namespace AssetStudio.Tests;

public sealed class MetadataStringAndTypeTreeDeduplicationTests
{
    [Fact]
    public void SessionStringPool_DeduplicatesAllCategories_ZeroAllocUtf8Hits_AndReleasesOnClear()
    {
        using var pool = new SessionStringPool();

        foreach (SessionStringCategory category in Enum.GetValues<SessionStringCategory>())
        {
            string s1 = new string($"shared_{category}_token".AsSpan());
            string s2 = new string($"shared_{category}_token".AsSpan());
            Assert.NotSame(s1, s2);

            string r1 = pool.Intern(s1, category);
            string r2 = pool.Intern(s2, category);
            Assert.Same(r1, r2);
        }

        string ext1 = pool.InternExtension("assets/textures/hero_albedo.png");
        string ext2 = pool.InternExtension("assets/textures/villain_albedo.png");
        Assert.Equal(".png", ext1);
        Assert.Same(ext1, ext2);

        string[] arr = pool.InternArray(
            new[] { new string("_NORMALMAP".AsSpan()), new string("_NORMALMAP".AsSpan()) },
            SessionStringCategory.Keyword);
        Assert.Same(arr[0], arr[1]);

        byte[] utf8Sample = Encoding.UTF8.GetBytes("shared_PropertyName_token");
        string expected = pool.InternUtf8(utf8Sample, SessionStringCategory.PropertyName);
        for (int w = 0; w < 64; w++)
        {
            _ = pool.InternUtf8(utf8Sample, SessionStringCategory.PropertyName);
        }

        bool allSame = true;
        long allocBefore = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 10_000; i++)
        {
            string hit = pool.InternUtf8(utf8Sample, SessionStringCategory.PropertyName);
            allSame &= ReferenceEquals(expected, hit);
        }
        long allocAfter = GC.GetAllocatedBytesForCurrentThread();
        Assert.True(allSame);
        Assert.Equal(0L, allocAfter - allocBefore);

        pool.Compact();
        Assert.Same(expected, pool.Intern(new string("shared_PropertyName_token".AsSpan()), SessionStringCategory.PropertyName));

        var snap = pool.GetSnapshot();
        Assert.True(snap.UniqueStringCount > 0);
        Assert.True(snap.HitCount >= 10_000);
        Assert.True(snap.SavedMemoryBytes > 0);
        Assert.True(snap.CategoryHits.ContainsKey(SessionStringCategory.PropertyName));
        Assert.True(snap.CategoryHits.ContainsKey(SessionStringCategory.Extension));
        Assert.True(snap.CategoryHits.ContainsKey(SessionStringCategory.Keyword));

        // Prove session-scoped strings are NOT globally interned via string.Intern and become collectible after Clear().
        WeakReference weakRef = InternUniqueTransientString(pool);
        pool.Clear();
        Assert.Equal(0, pool.UniqueStringCount);
        Assert.Equal(0L, pool.HitCount);

        for (int g = 0; g < 4 && weakRef.IsAlive; g++)
        {
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
            GC.WaitForPendingFinalizers();
        }
        Assert.False(weakRef.IsAlive);

        [MethodImpl(MethodImplOptions.NoInlining)]
        static WeakReference InternUniqueTransientString(SessionStringPool target)
        {
            string unique = string.Concat("transient_session_only_", Guid.NewGuid().ToString("N"));
            string interned = target.Intern(unique, SessionStringCategory.AssetName);
            Assert.Null(string.IsInterned(interned));
            return new WeakReference(interned);
        }
    }

    [Fact]
    public void CompactPathSegmentTable_DeduplicatesDeepPaths_MatchesOrdinalIgnoreCaseQueriesAndSort()
    {
        var table = new CompactPathSegmentTable();
        var dirIds = new List<int>();
        var dirStrings = new List<string>();

        for (int w = 0; w < 10; w++)
        {
            for (int b = 0; b < 10; b++)
            {
                for (int c = 0; c < 5; c++)
                {
                    for (int p = 0; p < 10; p++)
                    {
                        string dir = $"assets/art/environments/world_{w:D2}/biome_{b:D2}/category_{c:D2}/pack_{p:D2}/variants/";
                        int id = table.GetOrAddPath(dir.AsSpan());
                        dirIds.Add(id);
                        dirStrings.Add(dir);
                    }
                }
            }
        }

        Assert.Equal(5000, dirStrings.Count);
        Assert.True(table.UniqueSegmentCount < 50, $"Expected shared segment count < 50, got {table.UniqueSegmentCount}.");
        Assert.True(
            table.EstimateMemoryBytes() < table.LogicalUncompressedPathBytes,
            $"Expected compressed table ({table.EstimateMemoryBytes()} B) < uncompressed path bytes ({table.LogicalUncompressedPathBytes} B).");

        // Edge cases: backslashes, consecutive slashes, Unicode, FBX segments, case-insensitive duplicates, prefix traps.
        string[] edgeCases =
        {
            "assets/meshes/hero.fbx/",
            "assets/meshes/Hero.FBX/sub/",
            @"Assets\Mixed\Backslash\Dir\",
            "assets//double_slash/dir/",
            "assets/日本語/épée/",
            "assets/日本語/ÉPÉE/sub/",
            "a/",
            "a/b/",
            "a-b/",
            "a0/",
            "a_b/",
            "A/",
            "A/sub/"
        };

        foreach (string edge in edgeCases)
        {
            int id = table.GetOrAddPath(edge.AsSpan());
            Assert.Equal(edge, table.GetPathString(id));
            Assert.Equal(edge + "leaf.png", table.GetConcatenatedString(id, "leaf.png"u8));
            bool expectFbx = edge.Contains(".fbx", StringComparison.OrdinalIgnoreCase);
            Assert.Equal(expectFbx, table.HasFbxSegment(id));
        }

        // Exact ContainsTwoPartOrdinalIgnoreCase parity against string.Contains across diverse needles.
        string[] sampleNeedles =
        {
            "biome_05",
            "biome_05/category_02",
            "BIOME_05/CATEGORY_02/",
            "variants/prop_0",
            "hero.fbx",
            "épée",
            @"Mixed\Backslash",
            "nonexistent_segment/foo"
        };

        (int DirId, string Dir, string Leaf)[] queryItems =
        {
            (table.GetOrAddPath("assets/art/environments/world_01/biome_05/category_02/pack_03/variants/".AsSpan()),
                "assets/art/environments/world_01/biome_05/category_02/pack_03/variants/", "prop_01.mat"),
            (table.GetOrAddPath("assets/art/environments/world_01/biome_05/category_03/pack_03/variants/".AsSpan()),
                "assets/art/environments/world_01/biome_05/category_03/pack_03/variants/", "prop_02.mat"),
            (table.GetOrAddPath("assets/meshes/hero.fbx/".AsSpan()), "assets/meshes/hero.fbx/", "body.mesh"),
            (table.GetOrAddPath(@"Assets\Mixed\Backslash\Dir\".AsSpan()), @"Assets\Mixed\Backslash\Dir\", "item.asset"),
            (table.GetOrAddPath("assets/日本語/ÉPÉE/sub/".AsSpan()), "assets/日本語/ÉPÉE/sub/", "blade.png"),
            (0, string.Empty, "standalone_leaf.png")
        };

        foreach (string needle in sampleNeedles)
        {
            bool isAscii = needle.All(ch => ch < 128);
            byte[] upperAscii = isAscii ? Encoding.ASCII.GetBytes(needle.ToUpperInvariant()) : Array.Empty<byte>();
            foreach (var item in queryItems)
            {
                string full = item.Dir + item.Leaf;
                bool expected = full.Contains(needle, StringComparison.OrdinalIgnoreCase);
                bool actual = table.ContainsTwoPartOrdinalIgnoreCase(
                    item.DirId,
                    Encoding.UTF8.GetBytes(item.Leaf),
                    upperAscii,
                    needle.AsSpan(),
                    isAscii,
                    leafGuaranteedNoSeparators: true);
                Assert.Equal(expected, actual);
            }
        }

        // Exact CompareTwoPartOrdinalIgnoreCase parity against StringComparer.OrdinalIgnoreCase (with empty-last semantics),
        // specifically exercising prefix traps ("a/" + "zebra" vs "a/b/" + "alpha") and case-insensitive collisions ("a/" vs "A/sub/").
        (int DirId, byte[] LeafBytes, string Full)[] sortSamples =
        {
            (table.GetOrAddPath("a/".AsSpan()), "zebra.png"u8.ToArray(), "a/zebra.png"),
            (table.GetOrAddPath("a/b/".AsSpan()), "alpha.png"u8.ToArray(), "a/b/alpha.png"),
            (table.GetOrAddPath("A/".AsSpan()), "beta.png"u8.ToArray(), "A/beta.png"),
            (table.GetOrAddPath("A/sub/".AsSpan()), "gamma.png"u8.ToArray(), "A/sub/gamma.png"),
            (table.GetOrAddPath("a-b/".AsSpan()), "x.png"u8.ToArray(), "a-b/x.png"),
            (table.GetOrAddPath("a0/".AsSpan()), "x.png"u8.ToArray(), "a0/x.png"),
            (table.GetOrAddPath("a_b/".AsSpan()), "x.png"u8.ToArray(), "a_b/x.png"),
            (table.GetOrAddPath("assets/日本語/épée/".AsSpan()), "a.png"u8.ToArray(), "assets/日本語/épée/a.png"),
            (table.GetOrAddPath("assets/日本語/ÉPÉE/".AsSpan()), "b.png"u8.ToArray(), "assets/日本語/ÉPÉE/b.png"),
            (0, "root.png"u8.ToArray(), "root.png"),
            (0, Array.Empty<byte>(), string.Empty)
        };

        for (int i = 0; i < sortSamples.Length; i++)
        {
            for (int j = 0; j < sortSamples.Length; j++)
            {
                int actual = table.CompareTwoPartOrdinalIgnoreCase(
                    sortSamples[i].DirId,
                    sortSamples[i].LeafBytes,
                    sortSamples[j].DirId,
                    sortSamples[j].LeafBytes);
                int expected = CompareWithEmptyLast(sortSamples[i].Full, sortSamples[j].Full);
                Assert.Equal(Math.Sign(expected), Math.Sign(actual));
            }
        }

        table.TrimExcess();
        Assert.Equal("assets/meshes/hero.fbx/", table.GetPathString(table.GetOrAddPath("assets/meshes/hero.fbx/".AsSpan())));

        table.Clear();
        Assert.Equal(0, table.UniqueSegmentCount);
        Assert.Equal(0, table.UniquePathCount);

        static int CompareWithEmptyLast(string left, string right)
        {
            bool le = string.IsNullOrEmpty(left);
            bool re = string.IsNullOrEmpty(right);
            if (le && re) return 0;
            if (le) return 1;
            if (re) return -1;
            return StringComparer.OrdinalIgnoreCase.Compare(left, right);
        }
    }

    [Fact]
    public void AssetIndexArena_AndMmapSidecar_PreserveExactContainersWithCompactPathSegments()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "AsArenaPaths-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(tempDir);
        try
        {
            var arena = new AssetIndexArena();
            string[] containers =
            {
                "assets/art/environments/world_00/biome_01/prop_tree.prefab",
                "assets/art/environments/world_00/biome_01/models/hero.fbx/mesh_0.asset",
                @"assets\windows\path\item.png",
                "assets/日本語/キャラクター/skin.mat",
                "root_only_container.asset",
                string.Empty
            };

            for (int i = 0; i < containers.Length; i++)
            {
                arena.AddRecord(
                    serializedFileName: "CAB-test001",
                    originalPath: Path.Combine(tempDir, "bundle.unity3d"),
                    pathId: i + 100L,
                    name: $"Asset_{i}",
                    type: ClassIDType.Mesh,
                    container: containers[i],
                    byteStart: i * 64L,
                    byteSize: 128L,
                    unityVersion: "2022.3.62f2");
            }

            arena.TrimExcess();
            Assert.True(arena.UniqueContainerSegmentCount > 0);
            Assert.True(arena.UniqueContainerDirectoryCount > 0);

            for (int i = 0; i < containers.Length; i++)
            {
                Assert.Equal(containers[i], arena.GetContainer(i));
            }

            arena.ExecuteReadLocked(0, (view, _) =>
            {
                Assert.True(view.ContainerContainsFbxSegment(1));
                Assert.False(view.ContainerContainsFbxSegment(0));
                Assert.True(view.ContainerContainsOrdinalIgnoreCase(0, "BIOME_01/PROP_TREE"u8, "biome_01/prop_tree".AsSpan(), true));
                Assert.True(view.ContainerContainsOrdinalIgnoreCase(3, ReadOnlySpan<byte>.Empty, "キャラクター".AsSpan(), false));
            });

            string sidecarPath = Path.Combine(tempDir, "index.mmap");
            const string sigHash = "0123456789abcdef0123456789abcdef";
            bool staged = MmapProjectIndexSidecar.TryStageSidecar(
                sidecarPath,
                sigHash,
                schemaVersion: 1,
                arena,
                caseSensitivePaths: false,
                out string tempSidecarPath);
            Assert.True(staged);
            bool published = MmapProjectIndexSidecar.TryPublishStagedSidecar(tempSidecarPath, sidecarPath, alreadyValidated: true);
            Assert.True(published);

            var reloadedIndex = new ProjectIndex();
            bool loaded = MmapProjectIndexSidecar.TryLoadIntoArena(
                sidecarPath,
                sigHash,
                expectedSchemaVersion: 1,
                reloadedIndex,
                out _);
            Assert.True(loaded);
            Assert.Equal(containers.Length, reloadedIndex.Arena.Count);

            var expectedSet = containers.OrderBy(static c => c, StringComparer.Ordinal).ToArray();
            var actualSet = Enumerable.Range(0, reloadedIndex.Arena.Count)
                .Select(i => reloadedIndex.Arena.GetContainer(i))
                .OrderBy(static c => c, StringComparer.Ordinal)
                .ToArray();
            Assert.Equal(expectedSet, actualSet);
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void TypeTreeCanonicalPool_DeduplicatesPermutedBlobs_SharesNodes_IsolatesContexts_AndTrimsTempCaches()
    {
        using var pool = new TypeTreeCanonicalPool();

        var schemaA = BuildSampleTypeTree("m_CustomA");
        var schemaB = BuildSampleTypeTree("m_CustomB");

        byte[] blobA1 = SerializeBlob(schemaA, permuteStrings: false, bigEndian: false, out int strLenA1);
        byte[] blobA2 = SerializeBlob(schemaA, permuteStrings: true, bigEndian: false, out int strLenA2);
        byte[] blobB = SerializeBlob(schemaB, permuteStrings: false, bigEndian: false, out int strLenB);
        byte[] blobABigEndian = SerializeBlob(schemaA, permuteStrings: false, bigEndian: true, out int strLenABe);

        Assert.False(blobA1.AsSpan().SequenceEqual(blobA2));

        var ctxWinUnity = new TypeTreeSchemaContext(
            SerializedFileFormatVersion.LargeFilesSupport,
            BuildTarget.StandaloneWindows64,
            EngineVariant.Unity,
            EndianType.LittleEndian,
            HasRefTypeHash: true,
            UnityMajorVersion: 2022,
            UnityMinorVersion: 3);

        var ctxAndroidUnity = ctxWinUnity with { Platform = BuildTarget.Android };
        var ctxWinTuanjie = ctxWinUnity with { EngineVariant = EngineVariant.Tuanjie };
        var ctxFormat17 = ctxWinUnity with { FormatVersion = SerializedFileFormatVersion.RefactorTypeData };
        var ctxUnity6 = ctxWinUnity with { UnityMajorVersion = 6000, UnityMinorVersion = 0 };
        var ctxBigEndian = ctxWinUnity with { Endian = EndianType.BigEndian };

        // Same semantic schema with permuted local string buffer -> exact same canonical List<TypeTreeNode>!
        var listA1 = pool.GetOrParseBlob(blobA1, schemaA.Count, strLenA1, true, EndianType.LittleEndian, ctxWinUnity);
        var listA2 = pool.GetOrParseBlob(blobA2, schemaA.Count, strLenA2, true, EndianType.LittleEndian, ctxWinUnity);
        Assert.Same(listA1, listA2);
        Assert.Equal(1, pool.SemanticDeduplicationHits);
        Assert.NotEqual(0u, listA1[0].m_TypeStrOffset & 0x80000000u); // CommonString bit-31 preserved

        // Distinct schema B shares common canonical TypeTreeNode objects with schema A!
        var listB = pool.GetOrParseBlob(blobB, schemaB.Count, strLenB, true, EndianType.LittleEndian, ctxWinUnity);
        Assert.NotSame(listA1, listB);
        Assert.Same(listA1[0], listB[0]); // Root node shared
        Assert.Same(listA1[1], listB[1]); // m_Name node shared
        Assert.True(pool.SavedNodeInstanceCount >= 4);
        Assert.True(pool.PooledNodeCount < listA1.Count + listB.Count);

        // Incompatible schema contexts MUST NEVER share canonical lists!
        var listAndroid = pool.GetOrParseBlob(blobA1, schemaA.Count, strLenA1, true, EndianType.LittleEndian, ctxAndroidUnity);
        var listTuanjie = pool.GetOrParseBlob(blobA1, schemaA.Count, strLenA1, true, EndianType.LittleEndian, ctxWinTuanjie);
        var listFmt17 = pool.GetOrParseBlob(blobA1, schemaA.Count, strLenA1, true, EndianType.LittleEndian, ctxFormat17);
        var listUnity6 = pool.GetOrParseBlob(blobA1, schemaA.Count, strLenA1, true, EndianType.LittleEndian, ctxUnity6);
        var listBe = pool.GetOrParseBlob(blobABigEndian, schemaA.Count, strLenABe, true, EndianType.BigEndian, ctxBigEndian);

        Assert.NotSame(listA1, listAndroid);
        Assert.NotSame(listA1, listTuanjie);
        Assert.NotSame(listA1, listFmt17);
        Assert.NotSame(listA1, listUnity6);
        Assert.NotSame(listA1, listBe);

        // Canonical read plan is shared with zero rebuilds; write plans respect (format, endian) and trim cleanly.
        var plan1 = TypeTreeHelper.GetReadPlan(listA1);
        var plan2 = TypeTreeHelper.GetReadPlan(listA1);
        Assert.Same(plan1, plan2);
        Assert.Equal(listA1.Count, plan1.NodeCount);

        var treeA = new TypeTree { m_Nodes = listA1, m_StringBuffer = Array.Empty<byte>() };
        byte[] bytesV22Le = TypeTreeSerializer.SerializeToBytes(treeA, SerializedFileFormatVersion.LargeFilesSupport, bigEndian: false);
        byte[] bytesV22LeAgain = TypeTreeSerializer.SerializeToBytes(treeA, SerializedFileFormatVersion.LargeFilesSupport, bigEndian: false);
        byte[] bytesV22Be = TypeTreeSerializer.SerializeToBytes(treeA, SerializedFileFormatVersion.LargeFilesSupport, bigEndian: true);
        byte[] bytesV17Le = TypeTreeSerializer.SerializeToBytes(treeA, SerializedFileFormatVersion.RefactorTypeData, bigEndian: false);

        Assert.Equal(bytesV22Le, bytesV22LeAgain);
        Assert.False(bytesV22Le.AsSpan().SequenceEqual(bytesV22Be));
        Assert.False(bytesV22Le.AsSpan().SequenceEqual(bytesV17Le));
        Assert.True(TypeTreeSerializer.VerifyRoundTrip(treeA, SerializedFileFormatVersion.LargeFilesSupport, bigEndian: false, out string? err), err);
        Assert.True(TypeTreeSerializer.VerifyRoundTrip(treeA, SerializedFileFormatVersion.Unknown_9, bigEndian: false, out string? recErr), recErr);

        // TrimTemporaryCaches drops transient blob index & cached write plans while preserving live trees,
        // roundtrip accuracy, and non-drifting EstimatedMemoryBytes across repeated trims.
        Assert.True(pool.BlobIndexEntryCount > 0);
        long estBeforeTrim = pool.EstimatedMemoryBytes;
        long freed = pool.TrimTemporaryCaches();
        Assert.True(freed > 0);
        Assert.Equal(0, pool.BlobIndexEntryCount);
        Assert.True(pool.PooledTreeCount >= 7);
        long estAfterFirstTrim = pool.EstimatedMemoryBytes;
        Assert.True(estAfterFirstTrim > 0 && estAfterFirstTrim < estBeforeTrim);
        byte[] bytesAfterTrim = TypeTreeSerializer.SerializeToBytes(treeA, SerializedFileFormatVersion.LargeFilesSupport, bigEndian: false);
        Assert.Equal(bytesV22Le, bytesAfterTrim);
        long freedSecond = pool.TrimTemporaryCaches();
        Assert.True(freedSecond > 0);
        Assert.Equal(estAfterFirstTrim, pool.EstimatedMemoryBytes);
        Assert.Equal(0L, pool.TrimTemporaryCaches());
        Assert.Equal(estAfterFirstTrim, pool.EstimatedMemoryBytes);

        // Mutable non-pooled TypeTree must NEVER reuse stale write plans when mutated in place.
        var mutableTree = new TypeTree { m_Nodes = BuildSampleTypeTree("m_BeforeMutate"), m_StringBuffer = Array.Empty<byte>() };
        byte[] beforeMut = TypeTreeSerializer.SerializeToBytes(mutableTree, SerializedFileFormatVersion.LargeFilesSupport, bigEndian: false);
        mutableTree.m_Nodes[^1].m_Name = "m_AfterMutate";
        byte[] afterMut = TypeTreeSerializer.SerializeToBytes(mutableTree, SerializedFileFormatVersion.LargeFilesSupport, bigEndian: false);
        Assert.False(beforeMut.AsSpan().SequenceEqual(afterMut));
    }

    [Fact]
    public void TypeTreeStore_IsolatesLearnedTypeTreesAcrossIncompatiblePlatformFormatVariantAndEndian()
    {
        var store = new TypeTreeStore();
        byte[] hash = Enumerable.Range(10, 16).Select(i => (byte)i).ToArray();

        var winTree = new TypeTree { m_Nodes = BuildSampleTypeTree("m_WinField") };
        var tuanjieTree = new TypeTree { m_Nodes = BuildSampleTypeTree("m_TuanjieField") };

        var ctxWin = new TypeTreeSchemaContext(
            SerializedFileFormatVersion.LargeFilesSupport,
            BuildTarget.StandaloneWindows64,
            EngineVariant.Unity,
            EndianType.LittleEndian,
            HasRefTypeHash: true,
            UnityMajorVersion: 2022,
            UnityMinorVersion: 3);

        var ctxStrippedWin = ctxWin with { EngineVariant = EngineVariant.Unknown };
        var ctxAndroid = ctxWin with { Platform = BuildTarget.Android };
        var ctxTuanjie = ctxWin with { EngineVariant = EngineVariant.Tuanjie };
        var ctxFormat17 = ctxWin with { FormatVersion = SerializedFileFormatVersion.RefactorTypeData };
        var ctxBigEndian = ctxWin with { Endian = EndianType.BigEndian };

        var strippedWin = new SerializedType { classID = 28, m_OldTypeHash = hash };
        var strippedAndroid = new SerializedType { classID = 28, m_OldTypeHash = hash };
        var strippedTuanjie = new SerializedType { classID = 28, m_OldTypeHash = hash };

        Assert.False(store.AttachOrTrackStrippedType(strippedWin, ctxStrippedWin));
        Assert.False(store.AttachOrTrackStrippedType(strippedAndroid, ctxAndroid));
        Assert.False(store.AttachOrTrackStrippedType(strippedTuanjie, ctxTuanjie));

        Assert.True(store.RegisterLearnedTypeTree(28, hash, winTree, ctxWin));

        // Exact & stripped-Unity compatible context backfills; incompatible platform/variant/format/endian stay isolated!
        Assert.Same(winTree, strippedWin.m_Type);
        Assert.Null(strippedAndroid.m_Type);
        Assert.Null(strippedTuanjie.m_Type);

        Assert.True(store.TryGetLearnedTypeTree(28, hash, ctxWin, out var gotWin));
        Assert.Same(winTree, gotWin);
        Assert.True(store.TryGetLearnedTypeTree(28, hash, ctxStrippedWin, out var gotStripped));
        Assert.Same(winTree, gotStripped);
        Assert.False(store.TryGetLearnedTypeTree(28, hash, ctxAndroid, out _));
        Assert.False(store.TryGetLearnedTypeTree(28, hash, ctxTuanjie, out _));
        Assert.False(store.TryGetLearnedTypeTree(28, hash, ctxFormat17, out _));
        Assert.False(store.TryGetLearnedTypeTree(28, hash, ctxBigEndian, out _));

        // Registering Tuanjie schema for the same hash backfills only Tuanjie and marks unscoped lookup ambiguous.
        Assert.True(store.RegisterLearnedTypeTree(28, hash, tuanjieTree, ctxTuanjie));
        Assert.Same(tuanjieTree, strippedTuanjie.m_Type);
        Assert.Null(strippedAndroid.m_Type);
        Assert.True(store.TryGetLearnedTypeTree(28, hash, ctxTuanjie, out var gotTuanjie));
        Assert.Same(tuanjieTree, gotTuanjie);
        Assert.False(store.TryGetLearnedTypeTree(28, hash, out _));
    }

    [Fact]
    public void SessionAssets_MaterialAndDiagnostics_DeduplicateStringsAndReleaseOnClear()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "AsSessionDedup-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(tempDir);
        try
        {
            string filePath = Path.Combine(tempDir, "mats.assets");
            File.WriteAllBytes(filePath, BuildTwoIdenticalMaterialsSerializedFile());

            using var manager = new AssetsManager { LazyLoading = false };
            manager.LoadFiles(filePath);

            var mats = manager.assetsFileList.SelectMany(f => f.Objects).OfType<Material>().ToList();
            Assert.Equal(2, mats.Count);
            Assert.Same(mats[0].m_Name, mats[1].m_Name);
            Assert.Same(mats[0].m_ValidKeywords[0], mats[1].m_ValidKeywords[0]);
            Assert.Same(mats[0].disabledShaderPasses[0], mats[1].disabledShaderPasses[0]);
            Assert.Same(mats[0].stringTagMap[0].Key, mats[1].stringTagMap[0].Key);
            Assert.Same(mats[0].stringTagMap[0].Value, mats[1].stringTagMap[0].Value);
            Assert.Same(mats[0].m_SavedProperties.m_TexEnvs[0].Key, mats[1].m_SavedProperties.m_TexEnvs[0].Key);
            Assert.Same(mats[0].m_SavedProperties.m_Floats[0].Key, mats[1].m_SavedProperties.m_Floats[0].Key);

            // Repeated diagnostics share interned Code, Message, FilePath, EngineVersion references.
            for (int i = 0; i < 4; i++)
            {
                manager.RecordDiagnostic(new AssetDiagnostic(
                    new string(AssetDiagnosticCode.TypeTreeMissing.AsSpan()),
                    AssetOperationStage.Decoding,
                    AssetDiagnosticSeverity.Warning,
                    new string("Repeated diagnostic message".AsSpan()),
                    FilePath: new string(filePath.AsSpan()),
                    EngineVersion: new string("2022.3.62f2".AsSpan())));
            }

            var diags = manager.Diagnostics;
            Assert.Equal(4, diags.Count);
            Assert.Same(diags[0].Code, diags[1].Code);
            Assert.Same(diags[0].Message, diags[1].Message);
            Assert.Same(diags[0].FilePath, diags[1].FilePath);
            Assert.Same(diags[0].EngineVersion, diags[1].EngineVersion);

            Assert.True(manager.SessionStrings.UniqueStringCount > 0);
            Assert.True(manager.SessionStrings.HitCount > 0);

            // Trimming temporary metadata caches preserves live objects and strings.
            manager.TrimSessionMetadataCaches();
            Assert.Equal(2, manager.assetsFileList.SelectMany(f => f.Objects).OfType<Material>().Count());

            // Clearing releases all session metadata tables.
            manager.Clear();
            Assert.Equal(0, manager.SessionStrings.UniqueStringCount);
            Assert.Equal(0, manager.TypeTreePool.PooledTreeCount);
            Assert.Equal(0, manager.TypeTreePool.PooledNodeCount);
            Assert.Empty(manager.Diagnostics);
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void ArchitectureGuard_ProductionCodeDoesNotCallGlobalStringIntern()
    {
        string baseDir = AppContext.BaseDirectory;
        string[] productionAssemblies =
        {
            "AssetStudio.dll",
            "AssetStudio.Models.dll",
            "AssetStudio.Indexing.dll",
            "AssetStudio.Analysis.dll",
            "AssetStudio.Modding.dll",
            "AssetStudio.Scripting.dll",
            "AssetStudio.ProjectStorage.dll",
            "AssetStudio.UseCases.dll",
            "AssetStudio.Sdk.dll",
            "AssetStudioUtility.dll",
            "AssetStudio.Avalonia.dll",
            "AssetStudio.CLI.dll",
            "Texture2DDecoderWrapper.dll"
        };

        var violations = new List<string>();
        int inspectedAssemblies = 0;
        foreach (string dllName in productionAssemblies)
        {
            string dllPath = Path.Combine(baseDir, dllName);
            if (!File.Exists(dllPath))
            {
                continue;
            }

            inspectedAssemblies++;
            using var stream = File.OpenRead(dllPath);
            using var peReader = new PEReader(stream);
            if (!peReader.HasMetadata)
            {
                continue;
            }

            MetadataReader md = peReader.GetMetadataReader();
            foreach (MemberReferenceHandle handle in md.MemberReferences)
            {
                MemberReference member = md.GetMemberReference(handle);
                string memberName = md.GetString(member.Name);
                if (!string.Equals(memberName, "Intern", StringComparison.Ordinal))
                {
                    continue;
                }

                if (member.Parent.Kind == HandleKind.TypeReference)
                {
                    TypeReference parentType = md.GetTypeReference((TypeReferenceHandle)member.Parent);
                    string typeName = md.GetString(parentType.Name);
                    string typeNs = md.GetString(parentType.Namespace);
                    if (string.Equals(typeNs, "System", StringComparison.Ordinal)
                        && string.Equals(typeName, "String", StringComparison.Ordinal))
                    {
                        violations.Add($"{dllName} references System.String::Intern");
                    }
                }
            }
        }

        Assert.True(inspectedAssemblies >= 10, $"Expected to inspect production assemblies, only found {inspectedAssemblies}.");
        Assert.Empty(violations);
    }

    private static List<TypeTreeNode> BuildSampleTypeTree(string customFieldName)
    {
        return new List<TypeTreeNode>
        {
            new("MonoBehaviour", "Base", 0, false) { m_ByteSize = -1, m_Index = 0, m_Version = 1 },
            new("string", "m_Name", 1, false) { m_ByteSize = -1, m_Index = 1, m_Version = 1 },
            new("Array", "Array", 2, true) { m_ByteSize = -1, m_Index = 2, m_TypeFlags = 1, m_Version = 1 },
            new("int", "size", 3, false) { m_ByteSize = 4, m_Index = 3, m_Version = 1 },
            new("char", "data", 3, false) { m_ByteSize = 1, m_Index = 4, m_Version = 1 },
            new("float", customFieldName, 1, false) { m_ByteSize = 4, m_Index = 5, m_Version = 1 }
        };
    }

    private static byte[] SerializeBlob(List<TypeTreeNode> nodes, bool permuteStrings, bool bigEndian, out int stringBufferLen)
    {
        var commonReverse = new Dictionary<string, uint>(StringComparer.Ordinal);
        foreach (var kv in CommonString.StringBuffer)
        {
            commonReverse.TryAdd(kv.Value, 0x80000000u | kv.Key);
        }

        var localStrings = new List<string>();
        var localOffsets = new Dictionary<string, uint>(StringComparer.Ordinal);

        if (permuteStrings)
        {
            // Add dummy unused prefix + reverse local order so raw local offsets differ completely.
            localStrings.Add("unused_padding_marker");
            localOffsets["unused_padding_marker"] = 0;
            for (int i = nodes.Count - 1; i >= 0; i--)
            {
                TryAddLocal(nodes[i].m_Name);
                TryAddLocal(nodes[i].m_Type);
            }
        }
        else
        {
            for (int i = 0; i < nodes.Count; i++)
            {
                TryAddLocal(nodes[i].m_Type);
                TryAddLocal(nodes[i].m_Name);
            }
        }

        using var strMs = new MemoryStream();
        foreach (string s in localStrings)
        {
            localOffsets[s] = (uint)strMs.Position;
            strMs.Write(Encoding.UTF8.GetBytes(s));
            strMs.WriteByte(0);
        }

        byte[] strBuf = strMs.ToArray();
        stringBufferLen = strBuf.Length;

        byte[] blob = new byte[nodes.Count * 32 + strBuf.Length];
        for (int i = 0; i < nodes.Count; i++)
        {
            var n = nodes[i];
            uint typeOff = commonReverse.TryGetValue(n.m_Type, out uint ct) ? ct : localOffsets[n.m_Type];
            uint nameOff = commonReverse.TryGetValue(n.m_Name, out uint cn) ? cn : localOffsets[n.m_Name];
            Span<byte> rec = blob.AsSpan(i * 32, 32);
            if (bigEndian)
            {
                BinaryPrimitives.WriteUInt16BigEndian(rec.Slice(0, 2), (ushort)n.m_Version);
                rec[2] = (byte)n.m_Level;
                rec[3] = (byte)n.m_TypeFlags;
                BinaryPrimitives.WriteUInt32BigEndian(rec.Slice(4, 4), typeOff);
                BinaryPrimitives.WriteUInt32BigEndian(rec.Slice(8, 4), nameOff);
                BinaryPrimitives.WriteInt32BigEndian(rec.Slice(12, 4), n.m_ByteSize);
                BinaryPrimitives.WriteInt32BigEndian(rec.Slice(16, 4), n.m_Index);
                BinaryPrimitives.WriteInt32BigEndian(rec.Slice(20, 4), n.m_MetaFlag);
                BinaryPrimitives.WriteUInt64BigEndian(rec.Slice(24, 8), n.m_RefTypeHash);
            }
            else
            {
                BinaryPrimitives.WriteUInt16LittleEndian(rec.Slice(0, 2), (ushort)n.m_Version);
                rec[2] = (byte)n.m_Level;
                rec[3] = (byte)n.m_TypeFlags;
                BinaryPrimitives.WriteUInt32LittleEndian(rec.Slice(4, 4), typeOff);
                BinaryPrimitives.WriteUInt32LittleEndian(rec.Slice(8, 4), nameOff);
                BinaryPrimitives.WriteInt32LittleEndian(rec.Slice(12, 4), n.m_ByteSize);
                BinaryPrimitives.WriteInt32LittleEndian(rec.Slice(16, 4), n.m_Index);
                BinaryPrimitives.WriteInt32LittleEndian(rec.Slice(20, 4), n.m_MetaFlag);
                BinaryPrimitives.WriteUInt64LittleEndian(rec.Slice(24, 8), n.m_RefTypeHash);
            }
        }

        Buffer.BlockCopy(strBuf, 0, blob, nodes.Count * 32, strBuf.Length);
        return blob;

        void TryAddLocal(string s)
        {
            if (!commonReverse.ContainsKey(s) && localOffsets.TryAdd(s, 0))
            {
                localStrings.Add(s);
            }
        }
    }

    private static byte[] BuildTwoIdenticalMaterialsSerializedFile()
    {
        byte[] payload;
        using (var oms = new MemoryStream())
        using (var obw = new BinaryWriter(oms))
        {
            WriteAlignedString(obw, "SharedHeroMaterial");
            obw.Write(0); obw.Write(0L); // m_Shader
            obw.Write(1); WriteAlignedString(obw, "_NORMALMAP"); // m_ValidKeywords
            obw.Write(0); // m_InvalidKeywords
            obw.Write(0u); // m_LightmapFlags
            obw.Write((byte)1); obw.Write((byte)0); Align4(obw); // instancing, doubleSided
            obw.Write(-1); // customRenderQueue
            obw.Write(1); WriteAlignedString(obw, "RenderType"); WriteAlignedString(obw, "Opaque"); // stringTagMap
            obw.Write(1); WriteAlignedString(obw, "SHADOWCASTER"); // disabledShaderPasses
            obw.Write(1); WriteAlignedString(obw, "_BaseMap"); obw.Write(0); obw.Write(0L); obw.Write(1f); obw.Write(1f); obw.Write(0f); obw.Write(0f); // m_TexEnvs
            obw.Write(0); // m_Ints
            obw.Write(1); WriteAlignedString(obw, "_Smoothness"); obw.Write(0.75f); // m_Floats
            obw.Write(0); // m_Colors
            obw.Write(0); // m_BuildTextureStacks
            payload = oms.ToArray();
        }

        using var data = new MemoryStream();
        long off0 = 0;
        data.Write(payload);
        while (data.Position % 8 != 0) data.WriteByte(0);
        long off1 = data.Position;
        data.Write(payload);

        using var meta = new MemoryStream();
        using var bw = new BinaryWriter(meta);
        bw.Write(Encoding.ASCII.GetBytes("2022.3.62f2\0"));
        bw.Write((int)BuildTarget.StandaloneWindows64);
        bw.Write((byte)0); // m_EnableTypeTree = false
        bw.Write(1); // typeCount
        bw.Write((int)ClassIDType.Material);
        bw.Write((byte)0);
        bw.Write((short)-1);
        bw.Write(new byte[16]); // oldTypeHash
        bw.Write(2); // objectCount
        while (meta.Position % 4 != 0) meta.WriteByte(0);
        bw.Write(1L); bw.Write(off0); bw.Write((uint)payload.Length); bw.Write(0);
        bw.Write(2L); bw.Write(off1); bw.Write((uint)payload.Length); bw.Write(0);
        bw.Write(0); // scripts
        bw.Write(0); // externals
        bw.Write(0); // refTypes
        bw.Write((byte)0); // userInfo

        byte[] metaBytes = meta.ToArray();
        byte[] dataBytes = data.ToArray();
        long dataOffset = 48 + metaBytes.Length;
        if (dataOffset % 16 != 0) dataOffset += 16 - (dataOffset % 16);
        long fileSize = dataOffset + dataBytes.Length;
        byte[] full = new byte[fileSize];
        BinaryPrimitives.WriteUInt32BigEndian(full.AsSpan(8, 4), 22u);
        BinaryPrimitives.WriteUInt32BigEndian(full.AsSpan(20, 4), (uint)metaBytes.Length);
        BinaryPrimitives.WriteInt64BigEndian(full.AsSpan(24, 8), fileSize);
        BinaryPrimitives.WriteInt64BigEndian(full.AsSpan(32, 8), dataOffset);
        Buffer.BlockCopy(metaBytes, 0, full, 48, metaBytes.Length);
        Buffer.BlockCopy(dataBytes, 0, full, (int)dataOffset, dataBytes.Length);
        return full;
    }

    private static void WriteAlignedString(BinaryWriter bw, string s)
    {
        byte[] utf8 = Encoding.UTF8.GetBytes(s);
        bw.Write(utf8.Length);
        bw.Write(utf8);
        Align4(bw);
    }

    private static void Align4(BinaryWriter bw)
    {
        while (bw.BaseStream.Position % 4 != 0)
        {
            bw.Write((byte)0);
        }
    }
}

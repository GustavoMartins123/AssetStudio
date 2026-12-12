using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using Xunit;
using Xunit.Abstractions;

namespace AssetStudio.Tests;

public class SerializedFileMemoryTests
{
    private readonly ITestOutputHelper _output;

    public SerializedFileMemoryTests(ITestOutputHelper output)
    {
        _output = output;
    }

    [Fact]
    public void CompactObjectInfo_LayoutIs24BytesAndContainsNoManagedReferences()
    {
        Assert.Equal(24, Unsafe.SizeOf<CompactObjectInfo>());
        Assert.False(RuntimeHelpers.IsReferenceOrContainsReferences<CompactObjectInfo>());

        int[] typeIndices = [0, 1, 17, 65_535, CompactObjectInfo.MaxInlineTypeIndex];
        byte[] strippedValues = [0, 1, 42, 127, 255];
        foreach (int typeIndex in typeIndices)
        {
            foreach (byte stripped in strippedValues)
            {
                int packed = CompactObjectInfo.PackInline(typeIndex, stripped);
                var compact = new CompactObjectInfo(123L, 456L, 789u, packed);
                Assert.True(compact.IsInline);
                Assert.Equal(typeIndex, compact.InlineTypeIndex);
                Assert.Equal(stripped, compact.InlineStripped);
            }
        }

        int[] extraIndices = [0, 1, 16, 100_000, int.MaxValue];
        foreach (int extraIndex in extraIndices)
        {
            int packed = CompactObjectInfo.PackExtra(extraIndex);
            var compact = new CompactObjectInfo(-999L, 8192L, 64u, packed);
            Assert.False(compact.IsInline);
            Assert.Equal(extraIndex, compact.ExtraIndex);
        }
    }

    [Fact]
    public void FastMod_MatchesModuloAcrossPrimesAndBoundaryValues()
    {
        uint[] primes = [3u, 7u, 17u, 1_009u, 100_003u, 3_000_017u, 10_000_019u];
        uint[] samples = [0u, 1u, 2u, 3u, 4u, 7u, 16u, 17u, 18u, 1_008u, 1_009u, 1_010u, int.MaxValue, uint.MaxValue - 1u, uint.MaxValue];

        foreach (uint prime in primes)
        {
            ulong multiplier = CompactObjectInfoStore.GetFastModMultiplier(prime);
            foreach (uint sample in samples)
            {
                Assert.Equal(sample % prime, CompactObjectInfoStore.FastMod(sample, prime, multiplier));
            }

            Assert.Equal((prime - 1u) % prime, CompactObjectInfoStore.FastMod(prime - 1u, prime, multiplier));
            Assert.Equal(0u, CompactObjectInfoStore.FastMod(prime, prime, multiplier));
            Assert.Equal(1u, CompactObjectInfoStore.FastMod(prime + 1u, prime, multiplier));
        }
    }

    [Fact]
    public void SerializedFile_Format22_And_Format16_FieldParityAndZeroAllocLookups()
    {
        // 1) Modern Format 22 (LargeFilesSupport) with >4 GiB byteStart, negative/extreme PathIDs, multiple types.
        int[] typeClassIds =
        [
            (int)ClassIDType.GameObject,
            (int)ClassIDType.Transform,
            (int)ClassIDType.Material,
            (int)ClassIDType.Texture2D,
            (int)ClassIDType.MonoBehaviour,
            (int)ClassIDType.Mesh
        ];
        (long PathId, long RelStart, uint Size, int TypeIndex)[] entries22 =
        [
            (0L, 0L, 16u, 0),
            (1L, 16L, 64u, 1),
            (-1L, 80L, 128u, 2),
            (long.MinValue, 208L, 256u, 3),
            (long.MaxValue, 464L, 512u, 4),
            (-987_654_321_012_345L, 5_000_000_000L, 1024u, 5)
        ];

        byte[] raw22 = BuildFormat22File("2022.3.10f1", typeClassIds, entries22);
        using (var manager = new AssetsManager { LazyLoading = true })
        using (var ms = new MemoryStream(raw22, writable: false))
        using (var reader = new FileReader("modern22.assets", ms))
        {
            var sf = new SerializedFile(reader, manager);
            Assert.Equal(entries22.Length, sf.m_Objects.Count);
            Assert.Equal(entries22.Length, sf.ObjectInfoDic.Count);

            for (int i = 0; i < entries22.Length; i++)
            {
                var expected = entries22[i];
                var fromList = sf.m_Objects[i];
                Assert.True(sf.ObjectInfoDic.TryGetValue(expected.PathId, out var fromDic));
                Assert.NotNull(fromDic);

                Assert.Equal(expected.PathId, fromList.m_PathID);
                Assert.Equal(sf.header.m_DataOffset + expected.RelStart, fromList.byteStart);
                Assert.Equal(expected.Size, fromList.byteSize);
                Assert.Equal(expected.TypeIndex, fromList.typeID);
                Assert.Equal(typeClassIds[expected.TypeIndex], fromList.classID);
                Assert.Equal((ushort)0, fromList.isDestroyed);
                Assert.Equal((byte)0, fromList.stripped);
                Assert.Same(sf.m_Types[expected.TypeIndex], fromList.serializedType);

                // Value equality between materialized instances from m_Objects and ObjectInfoDic.
                Assert.Equal(fromList, fromDic);
                Assert.True(fromList == fromDic);
                Assert.False(fromList != fromDic);

                Assert.True(sf.TryGetObjectMetadata(expected.PathId, out long byteStart, out uint byteSize, out int classId, out int typeId));
                Assert.Equal(sf.header.m_DataOffset + expected.RelStart, byteStart);
                Assert.Equal(expected.Size, byteSize);
                Assert.Equal(typeClassIds[expected.TypeIndex], classId);
                Assert.Equal(expected.TypeIndex, typeId);

                Assert.True(sf.TryGetObjectClassId(expected.PathId, out int onlyClassId));
                Assert.Equal(typeClassIds[expected.TypeIndex], onlyClassId);
            }

            Assert.False(sf.TryGetObjectMetadata(424242L, out _, out _, out _, out _));
            Assert.False(sf.TryGetObjectClassId(424242L, out _));

            // Confirm updating m_Types[k].m_Type (e.g. via external TypeTree resolution) is reflected live.
            var attachedTree = new TypeTree { m_Nodes = [new TypeTreeNode { m_Type = "GameObject", m_Name = "Base" }] };
            sf.m_Types[0].m_Type = attachedTree;
            Assert.Same(attachedTree, sf.m_Objects[0].serializedType?.m_Type);
            Assert.Same(attachedTree, sf.ObjectInfoDic[0L].serializedType?.m_Type);

            // Confirm TryGetObjectMetadata and TryGetObjectClassId allocate 0 bytes on hot path.
            _ = sf.TryGetObjectMetadata(entries22[0].PathId, out _, out _, out _, out _);
            _ = sf.TryGetObjectClassId(entries22[0].PathId, out _);
            long allocBefore = GC.GetAllocatedBytesForCurrentThread();
            int classSum = 0;
            for (int iter = 0; iter < 5_000; iter++)
            {
                long id = entries22[iter % entries22.Length].PathId;
                sf.TryGetObjectMetadata(id, out _, out _, out int cid, out _);
                sf.TryGetObjectClassId(id, out int cid2);
                classSum += cid ^ cid2;
            }
            long allocAfter = GC.GetAllocatedBytesForCurrentThread();
            Assert.Equal(0, classSum);
            Assert.Equal(0L, allocAfter - allocBefore);
        }

        // 2) Format 16 (RefactoredClassId): tests stripped byte + m_ScriptTypeIndex in inline packing.
        (long PathId, uint RelStart, uint Size, int TypeIndex, short ScriptIndex, byte Stripped)[] entries16 =
        [
            (10L, 0u, 32u, 0, -1, 0),
            (20L, 32u, 48u, 1, 3, 1),
            (-30L, 80u, 64u, 2, 7, 255)
        ];
        byte[] raw16 = BuildFormat16File("5.5.4f1", [(int)ClassIDType.GameObject, (int)ClassIDType.MonoBehaviour, (int)ClassIDType.Texture2D], entries16);
        using (var manager = new AssetsManager { LazyLoading = true })
        using (var ms = new MemoryStream(raw16, writable: false))
        using (var reader = new FileReader("unity55_v16.assets", ms))
        {
            var sf = new SerializedFile(reader, manager);
            Assert.Equal(entries16.Length, sf.m_Objects.Count);
            Assert.Equal(entries16.Length, sf.ObjectInfoDic.Count);

            for (int i = 0; i < entries16.Length; i++)
            {
                var e = entries16[i];
                var info = sf.m_Objects[i];
                Assert.Equal(e.PathId, info.m_PathID);
                Assert.Equal(sf.header.m_DataOffset + e.RelStart, info.byteStart);
                Assert.Equal(e.Size, info.byteSize);
                Assert.Equal(e.TypeIndex, info.typeID);
                Assert.Equal(sf.m_Types[e.TypeIndex].classID, info.classID);
                Assert.Equal((ushort)0, info.isDestroyed);
                Assert.Equal(e.Stripped, info.stripped);
                Assert.Same(sf.m_Types[e.TypeIndex], info.serializedType);
                Assert.Equal(e.ScriptIndex, info.serializedType!.m_ScriptTypeIndex);
                Assert.Equal(info, sf.ObjectInfoDic[e.PathId]);
            }
        }
    }

    [Fact]
    public void SerializedFile_LegacyFormats_V10_V14_V15_ExactFieldParity()
    {
        // Format 10 (HasScriptTypeIndex = 11 -> format 10 reads isDestroyed ushort and 32-bit PathID).
        (int PathId, uint RelStart, uint Size, int TypeId, ushort ClassId, ushort IsDestroyed)[] entries10 =
        [
            (1, 0u, 16u, (int)ClassIDType.GameObject, (ushort)ClassIDType.GameObject, 0),
            (2, 16u, 24u, -5, (ushort)ClassIDType.MonoBehaviour, 1),
            (3, 40u, 32u, 999, (ushort)ClassIDType.TextAsset, 7)
        ];
        byte[] raw10 = BuildLegacyFormat10File("4.7.2f1", [(int)ClassIDType.GameObject, -5], entries10);
        using (var manager = new AssetsManager { LazyLoading = true })
        using (var ms = new MemoryStream(raw10, writable: false))
        using (var reader = new FileReader("legacy_v10.assets", ms))
        {
            var sf = new SerializedFile(reader, manager);
            Assert.Equal(entries10.Length, sf.m_Objects.Count);
            Assert.Equal(entries10.Length, sf.ObjectInfoDic.Count);

            for (int i = 0; i < entries10.Length; i++)
            {
                var e = entries10[i];
                var info = sf.m_Objects[i];
                Assert.Equal((long)e.PathId, info.m_PathID);
                Assert.Equal(sf.header.m_DataOffset + e.RelStart, info.byteStart);
                Assert.Equal(e.Size, info.byteSize);
                Assert.Equal(e.TypeId, info.typeID);
                Assert.Equal((int)e.ClassId, info.classID);
                Assert.Equal(e.IsDestroyed, info.isDestroyed);
                Assert.Equal((byte)0, info.stripped);

                var expectedType = sf.m_Types.FirstOrDefault(t => t.classID == e.TypeId);
                Assert.Same(expectedType, info.serializedType);
                Assert.Equal(info, sf.ObjectInfoDic[e.PathId]);

                Assert.True(sf.TryGetObjectMetadata(e.PathId, out long bs, out uint sz, out int cid, out int tid));
                Assert.Equal(info.byteStart, bs);
                Assert.Equal(info.byteSize, sz);
                Assert.Equal(info.classID, cid);
                Assert.Equal(info.typeID, tid);
            }
        }

        // Format 14 (64-bit PathID, scriptTypeIndex, no stripped byte) & Format 15 (adds stripped byte).
        foreach (uint legacyFormat in new[] { 14u, 15u })
        {
            (long PathId, uint RelStart, uint Size, int TypeId, ushort ClassId, short ScriptIndex, byte Stripped)[] entries =
            [
                (100L, 0u, 20u, (int)ClassIDType.Transform, (ushort)ClassIDType.Transform, -1, 0),
                (-200L, 20u, 44u, -12, (ushort)ClassIDType.MonoBehaviour, 4, 1),
                (300L, 64u, 12u, 7777, (ushort)ClassIDType.Material, -1, 2) // TypeId not in m_Types => serializedType == null
            ];
            byte[] raw = BuildLegacyFormat14Or15File(legacyFormat, "5.3.6f1", [(int)ClassIDType.Transform, -12], entries);
            using var manager = new AssetsManager { LazyLoading = true };
            using var ms = new MemoryStream(raw, writable: false);
            using var reader = new FileReader($"legacy_v{legacyFormat}.assets", ms);
            var sf = new SerializedFile(reader, manager);

            Assert.Equal(entries.Length, sf.m_Objects.Count);
            Assert.Equal(entries.Length, sf.ObjectInfoDic.Count);

            for (int i = 0; i < entries.Length; i++)
            {
                var e = entries[i];
                var info = sf.m_Objects[i];
                Assert.Equal(e.PathId, info.m_PathID);
                Assert.Equal(sf.header.m_DataOffset + e.RelStart, info.byteStart);
                Assert.Equal(e.Size, info.byteSize);
                Assert.Equal(e.TypeId, info.typeID);
                Assert.Equal((int)e.ClassId, info.classID);
                Assert.Equal((ushort)0, info.isDestroyed);
                Assert.Equal(legacyFormat == 15u ? e.Stripped : (byte)0, info.stripped);

                var expectedType = sf.m_Types.FirstOrDefault(t => t.classID == e.TypeId);
                Assert.Same(expectedType, info.serializedType);
                if (expectedType != null)
                {
                    Assert.Equal(e.ScriptIndex, expectedType.m_ScriptTypeIndex);
                }

                Assert.Equal(info, sf.ObjectInfoDic[e.PathId]);
                Assert.True(sf.TryGetObjectClassId(e.PathId, out int cid));
                Assert.Equal((int)e.ClassId, cid);
            }
        }
    }

    [Fact]
    public void SerializedFile_DuplicateAndNegativePathIds_PreserveLastWinsDictionarySemantics()
    {
        int[] typeClassIds = [(int)ClassIDType.GameObject, (int)ClassIDType.Mesh, (int)ClassIDType.Material];
        (long PathId, long RelStart, uint Size, int TypeIndex)[] entries =
        [
            (-42L, 0L, 16u, 0),
            (0L, 16L, 24u, 1),
            (-42L, 40L, 64u, 2), // duplicate of -42L (wins in ObjectInfoDic)
            (long.MinValue, 104L, 32u, 0),
            (0L, 136L, 48u, 2),  // duplicate of 0L (wins in ObjectInfoDic)
            (99L, 184L, 12u, 1)
        ];

        byte[] raw = BuildFormat22File("2022.3.10f1", typeClassIds, entries);
        using var manager = new AssetsManager { LazyLoading = true };
        using var ms = new MemoryStream(raw, writable: false);
        using var reader = new FileReader("duplicates.assets", ms);
        var sf = new SerializedFile(reader, manager);

        Assert.Equal(6, sf.m_Objects.Count);
        Assert.Equal(4, sf.ObjectInfoDic.Count);

        // m_Objects retains every entry in file order.
        Assert.Equal(16u, sf.m_Objects[0].byteSize);
        Assert.Equal(64u, sf.m_Objects[2].byteSize);

        // ObjectInfoDic resolves duplicates to the last occurrence.
        Assert.Equal(sf.m_Objects[2], sf.ObjectInfoDic[-42L]);
        Assert.Equal(sf.m_Objects[4], sf.ObjectInfoDic[0L]);
        Assert.Equal(sf.m_Objects[3], sf.ObjectInfoDic[long.MinValue]);
        Assert.Equal(sf.m_Objects[5], sf.ObjectInfoDic[99L]);

        Assert.True(sf.TryGetObjectMetadata(-42L, out long bs, out uint sz, out int cid, out int tid));
        Assert.Equal(sf.header.m_DataOffset + 40L, bs);
        Assert.Equal(64u, sz);
        Assert.Equal((int)ClassIDType.Material, cid);
        Assert.Equal(2, tid);

        var enumeratedKeys = sf.ObjectInfoDic.Keys.ToList();
        Assert.Equal(4, enumeratedKeys.Count);
        Assert.Equal(4, enumeratedKeys.Distinct().Count());
        Assert.Equal(4, sf.ObjectInfoDic.Values.Count);
        Assert.Equal(4, sf.ObjectInfoDic.Count());
    }

    [Fact]
    public void CompactObjectInfo_Mutations_ImplicitConversions_And_ClearTrimExcess_PreserveFullIsolation()
    {
        int[] typeClassIds = [(int)ClassIDType.GameObject, (int)ClassIDType.Transform, (int)ClassIDType.Camera];
        (long PathId, long RelStart, uint Size, int TypeIndex)[] entries =
        [
            (10L, 0L, 16u, 0),
            (20L, 16L, 32u, 1),
            (30L, 48L, 64u, 2)
        ];

        byte[] raw = BuildFormat22File("6000.0.23f1", typeClassIds, entries);
        using var manager = new AssetsManager { LazyLoading = true };
        using var ms = new MemoryStream(raw, writable: false);
        using var reader = new FileReader("mutations.assets", ms);
        var sf = new SerializedFile(reader, manager);

        // 1) Mutate m_Objects via Add, indexer set, Insert, RemoveAt — ObjectInfoDic must stay unaffected.
        var customType = new SerializedType { classID = (int)ClassIDType.Light };
        var added = new ObjectInfo
        {
            m_PathID = 40L,
            byteStart = 999L,
            byteSize = 120u,
            typeID = 99,
            classID = (int)ClassIDType.Light,
            isDestroyed = 2,
            stripped = 3,
            serializedType = customType
        };
        sf.m_Objects.Add(added);
        Assert.Equal(4, sf.m_Objects.Count);
        Assert.Equal(3, sf.ObjectInfoDic.Count);
        Assert.Equal(added, sf.m_Objects[3]);
        Assert.Same(customType, sf.m_Objects[3].serializedType);
        Assert.Contains(added, sf.m_Objects);
        Assert.Equal(3, sf.m_Objects.IndexOf(added));

        var replaced = new ObjectInfo { m_PathID = 10L, byteStart = 555L, byteSize = 77u, classID = (int)ClassIDType.AudioClip, typeID = 83 };
        sf.m_Objects[0] = replaced; // triggers copy-on-write detach from shared store
        Assert.Equal(replaced, sf.m_Objects[0]);
        Assert.Equal(sf.header.m_DataOffset + 0L, sf.ObjectInfoDic[10L].byteStart); // dict still sees original!
        Assert.Equal((int)ClassIDType.GameObject, sf.ObjectInfoDic[10L].classID);

        sf.m_Objects.Insert(1, new ObjectInfo { m_PathID = 15L, classID = (int)ClassIDType.Mesh });
        Assert.Equal(5, sf.m_Objects.Count);
        Assert.Equal(15L, sf.m_Objects[1].m_PathID);
        sf.m_Objects.RemoveAt(1);
        Assert.Equal(4, sf.m_Objects.Count);

        // 2) Mutate ObjectInfoDic via indexer set (override existing + insert new), TryAdd, Remove.
        var dictOverride = new ObjectInfo { m_PathID = 20L, byteStart = 7777L, byteSize = 88u, classID = (int)ClassIDType.Shader, typeID = 48 };
        sf.ObjectInfoDic[20L] = dictOverride;
        Assert.Equal(3, sf.ObjectInfoDic.Count); // count unchanged when overriding existing key
        Assert.Same(dictOverride, sf.ObjectInfoDic[20L]);
        Assert.True(sf.TryGetObjectMetadata(20L, out long ovBs, out uint ovSz, out int ovCid, out int ovTid));
        Assert.Equal(7777L, ovBs);
        Assert.Equal(88u, ovSz);
        Assert.Equal((int)ClassIDType.Shader, ovCid);
        Assert.Equal(48, ovTid);

        var dictAdded = new ObjectInfo { m_PathID = 500L, classID = (int)ClassIDType.BoxCollider, typeID = (int)ClassIDType.BoxCollider };
        Assert.True(sf.ObjectInfoDic.TryAdd(500L, dictAdded));
        Assert.False(sf.ObjectInfoDic.TryAdd(500L, dictAdded));
        Assert.Equal(4, sf.ObjectInfoDic.Count);
        Assert.Same(dictAdded, sf.ObjectInfoDic.GetValueOrDefault(500L));
        Assert.Null(sf.ObjectInfoDic.GetValueOrDefault(999999L));

        Assert.True(sf.ObjectInfoDic.Remove(30L, out var removed30));
        Assert.Equal(30L, removed30.m_PathID);
        Assert.Equal(3, sf.ObjectInfoDic.Count);
        Assert.False(sf.ObjectInfoDic.ContainsKey(30L));
        Assert.False(sf.TryGetObjectClassId(30L, out _));

        // 3) Implicit conversions to/from List<ObjectInfo> and Dictionary<long, ObjectInfo> and [] collection expression.
        List<ObjectInfo> materializedList = sf.m_Objects;
        Assert.Equal(sf.m_Objects.Count, materializedList.Count);
        Dictionary<long, ObjectInfo> materializedDict = sf.ObjectInfoDic;
        Assert.Equal(sf.ObjectInfoDic.Count, materializedDict.Count);
        Assert.Same(dictOverride, materializedDict[20L]);

        // 4) Independent Clear + TrimExcess in both orders.
        using (var ms2 = new MemoryStream(raw, writable: false))
        using (var reader2 = new FileReader("clear_list_first.assets", ms2))
        {
            var sf2 = new SerializedFile(reader2, manager);
            sf2.m_Objects.Clear();
            sf2.m_Objects.TrimExcess();
            Assert.Empty(sf2.m_Objects);
            // ObjectInfoDic still intact before its own Clear!
            Assert.Equal(3, sf2.ObjectInfoDic.Count);
            Assert.True(sf2.TryGetObjectClassId(20L, out int cid20));
            Assert.Equal((int)ClassIDType.Transform, cid20);

            sf2.ObjectInfoDic.Clear();
            sf2.ObjectInfoDic.TrimExcess();
            Assert.Empty(sf2.ObjectInfoDic);
            Assert.False(sf2.TryGetObjectClassId(20L, out _));
        }

        using (var ms3 = new MemoryStream(raw, writable: false))
        using (var reader3 = new FileReader("clear_dict_first.assets", ms3))
        {
            var sf3 = new SerializedFile(reader3, manager);
            sf3.ObjectInfoDic.Clear();
            sf3.ObjectInfoDic.TrimExcess();
            Assert.Empty(sf3.ObjectInfoDic);
            // m_Objects still intact before its own Clear!
            Assert.Equal(3, sf3.m_Objects.Count);
            Assert.Equal(20L, sf3.m_Objects[1].m_PathID);

            sf3.m_Objects.Clear();
            sf3.m_Objects.TrimExcess();
            Assert.Empty(sf3.m_Objects);
        }

        // 5) Synthetic assignments (new List<ObjectInfo>(), [], new Dictionary<long, ObjectInfo>()).
        sf.m_Objects = new List<ObjectInfo>();
        sf.m_Objects.Add(new ObjectInfo { m_PathID = 1L, classID = (int)ClassIDType.GameObject });
        Assert.Single(sf.m_Objects);
        sf.m_Objects = [];
        Assert.Empty(sf.m_Objects);

        var externalDic = new Dictionary<long, ObjectInfo>();
        sf.ObjectInfoDic = externalDic;
        externalDic[77L] = new ObjectInfo { m_PathID = 77L, byteStart = 12L, byteSize = 34u, classID = (int)ClassIDType.Mesh, typeID = 43 };
        Assert.True(sf.TryGetObjectMetadata(77L, out long extBs, out uint extSz, out int extCid, out int extTid));
        Assert.Equal(12L, extBs);
        Assert.Equal(34u, extSz);
        Assert.Equal((int)ClassIDType.Mesh, extCid);
        Assert.Equal(43, extTid);
    }

    [Fact]
    public void SerializedFile_TwoMillionObjects_MemoryFootprintAndLookupPerformance()
    {
        const int objectCount = 2_000_000;
        const int lookupSamples = 100_000;
        int[] typeClassIds =
        [
            (int)ClassIDType.GameObject,
            (int)ClassIDType.Transform,
            (int)ClassIDType.MeshRenderer,
            (int)ClassIDType.MeshFilter,
            (int)ClassIDType.Mesh,
            (int)ClassIDType.Material,
            (int)ClassIDType.Texture2D,
            (int)ClassIDType.Shader,
            (int)ClassIDType.MonoBehaviour,
            (int)ClassIDType.BoxCollider,
            (int)ClassIDType.AudioClip,
            (int)ClassIDType.AnimationClip,
            (int)ClassIDType.Light,
            (int)ClassIDType.Camera,
            (int)ClassIDType.ParticleSystem,
            (int)ClassIDType.RectTransform
        ];

        string tempPath = Path.Combine(Path.GetTempPath(), $"as_compact_2m_{Guid.NewGuid():N}.assets");
        try
        {
            WriteFormat22FileToDisk(tempPath, "2022.3.40f1", typeClassIds, objectCount);

            // Force clean Gen2 baseline before loading SerializedFile.
            ForceFullGc();
            long baselineHeap = GC.GetTotalMemory(forceFullCollection: true);

            using var manager = new AssetsManager { LazyLoading = true };
            using var fs = new FileStream(tempPath, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize: 1 << 16);
            using var reader = new FileReader(tempPath, fs);

            var parseWatch = Stopwatch.StartNew();
            var sf = new SerializedFile(reader, manager);
            parseWatch.Stop();

            ForceFullGc();
            long afterLoadHeap = GC.GetTotalMemory(forceFullCollection: true);
            long retainedBytes = Math.Max(0L, afterLoadHeap - baselineHeap);
            double retainedMiB = retainedBytes / (1024.0 * 1024.0);

            Assert.Equal(objectCount, sf.m_Objects.Count);
            Assert.Equal(objectCount, sf.ObjectInfoDic.Count);

            // Spot-check boundary & mixed-sign PathIDs for exact field parity.
            int[] checkIndices = [0, 1, 2, 12_345, 999_999, 1_500_000, objectCount - 2, objectCount - 1];
            foreach (int idx in checkIndices)
            {
                long expectedPathId = ComputeBenchmarkPathId(idx);
                int expectedTypeIndex = idx & 15;
                long expectedByteStart = sf.header.m_DataOffset + (long)idx * 16L;
                uint expectedByteSize = (uint)(16 + (idx & 255));

                var fromList = sf.m_Objects[idx];
                Assert.Equal(expectedPathId, fromList.m_PathID);
                Assert.Equal(expectedByteStart, fromList.byteStart);
                Assert.Equal(expectedByteSize, fromList.byteSize);
                Assert.Equal(expectedTypeIndex, fromList.typeID);
                Assert.Equal(typeClassIds[expectedTypeIndex], fromList.classID);
                Assert.Same(sf.m_Types[expectedTypeIndex], fromList.serializedType);

                Assert.True(sf.ObjectInfoDic.TryGetValue(expectedPathId, out var fromDic));
                Assert.Equal(fromList, fromDic);

                Assert.True(sf.TryGetObjectMetadata(expectedPathId, out long bs, out uint sz, out int cid, out int tid));
                Assert.Equal(expectedByteStart, bs);
                Assert.Equal(expectedByteSize, sz);
                Assert.Equal(typeClassIds[expectedTypeIndex], cid);
                Assert.Equal(expectedTypeIndex, tid);
            }

            // Benchmark O(1) lookups (100k zero-alloc metadata hits, 100k ObjectInfoDic hits, 100k misses).
            var metaWatch = Stopwatch.StartNew();
            long allocBeforeMeta = GC.GetAllocatedBytesForCurrentThread();
            long metaChecksum = 0;
            for (int i = 0; i < lookupSamples; i++)
            {
                int idx = (int)((i * 19_997L) % objectCount);
                long pathId = ComputeBenchmarkPathId(idx);
                Assert.True(sf.TryGetObjectMetadata(pathId, out long bs, out uint sz, out int cid, out _));
                metaChecksum += bs + sz + cid;
            }
            long allocAfterMeta = GC.GetAllocatedBytesForCurrentThread();
            metaWatch.Stop();
            Assert.True(metaChecksum != 0);
            Assert.Equal(0L, allocAfterMeta - allocBeforeMeta);

            var dicWatch = Stopwatch.StartNew();
            long dicChecksum = 0;
            for (int i = 0; i < lookupSamples; i++)
            {
                int idx = (int)((i * 19_997L) % objectCount);
                long pathId = ComputeBenchmarkPathId(idx);
                Assert.True(sf.ObjectInfoDic.TryGetValue(pathId, out var info));
                dicChecksum += info.byteStart + info.byteSize + info.classID;
            }
            dicWatch.Stop();
            Assert.Equal(metaChecksum, dicChecksum);

            var missWatch = Stopwatch.StartNew();
            int missHits = 0;
            for (int i = 0; i < lookupSamples; i++)
            {
                long absentId = 7_000_000_000_000L + i;
                if (sf.TryGetObjectClassId(absentId, out _))
                {
                    missHits++;
                }
            }
            missWatch.Stop();
            Assert.Equal(0, missHits);

            // Measure Gen2 GC mark latency while 2M objects are live (zero GC references in CompactObjectInfo[]).
            var gcWatch = Stopwatch.StartNew();
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: false);
            gcWatch.Stop();

            GC.KeepAlive(sf);

            _output.WriteLine(
                $"2M-object SerializedFile: retained={retainedMiB:F2} MiB ({retainedBytes / (double)objectCount:F2} B/obj), " +
                $"parse={parseWatch.ElapsedMilliseconds} ms, " +
                $"100k TryGetObjectMetadata={metaWatch.Elapsed.TotalMilliseconds:F2} ms (0 B alloc), " +
                $"100k ObjectInfoDic.TryGetValue={dicWatch.Elapsed.TotalMilliseconds:F2} ms, " +
                $"100k misses={missWatch.Elapsed.TotalMilliseconds:F2} ms, " +
                $"Gen2 GC={gcWatch.Elapsed.TotalMilliseconds:F2} ms");

            // Target: <= 85 MiB (typically ~57-62 MiB, down from ~195 MiB).
            Assert.True(
                retainedBytes <= 85L * 1024 * 1024,
                $"Expected 2,000,000 compact ObjectInfo entries to retain <= 85 MiB, actual was {retainedMiB:F2} MiB ({retainedBytes:N0} bytes).");

            // Verify Clear + TrimExcess releases the entire compact store and bucket table back to GC.
            sf.m_Objects.Clear();
            sf.m_Objects.TrimExcess();
            sf.ObjectInfoDic.Clear();
            sf.ObjectInfoDic.TrimExcess();

            ForceFullGc();
            long afterClearHeap = GC.GetTotalMemory(forceFullCollection: true);
            long residualBytes = Math.Max(0L, afterClearHeap - baselineHeap);
            double residualMiB = residualBytes / (1024.0 * 1024.0);
            _output.WriteLine($"After Clear+TrimExcess residual={residualMiB:F2} MiB");
            Assert.True(
                residualBytes < 16L * 1024 * 1024,
                $"Expected Clear+TrimExcess to release compact store (~57-62 MiB); residual heap delta was {residualMiB:F2} MiB.");

            GC.KeepAlive(sf);
        }
        finally
        {
            try
            {
                if (File.Exists(tempPath))
                {
                    File.Delete(tempPath);
                }
            }
            catch
            {
                // Best-effort temp file cleanup.
            }
        }
    }

    private static long ComputeBenchmarkPathId(int index)
    {
        // Deterministic unique mix of positive and negative 64-bit PathIDs.
        long baseId = ((long)index + 1L) * 0x517CC1B727220A95L;
        return (index & 1) == 0 ? (baseId & 0x3FFF_FFFF_FFFF_FFFFL) + 1L : -((baseId & 0x3FFF_FFFF_FFFF_FFFFL) + 1L);
    }

    private static void ForceFullGc()
    {
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
        GC.WaitForPendingFinalizers();
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
    }

    private static void WriteBE32(BinaryWriter writer, uint value)
    {
        Span<byte> buf = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(buf, value);
        writer.Write(buf);
    }

    private static void WriteBE64(BinaryWriter writer, long value)
    {
        Span<byte> buf = stackalloc byte[8];
        BinaryPrimitives.WriteInt64BigEndian(buf, value);
        writer.Write(buf);
    }

    private static byte[] BuildFormat22File(
        string unityVersion,
        int[] typeClassIds,
        (long PathId, long RelStart, uint Size, int TypeIndex)[] entries)
    {
        using var metadataMs = new MemoryStream();
        using (var mw = new BinaryWriter(metadataMs, Encoding.UTF8, leaveOpen: true))
        {
            mw.Write(Encoding.ASCII.GetBytes(unityVersion));
            mw.Write((byte)0);
            mw.Write((int)BuildTarget.StandaloneWindows64);
            mw.Write(false); // m_EnableTypeTree

            mw.Write(typeClassIds.Length);
            foreach (int classId in typeClassIds)
            {
                mw.Write(classId);
                mw.Write(false); // m_IsStrippedType
                mw.Write((short)-1); // m_ScriptTypeIndex
                if (classId == 114)
                {
                    mw.Write(new byte[16]); // m_ScriptID
                }
                mw.Write(new byte[16]); // m_OldTypeHash
            }

            mw.Write(entries.Length);
            foreach (var entry in entries)
            {
                while ((metadataMs.Position & 3) != 0)
                {
                    mw.Write((byte)0);
                }
                mw.Write(entry.PathId);
                mw.Write(entry.RelStart);
                mw.Write(entry.Size);
                mw.Write(entry.TypeIndex);
            }

            mw.Write(0); // scriptCount
            mw.Write(0); // externalsCount
            mw.Write(0); // refTypesCount
            mw.Write((byte)0); // userInformation
        }

        byte[] metadata = metadataMs.ToArray();
        const long headerSize = 48;
        long dataOffset = headerSize + metadata.Length;
        long fileSize = dataOffset + 16;

        using var fileMs = new MemoryStream((int)fileSize);
        using (var bw = new BinaryWriter(fileMs, Encoding.UTF8, leaveOpen: true))
        {
            WriteBE32(bw, 0);
            WriteBE32(bw, 0);
            WriteBE32(bw, 22);
            WriteBE32(bw, 0);
            bw.Write((byte)0); // little-endian
            bw.Write(new byte[3]);
            WriteBE32(bw, (uint)metadata.Length);
            WriteBE64(bw, fileSize);
            WriteBE64(bw, dataOffset);
            WriteBE64(bw, 0L);
            bw.Write(metadata);
            bw.Write(new byte[16]);
        }

        return fileMs.ToArray();
    }

    private static void WriteFormat22FileToDisk(string path, string unityVersion, int[] typeClassIds, int objectCount)
    {
        using var fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, bufferSize: 1 << 20);
        using var bw = new BinaryWriter(fs, Encoding.UTF8, leaveOpen: true);

        const long headerSize = 48;
        // Reserve 48-byte header; backpatch exact sizes after writing metadata.
        bw.Write(new byte[headerSize]);

        long metadataStart = fs.Position;
        bw.Write(Encoding.ASCII.GetBytes(unityVersion));
        bw.Write((byte)0);
        bw.Write((int)BuildTarget.StandaloneWindows64);
        bw.Write(false); // m_EnableTypeTree

        bw.Write(typeClassIds.Length);
        foreach (int classId in typeClassIds)
        {
            bw.Write(classId);
            bw.Write(false);
            bw.Write((short)-1);
            if (classId == 114)
            {
                bw.Write(new byte[16]);
            }
            bw.Write(new byte[16]);
        }

        bw.Write(objectCount);
        // Align first object PathID to 4-byte stream boundary (each entry is 24 bytes = 4-byte aligned).
        while ((fs.Position & 3) != 0)
        {
            bw.Write((byte)0);
        }

        // Write in 64 KB chunks for fast disk generation (~50 ms for 2M objects = 48 MB).
        const int entriesPerChunk = 2048;
        var chunk = new byte[entriesPerChunk * 24];
        int written = 0;
        while (written < objectCount)
        {
            int batch = Math.Min(entriesPerChunk, objectCount - written);
            for (int j = 0; j < batch; j++)
            {
                int idx = written + j;
                int offset = j * 24;
                BinaryPrimitives.WriteInt64LittleEndian(chunk.AsSpan(offset, 8), ComputeBenchmarkPathId(idx));
                BinaryPrimitives.WriteInt64LittleEndian(chunk.AsSpan(offset + 8, 8), (long)idx * 16L);
                BinaryPrimitives.WriteUInt32LittleEndian(chunk.AsSpan(offset + 16, 4), (uint)(16 + (idx & 255)));
                BinaryPrimitives.WriteInt32LittleEndian(chunk.AsSpan(offset + 20, 4), idx & 15);
            }
            fs.Write(chunk, 0, batch * 24);
            written += batch;
        }

        bw.Write(0); // scriptCount
        bw.Write(0); // externalsCount
        bw.Write(0); // refTypesCount
        bw.Write((byte)0); // userInformation

        long metadataEnd = fs.Position;
        uint metadataSize = checked((uint)(metadataEnd - metadataStart));
        long dataOffset = metadataEnd;
        bw.Write(new byte[16]); // minimal payload tail
        long fileSize = fs.Position;

        fs.Position = 0;
        WriteBE32(bw, 0);
        WriteBE32(bw, 0);
        WriteBE32(bw, 22);
        WriteBE32(bw, 0);
        bw.Write((byte)0);
        bw.Write(new byte[3]);
        WriteBE32(bw, metadataSize);
        WriteBE64(bw, fileSize);
        WriteBE64(bw, dataOffset);
        WriteBE64(bw, 0L);
        bw.Flush();
    }

    private static byte[] BuildFormat16File(
        string unityVersion,
        int[] typeClassIds,
        (long PathId, uint RelStart, uint Size, int TypeIndex, short ScriptIndex, byte Stripped)[] entries)
    {
        using var metadataMs = new MemoryStream();
        using (var mw = new BinaryWriter(metadataMs, Encoding.UTF8, leaveOpen: true))
        {
            mw.Write(Encoding.ASCII.GetBytes(unityVersion));
            mw.Write((byte)0);
            mw.Write((int)BuildTarget.StandaloneWindows64);
            mw.Write(false); // m_EnableTypeTree

            mw.Write(typeClassIds.Length);
            foreach (int classId in typeClassIds)
            {
                mw.Write(classId);
                mw.Write(false); // m_IsStrippedType (>= v16)
                if (classId == 114)
                {
                    mw.Write(new byte[16]); // m_ScriptID
                }
                mw.Write(new byte[16]); // m_OldTypeHash
            }

            mw.Write(entries.Length);
            foreach (var e in entries)
            {
                while (((20 + metadataMs.Position) & 3) != 0)
                {
                    mw.Write((byte)0);
                }
                mw.Write(e.PathId);
                mw.Write(e.RelStart);
                mw.Write(e.Size);
                mw.Write(e.TypeIndex);
                mw.Write(e.ScriptIndex);
                mw.Write(e.Stripped);
            }

            mw.Write(0); // scriptCount
            mw.Write(0); // externalsCount
            mw.Write((byte)0); // userInformation
        }

        byte[] metadata = metadataMs.ToArray();
        const uint headerSize = 20;
        uint dataOffset = headerSize + (uint)metadata.Length;
        uint fileSize = dataOffset + 16;

        using var fileMs = new MemoryStream((int)fileSize);
        using (var bw = new BinaryWriter(fileMs, Encoding.UTF8, leaveOpen: true))
        {
            WriteBE32(bw, (uint)metadata.Length);
            WriteBE32(bw, fileSize);
            WriteBE32(bw, 16);
            WriteBE32(bw, dataOffset);
            bw.Write((byte)0);
            bw.Write(new byte[3]);
            bw.Write(metadata);
            bw.Write(new byte[16]);
        }

        return fileMs.ToArray();
    }

    private static byte[] BuildLegacyFormat10File(
        string unityVersion,
        int[] typeClassIds,
        (int PathId, uint RelStart, uint Size, int TypeId, ushort ClassId, ushort IsDestroyed)[] entries)
    {
        using var metadataMs = new MemoryStream();
        using (var mw = new BinaryWriter(metadataMs, Encoding.UTF8, leaveOpen: true))
        {
            mw.Write(Encoding.ASCII.GetBytes(unityVersion));
            mw.Write((byte)0);
            mw.Write((int)BuildTarget.StandaloneWindows64);
            // Format 10 < HasTypeTreeHashes (13): m_EnableTypeTree defaults to true, so each type has an empty TypeTree blob (0 nodes, 0 strings).
            mw.Write(typeClassIds.Length);
            foreach (int classId in typeClassIds)
            {
                mw.Write(classId);
                mw.Write(0); // numberOfNodes
                mw.Write(0); // stringBufferSize
            }

            mw.Write(0); // bigIDEnabled = 0 -> 32-bit PathID
            mw.Write(entries.Length);
            foreach (var e in entries)
            {
                mw.Write(e.PathId);
                mw.Write(e.RelStart);
                mw.Write(e.Size);
                mw.Write(e.TypeId);
                mw.Write(e.ClassId);
                mw.Write(e.IsDestroyed);
            }

            mw.Write(0); // externalsCount
            mw.Write((byte)0); // userInformation
        }

        byte[] metadata = metadataMs.ToArray();
        const uint headerSize = 20;
        uint dataOffset = headerSize + (uint)metadata.Length;
        uint fileSize = dataOffset + 16;

        using var fileMs = new MemoryStream((int)fileSize);
        using (var bw = new BinaryWriter(fileMs, Encoding.UTF8, leaveOpen: true))
        {
            WriteBE32(bw, (uint)metadata.Length);
            WriteBE32(bw, fileSize);
            WriteBE32(bw, 10);
            WriteBE32(bw, dataOffset);
            bw.Write((byte)0);
            bw.Write(new byte[3]);
            bw.Write(metadata);
            bw.Write(new byte[16]);
        }

        return fileMs.ToArray();
    }

    private static byte[] BuildLegacyFormat14Or15File(
        uint formatVersion,
        string unityVersion,
        int[] typeClassIds,
        (long PathId, uint RelStart, uint Size, int TypeId, ushort ClassId, short ScriptIndex, byte Stripped)[] entries)
    {
        using var metadataMs = new MemoryStream();
        using (var mw = new BinaryWriter(metadataMs, Encoding.UTF8, leaveOpen: true))
        {
            mw.Write(Encoding.ASCII.GetBytes(unityVersion));
            mw.Write((byte)0);
            mw.Write((int)BuildTarget.StandaloneWindows64);
            mw.Write(false); // m_EnableTypeTree

            mw.Write(typeClassIds.Length);
            foreach (int classId in typeClassIds)
            {
                mw.Write(classId);
                if (classId < 0)
                {
                    mw.Write(new byte[16]); // m_ScriptID for negative classID (< v16)
                }
                mw.Write(new byte[16]); // m_OldTypeHash
            }

            mw.Write(entries.Length);
            foreach (var e in entries)
            {
                while (((20 + metadataMs.Position) & 3) != 0)
                {
                    mw.Write((byte)0);
                }
                mw.Write(e.PathId);
                mw.Write(e.RelStart);
                mw.Write(e.Size);
                mw.Write(e.TypeId);
                mw.Write(e.ClassId);
                mw.Write(e.ScriptIndex);
                if (formatVersion == 15u)
                {
                    mw.Write(e.Stripped);
                }
            }

            mw.Write(0); // scriptCount
            mw.Write(0); // externalsCount
            mw.Write((byte)0); // userInformation
        }

        byte[] metadata = metadataMs.ToArray();
        const uint headerSize = 20;
        uint dataOffset = headerSize + (uint)metadata.Length;
        uint fileSize = dataOffset + 16;

        using var fileMs = new MemoryStream((int)fileSize);
        using (var bw = new BinaryWriter(fileMs, Encoding.UTF8, leaveOpen: true))
        {
            WriteBE32(bw, (uint)metadata.Length);
            WriteBE32(bw, fileSize);
            WriteBE32(bw, formatVersion);
            WriteBE32(bw, dataOffset);
            bw.Write((byte)0);
            bw.Write(new byte[3]);
            bw.Write(metadata);
            bw.Write(new byte[16]);
        }

        return fileMs.ToArray();
    }
}

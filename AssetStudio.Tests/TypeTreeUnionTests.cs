#nullable enable
using System;
using System.Buffers.Binary;
using System.Collections;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using AssetStudio.Avalonia.Services;
using Xunit;

namespace AssetStudio.Tests;

public sealed class TypeTreeUnionTests
{
    [Fact]
    public void ReadTypeTyped_MatchesReadType_AcrossPrimitivesStringsByteArraysStructsArraysMapsAndLimits()
    {
        var (tree, payload) = BuildComprehensiveSyntheticObject();
        using var reader = CreateReader(payload);

        var legacy = TypeTreeHelper.ReadType(tree, reader);
        long legacyEndPos = reader.Position;

        var typed = TypeTreeHelper.ReadTypeTyped(tree, reader);
        long typedEndPos = reader.Position;

        Assert.Equal(payload.Length, legacyEndPos);
        Assert.Equal(legacyEndPos, typedEndPos);
        Assert.True(typed.Count > 12);

        var bridged = typed.ToOrderedDictionary();
        AssertOrderedDictionariesEqual(legacy, bridged, "$");

        Assert.Equal(TypeTreeValueKind.SByte, typed["m_S8"].Kind);
        Assert.Equal(TypeTreeValueKind.Byte, typed["m_U8"].Kind);
        Assert.Equal(TypeTreeValueKind.Char, typed["m_Char1"].Kind);
        Assert.Equal(TypeTreeValueKind.Char, typed["m_Char2"].Kind);
        Assert.Equal(TypeTreeValueKind.Int16, typed["m_I16"].Kind);
        Assert.Equal(TypeTreeValueKind.UInt16, typed["m_U16"].Kind);
        Assert.Equal(TypeTreeValueKind.Int32, typed["m_I32"].Kind);
        Assert.Equal(TypeTreeValueKind.UInt32, typed["m_U32"].Kind);
        Assert.Equal(TypeTreeValueKind.Int64, typed["m_I64"].Kind);
        Assert.Equal(TypeTreeValueKind.UInt64, typed["m_U64"].Kind);
        Assert.Equal(TypeTreeValueKind.Single, typed["m_F32"].Kind);
        Assert.Equal(TypeTreeValueKind.Double, typed["m_F64"].Kind);
        Assert.Equal(TypeTreeValueKind.Bool, typed["m_Flag"].Kind);
        Assert.Equal(TypeTreeValueKind.String, typed["m_Text"].Kind);
        Assert.Equal(TypeTreeValueKind.ByteArray, typed["m_RawBytes"].Kind);
        Assert.Equal(TypeTreeValueKind.Object, typed["m_Position"].Kind);
        Assert.Equal(TypeTreeValueKind.List, typed["m_Numbers"].Kind);
        Assert.Equal(TypeTreeValueKind.PairList, typed["m_FloatMap"].Kind);

        Assert.True(typed["m_I32"] is int i32 && i32 == -123456789);
        Assert.True(typed["m_F32"] is float f32 && f32 == 3.25f);
        Assert.True(typed["m_Text"] is string text && text == "Hello_Union_UTF8_café");
        Assert.True(typed["m_RawBytes"] is byte[] raw && raw.SequenceEqual(new byte[] { 0xDE, 0xAD, 0xBE, 0xEF, 0x42 }));
        Assert.True(typed["m_Position"] is TypeTreeObject pos && pos["x"] is float px && px == 1.5f);

        Assert.True(TypeTreeHelper.TryReadTypeTyped(tree, reader, out var tryResult, out var tryError));
        Assert.Null(tryError);
        Assert.NotNull(tryResult);
        AssertOrderedDictionariesEqual(legacy, tryResult!.ToOrderedDictionary(), "$try");

        Assert.False(TypeTreeHelper.TryReadTypeTyped(null, reader, out var nullResult, out var nullError));
        Assert.Null(nullResult);
        Assert.False(string.IsNullOrEmpty(nullError));

        using var truncatedReader = CreateReader(payload[..8]);
        Assert.False(TypeTreeHelper.TryReadTypeTyped(tree, truncatedReader, out var truncResult, out var truncError));
        Assert.Null(truncResult);
        Assert.False(string.IsNullOrEmpty(truncError));
    }

    [Fact]
    public void ReadTypeTyped_MatchesReadType_ForZeroByteCollectionsDuplicateKeysAndTypedArrays()
    {
        var dupTree = new TypeTree
        {
            m_Nodes =
            [
                new("Root", "Base", 0, false),
                new("int", "m_Dup", 1, false) { m_ByteSize = 4 },
                new("int", "m_Mid", 1, false) { m_ByteSize = 4 },
                new("int", "m_Dup", 1, false) { m_ByteSize = 4 }
            ]
        };

        var dupPayload = new byte[12];
        BinaryPrimitives.WriteInt32LittleEndian(dupPayload.AsSpan(0), 111);
        BinaryPrimitives.WriteInt32LittleEndian(dupPayload.AsSpan(4), 222);
        BinaryPrimitives.WriteInt32LittleEndian(dupPayload.AsSpan(8), 333);

        using var dupReader = CreateReader(dupPayload);
        var legacyDup = TypeTreeHelper.ReadType(dupTree, dupReader);
        var typedDup = TypeTreeHelper.ReadTypeTyped(dupTree, dupReader);
        AssertOrderedDictionariesEqual(legacyDup, typedDup.ToOrderedDictionary(), "$dup");
        Assert.Equal("m_Dup", typedDup[0].Key);
        Assert.Equal("m_Mid", typedDup[1].Key);
        Assert.True(typedDup["m_Dup"] is int dupVal && dupVal == 333);

        var zeroArrayTree = new TypeTree
        {
            m_Nodes =
            [
                new("Root", "Base", 0, false),
                new("vector", "m_Empty", 1, false),
                new("Array", "Array", 2, false),
                new("int", "size", 3, false) { m_ByteSize = 4 },
                new("EmptyStruct", "data", 3, false) { m_ByteSize = 0 },
                new("int", "m_Tail", 1, false) { m_ByteSize = 4 }
            ]
        };

        var zeroPayload = new byte[8];
        BinaryPrimitives.WriteInt32LittleEndian(zeroPayload.AsSpan(0), 1025);
        BinaryPrimitives.WriteInt32LittleEndian(zeroPayload.AsSpan(4), 99);
        using var zeroReader = CreateReader(zeroPayload);

        var legacyZero = TypeTreeHelper.ReadType(zeroArrayTree, zeroReader);
        var typedZero = TypeTreeHelper.ReadTypeTyped(zeroArrayTree, zeroReader);
        Assert.Equal(TypeTreeValueKind.ZeroByteCollection, typedZero["m_Empty"].Kind);
        Assert.True(typedZero["m_Empty"] is TypeTreeZeroByteCollection zbc && zbc.Count == 1025);
        AssertOrderedDictionariesEqual(legacyZero, typedZero.ToOrderedDictionary(), "$zero");

        var zeroMapTree = new TypeTree
        {
            m_Nodes =
            [
                new("Root", "Base", 0, false),
                new("map", "m_EmptyMap", 1, false),
                new("Array", "Array", 2, false),
                new("int", "size", 3, false) { m_ByteSize = 4 },
                new("pair", "data", 3, false) { m_ByteSize = 0 },
                new("EmptyKey", "first", 4, false) { m_ByteSize = 0 },
                new("EmptyValue", "second", 4, false) { m_ByteSize = 0 },
                new("int", "m_Tail", 1, false) { m_ByteSize = 4 }
            ]
        };

        using var zeroMapReader = CreateReader(zeroPayload);
        var legacyZeroMap = TypeTreeHelper.ReadType(zeroMapTree, zeroMapReader);
        var typedZeroMap = TypeTreeHelper.ReadTypeTyped(zeroMapTree, zeroMapReader);
        Assert.Equal(TypeTreeValueKind.ZeroByteCollection, typedZeroMap["m_EmptyMap"].Kind);
        AssertOrderedDictionariesEqual(legacyZeroMap, typedZeroMap.ToOrderedDictionary(), "$zeroMap");

        int[] packedInts = [10, 20, 30, 40];
        var packedObj = new TypeTreeObject(2);
        packedObj["m_PackedInts"] = new TypeTreeValue((IList)packedInts);
        packedObj["m_Raw"] = new TypeTreeValue(new byte[] { 1, 2, 3 });
        Assert.Equal(TypeTreeValueKind.TypedArray, packedObj["m_PackedInts"].Kind);
        Assert.True(packedObj["m_PackedInts"] is IList packedList && packedList.Count == 4);
        Assert.Equal(TypeTreeValueKind.ByteArray, packedObj["m_Raw"].Kind);
        Assert.True(packedObj["m_Raw"] is byte[] rawBytes && rawBytes.Length == 3);

        var packedTreeResult = MonoBehaviourTreeBuilder.Build(packedObj);
        var legacyPackedTreeResult = MonoBehaviourTreeBuilder.Build(packedObj.ToOrderedDictionary());
        AssertMonoBehaviourResultsEqual(legacyPackedTreeResult, packedTreeResult);
    }

    [Theory]
    [InlineData("6000.5/fixture/StandaloneWindows64/lz4/fixture")]
    [InlineData("7000.0.0a22/fixture/StandaloneWindows64/lz4/fixture")]
    public void ReadTypeTyped_MatchesReadType_OnRealUnityFixtureObjects(string fixtureRelativePath)
    {
        using var manager = new AssetsManager { LazyLoading = true, ReportInputFailures = true };
        manager.LoadFiles(UnityFixtureCorpus.File(fixtureRelativePath));

        int checkedObjects = 0;
        foreach (var handle in manager.ProjectIndex.GetHandles())
        {
            var obj = manager.ResolveHandle(handle);
            if (obj?.serializedType?.m_Type == null)
            {
                continue;
            }

            var legacy = obj.ToType();
            var typed = obj.ToTypeTyped();
            Assert.NotNull(legacy);
            Assert.NotNull(typed);
            AssertOrderedDictionariesEqual(legacy!, typed!.ToOrderedDictionary(), $"{obj.type}#{obj.m_PathID}");
            checkedObjects++;
        }

        Assert.True(checkedObjects >= 15, $"Expected at least 15 TypeTree objects in {fixtureRelativePath}, checked {checkedObjects}.");
    }

    [Fact]
    public void TypeTreeValue_UnionConstructionAndExhaustiveSwitch_AllocatesZeroBytesForPrimitives()
    {
        Assert.False(TypeTreeValue.Null.HasValue);
        Assert.Equal(TypeTreeValueKind.Null, TypeTreeValue.Null.Kind);
        Assert.Null(((IUnion)TypeTreeValue.Null).Value);
        Assert.Equal("null", TypeTreeValue.Null.ToString());

        var intVal = new TypeTreeValue(42);
        Assert.True(intVal.HasValue);
        Assert.Equal(TypeTreeValueKind.Int32, intVal.Kind);
        Assert.Equal(42, ((IUnion)intVal).Value);
        Assert.Equal(intVal, new TypeTreeValue(42));
        Assert.NotEqual(intVal, new TypeTreeValue(43));
        Assert.Equal(intVal.GetHashCode(), new TypeTreeValue(42).GetHashCode());

        var rawVal = TypeTreeValue.FromRawObject(12.5m);
        Assert.Equal(TypeTreeValueKind.RawObject, rawVal.Kind);
        Assert.True(rawVal.TryGetRawObject(out var rawObj) && rawObj is decimal dec && dec == 12.5m);
        Assert.Equal(12.5m, rawVal.ToBoxedObject());

        long sink = 0;
        for (int i = 0; i < 2000; i++)
        {
            sink += ExercisePrimitiveUnionRoundTrip(i);
        }

        long allocatedBefore = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 10_000; i++)
        {
            sink += ExercisePrimitiveUnionRoundTrip(i);
        }
        long allocatedAfter = GC.GetAllocatedBytesForCurrentThread();

        Assert.NotEqual(long.MinValue, sink);
        Assert.Equal(0L, allocatedAfter - allocatedBefore);
    }

    [Fact]
    public void ReadTypeTyped_SignificantlyCutsHeapAllocationsVsReadType_OnPrimitiveHeavyObject()
    {
        var (tree, payload) = BuildPrimitiveHeavyObject(elementCount: 512);
        using var reader = CreateReader(payload);

        for (int i = 0; i < 10; i++)
        {
            _ = TypeTreeHelper.ReadType(tree, reader);
            _ = TypeTreeHelper.ReadTypeTyped(tree, reader);
        }

        long legacyBefore = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 5; i++)
        {
            var dict = TypeTreeHelper.ReadType(tree, reader);
            Assert.Equal(4, dict.Count);
        }
        long legacyAllocated = GC.GetAllocatedBytesForCurrentThread() - legacyBefore;

        long typedBefore = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 5; i++)
        {
            var typedObj = TypeTreeHelper.ReadTypeTyped(tree, reader);
            Assert.Equal(4, typedObj.Count);
        }
        long typedAllocated = GC.GetAllocatedBytesForCurrentThread() - typedBefore;

        Assert.True(
            typedAllocated < legacyAllocated,
            $"Expected ReadTypeTyped ({typedAllocated:N0} B) to allocate less than ReadType ({legacyAllocated:N0} B).");
        Assert.True(
            typedAllocated * 100 < legacyAllocated * 75,
            $"Expected ReadTypeTyped ({typedAllocated:N0} B) to cut heap allocations by >25% vs ReadType ({legacyAllocated:N0} B).");
    }

    [Fact]
    public void MonoBehaviourTreeBuilder_BuildTyped_ProducesIdenticalNodesToOrderedDictionary()
    {
        var (tree, payload) = BuildComprehensiveSyntheticObject();
        using var reader = CreateReader(payload);
        var legacyFields = TypeTreeHelper.ReadType(tree, reader);
        var typedFields = TypeTreeHelper.ReadTypeTyped(tree, reader);

        Func<int, long, AssetReferenceItem?> resolver = (fileId, pathId) =>
            fileId == 1 && pathId == 777
                ? new AssetReferenceItem
                {
                    AssetUniqueId = "sharedassets0.assets#777",
                    Name = "HeroMat",
                    AssetType = ClassIDType.Material,
                    TypeName = "Material",
                    PathId = 777,
                    SerializedFileName = "sharedassets0.assets"
                }
                : null;

        var legacyResult = MonoBehaviourTreeBuilder.Build(legacyFields, resolver, scriptTitle: "Synthetic.Data");
        var typedResult = MonoBehaviourTreeBuilder.Build(typedFields, resolver, scriptTitle: "Synthetic.Data");
        AssertMonoBehaviourResultsEqual(legacyResult, typedResult);

        var cappedOptions = new MonoBehaviourTreeBuildOptions
        {
            MaxDepth = 2,
            MaxArrayElements = 2,
            MaxTotalNodes = 20,
            MaxStringPreviewLength = 8
        };
        var legacyCapped = MonoBehaviourTreeBuilder.Build(legacyFields, resolver, "Synthetic.Capped", cappedOptions);
        var typedCapped = MonoBehaviourTreeBuilder.Build(typedFields, resolver, "Synthetic.Capped", cappedOptions);
        AssertMonoBehaviourResultsEqual(legacyCapped, typedCapped);

        using var manager = new AssetsManager { LazyLoading = true };
        manager.LoadFiles(UnityFixtureCorpus.File("6000.5/fixture/StandaloneWindows64/lz4/fixture"));
        int comparedRealObjects = 0;
        foreach (var handle in manager.ProjectIndex.GetHandles())
        {
            var obj = manager.ResolveHandle(handle);
            if (obj?.serializedType?.m_Type == null)
            {
                continue;
            }

            var legacyObjTree = MonoBehaviourTreeBuilder.Build(obj.ToType(), scriptTitle: obj.type.ToString());
            var typedObjTree = MonoBehaviourTreeBuilder.Build(obj.ToTypeTyped(), scriptTitle: obj.type.ToString());
            AssertMonoBehaviourResultsEqual(legacyObjTree, typedObjTree);
            comparedRealObjects++;
        }

        Assert.True(comparedRealObjects >= 15);
    }

    [Fact]
    public void StructuredInspectorService_TypedPath_MatchesOrderedDictionaryAndRealFixtureObjects()
    {
        var (tree, payload) = BuildComprehensiveSyntheticObject();
        using var reader = CreateReader(payload);
        var legacyFields = TypeTreeHelper.ReadType(tree, reader);
        var typedFields = TypeTreeHelper.ReadTypeTyped(tree, reader);

        var metadata = new StructuredInspectorMetadata
        {
            ObjectName = "ParityAsset",
            ClassName = "MonoBehaviour",
            ClassType = ClassIDType.MonoBehaviour,
            SerializedFileName = "sharedassets0.assets",
            PathId = 500,
            ByteSize = payload.Length
        };

        var legacyDoc = StructuredInspectorService.BuildFromFields(legacyFields, metadata);
        var typedDoc = StructuredInspectorService.BuildFromFields(typedFields, metadata);

        Assert.Equal(legacyDoc.TotalFieldCount, typedDoc.TotalFieldCount);
        Assert.Equal(legacyDoc.TotalPPtrCount, typedDoc.TotalPPtrCount);
        Assert.Equal(legacyDoc.WasTruncated, typedDoc.WasTruncated);
        AssertInspectorNodesEqual(legacyDoc.Roots, typedDoc.Roots);
        Assert.Equal(StructuredInspectorService.ExportJson(legacyDoc), StructuredInspectorService.ExportJson(typedDoc));
        Assert.Equal(StructuredInspectorService.ExportFlatCsv(legacyDoc), StructuredInspectorService.ExportFlatCsv(typedDoc));

        using var manager = new AssetsManager { ReportInputFailures = true };
        manager.LoadFiles(UnityFixtureCorpus.File("6000.5/fixture/StandaloneWindows64/lz4/fixture"));
        var sf = Assert.Single(manager.assetsFileList);

        var rootGo = sf.Objects.OfType<GameObject>().First(g => string.Equals(g.m_Name, "FixtureRoot", StringComparison.Ordinal));
        var goDoc = StructuredInspectorService.Build(rootGo, loadedFiles: new[] { sf });
        Assert.True(goDoc.IsMultiComponent);
        Assert.True(goDoc.TotalComponentCount > 0);
        Assert.True(goDoc.EditableFieldCount > 0);
        Assert.False(string.IsNullOrWhiteSpace(StructuredInspectorService.ExportJson(goDoc)));
        Assert.False(string.IsNullOrWhiteSpace(StructuredInspectorService.ExportFlatCsv(goDoc)));
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long ExercisePrimitiveUnionRoundTrip(int i)
    {
        TypeTreeValue vBool = (i & 1) == 0;
        TypeTreeValue vS8 = unchecked((sbyte)i);
        TypeTreeValue vU8 = unchecked((byte)i);
        TypeTreeValue vChar = (char)('A' + (i % 26));
        TypeTreeValue vI16 = unchecked((short)-i);
        TypeTreeValue vU16 = unchecked((ushort)i);
        TypeTreeValue vI32 = i;
        TypeTreeValue vU32 = (uint)i;
        TypeTreeValue vI64 = (long)i * 3L;
        TypeTreeValue vU64 = (ulong)i * 5UL;
        TypeTreeValue vF32 = i * 0.5f;
        TypeTreeValue vF64 = i * 0.25d;

        return DispatchExhaustive(vBool)
            + DispatchExhaustive(vS8)
            + DispatchExhaustive(vU8)
            + DispatchExhaustive(vChar)
            + DispatchExhaustive(vI16)
            + DispatchExhaustive(vU16)
            + DispatchExhaustive(vI32)
            + DispatchExhaustive(vU32)
            + DispatchExhaustive(vI64)
            + DispatchExhaustive(vU64)
            + DispatchExhaustive(vF32)
            + DispatchExhaustive(vF64);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long DispatchExhaustive(TypeTreeValue value) => value switch
    {
        bool b => b ? 1L : 0L,
        sbyte s8 => s8,
        byte u8 => u8,
        char c => c,
        short s16 => s16,
        ushort u16 => u16,
        int s32 => s32,
        uint u32 => u32,
        long s64 => s64,
        ulong u64 => unchecked((long)u64),
        float f => (long)f,
        double d => (long)d,
        string s => s.Length,
        byte[] bytes => bytes.Length,
        TypeTreeObject obj => obj.Count,
        List<TypeTreeValue> list => list.Count,
        List<KeyValuePair<TypeTreeValue, TypeTreeValue>> pairs => pairs.Count,
        TypeTreeZeroByteCollection zero => zero.Count,
        IList ilist => ilist.Count,
        null => 0L
    };

    private static (TypeTree Tree, byte[] Payload) BuildComprehensiveSyntheticObject()
    {
        var tree = new TypeTree
        {
            m_Nodes =
            [
                new("SyntheticRoot", "Base", 0, false),
                new("SInt8", "m_S8", 1, false) { m_ByteSize = 1 },
                new("UInt8", "m_U8", 1, false) { m_ByteSize = 1 },
                new("char", "m_Char1", 1, false) { m_ByteSize = 1 },
                new("char", "m_Char2", 1, true) { m_ByteSize = 2 },
                new("short", "m_I16", 1, false) { m_ByteSize = 2 },
                new("UInt16", "m_U16", 1, false) { m_ByteSize = 2 },
                new("int", "m_I32", 1, false) { m_ByteSize = 4 },
                new("UInt32", "m_U32", 1, false) { m_ByteSize = 4 },
                new("long long", "m_I64", 1, false) { m_ByteSize = 8 },
                new("UInt64", "m_U64", 1, false) { m_ByteSize = 8 },
                new("float", "m_F32", 1, false) { m_ByteSize = 4 },
                new("double", "m_F64", 1, false) { m_ByteSize = 8 },
                new("bool", "m_Flag", 1, true) { m_ByteSize = 1 },
                new("string", "m_Text", 1, false) { m_ByteSize = -1 },
                new("Array", "Array", 2, true) { m_ByteSize = -1 },
                new("int", "size", 3, false) { m_ByteSize = 4 },
                new("char", "data", 3, false) { m_ByteSize = 1 },
                new("TypelessData", "m_RawBytes", 1, true) { m_ByteSize = -1 },
                new("int", "size", 2, false) { m_ByteSize = 4 },
                new("UInt8", "data", 2, false) { m_ByteSize = 1 },
                new("Vector3f", "m_Position", 1, false) { m_ByteSize = 12 },
                new("float", "x", 2, false) { m_ByteSize = 4 },
                new("float", "y", 2, false) { m_ByteSize = 4 },
                new("float", "z", 2, false) { m_ByteSize = 4 },
                new("ColorRGBA", "m_Tint", 1, false) { m_ByteSize = 16 },
                new("float", "r", 2, false) { m_ByteSize = 4 },
                new("float", "g", 2, false) { m_ByteSize = 4 },
                new("float", "b", 2, false) { m_ByteSize = 4 },
                new("float", "a", 2, false) { m_ByteSize = 4 },
                new("PPtr<Material>", "m_Material", 1, false) { m_ByteSize = 12 },
                new("int", "m_FileID", 2, false) { m_ByteSize = 4 },
                new("SInt64", "m_PathID", 2, false) { m_ByteSize = 8 },
                new("PPtr<Material>", "m_NullRef", 1, false) { m_ByteSize = 12 },
                new("int", "m_FileID", 2, false) { m_ByteSize = 4 },
                new("SInt64", "m_PathID", 2, false) { m_ByteSize = 8 },
                new("vector", "m_Numbers", 1, false),
                new("Array", "Array", 2, false),
                new("int", "size", 3, false) { m_ByteSize = 4 },
                new("int", "data", 3, false) { m_ByteSize = 4 },
                new("vector", "m_Entries", 1, false),
                new("Array", "Array", 2, false),
                new("int", "size", 3, false) { m_ByteSize = 4 },
                new("Entry", "data", 3, false),
                new("string", "name", 4, false) { m_ByteSize = -1 },
                new("Array", "Array", 5, true) { m_ByteSize = -1 },
                new("int", "size", 6, false) { m_ByteSize = 4 },
                new("char", "data", 6, false) { m_ByteSize = 1 },
                new("int", "weight", 4, false) { m_ByteSize = 4 },
                new("map", "m_FloatMap", 1, false),
                new("Array", "Array", 2, false),
                new("int", "size", 3, false) { m_ByteSize = 4 },
                new("pair", "data", 3, false),
                new("string", "first", 4, false) { m_ByteSize = -1 },
                new("Array", "Array", 5, true) { m_ByteSize = -1 },
                new("int", "size", 6, false) { m_ByteSize = 4 },
                new("char", "data", 6, false) { m_ByteSize = 1 },
                new("float", "second", 4, false) { m_ByteSize = 4 }
            ]
        };

        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);

        bw.Write((sbyte)-42);
        bw.Write((byte)200);
        bw.Write((byte)'Z');
        bw.Write((ushort)'Ω');
        Align4(ms);

        bw.Write((short)-12345);
        bw.Write((ushort)54321);
        bw.Write(-123456789);
        bw.Write(3456789012u);
        bw.Write(-987654321012345L);
        bw.Write(12345678901234567890UL);
        bw.Write(3.25f);
        bw.Write(-1234.56789);
        bw.Write(true);
        Align4(ms);

        WriteAlignedString(bw, ms, "Hello_Union_UTF8_café");

        byte[] rawBytes = [0xDE, 0xAD, 0xBE, 0xEF, 0x42];
        bw.Write(rawBytes.Length);
        bw.Write(rawBytes);
        Align4(ms);

        bw.Write(1.5f);
        bw.Write(-2.25f);
        bw.Write(4.0f);

        bw.Write(0.25f);
        bw.Write(0.5f);
        bw.Write(0.75f);
        bw.Write(1.0f);

        bw.Write(1);
        bw.Write(777L);

        bw.Write(0);
        bw.Write(0L);

        bw.Write(4);
        bw.Write(10);
        bw.Write(20);
        bw.Write(30);
        bw.Write(40);

        bw.Write(2);
        WriteAlignedString(bw, ms, "Alpha");
        bw.Write(7);
        WriteAlignedString(bw, ms, "Beta");
        bw.Write(13);

        bw.Write(2);
        WriteAlignedString(bw, ms, "_Glossiness");
        bw.Write(0.75f);
        WriteAlignedString(bw, ms, "_Metallic");
        bw.Write(0.25f);

        bw.Flush();
        return (tree, ms.ToArray());
    }

    private static (TypeTree Tree, byte[] Payload) BuildPrimitiveHeavyObject(int elementCount)
    {
        var tree = new TypeTree
        {
            m_Nodes =
            [
                new("HeavyRoot", "Base", 0, false),
                new("vector", "m_Ints", 1, false),
                new("Array", "Array", 2, false),
                new("int", "size", 3, false) { m_ByteSize = 4 },
                new("int", "data", 3, false) { m_ByteSize = 4 },
                new("vector", "m_Floats", 1, false),
                new("Array", "Array", 2, false),
                new("int", "size", 3, false) { m_ByteSize = 4 },
                new("float", "data", 3, false) { m_ByteSize = 4 },
                new("vector", "m_Points", 1, false),
                new("Array", "Array", 2, false),
                new("int", "size", 3, false) { m_ByteSize = 4 },
                new("Vector3f", "data", 3, false) { m_ByteSize = 12 },
                new("float", "x", 4, false) { m_ByteSize = 4 },
                new("float", "y", 4, false) { m_ByteSize = 4 },
                new("float", "z", 4, false) { m_ByteSize = 4 },
                new("int", "m_Total", 1, false) { m_ByteSize = 4 }
            ]
        };

        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);

        bw.Write(elementCount * 4);
        for (int i = 0; i < elementCount * 4; i++)
        {
            bw.Write(i * 3 - 1000);
        }

        bw.Write(elementCount * 4);
        for (int i = 0; i < elementCount * 4; i++)
        {
            bw.Write(i * 0.125f);
        }

        bw.Write(elementCount);
        for (int i = 0; i < elementCount; i++)
        {
            bw.Write(i * 1.0f);
            bw.Write(i * 2.0f);
            bw.Write(i * 3.0f);
        }

        bw.Write(elementCount);
        bw.Flush();
        return (tree, ms.ToArray());
    }

    private static void WriteAlignedString(BinaryWriter bw, MemoryStream ms, string text)
    {
        var utf8 = Encoding.UTF8.GetBytes(text);
        bw.Write(utf8.Length);
        bw.Write(utf8);
        Align4(ms);
    }

    private static void Align4(MemoryStream ms)
    {
        long rem = ms.Position & 3L;
        if (rem != 0)
        {
            for (long i = 0; i < 4L - rem; i++)
            {
                ms.WriteByte(0);
            }
        }
    }

    private static ObjectReader CreateReader(byte[] payload)
    {
        var file = (SerializedFile)RuntimeHelpers.GetUninitializedObject(typeof(SerializedFile));
        file.header = new SerializedFileHeader { m_Version = SerializedFileFormatVersion.LargeFilesSupport };
        file.m_TargetPlatform = BuildTarget.StandaloneWindows64;
        var bytes = new EndianBinaryReader(new MemoryStream(payload, writable: false), EndianType.LittleEndian);
        return new ObjectReader(bytes, file, new ObjectInfo { byteSize = (uint)payload.Length });
    }

    private static void AssertOrderedDictionariesEqual(OrderedDictionary expected, OrderedDictionary actual, string path)
    {
        Assert.Equal(expected.Count, actual.Count);
        var expEnum = expected.GetEnumerator();
        var actEnum = actual.GetEnumerator();
        int idx = 0;
        while (expEnum.MoveNext())
        {
            Assert.True(actEnum.MoveNext(), $"Missing entry {idx} at {path}");
            Assert.Equal(expEnum.Key, actEnum.Key);
            AssertValuesEqual(expEnum.Value, actEnum.Value, $"{path}.{expEnum.Key}");
            idx++;
        }
        Assert.False(actEnum.MoveNext(), $"Unexpected trailing entry at {path}");
    }

    private static void AssertValuesEqual(object? expected, object? actual, string path)
    {
        if (expected == null || actual == null)
        {
            Assert.Equal(expected, actual);
            return;
        }

        Assert.Equal(expected.GetType(), actual.GetType());

        switch (expected)
        {
            case OrderedDictionary expDict:
                AssertOrderedDictionariesEqual(expDict, (OrderedDictionary)actual, path);
                break;
            case byte[] expBytes:
                Assert.Equal(expBytes, (byte[])actual);
                break;
            case KeyValuePair<object, object> expPair:
                var actPair = (KeyValuePair<object, object>)actual;
                AssertValuesEqual(expPair.Key, actPair.Key, $"{path}.Key");
                AssertValuesEqual(expPair.Value, actPair.Value, $"{path}.Value");
                break;
            case TypeTreeZeroByteCollection expZero:
                var actZero = (TypeTreeZeroByteCollection)actual;
                Assert.Equal(expZero.Count, actZero.Count);
                AssertValuesEqual(expZero.Element, actZero.Element, $"{path}[0]");
                break;
            case IList expList:
                var actList = (IList)actual;
                Assert.Equal(expList.Count, actList.Count);
                for (int i = 0; i < expList.Count; i++)
                {
                    AssertValuesEqual(expList[i], actList[i], $"{path}[{i}]");
                }
                break;
            case float expFloat:
                Assert.Equal(BitConverter.SingleToInt32Bits(expFloat), BitConverter.SingleToInt32Bits((float)actual));
                break;
            case double expDouble:
                Assert.Equal(BitConverter.DoubleToInt64Bits(expDouble), BitConverter.DoubleToInt64Bits((double)actual));
                break;
            default:
                Assert.Equal(expected, actual);
                break;
        }
    }

    private static void AssertMonoBehaviourResultsEqual(MonoBehaviourTreeBuildResult expected, MonoBehaviourTreeBuildResult actual)
    {
        Assert.Equal(expected.TotalNodeCount, actual.TotalNodeCount);
        Assert.Equal(expected.PPtrCount, actual.PPtrCount);
        Assert.Equal(expected.WasTruncated, actual.WasTruncated);
        Assert.Equal(expected.ScriptTitle, actual.ScriptTitle);
        Assert.Equal(expected.SummaryText, actual.SummaryText);
        AssertPropertyNodesEqual(expected.Roots, actual.Roots);
    }

    private static void AssertPropertyNodesEqual(IReadOnlyList<AssetPropertyNode> expected, IReadOnlyList<AssetPropertyNode> actual)
    {
        Assert.Equal(expected.Count, actual.Count);
        for (int i = 0; i < expected.Count; i++)
        {
            var e = expected[i];
            var a = actual[i];
            Assert.Equal(e.Name, a.Name);
            Assert.Equal(e.ValueText, a.ValueText);
            Assert.Equal(e.TypeHint, a.TypeHint);
            Assert.Equal(e.Path, a.Path);
            Assert.Equal(e.IsPPtr, a.IsPPtr);
            Assert.Equal(e.IsNavigablePPtr, a.IsNavigablePPtr);
            Assert.Equal(e.PPtrDisplayLabel, a.PPtrDisplayLabel);
            Assert.Equal(e.IsExpanded, a.IsExpanded);
            AssertPropertyNodesEqual(e.Children, a.Children);
        }
    }

    private static void AssertInspectorNodesEqual(IReadOnlyList<StructuredInspectorNode> expected, IReadOnlyList<StructuredInspectorNode> actual)
    {
        Assert.Equal(expected.Count, actual.Count);
        for (int i = 0; i < expected.Count; i++)
        {
            var e = expected[i];
            var a = actual[i];
            Assert.Equal(e.DisplayName, a.DisplayName);
            Assert.Equal(e.CanonicalFieldPath, a.CanonicalFieldPath);
            Assert.Equal(e.TypeName, a.TypeName);
            Assert.Equal(e.ValueText, a.ValueText);
            Assert.Equal(e.IsComponentHeader, a.IsComponentHeader);
            Assert.Equal(e.IsTruncationNotice, a.IsTruncationNotice);
            Assert.Equal(e.IsArrayContainer, a.IsArrayContainer);
            Assert.Equal(e.IsPPtr, a.IsPPtr);
            Assert.Equal(e.PPtrFileId, a.PPtrFileId);
            Assert.Equal(e.PPtrPathId, a.PPtrPathId);
            Assert.Equal(e.PPtrTargetLabel, a.PPtrTargetLabel);
            Assert.Equal(e.IsPPtrNull, a.IsPPtrNull);
            Assert.Equal(e.IsPPtrUnresolved, a.IsPPtrUnresolved);
            AssertInspectorNodesEqual(e.Children, a.Children);
        }
    }
}

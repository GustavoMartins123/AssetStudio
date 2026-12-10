using System;
using System.Buffers.Binary;
using System.Collections;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading;
using AssetStudio.Avalonia;
using AssetStudio.Avalonia.Services;
using AssetStudio.BatchExport;
using AssetStudio.Modding;
using Xunit;

namespace AssetStudio.Tests;

public sealed class TypeTreeZeroByteCollectionTests
{
    private const int LegacyLimit = 1024;
    private const int CompactCount = LegacyLimit + 1;
    private const int FollowingValue = 73;

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(LegacyLimit)]
    [InlineData(CompactCount)]
    public void EmptyStructVector_PreservesCountAndFollowingField(int count)
    {
        var tree = BuildVector(new TypeTreeNode("EmptyStruct", "data", 3, false) { m_ByteSize = 0 });
        using var reader = CreateReader(CountAndFollowingField(count));

        var data = TypeTreeHelper.ReadType(tree, reader);
        var items = Assert.IsAssignableFrom<IList>(data["m_Items"]);
        Assert.Equal(count, items.Count);
        Assert.Equal(FollowingValue, data["m_Following"]);
        Assert.Equal(8, reader.Position);

        if (count == CompactCount)
        {
            var compact = Assert.IsType<TypeTreeZeroByteCollection>(items);
            Assert.Empty(Assert.IsType<OrderedDictionary>(compact.Element));
            Assert.Same(compact.Element, compact[0]);
            Assert.Same(compact.Element, compact[^1]);
        }
        else
        {
            var list = Assert.IsType<List<object>>(items);
            Assert.All(list, item => Assert.Empty(Assert.IsType<OrderedDictionary>(item)));
        }

        AssertSkipPreservesFollowingField(tree, reader, index: 1, start: 0, followingStart: 4);
    }

    [Fact]
    public void EmptyStructWithAlignedChild_ConsumesInitialPaddingAndPreservesChild()
    {
        var tree = BuildVector(
            new TypeTreeNode("EmptyStruct", "data", 3, false) { m_ByteSize = 0 },
            new TypeTreeNode("EmptyChild", "m_Child", 4, true) { m_ByteSize = 0 });
        tree.m_Nodes.Insert(1, new TypeTreeNode("UInt8", "m_Prefix", 1, false) { m_ByteSize = 1 });
        var payload = new byte[12];
        payload[0] = 17;
        BinaryPrimitives.WriteInt32LittleEndian(payload.AsSpan(1), CompactCount);
        payload.AsSpan(5, 3).Fill(0xCC);
        BinaryPrimitives.WriteInt32LittleEndian(payload.AsSpan(8), FollowingValue);
        using var reader = CreateReader(payload);

        var data = TypeTreeHelper.ReadType(tree, reader);
        Assert.Equal((byte)17, data["m_Prefix"]);
        var items = Assert.IsType<TypeTreeZeroByteCollection>(data["m_Items"]);
        Assert.Equal(CompactCount, items.Count);
        var item = Assert.IsType<OrderedDictionary>(items.Element);
        var child = Assert.IsType<OrderedDictionary>(item["m_Child"]);
        Assert.Empty(child);
        Assert.True(child.IsReadOnly);
        Assert.Equal(FollowingValue, data["m_Following"]);
        Assert.Equal(payload.Length, reader.Position);

        AssertSkipPreservesFollowingField(tree, reader, index: 2, start: 1, followingStart: 8);

        var dump = TypeTreeHelper.ReadTypeString(tree, reader);
        Assert.Contains($"int size = {CompactCount}", dump, StringComparison.Ordinal);
        Assert.Contains($"int m_Following = {FollowingValue}", dump, StringComparison.Ordinal);
        Assert.Equal(payload.Length, reader.Position);
    }

    [Fact]
    public void EmptyStructMap_CompactsPairsAndPreservesFollowingField()
    {
        var tree = BuildEmptyStructMap();
        using var reader = CreateReader(CountAndFollowingField(CompactCount));

        var data = TypeTreeHelper.ReadType(tree, reader);
        var items = Assert.IsType<TypeTreeZeroByteCollection>(data["m_Items"]);
        Assert.Equal(CompactCount, items.Count);
        var pair = Assert.IsType<KeyValuePair<object, object>>(items[^1]);
        Assert.Empty(Assert.IsType<OrderedDictionary>(pair.Key));
        Assert.Empty(Assert.IsType<OrderedDictionary>(pair.Value));
        Assert.Equal(FollowingValue, data["m_Following"]);
        Assert.Equal(8, reader.Position);

        AssertSkipPreservesFollowingField(tree, reader, index: 1, start: 0, followingStart: 4);
    }

    [Theory]
    [InlineData(LegacyLimit)]
    [InlineData(CompactCount)]
    public void EmptyStructMap_JsonExportsEveryKeyValuePairAndFollowingField(int count)
    {
        const int budget = 128 * 1024;
        using var reader = CreateReader(CountAndFollowingField(count));
        var data = TypeTreeHelper.ReadType(BuildEmptyStructMap(), reader);

        using var text = new StringWriter();
        TypeTreeJsonWriter.Write(text, data, maxExpansionBytes: budget);
        using var json = JsonDocument.Parse(text.ToString());
        AssertEmptyMapJson(json.RootElement, count);

        using var stream = new MemoryStream();
        TypeTreeJsonWriter.Write(stream, data, CancellationToken.None, budget);
        stream.Position = 0;
        using var batchJson = JsonDocument.Parse(stream);
        AssertEmptyMapJson(batchJson.RootElement, count);
    }

    [Fact]
    public void EmptyStructVector_RespectsExplicitLimitsIncluding1024()
    {
        Assert.Equal(LegacyLimit, AssetReaderLimits.Default.MaxEmptyStructElements);
        var tree = BuildVector(new TypeTreeNode("EmptyStruct", "data", 3, false) { m_ByteSize = 0 });
        using var reader = CreateReader(CountAndFollowingField(CompactCount));

        foreach (var limits in new[]
        {
            new AssetReaderLimits { MaxEmptyStructElements = LegacyLimit },
            new AssetReaderLimits(maxEmptyStructElements: LegacyLimit),
            AssetReaderLimits.Default.With(maxEmptyStructElements: LegacyLimit),
            new AssetReaderLimits { MaxCollectionElements = LegacyLimit },
        })
        {
            AssertRejectedByLimit(tree, reader, limits);
        }

        var allowed = TypeTreeHelper.ReadType(tree, reader, AssetReaderLimits.Default.With(maxObjectCount: 3));
        Assert.Equal(CompactCount, Assert.IsType<TypeTreeZeroByteCollection>(allowed["m_Items"]).Count);
        Assert.Equal(FollowingValue, allowed["m_Following"]);

        var exactLimits = new AssetReaderLimits(maxCollectionElements: CompactCount, maxEmptyStructElements: CompactCount);
        var atLimit = TypeTreeHelper.ReadType(tree, reader, exactLimits);
        Assert.Equal(CompactCount, Assert.IsType<TypeTreeZeroByteCollection>(atLimit["m_Items"]).Count);
    }

    [Fact]
    public void UnknownWidthElement_RetainsZeroWidthSafetyLimit()
    {
        var tree = BuildVector(new TypeTreeNode("UnknownStruct", "data", 3, false) { m_ByteSize = -1 });
        using var reader = CreateReader(CountAndFollowingField(CompactCount));

        AssertRejectedByLimit(tree, reader, AssetReaderLimits.Default);
    }

    [Fact]
    public void StructWithStringChild_ConsumesEverySerializedValue()
    {
        var tree = BuildVector(
            new TypeTreeNode("StructWithString", "data", 3, false) { m_ByteSize = 0 },
            new TypeTreeNode("string", "m_Text", 4, false) { m_ByteSize = -1 },
            new TypeTreeNode("Array", "Array", 5, true) { m_ByteSize = -1 },
            new TypeTreeNode("int", "size", 6, false) { m_ByteSize = 4 },
            new TypeTreeNode("char", "data", 6, false) { m_ByteSize = 1 });
        var payload = new byte[20];
        BinaryPrimitives.WriteInt32LittleEndian(payload, 2);
        BinaryPrimitives.WriteInt32LittleEndian(payload.AsSpan(8), 3);
        "uno"u8.CopyTo(payload.AsSpan(12));
        BinaryPrimitives.WriteInt32LittleEndian(payload.AsSpan(16), FollowingValue);
        using var reader = CreateReader(payload);

        var data = TypeTreeHelper.ReadType(tree, reader);
        var items = Assert.IsType<List<object>>(data["m_Items"]);
        Assert.Equal(2, items.Count);
        Assert.Equal(string.Empty, Assert.IsType<OrderedDictionary>(items[0])["m_Text"]);
        Assert.Equal("uno", Assert.IsType<OrderedDictionary>(items[1])["m_Text"]);
        Assert.Equal(FollowingValue, data["m_Following"]);
        Assert.Equal(payload.Length, reader.Position);

        AssertSkipPreservesFollowingField(tree, reader, index: 1, start: 0, followingStart: 16);
    }

    [Fact]
    public void JsonExpansion_StopsWhenCancelledDuringCollectionWrite()
    {
        var tree = BuildVector(new TypeTreeNode("EmptyStruct", "data", 3, false) { m_ByteSize = 0 });
        using var reader = CreateReader(CountAndFollowingField(CompactCount));
        var data = TypeTreeHelper.ReadType(tree, reader);

        using var cancellation = new CancellationTokenSource();
        using var output = new CancelAfterFirstEmptyObjectWriter(cancellation);
        Assert.Throws<OperationCanceledException>(() => TypeTreeJsonWriter.Write(output, data, cancellation.Token));
        string partial = output.ToString();
        Assert.Contains("{}", partial, StringComparison.Ordinal);
        Assert.Equal(partial.IndexOf('}'), partial.LastIndexOf('}'));
        Assert.DoesNotContain("\"m_Following\"", partial, StringComparison.Ordinal);
    }

    [Fact]
    public void Preview_CountRemainsVisibleWhenJsonBudgetIsExceeded()
    {
        var tree = BuildVector(new TypeTreeNode("EmptyStruct", "data", 3, false) { m_ByteSize = 0 });
        using var reader = CreateReader(CountAndFollowingField(CompactCount));
        var data = TypeTreeHelper.ReadType(tree, reader);

        var options = new MonoBehaviourTreeBuildOptions { MaxArrayElements = 3 };
        var properties = MonoBehaviourTreeBuilder.Build(data, options: options);
        var items = properties.Roots.Single(node => node.Name == "m_Items");
        Assert.Equal($"[{CompactCount} items]", items.ValueText);
        Assert.Equal(options.MaxArrayElements + 1, items.Children.Count);
        Assert.True(properties.WasTruncated);
        Assert.Equal(FollowingValue.ToString(), properties.Roots.Single(node => node.Name == "m_Following").ValueText);

        var (full, display) = MainWindow.BuildMonoBehaviourPreviewJson(data, string.Empty, 32, CancellationToken.None);
        Assert.Empty(full);
        Assert.Contains("JSON output budget", display, StringComparison.Ordinal);
    }

    private static void AssertRejectedByLimit(TypeTree tree, ObjectReader reader, AssetReaderLimits limits)
    {
        var readError = Assert.Throws<InvalidDataException>(() => TypeTreeHelper.ReadType(tree, reader, limits));
        Assert.Contains($"({LegacyLimit})", readError.Message, StringComparison.Ordinal);
        var dumpError = Assert.Throws<InvalidDataException>(() => TypeTreeHelper.ReadTypeString(tree, reader, limits));
        Assert.Contains($"({LegacyLimit})", dumpError.Message, StringComparison.Ordinal);

        var siblings = TypeTreeHelper.GetNextSiblingTable(tree.m_Nodes);
        reader.Reset();
        int index = 1;
        var skipError = Assert.Throws<InvalidDataException>(() => TypeTreeHelper.SkipNode(tree.m_Nodes, siblings, reader, ref index, limits));
        Assert.Contains($"({LegacyLimit})", skipError.Message, StringComparison.Ordinal);
    }

    private static void AssertSkipPreservesFollowingField(TypeTree tree, ObjectReader reader, int index, int start, int followingStart)
    {
        reader.Position = start;
        TypeTreeHelper.SkipNode(tree.m_Nodes, TypeTreeHelper.GetNextSiblingTable(tree.m_Nodes), reader, ref index);
        Assert.Equal(tree.m_Nodes.Count - 2, index);
        Assert.Equal(followingStart, reader.Position);
        Assert.Equal(FollowingValue, reader.ReadInt32());
    }

    private static TypeTree BuildVector(params TypeTreeNode[] element) => new()
    {
        m_Nodes =
        [
            new("Root", "Base", 0, false),
            new("vector", "m_Items", 1, false),
            new("Array", "Array", 2, false),
            new("int", "size", 3, false) { m_ByteSize = 4 },
            .. element,
            new("int", "m_Following", 1, false) { m_ByteSize = 4 },
        ],
    };

    private static TypeTree BuildEmptyStructMap() => new()
    {
        m_Nodes =
        [
            new("Root", "Base", 0, false),
            new("map", "m_Items", 1, false),
            new("Array", "Array", 2, false),
            new("int", "size", 3, false) { m_ByteSize = 4 },
            new("pair", "data", 3, false) { m_ByteSize = 0 },
            new("EmptyKey", "first", 4, false) { m_ByteSize = 0 },
            new("EmptyValue", "second", 4, false) { m_ByteSize = 0 },
            new("int", "m_Following", 1, false) { m_ByteSize = 4 },
        ],
    };

    private static void AssertEmptyMapJson(JsonElement root, int count)
    {
        var items = root.GetProperty("m_Items");
        Assert.Equal(count, items.GetArrayLength());
        Assert.All(items.EnumerateArray(), pair =>
        {
            Assert.Equal(2, pair.GetPropertyCount());
            Assert.Empty(pair.GetProperty("Key").EnumerateObject());
            Assert.Empty(pair.GetProperty("Value").EnumerateObject());
        });
        Assert.Equal(FollowingValue, root.GetProperty("m_Following").GetInt32());
    }

    private static byte[] CountAndFollowingField(int count)
    {
        var payload = new byte[8];
        BinaryPrimitives.WriteInt32LittleEndian(payload, count);
        BinaryPrimitives.WriteInt32LittleEndian(payload.AsSpan(4), FollowingValue);
        return payload;
    }

    private static ObjectReader CreateReader(byte[] payload)
    {
        var file = (SerializedFile)RuntimeHelpers.GetUninitializedObject(typeof(SerializedFile));
        file.header = new SerializedFileHeader { m_Version = SerializedFileFormatVersion.LargeFilesSupport };
        file.m_TargetPlatform = BuildTarget.StandaloneWindows64;
        var bytes = new EndianBinaryReader(new MemoryStream(payload, writable: false), EndianType.LittleEndian);
        return new ObjectReader(bytes, file, new ObjectInfo { byteSize = (uint)payload.Length });
    }

    private sealed class CancelAfterFirstEmptyObjectWriter(CancellationTokenSource cancellation) : StringWriter
    {
        public override void Write(char value)
        {
            base.Write(value);
            if (value == '}')
                cancellation.Cancel();
        }

        public override void Write(string? value)
        {
            base.Write(value);
            if (value?.Contains('}') == true)
                cancellation.Cancel();
        }
    }
}

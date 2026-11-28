using System;
using System.Buffers.Binary;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using AssetStudio.Scripting.V1;
using Xunit;

namespace AssetStudio.Tests;

public sealed class ScriptingApiTests
{
    private sealed class RejectingAdapter : IAssetFormatAdapter
    {
        public string Id => "synthetic";
        public bool Matches(ReadOnlySpan<byte> header, long length) =>
            length == 300 && header.Length == 256 && header.StartsWith("sample!"u8);

        public IAssetDocument Open(string path, Stream source, CancellationToken cancellationToken)
        {
            Assert.Equal(0L, source.Position);
            Assert.False(source.CanWrite);
            throw new InvalidDataException("Unsupported sample revision.");
        }
    }

    [Fact]
    public void SelectedAdapterReceivesOriginalStreamAndItsFailureReachesTheCaller()
    {
        string path = Path.GetTempFileName();
        try
        {
            var bytes = new byte[300];
            "sample!"u8.CopyTo(bytes);
            File.WriteAllBytes(path, bytes);
            var error = Assert.Throws<InvalidDataException>(() => AssetSource.Open(path, [AssetSource.Unity, new RejectingAdapter()]));
            Assert.Equal("Unsupported sample revision.", error.Message);
            using var unlocked = File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void OpensInspectsAndExportsExactObjectAndTextBytes()
    {
        var bytes = SyntheticSerializedFile.BuildTextAssets([(42, "sample", "Olá\0world")], out var objects);
        string path = Path.GetTempFileName();
        try
        {
            File.WriteAllBytes(path, bytes);
            using var document = AssetSource.Open(path);
            var asset = Assert.Single(document.List());
            Assert.Equal(new AssetId(Path.GetFileName(path), 42), asset.Id);
            Assert.Equal(asset, document.Inspect(asset.Id).Asset);
            Assert.Null(document.Inspect(asset.Id).TypeTreeDump);
            using var raw = new MemoryStream();
            Assert.Equal(asset.ByteSize, document.Export(asset.Id, AssetExportFormat.SerializedBytes, raw));
            int dataOffset = checked((int)BinaryPrimitives.ReadInt64BigEndian(bytes.AsSpan(32)));
            Assert.Equal(bytes.AsSpan(dataOffset + (int)objects[0].Start, objects[0].Size).ToArray(), raw.ToArray());
            using var text = new MemoryStream();
            document.Export(asset.Id, AssetExportFormat.TextAssetContent, text);
            Assert.Equal(Encoding.UTF8.GetBytes("Olá\0world"), text.ToArray());
            Assert.Throws<InvalidDataException>(() => AssetSource.Open(path, [AssetSource.Unity, AssetSource.Unity]));
            Assert.Throws<NotSupportedException>(() => AssetSource.Open(path, []));
            document.Dispose();
            Assert.Throws<ObjectDisposedException>(() => document.Inspect(asset.Id));
        }
        finally { File.Delete(path); }
    }

    [Theory]
    [InlineData("engine")]
    [InlineData("serialization")]
    [InlineData("duplicate")]
    public void RejectsUnverifiedVersionsAndDuplicateIds(string invalid)
    {
        var bytes = SyntheticSerializedFile.BuildTextAssets([(1, "a", "x"), (invalid == "duplicate" ? 1 : 2, "b", "y")], out _);
        if (invalid == "engine") "7000"u8.CopyTo(bytes.AsSpan(48));
        if (invalid == "serialization") BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(8), 24);
        string path = Path.GetTempFileName();
        try
        {
            File.WriteAllBytes(path, bytes);
            if (invalid == "duplicate")
                Assert.Throws<InvalidDataException>(() => AssetSource.Open(path));
            else
                Assert.Throws<NotSupportedException>(() => AssetSource.Open(path));
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void UnitySevenListsInspectsAndExportsEditorBuiltAssets()
    {
        var path = UnityFixtureCorpus.File("7000.0.0a22/fixture/StandaloneWindows64/lz4/fixture");
        using var document = AssetSource.Open(path);
        var assets = document.List().ToArray();
        Assert.Equal(42, assets.Length);
        Assert.All(assets, asset => Assert.Equal("7000.0.0a22", asset.UnityVersion));
        var dumps = assets.Select(asset => document.Inspect(asset.Id)).ToArray();
        Assert.Contains(dumps, item => item.Asset.ClassId == (int)ClassIDType.MonoBehaviour &&
            item.TypeTreeDump!.Contains("int side = 11", StringComparison.Ordinal));

        var texts = assets.Where(asset => asset.ClassId == (int)ClassIDType.TextAsset).ToArray();
        Assert.Equal(2, texts.Length);
        var contents = texts.Select(asset =>
        {
            using var raw = new MemoryStream();
            Assert.Equal(asset.ByteSize, document.Export(asset.Id, AssetExportFormat.SerializedBytes, raw));
            raw.Position = 0;
            using var reader = new BinaryReader(raw);
            string name = reader.ReadAlignedString();
            byte[] expected = reader.ReadBytes(reader.ReadInt32());
            using var text = new MemoryStream();
            Assert.Equal(expected.LongLength, document.Export(asset.Id, AssetExportFormat.TextAssetContent, text));
            Assert.Equal(expected, text.ToArray());
            return (name, expected);
        }).ToDictionary(item => item.name, item => item.expected);
        foreach (var filename in new[] { "notes.txt", "blob.bytes" })
            Assert.Equal(File.ReadAllBytes(UnityFixtureCorpus.File($"6000.5/fixture/Truth/{filename}")),
                contents[Path.GetFileNameWithoutExtension(filename)]);
    }

    [Fact]
    public void ReadsEditorBuiltUnityFsTextAndTypeTree()
    {
        var path = UnityFixtureCorpus.File("6000.5/fixture/StandaloneWindows64/lz4/fixture");
        var expected = File.ReadAllBytes(UnityFixtureCorpus.File("6000.5/fixture/Truth/notes.txt"));
        using var document = AssetSource.Open(path);
        var texts = document.List().Where(a => a.ClassId == (int)ClassIDType.TextAsset);
        Assert.Contains(texts, asset =>
        {
            using var stream = new MemoryStream();
            document.Export(asset.Id, AssetExportFormat.TextAssetContent, stream);
            return stream.ToArray().SequenceEqual(expected) && document.Inspect(asset.Id).TypeTreeDump != null;
        });
    }
}

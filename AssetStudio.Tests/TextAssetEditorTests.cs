using System;
using System.IO;
using System.Linq;
using AssetStudio.Editing;
using AssetStudio.Scripting.V1;
using Xunit;

namespace AssetStudio.Tests;

public sealed class TextAssetEditorTests
{
    [Theory]
    [InlineData(0)]
    [InlineData(3)]
    [InlineData(257)]
    public void ResizesMiddleObjectAndPreservesNeighborsAndSource(int size)
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(directory.FullName, "source.assets");
            var output = Path.Combine(directory.FullName, "edited.assets");
            var original = SyntheticSerializedFile.BuildTextAssets([(9, "first", "one"), (2, "middle", "initial content"), (5, "last", "three")], out _);
            var replacement = Enumerable.Range(0, size).Select(i => (byte)i).ToArray();
            File.WriteAllBytes(path, original);
            TextAssetEditor.WriteEditedCopy(path, 2, replacement, output);
            Assert.Equal(original, File.ReadAllBytes(path));
            using var document = AssetSource.Open(output);
            foreach (var asset in document.List())
            {
                using var payload = new MemoryStream();
                document.Export(asset.Id, AssetExportFormat.TextAssetContent, payload);
                Assert.Equal(asset.Id.PathId switch { 9 => "one"u8.ToArray(), 2 => replacement, 5 => "three"u8.ToArray(), _ => throw new InvalidDataException() }, payload.ToArray());
            }
            Assert.Equal(3, document.List().Count());
            Assert.Throws<IOException>(() => TextAssetEditor.WriteEditedCopy(path, 2, replacement, path));
            Assert.Throws<IOException>(() => TextAssetEditor.WriteEditedCopy(path, 2, replacement, output));
            Assert.Throws<InvalidDataException>(() => TextAssetEditor.WriteEditedCopy(path, 404, replacement, Path.Combine(directory.FullName, "missing.assets")));
            Assert.Equal(2, directory.GetFiles().Length);
        }
        finally { directory.Delete(recursive: true); }
    }
}

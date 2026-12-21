using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Xunit;

namespace AssetStudio.Tests;

public sealed class LazyIndexedNameTests : IDisposable
{
    private readonly DirectoryInfo root = Directory.CreateTempSubdirectory("lazy-indexed-names-");

    public void Dispose() => root.Delete(recursive: true);

    [Fact]
    public void StagingKeepsCompactBytesAndConsumesEachNameExactlyOnce()
    {
        const int count = 50_000;
        Span<char> name = stackalloc char[24];
        name.Fill('x');
        var names = new StagedAssetNames();
        long start = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < count; i++)
        {
            name[0] = (char)('a' + i % 26);
            names.Append(name);
        }
        long allocated = GC.GetAllocatedBytesForCurrentThread() - start;

        // Even including page overhead this must cost less than just the UTF-16 characters.
        Assert.True(allocated < (long)count * name.Length * sizeof(char), $"Staged {allocated} bytes.");
        Assert.Equal(count, names.Count);
        for (int i = 0; i < count; i++)
        {
            var bytes = names.Take();
            Assert.Equal(name.Length, bytes.Length);
            Assert.Equal((byte)('a' + i % 26), bytes[0]);
        }
        Assert.Equal(0, names.Count);
        Assert.Throws<InvalidOperationException>(() => { names.Take(); });
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [InlineData(true, false)]
    public async Task PublishedNamesKeepObjectOrderAndPayloadAcrossPages(bool worker, bool keep)
    {
        const string repeated = "ação/水/\U0001F680";
        var names = new List<string> { repeated, "", " ", "a\0b", "é", "e\u0301", "尾👾" };
        foreach (int length in new[] { 127, 128, 254, 255, 256, 511, 512, 513, 16383, 16384, 65535, 65536, 65537 })
            names.Add(new string('x', length));
        names.Add(new string('界', 40_000) + repeated);
        int firstRegular = names.Count;
        for (int i = 0; i < 1024; i++)
            names.Add($"{i}/{repeated}/{new string('a', 128 + i % 4)}");
        names.AddRange([repeated, "", "fim"]);

        var entries = names.Select((name, i) =>
            (PathId: (1L << 33) - i, ClassId: (int)ClassIDType.TextAsset,
                Data: FormatsAndCliTests.BuildTextAssetBinary(name, $"payload-{i}"), IncludeTextAssetTypeTree: true))
            .ToArray();
        string path = Path.Combine(root.FullName, "names.assets");
        File.WriteAllBytes(path, FormatsAndCliTests.BuildSerializedFileWithObjects("2021.3.16f1", entries));
        using var manager = new AssetsManager { LazyLoading = true, AutoLoadCatalogDependencies = false };
        manager.ShouldKeepFileCallback = _ => keep;
        if (worker)
            await manager.IndexSingleFileInWorkerAsync(path);
        else
            await manager.LoadFilesAsync(path);

        var index = manager.ProjectIndex;
        Assert.Equal(entries.Length, index.Count);
        Assert.Equal(Enumerable.Range(0, entries.Length), index.DrainPendingIndices());
        for (int i = 0; i < entries.Length; i++)
        {
            var handle = index.MaterializeHandle(i);
            Assert.Equal(entries[i].PathId, handle.PathID);
            Assert.Equal(entries[i].Data.LongLength, handle.ByteSize);
            Assert.Equal(keep, handle.SourceFile != null);
            Assert.Equal(names[i].Length == 0 ? $"Unnamed_TextAsset_{entries[i].PathId}" : names[i], handle.Name);
            Assert.True(index.TryGetIndexByUniqueId(handle.UniqueID, out int row));
            Assert.Equal(i, row);
            if (keep && (i <= firstRegular || i >= names.Count - 3))
            {
                var text = Assert.IsType<TextAsset>(manager.ResolveHandle(handle));
                Assert.Equal(names[i], text.m_Name);
                Assert.Equal($"payload-{i}", Encoding.UTF8.GetString(text.m_Script));
            }
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MissingAndMalformedNamesDoNotShiftFollowingRecords(bool worker)
    {
        var malformed = FormatsAndCliTests.BuildTextAssetBinary("A?B", "first");
        malformed[5] = 0xff; // The aligned string reader decodes this byte as U+FFFD.
        string path = Path.Combine(root.FullName, "mixed.assets");
        File.WriteAllBytes(path, FormatsAndCliTests.BuildSerializedFileWithObjects("2021.3.16f1",
            [(11L, (int)ClassIDType.TextAsset, malformed, true),
             (12L, (int)ClassIDType.BuildSettings, new byte[8], false),
             (13L, (int)ClassIDType.TextAsset, FormatsAndCliTests.BuildTextAssetBinary("", "empty"), true),
             (14L, (int)ClassIDType.TextAsset, FormatsAndCliTests.BuildTextAssetBinary("末", "last"), true)]));
        using var manager = new AssetsManager { LazyLoading = true, AutoLoadCatalogDependencies = false };
        if (worker)
            await manager.IndexSingleFileInWorkerAsync(path);
        else
            await manager.LoadFilesAsync(path);

        Assert.Equal(new[] { "A\uFFFDB", "Unnamed_BuildSettings_12", "Unnamed_TextAsset_13", "末" },
            manager.ProjectIndex.GetHandles().Select(h => h.Name));
    }
}

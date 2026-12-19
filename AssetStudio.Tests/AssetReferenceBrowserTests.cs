using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.ViewModels;
using Microsoft.Data.Sqlite;
using Xunit;

namespace AssetStudio.Tests;

public sealed class AssetReferenceBrowserTests
{
    [Fact]
    public void IndexedGraph_PagesAllDistinctNeighborsAndSearchesBeyondFirstPage()
    {
        using var root = new ReferenceTestFolder();
        string folder = Directory.CreateDirectory(Path.Combine(root.Path, "Game")).FullName;
        var source = Path.Combine(folder, "shared.assets");
        File.WriteAllBytes(source, new byte[64]);
        using var cache = new SQLiteProjectIndexCache(Path.Combine(root.Path, "Cache"));
        var scan = ProjectScanner.ScanFolder(folder);
        var signature = cache.GetFolderSignature(scan);
        const string uid = "shared.assets#0";
        var handles = Enumerable.Range(0, 3001).Select(i => new AssetHandle
        {
            UniqueID = i == 0 ? uid : $"shared.assets#{i:D4}",
            SerializedFileName = "shared.assets",
            OriginalPath = source,
            PathID = i + 1,
            Type = i == 0 ? ClassIDType.Texture2D : ClassIDType.Material,
            Name = i == 3000 ? "Café_100%" : $"Material_{i:D4}",
            ByteSize = 32
        }).ToList();

        Assert.True(cache.SaveIndexCache(folder, signature, scan, "2022.3.10f1", handles, preserveSemanticRelations: false));
        using (var conn = cache.CreateConnection(folder))
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = """
                INSERT INTO AssetEdges (ProjectId,SourceAssetUniqueID,EdgeKind,TargetAssetUniqueID,TargetPathID,IsResolved)
                    SELECT ProjectId,UniqueID,'PPtr',$id,1,1 FROM Assets WHERE UniqueID<>$id;
                INSERT INTO AssetEdges (ProjectId,SourceAssetUniqueID,EdgeKind,TargetAssetUniqueID,TargetPathID,IsResolved)
                    SELECT ProjectId,$id,'Owner',UniqueID,PathID,1 FROM Assets WHERE PathID<=705;
                INSERT INTO MaterialTextures (ProjectId,MaterialAssetUniqueID,SlotName,SlotIndex,TextureAssetUniqueID,TexturePathID,IsResolved)
                    SELECT ProjectId,UniqueID,'_Secondary',1,$id,1,1 FROM Assets WHERE PathID=3001;
                """;
            cmd.Parameters.AddWithValue("$id", uid);
            cmd.ExecuteNonQuery();
        }

        using var browser = cache.OpenReferenceBrowser(folder, signature, uid);
        var first = browser.ReadPages();
        Assert.Equal(3000, first.Incoming.TotalCount);
        Assert.Equal(704, first.Outgoing.TotalCount);
        Assert.Equal(3704, first.TypeCounts[ClassIDType.Material]);
        var visited = new HashSet<string>(StringComparer.Ordinal);
        var current = first.Incoming;
        while (true)
        {
            Assert.InRange(current.Items.Count, 1, AssetReferenceBrowser.PageSize);
            foreach (var row in current.Items)
            {
                Assert.True(visited.Add(row.AssetUniqueId));
                Assert.Equal(AssetReferenceDirection.ReferencedBy, row.Direction);
            }
            if (!current.HasNext) break;
            current = browser.ReadPages(current.Offset + AssetReferenceBrowser.PageSize).Incoming;
        }

        Assert.Equal(3000, visited.Count);
        Assert.Equal(first.Incoming.Items.Select(x => x.AssetUniqueId),
            browser.ReadPages().Incoming.Items.Select(x => x.AssetUniqueId));
        Assert.Equal(4, browser.ReadPages(outgoingOffset: 700).Outgoing.Items.Count);
        var result = browser.ReadPages(filter: "CAFÉ_100%", matchesType: t => t == ClassIDType.Material);
        Assert.Equal(3000, result.Incoming.TotalCount);
        Assert.Equal(1, result.Incoming.MatchCount);
        var hit = Assert.Single(result.Incoming.Items);
        Assert.Contains("PPtr", hit.Relation);
        Assert.Contains("_Secondary", hit.Relation);
        Assert.Equal(hit.AssetUniqueId, Assert.Single(browser.ReadPages(filter: "_Secondary").Incoming.Items).AssetUniqueId);
        Assert.Empty(browser.ReadPages(matchesType: t => t == ClassIDType.Mesh).Incoming.Items);
        using var reverse = cache.OpenReferenceBrowser(folder, signature, hit.AssetUniqueId);
        Assert.Equal(uid, Assert.Single(reverse.ReadPages().Outgoing.Items).AssetUniqueId);
        Assert.Throws<InvalidOperationException>(() => cache.OpenReferenceBrowser(folder, "invalid-signature", uid));
        Assert.Throws<OperationCanceledException>(() => browser.ReadPages(token: new CancellationToken(true)));
    }

    [Fact]
    public async Task ReferencesTab_ChangesDirectionsIndependentlyAndReleasesPreviousSelection()
    {
        using var vm = new PreviewSessionViewModel();
        vm.BeginReferencesRequest(out var request);
        using var browser = AssetReferenceBrowser.FromLoadedAssets(emit =>
        {
            for (int i = 0; i < 1251; i++)
            {
                foreach (var direction in new[] { AssetReferenceDirection.ReferencedBy, AssetReferenceDirection.References })
                {
                    emit(new AssetReferenceItem
                    {
                        AssetUniqueId = $"a#{i:D4}", PathId = i + 1, Direction = direction,
                        Name = $"Object {i}", AssetType = ClassIDType.GameObject, Relation = "Object"
                    });
                }
            }
        });

        Assert.True(vm.CompleteReferenceBrowserRequest(request, browser, browser.ReadPages(), "", ReferencesTypeFilter.All));
        Assert.Equal(1251, vm.TotalReferencedByCount);
        Assert.Equal(1251, vm.TotalReferencesCount);
        Assert.Equal("Objects (2502)", vm.RefFilterObjectsLabel);
        Assert.True(vm.CanNextIncoming);
        Assert.False(vm.CanPreviousOutgoing);
        await vm.MoveReferencePageAsync(AssetReferenceDirection.ReferencedBy, true);
        Assert.Equal("a#0100", vm.FilteredReferencedByItems[0].AssetUniqueId);
        Assert.Equal("a#0000", vm.FilteredReferencesItems[0].AssetUniqueId);
        await vm.MoveReferencePageAsync(AssetReferenceDirection.References, true);
        await vm.MoveReferencePageAsync(AssetReferenceDirection.ReferencedBy, false);
        Assert.Equal("a#0000", vm.FilteredReferencedByItems[0].AssetUniqueId);
        Assert.Equal("a#0100", vm.FilteredReferencesItems[0].AssetUniqueId);
        Assert.Equal(AssetReferenceBrowser.PageSize, vm.FilteredReferencesItems.Count);
        vm.ClearReferences();
        Assert.Equal(0, vm.TotalReferencesCount);
        Assert.Throws<ObjectDisposedException>(() => browser.ReadPages());
        Assert.False(vm.CompleteReferenceBrowserRequest(request, browser, null!, "", ReferencesTypeFilter.All));
    }

    private sealed class ReferenceTestFolder : IDisposable
    {
        public string Path { get; } = Directory.CreateTempSubdirectory("AssetStudioReferences_").FullName;
        public void Dispose()
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(Path, recursive: true);
        }
    }
}

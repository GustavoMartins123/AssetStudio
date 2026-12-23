#nullable enable
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio.Analysis;
using AssetStudio.AnimationPreview;
using AssetStudio.Avalonia;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.Services.Workspace;
using AssetStudio.Avalonia.ViewModels;
using AssetStudio.BatchExport;
using AssetStudio.Indexing;
using AssetStudio.Models;
using AssetStudio.ProjectStorage;
using Microsoft.Data.Sqlite;
using Xunit;
using SortKey = AssetStudio.Models.AssetListQuery.SortKey;

namespace AssetStudio.Tests;

public sealed class SearchFiltersAndSortingOptimizationTests
{
    private sealed class TempDirectory : IDisposable
    {
        public string Root { get; }

        public TempDirectory(string prefix)
        {
            Root = Path.Combine(Path.GetTempPath(), $"assetstudio_{prefix}_{Guid.NewGuid():N}");
            Directory.CreateDirectory(Root);
        }

        public void Dispose()
        {
            try
            {
                SqliteConnection.ClearAllPools();
            }
            catch
            {
            }

            try
            {
                if (Directory.Exists(Root))
                {
                    Directory.Delete(Root, recursive: true);
                }
            }
            catch
            {
            }
        }
    }

    private sealed class ManualSynchronizationContext : SynchronizationContext
    {
        private readonly ConcurrentQueue<(SendOrPostCallback Callback, object? State)> _queue = new();

        public int PendingCount => _queue.Count;

        public override void Post(SendOrPostCallback d, object? state)
        {
            _queue.Enqueue((d, state));
        }

        public override void Send(SendOrPostCallback d, object? state)
        {
            d(state);
        }

        public int Drain()
        {
            var count = 0;
            while (_queue.TryDequeue(out var entry))
            {
                var previous = Current;
                SetSynchronizationContext(this);
                try
                {
                    entry.Callback(entry.State);
                }
                finally
                {
                    SetSynchronizationContext(previous);
                }

                count++;
            }

            return count;
        }
    }

    private sealed class PaletteWorkspaceHostFake : IWorkspaceHost
    {
        private readonly AssetsManager _assetsManager;
        private readonly MainWindowViewModel _viewModel;
        private readonly WorkspaceProductivityStore _store;
        private readonly AppSettings _settings = new();

        public PaletteWorkspaceHostFake(
            AssetsManager assetsManager,
            MainWindowViewModel viewModel,
            WorkspaceProductivityStore store,
            bool isArenaMode)
        {
            _assetsManager = assetsManager;
            _viewModel = viewModel;
            _store = store;
            IsArenaAssetListMode = isArenaMode;
        }

        public bool IsClosingOrClosed => false;
        public MainWindowViewModel ViewModel => _viewModel;
        public AssetsManager AssetsManager => _assetsManager;
        public AppSettings AppSettings => _settings;
        public ProjectLaunchContext? ProjectContext => null;
        public WorkspaceProductivityStore ProductivityStore => _store;
        public bool IsArenaAssetListMode { get; }
        public IReadOnlyList<AssetItem> EagerExportableAssets { get; set; } = Array.Empty<AssetItem>();
        public int[] ExportableArenaIndices { get; set; } = Array.Empty<int>();

        public string? GetCurrentCacheFolderPath() => null;
        public IReadOnlyList<string>? GetLastLoadedPaths() => null;
        public AssetItem? GetSelectedAssetItem() => null;
        public AssetItem? GetBookmarkTargetAssetItem() => null;
        public string GetCurrentSearchBoxText() => string.Empty;
        public IReadOnlyList<ClassIDType> GetSelectedFilterTypes() => Array.Empty<ClassIDType>();
        public void ApplyTypeFilterSelection(IReadOnlySet<ClassIDType> selectedTypes) { }
        public void ApplyLayoutPresetToView(WorkspaceLayoutPreset preset, bool applyTabs) { }
        public void ApplySplitColumnsToView(WorkspaceSplitLayoutUpdate layout) { }
        public void ApplyTabIndicesToView(int? leftTabIndex, int? rightTabIndex) { }
        public void ApplySearchBoxTextToView(string text, bool cancelDebounce) { }
        public void SyncKeyBindingsToView(IReadOnlyList<WorkspaceCommandBindingEntry> bindings) { }
        public void SaveAppSettings() { }
        public void ReportStatus(string message) { }
        public void LogError(string message) { }
        public void PrioritizeUserInteraction() { }
        public Task FilterAssetListAsync(CancellationToken token) => Task.CompletedTask;
        public int[] SnapshotExportableArenaIndices() => ExportableArenaIndices.ToArray();
        public void ApplyFilteredArenaIndices(int[] matchedIndices) { }
        public void ApplyFilteredEagerAssets(List<AssetItem> matchedItems) { }
        public Task NavigateToReferencedAssetAsync(AssetReferenceItem target, bool recordHistory) => Task.CompletedTask;
        public Task NavigateBackHistoryAsync() => Task.CompletedTask;
        public Task NavigateForwardHistoryAsync() => Task.CompletedTask;
        public Task ClearAssetListFiltersForNavigationAsync() => Task.CompletedTask;
        public Task ExportSelectedAssetsAsync() => Task.CompletedTask;
        public bool FocusSearchBox() => false;
        public bool FocusNavigationRegion() => false;
        public bool FocusPreviewRegion() => false;
        public bool FocusTaskCenterRegion() => false;
    }

    private sealed class DeepNumericProbeObject : AssetStudio.Object
    {
        public DeepNumericProbeObject(ObjectReader reader) : base(reader) { }
        public ulong LargeUnsigned { get; set; }
        public long LargeSigned { get; set; }
        public decimal PreciseDecimal { get; set; }
    }

    private static SerializedFile CreateSyntheticSerializedFile(AssetsManager assetsManager, string fileName, string? originalPath = null)
    {
        var file = (SerializedFile)RuntimeHelpers.GetUninitializedObject(typeof(SerializedFile));
        typeof(SerializedFile).GetField("objectCollectionLock", BindingFlags.NonPublic | BindingFlags.Instance)?.SetValue(file, new object());
        file.assetsManager = assetsManager;
        file.fileName = fileName;
        file.originalPath = originalPath ?? Path.Combine(Path.GetTempPath(), fileName);
        file.fullName = file.originalPath;
        file.unityVersion = "2022.3.40f1";
        file.version = new[] { 2022, 3, 40, 1 };
        file.header = new SerializedFileHeader { m_Version = SerializedFileFormatVersion.LargeFilesSupport };
        file.Objects = new List<AssetStudio.Object>();
        file.ObjectsDic = new Dictionary<long, AssetStudio.Object>();
        file.ObjectInfoDic = new Dictionary<long, ObjectInfo>();
        file.m_Objects = new List<ObjectInfo>();
        file.m_Externals = new List<FileIdentifier>();
        return file;
    }

    private static T RegisterSyntheticObject<T>(SerializedFile file, long pathId, ClassIDType classId, string? name = null)
        where T : AssetStudio.Object
    {
        var obj = (T)RuntimeHelpers.GetUninitializedObject(typeof(T));
        obj.assetsFile = file;
        obj.m_PathID = pathId;
        obj.type = classId;
        if (obj is NamedObject named && name != null)
        {
            named.m_Name = name;
        }

        if (obj is GameObject go)
        {
            go.m_Name = name ?? string.Empty;
            go.m_IsActive = true;
            go.m_Components = Array.Empty<PPtr<Component>>();
        }

        if (obj is Renderer renderer)
        {
            renderer.m_Enabled = true;
            renderer.m_Materials = Array.Empty<PPtr<Material>>();
        }

        file.AddObject(obj);
        var info = new ObjectInfo { m_PathID = pathId, classID = (int)classId };
        file.m_Objects.Add(info);
        file.ObjectInfoDic[pathId] = info;
        return obj;
    }

    private static (GameObject Go, Transform Tr) CreateTransformNode(
        SerializedFile file,
        long goPathId,
        long trPathId,
        string name,
        Transform? parent = null,
        bool isActive = true)
    {
        var go = RegisterSyntheticObject<GameObject>(file, goPathId, ClassIDType.GameObject, name);
        go.m_IsActive = isActive;

        var tr = RegisterSyntheticObject<Transform>(file, trPathId, ClassIDType.Transform);
        tr.m_GameObject = new PPtr<GameObject>(0, goPathId, file);
        tr.m_Father = parent != null ? new PPtr<Transform>(0, parent.m_PathID, file) : new PPtr<Transform>(0, 0, file);
        tr.m_Children = Array.Empty<PPtr<Transform>>();
        tr.m_LocalPosition = Vector3.Zero;
        tr.m_LocalRotation = new Quaternion(0, 0, 0, 1);
        tr.m_LocalScale = Vector3.One;

        go.m_Transform = tr;
        go.m_Components = new[] { new PPtr<Component>(0, trPathId, file) };
        if (parent != null)
        {
            var children = parent.m_Children.ToList();
            children.Add(new PPtr<Transform>(0, trPathId, file));
            parent.m_Children = children.ToArray();
        }

        return (go, tr);
    }

    private static int CompareContainerStringsReference(string left, string right)
    {
        var leftEmpty = string.IsNullOrEmpty(left);
        var rightEmpty = string.IsNullOrEmpty(right);
        if (leftEmpty && rightEmpty)
        {
            return 0;
        }

        if (leftEmpty)
        {
            return 1;
        }

        if (rightEmpty)
        {
            return -1;
        }

        return string.Compare(left, right, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void AssetIndexArena_SecondaryIndexesAndMutationVersion_StayConsistentAndIsolated()
    {
        var arena = new AssetIndexArena();
        var v0 = arena.MutationVersion;

        var i0 = arena.AddRecord("a.assets", "/proj/a.assets", 100L, "zebra", ClassIDType.Texture2D, "assets/characters/hero.png", 0, 128);
        var v1 = arena.MutationVersion;
        Assert.True(v1 > v0);

        var i1 = arena.AddRecord("a.assets", "/proj/a.assets", 200L, "Alpha", ClassIDType.Mesh, "assets/characters/armor/plate.mesh", 128, 256);
        var i2 = arena.AddRecord("b.assets", "/proj/b.assets", 100L, "alpha", ClassIDType.Texture2D, "assets/props/crate.png", 0, 64);
        var i3 = arena.AddRecord("b.assets", "/proj/b.assets", 300L, string.Empty, ClassIDType.Material, string.Empty, 64, 32);

        var vBeforeNonMutating = arena.MutationVersion;
        arena.TrimExcess();
        arena.CompleteIndexing();
        Assert.Equal(vBeforeNonMutating, arena.MutationVersion);

        var pid100 = arena.GetIndicesByPathIdSnapshot(100L);
        Assert.Equal(new[] { i0, i2 }, pid100);
        pid100[0] = 9999;
        Assert.Equal(new[] { i0, i2 }, arena.GetIndicesByPathIdSnapshot(100L));
        Assert.Empty(arena.GetIndicesByPathIdSnapshot(999999L));

        var texIndices = arena.GetIndicesForClassSnapshot(ClassIDType.Texture2D);
        Assert.Equal(new[] { i0, i2 }, texIndices);
        texIndices[0] = 9999;
        Assert.Equal(new[] { i0, i2 }, arena.GetIndicesForClassSnapshot(ClassIDType.Texture2D));
        Assert.Empty(arena.GetIndicesForClassSnapshot(ClassIDType.AudioClip));

        var mask = arena.BuildContainerDirMatchMask("CHARACTERS".AsSpan(), out var dirCount);
        Assert.Equal(dirCount + 1, mask.Length);
        Assert.False(mask[0]);
        var matchedDirs = 0;
        var inheritedArmorMatch = false;
        arena.ExecuteReadLocked((mask, i0, i1, i2, i3), static (view, state) =>
        {
            var localMatched = 0;
            for (var d = 1; d < state.mask.Length; d++)
            {
                if (state.mask[d])
                {
                    localMatched++;
                }
            }

            Assert.True(state.mask[view.GetContainerDirId(state.i0)]);
            Assert.False(state.mask[view.GetContainerDirId(state.i2)]);
            Assert.Equal(0, view.GetContainerDirId(state.i3));
            _ = localMatched;
        });
        for (var d = 1; d < mask.Length; d++)
        {
            if (mask[d])
            {
                matchedDirs++;
            }
        }

        inheritedArmorMatch = arena.ExecuteReadLocked((mask, i1), static (view, state) => state.mask[view.GetContainerDirId(state.i1)]);
        Assert.True(matchedDirs >= 2);
        Assert.True(inheritedArmorMatch);

        var nameRanks = arena.GetNameLexRanksSnapshot();
        var nameIds = new int[4];
        arena.ExecuteReadLocked(nameIds, static (view, ids) =>
        {
            for (var i = 0; i < 4; i++)
            {
                ids[i] = view.GetNameId(i);
            }
        });
        Assert.Equal(nameRanks[nameIds[i1]], nameRanks[nameIds[i2]]);
        Assert.True(nameRanks[nameIds[i1]] < nameRanks[nameIds[i0]]);
        Assert.True(nameRanks[nameIds[i0]] < nameRanks[0]);
        nameRanks[nameIds[i1]] = -999;
        var freshNameRanks = arena.GetNameLexRanksSnapshot();
        Assert.Equal(freshNameRanks[nameIds[i1]], freshNameRanks[nameIds[i2]]);

        var (dirRanks, prefixEnds, leafRanks) = arena.GetContainerLexRanksSnapshot();
        Assert.Equal(dirCount + 1, dirRanks.Length);
        Assert.Equal(dirCount + 1, prefixEnds.Length);
        Assert.Equal(-1, leafRanks[0]);
        var originalDirRank = dirRanks[1];
        dirRanks[1] = -999;
        Assert.Equal(originalDirRank, arena.GetContainerLexRanksSnapshot().DirRanks[1]);

        var vBeforeSet = arena.MutationVersion;
        arena.SetName(i0, "beta");
        Assert.True(arena.MutationVersion > vBeforeSet);

        vBeforeSet = arena.MutationVersion;
        arena.SetContainer(i2, "assets/characters/updated.png");
        Assert.True(arena.MutationVersion > vBeforeSet);

        vBeforeSet = arena.MutationVersion;
        arena.SetType(i1, ClassIDType.Texture2D);
        Assert.True(arena.MutationVersion > vBeforeSet);
        Assert.Equal(new[] { i0, i1, i2 }, arena.GetIndicesForClassSnapshot(ClassIDType.Texture2D));
        Assert.Empty(arena.GetIndicesForClassSnapshot(ClassIDType.Mesh));

        vBeforeSet = arena.MutationVersion;
        arena.SetPathId(i2, 500L);
        Assert.True(arena.MutationVersion > vBeforeSet);
        Assert.Equal(new[] { i0 }, arena.GetIndicesByPathIdSnapshot(100L));
        Assert.Equal(new[] { i2 }, arena.GetIndicesByPathIdSnapshot(500L));

        vBeforeSet = arena.MutationVersion;
        arena.SetByteSize(i0, 512L);
        Assert.True(arena.MutationVersion > vBeforeSet);

        vBeforeSet = arena.MutationVersion;
        arena.Clear();
        Assert.True(arena.MutationVersion > vBeforeSet);
        Assert.Empty(arena.GetIndicesByPathIdSnapshot(100L));
        Assert.Empty(arena.GetIndicesForClassSnapshot(ClassIDType.Texture2D));
    }

    [Fact]
    public void UnicodeExactParity_MatchesKelvinLongSCjkCyrillicAccentedAndSurrogates()
    {
        static bool CanMatchAnyAsciiOrdinalIgnoreCase(string ch)
        {
            for (var c = 0; c < 128; c++)
            {
                if (string.Equals(ch, ((char)c).ToString(), StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            return false;
        }

        Assert.True(AssetIndexArena.CanNeedleMatchPureAscii("hero_01".AsSpan()));
        Assert.Equal(CanMatchAnyAsciiOrdinalIgnoreCase("\u212A"), AssetIndexArena.CanNeedleMatchPureAscii("\u212A".AsSpan()));
        Assert.Equal(CanMatchAnyAsciiOrdinalIgnoreCase("\u212A"), AssetIndexArena.CanNeedleMatchPureAscii("a\u212Ab".AsSpan()));
        Assert.Equal(CanMatchAnyAsciiOrdinalIgnoreCase("\u017F"), AssetIndexArena.CanNeedleMatchPureAscii("\u017F".AsSpan()));
        Assert.Equal(CanMatchAnyAsciiOrdinalIgnoreCase("\u017F"), AssetIndexArena.CanNeedleMatchPureAscii("ma\u017Fk".AsSpan()));
        Assert.False(AssetIndexArena.CanNeedleMatchPureAscii("キャラクター".AsSpan()));
        Assert.False(AssetIndexArena.CanNeedleMatchPureAscii("персонаж".AsSpan()));
        Assert.False(AssetIndexArena.CanNeedleMatchPureAscii("café".AsSpan()));
        Assert.False(AssetIndexArena.CanNeedleMatchPureAscii("\U0001F525".AsSpan()));

        var index = new ProjectIndex();
        var arena = index.Arena;
        var entries = new (string Name, string Container)[]
        {
            ("character_hero", "assets/ascii/hero.png"),
            ("keep_key", "assets/ascii/kelvin_path.bin"),
            ("\u212Aeep_\u212Aey", "assets/ascii/k_sign.bin"),
            ("sword_shield", "assets/ascii/long_s.bin"),
            ("\u017Fword_\u017Fhield", "assets/ascii/long_s_path.bin"),
            ("キャラクター_英雄", "assets/ja/キャラ/body.mesh"),
            ("персонаж_герой", "assets/ru/Персонаж/body.mesh"),
            ("café_éclair_résumé", "assets/fr/CAFÉ/menu.tex"),
            ("blade_\U0001F525\u2694\uFE0F", "assets/fx/\U0001F525/slash.prefab"),
            ("plain_rock", "assets/props/rock.obj"),
            ("boundary_item", "assets/fr/café/éclair.png")
        };

        var allIndices = new int[entries.Length];
        for (var i = 0; i < entries.Length; i++)
        {
            allIndices[i] = arena.AddRecord(
                "unicode.assets",
                "/proj/unicode.assets",
                1000 + i,
                entries[i].Name,
                ClassIDType.Texture2D,
                entries[i].Container,
                i * 64L,
                64L);
        }

        var queries = new[]
        {
            "\u212A",
            "k",
            "\u212Aeep",
            "\u017F",
            "\u017Fword",
            "sword",
            "キャラクター",
            "キャラ/body",
            "ПЕРСОНАЖ",
            "персонаж/body",
            "CAFÉ_ÉCLAIR",
            "café/éclair",
            "\U0001F525",
            "\u2694\uFE0F",
            "no_such_token_\u212A"
        };

        foreach (var query in queries)
        {
            var expected = Enumerable.Range(0, entries.Length)
                .Where(i => entries[i].Name.Contains(query, StringComparison.OrdinalIgnoreCase)
                    || entries[i].Container.Contains(query, StringComparison.OrdinalIgnoreCase)
                    || (1000 + i).ToString(CultureInfo.InvariantCulture).Contains(query, StringComparison.OrdinalIgnoreCase))
                .ToArray();

            var actualAlq = AssetListQuery.FilterArena(arena, allIndices.AsSpan(), null, null, query, CancellationToken.None);
            Assert.Equal(expected, actualAlq);

            var globalResult = GlobalProjectQueryService.SearchAssets(
                new GlobalSearchQuery { QueryText = query, UnlimitedResults = true },
                index);
            var actualGlobal = globalResult.Hits
                .Select(h => (int)(h.PathId - 1000))
                .OrderBy(i => i)
                .ToArray();
            Assert.Equal(expected, actualGlobal);
        }

        var sortedIndices = allIndices.ToArray();
        AssetListQuery.SortArenaInPlace(arena, sortedIndices, "Name", descending: false);
        var expectedByName = Enumerable.Range(0, entries.Length)
            .OrderBy(i => entries[i].Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(i => 1000 + i)
            .ToArray();
        Assert.Equal(expectedByName, sortedIndices);

        var sortedByContainer = allIndices.ToArray();
        AssetListQuery.SortArenaInPlace(arena, sortedByContainer, "Container", descending: false);
        var expectedByContainer = Enumerable.Range(0, entries.Length)
            .OrderBy(i => entries[i].Container, Comparer<string>.Create(CompareContainerStringsReference))
            .ThenBy(i => 1000 + i)
            .ToArray();
        Assert.Equal(expectedByContainer, sortedByContainer);
    }

    [Fact]
    public void SortArenaInPlace_AllNineSortKeys_MatchReferenceDeterministicallyAcrossSmallAndParallelSizes()
    {
        var sortCases = new (string Member, SortKey Key)[]
        {
            ("Name", SortKey.Name),
            ("DisplayType", SortKey.DisplayType),
            ("FullSize", SortKey.FullSize),
            ("PathID", SortKey.PathID),
            ("Container", SortKey.Container),
            ("File", SortKey.File),
            ("Origin", SortKey.Origin),
            ("ReferenceCount", SortKey.ReferenceCount),
            ("ExportState", SortKey.ExportState)
        };

        foreach (var (member, key) in sortCases)
        {
            Assert.Equal(key, AssetListQuery.ResolveSortKey(member));
        }

        VerifySortParityForSize(240, sortCases);
        VerifySortParityForSize(20_500, sortCases);
    }

    private static void VerifySortParityForSize(int count, (string Member, SortKey Key)[] sortCases)
    {
        var arena = new AssetIndexArena();
        var items = new AssetItem[count];
        var types = new[]
        {
            ClassIDType.Texture2D,
            ClassIDType.Mesh,
            ClassIDType.Material,
            ClassIDType.GameObject,
            ClassIDType.Transform,
            ClassIDType.MonoBehaviour,
            ClassIDType.PrefabInstance
        };
        var names = new[]
        {
            string.Empty,
            "alpha",
            "Alpha",
            "beta",
            "キャラクター",
            "персонаж",
            "café",
            "zeta"
        };
        var containers = new[]
        {
            string.Empty,
            "assets/a",
            "assets/a/child.png",
            "assets/a.fbx/mesh.asset",
            "assets/A.FBX/other.asset",
            "assets/a-b/file.mat",
            "assets/b/item.prefab",
            "assets/c/"
        };
        var files = new[] { "bundle_c.assets", "bundle_a.assets", "bundle_B.assets", "shared0.assets" };
        var origins = new[] { "/z/bundle_c.assets", "/a/bundle_a.assets", "/m/bundle_B.assets", "/b/shared0.assets" };

        var allIndices = new int[count];
        var refCounts = new int[count];
        var exportStates = new int[count];
        var itemFiles = new string[count];
        var itemOrigins = new string[count];

        for (var i = 0; i < count; i++)
        {
            long pathId = i switch
            {
                0 => long.MinValue,
                1 => long.MaxValue,
                2 => -42L,
                3 => 42L,
                4 => 42L,
                _ => ((i % 2 == 0) ? 1L : -1L) * ((i * 7919L) % 50_000L + 1L)
            };
            var type = types[i % types.Length];
            var name = names[(i * 3) % names.Length];
            var container = containers[(i * 5) % containers.Length];
            var file = files[(i * 7) % files.Length];
            var origin = origins[(i * 11) % origins.Length];
            long size = (i % 9 == 0) ? 0L : ((i * 131L) % 10_000L);

            var idx = arena.AddRecord(file, origin, pathId, name, type, container, i * 16L, size);
            allIndices[i] = idx;
            refCounts[idx] = (i * 17) % 19;
            exportStates[idx] = (i * 5) % 4;
            itemFiles[idx] = file;
            itemOrigins[idx] = origin;
            items[idx] = new AssetItem(new AssetHandle
            {
                SerializedFileName = file,
                OriginalPath = origin,
                PathID = pathId,
                Name = name,
                Type = type,
                Container = container,
                ByteSize = size
            });
        }

        Func<int, int> refProvider = idx => refCounts[idx];
        Func<int, int> exportProvider = idx => exportStates[idx];

        foreach (var (member, key) in sortCases)
        {
            foreach (var descending in new[] { false, true })
            {
                var actual = allIndices.ToArray();
                AssetListQuery.SortArenaInPlace(arena, actual, actual.Length, member, descending, refProvider, exportProvider);

                var expected = allIndices.ToArray();
                if (key == SortKey.ReferenceCount)
                {
                    Array.Sort(expected, (a, b) =>
                    {
                        var cmp = refCounts[a].CompareTo(refCounts[b]);
                        if (cmp != 0)
                        {
                            return descending ? -cmp : cmp;
                        }

                        var pidCmp = items[a].PathID.CompareTo(items[b].PathID);
                        return pidCmp != 0 ? pidCmp : AssetListQuery.Compare(items[a], items[b], SortKey.PathID, descending: false);
                    });
                }
                else if (key == SortKey.ExportState)
                {
                    Array.Sort(expected, (a, b) =>
                    {
                        var cmp = exportStates[a].CompareTo(exportStates[b]);
                        if (cmp != 0)
                        {
                            return descending ? -cmp : cmp;
                        }

                        var pidCmp = items[a].PathID.CompareTo(items[b].PathID);
                        return pidCmp != 0 ? pidCmp : AssetListQuery.Compare(items[a], items[b], SortKey.PathID, descending: false);
                    });
                }
                else
                {
                    Array.Sort(expected, (a, b) => AssetListQuery.Compare(items[a], items[b], key, descending));
                }

                Assert.Equal(expected.Length, actual.Length);
                for (var i = 0; i < expected.Length; i++)
                {
                    if (expected[i] != actual[i])
                    {
                        var eItem = items[expected[i]];
                        var aItem = items[actual[i]];
                        Assert.Fail(
                            $"Sort mismatch for count={count}, key={member}, desc={descending} at pos {i}: " +
                            $"expected idx={expected[i]} (pid={eItem.PathID}, name='{eItem.Name}', type='{eItem.DisplayType}', size={eItem.FullSize}, container='{eItem.Container}', file='{itemFiles[expected[i]]}', origin='{itemOrigins[expected[i]]}', ref={refCounts[expected[i]]}, state={exportStates[expected[i]]}) " +
                            $"vs actual idx={actual[i]} (pid={aItem.PathID}, name='{aItem.Name}', type='{aItem.DisplayType}', size={aItem.FullSize}, container='{aItem.Container}', file='{itemFiles[actual[i]]}', origin='{itemOrigins[actual[i]]}', ref={refCounts[actual[i]]}, state={exportStates[actual[i]]}).");
                    }
                }

                if (count == 240)
                {
                    var batchExisting = actual.Take(200).ToArray();
                    var batchIncoming = actual.Skip(200).Take(1).ToArray();
                    var mergedSingle = AssetListQuery.MergeSortedArenaBatch(
                        arena, batchExisting, batchExisting.Length, batchIncoming, 1, member, descending, refProvider, exportProvider);
                    Assert.Equal(201, mergedSingle.Length);
                    var expectedSingle = expected.Where(x => batchExisting.Contains(x) || batchIncoming.Contains(x)).ToArray();
                    Assert.Equal(expectedSingle, mergedSingle);
                }
            }
        }
    }

    [Fact]
    public async Task IncrementalQueryRefinement_RespectsNarrowingContractAndRejectsTrailingSpaceTransition()
    {
        var texSet = new HashSet<ClassIDType> { ClassIDType.Texture2D };
        var texAndMeshSet = new HashSet<ClassIDType> { ClassIDType.Texture2D, ClassIDType.Mesh };

        Assert.True(AssetListQuery.CanNarrowFilterQuery(null, null, "ch", null, null, "cha"));
        Assert.True(AssetListQuery.CanNarrowFilterQuery(null, null, "hero", null, texSet, "hero_tex"));
        Assert.True(AssetListQuery.CanNarrowFilterQuery(null, texAndMeshSet, "hero", null, texSet, "hero"));
        Assert.False(AssetListQuery.CanNarrowFilterQuery(null, texSet, "hero", null, texAndMeshSet, "hero"));
        Assert.False(AssetListQuery.CanNarrowFilterQuery(null, null, "hero", null, null, string.Empty));
        Assert.False(AssetListQuery.CanNarrowFilterQuery(null, null, "a ", null, null, "a b"));
        Assert.False(AssetListQuery.CanNarrowFilterQuery(null, null, "a\u00A0b", null, null, "ax b"));
        Assert.False(AssetListQuery.CanNarrowFilterQuery(null, null, "a", null, null, "b"));

        var arena = new AssetIndexArena();
        arena.AddRecord("s.assets", "/p/s.assets", 1, "b a", ClassIDType.Texture2D, "assets/misc/one.png", 0, 100);
        arena.AddRecord("s.assets", "/p/s.assets", 2, "a b", ClassIDType.Texture2D, "assets/misc/two.png", 0, 200);
        arena.AddRecord("s.assets", "/p/s.assets", 3, "character_hero", ClassIDType.Mesh, "assets/chars/hero.mesh", 0, 300);
        arena.AddRecord("s.assets", "/p/s.assets", 4, "character_alpha", ClassIDType.Texture2D, "assets/chars/alpha.png", 0, 400);
        arena.AddRecord("s.assets", "/p/s.assets", 5, "prop_crate", ClassIDType.Texture2D, "assets/props/crate.png", 0, 500);
        arena.AddRecord("s.assets", "/p/s.assets", 6, "ax", ClassIDType.Texture2D, "b", 0, 600);

        var literalSpace = AssetListQuery.FilterArena(arena, null, null, "a ", CancellationToken.None);
        Assert.Equal(new[] { 1 }, literalSpace);
        var multiToken = AssetListQuery.FilterArena(arena, null, null, "a b", CancellationToken.None);
        Assert.Equal(new[] { 0, 1, 5 }, multiToken);

        using var vm = new AssetListViewModel();
        vm.SetArenaAssets(arena, applyFilterImmediately: false);
        Assert.True(await vm.SortByColumnAsync("Name", ascending: false));

        Assert.True(await vm.FilterAsync("ch"));
        Assert.Equal(new[] { "character_hero", "character_alpha" }, Enumerable.Range(0, vm.VisibleAssetCount).Select(i => vm.VisibleItems[i].Name).ToArray());

        Assert.True(await vm.FilterAsync("character_h"));
        Assert.Equal(new[] { "character_hero" }, Enumerable.Range(0, vm.VisibleAssetCount).Select(i => vm.VisibleItems[i].Name).ToArray());

        Assert.True(await vm.FilterAsync("a\u00A0b"));
        Assert.Empty(Enumerable.Range(0, vm.VisibleAssetCount).Select(i => vm.VisibleItems[i].Name).ToArray());

        Assert.True(await vm.FilterAsync("ax b"));
        Assert.Equal(new[] { "ax" }, Enumerable.Range(0, vm.VisibleAssetCount).Select(i => vm.VisibleItems[i].Name).ToArray());

        Assert.True(await vm.FilterAsync("a b"));
        Assert.Equal(new[] { "b a", "ax", "a b" }, Enumerable.Range(0, vm.VisibleAssetCount).Select(i => vm.VisibleItems[i].Name).ToArray());

        arena.SetName(4, "character_zebra");
        Assert.True(await vm.FilterAsync("character_"));
        Assert.Equal(new[] { "character_zebra", "character_hero", "character_alpha" }, Enumerable.Range(0, vm.VisibleAssetCount).Select(i => vm.VisibleItems[i].Name).ToArray());
    }

    [Fact]
    public void ReDoSProtection_NonBacktrackingFastAndFailClosedExcludeTimeout()
    {
        const string evilInput = "aaaaaaaaaaaaaaaaaaaaaaaaaac";
        const string nonBacktrackingEvil = "(a+)+b";
        var backtrackingInput = new string('a', 40) + "cb";
        const string backtrackingOnlyEvil = @"^((a+)+\1)+b$";

        var arena = new AssetIndexArena();
        var idx = arena.AddRecord("evil.assets", "/p/evil.assets", 1, evilInput, ClassIDType.Texture2D, "assets/evil.png", 0, 64);
        var sourceIndices = new[] { idx };
        var btArena = new AssetIndexArena();
        var btIdx = btArena.AddRecord("evil.assets", "/p/evil.assets", 1, backtrackingInput, ClassIDType.Texture2D, "assets/evil.png", 0, 64);
        var btIndices = new[] { btIdx };

        var sw = Stopwatch.StartNew();
        var advFast = AssetAdvancedFilterEngine.FilterArena(
            arena,
            sourceIndices,
            new AssetAdvancedFilterSpec { QueryText = nonBacktrackingEvil, UseRegex = true });
        sw.Stop();
        Assert.Empty(advFast);
        Assert.True(sw.ElapsedMilliseconds < 150, $"Expected NonBacktracking fast execution, got {sw.ElapsedMilliseconds} ms.");

        var advExcludeTimeout = AssetAdvancedFilterEngine.FilterArena(
            btArena,
            btIndices,
            new AssetAdvancedFilterSpec { QueryText = $"-{backtrackingOnlyEvil}", UseRegex = true });
        Assert.Empty(advExcludeTimeout);

        var advEagerExcludeTimeout = AssetAdvancedFilterEngine.Filter(
            new AssetAdvancedFilterSpec { QueryText = $"-{backtrackingOnlyEvil}", UseRegex = true },
            new[] { new AssetFilterTarget("evil.assets|1", backtrackingInput, "Texture2D", "evil.assets", "assets/evil.png", 1, 64) });
        Assert.Empty(advEagerExcludeTimeout);

        var index = new ProjectIndex();
        index.Arena.AddRecord("evil.assets", "/p/evil.assets", 1, evilInput, ClassIDType.Texture2D, "assets/evil.png", 0, 64);
        var btIndex = new ProjectIndex();
        btIndex.Arena.AddRecord("evil.assets", "/p/evil.assets", 1, backtrackingInput, ClassIDType.Texture2D, "assets/evil.png", 0, 64);

        sw.Restart();
        var gsFast = GlobalProjectQueryService.SearchAssets(
            new GlobalSearchQuery { QueryText = nonBacktrackingEvil, UseRegex = true, UnlimitedResults = true },
            index);
        sw.Stop();
        Assert.Empty(gsFast.Hits);
        Assert.True(sw.ElapsedMilliseconds < 150, $"Expected GlobalSearch NonBacktracking fast execution, got {sw.ElapsedMilliseconds} ms.");

        var gsExcludeTimeout = GlobalProjectQueryService.SearchAssets(
            new GlobalSearchQuery { QueryText = $"-{backtrackingOnlyEvil}", UseRegex = true, UnlimitedResults = true },
            btIndex);
        Assert.Empty(gsExcludeTimeout.Hits);
        Assert.Contains("timeout", gsExcludeTimeout.Summary, StringComparison.OrdinalIgnoreCase);

        using var am = new AssetsManager();
        am.ProjectIndex.Arena.AddRecord("evil.assets", "/p/evil.assets", 1, evilInput, ClassIDType.Texture2D, "assets/evil.png", 0, 64);

        sw.Restart();
        var efFast = ExportFilterEvaluator.SelectHandles(
            am,
            new ExportFilterSpec
            {
                NamePatterns = new List<ExportStringMatcher>
                {
                    new() { Pattern = nonBacktrackingEvil, MatchKind = ExportMatchKind.Regex }
                }
            },
            dependencyResolver: null,
            defaultExportableTypes: null,
            CancellationToken.None);
        sw.Stop();
        Assert.Empty(efFast);
        Assert.True(sw.ElapsedMilliseconds < 150, $"Expected ExportFilter NonBacktracking fast execution, got {sw.ElapsedMilliseconds} ms.");

        var efTimeout = ExportFilterEvaluator.SelectHandles(
            am,
            new ExportFilterSpec
            {
                NamePatterns = new List<ExportStringMatcher>
                {
                    new() { Pattern = backtrackingOnlyEvil, MatchKind = ExportMatchKind.Regex }
                }
            },
            dependencyResolver: null,
            defaultExportableTypes: null,
            CancellationToken.None);
        Assert.Empty(efTimeout);

        using var btAm = new AssetsManager();
        btAm.ProjectIndex.Arena.AddRecord("evil.assets", "/p/evil.assets", 1, backtrackingInput, ClassIDType.Texture2D, "assets/evil.png", 0, 64);
        var efBtTimeout = ExportFilterEvaluator.SelectHandles(
            btAm,
            new ExportFilterSpec
            {
                NamePatterns = new List<ExportStringMatcher>
                {
                    new() { Pattern = backtrackingOnlyEvil, MatchKind = ExportMatchKind.Regex }
                }
            },
            dependencyResolver: null,
            defaultExportableTypes: null,
            CancellationToken.None);
        Assert.Empty(efBtTimeout);
    }

    [Fact]
    public void AssetAdvancedFilterEngine_FilterArena_MatchesEagerFilterAcrossAllOperatorsAndLargeByteSizes()
    {
        Assert.True(AssetAdvancedFilterEngine.TryParseByteSize("9007199254740993", out var overDoublePrecision));
        Assert.Equal(9_007_199_254_740_993L, overDoublePrecision);
        Assert.True(AssetAdvancedFilterEngine.TryParseByteSize("9223372036854775807", out var maxInt64));
        Assert.Equal(long.MaxValue, maxInt64);
        Assert.False(AssetAdvancedFilterEngine.TryParseByteSize("9223372036854775808", out _));

        var arena = new AssetIndexArena();
        var targets = new List<AssetFilterTarget>();
        var rows = new (string File, long PathId, string Name, ClassIDType Type, string Container, long Size, bool Fav, bool Mod)[]
        {
            ("alpha.bundle", 10, "HeroDiffuse", ClassIDType.Texture2D, "assets/characters/hero.png", 9_007_199_254_740_993L, true, false),
            ("alpha.bundle", 20, "HeroNormal", ClassIDType.Texture2D, "assets/characters/hero_n.png", 9_007_199_254_740_992L, false, true),
            ("beta.bundle", 30, "CrateMesh", ClassIDType.Mesh, "assets/props/crate.fbx", 2048L, true, true),
            ("beta.bundle", 40, "WallMat", ClassIDType.Material, "assets/env/wall.mat", 512L, false, false),
            ("gamma.bundle", 50, "キャラクター", ClassIDType.TextAsset, "assets/ja/data.json", 4096L, false, true),
            ("gamma.bundle", 60, "EnemyHero", ClassIDType.Texture2D, "assets/enemies/hero.png", 1024L, true, false),
            ("delta.bundle", 70, "BackslashHero", ClassIDType.Texture2D, @"assets\textures\hero.png", 512L, false, false)
        };

        var favs = new HashSet<int>();
        var mods = new HashSet<int>();
        var allIndices = new int[rows.Length];
        for (var i = 0; i < rows.Length; i++)
        {
            var r = rows[i];
            var idx = arena.AddRecord(r.File, $"/proj/{r.File}", r.PathId, r.Name, r.Type, r.Container, 0, r.Size);
            allIndices[i] = idx;
            if (r.Fav)
            {
                favs.Add(idx);
            }

            if (r.Mod)
            {
                mods.Add(idx);
            }

            targets.Add(new AssetFilterTarget($"{r.File}|{r.PathId}", r.Name, r.Type.ToString(), r.File, r.Container, r.PathId, r.Size, r.Fav, r.Mod));
        }

        var queries = new (string Query, bool UseRegex)[]
        {
            ("type:Texture2D", false),
            ("file:alpha.bundle", false),
            ("container:assets/characters/", false),
            ("pathid:10", false),
            ("-pathid:10", false),
            ("minsize:9007199254740993", false),
            ("-minsize:9007199254740993", false),
            ("maxsize:2048", false),
            ("fav:true", false),
            ("fav:false", false),
            ("mod:true", false),
            ("mod:false", false),
            ("fav:true mod:true", false),
            ("fav:true fav:false", false),
            ("mod:true mod:false", false),
            ("^Hero(Diffuse|Normal)$", true),
            ("type:Texture2D -Enemy", true),
            ("container:textures/hero", false),
            ("-container:textures/hero", false),
            ("container:ja/ キャラクター", false)
        };

        foreach (var (query, useRegex) in queries)
        {
            var spec = new AssetAdvancedFilterSpec { QueryText = query, UseRegex = useRegex };
            var expected = AssetAdvancedFilterEngine.Filter(spec, targets)
                .Select(t => t.PathId)
                .OrderBy(id => id)
                .ToArray();
            var actual = AssetAdvancedFilterEngine.FilterArena(
                    arena,
                    allIndices.AsSpan(),
                    spec,
                    favoritePredicate: i => favs.Contains(i),
                    modifiedPredicate: i => mods.Contains(i))
                .Select(i => rows[i].PathId)
                .OrderBy(id => id)
                .ToArray();
            Assert.Equal(expected, actual);
        }
    }

    [Fact]
    public async Task GlobalProjectQueryService_SqliteUnicodeRelationsStreamingBomAndStaleRace()
    {
        using var temp = new TempDirectory("search_global_opt");
        var projectDir = Directory.CreateDirectory(Path.Combine(temp.Root, "Project")).FullName;
        var src = Path.Combine(projectDir, "main.assets");
        File.WriteAllBytes(src, new byte[64]);

        var index = new ProjectIndex();
        var handles = new List<AssetHandle>
        {
            new() { UniqueID = "main.assets#1", SerializedFileName = "main.assets", OriginalPath = src, PathID = 1, Name = "キャラクター_マテリアル", Type = ClassIDType.Material, Container = "assets/ja/mat.mat", ByteSize = 128 },
            new() { UniqueID = "main.assets#2", SerializedFileName = "main.assets", OriginalPath = src, PathID = 2, Name = "персонаж_текстура", Type = ClassIDType.Texture2D, Container = "assets/ru/tex.png", ByteSize = 256 },
            new() { UniqueID = "main.assets#3", SerializedFileName = "main.assets", OriginalPath = src, PathID = 3, Name = "HeroObj", Type = ClassIDType.GameObject, Container = "assets/hero/root.prefab", ByteSize = 64 },
            new() { UniqueID = "main.assets#4", SerializedFileName = "main.assets", OriginalPath = src, PathID = 4, Name = "NoteLe", Type = ClassIDType.TextAsset, Container = "assets/text/le.txt", ByteSize = 64 },
            new() { UniqueID = "main.assets#5", SerializedFileName = "main.assets", OriginalPath = src, PathID = 5, Name = "NoteBe", Type = ClassIDType.TextAsset, Container = "assets/text/be.txt", ByteSize = 64 }
        };
        for (var i = 6; i <= 25; i++)
        {
            handles.Add(new AssetHandle
            {
                UniqueID = $"main.assets#{i}",
                SerializedFileName = "main.assets",
                OriginalPath = src,
                PathID = i,
                Name = $"StreamItem_{i:D2}",
                Type = ClassIDType.Mesh,
                Container = "assets/stream/",
                ByteSize = 100
            });
        }

        foreach (var h in handles)
        {
            index.AddHandle(h);
        }

        using (var cache = new SQLiteProjectIndexCache(Path.Combine(temp.Root, "Cache")))
        {
            var scan = ProjectScanner.ScanFolder(projectDir);
            var sig = cache.GetFolderSignature(scan);
            Assert.True(cache.SaveIndexCache(projectDir, sig, scan, "2022.3.40f1", handles, markIndexingCompleted: true));
            using (var conn = cache.CreateConnection(projectDir))
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = """
                    INSERT INTO AssetEdges (ProjectId, SourceAssetUniqueID, EdgeKind, TargetAssetUniqueID, TargetPathID, IsResolved)
                    SELECT Id, 'main.assets#1', 'PPtr', 'main.assets#2', 2, 1 FROM Projects LIMIT 1;
                    INSERT INTO AssetEdges (ProjectId, SourceAssetUniqueID, EdgeKind, TargetAssetUniqueID, TargetPathID, IsResolved)
                    SELECT Id, 'main.assets#3', 'PPtr', 'main.assets#1', 1, 1 FROM Projects LIMIT 1;
                    """;
                cmd.ExecuteNonQuery();
            }

            var usesResult = GlobalProjectQueryService.SearchAssets(
                new GlobalSearchQuery { QueryText = "uses:персонаж_текстура", UnlimitedResults = true },
                index,
                sqliteCache: cache,
                folderPath: projectDir,
                signature: sig);
            Assert.Equal(new[] { "main.assets#1" }, usesResult.Hits.Select(h => h.AssetUniqueId).ToArray());

            var usesMaterialResult = GlobalProjectQueryService.SearchAssets(
                new GlobalSearchQuery { QueryText = "uses:キャラクター_マテリアル", UnlimitedResults = true },
                index,
                sqliteCache: cache,
                folderPath: projectDir,
                signature: sig);
            Assert.Equal(new[] { "main.assets#3" }, usesMaterialResult.Hits.Select(h => h.AssetUniqueId).ToArray());

            var usedByResult = GlobalProjectQueryService.SearchAssets(
                new GlobalSearchQuery { QueryText = "usedby:キャラクター_マテリアル", UnlimitedResults = true },
                index,
                sqliteCache: cache,
                folderPath: projectDir,
                signature: sig);
            Assert.Equal(new[] { "main.assets#2" }, usedByResult.Hits.Select(h => h.AssetUniqueId).ToArray());
        }

        var expectedStreamIds = GlobalProjectQueryService.SearchAssets(
            new GlobalSearchQuery { QueryText = "StreamItem_", UnlimitedResults = true },
            index).Hits.Select(h => h.AssetUniqueId).ToArray();
        Assert.Equal(20, expectedStreamIds.Length);

        var collectedIds = new List<string>();
        var batches = 0;
        var cursor = -1;
        while (true)
        {
            var page = GlobalProjectQueryService.SearchAssetsStreaming(
                new GlobalSearchQuery { QueryText = "StreamItem_", MaxResults = 6 },
                index,
                startAfterArenaIndex: cursor,
                onBatch: _ => batches++,
                batchSize: 2);
            collectedIds.AddRange(page.Hits.Select(h => h.AssetUniqueId));
            if (!page.IsTruncated || page.NextStartAfterArenaIndex < 0)
            {
                break;
            }

            cursor = page.NextStartAfterArenaIndex;
        }

        Assert.True(batches >= 3);
        Assert.Equal(expectedStreamIds, collectedIds);

        var leBytes = Encoding.Unicode.GetPreamble().Concat(Encoding.Unicode.GetBytes("needle_utf16_bom_token")).ToArray();
        var beBytes = Encoding.BigEndianUnicode.GetPreamble().Concat(Encoding.BigEndianUnicode.GetBytes("needle_utf16_bom_token")).ToArray();
        var bomResult = GlobalProjectQueryService.SearchAssetsWithContentReader(
            new GlobalSearchQuery { QueryText = "needle_utf16_bom_token", SearchTextAssetContents = true, UnlimitedResults = true },
            index,
            assetsManager: null,
            textContentOverride: h => h.PathID switch
            {
                4 => leBytes,
                5 => beBytes,
                _ => null
            });
        Assert.Equal(new[] { "main.assets#4", "main.assets#5" }, bomResult.Hits.Select(h => h.AssetUniqueId).OrderBy(x => x).ToArray());

        using var firstStarted = new ManualResetEventSlim(false);
        using var allowFirstToFinish = new ManualResetEventSlim(false);
        var callCount = 0;
        using var dialogVm = new GlobalSearchDialogViewModel(
            projectIndex: null,
            searchRunner: (query, ct) =>
            {
                var current = Interlocked.Increment(ref callCount);
                if (current == 1)
                {
                    firstStarted.Set();
                    allowFirstToFinish.Wait(TimeSpan.FromSeconds(5));
                    return new GlobalSearchResult
                    {
                        Hits = new[]
                        {
                            new GlobalSearchHit { AssetUniqueId = "stale#1", Name = "StaleHit", AssetType = ClassIDType.Texture2D, TypeName = "Texture2D", PathId = 1 }
                        },
                        WasCancelled = ct.IsCancellationRequested,
                        Summary = "Stale result"
                    };
                }

                return new GlobalSearchResult
                {
                    Hits = new[]
                    {
                        new GlobalSearchHit { AssetUniqueId = "fresh#2", Name = "FreshHit", AssetType = ClassIDType.Mesh, TypeName = "Mesh", PathId = 2 }
                    },
                    Summary = "Fresh result"
                };
            });

        dialogVm.QueryText = "first";
        var firstTask = dialogVm.ExecuteQueryCommand.ExecuteAsync();
        Assert.True(firstStarted.Wait(TimeSpan.FromSeconds(3)));

        dialogVm.QueryText = "second";
        var secondTask = dialogVm.ExecuteQueryCommand.ExecuteAsync();
        await secondTask;
        allowFirstToFinish.Set();
        await firstTask;

        Assert.Single(dialogVm.Results);
        Assert.Equal("FreshHit", dialogVm.Results[0].Name);
        Assert.DoesNotContain(dialogVm.Results, r => r.Name == "StaleHit");
    }

    [Fact]
    public void CommandPalette_AliasesScanMatchesParityAndGenerationGuard()
    {
        using var temp = new TempDirectory("palette_opt");
        var store = new WorkspaceProductivityStore(Path.Combine(temp.Root, "productivity.json"));
        using var assetsManager = new AssetsManager();
        var arena = assetsManager.ProjectIndex.Arena;
        var items = new List<CommandPaletteAssetDescriptor>();
        var mainVm = new MainWindowViewModel();
        var listVm = mainVm.AssetList;

        var samples = new (string File, long PathId, string Name, ClassIDType Type, string Container, long Size, bool Modified)[]
        {
            ("hero.bundle", 101, "HeroDiffuse", ClassIDType.Texture2D, "assets/characters/hero.png", 4096, true),
            ("hero.bundle", 202, "HeroMesh", ClassIDType.Mesh, "assets/characters/hero.fbx", 8192, false),
            ("env.bundle", 303, "CrateMat", ClassIDType.Material, "assets/props/crate.mat", 512, false),
            ("ja.bundle", 404, "キャラクター", ClassIDType.Texture2D, "assets/ja/unit.png", 1024, false)
        };

        var modifiedTargets = new HashSet<(string FileKey, long PathId)>();
        for (var i = 0; i < samples.Length; i++)
        {
            var s = samples[i];
            arena.AddRecord(s.File, $"/proj/{s.File}", s.PathId, s.Name, s.Type, s.Container, 0, s.Size);
            if (s.Modified)
            {
                modifiedTargets.Add((s.File, s.PathId));
            }

            items.Add(new CommandPaletteAssetDescriptor
            {
                UniqueId = $"{s.File}|{s.PathId}",
                Name = s.Name,
                TypeName = s.Type.ToString(),
                AssetType = s.Type,
                SourceFile = s.File,
                Container = s.Container,
                PathId = s.PathId,
                ByteSize = s.Size,
                IsModified = s.Modified
            });
        }

        listVm.SetArenaAssets(assetsManager.ProjectIndex, applyFilterImmediately: false);
        var host = new PaletteWorkspaceHostFake(assetsManager, mainVm, store, isArenaMode: true);
        using var workspace = new WorkspaceCoordinator(host);
        var arenaSource = workspace.BuildCommandPaletteAssetSource(modifiedTargets);
        Assert.IsAssignableFrom<IArenaCommandPaletteScanSource>(arenaSource);

        var bookmarkId = arenaSource.GetUniqueId(0);
        var bookmarks = new[]
        {
            new AssetBookmarkEntry
            {
                UniqueId = bookmarkId,
                Name = "HeroDiffuse",
                TypeName = "Texture2D",
                SourceFile = "hero.bundle",
                PathId = 101
            }
        };

        var listSource = new ListCommandPaletteAssetSource(
            Enumerable.Range(0, arenaSource.Count).Select(arenaSource.Materialize).ToArray());

        var aliasQueries = new[]
        {
            "t:Texture2D",
            "f:hero.bundle",
            "c:assets/characters/",
            "pid:202",
            "min:4096",
            "max:1024",
            "source:env.bundle",
            "path:assets/props/",
            "favorite:true",
            "bookmark:true",
            "edited:true",
            "キャラクター"
        };

        foreach (var query in aliasQueries)
        {
            using var arenaVm = new CommandPaletteViewModel(assetSource: arenaSource, bookmarks: bookmarks, initialQuery: query);
            using var listPaletteVm = new CommandPaletteViewModel(assetSource: listSource, bookmarks: bookmarks, initialQuery: query);
            var arenaHits = arenaVm.Results.Where(r => r.AssetDescriptor != null).Select(r => r.AssetDescriptor!.PathId).ToArray();
            var listHits = listPaletteVm.Results.Where(r => r.AssetDescriptor != null).Select(r => r.AssetDescriptor!.PathId).ToArray();
            Assert.NotEmpty(arenaHits);
            Assert.Equal(listHits, arenaHits);
        }

        var largeArena = new AssetsManager();
        for (var i = 0; i < 2_500; i++)
        {
            largeArena.ProjectIndex.Arena.AddRecord(
                "pack.bundle",
                "/proj/pack.bundle",
                i + 1,
                i == 2400 ? "UniqueFinalToken" : $"Asset_{i}",
                ClassIDType.Texture2D,
                "assets/bulk/",
                0,
                128);
        }

        var largeHost = new PaletteWorkspaceHostFake(largeArena, new MainWindowViewModel(), store, isArenaMode: true);
        largeHost.ViewModel.AssetList.SetArenaAssets(largeArena.ProjectIndex, applyFilterImmediately: false);
        using var largeWorkspace = new WorkspaceCoordinator(largeHost);
        var largeSource = largeWorkspace.BuildCommandPaletteAssetSource(new HashSet<(string FileKey, long PathId)>());

        var manualCtx = new ManualSynchronizationContext();
        var prevCtx = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(manualCtx);
        try
        {
            using var asyncPalette = new CommandPaletteViewModel(assetSource: largeSource, initialQuery: "Asset_1");
            asyncPalette.QueryText = "Asset_2";
            asyncPalette.QueryText = "UniqueFinalToken";

            var deadline = Stopwatch.StartNew();
            while (deadline.Elapsed < TimeSpan.FromSeconds(5))
            {
                manualCtx.Drain();
                if (!asyncPalette.IsSearching && asyncPalette.Results.Any(r => r.AssetDescriptor?.Name == "UniqueFinalToken"))
                {
                    break;
                }

                Thread.Sleep(15);
            }

            manualCtx.Drain();
            Assert.Single(asyncPalette.Results);
            Assert.Equal("UniqueFinalToken", asyncPalette.Results[0].AssetDescriptor?.Name);
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(prevCtx);
            largeArena.Dispose();
        }
    }

    [Fact]
    public async Task RemainingComponents_SceneCachePreviewPagingSelectionClassFilterExportAndAnimation()
    {
        using var sceneVm = new SceneHierarchyViewModel();
        var root = new GameObjectNode { Name = "Root", IsExpanded = true };
        var child = new GameObjectNode { Name = "HeroNode", IsExpanded = false };
        root.AddChild(child);
        sceneVm.SetRootNodes(new[] { root });

        Assert.True(sceneVm.SearchSession.TryGetCached(sceneVm.RootNodes, "HeroNode", out _) == false);
        var found = await sceneVm.SearchSession.SearchAsync(sceneVm.RootNodes, "HeroNode");
        Assert.NotNull(found);
        Assert.Single(found!);

        child.IsExpanded = true;
        Assert.True(sceneVm.SearchSession.TryGetCached(sceneVm.RootNodes, "HeroNode", out _));

        child.ReplaceChildren(new[] { new GameObjectNode { Name = "LazyHeroChild" } });
        Assert.False(sceneVm.SearchSession.TryGetCached(sceneVm.RootNodes, "HeroNode", out _));

        using var previewVm = new PreviewSessionViewModel();
        previewVm.BeginReferencesRequest(out var reqId);
        using var browser = AssetReferenceBrowser.FromLoadedAssets(emit =>
        {
            for (var i = 0; i < 450; i++)
            {
                emit(new AssetReferenceItem
                {
                    AssetUniqueId = $"r#{i:D4}",
                    PathId = i + 1,
                    Direction = AssetReferenceDirection.ReferencedBy,
                    Name = $"Ref_{i:D4}",
                    AssetType = ClassIDType.Material,
                    Relation = "PPtr"
                });
            }
        });
        Assert.True(previewVm.CompleteReferenceBrowserRequest(reqId, browser, browser.ReadPages(), string.Empty, ReferencesTypeFilter.All));
        var pageMove1 = previewVm.MoveReferencePageAsync(AssetReferenceDirection.ReferencedBy, forward: true);
        var pageMove2 = previewVm.MoveReferencePageAsync(AssetReferenceDirection.ReferencedBy, forward: true);
        await Task.WhenAll(pageMove1, pageMove2);
        Assert.Equal("r#0200", previewVm.FilteredReferencedByItems[0].AssetUniqueId);
        previewVm.CancelPendingReferences();

        Assert.Equal(60, AssetSelectionCoordinator.ComputeAdaptiveSearchDebounceMilliseconds(100));
        Assert.Equal(140, AssetSelectionCoordinator.ComputeAdaptiveSearchDebounceMilliseconds(100_000));
        Assert.Equal(250, AssetSelectionCoordinator.ComputeAdaptiveSearchDebounceMilliseconds(500_000));
        Assert.Equal(360, AssetSelectionCoordinator.ComputeAdaptiveSearchDebounceMilliseconds(5_000_000));

        var classListVm = new AssetListViewModel();
        var classFilterRuns = 0;
        classListVm.AssetClasses.CollectionChanged += (_, _) => classFilterRuns++;
        classListVm.SetAssetClasses(new[]
        {
            new AssetClassItem { ClassID = (int)ClassIDType.Texture2D, Name = "Texture2D", ObjectCount = 1 },
            new AssetClassItem { ClassID = (int)ClassIDType.Mesh, Name = "Mesh", ObjectCount = 1 }
        });
        classFilterRuns = 0;

        var selectionHost = new AssetSelectionHostContext
        {
            GetAssetsManager = static () => new AssetsManager(),
            GetAssetListViewModel = () => classListVm,
            IsClosingOrClosed = static () => false,
            GetPrimarySelectedAsset = static () => null,
            GetGalleryAvailableWidth = static () => AssetSelectionCoordinator.DefaultGalleryAvailableWidth,
            PrioritizeUserInteraction = static () => { },
            UpdateStatus = static _ => { },
            LogError = static (_, _) => { },
            EnsureAssetListItemsSource = static () => { },
            SyncFilterInputsToViewModel = static () => { },
            CaptureSelectionToViewModel = static () => { },
            RestoreSelectionFromViewModel = static () => { },
            UpdateSortHeaderIndicators = static () => { },
            CopyTextToClipboardAsync = static _ => Task.FromResult(true),
            ShowOriginalFile = static _ => { }
        };
        using var selectionCoord = new AssetSelectionCoordinator(selectionHost);
        classListVm.ClassSearchText = "Tex";
        Assert.True(classListVm.HasAppliedClassSearchFilter("Tex"));
        Assert.Equal(1, classFilterRuns);
        _ = selectionCoord.FilterAssetClasses("Tex ", null);
        Assert.Equal("Tex ", classListVm.ClassSearchText);
        Assert.Equal(1, classFilterRuns);

        var sortArena = new AssetIndexArena();
        for (var i = 0; i < 4000; i++)
        {
            sortArena.AddRecord("s.assets", "/p/s.assets", i + 1, $"Item_{4000 - i:D4}", ClassIDType.Texture2D, "assets/a/", 0, 4000 - i);
        }

        classListVm.SetArenaAssets(sortArena, applyFilterImmediately: false);
        var sort1 = selectionCoord.SortByColumnAsync("Name");
        var sort2 = selectionCoord.SortByColumnAsync("FullSize");
        await Task.WhenAll(sort1, sort2);
        Assert.Equal("FullSize", classListVm.SortColumn);

        Assert.True(ExportStringMatcher.IsGlobMatch("Hero_Diffuse_01.png".AsSpan(), "hero*0?.png".AsSpan(), caseSensitive: false));
        Assert.False(ExportStringMatcher.IsGlobMatch("Hero_Diffuse_01.png".AsSpan(), "hero*0?.png".AsSpan(), caseSensitive: true));
        Assert.True(ExportStringMatcher.IsGlobMatch("\u212Aeep.png".AsSpan(), "k*p.png".AsSpan(), caseSensitive: false));
        Assert.True(ExportStringMatcher.IsGlobMatch("\u017Fword.png".AsSpan(), "s*d.png".AsSpan(), caseSensitive: false));
        Assert.True(ExportStringMatcher.IsGlobMatch(new string('a', 60).AsSpan(), "a*a*a*a*a*".AsSpan(), caseSensitive: false));
        Assert.False(ExportStringMatcher.IsGlobMatch((new string('a', 60) + "c").AsSpan(), "a*a*a*a*b".AsSpan(), caseSensitive: false));

        using var exportAm = new AssetsManager();
        var exportFile = CreateSyntheticSerializedFile(exportAm, "num.assets");
        var numObj = RegisterSyntheticObject<DeepNumericProbeObject>(exportFile, 777, ClassIDType.MonoBehaviour, "NumProbe");
        numObj.LargeUnsigned = 18_446_744_073_709_551_615UL;
        numObj.LargeSigned = 9_007_199_254_740_993L;
        numObj.PreciseDecimal = 12345678901234567890.12345m;
        exportAm.assetsFileList.Add(exportFile);
        exportAm.ProjectIndex.Arena.AddRecord(
            "num.assets",
            exportFile.originalPath,
            777,
            "NumProbe",
            ClassIDType.MonoBehaviour,
            "assets/num/",
            0,
            64,
            sourceFile: exportFile,
            realObject: numObj);
        exportAm.ProjectIndex.Arena.AddRecord(
            "num.assets",
            exportFile.originalPath,
            778,
            "OtherTex",
            ClassIDType.Texture2D,
            "assets/tex/",
            64,
            64);

        var numericHits = ExportFilterEvaluator.SelectHandles(
            exportAm,
            new ExportFilterSpec
            {
                IncludeTypes = new List<ClassIDType> { ClassIDType.MonoBehaviour },
                PropertyPredicates = new List<ExportPropertyPredicate>
                {
                    new() { PropertyPath = nameof(DeepNumericProbeObject.LargeSigned), Operator = PropertyPredicateOperator.GreaterThan, Value = "9007199254740992" },
                    new() { PropertyPath = nameof(DeepNumericProbeObject.LargeUnsigned), Operator = PropertyPredicateOperator.Equals, Value = "18446744073709551615" },
                    new() { PropertyPath = nameof(DeepNumericProbeObject.PreciseDecimal), Operator = PropertyPredicateOperator.Equals, Value = "12345678901234567890.12345" }
                }
            },
            dependencyResolver: null,
            defaultExportableTypes: null,
            CancellationToken.None);
        Assert.Single(numericHits);
        Assert.Equal(777L, numericHits[0].PathID);

        var pathToHash = new[] { string.Empty, "Root", "Armature/Hips/Spine", new string('x', 700) };
        foreach (var samplePath in pathToHash)
        {
            var referenceBytes = Encoding.UTF8.GetBytes(samplePath);
            var referenceCrc = new SevenZip.CRC();
            referenceCrc.Update(referenceBytes, 0, (uint)referenceBytes.Length);
            Assert.Equal(referenceCrc.GetDigest(), AnimationTargetPartFilterService.ComputeUnityPathHash(samplePath));
        }

        using var animAm = new AssetsManager();
        var animFile = CreateSyntheticSerializedFile(animAm, "anim.assets");
        var (deepRoot, deepParent) = CreateTransformNode(animFile, 1, 1001, "DeepRoot");
        var currentTr = deepParent;
        for (var d = 1; d <= 290; d++)
        {
            (_, currentTr) = CreateTransformNode(animFile, d + 1, d + 1001, $"Bone_{d}", currentTr);
        }

        var deepRenderer = RegisterSyntheticObject<MeshRenderer>(animFile, 5000, ClassIDType.MeshRenderer);
        var leafGo = (GameObject)animFile.ObjectsDic[291];
        leafGo.m_MeshRenderer = deepRenderer;
        leafGo.m_Components = leafGo.m_Components.Append(new PPtr<Component>(0, 5000, animFile)).ToArray();

        var animService = new AnimationTargetPartFilterService();
        var deepResult = animService.ResolveRootParts(deepRoot);
        Assert.Single(deepResult.SelectedRenderers);
        Assert.Same(deepRenderer, deepResult.SelectedRenderers[0]);

        var (cycleRoot, cycleTrA) = CreateTransformNode(animFile, 6001, 7001, "CycleA");
        var (_, cycleTrB) = CreateTransformNode(animFile, 6002, 7002, "CycleB", cycleTrA);
        cycleTrB.m_Children = new[] { new PPtr<Transform>(0, 7001, animFile) };
        var cycleResult = animService.ResolveRootParts(cycleRoot);
        Assert.Empty(cycleResult.SelectedRenderers);
    }
}

#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using AssetStudio;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.ViewModels;
using AssetStudio.ProjectStorage;
using Xunit;

namespace AssetStudio.Tests;

public sealed class UxProductivityAndPaletteTests
{
    private static string CreateTempStorePath(out string tempDir)
    {
        tempDir = Path.Combine(Path.GetTempPath(), "assetstudio-ux-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        return Path.Combine(tempDir, "workspace-productivity.json");
    }

    private static void SafeDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch
        {
        }
    }

    [Fact]
    public void WorkspaceProductivityStore_BookmarksPersistPerProjectWithNotesAndTags()
    {
        var storePath = CreateTempStorePath(out var tempDir);
        try
        {
            var store = new WorkspaceProductivityStore(storePath);

            Assert.True(store.ToggleBookmark(
                projectKey: "project-alpha",
                uniqueId: "sharedassets0.assets#h1#101",
                name: "Hero_Diffuse",
                typeName: "Texture2D",
                sourceFile: "sharedassets0.assets",
                pathId: 101,
                container: "assets/textures/hero_diffuse.png",
                note: "Base albedo",
                tags: new[] { "character", "Character", "ui" }));

            Assert.True(store.ToggleBookmark(
                projectKey: "project-beta",
                uniqueId: "sharedassets0.assets#h1#101",
                name: "Hero_Diffuse_Beta",
                typeName: "Texture2D",
                sourceFile: "sharedassets0.assets",
                pathId: 101));

            Assert.True(store.IsBookmarked("project-alpha", "sharedassets0.assets#h1#101"));
            Assert.True(store.IsBookmarked("project-beta", "sharedassets0.assets#h1#101"));
            Assert.False(store.IsBookmarked("project-gamma", "sharedassets0.assets#h1#101"));

            Assert.True(store.UpdateBookmarkNoteAndTags(
                "project-alpha",
                "sharedassets0.assets#h1#101",
                "Updated hero texture note",
                new[] { "hero", "albedo", "HERO", "  " }));

            // Reload into a brand-new instance to confirm atomic disk persistence.
            var reloaded = new WorkspaceProductivityStore(storePath);
            var alphaBookmarks = reloaded.GetBookmarks("project-alpha");
            var betaBookmarks = reloaded.GetBookmarks("project-beta");

            Assert.Single(alphaBookmarks);
            Assert.Single(betaBookmarks);
            Assert.Equal("Hero_Diffuse", alphaBookmarks[0].Name);
            Assert.Equal("Updated hero texture note", alphaBookmarks[0].Note);
            Assert.Equal(new[] { "hero", "albedo" }, alphaBookmarks[0].Tags);
            Assert.Equal("Hero_Diffuse_Beta", betaBookmarks[0].Name);
            Assert.Contains("sharedassets0.assets#h1#101", reloaded.GetBookmarkedUniqueIds("project-alpha"));

            // Toggling again removes only from project-alpha.
            Assert.False(reloaded.ToggleBookmark("project-alpha", "sharedassets0.assets#h1#101", "Hero_Diffuse", "Texture2D"));
            Assert.False(reloaded.IsBookmarked("project-alpha", "sharedassets0.assets#h1#101"));
            Assert.True(reloaded.IsBookmarked("project-beta", "sharedassets0.assets#h1#101"));

            // RemoveBookmark removes explicitly.
            Assert.True(reloaded.RemoveBookmark("project-beta", "sharedassets0.assets#h1#101"));
            Assert.False(reloaded.RemoveBookmark("project-beta", "sharedassets0.assets#h1#101"));

            // Ensure no stray temp files remain after atomic writes.
            Assert.Empty(Directory.GetFiles(tempDir, "*.tmp"));
        }
        finally
        {
            SafeDeleteDirectory(tempDir);
        }
    }

    [Fact]
    public void WorkspaceProductivityStore_RecentAssetsEnforcesBoundedLruPerProject()
    {
        var storePath = CreateTempStorePath(out var tempDir);
        try
        {
            var store = new WorkspaceProductivityStore(storePath);
            var baseTime = new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);

            for (var i = 1; i <= 65; i++)
            {
                store.RecordRecentAsset(
                    projectKey: "project-a",
                    uniqueId: $"file.assets#h#{i}",
                    name: $"Asset_{i:D3}",
                    typeName: "Texture2D",
                    sourceFile: "file.assets",
                    pathId: i,
                    visitedUtc: baseTime.AddSeconds(i));
            }

            store.RecordRecentAsset(
                projectKey: "project-b",
                uniqueId: "other.assets#h#999",
                name: "OtherProjectAsset",
                typeName: "Mesh",
                sourceFile: "other.assets",
                pathId: 999,
                visitedUtc: baseTime.AddMinutes(5));

            // Re-visit item 20 so it moves to the front of the LRU.
            store.RecordRecentAsset(
                projectKey: "project-a",
                uniqueId: "file.assets#h#20",
                name: "Asset_020",
                typeName: "Texture2D",
                sourceFile: "file.assets",
                pathId: 20,
                visitedUtc: baseTime.AddSeconds(100));

            var reloaded = new WorkspaceProductivityStore(storePath);
            var allRecentA = reloaded.GetRecentAssets("project-a", maxCount: 100);
            Assert.Equal(WorkspaceProductivityStore.MaxRecentAssetsPerProject, allRecentA.Count);
            Assert.Equal("file.assets#h#20", allRecentA[0].UniqueId);
            Assert.Equal("file.assets#h#65", allRecentA[1].UniqueId);
            // Oldest 15 items (1..15) were evicted.
            Assert.DoesNotContain(allRecentA, r => r.UniqueId == "file.assets#h#1");
            Assert.DoesNotContain(allRecentA, r => r.UniqueId == "file.assets#h#15");
            Assert.Contains(allRecentA, r => r.UniqueId == "file.assets#h#16");

            // Respects requested maxCount.
            var top10 = reloaded.GetRecentAssets("project-a", maxCount: 10);
            Assert.Equal(10, top10.Count);

            // Clearing project-a does not remove project-b.
            var cleared = reloaded.ClearRecentAssets("project-a");
            Assert.Equal(50, cleared);
            Assert.Empty(reloaded.GetRecentAssets("project-a"));
            Assert.Single(reloaded.GetRecentAssets("project-b"));
        }
        finally
        {
            SafeDeleteDirectory(tempDir);
        }
    }

    [Fact]
    public void WorkspaceProductivityStore_SavedFilterQueriesCrudAndScoping()
    {
        var storePath = CreateTempStorePath(out var tempDir);
        try
        {
            var store = new WorkspaceProductivityStore(storePath);

            var globalFilter = store.SaveFilterQuery(new SavedFilterQueryEntry
            {
                Name = "Large Textures",
                ProjectKey = "",
                QueryText = "minsize:1mb",
                TypeFilter = "Texture2D",
                MinByteSize = 1024 * 1024
            });

            var projectAFilter = store.SaveFilterQuery(new SavedFilterQueryEntry
            {
                Name = "UI Icons",
                ProjectKey = "project-a",
                QueryText = "container:ui/icons",
                ContainerFilter = "ui/icons",
                FavoritesOnly = true
            });

            store.SaveFilterQuery(new SavedFilterQueryEntry
            {
                Name = "Private Beta Filter",
                ProjectKey = "project-b",
                QueryText = "boss",
                ModifiedOnly = true
            });

            var reloaded = new WorkspaceProductivityStore(storePath);
            var queriesForA = reloaded.GetSavedFilterQueries("project-a");

            Assert.Equal(2, queriesForA.Count);
            // Deterministic order: project-scoped first, then global.
            Assert.Equal(projectAFilter.Id, queriesForA[0].Id);
            Assert.Equal(globalFilter.Id, queriesForA[1].Id);
            Assert.True(queriesForA[0].FavoritesOnly);
            Assert.Equal(1024 * 1024, queriesForA[1].MinByteSize);

            // Update existing saved filter by Id.
            projectAFilter.Name = "UI Icons Updated";
            projectAFilter.UseRegex = true;
            reloaded.SaveFilterQuery(projectAFilter);

            var updatedForA = reloaded.GetSavedFilterQueries("project-a");
            Assert.Equal("UI Icons Updated", updatedForA[0].Name);
            Assert.True(updatedForA[0].UseRegex);

            // Delete saved filter.
            Assert.True(reloaded.DeleteFilterQuery(globalFilter.Id));
            Assert.False(reloaded.DeleteFilterQuery(globalFilter.Id));
            Assert.Single(reloaded.GetSavedFilterQueries("project-a"));
        }
        finally
        {
            SafeDeleteDirectory(tempDir);
        }
    }

    [Fact]
    public void WorkspaceProductivityStore_CorruptJsonRecoversCleanlyWithoutThrowing()
    {
        var storePath = CreateTempStorePath(out var tempDir);
        try
        {
            File.WriteAllText(storePath, "{ this is not valid json !!! [");

            var store = new WorkspaceProductivityStore(storePath);
            Assert.Empty(store.GetBookmarks("project-a"));
            Assert.Empty(store.GetRecentAssets("project-a"));
            Assert.Empty(store.GetSavedFilterQueries("project-a"));

            // Writing after recovery replaces the corrupt file cleanly.
            Assert.True(store.ToggleBookmark("project-a", "a#1#42", "RecoveredAsset", "Mesh"));

            var reloaded = new WorkspaceProductivityStore(storePath);
            Assert.True(reloaded.IsBookmarked("project-a", "a#1#42"));
        }
        finally
        {
            SafeDeleteDirectory(tempDir);
        }
    }

    [Theory]
    [InlineData("0", true, 0L)]
    [InlineData("512B", true, 512L)]
    [InlineData("10kb", true, 10L * 1024)]
    [InlineData("10K", true, 10L * 1024)]
    [InlineData("4mb", true, 4L * 1024 * 1024)]
    [InlineData("1.5M", true, (long)(1.5 * 1024 * 1024))]
    [InlineData("2GB", true, 2L * 1024 * 1024 * 1024)]
    [InlineData("1g", true, 1024L * 1024 * 1024)]
    [InlineData("", false, 0L)]
    [InlineData("-10kb", false, 0L)]
    [InlineData("abc", false, 0L)]
    [InlineData("10tb", false, 0L)]
    public void AssetAdvancedFilterEngine_TryParseByteSizeHandlesUnitsAndInvalidInputs(
        string text,
        bool expectedOk,
        long expectedBytes)
    {
        var ok = AssetAdvancedFilterEngine.TryParseByteSize(text, out var bytes);
        Assert.Equal(expectedOk, ok);
        if (expectedOk)
        {
            Assert.Equal(expectedBytes, bytes);
        }
    }

    [Fact]
    public void AssetAdvancedFilterEngine_ParsesAndMatchesInlineTokensAndQuotedPhrases()
    {
        var heroTexture = new AssetFilterTarget(
            UniqueId: "sharedassets0.assets#h1#12345",
            Name: "hero diffuse atlas",
            TypeName: "Texture2D",
            SourceFile: "sharedassets0.assets",
            Container: "assets/ui/icons/hero_diffuse.png",
            PathId: 12345,
            ByteSize: 512 * 1024,
            IsBookmarked: true,
            IsModified: true);

        var debugTexture = new AssetFilterTarget(
            UniqueId: "sharedassets0.assets#h1#12346",
            Name: "hero diffuse debug",
            TypeName: "Texture2D",
            SourceFile: "sharedassets0.assets",
            Container: "assets/ui/icons/hero_debug.png",
            PathId: 12346,
            ByteSize: 512 * 1024,
            IsBookmarked: true,
            IsModified: false);

        var tinyMesh = new AssetFilterTarget(
            UniqueId: "sharedassets1.assets#h2#999",
            Name: "hero mesh",
            TypeName: "Mesh",
            SourceFile: "sharedassets1.assets",
            Container: "assets/models/hero.fbx",
            PathId: 999,
            ByteSize: 2048,
            IsBookmarked: false,
            IsModified: false);

        var query = "type:Texture2D file:sharedassets0 container:ui/icons pathid:12345 minsize:10kb maxsize:4mb fav:true mod:true \"hero diffuse\" -debug";
        var parsed = AssetAdvancedFilterSpec.Parse(query);

        Assert.False(parsed.HasError);
        Assert.Contains("Texture2D", parsed.TypeTokens);
        Assert.Contains("sharedassets0", parsed.FileTokens);
        Assert.Contains("ui/icons", parsed.ContainerTokens);
        Assert.Contains(12345L, parsed.PathIds);
        Assert.Equal(10L * 1024, parsed.MinByteSize);
        Assert.Equal(4L * 1024 * 1024, parsed.MaxByteSize);
        Assert.True(parsed.FavoritesFilter);
        Assert.True(parsed.ModifiedFilter);
        Assert.Contains("hero diffuse", parsed.IncludeTerms);
        Assert.Contains("debug", parsed.ExcludeTerms);

        var spec = new AssetAdvancedFilterSpec { QueryText = query };
        Assert.True(AssetAdvancedFilterEngine.Matches(spec, heroTexture));
        Assert.False(AssetAdvancedFilterEngine.Matches(spec, debugTexture));
        Assert.False(AssetAdvancedFilterEngine.Matches(spec, tinyMesh));

        // Check bookmarked:true and modified:true aliases as well as structured overrides.
        var aliasSpec = new AssetAdvancedFilterSpec
        {
            QueryText = "bookmarked:true modified:true -excludeToken",
            TypeFilter = "Texture2D",
            ContainerFilter = "ui\\icons",
            MinByteSize = 100 * 1024,
            MaxByteSize = 1024 * 1024
        };
        Assert.True(AssetAdvancedFilterEngine.Matches(aliasSpec, heroTexture));
        Assert.False(AssetAdvancedFilterEngine.Matches(aliasSpec, debugTexture));
    }

    [Fact]
    public void AssetAdvancedFilterEngine_RegexMatchingAndInvalidRegexGracefulDiagnostic()
    {
        var matchTarget = new AssetFilterTarget(
            UniqueId: "a#1#1",
            Name: "hero_diffuse_01",
            TypeName: "Texture2D");

        var nonMatchTarget = new AssetFilterTarget(
            UniqueId: "a#1#2",
            Name: "hero_specular_01",
            TypeName: "Texture2D");

        var validRegexSpec = new AssetAdvancedFilterSpec
        {
            QueryText = "^hero_(diffuse|normal)_\\d+$",
            UseRegex = true
        };

        Assert.False(validRegexSpec.HasError);
        Assert.True(AssetAdvancedFilterEngine.Matches(validRegexSpec, matchTarget));
        Assert.False(AssetAdvancedFilterEngine.Matches(validRegexSpec, nonMatchTarget));

        // Invalid regex must NEVER throw and must report DiagnosticError cleanly.
        var invalidRegexSpec = new AssetAdvancedFilterSpec
        {
            QueryText = "[unterminated_regex(",
            UseRegex = true
        };

        Assert.True(invalidRegexSpec.HasError);
        Assert.False(string.IsNullOrWhiteSpace(invalidRegexSpec.DiagnosticError));
        Assert.False(AssetAdvancedFilterEngine.Matches(invalidRegexSpec, matchTarget));

        // Invalid inline minsize also reports DiagnosticError without throwing.
        var invalidSizeParsed = AssetAdvancedFilterSpec.Parse("minsize:not_a_size");
        Assert.True(invalidSizeParsed.HasError);
        Assert.Contains("minsize", invalidSizeParsed.DiagnosticError, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void CommandPaletteViewModel_PrefixRoutingFuzzyRankingAndPriorityBoosts()
    {
        var storePath = CreateTempStorePath(out var tempDir);
        try
        {
            var store = new WorkspaceProductivityStore(storePath);
            const string projectKey = "test-project";

            store.ToggleBookmark(
                projectKey,
                uniqueId: "sharedassets0.assets#h#10",
                name: "Hero_Favorite_Diffuse",
                typeName: "Texture2D",
                sourceFile: "sharedassets0.assets",
                pathId: 10);

            store.RecordRecentAsset(
                projectKey,
                uniqueId: "sharedassets0.assets#h#20",
                name: "Hero_Recent_Normal",
                typeName: "Texture2D",
                sourceFile: "sharedassets0.assets",
                pathId: 20);

            var savedFilter = store.SaveFilterQuery(new SavedFilterQueryEntry
            {
                Name = "UI Sprites",
                ProjectKey = projectKey,
                QueryText = "container:ui",
                TypeFilter = "Sprite"
            });

            var commands = new List<CommandPaletteCommandDescriptor>
            {
                new()
                {
                    Id = "tools.external-middleware",
                    Title = "External Middleware Browser",
                    Category = "Tools",
                    Description = "Inspect external audio and video banks",
                    ExecuteAsync = () => Task.CompletedTask
                },
                new()
                {
                    Id = "search.global",
                    Title = "Global Project Search",
                    Category = "Search",
                    Description = "Search across project assets",
                    ExecuteAsync = () => Task.CompletedTask
                }
            };

            var assets = new List<CommandPaletteAssetDescriptor>
            {
                new()
                {
                    UniqueId = "sharedassets0.assets#h#10",
                    Name = "Hero_Favorite_Diffuse",
                    TypeName = "Texture2D",
                    AssetType = ClassIDType.Texture2D,
                    SourceFile = "sharedassets0.assets",
                    PathId = 10
                },
                new()
                {
                    UniqueId = "sharedassets0.assets#h#20",
                    Name = "Hero_Recent_Normal",
                    TypeName = "Texture2D",
                    AssetType = ClassIDType.Texture2D,
                    SourceFile = "sharedassets0.assets",
                    PathId = 20
                },
                new()
                {
                    UniqueId = "sharedassets0.assets#h#30",
                    Name = "Hero_Armor_Albedo",
                    TypeName = "Texture2D",
                    AssetType = ClassIDType.Texture2D,
                    SourceFile = "sharedassets0.assets",
                    PathId = 30
                },
                new()
                {
                    UniqueId = "sharedassets1.assets#h#12345",
                    Name = "Boss_Weapon_Mesh",
                    TypeName = "Mesh",
                    AssetType = ClassIDType.Mesh,
                    SourceFile = "sharedassets1.assets",
                    PathId = 12345
                }
            };

            var vm = new CommandPaletteViewModel(
                commands: commands,
                assets: assets,
                store: store,
                projectKey: projectKey);

            // 1. Subsequence fuzzy matching: "extmid" matches "External Middleware Browser".
            vm.QueryText = ">extmid";
            Assert.Equal(CommandPaletteScope.Commands, vm.EffectiveScope);
            Assert.NotEmpty(vm.Results);
            Assert.Equal("External Middleware Browser", vm.Results[0].Title);
            Assert.Equal(CommandPaletteItemKind.Command, vm.Results[0].Kind);

            // 2. Numeric PathID query: "12345" surfaces PathID 12345 at top.
            vm.QueryText = "12345";
            Assert.Equal(CommandPaletteScope.All, vm.EffectiveScope);
            Assert.NotEmpty(vm.Results);
            Assert.Equal(12345L, vm.Results[0].AssetDescriptor?.PathId);

            // 3. Typing "hero" surfaces bookmarked & recent hero assets before regular project assets, without duplicates.
            vm.QueryText = "hero";
            Assert.Equal(3, vm.Results.Count);
            Assert.Equal(CommandPaletteItemKind.Favorite, vm.Results[0].Kind);
            Assert.Equal("Hero_Favorite_Diffuse", vm.Results[0].Title);
            Assert.Equal(CommandPaletteItemKind.Recent, vm.Results[1].Kind);
            Assert.Equal("Hero_Recent_Normal", vm.Results[1].Title);
            Assert.Equal(CommandPaletteItemKind.Asset, vm.Results[2].Kind);
            Assert.Equal("Hero_Armor_Albedo", vm.Results[2].Title);

            // 4. Prefix routing: '*', '#', '@'
            vm.QueryText = "*";
            Assert.Equal(CommandPaletteScope.Favorites, vm.EffectiveScope);
            Assert.Single(vm.Results);
            Assert.Equal("Hero_Favorite_Diffuse", vm.Results[0].Title);

            vm.QueryText = "#";
            Assert.Equal(CommandPaletteScope.Recent, vm.EffectiveScope);
            Assert.Single(vm.Results);
            Assert.Equal("Hero_Recent_Normal", vm.Results[0].Title);

            vm.QueryText = "@";
            Assert.Equal(CommandPaletteScope.SavedFilters, vm.EffectiveScope);
            Assert.Single(vm.Results);
            Assert.Equal(savedFilter.Id, vm.Results[0].SavedFilterEntry?.Id);

            // 5. Scope cycling via Tab
            vm.SelectScope(CommandPaletteScope.All);
            vm.CycleScope();
            Assert.Equal(CommandPaletteScope.Assets, vm.EffectiveScope);
            vm.CycleScope(reverse: true);
            Assert.Equal(CommandPaletteScope.All, vm.EffectiveScope);
        }
        finally
        {
            SafeDeleteDirectory(tempDir);
        }
    }

    [Fact]
    public void CommandPaletteViewModel_BookmarkToggleDeleteSavedFilterAndSelectionDispatch()
    {
        var storePath = CreateTempStorePath(out var tempDir);
        try
        {
            var store = new WorkspaceProductivityStore(storePath);
            const string projectKey = "dispatch-project";

            var savedFilter = store.SaveFilterQuery(new SavedFilterQueryEntry
            {
                Name = "Audio Clips",
                ProjectKey = projectKey,
                TypeFilter = "AudioClip"
            });

            var commands = new List<CommandPaletteCommandDescriptor>
            {
                new()
                {
                    Id = "cmd.test",
                    Title = "Run Diagnostics",
                    Category = "Tools",
                    ExecuteAsync = () => Task.CompletedTask
                }
            };

            var assets = new List<CommandPaletteAssetDescriptor>
            {
                new()
                {
                    UniqueId = "sharedassets0.assets#h#777",
                    Name = "Menu_Theme",
                    TypeName = "AudioClip",
                    AssetType = ClassIDType.AudioClip,
                    SourceFile = "sharedassets0.assets",
                    PathId = 777
                }
            };

            var vm = new CommandPaletteViewModel(
                commands: commands,
                assets: assets,
                store: store,
                projectKey: projectKey);

            var observedResults = new List<CommandPaletteSelectionResult>();
            vm.SelectionCompleted += result => observedResults.Add(result);

            // Toggle bookmark on selected asset and verify persistence.
            vm.QueryText = "Menu_Theme";
            Assert.Single(vm.Results);
            Assert.False(vm.Results[0].IsBookmarked);
            vm.ToggleSelectedBookmark();
            Assert.True(store.IsBookmarked(projectKey, "sharedassets0.assets#h#777"));
            Assert.True(vm.SelectedItem?.IsBookmarked);

            // Execute asset selection -> NavigateToAsset.
            var assetSelection = vm.ExecuteSelected();
            Assert.Equal(CommandPaletteResultKind.NavigateToAsset, assetSelection.Kind);
            Assert.Equal("sharedassets0.assets#h#777", assetSelection.Asset?.UniqueId);

            // Execute command selection -> ExecutedCommand.
            vm.QueryText = ">Run Diagnostics";
            var cmdSelection = vm.ExecuteSelected();
            Assert.Equal(CommandPaletteResultKind.ExecutedCommand, cmdSelection.Kind);
            Assert.Equal("cmd.test", cmdSelection.CommandId);

            // Execute saved filter selection -> ApplySavedFilter.
            vm.QueryText = "@Audio";
            var filterSelection = vm.ExecuteSelected();
            Assert.Equal(CommandPaletteResultKind.ApplySavedFilter, filterSelection.Kind);
            Assert.Equal(savedFilter.Id, filterSelection.SavedFilter?.Id);

            // Delete saved filter inline and confirm store removal.
            Assert.True(vm.CanDeleteSelectedSavedFilter);
            vm.DeleteSelectedSavedFilter();
            Assert.Empty(store.GetSavedFilterQueries(projectKey));
            Assert.Empty(vm.Results);

            // Cancel -> Cancelled.
            vm.Cancel();
            Assert.Equal(CommandPaletteResultKind.Cancelled, vm.Result.Kind);
            Assert.Equal(4, observedResults.Count);
        }
        finally
        {
            SafeDeleteDirectory(tempDir);
        }
    }

    [Fact]
    public void CommandPaletteViewModel_Handles50000SyntheticAssetsWithBoundedTopResultsFast()
    {
        const int assetCount = 50_000;
        var assets = new List<CommandPaletteAssetDescriptor>(assetCount);
        for (var i = 0; i < assetCount; i++)
        {
            assets.Add(new CommandPaletteAssetDescriptor
            {
                UniqueId = $"bundle_{i % 64}.assets#h#{i + 1}",
                Name = i == 37_421 ? "Target_Hero_Portrait_HD" : $"Synthetic_Texture_Item_{i:D6}",
                TypeName = (i % 4) switch
                {
                    0 => "Texture2D",
                    1 => "Mesh",
                    2 => "Material",
                    _ => "AudioClip"
                },
                AssetType = ClassIDType.Texture2D,
                SourceFile = $"bundle_{i % 64}.assets",
                Container = $"assets/generated/group_{i % 32}/item_{i}.dat",
                PathId = i + 1,
                ByteSize = (i % 2048) * 1024L
            });
        }

        var vm = new CommandPaletteViewModel(assets: assets);

        // Warm up JIT once before measuring.
        vm.QueryText = "Synthetic_Texture";
        Assert.Equal(CommandPaletteViewModel.MaxResultCount, vm.Results.Count);

        var sw = Stopwatch.StartNew();
        vm.QueryText = "Hero_Portrait";
        sw.Stop();

        Assert.NotEmpty(vm.Results);
        Assert.True(vm.Results.Count <= CommandPaletteViewModel.MaxResultCount);
        Assert.Equal("Target_Hero_Portrait_HD", vm.Results[0].Title);
        Assert.Equal(37_422L, vm.Results[0].AssetDescriptor?.PathId);
        // Generous ceiling for loaded CI environments while proving sub-second responsiveness over 50k items.
        Assert.True(sw.ElapsedMilliseconds < 500, $"Expected fast bounded search over 50,000 assets, took {sw.ElapsedMilliseconds} ms.");

        // Also verify broad query stays bounded to MaxResultCount (80).
        vm.QueryText = "Texture";
        Assert.Equal(CommandPaletteViewModel.MaxResultCount, vm.Results.Count);
    }
}

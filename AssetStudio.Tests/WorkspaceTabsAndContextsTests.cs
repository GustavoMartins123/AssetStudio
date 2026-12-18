#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Avalonia.Input;
using AssetStudio.Avalonia;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.ViewModels;
using AssetStudio.ProjectStorage;
using Xunit;

namespace AssetStudio.Tests;

public sealed class WorkspaceTabsAndContextsTests
{
    private static readonly Regex AxamlClickAttributeRegex = new(
        @"\bClick\s*=",
        RegexOptions.CultureInvariant);

    private static readonly Regex AvaloniaUsingRegex = new(
        @"^\s*using\s+(?:global::)?Avalonia(?:\.[A-Za-z0-9_]+)?\s*;",
        RegexOptions.Multiline | RegexOptions.CultureInvariant);

    private static string CreateTempDirectory(string prefix)
    {
        var dir = Path.Combine(Path.GetTempPath(), $"assetstudio-tabs-{prefix}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        return dir;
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

    private static string LocateRepositoryRoot()
    {
        var current = new DirectoryInfo(AppContext.BaseDirectory);
        while (current != null)
        {
            if (File.Exists(Path.Combine(current.FullName, "AssetStudio.Avalonia", "AssetStudio.Avalonia.csproj")))
            {
                return current.FullName;
            }

            current = current.Parent;
        }

        throw new DirectoryNotFoundException($"Unable to locate repository root from '{AppContext.BaseDirectory}'.");
    }

    private static WorkspaceTabHistoryEntry MakeHistoryEntry(string file, long pathId, string name, ClassIDType type)
    {
        return new WorkspaceTabHistoryEntry
        {
            AssetUniqueId = $"{file}#{pathId}",
            Name = name,
            TypeName = type.ToString(),
            AssetTypeId = (int)type,
            PathId = pathId,
            SerializedFileName = file
        };
    }

    private static WorkspaceTabContext MakeTabContext(
        string file,
        long pathId,
        string title,
        ClassIDType type,
        WorkspaceRightTab rightTab = WorkspaceRightTab.Preview,
        WorkspaceLeftTab leftTab = WorkspaceLeftTab.AssetList,
        string searchQuery = "",
        bool isPinned = false)
    {
        return new WorkspaceTabContext
        {
            Title = title,
            Subtitle = $"{type} • {file}",
            AssetUniqueId = $"{file}#{pathId}",
            PathId = pathId,
            AssetType = type.ToString(),
            AssetTypeId = (int)type,
            SerializedFileName = file,
            ActiveRightTab = rightTab,
            ActiveLeftTab = leftTab,
            SearchQuery = searchQuery,
            IsPinned = isPinned
        };
    }

    [Fact]
    public async Task IndependentPerTabNavigationHistoryAndContexts_RemainCompletelyIsolatedAcrossSwitches()
    {
        var tempDir = CreateTempDirectory("nav-ctx");
        try
        {
            var store = new WorkspaceProductivityStore(Path.Combine(tempDir, "workspace-productivity.json"));
            var recovery = new SessionRecoveryService(Path.Combine(tempDir, "session-recovery.json"));
            using var mainVm = new MainWindowViewModel(productivityStore: store, sessionRecoveryService: recovery);

            // Initially 1 unpinned tab -> tab strip stays hidden (zero extra height).
            Assert.Equal(1, mainVm.WorkspaceTabs.TabCount);
            Assert.False(mainVm.WorkspaceTabs.IsTabStripVisible);

            // Configure Tab 1 with Dump tab, search "tex_", and navigation history A -> B -> C.
            var tab1 = mainVm.WorkspaceTabs.ActiveTab!;
            mainVm.PreviewSession.ActiveRightTab = RightPanelTab.Dump;
            mainVm.WorkspaceLayout.SelectedLeftTab = WorkspaceLeftTab.AssetList;
            mainVm.AssetList.SearchText = "tex_";

            Assert.True(mainVm.WorkspaceTabs.RecordNavigationOnActiveTab(MakeHistoryEntry("bundleA.assets", 10, "TexA", ClassIDType.Texture2D)));
            Assert.True(mainVm.WorkspaceTabs.RecordNavigationOnActiveTab(MakeHistoryEntry("bundleA.assets", 20, "TexB", ClassIDType.Texture2D)));
            Assert.True(mainVm.WorkspaceTabs.RecordNavigationOnActiveTab(MakeHistoryEntry("bundleA.assets", 30, "TexC", ClassIDType.Texture2D)));
            // Consecutive duplicate navigation is ignored.
            Assert.False(mainVm.WorkspaceTabs.RecordNavigationOnActiveTab(MakeHistoryEntry("bundleA.assets", 30, "TexC", ClassIDType.Texture2D)));
            mainVm.SyncPreviewSessionNavigationFromActiveTab();

            Assert.Equal("bundleA.assets#30", tab1.AssetUniqueId);
            Assert.Equal(2, tab1.BackHistoryCount);
            Assert.Equal(0, tab1.ForwardHistoryCount);

            // Open Tab 2 with Script tab, SceneHierarchy left tab, search "player", and navigation history X -> Y.
            var tab2 = mainVm.WorkspaceTabs.OpenNewTab(MakeTabContext(
                "bundleB.assets",
                100,
                "PlayerController",
                ClassIDType.MonoScript,
                rightTab: WorkspaceRightTab.Script,
                leftTab: WorkspaceLeftTab.SceneHierarchy,
                searchQuery: "player"));

            Assert.True(mainVm.WorkspaceTabs.IsTabStripVisible);
            Assert.Equal(2, mainVm.WorkspaceTabs.TabCount);
            Assert.Same(tab2, mainVm.WorkspaceTabs.ActiveTab);
            Assert.Equal(RightPanelTab.Script, mainVm.PreviewSession.ActiveRightTab);
            Assert.Equal(WorkspaceLeftTab.SceneHierarchy, mainVm.WorkspaceLayout.SelectedLeftTab);
            Assert.Equal("player", mainVm.AssetList.SearchText);

            Assert.True(mainVm.WorkspaceTabs.RecordNavigationOnActiveTab(MakeHistoryEntry("bundleB.assets", 200, "WeaponScript", ClassIDType.MonoScript)));
            mainVm.SyncPreviewSessionNavigationFromActiveTab();
            Assert.Equal(1, tab2.BackHistoryCount);
            Assert.Equal("bundleB.assets#200", tab2.AssetUniqueId);

            // Step back on Tab 2 -> moves only Tab 2 back to PlayerController.
            Assert.True(mainVm.NavigateBackCommand.CanExecute());
            await mainVm.NavigateBackCommand.ExecuteAsync();
            Assert.Equal("bundleB.assets#100", tab2.AssetUniqueId);
            Assert.Equal(0, tab2.BackHistoryCount);
            Assert.Equal(1, tab2.ForwardHistoryCount);

            // Switch back to Tab 1 -> restores Dump tab, "tex_" search, and intact A -> B -> C history.
            Assert.True(mainVm.WorkspaceTabs.ActivateTab(tab1));
            Assert.Equal(RightPanelTab.Dump, mainVm.PreviewSession.ActiveRightTab);
            Assert.Equal(WorkspaceLeftTab.AssetList, mainVm.WorkspaceLayout.SelectedLeftTab);
            Assert.Equal("tex_", mainVm.AssetList.SearchText);
            Assert.Equal("bundleA.assets#30", tab1.AssetUniqueId);
            Assert.Equal(2, tab1.BackHistoryCount);
            Assert.Equal(0, tab1.ForwardHistoryCount);
            Assert.True(mainVm.CanNavigateBack);
            Assert.False(mainVm.CanNavigateForward);

            // Step back twice on Tab 1 and forward once -> Tab 2 remains untouched.
            await mainVm.NavigateBackCommand.ExecuteAsync();
            Assert.Equal("bundleA.assets#20", tab1.AssetUniqueId);
            await mainVm.NavigateBackCommand.ExecuteAsync();
            Assert.Equal("bundleA.assets#10", tab1.AssetUniqueId);
            Assert.False(mainVm.CanNavigateBack);
            Assert.True(mainVm.CanNavigateForward);

            await mainVm.NavigateForwardCommand.ExecuteAsync();
            Assert.Equal("bundleA.assets#20", tab1.AssetUniqueId);
            Assert.Equal(1, tab1.BackHistoryCount);
            Assert.Equal(1, tab1.ForwardHistoryCount);

            // Switch back to Tab 2 -> its forward stack still points to WeaponScript.
            Assert.True(mainVm.WorkspaceTabs.ActivateTab(tab2));
            Assert.Equal(RightPanelTab.Script, mainVm.PreviewSession.ActiveRightTab);
            Assert.Equal("player", mainVm.AssetList.SearchText);
            Assert.False(mainVm.CanNavigateBack);
            Assert.True(mainVm.CanNavigateForward);

            await mainVm.NavigateForwardCommand.ExecuteAsync();
            Assert.Equal("bundleB.assets#200", tab2.AssetUniqueId);
        }
        finally
        {
            SafeDeleteDirectory(tempDir);
        }
    }

    [Fact]
    public void TabLifecycleCommands_PinProtectionOpenOrActivateDuplicateCloseAndReopenWorkCleanly()
    {
        using var tabs = new WorkspaceTabsViewModel(store: null);

        // Single unpinned tab hides tab strip.
        var initial = tabs.ActiveTab!;
        Assert.False(tabs.IsTabStripVisible);
        Assert.False(tabs.CanCloseActiveTab);
        Assert.False(tabs.CloseActiveTab());

        // Pinning the single tab makes the tab strip visible and blocks closing.
        Assert.True(tabs.TogglePinActiveTab());
        Assert.True(initial.IsPinned);
        Assert.True(tabs.IsTabStripVisible);
        Assert.False(initial.CanClose);
        Assert.False(tabs.CloseTab(initial));

        // Unpin hides tab strip again.
        Assert.True(tabs.TogglePinActiveTab());
        Assert.False(initial.IsPinned);
        Assert.False(tabs.IsTabStripVisible);

        // OpenOrActivateTab opens new tab when absent, activates existing when present.
        var meshTab = tabs.OpenOrActivateTab(MakeTabContext("shared0.assets", 101, "CharacterMesh", ClassIDType.Mesh, WorkspaceRightTab.Preview, searchQuery: "char"));
        var matTab = tabs.OpenOrActivateTab(MakeTabContext("shared0.assets", 102, "CharacterMat", ClassIDType.Material, WorkspaceRightTab.References, searchQuery: "mat"));
        var texTab = tabs.OpenOrActivateTab(MakeTabContext("shared0.assets", 103, "CharacterAlbedo", ClassIDType.Texture2D, WorkspaceRightTab.Dump, searchQuery: "albedo"));

        Assert.Equal(4, tabs.TabCount);
        Assert.Same(texTab, tabs.ActiveTab);

        // Activating existing asset reuses existing tab without duplicating.
        var reactivatedMesh = tabs.OpenOrActivateTab(MakeTabContext("shared0.assets", 101, "CharacterMesh", ClassIDType.Mesh, WorkspaceRightTab.Preview));
        Assert.Same(meshTab, reactivatedMesh);
        Assert.Equal(4, tabs.TabCount);
        Assert.Same(meshTab, tabs.ActiveTab);

        // DuplicateActiveTab clones lightweight context with a new TabId and unpinned state.
        Assert.True(tabs.TogglePinTab(meshTab));
        Assert.Equal(0, tabs.Tabs.IndexOf(meshTab)); // Pinned tabs stay grouped at the left.
        Assert.True(meshTab.IsPinned);

        var duplicated = tabs.DuplicateActiveTab();
        Assert.NotNull(duplicated);
        Assert.NotEqual(meshTab.TabId, duplicated!.TabId);
        Assert.False(duplicated.IsPinned);
        Assert.Equal(meshTab.AssetUniqueId, duplicated.AssetUniqueId);
        Assert.Equal(meshTab.SearchQuery, duplicated.SearchQuery);
        Assert.Equal(5, tabs.TabCount);
        Assert.Same(duplicated, tabs.ActiveTab);

        // Pin protection on CloseTab, CloseTabsToRight, CloseOtherTabs.
        Assert.False(tabs.CloseTab(meshTab));
        Assert.True(tabs.TogglePinTab(matTab));
        Assert.Equal(2, tabs.PinnedTabCount);
        // Layout is now: [meshTab (pinned), matTab (pinned), duplicated, initial, texTab]
        Assert.Same(meshTab, tabs.Tabs[0]);
        Assert.Same(matTab, tabs.Tabs[1]);
        Assert.Same(duplicated, tabs.Tabs[2]);
        Assert.Same(initial, tabs.Tabs[3]);
        Assert.Same(texTab, tabs.Tabs[4]);

        // Cycling tabs wraps cleanly forward and backward.
        Assert.True(tabs.ActivateTab(tabs.Tabs[tabs.TabCount - 1]));
        Assert.True(tabs.ActivateNextTab());
        Assert.Same(tabs.Tabs[0], tabs.ActiveTab);
        Assert.True(tabs.ActivatePreviousTab());
        Assert.Same(tabs.Tabs[tabs.TabCount - 1], tabs.ActiveTab);

        // CloseTabsToRight from duplicated closes initial and texTab while preserving pinned tabs.
        var closedRight = tabs.CloseTabsToRight(duplicated.TabId);
        Assert.Equal(2, closedRight);
        Assert.Equal(3, tabs.TabCount); // meshTab (pinned), matTab (pinned), duplicated
        Assert.Equal(2, tabs.ClosedTabCount);

        // ReopenLastClosedTab restores LIFO with full context intact.
        var reopened1 = tabs.ReopenLastClosedTab();
        Assert.NotNull(reopened1);
        Assert.Equal("shared0.assets#103", reopened1!.AssetUniqueId);
        Assert.Equal(WorkspaceRightTab.Dump, reopened1.ActiveRightTab);
        Assert.Equal("albedo", reopened1.SearchQuery);
        Assert.Equal(4, tabs.TabCount);
        Assert.Equal(1, tabs.ClosedTabCount);

        // CloseOtherTabs keeps target tab + all pinned tabs and closes all other unpinned tabs.
        var closedOthers = tabs.CloseOtherTabs(reopened1.TabId);
        Assert.Equal(1, closedOthers); // Closed `duplicated`, kept pinned meshTab & matTab + reopened1
        Assert.Equal(3, tabs.TabCount);
        Assert.Contains(meshTab, tabs.Tabs);
        Assert.Contains(matTab, tabs.Tabs);
        Assert.Contains(reopened1, tabs.Tabs);

        // Explicitly unpinning allows closing previously pinned tab.
        Assert.True(tabs.TogglePinTab(matTab));
        Assert.False(matTab.IsPinned);
        Assert.True(tabs.CloseTab(matTab));
        Assert.Equal(2, tabs.TabCount);
    }

    [Fact]
    public void PerProjectPersistence_AtomicallySavesReloadsAndIsolatesMultipleProjects()
    {
        var tempDir = CreateTempDirectory("persist");
        try
        {
            var storePath = Path.Combine(tempDir, "workspace-productivity.json");
            var store = new WorkspaceProductivityStore(storePath);

            using (var vm = new WorkspaceTabsViewModel(store, initialProjectKey: "project-alpha"))
            {
                var t1 = vm.ActiveTab!;
                t1.RecordNavigation(MakeHistoryEntry("alpha0.assets", 1, "AlphaRoot", ClassIDType.GameObject));
                t1.RecordNavigation(MakeHistoryEntry("alpha0.assets", 2, "AlphaMesh", ClassIDType.Mesh));
                t1.ActiveRightTab = WorkspaceRightTab.Dump;
                t1.ActiveLeftTab = WorkspaceLeftTab.SceneHierarchy;
                t1.SearchQuery = "alpha_mesh";
                vm.TogglePinTab(t1);

                var t2 = vm.OpenNewTab(MakeTabContext("alpha1.assets", 99, "AlphaShader", ClassIDType.Shader, WorkspaceRightTab.Script, WorkspaceLeftTab.AssetClasses, "shader"));
                t2.RecordNavigation(MakeHistoryEntry("alpha1.assets", 100, "AlphaShaderV2", ClassIDType.Shader));
                vm.TryNavigateBackOnActiveTab(out _); // Leaves 1 entry in ForwardHistory!
                vm.SaveToStore();

                // Switch to project-beta and persist a separate tab session.
                vm.LoadForProject("project-beta");
                Assert.Equal(1, vm.TabCount);
                vm.OpenNewTab(MakeTabContext("beta0.assets", 500, "BetaAudio", ClassIDType.AudioClip, WorkspaceRightTab.References, WorkspaceLeftTab.AssetList, "sfx"));
                vm.SaveToStore();
            }

            // Verify zero stray temp files after atomic writes.
            Assert.Empty(Directory.GetFiles(tempDir, "*.tmp"));

            // Reload from disk using a fresh store instance.
            var reloadedStore = new WorkspaceProductivityStore(storePath);
            using var reloadedAlpha = new WorkspaceTabsViewModel(reloadedStore, initialProjectKey: "project-alpha");
            Assert.Equal(2, reloadedAlpha.TabCount);
            Assert.Equal(1, reloadedAlpha.PinnedTabCount);
            Assert.True(reloadedAlpha.Tabs[0].IsPinned);
            Assert.Equal("alpha0.assets#2", reloadedAlpha.Tabs[0].AssetUniqueId);
            Assert.Equal(WorkspaceRightTab.Dump, reloadedAlpha.Tabs[0].ActiveRightTab);
            Assert.Equal(WorkspaceLeftTab.SceneHierarchy, reloadedAlpha.Tabs[0].ActiveLeftTab);
            Assert.Equal("alpha_mesh", reloadedAlpha.Tabs[0].SearchQuery);
            Assert.Single(reloadedAlpha.Tabs[0].BackHistory);
            Assert.Equal("alpha0.assets#1", reloadedAlpha.Tabs[0].BackHistory[0].AssetUniqueId);

            Assert.Equal("alpha1.assets#99", reloadedAlpha.ActiveTab!.AssetUniqueId);
            Assert.Equal(WorkspaceRightTab.Script, reloadedAlpha.ActiveTab.ActiveRightTab);
            Assert.Single(reloadedAlpha.ActiveTab.ForwardHistory);
            Assert.Equal("alpha1.assets#100", reloadedAlpha.ActiveTab.ForwardHistory[0].AssetUniqueId);

            // Project-beta remains completely isolated.
            using var reloadedBeta = new WorkspaceTabsViewModel(reloadedStore, initialProjectKey: "project-beta");
            Assert.Equal(2, reloadedBeta.TabCount);
            Assert.Equal("beta0.assets#500", reloadedBeta.ActiveTab!.AssetUniqueId);
            Assert.Equal(WorkspaceRightTab.References, reloadedBeta.ActiveTab.ActiveRightTab);
            Assert.Equal("sfx", reloadedBeta.ActiveTab.SearchQuery);
        }
        finally
        {
            SafeDeleteDirectory(tempDir);
        }
    }

    [Fact]
    public async Task SessionRecovery_RestoresOpenTabsAndActiveTabWithoutApplyingUncommittedEdits()
    {
        var tempDir = CreateTempDirectory("recovery");
        try
        {
            var storePath = Path.Combine(tempDir, "workspace-productivity.json");
            var checkpointPath = Path.Combine(tempDir, "session-recovery.json");

            // Simulate a live session with multiple open tabs + uncommitted edits, then abrupt exit (no clean shutdown).
            var crashedStore = new WorkspaceProductivityStore(storePath);
            var crashedRecovery = new SessionRecoveryService(checkpointPath);
            string expectedActiveTabId;
            using (var crashedVm = new MainWindowViewModel(productivityStore: crashedStore, sessionRecoveryService: crashedRecovery))
            {
                crashedRecovery.BeginSession(
                    projectKey: "proj-tabs-recovery",
                    projectId: "proj-r1",
                    projectName: "RecoveryTabsProject",
                    projectRootPath: tempDir,
                    activity: WorkspaceActivityKind.Editing,
                    leftTab: WorkspaceLeftTab.AssetList,
                    rightTab: WorkspaceRightTab.Dump);

                crashedVm.WorkspaceTabs.LoadForProject("proj-tabs-recovery", raiseActivatedEvent: false);
                var first = crashedVm.WorkspaceTabs.ActiveTab!;
                first.RecordNavigation(MakeHistoryEntry("level0.assets", 11, "StageTex", ClassIDType.Texture2D));
                crashedVm.WorkspaceTabs.TogglePinTab(first);

                var second = crashedVm.WorkspaceTabs.OpenNewTab(MakeTabContext(
                    "level0.assets",
                    22,
                    "StageConfig",
                    ClassIDType.MonoBehaviour,
                    WorkspaceRightTab.Dump,
                    WorkspaceLeftTab.AssetList,
                    "config"));
                second.RecordNavigation(MakeHistoryEntry("level0.assets", 23, "StageConfigV2", ClassIDType.MonoBehaviour));
                expectedActiveTabId = second.TabId;

                crashedVm.SyncWorkspaceTabsToSessionRecovery();
                crashedRecovery.UpdateUncommittedEdits(new[]
                {
                    new UncommittedDraftDescriptor
                    {
                        AssetUniqueId = "level0.assets#23",
                        AssetName = "StageConfigV2",
                        AssetType = "MonoBehaviour",
                        SourceFile = "level0.assets",
                        PathId = 23,
                        Summary = "Unsaved parameter edit"
                    }
                });
            }

            // Next startup detects unexpected exit and restores tabs while refusing to apply uncommitted drafts.
            var nextRecovery = new SessionRecoveryService(checkpointPath);
            var nextStore = new WorkspaceProductivityStore(Path.Combine(tempDir, "fresh-store.json"));
            using var restoredVm = new MainWindowViewModel(productivityStore: nextStore, sessionRecoveryService: nextRecovery);

            Assert.True(restoredVm.SessionRecovery.CheckForPendingRecovery());
            Assert.True(restoredVm.SessionRecovery.HasUncommittedEdits);
            Assert.Equal(2, restoredVm.SessionRecovery.PendingState!.OpenTabs.Count);
            Assert.Equal(expectedActiveTabId, restoredVm.SessionRecovery.PendingState.ActiveTabId);

            var uncommittedApplied = false;
            restoredVm.SessionRecovery.RestoreWorkspaceHandlerAsync = plan =>
            {
                if (plan.UncommittedEditsApplied)
                {
                    uncommittedApplied = true;
                }

                restoredVm.RestoreWorkspaceTabsFromRecoveryState(restoredVm.SessionRecovery.PendingState, persist: true);
                return Task.CompletedTask;
            };

            await restoredVm.SessionRecovery.RestoreWorkspaceSessionCommand.ExecuteAsync();

            Assert.True(restoredVm.SessionRecovery.LastRestoreSucceeded);
            Assert.False(restoredVm.SessionRecovery.LastRestoreAppliedUncommittedEdits);
            Assert.False(uncommittedApplied);
            Assert.Equal(2, restoredVm.WorkspaceTabs.TabCount);
            Assert.Equal(expectedActiveTabId, restoredVm.WorkspaceTabs.ActiveTabId);
            Assert.True(restoredVm.WorkspaceTabs.Tabs[0].IsPinned);
            Assert.Equal("level0.assets#11", restoredVm.WorkspaceTabs.Tabs[0].AssetUniqueId);
            Assert.Equal("level0.assets#23", restoredVm.WorkspaceTabs.ActiveTab!.AssetUniqueId);
            Assert.Equal(WorkspaceRightTab.Dump, restoredVm.WorkspaceTabs.ActiveTab.ActiveRightTab);
            Assert.Equal("config", restoredVm.WorkspaceTabs.ActiveTab.SearchQuery);
            Assert.Single(restoredVm.WorkspaceTabs.ActiveTab.BackHistory);
            Assert.Equal("level0.assets#22", restoredVm.WorkspaceTabs.ActiveTab.BackHistory[0].AssetUniqueId);
        }
        finally
        {
            SafeDeleteDirectory(tempDir);
        }
    }

    [Fact]
    public void KeyboardShortcuts_TabBindingsAreConflictFreeAndCoexistWithTaskCenter()
    {
        var registry = new KeyboardShortcutRegistry();

        Assert.Empty(registry.FindConflicts());

        // All 5 tab gestures map cleanly and never conflict with Ctrl+Shift+T (Task Center).
        Assert.Equal("Ctrl+Shift+T", registry.GetGesture(KeyboardShortcutActions.ToggleTaskCenter));
        Assert.Equal("Ctrl+T", registry.GetGesture(KeyboardShortcutActions.NewWorkspaceTab));
        Assert.Equal("Ctrl+W", registry.GetGesture(KeyboardShortcutActions.CloseActiveWorkspaceTab));
        Assert.Equal("Ctrl+Tab", registry.GetGesture(KeyboardShortcutActions.NextWorkspaceTab));
        Assert.Equal("Ctrl+Shift+Tab", registry.GetGesture(KeyboardShortcutActions.PreviousWorkspaceTab));
        Assert.Equal("Ctrl+Alt+T", registry.GetGesture(KeyboardShortcutActions.ReopenClosedWorkspaceTab));

        Assert.Equal(KeyboardShortcutActions.ToggleTaskCenter, registry.ResolvePrimaryActionForGesture(
            MainWindow.FormatKeyEventGesture(Key.T, KeyModifiers.Control | KeyModifiers.Shift)));
        Assert.Equal(KeyboardShortcutActions.NewWorkspaceTab, registry.ResolvePrimaryActionForGesture(
            MainWindow.FormatKeyEventGesture(Key.T, KeyModifiers.Control)));
        Assert.Equal(KeyboardShortcutActions.CloseActiveWorkspaceTab, registry.ResolvePrimaryActionForGesture(
            MainWindow.FormatKeyEventGesture(Key.W, KeyModifiers.Control)));
        Assert.Equal(KeyboardShortcutActions.NextWorkspaceTab, registry.ResolvePrimaryActionForGesture(
            MainWindow.FormatKeyEventGesture(Key.Tab, KeyModifiers.Control)));
        Assert.Equal(KeyboardShortcutActions.PreviousWorkspaceTab, registry.ResolvePrimaryActionForGesture(
            MainWindow.FormatKeyEventGesture(Key.Tab, KeyModifiers.Control | KeyModifiers.Shift)));
        Assert.Equal(KeyboardShortcutActions.ReopenClosedWorkspaceTab, registry.ResolvePrimaryActionForGesture(
            MainWindow.FormatKeyEventGesture(Key.T, KeyModifiers.Control | KeyModifiers.Alt)));
    }

    [Fact]
    public void StressTest_OverOneThousandTabsHaveZeroArtificialCapAndStayMemoryLess()
    {
        // 1. Reflection proof of memory-less invariant: tab DTOs and ViewModels never store heavy asset/bitmap/mesh/GPU types.
        var forbiddenTypes = new[]
        {
            "AssetItem",
            "Texture2D",
            "Mesh",
            "Sprite",
            "Bitmap",
            "WriteableBitmap",
            "SerializedFile",
            "AssetHandle",
            "GameObject",
            "Scene3DPreviewSnapshot"
        };

        foreach (var type in new[] { typeof(WorkspaceTabContext), typeof(WorkspaceTabScene3DState), typeof(WorkspaceTabHistoryEntry), typeof(WorkspaceTabItemViewModel), typeof(WorkspaceTabsViewModel) })
        {
            foreach (var field in type.GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static))
            {
                var fieldNamespace = field.FieldType.Namespace ?? string.Empty;
                var fieldTypeName = field.FieldType.FullName ?? field.FieldType.Name;
                Assert.False(
                    string.Equals(fieldNamespace, "Avalonia", StringComparison.Ordinal)
                    || fieldNamespace.StartsWith("Avalonia.", StringComparison.Ordinal),
                    $"Field '{type.Name}.{field.Name}' must not reference Avalonia type '{fieldTypeName}'.");
                Assert.DoesNotContain("OpenTK", fieldTypeName, StringComparison.Ordinal);
                foreach (var forbidden in forbiddenTypes)
                {
                    Assert.DoesNotContain(forbidden, fieldTypeName, StringComparison.Ordinal);
                }
            }
        }

        // 2. Open 1,200 tabs cleanly (proving zero artificial cap on open tabs AND closed-tab history).
        const int tabCount = 1_200;
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        var heapBefore = GC.GetTotalMemory(forceFullCollection: true);

        using var tabs = new WorkspaceTabsViewModel(store: null);
        for (var i = 1; i < tabCount; i++)
        {
            tabs.OpenNewTab(MakeTabContext(
                $"bundle_{i % 16}.assets",
                i,
                $"Asset_{i}",
                (i & 1) == 0 ? ClassIDType.Texture2D : ClassIDType.Mesh,
                (WorkspaceRightTab)(i % 4),
                (WorkspaceLeftTab)(i % 3),
                $"q_{i % 32}"));
        }

        Assert.Equal(tabCount, tabs.TabCount);
        Assert.True(tabs.IsTabStripVisible);

        // Verify heap delta for 1,200 open tabs remains compact (well under 8 KB per tab, actually ~1 KB/tab).
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        var heapAfter = GC.GetTotalMemory(forceFullCollection: true);
        var heapDeltaBytes = Math.Max(0L, heapAfter - heapBefore);
        var bytesPerTab = heapDeltaBytes / (double)tabCount;
        Assert.True(bytesPerTab < 8192.0, $"Expected compact memory-less tab footprint (< 8 KB/tab), observed {bytesPerTab:F1} B/tab ({heapDeltaBytes:N0} bytes total).");

        // Close 1,100 tabs and prove closed-tab history has zero artificial cap and reopens all 1,100 cleanly.
        const int toClose = 1_100;
        for (var i = 0; i < toClose; i++)
        {
            Assert.True(tabs.CloseActiveTab());
        }

        Assert.Equal(tabCount - toClose, tabs.TabCount);
        Assert.Equal(toClose, tabs.ClosedTabCount);

        for (var i = 0; i < toClose; i++)
        {
            Assert.NotNull(tabs.ReopenLastClosedTab());
        }

        Assert.Equal(tabCount, tabs.TabCount);
        Assert.Equal(0, tabs.ClosedTabCount);
    }

    [Fact]
    public void PureMvvmAccessibilityAndLocalizationParity_StayStrictForWorkspaceTabs()
    {
        var repoRoot = LocateRepositoryRoot();

        // 1. Localization 1:1 parity + live culture switch.
        var localization = new LocalizationService("en-US");
        var enKeys = new HashSet<string>(localization.GetRegisteredKeys("en-US"), StringComparer.Ordinal);
        var ptKeys = new HashSet<string>(localization.GetRegisteredKeys("pt-BR"), StringComparer.Ordinal);
        Assert.True(enKeys.SetEquals(ptKeys), "en-US and pt-BR localization keys must remain in exact 1:1 parity.");

        var requiredTabKeys = new[]
        {
            "WorkspaceTabs.NewTab",
            "WorkspaceTabs.DuplicateTab",
            "WorkspaceTabs.OpenInNewTab",
            "WorkspaceTabs.CloseTab",
            "WorkspaceTabs.CloseOtherTabs",
            "WorkspaceTabs.CloseTabsToRight",
            "WorkspaceTabs.PinTab",
            "WorkspaceTabs.UnpinTab",
            "WorkspaceTabs.TogglePinTab",
            "WorkspaceTabs.NextTab",
            "WorkspaceTabs.PreviousTab",
            "WorkspaceTabs.ReopenClosedTab",
            "A11y.WorkspaceTabStrip",
            "A11y.NewWorkspaceTabButton",
            "A11y.CloseWorkspaceTabButton"
        };

        foreach (var key in requiredTabKeys)
        {
            Assert.Contains(key, enKeys);
            Assert.Contains(key, ptKeys);
            Assert.False(string.IsNullOrWhiteSpace(localization.GetString(key, "en-US")));
            Assert.False(string.IsNullOrWhiteSpace(localization.GetString(key, "pt-BR")));
        }

        using var tabs = new WorkspaceTabsViewModel(store: null, localization: localization);
        Assert.Equal("New Tab", tabs.ActiveTab!.DisplayTitle);
        Assert.Equal("Pin Tab", tabs.ActiveTab.PinActionLabel);

        localization.SetCulture("pt-BR");
        Assert.Equal("Nova Aba", tabs.ActiveTab.DisplayTitle);
        Assert.Equal("Fixar Aba", tabs.ActiveTab.PinActionLabel);

        // 2. MainWindow.axaml Pure-MVVM & Accessibility landmarks check.
        var axaml = File.ReadAllText(Path.Combine(repoRoot, "AssetStudio.Avalonia", "MainWindow.axaml"));
        Assert.False(AxamlClickAttributeRegex.IsMatch(axaml), "MainWindow.axaml must contain zero Click= attributes.");
        Assert.DoesNotContain("x:Name=\"WorkspaceActivityBar\"", axaml, StringComparison.Ordinal);

        var requiredMarkers = new[]
        {
            "x:Name=\"WorkspaceTabsStripBorder\"",
            "IsVisible=\"{Binding WorkspaceTabs.IsTabStripVisible}\"",
            "x:Name=\"WorkspaceTabsListBox\"",
            "x:Name=\"WorkspaceTabsNewTabButton\"",
            "x:Name=\"workspaceOpenSelectedInNewTabMenuItem\"",
            "x:Name=\"workspaceNewTabMenuItem\"",
            "x:Name=\"openInNewTabContextMenuItem\"",
            "AutomationProperties.Name=\"{Binding Localization.A11yWorkspaceTabStrip}\"",
            "AutomationProperties.Name=\"{Binding Localization.A11yNewWorkspaceTabButton}\""
        };

        foreach (var marker in requiredMarkers)
        {
            Assert.Contains(marker, axaml, StringComparison.Ordinal);
        }

        // 3. Zero Avalonia imports in pure DTO/store/ViewModel files.
        var pureFiles = new[]
        {
            Path.Combine(repoRoot, "AssetStudio.ProjectStorage", "WorkspaceTabModels.cs"),
            Path.Combine(repoRoot, "AssetStudio.ProjectStorage", "SessionRecoveryModels.cs"),
            Path.Combine(repoRoot, "AssetStudio.ProjectStorage", "WorkspaceProductivityStore.cs"),
            Path.Combine(repoRoot, "AssetStudio.Avalonia", "ViewModels", "WorkspaceTabsViewModel.cs")
        };

        foreach (var file in pureFiles)
        {
            Assert.True(File.Exists(file), $"Expected file missing: {file}");
            Assert.False(AvaloniaUsingRegex.IsMatch(File.ReadAllText(file)), $"Pure file must not import Avalonia: {Path.GetFileName(file)}");
        }
    }

    [Fact]
    public void Benchmarks_WorkspaceTabs_RecordRealTimingsUnderGitignoredScratch()
    {
        var tempDir = CreateTempDirectory("bench");
        try
        {
            const int openCount = 1_000;
            const int switchCount = 10_000;
            const int persistReloadCycles = 500;

            // Warmup
            using (var warmup = new WorkspaceTabsViewModel(store: null))
            {
                for (var i = 0; i < 16; i++)
                {
                    warmup.OpenNewTab(MakeTabContext("warm.assets", i + 1, $"Warm_{i}", ClassIDType.Texture2D));
                }

                for (var i = 0; i < 64; i++)
                {
                    warmup.ActivateNextTab();
                }
            }

            // 1. 1,000 tab opens + heap footprint measurement
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            var heapBefore = GC.GetTotalMemory(forceFullCollection: true);

            double openTotalMs;
            double switchTotalMs;
            long heapDeltaBytes;
            using (var tabs = new WorkspaceTabsViewModel(store: null))
            {
                var openSw = Stopwatch.StartNew();
                for (var i = 0; i < openCount; i++)
                {
                    tabs.OpenNewTab(MakeTabContext(
                        $"bundle_{i % 8}.assets",
                        i + 1,
                        $"Asset_{i}",
                        ClassIDType.Texture2D,
                        (WorkspaceRightTab)(i % 4),
                        (WorkspaceLeftTab)(i % 3),
                        $"filter_{i % 16}"));
                }

                openSw.Stop();
                openTotalMs = openSw.Elapsed.TotalMilliseconds;
                Assert.Equal(openCount + 1, tabs.TabCount);

                GC.Collect();
                GC.WaitForPendingFinalizers();
                GC.Collect();
                heapDeltaBytes = Math.Max(0L, GC.GetTotalMemory(forceFullCollection: true) - heapBefore);

                // 2. 10,000 tab switches (O(1) active switch)
                var switchSw = Stopwatch.StartNew();
                for (var i = 0; i < switchCount; i++)
                {
                    if ((i & 1) == 0)
                    {
                        tabs.ActivateNextTab();
                    }
                    else
                    {
                        tabs.ActivatePreviousTab();
                    }
                }

                switchSw.Stop();
                switchTotalMs = switchSw.Elapsed.TotalMilliseconds;
            }

            // 3. 500 atomic persist/reload cycles
            var storePath = Path.Combine(tempDir, "bench-workspace-tabs.json");
            var store = new WorkspaceProductivityStore(storePath);
            var sampleContexts = Enumerable.Range(1, 12)
                .Select(i => MakeTabContext(
                    $"pack_{i % 4}.assets",
                    i * 10,
                    $"TabAsset_{i}",
                    ClassIDType.Mesh,
                    (WorkspaceRightTab)(i % 4),
                    WorkspaceLeftTab.AssetList,
                    $"search_{i}",
                    isPinned: i <= 2))
                .ToList();

            // Warmup store I/O
            store.SaveProjectWorkspaceTabsState("bench-project", sampleContexts, sampleContexts[0].TabId);
            store.Reload();

            var persistSw = Stopwatch.StartNew();
            for (var i = 0; i < persistReloadCycles; i++)
            {
                var activeId = sampleContexts[i % sampleContexts.Count].TabId;
                store.SaveProjectWorkspaceTabsState("bench-project", sampleContexts, activeId);
                store.Reload();
                var reloaded = store.GetProjectWorkspaceTabsState("bench-project");
                Assert.Equal(sampleContexts.Count, reloaded.Tabs.Count);
            }

            persistSw.Stop();
            var persistTotalMs = persistSw.Elapsed.TotalMilliseconds;
            Assert.Empty(Directory.GetFiles(tempDir, "*.tmp"));

            var repoRoot = LocateRepositoryRoot();
            var benchDir = Path.Combine(repoRoot, "scratch", "benchmarks", "workspace-tabs");
            Directory.CreateDirectory(benchDir);
            var benchPath = Path.Combine(benchDir, "benchmarks.json");

            var payload = new
            {
                generatedUtc = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture),
                runtime = RuntimeInformation.FrameworkDescription,
                benchmarks = new
                {
                    tabOpens = new
                    {
                        count = openCount,
                        totalElapsedMs = Math.Round(openTotalMs, 3),
                        avgOpenMs = Math.Round(openTotalMs / openCount, 4),
                        opensPerSecond = openTotalMs > 0 ? Math.Round(openCount / (openTotalMs / 1000.0), 0) : 0.0,
                        managedHeapDeltaBytes = heapDeltaBytes,
                        avgBytesPerTab = Math.Round(heapDeltaBytes / (double)openCount, 1)
                    },
                    tabSwitches = new
                    {
                        count = switchCount,
                        totalElapsedMs = Math.Round(switchTotalMs, 3),
                        avgSwitchUs = Math.Round((switchTotalMs * 1000.0) / switchCount, 3),
                        switchesPerSecond = switchTotalMs > 0 ? Math.Round(switchCount / (switchTotalMs / 1000.0), 0) : 0.0
                    },
                    atomicPersistReloadCycles = new
                    {
                        cycles = persistReloadCycles,
                        tabsPerCycle = sampleContexts.Count,
                        totalElapsedMs = Math.Round(persistTotalMs, 3),
                        avgCycleMs = Math.Round(persistTotalMs / persistReloadCycles, 4)
                    }
                }
            };

            File.WriteAllText(benchPath, JsonSerializer.Serialize(payload, new JsonSerializerOptions { WriteIndented = true }));
            Assert.True(File.Exists(benchPath));
        }
        finally
        {
            SafeDeleteDirectory(tempDir);
        }
    }

    private static WorkspaceTabScene3DState MakeScene3DState(
        string sceneTitle,
        string serializedFileName,
        string cacheKey,
        float posX,
        float posY,
        float posZ,
        float yaw,
        float pitch,
        bool entireScene = true,
        long targetNodePathId = 0,
        string targetNodeName = "",
        bool walkMode = false,
        bool shaderView = true,
        uint visibleLayerMask = uint.MaxValue)
    {
        return new WorkspaceTabScene3DState
        {
            SceneTitle = sceneTitle,
            SceneSerializedFileName = serializedFileName,
            SceneSourcePath = $"/projects/demo/{serializedFileName}",
            SceneCacheKey = cacheKey,
            TargetNodeName = string.IsNullOrWhiteSpace(targetNodeName) ? sceneTitle : targetNodeName,
            TargetNodePathId = targetNodePathId,
            EntireScene = entireScene,
            HasCameraPose = true,
            CameraPosX = posX,
            CameraPosY = posY,
            CameraPosZ = posZ,
            CameraYaw = yaw,
            CameraPitch = pitch,
            CameraMoveSpeed = 14.5,
            IsFreeCameraEnabled = !walkMode,
            IsWalkModeEnabled = walkMode,
            IsThirdPersonWalkCamera = true,
            SelectedCameraLabel = string.Empty,
            IsShaderViewEnabled = shaderView,
            SelectedDisplayModeIndex = 2,
            UseSceneLights = true,
            ShowRenderers = true,
            ShowColliders = true,
            ShowTriggers = false,
            ShowInactiveObjects = true,
            VisibleLayerMask = visibleLayerMask,
            SelectedMeshDebugModeIndex = 1,
            ShowVolumeOverlay = true,
            ShowCameraOverlay = false,
            ShowLightOverlay = true
        };
    }

    [Fact]
    public void Scene3DTab_OpeningNewTabAndSwitchingBack_PreservesSceneTitleTargetCameraPoseAndViewSettings()
    {
        var tempDir = CreateTempDirectory("scene3d-newtab");
        try
        {
            var store = new WorkspaceProductivityStore(Path.Combine(tempDir, "workspace-productivity.json"));
            using var tabs = new WorkspaceTabsViewModel(store, initialProjectKey: "proj-scene3d");

            var tab1 = tabs.ActiveTab!;
            Assert.Equal("New Tab", tab1.DisplayTitle);
            Assert.Equal(WorkspaceTabContentKind.Empty, tab1.ContentKind);

            // Open a Scene 3D in Tab 1 with explicit camera pose & view settings.
            var sceneState = MakeScene3DState(
                sceneTitle: "Stage_L4",
                serializedFileName: "level4",
                cacheKey: "path:Assets/Scenes/Stage_L4.unity|orig:abcd1234",
                posX: 12.5f,
                posY: 4.25f,
                posZ: -28.75f,
                yaw: 1.35f,
                pitch: -0.42f,
                entireScene: true,
                targetNodePathId: 0,
                walkMode: true,
                shaderView: true,
                visibleLayerMask: 0x0000_00F5u);

            Assert.True(tabs.ApplyScene3DContext(sceneState, "Stage_L4", "Scene 3D"));

            // Tab 1 title must immediately reflect the scene name, never staying "New Tab".
            Assert.Equal(WorkspaceTabContentKind.Scene3D, tab1.ContentKind);
            Assert.True(tab1.HasScene3D);
            Assert.True(tab1.HasContent);
            Assert.Equal("Stage_L4", tab1.DisplayTitle);
            Assert.Equal("Scene 3D", tab1.Subtitle);

            // Simulate user opening a New Tab (+ / Ctrl+T) while Scene 3D is open in Tab 1.
            var tab2 = tabs.OpenNewTab();
            Assert.Equal(2, tabs.TabCount);
            Assert.True(tabs.IsTabStripVisible);
            Assert.Same(tab2, tabs.ActiveTab);
            Assert.Equal(WorkspaceTabContentKind.Empty, tab2.ContentKind);

            // Tab 1 MUST NOT be closed or wiped when Tab 2 opens.
            Assert.Contains(tab1, tabs.Tabs);
            Assert.Equal(WorkspaceTabContentKind.Scene3D, tab1.ContentKind);
            Assert.Equal("Stage_L4", tab1.DisplayTitle);
            Assert.NotNull(tab1.Scene3DState);

            // Switch back to Tab 1 and verify exact Scene 3D metadata, camera pose, and view settings remain intact.
            Assert.True(tabs.ActivateTab(tab1));
            Assert.Same(tab1, tabs.ActiveTab);
            var restored = tab1.Scene3DState!;
            Assert.Equal("Stage_L4", restored.SceneTitle);
            Assert.Equal("path:Assets/Scenes/Stage_L4.unity|orig:abcd1234", restored.SceneCacheKey);
            Assert.Equal(0L, restored.TargetNodePathId);
            Assert.True(restored.EntireScene);
            Assert.True(restored.HasCameraPose);
            Assert.Equal(12.5f, restored.CameraPosX);
            Assert.Equal(4.25f, restored.CameraPosY);
            Assert.Equal(-28.75f, restored.CameraPosZ);
            Assert.Equal(1.35f, restored.CameraYaw);
            Assert.Equal(-0.42f, restored.CameraPitch);
            Assert.True(restored.IsWalkModeEnabled);
            Assert.True(restored.IsShaderViewEnabled);
            Assert.Equal(0x0000_00F5u, restored.VisibleLayerMask);
        }
        finally
        {
            SafeDeleteDirectory(tempDir);
        }
    }

    [Fact]
    public void SwitchingBetweenMultipleScene3DTabsAndAssetTabs_KeepsEveryTabIndependent()
    {
        var tempDir = CreateTempDirectory("multi-scene3d");
        try
        {
            var store = new WorkspaceProductivityStore(Path.Combine(tempDir, "workspace-productivity.json"));
            using var tabs = new WorkspaceTabsViewModel(store, initialProjectKey: "proj-multi-scene");

            // Tab 1: Scene A (full scene, walk mode off, camera pose A).
            var tabSceneA = tabs.ActiveTab!;
            var stateA = MakeScene3DState(
                sceneTitle: "Scene_Alpha",
                serializedFileName: "level0",
                cacheKey: "path:Assets/Scenes/Scene_Alpha.unity",
                posX: 1.0f,
                posY: 2.0f,
                posZ: 3.0f,
                yaw: 0.25f,
                pitch: -0.10f,
                entireScene: true,
                walkMode: false,
                shaderView: true,
                visibleLayerMask: 0x0000_000Fu);
            Assert.True(tabs.ApplyScene3DContext(stateA, "Scene_Alpha", "Scene 3D"));

            // Tab 2: Scene B (subtree target, walk mode on, camera pose B).
            var stateB = MakeScene3DState(
                sceneTitle: "BossArena_Root",
                serializedFileName: "level7",
                cacheKey: "path:Assets/Scenes/Scene_Beta.unity",
                posX: -40.0f,
                posY: 18.5f,
                posZ: 92.25f,
                yaw: -2.1f,
                pitch: 0.35f,
                entireScene: false,
                targetNodePathId: 778899L,
                targetNodeName: "BossArena_Root",
                walkMode: true,
                shaderView: false,
                visibleLayerMask: 0x0000_0033u);
            var tabSceneB = tabs.OpenNewTab(new WorkspaceTabContext
            {
                ContentKind = WorkspaceTabContentKind.Scene3D,
                Title = "BossArena_Root",
                Subtitle = "Subtree 3D",
                Scene3DState = stateB,
                ActiveLeftTab = WorkspaceLeftTab.SceneHierarchy,
                ActiveRightTab = WorkspaceRightTab.Preview
            });

            // Tab 3: Asset tab (Texture2D in Dump tab).
            var tabAsset = tabs.OpenNewTab(MakeTabContext(
                "shared0.assets",
                404,
                "HeroDiffuse",
                ClassIDType.Texture2D,
                rightTab: WorkspaceRightTab.Dump,
                leftTab: WorkspaceLeftTab.AssetList,
                searchQuery: "hero"));

            Assert.Equal(3, tabs.TabCount);

            // Cycle Scene A <-> Scene B <-> Asset Tab and verify complete isolation.
            Assert.True(tabs.ActivateTab(tabSceneA));
            Assert.Equal(WorkspaceTabContentKind.Scene3D, tabSceneA.ContentKind);
            Assert.Equal("Scene_Alpha", tabSceneA.DisplayTitle);
            Assert.Equal(1.0f, tabSceneA.Scene3DState!.CameraPosX);
            Assert.False(tabSceneA.Scene3DState.IsWalkModeEnabled);
            Assert.Equal(0x0000_000Fu, tabSceneA.Scene3DState.VisibleLayerMask);

            Assert.True(tabs.ActivateTab(tabSceneB));
            Assert.Equal(WorkspaceTabContentKind.Scene3D, tabSceneB.ContentKind);
            Assert.Equal("BossArena_Root", tabSceneB.DisplayTitle);
            Assert.False(tabSceneB.Scene3DState!.EntireScene);
            Assert.Equal(778899L, tabSceneB.Scene3DState.TargetNodePathId);
            Assert.Equal(-40.0f, tabSceneB.Scene3DState.CameraPosX);
            Assert.True(tabSceneB.Scene3DState.IsWalkModeEnabled);
            Assert.Equal(0x0000_0033u, tabSceneB.Scene3DState.VisibleLayerMask);

            Assert.True(tabs.ActivateTab(tabAsset));
            Assert.Equal(WorkspaceTabContentKind.Asset, tabAsset.ContentKind);
            Assert.Equal("shared0.assets#404", tabAsset.AssetUniqueId);
            Assert.Equal(WorkspaceRightTab.Dump, tabAsset.ActiveRightTab);
            Assert.Equal("hero", tabAsset.SearchQuery);
            Assert.Null(tabAsset.Scene3DState);

            // OpenOrActivateTab with Scene A's target reactivates Scene A instead of duplicating it.
            var reactivated = tabs.OpenOrActivateTab(new WorkspaceTabContext
            {
                ContentKind = WorkspaceTabContentKind.Scene3D,
                Title = "Scene_Alpha",
                Scene3DState = stateA
            });
            Assert.Same(tabSceneA, reactivated);
            Assert.Equal(3, tabs.TabCount);
        }
        finally
        {
            SafeDeleteDirectory(tempDir);
        }
    }

    [Fact]
    public void SceneHierarchyNodeTab_PreservesNodeIdentityAndSwitchesCleanly()
    {
        using var tabs = new WorkspaceTabsViewModel(store: null);

        var hierarchyTab = tabs.ActiveTab!;
        Assert.True(tabs.ApplySceneHierarchyNodeContext(
            nodeName: "PlayerSpawnPoint",
            pathId: 90125L,
            serializedFileName: "level2",
            sceneName: "TownSquare",
            hierarchyViewMode: "Scenes"));

        Assert.Equal(WorkspaceTabContentKind.SceneHierarchyNode, hierarchyTab.ContentKind);
        Assert.True(hierarchyTab.HasSceneHierarchyNode);
        Assert.True(hierarchyTab.HasContent);
        Assert.False(hierarchyTab.HasAsset);
        Assert.False(hierarchyTab.HasScene3D);
        Assert.Equal("PlayerSpawnPoint", hierarchyTab.DisplayTitle);
        Assert.Equal("PlayerSpawnPoint", hierarchyTab.HierarchyNodeName);
        Assert.Equal(90125L, hierarchyTab.HierarchyNodePathId);
        Assert.Equal("level2", hierarchyTab.HierarchySceneFileName);
        Assert.Equal("Scenes", hierarchyTab.HierarchyViewMode);
        Assert.Equal(WorkspaceLeftTab.SceneHierarchy, hierarchyTab.ActiveLeftTab);

        var assetTab = tabs.OpenNewTab(MakeTabContext("shared1.assets", 55, "SwordMesh", ClassIDType.Mesh));
        Assert.Equal(WorkspaceTabContentKind.Asset, assetTab.ContentKind);

        Assert.True(tabs.ActivateTab(hierarchyTab));
        Assert.Equal(WorkspaceTabContentKind.SceneHierarchyNode, hierarchyTab.ContentKind);
        Assert.Equal("PlayerSpawnPoint", hierarchyTab.HierarchyNodeName);
        Assert.Equal(90125L, hierarchyTab.HierarchyNodePathId);
        Assert.Equal("level2", hierarchyTab.HierarchySceneFileName);

        // ClearContent returns the tab cleanly to Empty.
        Assert.True(tabs.ClearContent());
        Assert.Equal(WorkspaceTabContentKind.Empty, hierarchyTab.ContentKind);
        Assert.False(hierarchyTab.HasContent);
        Assert.Equal("New Tab", hierarchyTab.DisplayTitle);
    }

    [Fact]
    public void MixedTabContextsPersistenceRoundTrip_PreservesScene3DCameraPoseAssetAndHierarchyTabsAcrossReload()
    {
        var tempDir = CreateTempDirectory("mixed-roundtrip");
        try
        {
            var storePath = Path.Combine(tempDir, "workspace-productivity.json");
            const string projectKey = "proj-mixed-persistence";

            string sceneTabId;
            string assetTabId;
            string hierarchyTabId;

            var store = new WorkspaceProductivityStore(storePath);
            using (var vm = new WorkspaceTabsViewModel(store, initialProjectKey: projectKey))
            {
                // Tab 1: Single Scene 3D tab -> verify SaveToStore persists even with TabCount == 1 when HasContent is true.
                var sceneTab = vm.ActiveTab!;
                sceneTabId = sceneTab.TabId;
                var sceneState = MakeScene3DState(
                    sceneTitle: "Harbor_Night",
                    serializedFileName: "level9",
                    cacheKey: "path:Assets/Scenes/Harbor_Night.unity|orig:99aa00ff",
                    posX: -14.75f,
                    posY: 8.5f,
                    posZ: 63.125f,
                    yaw: 2.75f,
                    pitch: -0.33f,
                    entireScene: false,
                    targetNodePathId: 54321L,
                    targetNodeName: "Lighthouse",
                    walkMode: true,
                    shaderView: true,
                    visibleLayerMask: 0x00FF_00AAu);
                sceneTab.ApplyScene3DContext(sceneState, "Harbor_Night", "Scene 3D");
                vm.SaveToStore();

                // Verify single Scene 3D tab persisted immediately.
                var singleCheckStore = new WorkspaceProductivityStore(storePath);
                var singleState = singleCheckStore.GetProjectWorkspaceTabsState(projectKey);
                Assert.Single(singleState.Tabs);
                Assert.Equal(WorkspaceTabContentKind.Scene3D, singleState.Tabs[0].ContentKind);

                // Tab 2: Asset tab.
                var assetTab = vm.OpenNewTab(MakeTabContext(
                    "resources.assets",
                    321,
                    "OceanShader",
                    ClassIDType.Shader,
                    rightTab: WorkspaceRightTab.Script,
                    leftTab: WorkspaceLeftTab.AssetList,
                    searchQuery: "ocean"));
                assetTabId = assetTab.TabId;

                // Tab 3: Scene Hierarchy node tab.
                var hierarchyTab = vm.OpenNewTab();
                hierarchyTabId = hierarchyTab.TabId;
                vm.ApplySceneHierarchyNodeContext("DockCrane", 88442L, "level9", "Harbor_Night", "Scenes");

                // Re-activate Scene 3D tab before saving & closing.
                vm.ActivateTab(sceneTab);
                vm.SaveToStore();
            }

            Assert.Empty(Directory.GetFiles(tempDir, "*.tmp"));

            // Reload from disk using a fresh store + fresh ViewModel.
            var reloadedStore = new WorkspaceProductivityStore(storePath);
            using var reloaded = new WorkspaceTabsViewModel(reloadedStore, initialProjectKey: projectKey);

            Assert.Equal(3, reloaded.TabCount);
            Assert.Equal(sceneTabId, reloaded.ActiveTabId);

            var reloadedScene = reloaded.FindTabById(sceneTabId);
            Assert.NotNull(reloadedScene);
            Assert.Equal(WorkspaceTabContentKind.Scene3D, reloadedScene!.ContentKind);
            Assert.Equal("Harbor_Night", reloadedScene.DisplayTitle);
            Assert.Equal("Scene 3D", reloadedScene.Subtitle);
            Assert.NotNull(reloadedScene.Scene3DState);
            var s = reloadedScene.Scene3DState!;
            Assert.Equal("Harbor_Night", s.SceneTitle);
            Assert.Equal("level9", s.SceneSerializedFileName);
            Assert.Equal("path:Assets/Scenes/Harbor_Night.unity|orig:99aa00ff", s.SceneCacheKey);
            Assert.Equal("Lighthouse", s.TargetNodeName);
            Assert.Equal(54321L, s.TargetNodePathId);
            Assert.False(s.EntireScene);
            Assert.True(s.HasCameraPose);
            Assert.Equal(-14.75f, s.CameraPosX);
            Assert.Equal(8.5f, s.CameraPosY);
            Assert.Equal(63.125f, s.CameraPosZ);
            Assert.Equal(2.75f, s.CameraYaw);
            Assert.Equal(-0.33f, s.CameraPitch);
            Assert.Equal(14.5, s.CameraMoveSpeed);
            Assert.True(s.IsWalkModeEnabled);
            Assert.True(s.IsThirdPersonWalkCamera);
            Assert.True(s.IsShaderViewEnabled);
            Assert.Equal(2, s.SelectedDisplayModeIndex);
            Assert.True(s.ShowColliders);
            Assert.False(s.ShowTriggers);
            Assert.True(s.ShowInactiveObjects);
            Assert.Equal(0x00FF_00AAu, s.VisibleLayerMask);
            Assert.Equal(1, s.SelectedMeshDebugModeIndex);
            Assert.True(s.ShowVolumeOverlay);
            Assert.True(s.ShowLightOverlay);

            var reloadedAsset = reloaded.FindTabById(assetTabId);
            Assert.NotNull(reloadedAsset);
            Assert.Equal(WorkspaceTabContentKind.Asset, reloadedAsset!.ContentKind);
            Assert.Equal("resources.assets#321", reloadedAsset.AssetUniqueId);
            Assert.Equal(WorkspaceRightTab.Script, reloadedAsset.ActiveRightTab);
            Assert.Equal("ocean", reloadedAsset.SearchQuery);

            var reloadedHierarchy = reloaded.FindTabById(hierarchyTabId);
            Assert.NotNull(reloadedHierarchy);
            Assert.Equal(WorkspaceTabContentKind.SceneHierarchyNode, reloadedHierarchy!.ContentKind);
            Assert.Equal("DockCrane", reloadedHierarchy.DisplayTitle);
            Assert.Equal("DockCrane", reloadedHierarchy.HierarchyNodeName);
            Assert.Equal(88442L, reloadedHierarchy.HierarchyNodePathId);
            Assert.Equal("level9", reloadedHierarchy.HierarchySceneFileName);
            Assert.Equal("Scenes", reloadedHierarchy.HierarchyViewMode);
        }
        finally
        {
            SafeDeleteDirectory(tempDir);
        }
    }

    [Fact]
    public void MemoryLessInvariant_Scene3DTabDtosAndViewModelsHoldZeroHeavyOrGpuReferences()
    {
        var forbiddenSubstrings = new[]
        {
            "Scene3DPreviewSnapshot",
            "Bitmap",
            "WriteableBitmap",
            "Mesh",
            "Texture2D",
            "AssetItem",
            "Sprite",
            "SerializedFile",
            "AssetHandle",
            "GameObject",
            "OpenTK"
        };

        var inspectedTypes = new[]
        {
            typeof(WorkspaceTabContext),
            typeof(WorkspaceTabScene3DState),
            typeof(WorkspaceTabHistoryEntry),
            typeof(WorkspaceTabItemViewModel),
            typeof(WorkspaceTabsViewModel)
        };

        void AssertTypeIsMemoryLess(Type memberType, string ownerName, string memberName)
        {
            var ns = memberType.Namespace ?? string.Empty;
            var fullName = memberType.FullName ?? memberType.Name;
            Assert.False(
                string.Equals(ns, "Avalonia", StringComparison.Ordinal)
                || ns.StartsWith("Avalonia.", StringComparison.Ordinal),
                $"Member '{ownerName}.{memberName}' must not reference Avalonia UI type '{fullName}'.");

            foreach (var forbidden in forbiddenSubstrings)
            {
                Assert.DoesNotContain(forbidden, fullName, StringComparison.Ordinal);
            }

            if (memberType.IsGenericType)
            {
                foreach (var arg in memberType.GetGenericArguments())
                {
                    AssertTypeIsMemoryLess(arg, ownerName, memberName);
                }
            }
        }

        foreach (var type in inspectedTypes)
        {
            foreach (var field in type.GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static))
            {
                AssertTypeIsMemoryLess(field.FieldType, type.Name, field.Name);
            }

            foreach (var prop in type.GetProperties(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static))
            {
                AssertTypeIsMemoryLess(prop.PropertyType, type.Name, prop.Name);
            }
        }
    }
}

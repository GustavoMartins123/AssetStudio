#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Threading.Tasks;
using AssetStudio.Avalonia;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.ViewModels;
using AssetStudio.Editing;
using Xunit;

namespace AssetStudio.Tests
{
    using Matrix4x4 = System.Numerics.Matrix4x4;
    using Quaternion = System.Numerics.Quaternion;
    using Vector3 = System.Numerics.Vector3;

    public sealed class Scene3DSessionEditsAndUndoTests
    {
        private sealed class CountingEdit : IUndoableEdit
        {
            public CountingEdit(string name, List<string> log, bool mergeable = false)
            {
                Description = name;
                _log = log;
                _mergeable = mergeable;
            }

            private readonly List<string> _log;
            private readonly bool _mergeable;

            public string Description { get; }

            public int MergedCount { get; private set; }

            public void Undo() => _log.Add("undo:" + Description);

            public void Redo() => _log.Add("redo:" + Description);

            public bool TryMerge(IUndoableEdit next)
            {
                if (!_mergeable || next is not CountingEdit)
                {
                    return false;
                }

                MergedCount++;
                return true;
            }
        }

        private static Scene3DTransformEditState State(float x, bool active = true, int layer = 0)
            => new(new Vector3(x, 0f, 0f), Quaternion.Identity, Vector3.One, active, layer);

        private static Scene3DTransformSessionEdit AddTransform(Scene3DSessionEditStore store, long goPathId = 10, string file = "level0")
            => store.GetOrAddTransform(
                "Crate",
                file,
                goPathId,
                goPathId + 1,
                "game/" + file,
                file,
                Matrix4x4.Identity,
                State(0f));

        [Fact]
        public void UndoRedoHistory_DefaultsToFiftyStepsAndDropsTheOldest()
        {
            var log = new List<string>();
            var history = new UndoRedoHistory();
            Assert.Equal(50, UndoRedoHistory.DefaultCapacity);
            Assert.Equal(50, history.Capacity);

            for (int i = 0; i < 60; i++)
            {
                history.Record(new CountingEdit("e" + i, log));
                history.BreakMerge();
            }

            Assert.Equal(50, history.UndoCount);
            while (history.Undo())
            {
            }

            Assert.Equal(50, log.Count);
            Assert.Equal("undo:e59", log[0]);
            Assert.Equal("undo:e10", log[^1]);
            Assert.Equal(50, history.RedoCount);
        }

        [Fact]
        public void UndoRedoHistory_RedoReplaysAndNewEditClearsRedo()
        {
            var log = new List<string>();
            var history = new UndoRedoHistory(capacity: 5);
            history.Record(new CountingEdit("a", log));
            history.BreakMerge();
            history.Record(new CountingEdit("b", log));

            Assert.True(history.Undo());
            Assert.Equal("b", history.NextRedoDescription);
            Assert.True(history.Redo());
            Assert.Equal(new[] { "undo:b", "redo:b" }, log);

            Assert.True(history.Undo());
            history.Record(new CountingEdit("c", log));
            Assert.False(history.CanRedo);
            Assert.Equal("c", history.NextUndoDescription);
        }

        [Fact]
        public void UndoRedoHistory_MergesOnlyUntilUndoOrBreak()
        {
            var log = new List<string>();
            var history = new UndoRedoHistory();
            var first = new CountingEdit("drag", log, mergeable: true);
            history.Record(first);
            history.Record(new CountingEdit("drag", log, mergeable: true));
            Assert.Equal(1, history.UndoCount);
            Assert.Equal(1, first.MergedCount);

            history.BreakMerge();
            history.Record(new CountingEdit("drag", log, mergeable: true));
            Assert.Equal(2, history.UndoCount);

            history.Undo();
            history.Record(new CountingEdit("drag", log, mergeable: true));
            Assert.Equal(2, history.UndoCount);
            Assert.Equal(1, first.MergedCount);
        }

        [Fact]
        public void UndoRedoHistory_RemoveWhereDropsMatchingStepsFromBothStacks()
        {
            var log = new List<string>();
            var history = new UndoRedoHistory();
            history.Record(new CountingEdit("keep", log));
            history.BreakMerge();
            history.Record(new CountingEdit("drop", log));
            history.BreakMerge();
            history.Record(new CountingEdit("drop", log));
            history.Undo();

            int removed = history.RemoveWhere(e => e.Description == "drop");

            Assert.Equal(2, removed);
            Assert.Equal(1, history.UndoCount);
            Assert.Equal(0, history.RedoCount);
            Assert.Equal("keep", history.NextUndoDescription);
        }

        [Fact]
        public void SessionStore_TransformCommitsAreUndoableAndCountAsPending()
        {
            long now = 0;
            var store = new Scene3DSessionEditStore(clockMilliseconds: () => now);
            var edit = AddTransform(store);
            var applied = new List<(Scene3DTransformSessionEdit Edit, bool FromHistory)>();
            store.TransformStateApplied += (e, fromHistory) => applied.Add((e, fromHistory));

            Assert.Equal(0, store.PendingCount);
            Assert.False(store.CommitTransformState(edit, State(0f)));

            Assert.True(store.CommitTransformState(edit, State(2f)));
            Assert.Equal(1, store.PendingCount);
            Assert.True(store.HasPendingEdits);

            now += 5000;
            Assert.True(store.CommitTransformState(edit, State(5f, active: false)));
            Assert.Equal(2, store.History.UndoCount);

            Assert.True(store.History.Undo());
            Assert.Equal(2f, edit.Current.LocalPosition.X);
            Assert.True(edit.Current.IsActive);
            Assert.True(applied[^1].FromHistory);

            Assert.True(store.History.Undo());
            Assert.Equal(0f, edit.Current.LocalPosition.X);
            Assert.Equal(0, store.PendingCount);

            Assert.True(store.History.Redo());
            Assert.Equal(2f, edit.Current.LocalPosition.X);
            Assert.Equal(1, store.PendingCount);
        }

        [Fact]
        public void SessionStore_ContinuousTransformChangesInsideMergeWindowBecomeOneStep()
        {
            long now = 0;
            var store = new Scene3DSessionEditStore(clockMilliseconds: () => now);
            var edit = AddTransform(store);

            for (int i = 1; i <= 20; i++)
            {
                now += 30;
                store.CommitTransformState(edit, State(i * 0.5f));
            }

            Assert.Equal(1, store.History.UndoCount);
            store.History.Undo();
            Assert.Equal(0f, edit.Current.LocalPosition.X);
            store.History.Redo();
            Assert.Equal(10f, edit.Current.LocalPosition.X);

            now += Scene3DSessionEditStore.MergeWindowMilliseconds + 1;
            store.CommitTransformState(edit, State(11f));
            Assert.Equal(2, store.History.UndoCount);
        }

        [Fact]
        public void SessionStore_UndoAcrossDifferentObjectsRestoresEachOne()
        {
            var store = new Scene3DSessionEditStore(clockMilliseconds: () => 0);
            var a = AddTransform(store, goPathId: 10);
            var b = AddTransform(store, goPathId: 20);

            store.CommitTransformState(a, State(1f));
            store.CommitTransformState(b, State(3f));
            Assert.Equal(2, store.History.UndoCount);
            Assert.Equal(2, store.PendingCount);

            store.History.Undo();
            Assert.Equal(1f, a.Current.LocalPosition.X);
            Assert.Equal(0f, b.Current.LocalPosition.X);
            Assert.Equal(1, store.PendingCount);
        }

        [Fact]
        public void SessionTransformEdit_BuildsOnlyChangedSpecsAndWorldMatrix()
        {
            var store = new Scene3DSessionEditStore();
            var edit = AddTransform(store);
            Assert.Null(edit.BuildTransformSpec());
            Assert.Null(edit.BuildGameObjectSpec());

            store.CommitTransformState(edit, new Scene3DTransformEditState(
                new Vector3(1f, 2f, 3f),
                Quaternion.Identity,
                Vector3.One,
                IsActive: false,
                Layer: 0));

            var trSpec = edit.BuildTransformSpec();
            Assert.NotNull(trSpec);
            Assert.Equal(new AssetStudio.Vector3(1f, 2f, 3f), trSpec!.LocalPosition);
            Assert.Null(trSpec.LocalRotation);
            Assert.Null(trSpec.LocalScale);

            var goSpec = edit.BuildGameObjectSpec();
            Assert.NotNull(goSpec);
            Assert.False(goSpec!.IsActive);
            Assert.Null(goSpec.Layer);

            var world = edit.ComputeWorldMatrixRH();
            Assert.Equal(new Vector3(-1f, 2f, 3f), world.Translation);
        }

        [Fact]
        public void SessionStore_RemoveTransformDropsItsHistoryOnly()
        {
            var store = new Scene3DSessionEditStore(clockMilliseconds: () => 0);
            var a = AddTransform(store, goPathId: 10);
            var b = AddTransform(store, goPathId: 20);
            store.CommitTransformState(a, State(1f));
            store.CommitTransformState(b, State(2f));

            store.RemoveTransform(a);

            Assert.False(store.TryGetTransform(a.Key, out _));
            Assert.Equal(1, store.History.UndoCount);
            Assert.Equal(1, store.PendingCount);
            store.Clear();
            Assert.Equal(0, store.PendingCount);
            Assert.False(store.History.CanUndo);
        }

        [Fact]
        public void SessionStore_MaterialStateIgnoresUnchangedSpecsButKeepsNewPreview()
        {
            var store = new Scene3DSessionEditStore(clockMilliseconds: () => 0);
            var item = new AssetItem(new AssetHandle { PathID = 42, Name = "Mat" }, 0);
            var edit = store.GetOrAddMaterial("Mat", "sharedassets0.assets", 42, "game/sharedassets0.assets", item, null);

            var specA = new MaterialEditSpec { Floats = new Dictionary<string, float> { ["_Glossiness"] = 0.25f } };
            var specACopy = new MaterialEditSpec { Floats = new Dictionary<string, float> { ["_Glossiness"] = 0.25f } };
            var overrideA = new MaterialLivePreviewOverride { MaterialSourceFileName = "sharedassets0.assets", MaterialPathId = 42 };
            var overrideB = new MaterialLivePreviewOverride { MaterialSourceFileName = "sharedassets0.assets", MaterialPathId = 42 };

            Assert.False(store.CommitMaterialState(edit, Scene3DMaterialEditState.Empty));
            Assert.True(store.CommitMaterialState(edit, new Scene3DMaterialEditState(specA, Array.Empty<MaterialPendingLocalTextureEdit>(), overrideA)));
            Assert.Equal(1, store.PendingCount);

            Assert.False(store.CommitMaterialState(edit, new Scene3DMaterialEditState(specACopy, Array.Empty<MaterialPendingLocalTextureEdit>(), overrideB)));
            Assert.Equal(1, store.History.UndoCount);
            Assert.Same(overrideB, edit.Current.LiveOverride);

            store.History.Undo();
            Assert.True(edit.Current.IsEmpty);
            Assert.Equal(0, store.PendingCount);
        }

        [Fact]
        public void EditKey_IgnoresFolderAndCase()
        {
            Assert.Equal(
                Scene3DEditKey.Create("C/Game/Data/Level0", 5),
                Scene3DEditKey.Create("level0", 5));
            Assert.NotEqual(
                Scene3DEditKey.Create("level0", 5),
                Scene3DEditKey.Create("level0", 6));
        }

        [Fact]
        public void TransformOverrideLookup_FindsTheOverrideForEachMovedObject()
        {
            var moved = new Scene3DRenderItem { GameObjectPathId = 7, SourceFileName = "level0" };
            var other = new Scene3DRenderItem { GameObjectPathId = 9, SourceFileName = "level0" };
            var untouched = new Scene3DRenderItem { GameObjectPathId = 11, SourceFileName = "level0" };
            var overrides = new[]
            {
                new Scene3DLiveTransformOverride("level0", 7, Matrix4x4.CreateTranslation(1f, 0f, 0f), true),
                new Scene3DLiveTransformOverride("level0", 9, Matrix4x4.CreateTranslation(2f, 0f, 0f), false)
            };

            Assert.Equal(1f, MeshPreviewControl.FindTransformOverrideForItem(moved, overrides)!.WorldMatrix.Translation.X);
            Assert.False(MeshPreviewControl.FindTransformOverrideForItem(other, overrides)!.IsActive);
            Assert.Null(MeshPreviewControl.FindTransformOverrideForItem(untouched, overrides));
        }

        [Fact]
        public void RayPicker_UsesMovedPositionWhenOverrideIsGiven()
        {
            var item = new Scene3DRenderItem
            {
                Index = 0,
                GameObjectPathId = 7,
                WorldMatrix = Matrix4x4.Identity,
                WorldMin = new Vector3(-1f, -1f, -1f),
                WorldMax = new Vector3(1f, 1f, 1f)
            };
            var snapshot = new Scene3DPreviewSnapshot { Items = new[] { item } };
            var origin = new Vector3(10f, 0f, -10f);
            var dir = Vector3.UnitZ;

            Assert.Null(Scene3DRayPicker.PickClosestItem(origin, dir, snapshot));

            var hit = Scene3DRayPicker.PickClosestItem(
                origin,
                dir,
                snapshot,
                worldMatrixOverride: _ => Matrix4x4.CreateTranslation(10f, 0f, 0f));

            Assert.NotNull(hit);
            Assert.Same(item, hit!.Item);
            Assert.Equal(9f, hit.Distance, 3);
        }

        [Fact]
        public void Scene3DPreviewViewModel_QueueButtonFollowsPendingCount()
        {
            var vm = new Scene3DPreviewViewModel();
            int requested = 0;
            vm.QueueAllEditsRequested += () => requested++;

            Assert.False(vm.HasPendingEdits);
            Assert.False(vm.QueueAllEditsCommand.CanExecute(null));

            vm.PendingEditCount = 1;
            Assert.True(vm.HasPendingEdits);
            Assert.Equal("Queue 1 edit", vm.PendingEditsButtonText);

            vm.PendingEditCount = 3;
            Assert.Equal("Queue 3 edits", vm.PendingEditsButtonText);
            vm.QueueAllEditsCommand.Execute(null);
            Assert.Equal(1, requested);
        }

        [Fact]
        public async Task Scene3DPreviewViewModel_CloseWaitsForLeaveGuard()
        {
            var vm = new Scene3DPreviewViewModel { IsSceneModeActive = true };
            int exits = 0;
            vm.ExitSceneModeRequested += () => exits++;

            var decision = new TaskCompletionSource<bool>();
            vm.LeaveSceneGuardAsync = () => decision.Task;
            vm.ExitSceneModeCommand.Execute(null);
            Assert.True(vm.IsSceneModeActive);
            decision.SetResult(false);
            await Task.Yield();
            Assert.True(vm.IsSceneModeActive);
            Assert.Equal(0, exits);

            vm.LeaveSceneGuardAsync = () => Task.FromResult(true);
            vm.ExitSceneModeCommand.Execute(null);
            await Task.Yield();
            Assert.False(vm.IsSceneModeActive);
            Assert.Equal(1, exits);
        }

        [Fact]
        public void OpeningScene3D_HidesTheAnimationPlayerLeftFromAnimationClipPreview()
        {
            var source = File.ReadAllText(Path.Combine(FindRepoRoot(), "AssetStudio.Avalonia", "MainWindow.GuiExtensions.cs"));
            int start = source.IndexOf("internal async Task PreviewSceneHierarchyNodeIn3DAsync", StringComparison.Ordinal);
            int load = source.IndexOf("ViewModel.Scene3DPreview.BeginLoading(", start, StringComparison.Ordinal);
            Assert.True(start >= 0 && load > start);

            var opening = source[start..load];
            Assert.Contains("HideAnimationPlayback();", opening, StringComparison.Ordinal);
            Assert.Contains("Stop2DAnimation();", opening, StringComparison.Ordinal);
            Assert.Contains("GLPreviewControl.StopAnimation();", opening, StringComparison.Ordinal);
        }

        [Fact]
        public void PickingAnotherObject_RetargetsTheOpenTransformEditor()
        {
            var root = FindRepoRoot();
            var picking = File.ReadAllText(Path.Combine(root, "AssetStudio.Avalonia", "Services", "Scene3D", "Scene3DInteractionCoordinator.cs"));
            int start = picking.IndexOf("public void HandleObjectPicked", StringComparison.Ordinal);
            int end = picking.IndexOf("public async Task HydratePickedItemMaterialSummaryAsync", start, StringComparison.Ordinal);
            Assert.True(start >= 0 && end > start);
            Assert.Contains("RetargetOpenTransformEditor(hit.Item);", picking[start..end], StringComparison.Ordinal);

            var session = File.ReadAllText(Path.Combine(root, "AssetStudio.Avalonia", "MainWindow.Scene3DSessionEdits.cs"));
            int retarget = session.IndexOf("private void RetargetOpenTransformEditor", StringComparison.Ordinal);
            Assert.True(retarget >= 0);
            var retargetBody = session[retarget..session.IndexOf("_ = EditScene3DTransformAsync(item);", retarget, StringComparison.Ordinal)];
            Assert.Contains("_dockedTransformEditorVm", retargetBody, StringComparison.Ordinal);
            Assert.Contains("IsTransformGizmoDragging", retargetBody, StringComparison.Ordinal);

            var docked = File.ReadAllText(Path.Combine(root, "AssetStudio.Avalonia", "MainWindow.DockedEditors.cs"));
            Assert.Contains("int requestVersion = ++_scene3DTransformEditRequestVersion;", docked, StringComparison.Ordinal);
            Assert.Contains("requestVersion != _scene3DTransformEditRequestVersion", docked, StringComparison.Ordinal);
        }

        private static string FindRepoRoot()
        {
            var dir = AppContext.BaseDirectory;
            for (var i = 0; i < 8 && !string.IsNullOrEmpty(dir); i++)
            {
                if (File.Exists(Path.Combine(dir, "AssetStudio.sln")))
                {
                    return dir;
                }
                dir = Directory.GetParent(dir)?.FullName ?? string.Empty;
            }

            throw new DirectoryNotFoundException("Could not locate AssetStudio.sln.");
        }
    }
}

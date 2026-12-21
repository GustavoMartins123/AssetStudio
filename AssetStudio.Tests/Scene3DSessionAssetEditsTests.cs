#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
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

    public sealed class Scene3DSessionAssetEditsTests
    {
        private static AssetItem Item(long pathId, string name) => new(new AssetHandle { PathID = pathId, Name = name }, 0);

        private static Scene3DTransformEditState State(float x)
            => new(new Vector3(x, 0f, 0f), Quaternion.Identity, Vector3.One, true, 0);

        [Fact]
        public void SnapshotUndoTracker_RecordsOnlyRealChangesAndRestoresBothWays()
        {
            long now = 0;
            var history = new UndoRedoHistory();
            var applied = new List<string?>();
            string? current = null;
            var tracker = new SnapshotUndoTracker<string?>(
                history,
                "Texture",
                current,
                static (a, b) => string.Equals(a, b, StringComparison.Ordinal),
                state =>
                {
                    applied.Add(state);
                    current = state;
                },
                mergeWindowMilliseconds: 800,
                clockMilliseconds: () => now);

            Assert.False(tracker.Observe(null));
            Assert.True(tracker.Observe("a.png"));
            now += 5000;
            Assert.True(tracker.Observe("b.png"));
            Assert.Equal(2, history.UndoCount);

            history.Undo();
            Assert.Equal("a.png", current);
            Assert.False(tracker.Observe(current));
            history.Undo();
            Assert.Null(current);
            history.Redo();
            history.Redo();
            Assert.Equal("b.png", current);
            Assert.Equal(new string?[] { "a.png", null, "a.png", "b.png" }, applied);
        }

        [Fact]
        public void SnapshotUndoTracker_MergesFastChangesIntoOneStep()
        {
            long now = 0;
            var history = new UndoRedoHistory();
            int current = 0;
            var tracker = new SnapshotUndoTracker<int>(history, "Field", 0, static (a, b) => a == b, s => current = s, clockMilliseconds: () => now);

            for (int i = 1; i <= 5; i++)
            {
                now += 100;
                tracker.Observe(i);
            }

            Assert.Equal(1, history.UndoCount);
            history.Undo();
            Assert.Equal(0, current);
        }

        [Fact]
        public void SessionStore_AssetEditsAreUndoableAndCounted()
        {
            var store = new Scene3DSessionEditStore(clockMilliseconds: () => 0);
            var texture = store.GetOrAddAsset(Scene3DAssetEditKind.Texture2D, "Wall", "sharedassets0.assets", 5, "game/sharedassets0.assets", "sharedassets0.assets", Item(5, "Wall"));
            var script = store.GetOrAddAsset(Scene3DAssetEditKind.MonoBehaviour, "Door", "level0", 9, "game/level0", "level0", Item(9, "Door"));
            Assert.Same(texture, store.GetOrAddAsset(Scene3DAssetEditKind.Texture2D, "Wall", "SharedAssets0.assets", 5, "x", null, Item(5, "Wall")));
            Assert.Equal(0, store.PendingCount);

            Assert.True(store.CommitAssetState(texture, new Scene3DTextureEditState("new.png", 4, 4, null, true)));
            Assert.False(store.CommitAssetState(texture, new Scene3DTextureEditState("NEW.png", 4, 4, new byte[] { 1 }, true)));
            Assert.True(store.CommitAssetState(script, new Scene3DMonoBehaviourEditState(new[] { new MonoBehaviourFieldPatch("speed", "2") })));
            Assert.Equal(2, store.PendingCount);

            store.History.Undo();
            Assert.True(script.Current.IsEmpty);
            store.History.Undo();
            Assert.True(texture.Current.IsEmpty);
            Assert.Equal(0, store.PendingCount);
            store.History.Redo();
            Assert.Equal("new.png", ((Scene3DTextureEditState)texture.Current).ReplacementFilePath);
        }

        [Fact]
        public void SessionStore_QueuedEntriesStayVisibleButStopCountingAsPending()
        {
            var store = new Scene3DSessionEditStore(clockMilliseconds: () => 0);
            var edit = store.GetOrAddTransform("Crate", "level0", 10, 11, "game/level0", "level0", Matrix4x4.Identity, State(0f));
            store.CommitTransformState(edit, State(2f));
            Assert.Equal(1, store.PendingCount);

            store.MarkQueued(edit, new[] { "id-1" });
            store.CompleteQueueRound();

            Assert.True(edit.IsQueued);
            Assert.False(edit.IsPending);
            Assert.True(edit.IsModified);
            Assert.Equal(0, store.PendingCount);
            Assert.Equal(1, store.QueuedCount);
            Assert.False(store.History.CanUndo);
            Assert.Equal(new[] { "id-1" }, edit.QueuedBatchItemIds);

            store.CommitTransformState(edit, State(3f));
            Assert.True(edit.IsPending);
            Assert.False(edit.IsQueued);
            Assert.Equal(1, store.PendingCount);
            Assert.Equal(0, store.QueuedCount);

            store.History.Undo();
            Assert.True(edit.IsQueued);
            Assert.Equal(0, store.PendingCount);
        }

        [Fact]
        public void SessionStore_LateTexturePreviewIsKeptAfterUndoAndRedo()
        {
            var store = new Scene3DSessionEditStore(clockMilliseconds: () => 0);
            var material = store.GetOrAddMaterial("Mat", "level0", 42, "game/level0", Item(42, "Mat"), null);
            var spec = new MaterialEditSpec { Floats = new Dictionary<string, float> { ["_Glossiness"] = 0.5f } };
            var local = new[] { new MaterialPendingLocalTextureEdit("_MainTex", 0, 7, "Albedo", null, null, "new.png", 4, 4) };
            var early = new MaterialLivePreviewOverride { MaterialSourceFileName = "level0", MaterialPathId = 42 };
            var late = new MaterialLivePreviewOverride { MaterialSourceFileName = "level0", MaterialPathId = 42 };

            store.CommitMaterialState(material, new Scene3DMaterialEditState(spec, local, early));
            store.CommitMaterialState(material, new Scene3DMaterialEditState(spec, local, late));
            Assert.Same(late, material.Current.LiveOverride);

            store.History.Undo();
            Assert.True(material.Current.IsEmpty);
            store.History.Redo();
            Assert.Same(late, material.Current.LiveOverride);
        }

        [Fact]
        public void MeshReplacementGeometry_BuildsOnlyTheRequestedSubMeshes()
        {
            var spec = new MeshReplacementSpec
            {
                Name = "Door",
                VertexCount = 4,
                Positions = new float[] { 1f, 0f, 0f, 0f, 1f, 0f, 0f, 0f, 1f, 1f, 1f, 1f },
                Indices = new uint[] { 0, 1, 2, 1, 2, 3 },
                SubMeshes = new[]
                {
                    new SubMeshReplacementSpec(0, 3, 0, 4, default, default),
                    new SubMeshReplacementSpec(3, 3, 0, 4, default, default)
                }
            };

            var first = Scene3DMeshReplacementGeometry.BuildForSubMeshRange(spec, 0, 1);
            var second = Scene3DMeshReplacementGeometry.BuildForSubMeshRange(spec, 1, 1);
            var all = Scene3DMeshReplacementGeometry.BuildForSubMeshRange(spec, 0, 0);
            var missing = Scene3DMeshReplacementGeometry.BuildForSubMeshRange(spec, 5, 1);

            Assert.Equal(new[] { 0, 2, 1 }, first.Indices);
            Assert.Equal(new[] { 1, 3, 2 }, second.Indices);
            Assert.Equal(6, all.Indices.Length);
            Assert.False(missing.IsValid);
            Assert.Equal(-1f, first.InterleavedPosNormUv[0]);
        }

        [Fact]
        public void EditHistoryViewModel_FollowsTheAttachedHistory()
        {
            var vm = new EditHistoryViewModel();
            var messages = new List<string>();
            vm.Applied += messages.Add;
            Assert.False(vm.IsAvailable);
            Assert.False(vm.UndoCommand.CanExecute(null));

            var store = new Scene3DSessionEditStore(clockMilliseconds: () => 0);
            var edit = store.GetOrAddTransform("Crate", "level0", 10, 11, "game/level0", "level0", Matrix4x4.Identity, State(0f));
            vm.Attach(store.History);
            Assert.True(vm.IsAvailable);
            Assert.False(vm.CanUndo);

            store.CommitTransformState(edit, State(1f));
            Assert.True(vm.CanUndo);
            Assert.Contains("Crate", vm.UndoToolTip, StringComparison.Ordinal);

            vm.UndoCommand.Execute(null);
            Assert.Equal(0f, edit.Current.LocalPosition.X);
            Assert.True(vm.CanRedo);
            vm.RedoCommand.Execute(null);
            Assert.Equal(1f, edit.Current.LocalPosition.X);
            Assert.StartsWith("Undo:", messages[0], StringComparison.Ordinal);
            Assert.StartsWith("Redo:", messages[1], StringComparison.Ordinal);

            vm.Attach(null);
            Assert.False(vm.IsAvailable);
            Assert.False(vm.CanUndo);
        }

        [Fact]
        public void Scene3DPreviewViewModel_ExposesQueuedCountBadgeAndScriptChoices()
        {
            var vm = new Scene3DPreviewViewModel();
            vm.QueuedEditCount = 2;
            Assert.True(vm.HasQueuedEdits);
            Assert.Equal("2 in queue", vm.QueuedEditsText);

            vm.SelectedItemEditBadge = "In Batch Queue";
            Assert.True(vm.HasSelectedItemEditBadge);

            Scene3DScriptChoice? picked = null;
            vm.ScriptChoiceSelected += c => picked = c;
            var choices = new[] { new Scene3DScriptChoice("DoorLogic", "level0", 3), new Scene3DScriptChoice("Sound", "level0", 4) };
            vm.SetScriptChoices(choices);
            Assert.True(vm.HasScriptChoices);
            vm.SelectedScriptChoice = choices[1];
            Assert.Same(choices[1], picked);
            Assert.Equal("Sound", choices[1].ToString());

            vm.SetScriptChoices(Array.Empty<Scene3DScriptChoice>());
            Assert.False(vm.HasScriptChoices);
            Assert.Null(vm.SelectedScriptChoice);
        }

        [Fact]
        public void Scene3DPreviewViewModel_EditButtonsFollowTheSelectedObject()
        {
            var vm = new Scene3DPreviewViewModel();
            Scene3DRenderItem? meshRequest = null;
            Scene3DRenderItem? textureRequest = null;
            Scene3DRenderItem? scriptRequest = null;
            vm.EditMeshRequested += i => meshRequest = i;
            vm.EditTextureRequested += i => textureRequest = i;
            vm.EditScriptRequested += i => scriptRequest = i;

            var item = new Scene3DRenderItem { GameObjectPathId = 7, MeshPathId = 8, MeshSourceFileName = "level0", TextureIndex = 0 };
            vm.SelectItem(item);
            Assert.True(vm.EditSelectedMeshCommand.CanExecute(null));
            Assert.True(vm.EditSelectedTextureCommand.CanExecute(null));
            Assert.True(vm.EditSelectedScriptCommand.CanExecute(null));
            vm.EditSelectedMeshCommand.Execute(null);
            vm.EditSelectedTextureCommand.Execute(null);
            vm.EditSelectedScriptCommand.Execute(null);
            Assert.Same(item, meshRequest);
            Assert.Same(item, textureRequest);
            Assert.Same(item, scriptRequest);

            vm.SelectItem(new Scene3DRenderItem { GameObjectPathId = 9, IsCollider = true, TextureIndex = 0 });
            Assert.False(vm.EditSelectedMeshCommand.CanExecute(null));
            Assert.False(vm.EditSelectedTextureCommand.CanExecute(null));
        }

        [Fact]
        public void MonoBehaviourEditor_RaisesEditsChangedAndRestoresPatches()
        {
            var vm = new MonoBehaviourEditorViewModel(
                "Door",
                "DoorLogic",
                3,
                new MonoBehaviourFieldExtractionResult(
                    new[]
                    {
                        new MonoBehaviourExtractedField("speed", "int", "5", false),
                        new MonoBehaviourExtractedField("locked", "bool", "False", true)
                    },
                    0,
                    false));
            int changes = 0;
            vm.EditsChanged += () => changes++;

            vm.Fields[0].CurrentValueText = "7";
            Assert.Equal(1, changes);
            var patches = vm.BuildPatches();
            Assert.Single(patches);

            vm.ResetAll();
            Assert.Empty(vm.BuildPatches());
            vm.ApplyPatches(patches);
            Assert.Equal("7", vm.Fields[0].CurrentValueText);
            Assert.True(changes >= 3);
        }

        [Fact]
        public void SceneEditors_RouteThroughTheSessionAndShowUndoButtons()
        {
            var root = FindRepoRoot();
            string Read(params string[] parts) => File.ReadAllText(Path.Combine(new[] { root, "AssetStudio.Avalonia" }.Concat(parts).ToArray()));

            var picking = Read("Services", "Scene3D", "Scene3DInteractionCoordinator.cs");
            Assert.Contains("RetargetOpenMaterialEditor(hit.Item);", picking, StringComparison.Ordinal);
            Assert.Contains("requestVersion != _host.CurrentMaterialEditRequestVersion", picking, StringComparison.Ordinal);

            var docked = Read("MainWindow.DockedEditors.cs");
            Assert.Equal(2, CountOccurrences(docked, "if (TryHandleScene3DSessionAssetChange(vm))"));
            Assert.Contains("Scene3DAssetEditKind.Texture2D", docked, StringComparison.Ordinal);
            Assert.Contains("Scene3DAssetEditKind.Mesh", docked, StringComparison.Ordinal);
            Assert.Contains("Scene3DAssetEditKind.MonoBehaviour", docked, StringComparison.Ordinal);

            var axaml = Read("MainWindow.axaml");
            Assert.Equal(2, CountOccurrences(axaml, "Command=\"{Binding EditHistory.UndoCommand}\""));
            Assert.Equal(2, CountOccurrences(axaml, "Command=\"{Binding EditHistory.RedoCommand}\""));
            Assert.Contains("Scene3DPreview.EditSelectedMeshCommand", axaml, StringComparison.Ordinal);
            Assert.Contains("Scene3DPreview.EditSelectedTextureCommand", axaml, StringComparison.Ordinal);
            Assert.Contains("Scene3DPreview.EditSelectedScriptCommand", axaml, StringComparison.Ordinal);
            Assert.Contains("Scene3DPreview.QueuedEditsText", axaml, StringComparison.Ordinal);
        }

        private static int CountOccurrences(string text, string value)
        {
            int count = 0;
            int index = 0;
            while ((index = text.IndexOf(value, index, StringComparison.Ordinal)) >= 0)
            {
                count++;
                index += value.Length;
            }
            return count;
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

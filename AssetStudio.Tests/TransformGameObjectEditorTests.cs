#nullable enable
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.ViewModels;
using AssetStudio.Editing;
using Xunit;
using NumMatrix4x4 = System.Numerics.Matrix4x4;
using NumQuaternion = System.Numerics.Quaternion;
using NumVector3 = System.Numerics.Vector3;

namespace AssetStudio.Tests;

public sealed class TransformGameObjectEditorTests
{
    [Fact]
    public void PatchTransformBytes_RoundTripsPositionNormalizedRotationScaleAndPreservesTrailingBytes()
    {
        byte[] trailingSentinel = { 0x11, 0x22, 0x33, 0x44, 0x55, 0x66, 0x77, 0x88 };
        byte[] origTransformBytes = EncodeTransformObject(
            gameObjectFileId: 0,
            gameObjectPathId: 100,
            rotation: new Quaternion(0f, 0f, 0f, 1f),
            position: new Vector3(1f, 2f, 3f),
            scale: new Vector3(1f, 1f, 1f),
            children: new[] { (0, 201L), (0, 202L) },
            father: (0, 50L),
            extraTrailingBytes: trailingSentinel);

        byte[] fileBytes = BuildSyntheticSceneSerializedFile(new[]
        {
            (PathId: 200L, ClassId: (int)ClassIDType.Transform, Bytes: origTransformBytes)
        });

        using var am = new AssetsManager();
        using var ms = new MemoryStream(fileBytes, writable: false);
        using var fr = FileReader.OpenPlain("scene.assets", ms);
        var sf = new SerializedFile(fr, am);
        var objInfo = sf.ObjectInfoDic[200L];

        // Non-unit quaternion (0, 2, 0, 2) must normalize to (0, sqrt(2)/2, 0, sqrt(2)/2).
        var spec = new TransformEditSpec
        {
            LocalRotation = new Quaternion(0f, 2f, 0f, 2f),
            LocalPosition = new Vector3(-4.5f, 12.25f, 8.75f),
            LocalScale = new Vector3(2f, 0.5f, 3.25f)
        };

        byte[] patchedBytes = TransformGameObjectEditor.PatchTransformBytes(origTransformBytes, sf, objInfo, spec);
        Assert.Equal(origTransformBytes.Length, patchedBytes.Length);

        // Trailing bytes (m_Children + m_Father + sentinel) must be byte-for-byte identical.
        const int headerAndCoreBytes = 12 + 40; // m_GameObject PPtr (12) + rot(16) + pos(12) + scale(12)
        Assert.Equal(origTransformBytes.AsSpan(headerAndCoreBytes).ToArray(), patchedBytes.AsSpan(headerAndCoreBytes).ToArray());

        // Parse patched Transform via AssetStudio's real Transform reader.
        using var checkMs = new MemoryStream(patchedBytes, writable: false);
        using var checkFr = FileReader.OpenPlain("patched.assets", checkMs);
        checkFr.Endian = EndianType.LittleEndian;
        var patchedInfo = new ObjectInfo
        {
            byteStart = 0,
            byteSize = (uint)patchedBytes.Length,
            classID = (int)ClassIDType.Transform,
            m_PathID = 200L
        };
        var parsed = new Transform(new ObjectReader(checkFr, sf, patchedInfo));

        float expectedComp = MathF.Sqrt(0.5f);
        Assert.Equal(0, parsed.m_GameObject.m_FileID);
        Assert.Equal(100L, parsed.m_GameObject.m_PathID);
        Assert.Equal(0f, parsed.m_LocalRotation.X, precision: 6);
        Assert.Equal(expectedComp, parsed.m_LocalRotation.Y, precision: 6);
        Assert.Equal(0f, parsed.m_LocalRotation.Z, precision: 6);
        Assert.Equal(expectedComp, parsed.m_LocalRotation.W, precision: 6);
        Assert.Equal(new Vector3(-4.5f, 12.25f, 8.75f), parsed.m_LocalPosition);
        Assert.Equal(new Vector3(2f, 0.5f, 3.25f), parsed.m_LocalScale);
        Assert.Equal(2, parsed.m_Children.Length);
        Assert.Equal(201L, parsed.m_Children[0].m_PathID);
        Assert.Equal(202L, parsed.m_Children[1].m_PathID);
        Assert.Equal(50L, parsed.m_Father.m_PathID);

        // Validation guards
        Assert.Throws<ArgumentException>(() =>
            TransformGameObjectEditor.PatchTransformBytes(origTransformBytes, sf, objInfo, new TransformEditSpec()));
        Assert.Throws<ArgumentException>(() =>
            TransformGameObjectEditor.PatchTransformBytes(origTransformBytes, sf, objInfo, new TransformEditSpec
            {
                LocalPosition = new Vector3(float.NaN, 0f, 0f)
            }));
    }

    [Fact]
    public void PatchTransformBytes_SupportsRectTransformAndPreservesRectFields()
    {
        byte[] origRectBytes = EncodeRectTransformObject(
            gameObjectPathId: 101,
            rotation: new Quaternion(0f, 0f, 0f, 1f),
            position: new Vector3(10f, 20f, 0f),
            scale: new Vector3(1f, 1f, 1f),
            fatherPathId: 51L,
            anchorMin: new Vector2(0.1f, 0.2f),
            anchorMax: new Vector2(0.8f, 0.9f),
            anchoredPosition: new Vector2(15f, -25f),
            sizeDelta: new Vector2(320f, 180f),
            pivot: new Vector2(0.5f, 0.5f));

        byte[] fileBytes = BuildSyntheticSceneSerializedFile(new[]
        {
            (PathId: 2240L, ClassId: (int)ClassIDType.RectTransform, Bytes: origRectBytes)
        });

        using var am = new AssetsManager();
        using var ms = new MemoryStream(fileBytes, writable: false);
        using var fr = FileReader.OpenPlain("ui.assets", ms);
        var sf = new SerializedFile(fr, am);
        var objInfo = sf.ObjectInfoDic[2240L];

        byte[] patched = TransformGameObjectEditor.PatchTransformBytes(
            origRectBytes,
            sf,
            objInfo,
            new TransformEditSpec { LocalPosition = new Vector3(42f, -8f, 3f) });

        using var checkMs = new MemoryStream(patched, writable: false);
        using var checkFr = FileReader.OpenPlain("ui_patched.assets", checkMs);
        checkFr.Endian = EndianType.LittleEndian;
        var parsed = new RectTransform(new ObjectReader(checkFr, sf, new ObjectInfo
        {
            byteStart = 0,
            byteSize = (uint)patched.Length,
            classID = (int)ClassIDType.RectTransform,
            m_PathID = 2240L
        }));

        Assert.Equal(new Vector3(42f, -8f, 3f), parsed.m_LocalPosition);
        Assert.Equal(51L, parsed.m_Father.m_PathID);
        Assert.Equal(new Vector2(0.1f, 0.2f), parsed.m_AnchorMin);
        Assert.Equal(new Vector2(0.8f, 0.9f), parsed.m_AnchorMax);
        Assert.Equal(new Vector2(15f, -25f), parsed.m_AnchoredPosition);
        Assert.Equal(new Vector2(320f, 180f), parsed.m_SizeDelta);
        Assert.Equal(new Vector2(0.5f, 0.5f), parsed.m_Pivot);
    }

    [Fact]
    public void PatchGameObjectBytes_TogglesActiveChangesLayerAndRenamesAcrossAlignmentBoundaries()
    {
        byte[] origGoBytes = EncodeGameObject(
            components: new[] { (0, 200L), (0, 300L) },
            layer: 0,
            name: "Cube", // 4 bytes (0 pad)
            tag: 7,
            isActive: true);

        byte[] fileBytes = BuildSyntheticSceneSerializedFile(new[]
        {
            (PathId: 100L, ClassId: (int)ClassIDType.GameObject, Bytes: origGoBytes)
        });

        using var am = new AssetsManager();
        using var ms = new MemoryStream(fileBytes, writable: false);
        using var fr = FileReader.OpenPlain("go.assets", ms);
        var sf = new SerializedFile(fr, am);
        var objInfo = sf.ObjectInfoDic[100L];

        // Rename to 13 bytes (requires 3 zero padding bytes), change layer to 8, toggle active off.
        byte[] patched1 = TransformGameObjectEditor.PatchGameObjectBytes(
            origGoBytes,
            sf,
            objInfo,
            new GameObjectEditSpec
            {
                IsActive = false,
                Layer = 8,
                Name = "HeroCharacter"
            });

        GameObject parsed1 = ParseGameObject(patched1, sf, 100L);
        Assert.False(parsed1.m_IsActive);
        Assert.Equal(8, parsed1.m_Layer);
        Assert.Equal("HeroCharacter", parsed1.m_Name);
        Assert.Equal((ushort)7, parsed1.m_Tag);
        Assert.Equal(2, parsed1.m_Components.Length);
        Assert.Equal(200L, parsed1.m_Components[0].m_PathID);
        Assert.Equal(300L, parsed1.m_Components[1].m_PathID);

        // Rename to 1 byte (3 pad bytes) and toggle back on.
        byte[] patched2 = TransformGameObjectEditor.PatchGameObjectBytes(
            patched1,
            sf,
            objInfo,
            new GameObjectEditSpec
            {
                IsActive = true,
                Name = "A"
            });

        GameObject parsed2 = ParseGameObject(patched2, sf, 100L);
        Assert.True(parsed2.m_IsActive);
        Assert.Equal(8, parsed2.m_Layer);
        Assert.Equal("A", parsed2.m_Name);
        Assert.Equal((ushort)7, parsed2.m_Tag);

        // Rename to empty string (0 bytes, 0 pad bytes).
        byte[] patched3 = TransformGameObjectEditor.PatchGameObjectBytes(
            patched2,
            sf,
            objInfo,
            new GameObjectEditSpec { Name = string.Empty });

        GameObject parsed3 = ParseGameObject(patched3, sf, 100L);
        Assert.True(parsed3.m_IsActive);
        Assert.Equal(string.Empty, parsed3.m_Name);
        Assert.Equal((ushort)7, parsed3.m_Tag);

        // Validation guards
        Assert.Throws<ArgumentException>(() =>
            TransformGameObjectEditor.PatchGameObjectBytes(origGoBytes, sf, objInfo, new GameObjectEditSpec()));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            TransformGameObjectEditor.PatchGameObjectBytes(origGoBytes, sf, objInfo, new GameObjectEditSpec { Layer = 32 }));
    }

    [Fact]
    public void BatchAssetEditor_AppliesTransformAndGameObjectEditsInSinglePassWithVerification()
    {
        var temp = Directory.CreateTempSubdirectory("as-transform-go-batch-");
        try
        {
            byte[] goBytes = EncodeGameObject(
                components: new[] { (0, 200L) },
                layer: 0,
                name: "Crate",
                tag: 3,
                isActive: true);
            byte[] trBytes = EncodeTransformObject(
                gameObjectFileId: 0,
                gameObjectPathId: 100L,
                rotation: new Quaternion(0f, 0f, 0f, 1f),
                position: new Vector3(1f, 2f, 3f),
                scale: new Vector3(1f, 1f, 1f),
                children: new[] { (0, 205L) },
                father: (0, 0L));
            byte[] rectBytes = EncodeRectTransformObject(
                gameObjectPathId: 100L,
                rotation: new Quaternion(0f, 0f, 0f, 1f),
                position: new Vector3(0f, 0f, 0f),
                scale: new Vector3(1f, 1f, 1f),
                fatherPathId: 200L,
                anchorMin: new Vector2(0f, 0f),
                anchorMax: new Vector2(1f, 1f),
                anchoredPosition: new Vector2(5f, 5f),
                sizeDelta: new Vector2(100f, 50f),
                pivot: new Vector2(0.5f, 0.5f));
            byte[] siblingTextBytes = EncodeTextAsset("SiblingNotes", "Untouched payload");

            byte[] sourceFileBytes = BuildSyntheticSceneSerializedFile(new[]
            {
                (PathId: 100L, ClassId: (int)ClassIDType.GameObject, Bytes: goBytes),
                (PathId: 200L, ClassId: (int)ClassIDType.Transform, Bytes: trBytes),
                (PathId: 205L, ClassId: (int)ClassIDType.RectTransform, Bytes: rectBytes),
                (PathId: 300L, ClassId: (int)ClassIDType.TextAsset, Bytes: siblingTextBytes)
            });

            string sourcePath = Path.Combine(temp.FullName, "level0.assets");
            File.WriteAllBytes(sourcePath, sourceFileBytes);

            var rotExpected = TransformGameObjectEditor.NormalizeRotationIfNonZero(new Quaternion(0f, 0.5f, 0f, 0.5f));
            var trSpec = new TransformEditSpec
            {
                LocalPosition = new Vector3(10.5f, -3.25f, 7f),
                LocalRotation = new Quaternion(0f, 0.5f, 0f, 0.5f),
                LocalScale = new Vector3(2f, 2f, 2f)
            };
            var rectSpec = new TransformEditSpec
            {
                LocalPosition = new Vector3(25f, 35f, 0f)
            };
            var goSpec = new GameObjectEditSpec
            {
                IsActive = false,
                Layer = 5,
                Name = "MovedCrate_Renamed"
            };

            string batchOutPath = Path.Combine(temp.FullName, "level0_batch.assets");
            var batchResult = BatchAssetEditor.WriteStandaloneBatchEditedCopy(
                sourcePath,
                new BatchEditOperation[]
                {
                    new BatchTransformEdit(null, 200L, trSpec),
                    new BatchTransformEdit(null, 205L, rectSpec),
                    new BatchGameObjectEdit(null, 100L, goSpec)
                },
                batchOutPath);

            Assert.Equal(3, batchResult.AppliedOperationCount);
            Assert.Equal("Transform", batchResult.AppliedOperations[0].AssetType);
            Assert.Equal("Transform", batchResult.AppliedOperations[1].AssetType);
            Assert.Equal("GameObject", batchResult.AppliedOperations[2].AssetType);
            Assert.Equal(sourceFileBytes, File.ReadAllBytes(sourcePath));

            using (var verifyAm = new AssetsManager())
            {
                verifyAm.LoadFiles(batchOutPath);
                var sf = Assert.Single(verifyAm.assetsFileList);

                var editedGo = sf.Objects.OfType<GameObject>().Single(g => g.m_PathID == 100L);
                Assert.False(editedGo.m_IsActive);
                Assert.Equal(5, editedGo.m_Layer);
                Assert.Equal("MovedCrate_Renamed", editedGo.m_Name);
                Assert.Equal((ushort)3, editedGo.m_Tag);

                var editedTr = sf.Objects.OfType<Transform>().Single(t => t.m_PathID == 200L);
                Assert.Equal(trSpec.LocalPosition!.Value, editedTr.m_LocalPosition);
                Assert.Equal(rotExpected.Y, editedTr.m_LocalRotation.Y, precision: 6);
                Assert.Equal(rotExpected.W, editedTr.m_LocalRotation.W, precision: 6);
                Assert.Equal(trSpec.LocalScale!.Value, editedTr.m_LocalScale);
                Assert.Single(editedTr.m_Children);
                Assert.Equal(205L, editedTr.m_Children[0].m_PathID);

                var editedRect = sf.Objects.OfType<RectTransform>().Single(r => r.m_PathID == 205L);
                Assert.Equal(new Vector3(25f, 35f, 0f), editedRect.m_LocalPosition);
                Assert.Equal(new Vector2(100f, 50f), editedRect.m_SizeDelta);

                var untouchedText = sf.Objects.OfType<TextAsset>().Single(t => t.m_PathID == 300L);
                Assert.Equal("SiblingNotes", untouchedText.m_Name);
                Assert.Equal("Untouched payload", Encoding.UTF8.GetString(untouchedText.m_Script));
            }

            // Also verify standalone single-object helpers directly.
            string singleTrOut = Path.Combine(temp.FullName, "level0_tr.assets");
            var trRes = TransformGameObjectEditor.WriteStandaloneTransformEditedCopy(sourcePath, 200L, trSpec, singleTrOut);
            Assert.Equal(Path.GetFullPath(singleTrOut), trRes.OutputFilePath);

            string singleGoOut = Path.Combine(temp.FullName, "level0_go.assets");
            var goRes = TransformGameObjectEditor.WriteStandaloneGameObjectEditedCopy(sourcePath, 100L, goSpec, singleGoOut);
            Assert.Equal(Path.GetFullPath(singleGoOut), goRes.OutputFilePath);

            // Also verify ModBatchQueueService asset type inference & queue execution.
            var queue = new ModBatchQueueService();
            var queuedTr = queue.Enqueue(new ModBatchQueuedItem(
                Id: string.Empty,
                QueuedUtc: default,
                SourceFilePath: sourcePath,
                SerializedEntryName: null,
                AssetType: string.Empty,
                AssetName: "Crate",
                PathId: 200L,
                ProjectRoot: temp.FullName,
                CatalogPath: null,
                Summary: string.Empty,
                Operation: new BatchTransformEdit(null, 200L, trSpec)));
            var queuedGo = queue.Enqueue(new ModBatchQueuedItem(
                Id: string.Empty,
                QueuedUtc: default,
                SourceFilePath: sourcePath,
                SerializedEntryName: null,
                AssetType: string.Empty,
                AssetName: "Crate",
                PathId: 100L,
                ProjectRoot: temp.FullName,
                CatalogPath: null,
                Summary: string.Empty,
                Operation: new BatchGameObjectEdit(null, 100L, goSpec)));

            Assert.Equal("Transform", queuedTr.AssetType);
            Assert.Equal("GameObject", queuedGo.AssetType);
            Assert.Contains("Transform", queuedTr.Summary, StringComparison.Ordinal);
            Assert.Contains("GameObject", queuedGo.Summary, StringComparison.Ordinal);

            string queueOutRoot = Path.Combine(temp.FullName, "queue_out");
            var queueExec = queue.ExecuteQueue(
                queueOutRoot,
                alsoBuildModPackage: true,
                gameRootForModPackage: temp.FullName);

            Assert.Equal(2, queueExec.TotalOperationsApplied);
            Assert.NotNull(queueExec.CreatedModPackagePath);
            Assert.True(File.Exists(queueExec.CreatedModPackagePath));

            var manifest = ModPatchPackage.ReadManifest(queueExec.CreatedModPackagePath!);
            Assert.Contains("Transform", manifest.Description ?? string.Empty, StringComparison.Ordinal);
            Assert.Contains("GameObject", manifest.Description ?? string.Empty, StringComparison.Ordinal);
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }

    [Fact]
    public void WriteBundleTransformAndGameObjectEditedCopy_RepacksFixtureBundleWithReadbackVerification()
    {
        string fixtureBundle = UnityFixtureCorpus.File("6000.5/fixture/StandaloneWindows64/lz4/fixture");
        if (!File.Exists(fixtureBundle))
        {
            return;
        }

        long trPathId = 0;
        long goPathId = 0;
        bool origActive = true;
        using (var origAm = new AssetsManager())
        {
            origAm.LoadFiles(fixtureBundle);
            var sf = Assert.Single(origAm.assetsFileList);
            var tr = sf.Objects.OfType<Transform>().FirstOrDefault();
            var go = sf.Objects.OfType<GameObject>().FirstOrDefault();
            if (tr == null || go == null)
            {
                return;
            }
            trPathId = tr.m_PathID;
            goPathId = go.m_PathID;
            origActive = go.m_IsActive;
        }

        var temp = Directory.CreateTempSubdirectory("as-transform-go-bundle-");
        try
        {
            string trOut = Path.Combine(temp.FullName, "edited_transform.bundle");
            var trSpec = new TransformEditSpec
            {
                LocalPosition = new Vector3(3.5f, 4.5f, -2.0f),
                LocalScale = new Vector3(1.5f, 1.5f, 1.5f)
            };
            var trResult = TransformGameObjectEditor.WriteBundleTransformEditedCopy(
                fixtureBundle,
                serializedEntryName: null,
                trPathId,
                trSpec,
                trOut,
                UnityFsCompressionMode.Lz4HC);

            Assert.NotNull(trResult.BundleRepackResult);
            using (var checkAm = new AssetsManager())
            {
                checkAm.LoadFiles(trOut);
                var sf = Assert.Single(checkAm.assetsFileList);
                var editedTr = sf.Objects.OfType<Transform>().Single(t => t.m_PathID == trPathId);
                Assert.Equal(trSpec.LocalPosition!.Value, editedTr.m_LocalPosition);
                Assert.Equal(trSpec.LocalScale!.Value, editedTr.m_LocalScale);
            }

            string goOut = Path.Combine(temp.FullName, "edited_gameobject.bundle");
            var goSpec = new GameObjectEditSpec
            {
                IsActive = !origActive,
                Layer = 6
            };
            var goResult = TransformGameObjectEditor.WriteBundleGameObjectEditedCopy(
                fixtureBundle,
                serializedEntryName: null,
                goPathId,
                goSpec,
                goOut,
                UnityFsCompressionMode.Lz4);

            Assert.NotNull(goResult.BundleRepackResult);
            using (var checkAm = new AssetsManager())
            {
                checkAm.LoadFiles(goOut);
                var sf = Assert.Single(checkAm.assetsFileList);
                var editedGo = sf.Objects.OfType<GameObject>().Single(g => g.m_PathID == goPathId);
                Assert.Equal(!origActive, editedGo.m_IsActive);
                Assert.Equal(6, editedGo.m_Layer);
            }
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }

    [Fact]
    public void SceneTransformEditorViewModel_LivePreviewSpecsResetWorldMatrixAndEulerRoundTripWork()
    {
        var parentWorldLH = NumMatrix4x4.CreateTranslation(10f, 0f, 0f);
        var initialPos = new NumVector3(1f, 2f, 3f);
        var initialRot = SceneTransformEditorViewModel.EulerDegreesToQuaternion(new NumVector3(15f, 45f, -30f));
        var initialScale = new NumVector3(1f, 1f, 1f);

        // Verify ZXY Euler <-> Quaternion round-trip including gimbal lock.
        var roundTripEuler = SceneTransformEditorViewModel.QuaternionToEulerDegrees(initialRot);
        var reconstructed = SceneTransformEditorViewModel.EulerDegreesToQuaternion(roundTripEuler);
        Assert.True(MathF.Abs(NumQuaternion.Dot(initialRot, reconstructed)) > 0.99999f);

        var gimbalQ = SceneTransformEditorViewModel.EulerDegreesToQuaternion(90f, 35f, 0f);
        var gimbalEuler = SceneTransformEditorViewModel.QuaternionToEulerDegrees(gimbalQ);
        var gimbalReconstructed = SceneTransformEditorViewModel.EulerDegreesToQuaternion(gimbalEuler);
        Assert.True(MathF.Abs(NumQuaternion.Dot(gimbalQ, gimbalReconstructed)) > 0.9999f);

        var vm = new SceneTransformEditorViewModel(
            objectName: "HeroRig",
            sourceFileName: "level0.assets",
            gameObjectPathId: 100L,
            transformPathId: 200L,
            initialLocalPos: initialPos,
            initialLocalRot: initialRot,
            initialLocalScale: initialScale,
            initialIsActive: true,
            initialLayer: 0,
            parentWorldMatrixLH: parentWorldLH);

        int livePreviewEvents = 0;
        bool? closeConfirmed = null;
        vm.LivePreviewChanged += () => livePreviewEvents++;
        vm.RequestClose += confirmed => closeConfirmed = confirmed;

        Assert.True(vm.CanEditTransform);
        Assert.True(vm.CanEditGameObject);
        Assert.True(vm.LivePreviewEnabled);
        Assert.Equal(0, vm.PendingChangeCount);
        Assert.False(vm.CanSave);
        Assert.Null(vm.BuildTransformEditSpec());
        Assert.Null(vm.BuildGameObjectEditSpec());

        NumMatrix4x4 initialWorldRH = vm.ComputeLiveWorldMatrixRH();
        // LH total translation = (1 + 10, 2, 3) = (11, 2, 3) => RH (-11, 2, 3).
        Assert.Equal(-11f, initialWorldRH.M41, precision: 4);
        Assert.Equal(2f, initialWorldRH.M42, precision: 4);
        Assert.Equal(3f, initialWorldRH.M43, precision: 4);

        // Edit position only -> rotation & scale remain null in diff spec.
        vm.PositionXText = "5.5";
        Assert.Equal(1, livePreviewEvents);
        Assert.Equal(1, vm.PendingChangeCount);
        Assert.True(vm.CanSave);

        var posOnlySpec = vm.BuildTransformEditSpec();
        Assert.NotNull(posOnlySpec);
        Assert.Equal(new Vector3(5.5f, 2f, 3f), posOnlySpec!.LocalPosition);
        Assert.Null(posOnlySpec.LocalRotation);
        Assert.Null(posOnlySpec.LocalScale);

        // World matrix reflects edited position + parent offset: LH (15.5, 2, 3) => RH (-15.5, 2, 3).
        NumMatrix4x4 movedWorldRH = vm.ComputeLiveWorldMatrixRH();
        Assert.Equal(-15.5f, movedWorldRH.M41, precision: 4);

        // Disabling LivePreview toggles back to original world matrix for before/after comparison.
        vm.LivePreviewEnabled = false;
        Assert.Equal(2, livePreviewEvents);
        Assert.Equal(-11f, vm.ComputeLiveWorldMatrixRH().M41, precision: 4);
        vm.LivePreviewEnabled = true;
        Assert.Equal(3, livePreviewEvents);
        Assert.Equal(-15.5f, vm.ComputeLiveWorldMatrixRH().M41, precision: 4);

        // Edit rotation, scale, active, and layer.
        vm.RotationYText = "90";
        vm.ScaleZText = "2.5";
        vm.IsActive = false;
        vm.LayerText = "7";
        Assert.True(livePreviewEvents >= 6);
        Assert.Equal(5, vm.PendingChangeCount);
        Assert.False(vm.EffectiveLiveIsActive);

        var trSpec = vm.BuildTransformEditSpec();
        var goSpec = vm.BuildGameObjectEditSpec();
        Assert.NotNull(trSpec);
        Assert.NotNull(trSpec!.LocalPosition);
        Assert.NotNull(trSpec.LocalRotation);
        Assert.NotNull(trSpec.LocalScale);
        Assert.Equal(2.5f, trSpec.LocalScale!.Value.Z, precision: 4);
        Assert.NotNull(goSpec);
        Assert.False(goSpec!.IsActive);
        Assert.Equal(7, goSpec.Layer);

        // Invalid input blocks saving cleanly.
        vm.PositionXText = "not-a-number";
        Assert.True(vm.HasValidationErrors);
        Assert.False(vm.CanSave);
        Assert.Null(vm.BuildTransformEditSpec());
        vm.PositionXText = "5.5";
        Assert.False(vm.HasValidationErrors);
        Assert.True(vm.CanSave);

        // Queue & Save & Cancel outcomes.
        vm.QueueCommand.Execute();
        Assert.True(closeConfirmed);
        Assert.Equal(SceneTransformEditorOutcome.AddToBatchQueue, vm.Outcome);
        Assert.NotNull(vm.ConfirmedTransformSpec);
        Assert.NotNull(vm.ConfirmedGameObjectSpec);

        vm.SaveCommand.Execute();
        Assert.Equal(SceneTransformEditorOutcome.SaveImmediate, vm.Outcome);

        // ResetAll clears all pending changes and restores world matrix.
        vm.ResetAllCommand.Execute();
        Assert.Equal(0, vm.PendingChangeCount);
        Assert.False(vm.CanSave);
        Assert.True(vm.IsActive);
        Assert.Equal("0", vm.LayerText);
        Assert.Null(vm.BuildTransformEditSpec());
        Assert.Null(vm.BuildGameObjectEditSpec());
        Assert.Equal(-11f, vm.ComputeLiveWorldMatrixRH().M41, precision: 4);

        vm.CancelCommand.Execute();
        Assert.False(closeConfirmed);
        Assert.Equal(SceneTransformEditorOutcome.Cancelled, vm.Outcome);
    }

    [Fact]
    public void SceneTransformEditorViewModel_HasZeroAvaloniaImportsAndZeroAvaloniaMembers()
    {
        string repoRoot = SyntheticSerializedFile.LocateRepositoryRoot();
        string vmPath = Path.Combine(repoRoot, "AssetStudio.Avalonia", "ViewModels", "SceneTransformEditorViewModel.cs");
        Assert.True(File.Exists(vmPath), $"Expected ViewModel source at {vmPath}");

        string source = File.ReadAllText(vmPath);
        Assert.DoesNotContain("using Avalonia", source, StringComparison.Ordinal);

        var vmType = typeof(SceneTransformEditorViewModel);
        foreach (var prop in vmType.GetProperties(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly))
        {
            Assert.False((prop.PropertyType.Namespace ?? string.Empty).StartsWith("Avalonia", StringComparison.Ordinal), prop.Name);
        }
        foreach (var field in vmType.GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly))
        {
            Assert.False((field.FieldType.Namespace ?? string.Empty).StartsWith("Avalonia", StringComparison.Ordinal), field.Name);
        }
    }

    private static GameObject ParseGameObject(byte[] bytes, SerializedFile sf, long pathId)
    {
        using var ms = new MemoryStream(bytes, writable: false);
        using var fr = FileReader.OpenPlain("go_check.assets", ms);
        fr.Endian = EndianType.LittleEndian;
        return new GameObject(new ObjectReader(fr, sf, new ObjectInfo
        {
            byteStart = 0,
            byteSize = (uint)bytes.Length,
            classID = (int)ClassIDType.GameObject,
            m_PathID = pathId
        }));
    }

    private static byte[] EncodeTransformObject(
        int gameObjectFileId,
        long gameObjectPathId,
        Quaternion rotation,
        Vector3 position,
        Vector3 scale,
        (int FileId, long PathId)[] children,
        (int FileId, long PathId) father,
        byte[]? extraTrailingBytes = null)
    {
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
        bw.Write(gameObjectFileId);
        bw.Write(gameObjectPathId);
        bw.Write(rotation.X);
        bw.Write(rotation.Y);
        bw.Write(rotation.Z);
        bw.Write(rotation.W);
        bw.Write(position.X);
        bw.Write(position.Y);
        bw.Write(position.Z);
        bw.Write(scale.X);
        bw.Write(scale.Y);
        bw.Write(scale.Z);
        bw.Write(children.Length);
        foreach (var child in children)
        {
            bw.Write(child.FileId);
            bw.Write(child.PathId);
        }
        bw.Write(father.FileId);
        bw.Write(father.PathId);
        if (extraTrailingBytes is { Length: > 0 })
        {
            bw.Write(extraTrailingBytes);
        }
        bw.Flush();
        return ms.ToArray();
    }

    private static byte[] EncodeRectTransformObject(
        long gameObjectPathId,
        Quaternion rotation,
        Vector3 position,
        Vector3 scale,
        long fatherPathId,
        Vector2 anchorMin,
        Vector2 anchorMax,
        Vector2 anchoredPosition,
        Vector2 sizeDelta,
        Vector2 pivot)
    {
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
        bw.Write(EncodeTransformObject(0, gameObjectPathId, rotation, position, scale, Array.Empty<(int, long)>(), (0, fatherPathId)));
        bw.Write(anchorMin.X);
        bw.Write(anchorMin.Y);
        bw.Write(anchorMax.X);
        bw.Write(anchorMax.Y);
        bw.Write(anchoredPosition.X);
        bw.Write(anchoredPosition.Y);
        bw.Write(sizeDelta.X);
        bw.Write(sizeDelta.Y);
        bw.Write(pivot.X);
        bw.Write(pivot.Y);
        bw.Flush();
        return ms.ToArray();
    }

    private static byte[] EncodeGameObject(
        (int FileId, long PathId)[] components,
        int layer,
        string name,
        ushort tag,
        bool isActive)
    {
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
        bw.Write(components.Length);
        foreach (var comp in components)
        {
            bw.Write(comp.FileId);
            bw.Write(comp.PathId);
        }
        bw.Write(layer);
        byte[] nameBytes = Encoding.UTF8.GetBytes(name);
        bw.Write(nameBytes.Length);
        if (nameBytes.Length > 0)
        {
            bw.Write(nameBytes);
            while ((ms.Position & 3) != 0)
            {
                bw.Write((byte)0);
            }
        }
        bw.Write(tag);
        bw.Write(isActive);
        bw.Flush();
        return ms.ToArray();
    }

    private static byte[] EncodeTextAsset(string name, string script)
    {
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
        WriteAligned(bw, ms, Encoding.UTF8.GetBytes(name));
        WriteAligned(bw, ms, Encoding.UTF8.GetBytes(script));
        bw.Flush();
        return ms.ToArray();

        static void WriteAligned(BinaryWriter writer, MemoryStream stream, byte[] value)
        {
            writer.Write(value.Length);
            writer.Write(value);
            while (stream.Position % 4 != 0)
            {
                writer.Write((byte)0);
            }
        }
    }

    private static byte[] BuildSyntheticSceneSerializedFile((long PathId, int ClassId, byte[] Bytes)[] objects)
    {
        const int headerSize = 48;
        int[] distinctClassIds = objects.Select(static o => o.ClassId).Distinct().ToArray();
        var typeIndexByClassId = new Dictionary<int, int>(distinctClassIds.Length);
        for (int i = 0; i < distinctClassIds.Length; i++)
        {
            typeIndexByClassId[distinctClassIds[i]] = i;
        }

        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
        bw.Write(new byte[headerSize]);
        bw.Write(Encoding.ASCII.GetBytes("2022.3.20f1\0"));
        bw.Write((int)BuildTarget.StandaloneWindows64);
        bw.Write(false); // no TypeTrees
        bw.Write(distinctClassIds.Length);
        foreach (int classId in distinctClassIds)
        {
            bw.Write(classId);
            bw.Write(false); // stripped
            bw.Write((short)-1); // script type index
            bw.Write(new byte[16]); // old type hash
        }

        bw.Write(objects.Length);
        long start = 0;
        for (int i = 0; i < objects.Length; i++)
        {
            while (ms.Position % 4 != 0)
            {
                bw.Write((byte)0);
            }
            bw.Write(objects[i].PathId);
            bw.Write(start);
            bw.Write((uint)objects[i].Bytes.Length);
            bw.Write(typeIndexByClassId[objects[i].ClassId]);
            start += (objects[i].Bytes.Length + 7) & ~7;
        }

        bw.Write(0); // script types
        bw.Write(0); // externals
        bw.Write(0); // ref types
        bw.Write((byte)0); // user information
        uint metadataSize = (uint)(ms.Position - headerSize);
        while (ms.Position % 16 != 0)
        {
            bw.Write((byte)0);
        }
        long dataOffset = ms.Position;

        foreach (var obj in objects)
        {
            bw.Write(obj.Bytes);
            while ((ms.Position - dataOffset) % 8 != 0)
            {
                bw.Write((byte)0);
            }
        }

        bw.Flush();
        byte[] bytes = ms.ToArray();
        BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(8), 22);
        BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(20), metadataSize);
        BinaryPrimitives.WriteInt64BigEndian(bytes.AsSpan(24), bytes.Length);
        BinaryPrimitives.WriteInt64BigEndian(bytes.AsSpan(32), dataOffset);
        return bytes;
    }
}

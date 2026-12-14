#nullable enable
using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using AssetStudio.Avalonia.ViewModels;
using AssetStudio.Editing;
using Xunit;

namespace AssetStudio.Tests;

public sealed class StructuredEditWorkbenchUiTests
{
    private const string BundleFixtureRelativePath = "6000.5/fixture/StandaloneWindows64/lz4/fixture";
    private const string StandaloneFixtureRelativePath = "2022.3/player-mono/sharedassets0.assets";

    [Fact]
    public void ProbeContainer_RealUnityFsBundleAndStandaloneSerializedFile_DiscoversCapabilitiesObjectsAndFields()
    {
        using var temp = new TempTestDir("as-wb-probe-");

        // 1. UnityFS LZ4 bundle probe
        string bundleCopy = CopyFixtureToTemp(BundleFixtureRelativePath, temp.Root, "sample_bundle.unity3d");
        string journalDir = Path.Combine(temp.Root, "journals");

        using (var vm = new StructuredEditWorkbenchViewModel(
            initialContainerFilePath: bundleCopy,
            journalDirectoryPath: journalDir))
        {
            Assert.True(vm.ProbeContainer());
            Assert.True(vm.IsProbed);
            Assert.True(vm.IsEditable);
            Assert.Equal("UnityFsBundle", vm.StorageKindText);
            Assert.Equal("Lz4HC", vm.CompressionKindText);
            Assert.Equal("Supported", vm.SupportLevelText);
            Assert.False(string.IsNullOrWhiteSpace(vm.SourceSha256));
            Assert.Equal(64, vm.SourceSha256.Length);
            Assert.False(string.IsNullOrWhiteSpace(vm.ProbeDiagnostics));
            Assert.NotEmpty(vm.EditableObjects);

            // Selecting a Transform populates both TRS fields and serialized TypeTree fields
            var transformEntry = vm.EditableObjects.First(o => o.ClassId == ClassIDType.Transform);
            vm.SelectedObject = transformEntry;
            Assert.True(vm.IsTransformSelected);
            Assert.False(vm.IsTextAssetSelected);
            Assert.True(vm.HasEditableFields);
            Assert.Contains(vm.EditableFields, f => f.FieldPath == "m_LocalPosition.x" && f.TypeName == "float");

            // Selecting a TextAsset populates TextAssetContent
            var textEntry = vm.EditableObjects.First(o => o.ClassId == ClassIDType.TextAsset);
            vm.SelectedObject = textEntry;
            Assert.True(vm.IsTextAssetSelected);
            Assert.False(vm.IsTransformSelected);
            Assert.False(string.IsNullOrEmpty(vm.TextAssetContent));

            // Object filter narrows FilteredEditableObjects
            vm.ObjectFilterText = "TextAsset";
            Assert.NotEmpty(vm.FilteredEditableObjects);
            Assert.All(vm.FilteredEditableObjects, o => Assert.Contains("TextAsset", o.DisplayLabel, StringComparison.OrdinalIgnoreCase));
        }

        // 2. Standalone SerializedFile probe
        string standaloneCopy = CopyFixtureWithSidecarsToTemp(StandaloneFixtureRelativePath, temp.Root, "standalone_src");
        using (var vm = new StructuredEditWorkbenchViewModel(
            initialContainerFilePath: standaloneCopy,
            journalDirectoryPath: journalDir))
        {
            Assert.True(vm.ProbeContainer());
            Assert.True(vm.IsProbed);
            Assert.True(vm.IsEditable);
            Assert.Equal("StandaloneSerializedFile", vm.StorageKindText);
            Assert.Equal("None", vm.CompressionKindText);
            Assert.Equal("Supported", vm.SupportLevelText);
            Assert.NotEmpty(vm.EditableObjects);
        }
    }

    [Fact]
    public void StageEdits_GenericSerializedFieldAndTransform_ValidatesInputsAndReportsIssuesBeforeStaging()
    {
        using var temp = new TempTestDir("as-wb-stage-");
        string bundleCopy = CopyFixtureToTemp(BundleFixtureRelativePath, temp.Root, "stage_bundle.unity3d");
        string journalDir = Path.Combine(temp.Root, "journals");

        using var vm = new StructuredEditWorkbenchViewModel(
            initialContainerFilePath: bundleCopy,
            journalDirectoryPath: journalDir);
        Assert.True(vm.ProbeContainer());

        var transforms = vm.EditableObjects.Where(o => o.ClassId == ClassIDType.Transform).Take(2).ToList();
        Assert.True(transforms.Count >= 2, "Expected at least two Transform objects in fixture bundle.");

        // 1. Invalid GenericSerializedField value is rejected with structured validation feedback
        vm.SelectedObject = transforms[0];
        var posXField = vm.EditableFields.Single(f => f.FieldPath == "m_LocalPosition.x");
        posXField.CurrentValueText = "not_a_float";
        Assert.False(vm.StageFieldEdit());
        Assert.Empty(vm.StagedEdits);
        Assert.True(vm.HasValidationIssues);
        Assert.Contains(vm.ValidationIssues, i => i.Code == "INVALID_FIELD_VALUE" && i.Severity == AssetEditValidationSeverity.Error);

        // 2. Valid GenericSerializedField edit stages cleanly
        posXField.CurrentValueText = "42.5";
        Assert.True(vm.StageFieldEdit());
        Assert.Single(vm.StagedEdits);
        Assert.Equal(AssetEditCommandKind.GenericSerializedField, vm.StagedEdits[0].Kind);
        Assert.Equal("m_LocalPosition.x", vm.StagedEdits[0].FieldPath);

        // 3. Invalid Transform rotation (degenerate zero quaternion) is rejected with DEGENERATE_QUATERNION
        vm.SelectedObject = transforms[1];
        vm.RotationX = "0";
        vm.RotationY = "0";
        vm.RotationZ = "0";
        vm.RotationW = "0";
        Assert.False(vm.StageTransformEdit());
        Assert.Single(vm.StagedEdits);
        Assert.True(vm.HasValidationIssues);
        Assert.Contains(vm.ValidationIssues, i => i.Code == "DEGENERATE_QUATERNION");

        // 4. Valid Transform edit stages cleanly alongside the generic field edit
        vm.RotationW = "1";
        vm.PositionX = "11.25";
        vm.PositionY = "-3.5";
        vm.PositionZ = "7.75";
        vm.ScaleX = "2";
        vm.ScaleY = "1.5";
        vm.ScaleZ = "0.5";
        Assert.True(vm.StageTransformEdit());
        Assert.Equal(2, vm.StagedEdits.Count);
        Assert.Equal(AssetEditCommandKind.ModifyTransform, vm.StagedEdits[1].Kind);

        // 5. Remove & Clear actions keep queue state consistent
        vm.RemoveStagedEdit(vm.StagedEdits[0]);
        Assert.Single(vm.StagedEdits);
        vm.ClearStagedEdits();
        Assert.Empty(vm.StagedEdits);
        Assert.True(vm.IsNoOpRepackMode);
    }

    [Fact]
    public async Task StageAndCommit_PPtrField_UsesStrictFormatAndPersistsPointerChange()
    {
        using var temp = new TempTestDir("as-wb-pptr-");
        string bundleCopy = CopyFixtureToTemp(BundleFixtureRelativePath, temp.Root, "pptr_bundle.unity3d");
        string outputCopy = Path.Combine(temp.Root, "pptr_edited.unity3d");
        string journalDir = Path.Combine(temp.Root, "journals");

        using var vm = new StructuredEditWorkbenchViewModel(
            initialContainerFilePath: bundleCopy,
            journalDirectoryPath: journalDir);
        Assert.True(vm.ProbeContainer());

        var transform = vm.EditableObjects.First(o => o.ClassId == ClassIDType.Transform);
        vm.SelectedObject = transform;
        var gameObjectField = vm.EditableFields.Single(f => f.FieldPath == "m_GameObject");
        Assert.StartsWith("PPtr<", gameObjectField.TypeName, StringComparison.Ordinal);
        Assert.Matches("^fileID=\\d+,pathID=-?\\d+$", gameObjectField.CurrentValueText);

        gameObjectField.CurrentValueText = "fileID=0,pathID=0";
        Assert.True(vm.StageFieldEdit());
        Assert.Single(vm.StagedEdits);

        vm.CommitMode = StructuredEditCommitMode.VerifiedCopy;
        vm.OutputCopyPath = outputCopy;
        Assert.True(await vm.ExecuteCommitAsync());
        Assert.True(vm.VerificationPassed, vm.VerificationSummary);

        using var checkManager = CreateIsolatedManager();
        checkManager.LoadFiles(outputCopy);
        var editedTransform = Assert.IsType<Transform>(
            Assert.Single(checkManager.assetsFileList).ObjectsDic[transform.PathId]);
        Assert.NotNull(editedTransform.m_GameObject);
        Assert.Equal(0, editedTransform.m_GameObject!.m_FileID);
        Assert.Equal(0, editedTransform.m_GameObject.m_PathID);
    }

    [Fact]
    public async Task StageAndCommit_CompositeVector3Field_UsesStrictContractAndPreservesRoundTrip()
    {
        using var temp = new TempTestDir("as-wb-composite-");
        string bundleCopy = CopyFixtureToTemp(BundleFixtureRelativePath, temp.Root, "composite_bundle.unity3d");
        string outputCopy = Path.Combine(temp.Root, "composite_edited.unity3d");
        string journalDir = Path.Combine(temp.Root, "journals");
        byte[] originalBytes = File.ReadAllBytes(bundleCopy);

        using var vm = new StructuredEditWorkbenchViewModel(
            initialContainerFilePath: bundleCopy,
            journalDirectoryPath: journalDir);
        Assert.True(vm.ProbeContainer());

        var transform = vm.EditableObjects.First(o => o.ClassId == ClassIDType.Transform);
        vm.SelectedObject = transform;

        var positionField = vm.EditableFields.Single(f => f.FieldPath == "m_LocalPosition");
        Assert.Contains("Vector3", positionField.TypeName, StringComparison.Ordinal);
        Assert.Matches("^x=-?[0-9]+(?:\\.[0-9]+)?,y=-?[0-9]+(?:\\.[0-9]+)?,z=-?[0-9]+(?:\\.[0-9]+)?$", positionField.CurrentValueText);
        Assert.Contains(vm.EditableFields, f => f.FieldPath == "m_LocalPosition.x");

        Assert.False(vm.StageFieldEdit("m_LocalPosition", "12.5,-3.25,7.75"));
        Assert.Empty(vm.StagedEdits);
        Assert.Contains(vm.ValidationIssues, i => i.Code == "INVALID_COMPOSITE_VALUE");

        positionField.CurrentValueText = "x=12.5,y=-3.25,z=7.75";
        var positionXField = vm.EditableFields.Single(f => f.FieldPath == "m_LocalPosition.x");
        positionXField.CurrentValueText = "99";
        Assert.False(vm.StageFieldEdit());
        Assert.Empty(vm.StagedEdits);
        Assert.Contains(vm.ValidationIssues, i => i.Code == "COMPOSITE_COMPONENT_CONFLICT");

        positionXField.ResetToOriginal();
        Assert.True(vm.StageFieldEdit("m_LocalPosition", "x=12.5,y=-3.25,z=7.75"));
        Assert.Single(vm.StagedEdits);
        Assert.Equal(AssetEditCommandKind.GenericSerializedField, vm.StagedEdits[0].Kind);

        vm.CommitMode = StructuredEditCommitMode.VerifiedCopy;
        vm.OutputCopyPath = outputCopy;
        Assert.True(await vm.ExecuteCommitAsync());
        Assert.True(vm.VerificationPassed, vm.VerificationSummary);
        Assert.Equal(originalBytes, File.ReadAllBytes(bundleCopy));

        using var checkManager = CreateIsolatedManager();
        checkManager.LoadFiles(outputCopy);
        var editedTransform = Assert.IsType<Transform>(
            Assert.Single(checkManager.assetsFileList).ObjectsDic[transform.PathId]);
        Assert.Equal(new Vector3(12.5f, -3.25f, 7.75f), editedTransform.m_LocalPosition);
    }

    [Fact]
    public async Task StagedEditHistory_UndoRedoRestoresOrderAndCoalescingWithoutWriting()
    {
        using var temp = new TempTestDir("as-wb-undo-");
        string bundleCopy = CopyFixtureToTemp(BundleFixtureRelativePath, temp.Root, "source.unity3d");
        string outputCopy = Path.Combine(temp.Root, "edited.unity3d");
        string journalDir = Path.Combine(temp.Root, "journals");
        byte[] originalBytes = File.ReadAllBytes(bundleCopy);

        using var vm = new StructuredEditWorkbenchViewModel(bundleCopy, journalDirectoryPath: journalDir);
        Assert.True(vm.ProbeContainer());
        Assert.False(vm.UndoStagedEditCommand.CanExecute());
        Assert.False(vm.RedoStagedEditCommand.CanExecute());
        var transform = vm.EditableObjects.First(o => o.ClassId == ClassIDType.Transform);
        vm.SelectedObject = transform;
        const string fieldPath = "m_LocalPosition.x";

        Assert.True(vm.StageFieldEdit(fieldPath, "11.25"));
        AssetEditCommand first = Assert.Single(vm.StagedEdits).Command;
        Assert.True(vm.StageFieldEdit(fieldPath, "42.5"));
        AssetEditCommand second = vm.StagedEdits[1].Command;
        Assert.True(vm.UndoStagedEditCommand.CanExecute());
        Assert.True(await vm.PreviewImpactAsync());

        vm.UndoStagedEditCommand.Execute();
        Assert.False(vm.HasImpactPreview);
        Assert.Equal(1, vm.StagedEditCount);
        Assert.Same(first, Assert.Single(vm.StagedEdits).Command);
        Assert.Null(vm.SelectedStagedEdit);
        Assert.True(vm.RedoStagedEditCommand.CanExecute());

        vm.UndoStagedEditCommand.Execute();
        Assert.Empty(vm.StagedEdits);
        Assert.True(vm.IsNoOpRepackMode);
        Assert.False(vm.UndoStagedEditCommand.CanExecute());
        Assert.True(vm.RedoStagedEditCommand.CanExecute());
        Assert.Empty(vm.EditorValidationSummary);

        Assert.False(vm.StageFieldEdit(fieldPath, "not_a_float"));
        Assert.True(vm.HasValidationIssues);
        vm.RedoStagedEditCommand.Execute();
        Assert.Same(first, Assert.Single(vm.StagedEdits).Command);
        Assert.False(vm.HasValidationIssues);
        Assert.Empty(vm.ValidationIssueMessages);
        vm.RedoStagedEditCommand.Execute();
        Assert.Equal(new[] { first, second }, vm.StagedEdits.Select(edit => edit.Command));
        Assert.Same(second, vm.SelectedStagedEdit?.Command);
        Assert.False(vm.RedoStagedEditCommand.CanExecute());
        Assert.Equal(originalBytes, File.ReadAllBytes(bundleCopy));
        Assert.False(File.Exists(outputCopy));
        Assert.False(Directory.Exists(journalDir));

        Assert.True(await vm.PreviewImpactAsync());
        Assert.Contains("2 staged (1 coalesced) across 1 object(s)", vm.PreviewSummaryText);
        vm.OutputCopyPath = outputCopy;
        Assert.True(await vm.ExecuteCommitAsync());

        using var checkManager = CreateIsolatedManager();
        checkManager.LoadFiles(outputCopy);
        var edited = Assert.IsAssignableFrom<Transform>(Assert.Single(checkManager.assetsFileList).ObjectsDic[transform.PathId]);
        Assert.Equal(42.5f, edited.m_LocalPosition.X);
    }

    [Fact]
    public void StagedEditHistory_NewStagingAndQueueActionsDiscardRedo()
    {
        using var temp = new TempTestDir("as-wb-redo-");
        string bundleCopy = CopyFixtureToTemp(BundleFixtureRelativePath, temp.Root, "source.unity3d");
        string journalDir = Path.Combine(temp.Root, "journals");

        using var vm = new StructuredEditWorkbenchViewModel(bundleCopy, journalDirectoryPath: journalDir);
        Assert.True(vm.ProbeContainer());
        vm.SelectedObject = vm.EditableObjects.First(o => o.ClassId == ClassIDType.TextAsset);
        vm.TextAssetContent = "First staged value";
        Assert.True(vm.StageTextAssetEdit());
        vm.TextAssetContent = "Second staged value";
        Assert.True(vm.StageTextAssetEdit());
        Assert.True(vm.UndoStagedEdit());

        vm.TextAssetContent = "New staged value";
        Assert.True(vm.StageTextAssetEdit());
        Assert.False(vm.RedoStagedEditCommand.CanExecute());
        Assert.False(vm.RedoStagedEdit());

        Assert.True(vm.UndoStagedEdit());
        vm.RemoveStagedEdit(Assert.Single(vm.StagedEdits));
        Assert.False(vm.UndoStagedEditCommand.CanExecute());
        Assert.False(vm.RedoStagedEditCommand.CanExecute());

        Assert.True(vm.StageTextAssetEdit());
        Assert.True(vm.UndoStagedEdit());
        Assert.True(vm.ClearStagedEditsCommand.CanExecute());
        vm.ClearStagedEditsCommand.Execute();
        Assert.Empty(vm.StagedEdits);
        Assert.False(vm.RedoStagedEditCommand.CanExecute());
        Assert.False(vm.ClearStagedEditsCommand.CanExecute());
    }

    [Fact]
    public async Task VerifiedCopyCommit_GenericFieldTransformAndNoOpRepack_PassIndependentRoundTripVerification()
    {
        using var temp = new TempTestDir("as-wb-copy-");
        string bundleCopy = CopyFixtureToTemp(BundleFixtureRelativePath, temp.Root, "source_copy.unity3d");
        string editedOutput = Path.Combine(temp.Root, "verified_edited.unity3d");
        string noOpOutput = Path.Combine(temp.Root, "verified_noop.unity3d");
        string journalDir = Path.Combine(temp.Root, "journals");
        byte[] originalSourceBytes = File.ReadAllBytes(bundleCopy);

        using var vm = new StructuredEditWorkbenchViewModel(
            initialContainerFilePath: bundleCopy,
            journalDirectoryPath: journalDir);
        Assert.True(vm.ProbeContainer());

        var transforms = vm.EditableObjects.Where(o => o.ClassId == ClassIDType.Transform).Take(2).ToList();
        Assert.True(transforms.Count >= 2);

        long genericPathId = transforms[0].PathId;
        long transformPathId = transforms[1].PathId;

        // Stage GenericSerializedField edit on first Transform
        vm.SelectedObject = transforms[0];
        var posXField = vm.EditableFields.Single(f => f.FieldPath == "m_LocalPosition.x");
        posXField.CurrentValueText = "33.75";
        Assert.True(vm.StageFieldEdit());

        // Stage Transform edit on second Transform
        vm.SelectedObject = transforms[1];
        vm.PositionX = "5.5";
        vm.PositionY = "-2.25";
        vm.PositionZ = "9.0";
        vm.ScaleX = "1.25";
        vm.ScaleY = "1.75";
        vm.ScaleZ = "2.25";
        Assert.True(vm.StageTransformEdit());

        // Preview impact performs dry run without modifying disk
        vm.SelectedCompression = BundleRepackCompressionChoice.Lz4HC;
        Assert.True(await vm.PreviewImpactAsync());
        Assert.True(vm.HasImpactPreview);
        Assert.Equal(2, vm.PreviewAffectedObjectCount);
        Assert.True(vm.PreviewPatchedByteLength > 0);
        Assert.False(File.Exists(editedOutput));

        // Execute Verified Copy commit
        vm.CommitMode = StructuredEditCommitMode.VerifiedCopy;
        vm.OutputCopyPath = editedOutput;
        Assert.True(await vm.ExecuteCommitAsync());

        Assert.True(File.Exists(editedOutput));
        Assert.Equal(originalSourceBytes, File.ReadAllBytes(bundleCopy));
        Assert.True(vm.HasVerificationReport);
        Assert.True(vm.VerificationPassed, vm.VerificationSummary);
        Assert.Empty(vm.VerificationIssues);
        Assert.True(vm.TotalObjectsVerified > 2);
        Assert.True(vm.UntouchedObjectsVerified > 0);
        Assert.Equal(2, vm.EditedObjectsVerified);
        Assert.Equal(vm.TotalObjectsVerified - 2, vm.UntouchedObjectsVerified);
        Assert.True(vm.UntouchedPPtrsVerified > 0);
        Assert.True(vm.BundleNodesVerified >= 1);

        // Verify edited values independently with a brand-new AssetsManager
        using (var checkAm = CreateIsolatedManager())
        {
            checkAm.LoadFiles(editedOutput);
            var sf = Assert.Single(checkAm.assetsFileList);
            var tr0 = Assert.IsAssignableFrom<Transform>(sf.ObjectsDic[genericPathId]);
            Assert.Equal(33.75f, tr0.m_LocalPosition.X, precision: 5);

            var tr1 = Assert.IsAssignableFrom<Transform>(sf.ObjectsDic[transformPathId]);
            Assert.Equal(new Vector3(5.5f, -2.25f, 9.0f), tr1.m_LocalPosition);
            Assert.Equal(new Vector3(1.25f, 1.75f, 2.25f), tr1.m_LocalScale);
        }

        // Now verify 0-edit No-Op Verified Bundle Repack (changing compression to None)
        vm.ClearStagedEdits();
        vm.SelectedCompression = BundleRepackCompressionChoice.None;
        vm.OutputCopyPath = noOpOutput;
        Assert.True(await vm.ExecuteCommitAsync());
        Assert.True(File.Exists(noOpOutput));
        Assert.True(vm.VerificationPassed, vm.VerificationSummary);
        Assert.Equal(0, vm.EditedObjectsVerified);
        Assert.Equal(vm.TotalObjectsVerified, vm.UntouchedObjectsVerified);
    }

    [Fact]
    public async Task TransactionalInPlaceCommit_RequiresExplicitConfirmationAndCreatesBackupJournalAndVerification()
    {
        using var temp = new TempTestDir("as-wb-tx-");
        string liveBundle = CopyFixtureToTemp(BundleFixtureRelativePath, temp.Root, "live_bundle.unity3d");
        string journalDir = Path.Combine(temp.Root, "journals");
        byte[] originalBytes = File.ReadAllBytes(liveBundle);
        string originalSha = AssetEditTarget.ComputeSha256Hex(originalBytes);

        using var vm = new StructuredEditWorkbenchViewModel(
            initialContainerFilePath: liveBundle,
            journalDirectoryPath: journalDir);
        Assert.True(vm.ProbeContainer());
        Assert.Equal(originalSha, vm.SourceSha256);

        var textEntry = vm.EditableObjects.First(o => o.ClassId == ClassIDType.TextAsset);
        long textPathId = textEntry.PathId;
        const string updatedText = "Transactional workbench in-place payload verified cleanly!";

        vm.SelectedObject = textEntry;
        vm.TextAssetContent = updatedText;
        Assert.True(vm.StageTextAssetEdit());
        Assert.Single(vm.StagedEdits);

        // 1. Blocked when ConfirmInPlaceTransaction is false
        vm.CommitMode = StructuredEditCommitMode.TransactionalInPlace;
        vm.SelectedBackupMode = TransactionBackupMode.Required;
        vm.ConfirmInPlaceTransaction = false;

        Assert.False(await vm.ExecuteCommitAsync());
        Assert.False(vm.VerificationPassed);
        Assert.Null(vm.LastTransactionStatus);
        Assert.Equal(originalBytes, File.ReadAllBytes(liveBundle));
        Assert.False(Directory.Exists(journalDir));

        // 2. Confirmed in-place transaction commits with backup, WAL journal, and EditRoundTripVerifier pass
        vm.ConfirmInPlaceTransaction = true;
        Assert.True(await vm.ExecuteCommitAsync());

        Assert.Equal(TransactionStatus.Committed, vm.LastTransactionStatus);
        Assert.True(vm.VerificationPassed, vm.VerificationSummary);
        Assert.Empty(vm.VerificationIssues);
        Assert.Equal(1, vm.EditedObjectsVerified);
        Assert.True(vm.UntouchedObjectsVerified > 0);
        Assert.False(string.IsNullOrWhiteSpace(vm.LastJournalPath));
        Assert.True(File.Exists(vm.LastJournalPath));
        Assert.False(string.IsNullOrWhiteSpace(vm.LastBackupDirectory));
        Assert.True(Directory.Exists(vm.LastBackupDirectory));

        // Verify persisted journal and backup hash match original bytes
        var journal = AssetEditTransaction.ReadJournal(vm.LastJournalPath);
        Assert.Equal(TransactionJournalState.Committed, journal.State);
        var entry = Assert.Single(journal.Entries);
        Assert.NotNull(entry.BackupPath);
        Assert.True(File.Exists(entry.BackupPath));
        Assert.Equal(originalSha, AssetEditTarget.ComputeSha256Hex(File.ReadAllBytes(entry.BackupPath!)));

        // Verify live file was atomically replaced with updated TextAsset
        using (var checkAm = CreateIsolatedManager())
        {
            checkAm.LoadFiles(liveBundle);
            var sf = Assert.Single(checkAm.assetsFileList);
            var ta = Assert.IsType<TextAsset>(sf.ObjectsDic[textPathId]);
            Assert.Equal(updatedText, Encoding.UTF8.GetString(ta.m_Script));
        }

        // Journals list automatically reflects the committed journal
        Assert.Single(vm.Journals);
        Assert.Equal(TransactionJournalState.Committed, vm.Journals[0].State);
        Assert.False(vm.Journals[0].NeedsRecovery);
        Assert.Equal(0, vm.IncompleteJournalCount);
    }

    [Fact]
    public async Task TransactionalInPlaceCommit_WhenTargetModifiedExternallyAfterProbe_ReturnsConcurrentModificationBlocked()
    {
        using var temp = new TempTestDir("as-wb-concur-");
        string liveBundle = CopyFixtureToTemp(BundleFixtureRelativePath, temp.Root, "concurrent_bundle.unity3d");
        string journalDir = Path.Combine(temp.Root, "journals");

        using var vm = new StructuredEditWorkbenchViewModel(
            initialContainerFilePath: liveBundle,
            journalDirectoryPath: journalDir);
        Assert.True(vm.ProbeContainer());

        var transformEntry = vm.EditableObjects.First(o => o.ClassId == ClassIDType.Transform);
        vm.SelectedObject = transformEntry;
        vm.PositionX = "99.5";
        Assert.True(vm.StageTransformEdit());

        // Simulate external concurrent modification on disk after probe
        byte[] externalBytes = File.ReadAllBytes(liveBundle).Concat(new byte[] { 0xAB, 0xCD }).ToArray();
        File.WriteAllBytes(liveBundle, externalBytes);

        vm.CommitMode = StructuredEditCommitMode.TransactionalInPlace;
        vm.ConfirmInPlaceTransaction = true;

        Assert.False(await vm.ExecuteCommitAsync());
        Assert.Equal(TransactionStatus.ConcurrentModificationBlocked, vm.LastTransactionStatus);
        Assert.False(vm.VerificationPassed);

        // External file must remain completely untouched
        Assert.Equal(externalBytes, File.ReadAllBytes(liveBundle));
    }

    [Fact]
    public async Task RefreshJournalsAndRecoverIncompleteJournalsAsync_InspectsAndRecoversIncompleteTransaction()
    {
        using var temp = new TempTestDir("as-wb-recover-");
        string liveFile = Path.Combine(temp.Root, "target_asset.assets");
        string journalDir = Path.Combine(temp.Root, "journals");
        string standaloneSrc = CopyFixtureWithSidecarsToTemp(StandaloneFixtureRelativePath, temp.Root, "orig");
        File.Copy(standaloneSrc, liveFile);

        byte[] originalBytes = File.ReadAllBytes(liveFile);
        string originalSha = AssetEditTarget.ComputeSha256Hex(originalBytes);
        byte[] replacementBytes = (byte[])originalBytes.Clone();
        replacementBytes[^1] ^= 0x5A;

        // Create a real incomplete (RecoveryRequired) journal via deterministic fault injection
        var faultOptions = new AssetEditTransactionOptions
        {
            JournalDirectory = journalDir,
            BackupPolicy = TransactionBackupPolicy.Default,
            FaultInjector = new DelegateTransactionFaultInjector(ctx =>
            {
                if (ctx.Stage == TransactionFaultStage.AfterReplaceFile && ctx.OperationIndex == 0)
                {
                    throw new IOException("Simulated crash immediately after replacing live target.");
                }

                if (ctx.Stage == TransactionFaultStage.DuringRollback && ctx.OperationIndex == 0)
                {
                    throw new IOException("Simulated transient lock preventing immediate rollback.");
                }
            })
        };

        var failedTx = await AssetEditTransaction.ExecuteAsync(
            new[]
            {
                FileEditOperation.FromBytes(
                    liveFile,
                    replacementBytes,
                    expectedOriginalSha256: originalSha,
                    label: "Simulated interrupted edit")
            },
            faultOptions);

        Assert.Equal(TransactionStatus.RecoveryRequired, failedTx.Status);
        Assert.NotEqual(originalSha, AssetEditTarget.ComputeSha256Hex(File.ReadAllBytes(liveFile)));

        // Inspect and recover through StructuredEditWorkbenchViewModel
        using var vm = new StructuredEditWorkbenchViewModel(journalDirectoryPath: journalDir);
        vm.RefreshJournals();

        var journalRow = Assert.Single(vm.Journals);
        Assert.Equal(failedTx.TransactionId, journalRow.TransactionId);
        Assert.Equal(TransactionJournalState.RecoveryRequired, journalRow.State);
        Assert.Equal(1, journalRow.FileCount);
        Assert.True(journalRow.NeedsRecovery);
        Assert.Equal(1, vm.IncompleteJournalCount);
        Assert.Equal(failedTx.JournalPath, journalRow.JournalPath);

        TransactionRecoveryReport? report = await vm.RecoverIncompleteJournalsAsync();
        Assert.NotNull(report);
        Assert.Equal(1, report!.ScannedJournalCount);
        Assert.Equal(1, report.RecoveredCount);
        Assert.Equal(0, report.RecoveryRequiredCount);
        Assert.False(report.HasManualRecoveryRequired);
        Assert.NotEmpty(vm.RecoveryLogEntries);

        // Live file is restored bit-for-bit to original bytes and journal is now RolledBack
        Assert.Equal(originalSha, AssetEditTarget.ComputeSha256Hex(File.ReadAllBytes(liveFile)));
        Assert.Single(vm.Journals);
        Assert.Equal(TransactionJournalState.RolledBack, vm.Journals[0].State);
        Assert.False(vm.Journals[0].NeedsRecovery);
        Assert.Equal(0, vm.IncompleteJournalCount);
    }

    private static AssetsManager CreateIsolatedManager() => new()
    {
        AutoLoadExternalDependencies = false,
        AutoLoadCatalogDependencies = false,
        ReportInputFailures = true,
        LazyLoading = false
    };

    private static string CopyFixtureToTemp(string relativeFixturePath, string tempRoot, string targetFileName)
    {
        string source = UnityFixtureCorpus.File(relativeFixturePath);
        string dest = Path.Combine(tempRoot, targetFileName);
        File.Copy(source, dest, overwrite: true);
        return dest;
    }

    private static string CopyFixtureWithSidecarsToTemp(string relativeFixturePath, string tempRoot, string subDirName)
    {
        string source = UnityFixtureCorpus.File(relativeFixturePath);
        string sourceDir = Path.GetDirectoryName(source)!;
        string destDir = Path.Combine(tempRoot, subDirName);
        Directory.CreateDirectory(destDir);

        string fileName = Path.GetFileName(source);
        string destMain = Path.Combine(destDir, fileName);
        File.Copy(source, destMain, overwrite: true);

        foreach (string suffix in new[] { ".resS", ".resource" })
        {
            string sidecarSrc = Path.Combine(sourceDir, fileName + suffix);
            if (File.Exists(sidecarSrc))
            {
                File.Copy(sidecarSrc, Path.Combine(destDir, fileName + suffix), overwrite: true);
            }
        }

        return destMain;
    }

    private sealed class TempTestDir : IDisposable
    {
        private readonly DirectoryInfo _dir;

        public TempTestDir(string prefix)
        {
            _dir = Directory.CreateTempSubdirectory(prefix);
        }

        public string Root => _dir.FullName;

        public void Dispose()
        {
            try
            {
                if (_dir.Exists)
                {
                    _dir.Delete(recursive: true);
                }
            }
            catch
            {
            }
        }
    }
}

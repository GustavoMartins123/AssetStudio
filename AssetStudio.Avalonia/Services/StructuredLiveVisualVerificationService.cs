#nullable enable
using System;
using System.Buffers;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using AssetStudio.Editing;
using NumericsMatrix4x4 = System.Numerics.Matrix4x4;
using NumericsQuaternion = System.Numerics.Quaternion;
using NumericsVector3 = System.Numerics.Vector3;

namespace AssetStudio.Avalonia.Services;

public sealed record StructuredVisualMaterialEntry(
    string SerializedFileName,
    long PathId,
    string MaterialName,
    RenderedFrame Frame);

public sealed record StructuredVisualTransformEntry(
    string SerializedFileName,
    long PathId,
    NumericsVector3 LocalPosition,
    NumericsQuaternion LocalRotation,
    NumericsVector3 LocalScale,
    NumericsMatrix4x4 WorldMatrix);

public sealed record StructuredVisualSnapshot(
    string Label,
    int FrameSize,
    IReadOnlyList<StructuredVisualMaterialEntry> Materials,
    IReadOnlyList<StructuredVisualTransformEntry> Transforms)
{
    public static readonly StructuredVisualSnapshot Empty = new(
        "Empty",
        0,
        Array.Empty<StructuredVisualMaterialEntry>(),
        Array.Empty<StructuredVisualTransformEntry>());

    public int MaterialCount => Materials.Count;
    public int TransformCount => Transforms.Count;
}

public sealed record StructuredMaterialVisualParity(
    string SerializedFileName,
    long PathId,
    string MaterialName,
    string OriginalSha256,
    string LivePreviewSha256,
    string ReopenedSha256,
    double OriginalVsLiveMae,
    byte OriginalVsLiveMaxDelta,
    double LiveVsReopenedMae,
    byte LiveVsReopenedMaxDelta,
    bool VisualChangedFromOriginal,
    bool ExactParityWithLivePreview);

public sealed record StructuredTransformVisualParity(
    string SerializedFileName,
    long PathId,
    bool ChangedFromOriginal,
    bool ExactParityWithLivePreview,
    float MaxMatrixDelta);

public sealed record StructuredEndToEndVerificationOptions(
    string SourceContainerPath,
    string OutputCopyPath,
    IReadOnlyList<AssetEditCommand> StagedCommands,
    int PreviewFrameSize = 64,
    UnityFsCompressionMode? BundleCompression = null,
    string? BackupFilePath = null,
    string? RollbackManifestPath = null,
    string? PatchPackagePath = null,
    string? PatchPackageId = null,
    string? PatchPackageName = null,
    string? PatchPackageVersion = null,
    AssetEditCapabilityRegistry? CapabilityRegistry = null);

public sealed record StructuredEndToEndVerificationReport(
    bool Passed,
    string SourceContainerPath,
    string OutputCopyPath,
    string SourceSha256Before,
    string SourceSha256After,
    bool SourceUnchanged,
    string OutputSha256,
    long SourceByteLength,
    long OutputByteLength,
    string? BackupFilePath,
    string? RollbackManifestPath,
    string? PatchPackagePath,
    EditRoundTripVerificationReport? RoundTripReport,
    IReadOnlyList<StructuredMaterialVisualParity> MaterialParities,
    IReadOnlyList<StructuredTransformVisualParity> TransformParities,
    int ChangedMaterialCount,
    int ExactParityMaterialCount,
    int DivergentMaterialCount,
    int ExactParityTransformCount,
    int DivergentTransformCount,
    IReadOnlyList<string> Diagnostics,
    string Summary)
{
    public bool AllVisualParitiesExact => DivergentMaterialCount == 0 && DivergentTransformCount == 0;
}

/// <summary>
/// Headless, UI-free service executing deterministic live visual preview capture,
/// non-destructive patching with backup/rollback manifest/optional .asmod package export,
/// fresh isolated AssetsManager reopen validation, and exact post-reopen visual parity comparison.
/// </summary>
public static class StructuredLiveVisualVerificationService
{
    public static StructuredVisualSnapshot CaptureLivePreviewSnapshot(
        string containerFilePath,
        IReadOnlyList<AssetEditCommand>? stagedCommands = null,
        int frameSize = 64,
        string label = "LivePreview")
    {
        if (string.IsNullOrWhiteSpace(containerFilePath))
        {
            throw new ArgumentException("Container file path is required.", nameof(containerFilePath));
        }

        if (frameSize <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(frameSize), "Preview frame size must be positive.");
        }

        string fullPath = Path.GetFullPath(containerFilePath);
        if (!File.Exists(fullPath))
        {
            throw new FileNotFoundException($"Container file not found: '{fullPath}'.", fullPath);
        }

        var commands = stagedCommands ?? Array.Empty<AssetEditCommand>();
        var targetKeys = CollectVisualTargetKeys(commands);

        using var manager = CreateIsolatedAssetsManager();
        manager.LoadFiles(fullPath);

        return CaptureFromLoadedFiles(manager.assetsFileList, targetKeys, commands, frameSize, label);
    }

    public static StructuredVisualSnapshot CaptureBaselineSnapshot(
        string containerFilePath,
        IReadOnlyList<AssetEditCommand>? stagedCommands = null,
        int frameSize = 64) =>
        CaptureLivePreviewSnapshot(
            containerFilePath,
            stagedCommands: null,
            targetKeysOverride: CollectVisualTargetKeys(stagedCommands ?? Array.Empty<AssetEditCommand>()),
            frameSize: frameSize,
            label: "Baseline");

    private static StructuredVisualSnapshot CaptureLivePreviewSnapshot(
        string containerFilePath,
        IReadOnlyList<AssetEditCommand>? stagedCommands,
        HashSet<(string FileName, long PathId)>? targetKeysOverride,
        int frameSize,
        string label)
    {
        string fullPath = Path.GetFullPath(containerFilePath);
        using var manager = CreateIsolatedAssetsManager();
        manager.LoadFiles(fullPath);

        var commands = stagedCommands ?? Array.Empty<AssetEditCommand>();
        var keys = targetKeysOverride ?? CollectVisualTargetKeys(commands);
        return CaptureFromLoadedFiles(manager.assetsFileList, keys, commands, frameSize, label);
    }

    public static StructuredEndToEndVerificationReport RunEndToEndVerification(
        StructuredEndToEndVerificationOptions options,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (string.IsNullOrWhiteSpace(options.SourceContainerPath))
        {
            throw new ArgumentException("SourceContainerPath is required.", nameof(options));
        }

        if (string.IsNullOrWhiteSpace(options.OutputCopyPath))
        {
            throw new ArgumentException("OutputCopyPath is required.", nameof(options));
        }

        if (options.PreviewFrameSize <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "PreviewFrameSize must be positive.");
        }

        cancellationToken.ThrowIfCancellationRequested();

        string sourcePath = Path.GetFullPath(options.SourceContainerPath.Trim());
        string outputPath = Path.GetFullPath(options.OutputCopyPath.Trim());
        if (!File.Exists(sourcePath))
        {
            throw new FileNotFoundException($"Source container not found: '{sourcePath}'.", sourcePath);
        }

        if (string.Equals(sourcePath, outputPath, SafePathValidator.PathComparison))
        {
            throw new InvalidOperationException("OutputCopyPath must differ from SourceContainerPath.");
        }

        var commands = options.StagedCommands ?? Array.Empty<AssetEditCommand>();
        var registry = options.CapabilityRegistry ?? AssetEditCapabilityRegistry.Default;
        var diagnostics = new List<string>();

        var (sourceShaBefore, sourceLength) = HashAndOptionallyCopyFile(sourcePath, destinationPath: null, cancellationToken);

        var targetKeys = CollectVisualTargetKeys(commands);

        // Capture deterministic baseline (pre-edit) and live preview (post-staged-edit) snapshots.
        StructuredVisualSnapshot baselineSnapshot;
        StructuredVisualSnapshot liveSnapshot;
        using (var sourceMgr = CreateIsolatedAssetsManager())
        {
            sourceMgr.LoadFiles(sourcePath);
            baselineSnapshot = CaptureFromLoadedFiles(
                sourceMgr.assetsFileList,
                targetKeys,
                commands: Array.Empty<AssetEditCommand>(),
                options.PreviewFrameSize,
                "Baseline");
            liveSnapshot = CaptureFromLoadedFiles(
                sourceMgr.assetsFileList,
                targetKeys,
                commands,
                options.PreviewFrameSize,
                "LivePreview");
        }

        cancellationToken.ThrowIfCancellationRequested();

        string? writtenBackupPath = null;
        if (!string.IsNullOrWhiteSpace(options.BackupFilePath))
        {
            string backupFull = Path.GetFullPath(options.BackupFilePath.Trim());
            if (string.Equals(backupFull, sourcePath, SafePathValidator.PathComparison))
            {
                throw new InvalidOperationException("BackupFilePath must differ from SourceContainerPath.");
            }
            if (string.Equals(backupFull, outputPath, SafePathValidator.PathComparison))
            {
                throw new InvalidOperationException("BackupFilePath must differ from OutputCopyPath.");
            }
            string? backupDir = Path.GetDirectoryName(backupFull);
            if (!string.IsNullOrEmpty(backupDir))
            {
                Directory.CreateDirectory(backupDir);
            }

            try
            {
                _ = HashAndOptionallyCopyFile(sourcePath, backupFull, cancellationToken);
                writtenBackupPath = backupFull;
            }
            catch
            {
                try { if (File.Exists(backupFull)) File.Delete(backupFull); } catch { }
                throw;
            }
        }

        // Write verified non-destructive edited copy.
        string? outputDir = Path.GetDirectoryName(outputPath);
        if (!string.IsNullOrEmpty(outputDir))
        {
            Directory.CreateDirectory(outputDir);
        }

        EditRoundTripVerifier.WritePatchedContainerCopy(
            sourcePath,
            outputPath,
            commands,
            options.BundleCompression,
            registry);

        cancellationToken.ThrowIfCancellationRequested();

        // Build round-trip expectations and verify via isolated AssetsManager instances.
        var expectations = commands
            .GroupBy(static c => (c.Target.SerializedFileName ?? string.Empty, c.Target.PathId), TargetKeyComparer.Instance)
            .Select(static g =>
            {
                var last = g.Last();
                return new EditedObjectExpectation
                {
                    SerializedFileName = last.Target.SerializedFileName,
                    PathId = last.Target.PathId,
                    ExpectedClassId = last.Target.ClassId,
                    Description = last.Description
                };
            })
            .ToArray();

        EditRoundTripVerificationReport roundTripReport = commands.Count == 0
            ? EditRoundTripVerifier.VerifyNoOpRoundTrip(sourcePath, outputPath)
            : EditRoundTripVerifier.VerifyRoundTrip(sourcePath, outputPath, expectations);

        if (!roundTripReport.Passed)
        {
            diagnostics.Add($"Round-trip verification failed: {roundTripReport.ToSummaryString()}");
        }

        // Capture reopened snapshot from a fresh isolated AssetsManager with no overrides.
        StructuredVisualSnapshot reopenedSnapshot;
        using (var reopenedMgr = CreateIsolatedAssetsManager())
        {
            reopenedMgr.LoadFiles(outputPath);
            reopenedSnapshot = CaptureFromLoadedFiles(
                reopenedMgr.assetsFileList,
                targetKeys,
                commands: Array.Empty<AssetEditCommand>(),
                options.PreviewFrameSize,
                "Reopened");
        }

        // Compare materials and transforms: Baseline vs LivePreview vs Reopened.
        var materialParities = CompareMaterials(baselineSnapshot, liveSnapshot, reopenedSnapshot, diagnostics);
        var transformParities = CompareTransforms(baselineSnapshot, liveSnapshot, reopenedSnapshot, diagnostics);

        int changedMaterials = materialParities.Count(static m => m.VisualChangedFromOriginal);
        int exactMaterials = materialParities.Count(static m => m.ExactParityWithLivePreview);
        int divergentMaterials = materialParities.Count - exactMaterials;
        int exactTransforms = transformParities.Count(static t => t.ExactParityWithLivePreview);
        int divergentTransforms = transformParities.Count - exactTransforms;

        var (outputSha, outputLength) = HashAndOptionallyCopyFile(outputPath, destinationPath: null, cancellationToken);
        var (sourceShaAfter, _) = HashAndOptionallyCopyFile(sourcePath, destinationPath: null, cancellationToken);
        bool sourceUnchanged = string.Equals(sourceShaBefore, sourceShaAfter, StringComparison.Ordinal);
        if (!sourceUnchanged)
        {
            diagnostics.Add("Source container SHA-256 changed during non-destructive verification.");
        }

        // Optional rollback manifest JSON.
        string? writtenManifestPath = null;
        if (!string.IsNullOrWhiteSpace(options.RollbackManifestPath))
        {
            string manifestFull = Path.GetFullPath(options.RollbackManifestPath.Trim());
            string? manifestDir = Path.GetDirectoryName(manifestFull);
            if (!string.IsNullOrEmpty(manifestDir))
            {
                Directory.CreateDirectory(manifestDir);
            }

            WriteRollbackManifest(
                manifestFull,
                sourcePath,
                sourceShaBefore,
                sourceLength,
                outputPath,
                outputSha,
                outputLength,
                writtenBackupPath,
                commands);
            writtenManifestPath = manifestFull;
        }

        // Optional .asmod patch package containing the patched file and structured edit metadata.
        string? writtenPackagePath = null;
        if (!string.IsNullOrWhiteSpace(options.PatchPackagePath))
        {
            string packageFull = Path.GetFullPath(options.PatchPackagePath.Trim());
            string? packageDir = Path.GetDirectoryName(packageFull);
            if (!string.IsNullOrEmpty(packageDir))
            {
                Directory.CreateDirectory(packageDir);
            }

            string sourceRoot = Path.GetDirectoryName(sourcePath) ?? ".";
            string relativeName = Path.GetFileName(sourcePath);
            var structuredTargets = commands
                .Select(static c => new ModPatchStructuredEditTarget(
                    TargetSerializedFileName: c.Target.SerializedFileName,
                    TargetPathId: c.Target.PathId,
                    TargetClassId: (int)c.Target.ClassId,
                    FieldPath: c.FieldPath,
                    StructuredEditKind: c.Kind.ToString(),
                    ExpectedOriginalObjectSha256: c.BeforeState.PayloadSha256,
                    ExpectedNewObjectSha256: c.AfterState.PayloadSha256))
                .ToArray();

            var stagedFile = new ModPatchStagedFile(
                RelativePath: relativeName,
                PatchedSourceFilePath: outputPath,
                AssetSummary: string.Create(CultureInfo.InvariantCulture, $"{commands.Count} structured edit(s)"),
                OperationKind: ModPatchOperationKind.StructuredAssetEdit,
                StructuredEdits: structuredTargets);

            var metadata = new ModPatchMetadata(
                Id: string.IsNullOrWhiteSpace(options.PatchPackageId) ? "assetstudio.workbench.edit" : options.PatchPackageId!,
                Name: string.IsNullOrWhiteSpace(options.PatchPackageName) ? "Workbench Structured Edit" : options.PatchPackageName!,
                Version: string.IsNullOrWhiteSpace(options.PatchPackageVersion) ? "1.0.0" : options.PatchPackageVersion!,
                Description: string.Create(CultureInfo.InvariantCulture, $"Verified structured edit package ({commands.Count} command(s))."));

            ModPatchPackage.CreatePackage(sourceRoot, new[] { stagedFile }, metadata, packageFull, asZipArchive: true);
            writtenPackagePath = packageFull;
        }

        bool passed = roundTripReport.Passed
            && sourceUnchanged
            && divergentMaterials == 0
            && divergentTransforms == 0;

        string summary = string.Create(
            CultureInfo.InvariantCulture,
            $"{(passed ? "PASSED" : "FAILED")} — RoundTrip={roundTripReport.Passed} ({roundTripReport.EditedObjectsVerified} edited, {roundTripReport.UntouchedObjectsVerified} untouched), Materials={exactMaterials}/{materialParities.Count} exact parity ({changedMaterials} visually changed), Transforms={exactTransforms}/{transformParities.Count} exact parity, SourceUnchanged={sourceUnchanged}.");

        return new StructuredEndToEndVerificationReport(
            Passed: passed,
            SourceContainerPath: sourcePath,
            OutputCopyPath: outputPath,
            SourceSha256Before: sourceShaBefore,
            SourceSha256After: sourceShaAfter,
            SourceUnchanged: sourceUnchanged,
            OutputSha256: outputSha,
            SourceByteLength: sourceLength,
            OutputByteLength: outputLength,
            BackupFilePath: writtenBackupPath,
            RollbackManifestPath: writtenManifestPath,
            PatchPackagePath: writtenPackagePath,
            RoundTripReport: roundTripReport,
            MaterialParities: materialParities,
            TransformParities: transformParities,
            ChangedMaterialCount: changedMaterials,
            ExactParityMaterialCount: exactMaterials,
            DivergentMaterialCount: divergentMaterials,
            ExactParityTransformCount: exactTransforms,
            DivergentTransformCount: divergentTransforms,
            Diagnostics: diagnostics,
            Summary: summary);
    }

    private static HashSet<(string FileName, long PathId)> CollectVisualTargetKeys(IReadOnlyList<AssetEditCommand> commands)
    {
        var keys = new HashSet<(string FileName, long PathId)>(TargetKeyComparer.Instance);
        for (int i = 0; i < commands.Count; i++)
        {
            var cmd = commands[i];
            if (cmd == null)
            {
                continue;
            }

            if (cmd.Target.ClassId is ClassIDType.Material or ClassIDType.Transform or ClassIDType.RectTransform)
            {
                keys.Add((cmd.Target.SerializedFileName ?? string.Empty, cmd.Target.PathId));
            }
        }

        return keys;
    }

    private static StructuredVisualSnapshot CaptureFromLoadedFiles(
        IReadOnlyList<SerializedFile> files,
        HashSet<(string FileName, long PathId)> targetKeys,
        IReadOnlyList<AssetEditCommand> commands,
        int frameSize,
        string label)
    {
        if (targetKeys.Count == 0)
        {
            return new StructuredVisualSnapshot(label, frameSize, Array.Empty<StructuredVisualMaterialEntry>(), Array.Empty<StructuredVisualTransformEntry>());
        }

        var materials = new List<StructuredVisualMaterialEntry>();
        var transforms = new List<StructuredVisualTransformEntry>();

        for (int f = 0; f < files.Count; f++)
        {
            var sf = files[f];
            string sfName = sf.fileName ?? string.Empty;

            foreach (var key in targetKeys)
            {
                if (!string.IsNullOrWhiteSpace(key.FileName)
                    && !string.Equals(key.FileName, sfName, StringComparison.OrdinalIgnoreCase)
                    && files.Count > 1)
                {
                    continue;
                }

                if (!sf.TryGetObject(key.PathId, out var obj) || obj == null)
                {
                    continue;
                }

                string entryKeyFileName = !string.IsNullOrWhiteSpace(key.FileName) ? key.FileName : sfName;

                if (obj is Material mat)
                {
                    var liveOverride = commands.Count > 0
                        ? StructuredLivePreviewBridge.TryBuildMaterialLiveOverride(mat, commands, sf)
                        : null;
                    var frame = StructuredLivePreviewBridge.RenderMaterialPreviewFrame(mat, liveOverride, size: frameSize);
                    materials.Add(new StructuredVisualMaterialEntry(entryKeyFileName, mat.m_PathID, mat.m_Name ?? string.Empty, frame));
                }
                else if (obj is Transform tr)
                {
                    var pos = new NumericsVector3(tr.m_LocalPosition.X, tr.m_LocalPosition.Y, tr.m_LocalPosition.Z);
                    var rot = new NumericsQuaternion(tr.m_LocalRotation.X, tr.m_LocalRotation.Y, tr.m_LocalRotation.Z, tr.m_LocalRotation.W);
                    var scale = new NumericsVector3(tr.m_LocalScale.X, tr.m_LocalScale.Y, tr.m_LocalScale.Z);
                    NumericsMatrix4x4 world;

                    if (commands.Count > 0)
                    {
                        var trOverride = StructuredLivePreviewBridge.TryBuildTransformLiveOverride(tr, commands);
                        if (trOverride != null)
                        {
                            world = trOverride.WorldMatrix;
                        }
                        else
                        {
                            world = Scene3DSceneBuilder.ConvertLeftHandedMatrixToRightHanded(
                                Scene3DGizmoMath.BuildUnityLocalMatrixLH(pos, rot, scale));
                        }
                    }
                    else
                    {
                        world = Scene3DSceneBuilder.ConvertLeftHandedMatrixToRightHanded(
                            Scene3DGizmoMath.BuildUnityLocalMatrixLH(pos, rot, scale));
                    }

                    transforms.Add(new StructuredVisualTransformEntry(entryKeyFileName, tr.m_PathID, pos, rot, scale, world));
                }
            }
        }

        return new StructuredVisualSnapshot(label, frameSize, materials, transforms);
    }

    private static IReadOnlyList<StructuredMaterialVisualParity> CompareMaterials(
        StructuredVisualSnapshot baseline,
        StructuredVisualSnapshot live,
        StructuredVisualSnapshot reopened,
        List<string> diagnostics)
    {
        var liveByKey = live.Materials.ToDictionary(static m => (m.SerializedFileName, m.PathId), TargetKeyComparer.Instance);
        var reopenedByKey = reopened.Materials.ToDictionary(static m => (m.SerializedFileName, m.PathId), TargetKeyComparer.Instance);
        var results = new List<StructuredMaterialVisualParity>(baseline.Materials.Count);

        foreach (var baseEntry in baseline.Materials)
        {
            var key = (baseEntry.SerializedFileName, baseEntry.PathId);
            if (!liveByKey.TryGetValue(key, out var liveEntry) || !reopenedByKey.TryGetValue(key, out var reopenedEntry))
            {
                diagnostics.Add($"Material '{baseEntry.MaterialName}' ({key.SerializedFileName}#{key.PathId}) missing in live or reopened snapshot.");
                continue;
            }

            var origVsLive = StructuredLivePreviewBridge.CompareMaterialFrames(baseEntry.Frame, liveEntry.Frame);
            var liveVsReopened = StructuredLivePreviewBridge.CompareMaterialFrames(liveEntry.Frame, reopenedEntry.Frame);
            bool exact = liveVsReopened.AreBitIdentical && liveVsReopened.MaxChannelDelta == 0;
            bool changed = !origVsLive.AreBitIdentical && origVsLive.MaxChannelDelta > 0;

            if (!exact)
            {
                diagnostics.Add(string.Create(
                    CultureInfo.InvariantCulture,
                    $"Material '{baseEntry.MaterialName}' ({key.SerializedFileName}#{key.PathId}) diverged between live preview and reopened copy: MAE={liveVsReopened.Mae:F6}, MaxDelta={liveVsReopened.MaxChannelDelta}."));
            }

            results.Add(new StructuredMaterialVisualParity(
                SerializedFileName: baseEntry.SerializedFileName,
                PathId: baseEntry.PathId,
                MaterialName: baseEntry.MaterialName,
                OriginalSha256: baseEntry.Frame.Sha256Hex,
                LivePreviewSha256: liveEntry.Frame.Sha256Hex,
                ReopenedSha256: reopenedEntry.Frame.Sha256Hex,
                OriginalVsLiveMae: origVsLive.Mae,
                OriginalVsLiveMaxDelta: origVsLive.MaxChannelDelta,
                LiveVsReopenedMae: liveVsReopened.Mae,
                LiveVsReopenedMaxDelta: liveVsReopened.MaxChannelDelta,
                VisualChangedFromOriginal: changed,
                ExactParityWithLivePreview: exact));
        }

        return results;
    }

    private static IReadOnlyList<StructuredTransformVisualParity> CompareTransforms(
        StructuredVisualSnapshot baseline,
        StructuredVisualSnapshot live,
        StructuredVisualSnapshot reopened,
        List<string> diagnostics)
    {
        var liveByKey = live.Transforms.ToDictionary(static t => (t.SerializedFileName, t.PathId), TargetKeyComparer.Instance);
        var reopenedByKey = reopened.Transforms.ToDictionary(static t => (t.SerializedFileName, t.PathId), TargetKeyComparer.Instance);
        var results = new List<StructuredTransformVisualParity>(baseline.Transforms.Count);

        foreach (var baseEntry in baseline.Transforms)
        {
            var key = (baseEntry.SerializedFileName, baseEntry.PathId);
            if (!liveByKey.TryGetValue(key, out var liveEntry) || !reopenedByKey.TryGetValue(key, out var reopenedEntry))
            {
                diagnostics.Add($"Transform ({key.SerializedFileName}#{key.PathId}) missing in live or reopened snapshot.");
                continue;
            }

            float origVsLiveDelta = ComputeMaxMatrixDelta(baseEntry.WorldMatrix, liveEntry.WorldMatrix);
            float liveVsReopenedDelta = ComputeMaxMatrixDelta(liveEntry.WorldMatrix, reopenedEntry.WorldMatrix);
            bool exact = liveVsReopenedDelta <= 1e-5f;
            bool changed = origVsLiveDelta > 1e-5f;

            if (!exact)
            {
                diagnostics.Add(string.Create(
                    CultureInfo.InvariantCulture,
                    $"Transform ({key.SerializedFileName}#{key.PathId}) diverged between live preview and reopened copy: maxMatrixDelta={liveVsReopenedDelta:G6}."));
            }

            results.Add(new StructuredTransformVisualParity(
                SerializedFileName: baseEntry.SerializedFileName,
                PathId: baseEntry.PathId,
                ChangedFromOriginal: changed,
                ExactParityWithLivePreview: exact,
                MaxMatrixDelta: liveVsReopenedDelta));
        }

        return results;
    }

    private static float ComputeMaxMatrixDelta(NumericsMatrix4x4 a, NumericsMatrix4x4 b)
    {
        float max = 0f;
        max = MathF.Max(max, MathF.Abs(a.M11 - b.M11));
        max = MathF.Max(max, MathF.Abs(a.M12 - b.M12));
        max = MathF.Max(max, MathF.Abs(a.M13 - b.M13));
        max = MathF.Max(max, MathF.Abs(a.M14 - b.M14));
        max = MathF.Max(max, MathF.Abs(a.M21 - b.M21));
        max = MathF.Max(max, MathF.Abs(a.M22 - b.M22));
        max = MathF.Max(max, MathF.Abs(a.M23 - b.M23));
        max = MathF.Max(max, MathF.Abs(a.M24 - b.M24));
        max = MathF.Max(max, MathF.Abs(a.M31 - b.M31));
        max = MathF.Max(max, MathF.Abs(a.M32 - b.M32));
        max = MathF.Max(max, MathF.Abs(a.M33 - b.M33));
        max = MathF.Max(max, MathF.Abs(a.M34 - b.M34));
        max = MathF.Max(max, MathF.Abs(a.M41 - b.M41));
        max = MathF.Max(max, MathF.Abs(a.M42 - b.M42));
        max = MathF.Max(max, MathF.Abs(a.M43 - b.M43));
        max = MathF.Max(max, MathF.Abs(a.M44 - b.M44));
        return max;
    }

    private static (string Sha256Hex, long ByteLength) HashAndOptionallyCopyFile(
        string sourcePath,
        string? destinationPath,
        CancellationToken cancellationToken)
    {
        const int bufferSize = 131072;
        using var sourceStream = new FileStream(sourcePath, new FileStreamOptions
        {
            Mode = FileMode.Open,
            Access = FileAccess.Read,
            Share = FileShare.ReadWrite | FileShare.Delete,
            BufferSize = bufferSize,
            Options = FileOptions.SequentialScan
        });
        using var destinationStream = destinationPath != null
            ? new FileStream(destinationPath, new FileStreamOptions
            {
                Mode = FileMode.Create,
                Access = FileAccess.Write,
                Share = FileShare.None,
                BufferSize = bufferSize,
                Options = FileOptions.SequentialScan
            })
            : null;
        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

        byte[] buffer = ArrayPool<byte>.Shared.Rent(bufferSize);
        long totalBytes = 0;
        try
        {
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                int read = sourceStream.Read(buffer, 0, bufferSize);
                if (read <= 0)
                {
                    break;
                }

                hasher.AppendData(buffer, 0, read);
                destinationStream?.Write(buffer, 0, read);
                totalBytes += read;
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }

        return (Convert.ToHexStringLower(hasher.GetHashAndReset()), totalBytes);
    }

    private static void WriteRollbackManifest(
        string manifestPath,
        string sourcePath,
        string sourceSha256,
        long sourceBytes,
        string outputPath,
        string outputSha256,
        long outputBytes,
        string? backupPath,
        IReadOnlyList<AssetEditCommand> commands)
    {
        var payload = new
        {
            schemaVersion = 1,
            createdUtc = DateTimeOffset.UtcNow,
            sourceFileName = Path.GetFileName(sourcePath),
            sourceSha256,
            sourceByteLength = sourceBytes,
            outputFileName = Path.GetFileName(outputPath),
            outputSha256,
            outputByteLength = outputBytes,
            backupFileName = backupPath != null ? Path.GetFileName(backupPath) : null,
            commandCount = commands.Count,
            commands = commands.Select(static c => new
            {
                kind = c.Kind.ToString(),
                serializedFileName = c.Target.SerializedFileName,
                pathId = c.Target.PathId,
                classId = c.Target.ClassId.ToString(),
                fieldPath = c.FieldPath,
                beforeSha256 = c.BeforeState.PayloadSha256,
                afterSha256 = c.AfterState.PayloadSha256
            }).ToArray()
        };

        string json = JsonSerializer.Serialize(payload, new JsonSerializerOptions { WriteIndented = true });
        File.WriteAllText(manifestPath, json, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
    }

    private static AssetsManager CreateIsolatedAssetsManager() => new()
    {
        AutoLoadExternalDependencies = false,
        AutoLoadCatalogDependencies = false,
        ReportInputFailures = true,
        InstanceLogger = new DummyLogger(),
        LazyLoading = false
    };

    private sealed class TargetKeyComparer : IEqualityComparer<(string FileName, long PathId)>
    {
        public static TargetKeyComparer Instance { get; } = new();

        public bool Equals((string FileName, long PathId) x, (string FileName, long PathId) y) =>
            x.PathId == y.PathId
            && string.Equals(x.FileName, y.FileName, StringComparison.OrdinalIgnoreCase);

        public int GetHashCode((string FileName, long PathId) obj) =>
            HashCode.Combine(StringComparer.OrdinalIgnoreCase.GetHashCode(obj.FileName ?? string.Empty), obj.PathId);
    }
}

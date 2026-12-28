#nullable enable
using System;
using System.Collections;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio;
using AssetStudio.Avalonia.Services;
using AssetStudio.Editing;
using UnityObject = AssetStudio.Object;

namespace AssetStudio.Avalonia.Services.Editing;

public sealed record StructuredWorkbenchCapabilityEntry(
    string SerializedFileName,
    AssetClassCapabilityEntry Entry);

public sealed record StructuredWorkbenchObjectDescriptor(
    string SerializedFileName,
    long PathId,
    ClassIDType ClassId,
    string AssetName,
    uint ByteSize,
    bool HasTypeTree,
    EditSupportLevel SupportLevel,
    string SupportReason);

public sealed record StructuredWorkbenchProbeResult(
    bool Success,
    bool IsUnprobedError,
    string ResolvedContainerPath,
    string SuggestedOutputCopyPath,
    ContainerCapabilityProbeResult? ContainerProbe,
    bool CanRepack,
    ContainerStorageKind StorageKind,
    ContainerCompressionKind CompressionKind,
    EditSupportLevel SupportLevel,
    bool IsEditable,
    string SourceSha256,
    long SourceByteLength,
    IReadOnlyList<UnityFsCompressionMode> SupportedOutputCompressions,
    string SupportedOutputCompressionsText,
    IReadOnlyList<ContainerEditCapabilityMatrix> CapabilityMatrices,
    IReadOnlyList<StructuredWorkbenchCapabilityEntry> ClassCapabilities,
    string CapabilityMatrixSummaryText,
    IReadOnlyList<StructuredWorkbenchObjectDescriptor> Objects,
    string Diagnostics,
    string StatusMessage);

public readonly record struct StructuredTransformSnapshot(
    Vector3 Position,
    Quaternion Rotation,
    Vector3 Scale);

public readonly record struct StructuredTransformInput(
    string PositionX,
    string PositionY,
    string PositionZ,
    string RotationX,
    string RotationY,
    string RotationZ,
    string RotationW,
    string ScaleX,
    string ScaleY,
    string ScaleZ);

public readonly record struct StructuredMaterialColorInput(
    string PropertyName,
    Color OriginalColor,
    string RText,
    string GText,
    string BText,
    string AText,
    bool IsModified);

public readonly record struct StructuredMaterialFloatInput(
    string PropertyName,
    float OriginalValue,
    string ValueText,
    bool IsModified);

public sealed record StructuredMaterialInput(
    IReadOnlyList<StructuredMaterialColorInput> Colors,
    IReadOnlyList<StructuredMaterialFloatInput> Floats,
    string RenderQueueText,
    int OriginalRenderQueue,
    bool EnableInstancing,
    bool OriginalEnableInstancing,
    bool DoubleSidedGI,
    bool OriginalDoubleSidedGI);

public sealed record StructuredMaterialSnapshot(
    int CustomRenderQueue,
    bool EnableInstancingVariants,
    bool DoubleSidedGI,
    IReadOnlyList<KeyValuePair<string, Color>> Colors,
    IReadOnlyList<KeyValuePair<string, float>> Floats);

public readonly record struct StructuredExtractedScalarField(
    string FieldPath,
    string TypeName,
    string ValueText);

public sealed record StructuredObjectDetailsResult(
    string? ErrorMessage,
    StructuredTransformSnapshot? Transform,
    string? TextAssetContent,
    StructuredMaterialSnapshot? Material,
    IReadOnlyList<StructuredExtractedScalarField> Fields,
    ManagedReferenceEditLayout? BaseManagedLayout,
    ManagedReferenceEditLayout? PreviewManagedLayout,
    bool HasManagedGraph);

public sealed record StructuredCommandStagingResult(
    bool IsValid,
    AssetEditCommand? Command,
    IReadOnlyList<AssetEditValidationIssue> Issues,
    string ValidationSummary,
    string? StatusMessage);

public sealed record StructuredImpactPreviewResult(
    long SourceByteLength,
    long PatchedByteLength,
    long ByteSizeDelta,
    int AffectedObjectCount,
    IReadOnlyList<string> SidecarFiles,
    IReadOnlyList<string> ValidationIssues,
    string SummaryText);

public sealed record StructuredVerifiedCopyResult(
    string OutputPath,
    int AppliedCommandCount,
    EditRoundTripVerificationReport Report);

public sealed record StructuredTransactionalCommitResult(
    TransactionResult TransactionResult,
    EditRoundTripVerificationReport? VerificationReport);

public sealed record StructuredJournalEntryDescriptor(
    string TransactionId,
    TransactionJournalState State,
    DateTimeOffset CreatedUtc,
    int FileCount,
    bool NeedsRecovery,
    string JournalPath,
    string? FailureReason,
    bool IsCorruptedOrUnreadable);

public sealed record StructuredJournalScanResult(
    IReadOnlyList<StructuredJournalEntryDescriptor> Entries,
    int IncompleteCount,
    string? ErrorMessage);

public sealed record StructuredJournalRecoveryResult(
    TransactionRecoveryReport Report,
    string SummaryText,
    IReadOnlyList<string> LogEntries);

public sealed class StructuredEditWorkbenchService
{
    private readonly AssetEditCapabilityRegistry _capabilityRegistry;

    public StructuredEditWorkbenchService(AssetEditCapabilityRegistry? capabilityRegistry = null)
    {
        _capabilityRegistry = capabilityRegistry ?? AssetEditCapabilityRegistry.Default;
    }

    public AssetEditCapabilityRegistry CapabilityRegistry => _capabilityRegistry;

    public string GetDefaultJournalDirectoryPath() =>
        Path.Combine(DecryptionHelper.GetUserDataDirectory(), "EditTransactions");

    public async Task<StructuredWorkbenchProbeResult> ProbeContainerAsync(
        string? containerFilePath,
        string? currentOutputCopyPath,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(containerFilePath))
        {
            return CreateUnprobedResult("Container file path is empty.");
        }

        string candidatePath = containerFilePath.Trim();
        AssetsManager? preloaded = null;
        UnitySplitArchive? split = null;
        try
        {
            preloaded = await Task.Run(async () =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                string full = Path.GetFullPath(candidatePath);
                if (!File.Exists(full))
                {
                    return null;
                }

                var mgr = CreateIsolatedAssetsManager();
                if (UnitySplitArchive.IsFragment(full))
                {
                    split = UnitySplitArchive.Open(full);
                }

                await LoadWorkbenchFileAsync(mgr, split?.LogicalPath ?? full, cancellationToken).ConfigureAwait(false);
                return mgr;
            }, cancellationToken).ConfigureAwait(false);

            cancellationToken.ThrowIfCancellationRequested();
            return ProbeContainerCore(candidatePath, currentOutputCopyPath, preloaded, split, allowReloadWhenPreloadedEmpty: false);
        }
        finally
        {
            preloaded?.Dispose();
            split?.Dispose();
        }
    }

    public StructuredWorkbenchProbeResult ProbeContainer(
        string? containerFilePath,
        string? currentOutputCopyPath,
        AssetsManager? preloadedManager = null,
        UnitySplitArchive? preloadedSplit = null)
        => ProbeContainerCore(containerFilePath, currentOutputCopyPath, preloadedManager, preloadedSplit, allowReloadWhenPreloadedEmpty: true);

    private StructuredWorkbenchProbeResult ProbeContainerCore(
        string? containerFilePath,
        string? currentOutputCopyPath,
        AssetsManager? preloadedManager,
        UnitySplitArchive? preloadedSplit,
        bool allowReloadWhenPreloadedEmpty)
    {
        if (string.IsNullOrWhiteSpace(containerFilePath))
        {
            return CreateUnprobedResult("Container file path is empty.");
        }

        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(containerFilePath.Trim());
        }
        catch (Exception ex)
        {
            return CreateUnprobedResult($"Invalid container path: {ex.Message}");
        }

        if (!File.Exists(fullPath))
        {
            return CreateUnprobedResult($"Container file does not exist on disk: '{fullPath}'.");
        }

        using var ownedSplit = preloadedSplit == null && UnitySplitArchive.IsFragment(fullPath)
            ? UnitySplitArchive.Open(fullPath)
            : null;
        var split = preloadedSplit ?? ownedSplit;
        if (split != null)
        {
            fullPath = split.FirstPart;
        }

        ContainerCapabilityProbeResult probe = split == null
            ? AssetEditCapabilityRegistry.ProbeContainerCapabilities(fullPath)
            : split.Probe();

        string supportedOutputCompressionsText = probe.SupportedOutputCompressions.Count > 0
            ? string.Join(", ", probe.SupportedOutputCompressions)
            : "None (ReadOnly)";

        string sourceSha256;
        long sourceByteLength;
        if (split != null)
        {
            sourceSha256 = split.Sha256;
            sourceByteLength = split.Length;
        }
        else
        {
            var fingerprint = AssetEditTransaction.CaptureFileFingerprint(fullPath);
            sourceSha256 = fingerprint.Sha256 ?? string.Empty;
            sourceByteLength = fingerprint.Length;
        }

        string suggestedOutputCopyPath = ResolveSuggestedOutputCopyPath(currentOutputCopyPath, fullPath);
        bool storageWritable = probe.CanRepack;

        var diagnostics = new List<string> { probe.DiagnosticReason };
        if (!string.IsNullOrWhiteSpace(probe.ReEncryptProfileId))
        {
            diagnostics.Add($"Reversible encryption profile: {probe.ReEncryptProfileId}.");
        }

        AssetsManager? ownedManager = null;
        try
        {
            AssetsManager activeManager;
            if (preloadedManager != null && (!allowReloadWhenPreloadedEmpty || preloadedManager.assetsFileList.Count > 0))
            {
                activeManager = preloadedManager;
            }
            else
            {
                ownedManager = CreateIsolatedAssetsManager();
                LoadWorkbenchFile(ownedManager, split?.LogicalPath ?? fullPath);
                activeManager = ownedManager;
            }

            List<SerializedFile> matchingFiles = ResolveSerializedFilesForContainer(activeManager, split?.LogicalPath ?? fullPath);
            if (matchingFiles.Count == 0)
            {
                return BuildFallbackProbeFailureResult(
                    fullPath,
                    suggestedOutputCopyPath,
                    probe,
                    sourceSha256,
                    sourceByteLength,
                    supportedOutputCompressionsText,
                    diagnostics,
                    "No SerializedFiles could be loaded from the container.");
            }

            bool anySupported = false;
            bool anyExperimental = false;
            string? firstReadOnlyReason = null;
            var builtMatrices = new List<ContainerEditCapabilityMatrix>(matchingFiles.Count);
            var classCapabilities = new List<StructuredWorkbenchCapabilityEntry>();
            var objects = new List<StructuredWorkbenchObjectDescriptor>();

            foreach (var sf in matchingFiles)
            {
                string sfName = sf.fileName ?? Path.GetFileName(fullPath);
                ContainerEditCapabilityMatrix matrix = _capabilityRegistry.BuildContainerMatrix(sf, probe);
                builtMatrices.Add(matrix);
                foreach (AssetClassCapabilityEntry classCap in matrix.ClassCapabilities)
                {
                    classCapabilities.Add(new StructuredWorkbenchCapabilityEntry(sfName, classCap));
                }

                foreach (var objInfo in sf.m_Objects)
                {
                    var assessment = _capabilityRegistry.AssessSerializedFileObject(
                        sf,
                        objInfo,
                        commandKind: null,
                        compressionKind: probe.CompressionKind,
                        storageKind: probe.StorageKind);

                    if (assessment.SupportLevel == EditSupportLevel.Supported)
                    {
                        anySupported = true;
                    }
                    else if (assessment.SupportLevel == EditSupportLevel.Experimental)
                    {
                        anyExperimental = true;
                    }
                    else if (firstReadOnlyReason == null)
                    {
                        firstReadOnlyReason = assessment.Reason;
                    }

                    string assetName = ResolveObjectDisplayName(sf, objInfo);
                    bool hasTypeTree = objInfo.serializedType?.m_Type is { m_Nodes.Count: > 0 };

                    objects.Add(new StructuredWorkbenchObjectDescriptor(
                        SerializedFileName: sfName,
                        PathId: objInfo.m_PathID,
                        ClassId: (ClassIDType)objInfo.classID,
                        AssetName: assetName,
                        ByteSize: objInfo.byteSize,
                        HasTypeTree: hasTypeTree,
                        SupportLevel: assessment.SupportLevel,
                        SupportReason: assessment.Reason));
                }
            }

            EditSupportLevel supportLevel;
            bool isEditable;
            if (!storageWritable)
            {
                supportLevel = EditSupportLevel.ReadOnly;
                isEditable = false;
            }
            else if (anySupported)
            {
                supportLevel = EditSupportLevel.Supported;
                isEditable = true;
            }
            else if (anyExperimental)
            {
                supportLevel = EditSupportLevel.Experimental;
                isEditable = true;
            }
            else
            {
                supportLevel = EditSupportLevel.ReadOnly;
                isEditable = false;
                if (!string.IsNullOrWhiteSpace(firstReadOnlyReason))
                {
                    diagnostics.Add(firstReadOnlyReason);
                }
            }

            string matrixSummary = BuildCapabilityMatrixSummaryText(
                builtMatrices,
                classCapabilities,
                supportedOutputCompressionsText);

            diagnostics.Add(string.Create(
                CultureInfo.InvariantCulture,
                $"Loaded {matchingFiles.Count} SerializedFile(s), {objects.Count} object(s)."));
            string diagText = string.Join(" ", diagnostics);
            string statusMessage = string.Create(
                CultureInfo.InvariantCulture,
                $"Probed '{Path.GetFileName(fullPath)}': {probe.StorageKind} ({probe.CompressionKind}), {supportLevel}, {objects.Count} object(s).");

            return new StructuredWorkbenchProbeResult(
                Success: true,
                IsUnprobedError: false,
                ResolvedContainerPath: fullPath,
                SuggestedOutputCopyPath: suggestedOutputCopyPath,
                ContainerProbe: probe,
                CanRepack: probe.CanRepack,
                StorageKind: probe.StorageKind,
                CompressionKind: probe.CompressionKind,
                SupportLevel: supportLevel,
                IsEditable: isEditable,
                SourceSha256: sourceSha256,
                SourceByteLength: sourceByteLength,
                SupportedOutputCompressions: probe.SupportedOutputCompressions,
                SupportedOutputCompressionsText: supportedOutputCompressionsText,
                CapabilityMatrices: builtMatrices.AsReadOnly(),
                ClassCapabilities: classCapabilities,
                CapabilityMatrixSummaryText: matrixSummary,
                Objects: objects,
                Diagnostics: diagText,
                StatusMessage: statusMessage);
        }
        catch (Exception ex)
        {
            return BuildFallbackProbeFailureResult(
                fullPath,
                suggestedOutputCopyPath,
                probe,
                sourceSha256,
                sourceByteLength,
                supportedOutputCompressionsText,
                diagnostics,
                $"Failed to inspect container: {ex.Message}");
        }
        finally
        {
            ownedManager?.Dispose();
        }
    }

    public bool ValidateCompressionForContainer(
        ContainerCapabilityProbeResult? probe,
        UnityFsCompressionMode? requested,
        out string errorMessage)
    {
        errorMessage = string.Empty;
        if (!requested.HasValue || probe == null)
        {
            return true;
        }

        IReadOnlyList<UnityFsCompressionMode> supported = probe.SupportedOutputCompressions;
        if (supported.Count == 0)
        {
            errorMessage = $"Container '{Path.GetFileName(probe.FilePath)}' is ReadOnly and does not support repacking with '{requested.Value}': {probe.DiagnosticReason}";
            return false;
        }

        if (!supported.Contains(requested.Value))
        {
            string containerLabel = !string.IsNullOrWhiteSpace(probe.BundleSignature)
                ? $"{probe.BundleSignature} v{probe.BundleFormatVersion?.ToString(CultureInfo.InvariantCulture) ?? "?"}"
                : probe.StorageKind.ToString();
            errorMessage = $"Compression '{requested.Value}' is not supported for {containerLabel}. Supported output compression(s): {string.Join(", ", supported)}. Select 'Preserve Source Compression' or a supported codec.";
            return false;
        }

        return true;
    }

    public StructuredObjectDetailsResult InspectObject(
        string containerFilePath,
        string serializedFileName,
        long pathId,
        ManagedReferenceEditSpec? pendingManagedGraphSpec)
    {
        if (string.IsNullOrWhiteSpace(containerFilePath) || !File.Exists(containerFilePath))
        {
            return EmptyObjectDetails();
        }

        using var split = UnitySplitArchive.IsFragment(containerFilePath)
            ? UnitySplitArchive.Open(containerFilePath)
            : null;
        using var isolated = CreateIsolatedAssetsManager();
        try
        {
            LoadWorkbenchFile(isolated, split?.LogicalPath ?? containerFilePath);
        }
        catch (Exception ex)
        {
            return EmptyObjectDetails($"Failed to inspect selected object: {ex.Message}");
        }

        SerializedFile? sf = FindSerializedFile(isolated, serializedFileName);
        return BuildObjectDetails(sf, pathId, pendingManagedGraphSpec);
    }

    internal async Task<StructuredObjectDetailsResult> InspectObjectAsync(
        string containerFilePath,
        string serializedFileName,
        long pathId,
        ManagedReferenceEditSpec? pendingManagedGraphSpec,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(containerFilePath) || !File.Exists(containerFilePath))
        {
            return EmptyObjectDetails();
        }

        using var split = UnitySplitArchive.IsFragment(containerFilePath)
            ? UnitySplitArchive.Open(containerFilePath)
            : null;
        using var isolated = CreateIsolatedAssetsManager();
        try
        {
            await LoadWorkbenchFileAsync(isolated, split?.LogicalPath ?? containerFilePath, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return EmptyObjectDetails($"Failed to inspect selected object: {ex.Message}");
        }

        cancellationToken.ThrowIfCancellationRequested();
        SerializedFile? sf = FindSerializedFile(isolated, serializedFileName);
        return BuildObjectDetails(sf, pathId, pendingManagedGraphSpec);
    }

    private static StructuredObjectDetailsResult BuildObjectDetails(
        SerializedFile? sf,
        long pathId,
        ManagedReferenceEditSpec? pendingManagedGraphSpec)
    {
        if (sf == null || !sf.ObjectInfoDic.TryGetValue(pathId, out var objInfo))
        {
            return EmptyObjectDetails();
        }

        StructuredTransformSnapshot? transformSnapshot = null;
        string? textAssetContent = null;
        StructuredMaterialSnapshot? materialSnapshot = null;
        UnityObject? resolvedObj = null;

        if (sf.TryGetObject(pathId, out var obj) && obj != null)
        {
            resolvedObj = obj;
            if (obj is Transform tr)
            {
                transformSnapshot = new StructuredTransformSnapshot(
                    tr.m_LocalPosition,
                    tr.m_LocalRotation,
                    tr.m_LocalScale);
            }
            else if (obj is TextAsset ta)
            {
                textAssetContent = ta.m_Script != null ? Encoding.UTF8.GetString(ta.m_Script) : string.Empty;
            }
            else if (obj is Material mat)
            {
                var colors = new List<KeyValuePair<string, Color>>();
                if (mat.m_SavedProperties?.m_Colors != null)
                {
                    foreach (var kv in mat.m_SavedProperties.m_Colors)
                    {
                        if (!string.IsNullOrWhiteSpace(kv.Key))
                        {
                            colors.Add(new KeyValuePair<string, Color>(kv.Key, kv.Value));
                        }
                    }
                }

                var floats = new List<KeyValuePair<string, float>>();
                if (mat.m_SavedProperties?.m_Floats != null)
                {
                    foreach (var kv in mat.m_SavedProperties.m_Floats)
                    {
                        if (!string.IsNullOrWhiteSpace(kv.Key))
                        {
                            floats.Add(new KeyValuePair<string, float>(kv.Key, kv.Value));
                        }
                    }
                }

                materialSnapshot = new StructuredMaterialSnapshot(
                    mat.m_CustomRenderQueue,
                    mat.m_EnableInstancingVariants,
                    mat.m_DoubleSidedGI,
                    colors,
                    floats);
            }
        }

        string? errorMessage = null;
        var extracted = new List<StructuredExtractedScalarField>();
        ManagedReferenceEditLayout? baseManagedLayout = null;
        ManagedReferenceEditLayout? previewManagedLayout = null;
        bool hasManagedGraph = false;

        var typeTree = objInfo.serializedType?.m_Type;
        if (typeTree is { m_Nodes.Count: > 0 })
        {
            try
            {
                using var clonedReader = sf.reader.Clone();
                var objReader = new ObjectReader(clonedReader, sf, objInfo);
                objReader.Reset();
                var parsed = TypeTreeHelper.ReadType(typeTree, objReader);
                extracted = ExtractEditableFields(typeTree, parsed);
                var managed = ManagedReferenceEditLayout.Resolve(sf, typeTree, parsed);
                if (managed != null)
                {
                    if (resolvedObj is MonoBehaviour)
                    {
                        baseManagedLayout = managed;
                        previewManagedLayout = pendingManagedGraphSpec == null
                            ? managed
                            : ManagedReferenceEditor.Preview(sf, typeTree, parsed, pendingManagedGraphSpec);
                        hasManagedGraph = true;
                    }

                    foreach (var payload in managed.Entries)
                    {
                        var members = payload.Schema.m_Nodes;
                        var ends = TypeTreeHelper.GetNextSiblingTable(members);
                        for (int idx = 1; idx < members.Count; idx++)
                        {
                            if (members[idx].m_Type == "ManagedReferencesRegistry")
                            {
                                idx = ends[idx] - 1;
                                continue;
                            }

                            ExtractNode(members, ends, ref idx, payload.Path, payload.Data, extracted, 0);
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                errorMessage = $"Could not extract TypeTree fields: {ex.Message}";
            }
        }

        return new StructuredObjectDetailsResult(
            ErrorMessage: errorMessage,
            Transform: transformSnapshot,
            TextAssetContent: textAssetContent,
            Material: materialSnapshot,
            Fields: extracted,
            BaseManagedLayout: baseManagedLayout,
            PreviewManagedLayout: previewManagedLayout,
            HasManagedGraph: hasManagedGraph);
    }

    public StructuredCommandStagingResult StageManagedGraph(
        string containerFilePath,
        string serializedFileName,
        long pathId,
        ClassIDType classId,
        ManagedReferenceEditSpec spec,
        ContainerCompressionKind compressionKind,
        ContainerStorageKind storageKind)
    {
        ArgumentNullException.ThrowIfNull(spec);
        return WithIsolatedSelectedObject(
            containerFilePath,
            serializedFileName,
            pathId,
            classId,
            (sf, _, obj) =>
            {
                if (obj is not MonoBehaviour mono)
                {
                    throw new InvalidDataException("A MonoBehaviour is required.");
                }

                var command = AssetEditCommand.CreateModifyManagedReferences(mono, spec, containerFilePath);
                return ValidateCommand(command, mono, sf, compressionKind, storageKind);
            });
    }

    public StructuredCommandStagingResult StageGenericFields(
        string containerFilePath,
        string serializedFileName,
        long pathId,
        ClassIDType classId,
        IReadOnlyList<GenericSerializedFieldPatch> patches,
        ContainerCompressionKind compressionKind,
        ContainerStorageKind storageKind)
    {
        return WithIsolatedSelectedObject(
            containerFilePath,
            serializedFileName,
            pathId,
            classId,
            (sf, _, obj) =>
            {
                var command = AssetEditCommand.CreateGenericSerializedField(
                    obj,
                    patches,
                    containerFilePath: containerFilePath);

                return ValidateCommand(command, obj, sf, compressionKind, storageKind);
            });
    }

    public StructuredCommandStagingResult StageTransform(
        string containerFilePath,
        string serializedFileName,
        long pathId,
        ClassIDType classId,
        StructuredTransformInput input,
        StructuredTransformSnapshot original,
        ContainerCompressionKind compressionKind,
        ContainerStorageKind storageKind)
    {
        var parseIssues = new List<AssetEditValidationIssue>();
        bool posXOk = TryParseTransformFloat(input.PositionX, "m_LocalPosition.x", parseIssues, out float px);
        bool posYOk = TryParseTransformFloat(input.PositionY, "m_LocalPosition.y", parseIssues, out float py);
        bool posZOk = TryParseTransformFloat(input.PositionZ, "m_LocalPosition.z", parseIssues, out float pz);

        bool rotXOk = TryParseTransformFloat(input.RotationX, "m_LocalRotation.x", parseIssues, out float rx);
        bool rotYOk = TryParseTransformFloat(input.RotationY, "m_LocalRotation.y", parseIssues, out float ry);
        bool rotZOk = TryParseTransformFloat(input.RotationZ, "m_LocalRotation.z", parseIssues, out float rz);
        bool rotWOk = TryParseTransformFloat(input.RotationW, "m_LocalRotation.w", parseIssues, out float rw);

        bool sclXOk = TryParseTransformFloat(input.ScaleX, "m_LocalScale.x", parseIssues, out float sx);
        bool sclYOk = TryParseTransformFloat(input.ScaleY, "m_LocalScale.y", parseIssues, out float sy);
        bool sclZOk = TryParseTransformFloat(input.ScaleZ, "m_LocalScale.z", parseIssues, out float sz);

        if (parseIssues.Count > 0 || !posXOk || !posYOk || !posZOk || !rotXOk || !rotYOk || !rotZOk || !rotWOk || !sclXOk || !sclYOk || !sclZOk)
        {
            return new StructuredCommandStagingResult(
                IsValid: false,
                Command: null,
                Issues: parseIssues,
                ValidationSummary: "Transform validation failed.",
                StatusMessage: null);
        }

        var newPos = new Vector3(px, py, pz);
        var newRot = new Quaternion(rx, ry, rz, rw);
        var newScale = new Vector3(sx, sy, sz);

        bool posChanged = !Vector3BitEqual(newPos, original.Position);
        bool rotChanged = !QuaternionBitEqual(newRot, original.Rotation);
        bool scaleChanged = !Vector3BitEqual(newScale, original.Scale);

        var spec = new TransformEditSpec
        {
            LocalPosition = posChanged ? newPos : (!rotChanged && !scaleChanged ? newPos : null),
            LocalRotation = rotChanged ? newRot : null,
            LocalScale = scaleChanged ? newScale : null
        };

        return WithIsolatedSelectedObject(
            containerFilePath,
            serializedFileName,
            pathId,
            classId,
            (sf, _, obj) =>
            {
                if (obj is not Transform transform)
                {
                    return SingleIssueFailure("TYPE_MISMATCH", $"Expected Transform object at PathID {pathId}, found {obj.type}.");
                }

                var command = AssetEditCommand.CreateModifyTransform(
                    transform,
                    spec,
                    containerFilePath: containerFilePath);

                return ValidateCommand(command, transform, sf, compressionKind, storageKind);
            });
    }

    public StructuredCommandStagingResult StageTextAsset(
        string containerFilePath,
        string serializedFileName,
        long pathId,
        ClassIDType classId,
        string content,
        ContainerCompressionKind compressionKind,
        ContainerStorageKind storageKind)
    {
        return WithIsolatedSelectedObject(
            containerFilePath,
            serializedFileName,
            pathId,
            classId,
            (sf, _, obj) =>
            {
                if (obj is not TextAsset textAsset)
                {
                    return SingleIssueFailure("TYPE_MISMATCH", $"Expected TextAsset object at PathID {pathId}, found {obj.type}.");
                }

                var command = AssetEditCommand.CreateReplaceTextAsset(
                    textAsset,
                    content ?? string.Empty,
                    containerFilePath: containerFilePath);

                return ValidateCommand(command, textAsset, sf, compressionKind, storageKind);
            });
    }

    public StructuredCommandStagingResult StageMaterialFromInputs(
        string containerFilePath,
        string serializedFileName,
        long pathId,
        ClassIDType classId,
        StructuredMaterialInput input,
        ContainerCompressionKind compressionKind,
        ContainerStorageKind storageKind)
    {
        ArgumentNullException.ThrowIfNull(input);

        var parseIssues = new List<AssetEditValidationIssue>();
        Dictionary<string, Color>? colors = null;
        foreach (var row in input.Colors)
        {
            if (!row.IsModified)
            {
                continue;
            }

            if (!TryParseColor(row.RText, row.GText, row.BText, row.AText, out var color))
            {
                parseIssues.Add(new AssetEditValidationIssue(
                    "INVALID_MATERIAL_COLOR",
                    AssetEditValidationSeverity.Error,
                    $"Invalid RGBA values for Material color '{row.PropertyName}'.",
                    $"m_SavedProperties.m_Colors.{row.PropertyName}"));
                continue;
            }

            colors ??= new Dictionary<string, Color>(StringComparer.Ordinal);
            colors[row.PropertyName] = color;
        }

        Dictionary<string, float>? floats = null;
        foreach (var row in input.Floats)
        {
            if (!row.IsModified)
            {
                continue;
            }

            if (!TryParseFiniteFloat(row.ValueText, out float value))
            {
                parseIssues.Add(new AssetEditValidationIssue(
                    "INVALID_MATERIAL_FLOAT",
                    AssetEditValidationSeverity.Error,
                    $"Invalid floating-point value '{row.ValueText}' for Material float '{row.PropertyName}'.",
                    $"m_SavedProperties.m_Floats.{row.PropertyName}"));
                continue;
            }

            floats ??= new Dictionary<string, float>(StringComparer.Ordinal);
            floats[row.PropertyName] = value;
        }

        int? customRenderQueue = null;
        if (!int.TryParse((input.RenderQueueText ?? string.Empty).Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsedQueue))
        {
            parseIssues.Add(new AssetEditValidationIssue(
                "INVALID_RENDER_QUEUE",
                AssetEditValidationSeverity.Error,
                $"CustomRenderQueue '{input.RenderQueueText}' is not a valid 32-bit integer.",
                "m_CustomRenderQueue"));
        }
        else if (parsedQueue != input.OriginalRenderQueue)
        {
            customRenderQueue = parsedQueue;
        }

        bool? enableInstancing = input.EnableInstancing != input.OriginalEnableInstancing
            ? input.EnableInstancing
            : null;
        bool? doubleSidedGI = input.DoubleSidedGI != input.OriginalDoubleSidedGI
            ? input.DoubleSidedGI
            : null;

        if (parseIssues.Count > 0)
        {
            return new StructuredCommandStagingResult(
                IsValid: false,
                Command: null,
                Issues: parseIssues,
                ValidationSummary: "Material property validation failed.",
                StatusMessage: null);
        }

        var spec = new MaterialEditSpec
        {
            Colors = colors,
            Floats = floats,
            CustomRenderQueue = customRenderQueue,
            EnableInstancingVariants = enableInstancing,
            DoubleSidedGI = doubleSidedGI
        };

        if ((colors == null || colors.Count == 0)
            && (floats == null || floats.Count == 0)
            && !customRenderQueue.HasValue
            && !enableInstancing.HasValue
            && !doubleSidedGI.HasValue)
        {
            return SingleIssueFailure(
                "NO_MATERIAL_CHANGES",
                "Modify at least one Material color, float, render queue, or flag before staging.");
        }

        return StageMaterial(containerFilePath, serializedFileName, pathId, classId, spec, compressionKind, storageKind);
    }

    public StructuredCommandStagingResult StageMaterial(
        string containerFilePath,
        string serializedFileName,
        long pathId,
        ClassIDType classId,
        MaterialEditSpec spec,
        ContainerCompressionKind compressionKind,
        ContainerStorageKind storageKind)
    {
        ArgumentNullException.ThrowIfNull(spec);
        return WithIsolatedSelectedObject(
            containerFilePath,
            serializedFileName,
            pathId,
            classId,
            (sf, _, obj) =>
            {
                if (obj is not Material material)
                {
                    return SingleIssueFailure("TYPE_MISMATCH", $"Expected Material object at PathID {pathId}, found {obj.type}.");
                }

                var command = AssetEditCommand.CreateModifyMaterialProperty(
                    material,
                    spec,
                    containerFilePath: containerFilePath);

                return ValidateCommand(command, material, sf, compressionKind, storageKind);
            });
    }

    public async Task<StructuredImpactPreviewResult> PreviewImpactAsync(
        string sourcePath,
        long sourceByteLength,
        IReadOnlyList<AssetEditCommand> coalescedCommands,
        int totalStagedCount,
        UnityFsCompressionMode? targetCompression,
        CancellationToken cancellationToken = default)
    {
        ContainerPatchResult patchResult = await Task.Run(
            () => EditRoundTripVerifier.BuildPatchedContainerBytes(
                sourcePath,
                coalescedCommands,
                targetCompression,
                _capabilityRegistry),
            cancellationToken).ConfigureAwait(false);

        long patchedLen = patchResult.ContainerBytes.LongLength;
        long delta = patchedLen - sourceByteLength;
        int affectedObjects = coalescedCommands
            .Select(static c => (c.Target.SerializedFileName, c.Target.PathId))
            .Distinct()
            .Count();

        string[] sidecars = patchResult.UpdatedSidecarFiles.Keys
            .OrderBy(static k => k, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        var validationMessages = new List<string>();
        foreach (var validation in patchResult.ValidationResults)
        {
            foreach (var issue in validation.Issues)
            {
                validationMessages.Add(FormatValidationIssue(issue));
            }
        }

        string deltaText = FormatByteDelta(delta);
        string compressionNote = patchResult.AppliedBundleCompression.HasValue
            ? patchResult.AppliedBundleCompression.Value.ToString()
            : "Standalone";
        string modeLabel = coalescedCommands.Count == 0
            ? "No-Op Repack"
            : string.Create(CultureInfo.InvariantCulture, $"{totalStagedCount} staged ({coalescedCommands.Count} coalesced) across {affectedObjects} object(s)");

        string summaryText = string.Create(
            CultureInfo.InvariantCulture,
            $"Impact Preview Ready — {modeLabel}. Size: {sourceByteLength:N0} -> {patchedLen:N0} bytes ({deltaText}), Sidecars: {sidecars.Length}, Compression: {compressionNote}.");

        return new StructuredImpactPreviewResult(
            SourceByteLength: sourceByteLength,
            PatchedByteLength: patchedLen,
            ByteSizeDelta: delta,
            AffectedObjectCount: affectedObjects,
            SidecarFiles: sidecars,
            ValidationIssues: validationMessages,
            SummaryText: summaryText);
    }

    public async Task<StructuredVerifiedCopyResult> ExecuteVerifiedCopyAsync(
        string sourcePath,
        string outputPath,
        IReadOnlyList<AssetEditCommand> coalescedCommands,
        UnityFsCompressionMode? targetCompression,
        CancellationToken cancellationToken = default)
    {
        IReadOnlyList<EditedObjectExpectation> expectations = BuildExpectations(coalescedCommands);

        return await Task.Run(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            ContainerPatchResult patch = EditRoundTripVerifier.WritePatchedContainerCopy(
                sourcePath,
                outputPath,
                coalescedCommands,
                targetCompression,
                _capabilityRegistry);

            cancellationToken.ThrowIfCancellationRequested();
            EditRoundTripVerificationReport verification = coalescedCommands.Count == 0
                ? EditRoundTripVerifier.VerifyNoOpRoundTrip(sourcePath, outputPath)
                : EditRoundTripVerifier.VerifyRoundTrip(sourcePath, outputPath, expectations);

            return new StructuredVerifiedCopyResult(
                OutputPath: outputPath,
                AppliedCommandCount: patch.AppliedCommandCount,
                Report: verification);
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task<StructuredTransactionalCommitResult> ExecuteTransactionalInPlaceAsync(
        string sourcePath,
        string journalDir,
        string expectedSourceSha,
        IReadOnlyList<AssetEditCommand> coalescedCommands,
        UnityFsCompressionMode? targetCompression,
        TransactionBackupMode backupMode,
        CancellationToken cancellationToken = default)
    {
        IReadOnlyList<EditedObjectExpectation> expectations = BuildExpectations(coalescedCommands);
        TransactionBackupPolicy backupPolicy = new() { Mode = backupMode };
        EditRoundTripVerificationReport? capturedReport = null;

        TransactionResult txResult = await Task.Run(async () =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (UnitySplitArchive.IsFragment(sourcePath))
            {
                using var split = UnitySplitArchive.Open(sourcePath);
                if (!string.Equals(split.Sha256, expectedSourceSha, StringComparison.OrdinalIgnoreCase))
                {
                    return new TransactionResult
                    {
                        Status = TransactionStatus.ConcurrentModificationBlocked,
                        FailureReason = "Split archive changed since the last probe."
                    };
                }

                return await split.CommitAsync(
                    coalescedCommands,
                    sourcePath,
                    new AssetEditTransactionOptions
                    {
                        JournalDirectory = journalDir,
                        BackupPolicy = backupPolicy
                    },
                    true,
                    targetCompression,
                    _capabilityRegistry,
                    report => capturedReport = report,
                    cancellationToken).ConfigureAwait(false);
            }

            FileFingerprint liveFp = AssetEditTransaction.CaptureFileFingerprint(sourcePath);
            if (!liveFp.Exists || !string.Equals(liveFp.Sha256, expectedSourceSha, StringComparison.OrdinalIgnoreCase))
            {
                var concurrencyCheckOptions = new AssetEditTransactionOptions
                {
                    JournalDirectory = journalDir,
                    BackupPolicy = backupPolicy
                };
                var checkOp = FileEditOperation.FromBytes(
                    sourcePath,
                    Array.Empty<byte>(),
                    expectedOriginalSha256: expectedSourceSha,
                    allowCreateNew: false,
                    label: Path.GetFileName(sourcePath));
                return await AssetEditTransaction
                    .ExecuteAsync(new[] { checkOp }, concurrencyCheckOptions, cancellationToken)
                    .ConfigureAwait(false);
            }

            ContainerPatchResult patch = EditRoundTripVerifier.BuildPatchedContainerBytes(
                sourcePath,
                coalescedCommands,
                targetCompression,
                _capabilityRegistry);

            var operations = new List<FileEditOperation>(1 + patch.UpdatedSidecarFiles.Count)
            {
                FileEditOperation.FromBytes(
                    sourcePath,
                    patch.ContainerBytes,
                    expectedOriginalSha256: expectedSourceSha,
                    allowCreateNew: false,
                    label: Path.GetFileName(sourcePath))
            };

            string sourceDir = Path.GetDirectoryName(sourcePath)
                ?? throw new InvalidOperationException($"Source path '{sourcePath}' has no parent directory.");

            foreach (var kv in patch.UpdatedSidecarFiles)
            {
                string sidecarFileName = Path.GetFileName(kv.Key);
                string sidecarTargetPath = Path.Combine(sourceDir, sidecarFileName);
                FileFingerprint sidecarFp = AssetEditTransaction.CaptureFileFingerprint(sidecarTargetPath);
                operations.Add(FileEditOperation.FromBytes(
                    sidecarTargetPath,
                    kv.Value,
                    expectedOriginalSha256: sidecarFp.Exists ? sidecarFp.Sha256 : null,
                    allowCreateNew: !sidecarFp.Exists,
                    label: sidecarFileName));
            }

            var txOptions = new AssetEditTransactionOptions
            {
                JournalDirectory = journalDir,
                BackupPolicy = backupPolicy,
                StagedFileVerifier = async (ctx, ct) =>
                {
                    StagedFileVerificationResult containerCheck = await AssetEditTransaction
                        .VerifyStagedUnityContainer(ctx, ct)
                        .ConfigureAwait(false);
                    if (!containerCheck.IsValid)
                    {
                        return containerCheck;
                    }

                    if (ctx.OperationIndex != 0)
                    {
                        return containerCheck;
                    }

                    EditRoundTripVerificationReport report = VerifyStagedContainerAgainstOriginal(
                        sourcePath,
                        ctx,
                        coalescedCommands.Count == 0,
                        expectations,
                        patch.UpdatedSidecarFiles.Count > 0);
                    capturedReport = report;

                    if (!report.Passed)
                    {
                        string[] diagIssues = report.Issues
                            .Select(static i => $"[{i.Code}] {i.Message}")
                            .ToArray();
                        return StagedFileVerificationResult.Failed(report.ToSummaryString(), diagIssues);
                    }

                    return StagedFileVerificationResult.Passed(
                        loadedSerializedFileCount: report.WrittenSerializedFileCount,
                        loadedObjectCount: report.TotalObjectsVerified,
                        diagnostics: new[] { report.ToSummaryString() });
                }
            };

            return await AssetEditTransaction.ExecuteAsync(operations, txOptions, cancellationToken).ConfigureAwait(false);
        }, cancellationToken).ConfigureAwait(false);

        return new StructuredTransactionalCommitResult(txResult, capturedReport);
    }

    public async Task<StructuredEndToEndVerificationReport> RunEndToEndVerificationAsync(
        string sourcePath,
        string outputPath,
        IReadOnlyList<AssetEditCommand> coalescedCommands,
        UnityFsCompressionMode? targetCompression,
        CancellationToken cancellationToken = default)
    {
        string? outputDir = Path.GetDirectoryName(outputPath);
        string stem = Path.GetFileNameWithoutExtension(outputPath);
        string backupPath = Path.Combine(outputDir ?? ".", stem + ".backup" + Path.GetExtension(sourcePath));
        string manifestPath = Path.Combine(outputDir ?? ".", stem + ".rollback.json");
        string packagePath = Path.Combine(outputDir ?? ".", stem + ".asmod");

        var options = new StructuredEndToEndVerificationOptions(
            SourceContainerPath: sourcePath,
            OutputCopyPath: outputPath,
            StagedCommands: coalescedCommands,
            PreviewFrameSize: 64,
            BundleCompression: targetCompression,
            BackupFilePath: backupPath,
            RollbackManifestPath: manifestPath,
            PatchPackagePath: packagePath,
            CapabilityRegistry: _capabilityRegistry);

        return await Task.Run(
            () => StructuredLiveVisualVerificationService.RunEndToEndVerification(options, cancellationToken),
            cancellationToken).ConfigureAwait(false);
    }

    public StructuredJournalScanResult ScanJournals(string? journalDirectoryPath)
    {
        if (string.IsNullOrWhiteSpace(journalDirectoryPath) || !Directory.Exists(journalDirectoryPath))
        {
            return new StructuredJournalScanResult(Array.Empty<StructuredJournalEntryDescriptor>(), 0, null);
        }

        string[] files;
        try
        {
            files = Directory.EnumerateFiles(journalDirectoryPath, "*" + AssetEditTransaction.JournalFileSuffix)
                .OrderByDescending(static p => Path.GetFileName(p), StringComparer.Ordinal)
                .ToArray();
        }
        catch (Exception ex)
        {
            return new StructuredJournalScanResult(
                Array.Empty<StructuredJournalEntryDescriptor>(),
                0,
                $"Failed to scan journal directory: {ex.Message}");
        }

        int incompleteCount = 0;
        var entries = new List<StructuredJournalEntryDescriptor>(files.Length);

        foreach (string filePath in files)
        {
            try
            {
                AssetEditTransactionJournal journal = AssetEditTransaction.ReadJournal(filePath);
                bool needsRecovery = journal.State is not (TransactionJournalState.Committed or TransactionJournalState.RolledBack);
                if (needsRecovery)
                {
                    incompleteCount++;
                }

                entries.Add(new StructuredJournalEntryDescriptor(
                    TransactionId: journal.TransactionId,
                    State: journal.State,
                    CreatedUtc: journal.CreatedUtc,
                    FileCount: journal.Entries.Count,
                    NeedsRecovery: needsRecovery,
                    JournalPath: filePath,
                    FailureReason: journal.FailureReason,
                    IsCorruptedOrUnreadable: false));
            }
            catch (Exception ex)
            {
                incompleteCount++;
                string stem = Path.GetFileName(filePath);
                if (stem.EndsWith(AssetEditTransaction.JournalFileSuffix, StringComparison.OrdinalIgnoreCase))
                {
                    stem = stem[..^AssetEditTransaction.JournalFileSuffix.Length];
                }

                entries.Add(new StructuredJournalEntryDescriptor(
                    TransactionId: stem,
                    State: TransactionJournalState.RecoveryRequired,
                    CreatedUtc: default,
                    FileCount: 0,
                    NeedsRecovery: true,
                    JournalPath: filePath,
                    FailureReason: ex.Message,
                    IsCorruptedOrUnreadable: true));
            }
        }

        return new StructuredJournalScanResult(entries, incompleteCount, null);
    }

    public async Task<StructuredJournalRecoveryResult> RecoverIncompleteJournalsAsync(
        string journalDirectoryPath,
        CancellationToken cancellationToken = default)
    {
        string journalDir = Path.GetFullPath(journalDirectoryPath.Trim());
        TransactionRecoveryReport report = await Task.Run(
            () => AssetEditTransaction.RecoverIncompleteTransactionsAsync(journalDir, options: null, cancellationToken),
            cancellationToken).ConfigureAwait(false);

        string summary = string.Create(
            CultureInfo.InvariantCulture,
            $"Recovery scan complete: {report.ScannedJournalCount} journal(s) scanned, {report.RecoveredCount} recovered/rolled back, {report.SkippedTerminalCount} already terminal, {report.RecoveryRequiredCount} requiring manual recovery, {report.CleanedOrphanJournalTempFileCount} orphan temp file(s) cleaned.");

        var logEntries = new List<string>();
        foreach (var entry in report.Entries)
        {
            string initial = entry.InitialState?.ToString() ?? "Unreadable";
            logEntries.Add(string.Create(
                CultureInfo.InvariantCulture,
                $"[{entry.TransactionId}] {initial} -> {entry.FinalState} (restored={entry.RestoredFileCount}, deletedNew={entry.DeletedNewFileCount}, cleanedTemp={entry.CleanedTempFileCount}): {entry.Summary}"));

            foreach (string instruction in entry.ManualRecoveryInstructions)
            {
                logEntries.Add($"  Manual Action: {instruction}");
            }
        }

        if (report.Entries.Count == 0)
        {
            logEntries.Add("No incomplete journals required recovery.");
        }

        return new StructuredJournalRecoveryResult(report, summary, logEntries);
    }

    public void EnsureDirectoryExists(string directoryPath)
    {
        if (!string.IsNullOrWhiteSpace(directoryPath))
        {
            Directory.CreateDirectory(directoryPath);
        }
    }

    public bool TryResolveExistingContainerPath(string? containerFilePath, out string fullPath)
    {
        fullPath = string.Empty;
        if (string.IsNullOrWhiteSpace(containerFilePath))
        {
            return false;
        }

        try
        {
            string resolved = Path.GetFullPath(containerFilePath.Trim());
            if (!File.Exists(resolved))
            {
                return false;
            }

            fullPath = resolved;
            return true;
        }
        catch
        {
            return false;
        }
    }

    public bool TryPrepareVerifiedCopyPaths(
        string? containerFilePath,
        string? currentOutputCopyPath,
        out string sourcePath,
        out string outputPath,
        out string updatedOutputCopyPath,
        out string errorMessage)
    {
        sourcePath = string.Empty;
        outputPath = string.Empty;
        updatedOutputCopyPath = currentOutputCopyPath ?? string.Empty;
        errorMessage = string.Empty;

        sourcePath = Path.GetFullPath((containerFilePath ?? string.Empty).Trim());
        if (string.IsNullOrWhiteSpace(currentOutputCopyPath))
        {
            updatedOutputCopyPath = BuildDefaultOutputCopyPath(sourcePath);
        }

        try
        {
            outputPath = Path.GetFullPath(updatedOutputCopyPath.Trim());
        }
        catch (Exception ex)
        {
            errorMessage = $"Invalid output copy path: {ex.Message}";
            return false;
        }

        if (string.Equals(sourcePath, outputPath, SafePathValidator.PathComparison))
        {
            errorMessage = "Verified Copy output path cannot match the source container path. Choose a new file path or switch to Transactional In-Place.";
            return false;
        }

        if (File.Exists(outputPath))
        {
            errorMessage = $"Verified Copy output file already exists: '{outputPath}'. Choose a new output path so existing files are never overwritten.";
            return false;
        }

        return true;
    }

    public bool TryPrepareEndToEndVerificationPaths(
        string? containerFilePath,
        string? currentOutputCopyPath,
        out string sourcePath,
        out string outputPath,
        out string updatedOutputCopyPath,
        out string errorMessage)
    {
        sourcePath = Path.GetFullPath((containerFilePath ?? string.Empty).Trim());
        updatedOutputCopyPath = string.IsNullOrWhiteSpace(currentOutputCopyPath)
            ? BuildDefaultOutputCopyPath(sourcePath)
            : currentOutputCopyPath;
        outputPath = Path.GetFullPath(updatedOutputCopyPath.Trim());
        if (string.Equals(sourcePath, outputPath, SafePathValidator.PathComparison))
        {
            errorMessage = "Verified copy output path must differ from source container path.";
            return false;
        }

        errorMessage = string.Empty;
        return true;
    }

    public bool TryPrepareTransactionalPaths(
        string? containerFilePath,
        string? journalDirectoryPath,
        out string sourcePath,
        out string journalDir)
    {
        sourcePath = Path.GetFullPath((containerFilePath ?? string.Empty).Trim());
        journalDir = Path.GetFullPath((journalDirectoryPath ?? string.Empty).Trim());
        return true;
    }

    public static string GetContainerFileName(string? containerFilePath) =>
        string.IsNullOrWhiteSpace(containerFilePath)
            ? string.Empty
            : Path.GetFileName(containerFilePath.Trim());

    public static string BuildDefaultOutputCopyPath(string sourceFullPath)
    {
        string dir = Path.GetDirectoryName(sourceFullPath) ?? string.Empty;
        string name = Path.GetFileNameWithoutExtension(sourceFullPath);
        string ext = Path.GetExtension(sourceFullPath);
        string candidate = Path.Combine(dir, $"{name}_edited{ext}");
        if (!File.Exists(candidate))
        {
            return candidate;
        }

        for (int suffix = 2; suffix < 1000; suffix++)
        {
            string next = Path.Combine(dir, string.Create(CultureInfo.InvariantCulture, $"{name}_edited_{suffix}{ext}"));
            if (!File.Exists(next))
            {
                return next;
            }
        }

        return Path.Combine(dir, $"{name}_edited_{Guid.NewGuid():N}{ext}");
    }

    public static string FormatValidationIssue(AssetEditValidationIssue issue)
    {
        string fieldSuffix = string.IsNullOrWhiteSpace(issue.FieldPath) ? string.Empty : $" ({issue.FieldPath})";
        return $"[{issue.Severity}] [{issue.Code}]{fieldSuffix} {issue.Message}";
    }

    public static string FormatVerificationIssue(RoundTripVerificationIssue issue)
    {
        string location = issue.SerializedFileName != null
            ? (issue.PathId.HasValue ? $"{issue.SerializedFileName}#{issue.PathId.Value}" : issue.SerializedFileName)
            : (issue.PathId.HasValue ? $"#{issue.PathId.Value}" : "container");
        return $"[{issue.Code}] ({location}) {issue.Message}";
    }

    public static string FormatByteDelta(long delta) => delta >= 0
        ? string.Create(CultureInfo.InvariantCulture, $"+{delta:N0} B")
        : string.Create(CultureInfo.InvariantCulture, $"{delta:N0} B");

    public static string FormatFloat(float value) => value.ToString("G9", CultureInfo.InvariantCulture);

    public static bool HasTransformInputChanges(StructuredTransformInput input, StructuredTransformSnapshot original)
    {
        if (!float.TryParse(input.PositionX, NumberStyles.Float, CultureInfo.InvariantCulture, out float px)
            || !float.TryParse(input.PositionY, NumberStyles.Float, CultureInfo.InvariantCulture, out float py)
            || !float.TryParse(input.PositionZ, NumberStyles.Float, CultureInfo.InvariantCulture, out float pz)
            || !float.TryParse(input.RotationX, NumberStyles.Float, CultureInfo.InvariantCulture, out float rx)
            || !float.TryParse(input.RotationY, NumberStyles.Float, CultureInfo.InvariantCulture, out float ry)
            || !float.TryParse(input.RotationZ, NumberStyles.Float, CultureInfo.InvariantCulture, out float rz)
            || !float.TryParse(input.RotationW, NumberStyles.Float, CultureInfo.InvariantCulture, out float rw)
            || !float.TryParse(input.ScaleX, NumberStyles.Float, CultureInfo.InvariantCulture, out float sx)
            || !float.TryParse(input.ScaleY, NumberStyles.Float, CultureInfo.InvariantCulture, out float sy)
            || !float.TryParse(input.ScaleZ, NumberStyles.Float, CultureInfo.InvariantCulture, out float sz))
        {
            return true;
        }

        return !Vector3BitEqual(new Vector3(px, py, pz), original.Position)
            || !QuaternionBitEqual(new Quaternion(rx, ry, rz, rw), original.Rotation)
            || !Vector3BitEqual(new Vector3(sx, sy, sz), original.Scale);
    }

    public static bool TryParseColor(string rText, string gText, string bText, string aText, out Color color)
    {
        if (float.TryParse((rText ?? string.Empty).Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out float r)
            && float.TryParse((gText ?? string.Empty).Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out float g)
            && float.TryParse((bText ?? string.Empty).Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out float b)
            && float.TryParse((aText ?? string.Empty).Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out float a)
            && float.IsFinite(r) && float.IsFinite(g) && float.IsFinite(b) && float.IsFinite(a))
        {
            color = new Color(r, g, b, a);
            return true;
        }

        color = default;
        return false;
    }

    public static bool TryParseFiniteFloat(string text, out float value)
    {
        if (float.TryParse((text ?? string.Empty).Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out value)
            && float.IsFinite(value))
        {
            return true;
        }

        value = 0f;
        return false;
    }

    public static bool FloatBitEqual(float a, float b) =>
        BitConverter.SingleToInt32Bits(a) == BitConverter.SingleToInt32Bits(b);

    public static bool Vector3BitEqual(Vector3 a, Vector3 b) =>
        FloatBitEqual(a.X, b.X) && FloatBitEqual(a.Y, b.Y) && FloatBitEqual(a.Z, b.Z);

    public static bool QuaternionBitEqual(Quaternion a, Quaternion b) =>
        FloatBitEqual(a.X, b.X) && FloatBitEqual(a.Y, b.Y) && FloatBitEqual(a.Z, b.Z) && FloatBitEqual(a.W, b.W);

    public static IReadOnlyList<EditedObjectExpectation> BuildExpectations(IReadOnlyList<AssetEditCommand> commands)
    {
        if (commands.Count == 0)
        {
            return Array.Empty<EditedObjectExpectation>();
        }

        var grouped = new List<List<AssetEditCommand>>();
        var indexByKey = new Dictionary<(string SerializedFileName, long PathId), int>();

        foreach (var cmd in commands)
        {
            var key = (cmd.Target.SerializedFileName ?? string.Empty, cmd.Target.PathId);
            if (!indexByKey.TryGetValue(key, out int idx))
            {
                idx = grouped.Count;
                indexByKey[key] = idx;
                grouped.Add(new List<AssetEditCommand>());
            }

            grouped[idx].Add(cmd);
        }

        var expectations = new List<EditedObjectExpectation>(grouped.Count);
        foreach (var group in grouped)
        {
            AssetEditCommand finalCmd = group[^1];
            expectations.Add(new EditedObjectExpectation
            {
                SerializedFileName = finalCmd.Target.SerializedFileName,
                PathId = finalCmd.Target.PathId,
                ExpectedClassId = finalCmd.Target.ClassId,
                Description = finalCmd.Description,
                AssertEditedObject = (writtenObj, writtenSf) => AssertCommandReadBack(finalCmd, writtenObj, writtenSf)
            });
        }

        return expectations;
    }

    public static void AssertCommandReadBack(AssetEditCommand command, UnityObject writtenObj, SerializedFile writtenSf)
    {
        var profile = UnityFormatProfile.FromSerializedFile(writtenSf);

        if (command.Kind == AssetEditCommandKind.ModifyManagedReferences)
        {
            if (writtenObj is not MonoBehaviour mono || command.AfterState.TypedValue is not ManagedReferenceEditSpec spec)
            {
                throw new InvalidDataException("Missing managed graph after re-opening the edited container.");
            }

            ManagedReferenceEditor.VerifyReadBack(mono, spec);
        }
        else if (command.Kind == AssetEditCommandKind.ModifyTransform
            && command.AfterState.TypedValue is TransformEditSpec tSpec
            && writtenObj is Transform tr)
        {
            if (tSpec.LocalPosition.HasValue && !Vector3BitEqual(tr.m_LocalPosition, tSpec.LocalPosition.Value))
            {
                throw new InvalidDataException($"Transform PathID {command.Target.PathId} LocalPosition read-back mismatch.");
            }

            if (tSpec.LocalRotation.HasValue)
            {
                Quaternion expectedRot = NormalizeQuaternionIfNonZero(tSpec.LocalRotation.Value);
                if (!QuaternionBitEqual(tr.m_LocalRotation, expectedRot))
                {
                    throw new InvalidDataException($"Transform PathID {command.Target.PathId} LocalRotation read-back mismatch.");
                }
            }

            if (tSpec.LocalScale.HasValue && !Vector3BitEqual(tr.m_LocalScale, tSpec.LocalScale.Value))
            {
                throw new InvalidDataException($"Transform PathID {command.Target.PathId} LocalScale read-back mismatch.");
            }
        }
        else if (command.Kind == AssetEditCommandKind.ReplaceTextAsset
                 && writtenObj is TextAsset ta)
        {
            byte[]? expectedBytes = command.AfterState.TypedValue as byte[] ?? command.AfterState.GetRawBytesCopy();
            if (expectedBytes != null && !ta.m_Script.AsSpan().SequenceEqual(expectedBytes))
            {
                throw new InvalidDataException($"TextAsset PathID {command.Target.PathId} m_Script read-back mismatch.");
            }
        }
        else if (command.Kind == AssetEditCommandKind.ReplaceTexture2D
                 && command.AfterState.TypedValue is Texture2DReplacementSpec texSpec
                 && writtenObj is Texture2D tex)
        {
            bool mipMismatch = profile.HasTextureMipCount
                ? tex.m_MipCount != texSpec.MipCount
                : (texSpec.MipCount > 1
                    ? (tex.m_Width > 1 || tex.m_Height > 1) && tex.m_MipCount <= 1
                    : tex.m_MipCount != 1);

            if (tex.m_Width != texSpec.Width
                || tex.m_Height != texSpec.Height
                || tex.m_TextureFormat != texSpec.Format
                || mipMismatch)
            {
                throw new InvalidDataException($"Texture2D PathID {command.Target.PathId} header read-back mismatch.");
            }
        }
        else if (command.Kind == AssetEditCommandKind.ReplaceAudioClip
                 && command.AfterState.TypedValue is AudioClipReplacementSpec audioSpec
                 && writtenObj is AudioClip clip)
        {
            if (profile.HasAudioClipV5)
            {
                if (clip.m_Channels != audioSpec.Channels || clip.m_Frequency != audioSpec.Frequency)
                {
                    throw new InvalidDataException($"AudioClip PathID {command.Target.PathId} metadata read-back mismatch.");
                }
            }
            else
            {
                byte[]? actualAudio = clip.m_AudioData?.GetData();
                if (actualAudio == null || actualAudio.LongLength != audioSpec.LegacyPayloadLength)
                {
                    throw new InvalidDataException($"Legacy AudioClip PathID {command.Target.PathId} payload length read-back mismatch.");
                }
            }
        }
        else if (command.Kind == AssetEditCommandKind.ModifyMaterialProperty
                 && command.AfterState.TypedValue is MaterialEditSpec mSpec
                 && writtenObj is Material mat)
        {
            if (profile.HasMaterialCustomRenderQueue
                && mSpec.CustomRenderQueue.HasValue
                && mat.m_CustomRenderQueue != mSpec.CustomRenderQueue.Value)
            {
                throw new InvalidDataException($"Material PathID {command.Target.PathId} CustomRenderQueue mismatch: expected {mSpec.CustomRenderQueue.Value}, read {mat.m_CustomRenderQueue}.");
            }

            if (profile.HasMaterialInstancingAndDisabledPasses
                && mSpec.EnableInstancingVariants.HasValue
                && mat.m_EnableInstancingVariants != mSpec.EnableInstancingVariants.Value)
            {
                throw new InvalidDataException($"Material PathID {command.Target.PathId} EnableInstancingVariants mismatch.");
            }

            if (profile.HasMaterialDoubleSidedGI
                && mSpec.DoubleSidedGI.HasValue
                && mat.m_DoubleSidedGI != mSpec.DoubleSidedGI.Value)
            {
                throw new InvalidDataException($"Material PathID {command.Target.PathId} DoubleSidedGI mismatch.");
            }

            if (mSpec.Colors != null && mat.m_SavedProperties?.m_Colors != null)
            {
                var colorMap = mat.m_SavedProperties.m_Colors.ToDictionary(static kv => kv.Key, static kv => kv.Value, StringComparer.Ordinal);
                foreach (var (k, expected) in mSpec.Colors)
                {
                    if (!colorMap.TryGetValue(k, out var actual)
                        || !FloatBitEqual(actual.R, expected.R)
                        || !FloatBitEqual(actual.G, expected.G)
                        || !FloatBitEqual(actual.B, expected.B)
                        || !FloatBitEqual(actual.A, expected.A))
                    {
                        throw new InvalidDataException($"Material PathID {command.Target.PathId} color '{k}' read-back mismatch.");
                    }
                }
            }

            if (mSpec.Floats != null && mat.m_SavedProperties?.m_Floats != null)
            {
                var floatMap = mat.m_SavedProperties.m_Floats.ToDictionary(static kv => kv.Key, static kv => kv.Value, StringComparer.Ordinal);
                foreach (var (k, expected) in mSpec.Floats)
                {
                    if (!floatMap.TryGetValue(k, out float actual) || !FloatBitEqual(actual, expected))
                    {
                        throw new InvalidDataException($"Material PathID {command.Target.PathId} float '{k}' read-back mismatch.");
                    }
                }
            }
        }
    }

    private StructuredWorkbenchProbeResult BuildFallbackProbeFailureResult(
        string fullPath,
        string suggestedOutputCopyPath,
        ContainerCapabilityProbeResult probe,
        string sourceSha256,
        long sourceByteLength,
        string supportedOutputCompressionsText,
        List<string> diagnostics,
        string failureDetail)
    {
        ContainerEditCapabilityMatrix fallback = _capabilityRegistry.BuildContainerMatrix(
            probe,
            unityVersion: probe.BundleUnityRevision ?? probe.BundleUnityVersion ?? string.Empty,
            formatVersion: SerializedFileFormatVersion.Unsupported,
            targetPlatform: BuildTarget.UnknownPlatform,
            isLittleEndian: true,
            hasEmbeddedTypeTrees: false,
            hasExternalOrLearnedSchemas: false,
            hasExternalResources: false,
            serializedFileName: Path.GetFileName(probe.FilePath));

        ContainerEditCapabilityMatrix[] matrices = { fallback };
        var classCapabilities = fallback.ClassCapabilities
            .Select(classCap => new StructuredWorkbenchCapabilityEntry(fallback.SerializedFileName, classCap))
            .ToArray();
        string matrixSummary = BuildCapabilityMatrixSummaryText(matrices, classCapabilities, supportedOutputCompressionsText);
        diagnostics.Add(failureDetail);
        string diagText = string.Join(" ", diagnostics);

        return new StructuredWorkbenchProbeResult(
            Success: false,
            IsUnprobedError: false,
            ResolvedContainerPath: fullPath,
            SuggestedOutputCopyPath: suggestedOutputCopyPath,
            ContainerProbe: probe,
            CanRepack: probe.CanRepack,
            StorageKind: probe.StorageKind,
            CompressionKind: probe.CompressionKind,
            SupportLevel: EditSupportLevel.ReadOnly,
            IsEditable: false,
            SourceSha256: sourceSha256,
            SourceByteLength: sourceByteLength,
            SupportedOutputCompressions: probe.SupportedOutputCompressions,
            SupportedOutputCompressionsText: supportedOutputCompressionsText,
            CapabilityMatrices: matrices,
            ClassCapabilities: classCapabilities,
            CapabilityMatrixSummaryText: matrixSummary,
            Objects: Array.Empty<StructuredWorkbenchObjectDescriptor>(),
            Diagnostics: diagText,
            StatusMessage: diagText);
    }

    private static StructuredWorkbenchProbeResult CreateUnprobedResult(string message) =>
        new(
            Success: false,
            IsUnprobedError: true,
            ResolvedContainerPath: string.Empty,
            SuggestedOutputCopyPath: string.Empty,
            ContainerProbe: null,
            CanRepack: false,
            StorageKind: ContainerStorageKind.Unknown,
            CompressionKind: ContainerCompressionKind.Unknown,
            SupportLevel: EditSupportLevel.ReadOnly,
            IsEditable: false,
            SourceSha256: string.Empty,
            SourceByteLength: 0,
            SupportedOutputCompressions: Array.Empty<UnityFsCompressionMode>(),
            SupportedOutputCompressionsText: "—",
            CapabilityMatrices: Array.Empty<ContainerEditCapabilityMatrix>(),
            ClassCapabilities: Array.Empty<StructuredWorkbenchCapabilityEntry>(),
            CapabilityMatrixSummaryText: message,
            Objects: Array.Empty<StructuredWorkbenchObjectDescriptor>(),
            Diagnostics: message,
            StatusMessage: message);

    private static StructuredObjectDetailsResult EmptyObjectDetails(string? errorMessage = null) =>
        new(
            ErrorMessage: errorMessage,
            Transform: null,
            TextAssetContent: null,
            Material: null,
            Fields: Array.Empty<StructuredExtractedScalarField>(),
            BaseManagedLayout: null,
            PreviewManagedLayout: null,
            HasManagedGraph: false);

    private static string ResolveSuggestedOutputCopyPath(string? currentOutputCopyPath, string fullPath)
    {
        if (string.IsNullOrWhiteSpace(currentOutputCopyPath)
            || string.Equals(Path.GetFullPath(currentOutputCopyPath), fullPath, SafePathValidator.PathComparison))
        {
            return BuildDefaultOutputCopyPath(fullPath);
        }

        return currentOutputCopyPath;
    }

    private static string BuildCapabilityMatrixSummaryText(
        IReadOnlyList<ContainerEditCapabilityMatrix> matrices,
        IReadOnlyList<StructuredWorkbenchCapabilityEntry> classCapabilities,
        string supportedOutputCompressionsText)
    {
        if (matrices.Count == 0)
        {
            return "No capability matrix entries available.";
        }

        int writable = classCapabilities.Count(static c => c.Entry.CanWrite);
        int readOnly = classCapabilities.Count - writable;
        ContainerEditCapabilityMatrix primary = matrices[0];
        string endian = primary.IsLittleEndian ? "LittleEndian" : "BigEndian";
        string verPart = string.IsNullOrWhiteSpace(primary.UnityVersion) ? "unknown" : primary.UnityVersion;
        return string.Create(
            CultureInfo.InvariantCulture,
            $"{writable} writable, {readOnly} read-only class(es) | Unity {verPart} (fmt {(uint)primary.FormatVersion}, {primary.TargetPlatform}, {endian}, TypeTrees={primary.HasEmbeddedTypeTrees}, Outputs={supportedOutputCompressionsText})");
    }

    private StructuredCommandStagingResult ValidateCommand(
        AssetEditCommand command,
        UnityObject obj,
        SerializedFile sf,
        ContainerCompressionKind compressionKind,
        ContainerStorageKind storageKind)
    {
        var validation = command.Validate(
            obj,
            sf,
            _capabilityRegistry,
            compressionKind,
            storageKind);

        if (!validation.IsValid)
        {
            string summary = validation.ToSummaryString();
            return new StructuredCommandStagingResult(
                IsValid: false,
                Command: null,
                Issues: validation.Issues,
                ValidationSummary: summary,
                StatusMessage: $"Validation blocked staging: {summary}");
        }

        return new StructuredCommandStagingResult(
            IsValid: true,
            Command: command,
            Issues: validation.Issues,
            ValidationSummary: validation.ToSummaryString(),
            StatusMessage: null);
    }

    private static StructuredCommandStagingResult SingleIssueFailure(string code, string message, string? fieldPath = null)
    {
        var issue = new AssetEditValidationIssue(code, AssetEditValidationSeverity.Error, message, fieldPath);
        return new StructuredCommandStagingResult(
            IsValid: false,
            Command: null,
            Issues: new[] { issue },
            ValidationSummary: message,
            StatusMessage: message);
    }

    private static StructuredCommandStagingResult WithIsolatedSelectedObject(
        string containerFilePath,
        string serializedFileName,
        long pathId,
        ClassIDType classId,
        Func<SerializedFile, ObjectInfo, UnityObject, StructuredCommandStagingResult> action)
    {
        if (string.IsNullOrWhiteSpace(containerFilePath) || !File.Exists(containerFilePath))
        {
            return SingleIssueFailure("CONTAINER_MISSING", "Container file is no longer accessible on disk.");
        }

        using var split = UnitySplitArchive.IsFragment(containerFilePath)
            ? UnitySplitArchive.Open(containerFilePath)
            : null;
        using var isolated = CreateIsolatedAssetsManager();
        try
        {
            LoadWorkbenchFile(isolated, split?.LogicalPath ?? containerFilePath);
        }
        catch (Exception ex)
        {
            return SingleIssueFailure("CONTAINER_LOAD_FAILED", $"Failed to read container: {ex.Message}");
        }

        var sf = FindSerializedFile(isolated, serializedFileName);
        if (sf == null)
        {
            return SingleIssueFailure("SERIALIZED_FILE_NOT_FOUND", $"SerializedFile '{serializedFileName}' was not found in container.");
        }

        if (!sf.ObjectInfoDic.TryGetValue(pathId, out var objInfo))
        {
            return SingleIssueFailure("OBJECT_NOT_FOUND", $"Object PathID {pathId} was not found in '{serializedFileName}'.");
        }

        if (!sf.TryGetObject(pathId, out var obj) || obj == null)
        {
            return SingleIssueFailure("OBJECT_PARSE_FAILED", $"Object PathID {pathId} ({classId}) could not be instantiated.");
        }

        return action(sf, objInfo, obj);
    }

    private static EditRoundTripVerificationReport VerifyStagedContainerAgainstOriginal(
        string originalContainerPath,
        StagedFileVerificationContext ctx,
        bool isNoOp,
        IReadOnlyCollection<EditedObjectExpectation> expectations,
        bool hasUpdatedSidecars)
    {
        if (!hasUpdatedSidecars)
        {
            return isNoOp
                ? EditRoundTripVerifier.VerifyNoOpRoundTrip(originalContainerPath, ctx.StagedFilePath)
                : EditRoundTripVerifier.VerifyRoundTrip(originalContainerPath, ctx.StagedFilePath, expectations);
        }

        string verifyDir = Path.Combine(
            Path.GetTempPath(),
            "as-tx-verify-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(verifyDir);
        try
        {
            string canonicalMain = Path.Combine(verifyDir, Path.GetFileName(originalContainerPath));
            foreach (var staged in ctx.AllStagedFiles)
            {
                string dest = Path.Combine(verifyDir, Path.GetFileName(staged.TargetPath));
                File.Copy(staged.StagedFilePath, dest, overwrite: true);
            }

            return isNoOp
                ? EditRoundTripVerifier.VerifyNoOpRoundTrip(originalContainerPath, canonicalMain)
                : EditRoundTripVerifier.VerifyRoundTrip(originalContainerPath, canonicalMain, expectations);
        }
        finally
        {
            try
            {
                if (Directory.Exists(verifyDir))
                {
                    Directory.Delete(verifyDir, recursive: true);
                }
            }
            catch
            {
            }
        }
    }

    private static void LoadWorkbenchFile(AssetsManager manager, string path, CancellationToken cancellationToken = default)
    {
        if (SynchronizationContext.Current != null)
        {
            Task.Run(() => LoadWorkbenchFileAsync(manager, path, cancellationToken), cancellationToken)
                .GetAwaiter()
                .GetResult();
            return;
        }

        LoadWorkbenchFileAsync(manager, path, cancellationToken).GetAwaiter().GetResult();
    }

    private static Task LoadWorkbenchFileAsync(AssetsManager manager, string path, CancellationToken cancellationToken = default)
        => manager.LoadFilesAsync(new[] { path }, cancellationToken);

    private static AssetsManager CreateIsolatedAssetsManager() => new()
    {
        AutoLoadExternalDependencies = false,
        AutoLoadCatalogDependencies = false,
        ReportInputFailures = true,
        InstanceLogger = new DummyLogger(),
        LazyLoading = false
    };

    private static List<SerializedFile> ResolveSerializedFilesForContainer(AssetsManager manager, string fullContainerPath)
    {
        var matched = new List<SerializedFile>();
        foreach (var sf in manager.assetsFileList)
        {
            string? candidate = !string.IsNullOrWhiteSpace(sf.originalPath) ? sf.originalPath : sf.fullName;
            if (!string.IsNullOrWhiteSpace(candidate))
            {
                try
                {
                    if (string.Equals(Path.GetFullPath(candidate), fullContainerPath, SafePathValidator.PathComparison))
                    {
                        matched.Add(sf);
                    }
                }
                catch
                {
                }
            }
        }

        return matched.Count > 0 ? matched : manager.assetsFileList.ToList();
    }

    private static SerializedFile? FindSerializedFile(AssetsManager manager, string serializedFileName)
    {
        var exact = manager.assetsFileList.FirstOrDefault(sf =>
            string.Equals(sf.fileName, serializedFileName, StringComparison.OrdinalIgnoreCase));
        if (exact != null)
        {
            return exact;
        }

        return manager.assetsFileList.Count == 1 ? manager.assetsFileList[0] : null;
    }

    private static string ResolveObjectDisplayName(SerializedFile sf, ObjectInfo objInfo)
    {
        if (sf.TryGetObject(objInfo.m_PathID, out var obj) && obj != null)
        {
            string direct = AssetEditTarget.ExtractAssetName(obj);
            if (!string.IsNullOrWhiteSpace(direct))
            {
                return direct;
            }

            if (obj is Component component && component.m_GameObject != null && component.m_GameObject.TryGet(out var go) && !string.IsNullOrWhiteSpace(go.m_Name))
            {
                return go.m_Name;
            }
        }

        return string.Empty;
    }

    private static bool TryParseTransformFloat(
        string text,
        string fieldPath,
        List<AssetEditValidationIssue> issues,
        out float value)
    {
        if (float.TryParse((text ?? string.Empty).Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out value))
        {
            return true;
        }

        issues.Add(new AssetEditValidationIssue(
            "INVALID_FLOAT_INPUT",
            AssetEditValidationSeverity.Error,
            $"Value '{text}' is not a valid floating-point number for '{fieldPath}'.",
            fieldPath));
        return false;
    }

    private static Quaternion NormalizeQuaternionIfNonZero(Quaternion q)
    {
        float lenSq = q.X * q.X + q.Y * q.Y + q.Z * q.Z + q.W * q.W;
        if (lenSq > 1e-12f)
        {
            float inv = 1.0f / MathF.Sqrt(lenSq);
            return new Quaternion(q.X * inv, q.Y * inv, q.Z * inv, q.W * inv);
        }

        return q;
    }

    private static List<StructuredExtractedScalarField> ExtractEditableFields(TypeTree typeTree, OrderedDictionary root)
    {
        var output = new List<StructuredExtractedScalarField>();
        var nodes = typeTree.m_Nodes;
        if (nodes.Count <= 1 || root == null)
        {
            return output;
        }

        var nextSibling = TypeTreeHelper.GetNextSiblingTable(nodes);
        for (int i = 1; i < nodes.Count; i++)
        {
            ExtractNode(nodes, nextSibling, ref i, string.Empty, root, output, depth: 0);
        }

        return output;
    }

    private static void ExtractNode(
        List<TypeTreeNode> nodes,
        int[] nextSibling,
        ref int i,
        string parentPath,
        OrderedDictionary container,
        List<StructuredExtractedScalarField> output,
        int depth)
    {
        if (depth > 64)
        {
            i = nextSibling[i] - 1;
            return;
        }

        var node = nodes[i];
        int nodeEnd = nextSibling[i];
        string currentPath = string.IsNullOrEmpty(parentPath)
            ? node.m_Name
            : $"{parentPath}.{node.m_Name}";

        if (IsPPtrType(node.m_Type))
        {
            if (container.Contains(node.m_Name))
            {
                string valueText = FormatPPtrValue(container[node.m_Name]);
                if (!string.IsNullOrWhiteSpace(valueText))
                {
                    output.Add(new StructuredExtractedScalarField(currentPath, node.m_Type, valueText));
                }
            }

            i = nodeEnd - 1;
            return;
        }

        if (IsScalarOrStringType(node.m_Type))
        {
            if (container.Contains(node.m_Name))
            {
                output.Add(new StructuredExtractedScalarField(
                    currentPath,
                    node.m_Type,
                    FormatScalarValue(node.m_Type, container[node.m_Name])));
            }

            i = nodeEnd - 1;
            return;
        }

        if (StructuredTypeContractBuilder.IsUnsupportedContainerType(node.m_Type)
            || (StructuredTypeContractBuilder.IsManagedReferenceType(node.m_Type)
                && !ManagedReferenceEditLayout.IsLink(node.m_Type)))
        {
            i = nodeEnd - 1;
            return;
        }

        if (container.Contains(node.m_Name)
            && StructuredTypeContractBuilder.TryBuildContract(nodes, nextSibling, i, currentPath, out var atomicContract, out _)
            && atomicContract != null
            && atomicContract.Kind is StructuredContractKind.FlatFloatComposite or StructuredContractKind.CompositeStruct or StructuredContractKind.TypedArray
            && StructuredContractValueCodec.TryFormat(container[node.m_Name], atomicContract, out string atomicText))
        {
            output.Add(new StructuredExtractedScalarField(currentPath, node.m_Type, atomicText));
        }

        if (i + 1 < nodeEnd && nodes[i + 1].m_Type == "Array")
        {
            int arrayEnd = nextSibling[i + 1];
            int elemNodeIdx = i + 3;
            if (elemNodeIdx < arrayEnd && container.Contains(node.m_Name) && container[node.m_Name] is IList list)
            {
                for (int elem = 0; elem < list.Count; elem++)
                {
                    string elemPath = string.Create(CultureInfo.InvariantCulture, $"{currentPath}[{elem}]");
                    ExtractArrayElement(nodes, nextSibling, elemNodeIdx, elemPath, list[elem], output, depth + 1);
                }
            }

            i = nodeEnd - 1;
            return;
        }

        if (container.Contains(node.m_Name) && container[node.m_Name] is OrderedDictionary childDict)
        {
            for (int child = i + 1; child < nodeEnd; child++)
            {
                ExtractNode(nodes, nextSibling, ref child, currentPath, childDict, output, depth + 1);
            }
        }

        i = nodeEnd - 1;
    }

    private static void ExtractArrayElement(
        List<TypeTreeNode> nodes,
        int[] nextSibling,
        int elemNodeIdx,
        string elemPath,
        object? elemValue,
        List<StructuredExtractedScalarField> output,
        int depth)
    {
        if (depth > 64)
        {
            return;
        }

        var elemNode = nodes[elemNodeIdx];
        int elemEnd = nextSibling[elemNodeIdx];

        if (IsPPtrType(elemNode.m_Type))
        {
            string valueText = FormatPPtrValue(elemValue);
            if (!string.IsNullOrWhiteSpace(valueText))
            {
                output.Add(new StructuredExtractedScalarField(elemPath, elemNode.m_Type, valueText));
            }

            return;
        }

        if (IsScalarOrStringType(elemNode.m_Type))
        {
            output.Add(new StructuredExtractedScalarField(
                elemPath,
                elemNode.m_Type,
                FormatScalarValue(elemNode.m_Type, elemValue)));
            return;
        }

        if (StructuredTypeContractBuilder.IsUnsupportedContainerType(elemNode.m_Type)
            || (StructuredTypeContractBuilder.IsManagedReferenceType(elemNode.m_Type)
                && !ManagedReferenceEditLayout.IsLink(elemNode.m_Type)))
        {
            return;
        }

        if (StructuredTypeContractBuilder.TryBuildContract(nodes, nextSibling, elemNodeIdx, elemPath, out var atomicContract, out _)
            && atomicContract != null
            && atomicContract.Kind is StructuredContractKind.FlatFloatComposite or StructuredContractKind.CompositeStruct or StructuredContractKind.TypedArray
            && StructuredContractValueCodec.TryFormat(elemValue, atomicContract, out string atomicText))
        {
            output.Add(new StructuredExtractedScalarField(elemPath, elemNode.m_Type, atomicText));
        }

        if (elemNodeIdx + 1 < elemEnd && nodes[elemNodeIdx + 1].m_Type == "Array")
        {
            int nestedArrayEnd = nextSibling[elemNodeIdx + 1];
            int nestedElemIdx = elemNodeIdx + 3;
            if (nestedElemIdx < nestedArrayEnd && elemValue is IList nestedList)
            {
                for (int idx = 0; idx < nestedList.Count; idx++)
                {
                    string nestedPath = string.Create(CultureInfo.InvariantCulture, $"{elemPath}[{idx}]");
                    ExtractArrayElement(nodes, nextSibling, nestedElemIdx, nestedPath, nestedList[idx], output, depth + 1);
                }
            }

            return;
        }

        if (elemValue is KeyValuePair<object, object> kvp
            && elemNode.m_Type == "pair"
            && elemNodeIdx + 1 < elemEnd)
        {
            int firstIdx = elemNodeIdx + 1;
            int secondIdx = firstIdx < elemEnd ? nextSibling[firstIdx] : elemEnd;
            if (firstIdx < elemEnd && string.Equals(nodes[firstIdx].m_Name, "first", StringComparison.Ordinal))
            {
                ExtractArrayElement(nodes, nextSibling, firstIdx, $"{elemPath}.first", kvp.Key, output, depth + 1);
            }

            if (secondIdx < elemEnd && string.Equals(nodes[secondIdx].m_Name, "second", StringComparison.Ordinal))
            {
                ExtractArrayElement(nodes, nextSibling, secondIdx, $"{elemPath}.second", kvp.Value, output, depth + 1);
            }

            return;
        }

        if (elemValue is OrderedDictionary elemDict)
        {
            for (int child = elemNodeIdx + 1; child < elemEnd; child++)
            {
                ExtractNode(nodes, nextSibling, ref child, elemPath, elemDict, output, depth + 1);
            }
        }
    }

    private static bool IsPPtrType(string? typeName) =>
        !string.IsNullOrWhiteSpace(typeName)
        && typeName.StartsWith("PPtr<", StringComparison.Ordinal)
        && typeName.EndsWith('>');

    private static string FormatPPtrValue(object? value)
    {
        if (value is not IDictionary dict
            || dict.Count != 2
            || !dict.Contains("m_FileID")
            || !dict.Contains("m_PathID"))
        {
            return string.Empty;
        }

        try
        {
            int fileId = Convert.ToInt32(dict["m_FileID"], CultureInfo.InvariantCulture);
            long pathId = Convert.ToInt64(dict["m_PathID"], CultureInfo.InvariantCulture);
            return string.Create(CultureInfo.InvariantCulture, $"fileID={fileId},pathID={pathId}");
        }
        catch
        {
            return string.Empty;
        }
    }

    private static bool IsScalarOrStringType(string typeName) => typeName is
        "SInt8" or "UInt8" or "char" or
        "short" or "SInt16" or "UInt16" or "unsigned short" or
        "int" or "SInt32" or "UInt32" or "unsigned int" or "Type*" or
        "long long" or "SInt64" or "UInt64" or "unsigned long long" or "FileSize" or
        "float" or "double" or "bool" or "string";

    private static string FormatScalarValue(string fieldType, object? value)
    {
        if (value == null)
        {
            return fieldType == "bool" ? "false" : string.Empty;
        }

        return value switch
        {
            bool b => b ? "true" : "false",
            string s => s,
            char c => c.ToString(),
            float f => f.ToString("G9", CultureInfo.InvariantCulture),
            double d => d.ToString("G17", CultureInfo.InvariantCulture),
            IFormattable formattable => formattable.ToString(null, CultureInfo.InvariantCulture),
            _ => value.ToString() ?? string.Empty
        };
    }
}

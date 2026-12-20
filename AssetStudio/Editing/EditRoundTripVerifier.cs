#nullable enable
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

namespace AssetStudio.Editing;

public sealed class EditedObjectExpectation
{
    public string? SerializedFileName { get; init; }
    public long PathId { get; init; }
    public ClassIDType ExpectedClassId { get; init; }
    public string? ExpectedRawPayloadSha256 { get; init; }
    public Action<Object, SerializedFile>? AssertEditedObject { get; init; }
    public string? Description { get; init; }
}

public sealed record EditedObjectVerificationDetail(
    string SerializedFileName,
    long PathId,
    ClassIDType ClassId,
    uint OriginalByteSize,
    uint WrittenByteSize,
    string OriginalSha256,
    string WrittenSha256,
    bool Passed,
    string? FailureMessage = null);

public sealed record RoundTripVerificationIssue(
    string Code,
    string? SerializedFileName,
    long? PathId,
    string Message);

public sealed class EditRoundTripVerificationReport
{
    public bool Passed { get; init; }
    public bool IsNoOpVerification { get; init; }
    public string OriginalFilePath { get; init; } = string.Empty;
    public string WrittenFilePath { get; init; } = string.Empty;
    public int OriginalSerializedFileCount { get; init; }
    public int WrittenSerializedFileCount { get; init; }
    public int BundleDirectoryNodesVerified { get; init; }
    public int UntouchedNonSerializedEntriesVerified { get; init; }
    public int TotalObjectsVerified { get; init; }
    public int UntouchedObjectsVerified { get; init; }
    public int EditedObjectsVerified { get; init; }
    public int UntouchedPPtrReferencesVerified { get; init; }
    public IReadOnlyList<EditedObjectVerificationDetail> EditedObjectDetails { get; init; } = Array.Empty<EditedObjectVerificationDetail>();
    public IReadOnlyList<RoundTripVerificationIssue> Issues { get; init; } = Array.Empty<RoundTripVerificationIssue>();

    public string ToSummaryString()
    {
        var sb = new StringBuilder();
        string mode = IsNoOpVerification ? "No-Op Round-Trip" : "Edit Round-Trip";
        sb.AppendLine(string.Create(
            CultureInfo.InvariantCulture,
            $"{mode} Verification: {(Passed ? "PASSED" : "FAILED")} ({TotalObjectsVerified} total, {UntouchedObjectsVerified} untouched bit-identical, {EditedObjectsVerified} edited, {UntouchedPPtrReferencesVerified} untouched PPtr(s) checked, {BundleDirectoryNodesVerified} bundle node(s), {UntouchedNonSerializedEntriesVerified} untouched non-serialized entry(ies))"));

        if (Issues.Count > 0)
        {
            sb.AppendLine(string.Create(CultureInfo.InvariantCulture, $"  Issues ({Issues.Count}):"));
            foreach (var issue in Issues)
            {
                string loc = issue.SerializedFileName != null
                    ? (issue.PathId.HasValue ? $"{issue.SerializedFileName}#{issue.PathId.Value}" : issue.SerializedFileName)
                    : (issue.PathId.HasValue ? $"#{issue.PathId.Value}" : "container");
                sb.AppendLine($"    - [{issue.Code}] ({loc}) {issue.Message}");
            }
        }

        return sb.ToString().TrimEnd();
    }
}

public sealed class ContainerPatchResult
{
    public byte[] ContainerBytes { get; init; } = Array.Empty<byte>();
    public IReadOnlyDictionary<string, byte[]> UpdatedSidecarFiles { get; init; } = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
    public int AppliedCommandCount { get; init; }
    public IReadOnlyList<AssetEditValidationResult> ValidationResults { get; init; } = Array.Empty<AssetEditValidationResult>();
    public UnityFsCompressionMode? AppliedBundleCompression { get; init; }
    public string? ReEncryptedProfileId { get; init; }
}

/// <summary>
/// Independent container round-trip verifier and staged-command container builder.
/// Always opens original and written containers through brand-new isolated <see cref="AssetsManager"/>
/// instances and verifies container structure, untouched object bit-for-bit SHA-256 identity,
/// PPtr preservation, and edited object integrity.
/// </summary>
public static class EditRoundTripVerifier
{
    public static EditRoundTripVerificationReport VerifyNoOpRoundTrip(
        string originalFilePath,
        string writtenFilePath)
    {
        return VerifyRoundTripCore(originalFilePath, writtenFilePath, expectations: null, isNoOp: true);
    }

    public static EditRoundTripVerificationReport VerifyRoundTrip(
        string originalFilePath,
        string writtenFilePath,
        IReadOnlyCollection<EditedObjectExpectation>? expectations = null)
    {
        return VerifyRoundTripCore(originalFilePath, writtenFilePath, expectations, isNoOp: false);
    }

    public static EditRoundTripVerificationReport VerifyRoundTripOrThrow(
        string originalFilePath,
        string writtenFilePath,
        IReadOnlyCollection<EditedObjectExpectation>? expectations = null)
    {
        var report = VerifyRoundTrip(originalFilePath, writtenFilePath, expectations);
        if (!report.Passed)
        {
            throw new InvalidDataException(report.ToSummaryString());
        }
        return report;
    }

    public static byte[] BuildNoOpRepackedContainerBytes(
        string sourceFilePath,
        UnityFsCompressionMode? bundleCompression = null)
    {
        if (string.IsNullOrWhiteSpace(sourceFilePath))
        {
            throw new ArgumentException("Source file path is required.", nameof(sourceFilePath));
        }

        string fullSourcePath = Path.GetFullPath(sourceFilePath);
        if (!File.Exists(fullSourcePath))
        {
            throw new FileNotFoundException($"Source file not found: '{fullSourcePath}'.", fullSourcePath);
        }

        if (UnitySplitArchive.IsFragment(fullSourcePath))
        {
            using var split = UnitySplitArchive.Open(fullSourcePath);
            return BuildNoOpRepackedContainerBytes(split.LogicalPath, bundleCompression);
        }
        var probe = AssetEditCapabilityRegistry.ProbeContainerCapabilities(fullSourcePath);
        if (probe.StorageKind == ContainerStorageKind.StandaloneSerializedFile)
        {
            byte[] standaloneBytes = ReadBoundedFile(fullSourcePath);
            ValidateStandaloneSerializedBytesReadable(standaloneBytes, Path.GetFileName(fullSourcePath));
            return standaloneBytes;
        }

        if (probe.StorageKind is ContainerStorageKind.UnityFsBundle or ContainerStorageKind.EncryptedUnityFsReversible)
        {
            UnityFsCompressionMode compression = bundleCompression ?? ChooseDefaultRepackCompression(probe.CompressionKind);
            return RepackBundleBytes(
                fullSourcePath,
                probe,
                compression,
                static (_, _) => Array.Empty<UnityFsEntryMutation>(),
                out _);
        }

        throw new NotSupportedException(
            $"Cannot no-op repack container '{fullSourcePath}' ({probe.StorageKind}, {probe.CompressionKind}): {probe.DiagnosticReason}");
    }

    public static ContainerPatchResult ApplyStagedCommandsToBytes(
        byte[] originalSerializedBytes,
        IReadOnlyList<AssetEditCommand> commands,
        string? serializedEntryName = null,
        Func<string, byte[]?>? resolveSidecar = null,
        Action<string, byte[]>? storeSidecar = null,
        string? defaultResSFileName = null,
        string? defaultResourceFileName = null,
        AssetEditCapabilityRegistry? registry = null,
        ContainerCompressionKind compressionKind = ContainerCompressionKind.None,
        ContainerStorageKind storageKind = ContainerStorageKind.StandaloneSerializedFile)
    {
        ArgumentNullException.ThrowIfNull(originalSerializedBytes);
        ArgumentNullException.ThrowIfNull(commands);

        var effectiveRegistry = registry ?? AssetEditCapabilityRegistry.Default;
        var updatedSidecars = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);

        if (commands.Count == 0)
        {
            ValidateStandaloneSerializedBytesReadable(originalSerializedBytes, serializedEntryName ?? "input.assets");
            return new ContainerPatchResult
            {
                ContainerBytes = (byte[])originalSerializedBytes.Clone(),
                UpdatedSidecarFiles = updatedSidecars,
                AppliedCommandCount = 0,
                ValidationResults = Array.Empty<AssetEditValidationResult>()
            };
        }

        // Up-front strict validation against parsed SerializedFile BEFORE any mutation occurs.
        var validationResults = ValidateCommandsAgainstSerializedBytes(
            originalSerializedBytes,
            serializedEntryName ?? "input.assets",
            commands,
            effectiveRegistry,
            compressionKind,
            storageKind);

        var blockingErrors = validationResults
            .Where(static r => !r.IsValid)
            .SelectMany(static r => r.BlockingReasons)
            .ToList();
        if (blockingErrors.Count > 0)
        {
            throw new InvalidOperationException(
                $"Refusing staged edit before mutation ({blockingErrors.Count} blocking validation issue(s)): {string.Join("; ", blockingErrors)}");
        }

        byte[]? ResolveLocalSidecar(string name)
        {
            string fileOnly = Path.GetFileName(name);
            if (updatedSidecars.TryGetValue(fileOnly, out var cached))
            {
                return cached;
            }
            return resolveSidecar?.Invoke(name);
        }

        void StoreLocalSidecar(string name, byte[] bytes)
        {
            string fileOnly = Path.GetFileName(name);
            updatedSidecars[fileOnly] = bytes;
            storeSidecar?.Invoke(name, bytes);
        }

        byte[] currentBytes = (byte[])originalSerializedBytes.Clone();
        string effectiveResS = defaultResSFileName ?? ((serializedEntryName ?? "output.assets") + ".resS");
        string effectiveResource = defaultResourceFileName ?? DeriveDefaultResourceName(serializedEntryName ?? "output.assets");

        for (int i = 0; i < commands.Count; i++)
        {
            currentBytes = ApplySingleCommandToSerializedBytes(
                currentBytes,
                commands[i],
                bundleEntryName: storageKind == ContainerStorageKind.StandaloneSerializedFile ? null : serializedEntryName,
                resolveSidecar: ResolveLocalSidecar,
                storeSidecar: StoreLocalSidecar,
                defaultResSFileName: effectiveResS,
                defaultResourceFileName: effectiveResource);
        }

        return new ContainerPatchResult
        {
            ContainerBytes = currentBytes,
            UpdatedSidecarFiles = updatedSidecars,
            AppliedCommandCount = commands.Count,
            ValidationResults = validationResults
        };
    }

    public static ContainerPatchResult BuildPatchedContainerBytes(
        string sourceContainerPath,
        IReadOnlyList<AssetEditCommand> commands,
        UnityFsCompressionMode? bundleCompression = null,
        AssetEditCapabilityRegistry? registry = null)
    {
        if (string.IsNullOrWhiteSpace(sourceContainerPath))
        {
            throw new ArgumentException("Source container path is required.", nameof(sourceContainerPath));
        }
        ArgumentNullException.ThrowIfNull(commands);

        string fullSourcePath = Path.GetFullPath(sourceContainerPath);
        if (!File.Exists(fullSourcePath))
        {
            throw new FileNotFoundException($"Source container not found: '{fullSourcePath}'.", fullSourcePath);
        }

        var effectiveRegistry = registry ?? AssetEditCapabilityRegistry.Default;
        if (UnitySplitArchive.IsFragment(fullSourcePath))
        {
            using var split = UnitySplitArchive.Open(fullSourcePath);
            return split.Build(commands, bundleCompression, effectiveRegistry);
        }
        var probe = AssetEditCapabilityRegistry.ProbeContainerCapabilities(fullSourcePath);

        if (commands.Count == 0)
        {
            UnityFsCompressionMode? chosenComp = probe.StorageKind is ContainerStorageKind.UnityFsBundle or ContainerStorageKind.EncryptedUnityFsReversible
                ? (bundleCompression ?? ChooseDefaultRepackCompression(probe.CompressionKind))
                : null;
            byte[] noOpBytes = BuildNoOpRepackedContainerBytes(fullSourcePath, chosenComp);
            return new ContainerPatchResult
            {
                ContainerBytes = noOpBytes,
                AppliedCommandCount = 0,
                AppliedBundleCompression = chosenComp,
                ReEncryptedProfileId = probe.ReEncryptProfileId
            };
        }

        if (probe.StorageKind is not (ContainerStorageKind.StandaloneSerializedFile or ContainerStorageKind.UnityFsBundle or ContainerStorageKind.EncryptedUnityFsReversible))
        {
            throw new NotSupportedException(
                $"Refusing edit on ReadOnly container '{fullSourcePath}' ({probe.StorageKind}, {probe.CompressionKind}): {probe.DiagnosticReason}");
        }

        if (probe.StorageKind == ContainerStorageKind.StandaloneSerializedFile)
        {
            byte[] original = ReadBoundedFile(fullSourcePath);
            string sourceDir = Path.GetDirectoryName(fullSourcePath) ?? string.Empty;
            string sourceFileName = Path.GetFileName(fullSourcePath);

            return ApplyStagedCommandsToBytes(
                original,
                commands,
                serializedEntryName: sourceFileName,
                resolveSidecar: resName =>
                {
                    string candidate = Path.Combine(sourceDir, Path.GetFileName(resName));
                    return File.Exists(candidate) ? ReadBoundedFile(candidate) : null;
                },
                storeSidecar: null,
                defaultResSFileName: sourceFileName + ".resS",
                defaultResourceFileName: DeriveDefaultResourceName(sourceFileName),
                registry: effectiveRegistry,
                compressionKind: probe.CompressionKind,
                storageKind: probe.StorageKind);
        }

        UnityFsCompressionMode targetCompression = bundleCompression ?? ChooseDefaultRepackCompression(probe.CompressionKind);
        var allValidations = new List<AssetEditValidationResult>(commands.Count);

        byte[] repackedBundle = RepackBundleBytes(
            fullSourcePath,
            probe,
            targetCompression,
            (bundle, payload) =>
            {
                allValidations.Clear();

                var nodesByPath = new Dictionary<string, BundleFile.Node>(bundle.DirectoryNodes.Count, StringComparer.Ordinal);
                var serializedNodes = new List<BundleFile.Node>();
                var sidecarPathByFileName = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

                foreach (var node in bundle.DirectoryNodes)
                {
                    nodesByPath[node.path] = node;
                    if ((node.flags & 4) != 0)
                    {
                        serializedNodes.Add(node);
                    }
                    else
                    {
                        sidecarPathByFileName.TryAdd(node.path, node.path);
                        sidecarPathByFileName.TryAdd(Path.GetFileName(node.path), node.path);
                    }
                }

                string ResolveEntry(string? requested)
                {
                    if (string.IsNullOrWhiteSpace(requested))
                    {
                        if (serializedNodes.Count == 1)
                        {
                            return serializedNodes[0].path;
                        }
                        throw new InvalidDataException(
                            $"Bundle contains {serializedNodes.Count} serialized entries; each command must specify SerializedFileName.");
                    }

                    string trimmed = requested.Trim();
                    if (nodesByPath.TryGetValue(trimmed, out var exact))
                    {
                        if ((exact.flags & 4) == 0)
                        {
                            throw new InvalidDataException($"UnityFS entry '{trimmed}' is not marked as serialized.");
                        }
                        return exact.path;
                    }

                    var byFileName = serializedNodes.FirstOrDefault(n =>
                        string.Equals(Path.GetFileName(n.path), trimmed, StringComparison.OrdinalIgnoreCase));
                    if (byFileName != null)
                    {
                        return byFileName.path;
                    }

                    throw new InvalidDataException($"No serialized UnityFS entry named '{trimmed}' was found.");
                }

                // Group commands by serialized entry while preserving exact execution order per entry
                var entryOrder = new List<string>();
                var commandsByEntry = new Dictionary<string, List<AssetEditCommand>>(StringComparer.Ordinal);
                foreach (var cmd in commands)
                {
                    string entryPath = ResolveEntry(cmd.Target.SerializedFileName);
                    if (!commandsByEntry.TryGetValue(entryPath, out var list))
                    {
                        list = new List<AssetEditCommand>();
                        commandsByEntry[entryPath] = list;
                        entryOrder.Add(entryPath);
                    }
                    list.Add(cmd);
                }

                // Validate all entries up-front before mutating anything
                var rawEntryBytes = new Dictionary<string, byte[]>(entryOrder.Count, StringComparer.Ordinal);
                var allBlocking = new List<string>();
                foreach (string entryPath in entryOrder)
                {
                    var node = nodesByPath[entryPath];
                    byte[] entryBytes = payload.Slice(checked((int)node.offset), checked((int)node.size)).ToArray();
                    rawEntryBytes[entryPath] = entryBytes;

                    var entryValidations = ValidateCommandsAgainstSerializedBytes(
                        entryBytes,
                        entryPath,
                        commandsByEntry[entryPath],
                        effectiveRegistry,
                        probe.CompressionKind,
                        probe.StorageKind);
                    allValidations.AddRange(entryValidations);

                    foreach (var v in entryValidations)
                    {
                        if (!v.IsValid)
                        {
                            allBlocking.AddRange(v.BlockingReasons);
                        }
                    }
                }

                if (allBlocking.Count > 0)
                {
                    throw new InvalidOperationException(
                        $"Refusing bundle edit before mutation ({allBlocking.Count} blocking validation issue(s)): {string.Join("; ", allBlocking)}");
                }

                // Apply verified mutations after all validations succeed
                var workingSidecars = new Dictionary<string, byte[]>(StringComparer.Ordinal);
                var modifiedSidecarPaths = new HashSet<string>(StringComparer.Ordinal);
                var addedSidecarOrder = new List<string>();
                var addedSidecarSet = new HashSet<string>(StringComparer.Ordinal);

                foreach (var node in bundle.DirectoryNodes)
                {
                    if ((node.flags & 4) == 0)
                    {
                        workingSidecars[node.path] = payload.Slice(checked((int)node.offset), checked((int)node.size)).ToArray();
                    }
                }

                byte[]? ResolveBundleSidecar(string name)
                {
                    string fileOnly = Path.GetFileName(name);
                    if (sidecarPathByFileName.TryGetValue(name, out var exact) && workingSidecars.TryGetValue(exact, out var eb))
                    {
                        return eb;
                    }
                    if (sidecarPathByFileName.TryGetValue(fileOnly, out var mapped) && workingSidecars.TryGetValue(mapped, out var mb))
                    {
                        return mb;
                    }
                    return null;
                }

                void StoreBundleSidecar(string name, byte[] bytes)
                {
                    string fileOnly = Path.GetFileName(name);
                    string targetPath;
                    if (sidecarPathByFileName.TryGetValue(name, out var exact))
                    {
                        targetPath = exact;
                    }
                    else if (sidecarPathByFileName.TryGetValue(fileOnly, out var mapped))
                    {
                        targetPath = mapped;
                    }
                    else
                    {
                        targetPath = fileOnly;
                        if (addedSidecarSet.Add(targetPath))
                        {
                            addedSidecarOrder.Add(targetPath);
                        }
                    }

                    workingSidecars[targetPath] = bytes;
                    sidecarPathByFileName[name] = targetPath;
                    sidecarPathByFileName[fileOnly] = targetPath;
                    modifiedSidecarPaths.Add(targetPath);
                }

                var updatedEntries = new Dictionary<string, byte[]>(entryOrder.Count, StringComparer.Ordinal);
                foreach (string entryPath in entryOrder)
                {
                    byte[] current = rawEntryBytes[entryPath];
                    foreach (var cmd in commandsByEntry[entryPath])
                    {
                        current = ApplySingleCommandToSerializedBytes(
                            current,
                            cmd,
                            bundleEntryName: entryPath,
                            resolveSidecar: ResolveBundleSidecar,
                            storeSidecar: StoreBundleSidecar,
                            defaultResSFileName: entryPath + ".resS",
                            defaultResourceFileName: entryPath + ".resource");
                    }
                    updatedEntries[entryPath] = current;
                }

                var mutations = new List<UnityFsEntryMutation>(updatedEntries.Count + modifiedSidecarPaths.Count);
                foreach (var node in bundle.DirectoryNodes)
                {
                    if (updatedEntries.TryGetValue(node.path, out var editedSerialized))
                    {
                        mutations.Add(new UnityFsEntryMutation(node.path, editedSerialized));
                    }
                    else if (modifiedSidecarPaths.Contains(node.path))
                    {
                        mutations.Add(new UnityFsEntryMutation(node.path, workingSidecars[node.path]));
                    }
                }

                foreach (string addedPath in addedSidecarOrder)
                {
                    if (modifiedSidecarPaths.Contains(addedPath))
                    {
                        mutations.Add(new UnityFsEntryMutation(addedPath, workingSidecars[addedPath], FlagsIfAdded: 0u));
                    }
                }

                return mutations;
            },
            out string? reEncryptProfileId);

        return new ContainerPatchResult
        {
            ContainerBytes = repackedBundle,
            AppliedCommandCount = commands.Count,
            ValidationResults = allValidations,
            AppliedBundleCompression = targetCompression,
            ReEncryptedProfileId = reEncryptProfileId
        };
    }

    public static ContainerPatchResult WritePatchedContainerCopy(
        string sourceContainerPath,
        string outputContainerPath,
        IReadOnlyList<AssetEditCommand> commands,
        UnityFsCompressionMode? bundleCompression = null,
        AssetEditCapabilityRegistry? registry = null)
    {
        if (string.IsNullOrWhiteSpace(outputContainerPath))
        {
            throw new ArgumentException("Output container path is required.", nameof(outputContainerPath));
        }

        string fullOutputPath = Path.GetFullPath(outputContainerPath);
        if (File.Exists(fullOutputPath))
        {
            throw new IOException($"Output file already exists: '{fullOutputPath}'.");
        }

        if (UnitySplitArchive.IsFragment(sourceContainerPath))
        {
            using var split = UnitySplitArchive.Open(sourceContainerPath);
            var patch = split.Build(commands, bundleCompression, registry);
            var transaction = split.WriteAsync(patch, commands, fullOutputPath, new AssetEditTransactionOptions
            {
                JournalDirectory = Path.Combine(Path.GetDirectoryName(fullOutputPath)!, ".assetstudio-transactions")
            }, false, null, default).GetAwaiter().GetResult();
            if (!transaction.IsSuccess)
                throw new IOException($"Split archive write failed ({transaction.Status}): {transaction.FailureReason} " +
                    string.Join(" ", transaction.ValidationErrors.Concat(transaction.VerificationFailures.Select(f => f.Reason))));
            return patch;
        }
        if (UnitySplitArchive.IsFragment(fullOutputPath))
            throw new InvalidDataException("A single container cannot be written as one fragment of a split archive.");
        var patchResult = BuildPatchedContainerBytes(sourceContainerPath, commands, bundleCompression, registry);

        string outputDir = Path.GetDirectoryName(fullOutputPath)
            ?? throw new ArgumentException($"Invalid output path: '{fullOutputPath}'.", nameof(outputContainerPath));
        Directory.CreateDirectory(outputDir);

        var writtenSidecars = new List<string>();
        bool wroteMainOutput = false;
        try
        {
            foreach (var kv in patchResult.UpdatedSidecarFiles)
            {
                string sidecarPath = Path.Combine(outputDir, Path.GetFileName(kv.Key));
                if (File.Exists(sidecarPath))
                {
                    throw new IOException($"Sidecar output already exists: '{sidecarPath}'.");
                }
                TextAssetEditor.WriteNewFile(sidecarPath, kv.Value);
                writtenSidecars.Add(sidecarPath);
            }

            TextAssetEditor.WriteNewFile(fullOutputPath, patchResult.ContainerBytes);
            wroteMainOutput = true;
            return patchResult;
        }
        catch
        {
            if (wroteMainOutput)
            {
                try { if (File.Exists(fullOutputPath)) File.Delete(fullOutputPath); } catch { }
            }
            foreach (string sidecar in writtenSidecars)
            {
                try { if (File.Exists(sidecar)) File.Delete(sidecar); } catch { }
            }
            throw;
        }
    }

    private static EditRoundTripVerificationReport VerifyRoundTripCore(
        string originalFilePath,
        string writtenFilePath,
        IReadOnlyCollection<EditedObjectExpectation>? expectations,
        bool isNoOp)
    {
        if (string.IsNullOrWhiteSpace(originalFilePath))
        {
            throw new ArgumentException("Original file path is required.", nameof(originalFilePath));
        }
        if (string.IsNullOrWhiteSpace(writtenFilePath))
        {
            throw new ArgumentException("Written file path is required.", nameof(writtenFilePath));
        }

        using var originalSplit = UnitySplitArchive.IsFragment(originalFilePath) ? UnitySplitArchive.Open(originalFilePath) : null;
        using var writtenSplit = UnitySplitArchive.IsFragment(writtenFilePath) ? UnitySplitArchive.Open(writtenFilePath) : null;
        string origFull = originalSplit?.LogicalPath ?? Path.GetFullPath(originalFilePath);
        string writtenFull = writtenSplit?.LogicalPath ?? Path.GetFullPath(writtenFilePath);

        var issues = new List<RoundTripVerificationIssue>();
        var editedDetails = new List<EditedObjectVerificationDetail>();

        if (!File.Exists(origFull))
        {
            issues.Add(new RoundTripVerificationIssue("ORIGINAL_FILE_MISSING", null, null, $"Original file does not exist: '{origFull}'."));
        }
        if (!File.Exists(writtenFull))
        {
            issues.Add(new RoundTripVerificationIssue("WRITTEN_FILE_MISSING", null, null, $"Written file does not exist: '{writtenFull}'."));
        }

        if (issues.Count > 0)
        {
            return new EditRoundTripVerificationReport
            {
                Passed = false,
                IsNoOpVerification = isNoOp,
                OriginalFilePath = origFull,
                WrittenFilePath = writtenFull,
                Issues = issues
            };
        }

        var expectationList = expectations != null ? expectations.ToList() : new List<EditedObjectExpectation>();
        if (isNoOp && expectationList.Count > 0)
        {
            issues.Add(new RoundTripVerificationIssue("NOOP_WITH_EXPECTATIONS", null, null, "No-op round-trip verification expects zero edited objects."));
        }

        // 1. Verify low-level container header, compression, directory nodes/flags/order, and non-serialized entries independently
        VerifyContainerStructureAndEntries(
            origFull,
            writtenFull,
            expectationList,
            isNoOp,
            issues,
            out int bundleDirectoryNodesVerified,
            out int untouchedNonSerializedEntriesVerified);

        // 2. Open BOTH original and written files through completely independent brand-new AssetsManager instances
        using var origManager = CreateIsolatedAssetsManager();
        using var writtenManager = CreateIsolatedAssetsManager();

        try
        {
            origManager.LoadFiles(origFull);
        }
        catch (Exception ex)
        {
            issues.Add(new RoundTripVerificationIssue("ORIGINAL_LOAD_FAILED", null, null, $"Failed to load original file: {ex.Message}"));
        }

        try
        {
            writtenManager.LoadFiles(writtenFull);
        }
        catch (Exception ex)
        {
            issues.Add(new RoundTripVerificationIssue("WRITTEN_LOAD_FAILED", null, null, $"Failed to load written file: {ex.Message}"));
        }

        foreach (var diag in writtenManager.Diagnostics)
        {
            if (diag.Severity == AssetDiagnosticSeverity.Error)
            {
                issues.Add(new RoundTripVerificationIssue(
                    "WRITTEN_PARSE_DIAGNOSTIC",
                    diag.FilePath != null ? Path.GetFileName(diag.FilePath) : null,
                    diag.ObjectPathId,
                    $"Parse error diagnostic [{diag.Code}]: {diag.Message}"));
            }
        }

        int origFileCount = origManager.assetsFileList.Count;
        int writtenFileCount = writtenManager.assetsFileList.Count;

        if (origFileCount == 0)
        {
            issues.Add(new RoundTripVerificationIssue("ORIGINAL_NO_SERIALIZED_FILES", null, null, "Original container produced zero SerializedFiles."));
        }
        if (writtenFileCount == 0)
        {
            issues.Add(new RoundTripVerificationIssue("WRITTEN_NO_SERIALIZED_FILES", null, null, "Written container produced zero SerializedFiles."));
        }
        if (origFileCount != writtenFileCount)
        {
            issues.Add(new RoundTripVerificationIssue(
                "SERIALIZED_FILE_COUNT_MISMATCH",
                null,
                null,
                $"SerializedFile count changed: original={origFileCount}, written={writtenFileCount}."));
        }

        var matchedExpectations = new HashSet<EditedObjectExpectation>();
        int totalObjectsVerified = 0;
        int untouchedObjectsVerified = 0;
        int editedObjectsVerified = 0;
        int untouchedPPtrRefsVerified = 0;

        var writtenByName = new Dictionary<string, SerializedFile>(StringComparer.OrdinalIgnoreCase);
        foreach (var wf in writtenManager.assetsFileList)
        {
            string key = wf.fileName ?? string.Empty;
            if (!writtenByName.TryAdd(key, wf))
            {
                issues.Add(new RoundTripVerificationIssue("DUPLICATE_WRITTEN_SERIALIZED_FILE", key, null, $"Duplicate written SerializedFile name '{key}'."));
            }
        }

        for (int fIdx = 0; fIdx < origManager.assetsFileList.Count; fIdx++)
        {
            var origSf = origManager.assetsFileList[fIdx];
            string sfName = origSf.fileName ?? string.Empty;

            // Match by exact filename first, or single-file positional fallback for standalone renamed copies
            SerializedFile? writtenSf = null;
            if (writtenByName.TryGetValue(sfName, out var exactMatch))
            {
                writtenSf = exactMatch;
            }
            else if (origFileCount == 1 && writtenFileCount == 1)
            {
                writtenSf = writtenManager.assetsFileList[0];
            }

            if (writtenSf == null)
            {
                issues.Add(new RoundTripVerificationIssue(
                    "SERIALIZED_FILE_MISSING",
                    sfName,
                    null,
                    $"Original SerializedFile '{sfName}' is missing in written container."));
                continue;
            }

            VerifySerializedFileLayout(writtenSf, issues);
            VerifyExternalsIdentical(origSf, writtenSf, issues);

            if (origSf.m_Objects.Count != writtenSf.m_Objects.Count)
            {
                issues.Add(new RoundTripVerificationIssue(
                    "OBJECT_COUNT_MISMATCH",
                    sfName,
                    null,
                    $"Object count changed in '{sfName}': original={origSf.m_Objects.Count}, written={writtenSf.m_Objects.Count}."));
            }

            // Verify no extra/unexpected PathIDs appeared in writtenSf
            foreach (var writtenInfo in writtenSf.m_Objects)
            {
                if (!origSf.ObjectInfoDic.ContainsKey(writtenInfo.m_PathID))
                {
                    issues.Add(new RoundTripVerificationIssue(
                        "UNEXPECTED_OBJECT_ADDED",
                        sfName,
                        writtenInfo.m_PathID,
                        $"Written file '{sfName}' contains unexpected PathID {writtenInfo.m_PathID} not present in original."));
                }
            }

            foreach (var origInfo in origSf.m_Objects)
            {
                long pathId = origInfo.m_PathID;
                if (!writtenSf.ObjectInfoDic.TryGetValue(pathId, out var writtenInfo))
                {
                    issues.Add(new RoundTripVerificationIssue(
                        "OBJECT_MISSING",
                        sfName,
                        pathId,
                        $"Object PathID {pathId} ({(ClassIDType)origInfo.classID}) is missing in written '{sfName}'."));
                    continue;
                }

                totalObjectsVerified++;

                byte[] origRaw = AssetEditTarget.ReadRawObjectBytes(origSf, origInfo);
                byte[] writtenRaw = AssetEditTarget.ReadRawObjectBytes(writtenSf, writtenInfo);
                string origSha = AssetEditTarget.ComputeSha256Hex(origRaw);
                string writtenSha = AssetEditTarget.ComputeSha256Hex(writtenRaw);

                var matchingExp = FindExpectation(expectationList, sfName, writtenSf.fileName, pathId, origFileCount == 1);
                if (matchingExp != null)
                {
                    matchedExpectations.Add(matchingExp);
                    bool editedOk = true;
                    string? editedError = null;

                    if (matchingExp.ExpectedClassId != ClassIDType.UnknownType
                        && writtenInfo.classID != (int)matchingExp.ExpectedClassId)
                    {
                        editedOk = false;
                        editedError = $"Expected class {matchingExp.ExpectedClassId}, found {(ClassIDType)writtenInfo.classID}.";
                    }
                    else if (!writtenSf.TryGetObject(pathId, out var writtenObj) || writtenObj == null)
                    {
                        editedOk = false;
                        editedError = $"Edited object PathID {pathId} failed to instantiate as a concrete Unity object.";
                    }
                    else
                    {
                        if (matchingExp.ExpectedClassId != ClassIDType.UnknownType && writtenObj.type != matchingExp.ExpectedClassId)
                        {
                            editedOk = false;
                            editedError = $"Parsed object type '{writtenObj.type}' does not match expected '{matchingExp.ExpectedClassId}'.";
                        }

                        if (editedOk
                            && matchingExp.ExpectedRawPayloadSha256 != null
                            && !string.Equals(writtenSha, matchingExp.ExpectedRawPayloadSha256, StringComparison.OrdinalIgnoreCase))
                        {
                            editedOk = false;
                            editedError = $"Raw payload SHA-256 mismatch: expected {matchingExp.ExpectedRawPayloadSha256}, actual {writtenSha}.";
                        }

                        if (editedOk && writtenInfo.serializedType?.m_Type is { m_Nodes.Count: > 0 } typeTree)
                        {
                            try
                            {
                                using var clone = writtenSf.reader.Clone();
                                var objReader = new ObjectReader(clone, writtenSf, writtenInfo);
                                objReader.Reset();
                                _ = TypeTreeHelper.ReadType(typeTree, objReader);
                                if (objReader.Position != writtenInfo.byteStart + writtenInfo.byteSize)
                                {
                                    editedOk = false;
                                    editedError = $"Edited object TypeTree consumed {objReader.Position - writtenInfo.byteStart} of {writtenInfo.byteSize} bytes.";
                                }
                            }
                            catch (Exception ex)
                            {
                                editedOk = false;
                                editedError = $"Edited object TypeTree read-back failed: {ex.Message}";
                            }
                        }

                        if (editedOk && matchingExp.AssertEditedObject != null)
                        {
                            try
                            {
                                matchingExp.AssertEditedObject(writtenObj, writtenSf);
                            }
                            catch (Exception ex)
                            {
                                editedOk = false;
                                editedError = $"Edited object assertion failed: {ex.Message}";
                            }
                        }
                    }

                    editedDetails.Add(new EditedObjectVerificationDetail(
                        sfName,
                        pathId,
                        (ClassIDType)writtenInfo.classID,
                        origInfo.byteSize,
                        writtenInfo.byteSize,
                        origSha,
                        writtenSha,
                        editedOk,
                        editedError));

                    if (editedOk)
                    {
                        editedObjectsVerified++;
                    }
                    else
                    {
                        issues.Add(new RoundTripVerificationIssue(
                            "EDITED_OBJECT_VERIFICATION_FAILED",
                            sfName,
                            pathId,
                            editedError ?? "Edited object verification failed."));
                    }
                }
                else
                {
                    bool untouchedOk = true;
                    if (origInfo.classID != writtenInfo.classID)
                    {
                        untouchedOk = false;
                        issues.Add(new RoundTripVerificationIssue(
                            "UNTOUCHED_CLASS_CHANGED",
                            sfName,
                            pathId,
                            $"Untouched object PathID {pathId} class changed from {(ClassIDType)origInfo.classID} to {(ClassIDType)writtenInfo.classID}."));
                    }

                    if (origInfo.byteSize != writtenInfo.byteSize)
                    {
                        untouchedOk = false;
                        issues.Add(new RoundTripVerificationIssue(
                            "UNTOUCHED_SIZE_CHANGED",
                            sfName,
                            pathId,
                            $"Untouched object PathID {pathId} byteSize changed from {origInfo.byteSize} to {writtenInfo.byteSize}."));
                    }

                    if (!string.Equals(origSha, writtenSha, StringComparison.Ordinal))
                    {
                        untouchedOk = false;
                        issues.Add(new RoundTripVerificationIssue(
                            "UNTOUCHED_BYTES_CHANGED",
                            sfName,
                            pathId,
                            $"Untouched object PathID {pathId} ({(ClassIDType)origInfo.classID}) payload SHA-256 drifted: original={origSha}, written={writtenSha}."));
                    }

                    if (origSf.TryGetObject(pathId, out var origObj) && origObj != null)
                    {
                        if (!writtenSf.TryGetObject(pathId, out var writtenObj) || writtenObj == null)
                        {
                            untouchedOk = false;
                            issues.Add(new RoundTripVerificationIssue(
                                "UNTOUCHED_OBJECT_PARSE_FAILED",
                                sfName,
                                pathId,
                                $"Untouched object PathID {pathId} ({origObj.type}) failed to parse in written file."));
                        }
                        else if (origObj.type != writtenObj.type)
                        {
                            untouchedOk = false;
                            issues.Add(new RoundTripVerificationIssue(
                                "UNTOUCHED_PARSED_TYPE_CHANGED",
                                sfName,
                                pathId,
                                $"Untouched object PathID {pathId} parsed type changed from {origObj.type} to {writtenObj.type}."));
                        }
                        else
                        {
                            var origPPtrs = ExtractKnownPPtrs(origObj);
                            var writtenPPtrs = ExtractKnownPPtrs(writtenObj);
                            if (origPPtrs.Count != writtenPPtrs.Count || !origPPtrs.SequenceEqual(writtenPPtrs))
                            {
                                untouchedOk = false;
                                issues.Add(new RoundTripVerificationIssue(
                                    "UNTOUCHED_PPTR_MISMATCH",
                                    sfName,
                                    pathId,
                                    $"Untouched object PathID {pathId} ({origObj.type}) PPtr references changed during round-trip."));
                            }
                            else
                            {
                                untouchedPPtrRefsVerified += origPPtrs.Count;
                            }

                            if (!VerifyUntouchedStreamedPayloadIdentical(origObj, writtenObj, sfName, pathId, issues))
                            {
                                untouchedOk = false;
                            }
                        }
                    }

                    if (untouchedOk)
                    {
                        untouchedObjectsVerified++;
                    }
                }
            }
        }

        foreach (var exp in expectationList)
        {
            if (!matchedExpectations.Contains(exp))
            {
                issues.Add(new RoundTripVerificationIssue(
                    "EXPECTED_EDITED_OBJECT_NOT_FOUND",
                    exp.SerializedFileName,
                    exp.PathId,
                    $"Expected edited object PathID {exp.PathId} ({exp.ExpectedClassId}) was not found in '{exp.SerializedFileName ?? "*"}'."));
            }
        }

        return new EditRoundTripVerificationReport
        {
            Passed = issues.Count == 0,
            IsNoOpVerification = isNoOp,
            OriginalFilePath = origFull,
            WrittenFilePath = writtenFull,
            OriginalSerializedFileCount = origFileCount,
            WrittenSerializedFileCount = writtenFileCount,
            BundleDirectoryNodesVerified = bundleDirectoryNodesVerified,
            UntouchedNonSerializedEntriesVerified = untouchedNonSerializedEntriesVerified,
            TotalObjectsVerified = totalObjectsVerified,
            UntouchedObjectsVerified = untouchedObjectsVerified,
            EditedObjectsVerified = editedObjectsVerified,
            UntouchedPPtrReferencesVerified = untouchedPPtrRefsVerified,
            EditedObjectDetails = editedDetails,
            Issues = issues
        };
    }

    private static bool VerifyUntouchedStreamedPayloadIdentical(
        Object origObj,
        Object writtenObj,
        string sfName,
        long pathId,
        List<RoundTripVerificationIssue> issues)
    {
        if (origObj is Texture2D origTex && writtenObj is Texture2D writtenTex
            && (!string.IsNullOrEmpty(origTex.m_StreamData?.path) || !string.IsNullOrEmpty(writtenTex.m_StreamData?.path)))
        {
            string origStreamPath = origTex.m_StreamData?.path ?? string.Empty;
            string writtenStreamPath = writtenTex.m_StreamData?.path ?? string.Empty;
            if (!ShouldVerifyStreamedSidecar(origTex.assetsFile, origStreamPath, writtenTex.assetsFile, writtenStreamPath))
            {
                return true;
            }

            try
            {
                byte[] origData = origTex.image_data.GetData();
                byte[] writtenData = writtenTex.image_data.GetData();
                if (!origData.AsSpan().SequenceEqual(writtenData))
                {
                    issues.Add(new RoundTripVerificationIssue(
                        "UNTOUCHED_STREAMED_DATA_CHANGED",
                        sfName,
                        pathId,
                        $"Untouched streamed Texture2D PathID {pathId} ('{origTex.m_Name}') sidecar payload changed during round-trip."));
                    return false;
                }
            }
            catch (Exception ex)
            {
                issues.Add(new RoundTripVerificationIssue(
                    "UNTOUCHED_STREAMED_DATA_UNREADABLE",
                    sfName,
                    pathId,
                    $"Untouched streamed Texture2D PathID {pathId} ('{origTex.m_Name}') sidecar read-back failed: {ex.Message}"));
                return false;
            }
        }
        else if (origObj is AudioClip origClip && writtenObj is AudioClip writtenClip
                 && (!string.IsNullOrEmpty(origClip.m_Source) || !string.IsNullOrEmpty(writtenClip.m_Source)))
        {
            string origStreamPath = origClip.m_Source ?? string.Empty;
            string writtenStreamPath = writtenClip.m_Source ?? string.Empty;
            if (!ShouldVerifyStreamedSidecar(origClip.assetsFile, origStreamPath, writtenClip.assetsFile, writtenStreamPath))
            {
                return true;
            }

            try
            {
                byte[] origData = origClip.m_AudioData.GetData();
                byte[] writtenData = writtenClip.m_AudioData.GetData();
                if (!origData.AsSpan().SequenceEqual(writtenData))
                {
                    issues.Add(new RoundTripVerificationIssue(
                        "UNTOUCHED_STREAMED_DATA_CHANGED",
                        sfName,
                        pathId,
                        $"Untouched streamed AudioClip PathID {pathId} ('{origClip.m_Name}') sidecar payload changed during round-trip."));
                    return false;
                }
            }
            catch (Exception ex)
            {
                issues.Add(new RoundTripVerificationIssue(
                    "UNTOUCHED_STREAMED_DATA_UNREADABLE",
                    sfName,
                    pathId,
                    $"Untouched streamed AudioClip PathID {pathId} ('{origClip.m_Name}') sidecar read-back failed: {ex.Message}"));
                return false;
            }
        }

        return true;
    }

    private static bool ShouldVerifyStreamedSidecar(
        SerializedFile? origSf,
        string origStreamPath,
        SerializedFile? writtenSf,
        string writtenStreamPath)
    {
        // Bundle-internal archive:/ sidecars must always resolve and match bit-for-bit.
        if (origStreamPath.StartsWith("archive:/", StringComparison.OrdinalIgnoreCase)
            || writtenStreamPath.StartsWith("archive:/", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        // For loose standalone .assets copies written to a separate directory, verify the streamed
        // sidecar payload whenever both original and written loose sidecar files exist on disk.
        return StandaloneSidecarExists(origSf, origStreamPath)
            && StandaloneSidecarExists(writtenSf, writtenStreamPath);
    }

    private static bool StandaloneSidecarExists(SerializedFile? sf, string streamPath)
    {
        if (sf == null || string.IsNullOrWhiteSpace(streamPath))
        {
            return false;
        }

        string fileName = Path.GetFileName(streamPath);
        if (sf.assetsManager?.resourceFileReaders.ContainsKey(fileName) == true)
        {
            return true;
        }

        string? siblingPath = sf.GetStandaloneSiblingPath(fileName);
        if (!string.IsNullOrWhiteSpace(siblingPath) && File.Exists(siblingPath))
        {
            return true;
        }

        if (!string.IsNullOrWhiteSpace(sf.originalPath))
        {
            string? dir = Path.GetDirectoryName(sf.originalPath);
            if (!string.IsNullOrWhiteSpace(dir) && File.Exists(Path.Combine(dir, fileName)))
            {
                return true;
            }
        }

        return false;
    }

    private static AssetsManager CreateIsolatedAssetsManager() => new()
    {
        AutoLoadExternalDependencies = false,
        AutoLoadCatalogDependencies = false,
        ReportInputFailures = true,
        LazyLoading = false
    };

    private static void VerifyContainerStructureAndEntries(
        string origFull,
        string writtenFull,
        IReadOnlyList<EditedObjectExpectation> expectations,
        bool isNoOp,
        List<RoundTripVerificationIssue> issues,
        out int bundleNodesVerified,
        out int untouchedNonSerializedVerified)
    {
        bundleNodesVerified = 0;
        untouchedNonSerializedVerified = 0;

        try
        {
            using var origFs = File.Open(origFull, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var origReader = new FileReader(origFull, origFs);
            using var writtenFs = File.Open(writtenFull, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var writtenReader = new FileReader(writtenFull, writtenFs);

            if (origReader.FileType != writtenReader.FileType)
            {
                issues.Add(new RoundTripVerificationIssue(
                    "CONTAINER_TYPE_MISMATCH",
                    Path.GetFileName(writtenFull),
                    null,
                    $"Container type changed: original={origReader.FileType}, written={writtenReader.FileType}."));
                return;
            }

            if (writtenReader.FileType == FileType.BundleFile)
            {
                using var origBundle = new BundleFile(origReader, UnityFsBundleRepacker.SizeLimit);
                using var writtenBundle = new BundleFile(writtenReader, UnityFsBundleRepacker.SizeLimit);

                if (writtenBundle.m_Header.signature != "UnityFS")
                {
                    issues.Add(new RoundTripVerificationIssue(
                        "CONTAINER_UNEXPECTED_SIGNATURE",
                        null,
                        null,
                        $"Written bundle signature is '{writtenBundle.m_Header.signature}', expected 'UnityFS'."));
                }

                if (writtenReader.AppliedDecryptionProvider == null && writtenBundle.m_Header.size != writtenFs.Length)
                {
                    issues.Add(new RoundTripVerificationIssue(
                        "CONTAINER_HEADER_SIZE_MISMATCH",
                        null,
                        null,
                        $"Written UnityFS header size ({writtenBundle.m_Header.size}) does not match file length ({writtenFs.Length})."));
                }

                var origPayload = UnityFsBundleRepacker.GetBundlePayload(origBundle);
                var writtenPayload = UnityFsBundleRepacker.GetBundlePayload(writtenBundle);
                UnityFsBundleRepacker.ValidateDirectoryNodes(writtenBundle.DirectoryNodes, writtenPayload.Length);

                var origNodes = origBundle.DirectoryNodes;
                var writtenNodes = writtenBundle.DirectoryNodes;

                bool allowResSMutation = !isNoOp && expectations.Any(static e =>
                    e.ExpectedClassId is ClassIDType.Texture2D or ClassIDType.Mesh or ClassIDType.UnknownType);
                bool allowResourceMutation = !isNoOp && expectations.Any(static e =>
                    e.ExpectedClassId is ClassIDType.AudioClip or ClassIDType.UnknownType);
                int origSerializedNodeCount = origNodes.Count(static n => (n.flags & 4) != 0);

                if (isNoOp)
                {
                    if (origNodes.Count != writtenNodes.Count)
                    {
                        issues.Add(new RoundTripVerificationIssue(
                            "BUNDLE_DIRECTORY_COUNT_MISMATCH",
                            null,
                            null,
                            $"UnityFS directory node count changed during no-op round-trip: original={origNodes.Count}, written={writtenNodes.Count}."));
                    }
                }
                else if (writtenNodes.Count < origNodes.Count)
                {
                    issues.Add(new RoundTripVerificationIssue(
                        "BUNDLE_DIRECTORY_ENTRY_REMOVED",
                        null,
                        null,
                        $"UnityFS directory node count shrank: original={origNodes.Count}, written={writtenNodes.Count}."));
                }

                int commonCount = Math.Min(origNodes.Count, writtenNodes.Count);
                for (int i = 0; i < commonCount; i++)
                {
                    var origNode = origNodes[i];
                    var writtenNode = writtenNodes[i];
                    bundleNodesVerified++;

                    if (!string.Equals(origNode.path, writtenNode.path, StringComparison.Ordinal))
                    {
                        issues.Add(new RoundTripVerificationIssue(
                            "BUNDLE_DIRECTORY_ORDER_OR_PATH_MISMATCH",
                            writtenNode.path,
                            null,
                            $"UnityFS directory entry[{i}] path/order changed: original='{origNode.path}', written='{writtenNode.path}'."));
                        continue;
                    }

                    if (origNode.flags != writtenNode.flags)
                    {
                        issues.Add(new RoundTripVerificationIssue(
                            "BUNDLE_DIRECTORY_FLAGS_MISMATCH",
                            origNode.path,
                            null,
                            $"UnityFS directory entry '{origNode.path}' flags changed: original=0x{origNode.flags:X}, written=0x{writtenNode.flags:X}."));
                    }

                    var origSpan = origPayload.Slice(checked((int)origNode.offset), checked((int)origNode.size));
                    var writtenSpan = writtenPayload.Slice(checked((int)writtenNode.offset), checked((int)writtenNode.size));
                    bool isSerialized = (origNode.flags & 4) != 0;

                    if (isNoOp)
                    {
                        bool sameSize = origNode.size == writtenNode.size;
                        string origSha = AssetEditTarget.ComputeSha256Hex(origSpan);
                        string writtenSha = AssetEditTarget.ComputeSha256Hex(writtenSpan);
                        if (!sameSize || !string.Equals(origSha, writtenSha, StringComparison.Ordinal))
                        {
                            issues.Add(new RoundTripVerificationIssue(
                                "BUNDLE_ENTRY_BYTES_CHANGED",
                                origNode.path,
                                null,
                                $"UnityFS entry '{origNode.path}' drifted during no-op round-trip (size {origNode.size}->{writtenNode.size}, sha256 {origSha}->{writtenSha})."));
                        }
                        else if (!isSerialized)
                        {
                            untouchedNonSerializedVerified++;
                        }
                    }
                    else if (!isSerialized)
                    {
                        bool isResS = origNode.path.EndsWith(".resS", StringComparison.OrdinalIgnoreCase);
                        bool isResource = origNode.path.EndsWith(".resource", StringComparison.OrdinalIgnoreCase);
                        bool sidecarMutationAllowed = (isResS && allowResSMutation) || (isResource && allowResourceMutation);

                        if (!sidecarMutationAllowed)
                        {
                            string origSha = AssetEditTarget.ComputeSha256Hex(origSpan);
                            string writtenSha = AssetEditTarget.ComputeSha256Hex(writtenSpan);
                            if (origNode.size != writtenNode.size || !string.Equals(origSha, writtenSha, StringComparison.Ordinal))
                            {
                                issues.Add(new RoundTripVerificationIssue(
                                    "BUNDLE_NONSERIALIZED_ENTRY_CHANGED",
                                    origNode.path,
                                    null,
                                    $"Untouched non-serialized UnityFS entry '{origNode.path}' changed (size {origNode.size}->{writtenNode.size}, sha256 {origSha}->{writtenSha})."));
                            }
                            else
                            {
                                untouchedNonSerializedVerified++;
                            }
                        }
                        else if (writtenNode.size <= 0)
                        {
                            issues.Add(new RoundTripVerificationIssue(
                                "BUNDLE_SIDECAR_ENTRY_EMPTY",
                                origNode.path,
                                null,
                                $"Mutated sidecar UnityFS entry '{origNode.path}' has invalid empty size {writtenNode.size}."));
                        }
                    }
                    else
                    {
                        // Untouched serialized entry inside a multi-entry bundle must remain bit-for-bit identical
                        if (!IsSerializedEntryTargeted(origNode.path, expectations, origSerializedNodeCount == 1))
                        {
                            string origSha = AssetEditTarget.ComputeSha256Hex(origSpan);
                            string writtenSha = AssetEditTarget.ComputeSha256Hex(writtenSpan);
                            if (origNode.size != writtenNode.size || !string.Equals(origSha, writtenSha, StringComparison.Ordinal))
                            {
                                issues.Add(new RoundTripVerificationIssue(
                                    "BUNDLE_UNTOUCHED_SERIALIZED_ENTRY_CHANGED",
                                    origNode.path,
                                    null,
                                    $"Untouched serialized UnityFS entry '{origNode.path}' changed (size {origNode.size}->{writtenNode.size}, sha256 {origSha}->{writtenSha})."));
                            }
                        }
                    }
                }

                // Verify any appended directory nodes in edit mode are strictly expected sidecars
                if (!isNoOp && writtenNodes.Count > origNodes.Count)
                {
                    for (int i = origNodes.Count; i < writtenNodes.Count; i++)
                    {
                        var added = writtenNodes[i];
                        bundleNodesVerified++;
                        bool isAddedSerialized = (added.flags & 4) != 0;
                        bool isAllowedAddedResS = !isAddedSerialized && added.path.EndsWith(".resS", StringComparison.OrdinalIgnoreCase) && allowResSMutation;
                        bool isAllowedAddedResource = !isAddedSerialized && added.path.EndsWith(".resource", StringComparison.OrdinalIgnoreCase) && allowResourceMutation;

                        if (!isAllowedAddedResS && !isAllowedAddedResource)
                        {
                            issues.Add(new RoundTripVerificationIssue(
                                "BUNDLE_UNEXPECTED_ADDED_ENTRY",
                                added.path,
                                null,
                                $"Unexpected UnityFS directory entry '{added.path}' (flags=0x{added.flags:X}, size={added.size}) was appended."));
                        }
                    }
                }
            }
            else if (writtenReader.FileType == FileType.AssetsFile)
            {
                byte[] headerBytes = new byte[Math.Min(64, writtenFs.Length)];
                writtenFs.Position = 0;
                writtenFs.ReadExactly(headerBytes);
                if (!UnityHeaderProbe.IsSerializedFileHeader(headerBytes, writtenFs.Length))
                {
                    issues.Add(new RoundTripVerificationIssue(
                        "CONTAINER_INVALID_ASSETS_HEADER",
                        Path.GetFileName(writtenFull),
                        null,
                        "Written standalone file does not have a valid Unity SerializedFile header."));
                }
            }
            else
            {
                issues.Add(new RoundTripVerificationIssue(
                    "CONTAINER_UNRECOGNIZED_TYPE",
                    Path.GetFileName(writtenFull),
                    null,
                    $"Written container parsed as unexpected FileType '{writtenReader.FileType}'."));
            }
        }
        catch (Exception ex)
        {
            issues.Add(new RoundTripVerificationIssue(
                "CONTAINER_STRUCTURE_INVALID",
                Path.GetFileName(writtenFull),
                null,
                $"Written container failed structural header/directory verification: {ex.Message}"));
        }
    }

    private static bool IsSerializedEntryTargeted(
        string entryPath,
        IReadOnlyList<EditedObjectExpectation> expectations,
        bool isSingleSerializedEntry)
    {
        string entryFileName = Path.GetFileName(entryPath);
        for (int i = 0; i < expectations.Count; i++)
        {
            var exp = expectations[i];
            if (string.IsNullOrWhiteSpace(exp.SerializedFileName))
            {
                if (isSingleSerializedEntry)
                {
                    return true;
                }
                continue;
            }

            if (string.Equals(exp.SerializedFileName, entryPath, StringComparison.OrdinalIgnoreCase)
                || string.Equals(Path.GetFileName(exp.SerializedFileName), entryFileName, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static void VerifySerializedFileLayout(SerializedFile sf, List<RoundTripVerificationIssue> issues)
    {
        string sfName = sf.fileName ?? string.Empty;
        long streamLen = sf.reader?.BaseStream?.Length ?? 0;

        if (sf.header.m_DataOffset < 0 || sf.header.m_DataOffset > streamLen)
        {
            issues.Add(new RoundTripVerificationIssue(
                "SERIALIZED_DATA_OFFSET_INVALID",
                sfName,
                null,
                $"SerializedFile '{sfName}' dataOffset ({sf.header.m_DataOffset}) is out of stream bounds ({streamLen})."));
            return;
        }

        bool require8ByteAlign = sf.header.m_Version >= SerializedFileFormatVersion.LargeFilesSupport;
        if (require8ByteAlign && sf.header.m_DataOffset % 8 != 0)
        {
            issues.Add(new RoundTripVerificationIssue(
                "SERIALIZED_DATA_OFFSET_MISALIGNED",
                sfName,
                null,
                $"SerializedFile '{sfName}' dataOffset ({sf.header.m_DataOffset}) is not 8-byte aligned."));
        }

        if (sf.header.m_FileSize != streamLen)
        {
            issues.Add(new RoundTripVerificationIssue(
                "SERIALIZED_FILE_SIZE_MISMATCH",
                sfName,
                null,
                $"SerializedFile '{sfName}' header m_FileSize ({sf.header.m_FileSize}) does not match stream length ({streamLen})."));
        }

        long previousEnd = sf.header.m_DataOffset;
        foreach (var info in sf.m_Objects.OrderBy(static o => o.byteStart))
        {
            if (info.byteSize == 0 || info.byteStart < previousEnd || info.byteStart > streamLen - info.byteSize)
            {
                issues.Add(new RoundTripVerificationIssue(
                    "OBJECT_BOUNDS_INVALID",
                    sfName,
                    info.m_PathID,
                    $"Object PathID {info.m_PathID} has invalid or overlapping range [{info.byteStart}..{info.byteStart + info.byteSize}) in '{sfName}' (previousEnd={previousEnd}, streamLen={streamLen})."));
            }
            else if (require8ByteAlign && info.byteStart % 8 != 0)
            {
                issues.Add(new RoundTripVerificationIssue(
                    "OBJECT_OFFSET_MISALIGNED",
                    sfName,
                    info.m_PathID,
                    $"Object PathID {info.m_PathID} byteStart ({info.byteStart}) is not 8-byte aligned in '{sfName}'."));
            }

            previousEnd = Math.Max(previousEnd, info.byteStart + info.byteSize);
        }
    }

    private static void VerifyExternalsIdentical(SerializedFile origSf, SerializedFile writtenSf, List<RoundTripVerificationIssue> issues)
    {
        string sfName = origSf.fileName ?? string.Empty;
        var origExt = origSf.m_Externals ?? new List<FileIdentifier>();
        var writtenExt = writtenSf.m_Externals ?? new List<FileIdentifier>();

        if (origExt.Count != writtenExt.Count)
        {
            issues.Add(new RoundTripVerificationIssue(
                "EXTERNALS_COUNT_MISMATCH",
                sfName,
                null,
                $"m_Externals count changed in '{sfName}': original={origExt.Count}, written={writtenExt.Count}."));
            return;
        }

        for (int i = 0; i < origExt.Count; i++)
        {
            var a = origExt[i];
            var b = writtenExt[i];
            if (a.guid != b.guid
                || a.type != b.type
                || !string.Equals(a.pathName, b.pathName, StringComparison.Ordinal)
                || !string.Equals(a.fileName, b.fileName, StringComparison.Ordinal))
            {
                issues.Add(new RoundTripVerificationIssue(
                    "EXTERNALS_ENTRY_CHANGED",
                    sfName,
                    null,
                    $"m_Externals[{i}] changed in '{sfName}': original='{a.pathName}', written='{b.pathName}'."));
            }
        }
    }

    private static EditedObjectExpectation? FindExpectation(
        List<EditedObjectExpectation> expectations,
        string origSfName,
        string writtenSfName,
        long pathId,
        bool isSingleFile)
    {
        for (int i = 0; i < expectations.Count; i++)
        {
            var exp = expectations[i];
            if (exp.PathId != pathId)
            {
                continue;
            }

            if (string.IsNullOrWhiteSpace(exp.SerializedFileName))
            {
                if (isSingleFile)
                {
                    return exp;
                }
                continue;
            }

            if (string.Equals(exp.SerializedFileName, origSfName, StringComparison.OrdinalIgnoreCase)
                || string.Equals(exp.SerializedFileName, writtenSfName, StringComparison.OrdinalIgnoreCase)
                || string.Equals(Path.GetFileName(exp.SerializedFileName), origSfName, StringComparison.OrdinalIgnoreCase))
            {
                return exp;
            }
        }

        return null;
    }

    private static List<(string Slot, int FileId, long PathId)> ExtractKnownPPtrs(Object obj)
    {
        var list = new List<(string, int, long)>();

        switch (obj)
        {
            case GameObject go:
                if (go.m_Components != null)
                {
                    for (int i = 0; i < go.m_Components.Length; i++)
                    {
                        var c = go.m_Components[i];
                        if (c != null)
                        {
                            list.Add(($"m_Components[{i}]", c.m_FileID, c.m_PathID));
                        }
                    }
                }
                break;

            case Transform tr:
                if (tr.m_GameObject != null) list.Add(("m_GameObject", tr.m_GameObject.m_FileID, tr.m_GameObject.m_PathID));
                if (tr.m_Father != null) list.Add(("m_Father", tr.m_Father.m_FileID, tr.m_Father.m_PathID));
                if (tr.m_Children != null)
                {
                    for (int i = 0; i < tr.m_Children.Length; i++)
                    {
                        var ch = tr.m_Children[i];
                        if (ch != null)
                        {
                            list.Add(($"m_Children[{i}]", ch.m_FileID, ch.m_PathID));
                        }
                    }
                }
                break;

            case Material mat:
                if (mat.m_Shader != null) list.Add(("m_Shader", mat.m_Shader.m_FileID, mat.m_Shader.m_PathID));
                if (mat.m_Parent != null) list.Add(("m_Parent", mat.m_Parent.m_FileID, mat.m_Parent.m_PathID));
                if (mat.m_SavedProperties?.m_TexEnvs != null)
                {
                    foreach (var kv in mat.m_SavedProperties.m_TexEnvs)
                    {
                        if (kv.Value?.m_Texture != null)
                        {
                            list.Add(($"m_TexEnvs.{kv.Key}", kv.Value.m_Texture.m_FileID, kv.Value.m_Texture.m_PathID));
                        }
                    }
                }
                break;

            case Renderer renderer:
                if (renderer.m_GameObject != null) list.Add(("m_GameObject", renderer.m_GameObject.m_FileID, renderer.m_GameObject.m_PathID));
                if (renderer.m_ProbeAnchor != null) list.Add(("m_ProbeAnchor", renderer.m_ProbeAnchor.m_FileID, renderer.m_ProbeAnchor.m_PathID));
                if (renderer.m_Materials != null)
                {
                    for (int i = 0; i < renderer.m_Materials.Length; i++)
                    {
                        var m = renderer.m_Materials[i];
                        if (m != null)
                        {
                            list.Add(($"m_Materials[{i}]", m.m_FileID, m.m_PathID));
                        }
                    }
                }
                break;

            case MeshFilter mf:
                if (mf.m_GameObject != null) list.Add(("m_GameObject", mf.m_GameObject.m_FileID, mf.m_GameObject.m_PathID));
                if (mf.m_Mesh != null) list.Add(("m_Mesh", mf.m_Mesh.m_FileID, mf.m_Mesh.m_PathID));
                break;

            case MonoBehaviour mb:
                if (mb.m_GameObject != null) list.Add(("m_GameObject", mb.m_GameObject.m_FileID, mb.m_GameObject.m_PathID));
                if (mb.m_Script != null) list.Add(("m_Script", mb.m_Script.m_FileID, mb.m_Script.m_PathID));
                break;

            case Component comp:
                if (comp.m_GameObject != null) list.Add(("m_GameObject", comp.m_GameObject.m_FileID, comp.m_GameObject.m_PathID));
                break;
        }

        return list;
    }

    private static List<AssetEditValidationResult> ValidateCommandsAgainstSerializedBytes(
        byte[] serializedBytes,
        string entryName,
        IReadOnlyList<AssetEditCommand> commands,
        AssetEditCapabilityRegistry registry,
        ContainerCompressionKind compressionKind,
        ContainerStorageKind storageKind)
    {
        var results = new List<AssetEditValidationResult>(commands.Count);

        using var manager = CreateIsolatedAssetsManager();
        using var ms = new MemoryStream(serializedBytes, writable: false);
        using var reader = FileReader.OpenPlain(entryName, ms);
        var sf = new SerializedFile(reader, manager);
        var seenPathIds = new HashSet<long>();

        for (int i = 0; i < commands.Count; i++)
        {
            var cmd = commands[i];
            if (!sf.ObjectInfoDic.TryGetValue(cmd.Target.PathId, out var objInfo))
            {
                results.Add(new AssetEditValidationResult(
                    false,
                    EditSupportLevel.ReadOnly,
                    new[]
                    {
                        new AssetEditValidationIssue(
                            "TARGET_NOT_FOUND",
                            AssetEditValidationSeverity.Error,
                            $"Target PathID {cmd.Target.PathId} was not found in '{entryName}'.")
                    },
                    null));
                continue;
            }

            Object liveObj = InstantiateConcreteObject(sf, objInfo);
            AssetEditCommand commandToValidate = cmd;
            // If an earlier command in the same batch already targeted this PathID, allow the chained command
            // to validate against the initial layout while checking capability & value bounds.
            if (!seenPathIds.Add(cmd.Target.PathId) && !string.IsNullOrWhiteSpace(cmd.Target.OriginalObjectSha256))
            {
                var relaxedTarget = new AssetEditTarget
                {
                    ContainerFilePath = cmd.Target.ContainerFilePath,
                    SerializedFileName = cmd.Target.SerializedFileName,
                    PathId = cmd.Target.PathId,
                    ClassId = cmd.Target.ClassId,
                    AssetName = cmd.Target.AssetName,
                    ScopedKey = cmd.Target.ScopedKey,
                    OriginalObjectSha256 = string.Empty,
                    OriginalByteSize = cmd.Target.OriginalByteSize
                };
                commandToValidate = new AssetEditCommand(
                    cmd.Kind,
                    relaxedTarget,
                    cmd.FieldPath,
                    cmd.BeforeState,
                    cmd.AfterState,
                    cmd.Description,
                    cmd.CommandId,
                    cmd.CreatedUtc,
                    cmd.ExternalTypeTree,
                    cmd.AllowExperimental);
            }

            results.Add(commandToValidate.Validate(liveObj, sf, registry, compressionKind, storageKind));
        }

        return results;
    }

    private static Object InstantiateConcreteObject(SerializedFile sf, ObjectInfo objInfo)
    {
        var objReader = new ObjectReader(sf.reader, sf, objInfo);
        objReader.Reset();
        return (ClassIDType)objInfo.classID switch
        {
            ClassIDType.TextAsset => new TextAsset(objReader),
            ClassIDType.Texture2D => new Texture2D(objReader),
            ClassIDType.Material => new Material(objReader),
            ClassIDType.Transform => new Transform(objReader),
            ClassIDType.RectTransform => new RectTransform(objReader),
            ClassIDType.GameObject => new GameObject(objReader),
            ClassIDType.MonoBehaviour => new MonoBehaviour(objReader),
            ClassIDType.AudioClip => new AudioClip(objReader),
            ClassIDType.AnimationClip => new AnimationClip(objReader),
            _ => new Object(objReader)
        };
    }

    private static byte[] ApplySingleCommandToSerializedBytes(
        byte[] currentBytes,
        AssetEditCommand command,
        string? bundleEntryName,
        Func<string, byte[]?> resolveSidecar,
        Action<string, byte[]> storeSidecar,
        string defaultResSFileName,
        string defaultResourceFileName)
    {
        long pathId = command.Target.PathId;
        switch (command.Kind)
        {
            case AssetEditCommandKind.ReplaceTextAsset:
                {
                    byte[] payload = command.AfterState.TypedValue as byte[]
                        ?? command.AfterState.GetRawBytesCopy()
                        ?? throw new InvalidDataException("ReplaceTextAsset command is missing replacement bytes.");
                    return TextAssetEditor.ReplacePayload(currentBytes, pathId, payload);
                }

            case AssetEditCommandKind.ReplaceTexture2D:
                {
                    Texture2DReplacementSpec spec = command.AfterState.TypedValue switch
                    {
                        Texture2DReplacementSpec s => s,
                        Texture2DEditRequest r => r.ToReplacementSpec(),
                        _ => throw new InvalidDataException("ReplaceTexture2D command is missing a Texture2DReplacementSpec.")
                    };

                    byte[] edited = Texture2DEditor.PatchSerializedFileBytes(
                        currentBytes,
                        pathId,
                        spec,
                        bundleEntryName,
                        resolveSidecar,
                        defaultResSFileName,
                        out bool wroteStreamed,
                        out string? resSName,
                        out byte[]? updatedResS);

                    if (wroteStreamed && !string.IsNullOrEmpty(resSName) && updatedResS != null)
                    {
                        storeSidecar(resSName, updatedResS);
                    }

                    return edited;
                }

            case AssetEditCommandKind.ModifyMaterialProperty:
                {
                    if (command.AfterState.TypedValue is not MaterialEditSpec spec)
                    {
                        throw new InvalidDataException("ModifyMaterialProperty command is missing a MaterialEditSpec.");
                    }
                    return MaterialEditor.PatchSerializedFileBytes(currentBytes, pathId, spec);
                }

            case AssetEditCommandKind.ModifyTransform:
                {
                    if (command.AfterState.TypedValue is not TransformEditSpec spec)
                    {
                        throw new InvalidDataException("ModifyTransform command is missing a TransformEditSpec.");
                    }
                    return TransformGameObjectEditor.PatchTransformSerializedFileBytes(currentBytes, pathId, spec);
                }

            case AssetEditCommandKind.ModifyManagedReferences:
                return ManagedReferenceEditor.PatchSerializedFileBytes(currentBytes, pathId, ClassIDType.MonoBehaviour,
                    command.AfterState.TypedValue as ManagedReferenceEditSpec
                        ?? throw new InvalidDataException("Missing managed reference graph edits."));

            case AssetEditCommandKind.ModifyMonoBehaviourField:
                {
                    if (command.AfterState.TypedValue is not IReadOnlyList<MonoBehaviourFieldPatch> patches)
                    {
                        throw new InvalidDataException("ModifyMonoBehaviourField command is missing field patches.");
                    }
                    return MonoBehaviourFieldEditor.PatchSerializedFileBytes(currentBytes, pathId, patches, command.ExternalTypeTree);
                }

            case AssetEditCommandKind.GenericSerializedField:
                {
                    if (command.AfterState.TypedValue is not IReadOnlyList<GenericSerializedFieldPatch> patches)
                    {
                        throw new InvalidDataException("GenericSerializedField command is missing field patches.");
                    }
                    return TypeTreeFieldPatcher.PatchSerializedFileBytes(
                        currentBytes,
                        pathId,
                        command.Target.ClassId,
                        patches,
                        command.ExternalTypeTree);
                }

            case AssetEditCommandKind.ReplaceAudioClip:
                {
                    if (command.AfterState.TypedValue is not AudioClipReplacementSpec spec)
                    {
                        throw new InvalidDataException("ReplaceAudioClip command is missing an AudioClipReplacementSpec.");
                    }

                    byte[] edited = AudioClipEditor.PatchSerializedFileBytes(
                        currentBytes,
                        pathId,
                        spec,
                        bundleEntryName,
                        resolveSidecar,
                        defaultResourceFileName,
                        out bool wroteStreamed,
                        out string? resourceName,
                        out byte[]? updatedResource);

                    if (wroteStreamed && !string.IsNullOrEmpty(resourceName) && updatedResource != null)
                    {
                        storeSidecar(resourceName, updatedResource);
                    }

                    return edited;
                }

            case AssetEditCommandKind.ModifyAnimationClip:
                {
                    if (command.AfterState.TypedValue is not AnimationClipReplacementSpec spec)
                    {
                        throw new InvalidDataException("ModifyAnimationClip command is missing an AnimationClipReplacementSpec.");
                    }
                    return AnimationClipEditor.PatchSerializedFileBytes(currentBytes, pathId, spec, out _, out _, out _);
                }

            case AssetEditCommandKind.ReplaceRawObjectPayload:
                {
                    byte[] payload = command.AfterState.TypedValue as byte[]
                        ?? command.AfterState.GetRawBytesCopy()
                        ?? throw new InvalidDataException("ReplaceRawObjectPayload command is missing raw bytes.");
                    return SerializedFileObjectPatcher.PatchSingleObject(
                        currentBytes,
                        pathId,
                        command.Target.ClassId,
                        _ => (byte[])payload.Clone());
                }

            default:
                throw new NotSupportedException($"Unsupported edit command kind '{command.Kind}'.");
        }
    }

    private static byte[] RepackBundleBytes(
        string sourcePath,
        ContainerCapabilityProbeResult probe,
        UnityFsCompressionMode compression,
        Func<BundleFile, ReadOnlySpan<byte>, IReadOnlyList<UnityFsEntryMutation>> buildMutations,
        out string? reEncryptProfileId)
    {
        reEncryptProfileId = null;
        if (probe.StorageKind == ContainerStorageKind.UnityFsBundle)
        {
            using var source = File.Open(sourcePath, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (source.Length > UnityFsBundleRepacker.SizeLimit)
            {
                throw new NotSupportedException("Bundle exceeds 128 MiB editing limit.");
            }
            using var plainReader = FileReader.OpenPlain(sourcePath, source);
            using var bundle = new BundleFile(plainReader, UnityFsBundleRepacker.SizeLimit);
            var originalPayload = UnityFsBundleRepacker.GetBundlePayload(bundle);
            UnityFsBundleRepacker.ValidateDirectoryNodes(bundle.DirectoryNodes, originalPayload.Length);

            var mutations = buildMutations(bundle, originalPayload);
            return UnityFsBundleRepacker.BuildAndVerifyRepackedBundleBytes(
                bundle,
                originalPayload,
                mutations,
                compression,
                UnityFsBundleRepacker.DefaultChunkSize,
                out _,
                out _,
                out _);
        }

        // Reversible encrypted UnityFS bundle path
        if (!DecryptionHelper.TryFindMatchingProfile(sourcePath, out DecryptionProfile? matchedProfile, out _)
            || matchedProfile == null
            || !SymmetricBundleEncryptor.CanEncrypt(matchedProfile, out string? unsupportedReason))
        {
            throw new NotSupportedException($"Encrypted bundle '{Path.GetFileName(sourcePath)}' does not support reversible re-encryption.");
        }

        byte[] originalEncryptedPrefix;
        byte[] decryptedSourceBytes;
        using (var encryptedStream = File.Open(sourcePath, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            int prefixLength = (int)Math.Min(encryptedStream.Length, Math.Max(256L, matchedProfile.SkipBytes + 64L));
            originalEncryptedPrefix = new byte[prefixLength];
            encryptedStream.ReadExactly(originalEncryptedPrefix);
            encryptedStream.Position = 0;

            Stream? transformed = DecryptionHelper.CheckAndDecryptStream(encryptedStream, sourcePath, out _, out _);
            if (transformed == null || ReferenceEquals(transformed, encryptedStream))
            {
                throw new NotSupportedException($"Failed to decrypt bundle '{Path.GetFileName(sourcePath)}' with profile '{matchedProfile.Id}'.");
            }
            using (transformed)
            {
                if (transformed.Length > UnityFsBundleRepacker.SizeLimit)
                {
                    throw new NotSupportedException("Decrypted bundle exceeds 128 MiB editing limit.");
                }
                using var ms = new MemoryStream(checked((int)transformed.Length));
                transformed.Position = 0;
                transformed.CopyTo(ms);
                decryptedSourceBytes = ms.ToArray();
            }
        }

        byte[] repackedPlainBytes;
        using (var decMs = new MemoryStream(decryptedSourceBytes, writable: false))
        using (var decReader = FileReader.OpenPlain(sourcePath, decMs))
        using (var bundle = new BundleFile(decReader, UnityFsBundleRepacker.SizeLimit))
        {
            var originalPayload = UnityFsBundleRepacker.GetBundlePayload(bundle);
            UnityFsBundleRepacker.ValidateDirectoryNodes(bundle.DirectoryNodes, originalPayload.Length);
            var mutations = buildMutations(bundle, originalPayload);
            repackedPlainBytes = UnityFsBundleRepacker.BuildAndVerifyRepackedBundleBytes(
                bundle,
                originalPayload,
                mutations,
                compression,
                UnityFsBundleRepacker.DefaultChunkSize,
                out _,
                out _,
                out _);
        }

        if (!SymmetricBundleEncryptor.TryEncrypt(
                repackedPlainBytes,
                matchedProfile,
                sourcePath,
                originalEncryptedPrefix,
                out byte[] reEncryptedBytes,
                out string? encryptError))
        {
            throw new InvalidDataException($"Failed to re-encrypt bundle with profile '{matchedProfile.Id}': {encryptError}");
        }

        reEncryptProfileId = matchedProfile.Id;
        return reEncryptedBytes;
    }

    public sealed class InMemorySerializedObjectLease : IDisposable
    {
        private readonly MemoryStream _stream;
        private readonly FileReader _reader;
        private readonly AssetsManager _manager;

        internal InMemorySerializedObjectLease(MemoryStream stream, FileReader reader, AssetsManager manager, SerializedFile serializedFile, Object obj)
        {
            _stream = stream;
            _reader = reader;
            _manager = manager;
            SerializedFile = serializedFile;
            Object = obj;
        }

        public SerializedFile SerializedFile { get; }
        public Object Object { get; }

        public void Dispose()
        {
            _manager.Dispose();
            _reader.Dispose();
            _stream.Dispose();
        }
    }

    public static InMemorySerializedObjectLease? TryOpenObjectFromSerializedBytes(
        byte[] serializedBytes,
        string entryName,
        long pathId)
    {
        ArgumentNullException.ThrowIfNull(serializedBytes);
        string safeEntry = string.IsNullOrWhiteSpace(entryName) ? "preview.assets" : entryName;
        var ms = new MemoryStream(serializedBytes, writable: false);
        FileReader? reader = null;
        AssetsManager? manager = null;
        try
        {
            reader = FileReader.OpenPlain(safeEntry, ms);
            manager = CreateIsolatedAssetsManager();
            var sf = new SerializedFile(reader, manager);
            if (!sf.ObjectInfoDic.TryGetValue(pathId, out var objInfo))
            {
                manager.Dispose();
                reader.Dispose();
                ms.Dispose();
                return null;
            }

            var obj = InstantiateConcreteObject(sf, objInfo);
            return new InMemorySerializedObjectLease(ms, reader, manager, sf, obj);
        }
        catch
        {
            manager?.Dispose();
            reader?.Dispose();
            ms.Dispose();
            return null;
        }
    }

    private static void ValidateStandaloneSerializedBytesReadable(byte[] bytes, string fileName)
    {
        if (!UnityHeaderProbe.IsSerializedFileHeader(bytes, bytes.Length))
        {
            throw new NotSupportedException($"'{fileName}' is not a valid Unity SerializedFile.");
        }

        using var manager = CreateIsolatedAssetsManager();
        using var ms = new MemoryStream(bytes, writable: false);
        using var reader = FileReader.OpenPlain(fileName, ms);
        var sf = new SerializedFile(reader, manager);
        var issues = new List<RoundTripVerificationIssue>();
        VerifySerializedFileLayout(sf, issues);
        if (issues.Count > 0)
        {
            throw new InvalidDataException($"SerializedFile '{fileName}' failed layout validation: {issues[0].Message}");
        }
    }

    private static UnityFsCompressionMode ChooseDefaultRepackCompression(ContainerCompressionKind sourceCompression) =>
        sourceCompression switch
        {
            ContainerCompressionKind.None => UnityFsCompressionMode.None,
            ContainerCompressionKind.Lz4 => UnityFsCompressionMode.Lz4,
            _ => UnityFsCompressionMode.Lz4HC
        };

    internal static string DeriveDefaultResourceName(string fileName)
    {
        string nameOnly = Path.GetFileName(fileName);
        return nameOnly.EndsWith(".assets", StringComparison.OrdinalIgnoreCase)
            ? Path.GetFileNameWithoutExtension(nameOnly) + ".resource"
            : nameOnly + ".resource";
    }

    private static byte[] ReadBoundedFile(string path)
    {
        using var fs = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        if (fs.Length > SerializedFileObjectPatcher.DefaultSizeLimit)
        {
            throw new NotSupportedException("Source file exceeds 128 MiB editing limit.");
        }
        byte[] bytes = new byte[checked((int)fs.Length)];
        fs.ReadExactly(bytes);
        return bytes;
    }
}

#nullable enable
using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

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

public sealed class StagedContainerPatch : IDisposable
{
    private readonly DirectoryInfo? _ownedTempDirectory;
    private readonly IReadOnlyList<string> _ownedTempFiles;
    private int _disposed;

    internal StagedContainerPatch(
        string containerFilePath,
        long containerLength,
        string containerSha256,
        IReadOnlyDictionary<string, string> stagedSidecarFiles,
        int appliedCommandCount,
        IReadOnlyList<AssetEditValidationResult> validationResults,
        UnityFsCompressionMode? appliedBundleCompression,
        string? reEncryptedProfileId,
        DirectoryInfo? ownedTempDirectory = null,
        IReadOnlyList<string>? ownedTempFiles = null)
    {
        ContainerFilePath = containerFilePath;
        ContainerLength = containerLength;
        ContainerSha256 = containerSha256;
        StagedSidecarFiles = stagedSidecarFiles;
        AppliedCommandCount = appliedCommandCount;
        ValidationResults = validationResults;
        AppliedBundleCompression = appliedBundleCompression;
        ReEncryptedProfileId = reEncryptedProfileId;
        _ownedTempDirectory = ownedTempDirectory;
        _ownedTempFiles = ownedTempFiles ?? Array.Empty<string>();
    }

    ~StagedContainerPatch()
    {
        DisposeCore();
    }

    public string ContainerFilePath { get; }
    public long ContainerLength { get; }
    public string ContainerSha256 { get; }
    public IReadOnlyDictionary<string, string> StagedSidecarFiles { get; }
    public int AppliedCommandCount { get; }
    public IReadOnlyList<AssetEditValidationResult> ValidationResults { get; }
    public UnityFsCompressionMode? AppliedBundleCompression { get; }
    public string? ReEncryptedProfileId { get; }
    public bool IsDisposed => Volatile.Read(ref _disposed) != 0;

    public ContainerPatchResult ToInMemoryResult()
    {
        ObjectDisposedException.ThrowIf(IsDisposed, this);
        byte[] containerBytes = EditRoundTripVerifier.ReadBoundedFile(ContainerFilePath);
        var sidecars = new Dictionary<string, byte[]>(StagedSidecarFiles.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var kv in StagedSidecarFiles)
        {
            sidecars[Path.GetFileName(kv.Key)] = EditRoundTripVerifier.ReadBoundedFile(kv.Value);
        }

        return new ContainerPatchResult
        {
            ContainerBytes = containerBytes,
            UpdatedSidecarFiles = sidecars,
            AppliedCommandCount = AppliedCommandCount,
            ValidationResults = ValidationResults,
            AppliedBundleCompression = AppliedBundleCompression,
            ReEncryptedProfileId = ReEncryptedProfileId
        };
    }

    public void Dispose()
    {
        DisposeCore();
        GC.SuppressFinalize(this);
    }

    private void DisposeCore()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        for (int i = 0; i < _ownedTempFiles.Count; i++)
        {
            try
            {
                if (File.Exists(_ownedTempFiles[i]))
                {
                    File.Delete(_ownedTempFiles[i]);
                }
            }
            catch
            {
            }
        }

        if (_ownedTempDirectory != null)
        {
            try
            {
                if (_ownedTempDirectory.Exists)
                {
                    _ownedTempDirectory.Delete(recursive: true);
                }
            }
            catch
            {
            }
        }
    }
}

public sealed class ContainerPatchResult
{
    private static readonly IReadOnlyDictionary<string, byte[]> EmptySidecars =
        new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);

    private byte[]? _containerBytes;
    private readonly Func<byte[]>? _containerBytesLoader;
    private IReadOnlyDictionary<string, byte[]>? _updatedSidecarFiles;
    private readonly Func<IReadOnlyDictionary<string, byte[]>>? _sidecarFilesLoader;

    public ContainerPatchResult()
    {
    }

    private ContainerPatchResult(
        Func<byte[]> containerBytesLoader,
        Func<IReadOnlyDictionary<string, byte[]>> sidecarFilesLoader)
    {
        _containerBytesLoader = containerBytesLoader;
        _sidecarFilesLoader = sidecarFilesLoader;
    }

    public byte[] ContainerBytes
    {
        get => _containerBytes ??= _containerBytesLoader?.Invoke() ?? Array.Empty<byte>();
        init => _containerBytes = value ?? Array.Empty<byte>();
    }

    public IReadOnlyDictionary<string, byte[]> UpdatedSidecarFiles
    {
        get => _updatedSidecarFiles ??= _sidecarFilesLoader?.Invoke() ?? EmptySidecars;
        init => _updatedSidecarFiles = value ?? EmptySidecars;
    }

    public int AppliedCommandCount { get; init; }
    public IReadOnlyList<AssetEditValidationResult> ValidationResults { get; init; } = Array.Empty<AssetEditValidationResult>();
    public UnityFsCompressionMode? AppliedBundleCompression { get; init; }
    public string? ReEncryptedProfileId { get; init; }

    internal static ContainerPatchResult FromWrittenOutput(
        string writtenContainerPath,
        IReadOnlyDictionary<string, string> writtenSidecarPaths,
        int appliedCommandCount,
        IReadOnlyList<AssetEditValidationResult> validationResults,
        UnityFsCompressionMode? appliedBundleCompression,
        string? reEncryptedProfileId,
        bool isSplitArchive = false)
    {
        var sidecarSnapshot = new Dictionary<string, string>(writtenSidecarPaths, StringComparer.OrdinalIgnoreCase);
        return new ContainerPatchResult(
            containerBytesLoader: () =>
            {
                if (isSplitArchive)
                {
                    using var split = UnitySplitArchive.Open(writtenContainerPath);
                    return EditRoundTripVerifier.ReadBoundedFile(split.LogicalPath);
                }
                return EditRoundTripVerifier.ReadBoundedFile(writtenContainerPath);
            },
            sidecarFilesLoader: () =>
            {
                if (sidecarSnapshot.Count == 0)
                {
                    return EmptySidecars;
                }
                var loaded = new Dictionary<string, byte[]>(sidecarSnapshot.Count, StringComparer.OrdinalIgnoreCase);
                foreach (var kv in sidecarSnapshot)
                {
                    loaded[kv.Key] = EditRoundTripVerifier.ReadBoundedFile(kv.Value);
                }
                return loaded;
            })
        {
            AppliedCommandCount = appliedCommandCount,
            ValidationResults = validationResults,
            AppliedBundleCompression = appliedBundleCompression,
            ReEncryptedProfileId = reEncryptedProfileId
        };
    }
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

    private static readonly IReadOnlyDictionary<string, string> EmptyStagedSidecars =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

    public static StagedContainerPatch BuildNoOpRepackedContainerToFile(
        string sourceFilePath,
        UnityFsCompressionMode? bundleCompression = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(sourceFilePath))
        {
            throw new ArgumentException("Source file path is required.", nameof(sourceFilePath));
        }

        cancellationToken.ThrowIfCancellationRequested();
        string fullSourcePath = Path.GetFullPath(sourceFilePath);
        if (!File.Exists(fullSourcePath))
        {
            throw new FileNotFoundException($"Source file not found: '{fullSourcePath}'.", fullSourcePath);
        }

        if (UnitySplitArchive.IsFragment(fullSourcePath))
        {
            using var split = UnitySplitArchive.Open(fullSourcePath);
            return BuildNoOpRepackedContainerToFile(split.LogicalPath, bundleCompression, cancellationToken);
        }

        var probe = AssetEditCapabilityRegistry.ProbeContainerCapabilities(fullSourcePath);
        if (probe.StorageKind == ContainerStorageKind.StandaloneSerializedFile)
        {
            ValidateStandaloneSerializedFileReadable(fullSourcePath);
            var tempDir = Directory.CreateTempSubdirectory("as-staged-patch-");
            try
            {
                string stagedOutPath = Path.Combine(tempDir.FullName, Path.GetFileName(fullSourcePath));
                long copiedLength;
                string sha256;
                using (var src = new FileStream(fullSourcePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite,
                    UnityFsBundleRepacker.DefaultChunkSize, FileOptions.SequentialScan))
                using (var dst = new FileStream(stagedOutPath, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                    UnityFsBundleRepacker.DefaultChunkSize, FileOptions.SequentialScan))
                using (var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
                {
                    copiedLength = StreamCopyHelper.CopyPooled(src, dst, hasher, cancellationToken);
                    dst.Flush(flushToDisk: true);
                    sha256 = Convert.ToHexStringLower(hasher.GetHashAndReset());
                }

                return new StagedContainerPatch(
                    stagedOutPath,
                    copiedLength,
                    sha256,
                    EmptyStagedSidecars,
                    appliedCommandCount: 0,
                    validationResults: Array.Empty<AssetEditValidationResult>(),
                    appliedBundleCompression: null,
                    reEncryptedProfileId: null,
                    ownedTempDirectory: tempDir);
            }
            catch
            {
                TryDeleteDirectoryQuietly(tempDir);
                throw;
            }
        }

        bool isEditableBundle = probe.StorageKind is ContainerStorageKind.UnityFsBundle
            or ContainerStorageKind.EncryptedUnityFsReversible
            or ContainerStorageKind.LegacyUnityWebOrRaw;
        if (isEditableBundle && probe.CanRepack)
        {
            UnityFsCompressionMode compression = bundleCompression ?? ChooseDefaultRepackCompression(probe.CompressionKind);
            var tempDir = Directory.CreateTempSubdirectory("as-staged-patch-");
            try
            {
                string stagedOutPath = Path.Combine(tempDir.FullName, Path.GetFileName(fullSourcePath));
                UnityFsRepackResult repack = UnityFsEditEntries.RepackStreaming(
                    fullSourcePath,
                    stagedOutPath,
                    static bundle =>
                    {
                        if (bundle.DirectoryNodes.Count == 0)
                        {
                            throw new InvalidDataException("Bundle contains zero directory entries.");
                        }

                        var first = bundle.DirectoryNodes[0];
                        return new[]
                        {
                            UnityFsStreamEntryMutation.FromStreamFactory(
                                first.path,
                                first.size,
                                () => UnityFsEditEntries.OpenEntryStream(bundle, first))
                        };
                    },
                    compression,
                    overwriteOutput: true,
                    cancellationToken: cancellationToken);

                long fileLength = new FileInfo(stagedOutPath).Length;
                string sha256 = ComputeFileSha256(stagedOutPath, cancellationToken);
                return new StagedContainerPatch(
                    stagedOutPath,
                    fileLength,
                    sha256,
                    EmptyStagedSidecars,
                    appliedCommandCount: 0,
                    validationResults: Array.Empty<AssetEditValidationResult>(),
                    appliedBundleCompression: repack.CompressionMode,
                    reEncryptedProfileId: repack.ReEncryptedProfileId,
                    ownedTempDirectory: tempDir);
            }
            catch
            {
                TryDeleteDirectoryQuietly(tempDir);
                throw;
            }
        }

        throw new NotSupportedException(
            $"Cannot no-op repack container '{fullSourcePath}' ({probe.StorageKind}, {probe.CompressionKind}): {probe.DiagnosticReason}");
    }

    public static byte[] BuildNoOpRepackedContainerBytes(
        string sourceFilePath,
        UnityFsCompressionMode? bundleCompression = null)
    {
        using var staged = BuildNoOpRepackedContainerToFile(sourceFilePath, bundleCompression);
        return ReadBoundedFile(staged.ContainerFilePath);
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

    public static StagedContainerPatch BuildPatchedContainerToFile(
        string sourceContainerPath,
        IReadOnlyList<AssetEditCommand> commands,
        UnityFsCompressionMode? bundleCompression = null,
        AssetEditCapabilityRegistry? registry = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(sourceContainerPath))
        {
            throw new ArgumentException("Source container path is required.", nameof(sourceContainerPath));
        }
        ArgumentNullException.ThrowIfNull(commands);
        cancellationToken.ThrowIfCancellationRequested();

        string fullSourcePath = Path.GetFullPath(sourceContainerPath);
        if (!File.Exists(fullSourcePath))
        {
            throw new FileNotFoundException($"Source container not found: '{fullSourcePath}'.", fullSourcePath);
        }

        var effectiveRegistry = registry ?? AssetEditCapabilityRegistry.Default;
        if (UnitySplitArchive.IsFragment(fullSourcePath))
        {
            using var split = UnitySplitArchive.Open(fullSourcePath);
            return split.BuildStaged(commands, bundleCompression, effectiveRegistry, cancellationToken);
        }

        var probe = AssetEditCapabilityRegistry.ProbeContainerCapabilities(fullSourcePath);
        bool isEditableBundle = probe.StorageKind is ContainerStorageKind.UnityFsBundle
            or ContainerStorageKind.EncryptedUnityFsReversible
            or ContainerStorageKind.LegacyUnityWebOrRaw;
        if (commands.Count == 0)
        {
            UnityFsCompressionMode? chosenComp = isEditableBundle && probe.CanRepack
                ? (bundleCompression ?? ChooseDefaultRepackCompression(probe.CompressionKind))
                : null;
            return BuildNoOpRepackedContainerToFile(fullSourcePath, chosenComp, cancellationToken);
        }

        if (!probe.CanRepack || (!isEditableBundle && probe.StorageKind != ContainerStorageKind.StandaloneSerializedFile))
        {
            throw new NotSupportedException(
                $"Refusing edit on ReadOnly container '{fullSourcePath}' ({probe.StorageKind}, {probe.CompressionKind}): {probe.DiagnosticReason}");
        }

        if (probe.StorageKind == ContainerStorageKind.StandaloneSerializedFile)
        {
            return BuildStandalonePatchedContainerToFile(
                fullSourcePath,
                commands,
                sidecarSourceDirectory: Path.GetDirectoryName(fullSourcePath) ?? string.Empty,
                registry: effectiveRegistry,
                compressionKind: probe.CompressionKind,
                storageKind: probe.StorageKind,
                cancellationToken: cancellationToken);
        }

        UnityFsCompressionMode targetCompression = bundleCompression ?? ChooseDefaultRepackCompression(probe.CompressionKind);
        var allValidations = new List<AssetEditValidationResult>(commands.Count);
        var tempDir = Directory.CreateTempSubdirectory("as-staged-patch-");
        string workDir = Path.Combine(tempDir.FullName, ".work");

        try
        {
            Directory.CreateDirectory(workDir);
            string stagedOutPath = Path.Combine(tempDir.FullName, Path.GetFileName(fullSourcePath));

            UnityFsRepackResult repack = UnityFsEditEntries.RepackStreaming(
                fullSourcePath,
                stagedOutPath,
                bundle =>
                {
                    allValidations.Clear();

                    var nodesByPath = new Dictionary<string, BundleFile.Node>(bundle.DirectoryNodes.Count, StringComparer.Ordinal);
                    var serializedNodes = new List<BundleFile.Node>();
                    var sidecarPathByFileName = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

                    foreach (var node in bundle.DirectoryNodes)
                    {
                        nodesByPath[node.path] = node;
                        if (UnityFsEditEntries.IsSerializedNode(bundle, node))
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
                            if (!UnityFsEditEntries.IsSerializedNode(bundle, exact))
                            {
                                throw new InvalidDataException($"Bundle entry '{trimmed}' is not marked as serialized.");
                            }
                            return exact.path;
                        }

                        var byFileName = serializedNodes.FirstOrDefault(n =>
                            string.Equals(Path.GetFileName(n.path), trimmed, StringComparison.OrdinalIgnoreCase));
                        if (byFileName != null)
                        {
                            return byFileName.path;
                        }

                        throw new InvalidDataException($"No serialized bundle entry named '{trimmed}' was found.");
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

                    int tempStep = 0;
                    var workingEntryFiles = new Dictionary<string, string>(entryOrder.Count, StringComparer.Ordinal);
                    var allBlocking = new List<string>();

                    // Extract targeted entries to temp files and validate all entries up-front before mutating anything
                    foreach (string entryPath in entryOrder)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        var node = nodesByPath[entryPath];
                        string entryTempPath = AllocateWorkFile(workDir, ref tempStep, "cab");
                        UnityFsEditEntries.ExtractEntryToFile(bundle, node, entryTempPath, overwrite: false, cancellationToken);
                        workingEntryFiles[entryPath] = entryTempPath;

                        var entryValidations = ValidateCommandsAgainstSerializedFile(
                            entryTempPath,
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
                    var workingSidecarFiles = new Dictionary<string, string>(StringComparer.Ordinal);
                    var modifiedSidecarPaths = new HashSet<string>(StringComparer.Ordinal);
                    var addedSidecarOrder = new List<string>();
                    var addedSidecarSet = new HashSet<string>(StringComparer.Ordinal);

                    string? ResolveBundleSidecarFile(string name)
                    {
                        string fileOnly = Path.GetFileName(name);
                        if (sidecarPathByFileName.TryGetValue(name, out string? exactPath)
                            && workingSidecarFiles.TryGetValue(exactPath, out string? stagedExact))
                        {
                            return stagedExact;
                        }
                        if (sidecarPathByFileName.TryGetValue(fileOnly, out string? mappedPath)
                            && workingSidecarFiles.TryGetValue(mappedPath, out string? stagedMapped))
                        {
                            return stagedMapped;
                        }

                        var existingNode = UnityFsEditEntries.FindResource(bundle, name);
                        if (existingNode == null)
                        {
                            return null;
                        }

                        string extractedPath = AllocateWorkFile(workDir, ref tempStep, "res");
                        UnityFsEditEntries.ExtractEntryToFile(bundle, existingNode, extractedPath, overwrite: false, cancellationToken);
                        workingSidecarFiles[existingNode.path] = extractedPath;
                        sidecarPathByFileName[existingNode.path] = existingNode.path;
                        sidecarPathByFileName[Path.GetFileName(existingNode.path)] = existingNode.path;
                        return extractedPath;
                    }

                    string AllocateBundleSidecarFile(string _) => AllocateWorkFile(workDir, ref tempStep, "res");

                    void StoreBundleSidecarFile(string name, string stagedFilePath)
                    {
                        string fileOnly = Path.GetFileName(name);
                        string targetPath;
                        if (sidecarPathByFileName.TryGetValue(name, out string? exact))
                        {
                            targetPath = exact;
                        }
                        else if (sidecarPathByFileName.TryGetValue(fileOnly, out string? mapped))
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

                        if (workingSidecarFiles.TryGetValue(targetPath, out string? previous)
                            && !string.Equals(previous, stagedFilePath, SafePathValidator.PathComparison))
                        {
                            TryDeleteFileQuietly(previous);
                        }

                        workingSidecarFiles[targetPath] = stagedFilePath;
                        sidecarPathByFileName[name] = targetPath;
                        sidecarPathByFileName[fileOnly] = targetPath;
                        modifiedSidecarPaths.Add(targetPath);
                    }

                    var sidecarQueue = new BatchSidecarQueue(StringComparer.OrdinalIgnoreCase);
                    string ResolveBundleSidecarKey(string name)
                    {
                        string fileOnly = Path.GetFileName(name);
                        if (sidecarPathByFileName.TryGetValue(name, out string? exact)) return exact;
                        if (sidecarPathByFileName.TryGetValue(fileOnly, out string? mapped)) return mapped;
                        return fileOnly;
                    }

                    var entryReaders = new Dictionary<string, SingleObjectCabReader>(entryOrder.Count, StringComparer.Ordinal);
                    var pendingByEntry = new Dictionary<string, Dictionary<long, StagedObjectEntry>>(entryOrder.Count, StringComparer.Ordinal);
                    var textChecksByEntry = new Dictionary<string, List<(long PathId, int ExpectedScriptLength, long ExpectedTrailingLength)>>(entryOrder.Count, StringComparer.Ordinal);
                    var transformChecksByEntry = new Dictionary<string, List<(long PathId, TransformEditSpec Spec)>>(entryOrder.Count, StringComparer.Ordinal);
                    var typeBlobCacheByEntry = new Dictionary<string, Dictionary<SerializedType, byte[]>>(entryOrder.Count, StringComparer.Ordinal);

                    void FlushVerifierEntries()
                    {
                        foreach (var r in entryReaders.Values)
                        {
                            r.Dispose();
                        }
                        entryReaders.Clear();

                        sidecarQueue.FlushAll(
                            resolveSidecarFile: ResolveBundleSidecarFile,
                            allocateSidecarFile: AllocateBundleSidecarFile,
                            storeSidecarFile: (k, p) =>
                            {
                                if (!string.IsNullOrEmpty(p))
                                {
                                    StoreBundleSidecarFile(k, p);
                                }
                            },
                            normalizeKey: ResolveBundleSidecarKey);

                        foreach (var entryPath in entryOrder)
                        {
                            if (!pendingByEntry.TryGetValue(entryPath, out var pendingObjects) || pendingObjects.Count == 0)
                            {
                                continue;
                            }

                            string currentFile = workingEntryFiles[entryPath];
                            string nextFile = AllocateWorkFile(workDir, ref tempStep, "cab");
                            var patchItems = new List<SerializedFileMultiObjectPatchItem>(pendingObjects.Count);
                            foreach (var kv in pendingObjects)
                            {
                                patchItems.Add(new SerializedFileMultiObjectPatchItem(
                                    kv.Key,
                                    kv.Value.ExpectedClassId,
                                    kv.Value.OpenStream));
                            }

                            var textChecksSnapshot = textChecksByEntry.TryGetValue(entryPath, out var tc) && tc.Count > 0 ? tc.ToArray() : null;
                            var transformChecksSnapshot = transformChecksByEntry.TryGetValue(entryPath, out var trc) && trc.Count > 0 ? trc.ToArray() : null;
                            bool allowBigEndian = SupportsBigEndianForSerializedFile(currentFile);

                            SerializedFileObjectPatcher.PatchMultipleObjectsFile(
                                currentFile,
                                nextFile,
                                patchItems,
                                verifyEditedObjects: verifyCtx =>
                                {
                                    if (textChecksSnapshot != null)
                                    {
                                        SingleObjectBatchPlanner.VerifyTextAssets(verifyCtx, textChecksSnapshot);
                                    }
                                    if (transformChecksSnapshot != null)
                                    {
                                        SingleObjectBatchPlanner.VerifyTransforms(verifyCtx, transformChecksSnapshot);
                                    }
                                },
                                overwriteOutput: true,
                                cancellationToken: cancellationToken,
                                allowBigEndian: allowBigEndian);

                            TryDeleteFileQuietly(currentFile);
                            workingEntryFiles[entryPath] = nextFile;
                            foreach (var entry in pendingObjects.Values)
                            {
                                entry.CleanupTemp();
                            }
                            pendingObjects.Clear();
                            textChecksByEntry.Remove(entryPath);
                            transformChecksByEntry.Remove(entryPath);
                            typeBlobCacheByEntry.Remove(entryPath);
                        }
                    }

                    try
                    {
                        foreach (string entryPath in entryOrder)
                        {
                            var cmds = commandsByEntry[entryPath];
                            for (int cIdx = 0; cIdx < cmds.Count; cIdx++)
                            {
                                cancellationToken.ThrowIfCancellationRequested();
                                var cmd = cmds[cIdx];

                                if (!entryReaders.TryGetValue(entryPath, out var cabReader))
                                {
                                    cabReader = SingleObjectCabReader.Open(workingEntryFiles[entryPath]);
                                    entryReaders[entryPath] = cabReader;
                                }
                                if (!pendingByEntry.TryGetValue(entryPath, out var pendingObjects))
                                {
                                    pendingObjects = new Dictionary<long, StagedObjectEntry>();
                                    pendingByEntry[entryPath] = pendingObjects;
                                }
                                if (!textChecksByEntry.TryGetValue(entryPath, out var textChecks))
                                {
                                    textChecks = new List<(long, int, long)>();
                                    textChecksByEntry[entryPath] = textChecks;
                                }
                                if (!transformChecksByEntry.TryGetValue(entryPath, out var transformChecks))
                                {
                                    transformChecks = new List<(long, TransformEditSpec)>();
                                    transformChecksByEntry[entryPath] = transformChecks;
                                }
                                if (!typeBlobCacheByEntry.TryGetValue(entryPath, out var typeBlobCache))
                                {
                                    typeBlobCache = new Dictionary<SerializedType, byte[]>();
                                    typeBlobCacheByEntry[entryPath] = typeBlobCache;
                                }

                                bool staged = TryStageVerifierCommand(
                                    cabReader,
                                    cmd,
                                    bundleEntryName: entryPath,
                                    entryKey: entryPath,
                                    defaultResSFileName: entryPath + ".resS",
                                    defaultResourceFileName: entryPath + ".resource",
                                    workDir,
                                    ref tempStep,
                                    pendingObjects,
                                    textChecks,
                                    transformChecks,
                                    sidecarQueue,
                                    typeBlobCache,
                                    cancellationToken);

                                if (!staged)
                                {
                                    FlushVerifierEntries();
                                    string currentFile = workingEntryFiles[entryPath];
                                    string nextFile = AllocateWorkFile(workDir, ref tempStep, "cab");
                                    ApplySingleCommandToSerializedFile(
                                        currentFile,
                                        nextFile,
                                        cmd,
                                        bundleEntryName: entryPath,
                                        resolveSidecarFile: ResolveBundleSidecarFile,
                                        allocateSidecarFile: AllocateBundleSidecarFile,
                                        storeSidecarFile: StoreBundleSidecarFile,
                                        defaultResSFileName: entryPath + ".resS",
                                        defaultResourceFileName: entryPath + ".resource",
                                        cancellationToken: cancellationToken);
                                    TryDeleteFileQuietly(currentFile);
                                    workingEntryFiles[entryPath] = nextFile;
                                }
                            }
                        }

                        FlushVerifierEntries();
                    }
                    finally
                    {
                        foreach (var r in entryReaders.Values)
                        {
                            r.Dispose();
                        }
                        foreach (var dict in pendingByEntry.Values)
                        {
                            foreach (var entry in dict.Values)
                            {
                                entry.CleanupTemp();
                            }
                        }
                    }

                    var mutations = new List<UnityFsStreamEntryMutation>(workingEntryFiles.Count + modifiedSidecarPaths.Count);
                    foreach (var node in bundle.DirectoryNodes)
                    {
                        if (workingEntryFiles.TryGetValue(node.path, out string? editedSerializedPath))
                        {
                            mutations.Add(UnityFsStreamEntryMutation.FromFile(node.path, editedSerializedPath));
                        }
                        else if (modifiedSidecarPaths.Contains(node.path))
                        {
                            mutations.Add(UnityFsStreamEntryMutation.FromFile(node.path, workingSidecarFiles[node.path]));
                        }
                    }

                    foreach (string addedPath in addedSidecarOrder)
                    {
                        if (modifiedSidecarPaths.Contains(addedPath))
                        {
                            mutations.Add(UnityFsStreamEntryMutation.FromFile(addedPath, workingSidecarFiles[addedPath], flagsIfAdded: 0u));
                        }
                    }

                    return mutations;
                },
                targetCompression,
                overwriteOutput: true,
                cancellationToken: cancellationToken);

            TryDeleteDirectoryQuietly(workDir);

            long containerLength = new FileInfo(stagedOutPath).Length;
            string containerSha = ComputeFileSha256(stagedOutPath, cancellationToken);
            return new StagedContainerPatch(
                stagedOutPath,
                containerLength,
                containerSha,
                EmptyStagedSidecars,
                appliedCommandCount: commands.Count,
                validationResults: allValidations,
                appliedBundleCompression: targetCompression,
                reEncryptedProfileId: repack.ReEncryptedProfileId,
                ownedTempDirectory: tempDir);
        }
        catch
        {
            TryDeleteDirectoryQuietly(tempDir);
            throw;
        }
    }

    internal static StagedContainerPatch BuildStandalonePatchedContainerToFile(
        string sourceSerializedPath,
        IReadOnlyList<AssetEditCommand> commands,
        string sidecarSourceDirectory,
        AssetEditCapabilityRegistry? registry = null,
        ContainerCompressionKind compressionKind = ContainerCompressionKind.None,
        ContainerStorageKind storageKind = ContainerStorageKind.StandaloneSerializedFile,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(commands);
        cancellationToken.ThrowIfCancellationRequested();

        string fullSourcePath = Path.GetFullPath(sourceSerializedPath);
        string sourceFileName = Path.GetFileName(fullSourcePath);
        var effectiveRegistry = registry ?? AssetEditCapabilityRegistry.Default;

        if (commands.Count == 0)
        {
            return BuildNoOpRepackedContainerToFile(fullSourcePath, bundleCompression: null, cancellationToken);
        }

        var validationResults = ValidateCommandsAgainstSerializedFile(
            fullSourcePath,
            sourceFileName,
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

        var tempDir = Directory.CreateTempSubdirectory("as-staged-patch-");
        string workDir = Path.Combine(tempDir.FullName, ".work");
        try
        {
            Directory.CreateDirectory(workDir);
            int tempStep = 0;

            var workingSidecarFiles = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var modifiedSidecarOrder = new List<string>();
            var modifiedSidecarSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            string? ResolveStandaloneSidecarFile(string name)
            {
                string fileOnly = Path.GetFileName(name);
                if (workingSidecarFiles.TryGetValue(fileOnly, out string? staged))
                {
                    return staged;
                }
                if (!string.IsNullOrEmpty(sidecarSourceDirectory))
                {
                    string candidate = Path.Combine(sidecarSourceDirectory, fileOnly);
                    if (File.Exists(candidate))
                    {
                        return candidate;
                    }
                }
                return null;
            }

            string AllocateStandaloneSidecarFile(string _) => AllocateWorkFile(workDir, ref tempStep, "res");

            void StoreStandaloneSidecarFile(string name, string stagedFilePath)
            {
                string fileOnly = Path.GetFileName(name);
                if (workingSidecarFiles.TryGetValue(fileOnly, out string? previous)
                    && !string.Equals(previous, stagedFilePath, SafePathValidator.PathComparison))
                {
                    TryDeleteFileQuietly(previous);
                }

                workingSidecarFiles[fileOnly] = stagedFilePath;
                if (modifiedSidecarSet.Add(fileOnly))
                {
                    modifiedSidecarOrder.Add(fileOnly);
                }
            }

            string currentFile = fullSourcePath;
            bool ownsCurrentFile = false;
            string effectiveResS = sourceFileName + ".resS";
            string effectiveResource = DeriveDefaultResourceName(sourceFileName);
            string? bundleEntryName = storageKind == ContainerStorageKind.StandaloneSerializedFile ? null : sourceFileName;

            var sidecarQueue = new BatchSidecarQueue(StringComparer.OrdinalIgnoreCase);
            var pendingObjects = new Dictionary<long, StagedObjectEntry>();
            var pendingTextChecks = new List<(long PathId, int ExpectedScriptLength, long ExpectedTrailingLength)>();
            var pendingTransformChecks = new List<(long PathId, TransformEditSpec Spec)>();
            var typeBlobCache = new Dictionary<SerializedType, byte[]>();
            SingleObjectCabReader? activeReader = null;

            void FlushStandalone()
            {
                if (pendingObjects.Count == 0 && !sidecarQueue.HasPending)
                {
                    return;
                }

                activeReader?.Dispose();
                activeReader = null;

                sidecarQueue.FlushAll(
                    resolveSidecarFile: ResolveStandaloneSidecarFile,
                    allocateSidecarFile: AllocateStandaloneSidecarFile,
                    storeSidecarFile: (k, p) =>
                    {
                        if (!string.IsNullOrEmpty(p))
                        {
                            StoreStandaloneSidecarFile(k, p);
                        }
                    },
                    normalizeKey: static k => Path.GetFileName(k));

                if (pendingObjects.Count > 0)
                {
                    string nextFile = AllocateWorkFile(workDir, ref tempStep, "cab");
                    var patchItems = new List<SerializedFileMultiObjectPatchItem>(pendingObjects.Count);
                    foreach (var kv in pendingObjects)
                    {
                        patchItems.Add(new SerializedFileMultiObjectPatchItem(
                            kv.Key,
                            kv.Value.ExpectedClassId,
                            kv.Value.OpenStream));
                    }

                    var textChecksSnapshot = pendingTextChecks.Count > 0 ? pendingTextChecks.ToArray() : null;
                    var transformChecksSnapshot = pendingTransformChecks.Count > 0 ? pendingTransformChecks.ToArray() : null;
                    bool allowBigEndian = SupportsBigEndianForSerializedFile(currentFile);

                    SerializedFileObjectPatcher.PatchMultipleObjectsFile(
                        currentFile,
                        nextFile,
                        patchItems,
                        verifyEditedObjects: verifyCtx =>
                        {
                            if (textChecksSnapshot != null)
                            {
                                SingleObjectBatchPlanner.VerifyTextAssets(verifyCtx, textChecksSnapshot);
                            }
                            if (transformChecksSnapshot != null)
                            {
                                SingleObjectBatchPlanner.VerifyTransforms(verifyCtx, transformChecksSnapshot);
                            }
                        },
                        overwriteOutput: true,
                        cancellationToken: cancellationToken,
                        allowBigEndian: allowBigEndian);

                    if (ownsCurrentFile)
                    {
                        TryDeleteFileQuietly(currentFile);
                    }
                    currentFile = nextFile;
                    ownsCurrentFile = true;

                    foreach (var entry in pendingObjects.Values)
                    {
                        entry.CleanupTemp();
                    }
                    pendingObjects.Clear();
                    pendingTextChecks.Clear();
                    pendingTransformChecks.Clear();
                    typeBlobCache.Clear();
                }
            }

            try
            {
                for (int i = 0; i < commands.Count; i++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    activeReader ??= SingleObjectCabReader.Open(currentFile);

                    bool staged = TryStageVerifierCommand(
                        activeReader,
                        commands[i],
                        bundleEntryName: bundleEntryName,
                        entryKey: string.Empty,
                        defaultResSFileName: effectiveResS,
                        defaultResourceFileName: effectiveResource,
                        workDir,
                        ref tempStep,
                        pendingObjects,
                        pendingTextChecks,
                        pendingTransformChecks,
                        sidecarQueue,
                        typeBlobCache,
                        cancellationToken);

                    if (!staged)
                    {
                        FlushStandalone();
                        string nextFile = AllocateWorkFile(workDir, ref tempStep, "cab");
                        ApplySingleCommandToSerializedFile(
                            currentFile,
                            nextFile,
                            commands[i],
                            bundleEntryName: bundleEntryName,
                            resolveSidecarFile: ResolveStandaloneSidecarFile,
                            allocateSidecarFile: AllocateStandaloneSidecarFile,
                            storeSidecarFile: StoreStandaloneSidecarFile,
                            defaultResSFileName: effectiveResS,
                            defaultResourceFileName: effectiveResource,
                            cancellationToken: cancellationToken);

                        if (ownsCurrentFile)
                        {
                            TryDeleteFileQuietly(currentFile);
                        }
                        currentFile = nextFile;
                        ownsCurrentFile = true;
                    }
                }

                FlushStandalone();
            }
            finally
            {
                activeReader?.Dispose();
                foreach (var entry in pendingObjects.Values)
                {
                    entry.CleanupTemp();
                }
            }

            string stagedMainPath = Path.Combine(tempDir.FullName, sourceFileName);
            File.Move(currentFile, stagedMainPath, overwrite: false);

            var stagedSidecars = new Dictionary<string, string>(modifiedSidecarOrder.Count, StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < modifiedSidecarOrder.Count; i++)
            {
                string fileOnly = modifiedSidecarOrder[i];
                string stagedSidecarPath = Path.Combine(tempDir.FullName, fileOnly);
                File.Move(workingSidecarFiles[fileOnly], stagedSidecarPath, overwrite: false);
                string originalKey = !string.IsNullOrEmpty(sidecarSourceDirectory)
                    ? Path.Combine(sidecarSourceDirectory, fileOnly)
                    : fileOnly;
                stagedSidecars[originalKey] = stagedSidecarPath;
            }

            TryDeleteDirectoryQuietly(workDir);

            long containerLength = new FileInfo(stagedMainPath).Length;
            string containerSha = ComputeFileSha256(stagedMainPath, cancellationToken);
            return new StagedContainerPatch(
                stagedMainPath,
                containerLength,
                containerSha,
                stagedSidecars,
                appliedCommandCount: commands.Count,
                validationResults: validationResults,
                appliedBundleCompression: null,
                reEncryptedProfileId: null,
                ownedTempDirectory: tempDir);
        }
        catch
        {
            TryDeleteDirectoryQuietly(tempDir);
            throw;
        }
    }

    public static ContainerPatchResult BuildPatchedContainerBytes(
        string sourceContainerPath,
        IReadOnlyList<AssetEditCommand> commands,
        UnityFsCompressionMode? bundleCompression = null,
        AssetEditCapabilityRegistry? registry = null)
    {
        using var staged = BuildPatchedContainerToFile(sourceContainerPath, commands, bundleCompression, registry);
        return staged.ToInMemoryResult();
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
            using var stagedSplit = split.BuildStaged(commands, bundleCompression, registry);
            var writtenSplitSidecars = split.WriteCopyFromStagedPatch(stagedSplit, commands, fullOutputPath);
            return ContainerPatchResult.FromWrittenOutput(
                fullOutputPath,
                writtenSplitSidecars,
                stagedSplit.AppliedCommandCount,
                stagedSplit.ValidationResults,
                stagedSplit.AppliedBundleCompression,
                stagedSplit.ReEncryptedProfileId,
                isSplitArchive: true);
        }
        if (UnitySplitArchive.IsFragment(fullOutputPath))
            throw new InvalidDataException("A single container cannot be written as one fragment of a split archive.");

        using var staged = BuildPatchedContainerToFile(sourceContainerPath, commands, bundleCompression, registry);

        string outputDir = Path.GetDirectoryName(fullOutputPath)
            ?? throw new ArgumentException($"Invalid output path: '{fullOutputPath}'.", nameof(outputContainerPath));
        Directory.CreateDirectory(outputDir);

        var sidecarDestinations = new Dictionary<string, string>(staged.StagedSidecarFiles.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var kv in staged.StagedSidecarFiles)
        {
            string fileOnly = Path.GetFileName(kv.Key);
            string sidecarPath = Path.Combine(outputDir, fileOnly);
            if (File.Exists(sidecarPath))
            {
                throw new IOException($"Sidecar output already exists: '{sidecarPath}'.");
            }
            sidecarDestinations[fileOnly] = sidecarPath;
        }

        var writtenSidecars = new List<string>(sidecarDestinations.Count);
        bool wroteMainOutput = false;
        try
        {
            foreach (var kv in staged.StagedSidecarFiles)
            {
                string fileOnly = Path.GetFileName(kv.Key);
                string sidecarPath = sidecarDestinations[fileOnly];
                CopyFileAtomicNew(kv.Value, sidecarPath);
                writtenSidecars.Add(sidecarPath);
            }

            CopyFileAtomicNew(staged.ContainerFilePath, fullOutputPath);
            wroteMainOutput = true;

            return ContainerPatchResult.FromWrittenOutput(
                fullOutputPath,
                sidecarDestinations,
                staged.AppliedCommandCount,
                staged.ValidationResults,
                staged.AppliedBundleCompression,
                staged.ReEncryptedProfileId);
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

            if (origSf.header.m_Version != writtenSf.header.m_Version || origSf.header.m_Endianess != writtenSf.header.m_Endianess
                || origSf.header.m_DataOffset != writtenSf.header.m_DataOffset || origSf.header.m_MetadataSize != writtenSf.header.m_MetadataSize
                || origSf.OriginalMetadataLength != writtenSf.OriginalMetadataLength || origSf.OriginalBigIdEnabled != writtenSf.OriginalBigIdEnabled
                || origSf.unityVersion != writtenSf.unityVersion || origSf.SharedTypeTreeDefinitionCount != writtenSf.SharedTypeTreeDefinitionCount)
                issues.Add(new RoundTripVerificationIssue("SERIALIZED_LAYOUT_CHANGED", sfName, null, "Serialized file identity or metadata layout changed."));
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

                if (origInfo.classID != writtenInfo.classID || origInfo.typeID != writtenInfo.typeID)
                    issues.Add(new RoundTripVerificationIssue("OBJECT_TYPE_CHANGED", sfName, pathId, "The object table type changed."));
                string origSha = ExternalResourceStreamPatcher.ComputeRangeSha256(origSf.reader.BaseStream, origInfo.byteStart, origInfo.byteSize);
                string writtenSha = ExternalResourceStreamPatcher.ComputeRangeSha256(writtenSf.reader.BaseStream, writtenInfo.byteStart, writtenInfo.byteSize);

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
                if (!StreamedDataMatches(origTex.image_data, writtenTex.image_data))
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
                if (!StreamedDataMatches(origClip.m_AudioData, writtenClip.m_AudioData))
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

    private static bool StreamedDataMatches(ResourceReader original, ResourceReader written)
    {
        using var before = original.OpenReadSession();
        using var after = written.OpenReadSession();
        if (before.Size != after.Size) return false;
        const int chunk = UnityFsBundleRepacker.DefaultChunkSize;
        byte[] buffer = ArrayPool<byte>.Shared.Rent(2 * chunk);
        try
        {
            for (long offset = 0; offset < before.Size; offset += chunk)
            {
                int count = (int)Math.Min(before.Size - offset, chunk);
                if (before.ReadSegment(offset, buffer, 0, count) != count
                    || after.ReadSegment(offset, buffer, chunk, count) != count
                    || !buffer.AsSpan(0, count).SequenceEqual(buffer.AsSpan(chunk, count))) return false;
            }
            return true;
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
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
        LazyLoading = false,
        InstanceLogger = new DummyLogger()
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
                using var origBundle = UnityFsBundleRepacker.OpenStreamingBundle(origReader, origReader.BaseStream.Length);
                using var writtenBundle = UnityFsBundleRepacker.OpenStreamingBundle(writtenReader, writtenReader.BaseStream.Length);

                if (!string.Equals(writtenBundle.m_Header.signature, origBundle.m_Header.signature, StringComparison.Ordinal))
                {
                    issues.Add(new RoundTripVerificationIssue(
                        "CONTAINER_UNEXPECTED_SIGNATURE",
                        null,
                        null,
                        $"Written bundle signature changed from '{origBundle.m_Header.signature}' to '{writtenBundle.m_Header.signature}'; container format must be preserved verbatim."));
                }

                long declaredWrittenSize = writtenBundle.GetDeclaredContainerByteLength();
                if (writtenReader.AppliedDecryptionProvider == null && declaredWrittenSize != writtenFs.Length)
                {
                    issues.Add(new RoundTripVerificationIssue(
                        "CONTAINER_HEADER_SIZE_MISMATCH",
                        null,
                        null,
                        $"Written {writtenBundle.m_Header.signature} v{writtenBundle.m_Header.version} declared size ({declaredWrittenSize}) does not match file length ({writtenFs.Length})."));
                }

                bool headerFlagsChanged = !origBundle.IsLegacyWebOrRawBundle
                    && (origBundle.m_Header.flags & ~ArchiveFlags.CompressionTypeMask) !=
                       (writtenBundle.m_Header.flags & ~ArchiveFlags.CompressionTypeMask);
                if (origBundle.m_Header.version != writtenBundle.m_Header.version ||
                    origBundle.IsLegacyWebOrRawBundle != writtenBundle.IsLegacyWebOrRawBundle ||
                    origBundle.m_Header.unityVersion != writtenBundle.m_Header.unityVersion ||
                    origBundle.m_Header.unityRevision != writtenBundle.m_Header.unityRevision ||
                    headerFlagsChanged)
                {
                    issues.Add(new RoundTripVerificationIssue(
                        "BUNDLE_HEADER_CHANGED",
                        null,
                        null,
                        $"Bundle header identity or format version changed ({origBundle.m_Header.signature} v{origBundle.m_Header.version} -> {writtenBundle.m_Header.signature} v{writtenBundle.m_Header.version})."));
                }

                var origNodes = origBundle.DirectoryNodes;
                var writtenNodes = writtenBundle.DirectoryNodes;

                bool allowResSMutation = !isNoOp && expectations.Any(static e =>
                    e.ExpectedClassId is ClassIDType.Texture2D or ClassIDType.Mesh or ClassIDType.AudioClip or ClassIDType.UnknownType);
                bool allowResourceMutation = !isNoOp && expectations.Any(static e =>
                    e.ExpectedClassId is ClassIDType.AudioClip or ClassIDType.UnknownType);
                int origSerializedNodeCount = origNodes.Count(n => UnityFsEditEntries.IsSerializedNode(origBundle, n));

                if (isNoOp)
                {
                    if (origNodes.Count != writtenNodes.Count)
                    {
                        issues.Add(new RoundTripVerificationIssue(
                            "BUNDLE_DIRECTORY_COUNT_MISMATCH",
                            null,
                            null,
                            $"Bundle directory node count changed during no-op round-trip: original={origNodes.Count}, written={writtenNodes.Count}."));
                    }
                }
                else if (writtenNodes.Count < origNodes.Count)
                {
                    issues.Add(new RoundTripVerificationIssue(
                        "BUNDLE_DIRECTORY_ENTRY_REMOVED",
                        null,
                        null,
                        $"Bundle directory node count shrank: original={origNodes.Count}, written={writtenNodes.Count}."));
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
                            $"Bundle directory entry[{i}] path/order changed: original='{origNode.path}', written='{writtenNode.path}'."));
                        continue;
                    }

                    if (origNode.flags != writtenNode.flags)
                    {
                        issues.Add(new RoundTripVerificationIssue(
                            "BUNDLE_DIRECTORY_FLAGS_MISMATCH",
                            origNode.path,
                            null,
                            $"Bundle directory entry '{origNode.path}' flags changed: original=0x{origNode.flags:X}, written=0x{writtenNode.flags:X}."));
                    }

                    bool isSerialized = UnityFsEditEntries.IsSerializedNode(origBundle, origNode);

                    if (isNoOp)
                    {
                        bool sameSize = origNode.size == writtenNode.size;
                        string origSha = ExternalResourceStreamPatcher.ComputeRangeSha256(origBundle.BlocksStream!, origNode.offset, origNode.size);
                        string writtenSha = ExternalResourceStreamPatcher.ComputeRangeSha256(writtenBundle.BlocksStream!, writtenNode.offset, writtenNode.size);
                        if (!sameSize || !string.Equals(origSha, writtenSha, StringComparison.Ordinal))
                        {
                            issues.Add(new RoundTripVerificationIssue(
                                "BUNDLE_ENTRY_BYTES_CHANGED",
                                origNode.path,
                                null,
                                $"Bundle entry '{origNode.path}' drifted during no-op round-trip (size {origNode.size}->{writtenNode.size}, sha256 {origSha}->{writtenSha})."));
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
                            string origSha = ExternalResourceStreamPatcher.ComputeRangeSha256(origBundle.BlocksStream!, origNode.offset, origNode.size);
                            string writtenSha = ExternalResourceStreamPatcher.ComputeRangeSha256(writtenBundle.BlocksStream!, writtenNode.offset, writtenNode.size);
                            if (origNode.size != writtenNode.size || !string.Equals(origSha, writtenSha, StringComparison.Ordinal))
                            {
                                issues.Add(new RoundTripVerificationIssue(
                                    "BUNDLE_NONSERIALIZED_ENTRY_CHANGED",
                                    origNode.path,
                                    null,
                                    $"Untouched non-serialized bundle entry '{origNode.path}' changed (size {origNode.size}->{writtenNode.size}, sha256 {origSha}->{writtenSha})."));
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
                                $"Mutated sidecar bundle entry '{origNode.path}' has invalid empty size {writtenNode.size}."));
                        }
                    }
                    else
                    {
                        // Untouched serialized entry inside a multi-entry bundle must remain bit-for-bit identical
                        if (!IsSerializedEntryTargeted(origNode.path, expectations, origSerializedNodeCount == 1))
                        {
                            string origSha = ExternalResourceStreamPatcher.ComputeRangeSha256(origBundle.BlocksStream!, origNode.offset, origNode.size);
                            string writtenSha = ExternalResourceStreamPatcher.ComputeRangeSha256(writtenBundle.BlocksStream!, writtenNode.offset, writtenNode.size);
                            if (origNode.size != writtenNode.size || !string.Equals(origSha, writtenSha, StringComparison.Ordinal))
                            {
                                issues.Add(new RoundTripVerificationIssue(
                                    "BUNDLE_UNTOUCHED_SERIALIZED_ENTRY_CHANGED",
                                    origNode.path,
                                    null,
                                    $"Untouched serialized bundle entry '{origNode.path}' changed (size {origNode.size}->{writtenNode.size}, sha256 {origSha}->{writtenSha})."));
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
                        bool isAddedSerialized = UnityFsEditEntries.IsSerializedNode(writtenBundle, added);
                        bool isAllowedAddedResS = !isAddedSerialized && added.path.EndsWith(".resS", StringComparison.OrdinalIgnoreCase) && allowResSMutation;
                        bool isAllowedAddedResource = !isAddedSerialized && added.path.EndsWith(".resource", StringComparison.OrdinalIgnoreCase) && allowResourceMutation;

                        if (!isAllowedAddedResS && !isAllowedAddedResource)
                        {
                            issues.Add(new RoundTripVerificationIssue(
                                "BUNDLE_UNEXPECTED_ADDED_ENTRY",
                                added.path,
                                null,
                                $"Unexpected bundle directory entry '{added.path}' (flags=0x{added.flags:X}, size={added.size}) was appended."));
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
        var profile = UnityFormatProfile.FromSerializedFile(sf);

        if (sf.header.m_FileSize != streamLen)
        {
            issues.Add(new RoundTripVerificationIssue(
                "SERIALIZED_FILE_SIZE_MISMATCH",
                sfName,
                null,
                $"SerializedFile '{sfName}' header m_FileSize ({sf.header.m_FileSize}) does not match stream length ({streamLen})."));
        }

        long dataRegionEnd;
        long previousEnd;

        if (profile.MetadataAtEnd)
        {
            dataRegionEnd = sf.OriginalMetadataStartOffset;
            if (dataRegionEnd < profile.HeaderSize
                || dataRegionEnd > streamLen
                || sf.OriginalMetadataLength <= 0
                || dataRegionEnd + sf.OriginalMetadataLength != streamLen)
            {
                issues.Add(new RoundTripVerificationIssue(
                    "SERIALIZED_METADATA_BOUNDS_INVALID",
                    sfName,
                    null,
                    $"Legacy format {(uint)sf.header.m_Version} SerializedFile '{sfName}' trailing metadata range [{dataRegionEnd}..{dataRegionEnd + sf.OriginalMetadataLength}) does not align with stream length ({streamLen})."));
                return;
            }

            if (sf.header.m_DataOffset < 0 || sf.header.m_DataOffset > dataRegionEnd)
            {
                issues.Add(new RoundTripVerificationIssue(
                    "SERIALIZED_DATA_OFFSET_INVALID",
                    sfName,
                    null,
                    $"SerializedFile '{sfName}' dataOffset ({sf.header.m_DataOffset}) is outside legacy data region [0..{dataRegionEnd}]."));
                return;
            }

            previousEnd = Math.Max(sf.header.m_DataOffset, profile.HeaderSize);
        }
        else
        {
            dataRegionEnd = streamLen;
            if (sf.header.m_DataOffset < profile.HeaderSize || sf.header.m_DataOffset > streamLen)
            {
                issues.Add(new RoundTripVerificationIssue(
                    "SERIALIZED_DATA_OFFSET_INVALID",
                    sfName,
                    null,
                    $"SerializedFile '{sfName}' dataOffset ({sf.header.m_DataOffset}) is out of stream bounds ({streamLen})."));
                return;
            }

            if (sf.header.m_MetadataSize == 0
                || (sf.header.m_Version >= SerializedFileFormatVersion.ExtractableTypeTree
                    && sf.OriginalMetadataStartOffset + sf.OriginalMetadataLength > sf.header.m_DataOffset))
            {
                issues.Add(new RoundTripVerificationIssue(
                    "SERIALIZED_METADATA_OVERLAPS_DATA",
                    sfName,
                    null,
                    $"SerializedFile '{sfName}' metadata region [{sf.OriginalMetadataStartOffset}..{sf.OriginalMetadataStartOffset + sf.OriginalMetadataLength}) is empty or overlaps dataOffset ({sf.header.m_DataOffset})."));
                return;
            }

            previousEnd = sf.header.m_DataOffset;
        }

        bool require8ByteAlign = profile.Uses64BitObjectOffsets;
        if (require8ByteAlign && sf.header.m_DataOffset % 8 != 0)
        {
            issues.Add(new RoundTripVerificationIssue(
                "SERIALIZED_DATA_OFFSET_MISALIGNED",
                sfName,
                null,
                $"SerializedFile '{sfName}' dataOffset ({sf.header.m_DataOffset}) is not 8-byte aligned."));
        }

        foreach (var info in sf.m_Objects.OrderBy(static o => o.byteStart))
        {
            if (info.byteSize == 0 || info.byteStart < previousEnd || info.byteStart > dataRegionEnd - info.byteSize)
            {
                issues.Add(new RoundTripVerificationIssue(
                    "OBJECT_BOUNDS_INVALID",
                    sfName,
                    info.m_PathID,
                    $"Object PathID {info.m_PathID} has invalid or overlapping range [{info.byteStart}..{info.byteStart + info.byteSize}) in '{sfName}' (previousEnd={previousEnd}, dataRegionEnd={dataRegionEnd})."));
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

    private static List<AssetEditValidationResult> ValidateCommandsAgainstSerializedFile(
        string serializedFilePath,
        string entryName,
        IReadOnlyList<AssetEditCommand> commands,
        AssetEditCapabilityRegistry registry,
        ContainerCompressionKind compressionKind,
        ContainerStorageKind storageKind)
    {
        using var fs = new FileStream(
            serializedFilePath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite,
            UnityFsBundleRepacker.DefaultChunkSize,
            FileOptions.SequentialScan);
        return ValidateCommandsAgainstSerializedStream(fs, entryName, commands, registry, compressionKind, storageKind);
    }

    private static List<AssetEditValidationResult> ValidateCommandsAgainstSerializedBytes(
        byte[] serializedBytes,
        string entryName,
        IReadOnlyList<AssetEditCommand> commands,
        AssetEditCapabilityRegistry registry,
        ContainerCompressionKind compressionKind,
        ContainerStorageKind storageKind)
    {
        using var ms = new ReadOnlyMemoryStream(serializedBytes);
        return ValidateCommandsAgainstSerializedStream(ms, entryName, commands, registry, compressionKind, storageKind);
    }

    private static List<AssetEditValidationResult> ValidateCommandsAgainstSerializedStream(
        Stream serializedStream,
        string entryName,
        IReadOnlyList<AssetEditCommand> commands,
        AssetEditCapabilityRegistry registry,
        ContainerCompressionKind compressionKind,
        ContainerStorageKind storageKind)
    {
        var results = new List<AssetEditValidationResult>(commands.Count);

        using var manager = CreateIsolatedAssetsManager();
        using var reader = FileReader.OpenPlain(entryName, serializedStream);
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
                return ManagedReferenceEditor.PatchSerializedFileBytes(
                    currentBytes,
                    pathId,
                    ClassIDType.MonoBehaviour,
                    command.AfterState.TypedValue as ManagedReferenceEditSpec
                        ?? throw new InvalidDataException("Missing managed reference graph edits."),
                    command.ExternalTypeTree);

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
                    bool allowBigEndian = SupportsBigEndianForHeader(currentBytes);
                    return SerializedFileObjectPatcher.PatchSingleObject(
                        currentBytes,
                        pathId,
                        command.Target.ClassId,
                        _ => (byte[])payload.Clone(),
                        allowBigEndian: allowBigEndian);
                }

            default:
                throw new NotSupportedException($"Unsupported edit command kind '{command.Kind}'.");
        }
    }

    private static bool TryStageVerifierCommand(
        SingleObjectCabReader reader,
        AssetEditCommand command,
        string? bundleEntryName,
        string entryKey,
        string defaultResSFileName,
        string defaultResourceFileName,
        string workDir,
        ref int tempStep,
        Dictionary<long, StagedObjectEntry> pendingObjects,
        List<(long PathId, int ExpectedScriptLength, long ExpectedTrailingLength)> pendingTextChecks,
        List<(long PathId, TransformEditSpec Spec)> pendingTransformChecks,
        BatchSidecarQueue sidecarQueue,
        Dictionary<SerializedType, byte[]> typeBlobCache,
        CancellationToken cancellationToken)
    {
        var sf = reader.SerializedFile;
        var profile = reader.Profile;
        long pathId = command.Target.PathId;
        if (!sf.ObjectInfoDic.TryGetValue(pathId, out var objInfo))
        {
            return false;
        }
        if (pendingObjects.TryGetValue(pathId, out var pendingExisting) && pendingExisting.StagedFilePath != null)
        {
            return false;
        }

        switch (command.Kind)
        {
            case AssetEditCommandKind.ReplaceTextAsset:
                {
                    if (profile.IsBigEndian && !EditFormatCapabilities.SupportsBigEndianText(profile.Format))
                    {
                        return false;
                    }
                    byte[] payload = command.AfterState.TypedValue as byte[]
                        ?? command.AfterState.GetRawBytesCopy()
                        ?? throw new InvalidDataException("ReplaceTextAsset command is missing replacement bytes.");
                    var textOp = new BatchTextAssetEdit(bundleEntryName, pathId, payload);
                    byte[] currentBytes = SingleObjectBatchPlanner.GetOrReadObjectBytes(reader, objInfo, pendingObjects);
                    var staged = SingleObjectBatchPlanner.RewriteTextAsset(
                        currentBytes,
                        objInfo,
                        sf,
                        profile,
                        textOp,
                        payload.LongLength,
                        workDir,
                        ref tempStep,
                        out int writtenLen,
                        out long trailingLen,
                        cancellationToken);
                    SingleObjectBatchPlanner.StoreStagedObject(pendingObjects, pathId, ClassIDType.TextAsset, staged);
                    pendingTextChecks.RemoveAll(c => c.PathId == pathId);
                    pendingTextChecks.Add((pathId, writtenLen, trailingLen));
                    sidecarQueue.RemoveForTarget((entryKey, pathId));
                    return true;
                }

            case AssetEditCommandKind.ReplaceTexture2D:
                {
                    if (!MiniSerializedFileBuilder.CanBuild(sf, objInfo))
                    {
                        return false;
                    }
                    Texture2DReplacementSpec spec = command.AfterState.TypedValue switch
                    {
                        Texture2DReplacementSpec s => s,
                        Texture2DEditRequest r => r.ToReplacementSpec(),
                        _ => throw new InvalidDataException("ReplaceTexture2D command is missing a Texture2DReplacementSpec.")
                    };
                    return SingleObjectBatchPlanner.TryStageTexture2D(
                        reader,
                        objInfo,
                        new BatchTexture2DEdit(bundleEntryName, pathId, spec),
                        bundleEntryName,
                        entryKey,
                        defaultResSFileName,
                        pendingObjects,
                        sidecarQueue,
                        typeBlobCache,
                        out _);
                }

            case AssetEditCommandKind.ReplaceAudioClip:
                {
                    if (!MiniSerializedFileBuilder.CanBuild(sf, objInfo) || !profile.HasAudioClipV5)
                    {
                        return false;
                    }
                    if (command.AfterState.TypedValue is not AudioClipReplacementSpec spec)
                    {
                        throw new InvalidDataException("ReplaceAudioClip command is missing an AudioClipReplacementSpec.");
                    }
                    return SingleObjectBatchPlanner.TryStageAudioClipV5(
                        reader,
                        objInfo,
                        new BatchAudioClipEdit(bundleEntryName, pathId, spec),
                        bundleEntryName,
                        entryKey,
                        defaultResourceFileName,
                        pendingObjects,
                        sidecarQueue,
                        typeBlobCache,
                        out _);
                }

            case AssetEditCommandKind.ModifyMaterialProperty:
                {
                    if (!MiniSerializedFileBuilder.CanBuild(sf, objInfo))
                    {
                        return false;
                    }
                    if (command.AfterState.TypedValue is not MaterialEditSpec spec)
                    {
                        throw new InvalidDataException("ModifyMaterialProperty command is missing a MaterialEditSpec.");
                    }
                    byte[] currentBytes = SingleObjectBatchPlanner.GetOrReadObjectBytes(reader, objInfo, pendingObjects);
                    var built = MiniSerializedFileBuilder.BuildSingleObject(sf, objInfo, currentBytes, includeRefTypes: false, typeBlobCache);
                    byte[] editedMini = MaterialEditor.PatchSerializedFileBytes(built.FileBytes, pathId, spec);
                    SingleObjectBatchPlanner.StoreStagedBytes(pendingObjects, pathId, ClassIDType.Material, MiniSerializedFileBuilder.ExtractPatchedObjectBytes(built, editedMini));
                    sidecarQueue.RemoveForTarget((entryKey, pathId));
                    return true;
                }

            case AssetEditCommandKind.ModifyTransform:
                {
                    if (command.AfterState.TypedValue is not TransformEditSpec spec)
                    {
                        throw new InvalidDataException("ModifyTransform command is missing a TransformEditSpec.");
                    }
                    byte[] currentBytes = SingleObjectBatchPlanner.GetOrReadObjectBytes(reader, objInfo, pendingObjects);
                    byte[] patched = TransformGameObjectEditor.PatchTransformBytes(currentBytes, sf, objInfo, spec);
                    SingleObjectBatchPlanner.StoreStagedBytes(pendingObjects, pathId, ClassIDType.UnknownType, patched);
                    pendingTransformChecks.RemoveAll(c => c.PathId == pathId);
                    pendingTransformChecks.Add((pathId, spec));
                    sidecarQueue.RemoveForTarget((entryKey, pathId));
                    return true;
                }

            case AssetEditCommandKind.ModifyMonoBehaviourField:
                {
                    if (!MiniSerializedFileBuilder.CanBuild(sf, objInfo))
                    {
                        return false;
                    }
                    if (command.AfterState.TypedValue is not IReadOnlyList<MonoBehaviourFieldPatch> patches)
                    {
                        throw new InvalidDataException("ModifyMonoBehaviourField command is missing field patches.");
                    }
                    byte[] currentBytes = SingleObjectBatchPlanner.GetOrReadObjectBytes(reader, objInfo, pendingObjects);
                    var effectiveTree = command.ExternalTypeTree ?? objInfo.serializedType?.m_Type;
                    bool includeRefTypes = effectiveTree != null && ManagedReferenceEditLayout.HasRegistry(sf, effectiveTree);
                    var built = MiniSerializedFileBuilder.BuildSingleObject(sf, objInfo, currentBytes, includeRefTypes, typeBlobCache);
                    byte[] editedMini = MonoBehaviourFieldEditor.PatchSerializedFileBytes(built.FileBytes, pathId, patches, command.ExternalTypeTree);
                    SingleObjectBatchPlanner.StoreStagedBytes(pendingObjects, pathId, ClassIDType.MonoBehaviour, MiniSerializedFileBuilder.ExtractPatchedObjectBytes(built, editedMini));
                    sidecarQueue.RemoveForTarget((entryKey, pathId));
                    return true;
                }

            case AssetEditCommandKind.GenericSerializedField:
                {
                    if (!MiniSerializedFileBuilder.CanBuild(sf, objInfo))
                    {
                        return false;
                    }
                    if (command.AfterState.TypedValue is not IReadOnlyList<GenericSerializedFieldPatch> patches)
                    {
                        throw new InvalidDataException("GenericSerializedField command is missing field patches.");
                    }
                    byte[] currentBytes = SingleObjectBatchPlanner.GetOrReadObjectBytes(reader, objInfo, pendingObjects);
                    var effectiveTree = command.ExternalTypeTree ?? objInfo.serializedType?.m_Type;
                    bool includeRefTypes = effectiveTree != null && ManagedReferenceEditLayout.HasRegistry(sf, effectiveTree);
                    var built = MiniSerializedFileBuilder.BuildSingleObject(sf, objInfo, currentBytes, includeRefTypes, typeBlobCache);
                    byte[] editedMini = TypeTreeFieldPatcher.PatchSerializedFileBytes(built.FileBytes, pathId, command.Target.ClassId, patches, command.ExternalTypeTree);
                    SingleObjectBatchPlanner.StoreStagedBytes(pendingObjects, pathId, command.Target.ClassId, MiniSerializedFileBuilder.ExtractPatchedObjectBytes(built, editedMini));
                    sidecarQueue.RemoveForTarget((entryKey, pathId));
                    return true;
                }

            case AssetEditCommandKind.ModifyManagedReferences:
                {
                    if (!MiniSerializedFileBuilder.CanBuild(sf, objInfo))
                    {
                        return false;
                    }
                    var spec = command.AfterState.TypedValue as ManagedReferenceEditSpec
                        ?? throw new InvalidDataException("Missing managed reference graph edits.");
                    byte[] currentBytes = SingleObjectBatchPlanner.GetOrReadObjectBytes(reader, objInfo, pendingObjects);
                    var built = MiniSerializedFileBuilder.BuildSingleObject(sf, objInfo, currentBytes, includeRefTypes: true, typeBlobCache);
                    byte[] editedMini = ManagedReferenceEditor.PatchSerializedFileBytes(built.FileBytes, pathId, ClassIDType.MonoBehaviour, spec, command.ExternalTypeTree);
                    SingleObjectBatchPlanner.StoreStagedBytes(pendingObjects, pathId, ClassIDType.MonoBehaviour, MiniSerializedFileBuilder.ExtractPatchedObjectBytes(built, editedMini));
                    sidecarQueue.RemoveForTarget((entryKey, pathId));
                    return true;
                }

            case AssetEditCommandKind.ModifyAnimationClip:
                {
                    if (!MiniSerializedFileBuilder.CanBuild(sf, objInfo))
                    {
                        return false;
                    }
                    if (command.AfterState.TypedValue is not AnimationClipReplacementSpec spec)
                    {
                        throw new InvalidDataException("ModifyAnimationClip command is missing an AnimationClipReplacementSpec.");
                    }
                    byte[] currentBytes = SingleObjectBatchPlanner.GetOrReadObjectBytes(reader, objInfo, pendingObjects);
                    var built = MiniSerializedFileBuilder.BuildSingleObject(sf, objInfo, currentBytes, includeRefTypes: false, typeBlobCache);
                    byte[] editedMini = AnimationClipEditor.PatchSerializedFileBytes(built.FileBytes, pathId, spec, out _, out _, out _);
                    SingleObjectBatchPlanner.StoreStagedBytes(pendingObjects, pathId, ClassIDType.AnimationClip, MiniSerializedFileBuilder.ExtractPatchedObjectBytes(built, editedMini));
                    sidecarQueue.RemoveForTarget((entryKey, pathId));
                    return true;
                }

            case AssetEditCommandKind.ReplaceRawObjectPayload:
                {
                    byte[] payload = command.AfterState.TypedValue as byte[]
                        ?? command.AfterState.GetRawBytesCopy()
                        ?? throw new InvalidDataException("ReplaceRawObjectPayload command is missing raw bytes.");
                    SingleObjectBatchPlanner.StoreStagedBytes(pendingObjects, pathId, command.Target.ClassId, (byte[])payload.Clone());
                    sidecarQueue.RemoveForTarget((entryKey, pathId));
                    return true;
                }

            default:
                return false;
        }
    }

    private static void ApplySingleCommandToSerializedFile(
        string currentSerializedPath,
        string outputSerializedPath,
        AssetEditCommand command,
        string? bundleEntryName,
        Func<string, string?> resolveSidecarFile,
        Func<string, string> allocateSidecarFile,
        Action<string, string> storeSidecarFile,
        string defaultResSFileName,
        string defaultResourceFileName,
        CancellationToken cancellationToken)
    {
        long pathId = command.Target.PathId;
        switch (command.Kind)
        {
            case AssetEditCommandKind.ReplaceTextAsset:
                {
                    byte[] payload = command.AfterState.TypedValue as byte[]
                        ?? command.AfterState.GetRawBytesCopy()
                        ?? throw new InvalidDataException("ReplaceTextAsset command is missing replacement bytes.");
                    using var payloadStream = new ReadOnlyMemoryStream(payload);
                    TextAssetEditor.WriteEditedCopy(currentSerializedPath, pathId, payloadStream, outputSerializedPath, cancellationToken);
                    return;
                }

            case AssetEditCommandKind.ReplaceTexture2D:
                {
                    Texture2DReplacementSpec spec = command.AfterState.TypedValue switch
                    {
                        Texture2DReplacementSpec s => s,
                        Texture2DEditRequest r => r.ToReplacementSpec(),
                        _ => throw new InvalidDataException("ReplaceTexture2D command is missing a Texture2DReplacementSpec.")
                    };

                    Texture2DEditor.PatchSerializedFile(
                        currentSerializedPath,
                        outputSerializedPath,
                        pathId,
                        spec,
                        bundleEntryName,
                        resolveSidecarFile,
                        allocateSidecarFile,
                        defaultResSFileName,
                        out bool wroteStreamed,
                        out string? resSName,
                        out string? updatedResSPath,
                        cancellationToken);

                    if (wroteStreamed && !string.IsNullOrEmpty(resSName) && !string.IsNullOrEmpty(updatedResSPath))
                    {
                        storeSidecarFile(resSName, updatedResSPath);
                    }
                    return;
                }

            case AssetEditCommandKind.ModifyMaterialProperty:
                {
                    if (command.AfterState.TypedValue is not MaterialEditSpec spec)
                    {
                        throw new InvalidDataException("ModifyMaterialProperty command is missing a MaterialEditSpec.");
                    }
                    MaterialEditor.PatchSerializedFile(currentSerializedPath, outputSerializedPath, pathId, spec, cancellationToken);
                    return;
                }

            case AssetEditCommandKind.ReplaceAudioClip:
                {
                    if (command.AfterState.TypedValue is not AudioClipReplacementSpec spec)
                    {
                        throw new InvalidDataException("ReplaceAudioClip command is missing an AudioClipReplacementSpec.");
                    }

                    AudioClipEditor.PatchSerializedFile(
                        currentSerializedPath,
                        outputSerializedPath,
                        pathId,
                        spec,
                        bundleEntryName,
                        resolveSidecarFile,
                        allocateSidecarFile,
                        defaultResourceFileName,
                        out bool wroteStreamed,
                        out string? resourceName,
                        out string? updatedResourcePath,
                        cancellationToken);

                    if (wroteStreamed && !string.IsNullOrEmpty(resourceName) && !string.IsNullOrEmpty(updatedResourcePath))
                    {
                        storeSidecarFile(resourceName, updatedResourcePath);
                    }
                    return;
                }

            case AssetEditCommandKind.ModifyAnimationClip:
                {
                    if (command.AfterState.TypedValue is not AnimationClipReplacementSpec spec)
                    {
                        throw new InvalidDataException("ModifyAnimationClip command is missing an AnimationClipReplacementSpec.");
                    }
                    AnimationClipEditor.PatchSerializedFile(
                        currentSerializedPath,
                        outputSerializedPath,
                        pathId,
                        spec,
                        out _,
                        out _,
                        out _,
                        cancellationToken);
                    return;
                }

            case AssetEditCommandKind.ReplaceRawObjectPayload:
                {
                    byte[] payload = command.AfterState.TypedValue as byte[]
                        ?? command.AfterState.GetRawBytesCopy()
                        ?? throw new InvalidDataException("ReplaceRawObjectPayload command is missing raw bytes.");
                    bool allowBigEndian = SupportsBigEndianForSerializedFile(currentSerializedPath);
                    SerializedFileObjectPatcher.PatchSingleObjectFile(
                        currentSerializedPath,
                        outputSerializedPath,
                        pathId,
                        command.Target.ClassId,
                        _ => new ReadOnlyMemoryStream(payload),
                        overwriteOutput: true,
                        cancellationToken: cancellationToken,
                        allowBigEndian: allowBigEndian);
                    return;
                }

            default:
                {
                    byte[] currentBytes = ReadBoundedFile(currentSerializedPath);
                    byte[] edited = ApplySingleCommandToSerializedBytes(
                        currentBytes,
                        command,
                        bundleEntryName,
                        resolveSidecar: name =>
                        {
                            string? path = resolveSidecarFile(name);
                            return path != null ? ReadBoundedFile(path) : null;
                        },
                        storeSidecar: (name, bytes) =>
                        {
                            string stagedSidecar = allocateSidecarFile(name);
                            WriteBytesToFile(stagedSidecar, bytes);
                            storeSidecarFile(name, stagedSidecar);
                        },
                        defaultResSFileName: defaultResSFileName,
                        defaultResourceFileName: defaultResourceFileName);
                    WriteBytesToFile(outputSerializedPath, edited);
                    return;
                }
        }
    }

    public sealed class InMemorySerializedObjectLease : IDisposable
    {
        private readonly Stream _stream;
        private readonly FileReader _reader;
        private readonly AssetsManager _manager;

        internal InMemorySerializedObjectLease(Stream stream, FileReader reader, AssetsManager manager, SerializedFile serializedFile, Object obj)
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
        var ms = new ReadOnlyMemoryStream(serializedBytes);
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

    private static void ValidateStandaloneSerializedFileReadable(string filePath)
    {
        string fileName = Path.GetFileName(filePath);
        using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite,
            UnityFsBundleRepacker.DefaultChunkSize, FileOptions.SequentialScan);
        int headerLen = (int)Math.Min(64L, fs.Length);
        Span<byte> header = stackalloc byte[headerLen];
        fs.ReadExactly(header);
        if (!UnityHeaderProbe.IsSerializedFileHeader(header, fs.Length))
        {
            throw new NotSupportedException($"'{fileName}' is not a valid Unity SerializedFile.");
        }

        fs.Position = 0;
        using var manager = CreateIsolatedAssetsManager();
        using var reader = FileReader.OpenPlain(fileName, fs);
        var sf = new SerializedFile(reader, manager);
        var issues = new List<RoundTripVerificationIssue>();
        VerifySerializedFileLayout(sf, issues);
        if (issues.Count > 0)
        {
            throw new InvalidDataException($"SerializedFile '{fileName}' failed layout validation: {issues[0].Message}");
        }
    }

    private static void ValidateStandaloneSerializedBytesReadable(byte[] bytes, string fileName)
    {
        if (!UnityHeaderProbe.IsSerializedFileHeader(bytes, bytes.Length))
        {
            throw new NotSupportedException($"'{fileName}' is not a valid Unity SerializedFile.");
        }

        using var manager = CreateIsolatedAssetsManager();
        using var ms = new ReadOnlyMemoryStream(bytes);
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
            ContainerCompressionKind.Lzma => UnityFsCompressionMode.Lzma,
            ContainerCompressionKind.Lz4 => UnityFsCompressionMode.Lz4,
            ContainerCompressionKind.Lz4HC => UnityFsCompressionMode.Lz4HC,
            ContainerCompressionKind.Zstd => UnityFsCompressionMode.Zstd,
            _ => throw new NotSupportedException($"Unsupported source compression {sourceCompression}.")
        };

    internal static string DeriveDefaultResourceName(string fileName)
    {
        string nameOnly = Path.GetFileName(fileName);
        return nameOnly.EndsWith(".assets", StringComparison.OrdinalIgnoreCase)
            ? Path.GetFileNameWithoutExtension(nameOnly) + ".resource"
            : nameOnly + ".resource";
    }

    internal static byte[] ReadBoundedFile(string path)
    {
        using var fs = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        if (fs.Length > Array.MaxLength)
        {
            throw new NotSupportedException("Source file cannot fit in a single byte array.");
        }
        byte[] bytes = new byte[checked((int)fs.Length)];
        fs.ReadExactly(bytes);
        return bytes;
    }

    internal static string ComputeFileSha256(string path, CancellationToken cancellationToken = default)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite,
            UnityFsBundleRepacker.DefaultChunkSize, FileOptions.SequentialScan);
        return ExternalResourceStreamPatcher.ComputeRangeSha256(fs, 0, fs.Length, cancellationToken);
    }

    private static bool SupportsBigEndianForHeader(ReadOnlySpan<byte> header)
    {
        if (header.Length < 12)
        {
            return false;
        }
        var format = (SerializedFileFormatVersion)BinaryPrimitives.ReadUInt32BigEndian(header[8..]);
        return EditFormatCapabilities.SupportsBigEndianSerializedFile(format);
    }

    private static bool SupportsBigEndianForSerializedFile(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        if (fs.Length < 12)
        {
            return false;
        }
        Span<byte> header = stackalloc byte[12];
        fs.ReadExactly(header);
        return SupportsBigEndianForHeader(header);
    }

    private static string AllocateWorkFile(string workDir, ref int counter, string prefix) =>
        Path.Combine(workDir, string.Create(CultureInfo.InvariantCulture, $"{prefix}_{++counter:D6}.tmp"));

    private static void WriteBytesToFile(string path, byte[] bytes)
    {
        using var fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None,
            UnityFsBundleRepacker.DefaultChunkSize, FileOptions.SequentialScan);
        fs.Write(bytes, 0, bytes.Length);
        fs.Flush();
    }

    private static void CopyFileAtomicNew(string sourcePath, string destinationPath, CancellationToken cancellationToken = default)
    {
        string destDir = Path.GetDirectoryName(destinationPath)!;
        string tempPath = Path.Combine(destDir, Path.GetRandomFileName());
        try
        {
            using (var src = new FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.Read,
                UnityFsBundleRepacker.DefaultChunkSize, FileOptions.SequentialScan))
            using (var dst = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                UnityFsBundleRepacker.DefaultChunkSize, FileOptions.SequentialScan))
            {
                StreamCopyHelper.CopyPooled(src, dst, cancellationToken);
                dst.Flush(flushToDisk: true);
            }

            File.Move(tempPath, destinationPath, overwrite: false);
        }
        finally
        {
            TryDeleteFileQuietly(tempPath);
        }
    }

    private static void TryDeleteFileQuietly(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
        }
    }

    private static void TryDeleteDirectoryQuietly(DirectoryInfo dir)
    {
        try
        {
            if (dir.Exists)
            {
                dir.Delete(recursive: true);
            }
        }
        catch
        {
        }
    }

    private static void TryDeleteDirectoryQuietly(string path)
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
}

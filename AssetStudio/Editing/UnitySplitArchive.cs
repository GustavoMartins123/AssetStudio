#nullable enable
using System;
using System.Buffers;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio.Storage;

namespace AssetStudio.Editing;

/// <summary>
/// Isolated snapshot of a numerically ordered Unity .splitN family. A reader must never
/// accidentally open a previously merged sibling in the source directory.
/// </summary>
public sealed class UnitySplitArchive : IDisposable
{
    private sealed record Fragment(string Path, long Size, string Sha256);
    private readonly List<Fragment> _parts = new();
    private readonly TempWorkspaceLease _tempWorkspace;
    private int _disposed;
    public string LogicalPath { get; }
    public string FirstPart => _parts[0].Path;
    public long Length { get; }
    public string Sha256 { get; }
    public int PartCount => _parts.Count;

    public static bool IsFragment(string path)
    {
        var ext = Path.GetExtension(path);
        return ext.Length > 6 && ext.StartsWith(".split", StringComparison.OrdinalIgnoreCase)
            && ext.AsSpan(6).IndexOfAnyExceptInRange('0', '9') < 0;
    }

    private static string BasePath(string path)
    {
        if (!IsFragment(path)) throw new ArgumentException("A Unity .splitN path is required.", nameof(path));
        string stem = Path.ChangeExtension(Path.GetFullPath(path), null);
        if (string.IsNullOrEmpty(Path.GetFileName(stem)) || IsFragment(stem))
            throw new InvalidDataException($"Invalid split archive name '{path}'.");
        return stem;
    }

    private static string PartPath(string stem, int index) =>
        stem + ".split" + index.ToString(CultureInfo.InvariantCulture);

    private static string[] Discover(string stem)
    {
        string directory = Path.GetDirectoryName(stem)!;
        if (!Directory.Exists(directory)) throw new DirectoryNotFoundException(directory);
        var parts = new SortedDictionary<int, string>();
        foreach (var path in Directory.EnumerateFiles(directory))
        {
            if (!path.StartsWith(stem + ".split", SafePathValidator.PathComparison) || !IsFragment(path)) continue;
            if (!int.TryParse(Path.GetExtension(path).AsSpan(6), NumberStyles.None, CultureInfo.InvariantCulture, out int index)
                || !path.Equals(PartPath(stem, index), SafePathValidator.PathComparison) || !parts.TryAdd(index, path))
                throw new InvalidDataException($"Ambiguous split archive part '{path}'.");
        }
        int expected = 0;
        foreach (int number in parts.Keys)
        {
            if (number != expected) throw new InvalidDataException($"Missing fragment '{PartPath(stem, expected)}'.");
            expected++;
        }
        return parts.Values.ToArray();
    }

    public static UnitySplitArchive Open(string path)
    {
        string stem = BasePath(path);
        string[] parts = Discover(stem);
        if (!parts.Contains(Path.GetFullPath(path), OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal))
            throw new FileNotFoundException("The selected split fragment was not found.", path);
        return new UnitySplitArchive(Path.GetFileName(stem), parts);
    }

    private UnitySplitArchive(string name, IEnumerable<string> orderedParts)
    {
        var partList = orderedParts as IList<string> ?? orderedParts.ToList();
        long estimatedBytes = 0;
        foreach (string partPath in partList)
        {
            try
            {
                estimatedBytes += new FileInfo(partPath).Length;
            }
            catch
            {
            }
        }

        _tempWorkspace = TempStorageRouter.Default.CreateTempWorkspace("AssetStudio-Split", estimatedBytes);
        LogicalPath = Path.Combine(_tempWorkspace.DirectoryPath, name);
        byte[] buffer = ArrayPool<byte>.Shared.Rent(StreamCopyHelper.DefaultBufferSize);
        try
        {
            using var output = new FileStream(LogicalPath, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                StreamCopyHelper.DefaultBufferSize, FileOptions.SequentialScan);
            using var all = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            using var part = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            foreach (string path in partList)
            {
                using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
                    StreamCopyHelper.DefaultBufferSize, FileOptions.SequentialScan);
                if (input.Length == 0) throw new InvalidDataException($"Empty Unity fragment '{path}'.");
                int read;
                while ((read = input.Read(buffer, 0, buffer.Length)) != 0)
                {
                    all.AppendData(buffer, 0, read);
                    part.AppendData(buffer, 0, read);
                    output.Write(buffer, 0, read);
                }
                _parts.Add(new Fragment(path, input.Length, Convert.ToHexString(part.GetHashAndReset())));
            }
            Length = output.Length;
            Sha256 = Convert.ToHexString(all.GetHashAndReset());
        }
        catch { Dispose(); throw; }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        try
        {
            if (File.Exists(LogicalPath))
                File.Delete(LogicalPath);
        }
        catch
        {
        }
        try
        {
            _tempWorkspace.Dispose();
        }
        catch
        {
        }
    }

    public ContainerCapabilityProbeResult Probe()
    {
        var inner = AssetEditCapabilityRegistry.ProbeContainerCapabilities(LogicalPath);
        if (inner.StorageKind is not (ContainerStorageKind.StandaloneSerializedFile or ContainerStorageKind.UnityFsBundle
            or ContainerStorageKind.EncryptedUnityFsReversible or ContainerStorageKind.LegacyUnityWebOrRaw))
            throw new InvalidDataException($"Invalid split archive payload. {inner.DiagnosticReason}");
        return inner with
        {
            FilePath = FirstPart, StorageKind = ContainerStorageKind.SplitArchive,
            DiagnosticReason = $"Unity split archive ({PartCount} fragments, {Length} bytes). {inner.DiagnosticReason}"
        };
    }

    internal StagedContainerPatch BuildStaged(IReadOnlyList<AssetEditCommand> commands,
        UnityFsCompressionMode? compression, AssetEditCapabilityRegistry? registry,
        CancellationToken cancellationToken = default)
    {
        var probe = Probe();
        if (probe.BundleSignature != null || commands.Count == 0)
            return EditRoundTripVerifier.BuildPatchedContainerToFile(LogicalPath, commands, compression, registry, cancellationToken);

        string dir = Path.GetDirectoryName(FirstPart)!;
        return EditRoundTripVerifier.BuildStandalonePatchedContainerToFile(
            LogicalPath,
            commands,
            sidecarSourceDirectory: dir,
            registry: registry,
            compressionKind: probe.CompressionKind,
            storageKind: ContainerStorageKind.StandaloneSerializedFile,
            cancellationToken: cancellationToken);
    }

    internal ContainerPatchResult Build(IReadOnlyList<AssetEditCommand> commands,
        UnityFsCompressionMode? compression, AssetEditCapabilityRegistry? registry)
    {
        using var staged = BuildStaged(commands, compression, registry);
        return staged.ToInMemoryResult();
    }

    public static IReadOnlyList<(long Offset, long Length)> Partition(long totalLength, IReadOnlyList<long> existingPartSizes)
    {
        ArgumentNullException.ThrowIfNull(existingPartSizes);
        if (existingPartSizes.Count == 0)
            throw new ArgumentException("At least one existing part size is required.", nameof(existingPartSizes));
        if (totalLength <= 0)
            throw new InvalidDataException("The payload cannot be empty.");

        // Preserve existing cut points wherever possible. If the payload shrinks across
        // a boundary, redistribute the tail and remove stale higher-numbered files.
        long capacity = 0;
        long existingLength = 0;
        for (int i = 0; i < existingPartSizes.Count; i++)
        {
            long partSize = existingPartSizes[i];
            if (partSize <= 0)
                throw new InvalidDataException($"Split archive fragment size must be positive (index {i}: {partSize}).");
            if (partSize > capacity)
                capacity = partSize;
            existingLength = checked(existingLength + partSize);
        }

        int partCount = existingPartSizes.Count;
        if (totalLength <= existingLength)
        {
            long cumulative = 0;
            for (int i = 0; i < existingPartSizes.Count; i++)
            {
                cumulative = checked(cumulative + existingPartSizes[i]);
                if (totalLength <= cumulative)
                {
                    partCount = i + 1;
                    break;
                }
            }
        }
        else
        {
            long extra = totalLength - existingLength;
            long extraParts = (extra - 1) / capacity + 1;
            partCount = checked((int)(existingPartSizes.Count + extraParts));
        }

        var result = new List<(long Offset, long Length)>(partCount);
        long offset = 0;
        for (int i = 0; i < partCount; i++)
        {
            long remaining = totalLength - offset;
            int outstanding = partCount - i;
            long size = i < existingPartSizes.Count - 1 ? existingPartSizes[i] : capacity;
            if (outstanding > 1 && remaining - size < outstanding - 1)
            {
                size = remaining / outstanding;
                if (size >= 8) size &= ~7L;
            }
            size = Math.Max(1L, size);
            long count = Math.Min(remaining - (outstanding - 1), size);
            result.Add((offset, count));
            offset = checked(offset + count);
        }

        return result;
    }

    internal IReadOnlyList<(long Offset, long Length)> Partition(long length) =>
        Partition(length, _parts.Select(static p => p.Size).ToArray());

    public static IReadOnlyList<string> WriteSplitPartsFromFile(
        string stagedFilePath,
        string outputFirstPart,
        IReadOnlyList<long> existingPartSizes,
        bool overwrite = false,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(stagedFilePath))
            throw new ArgumentException("Staged source file path is required.", nameof(stagedFilePath));
        string fullStagedPath = Path.GetFullPath(stagedFilePath);
        if (!File.Exists(fullStagedPath))
            throw new FileNotFoundException($"Staged source file not found: '{fullStagedPath}'.", fullStagedPath);

        string stem = BasePath(outputFirstPart);
        if (!PartPath(stem, 0).Equals(Path.GetFullPath(outputFirstPart), SafePathValidator.PathComparison))
            throw new InvalidDataException("The destination must name fragment .split0.");

        string destination = Path.GetDirectoryName(stem)!;
        if (!overwrite && Directory.Exists(destination) && Discover(stem).Length != 0)
            throw new IOException("Destination split archive already exists.");
        if (File.Exists(stem))
            throw new IOException($"The merged sibling '{stem}' would shadow the updated fragments.");

        long totalLength = new FileInfo(fullStagedPath).Length;
        var partitions = Partition(totalLength, existingPartSizes);
        Directory.CreateDirectory(destination);

        string runId = Guid.NewGuid().ToString("N");
        var tempPaths = new List<string>(partitions.Count);
        var finalPaths = new List<string>(partitions.Count);
        var movedPaths = new List<string>(partitions.Count);

        try
        {
            using (var source = new FileStream(fullStagedPath, FileMode.Open, FileAccess.Read, FileShare.Read,
                StreamCopyHelper.DefaultBufferSize, FileOptions.SequentialScan))
            {
                for (int i = 0; i < partitions.Count; i++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var (offset, length) = partitions[i];
                    string partDest = PartPath(stem, i);
                    string partTmp = $"{partDest}.{runId}.tmp";
                    tempPaths.Add(partTmp);
                    finalPaths.Add(partDest);

                    using var slice = new SubStream(source, offset, length, leaveOpen: true);
                    using var dest = new FileStream(partTmp, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                        StreamCopyHelper.DefaultBufferSize, FileOptions.SequentialScan);
                    StreamCopyHelper.CopyExactPooled(slice, dest, length, cancellationToken);
                    dest.Flush(flushToDisk: true);
                }
            }

            for (int i = 0; i < finalPaths.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                File.Move(tempPaths[i], finalPaths[i], overwrite: overwrite);
                movedPaths.Add(finalPaths[i]);
            }

            return finalPaths;
        }
        catch
        {
            for (int i = movedPaths.Count - 1; i >= 0; i--)
            {
                try { if (File.Exists(movedPaths[i])) File.Delete(movedPaths[i]); } catch { }
            }
            throw;
        }
        finally
        {
            for (int i = 0; i < tempPaths.Count; i++)
            {
                try { if (File.Exists(tempPaths[i])) File.Delete(tempPaths[i]); } catch { }
            }
        }
    }

    public IReadOnlyList<string> WriteSplitPartsFromFile(
        string stagedFilePath,
        string outputFirstPart,
        bool overwrite = false,
        CancellationToken cancellationToken = default) =>
        WriteSplitPartsFromFile(stagedFilePath, outputFirstPart, _parts.Select(static p => p.Size).ToArray(), overwrite, cancellationToken);

    internal IReadOnlyDictionary<string, string> WriteCopyFromStagedPatch(
        StagedContainerPatch patch,
        IReadOnlyList<AssetEditCommand> commands,
        string outputFirstPart,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(patch);
        string stem = BasePath(outputFirstPart);
        if (!PartPath(stem, 0).Equals(Path.GetFullPath(outputFirstPart), SafePathValidator.PathComparison))
            throw new InvalidDataException("The destination must name fragment .split0.");
        if (FirstPart.Equals(Path.GetFullPath(outputFirstPart), SafePathValidator.PathComparison))
            throw new InvalidOperationException("Split archive destination does not match the requested write mode.");

        string destination = Path.GetDirectoryName(stem)!;
        if (Directory.Exists(destination) && Discover(stem).Length != 0)
            throw new IOException("Destination split archive already exists.");
        if (File.Exists(stem))
            throw new IOException($"The merged sibling '{stem}' would shadow the updated fragments.");

        var sidecarDestByName = new Dictionary<string, string>(patch.StagedSidecarFiles.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var kv in patch.StagedSidecarFiles)
        {
            string fileOnly = Path.GetFileName(kv.Key);
            string sidecarDest = Path.Combine(destination, fileOnly);
            if (File.Exists(sidecarDest))
                throw new IOException($"Sidecar already exists: '{sidecarDest}'.");
            sidecarDestByName[fileOnly] = sidecarDest;
        }

        IReadOnlyList<string> writtenParts = Array.Empty<string>();
        var writtenSidecars = new List<string>(patch.StagedSidecarFiles.Count);
        var sidecarTemps = new List<string>(patch.StagedSidecarFiles.Count);
        string runId = Guid.NewGuid().ToString("N");

        try
        {
            Directory.CreateDirectory(destination);
            foreach (var kv in patch.StagedSidecarFiles)
            {
                cancellationToken.ThrowIfCancellationRequested();
                string fileOnly = Path.GetFileName(kv.Key);
                string sidecarDest = sidecarDestByName[fileOnly];
                string sidecarTmp = $"{sidecarDest}.{runId}.tmp";
                sidecarTemps.Add(sidecarTmp);

                using (var src = new FileStream(kv.Value, FileMode.Open, FileAccess.Read, FileShare.Read,
                    StreamCopyHelper.DefaultBufferSize, FileOptions.SequentialScan))
                using (var dst = new FileStream(sidecarTmp, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                    StreamCopyHelper.DefaultBufferSize, FileOptions.SequentialScan))
                {
                    StreamCopyHelper.CopyPooled(src, dst, cancellationToken);
                    dst.Flush(flushToDisk: true);
                }

                File.Move(sidecarTmp, sidecarDest, overwrite: false);
                writtenSidecars.Add(sidecarDest);
            }

            writtenParts = WriteSplitPartsFromFile(patch.ContainerFilePath, outputFirstPart, overwrite: false, cancellationToken);

            var expected = commands.DistinctBy(c => (c.Target.SerializedFileName, c.Target.PathId))
                .Select(c => new EditedObjectExpectation
                {
                    PathId = c.Target.PathId,
                    ExpectedClassId = c.Target.ClassId,
                    SerializedFileName = c.Target.SerializedFileName
                }).ToArray();

            using var candidate = Open(outputFirstPart);
            if (candidate.PartCount != writtenParts.Count
                || !string.Equals(candidate.Sha256, patch.ContainerSha256, StringComparison.OrdinalIgnoreCase))
            {
                throw new IOException("Split archive write failed: the reconstructed archive differs from the edited payload.");
            }

            var report = expected.Length == 0
                ? EditRoundTripVerifier.VerifyNoOpRoundTrip(LogicalPath, candidate.LogicalPath)
                : EditRoundTripVerifier.VerifyRoundTrip(LogicalPath, candidate.LogicalPath, expected);
            if (!report.Passed)
            {
                throw new IOException($"Split archive write verification failed: {report.ToSummaryString()}");
            }

            return sidecarDestByName;
        }
        catch
        {
            for (int i = writtenParts.Count - 1; i >= 0; i--)
            {
                try { if (File.Exists(writtenParts[i])) File.Delete(writtenParts[i]); } catch { }
            }
            for (int i = writtenSidecars.Count - 1; i >= 0; i--)
            {
                try { if (File.Exists(writtenSidecars[i])) File.Delete(writtenSidecars[i]); } catch { }
            }
            throw;
        }
        finally
        {
            for (int i = 0; i < sidecarTemps.Count; i++)
            {
                try { if (File.Exists(sidecarTemps[i])) File.Delete(sidecarTemps[i]); } catch { }
            }
        }
    }

    public async Task<TransactionResult> CommitAsync(
        IReadOnlyList<AssetEditCommand> commands, string outputFirstPart, AssetEditTransactionOptions options,
        bool inPlace, UnityFsCompressionMode? compression = null, AssetEditCapabilityRegistry? registry = null,
        Action<EditRoundTripVerificationReport>? onVerified = null, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var patch = BuildStaged(commands, compression, registry, cancellationToken);
        return await WriteAsync(patch, commands, outputFirstPart, options, inPlace, onVerified, cancellationToken).ConfigureAwait(false);
    }

    internal Task<TransactionResult> WriteAsync(StagedContainerPatch patch, IReadOnlyList<AssetEditCommand> commands,
        string outputFirstPart, AssetEditTransactionOptions options, bool inPlace,
        Action<EditRoundTripVerificationReport>? onVerified, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(patch);
        string stem = BasePath(outputFirstPart);
        ValidateWriteDestination(stem, outputFirstPart, inPlace, out string destination);

        var operations = new List<FileEditOperation>();
        var created = new HashSet<int>();
        var partitions = Partition(patch.ContainerLength);
        string stagedPath = patch.ContainerFilePath;
        foreach (var (offset, length) in partitions)
        {
            int i = operations.Count;
            var existing = inPlace && i < _parts.Count ? _parts[i] : null;
            if (existing == null) created.Add(i);
            long sliceOffset = offset;
            long sliceLength = length;
            operations.Add(FileEditOperation.FromStreamFactory(PartPath(stem, i),
                _ => Task.FromResult<Stream>(new SubStream(stagedPath, sliceOffset, sliceLength)),
                existing?.Sha256, allowCreateNew: existing == null));
        }
        int count = partitions.Count;
        if (inPlace)
        {
            for (int i = count; i < _parts.Count; i++)
            {
                operations.Add(FileEditOperation.Delete(
                    _parts[i].Path,
                    _parts[i].Sha256,
                    label: "Remove obsolete Unity split fragment"));
            }
        }
        foreach (var (name, stagedSidecarPath) in patch.StagedSidecarFiles)
        {
            string target = Path.Combine(destination, Path.GetFileName(name));
            var fp = AssetEditTransaction.CaptureFileFingerprint(target);
            if (!inPlace && fp.Exists) throw new IOException($"Sidecar already exists: '{target}'.");
            if (!fp.Exists) created.Add(operations.Count);
            operations.Add(FileEditOperation.FromStagedFile(target, stagedSidecarPath, fp.Sha256, allowCreateNew: !fp.Exists));
        }

        return ExecuteWriteTransactionAsync(
            operations,
            created,
            count,
            patch.ContainerSha256,
            commands,
            outputFirstPart,
            options,
            onVerified,
            cancellationToken);
    }

    internal Task<TransactionResult> WriteAsync(ContainerPatchResult patch, IReadOnlyList<AssetEditCommand> commands,
        string outputFirstPart, AssetEditTransactionOptions options, bool inPlace,
        Action<EditRoundTripVerificationReport>? onVerified, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(patch);
        string stem = BasePath(outputFirstPart);
        ValidateWriteDestination(stem, outputFirstPart, inPlace, out string destination);

        var operations = new List<FileEditOperation>();
        var created = new HashSet<int>();
        byte[] containerBytes = patch.ContainerBytes;
        var partitions = Partition(containerBytes.LongLength);
        foreach (var (offset, length) in partitions)
        {
            int i = operations.Count;
            var existing = inPlace && i < _parts.Count ? _parts[i] : null;
            if (existing == null) created.Add(i);
            int sliceOffset = checked((int)offset);
            int sliceLength = checked((int)length);
            operations.Add(FileEditOperation.FromStreamFactory(PartPath(stem, i),
                _ => Task.FromResult<Stream>(new ReadOnlyMemoryStream(containerBytes.AsMemory(sliceOffset, sliceLength))),
                existing?.Sha256, allowCreateNew: existing == null));
        }
        int count = partitions.Count;
        if (inPlace)
        {
            for (int i = count; i < _parts.Count; i++)
            {
                operations.Add(FileEditOperation.Delete(
                    _parts[i].Path,
                    _parts[i].Sha256,
                    label: "Remove obsolete Unity split fragment"));
            }
        }
        foreach (var (name, bytes) in patch.UpdatedSidecarFiles)
        {
            string target = Path.Combine(destination, Path.GetFileName(name));
            var fp = AssetEditTransaction.CaptureFileFingerprint(target);
            if (!inPlace && fp.Exists) throw new IOException($"Sidecar already exists: '{target}'.");
            if (!fp.Exists) created.Add(operations.Count);
            operations.Add(FileEditOperation.FromBytes(target, bytes, fp.Sha256, allowCreateNew: !fp.Exists));
        }

        string digest = Convert.ToHexStringLower(SHA256.HashData(containerBytes));
        return ExecuteWriteTransactionAsync(
            operations,
            created,
            count,
            digest,
            commands,
            outputFirstPart,
            options,
            onVerified,
            cancellationToken);
    }

    private void ValidateWriteDestination(string stem, string outputFirstPart, bool inPlace, out string destination)
    {
        if (!PartPath(stem, 0).Equals(Path.GetFullPath(outputFirstPart), SafePathValidator.PathComparison))
            throw new InvalidDataException("The destination must name fragment .split0.");
        if (inPlace != FirstPart.Equals(Path.GetFullPath(outputFirstPart), SafePathValidator.PathComparison))
            throw new InvalidOperationException("Split archive destination does not match the requested write mode.");
        destination = Path.GetDirectoryName(stem)!;
        if (!inPlace && Directory.Exists(destination) && Discover(stem).Length != 0)
            throw new IOException("Destination split archive already exists.");
        if (File.Exists(stem))
            throw new IOException($"The merged sibling '{stem}' would shadow the updated fragments.");
    }

    private Task<TransactionResult> ExecuteWriteTransactionAsync(
        List<FileEditOperation> operations,
        HashSet<int> created,
        int count,
        string digest,
        IReadOnlyList<AssetEditCommand> commands,
        string outputFirstPart,
        AssetEditTransactionOptions options,
        Action<EditRoundTripVerificationReport>? onVerified,
        CancellationToken cancellationToken)
    {
        var expected = commands.DistinctBy(c => (c.Target.SerializedFileName, c.Target.PathId))
            .Select(c => new EditedObjectExpectation { PathId = c.Target.PathId, ExpectedClassId = c.Target.ClassId,
                SerializedFileName = c.Target.SerializedFileName }).ToArray();

        StagedFileVerificationResult Verify(UnitySplitArchive candidate)
        {
            if (candidate.PartCount != count || !string.Equals(candidate.Sha256, digest, StringComparison.OrdinalIgnoreCase))
                return StagedFileVerificationResult.Failed("The reconstructed archive differs from the edited payload.");
            var report = expected.Length == 0
                ? EditRoundTripVerifier.VerifyNoOpRoundTrip(LogicalPath, candidate.LogicalPath)
                : EditRoundTripVerifier.VerifyRoundTrip(LogicalPath, candidate.LogicalPath, expected);
            onVerified?.Invoke(report);
            return report.Passed
                ? StagedFileVerificationResult.Passed(report.WrittenSerializedFileCount, report.TotalObjectsVerified)
                : StagedFileVerificationResult.Failed(report.ToSummaryString());
        }

        // Fragments are not independently parseable. Reopen the entire family both before
        // replacement and after the last rename, inside the same rollback boundary.
        var tx = options with
        {
            RequireIndependentReopenValidation = false,
            StagedFileVerifier = async (ctx, ct) =>
            {
                if (created.Contains(ctx.OperationIndex) && ctx.ExistedBefore)
                    return StagedFileVerificationResult.Failed($"New target already exists: '{ctx.TargetPath}'.");
                if (options.StagedFileVerifier != null)
                {
                    var result = await options.StagedFileVerifier(ctx, ct).ConfigureAwait(false);
                    if (!result.IsValid) return result;
                }
                if (ctx.OperationIndex != 0) return StagedFileVerificationResult.Passed();
                using var staged = new UnitySplitArchive(Path.GetFileName(LogicalPath), ctx.AllStagedFiles
                    .OrderBy(f => f.OperationIndex).Take(count).Select(f => f.StagedFilePath));
                return Verify(staged);
            },
            PostApplyVerifier = async (ctx, ct) =>
            {
                if (options.PostApplyVerifier != null)
                {
                    var result = await options.PostApplyVerifier(ctx, ct).ConfigureAwait(false);
                    if (!result.IsValid) return result;
                }
                if (ctx.DeleteTarget)
                {
                    if (File.Exists(ctx.TargetPath))
                        return StagedFileVerificationResult.Failed($"Deleted fragment still exists: '{ctx.TargetPath}'.");
                }
                else
                {
                    var written = AssetEditTransaction.CaptureFileFingerprint(ctx.TargetPath);
                    if (written.Sha256 != ctx.WrittenSha256 || written.Length != ctx.WrittenByteLength)
                        return StagedFileVerificationResult.Failed($"Written file changed: '{ctx.TargetPath}'.");
                }
                if (ctx.OperationIndex != 0) return StagedFileVerificationResult.Passed();
                using var final = Open(outputFirstPart);
                return Verify(final);
            }
        };
        return AssetEditTransaction.ExecuteAsync(operations, tx, cancellationToken);
    }
}

#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

namespace AssetStudio.Editing;

/// <summary>
/// Isolated snapshot of a numerically ordered Unity .splitN family. A reader must never
/// accidentally open a previously merged sibling in the source directory.
/// </summary>
public sealed class UnitySplitArchive : IDisposable
{
    private sealed record Fragment(string Path, long Size, string Sha256);
    private readonly List<Fragment> _parts = new();
    private readonly DirectoryInfo _temporaryDirectory;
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
        _temporaryDirectory = Directory.CreateTempSubdirectory("AssetStudio-Split-");
        LogicalPath = Path.Combine(_temporaryDirectory.FullName, name);
        try
        {
            using var output = new FileStream(LogicalPath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            using var all = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            using var part = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            byte[] buffer = new byte[128 * 1024];
            foreach (string path in orderedParts)
            {
                using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                if (input.Length == 0) throw new InvalidDataException($"Empty Unity fragment '{path}'.");
                int read;
                while ((read = input.Read(buffer)) != 0)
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
    }

    public void Dispose()
    {
        File.Delete(LogicalPath);
        _temporaryDirectory.Delete();
    }

    public ContainerCapabilityProbeResult Probe()
    {
        var inner = AssetEditCapabilityRegistry.ProbeContainerCapabilities(LogicalPath);
        if (inner.StorageKind is not (ContainerStorageKind.StandaloneSerializedFile or ContainerStorageKind.UnityFsBundle
            or ContainerStorageKind.EncryptedUnityFsReversible))
            throw new InvalidDataException($"Invalid split archive payload. {inner.DiagnosticReason}");
        return inner with
        {
            FilePath = FirstPart, StorageKind = ContainerStorageKind.SplitArchive,
            DiagnosticReason = $"Unity split archive ({PartCount} fragments, {Length} bytes). {inner.DiagnosticReason}"
        };
    }

    internal ContainerPatchResult Build(IReadOnlyList<AssetEditCommand> commands,
        UnityFsCompressionMode? compression, AssetEditCapabilityRegistry? registry)
    {
        var probe = Probe();
        if (probe.BundleSignature != null || commands.Count == 0)
            return EditRoundTripVerifier.BuildPatchedContainerBytes(LogicalPath, commands, compression, registry);
        var name = Path.GetFileName(LogicalPath);
        var dir = Path.GetDirectoryName(FirstPart)!;
        return EditRoundTripVerifier.ApplyStagedCommandsToBytes(File.ReadAllBytes(LogicalPath), commands, name,
            resolveSidecar: resource =>
            {
                var path = Path.Combine(dir, Path.GetFileName(resource));
                return File.Exists(path) ? File.ReadAllBytes(path) : null;
            }, defaultResSFileName: name + ".resS", defaultResourceFileName: EditRoundTripVerifier.DeriveDefaultResourceName(name),
            registry: registry);
    }

    private IReadOnlyList<(int Offset, int Length)> Partition(int length)
    {
        if (length <= 0) throw new InvalidDataException("The payload cannot be empty.");
        // Preserve existing cut points wherever possible. If the payload shrinks across
        // a boundary, redistribute the tail and remove stale higher-numbered files.
        long capacity = _parts.Max(p => p.Size);
        long existingLength = _parts.Sum(static p => p.Size);
        int partCount = _parts.Count;
        if (length <= existingLength)
        {
            long cumulative = 0;
            for (int i = 0; i < _parts.Count; i++)
            {
                cumulative += _parts[i].Size;
                if (length <= cumulative)
                {
                    partCount = i + 1;
                    break;
                }
            }
        }
        else
        {
            long cumulative = existingLength;
            while (cumulative < length)
            {
                cumulative = checked(cumulative + capacity);
                partCount++;
            }
        }
        var result = new List<(int Offset, int Length)>(partCount);
        int offset = 0;
        for (int i = 0; i < partCount; i++)
        {
            int remaining = length - offset;
            int outstanding = partCount - i;
            long size = i < _parts.Count - 1 ? _parts[i].Size : capacity;
            if (outstanding > 1 && remaining - size < outstanding - 1)
            {
                size = remaining / outstanding;
                if (size >= 8) size &= ~7L;
            }
            size = Math.Max(1, size);
            int count = checked((int)Math.Min(remaining - (outstanding - 1), size));
            result.Add((offset, count));
            offset = checked(offset + count);
        }

        return result;
    }

    public async Task<TransactionResult> CommitAsync(
        IReadOnlyList<AssetEditCommand> commands, string outputFirstPart, AssetEditTransactionOptions options,
        bool inPlace, UnityFsCompressionMode? compression = null, AssetEditCapabilityRegistry? registry = null,
        Action<EditRoundTripVerificationReport>? onVerified = null, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var patch = Build(commands, compression, registry);
        return await WriteAsync(patch, commands, outputFirstPart, options, inPlace, onVerified, cancellationToken).ConfigureAwait(false);
    }

    internal Task<TransactionResult> WriteAsync(ContainerPatchResult patch, IReadOnlyList<AssetEditCommand> commands,
        string outputFirstPart, AssetEditTransactionOptions options, bool inPlace,
        Action<EditRoundTripVerificationReport>? onVerified, CancellationToken cancellationToken)
    {
        string stem = BasePath(outputFirstPart);
        if (!PartPath(stem, 0).Equals(Path.GetFullPath(outputFirstPart), SafePathValidator.PathComparison))
            throw new InvalidDataException("The destination must name fragment .split0.");
        if (inPlace != FirstPart.Equals(Path.GetFullPath(outputFirstPart), SafePathValidator.PathComparison))
            throw new InvalidOperationException("Split archive destination does not match the requested write mode.");
        string destination = Path.GetDirectoryName(stem)!;
        if (!inPlace && Directory.Exists(destination) && Discover(stem).Length != 0)
            throw new IOException("Destination split archive already exists.");
        if (File.Exists(stem))
            throw new IOException($"The merged sibling '{stem}' would shadow the updated fragments.");
        var operations = new List<FileEditOperation>();
        var created = new HashSet<int>();
        var partitions = Partition(patch.ContainerBytes.Length);
        foreach (var (offset, length) in partitions)
        {
            int i = operations.Count;
            var existing = inPlace && i < _parts.Count ? _parts[i] : null;
            if (existing == null) created.Add(i);
            operations.Add(FileEditOperation.FromStreamFactory(PartPath(stem, i),
                _ => Task.FromResult<Stream>(new MemoryStream(patch.ContainerBytes, offset, length, writable: false)),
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

        string digest = Convert.ToHexString(SHA256.HashData(patch.ContainerBytes));
        var expected = commands.DistinctBy(c => (c.Target.SerializedFileName, c.Target.PathId))
            .Select(c => new EditedObjectExpectation { PathId = c.Target.PathId, ExpectedClassId = c.Target.ClassId,
                SerializedFileName = c.Target.SerializedFileName }).ToArray();

        StagedFileVerificationResult Verify(UnitySplitArchive candidate)
        {
            if (candidate.PartCount != count || candidate.Sha256 != digest)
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

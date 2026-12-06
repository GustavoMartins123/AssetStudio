#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

namespace AssetStudio.SceneExport.Recovery;

/// <summary>
/// Represents a single file planned for deterministic recovery emission.
/// </summary>
public sealed record RecoveryPlannedArtifact(
    string RelativePath,
    string Content,
    string Sha256,
    string ArtifactKind);

/// <summary>
/// Complete in-memory preview plan for Unity project recovery stubs and manifest.
/// Produced with zero filesystem writes.
/// </summary>
public sealed record ProjectRecoveryPreviewPlan(
    string UnityVersion,
    string ManifestRelativePath,
    IReadOnlyList<MonoBehaviourStubResult> Stubs,
    ProjectRecoveryManifestDocument Manifest,
    IReadOnlyList<RecoveryPlannedArtifact> PlannedArtifacts,
    long TotalPlannedBytes);

/// <summary>
/// Summary returned after writing a recovery plan to disk.
/// </summary>
public sealed record ProjectRecoveryWriteResult(
    string OutputRoot,
    string ManifestFullPath,
    IReadOnlyList<string> WrittenRelativePaths,
    int WrittenFileCount,
    long TotalBytesWritten,
    ProjectRecoveryManifestDocument Manifest);

/// <summary>
/// Deterministic planner and safe disk writer for MonoBehaviour structural stubs
/// and the formal project recovery manifest.
/// </summary>
public static class ProjectRecoveryBuilder
{
    public const string DefaultManifestRelativePath = "RecoveryManifest.json";

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    /// <summary>
    /// Builds a complete in-memory recovery preview plan (generated C# stubs, .cs.meta files,
    /// and RecoveryManifest.json) without writing anything to disk.
    /// </summary>
    public static ProjectRecoveryPreviewPlan BuildPreviewPlan(
        string? unityVersion,
        IEnumerable<MonoBehaviourStubSchema>? stubSchemas,
        IEnumerable<RecoveryManifestEntry>? additionalEntries = null,
        string manifestRelativePath = DefaultManifestRelativePath)
    {
        string normalizedManifestPath = SafePathValidator.NormalizeRelativePath(manifestRelativePath);

        var stubs = new List<MonoBehaviourStubResult>();
        var artifacts = new List<RecoveryPlannedArtifact>();
        var manifestEntries = new List<RecoveryManifestEntry>();
        var diagnostics = new List<string>();
        var reservedRelativePaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            normalizedManifestPath
        };

        if (additionalEntries != null)
        {
            foreach (var entry in additionalEntries)
            {
                if (entry != null)
                {
                    manifestEntries.Add(entry);
                }
            }
        }

        // Order schemas deterministically before generating paths so duplicate resolution is stable.
        var orderedSchemas = (stubSchemas ?? Array.Empty<MonoBehaviourStubSchema>())
            .Where(s => s != null)
            .OrderBy(s => UnityProjectGuidUtility.NormalizeAssemblyShortName(s.AssemblyName), StringComparer.Ordinal)
            .ThenBy(s => s.NamespaceName ?? string.Empty, StringComparer.Ordinal)
            .ThenBy(s => s.ClassName ?? string.Empty, StringComparer.Ordinal)
            .ToList();

        foreach (var schema in orderedSchemas)
        {
            var stub = MonoBehaviourStubGenerator.GeneratePreview(schema);
            string uniqueCsPath = ReserveUniqueRelativePath(stub.RelativeAssetPath, reservedRelativePaths);
            string uniqueMetaPath = uniqueCsPath + ".meta";
            reservedRelativePaths.Add(uniqueMetaPath);

            if (!string.Equals(uniqueCsPath, stub.RelativeAssetPath, StringComparison.Ordinal))
            {
                diagnostics.Add($"Disambiguated duplicate stub path '{stub.RelativeAssetPath}' to '{uniqueCsPath}'.");
                stub = stub with
                {
                    RelativeAssetPath = uniqueCsPath,
                    MetaRelativeAssetPath = uniqueMetaPath,
                    FileName = Path.GetFileName(uniqueCsPath)
                };
            }

            stubs.Add(stub);

            string csSha256 = ComputeUtf8Sha256Hex(stub.CSharpSource);
            string metaSha256 = ComputeUtf8Sha256Hex(stub.MetaFileContent);

            artifacts.Add(new RecoveryPlannedArtifact(
                RelativePath: uniqueCsPath,
                Content: stub.CSharpSource,
                Sha256: csSha256,
                ArtifactKind: "MonoBehaviourStub"));

            artifacts.Add(new RecoveryPlannedArtifact(
                RelativePath: uniqueMetaPath,
                Content: stub.MetaFileContent,
                Sha256: metaSha256,
                ArtifactKind: "MonoScriptMeta"));

            string reason = stub.FallbackFieldCount > 0
                ? $"Generated compilable MonoBehaviour structural stub ({stub.FieldCount} fields, {stub.FallbackFieldCount} fallback fields)."
                : $"Generated compilable MonoBehaviour structural stub ({stub.FieldCount} fields).";

            manifestEntries.Add(new RecoveryManifestEntry(
                AssetName: stub.ClassName,
                OriginalType: "MonoBehaviour",
                SourceFile: stub.AssemblyName,
                PathId: 0,
                DeterministicGuid: stub.DeterministicGuid,
                OutputRelativePath: uniqueCsPath,
                Status: RecoveryAssetStatus.Placeholder,
                PlaceholderKind: RecoveryPlaceholderKind.MissingScriptStub,
                Reason: reason,
                HasPreview: true,
                Sha256: csSha256));
        }

        var manifest = ProjectRecoveryManifestDocument.Create(
            unityVersion: unityVersion,
            entries: manifestEntries,
            additionalDiagnostics: diagnostics);

        string manifestJson = manifest.ToDeterministicJson();
        string manifestSha256 = ComputeUtf8Sha256Hex(manifestJson);

        artifacts.Add(new RecoveryPlannedArtifact(
            RelativePath: normalizedManifestPath,
            Content: manifestJson,
            Sha256: manifestSha256,
            ArtifactKind: "RecoveryManifest"));

        var orderedArtifacts = artifacts
            .OrderBy(a => a.RelativePath, StringComparer.Ordinal)
            .ToList();

        long totalBytes = 0;
        foreach (var artifact in orderedArtifacts)
        {
            totalBytes += Utf8NoBom.GetByteCount(artifact.Content);
        }

        return new ProjectRecoveryPreviewPlan(
            UnityVersion: manifest.UnityVersion,
            ManifestRelativePath: normalizedManifestPath,
            Stubs: stubs,
            Manifest: manifest,
            PlannedArtifacts: orderedArtifacts,
            TotalPlannedBytes: totalBytes);
    }

    /// <summary>
    /// Writes all planned recovery artifacts (.cs stubs, .cs.meta files, and RecoveryManifest.json)
    /// in deterministic order under <paramref name="outputRootDirectory"/> using SafePathValidator.
    /// </summary>
    public static ProjectRecoveryWriteResult WriteRecoveryArtifacts(
        ProjectRecoveryPreviewPlan plan,
        string outputRootDirectory)
    {
        ArgumentNullException.ThrowIfNull(plan);

        if (string.IsNullOrWhiteSpace(outputRootDirectory))
        {
            throw new ArgumentException("Output root directory is required.", nameof(outputRootDirectory));
        }

        string fullRoot = Path.GetFullPath(outputRootDirectory);
        Directory.CreateDirectory(fullRoot);

        var writtenRelativePaths = new List<string>(plan.PlannedArtifacts.Count);
        long totalBytesWritten = 0;
        string manifestFullPath = string.Empty;

        foreach (var artifact in plan.PlannedArtifacts)
        {
            string destinationPath = SafePathValidator.ResolveSafeOutputPath(
                fullRoot,
                artifact.RelativePath,
                validateNoSymlinkEscape: true);

            string? parentDir = Path.GetDirectoryName(destinationPath);
            if (!string.IsNullOrEmpty(parentDir))
            {
                SafePathValidator.ValidateTargetWithinRoot(fullRoot, parentDir, allowEqualToRoot: true);
                Directory.CreateDirectory(parentDir);
            }

            SafePathValidator.ValidateWritableOutputFilePath(destinationPath);

            byte[] payload = Utf8NoBom.GetBytes(artifact.Content);
            File.WriteAllBytes(destinationPath, payload);

            writtenRelativePaths.Add(artifact.RelativePath);
            totalBytesWritten += payload.Length;

            if (string.Equals(artifact.RelativePath, plan.ManifestRelativePath, StringComparison.Ordinal))
            {
                manifestFullPath = destinationPath;
            }
        }

        if (string.IsNullOrEmpty(manifestFullPath))
        {
            manifestFullPath = SafePathValidator.ResolveSafeOutputPath(
                fullRoot,
                plan.ManifestRelativePath,
                validateNoSymlinkEscape: true);
        }

        return new ProjectRecoveryWriteResult(
            OutputRoot: fullRoot,
            ManifestFullPath: manifestFullPath,
            WrittenRelativePaths: writtenRelativePaths,
            WrittenFileCount: writtenRelativePaths.Count,
            TotalBytesWritten: totalBytesWritten,
            Manifest: plan.Manifest);
    }

    internal static string ComputeUtf8Sha256Hex(string content)
    {
        byte[] bytes = Utf8NoBom.GetBytes(content ?? string.Empty);
        Span<byte> hash = stackalloc byte[32];
        SHA256.HashData(bytes, hash);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    private static string ReserveUniqueRelativePath(string relativePath, HashSet<string> reservedPaths)
    {
        string normalized = SafePathValidator.NormalizeRelativePath(relativePath);
        if (reservedPaths.Add(normalized))
        {
            return normalized;
        }

        int lastSlash = normalized.LastIndexOf('/');
        string dirPart = lastSlash >= 0 ? normalized.Substring(0, lastSlash + 1) : string.Empty;
        string fileName = lastSlash >= 0 ? normalized.Substring(lastSlash + 1) : normalized;
        string ext = Path.GetExtension(fileName);
        string stem = ext.Length > 0 && fileName.Length > ext.Length
            ? fileName.Substring(0, fileName.Length - ext.Length)
            : fileName;

        for (int suffix = 2; suffix < int.MaxValue; suffix++)
        {
            string candidate = SafePathValidator.NormalizeRelativePath($"{dirPart}{stem}_{suffix}{ext}");
            if (reservedPaths.Add(candidate))
            {
                return candidate;
            }
        }

        throw new IOException($"Could not reserve unique recovery path for '{relativePath}'.");
    }
}

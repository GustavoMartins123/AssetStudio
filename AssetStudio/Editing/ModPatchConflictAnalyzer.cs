#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;

namespace AssetStudio.Editing;

public sealed record ModTargetProjectInfo(
    string TargetRootDirectory,
    string? UnityVersion = null,
    IReadOnlyCollection<string>? InstalledPackageIds = null,
    IReadOnlyDictionary<string, string>? InstalledPackageVersions = null);

public enum ModPatchCompatibilityIssueKind
{
    TargetDirectoryMissing,
    TargetUnityVersionUnknown,
    TargetUnityVersionInvalid,
    UnityVersionBelowMinimum,
    UnityVersionAboveMaximum,
    UnityVersionNotInExactList,
    MissingRequiredTargetFile,
    MissingOverrideTargetFile,
    OriginalHashMismatch,
    AlreadyApplied,
    UnexpectedExistingFileOnAdd,
    MissingDependency,
    DependencyVersionMismatch,
    IncompatiblePackageInstalled,
    InvalidPath
}

public sealed record ModPatchCompatibilityIssue(
    ModPatchCompatibilityIssueKind Kind,
    string Message,
    string? RelativePath = null,
    string? RelatedPackageId = null,
    string? ExpectedValue = null,
    string? ActualValue = null);

public sealed record ModTargetCompatibilityResult(
    string PackageId,
    string PackageVersion,
    bool IsCompatible,
    IReadOnlyList<ModPatchCompatibilityIssue> Issues);

public enum ModPatchConflictKind
{
    BinaryFileOverlap,
    BinaryVsStructuredOverlap,
    SameObjectWholeEditOverlap,
    SameObjectFieldOverlap,
    IncompatiblePackageDeclared,
    MissingDependency,
    DependencyVersionMismatch,
    CircularDependency,
    DuplicatePackageId
}

public sealed record ModPatchConflictItem(
    ModPatchConflictKind Kind,
    IReadOnlyList<string> PackageIds,
    string Message,
    string? RelativePath = null,
    string? TargetSerializedFileName = null,
    long? TargetPathId = null,
    string? FieldPath = null,
    string? RelatedPackageId = null);

public sealed record ModPatchMergeableOverlap(
    string RelativePath,
    IReadOnlyList<string> PackageIds,
    IReadOnlyList<ModPatchStructuredEditTarget> StructuredEdits,
    string Reason);

public sealed record ModPatchConflictReport(
    bool HasConflicts,
    IReadOnlyList<ModPatchConflictItem> Conflicts,
    IReadOnlyList<ModPatchMergeableOverlap> MergeableStructuredOverlaps)
{
    public bool IsCompatible => !HasConflicts;
}

/// <summary>
/// Evaluates mod patch compatibility against target projects (Unity version ranges, required files,
/// target file hashes, dependencies, and incompatible package declarations) and classifies
/// multi-package conflicts down to object PathID and field-path granularity.
/// </summary>
public static class ModPatchConflictAnalyzer
{
    /// <summary>
    /// Compares two Unity version strings numerically (for example, <c>5.6.7f1</c> &lt; <c>2022.3.62f3</c>
    /// &lt; <c>6000.0.85f2</c> &lt; <c>6000.5.10f1</c>).
    /// </summary>
    public static int CompareUnityVersions(string leftUnityVersion, string rightUnityVersion)
    {
        if (!TryCompareUnityVersions(leftUnityVersion, rightUnityVersion, out int comparison))
        {
            throw new InvalidDataException($"Cannot compare invalid Unity versions '{leftUnityVersion}' and '{rightUnityVersion}'.");
        }
        return comparison;
    }

    /// <summary>
    /// Attempts to compare two Unity version strings numerically.
    /// </summary>
    public static bool TryCompareUnityVersions(string? leftUnityVersion, string? rightUnityVersion, out int comparison)
    {
        comparison = 0;
        if (!UnityVersionKey.TryParse(leftUnityVersion, out var left)
            || !UnityVersionKey.TryParse(rightUnityVersion, out var right))
        {
            return false;
        }

        comparison = left.CompareTo(right);
        return true;
    }

    /// <summary>
    /// Compares two package version strings numerically by dot-separated segments with prerelease awareness.
    /// </summary>
    public static int ComparePackageVersions(string leftVersion, string rightVersion)
    {
        string left = (leftVersion ?? string.Empty).Trim();
        string right = (rightVersion ?? string.Empty).Trim();

        SplitVersionCoreAndPrerelease(left, out string leftCore, out string? leftPre);
        SplitVersionCoreAndPrerelease(right, out string rightCore, out string? rightPre);

        string[] leftParts = leftCore.Split('.', StringSplitOptions.RemoveEmptyEntries);
        string[] rightParts = rightCore.Split('.', StringSplitOptions.RemoveEmptyEntries);
        int maxLen = Math.Max(leftParts.Length, rightParts.Length);

        for (int i = 0; i < maxLen; i++)
        {
            string lp = i < leftParts.Length ? leftParts[i] : "0";
            string rp = i < rightParts.Length ? rightParts[i] : "0";

            bool lNum = long.TryParse(lp, NumberStyles.None, CultureInfo.InvariantCulture, out long lv);
            bool rNum = long.TryParse(rp, NumberStyles.None, CultureInfo.InvariantCulture, out long rv);

            int cmp = (lNum, rNum) switch
            {
                (true, true) => lv.CompareTo(rv),
                _ => StringComparer.OrdinalIgnoreCase.Compare(lp, rp)
            };

            if (cmp != 0)
            {
                return cmp;
            }
        }

        // Release version (no prerelease tag) sorts after prerelease (e.g. 1.0.0-alpha < 1.0.0)
        if (leftPre == null && rightPre == null)
        {
            return 0;
        }
        if (leftPre == null)
        {
            return 1;
        }
        if (rightPre == null)
        {
            return -1;
        }

        return StringComparer.OrdinalIgnoreCase.Compare(leftPre, rightPre);
    }

    /// <summary>
    /// Determines whether two field paths on the same object overlap (either whole-object edit,
    /// identical field path, or ancestor/descendant field path such as <c>m_LocalPosition</c> and <c>m_LocalPosition.x</c>).
    /// Distinct sibling fields such as <c>m_LocalPosition.x</c> and <c>m_LocalPosition.y</c> return <c>false</c>.
    /// </summary>
    public static bool AreFieldPathsConflicting(string? fieldPathA, string? fieldPathB)
    {
        if (string.IsNullOrWhiteSpace(fieldPathA) || string.IsNullOrWhiteSpace(fieldPathB))
        {
            return true;
        }

        string a = fieldPathA.Trim();
        string b = fieldPathB.Trim();

        if (string.Equals(a, b, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return IsHierarchicalFieldPrefix(a, b) || IsHierarchicalFieldPrefix(b, a);
    }

    /// <summary>
    /// Validates a mod patch manifest against a target project without modifying any files on disk.
    /// Checks Unity version compatibility, required target files, expected original SHA-256 hashes,
    /// package dependencies, and incompatible package declarations.
    /// </summary>
    public static ModTargetCompatibilityResult ValidateCompatibility(
        ModPatchManifest manifest,
        ModTargetProjectInfo targetProject)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        ArgumentNullException.ThrowIfNull(targetProject);

        var issues = new List<ModPatchCompatibilityIssue>();

        string? fullTargetRoot = null;
        if (string.IsNullOrWhiteSpace(targetProject.TargetRootDirectory))
        {
            issues.Add(new ModPatchCompatibilityIssue(
                ModPatchCompatibilityIssueKind.TargetDirectoryMissing,
                "Target root directory path is empty."));
        }
        else
        {
            fullTargetRoot = Path.GetFullPath(targetProject.TargetRootDirectory);
            if (!Directory.Exists(fullTargetRoot))
            {
                issues.Add(new ModPatchCompatibilityIssue(
                    ModPatchCompatibilityIssueKind.TargetDirectoryMissing,
                    $"Target project directory not found: '{fullTargetRoot}'."));
                fullTargetRoot = null;
            }
        }

        ModPatchTargetCompatibility? compat = manifest.TargetCompatibility;
        if (compat != null)
        {
            ValidateUnityVersionCompatibility(compat, targetProject.UnityVersion, issues);
            ValidateRequiredTargetFiles(compat, fullTargetRoot, issues);
            ValidateTargetDependenciesAndIncompatibilities(compat, targetProject, issues);
        }

        if (fullTargetRoot != null)
        {
            foreach (var entry in manifest.Entries)
            {
                ValidateEntryAgainstTargetDirectory(entry, fullTargetRoot, issues);
            }
        }

        return new ModTargetCompatibilityResult(
            PackageId: manifest.Id,
            PackageVersion: manifest.Version,
            IsCompatible: issues.Count == 0,
            Issues: issues.AsReadOnly());
    }

    /// <summary>
    /// Analyzes a set of mod patch manifests and classifies every file-level, object-level,
    /// field-level, compatibility, and dependency conflict across packages. Non-overlapping structured
    /// edits targeting different PathIDs, serialized files, or non-conflicting field paths inside the
    /// same container file are explicitly classified as compatible and mergeable.
    /// </summary>
    public static ModPatchConflictReport DetectConflicts(
        IReadOnlyList<ModPatchManifest> packages,
        IReadOnlyCollection<string>? alreadyInstalledPackageIds = null,
        IReadOnlyDictionary<string, string>? alreadyInstalledPackageVersions = null)
    {
        ArgumentNullException.ThrowIfNull(packages);
        if (packages.Count == 0)
        {
            return new ModPatchConflictReport(
                HasConflicts: false,
                Conflicts: Array.Empty<ModPatchConflictItem>(),
                MergeableStructuredOverlaps: Array.Empty<ModPatchMergeableOverlap>());
        }

        var conflicts = new List<ModPatchConflictItem>();
        var mergeable = new List<ModPatchMergeableOverlap>();

        // 1. Check duplicate package IDs and build available package lookup
        var packageVersionsById = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var seenPackageIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var duplicateIdsReported = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (alreadyInstalledPackageIds != null)
        {
            foreach (string id in alreadyInstalledPackageIds)
            {
                if (!string.IsNullOrWhiteSpace(id))
                {
                    packageVersionsById.TryAdd(id.Trim(), string.Empty);
                }
            }
        }

        if (alreadyInstalledPackageVersions != null)
        {
            foreach (var kvp in alreadyInstalledPackageVersions)
            {
                if (!string.IsNullOrWhiteSpace(kvp.Key))
                {
                    packageVersionsById[kvp.Key.Trim()] = kvp.Value ?? string.Empty;
                }
            }
        }

        foreach (var pkg in packages)
        {
            if (pkg == null)
            {
                throw new ArgumentException("Package manifest list cannot contain a null manifest.", nameof(packages));
            }

            if (!seenPackageIds.Add(pkg.Id))
            {
                if (duplicateIdsReported.Add(pkg.Id))
                {
                    conflicts.Add(new ModPatchConflictItem(
                        Kind: ModPatchConflictKind.DuplicatePackageId,
                        PackageIds: new[] { pkg.Id, pkg.Id },
                        Message: $"Multiple packages declare the same package ID '{pkg.Id}'."));
                }
            }

            packageVersionsById[pkg.Id] = pkg.Version;
        }

        // 2. Check declared incompatibilities, missing dependencies, and version ranges
        var reportedIncompatPairs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var packagesById = new Dictionary<string, ModPatchManifest>(StringComparer.OrdinalIgnoreCase);
        foreach (var pkg in packages)
        {
            packagesById.TryAdd(pkg.Id, pkg);
        }

        foreach (var pkg in packages)
        {
            var compat = pkg.TargetCompatibility;
            if (compat == null)
            {
                continue;
            }

            if (compat.IncompatiblePackageIds != null)
            {
                foreach (string incompatId in compat.IncompatiblePackageIds)
                {
                    if (string.IsNullOrWhiteSpace(incompatId))
                    {
                        continue;
                    }

                    string trimmedIncompat = incompatId.Trim();
                    if (string.Equals(trimmedIncompat, pkg.Id, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    if (packageVersionsById.ContainsKey(trimmedIncompat))
                    {
                        string pairKey = CanonicalPairKey(pkg.Id, trimmedIncompat);
                        if (reportedIncompatPairs.Add(pairKey))
                        {
                            string[] pairIds = new[] { pkg.Id, trimmedIncompat }
                                .OrderBy(static s => s, StringComparer.OrdinalIgnoreCase)
                                .ToArray();
                            conflicts.Add(new ModPatchConflictItem(
                                Kind: ModPatchConflictKind.IncompatiblePackageDeclared,
                                PackageIds: pairIds,
                                Message: $"Package '{pkg.Id}' declares incompatibility with '{trimmedIncompat}'.",
                                RelatedPackageId: trimmedIncompat));
                        }
                    }
                }
            }

            if (compat.PackageDependencies != null)
            {
                foreach (var dep in compat.PackageDependencies)
                {
                    if (dep == null || string.IsNullOrWhiteSpace(dep.PackageId))
                    {
                        continue;
                    }

                    string depId = dep.PackageId.Trim();
                    if (!packageVersionsById.TryGetValue(depId, out string? actualVersion))
                    {
                        if (!dep.Optional)
                        {
                            conflicts.Add(new ModPatchConflictItem(
                                Kind: ModPatchConflictKind.MissingDependency,
                                PackageIds: new[] { pkg.Id },
                                Message: $"Package '{pkg.Id}' requires missing dependency '{depId}'.",
                                RelatedPackageId: depId));
                        }
                        continue;
                    }

                    if (!string.IsNullOrWhiteSpace(actualVersion))
                    {
                        if (!string.IsNullOrWhiteSpace(dep.MinVersion)
                            && ComparePackageVersions(actualVersion, dep.MinVersion) < 0)
                        {
                            conflicts.Add(new ModPatchConflictItem(
                                Kind: ModPatchConflictKind.DependencyVersionMismatch,
                                PackageIds: new[] { pkg.Id, depId },
                                Message: $"Package '{pkg.Id}' requires '{depId}' >= {dep.MinVersion}, but found version {actualVersion}.",
                                RelatedPackageId: depId));
                        }
                        else if (!string.IsNullOrWhiteSpace(dep.MaxVersion)
                            && ComparePackageVersions(actualVersion, dep.MaxVersion) > 0)
                        {
                            conflicts.Add(new ModPatchConflictItem(
                                Kind: ModPatchConflictKind.DependencyVersionMismatch,
                                PackageIds: new[] { pkg.Id, depId },
                                Message: $"Package '{pkg.Id}' requires '{depId}' <= {dep.MaxVersion}, but found version {actualVersion}.",
                                RelatedPackageId: depId));
                        }
                    }
                }
            }
        }

        // 3. Detect circular dependencies across all packages
        DetectCircularDependencies(packages, conflicts);

        // 4. Group entries by target file relative path and classify pairwise overlaps
        var byFile = new Dictionary<string, (string CanonicalPath, List<(ModPatchManifest Package, ModPatchFileEntry Entry)> Items)>(
            StringComparer.OrdinalIgnoreCase);

        foreach (var pkg in packages)
        {
            foreach (var entry in pkg.Entries)
            {
                if (!byFile.TryGetValue(entry.RelativePath, out var bucket))
                {
                    bucket = (entry.RelativePath, new List<(ModPatchManifest, ModPatchFileEntry)>());
                    byFile[entry.RelativePath] = bucket;
                }
                bucket.Items.Add((pkg, entry));
            }
        }

        foreach (var bucket in byFile.Values.OrderBy(static b => b.CanonicalPath, StringComparer.Ordinal))
        {
            if (bucket.Items.Count < 2)
            {
                continue;
            }

            bool anyFileConflict = false;
            bool allStructured = bucket.Items.All(static item => item.Entry.OperationKind == ModPatchOperationKind.StructuredAssetEdit);

            for (int i = 0; i < bucket.Items.Count; i++)
            {
                for (int j = i + 1; j < bucket.Items.Count; j++)
                {
                    var left = bucket.Items[i];
                    var right = bucket.Items[j];

                    if (ClassifyEntryPairOverlap(bucket.CanonicalPath, left.Package, left.Entry, right.Package, right.Entry, conflicts))
                    {
                        anyFileConflict = true;
                    }
                }
            }

            if (allStructured && !anyFileConflict)
            {
                var allEdits = bucket.Items
                    .SelectMany(static item => item.Entry.GetEffectiveStructuredEdits())
                    .ToArray();
                var participatingIds = bucket.Items
                    .Select(static item => item.Package.Id)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .OrderBy(static id => id, StringComparer.OrdinalIgnoreCase)
                    .ToArray();

                bool sharesAnyPathId = allEdits
                    .GroupBy(static e => (SerializedFile: e.TargetSerializedFileName ?? string.Empty, e.TargetPathId))
                    .Any(static g => g.Count() > 1);

                string reason = sharesAnyPathId
                    ? $"Packages ({string.Join(", ", participatingIds)}) apply non-overlapping field-level structured edits inside '{bucket.CanonicalPath}' and are compatible/mergeable."
                    : $"Packages ({string.Join(", ", participatingIds)}) apply structured edits to distinct asset objects inside '{bucket.CanonicalPath}' and are compatible/mergeable.";

                mergeable.Add(new ModPatchMergeableOverlap(
                    RelativePath: bucket.CanonicalPath,
                    PackageIds: participatingIds,
                    StructuredEdits: allEdits,
                    Reason: reason));
            }
        }

        return new ModPatchConflictReport(
            HasConflicts: conflicts.Count > 0,
            Conflicts: conflicts.AsReadOnly(),
            MergeableStructuredOverlaps: mergeable.AsReadOnly());
    }

    /// <summary>
    /// Attempts to read-only probe the Unity version of a target directory from candidate bundle/asset files
    /// or standard Unity player metadata files without modifying anything on disk.
    /// </summary>
    public static string? TryDetectTargetUnityVersion(
        string targetDirectory,
        IReadOnlyList<string>? candidateRelativePaths = null)
    {
        if (string.IsNullOrWhiteSpace(targetDirectory))
        {
            return null;
        }

        string fullRoot;
        try
        {
            fullRoot = Path.GetFullPath(targetDirectory);
        }
        catch
        {
            return null;
        }

        if (!Directory.Exists(fullRoot))
        {
            return null;
        }

        var filesToProbe = new List<string>();
        var seen = new HashSet<string>(SafePathValidator.PathComparer);

        void AddIfExists(string candidatePath)
        {
            if (filesToProbe.Count >= 8)
            {
                return;
            }
            if (File.Exists(candidatePath) && seen.Add(candidatePath))
            {
                filesToProbe.Add(candidatePath);
            }
        }

        if (candidateRelativePaths != null)
        {
            foreach (string rel in candidateRelativePaths)
            {
                if (SafePathValidator.TryResolveSafeOutputPath(fullRoot, rel, out string resolved, out _))
                {
                    AddIfExists(resolved);
                }
            }
        }

        try
        {
            foreach (string file in Directory.EnumerateFiles(fullRoot, "globalgamemanagers", SearchOption.AllDirectories).Take(2))
            {
                AddIfExists(file);
            }
            foreach (string file in Directory.EnumerateFiles(fullRoot, "*.assets", SearchOption.AllDirectories).Take(2))
            {
                AddIfExists(file);
            }
        }
        catch
        {
            // Best-effort read-only probe
        }

        foreach (string probeFile in filesToProbe)
        {
            try
            {
                using var assetsManager = new AssetsManager();
                assetsManager.LoadFiles(probeFile);
                foreach (var sf in assetsManager.assetsFileList)
                {
                    if (!string.IsNullOrWhiteSpace(sf.unityVersion)
                        && !string.Equals(sf.unityVersion, "0.0.0", StringComparison.Ordinal)
                        && UnityVersionKey.TryParse(sf.unityVersion, out _))
                    {
                        return sf.unityVersion;
                    }
                }
            }
            catch
            {
                // Ignore non-Unity files during best-effort version detection
            }
        }

        return null;
    }

    private static bool ClassifyEntryPairOverlap(
        string canonicalPath,
        ModPatchManifest leftPkg,
        ModPatchFileEntry leftEntry,
        ModPatchManifest rightPkg,
        ModPatchFileEntry rightEntry,
        List<ModPatchConflictItem> conflicts)
    {
        bool leftBinary = leftEntry.OperationKind == ModPatchOperationKind.BinaryFileReplacement;
        bool rightBinary = rightEntry.OperationKind == ModPatchOperationKind.BinaryFileReplacement;

        if (leftBinary && rightBinary)
        {
            conflicts.Add(new ModPatchConflictItem(
                Kind: ModPatchConflictKind.BinaryFileOverlap,
                PackageIds: new[] { leftPkg.Id, rightPkg.Id },
                Message: $"Packages '{leftPkg.Id}' and '{rightPkg.Id}' both perform binary file replacements on '{canonicalPath}'.",
                RelativePath: canonicalPath));
            return true;
        }

        if (leftBinary || rightBinary)
        {
            string binaryPkg = leftBinary ? leftPkg.Id : rightPkg.Id;
            string structuredPkg = leftBinary ? rightPkg.Id : leftPkg.Id;
            conflicts.Add(new ModPatchConflictItem(
                Kind: ModPatchConflictKind.BinaryVsStructuredOverlap,
                PackageIds: new[] { leftPkg.Id, rightPkg.Id },
                Message: $"Package '{binaryPkg}' performs a full binary replacement of '{canonicalPath}' while '{structuredPkg}' applies structured asset edit(s) inside it.",
                RelativePath: canonicalPath));
            return true;
        }

        // Both entries are StructuredAssetEdit on the same container file: compare edit targets
        var leftEdits = leftEntry.GetEffectiveStructuredEdits();
        var rightEdits = rightEntry.GetEffectiveStructuredEdits();
        bool foundConflict = false;

        foreach (var le in leftEdits)
        {
            foreach (var re in rightEdits)
            {
                if (!AreSerializedFileNamesMatching(le.TargetSerializedFileName, re.TargetSerializedFileName))
                {
                    continue;
                }

                if (le.TargetPathId != re.TargetPathId)
                {
                    continue;
                }

                bool leftWhole = string.IsNullOrWhiteSpace(le.FieldPath);
                bool rightWhole = string.IsNullOrWhiteSpace(re.FieldPath);
                string? effectiveSerializedFile = le.TargetSerializedFileName ?? re.TargetSerializedFileName;

                if (leftWhole || rightWhole)
                {
                    conflicts.Add(new ModPatchConflictItem(
                        Kind: ModPatchConflictKind.SameObjectWholeEditOverlap,
                        PackageIds: new[] { leftPkg.Id, rightPkg.Id },
                        Message: $"Packages '{leftPkg.Id}' and '{rightPkg.Id}' conflict on whole-object structured edit of '{canonicalPath}' ({effectiveSerializedFile ?? "<default>"}, PathID={le.TargetPathId}).",
                        RelativePath: canonicalPath,
                        TargetSerializedFileName: effectiveSerializedFile,
                        TargetPathId: le.TargetPathId,
                        FieldPath: leftWhole && rightWhole ? null : (le.FieldPath ?? re.FieldPath)));
                    foundConflict = true;
                }
                else if (AreFieldPathsConflicting(le.FieldPath, re.FieldPath))
                {
                    string fieldDesc = string.Equals(le.FieldPath, re.FieldPath, StringComparison.OrdinalIgnoreCase)
                        ? le.FieldPath!
                        : $"{le.FieldPath} <-> {re.FieldPath}";
                    conflicts.Add(new ModPatchConflictItem(
                        Kind: ModPatchConflictKind.SameObjectFieldOverlap,
                        PackageIds: new[] { leftPkg.Id, rightPkg.Id },
                        Message: $"Packages '{leftPkg.Id}' and '{rightPkg.Id}' edit conflicting field path '{fieldDesc}' on '{canonicalPath}' ({effectiveSerializedFile ?? "<default>"}, PathID={le.TargetPathId}).",
                        RelativePath: canonicalPath,
                        TargetSerializedFileName: effectiveSerializedFile,
                        TargetPathId: le.TargetPathId,
                        FieldPath: le.FieldPath));
                    foundConflict = true;
                }
            }
        }

        return foundConflict;
    }

    private static bool AreSerializedFileNamesMatching(string? leftName, string? rightName)
    {
        bool leftEmpty = string.IsNullOrWhiteSpace(leftName);
        bool rightEmpty = string.IsNullOrWhiteSpace(rightName);
        if (leftEmpty || rightEmpty)
        {
            // Conservative match when one side omits SerializedFileName on the same container file
            return true;
        }

        return string.Equals(leftName!.Trim(), rightName!.Trim(), StringComparison.OrdinalIgnoreCase);
    }

    private static void DetectCircularDependencies(
        IReadOnlyList<ModPatchManifest> packages,
        List<ModPatchConflictItem> conflicts)
    {
        var adjacency = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var pkg in packages)
        {
            if (!adjacency.TryGetValue(pkg.Id, out var deps))
            {
                deps = new List<string>();
                adjacency[pkg.Id] = deps;
            }

            var pkgDeps = pkg.TargetCompatibility?.PackageDependencies;
            if (pkgDeps == null)
            {
                continue;
            }

            foreach (var dep in pkgDeps)
            {
                if (dep != null && !string.IsNullOrWhiteSpace(dep.PackageId))
                {
                    string target = dep.PackageId.Trim();
                    if (!deps.Contains(target, StringComparer.OrdinalIgnoreCase))
                    {
                        deps.Add(target);
                    }
                }
            }
        }

        var visitState = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase); // 0=unvisited, 1=visiting, 2=done
        var path = new List<string>();
        var reportedCycles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void Dfs(string node)
        {
            visitState[node] = 1;
            path.Add(node);

            if (adjacency.TryGetValue(node, out var neighbors))
            {
                foreach (string next in neighbors.OrderBy(static s => s, StringComparer.OrdinalIgnoreCase))
                {
                    if (!adjacency.ContainsKey(next))
                    {
                        continue;
                    }

                    int state = visitState.GetValueOrDefault(next, 0);
                    if (state == 1)
                    {
                        int cycleStart = path.FindIndex(p => string.Equals(p, next, StringComparison.OrdinalIgnoreCase));
                        if (cycleStart >= 0)
                        {
                            var cycleNodes = path.Skip(cycleStart).ToList();
                            string canonicalCycleKey = CanonicalCycleKey(cycleNodes);
                            if (reportedCycles.Add(canonicalCycleKey))
                            {
                                var displayChain = new List<string>(cycleNodes) { cycleNodes[0] };
                                conflicts.Add(new ModPatchConflictItem(
                                    Kind: ModPatchConflictKind.CircularDependency,
                                    PackageIds: cycleNodes.ToArray(),
                                    Message: $"Circular package dependency detected: {string.Join(" -> ", displayChain)}."));
                            }
                        }
                    }
                    else if (state == 0)
                    {
                        Dfs(next);
                    }
                }
            }

            path.RemoveAt(path.Count - 1);
            visitState[node] = 2;
        }

        foreach (string node in adjacency.Keys.OrderBy(static k => k, StringComparer.OrdinalIgnoreCase))
        {
            if (visitState.GetValueOrDefault(node, 0) == 0)
            {
                Dfs(node);
            }
        }
    }

    private static string CanonicalCycleKey(List<string> cycleNodes)
    {
        if (cycleNodes.Count == 0)
        {
            return string.Empty;
        }

        int minIdx = 0;
        for (int i = 1; i < cycleNodes.Count; i++)
        {
            if (StringComparer.OrdinalIgnoreCase.Compare(cycleNodes[i], cycleNodes[minIdx]) < 0)
            {
                minIdx = i;
            }
        }

        var rotated = new string[cycleNodes.Count];
        for (int i = 0; i < cycleNodes.Count; i++)
        {
            rotated[i] = cycleNodes[(minIdx + i) % cycleNodes.Count].ToLowerInvariant();
        }
        return string.Join("->", rotated);
    }

    private static void ValidateUnityVersionCompatibility(
        ModPatchTargetCompatibility compat,
        string? targetUnityVersion,
        List<ModPatchCompatibilityIssue> issues)
    {
        bool hasMin = !string.IsNullOrWhiteSpace(compat.MinUnityVersion);
        bool hasMax = !string.IsNullOrWhiteSpace(compat.MaxUnityVersion);
        bool hasExact = compat.ExactUnityVersions != null && compat.ExactUnityVersions.Count > 0;

        if (!hasMin && !hasMax && !hasExact)
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(targetUnityVersion))
        {
            issues.Add(new ModPatchCompatibilityIssue(
                ModPatchCompatibilityIssueKind.TargetUnityVersionUnknown,
                "Manifest declares Unity version compatibility constraints, but target project Unity version was not provided or detected."));
            return;
        }

        if (!UnityVersionKey.TryParse(targetUnityVersion, out var targetVer))
        {
            issues.Add(new ModPatchCompatibilityIssue(
                ModPatchCompatibilityIssueKind.TargetUnityVersionInvalid,
                $"Target project Unity version '{targetUnityVersion}' could not be parsed.",
                ActualValue: targetUnityVersion));
            return;
        }

        if (hasMin && UnityVersionKey.TryParseBound(compat.MinUnityVersion, isUpperBound: false, out var minVer))
        {
            if (targetVer < minVer)
            {
                issues.Add(new ModPatchCompatibilityIssue(
                    ModPatchCompatibilityIssueKind.UnityVersionBelowMinimum,
                    $"Target Unity version '{targetUnityVersion}' is older than minimum required '{compat.MinUnityVersion}'.",
                    ExpectedValue: $">= {compat.MinUnityVersion}",
                    ActualValue: targetUnityVersion));
            }
        }

        if (hasMax && UnityVersionKey.TryParseBound(compat.MaxUnityVersion, isUpperBound: true, out var maxVer))
        {
            if (targetVer > maxVer)
            {
                issues.Add(new ModPatchCompatibilityIssue(
                    ModPatchCompatibilityIssueKind.UnityVersionAboveMaximum,
                    $"Target Unity version '{targetUnityVersion}' is newer than maximum supported '{compat.MaxUnityVersion}'.",
                    ExpectedValue: $"<= {compat.MaxUnityVersion}",
                    ActualValue: targetUnityVersion));
            }
        }

        if (hasExact)
        {
            bool matchedAny = false;
            foreach (string exact in compat.ExactUnityVersions!)
            {
                if (UnityVersionKey.TryParseBound(exact, isUpperBound: false, out var lo)
                    && UnityVersionKey.TryParseBound(exact, isUpperBound: true, out var hi)
                    && targetVer >= lo && targetVer <= hi)
                {
                    matchedAny = true;
                    break;
                }
            }

            if (!matchedAny)
            {
                string allowed = string.Join(", ", compat.ExactUnityVersions!);
                issues.Add(new ModPatchCompatibilityIssue(
                    ModPatchCompatibilityIssueKind.UnityVersionNotInExactList,
                    $"Target Unity version '{targetUnityVersion}' does not match any allowed exact Unity version ({allowed}).",
                    ExpectedValue: allowed,
                    ActualValue: targetUnityVersion));
            }
        }
    }

    private static void ValidateRequiredTargetFiles(
        ModPatchTargetCompatibility compat,
        string? fullTargetRoot,
        List<ModPatchCompatibilityIssue> issues)
    {
        if (fullTargetRoot == null || compat.RequiredTargetFiles == null)
        {
            return;
        }

        foreach (string req in compat.RequiredTargetFiles)
        {
            if (!SafePathValidator.TryResolveSafeOutputPath(fullTargetRoot, req, out string resolved, out string? pathErr))
            {
                issues.Add(new ModPatchCompatibilityIssue(
                    ModPatchCompatibilityIssueKind.InvalidPath,
                    $"Required target file path '{req}' is unsafe: {pathErr}",
                    RelativePath: req));
                continue;
            }

            if (!File.Exists(resolved))
            {
                issues.Add(new ModPatchCompatibilityIssue(
                    ModPatchCompatibilityIssueKind.MissingRequiredTargetFile,
                    $"Required target file '{req}' does not exist in target project.",
                    RelativePath: req));
            }
        }
    }

    private static void ValidateTargetDependenciesAndIncompatibilities(
        ModPatchTargetCompatibility compat,
        ModTargetProjectInfo targetProject,
        List<ModPatchCompatibilityIssue> issues)
    {
        var installed = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (targetProject.InstalledPackageIds != null)
        {
            foreach (string id in targetProject.InstalledPackageIds)
            {
                if (!string.IsNullOrWhiteSpace(id))
                {
                    installed.TryAdd(id.Trim(), string.Empty);
                }
            }
        }

        if (targetProject.InstalledPackageVersions != null)
        {
            foreach (var kvp in targetProject.InstalledPackageVersions)
            {
                if (!string.IsNullOrWhiteSpace(kvp.Key))
                {
                    installed[kvp.Key.Trim()] = kvp.Value ?? string.Empty;
                }
            }
        }

        if (compat.PackageDependencies != null)
        {
            foreach (var dep in compat.PackageDependencies)
            {
                if (dep == null || string.IsNullOrWhiteSpace(dep.PackageId))
                {
                    continue;
                }

                string depId = dep.PackageId.Trim();
                if (!installed.TryGetValue(depId, out string? installedVersion))
                {
                    if (!dep.Optional)
                    {
                        issues.Add(new ModPatchCompatibilityIssue(
                            ModPatchCompatibilityIssueKind.MissingDependency,
                            $"Required package dependency '{depId}' is not installed in target project.",
                            RelatedPackageId: depId,
                            ExpectedValue: dep.MinVersion ?? dep.MaxVersion));
                    }
                    continue;
                }

                if (!string.IsNullOrWhiteSpace(installedVersion))
                {
                    if (!string.IsNullOrWhiteSpace(dep.MinVersion)
                        && ComparePackageVersions(installedVersion, dep.MinVersion) < 0)
                    {
                        issues.Add(new ModPatchCompatibilityIssue(
                            ModPatchCompatibilityIssueKind.DependencyVersionMismatch,
                            $"Installed dependency '{depId}' version '{installedVersion}' is below required minimum '{dep.MinVersion}'.",
                            RelatedPackageId: depId,
                            ExpectedValue: $">= {dep.MinVersion}",
                            ActualValue: installedVersion));
                    }
                    else if (!string.IsNullOrWhiteSpace(dep.MaxVersion)
                        && ComparePackageVersions(installedVersion, dep.MaxVersion) > 0)
                    {
                        issues.Add(new ModPatchCompatibilityIssue(
                            ModPatchCompatibilityIssueKind.DependencyVersionMismatch,
                            $"Installed dependency '{depId}' version '{installedVersion}' exceeds maximum supported '{dep.MaxVersion}'.",
                            RelatedPackageId: depId,
                            ExpectedValue: $"<= {dep.MaxVersion}",
                            ActualValue: installedVersion));
                    }
                }
            }
        }

        if (compat.IncompatiblePackageIds != null)
        {
            foreach (string rawIncompat in compat.IncompatiblePackageIds)
            {
                if (string.IsNullOrWhiteSpace(rawIncompat))
                {
                    continue;
                }

                string incompatId = rawIncompat.Trim();
                if (installed.ContainsKey(incompatId))
                {
                    issues.Add(new ModPatchCompatibilityIssue(
                        ModPatchCompatibilityIssueKind.IncompatiblePackageInstalled,
                        $"Incompatible package '{incompatId}' is currently installed in target project.",
                        RelatedPackageId: incompatId));
                }
            }
        }
    }

    private static void ValidateEntryAgainstTargetDirectory(
        ModPatchFileEntry entry,
        string fullTargetRoot,
        List<ModPatchCompatibilityIssue> issues)
    {
        if (!ModPatchPackage.TryNormalizeRelativePath(entry.RelativePath, out string normalized, out string? pathErr)
            || !string.Equals(entry.RelativePath, normalized, StringComparison.Ordinal))
        {
            issues.Add(new ModPatchCompatibilityIssue(
                ModPatchCompatibilityIssueKind.InvalidPath,
                pathErr ?? $"Manifest entry path '{entry.RelativePath}' is not normalized.",
                RelativePath: entry.RelativePath));
            return;
        }

        if (!SafePathValidator.TryResolveSafeOutputPath(fullTargetRoot, normalized, out string targetFilePath, out string? resolveErr))
        {
            issues.Add(new ModPatchCompatibilityIssue(
                ModPatchCompatibilityIssueKind.InvalidPath,
                resolveErr ?? $"Entry path '{normalized}' escapes target directory.",
                RelativePath: normalized));
            return;
        }

        if (entry.Operation == ModPatchFileOperation.Override)
        {
            if (!File.Exists(targetFilePath))
            {
                issues.Add(new ModPatchCompatibilityIssue(
                    ModPatchCompatibilityIssueKind.MissingOverrideTargetFile,
                    $"Target file '{normalized}' does not exist.",
                    RelativePath: normalized,
                    ExpectedValue: entry.OriginalSha256));
                return;
            }

            var (actualSha, actualSize) = ModPatchPackage.ComputeFileSha256AndSize(targetFilePath);
            if (string.Equals(actualSha, entry.OriginalSha256, StringComparison.Ordinal)
                && actualSize == entry.OriginalSize)
            {
                return;
            }

            if (string.Equals(actualSha, entry.PatchedSha256, StringComparison.Ordinal)
                && actualSize == entry.PatchedSize)
            {
                issues.Add(new ModPatchCompatibilityIssue(
                    ModPatchCompatibilityIssueKind.AlreadyApplied,
                    $"Target file '{normalized}' already matches patched SHA-256.",
                    RelativePath: normalized,
                    ExpectedValue: entry.OriginalSha256,
                    ActualValue: actualSha));
                return;
            }

            issues.Add(new ModPatchCompatibilityIssue(
                ModPatchCompatibilityIssueKind.OriginalHashMismatch,
                $"Target file '{normalized}' SHA-256 mismatch (expected {entry.OriginalSha256}, found {actualSha}).",
                RelativePath: normalized,
                ExpectedValue: entry.OriginalSha256,
                ActualValue: actualSha));
        }
        else
        {
            if (!File.Exists(targetFilePath))
            {
                return;
            }

            var (actualSha, actualSize) = ModPatchPackage.ComputeFileSha256AndSize(targetFilePath);
            if (string.Equals(actualSha, entry.PatchedSha256, StringComparison.Ordinal)
                && actualSize == entry.PatchedSize)
            {
                issues.Add(new ModPatchCompatibilityIssue(
                    ModPatchCompatibilityIssueKind.AlreadyApplied,
                    $"Added file '{normalized}' already exists with patched SHA-256.",
                    RelativePath: normalized,
                    ExpectedValue: entry.PatchedSha256,
                    ActualValue: actualSha));
            }
            else
            {
                issues.Add(new ModPatchCompatibilityIssue(
                    ModPatchCompatibilityIssueKind.UnexpectedExistingFileOnAdd,
                    $"Target path '{normalized}' already exists with unexpected content.",
                    RelativePath: normalized,
                    ActualValue: actualSha));
            }
        }
    }

    private static bool IsHierarchicalFieldPrefix(string parent, string child)
    {
        if (child.Length <= parent.Length
            || !child.StartsWith(parent, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        char boundary = child[parent.Length];
        return boundary is '.' or '[' or '/';
    }

    private static string CanonicalPairKey(string a, string b)
    {
        return StringComparer.OrdinalIgnoreCase.Compare(a, b) <= 0
            ? $"{a.ToLowerInvariant()}\0{b.ToLowerInvariant()}"
            : $"{b.ToLowerInvariant()}\0{a.ToLowerInvariant()}";
    }

    private static void SplitVersionCoreAndPrerelease(string version, out string core, out string? prerelease)
    {
        int plusIdx = version.IndexOf('+');
        if (plusIdx >= 0)
        {
            version = version.Substring(0, plusIdx);
        }

        int dashIdx = version.IndexOf('-');
        if (dashIdx >= 0)
        {
            core = version.Substring(0, dashIdx);
            prerelease = version.Substring(dashIdx + 1);
        }
        else
        {
            core = version;
            prerelease = null;
        }
    }
}

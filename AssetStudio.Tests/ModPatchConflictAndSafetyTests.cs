#nullable enable
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AssetStudio.Editing;
using Xunit;

namespace AssetStudio.Tests;

public sealed class ModPatchConflictAndSafetyTests
{
    private static string Fixture2022Bundle =>
        UnityFixtureCorpus.File("2022.3/fixture/StandaloneWindows64/lz4/fixture");

    private static string Fixture60005Bundle =>
        UnityFixtureCorpus.File("6000.5/fixture/StandaloneWindows64/lz4/fixture");

    private static string Fixture60005PlayerAssets =>
        UnityFixtureCorpus.File("6000.5/player-mono/sharedassets0.assets");

    [Fact]
    public void ManifestSchema_LegacyV1DeserializesAsBinaryReplacement_AndV2StructuredMetadataRoundTrips()
    {
        var temp = Directory.CreateTempSubdirectory("as-patch-schema-");
        try
        {
            string gameRoot = Path.Combine(temp.FullName, "TargetProject");
            string dataDir = Path.Combine(gameRoot, "Data");
            Directory.CreateDirectory(dataDir);

            string targetBundle = Path.Combine(dataDir, "fixture_60005.bundle");
            string targetOther = Path.Combine(dataDir, "fixture_2022.bundle");
            File.Copy(Fixture60005Bundle, targetBundle);
            File.Copy(Fixture2022Bundle, targetOther);

            // 1. Legacy v1 manifest (no operationKind, no structured fields, no targetCompatibility)
            byte[] legacyPayload = "legacy-binary-payload-v1"u8.ToArray();
            string legacySha = Convert.ToHexStringLower(SHA256.HashData(legacyPayload));
            string legacyZip = Path.Combine(temp.FullName, "legacy_v1.asmod");
            WriteRawZip(legacyZip, new Dictionary<string, byte[]>
            {
                [ModPatchPackage.ManifestFileName] = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
                {
                    schemaVersion = 1,
                    id = "legacy.v1.mod",
                    name = "Legacy V1 Mod",
                    version = "1.0.0",
                    createdUtc = DateTimeOffset.UtcNow,
                    entries = new[]
                    {
                        new
                        {
                            relativePath = "Data/legacy.dat",
                            operation = "Add",
                            patchedSha256 = legacySha,
                            patchedSize = legacyPayload.Length
                        }
                    }
                })),
                ["files/Data/legacy.dat"] = legacyPayload
            });

            ModPatchManifest legacyManifest = ModPatchPackage.ReadManifest(legacyZip);
            Assert.Equal(1, legacyManifest.SchemaVersion);
            Assert.Null(legacyManifest.TargetCompatibility);
            var legacyEntry = Assert.Single(legacyManifest.Entries);
            Assert.Equal(ModPatchOperationKind.BinaryFileReplacement, legacyEntry.OperationKind);
            Assert.Empty(legacyEntry.GetEffectiveStructuredEdits());

            // 2. Real structured edit on Unity 6000.5 bundle + binary replacement on Unity 2022.3 bundle
            var (cabName, textPathId, originalTextBytes) = DiscoverFirstTextAsset(targetBundle);
            byte[] patchedTextBytes = Encoding.UTF8.GetBytes("Structured patch test payload for Unity 6000.5 fixture.");
            string stagedBundle = Path.Combine(temp.FullName, "staged_60005.bundle");
            BundleTextAssetEditor.WriteRepackedCopy(
                targetBundle,
                cabName,
                textPathId,
                patchedTextBytes,
                stagedBundle,
                UnityFsCompressionMode.Lz4HC);

            string stagedBinary = Path.Combine(temp.FullName, "staged_2022.bundle");
            File.WriteAllBytes(stagedBinary, "full-binary-replacement-payload"u8.ToArray());

            string origObjSha = Convert.ToHexStringLower(SHA256.HashData(originalTextBytes));
            string newObjSha = Convert.ToHexStringLower(SHA256.HashData(patchedTextBytes));

            var targetCompat = new ModPatchTargetCompatibility(
                MinUnityVersion: "2022.3.0f1",
                MaxUnityVersion: "6000.5.99f1",
                ExactUnityVersions: new[] { "2022.3.62f3", "6000.5.10f1" },
                RequiredTargetFiles: new[] { "Data/fixture_60005.bundle", "Data/fixture_2022.bundle" },
                PackageDependencies: new[]
                {
                    new ModPatchPackageDependency("core.framework", MinVersion: "1.0.0", MaxVersion: "2.0.0", Optional: false)
                },
                IncompatiblePackageIds: new[] { "rival.overhaul" });

            string v2Zip = Path.Combine(temp.FullName, "structured_v2.asmod");
            ModPatchManifest created = ModPatchPackage.CreatePackage(
                gameRoot,
                new[]
                {
                    new ModPatchStagedFile(
                        RelativePath: "Data/fixture_60005.bundle",
                        PatchedSourceFilePath: stagedBundle,
                        AssetSummary: $"Structured TextAsset edit PathID={textPathId}",
                        IsCatalogUpdate: false,
                        OperationKind: ModPatchOperationKind.StructuredAssetEdit,
                        TargetSerializedFileName: cabName,
                        TargetPathId: textPathId,
                        TargetClassId: (int)ClassIDType.TextAsset,
                        FieldPath: "m_Script",
                        StructuredEditKind: "TextAssetScriptReplace",
                        ExpectedOriginalObjectSha256: origObjSha,
                        ExpectedNewObjectSha256: newObjSha),
                    new ModPatchStagedFile(
                        RelativePath: "Data/fixture_2022.bundle",
                        PatchedSourceFilePath: stagedBinary,
                        AssetSummary: "Binary replacement",
                        OperationKind: ModPatchOperationKind.BinaryFileReplacement)
                },
                new ModPatchMetadata(
                    Id: "structured.v2.mod",
                    Name: "Structured V2 Mod",
                    Version: "2.1.0",
                    Author: "SuiteAuthor",
                    Description: "Separates structured edits from binary replacements.",
                    TargetCompatibility: targetCompat),
                v2Zip,
                asZipArchive: true);

            ModPatchManifest readBack = ModPatchPackage.ReadManifest(v2Zip);
            Assert.Equal(ModPatchPackage.CurrentSchemaVersion, readBack.SchemaVersion);
            Assert.Equal(created.Id, readBack.Id);
            Assert.NotNull(readBack.TargetCompatibility);
            Assert.Equal("2022.3.0f1", readBack.TargetCompatibility!.MinUnityVersion);
            Assert.Equal("6000.5.99f1", readBack.TargetCompatibility.MaxUnityVersion);
            Assert.Equal(new[] { "2022.3.62f3", "6000.5.10f1" }, readBack.TargetCompatibility.ExactUnityVersions);
            Assert.Equal(new[] { "Data/fixture_60005.bundle", "Data/fixture_2022.bundle" }, readBack.TargetCompatibility.RequiredTargetFiles);
            var dep = Assert.Single(readBack.TargetCompatibility.PackageDependencies!);
            Assert.Equal("core.framework", dep.PackageId);
            Assert.Equal("1.0.0", dep.MinVersion);
            Assert.Equal("2.0.0", dep.MaxVersion);
            Assert.Equal(new[] { "rival.overhaul" }, readBack.TargetCompatibility.IncompatiblePackageIds);

            var structuredEntry = readBack.Entries.Single(e => e.RelativePath == "Data/fixture_60005.bundle");
            Assert.Equal(ModPatchOperationKind.StructuredAssetEdit, structuredEntry.OperationKind);
            Assert.Equal(cabName, structuredEntry.TargetSerializedFileName);
            Assert.Equal(textPathId, structuredEntry.TargetPathId);
            Assert.Equal((int)ClassIDType.TextAsset, structuredEntry.TargetClassId);
            Assert.Equal("m_Script", structuredEntry.FieldPath);
            Assert.Equal("TextAssetScriptReplace", structuredEntry.StructuredEditKind);
            Assert.Equal(origObjSha, structuredEntry.ExpectedOriginalObjectSha256);
            Assert.Equal(newObjSha, structuredEntry.ExpectedNewObjectSha256);
            Assert.Equal(structuredEntry.OriginalSha256, structuredEntry.ExpectedOriginalSha256);
            Assert.Single(structuredEntry.GetEffectiveStructuredEdits());

            var binaryEntry = readBack.Entries.Single(e => e.RelativePath == "Data/fixture_2022.bundle");
            Assert.Equal(ModPatchOperationKind.BinaryFileReplacement, binaryEntry.OperationKind);
            Assert.Empty(binaryEntry.GetEffectiveStructuredEdits());

            // 3. Invalid separation must be rejected
            Assert.Throws<InvalidDataException>(() => ModPatchPackage.CreatePackage(
                gameRoot,
                new[]
                {
                    new ModPatchStagedFile(
                        RelativePath: "Data/fixture_2022.bundle",
                        PatchedSourceFilePath: stagedBinary,
                        OperationKind: ModPatchOperationKind.BinaryFileReplacement,
                        TargetPathId: 12345L)
                },
                new ModPatchMetadata("bad.mix", "Bad Mix", "1.0.0"),
                Path.Combine(temp.FullName, "bad_mix.asmod")));

            Assert.Throws<InvalidDataException>(() => ModPatchPackage.CreatePackage(
                gameRoot,
                new[]
                {
                    new ModPatchStagedFile(
                        RelativePath: "Data/fixture_60005.bundle",
                        PatchedSourceFilePath: stagedBundle,
                        OperationKind: ModPatchOperationKind.StructuredAssetEdit)
                },
                new ModPatchMetadata("bad.missing.pathid", "Bad Structured", "1.0.0"),
                Path.Combine(temp.FullName, "bad_structured.asmod")));
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }

    [Fact]
    public void ConflictAnalyzer_ClassifiesFullConflictMatrix_AndAllowsNonOverlappingStructuredEdits()
    {
        string shaA = new string('a', 64);
        string shaB = new string('b', 64);
        string shaOrig = new string('0', 64);

        ModPatchManifest MakeBinaryPkg(string id, string path, ModPatchTargetCompatibility? compat = null, string version = "1.0.0") =>
            new(
                SchemaVersion: ModPatchPackage.CurrentSchemaVersion,
                Id: id,
                Name: id,
                Version: version,
                Author: null,
                Description: null,
                CreatedUtc: DateTimeOffset.UtcNow,
                TargetRootName: "Target",
                Entries: new[]
                {
                    new ModPatchFileEntry(path, ModPatchFileOperation.Override, shaA, 100, shaOrig, 100, OperationKind: ModPatchOperationKind.BinaryFileReplacement)
                },
                TargetCompatibility: compat);

        ModPatchManifest MakeStructuredPkg(
            string id,
            string path,
            string? cab,
            long pathId,
            string? fieldPath,
            ModPatchTargetCompatibility? compat = null,
            string version = "1.0.0") =>
            new(
                SchemaVersion: ModPatchPackage.CurrentSchemaVersion,
                Id: id,
                Name: id,
                Version: version,
                Author: null,
                Description: null,
                CreatedUtc: DateTimeOffset.UtcNow,
                TargetRootName: "Target",
                Entries: new[]
                {
                    new ModPatchFileEntry(
                        RelativePath: path,
                        Operation: ModPatchFileOperation.Override,
                        PatchedSha256: shaB,
                        PatchedSize: 120,
                        OriginalSha256: shaOrig,
                        OriginalSize: 100,
                        OperationKind: ModPatchOperationKind.StructuredAssetEdit,
                        TargetSerializedFileName: cab,
                        TargetPathId: pathId,
                        TargetClassId: (int)ClassIDType.Transform,
                        FieldPath: fieldPath,
                        StructuredEditKind: fieldPath == null ? "WholeObjectReplace" : "FieldPatch")
                },
                TargetCompatibility: compat);

        // 1. BinaryFileOverlap
        var binVsBin = ModPatchConflictAnalyzer.DetectConflicts(new[]
        {
            MakeBinaryPkg("pkg.bin.a", "Data/shared.bundle"),
            MakeBinaryPkg("pkg.bin.b", "Data/shared.bundle")
        });
        Assert.True(binVsBin.HasConflicts);
        Assert.Contains(binVsBin.Conflicts, c => c.Kind == ModPatchConflictKind.BinaryFileOverlap && c.RelativePath == "Data/shared.bundle");

        // 2. BinaryVsStructuredOverlap
        var binVsStruct = ModPatchConflictAnalyzer.DetectConflicts(new[]
        {
            MakeBinaryPkg("pkg.bin", "Data/shared.bundle"),
            MakeStructuredPkg("pkg.struct", "Data/shared.bundle", "CAB-01", 1001L, "m_Script")
        });
        Assert.True(binVsStruct.HasConflicts);
        Assert.Contains(binVsStruct.Conflicts, c => c.Kind == ModPatchConflictKind.BinaryVsStructuredOverlap && c.RelativePath == "Data/shared.bundle");

        // 3. SameObjectWholeEditOverlap (whole vs whole AND whole vs field)
        var wholeVsWhole = ModPatchConflictAnalyzer.DetectConflicts(new[]
        {
            MakeStructuredPkg("pkg.w1", "Data/shared.bundle", "CAB-01", 1001L, null),
            MakeStructuredPkg("pkg.w2", "Data/shared.bundle", "CAB-01", 1001L, null)
        });
        Assert.True(wholeVsWhole.HasConflicts);
        Assert.Contains(wholeVsWhole.Conflicts, c => c.Kind == ModPatchConflictKind.SameObjectWholeEditOverlap && c.TargetPathId == 1001L);

        var wholeVsField = ModPatchConflictAnalyzer.DetectConflicts(new[]
        {
            MakeStructuredPkg("pkg.w", "Data/shared.bundle", "CAB-01", 1001L, null),
            MakeStructuredPkg("pkg.f", "Data/shared.bundle", "CAB-01", 1001L, "m_LocalPosition.x")
        });
        Assert.True(wholeVsField.HasConflicts);
        Assert.Contains(wholeVsField.Conflicts, c => c.Kind == ModPatchConflictKind.SameObjectWholeEditOverlap && c.TargetPathId == 1001L);

        // 4. SameObjectFieldOverlap (exact field, case-insensitive, and hierarchical ancestor/descendant)
        var exactField = ModPatchConflictAnalyzer.DetectConflicts(new[]
        {
            MakeStructuredPkg("pkg.f1", "Data/shared.bundle", "CAB-01", 1001L, "m_LocalPosition.x"),
            MakeStructuredPkg("pkg.f2", "Data/shared.bundle", "CAB-01", 1001L, "M_LOCALPOSITION.X")
        });
        Assert.True(exactField.HasConflicts);
        Assert.Contains(exactField.Conflicts, c => c.Kind == ModPatchConflictKind.SameObjectFieldOverlap && c.TargetPathId == 1001L);

        var nestedField = ModPatchConflictAnalyzer.DetectConflicts(new[]
        {
            MakeStructuredPkg("pkg.parent", "Data/shared.bundle", "CAB-01", 1001L, "m_LocalPosition"),
            MakeStructuredPkg("pkg.child", "Data/shared.bundle", "CAB-01", 1001L, "m_LocalPosition.y")
        });
        Assert.True(nestedField.HasConflicts);
        Assert.Contains(nestedField.Conflicts, c => c.Kind == ModPatchConflictKind.SameObjectFieldOverlap);

        // 5. IncompatiblePackageDeclared + MissingDependency + DependencyVersionMismatch
        var incompatReport = ModPatchConflictAnalyzer.DetectConflicts(new[]
        {
            MakeBinaryPkg("pkg.alpha", "Data/a.bundle", new ModPatchTargetCompatibility(IncompatiblePackageIds: new[] { "pkg.beta" })),
            MakeBinaryPkg("pkg.beta", "Data/b.bundle", new ModPatchTargetCompatibility(IncompatiblePackageIds: new[] { "pkg.alpha" }))
        });
        Assert.True(incompatReport.HasConflicts);
        Assert.Single(incompatReport.Conflicts, c => c.Kind == ModPatchConflictKind.IncompatiblePackageDeclared);

        var missingDepReport = ModPatchConflictAnalyzer.DetectConflicts(new[]
        {
            MakeBinaryPkg(
                "pkg.dependent",
                "Data/a.bundle",
                new ModPatchTargetCompatibility(
                    PackageDependencies: new[]
                    {
                        new ModPatchPackageDependency("pkg.required.base", MinVersion: "2.0.0", Optional: false),
                        new ModPatchPackageDependency("pkg.optional.addon", Optional: true)
                    }))
        });
        Assert.True(missingDepReport.HasConflicts);
        var missingConflict = Assert.Single(missingDepReport.Conflicts);
        Assert.Equal(ModPatchConflictKind.MissingDependency, missingConflict.Kind);
        Assert.Equal("pkg.required.base", missingConflict.RelatedPackageId);

        var versionMismatchDep = ModPatchConflictAnalyzer.DetectConflicts(new[]
        {
            MakeBinaryPkg("pkg.base", "Data/base.bundle", version: "1.4.0"),
            MakeBinaryPkg(
                "pkg.consumer",
                "Data/consumer.bundle",
                new ModPatchTargetCompatibility(
                    PackageDependencies: new[] { new ModPatchPackageDependency("pkg.base", MinVersion: "2.0.0") }))
        });
        Assert.True(versionMismatchDep.HasConflicts);
        Assert.Contains(versionMismatchDep.Conflicts, c => c.Kind == ModPatchConflictKind.DependencyVersionMismatch);

        // 6. CircularDependency (3-cycle A -> B -> C -> A and self-loop)
        var cycleReport = ModPatchConflictAnalyzer.DetectConflicts(new[]
        {
            MakeBinaryPkg("pkg.a", "Data/a.bundle", new ModPatchTargetCompatibility(PackageDependencies: new[] { new ModPatchPackageDependency("pkg.b") })),
            MakeBinaryPkg("pkg.b", "Data/b.bundle", new ModPatchTargetCompatibility(PackageDependencies: new[] { new ModPatchPackageDependency("pkg.c") })),
            MakeBinaryPkg("pkg.c", "Data/c.bundle", new ModPatchTargetCompatibility(PackageDependencies: new[] { new ModPatchPackageDependency("pkg.a") }))
        });
        Assert.True(cycleReport.HasConflicts);
        var cycleItem = Assert.Single(cycleReport.Conflicts, c => c.Kind == ModPatchConflictKind.CircularDependency);
        Assert.Equal(3, cycleItem.PackageIds.Count);

        var selfLoopReport = ModPatchConflictAnalyzer.DetectConflicts(new[]
        {
            MakeBinaryPkg("pkg.self", "Data/self.bundle", new ModPatchTargetCompatibility(PackageDependencies: new[] { new ModPatchPackageDependency("pkg.self") }))
        });
        Assert.True(selfLoopReport.HasConflicts);
        Assert.Contains(selfLoopReport.Conflicts, c => c.Kind == ModPatchConflictKind.CircularDependency);

        // 7. Non-overlapping structured edits on DIFFERENT PathIDs -> Compatible / Mergeable!
        var diffPathIds = ModPatchConflictAnalyzer.DetectConflicts(new[]
        {
            MakeStructuredPkg("pkg.obj1", "Data/shared.bundle", "CAB-01", 1001L, "m_Script"),
            MakeStructuredPkg("pkg.obj2", "Data/shared.bundle", "CAB-01", 2002L, "m_Script")
        });
        Assert.False(diffPathIds.HasConflicts);
        Assert.True(diffPathIds.IsCompatible);
        Assert.Empty(diffPathIds.Conflicts);
        var mergeableDiffObj = Assert.Single(diffPathIds.MergeableStructuredOverlaps);
        Assert.Equal("Data/shared.bundle", mergeableDiffObj.RelativePath);
        Assert.Equal(2, mergeableDiffObj.PackageIds.Count);

        // 8. Non-overlapping structured edits on DIFFERENT FieldPaths of SAME PathID -> Compatible / Mergeable!
        var diffFields = ModPatchConflictAnalyzer.DetectConflicts(new[]
        {
            MakeStructuredPkg("pkg.pos.x", "Data/shared.bundle", "CAB-01", 1001L, "m_LocalPosition.x"),
            MakeStructuredPkg("pkg.pos.y", "Data/shared.bundle", "CAB-01", 1001L, "m_LocalPosition.y"),
            MakeStructuredPkg("pkg.pos.scale", "Data/shared.bundle", "CAB-01", 1001L, "m_LocalPositionScale")
        });
        Assert.False(diffFields.HasConflicts);
        Assert.True(diffFields.IsCompatible);
        Assert.Empty(diffFields.Conflicts);
        var mergeableDiffFields = Assert.Single(diffFields.MergeableStructuredOverlaps);
        Assert.Equal("Data/shared.bundle", mergeableDiffFields.RelativePath);
        Assert.Equal(3, mergeableDiffFields.PackageIds.Count);

        // 9. Non-overlapping structured edits on DIFFERENT SerializedFileName inside same bundle -> Compatible / Mergeable!
        var diffCab = ModPatchConflictAnalyzer.DetectConflicts(new[]
        {
            MakeStructuredPkg("pkg.cab1", "Data/shared.bundle", "CAB-01", 1001L, null),
            MakeStructuredPkg("pkg.cab2", "Data/shared.bundle", "CAB-02", 1001L, null)
        });
        Assert.False(diffCab.HasConflicts);
        Assert.True(diffCab.IsCompatible);
        Assert.Single(diffCab.MergeableStructuredOverlaps);
    }

    [Fact]
    public void TargetCompatibility_ValidatesUnityVersionsRequiredFilesAndSourceHashes_OnReal2022And60005Fixtures()
    {
        var temp = Directory.CreateTempSubdirectory("as-patch-compat-");
        try
        {
            // Verify numeric Unity version ordering explicitly
            Assert.True(ModPatchConflictAnalyzer.CompareUnityVersions("5.6.7f1", "2022.3.62f3") < 0);
            Assert.True(ModPatchConflictAnalyzer.CompareUnityVersions("2022.3.62f3", "6000.0.85f2") < 0);
            Assert.True(ModPatchConflictAnalyzer.CompareUnityVersions("6000.0.85f2", "6000.5.10f1") < 0);
            Assert.Equal(0, ModPatchConflictAnalyzer.CompareUnityVersions("6000.5.10f1", "6000.5.10f1"));

            string target2022Root = Path.Combine(temp.FullName, "Project2022");
            string target60005Root = Path.Combine(temp.FullName, "Project60005");
            Directory.CreateDirectory(Path.Combine(target2022Root, "Data"));
            Directory.CreateDirectory(Path.Combine(target60005Root, "Data"));

            string bundle2022 = Path.Combine(target2022Root, "Data", "fixture");
            string bundle60005 = Path.Combine(target60005Root, "Data", "fixture");
            File.Copy(Fixture2022Bundle, bundle2022);
            File.Copy(Fixture60005Bundle, bundle60005);

            // Auto-detect real Unity versions from copied fixture bundles
            string? detected2022 = ModPatchConflictAnalyzer.TryDetectTargetUnityVersion(target2022Root, new[] { "Data/fixture" });
            string? detected60005 = ModPatchConflictAnalyzer.TryDetectTargetUnityVersion(target60005Root, new[] { "Data/fixture" });
            Assert.Equal("2022.3.62f3", detected2022);
            Assert.Equal("6000.5.10f1", detected60005);

            string stagedMod = Path.Combine(temp.FullName, "patched_fixture");
            File.WriteAllBytes(stagedMod, "patched-2022-fixture-bytes"u8.ToArray());

            string pkgPath = Path.Combine(temp.FullName, "compat_2022.asmod");
            ModPatchManifest manifest = ModPatchPackage.CreatePackage(
                target2022Root,
                new[] { new ModPatchStagedFile("Data/fixture", stagedMod) },
                new ModPatchMetadata(
                    Id: "mod.unity2022",
                    Name: "Unity 2022 Patch",
                    Version: "1.0.0",
                    TargetCompatibility: new ModPatchTargetCompatibility(
                        MinUnityVersion: "2022.3.0f1",
                        MaxUnityVersion: "2022.3.99f1",
                        ExactUnityVersions: new[] { "2022.3.62f3" },
                        RequiredTargetFiles: new[] { "Data/fixture", "Data/required_config.json" },
                        PackageDependencies: new[] { new ModPatchPackageDependency("base.lib", MinVersion: "1.0.0") },
                        IncompatiblePackageIds: new[] { "conflict.pack" })),
                pkgPath);

            // Missing required file + missing dependency + incompatible package installed
            var failResult = ModPatchConflictAnalyzer.ValidateCompatibility(
                manifest,
                new ModTargetProjectInfo(
                    target2022Root,
                    UnityVersion: "2022.3.62f3",
                    InstalledPackageIds: new[] { "conflict.pack" }));
            Assert.False(failResult.IsCompatible);
            Assert.Contains(failResult.Issues, i => i.Kind == ModPatchCompatibilityIssueKind.MissingRequiredTargetFile && i.RelativePath == "Data/required_config.json");
            Assert.Contains(failResult.Issues, i => i.Kind == ModPatchCompatibilityIssueKind.MissingDependency && i.RelatedPackageId == "base.lib");
            Assert.Contains(failResult.Issues, i => i.Kind == ModPatchCompatibilityIssueKind.IncompatiblePackageInstalled && i.RelatedPackageId == "conflict.pack");

            // Add required file and satisfy dependencies -> fully compatible on 2022.3.62f3
            File.WriteAllText(Path.Combine(target2022Root, "Data", "required_config.json"), "{}");
            var okResult = ModPatchConflictAnalyzer.ValidateCompatibility(
                manifest,
                new ModTargetProjectInfo(
                    target2022Root,
                    UnityVersion: "2022.3.62f3",
                    InstalledPackageVersions: new Dictionary<string, string> { ["base.lib"] = "1.2.0" }));
            Assert.True(okResult.IsCompatible);
            Assert.Empty(okResult.Issues);

            // Older Unity version (5.6.7f1) fails UnityVersionBelowMinimum & ExactList
            var tooOld = ModPatchConflictAnalyzer.ValidateCompatibility(
                manifest,
                new ModTargetProjectInfo(
                    target2022Root,
                    UnityVersion: "5.6.7f1",
                    InstalledPackageVersions: new Dictionary<string, string> { ["base.lib"] = "1.2.0" }));
            Assert.False(tooOld.IsCompatible);
            Assert.Contains(tooOld.Issues, i => i.Kind == ModPatchCompatibilityIssueKind.UnityVersionBelowMinimum);
            Assert.Contains(tooOld.Issues, i => i.Kind == ModPatchCompatibilityIssueKind.UnityVersionNotInExactList);

            // Newer Unity 6000.5.10f1 target fails UnityVersionAboveMaximum AND source hash mismatch
            File.WriteAllText(Path.Combine(target60005Root, "Data", "required_config.json"), "{}");
            var tooNew = ModPatchConflictAnalyzer.ValidateCompatibility(
                manifest,
                new ModTargetProjectInfo(
                    target60005Root,
                    UnityVersion: "6000.5.10f1",
                    InstalledPackageVersions: new Dictionary<string, string> { ["base.lib"] = "1.2.0" }));
            Assert.False(tooNew.IsCompatible);
            Assert.Contains(tooNew.Issues, i => i.Kind == ModPatchCompatibilityIssueKind.UnityVersionAboveMaximum);
            Assert.Contains(tooNew.Issues, i => i.Kind == ModPatchCompatibilityIssueKind.OriginalHashMismatch);

            // Unknown Unity version when version constraints exist -> TargetUnityVersionUnknown
            var unknownVer = ModPatchConflictAnalyzer.ValidateCompatibility(
                manifest,
                new ModTargetProjectInfo(
                    target2022Root,
                    UnityVersion: null,
                    InstalledPackageVersions: new Dictionary<string, string> { ["base.lib"] = "1.2.0" }));
            Assert.False(unknownVer.IsCompatible);
            Assert.Contains(unknownVer.Issues, i => i.Kind == ModPatchCompatibilityIssueKind.TargetUnityVersionUnknown);
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }

    [Fact]
    public void PackageSecurityInspection_BlocksTraversalZipBombsLyingHeadersNestedArchivesSymlinksAndExecutablesWithoutExecution()
    {
        var temp = Directory.CreateTempSubdirectory("as-patch-sec-");
        try
        {
            string gameRoot = Path.Combine(temp.FullName, "Target");
            Directory.CreateDirectory(gameRoot);
            string backupRoot = Path.Combine(temp.FullName, "Backups");
            string sentinelPath = Path.Combine(temp.FullName, "NEVER_EXECUTED.sentinel");

            // 1. Path traversal & reserved device name in ZIP
            byte[] benignBytes = "safe-bytes"u8.ToArray();
            string benignSha = Convert.ToHexStringLower(SHA256.HashData(benignBytes));
            string traversalZip = Path.Combine(temp.FullName, "traversal.asmod");
            WriteRawZip(traversalZip, new Dictionary<string, byte[]>
            {
                [ModPatchPackage.ManifestFileName] = BuildSimpleManifestBytes("evil.trav", "Data/ok.dat", benignSha, benignBytes.Length),
                ["files/Data/ok.dat"] = benignBytes,
                ["files/../../escape.txt"] = "escaped"u8.ToArray(),
                ["files/CON.txt"] = "device"u8.ToArray()
            });

            ModPatchSafetyReport traversalReport = ModPatchPackage.InspectPackageSafety(traversalZip);
            Assert.False(traversalReport.IsSafe);
            Assert.Contains(traversalReport.Issues, i => i.Kind == ModPatchSafetyIssueKind.UnsafePath && i.EntryPath == "files/../../escape.txt");
            Assert.Contains(traversalReport.Issues, i => i.Kind == ModPatchSafetyIssueKind.UnsafePath && i.EntryPath == "files/CON.txt");
            Assert.Throws<InvalidDataException>(() => ModPatchManager.Apply(traversalZip, gameRoot, backupRoot));

            // 2. Zip-bomb compression ratio exceeded (1 MB of zeros compressed with Optimal => ratio > 500x)
            byte[] zeroBomb = new byte[1024 * 1024];
            string zeroBombSha = Convert.ToHexStringLower(SHA256.HashData(zeroBomb));
            string zipBombPath = Path.Combine(temp.FullName, "zipbomb.asmod");
            WriteRawZip(zipBombPath, new Dictionary<string, byte[]>
            {
                [ModPatchPackage.ManifestFileName] = BuildSimpleManifestBytes("evil.bomb", "Data/bomb.dat", zeroBombSha, zeroBomb.Length),
                ["files/Data/bomb.dat"] = zeroBomb
            }, CompressionLevel.SmallestSize);

            ModPatchSafetyReport bombReport = ModPatchPackage.InspectPackageSafety(zipBombPath);
            Assert.False(bombReport.IsSafe);
            Assert.Contains(bombReport.Issues, i => i.Kind == ModPatchSafetyIssueKind.CompressionRatioExceeded);
            Assert.Throws<InvalidDataException>(() => ModPatchManager.Apply(zipBombPath, gameRoot, backupRoot));

            // 3. Lying ZIP central directory header (claims 16 bytes uncompressed, stream actually expands to 512 KB!)
            string forgedZipPath = Path.Combine(temp.FullName, "forged_header.asmod");
            byte[] bigPayload = new byte[512 * 1024];
            new Random(42).NextBytes(bigPayload);
            string bigSha = Convert.ToHexStringLower(SHA256.HashData(bigPayload));
            WriteRawZip(forgedZipPath, new Dictionary<string, byte[]>
            {
                [ModPatchPackage.ManifestFileName] = BuildSimpleManifestBytes("evil.forged", "Data/forged.dat", bigSha, 16),
                ["files/Data/forged.dat"] = bigPayload
            }, CompressionLevel.Optimal);
            ForgeZipUncompressedSizeHeader(forgedZipPath, "files/Data/forged.dat", forgedUncompressedSize: 16);

            ModPatchSafetyReport forgedReport = ModPatchPackage.InspectPackageSafety(
                forgedZipPath,
                new ModPatchSafetyLimits(MaxSingleEntryUncompressedBytes: 64 * 1024, MaxTotalUncompressedBytes: 128 * 1024));
            Assert.False(forgedReport.IsSafe);
            Assert.Contains(forgedReport.Issues, i =>
                i.Kind is ModPatchSafetyIssueKind.SingleEntrySizeExceeded
                    or ModPatchSafetyIssueKind.CorruptArchiveOrHeaderMismatch);

            // Also test a highly-compressible zip bomb with a forged tiny uncompressed-size header (1 MB zeros pretending to be 16 bytes)
            string forgedBombPath = Path.Combine(temp.FullName, "forged_bomb_header.asmod");
            WriteRawZip(forgedBombPath, new Dictionary<string, byte[]>
            {
                [ModPatchPackage.ManifestFileName] = BuildSimpleManifestBytes("evil.forged.bomb", "Data/bomb.dat", zeroBombSha, 16),
                ["files/Data/bomb.dat"] = zeroBomb
            }, CompressionLevel.SmallestSize);
            ForgeZipUncompressedSizeHeader(forgedBombPath, "files/Data/bomb.dat", forgedUncompressedSize: 16);

            ModPatchSafetyReport forgedBombReport = ModPatchPackage.InspectPackageSafety(forgedBombPath);
            Assert.False(forgedBombReport.IsSafe);
            Assert.Contains(forgedBombReport.Issues, i =>
                i.Kind is ModPatchSafetyIssueKind.CompressionRatioExceeded
                    or ModPatchSafetyIssueKind.CorruptArchiveOrHeaderMismatch);

            // 4. Entry count & total uncompressed size caps
            string manyEntriesZip = Path.Combine(temp.FullName, "many.asmod");
            var manyMap = new Dictionary<string, byte[]>
            {
                [ModPatchPackage.ManifestFileName] = BuildSimpleManifestBytes("many.mod", "Data/f0.dat", benignSha, benignBytes.Length)
            };
            for (int i = 0; i < 8; i++)
            {
                manyMap[$"files/Data/f{i}.dat"] = benignBytes;
            }
            WriteRawZip(manyEntriesZip, manyMap);
            ModPatchSafetyReport entryCapReport = ModPatchPackage.InspectPackageSafety(
                manyEntriesZip,
                new ModPatchSafetyLimits(MaxEntryCount: 4));
            Assert.False(entryCapReport.IsSafe);
            Assert.Contains(entryCapReport.Issues, i => i.Kind == ModPatchSafetyIssueKind.EntryCountExceeded);

            ModPatchSafetyReport totalCapReport = ModPatchPackage.InspectPackageSafety(
                manyEntriesZip,
                new ModPatchSafetyLimits(MaxTotalUncompressedBytes: 32));
            Assert.False(totalCapReport.IsSafe);
            Assert.Contains(totalCapReport.Issues, i => i.Kind == ModPatchSafetyIssueKind.TotalUncompressedSizeExceeded);

            // 5. Nested archive depth limit (.zip and .unitypackage blocked by default; depth-1 allowed only when configured)
            byte[] innerZipBytes = BuildInMemoryZip(new Dictionary<string, byte[]> { ["inner.txt"] = "nested-content"u8.ToArray() });
            string innerZipSha = Convert.ToHexStringLower(SHA256.HashData(innerZipBytes));
            string nestedZipPath = Path.Combine(temp.FullName, "nested.asmod");
            WriteRawZip(nestedZipPath, new Dictionary<string, byte[]>
            {
                [ModPatchPackage.ManifestFileName] = BuildSimpleManifestBytes("nested.mod", "Data/inner.zip", innerZipSha, innerZipBytes.Length),
                ["files/Data/inner.zip"] = innerZipBytes
            });

            ModPatchSafetyReport defaultNestedReport = ModPatchPackage.InspectPackageSafety(nestedZipPath);
            Assert.False(defaultNestedReport.IsSafe);
            Assert.Contains(defaultNestedReport.Issues, i => i.Kind == ModPatchSafetyIssueKind.NestedArchiveDepthExceeded);

            ModPatchSafetyReport depth1AllowedReport = ModPatchPackage.InspectPackageSafety(
                nestedZipPath,
                new ModPatchSafetyLimits(MaxNestedArchiveDepth: 1));
            Assert.True(depth1AllowedReport.IsSafe);
            Assert.Equal(1, depth1AllowedReport.MaxObservedNestedArchiveDepth);

            // Depth-2 nested archive exceeds MaxNestedArchiveDepth = 1
            byte[] depth2ZipBytes = BuildInMemoryZip(new Dictionary<string, byte[]> { ["deep.zip"] = innerZipBytes });
            string depth2Sha = Convert.ToHexStringLower(SHA256.HashData(depth2ZipBytes));
            string nestedDepth2Path = Path.Combine(temp.FullName, "nested_depth2.asmod");
            WriteRawZip(nestedDepth2Path, new Dictionary<string, byte[]>
            {
                [ModPatchPackage.ManifestFileName] = BuildSimpleManifestBytes("nested.d2", "Data/depth2.zip", depth2Sha, depth2ZipBytes.Length),
                ["files/Data/depth2.zip"] = depth2ZipBytes
            });
            ModPatchSafetyReport depth2Report = ModPatchPackage.InspectPackageSafety(
                nestedDepth2Path,
                new ModPatchSafetyLimits(MaxNestedArchiveDepth: 1));
            Assert.False(depth2Report.IsSafe);
            Assert.Contains(depth2Report.Issues, i => i.Kind == ModPatchSafetyIssueKind.NestedArchiveDepthExceeded);

            // Depth-1 nested archive smuggling an executable .ps1 is still caught!
            byte[] evilInnerZip = BuildInMemoryZip(new Dictionary<string, byte[]> { ["scripts/Dropper.PS1"] = "Write-Host pwned"u8.ToArray() });
            string evilInnerSha = Convert.ToHexStringLower(SHA256.HashData(evilInnerZip));
            string smuggledZipPath = Path.Combine(temp.FullName, "smuggled_nested.asmod");
            WriteRawZip(smuggledZipPath, new Dictionary<string, byte[]>
            {
                [ModPatchPackage.ManifestFileName] = BuildSimpleManifestBytes("smuggled.mod", "Data/sub.zip", evilInnerSha, evilInnerZip.Length),
                ["files/Data/sub.zip"] = evilInnerZip
            });
            ModPatchSafetyReport smuggledReport = ModPatchPackage.InspectPackageSafety(
                smuggledZipPath,
                new ModPatchSafetyLimits(MaxNestedArchiveDepth: 1));
            Assert.False(smuggledReport.IsSafe);
            Assert.Contains(smuggledReport.Issues, i => i.Kind == ModPatchSafetyIssueKind.ExecutableOrScriptArtifactDetected);

            // 6. Unix symlink attribute inside ZIP is blocked
            string symlinkZipPath = Path.Combine(temp.FullName, "symlink_attr.asmod");
            using (var fs = File.Create(symlinkZipPath))
            using (var archive = new ZipArchive(fs, ZipArchiveMode.Create, leaveOpen: false, entryNameEncoding: Encoding.UTF8))
            {
                var me = archive.CreateEntry(ModPatchPackage.ManifestFileName, CompressionLevel.NoCompression);
                using (var ms = me.Open())
                {
                    ms.Write(BuildSimpleManifestBytes("sym.mod", "Data/ok.dat", benignSha, benignBytes.Length));
                }

                var pe = archive.CreateEntry("files/Data/ok.dat", CompressionLevel.NoCompression);
                using (var ps = pe.Open())
                {
                    ps.Write(benignBytes);
                }

                var linkEntry = archive.CreateEntry("files/Data/link_escape", CompressionLevel.NoCompression);
                linkEntry.ExternalAttributes = (0xA1FF << 16); // Unix S_IFLNK | 0777
                using (var ls = linkEntry.Open())
                {
                    ls.Write("/etc/passwd"u8.ToArray());
                }
            }
            ModPatchSafetyReport symlinkReport = ModPatchPackage.InspectPackageSafety(symlinkZipPath);
            Assert.False(symlinkReport.IsSafe);
            Assert.Contains(symlinkReport.Issues, i => i.Kind == ModPatchSafetyIssueKind.SymlinkDetected);

            // 7. Executable & script artifacts (by extension, mixed case, nested paths, AND disguised magic bytes) — NEVER executed!
            byte[] ps1Script = Encoding.UTF8.GetBytes($"Set-Content -Path '{sentinelPath}' -Value 'EXECUTED'");
            byte[] disguisedPe = BuildMinimalPeHeader();
            byte[] disguisedElf = new byte[] { 0x7F, (byte)'E', (byte)'L', (byte)'F', 2, 1, 1, 0 };
            byte[] disguisedShebang = Encoding.UTF8.GetBytes($"#!/bin/sh\ntouch '{sentinelPath}'\n");

            string execZipPath = Path.Combine(temp.FullName, "executables.asmod");
            WriteRawZip(execZipPath, new Dictionary<string, byte[]>
            {
                [ModPatchPackage.ManifestFileName] = BuildSimpleManifestBytes("exec.mod", "Data/ok.dat", benignSha, benignBytes.Length),
                ["files/Data/ok.dat"] = benignBytes,
                ["files/Sub/Install.PS1"] = ps1Script,
                ["files/Sub/helper.exe"] = "fake-exe"u8.ToArray(),
                ["files/Sub/native.DLL"] = "fake-dll"u8.ToArray(),
                ["files/Sub/disguised_pe.dat"] = disguisedPe,
                ["files/Sub/disguised_elf.dat"] = disguisedElf,
                ["files/Sub/disguised_sh.txt"] = disguisedShebang
            });

            ModPatchSafetyReport execReport = ModPatchPackage.InspectPackageSafety(execZipPath);
            Assert.False(execReport.IsSafe);
            Assert.True(execReport.HasExecutableArtifacts);
            Assert.Equal(6, execReport.Issues.Count(i => i.Kind == ModPatchSafetyIssueKind.ExecutableOrScriptArtifactDetected));
            Assert.All(
                execReport.Issues.Where(i => i.Kind == ModPatchSafetyIssueKind.ExecutableOrScriptArtifactDetected),
                i => Assert.Equal(ModPatchSafetySeverity.Error, i.Severity));

            // SimulateApply and Apply refuse installation and NEVER execute anything
            ModPatchSimulationReport execSim = ModPatchManager.SimulateApply(execZipPath, gameRoot);
            Assert.False(execSim.CanApply);
            Assert.Contains(execSim.SafetyIssues, i => i.Kind == ModPatchSafetyIssueKind.ExecutableOrScriptArtifactDetected);
            Assert.Throws<InvalidDataException>(() => ModPatchManager.Apply(execZipPath, gameRoot, backupRoot));
            Assert.False(File.Exists(sentinelPath));
            Assert.Empty(Directory.EnumerateFileSystemEntries(gameRoot));

            // Explicit opt-in AllowExecutableArtifacts downgrades to Warning while still never executing
            ModPatchSafetyReport warnOnlyReport = ModPatchPackage.InspectPackageSafety(
                execZipPath,
                new ModPatchSafetyLimits(AllowExecutableArtifacts: true));
            Assert.True(warnOnlyReport.IsSafe);
            Assert.True(warnOnlyReport.HasExecutableArtifacts);
            Assert.All(
                warnOnlyReport.Issues.Where(i => i.Kind == ModPatchSafetyIssueKind.ExecutableOrScriptArtifactDetected),
                i => Assert.Equal(ModPatchSafetySeverity.Warning, i.Severity));
            Assert.False(File.Exists(sentinelPath));
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }

    [Fact]
    public void SimulateApply_PerformsZeroWrites_AndPredictsCleanMismatchVersionAndInstalledConflictOutcomes()
    {
        var temp = Directory.CreateTempSubdirectory("as-patch-sim-");
        try
        {
            string gameRoot = Path.Combine(temp.FullName, "Game2022");
            Directory.CreateDirectory(Path.Combine(gameRoot, "Data"));
            string bundlePath = Path.Combine(gameRoot, "Data", "fixture");
            File.Copy(Fixture2022Bundle, bundlePath);

            Dictionary<string, string> preSnapshot = SnapshotDirectorySha256(gameRoot);

            string stagedA = Path.Combine(temp.FullName, "modA_fixture");
            string stagedB = Path.Combine(temp.FullName, "modB_fixture");
            string stagedAdded = Path.Combine(temp.FullName, "added.txt");
            File.WriteAllBytes(stagedA, "mod-A-bundle-override"u8.ToArray());
            File.WriteAllBytes(stagedB, "mod-B-bundle-override"u8.ToArray());
            File.WriteAllBytes(stagedAdded, "mod-A-notes"u8.ToArray());

            string pkgA = Path.Combine(temp.FullName, "modA.asmod");
            ModPatchPackage.CreatePackage(
                gameRoot,
                new[]
                {
                    new ModPatchStagedFile("Data/fixture", stagedA, "Mod A override"),
                    new ModPatchStagedFile("Mods/notes.txt", stagedAdded, "Mod A added note")
                },
                new ModPatchMetadata(
                    "mod.sim.a",
                    "Sim Mod A",
                    "1.0.0",
                    TargetCompatibility: new ModPatchTargetCompatibility(MinUnityVersion: "2022.3", MaxUnityVersion: "2022.3")),
                pkgA);

            string pkgB = Path.Combine(temp.FullName, "modB.asmod");
            ModPatchPackage.CreatePackage(
                gameRoot,
                new[] { new ModPatchStagedFile("Data/fixture", stagedB, "Mod B override") },
                new ModPatchMetadata("mod.sim.b", "Sim Mod B", "1.0.0"),
                pkgB);

            string pkgUnity6Only = Path.Combine(temp.FullName, "mod_unity6_only.asmod");
            ModPatchPackage.CreatePackage(
                gameRoot,
                new[] { new ModPatchStagedFile("Data/fixture", stagedA) },
                new ModPatchMetadata(
                    "mod.unity6",
                    "Unity 6 Only",
                    "1.0.0",
                    TargetCompatibility: new ModPatchTargetCompatibility(MinUnityVersion: "6000.0.0f1")),
                pkgUnity6Only);

            string backupRoot = Path.Combine(temp.FullName, "Backups");

            // 1. Clean simulation (auto-detects Unity 2022.3.62f3 from real fixture bundle!)
            ModPatchSimulationReport cleanSim = ModPatchManager.SimulateApply(
                pkgA,
                gameRoot,
                new ModPatchApplyOptions(BackupRootDirectory: backupRoot));
            Assert.True(cleanSim.CanApply);
            Assert.False(cleanSim.IsAlreadyApplied);
            Assert.Empty(cleanSim.SafetyIssues);
            Assert.Empty(cleanSim.CompatibilityIssues);
            Assert.Empty(cleanSim.HashMismatches);
            Assert.Empty(cleanSim.Conflicts);
            Assert.Equal(2, cleanSim.PlannedFileActions.Count);
            Assert.Contains(cleanSim.PlannedFileActions, a => a.RelativePath == "Data/fixture" && a.PlannedAction == ModPatchPlannedActionKind.OverrideBinaryFile);
            Assert.Contains(cleanSim.PlannedFileActions, a => a.RelativePath == "Mods/notes.txt" && a.PlannedAction == ModPatchPlannedActionKind.AddBinaryFile);
            string summary = cleanSim.ToSummaryString();
            Assert.Contains("mod.sim.a", summary);
            Assert.Contains("CanApply: True", summary);

            // ZERO writes to gameRoot or backupRoot after SimulateApply
            Assert.Equal(preSnapshot, SnapshotDirectorySha256(gameRoot));
            Assert.False(Directory.Exists(backupRoot));

            // 2. Unity version mismatch auto-detected during SimulateApply (2022.3.62f3 < 6000.0.0f1)
            ModPatchSimulationReport versionFailSim = ModPatchManager.SimulateApply(pkgUnity6Only, gameRoot);
            Assert.False(versionFailSim.CanApply);
            Assert.Contains(versionFailSim.CompatibilityIssues, i => i.Kind == ModPatchCompatibilityIssueKind.UnityVersionBelowMinimum);
            Assert.Equal(preSnapshot, SnapshotDirectorySha256(gameRoot));

            // 3. Apply Mod A, then SimulateApply Mod B -> detects BOTH BinaryFileOverlap AND HashMismatch with zero writes
            ModPatchManager.Apply(pkgA, gameRoot, backupRoot);
            Dictionary<string, string> afterASnapshot = SnapshotDirectorySha256(gameRoot);

            ModPatchSimulationReport conflictSim = ModPatchManager.SimulateApply(
                pkgB,
                gameRoot,
                new ModPatchApplyOptions(BackupRootDirectory: backupRoot));
            Assert.False(conflictSim.CanApply);
            Assert.Contains(conflictSim.Conflicts, c => c.Kind == ModPatchConflictKind.BinaryFileOverlap && c.RelativePath == "Data/fixture");
            Assert.Contains(conflictSim.HashMismatches, h => h.RelativePath == "Data/fixture");
            Assert.Contains("BinaryFileOverlap", conflictSim.ToSummaryString());
            Assert.Equal(afterASnapshot, SnapshotDirectorySha256(gameRoot));

            // Even with AllowOriginalHashMismatch = true, conflicting installed package still blocks unless AllowConflictingPackages = true
            ModPatchSimulationReport conflictStillBlocked = ModPatchManager.SimulateApply(
                pkgB,
                gameRoot,
                new ModPatchApplyOptions(BackupRootDirectory: backupRoot, AllowOriginalHashMismatch: true));
            Assert.False(conflictStillBlocked.CanApply);
            Assert.Contains(conflictStillBlocked.Conflicts, c => c.Kind == ModPatchConflictKind.BinaryFileOverlap);
            Assert.Equal(afterASnapshot, SnapshotDirectorySha256(gameRoot));
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }

    [Fact]
    public void TransactionalLifecycle_FaultInjectedMidInstallAndMidRestoreRollback_AndExternalModificationProtection()
    {
        var temp = Directory.CreateTempSubdirectory("as-patch-tx-");
        try
        {
            string gameRoot = Path.Combine(temp.FullName, "UnityGame");
            Directory.CreateDirectory(Path.Combine(gameRoot, "Data"));

            string bundle2022 = Path.Combine(gameRoot, "Data", "01_bundle_2022");
            string bundle60005 = Path.Combine(gameRoot, "Data", "03_bundle_60005");
            string playerAssets = Path.Combine(gameRoot, "Data", "04_sharedassets0.assets");
            File.Copy(Fixture2022Bundle, bundle2022);
            File.Copy(Fixture60005Bundle, bundle60005);
            File.Copy(Fixture60005PlayerAssets, playerAssets);

            var (cab60005, textPathId60005, origText60005) = DiscoverFirstTextAsset(bundle60005);
            Dictionary<string, string> originalSnapshot = SnapshotDirectorySha256(gameRoot);

            string staged1 = Path.Combine(temp.FullName, "s1_2022");
            string staged2 = Path.Combine(temp.FullName, "s2_added.txt");
            string staged3 = Path.Combine(temp.FullName, "s3_60005");
            string staged4 = Path.Combine(temp.FullName, "s4_assets");

            File.WriteAllBytes(staged1, "repacked-2022-payload-bytes"u8.ToArray());
            File.WriteAllBytes(staged2, "added-sidecar-file-content\n"u8.ToArray());
            byte[] moddedText60005 = Encoding.UTF8.GetBytes("Transactional Unity 6000.5 edited TextAsset payload");
            BundleTextAssetEditor.WriteRepackedCopy(
                bundle60005,
                cab60005,
                textPathId60005,
                moddedText60005,
                staged3,
                UnityFsCompressionMode.Lz4HC);
            File.WriteAllBytes(staged4, "repacked-player-assets-payload"u8.ToArray());

            string pkgPath = Path.Combine(temp.FullName, "tx_multi.asmod");
            ModPatchPackage.CreatePackage(
                gameRoot,
                new[]
                {
                    new ModPatchStagedFile("Data/01_bundle_2022", staged1),
                    new ModPatchStagedFile("Data/02_extra/added.txt", staged2),
                    new ModPatchStagedFile(
                        RelativePath: "Data/03_bundle_60005",
                        PatchedSourceFilePath: staged3,
                        OperationKind: ModPatchOperationKind.StructuredAssetEdit,
                        TargetSerializedFileName: cab60005,
                        TargetPathId: textPathId60005,
                        TargetClassId: (int)ClassIDType.TextAsset,
                        FieldPath: "m_Script",
                        StructuredEditKind: "TextAssetScriptReplace"),
                    new ModPatchStagedFile("Data/04_sharedassets0.assets", staged4)
                },
                new ModPatchMetadata("tx.multi.mod", "Transactional Multi-File Mod", "1.0.0"),
                pkgPath);

            string backupRoot = Path.Combine(temp.FullName, "Backups");

            // 1. Fault-injected failure mid-install AFTER writing files 1, 2, and 3 (before file 4)
            try
            {
                ModPatchManager.OnBeforeWriteTargetForTesting = rel =>
                {
                    if (rel == "Data/04_sharedassets0.assets")
                    {
                        throw new IOException("Injected mid-install I/O fault on 4th target.");
                    }
                };

                var ex = Assert.Throws<IOException>(() => ModPatchManager.Apply(pkgPath, gameRoot, backupRoot));
                Assert.Contains("Injected mid-install I/O fault", ex.Message);
            }
            finally
            {
                ModPatchManager.OnBeforeWriteTargetForTesting = null;
            }

            // Target directory must be 100% restored to exact original SHA-256 and backup state clean!
            Assert.Equal(originalSnapshot, SnapshotDirectorySha256(gameRoot));
            Assert.False(Directory.Exists(Path.Combine(gameRoot, "Data", "02_extra")));
            Assert.Empty(ModPatchManager.ListInstalledRestoreManifests(backupRoot));

            // 2. Fault-injected failure AFTER writing file 3 (post-write hook) also rolls back completely!
            try
            {
                ModPatchManager.OnAfterWriteTargetForTesting = rel =>
                {
                    if (rel == "Data/03_bundle_60005")
                    {
                        throw new IOException("Injected post-write fault after 3rd target.");
                    }
                };

                Assert.Throws<IOException>(() => ModPatchManager.Apply(pkgPath, gameRoot, backupRoot));
            }
            finally
            {
                ModPatchManager.OnAfterWriteTargetForTesting = null;
            }

            Assert.Equal(originalSnapshot, SnapshotDirectorySha256(gameRoot));
            Assert.Empty(ModPatchManager.ListInstalledRestoreManifests(backupRoot));

            // 3. Clean Apply succeeds and AssetsManager reads modified TextAsset from real 6000.5 bundle
            ModApplyResult applyResult = ModPatchManager.Apply(pkgPath, gameRoot, backupRoot);
            Assert.True(File.Exists(applyResult.RestoreManifestPath));
            Assert.Equal(moddedText60005, ReadTextAssetBytes(bundle60005, textPathId60005));
            Dictionary<string, string> appliedSnapshot = SnapshotDirectorySha256(gameRoot);

            // InspectRestoreState reports intact backup & zero external modifications
            ModRestorePreflightReport preflightOk = ModPatchManager.InspectRestoreState(applyResult.RestoreManifestPath, gameRoot);
            Assert.True(preflightOk.BackupIntegrityValid);
            Assert.True(preflightOk.CanRestoreWithoutForcing);
            Assert.Empty(preflightOk.ExternalModifications);

            // 4. External modification detection protects against silent clobbering during Uninstall
            byte[] savedAppliedFile1 = File.ReadAllBytes(bundle2022);
            byte[] externalEditBytes = "user-manual-edit-must-not-be-silently-clobbered"u8.ToArray();
            File.WriteAllBytes(bundle2022, externalEditBytes);

            ModRestorePreflightReport preflightModified = ModPatchManager.InspectRestoreState(applyResult.RestoreManifestPath, gameRoot);
            Assert.True(preflightModified.BackupIntegrityValid);
            Assert.False(preflightModified.CanRestoreWithoutForcing);
            var extMod = Assert.Single(preflightModified.ExternalModifications);
            Assert.Equal("Data/01_bundle_2022", extMod.RelativePath);

            // Default Uninstall refuses to clobber and touches ZERO files
            Assert.Throws<InvalidOperationException>(() => ModPatchManager.Uninstall(applyResult.RestoreManifestPath, gameRoot));
            Assert.Equal(externalEditBytes, File.ReadAllBytes(bundle2022));
            Assert.Equal(moddedText60005, ReadTextAssetBytes(bundle60005, textPathId60005));

            // Restore applied bytes on file 1 to test mid-restore rollback cleanly
            File.WriteAllBytes(bundle2022, savedAppliedFile1);

            // 5. Fault-injected mid-restore failure rolls back already-restored files to exact pre-restore state
            try
            {
                ModPatchManager.OnBeforeRestoreTargetForTesting = rel =>
                {
                    if (rel == "Data/03_bundle_60005")
                    {
                        throw new IOException("Injected mid-restore I/O fault.");
                    }
                };

                Assert.Throws<IOException>(() => ModPatchManager.Uninstall(applyResult.RestoreManifestPath, gameRoot));
            }
            finally
            {
                ModPatchManager.OnBeforeRestoreTargetForTesting = null;
            }

            Assert.Equal(appliedSnapshot, SnapshotDirectorySha256(gameRoot));

            // 6. Full clean Uninstall restores exact original SHA-256 on all files & deletes added file + dir
            ModRestoreResult uninstallResult = ModPatchManager.Uninstall(
                applyResult.RestoreManifestPath,
                gameRoot,
                new ModPatchRestoreOptions(DeleteBackupAfterRestore: true, AllowExternalModifications: false));

            Assert.Equal(3, uninstallResult.RestoredFileCount);
            Assert.Equal(1, uninstallResult.RemovedAddedFileCount);
            Assert.Empty(uninstallResult.ExternalModificationsDetected!);
            Assert.Equal(originalSnapshot, SnapshotDirectorySha256(gameRoot));
            Assert.Equal(origText60005, ReadTextAssetBytes(bundle60005, textPathId60005));
            Assert.False(Directory.Exists(Path.Combine(gameRoot, "Data", "02_extra")));
            Assert.False(Directory.Exists(applyResult.BackupDirectory));
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }

    [Fact]
    public void UnpackedDirectorySafetyInspection_BlocksExecutablesNestedUnityPackagesAndSymlinks()
    {
        var temp = Directory.CreateTempSubdirectory("as-patch-dirsec-");
        try
        {
            string pkgDir = Path.Combine(temp.FullName, "unpacked_pkg");
            string filesDir = Path.Combine(pkgDir, ModPatchPackage.FilesDirectoryName, "Data");
            Directory.CreateDirectory(filesDir);

            byte[] okData = "clean-asset-bytes"u8.ToArray();
            string okSha = Convert.ToHexStringLower(SHA256.HashData(okData));
            File.WriteAllBytes(Path.Combine(filesDir, "ok.dat"), okData);
            File.WriteAllBytes(Path.Combine(pkgDir, ModPatchPackage.ManifestFileName), BuildSimpleManifestBytes("dir.sec", "Data/ok.dat", okSha, okData.Length));

            // Clean unpacked directory passes safety inspection
            ModPatchSafetyReport cleanReport = ModPatchPackage.InspectPackageSafety(pkgDir);
            Assert.True(cleanReport.IsSafe);
            Assert.False(cleanReport.IsArchive);
            Assert.Empty(cleanReport.Issues);

            // Adding a nested .unitypackage (GZIP magic) is blocked by default MaxNestedArchiveDepth = 0
            string nestedUnityPkg = Path.Combine(filesDir, "nested.unitypackage");
            using (var fs = File.Create(nestedUnityPkg))
            using (var gz = new GZipStream(fs, CompressionLevel.Optimal))
            {
                gz.Write("fake-unitypackage-tar-payload"u8.ToArray());
            }
            ModPatchSafetyReport nestedReport = ModPatchPackage.InspectPackageSafety(pkgDir);
            Assert.False(nestedReport.IsSafe);
            Assert.Contains(nestedReport.Issues, i => i.Kind == ModPatchSafetyIssueKind.NestedArchiveDepthExceeded);
            File.Delete(nestedUnityPkg);

            // Adding a script file inside unpacked directory is blocked by default
            string scriptPath = Path.Combine(filesDir, "post_install.sh");
            File.WriteAllText(scriptPath, "#!/bin/sh\necho should-never-run\n", new UTF8Encoding(false));
            ModPatchSafetyReport scriptReport = ModPatchPackage.InspectPackageSafety(pkgDir);
            Assert.False(scriptReport.IsSafe);
            Assert.True(scriptReport.HasExecutableArtifacts);
            Assert.Contains(scriptReport.Issues, i => i.Kind == ModPatchSafetyIssueKind.ExecutableOrScriptArtifactDetected);
            File.Delete(scriptPath);

            // Symlink inside unpacked directory pointing outside is blocked (best-effort create on Windows without Developer Mode)
            string outsideSecret = Path.Combine(temp.FullName, "outside_secret.txt");
            File.WriteAllText(outsideSecret, "secret-outside-package");
            string symlinkFile = Path.Combine(filesDir, "escape_link.dat");
            bool symlinkCreated = false;
            try
            {
                File.CreateSymbolicLink(symlinkFile, outsideSecret);
                symlinkCreated = true;
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or PlatformNotSupportedException)
            {
                symlinkCreated = false;
            }

            if (symlinkCreated)
            {
                ModPatchSafetyReport linkReport = ModPatchPackage.InspectPackageSafety(pkgDir);
                Assert.False(linkReport.IsSafe);
                Assert.Contains(linkReport.Issues, i => i.Kind == ModPatchSafetyIssueKind.SymlinkDetected);
                File.Delete(symlinkFile);
            }
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }

    [Fact]
    public void ZipBombAndLyingHeaderBypass_EqualCompressedSizeAndForgedCrc32_AreBlockedViaRawDeflateStream()
    {
        var temp = Directory.CreateTempSubdirectory("as-patch-rawdeflate-");
        try
        {
            byte[] zeroBomb = new byte[1024 * 1024];
            string zeroBombSha = Convert.ToHexStringLower(SHA256.HashData(zeroBomb));

            // 1. Forged UncompressedSize == CompressedLength AND Crc32 == 0 (bypassed ZipArchiveEntry.Open truncation)
            string zeroCrcBombPath = Path.Combine(temp.FullName, "forged_equal_zero_crc.asmod");
            WriteRawZip(zeroCrcBombPath, new Dictionary<string, byte[]>
            {
                [ModPatchPackage.ManifestFileName] = BuildSimpleManifestBytes("bomb.zero.crc", "Data/bomb.dat", zeroBombSha, 1),
                ["files/Data/bomb.dat"] = zeroBomb
            }, CompressionLevel.SmallestSize);

            uint compressedLen = GetZipEntryCompressedLength(zeroCrcBombPath, "files/Data/bomb.dat");
            RewriteManifestSizeAndForgeEntry(zeroCrcBombPath, "files/Data/bomb.dat", forgedUncompressedSize: compressedLen, forgedCrc32: 0u);

            ModPatchSafetyReport reportZeroCrc = ModPatchPackage.InspectPackageSafety(zeroCrcBombPath);
            Assert.False(reportZeroCrc.IsSafe);
            Assert.Contains(reportZeroCrc.Issues, i =>
                i.Kind is ModPatchSafetyIssueKind.CorruptArchiveOrHeaderMismatch
                    or ModPatchSafetyIssueKind.CompressionRatioExceeded);

            // 2. Forged UncompressedSize == CompressedLength AND Crc32 == CRC32(first compressedLen zero bytes)
            string matchingPrefixCrcPath = Path.Combine(temp.FullName, "forged_equal_prefix_crc.asmod");
            WriteRawZip(matchingPrefixCrcPath, new Dictionary<string, byte[]>
            {
                [ModPatchPackage.ManifestFileName] = BuildSimpleManifestBytes("bomb.prefix.crc", "Data/bomb.dat", zeroBombSha, 1),
                ["files/Data/bomb.dat"] = zeroBomb
            }, CompressionLevel.SmallestSize);

            uint prefixCrc = ComputeTestCrc32(new byte[compressedLen]);
            RewriteManifestSizeAndForgeEntry(matchingPrefixCrcPath, "files/Data/bomb.dat", forgedUncompressedSize: compressedLen, forgedCrc32: prefixCrc);

            ModPatchSafetyReport reportPrefixCrc = ModPatchPackage.InspectPackageSafety(matchingPrefixCrcPath);
            Assert.False(reportPrefixCrc.IsSafe);
            Assert.Contains(reportPrefixCrc.Issues, i =>
                i.Kind is ModPatchSafetyIssueKind.CorruptArchiveOrHeaderMismatch
                    or ModPatchSafetyIssueKind.CompressionRatioExceeded);

            // 3. Non-empty entry with valid length but forged Crc32 == 0 must fail unconditional CRC-32 verification
            byte[] normalBytes = "non-empty-payload-with-zero-crc"u8.ToArray();
            string normalSha = Convert.ToHexStringLower(SHA256.HashData(normalBytes));
            string forgedZeroCrcNormal = Path.Combine(temp.FullName, "forged_zero_crc_normal.asmod");
            WriteRawZip(forgedZeroCrcNormal, new Dictionary<string, byte[]>
            {
                [ModPatchPackage.ManifestFileName] = BuildSimpleManifestBytes("bad.crc", "Data/normal.dat", normalSha, normalBytes.Length),
                ["files/Data/normal.dat"] = normalBytes
            }, CompressionLevel.Optimal);
            ForgeZipEntryHeader(forgedZeroCrcNormal, "files/Data/normal.dat", (uint)normalBytes.Length, forgedCrc32: 0u);

            ModPatchSafetyReport zeroCrcNormalReport = ModPatchPackage.InspectPackageSafety(forgedZeroCrcNormal);
            Assert.False(zeroCrcNormalReport.IsSafe);
            Assert.Contains(zeroCrcNormalReport.Issues, i => i.Kind == ModPatchSafetyIssueKind.CorruptArchiveOrHeaderMismatch);

            // 4. Genuine 0-byte entry (UncompressedSize == 0, Crc32 == 0) must still pass cleanly
            byte[] emptyBytes = Array.Empty<byte>();
            string emptySha = Convert.ToHexStringLower(SHA256.HashData(emptyBytes));
            string emptyEntryZip = Path.Combine(temp.FullName, "valid_empty_entry.asmod");
            WriteRawZip(emptyEntryZip, new Dictionary<string, byte[]>
            {
                [ModPatchPackage.ManifestFileName] = BuildSimpleManifestBytes("valid.empty", "Data/empty.dat", emptySha, 0),
                ["files/Data/empty.dat"] = emptyBytes
            }, CompressionLevel.Optimal);

            ModPatchSafetyReport emptyReport = ModPatchPackage.InspectPackageSafety(emptyEntryZip);
            Assert.True(emptyReport.IsSafe);
            Assert.Empty(emptyReport.Issues);
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }

    [Fact]
    public void DisguisedHighOffsetPe_VersionedSo_OpaqueArchives_AndNestedGzipTarInspection_AreEnforced()
    {
        var temp = Directory.CreateTempSubdirectory("as-patch-deepsec-");
        try
        {
            byte[] okData = "benign-data"u8.ToArray();
            string okSha = Convert.ToHexStringLower(SHA256.HashData(okData));

            // 1. Disguised PE with e_lfanew = 0x420 (> 1024 header probe window) in ZIP and unpacked dir
            byte[] highOffsetPe = BuildPeHeaderAtOffset(0x420);
            string highPeZip = Path.Combine(temp.FullName, "high_offset_pe.asmod");
            WriteRawZip(highPeZip, new Dictionary<string, byte[]>
            {
                [ModPatchPackage.ManifestFileName] = BuildSimpleManifestBytes("pe.high", "Data/ok.dat", okSha, okData.Length),
                ["files/Data/ok.dat"] = okData,
                ["files/Data/disguised_high_pe.dat"] = highOffsetPe
            }, CompressionLevel.Optimal);

            ModPatchSafetyReport highPeZipReport = ModPatchPackage.InspectPackageSafety(highPeZip);
            Assert.False(highPeZipReport.IsSafe);
            Assert.Contains(highPeZipReport.Issues, i =>
                i.Kind == ModPatchSafetyIssueKind.ExecutableOrScriptArtifactDetected
                && i.EntryPath == "files/Data/disguised_high_pe.dat");

            string unpackedPeDir = Path.Combine(temp.FullName, "unpacked_high_pe");
            Directory.CreateDirectory(Path.Combine(unpackedPeDir, ModPatchPackage.FilesDirectoryName, "Data"));
            File.WriteAllBytes(Path.Combine(unpackedPeDir, ModPatchPackage.ManifestFileName), BuildSimpleManifestBytes("pe.dir", "Data/ok.dat", okSha, okData.Length));
            File.WriteAllBytes(Path.Combine(unpackedPeDir, ModPatchPackage.FilesDirectoryName, "Data", "ok.dat"), okData);
            File.WriteAllBytes(Path.Combine(unpackedPeDir, ModPatchPackage.FilesDirectoryName, "Data", "disguised_high_pe.dat"), highOffsetPe);

            ModPatchSafetyReport highPeDirReport = ModPatchPackage.InspectPackageSafety(unpackedPeDir);
            Assert.False(highPeDirReport.IsSafe);
            Assert.Contains(highPeDirReport.Issues, i => i.Kind == ModPatchSafetyIssueKind.ExecutableOrScriptArtifactDetected);

            // 2. Versioned .so.<digits>, .command, and .scpt extensions are blocked; benign notes.so.txt is allowed
            string extZip = Path.Combine(temp.FullName, "versioned_so_and_macos_scripts.asmod");
            WriteRawZip(extZip, new Dictionary<string, byte[]>
            {
                [ModPatchPackage.ManifestFileName] = BuildSimpleManifestBytes("ext.mod", "Data/notes.so.txt", okSha, okData.Length),
                ["files/Data/notes.so.txt"] = okData,
                ["files/lib/libnative.so.1"] = "so1"u8.ToArray(),
                ["files/lib/libnative.so.1.2.3"] = "so123"u8.ToArray(),
                ["files/scripts/launch.command"] = "echo hi"u8.ToArray(),
                ["files/scripts/helper.scpt"] = "script"u8.ToArray()
            });

            ModPatchSafetyReport extReport = ModPatchPackage.InspectPackageSafety(extZip);
            Assert.False(extReport.IsSafe);
            Assert.Equal(4, extReport.Issues.Count(i => i.Kind == ModPatchSafetyIssueKind.ExecutableOrScriptArtifactDetected));
            Assert.DoesNotContain(extReport.Issues, i => i.EntryPath == "files/Data/notes.so.txt");

            // 3. Opaque non-ZIP/non-GZIP nested archives (.7z / .rar / .bz2 / .xz) fail closed even when MaxNestedArchiveDepth >= 1
            byte[] sevenZipMagic = new byte[] { 0x37, 0x7A, 0xBC, 0xAF, 0x27, 0x1C, 0, 4, 0, 0 };
            string sevenZipSha = Convert.ToHexStringLower(SHA256.HashData(sevenZipMagic));
            string opaqueNestedZip = Path.Combine(temp.FullName, "opaque_7z.asmod");
            WriteRawZip(opaqueNestedZip, new Dictionary<string, byte[]>
            {
                [ModPatchPackage.ManifestFileName] = BuildSimpleManifestBytes("opaque.mod", "Data/archive.7z", sevenZipSha, sevenZipMagic.Length),
                ["files/Data/archive.7z"] = sevenZipMagic
            });

            ModPatchSafetyReport opaqueReport = ModPatchPackage.InspectPackageSafety(
                opaqueNestedZip,
                new ModPatchSafetyLimits(MaxNestedArchiveDepth: 2));
            Assert.False(opaqueReport.IsSafe);
            Assert.Contains(opaqueReport.Issues, i => i.Kind == ModPatchSafetyIssueKind.UninspectableNestedArchive);

            // 4. Nested GZIP wrapping disguised ELF binary or nested ZIP exceeding depth is caught when MaxNestedArchiveDepth == 1
            byte[] gzElf = CompressGzip(new byte[] { 0x7F, (byte)'E', (byte)'L', (byte)'F', 2, 1, 1, 0, 0, 0 });
            string gzElfSha = Convert.ToHexStringLower(SHA256.HashData(gzElf));
            string gzElfPkg = Path.Combine(temp.FullName, "gz_elf.asmod");
            WriteRawZip(gzElfPkg, new Dictionary<string, byte[]>
            {
                [ModPatchPackage.ManifestFileName] = BuildSimpleManifestBytes("gz.elf", "Data/blob.gz", gzElfSha, gzElf.Length),
                ["files/Data/blob.gz"] = gzElf
            });
            ModPatchSafetyReport gzElfReport = ModPatchPackage.InspectPackageSafety(
                gzElfPkg,
                new ModPatchSafetyLimits(MaxNestedArchiveDepth: 1));
            Assert.False(gzElfReport.IsSafe);
            Assert.Contains(gzElfReport.Issues, i => i.Kind == ModPatchSafetyIssueKind.ExecutableOrScriptArtifactDetected);

            byte[] gzWrappingZip = CompressGzip(BuildInMemoryZip(new Dictionary<string, byte[]> { ["a.txt"] = "hello"u8.ToArray() }));
            string gzZipSha = Convert.ToHexStringLower(SHA256.HashData(gzWrappingZip));
            string gzZipPkg = Path.Combine(temp.FullName, "gz_wrapping_zip.asmod");
            WriteRawZip(gzZipPkg, new Dictionary<string, byte[]>
            {
                [ModPatchPackage.ManifestFileName] = BuildSimpleManifestBytes("gz.zip", "Data/inner.gz", gzZipSha, gzWrappingZip.Length),
                ["files/Data/inner.gz"] = gzWrappingZip
            });
            ModPatchSafetyReport gzZipReport = ModPatchPackage.InspectPackageSafety(
                gzZipPkg,
                new ModPatchSafetyLimits(MaxNestedArchiveDepth: 1));
            Assert.False(gzZipReport.IsSafe);
            Assert.Contains(gzZipReport.Issues, i => i.Kind == ModPatchSafetyIssueKind.NestedArchiveDepthExceeded);

            // 5. Nested .unitypackage (.tar.gz) inspects TAR member names, symlinks, traversal, and disguised executables
            byte[] cleanTarGz = CompressGzip(BuildUstarTar(new[]
            {
                ("assets/readme.txt", (byte)'0', "clean tar content"u8.ToArray())
            }));
            string cleanTarGzSha = Convert.ToHexStringLower(SHA256.HashData(cleanTarGz));
            string cleanUnityPkg = Path.Combine(temp.FullName, "clean_unitypkg.asmod");
            WriteRawZip(cleanUnityPkg, new Dictionary<string, byte[]>
            {
                [ModPatchPackage.ManifestFileName] = BuildSimpleManifestBytes("tar.clean", "Data/pack.unitypackage", cleanTarGzSha, cleanTarGz.Length),
                ["files/Data/pack.unitypackage"] = cleanTarGz
            });
            ModPatchSafetyReport cleanTarReport = ModPatchPackage.InspectPackageSafety(
                cleanUnityPkg,
                new ModPatchSafetyLimits(MaxNestedArchiveDepth: 1));
            Assert.True(cleanTarReport.IsSafe);

            byte[] evilTarGz = CompressGzip(BuildUstarTar(new[]
            {
                ("../tar_escape.txt", (byte)'0', "escaped"u8.ToArray()),
                ("assets/dropper.ps1", (byte)'0', "Write-Host bad"u8.ToArray()),
                ("assets/link_out", (byte)'2', Array.Empty<byte>()),
                ("assets/disguised_pe.dat", (byte)'0', highOffsetPe)
            }));
            string evilTarGzSha = Convert.ToHexStringLower(SHA256.HashData(evilTarGz));
            string evilUnityPkg = Path.Combine(temp.FullName, "evil_unitypkg.asmod");
            WriteRawZip(evilUnityPkg, new Dictionary<string, byte[]>
            {
                [ModPatchPackage.ManifestFileName] = BuildSimpleManifestBytes("tar.evil", "Data/evil.unitypackage", evilTarGzSha, evilTarGz.Length),
                ["files/Data/evil.unitypackage"] = evilTarGz
            });
            ModPatchSafetyReport evilTarReport = ModPatchPackage.InspectPackageSafety(
                evilUnityPkg,
                new ModPatchSafetyLimits(MaxNestedArchiveDepth: 1));
            Assert.False(evilTarReport.IsSafe);
            Assert.Contains(evilTarReport.Issues, i => i.Kind == ModPatchSafetyIssueKind.UnsafePath);
            Assert.Contains(evilTarReport.Issues, i => i.Kind == ModPatchSafetyIssueKind.SymlinkDetected);
            Assert.Equal(2, evilTarReport.Issues.Count(i => i.Kind == ModPatchSafetyIssueKind.ExecutableOrScriptArtifactDetected));
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }

    [Fact]
    public void RestoreCore_BackupDeleteFailureDoesNotDestroyRestoredFiles_AndMidRestoreConcurrentEditIsBlocked()
    {
        var temp = Directory.CreateTempSubdirectory("as-patch-restore-hardening-");
        try
        {
            string gameRoot = Path.Combine(temp.FullName, "Game");
            Directory.CreateDirectory(Path.Combine(gameRoot, "Data"));
            string fileA = Path.Combine(gameRoot, "Data", "01_alpha.bin");
            string fileB = Path.Combine(gameRoot, "Data", "02_beta.bin");
            File.WriteAllBytes(fileA, "orig-alpha-bytes"u8.ToArray());
            File.WriteAllBytes(fileB, "orig-beta-bytes"u8.ToArray());

            Dictionary<string, string> origSnapshot = SnapshotDirectorySha256(gameRoot);

            string stagedA = Path.Combine(temp.FullName, "modA.bin");
            string stagedB = Path.Combine(temp.FullName, "modB.bin");
            string stagedAdded = Path.Combine(temp.FullName, "added.txt");
            File.WriteAllBytes(stagedA, "patched-alpha-bytes"u8.ToArray());
            File.WriteAllBytes(stagedB, "patched-beta-bytes"u8.ToArray());
            File.WriteAllBytes(stagedAdded, "added-file-bytes"u8.ToArray());

            string pkgPath = Path.Combine(temp.FullName, "restore_hard.asmod");
            ModPatchPackage.CreatePackage(
                gameRoot,
                new[]
                {
                    new ModPatchStagedFile("Data/01_alpha.bin", stagedA),
                    new ModPatchStagedFile("Data/02_beta.bin", stagedB),
                    new ModPatchStagedFile("Data/03_added.txt", stagedAdded)
                },
                new ModPatchMetadata("restore.hard", "Restore Hardening Mod", "1.0.0"),
                pkgPath);

            string backupRoot = Path.Combine(temp.FullName, "Backups");
            ModApplyResult applyRes = ModPatchManager.Apply(pkgPath, gameRoot, backupRoot);

            // 1. Concurrent external modification occurring mid-Uninstall (between file 1 and file 2) must abort & roll back file 1
            byte[] concurrentEditB = "concurrent-external-edit-on-beta"u8.ToArray();
            try
            {
                ModPatchManager.OnBeforeRestoreTargetForTesting = rel =>
                {
                    if (rel == "Data/02_beta.bin")
                    {
                        File.WriteAllBytes(fileB, concurrentEditB);
                    }
                };

                Assert.Throws<InvalidOperationException>(() =>
                    ModPatchManager.Uninstall(applyRes.RestoreManifestPath, gameRoot));
            }
            finally
            {
                ModPatchManager.OnBeforeRestoreTargetForTesting = null;
            }

            // File 1 must be rolled back to its pre-uninstall patched state, and file 2's external edit must NOT be clobbered!
            Assert.Equal("patched-alpha-bytes"u8.ToArray(), File.ReadAllBytes(fileA));
            Assert.Equal(concurrentEditB, File.ReadAllBytes(fileB));
            Assert.True(File.Exists(Path.Combine(gameRoot, "Data", "03_added.txt")));

            // 2. Post-restore backup deletion failure (even when a target file did not exist before restore)
            //    must NEVER invoke RollbackFailedRestore or delete the restored target files!
            File.Delete(fileA); // !snap.Existed case for fileA
            try
            {
                ModPatchManager.OnBeforeDeleteBackupAfterRestoreForTesting = _ =>
                    throw new IOException("Simulated backup directory lock during post-restore cleanup.");

                var ex = Assert.Throws<IOException>(() => ModPatchManager.Restore(
                    applyRes.RestoreManifestPath,
                    gameRoot,
                    new ModPatchRestoreOptions(DeleteBackupAfterRestore: true, AllowExternalModifications: true)));
                Assert.Contains("Simulated backup directory lock", ex.Message);
            }
            finally
            {
                ModPatchManager.OnBeforeDeleteBackupAfterRestoreForTesting = null;
            }

            // Every target file MUST remain cleanly restored to exact original SHA-256 (fileA was NOT deleted!)
            Assert.Equal(origSnapshot, SnapshotDirectorySha256(gameRoot));
            Assert.False(File.Exists(Path.Combine(gameRoot, "Data", "03_added.txt")));
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }

    [Fact]
    public void AllowAlreadyApplied_AlignsSimulateApplyAndApplyForOverrideAndAddEntries_AndPreservesPreExistingAddOnRollback()
    {
        var temp = Directory.CreateTempSubdirectory("as-patch-reapply-");
        try
        {
            string gameRoot = Path.Combine(temp.FullName, "Game");
            Directory.CreateDirectory(Path.Combine(gameRoot, "Data"));
            string fileOverride = Path.Combine(gameRoot, "Data", "02_override.bin");
            File.WriteAllBytes(fileOverride, "orig-override-bytes"u8.ToArray());

            string stagedAdd = Path.Combine(temp.FullName, "add.txt");
            string stagedOverride = Path.Combine(temp.FullName, "override.bin");
            File.WriteAllBytes(stagedAdd, "added-file-payload"u8.ToArray());
            File.WriteAllBytes(stagedOverride, "patched-override-bytes"u8.ToArray());

            string pkgPath = Path.Combine(temp.FullName, "reapply.asmod");
            ModPatchPackage.CreatePackage(
                gameRoot,
                new[]
                {
                    new ModPatchStagedFile("Data/01_added.txt", stagedAdd),
                    new ModPatchStagedFile("Data/02_override.bin", stagedOverride)
                },
                new ModPatchMetadata("reapply.mod", "Reapply Mod", "1.0.0"),
                pkgPath);

            string backupRoot = Path.Combine(temp.FullName, "Backups");
            ModPatchManager.Apply(pkgPath, gameRoot, backupRoot);
            Dictionary<string, string> appliedSnapshot = SnapshotDirectorySha256(gameRoot);

            var allowReapplyOpts = new ModPatchApplyOptions(
                BackupRootDirectory: backupRoot,
                AllowAlreadyApplied: true);

            // SimulateApply predicts CanApply == true when AllowAlreadyApplied == true
            ModPatchSimulationReport sim = ModPatchManager.SimulateApply(pkgPath, gameRoot, allowReapplyOpts);
            Assert.True(sim.IsAlreadyApplied);
            Assert.True(sim.CanApply);

            // If fault occurs on 2nd entry during re-apply, rollback MUST NOT delete pre-existing already-applied Add file!
            try
            {
                ModPatchManager.OnBeforeWriteTargetForTesting = rel =>
                {
                    if (rel == "Data/02_override.bin")
                    {
                        throw new IOException("Injected fault during re-apply.");
                    }
                };

                Assert.Throws<IOException>(() => ModPatchManager.Apply(pkgPath, gameRoot, backupRoot, allowReapplyOpts));
            }
            finally
            {
                ModPatchManager.OnBeforeWriteTargetForTesting = null;
            }

            Assert.Equal(appliedSnapshot, SnapshotDirectorySha256(gameRoot));

            // Clean Apply with AllowAlreadyApplied == true succeeds (aligned with SimulateApply!)
            ModApplyResult reapplyRes = ModPatchManager.Apply(pkgPath, gameRoot, backupRoot, allowReapplyOpts);
            Assert.True(File.Exists(reapplyRes.RestoreManifestPath));
            Assert.Equal(appliedSnapshot, SnapshotDirectorySha256(gameRoot));
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }

    private static (string SerializedFileName, long PathId, byte[] ScriptBytes) DiscoverFirstTextAsset(string bundlePath)
    {
        using var am = new AssetsManager();
        am.LoadFiles(bundlePath);
        var sf = Assert.Single(am.assetsFileList);
        var textAsset = sf.Objects.OfType<TextAsset>().First();
        return (sf.fileName, textAsset.m_PathID, textAsset.m_Script.ToArray());
    }

    private static byte[] ReadTextAssetBytes(string bundlePath, long pathId)
    {
        using var am = new AssetsManager();
        am.LoadFiles(bundlePath);
        var sf = Assert.Single(am.assetsFileList);
        var textAsset = sf.Objects.OfType<TextAsset>().Single(t => t.m_PathID == pathId);
        return textAsset.m_Script.ToArray();
    }

    private static Dictionary<string, string> SnapshotDirectorySha256(string rootDir)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (string filePath in Directory.EnumerateFiles(rootDir, "*", SearchOption.AllDirectories)
            .OrderBy(static p => p, StringComparer.Ordinal))
        {
            string rel = Path.GetRelativePath(rootDir, filePath).Replace('\\', '/');
            using var fs = File.OpenRead(filePath);
            map[rel] = Convert.ToHexStringLower(SHA256.HashData(fs));
        }
        return map;
    }

    private static byte[] BuildSimpleManifestBytes(string id, string relativePath, string patchedSha, long patchedSize)
    {
        return Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
        {
            schemaVersion = 2,
            id,
            name = id,
            version = "1.0.0",
            createdUtc = DateTimeOffset.UtcNow,
            entries = new[]
            {
                new
                {
                    relativePath,
                    operation = "Add",
                    patchedSha256 = patchedSha,
                    patchedSize
                }
            }
        }));
    }

    private static void WriteRawZip(
        string zipPath,
        Dictionary<string, byte[]> entries,
        CompressionLevel compression = CompressionLevel.NoCompression)
    {
        using var fs = File.Create(zipPath);
        using var archive = new ZipArchive(fs, ZipArchiveMode.Create, leaveOpen: false, entryNameEncoding: Encoding.UTF8);
        foreach (var kvp in entries)
        {
            var e = archive.CreateEntry(kvp.Key, compression);
            using var es = e.Open();
            es.Write(kvp.Value);
        }
    }

    private static byte[] BuildInMemoryZip(Dictionary<string, byte[]> entries)
    {
        using var ms = new MemoryStream();
        using (var archive = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true, entryNameEncoding: Encoding.UTF8))
        {
            foreach (var kvp in entries)
            {
                var e = archive.CreateEntry(kvp.Key, CompressionLevel.Optimal);
                using var es = e.Open();
                es.Write(kvp.Value);
            }
        }
        return ms.ToArray();
    }

    private static byte[] BuildMinimalPeHeader() => BuildPeHeaderAtOffset(0x40);

    private static byte[] BuildPeHeaderAtOffset(int peOffset)
    {
        byte[] pe = new byte[peOffset + 64];
        pe[0] = (byte)'M';
        pe[1] = (byte)'Z';
        BinaryPrimitives.WriteInt32LittleEndian(pe.AsSpan(0x3C, 4), peOffset);
        pe[peOffset] = (byte)'P';
        pe[peOffset + 1] = (byte)'E';
        pe[peOffset + 2] = 0;
        pe[peOffset + 3] = 0;
        return pe;
    }

    private static byte[] CompressGzip(byte[] payload)
    {
        using var ms = new MemoryStream();
        using (var gz = new GZipStream(ms, CompressionLevel.Optimal, leaveOpen: true))
        {
            gz.Write(payload);
        }
        return ms.ToArray();
    }

    private static byte[] BuildUstarTar(IEnumerable<(string Name, byte TypeFlag, byte[] Payload)> entries)
    {
        using var ms = new MemoryStream();
        foreach (var (name, typeFlag, payload) in entries)
        {
            byte[] header = new byte[512];
            byte[] nameBytes = Encoding.UTF8.GetBytes(name);
            Buffer.BlockCopy(nameBytes, 0, header, 0, Math.Min(100, nameBytes.Length));
            Encoding.ASCII.GetBytes("0000644\0").CopyTo(header, 100);
            Encoding.ASCII.GetBytes("0000000\0").CopyTo(header, 108);
            Encoding.ASCII.GetBytes("0000000\0").CopyTo(header, 116);
            string sizeOctal = Convert.ToString(payload.Length, 8).PadLeft(11, '0') + "\0";
            Encoding.ASCII.GetBytes(sizeOctal).CopyTo(header, 124);
            Encoding.ASCII.GetBytes("00000000000\0").CopyTo(header, 136);
            for (int i = 148; i < 156; i++)
            {
                header[i] = (byte)' ';
            }
            header[156] = typeFlag;
            Encoding.ASCII.GetBytes("ustar\0").CopyTo(header, 257);
            Encoding.ASCII.GetBytes("00").CopyTo(header, 263);

            int checksum = 0;
            for (int i = 0; i < 512; i++)
            {
                checksum += header[i];
            }
            string chkOctal = Convert.ToString(checksum, 8).PadLeft(6, '0') + "\0 ";
            Encoding.ASCII.GetBytes(chkOctal).CopyTo(header, 148);

            ms.Write(header);
            if (payload.Length > 0)
            {
                ms.Write(payload);
                int pad = (512 - (payload.Length % 512)) % 512;
                if (pad > 0)
                {
                    ms.Write(new byte[pad]);
                }
            }
        }

        // Standard TAR end-of-archive marker (two 512-byte zero blocks)
        ms.Write(new byte[1024]);
        return ms.ToArray();
    }

    private static uint GetZipEntryCompressedLength(string zipPath, string entryName)
    {
        using var archive = ZipFile.OpenRead(zipPath);
        var entry = archive.GetEntry(entryName);
        Assert.NotNull(entry);
        return (uint)entry!.CompressedLength;
    }

    private static uint ComputeTestCrc32(ReadOnlySpan<byte> data)
    {
        uint crc = 0xFFFFFFFFu;
        for (int i = 0; i < data.Length; i++)
        {
            crc ^= data[i];
            for (int b = 0; b < 8; b++)
            {
                crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB88320u : crc >> 1;
            }
        }
        return ~crc;
    }

    private static void RewriteManifestSizeAndForgeEntry(
        string zipPath,
        string entryName,
        uint forgedUncompressedSize,
        uint forgedCrc32)
    {
        // Rewrite archive keeping exact compressed bomb data while setting manifest patchedSize = forgedUncompressedSize
        byte[] originalBomb;
        using (var arc = ZipFile.OpenRead(zipPath))
        {
            using var ms = new MemoryStream();
            using var s = arc.GetEntry(entryName)!.Open();
            s.CopyTo(ms);
            originalBomb = ms.ToArray();
        }

        string bombSha = Convert.ToHexStringLower(SHA256.HashData(originalBomb));
        string relPath = entryName.StartsWith("files/", StringComparison.Ordinal)
            ? entryName.Substring("files/".Length)
            : entryName;

        WriteRawZip(zipPath, new Dictionary<string, byte[]>
        {
            [ModPatchPackage.ManifestFileName] = BuildSimpleManifestBytes("forged.mod", relPath, bombSha, forgedUncompressedSize),
            [entryName] = originalBomb
        }, CompressionLevel.SmallestSize);

        ForgeZipEntryHeader(zipPath, entryName, forgedUncompressedSize, forgedCrc32);
    }

    /// <summary>
    /// Patches the ZIP central directory and local file header uncompressed-size (and optionally CRC-32)
    /// fields for a target entry to simulate a crafted archive with a lying header.
    /// </summary>
    private static void ForgeZipUncompressedSizeHeader(string zipPath, string entryName, uint forgedUncompressedSize)
    {
        ForgeZipEntryHeader(zipPath, entryName, forgedUncompressedSize, forgedCrc32: null);
    }

    private static void ForgeZipEntryHeader(string zipPath, string entryName, uint forgedUncompressedSize, uint? forgedCrc32)
    {
        byte[] zipBytes = File.ReadAllBytes(zipPath);
        byte[] nameBytes = Encoding.UTF8.GetBytes(entryName);

        // Patch local file header (PK\x03\x04): CRC at +14, uncompressed size at +22, filename starts at +30
        for (int i = 0; i <= zipBytes.Length - 30 - nameBytes.Length; i++)
        {
            if (zipBytes[i] == 0x50 && zipBytes[i + 1] == 0x4B && zipBytes[i + 2] == 0x03 && zipBytes[i + 3] == 0x04)
            {
                ushort fnLen = BinaryPrimitives.ReadUInt16LittleEndian(zipBytes.AsSpan(i + 26, 2));
                if (fnLen == nameBytes.Length && zipBytes.AsSpan(i + 30, fnLen).SequenceEqual(nameBytes))
                {
                    if (forgedCrc32.HasValue)
                    {
                        BinaryPrimitives.WriteUInt32LittleEndian(zipBytes.AsSpan(i + 14, 4), forgedCrc32.Value);
                    }
                    BinaryPrimitives.WriteUInt32LittleEndian(zipBytes.AsSpan(i + 22, 4), forgedUncompressedSize);
                }
            }
        }

        // Patch central directory header (PK\x01\x02): CRC at +16, uncompressed size at +24, filename starts at +46
        for (int i = 0; i <= zipBytes.Length - 46 - nameBytes.Length; i++)
        {
            if (zipBytes[i] == 0x50 && zipBytes[i + 1] == 0x4B && zipBytes[i + 2] == 0x01 && zipBytes[i + 3] == 0x02)
            {
                ushort fnLen = BinaryPrimitives.ReadUInt16LittleEndian(zipBytes.AsSpan(i + 28, 2));
                if (fnLen == nameBytes.Length && zipBytes.AsSpan(i + 46, fnLen).SequenceEqual(nameBytes))
                {
                    if (forgedCrc32.HasValue)
                    {
                        BinaryPrimitives.WriteUInt32LittleEndian(zipBytes.AsSpan(i + 16, 4), forgedCrc32.Value);
                    }
                    BinaryPrimitives.WriteUInt32LittleEndian(zipBytes.AsSpan(i + 24, 4), forgedUncompressedSize);
                }
            }
        }

        File.WriteAllBytes(zipPath, zipBytes);
    }
}

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using AssetStudio;
using AssetStudio.Analysis;
using Xunit;

namespace AssetStudio.Tests
{
    public sealed class PortableSnapshotAndBuildComparisonTests
    {
        private static readonly string FakeHashA = new string('a', 64);
        private static readonly string FakeHashB = new string('b', 64);
        private static readonly string FakeHashC = new string('c', 64);
        private static readonly string FakeHashD = new string('d', 64);
        private static readonly string FakeHashE = new string('e', 64);
        private static readonly string FakeHashF = new string('f', 64);

        [Fact]
        public void PortableJsonRoundtrip_PreservesSnapshotDeterministicallyWithoutAbsolutePathLeakage()
        {
            using var dir = new TempDirectory();
            var nested = Path.Combine(dir.Path, "sub", "data");
            Directory.CreateDirectory(nested);
            File.WriteAllBytes(
                Path.Combine(nested, "level0.assets"),
                SyntheticSerializedFile.BuildTextAssets(new[] { (1L, "Alpha", "payload-alpha"), (2L, "Beta", "payload-beta") }, out _));

            var snapshot = PortableBuildSnapshotBuilder.CreateFromDirectory(
                dir.Path,
                new PortableSnapshotOptions { IncludeContentHashes = true });

            var validation = PortableBuildSnapshotBuilder.ValidateIntegrity(snapshot);
            Assert.True(validation.IsValid, string.Join("; ", validation.Errors));
            Assert.Equal(PortableBuildSnapshot.CurrentSchemaVersion, snapshot.SchemaVersion);
            Assert.True(snapshot.IncludesContentHashes);
            Assert.Equal("2022.3.20f1", snapshot.EngineVersion);
            Assert.Single(snapshot.Files);
            Assert.Equal("sub/data/level0.assets", snapshot.Files[0].RelativePath);
            Assert.Equal(2, snapshot.Assets.Count);
            Assert.All(snapshot.Assets, a =>
            {
                Assert.Equal("sub/data/level0.assets", a.RelativeFilePath);
                Assert.False(string.IsNullOrEmpty(a.StructuralFingerprint));
                Assert.False(string.IsNullOrEmpty(a.ContentHash));
            });

            var json = PortableBuildSnapshotBuilder.ToJson(snapshot);
            Assert.DoesNotContain(dir.Path, json, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("\\", json, StringComparison.Ordinal);

            var roundtripped = PortableBuildSnapshotBuilder.FromJson(json);
            Assert.Equal(snapshot.SnapshotId, roundtripped.SnapshotId);
            Assert.Equal(snapshot.EngineVersion, roundtripped.EngineVersion);
            Assert.Equal(snapshot.ReadProfile, roundtripped.ReadProfile);
            Assert.Equal(snapshot.Files.Count, roundtripped.Files.Count);
            Assert.Equal(snapshot.Assets.Count, roundtripped.Assets.Count);
            Assert.Equal(snapshot.Files[0].FileSha256, roundtripped.Files[0].FileSha256);
            Assert.Equal(snapshot.Assets[0].ContentHash, roundtripped.Assets[0].ContentHash);
            Assert.Equal(snapshot.Assets[0].StructuralFingerprint, roundtripped.Assets[0].StructuralFingerprint);
        }

        [Theory]
        [InlineData(@"C:\Users\builder\project\level0.assets")]
        [InlineData("C:/Users/builder/project/level0.assets")]
        [InlineData("/home/builder/project/level0.assets")]
        [InlineData("//server/share/level0.assets")]
        [InlineData("~/project/level0.assets")]
        [InlineData("../escape/level0.assets")]
        [InlineData("nested/../../escape.assets")]
        [InlineData(@"nested\level0.assets")]
        [InlineData("./level0.assets")]
        [InlineData("nested//level0.assets")]
        public void ValidationAndJsonImport_RejectAbsoluteTraversalAndNonPosixPaths(string invalidPath)
        {
            var badFile = new PortableSnapshotFileEntry
            {
                RelativePath = invalidPath,
                FileSize = 16,
                FileSha256 = FakeHashA,
                UnityVersion = "2022.3.20f1",
                FormatVersion = 22,
                ContainerKind = "SerializedFile",
                ObjectCount = 1
            };
            var badAsset = new PortableSnapshotAssetEntry
            {
                RelativeFilePath = invalidPath,
                PathId = 1,
                Type = ClassIDType.TextAsset,
                Name = "Sample",
                ContainerPath = string.Empty,
                ByteSize = 16,
                StructuralFingerprint = FakeHashB,
                ContentHash = FakeHashC
            };

            var forgedId = PortableBuildSnapshotBuilder.ComputeSnapshotId(
                PortableBuildSnapshot.CurrentSchemaVersion,
                "2022.3.20f1",
                "full-content",
                includesContentHashes: true,
                new[] { badFile },
                new[] { badAsset });

            var forgedSnapshot = new PortableBuildSnapshot
            {
                SchemaVersion = PortableBuildSnapshot.CurrentSchemaVersion,
                EngineVersion = "2022.3.20f1",
                ReadProfile = "full-content",
                IncludesContentHashes = true,
                SnapshotId = forgedId,
                Files = new[] { badFile },
                Assets = new[] { badAsset }
            };

            var validation = PortableBuildSnapshotBuilder.ValidateIntegrity(forgedSnapshot);
            Assert.False(validation.IsValid);
            Assert.NotEmpty(validation.Errors);

            var rawJson = JsonSerializer.Serialize(forgedSnapshot);
            Assert.Throws<InvalidDataException>(() => PortableBuildSnapshotBuilder.FromJson(rawJson));
        }

        [Fact]
        public void ValidationAndJsonImport_RejectTamperedSnapshotIdUnsupportedSchemaAndDuplicateKeys()
        {
            var valid = PortableBuildSnapshotBuilder.Create(
                new[]
                {
                    new PortableSnapshotFileEntry
                    {
                        RelativePath = "data/level0.assets",
                        FileSize = 64,
                        FileSha256 = FakeHashA,
                        UnityVersion = "6000.0.85f2",
                        FormatVersion = 22,
                        ContainerKind = "SerializedFile",
                        ObjectCount = 1
                    }
                },
                new[]
                {
                    new PortableSnapshotAssetEntry
                    {
                        RelativeFilePath = "data/level0.assets",
                        PathId = 10,
                        Type = ClassIDType.TextAsset,
                        Name = "Config",
                        ContainerPath = "assets/config.txt",
                        ByteSize = 32,
                        StructuralFingerprint = FakeHashB,
                        ContentHash = FakeHashC
                    }
                },
                includesContentHashes: true);

            var validJson = PortableBuildSnapshotBuilder.ToJson(valid);

            // 1. Tampered SnapshotId
            var tamperedIdJson = validJson.Replace(valid.SnapshotId, FakeHashF, StringComparison.Ordinal);
            Assert.Throws<InvalidDataException>(() => PortableBuildSnapshotBuilder.FromJson(tamperedIdJson));

            // 2. Tampered asset name without updating SnapshotId
            var tamperedPayloadJson = validJson.Replace("\"Config\"", "\"ConfigTampered\"", StringComparison.Ordinal);
            Assert.Throws<InvalidDataException>(() => PortableBuildSnapshotBuilder.FromJson(tamperedPayloadJson));

            // 3. Unsupported schema version
            var badSchemaSnapshot = new PortableBuildSnapshot
            {
                SchemaVersion = 99,
                EngineVersion = valid.EngineVersion,
                ReadProfile = valid.ReadProfile,
                IncludesContentHashes = valid.IncludesContentHashes,
                SnapshotId = valid.SnapshotId,
                Files = valid.Files,
                Assets = valid.Assets
            };
            var schemaValidation = PortableBuildSnapshotBuilder.ValidateIntegrity(badSchemaSnapshot);
            Assert.False(schemaValidation.IsValid);
            Assert.Contains(schemaValidation.Errors, e => e.Contains("Unsupported schema version", StringComparison.Ordinal));
            Assert.Throws<InvalidDataException>(() => PortableBuildSnapshotBuilder.FromJson(JsonSerializer.Serialize(badSchemaSnapshot)));

            // 4. Duplicate asset key
            var duplicateAssets = new PortableBuildSnapshot
            {
                SchemaVersion = PortableBuildSnapshot.CurrentSchemaVersion,
                EngineVersion = valid.EngineVersion,
                ReadProfile = valid.ReadProfile,
                IncludesContentHashes = valid.IncludesContentHashes,
                SnapshotId = valid.SnapshotId,
                Files = valid.Files,
                Assets = new[] { valid.Assets[0], valid.Assets[0] }
            };
            var dupValidation = PortableBuildSnapshotBuilder.ValidateIntegrity(duplicateAssets);
            Assert.False(dupValidation.IsValid);
            Assert.Contains(dupValidation.Errors, e => e.Contains("Duplicate asset key", StringComparison.Ordinal));
        }

        [Fact]
        public void MetadataOnlyVsContentHashMode_IdenticalSizePayloadEdit_DistinguishesModifiedFromUnverified()
        {
            using var baselineDir = new TempDirectory();
            using var targetDir = new TempDirectory();

            File.WriteAllBytes(
                Path.Combine(baselineDir.Path, "level0.assets"),
                SyntheticSerializedFile.BuildTextAssets(new[] { (1L, "Same", "aaa"), (2L, "Edited", "xyz") }, out _));
            File.WriteAllBytes(
                Path.Combine(targetDir.Path, "level0.assets"),
                SyntheticSerializedFile.BuildTextAssets(new[] { (1L, "Same", "aaa"), (2L, "Edited", "xyw") }, out _));

            // Content-hash mode detects identical-size byte modification and verifies unchanged assets.
            var fullBase = PortableBuildSnapshotBuilder.CreateFromDirectory(baselineDir.Path, new PortableSnapshotOptions { IncludeContentHashes = true });
            var fullTarget = PortableBuildSnapshotBuilder.CreateFromDirectory(targetDir.Path, new PortableSnapshotOptions { IncludeContentHashes = true });
            var fullReport = SnapshotBuildComparator.Compare(fullBase, fullTarget);

            Assert.Equal(1, fullReport.UnchangedContentVerifiedCount);
            Assert.Equal(0, fullReport.UnchangedMetadataOnlyCount);
            Assert.Equal(1, fullReport.ModifiedCount);
            var modified = Assert.Single(fullReport.AssetDiffs, d => d.ChangeKind == SnapshotAssetChangeKind.Modified);
            Assert.Equal(2L, modified.TargetAsset!.PathId);
            Assert.Contains("ContentHash", modified.ChangedFields);

            // Metadata-only mode NEVER claims UnchangedContentVerified.
            var metaBase = PortableBuildSnapshotBuilder.CreateFromDirectory(baselineDir.Path, new PortableSnapshotOptions { IncludeContentHashes = false });
            var metaTarget = PortableBuildSnapshotBuilder.CreateFromDirectory(targetDir.Path, new PortableSnapshotOptions { IncludeContentHashes = false });
            Assert.All(metaBase.Assets, a => Assert.Null(a.ContentHash));
            Assert.All(metaTarget.Assets, a => Assert.Null(a.ContentHash));

            var metaReport = SnapshotBuildComparator.Compare(metaBase, metaTarget);
            Assert.Equal(0, metaReport.UnchangedContentVerifiedCount);
            Assert.Equal(2, metaReport.UnchangedMetadataOnlyCount);
            Assert.Equal(0, metaReport.ModifiedCount);
            Assert.All(metaReport.AssetDiffs, d => Assert.Contains("not verified", d.Reason, StringComparison.OrdinalIgnoreCase));
        }

        [Fact]
        public void MetadataComparison_KeepsSameNamedObjectsAndRejectsRecycledSceneIds()
        {
            PortableBuildSnapshot SceneWithMarker(string marker)
            {
                const string path = "level0";
                var names = new[] { "Twin", "Twin", marker };
                var assets = names.Select((name, index) => new PortableSnapshotAssetEntry
                {
                    RelativeFilePath = path,
                    SerializedFileName = path,
                    Type = ClassIDType.GameObject,
                    PathId = index + 1,
                    Name = name,
                    StructuralFingerprint = FakeHashA
                });
                var file = new PortableSnapshotFileEntry { RelativePath = path, ObjectCount = names.Length };
                return PortableBuildSnapshotBuilder.Create(new[] { file }, assets.ToArray(), includesContentHashes: false);
            }

            var report = SnapshotBuildComparator.Compare(SceneWithMarker("Gone"), SceneWithMarker("Here"));

            Assert.Equal(2, report.UnchangedMetadataOnlyCount);
            Assert.Equal(1, report.AddedCount);
            Assert.Equal(1, report.RemovedCount);
            var twins = report.AssetDiffs.Where(d => d.BaselineAsset?.Name == "Twin").ToArray();
            Assert.Equal(2, twins.Length);
            Assert.All(twins, d =>
            {
                Assert.Equal(SnapshotAssetChangeKind.UnchangedMetadataOnly, d.ChangeKind);
                Assert.Equal(d.BaselineAsset!.PathId, d.TargetAsset!.PathId);
            });
        }

        [Fact]
        public void CreateFromLoadedManager_ProducesValidSnapshotMatchingDirectorySnapshot()
        {
            using var dir = new TempDirectory();
            var assetPath = Path.Combine(dir.Path, "scene0.assets");
            File.WriteAllBytes(
                assetPath,
                SyntheticSerializedFile.BuildTextAssets(new[] { (101L, "NoteA", "hello"), (102L, "NoteB", "world") }, out _));

            using var manager = new AssetsManager
            {
                AutoLoadCatalogDependencies = false,
                AutoLoadExternalDependencies = false
            };
            manager.LoadFiles(assetPath);

            var fromManager = PortableBuildSnapshotBuilder.CreateFromLoadedManager(
                manager,
                dir.Path,
                new PortableSnapshotOptions { IncludeContentHashes = true });
            var fromDir = PortableBuildSnapshotBuilder.CreateFromDirectory(
                dir.Path,
                new PortableSnapshotOptions { IncludeContentHashes = true });

            Assert.True(PortableBuildSnapshotBuilder.ValidateIntegrity(fromManager).IsValid);
            Assert.Equal(fromDir.SnapshotId, fromManager.SnapshotId);
            Assert.Equal(fromDir.Assets.Count, fromManager.Assets.Count);
        }

        [Fact]
        public void UpdateIncremental_AddModifySameSizeDeleteAndReuseUntouched_MatchesColdSnapshotIdentically()
        {
            using var dir = new TempDirectory();

            var keepA = Path.Combine(dir.Path, "keep_a.assets");
            var keepB = Path.Combine(dir.Path, "keep_b.assets");
            var modifyC = Path.Combine(dir.Path, "modify_c.assets");
            var deleteD = Path.Combine(dir.Path, "delete_d.assets");

            File.WriteAllBytes(keepA, SyntheticSerializedFile.BuildTextAssets(new[] { (1L, "A1", "alpha-1") }, out _));
            File.WriteAllBytes(keepB, SyntheticSerializedFile.BuildTextAssets(new[] { (2L, "B1", "beta-1") }, out _));
            File.WriteAllBytes(modifyC, SyntheticSerializedFile.BuildTextAssets(new[] { (3L, "C1", "same-len-1") }, out _));
            File.WriteAllBytes(deleteD, SyntheticSerializedFile.BuildTextAssets(new[] { (4L, "D1", "delta-1") }, out _));

            var options = new PortableSnapshotOptions { IncludeContentHashes = true };
            var initial = PortableBuildSnapshotBuilder.CreateFromDirectory(dir.Path, options);
            Assert.Equal(4, initial.Files.Count);

            // Leave keep_a and keep_b untouched, modify modify_c keeping exact byte size, delete delete_d, add added_e.
            var modifiedCBytes = SyntheticSerializedFile.BuildTextAssets(new[] { (3L, "C1", "same-len-2") }, out _);
            Assert.Equal(new FileInfo(modifyC).Length, modifiedCBytes.Length);
            File.WriteAllBytes(modifyC, modifiedCBytes);
            File.Delete(deleteD);
            var addedE = Path.Combine(dir.Path, "added_e.assets");
            File.WriteAllBytes(addedE, SyntheticSerializedFile.BuildTextAssets(new[] { (5L, "E1", "echo-1") }, out _));

            var (incremental, stats) = PortableBuildSnapshotBuilder.UpdateIncremental(initial, dir.Path, options);
            var cold = PortableBuildSnapshotBuilder.CreateFromDirectory(dir.Path, options);

            Assert.Equal(2, stats.ReusedFilesCount);
            Assert.Equal(2, stats.RecomputedFilesCount);
            Assert.Equal(1, stats.RemovedFilesCount);
            Assert.Equal(2, stats.ReusedAssetsCount);
            Assert.Equal(2, stats.RecomputedAssetsCount);

            Assert.Equal(cold.SnapshotId, incremental.SnapshotId);
            Assert.Equal(cold.EngineVersion, incremental.EngineVersion);
            Assert.Equal(cold.Files.Count, incremental.Files.Count);
            Assert.Equal(cold.Assets.Count, incremental.Assets.Count);

            for (int i = 0; i < cold.Files.Count; i++)
            {
                Assert.Equal(cold.Files[i].RelativePath, incremental.Files[i].RelativePath);
                Assert.Equal(cold.Files[i].FileSize, incremental.Files[i].FileSize);
                Assert.Equal(cold.Files[i].FileSha256, incremental.Files[i].FileSha256);
                Assert.Equal(cold.Files[i].ObjectCount, incremental.Files[i].ObjectCount);
            }

            for (int i = 0; i < cold.Assets.Count; i++)
            {
                Assert.Equal(cold.Assets[i].RelativeFilePath, incremental.Assets[i].RelativeFilePath);
                Assert.Equal(cold.Assets[i].PathId, incremental.Assets[i].PathId);
                Assert.Equal(cold.Assets[i].StructuralFingerprint, incremental.Assets[i].StructuralFingerprint);
                Assert.Equal(cold.Assets[i].ContentHash, incremental.Assets[i].ContentHash);
            }
        }

        [Fact]
        public void CrossBuildMatching_ClassifiesRenamedMovedRepackagedModifiedAddedRemovedAndConfidenceLevels()
        {
            var baselineFiles = new[]
            {
                new PortableSnapshotFileEntry
                {
                    RelativePath = "bundles/main.bundle",
                    FileSize = 1000,
                    FileSha256 = FakeHashA,
                    UnityVersion = "6000.0.85f2",
                    FormatVersion = 22,
                    ContainerKind = "UnityFS",
                    CompressionKind = "LZ4",
                    HasTypeTrees = true,
                    ObjectCount = 7
                },
                new PortableSnapshotFileEntry
                {
                    RelativePath = "levels/level1.assets",
                    FileSize = 500,
                    FileSha256 = FakeHashB,
                    UnityVersion = "6000.0.85f2",
                    FormatVersion = 22,
                    ContainerKind = "SerializedFile",
                    HasTypeTrees = true,
                    ObjectCount = 2
                }
            };

            var targetFiles = new[]
            {
                new PortableSnapshotFileEntry
                {
                    RelativePath = "bundles/main.bundle",
                    FileSize = 1000,
                    FileSha256 = FakeHashA,
                    UnityVersion = "6000.0.85f2",
                    FormatVersion = 22,
                    ContainerKind = "UnityFS",
                    CompressionKind = "LZ4",
                    HasTypeTrees = true,
                    ObjectCount = 5
                },
                new PortableSnapshotFileEntry
                {
                    RelativePath = "bundles/repacked_lzma.bundle",
                    FileSize = 800,
                    FileSha256 = FakeHashC,
                    UnityVersion = "6000.0.85f2",
                    FormatVersion = 22,
                    ContainerKind = "UnityFS",
                    CompressionKind = "LZMA",
                    HasTypeTrees = false,
                    ObjectCount = 1
                },
                new PortableSnapshotFileEntry
                {
                    RelativePath = "levels/level2.assets",
                    FileSize = 500,
                    FileSha256 = FakeHashD,
                    UnityVersion = "6000.0.85f2",
                    FormatVersion = 22,
                    ContainerKind = "SerializedFile",
                    HasTypeTrees = true,
                    ObjectCount = 3
                }
            };

            string StructHash(char c) => new string(c, 64);
            string ContentHash(char c) => new string(c, 64);

            var baselineAssets = new[]
            {
                // 1. Renamed with ProvenContentHash (different PathId in same file/container, same ContentHash)
                new PortableSnapshotAssetEntry
                {
                    RelativeFilePath = "bundles/main.bundle",
                    PathId = 10,
                    Type = ClassIDType.Texture2D,
                    Name = "HeroOld",
                    ContainerPath = string.Empty,
                    ByteSize = 128,
                    StructuralFingerprint = StructHash('1'),
                    ContentHash = ContentHash('1')
                },
                // 2. Moved across files with ProvenContentHash (same SerializedFile container kind, different file)
                new PortableSnapshotAssetEntry
                {
                    RelativeFilePath = "levels/level1.assets",
                    PathId = 20,
                    Type = ClassIDType.AudioClip,
                    Name = "ThemeSong",
                    ContainerPath = string.Empty,
                    ByteSize = 256,
                    StructuralFingerprint = StructHash('2'),
                    ContentHash = ContentHash('2')
                },
                // 3. Repackaged with ProvenContentHash (LZ4+TypeTrees -> LZMA+stripped)
                new PortableSnapshotAssetEntry
                {
                    RelativeFilePath = "bundles/main.bundle",
                    PathId = 30,
                    Type = ClassIDType.Mesh,
                    Name = "CharacterMesh",
                    ContainerPath = string.Empty,
                    ByteSize = 512,
                    StructuralFingerprint = StructHash('3'),
                    ContentHash = ContentHash('3')
                },
                // 4. Modified in place (same file+PathId+Type, different ContentHash)
                new PortableSnapshotAssetEntry
                {
                    RelativeFilePath = "bundles/main.bundle",
                    PathId = 40,
                    Type = ClassIDType.TextAsset,
                    Name = "Localization",
                    ContainerPath = "assets/loc.txt",
                    ByteSize = 64,
                    StructuralFingerprint = StructHash('4'),
                    ContentHash = ContentHash('4')
                },
                // 5. Removed asset
                new PortableSnapshotAssetEntry
                {
                    RelativeFilePath = "bundles/main.bundle",
                    PathId = 50,
                    Type = ClassIDType.Material,
                    Name = "LegacyMat",
                    ContainerPath = string.Empty,
                    ByteSize = 96,
                    StructuralFingerprint = StructHash('5'),
                    ContentHash = ContentHash('5')
                },
                // 6. Renamed matched ONLY by unique StructuralFingerprint (different ContentHash and PathId)
                new PortableSnapshotAssetEntry
                {
                    RelativeFilePath = "bundles/main.bundle",
                    PathId = 60,
                    Type = ClassIDType.Texture2D,
                    Name = "StructOld",
                    ContainerPath = string.Empty,
                    ByteSize = 300,
                    StructuralFingerprint = StructHash('6'),
                    ContentHash = ContentHash('6')
                },
                // 7. Moved matched ONLY by unique StructuralFingerprint (different ContentHash, file, and PathId)
                new PortableSnapshotAssetEntry
                {
                    RelativeFilePath = "levels/level1.assets",
                    PathId = 70,
                    Type = ClassIDType.Mesh,
                    Name = "PropMesh",
                    ContainerPath = string.Empty,
                    ByteSize = 400,
                    StructuralFingerprint = StructHash('7'),
                    ContentHash = ContentHash('7')
                },
                // 8 & 9. Ambiguous duplicate structural fingerprints must NOT false-match in Step 3
                new PortableSnapshotAssetEntry
                {
                    RelativeFilePath = "bundles/main.bundle",
                    PathId = 80,
                    Type = ClassIDType.Shader,
                    Name = "DupShaderA",
                    ContainerPath = string.Empty,
                    ByteSize = 100,
                    StructuralFingerprint = StructHash('8'),
                    ContentHash = ContentHash('8')
                },
                new PortableSnapshotAssetEntry
                {
                    RelativeFilePath = "bundles/main.bundle",
                    PathId = 81,
                    Type = ClassIDType.Shader,
                    Name = "DupShaderB",
                    ContainerPath = string.Empty,
                    ByteSize = 100,
                    StructuralFingerprint = StructHash('8'),
                    ContentHash = ContentHash('9')
                }
            };

            var targetAssets = new[]
            {
                // 1. Renamed (ProvenContentHash)
                new PortableSnapshotAssetEntry
                {
                    RelativeFilePath = "bundles/main.bundle",
                    PathId = 110,
                    Type = ClassIDType.Texture2D,
                    Name = "HeroNew",
                    ContainerPath = string.Empty,
                    ByteSize = 128,
                    StructuralFingerprint = StructHash('1'),
                    ContentHash = ContentHash('1')
                },
                // 2. Moved (ProvenContentHash)
                new PortableSnapshotAssetEntry
                {
                    RelativeFilePath = "levels/level2.assets",
                    PathId = 120,
                    Type = ClassIDType.AudioClip,
                    Name = "ThemeSong",
                    ContainerPath = string.Empty,
                    ByteSize = 256,
                    StructuralFingerprint = StructHash('2'),
                    ContentHash = ContentHash('2')
                },
                // 3. Repackaged (ProvenContentHash)
                new PortableSnapshotAssetEntry
                {
                    RelativeFilePath = "bundles/repacked_lzma.bundle",
                    PathId = 130,
                    Type = ClassIDType.Mesh,
                    Name = "CharacterMesh",
                    ContainerPath = string.Empty,
                    ByteSize = 512,
                    StructuralFingerprint = StructHash('3'),
                    ContentHash = ContentHash('3')
                },
                // 4. Modified (ExactIdentity)
                new PortableSnapshotAssetEntry
                {
                    RelativeFilePath = "bundles/main.bundle",
                    PathId = 40,
                    Type = ClassIDType.TextAsset,
                    Name = "Localization",
                    ContainerPath = "assets/loc.txt",
                    ByteSize = 64,
                    StructuralFingerprint = StructHash('4'),
                    ContentHash = ContentHash('a')
                },
                // 6. Renamed (StructuralFingerprintOnly)
                new PortableSnapshotAssetEntry
                {
                    RelativeFilePath = "bundles/main.bundle",
                    PathId = 160,
                    Type = ClassIDType.Texture2D,
                    Name = "StructNew",
                    ContainerPath = string.Empty,
                    ByteSize = 300,
                    StructuralFingerprint = StructHash('6'),
                    ContentHash = ContentHash('b')
                },
                // 7. Moved (StructuralFingerprintOnly)
                new PortableSnapshotAssetEntry
                {
                    RelativeFilePath = "levels/level2.assets",
                    PathId = 170,
                    Type = ClassIDType.Mesh,
                    Name = "PropMesh",
                    ContainerPath = string.Empty,
                    ByteSize = 400,
                    StructuralFingerprint = StructHash('7'),
                    ContentHash = ContentHash('c')
                },
                // Added asset
                new PortableSnapshotAssetEntry
                {
                    RelativeFilePath = "levels/level2.assets",
                    PathId = 190,
                    Type = ClassIDType.Sprite,
                    Name = "BrandNewIcon",
                    ContainerPath = string.Empty,
                    ByteSize = 80,
                    StructuralFingerprint = StructHash('e'),
                    ContentHash = ContentHash('e')
                },
                // Single target with ambiguous structural fingerprint '8' -> must stay Added (since baseline has 2 with '8')
                new PortableSnapshotAssetEntry
                {
                    RelativeFilePath = "bundles/main.bundle",
                    PathId = 180,
                    Type = ClassIDType.Shader,
                    Name = "DupShaderTarget",
                    ContainerPath = string.Empty,
                    ByteSize = 100,
                    StructuralFingerprint = StructHash('8'),
                    ContentHash = ContentHash('f')
                }
            };

            var baseline = PortableBuildSnapshotBuilder.Create(baselineFiles, baselineAssets, includesContentHashes: true);
            var target = PortableBuildSnapshotBuilder.Create(targetFiles, targetAssets, includesContentHashes: true);

            var report = SnapshotBuildComparator.Compare(baseline, target);

            // Renamed: 1 ProvenContentHash + 1 StructuralFingerprintOnly
            Assert.Equal(2, report.RenamedCount);
            var provenRename = Assert.Single(report.AssetDiffs, d => d.ChangeKind == SnapshotAssetChangeKind.Renamed && d.Confidence == SnapshotMatchConfidence.ProvenContentHash);
            Assert.Equal("HeroOld", provenRename.BaselineAsset!.Name);
            Assert.Equal("HeroNew", provenRename.TargetAsset!.Name);

            var structRename = Assert.Single(report.AssetDiffs, d => d.ChangeKind == SnapshotAssetChangeKind.Renamed && d.Confidence == SnapshotMatchConfidence.StructuralFingerprintOnly);
            Assert.Equal("StructOld", structRename.BaselineAsset!.Name);
            Assert.Equal("StructNew", structRename.TargetAsset!.Name);
            Assert.Contains("not proven", structRename.Reason, StringComparison.OrdinalIgnoreCase);

            // Moved: 1 ProvenContentHash + 1 StructuralFingerprintOnly
            Assert.Equal(2, report.MovedCount);
            var provenMove = Assert.Single(report.AssetDiffs, d => d.ChangeKind == SnapshotAssetChangeKind.Moved && d.Confidence == SnapshotMatchConfidence.ProvenContentHash);
            Assert.Equal("ThemeSong", provenMove.TargetAsset!.Name);

            var structMove = Assert.Single(report.AssetDiffs, d => d.ChangeKind == SnapshotAssetChangeKind.Moved && d.Confidence == SnapshotMatchConfidence.StructuralFingerprintOnly);
            Assert.Equal("PropMesh", structMove.TargetAsset!.Name);
            Assert.Contains("not proven", structMove.Reason, StringComparison.OrdinalIgnoreCase);

            // Repackaged: 1 ProvenContentHash
            Assert.Equal(1, report.RepackagedCount);
            var repackaged = Assert.Single(report.AssetDiffs, d => d.ChangeKind == SnapshotAssetChangeKind.Repackaged);
            Assert.Equal(SnapshotMatchConfidence.ProvenContentHash, repackaged.Confidence);
            Assert.Contains("CompressionKind", repackaged.ChangedFields);
            Assert.Contains("HasTypeTrees", repackaged.ChangedFields);

            // Modified: 1
            Assert.Equal(1, report.ModifiedCount);
            // Removed: LegacyMat + 2 ambiguous shaders = 3
            Assert.Equal(3, report.RemovedCount);
            // Added: BrandNewIcon + 1 ambiguous shader = 2
            Assert.Equal(2, report.AddedCount);

            var summary = report.ToSummaryString();
            Assert.Contains("Repackaged: 1", summary, StringComparison.Ordinal);
            Assert.Contains("Renamed: 2", summary, StringComparison.Ordinal);
            Assert.Contains("Moved: 2", summary, StringComparison.Ordinal);

            var reportJson = report.ToJson();
            using var doc = JsonDocument.Parse(reportJson);
            Assert.Equal(1, doc.RootElement.GetProperty("RepackagedCount").GetInt32());
        }

        [Fact]
        public void RealFixture_Unity6000_5_Lz4VsLzmaUnderDifferentRelativePaths_DetectsRepackagedWithProvenContentHash()
        {
            var lz4Source = UnityFixtureCorpus.File("6000.5/fixture/StandaloneWindows64/lz4/fixture");
            var lzmaSource = UnityFixtureCorpus.File("6000.5/fixture/StandaloneWindows64/lzma/fixture");

            using var baselineDir = new TempDirectory();
            using var targetDir = new TempDirectory();

            var baseBundlePath = Path.Combine(baselineDir.Path, "bundles", "lz4", "fixture");
            var targetBundlePath = Path.Combine(targetDir.Path, "bundles", "lzma", "fixture");
            Directory.CreateDirectory(Path.GetDirectoryName(baseBundlePath)!);
            Directory.CreateDirectory(Path.GetDirectoryName(targetBundlePath)!);
            File.Copy(lz4Source, baseBundlePath);
            File.Copy(lzmaSource, targetBundlePath);

            var baseline = PortableBuildSnapshotBuilder.CreateFromDirectory(baselineDir.Path, new PortableSnapshotOptions { IncludeContentHashes = true });
            var target = PortableBuildSnapshotBuilder.CreateFromDirectory(targetDir.Path, new PortableSnapshotOptions { IncludeContentHashes = true });

            var baseFile = Assert.Single(baseline.Files);
            var targetFile = Assert.Single(target.Files);
            Assert.Equal("UnityFS", baseFile.ContainerKind);
            Assert.Equal("UnityFS", targetFile.ContainerKind);
            Assert.NotEqual(baseFile.FileSha256, targetFile.FileSha256);
            Assert.NotEqual(baseFile.CompressionKind, targetFile.CompressionKind);
            Assert.Equal("LZMA", targetFile.CompressionKind);
            Assert.NotEmpty(baseline.Assets);
            Assert.Equal(baseline.Assets.Count, target.Assets.Count);

            var report = SnapshotBuildComparator.Compare(baseline, target);

            Assert.Equal(baseline.Assets.Count, report.RepackagedCount);
            Assert.Equal(0, report.AddedCount);
            Assert.Equal(0, report.RemovedCount);
            Assert.Equal(0, report.ModifiedCount);
            Assert.All(report.AssetDiffs, d =>
            {
                Assert.Equal(SnapshotAssetChangeKind.Repackaged, d.ChangeKind);
                Assert.Equal(SnapshotMatchConfidence.ProvenContentHash, d.Confidence);
                Assert.Contains("CompressionKind", d.ChangedFields);
            });
        }

        [Fact]
        public void RealFixture_Unity6000_5_Lz4VsStrippedTypeTreeBundle_DetectsRepackagedAssets()
        {
            var lz4Source = UnityFixtureCorpus.File("6000.5/fixture/StandaloneWindows64/lz4/fixture");
            var strippedSource = UnityFixtureCorpus.File("6000.5/fixture/StandaloneWindows64/raw-notypetree/fixture");

            using var baselineDir = new TempDirectory();
            using var targetDir = new TempDirectory();

            File.Copy(lz4Source, Path.Combine(baselineDir.Path, "fixture"));
            File.Copy(strippedSource, Path.Combine(targetDir.Path, "fixture"));

            var baseline = PortableBuildSnapshotBuilder.CreateFromDirectory(baselineDir.Path, new PortableSnapshotOptions { IncludeContentHashes = true });
            var target = PortableBuildSnapshotBuilder.CreateFromDirectory(targetDir.Path, new PortableSnapshotOptions { IncludeContentHashes = true });

            Assert.True(Assert.Single(baseline.Files).HasTypeTrees);
            Assert.False(Assert.Single(target.Files).HasTypeTrees);

            var report = SnapshotBuildComparator.Compare(baseline, target);
            Assert.True(report.RepackagedCount > 0, "Expected repackaged assets across LZ4 vs raw-notypetree bundles.");
            Assert.Equal(0, report.AddedCount);
            Assert.Equal(0, report.RemovedCount);
            Assert.Contains(report.AssetDiffs, d =>
                d.ChangeKind == SnapshotAssetChangeKind.Repackaged
                && d.Confidence == SnapshotMatchConfidence.ProvenContentHash
                && d.ChangedFields.Contains("HasTypeTrees"));
        }

        [Fact]
        public void RealFixture_Unity6000_5_PlayerMonoModifiedResS_CaughtAsModifiedViaExternalPayloadHashAndIncrementalUpdate()
        {
            using var baselineDir = new TempDirectory();
            using var targetDir = new TempDirectory();

            foreach (var name in new[] { "sharedassets0.assets", "sharedassets0.assets.resS", "sharedassets0.resource" })
            {
                var source = UnityFixtureCorpus.File("6000.5/player-mono/" + name);
                File.Copy(source, Path.Combine(baselineDir.Path, name));
                File.Copy(source, Path.Combine(targetDir.Path, name));
            }

            // Locate a streamed Texture2D in sharedassets0.assets so we mutate its exact byte range inside .resS.
            (long PathId, int Offset, int Size)? streamedTexture = null;
            using (var manager = new AssetsManager { AutoLoadCatalogDependencies = false, AutoLoadExternalDependencies = false })
            {
                manager.LoadFiles(Path.Combine(targetDir.Path, "sharedassets0.assets"));
                var sf = Assert.Single(manager.assetsFileList);
                foreach (var tex in sf.Objects.OfType<Texture2D>())
                {
                    if (tex.m_StreamData is { size: > 16 } stream)
                    {
                        streamedTexture = (tex.m_PathID, checked((int)stream.offset), checked((int)stream.size));
                        break;
                    }
                }
            }
            Assert.NotNull(streamedTexture);

            // Snapshot target before mutating .resS, so we can also verify UpdateIncremental invalidates the dependent .assets file.
            var preMutateTarget = PortableBuildSnapshotBuilder.CreateFromDirectory(targetDir.Path, new PortableSnapshotOptions { IncludeContentHashes = true });

            var resSPath = Path.Combine(targetDir.Path, "sharedassets0.assets.resS");
            var resSBytes = File.ReadAllBytes(resSPath);
            resSBytes[streamedTexture!.Value.Offset + streamedTexture.Value.Size / 2] ^= 0xFF;
            File.WriteAllBytes(resSPath, resSBytes);

            var baseline = PortableBuildSnapshotBuilder.CreateFromDirectory(baselineDir.Path, new PortableSnapshotOptions { IncludeContentHashes = true });
            var targetCold = PortableBuildSnapshotBuilder.CreateFromDirectory(targetDir.Path, new PortableSnapshotOptions { IncludeContentHashes = true });
            var (targetIncremental, incStats) = PortableBuildSnapshotBuilder.UpdateIncremental(
                preMutateTarget,
                targetDir.Path,
                new PortableSnapshotOptions { IncludeContentHashes = true });

            // Incremental update must invalidate sharedassets0.assets when sharedassets0.assets.resS changes!
            Assert.Equal(targetCold.SnapshotId, targetIncremental.SnapshotId);
            Assert.Equal(1, incStats.ReusedFilesCount); // sharedassets0.resource reused
            Assert.Equal(2, incStats.RecomputedFilesCount); // sharedassets0.assets.resS + dependent sharedassets0.assets

            var report = SnapshotBuildComparator.Compare(baseline, targetCold);
            var modified = Assert.Single(report.AssetDiffs, d => d.ChangeKind == SnapshotAssetChangeKind.Modified);
            Assert.Equal(streamedTexture.Value.PathId, modified.TargetAsset!.PathId);
            Assert.Equal(ClassIDType.Texture2D, modified.TargetAsset.Type);
            Assert.Contains("ContentHash", modified.ChangedFields);
            Assert.Equal(baseline.Assets.Count - 1, report.UnchangedContentVerifiedCount);
            Assert.Equal(0, report.UnchangedMetadataOnlyCount);

            // Metadata-only mode must NOT report content verified or modified for a .resS-only flip.
            var metaBase = PortableBuildSnapshotBuilder.CreateFromDirectory(baselineDir.Path, new PortableSnapshotOptions { IncludeContentHashes = false });
            var metaTarget = PortableBuildSnapshotBuilder.CreateFromDirectory(targetDir.Path, new PortableSnapshotOptions { IncludeContentHashes = false });
            var metaReport = SnapshotBuildComparator.Compare(metaBase, metaTarget);
            Assert.Equal(0, metaReport.ModifiedCount);
            Assert.Equal(0, metaReport.UnchangedContentVerifiedCount);
            Assert.Equal(metaBase.Assets.Count, metaReport.UnchangedMetadataOnlyCount);
        }

        [Fact]
        public void RealFixture_Unity2022_3Vs6000_0_ComparesMultiGenerationBuildsCleanly()
        {
            var unity2022 = UnityFixtureCorpus.File("2022.3/fixture/StandaloneWindows64/lz4/fixture");
            var unity6000 = UnityFixtureCorpus.File("6000.0/fixture/StandaloneWindows64/lz4/fixture");

            using var baselineDir = new TempDirectory();
            using var targetDir = new TempDirectory();

            File.Copy(unity2022, Path.Combine(baselineDir.Path, "fixture"));
            File.Copy(unity6000, Path.Combine(targetDir.Path, "fixture"));

            var baseline = PortableBuildSnapshotBuilder.CreateFromDirectory(baselineDir.Path, new PortableSnapshotOptions { IncludeContentHashes = true });
            var target = PortableBuildSnapshotBuilder.CreateFromDirectory(targetDir.Path, new PortableSnapshotOptions { IncludeContentHashes = true });

            Assert.StartsWith("2022.3.", baseline.EngineVersion, StringComparison.Ordinal);
            Assert.StartsWith("6000.0.", target.EngineVersion, StringComparison.Ordinal);
            Assert.NotEmpty(baseline.Assets);
            Assert.NotEmpty(target.Assets);

            // Verify JSON roundtrip on both real multi-generation snapshots before comparing.
            var baselineRoundtrip = PortableBuildSnapshotBuilder.FromJson(PortableBuildSnapshotBuilder.ToJson(baseline));
            var targetRoundtrip = PortableBuildSnapshotBuilder.FromJson(PortableBuildSnapshotBuilder.ToJson(target));

            var report = SnapshotBuildComparator.Compare(baselineRoundtrip, targetRoundtrip);

            Assert.Equal(baseline.EngineVersion, report.BaselineEngineVersion);
            Assert.Equal(target.EngineVersion, report.TargetEngineVersion);
            Assert.NotEmpty(report.AssetDiffs);
            Assert.Equal(1, report.ModifiedFilesCount);
            Assert.Equal(
                report.AssetDiffs.Count,
                report.UnchangedContentVerifiedCount
                + report.UnchangedMetadataOnlyCount
                + report.ModifiedCount
                + report.AddedCount
                + report.RemovedCount
                + report.RenamedCount
                + report.MovedCount
                + report.RepackagedCount);

            // Stable assets like TextAsset ("notes", "blob") or Font should match cleanly across 2022.3 -> 6000.0.
            Assert.Contains(report.AssetDiffs, d =>
                d.TargetAsset?.Type == ClassIDType.TextAsset
                && d.TargetAsset.Name == "notes"
                && d.ChangeKind is SnapshotAssetChangeKind.UnchangedContentVerified or SnapshotAssetChangeKind.Repackaged);

            var summary = report.ToSummaryString();
            Assert.Contains(baseline.EngineVersion, summary, StringComparison.Ordinal);
            Assert.Contains(target.EngineVersion, summary, StringComparison.Ordinal);

            var json = report.ToJson();
            Assert.False(string.IsNullOrWhiteSpace(json));
            using var doc = JsonDocument.Parse(json);
            Assert.Equal(baseline.EngineVersion, doc.RootElement.GetProperty("BaselineEngineVersion").GetString());
            Assert.Equal(target.EngineVersion, doc.RootElement.GetProperty("TargetEngineVersion").GetString());
        }

        [Fact]
        public void MixedContentAndMetadataOnlyComparison_NeverClaimsContentVerified()
        {
            using var dir = new TempDirectory();
            File.WriteAllBytes(
                Path.Combine(dir.Path, "level0.assets"),
                SyntheticSerializedFile.BuildTextAssets(new[] { (1L, "Alpha", "payload") }, out _));

            var withHashes = PortableBuildSnapshotBuilder.CreateFromDirectory(dir.Path, new PortableSnapshotOptions { IncludeContentHashes = true });
            var metadataOnly = PortableBuildSnapshotBuilder.CreateFromDirectory(dir.Path, new PortableSnapshotOptions { IncludeContentHashes = false });

            var report = SnapshotBuildComparator.Compare(withHashes, metadataOnly);
            Assert.Equal(0, report.UnchangedContentVerifiedCount);
            Assert.Equal(1, report.UnchangedMetadataOnlyCount);
            Assert.Equal(0, report.ModifiedCount);
        }

        [Fact]
        public void RealFixtures_StructuralFingerprintsAndContentHashes_CoverMajorUnityAssetTypes()
        {
            using var dir = new TempDirectory();
            File.Copy(UnityFixtureCorpus.File("6000.5/fixture/StandaloneWindows64/lz4/fixture"), Path.Combine(dir.Path, "main_fixture"));
            File.Copy(UnityFixtureCorpus.File("6000.0/StandaloneWindows64/video"), Path.Combine(dir.Path, "video_fixture"));

            var snapshot = PortableBuildSnapshotBuilder.CreateFromDirectory(dir.Path, new PortableSnapshotOptions { IncludeContentHashes = true });
            Assert.True(PortableBuildSnapshotBuilder.ValidateIntegrity(snapshot).IsValid);

            var expectedTypes = new[]
            {
                ClassIDType.Texture2D,
                ClassIDType.Texture2DArray,
                ClassIDType.Mesh,
                ClassIDType.AudioClip,
                ClassIDType.MonoBehaviour,
                ClassIDType.VideoClip
            };

            foreach (var assetType in expectedTypes)
            {
                var matching = snapshot.Assets.Where(a => a.Type == assetType).ToList();
                Assert.NotEmpty(matching);
                Assert.All(matching, a =>
                {
                    Assert.Equal(64, a.StructuralFingerprint.Length);
                    Assert.NotNull(a.ContentHash);
                    Assert.Equal(64, a.ContentHash!.Length);
                });
            }

            // Comparing the snapshot against itself must verify every asset as UnchangedContentVerified.
            var selfReport = SnapshotBuildComparator.Compare(snapshot, snapshot);
            Assert.Equal(snapshot.Assets.Count, selfReport.UnchangedContentVerifiedCount);
            Assert.Equal(0, selfReport.UnchangedMetadataOnlyCount);
            Assert.Equal(0, selfReport.ModifiedCount);
        }

        [Fact]
        public void Validation_RejectsNonPortableSerializedFileName()
        {
            var badFile = new PortableSnapshotFileEntry
            {
                RelativePath = "bundles/main.bundle",
                FileSize = 16,
                FileSha256 = FakeHashA,
                UnityVersion = "6000.5.10f1",
                FormatVersion = 23,
                ContainerKind = "UnityFS",
                ObjectCount = 1
            };
            var badAsset = new PortableSnapshotAssetEntry
            {
                RelativeFilePath = "bundles/main.bundle",
                SerializedFileName = "../escape.assets",
                PathId = 1,
                Type = ClassIDType.TextAsset,
                Name = "Sample",
                ContainerPath = string.Empty,
                ByteSize = 16,
                StructuralFingerprint = FakeHashB,
                ContentHash = FakeHashC
            };
            var forgedId = PortableBuildSnapshotBuilder.ComputeSnapshotId(
                PortableBuildSnapshot.CurrentSchemaVersion,
                "6000.5.10f1",
                "full-content",
                includesContentHashes: true,
                new[] { badFile },
                new[] { badAsset });
            var forged = new PortableBuildSnapshot
            {
                SchemaVersion = PortableBuildSnapshot.CurrentSchemaVersion,
                EngineVersion = "6000.5.10f1",
                ReadProfile = "full-content",
                IncludesContentHashes = true,
                SnapshotId = forgedId,
                Files = new[] { badFile },
                Assets = new[] { badAsset }
            };

            var validation = PortableBuildSnapshotBuilder.ValidateIntegrity(forged);
            Assert.False(validation.IsValid);
            Assert.Contains(validation.Errors, e => e.Contains("SerializedFileName", StringComparison.Ordinal));
            Assert.Throws<InvalidDataException>(() => PortableBuildSnapshotBuilder.FromJson(JsonSerializer.Serialize(forged)));
        }

        private sealed class TempDirectory : IDisposable
        {
            public string Path { get; } = System.IO.Path.Combine(
                System.IO.Path.GetTempPath(),
                "AssetStudio_PortableSnapshot_" + Guid.NewGuid().ToString("N"));

            public TempDirectory()
            {
                Directory.CreateDirectory(Path);
            }

            public void Dispose()
            {
                try
                {
                    if (Directory.Exists(Path))
                    {
                        Directory.Delete(Path, recursive: true);
                    }
                }
                catch (IOException)
                {
                }
                catch (UnauthorizedAccessException)
                {
                }
            }
        }
    }
}

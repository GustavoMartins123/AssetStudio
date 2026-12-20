#nullable enable
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using AssetStudio.Indexing;
using K4os.Compression.LZ4;
using Microsoft.Data.Sqlite;
using Xunit;
using Xunit.Abstractions;

namespace AssetStudio.Tests
{
    public sealed class CacheIndexAndContainersTests : IDisposable
    {
        private static readonly string PrimaryUnityFsFixture =
            UnityFixtureCorpus.File("6000.5/fixture/StandaloneWindows64/lz4/fixture");
        private static readonly string PlayerMonoAssetsFixture =
            UnityFixtureCorpus.File("6000.5/player-mono/sharedassets0.assets");
        private static readonly string PlayerMonoResSFixture =
            UnityFixtureCorpus.File("6000.5/player-mono/sharedassets0.assets.resS");
        private static readonly string PlayerMonoResourceFixture =
            UnityFixtureCorpus.File("6000.5/player-mono/sharedassets0.resource");

        private readonly ITestOutputHelper _output;
        private readonly string _workRoot;

        public CacheIndexAndContainersTests(ITestOutputHelper output)
        {
            _output = output;
            _workRoot = Path.Combine(
                Path.GetTempPath(),
                "AssetStudioCacheContainersTests",
                Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_workRoot);
        }

        public void Dispose()
        {
            SqliteConnection.ClearAllPools();
            TryDeleteDirectory(_workRoot);
        }

        // =========================================================================
        // 1. Deterministic Index Signature, Manifest, Diff, and Case-Sensitivity
        // =========================================================================

        [Fact]
        public void DeterministicSignatureAndManifest_SameSizeSameCountReplacement_DetectedAcrossSampledAndFullModes()
        {
            var projectDir = CreateSubDir("sig_same_size");
            var cacheDir = CreateSubDir("sig_same_size_cache");
            Directory.CreateDirectory(Path.Combine(projectDir, "bundles"));

            var fileA = Path.Combine(projectDir, "bundles", "alpha.bundle");
            var fileB = Path.Combine(projectDir, "bundles", "beta.bundle");
            var payloadA = CreateDeterministicBytes(128 * 1024, seed: 0x13);
            var payloadB = CreateDeterministicBytes(64 * 1024, seed: 0x29);
            File.WriteAllBytes(fileA, payloadA);
            File.WriteAllBytes(fileB, payloadB);

            var fixedUtc = new DateTime(2025, 05, 01, 12, 00, 00, DateTimeKind.Utc);
            File.SetLastWriteTimeUtc(fileA, fixedUtc);
            File.SetLastWriteTimeUtc(fileB, fixedUtc);

            using var cache = new SQLiteProjectIndexCache(cacheDir, caseSensitivePaths: true);

            var scan1 = ProjectScanner.ScanFolder(projectDir);
            var legacyDigest1 = ComputeLegacySizeAndCountDigest(scan1);
            var sig1 = cache.GetFolderSignature(scan1);
            var manifest1 = cache.ComputeFolderManifest(scan1, ContentFingerprintMode.Sampled);

            // Replace middle bytes (inside sampled mid window) keeping EXACT size, file count, AND LastWriteTimeUtc.
            var modifiedMid = (byte[])payloadA.Clone();
            modifiedMid[modifiedMid.Length / 2] ^= 0xFF;
            File.WriteAllBytes(fileA, modifiedMid);
            File.SetLastWriteTimeUtc(fileA, fixedUtc);

            var scan2 = ProjectScanner.ScanFolder(projectDir);
            var legacyDigest2 = ComputeLegacySizeAndCountDigest(scan2);
            var sig2 = cache.GetFolderSignature(scan2);
            var manifest2 = cache.ComputeFolderManifest(scan2, ContentFingerprintMode.Sampled);

            // Legacy size+count signature misses same-size replacement completely; deterministic signature catches it.
            Assert.Equal(legacyDigest1, legacyDigest2);
            Assert.Equal(scan1.TotalFiles, scan2.TotalFiles);
            Assert.Equal(scan1.TotalBytes, scan2.TotalBytes);
            Assert.NotEqual(sig1, sig2);

            var diffMid = SQLiteProjectIndexCache.DiffFolderManifests(manifest1, manifest2);
            Assert.True(diffMid.HasChanges);
            Assert.Empty(diffMid.Added);
            Assert.Empty(diffMid.Removed);
            Assert.Single(diffMid.Modified);
            Assert.Single(diffMid.Unchanged);
            Assert.Equal("bundles/alpha.bundle", diffMid.Modified[0].RelativePath);
            Assert.Equal("bundles/beta.bundle", diffMid.Unchanged[0].RelativePath);

            // Replace tail bytes keeping exact size and timestamp -> sampled signature catches it.
            var modifiedTail = (byte[])modifiedMid.Clone();
            modifiedTail[^32] ^= 0x5A;
            File.WriteAllBytes(fileA, modifiedTail);
            File.SetLastWriteTimeUtc(fileA, fixedUtc);

            var scan3 = ProjectScanner.ScanFolder(projectDir);
            var sig3 = cache.GetFolderSignature(scan3);
            Assert.Equal(legacyDigest2, ComputeLegacySizeAndCountDigest(scan3));
            Assert.NotEqual(sig2, sig3);

            // Replace an interior byte outside head/mid/tail 4 KiB windows (offset 20 KiB in 128 KiB file)
            // while preserving EXACT size AND LastWriteTimeUtc -> full streaming SHA-256 verification catches it.
            var baselineScan = ProjectScanner.ScanFolder(projectDir);
            var baselineFullSig = cache.GetFolderSignature(baselineScan, forceFullContentHash: true);
            var baselineFullManifest = cache.ComputeFolderManifest(baselineScan, ContentFingerprintMode.Full);

            var modifiedInterior = (byte[])modifiedTail.Clone();
            modifiedInterior[20 * 1024] ^= 0xC3;
            File.WriteAllBytes(fileA, modifiedInterior);
            File.SetLastWriteTimeUtc(fileA, fixedUtc);

            var mutatedScan = ProjectScanner.ScanFolder(projectDir);
            var mutatedFullSig = cache.GetFolderSignature(mutatedScan, forceFullContentHash: true);
            var mutatedSampledManifest = cache.ComputeFolderManifest(mutatedScan, ContentFingerprintMode.Sampled);

            Assert.NotEqual(baselineFullSig, mutatedFullSig);
            var verifiedDiff = SQLiteProjectIndexCache.DiffFolderManifests(
                baselineFullManifest,
                mutatedSampledManifest,
                verifyFullHashOnTimestampMatch: true);
            Assert.True(verifiedDiff.HasChanges);
            Assert.Single(verifiedDiff.Modified);
            Assert.Equal("bundles/alpha.bundle", verifiedDiff.Modified[0].RelativePath);

            // Also verify Added + Removed + Unchanged classification in DiffFolderManifests.
            var fileC = Path.Combine(projectDir, "bundles", "gamma.bundle");
            File.WriteAllBytes(fileC, CreateDeterministicBytes(16 * 1024, seed: 0x77));
            File.Delete(fileB);

            var scan5 = ProjectScanner.ScanFolder(projectDir);
            var manifest5 = cache.ComputeFolderManifest(scan5, ContentFingerprintMode.Sampled);
            var diffAddRemove = SQLiteProjectIndexCache.DiffFolderManifests(mutatedSampledManifest, manifest5);
            Assert.Single(diffAddRemove.Added);
            Assert.Equal("bundles/gamma.bundle", diffAddRemove.Added[0].RelativePath);
            Assert.Single(diffAddRemove.Removed);
            Assert.Equal("bundles/beta.bundle", diffAddRemove.Removed[0].RelativePath);
            Assert.Empty(diffAddRemove.Modified);
            Assert.Single(diffAddRemove.Unchanged);
            Assert.Equal("bundles/alpha.bundle", diffAddRemove.Unchanged[0].RelativePath);

            Assert.All(baselineFullManifest.Entries, e => Assert.StartsWith("f:", e.ContentFingerprint, StringComparison.Ordinal));
            Assert.All(mutatedSampledManifest.Entries, e => Assert.StartsWith("s:", e.ContentFingerprint, StringComparison.Ordinal));
        }

        [Fact]
        public void DeterministicManifestAndCache_CaseSensitiveMode_PreservesDistinctCasePaths()
        {
            var cacheDir = CreateSubDir("case_sensitive_cache");
            var projectRoot = Path.Combine(_workRoot, "UnixProjectRoot");

            var pathUpper = Path.Combine(projectRoot, "Data", "BundleA.bundle");
            var pathLower = Path.Combine(projectRoot, "data", "bundlea.bundle");
            var pathMixed = Path.Combine(projectRoot, "Data", "bundlea.bundle");

            var scanCaseSensitive = new ProjectScanResult(projectRoot, new[]
            {
                new ScannedFileInfo(pathUpper, 4096, ProjectFileKind.UnityBundle, lastWriteTimeUtcTicks: 1000, contentSampleHash: 0x101),
                new ScannedFileInfo(pathLower, 4096, ProjectFileKind.UnityBundle, lastWriteTimeUtcTicks: 1000, contentSampleHash: 0x202),
                new ScannedFileInfo(pathMixed, 4096, ProjectFileKind.UnityBundle, lastWriteTimeUtcTicks: 1000, contentSampleHash: 0x303)
            });

            var manifestCs = SQLiteProjectIndexCache.ComputeFolderManifest(
                scanCaseSensitive,
                caseSensitive: true,
                ContentFingerprintMode.Sampled);

            Assert.Equal(3, manifestCs.Entries.Count);
            Assert.Equal(
                new[] { "Data/BundleA.bundle", "Data/bundlea.bundle", "data/bundlea.bundle" },
                manifestCs.Entries.Select(e => e.RelativePath).ToArray());

            // Modifying only the lowercase file leaves both uppercase/mixed paths unchanged in case-sensitive diff.
            var scanAfterModify = new ProjectScanResult(projectRoot, new[]
            {
                new ScannedFileInfo(pathUpper, 4096, ProjectFileKind.UnityBundle, lastWriteTimeUtcTicks: 1000, contentSampleHash: 0x101),
                new ScannedFileInfo(pathLower, 4096, ProjectFileKind.UnityBundle, lastWriteTimeUtcTicks: 1000, contentSampleHash: 0x999),
                new ScannedFileInfo(pathMixed, 4096, ProjectFileKind.UnityBundle, lastWriteTimeUtcTicks: 1000, contentSampleHash: 0x303)
            });
            var manifestAfterModify = SQLiteProjectIndexCache.ComputeFolderManifest(
                scanAfterModify,
                caseSensitive: true,
                ContentFingerprintMode.Sampled);

            Assert.NotEqual(manifestCs.Signature, manifestAfterModify.Signature);
            var diff = SQLiteProjectIndexCache.DiffFolderManifests(manifestCs, manifestAfterModify);
            Assert.Single(diff.Modified);
            Assert.Equal("data/bundlea.bundle", diff.Modified[0].RelativePath);
            Assert.Equal(2, diff.Unchanged.Count);

            // Persist all 3 distinct-case paths into SQLite + mmap .idx sidecar in case-sensitive mode.
            using var csCache = new SQLiteProjectIndexCache(cacheDir, caseSensitivePaths: true);
            var handles = new List<AssetHandle>
            {
                BuildSyntheticHandle("CAB-SAME", pathUpper, 10, "MeshUpper", ClassIDType.Mesh, caseSensitive: true),
                BuildSyntheticHandle("CAB-SAME", pathLower, 10, "MeshLower", ClassIDType.Mesh, caseSensitive: true),
                BuildSyntheticHandle("CAB-SAME", pathMixed, 10, "MeshMixed", ClassIDType.Mesh, caseSensitive: true)
            };

            Assert.True(csCache.SaveIndexCache(projectRoot, manifestCs.Signature, scanCaseSensitive, "6000.0.1f1", handles, markIndexingCompleted: true));

            var loadedMmap = csCache.LoadIndexCache(projectRoot, manifestCs.Signature);
            var loadedSqlite = csCache.LoadIndexCacheFromSqliteOnly(projectRoot, manifestCs.Signature);
            Assert.NotNull(loadedMmap);
            Assert.NotNull(loadedSqlite);
            Assert.Equal(3, loadedMmap!.Count);
            Assert.Equal(3, loadedSqlite!.Count);
            Assert.Contains(loadedMmap, h => h.OriginalPath == pathUpper && h.Name == "MeshUpper");
            Assert.Contains(loadedMmap, h => h.OriginalPath == pathLower && h.Name == "MeshLower");
            Assert.Contains(loadedMmap, h => h.OriginalPath == pathMixed && h.Name == "MeshMixed");

            // Case-insensitive signature collapses path casing when metadata matches.
            var scanUpperOnly = new ProjectScanResult(projectRoot, new[]
            {
                new ScannedFileInfo(pathUpper, 4096, ProjectFileKind.UnityBundle, lastWriteTimeUtcTicks: 1000, contentSampleHash: 0x101)
            });
            var scanLowerSameContent = new ProjectScanResult(projectRoot, new[]
            {
                new ScannedFileInfo(pathLower, 4096, ProjectFileKind.UnityBundle, lastWriteTimeUtcTicks: 1000, contentSampleHash: 0x101)
            });
            Assert.NotEqual(
                SQLiteProjectIndexCache.ComputeFolderSignature(scanUpperOnly, caseSensitive: true),
                SQLiteProjectIndexCache.ComputeFolderSignature(scanLowerSameContent, caseSensitive: true));
            Assert.Equal(
                SQLiteProjectIndexCache.ComputeFolderSignature(scanUpperOnly, caseSensitive: false),
                SQLiteProjectIndexCache.ComputeFolderSignature(scanLowerSameContent, caseSensitive: false));
        }

        // =========================================================================
        // 2. Granular Per-Bundle Invalidation, Atomic Sidecar/Snapshot Swap,
        //    and Resumable Indexing Checkpoints
        // =========================================================================

        [Fact]
        public async Task GranularPerBundleInvalidation_PreservesUntouchedBundlesAcrossAllTablesAndUpdatesOnlyChangedBundles()
        {
            var projectDir = CreateSubDir("granular_project");
            var cacheDir = CreateSubDir("granular_cache");
            const int bundleCount = 40;
            const int assetsPerBundle = 25;

            var bundlePaths = new string[bundleCount];
            for (int b = 0; b < bundleCount; b++)
            {
                var p = Path.Combine(projectDir, $"bundle_{b:D3}.bundle");
                File.WriteAllBytes(p, CreateDeterministicBytes(8192, seed: (byte)(b + 1)));
                bundlePaths[b] = p;
            }

            using var cache = new SQLiteProjectIndexCache(cacheDir);
            var scanInitial = ProjectScanner.ScanFolder(projectDir);
            var sigInitial = cache.GetFolderSignature(scanInitial);

            var allHandles = new List<AssetHandle>(bundleCount * assetsPerBundle);
            var relations = new SemanticAssetRelations();
            var scenes = new List<IndexedSceneRecord>(bundleCount);

            for (int b = 0; b < bundleCount; b++)
            {
                var sfName = $"CAB-B{b:D3}";
                var bundleHandles = BuildBundleHandles(sfName, bundlePaths[b], assetsPerBundle, namePrefix: $"V1_B{b:D3}");
                allHandles.AddRange(bundleHandles);

                relations.SourceFiles.Add(new SemanticSourceFileEntry(sfName, bundlePaths[b], "6000.0.1f1", assetsPerBundle));
                relations.AssetEdges.Add(new SemanticAssetEdgeRelation(
                    sourceAssetId: bundleHandles[0].UniqueID,
                    edgeKind: "mesh_material",
                    slotName: "m_Materials[0]",
                    slotIndex: 0,
                    targetAssetId: bundleHandles[1].UniqueID,
                    sourceFileId: 0,
                    sourcePathId: bundleHandles[0].PathID,
                    targetFileId: 0,
                    targetPathId: bundleHandles[1].PathID,
                    isResolved: true));
                relations.ModelGroups.Add(new SemanticModelGroupRelation(
                    groupId: $"grp_{b:D3}",
                    groupKind: "prefab",
                    groupName: $"Model_{b:D3}",
                    rootGameObjectAssetId: bundleHandles[0].UniqueID,
                    rootGameObjectName: bundleHandles[0].Name,
                    animatorAssetId: string.Empty,
                    avatarAssetId: string.Empty,
                    controllerAssetId: string.Empty,
                    sourceFileName: sfName,
                    confidence: 100,
                    confidenceReason: "test"));
                relations.ModelGroupMeshes.Add(new SemanticModelGroupMeshRelation(
                    groupId: $"grp_{b:D3}",
                    meshAssetId: bundleHandles[2].UniqueID,
                    rendererAssetId: bundleHandles[0].UniqueID,
                    rendererType: "MeshRenderer",
                    gameObjectAssetId: bundleHandles[0].UniqueID,
                    gameObjectName: bundleHandles[0].Name,
                    slotIndex: 0,
                    localToWorldMatrix: null,
                    confidence: 100,
                    confidenceReason: "test"));
                scenes.Add(new IndexedSceneRecord
                {
                    Name = $"Scene_{b:D3}",
                    ScenePath = $"Assets/Scenes/Scene_{b:D3}.unity",
                    BuildIndex = b,
                    EntrySerializedFileName = sfName,
                    EntryOriginalPath = bundlePaths[b],
                    ContainerKey = $"scene_{b:D3}",
                    SourceKind = "bundle",
                    GameObjectCount = 10,
                    RendererCount = 2
                });
            }

            Assert.True(cache.SaveIndexCache(projectDir, sigInitial, scanInitial, "6000.0.1f1", allHandles, markIndexingCompleted: true));
            Assert.True(cache.SaveSemanticRelations(projectDir, sigInitial, relations, replaceExisting: true));
            Assert.True(cache.SaveScenes(projectDir, sigInitial, scenes, replaceExisting: true));

            // Seed PreviewCacheEntries for bundle 5 (to be invalidated) and bundle 6 (untouched).
            var previewAssetB5 = allHandles[5 * assetsPerBundle].UniqueID;
            var previewAssetB6 = allHandles[6 * assetsPerBundle].UniqueID;
            cache.SavePreviewCachePayload(projectDir, sigInitial, previewAssetB5, "mesh_thumb", 1, "256", new byte[] { 1, 2, 3, 4, 5, 6, 7, 8 });
            cache.SavePreviewCachePayload(projectDir, sigInitial, previewAssetB6, "mesh_thumb", 1, "256", new byte[] { 9, 8, 7, 6, 5, 4, 3, 2 });

            var dbPath = cache.GetDbPath(projectDir);
            var originalSourceIds = ReadSourceFileIdsByOriginalPath(dbPath);
            Assert.Equal(bundleCount, originalSourceIds.Count);

            // Part A: Granular invalidation of bundle 5 (removed from disk).
            File.Delete(bundlePaths[5]);
            var scanAfterDelete = ProjectScanner.ScanFolder(projectDir);
            var invResult = await cache.InvalidateSourceFilesAsync(
                projectDir,
                sigInitial,
                new[] { bundlePaths[5] },
                updatedScanResult: scanAfterDelete);

            Assert.True(invResult.Success);
            Assert.Equal(1, invResult.RemovedSourceFileCount);
            Assert.Equal(assetsPerBundle, invResult.RemovedAssetCount);
            Assert.Equal(bundleCount - 1, invResult.PreservedSourceFileCount);
            Assert.Equal((bundleCount - 1) * assetsPerBundle, invResult.PreservedAssetCount);
            Assert.True(invResult.SidecarRefreshed);

            // Untouched bundles keep exact SourceFiles.Id and rows across all tables.
            var sourceIdsAfterDelete = ReadSourceFileIdsByOriginalPath(dbPath);
            Assert.False(sourceIdsAfterDelete.ContainsKey(bundlePaths[5]));
            for (int b = 0; b < bundleCount; b++)
            {
                if (b == 5) continue;
                Assert.Equal(originalSourceIds[bundlePaths[b]], sourceIdsAfterDelete[bundlePaths[b]]);
            }

            Assert.Equal(bundleCount - 1, CountTableRows(dbPath, "ModelGroups"));
            Assert.Equal(bundleCount - 1, CountTableRows(dbPath, "ModelGroupMeshes"));
            Assert.Equal(bundleCount - 1, CountTableRows(dbPath, "AssetEdges"));
            Assert.Equal(bundleCount - 1, CountTableRows(dbPath, "Scenes"));
            Assert.Equal(1, CountTableRows(dbPath, "PreviewCacheEntries")); // bundle 5 removed, bundle 6 preserved!

            // Part B: Granular update of bundle 12 (modified on disk with updated handles, semantic relations, and scene).
            File.WriteAllBytes(bundlePaths[12], CreateDeterministicBytes(8192, seed: 0xEE));
            var scanAfterModify = ProjectScanner.ScanFolder(projectDir);
            var replacementHandles = BuildBundleHandles("CAB-B012", bundlePaths[12], assetsPerBundle + 5, namePrefix: "V2_B012");
            var replacementRelations = new SemanticAssetRelations();
            replacementRelations.SourceFiles.Add(new SemanticSourceFileEntry("CAB-B012", bundlePaths[12], "6000.0.1f1", replacementHandles.Count));
            replacementRelations.AssetEdges.Add(new SemanticAssetEdgeRelation(
                sourceAssetId: replacementHandles[0].UniqueID,
                edgeKind: "mesh_material",
                slotName: "m_Materials[0]",
                slotIndex: 0,
                targetAssetId: replacementHandles[1].UniqueID,
                sourceFileId: 0,
                sourcePathId: replacementHandles[0].PathID,
                targetFileId: 0,
                targetPathId: replacementHandles[1].PathID,
                isResolved: true));
            replacementRelations.ModelGroups.Add(new SemanticModelGroupRelation(
                groupId: "grp_012_v2",
                groupKind: "prefab",
                groupName: "Model_012_Updated",
                rootGameObjectAssetId: replacementHandles[0].UniqueID,
                rootGameObjectName: replacementHandles[0].Name,
                animatorAssetId: string.Empty,
                avatarAssetId: string.Empty,
                controllerAssetId: string.Empty,
                sourceFileName: "CAB-B012",
                confidence: 100,
                confidenceReason: "updated"));
            replacementRelations.ModelGroupMeshes.Add(new SemanticModelGroupMeshRelation(
                groupId: "grp_012_v2",
                meshAssetId: replacementHandles[2].UniqueID,
                rendererAssetId: replacementHandles[0].UniqueID,
                rendererType: "MeshRenderer",
                gameObjectAssetId: replacementHandles[0].UniqueID,
                gameObjectName: replacementHandles[0].Name,
                slotIndex: 0,
                localToWorldMatrix: null,
                confidence: 100,
                confidenceReason: "updated"));
            var replacementScenes = new[]
            {
                new IndexedSceneRecord
                {
                    Name = "Scene_012_Updated",
                    ScenePath = "Assets/Scenes/Scene_012_Updated.unity",
                    BuildIndex = 12,
                    EntrySerializedFileName = "CAB-B012",
                    EntryOriginalPath = bundlePaths[12],
                    ContainerKey = "scene_012_v2",
                    SourceKind = "bundle",
                    GameObjectCount = 24,
                    RendererCount = 7
                }
            };

            var updateResult = await cache.ApplyIncrementalBundleUpdateAsync(
                projectDir,
                scanAfterModify,
                "6000.0.1f1",
                new[] { bundlePaths[12] },
                replacementHandles,
                replacementRelations,
                replacementScenes);

            Assert.True(updateResult.Success);
            Assert.Equal(1, updateResult.InvalidatedSourceFileCount);
            Assert.Equal(bundleCount - 2, updateResult.PreservedSourceFileCount);
            Assert.Equal(replacementHandles.Count, updateResult.UpsertedHandleCount);
            Assert.Equal(((bundleCount - 2) * assetsPerBundle) + replacementHandles.Count, updateResult.TotalAssetCount);
            Assert.True(updateResult.SidecarPublished);

            // Untouched bundles STILL keep their exact original SourceFiles.Id!
            var sourceIdsAfterUpdate = ReadSourceFileIdsByOriginalPath(dbPath);
            for (int b = 0; b < bundleCount; b++)
            {
                if (b == 5 || b == 12) continue;
                Assert.Equal(originalSourceIds[bundlePaths[b]], sourceIdsAfterUpdate[bundlePaths[b]]);
            }

            // Verify mmap .idx sidecar and SQLite return exact updated assets!
            var loadedMmap = cache.LoadIndexCache(projectDir, updateResult.Signature);
            var loadedSqlite = cache.LoadIndexCacheFromSqliteOnly(projectDir, updateResult.Signature);
            Assert.NotNull(loadedMmap);
            Assert.NotNull(loadedSqlite);
            Assert.Equal(updateResult.TotalAssetCount, loadedMmap!.Count);
            Assert.Equal(updateResult.TotalAssetCount, loadedSqlite!.Count);
            Assert.DoesNotContain(loadedMmap, h => h.Name.StartsWith("V1_B005_", StringComparison.Ordinal));
            Assert.DoesNotContain(loadedMmap, h => h.Name.StartsWith("V1_B012_", StringComparison.Ordinal));
            Assert.Equal(replacementHandles.Count, loadedMmap.Count(h => h.Name.StartsWith("V2_B012_", StringComparison.Ordinal)));
            Assert.Equal(assetsPerBundle, loadedMmap.Count(h => h.Name.StartsWith("V1_B006_", StringComparison.Ordinal)));

            // Verify updated model group and scene replaced the old ones while preserving untouched ones.
            Assert.Equal(bundleCount - 1, CountTableRows(dbPath, "ModelGroups"));
            Assert.Equal(bundleCount - 1, CountTableRows(dbPath, "Scenes"));
            var loadedScenes = cache.GetIndexedScenes(projectDir, updateResult.Signature);
            Assert.Contains(loadedScenes, s => s.Name == "Scene_012_Updated" && s.GameObjectCount == 24);
            Assert.DoesNotContain(loadedScenes, s => s.Name == "Scene_012");
            Assert.DoesNotContain(loadedScenes, s => s.Name == "Scene_005");
            Assert.Contains(loadedScenes, s => s.Name == "Scene_006");
        }

        [Fact]
        public void AtomicSidecarAndIndexSnapshotSwap_CorruptTempNeverDamagesLiveFiles()
        {
            var projectDir = CreateSubDir("atomic_project");
            var cacheDir = CreateSubDir("atomic_cache");
            var snapshotDir = CreateSubDir("atomic_snapshots");

            var bundlePath = Path.Combine(projectDir, "main.bundle");
            File.WriteAllBytes(bundlePath, CreateDeterministicBytes(16384, seed: 0x41));

            using var cache = new SQLiteProjectIndexCache(cacheDir);
            var scan = ProjectScanner.ScanFolder(projectDir);
            var sig = cache.GetFolderSignature(scan);
            var handles = BuildBundleHandles("CAB-ATOMIC", bundlePath, 60, "AtomicAsset");

            Assert.True(cache.SaveIndexCache(projectDir, sig, scan, "6000.0.1f1", handles, markIndexingCompleted: true));

            var idxPath = cache.GetIdxPath(projectDir);
            Assert.True(File.Exists(idxPath));
            var liveIdxBytesBefore = File.ReadAllBytes(idxPath);

            // 1) Corrupt staged .tmp sidecar -> TryPublishStagedSidecar MUST fail, delete .tmp, and leave live .idx intact!
            Assert.True(MmapProjectIndexSidecar.TryStageSidecar(
                idxPath,
                sig,
                SQLiteProjectIndexCache.SemanticSchemaVersion,
                handles,
                caseSensitivePaths: false,
                out var stagedTmp));
            Assert.True(File.Exists(stagedTmp));

            var corruptedTmp = File.ReadAllBytes(stagedTmp);
            corruptedTmp[^11] ^= 0xFF; // break checksum
            File.WriteAllBytes(stagedTmp, corruptedTmp);

            Assert.False(MmapProjectIndexSidecar.TryPublishStagedSidecar(stagedTmp, idxPath));
            Assert.False(File.Exists(stagedTmp));
            Assert.Equal(liveIdxBytesBefore, File.ReadAllBytes(idxPath));
            var loadedAfterBadSidecar = cache.LoadIndexCache(projectDir, sig);
            Assert.NotNull(loadedAfterBadSidecar);
            Assert.Equal(60, loadedAfterBadSidecar!.Count);

            // Also verify truncated staged temp fails cleanly without touching live .idx.
            var truncatedTmp = MmapProjectIndexSidecar.CreateUniqueTempSidecarPath(idxPath);
            File.WriteAllBytes(truncatedTmp, liveIdxBytesBefore.AsSpan(0, 32).ToArray());
            Assert.False(MmapProjectIndexSidecar.TryPublishStagedSidecar(truncatedTmp, idxPath));
            Assert.False(File.Exists(truncatedTmp));
            Assert.Equal(liveIdxBytesBefore, File.ReadAllBytes(idxPath));

            // 2) Atomic SQLite snapshot publish + corrupt temp recovery.
            var snapshotPath = Path.Combine(snapshotDir, "index_snapshot.db");
            Assert.True(cache.PublishIndexSnapshotAtomically(projectDir, snapshotPath));
            Assert.True(File.Exists(snapshotPath));
            var validSnapshotBytes = File.ReadAllBytes(snapshotPath);
            Assert.Equal(60, CountTableRows(snapshotPath, "Assets"));

            // Inject header corruption into staged temp before verification -> live snapshot remains byte-for-byte intact.
            string? observedTempPath = null;
            var corruptHeaderPublish = cache.PublishIndexSnapshotAtomically(
                projectDir,
                snapshotPath,
                beforeVerifyHook: tmp =>
                {
                    observedTempPath = tmp;
                    var bytes = File.ReadAllBytes(tmp);
                    bytes[0] = (byte)'X';
                    File.WriteAllBytes(tmp, bytes);
                });
            Assert.False(corruptHeaderPublish);
            Assert.NotNull(observedTempPath);
            Assert.False(File.Exists(observedTempPath!));
            Assert.Equal(validSnapshotBytes, File.ReadAllBytes(snapshotPath));

            // Inject mid-page SQLite corruption (header still valid, PRAGMA quick_check catches it) -> rejected cleanly.
            var corruptPagePublish = cache.PublishIndexSnapshotAtomically(
                projectDir,
                snapshotPath,
                beforeVerifyHook: tmp =>
                {
                    observedTempPath = tmp;
                    var bytes = File.ReadAllBytes(tmp);
                    int pageOffset = Math.Min(bytes.Length - 64, 8192);
                    for (int i = 0; i < 64; i++)
                    {
                        bytes[pageOffset + i] ^= 0xFF;
                    }
                    File.WriteAllBytes(tmp, bytes);
                });
            Assert.False(corruptPagePublish);
            Assert.False(File.Exists(observedTempPath!));
            Assert.Equal(validSnapshotBytes, File.ReadAllBytes(snapshotPath));
            Assert.Equal(60, CountTableRows(snapshotPath, "Assets"));
            Assert.Empty(Directory.GetFiles(snapshotDir, "*.tmp"));
        }

        [Fact]
        public void ResumableIndexingCheckpoint_InterruptedAtHalfway_ResumesWithZeroRedundantWorkAndDetectsStaleFiles()
        {
            var projectDir = CreateSubDir("resume_project");
            var cacheDir = CreateSubDir("resume_cache");
            const int bundleCount = 12;

            var sourceFixture = UnityBundleBuilder.ReadSourceContent(PrimaryUnityFsFixture);
            var bundlePaths = new string[bundleCount];
            for (int i = 0; i < bundleCount; i++)
            {
                var renamed = sourceFixture.Renamed(i + 1);
                bundlePaths[i] = UnityBundleBuilder.WriteLz4Bundle(
                    Path.Combine(projectDir, $"seg_{i:D2}.bundle"),
                    renamed);
            }

            var scan1 = ProjectScanner.ScanFolder(projectDir);
            var manifest1 = SQLiteProjectIndexCache.ComputeFolderManifest(scan1, caseSensitive: OperatingSystem.IsLinux(), ContentFingerprintMode.Sampled);
            Assert.Equal(bundleCount, manifest1.Entries.Count);

            // Simulate indexing run #1 interrupted at 50% (first 6 bundles committed).
            var firstHalfEntries = manifest1.Entries.Take(bundleCount / 2).ToList();
            var firstHalfHandles = new List<AssetHandle>();
            var firstHalfCpFiles = new List<IndexingCheckpointFile>(firstHalfEntries.Count);

            foreach (var entry in firstHalfEntries)
            {
                firstHalfHandles.AddRange(ParseRealBundleToHandles(entry.FullPath));
                firstHalfCpFiles.Add(new IndexingCheckpointFile(
                    RelativePath: entry.RelativePath,
                    OriginalPath: entry.FullPath,
                    FileSize: entry.Size,
                    LastWriteTimeUtcTicks: entry.LastWriteTimeUtcTicks,
                    ContentFingerprint: entry.ContentFingerprint,
                    Stage: "assets_indexed",
                    CommittedAtUtc: DateTime.UtcNow));
            }

            using (var cacheRun1 = new SQLiteProjectIndexCache(cacheDir))
            {
                Assert.True(cacheRun1.SaveIndexingCheckpoint(
                    projectDir,
                    scan1,
                    stage: "assets_indexed",
                    newlyCommittedFiles: firstHalfCpFiles,
                    newlyCommittedHandles: firstHalfHandles,
                    unityVersion: sourceFixture.UnityRevision,
                    clearPreviousFiles: true));

                var loadedCp = cacheRun1.LoadIndexingCheckpoint(projectDir);
                Assert.NotNull(loadedCp);
                Assert.Equal(bundleCount / 2, loadedCp!.CompletedFiles);
                Assert.Equal(SQLiteProjectIndexCache.SemanticSchemaVersion, loadedCp.SchemaVersion);
            }

            // Simulate crash/restart with a brand-new SQLiteProjectIndexCache instance.
            int parsedOnResume = 0;
            using (var cacheRun2 = new SQLiteProjectIndexCache(cacheDir))
            {
                var plan = cacheRun2.PlanResumableIndexing(projectDir, scan1);
                Assert.True(plan.CanResume);
                Assert.Equal(bundleCount / 2, plan.SkippedCommittedFiles.Count);
                Assert.Equal(bundleCount / 2, plan.PendingFiles.Count);
                Assert.Empty(plan.StaleCommittedFiles);

                // Parse ONLY the pending half (0 redundant parses of already-committed files!).
                var pendingHandles = new List<AssetHandle>();
                foreach (var pendingEntry in plan.PendingFiles)
                {
                    pendingHandles.AddRange(ParseRealBundleToHandles(pendingEntry.FullPath));
                    parsedOnResume++;
                }

                Assert.Equal(bundleCount / 2, parsedOnResume);
                Assert.True(cacheRun2.FinalizeResumedIndexing(projectDir, scan1, sourceFixture.UnityRevision, pendingHandles));

                var sig1 = cacheRun2.GetFolderSignature(scan1);
                var loadedMmap = cacheRun2.LoadIndexCache(projectDir, sig1);
                var loadedSqlite = cacheRun2.LoadIndexCacheFromSqliteOnly(projectDir, sig1);
                Assert.NotNull(loadedMmap);
                Assert.NotNull(loadedSqlite);
                Assert.Equal(firstHalfHandles.Count + pendingHandles.Count, loadedMmap!.Count);
                Assert.Equal(loadedMmap.Count, loadedSqlite!.Count);
                Assert.Null(cacheRun2.LoadIndexingCheckpoint(projectDir));
            }

            // Part B: Checkpoint at 50%, modify 1 already-committed bundle on disk, verify PlanResumableIndexing marks it stale.
            var cacheDirB = CreateSubDir("resume_cache_stale");
            using (var cacheB = new SQLiteProjectIndexCache(cacheDirB))
            {
                Assert.True(cacheB.SaveIndexingCheckpoint(
                    projectDir,
                    scan1,
                    stage: "assets_indexed",
                    newlyCommittedFiles: firstHalfCpFiles,
                    newlyCommittedHandles: firstHalfHandles,
                    unityVersion: sourceFixture.UnityRevision,
                    clearPreviousFiles: true));

                // Overwrite bundle #0 with a different CAB (mutated content).
                var targetFile = firstHalfEntries[0].FullPath;
                var mutatedContent = sourceFixture.Renamed(99);
                UnityBundleBuilder.WriteLz4Bundle(targetFile, mutatedContent);

                var scanMutated = ProjectScanner.ScanFolder(projectDir);
                var planStale = cacheB.PlanResumableIndexing(projectDir, scanMutated);
                Assert.True(planStale.CanResume);
                Assert.Equal((bundleCount / 2) - 1, planStale.SkippedCommittedFiles.Count);
                Assert.Equal((bundleCount / 2) + 1, planStale.PendingFiles.Count);
                Assert.Single(planStale.StaleCommittedFiles);
                Assert.Equal(firstHalfEntries[0].RelativePath, planStale.StaleCommittedFiles[0].RelativePath);

                var remainingHandles = new List<AssetHandle>();
                foreach (var pending in planStale.PendingFiles)
                {
                    remainingHandles.AddRange(ParseRealBundleToHandles(pending.FullPath));
                }

                Assert.True(cacheB.FinalizeResumedIndexing(
                    projectDir,
                    scanMutated,
                    sourceFixture.UnityRevision,
                    remainingHandles,
                    staleSourcePathsToRemove: planStale.StaleCommittedFiles.Select(f => f.OriginalPath).ToArray()));

                var sigMutated = cacheB.GetFolderSignature(scanMutated);
                var finalHandles = cacheB.LoadIndexCache(projectDir, sigMutated);
                Assert.NotNull(finalHandles);
                Assert.Contains(finalHandles!, h => h.SerializedFileName.StartsWith("CAB-63", StringComparison.OrdinalIgnoreCase)); // 99 = 0x63
                Assert.DoesNotContain(finalHandles!, h => h.OriginalPath == targetFile && h.SerializedFileName.StartsWith("CAB-01", StringComparison.OrdinalIgnoreCase));
            }
        }

        // =========================================================================
        // 3. Remaining Unity Containers (MultiBundle, Direct ZIP/APK/OBB/AAB,
        //    Optional Zstd & Oodle Compression Registry)
        // =========================================================================

        [Fact]
        public void MultiBundleReader_ConcatenatedRealUnityFsFixturesWithPadding_LoadsAllSegmentsZeroCopy()
        {
            var dir = CreateSubDir("multibundle");
            var sourceFixture = UnityBundleBuilder.ReadSourceContent(PrimaryUnityFsFixture);
            const int segmentCount = 4;

            var loosePaths = new string[segmentCount];
            var segmentBytes = new byte[segmentCount][];
            for (int i = 0; i < segmentCount; i++)
            {
                var renamed = sourceFixture.Renamed(i + 10);
                loosePaths[i] = UnityBundleBuilder.WriteLz4Bundle(Path.Combine(dir, $"loose_{i}.bundle"), renamed);
                segmentBytes[i] = File.ReadAllBytes(loosePaths[i]);
            }

            // Concatenate 4 real UnityFS bundles with a 128-byte zero alignment gap between segment 1 and segment 2.
            var multiPath = Path.Combine(dir, "combined.bundle");
            var expectedOffsets = new long[segmentCount];
            using (var fs = new FileStream(multiPath, FileMode.Create, FileAccess.Write))
            {
                for (int i = 0; i < segmentCount; i++)
                {
                    if (i == 2)
                    {
                        fs.Write(new byte[128]); // alignment gap
                    }
                    expectedOffsets[i] = fs.Position;
                    fs.Write(segmentBytes[i]);
                }
            }

            // 1) MultiBundleReader.FindAllSegments detects all 4 segments with exact offsets & sizes.
            var slices = MultiBundleReader.FindAllSegments(multiPath);
            Assert.Equal(segmentCount, slices.Count);
            for (int i = 0; i < segmentCount; i++)
            {
                Assert.Equal(i, slices[i].Index);
                Assert.Equal(expectedOffsets[i], slices[i].Offset);
                Assert.Equal(segmentBytes[i].Length, slices[i].Size);
                Assert.Equal("UnityFS", slices[i].Signature);
                Assert.True(slices[i].Version >= 6u);
            }

            // 2) OpenAllSegmentReaders backs every segment with zero-copy SubStream + SharedFileHandle.
            var readers = MultiBundleReader.OpenAllSegmentReaders(multiPath);
            try
            {
                Assert.Equal(segmentCount, readers.Count);
                for (int i = 0; i < segmentCount; i++)
                {
                    var sub = Assert.IsType<SubStream>(readers[i].BaseStream);
                    Assert.NotNull(sub.SharedHandle);
                    Assert.Equal(expectedOffsets[i], sub.Offset);
                    Assert.Equal(segmentBytes[i].Length, sub.Length);
                    Assert.True(MultiBundleReader.TrySplitVirtualPath(readers[i].FullPath, out var parent, out var idx));
                    Assert.Equal(Path.GetFullPath(multiPath), parent);
                    Assert.Equal(i, idx);
                }
            }
            finally
            {
                foreach (var r in readers)
                {
                    r.Dispose();
                }
            }

            // 3) AssetsManager loads ALL 4 segments seamlessly with 100% object & payload parity,
            // preserving the real physical container path on every SerializedFile while reading each
            // segment via a zero-copy SubStream/SharedFileHandle with virtual path identity.
            var expectedObjects = LoadObjectSnapshots(loosePaths);
            using var manager = new AssetsManager { LazyLoading = false };
            manager.LoadFiles(multiPath);

            Assert.Equal(segmentCount, manager.assetsFileList.Count);
            Assert.All(manager.assetsFileList, f => Assert.Equal(Path.GetFullPath(multiPath), f.originalPath));
            Assert.Equal(segmentCount, manager.assetsFileList.Select(f => f.fileName).Distinct(StringComparer.Ordinal).Count());

            var actualObjects = ExtractObjectSnapshots(manager);
            AssertObjectSnapshotsEqual(expectedObjects, actualObjects);

            // 4) Also verify legacy UnityRaw header followed by a UnityFS bundle in the same stream.
            using var mixedStream = new MemoryStream();
            var legacyRawSegment = BuildMinimalLegacyUnityRawHeader(completeFileSize: 256);
            mixedStream.Write(legacyRawSegment);
            mixedStream.Write(segmentBytes[0]);
            mixedStream.Position = 0;

            var mixedSlices = MultiBundleReader.FindAllSegments(mixedStream);
            Assert.Equal(2, mixedSlices.Count);
            Assert.Equal("UnityRaw", mixedSlices[0].Signature);
            Assert.Equal(0L, mixedSlices[0].Offset);
            Assert.Equal(256L, mixedSlices[0].Size);
            Assert.Equal("UnityFS", mixedSlices[1].Signature);
            Assert.Equal(256L, mixedSlices[1].Offset);
            Assert.Equal(segmentBytes[0].Length, mixedSlices[1].Size);
        }

        [Fact]
        public void ArchiveContainerReader_DirectZipApkObbAab_StoreZeroCopyDeflateSiblingResourcesAndZipSlip()
        {
            var dir = CreateSubDir("archives");
            var sourceFixture = UnityBundleBuilder.ReadSourceContent(PrimaryUnityFsFixture);
            var bundle0 = UnityBundleBuilder.WriteLz4Bundle(Path.Combine(dir, "b0.bundle"), sourceFixture.Renamed(20));
            var bundle1 = UnityBundleBuilder.WriteLz4Bundle(Path.Combine(dir, "b1.bundle"), sourceFixture.Renamed(21));
            var expectedBundle0 = LoadObjectSnapshots(new[] { bundle0 });
            var expectedBothBundles = LoadObjectSnapshots(new[] { bundle0, bundle1 });
            var expectedPlayerMono = LoadObjectSnapshots(new[] { PlayerMonoAssetsFixture });
            Assert.Contains(expectedPlayerMono.Values, v => v.Type == ClassIDType.Texture2D && v.Payload is { Length: > 0 });
            Assert.Contains(expectedPlayerMono.Values, v => v.Type == ClassIDType.AudioClip && v.Payload is { Length: > 0 });

            // 1) .apk with BOTH Store (zero-copy SubStream) and Deflate entries + virtual paths.
            var apkPath = Path.Combine(dir, "sample.apk");
            WriteZipArchive(apkPath, new[]
            {
                ("assets/bin/Data/stored.bundle", bundle0, CompressionLevel.NoCompression),
                ("assets/aa/Android/deflated.bundle", bundle1, CompressionLevel.Optimal),
                ("AndroidManifest.xml", CreateTempFile(dir, "manifest.xml", Encoding.UTF8.GetBytes("<manifest/>")), CompressionLevel.Optimal)
            });

            using (var reader = ArchiveContainerReader.Open(apkPath))
            {
                Assert.True(reader.IsAndroidUnityPackage);
                Assert.Empty(reader.RejectedUnsafeEntries);

                var storedEntry = Assert.Single(reader.Entries, e => e.NormalizedPath == "assets/bin/Data/stored.bundle");
                var deflatedEntry = Assert.Single(reader.Entries, e => e.NormalizedPath == "assets/aa/Android/deflated.bundle");
                Assert.True(storedEntry.IsStored);
                Assert.True(deflatedEntry.IsDeflate);
                Assert.Equal($"{Path.GetFullPath(apkPath)}!assets/bin/Data/stored.bundle", storedEntry.VirtualPath);

                // Prove zero-copy SubStream + SharedFileHandle backing on Store entry!
                using var storedStream = reader.OpenEntryStream(storedEntry);
                var subStream = Assert.IsType<SubStream>(storedStream);
                Assert.NotNull(subStream.SharedHandle);
                Assert.Equal(new FileInfo(bundle0).Length, subStream.Length);

                // Deflate entry streams on demand with exact size.
                using var deflatedStream = reader.OpenEntryStream(deflatedEntry);
                Assert.Equal(new FileInfo(bundle1).Length, deflatedStream.Length);
            }

            using (var apkManager = new AssetsManager { LazyLoading = false })
            {
                apkManager.LoadFiles(apkPath);
                Assert.Equal(2, apkManager.assetsFileList.Count);
                Assert.All(apkManager.assetsFileList, f => Assert.Contains("!", f.originalPath, StringComparison.Ordinal));
                AssertObjectSnapshotsEqual(expectedBothBundles, ExtractObjectSnapshots(apkManager));
            }

            // 2) .obb and .aab containers with Store & Deflate entries.
            var obbPath = Path.Combine(dir, "main.1.sample.obb");
            WriteZipArchive(obbPath, new[]
            {
                ("assets/aa/Android/obb_data.bundle", bundle0, CompressionLevel.NoCompression)
            });
            using (var obbManager = new AssetsManager { LazyLoading = false })
            {
                obbManager.LoadFiles(obbPath);
                Assert.Single(obbManager.assetsFileList);
                Assert.EndsWith("!assets/aa/Android/obb_data.bundle", obbManager.assetsFileList[0].originalPath, StringComparison.Ordinal);
                AssertObjectSnapshotsEqual(expectedBundle0, ExtractObjectSnapshots(obbManager));
            }

            var aabPath = Path.Combine(dir, "release.aab");
            WriteZipArchive(aabPath, new[]
            {
                ("base/assets/bin/Data/aab_data.bundle", bundle0, CompressionLevel.Optimal)
            });
            using (var aabManager = new AssetsManager { LazyLoading = false })
            {
                aabManager.LoadFiles(aabPath);
                Assert.Single(aabManager.assetsFileList);
                Assert.EndsWith("!base/assets/bin/Data/aab_data.bundle", aabManager.assetsFileList[0].originalPath, StringComparison.Ordinal);
                AssertObjectSnapshotsEqual(expectedBundle0, ExtractObjectSnapshots(aabManager));
            }

            // 3) Direct .zip loading of loose serialized file + sibling .resS and .resource inside the same archive!
            var zipResourcesPath = Path.Combine(dir, "player_mono_resources.zip");
            WriteZipArchive(zipResourcesPath, new[]
            {
                ("Data/sharedassets0.assets", PlayerMonoAssetsFixture, CompressionLevel.NoCompression),
                ("Data/sharedassets0.assets.resS", PlayerMonoResSFixture, CompressionLevel.NoCompression),
                ("Data/sharedassets0.resource", PlayerMonoResourceFixture, CompressionLevel.Optimal)
            });

            using (var archiveReader = ArchiveContainerReader.Open(zipResourcesPath))
            {
                var assetsEntry = Assert.Single(archiveReader.Entries, e => e.NormalizedPath == "Data/sharedassets0.assets");
                Assert.True(archiveReader.TryFindSiblingResource(assetsEntry.NormalizedPath, "sharedassets0.assets.resS", out var resSEntry));
                Assert.Equal("Data/sharedassets0.assets.resS", resSEntry!.NormalizedPath);
                Assert.True(archiveReader.TryFindSiblingResource(assetsEntry.NormalizedPath, "sharedassets0.resource", out var resourceEntry));
                Assert.Equal("Data/sharedassets0.resource", resourceEntry!.NormalizedPath);
            }

            using (var resManager = new AssetsManager { LazyLoading = false })
            {
                resManager.LoadFiles(zipResourcesPath);
                var sf = Assert.Single(resManager.assetsFileList);
                Assert.Equal($"{Path.GetFullPath(zipResourcesPath)}!Data/sharedassets0.assets", sf.fullName);
                AssertObjectSnapshotsEqual(expectedPlayerMono, ExtractObjectSnapshots(resManager));
            }

            // Also verify root-level loose .assets + .resS/.resource inside a .zip (no subdirectory).
            var zipRootResourcesPath = Path.Combine(dir, "player_mono_root.zip");
            WriteZipArchive(zipRootResourcesPath, new[]
            {
                ("sharedassets0.assets", PlayerMonoAssetsFixture, CompressionLevel.NoCompression),
                ("sharedassets0.assets.resS", PlayerMonoResSFixture, CompressionLevel.NoCompression),
                ("sharedassets0.resource", PlayerMonoResourceFixture, CompressionLevel.NoCompression)
            });
            using (var rootManager = new AssetsManager { LazyLoading = false })
            {
                rootManager.LoadFiles(zipRootResourcesPath);
                Assert.Single(rootManager.assetsFileList);
                AssertObjectSnapshotsEqual(expectedPlayerMono, ExtractObjectSnapshots(rootManager));
            }

            // 4) Zip-Slip security rejection: malicious paths rejected while safe Unity bundle still loads cleanly.
            var evilZipPath = Path.Combine(dir, "zipslip.zip");
            WriteRawZipWithExactNames(evilZipPath, new[]
            {
                ("../../evil.assets", Encoding.UTF8.GetBytes("bad1")),
                ("/etc/passwd", Encoding.UTF8.GetBytes("bad2")),
                ("C:\\Windows\\evil.assets", Encoding.UTF8.GetBytes("bad3")),
                ("safe/../../escape.bundle", Encoding.UTF8.GetBytes("bad4")),
                ("assets/bin/Data/safe.bundle", File.ReadAllBytes(bundle0))
            });

            Assert.Throws<InvalidDataException>(() =>
            {
                using var strictReader = ArchiveContainerReader.Open(evilZipPath, throwOnUnsafeEntry: true);
            });

            using (var safeReader = ArchiveContainerReader.Open(evilZipPath, throwOnUnsafeEntry: false))
            {
                Assert.Equal(4, safeReader.RejectedUnsafeEntries.Count);
                var onlyValid = Assert.Single(safeReader.Entries);
                Assert.Equal("assets/bin/Data/safe.bundle", onlyValid.NormalizedPath);
            }

            using (var zipSlipManager = new AssetsManager { LazyLoading = false })
            {
                zipSlipManager.LoadFiles(evilZipPath);
                Assert.Single(zipSlipManager.assetsFileList);
                AssertObjectSnapshotsEqual(expectedBundle0, ExtractObjectSnapshots(zipSlipManager));
                Assert.True(zipSlipManager.Diagnostics.Count >= 4, "Expected diagnostics for rejected Zip-Slip entries.");
            }
        }

        [Fact]
        public void BlockCompressionRegistry_ZstdBlocksInfoAndDataBlocks_AllReadModesAndNativeProbe()
        {
            var dir = CreateSubDir("zstd_blocks");
            var sourceFixture = UnityBundleBuilder.ReadSourceContent(PrimaryUnityFsFixture);
            var expectedObjects = LoadObjectSnapshots(new[] { PrimaryUnityFsFixture });

            // Build a multi-block UnityFS bundle (64 KiB chunks => >= 6 blocks, exercising parallel decode)
            // where BOTH BlocksInfo AND every data block are Zstd-compressed!
            var zstdBundlePath = UnityBundleBuilder.WriteCustomCodecBundle(
                Path.Combine(dir, "zstd_all.bundle"),
                sourceFixture,
                blockChunkSize: 64 * 1024,
                blocksInfoCodecId: 5,
                dataBlockCodecId: 5,
                compress: UnityBundleBuilder.CompressZstd);

            // 1) Eager + Parallel (>= 4 blocks) via BundleFile directly
            using (var r1 = new FileReader(zstdBundlePath))
            using (var b1 = new BundleFile(r1))
            {
                Assert.True(b1.DecompressedBlockCount >= 4, $"Expected >= 4 blocks for parallel decode, got {b1.DecompressedBlockCount}.");
                Assert.True(b1.UsedParallelDecompression);
                Assert.Equal(sourceFixture.Nodes.Count, b1.fileList.Length);
                for (int i = 0; i < sourceFixture.Nodes.Count; i++)
                {
                    Assert.Equal(sourceFixture.Nodes[i].Data, ReadAllBytes(b1.fileList[i].stream!));
                }
            }

            // 2) Partial serializedFilesOnly mode
            using (var r2 = new FileReader(zstdBundlePath))
            using (var b2 = new BundleFile(r2, null, allowParallelDecompression: true, serializedFilesOnly: true))
            {
                var serIdx = sourceFixture.Nodes.FindIndex(n => (n.Flags & 4u) != 0);
                Assert.NotNull(b2.fileList[serIdx].stream);
                Assert.Equal(sourceFixture.Nodes[serIdx].Data, ReadAllBytes(b2.fileList[serIdx].stream!));
            }

            // 3) Lazy / random-access block decompression mode (RegisteredCodecBlockStream)
            using (var r3 = new FileReader(zstdBundlePath))
            using (var b3 = new BundleFile(r3, null, allowParallelDecompression: true, lazyBlockDecompression: true))
            {
                Assert.True(b3.UsedLazyBlockDecompression);
                Assert.Equal(sourceFixture.Nodes.Count, b3.fileList.Length);
                for (int i = 0; i < sourceFixture.Nodes.Count; i++)
                {
                    var sub = Assert.IsType<SubStream>(b3.fileList[i].stream);
                    Assert.Equal(sourceFixture.Nodes[i].Data, ReadAllBytes(sub));
                }
            }

            // 4) Full AssetsManager load verifying every object & .resS/.resource payload
            using (var manager = new AssetsManager { LazyLoading = false })
            {
                manager.LoadFiles(zstdBundlePath);
                Assert.Single(manager.assetsFileList);
                AssertObjectSnapshotsEqual(expectedObjects, ExtractObjectSnapshots(manager));
            }

            // 5) Real native libzstd probe check (tests native decode if installed on host, else fail-closed diagnostic)
            var sampleRaw = CreateDeterministicBytes(4096, seed: 0x33);
            var sampleZstd = UnityBundleBuilder.CompressZstd(sampleRaw);
            var nativeProvider = new ZstdBlockCompressionProvider(requireNativeLibrary: true);
            if (ZstdBlockCompressionProvider.TryProbeNativeLibrary(out var loadedLib, out _))
            {
                _output.WriteLine($"Native libzstd detected on host: {loadedLib}");
                Assert.True(nativeProvider.IsAvailable);
                var dst = new byte[sampleRaw.Length];
                Assert.Equal(sampleRaw.Length, nativeProvider.Decompress(sampleZstd, dst, codecId: 5));
                Assert.Equal(sampleRaw, dst);
            }
            else
            {
                Assert.False(nativeProvider.IsAvailable);
                Assert.NotNull(nativeProvider.UnavailableDiagnostic);
                Assert.Contains(ZstdBlockCompressionProvider.LibraryPathEnvironmentVariable, nativeProvider.UnavailableDiagnostic!, StringComparison.Ordinal);
                var ex = Assert.Throws<BlockCompressionUnavailableException>(() =>
                {
                    var dst = new byte[sampleRaw.Length];
                    nativeProvider.Decompress(sampleZstd, dst, codecId: 5);
                });
                Assert.Contains(ZstdBlockCompressionProvider.LibraryPathEnvironmentVariable, ex.Message, StringComparison.Ordinal);
            }
        }

        [Fact]
        public void BlockCompressionRegistry_OodleCustomProviderRoundTripAndMissingNativeFailClosed()
        {
            var dir = CreateSubDir("oodle_blocks");
            var sourceFixture = UnityBundleBuilder.ReadSourceContent(PrimaryUnityFsFixture);
            var expectedObjects = LoadObjectSnapshots(new[] { PrimaryUnityFsFixture });
            const int oodleCodecId = 6;

            // Encode blocks with standard OodleLZ 2-byte header (0x8C, 0x06) + LZ4 payload for deterministic round-trip testing.
            static byte[] MockOodleEncode(byte[] raw)
            {
                var maxLen = LZ4Codec.MaximumOutputSize(raw.Length);
                var encoded = new byte[2 + maxLen];
                encoded[0] = 0x8C;
                encoded[1] = 0x06;
                int written = LZ4Codec.Encode(raw, 0, raw.Length, encoded, 2, maxLen, LZ4Level.L00_FAST);
                Assert.True(written > 0);
                return encoded.AsSpan(0, 2 + written).ToArray();
            }

            static int MockOodleDecode(ReadOnlySpan<byte> compressed, Span<byte> destination, int codecId)
            {
                if (compressed.Length < 2 || !OodleBlockCompressionProvider.IsOodleFrame(compressed))
                {
                    throw new IOException($"Invalid mock Oodle header for codec {codecId}.");
                }

                return LZ4Codec.Decode(compressed.Slice(2), destination);
            }

            var oodleBundlePath = UnityBundleBuilder.WriteCustomCodecBundle(
                Path.Combine(dir, "oodle_all.bundle"),
                sourceFixture,
                blockChunkSize: 64 * 1024,
                blocksInfoCodecId: oodleCodecId,
                dataBlockCodecId: oodleCodecId,
                compress: MockOodleEncode);

            // 1) Round-trip through BundleFile (eager/parallel + lazy random-access) and AssetsManager with registered provider.
            var customOodleProvider = OodleBlockCompressionProvider.CreateWithCustomDecoder(MockOodleDecode, explicitCodecId: oodleCodecId);
            using (BlockCompressionRegistry.Register(oodleCodecId, customOodleProvider))
            {
                Assert.True(BlockCompressionRegistry.HasExplicitCodecRegistration(oodleCodecId));

                using (var r1 = new FileReader(oodleBundlePath))
                using (var b1 = new BundleFile(r1))
                {
                    Assert.True(b1.DecompressedBlockCount >= 4);
                    Assert.True(b1.UsedParallelDecompression);
                    for (int i = 0; i < sourceFixture.Nodes.Count; i++)
                    {
                        Assert.Equal(sourceFixture.Nodes[i].Data, ReadAllBytes(b1.fileList[i].stream!));
                    }
                }

                using (var rLazy = new FileReader(oodleBundlePath))
                using (var bLazy = new BundleFile(rLazy, null, allowParallelDecompression: true, lazyBlockDecompression: true))
                {
                    Assert.True(bLazy.UsedLazyBlockDecompression);
                    for (int i = 0; i < sourceFixture.Nodes.Count; i++)
                    {
                        var sub = Assert.IsType<SubStream>(bLazy.fileList[i].stream);
                        Assert.Equal(sourceFixture.Nodes[i].Data, ReadAllBytes(sub));
                    }
                }

                using (var manager = new AssetsManager { LazyLoading = false })
                {
                    manager.LoadFiles(oodleBundlePath);
                    Assert.Single(manager.assetsFileList);
                    AssertObjectSnapshotsEqual(expectedObjects, ExtractObjectSnapshots(manager));
                }
            }

            Assert.False(BlockCompressionRegistry.HasExplicitCodecRegistration(oodleCodecId));

            // 2) Missing native Oodle library fails closed with actionable diagnostic (never silent corruption).
            var previousEnv = Environment.GetEnvironmentVariable(OodleBlockCompressionProvider.LibraryPathEnvironmentVariable);
            try
            {
                Environment.SetEnvironmentVariable(
                    OodleBlockCompressionProvider.LibraryPathEnvironmentVariable,
                    Path.Combine(dir, "nonexistent_oo2core_9.dll"));

                if (!OodleBlockCompressionProvider.TryProbeNativeLibrary(out _, out var probeDiag))
                {
                    Assert.NotNull(probeDiag);
                    Assert.Contains(OodleBlockCompressionProvider.LibraryPathEnvironmentVariable, probeDiag!, StringComparison.Ordinal);

                    using (var rFail = new FileReader(oodleBundlePath))
                    {
                        var ex = Assert.Throws<BlockCompressionUnavailableException>(() => new BundleFile(rFail));
                        Assert.Equal("Oodle", ex.CodecName);
                        Assert.Equal(oodleCodecId, ex.CodecId);
                        Assert.Contains(OodleBlockCompressionProvider.LibraryPathEnvironmentVariable, ex.Message, StringComparison.Ordinal);
                    }

                    using (var failManager = new AssetsManager { LazyLoading = false })
                    {
                        failManager.LoadFiles(oodleBundlePath);
                        Assert.Empty(failManager.assetsFileList);
                        var diag = Assert.Single(failManager.Diagnostics, d => d.Code == AssetDiagnosticCode.FormatUnsupported);
                        Assert.Equal(AssetDiagnosticSeverity.Error, diag.Severity);
                        Assert.Contains(OodleBlockCompressionProvider.LibraryPathEnvironmentVariable, diag.Message, StringComparison.Ordinal);
                    }
                }
            }
            finally
            {
                Environment.SetEnvironmentVariable(OodleBlockCompressionProvider.LibraryPathEnvironmentVariable, previousEnv);
            }
        }

        // =========================================================================
        // 4. Before-vs-After Benchmarks (Persisted to Gitignored scratch/benchmarks)
        // =========================================================================

        [Fact]
        public async Task Benchmarks_BeforeVsAfter_WritesStructuredJsonReport()
        {
            var benchDir = CreateSubDir("benchmarks_work");

            // Benchmark 1: Full Rebuild vs Granular 1-Bundle Update (120 bundles x 50 assets = 6,000 assets)
            var granularBench = await RunGranularInvalidationBenchmarkAsync(Path.Combine(benchDir, "granular"));

            // Benchmark 2: Direct Store .apk Zero-Copy SubStream vs Full Extraction (32 MiB Store entry)
            var archiveBench = RunStoreArchiveZeroCopyBenchmark(Path.Combine(benchDir, "archive_store"));

            // Benchmark 3: MultiBundle Zero-Copy SubStream Streaming vs Naive Full-File Copy (16 MiB, 4 real segments)
            var multiBundleBench = RunMultiBundleZeroCopyBenchmark(Path.Combine(benchDir, "multibundle"));

            // Benchmark 4: Resumable 50% Checkpoint Resume vs Full Re-Parse (20 real UnityFS bundles)
            var resumableBench = RunResumableCheckpointBenchmark(Path.Combine(benchDir, "resumable"));

            var report = new
            {
                generated_utc = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture),
                runtime = Environment.Version.ToString(),
                os = Environment.OSVersion.ToString(),
                processor_count = Environment.ProcessorCount,
                benchmarks = new
                {
                    granular_invalidation_vs_full_rebuild = granularBench,
                    archive_store_zerocopy_vs_full_extraction = archiveBench,
                    multibundle_zerocopy_streaming_vs_full_copy = multiBundleBench,
                    resumable_indexing_50pct_checkpoint_vs_full_reindex = resumableBench
                }
            };

            var repoRoot = SyntheticSerializedFile.LocateRepositoryRoot();
            var outputPath = Path.Combine(repoRoot, "scratch", "benchmarks", "cache-containers", "benchmarks.json");
            Directory.CreateDirectory(Path.GetDirectoryName(outputPath)!);
            var json = JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true });
            File.WriteAllText(outputPath, json, Encoding.UTF8);

            Assert.True(File.Exists(outputPath));
            using var parsed = JsonDocument.Parse(File.ReadAllText(outputPath));
            Assert.True(parsed.RootElement.TryGetProperty("benchmarks", out _));

            _output.WriteLine($"Benchmark report written to: {outputPath}");
            _output.WriteLine(json);
        }

        private async Task<object> RunGranularInvalidationBenchmarkAsync(string dir)
        {
            // Part A: Pure SQLite + mmap sidecar persistence (300 bundles x 100 assets = 30,000 assets, 1 changed bundle)
            var projectDir = Path.Combine(dir, "proj_sqlite");
            var fullCacheDir = Path.Combine(dir, "cache_sqlite_full");
            var incCacheDir = Path.Combine(dir, "cache_sqlite_inc");
            Directory.CreateDirectory(projectDir);
            Directory.CreateDirectory(fullCacheDir);
            Directory.CreateDirectory(incCacheDir);

            const int bundleCount = 300;
            const int assetsPerBundle = 100;
            const int iterations = 3;

            var bundlePaths = new string[bundleCount];
            var allHandles = new List<AssetHandle>(bundleCount * assetsPerBundle);
            for (int b = 0; b < bundleCount; b++)
            {
                var p = Path.Combine(projectDir, $"b_{b:D3}.bundle");
                File.WriteAllBytes(p, CreateDeterministicBytes(4096, seed: (byte)((b % 250) + 1)));
                bundlePaths[b] = p;
                allHandles.AddRange(BuildBundleHandles($"CAB-G{b:D3}", p, assetsPerBundle, $"Asset_{b:D3}"));
            }

            using var fullCache = new SQLiteProjectIndexCache(fullCacheDir);
            using var incCache = new SQLiteProjectIndexCache(incCacheDir);
            var scan = ProjectScanner.ScanFolder(projectDir);
            var sig = incCache.GetFolderSignature(scan);

            // Seed both caches once before timing
            Assert.True(fullCache.SaveIndexCache(projectDir, sig, scan, "6000.0.1f1", allHandles, markIndexingCompleted: true));
            Assert.True(incCache.SaveIndexCache(projectDir, sig, scan, "6000.0.1f1", allHandles, markIndexingCompleted: true));

            var fullRebuildMs = new List<double>(iterations);
            var granularUpdateMs = new List<double>(iterations);

            for (int iter = 0; iter < iterations; iter++)
            {
                File.WriteAllBytes(bundlePaths[0], CreateDeterministicBytes(4096, seed: (byte)(0x80 + iter)));
                var iterScan = ProjectScanner.ScanFolder(projectDir);
                var iterSig = fullCache.GetFolderSignature(iterScan);
                var replacement = BuildBundleHandles("CAB-G000", bundlePaths[0], assetsPerBundle, $"Updated_{iter}");

                var mergedFull = new List<AssetHandle>(allHandles.Count);
                mergedFull.AddRange(replacement);
                for (int i = assetsPerBundle; i < allHandles.Count; i++)
                {
                    mergedFull.Add(allHandles[i]);
                }

                // True full cache rebuild (invalidate entire project cache and rewrite all 300 bundles / 30,000 assets)
                var swFull = Stopwatch.StartNew();
                fullCache.DeleteIndexCache(projectDir);
                Assert.True(fullCache.SaveIndexCache(projectDir, iterSig, iterScan, "6000.0.1f1", mergedFull, markIndexingCompleted: true));
                swFull.Stop();
                fullRebuildMs.Add(swFull.Elapsed.TotalMilliseconds);

                // Granular 1-bundle update preserving all 299 untouched bundles in-place
                File.WriteAllBytes(bundlePaths[0], CreateDeterministicBytes(4096, seed: (byte)(0xA0 + iter)));
                var incScan = ProjectScanner.ScanFolder(projectDir);
                _ = incCache.GetFolderSignature(incScan);
                var replacement2 = BuildBundleHandles("CAB-G000", bundlePaths[0], assetsPerBundle, $"Granular_{iter}");

                var swInc = Stopwatch.StartNew();
                var res = await incCache.ApplyIncrementalBundleUpdateAsync(
                    projectDir,
                    incScan,
                    "6000.0.1f1",
                    new[] { bundlePaths[0] },
                    replacement2);
                swInc.Stop();

                Assert.True(res.Success);
                Assert.Equal(bundleCount - 1, res.PreservedSourceFileCount);
                Assert.Equal(bundleCount * assetsPerBundle, res.TotalAssetCount);
                granularUpdateMs.Add(swInc.Elapsed.TotalMilliseconds);
            }

            // Part B: End-to-end real UnityFS project update (24 real bundles, 1 changed bundle: full re-parse + SaveIndexCache vs diff + parse 1 + ApplyIncrementalBundleUpdateAsync)
            var e2eDir = Path.Combine(dir, "proj_e2e");
            var e2eCacheFullDir = Path.Combine(dir, "cache_e2e_full");
            var e2eCacheIncDir = Path.Combine(dir, "cache_e2e_inc");
            Directory.CreateDirectory(e2eDir);
            Directory.CreateDirectory(e2eCacheFullDir);
            Directory.CreateDirectory(e2eCacheIncDir);

            const int realBundleCount = 24;
            var sourceFixture = UnityBundleBuilder.ReadSourceContent(PrimaryUnityFsFixture);
            var realPaths = new string[realBundleCount];
            var initialRealHandles = new List<AssetHandle>();
            for (int i = 0; i < realBundleCount; i++)
            {
                realPaths[i] = UnityBundleBuilder.WriteLz4Bundle(
                    Path.Combine(e2eDir, $"real_{i:D2}.bundle"),
                    sourceFixture.Renamed(i + 100));
                initialRealHandles.AddRange(ParseRealBundleToHandles(realPaths[i]));
            }

            var initialRealScan = ProjectScanner.ScanFolder(e2eDir);
            using var e2eFullCache = new SQLiteProjectIndexCache(e2eCacheFullDir);
            using var e2eIncCache = new SQLiteProjectIndexCache(e2eCacheIncDir);
            var initialRealManifest = e2eIncCache.ComputeFolderManifest(initialRealScan, ContentFingerprintMode.Sampled);
            Assert.True(e2eFullCache.SaveIndexCache(e2eDir, e2eFullCache.GetFolderSignature(initialRealScan), initialRealScan, sourceFixture.UnityRevision, initialRealHandles, markIndexingCompleted: true));
            Assert.True(e2eIncCache.SaveIndexCache(e2eDir, e2eIncCache.GetFolderSignature(initialRealScan), initialRealScan, sourceFixture.UnityRevision, initialRealHandles, markIndexingCompleted: true));

            // Modify 1 bundle out of 24
            UnityBundleBuilder.WriteLz4Bundle(realPaths[0], sourceFixture.Renamed(200));

            var swE2eFull = Stopwatch.StartNew();
            {
                var updatedScan = ProjectScanner.ScanFolder(e2eDir);
                var updatedSig = e2eFullCache.GetFolderSignature(updatedScan);
                var reparsedAll = new List<AssetHandle>();
                for (int i = 0; i < realPaths.Length; i++)
                {
                    reparsedAll.AddRange(ParseRealBundleToHandles(realPaths[i]));
                }
                Assert.True(e2eFullCache.SaveIndexCache(e2eDir, updatedSig, updatedScan, sourceFixture.UnityRevision, reparsedAll, markIndexingCompleted: true));
            }
            swE2eFull.Stop();

            var swE2eInc = Stopwatch.StartNew();
            {
                var updatedScan = ProjectScanner.ScanFolder(e2eDir);
                var updatedManifest = e2eIncCache.ComputeFolderManifest(updatedScan, ContentFingerprintMode.Sampled);
                var diff = SQLiteProjectIndexCache.DiffFolderManifests(initialRealManifest, updatedManifest);
                Assert.Single(diff.Modified);

                var changedHandles = new List<AssetHandle>();
                foreach (var entry in diff.Modified)
                {
                    changedHandles.AddRange(ParseRealBundleToHandles(entry.FullPath));
                }

                var incRes = await e2eIncCache.ApplyIncrementalBundleUpdateAsync(
                    e2eDir,
                    updatedScan,
                    sourceFixture.UnityRevision,
                    diff.Modified.Select(m => m.FullPath).ToArray(),
                    changedHandles);
                Assert.True(incRes.Success);
                Assert.Equal(realBundleCount - 1, incRes.PreservedSourceFileCount);
            }
            swE2eInc.Stop();

            double fullMedian = Median(fullRebuildMs);
            double granularMedian = Median(granularUpdateMs);
            return new
            {
                sqlite_cache_persistence = new
                {
                    bundle_count = bundleCount,
                    total_assets = bundleCount * assetsPerBundle,
                    changed_bundles = 1,
                    iterations,
                    before_full_rebuild_median_ms = Math.Round(fullMedian, 2),
                    after_granular_update_median_ms = Math.Round(granularMedian, 2),
                    speedup_x = Math.Round(fullMedian / Math.Max(0.01, granularMedian), 2)
                },
                end_to_end_real_bundles = new
                {
                    bundle_count = realBundleCount,
                    changed_bundles = 1,
                    before_full_reparse_and_save_ms = Math.Round(swE2eFull.Elapsed.TotalMilliseconds, 2),
                    after_manifest_diff_and_granular_update_ms = Math.Round(swE2eInc.Elapsed.TotalMilliseconds, 2),
                    speedup_x = Math.Round(swE2eFull.Elapsed.TotalMilliseconds / Math.Max(0.01, swE2eInc.Elapsed.TotalMilliseconds), 2)
                }
            };
        }

        private object RunStoreArchiveZeroCopyBenchmark(string dir)
        {
            Directory.CreateDirectory(dir);
            var sourceFixture = UnityBundleBuilder.ReadSourceContent(PrimaryUnityFsFixture);
            const long targetBundleBytes = 32L * 1024 * 1024;
            var paddedBundlePath = UnityBundleBuilder.WritePaddedUncompressedBundle(
                Path.Combine(dir, "padded_32mib.bundle"),
                sourceFixture,
                targetBundleBytes);

            var apkPath = Path.Combine(dir, "padded_32mib.apk");
            WriteZipArchive(apkPath, new[]
            {
                ("assets/bin/Data/padded_32mib.bundle", paddedBundlePath, CompressionLevel.NoCompression)
            });

            // Before: traditional ZipArchive extraction to MemoryStream + loading
            GC.Collect();
            GC.WaitForPendingFinalizers();
            long allocBeforeExtract = GC.GetTotalAllocatedBytes(precise: true);
            var swExtract = Stopwatch.StartNew();
            long extractedBytesCopied;
            int extractedObjectCount;
            using (var zip = ZipFile.OpenRead(apkPath))
            {
                var entry = zip.GetEntry("assets/bin/Data/padded_32mib.bundle")!;
                using var ms = new MemoryStream((int)entry.Length);
                using (var entryStream = entry.Open())
                {
                    entryStream.CopyTo(ms);
                }
                extractedBytesCopied = ms.Length;
                ms.Position = 0;
                using var reader = new FileReader($"{apkPath}!{entry.FullName}", ms);
                using var bundle = new BundleFile(reader);
                extractedObjectCount = bundle.fileList.Length;
            }
            swExtract.Stop();
            long extractAllocBytes = GC.GetTotalAllocatedBytes(precise: true) - allocBeforeExtract;

            // After: direct ArchiveContainerReader zero-copy SubStream/SharedFileHandle + BundleFile (lazy)
            GC.Collect();
            GC.WaitForPendingFinalizers();
            long allocBeforeZeroCopy = GC.GetTotalAllocatedBytes(precise: true);
            var swZeroCopy = Stopwatch.StartNew();
            int zeroCopyFileCount;
            using (var container = ArchiveContainerReader.Open(apkPath))
            {
                var entry = Assert.Single(container.Entries);
                Assert.True(entry.IsStored);
                using var reader = container.OpenEntryReader(entry);
                Assert.IsType<SubStream>(reader.BaseStream);
                using var bundle = new BundleFile(reader, null, allowParallelDecompression: true, lazyBlockDecompression: true);
                zeroCopyFileCount = bundle.fileList.Length;
            }
            swZeroCopy.Stop();
            long zeroCopyAllocBytes = GC.GetTotalAllocatedBytes(precise: true) - allocBeforeZeroCopy;

            Assert.Equal(extractedObjectCount, zeroCopyFileCount);
            Assert.True(zeroCopyAllocBytes < extractAllocBytes,
                $"Expected zero-copy Store allocation ({zeroCopyAllocBytes:N0} B) < full extraction ({extractAllocBytes:N0} B).");

            return new
            {
                entry_size_bytes = extractedBytesCopied,
                before_full_extract_ms = Math.Round(swExtract.Elapsed.TotalMilliseconds, 2),
                before_full_extract_alloc_bytes = extractAllocBytes,
                before_bytes_copied = extractedBytesCopied,
                after_zerocopy_substream_ms = Math.Round(swZeroCopy.Elapsed.TotalMilliseconds, 2),
                after_zerocopy_substream_alloc_bytes = zeroCopyAllocBytes,
                after_bytes_copied = 0L,
                alloc_reduction_x = Math.Round((double)extractAllocBytes / Math.Max(1L, zeroCopyAllocBytes), 2)
            };
        }

        private object RunMultiBundleZeroCopyBenchmark(string dir)
        {
            Directory.CreateDirectory(dir);
            var sourceFixture = UnityBundleBuilder.ReadSourceContent(PrimaryUnityFsFixture);
            const int segmentCount = 4;
            const long segmentTargetBytes = 4L * 1024 * 1024; // 4 x 4 MiB = 16 MiB total

            var multiPath = Path.Combine(dir, "multi_16mib.bundle");
            using (var fs = new FileStream(multiPath, FileMode.Create, FileAccess.Write))
            {
                for (int i = 0; i < segmentCount; i++)
                {
                    var segPath = UnityBundleBuilder.WritePaddedUncompressedBundle(
                        Path.Combine(dir, $"seg_{i}.bundle"),
                        sourceFixture.Renamed(i + 40),
                        segmentTargetBytes);
                    using var segIn = File.OpenRead(segPath);
                    segIn.CopyTo(fs);
                }
            }

            long multiFileSize = new FileInfo(multiPath).Length;

            // Before: naive full-file byte copy + per-segment MemoryStream copy
            GC.Collect();
            GC.WaitForPendingFinalizers();
            long allocBeforeNaive = GC.GetTotalAllocatedBytes(precise: true);
            var swNaive = Stopwatch.StartNew();
            int naiveNodes = 0;
            {
                var allBytes = File.ReadAllBytes(multiPath);
                using var msAll = new MemoryStream(allBytes, writable: false);
                var slices = MultiBundleReader.FindAllSegments(msAll);
                foreach (var slice in slices)
                {
                    var segCopy = new byte[slice.Size];
                    Buffer.BlockCopy(allBytes, (int)slice.Offset, segCopy, 0, (int)slice.Size);
                    using var segMs = new MemoryStream(segCopy, writable: false);
                    using var reader = new FileReader(MultiBundleReader.FormatVirtualPath(multiPath, slice.Index), segMs);
                    using var bundle = new BundleFile(reader, null, allowParallelDecompression: true, lazyBlockDecompression: true);
                    naiveNodes += bundle.fileList.Length;
                }
            }
            swNaive.Stop();
            long naiveAllocBytes = GC.GetTotalAllocatedBytes(precise: true) - allocBeforeNaive;

            // After: MultiBundleReader.OpenAllSegmentReaders zero-copy SubStream/SharedFileHandle
            GC.Collect();
            GC.WaitForPendingFinalizers();
            long allocBeforeStreaming = GC.GetTotalAllocatedBytes(precise: true);
            var swStreaming = Stopwatch.StartNew();
            int streamingNodes = 0;
            {
                var readers = MultiBundleReader.OpenAllSegmentReaders(multiPath);
                try
                {
                    foreach (var reader in readers)
                    {
                        using var bundle = new BundleFile(reader, null, allowParallelDecompression: true, lazyBlockDecompression: true);
                        streamingNodes += bundle.fileList.Length;
                    }
                }
                finally
                {
                    foreach (var r in readers)
                    {
                        r.Dispose();
                    }
                }
            }
            swStreaming.Stop();
            long streamingAllocBytes = GC.GetTotalAllocatedBytes(precise: true) - allocBeforeStreaming;

            Assert.Equal(naiveNodes, streamingNodes);
            Assert.True(streamingAllocBytes < naiveAllocBytes,
                $"Expected streaming allocation ({streamingAllocBytes:N0} B) < naive copy ({naiveAllocBytes:N0} B).");

            return new
            {
                file_size_bytes = multiFileSize,
                segment_count = segmentCount,
                before_naive_copy_ms = Math.Round(swNaive.Elapsed.TotalMilliseconds, 2),
                before_naive_copy_alloc_bytes = naiveAllocBytes,
                after_zerocopy_streaming_ms = Math.Round(swStreaming.Elapsed.TotalMilliseconds, 2),
                after_zerocopy_streaming_alloc_bytes = streamingAllocBytes,
                alloc_reduction_x = Math.Round((double)naiveAllocBytes / Math.Max(1L, streamingAllocBytes), 2)
            };
        }

        private object RunResumableCheckpointBenchmark(string dir)
        {
            var projectDir = Path.Combine(dir, "proj");
            var cacheFullDir = Path.Combine(dir, "cache_full");
            var cacheResumeDir = Path.Combine(dir, "cache_resume");
            Directory.CreateDirectory(projectDir);
            Directory.CreateDirectory(cacheFullDir);
            Directory.CreateDirectory(cacheResumeDir);

            const int bundleCount = 20;
            var sourceFixture = UnityBundleBuilder.ReadSourceContent(PrimaryUnityFsFixture);
            for (int i = 0; i < bundleCount; i++)
            {
                UnityBundleBuilder.WriteLz4Bundle(
                    Path.Combine(projectDir, $"pack_{i:D2}.bundle"),
                    sourceFixture.Renamed(i + 60));
            }

            var scan = ProjectScanner.ScanFolder(projectDir);
            var manifest = SQLiteProjectIndexCache.ComputeFolderManifest(scan, caseSensitive: OperatingSystem.IsLinux(), ContentFingerprintMode.Sampled);

            // Seed 50% checkpoint in cacheResumeDir before timing resume.
            var firstHalf = manifest.Entries.Take(bundleCount / 2).ToList();
            var firstHalfHandles = new List<AssetHandle>();
            var firstHalfCp = new List<IndexingCheckpointFile>(firstHalf.Count);
            foreach (var e in firstHalf)
            {
                firstHalfHandles.AddRange(ParseRealBundleToHandles(e.FullPath));
                firstHalfCp.Add(new IndexingCheckpointFile(
                    e.RelativePath, e.FullPath, e.Size, e.LastWriteTimeUtcTicks, e.ContentFingerprint, "assets_indexed", DateTime.UtcNow));
            }

            using (var seedCache = new SQLiteProjectIndexCache(cacheResumeDir))
            {
                Assert.True(seedCache.SaveIndexingCheckpoint(projectDir, scan, "assets_indexed", firstHalfCp, firstHalfHandles, sourceFixture.UnityRevision, clearPreviousFiles: true));
            }

            // Before: full restart parsing all 20 bundles from scratch after interruption
            var swFull = Stopwatch.StartNew();
            int fullParsedCount = 0;
            using (var fullCache = new SQLiteProjectIndexCache(cacheFullDir))
            {
                var allHandles = new List<AssetHandle>();
                foreach (var entry in manifest.Entries)
                {
                    allHandles.AddRange(ParseRealBundleToHandles(entry.FullPath));
                    fullParsedCount++;
                }
                Assert.True(fullCache.SaveIndexCache(projectDir, fullCache.GetFolderSignature(scan), scan, sourceFixture.UnityRevision, allHandles, markIndexingCompleted: true));
            }
            swFull.Stop();

            // After: resume from 50% checkpoint parsing ONLY the 10 remaining bundles
            var swResume = Stopwatch.StartNew();
            int resumeParsedCount = 0;
            int skippedCount;
            using (var resumeCache = new SQLiteProjectIndexCache(cacheResumeDir))
            {
                var plan = resumeCache.PlanResumableIndexing(projectDir, scan);
                Assert.True(plan.CanResume);
                skippedCount = plan.SkippedCommittedFiles.Count;

                var remainingHandles = new List<AssetHandle>();
                foreach (var entry in plan.PendingFiles)
                {
                    remainingHandles.AddRange(ParseRealBundleToHandles(entry.FullPath));
                    resumeParsedCount++;
                }
                Assert.True(resumeCache.FinalizeResumedIndexing(projectDir, scan, sourceFixture.UnityRevision, remainingHandles));
            }
            swResume.Stop();

            Assert.Equal(bundleCount, fullParsedCount);
            Assert.Equal(bundleCount / 2, skippedCount);
            Assert.Equal(bundleCount / 2, resumeParsedCount);

            return new
            {
                total_bundles = bundleCount,
                before_full_restart_parsed_bundles = fullParsedCount,
                before_full_restart_ms = Math.Round(swFull.Elapsed.TotalMilliseconds, 2),
                after_resumed_skipped_bundles = skippedCount,
                after_resumed_parsed_bundles = resumeParsedCount,
                after_resumed_ms = Math.Round(swResume.Elapsed.TotalMilliseconds, 2),
                speedup_x = Math.Round(swFull.Elapsed.TotalMilliseconds / Math.Max(0.01, swResume.Elapsed.TotalMilliseconds), 2)
            };
        }

        // =========================================================================
        // Helpers
        // =========================================================================

        private string CreateSubDir(string name)
        {
            var path = Path.Combine(_workRoot, name);
            Directory.CreateDirectory(path);
            return path;
        }

        private static string CreateTempFile(string dir, string name, byte[] content)
        {
            var path = Path.Combine(dir, name);
            File.WriteAllBytes(path, content);
            return path;
        }

        private static byte[] CreateDeterministicBytes(int length, byte seed)
        {
            var data = new byte[length];
            uint state = (uint)(seed * 2654435761u) ^ 0x9E3779B9u;
            for (int i = 0; i < data.Length; i++)
            {
                state ^= state << 13;
                state ^= state >> 17;
                state ^= state << 5;
                data[i] = (byte)state;
            }
            return data;
        }

        private static string ComputeLegacySizeAndCountDigest(ProjectScanResult scan)
        {
            return $"{scan.TotalFiles}:{scan.TotalBytes}";
        }

        private static AssetHandle BuildSyntheticHandle(
            string serializedFileName,
            string originalPath,
            long pathId,
            string name,
            ClassIDType type,
            bool caseSensitive = false)
        {
            var sourceHash = AssetHandle.BuildSourceHash(serializedFileName, originalPath, caseSensitive);
            return new AssetHandle
            {
                UniqueID = $"{serializedFileName}#{sourceHash}#{pathId}",
                Name = name,
                Type = type,
                Container = $"assets/test/{name.ToLowerInvariant()}",
                OriginalPath = originalPath,
                SerializedFileName = serializedFileName,
                PathID = pathId,
                ByteStart = pathId * 64,
                ByteSize = 128
            };
        }

        private static List<AssetHandle> BuildBundleHandles(
            string serializedFileName,
            string originalPath,
            int count,
            string namePrefix)
        {
            var list = new List<AssetHandle>(count);
            for (int i = 0; i < count; i++)
            {
                var type = (i % 4) switch
                {
                    0 => ClassIDType.GameObject,
                    1 => ClassIDType.Material,
                    2 => ClassIDType.Mesh,
                    _ => ClassIDType.Texture2D
                };
                list.Add(BuildSyntheticHandle(serializedFileName, originalPath, 1000L + i, $"{namePrefix}_{i:D3}", type));
            }
            return list;
        }

        private static List<AssetHandle> ParseRealBundleToHandles(string bundlePath)
        {
            using var manager = new AssetsManager { LazyLoading = false };
            manager.LoadFiles(bundlePath);
            var handles = new List<AssetHandle>();
            foreach (var sf in manager.assetsFileList)
            {
                foreach (var obj in sf.Objects)
                {
                    handles.Add(new AssetHandle
                    {
                        UniqueID = AssetHandle.BuildUniqueID(sf.fileName, sf.originalPath, obj.m_PathID),
                        Name = (obj as NamedObject)?.m_Name ?? obj.type.ToString(),
                        Type = obj.type,
                        Container = string.Empty,
                        OriginalPath = sf.originalPath,
                        SerializedFileName = sf.fileName,
                        PathID = obj.m_PathID,
                        ByteStart = obj.reader.byteStart,
                        ByteSize = obj.byteSize
                    });
                }
            }
            return handles;
        }

        private static Dictionary<string, long> ReadSourceFileIdsByOriginalPath(string dbPath)
        {
            var map = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
            using var conn = new SqliteConnection($"Data Source={dbPath};Mode=ReadOnly;Pooling=False");
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT Id, OriginalPath FROM SourceFiles;";
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                map[reader.GetString(1)] = reader.GetInt64(0);
            }
            return map;
        }

        private static int CountTableRows(string dbPath, string tableName)
        {
            using var conn = new SqliteConnection($"Data Source={dbPath};Mode=ReadOnly;Pooling=False");
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = $"SELECT COUNT(*) FROM {tableName};";
            return Convert.ToInt32(cmd.ExecuteScalar() ?? 0, CultureInfo.InvariantCulture);
        }

        private static byte[] ReadAllBytes(Stream stream)
        {
            stream.Position = 0;
            using var ms = new MemoryStream();
            stream.CopyTo(ms);
            return ms.ToArray();
        }

        private static double Median(List<double> values)
        {
            var sorted = values.OrderBy(v => v).ToArray();
            if (sorted.Length == 0) return 0;
            int mid = sorted.Length / 2;
            return sorted.Length % 2 == 1 ? sorted[mid] : (sorted[mid - 1] + sorted[mid]) * 0.5;
        }

        private static void WriteZipArchive(string zipPath, IEnumerable<(string EntryPath, string SourceFile, CompressionLevel Level)> entries)
        {
            using var fs = new FileStream(zipPath, FileMode.Create, FileAccess.ReadWrite);
            using var zip = new ZipArchive(fs, ZipArchiveMode.Create);
            foreach (var (entryPath, sourceFile, level) in entries)
            {
                var entry = zip.CreateEntry(entryPath, level);
                using var outStream = entry.Open();
                using var inStream = File.OpenRead(sourceFile);
                inStream.CopyTo(outStream);
            }
        }

        private static void WriteRawZipWithExactNames(string zipPath, IReadOnlyList<(string EntryName, byte[] Content)> entries)
        {
            // Write a standards-compliant ZIP archive preserving exact entry names (including traversal strings)
            // without any .NET sanitization so ArchiveContainerReader's Zip-Slip defenses are exercised directly.
            using var fs = new FileStream(zipPath, FileMode.Create, FileAccess.Write);
            var centralRecords = new List<(byte[] NameBytes, byte[] Content, uint Crc32, uint LocalOffset)>(entries.Count);

            foreach (var (entryName, content) in entries)
            {
                var nameBytes = Encoding.UTF8.GetBytes(entryName);
                uint crc = ComputeCrc32(content);
                uint localOffset = (uint)fs.Position;

                WriteUInt32LE(fs, 0x04034B50u); // Local file header signature
                WriteUInt16LE(fs, 20);          // Version needed
                WriteUInt16LE(fs, 0x0800);      // UTF-8 flag
                WriteUInt16LE(fs, 0);           // Compression: Store
                WriteUInt16LE(fs, 0);           // Mod time
                WriteUInt16LE(fs, 0);           // Mod date
                WriteUInt32LE(fs, crc);
                WriteUInt32LE(fs, (uint)content.Length);
                WriteUInt32LE(fs, (uint)content.Length);
                WriteUInt16LE(fs, (ushort)nameBytes.Length);
                WriteUInt16LE(fs, 0);           // Extra field length
                fs.Write(nameBytes);
                fs.Write(content);

                centralRecords.Add((nameBytes, content, crc, localOffset));
            }

            uint centralStart = (uint)fs.Position;
            foreach (var rec in centralRecords)
            {
                WriteUInt32LE(fs, 0x02014B50u); // Central directory signature
                WriteUInt16LE(fs, 20);
                WriteUInt16LE(fs, 20);
                WriteUInt16LE(fs, 0x0800);
                WriteUInt16LE(fs, 0);
                WriteUInt16LE(fs, 0);
                WriteUInt16LE(fs, 0);
                WriteUInt32LE(fs, rec.Crc32);
                WriteUInt32LE(fs, (uint)rec.Content.Length);
                WriteUInt32LE(fs, (uint)rec.Content.Length);
                WriteUInt16LE(fs, (ushort)rec.NameBytes.Length);
                WriteUInt16LE(fs, 0);
                WriteUInt16LE(fs, 0);
                WriteUInt16LE(fs, 0);
                WriteUInt16LE(fs, 0);
                WriteUInt32LE(fs, 0);
                WriteUInt32LE(fs, rec.LocalOffset);
                fs.Write(rec.NameBytes);
            }

            uint centralSize = (uint)fs.Position - centralStart;
            WriteUInt32LE(fs, 0x06054B50u); // EOCD
            WriteUInt16LE(fs, 0);
            WriteUInt16LE(fs, 0);
            WriteUInt16LE(fs, (ushort)centralRecords.Count);
            WriteUInt16LE(fs, (ushort)centralRecords.Count);
            WriteUInt32LE(fs, centralSize);
            WriteUInt32LE(fs, centralStart);
            WriteUInt16LE(fs, 0);
        }

        private static byte[] BuildMinimalLegacyUnityRawHeader(uint completeFileSize)
        {
            var data = new byte[completeFileSize];
            using var ms = new MemoryStream(data, writable: true);
            ms.Write("UnityRaw\0"u8);
            WriteUInt32BE(ms, 3);               // version
            ms.Write("3.x.x\0"u8);              // unityVersion
            ms.Write("3.5.0f5\0"u8);            // unityRevision
            WriteUInt32BE(ms, completeFileSize);// minimumStreamedBytes
            WriteUInt32BE(ms, 64);              // headerSize
            WriteUInt32BE(ms, 1);               // numberOfLevelsToDownloadBeforeStreaming
            WriteUInt32BE(ms, 1);               // levelCount
            WriteUInt32BE(ms, completeFileSize - 64); // compressedSize
            WriteUInt32BE(ms, completeFileSize - 64); // uncompressedSize
            WriteUInt32BE(ms, completeFileSize);// completeFileSize
            WriteUInt32BE(ms, 64);              // fileInfoHeaderSize
            ms.WriteByte(0);                    // compressed
            return data;
        }

        private static uint ComputeCrc32(ReadOnlySpan<byte> bytes)
        {
            uint crc = 0xFFFFFFFFu;
            for (int i = 0; i < bytes.Length; i++)
            {
                crc ^= bytes[i];
                for (int bit = 0; bit < 8; bit++)
                {
                    crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB88320u : crc >> 1;
                }
            }
            return ~crc;
        }

        private static void WriteUInt16LE(Stream s, ushort v)
        {
            Span<byte> b = stackalloc byte[2];
            BinaryPrimitives.WriteUInt16LittleEndian(b, v);
            s.Write(b);
        }

        private static void WriteUInt32LE(Stream s, uint v)
        {
            Span<byte> b = stackalloc byte[4];
            BinaryPrimitives.WriteUInt32LittleEndian(b, v);
            s.Write(b);
        }

        private static void WriteUInt32BE(Stream s, uint v)
        {
            Span<byte> b = stackalloc byte[4];
            BinaryPrimitives.WriteUInt32BigEndian(b, v);
            s.Write(b);
        }

        private static void TryDeleteDirectory(string path)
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
                // Best-effort cleanup.
            }
        }

        private sealed record ObjectSnapshot(ClassIDType Type, string? Name, byte[]? Payload);

        private static Dictionary<string, ObjectSnapshot> LoadObjectSnapshots(string[] paths)
        {
            using var manager = new AssetsManager { LazyLoading = false };
            manager.LoadFiles(paths);
            return ExtractObjectSnapshots(manager);
        }

        private static Dictionary<string, ObjectSnapshot> ExtractObjectSnapshots(AssetsManager manager)
        {
            var dict = new Dictionary<string, ObjectSnapshot>(StringComparer.Ordinal);
            foreach (var sf in manager.assetsFileList)
            {
                foreach (var obj in sf.Objects)
                {
                    byte[]? payload = obj switch
                    {
                        Texture2D tex when tex.image_data != null && tex.image_data.Size > 0 => tex.image_data.GetData(),
                        AudioClip clip when clip.m_AudioData != null && clip.m_AudioData.Size > 0 => clip.m_AudioData.GetData(),
                        TextAsset text => text.m_Script,
                        _ => null
                    };
                    dict[$"{sf.fileName}:{obj.m_PathID}"] = new ObjectSnapshot(obj.type, (obj as NamedObject)?.m_Name, payload);
                }
            }
            return dict;
        }

        private static void AssertObjectSnapshotsEqual(
            Dictionary<string, ObjectSnapshot> expected,
            Dictionary<string, ObjectSnapshot> actual)
        {
            Assert.Equal(expected.Count, actual.Count);
            foreach (var (key, exp) in expected)
            {
                Assert.True(actual.TryGetValue(key, out var act), $"Missing object {key}.");
                Assert.Equal(exp.Type, act!.Type);
                Assert.Equal(exp.Name, act.Name);
                Assert.Equal(exp.Payload, act.Payload);
            }
        }

        private sealed class UnityBundleBuilder
        {
            public sealed class SourceContent
            {
                public string UnityVersion { get; }
                public string UnityRevision { get; }
                public List<(string Path, uint Flags, byte[] Data)> Nodes { get; }

                public SourceContent(string unityVersion, string unityRevision, List<(string Path, uint Flags, byte[] Data)> nodes)
                {
                    UnityVersion = unityVersion;
                    UnityRevision = unityRevision;
                    Nodes = nodes;
                }

                public SourceContent Renamed(int index)
                {
                    var originalName = Nodes.Single(n => (n.Flags & 4u) != 0).Path;
                    var newName = $"CAB-{index:x2}" + originalName[6..];
                    var from = Encoding.ASCII.GetBytes(originalName);
                    var to = Encoding.ASCII.GetBytes(newName);
                    var renamedNodes = Nodes
                        .Select(n => (n.Path.Replace(originalName, newName, StringComparison.Ordinal), n.Flags, ReplaceAll(n.Data, from, to)))
                        .ToList();
                    return new SourceContent(UnityVersion, UnityRevision, renamedNodes);
                }

                private static byte[] ReplaceAll(byte[] data, byte[] from, byte[] to)
                {
                    var result = (byte[])data.Clone();
                    int searchFrom = 0;
                    while (true)
                    {
                        int rel = result.AsSpan(searchFrom).IndexOf(from);
                        if (rel < 0) return result;
                        to.CopyTo(result, searchFrom + rel);
                        searchFrom += rel + from.Length;
                    }
                }
            }

            public static SourceContent ReadSourceContent(string bundlePath)
            {
                using var reader = new FileReader(bundlePath);
                using var bundle = new BundleFile(reader);
                var nodes = new List<(string, uint, byte[])>(bundle.fileList.Length);
                for (int i = 0; i < bundle.fileList.Length; i++)
                {
                    var data = ReadAllBytes(bundle.fileList[i].stream!);
                    nodes.Add((bundle.DirectoryNodes[i].path, bundle.DirectoryNodes[i].flags, data));
                }
                return new SourceContent(bundle.m_Header.unityVersion, bundle.m_Header.unityRevision, nodes);
            }

            public static byte[] CompressZstd(byte[] raw)
            {
                var dst = new byte[checked((int)ZstandardEncoder.GetMaxCompressedLength(raw.Length))];
                Assert.True(ZstandardEncoder.TryCompress(raw, dst, out int written, quality: 3, windowLog2: ZstandardCompressionOptions.DefaultWindowLog2));
                return dst.AsSpan(0, written).ToArray();
            }

            public static byte[] CompressLz4(byte[] raw)
            {
                var dst = new byte[LZ4Codec.MaximumOutputSize(raw.Length)];
                int written = LZ4Codec.Encode(raw, 0, raw.Length, dst, 0, dst.Length, LZ4Level.L00_FAST);
                Assert.True(written > 0);
                return dst.AsSpan(0, written).ToArray();
            }

            public static string WriteLz4Bundle(string outputPath, SourceContent content)
            {
                return WriteCustomCodecBundle(
                    outputPath,
                    content,
                    blockChunkSize: 128 * 1024,
                    blocksInfoCodecId: (int)CompressionType.Lz4HC,
                    dataBlockCodecId: (int)CompressionType.Lz4HC,
                    compress: CompressLz4);
            }

            public static string WriteCustomCodecBundle(
                string outputPath,
                SourceContent content,
                int blockChunkSize,
                int blocksInfoCodecId,
                int dataBlockCodecId,
                Func<byte[], byte[]> compress)
            {
                var uncompressedStream = new MemoryStream();
                var nodes = new List<(long Offset, long Size, uint Flags, string Path)>(content.Nodes.Count);
                foreach (var (nodePath, flags, data) in content.Nodes)
                {
                    long offset = uncompressedStream.Position;
                    uncompressedStream.Write(data);
                    nodes.Add((offset, data.Length, flags, nodePath));
                }

                var rawPayload = uncompressedStream.ToArray();
                var blocks = new List<(uint Uncompressed, uint Compressed, ushort Flags)>();
                var compressedBlocks = new List<byte[]>();

                int pos = 0;
                while (pos < rawPayload.Length)
                {
                    int len = Math.Min(blockChunkSize, rawPayload.Length - pos);
                    var chunk = rawPayload.AsSpan(pos, len).ToArray();
                    var encoded = compress(chunk);
                    blocks.Add(((uint)len, (uint)encoded.Length, (ushort)dataBlockCodecId));
                    compressedBlocks.Add(encoded);
                    pos += len;
                }

                var blocksInfoRaw = BuildBlocksInfoBytes(blocks, nodes);
                var blocksInfoCompressed = blocksInfoCodecId == 0 ? blocksInfoRaw : compress(blocksInfoRaw);

                using var output = new FileStream(outputPath, FileMode.Create, FileAccess.ReadWrite);
                output.Write("UnityFS\0"u8);
                WriteUInt32BE(output, 7);
                output.Write(Encoding.UTF8.GetBytes(content.UnityVersion + "\0"));
                output.Write(Encoding.UTF8.GetBytes(content.UnityRevision + "\0"));
                long sizePos = output.Position;
                WriteInt64BE(output, 0);
                WriteUInt32BE(output, (uint)blocksInfoCompressed.Length);
                WriteUInt32BE(output, (uint)blocksInfoRaw.Length);
                uint archiveFlags = (uint)(blocksInfoCodecId & 0x3F) | (uint)ArchiveFlags.BlockInfoNeedPaddingAtStart;
                WriteUInt32BE(output, archiveFlags);

                PadTo16(output);
                output.Write(blocksInfoCompressed);
                PadTo16(output);
                foreach (var block in compressedBlocks)
                {
                    output.Write(block);
                }

                long totalLen = output.Length;
                output.Position = sizePos;
                WriteInt64BE(output, totalLen);
                return outputPath;
            }

            public static string WritePaddedUncompressedBundle(string outputPath, SourceContent content, long targetMinBytes)
            {
                long contentBytes = content.Nodes.Sum(n => (long)n.Data.Length);
                long padBytes = Math.Max(0, targetMinBytes - contentBytes);

                var nodes = new List<(long Offset, long Size, uint Flags, string Path)>(content.Nodes.Count + 1);
                long offset = 0;
                foreach (var (nodePath, flags, data) in content.Nodes)
                {
                    nodes.Add((offset, data.Length, flags, nodePath));
                    offset += data.Length;
                }
                if (padBytes > 0)
                {
                    nodes.Add((offset, padBytes, 0u, "padding.bin"));
                    offset += padBytes;
                }

                var blocks = new List<(uint Uncompressed, uint Compressed, ushort Flags)>
                {
                    ((uint)offset, (uint)offset, 0)
                };
                var blocksInfoRaw = BuildBlocksInfoBytes(blocks, nodes);
                var blocksInfoCompressed = CompressLz4(blocksInfoRaw);

                using var output = new FileStream(outputPath, FileMode.Create, FileAccess.ReadWrite);
                output.Write("UnityFS\0"u8);
                WriteUInt32BE(output, 7);
                output.Write(Encoding.UTF8.GetBytes(content.UnityVersion + "\0"));
                output.Write(Encoding.UTF8.GetBytes(content.UnityRevision + "\0"));
                long sizePos = output.Position;
                WriteInt64BE(output, 0);
                WriteUInt32BE(output, (uint)blocksInfoCompressed.Length);
                WriteUInt32BE(output, (uint)blocksInfoRaw.Length);
                uint archiveFlags = (uint)CompressionType.Lz4HC | (uint)ArchiveFlags.BlockInfoNeedPaddingAtStart;
                WriteUInt32BE(output, archiveFlags);

                PadTo16(output);
                output.Write(blocksInfoCompressed);
                PadTo16(output);
                foreach (var (_, _, data) in content.Nodes)
                {
                    output.Write(data);
                }
                if (padBytes > 0)
                {
                    output.SetLength(output.Position + padBytes);
                    output.Position = output.Length;
                }

                long totalLen = output.Length;
                output.Position = sizePos;
                WriteInt64BE(output, totalLen);
                return outputPath;
            }

            private static byte[] BuildBlocksInfoBytes(
                List<(uint Uncompressed, uint Compressed, ushort Flags)> blocks,
                IReadOnlyList<(long Offset, long Size, uint Flags, string Path)> nodes)
            {
                using var ms = new MemoryStream();
                ms.Write(new byte[16]); // uncompressedDataHash
                WriteInt32BE(ms, blocks.Count);
                foreach (var (u, c, f) in blocks)
                {
                    WriteUInt32BE(ms, u);
                    WriteUInt32BE(ms, c);
                    WriteUInt16BE(ms, f);
                }
                WriteInt32BE(ms, nodes.Count);
                foreach (var (off, sz, fl, p) in nodes)
                {
                    WriteInt64BE(ms, off);
                    WriteInt64BE(ms, sz);
                    WriteUInt32BE(ms, fl);
                    ms.Write(Encoding.UTF8.GetBytes(p + "\0"));
                }
                return ms.ToArray();
            }

            private static void PadTo16(Stream s)
            {
                while (s.Position % 16 != 0) s.WriteByte(0);
            }

            private static void WriteUInt16BE(Stream s, ushort v)
            {
                Span<byte> b = stackalloc byte[2];
                BinaryPrimitives.WriteUInt16BigEndian(b, v);
                s.Write(b);
            }

            private static void WriteInt32BE(Stream s, int v)
            {
                Span<byte> b = stackalloc byte[4];
                BinaryPrimitives.WriteInt32BigEndian(b, v);
                s.Write(b);
            }

            private static void WriteInt64BE(Stream s, long v)
            {
                Span<byte> b = stackalloc byte[8];
                BinaryPrimitives.WriteInt64BigEndian(b, v);
                s.Write(b);
            }
        }
    }
}

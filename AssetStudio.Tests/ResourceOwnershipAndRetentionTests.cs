#nullable enable
using System;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio.Avalonia;
using AssetStudio.Avalonia.Composition;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.Services.Lifecycle;
using AssetStudio.Avalonia.Services.Preview;
using AssetStudio.Avalonia.Services.Preview.Pipeline;
using AssetStudio.Avalonia.ViewModels;
using AssetStudio.Editing;
using AssetStudio.Indexing;
using AssetStudio.Modding;
using AssetStudio.ProjectStorage;
using AssetStudio.Updates;
using Microsoft.Data.Sqlite;
using Microsoft.Win32.SafeHandles;
using Mono.Cecil;
using Mono.Cecil.Cil;
using SkiaSharp;
using Xunit;
using CecilMethodAttributes = Mono.Cecil.MethodAttributes;
using CecilPropertyAttributes = Mono.Cecil.PropertyAttributes;
using CecilTypeAttributes = Mono.Cecil.TypeAttributes;
using NumericsVector4 = System.Numerics.Vector4;

namespace AssetStudio.Tests;

[Collection("ProjectCloseMemoryRelease")]
public sealed class ResourceOwnershipAndRetentionTests
{
    [Fact]
    public void ProjectSessionAndWorkspaceHierarchy_AfterCloseAndDispose_AreGarbageCollected()
    {
        using var temp = new TempTestDir("retention_hierarchy_");
        using var root = CreateIsolatedCompositionRoot(temp.Root);

        var projectDir = Path.Combine(temp.Root, "Project");
        var cacheDir = Path.Combine(temp.Root, "Cache");
        Directory.CreateDirectory(projectDir);
        Directory.CreateDirectory(cacheDir);
        var syntheticFile = Path.Combine(projectDir, "level0");
        File.WriteAllBytes(syntheticFile, new byte[64]);

        var refs = CreateExerciseAndDisposeProjectSession(root, projectDir, cacheDir, syntheticFile);

        AssertCollected(refs.OperationCoordinator, "Disposed OperationCoordinator must be garbage-collected.");
        AssertCollected(refs.TabScope, "Closed WorkspaceTabScope must be garbage-collected.");
        AssertCollected(refs.WorkspaceScope, "Disposed WorkspaceScope must be garbage-collected.");
        AssertCollected(refs.Arena, "Closed AssetIndexArena must be garbage-collected.");
        AssertCollected(refs.AssetsManager, "Disposed AssetsManager must be garbage-collected.");
        AssertCollected(refs.ProjectSessionScope, "Disposed ProjectSessionScope must be garbage-collected.");
    }

    [Fact]
    public void WorkspaceTabScope_ClosingSingleTab_CollectsClosedTabWhileSiblingRemainsActive()
    {
        using var temp = new TempTestDir("retention_single_tab_");
        using var root = CreateIsolatedCompositionRoot(temp.Root);
        using var session = root.CreateProjectSessionScope(new ProjectSessionScopeOptions
        {
            ProjectKey = "single-tab-retention",
            ProjectRootPath = temp.Root,
            IndexCacheDirectory = Path.Combine(temp.Root, "Cache"),
            IsLazyMode = true
        });
        using var workspace = root.CreateWorkspaceScope(projectSession: session);

        var closedTabWeak = CreateTabsAndCloseOne(workspace, out var siblingTab);

        AssertCollected(closedTabWeak, "Closed WorkspaceTabScope must be garbage-collected while sibling remains open.");
        Assert.False(siblingTab.IsDisposed);
        Assert.Equal(TabLifecycleState.Active, siblingTab.LifecycleState);
        Assert.Same(siblingTab, workspace.ActiveTabScope);
        Assert.Single(workspace.OpenTabScopes);
    }

    [Fact]
    public void ParticleSystemPreviewViewModel_LoadDocumentReplacementAndClear_InvalidatesRendererAndCollectsDocuments()
    {
        using var vm = new ParticleSystemPreviewViewModel();

        var firstDocWeak = LoadAndRenderParticleDocument(vm, "FirstEffect", new SKColor(255, 64, 64, 255));
        var secondDocWeak = LoadAndRenderParticleDocument(vm, "SecondEffect", new SKColor(64, 200, 255, 255));

        AssertCollected(firstDocWeak, "Replaced ParticleEffectDocument must be released from renderer cache and collected.");

        vm.Clear();

        Assert.Null(vm.Document);
        Assert.False(vm.IsActive);
        AssertCollected(secondDocWeak, "Cleared ParticleEffectDocument must be released from renderer cache and collected.");
    }

    [Fact]
    public void UiAndParticlePreviewCoordinator_AfterDispose_IsCollectedWhileViewModelsRemainRooted()
    {
        using var uiVm = new UiCanvasPreviewViewModel();
        using var particleVm = new ParticleSystemPreviewViewModel();

        var uiCloseCount = 0;
        var particleCloseCount = 0;
        var coordinatorWeak = AttachAndDisposePreviewCoordinator(
            uiVm,
            particleVm,
            () => uiCloseCount++,
            () => particleCloseCount++);

        uiVm.CloseCommand.Execute(null);
        particleVm.CloseCommand.Execute(null);

        Assert.Equal(0, uiCloseCount);
        Assert.Equal(0, particleCloseCount);
        AssertCollected(coordinatorWeak, "Disposed UiAndParticlePreviewCoordinator must detach ViewModel events and be collected.");

        GC.KeepAlive(uiVm);
        GC.KeepAlive(particleVm);
    }

    [Fact]
    public void ProjectPreviewCache_CancelAndDrainForProject_DisposesPendingBitmapsReleasesCacheAndWritesNoFiles()
    {
        using var temp = new TempTestDir("retention_preview_cache_");
        var projectDir = Path.Combine(temp.Root, "Project");
        var cacheDir = Path.Combine(temp.Root, "IndexCache");
        Directory.CreateDirectory(projectDir);
        Directory.CreateDirectory(cacheDir);
        var previewCacheRoot = ProjectCacheStorage.GetPreviewCacheRoot(projectDir);

        try
        {
            var result = EnqueueCancelAndDrainPendingEncodes(projectDir, cacheDir);

            ProjectPreviewCache.CancelAndDrainAll();

            for (var i = 0; i < result.BitmapHandles.Count; i++)
            {
                AssertCollected(result.BitmapWeakRefs[i], $"Cancelled pending SKBitmap {i} must be garbage-collected.");
                Assert.Equal(IntPtr.Zero, result.BitmapHandles[i]);
            }

            AssertCollected(result.CacheWeakRef, "Closed SQLiteProjectIndexCache must not remain rooted by ProjectPreviewCache.");
            Assert.False(Directory.Exists(previewCacheRoot), "No preview cache files should be created after cancellation and drain.");
        }
        finally
        {
            ProjectPreviewCache.CancelAndDrainAll();
            ProjectCacheStorage.DeletePreviewCacheFolder(projectDir);
        }
    }

    [Fact]
    public void AppUpdateCoordinator_AfterDispose_DetachesAndCollectsEventSubscribersWhileCoordinatorRemainsRooted()
    {
        using var temp = new TempTestDir("retention_update_coord_");
        var env = AppUpdateEnvironmentDetector.Detect(
            SemanticVersion.Parse("1.0.0"),
            temp.Root,
            Path.Combine(temp.Root, "app.exe"),
            appImagePath: null,
            Path.Combine(temp.Root, "Updates"),
            isWindows: OperatingSystem.IsWindows(),
            isLinux: OperatingSystem.IsLinux(),
            isDevelopmentBuildOverride: false,
            isWritableOverride: true);

        var settings = new AppSettings();
        using var coordinator = new AppUpdateCoordinator(
            new NoOpGitHubReleaseClient(),
            env,
            () => settings,
            s => settings = s);

        var (stateSubscriberWeak, promptSubscriberWeak) = SubscribeToUpdateEvents(coordinator);

        coordinator.Dispose();
        coordinator.Dispose();

        AssertCollected(stateSubscriberWeak, "StateChanged subscriber must be released after AppUpdateCoordinator.Dispose().");
        AssertCollected(promptSubscriberWeak, "StartupUpdatePromptRequested subscriber must be released after AppUpdateCoordinator.Dispose().");

        GC.KeepAlive(coordinator);
    }

    [Fact]
    public void ClosedProjectSession_AllowsImmediateWindowsRenameMoveAndDeleteOfProjectAndCacheArtifacts()
    {
        using var temp = new TempTestDir("immediate_unlock_full_");
        var projectDir = Path.Combine(temp.Root, "ProjectOriginal");
        var renamedDir = Path.Combine(temp.Root, "ProjectRenamed");
        var moveParentDir = Path.Combine(temp.Root, "MovedParent");
        var movedDir = Path.Combine(moveParentDir, "ProjectMoved");
        var cacheDir = Path.Combine(temp.Root, "IndexCache");
        var storeDir = Path.Combine(temp.Root, "ProjectStore");
        var recoveryPath = Path.Combine(temp.Root, "Recovery", "session-recovery.json");

        Directory.CreateDirectory(projectDir);
        Directory.CreateDirectory(moveParentDir);
        Directory.CreateDirectory(cacheDir);
        Directory.CreateDirectory(storeDir);

        var sourcePath = Path.Combine(projectDir, "level0");
        File.WriteAllBytes(sourcePath, new byte[256]);
        var scanResult = ProjectScanner.ScanFolder(projectDir);
        var (handles, relations, sampleIds) = BuildSyntheticProjectGraph(sourcePath, groupCount: 8);

        string dbPath;
        string idxPath;
        var previewPayloadPath = Path.Combine(cacheDir, "synthetic.preview.bin");
        File.WriteAllBytes(previewPayloadPath, new byte[32]);

        using (var store = new ProjectManagerStore(storeDir))
        using (var recovery = new SessionRecoveryService(recoveryPath))
        using (var assetsManager = new AssetsManager { LazyLoading = true, ProjectRoot = projectDir })
        using (var fileLease = SharedFileHandle.AcquireLease(sourcePath))
        using (var cache = new SQLiteProjectIndexCache(cacheDir))
        {
            Assert.False(fileLease.Handle.EnsureHandle().IsInvalid);
            assetsManager.ProjectIndex.AddRecord(
                serializedFileName: "level0",
                originalPath: sourcePath,
                pathId: 1L,
                name: "SyntheticAsset",
                type: ClassIDType.Mesh,
                byteSize: 256,
                sourceHash: "0123456789abcdef");

            var managedProject = new ManagedProject
            {
                Name = "SyntheticProject",
                UseAutoName = false,
                ProjectRoot = projectDir,
                LastLoadPath = projectDir
            };
            store.SaveProject(managedProject);
            recovery.BeginSession(
                projectKey: projectDir,
                projectId: managedProject.Id,
                projectName: managedProject.Name,
                projectRootPath: projectDir,
                activity: WorkspaceActivityKind.Inspection,
                leftTab: WorkspaceLeftTab.SceneHierarchy,
                rightTab: WorkspaceRightTab.Preview);
            recovery.MarkCleanShutdown();
            recovery.FlushPendingCheckpoint();

            var signature = cache.GetFolderSignature(scanResult);
            Assert.True(cache.SaveIndexCache(projectDir, signature, scanResult, "2022.3.10f1", handles, preserveSemanticRelations: false));
            Assert.True(cache.SaveSemanticRelations(projectDir, signature, relations, replaceExisting: true));
            cache.SavePreviewCacheEntry(projectDir, signature, sampleIds.TextureId, "png", 1, "64x64", "hash01", previewPayloadPath, 32);
            Assert.NotNull(cache.LoadPreviewCacheEntry(projectDir, signature, sampleIds.TextureId, "png", 1, "64x64"));

            Parallel.For(0, 12, _ =>
            {
                Assert.Equal(new[] { sampleIds.MaterialId }, cache.LoadMeshMaterialAssetIds(projectDir, signature, sampleIds.MeshId));
            });

            dbPath = cache.GetDbPath(projectDir);
            idxPath = cache.GetIdxPath(projectDir);
            Assert.True(File.Exists(dbPath));

            Assert.True(MmapProjectIndexSidecar.TryStageSidecar(
                idxPath,
                signature,
                SQLiteProjectIndexCache.SemanticSchemaVersion,
                handles,
                caseSensitivePaths: false,
                out var stagedTempPath));
            Assert.True(MmapProjectIndexSidecar.TryPublishStagedSidecar(stagedTempPath, idxPath, alreadyValidated: true));
            Assert.True(MmapProjectIndexSidecar.TryOpenSnapshot(
                idxPath,
                signature,
                SQLiteProjectIndexCache.SemanticSchemaVersion,
                out var snapshot));
            Assert.NotNull(snapshot);
            using (snapshot!)
            {
                Assert.Equal(handles.Count, snapshot.ReadWithLease(static s => s.RecordCount));
            }

            Assert.True(cache.WaitForBackgroundWritesIdle(TimeSpan.FromSeconds(5)));
        }

        Directory.Move(projectDir, renamedDir);
        Assert.False(Directory.Exists(projectDir));
        Assert.True(Directory.Exists(renamedDir));

        Directory.Move(renamedDir, movedDir);
        Assert.False(Directory.Exists(renamedDir));
        Assert.True(Directory.Exists(movedDir));

        Directory.Delete(movedDir, recursive: true);
        Assert.False(Directory.Exists(movedDir));

        DeleteFileIfExists(dbPath);
        DeleteFileIfExists(dbPath + "-wal");
        DeleteFileIfExists(dbPath + "-shm");
        DeleteFileIfExists(idxPath);
        DeleteFileIfExists(previewPayloadPath);
        Assert.False(File.Exists(dbPath));
        Assert.False(File.Exists(idxPath));

        Directory.Delete(cacheDir, recursive: true);
        Directory.Delete(storeDir, recursive: true);
        Directory.Delete(Path.GetDirectoryName(recoveryPath)!, recursive: true);
        Assert.False(Directory.Exists(cacheDir));
        Assert.False(Directory.Exists(storeDir));
    }

    [Fact]
    public void MultiProjectConcurrentIsolation_ClosingProjectA_UnlocksAWhileProjectBAndSharedShaderCacheStayIntact()
    {
        using var temp = new TempTestDir("multi_project_isolation_");
        using var root = CreateIsolatedCompositionRoot(temp.Root);

        var projectADir = Path.Combine(temp.Root, "ProjectA");
        var renamedADir = Path.Combine(temp.Root, "ProjectARenamed");
        var movedADir = Path.Combine(temp.Root, "ProjectAMoved");
        var cacheADir = Path.Combine(temp.Root, "CacheA");

        var projectBDir = Path.Combine(temp.Root, "ProjectB");
        var cacheBDir = Path.Combine(temp.Root, "CacheB");

        Directory.CreateDirectory(projectADir);
        Directory.CreateDirectory(cacheADir);
        Directory.CreateDirectory(projectBDir);
        Directory.CreateDirectory(cacheBDir);

        var sourceA = Path.Combine(projectADir, "level0");
        var sourceB = Path.Combine(projectBDir, "level0");
        File.WriteAllBytes(sourceA, new byte[128]);
        File.WriteAllBytes(sourceB, new byte[128]);

        var scanA = ProjectScanner.ScanFolder(projectADir);
        var scanB = ProjectScanner.ScanFolder(projectBDir);
        var (handlesA, relationsA, idsA) = BuildSyntheticProjectGraph(sourceA, groupCount: 4);
        var (handlesB, relationsB, idsB) = BuildSyntheticProjectGraph(sourceB, groupCount: 4);

        ShaderPreviewSceneCache.Shared.Clear();

        var sessionA = root.CreateProjectSessionScope(new ProjectSessionScopeOptions
        {
            ProjectKey = "iso-project-a",
            ProjectRootPath = projectADir,
            IndexCacheDirectory = cacheADir,
            IsLazyMode = true
        });
        var sessionB = root.CreateProjectSessionScope(new ProjectSessionScopeOptions
        {
            ProjectKey = "iso-project-b",
            ProjectRootPath = projectBDir,
            IndexCacheDirectory = cacheBDir,
            IsLazyMode = true
        });

        try
        {
            var leaseA = SharedFileHandle.AcquireLease(sourceA);
            Assert.False(leaseA.Handle.EnsureHandle().IsInvalid);
            sessionA.TrackResource(leaseA);

            var sigA = sessionA.SqliteIndexCache.GetFolderSignature(scanA);
            Assert.True(sessionA.SqliteIndexCache.SaveIndexCache(projectADir, sigA, scanA, "2022.3.10f1", handlesA, preserveSemanticRelations: false));
            Assert.True(sessionA.SqliteIndexCache.SaveSemanticRelations(projectADir, sigA, relationsA, replaceExisting: true));
            Assert.Equal(new[] { idsA.MaterialId }, sessionA.SqliteIndexCache.LoadMeshMaterialAssetIds(projectADir, sigA, idsA.MeshId));
            var dbPathA = sessionA.SqliteIndexCache.GetDbPath(projectADir);
            var idxPathA = sessionA.SqliteIndexCache.GetIdxPath(projectADir);

            var sigB = sessionB.SqliteIndexCache.GetFolderSignature(scanB);
            Assert.True(sessionB.SqliteIndexCache.SaveIndexCache(projectBDir, sigB, scanB, "2022.3.10f1", handlesB, preserveSemanticRelations: false));
            Assert.True(sessionB.SqliteIndexCache.SaveSemanticRelations(projectBDir, sigB, relationsB, replaceExisting: true));
            Assert.Equal(new[] { idsB.MaterialId }, sessionB.SqliteIndexCache.LoadMeshMaterialAssetIds(projectBDir, sigB, idsB.MeshId));
            var dbPathB = sessionB.SqliteIndexCache.GetDbPath(projectBDir);
            var poolHitsBeforeClose = sessionB.SqliteIndexCache.ReadPoolHits;

            var texKey = new ShaderPreviewSceneCache.TextureCacheKey("shared_iso_tex.assets#01", 42L, LinearColorSpace: false);
            ShaderPreviewSceneCache.Shared.GetOrAddTexture(
                texKey,
                static () => new ShaderPreviewTexture(
                    Width: 8,
                    Height: 8,
                    MipCount: 1,
                    Format: PreviewTextureFormat.Rgba8Unorm,
                    BytesPerBlock: 4,
                    BlockCompressed: false,
                    Pixels: new byte[8 * 8 * 4],
                    Filter: 1,
                    Wrap: 0,
                    Anisotropy: 1,
                    MipBias: 0f));
            var shaderTexCountBeforeClose = ShaderPreviewSceneCache.Shared.TextureCount;
            Assert.True(shaderTexCountBeforeClose >= 1);

            sessionA.Dispose();

            Directory.Move(projectADir, renamedADir);
            Directory.Move(renamedADir, movedADir);
            Directory.Delete(movedADir, recursive: true);
            Assert.False(Directory.Exists(movedADir));

            DeleteFileIfExists(dbPathA);
            DeleteFileIfExists(dbPathA + "-wal");
            DeleteFileIfExists(dbPathA + "-shm");
            DeleteFileIfExists(idxPathA);
            Directory.Delete(cacheADir, recursive: true);
            Assert.False(File.Exists(dbPathA));
            Assert.False(Directory.Exists(cacheADir));

            Assert.False(sessionB.IsDisposed);
            Assert.True(File.Exists(dbPathB));
            Assert.Equal(new[] { idsB.MaterialId }, sessionB.SqliteIndexCache.LoadMeshMaterialAssetIds(projectBDir, sigB, idsB.MeshId));
            Assert.True(sessionB.SqliteIndexCache.ReadPoolHits > poolHitsBeforeClose);
            Assert.Equal(shaderTexCountBeforeClose, ShaderPreviewSceneCache.Shared.TextureCount);
        }
        finally
        {
            sessionB.Dispose();
            ShaderPreviewSceneCache.Shared.Clear();
            SqliteConnection.ClearAllPools();
        }
    }

    [Fact]
    public void SharedFileHandle_Lease_EnforcesSingleUseIdempotentDisposeAndImmediateFileUnlock()
    {
        using var temp = new TempTestDir("shared_file_handle_");
        var filePath = Path.Combine(temp.Root, "sample.bundle");
        var renamedPath = Path.Combine(temp.Root, "sample_renamed.bundle");
        File.WriteAllBytes(filePath, new byte[128]);

        var lease1 = SharedFileHandle.AcquireLease(filePath);
        var shared = lease1.Handle;
        var lease2 = shared.CreateLease();

        Assert.Equal(2, shared.ReferenceCount);
        Assert.False(shared.EnsureHandle().IsInvalid);
        Assert.True(shared.IsHandleCreated);

        lease1.Dispose();
        lease1.Dispose();

        Assert.Equal(1, shared.ReferenceCount);
        Assert.False(shared.IsDisposed);
        Assert.Throws<ObjectDisposedException>(() => _ = lease1.Handle);

        lease2.Dispose();
        lease2.Dispose();

        Assert.Equal(0, shared.ReferenceCount);
        Assert.True(shared.IsDisposed);
        Assert.Throws<ObjectDisposedException>(() => _ = lease2.Handle);

        File.Move(filePath, renamedPath);
        File.Delete(renamedPath);
        Assert.False(File.Exists(renamedPath));
    }

    [Fact]
    public void ProcessMemoryHandle_DoubleDisposeAndUseAfterDispose_ThrowsObjectDisposedException()
    {
        using var temp = new TempTestDir("proc_mem_handle_");
        var memPath = Path.Combine(temp.Root, "synthetic.mem");
        var renamedPath = Path.Combine(temp.Root, "synthetic_renamed.mem");
        File.WriteAllBytes(memPath, new byte[32]);

        var fs = new FileStream(memPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        var streamHandle = ProcessMemoryHandle.FromStream(Environment.ProcessId, fs);
        Assert.Same(fs, streamHandle.MemoryStream);

        streamHandle.Dispose();
        streamHandle.Dispose();

        Assert.Throws<ObjectDisposedException>(() => _ = streamHandle.MemoryStream);
        Assert.Throws<ObjectDisposedException>(() => _ = streamHandle.NativeHandle);
        Assert.Throws<ObjectDisposedException>(() => _ = streamHandle.SafeNativeHandle);

        File.Move(memPath, renamedPath);
        File.Delete(renamedPath);
        Assert.False(File.Exists(renamedPath));

        var rawSafe = new SafeProcessHandle(new IntPtr(0x1234), ownsHandle: false);
        var nativeHandle = ProcessMemoryHandle.FromSafeHandle(Environment.ProcessId, rawSafe);
        Assert.Equal(new IntPtr(0x1234), nativeHandle.NativeHandle);

        nativeHandle.Dispose();
        nativeHandle.Dispose();

        Assert.True(rawSafe.IsClosed);
        Assert.Throws<ObjectDisposedException>(() => _ = nativeHandle.NativeHandle);
        Assert.Throws<ObjectDisposedException>(() => _ = nativeHandle.SafeNativeHandle);
    }

    [Fact]
    public void BundleFile_Dispose_IsIdempotentAndUnlocksBackingFileImmediately()
    {
        using var temp = new TempTestDir("bundle_dispose_");
        var filePath = Path.Combine(temp.Root, "chunk.bundle");
        var renamedPath = Path.Combine(temp.Root, "chunk_renamed.bundle");
        var payload = new byte[64];
        payload[0] = 0x5A;
        File.WriteAllBytes(filePath, BuildMinimalUnityFsV6Bundle("chunk.bin", payload));

        BundleFile bundle;
        using (var reader = new FileReader(filePath))
        {
            Assert.Equal(FileType.BundleFile, reader.FileType);
            bundle = new BundleFile(
                reader,
                decompressionCache: null,
                allowParallelDecompression: false,
                lazyBlockDecompression: true);
        }

        using (bundle)
        {
            Assert.True(bundle.UsedLazyBlockDecompression);
            var fileEntry = Assert.Single(bundle.fileList);
            var fileStream = fileEntry.stream;
            var blocksStream = bundle.BlocksStream;
            Assert.NotNull(fileStream);
            Assert.NotNull(blocksStream);
            Assert.Equal(0x5A, fileStream.ReadByte());

            bundle.Dispose();
            bundle.Dispose();

            Assert.Empty(bundle.fileList);
            Assert.Null(bundle.BlocksStream);
            Assert.Throws<ObjectDisposedException>(() => fileStream.ReadByte());
            Assert.Throws<ObjectDisposedException>(() => blocksStream!.ReadByte());
        }

        File.Move(filePath, renamedPath);
        File.Delete(renamedPath);
        Assert.False(File.Exists(renamedPath));
    }

    [Fact]
    public void MmapProjectIndexSnapshot_DoubleDisposeUseAfterDisposeAndImmediateDelete()
    {
        using var temp = new TempTestDir("mmap_snapshot_hygiene_");
        var idxPath = Path.Combine(temp.Root, "index.idx");
        var renamedIdxPath = Path.Combine(temp.Root, "index_renamed.idx");
        var sourcePath = Path.Combine(temp.Root, "level0");
        File.WriteAllBytes(sourcePath, new byte[32]);

        var (handles, _, _) = BuildSyntheticProjectGraph(sourcePath, groupCount: 2);
        const string signature = "sig_mmap_hygiene";

        Assert.True(MmapProjectIndexSidecar.TryStageSidecar(
            idxPath,
            signature,
            SQLiteProjectIndexCache.SemanticSchemaVersion,
            handles,
            caseSensitivePaths: false,
            out var stagedPath));
        Assert.True(MmapProjectIndexSidecar.TryPublishStagedSidecar(stagedPath, idxPath, alreadyValidated: true));
        Assert.True(MmapProjectIndexSidecar.TryOpenSnapshot(
            idxPath,
            signature,
            SQLiteProjectIndexCache.SemanticSchemaVersion,
            out var snapshot));
        Assert.NotNull(snapshot);

        Assert.Equal(handles.Count, snapshot!.ReadWithLease(static s => s.RecordCount));

        snapshot.Dispose();
        snapshot.Dispose();

        Assert.Throws<ObjectDisposedException>(() => snapshot.ReadWithLease(static s => s.RecordCount));

        File.Move(idxPath, renamedIdxPath);
        File.Delete(renamedIdxPath);
        Assert.False(File.Exists(renamedIdxPath));
    }

    [Fact]
    public void SharedPreviewDeviceLease_PostDisposeForwarding_ThrowsWithoutMutatingUnderlyingDevice()
    {
        var underlying = new RecordingShaderPreviewDevice();
        using var pool = new SharedPreviewDevicePool(() => underlying);

        var lease = pool.AcquireLease();
        var proxy = lease.Device;

        proxy.Flush();
        Assert.Equal(1, underlying.FlushCount);

        lease.Dispose();
        lease.Dispose();

        Assert.True(lease.IsDisposed);
        Assert.Equal(0, pool.ActiveLeaseCount);
        Assert.Equal(1, pool.PooledDeviceCount);
        Assert.Equal(0, underlying.DisposeCount);
        Assert.Equal(1, underlying.EnterContextScopeCount);
        Assert.Equal(1, underlying.ClearBindingsCount);

        var flushBefore = underlying.FlushCount;
        var clearBindingsBefore = underlying.ClearBindingsCount;
        var enterContextBefore = underlying.EnterContextScopeCount;
        var createBufferBefore = underlying.CreateBufferCount;
        var readPixelsBefore = underlying.ReadPixelsCount;
        var destroyBufferBefore = underlying.DestroyBufferCount;

        Assert.Throws<ObjectDisposedException>(() => proxy.Flush());
        Assert.Throws<ObjectDisposedException>(() => proxy.ClearBindings());
        Assert.Throws<ObjectDisposedException>(() => proxy.EnterContextScope());
        Assert.Throws<ObjectDisposedException>(() => proxy.CreateBuffer(ReadOnlySpan<byte>.Empty, PreviewBufferKind.Vertex));
        Assert.Throws<ObjectDisposedException>(() => proxy.ReadPixels(new GpuTextureHandle(1), 1, 1, PreviewTextureFormat.Rgba8Unorm));

        proxy.DestroyBuffer(new GpuBufferHandle(1));

        Assert.Equal(flushBefore, underlying.FlushCount);
        Assert.Equal(clearBindingsBefore, underlying.ClearBindingsCount);
        Assert.Equal(enterContextBefore, underlying.EnterContextScopeCount);
        Assert.Equal(createBufferBefore, underlying.CreateBufferCount);
        Assert.Equal(readPixelsBefore, underlying.ReadPixelsCount);
        Assert.Equal(destroyBufferBefore, underlying.DestroyBufferCount);

        pool.Dispose();
        Assert.Equal(1, underlying.DisposeCount);
    }

    [Fact]
    public void ImportHelper_CleanupSessionTempArtifacts_RemovesTrackedArtifactsWithoutThrowing()
    {
        using var temp = new TempTestDir("import_helper_cleanup_");
        var stagingFile = Path.Combine(temp.Root, "staged.tmp");
        var fallbackDir = Path.Combine(temp.Root, "FallbackDir");
        Directory.CreateDirectory(fallbackDir);
        var fallbackFile = Path.Combine(fallbackDir, "merged.assets");
        var virtualDest = Path.Combine(temp.Root, "ReadOnlySrc", "merged.assets");

        File.WriteAllBytes(stagingFile, new byte[16]);
        File.WriteAllBytes(fallbackFile, new byte[24]);

        var helperType = typeof(ImportHelper);
        const BindingFlags staticPrivate = BindingFlags.NonPublic | BindingFlags.Static;
        var stagingDict = (ConcurrentDictionary<string, byte>)helperType.GetField("SessionStagingTempFiles", staticPrivate)!.GetValue(null)!;
        var fallbackFilesDict = (ConcurrentDictionary<string, byte>)helperType.GetField("SessionFallbackFiles", staticPrivate)!.GetValue(null)!;
        var fallbackDirsDict = (ConcurrentDictionary<string, byte>)helperType.GetField("SessionFallbackDirs", staticPrivate)!.GetValue(null)!;
        var mergedMap = (ConcurrentDictionary<string, string>)helperType.GetField("MergedSplitFallbackPaths", staticPrivate)!.GetValue(null)!;

        stagingDict[stagingFile] = 0;
        fallbackFilesDict[fallbackFile] = 0;
        fallbackDirsDict[fallbackDir] = 0;
        mergedMap[virtualDest] = fallbackFile;

        ImportHelper.CleanupSessionTempArtifacts();
        ImportHelper.CleanupSessionTempArtifacts();

        Assert.False(File.Exists(stagingFile));
        Assert.False(File.Exists(fallbackFile));
        Assert.False(Directory.Exists(fallbackDir));
        Assert.False(stagingDict.ContainsKey(stagingFile));
        Assert.False(fallbackFilesDict.ContainsKey(fallbackFile));
        Assert.False(fallbackDirsDict.ContainsKey(fallbackDir));
        Assert.False(mergedMap.ContainsKey(virtualDest));
    }

    private sealed record HierarchyWeakRefs(
        WeakReference<ProjectSessionScope> ProjectSessionScope,
        WeakReference<WorkspaceScope> WorkspaceScope,
        WeakReference<WorkspaceTabScope> TabScope,
        WeakReference<AssetsManager> AssetsManager,
        WeakReference<AssetIndexArena> Arena,
        WeakReference<OperationCoordinator> OperationCoordinator);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static HierarchyWeakRefs CreateExerciseAndDisposeProjectSession(
        ApplicationCompositionRoot root,
        string projectDir,
        string cacheDir,
        string syntheticFile)
    {
        var session = root.CreateProjectSessionScope(new ProjectSessionScopeOptions
        {
            ProjectKey = "retention-hierarchy",
            ProjectRootPath = projectDir,
            IndexCacheDirectory = cacheDir,
            IsLazyMode = true
        });
        var assetsManager = session.AssetsManager;
        var arena = assetsManager.ProjectIndex.Arena;
        arena.AddRecord(
            serializedFileName: "level0",
            originalPath: syntheticFile,
            pathId: 1L,
            name: "SyntheticMesh",
            type: ClassIDType.Mesh,
            sourceHash: "0123456789abcdef");

        var workspace = root.CreateWorkspaceScope(projectSession: session);
        var tab = workspace.CreateTabScope("tab-1");
        var opCoordinator = new OperationCoordinator(taskCenter: root.Scope.TaskCenter)
        {
            ProjectSessionScope = session
        };
        using var opScope = opCoordinator.BeginOperationScope(TaskCenterCategory.Indexing, "Synthetic index");
        Assert.NotNull(opScope);
        opScope!.Complete();

        var refs = new HierarchyWeakRefs(
            new WeakReference<ProjectSessionScope>(session),
            new WeakReference<WorkspaceScope>(workspace),
            new WeakReference<WorkspaceTabScope>(tab),
            new WeakReference<AssetsManager>(assetsManager),
            new WeakReference<AssetIndexArena>(arena),
            new WeakReference<OperationCoordinator>(opCoordinator));

        opCoordinator.Dispose();
        Assert.True(workspace.CloseTabScope("tab-1"));
        workspace.Dispose();
        session.Dispose();
        return refs;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference<WorkspaceTabScope> CreateTabsAndCloseOne(
        WorkspaceScope workspace,
        out WorkspaceTabScope siblingTab)
    {
        var tabToClose = workspace.CreateTabScope("tab-close", activate: true);
        siblingTab = workspace.CreateTabScope("tab-keep", activate: true);
        Assert.Same(siblingTab, workspace.ActiveTabScope);
        Assert.Equal(2, workspace.OpenTabScopes.Count);

        var weakClosed = new WeakReference<WorkspaceTabScope>(tabToClose);
        Assert.True(workspace.CloseTabScope("tab-close"));
        return weakClosed;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference<ParticleEffectDocument> LoadAndRenderParticleDocument(
        ParticleSystemPreviewViewModel vm,
        string title,
        SKColor color)
    {
        var bitmap = new SKBitmap(new SKImageInfo(8, 8, SKColorType.Bgra8888, SKAlphaType.Premul));
        bitmap.Erase(color);

        var doc = new ParticleEffectDocument
        {
            Title = title,
            SourceFileName = title + ".assets",
            SuggestedDuration = 2f,
            Textures = new Dictionary<string, SKBitmap>(StringComparer.Ordinal)
            {
                ["main"] = bitmap
            }
        };

        vm.LoadDocument(doc);
        using var rendered = vm.RenderCurrentFrame(32, 32);
        Assert.NotNull(rendered);
        return new WeakReference<ParticleEffectDocument>(doc);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference<UiAndParticlePreviewCoordinator> AttachAndDisposePreviewCoordinator(
        UiCanvasPreviewViewModel uiVm,
        ParticleSystemPreviewViewModel particleVm,
        Action onUiClosed,
        Action onParticleClosed)
    {
        var host = new UiAndParticlePreviewHost
        {
            GetAssetsManager = static () => null!,
            GetAssemblyLoader = static () => null!,
            GetLogger = static () => null!,
            GetUnityProjectExporterService = static () => null!,
            GetUiCanvasPreview = () => uiVm,
            GetParticleSystemPreview = () => particleVm,
            GetPreviewSession = static () => null!,
            GetSceneHierarchy = static () => null!,
            GetExportState = static () => null!,
            GetDialogService = static () => HeadlessDialogService.Instance,
            IsClosingOrClosed = static () => false,
            PostToUi = static action => action(),
            StatusStripUpdate = static _ => { },
            PrioritizeUserInteraction = static _ => { },
            ConfirmLeaveScene3DSessionAsync = static () => Task.FromResult(true),
            EnsureAssemblyLoaderReadyAsync = static _ => Task.CompletedTask,
            BeginAsyncPreviewRequest = static () => (CancellationToken.None, 0L, 0L),
            IsPreviewRequestCurrent = static (_, _, _) => true,
            ClearScene3DAndLive2DPreviewState = static () => { },
            HideStandardPreviewSurfacesForInteractivePanel = static () => { },
            StartParticleAnimationLoop = static () => { },
            PreviewDefaultDumpAsync = static (_, _, _) => { },
            ResolveSceneDependencyDiskPath = static _ => null,
            RemovePendingFileFromProgressiveQueue = static _ => { },
            ResolveScene3DAssetItem = static (_, _, _, _) => null,
            ResolveAssetForPreview = static _ => null,
            PickExportFolderDialogAsync = static _ => Task.FromResult<string?>(null),
            SaveExportFolder = static _ => { },
            BeginSceneExportMemoryScope = static () => null!,
            ReportSceneExportProgress = static (_, _) => { },
            ResolveTextureForModelConverter = static (_, _, _) => null,
            CreateSceneExportResolvers = static () => (static _ => null, static (_, _, _) => null),
            CompleteUnityProjectExportUiAsync = static (_, _, _) => Task.CompletedTask
        };

        var coordinator = new UiAndParticlePreviewCoordinator(host);
        coordinator.AttachViewModelHooks(
            renderUiFrame: static () => { },
            onUiClosed: onUiClosed,
            renderParticleFrame: static () => { },
            stopParticleLoop: static () => { },
            onParticleClosed: onParticleClosed);

        var weakRef = new WeakReference<UiAndParticlePreviewCoordinator>(coordinator);
        coordinator.Dispose();
        coordinator.Dispose();
        return weakRef;
    }

    private sealed record PendingPreviewDrainResult(
        WeakReference<SQLiteProjectIndexCache> CacheWeakRef,
        List<WeakReference<SKBitmap>> BitmapWeakRefs,
        List<IntPtr> BitmapHandles);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static PendingPreviewDrainResult EnqueueCancelAndDrainPendingEncodes(string projectDir, string cacheDir)
    {
        var cacheType = typeof(ProjectPreviewCache);
        const BindingFlags staticPrivate = BindingFlags.NonPublic | BindingFlags.Static;
        var encodeQueueLock = cacheType.GetField("EncodeQueueLock", staticPrivate)!.GetValue(null)!;
        var enqueueMethod = cacheType.GetMethod("EnqueueTextureEncode", staticPrivate)!;
        var encodeByKey = (System.Collections.IDictionary)cacheType.GetField("EncodeByKey", staticPrivate)!.GetValue(null)!;

        var sqliteCache = new SQLiteProjectIndexCache(cacheDir);
        var bitmaps = new List<SKBitmap>(4);
        var weakBitmaps = new List<WeakReference<SKBitmap>>(4);
        List<IntPtr> handles;
        WeakReference<SQLiteProjectIndexCache> cacheWeak;

        try
        {
            Monitor.Enter(encodeQueueLock);
            try
            {
                for (var i = 0; i < 4; i++)
                {
                    var bitmap = new SKBitmap(new SKImageInfo(32, 32, SKColorType.Bgra8888, SKAlphaType.Premul));
                    bitmap.Erase(new SKColor((byte)(i * 40), 128, 220, 255));
                    bitmaps.Add(bitmap);
                    weakBitmaps.Add(new WeakReference<SKBitmap>(bitmap));

                    enqueueMethod.Invoke(
                        null,
                        new object[]
                        {
                            sqliteCache,
                            projectDir,
                            "sig_preview_drain",
                            $"asset_{i}",
                            "texture-thumbnail-png",
                            1,
                            $"max=64|i={i}",
                            bitmap
                        });
                }

                Assert.True(encodeByKey.Count >= 4);
                ProjectPreviewCache.CancelAndDrainForProject(projectDir);
            }
            finally
            {
                Monitor.Exit(encodeQueueLock);
            }

            handles = bitmaps.Select(static b => b.Handle).ToList();
            cacheWeak = new WeakReference<SQLiteProjectIndexCache>(sqliteCache);
        }
        finally
        {
            sqliteCache.Dispose();
        }

        return new PendingPreviewDrainResult(cacheWeak, weakBitmaps, handles);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static (WeakReference<UpdateEventSubscriber> StateSubscriber, WeakReference<UpdateEventSubscriber> PromptSubscriber)
        SubscribeToUpdateEvents(AppUpdateCoordinator coordinator)
    {
        var stateSubscriber = new UpdateEventSubscriber();
        var promptSubscriber = new UpdateEventSubscriber();
        coordinator.StateChanged += stateSubscriber.OnEvent;
        coordinator.StartupUpdatePromptRequested += promptSubscriber.OnEvent;
        return (
            new WeakReference<UpdateEventSubscriber>(stateSubscriber),
            new WeakReference<UpdateEventSubscriber>(promptSubscriber));
    }

    private sealed record SampleGraphIds(string MeshId, string MaterialId, string TextureId);

    private static (List<AssetHandle> Handles, SemanticAssetRelations Relations, SampleGraphIds SampleIds)
        BuildSyntheticProjectGraph(string sourcePath, int groupCount)
    {
        var handles = new List<AssetHandle>(groupCount * 3);
        var relations = new SemanticAssetRelations();
        relations.SourceFiles.Add(new SemanticSourceFileEntry("level0", sourcePath, "2022.3.10f1", groupCount * 3));

        SampleGraphIds? sampleIds = null;
        for (var i = 0; i < groupCount; i++)
        {
            var basePathId = (i + 1) * 100L;
            var meshId = AssetHandle.BuildUniqueID("level0", sourcePath, basePathId + 1);
            var materialId = AssetHandle.BuildUniqueID("level0", sourcePath, basePathId + 2);
            var textureId = AssetHandle.BuildUniqueID("level0", sourcePath, basePathId + 3);
            var rendererId = AssetHandle.BuildUniqueID("level0", sourcePath, basePathId + 4);

            handles.Add(CreateHandle(meshId, $"Mesh_{i:D3}", ClassIDType.Mesh, sourcePath, basePathId + 1));
            handles.Add(CreateHandle(materialId, $"Mat_{i:D3}", ClassIDType.Material, sourcePath, basePathId + 2));
            handles.Add(CreateHandle(textureId, $"Tex_{i:D3}", ClassIDType.Texture2D, sourcePath, basePathId + 3));

            relations.MeshMaterials.Add(new SemanticMeshMaterialRelation(
                meshId, materialId, rendererId, "SkinnedMeshRenderer", subMeshIndex: 0, materialSlotIndex: 0, materialScore: 100));

            if (i == 0)
            {
                sampleIds = new SampleGraphIds(meshId, materialId, textureId);
            }
        }

        return (handles, relations, sampleIds!);
    }

    private static AssetHandle CreateHandle(string uniqueId, string name, ClassIDType type, string sourcePath, long pathId)
    {
        return new AssetHandle
        {
            UniqueID = uniqueId,
            Name = name,
            Type = type,
            Container = $"assets/{name.ToLowerInvariant()}",
            OriginalPath = sourcePath,
            SerializedFileName = "level0",
            PathID = pathId,
            ByteStart = pathId * 64,
            ByteSize = 1024
        };
    }

    private static ApplicationCompositionRoot CreateIsolatedCompositionRoot(string tempRoot)
    {
        var storeDir = Path.Combine(tempRoot, "CompositionStore");
        Directory.CreateDirectory(storeDir);

        return new ApplicationCompositionRoot(new ApplicationCompositionOptions
        {
            Clock = SystemClock.Instance,
            FileSystem = SystemFileSystemService.Instance,
            ProcessLauncher = SystemProcessLauncher.Instance,
            UiDispatcher = ImmediateUiDispatcher.Instance,
            Localization = new LocalizationService("en-US"),
            KeyboardShortcuts = new KeyboardShortcutRegistry(),
            ProjectManagerStore = new ProjectManagerStore(storeDir),
            ProductivityStore = new WorkspaceProductivityStore(Path.Combine(tempRoot, "productivity.json")),
            SessionRecovery = new SessionRecoveryService(Path.Combine(tempRoot, "recovery.json")),
            ModHistory = new ModHistoryStore(Path.Combine(tempRoot, "mod-history.json")),
            UnexpectedErrors = new UnexpectedErrorPresenter(
                uiDispatcher: ImmediateUiDispatcher.Instance,
                clock: SystemClock.Instance,
                openWindow: static _ => false,
                activateWindow: static () => { },
                writeCrashLog: static (_, _) => { }),
            Notifications = new NoOpNotificationService(),
            DialogServiceFactory = static _ => HeadlessDialogService.Instance
        });
    }

    private static byte[] BuildMinimalUnityFsV6Bundle(string nodePath, byte[] payload)
    {
        var pathBytes = Encoding.UTF8.GetBytes(nodePath);
        using var blocksInfoMs = new MemoryStream();
        blocksInfoMs.Write(new byte[16]);
        WriteInt32BigEndian(blocksInfoMs, 1);
        WriteUInt32BigEndian(blocksInfoMs, (uint)payload.Length);
        WriteUInt32BigEndian(blocksInfoMs, (uint)payload.Length);
        WriteUInt16BigEndian(blocksInfoMs, (ushort)CompressionType.None);
        WriteInt32BigEndian(blocksInfoMs, 1);
        WriteInt64BigEndian(blocksInfoMs, 0L);
        WriteInt64BigEndian(blocksInfoMs, payload.Length);
        WriteUInt32BigEndian(blocksInfoMs, 4u);
        blocksInfoMs.Write(pathBytes);
        blocksInfoMs.WriteByte(0);
        var blocksInfo = blocksInfoMs.ToArray();

        static byte[] BuildHeader(long totalSize, uint blocksInfoSize, byte[] blocksInfoBytes, byte[] payloadBytes)
        {
            using var ms = new MemoryStream();
            ms.Write("UnityFS\0"u8);
            WriteUInt32BigEndian(ms, 6u);
            ms.Write("5.x.x\0"u8);
            ms.Write("2021.3.16f1\0"u8);
            WriteInt64BigEndian(ms, totalSize);
            WriteUInt32BigEndian(ms, blocksInfoSize);
            WriteUInt32BigEndian(ms, blocksInfoSize);
            WriteUInt32BigEndian(ms, (uint)ArchiveFlags.BlocksAndDirectoryInfoCombined);
            ms.Write(blocksInfoBytes);
            ms.Write(payloadBytes);
            return ms.ToArray();
        }

        var probe = BuildHeader(0L, (uint)blocksInfo.Length, blocksInfo, payload);
        return BuildHeader(probe.Length, (uint)blocksInfo.Length, blocksInfo, payload);
    }

    private static void WriteUInt16BigEndian(Stream stream, ushort value)
    {
        Span<byte> buffer = stackalloc byte[2];
        BinaryPrimitives.WriteUInt16BigEndian(buffer, value);
        stream.Write(buffer);
    }

    private static void WriteInt32BigEndian(Stream stream, int value)
    {
        Span<byte> buffer = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(buffer, value);
        stream.Write(buffer);
    }

    private static void WriteUInt32BigEndian(Stream stream, uint value)
    {
        Span<byte> buffer = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(buffer, value);
        stream.Write(buffer);
    }

    private static void WriteInt64BigEndian(Stream stream, long value)
    {
        Span<byte> buffer = stackalloc byte[8];
        BinaryPrimitives.WriteInt64BigEndian(buffer, value);
        stream.Write(buffer);
    }

    private static void DeleteFileIfExists(string path)
    {
        if (File.Exists(path))
        {
            File.Delete(path);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool IsTargetAlive<T>(WeakReference<T> weakRef) where T : class => weakRef.TryGetTarget(out _);

    internal static void AssertCollected<T>(WeakReference<T> weakRef, string message, int maxPasses = 8) where T : class
    {
        for (var i = 0; i < maxPasses; i++)
        {
            ForceCompactingGc();
            if (!IsTargetAlive(weakRef))
            {
                return;
            }
        }

        Assert.False(IsTargetAlive(weakRef), message);
    }

    private static void ForceCompactingGc()
    {
        GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
        GC.WaitForPendingFinalizers();
        GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
    }

    private sealed class UpdateEventSubscriber
    {
        public void OnEvent(AppUpdateSnapshot snapshot)
        {
            _ = snapshot;
        }
    }

    private sealed class NoOpGitHubReleaseClient : IGitHubReleaseClient
    {
        public Task<GitHubReleaseInfo?> GetLatestReleaseAsync(bool includePrereleases, CancellationToken cancellationToken = default)
            => Task.FromResult<GitHubReleaseInfo?>(null);

        public Task<GitHubReleaseInfo?> GetReleaseByTagAsync(string tagOrVersion, CancellationToken cancellationToken = default)
            => Task.FromResult<GitHubReleaseInfo?>(null);

        public Task<string> DownloadTextAsync(string url, CancellationToken cancellationToken = default)
            => Task.FromResult(string.Empty);

        public Task DownloadFileAsync(
            string url,
            string destinationFilePath,
            IProgress<AppUpdateDownloadProgress>? progress = null,
            CancellationToken cancellationToken = default)
            => Task.CompletedTask;
    }

    private sealed class NoOpNotificationService : INotificationService
    {
        public void Show(string title, string message, NotificationSeverity severity = NotificationSeverity.Info)
        {
        }

        public Task ShowAsync(string title, string message, NotificationSeverity severity = NotificationSeverity.Info, CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public void PublishStatus(string statusText)
        {
        }
    }

    private sealed class RecordingShaderPreviewDevice : IShaderPreviewDevice
    {
        public string BackendName => "Recording test device";
        public ShaderPreviewBackendKind BackendKind => ShaderPreviewBackendKind.Direct3D11;
        public PreviewDeviceCapabilities Capabilities { get; } = new(true, true, true, true, true, true, true, 4, true);

        public int FlushCount { get; private set; }
        public int ClearBindingsCount { get; private set; }
        public int EnterContextScopeCount { get; private set; }
        public int CreateBufferCount { get; private set; }
        public int DestroyBufferCount { get; private set; }
        public int ReadPixelsCount { get; private set; }
        public int DisposeCount { get; private set; }

        public void Flush() => FlushCount++;
        public void ClearBindings() => ClearBindingsCount++;

        public IDisposable EnterContextScope()
        {
            EnterContextScopeCount++;
            return NoOpDisposable.Instance;
        }

        public GpuBufferHandle CreateBuffer(ReadOnlySpan<byte> initialData, PreviewBufferKind kind, bool mutable = false, int structureStride = 0)
        {
            CreateBufferCount++;
            return new GpuBufferHandle(1);
        }

        public void DestroyBuffer(GpuBufferHandle buffer) => DestroyBufferCount++;

        public byte[] ReadPixels(GpuTextureHandle source, int width, int height, PreviewTextureFormat format)
        {
            ReadPixelsCount++;
            return Array.Empty<byte>();
        }

        public void UpdateBuffer(GpuBufferHandle buffer, ReadOnlySpan<byte> data) => throw new NotSupportedException();
        public GpuComputeBufferHandle CreateComputeBuffer(int elementCount, int elementStride) => throw new NotSupportedException();
        public GpuAppendBufferHandle CreateAppendBuffer(int capacity, int elementStride) => throw new NotSupportedException();
        public GpuTextureHandle CreateTexture(PreviewTextureDesc desc, ReadOnlySpan<byte> initialData = default, ReadOnlySpan<PreviewTextureSubresource> subresources = default) => throw new NotSupportedException();
        public void UpdateTexture2D(GpuTextureHandle texture, ReadOnlySpan<byte> pixels, int rowPitch, int arraySlice = 0, int mipLevel = 0) => throw new NotSupportedException();
        public GpuSamplerHandle CreateSampler(PreviewSamplerDesc desc) => throw new NotSupportedException();
        public GpuGraphicsPipelineHandle CreateGraphicsPipeline(PreviewGraphicsPipelineDesc desc) => throw new NotSupportedException();
        public GpuComputePipelineHandle CreateComputePipeline(PreviewComputePipelineDesc desc) => throw new NotSupportedException();
        public void ClearFrame(GpuTextureHandle colorTarget, GpuTextureHandle depthTarget, int size, bool showBackgroundPattern, float background = 0.18f, float depthValue = 1f) => throw new NotSupportedException();
        public void ClearColor(GpuTextureHandle colorTarget, NumericsVector4 color) => throw new NotSupportedException();
        public void ClearDepth(GpuTextureHandle depthTarget, float value, bool clearStencil = false) => throw new NotSupportedException();
        public void ClearComputeOutput(GpuComputeBufferHandle buffer) => throw new NotSupportedException();
        public void ClearComputeOutput(GpuTextureHandle texture) => throw new NotSupportedException();
        public void SetRenderPass(PreviewRenderPassDesc pass) => throw new NotSupportedException();
        public void SetGeometry(GpuBufferHandle vertexBuffer, GpuBufferHandle indexBuffer, int vertexStride, PreviewPrimitiveTopology topology) => throw new NotSupportedException();
        public void SetTopology(PreviewPrimitiveTopology topology) => throw new NotSupportedException();
        public void BindComputePipeline(GpuComputePipelineHandle pipeline) => throw new NotSupportedException();
        public void SetConstantBuffer(ShaderPreviewProgramKind stage, int slot, GpuBufferHandle buffer) => throw new NotSupportedException();
        public void SetTexture(ShaderPreviewProgramKind stage, int slot, GpuTextureHandle texture) => throw new NotSupportedException();
        public void SetSampler(ShaderPreviewProgramKind stage, int slot, GpuSamplerHandle sampler) => throw new NotSupportedException();
        public void SetStructuredBuffer(ShaderPreviewProgramKind stage, int slot, GpuBufferHandle buffer) => throw new NotSupportedException();
        public void SetStructuredBuffer(ShaderPreviewProgramKind stage, int slot, GpuComputeBufferHandle buffer) => throw new NotSupportedException();
        public void SetStructuredBuffer(ShaderPreviewProgramKind stage, int slot, GpuAppendBufferHandle buffer) => throw new NotSupportedException();
        public void SetComputeOutput(int slot, GpuComputeBufferHandle buffer) => throw new NotSupportedException();
        public void SetComputeOutput(int slot, GpuTextureHandle texture) => throw new NotSupportedException();
        public void DrawIndexed(int indexCount, int startIndex = 0) => throw new NotSupportedException();
        public void DrawVertices(int vertexCount) => throw new NotSupportedException();
        public void DrawAppendPoints(GpuAppendBufferHandle appendBuffer) => throw new NotSupportedException();
        public void Dispatch(uint groupsX, uint groupsY, uint groupsZ) => throw new NotSupportedException();
        public void CopyColor(GpuTextureHandle source, GpuTextureHandle destination, bool resolveMultisample) => throw new NotSupportedException();
        public void CopySubresource(GpuTextureHandle source, int sourceMip, int sourceSlice, GpuTextureHandle destination, int destinationMip, int destinationSlice) => throw new NotSupportedException();
        public void RequireMultisampling(PreviewTextureFormat format, int sampleCount) => throw new NotSupportedException();
        public void RequireVertexRenderTargetArrayIndex() => throw new NotSupportedException();

        public void Dispose() => DisposeCount++;
    }

    private sealed class NoOpDisposable : IDisposable
    {
        public static readonly NoOpDisposable Instance = new();
        public void Dispose()
        {
        }
    }

    internal sealed class TempTestDir : IDisposable
    {
        public TempTestDir(string prefix)
        {
            Root = Path.Combine(Path.GetTempPath(), $"AssetStudioTests_{prefix}{Guid.NewGuid():N}");
            Directory.CreateDirectory(Root);
        }

        public string Root { get; }

        public void Dispose()
        {
            try
            {
                if (Directory.Exists(Root))
                {
                    Directory.Delete(Root, recursive: true);
                }
            }
            catch
            {
            }
        }
    }
}

[Collection("ResourceReaderXorHeuristic")]
public sealed class ResourceOwnershipDecryptionPluginTests
{
    [Fact]
    public void DecryptionPluginLoadContext_LoadsWithoutFileLockAndUnloadsCollectibleContext()
    {
        using var temp = new ResourceOwnershipAndRetentionTests.TempTestDir("decryption_plugin_unlock_");
        var assemblyName = "SyntheticRetentionPlugin_" + Guid.NewGuid().ToString("N");
        var pluginPath = Path.Combine(temp.Root, assemblyName + ".dll");
        var renamedPath = Path.Combine(temp.Root, assemblyName + "_renamed.dll");

        EmitSyntheticDecryptionPluginDll(pluginPath, assemblyName);

        WeakReference<AssemblyLoadContext>? alcWeak = null;
        try
        {
            var loadedCount = LoadPluginAndCaptureAlc(pluginPath, assemblyName, out alcWeak);
            Assert.Equal(1, loadedCount);
            Assert.NotNull(alcWeak);

            File.Move(pluginPath, renamedPath);
            Assert.False(File.Exists(pluginPath));
            Assert.True(File.Exists(renamedPath));

            File.Delete(renamedPath);
            Assert.False(File.Exists(renamedPath));

            Assert.True(DecryptionHelper.UnloadDecryptionPlugin(pluginPath));
            Assert.False(DecryptionHelper.UnloadDecryptionPlugin(pluginPath));

            ResourceOwnershipAndRetentionTests.AssertCollected(
                alcWeak!,
                "Unloaded DecryptionPluginLoadContext must be garbage-collected.",
                maxPasses: 12);
        }
        finally
        {
            DecryptionHelper.UnloadDecryptionPlugin(pluginPath);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int LoadPluginAndCaptureAlc(
        string pluginPath,
        string assemblyName,
        out WeakReference<AssemblyLoadContext>? alcWeak)
    {
        var loaded = DecryptionHelper.LoadDecryptionPlugin(pluginPath);
        AssemblyLoadContext? found = null;
        foreach (var alc in AssemblyLoadContext.All)
        {
            if (alc.Assemblies.Any(a => string.Equals(a.GetName().Name, assemblyName, StringComparison.Ordinal)))
            {
                found = alc;
                break;
            }
        }

        alcWeak = found != null ? new WeakReference<AssemblyLoadContext>(found) : null;
        return loaded;
    }

    private static void EmitSyntheticDecryptionPluginDll(string dllPath, string assemblyName)
    {
        var coreLocation = typeof(IStreamTransformProvider).Assembly.Location;
        using var coreAsm = AssemblyDefinition.ReadAssembly(coreLocation);
        var ifaceDef = coreAsm.MainModule.GetType("AssetStudio.IStreamTransformProvider")
            ?? throw new InvalidOperationException("Unable to locate IStreamTransformProvider metadata.");

        using var pluginAsm = AssemblyDefinition.CreateAssembly(
            new AssemblyNameDefinition(assemblyName, new Version(1, 0, 0, 0)),
            assemblyName + ".dll",
            ModuleKind.Dll);
        var module = pluginAsm.MainModule;

        var objectRef = module.TypeSystem.Object;
        var voidRef = module.TypeSystem.Void;
        var stringRef = module.TypeSystem.String;
        var int32Ref = module.TypeSystem.Int32;
        var disposableRef = module.ImportReference(typeof(IDisposable));
        var ifaceRef = module.ImportReference(ifaceDef);
        var objectCtor = new MethodReference(".ctor", voidRef, objectRef) { HasThis = true };

        var pluginType = new TypeDefinition(
            "SyntheticRetentionPlugin",
            "SyntheticTransformProvider",
            CecilTypeAttributes.Public | CecilTypeAttributes.Class | CecilTypeAttributes.Sealed,
            objectRef);
        pluginType.Interfaces.Add(new InterfaceImplementation(ifaceRef));
        pluginType.Interfaces.Add(new InterfaceImplementation(disposableRef));
        module.Types.Add(pluginType);

        var ctor = new MethodDefinition(
            ".ctor",
            CecilMethodAttributes.Public | CecilMethodAttributes.HideBySig | CecilMethodAttributes.SpecialName | CecilMethodAttributes.RTSpecialName,
            voidRef);
        var ctorIl = ctor.Body.GetILProcessor();
        ctorIl.Append(ctorIl.Create(OpCodes.Ldarg_0));
        ctorIl.Append(ctorIl.Create(OpCodes.Call, objectCtor));
        ctorIl.Append(ctorIl.Create(OpCodes.Ret));
        pluginType.Methods.Add(ctor);

        const CecilMethodAttributes ifaceMethodAttrs =
            CecilMethodAttributes.Public
            | CecilMethodAttributes.Virtual
            | CecilMethodAttributes.Final
            | CecilMethodAttributes.HideBySig
            | CecilMethodAttributes.NewSlot;

        var getId = new MethodDefinition("get_Id", ifaceMethodAttrs | CecilMethodAttributes.SpecialName, stringRef);
        var idIl = getId.Body.GetILProcessor();
        idIl.Append(idIl.Create(OpCodes.Ldstr, assemblyName));
        idIl.Append(idIl.Create(OpCodes.Ret));
        pluginType.Methods.Add(getId);
        pluginType.Properties.Add(new PropertyDefinition("Id", CecilPropertyAttributes.None, stringRef) { GetMethod = getId });

        var getPriority = new MethodDefinition("get_Priority", ifaceMethodAttrs | CecilMethodAttributes.SpecialName, int32Ref);
        var prioIl = getPriority.Body.GetILProcessor();
        prioIl.Append(prioIl.Create(OpCodes.Ldc_I4_0));
        prioIl.Append(prioIl.Create(OpCodes.Ret));
        pluginType.Methods.Add(getPriority);
        pluginType.Properties.Add(new PropertyDefinition("Priority", CecilPropertyAttributes.None, int32Ref) { GetMethod = getPriority });

        var tryTransformDef = ifaceDef.Methods.Single(static m => m.Name == "TryTransform");
        var tryTransform = new MethodDefinition(
            "TryTransform",
            ifaceMethodAttrs,
            module.ImportReference(tryTransformDef.ReturnType));
        foreach (var param in tryTransformDef.Parameters)
        {
            tryTransform.Parameters.Add(new ParameterDefinition(
                param.Name,
                param.Attributes,
                module.ImportReference(param.ParameterType)));
        }

        var txIl = tryTransform.Body.GetILProcessor();
        txIl.Append(txIl.Create(OpCodes.Ldnull));
        txIl.Append(txIl.Create(OpCodes.Ret));
        pluginType.Methods.Add(tryTransform);

        var disposeMethod = new MethodDefinition("Dispose", ifaceMethodAttrs, voidRef);
        var disposeIl = disposeMethod.Body.GetILProcessor();
        disposeIl.Append(disposeIl.Create(OpCodes.Ret));
        pluginType.Methods.Add(disposeMethod);

        pluginAsm.Write(dllPath);
    }
}

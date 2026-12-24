#nullable enable
using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio;
using AssetStudio.Analysis;
using AssetStudio.Avalonia.Composition;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.Services.Preview.Pipeline;
using AssetStudio.Avalonia.ViewModels;
using AssetStudio.Indexing;
using AssetStudio.Models;
using AssetStudio.Scheduling;
using Object = AssetStudio.Object;

namespace AssetStudio.Avalonia.Services.Preview;

public enum PreviewDispatchKind
{
    AudioClip,
    Texture2D,
    Texture2DArray,
    Cubemap,
    Sprite,
    Font,
    Material,
    TextAsset,
    Shader,
    ComputeShader,
    MonoBehaviour,
    MonoScript,
    Mesh,
    GameObject,
    PrefabInstance,
    VideoClip,
    VideoPlayer,
    MovieTexture,
    AnimatorGraph,
    Avatar,
    AnimationClip,
    UiObject,
    ParticleObject,
    DefaultDump
}

public readonly record struct PreviewCapabilityAssessment(
    PreviewDispatchKind Kind,
    bool KeepGlControlVisible,
    bool KeepAudioSession,
    bool KeepVideoSession,
    bool KeepAvatarCompositeBuffers);

public sealed record PreviewDumpLoadOutcome(
    bool IsSuccess,
    bool IsEmpty,
    string? DumpText,
    string? ErrorMessage);

internal sealed record Prefab3DPreviewPrepareContext(
    AssetItem AssetItem,
    GameObject? DirectGameObject,
    Object? PrefabAsset,
    string FbxHeader,
    bool IncludeInfo,
    string? CacheFolder,
    string? CacheSignature,
    Func<object?, SerializedFile?, Object?> ResolvePPtr,
    Func<string?, long, ClassIDType, string?, AssetItem?> ResolveScene3DAssetItem,
    Func<AssetItem, Object?> ResolveAssetForPreview,
    Action<SerializedFile?> EnsureLocalHierarchyObjectsLoadedForFile,
    Action<GameObject, List<GameObject>, HashSet<GameObject>, List<Component>, HashSet<Object>, CancellationToken> TraverseGameObjectHierarchy,
    Func<Object, PPtr<Material>, AssetHandle?> FindMaterialHandleForPPtr,
    Func<AssetHandle, Object?> ResolveSemanticRelationHandleForPreview,
    Func<Material, string?, string?, string?, Scene3DResolvedSurface> ResolveUnifiedPbrSurfaceForMaterial,
    Func<Mesh, string?, List<ResolvedMeshSubMeshMaterial>> TryLoadResolvedMeshMaterialsForPreview,
    Func<ResolvedMeshSubMeshMaterial, string?, string?, string?, Scene3DResolvedSurface> BuildUnifiedPbrSurfaceFromResolvedSlot,
    Func<Object, CancellationToken, string> FormatPrefabCore,
    Func<AssetItem, GameObject, bool> TryOpenUiOrParticlePreviewForNonMeshGameObject,
    Func<AssetItem, GameObject, CancellationToken, Task<bool>>? TryOpenUiOrParticlePreviewForNonMeshGameObjectAsync = null);

public sealed record Prefab3DPreviewPrepareResult(
    bool HandledByUiOrParticle,
    bool HasRenderableMeshes,
    string Title,
    Mesh? PrimaryMesh,
    Scene3DPreviewSnapshot? Snapshot,
    List<Scene3DResolvedSurface>? AllSurfaces,
    int UnifiedPartCount,
    string OverlayInfo,
    string? FallbackText,
    string FallbackStatusMessage);

/// <summary>
/// Pure, UI-independent coordinator for asset preview routing, capability assessment,
/// lazy asset resolution, dump/TypeTree generation, managed assembly discovery,
/// and Prefab / GameObject 3D scene preparation.
/// </summary>
public sealed class PreviewCoordinator
{
    private static readonly WorkloadDescriptor InteractivePreviewWorkload = new(
        WorkloadKind.LatencySensitive,
        WorkloadPriority.Interactive,
        Source: "PreviewCoordinator");

    private static Task<T> RunInteractiveAsync<T>(Func<T> work, CancellationToken token) =>
        Task.Run(() => GlobalWorkloadCoordinator.Default.RunAsync(InteractivePreviewWorkload, _ => Task.FromResult(work()), token), token);

    private static Task<T> RunInteractiveAsync<T>(Func<CancellationToken, Task<T>> work, CancellationToken token) =>
        Task.Run(() => GlobalWorkloadCoordinator.Default.RunAsync(InteractivePreviewWorkload, work, token), token);

    private static Task RunInteractiveAsync(Action work, CancellationToken token) =>
        Task.Run(() => GlobalWorkloadCoordinator.Default.RunAsync(InteractivePreviewWorkload, _ =>
        {
            work();
            return Task.CompletedTask;
        }, token), token);

    private static Task RunInteractiveAsync(Func<CancellationToken, Task> work, CancellationToken token) =>
        Task.Run(() => GlobalWorkloadCoordinator.Default.RunAsync(InteractivePreviewWorkload, work, token), token);
    private sealed class AssemblyPromptFlight
    {
        public readonly object Sync = new();
        public Task<string?>? ActivePromptTask;
    }

    private static readonly ConditionalWeakTable<AssemblyLoader, AssemblyPromptFlight> AssemblyPromptFlights = new();

    private sealed record RawPrefabMeshPart(
        GameObject GameObject,
        Mesh Mesh,
        Renderer Renderer,
        System.Numerics.Matrix4x4 WorldMatrix,
        bool IsActive);

    private static readonly Scene3DResolvedSurface FallbackSurface = new(
        BaseColor: new System.Numerics.Vector4(0.82f, 0.84f, 0.88f, 1f),
        TextureAssetId: string.Empty,
        UvScaleOffset: new System.Numerics.Vector4(1f, 1f, 0f, 0f),
        PreserveAlpha: false,
        MaterialName: string.Empty,
        ShadingMode: Scene3DShadingMode.BasicFallback);

    public static PreviewCapabilityAssessment AssessAssetCapability(Object asset)
    {
        ArgumentNullException.ThrowIfNull(asset);

        var kind = ClassifyAssetForPreview(asset);
        bool keepGl = asset is Material;
        bool keepAudio = asset is AudioClip;
        bool keepVideo = asset is VideoClip or VideoPlayer or MovieTexture;
        bool keepAvatarComposite = asset is Mesh or Avatar or AnimationClip or GameObject or Material
            || asset.type == ClassIDType.PrefabInstance;

        return new PreviewCapabilityAssessment(kind, keepGl, keepAudio, keepVideo, keepAvatarComposite);
    }

    public static IReadOnlyList<ResolvedPreviewCandidate> ResolveProviderCandidates(
        IPreviewProviderRegistry registry,
        PreviewResolutionRequest request,
        PreviewCapabilityContext capabilityContext)
    {
        ArgumentNullException.ThrowIfNull(registry);
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(capabilityContext);

        return registry.ResolveCandidates(request, capabilityContext);
    }

    public static IReadOnlyList<ResolvedPreviewCandidate> ResolveProviderCandidates(
        IPreviewProviderRegistry registry,
        Object asset,
        AssetItem? assetItem = null,
        PreviewCapabilityContext? capabilityContext = null,
        string? capabilityPinKey = null,
        bool allowFallback = true)
    {
        ArgumentNullException.ThrowIfNull(registry);
        ArgumentNullException.ThrowIfNull(asset);

        var identity = BuildAssetIdentity(asset, assetItem);
        var effectiveCapability = capabilityContext ?? BuildCapabilityContext(asset, assetItem, identity);
        var request = new PreviewResolutionRequest(
            Identity: identity,
            AssetItem: assetItem,
            AssetObject: asset,
            CapabilityPinKey: capabilityPinKey,
            AllowFallback: allowFallback);

        return registry.ResolveCandidates(request, effectiveCapability);
    }

    public static PreviewCapabilityContext BuildCapabilityContext(
        Object? asset,
        AssetItem? assetItem = null,
        PreviewAssetIdentity? identity = null,
        IPlatformCapabilitiesService? platformCapabilities = null,
        bool enablePreview = true,
        bool retainTextureData = true,
        bool retainMeshData = true,
        bool retainAudioData = true,
        bool retainVideoData = true,
        bool isLazyMode = false)
    {
        var effectiveIdentity = identity ?? BuildAssetIdentity(asset, assetItem);
        string? scriptClassName = null;
        string? scriptNamespace = null;
        string? scriptAssemblyName = null;

        if (asset is MonoScript monoScript)
        {
            scriptClassName = monoScript.m_ClassName;
            scriptNamespace = monoScript.m_Namespace;
            scriptAssemblyName = monoScript.m_AssemblyName;
        }
        else if (asset is MonoBehaviour monoBehaviour
            && monoBehaviour.m_Script != null
            && !monoBehaviour.m_Script.IsNull
            && monoBehaviour.m_Script.TryGet(out var resolvedScript)
            && resolvedScript != null)
        {
            scriptClassName = resolvedScript.m_ClassName;
            scriptNamespace = resolvedScript.m_Namespace;
            scriptAssemblyName = resolvedScript.m_AssemblyName;
        }

        string? fileExtension = ExtractExtensionHint(
            effectiveIdentity.ContainerPath,
            assetItem?.Container,
            (asset as TextAsset)?.m_PathName,
            effectiveIdentity.DisplayName,
            assetItem?.Name,
            (asset as NamedObject)?.m_Name);

        ReadOnlyMemory<byte> headerBytes = ReadOnlyMemory<byte>.Empty;
        if (asset is TextAsset ta && ta.m_Script is { Length: > 0 } scriptBytes)
        {
            headerBytes = scriptBytes.AsMemory();
        }

        return new PreviewCapabilityContext
        {
            Identity = effectiveIdentity,
            AssetItem = assetItem,
            AssetObject = asset,
            ClassId = effectiveIdentity.ClassId,
            PlatformCapabilities = platformCapabilities,
            EnablePreview = enablePreview,
            RetainTextureData = retainTextureData,
            RetainMeshData = retainMeshData,
            RetainAudioData = retainAudioData,
            RetainVideoData = retainVideoData,
            IsLazyMode = isLazyMode,
            ScriptClassName = scriptClassName,
            ScriptNamespace = scriptNamespace,
            ScriptAssemblyName = scriptAssemblyName,
            FileExtension = fileExtension,
            HeaderBytes = headerBytes
        };
    }

    private static PreviewAssetIdentity BuildAssetIdentity(Object? asset, AssetItem? assetItem)
    {
        string serializedFileName = asset?.assetsFile?.fileName
            ?? assetItem?.SourceFile?.fileName
            ?? string.Empty;
        long pathId = asset?.m_PathID ?? assetItem?.PathID ?? 0L;
        ClassIDType classId = asset?.type ?? assetItem?.Type ?? ClassIDType.UnknownType;
        string displayName = !string.IsNullOrWhiteSpace(assetItem?.Name)
            ? assetItem.Name
            : (asset is NamedObject named && !string.IsNullOrWhiteSpace(named.m_Name)
                ? named.m_Name
                : (asset is MonoBehaviour mb && !string.IsNullOrWhiteSpace(mb.m_Name)
                    ? mb.m_Name
                    : classId.ToString()));
        string uniqueId = !string.IsNullOrWhiteSpace(assetItem?.UniqueID)
            ? assetItem.UniqueID
            : (asset?.assetsFile != null
                ? AssetHandle.BuildUniqueID(asset.assetsFile, pathId)
                : $"{serializedFileName}#{pathId.ToString(CultureInfo.InvariantCulture)}");

        return new PreviewAssetIdentity(
            ProjectSessionId: null,
            TabId: null,
            AssetUniqueId: uniqueId,
            PathId: pathId,
            SerializedFileName: serializedFileName,
            ClassId: classId,
            DisplayName: displayName,
            ContainerPath: assetItem?.Container);
    }

    private static string? ExtractExtensionHint(params string?[] candidates)
    {
        for (int i = 0; i < candidates.Length; i++)
        {
            var candidate = candidates[i];
            if (string.IsNullOrWhiteSpace(candidate))
            {
                continue;
            }

            var ext = Path.GetExtension(candidate);
            if (!string.IsNullOrWhiteSpace(ext))
            {
                return ext;
            }
        }

        return null;
    }

    public static PreviewDispatchKind ClassifyAssetForPreview(Object asset)
    {
        return asset switch
        {
            AudioClip => PreviewDispatchKind.AudioClip,
            Texture2D => PreviewDispatchKind.Texture2D,
            Texture2DArray => PreviewDispatchKind.Texture2DArray,
            Cubemap => PreviewDispatchKind.Cubemap,
            Sprite => PreviewDispatchKind.Sprite,
            AssetStudio.Font => PreviewDispatchKind.Font,
            Material => PreviewDispatchKind.Material,
            TextAsset => PreviewDispatchKind.TextAsset,
            Shader => PreviewDispatchKind.Shader,
            ComputeShader => PreviewDispatchKind.ComputeShader,
            Object obj when obj.type == ClassIDType.ComputeShader => PreviewDispatchKind.ComputeShader,
            MonoBehaviour => PreviewDispatchKind.MonoBehaviour,
            MonoScript => PreviewDispatchKind.MonoScript,
            Mesh => PreviewDispatchKind.Mesh,
            GameObject => PreviewDispatchKind.GameObject,
            Object obj when obj.type == ClassIDType.PrefabInstance => PreviewDispatchKind.PrefabInstance,
            VideoClip => PreviewDispatchKind.VideoClip,
            VideoPlayer => PreviewDispatchKind.VideoPlayer,
            MovieTexture => PreviewDispatchKind.MovieTexture,
            Animator or AnimatorController or AnimatorOverrideController => PreviewDispatchKind.AnimatorGraph,
            Avatar => PreviewDispatchKind.Avatar,
            AnimationClip => PreviewDispatchKind.AnimationClip,
            RectTransform => PreviewDispatchKind.UiObject,
            Object obj when obj.type is ClassIDType.Canvas or ClassIDType.CanvasGroup or ClassIDType.CanvasRenderer => PreviewDispatchKind.UiObject,
            Object obj when obj.type is ClassIDType.ParticleSystem or ClassIDType.ParticleSystemRenderer => PreviewDispatchKind.ParticleObject,
            _ => PreviewDispatchKind.DefaultDump
        };
    }

    public static string BuildFbxSubAssetHeader(AssetItem assetItem)
    {
        if (!assetItem.DisplayType.Contains("FBX sub-asset", StringComparison.Ordinal))
        {
            return string.Empty;
        }

        var fbxNodeName = assetItem.TreeNode != null ? assetItem.TreeNode.Name : "[None]";
        return $"[FBX Sub-Asset Container: {Path.GetFileName(assetItem.Container)}]" + Environment.NewLine
            + $"Associated Scene Hierarchy Node: {fbxNodeName}" + Environment.NewLine
            + "(Right-click this item and choose 'Go to scene hierarchy' to view context)" + Environment.NewLine
            + "--------------------------------------------------" + Environment.NewLine + Environment.NewLine;
    }

    public static string BuildPreviewUnavailableMessage(AssetItem assetItem)
    {
        return $"Preview could not load this asset on demand.{Environment.NewLine}"
            + $"Asset: {assetItem.Name}{Environment.NewLine}"
            + $"Type: {assetItem.DisplayType}{Environment.NewLine}"
            + $"PathID: {assetItem.PathID}";
    }

    public static string BuildPreviewErrorMessage(AssetItem assetItem, Exception ex)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"Failed to load preview for asset: {assetItem.Name}");
        sb.AppendLine($"Type: {assetItem.DisplayType}");
        sb.AppendLine($"PathID: {assetItem.PathID}");
        sb.AppendLine();
        sb.AppendLine("Error details:");
        sb.AppendLine(ex.ToString());
        return sb.ToString();
    }

    public static string BuildGameObject3DPreviewInfo(
        GameObject rootGo,
        int gameObjectCount,
        int componentCount,
        int rendererPartCount)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"GameObject: {rootGo.m_Name} (PathID: {rootGo.m_PathID})");
        sb.AppendLine("==================================================");
        sb.AppendLine($"Active: {rootGo.m_IsActive}");
        sb.AppendLine($"Layer: {rootGo.m_Layer}");
        sb.AppendLine($"Hierarchy GameObjects: {gameObjectCount}");
        sb.AppendLine($"Attached Components: {componentCount}");
        sb.AppendLine($"Renderable Mesh Parts: {rendererPartCount}");
        return sb.ToString();
    }

    public static string? PrepareDefaultDumpText(Object asset, string fbxHeader, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        string? rawDump;
        try
        {
            rawDump = asset.Dump();
        }
        catch (Exception dumpEx)
        {
            rawDump = $"Failed to dump asset: {dumpEx.Message}";
        }

        cancellationToken.ThrowIfCancellationRequested();
        return rawDump != null ? PreviewSessionViewModel.TruncatePreviewText(fbxHeader + rawDump) : null;
    }

    public Object? ResolveAssetForPreview(
        AssetsManager assetsManager,
        AssetItem assetItem,
        Action<AssetItem> ensureLazyAssetReady,
        Action incrementForegroundLazyLoad,
        Action decrementForegroundLazyLoad,
        Action<string>? logError = null)
    {
        var shouldPauseIndexing = assetsManager.LazyLoading && assetItem.Handle != null;
        if (shouldPauseIndexing)
        {
            incrementForegroundLazyLoad();
        }

        try
        {
            if (assetsManager.LazyLoading && assetItem.Handle != null)
            {
                ensureLazyAssetReady(assetItem);
            }

            var resolved = assetItem.Asset;
            if (assetsManager.LazyLoading)
            {
                var activeUniqueId = assetItem.Handle?.UniqueID;
                if (assetItem.Handle != null && assetItem.Handle.RealObject != null)
                {
                    assetsManager.LruCache.RecordAccess(assetItem.Handle);
                }

                assetsManager.LruCache.EvictOversizedEntriesExcept(activeUniqueId);
            }

            return resolved;
        }
        catch (Exception ex)
        {
            logError?.Invoke($"Error resolving asset for preview {assetItem.Name}: {ex}");
            return null;
        }
        finally
        {
            if (shouldPauseIndexing)
            {
                decrementForegroundLazyLoad();
            }
        }
    }

    public async Task<PreviewDumpLoadOutcome> LoadDumpForAssetAsync(
        AssetItem assetItem,
        AssetsManager assetsManager,
        Action<AssetItem> ensureLazyAssetReady,
        Func<MonoBehaviour, CancellationToken, Task<TypeTree>> monoBehaviourToTypeTreeAsync,
        Action incrementForegroundLazyLoad,
        Action decrementForegroundLazyLoad,
        CancellationToken cancellationToken)
    {
        var shouldPauseIndexing = assetsManager.LazyLoading && assetItem.Handle != null;
        if (shouldPauseIndexing)
        {
            incrementForegroundLazyLoad();
        }

        try
        {
            var asset = await RunInteractiveAsync(() =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (assetsManager.LazyLoading && assetItem.Handle != null)
                {
                    ensureLazyAssetReady(assetItem);
                }

                cancellationToken.ThrowIfCancellationRequested();
                return assetItem.Asset;
            }, cancellationToken).ConfigureAwait(false);

            if (asset == null)
            {
                return new PreviewDumpLoadOutcome(IsSuccess: true, IsEmpty: true, DumpText: null, ErrorMessage: null);
            }

            var dump = await DumpAssetAsync(asset, monoBehaviourToTypeTreeAsync, cancellationToken).ConfigureAwait(false);
            var truncatedDump = await RunInteractiveAsync(
                () => PreviewSessionViewModel.TruncatePreviewText(dump, "No Dump Available"),
                cancellationToken).ConfigureAwait(false);

            return new PreviewDumpLoadOutcome(IsSuccess: true, IsEmpty: false, DumpText: truncatedDump, ErrorMessage: null);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            var dumpError = $"Dump {assetItem.Type}:{assetItem.Name} error{Environment.NewLine}{ex.Message}{Environment.NewLine}{ex.StackTrace}";
            return new PreviewDumpLoadOutcome(IsSuccess: false, IsEmpty: false, DumpText: null, ErrorMessage: dumpError);
        }
        finally
        {
            if (shouldPauseIndexing)
            {
                decrementForegroundLazyLoad();
            }
        }
    }

    public async Task<string?> DumpAssetAsync(
        Object asset,
        Func<MonoBehaviour, CancellationToken, Task<TypeTree>> monoBehaviourToTypeTreeAsync,
        CancellationToken cancellationToken = default)
    {
        if (asset is MonoBehaviour monoBehaviour)
        {
            var dump = await RunInteractiveAsync(() =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                return monoBehaviour.Dump();
            }, cancellationToken).ConfigureAwait(false);

            if (dump == null)
            {
                var typeTree = await monoBehaviourToTypeTreeAsync(monoBehaviour, cancellationToken).ConfigureAwait(false);
                dump = await RunInteractiveAsync(() =>
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    return monoBehaviour.Dump(typeTree);
                }, cancellationToken).ConfigureAwait(false);
            }

            return dump;
        }

        return await RunInteractiveAsync(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            return asset.Dump();
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task EnsureAssemblyLoaderReadyAsync(
        AssemblyLoader assemblyLoader,
        SemaphoreSlim gate,
        string? backupManagedDirectory,
        string? cacheFolderPath,
        string? projectRoot,
        Func<Task<string?>> pickFolderAsync,
        Action<string> onAutoDiscoveredDirectory,
        CancellationToken cancellationToken = default)
    {
        if (assemblyLoader.Loaded)
        {
            return;
        }

        cancellationToken.ThrowIfCancellationRequested();

        // Discover or prompt outside _assemblyLoaderGate so interactive OS dialogs never block other waiters or shutdown.
        string? selectedFolder = TryAutoDiscoverManagedAssemblyDirectory(
            backupManagedDirectory,
            cacheFolderPath,
            projectRoot);
        bool wasAutoDiscovered = !string.IsNullOrEmpty(selectedFolder);

        if (!wasAutoDiscovered)
        {
            var flight = AssemblyPromptFlights.GetValue(assemblyLoader, static _ => new AssemblyPromptFlight());
            Task<string?> promptTask;
            lock (flight.Sync)
            {
                if (assemblyLoader.Loaded)
                {
                    return;
                }

                if (flight.ActivePromptTask == null || flight.ActivePromptTask.IsCompleted)
                {
                    flight.ActivePromptTask = RunFolderPromptSingleFlightAsync(flight, pickFolderAsync);
                }

                promptTask = flight.ActivePromptTask;
            }

            try
            {
                selectedFolder = await promptTask.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                AsyncTaskObserver.Observe(
                    ApplyLateFolderPromptResultAsync(assemblyLoader, gate, promptTask),
                    "PreviewCoordinator.AssemblyFolderPicker");
                throw;
            }
        }

        if (assemblyLoader.Loaded)
        {
            return;
        }

        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (assemblyLoader.Loaded)
            {
                return;
            }

            if (wasAutoDiscovered && !string.IsNullOrEmpty(selectedFolder))
            {
                onAutoDiscoveredDirectory(selectedFolder);
            }

            if (!string.IsNullOrEmpty(selectedFolder))
            {
                await Task.Run(() =>
                {
                    lock (assemblyLoader)
                    {
                        if (!assemblyLoader.Loaded)
                        {
                            assemblyLoader.Load(selectedFolder);
                        }
                    }
                }, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                lock (assemblyLoader)
                {
                    assemblyLoader.Loaded = true;
                }
            }
        }
        finally
        {
            gate.Release();
        }
    }

    private static async Task ApplyLateFolderPromptResultAsync(
        AssemblyLoader assemblyLoader,
        SemaphoreSlim gate,
        Task<string?> promptTask)
    {
        var selectedFolder = await promptTask.ConfigureAwait(false);
        if (string.IsNullOrEmpty(selectedFolder) || assemblyLoader.Loaded)
        {
            return;
        }

        await gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (assemblyLoader.Loaded)
            {
                return;
            }

            await Task.Run(() =>
            {
                lock (assemblyLoader)
                {
                    if (!assemblyLoader.Loaded)
                    {
                        assemblyLoader.Load(selectedFolder);
                    }
                }
            }).ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }

    private static async Task<string?> RunFolderPromptSingleFlightAsync(
        AssemblyPromptFlight flight,
        Func<Task<string?>> pickFolderAsync)
    {
        try
        {
            return await pickFolderAsync().ConfigureAwait(false);
        }
        finally
        {
            lock (flight.Sync)
            {
                flight.ActivePromptTask = null;
            }
        }
    }

    public static string? TryAutoDiscoverManagedAssemblyDirectory(
        string? backupManagedDirectory,
        string? cacheFolderPath,
        string? projectRoot)
    {
        static bool DirectoryHasDlls(string dir)
        {
            try
            {
                using var enumerator = Directory.EnumerateFiles(dir, "*.dll", SearchOption.TopDirectoryOnly).GetEnumerator();
                return enumerator.MoveNext();
            }
            catch
            {
                return false;
            }
        }

        var roots = new[] { backupManagedDirectory, cacheFolderPath, projectRoot };
        for (var i = 0; i < roots.Length; i++)
        {
            var root = roots[i];
            if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root))
            {
                continue;
            }

            if (i == 0 && DirectoryHasDlls(root))
            {
                return root;
            }

            var directManaged = Path.Combine(root, "Managed");
            if (Directory.Exists(directManaged) && DirectoryHasDlls(directManaged))
            {
                return directManaged;
            }

            try
            {
                foreach (var dataDir in Directory.EnumerateDirectories(root, "*_Data", SearchOption.TopDirectoryOnly))
                {
                    var subManaged = Path.Combine(dataDir, "Managed");
                    if (Directory.Exists(subManaged) && DirectoryHasDlls(subManaged))
                    {
                        return subManaged;
                    }
                }
            }
            catch
            {
            }

            var backupDirs = ProjectRuntimeDetector.DiscoverBackupManagedDirectories(root);
            for (var b = 0; b < backupDirs.Count; b++)
            {
                if (DirectoryHasDlls(backupDirs[b]))
                {
                    return backupDirs[b];
                }
            }
        }

        return null;
    }

    public async Task<TypeTree> ConvertMonoBehaviourToTypeTreeAsync(
        AssemblyLoader assemblyLoader,
        MonoBehaviour monoBehaviour,
        Func<CancellationToken, Task> ensureAssemblyLoaderReadyAsync,
        CancellationToken cancellationToken = default)
    {
        await ensureAssemblyLoaderReadyAsync(cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        return await RunInteractiveAsync(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            lock (assemblyLoader)
            {
                return monoBehaviour.ConvertToTypeTree(assemblyLoader);
            }
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task RunQueuedPreviewResolutionAsync(
        PreviewResolutionCoordinatorService resolutionCoordinator,
        AssetItem assetItem,
        TimeSpan debounceDelay,
        Action prioritizeUserInteraction,
        Func<AssetItem, Object?> resolveAssetForPreview,
        Func<bool> isShuttingDown,
        Action<string> logError,
        Action<string> onError,
        Func<Object?, Task> onResolvedAsync)
    {
        var assetKey = assetItem.Handle != null ? assetItem.Handle.UniqueID : assetItem.UniqueID;
        try
        {
            var resolution = await resolutionCoordinator.ResolveLatestAsync(
                assetKey,
                async context =>
                {
                    prioritizeUserInteraction();
                    return await RunInteractiveAsync(() => resolveAssetForPreview(assetItem), context.CancellationToken).ConfigureAwait(false);
                },
                debounceDelay).ConfigureAwait(false);

            if (resolution.IsCancelled || isShuttingDown())
            {
                return;
            }

            if (resolution.IsFailed)
            {
                var errorMessage = resolution.Diagnostics.Count > 0 ? resolution.Diagnostics[0].Message : resolution.Summary;
                logError($"Preview queue failed for {assetItem.Name}: {errorMessage}");
                onError(errorMessage);
                return;
            }

            await onResolvedAsync(resolution.Value).ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
        }
        catch (Exception ex)
        {
            logError($"Preview queue failed for {assetItem.Name}: {ex}");
            onError(ex.Message);
        }
    }

    public Task RunDefaultDumpPreviewAsync(
        AssetItem assetItem,
        Object asset,
        string fbxHeader,
        Action<string> logError,
        Action<string?> onCompleted,
        Action<string, string> onError,
        CancellationToken token)
    {
        return RunInteractiveAsync(() =>
        {
            try
            {
                var truncated = PrepareDefaultDumpText(asset, fbxHeader, token);
                onCompleted(truncated);
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                logError($"Asset dump preview failed for {assetItem.Name}: {ex}");
                var errorText = PreviewSessionViewModel.TruncatePreviewText(
                    $"Failed to dump asset {assetItem.Name}:{Environment.NewLine}{ex.Message}");
                onError(errorText, $"Preview error: {ex.Message}");
            }
        }, token);
    }

    internal Task RunPrefabOrGameObject3DPreviewAsync(
        Prefab3DPreviewPrepareContext ctx,
        Func<bool> isStillCurrent,
        Action<string> logError,
        Action<Prefab3DPreviewPrepareResult, Action> onRenderableReady,
        Action<Scene3DPreviewSnapshot, Func<bool>> streamTexturesToGpu,
        Action<PreviewSurfaceKind, string, string> onTextFallback,
        CancellationToken token)
    {
        bool isPrefab = ctx.PrefabAsset != null;
        string kindLabel = isPrefab ? "prefab" : "GameObject";
        var fallbackKind = isPrefab ? PreviewSurfaceKind.Prefab : PreviewSurfaceKind.Text;

        return RunInteractiveAsync(async ct =>
        {
            try
            {
                var result = await PreparePrefabOrGameObject3DAsync(ctx, ct).ConfigureAwait(false);
                if (result.HandledByUiOrParticle)
                {
                    return;
                }

                if (result.HasRenderableMeshes && result.Snapshot != null)
                {
                    var loadedReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    onRenderableReady(result, () => loadedReady.TrySetResult());
                    if (result.Snapshot.UniqueTextureCount > 0)
                    {
                        try
                        {
                            await loadedReady.Task.WaitAsync(TimeSpan.FromSeconds(5), token).ConfigureAwait(false);
                        }
                        catch (TimeoutException)
                        {
                        }
                        catch (OperationCanceledException)
                        {
                            return;
                        }

                        if (!token.IsCancellationRequested && isStillCurrent())
                        {
                            streamTexturesToGpu(result.Snapshot, () => token.IsCancellationRequested || !isStillCurrent());
                        }
                    }

                    return;
                }

                onTextFallback(fallbackKind, result.FallbackText ?? string.Empty, result.FallbackStatusMessage);
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                logError($"{kindLabel} preview failed for {ctx.AssetItem.Name}: {ex}");
                var errorText = PreviewSessionViewModel.TruncatePreviewText(
                    $"Failed to preview {kindLabel} {ctx.AssetItem.Name}:{Environment.NewLine}{ex.Message}");
                onTextFallback(fallbackKind, errorText, $"{kindLabel} preview error: {ex.Message}");
            }
        }, token);
    }

    internal Task<Prefab3DPreviewPrepareResult> PreparePrefabOrGameObject3DAsync(
        Prefab3DPreviewPrepareContext ctx,
        CancellationToken token)
    {
        if (ctx.TryOpenUiOrParticlePreviewForNonMeshGameObjectAsync == null)
        {
            return Task.FromResult(PreparePrefabOrGameObject3D(ctx, token));
        }

        return PreparePrefabOrGameObject3DCoreAsync(ctx, token);
    }

    private async Task<Prefab3DPreviewPrepareResult> PreparePrefabOrGameObject3DCoreAsync(
        Prefab3DPreviewPrepareContext ctx,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        bool isPrefab = ctx.PrefabAsset != null;
        var rootGo = ResolvePrefabRootGameObject(ctx);

        if (rootGo != null)
        {
            token.ThrowIfCancellationRequested();
            ctx.EnsureLocalHierarchyObjectsLoadedForFile(rootGo.assetsFile);
            SceneGlbExportService.EnsureGameObjectComponentsLinked(rootGo);

            var gameObjects = new List<GameObject>();
            var visitedGos = new HashSet<GameObject>();
            var components = new List<Component>();
            var hierarchyObjects = new HashSet<Object>();
            ctx.TraverseGameObjectHierarchy(rootGo, gameObjects, visitedGos, components, hierarchyObjects, token);

            var rawParts = CollectRenderableMeshParts(ctx, rootGo, gameObjects, token);
            if (rawParts.Count > 0)
            {
                return BuildRenderablePrefabResult(ctx, rootGo, gameObjects.Count, components.Count, rawParts, token);
            }

            if (await ctx.TryOpenUiOrParticlePreviewForNonMeshGameObjectAsync!(ctx.AssetItem, rootGo, token).ConfigureAwait(false))
            {
                return new Prefab3DPreviewPrepareResult(
                    HandledByUiOrParticle: true,
                    HasRenderableMeshes: false,
                    Title: !string.IsNullOrWhiteSpace(rootGo.m_Name) ? rootGo.m_Name : ctx.AssetItem.Name,
                    PrimaryMesh: null,
                    Snapshot: null,
                    AllSurfaces: null,
                    UnifiedPartCount: 0,
                    OverlayInfo: string.Empty,
                    FallbackText: null,
                    FallbackStatusMessage: string.Empty);
            }
        }

        string formatted = isPrefab && ctx.PrefabAsset != null
            ? ctx.FormatPrefabCore(ctx.PrefabAsset, token)
            : (ctx.DirectGameObject?.Dump() ?? "No Dump Available");
        token.ThrowIfCancellationRequested();
        var truncated = PreviewSessionViewModel.TruncatePreviewText(ctx.FbxHeader + formatted);
        var fallbackStatus = isPrefab
            ? $"Prefab preview loaded (no 3D meshes): {ctx.AssetItem.Name}"
            : $"GameObject dump loaded (no 3D meshes): {ctx.AssetItem.Name}";

        return new Prefab3DPreviewPrepareResult(
            HandledByUiOrParticle: false,
            HasRenderableMeshes: false,
            Title: ctx.AssetItem.Name,
            PrimaryMesh: null,
            Snapshot: null,
            AllSurfaces: null,
            UnifiedPartCount: 0,
            OverlayInfo: string.Empty,
            FallbackText: truncated,
            FallbackStatusMessage: fallbackStatus);
    }

    internal Prefab3DPreviewPrepareResult PreparePrefabOrGameObject3D(
        Prefab3DPreviewPrepareContext ctx,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        bool isPrefab = ctx.PrefabAsset != null;
        var rootGo = ResolvePrefabRootGameObject(ctx);

        if (rootGo != null)
        {
            token.ThrowIfCancellationRequested();
            ctx.EnsureLocalHierarchyObjectsLoadedForFile(rootGo.assetsFile);
            SceneGlbExportService.EnsureGameObjectComponentsLinked(rootGo);

            var gameObjects = new List<GameObject>();
            var visitedGos = new HashSet<GameObject>();
            var components = new List<Component>();
            var hierarchyObjects = new HashSet<Object>();
            ctx.TraverseGameObjectHierarchy(rootGo, gameObjects, visitedGos, components, hierarchyObjects, token);

            var rawParts = CollectRenderableMeshParts(ctx, rootGo, gameObjects, token);
            if (rawParts.Count > 0)
            {
                return BuildRenderablePrefabResult(ctx, rootGo, gameObjects.Count, components.Count, rawParts, token);
            }

            if (ctx.TryOpenUiOrParticlePreviewForNonMeshGameObject(ctx.AssetItem, rootGo))
            {
                return new Prefab3DPreviewPrepareResult(
                    HandledByUiOrParticle: true,
                    HasRenderableMeshes: false,
                    Title: !string.IsNullOrWhiteSpace(rootGo.m_Name) ? rootGo.m_Name : ctx.AssetItem.Name,
                    PrimaryMesh: null,
                    Snapshot: null,
                    AllSurfaces: null,
                    UnifiedPartCount: 0,
                    OverlayInfo: string.Empty,
                    FallbackText: null,
                    FallbackStatusMessage: string.Empty);
            }
        }

        string formatted = isPrefab && ctx.PrefabAsset != null
            ? ctx.FormatPrefabCore(ctx.PrefabAsset, token)
            : (ctx.DirectGameObject?.Dump() ?? "No Dump Available");
        token.ThrowIfCancellationRequested();
        var truncated = PreviewSessionViewModel.TruncatePreviewText(ctx.FbxHeader + formatted);
        var fallbackStatus = isPrefab
            ? $"Prefab preview loaded (no 3D meshes): {ctx.AssetItem.Name}"
            : $"GameObject dump loaded (no 3D meshes): {ctx.AssetItem.Name}";

        return new Prefab3DPreviewPrepareResult(
            HandledByUiOrParticle: false,
            HasRenderableMeshes: false,
            Title: ctx.AssetItem.Name,
            PrimaryMesh: null,
            Snapshot: null,
            AllSurfaces: null,
            UnifiedPartCount: 0,
            OverlayInfo: string.Empty,
            FallbackText: truncated,
            FallbackStatusMessage: fallbackStatus);
    }

    private static GameObject? ResolvePrefabRootGameObject(Prefab3DPreviewPrepareContext ctx)
    {
        if (ctx.DirectGameObject != null)
        {
            return ctx.DirectGameObject;
        }

        if (ctx.PrefabAsset == null)
        {
            return null;
        }

        var dict = ctx.PrefabAsset.ToType();
        if (dict == null || !dict.Contains("m_RootGameObject"))
        {
            return null;
        }

        var resolvedRoot = ctx.ResolvePPtr(dict["m_RootGameObject"], ctx.PrefabAsset.assetsFile);
        if (resolvedRoot is GameObject directRoot)
        {
            return directRoot;
        }

        if (dict["m_RootGameObject"] is OrderedDictionary rootDict
            && rootDict.Contains("m_FileID")
            && rootDict.Contains("m_PathID"))
        {
            int fileId = Convert.ToInt32(rootDict["m_FileID"], CultureInfo.InvariantCulture);
            long pathId = Convert.ToInt64(rootDict["m_PathID"], CultureInfo.InvariantCulture);
            if (pathId != 0 && ctx.PrefabAsset.assetsFile != null)
            {
                string? targetSf = ResolveExternalSerializedFileName(ctx.PrefabAsset.assetsFile, fileId);
                var goItem = ctx.ResolveScene3DAssetItem(targetSf, pathId, ClassIDType.GameObject, ctx.AssetItem.Name);
                if (goItem != null)
                {
                    return goItem.Asset as GameObject ?? ctx.ResolveAssetForPreview(goItem) as GameObject;
                }
            }
        }

        return null;
    }

    private static List<RawPrefabMeshPart> CollectRenderableMeshParts(
        Prefab3DPreviewPrepareContext ctx,
        GameObject rootGo,
        List<GameObject> gameObjects,
        CancellationToken token)
    {
        var worldMatrixCache = new Dictionary<Transform, System.Numerics.Matrix4x4>();
        var visitingScratch = new HashSet<Transform>();
        var rawParts = new List<RawPrefabMeshPart>();

        for (int g = 0; g < gameObjects.Count; g++)
        {
            token.ThrowIfCancellationRequested();
            var go = gameObjects[g];
            SceneGlbExportService.EnsureGameObjectComponentsLinked(go);

            Mesh? partMesh = null;
            Renderer? partRenderer = null;

            if (go.m_SkinnedMeshRenderer != null)
            {
                partRenderer = go.m_SkinnedMeshRenderer;
                partMesh = ResolveMeshPtrForPrefabPreview(ctx, go.m_SkinnedMeshRenderer, go.m_SkinnedMeshRenderer.m_Mesh);
            }

            if (partMesh == null && go.m_MeshRenderer != null && go.m_MeshFilter != null)
            {
                partRenderer = go.m_MeshRenderer;
                partMesh = ResolveMeshPtrForPrefabPreview(ctx, go.m_MeshFilter, go.m_MeshFilter.m_Mesh);
            }

            if (partMesh == null || partRenderer == null)
            {
                continue;
            }

            partMesh.EnsureProcessed();
            if (partMesh.m_Vertices == null || partMesh.m_Vertices.Length == 0)
            {
                continue;
            }

            System.Numerics.Matrix4x4 worldRh = go.m_Transform != null
                ? Scene3DSceneBuilder.ConvertLeftHandedMatrixToRightHanded(
                    Scene3DSceneBuilder.ResolveWorldMatrix(go.m_Transform, worldMatrixCache, visitingScratch))
                : System.Numerics.Matrix4x4.Identity;

            rawParts.Add(new RawPrefabMeshPart(go, partMesh, partRenderer, worldRh, IsGameObjectActiveInSubtree(go, rootGo)));
        }

        return rawParts;
    }

    private static Prefab3DPreviewPrepareResult BuildRenderablePrefabResult(
        Prefab3DPreviewPrepareContext ctx,
        GameObject rootGo,
        int gameObjectCount,
        int componentCount,
        List<RawPrefabMeshPart> rawParts,
        CancellationToken token)
    {
        bool anyActive = rawParts.Any(static p => p.IsActive);
        var chosenParts = anyActive ? rawParts.Where(static p => p.IsActive).ToList() : rawParts;

        var unifiedParts = new List<UnifiedMeshPartInput>(chosenParts.Count);
        var allSurfaces = new List<Scene3DResolvedSurface>();

        foreach (var part in chosenParts)
        {
            token.ThrowIfCancellationRequested();
            var partSurfaces = ResolveSubMeshSurfacesForPart(ctx, part);
            allSurfaces.AddRange(partSurfaces);
            unifiedParts.Add(new UnifiedMeshPartInput
            {
                Mesh = part.Mesh,
                WorldMatrix = part.WorldMatrix,
                Name = !string.IsNullOrWhiteSpace(part.GameObject.m_Name)
                    ? part.GameObject.m_Name
                    : (part.Mesh.m_Name ?? ctx.AssetItem.Name),
                SourceFileName = part.GameObject.assetsFile?.fileName ?? string.Empty,
                GameObjectPathId = part.GameObject.m_PathID,
                SubMeshSurfaces = partSurfaces
            });
        }

        string title = !string.IsNullOrWhiteSpace(rootGo.m_Name) ? rootGo.m_Name : ctx.AssetItem.Name;
        var snapshot = UnifiedSingleAssetSceneBuilder.BuildMeshOrGroupSnapshot(unifiedParts, title);
        bool isPrefab = ctx.PrefabAsset != null;
        string overlayInfo = ctx.IncludeInfo
            ? (isPrefab && ctx.PrefabAsset != null
                ? PreviewSessionViewModel.TruncatePreviewText(ctx.FbxHeader + ctx.FormatPrefabCore(ctx.PrefabAsset, token))
                : BuildGameObject3DPreviewInfo(rootGo, gameObjectCount, componentCount, unifiedParts.Count))
            : string.Empty;

        return new Prefab3DPreviewPrepareResult(
            HandledByUiOrParticle: false,
            HasRenderableMeshes: true,
            Title: title,
            PrimaryMesh: unifiedParts[0].Mesh,
            Snapshot: snapshot,
            AllSurfaces: allSurfaces,
            UnifiedPartCount: unifiedParts.Count,
            OverlayInfo: overlayInfo,
            FallbackText: null,
            FallbackStatusMessage: string.Empty);
    }

    private static List<Scene3DResolvedSurface> ResolveSubMeshSurfacesForPart(
        Prefab3DPreviewPrepareContext ctx,
        RawPrefabMeshPart part)
    {
        int subCount = Math.Max(1, part.Mesh.m_SubMeshes?.Length ?? 0);
        var partSurfaces = new List<Scene3DResolvedSurface>(subCount);
        var nameHint = part.GameObject.m_Name ?? part.Mesh.m_Name;

        var mats = part.Renderer.m_Materials;
        bool anyDirectMat = false;
        if (mats != null && mats.Length > 0)
        {
            for (int s = 0; s < subCount; s++)
            {
                var matPtr = mats[Math.Clamp(s, 0, mats.Length - 1)];
                Material? mat = null;
                if (matPtr != null && !matPtr.IsNull && (!matPtr.TryGet(out mat) || mat == null))
                {
                    var matHandle = ctx.FindMaterialHandleForPPtr(part.Renderer, matPtr);
                    if (matHandle != null)
                    {
                        mat = ctx.ResolveSemanticRelationHandleForPreview(matHandle) as Material;
                    }
                }

                if (mat != null)
                {
                    anyDirectMat = true;
                    partSurfaces.Add(ctx.ResolveUnifiedPbrSurfaceForMaterial(mat, ctx.CacheFolder, ctx.CacheSignature, nameHint));
                }
                else
                {
                    partSurfaces.Add(FallbackSurface);
                }
            }
        }

        if (!anyDirectMat)
        {
            partSurfaces.Clear();
            string? rendererId = part.Renderer.assetsFile != null
                ? AssetHandle.BuildUniqueID(part.Renderer.assetsFile, part.Renderer.m_PathID)
                : null;
            var resolvedSlots = ctx.TryLoadResolvedMeshMaterialsForPreview(part.Mesh, rendererId);
            if (resolvedSlots.Count > 0)
            {
                var bySub = new Dictionary<int, ResolvedMeshSubMeshMaterial>(resolvedSlots.Count);
                foreach (var slot in resolvedSlots)
                {
                    if (slot.SubMeshIndex >= 0 && !bySub.ContainsKey(slot.SubMeshIndex))
                    {
                        bySub[slot.SubMeshIndex] = slot;
                    }
                }

                for (int s = 0; s < subCount; s++)
                {
                    partSurfaces.Add(bySub.TryGetValue(s, out var resolved)
                        ? ctx.BuildUnifiedPbrSurfaceFromResolvedSlot(resolved, ctx.CacheFolder, ctx.CacheSignature, nameHint)
                        : FallbackSurface);
                }
            }
            else
            {
                for (int s = 0; s < subCount; s++)
                {
                    partSurfaces.Add(FallbackSurface);
                }
            }
        }

        return partSurfaces;
    }

    private static bool IsGameObjectActiveInSubtree(GameObject go, GameObject rootGo)
    {
        if (!go.m_IsActive)
        {
            return false;
        }

        var cur = go.m_Transform;
        int guard = 0;
        while (cur != null && guard++ < 128)
        {
            if (cur.m_GameObject.TryGet(out var parentGo) && parentGo != null)
            {
                if (!parentGo.m_IsActive)
                {
                    return false;
                }

                if (ReferenceEquals(parentGo, rootGo))
                {
                    break;
                }
            }

            if (cur.m_Father == null || cur.m_Father.IsNull || !cur.m_Father.TryGet(out var parentTr) || parentTr == null)
            {
                break;
            }

            cur = parentTr;
        }

        return true;
    }

    private static Mesh? ResolveMeshPtrForPrefabPreview(
        Prefab3DPreviewPrepareContext ctx,
        Object owner,
        PPtr<Mesh>? meshPtr)
    {
        if (meshPtr == null || meshPtr.IsNull)
        {
            return null;
        }

        if (meshPtr.TryGet(out var directMesh) && directMesh != null)
        {
            return directMesh;
        }

        if (owner.assetsFile == null)
        {
            return null;
        }

        string? sfName = ResolveExternalSerializedFileName(owner.assetsFile, meshPtr.m_FileID);
        var meshItem = ctx.ResolveScene3DAssetItem(sfName, meshPtr.m_PathID, ClassIDType.Mesh, null);
        return meshItem != null
            ? (meshItem.Asset as Mesh ?? ctx.ResolveAssetForPreview(meshItem) as Mesh)
            : null;
    }

    private static string? ResolveExternalSerializedFileName(SerializedFile assetsFile, int fileId)
    {
        if (fileId == 0)
        {
            return assetsFile.fileName;
        }

        return fileId > 0 && assetsFile.m_Externals != null && fileId - 1 < assetsFile.m_Externals.Count
            ? assetsFile.m_Externals[fileId - 1]?.fileName
            : null;
    }
}

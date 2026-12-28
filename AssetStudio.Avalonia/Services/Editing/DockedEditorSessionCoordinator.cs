#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.ViewModels;
using AssetStudio.Editing;
using SkiaSharp;

namespace AssetStudio.Avalonia.Services.Editing;

public sealed record MaterialTextureResolutionContext(
    AssetsManager AssetsManager,
    Func<string?, string?> TryResolveExistingPath,
    Func<AssetHandle, string?> ResolveLazyHandleSourcePath,
    Func<string, string?> ResolveSceneDependencyDiskPath,
    Func<SerializedFile, AssetStudio.Object[]> SnapshotObjects,
    Func<Texture2D, int, TexturePreviewImageResult?> LoadTexturePreviewThumbnail,
    Func<string, int, TexturePreviewImageResult?> TryLoadCachedTexturePreviewThumbnailByAssetId,
    int MaxCachedPreviewTextureDimension);

public sealed record ResolvedScene3DTransformTarget(
    string ObjectName,
    long GoPathId,
    long TrPathId,
    System.Numerics.Vector3 InitPos,
    System.Numerics.Quaternion InitRot,
    System.Numerics.Vector3 InitScale,
    bool IsActive,
    int Layer,
    System.Numerics.Matrix4x4 ParentWorldLH);

public sealed record ClosedMeshSessionResult(
    MeshEditorViewModel? ClosedVm,
    AssetItem? ItemToRestore,
    Mesh? MeshToRestore,
    bool ShouldRestoreLivePreview);

public sealed record ClosedTexture2DSessionResult(
    Texture2DEditorViewModel? ClosedVm,
    bool ShouldRestoreLivePreview);

public sealed record ClosedTransformSessionResult(
    SceneTransformEditorViewModel? ClosedVm,
    bool ShouldRestoreLivePreview);

public sealed class DockedEditorSessionCoordinator : IDisposable
{
    public const int MaterialEditorThumbnailMaxDimension = 72;
    public const int MaterialEditorMaxHydratedPickerChoices = 40;
    public const int MaterialEditorLiveTextureMaxDimension = 1024;
    public const int MaterialEditorMaxLiveTextureCacheEntries = 16;

    private static readonly string[] LivePreviewBaseColorSlotNames =
    {
        "_BaseMap", "_BaseColorMap", "_MainTex", "_UnlitColorMap", "_BaseColorMap0",
        "_AlbedoMap", "_Albedo", "_BaseColorTexture", "_Diffuse", "_DiffuseMap",
        "_DiffuseTex", "_MainTexture", "_BaseColorTex", "_AlbedoTex", "_Texture"
    };

    private static readonly string[] LivePreviewNormalSlotNames =
    {
        "_BumpMap", "_NormalMap", "_NormalTex", "_Normal", "_DetailNormalMap"
    };

    private static readonly string[] LivePreviewMaskSlotNames =
    {
        "_MaskMap", "_MetallicGlossMap", "_SpecGlossMap", "_MetallicMap", "_RoughnessMap", "_ORMMap", "_MRAOMap"
    };

    private static readonly string[] LivePreviewEmissionSlotNames =
    {
        "_EmissionMap", "_EmissiveColorMap", "_EmissiveMap", "_EmissiveTex"
    };

    private readonly object _ctsLock = new();
    private readonly object _liveTextureDecodeLock = new();
    private CancellationTokenSource? _materialThumbCts;
    private CancellationTokenSource? _materialTextureChoicesCts;
    private CancellationTokenSource? _texture2DPreviewCts;
    private readonly Dictionary<string, MaterialLiveTexturePayload?> _liveTexturePayloadCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _liveTextureDecodeInFlight = new(StringComparer.OrdinalIgnoreCase);

    private Action? _observeDockedEditorState;
    private Func<Scene3DAssetEditState>? _dockedAssetCapture;
    private Action<Scene3DAssetEditState>? _dockedAssetApply;
    private Func<bool>? _dockedAssetLivePreviewEnabled;
    private bool _disposed;

    public MaterialEditorViewModel? ActiveMaterialEditorVm { get; private set; }
    public AssetItem? ActiveMaterialEditorItem { get; private set; }
    public Material? ActiveMaterialEditorMaterial { get; private set; }
    public string? ActiveMaterialEditorSourcePath { get; private set; }
    public string? ActiveMaterialEditorSerializedEntryName { get; private set; }
    public string? ActiveMaterialEditorDisplayName { get; private set; }

    public MonoBehaviourEditorViewModel? ActiveMonoBehaviourEditorVm { get; private set; }
    public AssetItem? ActiveMonoBehaviourEditorItem { get; private set; }
    public string? ActiveMonoBehaviourEditorSourcePath { get; private set; }
    public string? ActiveMonoBehaviourEditorSerializedEntryName { get; private set; }
    public TypeTree? ActiveMonoBehaviourExternalTypeTree { get; private set; }

    public Texture2DEditorViewModel? ActiveTexture2DEditorVm { get; private set; }
    public AssetItem? ActiveTexture2DEditorItem { get; private set; }
    public Texture2D? ActiveTexture2DEditorTexture { get; private set; }
    public string? ActiveTexture2DEditorSourcePath { get; private set; }
    public string? ActiveTexture2DEditorSerializedEntryName { get; private set; }
    public bool Texture2DLivePreviewApplied { get; set; }

    public IReadOnlyList<Scene3DResolvedSurface>? LastPreviewMeshUnifiedSurfaces { get; set; }
    public MeshEditorViewModel? ActiveMeshEditorVm { get; private set; }
    public AssetItem? ActiveMeshEditorItem { get; private set; }
    public Mesh? ActiveMeshEditorMesh { get; private set; }
    public string? ActiveMeshEditorSourcePath { get; private set; }
    public string? ActiveMeshEditorSerializedEntryName { get; private set; }
    public IReadOnlyList<Scene3DResolvedSurface>? ActiveMeshEditorOriginalSurfaces { get; private set; }
    public bool MeshLivePreviewApplied { get; set; }

    public SceneTransformEditorViewModel? ActiveTransformEditorVm { get; private set; }
    public string? ActiveTransformEditorSourcePath { get; private set; }
    public string? ActiveTransformEditorSerializedEntryName { get; private set; }
    public bool TransformLivePreviewApplied { get; set; }
    public Scene3DGizmoMode PreferredGizmoMode { get; set; } = Scene3DGizmoMode.Translate;
    public Scene3DGizmoSpace PreferredGizmoSpace { get; set; } = Scene3DGizmoSpace.World;

    public UndoRedoHistory? DockedEditorHistory { get; private set; }
    public object? DockedEditorHistoryOwner { get; private set; }
    public Scene3DAssetSessionEdit? ActiveAssetSessionEdit { get; set; }
    public int Scene3DMaterialEditRequestVersion { get; set; }

    public MaterialEditorViewModel CreateAndBeginMaterialSession(
        AssetItem item,
        Material resolvedMaterial,
        SerializedFile? sourceFile,
        string sourcePath,
        string? serializedEntryName,
        string materialDisplayName,
        MaterialTextureResolutionContext context)
    {
        var assignedTextures = CollectAssignedTextureChoicesFast(resolvedMaterial, sourceFile, serializedEntryName, context);
        var editorVm = new MaterialEditorViewModel(resolvedMaterial, assignedTextures, materialDisplayName) { IsDockedMode = true };
        BeginMaterialSession(editorVm, item, resolvedMaterial, sourcePath, serializedEntryName, materialDisplayName);
        return editorVm;
    }

    public static bool ShouldOpenFallbackMaterialPreview(
        bool isSceneModeActive,
        bool isGlPreviewVisible,
        bool isMaterialPbrModeActive,
        PreviewSurfaceKind activeKind,
        bool isShaderPreviewActive,
        bool isSameActiveAsset,
        int[] materialVersion)
    {
        if (isSceneModeActive) return false;
        bool keepActiveMesh3DPreview = isGlPreviewVisible
            && activeKind is PreviewSurfaceKind.Mesh3D or PreviewSurfaceKind.Avatar or PreviewSurfaceKind.Animation3D or PreviewSurfaceKind.Prefab;
        if (keepActiveMesh3DPreview) return false;

        return activeKind != PreviewSurfaceKind.Material
            || isShaderPreviewActive
            || !isMaterialPbrModeActive
            || !isSameActiveAsset
            || ShaderPreviewService.UsesShaderPreview(materialVersion);
    }

    public void BeginMaterialSession(
        MaterialEditorViewModel editorVm,
        AssetItem item,
        Material resolvedMaterial,
        string sourcePath,
        string? serializedEntryName,
        string materialDisplayName)
    {
        ActiveMaterialEditorVm = editorVm;
        ActiveMaterialEditorItem = item;
        ActiveMaterialEditorMaterial = resolvedMaterial;
        ActiveMaterialEditorSourcePath = sourcePath;
        ActiveMaterialEditorSerializedEntryName = serializedEntryName;
        ActiveMaterialEditorDisplayName = materialDisplayName;
    }

    public MaterialEditorViewModel? CloseMaterialSession()
    {
        CancelAndDispose(ref _materialTextureChoicesCts);
        CancelAndDispose(ref _materialThumbCts);

        var closingVm = ActiveMaterialEditorVm;
        ActiveMaterialEditorVm = null;
        ActiveMaterialEditorItem = null;
        ActiveMaterialEditorMaterial = null;
        ActiveMaterialEditorSourcePath = null;
        ActiveMaterialEditorSerializedEntryName = null;
        ActiveMaterialEditorDisplayName = null;
        _liveTexturePayloadCache.Clear();
        lock (_liveTextureDecodeLock)
        {
            _liveTextureDecodeInFlight.Clear();
        }
        return closingVm;
    }

    public MonoBehaviourEditorViewModel CreateAndBeginMonoBehaviourSession(
        AssetItem item,
        string scriptTitle,
        TypeTree typeTree,
        System.Collections.Specialized.OrderedDictionary parsedValues,
        string sourcePath,
        string? serializedEntryName,
        TypeTree? externalTypeTreeForBatch)
    {
        var editorVm = new MonoBehaviourEditorViewModel(item.Name, scriptTitle, item.PathID, typeTree, parsedValues) { IsDockedMode = true };
        BeginMonoBehaviourSession(editorVm, item, sourcePath, serializedEntryName, externalTypeTreeForBatch);
        return editorVm;
    }

    public void BeginMonoBehaviourSession(
        MonoBehaviourEditorViewModel editorVm,
        AssetItem item,
        string sourcePath,
        string? serializedEntryName,
        TypeTree? externalTypeTreeForBatch)
    {
        ActiveMonoBehaviourEditorVm = editorVm;
        ActiveMonoBehaviourEditorItem = item;
        ActiveMonoBehaviourEditorSourcePath = sourcePath;
        ActiveMonoBehaviourEditorSerializedEntryName = serializedEntryName;
        ActiveMonoBehaviourExternalTypeTree = externalTypeTreeForBatch;
    }

    public MonoBehaviourEditorViewModel? CloseMonoBehaviourSession()
    {
        var closingVm = ActiveMonoBehaviourEditorVm;
        ActiveMonoBehaviourEditorVm = null;
        ActiveMonoBehaviourEditorItem = null;
        ActiveMonoBehaviourEditorSourcePath = null;
        ActiveMonoBehaviourEditorSerializedEntryName = null;
        ActiveMonoBehaviourExternalTypeTree = null;
        return closingVm;
    }

    public Texture2DEditorViewModel CreateAndBeginTexture2DSession(
        AssetItem item,
        Texture2D? resolvedTexture,
        string sourcePath,
        string? serializedEntryName)
    {
        var editorVm = resolvedTexture != null
            ? new Texture2DEditorViewModel(resolvedTexture, originalThumbnailPngBytes: null, isDockedMode: true)
            : new Texture2DEditorViewModel(item.Name, item.PathID, 0, 0, "Unknown", originalThumbnailPngBytes: null, isDockedMode: true);
        BeginTexture2DSession(editorVm, item, resolvedTexture, sourcePath, serializedEntryName);
        return editorVm;
    }

    public void BeginTexture2DSession(
        Texture2DEditorViewModel editorVm,
        AssetItem item,
        Texture2D? resolvedTexture,
        string sourcePath,
        string? serializedEntryName)
    {
        ActiveTexture2DEditorVm = editorVm;
        ActiveTexture2DEditorItem = item;
        ActiveTexture2DEditorTexture = resolvedTexture;
        ActiveTexture2DEditorSourcePath = sourcePath;
        ActiveTexture2DEditorSerializedEntryName = serializedEntryName;
        Texture2DLivePreviewApplied = false;
    }

    public void StartTexture2DOriginalThumbnailHydration(
        Texture2D resolvedTexture,
        Texture2DEditorViewModel editorVm,
        Func<Texture2D, int, TexturePreviewImageResult?> loadPreviewThumbnail,
        Action<Action> dispatchToUi)
    {
        var token = ReplaceCts(ref _texture2DPreviewCts);

        var hydrationTask = Task.Run(() =>
        {
            try
            {
                if (token.IsCancellationRequested)
                {
                    return;
                }

                using var thumb = loadPreviewThumbnail(resolvedTexture, 144);
                byte[]? png = thumb?.Image != null
                    ? ImageThumbnailHelper.EncodeDownscaledPng(thumb.Image, 112)
                    : null;
                if (png is { Length: > 0 } && !token.IsCancellationRequested)
                {
                    dispatchToUi(() =>
                    {
                        if (!token.IsCancellationRequested && ReferenceEquals(ActiveTexture2DEditorVm, editorVm))
                        {
                            editorVm.SetOriginalThumbnail(png);
                        }
                    });
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                Logger.Warning($"Texture2D original thumbnail hydration failed: {ex.Message}");
            }
        }, CancellationToken.None);
        AsyncTaskObserver.Observe(hydrationTask, "texture2d-editor-thumbnail-hydration");
    }

    public ClosedTexture2DSessionResult CloseTexture2DSession(bool restoreLivePreview, bool hasCurrentPreviewTexture)
    {
        CancelAndDispose(ref _texture2DPreviewCts);

        var closingVm = ActiveTexture2DEditorVm;
        bool shouldRestore = restoreLivePreview && Texture2DLivePreviewApplied && hasCurrentPreviewTexture;
        ActiveTexture2DEditorVm = null;
        Texture2DLivePreviewApplied = false;
        ActiveTexture2DEditorItem = null;
        ActiveTexture2DEditorTexture = null;
        ActiveTexture2DEditorSourcePath = null;
        ActiveTexture2DEditorSerializedEntryName = null;

        return new ClosedTexture2DSessionResult(closingVm, shouldRestore);
    }

    public MeshEditorViewModel CreateAndBeginMeshSession(
        AssetItem item,
        Mesh? resolvedMesh,
        string sourcePath,
        string? serializedEntryName)
    {
        resolvedMesh?.EnsureProcessed();
        var editorVm = resolvedMesh != null
            ? new MeshEditorViewModel(resolvedMesh, isDockedMode: true)
            : new MeshEditorViewModel(item.Name, item.PathID, 0, 0, 0, isDockedMode: true);
        BeginMeshSession(editorVm, item, resolvedMesh, sourcePath, serializedEntryName);
        return editorVm;
    }

    public void BeginMeshSession(
        MeshEditorViewModel editorVm,
        AssetItem item,
        Mesh? resolvedMesh,
        string sourcePath,
        string? serializedEntryName)
    {
        ActiveMeshEditorVm = editorVm;
        ActiveMeshEditorItem = item;
        ActiveMeshEditorMesh = resolvedMesh;
        ActiveMeshEditorSourcePath = sourcePath;
        ActiveMeshEditorSerializedEntryName = serializedEntryName;
        ActiveMeshEditorOriginalSurfaces = LastPreviewMeshUnifiedSurfaces;
        MeshLivePreviewApplied = false;
    }

    public ClosedMeshSessionResult CloseMeshSession(bool restoreLivePreview)
    {
        var closingVm = ActiveMeshEditorVm;
        var itemToRestore = ActiveMeshEditorItem;
        var meshToRestore = ActiveMeshEditorMesh;
        bool shouldRestore = restoreLivePreview && MeshLivePreviewApplied && itemToRestore != null && meshToRestore != null;

        ActiveMeshEditorVm = null;
        MeshLivePreviewApplied = false;
        ActiveMeshEditorItem = null;
        ActiveMeshEditorMesh = null;
        ActiveMeshEditorSourcePath = null;
        ActiveMeshEditorSerializedEntryName = null;
        ActiveMeshEditorOriginalSurfaces = null;

        return new ClosedMeshSessionResult(closingVm, itemToRestore, meshToRestore, shouldRestore);
    }

    public SceneTransformEditorViewModel CreateAndBeginTransformSession(
        string objectName,
        string sourceFileName,
        long gameObjectPathId,
        long transformPathId,
        System.Numerics.Vector3 initialLocalPos,
        System.Numerics.Quaternion initialLocalRot,
        System.Numerics.Vector3 initialLocalScale,
        bool initialIsActive,
        int initialLayer,
        System.Numerics.Matrix4x4 parentWorldMatrixLH,
        string sourcePath,
        string? serializedEntryName)
    {
        var vm = new SceneTransformEditorViewModel(
            objectName, sourceFileName, gameObjectPathId, transformPathId,
            initialLocalPos, initialLocalRot, initialLocalScale, initialIsActive, initialLayer, parentWorldMatrixLH)
        {
            GizmoMode = PreferredGizmoMode,
            GizmoSpace = PreferredGizmoSpace
        };
        BeginTransformSession(vm, sourcePath, serializedEntryName);
        return vm;
    }

    public bool TryGetLiveTexturePreviewReplacementPath(
        Texture2DEditorViewModel vm,
        out string filePath,
        out bool shouldRestoreOriginal)
    {
        shouldRestoreOriginal = false;
        if (!vm.LivePreviewEnabled || !vm.HasReplacementImage
            || string.IsNullOrWhiteSpace(vm.ReplacementFilePath)
            || !File.Exists(vm.ReplacementFilePath))
        {
            filePath = string.Empty;
            if (Texture2DLivePreviewApplied)
            {
                Texture2DLivePreviewApplied = false;
                shouldRestoreOriginal = true;
            }
            return false;
        }

        filePath = vm.ReplacementFilePath;
        return true;
    }

    public bool TryTakeMeshLivePreviewRestoreTarget(
        MeshEditorViewModel vm,
        out AssetItem? itemToRestore,
        out Mesh? meshToRestore)
    {
        itemToRestore = null;
        meshToRestore = null;
        if (vm.LivePreviewEnabled && vm.ReplacementSpec != null)
        {
            return false;
        }

        if (MeshLivePreviewApplied && ActiveMeshEditorItem is { } item && ActiveMeshEditorMesh is { } mesh)
        {
            MeshLivePreviewApplied = false;
            itemToRestore = item;
            meshToRestore = mesh;
        }
        return true;
    }

    public bool TryClearTransformLivePreviewFlagIfDisabled(SceneTransformEditorViewModel vm, out bool shouldClearOverrides)
    {
        shouldClearOverrides = false;
        if (vm.LivePreviewEnabled)
        {
            return false;
        }

        if (TransformLivePreviewApplied)
        {
            TransformLivePreviewApplied = false;
            shouldClearOverrides = true;
        }
        return true;
    }

    public static bool ShouldNotifyInitialMaterialLivePreview(
        Scene3DMaterialSessionEdit? sessionEdit,
        MaterialEditorViewModel editorVm,
        out bool suppressSessionCommit)
    {
        if (sessionEdit != null)
        {
            suppressSessionCommit = true;
            return sessionEdit.IsModified || editorVm.PendingChangeCount > 0;
        }

        suppressSessionCommit = false;
        return editorVm.PendingChangeCount > 0;
    }

    public static SKBitmap? TryDecodeReplacementBitmap(string filePath)
    {
        try
        {
            var decoded = SKBitmap.Decode(filePath);
            if (decoded == null || decoded.Width <= 0 || decoded.Height <= 0)
            {
                decoded?.Dispose();
                return null;
            }
            return decoded;
        }
        catch (Exception ex)
        {
            Logger.Warning($"Docked Texture2D live preview decode failed: {ex.Message}");
            return null;
        }
    }

    public void ApplyGizmoTransform(System.Numerics.Vector3 localPos, System.Numerics.Quaternion localRot, System.Numerics.Vector3 localScale)
        => ActiveTransformEditorVm?.ApplyFromGizmo(localPos, localRot, localScale);

    public void SetGizmoMode(Scene3DGizmoMode mode)
    {
        if (ActiveTransformEditorVm is { } vm) vm.GizmoMode = mode;
    }

    public void ToggleGizmoSpace()
        => ActiveTransformEditorVm?.ToggleGizmoSpaceCommand.Execute();

    public void SetGizmoSpace(Scene3DGizmoSpace space)
    {
        PreferredGizmoSpace = space;
        if (ActiveTransformEditorVm is { } vm) vm.GizmoSpace = space;
    }

    public void BeginTransformSession(
        SceneTransformEditorViewModel vm,
        string sourcePath,
        string? serializedEntryName)
    {
        ActiveTransformEditorVm = vm;
        ActiveTransformEditorSourcePath = sourcePath;
        ActiveTransformEditorSerializedEntryName = serializedEntryName;
        TransformLivePreviewApplied = false;
    }

    public ClosedTransformSessionResult CloseTransformSession(bool restoreLivePreview)
    {
        var closingVm = ActiveTransformEditorVm;
        if (closingVm != null)
        {
            PreferredGizmoMode = closingVm.GizmoMode;
            PreferredGizmoSpace = closingVm.GizmoSpace;
            ActiveTransformEditorVm = null;
        }

        bool shouldRestore = restoreLivePreview && TransformLivePreviewApplied;
        TransformLivePreviewApplied = false;
        ActiveTransformEditorSourcePath = null;
        ActiveTransformEditorSerializedEntryName = null;

        return new ClosedTransformSessionResult(closingVm, shouldRestore);
    }

    public UndoRedoHistory? ResolveActiveHistory(bool isScene3DSessionEditingActive, UndoRedoHistory scene3DSessionHistory)
        => isScene3DSessionEditingActive ? scene3DSessionHistory : DockedEditorHistory;

    public void StartDockedEditorHistory<TState>(
        object owner,
        bool isScene3DSessionEditingActive,
        string description,
        Func<TState> capture,
        Func<TState, TState, bool> equals,
        Action<TState> apply)
    {
        if (isScene3DSessionEditingActive)
        {
            DockedEditorHistory = null;
            DockedEditorHistoryOwner = owner;
            _observeDockedEditorState = null;
            return;
        }

        var history = new UndoRedoHistory();
        var tracker = new SnapshotUndoTracker<TState>(history, description, capture(), equals, apply);
        DockedEditorHistory = history;
        DockedEditorHistoryOwner = owner;
        _observeDockedEditorState = () => tracker.Observe(capture());
    }

    public bool StopDockedEditorHistory(object? owner)
    {
        if (owner != null && !ReferenceEquals(owner, DockedEditorHistoryOwner))
        {
            return false;
        }

        DockedEditorHistory = null;
        DockedEditorHistoryOwner = null;
        _observeDockedEditorState = null;
        return true;
    }

    public void StartMaterialEditorHistory(
        MaterialEditorViewModel vm,
        bool isScene3DSessionEditingActive,
        bool hasMaterialSessionEdit,
        Action<Scene3DMaterialEditState> applyState)
    {
        if (hasMaterialSessionEdit)
        {
            StartDockedEditorHistory<Scene3DMaterialEditState>(
                vm, isScene3DSessionEditingActive, string.Empty,
                static () => Scene3DMaterialEditState.Empty, static (_, _) => true, static _ => { });
            return;
        }

        StartDockedEditorHistory(
            vm,
            isScene3DSessionEditingActive,
            $"Material '{vm.MaterialName}'",
            () => new Scene3DMaterialEditState(vm.BuildEditSpec(), vm.GetPendingLocalTextureReplacements(), null),
            static (a, b) => a.IsEquivalentTo(b),
            applyState);
    }

    public void ObserveDockedEditorState(object owner)
    {
        if (ReferenceEquals(owner, DockedEditorHistoryOwner))
        {
            _observeDockedEditorState?.Invoke();
        }
    }

    public void StartAssetEditorHistory(
        Scene3DAssetEditKind kind,
        object vm,
        bool isScene3DSessionEditingActive,
        Scene3DSessionEditStore sessionEdits,
        AssetItem item,
        string sourcePath,
        string? serializedEntryName,
        object? context,
        string description,
        Func<Scene3DAssetEditState> capture,
        Action<Scene3DAssetEditState> apply,
        Func<bool> livePreviewEnabled,
        Action<Scene3DAssetEditState> applyWithSuppression)
    {
        ActiveAssetSessionEdit = null;
        _dockedAssetCapture = null;
        _dockedAssetApply = null;
        _dockedAssetLivePreviewEnabled = null;

        if (isScene3DSessionEditingActive && !string.IsNullOrWhiteSpace(sourcePath))
        {
            string keyFileName = serializedEntryName ?? item.SourceFile?.fileName ?? item.Handle?.SerializedFileName ?? string.Empty;
            var edit = sessionEdits.GetOrAddAsset(kind, item.Name, keyFileName, item.PathID, sourcePath, serializedEntryName, item, context);
            ActiveAssetSessionEdit = edit;
            _dockedAssetCapture = capture;
            _dockedAssetApply = apply;
            _dockedAssetLivePreviewEnabled = livePreviewEnabled;
            sessionEdits.BreakUndoMerge();
            if (edit.IsModified)
            {
                applyWithSuppression(edit.Current);
            }

            StartDockedEditorHistory<Scene3DAssetEditState>(
                vm,
                isScene3DSessionEditingActive: true,
                string.Empty,
                capture,
                static (_, _) => true,
                static _ => { });
            return;
        }

        StartDockedEditorHistory(
            vm,
            isScene3DSessionEditingActive: false,
            description,
            capture,
            static (a, b) => a.IsEquivalentTo(b),
            apply);
    }

    public void ApplyAssetStateToEditor(Scene3DAssetEditState state, Func<bool> getSuppressCommit, Action<bool> setSuppressCommit)
    {
        var apply = _dockedAssetApply;
        if (apply == null)
        {
            return;
        }

        bool previous = getSuppressCommit();
        setSuppressCommit(true);
        try
        {
            apply(state);
        }
        finally
        {
            setSuppressCommit(previous);
        }
    }

    public bool TryHandleScene3DSessionAssetChange(
        object vm,
        bool isScene3DSessionEditingActive,
        bool suppressScene3DSessionCommit,
        Scene3DSessionEditStore sessionEdits,
        out Scene3DAssetSessionEdit? changedEdit)
    {
        var edit = ActiveAssetSessionEdit;
        if (edit == null || !isScene3DSessionEditingActive || !ReferenceEquals(vm, DockedEditorHistoryOwner))
        {
            ObserveDockedEditorState(vm);
            changedEdit = null;
            return false;
        }

        if (!suppressScene3DSessionCommit && _dockedAssetCapture != null)
        {
            sessionEdits.CommitAssetState(edit, _dockedAssetCapture());
        }

        changedEdit = edit;
        return true;
    }

    public Scene3DAssetSessionEdit? CloseScene3DSessionAssetEditor(object vm)
    {
        var edit = ActiveAssetSessionEdit;
        if (ReferenceEquals(vm, DockedEditorHistoryOwner))
        {
            ActiveAssetSessionEdit = null;
            _dockedAssetCapture = null;
            _dockedAssetApply = null;
            _dockedAssetLivePreviewEnabled = null;
        }

        StopDockedEditorHistory(vm);
        return edit;
    }

    public Scene3DAssetSessionEdit? GetOwnedAssetSessionEdit(object vm)
        => ReferenceEquals(DockedEditorHistoryOwner, vm) ? ActiveAssetSessionEdit : null;

    public bool IsEditorShowingOriginalAsset(Scene3DAssetSessionEdit edit)
        => ReferenceEquals(ActiveAssetSessionEdit, edit)
            && _dockedAssetLivePreviewEnabled != null
            && !_dockedAssetLivePreviewEnabled();

    public void ClearAssetSessionReference(Scene3DAssetSessionEdit edit)
    {
        if (ReferenceEquals(ActiveAssetSessionEdit, edit))
        {
            ActiveAssetSessionEdit = null;
        }
    }

    public bool ShouldRetargetOpenMaterialEditor(
        Scene3DRenderItem? item,
        bool isScene3DSessionEditingActive,
        Scene3DMaterialSessionEdit? currentMaterialSessionEdit)
    {
        if (ActiveMaterialEditorVm == null
            || item == null
            || item.IsCollider
            || !isScene3DSessionEditingActive
            || (item.MaterialPathId == 0 && string.IsNullOrWhiteSpace(item.MaterialName)))
        {
            return false;
        }

        if (item.MaterialPathId != 0
            && currentMaterialSessionEdit != null
            && Scene3DEditKey.Create(item.MaterialSourceFileName, item.MaterialPathId) == currentMaterialSessionEdit.Key)
        {
            return false;
        }

        if (item.MaterialPathId != 0
            && ActiveMaterialEditorItem?.PathID == item.MaterialPathId
            && currentMaterialSessionEdit == null)
        {
            return false;
        }

        return true;
    }

    public string ComputeSelectedItemEditBadge(
        Scene3DRenderItem? item,
        bool isScene3DSessionEditingActive,
        Scene3DSessionEditStore sessionEdits,
        Scene3DPreviewSnapshot? snapshot)
    {
        if (item == null || !isScene3DSessionEditingActive)
        {
            return string.Empty;
        }

        bool pending = false;
        bool queued = false;
        void Inspect(Scene3DSessionEditEntry? entry)
        {
            if (entry == null)
            {
                return;
            }

            pending |= entry.IsPending;
            queued |= entry.IsQueued;
        }

        if (sessionEdits.TryGetTransform(Scene3DEditKey.Create(item.SourceFileName, item.GameObjectPathId), out var transform))
        {
            Inspect(transform);
        }
        if (item.MaterialPathId != 0 && sessionEdits.TryGetMaterial(Scene3DEditKey.Create(item.MaterialSourceFileName, item.MaterialPathId), out var material))
        {
            Inspect(material);
        }
        if (item.MeshPathId != 0 && sessionEdits.TryGetAsset(Scene3DAssetEditKind.Mesh, Scene3DEditKey.Create(item.MeshSourceFileName, item.MeshPathId), out var mesh))
        {
            Inspect(mesh);
        }
        if (snapshot != null
            && (uint)item.TextureIndex < (uint)snapshot.UniqueTextures.Count
            && Scene3DSceneBuilder.TrySplitAssetUniqueId(snapshot.UniqueTextures[item.TextureIndex].AssetUniqueId, out var texFile, out var texPathId)
            && sessionEdits.TryGetAsset(Scene3DAssetEditKind.Texture2D, Scene3DEditKey.Create(texFile, texPathId), out var texture))
        {
            Inspect(texture);
        }

        return pending ? "Edited" : queued ? "In Batch Queue" : string.Empty;
    }

    public static string DescribeMaterialSpecSummary(MaterialEditSpec spec)
    {
        int changes = 0;
        changes += spec.Colors?.Count ?? 0;
        changes += spec.Floats?.Count ?? 0;
        changes += spec.Ints?.Count ?? 0;
        changes += spec.Textures?.Count ?? 0;
        changes += spec.RemoveProperties?.Count ?? 0;
        changes += spec.AddValidKeywords?.Count ?? 0;
        changes += spec.RemoveValidKeywords?.Count ?? 0;
        if (spec.ShaderPPtr.HasValue) changes++;
        if (spec.CustomRenderQueue.HasValue) changes++;
        if (spec.EnableInstancingVariants.HasValue) changes++;
        if (spec.DoubleSidedGI.HasValue) changes++;
        return string.Create(CultureInfo.InvariantCulture, $"{changes} property/state change(s)");
    }

    public static string DescribeTransformSpecSummary(TransformEditSpec spec)
    {
        var parts = new List<string>(3);
        if (spec.LocalPosition.HasValue) parts.Add("Position");
        if (spec.LocalRotation.HasValue) parts.Add("Rotation");
        if (spec.LocalScale.HasValue) parts.Add("Scale");
        return parts.Count > 0 ? $"Transform ({string.Join(", ", parts)})" : "Transform";
    }

    public static string DescribeGameObjectSpecSummary(GameObjectEditSpec spec)
    {
        var parts = new List<string>(3);
        if (spec.IsActive.HasValue) parts.Add(spec.IsActive.Value ? "Active=True" : "Active=False");
        if (spec.Layer.HasValue) parts.Add(string.Create(CultureInfo.InvariantCulture, $"Layer={spec.Layer.Value}"));
        if (spec.Name != null) parts.Add($"Name='{spec.Name}'");
        return parts.Count > 0 ? $"GameObject ({string.Join(", ", parts)})" : "GameObject";
    }

    public MaterialLivePreviewOverride BuildMaterialLivePreviewOverride(
        MaterialEditorViewModel vm,
        MaterialTextureResolutionContext context,
        Func<bool> isShuttingDown,
        Action<Action> dispatchToUi,
        Action<MaterialEditorViewModel> onTextureDecoded)
    {
        var sourceMaterial = ActiveMaterialEditorMaterial;
        var sourceFile = sourceMaterial?.assetsFile ?? ActiveMaterialEditorItem?.SourceFile;
        var (colors, floats, texEnvs, keywords, renderQueue) = vm.BuildMergedLiveMaterialState(sourceFile);

        Dictionary<string, string>? tags = null;
        if (sourceMaterial?.stringTagMap is { Length: > 0 } rawTags)
        {
            tags = new Dictionary<string, string>(rawTags.Length, StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < rawTags.Length; i++)
            {
                if (!string.IsNullOrWhiteSpace(rawTags[i].Key))
                {
                    tags[rawTags[i].Key] = rawTags[i].Value ?? string.Empty;
                }
            }
        }

        string materialSourceFileName = ActiveMaterialEditorSerializedEntryName
            ?? sourceFile?.fileName
            ?? string.Empty;
        long materialPathId = ActiveMaterialEditorItem?.PathID ?? vm.PathId;
        string materialName = ActiveMaterialEditorDisplayName ?? vm.MaterialName;

        var shaderMeta = vm.Snapshot.ShaderMetadata;
        var preliminarySurface = MaterialPbrApproximationResolver.ResolveFromMergedProperties(
            materialName,
            vm.ShaderName,
            new Dictionary<string, Color>(colors, StringComparer.OrdinalIgnoreCase),
            new Dictionary<string, float>(floats, StringComparer.OrdinalIgnoreCase),
            new Dictionary<string, UnityTexEnv>(texEnvs, StringComparer.OrdinalIgnoreCase),
            new HashSet<string>(keywords, StringComparer.OrdinalIgnoreCase),
            tags ?? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
            renderQueue,
            shaderMetadata: shaderMeta);

        var (baseMode, baseTex) = ResolveLiveChannelTextureOverride(
            vm,
            sourceFile,
            preliminarySurface.BaseColorSlot?.PropertyName,
            LivePreviewBaseColorSlotNames,
            context,
            isShuttingDown,
            dispatchToUi,
            onTextureDecoded);
        var (normalMode, normalTex) = ResolveLiveChannelTextureOverride(
            vm,
            sourceFile,
            preliminarySurface.NormalSlot?.PropertyName,
            LivePreviewNormalSlotNames,
            context,
            isShuttingDown,
            dispatchToUi,
            onTextureDecoded);
        var (maskMode, maskTex) = ResolveLiveChannelTextureOverride(
            vm,
            sourceFile,
            preliminarySurface.MetallicRoughnessOrMaskSlot?.PropertyName,
            LivePreviewMaskSlotNames,
            context,
            isShuttingDown,
            dispatchToUi,
            onTextureDecoded);
        var (emissionMode, emissionTex) = ResolveLiveChannelTextureOverride(
            vm,
            sourceFile,
            preliminarySurface.EmissionSlot?.PropertyName,
            LivePreviewEmissionSlotNames,
            context,
            isShuttingDown,
            dispatchToUi,
            onTextureDecoded);

        var shaderTextureOverrides = new Dictionary<string, MaterialLiveTexturePayload?>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in vm.Textures)
        {
            var (mode, payload) = ResolveLiveTextureOverrideForRow(
                vm,
                sourceFile,
                row,
                context,
                isShuttingDown,
                dispatchToUi,
                onTextureDecoded);
            if (mode == LiveTextureOverrideMode.Replace || mode == LiveTextureOverrideMode.Clear)
            {
                shaderTextureOverrides[row.PropertyName] = mode == LiveTextureOverrideMode.Replace
                    ? payload
                    : null;
            }
        }

        return MaterialLivePreviewService.BuildFromMergedProperties(
            materialSourceFileName: materialSourceFileName,
            materialPathId: materialPathId,
            materialName: materialName,
            shaderName: vm.ShaderName,
            colors: colors,
            floats: floats,
            texEnvs: texEnvs,
            keywords: keywords,
            tags: tags,
            renderQueue: renderQueue,
            baseMode: baseMode,
            baseTexture: baseTex,
            normalMode: normalMode,
            normalTexture: normalTex,
            maskMode: maskMode,
            maskTexture: maskTex,
            emissionMode: emissionMode,
            emissionTexture: emissionTex,
            shaderMetadata: shaderMeta,
            shaderTextureOverrides: shaderTextureOverrides);
    }

    public IReadOnlyList<MaterialTextureChoice> CollectAssignedTextureChoicesFast(
        Material? material,
        SerializedFile? sourceFile,
        string? serializedEntryName,
        MaterialTextureResolutionContext context)
    {
        var choices = new List<MaterialTextureChoice>(8);
        var seen = new HashSet<(int FileId, long PathId)>();
        var texEnvs = material?.m_SavedProperties?.m_TexEnvs;
        if (texEnvs == null || texEnvs.Length == 0)
        {
            return choices;
        }

        var localCandidates = new List<string>(2);
        if (!string.IsNullOrWhiteSpace(sourceFile?.fileName))
        {
            localCandidates.Add(sourceFile.fileName);
        }
        if (!string.IsNullOrWhiteSpace(serializedEntryName)
            && !string.Equals(serializedEntryName, sourceFile?.fileName, StringComparison.OrdinalIgnoreCase))
        {
            localCandidates.Add(serializedEntryName);
        }

        for (int i = 0; i < texEnvs.Length; i++)
        {
            var pptr = texEnvs[i].Value?.m_Texture;
            if (pptr == null || pptr.m_PathID == 0)
            {
                continue;
            }

            int fId = pptr.m_FileID;
            long pId = pptr.m_PathID;
            if (!seen.Add((fId, pId)))
            {
                continue;
            }

            string? resolvedName = null;
            string? resolvedDiskPath = null;
            string? resolvedSfName = null;
            string? resolvedDims = null;

            try
            {
                if (pptr.TryGet(out var loadedTexObj) && loadedTexObj is Texture2D loadedTex)
                {
                    resolvedName = loadedTex.m_Name;
                    resolvedSfName = loadedTex.assetsFile?.fileName;
                    resolvedDiskPath = context.TryResolveExistingPath(loadedTex.assetsFile?.originalPath);
                    if (loadedTex.m_Width > 0 && loadedTex.m_Height > 0)
                    {
                        resolvedDims = string.Create(CultureInfo.InvariantCulture, $"{loadedTex.m_Width}×{loadedTex.m_Height}");
                    }
                }
            }
            catch
            {
            }

            if (string.IsNullOrWhiteSpace(resolvedName) || string.IsNullOrWhiteSpace(resolvedDiskPath))
            {
                var ext = sourceFile?.m_Externals != null && fId > 0 && fId - 1 < sourceFile.m_Externals.Count
                    ? sourceFile.m_Externals[fId - 1]
                    : null;
                IEnumerable<string> lookupNames = fId == 0
                    ? localCandidates
                    : (ext != null
                        ? ModdingCoordinator.EnumerateExternalCandidateFileNames(ext)
                        : Array.Empty<string>());

                foreach (var cand in lookupNames)
                {
                    resolvedSfName ??= cand;
                    if (context.AssetsManager.TryFindIndexedAssetForReference(
                        sourceFile?.originalPath,
                        ext?.pathName,
                        cand,
                        pId,
                        out _,
                        out _,
                        out var uniqueId,
                        out var origin))
                    {
                        var handle = !string.IsNullOrWhiteSpace(uniqueId)
                            ? context.AssetsManager.ProjectIndex.GetHandle(uniqueId)
                            : null;
                        if (handle != null && !string.IsNullOrWhiteSpace(handle.Name))
                        {
                            resolvedName ??= handle.Name;
                        }
                        if (!string.IsNullOrWhiteSpace(origin.SerializedFileName))
                        {
                            resolvedSfName = origin.SerializedFileName;
                        }
                        resolvedDiskPath ??= context.TryResolveExistingPath(origin.OriginalPath)
                            ?? (handle != null ? context.ResolveLazyHandleSourcePath(handle) : null);
                    }

                    resolvedDiskPath ??= context.ResolveSceneDependencyDiskPath(cand);
                    if (!string.IsNullOrWhiteSpace(resolvedName) && !string.IsNullOrWhiteSpace(resolvedDiskPath))
                    {
                        break;
                    }
                }
            }

            string displayName = !string.IsNullOrWhiteSpace(resolvedName)
                ? resolvedName.Trim()
                : string.Create(CultureInfo.InvariantCulture, $"Texture2D #{pId}");
            string? sourceLabel = !string.IsNullOrWhiteSpace(resolvedDiskPath)
                ? Path.GetFileName(resolvedDiskPath)
                : (!string.IsNullOrWhiteSpace(resolvedSfName) ? resolvedSfName.Trim() : null);

            choices.Add(new MaterialTextureChoice(
                DisplayName: displayName,
                FileId: fId,
                PathId: pId,
                SourceFileLabel: sourceLabel,
                SourceDiskPath: resolvedDiskPath,
                SerializedFileName: resolvedSfName,
                DimensionsText: resolvedDims));
        }

        return choices;
    }

    public IReadOnlyList<MaterialTextureChoice> CollectAvailableTextureChoicesForMaterial(
        Material? material,
        SerializedFile? sourceFile,
        string? serializedEntryName,
        MaterialTextureResolutionContext context,
        int maxChoices = 2000,
        CancellationToken cancellationToken = default)
    {
        var choices = new List<MaterialTextureChoice>();
        var choiceIndexByKey = new Dictionary<(int FileId, long PathId), int>();

        static string? BuildSourceLabel(string? diskPath, string? fallbackName)
        {
            if (!string.IsNullOrWhiteSpace(diskPath))
            {
                string fileOnly = Path.GetFileName(diskPath);
                if (!string.IsNullOrWhiteSpace(fileOnly))
                {
                    return fileOnly;
                }
            }

            return !string.IsNullOrWhiteSpace(fallbackName) ? fallbackName.Trim() : null;
        }

        void AddOrMergeTextureChoice(
            string? rawName,
            int fileId,
            long pathId,
            string? sourceFileLabel,
            string? sourceDiskPath,
            string? sfName,
            string? dimensionsText = null)
        {
            if (pathId == 0)
            {
                return;
            }

            var key = (fileId, pathId);
            string displayName = !string.IsNullOrWhiteSpace(rawName)
                ? rawName.Trim()
                : string.Create(CultureInfo.InvariantCulture, $"Texture2D #{pathId}");

            if (choiceIndexByKey.TryGetValue(key, out int existingIdx))
            {
                var existing = choices[existingIdx];
                bool upgradeName = existing.DisplayName.StartsWith("Texture2D #", StringComparison.Ordinal)
                    && !displayName.StartsWith("Texture2D #", StringComparison.Ordinal);
                choices[existingIdx] = existing with
                {
                    DisplayName = upgradeName ? displayName : existing.DisplayName,
                    SourceFileLabel = !string.IsNullOrWhiteSpace(existing.SourceFileLabel) ? existing.SourceFileLabel : sourceFileLabel,
                    SourceDiskPath = !string.IsNullOrWhiteSpace(existing.SourceDiskPath) ? existing.SourceDiskPath : sourceDiskPath,
                    SerializedFileName = !string.IsNullOrWhiteSpace(existing.SerializedFileName) ? existing.SerializedFileName : sfName,
                    DimensionsText = !string.IsNullOrWhiteSpace(existing.DimensionsText) ? existing.DimensionsText : dimensionsText
                };
                return;
            }

            choiceIndexByKey[key] = choices.Count;
            choices.Add(new MaterialTextureChoice(
                DisplayName: displayName,
                FileId: fileId,
                PathId: pathId,
                SourceFileLabel: sourceFileLabel,
                SourceDiskPath: sourceDiskPath,
                SerializedFileName: sfName,
                DimensionsText: dimensionsText));
        }

        void CollectFromFileAndCandidates(SerializedFile? file, IEnumerable<string> candidateNames, int fileId, string? externalPath = null)
        {
            string? resolvedDiskPath = context.TryResolveExistingPath(file?.originalPath);
            string? primarySfName = file?.fileName;
            var distinctNames = new List<string>(4);
            var seenNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            if (!string.IsNullOrWhiteSpace(file?.fileName) && seenNames.Add(file.fileName))
            {
                distinctNames.Add(file.fileName);
            }
            foreach (var name in candidateNames)
            {
                if (!string.IsNullOrWhiteSpace(name) && seenNames.Add(name))
                {
                    distinctNames.Add(name);
                    primarySfName ??= name;
                }
            }

            if (string.IsNullOrWhiteSpace(resolvedDiskPath))
            {
                for (int i = 0; i < distinctNames.Count; i++)
                {
                    resolvedDiskPath = context.ResolveSceneDependencyDiskPath(distinctNames[i]);
                    if (!string.IsNullOrWhiteSpace(resolvedDiskPath))
                    {
                        break;
                    }
                }
            }

            string? defaultSourceLabel = BuildSourceLabel(resolvedDiskPath, primarySfName);

            var fileObjects = file != null ? context.SnapshotObjects(file) : null;
            if (fileObjects is { Length: > 0 })
            {
                for (int i = 0; i < fileObjects.Length; i++)
                {
                    if (cancellationToken.IsCancellationRequested || choices.Count >= maxChoices)
                    {
                        return;
                    }
                    if (fileObjects[i] is Texture2D tex)
                    {
                        string? dims = tex.m_Width > 0 && tex.m_Height > 0
                            ? string.Create(CultureInfo.InvariantCulture, $"{tex.m_Width}×{tex.m_Height}")
                            : null;
                        AddOrMergeTextureChoice(
                            tex.m_Name,
                            fileId,
                            tex.m_PathID,
                            defaultSourceLabel,
                            resolvedDiskPath,
                            primarySfName,
                            dims);
                    }
                }
            }

            for (int i = 0; i < distinctNames.Count; i++)
            {
                if (cancellationToken.IsCancellationRequested || choices.Count >= maxChoices)
                {
                    return;
                }
                string indexName = distinctNames[i];
                string? ownerSourcePath = sourceFile?.originalPath ?? file?.originalPath;
                foreach (var handle in context.AssetsManager.ProjectIndex.GetHandlesForFile(indexName))
                {
                    if (cancellationToken.IsCancellationRequested || choices.Count >= maxChoices)
                    {
                        return;
                    }
                    if (handle.Type != ClassIDType.Texture2D)
                    {
                        continue;
                    }

                    string? handleDiskPath = context.ResolveLazyHandleSourcePath(handle) ?? resolvedDiskPath;
                    if (ownerSourcePath != null && !UnityPlayerScope.MatchesReference(ownerSourcePath, externalPath, handle.OriginalPath))
                    {
                        continue;
                    }
                    string? handleSfName = !string.IsNullOrWhiteSpace(handle.SerializedFileName)
                        ? handle.SerializedFileName
                        : primarySfName ?? indexName;
                    string? handleLabel = BuildSourceLabel(handleDiskPath, handleSfName) ?? defaultSourceLabel;

                    AddOrMergeTextureChoice(
                        handle.Name,
                        fileId,
                        handle.PathID,
                        handleLabel,
                        handleDiskPath,
                        handleSfName);
                }
            }
        }

        var localCandidates = new List<string>(2);
        if (!string.IsNullOrWhiteSpace(sourceFile?.fileName))
        {
            localCandidates.Add(sourceFile.fileName);
        }
        if (!string.IsNullOrWhiteSpace(serializedEntryName))
        {
            localCandidates.Add(serializedEntryName);
        }
        CollectFromFileAndCandidates(sourceFile, localCandidates, fileId: 0);

        if (sourceFile?.m_Externals != null && choices.Count < maxChoices)
        {
            for (int i = 0; i < sourceFile.m_Externals.Count; i++)
            {
                if (cancellationToken.IsCancellationRequested || choices.Count >= maxChoices)
                {
                    break;
                }
                var ext = sourceFile.m_Externals[i];
                if (ext == null)
                {
                    continue;
                }

                context.AssetsManager.TryFindSerializedFile(ext.fileName, ext.pathName, out var extFile);
                CollectFromFileAndCandidates(extFile, ModdingCoordinator.EnumerateExternalCandidateFileNames(ext), fileId: i + 1, externalPath: ext.pathName);
            }
        }

        var assignedKeys = new HashSet<(int FileId, long PathId)>();
        var texEnvs = material?.m_SavedProperties?.m_TexEnvs;
        if (texEnvs != null)
        {
            for (int i = 0; i < texEnvs.Length; i++)
            {
                var pptr = texEnvs[i].Value?.m_Texture;
                if (pptr == null || pptr.m_PathID == 0)
                {
                    continue;
                }

                int fId = pptr.m_FileID;
                long pId = pptr.m_PathID;
                assignedKeys.Add((fId, pId));

                if (choiceIndexByKey.ContainsKey((fId, pId)))
                {
                    continue;
                }

                string? resolvedName = null;
                string? resolvedDiskPath = null;
                string? resolvedSfName = null;
                string? resolvedDims = null;

                try
                {
                    if (pptr.TryGet(out var loadedTexObj) && loadedTexObj is Texture2D loadedTex)
                    {
                        resolvedName = loadedTex.m_Name;
                        resolvedSfName = loadedTex.assetsFile?.fileName;
                        resolvedDiskPath = context.TryResolveExistingPath(loadedTex.assetsFile?.originalPath);
                        if (loadedTex.m_Width > 0 && loadedTex.m_Height > 0)
                        {
                            resolvedDims = string.Create(CultureInfo.InvariantCulture, $"{loadedTex.m_Width}×{loadedTex.m_Height}");
                        }
                    }
                }
                catch
                {
                }

                if (string.IsNullOrWhiteSpace(resolvedName) || string.IsNullOrWhiteSpace(resolvedDiskPath))
                {
                    var ext = sourceFile?.m_Externals != null && fId > 0 && fId - 1 < sourceFile.m_Externals.Count
                        ? sourceFile.m_Externals[fId - 1]
                        : null;
                    IEnumerable<string> lookupNames = fId == 0
                        ? localCandidates
                        : (ext != null
                            ? ModdingCoordinator.EnumerateExternalCandidateFileNames(ext)
                            : Array.Empty<string>());

                    foreach (var cand in lookupNames)
                    {
                        resolvedSfName ??= cand;
                        if (context.AssetsManager.TryFindIndexedAssetForReference(
                            sourceFile?.originalPath,
                            ext?.pathName,
                            cand,
                            pId,
                            out _,
                            out _,
                            out var uniqueId,
                            out var origin))
                        {
                            var handle = !string.IsNullOrWhiteSpace(uniqueId)
                                ? context.AssetsManager.ProjectIndex.GetHandle(uniqueId)
                                : null;
                            if (handle != null && !string.IsNullOrWhiteSpace(handle.Name))
                            {
                                resolvedName ??= handle.Name;
                            }
                            if (!string.IsNullOrWhiteSpace(origin.SerializedFileName))
                            {
                                resolvedSfName = origin.SerializedFileName;
                            }
                            resolvedDiskPath ??= context.TryResolveExistingPath(origin.OriginalPath)
                                ?? (handle != null ? context.ResolveLazyHandleSourcePath(handle) : null);
                        }

                        resolvedDiskPath ??= context.ResolveSceneDependencyDiskPath(cand);
                        if (!string.IsNullOrWhiteSpace(resolvedName) && !string.IsNullOrWhiteSpace(resolvedDiskPath))
                        {
                            break;
                        }
                    }
                }

                if (string.IsNullOrWhiteSpace(resolvedName) && !cancellationToken.IsCancellationRequested)
                {
                    var arena = context.AssetsManager.ProjectIndex.Arena;
                    int arenaCount = arena.Count;
                    for (int idx = 0; idx < arenaCount; idx++)
                    {
                        if ((idx & 4095) == 0 && cancellationToken.IsCancellationRequested)
                        {
                            break;
                        }
                        if (arena.GetPathId(idx) == pId && arena.GetType(idx) == ClassIDType.Texture2D)
                        {
                            var handle = context.AssetsManager.ProjectIndex.MaterializeHandle(idx);
                            if (!string.IsNullOrWhiteSpace(handle.Name))
                            {
                                resolvedName = handle.Name;
                            }
                            resolvedSfName ??= handle.SerializedFileName;
                            resolvedDiskPath ??= context.ResolveLazyHandleSourcePath(handle)
                                ?? (!string.IsNullOrWhiteSpace(handle.SerializedFileName)
                                    ? context.ResolveSceneDependencyDiskPath(handle.SerializedFileName)
                                    : null);
                            break;
                        }
                    }
                }

                if (!string.IsNullOrWhiteSpace(resolvedName)
                    || !string.IsNullOrWhiteSpace(resolvedDiskPath)
                    || !string.IsNullOrWhiteSpace(resolvedSfName))
                {
                    AddOrMergeTextureChoice(
                        resolvedName,
                        fId,
                        pId,
                        BuildSourceLabel(resolvedDiskPath, resolvedSfName),
                        resolvedDiskPath,
                        resolvedSfName,
                        resolvedDims);
                }
            }
        }

        choices.Sort((a, b) =>
        {
            bool aAssigned = assignedKeys.Contains((a.FileId, a.PathId));
            bool bAssigned = assignedKeys.Contains((b.FileId, b.PathId));
            if (aAssigned != bAssigned) return aAssigned ? -1 : 1;

            int cmp = StringComparer.OrdinalIgnoreCase.Compare(a.DisplayName, b.DisplayName);
            if (cmp != 0) return cmp;
            cmp = a.FileId.CompareTo(b.FileId);
            return cmp != 0 ? cmp : a.PathId.CompareTo(b.PathId);
        });

        if (choices.Count > maxChoices)
        {
            choices.RemoveRange(maxChoices, choices.Count - maxChoices);
        }

        return choices;
    }

    public void StartMaterialTextureChoiceHydration(
        MaterialEditorViewModel editorVm,
        Material resolvedMaterial,
        SerializedFile? sourceFile,
        string? serializedEntryName,
        MaterialTextureResolutionContext context,
        Func<bool> isShuttingDown,
        Action<Action> dispatchBackgroundToUi)
    {
        var token = ReplaceCts(ref _materialTextureChoicesCts);

        StartMaterialThumbnailHydration(editorVm, sourceFile, serializedEntryName, context, isShuttingDown, dispatchBackgroundToUi);

        var choicesTask = Task.Run(() =>
        {
            if (token.IsCancellationRequested)
            {
                return;
            }

            IReadOnlyList<MaterialTextureChoice> fullChoices;
            try
            {
                fullChoices = CollectAvailableTextureChoicesForMaterial(
                    resolvedMaterial,
                    sourceFile,
                    serializedEntryName,
                    context,
                    maxChoices: 2000,
                    cancellationToken: token);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception ex)
            {
                Logger.Warning($"Material texture choice hydration failed: {ex.Message}");
                return;
            }

            if (token.IsCancellationRequested || isShuttingDown())
            {
                return;
            }

            dispatchBackgroundToUi(() =>
            {
                if (token.IsCancellationRequested
                    || isShuttingDown()
                    || !ReferenceEquals(ActiveMaterialEditorVm, editorVm))
                {
                    return;
                }

                editorVm.UpdateAvailableTextures(fullChoices);
                StartMaterialThumbnailHydration(editorVm, sourceFile, serializedEntryName, context, isShuttingDown, dispatchBackgroundToUi);
            });
        }, CancellationToken.None);
        AsyncTaskObserver.Observe(choicesTask, "material-texture-choice-hydration");
    }

    public void StartMaterialThumbnailHydration(
        MaterialEditorViewModel editorVm,
        SerializedFile? sourceFile,
        string? serializedEntryName,
        MaterialTextureResolutionContext context,
        Func<bool> isShuttingDown,
        Action<Action> dispatchBackgroundToUi)
    {
        var token = ReplaceCts(ref _materialThumbCts);

        var targets = new List<(int FileId, long PathId, string? SerializedFileName, string? DiskPath, string? SourceLabel)>();
        var seen = new HashSet<(int FileId, long PathId)>();

        var choiceLookup = new Dictionary<(int FileId, long PathId), MaterialTextureChoice>();
        foreach (var c in editorVm.AvailableTextures)
        {
            choiceLookup.TryAdd((c.FileId, c.PathId), c);
        }

        foreach (var row in editorVm.Textures)
        {
            if (row.CurrentPathId == 0 || !seen.Add((row.CurrentFileId, row.CurrentPathId)))
            {
                continue;
            }

            choiceLookup.TryGetValue((row.CurrentFileId, row.CurrentPathId), out var choice);
            targets.Add((
                row.CurrentFileId,
                row.CurrentPathId,
                choice?.SerializedFileName ?? (row.CurrentFileId == 0 ? (sourceFile?.fileName ?? serializedEntryName) : null),
                choice?.SourceDiskPath,
                choice?.SourceFileLabel));
        }

        int pickerAdded = 0;
        foreach (var choice in editorVm.AvailableTextures)
        {
            if (pickerAdded >= MaterialEditorMaxHydratedPickerChoices)
            {
                break;
            }
            if (choice.PathId == 0 || choice.HasThumbnail || !seen.Add((choice.FileId, choice.PathId)))
            {
                continue;
            }

            targets.Add((choice.FileId, choice.PathId, choice.SerializedFileName, choice.SourceDiskPath, choice.SourceFileLabel));
            pickerAdded++;
        }

        if (targets.Count == 0)
        {
            return;
        }

        _ = Task.Run(() =>
        {
            var coldByDiskPath = new Dictionary<string, List<(int FileId, long PathId, string? SfName, string? SourceLabel)>>(
                StringComparer.OrdinalIgnoreCase);

            void PublishHydrated(int fileId, long pathId, byte[]? pngBytes, string? dimsText, string? sourceLabel, string? realName)
            {
                if (token.IsCancellationRequested || isShuttingDown())
                {
                    return;
                }

                dispatchBackgroundToUi(() =>
                {
                    if (token.IsCancellationRequested
                        || isShuttingDown()
                        || !ReferenceEquals(ActiveMaterialEditorVm, editorVm))
                    {
                        return;
                    }

                    editorVm.ApplyHydratedTextureMetadata(fileId, pathId, pngBytes, dimsText, sourceLabel, realName);
                });
            }

            for (int i = 0; i < targets.Count; i++)
            {
                if (token.IsCancellationRequested)
                {
                    return;
                }

                var t = targets[i];
                string? sfName = t.SerializedFileName;
                string? diskPath = t.DiskPath;
                string? uniqueId = null;

                string? extPath = t.FileId > 0 && sourceFile?.m_Externals != null && t.FileId - 1 < sourceFile.m_Externals.Count
                    ? sourceFile.m_Externals[t.FileId - 1]?.pathName
                    : null;
                if (!string.IsNullOrWhiteSpace(sfName)
                    && context.AssetsManager.TryFindIndexedAssetForReference(sourceFile?.originalPath, extPath, sfName, t.PathId, out _, out _, out var foundUid, out var origin))
                {
                    uniqueId = foundUid;
                    if (!string.IsNullOrWhiteSpace(origin.SerializedFileName))
                    {
                        sfName = origin.SerializedFileName;
                    }
                    diskPath ??= context.TryResolveExistingPath(origin.OriginalPath);
                }

                if (string.IsNullOrWhiteSpace(uniqueId) && !string.IsNullOrWhiteSpace(sfName))
                {
                    uniqueId = string.Create(CultureInfo.InvariantCulture, $"{sfName}#{t.PathId}");
                }

                if (!string.IsNullOrWhiteSpace(uniqueId))
                {
                    try
                    {
                        using var cached = context.TryLoadCachedTexturePreviewThumbnailByAssetId(uniqueId, context.MaxCachedPreviewTextureDimension)
                            ?? context.TryLoadCachedTexturePreviewThumbnailByAssetId(uniqueId, 96);
                        if (cached?.Image != null)
                        {
                            byte[]? png = ImageThumbnailHelper.EncodeDownscaledPng(cached.Image, MaterialEditorThumbnailMaxDimension);
                            string? dims = cached.SourceWidth > 0 && cached.SourceHeight > 0
                                ? string.Create(CultureInfo.InvariantCulture, $"{cached.SourceWidth}×{cached.SourceHeight}")
                                : null;
                            if (png is { Length: > 0 })
                            {
                                PublishHydrated(t.FileId, t.PathId, png, dims, t.SourceLabel, realName: null);
                                continue;
                            }
                        }
                    }
                    catch
                    {
                    }
                }

                Texture2D? loadedTex = null;
                SerializedFile? loadedSf = null;
                if (!string.IsNullOrWhiteSpace(sfName))
                {
                    if (!string.IsNullOrWhiteSpace(diskPath))
                    {
                        context.AssetsManager.TryFindSerializedFile(sfName, diskPath, out loadedSf);
                    }
                    else if (sourceFile?.originalPath != null)
                    {
                        loadedSf = FindScopedLoadedSerializedFile(context.AssetsManager, sfName, sourceFile.originalPath, extPath);
                    }
                    else
                    {
                        context.AssetsManager.TryFindSerializedFile(sfName, null, out loadedSf);
                    }
                }

                if (loadedSf != null
                    && loadedSf.TryGetObject(t.PathId, out var obj)
                    && obj is Texture2D foundTex)
                {
                    loadedTex = foundTex;
                }
                else if (t.FileId == 0 && sourceFile != null && sourceFile.TryGetObject(t.PathId, out var localObj) && localObj is Texture2D localTex)
                {
                    loadedTex = localTex;
                }

                if (loadedTex != null)
                {
                    try
                    {
                        using var previewImg = context.LoadTexturePreviewThumbnail(loadedTex, 96);
                        byte[]? png = previewImg?.Image != null
                            ? ImageThumbnailHelper.EncodeDownscaledPng(previewImg.Image, MaterialEditorThumbnailMaxDimension)
                            : null;
                        string? dims = loadedTex.m_Width > 0 && loadedTex.m_Height > 0
                            ? string.Create(CultureInfo.InvariantCulture, $"{loadedTex.m_Width}×{loadedTex.m_Height}")
                            : null;
                        if (png is { Length: > 0 } || !string.IsNullOrWhiteSpace(dims))
                        {
                            PublishHydrated(t.FileId, t.PathId, png, dims, t.SourceLabel, loadedTex.m_Name);
                            continue;
                        }
                    }
                    catch
                    {
                    }
                }

                if (string.IsNullOrWhiteSpace(diskPath) && !string.IsNullOrWhiteSpace(sfName))
                {
                    diskPath = context.ResolveSceneDependencyDiskPath(sfName);
                }

                if (!string.IsNullOrWhiteSpace(diskPath) && File.Exists(diskPath))
                {
                    if (!coldByDiskPath.TryGetValue(diskPath, out var list))
                    {
                        list = new List<(int, long, string?, string?)>(4);
                        coldByDiskPath[diskPath] = list;
                    }
                    list.Add((t.FileId, t.PathId, sfName, t.SourceLabel ?? Path.GetFileName(diskPath)));
                }
            }

            foreach (var group in coldByDiskPath)
            {
                if (token.IsCancellationRequested)
                {
                    return;
                }

                try
                {
                    using var scope = Scene3DEphemeralBundleReader.Open(
                        group.Key,
                        projectRoot: context.AssetsManager.ProjectRoot,
                        specifyUnityVersion: context.AssetsManager.SpecifyUnityVersion,
                        externalTypeTreeStore: context.AssetsManager.TypeTreeStore,
                        serializedFilesOnly: false,
                        lazyBlockDecompression: true);
                    if (scope == null)
                    {
                        continue;
                    }

                    foreach (var item in group.Value)
                    {
                        if (token.IsCancellationRequested)
                        {
                            return;
                        }

                        try
                        {
                            Texture2D? tex = !string.IsNullOrWhiteSpace(item.SfName)
                                ? scope.MaterializeObject<Texture2D>(item.SfName, item.PathId, cacheInSerializedFile: false)
                                : null;

                            if (tex == null)
                            {
                                foreach (var sf in scope.SerializedFiles)
                                {
                                    tex = scope.MaterializeObject<Texture2D>(sf.fileName, item.PathId, cacheInSerializedFile: false);
                                    if (tex != null)
                                    {
                                        break;
                                    }
                                }
                            }

                            if (tex != null)
                            {
                                using var previewImg = context.LoadTexturePreviewThumbnail(tex, 96);
                                byte[]? png = previewImg?.Image != null
                                    ? ImageThumbnailHelper.EncodeDownscaledPng(previewImg.Image, MaterialEditorThumbnailMaxDimension)
                                    : null;
                                string? dims = tex.m_Width > 0 && tex.m_Height > 0
                                    ? string.Create(CultureInfo.InvariantCulture, $"{tex.m_Width}×{tex.m_Height}")
                                    : null;
                                PublishHydrated(item.FileId, item.PathId, png, dims, item.SourceLabel, tex.m_Name);
                            }
                        }
                        catch
                        {
                        }
                    }
                }
                catch
                {
                }
            }
        }, token);
    }

    public Task<ResolvedScene3DTransformTarget> ResolveScene3DTransformTargetAsync(
        Scene3DRenderItem item,
        AssetItem? goItem,
        string sourcePath,
        string? serializedEntryName,
        AssetsManager assetsManager,
        string? projectRootForReader,
        Func<AssetItem, AssetStudio.Object?> resolveAssetForPreview,
        Func<string, long, AssetHandle?> tryFindIndexedHandle)
    {
        string? specifyUnityVer = assetsManager.SpecifyUnityVersion;
        var externalTypeTrees = assetsManager.TypeTreeStore;

        return Task.Run(() =>
        {
            string objectNameResolved = item.Name;
            long goPathIdResolved = item.GameObjectPathId;
            long trPathIdResolved = 0L;
            bool isActiveResolved = item.IsActive;
            int layerResolved = item.Layer;
            var initPosResolved = System.Numerics.Vector3.Zero;
            var initRotResolved = System.Numerics.Quaternion.Identity;
            var initScaleResolved = System.Numerics.Vector3.One;
            bool hasRealTransform = false;
            System.Numerics.Matrix4x4? resolvedParentWorldLH = null;

            GameObject? go = goItem?.Asset as GameObject;
            if (go == null && goItem?.SourceFile != null && goItem.SourceFile.TryGetObject(item.GameObjectPathId, out var existingGoObj))
            {
                go = existingGoObj as GameObject;
            }
            if (go == null && goItem?.Handle?.SourceFile != null)
            {
                go = resolveAssetForPreview(goItem) as GameObject;
            }

            if (go != null)
            {
                goPathIdResolved = go.m_PathID;
                if (!string.IsNullOrWhiteSpace(go.m_Name)) objectNameResolved = go.m_Name;
                isActiveResolved = go.m_IsActive;
                layerResolved = go.m_Layer;

                var tr = ResolveGameObjectTransformTargeted(go, assetsManager, tryFindIndexedHandle);
                if (tr != null)
                {
                    trPathIdResolved = tr.m_PathID;
                    initPosResolved = new System.Numerics.Vector3(tr.m_LocalPosition.X, tr.m_LocalPosition.Y, tr.m_LocalPosition.Z);
                    initRotResolved = new System.Numerics.Quaternion(tr.m_LocalRotation.X, tr.m_LocalRotation.Y, tr.m_LocalRotation.Z, tr.m_LocalRotation.W);
                    initScaleResolved = new System.Numerics.Vector3(tr.m_LocalScale.X, tr.m_LocalScale.Y, tr.m_LocalScale.Z);
                    hasRealTransform = true;
                    resolvedParentWorldLH = ResolveTransformParentWorldTargeted(tr, assetsManager, tryFindIndexedHandle);
                }
            }

            bool needsEphemeralRead = !hasRealTransform
                || trPathIdResolved == 0L
                || !resolvedParentWorldLH.HasValue;
            if (needsEphemeralRead && !string.IsNullOrWhiteSpace(sourcePath) && File.Exists(sourcePath))
            {
                using var scope = Scene3DEphemeralBundleReader.Open(
                    sourcePath,
                    projectRoot: projectRootForReader,
                    specifyUnityVersion: specifyUnityVer,
                    externalTypeTreeStore: externalTypeTrees,
                    serializedFilesOnly: true,
                    lazyBlockDecompression: true);
                if (scope != null)
                {
                    var ephGo = scope.MaterializeObject<GameObject>(serializedEntryName, item.GameObjectPathId, cacheInSerializedFile: true);
                    if (ephGo != null)
                    {
                        goPathIdResolved = ephGo.m_PathID;
                        if (!string.IsNullOrWhiteSpace(ephGo.m_Name)) objectNameResolved = ephGo.m_Name;
                        isActiveResolved = ephGo.m_IsActive;
                        layerResolved = ephGo.m_Layer;

                        Transform? ephTr = null;
                        if (ephGo.m_Components != null)
                        {
                            for (int c = 0; c < ephGo.m_Components.Length; c++)
                            {
                                var compPtr = ephGo.m_Components[c];
                                if (compPtr == null || compPtr.IsNull || compPtr.m_FileID != 0) continue;
                                var compObj = scope.MaterializeObject(serializedEntryName, compPtr.m_PathID, cacheInSerializedFile: true);
                                if (compObj is Transform foundEphTr)
                                {
                                    ephTr = foundEphTr;
                                    break;
                                }
                            }
                        }

                        if (ephTr != null)
                        {
                            trPathIdResolved = ephTr.m_PathID;
                            initPosResolved = new System.Numerics.Vector3(ephTr.m_LocalPosition.X, ephTr.m_LocalPosition.Y, ephTr.m_LocalPosition.Z);
                            initRotResolved = new System.Numerics.Quaternion(ephTr.m_LocalRotation.X, ephTr.m_LocalRotation.Y, ephTr.m_LocalRotation.Z, ephTr.m_LocalRotation.W);
                            initScaleResolved = new System.Numerics.Vector3(ephTr.m_LocalScale.X, ephTr.m_LocalScale.Y, ephTr.m_LocalScale.Z);
                            hasRealTransform = true;

                            var chain = new List<Transform>();
                            var visitedIds = new HashSet<long> { ephTr.m_PathID };
                            var fatherPtr = ephTr.m_Father;
                            int guard = 0;
                            while (fatherPtr != null && !fatherPtr.IsNull && fatherPtr.m_FileID == 0 && guard++ < 64 && visitedIds.Add(fatherPtr.m_PathID))
                            {
                                var parentTr = scope.MaterializeObject<Transform>(serializedEntryName, fatherPtr.m_PathID, cacheInSerializedFile: true);
                                if (parentTr == null) break;
                                chain.Add(parentTr);
                                fatherPtr = parentTr.m_Father;
                            }

                            var accumParent = System.Numerics.Matrix4x4.Identity;
                            for (int p = 0; p < chain.Count; p++)
                            {
                                var pt = chain[p];
                                var localMat = Scene3DGizmoMath.BuildUnityLocalMatrixLH(
                                    new System.Numerics.Vector3(pt.m_LocalPosition.X, pt.m_LocalPosition.Y, pt.m_LocalPosition.Z),
                                    new System.Numerics.Quaternion(pt.m_LocalRotation.X, pt.m_LocalRotation.Y, pt.m_LocalRotation.Z, pt.m_LocalRotation.W),
                                    new System.Numerics.Vector3(pt.m_LocalScale.X, pt.m_LocalScale.Y, pt.m_LocalScale.Z));
                                accumParent *= localMat;
                            }
                            resolvedParentWorldLH = accumParent;
                        }
                    }
                }
            }

            if (!hasRealTransform)
            {
                Scene3DGizmoMath.TryDecomposeRightHandedToUnityLocalTrs(
                    item.WorldMatrix,
                    out initPosResolved,
                    out initRotResolved,
                    out initScaleResolved);
            }

            var anchoredParentWorldLH = Scene3DGizmoMath.AnchorParentWorldMatrixLH(
                item.WorldMatrix,
                initPosResolved,
                initRotResolved,
                initScaleResolved,
                resolvedParentWorldLH);

            return new ResolvedScene3DTransformTarget(
                ObjectName: objectNameResolved,
                GoPathId: goPathIdResolved,
                TrPathId: trPathIdResolved,
                InitPos: initPosResolved,
                InitRot: initRotResolved,
                InitScale: initScaleResolved,
                IsActive: isActiveResolved,
                Layer: layerResolved,
                ParentWorldLH: anchoredParentWorldLH);
        });
    }

    public Transform? ResolveGameObjectTransformTargeted(
        GameObject go,
        AssetsManager assetsManager,
        Func<string, long, AssetHandle?> tryFindIndexedHandle)
    {
        if (go == null)
        {
            return null;
        }

        if (go.m_Transform != null)
        {
            return go.m_Transform;
        }

        if (go.m_Components == null)
        {
            return null;
        }

        var sf = go.assetsFile;
        for (int c = 0; c < go.m_Components.Length; c++)
        {
            var ptr = go.m_Components[c];
            if (ptr == null || ptr.IsNull)
            {
                continue;
            }

            if (ptr.TryGet(out var loadedComp) && loadedComp is Transform loadedTr)
            {
                go.m_Transform = loadedTr;
                return loadedTr;
            }

            if (ptr.m_FileID == 0
                && sf != null
                && TryMaterializeSingleObjectFromSerializedFile<Transform>(sf, ptr.m_PathID, assetsManager, tryFindIndexedHandle, out var materializedTr)
                && materializedTr != null)
            {
                go.m_Transform = materializedTr;
                return materializedTr;
            }
        }

        return null;
    }

    public System.Numerics.Matrix4x4? ResolveTransformParentWorldTargeted(
        Transform tr,
        AssetsManager assetsManager,
        Func<string, long, AssetHandle?> tryFindIndexedHandle)
    {
        if (tr.m_Father == null || tr.m_Father.IsNull)
        {
            return System.Numerics.Matrix4x4.Identity;
        }

        var chain = new List<Transform>(8);
        var visited = new HashSet<long> { tr.m_PathID };
        var fatherPtr = tr.m_Father;
        var currentSf = tr.assetsFile;
        int guard = 0;

        while (fatherPtr != null && !fatherPtr.IsNull && guard++ < 64 && visited.Add(fatherPtr.m_PathID))
        {
            Transform? parentTr = null;
            if (!fatherPtr.TryGet(out parentTr) || parentTr == null)
            {
                if (fatherPtr.m_FileID == 0 && currentSf != null)
                {
                    TryMaterializeSingleObjectFromSerializedFile(currentSf, fatherPtr.m_PathID, assetsManager, tryFindIndexedHandle, out parentTr);
                }
            }

            if (parentTr == null)
            {
                return null;
            }

            chain.Add(parentTr);
            currentSf = parentTr.assetsFile ?? currentSf;
            fatherPtr = parentTr.m_Father;
        }

        var accum = System.Numerics.Matrix4x4.Identity;
        for (int i = 0; i < chain.Count; i++)
        {
            var pt = chain[i];
            accum *= Scene3DGizmoMath.BuildUnityLocalMatrixLH(
                new System.Numerics.Vector3(pt.m_LocalPosition.X, pt.m_LocalPosition.Y, pt.m_LocalPosition.Z),
                new System.Numerics.Quaternion(pt.m_LocalRotation.X, pt.m_LocalRotation.Y, pt.m_LocalRotation.Z, pt.m_LocalRotation.W),
                new System.Numerics.Vector3(pt.m_LocalScale.X, pt.m_LocalScale.Y, pt.m_LocalScale.Z));
        }

        return accum;
    }

    public bool TryMaterializeSingleObjectFromSerializedFile<T>(
        SerializedFile sf,
        long pathId,
        AssetsManager assetsManager,
        Func<string, long, AssetHandle?> tryFindIndexedHandle,
        out T? resolved)
        where T : AssetStudio.Object
    {
        resolved = null;
        if (sf == null || pathId == 0)
        {
            return false;
        }

        if (sf.TryGetObject(pathId, out var existing) && existing is T existingTyped)
        {
            resolved = existingTyped;
            return true;
        }

        if (sf.ObjectInfoDic != null && sf.ObjectInfoDic.TryGetValue(pathId, out var info) && info != null)
        {
            var classId = (ClassIDType)info.classID;
            if (typeof(T) == typeof(Transform) && classId is not (ClassIDType.Transform or ClassIDType.RectTransform))
            {
                return false;
            }
            if (typeof(T) == typeof(MonoBehaviour) && classId != ClassIDType.MonoBehaviour)
            {
                return false;
            }
        }

        var handle = tryFindIndexedHandle(sf.fileName, pathId);
        if (handle != null)
        {
            handle.SourceFile ??= sf;
            try
            {
                var obj = assetsManager.ResolveHandle(handle);
                if (obj is T typed)
                {
                    resolved = typed;
                    return true;
                }
            }
            catch
            {
            }
        }

        return false;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        CloseMaterialSession();
        CloseMonoBehaviourSession();
        CloseTexture2DSession(restoreLivePreview: false, hasCurrentPreviewTexture: false);
        CloseMeshSession(restoreLivePreview: false);
        CloseTransformSession(restoreLivePreview: false);
        StopDockedEditorHistory(owner: null);
        ActiveAssetSessionEdit = null;
        _dockedAssetCapture = null;
        _dockedAssetApply = null;
        _dockedAssetLivePreviewEnabled = null;
        LastPreviewMeshUnifiedSurfaces = null;
    }

    private (LiveTextureOverrideMode Mode, MaterialLiveTexturePayload? Payload) ResolveLiveChannelTextureOverride(
        MaterialEditorViewModel vm,
        SerializedFile? sourceFile,
        string? primarySlotName,
        string[] fallbackSlotNames,
        MaterialTextureResolutionContext context,
        Func<bool> isShuttingDown,
        Action<Action> dispatchToUi,
        Action<MaterialEditorViewModel> onTextureDecoded)
    {
        MaterialTextureRowViewModel? row = FindTextureRowForLiveChannel(vm, primarySlotName, fallbackSlotNames);
        if (row == null)
        {
            return (LiveTextureOverrideMode.KeepOriginal, null);
        }

        return ResolveLiveTextureOverrideForRow(
            vm,
            sourceFile,
            row,
            context,
            isShuttingDown,
            dispatchToUi,
            onTextureDecoded);
    }

    private (LiveTextureOverrideMode Mode, MaterialLiveTexturePayload? Payload) ResolveLiveTextureOverrideForRow(
        MaterialEditorViewModel vm,
        SerializedFile? sourceFile,
        MaterialTextureRowViewModel row,
        MaterialTextureResolutionContext context,
        Func<bool> isShuttingDown,
        Action<Action> dispatchToUi,
        Action<MaterialEditorViewModel> onTextureDecoded)
    {
        MaterialEditorTextureSnapshot? origSlot = null;
        foreach (var snap in vm.Snapshot.Textures)
        {
            if (string.Equals(snap.PropertyName, row.PropertyName, StringComparison.OrdinalIgnoreCase))
            {
                origSlot = snap;
                break;
            }
        }

        bool originallyHadTexture = origSlot != null && origSlot.PathId != 0;
        if (row.IsRemoved)
        {
            return originallyHadTexture
                ? (LiveTextureOverrideMode.Clear, null)
                : (LiveTextureOverrideMode.KeepOriginal, null);
        }

        if (row.HasLocalReplacementImage && !string.IsNullOrWhiteSpace(row.PendingLocalImagePath))
        {
            string localPath = row.PendingLocalImagePath!;
            string cacheKey = "file:" + localPath;
            if (_liveTexturePayloadCache.TryGetValue(cacheKey, out var cachedPayload))
            {
                return cachedPayload != null
                    ? (LiveTextureOverrideMode.Replace, cachedPayload)
                    : (LiveTextureOverrideMode.KeepOriginal, null);
            }

            StartAsyncLiveLocalTextureDecode(vm, cacheKey, localPath, isShuttingDown, dispatchToUi, onTextureDecoded);
            return (LiveTextureOverrideMode.KeepOriginal, null);
        }

        if (row.CurrentPathId == 0)
        {
            return originallyHadTexture
                ? (LiveTextureOverrideMode.Clear, null)
                : (LiveTextureOverrideMode.KeepOriginal, null);
        }

        bool pptrChanged = origSlot == null
            || row.CurrentFileId != origSlot.FileId
            || row.CurrentPathId != origSlot.PathId;
        if (!pptrChanged)
        {
            return (LiveTextureOverrideMode.KeepOriginal, null);
        }

        string pptrKey = string.Create(CultureInfo.InvariantCulture, $"pptr:{row.CurrentFileId}:{row.CurrentPathId}");
        if (_liveTexturePayloadCache.TryGetValue(pptrKey, out var cachedTexPayload))
        {
            return cachedTexPayload != null
                ? (LiveTextureOverrideMode.Replace, cachedTexPayload)
                : (LiveTextureOverrideMode.KeepOriginal, null);
        }

        StartAsyncLiveProjectTextureDecode(
            vm,
            pptrKey,
            sourceFile,
            row.CurrentFileId,
            row.CurrentPathId,
            row.TargetSerializedFileName,
            row.TargetSourceDiskPath,
            context,
            isShuttingDown,
            dispatchToUi,
            onTextureDecoded);
        return (LiveTextureOverrideMode.KeepOriginal, null);
    }

    private static MaterialTextureRowViewModel? FindTextureRowForLiveChannel(
        MaterialEditorViewModel vm,
        string? primarySlotName,
        string[] fallbackSlotNames)
    {
        if (!string.IsNullOrWhiteSpace(primarySlotName))
        {
            foreach (var row in vm.Textures)
            {
                if (string.Equals(row.PropertyName, primarySlotName, StringComparison.OrdinalIgnoreCase))
                {
                    return row;
                }
            }
        }

        for (int i = 0; i < fallbackSlotNames.Length; i++)
        {
            string candidate = fallbackSlotNames[i];
            foreach (var row in vm.Textures)
            {
                if (string.Equals(row.PropertyName, candidate, StringComparison.OrdinalIgnoreCase)
                    && (row.HasLocalReplacementImage || row.IsModified || row.CurrentPathId != 0))
                {
                    return row;
                }
            }
        }

        for (int i = 0; i < fallbackSlotNames.Length; i++)
        {
            string candidate = fallbackSlotNames[i];
            foreach (var row in vm.Textures)
            {
                if (string.Equals(row.PropertyName, candidate, StringComparison.OrdinalIgnoreCase))
                {
                    return row;
                }
            }
        }

        return null;
    }

    private void StartAsyncLiveLocalTextureDecode(
        MaterialEditorViewModel vm,
        string cacheKey,
        string localImagePath,
        Func<bool> isShuttingDown,
        Action<Action> dispatchToUi,
        Action<MaterialEditorViewModel> onTextureDecoded)
    {
        lock (_liveTextureDecodeLock)
        {
            if (!_liveTextureDecodeInFlight.Add(cacheKey))
            {
                return;
            }
        }

        var token = GetSafeCtsToken(ref _materialThumbCts);
        var decodeTask = Task.Run(() =>
        {
            MaterialLiveTexturePayload? decoded = null;
            var dispatchedToUi = false;
            var uiCallbackEntered = 0;
            try
            {
                try
                {
                    if (!token.IsCancellationRequested)
                    {
                        decoded = MaterialLivePreviewService.TryDecodeImageFileToLivePayload(
                            localImagePath,
                            MaterialEditorLiveTextureMaxDimension);
                    }
                }
                catch (OperationCanceledException)
                {
                }
                catch (Exception ex)
                {
                    Logger.Warning($"Live local texture decode failed for '{localImagePath}': {ex.Message}");
                    decoded = null;
                }

                if (token.IsCancellationRequested || isShuttingDown())
                {
                    return;
                }

                dispatchedToUi = true;
                try
                {
                    dispatchToUi(() =>
                    {
                        Interlocked.Exchange(ref uiCallbackEntered, 1);
                        var shouldNotify = false;
                        try
                        {
                            if (!token.IsCancellationRequested && !isShuttingDown() && ReferenceEquals(ActiveMaterialEditorVm, vm))
                            {
                                StoreLiveTextureCacheEntry(cacheKey, decoded);
                                shouldNotify = true;
                            }
                        }
                        finally
                        {
                            lock (_liveTextureDecodeLock)
                            {
                                _liveTextureDecodeInFlight.Remove(cacheKey);
                            }
                        }

                        if (shouldNotify)
                        {
                            onTextureDecoded(vm);
                        }
                    });
                }
                catch
                {
                    if (Volatile.Read(ref uiCallbackEntered) == 0)
                    {
                        dispatchedToUi = false;
                    }
                    throw;
                }
            }
            finally
            {
                if (!dispatchedToUi)
                {
                    lock (_liveTextureDecodeLock)
                    {
                        _liveTextureDecodeInFlight.Remove(cacheKey);
                    }
                }
            }
        }, CancellationToken.None);
        AsyncTaskObserver.Observe(decodeTask, "live-local-texture-decode");
    }

    private static SerializedFile? FindScopedLoadedSerializedFile(
        AssetsManager assetsManager,
        string serializedFileName,
        string ownerOriginalPath,
        string? externalPath)
    {
        string leaf = Path.GetFileName(serializedFileName.Replace('\\', '/'));
        var pathComparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        SerializedFile? match = null;
        lock (assetsManager.loadLock)
        {
            var files = assetsManager.assetsFileList;
            for (int i = 0; i < files.Count; i++)
            {
                var file = files[i];
                if (file == null
                    || (!string.Equals(file.fileName, serializedFileName, StringComparison.OrdinalIgnoreCase)
                        && !string.Equals(file.fileName, leaf, StringComparison.OrdinalIgnoreCase))
                    || !UnityPlayerScope.MatchesReference(ownerOriginalPath, externalPath, file.originalPath))
                {
                    continue;
                }

                if (match != null && !string.Equals(match.originalPath, file.originalPath, pathComparison))
                {
                    return null;
                }
                match = file;
            }
        }
        return match;
    }

    private void StartAsyncLiveProjectTextureDecode(
        MaterialEditorViewModel vm,
        string cacheKey,
        SerializedFile? sourceFile,
        int fileId,
        long pathId,
        string? targetSfName,
        string? targetDiskPath,
        MaterialTextureResolutionContext context,
        Func<bool> isShuttingDown,
        Action<Action> dispatchToUi,
        Action<MaterialEditorViewModel> onTextureDecoded)
    {
        lock (_liveTextureDecodeLock)
        {
            if (!_liveTextureDecodeInFlight.Add(cacheKey))
            {
                return;
            }
        }

        string? resolvedSfName = targetSfName;
        string? resolvedDiskPath = context.TryResolveExistingPath(targetDiskPath);
        if (fileId == 0)
        {
            resolvedSfName ??= sourceFile?.fileName ?? ActiveMaterialEditorSerializedEntryName;
            resolvedDiskPath ??= context.TryResolveExistingPath(ActiveMaterialEditorSourcePath);
        }
        else if (sourceFile?.m_Externals != null && fileId > 0 && fileId - 1 < sourceFile.m_Externals.Count)
        {
            var ext = sourceFile.m_Externals[fileId - 1];
            foreach (var cand in ModdingCoordinator.EnumerateExternalCandidateFileNames(ext))
            {
                resolvedSfName ??= cand;
                resolvedDiskPath ??= context.ResolveSceneDependencyDiskPath(cand);
                if (!string.IsNullOrWhiteSpace(resolvedDiskPath))
                {
                    break;
                }
            }
        }

        if (string.IsNullOrWhiteSpace(resolvedDiskPath) && !string.IsNullOrWhiteSpace(resolvedSfName))
        {
            resolvedDiskPath = context.ResolveSceneDependencyDiskPath(resolvedSfName);
        }

        var token = GetSafeCtsToken(ref _materialThumbCts);
        var decodeTask = Task.Run(() =>
        {
            MaterialLiveTexturePayload? decoded = null;
            var dispatchedToUi = false;
            var uiCallbackEntered = 0;
            try
            {
                try
                {
                    if (token.IsCancellationRequested)
                    {
                        return;
                    }

                    Texture2D? loadedTex = null;
                    SerializedFile? loadedSf = null;
                    if (!string.IsNullOrWhiteSpace(resolvedSfName))
                    {
                        if (!string.IsNullOrWhiteSpace(resolvedDiskPath))
                        {
                            context.AssetsManager.TryFindSerializedFile(resolvedSfName, resolvedDiskPath, out loadedSf);
                        }
                        else if (sourceFile?.originalPath != null)
                        {
                            string? extPath = fileId > 0 && sourceFile.m_Externals != null && fileId - 1 < sourceFile.m_Externals.Count
                                ? sourceFile.m_Externals[fileId - 1]?.pathName
                                : null;
                            loadedSf = FindScopedLoadedSerializedFile(context.AssetsManager, resolvedSfName, sourceFile.originalPath, extPath);
                        }
                        else
                        {
                            context.AssetsManager.TryFindSerializedFile(resolvedSfName, null, out loadedSf);
                        }
                    }

                    if (loadedSf != null
                        && loadedSf.TryGetObject(pathId, out var loadedObj)
                        && loadedObj is Texture2D foundTex)
                    {
                        loadedTex = foundTex;
                    }
                    else if (fileId == 0 && sourceFile != null && sourceFile.TryGetObject(pathId, out var localObj) && localObj is Texture2D localTex)
                    {
                        loadedTex = localTex;
                    }

                    if (loadedTex != null)
                    {
                        using var img = context.LoadTexturePreviewThumbnail(loadedTex, MaterialEditorLiveTextureMaxDimension);
                        decoded = MaterialLivePreviewService.FromSkBitmap(img?.Image, MaterialEditorLiveTextureMaxDimension);
                    }
                    else if (!string.IsNullOrWhiteSpace(resolvedDiskPath) && File.Exists(resolvedDiskPath))
                    {
                        using var scope = Scene3DEphemeralBundleReader.Open(
                            resolvedDiskPath,
                            projectRoot: context.AssetsManager.ProjectRoot,
                            specifyUnityVersion: context.AssetsManager.SpecifyUnityVersion,
                            externalTypeTreeStore: context.AssetsManager.TypeTreeStore,
                            serializedFilesOnly: false,
                            lazyBlockDecompression: true);
                        if (scope != null)
                        {
                            Texture2D? ephemeralTex = !string.IsNullOrWhiteSpace(resolvedSfName)
                                ? scope.MaterializeObject<Texture2D>(resolvedSfName, pathId, cacheInSerializedFile: false)
                                : null;
                            if (ephemeralTex == null)
                            {
                                foreach (var sf in scope.SerializedFiles)
                                {
                                    ephemeralTex = scope.MaterializeObject<Texture2D>(sf.fileName, pathId, cacheInSerializedFile: false);
                                    if (ephemeralTex != null)
                                    {
                                        break;
                                    }
                                }
                            }

                            if (ephemeralTex != null)
                            {
                                using var img = context.LoadTexturePreviewThumbnail(ephemeralTex, MaterialEditorLiveTextureMaxDimension);
                                decoded = MaterialLivePreviewService.FromSkBitmap(img?.Image, MaterialEditorLiveTextureMaxDimension);
                            }
                        }
                    }
                }
                catch (OperationCanceledException)
                {
                }
                catch (Exception ex)
                {
                    Logger.Warning($"Live project texture decode failed for '{cacheKey}': {ex.Message}");
                    decoded = null;
                }

                if (token.IsCancellationRequested || isShuttingDown())
                {
                    return;
                }

                dispatchedToUi = true;
                try
                {
                    dispatchToUi(() =>
                    {
                        Interlocked.Exchange(ref uiCallbackEntered, 1);
                        var shouldNotify = false;
                        try
                        {
                            if (!token.IsCancellationRequested && !isShuttingDown() && ReferenceEquals(ActiveMaterialEditorVm, vm))
                            {
                                StoreLiveTextureCacheEntry(cacheKey, decoded);
                                shouldNotify = true;
                            }
                        }
                        finally
                        {
                            lock (_liveTextureDecodeLock)
                            {
                                _liveTextureDecodeInFlight.Remove(cacheKey);
                            }
                        }

                        if (shouldNotify)
                        {
                            onTextureDecoded(vm);
                        }
                    });
                }
                catch
                {
                    if (Volatile.Read(ref uiCallbackEntered) == 0)
                    {
                        dispatchedToUi = false;
                    }
                    throw;
                }
            }
            finally
            {
                if (!dispatchedToUi)
                {
                    lock (_liveTextureDecodeLock)
                    {
                        _liveTextureDecodeInFlight.Remove(cacheKey);
                    }
                }
            }
        }, CancellationToken.None);
        AsyncTaskObserver.Observe(decodeTask, "live-project-texture-decode");
    }

    private void StoreLiveTextureCacheEntry(string cacheKey, MaterialLiveTexturePayload? payload)
    {
        if (_liveTexturePayloadCache.Count >= MaterialEditorMaxLiveTextureCacheEntries)
        {
            _liveTexturePayloadCache.Clear();
        }

        _liveTexturePayloadCache[cacheKey] = payload;
    }

    private CancellationToken ReplaceCts(ref CancellationTokenSource? slot)
    {
        CancellationTokenSource? previous;
        var next = new CancellationTokenSource();
        var token = next.Token;
        lock (_ctsLock)
        {
            previous = slot;
            slot = next;
        }

        CancelAndDisposeQuietly(previous);
        return token;
    }

    private CancellationToken GetSafeCtsToken(ref CancellationTokenSource? slot)
    {
        lock (_ctsLock)
        {
            if (slot == null)
            {
                return CancellationToken.None;
            }

            try
            {
                return slot.Token;
            }
            catch (ObjectDisposedException)
            {
                return CancellationToken.None;
            }
        }
    }

    private void CancelAndDispose(ref CancellationTokenSource? cts)
    {
        CancellationTokenSource? previous;
        lock (_ctsLock)
        {
            previous = cts;
            cts = null;
        }

        CancelAndDisposeQuietly(previous);
    }

    private static void CancelAndDisposeQuietly(CancellationTokenSource? cts)
    {
        if (cts == null)
        {
            return;
        }

        try { cts.Cancel(); } catch (ObjectDisposedException) { }
        try { cts.Dispose(); } catch (ObjectDisposedException) { }
    }
}

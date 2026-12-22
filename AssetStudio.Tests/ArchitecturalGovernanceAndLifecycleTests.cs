#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using AssetStudio.Extensions;
using Mono.Cecil;
using Mono.Cecil.Cil;
using Xunit;

namespace AssetStudio.Tests;

public sealed class ArchitecturalGovernanceAndLifecycleTests
{
    private static readonly string[] AllShippedAssemblies =
    {
        "AssetStudio",
        "AssetStudio.Sdk",
        "Texture2DDecoderWrapper",
        "AssetStudioUtility",
        "AssetStudio.Models",
        "AssetStudio.Indexing",
        "AssetStudio.Analysis",
        "AssetStudio.Scripting",
        "AssetStudio.ProjectStorage",
        "AssetStudio.Modding",
        "AssetStudio.UseCases",
        "AssetStudio.Avalonia",
        "AssetStudio.CLI"
    };

    private static readonly string[] DomainLibraryAssemblies =
    {
        "AssetStudio",
        "AssetStudio.Sdk",
        "Texture2DDecoderWrapper",
        "AssetStudioUtility",
        "AssetStudio.Models",
        "AssetStudio.Indexing",
        "AssetStudio.Analysis",
        "AssetStudio.Scripting",
        "AssetStudio.ProjectStorage",
        "AssetStudio.Modding",
        "AssetStudio.UseCases"
    };

    private static readonly string[] AcyclicNonAvaloniaAssemblies =
    {
        "AssetStudio.Sdk",
        "Texture2DDecoderWrapper",
        "AssetStudio.Models",
        "AssetStudio.Indexing",
        "AssetStudio.Analysis",
        "AssetStudio.Scripting",
        "AssetStudio.ProjectStorage",
        "AssetStudio.Modding",
        "AssetStudio.UseCases",
        "AssetStudio.CLI"
    };

    private static readonly (string Name, string RelativeCsprojPath)[] AllSolutionProjects =
    {
        ("AssetStudio", "AssetStudio/AssetStudio.csproj"),
        ("AssetStudio.Sdk", "AssetStudio.Sdk/AssetStudio.Sdk.csproj"),
        ("Texture2DDecoderWrapper", "Texture2DDecoderWrapper/Texture2DDecoderWrapper.csproj"),
        ("AssetStudioUtility", "AssetStudioUtility/AssetStudioUtility.csproj"),
        ("AssetStudio.Models", "AssetStudio.Models/AssetStudio.Models.csproj"),
        ("AssetStudio.Indexing", "AssetStudio.Indexing/AssetStudio.Indexing.csproj"),
        ("AssetStudio.Analysis", "AssetStudio.Analysis/AssetStudio.Analysis.csproj"),
        ("AssetStudio.Scripting", "AssetStudio.Scripting/AssetStudio.Scripting.csproj"),
        ("AssetStudio.ProjectStorage", "AssetStudio.ProjectStorage/AssetStudio.ProjectStorage.csproj"),
        ("AssetStudio.Modding", "AssetStudio.Modding/AssetStudio.Modding.csproj"),
        ("AssetStudio.UseCases", "AssetStudio.UseCases/AssetStudio.UseCases.csproj"),
        ("AssetStudio.Avalonia", "AssetStudio.Avalonia/AssetStudio.Avalonia.csproj"),
        ("AssetStudio.CLI", "AssetStudio.CLI/AssetStudio.CLI.csproj"),
        ("AssetStudio.Tests", "AssetStudio.Tests/AssetStudio.Tests.csproj"),
        ("AssetStudio.Fuzzing", "tools/AssetStudio.Fuzzing/AssetStudio.Fuzzing.csproj")
    };

    // Baseline same-assembly namespace cycle membership for assemblies with pre-existing internal coupling.
    // Bidirectional assertions ensure neither new namespaces join nor stale entries linger after decoupling.
    private static readonly string[] AllowedAssetStudioCyclicNamespaces =
    {
        "AssetStudio",
        "AssetStudio.Adapters",
        "AssetStudio.Containers",
        "AssetStudio.Profiles",
        "AssetStudio.Security"
    };

    private static readonly string[] AllowedAssetStudioUtilityCyclicNamespaces =
    {
        "AssetStudio",
        "AssetStudio.AnimationExport",
        "AssetStudio.BatchExport",
        "AssetStudio.Interchange",
        "AssetStudio.Modding",
        "AssetStudio.SceneExport.Recovery",
        "AssetStudio.SpecializedExport",
        "Unity.CecilTools",
        "Unity.CecilTools.Extensions"
    };

    private static readonly string[] AllowedAvaloniaCyclicNamespaces =
    {
        "AssetStudio.Avalonia",
        "AssetStudio.Avalonia.Composition",
        "AssetStudio.Avalonia.Controls",
        "AssetStudio.Avalonia.Presentation",
        "AssetStudio.Avalonia.Services",
        "AssetStudio.Avalonia.Services.Audio",
        "AssetStudio.Avalonia.Services.Dxil",
        "AssetStudio.Avalonia.Services.Editing",
        "AssetStudio.Avalonia.Services.Export",
        "AssetStudio.Avalonia.Services.Lifecycle",
        "AssetStudio.Avalonia.Services.MeshPreview",
        "AssetStudio.Avalonia.Services.Middleware",
        "AssetStudio.Avalonia.Services.OpenGl",
        "AssetStudio.Avalonia.Services.Pipelines",
        "AssetStudio.Avalonia.Services.Preview",
        "AssetStudio.Avalonia.Services.Preview.Pipeline",
        "AssetStudio.Avalonia.Services.Preview.Providers",
        "AssetStudio.Avalonia.Services.Scene3D",
        "AssetStudio.Avalonia.Services.Scene3DLoading",
        "AssetStudio.Avalonia.Services.Settings",
        "AssetStudio.Avalonia.Services.Shaders.Binding",
        "AssetStudio.Avalonia.Services.Shaders.Keywords",
        "AssetStudio.Avalonia.Services.Shaders.Preparation",
        "AssetStudio.Avalonia.Services.Shaders.Reflection",
        "AssetStudio.Avalonia.Services.Shaders.Rules",
        "AssetStudio.Avalonia.Services.Shaders.Textures",
        "AssetStudio.Avalonia.Services.Viewport",
        "AssetStudio.Avalonia.Services.Vulkan",
        "AssetStudio.Avalonia.Services.Vulkan.DxbcSpirV",
        "AssetStudio.Avalonia.Services.Workspace",
        "AssetStudio.Avalonia.ViewModels",
        "CompiledAvaloniaXaml"
    };

    // Documented runtime configuration, logging, test hooks, and immutable-by-convention lookup sets.
    private static readonly string[] AllowedMutableGlobalStaticState =
    {
        "COL|AssetStudio.Modding|AssetStudio.Modding.MaterialPreviewBuilder.NonDiffuseTextureSlots|System.Collections.Generic.HashSet`1<System.String>",
        "COL|AssetStudio.Modding|AssetStudio.Modding.SemanticGraphService.LazyConnectionReferenceTypes|System.Collections.Generic.HashSet`1<AssetStudio.ClassIDType>",
        "COL|AssetStudio.Modding|AssetStudio.Modding.SemanticGraphService.NonDiffuseSlots|System.Collections.Generic.HashSet`1<System.String>",
        "FIELD|AssetStudio|AssetStudio.AssetsManager.DisableMemoryPressureCheck|System.Boolean",
        "FIELD|AssetStudio|AssetStudio.AssetsManager.MemoryPressureCallback|System.Func`4<System.String,System.Int32,System.Int32,AssetStudio.MemoryPressureResult>",
        "FIELD|AssetStudio|AssetStudio.AssetsManager.ShouldStopLoading|System.Boolean modreq(System.Runtime.CompilerServices.IsVolatile)",
        "FIELD|AssetStudio|AssetStudio.AssetsManager.ShouldYieldForUserInteraction|System.Func`1<System.Boolean>",
        "FIELD|AssetStudio|AssetStudio.Logger.Default|AssetStudio.ILogger",
        "FIELD|AssetStudio|AssetStudio.Progress.Default|System.IProgress`1<System.Int32>",
        "PROP|AssetStudioUtility|AssetStudio.Modding.AudioExportTranscoding.DefaultTranscoder|AssetStudio.Modding.AudioTranscodeToWav",
        "PROP|AssetStudio|AssetStudio.BundleFile.AmbientCacheDirectoryOverride|System.String",
        "PROP|AssetStudio|AssetStudio.BundleFile.AvailableDiskSpaceOverride|System.Func`2<System.String,System.Nullable`1<System.Int64>>",
        "PROP|AssetStudio|AssetStudio.BundleFile.CacheDirectory|System.String",
        "PROP|AssetStudio|AssetStudio.BundleFile.LowMemoryMode|System.Boolean",
        "PROP|AssetStudio|AssetStudio.BundleFile.LowMemoryThreshold|System.Int64",
        "PROP|AssetStudio|AssetStudio.BundleFile.MaxPooledLazyFileHandles|System.Int32",
        "PROP|AssetStudio|AssetStudio.BundleFile.TemporaryDirectory|System.String",
        "PROP|AssetStudio|AssetStudio.BundleFile/PooledFileHandleStream.MaxOpenHandles|System.Int32",
        "PROP|AssetStudio|AssetStudio.DecryptionHelper.SelectedVariantAdapterId|System.String",
        "PROP|AssetStudio|AssetStudio.Editing.ModPatchManager.OnAfterWriteTargetForTesting|System.Action`1<System.String>",
        "PROP|AssetStudio|AssetStudio.Editing.ModPatchManager.OnBeforeDeleteBackupAfterRestoreForTesting|System.Action`1<System.String>",
        "PROP|AssetStudio|AssetStudio.Editing.ModPatchManager.OnBeforeRestoreTargetForTesting|System.Action`1<System.String>",
        "PROP|AssetStudio|AssetStudio.Editing.ModPatchManager.OnBeforeWriteTargetForTesting|System.Action`1<System.String>",
        "PROP|AssetStudio|AssetStudio.ImportHelper.MaxDecompressedSize|System.Int64",
        "PROP|AssetStudio|AssetStudio.Mesh.LazyLoadMeshData|System.Boolean",
        "PROP|AssetStudio|AssetStudio.ResourceReader.EnableXorInversionHeuristic|System.Boolean",
        "PROP|AssetStudio|AssetStudio.UnityFsBlockStream.GlobalMaxCachedBytes|System.Int64"
    };

    // Concrete types that hold non-owning references, parent-managed internal holders, DTO payloads,
    // or awaited task handles whose lifetime is deterministically released by their owning coordinator/scope.
    private static readonly string[] AllowedNonOwningDisposableFieldHolders =
    {
        "AssetStudio.Analysis|AssetStudio.Analysis.ProjectAnalysisService/ProjectLockEntry|<Semaphore>k__BackingField:SemaphoreSlim",
        "AssetStudio.Avalonia|AssetStudio.Avalonia.AvaloniaD3D11PreviewSurfaceBackend|_surface:CompositionDrawingSurface,_pendingSurfaceDispose:CompositionDrawingSurface",
        "AssetStudio.Avalonia|AssetStudio.Avalonia.AvaloniaVulkanCompositionBackend|_surface:CompositionDrawingSurface",
        "AssetStudio.Avalonia|AssetStudio.Avalonia.Composition.ApplicationCompositionOptions|<TaskCenterService>k__BackingField:TaskCenterService,<ProjectManagerStore>k__BackingField:ProjectManagerStore,<SessionRecovery>k__BackingField:SessionRecoveryService,<SharedPreviewDevicePool>k__BackingField:SharedPreviewDevicePool,<MemoryBudget>k__BackingField:MemoryBudgetTracker",
        "AssetStudio.Avalonia|AssetStudio.Avalonia.Composition.ProjectSessionScopeFactory|_applicationScope:ApplicationScope",
        "AssetStudio.Avalonia|AssetStudio.Avalonia.Composition.ProjectSessionScopeOptions|<AssetsManager>k__BackingField:AssetsManager,<SqliteIndexCache>k__BackingField:SQLiteProjectIndexCache,<AssetLoadingService>k__BackingField:AssetLoadingService",
        "AssetStudio.Avalonia|AssetStudio.Avalonia.Composition.RenderDeviceScopeFactory|_applicationScope:ApplicationScope",
        "AssetStudio.Avalonia|AssetStudio.Avalonia.Composition.SettingsService|_store:ProjectManagerStore",
        "AssetStudio.Avalonia|AssetStudio.Avalonia.Controls.VideoPlayerControl/PlayerHandle|<Player>k__BackingField:FFmpegMediaPlayer",
        "AssetStudio.Avalonia|AssetStudio.Avalonia.Controls.VideoPlayerControl/VideoRendererSlot|Renderer:IVideoRenderer",
        "AssetStudio.Avalonia|AssetStudio.Avalonia.SceneSurfaceOwner|<Current>k__BackingField:PreviewGpuSurface",
        "AssetStudio.Avalonia|AssetStudio.Avalonia.Services.AvaloniaDialogService|_compositionRoot:ApplicationCompositionRoot",
        "AssetStudio.Avalonia|AssetStudio.Avalonia.Services.Editing.MaterialTextureResolutionContext|<AssetsManager>k__BackingField:AssetsManager",
        "AssetStudio.Avalonia|AssetStudio.Avalonia.Services.Export.SceneExportCandidateService/CandidateAccumulator|_assetsManager:AssetsManager",
        "AssetStudio.Avalonia|AssetStudio.Avalonia.Services.Export.SceneExportCoordinator/ScriptSpawnPrefabResolver|_assetsManager:AssetsManager",
        "AssetStudio.Avalonia|AssetStudio.Avalonia.Services.FFmpegAudioPreviewBackend/PlayerHandle|Player:FFmpegMediaPlayer",
        "AssetStudio.Avalonia|AssetStudio.Avalonia.Services.Lifecycle.ActiveProjectSessionChangedEventArgs|<PreviousSession>k__BackingField:ManagedProjectSession,<CurrentSession>k__BackingField:ManagedProjectSession",
        "AssetStudio.Avalonia|AssetStudio.Avalonia.Services.Lifecycle.ExternalMiddlewareSessionLaunch|<ViewModel>k__BackingField:ExternalMiddlewareViewModel",
        "AssetStudio.Avalonia|AssetStudio.Avalonia.Services.Lifecycle.GlobalSearchSessionPlan|<ViewModel>k__BackingField:GlobalSearchDialogViewModel",
        "AssetStudio.Avalonia|AssetStudio.Avalonia.Services.Lifecycle.ProjectSessionClosedEventArgs|<ClosedSession>k__BackingField:ManagedProjectSession,<NextActiveSession>k__BackingField:ManagedProjectSession",
        "AssetStudio.Avalonia|AssetStudio.Avalonia.Services.Lifecycle.ProjectSessionCoordinator|_applicationScope:ApplicationScope,_sessionScope:ProjectSessionScope,_workspaceScope:WorkspaceScope,_sessionService:ProjectSessionCoordinatorService,_previewResolutionService:PreviewResolutionCoordinatorService",
        "AssetStudio.Avalonia|AssetStudio.Avalonia.Services.OpenGl.OpenGlBufferAllocator|<resources>P:OpenGlResourceTable",
        "AssetStudio.Avalonia|AssetStudio.Avalonia.Services.OpenGl.OpenGlOffscreenContext/WindowsWglContext/WindowWorkItem|Done:ManualResetEventSlim",
        "AssetStudio.Avalonia|AssetStudio.Avalonia.Services.OpenGl.OpenGlPipelineCompiler|<resources>P:OpenGlResourceTable",
        "AssetStudio.Avalonia|AssetStudio.Avalonia.Services.OpenGl.OpenGlPreviewDevice/PresentSlot|<device>P:OpenGlPreviewDevice,<viewport>P:Viewport",
        "AssetStudio.Avalonia|AssetStudio.Avalonia.Services.OpenGl.OpenGlTextureUploader|<_context>P:OpenGlOffscreenContext,<resources>P:OpenGlResourceTable",
        "AssetStudio.Avalonia|AssetStudio.Avalonia.Services.ParticleSystemSimulator|<Document>k__BackingField:ParticleEffectDocument",
        "AssetStudio.Avalonia|AssetStudio.Avalonia.Services.Preview.AnimatorToolsHostCallbacks|<AssetsManager>k__BackingField:AssetsManager",
        "AssetStudio.Avalonia|AssetStudio.Avalonia.Services.Preview.AudioVideoPreviewCoordinator/SessionCtsHolder|Cts:CancellationTokenSource",
        "AssetStudio.Avalonia|AssetStudio.Avalonia.Services.Preview.MaterialPreviewHostCallbacks|<AssetsManager>k__BackingField:AssetsManager,<SqliteCache>k__BackingField:SQLiteProjectIndexCache",
        "AssetStudio.Avalonia|AssetStudio.Avalonia.Services.Preview.NonMeshPreviewPreparationResult|<ParticleDocument>k__BackingField:ParticleEffectDocument,<UiDocument>k__BackingField:UiPreviewDocument",
        "AssetStudio.Avalonia|AssetStudio.Avalonia.Services.Preview.Pipeline.PreviewPipelineContext|<Session>k__BackingField:PreviewSession,<SharedDevicePool>k__BackingField:SharedPreviewDevicePool",
        "AssetStudio.Avalonia|AssetStudio.Avalonia.Services.Preview.Pipeline.PreviewPipelineRunner|_lifecycle:PreviewLifecycleCoordinator,_sharedDevicePool:SharedPreviewDevicePool",
        "AssetStudio.Avalonia|AssetStudio.Avalonia.Services.Preview.Pipeline.PreviewSession/SessionProgressSinkAdapter|_session:PreviewSession",
        "AssetStudio.Avalonia|AssetStudio.Avalonia.Services.Preview.Pipeline.SharedPreviewDevicePool/PooledDeviceEntry|<Device>k__BackingField:IShaderPreviewDevice",
        "AssetStudio.Avalonia|AssetStudio.Avalonia.Services.Preview.Pipeline.SharedPreviewDevicePool/PooledShaderPreviewRendererFactory|_pool:SharedPreviewDevicePool",
        "AssetStudio.Avalonia|AssetStudio.Avalonia.Services.Preview.PreparedMonoBehaviourPreviewOutcome|<Font>k__BackingField:PreparedTmpFontPreviewResult",
        "AssetStudio.Avalonia|AssetStudio.Avalonia.Services.Preview.Providers.SdkExtensionPreviewProviderAdapter/SdkDecodedFrameHolder|<Frame>k__BackingField:ExtensionPreviewFrame",
        "AssetStudio.Avalonia|AssetStudio.Avalonia.Services.Preview.Providers.SdkExtensionPreviewProviderAdapter|_runtimeManager:PluginRuntimeManager",
        "AssetStudio.Avalonia|AssetStudio.Avalonia.Services.Preview.Providers.SdkExtensionPreviewRegistrySynchronizer|_runtimeManager:PluginRuntimeManager",
        "AssetStudio.Avalonia|AssetStudio.Avalonia.Services.Preview.SceneParticlePreviewPreparationResult|<Document>k__BackingField:ParticleEffectDocument",
        "AssetStudio.Avalonia|AssetStudio.Avalonia.Services.Preview.SceneUiPreviewPreparationResult|<Document>k__BackingField:UiPreviewDocument",
        "AssetStudio.Avalonia|AssetStudio.Avalonia.Services.Preview.StructuredAssetPreviewCoordinator/InspectorCtsHolder|_cts:CancellationTokenSource",
        "AssetStudio.Avalonia|AssetStudio.Avalonia.Services.PreviewResolutionContext|<Resources>k__BackingField:OwnedResourceScope",
        "AssetStudio.Avalonia|AssetStudio.Avalonia.Services.ProjectSessionActivation|<Resources>k__BackingField:OwnedResourceScope",
        "AssetStudio.Avalonia|AssetStudio.Avalonia.Services.Scene3D.Scene3DEnvironmentCoordinator|_state:Scene3DShaderViewSessionState",
        "AssetStudio.Avalonia|AssetStudio.Avalonia.Services.Scene3D.Scene3DInteractionCoordinator|_state:Scene3DSessionState",
        "AssetStudio.Avalonia|AssetStudio.Avalonia.Services.Scene3D.Scene3DShaderRecycleResetState|<Worker>k__BackingField:Scene3DShaderViewWorker",
        "AssetStudio.Avalonia|AssetStudio.Avalonia.Services.Scene3D.SceneAnimationController|<_state>P:SceneAnimationState",
        "AssetStudio.Avalonia|AssetStudio.Avalonia.Services.Scene3D.SceneDynamicMeshUploader/Upload|Worker:Scene3DShaderViewWorker",
        "AssetStudio.Avalonia|AssetStudio.Avalonia.Services.Scene3D.SceneDynamicMeshUploader|<state>P:Scene3DShaderViewSessionState",
        "AssetStudio.Avalonia|AssetStudio.Avalonia.Services.Scene3D.SceneFrameBuilder|<_state>P:Scene3DShaderViewSessionState",
        "AssetStudio.Avalonia|AssetStudio.Avalonia.Services.Scene3D.SceneIncrementalUploads|<_state>P:Scene3DShaderViewSessionState",
        "AssetStudio.Avalonia|AssetStudio.Avalonia.Services.Scene3D.SceneShaderWaveExecution|<_state>P:Scene3DShaderViewSessionState",
        "AssetStudio.Avalonia|AssetStudio.Avalonia.Services.Scene3D.SceneStreamState/Activity|Source:CancellationTokenSource",
        "AssetStudio.Avalonia|AssetStudio.Avalonia.Services.Scene3D.SceneStreamState/GlSyncSlot/Request|_cts:CancellationTokenSource",
        "AssetStudio.Avalonia|AssetStudio.Avalonia.Services.Scene3DComputeDispatchCoordinator|_device:IShaderPreviewDevice,_graph:Scene3DRenderGraph",
        "AssetStudio.Avalonia|AssetStudio.Avalonia.Services.Scene3DLoading.AssetDiskPathResolver|_mainAssetsManager:AssetsManager",
        "AssetStudio.Avalonia|AssetStudio.Avalonia.Services.Scene3DLoading.EphemeralObjectMaterializer|_mainAssetsManager:AssetsManager,_bundleStore:EphemeralBundleStore",
        "AssetStudio.Avalonia|AssetStudio.Avalonia.Services.Scene3DLoading.Scene3DDependencyPreloader|_bundleStore:EphemeralBundleStore",
        "AssetStudio.Avalonia|AssetStudio.Avalonia.Services.Scene3DLoading.Scene3DEnvironmentAssetLoader|_mainAssetsManager:AssetsManager,_bundleStore:EphemeralBundleStore",
        "AssetStudio.Avalonia|AssetStudio.Avalonia.Services.Scene3DLoading.Scene3DMaterialBatchExecutor|_bundleStore:EphemeralBundleStore",
        "AssetStudio.Avalonia|AssetStudio.Avalonia.Services.Scene3DLoading.Scene3DMaterialPreparer|_mainAssetsManager:AssetsManager,_bundleStore:EphemeralBundleStore",
        "AssetStudio.Avalonia|AssetStudio.Avalonia.Services.Scene3DLoading.Scene3DMeshBatchLoader|_mainAssetsManager:AssetsManager,_bundleStore:EphemeralBundleStore",
        "AssetStudio.Avalonia|AssetStudio.Avalonia.Services.Scene3DLoading.Scene3DTerrainMaterialLoader|_mainAssetsManager:AssetsManager,_bundleStore:EphemeralBundleStore",
        "AssetStudio.Avalonia|AssetStudio.Avalonia.Services.Scene3DWalkCharacterAnimator|_asset:Scene3DWalkCharacterAsset",
        "AssetStudio.Avalonia|AssetStudio.Avalonia.Services.Scene3DWalkController|_cachedCameraPoseIndex:Scene3DColliderIndex",
        "AssetStudio.Avalonia|AssetStudio.Avalonia.Services.SceneFrameReadback|_device:IShaderPreviewDevice",
        "AssetStudio.Avalonia|AssetStudio.Avalonia.Services.Settings.SettingsCoordinator|_store:ProjectManagerStore",
        "AssetStudio.Avalonia|AssetStudio.Avalonia.Services.TaskCenterService/TaskRecord|<Cts>k__BackingField:CancellationTokenSource",
        "AssetStudio.Avalonia|AssetStudio.Avalonia.Services.VideoPlayerTeardownQueue/ReusableTeardownExecutor|_pendingDoneGate:ManualResetEventSlim",
        "AssetStudio.Avalonia|AssetStudio.Avalonia.Services.VideoPreviewSessionCoordinator/InFlightPreparation|<Cts>k__BackingField:CancellationTokenSource",
        "AssetStudio.Avalonia|AssetStudio.Avalonia.Services.Vulkan.VulkanCommandBatch|<context>P:VulkanContext",
        "AssetStudio.Avalonia|AssetStudio.Avalonia.Services.Vulkan.VulkanPipelineLayouts|<context>P:VulkanContext",
        "AssetStudio.Avalonia|AssetStudio.Avalonia.Services.Vulkan.VulkanPipelineLibrary|<context>P:VulkanContext",
        "AssetStudio.Avalonia|AssetStudio.Avalonia.Services.Vulkan.VulkanRenderTargetCache|<context>P:VulkanContext",
        "AssetStudio.Avalonia|AssetStudio.Avalonia.Services.Vulkan.VulkanResourceRetirement|<context>P:VulkanContext",
        "AssetStudio.Avalonia|AssetStudio.Avalonia.Services.Vulkan.VulkanUploadRing|<context>P:VulkanContext",
        "AssetStudio.Avalonia|AssetStudio.Avalonia.ViewModels.ProjectEditorViewModel|_store:ProjectManagerStore",
        "AssetStudio.Avalonia|AssetStudio.Avalonia.ViewModels.ShaderPreviewViewModel/PendingRendererHandoff|_renderer:IShaderPreviewRenderer,_poolRef:OwnedPoolRef",
        "AssetStudio.Avalonia|AssetStudio.Avalonia.ViewModels.WorkspaceTabItemViewModel|_owner:WorkspaceTabsViewModel",
        "AssetStudio.CLI|AssetStudio.CLI.CliSceneExport/SceneCommand|<stdout>P:TextWriter,<stderr>P:TextWriter",
        "AssetStudio.CLI|AssetStudio.CLI.CliSceneExport/SceneInputPreparation|<manager>P:AssetsManager",
        "AssetStudio.Modding|AssetStudio.Modding.AssetBatchExportOptions|<AssetsManager>k__BackingField:AssetsManager",
        "AssetStudio.Modding|AssetStudio.Modding.ContextualModelExport/Hierarchy|<manager>P:AssetsManager",
        "AssetStudio.Modding|AssetStudio.Modding.MaterialPreviewBuilder|assetsManager:AssetsManager",
        "AssetStudio.Modding|AssetStudio.Modding.ProjectPreloadWindow/CtsLease|<Cts>k__BackingField:CancellationTokenSource",
        "AssetStudio.Modding|AssetStudio.Modding.ProjectPreviewCache/PendingTextureEncode|<SqliteCache>k__BackingField:SQLiteProjectIndexCache,<Snapshot>k__BackingField:SKBitmap",
        "AssetStudio.Modding|AssetStudio.Modding.ProjectPreviewCache/ProjectEncodeState|<Cts>k__BackingField:CancellationTokenSource",
        "AssetStudio.ProjectStorage|AssetStudio.ProjectStorage.ProjectLaunchContext|<Store>k__BackingField:ProjectManagerStore",
        "AssetStudio.Scripting|AssetStudio.Scripting.Il2CppBinaryReader/BinaryImageView|<Stream>k__BackingField:FileStream",
        "AssetStudio.Scripting|AssetStudio.Scripting.Il2CppMetadataReader/TypeRenderContext|<Stream>k__BackingField:FileStream",
        "AssetStudio.Scripting|AssetStudio.Scripting.Il2CppMetadataReader/TypeResolutionContext|_stream:FileStream",
        "AssetStudio.Sdk|AssetStudio.Extensions.ExtensionCodecRequest|<InputPayload>k__BackingField:OwnedBufferLease",
        "AssetStudio.Sdk|AssetStudio.Extensions.ExtensionEditRequest|<SourcePayload>k__BackingField:OwnedBufferLease",
        "AssetStudio.Sdk|AssetStudio.Extensions.ExtensionExportRequest|<SourcePayload>k__BackingField:OwnedBufferLease",
        "AssetStudioUtility|AssetStudio.AnimationExport.ImportedAnimationClipWriter|<writer>P:TextWriter",
        "AssetStudioUtility|AssetStudio.AnimationExport.NativeAnimationClipWriter|<writer>P:TextWriter",
        "AssetStudioUtility|AssetStudio.AnimationExport.UnityAnimationYaml|<writer>P:TextWriter",
        "AssetStudioUtility|AssetStudio.AnimationPreview.AnimationTargetPreviewCache`1/InFlightEntry|<SharedCts>k__BackingField:CancellationTokenSource",
        "AssetStudioUtility|AssetStudio.BatchExport.BatchExportEngine|_assetsManager:AssetsManager",
        "AssetStudioUtility|AssetStudio.BatchExport.BatchExportRequest|<ProgressWriter>k__BackingField:TextWriter,<ErrorWriter>k__BackingField:TextWriter",
        "AssetStudioUtility|AssetStudio.Extensions.PluginLoadResult|<Handle>k__BackingField:LoadedPluginHandle",
        "AssetStudioUtility|AssetStudio.Extensions.PluginRuntimeManager/ExtensionCodecBlockCompressionBridge|_codec:IExtensionCodec",
        "AssetStudioUtility|AssetStudio.Extensions.PluginRuntimeManager/OutOfProcessCodecBlockCompressionBridge|_manager:PluginRuntimeManager",
        "AssetStudioUtility|AssetStudio.Extensions.PluginRuntimeManager/PluginSlot|<Handle>k__BackingField:LoadedPluginHandle",
        "AssetStudioUtility|AssetStudio.Extensions.RegisteredExtensionEntry|<Instance>k__BackingField:IAssetStudioExtension,<InitializationGate>k__BackingField:SemaphoreSlim",
        "AssetStudioUtility|AssetStudio.ExternalMiddleware.Video.CriUsmParser/StreamWriterState|<Stream>k__BackingField:FileStream",
        "AssetStudioUtility|AssetStudio.FbxSharpieExporter|_objectsWriter:FbxStreamWriter",
        "AssetStudioUtility|AssetStudio.Fsb5VorbisReconstructor/OggStreamWriter|_output:MemoryStream,_body:MemoryStream",
        "AssetStudioUtility|AssetStudio.ObjectExportService/LazyExportResolverContext|_manager:AssetsManager",
        "AssetStudioUtility|AssetStudio.SceneDependencyClosureRequest|<AssetsManager>k__BackingField:AssetsManager",
        "AssetStudioUtility|AssetStudio.SceneDependencyClosureResolver/ClosureSession|_assetsManager:AssetsManager",
        "AssetStudioUtility|AssetStudio.SceneDependencyLoader|assetsManager:AssetsManager",
        "AssetStudioUtility|AssetStudio.SpriteHelper/AtlasCacheEntry|Image:SKBitmap",
        "AssetStudioUtility|AssetStudio.TypeTreeJsonWriter/CompactCollectionConverter|<output>P:CollectionBudgetWriter",
        "AssetStudioUtility|AssetStudio.UnityProjectExporterService/ExportState|_cachedAssetsManager:AssetsManager",
        "AssetStudioUtility|SpirV.Reader|reader_:BinaryReader",
        "AssetStudio|AssetStudio.Adapters.GameVariantOpenContext|<Stream>k__BackingField:Stream",
        "AssetStudio|AssetStudio.AssetContainerLoader|<Manager>k__BackingField:AssetsManager",
        "AssetStudio|AssetStudio.AssetFileRegistry|<manager>P:AssetsManager",
        "AssetStudio|AssetStudio.AssetHandleMaterializer|<manager>P:AssetsManager",
        "AssetStudio|AssetStudio.AssetLoadConcurrency/GateEntry|<Semaphore>k__BackingField:SemaphoreSlim",
        "AssetStudio|AssetStudio.AssetLoadPipeline|manager:AssetsManager",
        "AssetStudio|AssetStudio.AssetLoadQueue|<manager>P:AssetsManager",
        "AssetStudio|AssetStudio.AssetObjectReader|<manager>P:AssetsManager",
        "AssetStudio|AssetStudio.AssetReferenceLinker|<manager>P:AssetsManager",
        "AssetStudio|AssetStudio.BundleFile/PooledFileHandleStream/PoolEntry|Handle:SafeFileHandle",
        "AssetStudio|AssetStudio.CatalogDependencyLoader|<manager>P:AssetsManager",
        "AssetStudio|AssetStudio.CompositeStringKeyTransformProvider/SearchContext|stream:Stream",
        "AssetStudio|AssetStudio.Containers.ChunkedCatalogVfsRegistry/CachedReaderEntry|<Reader>k__BackingField:ChunkedCatalogVfsReader",
        "AssetStudio|AssetStudio.DecompressedBundleCache/RefCountedSemaphore|Semaphore:SemaphoreSlim",
        "AssetStudio|AssetStudio.Editing.ExternalResourcePatchRequest|<PayloadStream>k__BackingField:Stream",
        "AssetStudio|AssetStudio.Editing.FileEditOperation|_stream:Stream",
        "AssetStudio|AssetStudio.Editing.MeshResourceArchive|_blocks:Stream",
        "AssetStudio|AssetStudio.Editing.MeshStreamingResourceArchive|<BlocksStream>k__BackingField:Stream",
        "AssetStudio|AssetStudio.Editing.SerializedFileStreamObjectContext|<FileStream>k__BackingField:Stream",
        "AssetStudio|AssetStudio.ExternalFileResolver|<manager>P:AssetsManager",
        "AssetStudio|AssetStudio.ExternalTypeTreeLoader|<manager>P:AssetsManager",
        "AssetStudio|AssetStudio.ImportedSpilledFlatMesh|<Store>k__BackingField:ExportBinaryBlobStore",
        "AssetStudio|AssetStudio.ImportedTexture|_blobStore:ExportBinaryBlobStore",
        "AssetStudio|AssetStudio.IsolatedAssetIndexWorker|<manager>P:AssetsManager",
        "AssetStudio|AssetStudio.LazyAssetIndexer|<manager>P:AssetsManager",
        "AssetStudio|AssetStudio.MemoryBudgetTracker/ConcurrencyWaiter|CancellationRegistration:CancellationTokenRegistration",
        "AssetStudio|AssetStudio.MemoryBudgetTracker/MemoryWaiter|CancellationRegistration:CancellationTokenRegistration",
        "AssetStudio|AssetStudio.Object|reader:ObjectReader",
        "AssetStudio|AssetStudio.OodleBlockCompressionProvider/NativeOodleBinding|<LibraryHandle>k__BackingField:SafeNativeLibraryHandle",
        "AssetStudio|AssetStudio.ResourceAccessCoordinator/Waiter|<CancellationRegistration>k__BackingField:CancellationTokenRegistration",
        "AssetStudio|AssetStudio.ResourceReaderRegistry/Replacement|ReplacementReader:BinaryReader,Previous:BinaryReader",
        "AssetStudio|AssetStudio.ResourceReaderRegistry|<manager>P:AssetsManager",
        "AssetStudio|AssetStudio.ResourceReader|reader:BinaryReader",
        "AssetStudio|AssetStudio.SerializedFileLoader|<manager>P:AssetsManager",
        "AssetStudio|AssetStudio.SerializedFile|assetsManager:AssetsManager,reader:FileReader",
        "AssetStudio|AssetStudio.StreamFile|stream:Stream",
        "AssetStudio|AssetStudio.UnityFsEditLayout|_source:Stream",
        "AssetStudio|AssetStudio.UnityVersionResolver|<manager>P:AssetsManager",
        "AssetStudio|AssetStudio.ZipStoredEntryIndex|_source:Stream",
        "AssetStudio|SevenZip.Compression.LZ.OutWindow|_stream:Stream",
        "AssetStudio|SevenZip.Compression.RangeCoder.Decoder|Stream:Stream"
    };

    private static readonly HashSet<string> MutableCollectionElements = new(StringComparer.Ordinal)
    {
        "System.Collections.Generic.HashSet`1",
        "System.Collections.Generic.Dictionary`2",
        "System.Collections.Generic.List`1",
        "System.Collections.Generic.Queue`1",
        "System.Collections.Generic.Stack`1"
    };

    private static readonly HashSet<string> AvaloniaUiRootTypes = new(StringComparer.Ordinal)
    {
        "Avalonia.Controls.Control",
        "Avalonia.Controls.Window",
        "Avalonia.Controls.TopLevel",
        "Avalonia.Application"
    };

    [Fact]
    public void DomainLibraries_CompiledAssembliesAndIl_HaveZeroUiOrCliReferences()
    {
        var readerParameters = CreateReaderParameters();
        var violations = new List<string>();

        foreach (string assemblyName in DomainLibraryAssemblies)
        {
            string dllPath = Path.Combine(AppContext.BaseDirectory, assemblyName + ".dll");
            Assert.True(File.Exists(dllPath), $"Expected compiled assembly not found: '{dllPath}'.");

            using AssemblyDefinition assembly = AssemblyDefinition.ReadAssembly(dllPath, readerParameters);

            foreach (AssemblyNameReference asmRef in assembly.MainModule.AssemblyReferences)
            {
                if (IsForbiddenDomainReference(asmRef.Name))
                {
                    violations.Add($"{assemblyName} assembly reference -> {asmRef.Name}");
                }
            }

            foreach (TypeDefinition topType in assembly.MainModule.Types)
            {
                foreach (TypeDefinition type in EnumerateTypes(topType))
                {
                    foreach (string reference in CollectTypeReferences(type))
                    {
                        if (IsForbiddenDomainType(reference))
                        {
                            violations.Add($"{assemblyName} {type.FullName} -> {reference}");
                            break;
                        }
                    }
                }
            }
        }

        Assert.True(
            violations.Count == 0,
            $"Domain libraries must not reference UI, graphics host, or CLI assemblies/types:{Environment.NewLine}{string.Join(Environment.NewLine, violations)}");
    }

    [Fact]
    public void CliAssembly_HasZeroVisualOrGuiDependencies()
    {
        string repoRoot = LocateRepositoryRoot();
        string cliCsproj = Path.Combine(repoRoot, "AssetStudio.CLI", "AssetStudio.CLI.csproj");
        Assert.True(File.Exists(cliCsproj));

        XDocument doc = XDocument.Load(cliCsproj);
        var csprojViolations = new List<string>();

        foreach (string? projectRef in doc.Descendants("ProjectReference").Select(static e => (string?)e.Attribute("Include")))
        {
            if (string.IsNullOrWhiteSpace(projectRef))
            {
                continue;
            }

            string refName = Path.GetFileNameWithoutExtension(projectRef.Replace('\\', '/'));
            if (IsForbiddenVisualOrGuiAssembly(refName))
            {
                csprojViolations.Add($"ProjectReference -> {refName}");
            }
        }

        foreach (string? packageRef in doc.Descendants("PackageReference").Select(static e => (string?)e.Attribute("Include")))
        {
            if (!string.IsNullOrWhiteSpace(packageRef) && IsForbiddenVisualOrGuiAssembly(packageRef))
            {
                csprojViolations.Add($"PackageReference -> {packageRef}");
            }
        }

        Assert.True(
            csprojViolations.Count == 0,
            $"AssetStudio.CLI.csproj must not reference visual or GUI dependencies:{Environment.NewLine}{string.Join(Environment.NewLine, csprojViolations)}");

        string dllPath = Path.Combine(AppContext.BaseDirectory, "AssetStudio.CLI.dll");
        Assert.True(File.Exists(dllPath));

        using AssemblyDefinition cliAssembly = AssemblyDefinition.ReadAssembly(dllPath, CreateReaderParameters());
        var ilViolations = new List<string>();

        foreach (AssemblyNameReference asmRef in cliAssembly.MainModule.AssemblyReferences)
        {
            if (IsForbiddenVisualOrGuiAssembly(asmRef.Name))
            {
                ilViolations.Add($"AssemblyReference -> {asmRef.Name}");
            }
        }

        foreach (TypeDefinition topType in cliAssembly.MainModule.Types)
        {
            foreach (TypeDefinition type in EnumerateTypes(topType))
            {
                foreach (string reference in CollectTypeReferences(type))
                {
                    if (IsForbiddenVisualOrGuiType(reference) || IsMainWindowType(reference))
                    {
                        ilViolations.Add($"{type.FullName} -> {reference}");
                        break;
                    }
                }
            }
        }

        Assert.True(
            ilViolations.Count == 0,
            $"AssetStudio.CLI.dll must not reference visual, GUI, Window, Control, or MainWindow types:{Environment.NewLine}{string.Join(Environment.NewLine, ilViolations)}");
    }

    [Fact]
    public void GuiAssembly_HasZeroCliExclusiveDependencies()
    {
        string repoRoot = LocateRepositoryRoot();
        string guiCsproj = Path.Combine(repoRoot, "AssetStudio.Avalonia", "AssetStudio.Avalonia.csproj");
        Assert.True(File.Exists(guiCsproj));

        XDocument doc = XDocument.Load(guiCsproj);
        foreach (string? projectRef in doc.Descendants("ProjectReference").Select(static e => (string?)e.Attribute("Include")))
        {
            if (string.IsNullOrWhiteSpace(projectRef))
            {
                continue;
            }

            string refName = Path.GetFileNameWithoutExtension(projectRef.Replace('\\', '/'));
            Assert.False(
                string.Equals(refName, "AssetStudio.CLI", StringComparison.OrdinalIgnoreCase),
                "AssetStudio.Avalonia.csproj must not reference AssetStudio.CLI.");
        }

        string dllPath = Path.Combine(AppContext.BaseDirectory, "AssetStudio.Avalonia.dll");
        Assert.True(File.Exists(dllPath));

        using AssemblyDefinition guiAssembly = AssemblyDefinition.ReadAssembly(dllPath, CreateReaderParameters());
        var violations = new List<string>();

        foreach (AssemblyNameReference asmRef in guiAssembly.MainModule.AssemblyReferences)
        {
            if (string.Equals(asmRef.Name, "AssetStudio.CLI", StringComparison.OrdinalIgnoreCase))
            {
                violations.Add($"AssemblyReference -> {asmRef.Name}");
            }
        }

        foreach (TypeDefinition topType in guiAssembly.MainModule.Types)
        {
            foreach (TypeDefinition type in EnumerateTypes(topType))
            {
                foreach (string reference in CollectTypeReferences(type))
                {
                    if (IsCliExclusiveType(reference))
                    {
                        violations.Add($"{type.FullName} -> {reference}");
                        break;
                    }
                }
            }
        }

        Assert.True(
            violations.Count == 0,
            $"AssetStudio.Avalonia.dll must not reference AssetStudio.CLI or CLI-exclusive types:{Environment.NewLine}{string.Join(Environment.NewLine, violations)}");
    }

    [Fact]
    public void CompiledAssemblies_HaveZeroProjectCycles_AndNoNewNamespaceCycles()
    {
        string repoRoot = LocateRepositoryRoot();
        var projectAdjacency = LoadProjectAdjacency(repoRoot);
        Assert.Equal(AllSolutionProjects.Length, projectAdjacency.Count);

        List<string[]> projectCycles = FindStronglyConnectedCycles(projectAdjacency);
        Assert.True(
            projectCycles.Count == 0,
            $"Solution projects must form an acyclic DAG, found cycles:{Environment.NewLine}{string.Join(Environment.NewLine, projectCycles.Select(static c => string.Join(" <-> ", c)))}");

        var readerParameters = CreateReaderParameters();

        foreach (string assemblyName in AcyclicNonAvaloniaAssemblies)
        {
            string dllPath = Path.Combine(AppContext.BaseDirectory, assemblyName + ".dll");
            Assert.True(File.Exists(dllPath));

            using AssemblyDefinition assembly = AssemblyDefinition.ReadAssembly(dllPath, readerParameters);
            List<string[]> cycles = FindSameAssemblyNamespaceCycles(assembly);
            Assert.True(
                cycles.Count == 0,
                $"Assembly '{assemblyName}' must have zero namespace cycles, found:{Environment.NewLine}{string.Join(Environment.NewLine, cycles.Select(static c => string.Join(", ", c)))}");
        }

        AssertExactCyclicNamespaceSet("AssetStudio", AllowedAssetStudioCyclicNamespaces, readerParameters);
        AssertExactCyclicNamespaceSet("AssetStudioUtility", AllowedAssetStudioUtilityCyclicNamespaces, readerParameters);
        AssertExactCyclicNamespaceSet("AssetStudio.Avalonia", AllowedAvaloniaCyclicNamespaces, readerParameters);
    }

    [Fact]
    public void DomainAndExtractedServices_HaveZeroMainWindowDependencies()
    {
        var readerParameters = CreateReaderParameters();
        var violations = new List<string>();

        foreach (string assemblyName in DomainLibraryAssemblies.Concat(new[] { "AssetStudio.CLI" }))
        {
            string dllPath = Path.Combine(AppContext.BaseDirectory, assemblyName + ".dll");
            Assert.True(File.Exists(dllPath));

            using AssemblyDefinition assembly = AssemblyDefinition.ReadAssembly(dllPath, readerParameters);
            foreach (TypeDefinition topType in assembly.MainModule.Types)
            {
                foreach (TypeDefinition type in EnumerateTypes(topType))
                {
                    foreach (string reference in CollectTypeReferences(type))
                    {
                        if (IsMainWindowType(reference))
                        {
                            violations.Add($"{assemblyName} {type.FullName} -> {reference}");
                            break;
                        }
                    }
                }
            }
        }

        string avaloniaPath = Path.Combine(AppContext.BaseDirectory, "AssetStudio.Avalonia.dll");
        Assert.True(File.Exists(avaloniaPath));
        using AssemblyDefinition avalonia = AssemblyDefinition.ReadAssembly(avaloniaPath, readerParameters);

        string[] isolatedPrefixes =
        {
            "AssetStudio.Avalonia.Services",
            "AssetStudio.Avalonia.ViewModels",
            "AssetStudio.Avalonia.Presentation",
            "AssetStudio.Avalonia.Controls"
        };

        var inspected = 0;
        foreach (TypeDefinition topType in avalonia.MainModule.Types)
        {
            if (!isolatedPrefixes.Any(prefix => IsInNamespaceOrChild(topType.Namespace, prefix)))
            {
                continue;
            }

            foreach (TypeDefinition type in EnumerateTypes(topType))
            {
                inspected++;
                foreach (string reference in CollectTypeReferences(type))
                {
                    if (IsMainWindowType(reference))
                    {
                        violations.Add($"AssetStudio.Avalonia {type.FullName} -> {reference}");
                        break;
                    }
                }
            }
        }

        Assert.True(inspected >= 100, $"Expected broad inspection of Services/ViewModels/Presentation/Controls, inspected {inspected}.");
        Assert.True(
            violations.Count == 0,
            $"Domain libs, CLI, Services, ViewModels, Presentation, and Controls must not reference MainWindow:{Environment.NewLine}{string.Join(Environment.NewLine, violations)}");
    }

    [Fact]
    public void MutableGlobalStaticState_AcrossAllShippedAssemblies_MatchesStrictAllowlist()
    {
        var readerParameters = CreateReaderParameters();
        var actual = new HashSet<string>(StringComparer.Ordinal);

        foreach (string assemblyName in AllShippedAssemblies)
        {
            string dllPath = Path.Combine(AppContext.BaseDirectory, assemblyName + ".dll");
            Assert.True(File.Exists(dllPath));

            using AssemblyDefinition assembly = AssemblyDefinition.ReadAssembly(dllPath, readerParameters);
            foreach (TypeDefinition topType in assembly.MainModule.Types)
            {
                foreach (TypeDefinition type in EnumerateTypes(topType))
                {
                    if (IsCompilerGenerated(type))
                    {
                        continue;
                    }

                    foreach (FieldDefinition field in type.Fields)
                    {
                        if (!field.IsStatic || field.HasConstant || IsCompilerGenerated(field))
                        {
                            continue;
                        }

                        if (!field.IsPublic && !field.IsAssembly && !field.IsFamily && !field.IsFamilyOrAssembly && !field.IsFamilyAndAssembly)
                        {
                            continue;
                        }

                        if (!field.IsInitOnly)
                        {
                            actual.Add($"FIELD|{assemblyName}|{type.FullName}.{field.Name}|{field.FieldType.FullName}");
                        }
                        else if (field.FieldType is GenericInstanceType genericFieldType
                                 && MutableCollectionElements.Contains(genericFieldType.ElementType.FullName))
                        {
                            actual.Add($"COL|{assemblyName}|{type.FullName}.{field.Name}|{field.FieldType.FullName}");
                        }
                    }

                    foreach (PropertyDefinition prop in type.Properties)
                    {
                        MethodDefinition? setter = prop.SetMethod;
                        MethodDefinition? getter = prop.GetMethod;
                        if (setter == null || !setter.IsStatic || IsCompilerGenerated(prop))
                        {
                            continue;
                        }

                        bool getterAccessible = getter != null && IsAccessibleOutsidePrivate(getter);
                        bool setterAccessible = IsAccessibleOutsidePrivate(setter);
                        if (getterAccessible && setterAccessible)
                        {
                            actual.Add($"PROP|{assemblyName}|{type.FullName}.{prop.Name}|{prop.PropertyType.FullName}");
                        }
                    }
                }
            }
        }

        AssertExactSet(
            expected: AllowedMutableGlobalStaticState,
            actual: actual,
            unexpectedLabel: "Unauthorized new mutable global static state detected",
            staleLabel: "Stale mutable global static state allowlist entries detected (tighten allowlist)");
    }

    [Fact]
    public void LifecycleOwnershipContracts_ConcreteTypesWithDisposableFields_ImplementIDisposableOrAreJustifiedNonOwners()
    {
        var readerParameters = CreateReaderParameters();
        var disposableCache = new Dictionary<string, bool>(StringComparer.Ordinal);
        var actual = new HashSet<string>(StringComparer.Ordinal);

        foreach (string assemblyName in AllShippedAssemblies)
        {
            string dllPath = Path.Combine(AppContext.BaseDirectory, assemblyName + ".dll");
            Assert.True(File.Exists(dllPath));

            using AssemblyDefinition assembly = AssemblyDefinition.ReadAssembly(dllPath, readerParameters);
            foreach (TypeDefinition topType in assembly.MainModule.Types)
            {
                foreach (TypeDefinition type in EnumerateTypes(topType))
                {
                    if (string.Equals(type.Name, "<Module>", StringComparison.Ordinal))
                    {
                        continue;
                    }

                    if ((type.IsAbstract && type.IsSealed)
                        || type.IsInterface
                        || type.IsAbstract
                        || type.IsValueType
                        || type.IsEnum
                        || IsCompilerGenerated(type))
                    {
                        continue;
                    }

                    if (ImplementsDisposable(type, disposableCache) || IsAvaloniaVisualTreeType(type))
                    {
                        continue;
                    }

                    var disposableFields = new List<string>();
                    foreach (FieldDefinition field in type.Fields)
                    {
                        if (field.IsStatic || field.HasConstant)
                        {
                            continue;
                        }

                        if (ImplementsDisposable(field.FieldType, disposableCache))
                        {
                            disposableFields.Add($"{field.Name}:{field.FieldType.Name}");
                        }
                    }

                    if (disposableFields.Count > 0)
                    {
                        actual.Add($"{assemblyName}|{type.FullName}|{string.Join(",", disposableFields)}");
                    }
                }
            }
        }

        AssertExactSet(
            expected: AllowedNonOwningDisposableFieldHolders,
            actual: actual,
            unexpectedLabel: "Concrete type owns IDisposable/IAsyncDisposable field(s) without implementing IDisposable/IAsyncDisposable",
            staleLabel: "Stale lifecycle ownership allowlist entries detected (tighten allowlist)");
    }

    [Fact]
    public void RefactoredComponents_MeetHighWaterMarkNonRegressionGuards()
    {
        string repoRoot = LocateRepositoryRoot();
        var baseline = ComplexityMetricsAndBaselineTests.ArchitectureBaselineSnapshot.RecordedInitialBaseline;

        string avaloniaDir = Path.Combine(repoRoot, "AssetStudio.Avalonia");
        string[] mainWindowFiles = Directory.GetFiles(avaloniaDir, "MainWindow*.cs", SearchOption.TopDirectoryOnly);

        int mainWindowLines = 0;
        int mainWindowFields = 0;
        int mainWindowNonConstNonEventFields = 0;
        int maxMainWindowMethodLines = 0;
        var over300Methods = new List<string>();

        foreach (string file in mainWindowFiles)
        {
            string sourceText = File.ReadAllText(file);
            mainWindowLines += ComplexityMetricsAndBaselineTests.CountPhysicalLines(sourceText);
            string relPath = Path.GetRelativePath(repoRoot, file).Replace('\\', '/');
            var scan = ComplexityMetricsAndBaselineTests.ScanSourceFile(relPath, sourceText);
            if (scan.FieldsByType.TryGetValue("AssetStudio.Avalonia.MainWindow", out var mwFields))
            {
                mainWindowFields += mwFields.Total;
                mainWindowNonConstNonEventFields += mwFields.NonConstNonEvent;
            }

            foreach (var method in scan.Methods)
            {
                if (method.ExceptionCategory == ComplexityMetricsAndBaselineTests.ComplexityExceptionCategory.GeneratedCode
                    || !string.Equals(method.TypeFullName, "AssetStudio.Avalonia.MainWindow", StringComparison.Ordinal))
                {
                    continue;
                }

                if (method.LineCount > maxMainWindowMethodLines)
                {
                    maxMainWindowMethodLines = method.LineCount;
                }

                if (method.LineCount > 300)
                {
                    over300Methods.Add($"{relPath}:{method.StartLine} ({method.LineCount} lines) {method.MethodName}");
                }
            }
        }

        double reductionPercent = (1.0 - (double)mainWindowLines / baseline.MainWindowPhysicalLines) * 100.0;
        Assert.True(reductionPercent >= 70.0, $"MainWindow line reduction must stay >= 70%, measured {reductionPercent:F2}% ({mainWindowLines} lines).");
        Assert.True(mainWindowLines <= 16_500, $"MainWindow physical lines must stay <= 16,500, measured {mainWindowLines}.");
        Assert.True(mainWindowFiles.Length <= 65, $"MainWindow partial file count must stay <= 65, measured {mainWindowFiles.Length}.");
        Assert.True(
            mainWindowFields <= 215,
            $"MainWindow total field declarator count (incl. const/event) must stay <= 215, measured {mainWindowFields} (non-const/non-event: {mainWindowNonConstNonEventFields}).");
        Assert.True(
            over300Methods.Count == 0,
            $"MainWindow must have zero methods over 300 lines (max was {maxMainWindowMethodLines}):{Environment.NewLine}{string.Join(Environment.NewLine, over300Methods)}");

        var prioritizedOver1000 = new List<string>();
        foreach (string project in AllShippedAssemblies)
        {
            string projectDir = Path.Combine(repoRoot, project);
            foreach (string csFile in Directory.EnumerateFiles(projectDir, "*.cs", SearchOption.AllDirectories))
            {
                if (ComplexityMetricsAndBaselineTests.IsBuildOutputPath(csFile))
                {
                    continue;
                }

                string relPath = Path.GetRelativePath(repoRoot, csFile).Replace('\\', '/');
                if (!ComplexityMetricsAndBaselineTests.IsPrioritizedComponent(relPath))
                {
                    continue;
                }

                string sourceText = File.ReadAllText(csFile);
                var scan = ComplexityMetricsAndBaselineTests.ScanSourceFile(relPath, sourceText);
                foreach (var method in scan.Methods)
                {
                    if (method.LineCount <= 1_000)
                    {
                        continue;
                    }

                    if (method.ExceptionCategory == ComplexityMetricsAndBaselineTests.ComplexityExceptionCategory.None)
                    {
                        prioritizedOver1000.Add($"{relPath}:{method.StartLine} ({method.LineCount} lines) {method.MethodName}");
                    }
                }
            }
        }

        Assert.True(
            prioritizedOver1000.Count == 0,
            $"Prioritized application/orchestration components must have zero methods > 1,000 lines:{Environment.NewLine}{string.Join(Environment.NewLine, prioritizedOver1000)}");

        string sdkCsproj = Path.Combine(repoRoot, "AssetStudio.Sdk", "AssetStudio.Sdk.csproj");
        XDocument sdkDoc = XDocument.Load(sdkCsproj);
        Assert.Empty(sdkDoc.Descendants("ProjectReference"));
        Assert.Empty(sdkDoc.Descendants("PackageReference"));
        Assert.Empty(sdkDoc.Descendants("Reference"));
        Assert.Empty(sdkDoc.Descendants("InternalsVisibleTo"));

        int sdkExportedCount = typeof(IAssetStudioExtension).Assembly.GetExportedTypes().Length;
        using AssemblyDefinition utilityAssembly = AssemblyDefinition.ReadAssembly(
            Path.Combine(AppContext.BaseDirectory, "AssetStudioUtility.dll"),
            CreateReaderParameters());
        int forwarderCount = utilityAssembly.MainModule.ExportedTypes.Count(static e => e.IsForwarder);
        Assert.Equal(51, sdkExportedCount);
        Assert.Equal(51, forwarderCount);
    }

    private static void AssertExactCyclicNamespaceSet(
        string assemblyName,
        IReadOnlyCollection<string> expectedCyclicNamespaces,
        ReaderParameters readerParameters)
    {
        string dllPath = Path.Combine(AppContext.BaseDirectory, assemblyName + ".dll");
        Assert.True(File.Exists(dllPath));

        using AssemblyDefinition assembly = AssemblyDefinition.ReadAssembly(dllPath, readerParameters);
        List<string[]> cycles = FindSameAssemblyNamespaceCycles(assembly);
        var actualCyclicNamespaces = new HashSet<string>(
            cycles.SelectMany(static c => c),
            StringComparer.Ordinal);

        AssertExactSet(
            expected: expectedCyclicNamespaces,
            actual: actualCyclicNamespaces,
            unexpectedLabel: $"New namespace(s) entered dependency cycle in '{assemblyName}'",
            staleLabel: $"Stale cyclic namespace allowlist entry in '{assemblyName}' (remove to tighten guard)");
    }

    private static void AssertExactSet(
        IReadOnlyCollection<string> expected,
        IReadOnlyCollection<string> actual,
        string unexpectedLabel,
        string staleLabel)
    {
        var expectedSet = new HashSet<string>(expected, StringComparer.Ordinal);
        var actualSet = new HashSet<string>(actual, StringComparer.Ordinal);

        string[] unexpected = actualSet.Except(expectedSet, StringComparer.Ordinal)
            .OrderBy(static x => x, StringComparer.Ordinal)
            .ToArray();
        string[] stale = expectedSet.Except(actualSet, StringComparer.Ordinal)
            .OrderBy(static x => x, StringComparer.Ordinal)
            .ToArray();

        Assert.True(
            unexpected.Length == 0,
            $"{unexpectedLabel} ({unexpected.Length}):{Environment.NewLine}{string.Join(Environment.NewLine, unexpected)}");
        Assert.True(
            stale.Length == 0,
            $"{staleLabel} ({stale.Length}):{Environment.NewLine}{string.Join(Environment.NewLine, stale)}");
    }

    private static Dictionary<string, List<string>> LoadProjectAdjacency(string repoRoot)
    {
        var adjacency = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var (name, relPath) in AllSolutionProjects)
        {
            string fullPath = Path.Combine(repoRoot, relPath.Replace('/', Path.DirectorySeparatorChar));
            Assert.True(File.Exists(fullPath), $"Missing project file: '{relPath}'.");
            XDocument doc = XDocument.Load(fullPath);
            adjacency[name] = doc.Descendants("ProjectReference")
                .Select(static e => (string?)e.Attribute("Include"))
                .Where(static inc => !string.IsNullOrWhiteSpace(inc))
                .Select(static inc => Path.GetFileNameWithoutExtension(inc!.Replace('\\', '/')))
                .ToList();
        }

        return adjacency;
    }

    private static List<string[]> FindSameAssemblyNamespaceCycles(AssemblyDefinition assembly)
    {
        var ownTypeToNamespace = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (TypeDefinition topType in assembly.MainModule.Types)
        {
            if (string.Equals(topType.Name, "<Module>", StringComparison.Ordinal)
                || string.IsNullOrEmpty(topType.Namespace))
            {
                continue;
            }

            ownTypeToNamespace[topType.FullName] = topType.Namespace;
        }

        var adjacency = ownTypeToNamespace.Values
            .Distinct(StringComparer.Ordinal)
            .ToDictionary(static ns => ns, static _ => new HashSet<string>(StringComparer.Ordinal), StringComparer.Ordinal);

        foreach (TypeDefinition topType in assembly.MainModule.Types)
        {
            if (string.Equals(topType.Name, "<Module>", StringComparison.Ordinal)
                || string.IsNullOrEmpty(topType.Namespace))
            {
                continue;
            }

            string sourceNamespace = topType.Namespace;
            foreach (TypeDefinition type in EnumerateTypes(topType))
            {
                foreach (string reference in CollectTypeReferences(type))
                {
                    string topLevelName = StripNestedAndGenericSuffix(reference);
                    if (ownTypeToNamespace.TryGetValue(topLevelName, out string? targetNamespace)
                        && !string.Equals(targetNamespace, sourceNamespace, StringComparison.Ordinal))
                    {
                        adjacency[sourceNamespace].Add(targetNamespace);
                    }
                }
            }
        }

        return FindStronglyConnectedCycles(adjacency.ToDictionary(
            static kv => kv.Key,
            static kv => kv.Value.OrderBy(static x => x, StringComparer.Ordinal).ToList(),
            StringComparer.Ordinal));
    }

    internal static List<string[]> FindStronglyConnectedCycles(IReadOnlyDictionary<string, List<string>> adjacency)
    {
        int nextIndex = 0;
        var indices = new Dictionary<string, int>(StringComparer.Ordinal);
        var lowlinks = new Dictionary<string, int>(StringComparer.Ordinal);
        var onStack = new HashSet<string>(StringComparer.Ordinal);
        var stack = new Stack<string>();
        var cycles = new List<string[]>();

        void StrongConnect(string node)
        {
            indices[node] = nextIndex;
            lowlinks[node] = nextIndex;
            nextIndex++;
            stack.Push(node);
            onStack.Add(node);

            if (adjacency.TryGetValue(node, out List<string>? neighbors))
            {
                foreach (string neighbor in neighbors)
                {
                    if (!indices.ContainsKey(neighbor))
                    {
                        StrongConnect(neighbor);
                        lowlinks[node] = Math.Min(lowlinks[node], lowlinks[neighbor]);
                    }
                    else if (onStack.Contains(neighbor))
                    {
                        lowlinks[node] = Math.Min(lowlinks[node], indices[neighbor]);
                    }
                }
            }

            if (lowlinks[node] == indices[node])
            {
                var component = new List<string>();
                string current;
                do
                {
                    current = stack.Pop();
                    onStack.Remove(current);
                    component.Add(current);
                }
                while (!string.Equals(current, node, StringComparison.Ordinal));

                if (component.Count > 1)
                {
                    component.Sort(StringComparer.Ordinal);
                    cycles.Add(component.ToArray());
                }
            }
        }

        foreach (string node in adjacency.Keys.OrderBy(static k => k, StringComparer.Ordinal))
        {
            if (!indices.ContainsKey(node))
            {
                StrongConnect(node);
            }
        }

        return cycles;
    }

    private static ReaderParameters CreateReaderParameters()
    {
        var resolver = new DefaultAssemblyResolver();
        resolver.AddSearchDirectory(AppContext.BaseDirectory);
        return new ReaderParameters
        {
            AssemblyResolver = resolver,
            ReadSymbols = false
        };
    }

    private static bool IsForbiddenDomainReference(string name)
        => string.Equals(name, "AssetStudio.Avalonia", StringComparison.OrdinalIgnoreCase)
           || string.Equals(name, "AssetStudio.CLI", StringComparison.OrdinalIgnoreCase)
           || IsForbiddenVisualOrGuiAssembly(name);

    private static bool IsForbiddenDomainType(string fullName)
        => fullName.StartsWith("AssetStudio.CLI.", StringComparison.Ordinal)
           || IsForbiddenVisualOrGuiType(fullName);

    private static bool IsForbiddenVisualOrGuiAssembly(string name)
        => string.Equals(name, "AssetStudio.Avalonia", StringComparison.OrdinalIgnoreCase)
           || string.Equals(name, "Avalonia", StringComparison.OrdinalIgnoreCase)
           || name.StartsWith("Avalonia.", StringComparison.OrdinalIgnoreCase)
           || string.Equals(name, "OpenTK", StringComparison.OrdinalIgnoreCase)
           || name.StartsWith("OpenTK.", StringComparison.OrdinalIgnoreCase)
           || name.StartsWith("FFmpegVideoPlayer.Avalonia", StringComparison.OrdinalIgnoreCase)
           || name.StartsWith("SkiaSharp.Views", StringComparison.OrdinalIgnoreCase);

    private static bool IsForbiddenVisualOrGuiType(string fullName)
        => fullName.StartsWith("AssetStudio.Avalonia.", StringComparison.Ordinal)
           || string.Equals(fullName, "Avalonia", StringComparison.Ordinal)
           || fullName.StartsWith("Avalonia.", StringComparison.Ordinal)
           || string.Equals(fullName, "OpenTK", StringComparison.Ordinal)
           || fullName.StartsWith("OpenTK.", StringComparison.Ordinal)
           || fullName.StartsWith("FFmpegVideoPlayer.Avalonia", StringComparison.Ordinal)
           || fullName.StartsWith("SkiaSharp.Views", StringComparison.Ordinal)
           || string.Equals(fullName, "System.Windows.Window", StringComparison.Ordinal)
           || fullName.StartsWith("System.Windows.Controls.", StringComparison.Ordinal);

    private static bool IsMainWindowType(string fullName)
        => string.Equals(fullName, "AssetStudio.Avalonia.MainWindow", StringComparison.Ordinal)
           || fullName.StartsWith("AssetStudio.Avalonia.MainWindow/", StringComparison.Ordinal);

    private static bool IsCliExclusiveType(string fullName)
    {
        if (fullName.StartsWith("AssetStudio.CLI.", StringComparison.Ordinal))
        {
            return true;
        }

        string simpleName = StripNestedAndGenericSuffix(fullName);
        int dot = simpleName.LastIndexOf('.');
        if (dot >= 0)
        {
            simpleName = simpleName[(dot + 1)..];
        }

        return string.Equals(simpleName, "CliRunner", StringComparison.Ordinal)
               || string.Equals(simpleName, "CliPluginWorkerHost", StringComparison.Ordinal)
               || string.Equals(simpleName, "CliAutomationContracts", StringComparison.Ordinal)
               || string.Equals(simpleName, "CliRecipeRunner", StringComparison.Ordinal)
               || (simpleName.StartsWith("Cli", StringComparison.Ordinal) && simpleName.EndsWith("Commands", StringComparison.Ordinal));
    }

    private static bool IsAccessibleOutsidePrivate(MethodDefinition method)
        => method.IsPublic
           || method.IsAssembly
           || method.IsFamily
           || method.IsFamilyOrAssembly
           || method.IsFamilyAndAssembly;

    private static bool IsCompilerGenerated(IMemberDefinition member)
        => member.CustomAttributes.Any(static a =>
            string.Equals(a.AttributeType.FullName, "System.Runtime.CompilerServices.CompilerGeneratedAttribute", StringComparison.Ordinal));

    private static bool ImplementsDisposable(TypeReference? typeRef, Dictionary<string, bool> cache)
    {
        if (typeRef == null || typeRef.IsPrimitive || typeRef.IsArray || typeRef.IsPointer || typeRef.IsByReference || typeRef.IsGenericParameter)
        {
            return false;
        }

        string key = typeRef.FullName;
        if (cache.TryGetValue(key, out bool cached))
        {
            return cached;
        }

        string elementFullName = typeRef is GenericInstanceType genericElement
            ? genericElement.ElementType.FullName
            : key;
        if (string.Equals(elementFullName, "System.Threading.Tasks.Task", StringComparison.Ordinal)
            || string.Equals(elementFullName, "System.Threading.Tasks.Task`1", StringComparison.Ordinal))
        {
            cache[key] = false;
            return false;
        }

        cache[key] = false;
        if (string.Equals(key, "System.IDisposable", StringComparison.Ordinal)
            || string.Equals(key, "System.IAsyncDisposable", StringComparison.Ordinal))
        {
            cache[key] = true;
            return true;
        }

        try
        {
            TypeDefinition? resolved = typeRef is GenericInstanceType genericType
                ? genericType.ElementType.Resolve()
                : typeRef.Resolve();
            if (resolved == null)
            {
                return false;
            }

            foreach (InterfaceImplementation iface in resolved.Interfaces)
            {
                if (ImplementsDisposable(iface.InterfaceType, cache))
                {
                    cache[key] = true;
                    return true;
                }
            }

            if (resolved.BaseType != null
                && !string.Equals(resolved.BaseType.FullName, "System.Object", StringComparison.Ordinal)
                && !string.Equals(resolved.BaseType.FullName, "System.ValueType", StringComparison.Ordinal)
                && ImplementsDisposable(resolved.BaseType, cache))
            {
                cache[key] = true;
                return true;
            }
        }
        catch (AssemblyResolutionException)
        {
            return false;
        }

        return false;
    }

    private static bool IsAvaloniaVisualTreeType(TypeDefinition type)
    {
        var visited = new HashSet<string>(StringComparer.Ordinal);
        TypeDefinition? current = type;
        while (current != null && visited.Add($"{current.Module?.Name}|{current.FullName}"))
        {
            TypeReference? baseType = current.BaseType;
            if (baseType == null)
            {
                return false;
            }

            if (AvaloniaUiRootTypes.Contains(baseType.FullName))
            {
                return true;
            }

            try
            {
                current = baseType is GenericInstanceType genericType
                    ? genericType.ElementType.Resolve()
                    : baseType.Resolve();
            }
            catch (AssemblyResolutionException)
            {
                return false;
            }
        }

        return false;
    }

    private static bool IsInNamespaceOrChild(string? ns, string rootNamespace)
        => !string.IsNullOrEmpty(ns)
           && (string.Equals(ns, rootNamespace, StringComparison.Ordinal)
               || ns.StartsWith(rootNamespace + ".", StringComparison.Ordinal));

    private static string StripNestedAndGenericSuffix(string fullName)
    {
        string result = fullName;
        int slash = result.IndexOf('/');
        if (slash >= 0)
        {
            result = result[..slash];
        }

        int angle = result.IndexOf('<');
        if (angle >= 0)
        {
            result = result[..angle];
        }

        return result;
    }

    private static IEnumerable<TypeDefinition> EnumerateTypes(TypeDefinition root)
    {
        var stack = new Stack<TypeDefinition>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            TypeDefinition current = stack.Pop();
            yield return current;
            foreach (TypeDefinition nested in current.NestedTypes)
            {
                stack.Push(nested);
            }
        }
    }

    private static List<string> CollectTypeReferences(TypeDefinition type)
    {
        var references = new List<string>();
        AddTypeReference(type.BaseType, references);

        foreach (InterfaceImplementation iface in type.Interfaces)
        {
            AddTypeReference(iface.InterfaceType, references);
        }

        AddCustomAttributeReferences(type.CustomAttributes, references);
        foreach (GenericParameter gp in type.GenericParameters)
        {
            foreach (GenericParameterConstraint constraint in gp.Constraints)
            {
                AddTypeReference(constraint.ConstraintType, references);
            }
        }

        foreach (FieldDefinition field in type.Fields)
        {
            AddTypeReference(field.FieldType, references);
            AddCustomAttributeReferences(field.CustomAttributes, references);
        }

        foreach (PropertyDefinition prop in type.Properties)
        {
            AddTypeReference(prop.PropertyType, references);
            AddCustomAttributeReferences(prop.CustomAttributes, references);
        }

        foreach (EventDefinition evt in type.Events)
        {
            AddTypeReference(evt.EventType, references);
        }

        foreach (MethodDefinition method in type.Methods)
        {
            AddTypeReference(method.ReturnType, references);
            AddCustomAttributeReferences(method.CustomAttributes, references);
            foreach (ParameterDefinition param in method.Parameters)
            {
                AddTypeReference(param.ParameterType, references);
            }

            foreach (GenericParameter gp in method.GenericParameters)
            {
                foreach (GenericParameterConstraint constraint in gp.Constraints)
                {
                    AddTypeReference(constraint.ConstraintType, references);
                }
            }

            if (!method.HasBody)
            {
                continue;
            }

            foreach (VariableDefinition variable in method.Body.Variables)
            {
                AddTypeReference(variable.VariableType, references);
            }

            foreach (ExceptionHandler handler in method.Body.ExceptionHandlers)
            {
                AddTypeReference(handler.CatchType, references);
            }

            foreach (Instruction instruction in method.Body.Instructions)
            {
                switch (instruction.Operand)
                {
                    case TypeReference typeRef:
                        AddTypeReference(typeRef, references);
                        break;
                    case FieldReference fieldRef:
                        AddTypeReference(fieldRef.DeclaringType, references);
                        AddTypeReference(fieldRef.FieldType, references);
                        break;
                    case MethodReference methodRef:
                        AddTypeReference(methodRef.DeclaringType, references);
                        AddTypeReference(methodRef.ReturnType, references);
                        foreach (ParameterDefinition param in methodRef.Parameters)
                        {
                            AddTypeReference(param.ParameterType, references);
                        }

                        if (methodRef is GenericInstanceMethod genericMethod)
                        {
                            foreach (TypeReference arg in genericMethod.GenericArguments)
                            {
                                AddTypeReference(arg, references);
                            }
                        }

                        break;
                }
            }
        }

        return references;
    }

    private static void AddCustomAttributeReferences(IEnumerable<CustomAttribute> attributes, List<string> target)
    {
        foreach (CustomAttribute attr in attributes)
        {
            AddTypeReference(attr.AttributeType, target);
            foreach (CustomAttributeArgument arg in attr.ConstructorArguments)
            {
                AddTypeReference(arg.Type, target);
                if (arg.Value is TypeReference typeRef)
                {
                    AddTypeReference(typeRef, target);
                }
            }
        }
    }

    private static void AddTypeReference(TypeReference? typeRef, List<string> target)
    {
        if (typeRef == null)
        {
            return;
        }

        if (typeRef is GenericInstanceType genericType)
        {
            AddTypeReference(genericType.ElementType, target);
            foreach (TypeReference arg in genericType.GenericArguments)
            {
                AddTypeReference(arg, target);
            }
        }
        else if (typeRef is TypeSpecification spec)
        {
            AddTypeReference(spec.ElementType, target);
        }
        else if (typeRef is FunctionPointerType fnPtr)
        {
            AddTypeReference(fnPtr.ReturnType, target);
            foreach (ParameterDefinition param in fnPtr.Parameters)
            {
                AddTypeReference(param.ParameterType, target);
            }
        }
        else if (!string.IsNullOrEmpty(typeRef.FullName))
        {
            target.Add(typeRef.FullName);
        }
    }

    private static string LocateRepositoryRoot()
    {
        var current = new DirectoryInfo(AppContext.BaseDirectory);
        while (current != null)
        {
            if (File.Exists(Path.Combine(current.FullName, "AssetStudio.Avalonia", "AssetStudio.Avalonia.csproj")))
            {
                return current.FullName;
            }

            current = current.Parent;
        }

        throw new DirectoryNotFoundException($"Unable to locate repository root from '{AppContext.BaseDirectory}'.");
    }
}

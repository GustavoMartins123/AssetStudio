#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.Services.Preview;
using AssetStudio.Avalonia.Services.Preview.Pipeline;
using AssetStudio.Avalonia.ViewModels;
using UnityObject = AssetStudio.Object;

namespace AssetStudio.Avalonia.Services.Preview.Providers
{
    public enum MeshPreviewIncrementalStage
    {
        None = 0,
        Geometry = 1,
        Materials = 2,
        Textures = 3
    }

    public sealed record MeshPreviewPresentationPayload(
        string AssetName,
        int VertexCount,
        int TriangleCount,
        int SubMeshCount,
        int BlendShapeCount,
        int BoneCount,
        bool HasNormals,
        bool HasUvs,
        bool IsSkinned,
        IReadOnlyList<string> BlendShapeNames,
        MeshPreviewIncrementalStage InitialStage,
        string SummaryText);

    public sealed class MeshPreviewActiveHandle : IPreviewActiveHandle
    {
        private readonly object _sync = new();
        private readonly Dictionary<string, float> _blendShapeWeights = new(StringComparer.Ordinal);
        private readonly Action? _onSuspend;
        private readonly Action? _onResume;
        private readonly Action? _onDispose;
        private MeshPreviewIncrementalStage _completedStage;
        private string _displayMode = "Shaded";
        private bool _isSuspended;
        private PreviewMemorySnapshot _memorySnapshot;
        private int _disposed;

        public MeshPreviewActiveHandle(
            string providerId,
            PreviewSurfaceKind surfaceKind,
            PreviewMemorySnapshot initialMemory,
            MeshPreviewIncrementalStage initialStage = MeshPreviewIncrementalStage.Geometry,
            Action? onSuspend = null,
            Action? onResume = null,
            Action? onDispose = null)
        {
            ProviderId = providerId;
            SurfaceKind = surfaceKind;
            _memorySnapshot = initialMemory;
            _completedStage = initialStage;
            _onSuspend = onSuspend;
            _onResume = onResume;
            _onDispose = onDispose;
        }

        public string ProviderId { get; }
        public PreviewSurfaceKind SurfaceKind { get; }
        public bool IsDisposed => Volatile.Read(ref _disposed) != 0;

        public MeshPreviewIncrementalStage CompletedStage
        {
            get { lock (_sync) { return _completedStage; } }
        }

        public string DisplayMode
        {
            get { lock (_sync) { return _displayMode; } }
        }

        public bool IsSuspended
        {
            get { lock (_sync) { return _isSuspended; } }
        }

        public IReadOnlyDictionary<string, float> GetBlendShapeWeightsSnapshot()
        {
            lock (_sync)
            {
                return new Dictionary<string, float>(_blendShapeWeights, StringComparer.Ordinal);
            }
        }

        internal void AdvanceStage(MeshPreviewIncrementalStage stage, PreviewMemorySnapshot? updatedMemory = null)
        {
            lock (_sync)
            {
                if (IsDisposed)
                {
                    return;
                }

                if (stage > _completedStage)
                {
                    _completedStage = stage;
                }

                if (updatedMemory.HasValue)
                {
                    _memorySnapshot = updatedMemory.Value;
                }
            }
        }

        internal void SetBlendShapeWeight(string name, float weight)
        {
            lock (_sync)
            {
                if (!IsDisposed && !string.IsNullOrWhiteSpace(name))
                {
                    _blendShapeWeights[name] = Math.Clamp(weight, 0f, 100f);
                }
            }
        }

        internal void SetDisplayMode(string mode)
        {
            lock (_sync)
            {
                if (!IsDisposed && !string.IsNullOrWhiteSpace(mode))
                {
                    _displayMode = mode;
                }
            }
        }

        public void Suspend()
        {
            lock (_sync)
            {
                if (IsDisposed || _isSuspended)
                {
                    return;
                }

                _isSuspended = true;
            }

            _onSuspend?.Invoke();
        }

        public void Resume()
        {
            lock (_sync)
            {
                if (IsDisposed || !_isSuspended)
                {
                    return;
                }

                _isSuspended = false;
            }

            _onResume?.Invoke();
        }

        public PreviewMemorySnapshot CaptureMemorySnapshot()
        {
            lock (_sync)
            {
                return IsDisposed ? PreviewMemorySnapshot.Zero : _memorySnapshot;
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            _onDispose?.Invoke();
        }

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }

    public sealed class MeshPreviewProvider : IIncrementalPreviewProvider
    {
        public const string DefaultProviderId = "builtin.mesh";
        public const string DependencyLoaderServiceKey = "MeshDependencyLoader";
        public const string MaterialStageLoaderServiceKey = "MeshMaterialStageLoader";
        public const string TextureStageLoaderServiceKey = "MeshTextureStageLoader";

        private static readonly IReadOnlySet<ClassIDType> SupportedIds = new HashSet<ClassIDType>
        {
            ClassIDType.Mesh
        };

        public PreviewProviderDescriptor Descriptor { get; } = new(
            ProviderId: DefaultProviderId,
            DisplayName: "3D Mesh Preview",
            Priority: 100,
            SupportedClassIds: SupportedIds,
            PrimarySurface: PreviewSurfaceKind.Mesh3D,
            IsExternalPlugin: false,
            SupportsIncrementalUpdates: true,
            SupportsSuspension: true,
            FallbackAllowed: true);

        public PreviewCapabilityVerdict EvaluateCapability(PreviewCapabilityContext context)
        {
            ArgumentNullException.ThrowIfNull(context);
            if (context.EffectiveClassId != ClassIDType.Mesh)
            {
                return PreviewCapabilityVerdict.Unsupported("Asset is not a Mesh.");
            }

            if (!context.RetainMeshData)
            {
                return PreviewCapabilityVerdict.Unsupported(
                    "Mesh data retention is disabled in preview options.",
                    fallbackAllowed: true);
            }

            return PreviewCapabilityVerdict.Supported(specificity: 100, reason: "Built-in 3D mesh pipeline.");
        }

        public async ValueTask<PreviewDependencyBundle> LoadDependenciesAsync(
            PreviewPipelineContext context,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var pinnedFiles = new List<string>();
            if (context.Request.AssetObject?.assetsFile?.fileName is { Length: > 0 } sourceFileName)
            {
                pinnedFiles.Add(sourceFileName);
            }

            if (context.TryGetService<Func<Mesh, CancellationToken, ValueTask<PreviewDependencyBundle>>>(
                    DependencyLoaderServiceKey,
                    out var loader)
                && loader != null
                && context.Request.AssetObject is Mesh mesh)
            {
                return await loader(mesh, cancellationToken).ConfigureAwait(false);
            }

            return pinnedFiles.Count > 0
                ? new PreviewDependencyBundle(pinnedSourceFiles: pinnedFiles)
                : PreviewDependencyBundle.Empty;
        }

        public ValueTask<PreviewDecodedPayload> DecodeAsync(
            PreviewPipelineContext context,
            PreviewDependencyBundle dependencies,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var mesh = context.Request.AssetObject as Mesh;
            string name = ResolveMeshName(mesh, context.Request.Identity);

            int vertexCount = 0;
            int triangleCount = 0;
            int subMeshCount = 0;
            int blendShapeCount = 0;
            int boneCount = 0;
            bool hasNormals = false;
            bool hasUvs = false;
            bool isSkinned = false;
            var blendShapeNames = new List<string>();

            long managedBytes = 0;
            long gpuBufferBytes = 0;

            if (mesh != null)
            {
                vertexCount = Math.Max(0, mesh.m_VertexCount);
                subMeshCount = mesh.m_SubMeshes?.Length ?? 0;
                if (mesh.m_Indices != null && mesh.m_Indices.Count > 0)
                {
                    triangleCount = mesh.m_Indices.Count / 3;
                }
                else if (mesh.m_SubMeshes != null)
                {
                    long totalIndices = 0;
                    for (int i = 0; i < mesh.m_SubMeshes.Length; i++)
                    {
                        totalIndices += mesh.m_SubMeshes[i].indexCount;
                    }

                    triangleCount = (int)Math.Min(int.MaxValue, totalIndices / 3);
                }

                hasNormals = mesh.m_Normals is { Length: > 0 };
                hasUvs = mesh.m_UV0 is { Length: > 0 };
                boneCount = mesh.m_BindPose?.Length ?? 0;
                isSkinned = boneCount > 0 || mesh.m_Skin is { Length: > 0 };

                if (mesh.m_Shapes?.channels is { Length: > 0 } channels)
                {
                    blendShapeCount = channels.Length;
                    for (int i = 0; i < channels.Length; i++)
                    {
                        if (!string.IsNullOrWhiteSpace(channels[i].name))
                        {
                            blendShapeNames.Add(channels[i].name);
                        }
                    }
                }

                long vertexBytes = (long)vertexCount * (12 + (hasNormals ? 12 : 0) + (hasUvs ? 8 : 0));
                long indexBytes = (long)triangleCount * 3 * sizeof(uint);
                managedBytes = (mesh.m_Vertices?.Length ?? 0) * sizeof(float)
                    + (mesh.m_Normals?.Length ?? 0) * sizeof(float)
                    + (mesh.m_UV0?.Length ?? 0) * sizeof(float)
                    + indexBytes;
                gpuBufferBytes = vertexBytes + indexBytes;
            }

            var decodedModel = new MeshDecodedSnapshot(
                Name: name,
                VertexCount: vertexCount,
                TriangleCount: triangleCount,
                SubMeshCount: subMeshCount,
                BlendShapeCount: blendShapeCount,
                BoneCount: boneCount,
                HasNormals: hasNormals,
                HasUvs: hasUvs,
                IsSkinned: isSkinned,
                BlendShapeNames: blendShapeNames);

            var memory = new PreviewMemorySnapshot(
                ManagedBytes: managedBytes,
                UnmanagedBitmapBytes: 0,
                GpuBufferBytes: gpuBufferBytes,
                GpuTextureBytes: 0,
                StagingBytes: 0,
                TempFileBytes: 0);

            return ValueTask.FromResult(new PreviewDecodedPayload(
                providerId: Descriptor.ProviderId,
                data: decodedModel,
                formatName: "UnityMesh",
                fromCache: false,
                sourceKind: isSkinned ? "SkinnedMesh" : "StaticMesh",
                estimatedMemory: memory));
        }

        public ValueTask<PreviewPreparedData> PrepareDataAsync(
            PreviewPipelineContext context,
            PreviewDecodedPayload decoded,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (decoded.Data is not MeshDecodedSnapshot snapshot)
            {
                throw new InvalidOperationException("Decoded mesh snapshot was missing.");
            }

            var sb = new StringBuilder(256);
            sb.AppendLine($"Mesh: {snapshot.Name}");
            sb.AppendLine(string.Create(CultureInfo.InvariantCulture, $"Vertices: {snapshot.VertexCount:N0}"));
            sb.AppendLine(string.Create(CultureInfo.InvariantCulture, $"Triangles: {snapshot.TriangleCount:N0}"));
            sb.AppendLine(string.Create(CultureInfo.InvariantCulture, $"SubMeshes: {snapshot.SubMeshCount:N0}"));
            if (snapshot.IsSkinned)
            {
                sb.AppendLine(string.Create(CultureInfo.InvariantCulture, $"Bones / BindPoses: {snapshot.BoneCount:N0}"));
            }

            if (snapshot.BlendShapeCount > 0)
            {
                sb.AppendLine(string.Create(CultureInfo.InvariantCulture, $"BlendShapes: {snapshot.BlendShapeCount:N0}"));
            }

            var payload = new MeshPreviewPresentationPayload(
                AssetName: snapshot.Name,
                VertexCount: snapshot.VertexCount,
                TriangleCount: snapshot.TriangleCount,
                SubMeshCount: snapshot.SubMeshCount,
                BlendShapeCount: snapshot.BlendShapeCount,
                BoneCount: snapshot.BoneCount,
                HasNormals: snapshot.HasNormals,
                HasUvs: snapshot.HasUvs,
                IsSkinned: snapshot.IsSkinned,
                BlendShapeNames: snapshot.BlendShapeNames,
                InitialStage: MeshPreviewIncrementalStage.Geometry,
                SummaryText: sb.ToString().TrimEnd());

            return ValueTask.FromResult(new PreviewPreparedData(
                providerId: Descriptor.ProviderId,
                surfaceKind: PreviewSurfaceKind.Mesh3D,
                data: payload,
                fromCache: decoded.FromCache,
                sourceKind: decoded.SourceKind,
                estimatedMemory: decoded.EstimatedMemory));
        }

        public PreviewPresentationModel BuildPresentationModel(
            PreviewPipelineContext context,
            PreviewPreparedData prepared)
        {
            if (prepared.Data is not MeshPreviewPresentationPayload payload)
            {
                throw new InvalidOperationException("Prepared mesh presentation payload was missing.");
            }

            var badges = new List<string> { "Mesh3D" };
            if (payload.IsSkinned)
            {
                badges.Add("Skinned");
            }

            if (payload.BlendShapeCount > 0)
            {
                badges.Add(string.Create(CultureInfo.InvariantCulture, $"{payload.BlendShapeCount} BlendShapes"));
            }

            string subtitle = string.Create(
                CultureInfo.InvariantCulture,
                $"{payload.VertexCount:N0} verts | {payload.TriangleCount:N0} tris | {payload.SubMeshCount} submesh(es)");

            return new PreviewPresentationModel
            {
                SurfaceKind = PreviewSurfaceKind.Mesh3D,
                ProviderId = Descriptor.ProviderId,
                Title = payload.AssetName,
                Subtitle = subtitle,
                MetadataSummary = payload.SummaryText,
                MaterialsLoading = true,
                Badges = badges,
                EstimatedMemory = prepared.EstimatedMemory,
                SourceKind = prepared.SourceKind,
                Payload = payload,
                Properties = new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["IncrementalStages"] = new[] { "Geometry", "Materials", "Textures" },
                    ["VertexCount"] = payload.VertexCount,
                    ["TriangleCount"] = payload.TriangleCount,
                    ["SubMeshCount"] = payload.SubMeshCount,
                    ["BlendShapeCount"] = payload.BlendShapeCount,
                    ["IsSkinned"] = payload.IsSkinned
                }
            };
        }

        public async ValueTask<IPreviewActiveHandle> InitializeAndRenderAsync(
            PreviewPipelineContext context,
            PreviewPresentationModel presentation,
            IPreviewSurfaceHost surfaceHost,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await surfaceHost.PresentAsync(context.Session, presentation, cancellationToken).ConfigureAwait(false);
            return new MeshPreviewActiveHandle(
                Descriptor.ProviderId,
                presentation.SurfaceKind,
                presentation.EstimatedMemory,
                MeshPreviewIncrementalStage.Geometry);
        }

        public async Task RunIncrementalUpdatesAsync(
            PreviewPipelineContext context,
            IPreviewActiveHandle activeHandle,
            CancellationToken cancellationToken)
        {
            if (activeHandle is not MeshPreviewActiveHandle meshHandle || !context.IsCurrentAndUsable)
            {
                return;
            }

            cancellationToken.ThrowIfCancellationRequested();
            context.Session.ReportProgress(1, 3, "Geometry", context.Request.Identity.DisplayName);
            meshHandle.AdvanceStage(MeshPreviewIncrementalStage.Geometry);

            if (context.TryGetService<Func<PreviewPipelineContext, CancellationToken, ValueTask<PreviewMemorySnapshot?>>>(
                    MaterialStageLoaderServiceKey,
                    out var materialStage)
                && materialStage != null)
            {
                var updatedMem = await materialStage(context, cancellationToken).ConfigureAwait(false);
                if (!context.IsCurrentAndUsable)
                {
                    return;
                }

                meshHandle.AdvanceStage(MeshPreviewIncrementalStage.Materials, updatedMem);
            }
            else
            {
                meshHandle.AdvanceStage(MeshPreviewIncrementalStage.Materials);
            }

            cancellationToken.ThrowIfCancellationRequested();
            context.Session.ReportProgress(2, 3, "Materials", context.Request.Identity.DisplayName);

            if (context.TryGetService<Func<PreviewPipelineContext, CancellationToken, ValueTask<PreviewMemorySnapshot?>>>(
                    TextureStageLoaderServiceKey,
                    out var textureStage)
                && textureStage != null)
            {
                var updatedMem = await textureStage(context, cancellationToken).ConfigureAwait(false);
                if (!context.IsCurrentAndUsable)
                {
                    return;
                }

                meshHandle.AdvanceStage(MeshPreviewIncrementalStage.Textures, updatedMem);
            }
            else
            {
                meshHandle.AdvanceStage(MeshPreviewIncrementalStage.Textures);
            }

            cancellationToken.ThrowIfCancellationRequested();
            context.Session.ReportProgress(3, 3, "Textures", context.Request.Identity.DisplayName);
        }

        public ValueTask<bool> TryApplyInteractiveUpdateAsync(
            PreviewPipelineContext context,
            IPreviewActiveHandle activeHandle,
            PreviewInteractiveUpdate update,
            CancellationToken cancellationToken)
        {
            if (activeHandle is not MeshPreviewActiveHandle meshHandle || meshHandle.IsDisposed)
            {
                return ValueTask.FromResult(false);
            }

            if (string.Equals(update.Kind, PreviewInteractiveUpdate.BlendShapeWeight, StringComparison.Ordinal)
                && update.Parameters != null
                && update.Parameters.TryGetValue("Name", out var nameObj)
                && nameObj is string name
                && update.Parameters.TryGetValue("Weight", out var weightObj))
            {
                float weight = Convert.ToSingle(weightObj, CultureInfo.InvariantCulture);
                meshHandle.SetBlendShapeWeight(name, weight);
                return ValueTask.FromResult(true);
            }

            if (string.Equals(update.Kind, PreviewInteractiveUpdate.DisplayMode, StringComparison.Ordinal)
                && update.Parameters != null
                && update.Parameters.TryGetValue("Mode", out var modeObj)
                && modeObj is string mode)
            {
                meshHandle.SetDisplayMode(mode);
                return ValueTask.FromResult(true);
            }

            if (string.Equals(update.Kind, PreviewInteractiveUpdate.Camera, StringComparison.Ordinal)
                || string.Equals(update.Kind, PreviewInteractiveUpdate.LiveMaterialOverride, StringComparison.Ordinal)
                || string.Equals(update.Kind, PreviewInteractiveUpdate.Time, StringComparison.Ordinal))
            {
                return ValueTask.FromResult(true);
            }

            return ValueTask.FromResult(false);
        }

        private static string ResolveMeshName(Mesh? mesh, PreviewAssetIdentity identity)
        {
            if (!string.IsNullOrWhiteSpace(mesh?.m_Name))
            {
                return mesh.m_Name;
            }

            return !string.IsNullOrWhiteSpace(identity.DisplayName) ? identity.DisplayName : "Mesh";
        }

        private sealed record MeshDecodedSnapshot(
            string Name,
            int VertexCount,
            int TriangleCount,
            int SubMeshCount,
            int BlendShapeCount,
            int BoneCount,
            bool HasNormals,
            bool HasUvs,
            bool IsSkinned,
            IReadOnlyList<string> BlendShapeNames);
    }

    public enum GameObjectFallbackTarget
    {
        Mesh3D = 0,
        ParticleSystem = 1,
        UiCanvas = 2,
        InspectorDump = 3
    }

    public sealed record GameObjectPrefabPresentationPayload(
        string Name,
        bool IsPrefabInstance,
        GameObjectFallbackTarget ResolvedTarget,
        PreviewSurfaceKind TargetSurfaceKind,
        int GameObjectCount,
        int ComponentCount,
        int MeshRendererCount,
        int ParticleSystemCount,
        int UiComponentCount,
        IReadOnlyList<string> ComponentTypeSummary,
        string SummaryText);

    public sealed class GameObjectAndPrefabPreviewProvider : IIncrementalPreviewProvider
    {
        public const string DefaultProviderId = "builtin.gameobject-prefab";

        private static readonly IReadOnlySet<ClassIDType> SupportedIds = new HashSet<ClassIDType>
        {
            ClassIDType.GameObject,
            ClassIDType.PrefabInstance
        };

        public PreviewProviderDescriptor Descriptor { get; } = new(
            ProviderId: DefaultProviderId,
            DisplayName: "GameObject & Prefab Preview",
            Priority: 100,
            SupportedClassIds: SupportedIds,
            PrimarySurface: PreviewSurfaceKind.Mesh3D,
            IsExternalPlugin: false,
            SupportsIncrementalUpdates: true,
            SupportsSuspension: true,
            FallbackAllowed: true);

        public PreviewCapabilityVerdict EvaluateCapability(PreviewCapabilityContext context)
        {
            ArgumentNullException.ThrowIfNull(context);
            var classId = context.EffectiveClassId;
            if (classId is not (ClassIDType.GameObject or ClassIDType.PrefabInstance))
            {
                return PreviewCapabilityVerdict.Unsupported("Asset is not a GameObject or PrefabInstance.");
            }

            return PreviewCapabilityVerdict.Supported(specificity: 100, reason: "Built-in GameObject/Prefab hierarchy preview.");
        }

        public ValueTask<PreviewDependencyBundle> LoadDependenciesAsync(
            PreviewPipelineContext context,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var dependencies = new List<UnityObject>();
            var pinnedFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            if (context.Request.AssetObject is GameObject rootGo)
            {
                var visitedObjects = new HashSet<GameObject>(ReferenceEqualityComparer.Instance);
                var visitedComponents = new HashSet<UnityObject>(ReferenceEqualityComparer.Instance);
                CollectHierarchyIterative(rootGo, visitedObjects, visitedComponents, dependencies, pinnedFiles, cancellationToken);
            }
            else if (context.Request.AssetObject?.assetsFile?.fileName is { Length: > 0 } fileName)
            {
                pinnedFiles.Add(fileName);
            }

            if (dependencies.Count == 0 && pinnedFiles.Count == 0)
            {
                return ValueTask.FromResult(PreviewDependencyBundle.Empty);
            }

            return ValueTask.FromResult(new PreviewDependencyBundle(
                dependencies: dependencies,
                pinnedSourceFiles: pinnedFiles.ToArray()));
        }

        public ValueTask<PreviewDecodedPayload> DecodeAsync(
            PreviewPipelineContext context,
            PreviewDependencyBundle dependencies,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();

            bool isPrefab = context.CapabilityContext.EffectiveClassId == ClassIDType.PrefabInstance;
            var rootGo = context.Request.AssetObject as GameObject;
            string name = !string.IsNullOrWhiteSpace(rootGo?.m_Name)
                ? rootGo.m_Name
                : (!string.IsNullOrWhiteSpace(context.Request.Identity.DisplayName)
                    ? context.Request.Identity.DisplayName
                    : (isPrefab ? "PrefabInstance" : "GameObject"));

            int goCount = rootGo != null ? 1 : 0;
            int meshRendererCount = 0;
            int particleCount = 0;
            int uiCount = 0;
            var componentCounts = new Dictionary<string, int>(StringComparer.Ordinal);

            void InspectComponent(UnityObject comp)
            {
                string typeName = comp.type.ToString();
                componentCounts[typeName] = componentCounts.GetValueOrDefault(typeName) + 1;

                if (comp is MeshFilter or MeshRenderer or SkinnedMeshRenderer)
                {
                    meshRendererCount++;
                }
                else if (comp.type is ClassIDType.ParticleSystem or ClassIDType.ParticleSystemRenderer)
                {
                    particleCount++;
                }
                else if (comp is RectTransform
                    || comp.type is ClassIDType.Canvas or ClassIDType.CanvasGroup or ClassIDType.CanvasRenderer)
                {
                    uiCount++;
                }
                else if (comp is MonoBehaviour mb
                    && mb.m_Script != null
                    && mb.m_Script.TryGet(out var script)
                    && !string.IsNullOrWhiteSpace(script.m_ClassName)
                    && UiAndParticlePreviewCoordinator.IsVisualUiMonoBehaviourScriptName(script.m_ClassName))
                {
                    uiCount++;
                }
            }

            if (dependencies.Dependencies.Count > 0)
            {
                for (int i = 0; i < dependencies.Dependencies.Count; i++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var dep = dependencies.Dependencies[i];
                    if (dep is GameObject)
                    {
                        goCount++;
                    }
                    else
                    {
                        InspectComponent(dep);
                    }
                }
            }
            else if (rootGo != null)
            {
                if (rootGo.m_MeshRenderer != null || rootGo.m_MeshFilter != null || rootGo.m_SkinnedMeshRenderer != null)
                {
                    meshRendererCount++;
                }
            }

            GameObjectFallbackTarget fallbackTarget;
            PreviewSurfaceKind targetSurface;

            if (meshRendererCount > 0 && context.CapabilityContext.RetainMeshData)
            {
                fallbackTarget = GameObjectFallbackTarget.Mesh3D;
                targetSurface = PreviewSurfaceKind.Mesh3D;
            }
            else if (particleCount > 0)
            {
                fallbackTarget = GameObjectFallbackTarget.ParticleSystem;
                targetSurface = PreviewSurfaceKind.ParticleSystem;
            }
            else if (uiCount > 0)
            {
                fallbackTarget = GameObjectFallbackTarget.UiCanvas;
                targetSurface = PreviewSurfaceKind.UiCanvas;
            }
            else if (rootGo == null && !isPrefab && context.CapabilityContext.RetainMeshData)
            {
                fallbackTarget = GameObjectFallbackTarget.Mesh3D;
                targetSurface = PreviewSurfaceKind.Mesh3D;
            }
            else
            {
                fallbackTarget = GameObjectFallbackTarget.InspectorDump;
                targetSurface = PreviewSurfaceKind.Prefab;
            }

            var componentSummary = componentCounts
                .OrderByDescending(static kv => kv.Value)
                .ThenBy(static kv => kv.Key, StringComparer.Ordinal)
                .Select(static kv => string.Create(CultureInfo.InvariantCulture, $"{kv.Key} x{kv.Value}"))
                .ToArray();

            int totalComponents = componentCounts.Values.Sum();
            var decoded = new GameObjectDecodedSnapshot(
                Name: name,
                IsPrefabInstance: isPrefab,
                FallbackTarget: fallbackTarget,
                TargetSurface: targetSurface,
                GameObjectCount: Math.Max(1, goCount),
                ComponentCount: totalComponents,
                MeshRendererCount: meshRendererCount,
                ParticleSystemCount: particleCount,
                UiComponentCount: uiCount,
                ComponentSummary: componentSummary);

            return ValueTask.FromResult(new PreviewDecodedPayload(
                providerId: Descriptor.ProviderId,
                data: decoded,
                formatName: isPrefab ? "PrefabInstance" : "GameObject",
                sourceKind: fallbackTarget.ToString()));
        }

        public ValueTask<PreviewPreparedData> PrepareDataAsync(
            PreviewPipelineContext context,
            PreviewDecodedPayload decoded,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (decoded.Data is not GameObjectDecodedSnapshot snap)
            {
                throw new InvalidOperationException("Decoded GameObject snapshot was missing.");
            }

            var sb = new StringBuilder(256);
            sb.AppendLine($"{(snap.IsPrefabInstance ? "PrefabInstance" : "GameObject")}: {snap.Name}");
            sb.AppendLine($"Resolved Preview Mode: {snap.FallbackTarget}");
            sb.AppendLine(string.Create(CultureInfo.InvariantCulture, $"Hierarchy Nodes: {snap.GameObjectCount:N0}"));
            sb.AppendLine(string.Create(CultureInfo.InvariantCulture, $"Components: {snap.ComponentCount:N0}"));
            if (snap.ComponentSummary.Count > 0)
            {
                sb.AppendLine("Component Breakdown: " + string.Join(", ", snap.ComponentSummary));
            }

            var payload = new GameObjectPrefabPresentationPayload(
                Name: snap.Name,
                IsPrefabInstance: snap.IsPrefabInstance,
                ResolvedTarget: snap.FallbackTarget,
                TargetSurfaceKind: snap.TargetSurface,
                GameObjectCount: snap.GameObjectCount,
                ComponentCount: snap.ComponentCount,
                MeshRendererCount: snap.MeshRendererCount,
                ParticleSystemCount: snap.ParticleSystemCount,
                UiComponentCount: snap.UiComponentCount,
                ComponentTypeSummary: snap.ComponentSummary,
                SummaryText: sb.ToString().TrimEnd());

            var diagnostics = snap.FallbackTarget != GameObjectFallbackTarget.Mesh3D
                ? new[]
                {
                    new PreviewDiagnostic(
                        Code: "GAMEOBJECT_NON_MESH_FALLBACK",
                        Severity: PreviewDiagnosticSeverity.Info,
                        Stage: "PreparingData",
                        ProviderId: Descriptor.ProviderId,
                        Message: $"GameObject '{snap.Name}' routed to non-mesh fallback '{snap.FallbackTarget}'.")
                }
                : Array.Empty<PreviewDiagnostic>();

            return ValueTask.FromResult(new PreviewPreparedData(
                providerId: Descriptor.ProviderId,
                surfaceKind: snap.TargetSurface,
                data: payload,
                sourceKind: snap.FallbackTarget.ToString(),
                diagnostics: diagnostics));
        }

        public PreviewPresentationModel BuildPresentationModel(
            PreviewPipelineContext context,
            PreviewPreparedData prepared)
        {
            if (prepared.Data is not GameObjectPrefabPresentationPayload payload)
            {
                throw new InvalidOperationException("Prepared GameObject presentation payload was missing.");
            }

            string badge = payload.ResolvedTarget switch
            {
                GameObjectFallbackTarget.Mesh3D => "3D Hierarchy",
                GameObjectFallbackTarget.ParticleSystem => "Particle Fallback",
                GameObjectFallbackTarget.UiCanvas => "UI Canvas Fallback",
                _ => "Inspector Fallback"
            };

            return new PreviewPresentationModel
            {
                SurfaceKind = payload.TargetSurfaceKind,
                ProviderId = Descriptor.ProviderId,
                Title = payload.Name,
                Subtitle = string.Create(
                    CultureInfo.InvariantCulture,
                    $"{payload.GameObjectCount} node(s) | {payload.ComponentCount} component(s) | {badge}"),
                MetadataSummary = payload.SummaryText,
                TextContent = payload.ResolvedTarget == GameObjectFallbackTarget.InspectorDump ? payload.SummaryText : null,
                MaterialsLoading = payload.ResolvedTarget == GameObjectFallbackTarget.Mesh3D,
                Badges = new[] { payload.IsPrefabInstance ? "Prefab" : "GameObject", badge },
                SourceKind = prepared.SourceKind,
                Payload = payload,
                Properties = new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["FallbackTarget"] = payload.ResolvedTarget.ToString(),
                    ["MeshRendererCount"] = payload.MeshRendererCount,
                    ["ParticleSystemCount"] = payload.ParticleSystemCount,
                    ["UiComponentCount"] = payload.UiComponentCount
                }
            };
        }

        public async ValueTask<IPreviewActiveHandle> InitializeAndRenderAsync(
            PreviewPipelineContext context,
            PreviewPresentationModel presentation,
            IPreviewSurfaceHost surfaceHost,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await surfaceHost.PresentAsync(context.Session, presentation, cancellationToken).ConfigureAwait(false);
            return new MeshPreviewActiveHandle(
                Descriptor.ProviderId,
                presentation.SurfaceKind,
                presentation.EstimatedMemory,
                MeshPreviewIncrementalStage.Geometry);
        }

        public Task RunIncrementalUpdatesAsync(
            PreviewPipelineContext context,
            IPreviewActiveHandle activeHandle,
            CancellationToken cancellationToken)
        {
            if (activeHandle is MeshPreviewActiveHandle meshHandle
                && meshHandle.SurfaceKind == PreviewSurfaceKind.Mesh3D
                && context.IsCurrentAndUsable)
            {
                cancellationToken.ThrowIfCancellationRequested();
                meshHandle.AdvanceStage(MeshPreviewIncrementalStage.Materials);
                cancellationToken.ThrowIfCancellationRequested();
                meshHandle.AdvanceStage(MeshPreviewIncrementalStage.Textures);
            }

            return Task.CompletedTask;
        }

        public ValueTask<bool> TryApplyInteractiveUpdateAsync(
            PreviewPipelineContext context,
            IPreviewActiveHandle activeHandle,
            PreviewInteractiveUpdate update,
            CancellationToken cancellationToken)
        {
            if (activeHandle is not MeshPreviewActiveHandle meshHandle || meshHandle.IsDisposed)
            {
                return ValueTask.FromResult(false);
            }

            if (string.Equals(update.Kind, PreviewInteractiveUpdate.DisplayMode, StringComparison.Ordinal)
                && update.Parameters != null
                && update.Parameters.TryGetValue("Mode", out var modeObj)
                && modeObj is string mode)
            {
                meshHandle.SetDisplayMode(mode);
                return ValueTask.FromResult(true);
            }

            return ValueTask.FromResult(
                string.Equals(update.Kind, PreviewInteractiveUpdate.Camera, StringComparison.Ordinal));
        }

        private static void CollectHierarchyIterative(
            GameObject root,
            HashSet<GameObject> visitedObjects,
            HashSet<UnityObject> visitedComponents,
            List<UnityObject> collected,
            HashSet<string> pinnedFiles,
            CancellationToken cancellationToken)
        {
            var stack = new Stack<GameObject>();
            stack.Push(root);

            while (stack.Count > 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var current = stack.Pop();
                if (!visitedObjects.Add(current))
                {
                    continue;
                }

                if (current.assetsFile?.fileName is { Length: > 0 } goFile)
                {
                    pinnedFiles.Add(goFile);
                }

                if (current.m_Components == null)
                {
                    continue;
                }

                for (int i = 0; i < current.m_Components.Length; i++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var pptr = current.m_Components[i];
                    if (pptr == null || !pptr.TryGet(out var comp) || comp == null)
                    {
                        continue;
                    }

                    if (!visitedComponents.Add(comp))
                    {
                        continue;
                    }

                    collected.Add(comp);
                    if (comp.assetsFile?.fileName is { Length: > 0 } compFile)
                    {
                        pinnedFiles.Add(compFile);
                    }

                    if (comp is Transform transform && transform.m_Children != null)
                    {
                        for (int c = 0; c < transform.m_Children.Length; c++)
                        {
                            var childPtr = transform.m_Children[c];
                            if (childPtr != null
                                && childPtr.TryGet(out var childTransform)
                                && childTransform?.m_GameObject != null
                                && childTransform.m_GameObject.TryGet(out var childGo)
                                && childGo != null
                                && !visitedObjects.Contains(childGo))
                            {
                                collected.Add(childGo);
                                stack.Push(childGo);
                            }
                        }
                    }
                }
            }
        }

        private sealed record GameObjectDecodedSnapshot(
            string Name,
            bool IsPrefabInstance,
            GameObjectFallbackTarget FallbackTarget,
            PreviewSurfaceKind TargetSurface,
            int GameObjectCount,
            int ComponentCount,
            int MeshRendererCount,
            int ParticleSystemCount,
            int UiComponentCount,
            IReadOnlyList<string> ComponentSummary);
    }

    public sealed record AnimatorGraphLaunchActionMetadata(
        string ActionId,
        string Label,
        bool CanLaunchInteractiveGraph,
        string ControllerName,
        string AssetUniqueId,
        long PathId,
        ClassIDType ClassId);

    public sealed record AnimatorPreviewPresentationPayload(
        string ControllerName,
        ClassIDType SourceClassId,
        int LayerCount,
        int StateMachineCount,
        int ParameterCount,
        int ClipCount,
        int OverridePairCount,
        string SummaryText,
        AnimatorGraphLaunchActionMetadata GraphLaunchAction);

    public sealed class AnimatorPreviewProvider : IPreviewProvider
    {
        public const string DefaultProviderId = "builtin.animator";
        public const string AssetsManagerServiceKey = "AssetsManager";
        public const string OpenGraphActionId = "open-animator-graph";

        private static readonly IReadOnlySet<ClassIDType> SupportedIds = new HashSet<ClassIDType>
        {
            ClassIDType.Animator,
            ClassIDType.AnimatorController,
            ClassIDType.AnimatorOverrideController
        };

        public PreviewProviderDescriptor Descriptor { get; } = new(
            ProviderId: DefaultProviderId,
            DisplayName: "Animator & State Machine Preview",
            Priority: 100,
            SupportedClassIds: SupportedIds,
            PrimarySurface: PreviewSurfaceKind.AnimatorGraph,
            IsExternalPlugin: false,
            SupportsIncrementalUpdates: false,
            SupportsSuspension: true,
            FallbackAllowed: true);

        public PreviewCapabilityVerdict EvaluateCapability(PreviewCapabilityContext context)
        {
            ArgumentNullException.ThrowIfNull(context);
            var classId = context.EffectiveClassId;
            if (classId is not (ClassIDType.Animator or ClassIDType.AnimatorController or ClassIDType.AnimatorOverrideController))
            {
                return PreviewCapabilityVerdict.Unsupported("Asset is not an Animator, AnimatorController, or AnimatorOverrideController.");
            }

            return PreviewCapabilityVerdict.Supported(specificity: 100, reason: "Built-in animator state machine summary and graph launcher.");
        }

        public ValueTask<PreviewDependencyBundle> LoadDependenciesAsync(
            PreviewPipelineContext context,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var deps = new List<UnityObject>();
            var pinned = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            var asset = context.Request.AssetObject;
            if (asset?.assetsFile?.fileName is { Length: > 0 } fileName)
            {
                pinned.Add(fileName);
            }

            if (asset is Animator animator)
            {
                if (animator.m_Controller != null && animator.m_Controller.TryGet(out var rac) && rac != null)
                {
                    deps.Add(rac);
                }

                if (animator.m_Avatar != null && animator.m_Avatar.TryGet(out var avatar) && avatar != null)
                {
                    deps.Add(avatar);
                }
            }
            else if (asset is AnimatorOverrideController aoc
                && aoc.m_Controller != null
                && aoc.m_Controller.TryGet(out var baseController)
                && baseController != null)
            {
                deps.Add(baseController);
            }

            return ValueTask.FromResult(deps.Count == 0 && pinned.Count == 0
                ? PreviewDependencyBundle.Empty
                : new PreviewDependencyBundle(deps, pinned.ToArray()));
        }

        public ValueTask<PreviewDecodedPayload> DecodeAsync(
            PreviewPipelineContext context,
            PreviewDependencyBundle dependencies,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var asset = context.Request.AssetObject;
            var classId = context.CapabilityContext.EffectiveClassId;
            string controllerName = !string.IsNullOrWhiteSpace(context.Request.Identity.DisplayName)
                ? context.Request.Identity.DisplayName
                : classId.ToString();

            AnimatorController? controller = asset as AnimatorController;
            AnimatorOverrideController? overrideController = asset as AnimatorOverrideController;
            if (asset is Animator animator)
            {
                if (animator.m_GameObject != null && animator.m_GameObject.TryGet(out var go) && !string.IsNullOrWhiteSpace(go.m_Name))
                {
                    controllerName = go.m_Name;
                }

                if (animator.m_Controller != null && animator.m_Controller.TryGet(out var rac))
                {
                    if (rac is AnimatorController resolvedAc)
                    {
                        controller = resolvedAc;
                    }
                    else if (rac is AnimatorOverrideController resolvedAoc)
                    {
                        overrideController = resolvedAoc;
                    }
                }
            }

            if (overrideController != null
                && controller == null
                && overrideController.m_Controller != null
                && overrideController.m_Controller.TryGet(out var baseRac)
                && baseRac is AnimatorController baseAc)
            {
                controller = baseAc;
            }

            if (controller != null && !string.IsNullOrWhiteSpace(controller.m_Name))
            {
                controllerName = controller.m_Name;
            }
            else if (overrideController != null && !string.IsNullOrWhiteSpace(overrideController.m_Name))
            {
                controllerName = overrideController.m_Name;
            }

            int layerCount = controller?.m_Controller?.m_LayerArray?.Length ?? 0;
            int stateMachineCount = controller?.m_Controller?.m_StateMachineArray?.Length ?? 0;
            int parameterCount = controller?.m_Controller?.m_Values?.m_ValueArray?.Length ?? 0;
            int clipCount = controller?.m_AnimationClips?.Length ?? 0;
            int overridePairCount = overrideController?.m_Clips?.Length ?? 0;

            string summaryText;
            if (asset != null
                && context.TryGetService<AssetsManager>(AssetsManagerServiceKey, out var assetsManager)
                && assetsManager != null)
            {
                summaryText = AnimatorAnimationPreviewCoordinator.BuildAnimatorGraphPreviewText(
                    assetsManager,
                    asset,
                    cancellationToken);
            }
            else
            {
                summaryText = BuildStructuredAnimatorSummary(
                    controllerName,
                    classId,
                    controller,
                    overrideController,
                    layerCount,
                    stateMachineCount,
                    parameterCount,
                    clipCount,
                    overridePairCount);
            }

            var launchAction = new AnimatorGraphLaunchActionMetadata(
                ActionId: OpenGraphActionId,
                Label: "Open Animator Graph",
                CanLaunchInteractiveGraph: true,
                ControllerName: controllerName,
                AssetUniqueId: context.Request.Identity.AssetUniqueId,
                PathId: context.Request.Identity.PathId,
                ClassId: classId);

            var payload = new AnimatorPreviewPresentationPayload(
                ControllerName: controllerName,
                SourceClassId: classId,
                LayerCount: layerCount,
                StateMachineCount: stateMachineCount,
                ParameterCount: parameterCount,
                ClipCount: clipCount,
                OverridePairCount: overridePairCount,
                SummaryText: summaryText,
                GraphLaunchAction: launchAction);

            long estimatedBytes = Encoding.UTF8.GetByteCount(summaryText);
            return ValueTask.FromResult(new PreviewDecodedPayload(
                providerId: Descriptor.ProviderId,
                data: payload,
                formatName: classId.ToString(),
                sourceKind: classId.ToString(),
                estimatedMemory: new PreviewMemorySnapshot(estimatedBytes, 0, 0, 0, 0, 0)));
        }

        public ValueTask<PreviewPreparedData> PrepareDataAsync(
            PreviewPipelineContext context,
            PreviewDecodedPayload decoded,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.FromResult(new PreviewPreparedData(
                providerId: Descriptor.ProviderId,
                surfaceKind: PreviewSurfaceKind.AnimatorGraph,
                data: decoded.Data,
                sourceKind: decoded.SourceKind,
                estimatedMemory: decoded.EstimatedMemory));
        }

        public PreviewPresentationModel BuildPresentationModel(
            PreviewPipelineContext context,
            PreviewPreparedData prepared)
        {
            if (prepared.Data is not AnimatorPreviewPresentationPayload payload)
            {
                throw new InvalidOperationException("Prepared Animator presentation payload was missing.");
            }

            string subtitle = payload.OverridePairCount > 0
                ? string.Create(CultureInfo.InvariantCulture, $"{payload.OverridePairCount} override(s) | {payload.LayerCount} layer(s) | {payload.ClipCount} clip(s)")
                : string.Create(CultureInfo.InvariantCulture, $"{payload.LayerCount} layer(s) | {payload.StateMachineCount} state machine(s) | {payload.ParameterCount} parameter(s) | {payload.ClipCount} clip(s)");

            return new PreviewPresentationModel
            {
                SurfaceKind = PreviewSurfaceKind.AnimatorGraph,
                ProviderId = Descriptor.ProviderId,
                Title = payload.ControllerName,
                Subtitle = subtitle,
                MetadataSummary = subtitle,
                TextContent = payload.SummaryText,
                Badges = new[] { payload.SourceClassId.ToString(), "AnimatorGraph" },
                EstimatedMemory = prepared.EstimatedMemory,
                SourceKind = prepared.SourceKind,
                Payload = payload,
                Properties = new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["CanLaunchAnimatorGraph"] = payload.GraphLaunchAction.CanLaunchInteractiveGraph,
                    ["GraphLaunchAction"] = payload.GraphLaunchAction,
                    ["LayerCount"] = payload.LayerCount,
                    ["StateMachineCount"] = payload.StateMachineCount,
                    ["ParameterCount"] = payload.ParameterCount,
                    ["ClipCount"] = payload.ClipCount,
                    ["OverridePairCount"] = payload.OverridePairCount
                }
            };
        }

        public async ValueTask<IPreviewActiveHandle> InitializeAndRenderAsync(
            PreviewPipelineContext context,
            PreviewPresentationModel presentation,
            IPreviewSurfaceHost surfaceHost,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await surfaceHost.PresentAsync(context.Session, presentation, cancellationToken).ConfigureAwait(false);
            return new DelegatePreviewActiveHandle(
                Descriptor.ProviderId,
                presentation.SurfaceKind,
                captureMemory: () => presentation.EstimatedMemory);
        }

        private static string BuildStructuredAnimatorSummary(
            string name,
            ClassIDType sourceClassId,
            AnimatorController? controller,
            AnimatorOverrideController? overrideController,
            int layerCount,
            int stateMachineCount,
            int parameterCount,
            int clipCount,
            int overridePairCount)
        {
            var sb = new StringBuilder(512);
            sb.AppendLine($"{sourceClassId}: {name}");
            sb.AppendLine(string.Create(CultureInfo.InvariantCulture, $"Layers: {layerCount}"));
            sb.AppendLine(string.Create(CultureInfo.InvariantCulture, $"State Machines: {stateMachineCount}"));
            sb.AppendLine(string.Create(CultureInfo.InvariantCulture, $"Parameters: {parameterCount}"));
            sb.AppendLine(string.Create(CultureInfo.InvariantCulture, $"Referenced Clips: {clipCount}"));

            if (overrideController != null)
            {
                sb.AppendLine(string.Create(CultureInfo.InvariantCulture, $"Clip Overrides: {overridePairCount}"));
                if (overrideController.m_Clips != null)
                {
                    for (int i = 0; i < overrideController.m_Clips.Length; i++)
                    {
                        var pair = overrideController.m_Clips[i];
                        string original = pair.m_OriginalClip != null && pair.m_OriginalClip.TryGet(out var origClip)
                            ? origClip.m_Name
                            : $"PathID {pair.m_OriginalClip?.m_PathID ?? 0}";
                        string replacement = pair.m_OverrideClip != null && pair.m_OverrideClip.TryGet(out var repClip)
                            ? repClip.m_Name
                            : "(unassigned)";
                        sb.AppendLine($"  {original} -> {replacement}");
                    }
                }
            }

            if (controller?.m_AnimationClips != null && controller.m_AnimationClips.Length > 0)
            {
                sb.AppendLine();
                sb.AppendLine("Animation Clips:");
                for (int i = 0; i < controller.m_AnimationClips.Length; i++)
                {
                    var clipPtr = controller.m_AnimationClips[i];
                    string clipName = clipPtr != null && clipPtr.TryGet(out var clip) && !string.IsNullOrWhiteSpace(clip.m_Name)
                        ? clip.m_Name
                        : string.Create(CultureInfo.InvariantCulture, $"Clip #{i} (PathID {clipPtr?.m_PathID ?? 0})");
                    sb.AppendLine($"  - {clipName}");
                }
            }

            return sb.ToString().TrimEnd();
        }
    }

    public enum AnimationClipPreviewMode
    {
        SkeletalOrBlendShape3D = 0,
        SpritePPtr2D = 1
    }

    public sealed record Animation2DFrameDescriptor(
        float TimeSeconds,
        string AssetName,
        long PathId,
        ClassIDType ClassId);

    public sealed class AnimationClipPresentationPayload : IDisposable
    {
        private readonly OwnedResourceScope _ownedResources = new();
        private int _disposed;

        public AnimationClipPresentationPayload(
            string clipName,
            AnimationClipPreviewMode mode,
            PreviewSurfaceKind surfaceKind,
            float sampleRate,
            float durationSeconds,
            bool isLegacy,
            int rotationCurveCount,
            int positionCurveCount,
            int scaleCurveCount,
            int floatCurveCount,
            int pptrCurveCount,
            int eventCount,
            IReadOnlyList<Animation2DFrameDescriptor> twoDFrames,
            string summaryText,
            IEnumerable<IDisposable>? ownedResources = null)
        {
            ClipName = clipName;
            Mode = mode;
            SurfaceKind = surfaceKind;
            SampleRate = sampleRate;
            DurationSeconds = durationSeconds;
            IsLegacy = isLegacy;
            RotationCurveCount = rotationCurveCount;
            PositionCurveCount = positionCurveCount;
            ScaleCurveCount = scaleCurveCount;
            FloatCurveCount = floatCurveCount;
            PPtrCurveCount = pptrCurveCount;
            EventCount = eventCount;
            TwoDFrames = twoDFrames;
            SummaryText = summaryText;

            if (ownedResources != null)
            {
                foreach (var resource in ownedResources)
                {
                    _ownedResources.TryTrack(resource);
                }
            }
        }

        public string ClipName { get; }
        public AnimationClipPreviewMode Mode { get; }
        public PreviewSurfaceKind SurfaceKind { get; }
        public float SampleRate { get; }
        public float DurationSeconds { get; }
        public bool IsLegacy { get; }
        public int RotationCurveCount { get; }
        public int PositionCurveCount { get; }
        public int ScaleCurveCount { get; }
        public int FloatCurveCount { get; }
        public int PPtrCurveCount { get; }
        public int EventCount { get; }
        public IReadOnlyList<Animation2DFrameDescriptor> TwoDFrames { get; }
        public string SummaryText { get; }
        public bool IsDisposed => Volatile.Read(ref _disposed) != 0;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            _ownedResources.Dispose();
        }
    }

    public sealed class AnimationClipActiveHandle : IPreviewActiveHandle
    {
        private readonly object _sync = new();
        private readonly PreviewMemorySnapshot _memory;
        private double _currentTimeSeconds;
        private double _playbackSpeed = 1.0;
        private bool _isPlaying = true;
        private bool _wasPlayingBeforeSuspend;
        private int _disposed;

        public AnimationClipActiveHandle(
            string providerId,
            PreviewSurfaceKind surfaceKind,
            AnimationClipPreviewMode mode,
            double durationSeconds,
            PreviewMemorySnapshot memory)
        {
            ProviderId = providerId;
            SurfaceKind = surfaceKind;
            Mode = mode;
            DurationSeconds = Math.Max(0.0, durationSeconds);
            _memory = memory;
        }

        public string ProviderId { get; }
        public PreviewSurfaceKind SurfaceKind { get; }
        public AnimationClipPreviewMode Mode { get; }
        public double DurationSeconds { get; }
        public bool IsDisposed => Volatile.Read(ref _disposed) != 0;

        public double CurrentTimeSeconds { get { lock (_sync) { return _currentTimeSeconds; } } }
        public double PlaybackSpeed { get { lock (_sync) { return _playbackSpeed; } } }
        public bool IsPlaying { get { lock (_sync) { return _isPlaying; } } }

        internal void Seek(double seconds)
        {
            lock (_sync)
            {
                if (!IsDisposed)
                {
                    _currentTimeSeconds = DurationSeconds > 0.0
                        ? Math.Clamp(seconds, 0.0, DurationSeconds)
                        : Math.Max(0.0, seconds);
                }
            }
        }

        internal void SetPlaybackSpeed(double speed)
        {
            lock (_sync)
            {
                if (!IsDisposed && double.IsFinite(speed) && speed > 0.0)
                {
                    _playbackSpeed = speed;
                }
            }
        }

        public void Suspend()
        {
            lock (_sync)
            {
                if (IsDisposed)
                {
                    return;
                }

                _wasPlayingBeforeSuspend = _isPlaying;
                _isPlaying = false;
            }
        }

        public void Resume()
        {
            lock (_sync)
            {
                if (IsDisposed)
                {
                    return;
                }

                _isPlaying = _wasPlayingBeforeSuspend;
            }
        }

        public PreviewMemorySnapshot CaptureMemorySnapshot() =>
            IsDisposed ? PreviewMemorySnapshot.Zero : _memory;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            lock (_sync)
            {
                _isPlaying = false;
            }
        }

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }

    public sealed class AnimationClipPreviewProvider : IIncrementalPreviewProvider
    {
        public const string DefaultProviderId = "builtin.animation-clip";

        private static readonly IReadOnlySet<ClassIDType> SupportedIds = new HashSet<ClassIDType>
        {
            ClassIDType.AnimationClip
        };

        public PreviewProviderDescriptor Descriptor { get; } = new(
            ProviderId: DefaultProviderId,
            DisplayName: "AnimationClip Preview (3D & 2D)",
            Priority: 100,
            SupportedClassIds: SupportedIds,
            PrimarySurface: PreviewSurfaceKind.Mesh3D,
            IsExternalPlugin: false,
            SupportsIncrementalUpdates: true,
            SupportsSuspension: true,
            FallbackAllowed: true);

        public PreviewCapabilityVerdict EvaluateCapability(PreviewCapabilityContext context)
        {
            ArgumentNullException.ThrowIfNull(context);
            if (context.EffectiveClassId != ClassIDType.AnimationClip)
            {
                return PreviewCapabilityVerdict.Unsupported("Asset is not an AnimationClip.");
            }

            return PreviewCapabilityVerdict.Supported(specificity: 100, reason: "Built-in 3D/2D AnimationClip preview.");
        }

        public ValueTask<PreviewDependencyBundle> LoadDependenciesAsync(
            PreviewPipelineContext context,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var deps = new List<UnityObject>();
            var pinned = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            if (context.Request.AssetObject is AnimationClip clip)
            {
                if (clip.assetsFile?.fileName is { Length: > 0 } fileName)
                {
                    pinned.Add(fileName);
                }

                if (clip.m_PPtrCurves != null)
                {
                    var seen = new HashSet<UnityObject>(ReferenceEqualityComparer.Instance);
                    for (int i = 0; i < clip.m_PPtrCurves.Length; i++)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        var curve = clip.m_PPtrCurves[i];
                        if (curve?.curve == null)
                        {
                            continue;
                        }

                        for (int k = 0; k < curve.curve.Length; k++)
                        {
                            var pptr = curve.curve[k]?.value;
                            if (pptr != null && pptr.TryGet(out var target) && target != null && seen.Add(target))
                            {
                                deps.Add(target);
                                if (target.assetsFile?.fileName is { Length: > 0 } targetFile)
                                {
                                    pinned.Add(targetFile);
                                }
                            }
                        }
                    }
                }
            }

            return ValueTask.FromResult(deps.Count == 0 && pinned.Count == 0
                ? PreviewDependencyBundle.Empty
                : new PreviewDependencyBundle(deps, pinned.ToArray()));
        }

        public ValueTask<PreviewDecodedPayload> DecodeAsync(
            PreviewPipelineContext context,
            PreviewDependencyBundle dependencies,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var clip = context.Request.AssetObject as AnimationClip;
            string name = !string.IsNullOrWhiteSpace(clip?.m_Name)
                ? clip.m_Name
                : (!string.IsNullOrWhiteSpace(context.Request.Identity.DisplayName)
                    ? context.Request.Identity.DisplayName
                    : "AnimationClip");

            float sampleRate = clip?.m_SampleRate > 0f ? clip.m_SampleRate : 60f;
            bool isLegacy = clip?.m_Legacy ?? false;
            int rotCount = clip?.m_RotationCurves?.Length ?? 0;
            int posCount = clip?.m_PositionCurves?.Length ?? 0;
            int scaleCount = clip?.m_ScaleCurves?.Length ?? 0;
            int floatCount = clip?.m_FloatCurves?.Length ?? 0;
            int pptrCount = clip?.m_PPtrCurves?.Length ?? 0;
            int eventCount = clip?.m_Events?.Length ?? 0;

            var twoDFrames = new List<Animation2DFrameDescriptor>();
            float maxKeyframeTime = 0f;

            if (clip?.m_PPtrCurves != null)
            {
                for (int i = 0; i < clip.m_PPtrCurves.Length; i++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var curve = clip.m_PPtrCurves[i];
                    if (curve?.curve == null)
                    {
                        continue;
                    }

                    bool isSpriteOrTextureAttribute = string.IsNullOrEmpty(curve.attribute)
                        || curve.attribute.Contains("Sprite", StringComparison.OrdinalIgnoreCase)
                        || curve.attribute.Contains("Texture", StringComparison.OrdinalIgnoreCase);

                    for (int k = 0; k < curve.curve.Length; k++)
                    {
                        var kf = curve.curve[k];
                        if (kf == null)
                        {
                            continue;
                        }

                        if (kf.time > maxKeyframeTime)
                        {
                            maxKeyframeTime = kf.time;
                        }

                        if (kf.value != null && kf.value.TryGet(out var target) && target != null)
                        {
                            if (target is Sprite or Texture2D)
                            {
                                twoDFrames.Add(new Animation2DFrameDescriptor(
                                    kf.time,
                                    target is NamedObject named ? named.m_Name : target.type.ToString(),
                                    target.m_PathID,
                                    target.type));
                            }
                        }
                        else if (isSpriteOrTextureAttribute && kf.value != null && !kf.value.IsNull)
                        {
                            twoDFrames.Add(new Animation2DFrameDescriptor(
                                kf.time,
                                string.Create(CultureInfo.InvariantCulture, $"Frame #{kf.value.m_PathID}"),
                                kf.value.m_PathID,
                                ClassIDType.Sprite));
                        }
                    }
                }
            }

            twoDFrames.Sort(static (a, b) => a.TimeSeconds.CompareTo(b.TimeSeconds));

            float duration = clip?.m_MuscleClip != null
                ? Math.Max(0f, clip.m_MuscleClip.m_StopTime - clip.m_MuscleClip.m_StartTime)
                : maxKeyframeTime;
            if (duration <= 0f && maxKeyframeTime > 0f)
            {
                duration = maxKeyframeTime;
            }

            bool has3DTransformCurves = rotCount > 0
                || posCount > 0
                || scaleCount > 0
                || (clip?.m_MuscleClip?.m_Clip != null);

            bool is2D = twoDFrames.Count > 0 && !has3DTransformCurves;
            var mode = is2D ? AnimationClipPreviewMode.SpritePPtr2D : AnimationClipPreviewMode.SkeletalOrBlendShape3D;
            var surfaceKind = is2D ? PreviewSurfaceKind.Animation2D : PreviewSurfaceKind.Mesh3D;

            var sb = new StringBuilder(256);
            sb.AppendLine($"AnimationClip: {name}");
            sb.AppendLine($"Mode: {(is2D ? "2D Sprite PPtr Animation" : "3D Skeletal / BlendShape Animation")}");
            sb.AppendLine(string.Create(CultureInfo.InvariantCulture, $"Sample Rate: {sampleRate:F2} FPS | Duration: {duration:F3}s"));
            sb.AppendLine(string.Create(CultureInfo.InvariantCulture, $"Curves: Rot={rotCount}, Pos={posCount}, Scale={scaleCount}, Float={floatCount}, PPtr={pptrCount}"));
            if (is2D)
            {
                sb.AppendLine(string.Create(CultureInfo.InvariantCulture, $"2D Sprite Frames: {twoDFrames.Count:N0}"));
            }

            if (eventCount > 0)
            {
                sb.AppendLine(string.Create(CultureInfo.InvariantCulture, $"Events: {eventCount:N0}"));
            }

            var payload = new AnimationClipPresentationPayload(
                clipName: name,
                mode: mode,
                surfaceKind: surfaceKind,
                sampleRate: sampleRate,
                durationSeconds: duration,
                isLegacy: isLegacy,
                rotationCurveCount: rotCount,
                positionCurveCount: posCount,
                scaleCurveCount: scaleCount,
                floatCurveCount: floatCount,
                pptrCurveCount: pptrCount,
                eventCount: eventCount,
                twoDFrames: twoDFrames,
                summaryText: sb.ToString().TrimEnd());

            long managedBytes = (long)twoDFrames.Count * 64 + Encoding.UTF8.GetByteCount(payload.SummaryText);
            return ValueTask.FromResult(new PreviewDecodedPayload(
                providerId: Descriptor.ProviderId,
                data: payload,
                formatName: is2D ? "Animation2D" : "Animation3D",
                sourceKind: mode.ToString(),
                estimatedMemory: new PreviewMemorySnapshot(managedBytes, 0, 0, 0, 0, 0),
                ownsData: true));
        }

        public ValueTask<PreviewPreparedData> PrepareDataAsync(
            PreviewPipelineContext context,
            PreviewDecodedPayload decoded,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (decoded.Data is not AnimationClipPresentationPayload payload)
            {
                throw new InvalidOperationException("Decoded AnimationClip payload was missing.");
            }

            return ValueTask.FromResult(new PreviewPreparedData(
                providerId: Descriptor.ProviderId,
                surfaceKind: payload.SurfaceKind,
                data: payload,
                sourceKind: decoded.SourceKind,
                estimatedMemory: decoded.EstimatedMemory,
                ownsData: false));
        }

        public PreviewPresentationModel BuildPresentationModel(
            PreviewPipelineContext context,
            PreviewPreparedData prepared)
        {
            if (prepared.Data is not AnimationClipPresentationPayload payload)
            {
                throw new InvalidOperationException("Prepared AnimationClip payload was missing.");
            }

            string badge = payload.Mode == AnimationClipPreviewMode.SpritePPtr2D
                ? "2D Sprite Animation"
                : "3D Skeletal / BlendShape";

            string subtitle = payload.Mode == AnimationClipPreviewMode.SpritePPtr2D
                ? string.Create(CultureInfo.InvariantCulture, $"{payload.TwoDFrames.Count} frame(s) | {payload.SampleRate:F1} FPS | {payload.DurationSeconds:F2}s")
                : string.Create(CultureInfo.InvariantCulture, $"{payload.SampleRate:F1} FPS | {payload.DurationSeconds:F2}s | {(payload.IsLegacy ? "Legacy" : "Generic/Humanoid")}");

            return new PreviewPresentationModel
            {
                SurfaceKind = payload.SurfaceKind,
                ProviderId = Descriptor.ProviderId,
                Title = payload.ClipName,
                Subtitle = subtitle,
                MetadataSummary = payload.SummaryText,
                Badges = new[] { "AnimationClip", badge },
                EstimatedMemory = prepared.EstimatedMemory,
                SourceKind = prepared.SourceKind,
                Payload = payload,
                OwnsPayload = false,
                Properties = new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["AnimationMode"] = payload.Mode.ToString(),
                    ["SampleRate"] = payload.SampleRate,
                    ["DurationSeconds"] = payload.DurationSeconds,
                    ["TwoDFrameCount"] = payload.TwoDFrames.Count
                }
            };
        }

        public async ValueTask<IPreviewActiveHandle> InitializeAndRenderAsync(
            PreviewPipelineContext context,
            PreviewPresentationModel presentation,
            IPreviewSurfaceHost surfaceHost,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await surfaceHost.PresentAsync(context.Session, presentation, cancellationToken).ConfigureAwait(false);
            var payload = presentation.Payload as AnimationClipPresentationPayload;
            return new AnimationClipActiveHandle(
                Descriptor.ProviderId,
                presentation.SurfaceKind,
                payload?.Mode ?? AnimationClipPreviewMode.SkeletalOrBlendShape3D,
                payload?.DurationSeconds ?? 0.0,
                presentation.EstimatedMemory);
        }

        public Task RunIncrementalUpdatesAsync(
            PreviewPipelineContext context,
            IPreviewActiveHandle activeHandle,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.CompletedTask;
        }

        public ValueTask<bool> TryApplyInteractiveUpdateAsync(
            PreviewPipelineContext context,
            IPreviewActiveHandle activeHandle,
            PreviewInteractiveUpdate update,
            CancellationToken cancellationToken)
        {
            if (activeHandle is not AnimationClipActiveHandle animHandle || animHandle.IsDisposed)
            {
                return ValueTask.FromResult(false);
            }

            if ((string.Equals(update.Kind, PreviewInteractiveUpdate.PlaybackSeek, StringComparison.Ordinal)
                    || string.Equals(update.Kind, PreviewInteractiveUpdate.Time, StringComparison.Ordinal))
                && update.Parameters != null
                && update.Parameters.TryGetValue("TimeSeconds", out var timeObj))
            {
                animHandle.Seek(Convert.ToDouble(timeObj, CultureInfo.InvariantCulture));
                return ValueTask.FromResult(true);
            }

            if (string.Equals(update.Kind, PreviewInteractiveUpdate.PlaybackSpeed, StringComparison.Ordinal)
                && update.Parameters != null
                && update.Parameters.TryGetValue("Speed", out var speedObj))
            {
                animHandle.SetPlaybackSpeed(Convert.ToDouble(speedObj, CultureInfo.InvariantCulture));
                return ValueTask.FromResult(true);
            }

            return ValueTask.FromResult(false);
        }
    }

    public sealed record AvatarPreviewPresentationPayload(
        string AvatarName,
        int SkeletonNodeCount,
        int BonePathCount,
        int HumanoidBoneCount,
        bool IsHumanoid,
        IReadOnlyList<string> CompositeMeshCandidateNames,
        string SummaryText);

    public sealed class AvatarPreviewProvider : IIncrementalPreviewProvider
    {
        public const string DefaultProviderId = "builtin.avatar";

        private static readonly IReadOnlySet<ClassIDType> SupportedIds = new HashSet<ClassIDType>
        {
            ClassIDType.Avatar
        };

        public PreviewProviderDescriptor Descriptor { get; } = new(
            ProviderId: DefaultProviderId,
            DisplayName: "Avatar Skeleton Preview",
            Priority: 100,
            SupportedClassIds: SupportedIds,
            PrimarySurface: PreviewSurfaceKind.Mesh3D,
            IsExternalPlugin: false,
            SupportsIncrementalUpdates: true,
            SupportsSuspension: true,
            FallbackAllowed: true);

        public PreviewCapabilityVerdict EvaluateCapability(PreviewCapabilityContext context)
        {
            ArgumentNullException.ThrowIfNull(context);
            if (context.EffectiveClassId != ClassIDType.Avatar)
            {
                return PreviewCapabilityVerdict.Unsupported("Asset is not an Avatar.");
            }

            if (!context.RetainMeshData)
            {
                return PreviewCapabilityVerdict.Unsupported("Mesh data retention is disabled in preview options.", fallbackAllowed: true);
            }

            return PreviewCapabilityVerdict.Supported(specificity: 100, reason: "Built-in Avatar skeleton and composite mesh preview.");
        }

        public ValueTask<PreviewDependencyBundle> LoadDependenciesAsync(
            PreviewPipelineContext context,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var deps = new List<UnityObject>();
            var pinned = new List<string>();
            if (context.Request.AssetObject is Avatar avatar && avatar.assetsFile != null)
            {
                if (!string.IsNullOrWhiteSpace(avatar.assetsFile.fileName))
                {
                    pinned.Add(avatar.assetsFile.fileName);
                }

                var fileObjects = avatar.assetsFile.SnapshotObjects();
                for (int i = 0; i < fileObjects.Length; i++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (fileObjects[i] is Mesh or SkinnedMeshRenderer)
                    {
                        deps.Add(fileObjects[i]);
                    }
                }
            }

            return ValueTask.FromResult(deps.Count == 0 && pinned.Count == 0
                ? PreviewDependencyBundle.Empty
                : new PreviewDependencyBundle(deps, pinned));
        }

        public ValueTask<PreviewDecodedPayload> DecodeAsync(
            PreviewPipelineContext context,
            PreviewDependencyBundle dependencies,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var avatar = context.Request.AssetObject as Avatar;
            string name = !string.IsNullOrWhiteSpace(avatar?.m_Name)
                ? avatar.m_Name
                : (!string.IsNullOrWhiteSpace(context.Request.Identity.DisplayName) ? context.Request.Identity.DisplayName : "Avatar");

            int skeletonNodes = avatar?.m_Avatar?.m_AvatarSkeleton?.m_Node?.Length ?? 0;
            int tosCount = avatar?.m_TOS?.Length ?? 0;
            int humanBones = 0;
            if (avatar?.m_Avatar?.m_Human?.m_HumanBoneIndex is { Length: > 0 } boneIndices)
            {
                for (int i = 0; i < boneIndices.Length; i++)
                {
                    if (boneIndices[i] >= 0)
                    {
                        humanBones++;
                    }
                }
            }

            bool isHumanoid = humanBones > 0;
            var candidateNames = new List<string>();
            for (int i = 0; i < dependencies.Dependencies.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (dependencies.Dependencies[i] is Mesh mesh && !string.IsNullOrWhiteSpace(mesh.m_Name))
                {
                    candidateNames.Add(mesh.m_Name);
                }
            }

            var sb = new StringBuilder(256);
            sb.AppendLine($"Avatar: {name}");
            sb.AppendLine($"Rig Type: {(isHumanoid ? "Humanoid" : "Generic")}");
            sb.AppendLine(string.Create(CultureInfo.InvariantCulture, $"Skeleton Nodes: {skeletonNodes:N0}"));
            sb.AppendLine(string.Create(CultureInfo.InvariantCulture, $"Bone Path Entries (TOS): {tosCount:N0}"));
            if (isHumanoid)
            {
                sb.AppendLine(string.Create(CultureInfo.InvariantCulture, $"Mapped Humanoid Bones: {humanBones:N0}"));
            }

            if (candidateNames.Count > 0)
            {
                sb.AppendLine(string.Create(CultureInfo.InvariantCulture, $"Composite Mesh Candidates: {candidateNames.Count:N0}"));
            }

            var payload = new AvatarPreviewPresentationPayload(
                AvatarName: name,
                SkeletonNodeCount: skeletonNodes,
                BonePathCount: tosCount,
                HumanoidBoneCount: humanBones,
                IsHumanoid: isHumanoid,
                CompositeMeshCandidateNames: candidateNames,
                SummaryText: sb.ToString().TrimEnd());

            long gpuEstimate = (long)Math.Max(1, skeletonNodes) * 96;
            return ValueTask.FromResult(new PreviewDecodedPayload(
                providerId: Descriptor.ProviderId,
                data: payload,
                formatName: "UnityAvatar",
                sourceKind: isHumanoid ? "HumanoidAvatar" : "GenericAvatar",
                estimatedMemory: new PreviewMemorySnapshot(Encoding.UTF8.GetByteCount(payload.SummaryText), 0, gpuEstimate, 0, 0, 0)));
        }

        public ValueTask<PreviewPreparedData> PrepareDataAsync(
            PreviewPipelineContext context,
            PreviewDecodedPayload decoded,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.FromResult(new PreviewPreparedData(
                providerId: Descriptor.ProviderId,
                surfaceKind: PreviewSurfaceKind.Mesh3D,
                data: decoded.Data,
                sourceKind: decoded.SourceKind,
                estimatedMemory: decoded.EstimatedMemory));
        }

        public PreviewPresentationModel BuildPresentationModel(
            PreviewPipelineContext context,
            PreviewPreparedData prepared)
        {
            if (prepared.Data is not AvatarPreviewPresentationPayload payload)
            {
                throw new InvalidOperationException("Prepared Avatar presentation payload was missing.");
            }

            string subtitle = string.Create(
                CultureInfo.InvariantCulture,
                $"{(payload.IsHumanoid ? "Humanoid" : "Generic")} | {payload.SkeletonNodeCount} bone(s) | {payload.CompositeMeshCandidateNames.Count} candidate mesh(es)");

            return new PreviewPresentationModel
            {
                SurfaceKind = PreviewSurfaceKind.Mesh3D,
                ProviderId = Descriptor.ProviderId,
                Title = payload.AvatarName,
                Subtitle = subtitle,
                MetadataSummary = payload.SummaryText,
                Badges = new[] { "Avatar", payload.IsHumanoid ? "Humanoid" : "Generic" },
                EstimatedMemory = prepared.EstimatedMemory,
                SourceKind = prepared.SourceKind,
                Payload = payload,
                Properties = new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["SkeletonNodeCount"] = payload.SkeletonNodeCount,
                    ["HumanoidBoneCount"] = payload.HumanoidBoneCount,
                    ["CompositeCandidateCount"] = payload.CompositeMeshCandidateNames.Count
                }
            };
        }

        public async ValueTask<IPreviewActiveHandle> InitializeAndRenderAsync(
            PreviewPipelineContext context,
            PreviewPresentationModel presentation,
            IPreviewSurfaceHost surfaceHost,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await surfaceHost.PresentAsync(context.Session, presentation, cancellationToken).ConfigureAwait(false);
            return new MeshPreviewActiveHandle(
                Descriptor.ProviderId,
                presentation.SurfaceKind,
                presentation.EstimatedMemory,
                MeshPreviewIncrementalStage.Geometry);
        }

        public Task RunIncrementalUpdatesAsync(
            PreviewPipelineContext context,
            IPreviewActiveHandle activeHandle,
            CancellationToken cancellationToken)
        {
            if (activeHandle is MeshPreviewActiveHandle meshHandle && context.IsCurrentAndUsable)
            {
                cancellationToken.ThrowIfCancellationRequested();
                context.Session.ReportProgress(1, 2, "Skeleton", context.Request.Identity.DisplayName);
                meshHandle.AdvanceStage(MeshPreviewIncrementalStage.Materials);
                cancellationToken.ThrowIfCancellationRequested();
                context.Session.ReportProgress(2, 2, "CompositeCandidates", context.Request.Identity.DisplayName);
                meshHandle.AdvanceStage(MeshPreviewIncrementalStage.Textures);
            }

            return Task.CompletedTask;
        }

        public ValueTask<bool> TryApplyInteractiveUpdateAsync(
            PreviewPipelineContext context,
            IPreviewActiveHandle activeHandle,
            PreviewInteractiveUpdate update,
            CancellationToken cancellationToken)
        {
            return ValueTask.FromResult(
                activeHandle is MeshPreviewActiveHandle { IsDisposed: false }
                && (string.Equals(update.Kind, PreviewInteractiveUpdate.Camera, StringComparison.Ordinal)
                    || string.Equals(update.Kind, PreviewInteractiveUpdate.DisplayMode, StringComparison.Ordinal)));
        }
    }
}

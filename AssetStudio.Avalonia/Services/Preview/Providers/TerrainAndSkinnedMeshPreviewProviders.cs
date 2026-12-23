#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Numerics;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.Services.Preview.Pipeline;
using AssetStudio.Avalonia.ViewModels;
using AssetStudio.Models;
using NumericsMatrix4x4 = System.Numerics.Matrix4x4;
using NumericsVector3 = System.Numerics.Vector3;
using NumericsVector4 = System.Numerics.Vector4;

namespace AssetStudio.Avalonia.Services.Preview.Providers
{
    public sealed class TerrainMetadataSummary
    {
        public string Name { get; init; } = string.Empty;
        public int HeightmapWidth { get; init; }
        public int HeightmapHeight { get; init; }
        public NumericsVector3 TerrainSize { get; init; }
        public NumericsVector3 Scale { get; init; }
        public bool HasValidHeightmap { get; init; }
        public bool HasHoles { get; init; }
        public int SplatLayerCount { get; init; }
        public IReadOnlyList<string> SplatLayerNames { get; init; } = Array.Empty<string>();
        public int AlphaTextureCount { get; init; }
        public int AlphamapResolution { get; init; }
        public int BaseMapResolution { get; init; }
        public int DetailPrototypeCount { get; init; }
        public int DetailPatchCount { get; init; }
        public int TreePrototypeCount { get; init; }
        public int TreeInstanceCount { get; init; }
        public bool FromTerrainComponent { get; init; }
        public bool ComponentEnabled { get; init; } = true;
        public string? MaterialTemplateName { get; init; }
        public string FormattedText { get; init; } = string.Empty;
    }

    public sealed class TerrainPreviewPayload : IDisposable
    {
        public TerrainData? TerrainData { get; init; }
        public Terrain? TerrainComponent { get; init; }
        public Scene3DPreviewSnapshot? Snapshot { get; init; }
        public TerrainMetadataSummary Summary { get; init; } = new();
        public bool HasRenderableGeometry { get; init; }
        public int PatchCount { get; init; }
        public int VertexCount { get; init; }
        public int TriangleCount { get; init; }

        public void Dispose()
        {
        }
    }

    public sealed record SkinnedMeshBlendShapeInfo(
        int Index,
        string Name,
        float Weight,
        int FrameCount)
    {
        public bool IsActive => MathF.Abs(Weight) > 0.0001f;
    }

    public sealed class SkinnedMeshPreviewPayload : IDisposable
    {
        public SkinnedMeshRenderer? Renderer { get; init; }
        public Mesh? Mesh { get; init; }
        public Scene3DPreviewSnapshot? Snapshot { get; init; }
        public IReadOnlyList<Material?> Materials { get; init; } = Array.Empty<Material?>();
        public IReadOnlyList<SkinnedMeshBlendShapeInfo> BlendShapes { get; init; } = Array.Empty<SkinnedMeshBlendShapeInfo>();
        public float[] InitialBlendShapeWeights { get; init; } = Array.Empty<float>();
        public int BoneCount { get; init; }
        public int ResolvedBoneCount { get; init; }
        public int BindPoseCount { get; init; }
        public string? RootBoneName { get; init; }
        public int VertexCount { get; init; }
        public int SubMeshCount { get; init; }
        public bool HasRenderableMesh { get; init; }
        public string MetadataSummary { get; init; } = string.Empty;

        public void Dispose()
        {
        }
    }

    public sealed class TerrainDataPreviewProvider : IPreviewProvider
    {
        public const string DefaultProviderId = "builtin.terraindata";
        private const int TerrainPatchCellSpan = 256;

        private static readonly IReadOnlySet<ClassIDType> SupportedClasses =
            new HashSet<ClassIDType>
            {
                ClassIDType.TerrainData,
                ClassIDType.Terrain
            };

        public PreviewProviderDescriptor Descriptor { get; } = new(
            ProviderId: DefaultProviderId,
            DisplayName: "TerrainData 3D Preview",
            Priority: 100,
            SupportedClassIds: SupportedClasses,
            PrimarySurface: PreviewSurfaceKind.Terrain,
            IsExternalPlugin: false,
            SupportsIncrementalUpdates: false,
            SupportsSuspension: true,
            FallbackAllowed: true);

        public PreviewCapabilityVerdict EvaluateCapability(PreviewCapabilityContext context)
        {
            ArgumentNullException.ThrowIfNull(context);
            if (!context.EnablePreview)
            {
                return PreviewCapabilityVerdict.Unsupported("Preview is disabled.");
            }

            var classId = context.EffectiveClassId;
            if (classId == ClassIDType.TerrainData || context.AssetObject is TerrainData)
            {
                return PreviewCapabilityVerdict.Supported(specificity: 25, reason: "Matched TerrainData asset.");
            }

            if (classId == ClassIDType.Terrain || context.AssetObject is Terrain)
            {
                return PreviewCapabilityVerdict.Supported(specificity: 20, reason: "Matched Terrain component.");
            }

            return PreviewCapabilityVerdict.Unsupported("Asset is neither TerrainData nor Terrain.");
        }

        public ValueTask<PreviewDependencyBundle> LoadDependenciesAsync(
            PreviewPipelineContext context,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var asset = context.Request.AssetObject ?? context.CapabilityContext.AssetObject;
            if (asset == null)
            {
                return ValueTask.FromResult(PreviewDependencyBundle.Empty);
            }

            var deps = new List<AssetStudio.Object> { asset };
            var seen = new HashSet<AssetStudio.Object> { asset };
            var pinned = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            PreviewProviderSupport.AddSourceFileIfPresent(pinned, asset);

            Terrain? terrainComponent = asset as Terrain;
            TerrainData? terrainData = asset as TerrainData;
            Material? materialTemplate = null;

            if (terrainComponent != null)
            {
                if (terrainComponent.m_TerrainData != null
                    && !terrainComponent.m_TerrainData.IsNull
                    && terrainComponent.m_TerrainData.TryGet(out var resolvedData)
                    && resolvedData != null)
                {
                    terrainData = resolvedData;
                    if (seen.Add(resolvedData))
                    {
                        deps.Add(resolvedData);
                        PreviewProviderSupport.AddSourceFileIfPresent(pinned, resolvedData);
                    }
                }

                if (terrainComponent.m_MaterialTemplate != null
                    && !terrainComponent.m_MaterialTemplate.IsNull
                    && terrainComponent.m_MaterialTemplate.TryGet(out materialTemplate)
                    && materialTemplate != null
                    && seen.Add(materialTemplate))
                {
                    deps.Add(materialTemplate);
                    PreviewProviderSupport.AddSourceFileIfPresent(pinned, materialTemplate);
                }
            }

            var resolvedLayerNames = new List<string>();
            if (terrainData != null)
            {
                var splatDb = terrainData.m_SplatDatabase;
                if (splatDb != null)
                {
                    for (int i = 0; i < splatDb.m_TerrainLayers.Count; i++)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        var layerPtr = splatDb.m_TerrainLayers[i];
                        if (layerPtr != null && !layerPtr.IsNull && layerPtr.TryGet(out var layer) && layer != null)
                        {
                            if (seen.Add(layer))
                            {
                                deps.Add(layer);
                                PreviewProviderSupport.AddSourceFileIfPresent(pinned, layer);
                            }

                            resolvedLayerNames.Add(!string.IsNullOrWhiteSpace(layer.m_Name)
                                ? $"{layer.m_Name} (tile {layer.m_TileSize.X:0.##}x{layer.m_TileSize.Y:0.##})"
                                : $"TerrainLayer #{i}");
                        }
                        else
                        {
                            resolvedLayerNames.Add($"TerrainLayer #{i} (PathID {layerPtr?.m_PathID ?? 0})");
                        }
                    }

                    if (splatDb.m_TerrainLayers.Count == 0)
                    {
                        for (int i = 0; i < splatDb.m_Splats.Count; i++)
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            var proto = splatDb.m_Splats[i];
                            Texture2D? tex = null;
                            if (proto?.texture != null && !proto.texture.IsNull)
                            {
                                proto.texture.TryGet(out tex);
                            }

                            if (tex != null && seen.Add(tex))
                            {
                                deps.Add(tex);
                                PreviewProviderSupport.AddSourceFileIfPresent(pinned, tex);
                            }

                            resolvedLayerNames.Add(!string.IsNullOrWhiteSpace(tex?.m_Name)
                                ? $"{tex.m_Name} (tile {proto!.tileSize.X:0.##}x{proto.tileSize.Y:0.##})"
                                : $"SplatPrototype #{i}");
                        }
                    }

                    for (int i = 0; i < splatDb.m_AlphaTextures.Count; i++)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        var alphaPtr = splatDb.m_AlphaTextures[i];
                        if (alphaPtr != null && !alphaPtr.IsNull && alphaPtr.TryGet(out var alphaTex) && alphaTex != null && seen.Add(alphaTex))
                        {
                            deps.Add(alphaTex);
                            PreviewProviderSupport.AddSourceFileIfPresent(pinned, alphaTex);
                        }
                    }
                }
            }

            var metadata = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["TerrainComponent"] = terrainComponent,
                ["TerrainData"] = terrainData,
                ["MaterialTemplate"] = materialTemplate,
                ["SplatLayerNames"] = resolvedLayerNames
            };

            return ValueTask.FromResult(new PreviewDependencyBundle(
                dependencies: deps,
                pinnedSourceFiles: new List<string>(pinned),
                metadata: metadata));
        }

        public ValueTask<PreviewDecodedPayload> DecodeAsync(
            PreviewPipelineContext context,
            PreviewDependencyBundle dependencies,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var terrainComponent = dependencies.Metadata.TryGetValue("TerrainComponent", out var rawComp) ? rawComp as Terrain : null;
            var terrainData = dependencies.Metadata.TryGetValue("TerrainData", out var rawData) ? rawData as TerrainData : null;
            var materialTemplate = dependencies.Metadata.TryGetValue("MaterialTemplate", out var rawMat) ? rawMat as Material : null;
            var splatNames = dependencies.Metadata.TryGetValue("SplatLayerNames", out var rawNames) && rawNames is List<string> list
                ? (IReadOnlyList<string>)list
                : Array.Empty<string>();

            string title = ResolveTerrainTitle(context, terrainComponent, terrainData);
            var summary = BuildTerrainMetadataSummary(title, terrainComponent, terrainData, materialTemplate, splatNames);

            Scene3DPreviewSnapshot? snapshot = null;
            int patchCount = 0;
            int vertexCount = 0;
            int triangleCount = 0;
            long gpuEstimateBytes = 0;
            string? warning = null;

            if (terrainData != null && terrainData.HasValidHeightmap && !terrainData.IsTruncated)
            {
                try
                {
                    snapshot = BuildTerrainSnapshot(
                        terrainData,
                        title,
                        cancellationToken,
                        out patchCount,
                        out vertexCount,
                        out triangleCount,
                        out gpuEstimateBytes);

                    if (snapshot.Items.Count == 0)
                    {
                        warning = "TerrainData heightmap produced no visible surface triangles (all cells masked as holes); displaying structured metadata.";
                        snapshot = null;
                    }
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    warning = $"Terrain heightmap geometry generation degraded to metadata: {ex.Message}";
                    snapshot = null;
                }
            }
            else
            {
                warning = terrainData == null
                    ? "Terrain component does not reference a loaded TerrainData asset; displaying structured metadata."
                    : (terrainData.IsTruncated
                        ? "TerrainData is truncated; displaying structured metadata."
                        : "TerrainData heightmap is empty or invalid; displaying structured metadata.");
            }

            var metadata = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["TerrainComponent"] = terrainComponent,
                ["TerrainData"] = terrainData,
                ["Summary"] = summary,
                ["PatchCount"] = patchCount,
                ["VertexCount"] = vertexCount,
                ["TriangleCount"] = triangleCount,
                ["Warning"] = warning
            };

            return ValueTask.FromResult(new PreviewDecodedPayload(
                providerId: DefaultProviderId,
                data: snapshot,
                formatName: "TerrainHeightmap",
                sourceKind: snapshot != null ? "terrain-3d-mesh" : "terrain-metadata",
                estimatedMemory: new PreviewMemorySnapshot(summary.FormattedText.Length * 2L, 0, gpuEstimateBytes, 0, 0, 0),
                metadata: metadata,
                ownsData: false));
        }

        public ValueTask<PreviewPreparedData> PrepareDataAsync(
            PreviewPipelineContext context,
            PreviewDecodedPayload decoded,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var terrainComponent = decoded.Metadata.TryGetValue("TerrainComponent", out var rawComp) ? rawComp as Terrain : null;
            var terrainData = decoded.Metadata.TryGetValue("TerrainData", out var rawData) ? rawData as TerrainData : null;
            var summary = decoded.Metadata.TryGetValue("Summary", out var rawSum) && rawSum is TerrainMetadataSummary s
                ? s
                : new TerrainMetadataSummary();
            int patchCount = decoded.Metadata.TryGetValue("PatchCount", out var rawPatch) && rawPatch is int p ? p : 0;
            int vertexCount = decoded.Metadata.TryGetValue("VertexCount", out var rawVert) && rawVert is int v ? v : 0;
            int triangleCount = decoded.Metadata.TryGetValue("TriangleCount", out var rawTri) && rawTri is int t ? t : 0;
            var warning = decoded.Metadata.TryGetValue("Warning", out var rawWarn) ? rawWarn as string : null;
            var snapshot = decoded.Data as Scene3DPreviewSnapshot;

            var diagnostics = new List<PreviewDiagnostic>();
            if (!string.IsNullOrWhiteSpace(warning))
            {
                diagnostics.Add(new PreviewDiagnostic(
                    Code: "TERRAIN_HEIGHTMAP_UNAVAILABLE",
                    Severity: PreviewDiagnosticSeverity.Warning,
                    Stage: "PreparingData",
                    ProviderId: DefaultProviderId,
                    Message: warning));
            }

            var payload = new TerrainPreviewPayload
            {
                TerrainData = terrainData,
                TerrainComponent = terrainComponent,
                Snapshot = snapshot,
                Summary = summary,
                HasRenderableGeometry = snapshot != null && snapshot.Items.Count > 0,
                PatchCount = patchCount,
                VertexCount = vertexCount,
                TriangleCount = triangleCount
            };

            return ValueTask.FromResult(new PreviewPreparedData(
                providerId: DefaultProviderId,
                surfaceKind: PreviewSurfaceKind.Terrain,
                data: payload,
                sourceKind: decoded.SourceKind,
                estimatedMemory: decoded.EstimatedMemory,
                diagnostics: diagnostics,
                ownsData: true));
        }

        public PreviewPresentationModel BuildPresentationModel(
            PreviewPipelineContext context,
            PreviewPreparedData prepared)
        {
            var payload = prepared.Data as TerrainPreviewPayload ?? new TerrainPreviewPayload();
            var summary = payload.Summary;
            var title = !string.IsNullOrWhiteSpace(summary.Name)
                ? summary.Name
                : PreviewProviderSupport.ResolveDisplayName(context, payload.TerrainData);

            var badges = new List<string> { "Terrain" };
            if (summary.HeightmapWidth > 0 && summary.HeightmapHeight > 0)
            {
                badges.Add($"{summary.HeightmapWidth}x{summary.HeightmapHeight}");
            }

            badges.Add($"{summary.SplatLayerCount} layers");
            if (!payload.HasRenderableGeometry)
            {
                badges.Add("Metadata Only");
            }

            string subtitle = payload.HasRenderableGeometry
                ? string.Create(
                    CultureInfo.InvariantCulture,
                    $"{summary.HeightmapWidth}x{summary.HeightmapHeight} heightmap • {payload.TriangleCount:N0} tris • {summary.SplatLayerCount} splat layers")
                : $"{summary.HeightmapWidth}x{summary.HeightmapHeight} • Metadata summary";

            return new PreviewPresentationModel
            {
                SurfaceKind = PreviewSurfaceKind.Terrain,
                ProviderId = DefaultProviderId,
                Title = title,
                Subtitle = subtitle,
                MetadataSummary = summary.FormattedText,
                TextContent = summary.FormattedText,
                SourceKind = prepared.SourceKind,
                Badges = badges,
                Diagnostics = prepared.Diagnostics,
                EstimatedMemory = prepared.EstimatedMemory,
                Payload = payload,
                OwnsPayload = false,
                Properties = new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["HasRenderableGeometry"] = payload.HasRenderableGeometry,
                    ["Snapshot"] = payload.Snapshot,
                    ["PatchCount"] = payload.PatchCount,
                    ["VertexCount"] = payload.VertexCount,
                    ["TriangleCount"] = payload.TriangleCount,
                    ["HeightmapWidth"] = summary.HeightmapWidth,
                    ["HeightmapHeight"] = summary.HeightmapHeight,
                    ["TerrainSize"] = summary.TerrainSize,
                    ["SplatLayerCount"] = summary.SplatLayerCount,
                    ["DetailPrototypeCount"] = summary.DetailPrototypeCount,
                    ["TreePrototypeCount"] = summary.TreePrototypeCount,
                    ["TreeInstanceCount"] = summary.TreeInstanceCount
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
            var memory = presentation.EstimatedMemory;
            return new DelegatePreviewActiveHandle(DefaultProviderId, PreviewSurfaceKind.Terrain, captureMemory: () => memory);
        }

        private static Scene3DPreviewSnapshot BuildTerrainSnapshot(
            TerrainData data,
            string title,
            CancellationToken cancellationToken,
            out int patchCount,
            out int vertexCount,
            out int triangleCount,
            out long gpuBytes)
        {
            var hm = data.m_Heightmap;
            int cellsX = hm.EffectiveWidth - 1;
            int cellsZ = hm.EffectiveHeight - 1;

            var uniqueMeshes = new List<Scene3DUniqueMesh>();
            var items = new List<Scene3DRenderItem>();
            var sceneMin = new NumericsVector3(float.PositiveInfinity, float.PositiveInfinity, float.PositiveInfinity);
            var sceneMax = new NumericsVector3(float.NegativeInfinity, float.NegativeInfinity, float.NegativeInfinity);
            bool hasBounds = false;

            vertexCount = 0;
            triangleCount = 0;
            gpuBytes = 0;

            for (int z = 0; z < cellsZ; z += TerrainPatchCellSpan)
            {
                for (int x = 0; x < cellsX; x += TerrainPatchCellSpan)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    int endX = Math.Min(x + TerrainPatchCellSpan, cellsX);
                    int endZ = Math.Min(z + TerrainPatchCellSpan, cellsZ);
                    var patch = new TerrainPatch(x, z, endX - x + 1, endZ - z + 1);
                    var geometry = Scene3DTerrainGeometry.Build(data, patch);
                    if (!geometry.IsValid)
                    {
                        continue;
                    }

                    ComputeBounds(geometry.InterleavedPosNormUv, out var localMin, out var localMax);
                    int meshIdx = uniqueMeshes.Count;
                    string patchName = $"{title} [{x},{z}]";

                    uniqueMeshes.Add(new Scene3DUniqueMesh
                    {
                        MeshIndex = meshIdx,
                        Name = patchName,
                        PreparedGeometry = geometry,
                        MeshSourceFileName = data.assetsFile?.fileName ?? string.Empty,
                        MeshOriginalPath = data.assetsFile?.originalPath,
                        MeshPathId = data.m_PathID,
                        TerrainPatch = patch,
                        LocalMin = localMin,
                        LocalMax = localMax
                    });

                    items.Add(new Scene3DRenderItem
                    {
                        Index = items.Count,
                        MeshIndex = meshIdx,
                        MeshSourceFileName = data.assetsFile?.fileName ?? string.Empty,
                        MeshPathId = data.m_PathID,
                        Name = patchName,
                        HierarchyPath = patchName,
                        Layer = 0,
                        LayerName = "Default",
                        IsActive = true,
                        WorldMatrix = NumericsMatrix4x4.Identity,
                        WorldMin = localMin,
                        WorldMax = localMax,
                        Tint = new NumericsVector4(0.68f, 0.76f, 0.62f, 1.0f),
                        UvScaleOffset = new NumericsVector4(1f, 1f, 0f, 0f),
                        Metallic = 0f,
                        Roughness = 0.92f,
                        ShadingMode = Scene3DShadingMode.PbrApproximation,
                        SourceFileName = data.assetsFile?.fileName ?? string.Empty
                    });

                    int patchVerts = geometry.InterleavedPosNormUv.Length / Scene3DMeshGeometryPayload.VertexFloatStride;
                    int patchTris = geometry.Indices.Length / 3;
                    vertexCount += patchVerts;
                    triangleCount += patchTris;
                    gpuBytes += (long)geometry.InterleavedPosNormUv.Length * sizeof(float) + (long)geometry.Indices.Length * sizeof(int);

                    if (!hasBounds)
                    {
                        sceneMin = localMin;
                        sceneMax = localMax;
                        hasBounds = true;
                    }
                    else
                    {
                        sceneMin = NumericsVector3.Min(sceneMin, localMin);
                        sceneMax = NumericsVector3.Max(sceneMax, localMax);
                    }
                }
            }

            if (!hasBounds)
            {
                sceneMin = new NumericsVector3(-1f, -1f, -1f);
                sceneMax = new NumericsVector3(1f, 1f, 1f);
            }

            patchCount = uniqueMeshes.Count;
            return new Scene3DPreviewSnapshot
            {
                SceneTitle = title,
                UniqueMeshes = uniqueMeshes,
                UniqueTextures = Array.Empty<Scene3DTextureRef>(),
                Items = items,
                Layers = items.Count > 0 ? new SceneLayerSummary[] { new(0, "Default", items.Count) } : Array.Empty<SceneLayerSummary>(),
                BoundsMin = sceneMin,
                BoundsMax = sceneMax,
                FocusBoundsMin = sceneMin,
                FocusBoundsMax = sceneMax,
                RendererItemCount = items.Count
            };
        }

        private static void ComputeBounds(float[] interleaved, out NumericsVector3 min, out NumericsVector3 max)
        {
            min = new NumericsVector3(float.PositiveInfinity, float.PositiveInfinity, float.PositiveInfinity);
            max = new NumericsVector3(float.NegativeInfinity, float.NegativeInfinity, float.NegativeInfinity);
            int stride = Scene3DMeshGeometryPayload.VertexFloatStride;
            for (int i = 0; i + 2 < interleaved.Length; i += stride)
            {
                var p = new NumericsVector3(interleaved[i], interleaved[i + 1], interleaved[i + 2]);
                min = NumericsVector3.Min(min, p);
                max = NumericsVector3.Max(max, p);
            }
        }

        private static string ResolveTerrainTitle(PreviewPipelineContext context, Terrain? component, TerrainData? data)
        {
            if (component?.m_GameObject != null && !component.m_GameObject.IsNull && component.m_GameObject.TryGet(out var go) && !string.IsNullOrWhiteSpace(go?.m_Name))
            {
                return go.m_Name;
            }

            if (!string.IsNullOrWhiteSpace(data?.m_Name))
            {
                return data.m_Name;
            }

            return PreviewProviderSupport.ResolveDisplayName(context, data);
        }

        private static TerrainMetadataSummary BuildTerrainMetadataSummary(
            string title,
            Terrain? component,
            TerrainData? data,
            Material? materialTemplate,
            IReadOnlyList<string> splatNames)
        {
            var hm = data?.m_Heightmap;
            var splat = data?.m_SplatDatabase;
            var detail = data?.m_DetailDatabase;

            int width = hm?.EffectiveWidth ?? 0;
            int height = hm?.EffectiveHeight ?? 0;
            var size = hm != null
                ? new NumericsVector3(hm.TerrainSize.X, hm.TerrainSize.Y, hm.TerrainSize.Z)
                : NumericsVector3.Zero;
            var scale = hm != null
                ? new NumericsVector3(hm.m_Scale.X, hm.m_Scale.Y, hm.m_Scale.Z)
                : NumericsVector3.Zero;

            int layerCount = splat != null
                ? (splat.m_TerrainLayers.Count > 0 ? splat.m_TerrainLayers.Count : splat.m_Splats.Count)
                : 0;
            int alphaCount = splat?.m_AlphaTextures.Count ?? 0;
            int detailProtos = detail?.m_DetailPrototypes.Count ?? 0;
            int detailPatches = detail?.m_Patches.Count ?? 0;
            int treeProtos = detail?.m_TreePrototypes.Count ?? 0;
            int treeInstances = detail?.m_TreeInstances.Count ?? 0;

            var sb = new StringBuilder();
            sb.AppendLine($"Terrain: {title}");
            if (component != null)
            {
                sb.AppendLine($"Component Enabled: {component.Enabled} | Draw Heightmap: {component.m_DrawHeightmap} | Instanced: {component.m_DrawInstanced}");
                sb.AppendLine(string.Create(CultureInfo.InvariantCulture, $"Distances: Tree={component.m_TreeDistance:0.##}, Detail={component.m_DetailObjectDistance:0.##}, Splat={component.m_SplatMapDistance:0.##}"));
                if (!string.IsNullOrWhiteSpace(materialTemplate?.m_Name))
                {
                    sb.AppendLine($"Material Template: {materialTemplate.m_Name}");
                }
            }

            if (data != null)
            {
                sb.AppendLine($"Heightmap Resolution: {width}x{height} (Valid: {data.HasValidHeightmap})");
                sb.AppendLine(string.Create(CultureInfo.InvariantCulture, $"World Size: {size.X:0.##} x {size.Y:0.##} x {size.Z:0.##}"));
                sb.AppendLine(string.Create(CultureInfo.InvariantCulture, $"Sample Scale: ({scale.X:0.###}, {scale.Y:0.###}, {scale.Z:0.###})"));
                if (hm?.m_Holes is { Length: > 0 })
                {
                    sb.AppendLine($"Hole Mask Samples: {hm.m_Holes.Length:N0}");
                }

                sb.AppendLine($"Splat Layers: {layerCount} | Alpha Textures: {alphaCount} (Alphamap: {splat?.m_AlphamapResolution ?? 0}, BaseMap: {splat?.m_BaseMapResolution ?? 0})");
                if (splatNames.Count > 0)
                {
                    for (int i = 0; i < splatNames.Count; i++)
                    {
                        sb.AppendLine($"  [{i}] {splatNames[i]}");
                    }
                }

                sb.AppendLine($"Details: {detailProtos} prototypes, {detailPatches} patches");
                sb.AppendLine($"Trees: {treeProtos} prototypes, {treeInstances:N0} instances");
            }
            else
            {
                sb.AppendLine("TerrainData: (Not resolved)");
            }

            return new TerrainMetadataSummary
            {
                Name = title,
                HeightmapWidth = width,
                HeightmapHeight = height,
                TerrainSize = size,
                Scale = scale,
                HasValidHeightmap = data?.HasValidHeightmap ?? false,
                HasHoles = hm?.m_Holes is { Length: > 0 },
                SplatLayerCount = layerCount,
                SplatLayerNames = splatNames,
                AlphaTextureCount = alphaCount,
                AlphamapResolution = splat?.m_AlphamapResolution ?? 0,
                BaseMapResolution = splat?.m_BaseMapResolution ?? 0,
                DetailPrototypeCount = detailProtos,
                DetailPatchCount = detailPatches,
                TreePrototypeCount = treeProtos,
                TreeInstanceCount = treeInstances,
                FromTerrainComponent = component != null,
                ComponentEnabled = component?.Enabled ?? true,
                MaterialTemplateName = materialTemplate?.m_Name,
                FormattedText = sb.ToString().TrimEnd()
            };
        }
    }

    public sealed class SkinnedMeshPreviewProvider : IIncrementalPreviewProvider
    {
        public const string DefaultProviderId = "builtin.skinnedmesh";

        private static readonly IReadOnlySet<ClassIDType> SupportedClasses =
            new HashSet<ClassIDType> { ClassIDType.SkinnedMeshRenderer };

        private sealed class ActiveSkinnedMeshHandle : IPreviewActiveHandle
        {
            private readonly object _lock = new();
            private readonly IPreviewSurfaceHost _surfaceHost;
            private readonly SkinnedMeshRenderer? _renderer;
            private readonly Mesh? _mesh;
            private readonly IReadOnlyList<Material?> _materials;
            private readonly int _boneCount;
            private readonly int _resolvedBoneCount;
            private readonly int _bindPoseCount;
            private readonly string? _rootBoneName;
            private readonly int _vertexCount;
            private readonly int _subMeshCount;
            private readonly List<SkinnedMeshBlendShapeInfo> _blendShapes;
            private readonly long _gpuBytes;
            private int _disposed;

            public ActiveSkinnedMeshHandle(
                SkinnedMeshPreviewPayload payload,
                long gpuBytes,
                IPreviewSurfaceHost surfaceHost)
            {
                _renderer = payload.Renderer;
                _mesh = payload.Mesh;
                _materials = payload.Materials;
                _boneCount = payload.BoneCount;
                _resolvedBoneCount = payload.ResolvedBoneCount;
                _bindPoseCount = payload.BindPoseCount;
                _rootBoneName = payload.RootBoneName;
                _vertexCount = payload.VertexCount;
                _subMeshCount = payload.SubMeshCount;
                _blendShapes = new List<SkinnedMeshBlendShapeInfo>(payload.BlendShapes);
                _gpuBytes = Math.Max(0L, gpuBytes);
                _surfaceHost = surfaceHost;
            }

            public IPreviewSurfaceHost SurfaceHost => _surfaceHost;
            public SkinnedMeshRenderer? Renderer => _renderer;
            public Mesh? Mesh => _mesh;
            public IReadOnlyList<Material?> Materials => _materials;
            public int BoneCount => _boneCount;
            public int ResolvedBoneCount => _resolvedBoneCount;
            public int BindPoseCount => _bindPoseCount;
            public string? RootBoneName => _rootBoneName;
            public int VertexCount => _vertexCount;
            public int SubMeshCount => _subMeshCount;
            public string ProviderId => DefaultProviderId;
            public PreviewSurfaceKind SurfaceKind => PreviewSurfaceKind.Mesh3D;

            public bool TryUpdateBlendShape(int? index, string? name, float weight, out IReadOnlyList<SkinnedMeshBlendShapeInfo> snapshot, out float[] weights)
            {
                lock (_lock)
                {
                    if (_disposed != 0 || _blendShapes.Count == 0)
                    {
                        snapshot = Array.Empty<SkinnedMeshBlendShapeInfo>();
                        weights = Array.Empty<float>();
                        return false;
                    }

                    int targetIdx = -1;
                    if (index.HasValue && index.Value >= 0 && index.Value < _blendShapes.Count)
                    {
                        targetIdx = index.Value;
                    }
                    else if (!string.IsNullOrWhiteSpace(name))
                    {
                        for (int i = 0; i < _blendShapes.Count; i++)
                        {
                            if (string.Equals(_blendShapes[i].Name, name, StringComparison.OrdinalIgnoreCase))
                            {
                                targetIdx = i;
                                break;
                            }
                        }
                    }

                    if (targetIdx < 0)
                    {
                        snapshot = _blendShapes.ToArray();
                        weights = ExtractWeightsLocked();
                        return false;
                    }

                    float sanitizedWeight = float.IsFinite(weight) ? weight : 0f;
                    _blendShapes[targetIdx] = _blendShapes[targetIdx] with { Weight = sanitizedWeight };
                    snapshot = _blendShapes.ToArray();
                    weights = ExtractWeightsLocked();
                    return true;
                }
            }

            private float[] ExtractWeightsLocked()
            {
                var arr = new float[_blendShapes.Count];
                for (int i = 0; i < _blendShapes.Count; i++)
                {
                    arr[i] = _blendShapes[i].Weight;
                }

                return arr;
            }

            public void Suspend()
            {
            }

            public void Resume()
            {
            }

            public PreviewMemorySnapshot CaptureMemorySnapshot()
            {
                lock (_lock)
                {
                    return _disposed != 0
                        ? PreviewMemorySnapshot.Zero
                        : new PreviewMemorySnapshot(0, 0, _gpuBytes, 0, 0, 0);
                }
            }

            public void Dispose()
            {
                Interlocked.Exchange(ref _disposed, 1);
            }

            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }

        public PreviewProviderDescriptor Descriptor { get; } = new(
            ProviderId: DefaultProviderId,
            DisplayName: "SkinnedMeshRenderer 3D Preview",
            Priority: 105,
            SupportedClassIds: SupportedClasses,
            PrimarySurface: PreviewSurfaceKind.Mesh3D,
            IsExternalPlugin: false,
            SupportsIncrementalUpdates: true,
            SupportsSuspension: true,
            FallbackAllowed: true);

        public PreviewCapabilityVerdict EvaluateCapability(PreviewCapabilityContext context)
        {
            ArgumentNullException.ThrowIfNull(context);
            if (!context.EnablePreview)
            {
                return PreviewCapabilityVerdict.Unsupported("Preview is disabled.");
            }

            if (context.EffectiveClassId != ClassIDType.SkinnedMeshRenderer && context.AssetObject is not SkinnedMeshRenderer)
            {
                return PreviewCapabilityVerdict.Unsupported("Asset is not a SkinnedMeshRenderer.");
            }

            return PreviewCapabilityVerdict.Supported(specificity: 25, reason: "Matched SkinnedMeshRenderer component directly.");
        }

        public ValueTask<PreviewDependencyBundle> LoadDependenciesAsync(
            PreviewPipelineContext context,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var smr = context.Request.AssetObject as SkinnedMeshRenderer ?? context.CapabilityContext.AssetObject as SkinnedMeshRenderer;
            if (smr == null)
            {
                return ValueTask.FromResult(PreviewDependencyBundle.Empty);
            }

            var deps = new List<AssetStudio.Object> { smr };
            var seen = new HashSet<AssetStudio.Object> { smr };
            var pinned = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            PreviewProviderSupport.AddSourceFileIfPresent(pinned, smr);

            Mesh? resolvedMesh = null;
            if (smr.m_Mesh != null && !smr.m_Mesh.IsNull && smr.m_Mesh.TryGet(out resolvedMesh) && resolvedMesh != null && seen.Add(resolvedMesh))
            {
                deps.Add(resolvedMesh);
                PreviewProviderSupport.AddSourceFileIfPresent(pinned, resolvedMesh);
            }

            var materials = new List<Material?>();
            if (smr.m_Materials != null)
            {
                for (int i = 0; i < smr.m_Materials.Length; i++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    Material? mat = null;
                    var matPtr = smr.m_Materials[i];
                    if (matPtr != null && !matPtr.IsNull && matPtr.TryGet(out mat) && mat != null && seen.Add(mat))
                    {
                        deps.Add(mat);
                        PreviewProviderSupport.AddSourceFileIfPresent(pinned, mat);
                    }

                    materials.Add(mat);
                }
            }

            int resolvedBoneCount = 0;
            if (smr.m_Bones != null)
            {
                for (int i = 0; i < smr.m_Bones.Length; i++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var bonePtr = smr.m_Bones[i];
                    if (bonePtr != null && !bonePtr.IsNull && bonePtr.TryGet(out var boneTr) && boneTr != null)
                    {
                        resolvedBoneCount++;
                        if (seen.Add(boneTr))
                        {
                            deps.Add(boneTr);
                            PreviewProviderSupport.AddSourceFileIfPresent(pinned, boneTr);
                        }
                    }
                }
            }

            string? rootBoneName = null;
            if (smr.m_RootBone != null && !smr.m_RootBone.IsNull && smr.m_RootBone.TryGet(out var rootTr) && rootTr != null)
            {
                if (seen.Add(rootTr))
                {
                    deps.Add(rootTr);
                    PreviewProviderSupport.AddSourceFileIfPresent(pinned, rootTr);
                }

                if (rootTr.m_GameObject != null && !rootTr.m_GameObject.IsNull && rootTr.m_GameObject.TryGet(out var rootGo) && rootGo != null)
                {
                    rootBoneName = rootGo.m_Name;
                }
                else
                {
                    rootBoneName = $"Transform (PathID {rootTr.m_PathID})";
                }
            }

            string? gameObjectName = null;
            if (smr.m_GameObject != null && !smr.m_GameObject.IsNull && smr.m_GameObject.TryGet(out var ownerGo) && ownerGo != null)
            {
                gameObjectName = ownerGo.m_Name;
                if (seen.Add(ownerGo))
                {
                    deps.Add(ownerGo);
                }
            }

            var metadata = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["Renderer"] = smr,
                ["Mesh"] = resolvedMesh,
                ["Materials"] = materials,
                ["ResolvedBoneCount"] = resolvedBoneCount,
                ["RootBoneName"] = rootBoneName,
                ["GameObjectName"] = gameObjectName
            };

            return ValueTask.FromResult(new PreviewDependencyBundle(
                dependencies: deps,
                pinnedSourceFiles: new List<string>(pinned),
                metadata: metadata));
        }

        public ValueTask<PreviewDecodedPayload> DecodeAsync(
            PreviewPipelineContext context,
            PreviewDependencyBundle dependencies,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var smr = dependencies.Metadata.TryGetValue("Renderer", out var rawSmr) ? rawSmr as SkinnedMeshRenderer : null;
            var mesh = dependencies.Metadata.TryGetValue("Mesh", out var rawMesh) ? rawMesh as Mesh : null;

            string? warning = null;
            bool meshWasAlreadyProcessed = mesh?.IsDataProcessed ?? false;
            if (mesh != null)
            {
                try
                {
                    mesh.EnsureProcessed();
                }
                catch (Exception ex)
                {
                    warning = $"SkinnedMesh processing failed: {ex.Message}";
                }
            }
            else
            {
                warning = "SkinnedMeshRenderer.m_Mesh could not be resolved; displaying component metadata.";
            }

            var blendShapes = BuildBlendShapeInfos(smr, mesh);
            var metadata = new Dictionary<string, object?>(dependencies.Metadata, StringComparer.Ordinal)
            {
                ["BlendShapes"] = blendShapes,
                ["Warning"] = warning,
                ["MeshWasAlreadyProcessed"] = meshWasAlreadyProcessed
            };

            long vertexBytes = (mesh?.m_Vertices?.LongLength ?? 0L) * sizeof(float);
            return ValueTask.FromResult(new PreviewDecodedPayload(
                providerId: DefaultProviderId,
                data: mesh,
                formatName: "SkinnedMesh",
                sourceKind: mesh?.m_Vertices is { Length: > 0 } ? "skinned-mesh-3d" : "skinned-mesh-metadata",
                estimatedMemory: new PreviewMemorySnapshot(0, 0, vertexBytes, 0, 0, 0),
                metadata: metadata,
                ownsData: false));
        }

        public ValueTask<PreviewPreparedData> PrepareDataAsync(
            PreviewPipelineContext context,
            PreviewDecodedPayload decoded,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var smr = decoded.Metadata.TryGetValue("Renderer", out var rawSmr) ? rawSmr as SkinnedMeshRenderer : null;
            var mesh = decoded.Metadata.TryGetValue("Mesh", out var rawMesh) ? rawMesh as Mesh : null;
            var materials = decoded.Metadata.TryGetValue("Materials", out var rawMats) && rawMats is IReadOnlyList<Material?> mats
                ? mats
                : Array.Empty<Material?>();
            var blendShapes = decoded.Metadata.TryGetValue("BlendShapes", out var rawBs) && rawBs is IReadOnlyList<SkinnedMeshBlendShapeInfo> bs
                ? bs
                : Array.Empty<SkinnedMeshBlendShapeInfo>();
            int resolvedBoneCount = decoded.Metadata.TryGetValue("ResolvedBoneCount", out var rawRb) && rawRb is int rb ? rb : 0;
            var rootBoneName = decoded.Metadata.TryGetValue("RootBoneName", out var rawRoot) ? rawRoot as string : null;
            var goName = decoded.Metadata.TryGetValue("GameObjectName", out var rawGo) ? rawGo as string : null;
            var warning = decoded.Metadata.TryGetValue("Warning", out var rawWarn) ? rawWarn as string : null;

            string displayName = !string.IsNullOrWhiteSpace(goName)
                ? goName
                : (!string.IsNullOrWhiteSpace(mesh?.m_Name) ? mesh.m_Name : PreviewProviderSupport.ResolveDisplayName(context));

            var initialWeights = new float[blendShapes.Count];
            for (int i = 0; i < blendShapes.Count; i++)
            {
                initialWeights[i] = blendShapes[i].Weight;
            }

            int boneCount = smr?.m_Bones?.Length ?? 0;
            int bindPoseCount = mesh?.m_BindPose?.Length ?? 0;
            int vertexCount = (mesh?.m_Vertices?.Length ?? 0) / 3;
            int subMeshCount = mesh?.m_SubMeshes?.Length ?? 0;

            bool meshWasAlreadyProcessed = decoded.Metadata.TryGetValue("MeshWasAlreadyProcessed", out var rawProcessed)
                && rawProcessed is bool wasProcessedFlag
                && wasProcessedFlag;
            Scene3DPreviewSnapshot? snapshot = null;
            long gpuBytes = 0;
            if (mesh != null && mesh.m_Vertices is { Length: > 0 })
            {
                try
                {
                    var subMeshSurfaces = BuildSubMeshSurfaces(mesh, materials);
                    var part = new UnifiedMeshPartInput
                    {
                        Mesh = mesh,
                        WorldMatrix = NumericsMatrix4x4.Identity,
                        Name = displayName,
                        SourceFileName = smr?.assetsFile?.fileName ?? mesh.assetsFile?.fileName ?? string.Empty,
                        GameObjectPathId = smr?.m_GameObject?.m_PathID ?? 0L,
                        SubMeshSurfaces = subMeshSurfaces,
                        InitialBlendShapeWeights = initialWeights
                    };

                    snapshot = UnifiedSingleAssetSceneBuilder.BuildMeshOrGroupSnapshot(new[] { part }, displayName);
                    for (int i = 0; i < snapshot.UniqueMeshes.Count; i++)
                    {
                        var geom = snapshot.UniqueMeshes[i].PreparedGeometry;
                        if (geom != null)
                        {
                            gpuBytes += (long)geom.InterleavedPosNormUv.Length * sizeof(float) + (long)geom.Indices.Length * sizeof(int);
                        }
                    }
                }
                finally
                {
                    if (!meshWasAlreadyProcessed && mesh.CanReleaseProcessedData)
                    {
                        mesh.ReleaseProcessedData();
                    }
                }
            }
            else if (string.IsNullOrWhiteSpace(warning))
            {
                warning = "Resolved Mesh has no vertex data; displaying SkinnedMeshRenderer metadata.";
            }

            var summary = BuildMetadataSummary(
                displayName,
                mesh,
                materials,
                boneCount,
                resolvedBoneCount,
                bindPoseCount,
                rootBoneName,
                vertexCount,
                subMeshCount,
                blendShapes,
                warning);

            var payload = new SkinnedMeshPreviewPayload
            {
                Renderer = smr,
                Mesh = mesh,
                Snapshot = snapshot,
                Materials = materials,
                BlendShapes = blendShapes,
                InitialBlendShapeWeights = initialWeights,
                BoneCount = boneCount,
                ResolvedBoneCount = resolvedBoneCount,
                BindPoseCount = bindPoseCount,
                RootBoneName = rootBoneName,
                VertexCount = vertexCount,
                SubMeshCount = subMeshCount,
                HasRenderableMesh = snapshot != null && snapshot.Items.Count > 0,
                MetadataSummary = summary
            };

            var diagnostics = new List<PreviewDiagnostic>();
            if (!string.IsNullOrWhiteSpace(warning))
            {
                diagnostics.Add(new PreviewDiagnostic(
                    Code: "SKINNED_MESH_UNAVAILABLE",
                    Severity: PreviewDiagnosticSeverity.Warning,
                    Stage: "PreparingData",
                    ProviderId: DefaultProviderId,
                    Message: warning));
            }

            return ValueTask.FromResult(new PreviewPreparedData(
                providerId: DefaultProviderId,
                surfaceKind: PreviewSurfaceKind.Mesh3D,
                data: payload,
                sourceKind: payload.HasRenderableMesh ? "skinned-mesh-3d" : "skinned-mesh-metadata",
                estimatedMemory: new PreviewMemorySnapshot(summary.Length * 2L, 0, gpuBytes, 0, 0, 0),
                diagnostics: diagnostics,
                ownsData: true));
        }

        public PreviewPresentationModel BuildPresentationModel(
            PreviewPipelineContext context,
            PreviewPreparedData prepared)
        {
            var payload = prepared.Data as SkinnedMeshPreviewPayload ?? new SkinnedMeshPreviewPayload();
            int activeBlendShapes = CountActiveBlendShapes(payload.BlendShapes);
            string title = !string.IsNullOrWhiteSpace(payload.Snapshot?.SceneTitle)
                ? payload.Snapshot.SceneTitle
                : PreviewProviderSupport.ResolveDisplayName(context, payload.Mesh);

            var badges = new List<string>
            {
                "SkinnedMesh",
                $"{payload.BoneCount} bones",
                $"{payload.BlendShapes.Count} blendshapes"
            };
            if (activeBlendShapes > 0)
            {
                badges.Add($"{activeBlendShapes} active");
            }

            string subtitle = $"{payload.VertexCount:N0} verts • {payload.BoneCount} bones • {activeBlendShapes}/{payload.BlendShapes.Count} active blendshapes";

            return new PreviewPresentationModel
            {
                SurfaceKind = PreviewSurfaceKind.Mesh3D,
                ProviderId = DefaultProviderId,
                Title = title,
                Subtitle = subtitle,
                MetadataSummary = payload.MetadataSummary,
                TextContent = payload.HasRenderableMesh ? null : payload.MetadataSummary,
                SourceKind = prepared.SourceKind,
                Badges = badges,
                Diagnostics = prepared.Diagnostics,
                EstimatedMemory = prepared.EstimatedMemory,
                Payload = payload,
                OwnsPayload = false,
                Properties = new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["HasRenderableMesh"] = payload.HasRenderableMesh,
                    ["Mesh"] = payload.Mesh,
                    ["Snapshot"] = payload.Snapshot,
                    ["BoneCount"] = payload.BoneCount,
                    ["ResolvedBoneCount"] = payload.ResolvedBoneCount,
                    ["BindPoseCount"] = payload.BindPoseCount,
                    ["RootBoneName"] = payload.RootBoneName,
                    ["BlendShapeCount"] = payload.BlendShapes.Count,
                    ["ActiveBlendShapeCount"] = activeBlendShapes,
                    ["BlendShapes"] = payload.BlendShapes,
                    ["InitialBlendShapeWeights"] = payload.InitialBlendShapeWeights,
                    ["MaterialCount"] = payload.Materials.Count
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
            var payload = presentation.Payload as SkinnedMeshPreviewPayload ?? new SkinnedMeshPreviewPayload();
            return new ActiveSkinnedMeshHandle(payload, presentation.EstimatedMemory.GpuBufferBytes, surfaceHost);
        }

        public Task RunIncrementalUpdatesAsync(
            PreviewPipelineContext context,
            IPreviewActiveHandle activeHandle,
            CancellationToken cancellationToken) =>
            Task.CompletedTask;

        public async ValueTask<bool> TryApplyInteractiveUpdateAsync(
            PreviewPipelineContext context,
            IPreviewActiveHandle activeHandle,
            PreviewInteractiveUpdate update,
            CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(update);
            if (activeHandle is not ActiveSkinnedMeshHandle handle
                || !string.Equals(update.Kind, PreviewInteractiveUpdate.BlendShapeWeight, StringComparison.OrdinalIgnoreCase)
                || update.Parameters == null)
            {
                return false;
            }

            int? index = PreviewProviderSupport.TryReadIntParameter(update.Parameters, out var parsedIdx, "Index", "BlendShapeIndex")
                ? parsedIdx
                : null;
            string? name = update.Parameters.TryGetValue("Name", out var rawName) ? rawName as string : null;
            if (!update.Parameters.TryGetValue("Weight", out var rawWeight) || rawWeight == null)
            {
                return false;
            }

            float weight = rawWeight switch
            {
                float f => f,
                double d => (float)d,
                int iv => iv,
                _ => float.NaN
            };
            if (!float.IsFinite(weight))
            {
                return false;
            }

            if (!handle.TryUpdateBlendShape(index, name, weight, out var updatedShapes, out var updatedWeights))
            {
                return false;
            }

            cancellationToken.ThrowIfCancellationRequested();
            int activeCount = CountActiveBlendShapes(updatedShapes);
            var title = PreviewProviderSupport.ResolveDisplayName(context, handle.Mesh);
            var summary = BuildMetadataSummary(
                title,
                handle.Mesh,
                handle.Materials,
                handle.BoneCount,
                handle.ResolvedBoneCount,
                handle.BindPoseCount,
                handle.RootBoneName,
                handle.VertexCount,
                handle.SubMeshCount,
                updatedShapes,
                warning: null);

            Scene3DPreviewSnapshot? rebuiltSnapshot = null;
            if (handle.Mesh != null)
            {
                bool wasProcessed = handle.Mesh.IsDataProcessed;
                try
                {
                    handle.Mesh.EnsureProcessed();
                    if (handle.Mesh.m_Vertices is { Length: > 0 })
                    {
                        var part = new UnifiedMeshPartInput
                        {
                            Mesh = handle.Mesh,
                            WorldMatrix = NumericsMatrix4x4.Identity,
                            Name = title,
                            SourceFileName = handle.Renderer?.assetsFile?.fileName ?? string.Empty,
                            GameObjectPathId = handle.Renderer?.m_GameObject?.m_PathID ?? 0L,
                            SubMeshSurfaces = BuildSubMeshSurfaces(handle.Mesh, handle.Materials),
                            InitialBlendShapeWeights = updatedWeights
                        };
                        rebuiltSnapshot = UnifiedSingleAssetSceneBuilder.BuildMeshOrGroupSnapshot(new[] { part }, title);
                    }
                }
                finally
                {
                    if (!wasProcessed && handle.Mesh.CanReleaseProcessedData)
                    {
                        handle.Mesh.ReleaseProcessedData();
                    }
                }
            }

            var updatedPayload = new SkinnedMeshPreviewPayload
            {
                Renderer = handle.Renderer,
                Mesh = handle.Mesh,
                Snapshot = rebuiltSnapshot,
                Materials = handle.Materials,
                BlendShapes = updatedShapes,
                InitialBlendShapeWeights = updatedWeights,
                BoneCount = handle.BoneCount,
                ResolvedBoneCount = handle.ResolvedBoneCount,
                BindPoseCount = handle.BindPoseCount,
                RootBoneName = handle.RootBoneName,
                VertexCount = handle.VertexCount,
                SubMeshCount = handle.SubMeshCount,
                HasRenderableMesh = rebuiltSnapshot != null && rebuiltSnapshot.Items.Count > 0,
                MetadataSummary = summary
            };

            var presentation = new PreviewPresentationModel
            {
                SurfaceKind = PreviewSurfaceKind.Mesh3D,
                ProviderId = DefaultProviderId,
                Title = title,
                Subtitle = $"{handle.VertexCount:N0} verts • {handle.BoneCount} bones • {activeCount}/{updatedShapes.Count} active blendshapes",
                MetadataSummary = summary,
                EstimatedMemory = handle.CaptureMemorySnapshot(),
                Payload = updatedPayload,
                OwnsPayload = true,
                Properties = new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["HasRenderableMesh"] = updatedPayload.HasRenderableMesh,
                    ["Snapshot"] = rebuiltSnapshot,
                    ["BoneCount"] = handle.BoneCount,
                    ["BlendShapeCount"] = updatedShapes.Count,
                    ["ActiveBlendShapeCount"] = activeCount,
                    ["BlendShapes"] = updatedShapes,
                    ["InitialBlendShapeWeights"] = updatedWeights
                }
            };

            if (!context.Session.TryAcquireResource(presentation))
            {
                return false;
            }

            return await handle.SurfaceHost.PresentAsync(context.Session, presentation, cancellationToken).ConfigureAwait(false);
        }

        private static List<SkinnedMeshBlendShapeInfo> BuildBlendShapeInfos(SkinnedMeshRenderer? smr, Mesh? mesh)
        {
            var channels = mesh?.m_Shapes?.channels;
            var weights = smr?.m_BlendShapeWeights ?? Array.Empty<float>();
            int count = Math.Max(channels?.Length ?? 0, weights.Length);
            var list = new List<SkinnedMeshBlendShapeInfo>(count);

            for (int i = 0; i < count; i++)
            {
                string name = channels != null && i < channels.Length && !string.IsNullOrWhiteSpace(channels[i].name)
                    ? channels[i].name
                    : $"BlendShape_{i}";
                int frameCount = channels != null && i < channels.Length ? channels[i].frameCount : 0;
                float weight = i < weights.Length && float.IsFinite(weights[i]) ? weights[i] : 0f;
                list.Add(new SkinnedMeshBlendShapeInfo(i, name, weight, frameCount));
            }

            return list;
        }

        private static List<Scene3DResolvedSurface> BuildSubMeshSurfaces(Mesh mesh, IReadOnlyList<Material?> materials)
        {
            int subCount = Math.Max(1, mesh.m_SubMeshes?.Length ?? 0);
            var surfaces = new List<Scene3DResolvedSurface>(subCount);
            for (int s = 0; s < subCount; s++)
            {
                Material? mat = materials.Count > 0 ? materials[Math.Clamp(s, 0, materials.Count - 1)] : null;
                var baseColor = new NumericsVector4(0.82f, 0.84f, 0.88f, 1f);
                if (mat?.m_SavedProperties?.m_Colors != null)
                {
                    for (int c = 0; c < mat.m_SavedProperties.m_Colors.Length; c++)
                    {
                        var kvp = mat.m_SavedProperties.m_Colors[c];
                        if (string.Equals(kvp.Key, "_Color", StringComparison.OrdinalIgnoreCase)
                            || string.Equals(kvp.Key, "_BaseColor", StringComparison.OrdinalIgnoreCase))
                        {
                            baseColor = new NumericsVector4(kvp.Value.R, kvp.Value.G, kvp.Value.B, kvp.Value.A);
                            break;
                        }
                    }
                }

                surfaces.Add(new Scene3DResolvedSurface(
                    BaseColor: baseColor,
                    TextureAssetId: string.Empty,
                    UvScaleOffset: new NumericsVector4(1f, 1f, 0f, 0f),
                    PreserveAlpha: false,
                    MaterialName: mat?.m_Name ?? string.Empty,
                    ShadingMode: Scene3DShadingMode.BasicFallback));
            }

            return surfaces;
        }

        private static int CountActiveBlendShapes(IReadOnlyList<SkinnedMeshBlendShapeInfo> shapes)
        {
            int count = 0;
            for (int i = 0; i < shapes.Count; i++)
            {
                if (shapes[i].IsActive)
                {
                    count++;
                }
            }

            return count;
        }

        private static string BuildMetadataSummary(
            string displayName,
            Mesh? mesh,
            IReadOnlyList<Material?> materials,
            int boneCount,
            int resolvedBoneCount,
            int bindPoseCount,
            string? rootBoneName,
            int vertexCount,
            int subMeshCount,
            IReadOnlyList<SkinnedMeshBlendShapeInfo> blendShapes,
            string? warning)
        {
            var sb = new StringBuilder();
            sb.AppendLine($"SkinnedMeshRenderer: {displayName}");
            if (mesh != null)
            {
                sb.AppendLine($"Mesh: {mesh.m_Name} (Vertices: {vertexCount:N0}, SubMeshes: {subMeshCount})");
            }
            else
            {
                sb.AppendLine("Mesh: (Unresolved)");
            }

            sb.AppendLine($"Bones: {boneCount} (Resolved: {resolvedBoneCount}, BindPoses: {bindPoseCount})");
            if (!string.IsNullOrWhiteSpace(rootBoneName))
            {
                sb.AppendLine($"Root Bone: {rootBoneName}");
            }

            int resolvedMatCount = 0;
            for (int i = 0; i < materials.Count; i++)
            {
                if (materials[i] != null)
                {
                    resolvedMatCount++;
                }
            }

            sb.AppendLine($"Materials: {materials.Count} (Resolved: {resolvedMatCount})");
            int activeBlendShapes = CountActiveBlendShapes(blendShapes);
            sb.AppendLine($"BlendShapes: {blendShapes.Count} ({activeBlendShapes} active)");

            for (int i = 0; i < blendShapes.Count; i++)
            {
                var bs = blendShapes[i];
                sb.AppendLine(string.Create(CultureInfo.InvariantCulture, $"  [{bs.Index}] {bs.Name}: {bs.Weight:0.##}"));
            }

            if (!string.IsNullOrWhiteSpace(warning))
            {
                sb.AppendLine($"Note: {warning}");
            }

            return sb.ToString().TrimEnd();
        }
    }
}

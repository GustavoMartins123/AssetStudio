#nullable enable
using System;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using AssetStudio.Avalonia.Services.Pipelines;
using Mat4 = System.Numerics.Matrix4x4;
using NQuaternion = System.Numerics.Quaternion;
using Vec2 = System.Numerics.Vector2;
using Vec3 = System.Numerics.Vector3;
using Vec4 = System.Numerics.Vector4;

namespace AssetStudio.Avalonia.Services;

internal sealed record Scene3DHdrpWaterSurfaceParams(
    int SurfaceIndex = 0,
    float WaterLevelY = 0f,
    float WaveAmplitude = 0.35f,
    float WaveFrequency = 1.25f,
    float WaveSpeed = 1.0f,
    float WindSpeed = 8.0f,
    float FoamIntensity = 0.45f,
    float FoamSmoothness = 0.3f,
    float FoamScale = 1.0f,
    float CausticsIntensity = 0.65f,
    float CausticsTilingFactor = 1.5f,
    float CausticsRegionSize = 16f,
    float CausticsPlaneBlendDistance = 4f,
    float CausticsMaxLod = 3f,
    float CausticsShadowIntensity = 0.5f,
    float AbsorptionDistance = 6.0f,
    Vec3 ScatteringColorLinear = default,
    float RefractionIndex = 1.333f,
    float MaxRefractionDistance = 4.0f,
    float DepthFadeDistance = 2.5f,
    float AmbientProbeIntensity = 1.0f,
    Mat4? SurfaceTransformInverse = null)
{
    public Scene3DHdrpWaterCameraState EvaluateCameraState(Vec3 cameraEyeUnity)
    {
        float absorption = MathF.Max(0.05f, float.IsFinite(AbsorptionDistance) ? AbsorptionDistance : 6f);
        var tint = ScatteringColorLinear.LengthSquared() > 1e-6f
            ? Vec3.Clamp(ScatteringColorLinear, new Vec3(0.01f), new Vec3(4f))
            : new Vec3(0.06f, 0.28f, 0.36f);
        // Physically derived spectral extinction: red absorbs fastest, blue penetrates deepest.
        var extinction = new Vec3(
            1f / (absorption * MathF.Max(0.15f, tint.X)),
            1f / (absorption * MathF.Max(0.25f, tint.Y)),
            1f / (absorption * MathF.Max(0.35f, tint.Z)));
        bool isUnderwater = cameraEyeUnity.Y < WaterLevelY;
        float submergeDepth = isUnderwater ? (WaterLevelY - cameraEyeUnity.Y) : 0f;

        return new Scene3DHdrpWaterCameraState(
            IsEnabled: true,
            IsUnderwater: isUnderwater,
            UnderwaterSurfaceIndex: isUnderwater ? SurfaceIndex : -1,
            SubmergeDepth: submergeDepth,
            WaterLevelY: WaterLevelY,
            SurfaceTransformInverse: SurfaceTransformInverse ?? Mat4.CreateTranslation(0f, -WaterLevelY, 0f),
            WaveParams: new Vec4(WaveAmplitude, WaveFrequency, WaveSpeed, WindSpeed),
            FoamParams: new Vec4(FoamIntensity, FoamSmoothness, FoamScale, 0f),
            RefractionParams: new Vec4(RefractionIndex, MaxRefractionDistance, DepthFadeDistance, isUnderwater ? 1f : 0f),
            ScatteringExtinction: new Vec4(extinction, absorption),
            CausticsIntensity: MathF.Max(0f, CausticsIntensity),
            CausticsTilingFactor: MathF.Max(0.01f, CausticsTilingFactor),
            CausticsRegionSize: MathF.Max(0.1f, CausticsRegionSize),
            CausticsPlaneBlendDistance: MathF.Max(0.01f, CausticsPlaneBlendDistance),
            CausticsMaxLod: MathF.Max(0f, CausticsMaxLod),
            CausticsShadowIntensity: Math.Clamp(CausticsShadowIntensity, 0f, 1f),
            AmbientProbeIntensity: MathF.Max(0f, AmbientProbeIntensity));
    }
}

internal readonly record struct Scene3DHdrpWaterCameraState(
    bool IsEnabled,
    bool IsUnderwater,
    int UnderwaterSurfaceIndex,
    float SubmergeDepth,
    float WaterLevelY,
    Mat4 SurfaceTransformInverse,
    Vec4 WaveParams,
    Vec4 FoamParams,
    Vec4 RefractionParams,
    Vec4 ScatteringExtinction,
    float CausticsIntensity,
    float CausticsTilingFactor,
    float CausticsRegionSize,
    float CausticsPlaneBlendDistance,
    float CausticsMaxLod,
    float CausticsShadowIntensity,
    float AmbientProbeIntensity)
{
    public static Scene3DHdrpWaterCameraState Disabled => new(
        IsEnabled: false,
        IsUnderwater: false,
        UnderwaterSurfaceIndex: -1,
        SubmergeDepth: 0f,
        WaterLevelY: 0f,
        SurfaceTransformInverse: Mat4.Identity,
        WaveParams: Vec4.Zero,
        FoamParams: Vec4.Zero,
        RefractionParams: Vec4.Zero,
        ScatteringExtinction: Vec4.Zero,
        CausticsIntensity: 0f,
        CausticsTilingFactor: 1f,
        CausticsRegionSize: 1f,
        CausticsPlaneBlendDistance: 0f,
        CausticsMaxLod: 0f,
        CausticsShadowIntensity: 0f,
        AmbientProbeIntensity: 0f);
}

internal enum Scene3DVegetationKind : byte
{
    Tree = 0,
    Grass = 1,
    DetailMesh = 2
}

internal readonly record struct Scene3DVegetationPrototype(
    int PrototypeId,
    Scene3DVegetationKind Kind,
    float BoundingRadius,
    float Lod0MaxDistance,
    float Lod1MaxDistance,
    float CullDistance,
    float WindBendFactor = 0.2f);

[StructLayout(LayoutKind.Sequential)]
internal struct Scene3DVegetationInstanceGpu
{
    public Mat4 WorldMatrix;
    public Vec4 ColorAndScale;
    public Vec4 LodFadeAndWind;
}

internal readonly record struct Scene3DVegetationSourceInstance(
    int PrototypeIndex,
    Vec3 NormalizedTerrainPos,
    Vec3 WorldPosition,
    float RotationY,
    float WidthScale,
    float HeightScale,
    Vec4 ColorTint,
    float WindPhase = 0f);

internal sealed class Scene3DTerrainVegetationBatch
{
    public int PrototypeId { get; internal set; }
    public Scene3DVegetationKind Kind { get; internal set; }
    public int LodLevel { get; internal set; }
    public List<Scene3DVegetationInstanceGpu> Instances { get; } = new(64);
}

internal sealed class Scene3DTerrainVegetationBatcher
{
    private readonly List<Scene3DTerrainVegetationBatch> _batchPool = new(16);
    private readonly Dictionary<(int PrototypeId, int LodLevel), Scene3DTerrainVegetationBatch> _activeBatchMap = new();
    private readonly List<Scene3DTerrainVegetationBatch> _activeBatches = new(16);

    public IReadOnlyList<Scene3DTerrainVegetationBatch> ActiveBatches => _activeBatches;
    public int VisibleInstanceCount { get; private set; }
    public int CulledByHoleMaskCount { get; private set; }
    public int CulledByFrustumCount { get; private set; }
    public int CulledByDistanceCount { get; private set; }

    public static bool IsTerrainHole(ReadOnlySpan<byte> holeMask, int cellsX, int cellsZ, float normX, float normZ)
    {
        if (holeMask.IsEmpty || cellsX <= 0 || cellsZ <= 0)
        {
            return false;
        }

        int cx = Math.Clamp((int)MathF.Floor(normX * cellsX), 0, cellsX - 1);
        int cz = Math.Clamp((int)MathF.Floor(normZ * cellsZ), 0, cellsZ - 1);
        int idx = cz * cellsX + cx;
        return (uint)idx < (uint)holeMask.Length && holeMask[idx] == 0;
    }

    public static bool IsSphereInFrustum(ReadOnlySpan<Vec4> planes, Vec3 center, float radius)
    {
        for (int i = 0; i < planes.Length; i++)
        {
            var p = planes[i];
            float d = p.X * center.X + p.Y * center.Y + p.Z * center.Z + p.W;
            if (d < -radius)
            {
                return false;
            }
        }
        return true;
    }

    public void BuildVisibleBatches(
        IReadOnlyList<Scene3DVegetationPrototype> prototypes,
        IReadOnlyList<Scene3DVegetationSourceInstance> instances,
        ReadOnlySpan<Vec4> frustumPlanes,
        Vec3 cameraEye,
        ReadOnlySpan<byte> holeMask = default,
        int holeCellsX = 0,
        int holeCellsZ = 0,
        float lodBias = 1f,
        bool enableLodGroups = true)
    {
        for (int i = 0; i < _activeBatches.Count; i++)
        {
            _activeBatches[i].Instances.Clear();
        }
        _activeBatches.Clear();
        _activeBatchMap.Clear();
        VisibleInstanceCount = 0;
        CulledByHoleMaskCount = 0;
        CulledByFrustumCount = 0;
        CulledByDistanceCount = 0;

        if (prototypes.Count == 0 || instances.Count == 0)
        {
            return;
        }

        float safeLodBias = MathF.Max(0.05f, float.IsFinite(lodBias) ? lodBias : 1f);
        int poolCursor = 0;

        for (int i = 0; i < instances.Count; i++)
        {
            var inst = instances[i];
            if ((uint)inst.PrototypeIndex >= (uint)prototypes.Count)
            {
                continue;
            }

            if (!holeMask.IsEmpty && IsTerrainHole(holeMask, holeCellsX, holeCellsZ, inst.NormalizedTerrainPos.X, inst.NormalizedTerrainPos.Z))
            {
                CulledByHoleMaskCount++;
                continue;
            }

            var proto = prototypes[inst.PrototypeIndex];
            float maxScale = MathF.Max(MathF.Abs(inst.WidthScale), MathF.Abs(inst.HeightScale));
            float radius = MathF.Max(0.1f, proto.BoundingRadius * MathF.Max(0.1f, maxScale));

            float dist = Vec3.Distance(cameraEye, inst.WorldPosition);
            float effectiveCull = enableLodGroups && proto.CullDistance > 0f
                ? proto.CullDistance * safeLodBias
                : float.PositiveInfinity;
            if (dist > effectiveCull)
            {
                CulledByDistanceCount++;
                continue;
            }

            if (frustumPlanes.Length >= 6 && !IsSphereInFrustum(frustumPlanes, inst.WorldPosition, radius))
            {
                CulledByFrustumCount++;
                continue;
            }

            int lod = enableLodGroups
                ? ResolveLodLevel(dist, proto.Lod0MaxDistance * safeLodBias, proto.Lod1MaxDistance * safeLodBias)
                : 0;
            var key = (proto.PrototypeId, lod);
            if (!_activeBatchMap.TryGetValue(key, out var batch))
            {
                if (poolCursor < _batchPool.Count)
                {
                    batch = _batchPool[poolCursor++];
                }
                else
                {
                    batch = new Scene3DTerrainVegetationBatch();
                    _batchPool.Add(batch);
                    poolCursor++;
                }

                batch.PrototypeId = proto.PrototypeId;
                batch.Kind = proto.Kind;
                batch.LodLevel = lod;
                batch.Instances.Clear();
                _activeBatchMap.Add(key, batch);
                _activeBatches.Add(batch);
            }

            float lodFade = float.IsFinite(effectiveCull) && effectiveCull > 1e-3f
                ? Math.Clamp(1f - MathF.Max(0f, dist - effectiveCull * 0.85f) / MathF.Max(effectiveCull * 0.15f, 1e-3f), 0f, 1f)
                : 1f;

            var world = Mat4.CreateScale(inst.WidthScale, inst.HeightScale, inst.WidthScale)
                * Mat4.CreateRotationY(inst.RotationY)
                * Mat4.CreateTranslation(inst.WorldPosition);

            batch.Instances.Add(new Scene3DVegetationInstanceGpu
            {
                WorldMatrix = world,
                ColorAndScale = inst.ColorTint,
                LodFadeAndWind = new Vec4(lodFade, proto.WindBendFactor, inst.WindPhase, lod)
            });
            VisibleInstanceCount++;
        }
    }

    public static void CollectTerrainDataVegetation(
        TerrainData terrainData,
        in Mat4 terrainWorld,
        List<Scene3DVegetationPrototype> outPrototypes,
        List<Scene3DVegetationSourceInstance> outInstances)
    {
        ArgumentNullException.ThrowIfNull(terrainData);
        var map = terrainData.m_Heightmap;
        var details = terrainData.m_DetailDatabase;
        var terrainSize = map.TerrainSize;

        int treeProtoBase = outPrototypes.Count;
        for (int i = 0; i < details.m_TreePrototypes.Count; i++)
        {
            var tp = details.m_TreePrototypes[i];
            outPrototypes.Add(new Scene3DVegetationPrototype(
                PrototypeId: treeProtoBase + i,
                Kind: Scene3DVegetationKind.Tree,
                BoundingRadius: 4f,
                Lod0MaxDistance: 45f,
                Lod1MaxDistance: 120f,
                CullDistance: 500f,
                WindBendFactor: tp.bendFactor));
        }

        for (int i = 0; i < details.m_TreeInstances.Count; i++)
        {
            var t = details.m_TreeInstances[i];
            if ((uint)t.index >= (uint)details.m_TreePrototypes.Count)
            {
                continue;
            }

            var localPos = new Vec3(
                t.position.X * terrainSize.X,
                t.position.Y * terrainSize.Y,
                t.position.Z * terrainSize.Z);
            var worldPos = Vec3.Transform(localPos, terrainWorld);
            float r = (t.color & 0xFFu) / 255f;
            float g = ((t.color >> 8) & 0xFFu) / 255f;
            float b = ((t.color >> 16) & 0xFFu) / 255f;
            float a = ((t.color >> 24) & 0xFFu) / 255f;
            if (t.color == 0)
            {
                r = g = b = a = 1f;
            }

            outInstances.Add(new Scene3DVegetationSourceInstance(
                PrototypeIndex: treeProtoBase + t.index,
                NormalizedTerrainPos: new Vec3(t.position.X, t.position.Y, t.position.Z),
                WorldPosition: worldPos,
                RotationY: t.rotation,
                WidthScale: t.widthScale > 0f ? t.widthScale : 1f,
                HeightScale: t.heightScale > 0f ? t.heightScale : 1f,
                ColorTint: new Vec4(r, g, b, a),
                WindPhase: (i * 0.6180339f) % 1f));
        }

        int detailProtoBase = outPrototypes.Count;
        for (int i = 0; i < details.m_DetailPrototypes.Count; i++)
        {
            var dp = details.m_DetailPrototypes[i];
            outPrototypes.Add(new Scene3DVegetationPrototype(
                PrototypeId: detailProtoBase + i,
                Kind: dp.usePrototypeMesh != 0 ? Scene3DVegetationKind.DetailMesh : Scene3DVegetationKind.Grass,
                BoundingRadius: MathF.Max(0.5f, MathF.Max(dp.maxWidth, dp.maxHeight) * 0.5f),
                Lod0MaxDistance: 25f,
                Lod1MaxDistance: 60f,
                CullDistance: 120f,
                WindBendFactor: dp.bendFactor));
        }

        int patchCount = Math.Max(1, details.m_PatchCount);
        int patchSamples = Math.Max(1, details.m_PatchSamples);
        int totalCells = patchCount * patchSamples;
        if (details.m_Patches.Count > 0 && details.m_DetailPrototypes.Count > 0 && totalCells > 0)
        {
            for (int p = 0; p < details.m_Patches.Count; p++)
            {
                var patch = details.m_Patches[p];
                if (patch.layerIndices.Length == 0 || patch.numberOfObjects.Length == 0)
                {
                    continue;
                }

                int px = p % patchCount;
                int pz = p / patchCount;
                int samplesPerLayer = patchSamples * patchSamples;
                for (int l = 0; l < patch.layerIndices.Length; l++)
                {
                    int protoIdx = patch.layerIndices[l];
                    if ((uint)protoIdx >= (uint)details.m_DetailPrototypes.Count)
                    {
                        continue;
                    }

                    var dp = details.m_DetailPrototypes[protoIdx];
                    int layerOffset = l * samplesPerLayer;
                    for (int s = 0; s < samplesPerLayer && layerOffset + s < patch.numberOfObjects.Length; s++)
                    {
                        byte densityCount = patch.numberOfObjects[layerOffset + s];
                        if (densityCount == 0)
                        {
                            continue;
                        }

                        int sx = s % patchSamples;
                        int sz = s / patchSamples;
                        float normX = (px * patchSamples + sx + 0.5f) / totalCells;
                        float normZ = (pz * patchSamples + sz + 0.5f) / totalCells;
                        var localPos = new Vec3(normX * terrainSize.X, 0f, normZ * terrainSize.Z);
                        var worldPos = Vec3.Transform(localPos, terrainWorld);
                        outInstances.Add(new Scene3DVegetationSourceInstance(
                            PrototypeIndex: detailProtoBase + protoIdx,
                            NormalizedTerrainPos: new Vec3(normX, 0f, normZ),
                            WorldPosition: worldPos,
                            RotationY: ((p * 31 + s * 17) % 360) * (MathF.PI / 180f),
                            WidthScale: 0.5f * (dp.minWidth + dp.maxWidth),
                            HeightScale: 0.5f * (dp.minHeight + dp.maxHeight),
                            ColorTint: new Vec4(dp.healthyColor.R, dp.healthyColor.G, dp.healthyColor.B, dp.healthyColor.A),
                            WindPhase: ((p + s) * 0.37f) % 1f));
                    }
                }
            }
        }
    }

    private static int ResolveLodLevel(float distance, float lod0Max, float lod1Max)
    {
        if (distance <= lod0Max) return 0;
        if (distance <= lod1Max) return 1;
        return 2;
    }
}

internal enum Scene3DVfxElementKind : byte
{
    BillboardParticle = 0,
    StretchedParticle = 1,
    MeshParticle = 2,
    TrailRibbon = 3,
    VfxGraphOutput = 4
}

internal readonly record struct Scene3DVfxDrawElement(
    int SourceId,
    Scene3DVfxElementKind Kind,
    Vec3 WorldPosition,
    Vec3 Velocity,
    Vec3 Scale,
    NQuaternion Rotation,
    Vec4 ColorLinear,
    ParticleBlendMode BlendMode,
    int MeshIndex = -1,
    int SortingOrder = 0,
    bool ReceiveSceneLighting = true,
    bool DepthTestEnabled = true,
    bool SoftParticleFade = true,
    float SoftParticleFadeDistance = 0.5f);

internal readonly record struct Scene3DTrailRibbonNode(
    Vec3 WorldPosition,
    float Width,
    Vec4 ColorLinear,
    float AgeNormalized);

internal readonly record struct Scene3DVfxGraphProgramDescriptor(
    string AssetName,
    string SystemName,
    IReadOnlyList<string> EventNames,
    IReadOnlyList<string> KernelNames,
    int AliveCapacity,
    bool UsesSceneDepth,
    bool UsesSceneLighting,
    ParticleBlendMode BlendMode);

internal readonly record struct Scene3DIntegratedVfxDraw(
    int SourceId,
    Scene3DVfxElementKind Kind,
    Vec3 WorldPosition,
    Mat4 WorldMatrix,
    Vec4 LitColorLinear,
    ParticleBlendMode BlendMode,
    int MeshIndex,
    int SortingOrder,
    float CameraDistanceSquared,
    bool DepthTestEnabled,
    bool DepthWriteEnabled,
    bool FlowsToPostProcessing);

[StructLayout(LayoutKind.Sequential)]
internal struct Scene3DTrailRibbonVertex
{
    public Vec3 Position;
    public Vec3 Normal;
    public Vec2 Uv;
    public Vec4 Color;
}

internal sealed class Scene3DSceneVfxIntegrator
{
    public const string ParticleVertexShaderResourceName = "SceneParticleVs.dxbc";
    public const string ParticlePixelShaderResourceName = "SceneParticlePs.dxbc";

    private readonly List<Scene3DIntegratedVfxDraw> _orderedDraws = new(128);
    private readonly List<Scene3DTrailRibbonVertex> _ribbonVertices = new(256);
    private readonly List<int> _ribbonIndices = new(512);
    private readonly List<Scene3DVfxGraphProgramDescriptor> _vfxPrograms = new(8);
    private readonly Scene3D.Scene3DGpuParticleBatchBuilder _gpuParticleBatchBuilder = new();
    private Scene3D.Scene3DGpuParticleBatchSet? _activeGpuParticleBatches;

    public IReadOnlyList<Scene3DIntegratedVfxDraw> OrderedDraws => _orderedDraws;
    public IReadOnlyList<Scene3DTrailRibbonVertex> RibbonVertices => _ribbonVertices;
    public IReadOnlyList<int> RibbonIndices => _ribbonIndices;
    public IReadOnlyList<Scene3DVfxGraphProgramDescriptor> VfxGraphPrograms => _vfxPrograms;
    public Scene3D.Scene3DGpuParticleBatchSet? ActiveGpuParticleBatches => _activeGpuParticleBatches;

    public void SetGpuParticleBatches(Scene3D.Scene3DGpuParticleBatchSet? batches)
    {
        _activeGpuParticleBatches = batches;
    }

    public Scene3D.Scene3DGpuParticleBatchSet IntegrateGpuParticleBatches(
        ParticleSystemSimulator simulator,
        Vec3 cameraEye,
        Vec3 cameraRight,
        Vec3 cameraUp,
        Vec3 cameraForward,
        IReadOnlyList<Scene3D.Scene3DTrailOrLineData>? extraTrailsAndLines = null,
        ParticleBlendMode blendOverride = ParticleBlendMode.Auto,
        Vec3? cameraVelocity = null)
    {
        ArgumentNullException.ThrowIfNull(simulator);
        _activeGpuParticleBatches ??= new Scene3D.Scene3DGpuParticleBatchSet();
        _gpuParticleBatchBuilder.BuildBatches(
            simulator,
            cameraEye,
            cameraRight,
            cameraUp,
            cameraForward,
            _activeGpuParticleBatches,
            blendOverride,
            extraTrailsAndLines,
            cameraVelocity);
        return _activeGpuParticleBatches;
    }

    public void RegisterVfxGraphProgram(Scene3DVfxGraphProgramDescriptor descriptor)
    {
        _vfxPrograms.Add(descriptor);
    }

    public void ClearVfxGraphPrograms() => _vfxPrograms.Clear();

    public void IntegrateAndSortForSceneCamera(
        IReadOnlyList<Scene3DVfxDrawElement> elements,
        Vec3 cameraEye,
        Vec3 mainLightDirToLight,
        Vec3 mainLightColorLinear,
        Vec3 ambientColorLinear)
    {
        _orderedDraws.Clear();
        if (elements.Count == 0)
        {
            return;
        }

        for (int i = 0; i < elements.Count; i++)
        {
            var e = elements[i];
            float distSq = Vec3.DistanceSquared(cameraEye, e.WorldPosition);
            var litColor = e.ColorLinear;
            if (e.ReceiveSceneLighting)
            {
                var toCam = cameraEye - e.WorldPosition;
                float lenSq = toCam.LengthSquared();
                var approxNormal = lenSq > 1e-8f ? toCam / MathF.Sqrt(lenSq) : Vec3.UnitY;
                float ndl = Math.Clamp(Vec3.Dot(approxNormal, mainLightDirToLight) * 0.5f + 0.5f, 0.1f, 1f);
                var lightAccum = ambientColorLinear + mainLightColorLinear * ndl;
                litColor = new Vec4(
                    e.ColorLinear.X * lightAccum.X,
                    e.ColorLinear.Y * lightAccum.Y,
                    e.ColorLinear.Z * lightAccum.Z,
                    e.ColorLinear.W);
            }

            var world = Mat4.CreateScale(e.Scale)
                * Mat4.CreateFromQuaternion(e.Rotation.LengthSquared() > 1e-8f ? NQuaternion.Normalize(e.Rotation) : NQuaternion.Identity)
                * Mat4.CreateTranslation(e.WorldPosition);

            _orderedDraws.Add(new Scene3DIntegratedVfxDraw(
                SourceId: e.SourceId,
                Kind: e.Kind,
                WorldPosition: e.WorldPosition,
                WorldMatrix: world,
                LitColorLinear: litColor,
                BlendMode: e.BlendMode,
                MeshIndex: e.MeshIndex,
                SortingOrder: e.SortingOrder,
                CameraDistanceSquared: distSq,
                DepthTestEnabled: e.DepthTestEnabled,
                DepthWriteEnabled: false,
                FlowsToPostProcessing: true));
        }

        // Strict transparent ordering: lower sortingOrder first, then strictly back-to-front by camera distance.
        _orderedDraws.Sort(static (a, b) =>
        {
            int orderCmp = a.SortingOrder.CompareTo(b.SortingOrder);
            if (orderCmp != 0) return orderCmp;
            int distCmp = b.CameraDistanceSquared.CompareTo(a.CameraDistanceSquared);
            if (distCmp != 0) return distCmp;
            return a.SourceId.CompareTo(b.SourceId);
        });
    }

    public void BuildCameraFacingTrailRibbon(
        ReadOnlySpan<Scene3DTrailRibbonNode> nodes,
        Vec3 cameraEye)
    {
        _ribbonVertices.Clear();
        _ribbonIndices.Clear();
        if (nodes.Length < 2)
        {
            return;
        }

        int baseVertex = 0;
        for (int i = 0; i < nodes.Length; i++)
        {
            ref readonly var node = ref nodes[i];
            Vec3 tangent;
            if (i == 0)
            {
                tangent = nodes[1].WorldPosition - node.WorldPosition;
            }
            else if (i == nodes.Length - 1)
            {
                tangent = node.WorldPosition - nodes[i - 1].WorldPosition;
            }
            else
            {
                tangent = nodes[i + 1].WorldPosition - nodes[i - 1].WorldPosition;
            }

            float tLenSq = tangent.LengthSquared();
            tangent = tLenSq > 1e-8f ? tangent / MathF.Sqrt(tLenSq) : Vec3.UnitZ;

            var toCam = cameraEye - node.WorldPosition;
            float cLenSq = toCam.LengthSquared();
            toCam = cLenSq > 1e-8f ? toCam / MathF.Sqrt(cLenSq) : Vec3.UnitY;

            var side = Vec3.Cross(toCam, tangent);
            float sLenSq = side.LengthSquared();
            side = sLenSq > 1e-8f ? side / MathF.Sqrt(sLenSq) : Vec3.UnitX;

            float halfWidth = MathF.Max(0.001f, node.Width * 0.5f);
            float u = i / (float)(nodes.Length - 1);

            _ribbonVertices.Add(new Scene3DTrailRibbonVertex
            {
                Position = node.WorldPosition - side * halfWidth,
                Normal = toCam,
                Uv = new Vec2(u, 0f),
                Color = node.ColorLinear
            });
            _ribbonVertices.Add(new Scene3DTrailRibbonVertex
            {
                Position = node.WorldPosition + side * halfWidth,
                Normal = toCam,
                Uv = new Vec2(u, 1f),
                Color = node.ColorLinear
            });

            if (i > 0)
            {
                int prev = baseVertex + (i - 1) * 2;
                int curr = baseVertex + i * 2;
                _ribbonIndices.Add(prev);
                _ribbonIndices.Add(prev + 1);
                _ribbonIndices.Add(curr);

                _ribbonIndices.Add(curr);
                _ribbonIndices.Add(prev + 1);
                _ribbonIndices.Add(curr + 1);
            }
        }
    }
}

internal sealed partial class ShaderPreviewRenderer
{
    internal sealed partial class SceneRenderer
    {
        private enum TemporalOrEffectPatchKind : byte
        {
            PrevViewProj = 0,
            PrevInvViewProj = 1,
            NonJitteredViewProj = 2,
            PrevCamPosRws = 3,
            TaaFrameInfo = 4,
            TaaJitterStrength = 5,
            PreviousModel = 6,
            PreviousInverseModel = 7,
            EnableProbeVolumes = 8,
            ProbeVolumeCount = 9,
            PoolDimCellInMeters = 10,
            PoolDimMinBrickSize = 11,
            RcpPoolDimXY = 12,
            MinCellPosNoise = 13,
            BiasesCellInMinBrick = 14,
            WeightMinLoadedCell = 15,
            MinLoadedCellEntries = 16,
            MaxLoadedCellEntries = 17,
            EntryCountLeakReduction = 18,
            EnableWater = 19,
            UnderWaterSurfaceIndex = 20,
            UnderWaterSurfaceTransformInverse = 21,
            UnderWaterScatteringExtinction = 22,
            UnderWaterUpHeight = 23,
            UnderWaterCausticsIntensity = 24,
            UnderWaterCausticsPlaneBlendDistance = 25,
            UnderWaterCausticsMaxLod = 26,
            UnderWaterCausticsShadowIntensity = 27,
            UnderWaterCausticsTilingFactor = 28,
            UnderWaterCausticsRegionSize = 29,
            WaterFoamParameters = 30,
            WaterWaveParameters = 31,
            WaterRefractionParameters = 32,
            WaterAmbientProbe = 33
        }

        private readonly record struct TemporalOrEffectPatchSlot(
            TemporalOrEffectPatchKind Kind,
            int Offset,
            byte Rows,
            byte Columns);

        private sealed class TemporalAndEffectsCbPatchMap
        {
            public readonly TemporalOrEffectPatchSlot[] FrameSlots;
            public readonly TemporalOrEffectPatchSlot[] PerDrawSlots;

            public TemporalAndEffectsCbPatchMap(TemporalOrEffectPatchSlot[] frameSlots, TemporalOrEffectPatchSlot[] perDrawSlots)
            {
                FrameSlots = frameSlots;
                PerDrawSlots = perDrawSlots;
            }

            public static readonly TemporalAndEffectsCbPatchMap Empty = new([], []);
        }

        private static readonly ConditionalWeakTable<ShaderPreviewBuffer, TemporalAndEffectsCbPatchMap> s_temporalCbPatchCache = new();

        private readonly Scene3DMotionHistoryTracker _motionTracker = new();
        private readonly Dictionary<int, TemporalAntialiasingCameraState> _cameraTaaStates = new();
        private readonly Dictionary<Scene3DAssetRef, int> _cameraIds = new();
        private readonly Dictionary<int, (int X, int Y, int W, int H)> _cameraViewportRects = new();
        private int _nextCameraId = 1;
        private readonly Scene3DTerrainVegetationBatcher _vegetationBatcher = new();
        private readonly Scene3DSceneVfxIntegrator _sceneVfxIntegrator = new();
        private readonly List<VolumetricLocalLightSample> _volumetricLocalLightsScratch = new(32);
        private Scene3DRenderGraph? _sceneRenderGraph;
        private Scene3DComputeDispatchCoordinator? _computeDispatchCoordinator;
        private Vulkan.VulkanAsyncComputeSubmissionPlan? _vulkanComputeSubmissionPlan;
        private Scene3DHdrpWaterSurfaceParams? _hdrpWaterSurface;
        private Scene3DHdrpWaterCameraState _activeHdrpWaterState = Scene3DHdrpWaterCameraState.Disabled;
        private AdaptiveProbeVolumeShaderParams _activeApvShaderParams;
        private bool _enableCameraTaaJitter;
        private bool _volumetricFroxelHistoryValid;
        private bool _ssrHistoryValid;

        internal Scene3DMotionHistoryTracker MotionHistoryTracker => _motionTracker;
        internal Scene3DRenderGraph SceneRenderGraph => _sceneRenderGraph ??= CreateSceneRenderGraph();
        internal Scene3DComputeDispatchCoordinator ComputeDispatchCoordinator => _computeDispatchCoordinator ??= new Scene3DComputeDispatchCoordinator(_device, SceneRenderGraph);
        internal Scene3DTerrainVegetationBatcher TerrainVegetationBatcher => _vegetationBatcher;
        internal Scene3DSceneVfxIntegrator SceneVfxIntegrator => _sceneVfxIntegrator;
        internal Scene3DHdrpWaterCameraState ActiveHdrpWaterState => _activeHdrpWaterState;
        internal AdaptiveProbeVolumeShaderParams ActiveApvShaderParams => _activeApvShaderParams;
        internal ScreenSpaceReflectionSceneInputs LastSsrSceneInputs { get; private set; }
        internal int LastVolumetricLocalLightCount { get; private set; }
        internal bool LastVolumetricUsedTemporalHistory { get; private set; }
        internal bool HasUnconvergedTemporalState { get; private set; }
        internal Scene3DComputeExecutionTelemetry LastComputeExecutionTelemetry => _computeDispatchCoordinator?.LastTelemetry ?? default;
        internal Vulkan.VulkanAsyncComputeSubmissionPlan? LastVulkanComputeSubmissionPlan => _vulkanComputeSubmissionPlan;

        private Scene3DRenderGraph CreateSceneRenderGraph()
        {
            EnsureResidencyManager();
            var graph = new Scene3DRenderGraph(_device);
            if (_device is IAsyncComputePlanDevice asyncDevice)
            {
                var t = asyncDevice.QueryComputeQueueTopology();
                graph.ConfigureVulkanQueueTopology(new Vulkan.VulkanComputeQueueTopology(
                    t.GraphicsQueueFamilyIndex,
                    t.DedicatedComputeQueueFamilyIndex,
                    t.HasAsyncComputeQueueOnDevice,
                    t.TotalQueueFamilies,
                    t.ComputeCapableQueueCount));
            }
            return graph;
        }

        internal ComputeExecutionEligibilityReport EvaluateComputeKernelEligibility(
            ShaderPreviewComputeKernel kernel,
            in Scene3DComputeResourceBindings bindings,
            uint groupsX = 1u,
            uint groupsY = 1u,
            uint groupsZ = 1u,
            bool requestAsyncCompute = false) =>
            Scene3DComputeDispatchCoordinator.EvaluateComputeExecutionEligibility(
                kernel,
                _device,
                in bindings,
                groupsX,
                groupsY,
                groupsZ,
                requestAsyncCompute,
                ComputeDispatchCoordinator.IsDirect3D11FeatureLevel10);

        internal Vulkan.VulkanAsyncComputeSubmissionPlan BuildVulkanComputeSubmissionPlan()
        {
            var graph = SceneRenderGraph;
            _vulkanComputeSubmissionPlan = Vulkan.VulkanComputeBarrierPlanner.BuildSubmissionPlan(
                graph,
                graph.ActiveVulkanQueueTopology,
                _vulkanComputeSubmissionPlan);
            return _vulkanComputeSubmissionPlan;
        }

        internal bool TrySubmitVulkanComputeSubmissionPlan()
        {
            if (!_device.Capabilities.SupportsDedicatedAsyncCompute || _device is not IAsyncComputePlanDevice asyncDevice)
            {
                return false;
            }
            var plan = BuildVulkanComputeSubmissionPlan();
            if (!plan.UsesAsyncComputeQueue || plan.QueueBatches.Count == 0)
            {
                return false;
            }
            asyncDevice.SubmitComputePlan(ToPreviewSubmissionPlan(plan));
            return true;
        }

        private static PreviewAsyncComputeSubmissionPlan ToPreviewSubmissionPlan(Vulkan.VulkanAsyncComputeSubmissionPlan plan)
        {
            var t = plan.Topology;
            var topo = new PreviewComputeQueueTopology(
                t.GraphicsQueueFamilyIndex,
                t.DedicatedComputeQueueFamilyIndex,
                t.HasAsyncComputeQueueOnDevice,
                t.TotalQueueFamilies,
                t.ComputeCapableQueueCount);

            var barriers = new PreviewPlannedQueueBarrier[plan.Barriers.Count];
            for (int i = 0; i < barriers.Length; i++)
            {
                var b = plan.Barriers[i];
                barriers[i] = new PreviewPlannedQueueBarrier(
                    b.ProducerPassIndex,
                    b.ConsumerPassIndex,
                    b.IsBuffer,
                    b.ResourceIndex,
                    b.MipLevel,
                    b.SrcStageMask,
                    b.DstStageMask,
                    b.SrcAccessMask,
                    b.DstAccessMask,
                    b.OldLayout,
                    b.NewLayout,
                    b.SrcQueueFamilyIndex,
                    b.DstQueueFamilyIndex,
                    b.IsExecutionOnly,
                    b.IsQueueOwnershipRelease,
                    b.IsQueueOwnershipAcquire);
            }

            var handoffs = new PreviewPlannedSemaphoreHandoff[plan.SemaphoreHandoffs.Count];
            for (int i = 0; i < handoffs.Length; i++)
            {
                var s = plan.SemaphoreHandoffs[i];
                handoffs[i] = new PreviewPlannedSemaphoreHandoff(
                    s.SignalPassIndex,
                    s.WaitPassIndex,
                    s.Kind,
                    s.SignalQueueFamily,
                    s.WaitQueueFamily,
                    s.WaitDstStageMask,
                    s.SemaphoreId);
            }

            var batches = new PreviewPlannedQueueBatch[plan.QueueBatches.Count];
            var waits = new List<PreviewPlannedSemaphoreWait>(plan.BatchWaitSemaphoreCount);
            var signals = new List<int>(plan.BatchSignalSemaphoreCount);
            for (int i = 0; i < batches.Length; i++)
            {
                var qb = plan.QueueBatches[i];
                int waitStart = waits.Count;
                var waitSpan = plan.GetBatchWaitSemaphores(i);
                for (int w = 0; w < waitSpan.Length; w++)
                {
                    waits.Add(new PreviewPlannedSemaphoreWait(waitSpan[w].SemaphoreId, waitSpan[w].WaitDstStageMask));
                }
                int sigStart = signals.Count;
                var sigSpan = plan.GetBatchSignalSemaphores(i);
                for (int s = 0; s < sigSpan.Length; s++)
                {
                    signals.Add(sigSpan[s]);
                }
                batches[i] = new PreviewPlannedQueueBatch(
                    qb.BatchIndex,
                    qb.IsAsyncComputeQueue,
                    qb.QueueFamilyIndex,
                    qb.FirstPassIndex,
                    qb.LastPassIndex,
                    qb.PassCount,
                    qb.WaitSemaphoreId,
                    qb.WaitDstStageMask,
                    qb.SignalSemaphoreId,
                    waitStart,
                    waitSpan.Length,
                    sigStart,
                    sigSpan.Length);
            }

            return new PreviewAsyncComputeSubmissionPlan(
                topo,
                plan.UsesAsyncComputeQueue,
                plan.UsesQueueFamilyOwnershipTransfer,
                plan.FellBackToSingleQueue,
                barriers,
                handoffs,
                batches,
                waits,
                signals);
        }

        public void SetCameraTaaEnabled(bool enabled) => _enableCameraTaaJitter = enabled;

        public void SetHdrpWaterSurface(Scene3DHdrpWaterSurfaceParams? water)
        {
            _hdrpWaterSurface = water;
            if (water == null)
            {
                _activeHdrpWaterState = Scene3DHdrpWaterCameraState.Disabled;
            }
        }

        private int ResolveActiveCameraId(SceneFrameContext frameCtx) =>
            ResolveActiveCameraId(frameCtx.SceneLighting?.Camera);

        private int ResolveActiveCameraId(Scene3DCameraInfo? camera)
        {
            var src = camera?.Source ?? Scene3DAssetRef.Empty;
            if (!src.IsValid)
            {
                return 0;
            }
            if (!_cameraIds.TryGetValue(src, out int id))
            {
                id = _nextCameraId++;
                _cameraIds[src] = id;
            }
            return id;
        }

        private void ResetAutoExposureForCameraId(int cameraId)
        {
            if (cameraId == 0)
            {
                ResetAutoExposureHistory(Scene3DAssetRef.Empty);
                return;
            }
            foreach (var (camRef, id) in _cameraIds)
            {
                if (id == cameraId)
                {
                    ResetAutoExposureHistory(camRef);
                    return;
                }
            }
        }

        public void NotifyCameraCut(int? cameraId = null)
        {
            _motionTracker.NotifyCameraCut(cameraId);
            if (cameraId.HasValue)
            {
                if (_cameraTaaStates.TryGetValue(cameraId.Value, out var taa))
                {
                    taa.Reset();
                }
                ResetAutoExposureForCameraId(cameraId.Value);
            }
            else
            {
                foreach (var taa in _cameraTaaStates.Values)
                {
                    taa.Reset();
                }
                ResetAutoExposureHistory();
            }
            _hasPrevFrameViewProj = false;
            if (!cameraId.HasValue || cameraId.Value == _motionTracker.ActiveCamera.CameraId)
            {
                _walkAvatarHasPrevFrame = false;
            }
            _volumetricFroxelHistoryValid = false;
            _volumetricFogHasWrittenCurrent = false;
            _volumetricFogHasPrevMedium = false;
            _ssrHistoryValid = false;
            InvalidateGpuOcclusionHistory();
        }

        public void NotifySceneSwap()
        {
            _motionTracker.NotifySceneSwap();
            _cameraIds.Clear();
            _cameraViewportRects.Clear();
            _nextCameraId = 1;
            foreach (var taa in _cameraTaaStates.Values)
            {
                taa.Reset();
            }
            _hasPrevFrameViewProj = false;
            _walkAvatarHasPrevFrame = false;
            ResetAutoExposureHistory();
            InvalidateGpuOcclusionHistory();
            _volumetricFroxelHistoryValid = false;
            _volumetricFogHasWrittenCurrent = false;
            _volumetricFogHasPrevMedium = false;
            _ssrHistoryValid = false;
        }

        public void NotifyViewportResize(int width, int height, int cameraId = 0) =>
            NotifyViewportResize(0, 0, width, height, cameraId);

        public void NotifyViewportResize(int x, int y, int width, int height, int cameraId = 0)
        {
            _motionTracker.NotifyViewportResize(cameraId, x, y, width, height);
            if (cameraId < 0)
            {
                _cameraViewportRects.Clear();
                foreach (var taa in _cameraTaaStates.Values)
                {
                    taa.Reset();
                }
                ResetAutoExposureHistory();
            }
            else
            {
                _cameraViewportRects[cameraId] = (x, y, width, height);
                if (_cameraTaaStates.TryGetValue(cameraId, out var taa))
                {
                    taa.Reset();
                }
                ResetAutoExposureForCameraId(cameraId);
            }
            _hasPrevFrameViewProj = false;
            if (cameraId < 0 || cameraId == _motionTracker.ActiveCamera.CameraId)
            {
                _walkAvatarHasPrevFrame = false;
            }
            InvalidateGpuOcclusionHistory();
            _volumetricFroxelHistoryValid = false;
            _volumetricFogHasWrittenCurrent = false;
            _volumetricFogHasPrevMedium = false;
            _ssrHistoryValid = false;
        }

        internal TemporalAntialiasingCameraState GetOrCreateCameraTaaState(int cameraId = 0)
        {
            if (!_cameraTaaStates.TryGetValue(cameraId, out var state))
            {
                state = new TemporalAntialiasingCameraState(cameraId);
                _cameraTaaStates[cameraId] = state;
            }
            return state;
        }

        private void UpdateTemporalAndEffectsFrameState(SceneFrameContext frameCtx, int cameraId = 0, bool forceCut = false)
        {
            AdvanceResidencyFrame();
            _computeDispatchCoordinator?.BeginFrame();
            var unjitteredProj = frameCtx.UnjitteredProjection;
            var taa = GetOrCreateCameraTaaState(cameraId);
            var prevCam = _motionTracker.GetOrCreateCamera(cameraId);
            bool cameraStatic = prevCam.HasValidHistory
                && Vec3.DistanceSquared(prevCam.CurrentEye, frameCtx.Eye) < 1e-6f
                && prevCam.CurrentView == frameCtx.View
                && prevCam.CurrentNonJitteredProjection == unjitteredProj;

            bool taaConvergedStatic = !forceCut
                && _enableCameraTaaJitter
                && cameraStatic
                && taa.HasHistory
                && taa.Width == Math.Max(1, frameCtx.Width)
                && taa.Height == Math.Max(1, frameCtx.Height)
                && taa.ConvergedFrames >= Math.Max(1, taa.SampleCount);
            if (_enableCameraTaaJitter && !taaConvergedStatic)
            {
                taa.AdvanceFrame(frameCtx.Width, frameCtx.Height, forceCut, cameraStatic);
            }
            var jitteredProj = _enableCameraTaaJitter
                ? taa.ApplyJitterToProjection(in unjitteredProj)
                : unjitteredProj;

            var camState = _motionTracker.BeginCameraFrame(
                cameraId,
                in frameCtx.View,
                in unjitteredProj,
                in jitteredProj,
                frameCtx.Eye,
                frameCtx.Width,
                frameCtx.Height,
                _enableCameraTaaJitter ? taa.CurrentJitterUv : Vec2.Zero,
                forceCut);

            if (_enableCameraTaaJitter)
            {
                frameCtx.RenderProjection = jitteredProj;
                frameCtx.ViewProj = camState.CurrentViewProj;
                frameCtx.InvViewProj = camState.CurrentInvViewProj;
                frameCtx.CurrentJitterUv = camState.CurrentJitterUv;
                frameCtx.PreviousJitterUv = camState.PreviousJitterUv;
            }
            else
            {
                frameCtx.CurrentJitterUv = Vec2.Zero;
                frameCtx.PreviousJitterUv = Vec2.Zero;
            }
            frameCtx.UnjitteredViewProj = camState.CurrentNonJitteredViewProj;
            frameCtx.InvUnjitteredViewProj = Mat4.Invert(camState.CurrentNonJitteredViewProj, out var invUnjit)
                ? invUnjit
                : Mat4.Identity;
            frameCtx.PrevUnjitteredViewProj = camState.PreviousNonJitteredViewProj;

            if (camState.WasCutThisFrame || _motionTracker.DidSwitchCameraThisFrame)
            {
                _volumetricFroxelHistoryValid = false;
                _volumetricFogHasWrittenCurrent = false;
                _volumetricFogHasPrevMedium = false;
                _ssrHistoryValid = false;
                InvalidateGpuOcclusionHistory();
                if (_motionTracker.DidSwitchCameraThisFrame)
                {
                    _hasPrevFrameViewProj = false;
                }
            }

            _activeHdrpWaterState = _hdrpWaterSurface != null
                ? _hdrpWaterSurface.EvaluateCameraState(frameCtx.Eye)
                : Scene3DHdrpWaterCameraState.Disabled;

            UpdateActiveApvShaderParams(frameCtx);
        }

        private void UpdateActiveApvShaderParams(SceneFrameContext frameCtx)
        {
            _activeApvShaderParams = frameCtx.ApvActive && _adaptiveProbeVolume is { IsValid: true } apv
                ? apv.BuildShaderSamplingParameters(1f)
                : new AdaptiveProbeVolumeShaderParams(
                    EnableProbeVolumes: 0f,
                    ProbeVolumeCount: 0f,
                    PoolDimCellInMeters: Vec4.One,
                    PoolDimMinBrickSize: Vec4.One,
                    RcpPoolDimXY: Vec4.One,
                    MinCellPosNoise: Vec4.Zero,
                    BiasesCellInMinBrickMinBrickSize: new Vec4(0f, 0f, 1f, 1f),
                    WeightMinLoadedCell: new Vec4(0f, 1f, 1f, 1f),
                    MinLoadedCellInEntriesIndirectionDim: new Vec4(0f, 0f, 0f, 1f),
                    MaxLoadedCellInEntriesRcpIndirectionDim: new Vec4(0f, 0f, 0f, 1f),
                    EntryCountXXYLeakReduction: new Vec4(1f, 1f, 1f, 0f));
        }

        private void PopulateTemporalAndEffectsFrameValues(Dictionary<string, Vec4> values, SceneFrameContext frameCtx)
        {
            var cam = _motionTracker.ActiveCamera;
            var taa = GetOrCreateCameraTaaState(cam.CameraId);

            values["_TaaFrameInfo"] = _enableCameraTaaJitter
                ? taa.BuildTaaFrameInfo()
                : new Vec4(0f, cam.WasCutThisFrame ? 1f : 0f, cam.FramesSinceReset, 0f);
            values["_TaaJitterStrength"] = _enableCameraTaaJitter
                ? taa.BuildTaaJitterStrength()
                : Vec4.Zero;
            values["_PrevCamPosRWS_Internal"] = new Vec4(cam.PreviousEye - cam.CurrentEye, 0f);

            var apv = _activeApvShaderParams;
            values["_EnableProbeVolumes"] = new Vec4(apv.EnableProbeVolumes, 0f, 0f, 0f);
            values["_ProbeVolumeCount"] = new Vec4(apv.ProbeVolumeCount, 0f, 0f, 0f);
            values["_PoolDim_CellInMeters"] = apv.PoolDimCellInMeters;
            values["_PoolDim_MinBrickSize"] = apv.PoolDimMinBrickSize;
            values["_RcpPoolDim_XY"] = apv.RcpPoolDimXY;
            values["_MinCellPos_Noise"] = apv.MinCellPosNoise;
            values["_MinEntryPos_Noise"] = apv.MinCellPosNoise;
            values["_Biases_CellInMinBrick_MinBrickSize"] = apv.BiasesCellInMinBrickMinBrickSize;
            values["_Weight_MinLoadedCell"] = apv.WeightMinLoadedCell;
            values["_MinLoadedCellInEntries_IndirectionEntryDim"] = apv.MinLoadedCellInEntriesIndirectionDim;
            values["_MaxLoadedCellInEntries_RcpIndirectionEntryDim"] = apv.MaxLoadedCellInEntriesRcpIndirectionDim;
            values["_EntryCount_X_XY_LeakReduction"] = apv.EntryCountXXYLeakReduction;

            var water = _activeHdrpWaterState;
            values["_EnableWater"] = new Vec4(water.IsEnabled ? 1f : 0f, 0f, 0f, 0f);
            values["_UnderWaterSurfaceIndex"] = new Vec4(water.UnderwaterSurfaceIndex, 0f, 0f, 0f);
            values["_UnderWaterScatteringExtinction"] = water.ScatteringExtinction;
            values["_UnderWaterUpHeight"] = new Vec4(water.WaterLevelY, water.SubmergeDepth, 0f, 0f);
            values["_UnderWaterCausticsIntensity"] = new Vec4(water.CausticsIntensity, 0f, 0f, 0f);
            values["_UnderWaterCausticsPlaneBlendDistance"] = new Vec4(water.CausticsPlaneBlendDistance, 0f, 0f, 0f);
            values["_UnderWaterCausticsMaxLOD"] = new Vec4(water.CausticsMaxLod, 0f, 0f, 0f);
            values["_UnderWaterCausticsShadowIntensity"] = new Vec4(water.CausticsShadowIntensity, 0f, 0f, 0f);
            values["_UnderWaterCausticsTilingFactor"] = new Vec4(water.CausticsTilingFactor, 0f, 0f, 0f);
            values["_UnderWaterCausticsRegionSize"] = new Vec4(water.CausticsRegionSize, 0f, 0f, 0f);
            values["_WaterFoamParameters"] = water.FoamParams;
            values["_WaterWaveParameters"] = water.WaveParams;
            values["_WaterRefractionParameters"] = water.RefractionParams;
            values["_WaterAmbientProbe"] = new Vec4(water.AmbientProbeIntensity, 0f, 0f, 0f);
        }

        private static TemporalAndEffectsCbPatchMap GetTemporalAndEffectsPatchMap(ShaderPreviewBuffer buffer)
        {
            return s_temporalCbPatchCache.GetValue(buffer, static buf =>
            {
                List<TemporalOrEffectPatchSlot>? frameList = null;
                List<TemporalOrEffectPatchSlot>? perDrawList = null;

                var parameters = buf.Parameters;
                for (int i = 0; i < parameters.Length; i++)
                {
                    var p = parameters[i];
                    if (p.ArraySize != 1)
                    {
                        continue;
                    }

                    TemporalOrEffectPatchKind? frameKind = p.Name switch
                    {
                        "unity_MatrixPrevVP" or "_PrevViewProjMatrix" => TemporalOrEffectPatchKind.PrevViewProj,
                        "_PrevInvViewProjMatrix" => TemporalOrEffectPatchKind.PrevInvViewProj,
                        "_NonJitteredViewProjMatrix" => TemporalOrEffectPatchKind.NonJitteredViewProj,
                        "_PrevCamPosRWS_Internal" => TemporalOrEffectPatchKind.PrevCamPosRws,
                        "_TaaFrameInfo" => TemporalOrEffectPatchKind.TaaFrameInfo,
                        "_TaaJitterStrength" => TemporalOrEffectPatchKind.TaaJitterStrength,
                        "_EnableProbeVolumes" => TemporalOrEffectPatchKind.EnableProbeVolumes,
                        "_ProbeVolumeCount" => TemporalOrEffectPatchKind.ProbeVolumeCount,
                        "_PoolDim_CellInMeters" => TemporalOrEffectPatchKind.PoolDimCellInMeters,
                        "_PoolDim_MinBrickSize" => TemporalOrEffectPatchKind.PoolDimMinBrickSize,
                        "_RcpPoolDim_XY" => TemporalOrEffectPatchKind.RcpPoolDimXY,
                        "_MinCellPos_Noise" or "_MinEntryPos_Noise" => TemporalOrEffectPatchKind.MinCellPosNoise,
                        "_Biases_CellInMinBrick_MinBrickSize" => TemporalOrEffectPatchKind.BiasesCellInMinBrick,
                        "_Weight_MinLoadedCell" => TemporalOrEffectPatchKind.WeightMinLoadedCell,
                        "_MinLoadedCellInEntries_IndirectionEntryDim" => TemporalOrEffectPatchKind.MinLoadedCellEntries,
                        "_MaxLoadedCellInEntries_RcpIndirectionEntryDim" => TemporalOrEffectPatchKind.MaxLoadedCellEntries,
                        "_EntryCount_X_XY_LeakReduction" => TemporalOrEffectPatchKind.EntryCountLeakReduction,
                        "_EnableWater" => TemporalOrEffectPatchKind.EnableWater,
                        "_UnderWaterSurfaceIndex" => TemporalOrEffectPatchKind.UnderWaterSurfaceIndex,
                        "_UnderWaterSurfaceTransform_Inverse" => TemporalOrEffectPatchKind.UnderWaterSurfaceTransformInverse,
                        "_UnderWaterScatteringExtinction" => TemporalOrEffectPatchKind.UnderWaterScatteringExtinction,
                        "_UnderWaterUpHeight" => TemporalOrEffectPatchKind.UnderWaterUpHeight,
                        "_UnderWaterCausticsIntensity" => TemporalOrEffectPatchKind.UnderWaterCausticsIntensity,
                        "_UnderWaterCausticsPlaneBlendDistance" => TemporalOrEffectPatchKind.UnderWaterCausticsPlaneBlendDistance,
                        "_UnderWaterCausticsMaxLOD" => TemporalOrEffectPatchKind.UnderWaterCausticsMaxLod,
                        "_UnderWaterCausticsShadowIntensity" => TemporalOrEffectPatchKind.UnderWaterCausticsShadowIntensity,
                        "_UnderWaterCausticsTilingFactor" => TemporalOrEffectPatchKind.UnderWaterCausticsTilingFactor,
                        "_UnderWaterCausticsRegionSize" => TemporalOrEffectPatchKind.UnderWaterCausticsRegionSize,
                        "_WaterFoamParameters" => TemporalOrEffectPatchKind.WaterFoamParameters,
                        "_WaterWaveParameters" => TemporalOrEffectPatchKind.WaterWaveParameters,
                        "_WaterRefractionParameters" => TemporalOrEffectPatchKind.WaterRefractionParameters,
                        "_WaterAmbientProbe" => TemporalOrEffectPatchKind.WaterAmbientProbe,
                        _ => null
                    };

                    if (frameKind.HasValue)
                    {
                        frameList ??= new List<TemporalOrEffectPatchSlot>(4);
                        frameList.Add(new TemporalOrEffectPatchSlot(
                            frameKind.Value,
                            p.Offset,
                            (byte)Math.Clamp(p.Rows, 1, 4),
                            (byte)Math.Clamp(p.Columns, 1, 4)));
                        continue;
                    }

                    TemporalOrEffectPatchKind? drawKind = p.Name switch
                    {
                        "unity_MatrixPreviousM" => TemporalOrEffectPatchKind.PreviousModel,
                        "unity_MatrixPreviousMI" => TemporalOrEffectPatchKind.PreviousInverseModel,
                        _ => null
                    };

                    if (drawKind.HasValue)
                    {
                        perDrawList ??= new List<TemporalOrEffectPatchSlot>(2);
                        perDrawList.Add(new TemporalOrEffectPatchSlot(
                            drawKind.Value,
                            p.Offset,
                            (byte)Math.Clamp(p.Rows, 1, 4),
                            (byte)Math.Clamp(p.Columns, 1, 4)));
                    }
                }

                if (frameList == null && perDrawList == null)
                {
                    return TemporalAndEffectsCbPatchMap.Empty;
                }

                return new TemporalAndEffectsCbPatchMap(
                    frameList?.ToArray() ?? [],
                    perDrawList?.ToArray() ?? []);
            });
        }

        private void ApplyTemporalAndEffectsFramePatches(Span<byte> dest, ShaderPreviewBuffer buffer, SceneFrameContext frameCtx)
        {
            var map = GetTemporalAndEffectsPatchMap(buffer);
            var slots = map.FrameSlots;
            if (slots.Length == 0)
            {
                return;
            }

            var cam = _motionTracker.ActiveCamera;
            var taa = GetOrCreateCameraTaaState(cam.CameraId);
            var apv = _activeApvShaderParams;
            var water = _activeHdrpWaterState;

            for (int i = 0; i < slots.Length; i++)
            {
                var s = slots[i];
                switch (s.Kind)
                {
                    case TemporalOrEffectPatchKind.PrevViewProj:
                        WriteMatrixInto(dest, s.Offset, s.Rows, s.Columns, in cam.PreviousNonJitteredViewProj);
                        break;
                    case TemporalOrEffectPatchKind.PrevInvViewProj:
                        WriteMatrixInto(dest, s.Offset, s.Rows, s.Columns, in cam.PreviousInvViewProj);
                        break;
                    case TemporalOrEffectPatchKind.NonJitteredViewProj:
                        WriteMatrixInto(dest, s.Offset, s.Rows, s.Columns, in cam.CurrentNonJitteredViewProj);
                        break;
                    case TemporalOrEffectPatchKind.PrevCamPosRws:
                        WriteVectorRaw(dest, s.Offset, s.Columns, new Vec4(cam.PreviousEye - cam.CurrentEye, 0f));
                        break;
                    case TemporalOrEffectPatchKind.TaaFrameInfo:
                        WriteVectorRaw(dest, s.Offset, s.Columns, _enableCameraTaaJitter
                            ? taa.BuildTaaFrameInfo()
                            : new Vec4(0f, cam.WasCutThisFrame ? 1f : 0f, cam.FramesSinceReset, 0f));
                        break;
                    case TemporalOrEffectPatchKind.TaaJitterStrength:
                        WriteVectorRaw(dest, s.Offset, s.Columns, _enableCameraTaaJitter ? taa.BuildTaaJitterStrength() : Vec4.Zero);
                        break;
                    case TemporalOrEffectPatchKind.EnableProbeVolumes:
                        WriteVectorRaw(dest, s.Offset, s.Columns, new Vec4(apv.EnableProbeVolumes, 0f, 0f, 0f));
                        break;
                    case TemporalOrEffectPatchKind.ProbeVolumeCount:
                        WriteVectorRaw(dest, s.Offset, s.Columns, new Vec4(apv.ProbeVolumeCount, 0f, 0f, 0f));
                        break;
                    case TemporalOrEffectPatchKind.PoolDimCellInMeters:
                        WriteVectorRaw(dest, s.Offset, s.Columns, apv.PoolDimCellInMeters);
                        break;
                    case TemporalOrEffectPatchKind.PoolDimMinBrickSize:
                        WriteVectorRaw(dest, s.Offset, s.Columns, apv.PoolDimMinBrickSize);
                        break;
                    case TemporalOrEffectPatchKind.RcpPoolDimXY:
                        WriteVectorRaw(dest, s.Offset, s.Columns, apv.RcpPoolDimXY);
                        break;
                    case TemporalOrEffectPatchKind.MinCellPosNoise:
                        WriteVectorRaw(dest, s.Offset, s.Columns, apv.MinCellPosNoise);
                        break;
                    case TemporalOrEffectPatchKind.BiasesCellInMinBrick:
                        WriteVectorRaw(dest, s.Offset, s.Columns, apv.BiasesCellInMinBrickMinBrickSize);
                        break;
                    case TemporalOrEffectPatchKind.WeightMinLoadedCell:
                        WriteVectorRaw(dest, s.Offset, s.Columns, apv.WeightMinLoadedCell);
                        break;
                    case TemporalOrEffectPatchKind.MinLoadedCellEntries:
                        WriteVectorRaw(dest, s.Offset, s.Columns, apv.MinLoadedCellInEntriesIndirectionDim);
                        break;
                    case TemporalOrEffectPatchKind.MaxLoadedCellEntries:
                        WriteVectorRaw(dest, s.Offset, s.Columns, apv.MaxLoadedCellInEntriesRcpIndirectionDim);
                        break;
                    case TemporalOrEffectPatchKind.EntryCountLeakReduction:
                        WriteVectorRaw(dest, s.Offset, s.Columns, apv.EntryCountXXYLeakReduction);
                        break;
                    case TemporalOrEffectPatchKind.EnableWater:
                        WriteVectorRaw(dest, s.Offset, s.Columns, new Vec4(water.IsEnabled ? 1f : 0f, 0f, 0f, 0f));
                        break;
                    case TemporalOrEffectPatchKind.UnderWaterSurfaceIndex:
                        WriteVectorRaw(dest, s.Offset, s.Columns, new Vec4(water.UnderwaterSurfaceIndex, 0f, 0f, 0f));
                        break;
                    case TemporalOrEffectPatchKind.UnderWaterSurfaceTransformInverse:
                    {
                        var invSurface = water.SurfaceTransformInverse;
                        WriteMatrixInto(dest, s.Offset, s.Rows, s.Columns, in invSurface);
                        break;
                    }
                    case TemporalOrEffectPatchKind.UnderWaterScatteringExtinction:
                        WriteVectorRaw(dest, s.Offset, s.Columns, water.ScatteringExtinction);
                        break;
                    case TemporalOrEffectPatchKind.UnderWaterUpHeight:
                        WriteVectorRaw(dest, s.Offset, s.Columns, new Vec4(water.WaterLevelY, water.SubmergeDepth, 0f, 0f));
                        break;
                    case TemporalOrEffectPatchKind.UnderWaterCausticsIntensity:
                        WriteVectorRaw(dest, s.Offset, s.Columns, new Vec4(water.CausticsIntensity, 0f, 0f, 0f));
                        break;
                    case TemporalOrEffectPatchKind.UnderWaterCausticsPlaneBlendDistance:
                        WriteVectorRaw(dest, s.Offset, s.Columns, new Vec4(water.CausticsPlaneBlendDistance, 0f, 0f, 0f));
                        break;
                    case TemporalOrEffectPatchKind.UnderWaterCausticsMaxLod:
                        WriteVectorRaw(dest, s.Offset, s.Columns, new Vec4(water.CausticsMaxLod, 0f, 0f, 0f));
                        break;
                    case TemporalOrEffectPatchKind.UnderWaterCausticsShadowIntensity:
                        WriteVectorRaw(dest, s.Offset, s.Columns, new Vec4(water.CausticsShadowIntensity, 0f, 0f, 0f));
                        break;
                    case TemporalOrEffectPatchKind.UnderWaterCausticsTilingFactor:
                        WriteVectorRaw(dest, s.Offset, s.Columns, new Vec4(water.CausticsTilingFactor, 0f, 0f, 0f));
                        break;
                    case TemporalOrEffectPatchKind.UnderWaterCausticsRegionSize:
                        WriteVectorRaw(dest, s.Offset, s.Columns, new Vec4(water.CausticsRegionSize, 0f, 0f, 0f));
                        break;
                    case TemporalOrEffectPatchKind.WaterFoamParameters:
                        WriteVectorRaw(dest, s.Offset, s.Columns, water.FoamParams);
                        break;
                    case TemporalOrEffectPatchKind.WaterWaveParameters:
                        WriteVectorRaw(dest, s.Offset, s.Columns, water.WaveParams);
                        break;
                    case TemporalOrEffectPatchKind.WaterRefractionParameters:
                        WriteVectorRaw(dest, s.Offset, s.Columns, water.RefractionParams);
                        break;
                    case TemporalOrEffectPatchKind.WaterAmbientProbe:
                        WriteVectorRaw(dest, s.Offset, s.Columns, new Vec4(water.AmbientProbeIntensity, 0f, 0f, 0f));
                        break;
                }
            }
        }

        private void PatchPerDrawPreviousMatrices(
            Span<byte> dest,
            ShaderPreviewBuffer buffer,
            ref DrawMatrixCache cache,
            in DrawContext drawCtx)
        {
            var map = GetTemporalAndEffectsPatchMap(buffer);
            var slots = map.PerDrawSlots;
            if (slots.Length == 0)
            {
                return;
            }

            if (!cache.HasInverseWorld)
            {
                cache.InverseWorld = Mat4.Invert(cache.World, out var inv) ? inv : Mat4.Identity;
                cache.HasInverseWorld = true;
            }

            ulong instanceKey = drawCtx.Draw.StableInstanceKey != 0
                ? drawCtx.Draw.StableInstanceKey
                : Scene3DMotionHistoryTracker.ComputeInstanceKey(
                    drawCtx.Draw.MeshKey,
                    drawCtx.Draw.ItemIndex,
                    0);

            _motionTracker.ResolveInstancePreviousMatrices(
                instanceKey,
                in cache.World,
                in cache.InverseWorld,
                out var prevM,
                out var prevMi);

            for (int i = 0; i < slots.Length; i++)
            {
                var s = slots[i];
                if (s.Kind == TemporalOrEffectPatchKind.PreviousModel)
                {
                    WriteMatrixInto(dest, s.Offset, s.Rows, s.Columns, in prevM);
                }
                else if (s.Kind == TemporalOrEffectPatchKind.PreviousInverseModel)
                {
                    WriteMatrixInto(dest, s.Offset, s.Rows, s.Columns, in prevMi);
                }
            }
        }

        private ScreenSpaceReflectionSceneInputs ResolveSsrSceneInputs(SceneFrameContext frameCtx, float minSmoothness)
        {
            // Prefer real scene GBuffer / DepthNormals normal+roughness buffer when available.
            GpuTextureHandle normalRoughnessTex = default;
            bool hasSceneNormals = false;
            if (_hasOpaqueReflectionSurface)
            {
                normalRoughnessTex = _reflectionNormalTex;
                hasSceneNormals = true;
            }
            else if (frameCtx.IsHdrpScene && _gbuffer1.IsValid)
            {
                normalRoughnessTex = _gbuffer1;
                hasSceneNormals = true;
            }
            else if (frameCtx.UrpDepthNormalsReady && _urpCameraNormalsTexture.IsValid)
            {
                normalRoughnessTex = _urpCameraNormalsTexture;
                hasSceneNormals = true;
            }
            else if (_gbuffer2.IsValid)
            {
                normalRoughnessTex = _gbuffer2;
                hasSceneNormals = true;
            }

            // Only compute a fallback scalar smoothness when no per-pixel normal/roughness GBuffer is available.
            float? materialSmoothness = null;
            if (!hasSceneNormals)
            {
                float smoothnessAccum = 0f;
                int smoothnessSamples = 0;
                for (int i = 0; i < _opaqueLinearScratch.Count; i++)
                {
                    var d = _opaqueLinearScratch[i];
                    if (d.IsFallbackPbr && TryGetFallbackMaterial(d.MaterialKey, out var fbMat))
                    {
                        if (float.IsFinite(fbMat.Data.Smoothness))
                        {
                            smoothnessAccum += Math.Clamp(fbMat.Data.Smoothness, 0f, 1f);
                            smoothnessSamples++;
                        }
                    }
                    else if (TryGetMaterial(d.MaterialKey, out var sceneMat) && !float.IsNaN(sceneMat.SmoothnessEstimate))
                    {
                        smoothnessAccum += sceneMat.SmoothnessEstimate;
                        smoothnessSamples++;
                    }
                }
                if (smoothnessSamples > 0)
                {
                    materialSmoothness = smoothnessAccum / smoothnessSamples;
                }
            }
            float resolvedSmoothness = ScreenSpaceReflectionPreview.ResolveSceneSmoothness(
                authoredRoughness: null,
                authoredSmoothness: materialSmoothness,
                minSmoothness: minSmoothness);

            var graph = SceneRenderGraph;
            var historyDesc = new RenderGraphTextureDesc(
                Width: Math.Max(1, frameCtx.Width),
                Height: Math.Max(1, frameCtx.Height),
                Format: PreviewTextureFormat.Rgba16Float,
                Usage: PreviewTextureUsage.RenderTarget | PreviewTextureUsage.ShaderResource | PreviewTextureUsage.CopyDestination);
            var historyHandle = graph.GetOrCreatePersistentTexture("SsrTemporalHistory", historyDesc, out bool recreated);
            var historyGpu = graph.ResolveTexture(historyHandle);

            var prevDepthDesc = new RenderGraphTextureDesc(
                Width: Math.Max(1, frameCtx.Width),
                Height: Math.Max(1, frameCtx.Height),
                Format: PreviewTextureFormat.Depth32Float,
                Usage: PreviewTextureUsage.ShaderResource | PreviewTextureUsage.CopyDestination,
                IncludeStencil: _depthTargetHasStencil);
            var prevDepthHandle = graph.GetOrCreatePersistentTexture("SsrTemporalPrevDepth", prevDepthDesc, out bool prevDepthRecreated);
            var prevDepthGpu = graph.ResolveTexture(prevDepthHandle);

            var cam = _motionTracker.ActiveCamera;
            bool hasTemporalHistory = _ssrHistoryValid && !recreated && !prevDepthRecreated && !cam.WasCutThisFrame;
            float screenMotionPixels = 0f;
            if (hasTemporalHistory)
            {
                float nearView = MathF.Max(frameCtx.Near, 1e-4f);
                float farView = MathF.Max(frameCtx.Far, nearView + 1e-3f);
                float midView = MathF.Sqrt(nearView * farView);
                ReadOnlySpan<float> sampleViewDepths = [nearView, midView, farView];
                ReadOnlySpan<Vec2> sampleNdcs =
                [
                    new(-1f, -1f),
                    new(1f, -1f),
                    new(-1f, 1f),
                    new(1f, 1f),
                    Vec2.Zero
                ];
                for (int d = 0; d < sampleViewDepths.Length; d++)
                {
                    var clipDepth = Vec4.Transform(new Vec4(0f, 0f, -sampleViewDepths[d], 1f), frameCtx.UnjitteredProjection);
                    if (!float.IsFinite(clipDepth.W) || MathF.Abs(clipDepth.W) <= 1e-6f)
                    {
                        continue;
                    }
                    float ndcZ = clipDepth.Z / clipDepth.W;
                    if (!float.IsFinite(ndcZ))
                    {
                        continue;
                    }
                    for (int i = 0; i < sampleNdcs.Length; i++)
                    {
                        var refNdc = sampleNdcs[i];
                        var refClip = Vec4.Transform(new Vec4(refNdc.X, refNdc.Y, ndcZ, 1f), frameCtx.InvUnjitteredViewProj);
                        if (!float.IsFinite(refClip.W) || MathF.Abs(refClip.W) <= 1e-6f)
                            continue;
                        var refWorld = new Vec3(refClip.X, refClip.Y, refClip.Z) / refClip.W;
                        var prevClip = Vec4.Transform(new Vec4(refWorld, 1f), cam.PreviousNonJitteredViewProj);
                        if (!float.IsFinite(prevClip.W) || MathF.Abs(prevClip.W) <= 1e-6f)
                            continue;
                        float dx = (prevClip.X / prevClip.W - refNdc.X) * (frameCtx.Width * 0.5f);
                        float dy = (prevClip.Y / prevClip.W - refNdc.Y) * (frameCtx.Height * 0.5f);
                        float dist = MathF.Sqrt(dx * dx + dy * dy);
                        if (float.IsFinite(dist) && dist > screenMotionPixels)
                        {
                            screenMotionPixels = dist;
                        }
                    }
                }
            }
            float temporalSmoothness = hasSceneNormals ? Math.Clamp(minSmoothness, 0f, 1f) : resolvedSmoothness;
            float stabilityWeight = ScreenSpaceReflectionPreview.ComputeTemporalBlendWeight(
                hasTemporalHistory,
                cam.WasCutThisFrame,
                temporalSmoothness,
                screenMotionPixels);

            var hiZDesc = ScreenSpaceReflectionHiZDesc.Create(frameCtx.Width, frameCtx.Height, IsReversedZProjection(in frameCtx.RenderProjection));

            var inputs = new ScreenSpaceReflectionSceneInputs(
                NormalRoughnessTexture: hasSceneNormals ? normalRoughnessTex : EnsureHdrpBlack2D(),
                HasSceneNormalRoughness: hasSceneNormals,
                ResolvedDefaultSmoothness: hasSceneNormals ? 0f : resolvedSmoothness,
                UsedMaterialRoughness: hasSceneNormals || materialSmoothness.HasValue,
                HiZDepthTexture: _depthCopy.Image,
                HiZDesc: hiZDesc,
                TemporalHistoryTexture: historyGpu,
                HasTemporalHistory: hasTemporalHistory,
                TemporalStabilityWeight: stabilityWeight,
                PreviousViewProj: cam.PreviousViewProj,
                PrevDepthTexture: prevDepthGpu);
            LastSsrSceneInputs = inputs;
            return inputs;
        }

        private ReadOnlySpan<VolumetricLocalLightSample> CollectVolumetricLocalLights(SceneFrameContext frameCtx)
        {
            _volumetricLocalLightsScratch.Clear();
            var additional = frameCtx.SceneLighting?.AdditionalLights;
            if (additional is { Count: > 0 })
            {
                for (int i = 0; i < additional.Count; i++)
                {
                    var light = additional[i];
                    if (light is not { IsRealtimeContributor: true, Kind: LightType.Point or LightType.Spot }
                        || !float.IsFinite(light.Range) || light.Range <= 0f)
                    {
                        continue;
                    }

                    bool isSpot = light.Kind == LightType.Spot;
                    var posUnity = new Vec3(-light.DirectionOrPositionRH.X, light.DirectionOrPositionRH.Y, light.DirectionOrPositionRH.Z);
                    var dirUnity = new Vec3(-light.DirectionRH.X, light.DirectionRH.Y, light.DirectionRH.Z);
                    if (isSpot && (!(dirUnity.LengthSquared() > 0f) || !float.IsFinite(light.SpotAngle) || light.SpotAngle <= 0f))
                        continue;
                    dirUnity = isSpot ? Vec3.Normalize(dirUnity) : Vec3.Zero;
                    float halfOuter = isSpot ? light.SpotAngle * 0.5f : 0f;
                    float halfInner = isSpot ? Math.Clamp(light.InnerSpotAngle * 0.5f, 0f, halfOuter) : 0f;
                    float outerCos = MathF.Cos(halfOuter * (MathF.PI / 180f));
                    float innerCos = MathF.Cos(halfInner * (MathF.PI / 180f));

                    _volumetricLocalLightsScratch.Add(new VolumetricLocalLightSample(
                        PositionWorld: posUnity,
                        ColorLinear: light.EffectiveColorLinear * light.Intensity,
                        Range: light.Range,
                        IsSpot: isSpot,
                        SpotDirection: dirUnity,
                        SpotInnerCos: innerCos,
                        SpotOuterCos: outerCos,
                        ShadowAttenuation: 1f));
                }
            }
            LastVolumetricLocalLightCount = _volumetricLocalLightsScratch.Count;
            return CollectionsMarshal.AsSpan(_volumetricLocalLightsScratch);
        }

        private GpuTextureHandle EnsureVolumetricFroxelHistoryTexture(out bool historyValid)
        {
            var graph = SceneRenderGraph;
            var desc = new RenderGraphTextureDesc(
                Width: VolumetricFogGridW,
                Height: VolumetricFogGridH,
                Format: PreviewTextureFormat.Rgba16Float,
                Usage: PreviewTextureUsage.ShaderResource | PreviewTextureUsage.UnorderedAccess | PreviewTextureUsage.CopyDestination,
                MipLevels: 1,
                ArraySize: 1,
                Dimension: ShaderPreviewTextureDimension.Texture3D,
                Depth: VolumetricFogGridD);
            var handle = graph.GetOrCreatePersistentTexture("VolumetricFroxelHistory3D", desc, out bool recreated);
            historyValid = _volumetricFroxelHistoryValid && !recreated && !_motionTracker.ActiveCamera.WasCutThisFrame;
            LastVolumetricUsedTemporalHistory = historyValid;
            return graph.ResolveTexture(handle);
        }

        private void UpdateHasUnconvergedTemporalState(SceneFrameContext frameCtx)
        {
            if (_enableCameraTaaJitter)
            {
                var cam = _motionTracker.ActiveCamera;
                if (_cameraTaaStates.TryGetValue(cam.CameraId, out var taa)
                    && taa.HasHistory
                    && taa.ConvergedFrames < Math.Max(1, taa.SampleCount))
                {
                    HasUnconvergedTemporalState = true;
                    return;
                }
            }

            if (frameCtx.HdrpAutoExposureActive
                && !frameCtx.HdrpAutoExposureSnapImmediate
                && frameCtx.HdrpAutoExposureDeltaTime > 0f
                && frameCtx.HdrpVolumeState.Exposure.AdaptationMode != 0
                && _activeExposureHistory is { Valid: true } expHistory)
            {
                var exp = frameCtx.HdrpVolumeState.Exposure;
                float minSpeed = MathF.Max(0.05f, MathF.Min(
                    MathF.Max(0f, exp.AdaptationSpeedDarkToLight),
                    MathF.Max(0f, exp.AdaptationSpeedLightToDark)));
                if (MathF.Pow(2f, -minSpeed * expHistory.ElapsedAdaptationTime) > 1e-3f)
                {
                    HasUnconvergedTemporalState = true;
                    return;
                }
            }

            if (LastFrameVolumetricFogActive && !frameCtx.IsHdrpScene && !LastVolumetricUsedTemporalHistory)
            {
                HasUnconvergedTemporalState = true;
                return;
            }

            if (LastFrameSsrActive && !LastSsrSceneInputs.HasTemporalHistory)
            {
                HasUnconvergedTemporalState = true;
                return;
            }

            HasUnconvergedTemporalState = false;
        }

        private void DisposeTemporalAndEffectsResources()
        {
            HasUnconvergedTemporalState = false;
            _computeDispatchCoordinator?.EnsureAsyncComputeSynchronized();
            _computeDispatchCoordinator = null;
            _vulkanComputeSubmissionPlan = null;
            _sceneRenderGraph?.Dispose();
            _sceneRenderGraph = null;
            _cameraTaaStates.Clear();
            _cameraIds.Clear();
            _cameraViewportRects.Clear();
            _nextCameraId = 1;
            _volumetricLocalLightsScratch.Clear();
            _volumetricFroxelHistoryValid = false;
            _ssrHistoryValid = false;
            _activeHdrpWaterState = Scene3DHdrpWaterCameraState.Disabled;
        }
    }
}

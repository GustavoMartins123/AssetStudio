#nullable enable
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;
using AssetStudio;

namespace AssetStudio.Avalonia.Services.Scene3D;

using Matrix4x4 = System.Numerics.Matrix4x4;
using Quaternion = System.Numerics.Quaternion;
using Vector2 = System.Numerics.Vector2;
using Vector3 = System.Numerics.Vector3;
using Vector4 = System.Numerics.Vector4;

public readonly record struct TerrainWavingGrassSettings(
    Vector4 Tint,
    float Strength,
    float Amount,
    float Speed);

[StructLayout(LayoutKind.Sequential)]
public struct TerrainGrassVertex
{
    public Vector3 Position;
    public Vector3 Normal;
    public Vector4 Color;
    public Vector2 Uv0;
    public float WindWeight;
}

public sealed record TerrainTreePrototypeSubMesh(
    Mesh? Mesh,
    PPtr<Mesh>? MeshPtr,
    IReadOnlyList<PPtr<Material>> Materials,
    Matrix4x4 LocalTransform);

public sealed record TerrainTreePrototypeCollider(
    ColliderKind Kind,
    Vector3 LocalCenter,
    Vector3 LocalSize,
    float LocalRadius,
    float LocalHeight,
    byte Direction,
    bool IsTrigger,
    Matrix4x4 LocalTransform,
    PPtr<Mesh>? MeshPtr,
    ColliderMeshGeometry? MeshGeometry);

public sealed record TerrainTreePrototypeAssets(
    IReadOnlyList<TerrainTreePrototypeSubMesh> SubMeshes,
    IReadOnlyList<TerrainTreePrototypeCollider> Colliders);

public sealed record TerrainTreeInstanceTransform(
    Matrix4x4 WorldMatrix,
    Vector3 WorldPosition,
    float WidthScale,
    float HeightScale,
    float RotationRadians,
    Vector4 Color,
    Vector4 LightmapColor);

public sealed class TerrainTreeInstanceBatch
{
    public int PrototypeIndex { get; init; }
    public PPtr<GameObject>? Prefab { get; init; }
    public float BendFactor { get; init; }
    public int NavMeshLod { get; init; }
    public TerrainTreePrototypeAssets? Assets { get; init; }
    public IReadOnlyList<TerrainTreeInstanceTransform> Instances { get; init; } = Array.Empty<TerrainTreeInstanceTransform>();
}

public sealed class TerrainGrassCardBatch
{
    public int PrototypeIndex { get; init; }
    public PPtr<Texture2D>? Texture { get; init; }
    public int RenderMode { get; init; }
    public float LightmapFactor { get; init; }
    public TerrainWavingGrassSettings WavingGrass { get; init; }
    public TerrainGrassVertex[] Vertices { get; init; } = Array.Empty<TerrainGrassVertex>();
    public int[] Indices { get; init; } = Array.Empty<int>();
}

public readonly record struct TerrainDetailMeshInstance(
    Matrix4x4 WorldMatrix,
    Vector3 WorldPosition,
    Vector3 SurfaceNormal,
    Vector4 Color,
    float Width,
    float Height,
    float RotationRadians);

public sealed class TerrainDetailMeshBatch
{
    public int PrototypeIndex { get; init; }
    public PPtr<GameObject>? Prefab { get; init; }
    public int RenderMode { get; init; }
    public bool UseInstancing { get; init; }
    public float LightmapFactor { get; init; }
    public float Density { get; init; }
    public IReadOnlyList<TerrainDetailMeshInstance> Instances { get; init; } = Array.Empty<TerrainDetailMeshInstance>();
}

public sealed class TerrainFoliageBuildOptions
{
    public bool DrawTreesAndFoliage { get; init; } = true;
    public float DetailObjectDensity { get; init; } = 1f;
    public float DetailObjectDistance { get; init; }
    public float TreeDistance { get; init; }
    public Vector3? CameraWorldPosition { get; init; }
    public bool EnableLod { get; init; }
}

public sealed class Scene3DTerrainFoliageBatchSet
{
    public static readonly Scene3DTerrainFoliageBatchSet Empty = new();

    public IReadOnlyList<TerrainTreeInstanceBatch> TreeBatches { get; init; } = Array.Empty<TerrainTreeInstanceBatch>();
    public IReadOnlyList<IReadOnlyList<TerrainTreePrototypeCollider>> TreePrototypeColliders { get; init; } = Array.Empty<IReadOnlyList<TerrainTreePrototypeCollider>>();
    public IReadOnlyList<TerrainGrassCardBatch> GrassCardBatches { get; init; } = Array.Empty<TerrainGrassCardBatch>();
    public IReadOnlyList<TerrainDetailMeshBatch> DetailMeshBatches { get; init; } = Array.Empty<TerrainDetailMeshBatch>();
    public TerrainWavingGrassSettings WavingGrass { get; init; }
    public int SkippedHoleInstanceCount { get; init; }
}

/// <summary>
/// Builds GPU-ready tree instance batches, crossed grass billboard geometry, detail mesh
/// instance batches, and prototype collider descriptors from Unity TerrainData.
/// </summary>
public static class Scene3DTerrainFoliageBuilder
{
    public static Scene3DTerrainFoliageBatchSet BuildFoliage(
        TerrainData data,
        in Matrix4x4 terrainWorldMatrix,
        TerrainFoliageBuildOptions? options = null,
        Func<PPtr<GameObject>, TerrainTreePrototypeAssets?>? resolveTreePrototype = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(data);
        var opts = options ?? new TerrainFoliageBuildOptions();
        var db = data.m_DetailDatabase;
        var hm = data.m_Heightmap;

        var waving = db != null
            ? new TerrainWavingGrassSettings(
                new Vector4(db.WavingGrassTint.R, db.WavingGrassTint.G, db.WavingGrassTint.B, db.WavingGrassTint.A),
                SanitizeFinite(db.m_WavingGrassStrength, 0.5f),
                SanitizeFinite(db.m_WavingGrassAmount, 0.5f),
                SanitizeFinite(db.m_WavingGrassSpeed, 0.5f))
            : new TerrainWavingGrassSettings(new Vector4(0.7f, 0.6f, 0.5f, 0f), 0.5f, 0.5f, 0.5f);

        if (!opts.DrawTreesAndFoliage || db == null || hm == null || !hm.HasValidHeightmap)
        {
            return new Scene3DTerrainFoliageBatchSet { WavingGrass = waving };
        }

        int skippedHoles = 0;
        var treeBatches = BuildTreeBatches(data, in terrainWorldMatrix, opts, resolveTreePrototype, out var protoColliders, ref skippedHoles, cancellationToken);
        var (grassBatches, detailMeshBatches) = BuildDetailBatches(data, in terrainWorldMatrix, opts, ref skippedHoles, cancellationToken);

        return new Scene3DTerrainFoliageBatchSet
        {
            TreeBatches = treeBatches,
            TreePrototypeColliders = protoColliders,
            GrassCardBatches = grassBatches,
            DetailMeshBatches = detailMeshBatches,
            WavingGrass = waving,
            SkippedHoleInstanceCount = skippedHoles
        };
    }

    public static IReadOnlyList<TerrainTreePrototypeCollider> ExtractPrototypeColliders(GameObject? prefabRoot)
    {
        if (prefabRoot == null)
        {
            return Array.Empty<TerrainTreePrototypeCollider>();
        }

        var result = new List<TerrainTreePrototypeCollider>();
        var visited = new HashSet<GameObject>(ReferenceEqualityComparer.Instance);
        WalkPrototypeNodeForColliders(prefabRoot, Matrix4x4.Identity, isRoot: true, result, visited);
        return result;
    }

    public static TerrainTreePrototypeAssets? ResolvePrototypeAssets(PPtr<GameObject>? prefabPtr)
    {
        if (prefabPtr == null || prefabPtr.IsNull || !prefabPtr.TryGet(out var root) || root == null)
        {
            return null;
        }

        var subMeshes = new List<TerrainTreePrototypeSubMesh>();
        var colliders = new List<TerrainTreePrototypeCollider>();
        var visited = new HashSet<GameObject>(ReferenceEqualityComparer.Instance);
        WalkPrototypeNode(root, Matrix4x4.Identity, isRoot: true, subMeshes, colliders, visited);
        return new TerrainTreePrototypeAssets(subMeshes, colliders);
    }

    private static List<TerrainTreeInstanceBatch> BuildTreeBatches(
        TerrainData data,
        in Matrix4x4 terrainWorldMatrix,
        TerrainFoliageBuildOptions opts,
        Func<PPtr<GameObject>, TerrainTreePrototypeAssets?>? resolveTreePrototype,
        out List<IReadOnlyList<TerrainTreePrototypeCollider>> protoColliders,
        ref int skippedHoles,
        CancellationToken cancellationToken)
    {
        var db = data.m_DetailDatabase;
        var hm = data.m_Heightmap;
        var protos = db.m_TreePrototypes;
        var instances = db.m_TreeInstances;
        protoColliders = new List<IReadOnlyList<TerrainTreePrototypeCollider>>(protos.Count);
        if (protos.Count == 0 || instances.Count == 0)
        {
            for (int i = 0; i < protos.Count; i++)
            {
                protoColliders.Add(Array.Empty<TerrainTreePrototypeCollider>());
            }
            return new List<TerrainTreeInstanceBatch>();
        }

        var resolvedAssets = new TerrainTreePrototypeAssets?[protos.Count];
        var buckets = new List<TerrainTreeInstanceTransform>[protos.Count];
        for (int p = 0; p < protos.Count; p++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var prefab = protos[p].prefab;
            var assets = prefab != null && !prefab.IsNull
                ? (resolveTreePrototype != null ? resolveTreePrototype(prefab) : ResolvePrototypeAssets(prefab))
                : null;
            resolvedAssets[p] = assets;
            protoColliders.Add(assets?.Colliders ?? Array.Empty<TerrainTreePrototypeCollider>());
            buckets[p] = new List<TerrainTreeInstanceTransform>();
        }

        var size = hm.TerrainSize;
        bool useTreeDist = opts.EnableLod && opts.TreeDistance > 0f && opts.CameraWorldPosition.HasValue;
        float maxTreeDistSq = useTreeDist ? opts.TreeDistance * opts.TreeDistance : 0f;
        Vector3 camPos = opts.CameraWorldPosition ?? Vector3.Zero;

        for (int i = 0; i < instances.Count; i++)
        {
            if ((i & 1023) == 0) cancellationToken.ThrowIfCancellationRequested();
            var inst = instances[i];
            if ((uint)inst.index >= (uint)protos.Count)
            {
                continue;
            }

            if (IsNormalizedPointInHole(hm, inst.position.X, inst.position.Z, 0f))
            {
                skippedHoles++;
                continue;
            }

            float widthScale = float.IsFinite(inst.widthScale) && inst.widthScale > 0f ? inst.widthScale : 1f;
            float heightScale = float.IsFinite(inst.heightScale) && inst.heightScale > 0f ? inst.heightScale : 1f;
            float rotation = float.IsFinite(inst.rotation) ? inst.rotation : 0f;

            var localPos = new Vector3(
                -inst.position.X * size.X,
                inst.position.Y * size.Y,
                inst.position.Z * size.Z);
            var worldPos = Vector3.Transform(localPos, terrainWorldMatrix);
            if (useTreeDist && Vector3.DistanceSquared(worldPos, camPos) > maxTreeDistSq)
            {
                continue;
            }

            var instanceLocal = Matrix4x4.CreateScale(widthScale, heightScale, widthScale)
                * Matrix4x4.CreateRotationY(-rotation)
                * Matrix4x4.CreateTranslation(localPos);
            var worldMatrix = instanceLocal * terrainWorldMatrix;

            buckets[inst.index].Add(new TerrainTreeInstanceTransform(
                WorldMatrix: worldMatrix,
                WorldPosition: worldPos,
                WidthScale: widthScale,
                HeightScale: heightScale,
                RotationRadians: -rotation,
                Color: UnpackRgba32(inst.color),
                LightmapColor: UnpackRgba32(inst.lightmapColor)));
        }

        var result = new List<TerrainTreeInstanceBatch>(protos.Count);
        for (int p = 0; p < protos.Count; p++)
        {
            if (buckets[p].Count == 0) continue;
            result.Add(new TerrainTreeInstanceBatch
            {
                PrototypeIndex = p,
                Prefab = protos[p].prefab,
                BendFactor = protos[p].bendFactor,
                NavMeshLod = protos[p].navMeshLod,
                Assets = resolvedAssets[p],
                Instances = buckets[p]
            });
        }
        return result;
    }

    private static (List<TerrainGrassCardBatch> Grass, List<TerrainDetailMeshBatch> Meshes) BuildDetailBatches(
        TerrainData data,
        in Matrix4x4 terrainWorldMatrix,
        TerrainFoliageBuildOptions opts,
        ref int skippedHoles,
        CancellationToken cancellationToken)
    {
        var db = data.m_DetailDatabase;
        var hm = data.m_Heightmap;
        var protos = db.m_DetailPrototypes;
        var patches = db.m_Patches;

        var grassResult = new List<TerrainGrassCardBatch>();
        var meshResult = new List<TerrainDetailMeshBatch>();

        if (protos.Count == 0 || patches.Count == 0 || db.m_PatchCount <= 0 || db.m_PatchSamples <= 0)
        {
            return (grassResult, meshResult);
        }

        int patchCount = db.m_PatchCount;
        int patchSamples = db.m_PatchSamples;
        int totalRes = patchCount * patchSamples;
        var rawSize = hm.TerrainSize;
        var size = new Vector3(rawSize.X, rawSize.Y, rawSize.Z);
        float unit = TerrainMeshConverter.HeightUnit(hm);
        float densityMult = float.IsFinite(opts.DetailObjectDensity) ? Math.Clamp(opts.DetailObjectDensity, 0f, 1f) : 1f;
        if (densityMult <= 0f)
        {
            return (grassResult, meshResult);
        }

        bool isInstanceCountMode = db.m_DetailScatterMode == 1;
        bool useDetailDist = opts.EnableLod && opts.DetailObjectDistance > 0f && opts.CameraWorldPosition.HasValue;
        float maxDetailDistSq = useDetailDist ? opts.DetailObjectDistance * opts.DetailObjectDistance : 0f;
        Vector3 camPos = opts.CameraWorldPosition ?? Vector3.Zero;
        bool hasInvWorld = Matrix4x4.Invert(terrainWorldMatrix, out var invWorld);

        var waving = new TerrainWavingGrassSettings(
            new Vector4(db.WavingGrassTint.R, db.WavingGrassTint.G, db.WavingGrassTint.B, db.WavingGrassTint.A),
            SanitizeFinite(db.m_WavingGrassStrength, 0.5f),
            SanitizeFinite(db.m_WavingGrassAmount, 0.5f),
            SanitizeFinite(db.m_WavingGrassSpeed, 0.5f));

        var grassVerts = new List<TerrainGrassVertex>[protos.Count];
        var grassIndices = new List<int>[protos.Count];
        var detailMeshInstances = new List<TerrainDetailMeshInstance>[protos.Count];
        for (int p = 0; p < protos.Count; p++)
        {
            if (protos[p].usePrototypeMesh != 0)
            {
                detailMeshInstances[p] = new List<TerrainDetailMeshInstance>();
            }
            else
            {
                grassVerts[p] = new List<TerrainGrassVertex>();
                grassIndices[p] = new List<int>();
            }
        }

        long patchSamplesSq = (long)patchSamples * patchSamples;
        float invTotalRes = 1f / totalRes;
        float cellWidth = size.X * invTotalRes;
        float cellDepth = size.Z * invTotalRes;
        float cellArea = cellWidth * cellDepth;
        int maxPatches = (int)Math.Min((long)patches.Count, (long)patchCount * patchCount);

        for (int patchIdx = 0; patchIdx < maxPatches; patchIdx++)
        {
            if ((patchIdx & 63) == 0) cancellationToken.ThrowIfCancellationRequested();
            var patch = patches[patchIdx];
            if (patch == null || patch.layerIndices.Length == 0 || patch.numberOfObjects.Length == 0)
            {
                continue;
            }

            int pz = patchIdx / patchCount;
            int px = patchIdx - pz * patchCount;
            // Unity stores per-layer planes of patchSamples*patchSamples coverage bytes concatenated inside each patch.
            long layerStride = patchSamplesSq > 0 ? patchSamplesSq : 1L;

            if (patch.numberOfObjects.Length >= (long)patch.layerIndices.Length * layerStride)
            {
                int layerCount = patch.layerIndices.Length;
                int strideInt = (int)layerStride;
                for (int li = 0; li < layerCount; li++)
                {
                    int protoIdx = patch.layerIndices[li];
                    if ((uint)protoIdx >= (uint)protos.Count) continue;
                    var proto = protos[protoIdx];
                    int planeBase = li * strideInt;
                    for (int sz = 0; sz < patchSamples; sz++)
                    {
                        for (int sx = 0; sx < patchSamples; sx++)
                        {
                            byte rawDensity = patch.numberOfObjects[planeBase + sz * patchSamples + sx];
                            if (rawDensity == 0) continue;
                            EmitDetailCell(
                                hm, unit, size, proto, protoIdx,
                                px * patchSamples + sx, pz * patchSamples + sz,
                                invTotalRes, cellWidth, cellDepth, cellArea,
                                rawDensity, densityMult, isInstanceCountMode,
                                in terrainWorldMatrix, in invWorld, hasInvWorld,
                                useDetailDist, camPos, maxDetailDistSq,
                                grassVerts, grassIndices, detailMeshInstances,
                                ref skippedHoles);
                        }
                    }
                }
            }
            else
            {
                int sampleCount = Math.Min(patch.layerIndices.Length, patch.numberOfObjects.Length);
                int strideInt = (int)Math.Min(layerStride, int.MaxValue);
                for (int s = 0; s < sampleCount; s++)
                {
                    int protoIdx = patch.layerIndices[s];
                    byte rawDensity = patch.numberOfObjects[s];
                    if (rawDensity == 0 || (uint)protoIdx >= (uint)protos.Count) continue;
                    int cellLinear = s % strideInt;
                    int sz = cellLinear / patchSamples;
                    int sx = cellLinear - sz * patchSamples;
                    EmitDetailCell(
                        hm, unit, size, protos[protoIdx], protoIdx,
                        px * patchSamples + sx, pz * patchSamples + sz,
                        invTotalRes, cellWidth, cellDepth, cellArea,
                        rawDensity, densityMult, isInstanceCountMode,
                        in terrainWorldMatrix, in invWorld, hasInvWorld,
                        useDetailDist, camPos, maxDetailDistSq,
                        grassVerts, grassIndices, detailMeshInstances,
                        ref skippedHoles);
                }
            }
        }

        for (int p = 0; p < protos.Count; p++)
        {
            var proto = protos[p];
            if (proto.usePrototypeMesh != 0)
            {
                var list = detailMeshInstances[p];
                if (list.Count == 0) continue;
                meshResult.Add(new TerrainDetailMeshBatch
                {
                    PrototypeIndex = p,
                    Prefab = proto.prototype,
                    RenderMode = proto.renderMode,
                    UseInstancing = proto.useInstancing != 0,
                    LightmapFactor = proto.lightmapFactor,
                    Density = proto.density,
                    Instances = list
                });
            }
            else
            {
                var v = grassVerts[p];
                var idx = grassIndices[p];
                if (v.Count == 0 || idx.Count == 0) continue;
                grassResult.Add(new TerrainGrassCardBatch
                {
                    PrototypeIndex = p,
                    Texture = proto.prototypeTexture,
                    RenderMode = proto.renderMode,
                    LightmapFactor = proto.lightmapFactor,
                    WavingGrass = waving,
                    Vertices = v.ToArray(),
                    Indices = idx.ToArray()
                });
            }
        }

        return (grassResult, meshResult);
    }

    private static void EmitDetailCell(
        TerrainHeightmap hm,
        float heightUnit,
        Vector3 size,
        TerrainDetailPrototype proto,
        int protoIdx,
        int cellX,
        int cellZ,
        float invTotalRes,
        float cellWidth,
        float cellDepth,
        float cellArea,
        byte rawDensity,
        float densityMult,
        bool isInstanceCountMode,
        in Matrix4x4 terrainWorldMatrix,
        in Matrix4x4 invWorld,
        bool hasInvWorld,
        bool useDetailDist,
        Vector3 camPos,
        float maxDetailDistSq,
        List<TerrainGrassVertex>[] grassVerts,
        List<int>[] grassIndices,
        List<TerrainDetailMeshInstance>[] detailMeshInstances,
        ref int skippedHoles)
    {
        if (!float.IsFinite(proto.density) || proto.density <= 0f)
        {
            return;
        }
        float protoDensity = proto.density;
        int spawnCount;
        if (isInstanceCountMode)
        {
            spawnCount = Math.Max(0, (int)MathF.Round(rawDensity * densityMult));
        }
        else
        {
            float scaled = (rawDensity / 255f) * MathF.Max(1f, cellArea * protoDensity) * densityMult;
            spawnCount = Math.Max(0, (int)MathF.Round(scaled));
        }
        if (spawnCount <= 0)
        {
            return;
        }

        float minW = float.IsFinite(proto.minWidth) && proto.minWidth > 0f ? proto.minWidth : 1f;
        float maxW = float.IsFinite(proto.maxWidth) && proto.maxWidth >= minW ? proto.maxWidth : minW;
        float minH = float.IsFinite(proto.minHeight) && proto.minHeight > 0f ? proto.minHeight : 1f;
        float maxH = float.IsFinite(proto.maxHeight) && proto.maxHeight >= minH ? proto.maxHeight : minH;
        float jitter = float.IsFinite(proto.positionJitter) ? Math.Clamp(proto.positionJitter, 0f, 1f) : 0.5f;
        float alignToGround = float.IsFinite(proto.alignToGround) ? Math.Clamp(proto.alignToGround, 0f, 1f) : 0f;
        float holePadding = float.IsFinite(proto.holeEdgePadding) && proto.holeEdgePadding > 0f ? proto.holeEdgePadding : 0f;
        float noiseSpread = float.IsFinite(proto.noiseSpread) && proto.noiseSpread > 0f ? proto.noiseSpread : 0.1f;
        uint seedBase = HashCoords(cellX, cellZ, protoIdx, (int)MathF.Round(float.IsFinite(proto.noiseSeed) ? proto.noiseSeed : 0f));

        var healthy = new Vector4(proto.healthyColor.R, proto.healthyColor.G, proto.healthyColor.B, proto.healthyColor.A);
        var dry = new Vector4(proto.dryColor.R, proto.dryColor.G, proto.dryColor.B, proto.dryColor.A);

        for (int k = 0; k < spawnCount; k++)
        {
            uint rng = HashStep(seedBase ^ (uint)(k * 747796405));
            float ox = (NextUnitFloat(ref rng) - 0.5f) * jitter;
            float oz = (NextUnitFloat(ref rng) - 0.5f) * jitter;
            float u = Math.Clamp((cellX + 0.5f + ox) * invTotalRes, 0f, 1f);
            float v = Math.Clamp((cellZ + 0.5f + oz) * invTotalRes, 0f, 1f);

            if (IsNormalizedPointInHole(hm, u, v, holePadding))
            {
                skippedHoles++;
                continue;
            }

            SampleHeightAndNormalRh(hm, heightUnit, u, v, out float localY, out Vector3 localNormal);
            var localPos = new Vector3(-u * size.X, localY, v * size.Z);
            var worldPos = Vector3.Transform(localPos, terrainWorldMatrix);
            if (useDetailDist && Vector3.DistanceSquared(worldPos, camPos) > maxDetailDistSq)
            {
                continue;
            }

            Vector3 worldNormal = hasInvWorld
                ? TransformNormalInverseTranspose(localNormal, in invWorld)
                : localNormal;
            Vector3 up = Vector3.Lerp(Vector3.UnitY, worldNormal, alignToGround);
            up = up.LengthSquared() > 1e-8f ? Vector3.Normalize(up) : Vector3.UnitY;

            float width = minW + (maxW - minW) * NextUnitFloat(ref rng);
            float height = minH + (maxH - minH) * NextUnitFloat(ref rng);
            float yaw = NextUnitFloat(ref rng) * MathF.Tau;
            float noiseT = SmoothValueNoise(u * size.X * noiseSpread + proto.noiseSeed, v * size.Z * noiseSpread - proto.noiseSeed);
            Vector4 color = Vector4.Lerp(dry, healthy, noiseT);

            if (proto.usePrototypeMesh != 0)
            {
                Quaternion rot = CreateAlignRotation(up, yaw);
                var instanceLocal = Matrix4x4.CreateScale(width, height, width)
                    * Matrix4x4.CreateFromQuaternion(rot)
                    * Matrix4x4.CreateTranslation(localPos);
                detailMeshInstances[protoIdx].Add(new TerrainDetailMeshInstance(
                    WorldMatrix: instanceLocal * terrainWorldMatrix,
                    WorldPosition: worldPos,
                    SurfaceNormal: worldNormal,
                    Color: color,
                    Width: width,
                    Height: height,
                    RotationRadians: yaw));
            }
            else
            {
                AppendCrossedGrassCard(
                    grassVerts[protoIdx],
                    grassIndices[protoIdx],
                    worldPos,
                    up,
                    yaw,
                    width,
                    height,
                    color);
            }
        }
    }

    private static void AppendCrossedGrassCard(
        List<TerrainGrassVertex> vertices,
        List<int> indices,
        Vector3 worldPos,
        Vector3 up,
        float yaw,
        float width,
        float height,
        Vector4 color)
    {
        float halfW = width * 0.5f;
        Quaternion alignRot = CreateAlignRotation(up, yaw);
        Vector3 rightA = Vector3.Transform(Vector3.UnitX, alignRot);
        Vector3 rightB = Vector3.Transform(Vector3.UnitZ, alignRot);
        Vector3 normA = Vector3.Normalize(Vector3.Cross(up, rightA));
        Vector3 normB = Vector3.Normalize(Vector3.Cross(up, rightB));

        AppendQuad(vertices, indices, worldPos, rightA * halfW, up * height, normA, color);
        AppendQuad(vertices, indices, worldPos, rightB * halfW, up * height, normB, color);
    }

    private static void AppendQuad(
        List<TerrainGrassVertex> vertices,
        List<int> indices,
        Vector3 baseCenter,
        Vector3 halfRight,
        Vector3 fullUp,
        Vector3 normal,
        Vector4 color)
    {
        int baseIdx = vertices.Count;
        vertices.Add(new TerrainGrassVertex { Position = baseCenter - halfRight, Normal = normal, Color = color, Uv0 = new Vector2(0f, 0f), WindWeight = 0f });
        vertices.Add(new TerrainGrassVertex { Position = baseCenter + halfRight, Normal = normal, Color = color, Uv0 = new Vector2(1f, 0f), WindWeight = 0f });
        vertices.Add(new TerrainGrassVertex { Position = baseCenter + halfRight + fullUp, Normal = normal, Color = color, Uv0 = new Vector2(1f, 1f), WindWeight = 1f });
        vertices.Add(new TerrainGrassVertex { Position = baseCenter - halfRight + fullUp, Normal = normal, Color = color, Uv0 = new Vector2(0f, 1f), WindWeight = 1f });

        indices.Add(baseIdx);
        indices.Add(baseIdx + 1);
        indices.Add(baseIdx + 2);
        indices.Add(baseIdx);
        indices.Add(baseIdx + 2);
        indices.Add(baseIdx + 3);
    }

    private static void WalkPrototypeNode(
        GameObject go,
        in Matrix4x4 parentTransform,
        bool isRoot,
        List<TerrainTreePrototypeSubMesh> subMeshes,
        List<TerrainTreePrototypeCollider> colliders,
        HashSet<GameObject> visited)
    {
        if (!visited.Add(go))
        {
            return;
        }

        Matrix4x4 local = isRoot ? Matrix4x4.Identity : ComputeLocalTransformRh(go.m_Transform) * parentTransform;
        Mesh? mesh = null;
        PPtr<Mesh>? meshPtr = null;
        List<PPtr<Material>>? materials = null;

        if (go.m_Components != null)
        {
            for (int i = 0; i < go.m_Components.Length; i++)
            {
                var compPtr = go.m_Components[i];
                if (compPtr == null || compPtr.IsNull || !compPtr.TryGet(out var comp) || comp == null)
                {
                    continue;
                }

                switch (comp)
                {
                    case MeshFilter mf:
                        meshPtr = mf.m_Mesh;
                        if (mf.m_Mesh != null && !mf.m_Mesh.IsNull)
                        {
                            mf.m_Mesh.TryGet(out mesh);
                        }
                        break;
                    case MeshRenderer mr:
                        if (mr.m_Materials != null && mr.m_Materials.Length > 0)
                        {
                            materials = new List<PPtr<Material>>(mr.m_Materials);
                        }
                        break;
                    default:
                        TryAppendColliderComponent(comp, in local, colliders);
                        break;
                }
            }
        }

        if (mesh != null || (meshPtr != null && !meshPtr.IsNull))
        {
            subMeshes.Add(new TerrainTreePrototypeSubMesh(
                mesh,
                meshPtr,
                materials ?? (IReadOnlyList<PPtr<Material>>)Array.Empty<PPtr<Material>>(),
                local));
        }

        var tr = go.m_Transform;
        if (tr?.m_Children == null)
        {
            return;
        }

        for (int c = 0; c < tr.m_Children.Length; c++)
        {
            if (tr.m_Children[c].TryGet(out var childTr) && childTr?.m_GameObject != null
                && childTr.m_GameObject.TryGet(out var childGo) && childGo != null)
            {
                WalkPrototypeNode(childGo, in local, isRoot: false, subMeshes, colliders, visited);
            }
        }
    }

    private static void WalkPrototypeNodeForColliders(
        GameObject go,
        in Matrix4x4 parentTransform,
        bool isRoot,
        List<TerrainTreePrototypeCollider> colliders,
        HashSet<GameObject> visited)
    {
        if (!visited.Add(go))
        {
            return;
        }

        Matrix4x4 local = isRoot ? Matrix4x4.Identity : ComputeLocalTransformRh(go.m_Transform) * parentTransform;
        if (go.m_Components != null)
        {
            for (int i = 0; i < go.m_Components.Length; i++)
            {
                var compPtr = go.m_Components[i];
                if (compPtr != null && !compPtr.IsNull && compPtr.TryGet(out var comp) && comp != null)
                {
                    TryAppendColliderComponent(comp, in local, colliders);
                }
            }
        }

        var tr = go.m_Transform;
        if (tr?.m_Children == null)
        {
            return;
        }

        for (int c = 0; c < tr.m_Children.Length; c++)
        {
            if (tr.m_Children[c].TryGet(out var childTr) && childTr?.m_GameObject != null
                && childTr.m_GameObject.TryGet(out var childGo) && childGo != null)
            {
                WalkPrototypeNodeForColliders(childGo, in local, isRoot: false, colliders, visited);
            }
        }
    }

    private static void TryAppendColliderComponent(
        AssetStudio.Object comp,
        in Matrix4x4 localTransform,
        List<TerrainTreePrototypeCollider> colliders)
    {
        if (comp.type is not (ClassIDType.BoxCollider or ClassIDType.SphereCollider or ClassIDType.CapsuleCollider or ClassIDType.MeshCollider))
        {
            return;
        }

        if (!ColliderMeshConverter.TryExtractColliderProperties(comp, fieldProvider: null, out var props) || !props.Enabled)
        {
            return;
        }

        var centerRh = new Vector3(-props.Center.X, props.Center.Y, props.Center.Z);
        PPtr<Mesh>? meshPtr = props.Kind == ColliderKind.Mesh && props.MeshPathId != 0
            ? new PPtr<Mesh>(props.MeshFileId, props.MeshPathId, comp.assetsFile)
            : null;
        ColliderMeshGeometry? meshGeom = null;
        if (meshPtr != null)
        {
            meshGeom = ColliderMeshConverter.TryBuildColliderMesh(comp, $"TreeCollider_{comp.m_PathID}");
        }

        colliders.Add(new TerrainTreePrototypeCollider(
            Kind: props.Kind,
            LocalCenter: centerRh,
            LocalSize: new Vector3(props.Size.X, props.Size.Y, props.Size.Z),
            LocalRadius: props.Radius,
            LocalHeight: props.Height,
            Direction: (byte)Math.Clamp(props.Direction, 0, 2),
            IsTrigger: props.IsTrigger,
            LocalTransform: localTransform,
            MeshPtr: meshPtr,
            MeshGeometry: meshGeom));
    }

    private static Matrix4x4 ComputeLocalTransformRh(Transform? tr)
    {
        if (tr == null)
        {
            return Matrix4x4.Identity;
        }

        var p = tr.m_LocalPosition;
        var r = tr.m_LocalRotation;
        var s = tr.m_LocalScale;
        var q = new Quaternion(r.X, -r.Y, -r.Z, r.W);
        if (q.LengthSquared() < 1e-8f) q = Quaternion.Identity;
        else q = Quaternion.Normalize(q);

        return Matrix4x4.CreateScale(s.X, s.Y, s.Z)
            * Matrix4x4.CreateFromQuaternion(q)
            * Matrix4x4.CreateTranslation(-p.X, p.Y, p.Z);
    }

    internal static bool IsNormalizedPointInHole(TerrainHeightmap hm, float uNorm, float vNorm, float holeEdgePadding)
    {
        if (!float.IsFinite(uNorm) || !float.IsFinite(vNorm))
        {
            return false;
        }
        var holes = hm.m_Holes;
        int cellsX = hm.EffectiveWidth - 1;
        int cellsZ = hm.EffectiveHeight - 1;
        if (holes == null || cellsX <= 0 || cellsZ <= 0 || holes.Length < (long)cellsX * cellsZ)
        {
            return false;
        }

        int cx = Math.Clamp((int)(Math.Clamp(uNorm, 0f, 1f) * cellsX), 0, cellsX - 1);
        int cz = Math.Clamp((int)(Math.Clamp(vNorm, 0f, 1f) * cellsZ), 0, cellsZ - 1);
        if (holes[cz * cellsX + cx] == 0)
        {
            return true;
        }

        if (holeEdgePadding > 0f)
        {
            int padCells = (int)MathF.Ceiling(holeEdgePadding);
            int x0 = Math.Max(0, cx - padCells);
            int x1 = Math.Min(cellsX - 1, cx + padCells);
            int z0 = Math.Max(0, cz - padCells);
            int z1 = Math.Min(cellsZ - 1, cz + padCells);
            for (int z = z0; z <= z1; z++)
            {
                int row = z * cellsX;
                for (int x = x0; x <= x1; x++)
                {
                    if (holes[row + x] == 0) return true;
                }
            }
        }
        return false;
    }

    private static void SampleHeightAndNormalRh(
        TerrainHeightmap hm,
        float heightUnit,
        float uNorm,
        float vNorm,
        out float heightY,
        out Vector3 normalRh)
    {
        int w = hm.EffectiveWidth;
        int h = hm.EffectiveHeight;
        int cellsX = w - 1;
        int cellsZ = h - 1;
        float fx = Math.Clamp(uNorm, 0f, 1f) * cellsX;
        float fz = Math.Clamp(vNorm, 0f, 1f) * cellsZ;
        int gx = Math.Clamp((int)MathF.Floor(fx), 0, cellsX - 1);
        int gz = Math.Clamp((int)MathF.Floor(fz), 0, cellsZ - 1);
        float tx = fx - gx;
        float tz = fz - gz;

        var raw = hm.m_Heights;
        float h00 = Math.Max((short)0, raw[gz * w + gx]) * heightUnit;
        float h10 = Math.Max((short)0, raw[gz * w + gx + 1]) * heightUnit;
        float h01 = Math.Max((short)0, raw[(gz + 1) * w + gx]) * heightUnit;
        float h11 = Math.Max((short)0, raw[(gz + 1) * w + gx + 1]) * heightUnit;

        float dhdx;
        float dhdz;
        if (tx <= tz)
        {
            heightY = h00 + tz * (h01 - h00) + tx * (h11 - h01);
            dhdx = -(h11 - h01) / hm.m_Scale.X;
            dhdz = (h01 - h00) / hm.m_Scale.Z;
        }
        else
        {
            heightY = h00 + tx * (h10 - h00) + tz * (h11 - h10);
            dhdx = -(h10 - h00) / hm.m_Scale.X;
            dhdz = (h11 - h10) / hm.m_Scale.Z;
        }

        var n = new Vector3(-dhdx, 1f, -dhdz);
        float lenSq = n.LengthSquared();
        normalRh = lenSq > 1e-10f ? n / MathF.Sqrt(lenSq) : Vector3.UnitY;
    }

    private static Quaternion CreateAlignRotation(Vector3 up, float yaw)
    {
        Quaternion tilt = Quaternion.Identity;
        float dot = Math.Clamp(Vector3.Dot(Vector3.UnitY, up), -1f, 1f);
        if (dot < 0.9999f)
        {
            if (dot <= -0.9999f)
            {
                tilt = Quaternion.CreateFromAxisAngle(Vector3.UnitX, MathF.PI);
            }
            else
            {
                var axis = Vector3.Normalize(Vector3.Cross(Vector3.UnitY, up));
                tilt = Quaternion.CreateFromAxisAngle(axis, MathF.Acos(dot));
            }
        }
        return Quaternion.Normalize(tilt * Quaternion.CreateFromAxisAngle(Vector3.UnitY, yaw));
    }

    private static Vector4 UnpackRgba32(uint packed)
    {
        if (packed == 0) return Vector4.One;
        const float inv = 1f / 255f;
        return new Vector4(
            (packed & 0xFFu) * inv,
            ((packed >> 8) & 0xFFu) * inv,
            ((packed >> 16) & 0xFFu) * inv,
            ((packed >> 24) & 0xFFu) * inv);
    }

    private static uint HashCoords(int x, int z, int layer, int seed)
    {
        unchecked
        {
            uint h = 2166136261u;
            h = (h ^ (uint)x) * 16777619u;
            h = (h ^ (uint)z) * 16777619u;
            h = (h ^ (uint)layer) * 16777619u;
            h = (h ^ (uint)seed) * 16777619u;
            return h == 0u ? 1u : h;
        }
    }

    private static uint HashStep(uint state)
    {
        unchecked
        {
            state ^= state << 13;
            state ^= state >> 17;
            state ^= state << 5;
            return state == 0u ? 0x9E3779B9u : state;
        }
    }

    private static float NextUnitFloat(ref uint state)
    {
        state = HashStep(state);
        return (state & 0x00FFFFFFu) * (1f / 16777216f);
    }

    private static float SmoothValueNoise(float x, float z)
    {
        int ix = (int)MathF.Floor(x);
        int iz = (int)MathF.Floor(z);
        float fx = x - ix;
        float fz = z - iz;
        float ux = fx * fx * (3f - 2f * fx);
        float uz = fz * fz * (3f - 2f * fz);
        float n00 = Hash2D(ix, iz);
        float n10 = Hash2D(ix + 1, iz);
        float n01 = Hash2D(ix, iz + 1);
        float n11 = Hash2D(ix + 1, iz + 1);
        float nx0 = n00 + (n10 - n00) * ux;
        float nx1 = n01 + (n11 - n01) * ux;
        return nx0 + (nx1 - nx0) * uz;
    }

    private static float Hash2D(int x, int z)
    {
        uint h = HashStep(HashCoords(x, z, 17, 131));
        return (h & 0x00FFFFFFu) * (1f / 16777216f);
    }

    private static float SanitizeFinite(float value, float fallback) =>
        float.IsFinite(value) ? value : fallback;

    private static Vector3 TransformNormalInverseTranspose(Vector3 localNormal, in Matrix4x4 invWorld)
    {
        var n = new Vector3(
            localNormal.X * invWorld.M11 + localNormal.Y * invWorld.M12 + localNormal.Z * invWorld.M13,
            localNormal.X * invWorld.M21 + localNormal.Y * invWorld.M22 + localNormal.Z * invWorld.M23,
            localNormal.X * invWorld.M31 + localNormal.Y * invWorld.M32 + localNormal.Z * invWorld.M33);
        float lenSq = n.LengthSquared();
        return lenSq > 1e-12f ? n / MathF.Sqrt(lenSq) : Vector3.UnitY;
    }
}

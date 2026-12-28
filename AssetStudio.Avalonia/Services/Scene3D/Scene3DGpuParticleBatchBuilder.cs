#nullable enable
using System;
using System.Buffers;
using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace AssetStudio.Avalonia.Services.Scene3D;

using Matrix4x4 = System.Numerics.Matrix4x4;
using Quaternion = System.Numerics.Quaternion;
using Vector2 = System.Numerics.Vector2;
using Vector3 = System.Numerics.Vector3;
using Vector4 = System.Numerics.Vector4;

[StructLayout(LayoutKind.Sequential)]
public struct Scene3DParticleGpuVertex
{
    public Vector3 Position;
    public Vector3 Normal;
    public Vector4 Color;
    public Vector2 Uv0;
    public Vector2 Uv1;
    public float FrameBlend;
    public float SoftInvFade;
    public float DistortionStr;
    public float LitWeight;
}

[StructLayout(LayoutKind.Sequential)]
public struct Scene3DParticleConstants
{
    public Matrix4x4 ViewProj;
    public Matrix4x4 View;
    public Matrix4x4 InvViewProj;
    public Vector4 CameraPosAndNear;
    public Vector4 ScreenSizeAndFar;
    public Vector4 DepthAndFeatureFlags;
    public Vector4 LightDirAndStrength;
    public Vector4 LightColorAndBlend;
    public Vector4 AmbientSkyAndBump;
    public Vector4 AmbientGroundAndMode;
    public Vector4 FogColorAndDensity;
}

public sealed class Scene3DGpuParticleBatch
{
    public int StartIndex { get; init; }
    public int IndexCount { get; init; }
    public ParticleBlendMode BlendMode { get; init; }
    public uint SortingLayerID { get; init; }
    public int SortingOrder { get; init; }
    public float SortingFudge { get; init; }
    public int RenderQueue { get; init; }
    public float CameraDistanceSquared { get; init; }
    public string? TextureKey { get; init; }
    public string? BumpTextureKey { get; init; }
    public bool HasSoftParticles { get; init; }
    public float SoftInvFade { get; init; }
    public bool HasDistortion { get; init; }
    public float DistortionStrength { get; init; }
    public float DistortionBlend { get; init; }
    public float BumpScale { get; init; }
    public bool IsLit { get; init; }
    public float NormalDirection { get; init; }
    public ParticleMaskInteraction MaskInteraction { get; init; }
    public bool DepthTestEnabled { get; init; } = true;
    public bool DepthWriteEnabled { get; init; }
}

public sealed class Scene3DGpuParticleBatchSet
{
    public List<Scene3DParticleGpuVertex> Vertices { get; } = new(1024);
    public List<int> Indices { get; } = new(1536);
    public List<Scene3DGpuParticleBatch> Batches { get; } = new(32);

    public void Clear()
    {
        Vertices.Clear();
        Indices.Clear();
        Batches.Clear();
    }
}

public sealed class Scene3DGpuParticleBatchBuilder
{
    private readonly struct SortEntry
    {
        public readonly int EmitterIndex;
        public readonly int ParticleIndex;
        public readonly uint SortingLayerID;
        public readonly int SortingOrder;
        public readonly int RenderQueue;
        public readonly float SortingFudge;
        public readonly float SortKey;
        public readonly float CameraDistSq;
        public readonly float Age;
        public readonly float ViewDepth;

        public SortEntry(
            int emitterIndex,
            int particleIndex,
            uint sortingLayerId,
            int sortingOrder,
            int renderQueue,
            float sortingFudge,
            float sortKey,
            float cameraDistSq,
            float age,
            float viewDepth)
        {
            EmitterIndex = emitterIndex;
            ParticleIndex = particleIndex;
            SortingLayerID = sortingLayerId;
            SortingOrder = sortingOrder;
            RenderQueue = renderQueue;
            SortingFudge = sortingFudge;
            SortKey = sortKey;
            CameraDistSq = cameraDistSq;
            Age = age;
            ViewDepth = viewDepth;
        }
    }

    private readonly struct BatchKey : IEquatable<BatchKey>
    {
        public readonly string? TextureKey;
        public readonly string? BumpTextureKey;
        public readonly ParticleBlendMode BlendMode;
        public readonly uint SortingLayerID;
        public readonly int SortingOrder;
        public readonly float SortingFudge;
        public readonly int RenderQueue;
        public readonly ParticleMaskInteraction MaskInteraction;
        public readonly bool HasSoftParticles;
        public readonly float SoftInvFade;
        public readonly bool HasDistortion;
        public readonly float DistortionStrength;
        public readonly float DistortionBlend;
        public readonly float BumpScale;
        public readonly bool IsLit;
        public readonly float NormalDirection;

        public BatchKey(
            string? textureKey,
            string? bumpTextureKey,
            ParticleBlendMode blendMode,
            uint sortingLayerId,
            int sortingOrder,
            float sortingFudge,
            int renderQueue,
            ParticleMaskInteraction maskInteraction,
            bool hasSoftParticles,
            float softInvFade,
            bool hasDistortion,
            float distortionStrength,
            float distortionBlend,
            float bumpScale,
            bool isLit,
            float normalDirection)
        {
            TextureKey = textureKey;
            BumpTextureKey = bumpTextureKey;
            BlendMode = blendMode;
            SortingLayerID = sortingLayerId;
            SortingOrder = sortingOrder;
            SortingFudge = sortingFudge;
            RenderQueue = renderQueue;
            MaskInteraction = maskInteraction;
            HasSoftParticles = hasSoftParticles;
            SoftInvFade = softInvFade;
            HasDistortion = hasDistortion;
            DistortionStrength = distortionStrength;
            DistortionBlend = distortionBlend;
            BumpScale = bumpScale;
            IsLit = isLit;
            NormalDirection = normalDirection;
        }

        public bool Equals(BatchKey other)
        {
            return string.Equals(TextureKey, other.TextureKey, StringComparison.Ordinal)
                && string.Equals(BumpTextureKey, other.BumpTextureKey, StringComparison.Ordinal)
                && BlendMode == other.BlendMode
                && SortingLayerID == other.SortingLayerID
                && SortingOrder == other.SortingOrder
                && MathF.Abs(SortingFudge - other.SortingFudge) <= 1e-6f
                && RenderQueue == other.RenderQueue
                && MaskInteraction == other.MaskInteraction
                && HasSoftParticles == other.HasSoftParticles
                && MathF.Abs(SoftInvFade - other.SoftInvFade) <= 1e-6f
                && HasDistortion == other.HasDistortion
                && MathF.Abs(DistortionStrength - other.DistortionStrength) <= 1e-6f
                && MathF.Abs(DistortionBlend - other.DistortionBlend) <= 1e-6f
                && MathF.Abs(BumpScale - other.BumpScale) <= 1e-6f
                && IsLit == other.IsLit
                && MathF.Abs(NormalDirection - other.NormalDirection) <= 1e-6f;
        }

        public override bool Equals(object? obj) => obj is BatchKey other && Equals(other);

        public override int GetHashCode()
        {
            var hc = new HashCode();
            hc.Add(TextureKey, StringComparer.Ordinal);
            hc.Add(BumpTextureKey, StringComparer.Ordinal);
            hc.Add((int)BlendMode);
            hc.Add(SortingLayerID);
            hc.Add(SortingOrder);
            hc.Add(RenderQueue);
            hc.Add((int)MaskInteraction);
            hc.Add(HasSoftParticles);
            hc.Add(HasDistortion);
            hc.Add(IsLit);
            return hc.ToHashCode();
        }
    }

    private readonly List<SortEntry> _sortEntries = new(512);
    private readonly List<SimulatedTrailVertex> _trailVertScratch = new(64);
    private readonly List<Vector4> _trailColorScratch = new(64);

    public static Scene3DParticleConstants BuildConstants(
        in Matrix4x4 view,
        in Matrix4x4 proj,
        Vector3 cameraPos,
        float nearPlane,
        float farPlane,
        int viewportWidth,
        int viewportHeight,
        bool reversedZ,
        bool softParticlesEnabled,
        bool distortionEnabled,
        float distortionStrength,
        float distortionBlend,
        float bumpScale,
        bool lightingEnabled,
        Vector3 dirToLight,
        Vector3 lightColorLinear,
        Vector3 ambientSkyLinear,
        Vector3 ambientGroundLinear,
        ParticleBlendMode blendMode,
        Vector3 fogColorLinear,
        float fogDensity)
    {
        var viewProj = view * proj;
        var invViewProj = Matrix4x4.Invert(viewProj, out var inv) ? inv : Matrix4x4.Identity;
        float w = MathF.Max(1f, viewportWidth);
        float h = MathF.Max(1f, viewportHeight);
        float modeFloat = blendMode switch
        {
            ParticleBlendMode.Additive => 1f,
            ParticleBlendMode.Multiply => 2f,
            ParticleBlendMode.PremultipliedAlpha => 3f,
            _ => 0f
        };

        return new Scene3DParticleConstants
        {
            ViewProj = viewProj,
            View = view,
            InvViewProj = invViewProj,
            CameraPosAndNear = new Vector4(cameraPos, MathF.Max(1e-4f, nearPlane)),
            ScreenSizeAndFar = new Vector4(w, h, 1f / w, MathF.Max(nearPlane + 1e-3f, farPlane)),
            DepthAndFeatureFlags = new Vector4(
                reversedZ ? 1f : 0f,
                softParticlesEnabled ? 1f : 0f,
                distortionEnabled ? 1f : 0f,
                lightingEnabled ? 1f : 0f),
            LightDirAndStrength = new Vector4(SafeNormalize(dirToLight, Vector3.UnitY), MathF.Max(0f, distortionStrength)),
            LightColorAndBlend = new Vector4(lightColorLinear, Math.Clamp(distortionBlend, 0f, 1f)),
            AmbientSkyAndBump = new Vector4(ambientSkyLinear, bumpScale),
            AmbientGroundAndMode = new Vector4(ambientGroundLinear, modeFloat),
            FogColorAndDensity = new Vector4(fogColorLinear, MathF.Max(0f, fogDensity))
        };
    }

    public void BuildBatches(
        ParticleSystemSimulator simulator,
        Vector3 camPos,
        Vector3 camRight,
        Vector3 camUp,
        Vector3 camForward,
        Scene3DGpuParticleBatchSet output,
        ParticleBlendMode blendOverride = ParticleBlendMode.Auto,
        IReadOnlyList<Scene3DTrailOrLineData>? extraTrailsAndLines = null,
        Vector3? camVelocity = null)
    {
        ArgumentNullException.ThrowIfNull(simulator);
        ArgumentNullException.ThrowIfNull(output);

        output.Clear();
        _sortEntries.Clear();

        var emitters = simulator.Document.Emitters;
        var cameraVel = camVelocity ?? Vector3.Zero;

        bool hasBatchOpen = false;
        BatchKey openKey = default;
        int openStartIndex = 0;
        float openDistSq = 0f;

        void FlushBatch()
        {
            if (!hasBatchOpen)
            {
                return;
            }
            int count = output.Indices.Count - openStartIndex;
            if (count > 0)
            {
                output.Batches.Add(new Scene3DGpuParticleBatch
                {
                    StartIndex = openStartIndex,
                    IndexCount = count,
                    BlendMode = openKey.BlendMode,
                    SortingLayerID = openKey.SortingLayerID,
                    SortingOrder = openKey.SortingOrder,
                    SortingFudge = openKey.SortingFudge,
                    RenderQueue = openKey.RenderQueue,
                    CameraDistanceSquared = openDistSq,
                    TextureKey = openKey.TextureKey,
                    BumpTextureKey = openKey.BumpTextureKey,
                    HasSoftParticles = openKey.HasSoftParticles,
                    SoftInvFade = openKey.SoftInvFade,
                    HasDistortion = openKey.HasDistortion,
                    DistortionStrength = openKey.DistortionStrength,
                    DistortionBlend = openKey.DistortionBlend,
                    BumpScale = openKey.BumpScale,
                    IsLit = openKey.IsLit,
                    NormalDirection = openKey.NormalDirection,
                    MaskInteraction = openKey.MaskInteraction,
                    DepthTestEnabled = true,
                    DepthWriteEnabled = false
                });
            }
            hasBatchOpen = false;
        }

        void BeginItem(in BatchKey key, float distSq)
        {
            if (hasBatchOpen && openKey.Equals(key))
            {
                if (distSq > openDistSq) openDistSq = distSq;
                return;
            }
            FlushBatch();
            openKey = key;
            openStartIndex = output.Indices.Count;
            openDistSq = distSq;
            hasBatchOpen = true;
        }

        for (int e = 0; e < emitters.Count; e++)
        {
            if (!simulator.IsEmitterEnabled(e))
            {
                continue;
            }
            var spec = emitters[e];
            if (spec.RenderMode == ParticleRenderMode.None)
            {
                continue;
            }
            var particles = simulator.GetEmitterParticles(e);
            for (int p = 0; p < particles.Length; p++)
            {
                ref readonly var part = ref particles[p];
                if (!part.Alive)
                {
                    continue;
                }
                var rel = part.Position - camPos;
                float distSq = rel.LengthSquared();
                float dist = MathF.Sqrt(distSq);
                float viewDepth = Vector3.Dot(rel, camForward);
                float sortKey = spec.SortMode switch
                {
                    ParticleSortMode.Depth => viewDepth + spec.SortingFudge,
                    ParticleSortMode.OldestInFront => -part.Age,
                    ParticleSortMode.YoungestInFront => part.Age,
                    _ => dist + spec.SortingFudge
                };
                _sortEntries.Add(new SortEntry(
                    e,
                    p,
                    spec.SortingLayerID,
                    spec.SortingOrder,
                    spec.RenderQueue,
                    spec.SortingFudge,
                    sortKey,
                    distSq,
                    part.Age,
                    viewDepth));
            }
        }

        _sortEntries.Sort(static (a, b) =>
        {
            int qCmp = a.RenderQueue.CompareTo(b.RenderQueue);
            if (qCmp != 0) return qCmp;
            int layerCmp = a.SortingLayerID.CompareTo(b.SortingLayerID);
            if (layerCmp != 0) return layerCmp;
            int orderCmp = a.SortingOrder.CompareTo(b.SortingOrder);
            if (orderCmp != 0) return orderCmp;
            return b.SortKey.CompareTo(a.SortKey);
        });

        for (int i = 0; i < _sortEntries.Count; i++)
        {
            var entry = _sortEntries[i];
            var spec = emitters[entry.EmitterIndex];
            var particles = simulator.GetEmitterParticles(entry.EmitterIndex);
            ref readonly var part = ref particles[entry.ParticleIndex];

            var effectiveBlend = blendOverride == ParticleBlendMode.Auto ? spec.DetectedBlendMode : blendOverride;
            var color = part.CurrentColor * spec.MaterialTint;
            float softInvFade = spec.SoftParticlesEnabled ? MathF.Max(0f, spec.SoftParticleInvFade) : 0f;
            float distortionStr = spec.DistortionEnabled ? MathF.Max(0f, spec.DistortionStrength) : 0f;
            float litWeight = spec.IsLitMaterial ? 1f : 0f;

            string? texKey = spec.TextureKey;
            float frameBlend = part.FrameBlend;
            var uv0Rect = ComputeTileUvRect(spec, part.CurrentTileIndex, part.UvRand, out var spriteTex0);
            var uv1Rect = ComputeTileUvRect(spec, part.NextTileIndex, part.UvRand, out var spriteTex1);
            bool isSpritesMode = spec.TextureSheetAnimation.Enabled
                && spec.TextureSheetAnimation.Mode == ParticleUvMode.Sprites
                && spec.TextureSheetAnimation.Sprites.Count > 0;
            if (isSpritesMode)
            {
                bool hasTex0 = !string.IsNullOrEmpty(spriteTex0);
                bool hasTex1 = !string.IsNullOrEmpty(spriteTex1);
                bool sameAtlas = hasTex0 && hasTex1 && string.Equals(spriteTex0, spriteTex1, StringComparison.Ordinal);
                if (!sameAtlas)
                {
                    if (frameBlend >= 0.5f && hasTex1)
                    {
                        texKey = spriteTex1;
                        uv0Rect = uv1Rect;
                    }
                    else if (hasTex0)
                    {
                        texKey = spriteTex0;
                        uv1Rect = uv0Rect;
                    }
                    else if (hasTex1)
                    {
                        texKey = spriteTex1;
                        uv0Rect = uv1Rect;
                    }
                    else
                    {
                        uv1Rect = uv0Rect;
                    }
                    frameBlend = 0f;
                }
                else
                {
                    texKey = spriteTex0;
                }
            }
            else if (!string.IsNullOrEmpty(spriteTex0))
            {
                texKey = spriteTex0;
            }

            var batchKey = new BatchKey(
                texKey,
                spec.BumpTextureKey,
                effectiveBlend,
                spec.SortingLayerID,
                spec.SortingOrder,
                spec.SortingFudge,
                spec.RenderQueue,
                spec.MaskInteraction,
                spec.SoftParticlesEnabled,
                softInvFade,
                spec.DistortionEnabled,
                distortionStr,
                spec.DistortionBlend,
                spec.BumpScale,
                spec.IsLitMaterial,
                spec.NormalDirection);

            BeginItem(in batchKey, entry.CameraDistSq);

            if (spec.RenderMode == ParticleRenderMode.Mesh)
            {
                var mesh = ResolveParticleMesh(spec, part.MeshIndex);
                if (mesh != null)
                {
                    AppendMeshParticle(spec, mesh, in part, color, uv0Rect, uv1Rect, frameBlend, softInvFade, distortionStr, litWeight, output);
                    continue;
                }
            }

            ComputeQuadBasis(
                spec,
                in part,
                camPos,
                camRight,
                camUp,
                camForward,
                cameraVel,
                out var basisRight,
                out var basisUp,
                out var faceNormal,
                out float width,
                out float height);

            float flipX = spec.Flip.X >= 0.5f ? -1f : 1f;
            float flipY = spec.Flip.Y >= 0.5f ? -1f : 1f;
            float hw = width * 0.5f;
            float hh = height * 0.5f;
            var center = part.Position
                - basisRight * (spec.Pivot.X * width * flipX)
                - basisUp * (spec.Pivot.Y * height * flipY);

            if (flipX < 0f)
            {
                uv0Rect = new Vector4(uv0Rect.Z, uv0Rect.Y, uv0Rect.X, uv0Rect.W);
                uv1Rect = new Vector4(uv1Rect.Z, uv1Rect.Y, uv1Rect.X, uv1Rect.W);
            }
            if (flipY < 0f)
            {
                uv0Rect = new Vector4(uv0Rect.X, uv0Rect.W, uv0Rect.Z, uv0Rect.Y);
                uv1Rect = new Vector4(uv1Rect.X, uv1Rect.W, uv1Rect.Z, uv1Rect.Y);
            }

            // Mirror UVs instead of negating basis so quad triangle winding stays front-facing.
            AppendSphericalQuad(
                center,
                basisRight * hw,
                basisUp * hh,
                faceNormal,
                Math.Clamp(spec.NormalDirection, 0f, 1f),
                color,
                uv0Rect,
                uv1Rect,
                frameBlend,
                softInvFade,
                distortionStr,
                litWeight,
                output);
        }

        // Particle trails (PerParticle + Ribbon)
        for (int e = 0; e < emitters.Count; e++)
        {
            if (!simulator.IsEmitterEnabled(e))
            {
                continue;
            }
            var spec = emitters[e];
            var trails = spec.Trails;
            if (!trails.Enabled)
            {
                continue;
            }
            int trailCap = simulator.GetEmitterTrailCapacity(e);
            if (trailCap <= 0)
            {
                continue;
            }

            var effectiveBlend = blendOverride != ParticleBlendMode.Auto
                ? blendOverride
                : (trails.HasTrailMaterial ? trails.TrailBlendMode : spec.DetectedBlendMode);
            var texKey = trails.HasTrailMaterial ? trails.TrailTextureKey : spec.TextureKey;
            var batchKey = new BatchKey(
                texKey,
                spec.BumpTextureKey,
                effectiveBlend,
                spec.SortingLayerID,
                spec.SortingOrder,
                spec.SortingFudge,
                spec.RenderQueue,
                spec.MaskInteraction,
                spec.SoftParticlesEnabled,
                spec.SoftParticlesEnabled ? MathF.Max(0f, spec.SoftParticleInvFade) : 0f,
                spec.DistortionEnabled,
                spec.DistortionEnabled ? MathF.Max(0f, spec.DistortionStrength) : 0f,
                spec.DistortionBlend,
                spec.BumpScale,
                trails.GenerateLightingData || spec.IsLitMaterial,
                spec.NormalDirection);

            var trailTint = trails.HasTrailMaterial ? trails.TrailMaterialTint : spec.MaterialTint;
            float uScale = trails.TextureScale.X * (trails.HasTrailMaterial ? trails.TrailTextureScale.X : 1f);
            if (!float.IsFinite(uScale) || MathF.Abs(uScale) <= 1e-6f) uScale = 1f;

            for (int t = 0; t < trailCap; t++)
            {
                int count = CopyTrailDynamic(simulator, e, t, _trailVertScratch, _trailColorScratch, out var meta);
                if (count < 2)
                {
                    continue;
                }

                float trailDistSq = (meta.LiveHeadPosition - camPos).LengthSquared();
                BeginItem(in batchKey, trailDistSq);
                AppendParticleTrailRibbon(
                    trails,
                    in meta,
                    _trailVertScratch,
                    _trailColorScratch,
                    camPos,
                    camForward,
                    uScale,
                    trailTint,
                    batchKey.SoftInvFade,
                    batchKey.DistortionStrength,
                    batchKey.IsLit ? 1f : 0f,
                    output);
            }
        }

        // Scene TrailRenderer and LineRenderer ribbons
        if (extraTrailsAndLines != null)
        {
            for (int i = 0; i < extraTrailsAndLines.Count; i++)
            {
                var line = extraTrailsAndLines[i];
                if (line == null || !line.Enabled || line.Positions.Length < 2)
                {
                    continue;
                }
                var effectiveBlend = blendOverride != ParticleBlendMode.Auto ? blendOverride : line.BlendMode;
                var key = new BatchKey(
                    line.TextureKey,
                    null,
                    effectiveBlend,
                    line.SortingLayerID,
                    line.SortingOrder,
                    0f,
                    line.RenderQueue,
                    line.MaskInteraction,
                    false,
                    0f,
                    false,
                    0f,
                    0.5f,
                    1f,
                    line.IsLitMaterial || line.GenerateLightingData,
                    1f);

                var firstPos = line.UseWorldSpace ? line.Positions[0] : Vector3.Transform(line.Positions[0], line.WorldMatrix);
                float distSq = (firstPos - camPos).LengthSquared();
                BeginItem(in key, distSq);
                Scene3DTrailAndLineExtractor.BuildRibbonGeometry(
                    line,
                    line.WorldMatrix,
                    camPos,
                    camForward,
                    output.Vertices,
                    output.Indices,
                    softInvFade: 0f,
                    distortionStrength: 0f,
                    litWeight: key.IsLit ? 1f : 0f);
            }
        }

        FlushBatch();
    }

    private static int CopyTrailDynamic(
        ParticleSystemSimulator simulator,
        int emitterIndex,
        int trailIndex,
        List<SimulatedTrailVertex> outVerts,
        List<Vector4> outColors,
        out SimulatedTrailMetadata meta)
    {
        outVerts.Clear();
        outColors.Clear();
        int cap = 64;
        while (true)
        {
            var vBuf = ArrayPool<SimulatedTrailVertex>.Shared.Rent(cap);
            var cBuf = ArrayPool<Vector4>.Shared.Rent(cap);
            try
            {
                int count = simulator.CopyTrailVerticesWithColors(
                    emitterIndex,
                    trailIndex,
                    vBuf.AsSpan(0, cap),
                    cBuf.AsSpan(0, cap),
                    out meta);
                if (count < cap)
                {
                    for (int i = 0; i < count; i++)
                    {
                        outVerts.Add(vBuf[i]);
                        outColors.Add(cBuf[i]);
                    }
                    return count;
                }
                cap *= 2;
            }
            finally
            {
                ArrayPool<SimulatedTrailVertex>.Shared.Return(vBuf);
                ArrayPool<Vector4>.Shared.Return(cBuf);
            }
        }
    }

    private static ParticleMeshWireframe? ResolveParticleMesh(ParticleEmitterSpec spec, int meshIndex)
    {
        if (spec.Meshes.Count > 0)
        {
            return spec.Meshes[Math.Clamp(meshIndex, 0, spec.Meshes.Count - 1)];
        }
        return spec.MeshPreview;
    }

    private static void ComputeQuadBasis(
        ParticleEmitterSpec spec,
        in SimulatedParticle part,
        Vector3 camPos,
        Vector3 camRight,
        Vector3 camUp,
        Vector3 camForward,
        Vector3 camVelocity,
        out Vector3 right,
        out Vector3 up,
        out Vector3 normal,
        out float width,
        out float height)
    {
        width = MathF.Abs(part.Size.X);
        height = MathF.Abs(part.Size.Y);

        switch (spec.RenderMode)
        {
            case ParticleRenderMode.HorizontalBillboard:
            {
                float c = MathF.Cos(part.RotationZRad);
                float s = MathF.Sin(part.RotationZRad);
                right = new Vector3(c, 0f, -s);
                up = new Vector3(s, 0f, c);
                normal = Vector3.UnitY;
                return;
            }

            case ParticleRenderMode.VerticalBillboard:
            {
                var flatFwd = SafeNormalize(new Vector3(camForward.X, 0f, camForward.Z), Vector3.UnitZ);
                right = SafeNormalize(Vector3.Cross(Vector3.UnitY, flatFwd), Vector3.UnitX);
                up = Vector3.UnitY;
                normal = -flatFwd;
                return;
            }

            case ParticleRenderMode.Stretch:
            {
                var vel = (part.EffectiveVelocity.LengthSquared() > 1e-10f ? part.EffectiveVelocity : part.Velocity)
                    + camVelocity * spec.CameraVelocityScale;
                var dir = SafeNormalize(vel, camUp);
                var toCam = SafeNormalize(camPos - part.Position, -camForward);
                if (spec.FreeformStretching)
                {
                    up = dir;
                    right = SafeNormalize(Vector3.Cross(toCam, up), camRight);
                    normal = SafeNormalize(Vector3.Cross(up, right), toCam);
                }
                else
                {
                    var projVel = vel - toCam * Vector3.Dot(vel, toCam);
                    up = spec.RotateWithStretchDirection ? SafeNormalize(projVel, camUp) : camUp;
                    right = SafeNormalize(Vector3.Cross(toCam, up), camRight);
                    normal = toCam;
                }
                float speed = vel.Length();
                height = MathF.Abs(part.Size.Y) * MathF.Abs(spec.LengthScale) + speed * MathF.Abs(spec.VelocityScale);
                if (height < 1e-4f) height = MathF.Abs(part.Size.Y);
                if (spec.LengthScale < 0f) up = -up;
                return;
            }

            default:
            {
                Quaternion rot = Quaternion.Identity;
                switch (spec.RenderAlignment)
                {
                    case ParticleRenderAlignment.World:
                        right = Vector3.UnitX;
                        up = Vector3.UnitY;
                        normal = Vector3.UnitZ;
                        break;
                    case ParticleRenderAlignment.Local:
                        Matrix4x4.Decompose(spec.WorldMatrix, out _, out var wRot, out _);
                        wRot = wRot.LengthSquared() > 1e-8f ? Quaternion.Normalize(wRot) : Quaternion.Identity;
                        right = Vector3.Transform(Vector3.UnitX, wRot);
                        up = Vector3.Transform(Vector3.UnitY, wRot);
                        normal = Vector3.Transform(Vector3.UnitZ, wRot);
                        break;
                    case ParticleRenderAlignment.Facing:
                        normal = SafeNormalize(camPos - part.Position, -camForward);
                        // Cross(normal, UnitY) matches Cross(UnitY, camForward) = camRight since normal ~= -camForward.
                        right = SafeNormalize(Vector3.Cross(normal, Vector3.UnitY), camRight);
                        up = SafeNormalize(Vector3.Cross(right, normal), camUp);
                        break;
                    case ParticleRenderAlignment.Velocity:
                        var vDir = SafeNormalize(part.EffectiveVelocity.LengthSquared() > 1e-10f ? part.EffectiveVelocity : part.Velocity, camForward);
                        normal = vDir;
                        right = SafeNormalize(Vector3.Cross(normal, Vector3.UnitY), camRight);
                        up = SafeNormalize(Vector3.Cross(right, normal), camUp);
                        break;
                    default:
                        right = camRight;
                        up = camUp;
                        normal = -camForward;
                        break;
                }

                if (spec.AllowRoll && MathF.Abs(part.RotationZRad) > 1e-5f)
                {
                    rot = Quaternion.CreateFromAxisAngle(normal, -part.RotationZRad);
                    right = Vector3.Transform(right, rot);
                    up = Vector3.Transform(up, rot);
                }
                return;
            }
        }
    }

    private static void AppendSphericalQuad(
        Vector3 center,
        Vector3 rightHalf,
        Vector3 upHalf,
        Vector3 faceNormal,
        float normalDirection,
        Vector4 color,
        Vector4 uv0Rect,
        Vector4 uv1Rect,
        float frameBlend,
        float softInvFade,
        float distortionStr,
        float litWeight,
        Scene3DGpuParticleBatchSet output)
    {
        int baseIdx = output.Vertices.Count;

        Vector3 p0 = center - rightHalf + upHalf;
        Vector3 p1 = center + rightHalf + upHalf;
        Vector3 p2 = center + rightHalf - upHalf;
        Vector3 p3 = center - rightHalf - upHalf;

        Vector3 n0 = BlendSphericalNormal(faceNormal, p0 - center, normalDirection);
        Vector3 n1 = BlendSphericalNormal(faceNormal, p1 - center, normalDirection);
        Vector3 n2 = BlendSphericalNormal(faceNormal, p2 - center, normalDirection);
        Vector3 n3 = BlendSphericalNormal(faceNormal, p3 - center, normalDirection);

        output.Vertices.Add(new Scene3DParticleGpuVertex { Position = p0, Normal = n0, Color = color, Uv0 = new Vector2(uv0Rect.X, uv0Rect.Y), Uv1 = new Vector2(uv1Rect.X, uv1Rect.Y), FrameBlend = frameBlend, SoftInvFade = softInvFade, DistortionStr = distortionStr, LitWeight = litWeight });
        output.Vertices.Add(new Scene3DParticleGpuVertex { Position = p1, Normal = n1, Color = color, Uv0 = new Vector2(uv0Rect.Z, uv0Rect.Y), Uv1 = new Vector2(uv1Rect.Z, uv1Rect.Y), FrameBlend = frameBlend, SoftInvFade = softInvFade, DistortionStr = distortionStr, LitWeight = litWeight });
        output.Vertices.Add(new Scene3DParticleGpuVertex { Position = p2, Normal = n2, Color = color, Uv0 = new Vector2(uv0Rect.Z, uv0Rect.W), Uv1 = new Vector2(uv1Rect.Z, uv1Rect.W), FrameBlend = frameBlend, SoftInvFade = softInvFade, DistortionStr = distortionStr, LitWeight = litWeight });
        output.Vertices.Add(new Scene3DParticleGpuVertex { Position = p3, Normal = n3, Color = color, Uv0 = new Vector2(uv0Rect.X, uv0Rect.W), Uv1 = new Vector2(uv1Rect.X, uv1Rect.W), FrameBlend = frameBlend, SoftInvFade = softInvFade, DistortionStr = distortionStr, LitWeight = litWeight });

        output.Indices.Add(baseIdx);
        output.Indices.Add(baseIdx + 1);
        output.Indices.Add(baseIdx + 2);
        output.Indices.Add(baseIdx);
        output.Indices.Add(baseIdx + 2);
        output.Indices.Add(baseIdx + 3);
    }

    private static void AppendMeshParticle(
        ParticleEmitterSpec spec,
        ParticleMeshWireframe mesh,
        in SimulatedParticle part,
        Vector4 color,
        Vector4 uv0Rect,
        Vector4 uv1Rect,
        float frameBlend,
        float softInvFade,
        float distortionStr,
        float litWeight,
        Scene3DGpuParticleBatchSet output)
    {
        var verts = mesh.Vertices;
        var tris = mesh.TriangleIndices;
        var uvs = mesh.UVs;
        if (verts.Length == 0 || tris.Length < 3)
        {
            return;
        }

        var localRot = spec.Rotation3D
            ? Quaternion.CreateFromYawPitchRoll(part.RotationYRad, part.RotationXRad, part.RotationZRad)
            : Quaternion.CreateFromAxisAngle(Vector3.UnitZ, part.RotationZRad);
        var rot = localRot;
        if (!spec.WorldSimulationSpace && Matrix4x4.Decompose(spec.WorldMatrix, out _, out var worldRot, out _) && worldRot.LengthSquared() > 1e-8f)
        {
            rot = Quaternion.Normalize(Quaternion.Multiply(Quaternion.Normalize(worldRot), localRot));
        }

        var scale = part.Size;
        int flipCount = 0;
        if (spec.Flip.X >= 0.5f) { scale.X = -scale.X; flipCount++; }
        if (spec.Flip.Y >= 0.5f) { scale.Y = -scale.Y; flipCount++; }
        if (spec.Flip.Z >= 0.5f) { scale.Z = -scale.Z; flipCount++; }
        bool oddFlip = (flipCount & 1) != 0;

        var model = Matrix4x4.CreateTranslation(-spec.Pivot)
            * Matrix4x4.CreateScale(scale)
            * Matrix4x4.CreateFromQuaternion(rot)
            * Matrix4x4.CreateTranslation(part.Position);
        var normalMatrix = Matrix4x4.Invert(model, out var invModel)
            ? Matrix4x4.Transpose(invModel)
            : Matrix4x4.CreateFromQuaternion(rot);

        var sourceNormals = mesh.Normals;
        Vector3[]? computedNormals = null;
        if (sourceNormals.Length != verts.Length)
        {
            computedNormals = new Vector3[verts.Length];
            for (int t = 0; t + 2 < tris.Length; t += 3)
            {
                int i0 = tris[t];
                int i1 = tris[t + 1];
                int i2 = tris[t + 2];
                if ((uint)i0 < (uint)verts.Length && (uint)i1 < (uint)verts.Length && (uint)i2 < (uint)verts.Length)
                {
                    var face = Vector3.Cross(verts[i1] - verts[i0], verts[i2] - verts[i0]);
                    computedNormals[i0] += face;
                    computedNormals[i1] += face;
                    computedNormals[i2] += face;
                }
            }
            sourceNormals = computedNormals;
        }

        int baseVertex = output.Vertices.Count;
        float uv0W = uv0Rect.Z - uv0Rect.X;
        float uv0H = uv0Rect.W - uv0Rect.Y;
        float uv1W = uv1Rect.Z - uv1Rect.X;
        float uv1H = uv1Rect.W - uv1Rect.Y;

        for (int i = 0; i < verts.Length; i++)
        {
            var wp = Vector3.Transform(verts[i], model);
            var localN = sourceNormals[i];
            var wn = SafeNormalize(Vector3.TransformNormal(localN, normalMatrix), Vector3.UnitY);
            var srcUv = i < uvs.Length ? uvs[i] : Vector2.Zero;
            float flippedV = 1f - srcUv.Y;
            output.Vertices.Add(new Scene3DParticleGpuVertex
            {
                Position = wp,
                Normal = wn,
                Color = color,
                Uv0 = new Vector2(uv0Rect.X + srcUv.X * uv0W, uv0Rect.Y + flippedV * uv0H),
                Uv1 = new Vector2(uv1Rect.X + srcUv.X * uv1W, uv1Rect.Y + flippedV * uv1H),
                FrameBlend = frameBlend,
                SoftInvFade = softInvFade,
                DistortionStr = distortionStr,
                LitWeight = litWeight
            });
        }

        if (oddFlip)
        {
            for (int i = 0; i + 2 < tris.Length; i += 3)
            {
                output.Indices.Add(baseVertex + tris[i]);
                output.Indices.Add(baseVertex + tris[i + 2]);
                output.Indices.Add(baseVertex + tris[i + 1]);
            }
        }
        else
        {
            for (int i = 0; i < tris.Length; i++)
            {
                output.Indices.Add(baseVertex + tris[i]);
            }
        }
    }

    private static void AppendParticleTrailRibbon(
        ParticleTrailModule trails,
        in SimulatedTrailMetadata meta,
        List<SimulatedTrailVertex> verts,
        List<Vector4> perVertexColors,
        Vector3 camPos,
        Vector3 camForward,
        float uScale,
        Vector4 trailTint,
        float softInvFade,
        float distortionStr,
        float litWeight,
        Scene3DGpuParticleBatchSet output)
    {
        int count = verts.Count;
        if (count < 2)
        {
            return;
        }

        float totalArc = 0f;
        var arcs = ArrayPool<float>.Shared.Rent(count);
        try
        {
            arcs[0] = 0f;
            for (int i = 1; i < count; i++)
            {
                totalArc += (verts[i].Position - verts[i - 1].Position).Length();
                arcs[i] = totalArc;
            }

            Vector4 baseLifeColor = trails.ColorOverLifetime.Evaluate(meta.ParticleLifeT, meta.TrailRand) * trailTint;
            int baseIdx = output.Vertices.Count;
            Vector3 prevSide = Vector3.UnitX;

            for (int k = 0; k < count; k++)
            {
                float progressHead = totalArc > 1e-5f ? arcs[k] / totalArc : k / (float)(count - 1);
                float trailT = Math.Clamp(1f - progressHead, 0f, 1f);

                Vector3 tangent = k == 0
                    ? verts[1].Position - verts[0].Position
                    : k == count - 1
                        ? verts[count - 1].Position - verts[count - 2].Position
                        : verts[k + 1].Position - verts[k - 1].Position;
                tangent = SafeNormalize(tangent, Vector3.UnitZ);

                var faceNormal = SafeNormalize(camPos - verts[k].Position, -camForward);
                var side = SafeNormalize(Vector3.Cross(faceNormal, tangent), prevSide);
                prevSide = side;

                float widthCurve = MathF.Max(0f, trails.WidthOverTrail.Evaluate(trailT, meta.TrailRand));
                float worldWidth = trails.SizeAffectsWidth ? MathF.Max(1e-4f, meta.ParticleSize) * widthCurve : widthCurve;
                float halfW = worldWidth * 0.5f;

                var vColor = baseLifeColor * trails.ColorOverTrail.Evaluate(trailT, meta.TrailRand);
                if (trails.InheritParticleColor)
                {
                    vColor *= trails.Mode == 1 && k < perVertexColors.Count ? perVertexColors[k] : meta.ParticleColor;
                }
                if (verts[k].Lifetime > 1e-4f)
                {
                    float vLifeT = verts[k].Age / verts[k].Lifetime;
                    if (vLifeT > 0.90f)
                    {
                        vColor.W *= Math.Clamp((1f - vLifeT) * 10f, 0f, 1f);
                    }
                }

                float uCoord = (trails.TextureMode == 1 || trails.TextureMode == 3)
                    ? (arcs[k] / MathF.Max(1e-4f, worldWidth)) * uScale
                    : trailT * uScale;

                output.Vertices.Add(new Scene3DParticleGpuVertex
                {
                    Position = verts[k].Position - side * halfW,
                    Normal = faceNormal,
                    Color = vColor,
                    Uv0 = new Vector2(uCoord, 0f),
                    Uv1 = new Vector2(uCoord, 0f),
                    FrameBlend = 0f,
                    SoftInvFade = softInvFade,
                    DistortionStr = distortionStr,
                    LitWeight = litWeight
                });
                output.Vertices.Add(new Scene3DParticleGpuVertex
                {
                    Position = verts[k].Position + side * halfW,
                    Normal = faceNormal,
                    Color = vColor,
                    Uv0 = new Vector2(uCoord, 1f),
                    Uv1 = new Vector2(uCoord, 1f),
                    FrameBlend = 0f,
                    SoftInvFade = softInvFade,
                    DistortionStr = distortionStr,
                    LitWeight = litWeight
                });

                if (k > 0)
                {
                    int prev = baseIdx + (k - 1) * 2;
                    int curr = baseIdx + k * 2;
                    output.Indices.Add(prev);
                    output.Indices.Add(prev + 1);
                    output.Indices.Add(curr);
                    output.Indices.Add(curr);
                    output.Indices.Add(prev + 1);
                    output.Indices.Add(curr + 1);
                }
            }
        }
        finally
        {
            ArrayPool<float>.Shared.Return(arcs);
        }
    }

    private static Vector4 ComputeTileUvRect(ParticleEmitterSpec spec, int tileIndex, float uvRand, out string? spriteTexKey)
    {
        spriteTexKey = null;
        Vector4 rect;
        var uv = spec.TextureSheetAnimation;
        if (uv.Enabled && uv.Mode == ParticleUvMode.Sprites && uv.Sprites.Count > 0)
        {
            int idx = Math.Abs(tileIndex) % uv.Sprites.Count;
            var spr = uv.Sprites[idx];
            spriteTexKey = spr.TextureKey;
            rect = spr.UvRect;
        }
        else if (uv.Enabled && (uv.TilesX > 1 || uv.TilesY > 1))
        {
            int tx = Math.Max(1, uv.TilesX);
            int ty = Math.Max(1, uv.TilesY);
            int total = tx * ty;
            int safe = Math.Abs(tileIndex) % total;
            int col = safe % tx;
            int row = safe / tx;
            rect = new Vector4(
                col / (float)tx,
                row / (float)ty,
                (col + 1) / (float)tx,
                (row + 1) / (float)ty);
        }
        else
        {
            rect = new Vector4(
                spec.TextureOffset.X,
                spec.TextureOffset.Y,
                spec.TextureOffset.X + spec.TextureScale.X,
                spec.TextureOffset.Y + spec.TextureScale.Y);
        }

        if (uv.Enabled && (uv.FlipU > 0f || uv.FlipV > 0f))
        {
            if (uv.FlipU > 0f && uvRand < uv.FlipU)
            {
                rect = new Vector4(rect.Z, rect.Y, rect.X, rect.W);
            }
            if (uv.FlipV > 0f && ((uvRand * 7.13f) % 1f) < uv.FlipV)
            {
                rect = new Vector4(rect.X, rect.W, rect.Z, rect.Y);
            }
        }

        return rect;
    }

    private static Vector3 BlendSphericalNormal(Vector3 faceNormal, Vector3 radialOffset, float normalDirection)
    {
        float dir = Math.Clamp(normalDirection, 0f, 1f);
        if (dir >= 0.999f)
        {
            return faceNormal;
        }
        var sph = SafeNormalize(radialOffset + faceNormal * 0.25f, faceNormal);
        return SafeNormalize(Vector3.Lerp(sph, faceNormal, dir), faceNormal);
    }

    private static Vector3 SafeNormalize(Vector3 v, Vector3 fallback)
    {
        float lenSq = v.LengthSquared();
        return float.IsFinite(lenSq) && lenSq > 1e-8f ? v / MathF.Sqrt(lenSq) : fallback;
    }
}

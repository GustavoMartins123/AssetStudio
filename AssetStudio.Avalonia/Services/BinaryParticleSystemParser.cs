#nullable enable
using System;
using System.Collections.Generic;
using AsObject = AssetStudio.Object;
using AsRenderer = AssetStudio.Renderer;
using NumVec2 = System.Numerics.Vector2;
using NumVec3 = System.Numerics.Vector3;
using NumVec4 = System.Numerics.Vector4;

namespace AssetStudio.Avalonia.Services;

/// <summary>
/// Version-aware binary readers for Unity <c>ParticleSystem</c> (ClassID 198) and
/// <c>ParticleSystemRenderer</c> (ClassID 199) objects when TypeTrees are stripped
/// (standard for standalone Built-in, URP, and HDRP player builds across Unity 5.3 - 6000.x).
/// </summary>
public static class BinaryParticleSystemParser
{
    public sealed class ParsedBinaryRenderer
    {
        public bool Enabled { get; init; } = true;
        public uint SortingLayerID { get; init; }
        public int SortingOrder { get; init; }
        public ParticleRenderMode RenderMode { get; init; } = ParticleRenderMode.Billboard;
        public ParticleMeshDistribution MeshDistribution { get; init; } = ParticleMeshDistribution.UniformRandom;
        public ParticleSortMode SortMode { get; init; } = ParticleSortMode.None;
        public ParticleRenderAlignment RenderAlignment { get; init; } = ParticleRenderAlignment.View;
        public ParticleMaskInteraction MaskInteraction { get; init; } = ParticleMaskInteraction.None;
        public float MinParticleSize { get; init; }
        public float MaxParticleSize { get; init; } = 0.5f;
        public float CameraVelocityScale { get; init; }
        public float VelocityScale { get; init; }
        public float LengthScale { get; init; } = 2f;
        public float SortingFudge { get; init; }
        public float NormalDirection { get; init; } = 1f;
        public float ShadowBias { get; init; }
        public NumVec3 Pivot { get; init; } = NumVec3.Zero;
        public NumVec3 Flip { get; init; } = NumVec3.Zero;
        public bool AllowRoll { get; init; } = true;
        public bool FreeformStretching { get; init; }
        public bool RotateWithStretchDirection { get; init; } = true;
        public NumVec4 MeshWeightings { get; init; } = NumVec4.One;
        public PPtr<GameObject>? OwnerGameObject { get; init; }
        public PPtr<Material>[] Materials { get; init; } = Array.Empty<PPtr<Material>>();
        public PPtr<Mesh>[] Meshes { get; init; } = Array.Empty<PPtr<Mesh>>();
    }

    public sealed class ParsedBinaryParticleSystem
    {
        public PPtr<GameObject>? OwnerGameObject { get; init; }
        public float Duration { get; init; } = 5f;
        public float SimulationSpeed { get; init; } = 1f;
        public bool Looping { get; init; } = true;
        public bool Prewarm { get; init; }
        public bool PlayOnAwake { get; init; } = true;
        public bool AutoRandomSeed { get; init; } = true;
        public uint RandomSeed { get; init; }
        public bool WorldSimulationSpace { get; init; }
        public int ScalingMode { get; init; }
        public ParticleMinMaxCurve StartDelay { get; init; } = ParticleMinMaxCurve.FromConstant(0f);

        // InitialModule
        public ParticleMinMaxCurve StartLifetime { get; init; } = ParticleMinMaxCurve.FromConstant(5f);
        public ParticleMinMaxCurve StartSpeed { get; init; } = ParticleMinMaxCurve.FromConstant(5f);
        public ParticleMinMaxGradient StartColor { get; init; } = ParticleMinMaxGradient.FromColor(NumVec4.One);
        public bool Size3D { get; init; }
        public ParticleMinMaxCurve StartSizeX { get; init; } = ParticleMinMaxCurve.FromConstant(1f);
        public ParticleMinMaxCurve StartSizeY { get; init; } = ParticleMinMaxCurve.FromConstant(1f);
        public ParticleMinMaxCurve StartSizeZ { get; init; } = ParticleMinMaxCurve.FromConstant(1f);
        public bool Rotation3D { get; init; }
        public ParticleMinMaxCurve StartRotationX { get; init; } = ParticleMinMaxCurve.FromConstant(0f);
        public ParticleMinMaxCurve StartRotationY { get; init; } = ParticleMinMaxCurve.FromConstant(0f);
        public ParticleMinMaxCurve StartRotationZ { get; init; } = ParticleMinMaxCurve.FromConstant(0f);
        public ParticleMinMaxCurve GravityModifier { get; init; } = ParticleMinMaxCurve.FromConstant(0f);
        public int MaxParticles { get; init; } = 1000;

        // ShapeModule
        public bool ShapeEnabled { get; init; } = true;
        public ParticleShapeType ShapeType { get; init; } = ParticleShapeType.Cone;
        public float Radius { get; init; } = 1f;
        public float RadiusThickness { get; init; } = 1f;
        public float AngleDegrees { get; init; } = 25f;
        public float Length { get; init; } = 5f;
        public float ArcDegrees { get; init; } = 360f;
        public float DonutRadius { get; init; } = 0.2f;
        public NumVec3 ShapePosition { get; init; } = NumVec3.Zero;
        public NumVec3 ShapeRotationDegrees { get; init; } = NumVec3.Zero;
        public NumVec3 ShapeScale { get; init; } = NumVec3.One;
        public NumVec3 BoxThickness { get; init; } = NumVec3.Zero;
        public float RandomDirectionAmount { get; init; }
        public float SphericalDirectionAmount { get; init; }
        public float RandomPositionAmount { get; init; }
        public PPtr<AsObject>? ShapeMeshPPtr { get; init; }
        public PPtr<AsObject>? ShapeMeshRendererPPtr { get; init; }
        public PPtr<AsObject>? ShapeSkinnedMeshRendererPPtr { get; init; }
        public PPtr<AsObject>? ShapeSpritePPtr { get; init; }
        public PPtr<AsObject>? ShapeSpriteRendererPPtr { get; init; }

        // EmissionModule
        public bool EmissionEnabled { get; init; } = true;
        public ParticleMinMaxCurve RateOverTime { get; init; } = ParticleMinMaxCurve.FromConstant(10f);
        public ParticleMinMaxCurve RateOverDistance { get; init; } = ParticleMinMaxCurve.FromConstant(0f);
        public IReadOnlyList<ParticleBurst> Bursts { get; init; } = Array.Empty<ParticleBurst>();

        // Lifetime modules
        public ParticleSizeModule SizeOverLifetime { get; init; } = new();
        public ParticleRotationModule RotationOverLifetime { get; init; } = new();
        public ParticleColorModule ColorOverLifetime { get; init; } = new();
        public ParticleUvModule TextureSheetAnimation { get; init; } = new();
        public PPtr<AsObject>[] UvSpritePPtrs { get; init; } = Array.Empty<PPtr<AsObject>>();
        public ParticleVelocityModule Velocity { get; init; } = new();
        public ParticleForceModule Force { get; init; } = new();
        public ParticleClampVelocityModule ClampVelocity { get; init; } = new();
        public ParticleNoiseModule Noise { get; init; } = new();
        public ParticleCollisionModule Collision { get; init; } = new();
        public PPtr<AsObject>[] CollisionPlanePPtrs { get; init; } = Array.Empty<PPtr<AsObject>>();
        public ParticleTriggerModule Trigger { get; init; } = new();
        public PPtr<AsObject>[] TriggerColliderPPtrs { get; init; } = Array.Empty<PPtr<AsObject>>();
        public ParticleLightsModule Lights { get; init; } = new();
        public ParticleTrailModule Trails { get; init; } = new();
        public ParticleSubModule SubEmitters { get; init; } = new();
    }

    private sealed class RendererBaseReader : AsRenderer
    {
        public RendererBaseReader(ObjectReader reader) : base(reader)
        {
        }
    }

    public static bool TryParseParticleSystemRenderer(AsObject rendererObj, out ParsedBinaryRenderer? parsed)
    {
        parsed = null;
        if (rendererObj?.reader == null || rendererObj.type != ClassIDType.ParticleSystemRenderer)
        {
            return false;
        }

        try
        {
            var sf = rendererObj.assetsFile;
            var fileReader = sf?.reader;
            var info = sf?.ObjectInfoDic != null
                && sf.ObjectInfoDic.TryGetValue(rendererObj.m_PathID, out var foundInfo)
                ? foundInfo
                : null;
            if (fileReader == null || info == null || sf == null)
            {
                return false;
            }

            using var cloned = fileReader.Clone();
            var reader = new ObjectReader(cloned, sf, info);
            reader.Reset();

            var baseRenderer = new RendererBaseReader(reader);
            long afterBasePos = reader.Position;
            var ver = reader.version;

            uint sortingLayerId = 0u;
            if (VersionAtLeast(ver, 4, 4))
            {
                long sortingLayerOffset = afterBasePos - (VersionAtLeast(ver, 6000, 3) ? 12L : 8L);
                if (sortingLayerOffset >= reader.byteStart && sortingLayerOffset + 4 <= afterBasePos)
                {
                    reader.Position = sortingLayerOffset;
                    sortingLayerId = reader.ReadUInt32();
                    reader.Position = afterBasePos;
                }
            }

            // Attempt canonical version layout first; for Unity 2022.2+, compare against the alternate
            // trail-streams layout when EOF is not reached cleanly.
            bool canonicalTrailStreams = VersionAtLeast(ver, 2022, 3);
            bool okCanonical = TryReadRendererTail(reader, baseRenderer, ver, sortingLayerId, canonicalTrailStreams, out var parsedCanonical, out long remCanonical);
            if (okCanonical && remCanonical == 0)
            {
                parsed = parsedCanonical;
                return true;
            }

            if (VersionAtLeast(ver, 2022, 2))
            {
                reader.Position = afterBasePos;
                bool okAlt = TryReadRendererTail(reader, baseRenderer, ver, sortingLayerId, !canonicalTrailStreams, out var parsedAlt, out long remAlt);
                if (okAlt && (!okCanonical || remAlt < remCanonical))
                {
                    parsed = parsedAlt;
                    return true;
                }
            }

            if (okCanonical)
            {
                parsed = parsedCanonical;
                return true;
            }

            // Partial fallback: preserve Renderer base materials & enabled state even if tail layout is unknown
            parsed = new ParsedBinaryRenderer
            {
                Enabled = baseRenderer.m_Enabled,
                SortingLayerID = sortingLayerId,
                SortingOrder = baseRenderer.m_SortingOrder,
                MaskInteraction = Enum.IsDefined(typeof(ParticleMaskInteraction), baseRenderer.m_MaskInteraction)
                    ? (ParticleMaskInteraction)baseRenderer.m_MaskInteraction
                    : ParticleMaskInteraction.None,
                OwnerGameObject = baseRenderer.m_GameObject,
                Materials = baseRenderer.m_Materials ?? Array.Empty<PPtr<Material>>()
            };
            return true;
        }
        catch
        {
            parsed = null;
            return false;
        }
    }

    private static bool TryReadRendererTail(
        ObjectReader reader,
        AsRenderer baseRenderer,
        int[] ver,
        uint sortingLayerId,
        bool use2022_3TrailStreams,
        out ParsedBinaryRenderer? parsed,
        out long remainingBytes)
    {
        parsed = null;
        remainingBytes = long.MaxValue;
        try
        {
            if (reader.RemainingBytes < 4)
            {
                return false;
            }

            ushort renderModeRaw = reader.ReadUInt16();
            byte meshDistRaw = 0;
            ushort sortModeRaw;
            if (VersionAtLeast(ver, 2021, 2))
            {
                meshDistRaw = reader.ReadByte();
                sortModeRaw = reader.ReadByte();
            }
            else
            {
                sortModeRaw = reader.ReadUInt16();
            }

            float minParticleSize = reader.ReadSingle();
            float maxParticleSize = reader.ReadSingle();
            float cameraVelocityScale = reader.ReadSingle();
            float velocityScale = reader.ReadSingle();
            float lengthScale = reader.ReadSingle();
            float sortingFudge = reader.ReadSingle();
            float normalDirection = reader.ReadSingle();
            float shadowBias = 0f;
            if (VersionAtLeast(ver, 2018, 3))
            {
                shadowBias = reader.ReadSingle();
            }

            int renderAlignmentRaw = 0;
            if (VersionAtLeast(ver, 5, 3))
            {
                renderAlignmentRaw = reader.ReadInt32();
            }

            NumVec3 pivot = NumVec3.Zero;
            if (VersionAtLeast(ver, 5, 3))
            {
                pivot = ReadVec3(reader);
            }
            NumVec3 flip = NumVec3.Zero;
            if (VersionAtLeast(ver, 2018, 3))
            {
                flip = ReadVec3(reader);
            }

            bool allowRoll = true;
            bool freeformStretching = false;
            bool rotateWithStretchDirection = true;

            if (use2022_3TrailStreams)
            {
                _ = reader.ReadBoolean(); // m_EnableGPUInstancing
                _ = reader.ReadBoolean(); // m_ApplyActiveColorSpace
                allowRoll = reader.ReadBoolean();
                freeformStretching = reader.ReadBoolean();
                rotateWithStretchDirection = reader.ReadBoolean();
                reader.AlignStream();
                _ = reader.ReadBoolean(); // m_UseCustomVertexStreams
                reader.AlignStream();
                if (!SkipByteVector(reader)) return false; // m_VertexStreams
                _ = reader.ReadBoolean(); // m_UseCustomTrailVertexStreams
                reader.AlignStream();
                if (!SkipByteVector(reader)) return false; // m_TrailVertexStreams
            }
            else if (VersionAtLeast(ver, 5, 5))
            {
                _ = reader.ReadBoolean(); // m_UseCustomVertexStreams
                if (VersionAtLeast(ver, 2018, 1))
                {
                    _ = reader.ReadBoolean(); // m_EnableGPUInstancing
                }
                if (VersionAtLeast(ver, 2018, 2))
                {
                    _ = reader.ReadBoolean(); // m_ApplyActiveColorSpace
                }
                if (VersionAtLeast(ver, 2018, 3))
                {
                    allowRoll = reader.ReadBoolean();
                }
                if (VersionAtLeast(ver, 2020, 1))
                {
                    freeformStretching = reader.ReadBoolean();
                    rotateWithStretchDirection = reader.ReadBoolean();
                }
                reader.AlignStream();

                if (VersionAtLeast(ver, 5, 6))
                {
                    if (!SkipByteVector(reader)) return false; // m_VertexStreams
                }
                else
                {
                    _ = reader.ReadInt32(); // m_VertexStreamMask (5.5)
                }
            }

            int ptrBytes = reader.m_Version < SerializedFileFormatVersion.Unknown_14 ? 8 : 12;
            var meshes = new List<PPtr<Mesh>>(4);
            for (int i = 0; i < 4; i++)
            {
                if (reader.RemainingBytes < ptrBytes)
                {
                    return false;
                }
                var m = new PPtr<Mesh>(reader);
                if (!m.IsNull)
                {
                    meshes.Add(m);
                }
            }

            NumVec4 meshWeightings = NumVec4.One;
            if (VersionAtLeast(ver, 2021, 2) && reader.RemainingBytes >= 16)
            {
                meshWeightings = new NumVec4(
                    SanitizeFinite(reader.ReadSingle(), 1f),
                    SanitizeFinite(reader.ReadSingle(), 1f),
                    SanitizeFinite(reader.ReadSingle(), 1f),
                    SanitizeFinite(reader.ReadSingle(), 1f));
            }

            int maskInteractionRaw = baseRenderer.m_MaskInteraction;
            if (VersionAtLeast(ver, 2017, 1) && !VersionAtLeast(ver, 6000, 3) && reader.RemainingBytes >= 4)
            {
                maskInteractionRaw = reader.ReadInt32();
            }

            if (reader.RemainingBytes < 0 || renderModeRaw > 6)
            {
                return false;
            }

            var renderMode = Enum.IsDefined(typeof(ParticleRenderMode), (int)renderModeRaw)
                ? (ParticleRenderMode)renderModeRaw
                : ParticleRenderMode.Billboard;
            var meshDistribution = Enum.IsDefined(typeof(ParticleMeshDistribution), (int)meshDistRaw)
                ? (ParticleMeshDistribution)meshDistRaw
                : ParticleMeshDistribution.UniformRandom;
            var sortMode = Enum.IsDefined(typeof(ParticleSortMode), (int)sortModeRaw)
                ? (ParticleSortMode)sortModeRaw
                : ParticleSortMode.None;
            var renderAlignment = Enum.IsDefined(typeof(ParticleRenderAlignment), renderAlignmentRaw)
                ? (ParticleRenderAlignment)renderAlignmentRaw
                : ParticleRenderAlignment.View;
            var maskInteraction = Enum.IsDefined(typeof(ParticleMaskInteraction), maskInteractionRaw)
                ? (ParticleMaskInteraction)maskInteractionRaw
                : ParticleMaskInteraction.None;

            remainingBytes = reader.RemainingBytes;
            parsed = new ParsedBinaryRenderer
            {
                Enabled = baseRenderer.m_Enabled,
                SortingLayerID = sortingLayerId,
                SortingOrder = baseRenderer.m_SortingOrder,
                RenderMode = renderMode,
                MeshDistribution = meshDistribution,
                SortMode = sortMode,
                RenderAlignment = renderAlignment,
                MaskInteraction = maskInteraction,
                MinParticleSize = MathF.Max(0f, SanitizeFinite(minParticleSize, 0f)),
                MaxParticleSize = MathF.Max(0f, SanitizeFinite(maxParticleSize, 0.5f)),
                CameraVelocityScale = SanitizeFinite(cameraVelocityScale, 0f),
                VelocityScale = SanitizeFinite(velocityScale, 0f),
                LengthScale = SanitizeFinite(lengthScale, 2f),
                SortingFudge = SanitizeFinite(sortingFudge, 0f),
                NormalDirection = Math.Clamp(SanitizeFinite(normalDirection, 1f), 0f, 1f),
                ShadowBias = SanitizeFinite(shadowBias, 0f),
                Pivot = SanitizeVec3(pivot),
                Flip = SanitizeVec3(flip),
                AllowRoll = allowRoll,
                FreeformStretching = freeformStretching,
                RotateWithStretchDirection = rotateWithStretchDirection,
                MeshWeightings = meshWeightings,
                OwnerGameObject = baseRenderer.m_GameObject,
                Materials = baseRenderer.m_Materials ?? Array.Empty<PPtr<Material>>(),
                Meshes = meshes.ToArray()
            };
            return true;
        }
        catch
        {
            parsed = null;
            return false;
        }
    }

    public static bool TryParseParticleSystem(AsObject psObj, out ParsedBinaryParticleSystem? parsed)
    {
        parsed = null;
        if (psObj?.reader == null || psObj.type != ClassIDType.ParticleSystem || psObj.assetsFile == null)
        {
            return false;
        }

        try
        {
            var sf = psObj.assetsFile;
            var fileReader = sf?.reader;
            var infoDic = sf?.ObjectInfoDic;
            if (sf == null || fileReader == null || infoDic == null || !infoDic.TryGetValue(psObj.m_PathID, out var info) || info == null)
            {
                return false;
            }

            using var cloned = fileReader.Clone();
            var reader = new ObjectReader(cloned, sf, info);
            reader.Reset();

            var ver = reader.version;
            if (!VersionAtLeast(ver, 5, 3))
            {
                return false;
            }

            // Component base: Editor platform has optional m_ObjectHideFlags, followed by m_GameObject PPtr
            if (reader.platform == BuildTarget.NoTarget)
            {
                _ = reader.ReadUInt32();
            }
            var ownerGo = new PPtr<GameObject>(reader);

            float lengthInSec = reader.ReadSingle();
            if (!float.IsFinite(lengthInSec) || lengthInSec <= 0f)
            {
                return false;
            }

            float simulationSpeed;
            bool looping;
            bool prewarm;
            bool playOnAwake;
            bool autoRandomSeed = true;
            ParticleMinMaxCurve startDelay;
            bool worldSimSpace;
            int scalingMode;
            uint randomSeed = 0u;

            if (!VersionAtLeast(ver, 5, 5))
            {
                // Unity 5.3 - 5.4 header layout
                startDelay = ReadMinMaxCurve(reader, ver);
                simulationSpeed = reader.ReadSingle();
                randomSeed = reader.ReadUInt32();
                looping = reader.ReadBoolean();
                prewarm = reader.ReadBoolean();
                playOnAwake = reader.ReadBoolean();
                bool moveWithTransform = reader.ReadBoolean();
                worldSimSpace = !moveWithTransform;
                scalingMode = reader.ReadInt32();
            }
            else
            {
                // Unity 5.5+ header layout
                simulationSpeed = reader.ReadSingle();
                if (VersionAtLeast(ver, 2017, 2))
                {
                    _ = reader.ReadInt32(); // stopAction
                }
                if (VersionAtLeast(ver, 2018, 3))
                {
                    _ = reader.ReadInt32(); // cullingMode
                    _ = reader.ReadInt32(); // ringBufferMode
                    _ = reader.ReadSingle(); // ringBufferLoopRange.x
                    _ = reader.ReadSingle(); // ringBufferLoopRange.y
                }
                if (VersionAtLeast(ver, 2021, 1))
                {
                    _ = reader.ReadInt32(); // emitterVelocityMode
                }

                looping = reader.ReadBoolean();
                prewarm = reader.ReadBoolean();
                playOnAwake = reader.ReadBoolean();
                if (VersionAtLeast(ver, 2017, 1))
                {
                    _ = reader.ReadBoolean(); // useUnscaledTime
                }
                autoRandomSeed = reader.ReadBoolean();
                if (VersionAtLeast(ver, 2017, 1) && !VersionAtLeast(ver, 2021, 1))
                {
                    _ = reader.ReadBoolean(); // useRigidbodyForVelocity (2017.1 - 2020.3)
                }
                reader.AlignStream();

                startDelay = ReadMinMaxCurve(reader, ver);
                reader.AlignStream();

                int moveWithTransformInt = reader.ReadInt32();
                reader.AlignStream();
                worldSimSpace = moveWithTransformInt == 0;

                _ = new PPtr<Transform>(reader); // moveWithCustomTransform
                scalingMode = reader.ReadInt32();
                randomSeed = reader.ReadUInt32();
            }

            if ((uint)scalingMode > 3u)
            {
                return false;
            }

            // 1. InitialModule
            _ = reader.ReadBoolean(); // enabled
            reader.AlignStream();
            var startLifetime = ReadMinMaxCurve(reader, ver);
            var startSpeed = ReadMinMaxCurve(reader, ver);
            var startColor = ReadMinMaxGradient(reader, ver);
            var startSizeX = ReadMinMaxCurve(reader, ver);
            ParticleMinMaxCurve startSizeY = startSizeX;
            ParticleMinMaxCurve startSizeZ = startSizeX;
            if (VersionAtLeast(ver, 5, 4))
            {
                startSizeY = ReadMinMaxCurve(reader, ver);
                startSizeZ = ReadMinMaxCurve(reader, ver);
            }
            var startRotX = ReadMinMaxCurve(reader, ver);
            var startRotY = ReadMinMaxCurve(reader, ver);
            var startRotZ = ReadMinMaxCurve(reader, ver);
            _ = reader.ReadSingle(); // randomizeRotationDirection

            ParticleMinMaxCurve gravityModifier;
            if (!VersionAtLeast(ver, 5, 5))
            {
                gravityModifier = ParticleMinMaxCurve.FromConstant(reader.ReadSingle());
            }
            else
            {
                gravityModifier = ParticleMinMaxCurve.FromConstant(0f);
            }

            if (VersionAtLeast(ver, 2022, 1))
            {
                _ = reader.ReadInt32(); // gravitySource
            }

            int maxNumParticles = reader.ReadInt32();
            if (maxNumParticles < 0)
            {
                return false;
            }

            if (VersionAtLeast(ver, 2021, 1))
            {
                _ = ReadVec3(reader); // customEmitterVelocity
            }

            bool size3D = VersionAtLeast(ver, 5, 4) && reader.ReadBoolean();
            bool rotation3D = reader.ReadBoolean();
            reader.AlignStream();

            if (VersionAtLeast(ver, 5, 5))
            {
                gravityModifier = ReadMinMaxCurve(reader, ver);
            }

            // 2. ShapeModule
            bool shapeEnabled = reader.ReadBoolean();
            reader.AlignStream();
            int shapeTypeRaw = reader.ReadInt32();
            if (shapeTypeRaw < 0 || shapeTypeRaw > 40)
            {
                return false;
            }
            var shapeType = Enum.IsDefined(typeof(ParticleShapeType), shapeTypeRaw)
                ? (ParticleShapeType)shapeTypeRaw
                : ParticleShapeType.Cone;

            float radius = 1f;
            float angle;
            float length;
            NumVec3 boxThickness = NumVec3.Zero;
            float radiusThickness = 1f;
            float donutRadius = 0.2f;
            NumVec3 shapePosition = NumVec3.Zero;
            NumVec3 shapeRotation = NumVec3.Zero;
            NumVec3 shapeScale = NumVec3.One;
            float arc = 360f;
            float randomDirectionAmount = 0f;
            float sphericalDirectionAmount = 0f;
            float randomPositionAmount = 0f;
            PPtr<AsObject>? shapeMeshPtr = null;
            PPtr<AsObject>? shapeMeshRendererPtr = null;
            PPtr<AsObject>? shapeSkinnedMeshRendererPtr = null;
            PPtr<AsObject>? shapeSpritePtr = null;
            PPtr<AsObject>? shapeSpriteRendererPtr = null;
            int ptrBytes = reader.m_Version < SerializedFileFormatVersion.Unknown_14 ? 8 : 12;

            if (!VersionAtLeast(ver, 5, 6))
            {
                // 5.3 - 5.5
                radius = reader.ReadSingle();
                angle = reader.ReadSingle();
                length = reader.ReadSingle();
                var legacyBoxScale = ReadVec3(reader); // boxX, boxY, boxZ (only applies to Box shapes)
                if (shapeType is ParticleShapeType.Box or ParticleShapeType.BoxShell or ParticleShapeType.BoxEdge)
                {
                    shapeScale = legacyBoxScale;
                }
                arc = reader.ReadSingle();
                _ = reader.ReadInt32(); // placementMode
                shapeMeshPtr = ReadObjectPPtr(reader);
                shapeMeshRendererPtr = ReadObjectPPtr(reader);
                shapeSkinnedMeshRendererPtr = ReadObjectPPtr(reader);
                _ = reader.ReadInt32(); // m_MeshMaterialIndex
                _ = reader.ReadSingle(); // m_MeshNormalOffset
                if (VersionAtLeast(ver, 5, 5))
                {
                    _ = reader.ReadSingle(); // m_MeshScale
                }
                _ = reader.ReadBoolean(); // m_UseMeshMaterialIndex
                _ = reader.ReadBoolean(); // m_UseMeshColors
                bool thirdBool = reader.ReadBoolean(); // randomDirection (5.3-5.4) or alignToDirection (5.5)
                reader.AlignStream();
                if (!VersionAtLeast(ver, 5, 5))
                {
                    randomDirectionAmount = thirdBool ? 1f : 0f;
                }
                else
                {
                    randomDirectionAmount = reader.ReadSingle();
                    sphericalDirectionAmount = reader.ReadSingle();
                }
            }
            else if (!VersionAtLeast(ver, 2017, 1))
            {
                // 5.6
                angle = reader.ReadSingle();
                length = reader.ReadSingle();
                var legacyBoxScale = ReadVec3(reader); // boxX, boxY, boxZ (only applies to Box shapes)
                if (shapeType is ParticleShapeType.Box or ParticleShapeType.BoxShell or ParticleShapeType.BoxEdge)
                {
                    shapeScale = legacyBoxScale;
                }
                radius = ReadMultiModeParameter(reader, ver, hasValue: true);
                arc = ReadMultiModeParameter(reader, ver, hasValue: true);
                _ = reader.ReadInt32(); // placementMode
                shapeMeshPtr = ReadObjectPPtr(reader);
                shapeMeshRendererPtr = ReadObjectPPtr(reader);
                shapeSkinnedMeshRendererPtr = ReadObjectPPtr(reader);
                _ = reader.ReadInt32(); // m_MeshMaterialIndex
                _ = reader.ReadSingle(); // m_MeshNormalOffset
                _ = reader.ReadSingle(); // m_MeshScale
                _ = reader.ReadBoolean(); // m_UseMeshMaterialIndex
                _ = reader.ReadBoolean(); // m_UseMeshColors
                _ = reader.ReadBoolean(); // alignToDirection
                reader.AlignStream();
                randomDirectionAmount = reader.ReadSingle();
                sphericalDirectionAmount = reader.ReadSingle();
            }
            else
            {
                // 2017.1+
                angle = reader.ReadSingle();
                length = reader.ReadSingle();
                boxThickness = ReadVec3(reader);
                radiusThickness = reader.ReadSingle();
                donutRadius = reader.ReadSingle();
                shapePosition = ReadVec3(reader);
                shapeRotation = ReadVec3(reader);
                shapeScale = ReadVec3(reader);
                _ = reader.ReadInt32(); // placementMode

                if (VersionAtLeast(ver, 2017, 3))
                {
                    _ = reader.ReadInt32(); // m_MeshMaterialIndex
                    _ = reader.ReadSingle(); // m_MeshNormalOffset
                    if (VersionAtLeast(ver, 2018, 3))
                    {
                        _ = ReadMultiModeParameter(reader, ver, hasValue: false); // m_MeshSpawn
                    }
                    shapeMeshPtr = ReadObjectPPtr(reader);
                    shapeMeshRendererPtr = ReadObjectPPtr(reader);
                    shapeSkinnedMeshRendererPtr = ReadObjectPPtr(reader);
                    if (VersionAtLeast(ver, 2018, 2))
                    {
                        shapeSpritePtr = ReadObjectPPtr(reader);
                        shapeSpriteRendererPtr = ReadObjectPPtr(reader);
                    }
                }
                else
                {
                    // 2017.1 - 2017.2
                    shapeMeshPtr = ReadObjectPPtr(reader);
                    shapeMeshRendererPtr = ReadObjectPPtr(reader);
                    shapeSkinnedMeshRendererPtr = ReadObjectPPtr(reader);
                    _ = reader.ReadInt32(); // m_MeshMaterialIndex
                    _ = reader.ReadSingle(); // m_MeshNormalOffset
                }

                _ = reader.ReadBoolean(); // m_UseMeshMaterialIndex
                _ = reader.ReadBoolean(); // m_UseMeshColors
                _ = reader.ReadBoolean(); // alignToDirection
                reader.AlignStream();

                if (VersionAtLeast(ver, 2018, 1))
                {
                    SkipPPtr(reader); // m_Texture
                    _ = reader.ReadInt32(); // m_TextureClipChannel
                    _ = reader.ReadSingle(); // m_TextureClipThreshold
                    _ = reader.ReadInt32(); // m_TextureUVChannel
                    _ = reader.ReadBoolean(); // m_TextureColorAffectsParticles
                    _ = reader.ReadBoolean(); // m_TextureAlphaAffectsParticles
                    _ = reader.ReadBoolean(); // m_TextureBilinearFiltering
                    reader.AlignStream();
                }

                randomDirectionAmount = reader.ReadSingle();
                sphericalDirectionAmount = reader.ReadSingle();
                randomPositionAmount = reader.ReadSingle();
                radius = ReadMultiModeParameter(reader, ver, hasValue: true);
                arc = ReadMultiModeParameter(reader, ver, hasValue: true);
            }

            // 3. EmissionModule
            bool emissionEnabled = reader.ReadBoolean();
            reader.AlignStream();
            ParticleMinMaxCurve rateOverTime;
            ParticleMinMaxCurve rateOverDistance = ParticleMinMaxCurve.FromConstant(0f);
            var bursts = new List<ParticleBurst>();

            if (!VersionAtLeast(ver, 5, 5))
            {
                int emissionType = reader.ReadInt32(); // 0 = Time, 1 = Distance
                var rate = ReadMinMaxCurve(reader, ver);
                rateOverTime = emissionType == 0 ? rate : ParticleMinMaxCurve.FromConstant(0f);
                rateOverDistance = emissionType == 1 ? rate : ParticleMinMaxCurve.FromConstant(0f);

                var cntMin = new int[4];
                var cntMax = new int[4];
                var bTime = new float[4];
                if (!VersionAtLeast(ver, 5, 4))
                {
                    for (int i = 0; i < 4; i++) cntMin[i] = reader.ReadUInt16();
                    for (int i = 0; i < 4; i++) cntMax[i] = reader.ReadUInt16();
                }
                else
                {
                    for (int i = 0; i < 4; i++) cntMin[i] = reader.ReadInt32();
                    for (int i = 0; i < 4; i++) cntMax[i] = reader.ReadInt32();
                }
                for (int i = 0; i < 4; i++) bTime[i] = reader.ReadSingle();

                int burstCount = VersionAtLeast(ver, 5, 4) ? reader.ReadInt32() : reader.ReadByte();
                reader.AlignStream();
                int safeBursts = Math.Clamp(burstCount, 0, 4);
                for (int i = 0; i < safeBursts; i++)
                {
                    var countCurve = cntMax[i] > cntMin[i]
                        ? ParticleMinMaxCurve.FromTwoConstants(cntMin[i], cntMax[i])
                        : ParticleMinMaxCurve.FromConstant(cntMin[i]);
                    bursts.Add(new ParticleBurst(MathF.Max(0f, bTime[i]), countCurve, 1, 0.01f, 1f));
                }
            }
            else if (!VersionAtLeast(ver, 5, 6))
            {
                // 5.5
                rateOverTime = ReadMinMaxCurve(reader, ver);
                rateOverDistance = ReadMinMaxCurve(reader, ver);
                var cntMin = new int[4];
                var cntMax = new int[4];
                var bTime = new float[4];
                for (int i = 0; i < 4; i++) cntMin[i] = reader.ReadInt32();
                for (int i = 0; i < 4; i++) cntMax[i] = reader.ReadInt32();
                for (int i = 0; i < 4; i++) bTime[i] = reader.ReadSingle();
                int burstCount = reader.ReadInt32();
                reader.AlignStream();
                int safeBursts = Math.Clamp(burstCount, 0, 4);
                for (int i = 0; i < safeBursts; i++)
                {
                    var countCurve = cntMax[i] > cntMin[i]
                        ? ParticleMinMaxCurve.FromTwoConstants(cntMin[i], cntMax[i])
                        : ParticleMinMaxCurve.FromConstant(cntMin[i]);
                    bursts.Add(new ParticleBurst(MathF.Max(0f, bTime[i]), countCurve, 1, 0.01f, 1f));
                }
            }
            else
            {
                // 5.6+
                rateOverTime = ReadMinMaxCurve(reader, ver);
                rateOverDistance = ReadMinMaxCurve(reader, ver);
                _ = reader.ReadInt32(); // m_BurstCount
                reader.AlignStream();
                int burstVecCount = reader.ReadInt32();
                if (burstVecCount < 0 || burstVecCount > reader.RemainingBytes / 4)
                {
                    return false;
                }
                for (int i = 0; i < burstVecCount; i++)
                {
                    float bTime = reader.ReadSingle();
                    ParticleMinMaxCurve countCurve;
                    int cycleCount = 1;
                    float repeatInterval;
                    float probability = 1f;

                    if (!VersionAtLeast(ver, 2017, 2))
                    {
                        uint minCount = reader.ReadUInt32();
                        uint maxCount = reader.ReadUInt32();
                        cycleCount = (int)reader.ReadUInt32();
                        repeatInterval = reader.ReadSingle();
                        countCurve = maxCount > minCount
                            ? ParticleMinMaxCurve.FromTwoConstants(minCount, maxCount)
                            : ParticleMinMaxCurve.FromConstant(minCount);
                    }
                    else
                    {
                        countCurve = ReadMinMaxCurve(reader, ver);
                        if (VersionAtLeast(ver, 2017, 3))
                        {
                            cycleCount = reader.ReadInt32();
                        }
                        repeatInterval = reader.ReadSingle();
                        if (VersionAtLeast(ver, 2018, 3))
                        {
                            probability = reader.ReadSingle();
                        }
                    }

                    bursts.Add(new ParticleBurst(
                        MathF.Max(0f, float.IsFinite(bTime) ? bTime : 0f),
                        countCurve,
                        Math.Max(0, cycleCount),
                        MathF.Max(0.01f, float.IsFinite(repeatInterval) ? repeatInterval : 0.01f),
                        Math.Clamp(float.IsFinite(probability) ? probability : 1f, 0f, 1f)));
                }
                reader.AlignStream();
            }

            // 4. SizeModule
            bool sizeEnabled = reader.ReadBoolean();
            reader.AlignStream();
            var sizeX = ReadMinMaxCurve(reader, ver);
            var sizeY = sizeX;
            var sizeZ = sizeX;
            bool sizeSep = false;
            if (VersionAtLeast(ver, 5, 4))
            {
                sizeY = ReadMinMaxCurve(reader, ver);
                sizeZ = ReadMinMaxCurve(reader, ver);
                sizeSep = reader.ReadBoolean();
                reader.AlignStream();
            }
            var sizeModule = new ParticleSizeModule
            {
                Enabled = sizeEnabled,
                SeparateAxes = sizeSep,
                X = sizeX,
                Y = sizeY,
                Z = sizeZ
            };

            // 5. RotationModule
            bool rotEnabled = reader.ReadBoolean();
            reader.AlignStream();
            var rotX = ReadMinMaxCurve(reader, ver);
            var rotY = ReadMinMaxCurve(reader, ver);
            var rotZ = ReadMinMaxCurve(reader, ver);
            bool rotSep = reader.ReadBoolean();
            reader.AlignStream();
            var rotModule = new ParticleRotationModule
            {
                Enabled = rotEnabled,
                SeparateAxes = rotSep,
                X = rotX,
                Y = rotY,
                Z = rotZ
            };

            // 6. ColorModule
            bool colorEnabled = reader.ReadBoolean();
            reader.AlignStream();
            var colorGrad = ReadMinMaxGradient(reader, ver);
            var colorModule = new ParticleColorModule
            {
                Enabled = colorEnabled,
                Gradient = colorGrad
            };

            // UVModule
            bool uvEnabled = reader.ReadBoolean();
            reader.AlignStream();
            int uvModeRaw = 0;
            if (VersionAtLeast(ver, 2017, 1))
            {
                uvModeRaw = reader.ReadInt32();
            }
            int uvTimeModeRaw = 0;
            float uvFps = 30f;
            if (VersionAtLeast(ver, 2018, 3))
            {
                uvTimeModeRaw = reader.ReadInt32();
                uvFps = reader.ReadSingle();
            }
            var uvFrameOverTime = ReadMinMaxCurve(reader, ver);
            var uvStartFrame = VersionAtLeast(ver, 5, 4)
                ? ReadMinMaxCurve(reader, ver)
                : ParticleMinMaxCurve.FromConstant(0f);
            NumVec2 uvSpeedRange = new NumVec2(0f, 1f);
            if (VersionAtLeast(ver, 2018, 3))
            {
                float sMin = reader.ReadSingle();
                float sMax = reader.ReadSingle();
                uvSpeedRange = new NumVec2(SanitizeFinite(sMin, 0f), SanitizeFinite(sMax, 1f));
            }
            int tilesX = reader.ReadInt32();
            int tilesY = reader.ReadInt32();
            int animationType = reader.ReadInt32();
            int rowIndex = reader.ReadInt32();
            float cycles = reader.ReadSingle();
            int uvChannelMask = -1;
            if (VersionAtLeast(ver, 5, 4))
            {
                uvChannelMask = reader.ReadInt32();
            }
            float flipU = 0f;
            float flipV = 0f;
            if (VersionAtLeast(ver, 5, 5) && !VersionAtLeast(ver, 2018, 3))
            {
                flipU = reader.ReadSingle();
                flipV = reader.ReadSingle();
            }
            int rowModeRaw = 0;
            if (VersionAtLeast(ver, 2019, 1))
            {
                rowModeRaw = reader.ReadInt32();
            }
            else
            {
                bool randomRow = reader.ReadBoolean();
                rowModeRaw = randomRow ? (int)ParticleUvRowMode.Random : (int)ParticleUvRowMode.Custom;
                reader.AlignStream();
            }
            var uvSprites = new List<PPtr<AsObject>>();
            if (VersionAtLeast(ver, 2017, 1))
            {
                int spriteCount = reader.ReadInt32();
                if (spriteCount < 0 || spriteCount > reader.RemainingBytes / ptrBytes)
                {
                    return false;
                }
                for (int i = 0; i < spriteCount; i++)
                {
                    var sp = ReadObjectPPtr(reader);
                    if (sp != null && !sp.IsNull)
                    {
                        uvSprites.Add(sp);
                    }
                }
                reader.AlignStream();
            }
            if (VersionAtLeast(ver, 2018, 3))
            {
                flipU = reader.ReadSingle();
                flipV = reader.ReadSingle();
            }

            if (tilesX < 0 || tilesY < 0)
            {
                return false;
            }

            var uvSpriteFrames = new ParticleSpriteFrame[uvSprites.Count];
            for (int i = 0; i < uvSprites.Count; i++)
            {
                uvSpriteFrames[i] = new ParticleSpriteFrame(uvSprites[i].m_FileID, uvSprites[i].m_PathID, new NumVec4(0f, 0f, 1f, 1f));
            }

            var uvModule = new ParticleUvModule
            {
                Enabled = uvEnabled,
                Mode = Enum.IsDefined(typeof(ParticleUvMode), uvModeRaw) ? (ParticleUvMode)uvModeRaw : ParticleUvMode.Grid,
                TimeMode = Enum.IsDefined(typeof(ParticleUvTimeMode), uvTimeModeRaw) ? (ParticleUvTimeMode)uvTimeModeRaw : ParticleUvTimeMode.Lifetime,
                Fps = MathF.Max(0f, SanitizeFinite(uvFps, 30f)),
                SpeedRange = uvSpeedRange,
                TilesX = Math.Max(1, tilesX),
                TilesY = Math.Max(1, tilesY),
                AnimationType = animationType,
                RowMode = Enum.IsDefined(typeof(ParticleUvRowMode), rowModeRaw) ? (ParticleUvRowMode)rowModeRaw : ParticleUvRowMode.Custom,
                RowIndex = Math.Max(0, rowIndex),
                Cycles = MathF.Max(0f, SanitizeFinite(cycles, 1f)),
                UvChannelMask = uvChannelMask,
                FlipU = Math.Clamp(SanitizeFinite(flipU, 0f), 0f, 1f),
                FlipV = Math.Clamp(SanitizeFinite(flipV, 0f), 0f, 1f),
                FrameOverTime = uvFrameOverTime,
                StartFrame = uvStartFrame,
                Sprites = uvSpriteFrames
            };

            // 8. VelocityModule
            bool velEnabled = reader.ReadBoolean();
            reader.AlignStream();
            var velX = ReadMinMaxCurve(reader, ver);
            var velY = ReadMinMaxCurve(reader, ver);
            var velZ = ReadMinMaxCurve(reader, ver);
            var orbX = ParticleMinMaxCurve.FromConstant(0f);
            var orbY = ParticleMinMaxCurve.FromConstant(0f);
            var orbZ = ParticleMinMaxCurve.FromConstant(0f);
            var radial = ParticleMinMaxCurve.FromConstant(0f);
            var speedMod = ParticleMinMaxCurve.FromConstant(1f);

            if (VersionAtLeast(ver, 2018, 1))
            {
                orbX = ReadMinMaxCurve(reader, ver);
                orbY = ReadMinMaxCurve(reader, ver);
                orbZ = ReadMinMaxCurve(reader, ver);
                _ = ReadMinMaxCurve(reader, ver); // orbitalOffsetX
                _ = ReadMinMaxCurve(reader, ver); // orbitalOffsetY
                _ = ReadMinMaxCurve(reader, ver); // orbitalOffsetZ
                radial = ReadMinMaxCurve(reader, ver);
            }
            if (VersionAtLeast(ver, 2017, 3))
            {
                speedMod = ReadMinMaxCurve(reader, ver);
            }
            bool velWorld = reader.ReadBoolean();
            reader.AlignStream();

            var velocityModule = new ParticleVelocityModule
            {
                Enabled = velEnabled,
                InWorldSpace = velWorld,
                X = velX,
                Y = velY,
                Z = velZ,
                OrbitalX = orbX,
                OrbitalY = orbY,
                OrbitalZ = orbZ,
                Radial = radial,
                SpeedModifier = speedMod
            };

            // 9. InheritVelocityModule
            _ = reader.ReadBoolean(); // enabled
            reader.AlignStream();
            _ = reader.ReadInt32(); // m_Mode
            _ = ReadMinMaxCurve(reader, ver); // m_Curve

            // 10. LifetimeByEmitterSpeedModule (2020.1+)
            if (VersionAtLeast(ver, 2020, 1))
            {
                _ = reader.ReadBoolean(); // enabled
                reader.AlignStream();
                _ = ReadMinMaxCurve(reader, ver); // m_Curve
                _ = reader.ReadSingle(); // m_Range.x
                _ = reader.ReadSingle(); // m_Range.y
            }

            // 11. ForceModule
            bool forceEnabled = reader.ReadBoolean();
            reader.AlignStream();
            var forceX = ReadMinMaxCurve(reader, ver);
            var forceY = ReadMinMaxCurve(reader, ver);
            var forceZ = ReadMinMaxCurve(reader, ver);
            bool forceWorld = reader.ReadBoolean();
            _ = reader.ReadBoolean(); // randomizePerFrame
            reader.AlignStream();

            var forceModule = new ParticleForceModule
            {
                Enabled = forceEnabled,
                InWorldSpace = forceWorld,
                X = forceX,
                Y = forceY,
                Z = forceZ
            };

            // 12. ExternalForcesModule
            _ = reader.ReadBoolean(); // enabled
            reader.AlignStream();
            if (VersionAtLeast(ver, 2019, 1))
            {
                _ = ReadMinMaxCurve(reader, ver); // multiplierCurve
            }
            else
            {
                _ = reader.ReadSingle(); // multiplier
            }
            if (VersionAtLeast(ver, 2018, 3))
            {
                _ = reader.ReadInt32(); // influenceFilter
                _ = reader.ReadUInt32(); // influenceMask (BitField)
                int infCount = reader.ReadInt32();
                if (infCount < 0 || infCount > reader.RemainingBytes / ptrBytes) return false;
                for (int i = 0; i < infCount; i++) SkipPPtr(reader);
                reader.AlignStream();
            }

            // 13. ClampVelocityModule
            bool clampEnabled = reader.ReadBoolean();
            reader.AlignStream();
            _ = ReadMinMaxCurve(reader, ver); // x
            _ = ReadMinMaxCurve(reader, ver); // y
            _ = ReadMinMaxCurve(reader, ver); // z
            var clampMag = ReadMinMaxCurve(reader, ver);
            _ = reader.ReadBoolean(); // separateAxis
            _ = reader.ReadBoolean(); // inWorldSpace
            if (VersionAtLeast(ver, 2017, 2))
            {
                _ = reader.ReadBoolean(); // multiplyDragByParticleSize
                _ = reader.ReadBoolean(); // multiplyDragByParticleVelocity
            }
            reader.AlignStream();
            float clampDampen = reader.ReadSingle();
            var clampDrag = VersionAtLeast(ver, 2017, 2)
                ? ReadMinMaxCurve(reader, ver)
                : ParticleMinMaxCurve.FromConstant(0f);

            var clampVelocityModule = new ParticleClampVelocityModule
            {
                Enabled = clampEnabled,
                Dampen = Math.Clamp(float.IsFinite(clampDampen) ? clampDampen : 0f, 0f, 1f),
                Magnitude = clampMag,
                Drag = clampDrag
            };

            // NoiseModule (5.5+)
            var noiseModule = new ParticleNoiseModule();
            if (VersionAtLeast(ver, 5, 5) && reader.RemainingBytes >= 4)
            {
                bool noiseEnabled = reader.ReadBoolean();
                reader.AlignStream();
                var noiseStrength = ReadMinMaxCurve(reader, ver);
                var noiseStrengthY = ReadMinMaxCurve(reader, ver);
                var noiseStrengthZ = ReadMinMaxCurve(reader, ver);
                bool noiseSeparateAxes = reader.ReadBoolean();
                reader.AlignStream();
                float noiseFreq = reader.ReadSingle();
                bool noiseDamping = reader.ReadBoolean();
                reader.AlignStream();
                int noiseOctaves = reader.ReadInt32();
                float noiseOctaveMultiplier = reader.ReadSingle();
                float noiseOctaveScale = reader.ReadSingle();
                _ = reader.ReadInt32(); // quality
                var noiseScroll = ReadMinMaxCurve(reader, ver);

                var noisePosAmount = ParticleMinMaxCurve.FromConstant(1f);
                var noiseRotAmount = ParticleMinMaxCurve.FromConstant(0f);
                var noiseSizeAmount = ParticleMinMaxCurve.FromConstant(0f);

                if (reader.RemainingBytes >= 4)
                {
                    _ = ReadMinMaxCurve(reader, ver); // remap
                    _ = ReadMinMaxCurve(reader, ver); // remapY
                    _ = ReadMinMaxCurve(reader, ver); // remapZ
                    _ = reader.ReadBoolean(); // remapEnabled
                    if (VersionAtLeast(ver, 2017, 1))
                    {
                        reader.AlignStream();
                        noisePosAmount = ReadMinMaxCurve(reader, ver);
                        noiseRotAmount = ReadMinMaxCurve(reader, ver);
                        noiseSizeAmount = ReadMinMaxCurve(reader, ver);
                    }
                }

                noiseModule = new ParticleNoiseModule
                {
                    Enabled = noiseEnabled,
                    SeparateAxes = noiseSeparateAxes,
                    Frequency = MathF.Max(1e-4f, SanitizeFinite(noiseFreq, 0.5f)),
                    Strength = noiseStrength,
                    StrengthY = noiseStrengthY,
                    StrengthZ = noiseStrengthZ,
                    Damping = noiseDamping,
                    Octaves = Math.Max(1, noiseOctaves),
                    OctaveMultiplier = SanitizeFinite(noiseOctaveMultiplier, 0.5f),
                    OctaveScale = SanitizeFinite(noiseOctaveScale, 2f),
                    ScrollSpeed = SanitizeFinite(noiseScroll.Evaluate(0f, 0.5f), 0f),
                    ScrollSpeedCurve = noiseScroll,
                    PositionAmount = noisePosAmount,
                    RotationAmount = noiseRotAmount,
                    SizeAmount = noiseSizeAmount
                };
            }

            // Remaining lifetime, collision, trigger, sub-emitter, lights, and trail modules.
            var collisionModule = new ParticleCollisionModule();
            var collisionPlanePtrs = new List<PPtr<AsObject>>();
            var triggerModule = new ParticleTriggerModule();
            var triggerColliderPtrs = new List<PPtr<AsObject>>();
            var lightsModule = new ParticleLightsModule();
            var subModule = new ParticleSubModule();
            var trailModule = new ParticleTrailModule();

            if (reader.RemainingBytes >= 4)
            {
                // SizeBySpeedModule
                _ = reader.ReadBoolean(); // enabled
                reader.AlignStream();
                _ = ReadMinMaxCurve(reader, ver); // curve
                if (VersionAtLeast(ver, 5, 4))
                {
                    _ = ReadMinMaxCurve(reader, ver); // y
                    _ = ReadMinMaxCurve(reader, ver); // z
                }
                _ = reader.ReadSingle(); // range.x
                _ = reader.ReadSingle(); // range.y
                if (VersionAtLeast(ver, 5, 4))
                {
                    _ = reader.ReadBoolean(); // separateAxes
                    reader.AlignStream();
                }

                // RotationBySpeedModule
                _ = reader.ReadBoolean(); // enabled
                reader.AlignStream();
                _ = ReadMinMaxCurve(reader, ver); // x
                _ = ReadMinMaxCurve(reader, ver); // y
                _ = ReadMinMaxCurve(reader, ver); // curve
                _ = reader.ReadBoolean(); // separateAxes
                reader.AlignStream();
                _ = reader.ReadSingle(); // range.x
                _ = reader.ReadSingle(); // range.y

                // ColorBySpeedModule
                _ = reader.ReadBoolean(); // enabled
                reader.AlignStream();
                _ = ReadMinMaxGradient(reader, ver); // gradient
                _ = reader.ReadSingle(); // range.x
                _ = reader.ReadSingle(); // range.y

                // CollisionModule
                bool colEnabled = reader.ReadBoolean();
                reader.AlignStream();
                int colType = reader.ReadInt32();
                int colMode = reader.ReadInt32();
                if (VersionAtLeast(ver, 2017, 1))
                {
                    _ = reader.ReadSingle(); // colliderForce
                    _ = reader.ReadBoolean(); // multiplyColliderForceByParticleSize
                    _ = reader.ReadBoolean(); // multiplyColliderForceByParticleSpeed
                    _ = reader.ReadBoolean(); // multiplyColliderForceByCollisionAngle
                    reader.AlignStream();
                }
                if (VersionAtLeast(ver, 2020, 2))
                {
                    int planeCount = reader.ReadInt32();
                    if (planeCount < 0 || planeCount > reader.RemainingBytes / ptrBytes) return false;
                    for (int i = 0; i < planeCount; i++)
                    {
                        var planePtr = ReadObjectPPtr(reader);
                        if (planePtr != null && !planePtr.IsNull)
                        {
                            collisionPlanePtrs.Add(planePtr);
                        }
                    }
                    reader.AlignStream();
                }
                else
                {
                    for (int i = 0; i < 6; i++)
                    {
                        var planePtr = ReadObjectPPtr(reader);
                        if (planePtr != null && !planePtr.IsNull)
                        {
                            collisionPlanePtrs.Add(planePtr);
                        }
                    }
                }
                var colDampen = ReadMinMaxCurve(reader, ver);
                var colBounce = ReadMinMaxCurve(reader, ver);
                var colEnergyLoss = ReadMinMaxCurve(reader, ver);
                float colMinKill = reader.ReadSingle();
                float colMaxKill = VersionAtLeast(ver, 5, 4) ? reader.ReadSingle() : float.PositiveInfinity;
                float colRadiusScale = reader.ReadSingle();
                _ = reader.ReadUInt32(); // collidesWith (BitField)
                _ = reader.ReadInt32(); // maxCollisionShapes
                _ = reader.ReadInt32(); // quality
                _ = reader.ReadSingle(); // voxelSize
                bool colMessages = reader.ReadBoolean();
                bool colDynamic = reader.ReadBoolean();
                bool colInterior = reader.ReadBoolean();
                reader.AlignStream();

                collisionModule = new ParticleCollisionModule
                {
                    Enabled = colEnabled,
                    Type = colType,
                    Mode = colMode,
                    Dampen = colDampen,
                    Bounce = colBounce,
                    LifetimeLoss = colEnergyLoss,
                    MinKillSpeed = MathF.Max(0f, SanitizeFinite(colMinKill, 0f)),
                    MaxKillSpeed = float.IsFinite(colMaxKill) && colMaxKill > 0f ? colMaxKill : float.PositiveInfinity,
                    RadiusScale = MathF.Max(0f, SanitizeFinite(colRadiusScale, 1f)),
                    SendCollisionMessages = colMessages,
                    CollidesWithDynamic = colDynamic,
                    InteriorCollisions = colInterior
                };

                // TriggerModule (5.4+)
                if (VersionAtLeast(ver, 5, 4))
                {
                    bool trigEnabled = reader.ReadBoolean();
                    reader.AlignStream();
                    int trigInside;
                    int trigOutside;
                    int trigEnter;
                    int trigExit;
                    float trigRadiusScale;
                    if (VersionAtLeast(ver, 2020, 2))
                    {
                        trigInside = reader.ReadInt32();
                        trigOutside = reader.ReadInt32();
                        trigEnter = reader.ReadInt32();
                        trigExit = reader.ReadInt32();
                        _ = reader.ReadInt32(); // colliderQueryMode
                        trigRadiusScale = reader.ReadSingle();
                        int primCount = reader.ReadInt32();
                        if (primCount < 0 || primCount > reader.RemainingBytes / ptrBytes) return false;
                        for (int i = 0; i < primCount; i++)
                        {
                            var primPtr = ReadObjectPPtr(reader);
                            if (primPtr != null && !primPtr.IsNull)
                            {
                                triggerColliderPtrs.Add(primPtr);
                            }
                        }
                        reader.AlignStream();
                    }
                    else
                    {
                        for (int i = 0; i < 6; i++)
                        {
                            var primPtr = ReadObjectPPtr(reader);
                            if (primPtr != null && !primPtr.IsNull)
                            {
                                triggerColliderPtrs.Add(primPtr);
                            }
                        }
                        trigInside = reader.ReadInt32();
                        trigOutside = reader.ReadInt32();
                        trigEnter = reader.ReadInt32();
                        trigExit = reader.ReadInt32();
                        trigRadiusScale = reader.ReadSingle();
                    }

                    triggerModule = new ParticleTriggerModule
                    {
                        Enabled = trigEnabled,
                        Inside = Enum.IsDefined(typeof(ParticleTriggerAction), trigInside) ? (ParticleTriggerAction)trigInside : ParticleTriggerAction.Ignore,
                        Outside = Enum.IsDefined(typeof(ParticleTriggerAction), trigOutside) ? (ParticleTriggerAction)trigOutside : ParticleTriggerAction.Ignore,
                        Enter = Enum.IsDefined(typeof(ParticleTriggerAction), trigEnter) ? (ParticleTriggerAction)trigEnter : ParticleTriggerAction.Ignore,
                        Exit = Enum.IsDefined(typeof(ParticleTriggerAction), trigExit) ? (ParticleTriggerAction)trigExit : ParticleTriggerAction.Ignore,
                        RadiusScale = MathF.Max(0f, SanitizeFinite(trigRadiusScale, 1f))
                    };
                }

                // SubModule (5.3+)
                if (reader.RemainingBytes >= 4)
                {
                    bool subEnabled = reader.ReadBoolean();
                    reader.AlignStream();
                    var subList = new List<ParticleSubEmitterSpec>();

                    if (!VersionAtLeast(ver, 5, 5))
                    {
                        var legacyTypes = new[]
                        {
                            ParticleSubEmitterEventType.Birth,
                            ParticleSubEmitterEventType.Birth,
                            ParticleSubEmitterEventType.Collision,
                            ParticleSubEmitterEventType.Collision,
                            ParticleSubEmitterEventType.Death,
                            ParticleSubEmitterEventType.Death
                        };
                        for (int i = 0; i < 6; i++)
                        {
                            var subPtr = new PPtr<AssetStudio.Object>(reader);
                            if (!subPtr.IsNull)
                            {
                                subList.Add(new ParticleSubEmitterSpec
                                {
                                    TargetEmitterIndex = -1,
                                    TargetFileId = subPtr.m_FileID,
                                    TargetParticleSystemPathId = subPtr.m_PathID,
                                    EventType = legacyTypes[i],
                                    EmitProbability = 1f
                                });
                            }
                        }
                    }
                    else
                    {
                        int subCount = reader.ReadInt32();
                        int entryMinBytes = ptrBytes + 8;
                        if (subCount < 0 || subCount > reader.RemainingBytes / entryMinBytes) return false;
                        for (int i = 0; i < subCount; i++)
                        {
                            var subPtr = new PPtr<AssetStudio.Object>(reader);
                            int subTypeRaw = reader.ReadInt32();
                            int subProps = reader.ReadInt32();
                            float emitProb = VersionAtLeast(ver, 2018, 3) ? reader.ReadSingle() : 1f;

                            if (!subPtr.IsNull)
                            {
                                var evType = Enum.IsDefined(typeof(ParticleSubEmitterEventType), subTypeRaw)
                                    ? (ParticleSubEmitterEventType)subTypeRaw
                                    : ParticleSubEmitterEventType.Birth;
                                subList.Add(new ParticleSubEmitterSpec
                                {
                                    TargetEmitterIndex = -1,
                                    TargetFileId = subPtr.m_FileID,
                                    TargetParticleSystemPathId = subPtr.m_PathID,
                                    EventType = evType,
                                    InheritColor = (subProps & 1) != 0,
                                    InheritSize = (subProps & 2) != 0,
                                    InheritRotation = (subProps & 4) != 0,
                                    InheritLifetime = (subProps & 8) != 0,
                                    EmitProbability = Math.Clamp(SanitizeFinite(emitProb, 1f), 0f, 1f)
                                });
                            }
                        }
                        if (VersionAtLeast(ver, 2017, 1))
                        {
                            reader.AlignStream();
                        }
                    }

                    subModule = new ParticleSubModule
                    {
                        Enabled = subEnabled && subList.Count > 0,
                        SubEmitters = subList
                    };
                }

                // LightsModule (5.5+)
                if (VersionAtLeast(ver, 5, 5) && reader.RemainingBytes >= 4)
                {
                    bool lightsEnabled = reader.ReadBoolean();
                    reader.AlignStream();
                    float lightsRatio = reader.ReadSingle();
                    var lightPtr = ReadObjectPPtr(reader);
                    bool lightsRandomDist = reader.ReadBoolean();
                    bool lightsColor = reader.ReadBoolean();
                    bool lightsRangeFlag = reader.ReadBoolean();
                    bool lightsIntensityFlag = reader.ReadBoolean();
                    var lightsRangeCurve = ReadMinMaxCurve(reader, ver);
                    var lightsIntensityCurve = ReadMinMaxCurve(reader, ver);
                    int lightsMax = reader.ReadInt32();

                    lightsModule = new ParticleLightsModule
                    {
                        Enabled = lightsEnabled,
                        Ratio = Math.Clamp(SanitizeFinite(lightsRatio, 0f), 0f, 1f),
                        LightFileId = lightPtr?.m_FileID ?? 0,
                        LightPathId = lightPtr?.m_PathID ?? 0L,
                        RandomDistribution = lightsRandomDist,
                        UseParticleColor = lightsColor,
                        SizeAffectsRange = lightsRangeFlag,
                        AlphaAffectsIntensity = lightsIntensityFlag,
                        Range = lightsRangeCurve,
                        Intensity = lightsIntensityCurve,
                        MaxLights = Math.Max(0, lightsMax)
                    };
                }

                // TrailModule (5.5+)
                if (VersionAtLeast(ver, 5, 5) && reader.RemainingBytes >= 4)
                {
                    bool trailEnabled = reader.ReadBoolean();
                    reader.AlignStream();
                    int trailMode = VersionAtLeast(ver, 2017, 3) ? reader.ReadInt32() : 0;
                    float trailRatio = reader.ReadSingle();
                    var trailLifetime = ReadMinMaxCurve(reader, ver);
                    float minVertDist = reader.ReadSingle();
                    int texMode = reader.ReadInt32();
                    var trailTexScale = NumVec2.One;
                    if (VersionAtLeast(ver, 2022, 1))
                    {
                        float tsx = reader.ReadSingle();
                        float tsy = reader.ReadSingle();
                        trailTexScale = new NumVec2(
                            float.IsFinite(tsx) && MathF.Abs(tsx) > 1e-6f ? tsx : 1f,
                            float.IsFinite(tsy) && MathF.Abs(tsy) > 1e-6f ? tsy : 1f);
                    }
                    int ribbonCount = VersionAtLeast(ver, 2017, 3) ? reader.ReadInt32() : 1;
                    if (VersionAtLeast(ver, 2018, 3))
                    {
                        _ = reader.ReadSingle(); // shadowBias
                    }
                    bool worldSpace = reader.ReadBoolean();
                    bool dieWithParticles = reader.ReadBoolean();
                    bool sizeAffectsWidth = reader.ReadBoolean();
                    bool sizeAffectsLifetime = reader.ReadBoolean();
                    bool inheritParticleColor = reader.ReadBoolean();
                    bool generateLightingData = VersionAtLeast(ver, 2017, 1) && reader.ReadBoolean();
                    bool splitSubEmitterRibbons = VersionAtLeast(ver, 2017, 3) && reader.ReadBoolean();
                    bool attachRibbonsToTransform = VersionAtLeast(ver, 2018, 3) && reader.ReadBoolean();
                    reader.AlignStream();

                    var trailColorOverLife = ReadMinMaxGradient(reader, ver);
                    var widthOverTrail = ReadMinMaxCurve(reader, ver);
                    var trailColorOverTrail = ReadMinMaxGradient(reader, ver);

                    trailModule = new ParticleTrailModule
                    {
                        Enabled = trailEnabled,
                        Mode = Math.Clamp(trailMode, 0, 1),
                        Ratio = Math.Clamp(SanitizeFinite(trailRatio, 1f), 0f, 1f),
                        Lifetime = trailLifetime,
                        MinVertexDistance = MathF.Max(1e-4f, SanitizeFinite(minVertDist, 0.2f)),
                        TextureMode = Math.Clamp(texMode, 0, 3),
                        TextureScale = trailTexScale,
                        RibbonCount = Math.Max(1, ribbonCount),
                        WorldSpace = worldSpace,
                        DieWithParticles = dieWithParticles,
                        SizeAffectsWidth = sizeAffectsWidth,
                        SizeAffectsLifetime = sizeAffectsLifetime,
                        InheritParticleColor = inheritParticleColor,
                        GenerateLightingData = generateLightingData,
                        SplitSubEmitterRibbons = splitSubEmitterRibbons,
                        AttachRibbonsToTransform = attachRibbonsToTransform,
                        ColorOverLifetime = trailColorOverLife,
                        WidthOverTrail = widthOverTrail,
                        ColorOverTrail = trailColorOverTrail
                    };
                }
            }

            if (reader.RemainingBytes < 0)
            {
                return false;
            }

            parsed = new ParsedBinaryParticleSystem
            {
                OwnerGameObject = ownerGo,
                Duration = MathF.Max(1e-4f, SanitizeFinite(lengthInSec, 5f)),
                SimulationSpeed = MathF.Max(0f, SanitizeFinite(simulationSpeed, 1f)),
                Looping = looping,
                Prewarm = prewarm,
                PlayOnAwake = playOnAwake,
                AutoRandomSeed = autoRandomSeed,
                RandomSeed = randomSeed,
                WorldSimulationSpace = worldSimSpace,
                ScalingMode = Math.Clamp(scalingMode, 0, 2),
                StartDelay = startDelay,
                StartLifetime = startLifetime,
                StartSpeed = startSpeed,
                StartColor = startColor,
                Size3D = size3D,
                StartSizeX = startSizeX,
                StartSizeY = startSizeY,
                StartSizeZ = startSizeZ,
                Rotation3D = rotation3D,
                StartRotationX = startRotX,
                StartRotationY = startRotY,
                StartRotationZ = startRotZ,
                GravityModifier = gravityModifier,
                MaxParticles = Math.Max(0, maxNumParticles),
                ShapeEnabled = shapeEnabled,
                ShapeType = shapeType,
                Radius = MathF.Max(0f, SanitizeFinite(radius, 1f)),
                RadiusThickness = Math.Clamp(SanitizeFinite(radiusThickness, 1f), 0f, 1f),
                AngleDegrees = Math.Clamp(SanitizeFinite(angle, 25f), 0f, 90f),
                Length = MathF.Max(0f, SanitizeFinite(length, 5f)),
                ArcDegrees = Math.Clamp(SanitizeFinite(arc, 360f), 0f, 360f),
                DonutRadius = MathF.Max(0f, SanitizeFinite(donutRadius, 0.2f)),
                ShapePosition = SanitizeVec3(shapePosition),
                ShapeRotationDegrees = SanitizeVec3(shapeRotation),
                ShapeScale = SanitizeScale(shapeScale),
                BoxThickness = SanitizeVec3(boxThickness),
                RandomDirectionAmount = Math.Clamp(SanitizeFinite(randomDirectionAmount, 0f), 0f, 1f),
                SphericalDirectionAmount = Math.Clamp(SanitizeFinite(sphericalDirectionAmount, 0f), 0f, 1f),
                RandomPositionAmount = Math.Max(0f, SanitizeFinite(randomPositionAmount, 0f)),
                ShapeMeshPPtr = shapeMeshPtr,
                ShapeMeshRendererPPtr = shapeMeshRendererPtr,
                ShapeSkinnedMeshRendererPPtr = shapeSkinnedMeshRendererPtr,
                ShapeSpritePPtr = shapeSpritePtr,
                ShapeSpriteRendererPPtr = shapeSpriteRendererPtr,
                EmissionEnabled = emissionEnabled,
                RateOverTime = rateOverTime,
                RateOverDistance = rateOverDistance,
                Bursts = bursts,
                SizeOverLifetime = sizeModule,
                RotationOverLifetime = rotModule,
                ColorOverLifetime = colorModule,
                TextureSheetAnimation = uvModule,
                UvSpritePPtrs = uvSprites.ToArray(),
                Velocity = velocityModule,
                Force = forceModule,
                ClampVelocity = clampVelocityModule,
                Noise = noiseModule,
                Collision = collisionModule,
                CollisionPlanePPtrs = collisionPlanePtrs.ToArray(),
                Trigger = triggerModule,
                TriggerColliderPPtrs = triggerColliderPtrs.ToArray(),
                Lights = lightsModule,
                Trails = trailModule,
                SubEmitters = subModule
            };
            return true;
        }
        catch
        {
            parsed = null;
            return false;
        }
    }

    // Binary primitive and Unity struct readers

    private static ParticleMinMaxCurve ReadMinMaxCurve(ObjectReader reader, int[] ver)
    {
        int mode;
        float scalar;
        float minScalar;
        ParticleKeyframe[] maxCurve;
        ParticleKeyframe[] minCurve;

        if (!VersionAtLeast(ver, 5, 6))
        {
            // 5.3 - 5.5: scalar, maxCurve, minCurve, SInt16 minMaxState [Align]
            scalar = reader.ReadSingle();
            minScalar = scalar;
            maxCurve = ReadAnimationCurve(reader, ver);
            minCurve = ReadAnimationCurve(reader, ver);
            mode = reader.ReadInt16();
            reader.AlignStream();
            if (mode == ParticleMinMaxCurve.ModeTwoConstants && minCurve.Length > 0)
            {
                minScalar = minCurve[0].Value * scalar;
            }
        }
        else if (!VersionAtLeast(ver, 2017, 1))
        {
            // 5.6: SInt16 minMaxState [Align], scalar, maxCurve, minCurve
            mode = reader.ReadInt16();
            reader.AlignStream();
            scalar = reader.ReadSingle();
            minScalar = scalar;
            maxCurve = ReadAnimationCurve(reader, ver);
            minCurve = ReadAnimationCurve(reader, ver);
            if (mode == ParticleMinMaxCurve.ModeTwoConstants && minCurve.Length > 0)
            {
                minScalar = minCurve[0].Value * scalar;
            }
        }
        else
        {
            // 2017.1+: UInt16 minMaxState [Align], scalar, minScalar, maxCurve, minCurve
            mode = reader.ReadUInt16();
            reader.AlignStream();
            scalar = reader.ReadSingle();
            minScalar = reader.ReadSingle();
            maxCurve = ReadAnimationCurve(reader, ver);
            minCurve = ReadAnimationCurve(reader, ver);
        }

        return new ParticleMinMaxCurve
        {
            Mode = Math.Clamp(mode, 0, 3),
            Scalar = float.IsFinite(scalar) ? scalar : 0f,
            MinScalar = float.IsFinite(minScalar) ? minScalar : 0f,
            MaxCurve = maxCurve,
            MinCurve = minCurve
        };
    }

    private static ParticleKeyframe[] ReadAnimationCurve(ObjectReader reader, int[] ver)
    {
        bool hasWeights = VersionAtLeast(ver, 2018, 1);
        int minEntryBytes = hasWeights ? 28 : 16;
        int count = reader.ReadInt32();
        if (count < 0 || count > reader.RemainingBytes / minEntryBytes)
        {
            throw new InvalidOperationException($"Invalid AnimationCurve keyframe count {count}");
        }
        var keys = count > 0 ? new ParticleKeyframe[count] : Array.Empty<ParticleKeyframe>();
        for (int i = 0; i < count; i++)
        {
            float time = reader.ReadSingle();
            float value = reader.ReadSingle();
            float inSlope = reader.ReadSingle();
            float outSlope = reader.ReadSingle();
            if (hasWeights)
            {
                _ = reader.ReadInt32(); // weightedMode
                _ = reader.ReadSingle(); // inWeight
                _ = reader.ReadSingle(); // outWeight
            }
            keys[i] = new ParticleKeyframe(
                float.IsFinite(time) ? time : 0f,
                float.IsFinite(value) ? value : 0f,
                inSlope,
                outSlope);
        }
        if (VersionAtLeast(ver, 2017, 1))
        {
            reader.AlignStream();
        }

        _ = reader.ReadInt32(); // m_PreInfinity
        _ = reader.ReadInt32(); // m_PostInfinity
        if (VersionAtLeast(ver, 5, 3))
        {
            _ = reader.ReadInt32(); // m_RotationOrder
        }

        return keys;
    }

    private static ParticleMinMaxGradient ReadMinMaxGradient(ObjectReader reader, int[] ver)
    {
        int mode;
        NumVec4 minColor;
        NumVec4 maxColor;
        ParticleGradient maxGrad;
        ParticleGradient minGrad;

        if (!VersionAtLeast(ver, 5, 6))
        {
            // 5.3 - 5.5: maxGradient, minGradient, minColor, maxColor, SInt16 minMaxState [Align]
            maxGrad = ReadGradient(reader, ver);
            minGrad = ReadGradient(reader, ver);
            minColor = VersionAtLeast(ver, 5, 4) ? ReadColorFloat(reader) : ReadColorRgba32(reader);
            maxColor = VersionAtLeast(ver, 5, 4) ? ReadColorFloat(reader) : ReadColorRgba32(reader);
            mode = reader.ReadInt16();
            reader.AlignStream();
        }
        else if (!VersionAtLeast(ver, 2017, 1))
        {
            // 5.6: SInt16 minMaxState [Align], maxGradient, minGradient, minColor, maxColor
            mode = reader.ReadInt16();
            reader.AlignStream();
            maxGrad = ReadGradient(reader, ver);
            minGrad = ReadGradient(reader, ver);
            minColor = ReadColorFloat(reader);
            maxColor = ReadColorFloat(reader);
        }
        else
        {
            // 2017.1+: UInt16 minMaxState [Align], minColor, maxColor, maxGradient, minGradient
            mode = reader.ReadUInt16();
            reader.AlignStream();
            minColor = ReadColorFloat(reader);
            maxColor = ReadColorFloat(reader);
            maxGrad = ReadGradient(reader, ver);
            minGrad = ReadGradient(reader, ver);
        }

        return new ParticleMinMaxGradient
        {
            Mode = Math.Clamp(mode, 0, 4),
            MinColor = minColor,
            MaxColor = maxColor,
            MaxGradient = maxGrad,
            MinGradient = minGrad
        };
    }

    private static ParticleGradient ReadGradient(ObjectReader reader, int[] ver)
    {
        bool floatKeys = VersionAtLeast(ver, 5, 6);
        var keys = new NumVec4[8];
        for (int i = 0; i < 8; i++)
        {
            keys[i] = floatKeys ? ReadColorFloat(reader) : ReadColorRgba32(reader);
        }

        var ctimes = new ushort[8];
        for (int i = 0; i < 8; i++) ctimes[i] = reader.ReadUInt16();

        var atimes = new ushort[8];
        for (int i = 0; i < 8; i++) atimes[i] = reader.ReadUInt16();

        int gradMode = 0;
        if (VersionAtLeast(ver, 2022, 2))
        {
            gradMode = reader.ReadByte(); // UInt8 m_Mode
            _ = reader.ReadSByte();       // SInt8 m_ColorSpace
        }
        else if (VersionAtLeast(ver, 5, 5))
        {
            gradMode = reader.ReadInt32(); // int m_Mode
        }

        int numColorKeys = Math.Clamp((int)reader.ReadByte(), 0, 8);
        int numAlphaKeys = Math.Clamp((int)reader.ReadByte(), 0, 8);
        reader.AlignStream();

        var colorKeys = new ParticleColorKey[numColorKeys];
        for (int i = 0; i < numColorKeys; i++)
        {
            colorKeys[i] = new ParticleColorKey(ctimes[i] / 65535f, keys[i]);
        }

        var alphaKeys = new ParticleAlphaKey[numAlphaKeys];
        for (int i = 0; i < numAlphaKeys; i++)
        {
            alphaKeys[i] = new ParticleAlphaKey(atimes[i] / 65535f, Math.Clamp(keys[i].W, 0f, 1f));
        }

        return new ParticleGradient
        {
            ColorKeys = colorKeys,
            AlphaKeys = alphaKeys,
            FixedMode = gradMode == 1
        };
    }

    private static float ReadMultiModeParameter(ObjectReader reader, int[] ver, bool hasValue)
    {
        float value = hasValue ? reader.ReadSingle() : 0f;
        _ = reader.ReadInt32(); // mode
        _ = reader.ReadSingle(); // spread
        _ = ReadMinMaxCurve(reader, ver); // speed
        return value;
    }

    private static bool SkipByteVector(ObjectReader reader)
    {
        int count = reader.ReadInt32();
        if (count < 0 || count > reader.RemainingBytes)
        {
            return false;
        }
        reader.Position += count;
        reader.AlignStream();
        return true;
    }

    private static PPtr<AsObject>? ReadObjectPPtr(ObjectReader reader)
    {
        int ptrBytes = reader.m_Version < SerializedFileFormatVersion.Unknown_14 ? 8 : 12;
        if (reader.RemainingBytes < ptrBytes)
        {
            return null;
        }
        return new PPtr<AsObject>(reader);
    }

    private static void SkipPPtr(ObjectReader reader)
    {
        _ = reader.ReadInt32(); // m_FileID
        if (reader.m_Version < SerializedFileFormatVersion.Unknown_14)
        {
            _ = reader.ReadInt32();
        }
        else
        {
            _ = reader.ReadInt64();
        }
    }

    private static NumVec3 ReadVec3(ObjectReader reader)
    {
        float x = reader.ReadSingle();
        float y = reader.ReadSingle();
        float z = reader.ReadSingle();
        return new NumVec3(x, y, z);
    }

    private static NumVec4 ReadColorFloat(ObjectReader reader)
    {
        float r = reader.ReadSingle();
        float g = reader.ReadSingle();
        float b = reader.ReadSingle();
        float a = reader.ReadSingle();
        return new NumVec4(
            float.IsFinite(r) ? MathF.Max(0f, r) : 1f,
            float.IsFinite(g) ? MathF.Max(0f, g) : 1f,
            float.IsFinite(b) ? MathF.Max(0f, b) : 1f,
            float.IsFinite(a) ? Math.Clamp(a, 0f, 1f) : 1f);
    }

    private static NumVec4 ReadColorRgba32(ObjectReader reader)
    {
        uint rgba = reader.ReadUInt32();
        float r = (rgba & 0xFF) / 255f;
        float g = ((rgba >> 8) & 0xFF) / 255f;
        float b = ((rgba >> 16) & 0xFF) / 255f;
        float a = ((rgba >> 24) & 0xFF) / 255f;
        return new NumVec4(r, g, b, a);
    }

    private static bool VersionAtLeast(int[]? version, int major, int minor = 0, int patch = 0)
    {
        if (version == null || version.Length == 0)
        {
            return false;
        }

        int v0 = version[0];
        int v1 = version.Length > 1 ? version[1] : 0;
        int v2 = version.Length > 2 ? version[2] : 0;
        if (v0 != major) return v0 > major;
        if (v1 != minor) return v1 > minor;
        return v2 >= patch;
    }

    private static float SanitizeFinite(float value, float fallback)
    {
        return float.IsFinite(value) ? value : fallback;
    }

    private static NumVec3 SanitizeVec3(NumVec3 v)
    {
        return new NumVec3(
            float.IsFinite(v.X) ? v.X : 0f,
            float.IsFinite(v.Y) ? v.Y : 0f,
            float.IsFinite(v.Z) ? v.Z : 0f);
    }

    private static NumVec3 SanitizeScale(NumVec3 v)
    {
        return new NumVec3(
            float.IsFinite(v.X) && MathF.Abs(v.X) > 1e-5f ? v.X : 1f,
            float.IsFinite(v.Y) && MathF.Abs(v.Y) > 1e-5f ? v.Y : 1f,
            float.IsFinite(v.Z) && MathF.Abs(v.Z) > 1e-5f ? v.Z : 1f);
    }
}

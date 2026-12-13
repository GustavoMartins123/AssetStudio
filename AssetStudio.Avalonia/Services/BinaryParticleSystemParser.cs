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
        public int SortingOrder { get; init; }
        public ParticleRenderMode RenderMode { get; init; } = ParticleRenderMode.Billboard;
        public float MinParticleSize { get; init; }
        public float MaxParticleSize { get; init; } = 0.5f;
        public float VelocityScale { get; init; }
        public float LengthScale { get; init; } = 2f;
        public NumVec3 Pivot { get; init; } = NumVec3.Zero;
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
        public ParticleVelocityModule Velocity { get; init; } = new();
        public ParticleForceModule Force { get; init; } = new();
        public ParticleClampVelocityModule ClampVelocity { get; init; } = new();
        public ParticleNoiseModule Noise { get; init; } = new();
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

            // Attempt canonical version layout first; for Unity 2022.3+, if the 2022.3 layout
            // does not match EOF cleanly, retry the 2022.2 pre-trail-streams layout.
            if (TryReadRendererTail(reader, baseRenderer, ver, use2022_3TrailStreams: VersionAtLeast(ver, 2022, 3), out parsed))
            {
                return true;
            }

            if (VersionAtLeast(ver, 2022, 2))
            {
                reader.Position = afterBasePos;
                if (TryReadRendererTail(reader, baseRenderer, ver, use2022_3TrailStreams: !VersionAtLeast(ver, 2022, 3), out parsed))
                {
                    return true;
                }
            }

            // Partial fallback: preserve Renderer base materials & enabled state even if tail layout is unknown
            parsed = new ParsedBinaryRenderer
            {
                Enabled = baseRenderer.m_Enabled,
                SortingOrder = baseRenderer.m_SortingOrder,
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
        bool use2022_3TrailStreams,
        out ParsedBinaryRenderer? parsed)
    {
        parsed = null;
        try
        {
            if (reader.RemainingBytes < 4)
            {
                return false;
            }

            ushort renderModeRaw = reader.ReadUInt16();
            if (VersionAtLeast(ver, 2021, 2))
            {
                _ = reader.ReadByte(); // m_MeshDistribution
                _ = reader.ReadByte(); // m_SortMode
            }
            else
            {
                _ = reader.ReadUInt16(); // m_SortMode
            }

            float minParticleSize = reader.ReadSingle();
            float maxParticleSize = reader.ReadSingle();
            _ = reader.ReadSingle(); // m_CameraVelocityScale
            float velocityScale = reader.ReadSingle();
            float lengthScale = reader.ReadSingle();
            _ = reader.ReadSingle(); // m_SortingFudge
            _ = reader.ReadSingle(); // m_NormalDirection
            if (VersionAtLeast(ver, 2018, 3))
            {
                _ = reader.ReadSingle(); // m_ShadowBias
            }

            if (VersionAtLeast(ver, 5, 3))
            {
                _ = reader.ReadInt32(); // m_RenderAlignment
            }

            NumVec3 pivot = NumVec3.Zero;
            if (VersionAtLeast(ver, 5, 3))
            {
                pivot = ReadVec3(reader);
            }
            if (VersionAtLeast(ver, 2018, 3))
            {
                _ = ReadVec3(reader); // m_Flip
            }

            if (use2022_3TrailStreams)
            {
                _ = reader.ReadBoolean(); // m_EnableGPUInstancing
                _ = reader.ReadBoolean(); // m_ApplyActiveColorSpace
                _ = reader.ReadBoolean(); // m_AllowRoll
                _ = reader.ReadBoolean(); // m_FreeformStretching
                _ = reader.ReadBoolean(); // m_RotateWithStretchDirection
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
                    _ = reader.ReadBoolean(); // m_AllowRoll
                }
                if (VersionAtLeast(ver, 2020, 1))
                {
                    _ = reader.ReadBoolean(); // m_FreeformStretching
                    _ = reader.ReadBoolean(); // m_RotateWithStretchDirection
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

            var meshes = new List<PPtr<Mesh>>(4);
            for (int i = 0; i < 4; i++)
            {
                if (reader.RemainingBytes < 8)
                {
                    return false;
                }
                var m = new PPtr<Mesh>(reader);
                if (!m.IsNull)
                {
                    meshes.Add(m);
                }
            }

            if (VersionAtLeast(ver, 2021, 2) && reader.RemainingBytes >= 16)
            {
                _ = reader.ReadSingle(); // m_MeshWeighting
                _ = reader.ReadSingle(); // m_MeshWeighting1
                _ = reader.ReadSingle(); // m_MeshWeighting2
                _ = reader.ReadSingle(); // m_MeshWeighting3
            }

            if (VersionAtLeast(ver, 2017, 1) && reader.RemainingBytes >= 4)
            {
                _ = reader.ReadInt32(); // m_MaskInteraction
            }

            // Sanity checks: must not overshoot object size, and renderMode/scalars must be valid.
            if (reader.RemainingBytes < 0 || reader.RemainingBytes > 32)
            {
                return false;
            }
            if (renderModeRaw > 6)
            {
                return false;
            }

            var renderMode = Enum.IsDefined(typeof(ParticleRenderMode), (int)renderModeRaw)
                ? (ParticleRenderMode)renderModeRaw
                : ParticleRenderMode.Billboard;

            parsed = new ParsedBinaryRenderer
            {
                Enabled = baseRenderer.m_Enabled,
                SortingOrder = baseRenderer.m_SortingOrder,
                RenderMode = renderMode,
                MinParticleSize = ClampFinite(minParticleSize, 0f, 10f, 0f),
                MaxParticleSize = ClampFinite(maxParticleSize, 0.01f, 10f, 0.5f),
                VelocityScale = ClampFinite(velocityScale, -50f, 50f, 0f),
                LengthScale = ClampFinite(lengthScale, -50f, 50f, 2f),
                Pivot = SanitizeVec3(pivot),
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
            if (!float.IsFinite(lengthInSec) || lengthInSec < 0.001f || lengthInSec > 100_000f)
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
            if (maxNumParticles < 0 || maxNumParticles > 50_000_000)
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
                SkipPPtr(reader); // m_Mesh
                SkipPPtr(reader); // m_MeshRenderer
                SkipPPtr(reader); // m_SkinnedMeshRenderer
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
                SkipPPtr(reader); // m_Mesh
                SkipPPtr(reader); // m_MeshRenderer
                SkipPPtr(reader); // m_SkinnedMeshRenderer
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
                    SkipPPtr(reader); // m_Mesh
                    SkipPPtr(reader); // m_MeshRenderer
                    SkipPPtr(reader); // m_SkinnedMeshRenderer
                    if (VersionAtLeast(ver, 2018, 2))
                    {
                        SkipPPtr(reader); // m_Sprite
                        SkipPPtr(reader); // m_SpriteRenderer
                    }
                }
                else
                {
                    // 2017.1 - 2017.2
                    SkipPPtr(reader); // m_Mesh
                    SkipPPtr(reader); // m_MeshRenderer
                    SkipPPtr(reader); // m_SkinnedMeshRenderer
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
                if (burstVecCount < 0 || burstVecCount > 4096)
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

            // 7. UVModule
            bool uvEnabled = reader.ReadBoolean();
            reader.AlignStream();
            if (VersionAtLeast(ver, 2017, 1))
            {
                _ = reader.ReadInt32(); // mode
            }
            if (VersionAtLeast(ver, 2018, 3))
            {
                _ = reader.ReadInt32(); // timeMode
                _ = reader.ReadSingle(); // fps
            }
            var uvFrameOverTime = ReadMinMaxCurve(reader, ver);
            var uvStartFrame = VersionAtLeast(ver, 5, 4)
                ? ReadMinMaxCurve(reader, ver)
                : ParticleMinMaxCurve.FromConstant(0f);
            if (VersionAtLeast(ver, 2018, 3))
            {
                _ = reader.ReadSingle(); // speedRange.x
                _ = reader.ReadSingle(); // speedRange.y
            }
            int tilesX = reader.ReadInt32();
            int tilesY = reader.ReadInt32();
            int animationType = reader.ReadInt32();
            int rowIndex = reader.ReadInt32();
            float cycles = reader.ReadSingle();
            if (VersionAtLeast(ver, 5, 4))
            {
                _ = reader.ReadInt32(); // uvChannelMask
            }
            if (VersionAtLeast(ver, 5, 5) && !VersionAtLeast(ver, 2018, 3))
            {
                _ = reader.ReadSingle(); // flipU
                _ = reader.ReadSingle(); // flipV
            }
            if (VersionAtLeast(ver, 2019, 1))
            {
                _ = reader.ReadInt32(); // rowMode
            }
            else
            {
                _ = reader.ReadBoolean(); // randomRow
                reader.AlignStream();
            }
            if (VersionAtLeast(ver, 2017, 1))
            {
                int spriteCount = reader.ReadInt32();
                if (spriteCount < 0 || spriteCount > 4096)
                {
                    return false;
                }
                for (int i = 0; i < spriteCount; i++)
                {
                    SkipPPtr(reader); // SpriteData.sprite
                }
                reader.AlignStream();
            }
            if (VersionAtLeast(ver, 2018, 3))
            {
                _ = reader.ReadSingle(); // flipU
                _ = reader.ReadSingle(); // flipV
            }

            if (tilesX < 0 || tilesX > 256 || tilesY < 0 || tilesY > 256)
            {
                return false;
            }

            var uvModule = new ParticleUvModule
            {
                Enabled = uvEnabled,
                TilesX = Math.Clamp(tilesX, 1, 64),
                TilesY = Math.Clamp(tilesY, 1, 64),
                AnimationType = animationType,
                RowIndex = Math.Max(0, rowIndex),
                Cycles = ClampFinite(cycles, 0f, 100f, 1f),
                FrameOverTime = uvFrameOverTime,
                StartFrame = uvStartFrame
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
                if (infCount < 0 || infCount > 4096) return false;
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

            // 14. NoiseModule (5.5+)
            var noiseModule = new ParticleNoiseModule();
            if (VersionAtLeast(ver, 5, 5) && reader.RemainingBytes >= 4)
            {
                bool noiseEnabled = reader.ReadBoolean();
                reader.AlignStream();
                var noiseStrength = ReadMinMaxCurve(reader, ver);
                _ = ReadMinMaxCurve(reader, ver); // strengthY
                _ = ReadMinMaxCurve(reader, ver); // strengthZ
                _ = reader.ReadBoolean(); // separateAxes
                reader.AlignStream();
                float noiseFreq = reader.ReadSingle();
                _ = reader.ReadBoolean(); // damping
                reader.AlignStream();
                _ = reader.ReadInt32(); // octaves
                _ = reader.ReadSingle(); // octaveMultiplier
                _ = reader.ReadSingle(); // octaveScale
                _ = reader.ReadInt32(); // quality
                var noiseScroll = ReadMinMaxCurve(reader, ver);

                noiseModule = new ParticleNoiseModule
                {
                    Enabled = noiseEnabled,
                    Frequency = ClampFinite(noiseFreq, 0.01f, 50f, 0.5f),
                    Strength = noiseStrength,
                    ScrollSpeed = ClampFinite(noiseScroll.Evaluate(0f, 0.5f), -50f, 50f, 0f)
                };

                // NoiseModule tail (remap, remapY, remapZ, remapEnabled, and 2017.1+ amount curves).
                // Guard RemainingBytes so older minimal synthetic buffers truncated after scrollSpeed still parse.
                if (reader.RemainingBytes >= 4)
                {
                    _ = ReadMinMaxCurve(reader, ver); // remap
                    _ = ReadMinMaxCurve(reader, ver); // remapY
                    _ = ReadMinMaxCurve(reader, ver); // remapZ
                    _ = reader.ReadBoolean(); // remapEnabled
                    if (VersionAtLeast(ver, 2017, 1))
                    {
                        reader.AlignStream();
                        _ = ReadMinMaxCurve(reader, ver); // positionAmount
                        _ = ReadMinMaxCurve(reader, ver); // rotationAmount
                        _ = ReadMinMaxCurve(reader, ver); // sizeAmount
                    }
                    // Note: in Unity 5.5 - 5.6 remapEnabled has MetaFlag=0 (no align before SizeBySpeedModule.enabled).
                }
            }

            // Modules 15 - 22: SizeBySpeed, RotationBySpeed, ColorBySpeed, Collision, Trigger (5.4+),
            // SubModule (5.3+), LightsModule (5.5+), TrailModule (5.5+).
            // Guard RemainingBytes so minimal buffers truncated at NoiseModule continue to succeed cleanly.
            var subModule = new ParticleSubModule();
            var trailModule = new ParticleTrailModule();

            if (reader.RemainingBytes >= 4)
            {
                // 15. SizeBySpeedModule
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

                // 16. RotationBySpeedModule
                _ = reader.ReadBoolean(); // enabled
                reader.AlignStream();
                _ = ReadMinMaxCurve(reader, ver); // x
                _ = ReadMinMaxCurve(reader, ver); // y
                _ = ReadMinMaxCurve(reader, ver); // curve
                _ = reader.ReadBoolean(); // separateAxes
                reader.AlignStream();
                _ = reader.ReadSingle(); // range.x
                _ = reader.ReadSingle(); // range.y

                // 17. ColorBySpeedModule
                _ = reader.ReadBoolean(); // enabled
                reader.AlignStream();
                _ = ReadMinMaxGradient(reader, ver); // gradient
                _ = reader.ReadSingle(); // range.x
                _ = reader.ReadSingle(); // range.y

                // 18. CollisionModule
                _ = reader.ReadBoolean(); // enabled
                reader.AlignStream();
                _ = reader.ReadInt32(); // type
                _ = reader.ReadInt32(); // collisionMode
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
                    if (planeCount < 0 || planeCount > 4096) return false;
                    for (int i = 0; i < planeCount; i++) SkipPPtr(reader);
                    reader.AlignStream();
                }
                else
                {
                    for (int i = 0; i < 6; i++) SkipPPtr(reader); // plane0..plane5
                }
                _ = ReadMinMaxCurve(reader, ver); // m_Dampen
                _ = ReadMinMaxCurve(reader, ver); // m_Bounce
                _ = ReadMinMaxCurve(reader, ver); // m_EnergyLossOnCollision
                _ = reader.ReadSingle(); // minKillSpeed
                if (VersionAtLeast(ver, 5, 4))
                {
                    _ = reader.ReadSingle(); // maxKillSpeed
                }
                _ = reader.ReadSingle(); // radiusScale
                _ = reader.ReadUInt32(); // collidesWith (BitField)
                _ = reader.ReadInt32(); // maxCollisionShapes
                _ = reader.ReadInt32(); // quality
                _ = reader.ReadSingle(); // voxelSize
                _ = reader.ReadBoolean(); // collisionMessages
                _ = reader.ReadBoolean(); // collidesWithDynamic
                _ = reader.ReadBoolean(); // interiorCollisions
                reader.AlignStream();

                // 19. TriggerModule (5.4+; absent in 5.3)
                if (VersionAtLeast(ver, 5, 4))
                {
                    _ = reader.ReadBoolean(); // enabled
                    reader.AlignStream();
                    if (VersionAtLeast(ver, 2020, 2))
                    {
                        _ = reader.ReadInt32(); // inside
                        _ = reader.ReadInt32(); // outside
                        _ = reader.ReadInt32(); // enter
                        _ = reader.ReadInt32(); // exit
                        _ = reader.ReadInt32(); // colliderQueryMode
                        _ = reader.ReadSingle(); // radiusScale
                        int primCount = reader.ReadInt32();
                        if (primCount < 0 || primCount > 4096) return false;
                        for (int i = 0; i < primCount; i++) SkipPPtr(reader);
                        reader.AlignStream();
                    }
                    else
                    {
                        for (int i = 0; i < 6; i++) SkipPPtr(reader); // collisionShape0..5
                        _ = reader.ReadInt32(); // inside
                        _ = reader.ReadInt32(); // outside
                        _ = reader.ReadInt32(); // enter
                        _ = reader.ReadInt32(); // exit
                        _ = reader.ReadSingle(); // radiusScale
                    }
                }

                // 20. SubModule (5.3+)
                if (reader.RemainingBytes >= 4)
                {
                    bool subEnabled = reader.ReadBoolean();
                    reader.AlignStream();
                    var subList = new List<ParticleSubEmitterSpec>();

                    if (!VersionAtLeast(ver, 5, 5))
                    {
                        // Unity 5.3 - 5.4: 6 fixed PPtr slots (Birth x2, Collision x2, Death x2)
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
                        // Unity 5.5+: vector<SubEmitterData>
                        int subCount = reader.ReadInt32();
                        if (subCount < 0 || subCount > 256) return false;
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
                                    EmitProbability = Math.Clamp(float.IsFinite(emitProb) ? emitProb : 1f, 0f, 1f)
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

                // 21. LightsModule (5.5+)
                if (VersionAtLeast(ver, 5, 5) && reader.RemainingBytes >= 4)
                {
                    _ = reader.ReadBoolean(); // enabled
                    reader.AlignStream();
                    _ = reader.ReadSingle(); // ratio
                    SkipPPtr(reader); // light
                    _ = reader.ReadBoolean(); // randomDistribution
                    _ = reader.ReadBoolean(); // color
                    _ = reader.ReadBoolean(); // range
                    _ = reader.ReadBoolean(); // intensity
                    _ = ReadMinMaxCurve(reader, ver); // rangeCurve
                    _ = ReadMinMaxCurve(reader, ver); // intensityCurve
                    _ = reader.ReadInt32(); // maxLights
                }

                // 22. TrailModule (5.5+)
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
                            float.IsFinite(tsx) && MathF.Abs(tsx) > 1e-4f ? tsx : 1f,
                            float.IsFinite(tsy) && MathF.Abs(tsy) > 1e-4f ? tsy : 1f);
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
                    if (VersionAtLeast(ver, 2017, 1))
                    {
                        _ = reader.ReadBoolean(); // generateLightingData
                    }
                    if (VersionAtLeast(ver, 2017, 3))
                    {
                        _ = reader.ReadBoolean(); // splitSubEmitterRibbons
                    }
                    if (VersionAtLeast(ver, 2018, 3))
                    {
                        _ = reader.ReadBoolean(); // attachRibbonsToTransform
                    }
                    reader.AlignStream();

                    var trailColorOverLife = ReadMinMaxGradient(reader, ver);
                    var widthOverTrail = ReadMinMaxCurve(reader, ver);
                    var trailColorOverTrail = ReadMinMaxGradient(reader, ver);

                    trailModule = new ParticleTrailModule
                    {
                        Enabled = trailEnabled,
                        Mode = Math.Clamp(trailMode, 0, 1),
                        Ratio = Math.Clamp(float.IsFinite(trailRatio) ? trailRatio : 1f, 0f, 1f),
                        Lifetime = trailLifetime,
                        MinVertexDistance = ClampFinite(minVertDist, 0.005f, 100f, 0.2f),
                        TextureMode = Math.Clamp(texMode, 0, 3),
                        TextureScale = trailTexScale,
                        RibbonCount = Math.Clamp(ribbonCount, 1, 64),
                        WorldSpace = worldSpace,
                        DieWithParticles = dieWithParticles,
                        SizeAffectsWidth = sizeAffectsWidth,
                        SizeAffectsLifetime = sizeAffectsLifetime,
                        InheritParticleColor = inheritParticleColor,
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
                Duration = ClampFinite(lengthInSec, 0.05f, 600f, 5f),
                SimulationSpeed = ClampFinite(simulationSpeed, 0.01f, 50f, 1f),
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
                MaxParticles = Math.Clamp(maxNumParticles, 1, 10000),
                ShapeEnabled = shapeEnabled,
                ShapeType = shapeType,
                Radius = ClampFinite(radius, 0.0001f, 1000f, 1f),
                RadiusThickness = Math.Clamp(float.IsFinite(radiusThickness) ? radiusThickness : 1f, 0f, 1f),
                AngleDegrees = ClampFinite(angle, 0f, 90f, 25f),
                Length = ClampFinite(length, 0f, 500f, 5f),
                ArcDegrees = ClampFinite(arc, 0f, 360f, 360f),
                DonutRadius = ClampFinite(donutRadius, 0f, 100f, 0.2f),
                ShapePosition = SanitizeVec3(shapePosition),
                ShapeRotationDegrees = SanitizeVec3(shapeRotation),
                ShapeScale = SanitizeScale(shapeScale),
                BoxThickness = SanitizeVec3(boxThickness),
                RandomDirectionAmount = Math.Clamp(float.IsFinite(randomDirectionAmount) ? randomDirectionAmount : 0f, 0f, 1f),
                SphericalDirectionAmount = Math.Clamp(float.IsFinite(sphericalDirectionAmount) ? sphericalDirectionAmount : 0f, 0f, 1f),
                RandomPositionAmount = Math.Max(0f, float.IsFinite(randomPositionAmount) ? randomPositionAmount : 0f),
                EmissionEnabled = emissionEnabled,
                RateOverTime = rateOverTime,
                RateOverDistance = rateOverDistance,
                Bursts = bursts,
                SizeOverLifetime = sizeModule,
                RotationOverLifetime = rotModule,
                ColorOverLifetime = colorModule,
                TextureSheetAnimation = uvModule,
                Velocity = velocityModule,
                Force = forceModule,
                ClampVelocity = clampVelocityModule,
                Noise = noiseModule,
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

    // ---------- Binary Primitive & Unity Struct Readers ----------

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
        int count = reader.ReadInt32();
        if (count < 0 || count > 8192)
        {
            throw new InvalidOperationException($"Invalid AnimationCurve keyframe count {count}");
        }

        bool hasWeights = VersionAtLeast(ver, 2018, 1);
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
        if (count < 0 || count > 1024 || count > reader.RemainingBytes)
        {
            return false;
        }
        reader.Position += count;
        reader.AlignStream();
        return true;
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
            float.IsFinite(r) ? Math.Clamp(r, 0f, 64f) : 1f,
            float.IsFinite(g) ? Math.Clamp(g, 0f, 64f) : 1f,
            float.IsFinite(b) ? Math.Clamp(b, 0f, 64f) : 1f,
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

    private static float ClampFinite(float value, float min, float max, float fallback)
    {
        return float.IsFinite(value) ? Math.Clamp(value, min, max) : fallback;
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
